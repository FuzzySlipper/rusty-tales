using System.Text;
using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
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
                "ability_limits": { "str": [6, 19] }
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
              { "type": "item", "id": "ration", "name": "Travel Ration", "kind": "consumable", "cost": 5, "currency": "gp", "weight": 0.5 },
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
            // Creation lifecycle hooks: enforce female-only Valkyrie + finalize karma/affinity/bitsets!
            hook("creation.step", (q) => {
                const draft = JSON.parse(q.draft_json) as { traits: Record<string, string> };
                if (q.stage === "class" && q.class_id === "cc-rules:valkyrie" && draft.traits["gender"] !== "female") {
                    return JSON.stringify({ error: "Valkyrie requires gender=female." });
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

            command("set-gender", (words) => {
                op({ op: "set_character_trait", member: words[1] ?? "1", trait: "gender", value: words[2] ?? "male" });
            });

            project("roster_diag", () => {
                const members = roster_members();
                const active = members.filter(m => m.active).length;
                return `total=${members.length}|active=${active}|names=${members.map(m => m.name).join(",")}`;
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
    }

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

        // 2. In-campaign manage_roster + roster_members() + set_character_trait + SaveFile round-trip:
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 5);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        runner.Execute("roster-create Astrid active", DeterministicRandom.Shared);
        runner.Execute("roster-create Leif reserve", DeterministicRandom.Shared);
        runner.Execute("roster-rename Leif Leifson", DeterministicRandom.Shared);
        runner.Execute("roster-activate Leifson", DeterministicRandom.Shared);
        runner.Execute("set-gender Astrid female", DeterministicRandom.Shared);

        string diag = string.Join(" ", runner.Execute("view cc-camp:roster_diag", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("total=3|active=3|names=Starter,Astrid,Leifson", diag, StringComparison.Ordinal);
        Assert.Equal("female", state.Party.Single(p => p.Name == "Astrid").Traits["gender"]);

        string saved = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "roster_save.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        Assert.Equal(3, reloadedState.Party.Count);
        Assert.Equal("female", reloadedState.Party.Single(p => p.Name == "Astrid").Traits["gender"]);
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
    }
}
