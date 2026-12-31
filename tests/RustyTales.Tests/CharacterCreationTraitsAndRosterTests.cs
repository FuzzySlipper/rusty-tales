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
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

public sealed class CharacterCreationTraitsAndRosterTests
{
    private static readonly byte[] OneByOneRgbaPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private static (string RulesDir, string ArtDir, string CampDir) WriteW7LikeRosterFixture(TempModules scratch)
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
              { "type": "item", "id": "satchel", "name": "Field Satchel", "kind": "misc", "cost": 10, "currency": "gp", "weight": 1, "container": { "spaces": 4 } }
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
              "scripts": { "files": ["scripts/roster.ts"], "state": {} }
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
                "type": "character",
                "id": "starter",
                "name": "Starter",
                "race": "cc-rules:northfolk",
                "traits": { "gender": "female" },
                "vitals": { "tracks": { "hp": { "current": 28, "max": 28 } } },
                "stats": { "str": 10, "pie": 10, "int": 10 },
                "progression": {
                  "levels": [ { "class": "cc-rules:fighter", "gain": 28 } ],
                  "experience": 0
                },
                "belongings": { "balances": { "gp": 40 } }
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
        File.WriteAllText(Path.Combine(campDir, "scripts", "roster.ts"), """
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
                    return { error: `Unexpected ruleset '${q.ruleset}'; expected 'cc-rules'.` };
                }
                if (q.format === "legacy-bad-flag") {
                    return {
                        character: {
                            format: 1,
                            name: "BadFlag",
                            race: "cc-rules:northfolk",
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
                    };
                }
                if (q.format === "legacy-wrapped-flag" || q.format === "legacy-wrapped-bad-flag") {
                    return {
                        character: {
                            format: 1,
                            name: q.format === "legacy-wrapped-flag" ? "WrappedOk" : "WrappedBad",
                            race: "cc-rules:northfolk",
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
                    };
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

                return {
                    character: {
                        format: 1,
                        name,
                        race: "cc-rules:northfolk",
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
                };
            });

            command("roster-create", (words) => {
                const name = words[1] ?? "Recruit";
                const isActive = words[2] === "active";
                op({
                    op: "create_character",
                    name,
                    race: "cc-rules:northfolk",
                    class: "cc-rules:fighter",
                    attributes: { str: 12, pie: 10, int: 10 },
                    traits: { gender: "male" },
                    join_party: isActive,
                    wait_in_roster: !isActive,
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
                    op: "create_character",
                    name: words[1] ?? "Extra",
                    race: "cc-rules:northfolk",
                    class: "cc-rules:fighter",
                    attributes: { str: 10, pie: 10, int: 10 },
                    traits: { gender: "male" },
                    join_party: true,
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

    private static string IdOf(CampaignRunner runner, string name) => runner.State.Party.Concat(runner.State.Roster).Single(character => character.Name == name).Id;

    [Fact]
    public void SixteenSlotRoster_AddDeleteInspectRenameActivateSix_PersistsAcrossRestartAndSave()
    {
        using TempModules scratch = new();
        (_, _, string campDir) = WriteW7LikeRosterFixture(scratch);
        string storeDir = Path.Combine(scratch.Root, "roster-store");

        // 1. Pre-game CLI roster (FileStateStore): make + add 16 characters, activate 6, enforce 16-slot & 6-active caps, rename, inspect, delete, reload!
        for (int i = 1; i <= 16; i++)
        {
            string heroFile = Path.Combine(scratch.Root, $"hero{i}.json");
            using (StringWriter swMake = new())
            {
                Assert.True(TalesCli.Run([
                    "character", "make",
                    "--module", campDir, "--modules", scratch.Root,
                    "--name", $"Hero{i}",
                    "--race", "northfolk",
                    "--class", "fighter",
                    "--trait", "gender=male",
                    "--out", heroFile,
                ], swMake, scratch.Root, TalesDomains.Default) == TalesCli.Ok, swMake.ToString());
            }

            using StringWriter sw = new();
            List<string> cmd =
            [
                "character", "roster", "add", heroFile,
                "--module", campDir, "--modules", scratch.Root,
                "--store", storeDir,
                "--json",
            ];
            if (i <= 6)
            {
                cmd.Add("--active");
            }

            Assert.True(TalesCli.Run(cmd, sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        // 17th character refused (16/16 full):
        string hero17File = Path.Combine(scratch.Root, "hero17.json");
        using (StringWriter swMake17 = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run([
                "character", "make", "--module", campDir, "--modules", scratch.Root,
                "--name", "Hero17", "--race", "northfolk", "--class", "fighter", "--trait", "gender=male", "--out", hero17File,
            ], swMake17, scratch.Root, TalesDomains.Default));
        }

        using (StringWriter sw17 = new())
        {
            int code17 = TalesCli.Run([
                "character", "roster", "add", hero17File, "--module", campDir, "--modules", scratch.Root,
                "--store", storeDir, "--json",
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

        // 2. In-campaign create_character + manage_roster + roster_members() + set_character_trait + party.min/max bounds + SaveFile round-trip:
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

        // Campaign party.max (6) cannot be exceeded!
        runner.Execute("roster-create-overcap Extra4", DeterministicRandom.Shared);
        runner.Execute("roster-create-overcap Extra5", DeterministicRandom.Shared);
        runner.Execute("roster-create-overcap Extra6", DeterministicRandom.Shared);
        Assert.Equal(6, state.Party.Count);
        List<PlayFact> refuse7th = runner.Execute("roster-create-overcap Extra7", DeterministicRandom.Shared);
        Assert.Contains(refuse7th.OfType<ScriptRefusedFact>(), r => r.Reason.Contains("at most 6", StringComparison.Ordinal));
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
        (_, _, string campDir) = WriteW7LikeRosterFixture(scratch);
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
        (_, _, string campDir) = WriteW7LikeRosterFixture(scratch);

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
    public void RosterStartup_PreservesPackItemChargesAndNestedContainerContents()
    {
        // R12007-14: Starting a campaign from a persisted same-ruleset roster preserves non-default item copy
        // charges/state and nested container contents in both equipment and pack.
        using TempModules scratch = new();
        (_, _, string campDir) = WriteW7LikeRosterFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;

        List<ModuleDiagnostic> probs = [];
        Character hero = CharacterMaker.Build(
            rules,
            Character.StampsOf(set),
            new CharacterBuildSpec("Keeper", Race: "northfolk", Classes: ["fighter"], Traits: new Dictionary<string, string> { ["gender"] = "male" }),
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
}
