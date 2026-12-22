using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Persistence;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

public sealed class CharacterCreationTraitsAndRosterTests
{
    private static readonly byte[] OneByOneRgbaPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private static (string RulesDir, string ArtDir, string CampDir) WriteW7LikeCreationFixture(TempModules scratch)
    {
        string artDir = Path.Combine(scratch.Root, "cc-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            { "format": 1, "id": "cc-art", "kind": "assets", "version": "1.0.0", "title": "CC Art", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllBytes(Path.Combine(artDir, "p_valk.png"), OneByOneRgbaPng);
        File.WriteAllBytes(Path.Combine(artDir, "p_legacy.png"), OneByOneRgbaPng);
        File.WriteAllText(Path.Combine(artDir, "assets.json"), """
            [
              { "type": "asset", "id": "portrait_valk", "media": "image", "file": "p_valk.png" },
              { "type": "asset", "id": "portrait_legacy", "media": "image", "file": "p_legacy.png" }
            ]
            """);

        string rulesDir = Path.Combine(scratch.Root, "cc-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            {
              "format": 1,
              "id": "cc-rules",
              "kind": "ruleset",
              "version": "1.0.0",
              "title": "CC Rules",
              "requires": [ { "id": "cc-art", "version": ">=1.0.0" } ],
              "provenance": "Test fixture"
            }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 20, "default": 10 },
              { "type": "attribute", "id": "pie", "name": "Piety", "min": 3, "max": 20, "default": 10 },
              { "type": "attribute", "id": "int", "name": "Intelligence", "min": 3, "max": 20, "default": 10 },
              { "type": "derived", "id": "sword", "name": "Sword", "value": "5" },
              { "type": "derived", "id": "polearm", "name": "Polearm", "value": "5" },
              { "type": "derived", "id": "athletics", "name": "Athletics", "value": "4" },
              { "type": "derived", "id": "theology", "name": "Theology", "value": "3" },
              { "type": "derived", "id": "scouting", "name": "Scouting", "value": "2" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              {
                "type": "race",
                "id": "northfolk",
                "name": "Northfolk",
                "ability_adjustments": { "str": 1, "pie": 0, "int": 0 },
                "ability_limits": { "str": [6, 15] }
              },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 20 },
              {
                "type": "spell",
                "id": "heal",
                "name": "Heal Wounds",
                "school": "divine",
                "lists": { "valkyrie": 1 },
                "range": "touch",
                "duration": "instant",
                "area": "one",
                "casting_time": "1 action",
                "field": { "target": "ally", "operations": [ { "op": "heal", "track": "hp", "amount": "5" } ] },
                "description": "Restores health."
              },
              {
                "type": "spell",
                "id": "bless",
                "name": "Bless",
                "school": "divine",
                "lists": { "valkyrie": 1 },
                "range": "party",
                "duration": "combat",
                "area": "party",
                "casting_time": "1 action",
                "field": { "target": "party", "operations": [ { "op": "heal", "track": "hp", "amount": "2" } ] },
                "description": "Inspires allies."
              },
              {
                "type": "spell",
                "id": "spark",
                "name": "Arcane Spark",
                "school": "arcane",
                "lists": { "valkyrie": 1 },
                "range": "short",
                "duration": "instant",
                "area": "one",
                "casting_time": "1 action",
                "field": { "target": "ally", "operations": [ { "op": "heal", "track": "hp", "amount": "1" } ] },
                "description": "Arcane jolt."
              },
              {
                "type": "class",
                "id": "valkyrie",
                "name": "Valkyrie",
                "requirements": { "str": 10, "pie": 12 },
                "levels": [ { "xp": 0, "hp": "24" } ]
              },
              {
                "type": "class",
                "id": "fighter",
                "name": "Fighter",
                "requirements": { "str": 10 },
                "levels": [ { "xp": 0, "hp": "28" } ]
              },
              {
                "type": "item",
                "id": "spear",
                "name": "Valkyrie Spear",
                "kind": "weapon",
                "cost": 30,
                "currency": "gp",
                "weight": 3,
                "equip_when": "self.trait.gender == \"female\""
              },
              { "type": "condition", "id": "weary", "name": "Weary" },
              { "type": "item", "id": "ration", "name": "Travel Ration", "kind": "consumable", "cost": 5, "currency": "gp", "weight": 0.5 },
              { "type": "item", "id": "wand", "name": "Charged Wand", "kind": "misc", "cost": 20, "currency": "gp", "weight": 0.5, "charges": 5, "max_charges": 5, "use": { "target": "ally", "operations": [ { "op": "heal", "track": "hp", "amount": "5" } ] } },
              { "type": "item", "id": "satchel", "name": "Field Satchel", "kind": "misc", "cost": 10, "currency": "gp", "weight": 1, "container": { "spaces": 4 } },
              {
                "type": "character-creation",
                "id": "w7_creation",
                "name": "W7-Style Creation",
                "default": true,
                "attributes": ["str", "pie", "int"],
                "attribute_roll": "8",
                "traits": [
                  {
                    "id": "gender",
                    "name": "Gender",
                    "required": true,
                    "options": [
                      { "id": "male", "name": "Male", "modifiers": { "str": 1, "pie": -1 } },
                      { "id": "female", "name": "Female", "modifiers": { "str": -1, "pie": 1 }, "tags": ["female"] }
                    ]
                  }
                ],
                "bonus_points": {
                  "roll": "10",
                  "cap": 18,
                  "auto_spend": true
                },
                "skill_pools": [
                  {
                    "id": "weaponry",
                    "name": "Weaponry",
                    "budget": "4",
                    "cap": 10,
                    "class_skills": { "valkyrie": ["polearm", "sword"], "fighter": ["sword"] }
                  },
                  {
                    "id": "valkyrie_only",
                    "name": "Valkyrie Only",
                    "budget": "2",
                    "cap": 10,
                    "class_skills": { "valkyrie": ["polearm"] }
                  },
                  {
                    "id": "unrestricted",
                    "name": "Unrestricted",
                    "budget": "2",
                    "cap": 10
                  },
                  {
                    "id": "physical",
                    "name": "Physical",
                    "budget": "3",
                    "cap": 10,
                    "skills": ["athletics"]
                  },
                  {
                    "id": "academia",
                    "name": "Academia",
                    "budget": "3",
                    "cap": 10,
                    "skills": ["theology"],
                    "alias_pool": "personal"
                  },
                  {
                    "id": "personal",
                    "name": "Personal",
                    "budget": "2",
                    "cap": 10,
                    "skills": ["sword", "polearm", "athletics", "theology", "scouting"]
                  }
                ],
                "starting_kits": [
                  {
                    "class": "valkyrie",
                    "traits": { "gender": "female" },
                    "equipment": ["spear"],
                    "pack": ["ration"],
                    "spells": ["bless"],
                    "spell_picks": [
                      { "school": "divine", "count": 1, "choices": ["heal", "bless"] }
                    ],
                    "portrait": "cc-art:portrait_valk"
                  }
                ],
                "starting": { "valkyrie": { "gp": "50" }, "fighter": { "gp": "40" } }
              }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "cc-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "cc-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "CC Camp",
              "provenance": "Test fixture",
              "requires": [ { "id": "cc-rules", "version": ">=1.0.0" }, { "id": "cc-art", "version": ">=1.0.0" } ],
              "scripts": { "files": ["scripts/creation.ts"], "state": {} }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "imported_veteran", "value_type": "boolean", "initial": "false" },
              {
                "type": "area",
                "id": "camp",
                "name": "Base Camp",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "npc",
                "id": "starter",
                "character": {
                  "id": "starter",
                  "name": "Starter",
                  "race": "cc-rules:northfolk",
                  "creation": "cc-rules:w7_creation",
                  "traits": { "gender": "female" },
                  "levels": [ { "class": "cc-rules:fighter", "gain": 28 } ],
                  "experience": 0,
                  "attributes": { "str": 10, "pie": 10, "int": 10 },
                  "tracks": { "hp": { "current": 28, "max": 28 } },
                  "balances": { "gp": 40 },
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "CC Camp",
                "start": { "area": "camp", "entry": "start" },
                "inventory": { "shared": false, "spaces": 12 },
                "party": { "min": 1, "max": 6 },
                "starting_party": ["starter"]
              }
            ]
            """);

        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "creation.ts"), """
            // Creation lifecycle hooks: enforce female-only Valkyrie, publish choice metadata,
            // validate class-specific item picks, apply skill math, and finalize karma/affinity/bitsets!
            hook("creation.step", (q) => {
                const draft = JSON.parse(q.draft_json) as {
                    traits: Record<string, string>;
                    equipment_picks?: string[];
                };
                if (q.stage === "traits") {
                    return JSON.stringify({
                        choices: { trait_hint: "Select gender for class & gear eligibility." },
                    });
                }
                if (q.stage === "class" && q.class_id === "cc-rules:valkyrie" && draft.traits["gender"] !== "female") {
                    return JSON.stringify({
                        choices: { required_gender: "female" },
                        error: "Valkyrie requires gender=female.",
                    });
                }
                if (q.stage === "skills" && q.name === "SkillChoiceNeeded") {
                    return JSON.stringify({
                        choices: { required_skills: ["sword", "polearm"] },
                        error: "Allocate required skills first.",
                    });
                }
                if (q.stage === "skills" && q.class_id === "cc-rules:fighter") {
                    return JSON.stringify({
                        stat_bonuses: { athletics: 1 },
                        choices: { recommended_skill: "sword" },
                    });
                }
                if (q.stage === "kits") {
                    const picks = draft.equipment_picks ?? [];
                    if (q.class_id === "cc-rules:fighter" && picks.indexOf("cc-rules:ration") >= 0) {
                        return JSON.stringify({
                            choices: { kit_ready: false, allowed_picks: ["cc-rules:spear"] },
                            error: "Fighter starting equipment picks cannot choose ration.",
                        });
                    }
                    return JSON.stringify({
                        choices: { kit_ready: true, received_picks: picks },
                    });
                }
                return null;
            });

            hook("creation.finalize", (q) => {
                return JSON.stringify({
                    tags: ["origin_created"],
                    maps: {
                        karma: { default: 10 },
                        affinity: { umpani: 5, trang: -2 },
                    },
                    bitsets: {
                        origin_flags: [2, 7],
                    },
                });
            });

            // Declared 432-byte legacy binary character importer!
            function decodeBase64Bytes(b64: string): number[] {
                const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
                const out: number[] = [];
                let buf = 0;
                let bits = 0;
                for (let i = 0; i < b64.length; i++) {
                    const ch = b64.charAt(i);
                    if (ch === "=") {
                        break;
                    }
                    const val = alphabet.indexOf(ch);
                    if (val < 0) {
                        continue;
                    }
                    buf = (buf << 6) | val;
                    bits += 6;
                    if (bits >= 8) {
                        bits -= 8;
                        out.push((buf >> bits) & 255);
                    }
                }
                return out;
            }

            hook("character.import", (q) => {
                // R12007-9: Verify both CLI and live campaign imports pass the exact baseline ruleset ID ("cc-rules").
                if (q.ruleset !== "cc-rules") {
                    return JSON.stringify({ error: `Unexpected ruleset '${q.ruleset}'; expected 'cc-rules'.` });
                }
                if (q.format === "legacy-bad-flag") {
                    return JSON.stringify({
                        character: {
                            format: 1,
                            name: "BadFlag",
                            race: "cc-rules:northfolk",
                            creation: "cc-rules:w7_creation",
                            traits: { gender: "male" },
                            levels: [ { class: "cc-rules:fighter", gain: 28 } ],
                            experience: 0,
                            attributes: { str: 10, pie: 10, int: 10 },
                            tracks: { hp: { current: 28, max: 28 } },
                            balances: { gp: 10 },
                            equipment: [],
                            pack: [],
                            spells: [],
                            conditions: [],
                        },
                        story_flags: {
                            nonexistent_flag: true,
                        },
                    });
                }
                if (q.format === "legacy-wrapped-flag" || q.format === "legacy-wrapped-bad-flag") {
                    return JSON.stringify({
                        character: {
                            format: 1,
                            name: q.format === "legacy-wrapped-flag" ? "WrappedOk" : "WrappedBad",
                            race: "cc-rules:northfolk",
                            creation: "cc-rules:w7_creation",
                            traits: { gender: "male" },
                            levels: [ { class: "cc-rules:fighter", gain: 28 } ],
                            experience: 0,
                            attributes: { str: 10, pie: 10, int: 10 },
                            tracks: { hp: { current: 28, max: 28 } },
                            balances: { gp: 10 },
                            equipment: [],
                            pack: [],
                            spells: [],
                            conditions: [],
                            story_flags: q.format === "legacy-wrapped-flag"
                                ? { imported_veteran: true }
                                : { nonexistent_flag: true },
                        },
                    });
                }
                if (q.format !== "legacy-432" || q.byte_length !== 432) {
                    return null;
                }
                const bytes = decodeBase64Bytes(q.data_base64);
                let name = "";
                for (let i = 0; i < 16; i++) {
                    const b = bytes[i] ?? 0;
                    if (b === 0) {
                        break;
                    }
                    name += String.fromCharCode(b);
                }
                const gender = (bytes[16] ?? 0) === 1 ? "female" : "male";
                const str = bytes[17] ?? 10;
                const pie = bytes[18] ?? 10;
                const intel = bytes[19] ?? 10;
                const swordBonus = bytes[20] ?? 0;
                const spellMask = bytes[21] ?? 0;
                const portraitIdx = bytes[22] ?? 0;
                const storyByte = bytes[23] ?? 0;

                const spells: string[] = [];
                if ((spellMask & 1) !== 0) spells.push("cc-rules:heal");
                if ((spellMask & 2) !== 0) spells.push("cc-rules:bless");

                return JSON.stringify({
                    character: {
                        format: 1,
                        name,
                        race: "cc-rules:northfolk",
                        creation: "cc-rules:w7_creation",
                        traits: { gender },
                        levels: [ { class: "cc-rules:valkyrie", gain: 24 } ],
                        experience: 0,
                        attributes: { str, pie, int: intel },
                        stat_bonuses: { sword: swordBonus },
                        tracks: { hp: { current: 24, max: 24 } },
                        balances: { gp: 120 },
                        equipment: ["cc-rules:spear"],
                        pack: ["cc-rules:ration"],
                        spells,
                        portrait: portraitIdx === 2 ? "cc-art:portrait_legacy" : "cc-art:portrait_valk",
                        conditions: [],
                    },
                    story_flags: {
                        imported_veteran: storyByte === 1,
                    },
                    maps: {
                        karma: { default: 25 },
                    },
                    bitsets: {
                        legacy_flags: [4],
                    },
                    log: [`Decoded 432-byte legacy record for ${name} (${gender}).`],
                });
            });

