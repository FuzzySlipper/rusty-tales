using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Grids;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Regression tests for:
/// - #13424: human-readable condition display names in combat status projections (while retaining raw IDs);
/// - #13437: generic combat action target_budget / target_cost / target_order targeting;
/// - #13438: deferred drop and post-combat recovery of consumed thrown weapons + dynamic floor:here destinations;
/// - #13439: campaign.inventory.max_weight enforcement on shop Buy and capacity/weight fields on shop.transaction.
/// </summary>
public sealed class CombatBudgetDropsConditionNamesAndShopWeightTests
{
    private static readonly string[] ModuleSearchPaths =
    [
        Path.Combine(Rules.RepositoryRoot, "modules"),
        Rules.FixturesRoot,
    ];

    private static readonly string ClassicAndTestArt =
        TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0");

    [Fact]
    public void CombatStatusProjection_ShowsConditionDisplayNamesAndPreservesConditionIds()
    {
        using TempModules scratch = new();
        string dir = scratch.Module("cond-proj", "campaign", requires: ClassicAndTestArt);
        scratch.Write("cond-proj/all.json", """
            [
              { "type": "condition", "id": "w7_paralyzed", "name": "Paralyzed", "description": "Cannot move." },
              {
                "type": "character", "id": "hero", "name": "PENTAS", "race": "classic:human",
                "stats": { "str": 14, "dex": 12, "con": 12, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 8, "max": 8 } }, "conditions": ["cond-proj:w7_paralyzed"] },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 8 }] },
                "combat": { "control": "manual" }
              },
              {
                "type": "character", "id": "slime", "name": "Slime", "race": "classic:human",
                "stats": { "str": 8, "dex": 8, "con": 8, "int": 1, "wis": 1, "cha": 1 },
                "vitals": { "tracks": { "hit_points": { "current": 6, "max": 6 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 6 }] }
              },
              { "type": "encounter", "id": "fight_slime", "name": "Slime Fight", "members": [{ "character": "slime", "count": "1" }] },
              { "type": "event", "id": "ambush", "kind": "combat", "encounter": "fight_slime", "combat": "classic:standard" },
              {
                "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "cells": [{ "at": [1, 0], "event": "ambush" }]
              },
              {
                "type": "campaign", "id": "run", "name": "Cond Run",
                "party": { "min": 1, "max": 4 }, "starting_party": ["hero"],
                "start": { "area": "hall", "entry": "start" }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(dir, ModuleSearchPaths);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        List<string> containers = new[]
            {
                Path.Combine(Rules.RepositoryRoot, "modules", "classic"),
                Path.Combine(Rules.FixturesRoot, "test-art"),
                dir,
            }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("cond-proj", "42").Succeeded);
            Assert.True(debug.Act("""{"action":"play","command":"forward"}""").Succeeded);

            CombatObservation obs = session.Combat!;
            Assert.NotNull(obs);
            CombatantObservation heroObs = obs.Combatants.Single(c => c.Name == "PENTAS");
            Assert.Equal(["Paralyzed"], heroObs.ConditionNames);
            Assert.Equal(["cond-proj:w7_paralyzed"], heroObs.Conditions);

            JsonObject projection = SessionProjection.Build(session);
            JsonObject heroFightNode = projection["fight"]!["members"]!.AsArray()
                .Select(n => n!.AsObject())
                .Single(m => m["name"]!.GetValue<string>() == "PENTAS");

            string[] displayedConditions = heroFightNode["conditions"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
            string[] structuredIds = heroFightNode["conditionIds"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
            Assert.Equal(["Paralyzed"], displayedConditions);
            Assert.Equal(["cond-proj:w7_paralyzed"], structuredIds);
        });
    }

    [Fact]
    public void TargetBudget_OrdersAndSkipsOverBudgetCandidatesAndValidatesSchema()
    {
        using TempModules scratch = new();
        string dir = scratch.Module("budget-test", "campaign", requires: ClassicAndTestArt);
        scratch.Write("budget-test/all.json", """
            [
              { "type": "condition", "id": "asleep", "name": "Asleep", "description": "Incapacitated." },
              {
                "type": "combat", "id": "arena", "extends": "classic:standard", "name": "Arena",
                "initiative": "self.dex",
                "field": { "width": 10, "height": 6, "terrain": { "#": { "name": "Wall", "passable": false, "blocks_sight": true } } }
              },
              {
                "type": "action", "id": "sleep_cheapest", "name": "Sleep Cheapest",
                "cost": { "action": 1 },
                "target": "all_enemies",
                "area": { "shape": "square", "size": 2, "origin": "cell", "hits": "enemies" },
                "target_budget": "5",
                "target_cost": "max(1, target.level)",
                "target_order": "cheapest",
                "always": [{ "op": "apply_condition", "condition": "asleep", "rounds": "3" }]
              },
              {
                "type": "action", "id": "sleep_skip", "name": "Sleep Skip",
                "cost": { "action": 1 },
                "target": "all_enemies",
                "target_budget": "5",
                "target_cost": "max(1, target.level)",
                "target_order": "default",
                "always": [{ "op": "apply_condition", "condition": "asleep", "rounds": "3" }]
              },
              {
                "type": "action", "id": "sleep_rolled", "name": "Sleep Rolled",
                "cost": { "action": 1 },
                "target": "enemy",
                "target_budget": "4d4",
                "target_cost": "max(1, target.level)",
                "target_order": "cheapest",
                "always": [{ "op": "apply_condition", "condition": "asleep", "rounds": "3" }]
              },
              {
                "type": "action", "id": "plain_cap", "name": "Plain Cap",
                "cost": { "action": 1 },
                "target": "all_enemies",
                "max_targets": "2",
                "always": [{ "op": "apply_condition", "condition": "asleep", "rounds": "3" }]
              },
              {
                "type": "character", "id": "mage", "name": "Mage", "race": "classic:human",
                "stats": { "str": 8, "dex": 18, "con": 10, "int": 16, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] },
                "combat": {
                  "actions": [
                    { "action": "sleep_cheapest", "name": "Sleep Cheapest" },
                    { "action": "sleep_skip", "name": "Sleep Skip" },
                    { "action": "sleep_rolled", "name": "Sleep Rolled" },
                    { "action": "plain_cap", "name": "Plain Cap" }
                  ]
                }
              },
              {
                "type": "character", "id": "foe_l1", "name": "Goblin L1", "race": "classic:human",
                "stats": { "str": 10, "dex": 6, "con": 10, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 10 }] }
              },
              {
                "type": "character", "id": "foe_l2", "name": "Orc L2", "race": "classic:human",
                "stats": { "str": 10, "dex": 6, "con": 10, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 5 }, { "class": "classic:fighter", "gain": 5 }] }
              },
              {
                "type": "character", "id": "foe_l3", "name": "Hobgoblin L3", "race": "classic:human",
                "stats": { "str": 10, "dex": 6, "con": 10, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 4 }, { "class": "classic:fighter", "gain": 3 }, { "class": "classic:fighter", "gain": 3 }] }
              },
              {
                "type": "character", "id": "foe_l4", "name": "Ogre L4", "race": "classic:human",
                "stats": { "str": 10, "dex": 6, "con": 10, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 3 }, { "class": "classic:fighter", "gain": 3 }, { "class": "classic:fighter", "gain": 2 }, { "class": "classic:fighter", "gain": 2 }] }
              },
              {
                "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign", "id": "run", "name": "Budget Run",
                "party": { "min": 1, "max": 4 }, "starting_party": ["mage"],
                "start": { "area": "hall", "entry": "start" }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(dir, ModuleSearchPaths);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = set.Rules!;
        Definition arena = rules.Find(DefinitionTypes.Combat, "budget-test:arena", out _)!;

        Evaluator eval = new(rules, null);
        Combatant MakeCombatant(string defId, string name, int side, CombatControlMode mode)
        {
            Definition def = rules.Find(DefinitionTypes.Character, defId, out _)!;
            Combatant c = Combatant.FromDefinition(rules, def, name, eval);
            c.Side = side;
            c.Controller = mode;
            return c;
        }

        DiceRoller MakeDice(ulong seed) => new(DeterministicRandom.Shared, DeterministicRandom.Shared.CreateScoped(seed, "budget-test"));

        // 1. Area + target_budget (5) + target_order: cheapest over [L4, L2, L1, L3]:
        //    picks L1 (rem 4) and L2 (rem 2), skips L3 (3 > 2) and L4 (4 > 2).
        {
            Combatant mage = MakeCombatant("budget-test:mage", "Mage", 0, CombatControlMode.Manual);
            Combatant ogre = MakeCombatant("budget-test:foe_l4", "Ogre", 1, CombatControlMode.Automatic);
            Combatant orc = MakeCombatant("budget-test:foe_l2", "Orc", 1, CombatControlMode.Automatic);
            Combatant goblin = MakeCombatant("budget-test:foe_l1", "Goblin", 1, CombatControlMode.Automatic);
            Combatant hob = MakeCombatant("budget-test:foe_l3", "Hobgoblin", 1, CombatControlMode.Automatic);

            CombatSetup setup = new([new Cell(0, 2), new Cell(2, 1), new Cell(2, 2), new Cell(2, 3), new Cell(3, 2)]);
            CombatRunner combat = CombatRunner.Create(rules, arena, [new CombatSide("Party", [mage]), new CombatSide("Foes", [ogre, orc, goblin, hob])], MakeDice(11), setup: setup);
            CombatObservation obs = combat.Start();
            CombatActionChoice sleepChoice = obs.PendingDecision!.Actions.Single(a => a.Name == "Sleep Cheapest");
            CombatCommandResult res = combat.Submit(new CombatCommand.UseAction(mage.Id, sleepChoice.Id, [], TargetCell: new Cell(2, 2)));
            Assert.True(res.Accepted, res.Reason);

            Assert.Contains(goblin.Creature.Conditions, c => c.Id == "asleep");
            Assert.Contains(orc.Creature.Conditions, c => c.Id == "asleep");
            Assert.DoesNotContain(hob.Creature.Conditions, c => c.Id == "asleep");
            Assert.DoesNotContain(ogre.Creature.Conditions, c => c.Id == "asleep");
        }

        // 2. target_order: default skips an over-budget target (L4) and continues to a fitting later target (L3):
        //    roster [L2, L4, L3] with budget 5 -> affects L2 (rem 3), skips L4 (4 > 3), affects L3 (rem 0).
        {
            Combatant mage = MakeCombatant("budget-test:mage", "Mage", 0, CombatControlMode.Manual);
            Combatant orc = MakeCombatant("budget-test:foe_l2", "Orc", 1, CombatControlMode.Automatic);
            Combatant ogre = MakeCombatant("budget-test:foe_l4", "Ogre", 1, CombatControlMode.Automatic);
            Combatant hob = MakeCombatant("budget-test:foe_l3", "Hobgoblin", 1, CombatControlMode.Automatic);

            CombatSetup setup = new([new Cell(0, 2), new Cell(2, 1), new Cell(2, 2), new Cell(2, 3)]);
            CombatRunner combat = CombatRunner.Create(rules, arena, [new CombatSide("Party", [mage]), new CombatSide("Foes", [orc, ogre, hob])], MakeDice(12), setup: setup);
            CombatObservation obs = combat.Start();
            CombatActionChoice skipChoice = obs.PendingDecision!.Actions.Single(a => a.Name == "Sleep Skip");
            // Explicit target order [L2, L4, L3] -> keeps L2 and L3, skips L4.
            CombatCommandResult res = combat.Submit(new CombatCommand.UseAction(mage.Id, skipChoice.Id, [orc.Id, ogre.Id, hob.Id]));
            Assert.True(res.Accepted, res.Reason);

            Assert.Contains(orc.Creature.Conditions, c => c.Id == "asleep");
            Assert.DoesNotContain(ogre.Creature.Conditions, c => c.Id == "asleep");
            Assert.Contains(hob.Creature.Conditions, c => c.Id == "asleep");
        }

        // 3. Manual target_budget commit ("4d4") exposes TargetBudget on decision, accepts within budget.
        {
            Combatant mage = MakeCombatant("budget-test:mage", "Mage", 0, CombatControlMode.Manual);
            Combatant ogre = MakeCombatant("budget-test:foe_l4", "Ogre", 1, CombatControlMode.Automatic);
            Combatant hob = MakeCombatant("budget-test:foe_l3", "Hobgoblin", 1, CombatControlMode.Automatic);
            Combatant goblin = MakeCombatant("budget-test:foe_l1", "Goblin", 1, CombatControlMode.Automatic);

            CombatSetup setup = new([new Cell(0, 2), new Cell(2, 1), new Cell(2, 2), new Cell(2, 3)]);
            CombatRunner combat = CombatRunner.Create(rules, arena, [new CombatSide("Party", [mage]), new CombatSide("Foes", [ogre, hob, goblin])], MakeDice(99), setup: setup);
            CombatObservation obs = combat.Start();
            CombatActionChoice rolledChoice = obs.PendingDecision!.Actions.Single(a => a.Name == "Sleep Rolled");
            CombatCommandResult commit = combat.Submit(new CombatCommand.UseAction(mage.Id, rolledChoice.Id, []));
            Assert.True(commit.Accepted, commit.Reason);
            Assert.Equal(CombatDecisionKind.Targets, commit.Observation.PendingDecision!.Kind);
            decimal rolledBudget = commit.Observation.PendingDecision.TargetBudget!.Value;
            Assert.InRange(rolledBudget, 4m, 16m);

            // Submitting all three (cost 4+3+1=8) if budget < 8 refuses cleanly; goblin (cost 1) always fits 4d4 (min 4).
            if (rolledBudget < 8m)
            {
                CombatCommandResult over = combat.Submit(new CombatCommand.UseAction(mage.Id, rolledChoice.Id, [ogre.Id, hob.Id, goblin.Id]));
                Assert.False(over.Accepted);
                Assert.Contains("exceeding committed budget", over.Reason!, StringComparison.Ordinal);
            }

            CombatCommandResult pick = combat.Submit(new CombatCommand.UseAction(mage.Id, rolledChoice.Id, [goblin.Id]));
            Assert.True(pick.Accepted, pick.Reason);
            Assert.Contains(goblin.Creature.Conditions, c => c.Id == "asleep");
        }

        // 4. Existing max_targets (without target_budget) remains unchanged: affects exactly 2 targets.
        {
            Combatant mage = MakeCombatant("budget-test:mage", "Mage", 0, CombatControlMode.Manual);
            Combatant f1 = MakeCombatant("budget-test:foe_l1", "F1", 1, CombatControlMode.Automatic);
            Combatant f2 = MakeCombatant("budget-test:foe_l2", "F2", 1, CombatControlMode.Automatic);
            Combatant f3 = MakeCombatant("budget-test:foe_l3", "F3", 1, CombatControlMode.Automatic);

            CombatSetup setup = new([new Cell(0, 2), new Cell(2, 1), new Cell(2, 2), new Cell(2, 3)]);
            CombatRunner combat = CombatRunner.Create(rules, arena, [new CombatSide("Party", [mage]), new CombatSide("Foes", [f1, f2, f3])], MakeDice(7), setup: setup);
            CombatObservation obs = combat.Start();
            CombatActionChoice capChoice = obs.PendingDecision!.Actions.Single(a => a.Name == "Plain Cap");
            CombatCommandResult commit = combat.Submit(new CombatCommand.UseAction(mage.Id, capChoice.Id, []));
            Assert.True(commit.Accepted, commit.Reason);
            Assert.Equal(2, commit.Observation.PendingDecision!.MaximumTargets);
            Assert.Null(commit.Observation.PendingDecision.TargetBudget);
            CombatCommandResult pick = combat.Submit(new CombatCommand.UseAction(mage.Id, capChoice.Id, [f1.Id, f2.Id]));
            Assert.True(pick.Accepted, pick.Reason);
            Assert.Equal(2, new[] { f1, f2, f3 }.Count(f => f.Creature.Conditions.Any(c => c.Id == "asleep")));
        }

        // 5. Validation refuses target_cost without target_budget.
        using TempModules badScratch = new();
        string badDir = badScratch.Module("budget-bad", "campaign", requires: ClassicAndTestArt);
        badScratch.Write("budget-bad/all.json", """
            [
              {
                "type": "action", "id": "bad_act", "name": "Bad",
                "cost": { "action": 1 }, "target": "enemy",
                "target_cost": "target.level",
                "always": [{ "op": "damage", "amount": "1" }]
              }
            ]
            """);
        ModuleSet badSet = ModuleLoader.Load(badDir, ModuleSearchPaths);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "action.target-budget" && d.JsonPath!.EndsWith(".target_cost", StringComparison.Ordinal));
    }

    [Fact]
    public void ThrownWeapon_DeferredDropSurvivesSaveAndRecoversWithoutDuplication()
    {
        using TempModules scratch = new();
        string dir = scratch.Module("throw-test", "campaign", requires: ClassicAndTestArt);
        scratch.Write("throw-test/all.json", """
            [
              {
                "type": "combat", "id": "skirmish", "extends": "classic:standard", "name": "Skirmish",
                "initiative": "self.dex"
              },
              {
                "type": "action", "id": "throw_loot", "name": "Throw Loot",
                "cost": { "action": 1 },
                "target": "enemy",
                "ammo": { "self_consume": true, "per_shot": 1, "drop_consumed": true, "drop_when": "not item.tag.magical", "drop_to": "loot" },
                "always": [{ "op": "damage", "amount": "10" }]
              },
              {
                "type": "action", "id": "throw_floor", "name": "Throw Floor",
                "cost": { "action": 1 },
                "target": "enemy",
                "ammo": { "self_consume": true, "per_shot": 1, "drop_consumed": true, "drop_to": "floor" },
                "always": [{ "op": "damage", "amount": "10" }]
              },
              {
                "type": "action", "id": "throw_destroy", "name": "Throw Destroy",
                "cost": { "action": 1 },
                "target": "enemy",
                "ammo": { "self_consume": true, "per_shot": 1 },
                "always": [{ "op": "damage", "amount": "10" }]
              },
              {
                "type": "item", "id": "dart", "name": "Dart", "kind": "weapon",
                "stackable": true, "max_stack": 10, "cost": 1, "currency": "classic:gold", "weight": 0.5,
                "combat_use": { "action": { "action": "throw_loot", "name": "Throw Dart" } }
              },
              {
                "type": "item", "id": "magic_dart", "name": "Magic Dart", "kind": "weapon",
                "stackable": true, "max_stack": 10, "cost": 50, "currency": "classic:gold", "weight": 0.5,
                "tags": ["magical"],
                "combat_use": { "action": { "action": "throw_loot", "name": "Throw Magic Dart" } }
              },
              {
                "type": "item", "id": "hand_axe", "name": "Hand Axe", "kind": "weapon",
                "stackable": true, "max_stack": 5, "cost": 5, "currency": "classic:gold", "weight": 2,
                "combat_use": { "action": { "action": "throw_floor", "name": "Throw Axe" } }
              },
              {
                "type": "item", "id": "fragile_dart", "name": "Fragile Dart", "kind": "weapon",
                "stackable": true, "max_stack": 5, "cost": 1, "currency": "classic:gold", "weight": 0.5,
                "combat_use": { "action": { "action": "throw_destroy", "name": "Throw Fragile Dart" } }
              },
              {
                "type": "character", "id": "hero", "name": "Hero", "race": "classic:human",
                "stats": { "str": 14, "dex": 18, "con": 12, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] },
                "belongings": { "equipment": [{ "item": "dart", "count": 3 }] },
                "combat": { "control": "manual" }
              },
              {
                "type": "character", "id": "goblin", "name": "Goblin", "race": "classic:human",
                "stats": { "str": 8, "dex": 6, "con": 8, "int": 6, "wis": 6, "cha": 6 },
                "vitals": { "tracks": { "hit_points": { "current": 5, "max": 5 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 5 }] }
              },
              { "type": "encounter", "id": "one_goblin", "name": "One Goblin", "members": [{ "character": "goblin", "count": "1" }] },
              { "type": "event", "id": "claim_loot", "kind": "treasure", "from_combat": true },
              { "type": "event", "id": "fight_deferred", "kind": "combat", "encounter": "one_goblin", "combat": "skirmish", "defer_loot": true },
              {
                "type": "event", "id": "drop_here_evt", "kind": "effect",
                "operations": [{ "op": "give_item", "item": "hand_axe", "count": "1", "to": "floor:here" }]
              },
              {
                "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [1, 0], "facing": "north" } }
              },
              {
                "type": "campaign", "id": "run", "name": "Throw Run",
                "party": { "min": 1, "max": 4 }, "starting_party": ["hero"],
                "start": { "area": "hall", "entry": "start" }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(dir, ModuleSearchPaths);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        Definition fightEvt = rules.Find(DefinitionTypes.Event, "throw-test:fight_deferred", out _)!;

        // 1. Deferred loot drop: throw 1 of 3 non-magical darts -> stack drops to 2, pending loot holds 1 dart,
        //    survives save/load, and treasure(from_combat: true) recovers exactly 1 dart (total 3, no duplication).
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 77);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        runner.RunEvent(fightEvt, DeterministicRandom.Shared);

        CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        string actorId = obs.PendingDecision!.ActorId;
        CombatActionChoice throwChoice = obs.PendingDecision.Actions.Single(a => a.Name == "Throw Dart");
        string targetId = throwChoice.Targets[0].Id;

        CampaignCombatCommandResult turn = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(actorId, throwChoice.Id, [targetId]),
            DeterministicRandom.Shared);
        Assert.True(turn.Accepted, turn.Reason);
        Assert.Equal(CombatPhase.Ended, turn.Observation.Phase);

        // Equipped dart stack decreased from 3 to 2; 1 dart is queued in PendingLootItems.
        Character hero = runner.State.Party[0];
        Assert.Equal(2, hero.Equipment.Copies.Single(c => c.Item.Id == "dart").Count);
        ItemCopy pendingDrop = Assert.Single(runner.State.PendingLootItems);
        Assert.Equal("dart", pendingDrop.Item.Id);
        Assert.Equal(1, pendingDrop.Count);

        // Save and reload before claiming deferred loot.
        byte[] savedBytes = Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set));
        List<ModuleDiagnostic> loadProblems = [];
        CampaignState reloadedState = SaveFile.Read(savedBytes, "throw-save.json", set, loadProblems)!;
        Assert.Empty(loadProblems);
        ItemCopy reloadedPending = Assert.Single(reloadedState.PendingLootItems);
        Assert.Equal("dart", reloadedPending.Item.Id);
        Assert.Equal(1, reloadedPending.Count);

        CampaignRunner reloadedRunner = new(rules, reloadedState);
        reloadedRunner.RunEvent(rules.Find(DefinitionTypes.Event, "throw-test:claim_loot", out _)!, DeterministicRandom.Shared);
        Assert.Empty(reloadedRunner.State.PendingLootItems);
        int totalDartsAfterRecovery = reloadedRunner.State.Party[0].Equipment.Copies.Where(c => c.Item.Id == "dart").Sum(c => c.Count)
            + reloadedRunner.State.Inventory.Copies.Where(c => c.Item.Id == "dart").Sum(c => c.Count);
        Assert.Equal(3, totalDartsAfterRecovery);

        // 2. drop_when: "not item.tag.magical" skips dropping magical darts.
        {
            CampaignState magicState = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 78);
            Definition magicDartDef = rules.Find(DefinitionTypes.Item, "throw-test:magic_dart", out _)!;
            magicState.Party[0].Equipment.Clear();
            magicState.Party[0].Equipment.Add(ItemCopy.Default(magicDartDef).WithCount(2));
            CampaignRunner magicRunner = new(rules, magicState);
            magicRunner.Begin(DeterministicRandom.Shared);
            magicRunner.RunEvent(fightEvt, DeterministicRandom.Shared);
            CombatObservation magicObs = magicRunner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
            CombatActionChoice magicThrow = magicObs.PendingDecision!.Actions.Single(a => a.Name == "Throw Magic Dart");
            CampaignCombatCommandResult magicTurn = magicRunner.Fights.SubmitCombat(
                new CombatCommand.UseAction(magicObs.PendingDecision.ActorId, magicThrow.Id, [magicThrow.Targets[0].Id]),
                DeterministicRandom.Shared);
            Assert.True(magicTurn.Accepted, magicTurn.Reason);
            Assert.Equal(1, magicRunner.State.Party[0].Equipment.Copies.Single(c => c.Item.Id == "magic_dart").Count);
            Assert.Empty(magicRunner.State.PendingLootItems);
        }

        // 3. drop_to: "floor" drops the thrown hand axe onto the area floor at the party's cell and allows pickup.
        {
            CampaignState floorState = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 79);
            Definition axeDef = rules.Find(DefinitionTypes.Item, "throw-test:hand_axe", out _)!;
            floorState.Party[0].Equipment.Clear();
            floorState.Party[0].Equipment.Add(ItemCopy.Default(axeDef).WithCount(2));
            CampaignRunner floorRunner = new(rules, floorState);
            floorRunner.Begin(DeterministicRandom.Shared);
            floorRunner.RunEvent(fightEvt, DeterministicRandom.Shared);
            CombatObservation axeObs = floorRunner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
            CombatActionChoice axeThrow = axeObs.PendingDecision!.Actions.Single(a => a.Name == "Throw Axe");
            CampaignCombatCommandResult axeTurn = floorRunner.Fights.SubmitCombat(
                new CombatCommand.UseAction(axeObs.PendingDecision.ActorId, axeThrow.Id, [axeThrow.Targets[0].Id]),
                DeterministicRandom.Shared);
            Assert.True(axeTurn.Accepted, axeTurn.Reason);
            Assert.Equal(1, floorRunner.State.Party[0].Equipment.Copies.Single(c => c.Item.Id == "hand_axe").Count);
            FloorItem floorAxe = Assert.Single(floorRunner.State.FloorItems);
            Assert.Equal("hand_axe", floorAxe.Copy.Item.Id);
            Assert.Equal(floorRunner.State.X, floorAxe.X);
            Assert.Equal(floorRunner.State.Y, floorAxe.Y);

            // Dynamic floor:here destination on give_item drops at (State.X, State.Y) too.
            floorRunner.RunEvent(rules.Find(DefinitionTypes.Event, "throw-test:drop_here_evt", out _)!, DeterministicRandom.Shared);
            Assert.Equal(2, floorRunner.State.FloorItems.Count(f => f.X == 1 && f.Y == 0 && f.Copy.Item.Id == "hand_axe"));
        }

        // 4. Existing self_consume without drop_consumed/drop_when still consumes with no recovery drop.
        {
            CampaignState destroyState = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 80);
            Definition fragileDef = rules.Find(DefinitionTypes.Item, "throw-test:fragile_dart", out _)!;
            destroyState.Party[0].Equipment.Clear();
            destroyState.Party[0].Equipment.Add(ItemCopy.Default(fragileDef).WithCount(2));
            CampaignRunner destroyRunner = new(rules, destroyState);
            destroyRunner.Begin(DeterministicRandom.Shared);
            destroyRunner.RunEvent(fightEvt, DeterministicRandom.Shared);
            CombatObservation destroyObs = destroyRunner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
            CombatActionChoice destroyThrow = destroyObs.PendingDecision!.Actions.Single(a => a.Name == "Throw Fragile Dart");
            CampaignCombatCommandResult destroyTurn = destroyRunner.Fights.SubmitCombat(
                new CombatCommand.UseAction(destroyObs.PendingDecision.ActorId, destroyThrow.Id, [destroyThrow.Targets[0].Id]),
                DeterministicRandom.Shared);
            Assert.True(destroyTurn.Accepted, destroyTurn.Reason);
            Assert.Equal(1, destroyRunner.State.Party[0].Equipment.Copies.Single(c => c.Item.Id == "fragile_dart").Count);
            Assert.Empty(destroyRunner.State.PendingLootItems);
            Assert.Empty(destroyRunner.State.FloorItems);
        }
    }

    [Fact]
    public void ShopBuy_EnforcesMaxWeightAndExposesCapacityAndWeightOnShopTransactionHook()
    {
        using TempModules scratch = new();
        string dir = scratch.Module("shop-weight", "campaign", requires: ClassicAndTestArt);
        scratch.Write("shop-weight/module.json", """
            {
              "format": 1, "id": "shop-weight", "kind": "campaign", "version": "0.1.0", "title": "Shop Weight Test",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "test-art", "version": "^0.1.0" }],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/main.ts"],
                "state": {
                  "last_count": -99,
                  "last_capacity": -99,
                  "last_carried": -99,
                  "last_max_weight": -99,
                  "last_item_weight": -99
                }
              }
            }
            """);
        scratch.Write("shop-weight/scripts/main.ts", """
            hook("shop.transaction", (q) => {
              set("last_count", q.member_item_count);
              set("last_capacity", q.pack_capacity);
              set("last_carried", q.carried_weight);
              set("last_max_weight", q.max_weight);
              set("last_item_weight", q.item_weight);
              return { allow: true };
            });
            """);
        scratch.Write("shop-weight/all.json", """
            [
              { "type": "item", "id": "heavy_axe", "name": "Battle Axe", "kind": "weapon", "cost": 10, "currency": "classic:gold", "weight": 5 },
              { "type": "item", "id": "light_dagger", "name": "Light Dagger", "kind": "weapon", "cost": 5, "currency": "classic:gold", "weight": 1 },
              {
                "type": "character", "id": "hero", "name": "Hero", "race": "classic:human",
                "stats": { "str": 12, "dex": 10, "con": 10, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 12, "max": 12 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 12 }] },
                "belongings": { "balances": { "gold": 100 } }
              },
              {
                "type": "event", "id": "armory", "kind": "shop", "text": "Welcome to the armory.",
                "items": [{ "item": "heavy_axe" }, { "item": "light_dagger" }]
              },
              {
                "type": "area", "id": "town", "name": "Town",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign", "id": "run", "name": "Weight Run",
                "party": { "min": 1, "max": 4 }, "starting_party": ["hero"],
                "inventory": { "shared": false, "spaces": 16, "columns": 4, "max_weight": "1" },
                "start": { "area": "town", "entry": "start" }
              }
            ]
            """);

        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        (int code, string output) = CampaignTests.Run(scratch, "module", "validate", dir, "--modules", repoModules, "--modules", Rules.FixturesRoot);
        Assert.True(code == 0, output);

        ModuleSet set = ModuleLoader.Load(dir, ModuleSearchPaths);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 55);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "shop-weight:armory", out _)!, DeterministicRandom.Shared);

        // 1. Buying the heavy Battle Axe (weight 5 > max_weight 1) is refused with zero charge and no item added.
        IReadOnlyList<PlayFact> heavyFacts = runner.Execute("buy 1 1", DeterministicRandom.Shared);
        Assert.Contains(heavyFacts, f => f is RefusedFact r && r.Reason.Contains("cannot carry that much weight", StringComparison.Ordinal));
        Assert.Equal(100m, runner.State.Party[0].Balances["gold"]);
        Assert.Empty(runner.State.Party[0].Pack.Copies);

        // Hook received exact capacity and weight telemetry.
        RustyTales.Sdk.Scripts.ModuleScriptState scriptState = runner.State.Domains.Get(RustyTales.Sdk.Scripts.ScriptsSection.Instance).Of("shop-weight");
        Assert.Equal(0m, scriptState.Fields["last_count"].GetDecimal());
        Assert.Equal(16m, scriptState.Fields["last_capacity"].GetDecimal());
        Assert.Equal(0m, scriptState.Fields["last_carried"].GetDecimal());
        Assert.Equal(1m, scriptState.Fields["last_max_weight"].GetDecimal());
        Assert.Equal(5m, scriptState.Fields["last_item_weight"].GetDecimal());

        // 2. Buying one Light Dagger (weight 1 <= max_weight 1) succeeds.
        IReadOnlyList<PlayFact> lightFacts = runner.Execute("buy 2 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(lightFacts, f => f is RefusedFact);
        Assert.Equal(95m, runner.State.Party[0].Balances["gold"]);
        Assert.Single(runner.State.Party[0].Pack.Copies);

        // 3. Buying a second Light Dagger (carried 1 + 1 > max_weight 1) is refused with zero charge,
        //    and the hook sees updated member_item_count=1 and carried_weight=1.
        IReadOnlyList<PlayFact> secondLightFacts = runner.Execute("buy 2 1", DeterministicRandom.Shared);
        Assert.Contains(secondLightFacts, f => f is RefusedFact r && r.Reason.Contains("cannot carry that much weight", StringComparison.Ordinal));
        Assert.Equal(95m, runner.State.Party[0].Balances["gold"]);
        Assert.Single(runner.State.Party[0].Pack.Copies);
        Assert.Equal(1m, scriptState.Fields["last_count"].GetDecimal());
        Assert.Equal(1m, scriptState.Fields["last_carried"].GetDecimal());
        Assert.Equal(1m, scriptState.Fields["last_item_weight"].GetDecimal());
    }

    [Fact]
    public void ReviewRound2_TargetBudget_PreservesAreaMaxTargetsOrder_RejectsPortions_AndHonorsOrderInBehaviorAndDelayedCasts()
    {
        using TempModules scratch = new();
        string dir = scratch.Module("budget-r2", "extension", requires: TempModules.Require("classic", "^0.1.0"));
        scratch.Write("budget-r2/all.json", """
            [
              { "type": "condition", "id": "marked", "name": "Marked", "description": "Tagged." },
              {
                "type": "combat", "id": "arena", "extends": "classic:standard", "name": "Arena",
                "initiative": "self.dex",
                "field": { "width": 10, "height": 6, "terrain": { "#": { "name": "Wall", "passable": false, "blocks_sight": true } } }
              },
              {
                "type": "action", "id": "area_max_only", "name": "Area Max Only",
                "cost": { "action": 1 },
                "target": "all_enemies",
                "area": { "shape": "square", "size": 2, "origin": "cell", "hits": "enemies" },
                "max_targets": "1",
                "prefer": "target.level",
                "always": [{ "op": "apply_condition", "condition": "marked", "rounds": "3" }]
              },
              {
                "type": "action", "id": "auto_cheapest", "name": "Auto Cheapest",
                "cost": { "action": 1 },
                "target": "all_enemies",
                "target_budget": "4",
                "target_cost": "max(1, target.level)",
                "target_order": "cheapest",
                "always": [{ "op": "apply_condition", "condition": "marked", "rounds": "3" }]
              },
              {
                "type": "action", "id": "delayed_cheapest", "name": "Delayed Cheapest",
                "cost": { "action": 1 },
                "delay": "1",
                "target": "all_enemies",
                "target_budget": "4",
                "target_cost": "max(1, target.level)",
                "target_order": "cheapest",
                "always": [{ "op": "apply_condition", "condition": "marked", "rounds": "3" }]
              },
              {
                "type": "combat-behavior", "id": "unscored_budget_ai", "name": "Unscored Budget AI",
                "rules": [{ "steps": [{ "action": { "action": "auto_cheapest" } }] }]
              },
              {
                "type": "character", "id": "caster_area", "name": "Area Caster", "race": "classic:human",
                "stats": { "str": 8, "dex": 18, "con": 10, "int": 16, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] },
                "combat": { "actions": [{ "action": "area_max_only", "name": "Area Max Only" }] }
              },
              {
                "type": "character", "id": "caster_ai", "name": "AI Caster", "race": "classic:human",
                "stats": { "str": 8, "dex": 18, "con": 10, "int": 16, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] },
                "combat": {
                  "actions": [{ "action": "auto_cheapest", "name": "Auto Cheapest" }],
                  "behavior": "unscored_budget_ai"
                }
              },
              {
                "type": "character", "id": "caster_delayed", "name": "Delayed Caster", "race": "classic:human",
                "stats": { "str": 8, "dex": 18, "con": 10, "int": 16, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] },
                "combat": { "actions": [{ "action": "delayed_cheapest", "name": "Delayed Cheapest" }] }
              },
              {
                "type": "character", "id": "foe_l1", "name": "Goblin L1", "race": "classic:human",
                "stats": { "str": 8, "dex": 4, "con": 10, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 10 }] }
              },
              {
                "type": "character", "id": "foe_l2", "name": "Orc L2", "race": "classic:human",
                "stats": { "str": 8, "dex": 4, "con": 10, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 5 }, { "class": "classic:fighter", "gain": 5 }] }
              },
              {
                "type": "character", "id": "foe_l4", "name": "Ogre L4", "race": "classic:human",
                "stats": { "str": 8, "dex": 4, "con": 10, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 3 }, { "class": "classic:fighter", "gain": 3 }, { "class": "classic:fighter", "gain": 2 }, { "class": "classic:fighter", "gain": 2 }] }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(dir, ModuleSearchPaths);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = set.Rules!;
        Definition arena = rules.Find(DefinitionTypes.Combat, "budget-r2:arena", out _)!;
        Evaluator eval = new(rules, null);
        Combatant Make(string defId, string name, int side, CombatControlMode mode)
        {
            Combatant c = Combatant.FromDefinition(rules, rules.Find(DefinitionTypes.Character, defId, out _)!, name, eval);
            c.Side = side;
            c.Controller = mode;
            return c;
        }

        DiceRoller MakeDice(ulong seed) => new(DeterministicRandom.Shared, DeterministicRandom.Shared.CreateScoped(seed, "budget-r2"));

        // R13437-1: Area action with max_targets=1 and prefer=target.level (NO target_budget) preserves distance order:
        // center L1 foe at (2,2) is hit, NOT edge L4 foe at (4,2).
        {
            Combatant caster = Make("budget-r2:caster_area", "Caster", 0, CombatControlMode.Manual);
            Combatant edgeL4 = Make("budget-r2:foe_l4", "EdgeOgre", 1, CombatControlMode.Automatic);
            Combatant centerL1 = Make("budget-r2:foe_l1", "CenterGoblin", 1, CombatControlMode.Automatic);
            CombatSetup setup = new([new Cell(0, 2), new Cell(4, 2), new Cell(2, 2)]);
            CombatRunner combat = CombatRunner.Create(rules, arena, [new CombatSide("Party", [caster]), new CombatSide("Foes", [edgeL4, centerL1])], MakeDice(1), setup: setup);
            CombatObservation obs = combat.Start();
            CombatActionChoice choice = obs.PendingDecision!.Actions.Single(a => a.Name == "Area Max Only");
            CombatCommandResult res = combat.Submit(new CombatCommand.UseAction(caster.Id, choice.Id, [], TargetCell: new Cell(2, 2)));
            Assert.True(res.Accepted, res.Reason);
            Assert.Contains(centerL1.Creature.Conditions, c => c.Id == "marked");
            Assert.DoesNotContain(edgeL4.Creature.Conditions, c => c.Id == "marked");
        }

        // R13437-3a: Unscored CombatBehavior with costs [4, 2, 1], budget 4, target_order: cheapest -> hits 1 and 2, NOT 4.
        {
            Combatant caster = Make("budget-r2:caster_ai", "AICaster", 0, CombatControlMode.Automatic);
            Combatant ogre = Make("budget-r2:foe_l4", "Ogre", 1, CombatControlMode.Manual);
            Combatant orc = Make("budget-r2:foe_l2", "Orc", 1, CombatControlMode.Manual);
            Combatant goblin = Make("budget-r2:foe_l1", "Goblin", 1, CombatControlMode.Manual);
            CombatSetup setup = new([new Cell(0, 2), new Cell(2, 1), new Cell(2, 2), new Cell(2, 3)]);
            CombatRunner combat = CombatRunner.Create(rules, arena, [new CombatSide("Party", [caster]), new CombatSide("Foes", [ogre, orc, goblin])], MakeDice(2), setup: setup);
            combat.Start();
            Assert.Contains(goblin.Creature.Conditions, c => c.Id == "marked");
            Assert.Contains(orc.Creature.Conditions, c => c.Id == "marked");
            Assert.DoesNotContain(ogre.Creature.Conditions, c => c.Id == "marked");
        }

        // R13437-3b: Delayed automatic non-area action with costs [4, 2, 1], budget 4, target_order: cheapest -> hits 1 and 2, NOT 4.
        {
            Combatant caster = Make("budget-r2:caster_delayed", "DelayedCaster", 0, CombatControlMode.Automatic);
            Combatant ogre = Make("budget-r2:foe_l4", "Ogre", 1, CombatControlMode.Manual);
            Combatant orc = Make("budget-r2:foe_l2", "Orc", 1, CombatControlMode.Manual);
            Combatant goblin = Make("budget-r2:foe_l1", "Goblin", 1, CombatControlMode.Manual);
            CombatSetup setup = new([new Cell(0, 2), new Cell(2, 1), new Cell(2, 2), new Cell(2, 3)]);
            CombatRunner combat = CombatRunner.Create(rules, arena, [new CombatSide("Party", [caster]), new CombatSide("Foes", [ogre, orc, goblin])], MakeDice(3), setup: setup);
            CombatObservation obs = combat.Start();
            // Advance until delayed cast resolves on landing initiative (end manual foes' turns if needed).
            int guard = 0;
            while (!goblin.Creature.Conditions.Any(c => c.Id == "marked") && !ogre.Creature.Conditions.Any(c => c.Id == "marked") && guard++ < 6)
            {
                Assert.NotNull(obs.PendingDecision);
                obs = combat.Submit(new CombatCommand.EndTurn(obs.PendingDecision.ActorId)).Observation;
            }

            Assert.Contains(goblin.Creature.Conditions, c => c.Id == "marked");
            Assert.Contains(orc.Creature.Conditions, c => c.Id == "marked");
            Assert.DoesNotContain(ogre.Creature.Conditions, c => c.Id == "marked");
        }

        // R13437-2: Module validation rejects combining portions and target_budget.
        using TempModules badScratch = new();
        string badDir = badScratch.Module("budget-portions-bad", "campaign", requires: ClassicAndTestArt);
        badScratch.Write("budget-portions-bad/all.json", """
            [
              {
                "type": "action", "id": "bad_portions_budget", "name": "Bad",
                "cost": { "action": 1 }, "target": "enemy",
                "portions": "2", "target_budget": "1",
                "always": [{ "op": "damage", "amount": "1" }]
              }
            ]
            """);
        ModuleSet badSet = ModuleLoader.Load(badDir, ModuleSearchPaths);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "action.target-budget" && d.JsonPath!.EndsWith(".target_budget", StringComparison.Ordinal));
    }

    [Fact]
    public void ReviewRound2_ThrownDrops_AbandonOnWalkAway_AndDoNotDuplicateRetainedChargedOrIntactWeapons()
    {
        using TempModules scratch = new();
        string dir = scratch.Module("throw-r2", "campaign", requires: ClassicAndTestArt);
        scratch.Write("throw-r2/all.json", """
            [
              {
                "type": "combat", "id": "skirmish", "extends": "classic:standard", "name": "Skirmish",
                "initiative": "self.dex"
              },
              {
                "type": "action", "id": "throw_drop", "name": "Throw Drop",
                "cost": { "action": 1 },
                "target": "enemy",
                "ammo": { "self_consume": true, "per_shot": 1, "drop_consumed": true, "drop_to": "loot" },
                "always": [{ "op": "damage", "amount": "10" }]
              },
              {
                "type": "item", "id": "dart", "name": "Dart", "kind": "weapon",
                "stackable": true, "max_stack": 10, "cost": 1, "currency": "classic:gold", "weight": 0.5,
                "combat_use": { "action": { "action": "throw_drop", "name": "Throw Dart" } }
              },
              {
                "type": "item", "id": "charged_spear", "name": "Charged Spear", "kind": "weapon",
                "charges": 2, "max_charges": 2, "cost": 20, "currency": "classic:gold", "weight": 2,
                "combat_use": { "action": { "action": "throw_drop", "name": "Throw Charged Spear" } }
              },
              {
                "type": "item", "id": "sturdy_hammer", "name": "Sturdy Hammer", "kind": "weapon",
                "decay_chance": 0, "cost": 25, "currency": "classic:gold", "weight": 3,
                "combat_use": { "action": { "action": "throw_drop", "name": "Throw Sturdy Hammer" } }
              },
              {
                "type": "character", "id": "hero", "name": "Hero", "race": "classic:human",
                "stats": { "str": 14, "dex": 18, "con": 12, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] },
                "belongings": { "equipment": [{ "item": "dart", "count": 3 }] },
                "combat": { "control": "manual" }
              },
              {
                "type": "character", "id": "goblin", "name": "Goblin", "race": "classic:human",
                "stats": { "str": 8, "dex": 6, "con": 8, "int": 6, "wis": 6, "cha": 6 },
                "vitals": { "tracks": { "hit_points": { "current": 5, "max": 5 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 5 }] }
              },
              { "type": "encounter", "id": "one_goblin", "name": "One Goblin", "members": [{ "character": "goblin", "count": "1" }] },
              { "type": "event", "id": "claim_loot", "kind": "treasure", "from_combat": true },
              { "type": "event", "id": "fight_deferred", "kind": "combat", "encounter": "one_goblin", "combat": "skirmish", "defer_loot": true },
              {
                "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign", "id": "run", "name": "Throw R2",
                "party": { "min": 1, "max": 4 }, "starting_party": ["hero"],
                "start": { "area": "hall", "entry": "start" }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(dir, ModuleSearchPaths);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        Definition fightEvt = rules.Find(DefinitionTypes.Event, "throw-r2:fight_deferred", out _)!;
        Definition claimEvt = rules.Find(DefinitionTypes.Event, "throw-r2:claim_loot", out _)!;

        // R13438-1: Win deferred fight after throwing a dart, walk to another cell without claiming -> abandoned dart is cleared.
        {
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 401);
            CampaignRunner runner = new(rules, state);
            runner.Begin(DeterministicRandom.Shared);
            runner.RunEvent(fightEvt, DeterministicRandom.Shared);

            CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
            CombatActionChoice throwChoice = obs.PendingDecision!.Actions.Single(a => a.Name == "Throw Dart");
            CampaignCombatCommandResult turn = runner.Fights.SubmitCombat(
                new CombatCommand.UseAction(obs.PendingDecision.ActorId, throwChoice.Id, [throwChoice.Targets[0].Id]),
                DeterministicRandom.Shared);
            Assert.True(turn.Accepted, turn.Reason);
            Assert.Single(runner.State.PendingLootItems);

            // Walk to (1, 0) without opening the chest: both pending tables and pending items must clear.
            runner.Execute("forward", DeterministicRandom.Shared);
            Assert.Equal(1, runner.State.X);
            Assert.Empty(runner.State.PendingLootItems);

            // A subsequent from_combat treasure cannot recover the abandoned dart.
            runner.RunEvent(claimEvt, DeterministicRandom.Shared);
            Assert.Equal(2, runner.State.Party[0].Equipment.Copies.Where(c => c.Item.Id == "dart").Sum(c => c.Count)
                + runner.State.Inventory.Copies.Where(c => c.Item.Id == "dart").Sum(c => c.Count));
        }

        // R13438-2a: Two-charge throwing weapon retains a 1-charge copy in equipment and queues ZERO dropped copies.
        {
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 402);
            Definition spearDef = rules.Find(DefinitionTypes.Item, "throw-r2:charged_spear", out _)!;
            state.Party[0].Equipment.Clear();
            state.Party[0].Equipment.Add(ItemCopy.Default(spearDef));
            CampaignRunner runner = new(rules, state);
            runner.Begin(DeterministicRandom.Shared);
            runner.RunEvent(fightEvt, DeterministicRandom.Shared);

            CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
            CombatActionChoice throwChoice = obs.PendingDecision!.Actions.Single(a => a.Name == "Throw Charged Spear");
            CampaignCombatCommandResult turn = runner.Fights.SubmitCombat(
                new CombatCommand.UseAction(obs.PendingDecision.ActorId, throwChoice.Id, [throwChoice.Targets[0].Id]),
                DeterministicRandom.Shared);
            Assert.True(turn.Accepted, turn.Reason);
            ItemCopy remainingSpear = Assert.Single(runner.State.Party[0].Equipment.Copies);
            Assert.Equal(1, remainingSpear.Charges);
            Assert.Empty(runner.State.PendingLootItems);
        }

        // R13438-2b: Weapon with decay_chance=0 (stays intact on use) queues ZERO dropped copies.
        {
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 403);
            Definition hammerDef = rules.Find(DefinitionTypes.Item, "throw-r2:sturdy_hammer", out _)!;
            state.Party[0].Equipment.Clear();
            state.Party[0].Equipment.Add(ItemCopy.Default(hammerDef));
            CampaignRunner runner = new(rules, state);
            runner.Begin(DeterministicRandom.Shared);
            runner.RunEvent(fightEvt, DeterministicRandom.Shared);

            CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
            CombatActionChoice throwChoice = obs.PendingDecision!.Actions.Single(a => a.Name == "Throw Sturdy Hammer");
            CampaignCombatCommandResult turn = runner.Fights.SubmitCombat(
                new CombatCommand.UseAction(obs.PendingDecision.ActorId, throwChoice.Id, [throwChoice.Targets[0].Id]),
                DeterministicRandom.Shared);
            Assert.True(turn.Accepted, turn.Reason);
            Assert.Single(runner.State.Party[0].Equipment.Copies);
            Assert.Empty(runner.State.PendingLootItems);
        }
    }

    [Fact]
    public void ReviewRound2_ShopWeight_RefusesOverweightBulkOrderAndChecksInitialStackWeightOnBuyAndPilfer()
    {
        using TempModules scratch = new();
        string dir = scratch.Module("shop-weight-r2", "campaign", requires: ClassicAndTestArt);
        scratch.Write("shop-weight-r2/module.json", """
            {
              "format": 1, "id": "shop-weight-r2", "kind": "campaign", "version": "0.1.0", "title": "Shop Weight R2",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "test-art", "version": "^0.1.0" }],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/main.ts"],
                "state": { "last_item_weight": -99 }
              }
            }
            """);
        scratch.Write("shop-weight-r2/scripts/main.ts", """
            hook("shop.transaction", (q) => {
              set("last_item_weight", q.item_weight);
              if (q.action === "buy" && q.quantity > 1) {
                return { allow: true, total_price: q.total_price };
              }
              return { allow: true };
            });
            """);
        scratch.Write("shop-weight-r2/all.json", """
            [
              { "type": "item", "id": "dagger", "name": "Dagger", "kind": "weapon", "cost": 5, "currency": "classic:gold", "weight": 1 },
              {
                "type": "item", "id": "dart_bundle", "name": "Dart Bundle", "kind": "weapon",
                "stackable": true, "max_stack": 10, "initial_count": 5,
                "cost": 2, "currency": "classic:gold", "weight": 1
              },
              { "type": "check", "id": "always_steal", "name": "Steal", "roll": "1d1", "target": "1", "succeeds": "at-least" },
              { "type": "variable", "id": "dagger_stock", "value_type": "number", "initial": 5 },
              { "type": "variable", "id": "bundle_stock", "value_type": "number", "initial": 3 },
              {
                "type": "character", "id": "hero", "name": "Hero", "race": "classic:human",
                "stats": { "str": 12, "dex": 14, "con": 10, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 12, "max": 12 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 12 }] },
                "belongings": { "balances": { "gold": 100 } }
              },
              {
                "type": "event", "id": "armory", "kind": "shop", "text": "Welcome.",
                "items": [{ "item": "dagger", "stock": "dagger_stock" }, { "item": "dart_bundle", "stock": "bundle_stock" }],
                "theft": { "check": "always_steal" }
              },
              {
                "type": "area", "id": "town", "name": "Town",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign", "id": "run", "name": "Weight R2",
                "party": { "min": 1, "max": 4 }, "starting_party": ["hero"],
                "inventory": { "shared": false, "spaces": 16, "columns": 4, "max_weight": "1" },
                "start": { "area": "town", "entry": "start" }
              }
            ]
            """);

        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        (int code, string output) = CampaignTests.Run(scratch, "module", "validate", dir, "--modules", repoModules, "--modules", Rules.FixturesRoot);
        Assert.True(code == 0, output);

        ModuleSet set = ModuleLoader.Load(dir, ModuleSearchPaths);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 66);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "shop-weight-r2:armory", out _)!, DeterministicRandom.Shared);

        // R13439-1: All-or-nothing party order (`buy 1 2` without member, total_price set by hook) for two weight-1 daggers
        // into an empty max_weight=1 pack must refuse cleanly, leaving gold, stock, and pack untouched.
        IReadOnlyList<PlayFact> bulkFacts = runner.Execute("buy 1 2", DeterministicRandom.Shared);
        Assert.Contains(bulkFacts, f => f is RefusedFact r && r.Reason.Contains("cannot carry that much weight", StringComparison.Ordinal));
        Assert.Equal(100m, runner.State.Party[0].Balances["gold"]);
        Assert.Empty(runner.State.Party[0].Pack.Copies);
        Assert.Equal(5m, runner.Shop.Snapshot()!.Stock[0].Remaining);

        // R13439-2a: Authored stackable item with initial_count=5 and weight=1 reports item_weight=5 to shop.transaction
        // and refuses buy when max_weight=1.
        IReadOnlyList<PlayFact> bundleBuyFacts = runner.Execute("buy 2 1", DeterministicRandom.Shared);
        Assert.Contains(bundleBuyFacts, f => f is RefusedFact r && r.Reason.Contains("cannot carry that much weight", StringComparison.Ordinal));
        RustyTales.Sdk.Scripts.ModuleScriptState scriptState = runner.State.Domains.Get(RustyTales.Sdk.Scripts.ScriptsSection.Instance).Of("shop-weight-r2");
        Assert.Equal(5m, scriptState.Fields["last_item_weight"].GetDecimal());
        Assert.Equal(100m, runner.State.Party[0].Balances["gold"]);
        Assert.Empty(runner.State.Party[0].Pack.Copies);

        // R13439-2b: Pilfer on the same initial_count=5 stack (weight 5 > max_weight 1) refuses without transferring the stack.
        IReadOnlyList<PlayFact> stealFacts = runner.Execute("steal 2 1", DeterministicRandom.Shared);
        Assert.Contains(stealFacts, f => f is RefusedFact r && r.Reason.Contains("cannot carry that much weight", StringComparison.Ordinal));
        Assert.Empty(runner.State.Party[0].Pack.Copies);
        Assert.Equal(3m, runner.Shop.Snapshot()!.Stock[1].Remaining);
    }

    [Fact]
    public void ReviewRound3_TargetBudget_PreservesNonBudgetPortionsAndDelayedMaxTargetsOrder()
    {
        using TempModules scratch = new();
        string dir = scratch.Module("budget-r3", "extension", requires: ClassicAndTestArt);
        scratch.Write("budget-r3/all.json", """
            [
              {
                "type": "combat", "id": "arena", "extends": "classic:standard", "name": "Arena",
                "initiative": "self.dex"
              },
              { "type": "condition", "id": "marked", "name": "Marked" },
              {
                "type": "action", "id": "split_no_budget", "name": "Split No Budget",
                "cost": { "action": 1 },
                "target": "enemy",
                "portions": "2",
                "max_targets": "1",
                "always": [{ "op": "damage", "amount": "2" }]
              },
              {
                "type": "action", "id": "delayed_max_prefer", "name": "Delayed Max Prefer",
                "cost": { "action": 1 },
                "delay": "1",
                "target": "all_enemies",
                "max_targets": "1",
                "prefer": "target.level",
                "always": [{ "op": "apply_condition", "condition": "marked", "rounds": "3" }]
              },
              {
                "type": "action", "id": "delayed_budget_cheapest", "name": "Delayed Budget Cheapest",
                "cost": { "action": 1 },
                "delay": "1",
                "target": "all_enemies",
                "target_budget": "1",
                "target_cost": "max(1, target.level)",
                "target_order": "cheapest",
                "always": [{ "op": "apply_condition", "condition": "marked", "rounds": "3" }]
              },
              {
                "type": "character", "id": "caster_split", "name": "Split Caster", "race": "classic:human",
                "stats": { "str": 8, "dex": 18, "con": 10, "int": 16, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] },
                "combat": { "actions": [{ "action": "split_no_budget", "name": "Split No Budget" }] }
              },
              {
                "type": "character", "id": "caster_delayed_max", "name": "Delayed Max Caster", "race": "classic:human",
                "stats": { "str": 8, "dex": 18, "con": 10, "int": 16, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] },
                "combat": { "actions": [{ "action": "delayed_max_prefer", "name": "Delayed Max Prefer" }] }
              },
              {
                "type": "character", "id": "caster_delayed_budget", "name": "Delayed Budget Caster", "race": "classic:human",
                "stats": { "str": 8, "dex": 18, "con": 10, "int": 16, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] },
                "combat": { "actions": [{ "action": "delayed_budget_cheapest", "name": "Delayed Budget Cheapest" }] }
              },
              {
                "type": "character", "id": "foe_l1", "name": "Goblin L1", "race": "classic:human",
                "stats": { "str": 8, "dex": 4, "con": 10, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 10 }] }
              },
              {
                "type": "character", "id": "foe_l4", "name": "Ogre L4", "race": "classic:human",
                "stats": { "str": 8, "dex": 4, "con": 10, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 3 }, { "class": "classic:fighter", "gain": 3 }, { "class": "classic:fighter", "gain": 2 }, { "class": "classic:fighter", "gain": 2 }] }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(dir, ModuleSearchPaths);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = set.Rules!;
        Definition arena = rules.Find(DefinitionTypes.Combat, "budget-r3:arena", out _)!;
        Evaluator eval = new(rules, null);
        Combatant Make(string defId, string name, int side, CombatControlMode mode)
        {
            Combatant c = Combatant.FromDefinition(rules, rules.Find(DefinitionTypes.Character, defId, out _)!, name, eval);
            c.Side = side;
            c.Controller = mode;
            return c;
        }

        DiceRoller MakeDice(ulong seed) => new(DeterministicRandom.Shared, DeterministicRandom.Shared.CreateScoped(seed, "budget-r3"));

        // R13437-4: Enemy action with portions=2, max_targets=1, and NO target_budget: submitting explicit [A, B]
        // preserves both explicit portion picks (both A and B take 2 damage, rather than hitting A twice).
        {
            Combatant caster = Make("budget-r3:caster_split", "Caster", 0, CombatControlMode.Manual);
            Combatant foeA = Make("budget-r3:foe_l1", "FoeA", 1, CombatControlMode.Manual);
            Combatant foeB = Make("budget-r3:foe_l1", "FoeB", 1, CombatControlMode.Manual);
            CombatSetup setup = new([new Cell(0, 2), new Cell(2, 1), new Cell(2, 3)]);
            CombatRunner combat = CombatRunner.Create(rules, arena, [new CombatSide("Party", [caster]), new CombatSide("Foes", [foeA, foeB])], MakeDice(1), setup: setup);
            CombatObservation obs = combat.Start();
            CombatActionChoice choice = obs.PendingDecision!.Actions.Single(a => a.Name == "Split No Budget");
            CombatCommandResult res = combat.Submit(new CombatCommand.UseAction(caster.Id, choice.Id, [foeA.Id, foeB.Id]));
            Assert.True(res.Accepted, res.Reason);
            Assert.Equal(8m, foeA.Creature.Track("hit_points").Current);
            Assert.Equal(8m, foeB.Creature.Track("hit_points").Current);
        }

        // R13437-5a: Delayed automatic action with delay=1, all_enemies, max_targets=1, prefer=target.level, NO target_budget,
        // and foes [L1, L4] preserves prior behavior on landing (treats queued IDs as explicit, hitting L1, not L4).
        {
            Combatant caster = Make("budget-r3:caster_delayed_max", "DelayedMax", 0, CombatControlMode.Automatic);
            Combatant foeL1 = Make("budget-r3:foe_l1", "GoblinL1", 1, CombatControlMode.Manual);
            Combatant foeL4 = Make("budget-r3:foe_l4", "OgreL4", 1, CombatControlMode.Manual);
            CombatSetup setup = new([new Cell(0, 2), new Cell(2, 1), new Cell(2, 3)]);
            CombatRunner combat = CombatRunner.Create(rules, arena, [new CombatSide("Party", [caster]), new CombatSide("Foes", [foeL1, foeL4])], MakeDice(2), setup: setup);
            CombatObservation obs = combat.Start();
            int guard = 0;
            while (!foeL1.Creature.Conditions.Any(c => c.Id == "marked") && !foeL4.Creature.Conditions.Any(c => c.Id == "marked") && guard++ < 6)
            {
                Assert.NotNull(obs.PendingDecision);
                obs = combat.Submit(new CombatCommand.EndTurn(obs.PendingDecision.ActorId)).Observation;
            }

            Assert.Contains(foeL1.Creature.Conditions, c => c.Id == "marked");
            Assert.DoesNotContain(foeL4.Creature.Conditions, c => c.Id == "marked");
        }

        // R13437-5b: Delayed automatic action WITH target_budget=1, target_order="cheapest", and foes [L4, L1]
        // uses pending.ExplicitTargets (false) on landing, honoring target_order and hitting L1 instead of L4.
        {
            Combatant caster = Make("budget-r3:caster_delayed_budget", "DelayedBudget", 0, CombatControlMode.Automatic);
            Combatant foeL4 = Make("budget-r3:foe_l4", "OgreL4", 1, CombatControlMode.Manual);
            Combatant foeL1 = Make("budget-r3:foe_l1", "GoblinL1", 1, CombatControlMode.Manual);
            CombatSetup setup = new([new Cell(0, 2), new Cell(2, 1), new Cell(2, 3)]);
            CombatRunner combat = CombatRunner.Create(rules, arena, [new CombatSide("Party", [caster]), new CombatSide("Foes", [foeL4, foeL1])], MakeDice(3), setup: setup);
            CombatObservation obs = combat.Start();
            int guard = 0;
            while (!foeL1.Creature.Conditions.Any(c => c.Id == "marked") && !foeL4.Creature.Conditions.Any(c => c.Id == "marked") && guard++ < 6)
            {
                Assert.NotNull(obs.PendingDecision);
                obs = combat.Submit(new CombatCommand.EndTurn(obs.PendingDecision.ActorId)).Observation;
            }

            Assert.Contains(foeL1.Creature.Conditions, c => c.Id == "marked");
            Assert.DoesNotContain(foeL4.Creature.Conditions, c => c.Id == "marked");
        }
    }
}
