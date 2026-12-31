using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;

using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;

namespace RustyTales.Tests;

/// <summary>Original data-only examples for authored combat behavior and its module workflow.</summary>
public sealed class AuthoredTacticsTests
{
    private static string ModulesRoot => Path.Combine(Rules.RepositoryRoot, "modules");

    private static string FixturesRoot => Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures");

    [Fact]
    public void TacticalBestiaireLoadsProfilesFiguresAndACompanionPolicy()
    {
        string module = Path.Combine(Rules.FixturesRoot, "test-tactical");
        ModuleSet set = ModuleLoader.Load(module, Rules.TestSearchPaths);

        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;

        Assert.Equal(
            ["dusklark", "glasswing", "mossward", "phase_watcher"],
            rules.OfType(DefinitionTypes.Character)
                .Where(definition => definition.Module == "test-tactical-ext")
                .Select(definition => definition.Id)
                .Order());

        foreach (Definition creature in rules.OfType(DefinitionTypes.Character).Where(definition => definition.Module == "test-tactical-ext"))
        {
            Definition behavior = rules.Reference(creature, "$.combat.behavior");
            Assert.Equal(DefinitionTypes.CombatBehavior, behavior.Type);
            Assert.NotNull(rules.CombatBehaviorOf(behavior));
            Assert.True(rules.Figures.ContainsKey(creature), $"{creature.QualifiedId} needs a logical figure.");
            Assert.True(rules.Icons.ContainsKey(creature), $"{creature.QualifiedId} needs a presentation icon.");
        }

        Definition glasswing = rules.Find(DefinitionTypes.Character, "test-tactical-ext:glasswing", out _)!;
        Definition dusklark = rules.Find(DefinitionTypes.Character, "test-tactical-ext:dusklark", out _)!;
        Assert.Equal(
            "three-action:creature_ranged",
            glasswing.Json.GetProperty("combat").GetProperty("actions").EnumerateArray()
                .Single(use => use.GetProperty("action").GetString() == "three-action:creature_ranged")
                .GetProperty("action").GetString());
        Assert.Equal(
            "three-action:creature_ranged",
            dusklark.Json.GetProperty("combat").GetProperty("actions").EnumerateArray()
                .Single(use => use.GetProperty("action").GetString() == "three-action:creature_ranged")
                .GetProperty("action").GetString());

        CombatBehaviorProfile glasswingPolicy = Profile(rules, "test-tactical-ext:skirmisher");
        CombatBehaviorProfile dusklarkPolicy = Profile(rules, "test-tactical-ext:duelist");
        Assert.Equal("test-tactical-ext:withdraw", glasswingPolicy.Rules[0].Steps[0].Action.QualifiedId);
        Assert.Equal("three-action:creature_ranged", glasswingPolicy.Rules[0].Steps[1].Action.QualifiedId);
        Assert.Equal(CombatBehaviorCommitment.Plan, glasswingPolicy.Rules[0].Commitment);
        Assert.Equal("three-action:creature_ranged", dusklarkPolicy.Rules[0].Steps[0].Action.QualifiedId);
        Assert.Equal("target.hit_points", glasswingPolicy.Rules[0].Steps[1].TargetScore!.Text);
        Assert.Equal("0 - target.hit_points", dusklarkPolicy.Rules[0].Steps[0].TargetScore!.Text);

        Definition ivy = rules.Find(DefinitionTypes.Character, "test-tactical:ivy", out _)!;
        Assert.Equal("test-tactical-ext:warder", rules.Reference(ivy, "$.combat.behavior").QualifiedId);
        Assert.Equal("automatic", ivy.Json.GetProperty("combat").GetProperty("control").GetString());

        CombatBehaviorProfile warderPolicy = Profile(rules, "test-tactical-ext:warder");
        Assert.Equal("test-tactical-ext:approach_ally", warderPolicy.Rules[0].Steps[0].Action.QualifiedId);
        Assert.Equal("three-action:heal_hurt", warderPolicy.Rules[0].Steps[1].Action.QualifiedId);
        Assert.Equal("three-action:heal_wounds", warderPolicy.Rules[0].Steps[1].Spell!.QualifiedId);
        Assert.Equal(CombatBehaviorTarget.HurtAlly, warderPolicy.Rules[0].Steps[0].Target);
        Assert.Contains(
            rules.Reference(ivy, "$.progression.milestone_features[0]").QualifiedId,
            "test-tactical-ext:warder_training",
            StringComparison.Ordinal);
    }

