using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Custom xUnit <see cref="FactAttribute"/> for optional sibling-repository integration proofs:
/// runs normally when the sibling checkout is present and marks the test visibly skipped
/// (instead of silently returning green) when the sibling checkout is absent.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
internal sealed class OptionalSiblingRepoFactAttribute : FactAttribute
{
    public OptionalSiblingRepoFactAttribute(string siblingRepoName, string relativeMarker)
    {
        Skip = OptionalSiblingRepoChecks.SkipReason(siblingRepoName, relativeMarker);
    }
}

/// <summary>
/// Custom xUnit <see cref="TheoryAttribute"/> counterpart to <see cref="OptionalSiblingRepoFactAttribute"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
internal sealed class OptionalSiblingRepoTheoryAttribute : TheoryAttribute
{
    public OptionalSiblingRepoTheoryAttribute(string siblingRepoName, string relativeMarker)
    {
        Skip = OptionalSiblingRepoChecks.SkipReason(siblingRepoName, relativeMarker);
    }
}

internal static class OptionalSiblingRepoChecks
{
    public static string? SkipReason(string siblingRepoName, string relativeMarker)
    {
        string? repoRoot = FindRepoRoot();
        string markerPath = repoRoot is null
            ? string.Empty
            : Path.GetFullPath(Path.Combine(repoRoot, "..", siblingRepoName, relativeMarker));
        return string.IsNullOrEmpty(markerPath) || !File.Exists(markerPath)
            ? $"Optional sibling integration input '../{siblingRepoName}/{relativeMarker}' is not present in this checkout."
            : null;
    }

    private static string? FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RustyTales.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName;
    }
}

/// <summary>
/// Proofs for #11981: continuous 3D overworld travel integration over #11999's single shared
/// movement pipeline, covering Britannia cadence (<c>move_tick</c>, <c>food_upkeep</c>,
/// <c>moon_tick</c>, <c>wind_tick</c>), transport-guarded <c>step_events</c> (<c>ship_heal</c>,
/// <c>balloon_drift</c>) and land/sea <c>area.wandering</c>, zero steps on wait/turn/wall-push,
/// portal/dialogue/combat interrupts, exact fixed-input split-save partial-step parity, and live
/// integration against committed <c>tales-ultima@63795b2</c> <c>u4-unified:britannia</c> when present.
/// </summary>
public sealed class ContinuousOverworldTravelTests
{
    private const string UltimaBaselineCommit = "63795b2";

    [Fact]
    public void ContinuousOverworld_TransportCadence_GuardedWandering_Interrupts_And_SplitSaveParity()
    {
        using TempModules scratch = new();
        WriteOverworldTransportFixture(scratch);
        Validate(scratch.Root, Path.Combine(scratch.Root, "ow-rules"), Path.Combine(scratch.Root, "ow-camp"));

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "ow-camp"), [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            // 1) Foot cadence (steps 15 vs 16) + exact fixed-input split-save partial-step parity (#12013):
            //    Save immediately after partial travel (NO test-only wait or Continuation reset!), then
            //    replay the EXACT SAME bounded command list on both baseline and reloaded runners.
            CampaignRunner baseline = NewRunner(rules, campaign, engine, seed: 4242);
            baseline.Execute("move east 0.6", DeterministicRandom.Shared);
            Assert.Equal(0, baseline.State.ElapsedSteps);
            double partialProgress = ContinuousWorldDomain.StateOf(baseline.State.Domains).StepDistanceProgress;
            Assert.True(partialProgress > 0.3 && partialProgress < 1.0);

            string saveJson = SaveFile.ToJson(baseline.State, set);
            List<ModuleDiagnostic> loadProblems = [];
            CampaignState? reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "ow-split.json", set, loadProblems);
            Assert.NotNull(reloaded);
            Assert.Empty(loadProblems);

            CampaignRunner splitResumed = new(rules, reloaded!)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            Assert.Equal(partialProgress, ContinuousWorldDomain.StateOf(splitResumed.State.Domains).StepDistanceProgress, 12);

            List<string> postSplitTo15 = ["move east 0.6"];
            baseline.Execute("move east 0.6", DeterministicRandom.Shared);
            Assert.Equal(1, baseline.State.ElapsedSteps);

            while (baseline.State.ElapsedSteps < 15)
            {
                postSplitTo15.Add("move east 1");
                baseline.Execute("move east 1", DeterministicRandom.Shared);
            }

            Assert.Equal(15, baseline.State.ElapsedSteps);
            Assert.Equal(15m, baseline.State.Variables["moves"].Number);
            Assert.Equal(0m, baseline.State.Variables["food_eaten"].Number);
            Assert.Equal(0m, baseline.State.Variables["moon_phase"].Number);
            Assert.Equal(0m, baseline.State.Variables["wind_checks"].Number);
            Assert.Equal(0m, baseline.State.Variables["balloon_drifts"].Number);

            // Replay the EXACT same post-split sequence on splitResumed without any while-loop normalization:
            foreach (string cmd in postSplitTo15)
            {
                splitResumed.Execute(cmd, DeterministicRandom.Shared);
            }

            Assert.Equal(baseline.State.ElapsedSteps, splitResumed.State.ElapsedSteps);
            Assert.Equal(
                ContinuousWorldDomain.StateOf(baseline.State.Domains).StepDistanceProgress,
                ContinuousWorldDomain.StateOf(splitResumed.State.Domains).StepDistanceProgress,
                9);
            Assert.Equal(
                ContinuousWorldDomain.StateOf(baseline.State.Domains).X,
                ContinuousWorldDomain.StateOf(splitResumed.State.Domains).X,
                6);
            Assert.Equal(baseline.State.Variables["moves"].Number, splitResumed.State.Variables["moves"].Number);
            Assert.Equal(0m, splitResumed.State.Variables["food_eaten"].Number);
            Assert.Equal(0m, splitResumed.State.Variables["moon_phase"].Number);
            Assert.Equal(0m, splitResumed.State.Variables["wind_checks"].Number);

            // Record exact strides to cross step 16 and replay identically on splitResumed:
            List<string> post15To16 = [];
            while (baseline.State.ElapsedSteps < 16)
            {
                post15To16.Add("move east 1");
                baseline.Execute("move east 1", DeterministicRandom.Shared);
            }

            foreach (string cmd in post15To16)
            {
                splitResumed.Execute(cmd, DeterministicRandom.Shared);
            }

            Assert.Equal(16, baseline.State.ElapsedSteps);
            Assert.Equal(16m, baseline.State.Variables["moves"].Number);
            Assert.Equal(1m, baseline.State.Variables["food_eaten"].Number);
            Assert.Equal(1m, baseline.State.Variables["moon_phase"].Number);
            Assert.Equal(1m, baseline.State.Variables["wind_checks"].Number);
            decimal baselineWindRoll = baseline.State.Variables["wind_roll"].Number;

