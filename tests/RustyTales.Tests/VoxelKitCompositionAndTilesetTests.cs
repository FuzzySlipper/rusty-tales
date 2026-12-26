using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Generation;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Scene;

namespace RustyTales.Tests;

/// <summary>Composable voxel_kit theme sets, surface_set extends, and grid-built voxel_tileset mode (#12815).</summary>
public sealed class VoxelKitCompositionAndTilesetTests
{
    private static readonly string[] MinimalRuleset =
    [
        """
        [
          { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
          { "type": "currency", "id": "coin", "name": "Coin" },
          { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
          { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
          { "type": "class", "id": "delver", "name": "Delver", "actions": [], "levels": [{ "xp": 0, "hp": "30" }] }
        ]
        """,
    ];

    private static void WriteBaseRules(TempModules scratch)
    {
        scratch.Module("theme-rules", "ruleset");
        scratch.Write("theme-rules/ruleset.json", MinimalRuleset[0]);
    }

    private static void WriteCommonArt(TempModules scratch)
    {
        string common = scratch.Module("common-art", "assets");
        File.WriteAllBytes(Path.Combine(common, "steel.png"), TestFiles.SolidPng(16, 16, 120, 125, 130));
        File.WriteAllBytes(Path.Combine(common, "floor.png"), TestFiles.SolidPng(16, 16, 90, 90, 95));
        File.WriteAllBytes(Path.Combine(common, "lamp.png"), TestFiles.SolidPng(16, 16, 250, 240, 200));
        scratch.Write("common-art/art.json", """
            [
              { "type": "asset", "id": "steel_tex", "media": "image", "file": "steel.png" },
              { "type": "asset", "id": "floor_tex", "media": "image", "file": "floor.png" },
              { "type": "asset", "id": "lamp_tex", "media": "image", "file": "lamp.png" },
              {
                "type": "surface_set",
                "id": "common_surfaces",
                "reliefs": {
                  "plate": { "picture": ["####", "#..#", "#..#", "####"], "border": 1, "wear": 0.1 }
                },
                "surfaces": {
                  "steel": { "texture": "steel_tex", "relief": "plate" },
                  "floor": { "texture": "floor_tex" },
                  "lamp": { "texture": "lamp_tex", "glow": "#ffeecc" }
                }
              },
              {
                "type": "voxel_kit",
                "id": "common_kit",
                "name": "Common Kit",
                "surfaces": "common_surfaces",
                "resolution": 8,
                "materials": { "trim": "steel" },
                "pieces": {
                  "plinth": { "rows": ["K"], "legend": { "K": [{ "from": 0, "to": 1, "surface": "trim" }] } },
                  "post": { "rows": ["P"], "legend": { "P": [{ "from": 0, "to": 1, "surface": "trim" }] }, "repeat": { "rows": [0, 0] } },
                  "ashlar": {
                    "rows": [" -", "--"],
                    "legend": { "-": [{ "from": 0, "to": 1 }] },
                    "repeat": { "columns": [0, 0], "rows": [0, 0] }
                  },
                  "ceil_lamp": {
                    "rows": [
                      "        ",
                      "        ",
                      "        ",
                      "   LL   ",
                      "   LL   ",
                      "        ",
                      "        ",
                      "        "
                    ],
                    "legend": { "L": [{ "from": 0, "to": 1, "surface": "lamp" }] },
                    "light": { "at": [3, 3], "color": "#fff2cc", "intensity": 3, "range": 5 }
                  }
                },
                "styles": {
                  "base_hall": {
                    "bands": [{ "id": "plinth", "piece": "plinth", "at": 0 }],
                    "post": "post",
                    "panels": [{ "piece": "ashlar" }]
                  }
                }
              }
            ]
            """);
    }

