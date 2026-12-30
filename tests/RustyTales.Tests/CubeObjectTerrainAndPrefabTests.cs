using System.Numerics;
using System.Text;
using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// Coverage for #13251:
/// <list type="bullet">
/// <item>Cutaway <c>.cubeobject</c> buildings (<c>area.cube_objects[]</c>) bound to <c>area.roofs[]</c> on <c>renderer: "terrain"</c> areas, with terrain-height anchoring, automatic foundation skirts, multi-tile composition, and exact voxel-accurate doorway/wall collision.</item>
/// <item>Native <c>cube_object</c> visuals (plus <c>surfaces</c> and <c>cube_materials</c>) on <c>prefab</c> base and <c>states[]</c>, inheriting <c>terrain.cell_size</c>, heightmap Z-snapping, dynamic state switching, and sector streaming.</item>
/// </list>
/// Proves generality across two distinct ruleset shapes (<c>classic</c> medieval terrain village and <c>scifi-2d6</c> modular outpost).
/// </summary>
public sealed class CubeObjectTerrainAndPrefabTests
{
    /// <summary>Packs a procedural voxel grid into valid <c>.cubeobject</c> JSON (X fastest, then Y, then Z).</summary>
    private static string PackCubeObject(
        string id,
        double cellSize,
        string[] surfaces,
        int sx,
        int sy,
        int sz,
        int cx,
        int cy,
        int cz,
        Func<int, int, int, int> lookAt)
    {
        List<(int Count, int Look)> runs = [];
        int curLook = -1;
        int curCount = 0;
        for (int z = 0; z < sz; z++)
        {
            for (int y = 0; y < sy; y++)
            {
                for (int x = 0; x < sx; x++)
                {
                    int look = lookAt(x, y, z);
                    if (look == curLook)
                    {
                        curCount++;
                    }
                    else
                    {
                        if (curCount > 0)
                        {
                            runs.Add((curCount, curLook));
                        }

                        curLook = look;
                        curCount = 1;
                    }
                }
            }
        }

        if (curCount > 0)
        {
            runs.Add((curCount, curLook));
        }

        StringBuilder sb = new();
        sb.Append("{\"id\":\"").Append(id).Append("\",\"cellSize\":").Append(cellSize.ToString(System.Globalization.CultureInfo.InvariantCulture));
        sb.Append(",\"stands\":\"floor\",\"surfaces\":[");
        for (int i = 0; i < surfaces.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('"').Append(surfaces[i]).Append('"');
        }

        sb.Append("],\"looks\":[");
        for (int i = 0; i < surfaces.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("{\"surface\":").Append(i).Append('}');
        }

        sb.Append("],\"bodies\":[{\"size\":[").Append(sx).Append(',').Append(sy).Append(',').Append(sz);
        sb.Append("],\"corner\":[").Append(cx).Append(',').Append(cy).Append(',').Append(cz);
        sb.Append("],\"runs\":[");
        for (int i = 0; i < runs.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('[').Append(runs[i].Count).Append(',').Append(runs[i].Look).Append(']');
        }

        sb.Append("]}]}");
        return sb.ToString();
    }

    private static string SolidBoxCubeObject(string id, double cellSize, string surface, int sx, int sy, int sz, int cx, int cy, int cz) =>
        PackCubeObject(id, cellSize, [surface], sx, sy, sz, cx, cy, cz, (_, _, _) => 1);

