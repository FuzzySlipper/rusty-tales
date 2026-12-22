using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// A fight whose reactions a player answers must resolve exactly as the same
/// fight whose reactions run by themselves: each case plays a round
/// or two automatically, then again answering every choice, with and without a save
/// at each one, and compares the whole transcript.
/// </summary>
public sealed class ManualReactionParityTests
{
    private const string PlainStrike = """
        "check": "aim", "outcomes": { "success": [ { "op": "damage", "amount": "4" } ] }
        """;

    /// <summary>Name, what the attacker's strike does, the guard's trigger, what its reaction does.</summary>
    public static TheoryData<string, string, string, string> Strikes => new()
    {
        { "portions after hit", $$""" "portions": "3", {{PlainStrike}} """, "hit", """ "target": "self", "always": [ { "op": "reduce_damage", "amount": "2", "to": "self" } ] """ },
        { "portions after targeted", $$""" "portions": "3", {{PlainStrike}} """, "targeted", """ "target": "enemy", "always": [ { "op": "damage", "amount": "1" } ] """ },
        { "portions after damaged", $$""" "portions": "3", {{PlainStrike}} """, "damaged", """ "target": "enemy", "always": [ { "op": "damage", "amount": "1" } ] """ },
        { "portions felling a guard", """ "portions": "3", "always": [ { "op": "damage", "amount": "25" } ] """, "ally_defeated", """ "target": "enemy", "always": [ { "op": "damage", "amount": "1" } ] """ },
        { "swings after hit", $$""" "swings": "3", {{PlainStrike}} """, "hit", """ "target": "self", "always": [ { "op": "reduce_damage", "amount": "2", "to": "self" } ] """ },
        { "swings after targeted", $$""" "swings": "3", {{PlainStrike}} """, "targeted", """ "target": "enemy", "always": [ { "op": "damage", "amount": "1" } ] """ },
        { "swings stopped by a fall", """ "swings": "3", "always": [ { "op": "damage", "amount": "12" } ] """, "hit", """ "target": "self", "always": [ { "op": "reduce_damage", "amount": "2", "to": "self" } ] """ },
        { "always after a hit in outcomes", $$""" {{PlainStrike}}, "always": [ { "op": "damage", "amount": "1", "to": "self" } ] """, "hit", """ "target": "self", "always": [ { "op": "reduce_damage", "amount": "2", "to": "self" } ] """ },
        { "target bonus after targeted", """ "check": "aim", "check_target_bonus": "20", "outcomes": { "success": [ { "op": "damage", "amount": "4" } ], "failure": [ { "op": "damage", "amount": "1" } ] } """, "targeted", """ "target": "enemy", "always": [ { "op": "damage", "amount": "1" } ] """ },
        { "hit location after targeted", """ "check": "aim", "hit_location": { "check": "pierce", "outcomes": { "success": [ { "op": "damage", "amount": "1" } ] } }, "location_outcomes": { "body": [ { "op": "damage", "amount": "3 + hit.defense" } ] }, "always": [ { "op": "damage", "amount": "1", "to": "self" } ] """, "targeted", """ "target": "enemy", "always": [ { "op": "damage", "amount": "1" } ] """ },
        { "hit location after hit in outcomes", """ "check": "aim", "outcomes": { "success": [ { "op": "damage", "amount": "4" } ] }, "hit_location": { "check": "pierce" }, "location_outcomes": { "body": [ { "op": "damage", "amount": "3 + hit.defense" } ] } """, "hit", """ "target": "self", "always": [ { "op": "reduce_damage", "amount": "2", "to": "self" } ] """ },
        { "each location operation after a hit", """ "location_outcomes": { "body": [ { "op": "damage", "amount": "1d4 + hit.defense" }, { "op": "damage", "amount": "1d4 + hit.defense" }, { "op": "damage", "amount": "hit.defense" } ] } """, "hit", """ "target": "self", "always": [ { "op": "reduce_damage", "amount": "1d2", "to": "self" } ] """ },
        { "always after a hit in location outcomes", """ "check": "aim", "location_outcomes": { "body": [ { "op": "damage", "amount": "3" } ] }, "always": [ { "op": "damage", "amount": "1", "to": "self" } ] """, "hit", """ "target": "self", "always": [ { "op": "reduce_damage", "amount": "2", "to": "self" } ] """ },
        { "a post-roll choice inside a reaction", $$""" {{PlainStrike}} """, "targeted", """ "target": "enemy", "check": "lucky_aim", "outcomes": { "success": [ { "op": "damage", "amount": "3" } ] } """ },
        { "a post-roll choice inside a hit reaction", $$""" {{PlainStrike}}, "always": [ { "op": "damage", "amount": "1", "to": "self" } ] """, "hit", """ "target": "enemy", "check": "lucky_aim", "outcomes": { "success": [ { "op": "damage", "amount": "3" } ] } """ },
    };

