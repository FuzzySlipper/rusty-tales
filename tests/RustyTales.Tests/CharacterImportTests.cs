using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Best-effort ruleset-bound character import, campaign level policies,
/// persistent Game character stable, and <c>tales character import</c>.
/// </summary>
public sealed class CharacterImportTests
{
    [Fact]
    public void ImportReconcilesLevelPolicyMissingItemsTweakedRulesAndArtSwapWithLog()
    {
        using TempModules scratch = new();
        // Campaign A: classic + custom quest item + test-art.
        string campaignA = scratch.Module("campaign-a", "campaign",
            requires: $"{TempModules.Require("classic", "^0.1.0")}, {TempModules.Require("test-art", "^0.1.0")}",
            directory: "campaign-a");
        scratch.Write("campaign-a/campaign.json", """
            {
              "type": "campaign", "id": "a", "name": "Campaign A",
              "start": { "area": "hall", "entry": "door" },
              "party": { "min": 1, "max": 4 }
            }
            """);
        scratch.Write("campaign-a/areas/hall.json", """
            { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "door": { "at": [0, 0], "facing": "east" } } }
            """);
        scratch.Write("campaign-a/items/relic.json", """
            { "type": "item", "id": "crypt_relic", "name": "Crypt Relic", "kind": "gear", "cost": 0, "currency": "classic:gold", "weight": 1 }
            """);

        // Campaign B: same baseline ruleset (classic), no crypt_relic, patches fighter equipment rule to disallow longsword, and allows higher-level import up to level 2.
        string campaignB = scratch.Module("campaign-b", "campaign",
            requires: $"{TempModules.Require("classic", "^0.1.0")}, {TempModules.Require("test-art", "^0.1.0")}",
            directory: "campaign-b");
        scratch.Write("campaign-b/campaign.json", """
            {
              "type": "campaign", "id": "b", "name": "Campaign B",
              "start": { "area": "hall", "entry": "door" },
              "party": { "min": 1, "max": 4 },
              "import": { "allow_higher_level": true, "max_level": 2 }
            }
            """);
        scratch.Write("campaign-b/areas/hall.json", """
            { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "door": { "at": [0, 0], "facing": "east" } } }
            """);
        scratch.Write("campaign-b/patches/no_sword.json", """
            {
              "type": "patch", "id": "no_long_sword",
              "target_type": "class", "target": "classic:fighter",
              "set": { "equipment": "item.id != 'long_sword'" }
            }
            """);

        // Campaign C: same baseline ruleset, default import policy (forces Level 1).
        string campaignC = scratch.Module("campaign-c", "campaign",
            requires: $"{TempModules.Require("classic", "^0.1.0")}, {TempModules.Require("test-art", "^0.1.0")}",
            directory: "campaign-c");
        scratch.Write("campaign-c/campaign.json", """
            {
              "type": "campaign", "id": "c", "name": "Campaign C",
              "start": { "area": "hall", "entry": "door" },
              "party": { "min": 1, "max": 4 }
            }
            """);
        scratch.Write("campaign-c/areas/hall.json", """
            { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "door": { "at": [0, 0], "facing": "east" } } }
            """);

        List<string> searchDirs = [.. Rules.TestSearchPaths, scratch.Root];
        ModuleSet setA = ModuleLoader.Load(campaignA, searchDirs);
        ModuleSet setB = ModuleLoader.Load(campaignB, searchDirs);
        ModuleSet setC = ModuleLoader.Load(campaignC, searchDirs);
        Assert.True(setA.IsValid && setB.IsValid && setC.IsValid);

        // Create a level-3 fighter in Campaign A with both a shared item, a campaign-specific relic, and a tweaked-disallowed longsword.
        string charFile = Path.Combine(scratch.Root, "veteran.json");
        (int newCode, string newOut) = CampaignTests.Run(scratch,
            "character", "make",
            "--module", campaignA,
            "--modules", Path.Combine(Rules.RepositoryRoot, "modules"), "--modules", Rules.FixturesRoot,
            "--modules", scratch.Root,
            "--name", "Valen",
            "--race", "human",
            "--class", "fighter",
            "--attributes", "str=16,dex=12,con=14,int=10,wis=10,cha=10",
            "--equipment", "long_sword,dagger,campaign-a:crypt_relic",
            "--portrait", "test-art:fighter_portrait",
            "--seed", "2",
            "--out", charFile);
        Assert.True(newCode == 0, newOut);

        (int lvlCode, string lvlOut) = CampaignTests.Run(scratch,
            "character", "level", charFile,
            "--module", campaignA,
            "--modules", Path.Combine(Rules.RepositoryRoot, "modules"), "--modules", Rules.FixturesRoot,
            "--modules", scratch.Root,
            "--xp", "5000",
            "--trained",
            "--seed", "42");
        Assert.True(lvlCode == 0, lvlOut);

        // 1. Import into Campaign B (allow_higher_level: true, max_level: 2, longsword disallowed by patch, crypt_relic missing).
        Definition defB = setB.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CharacterImportResult resultB = CharacterImport.ImportFile(charFile, setB, defB);
        Assert.True(resultB.Succeeded, string.Join("; ", resultB.Problems.Select(p => p.Message)));
        Character inB = resultB.Character!;
        Assert.Equal(2, inB.Level);
        Assert.Contains(inB.Equipment, item => item.Id == "dagger");
        Assert.DoesNotContain(inB.Equipment, item => item.Id == "long_sword");
        Assert.DoesNotContain(inB.Equipment, item => item.Id == "crypt_relic");
        Assert.Contains(resultB.Log, line => line.Contains("level 2", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(resultB.Log, line => line.Contains("crypt_relic", StringComparison.Ordinal));
        Assert.Contains(resultB.Log, line => line.Contains("Long sword", StringComparison.OrdinalIgnoreCase));

        // Verify the imported character round-trips strictly through CharacterFile.Read under Campaign B!
        string importedBPath = Path.Combine(scratch.Root, "imported-b.json");
        File.WriteAllText(importedBPath, CharacterFile.ToJson(inB));
        List<ModuleDiagnostic> readProblems = [];
        Character? strictRead = CharacterFile.Read(importedBPath, setB, readProblems);
        Assert.NotNull(strictRead);
        Assert.Empty(readProblems);

        // 2. Import into Campaign C (default policy forces level 1).
        Definition defC = setC.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CharacterImportResult resultC = CharacterImport.ImportFile(charFile, setC, defC);
        Assert.True(resultC.Succeeded);
        Assert.Equal(1, resultC.Character!.Level);
        Assert.Equal(0, resultC.Character.Experience);
        Assert.Contains(resultC.Log, line => line.Contains("level 1", StringComparison.OrdinalIgnoreCase));

        // 3. CLI `tales character import` works with --json and writes a valid output character.
        string cliOutPath = Path.Combine(scratch.Root, "cli-imported.json");
        (int importCode, string importOut) = CampaignTests.Run(scratch,
            "character", "import", charFile,
            "--module", campaignB,
            "--modules", Path.Combine(Rules.RepositoryRoot, "modules"), "--modules", Rules.FixturesRoot,
            "--modules", scratch.Root,
            "--out", cliOutPath,
            "--json");
        Assert.True(importCode == 0, importOut);
        using JsonDocument cliJson = JsonDocument.Parse(importOut);
        Assert.True(cliJson.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(2, cliJson.RootElement.GetProperty("level").GetInt32());
        Assert.True(cliJson.RootElement.GetProperty("import_log").GetArrayLength() >= 2);
        Assert.True(File.Exists(cliOutPath));
    }

    [Fact]
    public void ImportRefusesCharacterFromDifferentBaselineRuleset()
    {
        using TempModules scratch = new();
        string classicChar = Path.Combine(scratch.Root, "classic.json");
        (int code, string output) = CampaignTests.Run(scratch,
            "character", "make",
            "--module", Path.Combine(Rules.FixturesRoot, "test-crypt"),
            "--modules", Path.Combine(Rules.RepositoryRoot, "modules"), "--modules", Rules.FixturesRoot,
            "--name", "Roland",
            "--race", "human",
            "--class", "fighter",
            "--attributes", "str=15,dex=12,con=14,int=10,wis=10,cha=10",
            "--seed", "2",
            "--out", classicChar);
        Assert.True(code == 0, output);

        ModuleSet jrpgSet = ModuleLoader.Load(
            Path.Combine(Rules.FixturesRoot, "test-keep"),
            Rules.TestSearchPaths);
        Assert.True(jrpgSet.IsValid);

        CharacterImportResult result = CharacterImport.ImportFile(classicChar, jrpgSet);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Problems, problem => problem.Rule == "character.import.ruleset");
    }

    [Fact]
    public void GameStableSharesScriptExportedCharactersAcrossCampaignsOfSameRuleset()
    {
        using TempModules scratch = new();
        string persistence = Path.Combine(scratch.Root, "persist");
        Directory.CreateDirectory(persistence);
        string rules = EngineContentTests.Pack(Path.Combine(Rules.RepositoryRoot, "modules", "classic"), scratch);
        string art = EngineContentTests.Pack(Path.Combine(Rules.FixturesRoot, "test-art"), scratch);

        string originDir = scratch.Manifest("stable-origin", """
            {
              "format": 1,
              "id": "stable-origin",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Origin Camp",
              "provenance": "Test fixture.",
              "requires": [
                { "id": "classic", "version": "^0.1.0" },
                { "id": "test-art", "version": "^0.1.0" }
              ],
              "scripts": { "files": ["scripts/stable.ts"] }
            }
            """);
        scratch.Write("stable-origin/areas/hall.json", """{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "gate": { "at": [0, 0], "facing": "north" } } }""");
        scratch.Write("stable-origin/campaign.json", """{ "type": "campaign", "id": "origin", "name": "Origin Camp", "start": { "area": "hall", "entry": "gate" }, "party": { "min": 0, "max": 6 } }""");
        scratch.Write("stable-origin/scripts/stable.ts", """
            command("forge-dara", () => {
                op({
                    op: "create_character",
                    name: "Dara",
                    race: "classic:human",
                    class: "classic:fighter",
                    attributes: { str: 16, dex: 12, con: 14, int: 10, wis: 10, cha: 10 },
                    portrait: "test-art:fighter_portrait",
                    join_party: true
                });
                op({ op: "apply", do: { op: "give_item", item: "classic:long_sword", count: "1" } });
            });
            command("equip-and-export-dara", () => {
                const members = party().members;
                const dara = members[members.length - 1]!;
                op({ op: "equip_item", member: dara.id, place: slice("pack").items[0]!.place });
                op({ op: "export_to_stable", character: dara.id });
            });
            """);

        string vaultDir = scratch.Manifest("veteran-vault", """
            {
              "format": 1,
              "id": "veteran-vault",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "The Veteran Vault",
              "provenance": "Test fixture.",
              "requires": [
                { "id": "classic", "version": "^0.1.0" },
                { "id": "test-art", "version": "^0.1.0" }
              ],
              "scripts": { "files": ["scripts/vault.ts"] }
            }
            """);
        scratch.Write("veteran-vault/areas/hall.json", """{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "gate": { "at": [0, 0], "facing": "north" } } }""");
        scratch.Write("veteran-vault/campaign.json", """{ "type": "campaign", "id": "veteran_vault", "name": "The Veteran Vault", "start": { "area": "hall", "entry": "gate" }, "party": { "min": 0, "max": 6 }, "import": { "allow_higher_level": true } }""");
        scratch.Write("veteran-vault/scripts/vault.ts", """
            command("recruit-stable", () => {
                const entries = stable_characters();
                if (entries.length === 0) {
                    say("No stable entries.");
                    return;
                }
                op({ op: "import_from_stable", stable_id: entries[0]!.id, join_party: true });
            });
            command("export-all", () => {
                for (const m of party().members) {
                    op({ op: "export_to_stable", character: m.id });
                }
            });
            """);

        Assert.Equal(0, CampaignTests.Run(scratch, "module", "validate", originDir, "--modules", Path.Combine(Rules.RepositoryRoot, "modules"), "--modules", Rules.FixturesRoot).Code);
        Assert.Equal(0, CampaignTests.Run(scratch, "module", "validate", vaultDir, "--modules", Path.Combine(Rules.RepositoryRoot, "modules"), "--modules", Rules.FixturesRoot).Code);

        string originPack = Path.Combine(scratch.Root, "stable-origin.rpak");
        string vaultPack = Path.Combine(scratch.Root, "veteran-vault.rpak");
        Assert.Equal(0, CampaignTests.Run(scratch, "module", "pack", originDir, "--modules", Path.Combine(Rules.RepositoryRoot, "modules"), "--modules", Rules.FixturesRoot, "--output", originPack).Code);
        Assert.Equal(0, CampaignTests.Run(scratch, "module", "pack", vaultDir, "--modules", Path.Combine(Rules.RepositoryRoot, "modules"), "--modules", Rules.FixturesRoot, "--output", vaultPack).Code);

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = persistence });
        host.Call(engine =>
        {
            string[] bundles = [rules, art, originPack, vaultPack];
            ModuleLibrary Library() => new(_ => bundles.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());

            // Session 1: open Origin Camp (enters Play directly with empty party), run script to forge & export Dara.
            GameSession session1 = new(Library());
            session1.Refresh();
            CharacterStable.Load(engine, session1);
            string originBundle = session1.Campaigns.Single(c => c.Id == "stable-origin").Bundle;
            Run(session1, engine, JsonSerializer.Serialize(new { action = "open", campaign = originBundle, seed = "7" }));
            Assert.Equal(Screen.Play, session1.Screen);
            Assert.Empty(session1.Runner!.State.Party);

            Run(session1, engine, """{ "action": "play", "command": "forge-dara" }""");
            Run(session1, engine, """{ "action": "play", "command": "equip-and-export-dara" }""");
            Assert.Single(session1.Runner.State.Party);
            Assert.Single(session1.Stable);

            // Session 2 (fresh restart loading from Engine persistence!): open Veteran Vault and import Dara via TS!
            GameSession session2 = new(Library());
            session2.Refresh();
            CharacterStable.Load(engine, session2);
            StableEntry persisted = Assert.Single(session2.Stable);
            Assert.Equal("Dara", persisted.Name);
            Assert.Equal("classic", persisted.RulesetId);

            string vaultBundle = session2.Campaigns.Single(c => c.Id == "veteran-vault").Bundle;
            Run(session2, engine, JsonSerializer.Serialize(new { action = "open", campaign = vaultBundle, seed = "11" }));
            Assert.Equal(Screen.Play, session2.Screen);

            Run(session2, engine, """{ "action": "play", "command": "recruit-stable" }""");
            Character imported = Assert.Single(session2.Runner!.State.Party);
            Assert.Equal("Dara", imported.Name);
            Assert.Equal(persisted.Id, imported.StableId);
            Assert.Contains(imported.Equipment, item => item.Id == "long_sword");
            Assert.Equal("test-art:fighter_portrait", imported.Portrait?.QualifiedId);

            // Re-export back to stable in place (updates OriginCampaign without duplicating).
            Run(session2, engine, """{ "action": "play", "command": "export-all" }""");
            Assert.Single(session2.Stable);
            Assert.Equal("The Veteran Vault", session2.Stable[0].OriginCampaign);
        });
    }

