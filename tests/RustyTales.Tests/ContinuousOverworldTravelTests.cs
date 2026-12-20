using System.Text;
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
/// Proofs for #11981: continuous 3D overworld travel integration over #11999's single shared
/// movement pipeline, covering Britannia cadence (<c>move_tick</c>, <c>food_upkeep</c>,
/// <c>moon_tick</c>, <c>wind_tick</c>), transport-guarded <c>step_events</c> (<c>ship_heal</c>,
/// <c>balloon_drift</c>) and land/sea <c>area.wandering</c>, zero steps on wait/turn/wall-push,
/// portal/dialogue/combat interrupts, split-save partial-step parity, and live integration against
/// read-only <c>tales-ultima</c> <c>u4-unified:britannia</c> when present alongside the repo.
/// </summary>
public sealed class ContinuousOverworldTravelTests
{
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
            // 1) Foot cadence (steps 15 vs 16) + split-save partial-step seeded parity:
            CampaignRunner baseline = NewRunner(rules, campaign, engine, seed: 4242);
            baseline.Execute("move east 0.6", DeterministicRandom.Shared);
            baseline.Execute("wait 400ms", DeterministicRandom.Shared); // Settle velocity identically to save/reload!
            baseline.Execute("move east 0.6", DeterministicRandom.Shared);
            Assert.Equal(1, baseline.State.ElapsedSteps);

            while (baseline.State.ElapsedSteps < 15)
            {
                baseline.Execute("move east 1", DeterministicRandom.Shared);
            }

            Assert.Equal(15, baseline.State.ElapsedSteps);
            Assert.Equal(15m, baseline.State.Variables["moves"].Number);
            Assert.Equal(0m, baseline.State.Variables["food_eaten"].Number);
            Assert.Equal(0m, baseline.State.Variables["moon_phase"].Number);
            Assert.Equal(0m, baseline.State.Variables["wind_checks"].Number);
            Assert.Equal(0m, baseline.State.Variables["balloon_drifts"].Number);

            int extraStridesTo16 = 0;
            while (baseline.State.ElapsedSteps < 16)
            {
                baseline.Execute("move east 1", DeterministicRandom.Shared);
                extraStridesTo16++;
            }

            Assert.Equal(16, baseline.State.ElapsedSteps);
            Assert.Equal(16m, baseline.State.Variables["moves"].Number);
            Assert.Equal(1m, baseline.State.Variables["food_eaten"].Number);
            Assert.Equal(1m, baseline.State.Variables["moon_phase"].Number);
            Assert.Equal(1m, baseline.State.Variables["wind_checks"].Number);
            decimal baselineWindRoll = baseline.State.Variables["wind_roll"].Number;

            // Split-save right after partial 0.6 stride:
            CampaignRunner splitStart = NewRunner(rules, campaign, engine, seed: 4242);
            splitStart.Execute("move east 0.6", DeterministicRandom.Shared);
            Assert.Equal(0, splitStart.State.ElapsedSteps);
            double partialProgress = ContinuousWorldDomain.StateOf(splitStart.State.Domains).StepDistanceProgress;
            Assert.True(partialProgress > 0.3 && partialProgress < 1.0);

