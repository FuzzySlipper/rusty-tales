using System.Buffers.Binary;
using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Authoring.Frua;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using Xunit;

namespace RustyTales.Tests;

public sealed class FruaImporterTests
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
    public void DecodesDaxRleAndTlbEgaVgaGraphicsTo8BitRgbaPng()
    {
        // 1. Round-trip signed-byte DAX RLE with mixed literals and repeat runs.
        byte[] sample = [1, 2, 3, 7, 7, 7, 7, 7, 7, 4, 5, 9, 9, 9, 9, 0];
        byte[] compressed = FruaBinaryContainers.CompressDaxRle(sample);
        byte[] decompressed = FruaBinaryContainers.DecompressDaxRle(compressed, sample.Length);
        Assert.Equal(sample, decompressed);

        // 2. DAX archive with 4-bit EGA portrait and 8-bit RLE VGA bigpic.
        byte[] egaPixels = Enumerable.Range(0, 8 * 8).Select(i => (byte)(i % 16)).ToArray();
        byte[] egaBlock = FruaBinaryContainers.EncodeGraphicBlock(8, 8, bpp: 4, egaPixels, transparentZero: true, useRle: false, kindHint: 0);

        (byte R, byte G, byte B)[] vgaPal = new (byte, byte, byte)[256];
        for (int i = 0; i < 256; i++)
        {
            vgaPal[i] = ((byte)i, (byte)(255 - i), (byte)((i * 3) & 0xFF));
        }

        byte[] vgaPixels = Enumerable.Repeat((byte)42, 16 * 12).ToArray();
        byte[] vgaBlock = FruaBinaryContainers.EncodeGraphicBlock(16, 12, bpp: 8, vgaPixels, vgaPalette6Bit: vgaPal, useRle: true, kindHint: 0);

        byte[] daxBytes = FruaBinaryContainers.WriteDax([new FruaBinaryBlock(1, egaBlock), new FruaBinaryBlock(2, vgaBlock)]);
        List<FruaBinaryBlock> daxRead = FruaBinaryContainers.ReadDax(daxBytes);
        Assert.Equal(2, daxRead.Count);

        Assert.True(FruaBinaryContainers.TryDecodeGraphicBlock(daxRead[0].Data, daxRead[0].Id, out FruaDecodedImage? img1));
        Assert.Null(PngImage.Read(img1!.PngBytes, out int w1, out int h1));
        Assert.Equal((8, 8), (w1, h1));

        Assert.True(FruaBinaryContainers.TryDecodeGraphicBlock(daxRead[1].Data, daxRead[1].Id, out FruaDecodedImage? img2));
        Assert.Null(PngImage.Read(img2!.PngBytes, out int w2, out int h2));
        Assert.Equal((16, 12), (w2, h2));

        // 3. TLB indexed library containing a combat icon sprite.
        byte[] iconBlock = FruaBinaryContainers.EncodeGraphicBlock(16, 16, bpp: 4, new byte[16 * 16], transparentZero: true, kindHint: 1);
        byte[] tlbBytes = FruaBinaryContainers.WriteTlb([new FruaBinaryBlock(1, iconBlock)]);
        List<FruaBinaryBlock> tlbRead = FruaBinaryContainers.ReadTlb(tlbBytes);
        Assert.Single(tlbRead);
        Assert.True(FruaBinaryContainers.TryDecodeGraphicBlock(tlbRead[0].Data, tlbRead[0].Id, out FruaDecodedImage? iconImg));
        Assert.Equal("figure", iconImg!.Kind);
        Assert.Null(PngImage.Read(iconImg.PngBytes, out int iw, out int ih));
        Assert.Equal((16, 16), (iw, ih));
    }

    [Fact]
    public void Parses16x16GeoBinaryWallsDoorsFlagsAndHeaderlessDump()
    {
        List<FruaGeoCell> cells = [];
        for (int y = 0; y < 16; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                cells.Add(new FruaGeoCell(
                    X: x,
                    Y: y,
                    NorthWall: y == 0 ? (byte)1 : (byte)0,
                    EastWall: x == 0 && y == 0 ? (byte)12 : (x == 15 ? (byte)1 : (byte)0), // locked door at (0,0) east
                    SouthWall: x == 1 && y == 0 ? (byte)14 : (y == 15 ? (byte)1 : (byte)0), // secret door at (1,0) south
                    WestWall: x == 0 ? (byte)1 : (byte)0,
                    EventIndex: x == 2 && y == 0 ? (byte)5 : (byte)0,
                    Zone: x == 2 && y == 0 ? (byte)3 : (byte)0,
                    HasBackdrop: false,
                    Darkness: x == 2 && y == 0,
                    Antimagic: x == 3 && y == 0,
                    Spinner: x == 4 && y == 0,
                    OverlandTile: 0));
            }
        }

        FruaGeoLevel written = new(1, "GEO001.DAT", "Keep Vaults", 16, 16, false, 0, 0, "east", cells);
        byte[] raw = FruaGeoParser.Write(written);
        FruaGeoLevel parsed = FruaGeoParser.Parse(raw, 1, "GEO001.DAT");

        Assert.Equal("Keep Vaults", parsed.Name);
        Assert.Equal((16, 16), (parsed.Width, parsed.Height));
        Assert.Equal(4, FruaGeoParser.ClassifyWallNibble(parsed.Cells[0].EastWall));  // locked door
        Assert.Equal(3, FruaGeoParser.ClassifyWallNibble(parsed.Cells[1].SouthWall)); // secret door
        Assert.Equal(5, parsed.Cells[2].EventIndex);
        Assert.Equal(3, parsed.Cells[2].Zone);
        Assert.True(parsed.Cells[2].Darkness);
        Assert.True(parsed.Cells[3].Antimagic);
        Assert.True(parsed.Cells[4].Spinner);

        // Headerless 1024-byte raw 16x16x4 dump also parses cleanly.
        byte[] headerless = new byte[16 * 16 * 4];
        headerless[0] = 0x81; // N=1 wall, E=8 door
        headerless[2] = 7;    // event 7
        FruaGeoLevel parsedRaw = FruaGeoParser.Parse(headerless, 2, "GEO002.DAT");
        Assert.Equal(1, FruaGeoParser.ClassifyWallNibble(parsedRaw.Cells[0].NorthWall));
        Assert.Equal(2, FruaGeoParser.ClassifyWallNibble(parsedRaw.Cells[0].EastWall));
        Assert.Equal(7, parsedRaw.Cells[0].EventIndex);
    }

    [Fact]
    public void ImportsFullSyntheticFruaDsnLayeredOntoClassicAndPlaysThroughIt()
    {
        using TempDirectory temp = new();
        string dsnDir = Path.Combine(temp.Root, "KEEP.DSN");
        string outDir = Path.Combine(temp.Root, "frua-out");
        WriteFullSyntheticFruaDsn(dsnDir);

        string repoModules = FindRepoModulesDir();

        FruaConversionReport report = FruaImporter.Import(new FruaImportOptions
        {
            SourceDirectory = dsnDir,
            OutputDirectory = outDir,
            ModuleId = "obsidian-keep",
            BaseRuleset = "classic",
            SearchDirectories = [repoModules],
        });

        Assert.True(report.Valid, string.Join("\n", report.ValidationDiagnostics.Select(d => $"{d.Rule} {d.File} {d.JsonPath}: {d.Message}")));
        Assert.Empty(report.ValidationDiagnostics);
        Assert.True(report.UsesBaseRuleset);
        Assert.Equal("classic", report.RulesetModuleId);
        Assert.Equal("obsidian-keep", report.CampaignModuleId);
        Assert.Equal("obsidian-keep-art", report.AssetsModuleId);

        Assert.Equal(2, report.Counts.Areas);
        Assert.Equal(28, report.Counts.Events);
        Assert.Equal(2, report.Counts.ItemOverrides);
        Assert.Equal(2, report.Counts.MonsterOverrides);
        Assert.Equal(1, report.Counts.CkitHacks);
        Assert.Equal(2, report.GraphAreas);
        Assert.Equal(28, report.GraphEvents);
        Assert.DoesNotContain(report.GraphDiagnostics, d => d.StartsWith("[error]", StringComparison.OrdinalIgnoreCase));

        // Verify `extends` and `patch` overrides layered onto classic!
        string itemsJson = File.ReadAllText(Path.Combine(outDir, "modules", "obsidian-keep-ext", "items.json"));
        string monstersJson = File.ReadAllText(Path.Combine(outDir, "modules", "obsidian-keep-ext", "monsters.json"));
        string patchesJson = File.ReadAllText(Path.Combine(outDir, "modules", "obsidian-keep-ext", "patches.json"));
        Assert.Contains("\"extends\": \"classic:long_sword\"", itemsJson);
        Assert.Contains("\"extends\": \"classic:skeleton\"", monstersJson);
        Assert.Contains("\"target\": \"classic:dagger\"", patchesJson);
        Assert.Contains("\"target\": \"classic:ogre\"", patchesJson);

        // Verify decoded .TLB combat icon is wired into figures.json.
        string figuresJson = File.ReadAllText(Path.Combine(outDir, "modules", "obsidian-keep", "figures.json"));
        Assert.Contains("obsidian-keep-art:cpic_1", figuresJson);

        // Verify CKIT.EXE hack and Utilities opcode are surfaced in conversion-report.json TODOs.
        Assert.Contains(report.Todos, t => t.Kind == "ckit-hack" && t.RecordName.Equals("DIFF.TBL", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.Todos, t => t.Kind == "unmapped-frua-event");
        Assert.True(File.Exists(Path.Combine(outDir, "conversion-report.json")));

        // Round-trip playtest through the converted FRUA dungeon!
        ModuleSet set = ModuleLoader.Load(
            Path.Combine(outDir, "modules", "obsidian-keep"),
            [Path.Combine(outDir, "modules"), repoModules]);
        Assert.True(set.IsValid);

        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 5);
        CampaignRunner runner = new(set.Rules, state);

        // Step east into (1,0): Who Pays (10 gold toll) -> choose member 1.
        runner.Execute("forward", DeterministicRandom.Shared);
        Assert.NotNull(state.PendingPay);
        IReadOnlyList<PlayFact> paid = runner.Execute("choose 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(paid, f => f is RefusedFact);

        // Step east into (2,0): Vault -> deposit 15 gold, leave.
        runner.Execute("forward", DeterministicRandom.Shared);
        Assert.NotNull(state.PendingVault);
        Assert.DoesNotContain(runner.Execute("deposit-coin 15 gold", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal(15m, state.VaultBalances["gold"]);
        Assert.DoesNotContain(runner.Execute("leave", DeterministicRandom.Shared), f => f is RefusedFact);

        // Turn south and step into (2,1): Combat against Crimson Skeleton (extends classic:skeleton)!
        Assert.DoesNotContain(runner.Execute("right", DeterministicRandom.Shared), f => f is RefusedFact);
        IReadOnlyList<PlayFact> fight = runner.Execute("forward", DeterministicRandom.Shared);
        Assert.DoesNotContain(fight, f => f is RefusedFact);
        Assert.Contains(fight.OfType<FightFact>(), f => f.Ending.Combatants.Any(c => c.Name.Contains("Crimson Skeleton", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void ImportsCompact16ByteItemsDatAndStandaloneFruaDsn()
    {
        using TempDirectory temp = new();
        string dsnDir = Path.Combine(temp.Root, "COMPACT.DSN");
        string outDir = Path.Combine(temp.Root, "compact-out");
        Directory.CreateDirectory(dsnDir);

        // Classic 16-byte ITEMS.DAT: "Fine +1 Long Sword" (vocab indices: 63=Fine, 56=+1, 18=Long Sword).
        byte[] compactItems = new byte[16];
        compactItems[0] = 1;  // weapon
        compactItems[1] = 18; // Long Sword
        compactItems[2] = 56; // +1
        compactItems[3] = 63; // Fine
        BinaryPrimitives.WriteUInt16LittleEndian(compactItems.AsSpan(4, 2), 150);
        compactItems[6] = 6;  // weight
        compactItems[7] = 1;  // 1d8
        compactItems[8] = 8;
        compactItems[9] = 1;  // +1 bonus
        File.WriteAllBytes(Path.Combine(dsnDir, "ITEMS.DAT"), compactItems);

        // Raw 1024-byte headerless 16x16x4 GEO001.DAT.
        byte[] rawGeo = new byte[16 * 16 * 4];
        File.WriteAllBytes(Path.Combine(dsnDir, "GEO001.DAT"), rawGeo);

        FruaConversionReport report = FruaImporter.Import(new FruaImportOptions
        {
            SourceDirectory = dsnDir,
            OutputDirectory = outDir,
            ModuleId = "compact-frua",
        });

        Assert.True(report.Valid, string.Join("\n", report.ValidationDiagnostics.Select(d => $"{d.Rule} {d.File} {d.JsonPath}: {d.Message}")));
        Assert.False(report.UsesBaseRuleset);
        Assert.Equal(1, report.Counts.Items);
        Assert.Equal(1, report.Counts.Areas);

        string itemsJson = File.ReadAllText(Path.Combine(outDir, "modules", "compact-frua-rules", "items.json"));
        Assert.Contains("Fine +1 Long Sword", itemsJson);
    }

    [Fact]
    public void CliImportFruaCommandOutputsJsonAndExitsZero()
    {
        using TempDirectory temp = new();
        string dsnDir = Path.Combine(temp.Root, "CLI.DSN");
        string outDir = Path.Combine(temp.Root, "cli-frua-out");
        WriteFullSyntheticFruaDsn(dsnDir);

        string repoModules = FindRepoModulesDir();
        StringWriter sw = new();
        int exit = TalesCli.Run(
            ["import", "frua", dsnDir, "--out", outDir, "--id", "cli-frua", "--base", "classic", "--modules", repoModules, "--json"],
            sw,
            temp.Root);

        Assert.Equal(TalesCli.Ok, exit);
        using JsonDocument doc = JsonDocument.Parse(sw.ToString());
        Assert.True(doc.RootElement.GetProperty("valid").GetBoolean());
        Assert.Equal("cli-frua", doc.RootElement.GetProperty("campaignModuleId").GetString());
        Assert.Equal("classic", doc.RootElement.GetProperty("rulesetModuleId").GetString());
        Assert.True(doc.RootElement.GetProperty("counts").GetProperty("ckitHacks").GetInt32() == 1);
    }

    private static void WriteFullSyntheticFruaDsn(string dsnDir)
    {
        Directory.CreateDirectory(dsnDir);

        File.WriteAllBytes(Path.Combine(dsnDir, "GAME.DAT"),
            FruaDatabaseParser.WriteGameHeader(new FruaGameHeader("Obsidian Keep", StartLevel: 1, PartyMin: 1, PartyMax: 6)));

        // Synthetic DIFF.TBL (CKIT.EXE byte hack file) to prove TODO detection.
        File.WriteAllBytes(Path.Combine(dsnDir, "DIFF.TBL"), [0x01, 0x02, 0x03, 0x04, 0xFF, 0xAA]);

        // Binary items: 1 extends classic:long_sword, 1 patches classic:dagger, 1 healing potion, 1 cursed ring.
        File.WriteAllBytes(Path.Combine(dsnDir, "ITEMS.DAT"), FruaDatabaseParser.WriteNamedItems(
        [
            new FruaItemRecord(1, "ITEMS.DAT", "Obsidian Blade", "?Dark Blade", 1, 120, 6, 1, 8, 2, 1, 12, 2, 2, 0, 0, false, 0, false, 0xFF, "long_sword", false),
            new FruaItemRecord(2, "ITEMS.DAT", "Dagger", null, 1, 3, 1, 1, 4, 1, 1, 4, 1, 0, 0, 0, false, 0, false, 0xFF, "dagger", true),
            new FruaItemRecord(3, "ITEMS.DAT", "Keep Elixir", "?Red Vial", 8, 25, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, false, 3, true, 0xFF, null, false),
            new FruaItemRecord(4, "ITEMS.DAT", "Rusted Band", "?Iron Ring", 5, 5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, true, 0, false, 0xFF, null, false),
        ]));

        // Binary monsters: 1 extends classic:skeleton (icon 1), 1 patches classic:ogre, 1 brand-new monster (icon 2).
        File.WriteAllBytes(Path.Combine(dsnDir, "MONST001.DAT"), FruaDatabaseParser.WriteMonsters(
        [
            new FruaMonsterRecord(1, "MONST001.DAT", "Crimson Skeleton", 6, 18, 1, 1, false, 35, 12, 2, true, 0x04, 1, [new(1, 6, 1, "slashes")], "skeleton", false),
            new FruaMonsterRecord(2, "MONST001.DAT", "Ogre", 4, 15, 4, 2, false, 150, 9, 3, false, 0x00, 0, [new(1, 10, 1, "crushes")], "ogre", true),
            new FruaMonsterRecord(3, "MONST001.DAT", "Obsidian Beetle", 5, 17, 2, 0, false, 65, 9, 1, false, 0x05, 2, [new(1, 6, 0, "bites")], null, false),
        ]));

        // Binary .TLB combat icons (2 EGA 16x16 sprites) and .DAX RLE VGA event picture.
        byte[] icon1 = FruaBinaryContainers.EncodeGraphicBlock(16, 16, 4, Enumerable.Repeat((byte)12, 256).ToArray(), transparentZero: true, kindHint: 1);
        byte[] icon2 = FruaBinaryContainers.EncodeGraphicBlock(16, 16, 4, Enumerable.Repeat((byte)14, 256).ToArray(), transparentZero: true, kindHint: 1);
        File.WriteAllBytes(Path.Combine(dsnDir, "CPIC.TLB"), FruaBinaryContainers.WriteTlb([new(1, icon1), new(2, icon2)]));

        byte[] pic1 = FruaBinaryContainers.EncodeGraphicBlock(24, 16, 8, Enumerable.Repeat((byte)9, 24 * 16).ToArray(), useRle: true, kindHint: 0);
        File.WriteAllBytes(Path.Combine(dsnDir, "BIGPIC.DAX"), FruaBinaryContainers.WriteDax([new(10, pic1)]));

        // 16x16 dungeon GEO001.DAT + 4x4 overland GEO002.DAT.
        List<FruaGeoCell> geo1Cells = [];
        for (int y = 0; y < 16; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                byte evt = (x, y) switch
                {
                    (1, 0) => 19, // Who Pays
                    (2, 0) => 11, // Vault
                    (2, 1) => 1,  // Combat (Crimson Skeleton)
                    (1, 1) => 13, // Question List hub
                    _ => 0,
                };
                geo1Cells.Add(new FruaGeoCell(
                    X: x,
                    Y: y,
                    NorthWall: y == 0 ? (byte)1 : (byte)0,
                    EastWall: x == 15 ? (byte)1 : (x == 3 && y == 0 ? (byte)12 : (byte)0), // locked door at (3,0) east
                    SouthWall: y == 15 ? (byte)1 : (x == 0 && y == 1 ? (byte)14 : (byte)0), // secret door at (0,1) south
                    WestWall: x == 0 ? (byte)1 : (byte)0,
                    EventIndex: evt,
                    Zone: x == 1 && y == 0 ? (byte)2 : (byte)0,
                    HasBackdrop: false,
                    Darkness: x == 2 && y == 0,
                    Antimagic: x == 3 && y == 1,
                    Spinner: x == 1 && y == 1,
                    OverlandTile: 0));
            }
        }

        File.WriteAllBytes(Path.Combine(dsnDir, "GEO001.DAT"),
            FruaGeoParser.Write(new FruaGeoLevel(1, "GEO001.DAT", "Keep Entrance", 16, 16, false, 0, 0, "east", geo1Cells)));

        List<FruaGeoCell> geo2Cells = [];
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                byte tile = y == 0 ? (byte)3 : (y == 1 ? (byte)1 : (y == 3 ? (byte)2 : (byte)0));
                geo2Cells.Add(new FruaGeoCell(x, y, 0, 0, 0, 0, 0, 0, false, false, false, false, tile));
            }
        }

        File.WriteAllBytes(Path.Combine(dsnDir, "GEO002.DAT"),
            FruaGeoParser.Write(new FruaGeoLevel(2, "GEO002.DAT", "Keep Wilds", 4, 4, true, 0, 1, "east", geo2Cells)));

        // String bank STRG001.DAT (1-based).
        File.WriteAllBytes(Path.Combine(dsnDir, "STRG001.DAT"), FruaEventParser.WriteStrings(
        [
            "A crimson skeleton blocks the passage!",   // 1
            "The keep gate opens before you.",          // 2
            "You make camp in the alcove.",             // 3
            "Welcome to the town square.",              // 4
            "Welcome to the tavern.",                   // 5
            "A minstrel shares a rumor.",               // 6
            "The temple acolyte greets you.",           // 7
            "Browse the armorer's wares.",              // 8
            "Train your skills here.",                  // 9
            "Your iron strongbox awaits.",              // 10
            "Do you press onward?",                     // 11
            "Choose a chamber service.",                // 12
            "Press a rune button.",                     // 13
            "Who tries the brass latch?",               // 14
            "Who pays the 10 gold gate toll?",          // 15
            "You gain battle wisdom.",                  // 16
            "Victory in Obsidian Keep!",                // 17
            "Shop",                                     // 18
            "Temple",                                   // 19
            "Camp",                                     // 20
            "Leave",                                    // 21
            "Custom FRUA utilities trigger.",           // 22
        ]));

        // All 28 FRUA event opcodes in LEVEL001.DAT!
        File.WriteAllBytes(Path.Combine(dsnDir, "LEVEL001.DAT"), FruaEventParser.WriteEvents(
        [
            new(1, 1, "LEVEL001.DAT", FruaEventType.Combat, true, 1, 0, 4, 0, 1, 1, 0, 0, [], []),
            new(1, 2, "LEVEL001.DAT", FruaEventType.TextStatement, false, 2, 10, 20, 0, 0, 0, 0, 0, [], []),
            new(1, 3, "LEVEL001.DAT", FruaEventType.Camp, false, 3, 0, 0, 0, 1, 25, 3, 0, [], []),
            new(1, 4, "LEVEL001.DAT", FruaEventType.GiveTreasure, false, 0, 0, 26, 0, 50, 3, 0, 60, [], []),
            new(1, 5, "LEVEL001.DAT", FruaEventType.SmallTown, false, 4, 0, 6, 0, 0, 0, 0, 0, [], []),
            new(1, 6, "LEVEL001.DAT", FruaEventType.Tavern, false, 5, 0, 7, 0, 0, 0, 0, 0, [], []),
            new(1, 7, "LEVEL001.DAT", FruaEventType.TavernTales, false, 6, 0, 0, 0, 0, 0, 0, 0, [], []),
            new(1, 8, "LEVEL001.DAT", FruaEventType.Temple, false, 7, 0, 0, 0, 15, 0, 0, 0, [], []),
            new(1, 9, "LEVEL001.DAT", FruaEventType.Shop, false, 8, 0, 0, 0, 1, 3, 0, 0, [], []),
            new(1, 10, "LEVEL001.DAT", FruaEventType.TrainingHall, false, 9, 0, 0, 0, 0, 0, 0, 0, [], []),
            new(1, 11, "LEVEL001.DAT", FruaEventType.Vault, false, 10, 0, 0, 0, 0, 0, 0, 0, [], []),
            new(1, 12, "LEVEL001.DAT", FruaEventType.QuestionYesNo, false, 11, 0, 27, 28, 0, 0, 0, 0, [], []),
            new(1, 13, "LEVEL001.DAT", FruaEventType.QuestionList, false, 12, 0, 0, 0, 0, 0, 0, 0, [9, 8, 3, 0, 0], [18, 19, 20, 21, 0]),
            new(1, 14, "LEVEL001.DAT", FruaEventType.QuestionButton, false, 13, 0, 0, 0, 0, 0, 0, 0, [18, 17, 0, 0, 0], [18, 21, 0, 0, 0]),
            new(1, 15, "LEVEL001.DAT", FruaEventType.Damage, false, 0, 0, 0, 0, 1, 4, 0, 0, [], []),
            new(1, 16, "LEVEL001.DAT", FruaEventType.Heal, false, 0, 0, 21, 0, 1, 6, 0, 0, [], []),
            new(1, 17, "LEVEL001.DAT", FruaEventType.TransferModule, false, 0, 0, 0, 0, 2, 0, 0, 0, [], []),
            new(1, 18, "LEVEL001.DAT", FruaEventType.WhoTries, false, 14, 0, 22, 15, 0, 0, 0, 0, [], []),
            new(1, 19, "LEVEL001.DAT", FruaEventType.WhoPays, false, 15, 0, 2, 5, 10, 0, 0, 0, [], []),
            new(1, 20, "LEVEL001.DAT", FruaEventType.QuestStage, false, 0, 0, 0, 0, 1, 2, 0, 0, [], []),
            new(1, 21, "LEVEL001.DAT", FruaEventType.LogicBlock, false, 0, 0, 12, 5, 1, 2, 0, 0, [], []),
            new(1, 22, "LEVEL001.DAT", FruaEventType.GiveItem, false, 0, 0, 23, 0, 3, 1, 0, 0, [], []),
            new(1, 23, "LEVEL001.DAT", FruaEventType.TakeItem, false, 0, 0, 24, 5, 3, 1, 0, 0, [], []),
            new(1, 24, "LEVEL001.DAT", FruaEventType.AddNpc, false, 0, 0, 25, 0, 1, 0, 0, 0, [], []),
            new(1, 25, "LEVEL001.DAT", FruaEventType.RemoveNpc, false, 0, 0, 16, 0, 1, 0, 0, 0, [], []),
            new(1, 26, "LEVEL001.DAT", FruaEventType.GainExperience, false, 16, 0, 0, 0, 100, 0, 0, 0, [], []),
            new(1, 27, "LEVEL001.DAT", FruaEventType.End, false, 17, 0, 0, 0, 0, 0, 0, 0, [], []),
            new(1, 28, "LEVEL001.DAT", FruaEventType.Utilities, false, 22, 0, 0, 0, 99, 0, 0, 0, [], []),
        ]));
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"rusty-tales-frua-{Guid.NewGuid():N}");

        public TempDirectory() => Directory.CreateDirectory(Root);

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            }
            catch
            {
                // Ignore temp cleanup races.
            }
        }
    }
}
