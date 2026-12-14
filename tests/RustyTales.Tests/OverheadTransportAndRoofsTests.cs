using System.IO.Compression;
using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;

namespace RustyTales.Tests;

/// <summary>
/// Acceptance tests for:
/// - #11713: Overhead party transport (mount/vehicle state, speed, terrain policy, indoor boarding refusal,
///   walkable-ground dismount check, sprite override, save/load, and static tactical passability).
/// - #11714: Overhead roof layer with enter-to-cutaway (two-building area, enter reveals only that building,
///   leave re-roofs, save/load preserves state, AreaMesh omits cut-away roof quads, witness/LOS unaffected).
/// </summary>
public sealed class OverheadTransportAndRoofsTests
{
    private static byte[] SolidPng(int width, int height, byte r, byte g, byte b)
    {
        using MemoryStream raw = new();
        for (int y = 0; y < height; y++)
        {
            raw.WriteByte(0);
            for (int x = 0; x < width; x++)
            {
                raw.Write([r, g, b, 255]);
            }
        }

        using MemoryStream compressed = new();
        using (ZLibStream zlib = new(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            raw.Position = 0;
            raw.CopyTo(zlib);
        }

        using MemoryStream png = new();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        WriteChunk(png, "IHDR", [
            (byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width,
            (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height,
            8, 6, 0, 0, 0,
        ]);
        WriteChunk(png, "IDAT", compressed.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream dst, string type, byte[] data)
    {
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        dst.Write([(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length]);
        dst.Write(typeBytes);
        dst.Write(data);
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in typeBytes.Concat(data))
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        crc ^= 0xFFFFFFFFu;
        dst.Write([(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc]);
    }

    private static void WriteArtAndRules(TempModules scratch)
    {
        scratch.Module("ov-rules", "ruleset");
        scratch.Write("ov-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "avatar", "name": "Avatar", "levels": [{ "xp": 0, "hp": "20" }] }
            ]
            """);

        string artDir = scratch.Module("ov-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "tiles.png"), SolidPng(128, 32, 90, 140, 80));
        File.WriteAllBytes(Path.Combine(artDir, "horse.png"), SolidPng(32, 32, 160, 110, 60));
        File.WriteAllBytes(Path.Combine(artDir, "carpet.png"), SolidPng(32, 32, 170, 50, 170));
        File.WriteAllBytes(Path.Combine(artDir, "npc.png"), SolidPng(32, 32, 200, 200, 60));
        scratch.Write("ov-art/assets.json", """
            [
              { "type": "asset", "id": "tile_sheet", "media": "sheet", "file": "tiles.png", "frame_size": [32, 32] },
              { "type": "asset", "id": "horse_fig", "media": "sheet", "file": "horse.png", "frame_size": [32, 32], "faces": "right", "height": 0.9 },
              { "type": "asset", "id": "carpet_fig", "media": "sheet", "file": "carpet.png", "frame_size": [32, 32], "faces": "right", "height": 0.9 },
              { "type": "asset", "id": "npc_fig", "media": "sheet", "file": "npc.png", "frame_size": [32, 32], "faces": "right", "height": 0.9 }
            ]
            """);
    }

    [Fact]
    public void OverheadTransport_HorseAndCarpet_SpeedTerrainIndoorDismountSaveAndTacticalPassability()
    {
        using TempModules scratch = new();
        WriteArtAndRules(scratch);

        string campDir = scratch.Module("transport-camp", "campaign");
        scratch.Write("transport-camp/module.json", """
            {
              "format": 1,
              "id": "transport-camp",
              "title": "Overhead Transport Acceptance Fixture",
              "kind": "campaign",
              "version": "0.1.0",
              "provenance": "Original test fixture.",
              "requires": [
                { "id": "ov-rules", "version": "^0.1.0" },
                { "id": "ov-art", "version": "^0.1.0" }
              ]
            }
            """);

        scratch.Write("transport-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Avatar",
                  "creation": "ov-rules:std",
                  "levels": [{ "class": "ov-rules:avatar", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "tileset",
                "id": "overworld_tiles",
                "name": "Overworld Tiles",
                "sheet": "ov-art:tile_sheet",
                "tiles": {
                  ".": { "name": "Grass", "passable": true, "tile": 0 },
                  "~": { "name": "Water", "passable": false, "tile": 1 },
                  "^": { "name": "Mountain", "passable": false, "blocks_sight": true, "tile": 2 },
                  "#": { "name": "Wall", "passable": false, "blocks_sight": true, "tile": 3 }
                }
              },
              {
                "type": "transport",
                "id": "horse",
                "name": "Horse",
                "sprite": "ov-art:horse_fig",
                "speed": 2,
                "terrain": "land",
                "allow_indoor": false
              },
              {
                "type": "transport",
                "id": "carpet",
                "name": "Magic Carpet",
                "sprite": "ov-art:carpet_fig",
                "speed": 2,
                "terrain": "all",
                "allow_indoor": false
              },
              {
                "type": "event",
                "id": "board_horse",
                "kind": "transport",
                "transport": "horse",
                "text": "You swing up into the horse's saddle."
              },
              {
                "type": "event",
                "id": "board_carpet",
                "kind": "transport",
                "transport": "carpet",
                "text": "The magic carpet rises beneath your feet."
              },
              {
                "type": "area",
                "id": "stables",
                "name": "Britannia Stables",
                "view": "overhead",
                "tilemap": {
                  "tileset": "overworld_tiles",
                  "layers": [
                    [
                      "###########",
                      "#.....~^..#",
                      "#.....~^..#",
                      "###########"
                    ]
                  ]
                },
                "objects": [
                  {
                    "id": "horse",
                    "name": "Horse",
                    "at": [1, 1],
                    "sprite": "ov-art:horse_fig",
                    "verbs": [
                      { "verb": "use", "event": "board_horse" }
                    ]
                  },
                  {
                    "id": "carpet",
                    "name": "Magic Carpet",
                    "at": [1, 2],
                    "sprite": "ov-art:carpet_fig",
                    "verbs": [
                      { "verb": "use", "event": "board_carpet" }
                    ]
                  }
                ],
                "entries": { "start": { "at": [1, 1], "facing": "east" } }
              },
              {
                "type": "area",
                "id": "tavern_hall",
                "name": "Wayfarer Inn",
                "view": "overhead",
                "indoor": true,
                "tilemap": {
                  "tileset": "overworld_tiles",
                  "layers": [
                    [
                      "#####",
                      "#...#",
                      "#####"
                    ]
                  ]
                },
                "objects": [
                  {
                    "id": "indoor_horse",
                    "name": "Horse",
                    "at": [1, 1],
                    "verbs": [
                      { "verb": "use", "event": "board_horse" }
                    ]
                  }
                ],
                "entries": { "start": { "at": [1, 1], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Transport Test",
                "start": { "area": "stables", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);

        using StringWriter validateOut = new();
        int exit = TalesCli.Run(["module", "validate", campDir], validateOut, scratch.Root);
        Assert.True(exit == TalesCli.Ok, $"validate failed:\n{validateOut}");

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        // 1. On foot: no transport sprite, moves 1 cell per step.
        Assert.Null(runner.State.Transport);
        Assert.Null(runner.Grid.ActivePartySprite());
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal((2, 1), (runner.State.X, runner.State.Y));
        runner.Execute("west", DeterministicRandom.Shared);
        Assert.Equal((1, 1), (runner.State.X, runner.State.Y));

        // 2. `use horse` runs board_horse event -> sets horse transport, mounted sprite, moves 2 cells per step!
        List<PlayFact> mountFacts = runner.Execute("use horse", DeterministicRandom.Shared);
        Assert.Contains(mountFacts.OfType<TextFact>(), f => f.Text.Contains("saddle"));
        Assert.Equal("transport-camp:horse", runner.State.Transport?.QualifiedId);
        Assert.Equal("ov-art:horse_fig", runner.Grid.ActivePartySprite()?.QualifiedId);

        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal((3, 1), (runner.State.X, runner.State.Y)); // 2 cells in 1 step!
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal((5, 1), (runner.State.X, runner.State.Y)); // stops cleanly before water at x=6!

        // Horse has terrain: "land" -> cannot cross water at [6,1].
        List<PlayFact> horseBlocked = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(horseBlocked, f => f is RefusedFact);
        Assert.Equal((5, 1), (runner.State.X, runner.State.Y));

        // Dismount on walkable grass succeeds and restores foot sprite & 1-cell speed.
        List<PlayFact> dismountHorse = runner.Execute("dismount", DeterministicRandom.Shared);
        Assert.DoesNotContain(dismountHorse, f => f is RefusedFact);
        Assert.Null(runner.State.Transport);
        Assert.Null(runner.Grid.ActivePartySprite());
        runner.Execute("west", DeterministicRandom.Shared);
        Assert.Equal((4, 1), (runner.State.X, runner.State.Y)); // back to 1 cell/step!

        // 3. Board Magic Carpet (terrain: "all", speed: 2) -> crosses water [6,2] and mountain [7,2]!
        (runner.State.X, runner.State.Y, runner.State.Facing) = (1, 2, Facing.East);
        runner.Execute("use carpet", DeterministicRandom.Shared);
        Assert.Equal("transport-camp:carpet", runner.State.Transport?.QualifiedId);
        Assert.Equal("ov-art:carpet_fig", runner.Grid.ActivePartySprite()?.QualifiedId);

        runner.Execute("east", DeterministicRandom.Shared); // 1 -> 3
        runner.Execute("east", DeterministicRandom.Shared); // 3 -> 5
        runner.Execute("east", DeterministicRandom.Shared); // 5 -> 7 (over water at 6 AND onto mountain at 7!)
        Assert.Equal((7, 2), (runner.State.X, runner.State.Y));

        // Dismounting over mountain [7,2] is refused!
        List<PlayFact> dismountMountain = runner.Execute("dismount", DeterministicRandom.Shared);
        Assert.Contains(dismountMountain, f => f is RefusedFact r && r.Reason.Contains("Mountain"));
        Assert.Equal("transport-camp:carpet", runner.State.Transport?.QualifiedId);

        // Save/load preserves transport, sprite, and position over mountain!
        string saved = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restoredState = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "transport.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        Assert.Equal("transport-camp:carpet", restoredState.Transport?.QualifiedId);
        Assert.Equal((7, 2), (restoredState.X, restoredState.Y));

        CampaignRunner restored = new(rules, restoredState);
        Assert.Equal("ov-art:carpet_fig", restored.Grid.ActivePartySprite()?.QualifiedId);

        // Static tactical combat passability is unchanged (water & mountain remain impassable in ResolvedTilemap).
        ResolvedTilemap tm = rules.AreaTilemaps[restored.State.Area];
        Assert.False(tm.IsPassable(6, 2)); // water
        Assert.False(tm.IsPassable(7, 2)); // mountain
        Assert.True(tm.IsPassable(8, 2));  // walkable shore

        // Fly onto walkable shore [9,2] (2 steps east from [7,2]) and dismount succeeds!
        restored.Execute("east", DeterministicRandom.Shared);
        Assert.Equal((9, 2), (restored.State.X, restored.State.Y));
        List<PlayFact> dismountShore = restored.Execute("dismount", DeterministicRandom.Shared);
        Assert.DoesNotContain(dismountShore, f => f is RefusedFact);
        Assert.Null(restored.State.Transport);

        // 4. Boarding an outdoor-only transport inside an indoor area is refused!
        Definition indoorArea = rules.Find(DefinitionTypes.Area, "transport-camp:tavern_hall", out _)!;
        restored.State.Area = indoorArea;
        (restored.State.X, restored.State.Y, restored.State.Facing) = (1, 1, Facing.East);
        List<PlayFact> indoorMount = restored.Execute("use horse", DeterministicRandom.Shared);
        Assert.Contains(indoorMount, f => f is RefusedFact r && r.Reason.Contains("indoors"));
        Assert.Null(restored.State.Transport);
    }

    [Fact]
    public void OverheadRoofCutaway_TwoBuildings_EnterLeavesSaveLoadMeshAndWitnessLosUnchanged()
    {
        using TempModules scratch = new();
        WriteArtAndRules(scratch);

        string campDir = scratch.Module("roof-camp", "campaign");
        scratch.Write("roof-camp/module.json", """
            {
              "format": 1,
              "id": "roof-camp",
              "title": "Overhead Roof Cutaway Acceptance Fixture",
              "kind": "campaign",
              "version": "0.1.0",
              "provenance": "Original test fixture.",
              "requires": [
                { "id": "ov-rules", "version": "^0.1.0" },
                { "id": "ov-art", "version": "^0.1.0" }
              ]
            }
            """);

        // Two 3x3 buildings side by side with doorways on the south wall:
        // Building A: rect [1, 1, 3, 3] (interior floor at [2,2], doorway at [2,3])
        // Building B: rect [5, 1, 3, 3] (interior floor at [6,2], doorway at [6,3])
        // Roof tile 'R' deliberately sets passable: false & blocks_sight: true in the tileset
        // to prove roof_layer is strictly visual-only and never blocks movement or witness/LOS!
        scratch.Write("roof-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Avatar",
                  "creation": "ov-rules:std",
                  "levels": [{ "class": "ov-rules:avatar", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "tileset",
                "id": "town_tiles",
                "name": "Town Tiles",
                "sheet": "ov-art:tile_sheet",
                "tiles": {
                  ".": { "name": "Cobble", "passable": true, "tile": 0 },
                  "#": { "name": "Stone Wall", "passable": false, "blocks_sight": true, "tile": 1 },
                  "R": { "name": "Shingle Roof", "passable": false, "blocks_sight": true, "tile": 2 }
                }
              },
              {
                "type": "event",
                "id": "guard_talk",
                "kind": "text",
                "text": "Keep the peace."
              },
              {
                "type": "area",
                "id": "village",
                "name": "Twin Houses",
                "view": "overhead",
                "lighting": { "los": true },
                "tilemap": {
                  "tileset": "town_tiles",
                  "roof_layer": 1,
                  "layers": [
                    [
                      ".........",
                      ".###.###.",
                      ".#.#.#.#.",
                      ".#.#.#.#.",
                      "........."
                    ],
                    [
                      "         ",
                      " RRR RRR ",
                      " RRR RRR ",
                      " RRR RRR ",
                      "         "
                    ]
                  ]
                },
                "roofs": [
                  { "id": "building_a", "rect": [1, 1, 3, 3] },
                  { "id": "building_b", "rect": [5, 1, 3, 3] }
                ],
                "actors": [
                  {
                    "id": "innkeeper",
                    "name": "Innkeeper",
                    "at": [2, 2],
                    "sprite": "ov-art:npc_fig",
                    "event": "guard_talk"
                  }
                ],
                "entries": { "start": { "at": [2, 4], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Roof Test",
                "start": { "area": "village", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);

        using StringWriter validateOut = new();
        int exit = TalesCli.Run(["module", "validate", campDir], validateOut, scratch.Root);
        Assert.True(exit == TalesCli.Ok, $"validate failed:\n{validateOut}");

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        Definition area = runner.State.Area;
        ResolvedTilemap tilemap = rules.AreaTilemaps[area];
        Definition sheet = tilemap.Tileset.Sheet;
        (int Width, int Height) sheetSize = rules.ImageSizes[sheet];

        // 1. Outside at [2,4]: both roofs visible, neither cut away.
        Assert.Empty(runner.Grid.ActiveCutawayRoofs(area));
        Assert.True(runner.Grid.IsRoofVisibleAt(area, 2, 2)); // Building A interior covered
        Assert.True(runner.Grid.IsRoofVisibleAt(area, 6, 2)); // Building B interior covered
        Assert.False(runner.Grid.IsRoofVisibleAt(area, 2, 4)); // Outside street has no roof tile

        // Roof layer is strictly visual-only: doorway [2,3] is passable and LOS from [2,4] to [2,2] through doorway is unobstructed!
        Assert.True(tilemap.IsPassable(2, 3));
        Assert.False(tilemap.TraitsAt(new RustyTales.Kernel.Grids.GridCell(2, 3)).BlocksSight);
        Assert.True(runner.Lighting.IsCellVisible(2, 2)); // Straight line through open doorway [2,3] unaffected by roof!

        AreaGeometry outsideMesh = AreaMesh.Tilemap(tilemap, sheet, sheetSize, hiddenRoofCells: runner.Grid.CutawayRoofCells(area));

        // 2. Step north into Building A's doorway [2,3] -> only Building A's roof cuts away; Building B stays roofed!
        List<PlayFact> enterFacts = runner.Execute("north", DeterministicRandom.Shared);
        Assert.DoesNotContain(enterFacts, f => f is RefusedFact);
        Assert.Equal((2, 3), (runner.State.X, runner.State.Y));
        Assert.Equal(["building_a"], runner.Grid.ActiveCutawayRoofs(area));
        Assert.False(runner.Grid.IsRoofVisibleAt(area, 2, 2)); // Building A revealed!
        Assert.False(runner.Grid.IsRoofVisibleAt(area, 2, 3)); // Party visible inside doorway!
        Assert.True(runner.Grid.IsRoofVisibleAt(area, 6, 2));  // Building B still roofed!

        // Mesh omits Building A's 9 roof quads (9 quads * 6 indices = 54 fewer indices) while keeping Building B's 9 roof quads.
        AreaGeometry insideAMesh = AreaMesh.Tilemap(tilemap, sheet, sheetSize, hiddenRoofCells: runner.Grid.CutawayRoofCells(area));
        Assert.Equal(outsideMesh.Indices.Length - (9 * 6), insideAMesh.Indices.Length);

        // 3. Save/load inside Building A preserves exact cutaway state!
        string saved = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restoredState = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "roof.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        CampaignRunner restored = new(rules, restoredState);
        Assert.Equal(["building_a"], restored.Grid.ActiveCutawayRoofs(area));
        Assert.False(restored.Grid.IsRoofVisibleAt(area, 2, 2));
        Assert.True(restored.Grid.IsRoofVisibleAt(area, 6, 2));

        // 4. Leaving Building A (step south back to [2,4]) re-renders Building A's roof!
        restored.Execute("south", DeterministicRandom.Shared);
        Assert.Equal((2, 4), (restored.State.X, restored.State.Y));
        Assert.Empty(restored.Grid.ActiveCutawayRoofs(area));
        Assert.True(restored.Grid.IsRoofVisibleAt(area, 2, 2));
        AreaGeometry afterLeaveMesh = AreaMesh.Tilemap(tilemap, sheet, sheetSize, hiddenRoofCells: restored.Grid.CutawayRoofCells(area));
        Assert.Equal(outsideMesh.Indices.Length, afterLeaveMesh.Indices.Length);
    }
}