    [Fact]
    public void PrefabCubeObject_ValidationAndSchema_RejectsInvalidCombinationsAndDocumentsFields()
    {
        using TempModules scratch = new();

        // 1. Schema documents new prefab.cube_object and area.cube_objects fields.
        (int prefabSchemaCode, string prefabSchema) = CampaignTests.Run(scratch, "schema", "prefab");
        Assert.Equal(0, prefabSchemaCode);
        Assert.Contains("cube_object", prefabSchema, StringComparison.Ordinal);
        Assert.Contains("surfaces", prefabSchema, StringComparison.Ordinal);
        Assert.Contains("cube_materials", prefabSchema, StringComparison.Ordinal);

        (int areaSchemaCode, string areaSchema) = CampaignTests.Run(scratch, "schema", "area");
        Assert.Equal(0, areaSchemaCode);
        Assert.Contains("cube_objects", areaSchema, StringComparison.Ordinal);
        Assert.Contains("ground_anchor", areaSchema, StringComparison.Ordinal);
        Assert.Contains("ground_skirt", areaSchema, StringComparison.Ordinal);
        Assert.Contains("offset_metres", areaSchema, StringComparison.Ordinal);

        // 2. Invalid prefab combinations produce exact diagnostics.
        string badDir = scratch.Module("pf-co-bad", "assets");
        File.WriteAllBytes(Path.Combine(badDir, "tex.png"), TestFiles.SolidPng(16, 16, 120, 120, 120));
        File.WriteAllText(Path.Combine(badDir, "crate.cubeobject"), SolidBoxCubeObject("crate", 0.0625, "oak", 4, 4, 4, -2, 0, -2));
        scratch.Write("pf-co-bad/defs.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "tex.png" },
              { "type": "asset", "id": "spr", "media": "sheet", "file": "tex.png", "frame_size": [16, 16], "faces": "right", "height": 1.0 },
              { "type": "asset", "id": "crate", "media": "cube_object", "file": "crate.cubeobject" },
              { "type": "surface_set", "id": "mats", "surfaces": { "oak": { "texture": "tex" }, "pine": { "texture": "tex" } } },
              { "type": "prefab", "id": "ok_cube", "cube_object": "crate", "surfaces": "mats", "cube_materials": { "oak": "pine" } },
              { "type": "prefab", "id": "both_visuals", "sprite": "spr", "cube_object": "crate" },
              { "type": "prefab", "id": "orphan_surfaces", "sprite": "spr", "surfaces": "mats", "cube_materials": { "oak": "pine" } },
              { "type": "prefab", "id": "bad_remap", "cube_object": "crate", "surfaces": "mats", "cube_materials": { "oak": "ebony" } },
              {
                "type": "prefab", "id": "bad_state",
                "default_state": "s1",
                "states": [
                  { "id": "s1", "sprite": "spr", "surfaces": "mats" },
                  { "id": "s2", "sprite": "spr", "cube_object": "crate" }
                ]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(badDir, [scratch.Root]);
        Assert.False(set.IsValid);
        Assert.DoesNotContain(set.Diagnostics, d => d.Message.Contains("ok_cube", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "prefab.media" && d.Message.Contains("cube_object", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "prefab.cube_object" && d.JsonPath!.EndsWith(".surfaces", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "prefab.cube_object" && d.JsonPath!.EndsWith(".cube_materials", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "prefab.cube_object" && d.JsonPath!.EndsWith(".cube_materials.oak", StringComparison.Ordinal) && d.Message.Contains("ebony", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "prefab.cube_object" && d.JsonPath!.EndsWith("states[0].surfaces", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "prefab.media" && d.JsonPath!.EndsWith("states[1]", StringComparison.Ordinal));
    }

    [Fact]
    public void AreaCubeObjects_Validation_ReportsExactDiagnosticsForBadRoofsSurfacesScalesAndComposites()
    {
        using TempModules scratch = new();
        string badDir = scratch.Module("co-struct-bad", "campaign", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(badDir, "tex.png"), TestFiles.SolidPng(16, 16, 128, 128, 128));
        File.WriteAllText(Path.Combine(badDir, "box.cubeobject"), SolidBoxCubeObject("box", 0.0625, "stone", 4, 4, 4, -2, 0, -2));
        scratch.Write("co-struct-bad/world.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "tex.png" },
              { "type": "asset", "id": "box", "media": "cube_object", "file": "box.cubeobject" },
              { "type": "surface_set", "id": "surf", "surfaces": { "stone": { "texture": "tex" }, "wood": { "texture": "tex" } } },
              {
                "type": "area", "id": "bad_village", "name": "Bad Village", "renderer": "terrain",
                "continuous": { "bounds": { "min": [0, 0, -2], "max": [16, 16, 10] } },
                "terrain": {
                  "size": [16, 16], "cell_size": 1.0, "surfaces": "surf",
                  "heights": { "image": "tex", "low": 0, "high": 2 },
                  "grounds": [{ "id": "stone", "surface": "stone" }]
                },
                "roofs": [{ "id": "known_roof", "rect": [2, 2, 4, 4] }],
                "cube_objects": [
                  { "id": "dup", "pos": [4, 4, 0], "cube_object": "box", "scale": 0, "skirt_depth": -1, "skirt_surface": "missing_skirt", "materials": { "stone": "missing_mat" }, "cutaway": { "roof": "ghost_roof", "role": "roof", "story": -2 } },
                  { "id": "dup", "pos": [6, 6, 0] },
                  { "id": "both", "pos": [8, 8, 0], "cube_object": "box", "parts": [{ "cube_object": "box" }] },
                  {
                    "id": "comp_bad", "pos": [10, 10, 0], "roof": "unknown_parent_roof",
                    "cutaway": { "role": "roof" },
                    "parts": [
                      { "id": "p1", "cube_object": "box", "offset": [1, 0, 0], "offset_metres": [1, 0, 0], "scale": -0.5, "skirt_depth": -0.2 },
                      { "id": "p1", "cube_object": "box", "cutaway": { "role": "front_wall", "facing": "south" } }
                    ]
                  },
                  { "id": "empty_parts", "pos": [12, 12, 0], "parts": [] }
                ],
                "entries": { "start": { "at": [1, 1], "facing": "north", "pos": [1, 1, 0], "yaw": 0 } }
              },
              { "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 4 }, "start": { "area": "bad_village", "entry": "start" } }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(badDir, Rules.TestSearchPaths);
        Assert.False(set.IsValid);
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.cube_objects" && d.JsonPath!.EndsWith("cube_objects[0].scale", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.cube_objects" && d.JsonPath!.EndsWith("cube_objects[0].skirt_depth", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.cube_objects" && d.JsonPath!.EndsWith("cube_objects[0].skirt_surface", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.cube_objects" && d.JsonPath!.EndsWith("cube_objects[0].materials.stone", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.cube_objects" && d.JsonPath!.EndsWith("cube_objects[0].cutaway.roof", StringComparison.Ordinal) && d.Message.Contains("ghost_roof", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.cube_objects" && d.JsonPath!.EndsWith("cube_objects[0].cutaway.story", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.cube_objects" && d.JsonPath!.EndsWith("cube_objects[1].id", StringComparison.Ordinal) && d.Message.Contains("Duplicate", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.cube_objects" && d.JsonPath!.EndsWith("cube_objects[1]", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.cube_objects" && d.JsonPath!.EndsWith("cube_objects[2]", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.cube_objects" && d.JsonPath!.EndsWith("cube_objects[3].roof", StringComparison.Ordinal) && d.Message.Contains("unknown_parent_roof", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.cube_objects" && d.JsonPath!.EndsWith("cube_objects[3].cutaway", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.cube_objects" && d.JsonPath!.EndsWith("cube_objects[3].parts[0]", StringComparison.Ordinal) && d.Message.Contains("offset_metres", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.cube_objects" && d.JsonPath!.EndsWith("cube_objects[3].parts[0].scale", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.cube_objects" && d.JsonPath!.EndsWith("cube_objects[3].parts[1].id", StringComparison.Ordinal) && d.Message.Contains("Duplicate", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.cube_objects" && d.JsonPath!.EndsWith("cube_objects[4].parts", StringComparison.Ordinal));
    }

    [Fact]
    public void TerrainCutawayCubeObjectBuilding_WalkInDoorwayCollisionCutawaySkirtAndMultiTile_WorksEndToEnd()
    {
        using TempModules scratch = new();
        string campDir = scratch.Module("cottage-test", "campaign", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        Directory.CreateDirectory(Path.Combine(campDir, "objects"));

        // Sloped heightmap rising gently east (+X): 33x33 samples over 32x32 cells (cell_size = 0.5 m, height 0..4 m = 0..8 cells).
        File.WriteAllBytes(
            Path.Combine(campDir, "heights.png"),
            TestFiles.RgbaPng(33, 33, (x, _) =>
            {
                byte v = (byte)Math.Clamp(10 + (x * 4), 0, 255);
                return (v, v, v, 255);
            }));
        File.WriteAllBytes(Path.Combine(campDir, "grass.png"), TestFiles.SolidPng(8, 8, 70, 120, 60));
        File.WriteAllBytes(Path.Combine(campDir, "stone.png"), TestFiles.SolidPng(8, 8, 128, 126, 122));
        File.WriteAllBytes(Path.Combine(campDir, "timber.png"), TestFiles.SolidPng(8, 8, 145, 105, 65));
        File.WriteAllBytes(Path.Combine(campDir, "thatch.png"), TestFiles.SolidPng(8, 8, 175, 145, 78));

        // 0.0625 m cubes on cell_size = 0.5 m terrain -> 0.125 cells per cube (8 cubes per cell).
        // 32x32x32 shell = 4x4x4 cells (world [10..14] x [10..14] centered at pos [12, 12]).
        // Floor at y=0, solid N/W/E walls (2 cubes thick), open interior, open S side (supplied by cutaway front_wall).
        string shellJson = PackCubeObject(
            "cottage_shell", 0.0625, ["timber", "stone"],
            32, 32, 32, -16, 0, -16,
            (x, y, z) =>
            {
                if (y == 0) return 2; // stone floor
                if (z < 2 || x < 2 || x >= 30) return 1; // N, W, E timber walls
                return 0;
            });

        // South front wall with a wide open doorway x in [10..21], y in [1..24] (1.5 cells wide x 3.0 cells tall).
        string southWallJson = PackCubeObject(
            "cottage_south_wall", 0.0625, ["timber"],
            32, 32, 2, -16, 0, 14,
            (x, y, _) =>
            {
                if (y == 0) return 0;
                bool inDoorway = x >= 10 && x <= 21 && y <= 24;
                return inDoorway ? 0 : 1;
            });

        // Low waist-high front wall stub shown when the south front wall is cut away.
        string southStubJson = PackCubeObject(
            "cottage_south_stub", 0.0625, ["timber"],
            32, 6, 2, -16, 0, 14,
            (x, y, _) => (y >= 1 && (x < 10 || x > 21)) ? 1 : 0);

        // Upper story at 3.0 m (48 cubes = 6.0 cells above base): solid floor slab spanning the center + perimeter walls.
        string upperJson = PackCubeObject(
            "cottage_upper", 0.0625, ["timber"],
            32, 16, 32, -16, 48, -16,
            (x, y, z) => (y == 0 || x < 2 || x >= 30 || z < 2 || z >= 30) ? 1 : 0);

        // Pitched roof sitting above upper story at y = 64 cubes (8.0 cells = 4.0 m).
        string roofJson = PackCubeObject(
            "cottage_roof", 0.0625, ["thatch"],
            32, 8, 32, -16, 64, -16,
            (_, _, _) => 1);

        // Multi-tile annex placed 2.0 m (= 4.0 cells at cell_size 0.5 m) east via offset_metres.
        string annexJson = SolidBoxCubeObject("cottage_annex", 0.0625, "stone", 16, 16, 16, 0, 0, -8);

        File.WriteAllText(Path.Combine(campDir, "objects/shell.cubeobject"), shellJson);
        File.WriteAllText(Path.Combine(campDir, "objects/south_wall.cubeobject"), southWallJson);
        File.WriteAllText(Path.Combine(campDir, "objects/south_stub.cubeobject"), southStubJson);
        File.WriteAllText(Path.Combine(campDir, "objects/upper.cubeobject"), upperJson);
        File.WriteAllText(Path.Combine(campDir, "objects/roof.cubeobject"), roofJson);
        File.WriteAllText(Path.Combine(campDir, "objects/annex.cubeobject"), annexJson);

        scratch.Write("cottage-test/world.json", """
            [
              { "type": "asset", "id": "heights", "media": "image", "file": "heights.png" },
              { "type": "asset", "id": "grass_tex", "media": "image", "file": "grass.png" },
              { "type": "asset", "id": "stone_tex", "media": "image", "file": "stone.png" },
              { "type": "asset", "id": "timber_tex", "media": "image", "file": "timber.png" },
              { "type": "asset", "id": "thatch_tex", "media": "image", "file": "thatch.png" },
              { "type": "asset", "id": "shell_co", "media": "cube_object", "file": "objects/shell.cubeobject" },
              { "type": "asset", "id": "south_wall_co", "media": "cube_object", "file": "objects/south_wall.cubeobject" },
              { "type": "asset", "id": "south_stub_co", "media": "cube_object", "file": "objects/south_stub.cubeobject" },
              { "type": "asset", "id": "upper_co", "media": "cube_object", "file": "objects/upper.cubeobject" },
              { "type": "asset", "id": "roof_co", "media": "cube_object", "file": "objects/roof.cubeobject" },
              { "type": "asset", "id": "annex_co", "media": "cube_object", "file": "objects/annex.cubeobject" },
              {
                "type": "surface_set", "id": "village_surf",
                "surfaces": {
                  "grass": { "texture": "grass_tex" },
                  "stone": { "texture": "stone_tex" },
                  "timber": { "texture": "timber_tex" },
                  "thatch": { "texture": "thatch_tex" }
                }
              },
              { "type": "variable", "id": "annex_built", "value_type": "boolean", "initial": "true" },
              {
                "type": "character", "id": "hero", "name": "Hero", "race": "classic:human",
                "stats": { "str": 14, "dex": 12, "con": 12, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] }
              },
              {
                "type": "area", "id": "village", "name": "Slope Village", "renderer": "terrain",
                "camera": { "preset": "isometric", "yaw": -45, "pitch": 34, "distance": 30, "ortho_size": 16 },
                "continuous": {
                  "bounds": { "min": [0, 0, -2], "max": [32, 32, 24] },
                  "body_radius": 0.35, "body_height": 1.6, "eye_height": 1.4, "step_height": 0.8
                },
                "terrain": {
                  "size": [32, 32], "cell_size": 0.5, "surfaces": "village_surf",
                  "heights": { "image": "heights", "low": 0.0, "high": 2.0 },
                  "grounds": [{ "id": "grass", "surface": "grass" }]
                },
                "roofs": [
                  { "id": "cottage_roof", "rect": [10, 10, 4, 4] }
                ],
                "cube_objects": [
                  {
                    "id": "cottage",
                    "pos": [12, 12, 0],
                    "ground_snap": true,
                    "ground_anchor": "max",
                    "ground_skirt": true,
                    "skirt_surface": "stone",
                    "roof": "cottage_roof",
                    "parts": [
                      { "id": "shell", "cube_object": "shell_co", "solid": true },
                      { "id": "south_wall", "cube_object": "south_wall_co", "cutaway": { "role": "front_wall", "facing": "south" } },
                      { "id": "south_stub", "cube_object": "south_stub_co", "cutaway": { "role": "front_wall_stub", "facing": "south" } },
                      { "id": "upper", "cube_object": "upper_co", "cutaway": { "role": "upper_story", "story": 1 } },
                      { "id": "roof", "cube_object": "roof_co", "cutaway": { "role": "roof" } },
                      { "id": "annex", "cube_object": "annex_co", "offset_metres": [2.0, 0.0, 0.0], "when": "campaign.var.annex_built" }
                    ]
                  }
                ],
                "entries": { "start": { "at": [12, 15], "facing": "north", "pos": [12.0, 15.2, 2.5], "yaw": 0 } }
              },
              { "type": "campaign", "id": "run", "name": "Cottage Run", "party": { "min": 1, "max": 4 }, "starting_party": ["hero"], "start": { "area": "village", "entry": "start" } }
            ]
            """);

        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        (int valCode, string valOut) = CampaignTests.Run(scratch, "module", "validate", campDir, "--modules", repoModules, "--modules", Rules.FixturesRoot);
        Assert.True(valCode == 0, valOut);

        List<string> containers = new[]
        {
            Path.Combine(repoModules, "classic"),
            Path.Combine(Rules.FixturesRoot, "test-art"),
            campDir,
        }.Select(path => EngineContentTests.Pack(path, scratch)).ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("cottage-test", "42").Succeeded);

            CampaignRunner runner = session.Runner!;
            CampaignState state = runner.State;
            Definition village = state.Area;
            AreaTerrain terrain = AreaTerrain.Of(runner.Rules, runner, village);

            // 1. Verify resolved terrain anchoring (ground_anchor: "max"), skirt rows, and multi-tile offset_metres.
            IReadOnlyList<ResolvedCubeStructure> resolved = CubeObjectStructures.Resolve(village, runner.Rules, runner, terrain);
            ResolvedCubeStructure cottage = Assert.Single(resolved);
            double centerGround = terrain.GroundAt(12.0, 12.0);
            Assert.True(cottage.AnchorPosTales.Z > centerGround, $"Expected max ground_anchor ({cottage.AnchorPosTales.Z:0.###}) > center ground ({centerGround:0.###}) on sloped terrain.");

            ResolvedCubeStructurePart shellSpec = cottage.Parts.Single(p => p.PartId == "shell");
            ResolvedCubeStructurePart roofSpec = cottage.Parts.Single(p => p.PartId == "roof");
            ResolvedCubeStructurePart stubSpec = cottage.Parts.Single(p => p.PartId == "south_stub");
            ResolvedCubeStructurePart southWallSpec = cottage.Parts.Single(p => p.PartId == "south_wall");
            ResolvedCubeStructurePart annexSpec = cottage.Parts.Single(p => p.PartId == "annex");

            Assert.True(shellSpec.Solid);
            Assert.True(southWallSpec.Solid);
            Assert.False(roofSpec.Solid);
            Assert.False(stubSpec.Solid);
            Assert.True(shellSpec.ExtraSkirtRows > 0, "Expected sloped ground shell to compute positive foundation skirt rows.");
            Assert.True(annexSpec.ExtraSkirtRows > 0, "Expected non-cutaway annex tile to inherit ground_skirt.");
            Assert.Equal(0, roofSpec.ExtraSkirtRows);
            Assert.Equal(0, stubSpec.ExtraSkirtRows);
            Assert.Equal(16.0f, annexSpec.WorldOriginEngine.X, 3); // 12.0 + (2.0 m / 0.5 m/cell) = 16.0

            // 2. Verify exact voxel-accurate doorway walkability and wall collision in Engine ISpatialSession.
            ISpatialSession spatial = runner.ActiveCollisionSession(village)!;
            double floorTopY = cottage.AnchorPosTales.Z + 0.125; // top of 1-cube floor slab
            double eyeY = floorTopY + 1.0;

            // Open doorway allows straight sight/passage from outside south (Z=15) into interior center (Z=12).
            SpatialSegmentHit doorwayRay = spatial.CastSegment(new SpatialVec3(12.0, eyeY, 15.0), new SpatialVec3(12.0, eyeY, 12.0));
            Assert.False(doorwayRay.Hit, "Expected open south doorway to allow unobstructed entry into the .cubeobject interior.");

            // Solid south wall left of doorway blocks ray even though it is cutaway-tagged.
            SpatialSegmentHit southWallRay = spatial.CastSegment(new SpatialVec3(10.5, eyeY, 15.0), new SpatialVec3(10.5, eyeY, 12.0));
            Assert.True(southWallRay.Hit, "Expected solid cutaway front_wall left of doorway to block collision.");

            // Solid east wall blocks ray from interior center (X=12) heading east (X=15).
            SpatialSegmentHit eastWallRay = spatial.CastSegment(new SpatialVec3(12.0, eyeY, 12.0), new SpatialVec3(15.0, eyeY, 12.0));
            Assert.True(eastWallRay.Hit, "Expected solid east wall of ground shell to block exit.");
            Assert.InRange(eastWallRay.Point.X, 13.6, 13.9);

            // Non-solid pitched roof does not block rays at roof height (y = 64..72 cubes).
            double roofMidY = cottage.AnchorPosTales.Z + (68 * 0.125);
            SpatialSegmentHit roofRay = spatial.CastSegment(new SpatialVec3(9.0, roofMidY, 12.0), new SpatialVec3(15.0, roofMidY, 12.0));
            Assert.False(roofRay.Hit, "Expected cutaway role: roof (default solid: false) not to add collision.");

            // Solid upper-story floor slab at 3.0 m (48 cubes = 6.0 cells, top at 6.125 cells) really exists in collision!
            double upperFloorTop = cottage.AnchorPosTales.Z + (49 * 0.125);
            SpatialSegmentHit upperFloorDownRay = spatial.CastSegment(
                new SpatialVec3(12.0, upperFloorTop + 1.0, 12.0),
                new SpatialVec3(12.0, floorTopY + 0.5, 12.0));
            Assert.True(upperFloorDownRay.Hit, "Expected solid upper-story floor slab at 3 m to be hit by downward ray.");
            Assert.Equal(upperFloorTop, upperFloorDownRay.Point.Y, 2);

            // Walk through the open south doorway into the interior using ProposeCharacterStep.
            ContinuousAreaConfig contCfg = ContinuousAreaConfig.Read(village);
            SpatialSessionOptions opts = contCfg.ToSessionOptions();
            double halfH = contCfg.BodyHeight * 0.5;
            double startGround = terrain.GroundAt(12.0, 14.8);
            SpatialVec3 walker = new(12.0, Math.Max(startGround, floorTopY) + halfH + 0.05, 14.8);
            SpatialContinuation cont = default;
            for (int step = 0; step < 12; step++)
            {
                // Yaw 0 looks north (-Z); forward = 1 moves straight through doorway into cottage.
                SpatialStepResult res = spatial.ProposeCharacterStep(
                    walker,
                    cont,
                    new SpatialStepCommand(1.0, 0.0, 0.0, 0.0, false, false, false, false, 0, 0, 0, 0.08),
                    opts);
                walker = res.PositionAfter;
                cont = res.Continuation;
            }

            Assert.True(walker.Z < 12.6, $"Expected party to walk through open .cubeobject doorway into interior, but stopped at Z={walker.Z:0.###}.");

            // From inside the cottage, walking east (+X) is blocked by the solid east wall at X ≈ 13.75.
            SpatialVec3 eastWalker = new(12.0, floorTopY + halfH + 0.05, 12.0);
            SpatialContinuation eastCont = default;
            for (int step = 0; step < 12; step++)
            {
                SpatialStepResult res = spatial.ProposeCharacterStep(
                    eastWalker,
                    eastCont,
                    new SpatialStepCommand(1.0, 0.0, Math.PI * 0.5, 0.0, false, false, false, false, 0, 0, 0, 0.08),
                    opts);
                eastWalker = res.PositionAfter;
                eastCont = res.Continuation;
            }

            Assert.True(eastWalker.X < 13.65, $"Expected solid east wall to stop character inside interior, but reached X={eastWalker.X:0.###}.");

            // 3. Verify SceneView + CubeObjectStructureOverlay renders skirts and toggles cutaway parts cleanly!
            using SceneView sceneView = new(engine, library);
            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(state.Domains);

            // Outside cottage_roof rect (12.0, 15.2): roof, upper, south_wall visible; south_stub hidden.
            pose.X = 12.0;
            pose.Y = 15.2;
            pose.Z = terrain.GroundAt(12.0, 15.2);
            state.X = 12;
            state.Y = 15;
            sceneView.Show(session);

            Assert.Equal(1, sceneView.CubeStructures.ActiveStructureCount);
            Assert.Equal(6, sceneView.CubeStructures.ActivePartCount);
            Assert.True(sceneView.CubeStructures.SkirtBodyCount >= 2, $"Expected >= 2 foundation skirt VoxelBodies, got {sceneView.CubeStructures.SkirtBodyCount}.");
            Assert.Equal(true, sceneView.CubeStructures.IsPartVisible("cottage", "shell"));
            Assert.Equal(true, sceneView.CubeStructures.IsPartVisible("cottage", "roof"));
            Assert.Equal(true, sceneView.CubeStructures.IsPartVisible("cottage", "upper"));
            Assert.Equal(true, sceneView.CubeStructures.IsPartVisible("cottage", "south_wall"));
            Assert.Equal(false, sceneView.CubeStructures.IsPartVisible("cottage", "south_stub"));
            Assert.Equal(true, sceneView.CubeStructures.IsPartVisible("cottage", "annex"));

            // Step inside cottage_roof rect [10..14) x [10..14) with isometric camera yaw = -45° (camera SE -> south wall faces camera).
            pose.X = 12.0;
            pose.Y = 12.0;
            pose.Z = floorTopY;
            state.X = 12;
            state.Y = 12;
            sceneView.Show(session);

            Assert.Equal(["cottage_roof"], runner.Grid.ActiveCutawayRoofs(village));
            Assert.Equal(true, sceneView.CubeStructures.IsPartVisible("cottage", "shell"));
            Assert.Equal(false, sceneView.CubeStructures.IsPartVisible("cottage", "roof"));
            Assert.Equal(false, sceneView.CubeStructures.IsPartVisible("cottage", "upper"));
            Assert.Equal(false, sceneView.CubeStructures.IsPartVisible("cottage", "south_wall"));
            Assert.Equal(true, sceneView.CubeStructures.IsPartVisible("cottage", "south_stub"));

            // Stand directly on the real solid upper-story floor slab at 3.0 m (R13251-2):
            // Grid.GroundAt raycasts onto this slab, but story calculation uses the building's base datum,
            // so upper_story reveals while roof stays cut away!
            pose.Z = upperFloorTop;
            sceneView.Show(session);
            Assert.Equal(true, sceneView.CubeStructures.IsPartVisible("cottage", "upper"));
            Assert.Equal(false, sceneView.CubeStructures.IsPartVisible("cottage", "roof"));

            // Return to the ground floor -> upper story hides again while inside cottage_roof.
            pose.Z = floorTopY;
            sceneView.Show(session);
            Assert.Equal(false, sceneView.CubeStructures.IsPartVisible("cottage", "upper"));

            // Rotate camera to yaw = 180° (camera sits to the north looking south -> south wall faces AWAY from camera).
            WorldCameraDomain.StateOf(state.Domains).YawOverride = 180.0;
            sceneView.Show(session);
            Assert.Equal(true, sceneView.CubeStructures.IsPartVisible("cottage", "south_wall"));
            Assert.Equal(false, sceneView.CubeStructures.IsPartVisible("cottage", "south_stub"));
            Assert.Equal(false, sceneView.CubeStructures.IsPartVisible("cottage", "roof"));

            // Exit cottage_roof rect -> roof and full walls restore cleanly.
            WorldCameraDomain.StateOf(state.Domains).YawOverride = -45.0;
            pose.X = 12.0;
            pose.Y = 15.2;
            pose.Z = terrain.GroundAt(12.0, 15.2);
            state.X = 12;
            state.Y = 15;
            sceneView.Show(session);

            Assert.Empty(runner.Grid.ActiveCutawayRoofs(village));
            Assert.Equal(true, sceneView.CubeStructures.IsPartVisible("cottage", "roof"));
            Assert.Equal(true, sceneView.CubeStructures.IsPartVisible("cottage", "upper"));
            Assert.Equal(true, sceneView.CubeStructures.IsPartVisible("cottage", "south_wall"));
            Assert.Equal(false, sceneView.CubeStructures.IsPartVisible("cottage", "south_stub"));

            // 4. Toggling the footprint-extending annex off in place on sloped terrain (R13251-4 / R13251-3):
            //    the annex disappears visually & from collision, while the cottage's shared ground_anchor: "max"
            //    height stays locked so rendered floor and collision floor match before and after toggling!
            Vector3 shellOriginBefore = sceneView.CubeStructures.InspectPart("cottage", "shell")!.Value.Origin;
            SpatialSegmentHit floorBefore = spatial.CastSegment(
                new SpatialVec3(12.0, floorTopY + 1.0, 12.0),
                new SpatialVec3(12.0, 0.0, 12.0));
            Assert.True(floorBefore.Hit);
            Assert.Equal(shellOriginBefore.Y + 0.125f, (float)floorBefore.Point.Y, 3);
            SpatialSegmentHit annexHitBefore = spatial.CastSegment(
                new SpatialVec3(15.5, floorTopY + 1.0, 12.0),
                new SpatialVec3(18.5, floorTopY + 1.0, 12.0));
            Assert.True(annexHitBefore.Hit, "Expected annex to collide while annex_built is true.");

            state.Variables["annex_built"] = new RustyTales.Kernel.Expressions.Value(RustyTales.Kernel.Expressions.ExprType.Boolean, 0, false, string.Empty);
            sceneView.Show(session);
            spatial = runner.ActiveCollisionSession(village)!;

            Assert.Null(sceneView.CubeStructures.IsPartVisible("cottage", "annex"));
            Vector3 shellOriginAfter = sceneView.CubeStructures.InspectPart("cottage", "shell")!.Value.Origin;
            Assert.Equal(shellOriginBefore.Y, shellOriginAfter.Y, 4);
            SpatialSegmentHit floorAfter = spatial.CastSegment(
                new SpatialVec3(12.0, floorTopY + 1.0, 12.0),
                new SpatialVec3(12.0, 0.0, 12.0));
            Assert.True(floorAfter.Hit);
            Assert.Equal(shellOriginAfter.Y + 0.125f, (float)floorAfter.Point.Y, 3);
            SpatialSegmentHit annexHitAfter = spatial.CastSegment(
                new SpatialVec3(15.5, floorTopY + 1.0, 12.0),
                new SpatialVec3(18.5, floorTopY + 1.0, 12.0));
            Assert.False(annexHitAfter.Hit, "Expected annex collision to be removed when annex_built becomes false.");

            // Re-enabling annex restores both visuals and collision at the exact same height.
            state.Variables["annex_built"] = new RustyTales.Kernel.Expressions.Value(RustyTales.Kernel.Expressions.ExprType.Boolean, 0, true, string.Empty);
            sceneView.Show(session);
            spatial = runner.ActiveCollisionSession(village)!;
            Assert.Equal(true, sceneView.CubeStructures.IsPartVisible("cottage", "annex"));
            Assert.Equal(shellOriginBefore.Y, sceneView.CubeStructures.InspectPart("cottage", "shell")!.Value.Origin.Y, 4);
            Assert.True(spatial.CastSegment(new SpatialVec3(15.5, floorTopY + 1.0, 12.0), new SpatialVec3(18.5, floorTopY + 1.0, 12.0)).Hit);
        });
    }

    [Fact]
    public void PrefabCubeObject_OnScifiTerrainWithStatesScalingZSnappingAndSectorStreaming_WorksEndToEnd()
    {
        using TempModules scratch = new();
        string campDir = scratch.Module("outpost-test", "campaign", requires: TempModules.Require("scifi-2d6", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        Directory.CreateDirectory(Path.Combine(campDir, "objects"));
        Directory.CreateDirectory(Path.Combine(campDir, "sectors"));

        // Sloped heightmap across 64x16 terrain (cell_size = 4.0 m, height 0..16 m = 0..4 cells).
        File.WriteAllBytes(
            Path.Combine(campDir, "heights.png"),
            TestFiles.RgbaPng(65, 17, (x, _) =>
            {
                byte v = (byte)Math.Clamp(x * 3, 0, 255);
                return (v, v, v, 255);
            }));
        File.WriteAllBytes(Path.Combine(campDir, "regolith.png"), TestFiles.SolidPng(8, 8, 120, 110, 105));
        File.WriteAllBytes(Path.Combine(campDir, "alloy.png"), TestFiles.SolidPng(8, 8, 160, 170, 185));
        File.WriteAllBytes(Path.Combine(campDir, "amber.png"), TestFiles.SolidPng(8, 8, 240, 180, 40));

        // 0.0625 m cube objects on cell_size = 4.0 m terrain -> base cubeCellSize = 0.0625 / 4.0 = 0.015625 cells.
        File.WriteAllText(Path.Combine(campDir, "objects/crate.cubeobject"), SolidBoxCubeObject("crate", 0.0625, "alloy", 8, 8, 8, -4, 0, -4));
        File.WriteAllText(Path.Combine(campDir, "objects/beacon_off.cubeobject"), SolidBoxCubeObject("beacon_off", 0.0625, "alloy", 6, 12, 6, -3, 0, -3));
        File.WriteAllText(Path.Combine(campDir, "objects/beacon_on.cubeobject"), SolidBoxCubeObject("beacon_on", 0.0625, "alloy", 6, 16, 6, -3, 0, -3));
        File.WriteAllText(Path.Combine(campDir, "objects/dome.cubeobject"), SolidBoxCubeObject("dome", 0.0625, "alloy", 16, 12, 16, -8, 0, -8));

        // Two spatial sectors: (0, 0) covering [0..16) and (3, 0) covering [48..64), with active_radius: 0, hysteresis_radius: 1.
        scratch.Write("outpost-test/sectors/manifest.json", """
            {
              "schema": "britannia-sectors/1",
              "sector_size": 16,
              "active_radius": 0,
              "hysteresis_radius": 1,
              "world_size": [64, 16],
              "grid": [4, 1],
              "sectors": [
                { "sx": 0, "sy": 0, "bounds": [0, 0, 16, 16], "cells": "sectors/s_0_0.cells.json", "props": 2 },
                { "sx": 3, "sy": 0, "bounds": [48, 0, 64, 16], "cells": "sectors/s_3_0.cells.json", "props": 1 }
              ]
            }
            """);
        scratch.Write("outpost-test/sectors/s_0_0.cells.json", """
            [
              { "at": [4, 6], "prefab": { "prefab": "outpost-test:supply_crate", "facing": "east", "scale": 2.0, "offset": [0.25, 0.0, 0.0] } },
              { "at": [6, 6], "prefab": { "prefab": "outpost-test:beacon", "facing": "north" } }
            ]
            """);
        scratch.Write("outpost-test/sectors/s_3_0.cells.json", """
            [
              { "at": [52, 6], "prefab": { "prefab": "outpost-test:supply_crate", "facing": "west", "scale": 1.0 } }
            ]
            """);

        scratch.Write("outpost-test/world.json", """
            [
              { "type": "asset", "id": "heights", "media": "image", "file": "heights.png" },
              { "type": "asset", "id": "regolith_tex", "media": "image", "file": "regolith.png" },
              { "type": "asset", "id": "alloy_tex", "media": "image", "file": "alloy.png" },
              { "type": "asset", "id": "amber_tex", "media": "image", "file": "amber.png" },
              { "type": "asset", "id": "crate_co", "media": "cube_object", "file": "objects/crate.cubeobject" },
              { "type": "asset", "id": "beacon_off_co", "media": "cube_object", "file": "objects/beacon_off.cubeobject" },
              { "type": "asset", "id": "beacon_on_co", "media": "cube_object", "file": "objects/beacon_on.cubeobject" },
              { "type": "asset", "id": "dome_co", "media": "cube_object", "file": "objects/dome.cubeobject" },
              {
                "type": "surface_set", "id": "outpost_surf",
                "surfaces": {
                  "regolith": { "texture": "regolith_tex" },
                  "alloy": { "texture": "alloy_tex" },
                  "amber": { "texture": "amber_tex", "glow": "#ffaa22" }
                }
              },
              { "type": "variable", "id": "power_on", "value_type": "boolean", "initial": "false" },
              {
                "type": "prefab", "id": "supply_crate", "name": "Supply Crate",
                "cube_object": "crate_co",
                "surfaces": "outpost_surf",
                "cube_materials": { "alloy": "amber" }
              },
              {
                "type": "prefab", "id": "beacon", "name": "Signal Beacon",
                "surfaces": "outpost_surf",
                "default_state": "off",
                "states": [
                  {
                    "id": "on",
                    "when": "campaign.var.power_on",
                    "cube_object": "beacon_on_co",
                    "cube_materials": { "alloy": "amber" },
                    "light": { "color": "#ffaa22", "intensity": 2.0, "range": 5.0 }
                  },
                  {
                    "id": "off",
                    "cube_object": "beacon_off_co"
                  }
                ]
              },
              {
                "type": "area", "id": "outpost", "name": "Outpost Sector", "renderer": "terrain",
                "sectors": "sectors/manifest.json",
                "continuous": { "bounds": { "min": [0, 0, -2], "max": [64, 16, 20] } },
                "terrain": {
                  "size": [64, 16], "cell_size": 4.0, "surfaces": "outpost_surf",
                  "heights": { "image": "heights", "low": 0.0, "high": 16.0 },
                  "grounds": [{ "id": "regolith", "surface": "regolith" }]
                },
                "cube_objects": [
                  { "id": "near_dome", "pos": [8, 8, 0], "ground_snap": true, "cube_object": "dome_co" },
                  { "id": "far_dome", "pos": [54, 8, 0], "ground_snap": true, "cube_object": "dome_co" }
                ],
                "entries": { "start": { "at": [5, 6], "facing": "north", "pos": [5.0, 6.5, 1.0], "yaw": 0 } }
              },
              { "type": "campaign", "id": "run", "name": "Outpost Run", "party": { "min": 1, "max": 4 }, "starting_party": ["scifi-2d6:guard"], "start": { "area": "outpost", "entry": "start" } }
            ]
            """);

        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        (int valCode, string valOut) = CampaignTests.Run(scratch, "module", "validate", campDir, "--modules", repoModules, "--modules", Rules.FixturesRoot);
        Assert.True(valCode == 0, valOut);

        List<string> containers = new[]
        {
            Path.Combine(repoModules, "scifi-2d6"),
            Path.Combine(Rules.FixturesRoot, "test-art"),
            campDir,
        }.Select(path => EngineContentTests.Pack(path, scratch)).ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("outpost-test", "7").Succeeded);

            CampaignRunner runner = session.Runner!;
            CampaignState state = runner.State;
            Definition area = state.Area;
            AreaTerrain terrain = AreaTerrain.Of(runner.Rules, runner, area);

            using SceneView sceneView = new(engine, library);
            sceneView.Show(session);

            // 1. Sector (0,0) streamed 2 cube_object prefabs + 1 near_dome structure (far_dome in (3,0) is not resident yet!).
            Assert.Equal(1, sceneView.Prefabs.ResidentSectorCount);
            Assert.Equal(2, sceneView.Prefabs.ActiveCubeObjectCount);
            Assert.Equal(2, sceneView.Prefabs.VisibleCubeObjectCount);
            Assert.Equal(1, sceneView.CubeStructures.ActiveStructureCount);
            Assert.Equal(true, sceneView.CubeStructures.IsPartVisible("near_dome", "main"));
            Assert.Null(sceneView.CubeStructures.IsPartVisible("far_dome", "main"));

            // 2. Verify terrain.cell_size scaling (0.0625 / 4.0 * scale 2.0 = 0.03125 cells) and heightmap Z-snapping!
            int crateKey = 0; // sector (0,0) index 0 -> ((0 << 20) | (0 << 10) | 0) = 0
            int beaconKey = 1;
            var crateInfo = sceneView.Prefabs.CubeObjectForCell(crateKey);
            Assert.NotNull(crateInfo);
            Assert.Equal(0.0625 / 4.0 * 2.0, crateInfo!.Value.CubeCellSize, 6);
            double expectedGround = terrain.GroundAt(4.75, 6.5); // X=4 + 0.5 + offset 0.25, Y=6 + 0.5
            Assert.Equal((float)expectedGround, crateInfo.Value.Position.Y, 3);
            Assert.True(crateInfo.Value.Visible);

            // 3. Verify multi-state cube_object prefab switches state & enables light when power_on flips true!
            Assert.Equal("off", sceneView.Prefabs.ActiveStateForCell(beaconKey));
            Assert.Equal(0, sceneView.Prefabs.ActiveLightCount);

            state.Variables["power_on"] = new RustyTales.Kernel.Expressions.Value(RustyTales.Kernel.Expressions.ExprType.Boolean, 0, true, string.Empty);
            sceneView.Show(session);

            Assert.Equal("on", sceneView.Prefabs.ActiveStateForCell(beaconKey));
            Assert.Equal(1, sceneView.Prefabs.ActiveLightCount);
            Assert.Equal(2, sceneView.Prefabs.ActiveCubeObjectCount);

            // 4. Move focus to far sector (3, 0): streams in sector (3,0) prefabs & far_dome and evicts sector (0,0)!
            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(state.Domains);
            pose.X = 53.0;
            pose.Y = 7.0;
            pose.Z = terrain.GroundAt(53.0, 7.0);
            state.X = 53;
            state.Y = 7;
            sceneView.Show(session);

            Assert.Equal(1, sceneView.Prefabs.ResidentSectorCount);
            Assert.Equal(1, sceneView.Prefabs.ActiveCubeObjectCount);
            Assert.Equal(1, sceneView.CubeStructures.ActiveStructureCount);
            Assert.Null(sceneView.CubeStructures.IsPartVisible("near_dome", "main"));
            Assert.Equal(true, sceneView.CubeStructures.IsPartVisible("far_dome", "main"));
        });
    }

    [Fact]
    public void SurfaceMismatchValidation_ReportsUnmappedModelSurfacesAndAllowsValidRemap()
    {
        using TempModules scratch = new();
        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");

        // 1. Timber-only model assigned to stone-only surface_set with NO remap fails validation on
        //    prefab (explicit surfaces), area.cells[].prefab (area default surfaces), and area.cube_objects (single + composite).
        string badDir = scratch.Module("surf-mismatch-bad", "campaign", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(badDir, "stone.png"), TestFiles.SolidPng(8, 8, 120, 120, 120));
        File.WriteAllText(Path.Combine(badDir, "timber_wall.cubeobject"), SolidBoxCubeObject("timber_wall", 0.0625, "timber", 8, 8, 4, -4, 0, -2));
        scratch.Write("surf-mismatch-bad/world.json", """
            [
              { "type": "asset", "id": "stone_tex", "media": "image", "file": "stone.png" },
              { "type": "asset", "id": "timber_wall", "media": "cube_object", "file": "timber_wall.cubeobject" },
              { "type": "surface_set", "id": "stone_only", "surfaces": { "stone": { "texture": "stone_tex" } } },
              { "type": "prefab", "id": "pf_explicit", "cube_object": "timber_wall", "surfaces": "stone_only" },
              { "type": "prefab", "id": "pf_area_default", "cube_object": "timber_wall" },
              {
                "type": "area", "id": "yard", "name": "Yard", "renderer": "terrain",
                "continuous": { "bounds": { "min": [0, 0, -2], "max": [16, 16, 10] } },
                "terrain": {
                  "size": [16, 16], "cell_size": 1.0, "surfaces": "stone_only",
                  "heights": { "image": "stone_tex", "low": 0, "high": 1 },
                  "grounds": [{ "id": "stone", "surface": "stone" }]
                },
                "cells": [
                  { "at": [4, 4], "prefab": { "prefab": "pf_area_default" } }
                ],
                "cube_objects": [
                  { "id": "single_wall", "pos": [8, 8, 0], "cube_object": "timber_wall" },
                  { "id": "comp_wall", "pos": [10, 8, 0], "parts": [{ "id": "p0", "cube_object": "timber_wall" }] }
                ],
                "entries": { "start": { "at": [2, 2], "facing": "north", "pos": [2.5, 2.5, 0.5], "yaw": 0 } }
              },
              { "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 4 }, "start": { "area": "yard", "entry": "start" } }
            ]
            """);

        ModuleSet badSet = ModuleLoader.Load(badDir, Rules.TestSearchPaths);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "prefab.cube_object" && d.Message.Contains("timber", StringComparison.Ordinal));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "area.prefab-cube_object" && d.Message.Contains("timber", StringComparison.Ordinal));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "area.cube_objects" && d.JsonPath!.EndsWith("cube_objects[0].cube_object", StringComparison.Ordinal) && d.Message.Contains("timber", StringComparison.Ordinal));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "area.cube_objects" && d.JsonPath!.EndsWith("cube_objects[1].parts[0].cube_object", StringComparison.Ordinal) && d.Message.Contains("timber", StringComparison.Ordinal));

        // 2. Adding valid timber -> stone remaps (including inherited parent materials on composite parts)
        //    validates cleanly and renders visible VoxelBodies in EngineTestHost!
        string okDir = scratch.Module("surf-mismatch-ok", "campaign", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(okDir, "stone.png"), TestFiles.SolidPng(8, 8, 120, 120, 120));
        File.WriteAllText(Path.Combine(okDir, "timber_wall.cubeobject"), SolidBoxCubeObject("timber_wall", 0.0625, "timber", 8, 8, 4, -4, 0, -2));
        scratch.Write("surf-mismatch-ok/world.json", """
            [
              { "type": "asset", "id": "stone_tex", "media": "image", "file": "stone.png" },
              { "type": "asset", "id": "timber_wall", "media": "cube_object", "file": "timber_wall.cubeobject" },
              { "type": "surface_set", "id": "stone_only", "surfaces": { "stone": { "texture": "stone_tex" } } },
              { "type": "variable", "id": "annex_built", "value_type": "boolean", "initial": "true" },
              {
                "type": "character", "id": "hero", "name": "Hero", "race": "classic:human",
                "stats": { "str": 14, "dex": 12, "con": 12, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] }
              },
              { "type": "prefab", "id": "pf_remapped", "cube_object": "timber_wall", "surfaces": "stone_only", "cube_materials": { "timber": "stone" } },
              {
                "type": "area", "id": "yard", "name": "Yard", "renderer": "terrain",
                "continuous": { "bounds": { "min": [0, 0, -2], "max": [16, 16, 10] } },
                "terrain": {
                  "size": [16, 16], "cell_size": 1.0, "surfaces": "stone_only",
                  "heights": { "image": "stone_tex", "low": 0, "high": 1 },
                  "grounds": [{ "id": "stone", "surface": "stone" }]
                },
                "cells": [
                  { "at": [4, 4], "prefab": { "prefab": "pf_remapped" } }
                ],
                "cube_objects": [
                  { "id": "single_wall", "pos": [8, 8, 0], "cube_object": "timber_wall", "materials": { "timber": "stone" } },
                  { "id": "comp_wall", "pos": [10, 8, 0], "materials": { "timber": "stone" }, "parts": [{ "id": "p0", "cube_object": "timber_wall" }] }
                ],
                "entries": { "start": { "at": [2, 2], "facing": "north", "pos": [2.5, 2.5, 0.5], "yaw": 0 } }
              },
              { "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 4 }, "starting_party": ["hero"], "start": { "area": "yard", "entry": "start" } }
            ]
            """);

        (int valCode, string valOut) = CampaignTests.Run(scratch, "module", "validate", okDir, "--modules", repoModules, "--modules", Rules.FixturesRoot);
        Assert.True(valCode == 0, valOut);

        List<string> containers = new[]
        {
            Path.Combine(repoModules, "classic"),
            Path.Combine(Rules.FixturesRoot, "test-art"),
            okDir,
        }.Select(path => EngineContentTests.Pack(path, scratch)).ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("surf-mismatch-ok", "1").Succeeded);

            using SceneView sceneView = new(engine, library);
            sceneView.Show(session);

            Assert.Equal(1, sceneView.Prefabs.VisibleCubeObjectCount);
            Assert.Equal(2, sceneView.CubeStructures.ActiveStructureCount);
            Assert.Equal(true, sceneView.CubeStructures.IsPartVisible("single_wall", "main"));
            Assert.Equal(true, sceneView.CubeStructures.IsPartVisible("comp_wall", "p0"));
            Assert.True(sceneView.CubeStructures.ActiveBodyCount >= 2);
        });
    }

    [Fact]
    public void ConditionalCubeObjectStructure_TogglingWhenGuardInPlace_SyncsLiveCollisionAndVisuals()
    {
        using TempModules scratch = new();
        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        string campDir = scratch.Module("when-barricade", "campaign", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(campDir, "flat.png"), TestFiles.SolidPng(8, 8, 64, 64, 64));
        File.WriteAllBytes(Path.Combine(campDir, "stone.png"), TestFiles.SolidPng(8, 8, 128, 128, 128));
        File.WriteAllBytes(Path.Combine(campDir, "wood.png"), TestFiles.SolidPng(8, 8, 150, 100, 60));

        // 0.125 m cubes on cell_size = 1.0 m -> 8 cubes per cell.
        // Wall with center doorway (x in 6..9 open) + a conditional solid barricade filling the doorway!
        string wallJson = PackCubeObject(
            "gate_wall", 0.125, ["stone"],
            16, 16, 2, -8, 0, -1,
            (x, _, _) => (x >= 6 && x <= 9) ? 0 : 1);
        string barricadeJson = PackCubeObject(
            "door_barricade", 0.125, ["wood"],
            4, 16, 2, -2, 0, -1,
            (_, _, _) => 1);
        File.WriteAllText(Path.Combine(campDir, "gate_wall.cubeobject"), wallJson);
        File.WriteAllText(Path.Combine(campDir, "barricade.cubeobject"), barricadeJson);

        scratch.Write("when-barricade/world.json", """
            [
              { "type": "asset", "id": "heights", "media": "image", "file": "flat.png" },
              { "type": "asset", "id": "stone_tex", "media": "image", "file": "stone.png" },
              { "type": "asset", "id": "wood_tex", "media": "image", "file": "wood.png" },
              { "type": "asset", "id": "wall_co", "media": "cube_object", "file": "gate_wall.cubeobject" },
              { "type": "asset", "id": "barricade_co", "media": "cube_object", "file": "barricade.cubeobject" },
              {
                "type": "surface_set", "id": "gate_surf",
                "surfaces": {
                  "stone": { "texture": "stone_tex" },
                  "wood": { "texture": "wood_tex" }
                }
              },
              { "type": "variable", "id": "door_blocked", "value_type": "boolean", "initial": "true" },
              { "type": "variable", "id": "annex_built", "value_type": "boolean", "initial": "true" },
              {
                "type": "character", "id": "hero", "name": "Hero", "race": "classic:human",
                "stats": { "str": 14, "dex": 12, "con": 12, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] }
              },
              {
                "type": "area", "id": "gate", "name": "Gate Yard", "renderer": "terrain",
                "continuous": { "bounds": { "min": [0, 0, -2], "max": [16, 16, 10] } },
                "terrain": {
                  "size": [16, 16], "cell_size": 1.0, "surfaces": "gate_surf",
                  "heights": { "image": "heights", "low": 0.0, "high": 1.0 },
                  "grounds": [{ "id": "stone", "surface": "stone" }]
                },
                "cube_objects": [
                  {
                    "id": "gatehouse",
                    "pos": [8, 8, 0],
                    "ground_snap": true,
                    "parts": [
                      { "id": "wall", "cube_object": "wall_co", "solid": true },
                      { "id": "barricade", "cube_object": "barricade_co", "solid": true, "when": "campaign.var.door_blocked" }
                    ]
                  }
                ],
                "entries": { "start": { "at": [8, 10], "facing": "north", "pos": [8.0, 10.5, 0.25], "yaw": 0 } }
              },
              { "type": "campaign", "id": "run", "name": "Gate Run", "party": { "min": 1, "max": 4 }, "starting_party": ["hero"], "start": { "area": "gate", "entry": "start" } }
            ]
            """);

        (int valCode, string valOut) = CampaignTests.Run(scratch, "module", "validate", campDir, "--modules", repoModules, "--modules", Rules.FixturesRoot);
        Assert.True(valCode == 0, valOut);

        List<string> containers = new[]
        {
            Path.Combine(repoModules, "classic"),
            Path.Combine(Rules.FixturesRoot, "test-art"),
            campDir,
        }.Select(path => EngineContentTests.Pack(path, scratch)).ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("when-barricade", "9").Succeeded);

            CampaignRunner runner = session.Runner!;
            CampaignState state = runner.State;
            Definition gate = state.Area;
            AreaTerrain terrain = AreaTerrain.Of(runner.Rules, runner, gate);
            double eyeY = terrain.GroundAt(8.0, 8.0) + 1.0;

            using SceneView sceneView = new(engine, library);
            sceneView.Show(session);

            // 1. While door_blocked == true: barricade is visible AND blocks a ray through the doorway!
            Assert.Equal(true, sceneView.CubeStructures.IsPartVisible("gatehouse", "wall"));
            Assert.Equal(true, sceneView.CubeStructures.IsPartVisible("gatehouse", "barricade"));
            ISpatialSession spatial = runner.ActiveCollisionSession(gate)!;
            SpatialSegmentHit blockedRay = spatial.CastSegment(new SpatialVec3(8.0, eyeY, 10.0), new SpatialVec3(8.0, eyeY, 6.0));
            Assert.True(blockedRay.Hit, "Expected solid when-guarded doorway barricade to block segment while guard is true.");

            // 2. Clear door_blocked in place (without leaving the area): BOTH visual and live collision clear!
            state.Variables["door_blocked"] = new RustyTales.Kernel.Expressions.Value(RustyTales.Kernel.Expressions.ExprType.Boolean, 0, false, string.Empty);
            sceneView.Show(session);
            spatial = runner.ActiveCollisionSession(gate)!;

            Assert.Equal(true, sceneView.CubeStructures.IsPartVisible("gatehouse", "wall"));
            Assert.Null(sceneView.CubeStructures.IsPartVisible("gatehouse", "barricade"));
            SpatialSegmentHit clearedRay = spatial.CastSegment(new SpatialVec3(8.0, eyeY, 10.0), new SpatialVec3(8.0, eyeY, 6.0));
            Assert.False(clearedRay.Hit, "Expected doorway segment to pass once when-guarded barricade is cleared in place.");
            // Side wall remains solid!
            SpatialSegmentHit sideWallRay = spatial.CastSegment(new SpatialVec3(7.3, eyeY, 10.0), new SpatialVec3(7.3, eyeY, 6.0));
            Assert.True(sideWallRay.Hit, "Expected permanent side wall to remain solid after clearing conditional barricade.");

            // 3. Re-enable door_blocked in place: BOTH visual and live collision return via incremental residency update!
            state.Variables["door_blocked"] = new RustyTales.Kernel.Expressions.Value(RustyTales.Kernel.Expressions.ExprType.Boolean, 0, true, string.Empty);
            sceneView.Show(session);
            spatial = runner.ActiveCollisionSession(gate)!;

            Assert.Equal(true, sceneView.CubeStructures.IsPartVisible("gatehouse", "barricade"));
            SpatialSegmentHit reblockedRay = spatial.CastSegment(new SpatialVec3(8.0, eyeY, 10.0), new SpatialVec3(8.0, eyeY, 6.0));
            Assert.True(reblockedRay.Hit, "Expected doorway segment to be blocked again once when-guarded barricade is re-enabled.");
        });
    }
}
