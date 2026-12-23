using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Focused tests for #12010 (per-copy item count/level, stack split/merge with max_stack,
/// count-scaled weight, item.use hook across field/menu/npc/combat contexts, device_spell
/// invoking the shared variable-power spell path, item.identify and item.recharge hooks/ops
/// with success/failure/destruction outcomes, save/load persistence, and schema/typings).
/// </summary>
public sealed class ItemCopyStateAndServicesTests
{
    [Fact]
    public void StackableItems_DeviceSpellCasting_ItemHooks_IdentifyAndRecharge_WorkEndToEnd()
    {
        using TempModules scratch = new();
        WriteItemFixture(scratch);
        string rulesDir = Path.Combine(scratch.Root, "itm-rules");
        string campDir = Path.Combine(scratch.Root, "itm-camp");

        foreach (string dir in new[] { rulesDir, campDir })
        {
            using StringWriter sw = new();
            Assert.True(TalesCli.Run(["module", "validate", dir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        // Verify generated tales.d.ts and tales schema document all new surfaces:
        string dts = File.ReadAllText(Path.Combine(campDir, "scripts", "out", "tales.d.ts"));
        Assert.Contains("\"item.use\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"item.identify\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"item.recharge\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"use_item\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"split_item\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"merge_items\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"identify_item\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"recharge_item\"", dts, StringComparison.Ordinal);
        Assert.Contains("count: number", dts, StringComparison.Ordinal);
        Assert.Contains("level: number | null", dts, StringComparison.Ordinal);

        using (StringWriter itemSchema = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "item"], itemSchema, RepoRoot, TalesDomains.Default));
            string txt = itemSchema.ToString();
            Assert.Contains("stackable", txt, StringComparison.Ordinal);
            Assert.Contains("max_stack", txt, StringComparison.Ordinal);
            Assert.Contains("rechargeable", txt, StringComparison.Ordinal);
            Assert.Contains("device_spell", txt, StringComparison.Ordinal);
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 99));
        runner.Begin(DeterministicRandom.Shared);

        Character rowan = runner.State.Party[0];
        Pack pack = runner.Packs.PackOf(runner.State, rowan);
        // Seed pack with test copies:
        // cell 0: bolts (initial_count 12, max_stack 15, weight 0.5 -> total 6.0)
        // cell 1: bolts (initial_count 12)
        // cell 2: wand_heal (charges 2, max_charges 4, rechargeable true, level 2, device_spell heal_pulse power 1..4)
        // cell 3: mystery_orb (unknown_name "Strange Orb", identified=false, level 3)
        // cell 4: brittle_rod (charges 1, max_charges 3, rechargeable true, level 5)
        // cell 5: relic_key (no static use block — handled via item.use hook in field/menu/npc)
        // cell 6: combat_bomb (combat_use action — intercepted in combat via item.use hook)
        runner.Packs.Stow(runner.State, ItemCopy.Default(rules.Find(DefinitionTypes.Item, "itm-rules:bolts", out _)!));
        runner.Packs.Stow(runner.State, ItemCopy.Default(rules.Find(DefinitionTypes.Item, "itm-rules:bolts", out _)!));
        runner.Packs.Stow(runner.State, ItemCopy.Default(rules.Find(DefinitionTypes.Item, "itm-rules:wand_heal", out _)!));
        runner.Packs.Stow(runner.State, ItemCopy.Default(rules.Find(DefinitionTypes.Item, "itm-rules:mystery_orb", out _)!, identified: false));
        runner.Packs.Stow(runner.State, ItemCopy.Default(rules.Find(DefinitionTypes.Item, "itm-rules:brittle_rod", out _)!));
        runner.Packs.Stow(runner.State, ItemCopy.Default(rules.Find(DefinitionTypes.Item, "itm-rules:relic_key", out _)!));
        runner.Packs.Stow(runner.State, ItemCopy.Default(rules.Find(DefinitionTypes.Item, "itm-rules:combat_bomb", out _)!));
        ItemCopy bolts0 = pack.CopyAt(0)!;
        Assert.Equal(12, bolts0.Count);
        Assert.Equal(6.0m, bolts0.TotalWeight);
        Assert.Equal(2, pack.CopyAt(2)!.Level);

        // 1. Split stackable ammo: 12 -> 7 + 5 in a free cell.
        IReadOnlyList<PlayFact> splitFacts = runner.Execute("split pack/1 5", DeterministicRandom.Shared);
        Assert.DoesNotContain(splitFacts, f => f is RefusedFact);
        Assert.Equal(7, pack.CopyAt(0)!.Count);
        Assert.Equal(3.5m, pack.CopyAt(0)!.TotalWeight);
        int splitCell = Enumerable.Range(0, pack.CopyCells.Count).Last(i => pack.CopyAt(i)?.Item.Id == "bolts");
        Assert.Equal(5, pack.CopyAt(splitCell)!.Count);

        // 2. Merge with max_stack overflow: 12 (pack/2) into 7 (pack/1) with max_stack=15 -> pack/1 becomes 15, pack/2 keeps remainder 4!
        IReadOnlyList<PlayFact> mergeFacts = runner.Execute("merge pack/2 pack/1", DeterministicRandom.Shared);
        Assert.DoesNotContain(mergeFacts, f => f is RefusedFact);
        Assert.Equal(15, pack.CopyAt(0)!.Count);
        Assert.Equal(4, pack.CopyAt(1)!.Count);

        // Merge 4 (pack/2) into 5 (splitCell) -> splitCell becomes 9, pack/2 becomes empty!
        IReadOnlyList<PlayFact> merge2 = runner.Execute($"merge pack/2 pack/{splitCell + 1}", DeterministicRandom.Shared);
        Assert.DoesNotContain(merge2, f => f is RefusedFact);
        Assert.Null(pack.CopyAt(1));
        Assert.Equal(9, pack.CopyAt(splitCell)!.Count);

        // Verify TS items_in() query exposes count and level accurately.
        string inspectOut = string.Join("\n", runner.Execute("inspect-copies", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("bolts=15/null", inspectOut, StringComparison.Ordinal);
        Assert.Contains("wand_heal=1/2", inspectOut, StringComparison.Ordinal);

        // 3. Device spell casting in field via #12003 shared spell path:
        // Rowan has HP 15/50 and does NOT know heal_pulse — device_spell ignores known & costs, scales by power (3 * 5 = 15 HP)!
        Assert.Equal(15m, rowan.Tracks["hp"].Current);
        IReadOnlyList<PlayFact> devField = runner.Execute("use 1 wand_heal 1 --power 3", DeterministicRandom.Shared);
        Assert.DoesNotContain(devField, f => f is RefusedFact);
        Assert.Equal(30m, rowan.Tracks["hp"].Current);
        Assert.Equal(1, pack.CopyAt(2)!.Charges);

        // Use second charge -> hits 0 charges; because rechargeable=true, the wand stays in pack at 0 charges!
        IReadOnlyList<PlayFact> devField2 = runner.Execute("use 1 wand_heal 1 --power 2", DeterministicRandom.Shared);
        Assert.DoesNotContain(devField2, f => f is RefusedFact);
        Assert.Equal(40m, rowan.Tracks["hp"].Current);
        Assert.NotNull(pack.CopyAt(2));
        Assert.Equal(0, pack.CopyAt(2)!.Charges);

        // Using at 0 charges is refused:
        IReadOnlyList<PlayFact> devEmpty = runner.Execute("use 1 wand_heal 1 --power 1", DeterministicRandom.Shared);
        Assert.Contains(devEmpty, f => f is RefusedFact);

        // 4. Context-specific item.use hook (field, menu, npc) on item with NO static use block:
        IReadOnlyList<PlayFact> ctxMenu = runner.Execute("use 1 relic_key --context menu", DeterministicRandom.Shared);
        Assert.DoesNotContain(ctxMenu, f => f is RefusedFact);
        Assert.Contains(ctxMenu.Select(f => f.Describe()), t => t == "relic:menu:0");

        IReadOnlyList<PlayFact> ctxNpc = runner.Execute("use 1 relic_key --context npc --power 4", DeterministicRandom.Shared);
        Assert.DoesNotContain(ctxNpc, f => f is RefusedFact);
        Assert.Contains(ctxNpc.Select(f => f.Describe()), t => t == "relic:npc:4");

        // 5. item.identify hook: fail on first context ("fail_ctx"), succeed via script on "field":
        Assert.False(pack.CopyAt(3)!.Identified);
        IReadOnlyList<PlayFact> idFail = runner.Execute("identify 1 pack/4 --context fail_ctx", DeterministicRandom.Shared);
        Assert.Contains(idFail.Select(f => f.Describe()), t => t == "identify_failed:level=3");
        Assert.False(pack.CopyAt(3)!.Identified);

        IReadOnlyList<PlayFact> idOk = runner.Execute("identify 1 pack/4 --context field", DeterministicRandom.Shared);
        Assert.Contains(idOk.Select(f => f.Describe()), t => t == "identify_ok:level=3");
        Assert.True(pack.CopyAt(3)!.Identified);

        // 6. item.recharge hook:
        //    a) wand_heal recharges from 0 -> 3 (capped at max_charges=4) via script calling recharge_item(..., force: true).
        IReadOnlyList<PlayFact> rcOk = runner.Execute("recharge 1 pack/3 3", DeterministicRandom.Shared);
        Assert.DoesNotContain(rcOk, f => f is RefusedFact);
        Assert.Equal(3, pack.CopyAt(2)!.Charges);

        //    b) brittle_rod (level 5) triggers failure outcome when context="risk_fail" (charges unchanged):
        IReadOnlyList<PlayFact> rcFail = runner.Execute("recharge 1 pack/5 2 --context risk_fail", DeterministicRandom.Shared);
        Assert.Contains(rcFail.Select(f => f.Describe()), t => t == "recharge_failed:brittle_rod");
        Assert.Equal(1, pack.CopyAt(4)!.Charges);

        //    c) brittle_rod triggers destruction outcome when context="shatter" (item destroyed via recharge_item destroy+force!):
        IReadOnlyList<PlayFact> rcDestroy = runner.Execute("recharge 1 pack/5 2 --context shatter", DeterministicRandom.Shared);
        Assert.Contains(rcDestroy.Select(f => f.Describe()), t => t == "recharge_destroyed:brittle_rod");
        Assert.Null(pack.CopyAt(4));

        // 7. Save and reload preserves stack counts, item level, recharged wand, identified orb, and destroyed rod:
        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadProblems = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "item-save.json", set, loadProblems);
        Assert.True(loaded is not null, string.Join(Environment.NewLine, loadProblems));
        CampaignRunner reloaded = new(rules, loaded!);
        Pack reloadedPack = reloaded.Packs.PackOf(reloaded.State, reloaded.State.Party[0]);
        Assert.Equal(15, reloadedPack.CopyAt(0)!.Count);
        Assert.Equal(9, reloadedPack.CopyAt(splitCell)!.Count);
        Assert.Equal(3, reloadedPack.CopyAt(2)!.Charges);
        Assert.Equal(2, reloadedPack.CopyAt(2)!.Level);
        Assert.True(reloadedPack.CopyAt(3)!.Identified);
        Assert.Null(reloadedPack.CopyAt(4));

        // 8. Combat: device_spell wand cast at --power 4 AND item.use hook in context="combat":
        reloaded.Execute("start-fight", DeterministicRandom.Shared);
        CombatObservation? obs = reloaded.Fights.ObserveCombat(DeterministicRandom.Shared);
        Assert.NotNull(obs);
        string actorId = obs!.ActiveActorId!;
        CombatActionChoice wandChoice = obs.PendingDecision!.Actions.Single(a => a.Name == "Wand of Healing");
        CampaignCombatCommandResult wandRes = reloaded.Fights.SubmitCombat(
            new CombatCommand.UseAction(actorId, wandChoice.Id, [actorId], null, Power: 4),
            DeterministicRandom.Shared);
        Assert.True(wandRes.Accepted, wandRes.Reason ?? "wand combat use refused");
        // Wand healed 4 * 5 = 20 HP (40 -> 50 capped) and spent 1 charge (3 -> 2)!
        CombatantObservation rowanAfter = wandRes.Observation.Combatants.Single(c => c.Id == actorId);
        Assert.Equal(50m, rowanAfter.Tracks["hp"]);

        // Next round: use Spark Bomb -> intercepted by item.use hook with context="combat", consuming charge & turn budget!
        CombatObservation? obs2 = reloaded.Fights.ObserveCombat(DeterministicRandom.Shared);
        Assert.NotNull(obs2);
        CombatActionChoice bombChoice = obs2!.PendingDecision!.Actions.Single(a => a.Name == "Spark Bomb");
        CombatTargetChoice dummyTarget = bombChoice.Targets.Single();
        CampaignCombatCommandResult bombRes = reloaded.Fights.SubmitCombat(
            new CombatCommand.UseAction(obs2.ActiveActorId!, bombChoice.Id, [dummyTarget.Id], null),
            DeterministicRandom.Shared);
        Assert.True(bombRes.Accepted, bombRes.Reason ?? "bomb combat use refused");
        // Hook saw pre-consumption charges=1, rolled dice, updated live combat item via q.place, and consumed the bomb!
        Assert.StartsWith("combat:itm-rules:combat_bomb:pre=1:roll=", reloaded.State.Variables["last_combat_item"].Text);
        CombatObservation? obs3 = reloaded.Fights.ObserveCombat(DeterministicRandom.Shared);
        Assert.NotNull(obs3);
        Assert.DoesNotContain(obs3!.PendingDecision!.Actions, a => a.Name == "Spark Bomb");
    }

    [Fact]
    public void ItemCopyReviewRegressions_R12010()
    {
        using TempModules scratch = new();
        scratch.Manifest("reg-art", """
            { "format": 1, "id": "reg-art", "kind": "assets", "version": "1.0.0", "title": "Reg Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "reg-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "reg-rules", "kind": "ruleset", "version": "1.0.0", "title": "Reg Rules", "requires": [], "provenance": "Test fixture" }
            """);

        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "condition", "id": "blessed", "name": "Blessed" },
              { "type": "slot", "id": "hand", "name": "Hand", "kinds": ["weapon", "tool"], "count": 1 },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 20 },
              {
                "type": "class",
                "id": "fighter",
                "name": "Fighter",
                "levels": [ { "xp": 0, "hp": "50" } ]
              },
              {
                "type": "action",
                "id": "wait",
                "name": "Wait",
                "cost": { "act": 1 },
                "target": "self",
                "always": []
              },
              {
                "type": "action",
                "id": "zap_act",
                "name": "Zap",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "spell.power * 3" } ]
              },
              {
                "type": "action",
                "id": "multi_zap_act",
                "name": "Multi Zap",
                "cost": { "act": 1 },
                "target": "enemy",
                "max_targets": "1",
                "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "spell.power * 2" } ]
              },
              {
                "type": "spell",
                "id": "arc_bolt",
                "name": "Arc Bolt",
                "lists": { "fighter": 1 },
                "range": "medium",
                "duration": "instant",
                "area": "1 creature",
                "casting_time": "1 action",
                "description": "Deals 3 damage per power.",
                "pool_costs": { "mana": "spell.power * 2" },
                "power": { "min": 1, "max": "4", "default": "1" },
                "effect": { "action": "zap_act" },
                "field": {
                  "target": "ally",
                  "operations": [ { "op": "heal", "track": "hp", "amount": "spell.power * 2" } ]
                }
              },
              {
                "type": "spell",
                "id": "chain_bolt",
                "name": "Chain Bolt",
                "lists": { "fighter": 1 },
                "range": "medium",
                "duration": "instant",
                "area": "1 creature",
                "casting_time": "1 action",
                "description": "Multi-target bolt.",
                "power": { "min": 1, "max": "5", "default": "1" },
                "effect": { "action": "multi_zap_act" }
              },
              {
                "type": "item",
                "id": "known_gated_rod",
                "name": "Known Gated Rod",
                "kind": "tool",
                "weight": 1,
                "cost": 10,
                "currency": "gp",
                "charges": 3,
                "max_charges": 3,
                "rechargeable": true,
                "device_spell": {
                  "spell": "arc_bolt",
                  "ignore_known": false,
                  "ignore_costs": true,
                  "contexts": ["combat"]
                }
              },
              {
                "type": "item",
                "id": "mana_capped_rod",
                "name": "Mana Capped Rod",
                "kind": "tool",
                "weight": 1,
                "cost": 10,
                "currency": "gp",
                "charges": 3,
                "max_charges": 3,
                "rechargeable": true,
                "device_spell": {
                  "spell": "arc_bolt",
                  "ignore_known": true,
                  "ignore_costs": false,
                  "power": 1,
                  "min_power": 1,
                  "max_power": 2,
                  "contexts": ["combat"]
                }
              },
              {
                "type": "item",
                "id": "expr_rod",
                "name": "Scaled Rod",
                "kind": "tool",
                "weight": 1,
                "cost": 10,
                "currency": "gp",
                "charges": 5,
                "max_charges": 5,
                "rechargeable": true,
                "level": 2,
                "device_spell": {
                  "spell": "arc_bolt",
                  "power": "item.level + 1",
                  "min_power": 2,
                  "max_power": "item.level + 2",
                  "contexts": ["field", "combat"]
                }
              },
              {
                "type": "item",
                "id": "expr_multi_rod",
                "name": "Scaled Multi Rod",
                "kind": "tool",
                "weight": 1,
                "cost": 10,
                "currency": "gp",
                "charges": 5,
                "max_charges": 5,
                "rechargeable": true,
                "level": 2,
                "device_spell": {
                  "spell": "chain_bolt",
                  "power": "item.level + 1",
                  "min_power": 2,
                  "max_power": "item.level + 2",
                  "contexts": ["combat"]
                }
              },
              {
                "type": "item",
                "id": "wide_plank",
                "name": "Wide Plank",
                "kind": "misc",
                "weight": 1,
                "cost": 5,
                "currency": "gp",
                "size": [2, 1]
              },
              {
                "type": "item",
                "id": "arrows",
                "name": "Arrows",
                "kind": "misc",
                "weight": 0.1,
                "cost": 5,
                "currency": "gp",
                "stackable": true,
                "initial_count": 10,
                "max_stack": 20
              },
              {
                "type": "item",
                "id": "stack_pouch",
                "name": "Stack Pouch",
                "kind": "misc",
                "weight": 0.5,
                "cost": 5,
                "currency": "gp",
                "stackable": true,
                "initial_count": 3,
                "max_stack": 5,
                "container": { "spaces": 2 }
              },
              {
                "type": "item",
                "id": "finite_potion",
                "name": "Finite Potion",
                "kind": "misc",
                "weight": 0.5,
                "cost": 5,
                "currency": "gp",
                "charges": 1,
                "max_charges": 3,
                "use": {
                  "target": "ally",
                  "operations": [ { "op": "heal", "track": "hp", "amount": "5" } ]
                }
              },
              {
                "type": "character",
                "id": "dummy",
                "name": "Training Dummy",
                "vitals": { "tracks": { "hp": "100" } },
                "combat": { "xp": 10, "actions": [ { "action": "wait" } ] }
              },
              {
                "type": "combat",
                "id": "standard",
                "name": "Standard Combat",
                "track": "hp",
                "round_seconds": 6,
                "initiative_by": "creature",
                "initiative": "10",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "budget": [ { "id": "act", "per_turn": 1 } ],
                "defeated": "self.hp <= 0",
                "dead": "never",
                "actions": [ { "action": "wait" } ]
              },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "attributes": ["str"],
                "attribute_roll": "10",
                "starting": { "fighter": { "gp": "50" } }
              }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "reg-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "reg-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Reg Campaign",
              "provenance": "Test fixture",
              "requires": [
                { "id": "reg-rules", "version": ">=1.0.0" },
                { "id": "reg-art", "version": ">=1.0.0" }
              ]
            }
            """);

        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "encounter",
                "id": "drill",
                "name": "Drill",
                "members": [ { "character": "reg-rules:dummy", "count": 1 } ]
              },
              {
                "type": "event",
                "id": "drill_fight",
                "kind": "combat",
                "encounter": "drill",
                "combat": "reg-rules:standard"
              },
              {
                "type": "spell",
                "id": "summon_fight_spell",
                "name": "Summon Drill",
                "lists": { "reg-rules:fighter": 1 },
                "range": "self",
                "duration": "instant",
                "area": "self",
                "casting_time": "1 action",
                "description": "Triggers a fight event.",
                "field": { "target": "party", "event": "drill_fight" }
              },
              {
                "type": "item",
                "id": "fight_rod",
                "name": "Fight Rod",
                "kind": "tool",
                "weight": 1,
                "cost": 10,
                "currency": "reg-rules:gp",
                "charges": 2,
                "max_charges": 2,
                "rechargeable": true,
                "device_spell": {
                  "spell": "summon_fight_spell",
                  "contexts": ["field"]
                }
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Hero",
                "race": "reg-rules:human",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 50 } }, "pools": { "mana": { "current": 6, "max": 10 } } },
                "stats": { "str": 10 },
                "progression": {
                  "creation": "reg-rules:standard",
                  "levels": [ { "class": "reg-rules:fighter", "gain": 50 } ],
                  "experience": 0
                },
                "belongings": { "balances": { "gp": 50 } },
                "combat": { "control": "manual" }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Reg Campaign",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"],
                "inventory": { "shared": true, "columns": 4, "spaces": 8 }
              }
            ]
            """);

        ModuleSet loadedSet = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(loadedSet.IsValid, string.Join(Environment.NewLine, loadedSet.Diagnostics));
        RuleSet rules = loadedSet.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        // R12010-6: CanMerge distinguishes InscribedSpells and Conditions; Split refuses non-empty containers.
        Definition arrowsDef = rules.Find(DefinitionTypes.Item, "reg-rules:arrows", out _)!;
        Definition spellDef = rules.Find(DefinitionTypes.Spell, "reg-rules:arc_bolt", out _)!;
        Definition blessedDef = rules.Find(DefinitionTypes.Condition, "reg-rules:blessed", out _)!;
        Definition pouchDef = rules.Find(DefinitionTypes.Item, "reg-rules:stack_pouch", out _)!;

        ItemCopy plainArrows = ItemCopy.Default(arrowsDef);
        ItemCopy inscribedArrows = plainArrows.WithSpells([spellDef.QualifiedId]);
        ItemCopy blessedArrows = plainArrows.WithConditions([new ActiveCondition(blessedDef, ConditionExpiry.Permanent)]);
        Assert.False(ItemProperties.CanMerge(plainArrows, inscribedArrows));
        Assert.False(ItemProperties.CanMerge(plainArrows, blessedArrows));
        Assert.True(ItemProperties.CanMerge(inscribedArrows, ItemCopy.Default(arrowsDef).WithSpells([spellDef.QualifiedId])));
        Assert.True(ItemProperties.CanMerge(blessedArrows, ItemCopy.Default(arrowsDef).WithConditions([new ActiveCondition(blessedDef, ConditionExpiry.Permanent)])));

        ItemCopy filledPouch = ItemCopy.Default(pouchDef).PutInContainer(0, plainArrows);
        Assert.Throws<InvalidOperationException>(() => ItemProperties.Split(filledPouch, 1));

        // R12010-5: Split respects multi-cell 2D pack footprints (2x1 plank at cell 0 occupies cells 0 and 1).
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 101);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        Pack pack = runner.Packs.PackOf(state, state.Party[0]);
        pack.Put(0, ItemCopy.Default(rules.Find(DefinitionTypes.Item, "reg-rules:wide_plank", out _)!));
        pack.Put(2, ItemCopy.Default(arrowsDef));
        IReadOnlyList<PlayFact> splitRes = runner.Execute("split pack/3 4", DeterministicRandom.Shared);
        Assert.DoesNotContain(splitRes, f => f is RefusedFact);
        Assert.Equal(6, pack.CopyAt(2)!.Count);
        Assert.Null(pack.CopyAt(1)); // cell 1 is covered by the 2x1 plank at cell 0!
        Assert.Equal(4, pack.CopyAt(3)!.Count);

        // R12010-7: Default recharge (no hook, no force) refuses non-rechargeable finite_potion, allows rechargeable fight_rod.
        pack.Put(4, ItemCopy.Default(rules.Find(DefinitionTypes.Item, "reg-rules:finite_potion", out _)!));
        IReadOnlyList<PlayFact> finiteRc = runner.Execute("recharge 1 pack/5 1", DeterministicRandom.Shared);
        Assert.Contains(finiteRc, f => f is RefusedFact);
        Assert.Equal(1, pack.CopyAt(4)!.Charges);

        pack.Put(5, ItemCopy.Default(rules.Find(DefinitionTypes.Item, "reg-camp:fight_rod", out _)!).WithCharges(1));
        IReadOnlyList<PlayFact> rodRc = runner.Execute("recharge 1 pack/6 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(rodRc, f => f is RefusedFact);
        Assert.Equal(2, pack.CopyAt(5)!.Charges);

        // R12010-4 (field): expr_rod has level=2, power="item.level + 1" (=3), max_power="item.level + 2" (=4).
        pack.Put(6, ItemCopy.Default(rules.Find(DefinitionTypes.Item, "reg-rules:expr_rod", out _)!));
        IReadOnlyList<PlayFact> exprField = runner.Execute("use 1 pack/7 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(exprField, f => f is RefusedFact);
        // Default power = item.level + 1 = 3 -> heals 3 * 2 = 6 HP (20 -> 26), spends 1 charge (5 -> 4).
        Assert.Equal(26m, state.Party[0].Tracks["hp"].Current);
        Assert.Equal(4, pack.CopyAt(6)!.Charges);

        // R12010-2: fight_rod's field.event starts a manual fight; charge MUST be spent BEFORE combat snapshots the pack!
        IReadOnlyList<PlayFact> startFightUse = runner.Execute("use 1 pack/6", DeterministicRandom.Shared);
        Assert.DoesNotContain(startFightUse, f => f is RefusedFact);
        Assert.Equal(1, pack.CopyAt(5)!.Charges);
        CombatObservation? fightObs = runner.Fights.ObserveCombat(DeterministicRandom.Shared);
        Assert.NotNull(fightObs);
        // Save mid-combat and verify the combat snapshot's copy of fight_rod has charges=1 (not 2)!
        string midSave = SaveFile.ToJson(runner.State, loadedSet);
        Assert.Contains("\"charges\": 1", midSave, StringComparison.Ordinal);

        // Now test R12010-3 and R12010-4 in combat using fresh campaign with combat rods in pack:
        CampaignState combatState = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 102);
        CampaignRunner combatRunner = new(rules, combatState);
        combatRunner.Begin(DeterministicRandom.Shared);
        Pack combatPack = combatRunner.Packs.PackOf(combatState, combatState.Party[0]);
        combatPack.Put(0, ItemCopy.Default(rules.Find(DefinitionTypes.Item, "reg-rules:known_gated_rod", out _)!));
        combatPack.Put(1, ItemCopy.Default(rules.Find(DefinitionTypes.Item, "reg-rules:mana_capped_rod", out _)!));
        combatPack.Put(2, ItemCopy.Default(rules.Find(DefinitionTypes.Item, "reg-rules:expr_rod", out _)!));
        combatPack.Put(3, ItemCopy.Default(rules.Find(DefinitionTypes.Item, "reg-rules:expr_multi_rod", out _)!));

        // Start fight directly via run_event using fight_rod:
        combatPack.Put(4, ItemCopy.Default(rules.Find(DefinitionTypes.Item, "reg-camp:fight_rod", out _)!));
        combatRunner.Execute("use 1 pack/5", DeterministicRandom.Shared);
        CombatObservation? cObs = combatRunner.Fights.ObserveCombat(DeterministicRandom.Shared);
        Assert.NotNull(cObs);
        string heroId = cObs!.ActiveActorId!;

        // R12010-3a: known_gated_rod (ignore_known: false, ignore_costs: true) is NOT offered because Hero doesn't know arc_bolt!
        Assert.DoesNotContain(cObs.PendingDecision!.Actions, a => a.Name == "Known Gated Rod");

        // R12010-3b: mana_capped_rod (ignore_known: true, ignore_costs: false, max_power: 2) IS offered with PowerMax=2 (not spell's 4),
        // refuses Power=3, and accepts Power=2 spending 4 mana (6 -> 2) and 1 charge!
        CombatActionChoice manaRod = cObs.PendingDecision.Actions.Single(a => a.Name == "Mana Capped Rod");
        Assert.Equal(2, manaRod.PowerMax);
        string dummyId = manaRod.Targets.Single().Id;
        CampaignCombatCommandResult overCap = combatRunner.Fights.SubmitCombat(
            new CombatCommand.UseAction(heroId, manaRod.Id, [dummyId], null, Power: 3),
            DeterministicRandom.Shared);
        Assert.False(overCap.Accepted);

        CampaignCombatCommandResult validManaRod = combatRunner.Fights.SubmitCombat(
            new CombatCommand.UseAction(heroId, manaRod.Id, [dummyId], null, Power: 2),
            DeterministicRandom.Shared);
        Assert.True(validManaRod.Accepted, validManaRod.Reason ?? "mana_capped_rod failed");
        Assert.Equal(94m, validManaRod.Observation.Combatants.Single(c => c.Id == dummyId).Tracks["hp"]);

        // On the next round, only 2 mana remain so mana_capped_rod at Power=2 (cost 4 mana) MUST be refused,
        // proving ignore_costs: false deducted mana on the previous cast!
        CombatObservation? cObsManaCheck = combatRunner.Fights.ObserveCombat(DeterministicRandom.Shared);
        CombatActionChoice manaRod2 = cObsManaCheck!.PendingDecision!.Actions.Single(a => a.Name == "Mana Capped Rod");
        CampaignCombatCommandResult outOfMana = combatRunner.Fights.SubmitCombat(
            new CombatCommand.UseAction(heroId, manaRod2.Id, [dummyId], null, Power: 2),
            DeterministicRandom.Shared);
        Assert.False(outOfMana.Accepted);

        // R12010-4 (combat direct + max_targets): expr_rod has PowerMin=2, PowerDefault=3, PowerMax=4 from item.level=2!
        CombatActionChoice exprRod = cObsManaCheck.PendingDecision.Actions.Single(a => a.Name == "Scaled Rod");
        Assert.Equal(2, exprRod.PowerMin);
        Assert.Equal(3, exprRod.PowerDefault);
        Assert.Equal(4, exprRod.PowerMax);
        CampaignCombatCommandResult exprRes = combatRunner.Fights.SubmitCombat(
            new CombatCommand.UseAction(heroId, exprRod.Id, [dummyId], null, Power: 4),
            DeterministicRandom.Shared);
        Assert.True(exprRes.Accepted, exprRes.Reason ?? "expr_rod failed");
        // Power 4 * 3 = 12 damage (94 -> 82).
        Assert.Equal(82m, exprRes.Observation.Combatants.Single(c => c.Id == dummyId).Tracks["hp"]);

        // R12010-4 (combat max_targets two-step): expr_multi_rod has PowerDefault=3, PowerMax=4 from item.level=2!
        CombatObservation? cObs3 = combatRunner.Fights.ObserveCombat(DeterministicRandom.Shared);
        CombatActionChoice multiRod = cObs3!.PendingDecision!.Actions.Single(a => a.Name == "Scaled Multi Rod");
        Assert.Equal(2, multiRod.PowerMin);
        Assert.Equal(3, multiRod.PowerDefault);
        Assert.Equal(4, multiRod.PowerMax);
        CampaignCombatCommandResult step1 = combatRunner.Fights.SubmitCombat(
            new CombatCommand.UseAction(heroId, multiRod.Id, [], null, Power: 4),
            DeterministicRandom.Shared);
        Assert.True(step1.Accepted, step1.Reason ?? "multi_rod step1 failed");
        Assert.Equal(CombatDecisionKind.Targets, step1.Observation.PendingDecision!.Kind);
        CampaignCombatCommandResult step2 = combatRunner.Fights.SubmitCombat(
            new CombatCommand.UseAction(heroId, multiRod.Id, [dummyId], null),
            DeterministicRandom.Shared);
        Assert.True(step2.Accepted, step2.Reason ?? "multi_rod step2 failed");
        // Power 4 * 2 = 8 damage (82 -> 74).
        Assert.Equal(74m, step2.Observation.Combatants.Single(c => c.Id == dummyId).Tracks["hp"]);
    }

    [Fact]
    public void ItemCopyReviewRegressions_R12010_Round3()
    {
        using TempModules scratch = new();
        scratch.Manifest("r3-art", """
            { "format": 1, "id": "r3-art", "kind": "assets", "version": "1.0.0", "title": "R3 Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "r3-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "r3-rules", "kind": "ruleset", "version": "1.0.0", "title": "R3 Rules", "requires": [], "provenance": "Test fixture" }
            """);

        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "track", "id": "mana", "name": "Mana", "min": 0, "max": "10", "start": "2" },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 20 },
              {
                "type": "class",
                "id": "cleric",
                "name": "Cleric",
                "levels": [ { "xp": 0, "hp": "50" } ]
              },
              {
                "type": "action",
                "id": "wait",
                "name": "Wait",
                "cost": { "act": 1 },
                "target": "self",
                "always": []
              },
              {
                "type": "action",
                "id": "salve_act",
                "name": "Apply Salve",
                "cost": { "act": 1 },
                "target": "ally",
                "always": [ { "op": "heal", "track": "hp", "to": "target", "amount": "1" } ]
              },
              {
                "type": "action",
                "id": "tool_act",
                "name": "Ring Bell",
                "cost": { "act": 1 },
                "target": "self",
                "always": []
              },
              {
                "type": "action",
                "id": "mana_bolt_act",
                "name": "Mana Bolt",
                "cost": { "act": 1 },
                "target": "enemy",
                "max_targets": "self.mana",
                "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "5" } ]
              },
              {
                "type": "spell",
                "id": "mana_bolt",
                "name": "Mana Bolt",
                "lists": { "cleric": 1 },
                "range": "medium",
                "duration": "instant",
                "area": "self.mana creatures",
                "casting_time": "1 action",
                "description": "Costs 1 mana; hits up to remaining self.mana targets.",
                "cost": { "mana": "1" },
                "effect": { "action": "mana_bolt_act" }
              },
              {
                "type": "item",
                "id": "heal_salve",
                "name": "Heal Salve",
                "kind": "misc",
                "weight": 0.5,
                "cost": 10,
                "currency": "gp",
                "charges": 1,
                "combat_use": { "action": { "action": "salve_act" } }
              },
              {
                "type": "item",
                "id": "reusable_bell",
                "name": "Reusable Bell",
                "kind": "tool",
                "weight": 0.5,
                "cost": 10,
                "currency": "gp",
                "combat_use": { "action": { "action": "tool_act" } }
              },
              {
                "type": "character",
                "id": "dummy",
                "name": "Dummy",
                "vitals": { "tracks": { "hp": "100" } },
                "combat": { "xp": 10, "actions": [ { "action": "wait" } ] }
              },
              {
                "type": "combat",
                "id": "standard",
                "name": "Standard",
                "initiative": "10",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "track": "hp",
                "round_seconds": 6,
                "budget": [ { "id": "act", "per_turn": 1 } ],
                "defeated": "self.hp <= 0",
                "dead": "never",
                "actions": [ { "action": "wait" } ]
              },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "attributes": ["str"],
                "attribute_roll": "10",
                "starting": { "cleric": { "gp": "50" } }
              }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "r3-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "r3-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "R3 Campaign",
              "provenance": "Test fixture",
              "requires": [
                { "id": "r3-rules", "version": ">=1.0.0" },
                { "id": "r3-art", "version": ">=1.0.0" }
              ],
              "scripts": {
                "files": ["scripts/r3.ts"],
                "state": {}
              }
            }
            """);

        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "last_use", "value_type": "text", "initial": "\"\"" },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "encounter",
                "id": "pair",
                "name": "Pair",
                "members": [ { "character": "r3-rules:dummy", "count": 2 } ]
              },
              {
                "type": "event",
                "id": "pair_fight",
                "kind": "combat",
                "encounter": "pair",
                "combat": "r3-rules:standard"
              },
              {
                "type": "character",
                "id": "alice",
                "name": "Alice",
                "race": "r3-rules:human",
                "vitals": { "tracks": { "hp": { "current": 40, "max": 50 }, "mana": { "current": 2, "max": 10 } } },
                "stats": { "str": 10 },
                "progression": {
                  "creation": "r3-rules:standard",
                  "levels": [ { "class": "r3-rules:cleric", "gain": 50 } ],
                  "experience": 0
                },
                "belongings": { "balances": { "gp": 50 } },
                "spells": { "known": ["r3-rules:mana_bolt"] },
                "combat": { "control": "manual" }
              },
              {
                "type": "character",
                "id": "bob",
                "name": "Bob",
                "race": "r3-rules:human",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 50 }, "mana": { "current": 2, "max": 10 } } },
                "stats": { "str": 10 },
                "progression": {
                  "creation": "r3-rules:standard",
                  "levels": [ { "class": "r3-rules:cleric", "gain": 50 } ],
                  "experience": 0
                },
                "belongings": { "balances": { "gp": 50 } },
                "spells": { "known": ["r3-rules:mana_bolt"] },
                "combat": { "control": "manual" }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "R3 Campaign",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["alice", "bob"],
                "inventory": { "shared": false, "spaces": 12 }
              }
            ]
            """);

        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "r3.ts"), """
            command("start-pair", () => {
                op({ op: "run_event", event: "r3-camp:pair_fight" });
            });

            hook("item.use", {
                when: (q) => q.item === "r3-rules:heal_salve" || q.item === "r3-rules:reusable_bell",
                run: (q) => {
                    op({ op: "set_variable", variable: "r3-camp:last_use", value: `${q.context} target ${party().members.find(member => member.id === q.target)?.id ?? "unknown"} place ${q.place}` });
                    if (q.context !== "combat") {
                        return true as const;
                    }
                    if (q.item === "r3-rules:heal_salve") {
                        // Target recipient (Bob!) while passing q.place (Alice's pack:0) AND repeating after depletion:
                        op({
                            op: "apply",
                            creature: q.target,
                            operations: [
                                { op: "heal", track: "r3-rules:hp", amount: "10" },
                                { op: "set_item_state", place: q.place, state: "charges", value: "0" },
                                { op: "set_item_state", place: q.place, state: "charges", value: "0" }
                            ]
                        });
                        return true as const;
                    }
                    // R12010-10: writing charges=0 and count=0 on an uncharged, unstackable tool must be a no-op!
                    op({
                        op: "apply",
                        creature: q.actor.id,
                        operations: [
                            { op: "set_item_state", place: q.place, state: "charges", value: "0" },
                            { op: "set_item_state", place: q.place, state: "count", value: "0" }
                        ]
                    });
                    return true as const;
                },
            });
            """);

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        // Test 1 (R12010-8 & R12010-10): individual packs with salve at cell 0 for BOTH Alice and Bob, plus reusable_bell at cell 1 for Alice.
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 201);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        Definition salveDef = rules.Find(DefinitionTypes.Item, "r3-rules:heal_salve", out _)!;
        Definition bellDef = rules.Find(DefinitionTypes.Item, "r3-rules:reusable_bell", out _)!;
        state.Party[0].Pack.Put(0, ItemCopy.Default(salveDef));
        state.Party[0].Pack.Put(1, ItemCopy.Default(bellDef));
        state.Party[1].Pack.Put(0, ItemCopy.Default(salveDef));

        // R12106-2: using a cell of someone else's pack names the pack it is in, whatever order the party is in.
        Character bob = state.Party[1];
        bob.Pack.Put(2, ItemCopy.Default(bellDef));
        void AssertUsesBobsBell(string command)
        {
            string place = EntityPlace.PackItem(bob.Id, 2).Key;
            state.Variables["last_use"] = Value.Of("");
            runner.Execute(command, DeterministicRandom.Shared);
            Assert.Equal($"field target {bob.Id} place {place}", state.Variables["last_use"].Text);
            Assert.True(EntityPlace.TryParse(place, out EntityPlace? parsed));
            Assert.Same(bellDef, runner.Packs.PackOf(state, state.Party.Single(member => member.Id == parsed!.CharacterId)).CopyAt(parsed!.Index)?.Item);
        }

        AssertUsesBobsBell("use 1 2/pack/3 2");
        runner.Execute("reorder 2 1", DeterministicRandom.Shared);
        Assert.Same(bob, state.Party[0]);
        AssertUsesBobsBell("use 2 1/pack/3 1");
        runner.Execute("reorder 2 1", DeterministicRandom.Shared);
        bob.Pack.RemoveAt(2);

        runner.Execute("start-pair", DeterministicRandom.Shared);
        CombatObservation? obs1 = runner.Fights.ObserveCombat(DeterministicRandom.Shared);
        Assert.NotNull(obs1);
        string aliceId = obs1!.ActiveActorId!;
        string bobId = obs1.Combatants.Single(c => c.Name == "Bob").Id;

        // Alice uses her salve on Bob -> Alice's salve is spent, Bob is healed (20 -> 30), Bob's salve at pack:0 is STILL intact!
        CombatActionChoice salveChoice = obs1.PendingDecision!.Actions.Single(a => a.Name == "Heal Salve");
        CampaignCombatCommandResult salveRes = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(aliceId, salveChoice.Id, [bobId], null),
            DeterministicRandom.Shared);
        Assert.True(salveRes.Accepted, salveRes.Reason ?? "salve failed");
        // R12106-1: in a fight the hook names a party member by the ID it has outside one, which is its only one.
        Assert.Equal(bob.Id, bobId);
        Assert.StartsWith($"combat target {bob.Id} place combat:", state.Variables["last_use"].Text, StringComparison.Ordinal);
        Assert.Equal(30m, salveRes.Observation.Combatants.Single(c => c.Id == bobId).Tracks["hp"]);

        // Now it is Bob's turn -> Bob MUST still have his Heal Salve available!
        CombatObservation obsBob = salveRes.Observation;
        Assert.Equal(bobId, obsBob.ActiveActorId);
        Assert.Contains(obsBob.PendingDecision!.Actions, a => a.Name == "Heal Salve");

        // R12010-9 (staged): Bob casts Mana Bolt with 2 mana and NO explicit targets -> pays 1 mana first (leaving 1), so MaximumTargets == 1!
        CombatActionChoice bobBolt = obsBob.PendingDecision.Actions.Single(a => a.Name == "Mana Bolt");
        CampaignCombatCommandResult stagedRes = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(bobId, bobBolt.Id, [], null),
            DeterministicRandom.Shared);
        Assert.True(stagedRes.Accepted, stagedRes.Reason ?? "staged mana bolt failed");
        Assert.Equal(CombatDecisionKind.Targets, stagedRes.Observation.PendingDecision!.Kind);
        Assert.Equal(1, stagedRes.Observation.PendingDecision.MaximumTargets);
        string dummy1Id = stagedRes.Observation.PendingDecision.Actions[0].Targets[0].Id;
        string dummy2Id = stagedRes.Observation.PendingDecision.Actions[0].Targets[1].Id;
        CampaignCombatCommandResult stagedFinish = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(bobId, bobBolt.Id, [dummy1Id], null),
            DeterministicRandom.Shared);
        Assert.True(stagedFinish.Accepted, stagedFinish.Reason ?? "staged finish failed");

        // Round 2: Alice's turn -> Alice's Heal Salve is GONE, Reusable Bell is present!
        // First test R12010-10: Alice uses Reusable Bell (hook sets absent charges=0 & count=0), then on round 3 Bell MUST STILL BE PRESENT!
        CombatObservation obsAlice2 = stagedFinish.Observation;
        Assert.Equal(aliceId, obsAlice2.ActiveActorId);
        Assert.DoesNotContain(obsAlice2.PendingDecision!.Actions, a => a.Name == "Heal Salve");
        CombatActionChoice bellChoice = obsAlice2.PendingDecision.Actions.Single(a => a.Name == "Reusable Bell");
        CampaignCombatCommandResult bellRes = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(aliceId, bellChoice.Id, [aliceId], null),
            DeterministicRandom.Shared);
        Assert.True(bellRes.Accepted, bellRes.Reason ?? "bell failed");

        // Bob waits on round 2:
        CombatActionChoice bobWait = bellRes.Observation.PendingDecision!.Actions.Single(a => a.Name == "Wait");
        CampaignCombatCommandResult afterBobWait = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(bobId, bobWait.Id, [bobId], null),
            DeterministicRandom.Shared);
        Assert.True(afterBobWait.Accepted);

        // Round 3: Alice STILL has Reusable Bell (R12010-10!), AND test R12010-9 (direct explicit targets):
        // Alice has 2 mana; casting Mana Bolt with BOTH dummies explicitly MUST only damage 1 (cap == 1 after paying 1 mana, matching staged!).
        CombatObservation obsAlice3 = afterBobWait.Observation;
        Assert.Equal(aliceId, obsAlice3.ActiveActorId);
        Assert.Contains(obsAlice3.PendingDecision!.Actions, a => a.Name == "Reusable Bell");

        CombatActionChoice aliceBolt = obsAlice3.PendingDecision.Actions.Single(a => a.Name == "Mana Bolt");
        decimal d1Before = obsAlice3.Combatants.Single(c => c.Id == dummy1Id).Tracks["hp"]!.Value;
        decimal d2Before = obsAlice3.Combatants.Single(c => c.Id == dummy2Id).Tracks["hp"]!.Value;
        CampaignCombatCommandResult directBolt = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(aliceId, aliceBolt.Id, [dummy1Id, dummy2Id], null),
            DeterministicRandom.Shared);
        Assert.True(directBolt.Accepted, directBolt.Reason ?? "direct mana bolt failed");
        decimal d1After = directBolt.Observation.Combatants.Single(c => c.Id == dummy1Id).Tracks["hp"]!.Value;
        decimal d2After = directBolt.Observation.Combatants.Single(c => c.Id == dummy2Id).Tracks["hp"]!.Value;
        // Cap evaluated AFTER paying 1 mana -> 1 target hit (5 total damage across both dummies, NOT 10)!
        Assert.Equal(5m, (d1Before - d1After) + (d2Before - d2After));
    }

    private static string RepoRoot
    {
        get
        {
            DirectoryInfo? dir = new(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AGENTS.md")))
            {
                dir = dir.Parent;
            }

            return dir?.FullName ?? Directory.GetCurrentDirectory();
        }
    }

    private static void WriteItemFixture(TempModules scratch)
    {
        scratch.Manifest("itm-art", """
            { "format": 1, "id": "itm-art", "kind": "assets", "version": "1.0.0", "title": "Item Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "itm-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            {
              "format": 1,
              "id": "itm-rules",
              "kind": "ruleset",
              "version": "1.0.0",
              "title": "Item Rules",
              "requires": [],
              "provenance": "Test fixture"
            }
            """);

        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "slot", "id": "hand", "name": "Hand", "kinds": ["weapon", "tool"], "count": 1 },
              {
                "type": "advancement",
                "id": "adv",
                "name": "Standard",
                "experience": "class",
                "max_level": 20
              },
              {
                "type": "class",
                "id": "explorer",
                "name": "Explorer",
                "levels": [
                  { "xp": 0, "hp": "50" },
                  { "xp": 1000, "hp": "10" }
                ]
              },
              {
                "type": "action",
                "id": "wait",
                "name": "Wait",
                "cost": { "act": 1 },
                "target": "self",
                "always": []
              },
              {
                "type": "action",
                "id": "pulse_heal_act",
                "name": "Heal Pulse",
                "cost": { "act": 1 },
                "target": "ally",
                "always": [ { "op": "heal", "track": "hp", "to": "target", "amount": "spell.power * 5" } ]
              },
              {
                "type": "action",
                "id": "bomb_act",
                "name": "Throw Bomb",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "1" } ]
              },
              {
                "type": "spell",
                "id": "heal_pulse",
                "name": "Heal Pulse",
                "lists": { "explorer": 1 },
                "range": "touch",
                "duration": "instant",
                "area": "1 creature",
                "casting_time": "1 action",
                "description": "Restores 5 HP per power level.",
                "power": { "min": 1, "max": "4", "default": "1" },
                "effect": { "action": "pulse_heal_act" },
                "field": {
                  "target": "ally",
                  "operations": [
                    { "op": "heal", "track": "hp", "amount": "spell.power * 5" }
                  ]
                }
              },
              {
                "type": "item",
                "id": "bolts",
                "name": "Quarrel Bolts",
                "kind": "misc",
                "weight": 0.5,
                "stackable": true,
                "initial_count": 12,
                "max_stack": 15,
                "cost": 5,
                "currency": "gp"
              },
              {
                "type": "item",
                "id": "wand_heal",
                "name": "Wand of Healing",
                "kind": "tool",
                "weight": 1,
                "charges": 2,
                "max_charges": 4,
                "rechargeable": true,
                "level": 2,
                "cost": 100,
                "currency": "gp",
                "device_spell": {
                  "spell": "heal_pulse",
                  "power": 2,
                  "min_power": 1,
                  "max_power": 4,
                  "charges_per_cast": 1,
                  "contexts": ["field", "combat"]
                }
              },
              {
                "type": "item",
                "id": "mystery_orb",
                "name": "Crystal Orb",
                "unknown_name": "Strange Orb",
                "kind": "misc",
                "weight": 1,
                "level": 3,
                "cost": 50,
                "currency": "gp"
              },
              {
                "type": "item",
                "id": "brittle_rod",
                "name": "Brittle Rod",
                "kind": "tool",
                "weight": 1,
                "charges": 1,
                "max_charges": 3,
                "rechargeable": true,
                "level": 5,
                "cost": 80,
                "currency": "gp"
              },
              {
                "type": "item",
                "id": "relic_key",
                "name": "Relic Key",
                "kind": "misc",
                "weight": 0.5,
                "cost": 10,
                "currency": "gp"
              },
              {
                "type": "item",
                "id": "combat_bomb",
                "name": "Spark Bomb",
                "kind": "misc",
                "weight": 1,
                "charges": 1,
                "cost": 20,
                "currency": "gp",
                "combat_use": {
                  "action": { "action": "bomb_act" }
                }
              },
              {
                "type": "character",
                "id": "dummy",
                "name": "Training Dummy",
                "vitals": { "tracks": { "hp": "100" } },
                "combat": { "xp": 10, "actions": [ { "action": "wait" } ] }
              },
              {
                "type": "combat",
                "id": "standard",
                "name": "Standard Combat",
                "track": "hp",
                "round_seconds": 6,
                "initiative_by": "creature",
                "initiative": "10",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "budget": [ { "id": "act", "per_turn": 1 } ],
                "defeated": "self.hp <= 0",
                "dead": "never",
                "actions": [ { "action": "wait" } ]
              },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "attributes": ["str"],
                "attribute_roll": "10",
                "starting": { "explorer": { "gp": "50" } }
              }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "itm-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "itm-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Item Campaign",
              "provenance": "Test fixture",
              "requires": [
                { "id": "itm-rules", "version": ">=1.0.0" },
                { "id": "itm-art", "version": ">=1.0.0" }
              ],
              "scripts": {
                "files": ["scripts/items.ts"],
                "state": {}
              }
            }
            """);

        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "last_combat_item", "value_type": "text", "initial": "\"\"" },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "encounter",
                "id": "drill",
                "name": "Drill",
                "members": [ { "character": "itm-rules:dummy", "count": 1 } ]
              },
              {
                "type": "event",
                "id": "drill_fight",
                "kind": "combat",
                "encounter": "drill",
                "combat": "itm-rules:standard"
              },
              {
                "type": "character",
                "id": "rowan",
                "name": "Rowan",
                "race": "itm-rules:human",
                "vitals": { "tracks": { "hp": { "current": 15, "max": 50 } } },
                "stats": { "str": 10 },
                "progression": {
                  "creation": "itm-rules:standard",
                  "levels": [ { "class": "itm-rules:explorer", "gain": 50 } ],
                  "experience": 0
                },
                "belongings": { "balances": { "gp": 50 } },
                "combat": { "control": "manual" }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Item Campaign",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["rowan"],
                "inventory": { "shared": true, "spaces": 18 }
              }
            ]
            """);

        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "items.ts"), """
            command("inspect-copies", () => {
                const list = items_in("pack");
                for (const c of list) {
                    say(`${c.id.split(":")[1]}=${c.count}/${c.level === null ? "null" : c.level}`);
                }
            });

            command("start-fight", () => {
                op({ op: "run_event", event: "itm-camp:drill_fight" });
            });

            hook("item.use", {
                when: (q) => q.item === "itm-rules:relic_key" || (q.context === "combat" && q.item === "itm-rules:combat_bomb"),
                run: (q) => {
                    if (q.item === "itm-rules:relic_key") {
                        say(`relic:${q.context}:${q.power}`);
                        return true as const;
                    }
                    const r = roll(6);
                    op({ op: "set_variable", variable: "itm-camp:last_combat_item", value: `${q.context}:${q.item}:pre=${q.charges}:roll=${r}` });
                    op({ op: "apply", creature: q.actor!.id, do: { op: "set_item_state", place: q.place, state: "charges", value: "0" } });
                    return true as const;
                },
            });

            hook("item.identify", (q) => {
                if (q.context === "fail_ctx") {
                    say(`identify_failed:level=${q.level}`);
                    return true;
                }
                if (q.context === "field") {
                    op({ op: "identify_item", member: q.actor!.id, place: q.place, force: true });
                    say(`identify_ok:level=${q.level}`);
                    return true;
                }
                return false;
            });

            hook("item.recharge", (q) => {
                if (q.context === "risk_fail") {
                    say(`recharge_failed:${q.item.split(":")[1]}`);
                    return true;
                }
                if (q.context === "shatter") {
                    op({ op: "recharge_item", member: q.actor!.id, place: q.place, destroy: true, force: true });
                    say(`recharge_destroyed:${q.item.split(":")[1]}`);
                    return true;
                }
                op({ op: "recharge_item", member: q.actor!.id, place: q.place, add: q.add > 0 ? q.add : undefined, force: true });
                return true;
            });
            """);
    }

    [Fact]
    public void PricedDeviceSpell_IgnoresLevelGateWhenIgnoreKnownTrue_AndUsesDeviceBoundsInFieldAndCombat()
    {
        // Covers R12010-3 (ignore_known: true, ignore_costs: false skips SpellAccess.LevelProblem in combat too)
        // and R12010-4 (field ItemUse passes devBounds to Spells.Cast so spell.max_power and bounds match combat).
        using TempModules scratch = new();
        scratch.Manifest("dv-art", """
            { "format": 1, "id": "dv-art", "kind": "assets", "version": "1.0.0", "title": "DV Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "dv-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "dv-rules", "kind": "ruleset", "version": "1.0.0", "title": "DV Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "track", "id": "mana", "name": "Mana", "min": 0, "max": "20", "start": "10" },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "novice", "name": "Novice", "levels": [ { "xp": 0, "hp": "40" } ] },
              { "type": "action", "id": "wait", "name": "Wait", "cost": { "act": 1 }, "target": "self", "always": [] },
              {
                "type": "action",
                "id": "high_bolt_act",
                "name": "High Bolt",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "spell.power + spell.max_power" } ]
              },
              {
                "type": "spell",
                "id": "high_mend",
                "name": "High Mend",
                "lists": { "novice": 5 },
                "min_level": 5,
                "range": "touch",
                "duration": "instant",
                "area": "1 creature",
                "casting_time": "1 action",
                "description": "High-level spell gated by min_level 5.",
                "cost": { "mana": "1" },
                "power": { "min": 1, "max": "4", "default": "1" },
                "effect": { "action": "high_bolt_act" },
                "field": {
                  "target": "ally",
                  "operations": [ { "op": "heal", "track": "hp", "amount": "spell.power + spell.max_power" } ]
                }
              },
              {
                "type": "item",
                "id": "high_wand",
                "name": "High Wand",
                "kind": "tool",
                "cost": 50,
                "currency": "gp",
                "weight": 1,
                "charges": 5,
                "device_spell": {
                  "spell": "high_mend",
                  "ignore_known": true,
                  "ignore_costs": false,
                  "min_power": 1,
                  "max_power": 6,
                  "power": 6,
                  "contexts": ["field", "combat"]
                }
              },
              {
                "type": "character",
                "id": "slime",
                "name": "Slime",
                "vitals": { "tracks": { "hp": "50" } },
                "combat": { "xp": 5, "actions": [ { "action": "wait" } ] }
              },
              {
                "type": "combat",
                "id": "standard",
                "name": "Standard",
                "initiative": "10",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "track": "hp",
                "round_seconds": 6,
                "budget": [ { "id": "act", "per_turn": 1 } ],
                "defeated": "self.hp <= 0",
                "dead": "never",
                "actions": [ { "action": "wait" } ]
              },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "novice": { "gp": "10" } } }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "dv-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "dv-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "DV Camp",
              "provenance": "Test fixture",
              "requires": [
                { "id": "dv-rules", "version": ">=1.0.0" },
                { "id": "dv-art", "version": ">=1.0.0" }
              ]
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "area", "id": "yard", "name": "Yard", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              { "type": "encounter", "id": "slime_fight", "name": "Slime Fight", "members": [ { "character": "dv-rules:slime", "count": 1 } ] },
              { "type": "event", "id": "start_slime", "kind": "combat", "encounter": "slime_fight", "combat": "dv-rules:standard" },
              {
                "type": "character",
                "id": "rookie",
                "name": "Rookie",
                "race": "dv-rules:human",
                "vitals": { "tracks": { "hp": { "current": 10, "max": 40 }, "mana": { "current": 10, "max": 20 } } },
                "stats": { "str": 10 },
                "progression": {
                  "creation": "dv-rules:standard",
                  "levels": [ { "class": "dv-rules:novice", "gain": 40 } ],
                  "experience": 0
                },
                "belongings": { "balances": { "gp": 10 }, "equipment": [ { "item": "dv-rules:high_wand" } ] },
                "combat": { "control": "manual" }
              },
              { "type": "campaign", "id": "main", "name": "DV Camp", "start": { "area": "yard", "entry": "start" }, "party": { "min": 1, "max": 4 }, "starting_party": ["rookie"] }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 41);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // 1. Field cast (R12010-4): device max_power=6 exceeds spell's own max_power=4, and spell.max_power=6!
        //    Default power=6 -> heals 6 + 6 = 12 HP (10 -> 22)!
        IReadOnlyList<PlayFact> useFacts = runner.Execute("use 1 high_wand 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(useFacts, f => f is RefusedFact);
        Assert.Equal(22m, state.Party[0].Tracks["hp"].Current);
        Assert.Equal(9m, state.Party[0].Tracks["mana"].Current);

        // 2. Combat cast (R12010-3 & R12010-4): level-1 Rookie has ignore_known=true, ignore_costs=false on a min_level=5 spell!
        //    Must be OFFERED and ACCEPTED in combat, dealing 6 + 6 = 12 damage (50 -> 38)!
        runner.RunEvent(rules.OfType(DefinitionTypes.Event).Single(e => e.QualifiedId == "dv-camp:start_slime"), DeterministicRandom.Shared);
        CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        CombatActionChoice wand = obs.PendingDecision!.Actions.Single(a => a.ItemId == "dv-rules:high_wand");
        Assert.Equal(6, wand.PowerMax);
        Assert.Equal(6, wand.PowerDefault);
        string slimeId = wand.Targets.Single().Id;
        CampaignCombatCommandResult res = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(obs.ActiveActorId!, wand.Id, [slimeId], null, Power: 6),
            DeterministicRandom.Shared);
        Assert.True(res.Accepted, res.Reason ?? "combat wand failed");
        Assert.Equal(38m, res.Observation.Combatants.Single(c => c.Side == 1).Tracks["hp"]);
        Assert.Equal(8m, res.Observation.Combatants.Single(c => c.Side == 0).Tracks["mana"]);
    }

    [Fact]
    public void DeviceSpell_HonorsZeroCapItemUseHook_PreparedSpellPolicy_AndAutomaticMaxTargetsCap()
    {
        // Covers R12010-12 (zero max_targets cap still invokes item.use before charge spend),
        // R12010-13 (priced device_spell respects prepares_spells prepared copies in combat just like field),
        // and R12010-14 (automatic controller pays before max_targets cap just like manual/scheduled turns).
        using TempModules scratch = new();
        scratch.Manifest("dp-art", """
            { "format": 1, "id": "dp-art", "kind": "assets", "version": "1.0.0", "title": "DP Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "dp-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "dp-rules", "kind": "ruleset", "version": "1.0.0", "title": "DP Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "track", "id": "mana", "name": "Mana", "min": 0, "max": "10", "start": "2" },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              {
                "type": "class", "id": "vancian", "name": "Vancian",
                "prepares_spells": true,
                "spell_slots": [ [1] ],
                "levels": [ { "xp": 0, "hp": "50" } ]
              },
              {
                "type": "class", "id": "spontaneous", "name": "Spontaneous",
                "levels": [ { "xp": 0, "hp": "50" } ]
              },
              { "type": "action", "id": "wait", "name": "Wait", "cost": { "act": 1 }, "target": "self", "always": [] },
              {
                "type": "action", "id": "capped_bolt_act", "name": "Capped Bolt", "cost": { "act": 1 }, "target": "all_enemies",
                "max_targets": "self.mana",
                "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "7" } ]
              },
              {
                "type": "spell", "id": "capped_bolt", "name": "Capped Bolt",
                "lists": { "vancian": 1, "spontaneous": 1 }, "range": "medium", "duration": "instant", "area": "enemies", "casting_time": "1 action", "description": "Capped bolt.",
                "cost": { "mana": "1" },
                "effect": { "action": "capped_bolt_act" }
              },
              {
                "type": "item", "id": "kept_wand", "name": "Kept Wand", "kind": "tool", "cost": 30, "currency": "gp", "weight": 1, "charges": 3,
                "device_spell": { "spell": "capped_bolt", "ignore_known": true, "ignore_costs": false, "contexts": ["combat"] }
              },
              {
                "type": "item", "id": "vancian_wand", "name": "Vancian Wand", "kind": "tool", "cost": 30, "currency": "gp", "weight": 1, "charges": 3,
                "device_spell": { "spell": "capped_bolt", "ignore_known": false, "ignore_costs": false, "contexts": ["combat"] }
              },
              {
                "type": "item", "id": "auto_wand", "name": "Auto Wand", "kind": "tool", "cost": 30, "currency": "gp", "weight": 1, "charges": 3,
                "device_spell": { "spell": "capped_bolt", "ignore_known": true, "ignore_costs": false, "contexts": ["combat"] }
              },
              { "type": "character", "id": "imp", "name": "Imp", "vitals": { "tracks": { "hp": "40" } }, "combat": { "xp": 5, "actions": [ { "action": "wait" } ] } },
              {
                "type": "combat", "id": "standard", "name": "Standard",
                "initiative": "10", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "track": "hp", "round_seconds": 6, "budget": [ { "id": "act", "per_turn": 1 } ], "defeated": "self.hp <= 0", "dead": "never",
                "actions": [ { "action": "wait" } ]
              },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "vancian": { "gp": "10" }, "spontaneous": { "gp": "10" } } }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "dp-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            { "format": 1, "id": "dp-camp", "kind": "campaign", "version": "1.0.0", "title": "DP Camp", "provenance": "Test fixture", "requires": [ { "id": "dp-rules", "version": ">=1.0.0" }, { "id": "dp-art", "version": ">=1.0.0" } ], "scripts": { "files": ["scripts/dp.ts"], "state": {} } }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "zero_cap_hook_fired", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "kept_live_charges", "value_type": "number", "initial": "-1" },
              { "type": "area", "id": "arena", "name": "Arena", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              { "type": "encounter", "id": "two_imps", "name": "Two Imps", "members": [ { "character": "dp-rules:imp", "count": 2 } ] },
              { "type": "event", "id": "start_imps", "kind": "combat", "encounter": "two_imps", "combat": "dp-rules:standard" },
              {
                "type": "character", "id": "zero_mage", "name": "Zero Mage", "race": "dp-rules:human",
                "vitals": { "tracks": { "hp": { "current": 50, "max": 50 }, "mana": { "current": 1, "max": 10 } } },
                "stats": { "str": 10 },
                "progression": {
                  "creation": "dp-rules:standard",
                  "levels": [ { "class": "dp-rules:spontaneous", "gain": 50 } ],
                  "experience": 0
                },
                "belongings": { "balances": { "gp": 10 }, "equipment": [ { "item": "dp-rules:kept_wand" } ] },
                "combat": { "control": "manual" }
              },
              {
                "type": "character", "id": "prep_mage", "name": "Prep Mage", "race": "dp-rules:human",
                "vitals": { "tracks": { "hp": { "current": 50, "max": 50 }, "mana": { "current": 5, "max": 10 } } },
                "stats": { "str": 10 },
                "progression": {
                  "creation": "dp-rules:standard",
                  "levels": [ { "class": "dp-rules:vancian", "gain": 50 } ],
                  "experience": 0
                },
                "belongings": { "balances": { "gp": 10 }, "equipment": [ { "item": "dp-rules:vancian_wand" } ] },
                "spells": { "known": ["dp-rules:capped_bolt"], "prepared": ["dp-rules:capped_bolt"] },
                "combat": { "control": "manual" }
              },
              {
                "type": "character", "id": "auto_mage", "name": "Auto Mage", "race": "dp-rules:human",
                "vitals": { "tracks": { "hp": { "current": 50, "max": 50 }, "mana": { "current": 2, "max": 10 } } },
                "stats": { "str": 10 },
                "progression": {
                  "creation": "dp-rules:standard",
                  "levels": [ { "class": "dp-rules:spontaneous", "gain": 50 } ],
                  "experience": 0
                },
                "belongings": { "balances": { "gp": 10 }, "equipment": [ { "item": "dp-rules:auto_wand" } ] },
                "combat": { "control": "automatic" }
              },
              { "type": "campaign", "id": "main", "name": "DP Camp", "start": { "area": "arena", "entry": "start" }, "party": { "min": 1, "max": 4 }, "starting_party": ["zero_mage", "prep_mage", "auto_mage"] }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "dp.ts"), """
            command("go", () => {
                op({ op: "run_event", event: "dp-camp:start_imps" });
            });

            command("check-kept-charges", () => {
                const z = combat_orders().find(o => o.name === "Zero Mage");
                if (z) {
                    op({ op: "set_variable", variable: "dp-camp:kept_live_charges", value: Number(z.item_charges["dp-rules:kept_wand"] ?? -1) });
                }
            });

            hook("item.use", {
                when: (q) => q.item === "dp-rules:kept_wand",
                run: () => {
                    op({ op: "set_variable", variable: "dp-camp:zero_cap_hook_fired", value: true });
                    return true as const;
                },
            });
            """);

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 67);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("go", DeterministicRandom.Shared);

        // 1. Zero Mage (1 mana) casts kept_wand (cost=1, max_targets=self.mana -> cap=0 after paying 1 mana):
        //    R12010-12: item.use MUST fire and preserve charge at 3 (NOT spend it)!
        CombatObservation obs1 = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        CombatActionChoice keptChoice = obs1.PendingDecision!.Actions.Single(a => a.ItemId == "dp-rules:kept_wand");
        List<string> impIds = keptChoice.Targets.Select(t => t.Id).ToList();
        CampaignCombatCommandResult r1 = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(obs1.ActiveActorId!, keptChoice.Id, impIds, null),
            DeterministicRandom.Shared);
        Assert.True(r1.Accepted, r1.Reason ?? "kept wand failed");
        Assert.True(state.Variables["zero_cap_hook_fired"].Boolean);
        runner.Execute("check-kept-charges", DeterministicRandom.Shared);
        Assert.Equal(3m, state.Variables["kept_live_charges"].Number);

        // 2. Prep Mage (Vancian, 1 prepared copy of capped_bolt, 5 mana):
        //    R12010-13: vancian_wand IS offered on round 1 -> casts and consumes the 1 prepared copy!
        CombatObservation obs2 = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Equal("Prep Mage", obs2.Combatants.Single(c => c.Id == obs2.ActiveActorId).Name);
        CombatActionChoice vancianChoice = obs2.PendingDecision!.Actions.Single(a => a.ItemId == "dp-rules:vancian_wand");
        CampaignCombatCommandResult r2 = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(obs2.ActiveActorId!, vancianChoice.Id, impIds, null),
            DeterministicRandom.Shared);
        Assert.True(r2.Accepted, r2.Reason ?? "vancian wand failed");

        // 3. Auto Mage (automatic, 2 mana, auto_wand): ran right after Prep Mage!
        //    R12010-14: paid 1 mana (2->1) BEFORE max_targets=self.mana, so hit ONLY 1 imp (not both)!
        //    After Prep Mage hit both imps (-7 each -> 33, 33), Auto Mage hit ONLY ONE imp (-7 -> 26, 33)!
        CombatObservation obs3 = r2.Observation;
        List<decimal> impHps = obs3.Combatants.Where(c => c.Side == 1).Select(c => c.Tracks["hp"]!.Value).OrderBy(v => v).ToList();
        Assert.Equal([26m, 33m], impHps);
        Assert.Equal(1m, obs3.Combatants.Single(c => c.Name == "Auto Mage").Tracks["mana"]);

        // 4. Round 2: Zero Mage waits -> Prep Mage's turn with 0 prepared copies left!
        //    R12010-13: vancian_wand MUST NOT be offered now that 0 prepared copies remain!
        CombatActionChoice zeroWait = obs3.PendingDecision!.Actions.Single(a => a.Name == "Wait");
        CampaignCombatCommandResult r3 = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(obs3.ActiveActorId!, zeroWait.Id, [obs3.ActiveActorId!], null),
            DeterministicRandom.Shared);
        Assert.True(r3.Accepted);
        Assert.Equal("Prep Mage", r3.Observation.Combatants.Single(c => c.Id == r3.Observation.ActiveActorId).Name);
        Assert.DoesNotContain(r3.Observation.PendingDecision!.Actions, a => a.ItemId == "dp-rules:vancian_wand");
    }
}
