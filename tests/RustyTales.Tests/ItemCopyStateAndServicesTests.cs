using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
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
        // Hook logged combat item use and consumed the bomb's single charge!
        Assert.Equal("combat:itm-rules:combat_bomb", reloaded.State.Variables["last_combat_item"].Text);
        CombatObservation? obs3 = reloaded.Fights.ObserveCombat(DeterministicRandom.Shared);
        Assert.NotNull(obs3);
        Assert.DoesNotContain(obs3!.PendingDecision!.Actions, a => a.Name == "Spark Bomb");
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
                "type": "monster",
                "id": "dummy",
                "name": "Training Dummy",
                "xp": 10,
                "tracks": { "hp": "100" },
                "actions": [ { "action": "wait" } ]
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
                "monsters": [ { "monster": "itm-rules:dummy", "count": 1 } ]
              },
              {
                "type": "event",
                "id": "drill_fight",
                "kind": "combat",
                "encounter": "drill",
                "combat": "itm-rules:standard"
              },
              {
                "type": "npc",
                "id": "rowan",
                "control": "manual",
                "character": {
                  "id": "rowan",
                  "name": "Rowan",
                  "race": "itm-rules:human",
                  "creation": "itm-rules:standard",
                  "levels": [ { "class": "itm-rules:explorer", "gain": 50 } ],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 15, "max": 50 } },
                  "balances": { "gp": 50 },
                  "equipment": [],
                  "conditions": []
                }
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

            hook("item.use", (q) => {
                if (q.item === "itm-rules:relic_key") {
                    say(`relic:${q.context}:${q.power}`);
                    return true;
                }
                if (q.context === "combat" && q.item === "itm-rules:combat_bomb") {
                    op({ op: "set_variable", variable: "itm-camp:last_combat_item", value: `${q.context}:${q.item}` });
                    return true;
                }
                return false;
            });

            hook("item.identify", (q) => {
                if (q.context === "fail_ctx") {
                    say(`identify_failed:level=${q.level}`);
                    return true;
                }
                if (q.context === "field") {
                    op({ op: "identify_item", member: q.actor_id, place: q.place, force: true });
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
                    op({ op: "recharge_item", member: q.actor_id, place: q.place, destroy: true, force: true });
                    say(`recharge_destroyed:${q.item.split(":")[1]}`);
                    return true;
                }
                op({ op: "recharge_item", member: q.actor_id, place: q.place, add: q.add > 0 ? q.add : undefined, force: true });
                return true;
            });
            """);
    }
}
