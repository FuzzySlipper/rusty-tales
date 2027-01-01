using System.Text;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// End-to-end verification of the 7 generic RPG parity primitives introduced for #13370:
/// (1) combat casting delay / interruption & spatial AoE geometry,
/// (2) side morale, surrender, enemy-flee victory, & AI/morale hooks,
/// (3) ranged ammunition & rate-of-fire consumption,
/// (4) multi-spell scrolls & charged multi-spell devices,
/// (5) fixed-fee shop services, service_currency, & appraise queries,
/// (6) dynamic expression encounters, solo/subset/mirror/non-lethal duels, XP alignment, & loot generation,
/// (7) select_member, for_each_member (with mid-loop save/reload), Roots.Self on branch/set/menu, & uniform member targeting.
/// </summary>
public sealed class GoldBoxParityPrimitivesTests
{
    private static ModuleSet LoadValid(string moduleDir, params string[] searchRoots)
    {
        ModuleSet set = ModuleLoader.Load(moduleDir, searchRoots, domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        return set;
    }

    private static string WriteBaseRuleset(TempModules scratch, string id = "parity-rules", string combatExtra = "")
    {
        string dir = scratch.Manifest(id, $$"""
            {
              "format": 1,
              "id": "{{id}}",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Parity Rules",
              "requires": [],
              "provenance": "Test fixture."
            }
            """);

        scratch.Write($"{id}/attributes.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 20, "default": 10 },
              { "type": "attribute", "id": "dex", "name": "Dexterity", "min": 3, "max": 20, "default": 10 },
              { "type": "attribute", "id": "int", "name": "Intelligence", "min": 3, "max": 20, "default": 10 },
              { "type": "attribute", "id": "hp_max", "name": "Max HP", "min": 1, "max": 999, "default": 20 }
            ]
            """);

        scratch.Write($"{id}/tracks.json", """
            [
              { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true, "min": 0 },
              { "type": "track", "id": "mp", "name": "Mana", "max": "10", "min": 0 }
            ]
            """);

        scratch.Write($"{id}/currency.json", """
            [
              { "type": "currency", "id": "gold", "name": "Gold", "weight": 0.01 },
              { "type": "currency", "id": "silver", "name": "Silver", "weight": 0.01 },
              { "type": "economy", "id": "std", "sell_fraction": 0.5, "exchange": { "silver": 1, "gold": 10 } }
            ]
            """);

        scratch.Write($"{id}/checks.json", """
            [
              { "type": "check", "id": "auto_hit", "name": "Strike", "roll": "10", "target": "5", "succeeds": "at-least" },
              { "type": "check", "id": "always_fail", "name": "Morale", "roll": "1", "target": "20", "succeeds": "at-least" },
              { "type": "check", "id": "always_pass", "name": "Steady", "roll": "20", "target": "1", "succeeds": "at-least" },
              { "type": "check", "id": "ref_save", "name": "Reflex Save", "roll": "1d20", "target": "12", "succeeds": "at-least" }
            ]
            """);

        scratch.Write($"{id}/conditions.json", """
            [
              { "type": "condition", "id": "blessed", "name": "Blessed", "modifiers": [] }
            ]
            """);

        scratch.Write($"{id}/item_states.json", """
            [
              { "type": "item_state", "id": "broken", "value_type": "boolean", "initial": "false" },
              { "type": "item_state", "id": "bonus", "value_type": "number", "initial": "0" }
            ]
            """);

        scratch.Write($"{id}/slots.json", """
            [
              { "type": "slot", "id": "weapon", "name": "Weapon", "kinds": ["weapon", "ranged", "thrown"] },
              { "type": "slot", "id": "quiver", "name": "Quiver", "kinds": ["ammunition"] }
            ]
            """);

        scratch.Write($"{id}/advancement.json", """
            {
              "type": "advancement",
              "id": "xp_levels",
              "name": "XP Levels",
              "kind": "experience",
              "experience": "class"
            }
            """);

        scratch.Write($"{id}/actions.json", """
            [
              {
                "type": "action",
                "id": "slash",
                "name": "Slash",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "1",
                "parameters": ["damage"],
                "check": "auto_hit",
                "outcomes": { "success": [ { "op": "damage", "amount": "use.damage" } ] }
              },
              {
                "type": "action",
                "id": "shoot_bow",
                "name": "Shoot",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "6",
                "parameters": ["damage"],
                "check": "auto_hit",
                "outcomes": { "success": [ { "op": "damage", "amount": "use.damage" } ] }
              },
              {
                "type": "action",
                "id": "throw_weapon",
                "name": "Throw",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "5",
                "parameters": ["damage"],
                "check": "auto_hit",
                "outcomes": { "success": [ { "op": "damage", "amount": "use.damage" } ] }
              },
              {
                "type": "action",
                "id": "blast_all",
                "name": "Fireball",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "8",
                "area": { "shape": "radius", "size": "2", "origin": "cell", "hits": "all", "blocked_by_walls": true },
                "parameters": ["damage"],
                "always": [ { "op": "damage", "amount": "use.damage" } ]
              },
              {
                "type": "action",
                "id": "blast_enemies",
                "name": "Selective Burst",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "8",
                "area": { "shape": "radius", "size": "1", "origin": "cell", "hits": "enemies", "blocked_by_walls": true },
                "parameters": ["damage"],
                "always": [ { "op": "damage", "amount": "use.damage" } ]
              },
              {
                "type": "action",
                "id": "cone_breath",
                "name": "Flame Cone",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "5",
                "area": { "shape": "cone", "size": "3", "width": "45", "origin": "self", "hits": "enemies", "blocked_by_walls": true },
                "parameters": ["damage"],
                "always": [ { "op": "damage", "amount": "use.damage" } ]
              },
              {
                "type": "action",
                "id": "line_bolt",
                "name": "Piercing Bolt",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "6",
                "area": { "shape": "line", "size": "4", "width": "1", "origin": "self", "hits": "all", "blocked_by_walls": false },
                "parameters": ["damage"],
                "always": [ { "op": "damage", "amount": "use.damage" } ]
              },
              {
                "type": "action",
                "id": "slow_zap",
                "name": "Slow Zap",
                "cost": { "action": 1 },
                "delay": "5",
                "interrupt_on_damage": true,
                "target": "enemy",
                "range": "8",
                "parameters": ["damage"],
                "always": [ { "op": "damage", "amount": "use.damage" } ]
              },
              {
                "type": "action",
                "id": "spell_bolt",
                "name": "Arcane Bolt",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "8",
                "parameters": ["damage"],
                "always": [ { "op": "damage", "amount": "use.damage" } ]
              },
              {
                "type": "action",
                "id": "force_flee_target",
                "name": "Terrify",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "8",
                "always": [ { "op": "flee", "to": "target" } ]
              },
              {
                "type": "action",
                "id": "step_move",
                "name": "Move",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [ { "op": "move", "distance": "3" } ]
              }
            ]
            """);

        scratch.Write($"{id}/spells.json", """
            [
              {
                "type": "spell",
                "id": "fireball",
                "name": "Fireball",
                "lists": { "mage": 1 },
                "range": "8",
                "duration": "Instant",
                "area": "1-cell radius",
                "area_shape": { "shape": "radius", "size": "1", "origin": "cell", "hits": "all", "blocked_by_walls": true },
                "casting_time": "5 segments",
                "casting_delay": "5",
                "cost": { "mp": "1" },
                "effect": { "action": "spell_bolt", "damage": "6" },
                "field": { "target": "self", "text": "A spark flares harmlessly." },
                "description": "Delayed blast hitting everyone in radius."
              },
              {
                "type": "spell",
                "id": "spark",
                "name": "Spark",
                "lists": { "mage": 1 },
                "range": "6",
                "duration": "Instant",
                "area": "1 target",
                "casting_time": "1 segment",
                "cost": { "mp": "1" },
                "effect": { "action": "spell_bolt", "damage": "4" },
                "field": { "target": "ally", "operations": [ { "op": "heal", "track": "hp", "amount": "3" } ], "text": "Spark heals." },
                "description": "Quick spark."
              },
              {
                "type": "spell",
                "id": "ward",
                "name": "Ward",
                "lists": { "mage": 1, "cleric": 1 },
                "range": "Touch",
                "duration": "1 day",
                "area": "1 ally",
                "casting_time": "1 segment",
                "cost": { "mp": "1" },
                "effect": { "action": "spell_bolt", "damage": "2" },
                "field": { "target": "ally", "operations": [ { "op": "apply_condition", "condition": "blessed" } ], "text": "Ward blesses." },
                "description": "Applies blessed."
              }
            ]
            """);

        scratch.Write($"{id}/items.json", """
            [
              {
                "type": "item",
                "id": "sword",
                "name": "Short Sword",
                "kind": "weapon",
                "cost": 10,
                "currency": "gold",
                "weight": 3,
                "state": { "bonus": "0" },
                "parameters": { "damage": "4" }
              },
              {
                "type": "item",
                "id": "longbow",
                "name": "Longbow",
                "kind": "ranged",
                "cost": 30,
                "currency": "gold",
                "weight": 3,
                "parameters": { "damage": "3" },
                "ammo": { "tag": "arrow", "per_shot": 1, "shots": "2" }
              },
              {
                "type": "item",
                "id": "heavy_xbow",
                "name": "Heavy Crossbow",
                "kind": "ranged",
                "cost": 40,
                "currency": "gold",
                "weight": 5,
                "parameters": { "damage": "5" },
                "ammo": { "item": "bolt", "per_shot": 2, "shots": "1" }
              },
              {
                "type": "item",
                "id": "arrow",
                "name": "Arrow",
                "kind": "ammunition",
                "tags": ["arrow"],
                "cost": 1,
                "currency": "gold",
                "weight": 0.1,
                "stackable": true,
                "max_stack": 20,
                "initial_count": 3
              },
              {
                "type": "item",
                "id": "bolt",
                "name": "Crossbow Bolt",
                "kind": "ammunition",
                "tags": ["bolt"],
                "cost": 1,
                "currency": "gold",
                "weight": 0.1,
                "stackable": true,
                "max_stack": 20,
                "initial_count": 5
              },
              {
                "type": "item",
                "id": "dart",
                "name": "Throwing Dart",
                "kind": "thrown",
                "cost": 2,
                "currency": "gold",
                "weight": 0.2,
                "stackable": true,
                "max_stack": 10,
                "initial_count": 2,
                "parameters": { "damage": "2" },
                "ammo": { "self_consume": true, "per_shot": 1, "shots": "1" }
              },
              {
                "type": "item",
                "id": "multi_scroll",
                "name": "Scroll of Twin Spells",
                "kind": "scroll",
                "cost": 50,
                "currency": "gold",
                "weight": 0.2,
                "device_spells": ["spark", "ward"],
                "consume_spell": true
              },
              {
                "type": "item",
                "id": "twin_staff",
                "name": "Staff of Duality",
                "kind": "wand",
                "cost": 200,
                "currency": "gold",
                "weight": 2,
                "charges": 4,
                "device_spell": {
                  "spells": ["spark", "ward"],
                  "consume_spell": false,
                  "charges_per_cast": 2,
                  "contexts": ["field", "combat"]
                }
              },
              {
                "type": "item",
                "id": "mystery_blade",
                "name": "Sword +2",
                "unknown_name": "Glowing Sword",
                "kind": "weapon",
                "cost": 400,
                "currency": "gold",
                "weight": 4,
                "cursed": true,
                "state": { "broken": "true" },
                "parameters": { "damage": "6" }
              }
            ]
            """);

        scratch.Write($"{id}/classes.json", """
            [
              {
                "type": "class",
                "id": "fighter",
                "name": "Fighter",
                "levels": [ { "xp": 0, "hp": "10" }, { "xp": 100, "hp": "10" } ],
                "actions": [
                  { "action": "slash", "from_item": "weapon" },
                  { "action": "shoot_bow", "from_item": "ranged" },
                  { "action": "throw_weapon", "from_item": "thrown" },
                  { "action": "step_move" }
                ]
              },
              {
                "type": "class",
                "id": "mage",
                "name": "Mage",
                "levels": [ { "xp": 0, "hp": "6" }, { "xp": 100, "hp": "6" } ],
                "actions": [
                  { "action": "slash", "from_item": "weapon" },
                  { "action": "blast_all", "damage": "5" },
                  { "action": "blast_enemies", "damage": "5" },
                  { "action": "cone_breath", "damage": "4" },
                  { "action": "line_bolt", "damage": "4" },
                  { "action": "slow_zap", "damage": "7" },
                  { "action": "force_flee_target" },
                  { "action": "step_move" }
                ]
              },
              {
                "type": "class",
                "id": "cleric",
                "name": "Cleric",
                "levels": [ { "xp": 0, "hp": "8" }, { "xp": 100, "hp": "8" } ],
                "actions": [
                  { "action": "slash", "from_item": "weapon" },
                  { "action": "step_move" }
                ]
              }
            ]
            """);

        scratch.Write($"{id}/races.json", """
            [
              { "type": "race", "id": "human", "name": "Human" }
            ]
            """);

        scratch.Write($"{id}/combat.json", $$"""
            {
              "type": "combat",
              "id": "standard",
              "name": "Standard",
              "initiative": "self.dex",
              "initiative_by": "creature",
              "initiative_order": "highest-first",
              "initiative_each": "round",
              "round_seconds": 60,
              "budget": [ { "id": "action", "per_turn": 1 } ],
              "track": "hp",
              "defeated": "self.hp <= 0",
              "dead": "self.hp <= -10",
              "field": {
                "width": 9,
                "height": 5,
                "terrain": {
                  "#": { "name": "Wall", "passable": false, "blocks_sight": true }
                }
              },
              "interrupt_casting_on_damage": true
              {{combatExtra}}
            }
            """);

        scratch.Write($"{id}/monsters.json", """
            [
              {
                "type": "character",
                "id": "goblin",
                "name": "Goblin",
                "stats": { "str": "10", "dex": "12", "int": "8", "hp_max": "10" },
                "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
                "combat": {
                  "xp": 50,
                  "actions": [
                    { "action": "slash", "damage": "3" },
                    { "action": "step_move" }
                  ]
                }
              },
              {
                "type": "character",
                "id": "goblin_shaman",
                "name": "Goblin Shaman",
                "stats": { "str": "8", "dex": "16", "int": "14", "hp_max": "12" },
                "vitals": { "tracks": { "hp": { "current": 12, "max": 12 } } },
                "combat": {
                  "xp": 80,
                  "actions": [
                    { "action": "blast_all", "damage": "4" },
                    { "action": "step_move" }
                  ]
                }
              },
              {
                "type": "character",
                "id": "ogre_boss",
                "name": "Ogre Boss",
                "stats": { "str": "18", "dex": "6", "int": "6", "hp_max": "40" },
                "vitals": { "tracks": { "hp": { "current": 40, "max": 40 } } },
                "combat": {
                  "xp": 200,
                  "actions": [
                    { "action": "slash", "damage": "12" },
                    { "action": "step_move" }
                  ]
                }
              }
            ]
            """);

        return dir;
    }

    // -------------------------------------------------------------------------
    // SLICE 1: Casting delay, damage interruption, spatial AoE geometry
    // -------------------------------------------------------------------------
    [Fact]
    public void Slice1_DelayedCastInterruptsOnDamage_AndSpatialAoEHonorsHitsWallsAndCells()
    {
        using TempModules scratch = new();
        string rulesDir = WriteBaseRuleset(scratch);
        scratch.Write("parity-rules/enc_wall.json", """
            {
              "type": "encounter",
              "id": "wall_room",
              "name": "Wall Room",
              "members": [
                { "character": "goblin", "count": "2" }
              ],
              "terrain": [
                "....#....",
                "....#....",
                "....#....",
                "....#....",
                "....#...."
              ]
            }
            """);

        ModuleSet set = LoadValid(rulesDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition combat = rules.Find(DefinitionTypes.Combat, "standard", out _)!;
        Definition encounter = rules.Find(DefinitionTypes.Encounter, "wall_room", out _)!;

        // 1A. Spatial AoE: radius hits:all (friendly fire) vs hits:enemies vs wall blocking + line piercing wall
        CombatField field = CombatField.Of(rules, combat, encounter)!;
        IReadOnlyList<Cell> radiusBlocked = CombatGeometry.AreaCells(field, new Cell(2, 2), new Cell(3, 2), "radius", 2, 1, blockedByWalls: true);
        Assert.Contains(new Cell(3, 2), radiusBlocked);
        Assert.DoesNotContain(new Cell(5, 2), radiusBlocked); // wall at x=4 blocks sight from center (3,2) to (5,2)

        IReadOnlyList<Cell> lineThroughWall = CombatGeometry.AreaCells(field, new Cell(2, 2), new Cell(3, 2), "line", 4, 1, blockedByWalls: false);
        Assert.Contains(new Cell(5, 2), lineThroughWall);

        IReadOnlyList<Cell> coneEast = CombatGeometry.AreaCells(field, new Cell(1, 2), new Cell(2, 2), "cone", 2, 45, blockedByWalls: true);
        Assert.Contains(new Cell(2, 2), coneEast);
        Assert.Contains(new Cell(3, 2), coneEast);
        Assert.DoesNotContain(new Cell(0, 2), coneEast);

        // Live AoE friendly fire vs enemy-only & wall shielding + casting delay interruption
        Character mage = MakePartyChar(rules, "Vael", "mage", dex: 16, hp: 20, equipment: ["sword"]);
        Character ally = MakePartyChar(rules, "Bram", "fighter", dex: 10, hp: 20, equipment: ["sword"]);
        Character fastGob = CharacterMaker.Make(rules, rules.Find(DefinitionTypes.Character, "goblin", out _)!, "FastGob", new Evaluator(rules, null));
        fastGob.Attributes["dex"] = 14; // acts between Vael (16) and Vael's delayed cast (16 - 5 = 11)
        Character farGob = CharacterMaker.Make(rules, rules.Find(DefinitionTypes.Character, "goblin", out _)!, "FarGob", new Evaluator(rules, null));
        farGob.Attributes["dex"] = 8;

        DiceRoller dice = new(DeterministicRandom.Shared, 77, "slice1-live");
        Combatant cMage = Combatant.FromCharacter(rules, mage);
        Combatant cAlly = Combatant.FromCharacter(rules, ally);
        Combatant cFast = Combatant.FromCharacter(rules, fastGob);
        Combatant cFar = Combatant.FromCharacter(rules, farGob);

        CombatRunner runner = CombatRunner.Create(
            rules,
            combat,
            [new CombatSide("Party", [cMage, cAlly]), new CombatSide("Goblins", [cFast, cFar])],
            dice,
            encounter);
        cMage.Controller = CombatControlMode.Manual;
        cAlly.Controller = CombatControlMode.Manual;
        cFast.Controller = CombatControlMode.Automatic;
        cFar.Controller = CombatControlMode.Automatic;

        // Place caster at (2,2), ally at (3,2), FastGob at (2,1) (adjacent to caster!), FarGob at (5,2) (behind wall at x=4)
        cMage.Creature.Position = new Cell(2, 2);
        cAlly.Creature.Position = new Cell(3, 2);
        cFast.Creature.Position = new Cell(2, 1);
        cFar.Creature.Position = new Cell(5, 2);

        CombatObservation obs = runner.Start(5);
        Assert.Equal(CombatPhase.AwaitingAction, obs.Phase);
        Assert.Equal(cMage.Id, obs.ActiveActorId);

        // Cast delayed slow_zap (delay 5 -> landing initiative 16-5 = 11). FastGob (dex 14) acts next and hits Vael, disrupting the cast!
        CombatActionChoice slowChoice = obs.PendingDecision!.Actions.Single(a => a.ActionId == "parity-rules:slow_zap");
        CombatCommandResult castRes = runner.Submit(new CombatCommand.UseAction(cMage.Id, slowChoice.Id, [cFast.Id], null));
        Assert.True(castRes.Accepted, castRes.Reason);
        Assert.Contains(castRes.Observation.Facts, f => f is CastStartedFact { Who: "Vael", ActionName: "Slow Zap", Delay: 5m });
        Assert.Contains(castRes.Observation.Facts, f => f is CastInterruptedFact { Who: "Vael", ActionName: "Slow Zap" });
        Assert.Equal(10m, cFast.Creature.Track("hp").Current); // disrupted before dealing 7 damage!

        // Round 1 continues to Bram (dex 10); end turn to reach Round 2.
        Assert.Equal(cAlly.Id, castRes.Observation.ActiveActorId);
        CombatObservation r2 = runner.Submit(new CombatCommand.EndTurn(cAlly.Id)).Observation;
        Assert.Equal(2, r2.Round);
        Assert.Equal(cMage.Id, r2.ActiveActorId);

        // Cast blast_all aimed at cell (3,2): hits Bram (3,2) + FastGob (2,1, dist ~1.41 <= 1? Wait: radius 1 Euclidean from (3,2) covers (2,2), (3,2), (3,1), (3,3), (4,2) — let's aim at (2,2) or (3,2)!)
        // Place FarGob behind wall at (5,2) and aim blast_all at (3,2) -> hits Vael (2,2) and Bram (3,2) [friendly fire!] while FarGob (5,2) behind wall is unharmed!
        decimal bramBefore = cAlly.Creature.Track("hp").Current!.Value;
        decimal farBefore = cFar.Creature.Track("hp").Current!.Value;
        CombatActionChoice blastAll = r2.PendingDecision!.Actions.Single(a => a.ActionId == "parity-rules:blast_all");
        Assert.Equal("radius", blastAll.AreaShape);
        Assert.Equal("all", blastAll.AreaHits);
        CombatCommandResult blastRes = runner.Submit(new CombatCommand.UseAction(cMage.Id, blastAll.Id, [], null, TargetCell: new Cell(3, 2)));
        Assert.True(blastRes.Accepted, blastRes.Reason);
        Assert.Equal(bramBefore - 5m, cAlly.Creature.Track("hp").Current); // friendly fire hit ally!
        Assert.Equal(farBefore, cFar.Creature.Track("hp").Current);        // wall blocked blast!

        // Monster-on-party AoE path: Goblin Shaman casts blast_all automatically and hits party members in radius.
        Character shaman = CharacterMaker.Make(rules, rules.Find(DefinitionTypes.Character, "goblin_shaman", out _)!, "Shaman", new Evaluator(rules, null));
        Character targetHero1 = MakePartyChar(rules, "Hero1", "fighter", dex: 8, hp: 20, equipment: ["sword"]);
        Character targetHero2 = MakePartyChar(rules, "Hero2", "fighter", dex: 8, hp: 20, equipment: ["sword"]);
        Combatant cShaman = Combatant.FromCharacter(rules, shaman);
        Combatant cH1 = Combatant.FromCharacter(rules, targetHero1);
        Combatant cH2 = Combatant.FromCharacter(rules, targetHero2);
        CombatRunner monsterAoe = CombatRunner.Create(
            rules,
            combat,
            [new CombatSide("Party", [cH1, cH2]), new CombatSide("Shamans", [cShaman])],
            new DiceRoller(DeterministicRandom.Shared, 78, "monster-aoe"),
            encounter);
        cH1.Controller = CombatControlMode.Manual;
        cH2.Controller = CombatControlMode.Manual;
        cShaman.Creature.Position = new Cell(1, 2);
        cH1.Creature.Position = new Cell(2, 2);
        cH2.Creature.Position = new Cell(2, 3);
        CombatObservation mObs = monsterAoe.Start(3);
        Assert.True(cH1.Creature.Track("hp").Current < 20m);
        Assert.True(cH2.Creature.Track("hp").Current < 20m);
    }

    // -------------------------------------------------------------------------
    // SLICE 2: Side morale, surrender, enemy_flee_wins, op:flee bug fix, AI & morale hooks
    // -------------------------------------------------------------------------
    [Fact]
    public void Slice2_SideMoraleSurrender_OpFleeTargetBugFix_AndAiChooseActionHook()
    {
        using TempModules scratch = new();
        WriteBaseRuleset(scratch, "morale-rules", combatExtra: """
            ,
            "enemy_flee_wins": true,
            "morale": [
              {
                "side": "enemies",
                "scope": "side",
                "when": "combat.side_casualty_fraction >= 0.5",
                "check": "always_fail",
                "on_fail": "surrender",
                "once_per_round": true
              }
            ]
            """);

        scratch.Module("morale-art", "assets");
        string campDir = scratch.Manifest("morale-camp", """
            {
              "format": 1,
              "id": "morale-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Morale Camp",
              "requires": [
                { "id": "morale-rules", "version": "^0.1.0" },
                { "id": "morale-art", "version": "^0.1.0" }
              ],
              "scripts": {
                "files": ["scripts/ai_hook.ts"]
              },
              "provenance": "Test fixture."
            }
            """);

        scratch.Write("morale-camp/scripts/ai_hook.ts", """
            hook("combat.choose_action", (q) => {
              // Force enemy AI to pick end_turn when asked, proving the hook intercepts default AI
              if (q.side === 1 && q.actor_name === "PassiveGob") {
                return { end_turn: true };
              }
              return null;
            });
            """);

        scratch.Write("morale-camp/area.json", """
            {
              "type": "area",
              "id": "arena",
              "name": "Arena",
              "map": [
                "+--+--+",
                "|     |",
                "+--+--+"
              ],
              "entries": { "start": { "at": [0, 0], "facing": "east" } }
            }
            """);

        scratch.Write("morale-camp/campaign.json", """
            {
              "type": "campaign",
              "id": "main",
              "name": "Morale Test",
              "start": { "area": "arena", "entry": "start" },
              "party": { "min": 1, "max": 4 },
              "intro": "start_fight"
            }
            """);

        scratch.Write("morale-camp/events.json", """
            [
              {
                "type": "character",
                "id": "weak_goblin",
                "name": "Weak Goblin",
                "stats": { "str": "10", "dex": "12", "int": "8", "hp_max": "2" },
                "vitals": { "tracks": { "hp": { "current": 2, "max": 2 } } },
                "combat": {
                  "xp": 50,
                  "actions": [
                    { "action": "morale-rules:slash", "damage": "3" },
                    { "action": "morale-rules:step_move" }
                  ]
                }
              },
              {
                "type": "encounter",
                "id": "two_gobs",
                "name": "Two Goblins",
                "members": [ { "character": "weak_goblin", "count": "2" } ]
              },
              {
                "type": "event",
                "id": "start_fight",
                "kind": "combat",
                "encounter": "two_gobs",
                "party_start": [2, 2],
                "enemies_start": [3, 2],
                "on_surrender": "surrender_win",
                "on_win": "normal_win"
              },
              { "type": "event", "id": "surrender_win", "kind": "text", "text": "The goblins throw down their blades!" },
              { "type": "event", "id": "normal_win", "kind": "text", "text": "Total victory." }
            ]
            """);

        using (StringWriter validateOut = new())
        {
            int code = RustyTales.Cli.TalesCli.Run(["module", "validate", campDir], validateOut, scratch.Root);
            Assert.True(code == RustyTales.Cli.TalesCli.Ok, $"tales module validate morale-camp failed:\n{validateOut}");
        }

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;

        // 2A. op: "flee" with to: "target" flees the TARGET (not the actor!)
        Definition combatDef = rules.Find(DefinitionTypes.Combat, "standard", out _)!;
        Character mage = MakePartyChar(rules, "Mage", "mage", dex: 18, hp: 20, equipment: ["sword"]);
        Character gobA = CharacterMaker.Make(rules, rules.Find(DefinitionTypes.Character, "goblin", out _)!, "GobA", new Evaluator(rules, null));
        Combatant cMage = Combatant.FromCharacter(rules, mage);
        Combatant cGobA = Combatant.FromCharacter(rules, gobA);
        CombatRunner fleeTest = CombatRunner.Create(rules, combatDef, [new CombatSide("Party", [cMage]), new CombatSide("Gobs", [cGobA])], new DiceRoller(DeterministicRandom.Shared, 10, "flee-fix"));
        cMage.Controller = CombatControlMode.Manual;
        CombatObservation fObs = fleeTest.Start(3);
        CombatActionChoice terrify = fObs.PendingDecision!.Actions.Single(a => a.ActionId == "morale-rules:force_flee_target");
        CombatCommandResult terrifyRes = fleeTest.Submit(new CombatCommand.UseAction(cMage.Id, terrify.Id, [cGobA.Id], null));
        Assert.True(terrifyRes.Accepted, terrifyRes.Reason);
        Assert.False(cMage.Escaped);
        Assert.True(cGobA.Escaped); // target fled, NOT actor!
        Assert.Equal(CombatPhase.Ended, terrifyRes.Observation.Phase);

        // 2B. Campaign fight: fell 1 of 2 weak goblins (2 HP) in 1 slash -> Round 2 side morale triggers surrender -> routes to on_surrender!
        Character hero = MakePartyChar(rules, "Aldric", "fighter", dex: 18, hp: 30, equipment: ["sword"]);
        hero.Attributes["str"] = 18;
        Definition campaignDef = rules.Find(DefinitionTypes.Campaign, "main", out _)!;
        CampaignRunner camp = new(rules, CampaignRunner.NewState(rules, campaignDef, [hero], seed: 12))
        {
            DefaultCombatControl = CombatControlMode.Manual,
        };
        camp.Begin(DeterministicRandom.Shared);
        CombatObservation cObs = camp.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Equal(CombatPhase.AwaitingAction, cObs.Phase);
        CombatActionChoice slashChoice = cObs.PendingDecision!.Actions.Single(a => a.ActionId == "morale-rules:slash");
        string targetGobId = slashChoice.Targets[0].Id;
        CampaignCombatCommandResult res = camp.Fights.SubmitCombat(new CombatCommand.UseAction(cObs.ActiveActorId!, slashChoice.Id, [targetGobId], null), DeterministicRandom.Shared);
        Assert.True(res.Accepted, res.Reason);
        Assert.Equal(CombatPhase.Ended, res.Observation.Phase);
        Assert.Equal(1, res.Observation.SurrenderedSide);
        Assert.Contains(res.Facts, f => f is FightFact { Outcome: FightOutcome.Surrendered, SurrenderedSide: 1 });
        Assert.Contains(res.Facts, f => f is TextFact { Text: "The goblins throw down their blades!" });

        // 2C. CombatScript parses `combat surrender` and `--cell`/`--dir` cleanly
        Assert.IsType<CombatSurrenderCommand>(CombatScript.Parse("combat surrender").Command);
        CombatUseActionCommand cellCmd = Assert.IsType<CombatUseActionCommand>(CombatScript.Parse("combat action m1 fireball --cell 3,2").Command);
        Assert.Equal(new Cell(3, 2), cellCmd.TargetCell);
        CombatUseActionCommand dirCmd = Assert.IsType<CombatUseActionCommand>(CombatScript.Parse("combat action m1 cone --dir east").Command);
        Assert.Equal("east", dirCmd.Direction);

        // 2D. combat.choose_action hook intercepts PassiveGob and makes it end_turn without attacking
        Character passiveGob = CharacterMaker.Make(rules, rules.Find(DefinitionTypes.Character, "goblin", out _)!, "PassiveGob", new Evaluator(rules, null));
        passiveGob.Attributes["dex"] = 20;
        Character watcher = MakePartyChar(rules, "Watcher", "fighter", dex: 10, hp: 20, equipment: ["sword"]);
        CampaignRunner hookCamp = new(rules, CampaignRunner.NewState(rules, campaignDef, [watcher], seed: 13));
        Combatant cWatch = Combatant.FromCharacter(rules, watcher);
        Combatant cPassive = Combatant.FromCharacter(rules, passiveGob);
        cWatch.Controller = CombatControlMode.Manual;
        CombatRunner aiRunner = CombatRunner.Create(rules, combatDef, [new CombatSide("Party", [cWatch]), new CombatSide("Enemies", [cPassive])], new DiceRoller(DeterministicRandom.Shared, 13, "ai-hook"));
        aiRunner.HookContext = sink => new CampaignContext(hookCamp, new DiceRoller(DeterministicRandom.Shared, 13, "ai-hook-ctx"), sink);
        cWatch.Creature.Position = new Cell(1, 1);
        cPassive.Creature.Position = new Cell(2, 1);
        CombatObservation aiObs = aiRunner.Start(3);
        Assert.Equal(CombatPhase.AwaitingAction, aiObs.Phase);
        Assert.Equal(20m, cWatch.Creature.Track("hp").Current); // PassiveGob ended turn via hook instead of slashing!
    }

    // -------------------------------------------------------------------------
    // SLICE 3: Ranged ammunition, ROF clamping, multi-unit stacks, self-consume thrown
    // -------------------------------------------------------------------------
    [Fact]
    public void Slice3_RangedAmmoAndRateOfFire_ClampsToRemainingAndSupportsThrownAndMultiUnitStacks()
    {
        using TempModules scratch = new();
        string rulesDir = WriteBaseRuleset(scratch);
        ModuleSet set = LoadValid(rulesDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition combatDef = rules.Find(DefinitionTypes.Combat, "standard", out _)!;

        // 3A. Longbow (ROF 2, per_shot 1, tag "arrow") with 3 arrows:
        // Round 1 shoots 2 arrows (1 left, 6 damage); Round 2 clamps ROF to 1 arrow (0 left, 3 damage); Round 3 unavailable!
        Character archer = MakePartyChar(rules, "Lyra", "fighter", dex: 18, hp: 20, equipment: ["longbow"]);
        archer.Pack.Add(ItemCopy.Default(rules.Find(DefinitionTypes.Item, "arrow", out _)!)); // initial_count = 3
        Character dummy = CharacterMaker.Make(rules, rules.Find(DefinitionTypes.Character, "ogre_boss", out _)!, "TargetDummy", new Evaluator(rules, null));

        Combatant cArcher = Combatant.FromCharacter(rules, archer);
        Combatant cDummy = Combatant.FromCharacter(rules, dummy);
        cArcher.Controller = CombatControlMode.Manual;
        cDummy.Controller = CombatControlMode.Manual;

        CombatRunner runner = CombatRunner.Create(rules, combatDef, [new CombatSide("Party", [cArcher]), new CombatSide("Enemies", [cDummy])], new DiceRoller(DeterministicRandom.Shared, 31, "ammo-bow"));
        cArcher.Creature.Position = new Cell(0, 2);
        cDummy.Creature.Position = new Cell(4, 2);

        // Round 1: 3 arrows, ROF 2
        CombatObservation obs = runner.Start(5);
        CombatActionChoice shoot1 = obs.PendingDecision!.Actions.Single(a => a.ActionId == "parity-rules:shoot_bow");
        Assert.Equal(3, shoot1.AmmoRemaining);
        Assert.Equal("arrow", shoot1.AmmoKind);
        Assert.Equal(2, shoot1.SwingCount);
        obs = runner.Submit(new CombatCommand.UseAction(cArcher.Id, shoot1.Id, [cDummy.Id], null)).Observation;
        Assert.Equal(34m, cDummy.Creature.Track("hp").Current); // 2 shots * 3 dmg = 6
        Assert.Equal(1, archer.Pack.Copies.Single().Count);

        // End dummy turn -> Round 2: 1 arrow left -> ROF clamped to 1!
        obs = runner.Submit(new CombatCommand.EndTurn(cDummy.Id)).Observation;
        CombatActionChoice shoot2 = obs.PendingDecision!.Actions.Single(a => a.ActionId == "parity-rules:shoot_bow");
        Assert.Equal(1, shoot2.AmmoRemaining);
        Assert.Equal(1, shoot2.SwingCount);
        obs = runner.Submit(new CombatCommand.UseAction(cArcher.Id, shoot2.Id, [cDummy.Id], null)).Observation;
        Assert.Equal(31m, cDummy.Creature.Track("hp").Current); // 1 shot * 3 dmg
        Assert.Empty(archer.Pack.Copies); // stack depleted & removed

        // End dummy turn -> Round 3: 0 arrows -> shoot_bow excluded and listed in UnavailableActions as "Out of ammunition"
        obs = runner.Submit(new CombatCommand.EndTurn(cDummy.Id)).Observation;
        Assert.DoesNotContain(obs.PendingDecision!.Actions, a => a.ActionId == "parity-rules:shoot_bow");
        Assert.Contains(obs.PendingDecision.UnavailableActions ?? [], u => u.ActionId == "parity-rules:shoot_bow" && u.Reason == "Out of ammunition");

        // 3B. Multi-unit stack consumption (Heavy Crossbow per_shot: 2, stack of 5 bolts -> 3 -> 1 -> unavailable)
        Character xbowman = MakePartyChar(rules, "Corin", "fighter", dex: 18, hp: 20, equipment: ["heavy_xbow"]);
        xbowman.Pack.Add(ItemCopy.Default(rules.Find(DefinitionTypes.Item, "bolt", out _)!)); // count = 5
        Character dummy2 = CharacterMaker.Make(rules, rules.Find(DefinitionTypes.Character, "ogre_boss", out _)!, "Dummy2", new Evaluator(rules, null));
        Combatant cXbow = Combatant.FromCharacter(rules, xbowman);
        Combatant cD2 = Combatant.FromCharacter(rules, dummy2);
        cXbow.Controller = CombatControlMode.Manual;
        cD2.Controller = CombatControlMode.Manual;
        CombatRunner xRunner = CombatRunner.Create(rules, combatDef, [new CombatSide("Party", [cXbow]), new CombatSide("Enemies", [cD2])], new DiceRoller(DeterministicRandom.Shared, 32, "ammo-xbow"));
        cXbow.Creature.Position = new Cell(0, 2);
        cD2.Creature.Position = new Cell(4, 2);
        CombatObservation xObs = xRunner.Start(5);
        CombatActionChoice xShoot = xObs.PendingDecision!.Actions.Single(a => a.ActionId == "parity-rules:shoot_bow");
        xObs = xRunner.Submit(new CombatCommand.UseAction(cXbow.Id, xShoot.Id, [cD2.Id], null)).Observation;
        Assert.Equal(3, xbowman.Pack.Copies.Single().Count); // 5 - 2 = 3
        xObs = xRunner.Submit(new CombatCommand.EndTurn(cD2.Id)).Observation;
        xShoot = xObs.PendingDecision!.Actions.Single(a => a.ActionId == "parity-rules:shoot_bow");
        xObs = xRunner.Submit(new CombatCommand.UseAction(cXbow.Id, xShoot.Id, [cD2.Id], null)).Observation;
        Assert.Equal(1, xbowman.Pack.Copies.Single().Count); // 3 - 2 = 1 (< per_shot 2!)
        xObs = xRunner.Submit(new CombatCommand.EndTurn(cD2.Id)).Observation;
        Assert.DoesNotContain(xObs.PendingDecision!.Actions, a => a.ActionId == "parity-rules:shoot_bow");

        // 3C. Thrown weapon with self_consume: true (stack of 2 darts -> 1 -> removed)
        Character thrower = MakePartyChar(rules, "Nyx", "fighter", dex: 18, hp: 20, equipment: ["dart"]);
        Character dummy3 = CharacterMaker.Make(rules, rules.Find(DefinitionTypes.Character, "ogre_boss", out _)!, "Dummy3", new Evaluator(rules, null));
        Combatant cThrow = Combatant.FromCharacter(rules, thrower);
        Combatant cD3 = Combatant.FromCharacter(rules, dummy3);
        cThrow.Controller = CombatControlMode.Manual;
        cD3.Controller = CombatControlMode.Manual;
        CombatRunner tRunner = CombatRunner.Create(rules, combatDef, [new CombatSide("Party", [cThrow]), new CombatSide("Enemies", [cD3])], new DiceRoller(DeterministicRandom.Shared, 33, "ammo-thrown"));
        cThrow.Creature.Position = new Cell(0, 2);
        cD3.Creature.Position = new Cell(3, 2);
        CombatObservation tObs = tRunner.Start(5);
        CombatActionChoice tAct = tObs.PendingDecision!.Actions.Single(a => a.ActionId == "parity-rules:throw_weapon");
        Assert.Equal(2, tAct.AmmoRemaining);
        tObs = tRunner.Submit(new CombatCommand.UseAction(cThrow.Id, tAct.Id, [cD3.Id], null)).Observation;
        Assert.Equal(1, thrower.Equipment.Copies.Single().Count);
        tObs = tRunner.Submit(new CombatCommand.EndTurn(cD3.Id)).Observation;
        tAct = tObs.PendingDecision!.Actions.Single(a => a.ActionId == "parity-rules:throw_weapon");
        tObs = tRunner.Submit(new CombatCommand.UseAction(cThrow.Id, tAct.Id, [cD3.Id], null)).Observation;
        Assert.Empty(thrower.Equipment.Copies);
    }

    // -------------------------------------------------------------------------
    // SLICE 4: Multi-spell scrolls (per-spell erasure) & charged multi-spell staves
    // -------------------------------------------------------------------------
    [Fact]
    public void Slice4_MultiSpellScrollsAndDevices_ErasePerSpellPersistAcrossSavesAndWorkInCombat()
    {
        using TempModules scratch = new();
        WriteBaseRuleset(scratch);
        string campDir = WriteMinimalCampaign(scratch, "scroll-camp", "parity-rules");
        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition campDef = rules.Find(DefinitionTypes.Campaign, "main", out _)!;

        Character hero = MakePartyChar(rules, "Elara", "fighter", dex: 16, hp: 20, equipment: ["sword"]);
        hero.Tracks["hp"].Current = 12m;
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campDef, [hero], seed: 44));
        runner.Begin(DeterministicRandom.Shared);
        runner.State.Inventory.Add(ItemCopy.Default(rules.Find(DefinitionTypes.Item, "multi_scroll", out _)!));
        runner.State.Inventory.Add(ItemCopy.Default(rules.Find(DefinitionTypes.Item, "twin_staff", out _)!));

        // 4A. Using multi-spell scroll without --spell refuses and lists available spells
        IReadOnlyList<PlayFact> refuseFacts = runner.Execute("use 1 multi_scroll", DeterministicRandom.Shared);
        RefusedFact refused = Assert.Single(refuseFacts.OfType<RefusedFact>());
        Assert.Contains("--spell", refused.Reason, StringComparison.Ordinal);
        Assert.Contains("spark", refused.Reason, StringComparison.Ordinal);

        // Cast spark from scroll -> heals Elara (+3 HP -> 15), erases ONLY spark, keeps ward!
        IReadOnlyList<PlayFact> sparkFacts = runner.Execute("use 1 multi_scroll 1 --spell spark", DeterministicRandom.Shared);
        Assert.DoesNotContain(sparkFacts, f => f is RefusedFact);
        Assert.Equal(15m, runner.State.Party[0].Tracks["hp"].Current);
        ItemCopy scrollAfterFirst = runner.State.Inventory.Copies.Single(c => c.Item.Id == "multi_scroll");
        Assert.Equal(["parity-rules:ward"], scrollAfterFirst.InscribedSpells);

        // Save and reload: remaining spell list on scroll persists!
        string saveJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadProblems = [];
        CampaignState restored = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "scroll-save", set, loadProblems)!;
        Assert.Empty(loadProblems);
        ItemCopy restoredScroll = restored.Inventory.Copies.Single(c => c.Item.Id == "multi_scroll");
        Assert.Equal(["parity-rules:ward"], restoredScroll.InscribedSpells);

        // Cast remaining spell (ward) without --spell (now unambiguous!) -> applies blessed & consumes scroll!
        CampaignRunner resumed = new(rules, restored);
        IReadOnlyList<PlayFact> wardFacts = resumed.Execute("use 1 multi_scroll 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(wardFacts, f => f is RefusedFact);
        Assert.Contains(resumed.State.Party[0].Conditions, c => c.Id == "blessed");
        Assert.DoesNotContain(resumed.State.Inventory.Copies, c => c.Item.Id == "multi_scroll");

        // 4B. Charged multi-spell staff (4 charges, 2 per cast, consume_spell: false) keeps both spells selectable
        IReadOnlyList<PlayFact> staff1 = resumed.Execute("use 1 twin_staff 1 --spell spark", DeterministicRandom.Shared);
        Assert.DoesNotContain(staff1, f => f is RefusedFact);
        ItemCopy staffAfter1 = resumed.State.Inventory.Copies.Single(c => c.Item.Id == "twin_staff");
        Assert.Equal(2, staffAfter1.Charges);
        Assert.Equal(2, staffAfter1.ResolvedDeviceSpells(rules).Count);

        // 4C. In-combat multi-spell scroll enumerates one distinct choice per spell and erases only the cast one
        Character caster = MakePartyChar(rules, "Mira", "fighter", dex: 18, hp: 20, equipment: ["sword"]);
        caster.Pack.Add(ItemCopy.Default(rules.Find(DefinitionTypes.Item, "multi_scroll", out _)!));
        Character gob = CharacterMaker.Make(rules, rules.Find(DefinitionTypes.Character, "goblin", out _)!, "Gob", new Evaluator(rules, null));
        Combatant cCaster = Combatant.FromCharacter(rules, caster);
        Combatant cGob = Combatant.FromCharacter(rules, gob);
        cCaster.Controller = CombatControlMode.Manual;
        cGob.Controller = CombatControlMode.Manual;
        CombatRunner cRunner = CombatRunner.Create(rules, rules.Find(DefinitionTypes.Combat, "standard", out _)!, [new CombatSide("Party", [cCaster]), new CombatSide("Gobs", [cGob])], new DiceRoller(DeterministicRandom.Shared, 45, "scroll-combat"));
        cCaster.Creature.Position = new Cell(1, 1);
        cGob.Creature.Position = new Cell(3, 1);
        CombatObservation cObs = cRunner.Start(3);
        List<CombatActionChoice> scrollChoices = cObs.PendingDecision!.Actions.Where(a => a.ItemId == "parity-rules:multi_scroll").ToList();
        Assert.Equal(2, scrollChoices.Count);
        CombatActionChoice sparkChoice = scrollChoices.Single(a => a.SpellId == "parity-rules:spark");
        cObs = cRunner.Submit(new CombatCommand.UseAction(cCaster.Id, sparkChoice.Id, [cGob.Id], null)).Observation;
        Assert.Equal(6m, cGob.Creature.Track("hp").Current); // 10 - 4 = 6
        Assert.Equal(["parity-rules:ward"], caster.Pack.Copies.Single().InscribedSpells);
    }

    // -------------------------------------------------------------------------
    // SLICE 5: Fixed-fee service pricing, service_currency, ShopIdentify hooks, & appraise
    // -------------------------------------------------------------------------
    [Fact]
    public void Slice5_FixedFeeShopServicesServiceCurrencyAndAppraiseWorkEndToEnd()
    {
        using TempModules scratch = new();
        WriteBaseRuleset(scratch);
        string campDir = WriteMinimalCampaign(scratch, "shop-camp", "parity-rules", extraEvents: """
            {
              "type": "event",
              "id": "bazaar",
              "kind": "shop",
              "text": "Welcome to the Bazaar.",
              "items": [ { "item": "parity-rules:sword" } ],
              "identify_cost": "100",
              "uncurse_cost": "250",
              "repair_cost": "max(20, item.cost * 0.1)",
              "service_currency": "parity-rules:gold"
            }
            """, introEvent: "bazaar");

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition campDef = rules.Find(DefinitionTypes.Campaign, "main", out _)!;

        Character hero = MakePartyChar(rules, "Talia", "fighter", dex: 12, hp: 20, equipment: []);
        hero.Balances["gold"] = 500m;
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campDef, [hero], seed: 55));
        ItemCopy mystery = ItemCopy.Default(rules.Find(DefinitionTypes.Item, "mystery_blade", out _)!, identified: false);
        runner.State.Inventory.Add(mystery);
        IReadOnlyList<PlayFact> openFacts = runner.Begin(DeterministicRandom.Shared);
        ShopFact snap = Assert.Single(openFacts.OfType<ShopFact>());
        Assert.True(snap.CanIdentify);
        Assert.True(snap.CanUncurse);
        Assert.True(snap.CanRepair);

        // Appraise CLI command reports sell + fixed identify (100), uncurse (250), repair (max(20, 400*0.1)=40)
        IReadOnlyList<PlayFact> appraiseFacts = runner.Execute("appraise 1", DeterministicRandom.Shared);
        AppraiseFact appraiseFact = Assert.Single(appraiseFacts.OfType<AppraiseFact>());
        ShopOffer quote = Assert.Single(appraiseFact.Quotes);
        Assert.Equal(100m, quote.IdentifyPrice);
        Assert.Equal(250m, quote.UncursePrice);
        Assert.Equal(40m, quote.RepairPrice);
        Assert.Equal("parity-rules:gold", quote.ServiceCurrency?.QualifiedId);

        // Shop projection slice also carries identifyPrice, uncursePrice, repairPrice, serviceCurrency
        System.Text.Json.Nodes.JsonNode? shopSlice = rules.Domains.Slices
            .Single(s => s.Key == "shop")
            .Project(new CampaignContext(runner, null, []));
        Assert.NotNull(shopSlice);
        System.Text.Json.Nodes.JsonNode carriedItem = shopSlice!["carried"]![0]!;
        Assert.Equal(100m, carriedItem["identifyPrice"]!.GetValue<decimal>());
        Assert.Equal(250m, carriedItem["uncursePrice"]!.GetValue<decimal>());
        Assert.Equal(40m, carriedItem["repairPrice"]!.GetValue<decimal>());
        Assert.Equal("parity-rules:gold", carriedItem["serviceCurrency"]!.GetValue<string>());

        // Identify via fixed fee (100 gp), then uncurse (250 gp), then repair (40 gp) -> 500 - 390 = 110 gp left!
        Assert.DoesNotContain(runner.Execute("identify 1", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal(400m, runner.State.Party[0].Balances["gold"]);
        Assert.True(runner.State.Inventory.Copies.Single().Identified);

        Assert.DoesNotContain(runner.Execute("uncurse 1", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal(150m, runner.State.Party[0].Balances["gold"]);
        Assert.False(runner.State.Inventory.Copies.Single().Cursed);

        Assert.DoesNotContain(runner.Execute("repair 1", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal(110m, runner.State.Party[0].Balances["gold"]);
        Assert.False(runner.State.Inventory.Copies.Single().State["broken"].Boolean);
    }

    // -------------------------------------------------------------------------
    // SLICE 6: Dynamic encounter expressions/guards, solo/mirror/non-lethal duels, XP bug fix, parameterized loot & container loot_table
    // -------------------------------------------------------------------------
    [Fact]
    public void Slice6_DynamicEncounters_SoloNonLethalMirrorDuels_XpAlignment_AndLootTables()
    {
        using TempModules scratch = new();
        WriteBaseRuleset(scratch);
        string campDir = WriteMinimalCampaign(scratch, "duel-camp", "parity-rules", extraVars: """
            { "type": "variable", "id": "threat", "scope": "campaign", "value_type": "number", "initial": "3" },
            { "type": "variable", "id": "boss_here", "scope": "campaign", "value_type": "boolean", "initial": "false" }
            """, extraEvents: """
            {
              "type": "loot-table",
              "id": "custom_hoard",
              "name": "Custom Hoard",
              "currency": "parity-rules:gold",
              "amount": "25",
              "rolls": "1",
              "entries": [
                {
                  "item": "parity-rules:sword",
                  "weight": 100,
                  "name": "Runed Blade",
                  "cost": 150,
                  "state": { "bonus": "2" },
                  "props": { "engraved": true }
                }
              ]
            },
            {
              "type": "character",
              "id": "tiny_gob",
              "name": "Tiny Goblin",
              "stats": { "str": "10", "dex": "10", "int": "8", "hp_max": "3" },
              "vitals": { "tracks": { "hp": { "current": 3, "max": 3 } } },
              "combat": {
                "xp": 50,
                "actions": [
                  { "action": "parity-rules:slash", "damage": "1" },
                  { "action": "parity-rules:step_move" }
                ]
              }
            },
            {
              "type": "encounter",
              "id": "scaled_pack",
              "name": "Scaled Pack",
              "members": [
                { "character": "tiny_gob", "count": "campaign.var.threat" },
                { "character": "parity-rules:ogre_boss", "count": "1", "when": "campaign.var.boss_here" }
              ]
            },
            {
              "type": "event",
              "id": "solo_xp_fight",
              "kind": "combat",
              "encounter": "scaled_pack",
              "member": 2,
              "on_win": "after_duel"
            },
            {
              "type": "event",
              "id": "mirror_spar",
              "kind": "combat",
              "member": 1,
              "mirror": true,
              "non_lethal": true,
              "on_lose": "spar_lost"
            },
            { "type": "event", "id": "after_duel", "kind": "text", "text": "Solo victor!" },
            { "type": "event", "id": "spar_lost", "kind": "text", "text": "You dust yourself off." }
            """, extraAreaObjects: """
            {
              "id": "hoard_chest",
              "name": "Hoard Chest",
              "at": [0, 0],
              "container": { "spaces": 8 },
              "loot_table": "custom_hoard"
            }
            """);

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition campDef = rules.Find(DefinitionTypes.Campaign, "main", out _)!;

        // 6A. Dynamic encounter count reads campaign.var.threat (= 3) and skips boss_here (= false)
        Character p1 = MakePartyChar(rules, "Kael", "fighter", dex: 10, hp: 30, equipment: ["sword"]);
        Character p2 = MakePartyChar(rules, "Rina", "fighter", dex: 18, hp: 60, equipment: ["sword"]);
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campDef, [p1, p2], seed: 66))
        {
            DefaultCombatControl = CombatControlMode.Manual,
        };
        runner.Begin(DeterministicRandom.Shared);

        // Inspect area.object with loot_table: deterministically populated parameterized item + gold!
        var chest = runner.AreaObjects.ContainerOf(runner.State.Area, "hoard_chest");
        Assert.NotNull(chest);
        ItemCopy chestBlade = Assert.Single(chest!.Value.Contents);
        Assert.Equal("Runed Blade", chestBlade.DisplayName);
        Assert.Equal(150m, chestBlade.UnitCost);
        Assert.Equal(2m, chestBlade.State["bonus"].Number);
        Assert.True(chestBlade.Props["engraved"].Boolean);
        Assert.Equal(25m, runner.State.Features.ObjectStates[$"{runner.State.Area.QualifiedId}@hoard_chest"].Balances!["gold"]);

        // 6B. Solo duel for member 2 against scaled_pack (3 tiny goblins, 0 ogre_boss):
        // Verifies member subsetting + XP bug fix (XP goes strictly to member 2, NOT member 1!)
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "duel-camp:solo_xp_fight", out _)!, DeterministicRandom.Shared);
        CombatObservation soloObs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Single(soloObs.Combatants, c => c.Side == 0);
        Assert.Equal(runner.State.Party[1].Id, soloObs.Combatants.Single(c => c.Side == 0).Id);
        Assert.Equal(3, soloObs.Combatants.Count(c => c.Side == 1)); // threat = 3, boss_here = false!

        // Let Rina defeat all 3 tiny goblins automatically
        runner.Fights.SetCombatController(runner.State.Party[1].Id, CombatControlMode.Automatic, DeterministicRandom.Shared);
        Assert.Null(runner.Fights.ObserveCombat(DeterministicRandom.Shared));
        Assert.Equal(0m, runner.State.Party[0].Experience);   // Member 1 sat out -> 0 XP
        Assert.Equal(150m, runner.State.Party[1].Experience); // Member 2 slew 3x50 = 150 XP!

        // 6C. Mirror non-lethal duel: weaken Kael to 1 HP so Kael (Mirror) wins; Kael is restored to >= 1 HP and campaign does NOT end!
        runner.State.Party[0].Tracks["hp"].Current = 1m;
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "duel-camp:mirror_spar", out _)!, DeterministicRandom.Shared);
        CombatObservation mObs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Single(mObs.Combatants, c => c.Side == 0);
        Assert.Single(mObs.Combatants, c => c.Side == 1);
        Assert.Equal("Kael (Mirror)", mObs.Combatants.Single(c => c.Side == 1).Name);

        // Give Kael (Mirror) the win by having Kael end turns until felled (or auto-fight)
        runner.Fights.SetCombatController(runner.State.Party[0].Id, CombatControlMode.Automatic, DeterministicRandom.Shared);
        Assert.False(runner.State.Ended);
        Assert.False(runner.State.Party[0].Durable.Dead);
        Assert.True(runner.State.Party[0].Tracks["hp"].Current >= 1m);
    }

    // -------------------------------------------------------------------------
    // SLICE 7: select_member, for_each_member (with mid-loop save/reload), Roots.Self, TargetMember
    // -------------------------------------------------------------------------
    [Fact]
    public void Slice7_SelectMember_ForEachMemberWithSaveReload_SelfGuards_AndTargetMemberOps()
    {
        using TempModules scratch = new();
        WriteBaseRuleset(scratch);
        string campDir = WriteMinimalCampaign(scratch, "loop-camp", "parity-rules", extraVars: """
            { "type": "variable", "id": "visited_count", "scope": "campaign", "value_type": "number", "initial": "0" },
            { "type": "variable", "id": "picked_class", "scope": "campaign", "value_type": "text", "initial": "''" }
            """, extraEvents: """
            {
              "type": "event",
              "id": "pick_best_int",
              "kind": "select_member",
              "mode": "best",
              "score": "self.int",
              "next": "record_class"
            },
            {
              "type": "event",
              "id": "record_class",
              "kind": "set",
              "variable": "picked_class",
              "value": "self.class",
              "next": "branch_on_self"
            },
            {
              "type": "event",
              "id": "branch_on_self",
              "kind": "branch",
              "branches": [
                { "when": "self.class == 'mage'", "next": "bless_selected" }
              ],
              "otherwise": "not_mage"
            },
            {
              "type": "event",
              "id": "bless_selected",
              "kind": "effect",
              "operations": [
                { "op": "apply_condition", "condition": "parity-rules:blessed", "member": "selected" }
              ]
            },
            { "type": "event", "id": "not_mage", "kind": "text", "text": "Not a mage." },
            {
              "type": "event",
              "id": "loop_all",
              "kind": "for_each_member",
              "body": "loop_menu",
              "restore_selected": true,
              "next": "loop_done"
            },
            {
              "type": "event",
              "id": "loop_menu",
              "kind": "menu",
              "text": "Bless this member?",
              "options": [
                { "label": "Yes (Mage)", "when": "self.class == 'mage'", "next": "loop_inc" },
                { "label": "Yes (Other)", "when": "self.class != 'mage'", "next": "loop_inc" },
                { "label": "Skip" }
              ]
            },
            {
              "type": "event",
              "id": "loop_inc",
              "kind": "set",
              "variable": "visited_count",
              "value": "campaign.var.visited_count + 1"
            },
            { "type": "event", "id": "loop_done", "kind": "text", "text": "Everyone processed." }
            """);

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition campDef = rules.Find(DefinitionTypes.Campaign, "main", out _)!;

        Character f = MakePartyChar(rules, "Bram", "fighter", dex: 12, hp: 20, equipment: ["sword"]);
        f.Attributes["int"] = 8;
        Character m = MakePartyChar(rules, "Vael", "mage", dex: 12, hp: 16, equipment: ["sword"]);
        m.Attributes["int"] = 18;
        Character c = MakePartyChar(rules, "Sera", "cleric", dex: 12, hp: 18, equipment: ["sword"]);
        c.Attributes["int"] = 12;

        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campDef, [f, m, c], seed: 77));
        runner.Begin(DeterministicRandom.Shared);

        // 7A. select_member (mode: "best", score: "self.int") picks Vael (slot 2), set reads self.class, branch reads self.class, effect applies blessed via member: "selected"
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "loop-camp:pick_best_int", out _)!, DeterministicRandom.Shared);
        Assert.Equal(2, runner.State.SelectedMember);
        Assert.Equal("mage", runner.State.Variables["picked_class"].Text);
        Assert.Contains(runner.State.Party[1].Conditions, cond => cond.Id == "blessed");
        Assert.DoesNotContain(runner.State.Party[0].Conditions, cond => cond.Id == "blessed");

        // 7B. for_each_member pauses at menu for member 1 (fighter), saves & reloads mid-loop, then finishes members 2 and 3 and restores SelectedMember = 2!
        IReadOnlyList<PlayFact> loopStartFacts = runner.RunEvent(rules.Find(DefinitionTypes.Event, "loop-camp:loop_all", out _)!, DeterministicRandom.Shared);
        Assert.Equal(1, runner.State.SelectedMember);
        MenuFact menu1 = Assert.Single(loopStartFacts.OfType<MenuFact>());
        Assert.Equal("Yes (Other)", menu1.Options[0].Label); // self.class != 'mage' for Bram!

        // Answer member 1 -> advances to member 2 (Vael, mage!)
        IReadOnlyList<PlayFact> step1 = runner.Execute("choose 1", DeterministicRandom.Shared);
        Assert.Equal(1m, runner.State.Variables["visited_count"].Number);
        Assert.Equal(2, runner.State.SelectedMember);
        MenuFact menu2 = Assert.Single(step1.OfType<MenuFact>());
        Assert.Equal("Yes (Mage)", menu2.Options[0].Label); // self.class == 'mage' for Vael!

        // Save and reload MID-LOOP!
        string midLoopSave = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadErrors = [];
        CampaignState reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(midLoopSave), "mid-loop", set, loadErrors)!;
        Assert.Empty(loadErrors);
        Assert.Single(reloadedState.MemberLoops);

        CampaignRunner resumed = new(rules, reloadedState);
        // Answer member 2 -> advances to member 3 (Sera, cleric)
        IReadOnlyList<PlayFact> step2 = resumed.Execute("choose 1", DeterministicRandom.Shared);
        Assert.Equal(2m, resumed.State.Variables["visited_count"].Number);
        Assert.Equal(3, resumed.State.SelectedMember);
        MenuFact menu3 = Assert.Single(step2.OfType<MenuFact>());
        Assert.Equal("Yes (Other)", menu3.Options[0].Label);

        // Answer member 3 -> finishes loop, runs loop_done, restores SelectedMember = 2!
        IReadOnlyList<PlayFact> step3 = resumed.Execute("choose 1", DeterministicRandom.Shared);
        Assert.Equal(3m, resumed.State.Variables["visited_count"].Number);
        Assert.Empty(resumed.State.MemberLoops);
        Assert.Equal(2, resumed.State.SelectedMember);
        Assert.Contains(step3, fact => fact is TextFact { Text: "Everyone processed." });
    }

    // -------------------------------------------------------------------------
    // SLICE 8: TS script surfaces (select_member, roll_loot, appraise_item, use_item --spell,
    // combat_surrender, combat.morale hook) + mid-combat delayed cast save/reload
    // -------------------------------------------------------------------------
    [Fact]
    public void Slice8_ScriptSurfaces_AndMidCombatDelayedCastSaveReload()
    {
        using TempModules scratch = new();
        WriteBaseRuleset(scratch);
        scratch.Module("script-art", "assets");
        string campDir = scratch.Manifest("script-camp", """
            {
              "format": 1,
              "id": "script-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Script Parity Camp",
              "requires": [
                { "id": "parity-rules", "version": "^0.1.0" },
                { "id": "script-art", "version": "^0.1.0" }
              ],
              "scripts": {
                "files": ["scripts/parity.ts"],
                "state": {
                  "last_sel": 0,
                  "last_sel_id": "",
                  "last_identify_price": 0,
                  "morale_calls": 0
                }
              },
              "provenance": "Test fixture."
            }
            """);

        scratch.Write("script-camp/scripts/parity.ts", """
            command("pick-two", () => {
              const target = party().members[1]!;
              op({ op: "select_member", member: target.id });
            });

            command("read-sel", () => {
              set("last_sel", read("campaign.selected_member") as number);
              set("last_sel_id", read("campaign.selected_member_id") as string);
            });

            command("drop-hoard", () => {
              op({ op: "roll_loot", table: "script-camp:tiny_hoard", to: "party" });
            });

            addCommandForm("appraise", {
              syntax: "appraise check",
              description: "Test appraise_item inside shop gate.",
              gate: "shop",
              decide: (words) => words.length === 2 && words[1] === "check" ? "take" : "pass",
              run: () => {
                const items = slice("pack").items;
                if (items.length > 0) {
                  const quote = appraise_item(items[0]!.place);
                  if (quote && quote.identify_price !== null) {
                    set("last_identify_price", quote.identify_price);
                  }
                }
              },
            });

            command("cast-scroll-spell", () => {
              const m = party().members[0]!;
              op({ op: "use_item", member: m.id, item: "parity-rules:multi_scroll", spell: "parity-rules:spark", target: m.id });
            });

            hook("combat.morale", (q, state) => {
              set("morale_calls", state.morale_calls + 1);
              return q.side === 1 ? "surrender" : null;
            });
            """);

        scratch.Write("script-camp/area.json", """
            {
              "type": "area",
              "id": "hall",
              "name": "Hall",
              "map": [
                "+--+--+",
                "|     |",
                "+--+--+"
              ],
              "entries": { "start": { "at": [0, 0], "facing": "east" } }
            }
            """);

        scratch.Write("script-camp/campaign.json", """
            {
              "type": "campaign",
              "id": "main",
              "name": "Script Parity",
              "start": { "area": "hall", "entry": "start" },
              "party": { "min": 1, "max": 4 },
              "intro": "intro"
            }
            """);

        scratch.Write("script-camp/events.json", """
            [
              { "type": "event", "id": "intro", "kind": "text", "text": "Ready." },
              {
                "type": "loot-table",
                "id": "tiny_hoard",
                "name": "Tiny Hoard",
                "currency": "parity-rules:gold",
                "amount": "33",
                "rolls": "1",
                "entries": [ { "item": "parity-rules:sword", "weight": 1, "name": "Scripted Blade", "cost": 77 } ]
              },
              {
                "type": "event",
                "id": "bazaar",
                "kind": "shop",
                "text": "Shop.",
                "items": [ { "item": "parity-rules:sword" } ],
                "identify_cost": "85",
                "service_currency": "parity-rules:gold"
              },
              {
                "type": "encounter",
                "id": "one_gob",
                "name": "One Goblin",
                "members": [ { "character": "parity-rules:goblin", "count": "1" } ]
              },
              {
                "type": "event",
                "id": "morale_fight",
                "kind": "combat",
                "encounter": "one_gob",
                "on_surrender": "hook_surrendered"
              },
              { "type": "event", "id": "hook_surrendered", "kind": "text", "text": "Hook forced surrender!" }
            ]
            """);

        using (StringWriter valOut = new())
        {
            int code = RustyTales.Cli.TalesCli.Run(["module", "validate", campDir], valOut, scratch.Root);
            Assert.True(code == RustyTales.Cli.TalesCli.Ok, $"tales module validate script-camp failed:\n{valOut}");
        }

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition campDef = rules.Find(DefinitionTypes.Campaign, "main", out _)!;

        Character p1 = MakePartyChar(rules, "Ada", "fighter", dex: 16, hp: 20, equipment: ["sword"]);
        p1.Tracks["hp"].Current = 10m;
        Character p2 = MakePartyChar(rules, "Bram", "mage", dex: 12, hp: 18, equipment: ["sword"]);
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campDef, [p1, p2], seed: 88));
        runner.Begin(DeterministicRandom.Shared);

        System.Text.Json.Nodes.JsonObject ScriptState() => rules.Domains.Slices
            .Single(s => s.Key == "scripts")
            .Project(new CampaignContext(runner, null, []))!
            .AsObject()["script-camp"]!
            .AsObject();

        // 8A. select_member script op + campaign.selected_member / selected_member_id reads
        runner.Execute("pick-two", DeterministicRandom.Shared);
        runner.Execute("read-sel", DeterministicRandom.Shared);
        Assert.Equal(2, runner.State.SelectedMember);
        Assert.Equal(2m, ScriptState()["last_sel"]!.GetValue<decimal>());
        Assert.Equal(runner.State.Party[1].Id, ScriptState()["last_sel_id"]!.GetValue<string>());

        // 8B. roll_loot script op awards currency + parameterized item copy
        runner.Execute("drop-hoard", DeterministicRandom.Shared);
        Assert.Equal(33m, runner.State.Party.Sum(m => m.Balances.GetValueOrDefault("gold")));
        Assert.Contains(runner.State.Inventory.Copies, c => c.DisplayName == "Scripted Blade" && c.UnitCost == 77m);

        // 8C. appraise_item(place) script query inside an open shop
        while (runner.State.Inventory.Copies.Any())
        {
            runner.State.Inventory.RemoveAt(0);
        }

        runner.State.Inventory.Add(ItemCopy.Default(rules.Find(DefinitionTypes.Item, "mystery_blade", out _)!, identified: false));
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "script-camp:bazaar", out _)!, DeterministicRandom.Shared);
        runner.Execute("appraise check", DeterministicRandom.Shared);
        Assert.Equal(85m, ScriptState()["last_identify_price"]!.GetValue<decimal>());
        runner.Execute("leave", DeterministicRandom.Shared);

        // 8D. use_item script op with spell parameter on multi_scroll
        while (runner.State.Inventory.Copies.Any())
        {
            runner.State.Inventory.RemoveAt(0);
        }

        runner.State.Inventory.Add(ItemCopy.Default(rules.Find(DefinitionTypes.Item, "multi_scroll", out _)!));
        runner.Execute("cast-scroll-spell", DeterministicRandom.Shared);
        Assert.Equal(13m, runner.State.Party[0].Tracks["hp"].Current);
        Assert.Equal(["parity-rules:ward"], runner.State.Inventory.Copies.Single().InscribedSpells);

        // 8E. combat.morale hook overrides side 1 to surrender immediately at round 1 start
        IReadOnlyList<PlayFact> mFacts = runner.RunEvent(rules.Find(DefinitionTypes.Event, "script-camp:morale_fight", out _)!, DeterministicRandom.Shared);
        Assert.Contains(mFacts, f => f is FightFact { Outcome: FightOutcome.Surrendered, SurrenderedSide: 1 });
        Assert.Contains(mFacts, f => f is TextFact { Text: "Hook forced surrender!" });

        // 8F. Mid-combat delayed cast persists across CombatRunner.Capture / CombatRunner.Restore!
        Definition combatDef = rules.Find(DefinitionTypes.Combat, "standard", out _)!;
        Character slowMage = MakePartyChar(rules, "Vael", "mage", dex: 16, hp: 20, equipment: ["sword"]);
        Character waiter = MakePartyChar(rules, "Bram", "fighter", dex: 14, hp: 20, equipment: ["sword"]);
        Character slowOgre = CharacterMaker.Make(rules, rules.Find(DefinitionTypes.Character, "ogre_boss", out _)!, "SlowOgre", new Evaluator(rules, null));
        Combatant cM = Combatant.FromCharacter(rules, slowMage);
        Combatant cW = Combatant.FromCharacter(rules, waiter);
        Combatant cO = Combatant.FromCharacter(rules, slowOgre);
        cM.Controller = CombatControlMode.Manual;
        cW.Controller = CombatControlMode.Manual;
        cO.Controller = CombatControlMode.Manual;
        CombatRunner cr = CombatRunner.Create(rules, combatDef, [new CombatSide("Party", [cM, cW]), new CombatSide("Ogre", [cO])], new DiceRoller(DeterministicRandom.Shared, 89, "cast-save"));
        cM.Creature.Position = new Cell(1, 1);
        cW.Creature.Position = new Cell(1, 2);
        cO.Creature.Position = new Cell(4, 1);
        CombatObservation o1 = cr.Start(3);
        CombatActionChoice slowZap = o1.PendingDecision!.Actions.Single(a => a.ActionId == "parity-rules:slow_zap");
        CombatObservation o2 = cr.Submit(new CombatCommand.UseAction(cM.Id, slowZap.Id, [cO.Id], null)).Observation;
        Assert.Equal(cW.Id, o2.ActiveActorId);
        Assert.Equal(40m, cO.Creature.Track("hp").Current); // delayed, not resolved yet!

        // Snapshot and restore mid-cast -> when Bram ends turn, delayed slow_zap lands before SlowOgre (dex 6)!
        CombatContinuationState savedCombat = cr.Capture();
        CombatRunner restoredCr = CombatRunner.Restore(
            rules,
            combatDef,
            [new CombatSide("Party", [cM, cW]), new CombatSide("Ogre", [cO])],
            new DiceRoller(DeterministicRandom.Shared, 89, savedCombat.RandomScope!, savedCombat.NextRandomKey),
            savedCombat);
        CombatObservation o3 = restoredCr.Submit(new CombatCommand.EndTurn(cW.Id)).Observation;
        CombatantObservation ogreAfter = o3.Combatants.Single(c => c.Id == cO.Id);
        Assert.Equal(33m, ogreAfter.Tracks["hp"]); // 40 - 7 = 33 after reload!
    }

    // -------------------------------------------------------------------------
    // REVIEW ROUND 1 REGRESSIONS (R13370-1 through R13370-8)
    // -------------------------------------------------------------------------
    [Fact]
    public void ReviewRound1Regressions_AllEightFindingsCovered()
    {
        using TempModules scratch = new();
        scratch.Module("rev-art", "assets");
        string rulesDir = scratch.Manifest("rev-rules", """
            {
              "format": 1,
              "id": "rev-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Review Regression Rules",
              "requires": [],
              "provenance": "Test fixture."
            }
            """);

        scratch.Write("rev-rules/defs.json", """
            [
              { "type": "attribute", "id": "dex", "name": "Dexterity", "min": 1, "max": 30, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "track", "id": "mp", "name": "MP", "max": "10", "min": 0 },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "item_state", "id": "loaded", "value_type": "boolean", "initial": "true" },
              { "type": "slot", "id": "weapon", "name": "Weapon", "kinds": ["ranged", "weapon"] },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "xp", "name": "XP", "kind": "experience", "experience": "class" },
              {
                "type": "item",
                "id": "arbalest",
                "name": "Arbalest",
                "kind": "ranged",
                "cost": 50,
                "currency": "gold",
                "weight": 5,
                "state": { "loaded": "true" },
                "parameters": { "damage": "6" },
                "ammo": { "loaded_state": "loaded", "per_shot": 1 }
              },
              {
                "type": "item",
                "id": "bolt",
                "name": "Bolt",
                "kind": "ammunition",
                "tags": ["bolt"],
                "cost": 1,
                "currency": "gold",
                "weight": 0.1,
                "stackable": true,
                "max_stack": 20,
                "initial_count": 5
              },
              {
                "type": "action",
                "id": "fire_arbalest",
                "name": "Fire",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "8",
                "parameters": ["damage"],
                "always": [ { "op": "damage", "amount": "use.damage" } ]
              },
              {
                "type": "action",
                "id": "reload_arbalest",
                "name": "Reload",
                "cost": { "action": 1 },
                "target": "self",
                "available": "not item.state.loaded",
                "ammo": { "item": "bolt", "per_shot": 1 },
                "always": [
                  { "op": "set_item_state", "slot": "weapon", "state": "loaded", "value": "true", "to": "self" }
                ]
              },
              {
                "type": "action",
                "id": "delayed_capped_blast",
                "name": "Capped Delayed Blast",
                "cost": { "action": 1 },
                "delay": "4",
                "max_targets": "1",
                "target": "enemy",
                "range": "8",
                "area": { "shape": "radius", "size": "2", "origin": "cell", "hits": "enemies", "blocked_by_walls": false },
                "always": [ { "op": "damage", "amount": "5" } ]
              },
              {
                "type": "action",
                "id": "delayed_pick_bolt",
                "name": "Delayed Pick Bolt",
                "cost": { "action": 1 },
                "delay": "4",
                "max_targets": "1",
                "target": "enemy",
                "range": "8",
                "always": [ { "op": "damage", "amount": "5" } ]
              },
              {
                "type": "action",
                "id": "self_nova",
                "name": "Self Nova",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "8",
                "area": { "shape": "radius", "size": "1", "origin": "self", "hits": "enemies", "blocked_by_walls": true },
                "always": [ { "op": "damage", "amount": "4" } ]
              },
              {
                "type": "action",
                "id": "instant_cell_blast",
                "name": "Cell Blast",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "8",
                "area": { "shape": "radius", "size": "1", "origin": "cell", "hits": "enemies", "blocked_by_walls": false },
                "always": [ { "op": "damage", "amount": "6" } ]
              },
              {
                "type": "action",
                "id": "spell_bolt",
                "name": "Spell Bolt",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "8",
                "parameters": ["damage"],
                "always": [ { "op": "damage", "amount": "use.damage" } ]
              },
              {
                "type": "action",
                "id": "death_touch",
                "name": "Death Touch",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "8",
                "always": [ { "op": "kill" } ]
              },
              {
                "type": "action",
                "id": "poke",
                "name": "Poke",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "8",
                "always": [ { "op": "damage", "amount": "2" } ]
              },
              {
                "type": "spell",
                "id": "slow_fire",
                "name": "Slow Fire",
                "lists": { "mage": 1 },
                "range": "8",
                "duration": "Instant",
                "area": "1 foe",
                "casting_time": "3 segments",
                "casting_delay": "3",
                "cost": { "mp": "4" },
                "effect": { "action": "spell_bolt", "damage": "6" },
                "description": "Delayed spell with MP + prepared cost."
              },
              {
                "type": "spell",
                "id": "quick_fire",
                "name": "Quick Fire",
                "lists": { "mage": 1 },
                "range": "8",
                "duration": "Instant",
                "area": "1 foe",
                "casting_time": "1 segment",
                "casting_delay": "1",
                "cost": { "mp": "1" },
                "effect": { "action": "spell_bolt", "damage": "3" },
                "description": "Faster delayed spell."
              },
              {
                "type": "class",
                "id": "marksman",
                "name": "Marksman",
                "levels": [ { "xp": 0, "hp": "20" } ],
                "actions": [
                  { "action": "fire_arbalest", "from_item": "ranged" },
                  { "action": "reload_arbalest", "from_item": "ranged" }
                ]
              },
              {
                "type": "class",
                "id": "mage",
                "name": "Mage",
                "prepares_spells": true,
                "spell_slots": [[1]],
                "levels": [ { "xp": 0, "hp": "20" } ],
                "actions": [
                  { "action": "delayed_capped_blast" },
                  { "action": "delayed_pick_bolt" },
                  { "action": "self_nova" },
                  { "action": "instant_cell_blast" },
                  { "action": "poke" }
                ]
              },
              {
                "type": "character",
                "id": "dummy",
                "name": "Dummy",
                "stats": { "dex": "5" },
                "vitals": { "tracks": { "hp": { "current": 30, "max": 30 } } },
                "combat": { "xp": 10, "actions": [ { "action": "poke" } ] }
              },
              {
                "type": "character",
                "id": "reaper",
                "name": "Reaper",
                "stats": { "dex": "25" },
                "vitals": { "tracks": { "hp": { "current": 30, "max": 30 } } },
                "combat": { "xp": 10, "actions": [ { "action": "death_touch" } ] }
              },
              {
                "type": "combat",
                "id": "legacy_no_surrender",
                "name": "Legacy",
                "initiative": "self.dex",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "round",
                "round_seconds": 60,
                "budget": [ { "id": "action", "per_turn": 1 } ],
                "track": "hp",
                "defeated": "self.hp <= 0",
                "dead": "self.hp <= -10",
                "field": {
                  "width": 8,
                  "height": 5,
                  "terrain": { "#": { "name": "Wall", "passable": false, "blocks_sight": true } }
                }
              },
              {
                "type": "combat",
                "id": "slots_combat",
                "name": "Action Slots",
                "initiative": "self.dex",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "round",
                "round_seconds": 60,
                "schedule": { "mode": "action_slots", "ticks_per_round": 10, "direction": "ascending" },
                "budget": [ { "id": "action", "per_turn": 1 } ],
                "track": "hp",
                "defeated": "self.hp <= 0",
                "dead": "self.hp <= -10",
                "field": { "width": 8, "height": 5 }
              },
              {
                "type": "combat",
                "id": "simul_combat",
                "name": "Simultaneous",
                "initiative": "self.dex",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "round",
                "round_seconds": 60,
                "turns": "simultaneous",
                "budget": [ { "id": "action", "per_turn": 1 } ],
                "track": "hp",
                "defeated": "self.hp <= 0",
                "dead": "self.hp <= -10",
                "field": { "width": 8, "height": 5 }
              }
            ]
            """);

        string campDir = scratch.Manifest("rev-camp", """
            {
              "format": 1,
              "id": "rev-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Review Camp",
              "requires": [
                { "id": "rev-rules", "version": "^0.1.0" },
                { "id": "rev-art", "version": "^0.1.0" }
              ],
              "scripts": { "files": ["scripts/ai.ts"] },
              "provenance": "Test fixture."
            }
            """);

        scratch.Write("rev-camp/scripts/ai.ts", """
            hook("combat.choose_action", (q) => {
              if (q.side === 1 && q.actor_name === "SimulFoe") {
                const poke = q.actions.find(a => a.action_id === "rev-rules:poke");
                if (poke && poke.targets.length > 0) {
                  return { action: poke.id, targets: [poke.targets[0]!.id] };
                }
              }
              return null;
            });
            """);

        scratch.Write("rev-camp/world.json", """
            [
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "encounter",
                "id": "reaper_duel",
                "name": "Reaper Duel",
                "members": [ { "character": "rev-rules:reaper", "count": "1" } ]
              },
              {
                "type": "event",
                "id": "nonlethal_kill_duel",
                "kind": "combat",
                "combat": "rev-rules:legacy_no_surrender",
                "encounter": "reaper_duel",
                "member": 1,
                "non_lethal": true,
                "on_lose": "duel_lost"
              },
              { "type": "event", "id": "duel_lost", "kind": "text", "text": "You yield the spar." },
              {
                "type": "campaign",
                "id": "main",
                "name": "Review Camp",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4, "fallen": "left" },
                "intro": "duel_lost"
              }
            ]
            """);

        using (StringWriter valOut = new())
        {
            int code = RustyTales.Cli.TalesCli.Run(["module", "validate", campDir], valOut, scratch.Root);
            Assert.True(code == RustyTales.Cli.TalesCli.Ok, $"rev-camp validate failed:\n{valOut}");
        }

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition legacyCombat = rules.Find(DefinitionTypes.Combat, "rev-rules:legacy_no_surrender", out _)!;
        Definition slotsCombat = rules.Find(DefinitionTypes.Combat, "rev-rules:slots_combat", out _)!;
        Definition simulCombat = rules.Find(DefinitionTypes.Combat, "rev-rules:simul_combat", out _)!;

        Character MakeRevChar(string name, string clsId, int dex)
        {
            Character c = new() { Name = name, Modules = [], Race = rules.Find(DefinitionTypes.Race, "human", out _) };
            c.Levels.Add(new LevelTaken(rules.Find(DefinitionTypes.Class, clsId, out _)!, 20, []));
            c.Attributes["dex"] = dex;
            c.Tracks["hp"] = new TrackValue { Current = 20m, Max = 20m };
            c.Tracks["mp"] = new TrackValue { Current = 10m, Max = 10m };
            return c;
        }

        // R13370-1: loaded_state blocks firing even with 5 reserve bolts until Reload sets loaded=true!
        Character xbowHero = MakeRevChar("Marks", "marksman", dex: 20);
        xbowHero.Equipment.Add(ItemCopy.Default(rules.Find(DefinitionTypes.Item, "arbalest", out _)!));
        xbowHero.Pack.Add(ItemCopy.Default(rules.Find(DefinitionTypes.Item, "bolt", out _)!)); // 5 reserve bolts
        Character d1 = CharacterMaker.Make(rules, rules.Find(DefinitionTypes.Character, "dummy", out _)!, "D1", new Evaluator(rules, null));
        Combatant cMarks = Combatant.FromCharacter(rules, xbowHero);
        Combatant cD1 = Combatant.FromCharacter(rules, d1);
        cMarks.Controller = CombatControlMode.Manual;
        cD1.Controller = CombatControlMode.Manual;
        CombatRunner r1 = CombatRunner.Create(rules, legacyCombat, [new CombatSide("P", [cMarks]), new CombatSide("E", [cD1])], new DiceRoller(DeterministicRandom.Shared, 1, "r1"));
        cMarks.Creature.Position = new Cell(1, 1);
        cD1.Creature.Position = new Cell(4, 1);
        CombatObservation oR1 = r1.Start(5);
        CombatActionChoice fire = oR1.PendingDecision!.Actions.Single(a => a.ActionId == "rev-rules:fire_arbalest");
        oR1 = r1.Submit(new CombatCommand.UseAction(cMarks.Id, fire.Id, [cD1.Id])).Observation;
        Assert.False(xbowHero.Equipment.Copies.Single().State["loaded"].Boolean);
        Assert.Equal(5, xbowHero.Pack.Copies.Single().Count); // reserve bolts untouched while firing chambered bolt
        oR1 = r1.Submit(new CombatCommand.EndTurn(cD1.Id)).Observation;
        // Unloaded weapon CANNOT fire even though 5 reserve bolts sit in pack!
        Assert.DoesNotContain(oR1.PendingDecision!.Actions, a => a.ActionId == "rev-rules:fire_arbalest");
        // Reload sets loaded=true and consumes 1 reserve bolt (5 -> 4)
        CombatActionChoice reload = oR1.PendingDecision!.Actions.Single(a => a.ActionId == "rev-rules:reload_arbalest");
        oR1 = r1.Submit(new CombatCommand.UseAction(cMarks.Id, reload.Id, [cMarks.Id])).Observation;
        Assert.True(xbowHero.Equipment.Copies.Single().State["loaded"].Boolean);
        Assert.Equal(4, xbowHero.Pack.Copies.Single().Count);
        oR1 = r1.Submit(new CombatCommand.EndTurn(cD1.Id)).Observation;
        Assert.Contains(oR1.PendingDecision!.Actions, a => a.ActionId == "rev-rules:fire_arbalest");

        // R13370-8: Legacy combat with no surrender config REFUSES voluntary side-0 surrender!
        CombatCommandResult refuseSur = r1.Submit(new CombatCommand.Surrender(0));
        Assert.False(refuseSur.Accepted);

        // R13370-2: Non-lethal duel with party.fallen="left" + bench member + op:"kill" keeps duelist in party!
        Character duelist = MakeRevChar("Duelist", "mage", dex: 5);
        Character bench = MakeRevChar("Bench", "mage", dex: 5);
        Definition campDef = rules.Find(DefinitionTypes.Campaign, "main", out _)!;
        CampaignRunner camp = new(rules, CampaignRunner.NewState(rules, campDef, [duelist, bench], seed: 2));
        camp.Begin(DeterministicRandom.Shared);
        camp.RunEvent(rules.Find(DefinitionTypes.Event, "rev-camp:nonlethal_kill_duel", out _)!, DeterministicRandom.Shared);
        Assert.Equal(2, camp.State.Party.Count); // Duelist was NOT removed by LeaveIfDead!
        Assert.False(camp.State.Party[0].Durable.Dead);
        Assert.True(camp.State.Party[0].Tracks["hp"].Current >= 1m);

        // R13370-3 & R13370-4: Delayed spell charges MP + prepared cast ONCE; delayed max_targets=1 caps AoE AND delays 2-step target pick!
        Character m1 = MakeRevChar("Mage1", "mage", dex: 20);
        Definition slowFire = rules.Find(DefinitionTypes.Spell, "rev-rules:slow_fire", out _)!;
        m1.Spells.Add(slowFire);
        m1.Prepared = [slowFire]; // Only ONE prepared cast!
        Character e1 = CharacterMaker.Make(rules, rules.Find(DefinitionTypes.Character, "dummy", out _)!, "E1", new Evaluator(rules, null));
        Character e2 = CharacterMaker.Make(rules, rules.Find(DefinitionTypes.Character, "dummy", out _)!, "E2", new Evaluator(rules, null));
        Combatant cM1 = Combatant.FromCharacter(rules, m1);
        Combatant cE1 = Combatant.FromCharacter(rules, e1);
        Combatant cE2 = Combatant.FromCharacter(rules, e2);
        cM1.Controller = CombatControlMode.Manual;
        cE1.Controller = CombatControlMode.Manual;
        cE2.Controller = CombatControlMode.Manual;
        CombatRunner r34 = CombatRunner.Create(rules, legacyCombat, [new CombatSide("P", [cM1]), new CombatSide("E", [cE1, cE2])], new DiceRoller(DeterministicRandom.Shared, 34, "r34"));
        cM1.Creature.Position = new Cell(1, 2);
        cE1.Creature.Position = new Cell(4, 2);
        cE2.Creature.Position = new Cell(5, 2);
        CombatObservation o34 = r34.Start(5);
        // R13370-6: Self-centered radius nova refuses --cell aimed at (4,2)
        CombatActionChoice selfNova = o34.PendingDecision!.Actions.Single(a => a.ActionId == "rev-rules:self_nova");
        Assert.False(r34.Submit(new CombatCommand.UseAction(cM1.Id, selfNova.Id, [], TargetCell: new Cell(4, 2))).Accepted);
        // Cast Slow Fire (MP 4, 1 prepared cast, delay 3) -> charged immediately, resolves when round ends, unavailable in Round 2!
        CombatActionChoice sfChoice = o34.PendingDecision!.Actions.Single(a => a.SpellId == "rev-rules:slow_fire");
        o34 = r34.Submit(new CombatCommand.UseAction(cM1.Id, sfChoice.Id, [cE1.Id])).Observation;
        Assert.Equal(6m, m1.Tracks["mp"].Current); // 10 - 4 = 6 paid once!
        Assert.Empty(m1.Prepared); // 1 prepared cast spent!
        // Lands at 20-3=17 before E1/E2 (dex 5), dealing 6 damage -> E1 at 24 HP!
        Assert.Equal(24m, cE1.Creature.Track("hp").Current);
        o34 = r34.Submit(new CombatCommand.EndTurn(cE1.Id)).Observation;
        o34 = r34.Submit(new CombatCommand.EndTurn(cE2.Id)).Observation;
        // Round 2: Slow Fire is NO LONGER available (cannot be cast twice!) and MP is still 6!
        Assert.DoesNotContain(o34.PendingDecision!.Actions, a => a.SpellId == "rev-rules:slow_fire");
        Assert.Equal(6m, m1.Tracks["mp"].Current);

        // Round 2: Cast delayed_capped_blast (delay 4, max_targets 1, radius 2) at (4,2) covering BOTH E1 & E2 -> hits AT MOST ONE!
        decimal e1Before = cE1.Creature.Track("hp").Current!.Value;
        decimal e2Before = cE2.Creature.Track("hp").Current!.Value;
        CombatActionChoice capBlast = o34.PendingDecision!.Actions.Single(a => a.ActionId == "rev-rules:delayed_capped_blast");
        o34 = r34.Submit(new CombatCommand.UseAction(cM1.Id, capBlast.Id, [], TargetCell: new Cell(4, 2))).Observation;
        int hitCount = (cE1.Creature.Track("hp").Current < e1Before ? 1 : 0) + (cE2.Creature.Track("hp").Current < e2Before ? 1 : 0);
        Assert.Equal(1, hitCount);

        // Round 3: Manual two-step target selection on delayed_pick_bolt STILL delays!
        o34 = r34.Submit(new CombatCommand.EndTurn(cE1.Id)).Observation;
        o34 = r34.Submit(new CombatCommand.EndTurn(cE2.Id)).Observation;
        CombatActionChoice pickBolt = o34.PendingDecision!.Actions.Single(a => a.ActionId == "rev-rules:delayed_pick_bolt");
        CombatObservation pickStep = r34.Submit(new CombatCommand.UseAction(cM1.Id, pickBolt.Id, [])).Observation;
        Assert.Equal(CombatDecisionKind.Targets, pickStep.PendingDecision!.Kind);
        CombatObservation afterPick = r34.Submit(new CombatCommand.UseAction(cM1.Id, pickBolt.Id, [cE1.Id])).Observation;
        Assert.Contains(afterPick.Facts, f => f is CastStartedFact { ActionName: "Delayed Pick Bolt" });

        // R13370-5: action_slots reload preserves NextPendingCastSequence so two casters' delayed spells BOTH land!
        Character casterA = MakeRevChar("CasterA", "mage", dex: 18);
        Character casterB = MakeRevChar("CasterB", "mage", dex: 16);
        Definition quickFire = rules.Find(DefinitionTypes.Spell, "rev-rules:quick_fire", out _)!;
        casterA.Spells.Add(slowFire);
        casterA.Prepared = [slowFire];
        casterB.Spells.Add(quickFire);
        casterB.Prepared = [quickFire];
        Character targetDummy = CharacterMaker.Make(rules, rules.Find(DefinitionTypes.Character, "dummy", out _)!, "Target", new Evaluator(rules, null));
        Combatant cA = Combatant.FromCharacter(rules, casterA);
        Combatant cB = Combatant.FromCharacter(rules, casterB);
        Combatant cT = Combatant.FromCharacter(rules, targetDummy);
        cA.Controller = CombatControlMode.Manual;
        cB.Controller = CombatControlMode.Manual;
        cT.Controller = CombatControlMode.Manual;
        CombatRunner slotRunner = CombatRunner.Create(rules, slotsCombat, [new CombatSide("P", [cA, cB]), new CombatSide("E", [cT])], new DiceRoller(DeterministicRandom.Shared, 55, "slots-r5"));
        cA.Creature.Position = new Cell(1, 1);
        cB.Creature.Position = new Cell(1, 2);
        cT.Creature.Position = new Cell(4, 1);
        CombatObservation sObs = slotRunner.Start(3);
        // CasterA queues Slow Fire (delay 3)
        CombatActionChoice aSpell = sObs.PendingDecision!.Actions.Single(a => a.SpellId == "rev-rules:slow_fire");
        sObs = slotRunner.Submit(new CombatCommand.UseAction(cA.Id, aSpell.Id, [cT.Id])).Observation;
        Assert.Equal(cB.Id, sObs.ActiveActorId);
        // Save and reload BEFORE CasterB acts!
        CombatContinuationState snap = slotRunner.Capture();
        CombatRunner resumedSlots = CombatRunner.Restore(
            rules,
            slotsCombat,
            [new CombatSide("P", [cA, cB]), new CombatSide("E", [cT])],
            new DiceRoller(DeterministicRandom.Shared, 55, snap.RandomScope!, snap.NextRandomKey),
            snap);
        CombatObservation sObs2 = resumedSlots.Observe();
        CombatActionChoice bSpell = sObs2.PendingDecision!.Actions.Single(a => a.SpellId == "rev-rules:quick_fire");
        sObs2 = resumedSlots.Submit(new CombatCommand.UseAction(cB.Id, bSpell.Id, [cT.Id])).Observation;
        // Both Quick Fire (3 dmg) AND Slow Fire (6 dmg) must land -> Target HP = 30 - 9 = 21!
        while (sObs2.Phase == CombatPhase.AwaitingAction && sObs2.Round == 1)
        {
            sObs2 = resumedSlots.Submit(new CombatCommand.EndTurn(sObs2.ActiveActorId!)).Observation;
        }
        Assert.Equal(21m, cT.Creature.Track("hp").Current);

        // R13370-7: Simultaneous fight accepts --cell blast order AND queues scripted AI hook into plan (no planning-phase damage)!
        Character sHero = MakeRevChar("SimulHero", "mage", dex: 15);
        Character sFoe = CharacterMaker.Make(rules, rules.Find(DefinitionTypes.Character, "dummy", out _)!, "SimulFoe", new Evaluator(rules, null));
        Combatant cSH = Combatant.FromCharacter(rules, sHero);
        Combatant cSF = Combatant.FromCharacter(rules, sFoe);
        cSH.Controller = CombatControlMode.Manual;
        cSF.Controller = CombatControlMode.Automatic;
        CombatRunner simulRunner = CombatRunner.Create(rules, simulCombat, [new CombatSide("P", [cSH]), new CombatSide("E", [cSF])], new DiceRoller(DeterministicRandom.Shared, 77, "simul-r7"));
        simulRunner.HookContext = sink => new CampaignContext(camp, new DiceRoller(DeterministicRandom.Shared, 77, "simul-ctx"), sink);
        cSH.Creature.Position = new Cell(1, 2);
        cSF.Creature.Position = new Cell(4, 2);
        CombatObservation simObs = simulRunner.Start(3);
        Assert.Equal(20m, cSH.Creature.Track("hp").Current); // Scripted AI did NOT deal damage during planning!
        CombatActionChoice cellBlast = simObs.PendingDecision!.Actions.Single(a => a.ActionId == "rev-rules:instant_cell_blast");
        CombatCommandResult cellOrderRes = simulRunner.Submit(new CombatCommand.UseAction(cSH.Id, cellBlast.Id, [], TargetCell: new Cell(4, 2)));
        Assert.True(cellOrderRes.Accepted, cellOrderRes.Reason);
        // Placing Hero's single-budget --cell order completes Round 1 planning -> Round 1 lands BOTH Hero's cell blast (6 dmg) AND SimulFoe's scripted poke (2 dmg)!
        Assert.Equal(2, cellOrderRes.Observation.Round);
        Assert.Equal(24m, cSF.Creature.Track("hp").Current); // 30 - 6 = 24
        Assert.Equal(18m, cSH.Creature.Track("hp").Current); // 20 - 2 = 18
    }

    [Fact]
    public void ReviewRound2Regressions_AllThreeFindingsCovered()
    {
        using TempModules scratch = new();
        WriteBaseRuleset(scratch, "rev2-rules");

        // R13370-9: 1-charge shared-charge device with delayed cast and 2 action points per turn.
        scratch.Write("rev2-rules/delayed_device.json", """
            [
              {
                "type": "action",
                "id": "zap_action",
                "name": "Slow Zap",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": 6,
                "always": [
                  { "op": "damage", "track": "hp", "amount": "5", "damage_type": "lightning", "to": "target" }
                ]
              },
              {
                "type": "spell",
                "id": "slow_zap",
                "name": "Slow Zap",
                "lists": { "fighter": 1 },
                "range": "60 ft",
                "duration": "instant",
                "area": "1 creature",
                "casting_time": "1 action",
                "casting_delay": 2,
                "description": "Delayed zap.",
                "effect": { "action": "zap_action" }
              },
              {
                "type": "item",
                "id": "one_shot_wand",
                "name": "One-Shot Wand",
                "kind": "wand",
                "cost": 10,
                "currency": "gold",
                "weight": 1,
                "charges": 1,
                "device_spell": {
                  "spells": ["slow_zap"],
                  "consume_spell": false,
                  "charges_per_cast": 1,
                  "contexts": ["combat"]
                }
              },
              {
                "type": "combat",
                "id": "two_ap_combat",
                "name": "Two AP Combat",
                "initiative": "self.dex",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "round",
                "round_seconds": 6,
                "budget": [{ "id": "action", "per_turn": 2 }],
                "track": "hp",
                "defeated": "self.hp <= 0",
                "dead": "self.hp <= -10",
                "field": { "width": 6, "height": 5, "metric": "chebyshev" },
                "actions": [{ "action": "slash", "from_item": "weapon" }]
              }
            ]
            """);

        // R13370-10: Bow with ammo.tag = "arrow" + attack action setting ONLY ammo.shots = 2.
        scratch.Write("rev2-rules/rapid_bow.json", """
            [
              {
                "type": "item",
                "id": "r10_arrow",
                "name": "R10 Arrow",
                "kind": "ammo",
                "cost": 1,
                "currency": "gold",
                "weight": 0.1,
                "tags": ["r10_arrow"],
                "stackable": true,
                "max_stack": 20,
                "initial_count": 5
              },
              {
                "type": "item",
                "id": "r10_bow",
                "name": "R10 Bow",
                "kind": "weapon",
                "cost": 25,
                "currency": "gold",
                "weight": 2,
                "ammo": { "tag": "r10_arrow" }
              },
              {
                "type": "action",
                "id": "rapid_shot",
                "name": "Rapid Shot",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": 6,
                "ammo": { "shots": 2 },
                "always": [
                  { "op": "damage", "track": "hp", "amount": "3", "damage_type": "piercing", "to": "target" }
                ]
              },
              {
                "type": "combat",
                "id": "bow_combat",
                "name": "Bow Combat",
                "initiative": "self.dex",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "round",
                "round_seconds": 6,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "track": "hp",
                "defeated": "self.hp <= 0",
                "dead": "self.hp <= -10",
                "field": { "width": 6, "height": 5, "metric": "chebyshev" },
                "actions": [
                  { "action": "rapid_shot", "from_item": "weapon" }
                ]
              }
            ]
            """);

        // R13370-11: Simultaneous combat with a zero-cost budget grant (like Action Surge) + scripted AI hook preferring it.
        scratch.Write("rev2-rules/simul_surge.json", """
            [
              {
                "type": "action",
                "id": "surge",
                "name": "Battle Surge",
                "cost": { "action": 0 },
                "target": "self",
                "available": "self.mp > 0",
                "always": [
                  { "op": "grant_budget", "budget": "action", "amount": "1", "track": "mp", "spend": "1", "to": "self" }
                ]
              },
              {
                "type": "action",
                "id": "chop",
                "name": "Chop",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": 6,
                "always": [
                  { "op": "damage", "track": "hp", "amount": "4", "damage_type": "slashing", "to": "target" }
                ]
              },
              {
                "type": "combat",
                "id": "simul_surge_combat",
                "name": "Simul Surge Combat",
                "turns": "simultaneous",
                "lands_at": "50",
                "initiative": "self.dex",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "round",
                "round_seconds": 6,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "track": "hp",
                "defeated": "self.hp <= 0",
                "dead": "self.hp <= -10",
                "field": { "width": 6, "height": 5, "metric": "chebyshev" },
                "actions": [{ "action": "surge" }, { "action": "chop" }]
              }
            ]
            """);

        string campDir = WriteMinimalCampaign(scratch, "rev2-camp", "rev2-rules");
        scratch.Write("rev2-camp/scripts/surge_ai.ts", """
            hook("combat.choose_action", {
              when: () => true,
              run: (q) => {
                const surge = q.actions.find((a) => a.action_id === "rev2-rules:surge");
                const selfTarget = surge?.targets[0];
                if (surge && selfTarget) {
                  return { action: surge.id, targets: [selfTarget.id] };
                }
                const chop = q.actions.find((a) => a.action_id === "rev2-rules:chop");
                const foe = q.combatants.find((c) => c.side !== q.side && !c.defeated);
                if (chop && foe) {
                  return { action: chop.id, targets: [foe.id] };
                }
                return { end_turn: true };
              },
            });
            """);
        string manifestPath = Path.Combine(campDir, "module.json");
        string manifestText = File.ReadAllText(manifestPath).Replace(
            "\"provenance\": \"Test fixture.\"",
            "\"provenance\": \"Test fixture.\", \"scripts\": { \"files\": [\"scripts/surge_ai.ts\"] }");
        File.WriteAllText(manifestPath, manifestText);
        (int valCode, string valOut) = CampaignTests.Run(scratch, "module", "validate", campDir, "--modules", scratch.Root);
        Assert.True(valCode == 0, valOut);

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;

        // --- Verify R13370-9: 1-charge wand with 2 AP can only power ONE delayed cast (including across reload) ---
        Definition twoApCombat = rules.Find(DefinitionTypes.Combat, "rev2-rules:two_ap_combat", out _)!;
        Definition wandDef = rules.Find(DefinitionTypes.Item, "rev2-rules:one_shot_wand", out _)!;
        Character casterChar = MakePartyChar(rules, "Mage", "fighter", dex: 16, hp: 20, equipment: ["sword"]);
        casterChar.Pack.Add(ItemCopy.Default(wandDef));
        Character targetChar = MakePartyChar(rules, "Dummy", "fighter", dex: 8, hp: 30, equipment: ["sword"]);
        Combatant cCaster = Combatant.FromCharacter(rules, casterChar);
        cCaster.Controller = CombatControlMode.Manual;
        Combatant cDummy = Combatant.FromCharacter(rules, targetChar);
        cDummy.Controller = CombatControlMode.Automatic;

        DiceRoller wandDice = new(DeterministicRandom.Shared, 91, "wand-delay-r9");
        CombatRunner wandRunner = CombatRunner.Create(
            rules,
            twoApCombat,
            [new CombatSide("Party", [cCaster]), new CombatSide("Foes", [cDummy])],
            wandDice);
        cCaster.Creature.Position = new Cell(1, 2);
        cDummy.Creature.Position = new Cell(4, 2);
        CombatObservation obs1 = wandRunner.Start(3);
        CombatActionChoice wandUse = obs1.PendingDecision!.Actions.Single(a => a.SpellId == "rev2-rules:slow_zap");

        // Queue first delayed cast using 1 of 2 AP -> wand's single charge is consumed immediately!
        CombatCommandResult firstQueue = wandRunner.Submit(new CombatCommand.UseAction(cCaster.Id, wandUse.Id, [cDummy.Id]));
        Assert.True(firstQueue.Accepted, firstQueue.Reason);
        Assert.Equal(30m, cDummy.Creature.Track("hp").Current); // Delayed, not landed yet!
        Assert.DoesNotContain(firstQueue.Observation.PendingDecision!.Actions, a => a.SpellId == "rev2-rules:slow_zap");

        // Attempting to submit the same wand action a second time with the 2nd AP is refused!
        CombatCommandResult secondAttempt = wandRunner.Submit(new CombatCommand.UseAction(cCaster.Id, wandUse.Id, [cDummy.Id]));
        Assert.False(secondAttempt.Accepted);

        // Save/restore continuation mid-round, end Mage's turn so the single delayed cast lands once (5 dmg -> 25 HP)!
        CombatContinuationState snap = wandRunner.Capture();
        CombatRunner reloadedWand = CombatRunner.Restore(
            rules,
            twoApCombat,
            [new CombatSide("Party", [cCaster]), new CombatSide("Foes", [cDummy])],
            new DiceRoller(DeterministicRandom.Shared, 91, "wand-delay-r9", snap.NextRandomKey),
            snap);
        CombatCommandResult endMage = reloadedWand.Submit(new CombatCommand.EndTurn(cCaster.Id));
        Assert.True(endMage.Accepted, endMage.Reason);
        Assert.Equal(25m, cDummy.Creature.Track("hp").Current); // Exactly ONE 5-damage Slow Zap landed!

        // --- Verify R13370-10: Action setting ONLY ammo.shots inherits weapon's ammo.tag and decrements 2 arrows ---
        Definition bowCombat = rules.Find(DefinitionTypes.Combat, "rev2-rules:bow_combat", out _)!;
        Definition bowDef = rules.Find(DefinitionTypes.Item, "rev2-rules:r10_bow", out _)!;
        Definition arrowDef = rules.Find(DefinitionTypes.Item, "rev2-rules:r10_arrow", out _)!;
        Definition rapidShotDef = rules.Find(DefinitionTypes.Action, "rev2-rules:rapid_shot", out _)!;
        ItemProperties.AmmoSpec? mergedSpec = ItemProperties.ResolveAmmoSpec(rules, bowDef, rapidShotDef);
        Assert.NotNull(mergedSpec);
        Assert.Equal("r10_arrow", mergedSpec!.Tag);
        Assert.Equal(rapidShotDef, mergedSpec.ShotsOwner);

        Character archerChar = MakePartyChar(rules, "Archer", "fighter", dex: 16, hp: 20, equipment: ["r10_bow"]);
        archerChar.Pack.Add(ItemCopy.Default(arrowDef)); // 5 arrows
        Character bowTarget = MakePartyChar(rules, "Target", "fighter", dex: 8, hp: 30, equipment: ["sword"]);
        Combatant cArcher = Combatant.FromCharacter(rules, archerChar);
        cArcher.Controller = CombatControlMode.Manual;
        Combatant cBowTarget = Combatant.FromCharacter(rules, bowTarget);
        cBowTarget.Controller = CombatControlMode.Automatic;
        CombatRunner bowRunner = CombatRunner.Create(
            rules,
            bowCombat,
            [new CombatSide("Party", [cArcher]), new CombatSide("Foes", [cBowTarget])],
            new DiceRoller(DeterministicRandom.Shared, 92, "bow-r10"));
        cArcher.Creature.Position = new Cell(1, 2);
        cBowTarget.Creature.Position = new Cell(4, 2);
        CombatObservation bowObs = bowRunner.Start(3);
        CombatActionChoice rapidChoice = bowObs.PendingDecision!.Actions.Single(a => a.ActionId == "rev2-rules:rapid_shot");
        Assert.Equal(5, rapidChoice.AmmoRemaining);
        CombatCommandResult bowRes = bowRunner.Submit(new CombatCommand.UseAction(cArcher.Id, rapidChoice.Id, [cBowTarget.Id]));
        Assert.True(bowRes.Accepted, bowRes.Reason);
        Assert.Equal(24m, cBowTarget.Creature.Track("hp").Current); // 2 shots * 3 dmg = 6 dmg -> 24 HP!
        Assert.Equal(3, archerChar.Pack.Copies.Single(c => c.Item.Id == "r10_arrow").Count); // 5 - 2 = 3 arrows left!

        // --- Verify R13370-11: Scripted simultaneous AI cannot loop forever ordering zero-cost budget grant ---
        Definition simulSurgeCombat = rules.Find(DefinitionTypes.Combat, "rev2-rules:simul_surge_combat", out _)!;
        Definition campDef = rules.Find(DefinitionTypes.Campaign, "main", out _)!;
        Character sh = MakePartyChar(rules, "Hero", "fighter", dex: 12, hp: 20, equipment: ["sword"]);
        CampaignRunner camp = new(rules, CampaignRunner.NewState(rules, campDef, [sh], seed: 93));
        camp.Begin(DeterministicRandom.Shared);
        Character sf = MakePartyChar(rules, "SurgeFoe", "fighter", dex: 10, hp: 30, equipment: ["sword"]);
        Combatant cSH = Combatant.FromCharacter(rules, sh);
        cSH.Controller = CombatControlMode.Manual;
        Combatant cSF = Combatant.FromCharacter(rules, sf);
        cSF.Controller = CombatControlMode.Automatic;
        CombatRunner surgeRunner = CombatRunner.Create(
            rules,
            simulSurgeCombat,
            [new CombatSide("Party", [cSH]), new CombatSide("Foes", [cSF])],
            new DiceRoller(DeterministicRandom.Shared, 93, "surge-r11"));
        surgeRunner.HookContext = sink => new CampaignContext(camp, new DiceRoller(DeterministicRandom.Shared, 93, "surge-r11-ctx"), sink);
        cSH.Creature.Position = new Cell(1, 2);
        cSF.Creature.Position = new Cell(4, 2);

        // Start() runs SurgeFoe's scripted simultaneous planning: must order surge ONCE, then chop, and yield to Hero without looping!
        CombatObservation surgeObs = surgeRunner.Start(3);
        Assert.Equal(CombatPhase.AwaitingAction, surgeObs.Phase);
        CombatActionChoice heroChop = surgeObs.PendingDecision!.Actions.Single(a => a.ActionId == "rev2-rules:chop");
        CombatCommandResult heroOrder = surgeRunner.Submit(new CombatCommand.UseAction(cSH.Id, heroChop.Id, [cSF.Id]));
        Assert.True(heroOrder.Accepted, heroOrder.Reason);
        CombatCommandResult surgeRound = heroOrder.Observation.Round == 1
            ? surgeRunner.Submit(new CombatCommand.Ready())
            : heroOrder;
        Assert.True(surgeRound.Accepted, surgeRound.Reason);
        Assert.Equal(2, surgeRound.Observation.Round); // Round 1 landed cleanly!
        string roundFacts = string.Join(" | ", surgeRound.Observation.Facts.Select(f => f.Describe()));
        Assert.True(cSH.Creature.Track("hp").Current == 16m, $"Expected Hero HP 16, got {cSH.Creature.Track("hp").Current}. Facts: {roundFacts}");
        Assert.Equal(26m, cSF.Creature.Track("hp").Current); // Hero's chop landed (30 - 4 = 26)!
        Assert.Equal(9m, cSF.Creature.Track("mp").Current); // SurgeFoe's surge ran ONCE (10 - 1 = 9)!
    }

    // -------------------------------------------------------------------------
    // REVIEW ROUND 3 REGRESSIONS (R13370-12 and R13370-13)
    // -------------------------------------------------------------------------
    [Fact]
    public void ReviewRound3Regressions_R13370_12_And_13()
    {
        using TempModules scratch = new();
        scratch.Module("r3-art", "assets");
        scratch.Manifest("r3-rules", """
            {
              "format": 1,
              "id": "r3-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Round 3 Regression Rules",
              "requires": [],
              "provenance": "Test fixture."
            }
            """);

        scratch.Write("r3-rules/defs.json", """
            [
              { "type": "attribute", "id": "dex", "name": "Dexterity", "min": 1, "max": 30, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "track", "id": "mp", "name": "MP", "max": "10", "min": 0 },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "slot", "id": "weapon", "name": "Weapon", "kinds": ["weapon"] },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "xp", "name": "XP", "kind": "experience", "experience": "class" },
              {
                "type": "action",
                "id": "delayed_wand_zap",
                "name": "Wand Zap",
                "cost": { "action": 1 },
                "delay": "3",
                "target": "enemy",
                "range": "8",
                "always": [ { "op": "damage", "amount": "6" } ]
              },
              {
                "type": "action",
                "id": "spell_bolt",
                "name": "Spell Bolt",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "8",
                "parameters": ["damage"],
                "always": [ { "op": "damage", "amount": "use.damage" } ]
              },
              {
                "type": "action",
                "id": "poke",
                "name": "Poke",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "8",
                "always": [ { "op": "damage", "amount": "1" } ]
              },
              {
                "type": "spell",
                "id": "spark",
                "name": "Spark",
                "school": "arcane",
                "lists": { "mage": 1 },
                "range": "8",
                "duration": "instant",
                "area": "1 creature",
                "casting_time": "1 action",
                "description": "Spark bolt.",
                "cost": { "mp": "1" },
                "effect": { "action": "spell_bolt", "damage": "4" }
              },
              {
                "type": "spell",
                "id": "ward",
                "name": "Ward",
                "school": "arcane",
                "lists": { "mage": 1 },
                "range": "8",
                "duration": "instant",
                "area": "1 creature",
                "casting_time": "1 action",
                "casting_delay": "3",
                "description": "Ward bolt.",
                "cost": { "mp": "1" },
                "effect": { "action": "spell_bolt", "damage": "2" }
              },
              {
                "type": "item",
                "id": "kept_wand",
                "name": "Kept Wand",
                "kind": "consumable",
                "cost": 10,
                "currency": "gold",
                "weight": 1,
                "charges": 3,
                "combat_use": { "action": { "action": "delayed_wand_zap" } }
              },
              {
                "type": "item",
                "id": "one_shot_wand",
                "name": "One-Shot Wand",
                "kind": "consumable",
                "cost": 10,
                "currency": "gold",
                "weight": 1,
                "charges": 1,
                "combat_use": { "action": { "action": "delayed_wand_zap" } }
              },
              {
                "type": "item",
                "id": "multi_scroll",
                "name": "Twin Scroll",
                "kind": "consumable",
                "cost": 20,
                "currency": "gold",
                "weight": 0.1,
                "device_spell": {
                  "spells": ["spark", "ward"],
                  "consume_spell": true,
                  "ignore_known": true,
                  "ignore_costs": true
                }
              },
              {
                "type": "class",
                "id": "mage",
                "name": "Mage",
                "levels": [{ "xp": 0, "hp": "1d6" }],
                "actions": [ { "action": "poke" } ]
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Hero",
                "race": "human",
                "stats": { "dex": 18 },
                "vitals": { "tracks": { "hp": { "current": 30, "max": 30 }, "mp": { "current": 10, "max": 10 } } },
                "progression": { "levels": [{ "class": "mage", "gain": 30 }] },
                "belongings": { "pack": ["kept_wand", "one_shot_wand"] }
              },
              {
                "type": "character",
                "id": "dummy",
                "name": "Dummy",
                "race": "human",
                "stats": { "dex": 4 },
                "vitals": { "tracks": { "hp": { "current": 40, "max": 40 } } },
                "progression": { "levels": [{ "class": "mage", "gain": 40 }] }
              },
              {
                "type": "combat",
                "id": "delayed_fight",
                "name": "Delayed Fight",
                "initiative": "self.dex",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "round",
                "round_seconds": 6,
                "budget": [ { "id": "action", "per_turn": 2 } ],
                "track": "hp",
                "defeated": "self.hp <= 0",
                "dead": "never",
                "field": { "width": 6, "height": 5, "metric": "chebyshev" },
                "actions": [ { "action": "poke" } ]
              }
            ]
            """);

        string campDir = scratch.Manifest("r3-camp", """
            {
              "format": 1,
              "id": "r3-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Round 3 Campaign",
              "requires": [
                { "id": "r3-rules", "version": "^0.1.0" },
                { "id": "r3-art", "version": "^0.1.0" }
              ],
              "scripts": {
                "files": ["scripts/hooks.ts"],
                "state": { "kept_hook_calls": { "type": "number", "default": 0 } }
              },
              "provenance": "Test fixture."
            }
            """);
        scratch.Write("r3-camp/world.json", """
            [
              { "type": "variable", "id": "kept_seen_charges", "value_type": "number", "initial": -1 },
              { "type": "variable", "id": "kept_hook_calls", "value_type": "number", "initial": 0 },
              {
                "type": "event",
                "id": "fight_dummy",
                "kind": "combat",
                "combat": "r3-rules:delayed_fight",
                "against": ["r3-camp.room.foe"]
              },
              {
                "type": "area",
                "id": "room",
                "name": "Room",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "characters": [{ "id": "foe", "extends": "r3-rules:dummy", "name": "Dummy", "position": { "at": [1, 0] } }],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "R3 Main",
                "party": { "min": 1, "max": 4 },
                "starting_party": ["r3-rules:hero"],
                "start": { "area": "room", "entry": "start" }
              }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "hooks.ts"), """
            hook("item.use", {
                when: (q) => q.item === "r3-rules:kept_wand",
                run: (q, state) => {
                    const nextCalls = state.kept_hook_calls + 1;
                    set("kept_hook_calls", nextCalls);
                    op({ op: "set_variable", variable: "r3-camp:kept_seen_charges", value: q.charges });
                    op({ op: "set_variable", variable: "r3-camp:kept_hook_calls", value: nextCalls });
                    return true as const;
                },
            });
            """);

        using (StringWriter sw = new())
        {
            Assert.True(Cli.TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == Cli.TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;

        // --- R13370-12: Delayed kept_wand asks item.use BEFORE default consumption so charges=3 is seen and preserved;
        //     meanwhile unhooked one_shot_wand spends its 1 charge at commitment so it cannot be double-queued. ---
        Definition campaignDef = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaignDef, CampaignRunner.StartingParty(rules, campaignDef)!, seed: 51);
        CampaignRunner runner = new(rules, state) { DefaultCombatControl = CombatControlMode.Manual };
        runner.Begin(DeterministicRandom.Shared);
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "r3-camp:fight_dummy", out _)!, DeterministicRandom.Shared);

        CombatObservation obs0 = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        string heroId = obs0.PendingDecision!.ActorId;
        string dummyId = obs0.Combatants.Single(c => c.Side == 1).Id;
        CombatActionChoice keptChoice = obs0.PendingDecision.Actions.Single(a => a.ItemId == "r3-rules:kept_wand");

        CampaignCombatCommandResult keptRes = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(heroId, keptChoice.Id, [dummyId], null),
            DeterministicRandom.Shared);
        Assert.True(keptRes.Accepted, keptRes.Reason);
        Assert.Equal(3m, runner.State.Variables["kept_seen_charges"].Number); // Hook saw untouched 3 charges!
        Assert.Equal(1m, runner.State.Variables["kept_hook_calls"].Number);
        ItemCopy keptCopy = runner.State.Inventory.Copies.Concat(runner.State.Party[0].Pack.Copies).Single(c => c.Item.QualifiedId == "r3-rules:kept_wand");
        Assert.Equal(3, keptCopy.Charges); // Preserved at 3!
        Assert.Equal(3, keptRes.Observation.PendingDecision!.Actions.Single(a => a.ItemId == "r3-rules:kept_wand").ItemCharges);
        Assert.Equal(40m, keptRes.Observation.Combatants.Single(c => c.Id == dummyId).Tracks["hp"]); // Hook handled it; no default cast queued.

        // Now use unhooked 1-charge delayed wand with remaining 1 AP -> succeeds & spends charge; next round (or second use) has 0 charges left.
        CombatActionChoice oneShotChoice = keptRes.Observation.PendingDecision!.Actions.Single(a => a.ItemId == "r3-rules:one_shot_wand");
        CampaignCombatCommandResult oneShotRes = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(heroId, oneShotChoice.Id, [dummyId], null),
            DeterministicRandom.Shared);
        Assert.True(oneShotRes.Accepted, oneShotRes.Reason);
        Assert.Equal(34m, oneShotRes.Observation.Combatants.Single(c => c.Id == dummyId).Tracks["hp"]); // 40 - 6 = 34 landed once!
        Assert.DoesNotContain(runner.State.Inventory.Copies.Concat(runner.State.Party[0].Pack.Copies), c => c.Item.QualifiedId == "r3-rules:one_shot_wand");

        // --- R13370-13: Delayed Ward on multi_scroll (alongside Spark sharing spell_bolt) deals Ward's 2 damage (NOT Spark's 4),
        //     both directly without reload AND across Capture/Restore! ---
        Definition combatDef = rules.Find(DefinitionTypes.Combat, "r3-rules:delayed_fight", out _)!;
        Definition multiScrollDef = rules.Find(DefinitionTypes.Item, "r3-rules:multi_scroll", out _)!;

        // 13A: Without reload
        Character mageA = MakePartyChar(rules, "MageA", "mage", dex: 18, hp: 30, equipment: []);
        mageA.Pack.Add(ItemCopy.Default(multiScrollDef));
        Character waiterA = MakePartyChar(rules, "WaiterA", "mage", dex: 16, hp: 30, equipment: []);
        Character foeA = MakePartyChar(rules, "FoeA", "mage", dex: 4, hp: 30, equipment: []);
        Combatant cMageA = Combatant.FromCharacter(rules, mageA);
        Combatant cWaiterA = Combatant.FromCharacter(rules, waiterA);
        Combatant cFoeA = Combatant.FromCharacter(rules, foeA);
        cMageA.Controller = CombatControlMode.Manual;
        cWaiterA.Controller = CombatControlMode.Manual;
        cFoeA.Controller = CombatControlMode.Manual;
        CombatRunner crA = CombatRunner.Create(rules, combatDef, [new CombatSide("Party", [cMageA, cWaiterA]), new CombatSide("Foe", [cFoeA])], new DiceRoller(DeterministicRandom.Shared, 71, "r3-13a"));
        CombatObservation startA = crA.Start(3);
        CombatActionChoice wardChoiceA = startA.PendingDecision!.Actions.Single(a => a.Name.Contains("Ward", StringComparison.Ordinal));
        CombatCommandResult useWardA = crA.Submit(new CombatCommand.UseAction(cMageA.Id, wardChoiceA.Id, [cFoeA.Id], null));
        Assert.True(useWardA.Accepted, useWardA.Reason);
        Assert.Equal(30m, cFoeA.Creature.Track("hp").Current); // Still delayed!
        Assert.Equal(["r3-rules:spark"], mageA.Pack.Copies.Single().InscribedSpells); // Ward erased, Spark still inscribed!
        crA.Submit(new CombatCommand.EndTurn(cMageA.Id));
        CombatCommandResult landA = crA.Submit(new CombatCommand.EndTurn(cWaiterA.Id));
        Assert.True(landA.Accepted, landA.Reason);
        Assert.Equal(28m, cFoeA.Creature.Track("hp").Current); // Ward dealt 2 (30 - 2 = 28), NOT Spark's 4!

        // 13B: Across Capture / Restore reload
        Character mageB = MakePartyChar(rules, "MageB", "mage", dex: 18, hp: 30, equipment: []);
        mageB.Pack.Add(ItemCopy.Default(multiScrollDef));
        Character waiterB = MakePartyChar(rules, "WaiterB", "mage", dex: 16, hp: 30, equipment: []);
        Character foeB = MakePartyChar(rules, "FoeB", "mage", dex: 4, hp: 30, equipment: []);
        Combatant cMageB = Combatant.FromCharacter(rules, mageB);
        Combatant cWaiterB = Combatant.FromCharacter(rules, waiterB);
        Combatant cFoeB = Combatant.FromCharacter(rules, foeB);
        cMageB.Controller = CombatControlMode.Manual;
        cWaiterB.Controller = CombatControlMode.Manual;
        cFoeB.Controller = CombatControlMode.Manual;
        CombatRunner crB = CombatRunner.Create(rules, combatDef, [new CombatSide("Party", [cMageB, cWaiterB]), new CombatSide("Foe", [cFoeB])], new DiceRoller(DeterministicRandom.Shared, 72, "r3-13b"));
        CombatObservation startB = crB.Start(3);
        CombatActionChoice wardChoiceB = startB.PendingDecision!.Actions.Single(a => a.Name.Contains("Ward", StringComparison.Ordinal));
        Assert.True(crB.Submit(new CombatCommand.UseAction(cMageB.Id, wardChoiceB.Id, [cFoeB.Id], null)).Accepted);
        Assert.True(crB.Submit(new CombatCommand.EndTurn(cMageB.Id)).Accepted);

        CombatContinuationState savedB = crB.Capture();
        CombatRunner restoredB = CombatRunner.Restore(
            rules,
            combatDef,
            [new CombatSide("Party", [cMageB, cWaiterB]), new CombatSide("Foe", [cFoeB])],
            new DiceRoller(DeterministicRandom.Shared, 72, savedB.RandomScope!, savedB.NextRandomKey),
            savedB);
        CombatCommandResult landB = restoredB.Submit(new CombatCommand.EndTurn(cWaiterB.Id));
        Assert.True(landB.Accepted, landB.Reason);
        Assert.Equal(28m, cFoeB.Creature.Track("hp").Current); // Ward dealt 2 after reload (30 - 2 = 28), NOT Spark's 4!
    }

    private static Character MakePartyChar(RuleSet rules, string name, string classId, int dex, int hp, string[] equipment)
    {
        Definition cls = rules.Find(DefinitionTypes.Class, classId, out _)!;
        Character character = new()
        {
            Name = name,
            Modules = [],
            Race = rules.Find(DefinitionTypes.Race, "human", out _),
        };
        character.Levels.Add(new LevelTaken(cls, hp, []));
        character.Attributes["str"] = 12;
        character.Attributes["dex"] = dex;
        character.Attributes["int"] = 12;
        character.Attributes["hp_max"] = hp;
        character.Tracks["hp"] = new TrackValue { Current = hp, Max = hp };
        character.Tracks["mp"] = new TrackValue { Current = 10, Max = 10 };
        foreach (string itemId in equipment)
        {
            character.Equipment.Add(ItemCopy.Default(rules.Find(DefinitionTypes.Item, itemId, out _)!));
        }

        return character;
    }

    private static string WriteMinimalCampaign(
        TempModules scratch,
        string id,
        string rulesetId,
        string extraVars = "",
        string extraEvents = "",
        string extraAreaObjects = "",
        string introEvent = "intro",
        string extraActions = "")
    {
        string artId = $"{id}-art";
        scratch.Module(artId, "assets");
        string dir = scratch.Manifest(id, $$"""
            {
              "format": 1,
              "id": "{{id}}",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "{{id}}",
              "requires": [
                { "id": "{{rulesetId}}", "version": "^0.1.0" },
                { "id": "{{artId}}", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture."
            }
            """);

        if (!string.IsNullOrWhiteSpace(extraVars))
        {
            scratch.Write($"{id}/vars.json", $"[ {extraVars} ]");
        }

        string objectsJson = string.IsNullOrWhiteSpace(extraAreaObjects) ? "" : $", \"objects\": [ {extraAreaObjects} ]";
        scratch.Write($"{id}/area.json", $$"""
            {
              "type": "area",
              "id": "hall",
              "name": "Hall",
              "map": [
                "+--+--+",
                "|     |",
                "+--+--+"
              ],
              "entries": { "start": { "at": [0, 0], "facing": "east" } }
              {{objectsJson}}
            }
            """);

        scratch.Write($"{id}/campaign.json", $$"""
            {
              "type": "campaign",
              "id": "main",
              "name": "{{id}}",
              "start": { "area": "hall", "entry": "start" },
              "party": { "min": 1, "max": 4 },
              "intro": "{{introEvent}}"
            }
            """);

        string allEvents = """{ "type": "event", "id": "intro", "kind": "text", "text": "Begin." }""";
        if (!string.IsNullOrWhiteSpace(extraEvents))
        {
            allEvents += ",\n" + extraEvents;
        }

        scratch.Write($"{id}/events.json", $"[\n{allEvents}\n]");
        return dir;
    }
}
