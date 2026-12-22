using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Authoring.Frua;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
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
        byte[] sample = [1, 2, 3, 7, 7, 7, 7, 7, 7, 4, 5, 9, 9, 9, 9, 0];
        byte[] compressed = FruaBinaryContainers.CompressDaxRle(sample);
        byte[] decompressed = FruaBinaryContainers.DecompressDaxRle(compressed, sample.Length);
        Assert.Equal(sample, decompressed);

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
    public void JoinsItemsDatClassRecordsWithItemDatInstancesUnderBaseClassic()
    {
        using TempDirectory temp = new();
        string dsnDir = Path.Combine(temp.Root, "ARMORY.DSN");
        string outDir = Path.Combine(temp.Root, "armory-out");
        Directory.CreateDirectory(dsnDir);

        // Assemble raw 16-byte ITEMS.DAT class table (5 classes, indices 0..4) directly from FRUA spec.
        byte[] itemsDat = new byte[5 * 16];
        // Class 0: Long Sword (slot=0 weapon, 1 hand, vsLarge=1d12+0, vsSmall=1d8+0, cutting=1, melee=0, classes=Fighter|Pal/Rgr)
        WriteRawItemClass(itemsDat, classIndex: 0, slot: 0, hands: 1, largeDice: 1, largeSides: 12, largeBonus: 0,
            rate: 2, protection: 0, cuttingOrBlunt: 1, melee: 0, smallDice: 1, smallSides: 8, smallBonus: 0, range: 1, classes: 0x48, weaponType: 4);
        // Class 1: Plate Mail (slot=2 armor, protection=185 => base AC 188-185 = 3, not weapon)
        WriteRawItemClass(itemsDat, classIndex: 1, slot: 2, hands: 0, largeDice: 0, largeSides: 0, largeBonus: 0,
            rate: 0, protection: 185, cuttingOrBlunt: 0, melee: 0, smallDice: 0, smallSides: 0, smallBonus: 0, range: 0, classes: 0x4A, weaponType: 0);
        // Class 2: Shield (slot=1 shield, protection=129 => AC bonus 129-128 = +1)
        WriteRawItemClass(itemsDat, classIndex: 2, slot: 1, hands: 1, largeDice: 0, largeSides: 0, largeBonus: 0,
            rate: 0, protection: 129, cuttingOrBlunt: 0, melee: 0, smallDice: 0, smallSides: 0, smallBonus: 0, range: 0, classes: 0x4A, weaponType: 0);
        // Class 3: Dagger override (slot=0 weapon, vsLarge=1d3+0, vsSmall=1d4+1, cutting=1)
        WriteRawItemClass(itemsDat, classIndex: 3, slot: 0, hands: 1, largeDice: 1, largeSides: 3, largeBonus: 0,
            rate: 2, protection: 0, cuttingOrBlunt: 1, melee: 0, smallDice: 1, smallSides: 4, smallBonus: 1, range: 2, classes: 0xFF, weaponType: 20);
        // Class 4: Potion (slot=10 non-weapon)
        WriteRawItemClass(itemsDat, classIndex: 4, slot: 10, hands: 0, largeDice: 0, largeSides: 0, largeBonus: 0,
            rate: 0, protection: 0, cuttingOrBlunt: 0, melee: 0, smallDice: 0, smallSides: 0, smallBonus: 0, range: 0, classes: 0xFF, weaponType: 0);
        File.WriteAllBytes(Path.Combine(dsnDir, "ITEMS.DAT"), itemsDat);

        // Assemble raw 18-byte ITEM.DAT instance table (8 records, IDs 1..8) referencing ITEMS.DAT classes.
        byte[] itemDat = new byte[8 * 18];
        // Item 1: "Long Sword +2" (class 0, name1=18 "Long Sword", name2=112 "+2", enc=70 => 7 lb, price=120 pp => 600 gp, bonus=+2, identifiedMask=2 hides "+2")
        WriteRawItemInstance(itemDat, slotIndex: 0, classIndex: 0, name1: 18, name2: 112, name3: 0,
            encumbranceCoins: 70, pricePp: 120, magicBonus: 2, secondaryCode: 0, ready: 0, identifiedMask: 2, cursed: false, bundleQty: 0, charges: 0, magicEffect: 0, specialCode: 0);
        // Item 2: "Plate Mail +1" (class 1, name1=36 "Plate", name2=47 "Mail", name3=111 "+1", enc=450 => 45 lb, price=200 pp => 1000 gp, bonus=+1)
        WriteRawItemInstance(itemDat, slotIndex: 1, classIndex: 1, name1: 36, name2: 47, name3: 111,
            encumbranceCoins: 450, pricePp: 200, magicBonus: 1, secondaryCode: 0, ready: 0, identifiedMask: 4, cursed: false, bundleQty: 0, charges: 0, magicEffect: 0, specialCode: 0);
        // Item 3: "Dagger" (class 3, exact match -> patches classic:dagger with cost=5 gp, weight=1 lb, 1d4+1 vs small)
        WriteRawItemInstance(itemDat, slotIndex: 2, classIndex: 3, name1: 4, name2: 0, name3: 0,
            encumbranceCoins: 10, pricePp: 1, magicBonus: 0, secondaryCode: 0, ready: 0, identifiedMask: 0, cursed: false, bundleQty: 0, charges: 0, magicEffect: 0, specialCode: 0);
        // Item 4: "Shield -2" cursed (class 2, bonus=-2, cursed=true => base +1 shield + (-2) cursed = -1 => AC delta +1!)
        WriteRawItemInstance(itemDat, slotIndex: 3, classIndex: 2, name1: 37, name2: 117, name3: 0,
            encumbranceCoins: 100, pricePp: 5, magicBonus: -2, secondaryCode: -2, ready: 0, identifiedMask: 2, cursed: true, bundleQty: 0, charges: 0, magicEffect: 0, specialCode: 0);
        // Item 5: "Potion of Healing" using authentic FRUA vocab codes 53 ("Potion"), 90 ("of"), 95 ("Healing")
        WriteRawItemInstance(itemDat, slotIndex: 4, classIndex: 4, name1: 53, name2: 90, name3: 95,
            encumbranceCoins: 5, pricePp: 50, magicBonus: 0, secondaryCode: 0, ready: 0, identifiedMask: 0, cursed: false, bundleQty: 0, charges: 3, magicEffect: 130, specialCode: 0);
        // Item 6: "Flail" (authentic FRUA vocab code 70)
        WriteRawItemInstance(itemDat, slotIndex: 5, classIndex: 0, name1: 70, name2: 0, name3: 0,
            encumbranceCoins: 150, pricePp: 3, magicBonus: 0, secondaryCode: 0, ready: 0, identifiedMask: 0, cursed: false, bundleQty: 0, charges: 0, magicEffect: 0, specialCode: 0);
        // Item 7: "Halberd" (authentic FRUA vocab code 71)
        WriteRawItemInstance(itemDat, slotIndex: 6, classIndex: 0, name1: 71, name2: 0, name3: 0,
            encumbranceCoins: 175, pricePp: 2, magicBonus: 0, secondaryCode: 0, ready: 0, identifiedMask: 0, cursed: false, bundleQty: 0, charges: 0, magicEffect: 0, specialCode: 0);
        // Item 8: "Potion of Giant Strength" (authentic FRUA vocab codes 53 "Potion", 90 "of", 80 "Giant Strength")
        WriteRawItemInstance(itemDat, slotIndex: 7, classIndex: 4, name1: 53, name2: 90, name3: 80,
            encumbranceCoins: 5, pricePp: 100, magicBonus: 0, secondaryCode: 0, ready: 0, identifiedMask: 0, cursed: false, bundleQty: 0, charges: 1, magicEffect: 0, specialCode: 0);
        File.WriteAllBytes(Path.Combine(dsnDir, "ITEM.DAT"), itemDat);

        // Minimal valid authentic 12,962-byte GEO001.DAT so the campaign loads cleanly.
        byte[] geo = BuildRawGeoContainer("Armory Cellar", width: 2, height: 2, wallSlots: [5, 0, 0], backdropSlots: [0, 0, 0, 0]);
        File.WriteAllBytes(Path.Combine(dsnDir, "GEO001.DAT"), geo);

        string repoModules = FindRepoModulesDir();
        FruaConversionReport report = FruaImporter.Import(new FruaImportOptions
        {
            SourceDirectory = dsnDir,
            OutputDirectory = outDir,
            ModuleId = "armory-test",
            BaseRuleset = "classic",
            SearchDirectories = [repoModules],
        });

        Assert.True(report.Valid, string.Join("\n", report.ValidationDiagnostics.Select(d => $"{d.Rule} {d.File} {d.JsonPath}: {d.Message}")));
        Assert.Equal(7, report.Counts.Items);
        Assert.Equal(4, report.Counts.ItemOverrides); // Long Sword +2 (extends), Plate Mail +1 (extends), Shield -2 (extends), Dagger (patch)

        // Verify exact joined values in items.json and patches.json.
        using JsonDocument itemsDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "modules", "armory-test-ext", "items.json")));
        JsonElement[] itemDefs = itemsDoc.RootElement.EnumerateArray().ToArray();

        JsonElement sword = itemDefs.Single(e => e.GetProperty("name").GetString() == "Long Sword +2");
        Assert.Equal("classic:long_sword", sword.GetProperty("extends").GetString());
        Assert.Equal("Long Sword", sword.GetProperty("unknown_name").GetString());
        Assert.Equal(600, sword.GetProperty("cost").GetInt32());
        Assert.Equal(7, sword.GetProperty("weight").GetDecimal());
        Assert.Equal("if target.size == 'large' then 1d12 + 2 else 1d8 + 2", sword.GetProperty("parameters").GetProperty("damage").GetString());
        Assert.Contains(sword.GetProperty("modifiers").EnumerateArray(), m => m.TryGetProperty("check", out _) && m.GetProperty("value").GetString() == "2");

        JsonElement plate = itemDefs.Single(e => e.GetProperty("name").GetString() == "Plate Mail +1");
        Assert.Equal("classic:plate_mail", plate.GetProperty("extends").GetString());
        Assert.Equal("Plate Mail", plate.GetProperty("unknown_name").GetString());
        Assert.Equal(1000, plate.GetProperty("cost").GetInt32());
        Assert.Equal(45, plate.GetProperty("weight").GetDecimal());
        Assert.Contains(plate.GetProperty("modifiers").EnumerateArray(), m => m.GetProperty("stat").GetString() == "ac" && m.GetProperty("value").GetString() == "-8");

        JsonElement cursedShield = itemDefs.Single(e => e.GetProperty("name").GetString() == "Shield -2");
        Assert.Equal("classic:shield", cursedShield.GetProperty("extends").GetString());
        Assert.True(cursedShield.GetProperty("cursed").GetBoolean());
        Assert.Equal(10, cursedShield.GetProperty("weight").GetDecimal());
        // Base shield (+1) + cursed (-2) = -1 total bonus => descending AC worsens by +1!
        Assert.Contains(cursedShield.GetProperty("modifiers").EnumerateArray(), m => m.GetProperty("stat").GetString() == "ac" && m.GetProperty("value").GetString() == "1");

        JsonElement potion = itemDefs.Single(e => e.GetProperty("name").GetString() == "Potion of Healing");
        Assert.Equal(250, potion.GetProperty("cost").GetInt32());
        Assert.Equal(0.5m, potion.GetProperty("weight").GetDecimal());
        Assert.Equal(3, potion.GetProperty("charges").GetInt32());
        Assert.Equal("2d4 + 2", potion.GetProperty("use").GetProperty("operations")[0].GetProperty("amount").GetString());

        Assert.Contains(itemDefs, e => e.GetProperty("name").GetString() == "Flail" && e.GetProperty("id").GetString() == "flail");
        Assert.Contains(itemDefs, e => e.GetProperty("name").GetString() == "Halberd" && e.GetProperty("id").GetString() == "halberd");
        JsonElement giantPotion = itemDefs.Single(e => e.GetProperty("name").GetString() == "Potion of Giant Strength");
        Assert.False(giantPotion.TryGetProperty("use", out _), "Potion of Giant Strength (vocab 53/90/80) must not be mislabeled or given healing.");

        // Also verify explicit VOCAB.TXT override and exact base matching for Flail (code 70) against a base ruleset with `flail`.
        string customSearchDir = Path.Combine(temp.Root, "custom-modules");
        string baseDir = Path.Combine(customSearchDir, "flailbase");
        Directory.CreateDirectory(baseDir);
        File.WriteAllText(Path.Combine(baseDir, "module.json"), """
            { "format": 1, "id": "flailbase", "kind": "ruleset", "version": "0.1.0", "title": "Flail Base", "requires": [], "provenance": "Test" }
            """);
        File.WriteAllText(Path.Combine(baseDir, "defs.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "check", "id": "attack", "name": "Attack", "roll": "1d20", "bonus": "self.str", "target": "10", "succeeds": "at-least" },
              { "type": "action", "id": "strike", "name": "Strike", "cost": { "action": 1 }, "target": "enemy", "parameters": ["damage"], "always": [{ "op": "damage", "to": "target", "amount": "use.damage" }] },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "10" }], "actions": [{ "action": "strike", "from_item": "weapon" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "3d6", "assignment": "in-order" },
              { "type": "resting", "id": "camp", "unit": "days", "restore": [{ "track": "hp", "amount": "1" }] },
              { "type": "combat", "id": "standard", "name": "Standard", "track": "hp", "defeated": "self.hp <= 0", "dead": "never", "initiative": "1d10", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "round_seconds": 6, "round_limit": 10, "budget": [{ "id": "action", "per_turn": 1 }] },
              { "type": "item", "id": "flail", "name": "Flail", "kind": "weapon", "cost": 8, "currency": "gp", "weight": 10, "parameters": { "damage": "1d6 + 1" } }
            ]
            """);
        File.WriteAllText(Path.Combine(dsnDir, "VOCAB.TXT"), "71=Poleaxe\n");
        string flailOutDir = Path.Combine(temp.Root, "flail-out");
        FruaConversionReport flailReport = FruaImporter.Import(new FruaImportOptions
        {
            SourceDirectory = dsnDir,
            OutputDirectory = flailOutDir,
            ModuleId = "flail-test",
            BaseRuleset = "flailbase",
            SearchDirectories = [customSearchDir],
        });
        Assert.True(flailReport.Valid, string.Join("\n", flailReport.ValidationDiagnostics.Select(d => $"{d.Rule}: {d.Message}")));
        using JsonDocument flailPatches = JsonDocument.Parse(File.ReadAllText(Path.Combine(flailOutDir, "modules", "flail-test-ext", "patches.json")));
        Assert.Contains(flailPatches.RootElement.EnumerateArray(), p => p.GetProperty("target").GetString() == "flailbase:flail");
        using JsonDocument flailItems = JsonDocument.Parse(File.ReadAllText(Path.Combine(flailOutDir, "modules", "flail-test-ext", "items.json")));
        Assert.Contains(flailItems.RootElement.EnumerateArray(), e => e.GetProperty("name").GetString() == "Poleaxe");

        using JsonDocument patchDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "modules", "armory-test-ext", "patches.json")));
        JsonElement daggerPatch = patchDoc.RootElement.EnumerateArray().Single(e => e.GetProperty("target").GetString() == "classic:dagger");
        Assert.Equal(5, daggerPatch.GetProperty("set").GetProperty("cost").GetInt32());
        Assert.Equal(1, daggerPatch.GetProperty("set").GetProperty("weight").GetDecimal());
        Assert.Equal("if target.size == 'large' then 1d3 else 1d4 + 1", daggerPatch.GetProperty("set").GetProperty("parameters").GetProperty("damage").GetString());
    }

    [Fact]
    public void ParsesAuthenticFruaGeoContainerWithAsymmetricWallsDoorsZonesEntries()
    {
        using TempDirectory temp = new();
        string dsnDir = Path.Combine(temp.Root, "CRYPT.DSN");
        string outDir = Path.Combine(temp.Root, "crypt-out");
        Directory.CreateDirectory(dsnDir);

        // Hand-built 12,962-byte FRUA GEO001.DAT (5×4, Brick wallset=5, Wood A=7, slot 3 unused=0).
        byte[] geo = BuildRawGeoContainer(
            moduleName: "Shadow Crypt",
            width: 5,
            height: 4,
            wallSlots: [5, 7, 0],
            backdropSlots: [1, 2, 3, 4],
            zoneNames: ["Entry Hall", "Sanctum", "Vault Wing"]);

        // Entry 1 (index 0): row=1, col=2, facing=2 (east)
        SetRawEntryPoint(geo, entryIndex: 0, row: 1, col: 2, facingCode: 2);
        // Entry 2 (index 1): row=3, col=0, facing=0 (north)
        SetRawEntryPoint(geo, entryIndex: 1, row: 3, col: 0, facingCode: 0);

        // Cell (1, 1) East = 0x00 (Open) while Cell (2, 1) West = 0xE1 (Blocked + wall1 slot 1) => asymmetric OneWayEast ('>')!
        SetRawMapCell(geo, width: 5, x: 1, y: 1, north: 0xE1, east: 0x00, south: 0xE1, west: 0xE1, eventCode: 0, backdropSlot: 0, zone: 0);
        // Cell (2, 1):
        //   North = 0x03 (Open blockage + wall1 slot 3 = Brick Door slot -> unlocked Door!)
        //   East  = 0x11 (Secret blockage -> Secret Door!)
        //   South = 0x23 (Locked blockage + slot 3 -> Locked Door!)
        //   West  = 0xE1 (Blocked -> asymmetric wall against (1,1) East=Open!)
        //   BackdropSlot = 2 (BackdropSlots[2] == 3), Zone = 1 ("Sanctum")
        SetRawMapCell(geo, width: 5, x: 2, y: 1, north: 0x03, east: 0x11, south: 0x23, west: 0xE1, eventCode: 0, backdropSlot: 2, zone: 1);
        // Cell (3, 1):
        //   North = 0x01 (Open blockage + wall1 slot 1 = Brick solid wall surface, NOT a door slot => Open illusionary wall!)
        //   East  = 0xE1 (Blocked solid wall)
        //   West  = 0x11 (matching Secret Door)
        SetRawMapCell(geo, width: 5, x: 3, y: 1, north: 0x01, east: 0xE1, south: 0x00, west: 0x11, eventCode: 0, backdropSlot: 1, zone: 2);
        // Cell (4, 1): West = 0xE1 (matching solid wall with (3,1) East)
        SetRawMapCell(geo, width: 5, x: 4, y: 1, north: 0x00, east: 0xE1, south: 0x00, west: 0xE1, eventCode: 0, backdropSlot: 0, zone: 0);
        // Cell (0, 1): North = 0x0D (Open + art slot 13 = wall3 sub-slot 3, but wall3 == 0 unassigned => Open, NOT a door!)
        SetRawMapCell(geo, width: 5, x: 0, y: 1, north: 0x0D, east: 0xE1, south: 0x00, west: 0xE1, eventCode: 0, backdropSlot: 0, zone: 0);

        File.WriteAllBytes(Path.Combine(dsnDir, "GEO001.DAT"), geo);

        // Verify direct parser extraction first.
        FruaGeoLevel parsed = FruaGeoParser.Parse(geo, 1, "GEO001.DAT");
        Assert.Equal("Shadow Crypt", parsed.Name);
        Assert.Equal((5, 4), (parsed.Width, parsed.Height));
        Assert.Equal(new byte[] { 5, 7, 0 }, parsed.WallSlots);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, parsed.BackdropSlots);
        Assert.Equal((2, 1, "east"), (parsed.EntryPoints[0].X, parsed.EntryPoints[0].Y, parsed.EntryPoints[0].Facing));
        Assert.Equal((0, 3, "north"), (parsed.EntryPoints[1].X, parsed.EntryPoints[1].Y, parsed.EntryPoints[1].Facing));

        FruaGeoCell cell21 = parsed.Cells.Single(c => c.X == 2 && c.Y == 1);
        Assert.Equal(2, cell21.BackdropSlot);
        Assert.Equal(1, cell21.Zone);
        Assert.Equal(FruaWallKind.Door, FruaWallSetMetadata.ClassifyWall(cell21.NorthWall, parsed.WallSlots).Kind);
        Assert.Equal(FruaWallKind.SecretDoor, FruaWallSetMetadata.ClassifyWall(cell21.EastWall, parsed.WallSlots).Kind);
        Assert.Equal(FruaWallKind.LockedDoor, FruaWallSetMetadata.ClassifyWall(cell21.SouthWall, parsed.WallSlots).Kind);
        Assert.Equal(FruaWallKind.Wall, FruaWallSetMetadata.ClassifyWall(cell21.WestWall, parsed.WallSlots).Kind);

        FruaGeoCell cell31 = parsed.Cells.Single(c => c.X == 3 && c.Y == 1);
        Assert.Equal(FruaWallKind.Open, FruaWallSetMetadata.ClassifyWall(cell31.NorthWall, parsed.WallSlots).Kind);
        FruaGeoCell cell01 = parsed.Cells.Single(c => c.X == 0 && c.Y == 1);
        Assert.Equal(FruaWallKind.Open, FruaWallSetMetadata.ClassifyWall(cell01.NorthWall, parsed.WallSlots).Kind);

        // Import and verify converted Tales AreaMap + doors + zones + backdrops + entries.
        string repoModules = FindRepoModulesDir();
        FruaConversionReport report = FruaImporter.Import(new FruaImportOptions
        {
            SourceDirectory = dsnDir,
            OutputDirectory = outDir,
            ModuleId = "shadow-crypt",
            BaseRuleset = "classic",
            SearchDirectories = [repoModules],
        });
        Assert.True(report.Valid, string.Join("\n", report.ValidationDiagnostics.Select(d => $"{d.Rule} {d.File} {d.JsonPath}: {d.Message}")));

        ModuleSet loaded = ModuleLoader.Load(Path.Combine(outDir, "modules", "shadow-crypt"), [Path.Combine(outDir, "modules"), repoModules]);
        Assert.True(loaded.IsValid);

        Definition area = loaded.Rules!.OfType(DefinitionTypes.Area).Single();
        string[] mapRows = area.Json.GetProperty("map").EnumerateArray().Select(e => e.GetString()!).ToArray();
        List<(int Row, int Column, string Message)> mapProblems = [];
        AreaMap map = AreaMap.Parse(mapRows, mapProblems)!;
        Assert.Empty(mapProblems);
        Assert.Equal((5, 4), (map.Width, map.Height));

        // Asymmetric wall: (1,1) -> (2,1) east is OneWayEast ('>'): passable going East, blocked going West!
        Assert.Equal(Edge.OneWayEast, map.EdgeOf(1, 1, Facing.East));
        Assert.True(map.CanStep(new(1, 1), new(2, 1)));
        Assert.False(map.CanStep(new(2, 1), new(1, 1)));

        // Wall-set metadata: (2,1) North is unlocked Door; (3,1) North (illusion wall) and (0,1) North (unassigned wallset) are Open!
        Assert.Equal(Edge.Door, map.EdgeOf(2, 1, Facing.North));
        Assert.Equal(Edge.Open, map.EdgeOf(3, 1, Facing.North));
        Assert.Equal(Edge.Open, map.EdgeOf(0, 1, Facing.North));

        // Secret door on (2,1) East, Locked door on (2,1) South, Solid wall on (3,1) East!
        Assert.Equal(Edge.Secret, map.EdgeOf(2, 1, Facing.East));
        Assert.Equal(Edge.Door, map.EdgeOf(2, 1, Facing.South));
        Assert.Equal(Edge.Wall, map.EdgeOf(3, 1, Facing.East));
        Assert.Contains(area.Json.GetProperty("doors").EnumerateArray(),
            d => d.GetProperty("at")[0].GetInt32() == 2 && d.GetProperty("at")[1].GetInt32() == 1 && d.GetProperty("facing").GetString() == "south");

        // Entries, zones, and backdrops preserved!
        JsonElement entries = area.Json.GetProperty("entries");
        Assert.Equal(2, entries.GetProperty("start").GetProperty("at")[0].GetInt32());
        Assert.Equal(1, entries.GetProperty("start").GetProperty("at")[1].GetInt32());
        Assert.Equal("east", entries.GetProperty("start").GetProperty("facing").GetString());
        Assert.Equal(0, entries.GetProperty("entry_2").GetProperty("at")[0].GetInt32());
        Assert.Equal(3, entries.GetProperty("entry_2").GetProperty("at")[1].GetInt32());
        Assert.Equal("north", entries.GetProperty("entry_2").GetProperty("facing").GetString());

        JsonElement cell21Json = area.Json.GetProperty("cells").EnumerateArray()
            .Single(c => c.GetProperty("at")[0].GetInt32() == 2 && c.GetProperty("at")[1].GetInt32() == 1);
        Assert.Equal("sanctum", cell21Json.GetProperty("zone").GetString());
        Assert.Equal("shadow-crypt-art:backdrop_3", cell21Json.GetProperty("backdrop").GetString());
    }

    [Fact]
    public void ClassifiesPerWallSetDoorSlotsAccuratelyInRawGeoFixtures()
    {
        // Direct metadata spot checks across distinct standard wall sets (Brick=5, Cave=6, Webs=4).
        Assert.Equal(FruaWallKind.Door, FruaWallSetMetadata.ClassifyWall(0x02, [5, 0, 0]).Kind); // Brick slot 2 = Door
        Assert.Equal(FruaWallKind.Door, FruaWallSetMetadata.ClassifyWall(0x05, [5, 0, 0]).Kind); // Brick slot 5 = Door
        Assert.Equal(FruaWallKind.Open, FruaWallSetMetadata.ClassifyWall(0x01, [5, 0, 0]).Kind); // Brick slot 1 = Wall (open blockage)
        Assert.Equal(FruaWallKind.Door, FruaWallSetMetadata.ClassifyWall(0x02, [6, 0, 0]).Kind); // Cave slot 2 = Door
        Assert.Equal(FruaWallKind.Open, FruaWallSetMetadata.ClassifyWall(0x03, [6, 0, 0]).Kind); // Cave slot 3 = Wall (NOT door!)
        Assert.Equal(FruaWallKind.Open, FruaWallSetMetadata.ClassifyWall(0x03, [4, 0, 0]).Kind); // Webs slot 3 = Wall (NOT door!)
        Assert.Equal(FruaWallKind.Door, FruaWallSetMetadata.ClassifyWall(0x05, [4, 0, 0]).Kind); // Webs slot 5 = Door

        using TempDirectory temp = new();
        string dsnDir = Path.Combine(temp.Root, "WALLSETS.DSN");
        string outDir = Path.Combine(temp.Root, "wallsets-out");
        Directory.CreateDirectory(dsnDir);

        // wallSlots: set1 = Brick (5 -> art 1..5), set2 = Cave (6 -> art 6..10), set3 = Webs (4 -> art 11..15).
        byte[] geo = BuildRawGeoContainer("Multi Set Hall", width: 3, height: 2, wallSlots: [5, 6, 4], backdropSlots: [0, 0, 0, 0]);
        // Cell (0, 0):
        //   North = 0x02 (Brick sub-slot 2 -> Door!)
        //   South = 0x07 (Cave sub-slot 2 -> Door!)
        SetRawMapCell(geo, 3, 0, 0, north: 0x02, east: 0x00, south: 0x07, west: 0xE1, eventCode: 0, backdropSlot: 0, zone: 0);
        // Cell (1, 0):
        //   North = 0x08 (Cave sub-slot 3 -> NOT a door -> Open!)
        //   South = 0x0D (Webs sub-slot 3 -> NOT a door -> Open!)
        SetRawMapCell(geo, 3, 1, 0, north: 0x08, east: 0x00, south: 0x0D, west: 0x00, eventCode: 0, backdropSlot: 0, zone: 0);
        // Cell (2, 0):
        //   North = 0x0F (Webs sub-slot 5 -> Door!)
        SetRawMapCell(geo, 3, 2, 0, north: 0x0F, east: 0xE1, south: 0x00, west: 0x00, eventCode: 0, backdropSlot: 0, zone: 0);
        File.WriteAllBytes(Path.Combine(dsnDir, "GEO001.DAT"), geo);

        string repoModules = FindRepoModulesDir();
        FruaConversionReport report = FruaImporter.Import(new FruaImportOptions
        {
            SourceDirectory = dsnDir,
            OutputDirectory = outDir,
            ModuleId = "wallsets-test",
            BaseRuleset = "classic",
            SearchDirectories = [repoModules],
        });
        Assert.True(report.Valid, string.Join("\n", report.ValidationDiagnostics.Select(d => $"{d.Rule}: {d.Message}")));

        ModuleSet loaded = ModuleLoader.Load(Path.Combine(outDir, "modules", "wallsets-test"), [Path.Combine(outDir, "modules"), repoModules]);
        Definition area = loaded.Rules!.OfType(DefinitionTypes.Area).Single();
        string[] mapRows = area.Json.GetProperty("map").EnumerateArray().Select(e => e.GetString()!).ToArray();
        List<(int Row, int Column, string Message)> mapProblems = [];
        AreaMap map = AreaMap.Parse(mapRows, mapProblems)!;
        Assert.Empty(mapProblems);

        Assert.Equal(Edge.Door, map.EdgeOf(0, 0, Facing.North)); // Brick slot 2
        Assert.Equal(Edge.Door, map.EdgeOf(0, 0, Facing.South)); // Cave slot 2
        Assert.Equal(Edge.Open, map.EdgeOf(1, 0, Facing.North)); // Cave slot 3 (non-door)
        Assert.Equal(Edge.Open, map.EdgeOf(1, 0, Facing.South)); // Webs slot 3 (non-door)
        Assert.Equal(Edge.Door, map.EdgeOf(2, 0, Facing.North)); // Webs slot 5
    }

    [Fact]
    public void PreservesEventLevelOnceAndChainConditionsOnAllEntryPaths()
    {
        using TempDirectory temp = new();
        string dsnDir = Path.Combine(temp.Root, "EVENTS.DSN");
        string outDir = Path.Combine(temp.Root, "events-out");
        Directory.CreateDirectory(dsnDir);

        // 5x1 corridor:
        //   (0,0) start facing east
        //   (1,0) Event 1: unconditional TextStatement with ChainTrigger=IfDoesNotHappen(4) -> Event 2 (GiveTreasure 20 pp = 100 gp)
        //   (2,0) Event 3: repeatable TextStatement chaining Always -> Event 4 (DoOnlyOnce GiveTreasure 10 pp = 50 gp)
        //   (3,0) Event 5: DoOnlyOnce + PartyHasSpecialItem(code 1) GiveTreasure 40 pp = 200 gp
        //   (4,0) Event 6: SpecialItem (give special code 1)
        byte[] geo = BuildRawGeoContainer("Chain Hall", width: 5, height: 1, wallSlots: [5, 0, 0], backdropSlots: [0, 0, 0, 0]);
        SetRawEntryPoint(geo, entryIndex: 0, row: 0, col: 0, facingCode: 2);
        SetRawMapCell(geo, 5, 0, 0, north: 0xE1, east: 0x00, south: 0xE1, west: 0xE1, eventCode: 0, backdropSlot: 0, zone: 0);
        SetRawMapCell(geo, 5, 1, 0, north: 0xE1, east: 0x00, south: 0xE1, west: 0x00, eventCode: 1, backdropSlot: 0, zone: 0);
        SetRawMapCell(geo, 5, 2, 0, north: 0xE1, east: 0x00, south: 0xE1, west: 0x00, eventCode: 3, backdropSlot: 0, zone: 0);
        SetRawMapCell(geo, 5, 3, 0, north: 0xE1, east: 0x00, south: 0xE1, west: 0x00, eventCode: 5, backdropSlot: 0, zone: 0);
        SetRawMapCell(geo, 5, 4, 0, north: 0xE1, east: 0xE1, south: 0xE1, west: 0x00, eventCode: 6, backdropSlot: 0, zone: 0);

        WriteRawPackedStrings(geo,
        [
            "UNCONDITIONAL SIGN.",
            "REPEATABLE SHRINE.",
        ]);

        // Event 1: unconditional TextStatement, byte[1] = 4 (ChainTrigger.IfDoesNotHappen), chain -> Event 2.
        byte[] ev1 = new byte[20];
        ev1[0] = 2; // TextStatement
        ev1[1] = 4; // ChainTrigger = IfDoesNotHappen (4), Condition = Always (0), DoOnlyOnce = false
        ev1[3] = 2; // Chain -> Event 2
        BinaryPrimitives.WriteUInt16LittleEndian(ev1.AsSpan(8, 2), 1);
        WriteRawEncrEvent(geo, 1, ev1);

        // Event 2: GiveTreasure 20 pp (= 100 gp) — must NOT run because Event 1 happened!
        byte[] ev2 = new byte[20];
        ev2[0] = 3; // GiveTreasure
        ev2[4] = 20;
        WriteRawEncrEvent(geo, 2, ev2);

        // Event 3: repeatable TextStatement chaining Always -> Event 4.
        byte[] ev3 = new byte[20];
        ev3[0] = 2; // TextStatement
        ev3[1] = 0; // Always, repeatable
        ev3[3] = 4; // Chain -> Event 4
        BinaryPrimitives.WriteUInt16LittleEndian(ev3.AsSpan(8, 2), 2);
        WriteRawEncrEvent(geo, 3, ev3);

        // Event 4: chained DoOnlyOnce GiveTreasure 10 pp (= 50 gp).
        byte[] ev4 = new byte[20];
        ev4[0] = 3; // GiveTreasure
        ev4[1] = 1; // DoOnlyOnce
        ev4[4] = 10;
        WriteRawEncrEvent(geo, 4, ev4);

        // Event 5: DoOnlyOnce + PartyHasSpecialItem(code=1) GiveTreasure 40 pp (= 200 gp).
        byte[] ev5 = new byte[20];
        ev5[0] = 3; // GiveTreasure
        ev5[1] = 1 | 8; // DoOnlyOnce (1) | PartyHasSpecialItem (8)
        ev5[2] = 1; // special item code 1
        ev5[4] = 40;
        WriteRawEncrEvent(geo, 5, ev5);

        // Event 6: SpecialItem (give code 1).
        byte[] ev6 = new byte[20];
        ev6[0] = 38; // SpecialItem
        ev6[7] = 0;  // give
        ev6[8] = 1;  // special item code 1
        WriteRawEncrEvent(geo, 6, ev6);

        File.WriteAllBytes(Path.Combine(dsnDir, "GEO001.DAT"), geo);

        string repoModules = FindRepoModulesDir();
        FruaConversionReport report = FruaImporter.Import(new FruaImportOptions
        {
            SourceDirectory = dsnDir,
            OutputDirectory = outDir,
            ModuleId = "events-control",
            BaseRuleset = "classic",
            SearchDirectories = [repoModules],
        });
        Assert.True(report.Valid, string.Join("\n", report.ValidationDiagnostics.Select(d => $"{d.Rule}: {d.Message}")));

        ModuleSet loaded = ModuleLoader.Load(Path.Combine(outDir, "modules", "events-control"), [Path.Combine(outDir, "modules"), repoModules]);
        Assert.True(loaded.IsValid);
        RuleSet rules = loaded.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 11);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        decimal startGold = state.Party.Sum(c => c.Balances.GetValueOrDefault("gold"));

        // 1. Step onto (1,0): unconditional Event 1 happens, so its IfDoesNotHappen chain to Event 2 must NOT award 100 gp!
        List<PlayFact> step1 = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(step1.OfType<TextFact>(), t => t.Text.Contains("UNCONDITIONAL SIGN."));
        Assert.Equal(startGold, state.Party.Sum(c => c.Balances.GetValueOrDefault("gold")));

        // 2. Step onto (2,0): Event 3 chains to once-only Event 4 -> awards 50 gp on first entry.
        List<PlayFact> step2First = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(step2First.OfType<TextFact>(), t => t.Text.Contains("REPEATABLE SHRINE."));
        Assert.Equal(startGold + 50, state.Party.Sum(c => c.Balances.GetValueOrDefault("gold")));

        // Step west to (1,0) and back east to (2,0): Event 3 repeats, but chained once-only Event 4 must NOT award again!
        runner.Execute("west", DeterministicRandom.Shared);
        List<PlayFact> step2Second = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(step2Second.OfType<TextFact>(), t => t.Text.Contains("REPEATABLE SHRINE."));
        Assert.Equal(startGold + 50, state.Party.Sum(c => c.Balances.GetValueOrDefault("gold")));

        // 3. Step onto (3,0) BEFORE having special item 1: gated once-only Event 5 does NOT fire and does NOT consume once.
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal(startGold + 50, state.Party.Sum(c => c.Balances.GetValueOrDefault("gold")));

        // Step onto (4,0): acquire special item 1.
        runner.Execute("east", DeterministicRandom.Shared);
        // Return west to (3,0): condition now holds, so gated once-only Event 5 fires and awards 200 gp!
        runner.Execute("west", DeterministicRandom.Shared);
        Assert.Equal(startGold + 250, state.Party.Sum(c => c.Balances.GetValueOrDefault("gold")));

        // Step east to (4,0) and back west to (3,0): once-only Event 5 is now consumed and must NOT award a second time!
        runner.Execute("east", DeterministicRandom.Shared);
        runner.Execute("west", DeterministicRandom.Shared);
        Assert.Equal(startGold + 250, state.Party.Sum(c => c.Balances.GetValueOrDefault("gold")));
    }

    [Fact]
    public void PreservesFacingConditionsFailureChainsAndMultiFacingMasksAtEventLevel()
    {
        using TempDirectory temp = new();
        string dsnDir = Path.Combine(temp.Root, "FACING.DSN");
        string outDir = Path.Combine(temp.Root, "facing-out");
        Directory.CreateDirectory(dsnDir);

        // 3x3 completely open interior grid so cells can be entered from any compass direction.
        //   (0,2) start facing east
        //   (1,2) Event 1 (TextStatement -> Always -> Event 2: FacingDirection(south=4) GiveTreasure 10 pp = 50 gp)
        //   (2,1) Event 3 (FacingDirection(north=1) | IfDoesNotHappen(4) GiveTreasure 20 pp = 100 gp -> fallback Event 4 TextStatement)
        //   (1,0) Event 5 (FacingDirection(north|east=3) GiveTreasure 6 pp = 30 gp)
        byte[] geo = BuildRawGeoContainer("Compass Vault", width: 3, height: 3, wallSlots: [5, 0, 0], backdropSlots: [0, 0, 0, 0]);
        SetRawEntryPoint(geo, entryIndex: 0, row: 2, col: 0, facingCode: 2);
        for (int y = 0; y < 3; y++)
        {
            for (int x = 0; x < 3; x++)
            {
                byte north = y == 0 ? (byte)0xE1 : (byte)0x00;
                byte south = y == 2 ? (byte)0xE1 : (byte)0x00;
                byte west = x == 0 ? (byte)0xE1 : (byte)0x00;
                byte east = x == 2 ? (byte)0xE1 : (byte)0x00;
                byte evCode = (x, y) switch
                {
                    (1, 2) => 1,
                    (2, 1) => 3,
                    (1, 0) => 5,
                    _ => 0,
                };
                SetRawMapCell(geo, 3, x, y, north, east, south, west, evCode, backdropSlot: 0, zone: 0);
            }
        }

        WriteRawPackedStrings(geo,
        [
            "CHAINED GATE.",
            "WRONG FACING FALLBACK.",
        ]);

        // Event 1: repeatable TextStatement chaining Always -> Event 2.
        byte[] ev1 = new byte[20];
        ev1[0] = 2; // TextStatement
        ev1[1] = 0; // Always
        ev1[3] = 2; // Chain -> Event 2
        BinaryPrimitives.WriteUInt16LittleEndian(ev1.AsSpan(8, 2), 1);
        WriteRawEncrEvent(geo, 1, ev1);

        // Event 2: chained FacingDirection (south=4) GiveTreasure 10 pp (= 50 gp).
        byte[] ev2 = new byte[20];
        ev2[0] = 3;    // GiveTreasure
        ev2[1] = 0x40; // Condition = FacingDirection
        ev2[2] = 4;    // south
        ev2[4] = 10;
        WriteRawEncrEvent(geo, 2, ev2);

        // Event 3: direct FacingDirection (north=1) + IfDoesNotHappen (4) GiveTreasure 20 pp (= 100 gp) -> Event 4 fallback.
        byte[] ev3 = new byte[20];
        ev3[0] = 3;    // GiveTreasure
        ev3[1] = 0x44; // FacingDirection (0x40) | IfDoesNotHappen (0x04)
        ev3[2] = 1;    // north
        ev3[3] = 4;    // Chain -> Event 4 on failure
        ev3[4] = 20;
        WriteRawEncrEvent(geo, 3, ev3);

        // Event 4: fallback TextStatement.
        byte[] ev4 = new byte[20];
        ev4[0] = 2; // TextStatement
        BinaryPrimitives.WriteUInt16LittleEndian(ev4.AsSpan(8, 2), 2);
        WriteRawEncrEvent(geo, 4, ev4);

        // Event 5: multi-facing mask (north|east = 3) GiveTreasure 6 pp (= 30 gp).
        byte[] ev5 = new byte[20];
        ev5[0] = 3;    // GiveTreasure
        ev5[1] = 0x40; // Condition = FacingDirection
        ev5[2] = 3;    // north (1) | east (2)
        ev5[4] = 6;
        WriteRawEncrEvent(geo, 5, ev5);

        File.WriteAllBytes(Path.Combine(dsnDir, "GEO001.DAT"), geo);

        string repoModules = FindRepoModulesDir();
        FruaConversionReport report = FruaImporter.Import(new FruaImportOptions
        {
            SourceDirectory = dsnDir,
            OutputDirectory = outDir,
            ModuleId = "facing-control",
            BaseRuleset = "classic",
            SearchDirectories = [repoModules],
        });
        Assert.True(report.Valid, string.Join("\n", report.ValidationDiagnostics.Select(d => $"{d.Rule}: {d.Message}")));

        ModuleSet loaded = ModuleLoader.Load(Path.Combine(outDir, "modules", "facing-control"), [Path.Combine(outDir, "modules"), repoModules]);
        Assert.True(loaded.IsValid);
        RuleSet rules = loaded.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 13);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        decimal startGold = state.Party.Sum(c => c.Balances.GetValueOrDefault("gold"));

        // 1. Chained wrong-facing entry: step east into (1,2) -> Event 1 text runs, chained south-only Event 2 does NOT award 50 gp.
        List<PlayFact> chainedWrong = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(chainedWrong.OfType<TextFact>(), t => t.Text.Contains("CHAINED GATE."));
        Assert.Equal(startGold, state.Party.Sum(c => c.Balances.GetValueOrDefault("gold")));

        // Approach (1,2) facing south: Event 1 chains to Event 2 and awards 50 gp!
        runner.Execute("north", DeterministicRandom.Shared); // (1,1) empty
        List<PlayFact> chainedRight = runner.Execute("south", DeterministicRandom.Shared); // (1,2) facing south
        Assert.Contains(chainedRight.OfType<TextFact>(), t => t.Text.Contains("CHAINED GATE."));
        Assert.Equal(startGold + 50, state.Party.Sum(c => c.Balances.GetValueOrDefault("gold")));

        // 2. Direct wrong-facing failure chain: enter (2,1) facing east -> Event 3 fails and MUST chain to fallback Event 4!
        runner.Execute("north", DeterministicRandom.Shared); // (1,1) empty
        List<PlayFact> directWrong = runner.Execute("east", DeterministicRandom.Shared); // (2,1) facing east
        Assert.Contains(directWrong.OfType<TextFact>(), t => t.Text.Contains("WRONG FACING FALLBACK."));
        Assert.Equal(startGold + 50, state.Party.Sum(c => c.Balances.GetValueOrDefault("gold")));

        // Approach (2,1) facing north: Event 3 succeeds (+100 gp) and does NOT run the IfDoesNotHappen fallback!
        runner.Execute("south", DeterministicRandom.Shared); // (2,2) empty
        List<PlayFact> directRight = runner.Execute("north", DeterministicRandom.Shared); // (2,1) facing north
        Assert.DoesNotContain(directRight.OfType<TextFact>(), t => t.Text.Contains("WRONG FACING FALLBACK."));
        Assert.Equal(startGold + 150, state.Party.Sum(c => c.Balances.GetValueOrDefault("gold")));

        // 3. Multi-facing mask (north|east = 3) at (1,0):
        //    - Entering facing west fails (0 gp).
        runner.Execute("north", DeterministicRandom.Shared); // (2,0) empty
        runner.Execute("west", DeterministicRandom.Shared);  // (1,0) facing west
        Assert.Equal(startGold + 150, state.Party.Sum(c => c.Balances.GetValueOrDefault("gold")));

        //    - Entering facing east succeeds (+30 gp).
        runner.Execute("west", DeterministicRandom.Shared);  // (0,0) empty
        runner.Execute("east", DeterministicRandom.Shared);  // (1,0) facing east
        Assert.Equal(startGold + 180, state.Party.Sum(c => c.Balances.GetValueOrDefault("gold")));

        //    - Entering facing north succeeds (+30 gp).
        runner.Execute("south", DeterministicRandom.Shared); // (1,1) empty
        runner.Execute("north", DeterministicRandom.Shared); // (1,0) facing north
        Assert.Equal(startGold + 210, state.Party.Sum(c => c.Balances.GetValueOrDefault("gold")));
    }

    [Fact]
    public void ExecutesEmbeddedEncrEventsAndPacked6BitStrgThroughCampaignRunner()
    {
        using TempDirectory temp = new();
        string dsnDir = Path.Combine(temp.Root, "CITADEL.DSN");
        string outDir = Path.Combine(temp.Root, "citadel-out");
        WriteAuthenticFruaDesign(dsnDir);

        string repoModules = FindRepoModulesDir();
        FruaConversionReport report = FruaImporter.Import(new FruaImportOptions
        {
            SourceDirectory = dsnDir,
            OutputDirectory = outDir,
            ModuleId = "iron-vault",
            BaseRuleset = "classic",
            SearchDirectories = [repoModules],
        });

        Assert.True(report.Valid, string.Join("\n", report.ValidationDiagnostics.Select(d => $"{d.Rule} {d.File} {d.JsonPath}: {d.Message}")));
        Assert.Empty(report.ValidationDiagnostics);
        Assert.DoesNotContain(report.GraphDiagnostics, d => d.StartsWith("[error]", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.Todos, t => t.Kind == "ckit-hack" && t.RecordName.Equals("DIFF.TBL", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.Todos, t => t.Kind == "unmapped-frua-event");

        ModuleSet loaded = ModuleLoader.Load(
            Path.Combine(outDir, "modules", "iron-vault"),
            [Path.Combine(outDir, "modules"), repoModules]);
        Assert.True(loaded.IsValid);
        Definition campaign = loaded.Rules!.OfType(DefinitionTypes.Campaign).Single();

        // === Playthrough 1: Take the YES branch (TextStatement -> QuestionYesNo -> GiveTreasure -> Vault -> Combat) ===
        CampaignState state1 = CampaignRunner.NewState(loaded.Rules, campaign, CampaignRunner.StartingParty(loaded.Rules, campaign)!, seed: 7);
        CampaignRunner runner1 = new(loaded.Rules, state1);
        decimal startGold = state1.Party[0].Balances["gold"];

        // Step east into (1,0): triggers embedded Event 1 (TextStatement, 2 packed STRG lines, chains to Event 2 QuestionYesNo).
        IReadOnlyList<PlayFact> step1 = runner1.Execute("forward", DeterministicRandom.Shared);
        Assert.Contains(step1.OfType<TextFact>(), t => t.Text.Contains("WELCOME TO THE CRYPT.", StringComparison.Ordinal));
        Assert.Contains(step1.OfType<TextFact>(), t => t.Text.Contains("GUARD DEMANDS A TOLL.", StringComparison.Ordinal));
        Assert.NotNull(state1.PendingMenu);
        Assert.Contains("ACCEPT THE GUARD'S OFFER?", state1.PendingMenu!.Json.GetProperty("text").GetString()!, StringComparison.Ordinal);

        // Choose option 1 ("Yes"): chains to Event 3 (GiveTreasure: 10 pp = 50 gp + Item 1 Long Sword +2) -> Event 5 (Vault).
        IReadOnlyList<PlayFact> yesFacts = runner1.Execute("choose 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(yesFacts, f => f is RefusedFact);
        Assert.Equal(startGold + 50m, state1.Party[0].Balances["gold"]);
        Assert.Contains(state1.Inventory.Copies, c => c.Item.Name == "Long Sword +2");
        Assert.NotNull(VaultDomain.StateOf(state1.Domains).Open);
        Assert.DoesNotContain(runner1.Execute("deposit-coin 25 gold", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal(25m, VaultDomain.StateOf(state1.Domains).Balances["gold"]);
        Assert.DoesNotContain(runner1.Execute("leave", DeterministicRandom.Shared), f => f is RefusedFact);

        // Step east into (2,0): triggers embedded Event 6 (Combat against Crypt Skeleton from 398-byte MONST001.DAT).
        IReadOnlyList<PlayFact> fight = runner1.Execute("forward", DeterministicRandom.Shared);
        Assert.DoesNotContain(fight, f => f is RefusedFact);
        Assert.Contains(fight.OfType<FightFact>(), f => f.Ending.Combatants.Any(c => c.Name.Contains("Crypt Skeleton", StringComparison.OrdinalIgnoreCase)));

        // Step east into (3,0): triggers embedded Event 7 (SpecialItem give key 0 -> chains to condition-gated Event 8!).
        IReadOnlyList<PlayFact> specialFacts = runner1.Execute("forward", DeterministicRandom.Shared);
        Assert.Contains(specialFacts.OfType<TextFact>(), t => t.Text.Contains("THE IRON KEY GLOWS.", StringComparison.Ordinal));

        // === Playthrough 2: Take the NO branch (TextStatement -> QuestionYesNo -> Damage opcode 4!) ===
        CampaignState state2 = CampaignRunner.NewState(loaded.Rules, campaign, CampaignRunner.StartingParty(loaded.Rules, campaign)!, seed: 7);
        CampaignRunner runner2 = new(loaded.Rules, state2);
        decimal? hpBefore = state2.Party[0].Tracks["hit_points"].Current;

        runner2.Execute("forward", DeterministicRandom.Shared);
        Assert.NotNull(state2.PendingMenu);
        IReadOnlyList<PlayFact> noFacts = runner2.Execute("choose 2", DeterministicRandom.Shared);
        Assert.DoesNotContain(noFacts, f => f is RefusedFact);
        Assert.True(state2.Party[0].Tracks["hit_points"].Current < hpBefore, "FRUA opcode 4 (Damage) should deal HP damage on the NO branch.");
    }

    [Fact]
    public void CliImportFruaCommandOutputsJsonAndExitsZero()
    {
        using TempDirectory temp = new();
        string dsnDir = Path.Combine(temp.Root, "CLI.DSN");
        string outDir = Path.Combine(temp.Root, "cli-frua-out");
        WriteAuthenticFruaDesign(dsnDir);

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
        Assert.Equal(1, doc.RootElement.GetProperty("counts").GetProperty("ckitHacks").GetInt32());
    }

    // =========================================================================
    // Independent raw binary FRUA builders assembled directly from the
    // documented FRUA byte layouts (NOT calling FruaGeoParser / FruaDatabaseParser).
    // =========================================================================

    private static void WriteAuthenticFruaDesign(string dsnDir)
    {
        Directory.CreateDirectory(dsnDir);

        // Authentic 388-byte GAME001.DAT header: title at [0..31], start area at [48], start entry at [49].
        byte[] game001 = new byte[388];
        Encoding.ASCII.GetBytes("Iron Vault").CopyTo(game001, 0);
        game001[48] = 1; // GEO001.DAT
        game001[49] = 1; // entry 1
        File.WriteAllBytes(Path.Combine(dsnDir, "GAME001.DAT"), game001);

        // Synthetic DIFF.TBL to test CKIT.EXE hack TODO detection.
        File.WriteAllBytes(Path.Combine(dsnDir, "DIFF.TBL"), [0x01, 0x02, 0x03, 0x04]);

        // Authentic 16-byte ITEMS.DAT + 18-byte ITEM.DAT (Item 1 = Long Sword +2).
        byte[] itemsDat = new byte[16];
        WriteRawItemClass(itemsDat, 0, slot: 0, hands: 1, largeDice: 1, largeSides: 12, largeBonus: 0,
            rate: 2, protection: 0, cuttingOrBlunt: 1, melee: 0, smallDice: 1, smallSides: 8, smallBonus: 0, range: 1, classes: 0x48, weaponType: 4);
        File.WriteAllBytes(Path.Combine(dsnDir, "ITEMS.DAT"), itemsDat);

        byte[] itemDat = new byte[18];
        WriteRawItemInstance(itemDat, 0, classIndex: 0, name1: 18, name2: 112, name3: 0,
            encumbranceCoins: 70, pricePp: 120, magicBonus: 2, secondaryCode: 0, ready: 0, identifiedMask: 2, cursed: false, bundleQty: 0, charges: 0, magicEffect: 0, specialCode: 0);
        File.WriteAllBytes(Path.Combine(dsnDir, "ITEM.DAT"), itemDat);

        // Authentic 398-byte MONST001.DAT ("Crypt Skeleton", undead=1, AC=8 => 60-8=52, THAC0=20 => 60-20=40, HP=4, XP=35, icon=1, 1d4+0).
        byte[] monst = new byte[398];
        BinaryPrimitives.WriteUInt16LittleEndian(monst.AsSpan(84, 2), 35);
        monst[90] = 1; // Skeleton undead
        Encoding.ASCII.GetBytes("Crypt Skeleton").CopyTo(monst, 96);
        monst[127] = 40; // 60 - 20 THAC0
        monst[129] = 4;  // maxHp
        monst[130] = 2;  // medium
        monst[136] = 12; // move
        monst[137] = 1;  // level
        monst[171] = 2;  // 1 attack/round
        monst[173] = 1;  // 1d4
        monst[175] = 4;
        monst[179] = 52; // 60 - 8 AC
        monst[188] = 1;  // icon 1
        File.WriteAllBytes(Path.Combine(dsnDir, "MONST001.DAT"), monst);

        // Authentic 12,962-byte GEO001.DAT with embedded MAP, ENCR (20-byte events), and STRG (6-bit packed strings).
        byte[] geo = BuildRawGeoContainer("Vault Entrance", width: 4, height: 2, wallSlots: [5, 0, 0], backdropSlots: [1, 0, 0, 0]);
        SetRawEntryPoint(geo, entryIndex: 0, row: 0, col: 0, facingCode: 2); // (0,0) facing east

        // Open east-west corridor on row 0: (0,0) -> (1,0) -> (2,0) -> (3,0).
        SetRawMapCell(geo, 4, 0, 0, north: 0xE1, east: 0x00, south: 0xE1, west: 0xE1, eventCode: 0, backdropSlot: 0, zone: 0);
        SetRawMapCell(geo, 4, 1, 0, north: 0xE1, east: 0x00, south: 0xE1, west: 0x00, eventCode: 1, backdropSlot: 0, zone: 0);
        SetRawMapCell(geo, 4, 2, 0, north: 0xE1, east: 0x00, south: 0xE1, west: 0x00, eventCode: 6, backdropSlot: 0, zone: 0);
        SetRawMapCell(geo, 4, 3, 0, north: 0xE1, east: 0xE1, south: 0xE1, west: 0x00, eventCode: 7, backdropSlot: 0, zone: 0);
        // Row 1 cell (0,1) hooks unmapped Sounds event #9.
        SetRawMapCell(geo, 4, 0, 1, north: 0xE1, east: 0xE1, south: 0xE1, west: 0xE1, eventCode: 9, backdropSlot: 0, zone: 0);

        // Embedded 6-bit packed STRG strings (1-based IDs 1..6):
        WriteRawPackedStrings(geo,
        [
            "WELCOME TO THE CRYPT.",       // 1
            "GUARD DEMANDS A TOLL.",       // 2
            "ACCEPT THE GUARD'S OFFER?",   // 3
            "A DART TRAP FIRES!",          // 4
            "DEPOSIT YOUR SPOILS.",        // 5
            "THE IRON KEY GLOWS.",         // 6
        ]);

        // Event 1: Opcode 2 (TextStatement), once=true (0x01), auto-chain -> Event 2, lines 1 & 2.
        byte[] ev1 = new byte[20];
        ev1[0] = 2;  // TextStatement
        ev1[1] = 1;  // DoOnlyOnce
        ev1[3] = 2;  // Chain -> Event 2
        BinaryPrimitives.WriteUInt16LittleEndian(ev1.AsSpan(8, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(ev1.AsSpan(10, 2), 2);
        WriteRawEncrEvent(geo, eventIndex1Based: 1, ev1);

        // Event 2: Opcode 36 (QuestionYesNo), text=3, Yes -> Event 3, No -> Event 4.
        byte[] ev2 = new byte[20];
        ev2[0] = 36; // QuestionYesNo
        BinaryPrimitives.WriteUInt16LittleEndian(ev2.AsSpan(4, 2), 3);
        ev2[8] = 3;  // Yes -> Event 3 (GiveTreasure)
        ev2[9] = 4;  // No  -> Event 4 (Damage)
        WriteRawEncrEvent(geo, eventIndex1Based: 2, ev2);

        // Event 3: Opcode 3 (GiveTreasure), 10 pp (= 50 gp) + Item 1, chain -> Event 5 (Vault).
        byte[] ev3 = new byte[20];
        ev3[0] = 3;  // GiveTreasure (real FRUA opcode 3!)
        ev3[3] = 5;  // Chain -> Event 5
        ev3[4] = 10; // 10 platinum (24-bit LE)
        ev3[12] = 1; // Item 1 (Long Sword +2)
        WriteRawEncrEvent(geo, eventIndex1Based: 3, ev3);

        // Event 4: Opcode 4 (Damage), text=4, 1 attack, 1d4+1 damage!
        byte[] ev4 = new byte[20];
        ev4[0] = 4;  // Damage (real FRUA opcode 4!)
        BinaryPrimitives.WriteUInt16LittleEndian(ev4.AsSpan(4, 2), 4);
        ev4[8] = 1;  // 1 attack
        ev4[9] = 1;  // 1 die
        ev4[10] = 4; // d4
        ev4[11] = 1; // +1 bonus
        WriteRawEncrEvent(geo, eventIndex1Based: 4, ev4);

        // Event 5: Opcode 24 (Vault), text=5.
        byte[] ev5 = new byte[20];
        ev5[0] = 24; // Vault
        BinaryPrimitives.WriteUInt16LittleEndian(ev5.AsSpan(4, 2), 5);
        WriteRawEncrEvent(geo, eventIndex1Based: 5, ev5);

        // Event 6: Opcode 1 (Combat), 1× Monster 1 (Crimson Skeleton).
        byte[] ev6 = new byte[20];
        ev6[0] = 1;  // Combat
        ev6[8] = 1;  // count = 1
        ev6[9] = 1;  // monsterId = 1
        WriteRawEncrEvent(geo, eventIndex1Based: 6, ev6);

        // Event 7: Opcode 38 (SpecialItem: give special key 0), chains to condition-gated Event 8.
        byte[] ev7 = new byte[20];
        ev7[0] = 38; // SpecialItem
        ev7[3] = 8;  // Chain -> Event 8
        ev7[7] = 0;  // give (bit 2 clear)
        ev7[8] = 0;  // special key 0
        WriteRawEncrEvent(geo, eventIndex1Based: 7, ev7);

        // Event 8: Opcode 2 (TextStatement), ConditionType=8 (PartyHasSpecialItem) param=0, text=6.
        byte[] ev8 = new byte[20];
        ev8[0] = 2;  // TextStatement
        ev8[1] = 8;  // Condition: PartyHasSpecialItem (bit3 = 8)
        ev8[2] = 0;  // special key 0
        BinaryPrimitives.WriteUInt16LittleEndian(ev8.AsSpan(8, 2), 6);
        WriteRawEncrEvent(geo, eventIndex1Based: 8, ev8);

        // Event 9: Opcode 17 (Sounds) — unmapped FRUA opcode, emits TODO.
        byte[] ev9 = new byte[20];
        ev9[0] = 17; // Sounds
        WriteRawEncrEvent(geo, eventIndex1Based: 9, ev9);

        File.WriteAllBytes(Path.Combine(dsnDir, "GEO001.DAT"), geo);
    }

    private static void WriteRawItemClass(
        byte[] buffer,
        int classIndex,
        byte slot,
        byte hands,
        byte largeDice,
        byte largeSides,
        sbyte largeBonus,
        byte rate,
        byte protection,
        byte cuttingOrBlunt,
        byte melee,
        byte smallDice,
        byte smallSides,
        sbyte smallBonus,
        byte range,
        byte classes,
        byte weaponType)
    {
        int o = classIndex * 16;
        buffer[o + 0] = slot;
        buffer[o + 1] = hands;
        buffer[o + 2] = largeDice;
        buffer[o + 3] = largeSides;
        buffer[o + 4] = unchecked((byte)largeBonus);
        buffer[o + 5] = rate;
        buffer[o + 6] = protection;
        buffer[o + 7] = cuttingOrBlunt;
        buffer[o + 8] = melee;
        buffer[o + 9] = smallDice;
        buffer[o + 10] = smallSides;
        buffer[o + 11] = unchecked((byte)smallBonus);
        buffer[o + 12] = range;
        buffer[o + 13] = classes;
        buffer[o + 14] = weaponType;
        buffer[o + 15] = 0;
    }

    private static void WriteRawItemInstance(
        byte[] buffer,
        int slotIndex,
        byte classIndex,
        byte name1,
        byte name2,
        byte name3,
        ushort encumbranceCoins,
        ushort pricePp,
        sbyte magicBonus,
        sbyte secondaryCode,
        byte ready,
        byte identifiedMask,
        bool cursed,
        byte bundleQty,
        byte charges,
        byte magicEffect,
        byte specialCode)
    {
        int o = slotIndex * 18;
        buffer[o + 0] = classIndex;
        buffer[o + 1] = name3;
        buffer[o + 2] = name2;
        buffer[o + 3] = name1;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(o + 4, 2), encumbranceCoins);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(o + 6, 2), pricePp);
        buffer[o + 8] = unchecked((byte)magicBonus);
        buffer[o + 9] = unchecked((byte)secondaryCode);
        buffer[o + 10] = ready;
        buffer[o + 11] = identifiedMask;
        buffer[o + 12] = (byte)(cursed ? 1 : 0);
        buffer[o + 13] = bundleQty;
        buffer[o + 14] = charges;
        buffer[o + 15] = magicEffect;
        buffer[o + 16] = specialCode;
        buffer[o + 17] = 0;
    }

    /// <summary>Builds a raw 12,962-byte FRUA GEO container directly from the documented container offsets.</summary>
    private static byte[] BuildRawGeoContainer(
        string moduleName,
        byte width,
        byte height,
        byte[] wallSlots,
        byte[] backdropSlots,
        string[]? zoneNames = null)
    {
        byte[] buf = new byte[12962];

        // FORM (12954) -> AMOD (12946) -> HDR  (290)
        Encoding.ASCII.GetBytes("FORM").CopyTo(buf, 0);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), 12954);
        Encoding.ASCII.GetBytes("AMOD").CopyTo(buf, 8);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(12, 4), 12946);
        Encoding.ASCII.GetBytes("HDR ").CopyTo(buf, 16);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(20, 4), 290);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(24, 2), 106); // version 106

        buf[26] = height;
        buf[27] = width;
        for (int i = 0; i < 3 && i < wallSlots.Length; i++) buf[28 + i] = wallSlots[i];
        buf[31] = 0; // allow area view
        for (int i = 0; i < 4 && i < backdropSlots.Length; i++) buf[32 + i] = backdropSlots[i];

        byte[] nameBytes = Encoding.ASCII.GetBytes(moduleName);
        nameBytes.AsSpan(0, Math.Min(15, nameBytes.Length)).CopyTo(buf.AsSpan(142, 16));

        if (zoneNames is not null)
        {
            for (int z = 0; z < Math.Min(8, zoneNames.Length); z++)
            {
                byte[] zb = Encoding.ASCII.GetBytes(zoneNames[z]);
                zb.AsSpan(0, Math.Min(15, zb.Length)).CopyTo(buf.AsSpan(158 + z * 16, 16));
            }
        }

        // MAP section at 314 (header 8 bytes + 3456 bytes payload at 322)
        Encoding.ASCII.GetBytes("MAP ").CopyTo(buf, 314);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(318, 4), 3456);

        // ENCR section at 3778 (header 8 bytes + 2000 bytes payload at 3786)
        Encoding.ASCII.GetBytes("ENCR").CopyTo(buf, 3778);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(3782, 4), 2000);

        // STRG section at 5786 (header 8 bytes + 7168 bytes payload at 5794)
        Encoding.ASCII.GetBytes("STRG").CopyTo(buf, 5786);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(5790, 4), 7168);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(5794, 2), 6762);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(5796, 2), 0xFFFF);

        return buf;
    }

    private static void SetRawEntryPoint(byte[] geo, int entryIndex, byte row, byte col, byte facingCode)
    {
        int off = 38 + entryIndex * 4;
        geo[off] = row;
        geo[off + 1] = col;
        geo[off + 2] = facingCode;
        geo[off + 3] = 0;
    }

    private static void SetRawMapCell(byte[] geo, int width, int x, int y, byte north, byte east, byte south, byte west, byte eventCode, byte backdropSlot, byte zone)
    {
        int off = 322 + (y * width + x) * 6;
        geo[off + 0] = north;
        geo[off + 1] = east;
        geo[off + 2] = south;
        geo[off + 3] = west;
        geo[off + 4] = eventCode;
        geo[off + 5] = (byte)(((zone & 0x07) << 2) | (backdropSlot & 0x03));
    }

    private static void WriteRawEncrEvent(byte[] geo, int eventIndex1Based, byte[] event20Bytes)
    {
        event20Bytes.CopyTo(geo, 3786 + (eventIndex1Based - 1) * 20);
    }

    /// <summary>Encodes uppercase strings into FRUA's 6-bit MSB-first packed STRG section (offsets 5800 &amp; 6200).</summary>
    private static void WriteRawPackedStrings(byte[] geo, IReadOnlyList<string> strings)
    {
        int bodyPos = 6200;
        for (int i = 0; i < strings.Count; i++)
        {
            byte[] packed = PackSixBitAscii(strings[i]);
            geo[5800 + i] = (byte)packed.Length;
            packed.CopyTo(geo, bodyPos);
            bodyPos += packed.Length;
        }

        BinaryPrimitives.WriteUInt16LittleEndian(geo.AsSpan(5798, 2), (ushort)(bodyPos - 6200));
    }

    private static byte[] PackSixBitAscii(string text)
    {
        string upper = text.ToUpperInvariant();
        List<int> codes = new(upper.Length + 1);
        foreach (char ch in upper)
        {
            int c = ch;
            if (c >= 65 && c <= 95) codes.Add(c - 64);
            else if (c >= 32 && c <= 63) codes.Add(c);
            else codes.Add(32);
        }

        codes.Add(0); // terminator
        int totalBits = codes.Count * 6;
        byte[] output = new byte[(totalBits + 7) / 8];
        int bitPos = 0;
        foreach (int code in codes)
        {
            for (int b = 5; b >= 0; b--)
            {
                if (((code >> b) & 1) != 0)
                {
                    output[bitPos / 8] |= (byte)(1 << (7 - (bitPos % 8)));
                }

                bitPos++;
            }
        }

        return output;
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"rusty-tales-frua-{Guid.NewGuid():N}");

        public TempDirectory() => Directory.CreateDirectory(Root);

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }
}
