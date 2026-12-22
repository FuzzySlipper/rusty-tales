using System.Text;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Proofs for #11999: shared phase-ordered <c>MovementStep</c> pipeline across turn-grid,
/// stepped tactics (counted once), continuous 3D travel (fractional step persistence, zero steps on
/// idle/turn/wall-push, multi-cell crossing and interruption), surface-to-zone + transport-guarded
/// wandering, NPC motion, forced push, and the post-move <c>movement.committed</c> script event.
/// </summary>
public sealed class SharedMovementPipelineTests
{
    [Fact]
    public void MovementPipeline_Grid_SteppedTactics_And_Continuous_Parity_And_SingleStepCount()
    {
        // 1) Turn-grid run: step east until wandering fight triggers (or 6 steps max) -> record exact step index of seeded encounter!
        int gridFightStep = -1;
        long gridElapsedSteps;
        decimal gridMoves;
        decimal gridEveryTwo;
        using (TempModules scratch = new())
        {
            WriteParityFixture(scratch, "grid_road");
            Validate(scratch.Root, Path.Combine(scratch.Root, "mp-rules"), Path.Combine(scratch.Root, "mp-camp"));
            ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "mp-camp"), [scratch.Root], domains: TalesDomains.Default);
            Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
            RuleSet rules = set.Rules!;
            Definition gridCamp = rules.OfType(DefinitionTypes.Campaign).Single();

            CampaignRunner gridRun = new(rules, CampaignRunner.NewState(rules, gridCamp, CampaignRunner.StartingParty(rules, gridCamp)!, seed: 77));
            gridRun.Begin(DeterministicRandom.Shared);
            for (int i = 1; i <= 6 && !gridRun.IsAwaitingInput(); i++)
            {
                IReadOnlyList<PlayFact> stepFacts = gridRun.Execute("east", DeterministicRandom.Shared);
                if (stepFacts.OfType<FightFact>().Any())
                {
                    gridFightStep = i;
                    break;
                }
            }