            Assert.Equal(baseline.State.ElapsedSteps, splitResumed.State.ElapsedSteps);
            Assert.Equal(
                ContinuousWorldDomain.StateOf(baseline.State.Domains).StepDistanceProgress,
                ContinuousWorldDomain.StateOf(splitResumed.State.Domains).StepDistanceProgress,
                9);
            Assert.Equal(baseline.State.Variables["moves"].Number, splitResumed.State.Variables["moves"].Number);
            Assert.Equal(baseline.State.Variables["food_eaten"].Number, splitResumed.State.Variables["food_eaten"].Number);
            Assert.Equal(baseline.State.Variables["moon_phase"].Number, splitResumed.State.Variables["moon_phase"].Number);
            Assert.Equal(baseline.State.Variables["wind_checks"].Number, splitResumed.State.Variables["wind_checks"].Number);
            Assert.Equal(baselineWindRoll, splitResumed.State.Variables["wind_roll"].Number);

            // 2) Transport cadence:
            //    a) ship_heal runs EVERY step while transport == 'ship' and ship_hull < 50:
            //       step 1 -> 49, step 2 -> 50, steps 3..4 -> stays capped at 50!
            CampaignRunner shipRun = NewRunner(rules, campaign, engine, seed: 77);
            shipRun.Execute("board-damaged-ship", DeterministicRandom.Shared); // transport='ship', ship_hull=48
            Assert.Equal(48m, shipRun.State.Variables["ship_hull"].Number);

            AdvanceToStep(shipRun, 1);
            Assert.Equal(49m, shipRun.State.Variables["ship_hull"].Number);

            AdvanceToStep(shipRun, 2);
            Assert.Equal(50m, shipRun.State.Variables["ship_hull"].Number);

            AdvanceToStep(shipRun, 4);
            Assert.Equal(50m, shipRun.State.Variables["ship_hull"].Number);
            Assert.Equal(0m, shipRun.State.Variables["balloon_drifts"].Number);

            //    b) Damaged hull outside ship mode (on foot and on balloon) MUST NOT heal (proving transport guard):
            CampaignRunner footDamagedHull = NewRunner(rules, campaign, engine, seed: 78);
            footDamagedHull.Execute("damage-hull-only", DeterministicRandom.Shared); // transport='foot', ship_hull=48
            AdvanceToStep(footDamagedHull, 4);
            Assert.Equal(48m, footDamagedHull.State.Variables["ship_hull"].Number);

            //    c) balloon_drift runs every 4 steps ONLY while transport == 'balloon', and damaged hull still does not heal:
            CampaignRunner balloonRun = NewRunner(rules, campaign, engine, seed: 77);
            balloonRun.Execute("board-balloon", DeterministicRandom.Shared);
            balloonRun.Execute("damage-hull-only", DeterministicRandom.Shared); // transport='balloon', ship_hull=48
            AdvanceToStep(balloonRun, 3);
            Assert.Equal(0m, balloonRun.State.Variables["balloon_drifts"].Number);
            Assert.Equal(48m, balloonRun.State.Variables["ship_hull"].Number);

            AdvanceToStep(balloonRun, 4);
            Assert.Equal(1m, balloonRun.State.Variables["balloon_drifts"].Number);
            Assert.Equal(48m, balloonRun.State.Variables["ship_hull"].Number);

            AdvanceToStep(balloonRun, 8);
            Assert.Equal(2m, balloonRun.State.Variables["balloon_drifts"].Number);
            Assert.Equal(48m, balloonRun.State.Variables["ship_hull"].Number);

            // 3) Guarded land vs sea wandering on the same overworld:
            CampaignRunner landEncRun = NewRunner(rules, campaign, engine, seed: 99);
            landEncRun.Execute("enable-wilds", DeterministicRandom.Shared);
            IReadOnlyList<PlayFact> landFacts = landEncRun.Execute("move east 1", DeterministicRandom.Shared);
            Assert.Equal("Land Patrol", Assert.Single(landFacts.OfType<FightFact>()).Encounter);

            CampaignRunner seaEncRun = NewRunner(rules, campaign, engine, seed: 99);
            seaEncRun.Execute("enable-wilds", DeterministicRandom.Shared);
            seaEncRun.Execute("board-damaged-ship", DeterministicRandom.Shared);
            IReadOnlyList<PlayFact> seaFacts = seaEncRun.Execute("move east 1", DeterministicRandom.Shared);
            Assert.Equal("Sea Serpent", Assert.Single(seaFacts.OfType<FightFact>()).Encounter);

            // 4) Waiting at rest, turning in place, and pushing against a wall accrue ZERO travel steps:
            CampaignRunner idleRun = NewRunner(rules, campaign, engine, seed: 11);
            idleRun.Execute("wait 10s", DeterministicRandom.Shared);
            idleRun.Execute("turn right", DeterministicRandom.Shared);
            idleRun.Execute("turn around", DeterministicRandom.Shared);
            Assert.Equal(0, idleRun.State.ElapsedSteps);

            ContinuousPoseState idlePose = ContinuousWorldDomain.StateOf(idleRun.State.Domains);
            idlePose.X = 0.45;
            idleRun.Execute("move west 1", DeterministicRandom.Shared); // Pin flush against west wall.
            long stepsPinned = idleRun.State.ElapsedSteps;
            double progressPinned = idlePose.StepDistanceProgress;
            idleRun.Execute("move west 1", DeterministicRandom.Shared);
            idleRun.Execute("move west 1", DeterministicRandom.Shared);
            Assert.Equal(stepsPinned, idleRun.State.ElapsedSteps);
            Assert.Equal(progressPinned, idlePose.StepDistanceProgress, 6);

            // 5) Dialogue (menu) interrupt mid-stride stops remaining substeps and post-dialogue traps cleanly:
            CampaignRunner dlgRun = NewRunner(rules, campaign, engine, seed: 19);
            ContinuousPoseState dlgPose = ContinuousWorldDomain.StateOf(dlgRun.State.Domains);
            dlgPose.X = 24.5;
            dlgPose.Y = 3.0;
            dlgPose.Z = 0.0;
            dlgRun.Execute("move east 4", DeterministicRandom.Shared);
            Assert.True(dlgRun.IsAwaitingInput());
            Assert.Equal(0m, dlgRun.State.Variables["after_interrupt_trap"].Number);

            // 6) Portal interrupt mid-stride relocates cleanly, zeroes step progress, and halts old-area traps:
            CampaignRunner portalRun = NewRunner(rules, campaign, engine, seed: 23);
            ContinuousPoseState portalPose = ContinuousWorldDomain.StateOf(portalRun.State.Domains);
            portalPose.X = 29.5;
            portalPose.Y = 3.0;
            portalPose.Z = 0.0;
            portalRun.Execute("move east 4", DeterministicRandom.Shared);
            Assert.Equal("ow-camp:harbor", portalRun.State.Area.QualifiedId);
            Assert.Equal(0.0, ContinuousWorldDomain.StateOf(portalRun.State.Domains).StepDistanceProgress, 6);
            Assert.Equal(0m, portalRun.State.Variables["after_interrupt_trap"].Number);

