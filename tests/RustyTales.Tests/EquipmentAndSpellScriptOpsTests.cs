using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk.Scripts;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Focused tests for #11991: typed script operations `equip_item` / `unequip_item`
/// (by opaque EntityPlace handle, enforcing slot & curse rules) and field `cast_spell` / `memorise_spells`.
/// </summary>
public sealed class EquipmentAndSpellScriptOpsTests
{
    [Fact]
    public void EquipUnequipByEntityPlace_And_FieldCastMemoriseSpells_WorkAndEnforceRules()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        string rulesDir = Path.Combine(scratch.Root, "eqsp-rules");
        string campDir = Path.Combine(scratch.Root, "eqsp-camp");
        Directory.CreateDirectory(rulesDir);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));

        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        {
          "format": 1,
          "id": "eqsp-rules",
          "kind": "ruleset",
          "version": "1.0.0",
          "title": "Equipment & Spell Script Ops Rules",
          "requires": [],
          "provenance": "Test."
        }
        """);
        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
        [
          { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 20, "default": 10 },
          { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true, "min": 0 },
          { "type": "track", "id": "slots", "name": "Spell Slots", "max": "2", "min": 0 },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "race", "id": "human", "name": "Human" },
          { "type": "slot", "id": "hand", "name": "Hand", "kinds": ["weapon"], "count": 1 },
          { "type": "slot", "id": "ring", "name": "Ring", "kinds": ["ring"], "count": 2 },
          { "type": "item", "id": "sword", "name": "Sword", "kind": "weapon", "level": 1, "weight": 3, "cost": 10, "currency": "gold" },
          { "type": "item", "id": "band", "name": "Ring of Vim", "kind": "ring", "weight": 0.1, "cost": 10, "currency": "gold" },
          { "type": "item", "id": "hex_band", "name": "Hexed Ring", "kind": "ring", "cursed": true, "weight": 0.1, "cost": 10, "currency": "gold" },
          { "type": "item", "id": "heavy_axe", "name": "Heavy Axe", "kind": "weapon", "equip_when": "self.str >= 18", "weight": 10, "cost": 20, "currency": "gold" },
          {
            "type": "spell",
            "id": "mend",
            "name": "Mend",
            "lists": { "cleric": 1 },
            "range": "touch",
            "duration": "instant",
            "area": "1 creature",
            "casting_time": "1 action",
            "description": "Restores 5 HP.",
            "cost": { "slots": "1" },
            "field": {
              "target": "ally",
              "operations": [
                { "op": "heal", "track": "hp", "amount": "5" }
              ]
            }
          },
          {
            "type": "spell",
            "id": "ward",
            "name": "Ward",
            "lists": { "cleric": 1 },
            "range": "self",
            "duration": "instant",
            "area": "caster",
            "casting_time": "1 action",
            "description": "Restores 1 HP.",
            "cost": { "slots": "1" },
            "field": {
              "target": "self",
              "operations": [
                { "op": "heal", "track": "hp", "amount": "1" }
              ]
            }
          },
          {
            "type": "spell",
            "id": "forbidden_bolt",
            "name": "Forbidden Bolt",
            "lists": { "wizard": 1 },
            "range": "self",
            "duration": "instant",
            "area": "caster",
            "casting_time": "1 action",
            "description": "Wizard only.",
            "cost": { "slots": "1" },
            "field": {
              "target": "self",
              "operations": [
                { "op": "heal", "track": "hp", "amount": "1" }
              ]
            }
          },
          {
            "type": "class",
            "id": "cleric",
            "name": "Cleric",
            "prepares_spells": true,
            "levels": [
              { "xp": 0, "hp": "10" }
            ]
          },
          {
            "type": "class",
            "id": "wizard",
            "name": "Wizard",
            "prepares_spells": true,
            "levels": [
              { "xp": 0, "hp": "6" }
            ]
          },
          {
            "type": "character-creation",
            "id": "standard",
            "name": "Standard",
            "method": "array",
            "attributes": ["str"],
            "array": [10]
          },
          {
            "type": "advancement",
            "id": "standard",
            "name": "Standard",
            "kind": "experience",
            "experience": "class"
          }
        ]
        """);

        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "eqsp-camp",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Equipment & Spell Ops Campaign",
          "provenance": "Test.",
          "requires": [
            { "id": "eqsp-rules", "version": ">=1.0.0" },
            { "id": "tiny-art", "version": ">=0.1.0" }
          ],
          "scripts": {
            "files": ["scripts/ops.ts"]
          }
        }
        """);
        File.WriteAllText(Path.Combine(campDir, "defs.json"), """
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "EqSp Campaign",
            "start": { "area": "hall", "entry": "start" },
            "party": { "min": 1, "max": 4 },
            "starting_party": ["ada", "borin"]
          },
          {
            "type": "npc",
            "id": "ada",
            "character": {
              "id": "ada",
              "name": "Ada",
              "race": "eqsp-rules:human",
              "creation": "eqsp-rules:standard",
              "levels": [{ "class": "eqsp-rules:cleric", "gain": 10 }],
              "experience": 0,
              "attributes": { "str": 10 },
              "tracks": { "hp": { "current": 10, "max": 10 }, "slots": { "current": 2, "max": 2 } },
              "balances": { "gold": 0 },
              "spells": ["eqsp-rules:mend", "eqsp-rules:ward"],
              "memorised": ["eqsp-rules:mend"],
              "equipment": [
                { "item": "eqsp-rules:hex_band", "cursed": true }
              ],
              "conditions": []
            }
          },
          {
            "type": "npc",
            "id": "borin",
            "character": {
              "id": "borin",
              "name": "Borin",
              "race": "eqsp-rules:human",
              "creation": "eqsp-rules:standard",
              "levels": [{ "class": "eqsp-rules:cleric", "gain": 10 }],
              "experience": 0,
              "attributes": { "str": 10 },
              "tracks": { "hp": { "current": 3, "max": 10 }, "slots": { "current": 2, "max": 2 } },
              "balances": { "gold": 0 },
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "area",
            "id": "hall",
            "name": "Hall",
            "map": ["+--+", "|  |", "+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "north" } }
          }
        ]
        """);
        File.WriteAllText(Path.Combine(campDir, "scripts", "ops.ts"), """
        command("seed-pack", () => {
          op({ op: "apply", do: { op: "give_item", item: "eqsp-rules:sword", state: { level: "1" } } });
          op({ op: "apply", do: { op: "give_item", item: "eqsp-rules:sword", state: { level: "5" } } });
          op({ op: "apply", do: { op: "give_item", item: "eqsp-rules:band" } });
          op({ op: "apply", do: { op: "give_item", item: "eqsp-rules:heavy_axe" } });
        });

        command("equip-lv5-sword", () => {
          const copies = items_in("pack");
          const lv5 = copies.find(c => c.id === "eqsp-rules:sword" && c.state["level"] === 5);
          if (!lv5) {
            say("missing-lv5");
            return;
          }
          op({ op: "equip_item", member: "ada", place: lv5.place });
        });

        command("equip-band-slot2", () => {
          const copies = items_in("pack");
          const band = copies.find(c => c.id === "eqsp-rules:band");
          if (!band) {
            say("missing-band");
            return;
          }
          op({ op: "equip_item", member: "ada", place: band.place, slot: "ring/2" });
        });

        command("equip-heavy-axe", () => {
          const copies = items_in("pack");
          const axe = copies.find(c => c.id === "eqsp-rules:heavy_axe");
          if (!axe) {
            say("missing-axe");
            return;
          }
          op({ op: "equip_item", member: "ada", place: axe.place });
        });

        command("unequip-sword-inferred", () => {
          const worn = items_in("equipment:Ada").find(e => e.id === "eqsp-rules:sword");
          if (!worn) {
            say("missing-worn-sword");
            return;
          }
          // Omit member: inferred directly from worn:0:hand:0 EntityPlace handle
          op({ op: "unequip_item", place: worn.place });
        });

        command("unequip-hex-ring", () => {
          const hex = items_in("equipment:Ada").find(e => e.id === "eqsp-rules:hex_band");
          if (!hex) {
            say("missing-hex");
            return;
          }
          op({ op: "unequip_item", member: "ada", place: hex.place });
        });

        command("cast-mend-borin", () => {
          op({ op: "cast_spell", member: "ada", spell: "eqsp-rules:mend", target: "borin", context: "field" });
        });

        command("memorise-two", () => {
          op({ op: "memorise_spells", member: "ada", spells: ["eqsp-rules:mend", "eqsp-rules:ward"] });
        });

        command("memorise-overflow", () => {
          op({ op: "memorise_spells", member: "ada", spells: ["eqsp-rules:mend", "eqsp-rules:ward", "eqsp-rules:mend"] });
        });

        command("memorise-unknown", () => {
          op({ op: "memorise_spells", member: "ada", spells: ["eqsp-rules:forbidden_bolt"] });
        });
        """);

        foreach (string dir in new[] { rulesDir, campDir })
        {
            using StringWriter sw = new();
            Assert.True(TalesCli.Run(["module", "validate", dir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        // Verify generated tales.d.ts and `tales schema scripts` document all four ops.
        string dts = File.ReadAllText(Path.Combine(campDir, "scripts", "out", "tales.d.ts"));
        Assert.Contains("\"equip_item\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"unequip_item\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"cast_spell\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"memorise_spells\"", dts, StringComparison.Ordinal);

        using (StringWriter schemaSw = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "scripts"], schemaSw, scratch.Root, TalesDomains.Default));
            string schemaTxt = schemaSw.ToString();
            Assert.Contains("equip_item", schemaTxt, StringComparison.Ordinal);
            Assert.Contains("unequip_item", schemaTxt, StringComparison.Ordinal);
            Assert.Contains("cast_spell", schemaTxt, StringComparison.Ordinal);
            Assert.Contains("memorise_spells", schemaTxt, StringComparison.Ordinal);
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 12));
        runner.Begin(DeterministicRandom.Shared);

        Character ada = runner.State.Party[0];
        Character borin = runner.State.Party[1];

        // Seed shared pack with two distinct swords (level 1 and level 5), a ring, and an ineligible heavy axe.
        IReadOnlyList<PlayFact> seedFacts = runner.Execute("seed-pack", DeterministicRandom.Shared);
        Assert.DoesNotContain(seedFacts, f => f is RefusedFact or ScriptFailedFact or ScriptRefusedFact);

        // 1) equip_item by EntityPlace equips the EXACT level-5 sword (leaving level-1 sword in pack).
        IReadOnlyList<PlayFact> eqSword = runner.Execute("equip-lv5-sword", DeterministicRandom.Shared);
        Assert.DoesNotContain(eqSword, f => f is RefusedFact or ScriptFailedFact or ScriptRefusedFact);
        ItemCopy wornSword = Assert.Single(ada.Equipment.Copies, c => c.Item.Id == "sword");
        Assert.Equal(5, wornSword.Level);
        ItemCopy packSword = Assert.Single(runner.Packs.PackOf(runner.State, ada).Copies, c => c.Item.Id == "sword");
        Assert.Equal(1, packSword.Level);

        // 2) equip_item with explicit slot ("ring/2") puts Ring of Vim into the second ring slot without disturbing Hexed Ring.
        IReadOnlyList<PlayFact> eqBand = runner.Execute("equip-band-slot2", DeterministicRandom.Shared);
        Assert.DoesNotContain(eqBand, f => f is RefusedFact or ScriptFailedFact or ScriptRefusedFact);
        Assert.Contains(ada.Equipment.Copies, c => c.Item.Id == "band");
        Assert.Contains(ada.Equipment.Copies, c => c.Item.Id == "hex_band");

        // 3) equip_item enforces equip_when eligibility (Heavy Axe requires str >= 18).
        IReadOnlyList<PlayFact> eqAxe = runner.Execute("equip-heavy-axe", DeterministicRandom.Shared);
        Assert.Contains(eqAxe, f => f is ScriptRefusedFact);
        Assert.DoesNotContain(ada.Equipment.Copies, c => c.Item.Id == "heavy_axe");

        // 4) unequip_item by EntityPlace with omitted member infers Ada from worn:0:hand:0 and moves the level-5 sword back to pack.
        IReadOnlyList<PlayFact> unEqSword = runner.Execute("unequip-sword-inferred", DeterministicRandom.Shared);
        Assert.DoesNotContain(unEqSword, f => f is RefusedFact or ScriptFailedFact or ScriptRefusedFact);
        Assert.DoesNotContain(ada.Equipment.Copies, c => c.Item.Id == "sword");
        Assert.Equal(2, runner.Packs.PackOf(runner.State, ada).Copies.Count(c => c.Item.Id == "sword"));
        Assert.Contains(runner.Packs.PackOf(runner.State, ada).Copies, c => c.Item.Id == "sword" && c.Level == 5);

        // 5) unequip_item respects curse rules (refuses removing Hexed Ring).
        IReadOnlyList<PlayFact> unEqHex = runner.Execute("unequip-hex-ring", DeterministicRandom.Shared);
        Assert.Contains(unEqHex, f => f is ScriptRefusedFact);
        Assert.Contains(ada.Equipment.Copies, c => c.Item.Id == "hex_band");

        // 6) cast_spell casts field Mend on Borin (3 -> 8 HP) and consumes Ada's prepared Mend & 1 spell slot.
        IReadOnlyList<PlayFact> castFacts = runner.Execute("cast-mend-borin", DeterministicRandom.Shared);
        Assert.DoesNotContain(castFacts, f => f is RefusedFact or ScriptFailedFact or ScriptRefusedFact);
        Assert.Equal(8m, borin.Tracks["hp"].Current);
        Assert.Equal(1m, ada.Tracks["slots"].Current);

        // 7) memorise_spells sets Ada's memorised plan (respecting 2 spell slots), and rejects slot overflow & unknown spells.
        IReadOnlyList<PlayFact> memOk = runner.Execute("memorise-two", DeterministicRandom.Shared);
        Assert.DoesNotContain(memOk, f => f is RefusedFact or ScriptFailedFact or ScriptRefusedFact);
        Assert.Equal(["mend", "ward"], ada.Memorised.Select(s => s.Id).ToArray());

        IReadOnlyList<PlayFact> memOver = runner.Execute("memorise-overflow", DeterministicRandom.Shared);
        Assert.Contains(memOver, f => f is ScriptRefusedFact);
        Assert.Equal(["mend", "ward"], ada.Memorised.Select(s => s.Id).ToArray());

        IReadOnlyList<PlayFact> memUnknown = runner.Execute("memorise-unknown", DeterministicRandom.Shared);
        Assert.Contains(memUnknown, f => f is ScriptRefusedFact);
        Assert.Equal(["mend", "ward"], ada.Memorised.Select(s => s.Id).ToArray());
    }
}