    [Theory]
    [MemberData(nameof(Strikes))]
    public void AnsweringReactionsResolvesLikeTheAutomaticFight(string name, string strike, string trigger, string reaction)
    {
        _ = name;
        using TempModules modules = new();
        string root = Ruleset(modules, strike);
        modules.Write("rules/answer.json", $$"""
            { "type": "action", "id": "answer", "name": "Answer", "cost": { "reaction": 0 }, {{reaction}} }
            """);
        modules.Write("rules/answer_reaction.json", $$"""
            { "type": "reaction", "id": "answer_reaction", "name": "Answer", "trigger": "{{trigger}}", "cost": { "reaction": 1 }, "use": { "action": "answer" } }
            """);
        AssertParity(Rules.LoadValid(root), "duel", ["attacker"], ["guard", "guard", "guard"], manual: [1, 2, 3]);
    }

    [Fact]
    public void APostRollChoiceOnTheAttackKeepsItsLaterStagesAndPortions()
    {
        using TempModules modules = new();
        string root = Ruleset(modules, """
            "portions": "2", "check": "lucky_aim", "outcomes": { "success": [ { "op": "damage", "amount": "2" } ] },
            "hit_location": { "check": "lucky_aim" }, "location_outcomes": { "body": [ { "op": "damage", "amount": "3 + hit.defense" } ] },
            "always": [ { "op": "damage", "amount": "1", "to": "self" } ]
            """);
        modules.Write("rules/answer.json", """
            { "type": "action", "id": "answer", "name": "Answer", "cost": { "reaction": 0 }, "target": "enemy", "always": [ { "op": "damage", "amount": "1" } ] }
            """);
        modules.Write("rules/answer_reaction.json", """
            { "type": "reaction", "id": "answer_reaction", "name": "Answer", "trigger": "damaged", "cost": { "reaction": 1 }, "use": { "action": "answer" } }
            """);
        AssertParity(Rules.LoadValid(root), "duel", ["attacker"], ["bystander"], manual: [0]);
    }

    [Fact]
    public void ACounterToAnAutomaticReactionLeavesTheFirstActionItsRest()
    {
        using TempModules modules = new();
        string root = Ruleset(modules, $$""" "swings": "2", {{PlainStrike}}, "always": [ { "op": "damage", "amount": "1", "to": "self" } ] """, """, "reactions": [ "counter_reaction" ]""");
        modules.Write("rules/answer.json", """
            { "type": "action", "id": "answer", "name": "Answer", "cost": { "reaction": 0 }, "target": "enemy", "always": [ { "op": "damage", "amount": "2" }, { "op": "damage", "amount": "1" } ] }
            """);
        modules.Write("rules/answer_reaction.json", """
            { "type": "reaction", "id": "answer_reaction", "name": "Answer", "trigger": "damaged", "cost": { "reaction": 1 }, "use": { "action": "answer" } }
            """);
        modules.Write("rules/counter.json", """
            { "type": "action", "id": "counter", "name": "Counter", "cost": { "reaction": 0 }, "target": "self", "always": [ { "op": "reduce_damage", "amount": "1", "to": "self" } ] }
            """);
        modules.Write("rules/counter_reaction.json", """
            { "type": "reaction", "id": "counter_reaction", "name": "Counter", "trigger": "hit", "counter": true, "cost": { "reaction": 1 }, "use": { "action": "counter" } }
            """);
        RuleSet rules = Rules.LoadValid(root);
        AssertParity(rules, "duel", ["attacker"], ["guard"], manual: [0]);
        AssertParity(rules, "duel", ["attacker"], ["guard"], manual: [1]);
        AssertParity(rules, "duel", ["attacker"], ["guard"], manual: [0, 1]);
    }