            command("roster-create", (words) => {
                const name = words[1] ?? "Recruit";
                op({
                    op: "manage_roster",
                    action: "create",
                    active: words[2] === "active",
                    request_json: JSON.stringify({
                        name,
                        race: "cc-rules:northfolk",
                        class: "cc-rules:fighter",
                        traits: { gender: "male" },
                        bonus_allocations: { str: 2 },
                    }),
                });
            });

            command("roster-rename", (words) => {
                op({ op: "manage_roster", action: "rename", member: words[1] ?? "", name: words[2] ?? "" });
            });

            command("roster-activate", (words) => {
                op({ op: "manage_roster", action: "activate", member: words[1] ?? "" });
            });

            command("roster-delete", (words) => {
                op({ op: "manage_roster", action: "delete", member: words[1] ?? "" });
            });

            command("roster-deactivate", (words) => {
                op({ op: "manage_roster", action: "deactivate", member: words[1] ?? "" });
            });

            command("roster-create-overcap", (words) => {
                op({
                    op: "manage_roster",
                    action: "create",
                    active: true,
                    max_active: 99,
                    request_json: JSON.stringify({
                        name: words[1] ?? "Extra",
                        race: "cc-rules:northfolk",
                        class: "cc-rules:fighter",
                        traits: { gender: "male" },
                    }),
                });
            });

            command("roster-import-b64", (words) => {
                op({
                    op: "manage_roster",
                    action: "import_legacy",
                    format: words[1] ?? "legacy-432",
                    data_base64: words[2] ?? "",
                    active: words[3] === "active",
                });
            });

            command("limp", (words) => {
                op({ op: "set_figure_clips", target: words[1] ?? "", clips: { walk: "limp" } });
            });

            command("set-gender", (words) => {
                op({ op: "set_character_trait", member: words[1] ?? "1", trait: "gender", value: words[2] ?? "male" });
            });