    private static void WriteThemeArtModules(TempModules scratch)
    {
        WriteCommonArt(scratch);

        string foundry = scratch.Manifest("foundry-art", """
            {
              "format": 1, "id": "foundry-art", "kind": "assets", "version": "0.1.0", "title": "Foundry Art", "provenance": "Test fixture.",
              "requires": [{ "id": "common-art", "version": "^0.1.0" }]
            }
            """);
        File.WriteAllBytes(Path.Combine(foundry, "iron.png"), TestFiles.SolidPng(16, 16, 130, 80, 60));
        scratch.Write("foundry-art/art.json", """
            [
              { "type": "asset", "id": "iron_tex", "media": "image", "file": "iron.png" },
              {
                "type": "surface_set",
                "id": "foundry_surfaces",
                "extends": "common-art:common_surfaces",
                "surfaces": {
                  "iron": { "texture": "iron_tex", "relief": "plate" }
                }
              },
              {
                "type": "voxel_kit",
                "id": "foundry_kit",
                "name": "Foundry Kit",
                "extends": "common-art:common_kit",
                "surfaces": "foundry_surfaces",
                "pieces": {
                  "girder": { "rows": ["G"], "legend": { "G": [{ "from": 0, "to": 1, "surface": "iron" }] }, "repeat": { "rows": [0, 0] } }
                },
                "styles": {
                  "foundry_hall": {
                    "bands": [{ "id": "plinth", "piece": "plinth", "at": 0 }],
                    "bay": 2,
                    "rib": "girder",
                    "panels": [{ "piece": "ashlar" }]
                  },
                  "foundry_pillar": {
                    "edge": "girder"
                  }
                },
                "themes": {
                  "foundry": {
                    "name": "Foundry",
                    "tags": ["industrial"],
                    "surfaces": { "walls": "iron", "floors": "floor" },
                    "roles": { "hall": "foundry_hall", "pillar": "foundry_pillar" }
                  }
                }
              }
            ]
            """);

        string lab = scratch.Manifest("lab-art", """
            {
              "format": 1, "id": "lab-art", "kind": "assets", "version": "0.1.0", "title": "Lab Art", "provenance": "Test fixture.",
              "requires": [{ "id": "common-art", "version": "^0.1.0" }]
            }
            """);
        File.WriteAllBytes(Path.Combine(lab, "tile.png"), TestFiles.SolidPng(16, 16, 210, 220, 230));
        scratch.Write("lab-art/art.json", """
            [
              { "type": "asset", "id": "tile_tex", "media": "image", "file": "tile.png" },
              {
                "type": "surface_set",
                "id": "lab_surfaces",
                "extends": "common-art:common_surfaces",
                "surfaces": {
                  "lab_wall": { "texture": "tile_tex", "relief": "plate" }
                }
              },
              {
                "type": "voxel_kit",
                "id": "lab_kit",
                "name": "Science Lab Kit",
                "extends": "common-art:common_kit",
                "surfaces": "lab_surfaces",
                "pieces": {
                  "conduit": { "rows": ["=="], "legend": { "=": [{ "from": 0, "to": 1, "surface": "lab_wall" }] } }
                },
                "styles": {
                  "lab_hall": {
                    "bands": [{ "id": "conduit", "piece": "conduit", "at": 5 }],
                    "post": "post",
                    "panels": [{ "piece": "ashlar" }]
                  },
                  "lab_atrium": {
                    "bands": [{ "id": "plinth", "piece": "plinth", "at": 0 }, { "id": "conduit", "piece": "conduit", "at": 6 }],
                    "post": "post"
                  }
                },
                "themes": {
                  "science_lab": {
                    "name": "Science Lab",
                    "tags": ["lab", "tech"],
                    "surfaces": { "walls": "lab_wall", "floors": "floor" },
                    "roles": { "hall": "lab_hall", "atrium": "lab_atrium" }
                  }
                }
              }
            ]
            """);
    }

