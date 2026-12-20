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
        //    -> plate fires, movement.committed sees mover="body:goblin", cause="npc", steps=0,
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
        Assert.Contains("body:goblin:npc:0", runner.State.Variables["hook_log"].Text, StringComparison.Ordinal);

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
              { "type": "monster", "id": "scout", "name": "Scout", "xp": 5, "tracks": { "hp": "6" }, "stats": { "str": 8 }, "actions": [{ "action": "strike", "damage": "1" }] },
              { "type": "combat", "id": "skirmish", "name": "Skirmish", "track": "hp", "defeated": "self.hp <= 0", "initiative": "self.str", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "round_seconds": 6, "round_limit": 10, "budget": [{ "id": "action", "per_turn": 1 }] },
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
              { "type": "encounter", "id": "scout_patrol", "name": "Scout Patrol", "monsters": [{ "monster": "mp-rules:scout", "count": "1" }] },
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
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Walker",
                  "levels": [{ "class": "mp-rules:walker", "gain": 12 }],
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 12, "max": 12 } }
                }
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
              { "type": "monster", "id": "orc", "name": "Orc", "xp": 10, "tracks": { "hp": "8" }, "stats": { "str": 10 }, "actions": [{ "action": "strike", "damage": "1" }] },
              { "type": "monster", "id": "pirate", "name": "Pirate", "xp": 12, "tracks": { "hp": "10" }, "stats": { "str": 10 }, "actions": [{ "action": "strike", "damage": "1" }] },
              { "type": "monster", "id": "slime", "name": "Slime", "xp": 8, "tracks": { "hp": "6" }, "stats": { "str": 6 }, "actions": [{ "action": "strike", "damage": "1" }] },
              { "type": "combat", "id": "skirmish", "name": "Skirmish", "track": "hp", "defeated": "self.hp <= 0", "initiative": "self.str", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "round_seconds": 6, "round_limit": 10, "budget": [{ "id": "action", "per_turn": 1 }] }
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
              { "type": "encounter", "id": "land_enc", "name": "Land Orcs", "monsters": [{ "monster": "br-rules:orc", "count": "1" }] },
              { "type": "encounter", "id": "sea_enc", "name": "Sea Pirates", "monsters": [{ "monster": "br-rules:pirate", "count": "1" }] },
              { "type": "encounter", "id": "marsh_enc", "name": "Marsh Slimes", "monsters": [{ "monster": "br-rules:slime", "count": "1" }] },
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
                "type": "npc",
                "id": "avatar",
                "character": {
                  "name": "Avatar",
                  "levels": [{ "class": "br-rules:avatar", "gain": 20 }],
                  "attributes": { "str": 14 },
                  "tracks": { "hp": { "current": 20, "max": 20 } }
                }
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
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Delver",
                  "levels": [{ "class": "uw-rules:delver", "gain": 20 }],
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } }
                }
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
}