            project("roster_diag", () => {
                const members = roster_members();
                const active = members.filter(m => m.active).length;
                return `total=${members.length}|active=${active}|names=${members.map(m => m.name).join(",")}|vet=${String(read("vars.imported_veteran"))}`;
            });
            """);

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        return (rulesDir, artDir, campDir);
    }

    [Fact]
    public void RulesetCreation_TraitsGenderModifiers_BonusAutoSpend_FourSkillPoolsAlias_StartingKitsSpellPicks_AndFinalizeKarma()
    {
        using TempModules scratch = new();
        (_, _, string campDir) = WriteW7LikeCreationFixture(scratch);

        // Verify generated typings and `tales schema character-creation` expose new creation fields & hooks:
        string dts = File.ReadAllText(Path.Combine(campDir, "scripts", "out", "tales.d.ts"));
        Assert.Contains("\"creation.step\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"creation.finalize\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"character.import\"", dts, StringComparison.Ordinal);
        Assert.Contains("roster_members(", dts, StringComparison.Ordinal);
        Assert.Contains("manage_roster", dts, StringComparison.Ordinal);
        Assert.Contains("set_character_trait", dts, StringComparison.Ordinal);

        using (StringWriter schemaSw = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "character-creation", "--json"], schemaSw, scratch.Root, TalesDomains.Default));
            string schemaOut = schemaSw.ToString();
            Assert.Contains("skill_pools", schemaOut, StringComparison.Ordinal);
            Assert.Contains("starting_kits", schemaOut, StringComparison.Ordinal);
            Assert.Contains("bonus_points", schemaOut, StringComparison.Ordinal);
            Assert.Contains("traits", schemaOut, StringComparison.Ordinal);
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        IReadOnlyList<ModuleStamp> stamps = Character.StampsOf(set);

        // 1. Male Valkyrie refused by creation.step("class") hook:
        List<ModuleDiagnostic> maleProblems = [];
        Character? refusedMale = CharacterRules.Create(
            rules,
            stamps,
            new CreationRequest("Bjorn", "valkyrie", "northfolk", Traits: new Dictionary<string, string> { ["gender"] = "male" }),
            new DiceRoller(DeterministicRandom.Shared, 1UL, "test"),
            maleProblems);
        Assert.Null(refusedMale);
        Assert.Contains(maleProblems, p => p.Message.Contains("Valkyrie requires gender=female", StringComparison.Ordinal));

        // 2. Female Valkyrie:
        //    Base roll = 8/8/8; Northfolk str +1 => 9/8/8; female str -1, pie +1 => 8/9/8.
        //    Bonus pool = 10; auto_spend raises str 8->10 (-2) and pie 9->12 (-3), leaving 5 bonus points!
        //    Manual bonus allocation spends 3 on str (10->13) and 2 on int (8->10).
        //    Skill pools: weaponry(4): polearm=4; physical(3): athletics=3; academia(3, alias personal): theology=1 (2 flows to personal!);
        //                 personal(2 + 2 aliased = 4): scouting=4!
        //    Starting kit: Valkyrie Spear (equipped), Travel Ration (pack), Bless (auto), Heal Wounds (spell pick!), portrait_valk.
        //    Finalize hook: tag "origin_created", maps karma.default=10, affinity.umpani=5, bitsets origin_flags={2,7}.
        List<ModuleDiagnostic> okProblems = [];
        CreationRequest request = new(
            "Freya",
            "valkyrie",
            "northfolk",
            Traits: new Dictionary<string, string> { ["gender"] = "female" },
            BonusAllocations: new Dictionary<string, decimal> { ["str"] = 3m, ["int"] = 2m },
            PoolAllocations: new Dictionary<string, IReadOnlyDictionary<string, decimal>>
            {
                ["weaponry"] = new Dictionary<string, decimal> { ["polearm"] = 4m },
                ["physical"] = new Dictionary<string, decimal> { ["athletics"] = 3m },
                ["academia"] = new Dictionary<string, decimal> { ["theology"] = 1m },
                ["personal"] = new Dictionary<string, decimal> { ["scouting"] = 4m },
            },
            SpellPicks: ["cc-rules:heal"]);

        Character? freya = CharacterRules.Create(rules, stamps, request, new DiceRoller(DeterministicRandom.Shared, 2UL, "test"), okProblems);
        Assert.NotNull(freya);
        Assert.Empty(okProblems);

        Assert.Equal("female", freya!.Traits["gender"]);
        Assert.Contains("female", freya.Tags);
        Assert.Contains("origin_created", freya.Tags);
        Assert.Equal(13m, freya.Attributes["str"]);
        Assert.Equal(12m, freya.Attributes["pie"]);
        Assert.Equal(10m, freya.Attributes["int"]);
        Assert.Equal(4m, freya.StatBonuses["polearm"]);
        Assert.Equal(3m, freya.StatBonuses["athletics"]);
        Assert.Equal(1m, freya.StatBonuses["theology"]);
        Assert.Equal(4m, freya.StatBonuses["scouting"]);
        Assert.Contains(freya.Equipment.Copies, c => c.Item.Id == "spear");
        Assert.Contains(freya.Pack.Copies, c => c.Item.Id == "ration");
        Assert.Contains(freya.Spells, s => s.Id == "bless");
        Assert.Contains(freya.Spells, s => s.Id == "heal");
        Assert.Equal("cc-art:portrait_valk", freya.Portrait?.QualifiedId);
        Assert.Equal(10m, freya.Maps["karma"]["default"]);
        Assert.Equal(5m, freya.Maps["affinity"]["umpani"]);
        Assert.Contains(2, freya.Bitsets["origin_flags"]);
        Assert.Contains(7, freya.Bitsets["origin_flags"]);

        // 3. Expression check: self.trait.gender evaluates in item equip_when!
        Evaluator eval = new(rules, null);
        Definition spear = rules.Find(DefinitionTypes.Item, "cc-rules:spear", out _)!;
        Assert.True(eval.Evaluate(rules.Expression(spear, "$.equip_when"), new Scope(freya.ToCreature(), null)).Boolean);
        Creature maleCreature = freya.ToCreature();
        maleCreature.Traits["gender"] = "male";
        Assert.False(eval.Evaluate(rules.Expression(spear, "$.equip_when"), new Scope(maleCreature, null)).Boolean);

        // 4. Class skill mask refuses fighter spending weaponry points on polearm:
        List<ModuleDiagnostic> maskProblems = [];
        Character? badMask = CharacterRules.Create(
            rules,
            stamps,
            new CreationRequest(
                "Haldor",
                "fighter",
                "northfolk",
                Traits: new Dictionary<string, string> { ["gender"] = "male" },
                PoolAllocations: new Dictionary<string, IReadOnlyDictionary<string, decimal>>
                {
                    ["weaponry"] = new Dictionary<string, decimal> { ["polearm"] = 2m },
                }),
            new DiceRoller(DeterministicRandom.Shared, 3UL, "test"),
            maskProblems);
        Assert.Null(badMask);
        Assert.Contains(maskProblems, p => p.Message.Contains("not eligible", StringComparison.Ordinal));

        // 5. CharacterFile JSON round-trip preserves traits, maps, bitsets, spells, equipment, pack, portrait:
        string charPath = Path.Combine(scratch.Root, "freya.json");
        File.WriteAllText(charPath, CharacterFile.ToJson(freya));
        List<ModuleDiagnostic> readProblems = [];
        Character? reloaded = CharacterFile.Read(charPath, set, readProblems);
        Assert.Empty(readProblems);
        Assert.NotNull(reloaded);
        Assert.Equal("female", reloaded!.Traits["gender"]);
        Assert.Equal(10m, reloaded.Maps["karma"]["default"]);
        Assert.Contains(7, reloaded.Bitsets["origin_flags"]);

        // 6. R12007-5: Masked skill pool with no fallback denies unmatched classes; unrestricted pool rejects unknown skills!
        List<ModuleDiagnostic> unmatchedPoolProblems = [];
        Character? deniedPool = CharacterRules.Create(
            rules,
            stamps,
            new CreationRequest(
                "NoMask",
                "fighter",
                "northfolk",
                Traits: new Dictionary<string, string> { ["gender"] = "male" },
                PoolAllocations: new Dictionary<string, IReadOnlyDictionary<string, decimal>>
                {
                    ["valkyrie_only"] = new Dictionary<string, decimal> { ["polearm"] = 1m },
                }),
            new DiceRoller(DeterministicRandom.Shared, 4UL, "test"),
            unmatchedPoolProblems);
        Assert.Null(deniedPool);
        Assert.Contains(unmatchedPoolProblems, p => p.Message.Contains("not eligible", StringComparison.Ordinal));

        List<ModuleDiagnostic> badSkillProblems = [];
        Character? badSkill = CharacterRules.Create(
            rules,
            stamps,
            new CreationRequest(
                "Typo",
                "fighter",
                "northfolk",
                Traits: new Dictionary<string, string> { ["gender"] = "male" },
                PoolAllocations: new Dictionary<string, IReadOnlyDictionary<string, decimal>>
                {
                    ["unrestricted"] = new Dictionary<string, decimal> { ["not_a_real_skill"] = 1m },
                }),
            new DiceRoller(DeterministicRandom.Shared, 5UL, "test"),
            badSkillProblems);
        Assert.Null(badSkill);
        Assert.Contains(badSkillProblems, p => p.Message.Contains("Unknown skill", StringComparison.Ordinal));

        // 7. R12007-6: Bonus spending respects race attribute maximum (Northfolk str max = 15 < bonus cap 18)!
        //    Fighter base str = 8 + 1 (northfolk) + 1 (male) = 10; spending +6 pushes str to 16 > 15 -> REFUSED!
        List<ModuleDiagnostic> raceCapProblems = [];
        Character? overRaceMax = CharacterRules.Create(
            rules,
            stamps,
            new CreationRequest(
                "TooStrong",
                "fighter",
                "northfolk",
                Traits: new Dictionary<string, string> { ["gender"] = "male" },
                BonusAllocations: new Dictionary<string, decimal> { ["str"] = 6m }),
            new DiceRoller(DeterministicRandom.Shared, 6UL, "test"),
            raceCapProblems);
        Assert.Null(overRaceMax);
        Assert.Contains(raceCapProblems, p => p.Message.Contains("northfolk maximum 15", StringComparison.Ordinal));

        // 8. R12007-8: Spell pick for a class with NO applicable pick slots (fighter) is REFUSED cleanly!
        List<ModuleDiagnostic> badSpellPickProblems = [];
        Character? badSpellPick = CharacterRules.Create(
            rules,
            stamps,
            new CreationRequest(
                "NoSpells",
                "fighter",
                "northfolk",
                Traits: new Dictionary<string, string> { ["gender"] = "male" },
                SpellPicks: ["cc-rules:heal"]),
            new DiceRoller(DeterministicRandom.Shared, 7UL, "test"),
            badSpellPickProblems);
        Assert.Null(badSpellPick);
        Assert.Contains(badSpellPickProblems, p => p.Message.Contains("spell-pick", StringComparison.Ordinal));

        // 9. R12007-1: Normal CLI creation caller receives creation.step `choices` metadata, applies `skills` stat_bonuses,
        //    and routes `--equipment` picks through `creation.step("kits")` for class-specific validation!
        using (StringWriter swCli = new())
        {
            int okCode = TalesCli.Run([
                "character", "new",
                "--module", campDir, "--modules", scratch.Root,
                "--name", "Sven",
                "--race", "northfolk",
                "--class", "fighter",
                "--trait", "gender=male",
                "--json",
            ], swCli, scratch.Root, TalesDomains.Default);
            Assert.True(okCode == TalesCli.Ok, swCli.ToString());
            string cliJson = swCli.ToString();
            Assert.Contains("\"trait_hint\": \"Select gender for class & gear eligibility.\"", cliJson, StringComparison.Ordinal);
            Assert.Contains("\"recommended_skill\": \"sword\"", cliJson, StringComparison.Ordinal);
            Assert.Contains("\"kit_ready\": true", cliJson, StringComparison.Ordinal);
            Assert.Contains("\"athletics\": 1", cliJson, StringComparison.Ordinal);
        }

        using (StringWriter swBadEq = new())
        {
            int badEqCode = TalesCli.Run([
                "character", "new",
                "--module", campDir, "--modules", scratch.Root,
                "--name", "SvenBad",
                "--race", "northfolk",
                "--class", "fighter",
                "--trait", "gender=male",
                "--equipment", "cc-rules:ration",
                "--json",
            ], swBadEq, scratch.Root, TalesDomains.Default);
            Assert.NotEqual(TalesCli.Ok, badEqCode);
            string badEqJson = swBadEq.ToString();
            Assert.Contains("Fighter starting equipment picks cannot choose ration", badEqJson, StringComparison.Ordinal);

            // R12007-1: Failed staged creation STILL returns creation_metadata with stage choices and effective post-alias pool budgets!
            using JsonDocument badDoc = JsonDocument.Parse(badEqJson);
            JsonElement meta = badDoc.RootElement.GetProperty("creation_metadata");
            Assert.Equal("cc-rules:spear", meta.GetProperty("choices").GetProperty("kits").GetProperty("allowed_picks")[0].GetString());
            Assert.Equal(10m, meta.GetProperty("bonus_budget").GetDecimal());
            Assert.Equal(5m, meta.GetProperty("pool_budgets").GetProperty("personal").GetDecimal());
        }

        // R12007-1: Valkyrie CLI creation exports POST-auto-spend remaining bonus_budget (5, not raw 10) and POST-alias pool_budgets.personal (5)!
        using (StringWriter swValkMeta = new())
        {
            int valkCode = TalesCli.Run([
                "character", "new",
                "--module", campDir, "--modules", scratch.Root,
                "--name", "FreyaMeta",
                "--race", "northfolk",
                "--class", "valkyrie",
                "--trait", "gender=female",
                "--spell-pick", "cc-rules:heal",
                "--json",
            ], swValkMeta, scratch.Root, TalesDomains.Default);
            Assert.True(valkCode == TalesCli.Ok, swValkMeta.ToString());
            using JsonDocument valkDoc = JsonDocument.Parse(swValkMeta.ToString());
            JsonElement meta = valkDoc.RootElement.GetProperty("creation_metadata");
            Assert.Equal(5m, meta.GetProperty("bonus_budget").GetDecimal());
            Assert.Equal(5m, meta.GetProperty("pool_budgets").GetProperty("personal").GetDecimal());
        }

        // R12007-1 (skills stage refusal): creation.step("skills") returning { choices, error } still delivers creation_metadata!
        using (StringWriter swSkillFail = new())
        {
            int skillFailCode = TalesCli.Run([
                "character", "new",
                "--module", campDir, "--modules", scratch.Root,
                "--name", "SkillChoiceNeeded",
                "--race", "northfolk",
                "--class", "fighter",
                "--trait", "gender=male",
                "--json",
            ], swSkillFail, scratch.Root, TalesDomains.Default);
            Assert.NotEqual(TalesCli.Ok, skillFailCode);
            using JsonDocument sfDoc = JsonDocument.Parse(swSkillFail.ToString());
            JsonElement sfMeta = sfDoc.RootElement.GetProperty("creation_metadata");
            Assert.Equal("sword", sfMeta.GetProperty("choices").GetProperty("skills").GetProperty("required_skills")[0].GetString());
            Assert.Equal(4m, sfMeta.GetProperty("pool_budgets").GetProperty("weaponry").GetDecimal());
        }
    }

    private static string IdOf(CampaignRunner runner, string name) => runner.State.Party.Concat(runner.State.Roster).Single(character => character.Name == name).Id;

    [Fact]
    public void SixteenSlotRoster_CreateDeleteInspectRenameActivateSix_PersistsAcrossRestartAndSave()
    {
        using TempModules scratch = new();
        (_, _, string campDir) = WriteW7LikeCreationFixture(scratch);
        string storeDir = Path.Combine(scratch.Root, "roster-store");

        // 1. Pre-game CLI roster (FileStateStore): create 16 characters, activate 6, enforce 16-slot & 6-active caps, rename, inspect, delete, reload!
        for (int i = 1; i <= 16; i++)
        {
            using StringWriter sw = new();
            List<string> cmd =
            [
                "character", "roster", "create",
                "--module", campDir, "--modules", scratch.Root,
                "--store", storeDir,
                "--name", $"Hero{i}",
                "--race", "northfolk",
                "--class", "fighter",
                "--trait", "gender=male",
                "--json",
            ];
            if (i <= 6)
            {
                cmd.Add("--active");
            }

            Assert.True(TalesCli.Run(cmd, sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        // 17th character refused (16/16 full):
        using (StringWriter sw17 = new())
        {
            int code17 = TalesCli.Run([
                "character", "roster", "create", "--module", campDir, "--modules", scratch.Root,
                "--store", storeDir, "--name", "Hero17", "--race", "northfolk", "--class", "fighter", "--trait", "gender=male", "--json",
            ], sw17, scratch.Root, TalesDomains.Default);
            Assert.NotEqual(TalesCli.Ok, code17);
            Assert.Contains("16/16", sw17.ToString(), StringComparison.Ordinal);
        }

        // Activating 7th member refused (6/6 active full):
        using (StringWriter swAct = new())
        {
            int codeAct = TalesCli.Run([
                "character", "roster", "activate", "7", "--store", storeDir, "--json",
            ], swAct, scratch.Root, TalesDomains.Default);
            Assert.NotEqual(TalesCli.Ok, codeAct);
            Assert.Contains("6/6", swAct.ToString(), StringComparison.Ordinal);
        }

        // Rename Hero1 -> Commander, inspect, delete slot 16, verify persistence across fresh store reload:
        using (StringWriter swRen = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["character", "roster", "rename", "1", "--name", "Commander", "--store", storeDir, "--json"], swRen, scratch.Root, TalesDomains.Default));
        }

        using (StringWriter swIns = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["character", "roster", "inspect", "1", "--store", storeDir, "--json"], swIns, scratch.Root, TalesDomains.Default));
            Assert.Contains("Commander", swIns.ToString(), StringComparison.Ordinal);
        }

        using (StringWriter swDel = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["character", "roster", "delete", "16", "--store", storeDir, "--json"], swDel, scratch.Root, TalesDomains.Default));
        }

        // Reload fresh FileStateStore from disk:
        using (FileStateStore reloadedStore = new(storeDir, CharacterStableStore.Scope))
        {
            List<string> warnings = [];
            List<StableEntry> loaded = CharacterStableStore.Load(reloadedStore, warnings);
            Assert.Empty(warnings);
            Assert.Equal(15, loaded.Count);
            Assert.Equal(6, CharacterRoster.ActiveEntries(loaded).Count);
            Assert.Equal("Commander", loaded[0].Name);
            Assert.Equal("Commander", loaded[0].Data["name"]!.GetValue<string>());
        }

        // R12007-2: Start the campaign directly from the persisted 6-active + 9-reserve roster via `tales play --roster <storeDir>`!
        string rosterSavePath = Path.Combine(scratch.Root, "from_roster_save.json");
        string playScriptPath = Path.Combine(scratch.Root, "play_roster.txt");
        File.WriteAllText(playScriptPath, "view cc-camp:roster_diag\n");
        using (StringWriter swPlay = new())
        {
            int playCode = TalesCli.Run([
                "play",
                "--campaign", campDir, "--modules", scratch.Root,
                "--roster", storeDir,
                "--script", playScriptPath,
                "--save", rosterSavePath,
            ], swPlay, scratch.Root, TalesDomains.Default);
            Assert.True(playCode == TalesCli.Ok, swPlay.ToString());
            Assert.Contains("total=15|active=6|names=Commander,Hero2,Hero3,Hero4,Hero5,Hero6", swPlay.ToString(), StringComparison.Ordinal);
        }

        // Verify the save created from `--roster` reloads cleanly with all 6 active members + 9 reserves!
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        RuleSet rules = set.Rules!;
        List<ModuleDiagnostic> rosterSaveProblems = [];
        CampaignState loadedFromRoster = SaveFile.Read(File.ReadAllBytes(rosterSavePath), rosterSavePath, set, rosterSaveProblems)!;
        Assert.Empty(rosterSaveProblems);
        Assert.Equal(6, loadedFromRoster.Party.Count);
        Assert.Equal(9, loadedFromRoster.Roster.Count);
        Assert.Equal("Commander", loadedFromRoster.Party[0].Name);

        // 2. In-campaign manage_roster + roster_members() + set_character_trait + R12007-7 min/max & pack bounds + SaveFile round-trip:
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 5);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // R12007-7: Deactivating or deleting the ONLY active party member outside a tavern is REFUSED (party.min = 1)!
        List<PlayFact> refuseDeact = runner.Execute($"roster-deactivate {IdOf(runner, "Starter")}", DeterministicRandom.Shared);
        Assert.Contains(refuseDeact.OfType<RefusedFact>(), r => r.Reason.Contains("requires at least 1", StringComparison.Ordinal));
        List<PlayFact> refuseDel = runner.Execute($"roster-delete {IdOf(runner, "Starter")}", DeterministicRandom.Shared);
        Assert.Contains(refuseDel.OfType<RefusedFact>(), r => r.Reason.Contains("requires at least 1", StringComparison.Ordinal));
        Assert.Single(state.Party);

        runner.Execute("roster-create Astrid active", DeterministicRandom.Shared);
        runner.Execute("roster-create Leif reserve", DeterministicRandom.Shared);
        string firstLeifId = state.Roster.Single(c => c.Name == "Leif").Id;
        KeyedState.SetMapValue(rules, state, $"character:{firstLeifId}", "affinity", "smith", 42m);
        runner.Execute($"roster-delete {IdOf(runner, "Leif")}", DeterministicRandom.Shared);
        runner.Execute("roster-create Leif reserve", DeterministicRandom.Shared);
        string secondLeifId = state.Roster.Single(c => c.Name == "Leif").Id;
        Assert.NotEqual(firstLeifId, secondLeifId);
        Assert.Equal(0m, KeyedState.GetMapValue(rules, state, $"character:{secondLeifId}", "affinity", "smith"));
        runner.Execute($"roster-rename {IdOf(runner, "Leif")} Leifson", DeterministicRandom.Shared);
        runner.Execute($"roster-activate {IdOf(runner, "Leifson")}", DeterministicRandom.Shared);
        runner.Execute($"set-gender {IdOf(runner, "Astrid")} female", DeterministicRandom.Shared);

        // R12007-7: Even with max_active: 99, campaign party.max (6) cannot be exceeded!
        runner.Execute("roster-create-overcap Extra4", DeterministicRandom.Shared);
        runner.Execute("roster-create-overcap Extra5", DeterministicRandom.Shared);
        runner.Execute("roster-create-overcap Extra6", DeterministicRandom.Shared);
        Assert.Equal(6, state.Party.Count);
        List<PlayFact> refuse7th = runner.Execute("roster-create-overcap Extra7", DeterministicRandom.Shared);
        Assert.Contains(refuse7th.OfType<RefusedFact>(), r => r.Reason.Contains("6/6", StringComparison.Ordinal));
        Assert.Equal(6, state.Party.Count);

        string diag = string.Join(" ", runner.Execute("view cc-camp:roster_diag", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("total=6|active=6|names=Starter,Astrid,Leifson,Extra4,Extra5,Extra6", diag, StringComparison.Ordinal);
        Assert.Equal("female", state.Party.Single(p => p.Name == "Astrid").Traits["gender"]);

        string saved = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "roster_save.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        Assert.Equal(6, reloadedState.Party.Count);
        Assert.Equal("female", reloadedState.Party.Single(p => p.Name == "Astrid").Traits["gender"]);
        Assert.Equal(secondLeifId, reloadedState.Party.Single(p => p.Name == "Leifson").Id);

        CampaignRunner reloadedRunner = new(rules, reloadedState);
        reloadedRunner.Execute($"roster-delete {IdOf(reloadedRunner, "Leifson")}", DeterministicRandom.Shared);
        reloadedRunner.Execute("roster-create Leif reserve", DeterministicRandom.Shared);
        string thirdLeifId = reloadedState.Roster.Single(c => c.Name == "Leif").Id;
        Assert.NotEqual(firstLeifId, thirdLeifId);
        Assert.NotEqual(secondLeifId, thirdLeifId);
        Assert.Equal(0m, KeyedState.GetMapValue(rules, reloadedState, $"character:{thirdLeifId}", "affinity", "smith"));
    }

    /// <summary>What belongs to a character stays with it however the party changes, and never reaches one made later (#12106).</summary>
    [Fact]
    public void WhatACharacterHasStaysWithItThroughReorderRenameDismissDeleteAndRemake()
    {
        using TempModules scratch = new();
        (_, _, string campDir) = WriteW7LikeCreationFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 5));
        runner.Begin(DeterministicRandom.Shared);
        List<PlayFact> Do(string command)
        {
            List<PlayFact> facts = runner.Execute(command, DeterministicRandom.Shared);
            Assert.DoesNotContain(facts, fact => fact is RefusedFact || fact.Kind == "script_failed");
            return facts;
        }

        HotbarState Hotbar() => HotbarDomain.StateOf(runner.State.Domains);
        Dictionary<string, Dictionary<string, string>> Clips() => FeaturesDomain.StateOf(runner.State.Domains).FigureClipOverrides;
        void Reload()
        {
            List<ModuleDiagnostic> problems = [];
            CampaignState loaded = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "save", set, problems)!;
            Assert.Empty(problems);
            runner = new CampaignRunner(rules, loaded);
        }

        Do("roster-create Porter active");
        Do("roster-create Leif active");
        string porter = IdOf(runner, "Porter");
        string leif = IdOf(runner, "Leif");
        Do("hotbar select 2");
        Do("hotbar bind 1 command look");
        Do($"limp character:{porter}");
        KeyedState.SetMapValue(rules, runner.State, $"character:{porter}", "affinity", "smith", 42m);
        Definition ration = rules.Find(DefinitionTypes.Item, "ration", out _)!;
        Definition weary = rules.Find(DefinitionTypes.Condition, "weary", out _)!;
        runner.State.Party[1].Equipment.Add(ration);
        runner.State.Party[1].ActiveConditions.Apply(weary);

        void OnlyThePorterHasThem()
        {
            Character holder = Assert.Single(runner.State.Characters.AllCharacters.All, character => character.Conditions.Contains(weary));
            Assert.Equal(porter, holder.Id);
            Assert.Equal(porter, Assert.Single(runner.State.Characters.AllCharacters.All, character => character.Equipment.Contains(ration)).Id);
            Assert.Equal("look", Hotbar().SlotsFor(porter)[1].Id);
            Assert.Empty(Hotbar().SlotsFor(leif));
            Assert.Equal([$"character:{porter}"], Clips().Keys);
            Assert.Equal(42m, KeyedState.GetMapValue(rules, runner.State, $"character:{porter}", "affinity", "smith"));
        }

        Do("reorder 3 1 2");
        Assert.Equal(porter, runner.State.Party[2].Id);
        Assert.Equal(3, Hotbar().ActiveMemberNumber(runner.State.Party));
        OnlyThePorterHasThem();
        Do($"roster-rename {porter} Carrier");
        Reload();
        Assert.Equal("Carrier", runner.State.Party[2].Name);
        OnlyThePorterHasThem();
        Do($"roster-deactivate {porter}");
        Assert.Equal(1, Hotbar().ActiveMemberNumber(runner.State.Party));
        Reload();
        Do($"roster-activate {porter}");
        OnlyThePorterHasThem();

        // A second Porter, made after the first is gone and the campaign reloaded, gets nothing of the first's.
        Do($"roster-delete {porter}");
        Reload();
        Do("roster-create Porter active");
        string second = IdOf(runner, "Porter");
        Assert.NotEqual(porter, second);
        Assert.Empty(Hotbar().SlotsFor(second));
        Assert.DoesNotContain(runner.State.Characters.AllCharacters.All, character => character.Conditions.Contains(weary) || character.Equipment.Contains(ration));
        Assert.DoesNotContain($"character:{second}", Clips().Keys);
        Assert.Equal(0m, KeyedState.GetMapValue(rules, runner.State, $"character:{second}", "affinity", "smith"));
        Assert.Contains(runner.Execute($"limp character:{porter}", DeterministicRandom.Shared), fact => fact.Kind == "script_failed" && fact.Describe().Contains(porter, StringComparison.Ordinal));
    }

    [Fact]
    public void LegacyBinaryCharacterImport_432ByteRecord_MapsStatsSkillsSpellsItemsPortraitAndStoryFlags()
    {
        using TempModules scratch = new();
        (_, _, string campDir) = WriteW7LikeCreationFixture(scratch);

        // Construct a 432-byte legacy binary character record:
        byte[] record = new byte[432];
        byte[] nameBytes = Encoding.ASCII.GetBytes("Valeria");
        Array.Copy(nameBytes, record, nameBytes.Length);
        record[16] = 1;  // female
        record[17] = 15; // str
        record[18] = 16; // pie
        record[19] = 13; // int
        record[20] = 8;  // sword bonus
        record[21] = 3;  // spells: heal (1) + bless (2)
        record[22] = 2;  // portrait_legacy
        record[23] = 1;  // story flag imported_veteran = true

        string legacyPath = Path.Combine(scratch.Root, "valeria.chr");
        File.WriteAllBytes(legacyPath, record);
        string outCharPath = Path.Combine(scratch.Root, "valeria.json");
        string storeDir = Path.Combine(scratch.Root, "legacy-store");

        // 1. CLI `tales character import <file> --format legacy-432 --module <path> --out <file> --json`:
        using (StringWriter sw = new())
        {
            int code = TalesCli.Run([
                "character", "import", legacyPath,
                "--format", "legacy-432",
                "--module", campDir, "--modules", scratch.Root,
                "--out", outCharPath,
                "--json",
            ], sw, scratch.Root, TalesDomains.Default);
            Assert.True(code == TalesCli.Ok, sw.ToString());
            string jsonOut = sw.ToString();
            Assert.Contains("\"name\": \"Valeria\"", jsonOut, StringComparison.Ordinal);
            Assert.Contains("\"gender\": \"female\"", jsonOut, StringComparison.Ordinal);
            Assert.Contains("cc-art:portrait_legacy", jsonOut, StringComparison.Ordinal);
            Assert.Contains("\"imported_veteran\": true", jsonOut, StringComparison.Ordinal);
        }

        // Verify exported character JSON loads cleanly with all mapped stats/skills/spells/items/portrait/maps/bitsets:
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        List<ModuleDiagnostic> readProblems = [];
        Character? loaded = CharacterFile.Read(outCharPath, set, readProblems);
        Assert.Empty(readProblems);
        Assert.NotNull(loaded);
        Assert.Equal("Valeria", loaded!.Name);
        Assert.Equal("female", loaded.Traits["gender"]);
        Assert.Equal(15m, loaded.Attributes["str"]);
        Assert.Equal(16m, loaded.Attributes["pie"]);
        Assert.Equal(13m, loaded.Attributes["int"]);
        Assert.Equal(8m, loaded.StatBonuses["sword"]);
        Assert.Contains(loaded.Spells, s => s.Id == "heal");
        Assert.Contains(loaded.Spells, s => s.Id == "bless");
        Assert.Contains(loaded.Equipment.Copies, c => c.Item.Id == "spear");
        Assert.Contains(loaded.Pack.Copies, c => c.Item.Id == "ration");
        Assert.Equal("cc-art:portrait_legacy", loaded.Portrait?.QualifiedId);
        Assert.Equal(25m, loaded.Maps["karma"]["default"]);
        Assert.Contains(4, loaded.Bitsets["legacy_flags"]);

        // 2. CLI `tales character roster import <file> --format legacy-432 --store <dir> --active`:
        using (StringWriter swRoster = new())
        {
            int code = TalesCli.Run([
                "character", "roster", "import", legacyPath,
                "--format", "legacy-432",
                "--module", campDir, "--modules", scratch.Root,
                "--store", storeDir,
                "--active",
                "--json",
            ], swRoster, scratch.Root, TalesDomains.Default);
            Assert.True(code == TalesCli.Ok, swRoster.ToString());
        }

        using FileStateStore store = new(storeDir, CharacterStableStore.Scope);
        List<string> warnings = [];
        List<StableEntry> entries = CharacterStableStore.Load(store, warnings);
        Assert.Empty(warnings);
        StableEntry entry = Assert.Single(entries);
        Assert.Equal("Valeria", entry.Name);
        Assert.True(entry.Active);
        Assert.Equal("cc-art:portrait_legacy", entry.PortraitId);

        // 3. R12007-3: Pre-game legacy import carries story_flags into campaign start (BOTH via --party AND via --roster) and survives save/reload!
        string playLegacyScript = Path.Combine(scratch.Root, "play_legacy.txt");
        File.WriteAllText(playLegacyScript, "view cc-camp:roster_diag\n");
        string legacySaveFromParty = Path.Combine(scratch.Root, "legacy_party_save.json");
        using (StringWriter swParty = new())
        {
            int code = TalesCli.Run([
                "play", "--campaign", campDir, "--modules", scratch.Root,
                "--party", outCharPath, "--script", playLegacyScript, "--save", legacySaveFromParty,
            ], swParty, scratch.Root, TalesDomains.Default);
            Assert.True(code == TalesCli.Ok, swParty.ToString());
            Assert.Contains("vet=true", swParty.ToString(), StringComparison.Ordinal);
        }

        List<ModuleDiagnostic> lpProblems = [];
        CampaignState lpLoaded = SaveFile.Read(File.ReadAllBytes(legacySaveFromParty), legacySaveFromParty, set, lpProblems)!;
        Assert.Empty(lpProblems);
        Assert.True(lpLoaded.Variables["imported_veteran"].Boolean);

        string legacySaveFromRoster = Path.Combine(scratch.Root, "legacy_roster_save.json");
        using (StringWriter swFromRoster = new())
        {
            int code = TalesCli.Run([
                "play", "--campaign", campDir, "--modules", scratch.Root,
                "--roster", storeDir, "--script", playLegacyScript, "--save", legacySaveFromRoster,
            ], swFromRoster, scratch.Root, TalesDomains.Default);
            Assert.True(code == TalesCli.Ok, swFromRoster.ToString());
            Assert.Contains("vet=true", swFromRoster.ToString(), StringComparison.Ordinal);
        }

        // 4. R12007-9 & R12007-3 (live campaign manage_roster import_legacy):
        //    - Passes exact baseline ruleset ID ("cc-rules", NOT "cc-art") to character.import!
        //    - Refuses unknown/mismatched story_flags cleanly without poisoning state or breaking saves!
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState liveState = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 9);
        CampaignRunner liveRunner = new(rules, liveState);
        liveRunner.Begin(DeterministicRandom.Shared);
        Assert.False(liveState.Variables["imported_veteran"].Boolean);

        string b64 = Convert.ToBase64String(record);
        List<PlayFact> liveOk = liveRunner.Execute($"roster-import-b64 legacy-432 {b64} active", DeterministicRandom.Shared);
        Assert.DoesNotContain(liveOk, f => f is RefusedFact);
        Assert.True(liveState.Variables["imported_veteran"].Boolean);
        Assert.Contains(liveState.Party, c => c.Name == "Valeria");

        // Unknown story flag on live import is refused cleanly without mutating state:
        List<PlayFact> liveBadFlag = liveRunner.Execute($"roster-import-b64 legacy-bad-flag {b64} reserve", DeterministicRandom.Shared);
        Assert.Contains(liveBadFlag.OfType<RefusedFact>(), r => r.Reason.Contains("Unknown campaign variable", StringComparison.Ordinal));
        Assert.DoesNotContain(liveState.Roster, c => c.Name == "BadFlag");

        List<ModuleDiagnostic> liveSaveProblems = [];
        CampaignState? reloadedLive = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(liveState, set)), "live_legacy.json", set, liveSaveProblems);
        Assert.Empty(liveSaveProblems);
        Assert.NotNull(reloadedLive);
        Assert.True(reloadedLive!.Variables["imported_veteran"].Boolean);

        // 5. R12007-12: Live manage_roster import_legacy validates and applies story_flags inside the wrapped canonical `character` object too!
        CampaignState wrappedState = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 10);
        CampaignRunner wrappedRunner = new(rules, wrappedState);
        wrappedRunner.Begin(DeterministicRandom.Shared);
        Assert.False(wrappedState.Variables["imported_veteran"].Boolean);

        List<PlayFact> wrappedBad = wrappedRunner.Execute($"roster-import-b64 legacy-wrapped-bad-flag {b64} reserve", DeterministicRandom.Shared);
        Assert.Contains(wrappedBad.OfType<RefusedFact>(), r => r.Reason.Contains("Unknown campaign variable", StringComparison.Ordinal));
        Assert.DoesNotContain(wrappedState.Roster, c => c.Name == "WrappedBad");
        Assert.False(wrappedState.Variables["imported_veteran"].Boolean);

        List<PlayFact> wrappedOk = wrappedRunner.Execute($"roster-import-b64 legacy-wrapped-flag {b64} active", DeterministicRandom.Shared);
        Assert.DoesNotContain(wrappedOk, f => f is RefusedFact);
        Assert.True(wrappedState.Variables["imported_veteran"].Boolean);
        Assert.Contains(wrappedState.Party, c => c.Name == "WrappedOk");
        List<ModuleDiagnostic> wrappedSaveProblems = [];
        CampaignState? reloadedWrapped = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(wrappedState, set)), "wrapped_legacy.json", set, wrappedSaveProblems);
        Assert.Empty(wrappedSaveProblems);
        Assert.True(reloadedWrapped!.Variables["imported_veteran"].Boolean);
    }

    [Fact]
    public void GameSession_PartyScreenProjectsTraits_RollsWithTraitsPreservingKitPortrait_AndLoadsActiveRoster()
    {
        using TempModules scratch = new();
        (string rulesDir, string artDir, string campDir) = WriteW7LikeCreationFixture(scratch);
        List<string> containers = new[] { artDir, rulesDir, campDir }
            .Select(dir => EngineContentTests.Pack(dir, scratch))
            .ToList();
        string persistenceRoot = Path.Combine(scratch.Root, "game-persist");
        string? roster1Id = null;
        string? roster2Id = null;

        // Session 1: verify failure & success creationMetadata projection (R12007-1), roll with traits preserving kit portrait (R12007-4),
        // and durably mark 2 of 4 roster entries active via GameCommands("stable-set-active") while preserving active on re-upsert (R12007-10).
        using (EngineTestHost host1 = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = persistenceRoot }))
        {
            host1.Call(engine =>
            {
                ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
                GameSession session = new(library);
                CharacterStable.Load(engine, session);
                session.Refresh();
                session.Open(Assert.Single(session.Campaigns).Bundle, seed: 1);
                Assert.Equal(Screen.Party, session.Screen);
                session.Party.Clear();

                // R12007-4: Party screen projection exposes declared creation.traits!
                JsonObject beforeRoll = SessionProjection.Build(session);
                JsonArray? creationTraits = beforeRoll["creation"]?["traits"]?.AsArray();
                Assert.NotNull(creationTraits);
                Assert.Contains(creationTraits!, t => t?["id"]?.GetValue<string>() == "gender");

                // R12007-1: Failed roll (male Valkyrie) still publishes creationMetadata (post-auto-spend bonusBudget & class hook choices) in projection!
                using (JsonDocument failRollCmd = JsonDocument.Parse("""
                    {
                      "action": "roll",
                      "name": "BjornGame",
                      "race": "cc-rules:northfolk",
                      "class": "cc-rules:valkyrie",
                      "traits": { "gender": "male" }
                    }
                    """))
                {
                    GameCommands.Run(session, engine, failRollCmd.RootElement);
                }

                Assert.Empty(session.Party);
                JsonObject afterFail = SessionProjection.Build(session);
                Assert.Equal("female", afterFail["creationMetadata"]?["choices"]?["class"]?["required_gender"]?.GetValue<string>());
                Assert.Equal(5.0, afterFail["creationMetadata"]?["bonusBudget"]?.GetValue<double>());

                // R12007-1: Failed skills-stage roll also publishes creationMetadata (skills hook choices & poolBudgets)!
                using (JsonDocument failSkillCmd = JsonDocument.Parse("""
                    {
                      "action": "roll",
                      "name": "SkillChoiceNeeded",
                      "race": "cc-rules:northfolk",
                      "class": "cc-rules:fighter",
                      "traits": { "gender": "male" }
                    }
                    """))
                {
                    GameCommands.Run(session, engine, failSkillCmd.RootElement);
                }

                Assert.Empty(session.Party);
                JsonObject afterSkillFail = SessionProjection.Build(session);
                Assert.Equal("sword", afterSkillFail["creationMetadata"]?["choices"]?["skills"]?["required_skills"]?[0]?.GetValue<string>());
                Assert.Equal(4.0, afterSkillFail["creationMetadata"]?["poolBudgets"]?["weaponry"]?.GetValue<double>());

                // Roll via GameCommands ("roll") with traits: { gender: "female" } and NO portrait -> succeeds AND preserves kit portrait!
                using (JsonDocument rollCmd = JsonDocument.Parse("""
                    {
                      "action": "roll",
                      "name": "FreyaGame",
                      "race": "cc-rules:northfolk",
                      "class": "cc-rules:valkyrie",
                      "traits": { "gender": "female" }
                    }
                    """))
                {
                    GameCommands.Run(session, engine, rollCmd.RootElement);
                }

                Assert.Single(session.Party);
                Assert.Equal("female", session.Party[0].Traits["gender"]);
                Assert.Equal("cc-art:portrait_valk", session.Party[0].Portrait?.QualifiedId);

                // Party projection shows saved traits + post-auto-spend/post-alias creationMetadata!
                JsonObject afterRoll = SessionProjection.Build(session);
                Assert.Equal("female", afterRoll["party"]?[0]?["traits"]?["gender"]?.GetValue<string>());
                Assert.Equal(5.0, afterRoll["creationMetadata"]?["bonusBudget"]?.GetValue<double>());
                Assert.Equal(5.0, afterRoll["creationMetadata"]?["poolBudgets"]?["personal"]?.GetValue<double>());
                Assert.True(afterRoll["creationMetadata"]?["choices"]?["kits"]?["kit_ready"]?.GetValue<bool>());

                // Clear FreyaGame from stable and roll 4 clean fighter entries through the real Game workflow:
                string freyaStableId = Assert.Single(session.Stable).Id;
                using (JsonDocument removeFreya = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "stable-remove", id = freyaStableId })))
                {
                    GameCommands.Run(session, engine, removeFreya.RootElement);
                }

                session.Party.Clear();
                for (int i = 1; i <= 4; i++)
                {
                    using JsonDocument rollFighter = JsonDocument.Parse(JsonSerializer.Serialize(new
                    {
                        action = "roll",
                        name = $"Roster{i}",
                        race = "cc-rules:northfolk",
                        @class = "cc-rules:fighter",
                        traits = new Dictionary<string, string> { ["gender"] = "male" },
                    }));
                    GameCommands.Run(session, engine, rollFighter.RootElement);
                }

                // R12007-15: Active entries from an unrelated ruleset must NOT fill or block this campaign's active roster capacity!
                for (int other = 1; other <= 6; other++)
                {
                    session.Stable.Add(new StableEntry(
                        $"other-{other}",
                        "other-rules",
                        new ModuleVersion(1, 0, 0),
                        "Other Rules",
                        $"OtherHero{other}",
                        null,
                        "Hero",
                        1,
                        null,
                        null,
                        DateTimeOffset.UtcNow,
                        new JsonObject { ["format"] = 1, ["name"] = $"OtherHero{other}" },
                        Active: true));
                }

                Assert.Equal(10, session.Stable.Count);
                roster1Id = session.Stable.Single(e => e.Name == "Roster1").Id;
                roster2Id = session.Stable.Single(e => e.Name == "Roster2").Id;

                // R12007-10 & R12007-15: Durably mark Roster1 and Roster2 active via GameCommands("stable-set-active")
                // even though 6 entries from another ruleset are already marked active!
                foreach (string activeId in new[] { roster1Id, roster2Id })
                {
                    using JsonDocument setActiveCmd = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "stable-set-active", id = activeId, active = true }));
                    GameCommands.Run(session, engine, setActiveCmd.RootElement);
                }

                // Both rulesets keep their active selections intact!
                Assert.Equal(6, session.Stable.Count(e => e.RulesetId == "other-rules" && e.Active));
                Assert.True(session.Stable.Single(e => e.Id == roster1Id).Active);
                Assert.True(session.Stable.Single(e => e.Id == roster2Id).Active);
                Assert.False(session.Stable.Single(e => e.Name == "Roster3").Active);
                Assert.False(session.Stable.Single(e => e.Name == "Roster4").Active);
            });
        }

        // Session 2: Brand-new EngineTestHost & GameSession on the SAME PersistenceRoot reloads active flags durably (R12007-10),
        // clears stale _pendingReserves on backing out of party setup (R12007-11), and starts cleanly from the active roster!
        using (EngineTestHost host2 = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = persistenceRoot }))
        {
            host2.Call(engine =>
            {
                ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
                GameSession session2 = new(library);
                CharacterStable.Load(engine, session2);
                session2.Refresh();
                string campaignBundle = Assert.Single(session2.Campaigns).Bundle;
                session2.Open(campaignBundle, seed: 2);

                Assert.Equal(10, session2.Stable.Count);
                Assert.Equal(6, session2.Stable.Count(e => e.RulesetId == "other-rules" && e.Active));
                Assert.True(session2.Stable.Single(e => e.Id == roster1Id).Active);
                Assert.True(session2.Stable.Single(e => e.Id == roster2Id).Active);

                using (JsonDocument loadCmd = JsonDocument.Parse("""{ "action": "stable-load-active" }"""))
                {
                    GameCommands.Run(session2, engine, loadCmd.RootElement);
                }

                Assert.Equal(2, session2.Party.Count);
                Assert.Equal(["Roster1", "Roster2"], session2.Party.Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());

                // R12007-16: Edit a member loaded via Load active roster, save back to stable, and reload active roster:
                // must update the existing active slot in place (no duplicate!) and reload the new equipment!
                string editedName = session2.Party[0].Name;
                int stableCountBeforeEdit = session2.Stable.Count;
                using (JsonDocument equipCmd = JsonDocument.Parse("""{ "action": "equip", "member": 0, "item": "cc-rules:wand" }"""))
                {
                    GameCommands.Run(session2, engine, equipCmd.RootElement);
                }

                using (JsonDocument saveMemberCmd = JsonDocument.Parse("""{ "action": "stable-save", "member": 0 }"""))
                {
                    GameCommands.Run(session2, engine, saveMemberCmd.RootElement);
                }

                Assert.Equal(stableCountBeforeEdit, session2.Stable.Count);
                Assert.True(session2.Stable.Single(e => e.Name == editedName).Active);

                using (JsonDocument reloadCmd = JsonDocument.Parse("""{ "action": "stable-load-active" }"""))
                {
                    GameCommands.Run(session2, engine, reloadCmd.RootElement);
                }

                Character reloadedEdited = session2.Party.Single(p => p.Name == editedName);
                Assert.Contains(reloadedEdited.Equipment.Copies, c => c.Item.Id == "wand");

                // R12007-11: Backing out of party setup and starting a normal campaign must NOT leak the previously loaded reserves!
                session2.Quit();
                session2.Open(campaignBundle, seed: 3);
                session2.Begin(engine);
                Assert.Equal(Screen.Play, session2.Screen);
                Assert.Single(session2.Runner!.State.Party);
                Assert.Equal("Starter", session2.Runner.State.Party[0].Name);
                Assert.Empty(session2.Runner.State.Roster);

                // Starting from the persisted active roster puts the 2 active members in Party and the 2 reserves in Roster!
                session2.Quit();
                session2.Open(campaignBundle, seed: 4);
                using (JsonDocument loadCmd2 = JsonDocument.Parse("""{ "action": "stable-load-active" }"""))
                {
                    GameCommands.Run(session2, engine, loadCmd2.RootElement);
                }

                session2.Begin(engine);
                Assert.Equal(Screen.Play, session2.Screen);
                Assert.Equal(["Roster1", "Roster2"], session2.Runner!.State.Party.Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
                Assert.Equal(["Roster3", "Roster4"], session2.Runner.State.Roster.Select(r => r.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
            });
        }
    }

    [Fact]
    public void LifepathCreation_WithExplicitEquipmentFlag_PreservesReplacementSemantics()
    {
        // R12007-13: Lifepath benefit equipment + explicit --equipment still replaces benefit equipment (does not double-add).
        using TempModules scratch = new();
        string lpDir = Path.Combine(scratch.Root, "lp-replace");
        Directory.CreateDirectory(lpDir);
        File.WriteAllText(Path.Combine(lpDir, "module.json"), """
            { "format": 1, "id": "lp-replace", "kind": "ruleset", "version": "1.0.0", "title": "LP Replace", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(lpDir, "core.json"), """
            [
              { "type": "attribute", "id": "body", "name": "Body", "min": 1, "max": 12, "default": 7 },
              { "type": "derived", "id": "craft", "name": "Craft", "value": "0" },
              { "type": "currency", "id": "credits", "name": "Credits" },
              { "type": "item", "id": "toolkit", "name": "Toolkit", "kind": "gear", "cost": 5, "currency": "credits", "weight": 1 },
              { "type": "item", "id": "blade", "name": "Blade", "kind": "weapon", "cost": 10, "currency": "credits", "weight": 1 },
              { "type": "character-creation", "id": "standard", "name": "Standard", "default": true, "attributes": ["body"], "attribute_roll": "7" },
              {
                "type": "lifepath",
                "id": "careers",
                "name": "Careers",
                "start_age": 18,
                "term_years": 4,
                "max_terms": 1,
                "qualification_previous_career_modifier": 0,
                "dice": {
                  "career": { "count": 1, "sides": 6 },
                  "skill": { "count": 1, "sides": 6 },
                  "aging": { "count": 1, "sides": 6 },
                  "benefit": { "count": 1, "sides": 6 }
                },
                "aging": { "start_age": 18, "start_term": 1, "term_modifier": 0, "zero_ends": false, "effects": [ { "min": -6, "max": 12, "changes": [] } ] },
                "careers": [
                  {
                    "id": "maker",
                    "name": "Maker",
                    "qualification": { "stat": "body", "target": 1 },
                    "survival": { "stat": "body", "target": 1 },
                    "reenlistment": { "target": 1 },
                    "skill_rolls": { "base": 1, "no_commission": 1, "commission": 1, "advancement": 1 },
                    "skills": [
                      {
                        "id": "personal",
                        "name": "Personal",
                        "entries": [
                          { "roll": 1, "kind": "skill", "stat": "craft" },
                          { "roll": 2, "kind": "skill", "stat": "craft" },
                          { "roll": 3, "kind": "skill", "stat": "craft" },
                          { "roll": 4, "kind": "skill", "stat": "craft" },
                          { "roll": 5, "kind": "skill", "stat": "craft" },
                          { "roll": 6, "kind": "skill", "stat": "craft" }
                        ]
                      }
                    ],
                    "benefits": {
                      "per_term": 1,
                      "rank_benefits": [],
                      "cash": [
                        { "roll": 1, "currency": "credits", "amount": 10 },
                        { "roll": 2, "currency": "credits", "amount": 10 },
                        { "roll": 3, "currency": "credits", "amount": 10 },
                        { "roll": 4, "currency": "credits", "amount": 10 },
                        { "roll": 5, "currency": "credits", "amount": 10 },
                        { "roll": 6, "currency": "credits", "amount": 10 }
                      ],
                      "material": [
                        { "roll": 1, "kind": "item", "item": "toolkit" },
                        { "roll": 2, "kind": "item", "item": "toolkit" },
                        { "roll": 3, "kind": "item", "item": "toolkit" },
                        { "roll": 4, "kind": "item", "item": "toolkit" },
                        { "roll": 5, "kind": "item", "item": "toolkit" },
                        { "roll": 6, "kind": "item", "item": "toolkit" }
                      ]
                    }
                  }
                ]
              }
            ]
            """);

