using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Authoring.Uaf;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using Xunit;

namespace RustyTales.Tests;

public sealed class UafImporterTests
{
    private static string FindRepoModulesDir()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "modules");
            if (Directory.Exists(Path.Combine(candidate, "classic")))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository modules/ directory containing classic.");
    }

    [Fact]
    public void ParsesRealDungeonCraftFlatTextSyntax()
    {
        const string sample = """
            // Dungeon Craft database fixture
            \(BEGIN)
            name = template
            cost = 0
            \(END)

            \(BEGIN)
            name = Hand Axe|Sharp
            id name = Strange Axe
            cost = 15
            Special Ability = item_WeaponType,slashing
            Special Ability = bonus_note,a \= b
            [OnStrike] = $VAR x;
            -x = $GET_CHAR_NAME();
            -$RETURN x;
            \(END)
            """;

        List<UafRecord> records = UafTextParser.Parse(sample, "items.txt");
        Assert.Single(records);

        UafRecord rec = records[0];
        Assert.Equal("Hand Axe|Sharp", rec.First("name"));
        Assert.Equal("Hand Axe", UafTextParser.DisplayName(rec.First("name")!));
        Assert.Equal("hand_axe_sharp", UafTextParser.ToDefinitionId(rec.First("name")!));
        Assert.Equal(15, rec.Int("cost"));

        IReadOnlyList<string> sas = rec.All("Special Ability");
        Assert.Equal(2, sas.Count);
        Assert.Equal("bonus_note,a = b", sas[1]);

        string? script = rec.First("[OnStrike]");
        Assert.NotNull(script);
        Assert.Contains("$VAR x;", script);
        Assert.Contains("x = $GET_CHAR_NAME();", script);
        Assert.Contains("$RETURN x;", script);

        Assert.Equal("1d6 + 2", UafTextParser.NormalizeDice("1D6 + 2"));
        Assert.Equal("1d8", UafTextParser.NormalizeDice("1D8 + 0"));
        Assert.Equal("iron-keep-v2", UafTextParser.ToModuleId("Iron Keep (v2)"));
    }

    [Fact]
    public void ConvertsPngBmpAndPcxTo8BitRgbaPng()
    {
        using TempDirectory temp = new();

        string bmp24Path = Path.Combine(temp.Root, "tile24.bmp");
        File.WriteAllBytes(bmp24Path, BuildUncompressedBmp24(4, 3));

        string bmp8Path = Path.Combine(temp.Root, "icon8.bmp");
        File.WriteAllBytes(bmp8Path, BuildUncompressedBmp8(4, 4));

        string pcxPath = Path.Combine(temp.Root, "sprite.pcx");
        File.WriteAllBytes(pcxPath, BuildRlePcx8(6, 5));

        string pngRgbPath = Path.Combine(temp.Root, "portrait_rgb.png");
        File.WriteAllBytes(pngRgbPath, BuildRgb24Png(5, 4));

        foreach ((string path, int expectedW, int expectedH) in new[]
        {
            (bmp24Path, 4, 3),
            (bmp8Path, 4, 4),
            (pcxPath, 6, 5),
            (pngRgbPath, 5, 4),
        })
        {
            bool ok = UafImageConverter.TryConvertToRgbaPng(path, out byte[] png, out int width, out int height, out string? error);
            Assert.True(ok, $"{Path.GetFileName(path)} failed: {error}");
            Assert.Equal(expectedW, width);
            Assert.Equal(expectedH, height);

            string? checkError = PngImage.Read(png, out int readW, out int readH);
            Assert.Null(checkError);
            Assert.Equal(expectedW, readW);
            Assert.Equal(expectedH, readH);
        }
    }

    [Fact]
    public void ImportsFullSyntheticUafDesignStandaloneAndPlaysThroughIt()
    {
        using TempDirectory temp = new();
        string srcDir = Path.Combine(temp.Root, "uaf-src");
        string outDir = Path.Combine(temp.Root, "uaf-out");
        WriteFullSyntheticUafDesign(srcDir);

        UafConversionReport report = UafImporter.Import(new UafImportOptions
        {
            SourceDirectory = srcDir,
            OutputDirectory = outDir,
            ModuleId = "cinder-vault",
            Title = "Cinder Vault",
        });

        Assert.True(report.Valid, string.Join("\n", report.ValidationDiagnostics.Select(d => $"{d.Rule} {d.File} {d.JsonPath}: {d.Message}")));
        Assert.Empty(report.ValidationDiagnostics);
        Assert.Equal("cinder-vault", report.CampaignModuleId);
        Assert.Equal("cinder-vault-rules", report.RulesetModuleId);
        Assert.Equal("cinder-vault-art", report.AssetsModuleId);
        Assert.False(report.UsesBaseRuleset);

        Assert.Equal(2, report.Counts.Races);
        Assert.Equal(2, report.Counts.Classes);
        Assert.Equal(4, report.Counts.Items);
        Assert.Equal(2, report.Counts.Monsters);
        Assert.Equal(2, report.Counts.Spells);
        Assert.Equal(2, report.Counts.Areas);
        Assert.True(report.Counts.Events >= 22);
        Assert.True(report.Counts.Encounters >= 2);
        Assert.Equal(1, report.Counts.LootTables);
        Assert.True(report.Counts.Variables >= 1);
        Assert.True(report.Counts.Figures >= 2);

        Assert.Equal(2, report.GraphAreas);
        Assert.True(report.GraphEvents >= 22);
        Assert.DoesNotContain(report.GraphDiagnostics, d => d.StartsWith("[error]", StringComparison.OrdinalIgnoreCase));

        // Structured TODOs recorded in conversion-report.json for GPDL scripts and unknown event kinds.
        Assert.Contains(report.Todos, t => t.Kind == "gpdl-special-ability");
        Assert.Contains(report.Todos, t => t.Kind == "gpdl-script");
        Assert.Contains(report.Todos, t => t.Kind == "gpdl-event-script");
        Assert.Contains(report.Todos, t => t.Kind == "unmapped-event-type");
        Assert.True(File.Exists(Path.Combine(outDir, "conversion-report.json")));

        // Verify monster icon converted from .bmp is wired into figures.json as an 8-bit RGBA PNG asset.
        string figuresJson = File.ReadAllText(Path.Combine(outDir, "modules", "cinder-vault", "figures.json"));
        Assert.Contains("cinder-vault-art:icon_cinder_hound", figuresJson);

        // Round-trip playtest: load the imported campaign and step through Who Pays, Vault, and Combat!
        string campaignDir = Path.Combine(outDir, "modules", "cinder-vault");
        string modulesRoot = Path.Combine(outDir, "modules");
        ModuleSet set = ModuleLoader.Load(campaignDir, [modulesRoot]);
        Assert.True(set.IsValid);

        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 7);
        CampaignRunner runner = new(set.Rules, state);

        // Walk east into cell (1,0): Who Pays (choose member 1 to pay 10 gp toll).
        runner.Execute("forward", DeterministicRandom.Shared);
        Assert.NotNull(state.PendingPay);
        IReadOnlyList<PlayFact> paidFacts = runner.Execute("choose 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(paidFacts, f => f is RefusedFact);
        Assert.Contains(paidFacts.OfType<TextFact>(), f => f.Text.Contains("iron portcullis", StringComparison.OrdinalIgnoreCase));

        // Walk east into cell (2,0): Vault -> deposit 5 gp, then leave.
        runner.Execute("forward", DeterministicRandom.Shared);
        Assert.NotNull(VaultDomain.StateOf(state.Domains).Open);
        IReadOnlyList<PlayFact> depFacts = runner.Execute("deposit-coin 5 gp", DeterministicRandom.Shared);
        Assert.DoesNotContain(depFacts, f => f is RefusedFact);
        Assert.Equal(5m, VaultDomain.StateOf(state.Domains).Balances["gp"]);
        IReadOnlyList<PlayFact> leaveFacts = runner.Execute("leave", DeterministicRandom.Shared);
        Assert.Null(VaultDomain.StateOf(state.Domains).Open);
        Assert.DoesNotContain(leaveFacts, f => f is RefusedFact);

        // Turn south and step into cell (2,1): Combat against Cinder Hound!
        Assert.DoesNotContain(runner.Execute("right", DeterministicRandom.Shared), f => f is RefusedFact);
        IReadOnlyList<PlayFact> fightFacts = runner.Execute("forward", DeterministicRandom.Shared);
        Assert.DoesNotContain(fightFacts, f => f is RefusedFact);
        Assert.Contains(fightFacts.OfType<FightFact>(), f => f.Members.Any(m => m.Name.Contains("Cinder Hound", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void ImportsUafDesignLayeredOntoClassicRuleset()
    {
        using TempDirectory temp = new();
        string srcDir = Path.Combine(temp.Root, "uaf-classic-src");
        string outDir = Path.Combine(temp.Root, "uaf-classic-out");
        WriteFullSyntheticUafDesign(srcDir);

        string repoModules = FindRepoModulesDir();

        UafConversionReport report = UafImporter.Import(new UafImportOptions
        {
            SourceDirectory = srcDir,
            OutputDirectory = outDir,
            ModuleId = "cinder-classic",
            Title = "Cinder Classic",
            BaseRuleset = "classic",
            SearchDirectories = [repoModules],
        });

        Assert.True(report.Valid, string.Join("\n", report.ValidationDiagnostics.Select(d => $"{d.Rule} {d.File} {d.JsonPath}: {d.Message}")));
        Assert.True(report.UsesBaseRuleset);
        Assert.Equal("classic", report.RulesetModuleId);

        // Extension manifest requires classic.
        string extManifest = File.ReadAllText(Path.Combine(outDir, "modules", "cinder-classic-ext", "module.json"));
        Assert.Contains("\"kind\": \"extension\"", extManifest);
        Assert.Contains("\"id\": \"classic\"", extManifest);

        // Playtest start under classic + extension!
        ModuleSet set = ModuleLoader.Load(
            Path.Combine(outDir, "modules", "cinder-classic"),
            [Path.Combine(outDir, "modules"), repoModules]);
        Assert.True(set.IsValid);
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 11);
        CampaignRunner runner = new(set.Rules, state);
        IReadOnlyList<PlayFact> look = runner.Execute("look", DeterministicRandom.Shared);
        Assert.DoesNotContain(look, f => f is RefusedFact);
    }

    [Fact]
    public void CliImportUafCommandWritesJsonReportAndExitsZero()
    {
        using TempDirectory temp = new();
        string srcDir = Path.Combine(temp.Root, "uaf-cli-src");
        string outDir = Path.Combine(temp.Root, "uaf-cli-out");
        WriteFullSyntheticUafDesign(srcDir);

        StringWriter sw = new();
        int exit = TalesCli.Run(["import", "uaf", srcDir, "--out", outDir, "--id", "cli-uaf", "--json"], sw, temp.Root);
        Assert.Equal(TalesCli.Ok, exit);

        using JsonDocument doc = JsonDocument.Parse(sw.ToString());
        Assert.True(doc.RootElement.GetProperty("valid").GetBoolean());
        Assert.Equal("cli-uaf", doc.RootElement.GetProperty("campaignModuleId").GetString());
        Assert.True(doc.RootElement.GetProperty("todos").GetArrayLength() >= 4);
    }

    [Fact]
    public void ImportsDatabaseOnlyUafFolderIntoValidStandaloneCampaign()
    {
        using TempDirectory temp = new();
        string srcDir = Path.Combine(temp.Root, "db-only-src");
        string outDir = Path.Combine(temp.Root, "db-only-out");
        Directory.CreateDirectory(srcDir);

        File.WriteAllText(Path.Combine(srcDir, "items.txt"), """
            \(BEGIN)
            name = Short Sword
            cost = 10
            encumbrance = 3
            readied location = WEAPON
            small/medium damage dice = 1D6
            \(END)
            """);

        File.WriteAllText(Path.Combine(srcDir, "monsters.txt"), """
            \(BEGIN)
            name = Cave Beetle
            armor class = 6
            THAC0 = 19
            hit dice = 1.0
            experience point value = 25
            attack = 4,1,0,mandibles,
            \(END)
            """);

        UafConversionReport report = UafImporter.Import(new UafImportOptions
        {
            SourceDirectory = srcDir,
            OutputDirectory = outDir,
            ModuleId = "beetle-db",
        });

        Assert.True(report.Valid, string.Join("\n", report.ValidationDiagnostics.Select(d => $"{d.Rule} {d.File} {d.JsonPath}: {d.Message}")));
        Assert.Equal(1, report.Counts.Items);
        Assert.Equal(1, report.Counts.Monsters);
        Assert.Equal(1, report.Counts.Areas); // fallback starting hall generated
        Assert.Equal(1, report.GraphAreas);
    }

    [Fact]
    public void CliSchemaImportListsBothUafAndFruaFormats()
    {
        StringWriter jsonOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "import", "--json"], jsonOut, FindRepoModulesDir()));
        using JsonDocument doc = JsonDocument.Parse(jsonOut.ToString());
        Assert.Equal("import", doc.RootElement.GetProperty("topic").GetString());
        Assert.Equal("docs/importing-frua-uaf.md", doc.RootElement.GetProperty("guide").GetString());
        Assert.Equal(2, doc.RootElement.GetProperty("formats").GetArrayLength());

        StringWriter textOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "import"], textOut, FindRepoModulesDir()));
        Assert.Contains("tales import uaf", textOut.ToString());
        Assert.Contains("tales import frua", textOut.ToString());
    }

    [Fact]
    public void DoesNotTurnNonHealingPotionsIntoHealingAndUsesSpellHealAmount()
    {
        using TempDirectory temp = new();
        string srcDir = Path.Combine(temp.Root, "potion-src");
        string outDir = Path.Combine(temp.Root, "potion-out");
        Directory.CreateDirectory(Path.Combine(srcDir, "Data"));

        File.WriteAllText(Path.Combine(srcDir, "Data", "spells.txt"), """
            \(BEGIN)
            name = Greater Mend
            school = Cleric
            cast by = Cleric
            level = 2
            target range = Touch
            duration = Instantaneous
            targeting type = One ally
            casting time = 1 segment
            in camp = yes
            in combat = yes
            spell effect 1 = 2D8 + 3
            cast msg = Deep radiance mends serious wounds.
            \(END)

            \(BEGIN)
            name = Invisibility
            school = Magic User
            cast by = Fighter
            level = 2
            target range = Touch
            duration = 10
            duration units = turns
            targeting type = One ally
            casting time = 1 segment
            in camp = yes
            in combat = yes
            cast msg = The recipient fades from sight.
            \(END)

            \(BEGIN)
            name = Cure Disease
            school = Cleric
            cast by = Cleric
            level = 3
            target range = Touch
            duration = Instantaneous
            targeting type = One ally
            casting time = 1 segment
            in camp = yes
            in combat = no
            cast msg = Affliction fades from the recipient.
            \(END)
            """);

        File.WriteAllText(Path.Combine(srcDir, "Data", "items.txt"), """
            \(BEGIN)
            name = Potion of Invisibility
            cost = 250
            encumbrance = 1
            readied location = NONE
            usable = yes
            number of charges = 1
            spell effect = Invisibility
            \(END)

            \(BEGIN)
            name = Antidote
            cost = 75
            encumbrance = 1
            readied location = NONE
            usable = yes
            number of charges = 1
            spell effect = Cure Poison
            \(END)

            \(BEGIN)
            name = Remedy Vial
            cost = 150
            encumbrance = 1
            readied location = NONE
            usable = yes
            number of charges = 1
            spell effect = Cure Disease
            \(END)

            \(BEGIN)
            name = Missing Heal Draught
            cost = 100
            encumbrance = 1
            readied location = NONE
            usable = yes
            number of charges = 1
            spell effect = Heal
            \(END)

            \(BEGIN)
            name = Mending Balm
            cost = 60
            encumbrance = 1
            readied location = NONE
            usable = yes
            number of charges = 1
            \(END)

            \(BEGIN)
            name = Greater Mend Draft
            cost = 120
            encumbrance = 1
            readied location = NONE
            usable = yes
            number of charges = 2
            spell effect = Greater Mend
            \(END)
            """);

        UafConversionReport report = UafImporter.Import(new UafImportOptions
        {
            SourceDirectory = srcDir,
            OutputDirectory = outDir,
            ModuleId = "potion-check",
        });

        Assert.True(report.Valid, string.Join("\n", report.ValidationDiagnostics.Select(d => $"{d.Rule}: {d.Message}")));

        using JsonDocument spellsDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "modules", "potion-check-rules", "spells.json")));
        JsonElement cureDisease = spellsDoc.RootElement.EnumerateArray().Single(e => e.GetProperty("id").GetString() == "cure_disease");
        Assert.False(cureDisease.TryGetProperty("effect", out _), "Unsupported Cure Disease spell must not receive invented healing effect.");
        Assert.False(cureDisease.TryGetProperty("field", out _), "Unsupported Cure Disease spell must not receive invented field healing.");
        Assert.Contains(report.Todos, t => t.Kind == "unsupported-spell-effect" && t.RecordName == "Cure Disease");

        using JsonDocument itemsDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "modules", "potion-check-rules", "items.json")));
        foreach ((string id, string recordName) in new[]
        {
            ("potion_of_invisibility", "Potion of Invisibility"),
            ("antidote", "Antidote"),
            ("remedy_vial", "Remedy Vial"),
            ("missing_heal_draught", "Missing Heal Draught"),
            ("mending_balm", "Mending Balm"),
        })
        {
            JsonElement stub = itemsDoc.RootElement.EnumerateArray().Single(e => e.GetProperty("id").GetString() == id);
            Assert.False(stub.TryGetProperty("use", out _), $"{recordName} must not receive invented healing.");
            Assert.False(stub.TryGetProperty("combat_use", out _), $"{recordName} must not receive a bogus combat_use.");
            Assert.False(stub.TryGetProperty("charges", out _), $"{recordName} stub must not emit invalid unbacked charges.");
            Assert.Contains(report.Todos, t => t.Kind == "unsupported-item-effect" && t.RecordName == recordName);
        }

        JsonElement mend = itemsDoc.RootElement.EnumerateArray().Single(e => e.GetProperty("id").GetString() == "greater_mend_draft");
        Assert.Equal("2d8 + 3", mend.GetProperty("use").GetProperty("operations")[0].GetProperty("amount").GetString());
        Assert.Equal(2, mend.GetProperty("charges").GetInt32());
    }

    [Fact]
    public void BaseRulesetSpellItemPreservesDeclaredHealTrackInsteadOfSubstitutingHitPoints()
    {
        using TempDirectory temp = new();
        string modulesDir = Path.Combine(temp.Root, "modules");
        string baseDir = Path.Combine(modulesDir, "slotbase");
        Directory.CreateDirectory(baseDir);
        File.WriteAllText(Path.Combine(baseDir, "module.json"), """
            { "format": 1, "id": "slotbase", "kind": "ruleset", "version": "0.1.0", "title": "Slot Base", "requires": [], "provenance": "Test" }
            """);
        File.WriteAllText(Path.Combine(baseDir, "defs.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hit_points", "name": "HP", "from_levels": true },
              { "type": "track", "id": "spells_1", "name": "Level 1 Slots", "min": "0", "max": "4", "start": "4" },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "check", "id": "attack", "name": "Attack", "roll": "1d20", "bonus": "self.str", "target": "10", "succeeds": "at-least" },
              { "type": "action", "id": "strike", "name": "Strike", "cost": { "action": 1 }, "target": "enemy", "parameters": ["damage"], "always": [{ "op": "damage", "to": "target", "amount": "use.damage" }] },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "cleric", "name": "Cleric", "levels": [{ "xp": 0, "hp": "10" }], "actions": [{ "action": "strike", "damage": "1d6" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "3d6", "assignment": "in-order" },
              { "type": "resting", "id": "camp", "unit": "days", "restore": [{ "track": "hit_points", "amount": "1" }, { "track": "spells_1", "amount": "4" }] },
              { "type": "combat", "id": "standard", "name": "Standard", "track": "hit_points", "defeated": "self.hit_points <= 0", "initiative": "1d10", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "round_seconds": 6, "round_limit": 10, "budget": [{ "id": "action", "per_turn": 1 }] },
              {
                "type": "spell", "id": "restore_slots", "name": "Restore Slots", "lists": { "cleric": 1 },
                "range": "Touch", "duration": "Instantaneous", "area": "1 ally", "casting_time": "1 action",
                "description": "Restores one 1st-level spell slot.",
                "field": {
                  "target": "ally",
                  "operations": [{ "op": "heal", "track": "spells_1", "amount": "1" }]
                }
              }
            ]
            """);

        string srcDir = Path.Combine(temp.Root, "slot-src");
        string outDir = Path.Combine(temp.Root, "slot-out");
        Directory.CreateDirectory(Path.Combine(srcDir, "Data"));
        File.WriteAllText(Path.Combine(srcDir, "Data", "items.txt"), """
            \(BEGIN)
            name = Pearl of Power
            cost = 400
            encumbrance = 1
            readied location = NONE
            usable = yes
            number of charges = 1
            spell effect = Restore Slots
            \(END)
            """);

        UafConversionReport report = UafImporter.Import(new UafImportOptions
        {
            SourceDirectory = srcDir,
            OutputDirectory = outDir,
            ModuleId = "slot-import",
            BaseRuleset = "slotbase",
            SearchDirectories = [modulesDir],
        });

        Assert.True(report.Valid, string.Join("\n", report.ValidationDiagnostics.Select(d => $"{d.Rule}: {d.Message}")));
        using JsonDocument itemsDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "modules", "slot-import-ext", "items.json")));
        JsonElement pearl = itemsDoc.RootElement.EnumerateArray().Single(e => e.GetProperty("id").GetString() == "pearl_of_power");
        JsonElement healOp = pearl.GetProperty("use").GetProperty("operations")[0];
        Assert.Equal("heal", healOp.GetProperty("op").GetString());
        Assert.Equal("slotbase:spells_1", healOp.GetProperty("track").GetString());
        Assert.Equal("1", healOp.GetProperty("amount").GetString());
        Assert.Equal(1, pearl.GetProperty("charges").GetInt32());
    }

    [Fact]
    public void OverwriteRemovesObsoleteGeneratedFilesAndMatchesFreshImport()
    {
        using TempDirectory temp = new();
        string srcDir = Path.Combine(temp.Root, "ow-src");
        string overwriteDir = Path.Combine(temp.Root, "ow-out");
        string cleanDir = Path.Combine(temp.Root, "clean-out");
        WriteFullSyntheticUafDesign(srcDir);

        UafConversionReport first = UafImporter.Import(new UafImportOptions
        {
            SourceDirectory = srcDir,
            OutputDirectory = overwriteDir,
            ModuleId = "ow-test",
        });
        Assert.True(first.Valid);
        Assert.True(File.Exists(Path.Combine(overwriteDir, "modules", "ow-test-rules", "spells.json")));
        Assert.True(File.Exists(Path.Combine(overwriteDir, "modules", "ow-test", "encounters.json")));

        // Remove spells.txt and events.txt, then re-import with Overwrite=true into the same output directory.
        File.Delete(Path.Combine(srcDir, "Data", "spells.txt"));
        File.Delete(Path.Combine(srcDir, "Data", "events.txt"));

        UafConversionReport second = UafImporter.Import(new UafImportOptions
        {
            SourceDirectory = srcDir,
            OutputDirectory = overwriteDir,
            ModuleId = "ow-test",
            Overwrite = true,
        });
        UafConversionReport clean = UafImporter.Import(new UafImportOptions
        {
            SourceDirectory = srcDir,
            OutputDirectory = cleanDir,
            ModuleId = "ow-test",
        });

        Assert.True(second.Valid, string.Join("\n", second.ValidationDiagnostics.Select(d => $"{d.Rule}: {d.Message}")));
        Assert.True(clean.Valid);
        Assert.False(File.Exists(Path.Combine(overwriteDir, "modules", "ow-test-rules", "spells.json")));
        Assert.False(File.Exists(Path.Combine(overwriteDir, "modules", "ow-test", "events.json")));
        Assert.False(File.Exists(Path.Combine(overwriteDir, "modules", "ow-test", "encounters.json")));

        string[] owFiles = Directory.EnumerateFiles(Path.Combine(overwriteDir, "modules"), "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(overwriteDir, p))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();
        string[] cleanFiles = Directory.EnumerateFiles(Path.Combine(cleanDir, "modules"), "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(cleanDir, p))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(cleanFiles, owFiles);
    }

    [Fact]
    public void PreservesMultiFrameCombatIconMetadataFromMonstersTxt()
    {
        using TempDirectory temp = new();
        string srcDir = Path.Combine(temp.Root, "icon-src");
        string outDir = Path.Combine(temp.Root, "icon-out");
        Directory.CreateDirectory(Path.Combine(srcDir, "Data"));
        Directory.CreateDirectory(Path.Combine(srcDir, "Resources"));

        File.WriteAllText(Path.Combine(srcDir, "Data", "monsters.txt"), """
            \(BEGIN)
            name = Twin Pose Golem
            icon file = icon_two_pose.bmp,0,2,48,48
            armor class = 5
            THAC0 = 17
            hit dice = 3.0
            experience point value = 120
            attack = 6,1,1,slams,
            \(END)
            """);

        // Build a 96x48 24-bit BMP with visibly distinct left (48x48 crimson) and right (48x48 sapphire) poses.
        File.WriteAllBytes(Path.Combine(srcDir, "Resources", "icon_two_pose.bmp"), BuildTwoPoseBmp24(96, 48));

        UafConversionReport report = UafImporter.Import(new UafImportOptions
        {
            SourceDirectory = srcDir,
            OutputDirectory = outDir,
            ModuleId = "icon-frames",
        });

        Assert.True(report.Valid, string.Join("\n", report.ValidationDiagnostics.Select(d => $"{d.Rule}: {d.Message}")));

        using JsonDocument assetsDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "modules", "icon-frames-art", "assets.json")));
        JsonElement sheet = assetsDoc.RootElement.EnumerateArray().Single(e => e.GetProperty("id").GetString() == "icon_two_pose");
        Assert.Equal("sheet", sheet.GetProperty("media").GetString());
        Assert.Equal(48, sheet.GetProperty("frame_size")[0].GetInt32());
        Assert.Equal(48, sheet.GetProperty("frame_size")[1].GetInt32());
        Assert.Equal(0, sheet.GetProperty("animations").GetProperty("idle").GetProperty("frames")[0].GetInt32());
        Assert.Equal(1, sheet.GetProperty("animations").GetProperty("attack").GetProperty("frames")[0].GetInt32());
    }

    private static void WriteFullSyntheticUafDesign(string srcDir)
    {
        Directory.CreateDirectory(Path.Combine(srcDir, "Data"));
        Directory.CreateDirectory(Path.Combine(srcDir, "Levels"));
        Directory.CreateDirectory(Path.Combine(srcDir, "Resources"));

        File.WriteAllText(Path.Combine(srcDir, "Data", "design.txt"), """
            \(BEGIN)
            name = Cinder Vault
            start_area = dungeon_hall
            start_entry = gate
            party_min = 1
            party_max = 6
            starting_party = Kael
            \(END)
            """);

        File.WriteAllText(Path.Combine(srcDir, "Data", "races.txt"), """
            \(BEGIN)
            name = Human
            AbilityRequirement = Strength 3/18
            \(END)

            \(BEGIN)
            name = Dwarf
            AbilityRequirement = Constitution 11/18
            \(END)
            """);

        File.WriteAllText(Path.Combine(srcDir, "Data", "baseclass.txt"), """
            \(BEGIN)
            name = Fighter
            ExpLevel = 1,0
            ExpLevel = 2,2000
            ExpLevel = 3,4000
            HitDice = 1,1,10,0
            HitDice = 2,1,10,0
            HitDice = 3,1,10,0
            \(END)

            \(BEGIN)
            name = Cleric
            ExpLevel = 1,0
            ExpLevel = 2,1500
            ExpLevel = 3,3000
            HitDice = 1,1,8,0
            HitDice = 2,1,8,0
            HitDice = 3,1,8,0
            Base Spell Levels = 1,Cleric,1,0
            Base Spell Levels = 2,Cleric,2,0
            Base Spell Levels = 3,Cleric,2,1
            \(END)
            """);

        File.WriteAllText(Path.Combine(srcDir, "Data", "classes.txt"), """
            \(BEGIN)
            name = Fighter
            baseclass = Fighter
            \(END)

            \(BEGIN)
            name = Cleric
            baseclass = Cleric
            \(END)
            """);

        File.WriteAllText(Path.Combine(srcDir, "Data", "spells.txt"), """
            \(BEGIN)
            name = Mend Wounds
            school = Cleric
            cast by = Cleric
            level = 1
            target range = Touch
            duration = Instantaneous
            targeting type = One ally
            casting time = 1 segment
            in camp = yes
            in combat = yes
            spell effect 1 = 1D8 + 1
            cast msg = Warm light closes the wound.
            \(END)

            \(BEGIN)
            name = Cinder Bolt
            school = Cleric
            cast by = Cleric
            level = 1
            target range = 60 ft
            duration = Instantaneous
            targeting type = One foe
            casting time = 1 segment
            save versus = spell
            in combat = yes
            spell effect 1 = 1D6 + 1
            activate script 1 = $SET_CHAR_STATUS("singed");
            - $RETURN 1;
            \(END)
            """);

        File.WriteAllText(Path.Combine(srcDir, "Data", "items.txt"), """
            \(BEGIN)
            name = template
            cost = 0
            \(END)

            \(BEGIN)
            name = Ash Blade|Tempered
            id name = Strange Blade
            cost = 25
            encumbrance = 4
            readied location = WEAPON
            small/medium damage dice = 1D8 + 1
            large damage dice = 1D10 + 1
            attack bonus = 1
            Special Ability = item_WeaponType,slashing
            \(END)

            \(BEGIN)
            name = Iron Hauberk
            cost = 60
            encumbrance = 15
            readied location = ARMOR
            AC base = 5
            AC bonus = 1
            \(END)

            \(BEGIN)
            name = Amber Tonic
            cost = 15
            encumbrance = 1
            readied location = NONE
            usable = yes
            number of charges = 2
            spell effect = Mend Wounds
            \(END)

            \(BEGIN)
            name = Brass Signet
            cost = 5
            encumbrance = 0
            cursed = yes
            readied location = RING
            \(END)
            """);

        File.WriteAllText(Path.Combine(srcDir, "Data", "monsters.txt"), """
            \(BEGIN)
            name = Cinder Hound
            icon file = icon_cinder_hound.bmp,0,2,48,48
            armor class = 7
            THAC0 = 19
            hit dice = 1.000000
            hit dice bonus = 2
            experience point value = 45
            attack = 4,1,0,bites,
            immunity = fire
            size = medium
            \(END)

            \(BEGIN)
            name = Ash Wraith
            icon file = icon_ash_wraith.pcx,0,2,48,48
            armor class = 5
            THAC0 = 17
            hit dice = 2.000000
            experience point value = 120
            attack = 6,1,1,chills,
            Undead = wraith
            immunity = poison + cold
            \(END)
            """);

        File.WriteAllText(Path.Combine(srcDir, "Data", "specialAbilities.txt"), """
            \(BEGIN)
            name = monster_CinderAura
            [OnStartCombat] = $VAR r;
            -r = $RANDOM(6);
            -$RETURN r;
            \(END)
            """);

        File.WriteAllText(Path.Combine(srcDir, "Data", "npcs.txt"), """
            \(BEGIN)
            type = npc
            name = Kael
            race = Human
            class = Fighter
            hp = 18
            gold = 100
            str = 16
            dex = 13
            con = 14
            item = Ash Blade
            item = Iron Hauberk
            \(END)

            \(BEGIN)
            type = npc
            name = Mira
            race = Dwarf
            class = Cleric
            hp = 14
            gold = 40
            wis = 15
            \(END)
            """);

        File.WriteAllText(Path.Combine(srcDir, "Levels", "level1.txt"), """
            \(BEGIN)
            type = level
            id = dungeon_hall
            name = Dungeon Hall
            width = 3
            height = 2
            entry = gate,0,0,east
            cell = 0,0,1,0,1,1
            cell = 1,0,1,2,0,0
            cell = 2,0,1,1,0,2
            cell = 0,1,1,3,1,1
            cell = 1,1,0,0,1,3
            cell = 2,1,0,1,1,0
            cell_event = 1,0,event=bridge_toll,zone=gatehouse
            cell_event = 2,0,event=town_vault,darkness=true
            cell_event = 2,1,event=hound_fight,once=true
            cell_event = 1,1,event=shrine_menu,spinner=true
            \(END)

            \(BEGIN)
            type = level
            id = cinder_wilds
            name = Cinder Wilds
            overland = yes
            width = 4
            height = 3
            entry = trailhead,0,1,east
            row = ####
            row = .++.
            row = ~~~~
            \(END)
            """);

        File.WriteAllText(Path.Combine(srcDir, "Data", "events.txt"), """
            \(BEGIN)
            id = bridge_toll
            event_type = Who Pays
            text = Who pays the 10 gp gate toll?
            amount = 10
            on_success = toll_paid
            on_failure = toll_refused
            \(END)

            \(BEGIN)
            id = toll_paid
            event_type = Text Statement
            text = The iron portcullis rises.
            picture = hall_pic.png
            next = set_gate_stage
            \(END)

            \(BEGIN)
            id = set_gate_stage
            event_type = Quest Stage
            quest = gate_stage
            stage = 1
            \(END)

            \(BEGIN)
            id = toll_refused
            event_type = Text Statement
            text = You cannot pay the toll.
            \(END)

            \(BEGIN)
            id = town_vault
            event_type = Vault
            text = Store your coin and spare blades here.
            \(END)

            \(BEGIN)
            id = hound_fight
            event_type = Combat
            monster = Cinder Hound,1
            on_win = hound_loot
            \(END)

            \(BEGIN)
            id = hound_loot
            event_type = Give Treasure
            gold = 2d6 * 5
            loot_entry = Amber Tonic,60
            loot_entry = nothing,40
            next = xp_bonus
            \(END)

            \(BEGIN)
            id = xp_bonus
            event_type = Experience
            amount = 75
            text = You clear the outer hall.
            \(END)

            \(BEGIN)
            id = shrine_menu
            event_type = Question List
            text = The hall branches into several services.
            option = Outfitter|ev_shop
            option = Temple|ev_temple
            option = Trainer|ev_train
            option = Tavern|ev_tavern
            option = Camp|ev_camp
            option = Try Latch|ev_try
            option = Step Outside|ev_teleport
            option = Leave
            \(END)

            \(BEGIN)
            id = ev_shop
            event_type = Shop
            item = Ash Blade
            item = Amber Tonic
            identify = yes
            \(END)

            \(BEGIN)
            id = ev_temple
            event_type = Temple
            service = Mend Wounds|10|1D8
            \(END)

            \(BEGIN)
            id = ev_train
            event_type = Training Hall
            text = Ready to advance?
            \(END)

            \(BEGIN)
            id = ev_tavern
            event_type = Tavern
            text = Manage your party here.
            \(END)

            \(BEGIN)
            id = ev_camp
            event_type = Camp
            text = You settle in for a watch.
            periods = 1
            ambush_chance = 25
            ambush_monster = Cinder Hound,1
            \(END)

            \(BEGIN)
            id = ev_try
            event_type = Who Tries
            text = Who tests the brass latch?
            on_success = ev_give
            on_failure = ev_damage
            \(END)

            \(BEGIN)
            id = ev_give
            event_type = Give Item
            item = Amber Tonic
            next = ev_take
            \(END)

            \(BEGIN)
            id = ev_take
            event_type = Take Item
            item = Amber Tonic
            next = ev_join
            \(END)

            \(BEGIN)
            id = ev_join
            event_type = Add NPC
            npc = Mira
            next = ev_dismiss
            \(END)

            \(BEGIN)
            id = ev_dismiss
            event_type = Remove NPC
            npc = Mira
            next = ev_heal
            \(END)

            \(BEGIN)
            id = ev_heal
            event_type = Heal
            amount = 1D4
            next = ev_logic
            \(END)

            \(BEGIN)
            id = ev_damage
            event_type = Damage
            amount = 1D4
            \(END)

            \(BEGIN)
            id = ev_logic
            event_type = Logic Block
            variable = gate_stage
            equals = 1
            on_true = ev_yesno
            on_false = toll_refused
            \(END)

            \(BEGIN)
            id = ev_yesno
            event_type = Question Yes No
            text = Conclude your expedition?
            yes = ev_end
            no = ev_custom
            \(END)

            \(BEGIN)
            id = ev_teleport
            event_type = Transfer Module
            area = cinder_wilds
            entry = trailhead
            \(END)

            \(BEGIN)
            id = ev_custom
            event_type = GPDL Utilities
            script = $SET_GLOBAL_ASL("custom_flag", 1);
            \(END)

            \(BEGIN)
            id = ev_end
            event_type = End
            text = Victory in the Cinder Vault!
            \(END)
            """);

        // Real .bmp, .pcx, and .png source art files to exercise UafImageConverter (96x48 = two 48x48 poses)!
        File.WriteAllBytes(Path.Combine(srcDir, "Resources", "icon_cinder_hound.bmp"), BuildTwoPoseBmp24(96, 48));
        File.WriteAllBytes(Path.Combine(srcDir, "Resources", "icon_ash_wraith.pcx"), BuildRlePcx8(96, 48));
        File.WriteAllBytes(Path.Combine(srcDir, "Resources", "hall_pic.png"), BuildRgb24Png(16, 12));
    }

    private static byte[] BuildTwoPoseBmp24(int width, int height)
    {
        int rowStride = (width * 3 + 3) & ~3;
        int pixelBytes = rowStride * height;
        byte[] data = new byte[54 + pixelBytes];
        data[0] = (byte)'B';
        data[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(2), data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(22), height);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(26), 1);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(28), 24);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(34), pixelBytes);
        int half = width / 2;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int idx = 54 + y * rowStride + x * 3;
                if (x < half)
                {
                    data[idx] = 30;      // B
                    data[idx + 1] = 40;  // G
                    data[idx + 2] = 210; // R (left frame: crimson pose)
                }
                else
                {
                    data[idx] = 220;     // B (right frame: sapphire pose)
                    data[idx + 1] = 90;  // G
                    data[idx + 2] = 35;  // R
                }
            }
        }

        return data;
    }

    private static byte[] BuildUncompressedBmp24(int width, int height)
    {
        int rowStride = (width * 3 + 3) & ~3;
        int pixelBytes = rowStride * height;
        byte[] data = new byte[54 + pixelBytes];
        data[0] = (byte)'B';
        data[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(2), data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(22), height);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(26), 1);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(28), 24);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(34), pixelBytes);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int idx = 54 + y * rowStride + x * 3;
                data[idx] = 40;
                data[idx + 1] = 120;
                data[idx + 2] = 200;
            }
        }

        return data;
    }

    private static byte[] BuildUncompressedBmp8(int width, int height)
    {
        int paletteSize = 256 * 4;
        int pixelOffset = 54 + paletteSize;
        int rowStride = (width + 3) & ~3;
        byte[] data = new byte[pixelOffset + rowStride * height];
        data[0] = (byte)'B';
        data[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(2), data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(10), pixelOffset);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(22), height);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(26), 1);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(28), 8);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(46), 256);

        // Palette entry 1 = bright amber
        data[54 + 4] = 30;
        data[54 + 5] = 180;
        data[54 + 6] = 240;

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                data[pixelOffset + y * rowStride + x] = 1;
            }
        }

        return data;
    }

    private static byte[] BuildRlePcx8(int width, int height)
    {
        using MemoryStream ms = new();
        byte[] header = new byte[128];
        header[0] = 0x0A;
        header[1] = 5;
        header[2] = 1;
        header[3] = 8;
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(8), (ushort)(width - 1));
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(10), (ushort)(height - 1));
        header[65] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(66), (ushort)width);
        ms.Write(header);

        for (int y = 0; y < height; y++)
        {
            // RLE run of width pixels of palette index 2
            ms.WriteByte((byte)(0xC0 | width));
            ms.WriteByte(2);
        }

        ms.WriteByte(0x0C);
        byte[] palette = new byte[768];
        palette[6] = 90;
        palette[7] = 140;
        palette[8] = 220;
        ms.Write(palette);
        return ms.ToArray();
    }

    private static byte[] BuildRgb24Png(int width, int height)
    {
        using MemoryStream raw = new();
        for (int y = 0; y < height; y++)
        {
            raw.WriteByte(0); // filter None
            for (int x = 0; x < width; x++)
            {
                raw.WriteByte(160);
                raw.WriteByte(90);
                raw.WriteByte(60);
            }
        }

        using MemoryStream compressed = new();
        using (ZLibStream zlib = new(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            byte[] scan = raw.ToArray();
            zlib.Write(scan, 0, scan.Length);
        }

        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), (uint)height);
        ihdr[8] = 8; // 8-bit
        ihdr[9] = 2; // RGB (not RGBA!)

        using MemoryStream png = new();
        png.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        WriteChunk(png, "IHDR"u8, ihdr);
        WriteChunk(png, "IDAT"u8, compressed.ToArray());
        WriteChunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> payload)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)payload.Length);
        output.Write(len);
        output.Write(type);
        output.Write(payload);

        uint crc = 0xFFFF_FFFFu;
        crc = UpdateCrc(crc, type);
        crc = UpdateCrc(crc, payload);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc ^ 0xFFFF_FFFFu);
        output.Write(crcBytes);
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB8_8320u : crc >> 1;
            }
        }

        return crc;
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"rusty-tales-uaf-{Guid.NewGuid():N}");

        public TempDirectory()
        {
            Directory.CreateDirectory(Root);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
                // Ignore temp cleanup races on teardown.
            }
        }
    }
}