    [Fact]
    public void LegacyCharacterImport_TwoPhaseHookWithRoll_SucceedsAcrossCliRosterAndCampaignPaths()
    {
        using TempModules scratch = new();
        string rulesDir = scratch.Module("imp-rules", "ruleset");
        scratch.Write("imp-rules/rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 25, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "10" }] },
              { "type": "race", "id": "human", "name": "Human" }
            ]
            """);

        string artDir = scratch.Module("imp-art", "assets");
        string campDir = scratch.Manifest("imp-camp", """
            {
              "format": 1,
              "id": "imp-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Import Dice Camp",
              "provenance": "Test fixture.",
              "requires": [
                { "id": "imp-rules", "version": ">=0.1.0" },
                { "id": "imp-art", "version": ">=0.1.0" }
              ],
              "scripts": { "files": ["scripts/import.ts"] }
            }
            """);
        scratch.Write("imp-camp/campaign.json", """
            [
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              { "type": "character", "id": "lead", "name": "Lead", "race": "imp-rules:human", "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } }, "stats": { "str": 10 }, "progression": { "levels": [{ "class": "imp-rules:fighter", "gain": 10 }] } },
              { "type": "campaign", "id": "main", "name": "Import Camp", "start": { "area": "hall", "entry": "start" }, "party": { "min": 1, "max": 6 }, "starting_party": ["lead"] }
            ]
            """);
        scratch.Write("imp-camp/scripts/import.ts", """
            hook("character.import", {
                when: (q) => q.format === "bane-test",
                run: (q) => {
                    const r1 = roll(6);
                    const r2 = roll(6);
                    const r3 = roll(6);
                    return {
                        character: {
                            format: 1,
                            ruleset: { id: q.ruleset, version: "0.1.0" },
                            name: "BaneHero",
                            race: "imp-rules:human",
                            levels: [{ class: "imp-rules:fighter", gain: 10 }],
                            attributes: { str: 6 + r1 + r2 + r3 },
                            tracks: { hp: { current: 10, max: 10 } },
                            maps: { bane_rolls: { r1: r1, r2: r2, r3: r3 } }
                        },
                        log: [`rolled=${r1},${r2},${r3}`]
                    };
                }
            });
            command("imp-campaign", () => {
                op({ op: "manage_roster", action: "import_legacy", format: "bane-test", data_base64: "QkFORQ==", source: "bane.bin" });
            });
            command("imp-seeded", () => {
                op({ op: "manage_roster", action: "import_legacy", format: "bane-test", data_base64: "QkFORQ==", source: "bane.bin", seed: "639334378341234567" });
            });
            command("imp-bad-seed", () => {
                op({ op: "manage_roster", action: "import_legacy", format: "bane-test", data_base64: "QkFORQ==", source: "bane.bin", seed: "not-a-seed" });
            });
            """);

        (int valCode, string valOut) = CampaignTests.Run(scratch, "module", "validate", campDir, "--modules", scratch.Root, "--json");
        Assert.True(valCode == 0, valOut);

        string legacyBin = Path.Combine(scratch.Root, "bane.bin");
        File.WriteAllBytes(legacyBin, "BANE"u8.ToArray());

        // Compute expected roll sequence for a full 64-bit tick-sized seed (exceeding JS IEEE-754 safe integer precision):
        const ulong tickSeed = 639334378341234567UL;
        const string tickSeedText = "639334378341234567";
        long[] expectedTick;
        using (ITalesRandomStream expectedStream = DeterministicRandom.Shared.CreateScoped(tickSeed, CharacterImport.DefaultRandomScope))
        {
            DiceRoller expectedDice = new(DeterministicRandom.Shared, expectedStream);
            expectedTick = [expectedDice.Roll(1, 6), expectedDice.Roll(1, 6), expectedDice.Roll(1, 6)];
        }

        string expectedLogTick = $"rolled={expectedTick[0]},{expectedTick[1]},{expectedTick[2]}";

        // 1. `tales character import --seed 639334378341234567` succeeds and produces exact seeded roll sequence:
        string cliOutPath = Path.Combine(scratch.Root, "imported-tick.json");
        (int cliCode, string cliOut) = CampaignTests.Run(
            scratch,
            "character", "import", legacyBin,
            "--format", "bane-test",
            "--module", campDir,
            "--modules", scratch.Root,
            "--seed", tickSeedText,
            "--out", cliOutPath,
            "--json");
        Assert.True(cliCode == 0, cliOut);
        Assert.Contains(expectedLogTick, cliOut, StringComparison.Ordinal);

        // 2. `tales character roster import --seed 639334378341234567` produces the EXACT same roll sequence:
        string storeDir = Path.Combine(scratch.Root, "roster-store");
        (int rosterCode, string rosterOut) = CampaignTests.Run(
            scratch,
            "character", "roster", "import", legacyBin,
            "--format", "bane-test",
            "--module", campDir,
            "--modules", scratch.Root,
            "--store", storeDir,
            "--seed", tickSeedText,
            "--json");
        Assert.True(rosterCode == 0, rosterOut);
        Assert.Contains(expectedLogTick, rosterOut, StringComparison.Ordinal);

        // 3. Without `--seed`, both CLI import commands succeed deterministically with default seed 1:
        (int defCliCode, string defCliOut) = CampaignTests.Run(
            scratch,
            "character", "import", legacyBin,
            "--format", "bane-test",
            "--module", campDir,
            "--modules", scratch.Root,
            "--json");
        Assert.True(defCliCode == 0, defCliOut);
        (int seed1CliCode, string seed1CliOut) = CampaignTests.Run(
            scratch,
            "character", "import", legacyBin,
            "--format", "bane-test",
            "--module", campDir,
            "--modules", scratch.Root,
            "--seed", "1",
            "--json");
        Assert.True(seed1CliCode == 0, seed1CliOut);
        Assert.Equal(seed1CliOut, defCliOut);

        (int defRosterCode, string defRosterOut) = CampaignTests.Run(
            scratch,
            "character", "roster", "import", legacyBin,
            "--format", "bane-test",
            "--module", campDir,
            "--modules", scratch.Root,
            "--store", storeDir,
            "--json");
        Assert.True(defRosterCode == 0, defRosterOut);

        // 4. Invalid `--seed` returns clean usage error:
        (int badSeedCode, string badSeedOut) = CampaignTests.Run(
            scratch,
            "character", "import", legacyBin,
            "--format", "bane-test",
            "--module", campDir,
            "--modules", scratch.Root,
            "--seed", "nope");
        Assert.NotEqual(0, badSeedCode);
        Assert.Contains("--seed", badSeedOut, StringComparison.Ordinal);

        // 5. Direct C# ImportLegacyFile with null dice returns clear diagnostic mentioning missing DiceRoller:
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        LegacyCharacterImportResult noDiceResult = CharacterImport.ImportLegacyFile(legacyBin, "bane-test", set, dice: null);
        Assert.False(noDiceResult.Succeeded);
        Assert.Contains(noDiceResult.Problems, p => p.Message.Contains("No DiceRoller was supplied", StringComparison.Ordinal));

        // 6. Live campaign `manage_roster import_legacy` rolls from campaign dice AND matches CLI tick-sized 64-bit seed when seed decimal text is passed:
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 99));
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("imp-campaign", DeterministicRandom.Shared);
        Assert.Single(runner.State.Roster);
        Assert.Equal("BaneHero", runner.State.Roster[0].Name);
        Assert.True(runner.State.Roster[0].Maps.ContainsKey("bane_rolls"));

        runner.Execute("imp-seeded", DeterministicRandom.Shared);
        Assert.Equal(2, runner.State.Roster.Count);
        Character seededHero = runner.State.Roster[1];
        Assert.Equal(6 + expectedTick[0] + expectedTick[1] + expectedTick[2], seededHero.Attributes["str"]);
        Assert.Equal((decimal)expectedTick[0], seededHero.Maps["bane_rolls"]["r1"]);
        Assert.Equal((decimal)expectedTick[1], seededHero.Maps["bane_rolls"]["r2"]);
        Assert.Equal((decimal)expectedTick[2], seededHero.Maps["bane_rolls"]["r3"]);

        // 7. Malformed decimal seed text in campaign op is cleanly refused:
        IReadOnlyList<Kernel.Facts.PlayFact> badFacts = runner.Execute("imp-bad-seed", DeterministicRandom.Shared);
        Assert.Contains(badFacts, f => f is Kernel.Facts.RefusedFact r && r.Reason.Contains("unsigned 64-bit", StringComparison.Ordinal));
        Assert.Equal(2, runner.State.Roster.Count);
    }

    private static void Run(GameSession session, IEngineContext engine, string payload)
    {
        using JsonDocument document = JsonDocument.Parse(payload);
        GameCommands.Run(session, engine, document.RootElement);
    }
}