            string saveJson = SaveFile.ToJson(splitStart.State, set);
            List<ModuleDiagnostic> loadProblems = [];
            CampaignState? reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "ow-split.json", set, loadProblems);
            Assert.NotNull(reloaded);
            Assert.Empty(loadProblems);

            CampaignRunner splitResumed = new(rules, reloaded!)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            Assert.Equal(partialProgress, ContinuousWorldDomain.StateOf(splitResumed.State.Domains).StepDistanceProgress, 6);

            splitResumed.Execute("move east 0.6", DeterministicRandom.Shared);
            Assert.Equal(1, splitResumed.State.ElapsedSteps);
            while (splitResumed.State.ElapsedSteps < 15)
            {
                splitResumed.Execute("move east 1", DeterministicRandom.Shared);
            }

            for (int i = 0; i < extraStridesTo16; i++)
            {
                splitResumed.Execute("move east 1", DeterministicRandom.Shared);
            }

            Assert.Equal(baseline.State.ElapsedSteps, splitResumed.State.ElapsedSteps);
            Assert.Equal(baseline.State.Variables["moves"].Number, splitResumed.State.Variables["moves"].Number);
            Assert.Equal(baseline.State.Variables["food_eaten"].Number, splitResumed.State.Variables["food_eaten"].Number);
            Assert.Equal(baseline.State.Variables["moon_phase"].Number, splitResumed.State.Variables["moon_phase"].Number);
            Assert.Equal(baseline.State.Variables["wind_checks"].Number, splitResumed.State.Variables["wind_checks"].Number);
            Assert.Equal(baselineWindRoll, splitResumed.State.Variables["wind_roll"].Number);

            // 2) Transport cadence:
            //    a) ship_heal runs every step while transport == 'ship' and ship_hull < 50, then stops at 50!
            CampaignRunner shipRun = NewRunner(rules, campaign, engine, seed: 77);
            shipRun.Execute("board-damaged-ship", DeterministicRandom.Shared); // transport='ship', ship_hull=48
            while (shipRun.State.ElapsedSteps < 4)
            {
                shipRun.Execute("move east 1", DeterministicRandom.Shared);
            }

            Assert.Equal(50m, shipRun.State.Variables["ship_hull"].Number);
            Assert.Equal(0m, shipRun.State.Variables["balloon_drifts"].Number);

            //    b) balloon_drift runs every 4 steps ONLY while transport == 'balloon'!
            CampaignRunner balloonRun = NewRunner(rules, campaign, engine, seed: 77);
            balloonRun.Execute("board-balloon", DeterministicRandom.Shared);
            while (balloonRun.State.ElapsedSteps < 3)
            {
                balloonRun.Execute("move east 1", DeterministicRandom.Shared);
            }

            Assert.Equal(0m, balloonRun.State.Variables["balloon_drifts"].Number);
            while (balloonRun.State.ElapsedSteps < 4)
            {
                balloonRun.Execute("move east 1", DeterministicRandom.Shared);
            }

            Assert.Equal(1m, balloonRun.State.Variables["balloon_drifts"].Number);
            while (balloonRun.State.ElapsedSteps < 8)
            {
                balloonRun.Execute("move east 1", DeterministicRandom.Shared);
            }

            Assert.Equal(2m, balloonRun.State.Variables["balloon_drifts"].Number);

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

    [Fact]
    public void ContinuousOverworld_RealU4UnifiedBritannia_IntegrationProof()
    {
        // Real downstream integration proof against read-only ../tales-ultima/modules/u4-unified (baseline 63795b2).
        // Cleanly returns when the sibling checkout is absent (e.g. isolated CI environments).
        string ultimaModules = Path.GetFullPath(Path.Combine(RepoRoot, "..", "tales-ultima", "modules"));
        string u4Unified = Path.Combine(ultimaModules, "u4-unified");
        if (!File.Exists(Path.Combine(u4Unified, "module.json")))
        {
            return;
        }

        ModuleSet set = ModuleLoader.Load(u4Unified, [ultimaModules], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            // A) Start u4-unified, complete the 7 gypsy questions -> arrive on Veramocor Island in u4-unified:britannia!
            CampaignRunner run = NewRunner(rules, campaign, engine, seed: 42);
            for (int q = 0; q < 7; q++)
            {
                run.Execute("1", DeterministicRandom.Shared);
            }

            Assert.Equal("u4-unified:britannia", run.State.Area.QualifiedId);
            int initialFood = CountItem(run.State, "food");
            Assert.True(initialFood >= 2, $"Expected starting food in u4-unified, got {initialFood}.");

            // B) Wait at rest & turning in place accrue ZERO travel steps on real Britannia:
            run.Execute("wait 5s", DeterministicRandom.Shared);
            run.Execute("turn right", DeterministicRandom.Shared);
            run.Execute("turn around", DeterministicRandom.Shared);
            Assert.Equal(0, run.State.ElapsedSteps);
            Assert.Equal(0m, run.State.Variables["moves"].Number);

            // C) Snapshot right after partial travel from rest (0 steps completed, fractional step_progress > 0):
            run.Execute("move south 0.2", DeterministicRandom.Shared);
            Assert.Equal(0, run.State.ElapsedSteps);
            double partialProgress = ContinuousWorldDomain.StateOf(run.State.Domains).StepDistanceProgress;
            Assert.True(partialProgress > 0.1 && partialProgress < 1.0, $"Expected partial progress in (0.1, 1.0), got {partialProgress}.");

            string splitJson = SaveFile.ToJson(run.State, set);
            List<ModuleDiagnostic> loadProblems = [];
            CampaignState? reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(splitJson), "u4-split.json", set, loadProblems);
            Assert.NotNull(reloadedState);
            Assert.Empty(loadProblems);
            CampaignRunner splitRun = new(rules, reloadedState!)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            Assert.Equal(partialProgress, ContinuousWorldDomain.StateOf(splitRun.State.Domains).StepDistanceProgress, 6);

            // Advance both baseline and split-reloaded runs identically to step 15 (verify food/moons have NOT ticked yet!),
            // then step 16 (verify food consumed + moon_phase == 1 + felucca == 1 + identical wind & split-save parity):
            run.Execute("wait 400ms", DeterministicRandom.Shared); // Settle velocity identically to reload!
            while (run.State.ElapsedSteps < 15)
            {
                run.Execute("move south 0.5", DeterministicRandom.Shared);
            }

            Assert.Equal(15, run.State.ElapsedSteps);
            Assert.Equal(15m, run.State.Variables["moves"].Number);
            Assert.Equal(initialFood, CountItem(run.State, "food"));
            Assert.Equal(0m, run.State.Variables["moon_phase"].Number);

            while (splitRun.State.ElapsedSteps < 15)
            {
                splitRun.Execute("move south 0.5", DeterministicRandom.Shared);
            }

            while (run.State.ElapsedSteps < 16)
            {
                run.Execute("move south 0.5", DeterministicRandom.Shared);
            }

            while (splitRun.State.ElapsedSteps < 16)
            {
                splitRun.Execute("move south 0.5", DeterministicRandom.Shared);
            }

            Assert.Equal(16, run.State.ElapsedSteps);
            Assert.Equal(16m, run.State.Variables["moves"].Number);
            Assert.Equal(initialFood - 1, CountItem(run.State, "food"));
            Assert.Equal(1m, run.State.Variables["moon_phase"].Number);
            Assert.Equal(1m, run.State.Variables["felucca"].Number);

            Assert.Equal(run.State.ElapsedSteps, splitRun.State.ElapsedSteps);
            Assert.Equal(run.State.Variables["moves"].Number, splitRun.State.Variables["moves"].Number);
            Assert.Equal(CountItem(run.State, "food"), CountItem(splitRun.State, "food"));
            Assert.Equal(run.State.Variables["moon_phase"].Number, splitRun.State.Variables["moon_phase"].Number);
            Assert.Equal(run.State.Variables["felucca"].Number, splitRun.State.Variables["felucca"].Number);
            Assert.Equal(run.State.Variables["wind"].Text, splitRun.State.Variables["wind"].Text);

            // D) Continue pacing on Veramocor Island to confirm real Britannia wandering encounter fires (chance 0.03):
            bool sawWanderingFight = false;
            for (int leg = 0; leg < 6 && !sawWanderingFight; leg++)
            {
                string dir = leg % 2 == 0 ? "move north 1" : "move south 1";
                for (int s = 0; s < 10 && !sawWanderingFight; s++)
                {
                    IReadOnlyList<PlayFact> stepFacts = run.Execute(dir, DeterministicRandom.Shared);
                    if (stepFacts.OfType<FightFact>().Any())
                    {
                        sawWanderingFight = true;
                    }
                }
            }

            Assert.True(sawWanderingFight, "Expected a live wandering encounter on u4-unified:britannia.");

            // E) Push into terrain obstacle on Veramocor coast -> zero extra travel steps:
            for (int i = 0; i < 20; i++)
            {
                IReadOnlyList<PlayFact> facts = run.Execute("move east 1", DeterministicRandom.Shared);
                if (facts.Any(f => f is RefusedFact))
                {
                    long blockedSteps = run.State.ElapsedSteps;
                    decimal blockedMoves = run.State.Variables["moves"].Number;
                    IReadOnlyList<PlayFact> again = run.Execute("move east 1", DeterministicRandom.Shared);
                    Assert.Contains(again, f => f is RefusedFact);
                    Assert.Equal(blockedSteps, run.State.ElapsedSteps);
                    Assert.Equal(blockedMoves, run.State.Variables["moves"].Number);
                    break;
                }
            }
        });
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
              { "type": "monster", "id": "brigand", "name": "Brigand", "xp": 10, "tracks": { "hp": "8" }, "stats": { "str": 10 }, "actions": [{ "action": "strike", "damage": "1" }] },
              { "type": "monster", "id": "serpent", "name": "Serpent", "xp": 14, "tracks": { "hp": "10" }, "stats": { "str": 10 }, "actions": [{ "action": "strike", "damage": "1" }] },
              { "type": "combat", "id": "skirmish", "name": "Skirmish", "track": "hp", "defeated": "self.hp <= 0", "initiative": "self.str", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "round_seconds": 6, "round_limit": 10, "budget": [{ "id": "action", "per_turn": 1 }] }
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
              { "type": "encounter", "id": "land_patrol", "name": "Land Patrol", "monsters": [{ "monster": "ow-rules:brigand", "count": "1" }] },
              { "type": "encounter", "id": "sea_serpent", "name": "Sea Serpent", "monsters": [{ "monster": "ow-rules:serpent", "count": "1" }] },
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
                "type": "npc",
                "id": "avatar",
                "character": {
                  "name": "Avatar",
                  "levels": [{ "class": "ow-rules:traveler", "gain": 20 }],
                  "attributes": { "str": 14 },
                  "tracks": { "hp": { "current": 20, "max": 20 } }
                }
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

            command("board-balloon", () => {
              op({ op: "set_variable", variable: "ow-camp:transport", value: "balloon" });
            });

            command("enable-wilds", () => {
              op({ op: "set_variable", variable: "ow-camp:wilds_active", value: true });
            });
            """);
    }
}