            // 7) Combat interrupt mid-stride (Manual combat control) halts remaining substeps immediately on step 1:
            CampaignRunner combatRun = NewRunner(rules, campaign, engine, seed: 29);
            combatRun.DefaultCombatControl = Core.Combat.CombatControlMode.Manual;
            combatRun.Execute("enable-wilds", DeterministicRandom.Shared);
            combatRun.Execute("move east 4", DeterministicRandom.Shared);
            Assert.True(combatRun.IsAwaitingInput());
            Assert.NotNull(combatRun.State.PendingCombat);
            Assert.Equal(1, combatRun.State.ElapsedSteps);
            Assert.Equal(1m, combatRun.State.Variables["moves"].Number);
        });
    }

    [OptionalSiblingRepoFact("tales-ultima", "modules/u4-unified/module.json")]
    public void ContinuousOverworld_RealU4UnifiedBritannia_CommittedBaseline_And_VersionedWanderingProof()
    {
        // Reproducible integration proof against committed tales-ultima@63795b2 (never dirty working-tree files):
        //   Part 1 runs unmodified committed 63795b2 u4-unified for cadence (move_tick, food_upkeep, moon_tick,
        //   real wind_tick execution at step 16 and absence before step 16), zero steps on wait/turn/obstacle,
        //   and exact fixed-input split-save partial-step parity.
        //   Part 2 layers an explicit versioned Britannia wandering policy (referencing committed u4-unified
        //   encounters) onto a copy of committed 63795b2 u4-unified and verifies Britannia's wandering policy fires.
        string ultimaRepo = Path.GetFullPath(Path.Combine(RepoRoot, "..", "tales-ultima"));

        using TempModules snapshot = new();
        ExportCommittedUltimaBaseline(ultimaRepo, UltimaBaselineCommit, snapshot.Root);
        string exportedModulesRoot = Path.Combine(snapshot.Root, "modules");
        string committedU4Unified = Path.Combine(exportedModulesRoot, "u4-unified");
        ValidateSingle(exportedModulesRoot, committedU4Unified);

        ModuleSet committedSet = ModuleLoader.Load(committedU4Unified, [exportedModulesRoot], domains: TalesDomains.Default);
        Assert.True(committedSet.IsValid, string.Join(Environment.NewLine, committedSet.Diagnostics));
        RuleSet committedRules = committedSet.Rules!;
        Definition committedCampaign = committedRules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            // Part 1: Committed 63795b2 u4-unified cadence, real wind_tick observation, wait/turn/obstacle zero steps,
            // and exact fixed-input split-save parity.
            // Pick a deterministic seed where real wind_tick takes its 1-in-4 branch at step 16 and changes wind direction.
            ulong windSeed = FindDeterministicWindChangeSeed(committedRules, committedCampaign, engine);

            CampaignRunner run = StartU4UnifiedOnBritannia(committedRules, committedCampaign, engine, windSeed);
            int initialFood = CountItem(run.State, "food");
            string initialWind = run.State.Variables["wind"].Text;
            Assert.True(initialFood >= 2, $"Expected starting food in u4-unified@{UltimaBaselineCommit}, got {initialFood}.");

            // Wait at rest & turning in place accrue ZERO travel steps on real Britannia:
            run.Execute("wait 5s", DeterministicRandom.Shared);
            run.Execute("turn right", DeterministicRandom.Shared);
            run.Execute("turn around", DeterministicRandom.Shared);
            Assert.Equal(0, run.State.ElapsedSteps);
            Assert.Equal(0m, run.State.Variables["moves"].Number);

            // Snapshot right after ordinary partial travel (0 steps completed, fractional step_progress > 0;
            // NO test-only Continuation reset — #12013):
            run.Execute("move south 0.2", DeterministicRandom.Shared);
            ContinuousPoseState settledPose = ContinuousWorldDomain.StateOf(run.State.Domains);
            Assert.Equal(0, run.State.ElapsedSteps);
            double partialProgress = settledPose.StepDistanceProgress;
            Assert.True(partialProgress > 0.1 && partialProgress < 1.0, $"Expected partial progress in (0.1, 1.0), got {partialProgress}.");

            string splitJson = SaveFile.ToJson(run.State, committedSet);
            Assert.DoesNotContain("HostState", splitJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("continuation", splitJson, StringComparison.OrdinalIgnoreCase);
            List<ModuleDiagnostic> loadProblems = [];
            CampaignState? reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(splitJson), "u4-split.json", committedSet, loadProblems);
            Assert.NotNull(reloadedState);
            Assert.Empty(loadProblems);
            CampaignRunner splitRun = new(committedRules, reloadedState!)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            Assert.Equal(partialProgress, ContinuousWorldDomain.StateOf(splitRun.State.Domains).StepDistanceProgress, 12);

            // Record exact post-split commands on baseline and replay identically on splitRun:
            List<string> postSplitTo15 = [];
            List<PlayFact> factsBefore16 = [];
            while (run.State.ElapsedSteps < 15)
            {
                postSplitTo15.Add("move south 0.5");
                factsBefore16.AddRange(run.Execute("move south 0.5", DeterministicRandom.Shared));
            }

            // Before step 16: food, moon, and real wind_tick MUST NOT have executed!
            Assert.Equal(15, run.State.ElapsedSteps);
            Assert.Equal(15m, run.State.Variables["moves"].Number);
            Assert.Equal(initialFood, CountItem(run.State, "food"));
            Assert.Equal(0m, run.State.Variables["moon_phase"].Number);
            Assert.Equal(initialWind, run.State.Variables["wind"].Text);
            Assert.DoesNotContain(factsBefore16.OfType<VariableFact>(), vf =>
                string.Equals(vf.Variable, "wind_roll", StringComparison.Ordinal)
                || vf.Variable.EndsWith("wind", StringComparison.Ordinal));

            // Replay the EXACT SAME fixed post-split commands on splitRun (no while-loop normalization!):
            foreach (string cmd in postSplitTo15)
            {
                splitRun.Execute(cmd, DeterministicRandom.Shared);
            }

            Assert.Equal(run.State.ElapsedSteps, splitRun.State.ElapsedSteps);
            Assert.Equal(
                ContinuousWorldDomain.StateOf(run.State.Domains).StepDistanceProgress,
                ContinuousWorldDomain.StateOf(splitRun.State.Domains).StepDistanceProgress,
                9);
            Assert.Equal(
                ContinuousWorldDomain.StateOf(run.State.Domains).Y,
                ContinuousWorldDomain.StateOf(splitRun.State.Domains).Y,
                6);
            Assert.Equal(run.State.Variables["moves"].Number, splitRun.State.Variables["moves"].Number);
            Assert.Equal(initialWind, splitRun.State.Variables["wind"].Text);

            // Cross step 16 with exact recorded commands and replay identically on splitRun:
            List<string> post15To16 = [];
            List<PlayFact> factsAt16 = [];
            while (run.State.ElapsedSteps < 16)
            {
                post15To16.Add("move south 0.5");
                factsAt16.AddRange(run.Execute("move south 0.5", DeterministicRandom.Shared));
            }

            foreach (string cmd in post15To16)
            {
                splitRun.Execute(cmd, DeterministicRandom.Shared);
            }

            // Real step 16 cadence MUST have executed food_upkeep, moon_tick, AND wind_tick (with real wind change!):
            Assert.Equal(16, run.State.ElapsedSteps);
            Assert.Equal(16m, run.State.Variables["moves"].Number);
            Assert.Equal(initialFood - 1, CountItem(run.State, "food"));
            Assert.Equal(1m, run.State.Variables["moon_phase"].Number);
            Assert.Equal(1m, run.State.Variables["felucca"].Number);
            Assert.Contains(factsAt16.OfType<VariableFact>(), vf => string.Equals(vf.Variable, "wind_roll", StringComparison.Ordinal));
            Assert.Contains(factsAt16.OfType<VariableFact>(), vf => vf.Variable.EndsWith("wind", StringComparison.Ordinal));
            Assert.NotEqual(initialWind, run.State.Variables["wind"].Text);

            Assert.Equal(run.State.ElapsedSteps, splitRun.State.ElapsedSteps);
            Assert.Equal(
                ContinuousWorldDomain.StateOf(run.State.Domains).StepDistanceProgress,
                ContinuousWorldDomain.StateOf(splitRun.State.Domains).StepDistanceProgress,
                9);
            Assert.Equal(
                ContinuousWorldDomain.StateOf(run.State.Domains).X,
                ContinuousWorldDomain.StateOf(splitRun.State.Domains).X,
                6);
            Assert.Equal(
                ContinuousWorldDomain.StateOf(run.State.Domains).Y,
                ContinuousWorldDomain.StateOf(splitRun.State.Domains).Y,
                6);
            Assert.Equal(
                ContinuousWorldDomain.StateOf(run.State.Domains).Z,
                ContinuousWorldDomain.StateOf(splitRun.State.Domains).Z,
                6);
            Assert.Equal(run.State.Variables["moves"].Number, splitRun.State.Variables["moves"].Number);
            Assert.Equal(CountItem(run.State, "food"), CountItem(splitRun.State, "food"));
            Assert.Equal(run.State.Variables["moon_phase"].Number, splitRun.State.Variables["moon_phase"].Number);
            Assert.Equal(run.State.Variables["felucca"].Number, splitRun.State.Variables["felucca"].Number);
            Assert.Equal(run.State.Variables["wind_roll"].Number, splitRun.State.Variables["wind_roll"].Number);
            Assert.Equal(run.State.Variables["wind"].Text, splitRun.State.Variables["wind"].Text);

            // Push into Britannia's west world boundary -> zero extra travel steps:
            ContinuousPoseState edgePose = ContinuousWorldDomain.StateOf(run.State.Domains);
            edgePose.X = 0.05;
            edgePose.Continuation = default;
            run.Execute("move west 1", DeterministicRandom.Shared); // Pin flush against x=0 boundary.
            long blockedSteps = run.State.ElapsedSteps;
            decimal blockedMoves = run.State.Variables["moves"].Number;
            double blockedProgress = edgePose.StepDistanceProgress;
            IReadOnlyList<PlayFact> again = run.Execute("move west 1", DeterministicRandom.Shared);
            Assert.Contains(again, f => f is RefusedFact);
            Assert.Equal(blockedSteps, run.State.ElapsedSteps);
            Assert.Equal(blockedMoves, run.State.Variables["moves"].Number);
            Assert.Equal(blockedProgress, edgePose.StepDistanceProgress, 9);

            // Part 2: Explicit versioned Britannia wandering encounter proof over committed 63795b2 u4-unified.
            // Committed 63795b2 Britannia has no area.wandering policy yet, so attach an explicit versioned
            // wandering policy referencing committed u4-unified encounters and verify Britannia's policy triggers them.
            string[] expectedEncounterNames = ["Night Camp Ambush", "Dungeon level 8 wandering orc"];
            AttachExplicitBritanniaWanderingPolicy(committedU4Unified);
            ValidateSingle(exportedModulesRoot, committedU4Unified);

            ModuleSet wanderingSet = ModuleLoader.Load(committedU4Unified, [exportedModulesRoot], domains: TalesDomains.Default);
            Assert.True(wanderingSet.IsValid, string.Join(Environment.NewLine, wanderingSet.Diagnostics));
            RuleSet wanderingRules = wanderingSet.Rules!;
            Definition wanderingCampaign = wanderingRules.OfType(DefinitionTypes.Campaign).Single();

            CampaignRunner wanderRun = StartU4UnifiedOnBritannia(wanderingRules, wanderingCampaign, engine, seed: 42);
            FightFact? triggeredFight = null;
            for (int leg = 0; leg < 6 && triggeredFight is null; leg++)
            {
                string dir = leg % 2 == 0 ? "move south 1" : "move north 1";
                for (int s = 0; s < 10 && triggeredFight is null; s++)
                {
                    IReadOnlyList<PlayFact> stepFacts = wanderRun.Execute(dir, DeterministicRandom.Shared);
                    triggeredFight = stepFacts.OfType<FightFact>().FirstOrDefault();
                }
            }

            Assert.NotNull(triggeredFight);
            Assert.Contains(triggeredFight!.Encounter, expectedEncounterNames);
        });
    }

    private static void AdvanceToStep(CampaignRunner runner, long targetStep)
    {
        for (int guard = 0; guard < 20 && runner.State.ElapsedSteps < targetStep; guard++)
        {
            runner.Execute("move east 1", DeterministicRandom.Shared);
        }

        Assert.Equal(targetStep, runner.State.ElapsedSteps);
    }

    private static CampaignRunner StartU4UnifiedOnBritannia(RuleSet rules, Definition campaign, Rusty.Engine.IEngineContext engine, ulong seed)
    {
        CampaignRunner run = NewRunner(rules, campaign, engine, seed);
        for (int q = 0; q < 7; q++)
        {
            run.Execute("1", DeterministicRandom.Shared);
        }

        Assert.Equal("u4-unified:britannia", run.State.Area.QualifiedId);
        return run;
    }

    private static ulong FindDeterministicWindChangeSeed(RuleSet rules, Definition campaign, Rusty.Engine.IEngineContext engine)
    {
        for (ulong seed = 1; seed <= 64; seed++)
        {
            CampaignRunner probe = StartU4UnifiedOnBritannia(rules, campaign, engine, seed);
            string initialWind = probe.State.Variables["wind"].Text;
            probe.Execute("wait 5s", DeterministicRandom.Shared);
            probe.Execute("turn right", DeterministicRandom.Shared);
            probe.Execute("turn around", DeterministicRandom.Shared);
            probe.Execute("move south 0.2", DeterministicRandom.Shared);
            ContinuousWorldDomain.StateOf(probe.State.Domains).Continuation = default;
            while (probe.State.ElapsedSteps < 16)
            {
                probe.Execute("move south 0.5", DeterministicRandom.Shared);
            }

            if (!string.Equals(probe.State.Variables["wind"].Text, initialWind, StringComparison.Ordinal))
            {
                return seed;
            }
        }

        throw new InvalidOperationException("Failed to find a deterministic seed where u4-unified wind_tick changes wind at step 16.");
    }

    private static void ExportCommittedUltimaBaseline(string ultimaRepo, string commit, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        string tarPath = Path.Combine(destinationDir, "baseline.tar");
        RunProcess("git", ["-C", ultimaRepo, "archive", "--format=tar", "-o", tarPath, commit,
            "modules/u4-unified",
            "modules/u4-rules",
            "modules/ultima-base-rules",
            "modules/u4-art",
            "modules/ultima-art/.rusty-exclude",
            "modules/ultima-art/module.json",
            "modules/ultima-art/art.json",
            "modules/ultima-art/meshes",
            "modules/ultima-art/people",
            "modules/ultima-art/surfaces",
            "modules/ultima-art/terrain",
            "modules/ultima-art/world"]);
        RunProcess("tar", ["-xf", tarPath, "-C", destinationDir]);
        File.Delete(tarPath);
    }

    private static void AttachExplicitBritanniaWanderingPolicy(string u4UnifiedDir)
    {
        string areasPath = Path.Combine(u4UnifiedDir, "areas.json");
        JsonArray areas = JsonNode.Parse(File.ReadAllText(areasPath))!.AsArray();
        JsonObject britannia = areas
            .Select(n => n!.AsObject())
            .Single(o => string.Equals(o["id"]?.GetValue<string>(), "britannia", StringComparison.Ordinal));
        britannia["wandering"] = JsonNode.Parse("""
            {
              "chance": 0.25,
              "every": 1,
              "combat": "ultima-base-rules:ultima_battle",
              "encounters": [
                { "encounter": "u4_camp_ambush", "weight": 1 },
                { "encounter": "wander_dng_l8_orc", "weight": 1 }
              ]
            }
            """);
        File.WriteAllText(areasPath, areas.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void RunProcess(string fileName, IReadOnlyList<string> args)
    {
        ProcessStartInfo psi = new(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {fileName}.");
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"{fileName} exited with code {proc.ExitCode}: {stderr}");
        }
    }

    private static CampaignRunner NewRunner(RuleSet rules, Definition campaign, Rusty.Engine.IEngineContext engine, ulong seed)
    {
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed))
        {
            SpatialBackend = new EngineSpatialBackend(engine.Spatial),
        };
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static int CountItem(CampaignState state, string itemId)
    {
        int count = state.Inventory.Copies.Count(c => string.Equals(c.Item.Id, itemId, StringComparison.Ordinal));
        foreach (var member in state.Party)
        {
            count += member.Pack.Copies.Count(c => string.Equals(c.Item.Id, itemId, StringComparison.Ordinal));
        }

        return count;
    }

    private static void ValidateSingle(string root, string moduleDir)
    {
        using StringWriter sw = new();
        Assert.True(TalesCli.Run(["module", "validate", moduleDir, "--json"], sw, root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
    }

    private static void Validate(string root, string rulesDir, string campDir)
    {
        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", rulesDir, "--json"], sw, root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }
    }

    private static string RepoRoot
    {
        get
        {
            DirectoryInfo? dir = new(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RustyTales.slnx")))
            {
                dir = dir.Parent;
            }

            return dir!.FullName;
        }
    }

    private static void WriteOverworldTransportFixture(TempModules scratch)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        scratch.Manifest("ow-rules", """
            { "format": 1, "id": "ow-rules", "kind": "ruleset", "version": "0.1.0", "title": "Overworld Rules", "requires": [], "provenance": "Test." }
            """);
        scratch.Write(Path.Combine("ow-rules", "rules.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "action", "id": "strike", "name": "Strike", "cost": { "action": 1 }, "target": "enemy", "parameters": ["damage"], "always": [{ "op": "damage", "to": "target", "amount": "use.damage" }] },
              { "type": "class", "id": "traveler", "name": "Traveler", "levels": [{ "xp": 0, "hp": "20" }], "actions": [{ "action": "strike", "damage": "4" }] },
              { "type": "character", "id": "brigand", "name": "Brigand", "vitals": { "tracks": { "hp": "8" } }, "stats": { "str": 10 }, "combat": { "xp": 10, "actions": [{ "action": "strike", "damage": "1" }] } },
              { "type": "character", "id": "serpent", "name": "Serpent", "vitals": { "tracks": { "hp": "10" } }, "stats": { "str": 10 }, "combat": { "xp": 14, "actions": [{ "action": "strike", "damage": "1" }] } },
              { "type": "combat", "id": "skirmish", "name": "Skirmish", "track": "hp", "defeated": "self.hp <= 0", "dead": "never", "initiative": "self.str", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "round_seconds": 6, "round_limit": 10, "budget": [{ "id": "action", "per_turn": 1 }] }
            ]
            """);
        scratch.Manifest("ow-camp", """
            {
              "format": 1,
              "id": "ow-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Overworld Transport Test",
              "requires": [
                { "id": "ow-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/transport.ts"] }
            }
            """);
        scratch.Write(Path.Combine("ow-camp", "world.json"), """
            [
              { "type": "variable", "id": "moves", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "food_eaten", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "moon_phase", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "wind_checks", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "wind_roll", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "transport", "value_type": "text", "initial": "'foot'" },
              { "type": "variable", "id": "ship_hull", "value_type": "number", "initial": "50" },
              { "type": "variable", "id": "balloon_drifts", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "wilds_active", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "after_interrupt_trap", "value_type": "number", "initial": "0" },
              { "type": "encounter", "id": "land_patrol", "name": "Land Patrol", "members": [{ "character": "ow-rules:brigand", "count": "1" }] },
              { "type": "encounter", "id": "sea_serpent", "name": "Sea Serpent", "members": [{ "character": "ow-rules:serpent", "count": "1" }] },
              { "type": "event", "id": "move_tick", "kind": "set", "variable": "moves", "value": "campaign.var.moves + 1" },
              { "type": "event", "id": "food_upkeep", "kind": "set", "variable": "food_eaten", "value": "campaign.var.food_eaten + 1" },
              { "type": "event", "id": "moon_tick", "kind": "set", "variable": "moon_phase", "value": "(campaign.var.moon_phase + 1) % 24" },
              { "type": "event", "id": "wind_tick", "kind": "set", "variable": "wind_checks", "value": "campaign.var.wind_checks + 1", "next": "wind_roll_evt" },
              { "type": "event", "id": "wind_roll_evt", "kind": "set", "variable": "wind_roll", "value": "random_below(4)" },
              { "type": "event", "id": "ship_heal", "kind": "set", "variable": "ship_hull", "value": "campaign.var.ship_hull + 1" },
              { "type": "event", "id": "balloon_drift", "kind": "set", "variable": "balloon_drifts", "value": "campaign.var.balloon_drifts + 1" },
              { "type": "event", "id": "herald_menu", "kind": "menu", "text": "A herald blocks the road.", "options": [{ "label": "Listen", "next": "herald_done" }] },
              { "type": "event", "id": "herald_done", "kind": "text", "text": "Farewell." },
              { "type": "event", "id": "harbor_portal", "kind": "teleport", "area": "harbor", "entry": "dock" },
              { "type": "event", "id": "trap_after", "kind": "set", "variable": "after_interrupt_trap", "value": "campaign.var.after_interrupt_trap + 1" },
              {
                "type": "area",
                "id": "overworld",
                "name": "Britannia Overworld",
                "renderer": "place_mesh",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [36, 8, 4] },
                  "walk_speed": 4.0,
                  "step_stride": 1.05,
                  "step_distance": 1.0,
                  "step_mode": "distance"
                },
                "place_mesh": {
                  "materials": [{ "id": "grass", "color": "#447744" }, { "id": "wall", "color": "#555555" }],
                  "parts": [
                    { "id": "ground", "material": "grass", "boxes": [{ "min": [0, 0, -0.5], "max": [36, 8, 0] }] },
                    { "id": "west_wall", "material": "wall", "boxes": [{ "min": [-1, 0, 0], "max": [0, 8, 4] }] }
                  ],
                  "triggers": [
                    { "id": "herald_trigger", "kind": "plate", "min": [25, 0, 0], "max": [26, 8, 3], "event": "herald_menu" },
                    { "id": "after_herald", "kind": "plate", "min": [27, 0, 0], "max": [28, 8, 3], "event": "trap_after" },
                    { "id": "harbor_gate", "kind": "portal", "min": [30, 0, 0], "max": [31, 8, 3], "event": "harbor_portal" },
                    { "id": "after_gate", "kind": "plate", "min": [32, 0, 0], "max": [33, 8, 3], "event": "trap_after" }
                  ]
                },
                "wandering": {
                  "chance": 1.0,
                  "every": 1,
                  "combat": "ow-rules:skirmish",
                  "encounters": [
                    { "encounter": "land_patrol", "weight": 1, "when": "campaign.var.wilds_active and campaign.var.transport == 'foot'" },
                    { "encounter": "sea_serpent", "weight": 1, "when": "campaign.var.wilds_active and campaign.var.transport == 'ship'" }
                  ]
                },
                "entries": { "start": { "at": [1, 3], "pos": [1.5, 3.0, 0.0], "facing": "east", "yaw": 90 } }
              },
              {
                "type": "area",
                "id": "harbor",
                "name": "Harbor",
                "renderer": "place_mesh",
                "clock": { "mode": "real_time" },
                "continuous": { "bounds": { "min": [0, 0, 0], "max": [8, 8, 4] } },
                "place_mesh": {
                  "materials": [{ "id": "stone", "color": "#888888" }],
                  "parts": [{ "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [8, 8, 0] }] }]
                },
                "entries": { "dock": { "at": [2, 2], "pos": [2.0, 2.0, 0.0], "facing": "north", "yaw": 0 } }
              },
              {
                "type": "character",
                "id": "avatar",
                "name": "Avatar",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 14 },
                "progression": { "levels": [{ "class": "ow-rules:traveler", "gain": 20 }] }
              },
              {
                "type": "campaign",
                "id": "ow",
                "name": "Overworld Transport Test",
                "start": { "area": "overworld", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "step_events": [
                  { "every": 16, "event": "food_upkeep" },
                  { "every": 1, "event": "move_tick" },
                  { "every": 16, "event": "moon_tick" },
                  { "every": 16, "event": "wind_tick" },
                  { "every": 1, "when": "campaign.var.transport == 'ship' and campaign.var.ship_hull < 50", "event": "ship_heal" },
                  { "every": 4, "when": "campaign.var.transport == 'balloon'", "event": "balloon_drift" }
                ],
                "starting_party": ["avatar"]
              }
            ]
            """);
        scratch.Write(Path.Combine("ow-camp", "scripts", "transport.ts"), """
            command("board-damaged-ship", () => {
              op({ op: "set_variable", variable: "ow-camp:transport", value: "ship" });
              op({ op: "set_variable", variable: "ow-camp:ship_hull", value: 48 });
            });

            command("damage-hull-only", () => {
              op({ op: "set_variable", variable: "ow-camp:ship_hull", value: 48 });
            });

            command("board-balloon", () => {
              op({ op: "set_variable", variable: "ow-camp:transport", value: "balloon" });
            });

            command("enable-wilds", () => {
              op({ op: "set_variable", variable: "ow-camp:wilds_active", value: true });
            });
            """);
    }

    [Fact]
    public void ContinuousOverworld_OrdinaryMovementSave_PreservesPositionRemainderAndStepEventsThroughSteps15And16()
    {
        // Always-runnable #12013 proof mirroring Britannia's turn-clocked continuous overworld:
        // move south 0.2 -> save/reload with ZERO test-only settling -> identical fixed `move south 0.5`
        // sequence through steps 15 and 16, checking position, step remainder, steps, moves, food, moon,
        // and seeded wind outcomes, without leaking opaque Engine solver internals into saves.
        using TempModules scratch = new();
        scratch.Write(Path.Combine("ow2-art", "module.json"), """
            { "format": 1, "id": "ow2-art", "kind": "assets", "version": "1.0.0", "title": "OW2 Art", "requires": [], "provenance": "Test fixture" }
            """);
        scratch.Write(Path.Combine("ow2-rules", "module.json"), """
            { "format": 1, "id": "ow2-rules", "kind": "ruleset", "version": "1.0.0", "title": "OW2 Rules", "requires": [], "provenance": "Test fixture" }
            """);
        scratch.Write(Path.Combine("ow2-rules", "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "class", "id": "traveler", "name": "Traveler", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "item", "id": "food", "name": "Food", "kind": "consumable", "cost": 1, "currency": "gp", "weight": 1 }
            ]
            """);
        scratch.Write(Path.Combine("ow2-camp", "module.json"), """
            {
              "format": 1,
              "id": "ow2-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "OW2 Turn-Clocked Overworld",
              "provenance": "Test fixture",
              "requires": [
                { "id": "ow2-rules", "version": ">=1.0.0" },
                { "id": "ow2-art", "version": ">=1.0.0" }
              ]
            }
            """);
        string foodPack = string.Join(", ", Enumerable.Repeat("\"ow2-rules:food\"", 20));
        scratch.Write(Path.Combine("ow2-camp", "campaign.json"), $$"""
            [
              { "type": "variable", "id": "moves", "value_type": "number", "initial": 0 },
              { "type": "variable", "id": "moon_phase", "value_type": "number", "initial": 0 },
              { "type": "variable", "id": "wind_roll", "value_type": "number", "initial": 0 },
              { "type": "variable", "id": "wind", "value_type": "text", "initial": "'north'" },
              { "type": "variable", "id": "pad_ticks", "value_type": "number", "initial": 0 },
              { "type": "event", "id": "pad_tick", "kind": "set", "variable": "pad_ticks", "value": "campaign.var.pad_ticks + 1" },
              { "type": "event", "id": "to_pad", "kind": "teleport", "area": "rt_pad", "entry": "start" },
              { "type": "event", "id": "move_tick", "kind": "set", "variable": "moves", "value": "campaign.var.moves + 1" },
              { "type": "event", "id": "food_upkeep", "kind": "take", "item": "ow2-rules:food", "count": 1 },
              { "type": "event", "id": "moon_tick", "kind": "set", "variable": "moon_phase", "value": "campaign.var.moon_phase + 1" },
              { "type": "event", "id": "wind_east", "kind": "set", "variable": "wind", "value": "'east'" },
              {
                "type": "event",
                "id": "wind_branch",
                "kind": "branch",
                "branches": [ { "when": "campaign.var.wind_roll == 1", "next": "wind_east" } ]
              },
              {
                "type": "event",
                "id": "wind_tick",
                "kind": "set",
                "variable": "wind_roll",
                "value": "1d4",
                "next": "wind_branch"
              },
              {
                "type": "area",
                "id": "overworld",
                "name": "Overworld",
                "continuous": {
                  "bounds": { "min": [0, 0, -2], "max": [32, 32, 8] },
                  "walk_speed": 4.0,
                  "strafe_speed": 3.2,
                  "step_stride": 1.0
                },
                "place_mesh": {
                  "materials": [ { "id": "grass", "color": "#446633" } ],
                  "parts": [{ "id": "ground", "material": "grass", "boxes": [{ "min": [0, 0, -0.5], "max": [32, 32, 0] }] }]
                },
                "entries": { "start": { "at": [4, 4], "pos": [4.5, 4.5, 0.0], "facing": "south", "yaw": 180 } }
              },
              {
                "type": "area",
                "id": "rt_pad",
                "name": "Real-Time Trigger Pad",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, -2], "max": [16, 16, 10] },
                  "walk_speed": 4.0,
                  "strafe_speed": 3.2,
                  "step_stride": 1.0
                },
                "place_mesh": {
                  "materials": [ { "id": "stone", "color": "#666666" } ],
                  "parts": [{ "id": "ground", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [16, 16, 0] }] }],
                  "triggers": [
                    {
                      "id": "tall_stay",
                      "kind": "plate",
                      "min": [2, 2, -0.5],
                      "max": [10, 10, 8],
                      "stay_interval_ms": 20,
                      "event": "pad_tick",
                      "on_stay": "pad_tick"
                    }
                  ]
                },
                "entries": { "start": { "at": [4, 4], "pos": [4.5, 4.5, 0.0], "facing": "south", "yaw": 180 } }
              },
              {
                "type": "character",
                "id": "avatar",
                "name": "Avatar",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 14 },
                "progression": { "levels": [{ "class": "ow2-rules:traveler", "gain": 20 }] },
                "belongings": { "pack": [ {{foodPack}} ] }
              },
              {
                "type": "campaign",
                "id": "ow2",
                "name": "OW2",
                "start": { "area": "overworld", "entry": "start" },
                "inventory": { "shared": false, "spaces": 24 },
                "party": { "min": 1, "max": 1 },
                "step_events": [
                  { "every": 1, "event": "move_tick" },
                  { "every": 16, "event": "food_upkeep" },
                  { "every": 16, "event": "moon_tick" },
                  { "every": 16, "event": "wind_tick" }
                ],
                "starting_party": ["avatar"]
              }
            ]
            """);

        Validate(scratch.Root, Path.Combine(scratch.Root, "ow2-rules"), Path.Combine(scratch.Root, "ow2-camp"));
        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "ow2-camp"), [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            // Find a deterministic seed whose step-16 1d4 wind_roll hits 1 and changes wind to 'east'.
            ulong windSeed = 1;
            for (ulong candidate = 1; candidate <= 64; candidate++)
            {
                CampaignRunner probe = NewRunner(rules, campaign, engine, candidate);
                while (probe.State.ElapsedSteps < 16)
                {
                    probe.Execute("move south 1", DeterministicRandom.Shared);
                }

                if (probe.State.Variables["wind"].Text == "east")
                {
                    windSeed = candidate;
                    break;
                }
            }

            CampaignRunner uninterrupted = NewRunner(rules, campaign, engine, windSeed);
            // Zero-travel actions accrue zero steps:
            uninterrupted.Execute("turn right", DeterministicRandom.Shared);
            uninterrupted.Execute("turn south", DeterministicRandom.Shared);
            Assert.Equal(0, uninterrupted.State.ElapsedSteps);

            // Ordinary partial travel followed IMMEDIATELY by save/reload (ZERO wait, ZERO Continuation reset!):
            uninterrupted.Execute("move south 0.2", DeterministicRandom.Shared);
            ContinuousPoseState partialPose = ContinuousWorldDomain.StateOf(uninterrupted.State.Domains);
            Assert.Equal(0, uninterrupted.State.ElapsedSteps);
            Assert.InRange(partialPose.StepDistanceProgress, 0.1, 0.99);

            string saveJson = SaveFile.ToJson(uninterrupted.State, set);
            Assert.DoesNotContain("HostState", saveJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("continuation", saveJson, StringComparison.OrdinalIgnoreCase);

            List<ModuleDiagnostic> probs = [];
            CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "ow2-split.json", set, probs);
            Assert.NotNull(loaded);
            Assert.Empty(probs);
            CampaignRunner reloaded = new(rules, loaded!) { SpatialBackend = new EngineSpatialBackend(engine.Spatial) };

            // Drive uninterrupted to step 15 with fixed `move south 0.5` commands and replay IDENTICALLY on reloaded:
            List<string> cmdsTo15 = [];
            while (uninterrupted.State.ElapsedSteps < 15)
            {
                cmdsTo15.Add("move south 0.5");
                uninterrupted.Execute("move south 0.5", DeterministicRandom.Shared);
            }

            foreach (string cmd in cmdsTo15)
            {
                reloaded.Execute(cmd, DeterministicRandom.Shared);
            }

            Assert.Equal(15, uninterrupted.State.ElapsedSteps);
            Assert.Equal(15, reloaded.State.ElapsedSteps);
            Assert.Equal(15m, uninterrupted.State.Variables["moves"].Number);
            Assert.Equal(15m, reloaded.State.Variables["moves"].Number);
            Assert.Equal(20, CountItem(uninterrupted.State, "food"));
            Assert.Equal(20, CountItem(reloaded.State, "food"));
            Assert.Equal(0m, uninterrupted.State.Variables["moon_phase"].Number);
            Assert.Equal(0m, reloaded.State.Variables["moon_phase"].Number);
            Assert.Equal("north", uninterrupted.State.Variables["wind"].Text);
            Assert.Equal("north", reloaded.State.Variables["wind"].Text);
            Assert.Equal(ContinuousWorldDomain.StateOf(uninterrupted.State.Domains).X, ContinuousWorldDomain.StateOf(reloaded.State.Domains).X, 9);
            Assert.Equal(ContinuousWorldDomain.StateOf(uninterrupted.State.Domains).Y, ContinuousWorldDomain.StateOf(reloaded.State.Domains).Y, 9);
            Assert.Equal(ContinuousWorldDomain.StateOf(uninterrupted.State.Domains).Z, ContinuousWorldDomain.StateOf(reloaded.State.Domains).Z, 9);
            Assert.Equal(ContinuousWorldDomain.StateOf(uninterrupted.State.Domains).StepDistanceProgress, ContinuousWorldDomain.StateOf(reloaded.State.Domains).StepDistanceProgress, 12);

            // Cross step 16 with identical fixed commands:
            List<string> cmds15To16 = [];
            while (uninterrupted.State.ElapsedSteps < 16)
            {
                cmds15To16.Add("move south 0.5");
                uninterrupted.Execute("move south 0.5", DeterministicRandom.Shared);
            }

            foreach (string cmd in cmds15To16)
            {
                reloaded.Execute(cmd, DeterministicRandom.Shared);
            }

            Assert.Equal(16, uninterrupted.State.ElapsedSteps);
            Assert.Equal(16, reloaded.State.ElapsedSteps);
            Assert.Equal(16m, uninterrupted.State.Variables["moves"].Number);
            Assert.Equal(16m, reloaded.State.Variables["moves"].Number);
            Assert.Equal(19, CountItem(uninterrupted.State, "food"));
            Assert.Equal(19, CountItem(reloaded.State, "food"));
            Assert.Equal(1m, uninterrupted.State.Variables["moon_phase"].Number);
            Assert.Equal(1m, reloaded.State.Variables["moon_phase"].Number);
            Assert.Equal(uninterrupted.State.Variables["wind_roll"].Number, reloaded.State.Variables["wind_roll"].Number);
            Assert.Equal("east", uninterrupted.State.Variables["wind"].Text);
            Assert.Equal("east", reloaded.State.Variables["wind"].Text);
            Assert.Equal(ContinuousWorldDomain.StateOf(uninterrupted.State.Domains).X, ContinuousWorldDomain.StateOf(reloaded.State.Domains).X, 9);
            Assert.Equal(ContinuousWorldDomain.StateOf(uninterrupted.State.Domains).Y, ContinuousWorldDomain.StateOf(reloaded.State.Domains).Y, 9);
            Assert.Equal(ContinuousWorldDomain.StateOf(uninterrupted.State.Domains).Z, ContinuousWorldDomain.StateOf(reloaded.State.Domains).Z, 9);
            Assert.Equal(ContinuousWorldDomain.StateOf(uninterrupted.State.Domains).StepDistanceProgress, ContinuousWorldDomain.StateOf(reloaded.State.Domains).StepDistanceProgress, 12);

            // R12013-1: Immediate `leap 2.2` and `jump` right after a grounded `move south 0.2` MUST launch on that command
            // identically on BOTH uninterrupted play and a freshly reloaded save (no lost leap multiplier / fall exemption)!
            foreach (string launchCmd in new[] { "leap 2.2", "jump" })
            {
                CampaignRunner liveLaunch = NewRunner(rules, campaign, engine, seed: 7);
                liveLaunch.Execute("move south 0.2", DeterministicRandom.Shared);
                string launchSave = SaveFile.ToJson(liveLaunch.State, set);
                List<ModuleDiagnostic> launchProbs = [];
                CampaignRunner reloadLaunch = new(rules, SaveFile.Read(Encoding.UTF8.GetBytes(launchSave), "launch.json", set, launchProbs)!)
                {
                    SpatialBackend = new EngineSpatialBackend(engine.Spatial),
                };
                Assert.Empty(launchProbs);

                liveLaunch.Execute(launchCmd, DeterministicRandom.Shared);
                reloadLaunch.Execute(launchCmd, DeterministicRandom.Shared);

                ContinuousPoseState livePose = ContinuousWorldDomain.StateOf(liveLaunch.State.Domains);
                ContinuousPoseState reloadPose = ContinuousWorldDomain.StateOf(reloadLaunch.State.Domains);
                Assert.False(livePose.Grounded);
                Assert.False(reloadPose.Grounded);
                Assert.True(livePose.Z > 0.01, $"Expected immediate upward launch for '{launchCmd}', got Z={livePose.Z}");
                Assert.True(livePose.Continuation.VelocityY > 0.1f, $"Expected positive VelocityY for '{launchCmd}', got {livePose.Continuation.VelocityY}");
                Assert.Equal(livePose.Z, reloadPose.Z, 6);
                Assert.Equal(livePose.Continuation.VelocityY, reloadPose.Continuation.VelocityY, 5);
                if (launchCmd.StartsWith("leap", StringComparison.Ordinal))
                {
                    Assert.True(livePose.Leaping);
                    Assert.True(reloadPose.Leaping);
                    Assert.Null(livePose.PendingLeapScale);
                    Assert.Null(reloadPose.PendingLeapScale);
                }
            }

            // R12013-2: Starting a held jump after settling inside a periodic 20 ms place-mesh stay trigger
            // MUST launch on that 20 ms tick AND advance the stay trigger counter by EXACTLY 1 (never 2)!
            {
                CampaignRunner padRun = NewRunner(rules, campaign, engine, seed: 11);
                padRun.RunEvent(rules.Find(DefinitionTypes.Event, "ow2-camp:to_pad", out _)!, DeterministicRandom.Shared);
                Assert.Equal("ow2-camp:rt_pad", padRun.State.Area.QualifiedId);
                padRun.Execute("move south 0.2", DeterministicRandom.Shared);
                decimal ticksBeforeJump = padRun.State.Variables["pad_ticks"].Number;
                padRun.Execute("hold jump", DeterministicRandom.Shared);
                padRun.Execute("wait 20ms", DeterministicRandom.Shared);

                ContinuousPoseState padPose = ContinuousWorldDomain.StateOf(padRun.State.Domains);
                Assert.False(padPose.Grounded);
                Assert.True(padPose.Z > 0.01, $"Expected held jump to launch on first 20ms tick, got Z={padPose.Z}");
                Assert.True(padPose.Continuation.VelocityY > 0.1f, $"Expected positive VelocityY on held jump, got {padPose.Continuation.VelocityY}");
                Assert.Equal(ticksBeforeJump + 1m, padRun.State.Variables["pad_ticks"].Number);
            }
        });
    }
}