        string noFlagPath = Path.Combine(scratch.Root, "benefit_only.json");
        using (StringWriter sw1 = new())
        {
            int code1 = TalesCli.Run([
                "character", "new", "--module", lpDir, "--name", "BenefitOnly",
                "--lifepath", "careers", "--career", "maker", "--terms", "1",
                "--skill-table", "personal", "--benefit", "material", "--seed", "1",
                "--out", noFlagPath, "--json",
            ], sw1, scratch.Root, TalesDomains.Default);
            Assert.True(code1 == TalesCli.Ok, sw1.ToString());
        }

        string replacedPath = Path.Combine(scratch.Root, "replaced.json");
        using (StringWriter sw2 = new())
        {
            int code2 = TalesCli.Run([
                "character", "new", "--module", lpDir, "--name", "Replaced",
                "--lifepath", "careers", "--career", "maker", "--terms", "1",
                "--skill-table", "personal", "--benefit", "material", "--seed", "1",
                "--equipment", "blade",
                "--out", replacedPath, "--json",
            ], sw2, scratch.Root, TalesDomains.Default);
            Assert.True(code2 == TalesCli.Ok, sw2.ToString());
        }

        ModuleSet set = ModuleLoader.Load(lpDir, []);
        List<ModuleDiagnostic> probs = [];
        Character benefitOnly = CharacterFile.Read(noFlagPath, set, probs)!;
        Character replaced = CharacterFile.Read(replacedPath, set, probs)!;
        Assert.Empty(probs);
        Assert.Equal(["toolkit"], benefitOnly.Equipment.Copies.Select(c => c.Item.Id).ToArray());
        Assert.Equal(["blade"], replaced.Equipment.Copies.Select(c => c.Item.Id).ToArray());
    }

    [Fact]
    public void RosterStartup_PreservesPackItemChargesAndNestedContainerContents()
    {
        // R12007-14: Starting a campaign from a persisted same-ruleset roster preserves non-default item copy
        // charges/state and nested container contents in both equipment and pack.
        using TempModules scratch = new();
        (_, _, string campDir) = WriteW7LikeCreationFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;

        List<ModuleDiagnostic> probs = [];
        Character hero = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Keeper", "fighter", "northfolk", Traits: new Dictionary<string, string> { ["gender"] = "male" }),
            new DiceRoller(DeterministicRandom.Shared, 11UL, "test"),
            probs)!;
        Assert.Empty(probs);

        Definition wandDef = rules.Find(DefinitionTypes.Item, "cc-rules:wand", out _)!;
        Definition satchelDef = rules.Find(DefinitionTypes.Item, "cc-rules:satchel", out _)!;
        Definition rationDef = rules.Find(DefinitionTypes.Item, "cc-rules:ration", out _)!;

        ItemCopy equippedWand = new(wandDef, new Dictionary<string, Value> { ["charges"] = Value.Of(3m) });
        hero.Equipment.Add(equippedWand);

        ItemCopy packWand = new(wandDef, new Dictionary<string, Value> { ["charges"] = Value.Of(2m) });
        hero.Pack.Add(packWand);

        ItemCopy nestedWand = new(wandDef, new Dictionary<string, Value> { ["charges"] = Value.Of(1m) });
        ItemCopy satchel = new(satchelDef, contents: [nestedWand, ItemCopy.Default(rationDef)]);
        hero.Pack.Add(satchel);

        string charPath = Path.Combine(scratch.Root, "keeper.json");
        File.WriteAllText(charPath, CharacterFile.ToJson(hero));
        string storeDir = Path.Combine(scratch.Root, "stateful-roster");

        using (StringWriter swAdd = new())
        {
            int addCode = TalesCli.Run([
                "character", "roster", "add", charPath,
                "--module", campDir, "--modules", scratch.Root,
                "--store", storeDir, "--active", "--json",
            ], swAdd, scratch.Root, TalesDomains.Default);
            Assert.True(addCode == TalesCli.Ok, swAdd.ToString());
        }

        string playScript = Path.Combine(scratch.Root, "stateful_play.txt");
        File.WriteAllText(playScript, "view cc-camp:roster_diag\n");
        string savePath = Path.Combine(scratch.Root, "stateful_save.json");
        using (StringWriter swPlay = new())
        {
            int playCode = TalesCli.Run([
                "play", "--campaign", campDir, "--modules", scratch.Root,
                "--roster", storeDir, "--script", playScript, "--save", savePath,
            ], swPlay, scratch.Root, TalesDomains.Default);
            Assert.True(playCode == TalesCli.Ok, swPlay.ToString());
        }

        List<ModuleDiagnostic> saveProbs = [];
        CampaignState reloaded = SaveFile.Read(File.ReadAllBytes(savePath), savePath, set, saveProbs)!;
        Assert.Empty(saveProbs);
        Character loadedHero = Assert.Single(reloaded.Party);
        ItemCopy loadedEqWand = loadedHero.Equipment.Copies.Single(c => c.Item.Id == "wand");
        Assert.Equal(3m, loadedEqWand.State["charges"].Number);

        ItemCopy loadedPackWand = loadedHero.Pack.Copies.Single(c => c.Item.Id == "wand");
        Assert.Equal(2m, loadedPackWand.State["charges"].Number);

        ItemCopy loadedSatchel = loadedHero.Pack.Copies.Single(c => c.Item.Id == "satchel");
        ItemCopy[] satchelContents = loadedSatchel.Contents.OfType<ItemCopy>().ToArray();
        Assert.Equal(2, satchelContents.Length);
        ItemCopy loadedNestedWand = satchelContents.Single(c => c.Item.Id == "wand");
        Assert.Equal(1m, loadedNestedWand.State["charges"].Number);
        Assert.Contains(satchelContents, c => c.Item.Id == "ration");
    }

    [Fact]
    public void CreationStageContext_PreservesEarlyRollsInStageOrder_WithoutLeakingAcrossCharacters()
    {
        // #12017: An early two-phase creation.step hook rolls a value before TakeLevels (HP roll),
        // persists it via per-creation `context` (and early `bitsets`/`choices`), reads it in
        // later steps and `creation.finalize`, does not leak to a second character, and survives save/load.
        using TempModules scratch = new();
        string rulesDir = Path.Combine(scratch.Root, "ctx-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            {
              "format": 1,
              "id": "ctx-rules",
              "kind": "ruleset",
              "version": "1.0.0",
              "title": "Creation Context Rules",
              "requires": [],
              "provenance": "Test fixture.",
              "scripts": { "files": ["scripts/creation_ctx.ts"] }
            }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18 },
              { "type": "attribute", "id": "vit", "name": "Vitality", "min": 3, "max": 18 },
              { "type": "track", "id": "hp", "name": "HP", "max": "0", "from_levels": true },
              {
                "type": "class",
                "id": "adventurer",
                "name": "Adventurer",
                "levels": [
                  { "xp": 0, "hp": "1d10" }
                ]
              },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "method": "array",
                "attributes": ["str", "vit"],
                "array": [12, 14]
              }
            ]
            """);

        Directory.CreateDirectory(Path.Combine(rulesDir, "scripts"));
        File.WriteAllText(Path.Combine(rulesDir, "scripts", "creation_ctx.ts"), """
            hook("creation.step", {
                when: (q) => q.stage === "class" || q.stage === "skills",
                run: (q) => {
                    const draft = JSON.parse(q.draft_json) as {
                        context?: Record<string, unknown>;
                        stage_choices?: Record<string, unknown>;
                        bitsets?: Record<string, number[]>;
                    };
                    if (q.stage === "class") {
                        if (q.name === "EarlyRoller") {
                            const ageDays = roll(1000) - 1 + 6570;
                            return JSON.stringify({
                                choices: { rolled_early: true },
                                context: { age_days: ageDays, transient: "drop-me" },
                                maps: { raw: { ignored_bool: true, early_valid: 42 } },
                                bitsets: { marks: [3, "not-a-number", 9] },
                            });
                        }
                        // Second character must see a clean empty context & stage_choices.
                        return JSON.stringify({
                            context: {
                                saw_prior_age: draft.context && "age_days" in draft.context ? 1 : 0,
                                saw_prior_choice: draft.stage_choices && "class" in draft.stage_choices ? 1 : 0,
                            },
                        });
                    }
                    if (q.stage === "skills") {
                        const ctx = draft.context ?? {};
                        const hasMarks = Array.isArray(draft.bitsets?.marks) && draft.bitsets!.marks.indexOf(3) >= 0;
                        return JSON.stringify({
                            context: {
                                transient: null,
                                saw_age_in_skills: typeof ctx["age_days"] === "number" ? 1 : 0,
                                saw_choice_in_skills: draft.stage_choices && "class" in draft.stage_choices ? 1 : 0,
                                saw_marks_in_skills: hasMarks ? 1 : 0,
                            },
                        });
                    }
                    return "{}";
                },
            });

            hook("creation.finalize", (q) => {
                if (q.name === "FalseMaps") {
                    return JSON.stringify({
                        maps: false,
                        bitsets: false,
                        tags: ["kept_despite_false_maps"],
                    });
                }
                const summary = JSON.parse(q.character_json) as {
                    context?: Record<string, unknown>;
                    stage_choices?: Record<string, unknown>;
                    bitsets?: Record<string, number[]>;
                };
                const ctx = summary.context ?? {};
                const rawMap: Record<string, number> = {
                    has_transient: "transient" in ctx ? 1 : 0,
                    saw_age_in_skills: typeof ctx["saw_age_in_skills"] === "number" ? (ctx["saw_age_in_skills"] as number) : 0,
                    saw_choice_in_skills: typeof ctx["saw_choice_in_skills"] === "number" ? (ctx["saw_choice_in_skills"] as number) : 0,
                    saw_marks_in_skills: typeof ctx["saw_marks_in_skills"] === "number" ? (ctx["saw_marks_in_skills"] as number) : 0,
                    saw_class_choice_in_finalize: summary.stage_choices && "class" in summary.stage_choices ? 1 : 0,
                    saw_prior_age: typeof ctx["saw_prior_age"] === "number" ? (ctx["saw_prior_age"] as number) : 0,
                    saw_prior_choice: typeof ctx["saw_prior_choice"] === "number" ? (ctx["saw_prior_choice"] as number) : 0,
                };
                if (typeof ctx["age_days"] === "number") {
                    rawMap["age_days"] = ctx["age_days"] as number;
                }
                return JSON.stringify({
                    maps: { raw: rawMap },
                });
            });
            """);

        using (StringWriter valSw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", rulesDir, "--json"], valSw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, valSw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(rulesDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;

        // Expected RNG sequence for seed 777:
        // 1st roll: creation.step("class") calls roll(1000) -> age_days = r1 - 1 + 6570
        // 2nd roll: TakeLevels calls roll(1, 10) -> starting HP = r2
        DiceRoller expectedDice = new(DeterministicRandom.Shared, 777UL, "ctx-order");
        decimal expectedAgeDays = expectedDice.Roll(1, 1000) - 1m + 6570m;
        decimal expectedHp = expectedDice.Roll(1, 10);

        List<ModuleDiagnostic> probs = [];
        Character first = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("EarlyRoller", "adventurer", null),
            new DiceRoller(DeterministicRandom.Shared, 777UL, "ctx-order"),
            probs)!;
        Assert.Empty(probs);
        Assert.NotNull(first);

        // Verify strict RNG stage order (early age roll BEFORE HP roll):
        Assert.Equal(expectedAgeDays, first.Maps["raw"]["age_days"]);
        Assert.Equal(42m, first.Maps["raw"]["early_valid"]);
        Assert.False(first.Maps["raw"].ContainsKey("ignored_bool"));
        Assert.Equal(expectedHp, first.Tracks["hp"].Max);
        Assert.Equal(expectedHp, first.Tracks["hp"].Current);
        Assert.Equal(0m, first.Maps["raw"]["has_transient"]);
        Assert.Equal(1m, first.Maps["raw"]["saw_age_in_skills"]);
        Assert.Equal(1m, first.Maps["raw"]["saw_choice_in_skills"]);
        Assert.Equal(1m, first.Maps["raw"]["saw_marks_in_skills"]);
        Assert.Equal(1m, first.Maps["raw"]["saw_class_choice_in_finalize"]);
        Assert.Equal([3, 9], first.Bitsets["marks"].ToArray());

        // Second character from the same RuleSet must receive clean per-creation context & stage_choices:
        Character second = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("CleanSlate", "adventurer", null),
            new DiceRoller(DeterministicRandom.Shared, 888UL, "ctx-order"),
            probs)!;
        Assert.Empty(probs);
        Assert.NotNull(second);
        Assert.False(second.Maps["raw"].ContainsKey("age_days"));
        Assert.Equal(0m, second.Maps["raw"]["saw_prior_age"]);
        Assert.Equal(0m, second.Maps["raw"]["saw_prior_choice"]);
        Assert.Equal(0m, second.Maps["raw"]["saw_age_in_skills"]);
        Assert.Equal(0m, second.Maps["raw"]["saw_marks_in_skills"]);
        Assert.False(second.Bitsets.ContainsKey("marks"));

        // Save/load round-trip preserves maps and bitsets:
        string savedCharPath = Path.Combine(scratch.Root, "early_roller.json");
        File.WriteAllText(savedCharPath, CharacterFile.ToJson(first));
        Character reloaded = CharacterFile.Read(savedCharPath, set, probs)!;
        Assert.Empty(probs);
        Assert.Equal(expectedAgeDays, reloaded.Maps["raw"]["age_days"]);
        Assert.Equal([3, 9], reloaded.Bitsets["marks"].ToArray());

        // Finalize hooks returning `maps: false` / `bitsets: false` (e.g. `cond && obj`) still succeed:
        Character falseMaps = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("FalseMaps", "adventurer", null),
            new DiceRoller(DeterministicRandom.Shared, 999UL, "ctx-order"),
            probs)!;
        Assert.Empty(probs);
        Assert.NotNull(falseMaps);
        Assert.Contains("kept_despite_false_maps", falseMaps.Tags);
    }

    [Fact]
    public void CreationFinalize_SeedsNamedPoolsAndTracks_UsableByOpsAndPreservedAcrossSaveLoad()
    {
        // #12018: creation.finalize observes existing class-seeded pools, tracks, and starting spells,
        // seeds spell-dependent named pools and track current/max values, preserves them across
        // CharacterFile/SaveFile round-trips and CLI JSON output, and works with pool_get/set_pool/restore_pools.
        using TempModules scratch = new();
        string rulesDir = Path.Combine(scratch.Root, "pool-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            {
              "format": 1,
              "id": "pool-rules",
              "kind": "ruleset",
              "version": "1.0.0",
              "title": "Creation Pools Rules",
              "requires": [],
              "provenance": "Test fixture.",
              "scripts": { "files": ["scripts/pool_finalize.ts"] }
            }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
            [
              { "type": "attribute", "id": "pie", "name": "Piety", "min": 3, "max": 18 },
              { "type": "attribute", "id": "vit", "name": "Vitality", "min": 3, "max": 18 },
              { "type": "track", "id": "hp", "name": "HP", "max": "0", "from_levels": true },
              { "type": "track", "id": "stamina", "name": "Stamina", "max": "self.vit * 2" },
              {
                "type": "spell",
                "id": "spark",
                "name": "Spark",
                "school": "fire",
                "lists": { "mage": 1 },
                "range": "touch",
                "duration": "instant",
                "area": "one",
                "casting_time": "1 action",
                "field": { "target": "ally", "operations": [ { "op": "heal", "track": "hp", "amount": "1" } ] },
                "description": "A spark of fire."
              },
              {
                "type": "class",
                "id": "mage",
                "name": "Mage",
                "levels": [
                  { "xp": 0, "hp": "6" }
                ],
                "pools": {
                  "earth": "self.pie"
                }
              },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "method": "array",
                "attributes": ["pie", "vit"],
                "array": [12, 10],
                "starting_kits": [
                  { "class": "mage", "spells": ["spark"] }
                ]
              }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(rulesDir, "scripts"));
        File.WriteAllText(Path.Combine(rulesDir, "scripts", "pool_finalize.ts"), """
            hook("creation.finalize", (q) => {
                if (q.name === "BadTrack") {
                    return JSON.stringify({
                        tracks: { nonexistent_track: { current: 5, max: 5 } },
                    });
                }
                const summary = JSON.parse(q.character_json) as {
                    attributes: Record<string, number>;
                    spells: string[];
                    pools: Record<string, { current: number; max: number }>;
                    tracks: Record<string, { current: number; max: number }>;
                };
                const pie = summary.attributes["pie"] ?? 0;
                const knowsSpark = summary.spells.indexOf("pool-rules:spark") >= 0;
                const fireMax = knowsSpark ? Math.floor(2 * (pie / 6) + 1) : 0;
                const earthBefore = summary.pools["earth"]?.max ?? 0;
                const staminaBefore = summary.tracks["stamina"]?.max ?? 0;
                return JSON.stringify({
                    pools: {
                        fire: { current: fireMax, max: fireMax },
                        water: { current: 3, max: 7 },
                        mental: 9,
                        overcharge: { current: 8, max: 5, clamp: false },
                    },
                    tracks: {
                        stamina: { current: 24, max: 30 },
                        hp: { current: 8, max: 10 },
                    },
                    maps: {
                        observed: { earth_before: earthBefore, stamina_before: staminaBefore },
                    },
                });
            });
            """);

        string artDir = Path.Combine(scratch.Root, "pool-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            {
              "format": 1,
              "id": "pool-art",
              "kind": "assets",
              "version": "1.0.0",
              "title": "Creation Pools Art",
              "requires": [],
              "provenance": "Test fixture."
            }
            """);

        string campDir = Path.Combine(scratch.Root, "pool-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "pool-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Creation Pools Camp",
              "requires": [
                { "id": "pool-rules", "version": ">=1.0.0" },
                { "id": "pool-art", "version": ">=1.0.0" }
              ],
              "provenance": "Test fixture.",
              "scripts": { "files": ["scripts/camp_ops.ts"] }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "defs.json"), """
            [
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              { "type": "npc", "id": "lead", "character": { "name": "Lead", "creation": "pool-rules:standard", "levels": [{ "class": "pool-rules:mage", "gain": 6 }], "attributes": { "pie": 12, "vit": 10 }, "tracks": { "hp": { "current": 6, "max": 6 }, "stamina": { "current": 20 } } } },
              { "type": "campaign", "id": "main", "name": "Pool Camp", "start": { "area": "hall", "entry": "start" }, "party": { "min": 1, "max": 6 }, "starting_party": ["lead"] }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "camp_ops.ts"), """
            command("spend-fire", () => {
                op({ op: "set_pool", member: party().members[0]!.id, pool: "fire", delta_current: -2 });
            });
            command("restore-all", () => {
                op({ op: "restore_pools", member: party().members[0]!.id });
            });
            project("pool_diag", () => {
                const fire = pool_get(party().members[0]!.id, "fire");
                const water = pool_get(party().members[0]!.id, "water");
                const earth = pool_get(party().members[0]!.id, "earth");
                return `fire=${fire?.current}/${fire?.max}|water=${water?.current}/${water?.max}|earth=${earth?.current}/${earth?.max}`;
            });
            """);

        using (StringWriter sw1 = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", rulesDir, "--json"], sw1, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw1.ToString());
        }

        using (StringWriter sw2 = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--modules", scratch.Root, "--json"], sw2, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw2.ToString());
        }

        // 1. CLI `tales character new --json` exposes finalized pools & tracks and saves them cleanly:
        string charPath = Path.Combine(scratch.Root, "pyro.json");
        using (StringWriter cliSw = new())
        {
            int code = TalesCli.Run([
                "character", "new",
                "--module", rulesDir,
                "--class", "mage",
                "--name", "Pyro",
                "--seed", "1",
                "--out", charPath,
                "--json",
            ], cliSw, scratch.Root, TalesDomains.Default);
            Assert.True(code == TalesCli.Ok, cliSw.ToString());
            string cliJson = cliSw.ToString();
            Assert.Contains("\"fire\"", cliJson, StringComparison.Ordinal);
            Assert.Contains("\"water\"", cliJson, StringComparison.Ordinal);
            Assert.Contains("\"earth\"", cliJson, StringComparison.Ordinal);
            Assert.Contains("\"stamina\"", cliJson, StringComparison.Ordinal);
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));

        List<ModuleDiagnostic> probs = [];
        Character loaded = CharacterFile.Read(charPath, set, probs)!;
        Assert.Empty(probs);

        // Class `pools` expression still ran before finalize (earth = pie = 12), and finalize observed it:
        Assert.Equal(12m, loaded.Maps["observed"]["earth_before"]);
        Assert.Equal(20m, loaded.Maps["observed"]["stamina_before"]);
        Assert.Equal(12m, loaded.Pools["earth"].Current);
        Assert.Equal(12m, loaded.Pools["earth"].Max);

        // Finalize-seeded pools (fire = 2*(12/6)+1 = 5, water = 3/7, mental = 9/9) and tracks (stamina = 24/30, hp = 8/10):
        Assert.Equal(5m, loaded.Pools["fire"].Current);
        Assert.Equal(5m, loaded.Pools["fire"].Max);
        Assert.Equal(3m, loaded.Pools["water"].Current);
        Assert.Equal(7m, loaded.Pools["water"].Max);
        Assert.Equal(9m, loaded.Pools["mental"].Current);
        Assert.Equal(9m, loaded.Pools["mental"].Max);
        Assert.Equal(24m, loaded.Tracks["stamina"].Current);
        Assert.Equal(30m, loaded.Tracks["stamina"].Max);
        Assert.Equal(8m, loaded.Tracks["hp"].Current);
        Assert.Equal(10m, loaded.Tracks["hp"].Max);

        // 2. Normal campaign pool operations & SaveFile round-trip work seamlessly on the finalized character:
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, [loaded], seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("spend-fire", DeterministicRandom.Shared);
        Assert.Equal(3m, runner.State.Party[0].Pools["fire"].Current);
        Assert.Equal(5m, runner.State.Party[0].Pools["fire"].Max);

        byte[] savedBytes = System.Text.Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set));
        CampaignState reloadedSave = SaveFile.Read(savedBytes, "save.json", set, probs)!;
        Assert.Empty(probs);
        Assert.Equal(3m, reloadedSave.Party[0].Pools["fire"].Current);
        Assert.Equal(5m, reloadedSave.Party[0].Pools["fire"].Max);
        Assert.Equal(24m, reloadedSave.Party[0].Tracks["stamina"].Current);
        Assert.Equal(30m, reloadedSave.Party[0].Tracks["stamina"].Max);

        CampaignRunner restored = new(rules, reloadedSave);
        restored.Execute("restore-all", DeterministicRandom.Shared);
        Assert.Equal(5m, restored.State.Party[0].Pools["fire"].Current);
        Assert.Equal(7m, restored.State.Party[0].Pools["water"].Current);

        // 3. Unknown track ID in creation.finalize fails with a clear diagnostic:
        List<ModuleDiagnostic> badProbs = [];
        Character? bad = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("BadTrack", "mage", null),
            new DiceRoller(DeterministicRandom.Shared, 1UL, "test"),
            badProbs);
        Assert.Null(bad);
        Assert.Contains(badProbs, p => p.Message.Contains("nonexistent_track", StringComparison.Ordinal));

        // 4. R12018-4: Individual stable import (`CharacterImport.Import`) preserves seeded pools and custom track maxima:
        Character pristine = CharacterFile.Read(charPath, set, probs)!;
        using (JsonDocument charDoc = JsonDocument.Parse(CharacterFile.ToJson(pristine)))
        {
            CharacterImportResult impRes = CharacterImport.Import(charDoc.RootElement, "pyro.json", set, campaign);
            Assert.True(impRes.Succeeded, string.Join(Environment.NewLine, impRes.Problems));
            Character imported = impRes.Character!;
            Assert.Equal(5m, imported.Pools["fire"].Current);
            Assert.Equal(5m, imported.Pools["fire"].Max);
            Assert.Equal(3m, imported.Pools["water"].Current);
            Assert.Equal(7m, imported.Pools["water"].Max);
            Assert.Equal(8m, imported.Pools["overcharge"].Current);
            Assert.Equal(5m, imported.Pools["overcharge"].Max);
            Assert.Equal(24m, imported.Tracks["stamina"].Current);
            Assert.Equal(30m, imported.Tracks["stamina"].Max);
            Assert.Equal(8m, imported.Tracks["hp"].Current);
            Assert.Equal(10m, imported.Tracks["hp"].Max);
        }

        // 5. R12018-1: Party creation screen UI projection exposes seeded named pools:
        JsonObject projectedMember = RustyTales.Game.SessionProjection.Member(rules, pristine, _ => null);
        JsonArray projectedPools = projectedMember["pools"]!.AsArray();
        JsonObject firePool = projectedPools.Select(n => n!.AsObject()).Single(o => o["id"]!.GetValue<string>() == "fire");
        Assert.Equal(5, firePool["current"]!.GetValue<double>());
        Assert.Equal(5, firePool["max"]!.GetValue<double>());
        JsonObject waterPool = projectedPools.Select(n => n!.AsObject()).Single(o => o["id"]!.GetValue<string>() == "water");
        Assert.Equal(3, waterPool["current"]!.GetValue<double>());
        Assert.Equal(7, waterPool["max"]!.GetValue<double>());
    }

    [Fact]
    public void CreationFinalize_HandlesEffectiveTrackMaxWithModifiers_DeferredMaxFormula_AndTrackBeforeSpellValidation()
    {
        // Covers R12018-2 (un-evaluable formula track max before finalize does not crash),
        // R12018-3 (finalize seeds magic track before validating a spell grant in the same response),
        // and R12018-5 (effective track `max` includes modifiers & writing `max` avoids double-counting).
        using TempModules scratch = new();
        string rulesDir = Path.Combine(scratch.Root, "track-edge-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            {
              "format": 1,
              "id": "track-edge-rules",
              "kind": "ruleset",
              "version": "1.0.0",
              "title": "Finalize Track Edge Rules",
              "requires": [],
              "provenance": "Test fixture.",
              "scripts": { "files": ["scripts/edge_finalize.ts"] }
            }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
            [
              { "type": "attribute", "id": "vit", "name": "Vitality", "min": 0, "max": 20 },
              { "type": "track", "id": "hp", "name": "HP", "max": "0", "from_levels": true },
              { "type": "track", "id": "magic", "name": "Magic", "max": "0" },
              { "type": "track", "id": "ratio", "name": "Ratio", "start": "0", "max": "20 / self.vit" },
              { "type": "track", "id": "stamina_roll", "name": "StaminaRoll", "max": "10 + 1d6" },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "slot", "id": "neck", "name": "Neck", "kinds": ["amulet"], "count": 1 },
              {
                "type": "item",
                "id": "stamina_amulet",
                "name": "Amulet of Vigor",
                "kind": "amulet",
                "cost": 10,
                "currency": "gp",
                "weight": 0.5,
                "modifiers": [
                  { "track": "ratio", "value": "2" }
                ]
              },
              {
                "type": "spell",
                "id": "bolt",
                "name": "Bolt",
                "school": "arcane",
                "lists": { "wizard": 1 },
                "range": "medium",
                "duration": "instant",
                "area": "one",
                "casting_time": "1 action",
                "cost": { "magic": "1" },
                "field": { "target": "ally", "operations": [ { "op": "heal", "track": "hp", "amount": "1" } ] },
                "description": "Arcane bolt."
              },
              {
                "type": "class",
                "id": "wizard",
                "name": "Wizard",
                "levels": [
                  { "xp": 0, "hp": "10", "hp_bonus": "2" }
                ]
              },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "method": "array",
                "attributes": ["vit"],
                "array": [0]
              }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(rulesDir, "scripts"));
        File.WriteAllText(Path.Combine(rulesDir, "scripts", "edge_finalize.ts"), """
            hook("creation.finalize", {
                when: () => true,
                run: (q) => {
                    const summary = JSON.parse(q.character_json) as {
                        tracks: Record<string, { current: number | null; max: number | null; base_max: number | null }>;
                    };
                    const karma = roll(100);
                    return JSON.stringify({
                        attributes: { vit: 4 },
                        equipment: ["stamina_amulet", null, false],
                        tracks: {
                            hp: { current: 12, max: 12 },
                            magic: { current: 3, max: 3 },
                            ratio: { current: 10, max: 10 },
                        },
                        spells: ["bolt"],
                        maps: {
                            observed: {
                                hp_eff_before: summary.tracks["hp"]?.max ?? -1,
                                hp_base_before: summary.tracks["hp"]?.base_max ?? -1,
                                ratio_was_null: summary.tracks["ratio"]?.max === null ? 1 : 0,
                                karma: karma,
                            },
                        },
                    });
                },
            });
            """);

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", rulesDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(rulesDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;

        // R12017-4: Verify complete roll order for formula-backed track (1d6) followed by finalize roll (1d100):
        // TracksToJson must NOT consume an extra 1d6 from creation dice!
        DiceRoller expectedDice = new(DeterministicRandom.Shared, 1UL, "test");
        decimal expectedStaminaStart = 10m + expectedDice.Roll(1, 6);
        decimal expectedKarma = expectedDice.Roll(1, 100);

        List<ModuleDiagnostic> probs = [];
        Character hero = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("EdgeMage", "wizard", null),
            new DiceRoller(DeterministicRandom.Shared, 1UL, "test"),
            probs)!;
        Assert.Empty(probs);
        Assert.NotNull(hero);

        Assert.Equal(expectedStaminaStart, hero.Tracks["stamina_roll"].Current);
        Assert.Equal(expectedKarma, hero.Maps["observed"]["karma"]);

        // R12018-2 & R12018-6 & R12017-5:
        // - ratio track had max "20 / self.vit" with vit=0; snapshot tolerated it with max=null.
        // - stamina_amulet (+2 ratio) granted alongside [null, false] conditional omissions in same response:
        //   effective ratio max in play must be 10 (base 8 + amulet 2), NOT 12!
        Assert.Equal(1m, hero.Maps["observed"]["ratio_was_null"]);
        Assert.Contains(hero.Equipment.Copies, c => c.Item.Id == "stamina_amulet");
        Assert.Equal(8m, hero.Tracks["ratio"].Max);
        Evaluator evalRatio = new(rules, null);
        Assert.Equal(10m, evalRatio.KnownTrackMax(hero.ToCreature(), rules.Tracks["ratio"]));

        // R12018-3: magic track seeded to 3/3 BEFORE validating spell grant "bolt" (cost 1 magic):
        Assert.Contains(hero.Spells, s => s.Id == "bolt");
        Assert.Equal(3m, hero.Tracks["magic"].Current);
        Assert.Equal(3m, hero.Tracks["magic"].Max);

        // R12018-5: before finalize, hp effective max was 12 (10 base + 2 hp_bonus), base_max was 10;
        // returning max: 12 stores base 10 so effective max in play remains 12 (NOT 14)!
        Assert.Equal(12m, hero.Maps["observed"]["hp_eff_before"]);
        Assert.Equal(10m, hero.Maps["observed"]["hp_base_before"]);
        Assert.Equal(10m, hero.Tracks["hp"].Max);
        Evaluator eval = new(rules, null);
        Assert.Equal(12m, eval.KnownTrackMax(hero.ToCreature(), rules.Tracks["hp"]));
        SheetTrack hpSheet = CharacterSheet.Tracks(rules, hero).Single(t => t.Track.Id == "hp");
        Assert.Equal(12m, hpSheet.Max);
        Assert.Equal(12m, hpSheet.Current);
    }

    [Fact]
    public void StartingKitsAndCreationHooks_SupportPerCopyItemLevelsChargesAndMetadata()
    {
        // #12019: starting_kits and creation.step/finalize support { item, level?, charges?, count?, identified?, cursed?, state? }
        // alongside bare item ID strings; distinct copies keep distinct levels/charges/identified across
        // CharacterFile/SaveFile round-trips, CLI output, and item mechanics (`item.level`).
        using TempModules scratch = new();
        string rulesDir = Path.Combine(scratch.Root, "kit-level-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            {
              "format": 1,
              "id": "kit-level-rules",
              "kind": "ruleset",
              "version": "1.0.0",
              "title": "Starting Kit Item Level Rules",
              "requires": [],
              "provenance": "Test fixture.",
              "scripts": { "files": ["scripts/kit_levels.ts"] }
            }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18 },
              { "type": "track", "id": "hp", "name": "HP", "max": "0", "from_levels": true },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "slot", "id": "hand", "name": "Hand", "kinds": ["weapon"], "count": 1 },
              { "type": "item_state", "id": "wear", "value_type": "number", "initial": "0" },
              {
                "type": "item",
                "id": "elixir",
                "name": "Elixir",
                "unknown_name": "Strange Vial",
                "kind": "consumable",
                "level": 1,
                "charges": 3,
                "cost": 10,
                "currency": "gp",
                "weight": 1,
                "use": {
                  "operations": [
                    { "op": "heal", "track": "hp", "amount": "item.level * 2" }
                  ]
                }
              },
              {
                "type": "item",
                "id": "blade",
                "name": "Runed Blade",
                "kind": "weapon",
                "level": 1,
                "equip_when": "item.level >= 3",
                "state": { "wear": "0" },
                "cost": 25,
                "currency": "gp",
                "weight": 2,
                "modifiers": [
                  { "stat": "str", "value": "item.level" }
                ]
              },
              {
                "type": "item",
                "id": "ration",
                "name": "Ration",
                "kind": "consumable",
                "cost": 2,
                "currency": "gp",
                "weight": 1
              },
              {
                "type": "item",
                "id": "arrows",
                "name": "Arrows",
                "kind": "ammo",
                "stackable": true,
                "max_stack": 10,
                "cost": 1,
                "currency": "gp",
                "weight": 0.1
              },
              {
                "type": "class",
                "id": "scout",
                "name": "Scout",
                "levels": [
                  { "xp": 0, "hp": "10" }
                ]
              },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "method": "array",
                "attributes": ["str"],
                "array": [10],
                "starting_kits": [
                  {
                    "class": "scout",
                    "equipment": [
                      { "item": "blade", "level": 3, "state": { "wear": 3 } }
                    ],
                    "pack": [
                      "ration",
                      { "item": "elixir", "level": 2, "charges": 1, "identified": true },
                      { "item": "elixir", "level": 5, "charges": 2, "identified": false },
                      { "item": "arrows", "count": 8 }
                    ]
                  }
                ]
              }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(rulesDir, "scripts"));
        File.WriteAllText(Path.Combine(rulesDir, "scripts", "kit_levels.ts"), """
            hook("creation.step", (q) => {
                if (q.stage === "kits" && q.name === "KitScout") {
                    return JSON.stringify({
                        pack: [{ item: "elixir", level: 6, charges: 2, identified: true }],
                    });
                }
                return null;
            });

            hook("creation.finalize", (q) => {
                if (q.name === "OverStack") {
                    return JSON.stringify({
                        pack: [{ item: "arrows", count: 12 }],
                    });
                }
                if (q.name === "ZeroStack") {
                    return JSON.stringify({
                        pack: [{ item: "arrows", count: 0 }],
                    });
                }
                const summary = JSON.parse(q.character_json) as {
                    pack_items?: Array<{ item: string; level: number | null; charges: number | null; identified: boolean }>;
                    equipment_items?: Array<{ item: string; level: number | null }>;
                };
                const seenPackLevels = (summary.pack_items ?? [])
                    .filter(it => it.item === "kit-level-rules:elixir")
                    .map(it => it.level ?? 0);
                const bladeLevel = (summary.equipment_items ?? []).find(it => it.item === "kit-level-rules:blade")?.level ?? 0;
                return JSON.stringify({
                    pack: [
                        { item: "elixir", level: 7, charges: 3, identified: true },
                    ],
                    maps: {
                        kit_check: {
                            blade_level: bladeLevel,
                            elixir_sum: seenPackLevels.reduce((a, b) => a + b, 0),
                        },
                    },
                });
            });
            """);

        using (StringWriter valSw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", rulesDir, "--json"], valSw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, valSw.ToString());
        }

        // Verify `tales schema character-creation` documents the per-copy item entry shape:
        using (StringWriter schemaSw = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "character-creation", "--json"], schemaSw, scratch.Root, TalesDomains.Default));
            Assert.Contains("level?", schemaSw.ToString(), StringComparison.Ordinal);
        }

        string charPath = Path.Combine(scratch.Root, "scout.json");
        using (StringWriter cliSw = new())
        {
            int code = TalesCli.Run([
                "character", "new",
                "--module", rulesDir,
                "--class", "scout",
                "--name", "KitScout",
                "--seed", "1",
                "--out", charPath,
                "--json",
            ], cliSw, scratch.Root, TalesDomains.Default);
            Assert.True(code == TalesCli.Ok, cliSw.ToString());
            string outJson = cliSw.ToString();
            Assert.Contains("\"level\": 3", outJson, StringComparison.Ordinal);
            Assert.Contains("\"level\": 5", outJson, StringComparison.Ordinal);
            Assert.Contains("\"level\": 7", outJson, StringComparison.Ordinal);
        }

        ModuleSet set = ModuleLoader.Load(rulesDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        List<ModuleDiagnostic> probs = [];
        Character loaded = CharacterFile.Read(charPath, set, probs)!;
        Assert.Empty(probs);

        // Finalize saw both kit elixirs (2 + 5) plus kits-step elixir (6) = 13, and equipped blade level (3):
        Assert.Equal(3m, loaded.Maps["kit_check"]["blade_level"]);
        Assert.Equal(13m, loaded.Maps["kit_check"]["elixir_sum"]);

        // Equipped blade carries level 3, custom item_state wear=3 (R12019-6), AND its modifier (`stat: str, value: item.level`) applies +3 str (10 -> 13):
        ItemCopy blade = Assert.Single(loaded.Equipment.Copies);
        Assert.Equal("blade", blade.Item.Id);
        Assert.Equal(3, blade.Level);
        Assert.Equal(3m, blade.State["wear"].Number);
        Evaluator eval = new(set.Rules!, null);
        Assert.Equal(13m, eval.Stat(loaded.ToCreature(), "str").Number);

        // R12019-5: Campaign import evaluates `equip_when: "item.level >= 3"` against the actual imported copy (level 3), keeping the blade:
        using (JsonDocument importDoc = JsonDocument.Parse(File.ReadAllText(charPath)))
        {
            CharacterImportResult imported = CharacterImport.Import(importDoc.RootElement, charPath, set);
            Assert.True(imported.Succeeded, string.Join(Environment.NewLine, imported.Problems));
            ItemCopy importedBlade = Assert.Single(imported.Character!.Equipment.Copies);
            Assert.Equal("blade", importedBlade.Item.Id);
            Assert.Equal(3, importedBlade.Level);
            Assert.Equal(3m, importedBlade.State["wear"].Number);
        }

        // Pack holds the plain string ration, 8 arrows (R12019-4), plus 4 distinct elixir copies with levels 2, 5, 6, and 7:
        ItemCopy[] packCopies = loaded.Pack.Copies.ToArray();
        Assert.Equal(6, packCopies.Length);
        Assert.Equal("ration", packCopies[0].Item.Id);
        ItemCopy arrows = packCopies.Single(c => c.Item.Id == "arrows");
        Assert.Equal(8, arrows.Count);

        ItemCopy[] elixirs = packCopies.Where(c => c.Item.Id == "elixir").ToArray();
        Assert.Equal(4, elixirs.Length);
        Assert.Equal(2, elixirs[0].Level);
        Assert.Equal(1, elixirs[0].Charges);
        Assert.True(elixirs[0].Identified);

        Assert.Equal(5, elixirs[1].Level);
        Assert.Equal(2, elixirs[1].Charges);
        Assert.False(elixirs[1].Identified);

        Assert.Equal(6, elixirs[2].Level);
        Assert.Equal(2, elixirs[2].Charges);
        Assert.True(elixirs[2].Identified);

        Assert.Equal(7, elixirs[3].Level);
        Assert.Equal(3, elixirs[3].Charges);
        Assert.True(elixirs[3].Identified);

        // R12019-4: Finalize hook granting count > max_stack or count <= 0 is refused cleanly:
        List<ModuleDiagnostic> overProbs = [];
        Assert.Null(CharacterRules.Create(set.Rules!, Character.StampsOf(set), new CreationRequest("OverStack", "scout", null), new DiceRoller(DeterministicRandom.Shared, 1UL, "test"), overProbs));
        Assert.Contains(overProbs, p => p.Message.Contains("max_stack", StringComparison.Ordinal));

        List<ModuleDiagnostic> zeroProbs = [];
        Assert.Null(CharacterRules.Create(set.Rules!, Character.StampsOf(set), new CreationRequest("ZeroStack", "scout", null), new DiceRoller(DeterministicRandom.Shared, 1UL, "test"), zeroProbs));
        Assert.Contains(zeroProbs, p => p.Message.Contains("count must be a whole number >= 1", StringComparison.Ordinal));

        // R12019-3: CharacterFile.Read accepts top-level shorthand { "item": "kit-level-rules:elixir", "level": 5 } cleanly:
        string shorthandCharPath = Path.Combine(scratch.Root, "shorthand.json");
        File.WriteAllText(shorthandCharPath, """
            {
              "format": 1,
              "modules": [{ "id": "kit-level-rules", "version": "1.0.0" }],
              "name": "ShorthandScout",
              "creation": "kit-level-rules:standard",
              "levels": [{ "class": "kit-level-rules:scout", "gain": 10 }],
              "attributes": { "str": 10 },
              "tracks": { "hp": { "current": 10, "max": 10 } },
              "pack": [
                { "item": "kit-level-rules:elixir", "level": 5, "charges": 2, "identified": false },
                { "item": "kit-level-rules:arrows", "count": 20 }
              ]
            }
            """);
        List<ModuleDiagnostic> shortProbs = [];
        Character shortLoaded = CharacterFile.Read(shorthandCharPath, set, shortProbs)!;
        Assert.Empty(shortProbs);
        ItemCopy shortElixir = shortLoaded.Pack.Copies.Single(c => c.Item.Id == "elixir");
        Assert.Equal(5, shortElixir.Level);
        Assert.Equal(2, shortElixir.Charges);
        Assert.False(shortElixir.Identified);
        // R12019-7: Saved stacks exceeding max_stack (e.g. dynamic shop bundles) are preserved on decode instead of dropped:
        Assert.Equal(20, shortLoaded.Pack.Copies.Single(c => c.Item.Id == "arrows").Count);

        // R12019-1: Module validation catches invalid starting-kit item state & bad stack count with exact JSON paths:
        string badKitDir = Path.Combine(scratch.Root, "bad-kit-rules");
        Directory.CreateDirectory(badKitDir);
        File.WriteAllText(Path.Combine(badKitDir, "module.json"), """
            {
              "format": 1,
              "id": "bad-kit-rules",
              "kind": "ruleset",
              "version": "1.0.0",
              "title": "Bad Kit Rules",
              "requires": [],
              "provenance": "Test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(badKitDir, "defs.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18 },
              { "type": "track", "id": "hp", "name": "HP", "max": "0", "from_levels": true },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "item", "id": "ration", "name": "Ration", "kind": "consumable", "cost": 1, "currency": "gp", "weight": 1 },
              { "type": "item", "id": "elixir", "name": "Elixir", "kind": "consumable", "level": 1, "cost": 1, "currency": "gp", "weight": 1 },
              { "type": "item", "id": "arrows", "name": "Arrows", "kind": "ammo", "stackable": true, "max_stack": 10, "cost": 1, "currency": "gp", "weight": 0.1 },
              { "type": "class", "id": "scout", "name": "Scout", "levels": [{ "xp": 0, "hp": "10" }] },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "method": "array",
                "attributes": ["str"],
                "array": [10],
                "starting_kits": [
                  {
                    "class": "scout",
                    "pack": [
                      { "item": "ration", "level": 3 },
                      { "item": "elixir", "state": { "typo_key": 1 } },
                      { "item": "arrows", "count": 12 }
                    ]
                  }
                ]
              }
            ]
            """);
        ModuleSet badSet = ModuleLoader.Load(badKitDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.JsonPath == "$[7].starting_kits[0].pack[0].level");
        Assert.Contains(badSet.Diagnostics, d => d.JsonPath == "$[7].starting_kits[0].pack[1].state.typo_key");
        Assert.Contains(badSet.Diagnostics, d => d.JsonPath == "$[7].starting_kits[0].pack[2].count" && d.Message.Contains("max_stack", StringComparison.Ordinal));
    }
}