    [Fact]
    public void MultiThemeAreaComposesSeparateKitsAndSurfacesViaExtendsAndKitsList()
    {
        using TempModules scratch = new();
        WriteBaseRules(scratch);
        WriteThemeArtModules(scratch);

        string camp = scratch.Manifest("multi-camp", """
            {
              "format": 1, "id": "multi-camp", "kind": "campaign", "version": "0.1.0", "title": "Multi Theme", "provenance": "Test fixture.",
              "requires": [
                { "id": "theme-rules", "version": "^0.1.0" },
                { "id": "foundry-art", "version": "^0.1.0" },
                { "id": "lab-art", "version": "^0.1.0" }
              ]
            }
            """);
        scratch.Write("multi-camp/all.json", """
            [
              {
                "type": "surface_set",
                "id": "combined_surfaces",
                "extends": ["foundry-art:foundry_surfaces", "lab-art:lab_surfaces"]
              },
              {
                "type": "area",
                "id": "complex",
                "name": "Complex",
                "renderer": "voxels",
                "voxels": {
                  "surfaces": "combined_surfaces",
                  "kits": ["foundry-art:foundry_kit", "lab-art:lab_kit"],
                  "theme": "foundry",
                  "resolution": 8,
                  "ceiling": 10,
                  "wall_thickness": 1,
                  "profiles": {
                    "L": { "theme": "science_lab" },
                    "A": { "theme": "science_lab", "role": "atrium", "ceiling": 14 }
                  },
                  "cells": [
                    "....LLAA"
                  ]
                },
                "map": [
                  "+--+--+--+--+--+--+--+--+",
                  "|                       |",
                  "+--+--+--+--+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "character", "id": "hero", "name": "Ada", "vitals": { "tracks": { "hp": { "current": 30, "max": 30 } } }, "stats": { "str": 12 },
                "progression": { "creation": "theme-rules:std", "levels": [{ "class": "theme-rules:delver", "gain": 30 }], "experience": 0 }
              },
              {
                "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"], "start": { "area": "complex", "entry": "start" }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(camp, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));

        Definition area = set.Rules!.OfType(DefinitionTypes.Area).Single();
        AreaMap map = AreaMap.Parse(["+--+--+--+--+--+--+--+--+", "|                       |", "+--+--+--+--+--+--+--+--+"], [])!;
        AreaVoxels voxels = AreaVoxels.Read(set.Rules, area, map.Width, map.Height);

        Assert.True(voxels.HasKit);
        Assert.Equal("iron", voxels.At(0, 0).WallSurface);
        Assert.Equal("foundry_hall", voxels.At(0, 0).Style);
        Assert.Equal("lab_wall", voxels.At(4, 0).WallSurface);
        Assert.Equal("lab_hall", voxels.At(4, 0).Style);
        Assert.Equal("lab_wall", voxels.At(6, 0).WallSurface);
        Assert.Equal("lab_atrium", voxels.At(6, 0).Style);
        Assert.Equal(14, voxels.At(6, 0).Ceiling);

        VoxelDressing dressing = VoxelDressing.Read(set.Rules, area)!;
        Assert.Contains(dressing.Laid, laid => laid.Piece.Id == "girder");
        Assert.Contains(dressing.Laid, laid => laid.Piece.Id == "conduit");

        // Verify inherited relief works on combined surface_set
        Definition combinedSurfaces = VoxelAreaResolver.SurfaceSetOf(set.Rules, area)!;
        Assert.NotNull(SurfaceRelief.Of(combinedSurfaces.Json, combinedSurfaces.Json.GetProperty("surfaces").GetProperty("iron")));
        Assert.NotNull(SurfaceRelief.Of(combinedSurfaces.Json, combinedSurfaces.Json.GetProperty("surfaces").GetProperty("lab_wall")));
    }

    [Fact]
    public void ProceduralGeneratorResolvesPerRoomThemesFromFragmentTags()
    {
        using TempModules scratch = new();
        WriteBaseRules(scratch);
        WriteThemeArtModules(scratch);

        string camp = scratch.Manifest("gen-camp", """
            {
              "format": 1, "id": "gen-camp", "kind": "campaign", "version": "0.1.0", "title": "Gen Multi Theme", "provenance": "Test fixture.",
              "requires": [
                { "id": "theme-rules", "version": "^0.1.0" },
                { "id": "foundry-art", "version": "^0.1.0" },
                { "id": "lab-art", "version": "^0.1.0" }
              ]
            }
            """);
        scratch.Write("gen-camp/all.json", """
            [
              {
                "type": "surface_set",
                "id": "combined_surfaces",
                "extends": ["foundry-art:foundry_surfaces", "lab-art:lab_surfaces"]
              },
              {
                "type": "fragment",
                "id": "foundry_start",
                "role": "start",
                "tags": ["foundry"],
                "rows": [
                  "#####",
                  "#...#",
                  "#.E.#",
                  "#...#",
                  "#####"
                ],
                "legend": { "#": "rock", ".": "floor", "E": "floor" },
                "features": { "E": "entry" },
                "ports": [{ "edge": "east", "offset": 2, "width": 1 }]
              },
              {
                "type": "fragment",
                "id": "lab_wing",
                "role": "exit",
                "tags": ["science_lab"],
                "rows": [
                  "#####",
                  "#...#",
                  "#.X.#",
                  "#...#",
                  "#####"
                ],
                "legend": { "#": "rock", ".": "floor", "X": "floor" },
                "features": { "X": "exit" },
                "ports": [{ "edge": "west", "offset": 2, "width": 1 }]
              },
              {
                "type": "generator",
                "id": "themed_sector",
                "size": [14, 9],
                "terrain": {
                  "rock": { "glyph": "#", "solid": true },
                  "floor": { "glyph": "." }
                },
                "layers": [
                  {
                    "id": "rooms",
                    "step": "assemble_blocks",
                    "mode": "snap",
                    "count": "2",
                    "rotate": false,
                    "origin": [1, 2],
                    "floor": "floor",
                    "wall": "rock",
                    "fragments": [
                      { "fragment": "foundry_start", "role": "start" },
                      { "fragment": "lab_wing", "role": "exit", "min": 1, "max": 1 }
                    ]
                  }
                ],
                "emit": {
                  "view": "first_person",
                  "area": {
                    "name": "Themed Sector",
                    "renderer": "voxels",
                    "voxels": {
                      "surfaces": "combined_surfaces",
                      "kits": ["foundry-art:foundry_kit", "lab-art:lab_kit"],
                      "theme": "foundry",
                      "resolution": 8,
                      "ceiling": 10,
                      "wall_thickness": 1
                    }
                  },
                  "voxels": {
                    "auto_tag_themes": true
                  },
                  "entries": { "start": "entry" }
                }
              },
              {
                "type": "area",
                "id": "sector_1",
                "name": "Sector 1",
                "generate": { "generator": "themed_sector", "seed": 42 }
              },
              {
                "type": "character", "id": "hero", "name": "Ada", "vitals": { "tracks": { "hp": { "current": 30, "max": 30 } } }, "stats": { "str": 12 },
                "progression": { "creation": "theme-rules:std", "levels": [{ "class": "theme-rules:delver", "gain": 30 }], "experience": 0 }
              },
              {
                "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"], "start": { "area": "sector_1", "entry": "start" }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(camp, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));

        Definition area = set.Rules!.OfType(DefinitionTypes.Area).Single();
        AreaMap map = AutoTiler.MapOf(set.Rules, area);
        AreaVoxels voxels = AreaVoxels.Read(set.Rules, area, map.Width, map.Height);

        // Start block is foundry, snapped east wing is science_lab!
        bool hasFoundry = false;
        bool hasLab = false;
        for (int y = 0; y < map.Height; y++)
        {
            for (int x = 0; x < map.Width; x++)
            {
                VoxelProfile p = voxels.At(x, y);
                if (p.Shape != VoxelShape.Open)
                {
                    continue;
                }

                if (p.Style == "foundry_hall") hasFoundry = true;
                if (p.Style == "lab_hall") hasLab = true;
            }
        }

        Assert.True(hasFoundry, "Expected generated area to contain foundry_hall cells from foundry tag.");
        Assert.True(hasLab, "Expected generated area to contain lab_hall cells from science_lab tag.");
    }

    [Fact]
    public void CompactGridBuiltVoxelTilesetAutoPopulatesDungeonWallsLampsAndBiomeOverrides()
    {
        using TempModules scratch = new();
        WriteBaseRules(scratch);
        WriteThemeArtModules(scratch);

        string camp = scratch.Manifest("blobber-camp", """
            {
              "format": 1, "id": "blobber-camp", "kind": "campaign", "version": "0.1.0", "title": "Blobber", "provenance": "Test fixture.",
              "requires": [
                { "id": "theme-rules", "version": "^0.1.0" },
                { "id": "foundry-art", "version": "^0.1.0" },
                { "id": "lab-art", "version": "^0.1.0" }
              ]
            }
            """);
        scratch.Write("blobber-camp/all.json", """
            [
              {
                "type": "surface_set",
                "id": "dungeon_surfaces",
                "extends": ["foundry-art:foundry_surfaces", "lab-art:lab_surfaces"]
              },
              {
                "type": "voxel_tileset",
                "id": "iron_dungeon",
                "name": "Iron Dungeon",
                "kit": "foundry-art:foundry_kit",
                "surface_set": "dungeon_surfaces",
                "tags": ["dungeon", "industrial"],
                "resolution": 8,
                "cell_size": 3,
                "height": 3.0,
                "door_motion": "slide",
                "surfaces": { "wall": "iron", "floor": "floor", "ceiling": "steel", "door": "steel", "jamb": "iron" },
                "wall": "ashlar",
                "base": "plinth",
                "corner": "post",
                "pillar": "girder",
                "bay": 2,
                "lamp": { "piece": "ceil_lamp", "every": 2 }
              },
              {
                "type": "voxel_tileset",
                "id": "lab_alcove",
                "name": "Lab Alcove",
                "surface_set": "dungeon_surfaces",
                "surfaces": { "wall": "lab_wall", "floor": "floor", "ceiling": "lab_wall" }
              },
              {
                "type": "area",
                "id": "level_1",
                "name": "Level 1",
                "renderer": "voxels",
                "voxels": {
                  "tileset": "iron_dungeon",
                  "tilesets": { "L": "lab_alcove" },
                  "cells": [
                    "..L",
                    "..."
                  ]
                },
                "map": [
                  "+--+--+--+",
                  "|     D  |",
                  "+  +  +  +",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "character", "id": "hero", "name": "Ada", "vitals": { "tracks": { "hp": { "current": 30, "max": 30 } } }, "stats": { "str": 12 },
                "progression": { "creation": "theme-rules:std", "levels": [{ "class": "theme-rules:delver", "gain": 30 }], "experience": 0 }
              },
              {
                "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"], "start": { "area": "level_1", "entry": "start" }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(camp, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));

        Definition area = set.Rules!.OfType(DefinitionTypes.Area).Single();
        AreaMap map = AutoTiler.MapOf(set.Rules, area);
        AreaVoxels voxels = AreaVoxels.Read(set.Rules, area, map.Width, map.Height);

        Assert.Equal("blobber-camp:dungeon_surfaces", voxels.Surfaces);
        Assert.Equal("slide", voxels.DoorMotion);
        Assert.Equal("iron", voxels.At(0, 0).WallSurface);
        Assert.Equal("lab_wall", voxels.At(2, 0).WallSurface);
        Assert.Equal("iron", voxels.DefaultJambSurface);

        VoxelDressing dressing = VoxelDressing.Read(set.Rules, area)!;
        Assert.Contains(dressing.Laid, laid => laid.Piece.Id == "plinth");
        Assert.Contains(dressing.Laid, laid => laid.Piece.Id == "ashlar");
        Assert.Contains(dressing.Laid, laid => laid.Piece.Id == "ceil_lamp");
        Assert.NotEmpty(dressing.Lamps);

        // Verify full headless campaign run + lighting works with tileset-only area (zero explicit voxels.surfaces/walls/floors)
        Definition campaign = set.Rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 3));
        runner.Begin(DeterministicRandom.Shared);
        Assert.NotEmpty(VoxelKitDomain.LightsOf(runner, area));

        // Verify VoxelArchitecture builds solid geometry cleanly
        List<string> slots = [""];
        VoxelField field = VoxelArchitecture.BuildField(voxels, map, map, sky: false, null, block =>
        {
            int idx = slots.IndexOf(block.Sides);
            if (idx < 0) { idx = slots.Count; slots.Add(block.Sides); }
            return (uint)idx;
        }, dressing, null);
        Assert.Contains("iron", slots);
        Assert.Contains("lab_wall", slots);
        Assert.Contains("lamp", slots);
    }

    [Fact]
    public void ValidatorRejectsMismatchedKitResolutionAndInvalidTilesetPieces()
    {
        using TempModules scratch = new();
        WriteBaseRules(scratch);
        WriteCommonArt(scratch);

        string badRes = scratch.Manifest("bad-res", """
            {
              "format": 1, "id": "bad-res", "kind": "campaign", "version": "0.1.0", "title": "Bad Res", "provenance": "Test fixture.",
              "requires": [
                { "id": "theme-rules", "version": "^0.1.0" },
                { "id": "common-art", "version": "^0.1.0" }
              ]
            }
            """);
        scratch.Write("bad-res/all.json", """
            [
              {
                "type": "voxel_kit",
                "id": "wrong_res",
                "name": "Wrong Res",
                "extends": "common-art:common_kit",
                "resolution": 16
              }
            ]
            """);
        ModuleSet resSet = ModuleLoader.Load(badRes, [scratch.Root]);
        Assert.False(resSet.IsValid);
        Assert.Contains(resSet.Diagnostics, d => d.Rule == "voxel_kit.resolution");

        string badTs = scratch.Manifest("bad-ts", """
            {
              "format": 1, "id": "bad-ts", "kind": "campaign", "version": "0.1.0", "title": "Bad Tilesets", "provenance": "Test fixture.",
              "requires": [
                { "id": "theme-rules", "version": "^0.1.0" },
                { "id": "common-art", "version": "^0.1.0" }
              ]
            }
            """);
        scratch.Write("bad-ts/all.json", """
            [
              {
                "type": "voxel_tileset",
                "id": "no_kit_piece",
                "name": "No Kit",
                "surface_set": "common-art:common_surfaces",
                "wall": "ashlar"
              },
              {
                "type": "voxel_tileset",
                "id": "missing_piece",
                "name": "Missing Piece",
                "kit": "common-art:common_kit",
                "wall": "nonexistent"
              }
            ]
            """);

        ModuleSet tsSet = ModuleLoader.Load(badTs, [scratch.Root]);
        Assert.False(tsSet.IsValid);
        Assert.Contains(tsSet.Diagnostics, d => d.Message.Contains("require \"kit\"", StringComparison.Ordinal));
        Assert.Contains(tsSet.Diagnostics, d => d.Message.Contains("'nonexistent' is not a piece", StringComparison.Ordinal));
    }

    [Fact]
    public void ReviewRegressions_ThemeSwitchRole_ZoneDoorDefaults_DoorHeightScaling_AndFindOpenCells()
    {
        using TempModules scratch = new();
        WriteBaseRules(scratch);
        WriteThemeArtModules(scratch);

        string camp = scratch.Manifest("rev-camp", """
            {
              "format": 1, "id": "rev-camp", "kind": "campaign", "version": "0.1.0", "title": "Review Checks", "provenance": "Test fixture.",
              "requires": [
                { "id": "theme-rules", "version": "^0.1.0" },
                { "id": "foundry-art", "version": "^0.1.0" },
                { "id": "lab-art", "version": "^0.1.0" }
              ],
              "scripts": { "files": ["scripts/run.ts"] }
            }
            """);
        string script = """
            command("open-cells", () => {
              const cells = find_open_cells(0, 0, 0, 10, false, false);
              say("open=" + cells.length);
            });
            """;
        scratch.Write("rev-camp/scripts/run.ts", script);
        scratch.Write("rev-camp/scripts/out/run.js", script);
        scratch.Write("rev-camp/all.json", """
            [
              {
                "type": "surface_set",
                "id": "rev_surfaces",
                "extends": ["foundry-art:foundry_surfaces", "lab-art:lab_surfaces"]
              },
              {
                "type": "voxel_kit",
                "id": "rev_kit",
                "name": "Review Kit",
                "extends": ["foundry-art:foundry_kit", "lab-art:lab_kit"],
                "surfaces": "rev_surfaces",
                "themes": {
                  "foundry_atrium_theme": {
                    "surfaces": { "walls": "iron", "floors": "floor", "doors": "steel" },
                    "roles": { "hall": "foundry_hall", "atrium": "lab_atrium" }
                  },
                  "lab_hall_only": {
                    "surfaces": { "walls": "lab_wall", "floors": "floor", "doors": "lab_wall" },
                    "roles": { "hall": "lab_hall" }
                  }
                }
              },
              {
                "type": "voxel_tileset",
                "id": "ts_base",
                "name": "Base TS",
                "surface_set": "rev_surfaces",
                "resolution": 8,
                "cell_size": 3,
                "height": 3.0,
                "door_height": 2.25,
                "door_motion": "swing",
                "surfaces": { "wall": "iron", "floor": "floor", "ceiling": "steel", "door": "iron", "jamb": "steel" }
              },
              {
                "type": "voxel_tileset",
                "id": "ts_lab",
                "name": "Lab TS",
                "surface_set": "rev_surfaces",
                "door_motion": "lift",
                "surfaces": { "wall": "lab_wall", "floor": "floor", "ceiling": "lab_wall", "door": "lab_wall", "jamb": "lab_wall" }
              },
              {
                "type": "area",
                "id": "theme_switch",
                "name": "Theme Switch",
                "renderer": "voxels",
                "voxels": {
                  "surfaces": "rev_surfaces",
                  "kit": "rev_kit",
                  "theme": "foundry_atrium_theme",
                  "role": "atrium",
                  "resolution": 8,
                  "ceiling": 10,
                  "wall_thickness": 1,
                  "profiles": {
                    "L": { "theme": "lab_hall_only" }
                  },
                  "cells": ["..LL"]
                },
                "map": [
                  "+--+--+--+--+",
                  "|  D     D  |",
                  "+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "area",
                "id": "tileset_res",
                "name": "Tileset Resolution",
                "renderer": "voxels",
                "voxels": {
                  "tileset": "ts_base",
                  "tilesets": { "L": "ts_lab" },
                  "resolution": 16,
                  "cells": ["..LL"]
                },
                "map": [
                  "+--+--+--+--+",
                  "|  D     D  |",
                  "+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "character", "id": "hero", "name": "Ada", "vitals": { "tracks": { "hp": { "current": 30, "max": 30 } } }, "stats": { "str": 12 },
                "progression": { "creation": "theme-rules:std", "levels": [{ "class": "theme-rules:delver", "gain": 30 }], "experience": 0 }
              },
              {
                "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"], "start": { "area": "tileset_res", "entry": "start" }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(camp, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));

        // R12815-1: Switching themes without specifying a role falls back to that theme's hall style (not area's atrium role).
        Definition themeArea = set.Rules!.OfType(DefinitionTypes.Area).Single(a => a.Id == "theme_switch");
        AreaMap themeMap = AutoTiler.MapOf(set.Rules, themeArea);
        AreaVoxels themeVoxels = AreaVoxels.Read(set.Rules, themeArea, themeMap.Width, themeMap.Height);
        Assert.Equal("lab_atrium", themeVoxels.At(0, 0).Style);
        Assert.Equal("lab_hall", themeVoxels.At(2, 0).Style);

        // R12815-2: Doors within each theme zone inherit that zone's door surface.
        Definition campaign = set.Rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 1);
        List<VoxelDoorSpec> themeDoors = VoxelArchitecture.DoorsOf(themeVoxels, themeMap, themeMap, themeArea, state).OrderBy(d => d.HingeX).ToList();
        Assert.Equal(2, themeDoors.Count);
        Assert.Equal("steel", themeDoors[0].Surface ?? themeVoxels.DoorSurface);
        Assert.Equal("lab_wall", themeDoors[1].Surface);

        // R12815-3: Door height in metres (2.25 m on 3 m cell) scales to effective area resolution 16 -> 12 voxels (not 6).
        Definition tsArea = set.Rules.OfType(DefinitionTypes.Area).Single(a => a.Id == "tileset_res");
        AreaMap tsMap = AutoTiler.MapOf(set.Rules, tsArea);
        AreaVoxels tsVoxels = AreaVoxels.Read(set.Rules, tsArea, tsMap.Width, tsMap.Height);
        Assert.Equal(16, tsVoxels.At(0, 0).Ceiling);
        Assert.Equal(12, tsVoxels.DoorHeight);

        // R12815-2 (glyph tileset doors): Each zone's door uses its own surface, jamb, and motion!
        List<VoxelDoorSpec> tsDoors = VoxelArchitecture.DoorsOf(tsVoxels, tsMap, tsMap, tsArea, state).OrderBy(d => d.HingeX).ToList();
        Assert.Equal(2, tsDoors.Count);
        VoxelDoorSpec baseDoor = tsDoors[0];
        VoxelDoorSpec labDoor = tsDoors[1];
        Assert.Equal(("iron", "steel", "swing"), (baseDoor.Surface ?? tsVoxels.DoorSurface, baseDoor.JambSurface, baseDoor.Motion));
        Assert.Equal(("lab_wall", "lab_wall", "lift"), (labDoor.Surface, labDoor.JambSurface, labDoor.Motion));

        Dictionary<AreaEdge, string> jambs = VoxelArchitecture.DoorJambSurfacesOf(tsMap, tsMap, tsArea, state, tsVoxels);
        Assert.Equal("steel", jambs[baseDoor.Edge]);
        Assert.Equal("lab_wall", jambs[labDoor.Edge]);

        // R12815-4: find_open_cells succeeds in a tileset-only dungeon with no voxels.surfaces field.
        CampaignRunner runner = new(set.Rules, state);
        runner.Begin(DeterministicRandom.Shared);
        IReadOnlyList<RustyTales.Kernel.Facts.PlayFact> facts = runner.Execute("open-cells", DeterministicRandom.Shared);
        Assert.DoesNotContain(facts, fact => fact is RustyTales.Sdk.Scripts.ScriptFailedFact);
        Assert.Contains(facts.OfType<RustyTales.Sdk.Scripts.ScriptSaidFact>(), f => f.Text.Contains("open=4", StringComparison.Ordinal));
    }
}