    [Fact]
    public void NothingAnswersACounterReaction()
    {
        using TempModules modules = new();
        string root = Ruleset(modules, """ "always": [ { "op": "damage", "amount": "4" } ] """, """, "reactions": [ "answer_reaction" ]""");
        modules.Write("rules/answer.json", """
            { "type": "action", "id": "answer", "name": "Answer", "cost": { "reaction": 0 }, "target": "enemy", "always": [ { "op": "damage", "amount": "1" } ] }
            """);
        modules.Write("rules/answer_reaction.json", """
            { "type": "reaction", "id": "answer_reaction", "name": "Answer", "trigger": "hit", "counter": true, "cost": { "reaction": 1 }, "use": { "action": "answer" } }
            """);
        RuleSet rules = Rules.LoadValid(root);
        AssertParity(rules, "plenty", ["attacker"], ["guard"], manual: [0, 1]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void AStepAnOpportunityAttackInterruptsStillSetsOffItsCell(int watchers)
    {
        using TempModules modules = new();
        string root = Ruleset(modules, PlainStrike);
        modules.Write("rules/movement.json", """{ "type": "attribute", "id": "movement", "name": "Movement", "min": 0, "max": 10, "default": 3 }""");
        modules.Write("rules/withdraw.json", """
            { "type": "action", "id": "withdraw", "name": "Withdraw", "cost": { "turn": 1 }, "target": "enemy",
              "always": [ { "op": "move", "distance": "self.movement", "toward": "away", "beyond": "4" }, { "op": "damage", "amount": "1", "to": "self" } ] }
            """);
        modules.Write("rules/mover.json", """
            { "type": "character", "id": "mover", "name": "Mover",
              "vitals": { "tracks": { "hit_points": "20" } },
              "stats": { "str": "15", "movement": "3" },
              "combat": { "acts_as": { "class": "warrior", "level": 1 }, "actions": [ { "action": "withdraw" } ] } }
            """);
        modules.Write("rules/answer.json", """
            { "type": "action", "id": "answer", "name": "Answer", "cost": { "reaction": 0 }, "target": "enemy", "always": [ { "op": "damage", "amount": "1" } ] }
            """);
        modules.Write("rules/answer_reaction.json", """
            { "type": "reaction", "id": "answer_reaction", "name": "Answer", "trigger": "leaves_reach", "cost": { "reaction": 1 }, "use": { "action": "answer" } }
            """);
        modules.Write("rules/ledge.json", """
            { "type": "encounter", "id": "ledge", "name": "Ledge", "members": [ { "character": "guard", "count": "1" } ],
              "triggers": [ { "at": [3, 0], "text": "The first stone clicks." }, { "at": [3, 1], "text": "The first stone clicks." }, { "at": [2, 0], "text": "The second stone clicks." }, { "at": [2, 1], "text": "The second stone clicks." } ] }
            """);
        RuleSet rules = Rules.LoadValid(root);
        CombatSetup setup = new([new Cell(4, 0), .. new Cell?[] { new Cell(5, 0), new Cell(5, 1) }.Take(watchers)], SurprisedSide: -1);
        IReadOnlyList<string> played = AssertParity(
            rules,
            "field_duel",
            ["mover"],
            Enumerable.Repeat("guard", watchers).ToList(),
            manual: Enumerable.Range(1, watchers).ToList(),
            setup,
            rules.Find(DefinitionTypes.Encounter, "ledge", out _));
        Assert.Contains(played, line => line.Contains("first stone", StringComparison.Ordinal));
        Assert.Contains(played, line => line.Contains("second stone", StringComparison.Ordinal));
    }

    /// <summary>A hazard's own damage is answered mid-move, and the move then takes its remaining steps.</summary>
    [Fact]
    public void AHazardAnsweredMidMoveLeavesTheMoveItsRest()
    {
        using TempModules modules = new();
        string root = Ruleset(
            modules,
            """ "always": [ { "op": "place_field", "kind": "fire", "name": "Fire", "rounds": "3", "cells": [ [-3, 0], [-3, 1], [-2, 0], [-2, 1] ], "on_enter": [ { "op": "damage", "amount": "2" }, { "op": "damage", "amount": "1" } ] } ] """);
        modules.Write("rules/movement.json", """{ "type": "attribute", "id": "movement", "name": "Movement", "min": 0, "max": 10, "default": 4 }""");
        modules.Write("rules/charge.json", """
            { "type": "action", "id": "charge", "name": "Charge", "cost": { "turn": 1 }, "target": "enemy",
              "always": [ { "op": "move", "distance": "self.movement" }, { "op": "damage", "amount": "1" } ] }
            """);
        modules.Write("rules/runner.json", """
            { "type": "character", "id": "runner", "name": "Runner",
              "vitals": { "tracks": { "hit_points": "20" } },
              "stats": { "str": "5", "movement": "4" },
              "combat": {
                "acts_as": { "class": "warrior", "level": 1 },
                "actions": [ { "action": "charge" } ],
                "reactions": [ "answer_reaction" ]
              } }
            """);
        modules.Write("rules/answer.json", """
            { "type": "action", "id": "answer", "name": "Answer", "cost": { "reaction": 0 }, "target": "self", "always": [ { "op": "reduce_damage", "amount": "1", "to": "self" } ] }
            """);
        modules.Write("rules/answer_reaction.json", """
            { "type": "reaction", "id": "answer_reaction", "name": "Answer", "trigger": "hit", "cost": { "reaction": 1 }, "use": { "action": "answer" } }
            """);
        IReadOnlyList<string> played = AssertParity(
            Rules.LoadValid(root),
            "field_duel",
            ["attacker"],
            ["runner"],
            manual: [1],
            new CombatSetup([new Cell(0, 0), new Cell(5, 0)], SurprisedSide: -1));
        Assert.Contains(played, line => line.Contains("Attacker 1: 29", StringComparison.Ordinal));
    }

    /// <summary>Standing in two hazards when a turn or round starts or ends: each acts once on each creature, and the turn goes on as it would have.</summary>
    [Theory]
    [InlineData("on_round_start")]
    [InlineData("on_turn_start")]
    [InlineData("on_turn_end")]
    public void AHazardAnsweredBetweenActionsActsOnce(string moment)
    {
        using TempModules modules = new();
        string root = Ruleset(modules, $$"""
            "always": [
              { "op": "place_field", "kind": "fire", "name": "Fire", "rounds": "2", "radius": "1", "affects": "enemies", "{{moment}}": [ { "op": "damage", "amount": "2" }, { "op": "damage", "amount": "1" } ] },
              { "op": "place_field", "kind": "acid", "name": "Acid", "rounds": "2", "radius": "1", "affects": "enemies", "replace": false, "{{moment}}": [ { "op": "damage", "amount": "1d3" } ] } ]
            """);
        modules.Write("rules/answer.json", """
            { "type": "action", "id": "answer", "name": "Answer", "cost": { "reaction": 0 }, "target": "self", "always": [ { "op": "reduce_damage", "amount": "1", "to": "self" } ] }
            """);
        modules.Write("rules/answer_reaction.json", """
            { "type": "reaction", "id": "answer_reaction", "name": "Answer", "trigger": "hit", "cost": { "reaction": 1 }, "use": { "action": "answer" } }
            """);
        AssertParity(
            Rules.LoadValid(root),
            "field_duel",
            ["attacker"],
            ["guard", "guard"],
            manual: [1, 2],
            new CombatSetup([new Cell(0, 0), new Cell(5, 0), new Cell(5, 1)], SurprisedSide: -1),
            rounds: 2);
    }

    /// <summary>A post-roll choice on a condition's own check leaves the turn's other conditions and its count of rounds as they were.</summary>
    [Theory]
    [InlineData("each_turn")]
    [InlineData("end_of_turn")]
    public void APostRollChoiceBetweenActionsLeavesTheTurnItsRest(string moment)
    {
        using TempModules modules = new();
        string root = Ruleset(modules, """ "always": [ { "op": "apply_condition", "condition": "venom", "rounds": "3" }, { "op": "apply_condition", "condition": "rash", "rounds": "3" } ] """);
        modules.Write("rules/venom.json", $$"""
            { "type": "condition", "id": "venom", "name": "Venom", "outside_combat": "end", "{{moment}}": [
              { "op": "check", "by": "self", "check": "lucky_aim", "outcomes": { "success": [ { "op": "heal", "amount": "1" } ], "failure": [ { "op": "damage", "amount": "2" } ] } },
              { "op": "damage", "amount": "1" } ] }
            """);
        modules.Write("rules/rash.json", $$"""{ "type": "condition", "id": "rash", "name": "Rash", "outside_combat": "end", "{{moment}}": [ { "op": "damage", "amount": "1" } ] }""");
        modules.Write("rules/answer.json", """
            { "type": "action", "id": "answer", "name": "Answer", "cost": { "reaction": 0 }, "target": "enemy", "always": [ { "op": "damage", "amount": "1" } ] }
            """);
        modules.Write("rules/answer_reaction.json", """
            { "type": "reaction", "id": "answer_reaction", "name": "Answer", "trigger": "leaves_reach", "cost": { "reaction": 1 }, "use": { "action": "answer" } }
            """);
        AssertParity(Rules.LoadValid(root), "duel", ["attacker"], ["bystander"], manual: [1], rounds: 2);
    }

    /// <summary>A path a player chose is still the one followed after a reaction to being targeted, even one that moves too.</summary>
    [Fact]
    public void AChosenPathOutlastsAReactionToBeingTargeted()
    {
        using TempModules modules = new();
        string root = Ruleset(modules, """ "always": [ { "op": "move", "distance": "4" }, { "op": "damage", "amount": "1" } ] """);
        modules.Write("rules/answer.json", """
            { "type": "action", "id": "answer", "name": "Answer", "cost": { "reaction": 0 }, "target": "enemy", "always": [ { "op": "move", "distance": "1", "toward": "away" } ] }
            """);
        modules.Write("rules/answer_reaction.json", """
            { "type": "reaction", "id": "answer_reaction", "name": "Answer", "trigger": "targeted", "cost": { "reaction": 1 }, "use": { "action": "answer" } }
            """);
        IReadOnlyList<string> played = AssertParity(
            Rules.LoadValid(root),
            "field_duel",
            ["attacker"],
            ["guard"],
            manual: [1],
            new CombatSetup([new Cell(0, 0), new Cell(4, 0)], SurprisedSide: -1),
            destination: new Cell(3, 1));
        Assert.Contains(played, line => line.Contains("(3, 1)", StringComparison.Ordinal) || line.Contains("3,1", StringComparison.Ordinal));
    }

    private static IReadOnlyList<string> AssertParity(
        RuleSet rules,
        string combatId,
        IReadOnlyList<string> first,
        IReadOnlyList<string> second,
        IReadOnlyList<int> manual,
        CombatSetup? setup = null,
        Definition? encounter = null,
        Cell? destination = null,
        int rounds = 1)
    {
        (IReadOnlyList<string> expected, _) = Play(rules, combatId, first, second, [], saveEachChoice: false, setup, encounter, destination, rounds);
        (IReadOnlyList<string> answered, int choices) = Play(rules, combatId, first, second, manual, saveEachChoice: false, setup, encounter, destination, rounds);
        Assert.Equal(expected, answered);
        Assert.True(choices > 0, $"The fight never offered a choice:\n{string.Join("\n", answered)}");
        (IReadOnlyList<string> restored, _) = Play(rules, combatId, first, second, manual, saveEachChoice: true, setup, encounter, destination, rounds);
        Assert.Equal(expected, restored);
        return answered;
    }

    /// <summary>
    /// Plays its rounds, answering each choice with its first option, and
    /// returns every fact with its dice, then each creature's hit points.
    /// With a destination, the first creature is always played, along its path there.
    /// </summary>
    private static (IReadOnlyList<string> Transcript, int Choices) Play(
        RuleSet rules,
        string combatId,
        IReadOnlyList<string> first,
        IReadOnlyList<string> second,
        IReadOnlyList<int> manual,
        bool saveEachChoice,
        CombatSetup? setup,
        Definition? encounter,
        Cell? destination,
        int rounds)
    {
        List<string> transcript = [];
        int choices = 0;
        Definition combat = rules.Find(DefinitionTypes.Combat, combatId, out _)!;
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ITalesRandom random = new EngineRandom(engine.Random);
            using ITalesRandomStream stream = random.CreateScoped(1, "manual-reaction-parity");
            DiceRoller dice = new(random, stream);
            Evaluator evaluator = new(rules, dice);
            // Who fights is kept outside a fight, so a restored one is given the same people.
            IReadOnlyList<CombatSide> Same(CombatRunner fight) =>
                [.. fight.Sides.Select(side => new CombatSide(side.Name, side.Members.Select(member => Combatant.FromCharacter(rules, member.Character.Copy())).ToList()))];
            IReadOnlyList<CombatSide> sides =
            [
                new CombatSide("First", first.Select((id, index) => Fighter(rules, evaluator, id, index)).ToList()),
                new CombatSide("Second", second.Select((id, index) => Fighter(rules, evaluator, id, index)).ToList()),
            ];

            CombatRunner runner = CombatRunner.Create(rules, combat, sides, dice, encounter, setup);
            List<string> ids = runner.Sides.SelectMany(side => side.Members).Select(member => member.Id).ToList();
            foreach (int index in destination is null ? manual : manual.Append(0))
            {
                Assert.True(runner.SetController(ids[index], CombatControlMode.Manual));
            }

            CombatObservation observed = runner.Start(rounds);
            while (observed.PendingDecision is CombatDecision decision)
            {
                if (saveEachChoice)
                {
                    // Twice, since a restored fight must save as much as the one that was played.
                    for (int save = 0; save < 2; save++)
                    {
                        CombatContinuationState saved = CombatContinuationState.FromJson(CombatContinuationState.ToJson(runner.Capture()));
                        runner = CombatRunner.Restore(rules, combat, Same(runner), dice, saved, encounter, setup);
                    }
                }

                CombatCommand command;
                if (decision.Kind != CombatDecisionKind.Action)
                {
                    choices++;
                    command = new CombatCommand.Decide(decision.Id, decision.Options![0].Id);
                }
                else if (decision.Actions.Count > 0)
                {
                    CombatActionChoice action = decision.Actions[0];
                    IReadOnlyList<Cell>? path = destination is Cell end ? action.Moves.First(move => move.Destination == end).Path : null;
                    command = new CombatCommand.UseAction(decision.ActorId, action.Id, [action.Targets[0].Id], path);
                }
                else
                {
                    command = new CombatCommand.EndTurn(decision.ActorId);
                }

                CombatCommandResult result = runner.Submit(command);
                Assert.True(result.Accepted, result.Reason);
                observed = result.Observation;
            }

            transcript.AddRange(observed.Facts.Select(fact => $"{fact.Describe()} {string.Join(" ", fact.Rolls)}"));
            transcript.AddRange(observed.Combatants.Select(member => $"{member.Name}: {member.Tracks["hit_points"]}"));
        });
        return (transcript, choices);
    }