            Assert.True(gridFightStep >= 1, "Expected seeded wandering fight within 6 steps.");
            gridElapsedSteps = gridRun.State.ElapsedSteps;
            gridMoves = gridRun.State.Variables["moves"].Number;
            gridEveryTwo = gridRun.State.Variables["every_two"].Number;
            Assert.Equal(gridFightStep, gridElapsedSteps);
            Assert.Equal((decimal)gridFightStep, gridMoves);
            Assert.Equal((decimal)(gridFightStep / 2), gridEveryTwo);
            Assert.Contains("party:walk:1", gridRun.State.Variables["hook_log"].Text, StringComparison.Ordinal);
        }

        // 2) Stepped tactics run: identical seed 77 -> StepParty counted ONCE (NOT twice!),
        //    identical periodic cadence per ElapsedStep, deterministic seeded wandering fight, and hook cause "tactics".
        int tacticsFightStep = -1;
        using (TempModules scratch = new())
        {
            WriteParityFixture(scratch, "tactics_road");
            Validate(scratch.Root, Path.Combine(scratch.Root, "mp-rules"), Path.Combine(scratch.Root, "mp-camp"));
            ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "mp-camp"), [scratch.Root], domains: TalesDomains.Default);
            Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
            RuleSet rules = set.Rules!;
            Definition tacticsCamp = rules.OfType(DefinitionTypes.Campaign).Single();

            CampaignRunner tacticsRun = new(rules, CampaignRunner.NewState(rules, tacticsCamp, CampaignRunner.StartingParty(rules, tacticsCamp)!, seed: 77));
            tacticsRun.Begin(DeterministicRandom.Shared);
            for (int i = 1; i <= 6 && !tacticsRun.IsAwaitingInput(); i++)
            {
                IReadOnlyList<PlayFact> stepFacts = tacticsRun.Execute("east", DeterministicRandom.Shared);
                if (stepFacts.OfType<FightFact>().Any())
                {
                    tacticsFightStep = i;
                    break;
                }
            }

            Assert.True(tacticsFightStep >= 1, "Expected seeded wandering fight in stepped tactics.");
            Assert.Equal(tacticsFightStep, tacticsRun.State.ElapsedSteps); // Counted ONCE per step, never twice!
            Assert.Equal((decimal)tacticsFightStep, tacticsRun.State.Variables["moves"].Number);
            Assert.Equal((decimal)(tacticsFightStep / 2), tacticsRun.State.Variables["every_two"].Number);
            Assert.Contains("party:tactics:1", tacticsRun.State.Variables["hook_log"].Text, StringComparison.Ordinal);

            // Replay with identical seed 77 produces identical fight step.
            CampaignRunner tacticsReplay = new(rules, CampaignRunner.NewState(rules, tacticsCamp, CampaignRunner.StartingParty(rules, tacticsCamp)!, seed: 77));
            tacticsReplay.Begin(DeterministicRandom.Shared);
            int replayFightStep = -1;
            for (int i = 1; i <= 6 && !tacticsReplay.IsAwaitingInput(); i++)
            {
                if (tacticsReplay.Execute("east", DeterministicRandom.Shared).OfType<FightFact>().Any())
                {
                    replayFightStep = i;
                    break;
                }
            }

            Assert.Equal(tacticsFightStep, replayFightStep);
        }

        // 3) Continuous 3D run (same seed 77, step_distance 1.0): 1-step east strides ->
        //    identical ElapsedSteps, moves, every_two, and identical seeded wandering fight step as turn-grid!
        using (TempModules scratch = new())
        {
            WriteParityFixture(scratch, "cont_road");
            Validate(scratch.Root, Path.Combine(scratch.Root, "mp-rules"), Path.Combine(scratch.Root, "mp-camp"));
            ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "mp-camp"), [scratch.Root], domains: TalesDomains.Default);
            Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
            RuleSet rules = set.Rules!;
            Definition contCamp = rules.OfType(DefinitionTypes.Campaign).Single();

            using EngineTestHost host = EngineTestHost.Create();
            host.Call(engine =>
            {
                CampaignRunner contRun = new(rules, CampaignRunner.NewState(rules, contCamp, CampaignRunner.StartingParty(rules, contCamp)!, seed: 77))
                {
                    SpatialBackend = new EngineSpatialBackend(engine.Spatial),
                };
                contRun.Begin(DeterministicRandom.Shared);
                int contFightStep = -1;
                for (int i = 1; i <= 6 && !contRun.IsAwaitingInput(); i++)
                {
                    IReadOnlyList<PlayFact> stepFacts = contRun.Execute("move east 1", DeterministicRandom.Shared);
                    if (stepFacts.OfType<FightFact>().Any())
                    {
                        contFightStep = i;
                        break;
                    }
                }

                Assert.Equal(gridFightStep, contFightStep);
                Assert.Equal(gridElapsedSteps, contRun.State.ElapsedSteps);
                Assert.Equal(gridMoves, contRun.State.Variables["moves"].Number);
                Assert.Equal(gridEveryTwo, contRun.State.Variables["every_two"].Number);
                Assert.Contains("party:continuous:1", contRun.State.Variables["hook_log"].Text, StringComparison.Ordinal);
            });
        }
    }

    [Fact]
    public void MovementPipeline_Continuous_BritanniaRoute_SplitSave_IdleZeroSteps_SurfaceAndTransportWandering_And_Interrupts()
    {
        using TempModules scratch = new();
        WriteBritanniaStyleFixture(scratch);
        Validate(scratch.Root, Path.Combine(scratch.Root, "br-rules"), Path.Combine(scratch.Root, "br-camp"));

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "br-camp"), [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.Find(DefinitionTypes.Campaign, "br-camp:br", out _)!;

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            // A) Uninterrupted baseline run (same command sequence as split-save: two 0.5 strides then 15× 1.0 strides):
            //    verify exact distance invariant (ElapsedSteps * step_distance + StepDistanceProgress == total travel distance),
            //    and exact Britannia cadence: moves each step, food/moon/wind at step 16 (and NOT at step 15)!
            CampaignRunner baseline = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 101))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            baseline.Begin(DeterministicRandom.Shared);
            double startX = ContinuousWorldDomain.StateOf(baseline.State.Domains).X;
            baseline.Execute("move east 0.6", DeterministicRandom.Shared);
            baseline.Execute("move east 0.6", DeterministicRandom.Shared);
            Assert.Equal(1, baseline.State.ElapsedSteps);
            while (baseline.State.ElapsedSteps < 15)
            {
                baseline.Execute("move east 1", DeterministicRandom.Shared);
            }

            Assert.Equal(15, baseline.State.ElapsedSteps);
            Assert.Equal(15m, baseline.State.Variables["moves"].Number);
            Assert.Equal(0m, baseline.State.Variables["food_ticks"].Number);
            Assert.Equal(0m, baseline.State.Variables["moon_ticks"].Number);
            Assert.Equal(0m, baseline.State.Variables["wind_ticks"].Number);

            int baseFullStrides = 0;
            while (baseline.State.ElapsedSteps < 16)
            {
                baseline.Execute("move east 1", DeterministicRandom.Shared);
                baseFullStrides++;
            }

            Assert.Equal(16, baseline.State.ElapsedSteps);
            Assert.Equal(16m, baseline.State.Variables["moves"].Number);
            Assert.Equal(1m, baseline.State.Variables["food_ticks"].Number);
            Assert.Equal(1m, baseline.State.Variables["moon_ticks"].Number);
            Assert.Equal(1m, baseline.State.Variables["wind_ticks"].Number);
            ContinuousPoseState basePose = ContinuousWorldDomain.StateOf(baseline.State.Domains);
            Assert.Equal(basePose.X - startX, baseline.State.ElapsedSteps + basePose.StepDistanceProgress, 3);

            // B) Waiting at rest (advances clock/fuel, NOT travel steps!), turning in place, pitching, and pushing against a solid wall accrue ZERO travel steps!
            CampaignRunner idleRun = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 101))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            idleRun.Begin(DeterministicRandom.Shared);
            long beforeWaitMs = StimulusEngine.CurrentGameMs(idleRun);
            idleRun.Execute("wait 10s", DeterministicRandom.Shared);
            Assert.True(StimulusEngine.CurrentGameMs(idleRun) > beforeWaitMs);
            Assert.Equal(0, idleRun.State.ElapsedSteps);

            idleRun.Execute("turn right", DeterministicRandom.Shared);
            idleRun.Execute("turn around", DeterministicRandom.Shared);
            idleRun.Execute("pitch up 15", DeterministicRandom.Shared);
            idleRun.Execute("pitch level", DeterministicRandom.Shared);
            Assert.Equal(0, idleRun.State.ElapsedSteps);

            // Pin against the solid west wall at x=0, then push west repeatedly -> zero post-collision displacement, zero travel steps, zero progress!
            ContinuousPoseState wallPose = ContinuousWorldDomain.StateOf(idleRun.State.Domains);
            wallPose.X = 0.45;
            idleRun.Execute("move west 1", DeterministicRandom.Shared); // Pins flush against west wall.
            double pinnedX = wallPose.X;
            double progressBeforePush = wallPose.StepDistanceProgress;
            long stepsBeforePush = idleRun.State.ElapsedSteps;
            for (int i = 0; i < 3; i++)
            {
                idleRun.Execute("move west 1", DeterministicRandom.Shared);
            }

            Assert.Equal(pinnedX, wallPose.X, 4);
            Assert.Equal(stepsBeforePush, idleRun.State.ElapsedSteps);
            Assert.Equal(progressBeforePush, wallPose.StepDistanceProgress, 6);

            // C) Split-save with partial step_progress (walk 0.6 stride -> save -> reload -> walk 0.6 stride -> same remaining strides):
            //    matches uninterrupted baseline identically!
            CampaignRunner splitStart = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 101))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            splitStart.Begin(DeterministicRandom.Shared);
            splitStart.Execute("move east 0.6", DeterministicRandom.Shared);
            Assert.Equal(0, splitStart.State.ElapsedSteps);
            double savedProgress = ContinuousWorldDomain.StateOf(splitStart.State.Domains).StepDistanceProgress;
            Assert.InRange(savedProgress, 0.35, 0.85);

            string saveJson = SaveFile.ToJson(splitStart.State, set);
            Assert.Contains("step_progress", saveJson, StringComparison.Ordinal);
            List<ModuleDiagnostic> loadProblems = [];
            CampaignState? reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "split.json", set, loadProblems);
            Assert.NotNull(reloadedState);
            Assert.Empty(loadProblems);

            CampaignRunner splitResumed = new(rules, reloadedState!)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            Assert.Equal(savedProgress, ContinuousWorldDomain.StateOf(splitResumed.State.Domains).StepDistanceProgress, 6);

            splitResumed.Execute("move east 0.6", DeterministicRandom.Shared);
            Assert.Equal(1, splitResumed.State.ElapsedSteps);
            Assert.Equal(1m, splitResumed.State.Variables["moves"].Number);

            while (splitResumed.State.ElapsedSteps < 15)
            {
                splitResumed.Execute("move east 1", DeterministicRandom.Shared);
            }

            for (int i = 0; i < baseFullStrides; i++)
            {
                splitResumed.Execute("move east 1", DeterministicRandom.Shared);
            }

            Assert.Equal(baseline.State.ElapsedSteps, splitResumed.State.ElapsedSteps);
            Assert.Equal(baseline.State.Variables["moves"].Number, splitResumed.State.Variables["moves"].Number);
            Assert.Equal(baseline.State.Variables["food_ticks"].Number, splitResumed.State.Variables["food_ticks"].Number);
            Assert.Equal(baseline.State.Variables["moon_ticks"].Number, splitResumed.State.Variables["moon_ticks"].Number);
            Assert.Equal(baseline.State.Variables["wind_ticks"].Number, splitResumed.State.Variables["wind_ticks"].Number);
            ContinuousPoseState splitPose = ContinuousWorldDomain.StateOf(splitResumed.State.Domains);
            Assert.Equal(splitPose.X - startX, splitResumed.State.ElapsedSteps + splitPose.StepDistanceProgress, 3);

            // D) Surface-to-zone wandering (`pose.SurfaceId` fallback -> "marsh" zone) AND independent transport `when` guards (`ship` vs `foot`):
            CampaignRunner marshRun = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 202))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            marshRun.Begin(DeterministicRandom.Shared);
            ContinuousPoseState marshPose = ContinuousWorldDomain.StateOf(marshRun.State.Domains);
            marshPose.X = 22.2;
            marshPose.Y = 3.0;
            marshPose.Z = 0.0;
            IReadOnlyList<PlayFact> marshFacts = marshRun.Execute("move east 1", DeterministicRandom.Shared);
            Assert.Equal("marsh", marshPose.SurfaceId);
            FightFact marshFight = Assert.Single(marshFacts.OfType<FightFact>());
            Assert.Equal("Marsh Slimes", marshFight.Encounter);

            // Enable wandering on the main wilds via variable guard: foot -> Land Orcs, ship -> Sea Pirates!
            CampaignRunner footWilds = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 202))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            footWilds.Begin(DeterministicRandom.Shared);
            footWilds.Execute("enable-wilds", DeterministicRandom.Shared);
            IReadOnlyList<PlayFact> footFacts = footWilds.Execute("move east 1", DeterministicRandom.Shared);
            Assert.Equal("Land Orcs", Assert.Single(footFacts.OfType<FightFact>()).Encounter);

            CampaignRunner shipWilds = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 202))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            shipWilds.Begin(DeterministicRandom.Shared);
            shipWilds.Execute("enable-wilds", DeterministicRandom.Shared);
            shipWilds.Execute("set-ship", DeterministicRandom.Shared);
            IReadOnlyList<PlayFact> shipFacts = shipWilds.Execute("move east 1", DeterministicRandom.Shared);
            Assert.Equal("Sea Pirates", Assert.Single(shipFacts.OfType<FightFact>()).Encounter);

            // E) Multi-step crossing & portal interruption: move across a portal trigger at x=28..29 ->
            //    relocates to shrine, halts remaining stride/triggers in old area, resets StepDistanceProgress to 0,
            //    and records interrupted=true on movement.committed!
            CampaignRunner portalRun = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 303))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            portalRun.Begin(DeterministicRandom.Shared);
            ContinuousPoseState portalPose = ContinuousWorldDomain.StateOf(portalRun.State.Domains);
            portalPose.X = 27.5;
            portalPose.Y = 3.0;
            portalPose.Z = 0.0;
            portalRun.Execute("move east 4", DeterministicRandom.Shared);
            Assert.Equal("br-camp:shrine", portalRun.State.Area.QualifiedId);
            Assert.Equal(0.0, ContinuousWorldDomain.StateOf(portalRun.State.Domains).StepDistanceProgress, 6);
            Assert.Contains("interrupted=true", portalRun.State.Variables["hook_log"].Text, StringComparison.Ordinal);
            Assert.Equal(0m, portalRun.State.Variables["post_portal_trap"].Number);
        });
    }

    [Fact]
    public void MovementPipeline_SteppedUnderworldsHazard_NpcMotion_And_ForcedPush()
    {
        using TempModules scratch = new();
        WriteUnderworldsHazardFixture(scratch);
        Validate(scratch.Root, Path.Combine(scratch.Root, "uw-rules"), Path.Combine(scratch.Root, "uw-camp"));

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "uw-camp"), [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 55));
        runner.Begin(DeterministicRandom.Shared);

        // 1) Forced push via script op -> raises movement.committed with cause="forced", steps=0, crossed_cells=[(2,1)]!
        runner.Execute("do-push", DeterministicRandom.Shared);
        Assert.Equal(2, runner.State.X);
        Assert.Equal(0, runner.State.ElapsedSteps);
        Assert.Contains("party:forced:0:2,1:false", runner.State.Variables["hook_log"].Text, StringComparison.Ordinal);

        // 2) NPC motion onto weighted pressure plate at (4,1): wait lets NPC body advance onto (4,1)
        //    -> plate fires, movement.committed sees mover="body:goblin", cause="character", steps=0,
        //    AND party ElapsedSteps / periodic moves stay untouched!
        long stepsBeforeNpc = runner.State.ElapsedSteps;
        decimal movesBeforeNpc = runner.State.Variables["moves"].Number;
        for (int i = 0; i < 6 && runner.State.Variables["plate_pressed"].Number == 0m; i++)
        {
            runner.Execute("wait 500ms", DeterministicRandom.Shared);
        }

        Assert.Equal(1m, runner.State.Variables["plate_pressed"].Number);
        Assert.Equal(stepsBeforeNpc, runner.State.ElapsedSteps);
        Assert.Equal(movesBeforeNpc, runner.State.Variables["moves"].Number);
        Assert.Contains("body:goblin:character:0", runner.State.Variables["hook_log"].Text, StringComparison.Ordinal);

        // 3) Stepped party movement into pit cell at (3,1) -> falls to lower_crypt, halts remaining phases
        //    (cell event on (3,1) does NOT fire after pit fall!), and movement.committed records interrupted=true!
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal("uw-camp:lower_crypt", runner.State.Area.QualifiedId);
        Assert.Equal(0m, runner.State.Variables["after_pit_event"].Number);
        Assert.Contains("party:tactics:1:3,1:true", runner.State.Variables["hook_log"].Text, StringComparison.Ordinal);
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

    private static string OpenGridMap(int width, int height)
    {
        List<string> rows = [];
        string hBorder = "+" + string.Concat(Enumerable.Repeat("--+", width));
        string hOpen = "+" + string.Concat(Enumerable.Repeat("  +", width));
        string cOpen = "|" + string.Concat(Enumerable.Repeat("   ", width - 1)) + "  |";
        rows.Add(hBorder);
        for (int y = 0; y < height; y++)
        {
            rows.Add(cOpen);
            rows.Add(y == height - 1 ? hBorder : hOpen);
        }

        return "[" + string.Join(", ", rows.Select(r => $"\"{r}\"")) + "]";
    }

    private static void WriteParityFixture(TempModules scratch, string startArea)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        scratch.Manifest("mp-rules", """
            { "format": 1, "id": "mp-rules", "kind": "ruleset", "version": "0.1.0", "title": "MP Rules", "requires": [], "provenance": "Test." }
            """);
        scratch.Write(Path.Combine("mp-rules", "rules.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "action", "id": "strike", "name": "Strike", "cost": { "action": 1 }, "target": "enemy", "parameters": ["damage"], "always": [{ "op": "damage", "to": "target", "amount": "use.damage" }] },
              { "type": "class", "id": "walker", "name": "Walker", "levels": [{ "xp": 0, "hp": "12" }], "actions": [{ "action": "strike", "damage": "2" }] },
              { "type": "character", "id": "scout", "name": "Scout", "vitals": { "tracks": { "hp": "6" } }, "stats": { "str": 8 }, "combat": { "xp": 5, "actions": [{ "action": "strike", "damage": "1" }] } },
              { "type": "combat", "id": "skirmish", "name": "Skirmish", "track": "hp", "defeated": "self.hp <= 0", "dead": "never", "initiative": "self.str", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "round_seconds": 6, "round_limit": 10, "budget": [{ "id": "action", "per_turn": 1 }] },
              {
                "type": "body",
                "id": "party_body",
                "name": "Party",
                "size": 1,
                "step_ms": 300,
                "turn_ms": 150,
                "faction": "party"
              }
            ]
            """);
        scratch.Manifest("mp-camp", """
            {
              "format": 1,
              "id": "mp-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "MP Camp",
              "requires": [
                { "id": "mp-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/hooks.ts"] }
            }
            """);
        string map10x3 = OpenGridMap(10, 3);
        scratch.Write(Path.Combine("mp-camp", "world.json"), $$"""
            [
              { "type": "variable", "id": "moves", "value_type": "number", "initial": 0 },
              { "type": "variable", "id": "every_two", "value_type": "number", "initial": 0 },
              { "type": "variable", "id": "hook_log", "value_type": "text", "initial": "''" },
              { "type": "encounter", "id": "scout_patrol", "name": "Scout Patrol", "members": [{ "character": "mp-rules:scout", "count": "1" }] },
              { "type": "event", "id": "tick_move", "kind": "set", "variable": "moves", "value": "campaign.var.moves + 1" },
              { "type": "event", "id": "tick_two", "kind": "set", "variable": "every_two", "value": "campaign.var.every_two + 1" },
              {
                "type": "area",
                "id": "grid_road",
                "name": "Grid Road",
                "map": {{map10x3}},
                "clock": { "mode": "turn" },
                "wandering": { "chance": 0.5, "every": 1, "combat": "mp-rules:skirmish", "encounters": [{ "encounter": "scout_patrol", "weight": 1 }] },
                "entries": { "start": { "at": [1, 1], "facing": "east" } }
              },
              {
                "type": "area",
                "id": "tactics_road",
                "name": "Tactics Road",
                "map": {{map10x3}},
                "clock": { "mode": "stepped" },
                "wandering": { "chance": 0.5, "every": 1, "combat": "mp-rules:skirmish", "encounters": [{ "encounter": "scout_patrol", "weight": 1 }] },
                "entries": { "start": { "at": [1, 1], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "tactics_road_plan",
                "area": "tactics_road",
                "bodies": [{ "id": "party", "body": "mp-rules:party_body", "name": "Walker", "party": true }]
              },
              {
                "type": "area",
                "id": "cont_road",
                "name": "Continuous Road",
                "renderer": "place_mesh",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [14, 6, 4] },
                  "walk_speed": 4.0,
                  "step_stride": 1.05,
                  "step_distance": 1.0,
                  "step_mode": "distance"
                },
                "place_mesh": {
                  "materials": [{ "id": "stone", "color": "#888888" }],
                  "parts": [{ "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [14, 6, 0] }] }]
                },
                "wandering": { "chance": 0.5, "every": 1, "combat": "mp-rules:skirmish", "encounters": [{ "encounter": "scout_patrol", "weight": 1 }] },
                "entries": { "start": { "at": [1, 2], "pos": [1.5, 2.5, 0.0], "facing": "east", "yaw": 90 } }
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Walker",
                "vitals": { "tracks": { "hp": { "current": 12, "max": 12 } } },
                "stats": { "str": 10 },
                "progression": { "levels": [{ "class": "mp-rules:walker", "gain": 12 }] }
              },
              {
                "type": "campaign",
                "id": "mp",
                "name": "MP Camp",
                "start": { "area": "{{startArea}}", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "step_events": [
                  { "every": 1, "event": "tick_move" },
                  { "every": 2, "event": "tick_two" }
                ],
                "starting_party": ["hero"]
              }
            ]
            """);
        scratch.Write(Path.Combine("mp-camp", "scripts", "hooks.ts"), """
            on("movement.committed", (e) => {
              const prev = String(read("vars.hook_log") ?? "");
              const entry = `${e.mover}:${e.cause}:${e.steps}`;
              op({ op: "set_variable", variable: "mp-camp:hook_log", value: prev ? prev + "|" + entry : entry });
            });
            """);
    }

    private static void WriteBritanniaStyleFixture(TempModules scratch)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        scratch.Manifest("br-rules", """
            { "format": 1, "id": "br-rules", "kind": "ruleset", "version": "0.1.0", "title": "Britannia Rules", "requires": [], "provenance": "Test." }
            """);
        scratch.Write(Path.Combine("br-rules", "rules.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "action", "id": "strike", "name": "Strike", "cost": { "action": 1 }, "target": "enemy", "parameters": ["damage"], "always": [{ "op": "damage", "to": "target", "amount": "use.damage" }] },
              { "type": "class", "id": "avatar", "name": "Avatar", "levels": [{ "xp": 0, "hp": "20" }], "actions": [{ "action": "strike", "damage": "3" }] },
              { "type": "character", "id": "orc", "name": "Orc", "vitals": { "tracks": { "hp": "8" } }, "stats": { "str": 10 }, "combat": { "xp": 10, "actions": [{ "action": "strike", "damage": "1" }] } },
              { "type": "character", "id": "pirate", "name": "Pirate", "vitals": { "tracks": { "hp": "10" } }, "stats": { "str": 10 }, "combat": { "xp": 12, "actions": [{ "action": "strike", "damage": "1" }] } },
              { "type": "character", "id": "slime", "name": "Slime", "vitals": { "tracks": { "hp": "6" } }, "stats": { "str": 6 }, "combat": { "xp": 8, "actions": [{ "action": "strike", "damage": "1" }] } },
              { "type": "combat", "id": "skirmish", "name": "Skirmish", "track": "hp", "defeated": "self.hp <= 0", "dead": "never", "initiative": "self.str", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "round_seconds": 6, "round_limit": 10, "budget": [{ "id": "action", "per_turn": 1 }] }
            ]
            """);
        scratch.Manifest("br-camp", """
            {
              "format": 1,
              "id": "br-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Britannia Route",
              "requires": [
                { "id": "br-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/route.ts"] }
            }
            """);
        scratch.Write(Path.Combine("br-camp", "world.json"), """
            [
              { "type": "variable", "id": "moves", "value_type": "number", "initial": 0 },
              { "type": "variable", "id": "food_ticks", "value_type": "number", "initial": 0 },
              { "type": "variable", "id": "moon_ticks", "value_type": "number", "initial": 0 },
              { "type": "variable", "id": "wind_ticks", "value_type": "number", "initial": 0 },
              { "type": "variable", "id": "transport", "value_type": "text", "initial": "'foot'" },
              { "type": "variable", "id": "wilds_active", "value_type": "boolean", "initial": false },
              { "type": "variable", "id": "post_portal_trap", "value_type": "number", "initial": 0 },
              { "type": "variable", "id": "hook_log", "value_type": "text", "initial": "''" },
              { "type": "encounter", "id": "land_enc", "name": "Land Orcs", "members": [{ "character": "br-rules:orc", "count": "1" }] },
              { "type": "encounter", "id": "sea_enc", "name": "Sea Pirates", "members": [{ "character": "br-rules:pirate", "count": "1" }] },
              { "type": "encounter", "id": "marsh_enc", "name": "Marsh Slimes", "members": [{ "character": "br-rules:slime", "count": "1" }] },
              { "type": "event", "id": "move_tick", "kind": "set", "variable": "moves", "value": "campaign.var.moves + 1" },
              { "type": "event", "id": "food_upkeep", "kind": "set", "variable": "food_ticks", "value": "campaign.var.food_ticks + 1" },
              { "type": "event", "id": "moon_tick", "kind": "set", "variable": "moon_ticks", "value": "campaign.var.moon_ticks + 1" },
              { "type": "event", "id": "wind_tick", "kind": "set", "variable": "wind_ticks", "value": "campaign.var.wind_ticks + 1" },
              { "type": "event", "id": "shrine_portal_evt", "kind": "teleport", "area": "shrine", "entry": "start" },
              { "type": "event", "id": "trap_evt", "kind": "set", "variable": "post_portal_trap", "value": "campaign.var.post_portal_trap + 1" },
              {
                "type": "area",
                "id": "britannia",
                "name": "Britannia",
                "renderer": "place_mesh",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [36, 8, 4] },
                  "walk_speed": 4.0,
                  "step_stride": 1.05,
                  "step_distance": 1.0,
                  "step_mode": "distance",
                  "surfaces": [
                    { "id": "marsh", "min": [22, 0, -0.5], "max": [26, 8, 0.5] }
                  ]
                },
                "place_mesh": {
                  "materials": [{ "id": "grass", "color": "#447744" }, { "id": "wall", "color": "#666666" }],
                  "parts": [
                    { "id": "ground", "material": "grass", "boxes": [{ "min": [0, 0, -0.5], "max": [36, 8, 0] }] },
                    { "id": "west_wall", "material": "wall", "boxes": [{ "min": [-1, 0, 0], "max": [0, 8, 4] }] }
                  ],
                  "triggers": [
                    { "id": "shrine_gate", "kind": "portal", "min": [28, 0, 0], "max": [29, 8, 3], "event": "shrine_portal_evt" },
                    { "id": "after_gate", "kind": "plate", "min": [30, 0, 0], "max": [31, 8, 3], "event": "trap_evt" }
                  ]
                },
                "wandering": {
                  "chance": 1.0,
                  "every": 1,
                  "combat": "br-rules:skirmish",
                  "encounters": [
                    { "encounter": "land_enc", "weight": 1, "when": "campaign.var.wilds_active and campaign.var.transport == 'foot'" },
                    { "encounter": "sea_enc", "weight": 1, "when": "campaign.var.wilds_active and campaign.var.transport == 'ship'" }
                  ],
                  "zones": {
                    "marsh": {
                      "chance": 1.0,
                      "every": 1,
                      "encounters": [{ "encounter": "marsh_enc", "weight": 1 }]
                    }
                  }
                },
                "entries": { "start": { "at": [1, 3], "pos": [1.5, 3.0, 0.0], "facing": "east", "yaw": 90 } }
              },
              {
                "type": "area",
                "id": "shrine",
                "name": "Shrine",
                "renderer": "place_mesh",
                "clock": { "mode": "real_time" },
                "continuous": { "bounds": { "min": [0, 0, 0], "max": [8, 8, 4] } },
                "place_mesh": {
                  "materials": [{ "id": "stone", "color": "#999999" }],
                  "parts": [{ "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [8, 8, 0] }] }]
                },
                "entries": { "start": { "at": [2, 2], "pos": [2.0, 2.0, 0.0], "facing": "north", "yaw": 0 } }
              },
              {
                "type": "character",
                "id": "avatar",
                "name": "Avatar",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 14 },
                "progression": { "levels": [{ "class": "br-rules:avatar", "gain": 20 }] }
              },
              {
                "type": "campaign",
                "id": "br",
                "name": "Britannia",
                "start": { "area": "britannia", "entry": "start" },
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
        scratch.Write(Path.Combine("br-camp", "scripts", "route.ts"), """
            command("set-ship", () => {
              op({ op: "set_variable", variable: "br-camp:transport", value: "ship" });
            });

            command("enable-wilds", () => {
              op({ op: "set_variable", variable: "br-camp:wilds_active", value: true });
            });

            on("movement.committed", (e) => {
              const prev = String(read("vars.hook_log") ?? "");
              const entry = `${e.mover}:${e.cause}:${e.steps}:interrupted=${e.interrupted}`;
              op({ op: "set_variable", variable: "br-camp:hook_log", value: prev ? prev + "|" + entry : entry });
            });
            """);
    }

    private static void WriteUnderworldsHazardFixture(TempModules scratch)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        scratch.Manifest("uw-rules", """
            { "format": 1, "id": "uw-rules", "kind": "ruleset", "version": "0.1.0", "title": "UW Rules", "requires": [], "provenance": "Test." }
            """);
        scratch.Write(Path.Combine("uw-rules", "rules.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "class", "id": "delver", "name": "Delver", "levels": [{ "xp": 0, "hp": "20" }] },
              {
                "type": "body",
                "id": "party_body",
                "name": "Delver",
                "size": 1,
                "step_ms": 300,
                "turn_ms": 150,
                "faction": "party"
              },
              {
                "type": "body",
                "id": "goblin_body",
                "name": "Goblin",
                "size": 1,
                "step_ms": 300,
                "turn_ms": 150,
                "faction": "enemy"
              }
            ]
            """);
        scratch.Manifest("uw-camp", """
            {
              "format": 1,
              "id": "uw-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "UW Hazard",
              "requires": [
                { "id": "uw-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/uw.ts"] }
            }
            """);
        string map8x3 = OpenGridMap(8, 3);
        string map5x5 = OpenGridMap(5, 5);
        scratch.Write(Path.Combine("uw-camp", "world.json"), $$"""
            [
              { "type": "variable", "id": "moves", "value_type": "number", "initial": 0 },
              { "type": "variable", "id": "plate_pressed", "value_type": "number", "initial": 0 },
              { "type": "variable", "id": "after_pit_event", "value_type": "number", "initial": 0 },
              { "type": "variable", "id": "hook_log", "value_type": "text", "initial": "''" },
              { "type": "event", "id": "tick_move", "kind": "set", "variable": "moves", "value": "campaign.var.moves + 1" },
              { "type": "event", "id": "plate_evt", "kind": "set", "variable": "plate_pressed", "value": "1" },
              { "type": "event", "id": "after_pit_evt", "kind": "set", "variable": "after_pit_event", "value": "1" },
              {
                "type": "area",
                "id": "upper_crypt",
                "name": "Upper Crypt",
                "map": {{map8x3}},
                "clock": { "mode": "stepped" },
                "cells": [
                  {
                    "at": [3, 1],
                    "event": "after_pit_evt",
                    "pit": { "to_area": "lower_crypt", "to_at": [2, 2], "text": "You plunge into the crypt!" }
                  }
                ],
                "triggers": [
                  { "id": "plate_a", "at": [4, 1], "weight_triggered": true, "event": "plate_evt" }
                ],
                "entries": { "start": { "at": [1, 1], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "upper_plan",
                "area": "upper_crypt",
                "bodies": [
                  { "id": "party", "body": "uw-rules:party_body", "name": "Delver", "party": true },
                  { "id": "goblin", "body": "uw-rules:goblin_body", "name": "Goblin", "at": [5, 1], "facing": "west", "route": [[5, 1], [4, 1]] }
                ]
              },
              {
                "type": "area",
                "id": "lower_crypt",
                "name": "Lower Crypt",
                "map": {{map5x5}},
                "clock": { "mode": "stepped" },
                "entries": { "drop": { "at": [2, 2], "facing": "north" } }
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Delver",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 12 },
                "progression": { "levels": [{ "class": "uw-rules:delver", "gain": 20 }] }
              },
              {
                "type": "campaign",
                "id": "uw",
                "name": "UW Hazard",
                "start": { "area": "upper_crypt", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "step_events": [{ "every": 1, "event": "tick_move" }],
                "starting_party": ["hero"]
              }
            ]
            """);
        scratch.Write(Path.Combine("uw-camp", "scripts", "uw.ts"), """
            command("do-push", () => {
              op({ op: "push_party", direction: "east", distance: 1 });
            });

            on("movement.committed", (e) => {
              const prev = String(read("vars.hook_log") ?? "");
              const cells = e.crossed_cells.map(c => `${c.x},${c.y}`).join(";");
              const entry = `${e.mover}:${e.cause}:${e.steps}:${cells}:${e.interrupted}`;
              op({ op: "set_variable", variable: "uw-camp:hook_log", value: prev ? prev + "|" + entry : entry });
            });
            """);
    }

    [Fact]
    public void MovementPipeline_ReviewRegressions_SubStepDistance_SameAreaTeleport_ParametricOrder_ExactProgress_And_SectorExit()
    {
        using TempModules scratch = new();
        WriteReviewRegressionsFixture(scratch);
        Validate(scratch.Root, Path.Combine(scratch.Root, "rv-rules"), Path.Combine(scratch.Root, "rv-camp"));

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "rv-camp"), [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            // R11999-1: Valid step_distance 0.025 (< 0.05) is honored verbatim (40 steps per 1.0u, NOT clamped to 0.05/20).
            CampaignRunner fineRun = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 11))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            fineRun.Begin(DeterministicRandom.Shared);
            ContinuousPoseState finePose = ContinuousWorldDomain.StateOf(fineRun.State.Domains);
            double fineStartX = finePose.X;
            fineRun.Execute("move east 1", DeterministicRandom.Shared);
            double fineDist = finePose.X - fineStartX;
            int expectedFineSteps = (int)Math.Floor((fineDist + 1e-9) / 0.025);
            Assert.True(expectedFineSteps >= 35, $"Expected ~40 steps for ~1u at step_distance=0.025, moved {fineDist}u ({expectedFineSteps} steps).");
            Assert.Equal(expectedFineSteps, fineRun.State.ElapsedSteps);
            Assert.Equal((decimal)expectedFineSteps, fineRun.State.Variables["moves"].Number);

            // R11999-2 (continuous): Same-area teleport portal + overlapping second trigger at departure + timed move with ticks remaining.
            // Must land at exact arrival entry [1.5, 5.5, 0.0], NOT fire overlapping departure trigger, and NOT move past arrival!
            CampaignRunner tpRun = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 12))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            tpRun.Begin(DeterministicRandom.Shared);
            tpRun.Execute("go-same-area-hall", DeterministicRandom.Shared);
            ContinuousPoseState tpPose = ContinuousWorldDomain.StateOf(tpRun.State.Domains);
            Assert.Equal("rv-camp:same_hall", tpRun.State.Area.QualifiedId);
            tpRun.Execute("move east 1000ms", DeterministicRandom.Shared);
            Assert.Equal("rv-camp:same_hall", tpRun.State.Area.QualifiedId);
            Assert.Equal(1.5, tpPose.X, 3);
            Assert.Equal(5.5, tpPose.Y, 3);
            Assert.Equal(0m, tpRun.State.Variables["overlap_fired"].Number);
            Assert.Equal(0m, tpRun.State.Variables["post_portal_fired"].Number);
            Assert.Contains("interrupted=true", tpRun.State.Variables["hook_log"].Text, StringComparison.Ordinal);

            // R11999-2 (grid transport): Speed-2 overhead transport hitting a same-area teleport with the same facing stops at destination!
            CampaignRunner trRun = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 13))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            trRun.Begin(DeterministicRandom.Shared);
            trRun.Execute("go-grid-transport", DeterministicRandom.Shared);
            Assert.Equal("rv-camp:west_sector", trRun.State.Area.QualifiedId);
            Assert.Equal(1, trRun.State.X);
            Assert.Equal(1, trRun.State.Y);
            trRun.Execute("east", DeterministicRandom.Shared); // Steps onto (2,1) same-area teleport -> (5,1) facing east; must NOT continue to (6,1)!
            Assert.Equal(5, trRun.State.X);
            Assert.Equal(1, trRun.State.Y);

            // R11999-3 (Case A): step_distance 0.5, progress 0.48, single resolved segment x=5.96 -> 6.04 crossing cell 5 -> cell 6 (pit in cell 6).
            // Threshold at x=5.98 (cell 5) MUST run periodic move_tick BEFORE cell 6's pit drops the party!
            CampaignRunner orderRun = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 14))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            orderRun.Begin(DeterministicRandom.Shared);
            orderRun.Execute("go-parametric-hall", DeterministicRandom.Shared);
            ContinuousPoseState orderPose = ContinuousWorldDomain.StateOf(orderRun.State.Domains);
            orderPose.X = 5.96;
            orderPose.Y = 2.5;
            orderPose.Z = 0.0;
            orderPose.Yaw = 90.0;
            orderPose.StepDistanceProgress = 0.48;
            orderRun.State.X = 5;
            orderRun.State.Y = 2;
            orderRun.State.Variables["moves"] = Kernel.Expressions.Value.Of(0m);
            orderRun.State.ElapsedSteps = 0;
            orderRun.Execute("move east 50ms", DeterministicRandom.Shared);
            // Walk speed 20.0, clock step_ms 50 -> 1 single resolved solver segment crossing x=5.98 (step 1 in cell 5!) then cell 6 pit!
            Assert.Equal("rv-camp:fine_road", orderRun.State.Area.QualifiedId); // Dropped by cell 6 pit!
            Assert.Equal(1m, orderRun.State.Variables["moves"].Number); // Step 1 ran at x=5.98 BEFORE cell 6 pit!

            // R11999-3 (Case B): Single resolved multi-cell segment x=5.5 -> ~7.5 (walk_speed 20, clock step_ms 120)
            // with step threshold at x=5.9 (progress 0.1, step_distance 0.5), thin portal at x=[6.2, 6.4], and post-portal trap at x=[7.0, 7.4].
            // Thin portal crossed mid-segment MUST fire, threshold before portal MUST fire, post-portal trap MUST NOT fire,
            // and movement.committed MUST report reached prefix end/distance (NOT full solver distance)!
            CampaignRunner thinRun = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 15))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            thinRun.Begin(DeterministicRandom.Shared);
            thinRun.Execute("go-thin-portal-hall", DeterministicRandom.Shared);
            ContinuousPoseState thinPose = ContinuousWorldDomain.StateOf(thinRun.State.Domains);
            thinPose.X = 5.5;
            thinPose.Y = 2.5;
            thinPose.Z = 0.0;
            thinPose.Yaw = 90.0;
            thinPose.StepDistanceProgress = 0.1; // Next step threshold at +0.4u -> x=5.9 (before thin portal [6.2, 6.4])!
            thinRun.State.X = 5;
            thinRun.State.Y = 2;
            thinRun.State.Variables["moves"] = Kernel.Expressions.Value.Of(0m);
            thinRun.State.Variables["hook_log"] = Kernel.Expressions.Value.Of("");
            thinRun.State.ElapsedSteps = 0;
            thinRun.Execute("move east 50ms", DeterministicRandom.Shared);
            Assert.Equal("rv-camp:fine_road", thinRun.State.Area.QualifiedId); // Thin portal [6.2, 6.4] caught mid-segment!
            Assert.Equal(1m, thinRun.State.Variables["moves"].Number); // Pre-portal threshold at x=5.9 fired!
            Assert.Equal(0m, thinRun.State.Variables["post_portal_fired"].Number); // Post-portal trap at [7.0, 7.4] did NOT fire!
            // Hook distance must reflect reached prefix (~0.7u to portal at 6.2), NOT full ~2.4u solver segment!
            string thinHook = thinRun.State.Variables["hook_log"].Text;
            Assert.Contains("interrupted=true", thinHook, StringComparison.Ordinal);
            Assert.Contains("to=6.2", thinHook, StringComparison.Ordinal);

            // R11999-3 (Case C): Non-relocating dialogue trigger at x=[6.2, 6.4] on a single resolved multi-cell segment
            // keeps live pose on-path at the trigger entry (~6.2, NOT snapped to cell center 6.5 and NOT at 7.5)!
            CampaignRunner dlgSegRun = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 16))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            dlgSegRun.Begin(DeterministicRandom.Shared);
            dlgSegRun.Execute("go-thin-portal-hall", DeterministicRandom.Shared);
            ContinuousPoseState dlgPose = ContinuousWorldDomain.StateOf(dlgSegRun.State.Domains);
            dlgPose.X = 5.5;
            dlgPose.Y = 5.5; // Lane y=5.5 hits thin dialogue menu trigger at x=[6.2, 6.4], y=[4.5, 6.5]!
            dlgPose.Z = 0.0;
            dlgPose.Yaw = 90.0;
            dlgPose.StepDistanceProgress = 0.0;
            dlgSegRun.State.X = 5;
            dlgSegRun.State.Y = 5;
            dlgSegRun.Execute("move east 50ms", DeterministicRandom.Shared);
            Assert.True(dlgSegRun.IsAwaitingInput());
            Assert.InRange(dlgPose.X, 6.19, 6.25); // On-path at trigger entry, NOT snapped to 6.5 or 7.5!
            Assert.Equal(5.5, dlgPose.Y, 3);

            // R11999-4: Exact IEEE-754 float-precision split-save round-trip (no 6-digit rounding!).
            // First segment leaves 0.10000002384185791; saving & reloading preserves full precision so adding 0.8999999761581421 crosses 1.0!
            CampaignRunner fpRun = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 17))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            fpRun.Begin(DeterministicRandom.Shared);
            fpRun.Execute("go-same-area-hall", DeterministicRandom.Shared);
            ContinuousPoseState fpPose = ContinuousWorldDomain.StateOf(fpRun.State.Domains);
            const double exactPartial = 0.10000002384185791;
            fpPose.StepDistanceProgress = exactPartial;
            string fpSave = SaveFile.ToJson(fpRun.State, set);
            List<ModuleDiagnostic> fpProblems = [];
            CampaignState? fpLoaded = SaveFile.Read(Encoding.UTF8.GetBytes(fpSave), "fp.json", set, fpProblems);
            Assert.NotNull(fpLoaded);
            Assert.Empty(fpProblems);
            double restoredPartial = ContinuousWorldDomain.StateOf(fpLoaded!.Domains).StepDistanceProgress;
            Assert.Equal(exactPartial, restoredPartial);
            Assert.True(restoredPartial + 0.8999999761581421 >= 1.0);

            // R11999-5: Sector exit from west_sector (7, 1) east into east_sector (0, 1) reports
            // source area ("rv-camp:west_sector"), source from (7, 1), destination to (0, 1), crossed_cells [(0, 1)], distance 1!
            CampaignRunner secRun = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 18))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            secRun.Begin(DeterministicRandom.Shared);
            secRun.Execute("go-sector-edge", DeterministicRandom.Shared);
            Assert.Equal("rv-camp:west_sector", secRun.State.Area.QualifiedId);
            Assert.Equal(7, secRun.State.X);
            Assert.Equal(1, secRun.State.Y);
            secRun.State.Variables["hook_log"] = Kernel.Expressions.Value.Of("");
            secRun.Execute("east", DeterministicRandom.Shared);
            Assert.Equal("rv-camp:east_sector", secRun.State.Area.QualifiedId);
            Assert.Equal(0, secRun.State.X);
            Assert.Equal(1, secRun.State.Y);
            string secHook = secRun.State.Variables["hook_log"].Text;
            Assert.Contains("cause=sector_exit", secHook, StringComparison.Ordinal);
            Assert.Contains("area=rv-camp:west_sector", secHook, StringComparison.Ordinal);
            Assert.Contains("from=7,1", secHook, StringComparison.Ordinal);
            Assert.Contains("to=0,1", secHook, StringComparison.Ordinal);
            Assert.Contains("cells=0,1", secHook, StringComparison.Ordinal);
            Assert.Contains("dist=1", secHook, StringComparison.Ordinal);
        });
    }

    private static void WriteReviewRegressionsFixture(TempModules scratch)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        scratch.Manifest("rv-rules", """
            { "format": 1, "id": "rv-rules", "kind": "ruleset", "version": "0.1.0", "title": "RV Rules", "requires": [], "provenance": "Test." }
            """);
        scratch.Write(Path.Combine("rv-rules", "rules.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "class", "id": "runner", "name": "Runner", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "transport", "id": "steed", "name": "Steed", "speed": 2, "terrain": "all", "allow_indoor": true }
            ]
            """);
        scratch.Manifest("rv-camp", """
            {
              "format": 1,
              "id": "rv-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "RV Camp",
              "requires": [
                { "id": "rv-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/rv.ts"] }
            }
            """);
        // Open 8x3 sector maps where west_sector has open east edge at (7, 1) and east_sector has open west edge at (0, 1).
        string westMap = """
            [
              "+--+--+--+--+--+--+--+--+",
              "|                       |",
              "+  +  +  +  +  +  +  +  +",
              "|                        ",
              "+  +  +  +  +  +  +  +  +",
              "|                       |",
              "+--+--+--+--+--+--+--+--+"
            ]
            """;
        string eastMap = """
            [
              "+--+--+--+--+--+--+--+--+",
              "|                       |",
              "+  +  +  +  +  +  +  +  +",
              "                        |",
              "+  +  +  +  +  +  +  +  +",
              "|                       |",
              "+--+--+--+--+--+--+--+--+"
            ]
            """;
        scratch.Write(Path.Combine("rv-camp", "world.json"), $$"""
            [
              { "type": "variable", "id": "moves", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "overlap_fired", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "post_portal_fired", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "hook_log", "value_type": "text", "initial": "''" },
              { "type": "event", "id": "tick_move", "kind": "set", "variable": "moves", "value": "campaign.var.moves + 1" },
              { "type": "event", "id": "overlap_evt", "kind": "set", "variable": "overlap_fired", "value": "campaign.var.overlap_fired + 1" },
              { "type": "event", "id": "post_portal_evt", "kind": "set", "variable": "post_portal_fired", "value": "campaign.var.post_portal_fired + 1" },
              { "type": "event", "id": "same_area_tp", "kind": "teleport", "area": "same_hall", "entry": "arrival" },
              { "type": "event", "id": "grid_same_tp", "kind": "teleport", "area": "west_sector", "entry": "tp_dest" },
              { "type": "event", "id": "thin_tp", "kind": "teleport", "area": "fine_road", "entry": "start" },
              { "type": "event", "id": "thin_menu", "kind": "menu", "text": "Halt!", "options": [{ "label": "Ok", "next": "thin_done" }] },
              { "type": "event", "id": "thin_done", "kind": "text", "text": "Done." },
              { "type": "event", "id": "to_same_hall", "kind": "teleport", "area": "same_hall", "entry": "start" },
              { "type": "event", "id": "to_param_hall", "kind": "teleport", "area": "param_hall", "entry": "start" },
              { "type": "event", "id": "to_thin_hall", "kind": "teleport", "area": "thin_hall", "entry": "start" },
              { "type": "event", "id": "to_west_transport", "kind": "teleport", "area": "west_sector", "entry": "start", "next": "mount_steed" },
              { "type": "event", "id": "mount_steed", "kind": "transport", "transport": "rv-rules:steed" },
              { "type": "event", "id": "to_west_edge", "kind": "teleport", "area": "west_sector", "entry": "east_edge" },
              {
                "type": "area",
                "id": "fine_road",
                "name": "Fine Road",
                "renderer": "place_mesh",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [12, 6, 4] },
                  "walk_speed": 4.0,
                  "step_stride": 1.05,
                  "step_distance": 0.025,
                  "step_mode": "distance"
                },
                "place_mesh": {
                  "materials": [{ "id": "stone", "color": "#888888" }],
                  "parts": [{ "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [12, 6, 0] }] }]
                },
                "entries": { "start": { "at": [1, 2], "pos": [1.5, 2.5, 0.0], "facing": "east", "yaw": 90 } }
              },
              {
                "type": "area",
                "id": "same_hall",
                "name": "Same Area Hall",
                "renderer": "place_mesh",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [12, 8, 4] },
                  "walk_speed": 4.0,
                  "step_distance": 1.0,
                  "step_mode": "distance"
                },
                "place_mesh": {
                  "materials": [{ "id": "stone", "color": "#888888" }],
                  "parts": [{ "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [12, 8, 0] }] }],
                  "triggers": [
                    { "id": "portal_a", "kind": "portal", "min": [2.2, 0.5, 0], "max": [3.2, 3.5, 3], "event": "same_area_tp" },
                    { "id": "overlap_b", "kind": "plate", "min": [2.2, 0.5, 0], "max": [3.2, 3.5, 3], "event": "overlap_evt" },
                    { "id": "after_c", "kind": "plate", "min": [3.5, 0.5, 0], "max": [4.5, 3.5, 3], "event": "post_portal_evt" }
                  ]
                },
                "entries": {
                  "start": { "at": [1, 2], "pos": [1.5, 2.0, 0.0], "facing": "east", "yaw": 90 },
                  "arrival": { "at": [1, 5], "pos": [1.5, 5.5, 0.0], "facing": "east", "yaw": 90 }
                }
              },
              {
                "type": "area",
                "id": "param_hall",
                "name": "Parametric Hall",
                "renderer": "place_mesh",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [12, 6, 4] },
                  "walk_speed": 20.0,
                  "step_distance": 0.5,
                  "step_mode": "distance"
                },
                "place_mesh": {
                  "materials": [{ "id": "stone", "color": "#888888" }],
                  "parts": [{ "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [12, 6, 0] }] }]
                },
                "cells": [
                  { "at": [6, 2], "pit": { "to_area": "fine_road", "to_at": [1, 2], "text": "Pit!" } }
                ],
                "entries": { "start": { "at": [5, 2], "pos": [5.5, 2.5, 0.0], "facing": "east", "yaw": 90 } }
              },
              {
                "type": "area",
                "id": "thin_hall",
                "name": "Thin Portal Hall",
                "renderer": "place_mesh",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [12, 8, 4] },
                  "walk_speed": 45.0,
                  "step_distance": 0.5,
                  "step_mode": "distance"
                },
                "place_mesh": {
                  "materials": [{ "id": "stone", "color": "#888888" }],
                  "parts": [{ "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [12, 8, 0] }] }],
                  "triggers": [
                    { "id": "thin_portal", "kind": "portal", "min": [6.2, 1.5, 0], "max": [6.4, 3.5, 3], "event": "thin_tp" },
                    { "id": "post_thin", "kind": "plate", "min": [7.0, 1.5, 0], "max": [7.4, 3.5, 3], "event": "post_portal_evt" },
                    { "id": "thin_dlg", "kind": "plate", "min": [6.2, 4.5, 0], "max": [6.4, 6.5, 3], "event": "thin_menu" }
                  ]
                },
                "entries": { "start": { "at": [5, 2], "pos": [5.5, 2.5, 0.0], "facing": "east", "yaw": 90 } }
              },
              {
                "type": "area",
                "id": "west_sector",
                "name": "West Sector",
                "view": "overhead",
                "map": {{westMap}},
                "clock": { "mode": "turn" },
                "cells": [
                  { "at": [2, 1], "event": "grid_same_tp" }
                ],
                "exits": {
                  "east": { "area": "east_sector", "preserve": true }
                },
                "entries": {
                  "start": { "at": [1, 1], "facing": "east" },
                  "tp_dest": { "at": [5, 1], "facing": "east" },
                  "east_edge": { "at": [7, 1], "facing": "east" }
                }
              },
              {
                "type": "area",
                "id": "east_sector",
                "name": "East Sector",
                "view": "overhead",
                "map": {{eastMap}},
                "clock": { "mode": "turn" },
                "entries": { "start": { "at": [0, 1], "facing": "east" } }
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Runner",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 12 },
                "progression": { "levels": [{ "class": "rv-rules:runner", "gain": 20 }] }
              },
              {
                "type": "campaign",
                "id": "rv",
                "name": "RV Camp",
                "start": { "area": "fine_road", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "step_events": [{ "every": 1, "event": "tick_move" }],
                "starting_party": ["hero"]
              }
            ]
            """);
        scratch.Write(Path.Combine("rv-camp", "scripts", "rv.ts"), """
            command("go-same-area-hall", () => { op({ op: "run_event", event: "rv-camp:to_same_hall" }); });
            command("go-parametric-hall", () => { op({ op: "run_event", event: "rv-camp:to_param_hall" }); });
            command("go-thin-portal-hall", () => { op({ op: "run_event", event: "rv-camp:to_thin_hall" }); });
            command("go-grid-transport", () => {
              op({ op: "run_event", event: "rv-camp:to_west_transport" });
            });
            command("go-sector-edge", () => { op({ op: "run_event", event: "rv-camp:to_west_edge" }); });

            on("movement.committed", (e) => {
              const prev = String(read("vars.hook_log") ?? "");
              const cells = e.crossed_cells.map(c => `${c.x},${c.y}`).join(";");
              const entry = `cause=${e.cause}|area=${e.area}|from=${e.from.x},${e.from.y}|to=${e.to.x},${e.to.y}|cells=${cells}|dist=${e.distance}|steps=${e.steps}|interrupted=${e.interrupted}`;
              op({ op: "set_variable", variable: "rv-camp:hook_log", value: prev ? prev + "\n" + entry : entry });
            });
            """);
    }

    [Fact]
    public void MovementPipeline_Round2Regressions_HookTeleport_BoundaryResume_DiagonalCorner_And_SurfaceBeforeWandering()
    {
        using TempModules scratch = new();
        WriteRound2RegressionsFixture(scratch);
        Validate(scratch.Root, Path.Combine(scratch.Root, "r2-rules"), Path.Combine(scratch.Root, "r2-camp"));

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "r2-camp"), [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            // R11999-6 (continuous): movement.committed TS handler teleports once on entering cell (3,2) to same-facing entry [8.5, 5.5, 0.0] in same area.
            // A long timed move with time remaining MUST halt at the scripted arrival and not keep moving from [8.5, 5.5].
            CampaignRunner contHookRun = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 21))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            contHookRun.Begin(DeterministicRandom.Shared);
            ContinuousPoseState contPose = ContinuousWorldDomain.StateOf(contHookRun.State.Domains);
            Assert.Equal("r2-camp:hook_hall", contHookRun.State.Area.QualifiedId);
            contHookRun.Execute("move east 1000ms", DeterministicRandom.Shared);
            Assert.Equal("r2-camp:hook_hall", contHookRun.State.Area.QualifiedId);
            Assert.Equal(1m, contHookRun.State.Variables["hook_tp_fired"].Number);
            Assert.Equal(8.5, contPose.X, 3);
            Assert.Equal(5.5, contPose.Y, 3);

            // R11999-6 (grid transport): movement.committed TS handler teleports once on entering (2,1) to same-facing (6,1) while speed-3 transport still has steps left.
            CampaignRunner gridHookRun = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 22))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            gridHookRun.Begin(DeterministicRandom.Shared);
            gridHookRun.Execute("go-grid-hook", DeterministicRandom.Shared);
            Assert.Equal("r2-camp:grid_hook", gridHookRun.State.Area.QualifiedId);
            Assert.Equal(1, gridHookRun.State.X);
            gridHookRun.Execute("east", DeterministicRandom.Shared);
            Assert.Equal(1m, gridHookRun.State.Variables["grid_tp_fired"].Number);
            Assert.Equal(6, gridHookRun.State.X);
            Assert.Equal(1, gridHookRun.State.Y);

            // R11999-7 (negative boundary interrupt + resume): repeatable menu in cell (5,2) in cell step mode.
            // Moving west from (6.25, 2.5) opens the menu once, leaves pose cleanly inside cell 5, and resuming west after dismissing
            // neither reopens the menu nor charges an extra cell step.
            CampaignRunner boundaryRun = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 23))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            boundaryRun.Begin(DeterministicRandom.Shared);
            boundaryRun.Execute("go-cell-hall", DeterministicRandom.Shared);
            ContinuousPoseState bPose = ContinuousWorldDomain.StateOf(boundaryRun.State.Domains);
            bPose.X = 6.25;
            bPose.Y = 2.5;
            bPose.Z = 0.0;
            bPose.Yaw = 270.0;
            boundaryRun.State.X = 6;
            boundaryRun.State.Y = 2;
            boundaryRun.State.ElapsedSteps = 0;

            boundaryRun.Execute("move west 150ms", DeterministicRandom.Shared);
            Assert.NotNull(boundaryRun.State.PendingMenu);
            Assert.Equal(5, boundaryRun.State.X);
            Assert.Equal(5, (int)Math.Floor(bPose.X));
            Assert.Equal(5, (int)Math.Floor((float)bPose.X));
            Assert.Equal(1, boundaryRun.State.ElapsedSteps);

            // Dismiss menu and continue moving west through cell (5,2): must advance west without reopening menu or adding a step.
            boundaryRun.Execute("choose 1", DeterministicRandom.Shared);
            Assert.Null(boundaryRun.State.PendingMenu);
            double resumeStartX = bPose.X;
            boundaryRun.Execute("move west 100ms", DeterministicRandom.Shared);
            Assert.Null(boundaryRun.State.PendingMenu);
            Assert.True(bPose.X < resumeStartX - 0.1, $"Expected westward movement inside cell 5 after menu dismissal, got {bPose.X} from {resumeStartX}.");
            Assert.Equal(5, boundaryRun.State.X);
            Assert.Equal(1, boundaryRun.State.ElapsedSteps);

            // R11999-7 (live diagonal corner crossing): (5.5, 2.5) -> (6.5, 3.5) with a pit in corner-adjacent cell (6,2) and cell step mode.
            CampaignRunner diagRun = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 24))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            diagRun.Begin(DeterministicRandom.Shared);
            diagRun.Execute("go-diag-hall", DeterministicRandom.Shared);
            ContinuousPoseState dPose = ContinuousWorldDomain.StateOf(diagRun.State.Domains);
            dPose.X = 5.5;
            dPose.Y = 2.5;
            dPose.Z = 0.0;
            dPose.Yaw = 135.0; // exact southeast (+X, +Y)
            diagRun.State.X = 5;
            diagRun.State.Y = 2;
            diagRun.State.ElapsedSteps = 0;

            // At walk_speed 5.0, 280ms moves ~1.40m along (+1/sqrt2, +1/sqrt2) = (+0.99, +0.99) -> ~(6.49, 3.49) across exact corner (6,3).
            diagRun.Execute("move forward 300ms", DeterministicRandom.Shared);
            Assert.Equal("r2-camp:diag_hall", diagRun.State.Area.QualifiedId);
            Assert.Equal(6, diagRun.State.X);
            Assert.Equal(3, diagRun.State.Y);
            Assert.Equal(1, diagRun.State.ElapsedSteps);

            // R11999-8 (Case A): Named surface on_enter hazard runs BEFORE guaranteed wandering encounter on the same distance step,
            // is never skipped permanently when wandering opens combat, and does not double-fire afterward.
            CampaignRunner surfRun = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 25))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
                DefaultCombatControl = Core.Combat.CombatControlMode.Manual,
            };
            surfRun.Begin(DeterministicRandom.Shared);
            surfRun.Execute("go-surface-hall", DeterministicRandom.Shared);
            ContinuousPoseState sPose = ContinuousWorldDomain.StateOf(surfRun.State.Domains);
            Assert.Equal("r2-camp:surface_hall", surfRun.State.Area.QualifiedId);
            Assert.Null(sPose.SurfaceId);

            // Move 1.0m east from x=1.5 into mire [2.2, 6.0], finishing step 1 on mire with guaranteed wandering
            // whose guard ("campaign.var.mire_entered == 1") can ONLY succeed if on_enter ran BEFORE wandering.
            List<PlayFact> surfFacts = surfRun.Execute("move east 250ms", DeterministicRandom.Shared).ToList();
            Assert.Equal("mire", sPose.SurfaceId);
            Assert.Equal(1m, surfRun.State.Variables["mire_entered"].Number);
            Assert.Contains(surfFacts.OfType<TextFact>(), tf => tf.Text.Contains("Mire burns!", StringComparison.Ordinal));
            Assert.NotNull(surfRun.State.PendingCombat);

            // After finishing combat and stepping further inside mire, mire_entered stays 1 (neither skipped nor double-fired).
            for (int guard = 0; guard < 20 && surfRun.State.PendingCombat is not null; guard++)
            {
                string? actorId = surfRun.Fights.ObserveCombat(DeterministicRandom.Shared)?.PendingDecision?.ActorId;
                Assert.NotNull(actorId);
                surfRun.Fights.StepCombatAutomatically(actorId, DeterministicRandom.Shared);
            }
            Assert.Null(surfRun.State.PendingCombat);
            surfRun.Execute("move east 100ms", DeterministicRandom.Shared);
            Assert.Equal(1m, surfRun.State.Variables["mire_entered"].Number);

            // R11999-8 (Case B): An interrupting surface on_enter (menu) prevents later wandering on the same step.
            CampaignRunner surfStopRun = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 26))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            surfStopRun.Begin(DeterministicRandom.Shared);
            surfStopRun.Execute("go-surface-stop-hall", DeterministicRandom.Shared);
            surfStopRun.Execute("move east 250ms", DeterministicRandom.Shared);
            Assert.NotNull(surfStopRun.State.PendingMenu);
            Assert.Null(surfStopRun.State.PendingCombat);
            Assert.Equal("snare", ContinuousWorldDomain.StateOf(surfStopRun.State.Domains).SurfaceId);

            // R11999-9: Exiting a bounded named surface ("mire" ending at x=6.0) onto untagged dry ground:
            //   - A threshold crossed INSIDE mire (x=5.9 -> 6.1 with progress 0.96 -> threshold at x=5.94) uses mire's wandering table ("Bog Imps").
            //   - A threshold crossed BEYOND mire (x=5.9 -> 6.1 with progress 0.88 -> threshold at x=6.02) clears mire and uses dry ground ("Dry Scouts").
            CampaignRunner exitInMire = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 27))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            exitInMire.Begin(DeterministicRandom.Shared);
            exitInMire.Execute("go-mire-exit-hall", DeterministicRandom.Shared);
            ContinuousPoseState inMirePose = ContinuousWorldDomain.StateOf(exitInMire.State.Domains);
            inMirePose.X = 5.9;
            inMirePose.Y = 2.5;
            inMirePose.Z = 0.0;
            inMirePose.Yaw = 90.0;
            inMirePose.SurfaceId = "mire";
            inMirePose.StepDistanceProgress = 0.96;
            IReadOnlyList<PlayFact> inMireFacts = exitInMire.Execute("move east 50ms", DeterministicRandom.Shared);
            Assert.Equal("Bog Imps", Assert.Single(inMireFacts.OfType<FightFact>()).Encounter);

            CampaignRunner exitDryGround = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 28))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            exitDryGround.Begin(DeterministicRandom.Shared);
            exitDryGround.Execute("go-mire-exit-hall", DeterministicRandom.Shared);
            ContinuousPoseState dryPose = ContinuousWorldDomain.StateOf(exitDryGround.State.Domains);
            dryPose.X = 5.9;
            dryPose.Y = 2.5;
            dryPose.Z = 0.0;
            dryPose.Yaw = 90.0;
            dryPose.SurfaceId = "mire";
            dryPose.StepDistanceProgress = 0.88;
            IReadOnlyList<PlayFact> dryFacts = exitDryGround.Execute("move east 50ms", DeterministicRandom.Shared);
            Assert.Equal("Dry Scouts", Assert.Single(dryFacts.OfType<FightFact>()).Encounter);

            // R11999-10: Surface on_enter teleport to a second continuous area (step_distance 0.25) MUST NOT overwrite
            // the destination's reset StepDistanceProgress (0.0) with the source area's 0.7 unfinished remainder.
            CampaignRunner warpRun = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 29))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            warpRun.Begin(DeterministicRandom.Shared);
            warpRun.Execute("go-warp-src", DeterministicRandom.Shared);
            ContinuousPoseState warpPose = ContinuousWorldDomain.StateOf(warpRun.State.Domains);
            warpPose.X = 1.9;
            warpPose.Y = 2.5;
            warpPose.Z = 0.0;
            warpPose.Yaw = 90.0;
            warpPose.StepDistanceProgress = 0.7;
            warpRun.State.ElapsedSteps = 0;

            warpRun.Execute("move east 100ms", DeterministicRandom.Shared); // Crosses into warp_pad at x=2.0 -> teleports to warp_dest!
            Assert.Equal("r2-camp:warp_dest", warpRun.State.Area.QualifiedId);
            Assert.Equal(0.0, warpPose.StepDistanceProgress, 9);
            long stepsAtDestArrival = warpRun.State.ElapsedSteps;
            // Moving < 0.25m in warp_dest (step_distance=0.25) must accrue ZERO steps (not 3 from leaked 0.7 source remainder!).
            warpRun.Execute("move east 40ms", DeterministicRandom.Shared);
            Assert.Equal(stepsAtDestArrival, warpRun.State.ElapsedSteps);
            Assert.True(warpPose.StepDistanceProgress > 0.01 && warpPose.StepDistanceProgress < 0.25,
                $"Expected fresh destination progress in (0.01, 0.25), got {warpPose.StepDistanceProgress}.");
        });
    }

    private static void WriteRound2RegressionsFixture(TempModules scratch)
    {
        scratch.Manifest("r2-art", """
            { "format": 1, "id": "r2-art", "kind": "assets", "version": "0.1.0", "title": "R2 Art", "requires": [], "provenance": "Test." }
            """);
        scratch.Manifest("r2-rules", """
            { "format": 1, "id": "r2-rules", "kind": "ruleset", "version": "0.1.0", "title": "R2 Rules", "requires": [], "provenance": "Test." }
            """);
        scratch.Write(Path.Combine("r2-rules", "rules.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "action", "id": "strike", "name": "Strike", "cost": { "action": 1 }, "target": "enemy", "parameters": ["damage"], "always": [{ "op": "damage", "to": "target", "amount": "use.damage" }] },
              { "type": "class", "id": "runner", "name": "Runner", "levels": [{ "xp": 0, "hp": "20" }], "actions": [{ "action": "strike", "damage": "3" }] },
              { "type": "character", "id": "bog_imp", "name": "Bog Imp", "vitals": { "tracks": { "hp": "6" } }, "stats": { "str": 8 }, "combat": { "xp": 10, "actions": [{ "action": "strike", "damage": "1" }] } },
              { "type": "combat", "id": "skirmish", "name": "Skirmish", "track": "hp", "defeated": "self.hp <= 0", "dead": "never", "initiative": "self.str", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "round_seconds": 6, "round_limit": 10, "budget": [{ "id": "action", "per_turn": 1 }] },
              { "type": "transport", "id": "skiff", "name": "Skiff", "speed": 3, "terrain": "all", "allow_indoor": true }
            ]
            """);
        scratch.Manifest("r2-camp", """
            {
              "format": 1,
              "id": "r2-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "R2 Campaign",
              "requires": [
                { "id": "r2-rules", "version": "^0.1.0" },
                { "id": "r2-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/r2.ts"] }
            }
            """);
        string map10x6 = OpenGridMap(10, 6);
        string map10x3 = OpenGridMap(10, 3);
        scratch.Write(Path.Combine("r2-camp", "world.json"), $$"""
            [
              { "type": "variable", "id": "hook_tp_fired", "value_type": "number", "initial": 0 },
              { "type": "variable", "id": "grid_tp_fired", "value_type": "number", "initial": 0 },
              { "type": "variable", "id": "mire_entered", "value_type": "number", "initial": 0 },
              { "type": "event", "id": "hook_tp_dest", "kind": "teleport", "area": "hook_hall", "entry": "arrival" },
              { "type": "event", "id": "grid_tp_dest", "kind": "teleport", "area": "grid_hook", "entry": "arrival" },
              { "type": "event", "id": "to_grid_hook", "kind": "teleport", "area": "grid_hook", "entry": "start", "next": "board_skiff" },
              { "type": "event", "id": "board_skiff", "kind": "transport", "transport": "r2-rules:skiff" },
              { "type": "event", "id": "to_cell_hall", "kind": "teleport", "area": "cell_hall", "entry": "start" },
              { "type": "event", "id": "to_diag_hall", "kind": "teleport", "area": "diag_hall", "entry": "start" },
              { "type": "event", "id": "to_surface_hall", "kind": "teleport", "area": "surface_hall", "entry": "start" },
              { "type": "event", "id": "to_surface_stop_hall", "kind": "teleport", "area": "surface_stop_hall", "entry": "start" },
              { "type": "event", "id": "to_mire_exit_hall", "kind": "teleport", "area": "mire_exit_hall", "entry": "start" },
              { "type": "event", "id": "to_warp_src", "kind": "teleport", "area": "warp_src", "entry": "start" },
              { "type": "event", "id": "warp_to_dest", "kind": "teleport", "area": "warp_dest", "entry": "start" },
              { "type": "event", "id": "noop_evt", "kind": "text", "text": "Continue." },
              {
                "type": "event",
                "id": "cell_menu",
                "kind": "menu",
                "text": "Signpost at cell 5",
                "options": [{ "label": "Leave", "next": "noop_evt" }]
              },
              {
                "type": "event",
                "id": "mire_hazard",
                "kind": "text",
                "text": "Mire burns!",
                "next": "mire_count"
              },
              { "type": "event", "id": "mire_count", "kind": "set", "variable": "mire_entered", "value": "campaign.var.mire_entered + 1" },
              {
                "type": "event",
                "id": "snare_menu",
                "kind": "menu",
                "text": "Snared by roots!",
                "options": [{ "label": "Pull free", "next": "noop_evt" }]
              },
              {
                "type": "encounter",
                "id": "bog_enc",
                "name": "Bog Imps",
                "members": [{ "character": "r2-rules:bog_imp", "count": "1" }]
              },
              {
                "type": "encounter",
                "id": "dry_enc",
                "name": "Dry Scouts",
                "members": [{ "character": "r2-rules:bog_imp", "count": "1" }]
              },
              {
                "type": "area",
                "id": "hook_hall",
                "name": "Hook Hall",
                "renderer": "place_mesh",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [12, 8, 4] },
                  "walk_speed": 5.0,
                  "step_distance": 1.0,
                  "step_mode": "distance"
                },
                "place_mesh": {
                  "materials": [{ "id": "stone", "color": "#888888" }],
                  "parts": [{ "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [12, 8, 0] }] }]
                },
                "entries": {
                  "start": { "at": [1, 2], "pos": [1.5, 2.5, 0.0], "facing": "east", "yaw": 90 },
                  "arrival": { "at": [8, 5], "pos": [8.5, 5.5, 0.0], "facing": "east", "yaw": 90 }
                }
              },
              {
                "type": "area",
                "id": "grid_hook",
                "name": "Grid Hook",
                "view": "overhead",
                "map": {{map10x3}},
                "clock": { "mode": "turn" },
                "entries": {
                  "start": { "at": [1, 1], "facing": "east" },
                  "arrival": { "at": [6, 1], "facing": "east" }
                }
              },
              {
                "type": "area",
                "id": "cell_hall",
                "name": "Cell Hall",
                "renderer": "place_mesh",
                "clock": { "mode": "real_time" },
                "map": {{map10x6}},
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [10, 6, 4] },
                  "walk_speed": 5.0,
                  "step_mode": "cell"
                },
                "place_mesh": {
                  "materials": [{ "id": "stone", "color": "#888888" }],
                  "parts": [{ "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [10, 6, 0] }] }]
                },
                "cells": [
                  { "at": [5, 2], "event": "cell_menu" }
                ],
                "entries": {
                  "start": { "at": [6, 2], "pos": [6.25, 2.5, 0.0], "facing": "west", "yaw": 270 }
                }
              },
              {
                "type": "area",
                "id": "diag_hall",
                "name": "Diag Hall",
                "renderer": "place_mesh",
                "clock": { "mode": "real_time" },
                "map": {{map10x6}},
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [10, 6, 4] },
                  "walk_speed": 5.0,
                  "step_mode": "cell"
                },
                "place_mesh": {
                  "materials": [{ "id": "stone", "color": "#888888" }],
                  "parts": [{ "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [10, 6, 0] }] }]
                },
                "cells": [
                  { "at": [6, 2], "pit": { "to_area": "pit_bottom", "to_at": [1, 1], "text": "Corner pit!" } }
                ],
                "entries": {
                  "start": { "at": [5, 2], "pos": [5.5, 2.5, 0.0], "facing": "east", "yaw": 135 }
                }
              },
              {
                "type": "area",
                "id": "pit_bottom",
                "name": "Pit Bottom",
                "map": {{map10x3}},
                "clock": { "mode": "turn" },
                "entries": { "start": { "at": [1, 1], "facing": "north" } }
              },
              {
                "type": "area",
                "id": "surface_hall",
                "name": "Surface Hall",
                "renderer": "place_mesh",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [10, 6, 4] },
                  "walk_speed": 5.0,
                  "step_distance": 1.0,
                  "step_mode": "distance",
                  "surfaces": [
                    { "id": "mire", "kind": "hazard", "min": [2.2, 0.0, -1.0], "max": [6.0, 6.0, 2.0], "on_enter": "mire_hazard" }
                  ]
                },
                "place_mesh": {
                  "materials": [{ "id": "stone", "color": "#888888" }],
                  "parts": [{ "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [10, 6, 0] }] }]
                },
                "wandering": {
                  "chance": 1.0,
                  "every": 1,
                  "combat": "r2-rules:skirmish",
                  "encounters": [{ "encounter": "bog_enc", "weight": 1, "when": "campaign.var.mire_entered == 1" }]
                },
                "entries": {
                  "start": { "at": [1, 2], "pos": [1.5, 2.5, 0.0], "facing": "east", "yaw": 90 }
                }
              },
              {
                "type": "area",
                "id": "surface_stop_hall",
                "name": "Surface Stop Hall",
                "renderer": "place_mesh",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [10, 6, 4] },
                  "walk_speed": 5.0,
                  "step_distance": 1.0,
                  "step_mode": "distance",
                  "surfaces": [
                    { "id": "snare", "kind": "hazard", "min": [2.2, 0.0, -1.0], "max": [6.0, 6.0, 2.0], "on_enter": "snare_menu" }
                  ]
                },
                "place_mesh": {
                  "materials": [{ "id": "stone", "color": "#888888" }],
                  "parts": [{ "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [10, 6, 0] }] }]
                },
                "wandering": {
                  "chance": 1.0,
                  "every": 1,
                  "combat": "r2-rules:skirmish",
                  "encounters": [{ "encounter": "bog_enc", "weight": 1 }]
                },
                "entries": {
                  "start": { "at": [1, 2], "pos": [1.5, 2.5, 0.0], "facing": "east", "yaw": 90 }
                }
              },
              {
                "type": "area",
                "id": "mire_exit_hall",
                "name": "Mire Exit Hall",
                "renderer": "place_mesh",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [10, 6, 4] },
                  "walk_speed": 4.0,
                  "step_distance": 1.0,
                  "step_mode": "distance",
                  "surfaces": [
                    { "id": "mire", "kind": "hazard", "min": [2.0, 0.0, -1.0], "max": [6.0, 6.0, 2.0] }
                  ]
                },
                "place_mesh": {
                  "materials": [{ "id": "stone", "color": "#888888" }],
                  "parts": [{ "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [10, 6, 0] }] }]
                },
                "wandering": {
                  "chance": 1.0,
                  "every": 1,
                  "combat": "r2-rules:skirmish",
                  "encounters": [{ "encounter": "dry_enc", "weight": 1 }],
                  "zones": {
                    "mire": {
                      "chance": 1.0,
                      "every": 1,
                      "encounters": [{ "encounter": "bog_enc", "weight": 1 }]
                    }
                  }
                },
                "entries": {
                  "start": { "at": [5, 2], "pos": [5.9, 2.5, 0.0], "facing": "east", "yaw": 90 }
                }
              },
              {
                "type": "area",
                "id": "warp_src",
                "name": "Warp Source",
                "renderer": "place_mesh",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [10, 6, 4] },
                  "walk_speed": 5.0,
                  "step_distance": 1.0,
                  "step_mode": "distance",
                  "surfaces": [
                    { "id": "warp_pad", "kind": "hazard", "min": [2.0, 0.0, -1.0], "max": [4.0, 6.0, 2.0], "on_enter": "warp_to_dest" }
                  ]
                },
                "place_mesh": {
                  "materials": [{ "id": "stone", "color": "#888888" }],
                  "parts": [{ "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [10, 6, 0] }] }]
                },
                "entries": {
                  "start": { "at": [1, 2], "pos": [1.5, 2.5, 0.0], "facing": "east", "yaw": 90 }
                }
              },
              {
                "type": "area",
                "id": "warp_dest",
                "name": "Warp Destination",
                "renderer": "place_mesh",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [10, 6, 4] },
                  "walk_speed": 5.0,
                  "step_distance": 0.25,
                  "step_mode": "distance"
                },
                "place_mesh": {
                  "materials": [{ "id": "stone", "color": "#888888" }],
                  "parts": [{ "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [10, 6, 0] }] }]
                },
                "entries": {
                  "start": { "at": [1, 2], "pos": [1.5, 2.5, 0.0], "facing": "east", "yaw": 90 }
                }
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Runner",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 12 },
                "progression": { "levels": [{ "class": "r2-rules:runner", "gain": 20 }] }
              },
              {
                "type": "campaign",
                "id": "r2",
                "name": "R2 Camp",
                "start": { "area": "hook_hall", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);
        scratch.Write(Path.Combine("r2-camp", "scripts", "r2.ts"), """
            command("go-grid-hook", () => { op({ op: "run_event", event: "r2-camp:to_grid_hook" }); });
            command("go-cell-hall", () => { op({ op: "run_event", event: "r2-camp:to_cell_hall" }); });
            command("go-diag-hall", () => { op({ op: "run_event", event: "r2-camp:to_diag_hall" }); });
            command("go-surface-hall", () => { op({ op: "run_event", event: "r2-camp:to_surface_hall" }); });
            command("go-surface-stop-hall", () => { op({ op: "run_event", event: "r2-camp:to_surface_stop_hall" }); });
            command("go-mire-exit-hall", () => { op({ op: "run_event", event: "r2-camp:to_mire_exit_hall" }); });
            command("go-warp-src", () => { op({ op: "run_event", event: "r2-camp:to_warp_src" }); });

            on("movement.committed", (e) => {
              if (e.area === "r2-camp:hook_hall" && Number(read("vars.hook_tp_fired") ?? 0) === 0) {
                for (const c of e.crossed_cells) {
                  if (c.x === 3 && c.y === 2) {
                    op({ op: "set_variable", variable: "r2-camp:hook_tp_fired", value: 1 });
                    op({ op: "run_event", event: "r2-camp:hook_tp_dest" });
                    break;
                  }
                }
              }
              if (e.area === "r2-camp:grid_hook" && Number(read("vars.grid_tp_fired") ?? 0) === 0 && e.to.x === 2 && e.to.y === 1) {
                op({ op: "set_variable", variable: "r2-camp:grid_tp_fired", value: 1 });
                op({ op: "run_event", event: "r2-camp:grid_tp_dest" });
              }
            });
            """);
    }
}
