using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk.Scripts;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Built-in deterministic script read roots (<c>vars.*</c>, <c>area_vars.*</c>,
/// <c>campaign.*</c>) and structured queries (<c>party()</c>, <c>formation()</c>,
/// <c>tactics()</c>) for Den #11645.
/// </summary>
public sealed class ScriptReadsTests
{
    [Fact]
    public void SchemaScriptsDocumentsBuiltInRootsAndQueries()
    {
        using TempModules scratch = new();
        using StringWriter textOut = new();
        Assert.Equal(0, TalesCli.Run(["schema", "scripts"], textOut, scratch.Root));
        string text = textOut.ToString();
        Assert.Contains("vars.<id>", text, StringComparison.Ordinal);
        Assert.Contains("area_vars.<id>", text, StringComparison.Ordinal);
        Assert.Contains("campaign.area", text, StringComparison.Ordinal);
        Assert.Contains("Queries:", text, StringComparison.Ordinal);
        Assert.Contains("party(id?: string): PartyHandle", text, StringComparison.Ordinal);
        Assert.Contains("formation() => FormationInfo | null", text, StringComparison.Ordinal);
        Assert.Contains("tactics() => TacticalAreaInfo | null", text, StringComparison.Ordinal);

        using StringWriter jsonOut = new();
        Assert.Equal(0, TalesCli.Run(["schema", "scripts", "--json"], jsonOut, scratch.Root));
        using JsonDocument doc = JsonDocument.Parse(jsonOut.ToString());
        JsonElement root = doc.RootElement;
        Assert.Contains(root.GetProperty("roots").EnumerateArray(), r => r.GetProperty("name").GetString() == "vars");
        Assert.Contains(root.GetProperty("roots").EnumerateArray(), r => r.GetProperty("name").GetString() == "area_vars");
        Assert.Contains(root.GetProperty("roots").EnumerateArray(), r => r.GetProperty("name").GetString() == "campaign");
        Assert.Contains(root.GetProperty("characters").GetProperty("calls").EnumerateArray(), q => q.GetProperty("signature").GetString() == "party(id?: string): PartyHandle");
        Assert.Contains(root.GetProperty("queries").EnumerateArray(), q => q.GetProperty("name").GetString() == "formation");
        Assert.Contains(root.GetProperty("queries").EnumerateArray(), q => q.GetProperty("name").GetString() == "tactics");
    }

    [Fact]
    public void TypeScriptCommandIteratesPartyFiltersByItemTagAndStateAndDispatchesActions()
    {
        using TempModules scratch = new();
        string camp = WriteCompanyFixture(scratch, """
            command("volley", () => {
                const discipline = read("vars.discipline");
                const smoke = read("area_vars.smoke");
                const areaId = read("campaign.area");
                const form = formation();
                const tac = tactics();
                if (!form || !tac) {
                    return "not in a tactical formation.";
                }

                const foe = tac.bodies.find(b => b.faction === "enemy" && b.visible && b.standing > 0);
                if (!foe) {
                    return "no visible enemy.";
                }

                const shooters: string[] = [];
                for (const m of party().members) {
                    if (m.vitals.down || m.combat.busy) {
                        continue;
                    }

                    const loadedMusket = m.belongings.equipment.find(item =>
                        item.tags.includes("musket")
                        && item.states.some(s => s.key === "loaded" && s.flag));
                    if (loadedMusket) {
                        shooters.push(m.name);
                        op({ op: "start_action", actor: m.id, action: "rules:fire", at: foe.id });
                    }
                }

                if (shooters.length === 0) {
                    return "no loaded muskets.";
                }

                say(`area=${areaId} disc=${discipline} smoke=${smoke} form=${form.id} foe=${foe.id}@${foe.distance} shooters=${shooters.join(",")}`);
                return undefined;
            });

            // Read-only query hook may call read(), party(), formation() and tactics().
            hook("tactics.select_target", (q) => {
                const tac = tactics();
                const form = formation();
                const disc = read("vars.discipline");
                const first = q.candidates[0];
                if (tac && form && typeof disc === "number" && party().members.length > 0 && first) {
                    return first.body;
                }

                return undefined;
            });
            """);

        // Validate runs real tsc against generated scripts/out/tales.d.ts!
        using StringWriter validateOut = new();
        int validateCode = TalesCli.Run(["module", "validate", camp], validateOut, scratch.Root);
        Assert.True(validateCode == 0, validateOut.ToString());

        string dts = File.ReadAllText(Path.Combine(camp, ModuleScripts.OutDirectory, "tales.d.ts"));
        Assert.Contains("interface CharacterHandle", dts, StringComparison.Ordinal);
        Assert.Contains("interface FormationInfo", dts, StringComparison.Ordinal);
        Assert.Contains("interface TacticalAreaInfo", dts, StringComparison.Ordinal);
        Assert.Contains("declare function party(id?: string): PartyHandle;", dts, StringComparison.Ordinal);
        Assert.Contains("declare function formation(): FormationInfo | null;", dts, StringComparison.Ordinal);
        Assert.Contains("declare function tactics(): TacticalAreaInfo | null;", dts, StringComparison.Ordinal);

        // Play headless: only Ada has loaded=true (Brom has loaded=false), so only Ada fires!
        scratch.Write("volley.script", """
            volley
            wait 400ms
            """);
        using StringWriter playOut = new();
        int playCode = TalesCli.Run(["play", "--campaign", camp, "--seed", "7", "--script", "volley.script", "--save", "after.json", "--json"], playOut, scratch.Root);
        Assert.True(playCode == 0, playOut.ToString());

        using JsonDocument doc = JsonDocument.Parse(playOut.ToString());
        JsonElement transcript = doc.RootElement.GetProperty("transcript");
        string fullJson = playOut.ToString();
        Assert.Contains("area=tale:hall disc=80 smoke=false form=rules:line foe=goblins@2 shooters=Ada", fullJson, StringComparison.Ordinal);
        Assert.DoesNotContain("script_failed", fullJson, StringComparison.Ordinal);
        // Only Ada started rules:fire; Brom was filtered out because loaded=false.
        Assert.Contains(transcript.EnumerateArray(), step =>
            step.GetProperty("facts").EnumerateArray().Any(f =>
                f.GetProperty("kind").GetString() == "action_phase"
                && f.GetProperty("phase").GetProperty("name").GetString() == "Ada"));
        Assert.DoesNotContain(transcript.EnumerateArray(), step =>
            step.GetProperty("facts").EnumerateArray().Any(f =>
                f.GetProperty("kind").GetString() == "action_phase"
                && f.GetProperty("phase").GetProperty("name").GetString() == "Brom"));

        // Save/resume determinism: after resuming, Ada's musket is unloaded (fire set loaded=false), so volley refuses cleanly.
        scratch.Write("again.script", "volley\n");
        using StringWriter resumeOut = new();
        int resumeCode = TalesCli.Run(["play", "--campaign", camp, "--load", "after.json", "--script", "again.script", "--json"], resumeOut, scratch.Root);
        Assert.True(resumeCode == 0, resumeOut.ToString());
        Assert.Contains("no loaded muskets.", resumeOut.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void CallingLiveQueryAtScriptTopLevelFailsCleanly()
    {
        using TempModules scratch = new();
        string camp = WriteCompanyFixture(scratch, "");
        scratch.Write("tale/scripts/out/company.js", """
            const p = party();
            """);

        ModuleSet set = ModuleLoader.Load(camp, []);
        Assert.False(set.IsValid);
        Assert.Contains(set.Diagnostics, d => d.Message.Contains("party()", StringComparison.Ordinal) && d.Message.Contains("top level", StringComparison.Ordinal));
    }

    private static string WriteCompanyFixture(TempModules modules, string scriptTs)
    {
        modules.Module("rules", "ruleset");
        modules.Write("rules/defs.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "class", "id": "soldier", "name": "Soldier", "levels": [{ "xp": 0, "hp": "10" }] },
              { "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" },
              { "type": "combat", "id": "skirmish", "name": "Skirmish", "round_seconds": 6, "track": "hp", "budget": [{ "id": "action", "per_turn": 1 }], "initiative": "1d6", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "defeated": "self.hp <= 0" },
              { "type": "item_state", "id": "loaded", "value_type": "boolean", "initial": "true" },
              { "type": "item", "id": "musket", "name": "Musket", "kind": "weapon", "cost": 10, "currency": "gold", "weight": 3, "tags": ["musket"], "state": { "loaded": "true" } },
              { "type": "monster", "id": "goblin", "name": "Goblin", "tracks": { "hp": "6" }, "actions": [], "xp": 10 },
              {
                "type": "timed_action",
                "id": "fire",
                "name": "Fire",
                "uses": "musket",
                "requires": "item.state.loaded",
                "windup_ms": "100",
                "commit_ms": "50",
                "effect_ms": "50",
                "recovery_ms": "100",
                "commit": [{ "op": "set_item_state", "state": "loaded", "value": "false" }],
                "target": { "shape": "line", "range": 4 },
                "hit": [{ "op": "damage", "track": "hp", "amount": "4" }]
              },
              {
                "type": "body",
                "id": "company_body",
                "name": "Company",
                "faction": "party",
                "step_ms": 200,
                "turn_ms": 100,
                "actions": ["fire"]
              },
              {
                "type": "body",
                "id": "goblin_body",
                "name": "Goblins",
                "faction": "enemy",
                "step_ms": 300,
                "turn_ms": 150,
                "actions": []
              },
              {
                "type": "formation",
                "id": "line",
                "name": "Line",
                "positions": [
                  { "at": [0, 0], "label": "front", "roles": ["commander"], "fixed": true },
                  { "at": [0, 1], "label": "rear", "roles": ["rank"] }
                ],
                "strikeable": "self.hp > 0"
              }
            ]
            """);

        modules.Module("art", "assets");
        string campaign = modules.Manifest("tale", $$"""
            {
              "format": 1,
              "id": "tale",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Company Tale",
              "requires": [{{TempModules.Require("rules", "*")}}, {{TempModules.Require("art", "*")}}],
              "provenance": "Test fixture.",
              "scripts": { "files": ["scripts/company.ts"] }
            }
            """);
        modules.Write("tale/scripts/company.ts", scriptTs);
        modules.Write("tale/defs.json", """
            [
              { "type": "variable", "id": "discipline", "value_type": "number", "initial": "80" },
              { "type": "variable", "id": "smoke", "scope": "area", "value_type": "boolean", "initial": "false" },
              {
                "type": "npc",
                "id": "ada",
                "character": {
                  "name": "Ada",
                  "creation": "rules:c",
                  "levels": [{ "class": "rules:soldier", "gain": 10 }],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 10, "max": 10 } },
                  "balances": {},
                  "equipment": [{ "item": "rules:musket", "state": { "loaded": true } }],
                  "conditions": []
                }
              },
              {
                "type": "npc",
                "id": "brom",
                "character": {
                  "name": "Brom",
                  "creation": "rules:c",
                  "levels": [{ "class": "rules:soldier", "gain": 10 }],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 10, "max": 10 } },
                  "balances": {},
                  "equipment": [{ "item": "rules:musket", "state": { "loaded": false } }],
                  "conditions": []
                }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+--+",
                  "|           |",
                  "+--+--+--+--+"
                ],
                "entries": { "in": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "hall_tactics",
                "area": "hall",
                "bodies": [
                  { "id": "party", "body": "rules:company_body", "party": true },
                  {
                    "id": "goblins",
                    "body": "rules:goblin_body",
                    "at": [2, 0],
                    "facing": "west",
                    "members": [{ "id": "g1", "monster": "rules:goblin", "name": "Goblin" }]
                  }
                ]
              },
              {
                "type": "campaign",
                "id": "tale",
                "name": "Company Tale",
                "start": { "area": "hall", "entry": "in" },
                "party": { "min": 1, "max": 2 },
                "starting_party": ["ada", "brom"],
                "formation": "rules:line"
              }
            ]
            """);
        return campaign;
    }
}