    private static Combatant Fighter(RuleSet rules, Evaluator evaluator, string id, int index)
    {
        Definition monster = rules.Find(DefinitionTypes.Character, id, out _)!;
        return Combatant.FromDefinition(rules, monster, $"{monster.Name} {index + 1}", evaluator);
    }

    private static string Ruleset(TempModules modules, string strike, string attackerExtra = "")
    {
        string root = Rules.WriteSmallRuleset(modules);
        modules.Write("rules/luck.json", """{ "type": "track", "id": "luck", "name": "Luck", "max": "1", "start": "1", "min": "0" }""");
        foreach ((string id, string field, int reactions) in new[] { ("duel", "", 1), ("plenty", "", 5), ("field_duel", """ "field": { "width": 9, "height": 2, "metric": "chebyshev" },""", 1) })
        {
            modules.Write($"rules/{id}.json", $$"""
                { "type": "combat", "id": "{{id}}", "name": "{{id}}", "initiative": "self.str", "initiative_by": "creature",
                  "initiative_order": "highest-first", "initiative_each": "combat", "round_seconds": 6,{{field}}
                  "budget": [ { "id": "turn", "per_turn": 1 }, { "id": "reaction", "per_turn": {{reactions}} } ],
                  "track": "hit_points", "defeated": "self.hit_points <= 0", "dead": "never",
                  "hit_locations": { "default_defense": "2", "locations": [ { "id": "body", "name": "Body", "weight": "1" } ] } }
                """);
        }

        modules.Write("rules/aim.json", """{ "type": "check", "id": "aim", "name": "Aim", "roll": "12", "target": "10", "succeeds": "at-least" }""");
        modules.Write("rules/pierce.json", """{ "type": "check", "id": "pierce", "name": "Pierce", "roll": "5", "target": "hit.defense", "succeeds": "at-least" }""");
        modules.Write("rules/lucky_aim.json", """
            { "type": "check", "id": "lucky_aim", "name": "Lucky aim", "roll": "9", "target": "10", "succeeds": "at-least",
              "post_roll": [ { "name": "Luck +2", "track": "luck", "cost": "1", "bonus": "2", "score": "1" } ] }
            """);
        modules.Write("rules/strike.json", $$"""
            { "type": "action", "id": "strike", "name": "Strike", "cost": { "turn": 1 }, "target": "enemy", {{strike}} }
            """);
        modules.Write("rules/attacker.json", $$"""
            { "type": "character", "id": "attacker", "name": "Attacker",
              "vitals": { "tracks": { "hit_points": "30" } },
              "stats": { "str": "15" },
              "combat": { "acts_as": { "class": "warrior", "level": 1 }, "actions": [ { "action": "strike" } ]{{attackerExtra}} } }
            """);
        modules.Write("rules/bystander.json", """
            { "type": "character", "id": "bystander", "name": "Bystander",
              "vitals": { "tracks": { "hit_points": "20" } },
              "stats": { "str": "5" },
              "combat": { "acts_as": { "class": "warrior", "level": 1 } } }
            """);
        modules.Write("rules/guard.json", """
            { "type": "character", "id": "guard", "name": "Guard",
              "vitals": { "tracks": { "hit_points": "20" } },
              "stats": { "str": "5" },
              "combat": { "acts_as": { "class": "warrior", "level": 1 }, "reactions": [ "answer_reaction" ] } }
            """);
        return root;
    }
}