    [Fact]
    public void WarderCompanionUsesAuthoredPolicyAndKeepsManualControlAvailable()
    {
        using TempModules scratch = new();
        ModuleSet set = ModuleLoader.Load(Path.Combine(Rules.FixturesRoot, "test-tactical"), Rules.TestSearchPaths);
        Assert.Empty(set.Diagnostics);
        List<Character> party = BuildThreeActionParty(set, 1);
        Definition campaign = set.Rules!.Find(DefinitionTypes.Campaign, "test-tactical:tactical_expedition", out _)!;

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignState state = CampaignRunner.NewState(set.Rules!, campaign, party, 9345);
            CampaignRunner campaignRunner = new(set.Rules!, state);
            campaignRunner.Begin(new EngineRandom(engine.Random));
            campaignRunner.Execute("choose 1", new EngineRandom(engine.Random));
            Character ivy = Assert.Single(state.Party, character => character.Template is not null);
            Character allyCharacter = Assert.Single(state.Party, character => character.Template is null);

            Combatant ivyCombatant = Combatant.FromCharacter(set.Rules!, ivy);
            Combatant ally = Combatant.FromCharacter(set.Rules!, allyCharacter);
            Combatant enemy = Combatant.FromDefinition(
                set.Rules!,
                set.Rules!.Find(DefinitionTypes.Character, "test-tactical-ext:dusklark", out _)!,
                "Dusklark",
                new Evaluator(set.Rules!, new DiceRoller(new EngineRandom(engine.Random), new EngineRandom(engine.Random).CreateScoped(9344, "warder-companion"))));
            Assert.Contains(ivyCombatant.Uses, use => use.Action.QualifiedId == "test-tactical-ext:approach_ally");
            Assert.Contains(ivyCombatant.Uses, use => use.Spell?.QualifiedId == "three-action:heal_wounds");

            Definition track = set.Rules!.Reference(
                set.Rules!.Find(DefinitionTypes.Combat, "test-tactical-ext:tactical_grid", out _)!,
                "$.track");
            ally.Creature.Track(track.Id).Current = Math.Max(1m, (ally.Creature.Track(track.Id).Max ?? 20m) / 3m);
            decimal before = ally.Creature.Track(track.Id).Current ?? 0m;

            Definition combat = set.Rules!.Find(DefinitionTypes.Combat, "test-tactical-ext:tactical_grid", out _)!;
            CombatRunner runner = CombatRunner.Create(
                set.Rules!,
                combat,
                [
                    new CombatSide("Party", [ivyCombatant, ally]),
                    new CombatSide("Enemy", [enemy]),
                ],
                new DiceRoller(new EngineRandom(engine.Random), new EngineRandom(engine.Random).CreateScoped(9344, "warder-companion-fight")),
                setup: new CombatSetup([new Cell(0, 0), new Cell(1, 0)]));
            Assert.Contains(ivyCombatant.Uses, use => use.Action.QualifiedId == "three-action:melee_strike" && use.FromItem == "melee weapon");
            runner.CollectBehaviorTraces = true;
            runner.SetController(ivyCombatant.Id, CombatControlMode.Manual);
            runner.SetController(ally.Id, CombatControlMode.Manual);
            runner.SetController(enemy.Id, CombatControlMode.Manual);

            CombatObservation observation = runner.Start(3);
            while (observation.PendingDecision?.ActorId != ivyCombatant.Id)
            {
                string actorId = Assert.IsType<CombatDecision>(observation.PendingDecision).ActorId;
                CombatCommandResult ended = runner.Submit(new CombatCommand.EndTurn(actorId));
                Assert.True(ended.Accepted, ended.Reason);
                observation = ended.Observation;
            }

            Assert.True(runner.SetController(ivyCombatant.Id, CombatControlMode.Automatic));
            Assert.Equal(CombatControlMode.Automatic, ivyCombatant.Controller);
            Assert.True(ally.Creature.Track(track.Id).Current > before);
            Assert.Contains(runner.Facts, fact => fact is HealFact heal && heal.Who == ally.Name);
            Assert.Contains(runner.Observe().BehaviorTraces, trace => trace.ActorId == ivyCombatant.Id && trace.BehaviorId == "test-tactical-ext:warder");

            Assert.True(runner.SetController(ivyCombatant.Id, CombatControlMode.Manual));
            Assert.Equal(CombatControlMode.Manual, ivyCombatant.Controller);
            observation = runner.Observe();
            while (observation.PendingDecision?.ActorId != ivyCombatant.Id && observation.Phase != CombatPhase.Ended)
            {
                string actorId = Assert.IsType<CombatDecision>(observation.PendingDecision).ActorId;
                CombatCommandResult ended = runner.Submit(new CombatCommand.EndTurn(actorId));
                Assert.True(ended.Accepted, ended.Reason);
                observation = ended.Observation;
            }

            Assert.Equal(ivyCombatant.Id, observation.PendingDecision?.ActorId);
            CombatCommandResult manualTurn = runner.Submit(new CombatCommand.EndTurn(ivyCombatant.Id));
            Assert.True(manualTurn.Accepted, manualTurn.Reason);
        });
    }

    [Fact]
    public void PhaseWatcherSwitchesAuthoredPolicyAfterItsHealthGuardChanges()
    {
        ModuleSet set = ModuleLoader.Load(Path.Combine(Rules.FixturesRoot, "test-tactical"), Rules.TestSearchPaths);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition combat = rules.Find(DefinitionTypes.Combat, "test-tactical-ext:tactical_grid", out _)!;
        Definition encounter = rules.Find(DefinitionTypes.Encounter, "test-tactical:gallery", out _)!;
        Definition watcherDefinition = rules.Find(DefinitionTypes.Character, "test-tactical-ext:phase_watcher", out _)!;
        Definition targetDefinition = rules.Find(DefinitionTypes.Character, "test-tactical-ext:mossward", out _)!;

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ITalesRandom streamRandom = new EngineRandom(engine.Random);
            using ITalesRandomStream stream = streamRandom.CreateScoped(9344, "phase-watcher-guards");
            DiceRoller dice = new(streamRandom, stream);
            Evaluator evaluator = new(rules, dice);
            Combatant watcher = Combatant.FromDefinition(rules, watcherDefinition, "Phase watcher", evaluator);
            Combatant target = Combatant.FromDefinition(rules, targetDefinition, "Mossward", evaluator);
            Definition track = rules.Reference(combat, "$.track");
            watcher.Creature.Track(track.Id).Max = 20;
            watcher.Creature.Track(track.Id).Current = 20;
            target.Creature.Track(track.Id).Max = 100;
            target.Creature.Track(track.Id).Current = 100;

            CombatRunner runner = CombatRunner.Create(
                rules,
                combat,
                [
                    new CombatSide("Watcher", [watcher]),
                    new CombatSide("Mossward", [target]),
                ],
                dice,
                encounter,
                new CombatSetup([new Cell(0, 0), new Cell(2, 0)]));
            runner.CollectBehaviorTraces = true;
            Assert.True(runner.SetController(watcher.Id, CombatControlMode.Manual));
            Assert.True(runner.SetController(target.Id, CombatControlMode.Manual));

            CombatObservation observation = runner.Start(4);
            for (int turn = 0; turn < 4 && observation.PendingDecision?.ActorId != watcher.Id; turn++)
            {
                string actorId = Assert.IsType<CombatDecision>(observation.PendingDecision).ActorId;
                CombatCommandResult ended = runner.Submit(new CombatCommand.EndTurn(actorId));
                Assert.True(ended.Accepted, ended.Reason);
                observation = ended.Observation;
            }

            Assert.Equal(watcher.Id, observation.PendingDecision?.ActorId);
            Assert.True(runner.SetController(watcher.Id, CombatControlMode.Automatic));
            Assert.Contains(runner.Facts.OfType<ActionFact>(), fact => fact.Who == watcher.Name && fact.Action == "Shard ray");
            Assert.Contains(
                runner.BehaviorTraces,
                trace => trace.ActorId == watcher.Id
                    && trace.RuleIndex == 0
                    && trace.StepIndex == 0
                    && trace.ActionId?.Contains("three-action:creature_ranged", StringComparison.Ordinal) == true
                    && trace.BehaviorFile?.Replace('\\', '/').EndsWith("behaviors/phase_watcher.json", StringComparison.Ordinal) == true);

            TrackValue watcherHealth = watcher.Creature.Track(track.Id);
            Assert.True(watcherHealth.Current > watcherHealth.Max / 2);
            watcherHealth.Current = watcherHealth.Max / 2;

            for (int turn = 0; turn < 8 && !runner.Facts.OfType<ActionFact>().Any(fact => fact.Who == watcher.Name && fact.Action == "Stride"); turn++)
            {
                observation = runner.Observe();
                Assert.Equal(target.Id, observation.PendingDecision?.ActorId);
                CombatCommandResult ended = runner.Submit(new CombatCommand.EndTurn(target.Id));
                Assert.True(ended.Accepted, ended.Reason);
            }

            Assert.Contains(runner.Facts.OfType<ActionFact>(), fact => fact.Who == watcher.Name && fact.Action == "Stride");
            Assert.Contains(
                runner.BehaviorTraces,
                trace => trace.ActorId == watcher.Id
                    && trace.RuleIndex == 1
                    && trace.StepIndex == 0
                    && trace.ActionId?.Contains("three-action:stride", StringComparison.Ordinal) == true);

            for (int turn = 0; turn < 8 && !runner.Facts.OfType<ActionFact>().Any(fact => fact.Who == watcher.Name && fact.Action == "Rift claw"); turn++)
            {
                observation = runner.Observe();
                Assert.Equal(target.Id, observation.PendingDecision?.ActorId);
                CombatCommandResult ended = runner.Submit(new CombatCommand.EndTurn(target.Id));
                Assert.True(ended.Accepted, ended.Reason);
            }

            Assert.Contains(runner.Facts.OfType<ActionFact>(), fact => fact.Who == watcher.Name && fact.Action == "Rift claw");
            Assert.Contains(
                runner.BehaviorTraces,
                trace => trace.ActorId == watcher.Id
                    && trace.RuleIndex == 1
                    && trace.StepIndex == 1
                    && trace.ActionId?.Contains("three-action:creature_strike", StringComparison.Ordinal) == true);
        });
    }

    [Fact]
    public void OriginalZonesFixtureUsesASecondFieldAndThreeActionBehaviorShape()
    {
        string module = Path.Combine(FixturesRoot, "tactical-zones");
        ModuleSet set = ModuleLoader.Load(module, [FixturesRoot]);

        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition combat = rules.Find(DefinitionTypes.Combat, "tactical-zones:zones", out _)!;
        Assert.Equal("zones", combat.Json.GetProperty("field").GetProperty("mode").GetString());
        Assert.Equal(3, combat.Json.GetProperty("budget")[0].GetProperty("per_turn").GetInt32());
        Definition advance = rules.Find(DefinitionTypes.Action, "tactical-zones:advance", out _)!;
        Assert.Equal(1, advance.Json.GetProperty("cost").GetProperty("standard").GetInt32());
        Assert.Contains(
            combat.Json.GetProperty("actions").EnumerateArray(),
            use => use.GetProperty("action").GetString() == "tactical-zones:advance");

        CombatBehaviorProfile profile = Profile(rules, "tactical-zones:three_beats");
        Assert.Equal(3, profile.Rules.Single().Steps.Count);
        Assert.All(profile.Rules.Single().Steps, step =>
        {
            Assert.Equal("ascend:melee_attack", step.Action.QualifiedId);
            Assert.Equal(CombatBehaviorTarget.Enemy, step.Target);
        });

        Definition duelist = rules.Find(DefinitionTypes.Character, "tactical-zones:zone_duelist", out _)!;
        Assert.Equal("tactical-zones:three_beats", rules.Reference(duelist, "$.combat.behavior").QualifiedId);
    }

    [Theory]
    [InlineData(false, 4)]
    [InlineData(true, 2)]
    public void OriginalZonesCombatFeatOffersAHitReactionAcrossSaveBoundary(bool accept, decimal expectedDamage)
    {
        string module = Path.Combine(FixturesRoot, "tactical-zones");
        ModuleSet set = ModuleLoader.Load(module, [FixturesRoot]);

        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition combat = rules.Find(DefinitionTypes.Combat, "tactical-zones:zones", out _)!;
        Definition feature = rules.Find(DefinitionTypes.Feature, "tactical-zones:brace_guard", out _)!;
        Definition striker = rules.Find(DefinitionTypes.Character, "tactical-zones:zone_striker", out _)!;
        Assert.Equal("combat feat", feature.Json.GetProperty("kind").GetString());
        Assert.Equal(
            1,
            combat.Json.GetProperty("budget").EnumerateArray()
                .Single(entry => entry.GetProperty("id").GetString() == "reaction")
                .GetProperty("per_turn").GetInt32());

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ITalesRandom streamRandom = new EngineRandom(engine.Random);
            using ITalesRandomStream stream = streamRandom.CreateScoped(9346, $"authored-zones-reaction-{accept}");
            DiceRoller dice = new(streamRandom, stream);
            List<ModuleDiagnostic> problems = [];
            Character guardCharacter = CharacterMaker.Build(
                rules,
                Character.StampsOf(set),
                new CharacterBuildSpec(
                    "Brace",
                    Race: "ascend:folk",
                    Classes: ["ascend:warrior"],
                    Attributes: new Dictionary<string, decimal>
                    {
                        ["might"] = 12,
                        ["grace"] = 12,
                        ["grit"] = 12,
                        ["wit"] = 10,
                    },
                    Features: ["ascend:iron_will", "tactical-zones:brace_guard"]),
                dice,
                problems)!;
            Assert.Empty(problems);
            Assert.NotNull(guardCharacter);
            Assert.Contains(guardCharacter!.Features, selected => selected == feature);

            Evaluator evaluator = new(rules, dice);
            Combatant guard = Combatant.FromCharacter(rules, guardCharacter);
            Combatant zoneStriker = Combatant.FromDefinition(rules, striker, "Zone striker", evaluator);
            Assert.Equal("tactical-zones:brace_on_hit", Assert.Single(guard.Reactions).Reaction.QualifiedId);

            CombatSetup setup = new([new Cell(0, 0), new Cell(1, 0)]);
            CombatRunner runner = CombatRunner.Create(rules, combat,
            [
                new CombatSide("Party", [guard]),
                new CombatSide("Striker", [zoneStriker]),
            ], dice, setup: setup);
            Assert.True(runner.SetController(guard.Id, CombatControlMode.Manual));
            Assert.True(runner.SetController(zoneStriker.Id, CombatControlMode.Manual));

            CombatObservation observation = runner.Start(1);
            if (observation.PendingDecision?.ActorId == guard.Id)
            {
                CombatCommandResult ended = runner.Submit(new CombatCommand.EndTurn(guard.Id));
                Assert.True(ended.Accepted, ended.Reason);
                observation = ended.Observation;
            }

            Assert.Equal(zoneStriker.Id, observation.PendingDecision?.ActorId);
            CombatDecision actionDecision = Assert.IsType<CombatDecision>(observation.PendingDecision);
            CombatActionChoice tap = Assert.Single(actionDecision.Actions, choice => choice.ActionId == "tactical-zones:training_tap");
            CombatCommandResult hit = runner.Submit(new CombatCommand.UseAction(zoneStriker.Id, tap.Id, [guard.Id]));
            Assert.True(hit.Accepted, hit.Reason);
            CombatDecision interrupt = Assert.IsType<CombatDecision>(hit.Observation.PendingDecision);
            Assert.Equal(CombatDecisionKind.Interrupt, interrupt.Kind);
            Assert.Equal(guard.Id, interrupt.ActorId);
            CombatDecisionOption option = Assert.Single(interrupt.Options!);

            CombatContinuationState saved = CombatContinuationState.FromJson(CombatContinuationState.ToJson(runner.Capture()));
            CombatRunner restored = CombatRunner.Restore(rules, combat,
            [
                new CombatSide("Party", [Combatant.FromCharacter(rules, guardCharacter)]),
                new CombatSide("Striker", [Combatant.FromCharacter(rules, zoneStriker.Character.Copy())]),
            ], dice, saved, setup: setup);

            CombatCommand.Decide answer = new(interrupt.Id, accept ? option.Id : null);
            CombatCommandResult result = restored.Submit(answer);
            Assert.True(result.Accepted, result.Reason);
            DamageFact damage = Assert.Single(result.Observation.Facts.OfType<DamageFact>(), fact => fact.Who == guard.Name);
            Assert.Equal(expectedDamage, damage.Amount);
            Assert.Equal(accept ? 1 : 0, result.Observation.Facts.OfType<ReactionFact>().Count());
        });
    }

    [Fact]
    public void ClassicGridCombatExecutesDistinctAuthoredTactics()
    {
        ModuleSet set = ModuleLoader.Load(Path.Combine(Rules.FixturesRoot, "test-tactical"), Rules.TestSearchPaths);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition combat = rules.Find(DefinitionTypes.Combat, "test-tactical-ext:tactical_grid", out _)!;
        Definition encounter = rules.Find(DefinitionTypes.Encounter, "test-tactical:gallery", out _)!;
        Definition glasswingDefinition = rules.Find(DefinitionTypes.Character, "test-tactical-ext:glasswing", out _)!;
        Definition dusklarkDefinition = rules.Find(DefinitionTypes.Character, "test-tactical-ext:dusklark", out _)!;

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ITalesRandom streamRandom = new EngineRandom(engine.Random);
            using ITalesRandomStream stream = streamRandom.CreateScoped(9344, "authored-grid-combat");
            DiceRoller dice = new(streamRandom, stream);
            Evaluator evaluator = new(rules, dice);
            Combatant glasswing = Combatant.FromDefinition(rules, glasswingDefinition, "Glasswing", evaluator);
            Combatant dusklark = Combatant.FromDefinition(rules, dusklarkDefinition, "Dusklark", evaluator);
            CombatRunner runner = CombatRunner.Create(rules, combat,
            [
                new CombatSide("Skirmisher", [glasswing]),
                new CombatSide("Duelist", [dusklark]),
            ], dice, encounter, new CombatSetup([new Cell(0, 0), new Cell(2, 0)]));
            Definition track = rules.Reference(combat, "$.track");
            glasswing.Creature.Track(track.Id).Current = 40;
            glasswing.Creature.Track(track.Id).Max = 40;
            dusklark.Creature.Track(track.Id).Current = 40;
            dusklark.Creature.Track(track.Id).Max = 40;
            Assert.True(runner.SetController(glasswing.Id, CombatControlMode.Manual));
            Assert.True(runner.SetController(dusklark.Id, CombatControlMode.Manual));

            CombatField field = CombatField.Of(combat, encounter)!;
            CombatBehaviorController controller = new(rules, combat, field);
            controller.Register(runner.Sides.SelectMany(side => side.Members));
            CombatObservation observation = runner.Start(1);
            Dictionary<string, CombatBehaviorProposal> proposals = [];

            for (int step = 0; step < 6 && proposals.Count < 2; step++)
            {
                Assert.Equal(CombatPhase.AwaitingAction, observation.Phase);
                Combatant actor = runner.Sides.SelectMany(side => side.Members).Single(member => member.Id == observation.ActiveActorId);
                actor.Controller = CombatControlMode.Automatic;
                CombatBehaviorProposal? proposed = controller.Propose(actor, observation);
                Assert.NotNull(proposed);
                CombatBehaviorProposal proposal = proposed!;
                Assert.NotNull(proposal.Command);
                CombatCommandResult result = runner.Submit(proposal.Command!);
                Assert.True(result.Accepted, result.Reason);
                controller.Commit(proposal);
                proposals.TryAdd(actor.Id, proposal);
                observation = result.Observation;
                if (observation.ActiveActorId == actor.Id && observation.Phase == CombatPhase.AwaitingAction)
                {
                    CombatCommandResult ended = runner.Submit(new CombatCommand.EndTurn(actor.Id));
                    Assert.True(ended.Accepted, ended.Reason);
                    observation = ended.Observation;
                }
            }

            CombatCommand.UseAction glasswingCommand = Assert.IsType<CombatCommand.UseAction>(proposals[glasswing.Id].Command);
            CombatCommand.UseAction dusklarkCommand = Assert.IsType<CombatCommand.UseAction>(proposals[dusklark.Id].Command);
            Assert.Contains("test-tactical-ext:withdraw", glasswingCommand.ActionId, StringComparison.Ordinal);
            Assert.Contains("three-action:creature_ranged", dusklarkCommand.ActionId, StringComparison.Ordinal);
            Assert.Equal("test-tactical-ext:skirmisher", proposals[glasswing.Id].Trace?.BehaviorId);
            Assert.Equal("test-tactical-ext", proposals[glasswing.Id].Trace?.BehaviorModule);
            string behaviorFile = (proposals[glasswing.Id].Trace?.BehaviorFile ?? string.Empty).Replace('\\', '/');
            Assert.EndsWith("behaviors/skirmisher.json", behaviorFile, StringComparison.Ordinal);
            Assert.Equal("test-tactical-ext:duelist", proposals[dusklark.Id].Trace?.BehaviorId);
            Assert.Contains(observation.Facts.OfType<MoveFact>(), fact => fact.Who == glasswing.Name);
            Assert.Contains(observation.Facts.OfType<ActionFact>(), fact => fact.Who == dusklark.Name);
        });
    }

    [Fact]
    public void ClassicGridCombatUsesProfilesOnTheAutomaticRunnerPath()
    {
        ModuleSet set = ModuleLoader.Load(Path.Combine(Rules.FixturesRoot, "test-tactical"), Rules.TestSearchPaths);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition combat = rules.Find(DefinitionTypes.Combat, "test-tactical-ext:tactical_grid", out _)!;
        Definition encounter = rules.Find(DefinitionTypes.Encounter, "test-tactical:gallery", out _)!;
        Definition glasswingDefinition = rules.Find(DefinitionTypes.Character, "test-tactical-ext:glasswing", out _)!;
        Definition dusklarkDefinition = rules.Find(DefinitionTypes.Character, "test-tactical-ext:dusklark", out _)!;

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ITalesRandom streamRandom = new EngineRandom(engine.Random);
            using ITalesRandomStream stream = streamRandom.CreateScoped(9344, "authored-grid-automatic");
            DiceRoller dice = new(streamRandom, stream);
            Evaluator evaluator = new(rules, dice);
            Combatant glasswing = Combatant.FromDefinition(rules, glasswingDefinition, "Glasswing", evaluator);
            Combatant dusklark = Combatant.FromDefinition(rules, dusklarkDefinition, "Dusklark", evaluator);
            CombatRunner runner = CombatRunner.Create(rules, combat,
            [
                new CombatSide("Skirmisher", [glasswing]),
                new CombatSide("Duelist", [dusklark]),
            ], dice, encounter, new CombatSetup([new Cell(0, 0), new Cell(2, 0)]));
            Definition track = rules.Reference(combat, "$.track");
            glasswing.Creature.Track(track.Id).Current = 40;
            glasswing.Creature.Track(track.Id).Max = 40;
            dusklark.Creature.Track(track.Id).Current = 40;
            dusklark.Creature.Track(track.Id).Max = 40;

            CombatObservation observation = runner.Start(1);
            Assert.Equal(CombatPhase.Ended, observation.Phase);
            Assert.Contains(observation.Facts.OfType<ActionFact>(), fact => fact.Who == glasswing.Name && fact.Action == "Withdraw");
            Assert.Contains(observation.Facts.OfType<ActionFact>(), fact => fact.Who == dusklark.Name && fact.Action == "Needle volley");
            Assert.Contains(observation.Facts.OfType<MoveFact>(), fact => fact.Who == glasswing.Name);
        });
    }

    [Fact]
    public void AutomaticBehaviorPlanStateRoundTripsThroughRunnerContinuation()
    {
        ModuleSet set = ModuleLoader.Load(Path.Combine(Rules.FixturesRoot, "test-tactical"), Rules.TestSearchPaths);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition combat = rules.Find(DefinitionTypes.Combat, "test-tactical-ext:tactical_grid", out _)!;
        Definition encounter = rules.Find(DefinitionTypes.Encounter, "test-tactical:gallery", out _)!;
        Definition glasswingDefinition = rules.Find(DefinitionTypes.Character, "test-tactical-ext:glasswing", out _)!;
        Definition dusklarkDefinition = rules.Find(DefinitionTypes.Character, "test-tactical-ext:dusklark", out _)!;

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ITalesRandom streamRandom = new EngineRandom(engine.Random);
            using ITalesRandomStream stream = streamRandom.CreateScoped(9344, "authored-grid-restore");
            DiceRoller dice = new(streamRandom, stream);
            Evaluator evaluator = new(rules, dice);
            Combatant glasswing = Combatant.FromDefinition(rules, glasswingDefinition, "Glasswing", evaluator);
            Combatant dusklark = Combatant.FromDefinition(rules, dusklarkDefinition, "Dusklark", evaluator);
            IReadOnlyList<CombatSide> sides =
            [
                new CombatSide("Skirmisher", [glasswing]),
                new CombatSide("Duelist", [dusklark]),
            ];
            CombatSetup setup = new([new Cell(0, 0), new Cell(2, 0)]);
            CombatRunner runner = CombatRunner.Create(rules, combat, sides, dice, encounter, setup);
            Definition track = rules.Reference(combat, "$.track");
            glasswing.Creature.Track(track.Id).Current = 40;
            glasswing.Creature.Track(track.Id).Max = 40;
            dusklark.Creature.Track(track.Id).Current = 40;
            dusklark.Creature.Track(track.Id).Max = 40;

            // Give Glasswing a 1-action turn so it pauses mid-plan after step 0 (Withdraw) for continuation capture.
            glasswing.Creature.Values["actions"] = 1;
            runner.Start(1);
            CombatContinuationState snapshot = runner.Capture();
            CombatContinuationState fromJson = CombatContinuationState.FromJson(CombatContinuationState.ToJson(snapshot));
            Assert.Contains(glasswing.Id, fromJson.BehaviorStates.Keys);
            Assert.Equal(1, fromJson.BehaviorStates[glasswing.Id].StepIndex);

            CombatRunner restored = CombatRunner.Restore(rules, combat, sides, dice, fromJson, encounter, setup);
            Assert.Equal(
                fromJson.BehaviorStates[glasswing.Id].StepIndex,
                restored.BehaviorController.States[glasswing.Id].StepIndex);
            Assert.Equal(CombatPhase.Ended, restored.Observe().Phase);
        });
    }

    [Fact]
    public void OriginalZonesCombatExecutesAThreeActionAuthoredPlan()
    {
        ModuleSet set = ModuleLoader.Load(Path.Combine(FixturesRoot, "tactical-zones"), [FixturesRoot]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition combat = rules.Find(DefinitionTypes.Combat, "tactical-zones:zones", out _)!;
        Definition encounter = rules.Find(DefinitionTypes.Encounter, "tactical-zones:zones", out _)!;
        Definition monster = rules.Find(DefinitionTypes.Character, "tactical-zones:zone_duelist", out _)!;

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ITalesRandom streamRandom = new EngineRandom(engine.Random);
            using ITalesRandomStream stream = streamRandom.CreateScoped(9344, "authored-zones-combat");
            DiceRoller dice = new(streamRandom, stream);
            Evaluator evaluator = new(rules, dice);
            Combatant first = Combatant.FromDefinition(rules, monster, "Zone Alpha", evaluator);
            Combatant second = Combatant.FromDefinition(rules, monster, "Zone Beta", evaluator);
            CombatRunner runner = CombatRunner.Create(rules, combat,
            [
                new CombatSide("Alpha", [first]),
                new CombatSide("Beta", [second]),
            ], dice, encounter, new CombatSetup([new Cell(0, 0), new Cell(0, 0)]));
            Definition track = rules.Reference(combat, "$.track");
            first.Creature.Track(track.Id).Current = 100;
            first.Creature.Track(track.Id).Max = 100;
            second.Creature.Track(track.Id).Current = 100;
            second.Creature.Track(track.Id).Max = 100;
            Assert.True(runner.SetController(first.Id, CombatControlMode.Manual));
            Assert.True(runner.SetController(second.Id, CombatControlMode.Manual));

            CombatField field = CombatField.Of(combat, encounter)!;
            Assert.True(field.Zones);
            Assert.Equal(new Cell(0, 0), first.Creature.Position);
            Assert.Equal(new Cell(0, 0), second.Creature.Position);
            CombatBehaviorController controller = new(rules, combat, field);
            controller.Register(runner.Sides.SelectMany(side => side.Members));
            CombatObservation observation = runner.Start(1);
            Combatant actor = runner.Sides.SelectMany(side => side.Members).Single(member => member.Id == observation.ActiveActorId);
            actor.Controller = CombatControlMode.Automatic;

            for (int step = 0; step < 3; step++)
            {
                Assert.Equal(CombatPhase.AwaitingAction, observation.Phase);
                CombatBehaviorProposal? proposed = controller.Propose(actor, observation);
                Assert.NotNull(proposed);
                CombatBehaviorProposal proposal = proposed!;
                Assert.Contains("ascend:melee_attack", Assert.IsType<CombatCommand.UseAction>(proposal.Command).ActionId, StringComparison.Ordinal);
                CombatCommandResult result = runner.Submit(proposal.Command!);
                Assert.True(result.Accepted, result.Reason);
                controller.Commit(proposal);
                observation = result.Observation;
            }

            Assert.Equal(3, observation.Facts.OfType<ActionFact>().Count(fact => fact.Who == actor.Name));
            Assert.Equal("tactical-zones:three_beats", controller.ProfileFor(actor)?.Definition.QualifiedId);
            Assert.Empty(controller.States);
        });
    }

    [Fact]
    public void OriginalZonesAutomaticRunnerUsesTheThreeActionPlanAndPreservesTraceOptIn()
    {
        ModuleSet set = ModuleLoader.Load(Path.Combine(FixturesRoot, "tactical-zones"), [FixturesRoot]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition combat = rules.Find(DefinitionTypes.Combat, "tactical-zones:zones", out _)!;
        Definition encounter = rules.Find(DefinitionTypes.Encounter, "tactical-zones:zones", out _)!;
        Definition monster = rules.Find(DefinitionTypes.Character, "tactical-zones:zone_duelist", out _)!;

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            static (CombatObservation Observation, string Facts) Run(
                RuleSet rules,
                Definition combat,
                Definition encounter,
                Definition monster,
                IEngineContext engine,
                bool collect)
            {
                ITalesRandom streamRandom = new EngineRandom(engine.Random);
            using ITalesRandomStream stream = streamRandom.CreateScoped(9344, "authored-zones-trace-compare");
                DiceRoller dice = new(streamRandom, stream);
                Evaluator evaluator = new(rules, dice);
                Combatant first = Combatant.FromDefinition(rules, monster, "Zone Alpha", evaluator);
                Combatant second = Combatant.FromDefinition(rules, monster, "Zone Beta", evaluator);
                CombatRunner runner = CombatRunner.Create(rules, combat,
                [
                    new CombatSide("Alpha", [first]),
                    new CombatSide("Beta", [second]),
                ], dice, encounter, new CombatSetup([new Cell(0, 0), new Cell(0, 0)]));
                Definition track = rules.Reference(combat, "$.track");
                first.Creature.Track(track.Id).Current = 100;
                first.Creature.Track(track.Id).Max = 100;
                second.Creature.Track(track.Id).Current = 100;
                second.Creature.Track(track.Id).Max = 100;
                runner.CollectBehaviorTraces = collect;
                CombatObservation observation = runner.Start(1);
                string facts = string.Join("\n", observation.Facts.Select(fact => $"{fact.Kind}|{fact.Describe()}|{string.Join(',', fact.Rolls)}"));
                return (observation, facts);
            }

            (CombatObservation withoutTrace, string withoutFacts) = Run(rules, combat, encounter, monster, engine, collect: false);
            (CombatObservation withTrace, string withFacts) = Run(rules, combat, encounter, monster, engine, collect: true);
            Assert.Equal(CombatPhase.Ended, withTrace.Phase);
            Assert.Equal(withoutFacts, withFacts);
            Assert.Empty(withoutTrace.BehaviorTraces);
            Assert.Equal(6, withTrace.BehaviorTraces.Count);
            Assert.All(withTrace.BehaviorTraces, trace => Assert.True(trace.Round > 0));
            Assert.Equal(3, withTrace.Facts.OfType<ActionFact>().Count(fact => fact.Who == "Zone Alpha"));
            Assert.Equal(3, withTrace.Facts.OfType<ActionFact>().Count(fact => fact.Who == "Zone Beta"));
            Assert.Equal(0, withTrace.Combatants.Single(member => member.Name == "Zone Alpha").Budget["standard"]);
            Assert.Equal(0, withTrace.Combatants.Single(member => member.Name == "Zone Beta").Budget["standard"]);
        });
    }

    [Fact]
    public void AutomaticRunnerUsesAuthoredRetreatFallbackAndTerminatesUnsupportedAction()
    {
        using TempModules scratch = new();
        string module = scratch.Module("retreat", "extension", requires: TempModules.Require("classic", "*"));
        scratch.Write("retreat/behaviors/retreat.json", """
            {
              "type": "combat-behavior",
              "id": "retreat",
              "name": "Retreat when unavailable",
              "fallback": "flee",
              "rules": [
                {
                  "steps": [
                    { "action": { "action": "classic:melee_attack", "damage": "1d6" }, "target": "enemy" }
                  ]
                }
              ]
            }
            """);

        ModuleSet set = ModuleLoader.Load(module, [scratch.Root, .. Rules.TestSearchPaths]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        CombatBehaviorProfile profile = Assert.Single(rules.CombatBehaviors.Values);
        Definition combat = rules.Find(DefinitionTypes.Combat, "classic:standard", out _)!;
        Definition close = rules.Find(DefinitionTypes.Action, "classic:close", out _)!;

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ITalesRandom streamRandom = new EngineRandom(engine.Random);
            using ITalesRandomStream stream = streamRandom.CreateScoped(9344, "authored-retreat");
            DiceRoller dice = new(streamRandom, stream);
            Combatant retreating = TestFighters.Plain(rules, "Retreater", "retreater", side: 0, hitPoints: 20, maximum: 20, ("max_hit_points", 20));
            Combatant target = TestFighters.Plain(rules, "Target", "target", side: 1, hitPoints: 20, maximum: 20, ("max_hit_points", 20));
            CombatRunner runner = CombatRunner.Create(rules, combat,
            [
                new CombatSide("Party", [retreating]),
                new CombatSide("Enemy", [target]),
            ], dice);
            TestFighters.Only(retreating, new UseOption(close, "Close", new Dictionary<string, CompiledExpression>()));
            TestFighters.Only(target);
            runner.BehaviorController.Assign(retreating.Id, profile);
            runner.CollectBehaviorTraces = true;

            CombatObservation observation = runner.Start(2);
            Assert.Equal(CombatPhase.Ended, observation.Phase);
            Assert.True(retreating.Escaped, $"phase={observation.Phase}; facts={string.Join(" || ", observation.Facts.Select(fact => fact.Describe()))}; traces={string.Join(" || ", observation.BehaviorTraces.Select(trace => $"{trace.ActorId}:{trace.Fallback}:{trace.Reason}"))}");
            Assert.Equal(1, observation.Winner);
            CombatBehaviorTrace trace = Assert.Single(observation.BehaviorTraces);
            Assert.Equal(CombatBehaviorFallback.Flee, trace.Fallback);
            Assert.Contains(trace.Alternatives, alternative => alternative.Status == "unavailable");
        });
    }

    [Fact]
    public void OriginalZonesCommonAdvanceIsAReachableMovementChoice()
    {
        ModuleSet set = ModuleLoader.Load(Path.Combine(FixturesRoot, "tactical-zones"), [FixturesRoot]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition combat = rules.Find(DefinitionTypes.Combat, "tactical-zones:zones", out _)!;
        Definition encounter = rules.Find(DefinitionTypes.Encounter, "tactical-zones:zones", out _)!;
        Definition monster = rules.Find(DefinitionTypes.Character, "tactical-zones:zone_duelist", out _)!;

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ITalesRandom streamRandom = new EngineRandom(engine.Random);
            using ITalesRandomStream stream = streamRandom.CreateScoped(9344, "authored-zones-movement");
            DiceRoller dice = new(streamRandom, stream);
            Evaluator evaluator = new(rules, dice);
            Combatant first = Combatant.FromDefinition(rules, monster, "Zone Alpha", evaluator);
            Combatant second = Combatant.FromDefinition(rules, monster, "Zone Beta", evaluator);
            CombatRunner runner = CombatRunner.Create(rules, combat,
            [
                new CombatSide("Alpha", [first]),
                new CombatSide("Beta", [second]),
            ], dice, encounter, new CombatSetup([new Cell(0, 0), new Cell(3, 0)]));
            Assert.True(runner.SetController(first.Id, CombatControlMode.Manual));
            Assert.True(runner.SetController(second.Id, CombatControlMode.Manual));

            CombatObservation observation = runner.Start(1);
            Assert.Equal(CombatPhase.AwaitingAction, observation.Phase);
            Assert.NotNull(observation.PendingDecision);
            Assert.Contains(
                observation.PendingDecision!.Actions,
                choice => choice.ActionId == "tactical-zones:advance" && choice.Moves.Count > 0);
        });
    }

    [Fact]
    public void TacticalCampaignDeploysTwelveMembersAndSelectsIvyWarder()
    {
        ModuleSet set = ModuleLoader.Load(Path.Combine(Rules.FixturesRoot, "test-tactical"), Rules.TestSearchPaths);
        Assert.Empty(set.Diagnostics);
        List<Character> party = BuildThreeActionParty(set, 11);
        Definition campaign = set.Rules!.Find(DefinitionTypes.Campaign, "test-tactical:tactical_expedition", out _)!;

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignState state = CampaignRunner.NewState(set.Rules!, campaign, party, 9345);
            CampaignRunner runner = new(set.Rules!, state);
            runner.Begin(new EngineRandom(engine.Random));
            runner.Execute("choose 1", new EngineRandom(engine.Random));
            Assert.Equal(12, state.Party.Count);
            Character ivy = Assert.Single(state.Party, character => character.Template is not null);
            Combatant companion = Combatant.FromCharacter(set.Rules!, ivy);
            Definition combat = set.Rules!.Find(DefinitionTypes.Combat, "test-tactical-ext:tactical_grid", out _)!;
            CombatBehaviorController controller = new(set.Rules!, combat, CombatField.Of(combat));
            controller.Register([companion]);
            Assert.Equal("test-tactical-ext:warder", controller.ProfileFor(companion)?.Definition.QualifiedId);

            List<PlayFact> fightFacts = runner.Execute("forward", new EngineRandom(engine.Random));
            FightFact fight = Assert.Single(fightFacts.OfType<FightFact>());
            IReadOnlyList<FightMember> partyMembers = fight.Members.Where(member => member.Side == 0).ToList();
            Assert.Equal(12, partyMembers.Count);
            Assert.All(partyMembers, member => Assert.NotNull(member.Position));
            Assert.Equal(partyMembers.Count, partyMembers.Select(member => member.Position).Distinct().Count());
        });
    }

    [Fact]
    public void TacticalCampaignAutomaticProfilesAndControllerSwitchPreserveIvyResources()
    {
        ModuleSet set = ModuleLoader.Load(Path.Combine(Rules.FixturesRoot, "test-tactical"), Rules.TestSearchPaths);
        Assert.Empty(set.Diagnostics);
        List<Character> party = BuildThreeActionParty(set, 11);
        Definition campaign = set.Rules!.Find(DefinitionTypes.Campaign, "test-tactical:tactical_expedition", out _)!;

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignState state = CampaignRunner.NewState(set.Rules!, campaign, party, 9345);
            CampaignRunner runner = new(set.Rules!, state)
            {
                DefaultCombatControl = CombatControlMode.Manual,
            };
            runner.Begin(new EngineRandom(engine.Random));
            runner.Execute("choose 1", new EngineRandom(engine.Random));
            Character ivy = Assert.Single(state.Party, character => character.Template is not null);
            decimal? fontBefore = ivy.Tracks["font"].Current;

            runner.Execute("forward", new EngineRandom(engine.Random));
            Assert.NotNull(state.PendingCombat);
            CombatObservation waiting = Assert.IsType<CombatObservation>(runner.Fights.Current);
            Assert.Equal(CombatPhase.AwaitingAction, waiting.Phase);
            CombatantObservation ivyView = Assert.Single(waiting.Combatants, member => member.Name == ivy.Name);
            Assert.Equal(CombatControlMode.Automatic, ivyView.Controller);
            Assert.Equal(fontBefore, ivyView.Tracks["font"]);

            CampaignCombatCommandResult manualResult = runner.Fights.SetCombatController(ivyView.Id, CombatControlMode.Manual, new EngineRandom(engine.Random));
            Assert.True(manualResult.Accepted, manualResult.Reason);
            CombatantObservation ivyManual = Assert.Single(manualResult.Observation.Combatants, member => member.Id == ivyView.Id);
            Assert.Equal(CombatControlMode.Manual, ivyManual.Controller);
            Assert.Equal(fontBefore, ivyManual.Tracks["font"]);

            CampaignCombatCommandResult switchResult = runner.Fights.SetCombatController(ivyView.Id, CombatControlMode.Automatic, new EngineRandom(engine.Random));
            Assert.True(switchResult.Accepted, switchResult.Reason);
            Assert.Equal(CombatControlMode.Automatic, switchResult.Observation.Combatants.Single(member => member.Id == ivyView.Id).Controller);
            Assert.Equal(fontBefore, switchResult.Observation.Combatants.Single(member => member.Id == ivyView.Id).Tracks["font"]);

            List<PlayFact> facts = [.. switchResult.Facts];
            while (state.PendingCombat is not null)
            {
                CombatObservation observation = Assert.IsType<CombatObservation>(runner.Fights.Current);
                List<string> manualParty = observation.Combatants
                    .Where(member => member.Side == 0 && member.Controller == CombatControlMode.Manual && !member.Defeated)
                    .Select(member => member.Id)
                    .ToList();
                Assert.NotEmpty(manualParty);
                foreach (string actorId in manualParty)
                {
                    CampaignCombatCommandResult result = runner.Fights.SetCombatController(actorId, CombatControlMode.Automatic, new EngineRandom(engine.Random));
                    Assert.True(result.Accepted, result.Reason);
                    facts.AddRange(result.Facts);
                    if (state.PendingCombat is null)
                    {
                        break;
                    }
                }
            }

            FightFact fight = Assert.Single(facts.OfType<FightFact>());
            Assert.Equal(FightOutcome.Won, fight.Outcome);
            Assert.Contains(fight.Facts.OfType<ActionFact>(), fact => fact.Who == "Glasswing" && (fact.Action == "Withdraw" || fact.Action == "Needle volley"));
            Assert.Contains(fight.Facts.OfType<ActionFact>(), fact => fact.Who == "Dusklark" && fact.Action == "Needle volley");
        });
    }

    [Fact]
    public void TacticalCampaignPackedContinuationReachesACombatOutcome()
    {
        using TempModules scratch = new();
        ModuleSet source = ModuleLoader.Load(Path.Combine(Rules.FixturesRoot, "test-tactical"), Rules.TestSearchPaths);
        Assert.Empty(source.Diagnostics);
        List<Character> party = BuildThreeActionParty(source, 11);
        Definition campaign = source.Rules!.Find(DefinitionTypes.Campaign, "test-tactical:tactical_expedition", out _)!;
        string pendingSave;

        using (EngineTestHost sourceHost = EngineTestHost.Create())
        {
            pendingSave = sourceHost.Call(engine =>
            {
                CampaignState state = CampaignRunner.NewState(source.Rules!, campaign, party, 9344);
                CampaignRunner runner = new(source.Rules!, state)
                {
                    DefaultCombatControl = CombatControlMode.Manual,
                };
                runner.Begin(new EngineRandom(engine.Random));
                runner.Execute("choose 1", new EngineRandom(engine.Random));
                runner.Execute("forward", new EngineRandom(engine.Random));
                Assert.NotNull(state.PendingCombat);
                return SaveFile.ToJson(state, source);
            });
        }

        string library = Path.Combine(scratch.Root, "library");
        string[] ids = ["three-action", "test-art", "test-tactical-ext", "test-tactical"];
        List<string> containers = [];
        foreach (string id in ids)
        {
            string output = Path.Combine(library, $"{id}-0.1.0.rpak");
            (int code, string printed) = CampaignTests.Run(scratch, "module", "pack", Rules.TestModulePath(id), "--modules", ModulesRoot, "--modules", Rules.FixturesRoot, "--output", output);
            Assert.True(code == 0, printed);
            containers.Add(output);
        }

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            List<ProductContentBundle> bundles = containers
                .Select(path => ProductContentBundle.OpenContainer(engine.Content, path))
                .ToList();
            try
            {
                List<ModuleSource> sources = bundles.Select(bundle => (ModuleSource)new BundleModuleSource(bundle)).ToList();
                ModuleSet installed = ModuleLoader.Load(sources[^1], sources, containers, "Install the tactical module containers.");
                Assert.Empty(installed.Diagnostics);
                List<ModuleDiagnostic> problems = [];
                CampaignState? state = SaveFile.Read(System.Text.Encoding.UTF8.GetBytes(pendingSave), "packed-continuation", installed, problems);
                Assert.Empty(problems);
                Assert.NotNull(state);
                CampaignRunner runner = new(installed.Rules!, state!);
                Assert.NotNull(runner.Fights.ObserveCombat(new EngineRandom(engine.Random)));

                List<PlayFact> facts = [];
                while (state!.PendingCombat is not null)
                {
                    CombatObservation observation = Assert.IsType<CombatObservation>(runner.Fights.Current);
                    List<string> manualParty = observation.Combatants
                        .Where(member => member.Side == 0 && member.Controller == CombatControlMode.Manual && !member.Defeated)
                        .Select(member => member.Id)
                        .ToList();
                    Assert.NotEmpty(manualParty);
                    foreach (string actorId in manualParty)
                    {
                        CampaignCombatCommandResult result = runner.Fights.SetCombatController(actorId, CombatControlMode.Automatic, new EngineRandom(engine.Random));
                        Assert.True(result.Accepted, result.Reason);
                        facts.AddRange(result.Facts);
                        if (state.PendingCombat is null)
                        {
                            break;
                        }
                    }
                }

                FightFact fight = Assert.Single(facts.OfType<FightFact>());
                Assert.Equal(FightOutcome.Won, fight.Outcome);
                Assert.Contains(fight.Facts, fact => fact.Kind == "action");
            }
            finally
            {
                bundles.ForEach(bundle => bundle.Dispose());
            }
        });
    }

    [Fact]
    public void TacticalCampaignPacksAndPlaysFromInstalledContainers()
    {
        using TempModules scratch = new();
        string library = Path.Combine(scratch.Root, "library");
        string[] ids = ["three-action", "test-art", "test-tactical-ext", "test-tactical"];
        List<string> containers = [];
        foreach (string id in ids)
        {
            string output = Path.Combine(library, $"{id}-0.1.0.rpak");
            (int code, string printed) = CampaignTests.Run(scratch, "module", "pack", Rules.TestModulePath(id), "--modules", ModulesRoot, "--modules", Rules.FixturesRoot, "--output", output);
            Assert.True(code == 0, printed);
            containers.Add(output);
        }

        ModuleSet fromDirectories = ModuleLoader.Load(Path.Combine(Rules.FixturesRoot, "test-tactical"), Rules.TestSearchPaths);
        Assert.Empty(fromDirectories.Diagnostics);

        using EngineTestHost host = EngineTestHost.Create();
        string fromContainers = host.Call(engine =>
        {
            List<ProductContentBundle> bundles = containers
                .Select(path => ProductContentBundle.OpenContainer(engine.Content, path))
                .ToList();
            try
            {
                List<ModuleSource> sources = bundles.Select(bundle => (ModuleSource)new BundleModuleSource(bundle)).ToList();
                ModuleSet set = ModuleLoader.Load(sources[^1], sources, containers, "Install the tactical module containers.");
                Assert.Empty(set.Diagnostics);
                return PlayInitial(set, engine);
            }
            finally
            {
                bundles.ForEach(bundle => bundle.Dispose());
            }
        });

        string directoryPlay = host.Call(engine => PlayInitial(fromDirectories, engine));
        Assert.Equal(directoryPlay, KeptContent.WithoutIdentities(fromContainers));
    }

    private static CombatBehaviorProfile Profile(RuleSet rules, string qualifiedId)
    {
        Definition behavior = rules.Find(DefinitionTypes.CombatBehavior, qualifiedId, out _)!;
        return rules.CombatBehaviorOf(behavior)!;
    }

    private static string PlayInitial(ModuleSet set, IEngineContext engine)
    {
        List<Character> party = BuildThreeActionParty(set, 12);

        Definition campaign = set.Rules!.Find(DefinitionTypes.Campaign, "test-tactical:tactical_expedition", out _)!;
        CampaignState state = CampaignRunner.NewState(set.Rules!, campaign, party, 17);
        CampaignRunner runner = new(set.Rules!, state);
        runner.Begin(new EngineRandom(engine.Random));
        runner.Execute("status", new EngineRandom(engine.Random));
        return SaveFile.ToJson(state, set);
    }

    internal static List<Character> BuildThreeActionParty(ModuleSet set, int count)
    {
        RuleSet rules = set.Rules!;
        List<Character> party = [];
        Definition longsword = rules.Find(DefinitionTypes.Item, "three-action:longsword", out _)!;
        Definition shortbow = rules.Find(DefinitionTypes.Item, "three-action:shortbow", out _)!;
        Definition breastplate = rules.Find(DefinitionTypes.Item, "three-action:breastplate", out _)!;
        Definition leather = rules.Find(DefinitionTypes.Item, "three-action:leather", out _)!;

        for (int index = 0; index < count; index++)
        {
            bool fighter = index % 2 == 0;
            string name = index == 0 ? "Ada" : index == 1 ? "Brom" : $"Expeditioner {index + 1:00}";
            using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(9345, $"tactical-party-{index}");
            DiceRoller dice = new(DeterministicRandom.Shared, stream);
            List<ModuleDiagnostic> problems = [];
            Character? character = CharacterMaker.Build(
                rules,
                Character.StampsOf(set),
                new CharacterBuildSpec(
                    name,
                    Race: "three-action:human",
                    Classes: [fighter ? "three-action:fighter" : "three-action:rogue"],
                    Attributes: fighter
                        ? new Dictionary<string, decimal> { ["str"] = 18, ["dex"] = 14, ["con"] = 14, ["int"] = 10, ["wis"] = 12, ["cha"] = 10 }
                        : new Dictionary<string, decimal> { ["str"] = 12, ["dex"] = 18, ["con"] = 14, ["int"] = 10, ["wis"] = 14, ["cha"] = 10 },
                    Features: fighter
                        ? ["three-action:versatile_human", "three-action:warrior", "three-action:vicious_swing"]
                        : ["three-action:versatile_human", "three-action:criminal", "three-action:thief", "three-action:nimble_dodge"]),
                dice,
                problems);
            Assert.Empty(problems);
            Assert.NotNull(character);
            character!.Equipment.Add(fighter ? longsword : shortbow);
            character.Equipment.Add(fighter ? breastplate : leather);
            party.Add(character);
        }

        return party;
    }
}
