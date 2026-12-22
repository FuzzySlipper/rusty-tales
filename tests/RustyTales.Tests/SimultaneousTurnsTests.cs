using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Simultaneous turns on a separate screen (#12110): the clock holds while orders are given, the orders of one
/// moment all land before anyone falls to them, and what the clock had due at that moment comes after them. Ann and
/// Bo meet two ogres in ten-second rounds. A blow and a strike kill; a strike lands at 3 s, a blow at 5 s, a
/// hammer at 8 s.
/// </summary>
public sealed class SimultaneousTurnsTests
{
    private const long Round = 10_000;

    /// <summary>Case 10 of the character-model walkthroughs, in rules of hit points and in rules where a condition takes people out.</summary>
    [Theory]
    [InlineData("classic", false)]
    [InlineData("classic", true)]
    [InlineData("fate-condensed", false)]
    [InlineData("fate-condensed", true)]
    public void TwoEquallyFastKillingBlowsBothLandInOneRound(string ruleset, bool save)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = StartIn(scratch, ruleset);
        StartFight(runner);
        string ann = At(runner, 1, 1), foe = At(runner, 2, 1);
        Order(runner, ann, "blow", foe);
        Assert.Empty(runner.Advance(60_000, DeterministicRandom.Shared));
        Assert.Equal(0, runner.State.Time.GameMs);
        if (save)
        {
            runner = Reload(set, runner);
        }

        IReadOnlyList<CombatFact> facts = Order(runner, foe, "blow", ann).Observation.Facts;
        Assert.Equal(2, facts.OfType<ActionFact>().Count());
        Assert.Equal(2, facts.OfType<DefeatedFact>().Count());
        Assert.Null(Assert.Single(facts.OfType<EndFact>()).Winner);
        Assert.Equal(Round, runner.State.Time.GameMs);
        Assert.True(runner.State.Ended);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFasterBlowStopsASlowerOne(bool save)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        StartFight(runner);
        string ann = At(runner, 1, 1), ogre = At(runner, 2, 1);
        Order(runner, ann, "strike", ogre);
        if (save)
        {
            runner = Reload(set, runner);
        }

        End(runner, At(runner, 1, 2));
        End(runner, At(runner, 2, 2));
        CombatObservation seen = Order(runner, ogre, "blow", ann).Observation;
        OrderLostFact lost = Assert.Single(Facts<OrderLostFact>(seen));
        Assert.Equal(("Blow", "down"), (lost.Order, lost.Reason));
        Assert.Equal(2, seen.Round);
        Assert.Equal(10, Health(seen, ann));
        Assert.Equal(Round, runner.State.Time.GameMs);
    }

    /// <summary>Everyone's orders, given in any order, straight through or saved after each: the fight goes the same way to the last roll.</summary>
    [Fact]
    public void NeitherTheOrderOfOrdersNorASaveChangesTheResult()
    {
        string expected = Run([0, 1, 2, 3], save: false);
        Assert.Equal(expected, Run([3, 1, 0, 2], save: false));
        Assert.Equal(expected, Run([2, 3, 1, 0], save: true));

        static string Run(int[] order, bool save)
        {
            using TempModules scratch = new();
            (ModuleSet set, CampaignRunner runner) = Start(scratch);
            StartFight(runner);
            string[] fighters = [At(runner, 1, 1), At(runner, 1, 2), At(runner, 2, 1), At(runner, 2, 2)];
            string[] targets = [fighters[2], fighters[2], fighters[0], fighters[0]];
            for (int round = 0; round < 2; round++)
            {
                foreach (int next in order)
                {
                    Order(runner, fighters[next], "flail", targets[next]);
                    if (save)
                    {
                        runner = Reload(set, runner);
                    }
                }
            }

            Assert.Equal(2 * Round, runner.State.Time.GameMs);
            return SaveFile.ToJson(runner.State, set);
        }
    }

    /// <summary>
    /// Poison that kills Ann the moment her blow lands comes after the blow, and only once; a moment earlier it stops
    /// her, and the ogre has nobody left to hit.
    /// </summary>
    [Theory]
    [InlineData(5_000, 2, false)]
    [InlineData(5_000, 2, true)]
    [InlineData(4_999, 0, false)]
    [InlineData(4_999, 0, true)]
    public void WhatIsDueAtTheMomentOrdersLandComesAfterThem(int poisonAt, int blows, bool save)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        runner.Execute($"arm poison {poisonAt}", DeterministicRandom.Shared);
        StartFight(runner);
        string ann = At(runner, 1, 1), ogre = At(runner, 2, 1);
        End(runner, At(runner, 1, 2));
        End(runner, At(runner, 2, 2));
        Order(runner, ann, "blow", ogre);
        if (save)
        {
            runner = Reload(set, runner);
        }

        CombatObservation seen = Order(runner, ogre, "blow", ann).Observation;
        Assert.Equal(blows, seen.Facts.OfType<ActionFact>().Count());
        Assert.Equal(blows == 0 ? 2 : 0, Facts<OrderLostFact>(seen).Count);
        Assert.Equal(1, runner.State.Variables["poisoned"].Number);
        Assert.Equal(Round, runner.State.Time.GameMs);
    }

    /// <summary>The clock fails right after both blows have landed: a retry goes on from there, and neither lands again.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFailureAtTheMomentOrdersLandedLeavesThemLanded(bool save)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        runner.Execute("arm broken 5000", DeterministicRandom.Shared);
        StartFight(runner);
        string bo = At(runner, 1, 2), ogre = At(runner, 2, 1);
        End(runner, At(runner, 1, 1));
        End(runner, At(runner, 2, 2));
        Order(runner, bo, "blow", ogre);
        Assert.Throws<RuleFailure>(() => Order(runner, ogre, "blow", bo));
        Assert.Equal(5_000, runner.State.Time.GameMs);
        if (save)
        {
            runner = Reload(set, runner);
        }

        runner.State.Variables["divisor"] = Kernel.Expressions.Value.Of(1);
        CampaignCombatCommandResult resumed = runner.Fights.ResumeCombat(DeterministicRandom.Shared);
        Assert.True(resumed.Accepted, resumed.Reason);
        Assert.Equal(2, resumed.Observation.Facts.Count(fact => fact.Kind == "action"));
        Assert.Equal(2, resumed.Observation.Facts.Count(fact => fact.Kind == "defeated"));
        Assert.Equal(Round, runner.State.Time.GameMs);
    }

    [Fact]
    public void AnOrderThatHasBecomeImpossibleIsLostOrGivesWayToItsFallback()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        StartFight(runner);
        (string ann, string bo, string first, string second) = (At(runner, 1, 1), At(runner, 1, 2), At(runner, 2, 1), At(runner, 2, 2));
        Order(runner, ann, "strike", first);
        CampaignCombatCommandResult wrong = Submit(runner, new CombatCommand.UseAction(bo, "st-rules:blow", [first], Otherwise: new CombatCommand.UseAction(bo, "st-rules:dance", [])));
        Assert.False(wrong.Accepted);
        Assert.Contains("fallback", wrong.Reason, StringComparison.Ordinal);
        Assert.True(Submit(runner, new CombatCommand.UseAction(bo, "st-rules:blow", [first], Otherwise: new CombatCommand.UseAction(bo, "st-rules:blow", [second]))).Accepted);

        // The stun lands before the second ogre's own blow would, but the blow it stops is another round's.
        CombatObservation seen = Order(runner, first, "hammer", ann).Observation;
        seen = Order(runner, second, "hammer", ann).Observation;
        List<OrderLostFact> lost = Facts<OrderLostFact>(seen);
        Assert.Equal(["Hammer: down", "Blow: Ogre 1 is down, so Blow", "Hammer: down"], lost.Select(fact => $"{fact.Order}: {fact.Reason}{(fact.Instead is null ? "" : $", so {fact.Instead}")}"));
        Assert.Equal(10, Health(seen, ann));
        Assert.Equal(Round, runner.State.Time.GameMs);
    }

    [Fact]
    public void AConditionThatStopsSomeoneLosesTheirLaterOrder()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        StartFight(runner);
        (string ann, string bo, string first, string second) = (At(runner, 1, 1), At(runner, 1, 2), At(runner, 2, 1), At(runner, 2, 2));
        Order(runner, ann, "stun", first);
        Order(runner, first, "blow", ann);
        Order(runner, second, "stun", bo);
        CombatObservation seen = Order(runner, bo, "stun", second).Observation;

        // Bo and the second ogre stun each other at one moment, and both stuns land.
        Assert.Equal(3, seen.Facts.OfType<ActionFact>().Count());
        Assert.Equal("stunned", Assert.Single(Facts<OrderLostFact>(seen)).Reason);
        Assert.Equal(10, Health(seen, ann));
    }

    /// <summary>
    /// Ann has two orders for the moment the first ogre's order at her lands. Killed or stunned by it, she still carries
    /// out both, since both were due by then. One that lands later is lost.
    /// </summary>
    [Theory]
    [InlineData("blow", "blow", "blow", 2, false)]
    [InlineData("blow", "blow", "blow", 2, true)]
    [InlineData("stun", "stun", "stun", 2, false)]
    [InlineData("blow", "blow", "hammer", 1, false)]
    [InlineData("stun", "stun", "blow", 1, false)]
    public void EverythingDueAtOneMomentLandsWhateverHappensToItsFighter(string foes, string first, string then, int landed, bool save)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, reactions: save ? """, "reactions": ["parry"]""" : "", actions: 2);
        StartFight(runner);
        (string ann, string bo, string ogre, string other) = (At(runner, 1, 1), At(runner, 1, 2), At(runner, 2, 1), At(runner, 2, 2));
        Order(runner, ann, first, ogre);
        Order(runner, ann, then, other);
        End(runner, bo);
        End(runner, other);
        Order(runner, ogre, foes, ann);
        CombatObservation seen = Submit(runner, new CombatCommand.EndTurn(ogre)).Observation;
        if (save)
        {
            // Ann may parry, so the fight waits with her second order still to come.
            Assert.Equal((CombatPhase.AwaitingInterrupt, ann), (seen.Phase, seen.PendingDecision!.ActorId));
            runner = Reload(set, runner);
            CombatObservation asked = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
            seen = Submit(runner, new CombatCommand.Decide(asked.PendingDecision!.Id, asked.PendingDecision.Options![0].Id)).Observation;
        }

        List<string> hurt = seen.Combatants.Where(member => member.Id != ann && (Health(seen, member.Id) == 0 || member.Conditions is { Count: > 0 })).Select(member => member.Id).ToList();
        Assert.Equal(landed == 2 ? [ogre, other] : [ogre], hurt);
        Assert.Equal(2 - landed, Facts<OrderLostFact>(seen).Count);
        Assert.Equal(Round, runner.State.Time.GameMs);
    }

    [Fact]
    public void OrdersCanBeTakenBackUntilEveryoneIsReady()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        StartFight(runner);
        (string ann, string bo, string first, string second) = (At(runner, 1, 1), At(runner, 1, 2), At(runner, 2, 1), At(runner, 2, 2));
        Assert.False(Submit(runner, new CombatCommand.TakeBack(ann)).Accepted);
        Order(runner, ann, "blow", first);
        CampaignCombatCommandResult twice = Submit(runner, new CombatCommand.UseAction(ann, "st-rules:blow", [second]));
        Assert.False(twice.Accepted);
        Assert.Equal(bo, twice.Observation.PendingDecision!.ActorId);

        CampaignCombatCommandResult back = Submit(runner, new CombatCommand.TakeBack(ann));
        Assert.True(back.Accepted, back.Reason);
        Assert.Equal(ann, back.Observation.PendingDecision!.ActorId);
        Assert.Empty(back.Observation.Plan!.Orders);
        CombatObservation given = Order(runner, ann, "blow", second).Observation;
        Assert.Equal([second], Assert.Single(given.Plan!.Orders).TargetIds);
        Assert.Equal([bo, first, second], given.Plan.WaitingIds);

        CampaignCombatCommandResult ready = Submit(runner, new CombatCommand.Ready());
        Assert.True(ready.Accepted, ready.Reason);
        Assert.Equal((2, 10m, 0m), (ready.Observation.Round, Health(ready.Observation, first), Health(ready.Observation, second)));
        Assert.Equal(Round, runner.State.Time.GameMs);
    }

    /// <summary>
    /// Bo may parry the blow at him. The round waits for his answer with the clock at that moment, and both blows still
    /// land: Ann's, which came first in the list, has already felled the ogre whose blow he parries.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReactionHappensInsideTheOrderItInterrupts(bool save)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, reactions: """, "reactions": ["parry"]""");
        StartFight(runner);
        (string ann, string bo, string first, string second) = (At(runner, 1, 1), At(runner, 1, 2), At(runner, 2, 1), At(runner, 2, 2));
        Order(runner, ann, "blow", first);
        End(runner, bo);
        End(runner, second);
        CombatObservation asked = Order(runner, first, "blow", bo).Observation;
        Assert.Equal((CombatPhase.AwaitingInterrupt, bo), (asked.Phase, asked.PendingDecision!.ActorId));
        Assert.Equal(5_000, runner.State.Time.GameMs);
        Assert.Empty(asked.Facts.OfType<DefeatedFact>());
        if (save)
        {
            runner = Reload(set, runner);
            asked = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        }

        CombatObservation seen = Submit(runner, new CombatCommand.Decide(asked.PendingDecision!.Id, asked.PendingDecision.Options![0].Id)).Observation;
        Assert.Equal((0m, 0m), (Health(seen, first), Health(seen, bo)));
        Assert.Equal(1, runner.State.Party[1].Tracks["parries"].Current);
        Assert.Equal(2, seen.Facts.Count(fact => fact.Kind == "defeated"));
        Assert.Equal(Round, runner.State.Time.GameMs);
    }

    /// <summary>Everyone automatic: the round's orders are chosen from the same state, so both sides' last fighters can fall together.</summary>
    [Fact]
    public void FightersWhoChooseForThemselvesPlanTheSameWay()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch, manual: false);
        List<PlayFact> facts = runner.RunEvent(Event(runner.Rules, "fight"), DeterministicRandom.Shared);
        FightFact fight = Assert.Single(facts.OfType<FightFact>());
        Assert.Equal((null, FightOutcome.Lost), (fight.Ending.Winner, fight.Outcome));
        Assert.Equal(4, fight.Facts.OfType<DefeatedFact>().Count());
        Assert.Equal(0, runner.State.Time.GameMs % Round);
    }

    [Theory]
    [InlineData("\"initiative_mode\": \"elective\"", "elective")]
    [InlineData("\"schedule\": { \"mode\": \"action_slots\" }", "action_slots")]
    public void SimultaneousTurnsGoWithNoOtherOrderOfTurns(string field, string named)
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, combat: field + ",");
        ModuleDiagnostic problem = Assert.Single(set.Diagnostics, diagnostic => diagnostic.Rule == "combat.turns");
        Assert.Contains(named, problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheCommandsOfOrdersAreParsed()
    {
        (CombatScriptCommand? command, string? error) = CombatScript.Parse("combat action ann blow ogre.1 --power 2 --else blow --target ogre.2");
        Assert.Null(error);
        CombatCommand.UseAction use = Assert.IsType<CombatUseActionCommand>(command).ToAction();
        Assert.Equal(("ann", "blow", 2), (use.ActorId, use.ActionId, use.Power));
        Assert.Equal(["ogre.1"], use.TargetIds);
        Assert.Equal(("ann", "blow"), (use.Otherwise!.ActorId, use.Otherwise.ActionId));
        Assert.Equal(["ogre.2"], use.Otherwise.TargetIds);
        Assert.IsType<CombatReadyCommand>(CombatScript.Parse("combat ready").Command);
        Assert.Equal("ann", Assert.IsType<CombatTakeBackCommand>(CombatScript.Parse("combat take-back ann").Command).ActorId);
        Assert.Contains("--else", CombatScript.Parse("combat action ann blow ogre.1 --else").Error, StringComparison.Ordinal);
    }

    private static string At(CampaignRunner runner, int side, int place) => TestFighters.At(runner, side, place);

    private static decimal Health(CombatObservation seen, string id) => seen.Combatants.Single(member => member.Id == id).Tracks["hp"]!.Value;

    /// <summary>A fight read back from a save keeps only the words of what happened before it, so these are those since.</summary>
    private static List<T> Facts<T>(CombatObservation seen) => seen.Facts.OfType<T>().ToList();

    private static CampaignCombatCommandResult Submit(CampaignRunner runner, CombatCommand command) =>
        runner.Fights.SubmitCombat(command, DeterministicRandom.Shared);

    private static CampaignCombatCommandResult Order(CampaignRunner runner, string actor, string action, string target)
    {
        string module = runner.Rules.OfType(DefinitionTypes.Action).Single(definition => definition.Id == action).Module;
        CampaignCombatCommandResult result = Submit(runner, new CombatCommand.UseAction(actor, $"{module}:{action}", [target]));
        Assert.True(result.Accepted, result.Reason);
        return result;
    }

    private static void End(CampaignRunner runner, string actor)
    {
        CampaignCombatCommandResult result = Submit(runner, new CombatCommand.EndTurn(actor));
        Assert.True(result.Accepted, result.Reason);
    }

    /// <summary>Starts the fight with the foes given orders by a second player.</summary>
    private static void StartFight(CampaignRunner runner)
    {
        runner.RunEvent(Event(runner.Rules, "fight"), DeterministicRandom.Shared);
        foreach (PendingCombatantSource foe in runner.State.PendingCombat!.Participants.Where(fighter => fighter.Side == 1).ToList())
        {
            Assert.True(runner.Fights.SetCombatController(foe.Id, CombatControlMode.Manual, DeterministicRandom.Shared).Accepted);
        }
    }

    private static Definition Event(RuleSet rules, string id) => rules.OfType(DefinitionTypes.Event).Single(definition => definition.Id == id);

    private static CampaignRunner Reload(ModuleSet set, CampaignRunner runner)
    {
        List<ModuleDiagnostic> problems = [];
        CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "game.json", set, problems);
        Assert.True(state is not null && problems.Count == 0, string.Join(Environment.NewLine, problems));
        return new CampaignRunner(set.Rules!, state!) { DefaultCombatControl = runner.DefaultCombatControl };
    }

    private const string Script = """
        command("arm", (words) => { after(Number(words[2]), words[1]); });
        timer("poison", () => op({ op: "run_event", event: "st-camp:poison" }));
        timer("broken", () => op({ op: "run_event", event: "st-camp:broken" }));
        """;

    private static (ModuleSet Set, CampaignRunner Runner) Start(TempModules scratch, bool manual = true, string reactions = "", int actions = 1) =>
        Begin(Load(scratch, reactions: reactions, actions: actions), manual);

    private static ModuleSet Load(TempModules scratch, string combat = "", string reactions = "", int actions = 1)
    {
        scratch.Module("st-art", "assets");
        scratch.Module("st-rules", "ruleset");
        string campaignPath = scratch.Module("st-camp", "campaign", requires: TempModules.Require("st-rules", "^0.1.0") + ", " + TempModules.Require("st-art", "^0.1.0"));
        scratch.Manifest("st-camp", """
            { "format": 1, "id": "st-camp", "kind": "campaign", "version": "0.1.0", "title": "At once",
              "requires": [{ "id": "st-rules", "version": "^0.1.0" }, { "id": "st-art", "version": "^0.1.0" }],
              "provenance": "Test.", "scripts": { "files": ["scripts/timers.ts"] } }
            """);
        scratch.Write("st-camp/scripts/out/timers.js", Script);
        scratch.Write("st-rules/rules.json", $$"""
            [
              { "type": "track", "id": "hp", "name": "Health", "min": "0", "max": "10" },
              { "type": "track", "id": "parries", "name": "Parries", "min": "0", "max": "9", "start": "0" },
              { "type": "condition", "id": "stunned", "name": "Stunned", "modifiers": [], "prevents_actions": true },
              { "type": "action", "id": "blow", "name": "Blow", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "track": "hp", "amount": "50" }] },
              { "type": "action", "id": "strike", "name": "Strike", "cost": { "action": 1 }, "target": "enemy", "lands_at": "30", "always": [{ "op": "damage", "track": "hp", "amount": "50" }] },
              { "type": "action", "id": "hammer", "name": "Hammer", "cost": { "action": 1 }, "target": "enemy", "lands_at": "80", "always": [{ "op": "damage", "track": "hp", "amount": "50" }] },
              { "type": "action", "id": "flail", "name": "Flail", "cost": { "action": 1 }, "target": "enemy", "lands_at": "1d100", "always": [{ "op": "damage", "track": "hp", "amount": "1d2" }] },
              { "type": "action", "id": "stun", "name": "Stun", "cost": { "action": 1 }, "target": "enemy", "lands_at": "30", "always": [{ "op": "apply_condition", "condition": "stunned" }] },
              { "type": "action", "id": "raise", "name": "Raise", "cost": { "reaction": 1 }, "target": "self", "always": [{ "op": "heal", "track": "parries", "amount": "1" }] },
              { "type": "reaction", "id": "parry", "name": "Parry", "trigger": "targeted", "cost": { "reaction": 1 }, "use": { "action": "raise" } },
              { "type": "character", "id": "ogre", "name": "Ogre", "vitals": { "tracks": { "hp": "10", "parries": "0" } }, "combat": { "actions": [{ "action": "blow" }] } },
              {
                "type": "combat", "id": "fight", "name": "Fight", "round_seconds": 10, "track": "hp", "defeated": "self.hp <= 0", "dead": "never", {{combat}}
                "turns": "simultaneous", "budget": [{ "id": "action", "per_turn": {{actions}} }, { "id": "reaction", "per_turn": 1 }],
                "actions": [{ "action": "strike" }, { "action": "hammer" }, { "action": "flail" }, { "action": "stun" }]
              }
            ]
            """);
        string Hero(string id) => $$"""
            {
              "type": "character", "id": "{{id}}", "name": "{{id}}",
              "vitals": { "tracks": { "hp": { "current": 10, "max": 10 }, "parries": { "current": 0, "max": 9 } } },
              "combat": { "actions": [{ "action": "st-rules:blow" }]{{reactions.Replace("parry", "st-rules:parry", StringComparison.Ordinal)}} }
            }
            """;
        scratch.Write("st-camp/camp.json", $$"""
            [
              {{Hero("ann")}}, {{Hero("bo")}},
              {
                "type": "campaign", "id": "camp", "name": "At once", "clock": { "mode": "stepped", "step_ms": 500 },
                "start": { "area": "room", "entry": "start" }, "party": { "min": 1, "max": 3 }, "starting_party": ["ann", "bo"]
              },
              { "type": "variable", "id": "divisor", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "poisoned", "value_type": "number", "initial": "0" },
              { "type": "encounter", "id": "ogres", "name": "Ogres", "members": [{ "character": "st-rules:ogre", "count": 2 }] },
              { "type": "event", "id": "fight", "kind": "combat", "encounter": "ogres", "combat": "st-rules:fight" },
              {
                "type": "event", "id": "poison", "kind": "effect", "member": 1,
                "operations": [{ "op": "damage", "track": "st-rules:hp", "amount": "50" }, { "op": "set_variable", "variable": "poisoned", "value": "campaign.var.poisoned + 1" }]
              },
              { "type": "event", "id": "broken", "kind": "effect", "member": 1, "operations": [{ "op": "damage", "track": "st-rules:hp", "amount": "1 / campaign.var.divisor" }] },
              {
                "type": "area", "id": "room", "name": "Room", "clock": { "mode": "stepped" },
                "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } }
              }
            ]
            """);
        return ModuleLoader.Load(campaignPath, [scratch.Root]);
    }

    /// <summary>One of a first-party ruleset's own people against another, both with a blow that takes someone out by its rules.</summary>
    private static (ModuleSet Set, CampaignRunner Runner) StartIn(TempModules scratch, string ruleset)
    {
        (string combat, string body, string kill) = ruleset == "classic"
            ? ("standard", "ogre", """{ "op": "damage", "track": "hit_points", "amount": "500" }""")
            : ("conflict", "thug", """{ "op": "apply_condition", "condition": "taken_out" }""");
        ServicesTests.CopyWithCoin(scratch, ruleset);
        scratch.Write($"{ruleset}/duel.json", $$"""
            [
              { "type": "action", "id": "blow", "name": "Blow", "cost": { "action": 1 }, "target": "enemy", "always": [{{kill}}] },
              { "type": "combat", "id": "duel", "extends": "{{combat}}", "name": "Duel", "turns": "simultaneous", "initiative_mode": "rolled", "round_seconds": 10, "surprise": "0", "actions": [{ "action": "blow" }] }
            ]
            """);
        scratch.Module("st-art", "assets");
        string campaignPath = scratch.Module("st-camp", "campaign", requires: TempModules.Require(ruleset, "^0.1.0") + ", " + TempModules.Require("st-art", "^0.1.0"));
        scratch.Write("st-camp/camp.json", $$"""
            [
              { "type": "character", "id": "ann", "extends": "{{ruleset}}:{{body}}", "name": "Ann" },
              {
                "type": "campaign", "id": "camp", "name": "Duel", "clock": { "mode": "stepped", "step_ms": 500 },
                "start": { "area": "room", "entry": "start" }, "party": { "min": 1, "max": 3 }, "starting_party": ["ann"]
              },
              { "type": "encounter", "id": "foes", "name": "Foes", "members": [{ "character": "{{ruleset}}:{{body}}", "count": 1 }] },
              { "type": "event", "id": "fight", "kind": "combat", "encounter": "foes", "combat": "{{ruleset}}:duel" },
              {
                "type": "area", "id": "room", "name": "Room", "clock": { "mode": "stepped" },
                "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } }
              }
            ]
            """);
        return Begin(ModuleLoader.Load(campaignPath, [scratch.Root]), manual: true);
    }

    private static (ModuleSet Set, CampaignRunner Runner) Begin(ModuleSet set, bool manual)
    {
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics));
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 3))
        {
            DefaultCombatControl = manual ? CombatControlMode.Manual : CombatControlMode.Automatic,
        };
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }
}
