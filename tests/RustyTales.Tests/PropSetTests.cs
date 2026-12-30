using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Generation;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Generation;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// Reusable tagged <c>prop_set</c> catalogs, multi-parent <c>extends</c> merging,
/// hand-authored area <c>prop_sets</c> / <c>props[].prop</c> / <c>meshes</c>,
/// <c>place_props</c> room-tag and anchor matching, and Engine rendering of all three
/// backing forms (<c>shapes</c>, breakable <c>.cubeobject</c>, and static <c>.glb</c>) (#12816).
/// </summary>
public sealed class PropSetTests
{
    private const string CrateCubeObject =
        """{"id":"crate","cellSize":0.0625,"stands":"floor","surfaces":["iron","oak"],"looks":[{"surface":0},{"surface":1}],"bodies":[{"size":[4,4,4],"corner":[-2,0,-2],"runs":[[5,1],[2,2],[2,1],[2,2],[6,1],[2,2],[1,1],[8,2],[1,1],[2,2],[2,1],[2,2],[1,1],[8,2],[1,1],[2,2],[6,1],[2,2],[2,1],[2,2],[5,1]]}]}""";

    private static readonly string RepoModules = Path.Combine(Rules.RepositoryRoot, "modules");

    private static readonly string SampleGlb = Path.Combine(
        Rules.FixturesRoot, "test-rig-art", "models", "clockwork_sentinel.glb");

    [Fact]
    public void PropSetValidationAndExtendsMergesEntryByEntry()
    {
        using TempModules modules = new();
        string dir = modules.Module("ps-valid", "extension", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "wall.png"), TestFiles.SolidPng(4, 4, 120, 120, 120));
        File.WriteAllText(Path.Combine(dir, "crate.cubeobject"), CrateCubeObject);
        File.Copy(SampleGlb, Path.Combine(dir, "statue.glb"));

        File.WriteAllText(Path.Combine(dir, "content.json"), """
        [
          { "type": "asset", "id": "wall_tex", "media": "image", "file": "wall.png" },
          { "type": "asset", "id": "crate_co", "media": "cube_object", "file": "crate.cubeobject" },
          { "type": "asset", "id": "statue_glb", "media": "mesh", "file": "statue.glb" },
          {
            "type": "surface_set",
            "id": "stone_set",
            "surfaces": {
              "stone": { "texture": "wall_tex", "size": [1, 1] },
              "oak": { "texture": "wall_tex", "size": [1, 1] },
              "iron": { "texture": "wall_tex", "size": [1, 1] },
              "lamp": { "texture": "wall_tex", "size": [1, 1], "glow": "#ffdd88", "tones": {} }
            }
          },
          { "type": "event", "id": "crate_broke", "kind": "text", "text": "The crate splinters!" },
          {
            "type": "prop_set",
            "id": "base_props",
            "surfaces": "stone_set",
            "props": {
              "crate": {
                "name": "Wooden Crate",
                "tags": ["universal"],
                "anchor": "floor",
                "spacing": 1,
                "weight": 2,
                "object": "crate_co",
                "materials": { "oak": "oak", "iron": "iron" },
                "on_break": "crate_broke"
              },
              "statue": {
                "name": "Stone Sentinel",
                "tags": ["crypt"],
                "anchor": "alcove",
                "breakable": true,
                "mesh": "statue_glb",
                "scale": 0.5
              },
              "lantern": {
                "tags": ["universal"],
                "anchor": "ceiling",
                "shapes": [{ "min": [-0.15, -0.15, 0], "max": [0.15, 0.15, 0.25], "surface": "lamp" }],
                "light": { "at": [0, 0, 0.25], "color": "#ffdd88", "intensity": 2, "range": 4, "spent": { "lamp": "stone" } }
              }
            }
          },
          {
            "type": "prop_set",
            "id": "lab_props",
            "extends": ["base_props"],
            "surfaces": "stone_set",
            "props": {
              "crate": {
                "name": "Reinforced Lab Crate",
                "tags": ["lab", "universal"],
                "anchor": "floor",
                "object": "crate_co",
                "scale": 1.25
              },
              "lab_pillar": {
                "tags": ["lab"],
                "anchor": "floor",
                "breakable": false,
                "shapes": [{ "min": [-0.2, -0.2, 0], "max": [0.2, 0.2, 0.8], "surface": "stone" }]
              }
            }
          }
        ]
        """);

        ModuleSet set = ModuleLoader.Load(dir, [modules.Root, .. Rules.TestSearchPaths]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));
        RuleSet rules = set.Rules!;
        Definition labDef = rules.Find(VoxelDomain.PropSet, "ps-valid:lab_props", out _)!;
        PropSet lab = PropSet.Read(rules, labDef);

        // Inherited from base_props + overridden crate + added lab_pillar.
        Assert.Equal(4, lab.Props.Count);
        Assert.Equal("Reinforced Lab Crate", lab.Props["crate"].Name);
        Assert.Equal(1.25, lab.Props["crate"].Scale);
        Assert.Equal(PropBackingKind.CubeObject, lab.Props["crate"].Backing);

        // Static mesh ignores breakable: true -> Breakable is false.
        Assert.Equal(PropBackingKind.Mesh, lab.Props["statue"].Backing);
        Assert.False(lab.Props["statue"].Breakable);
        Assert.Equal(0.5, lab.Props["statue"].Scale);

        // Shapes + light inherited cleanly.
        Assert.Equal(PropBackingKind.Shapes, lab.Props["lantern"].Backing);
        Assert.Equal("ceiling", lab.Props["lantern"].Anchor);
        Assert.NotNull(lab.Props["lantern"].Light);

        Assert.False(lab.Props["lab_pillar"].Breakable);
    }

    [Fact]
    public void PropSetValidation_RejectsInvalidBackingsAndOptions()
    {
        using TempModules modules = new();
        string dir = modules.Module("ps-bad", "campaign", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "wall.png"), TestFiles.SolidPng(4, 4, 120, 120, 120));
        File.WriteAllText(Path.Combine(dir, "crate.cubeobject"), CrateCubeObject);
        File.Copy(SampleGlb, Path.Combine(dir, "statue.glb"));

        File.WriteAllText(Path.Combine(dir, "content.json"), """
        [
          { "type": "asset", "id": "wall_tex", "media": "image", "file": "wall.png" },
          { "type": "asset", "id": "crate_co", "media": "cube_object", "file": "crate.cubeobject" },
          { "type": "asset", "id": "statue_glb", "media": "mesh", "file": "statue.glb" },
          { "type": "event", "id": "ev", "kind": "text", "text": "Boom" },
          {
            "type": "surface_set",
            "id": "stone_set",
            "surfaces": { "stone": { "texture": "wall_tex", "size": [1, 1] } }
          },
          {
            "type": "prop_set",
            "id": "bad_props",
            "surfaces": "stone_set",
            "props": {
              "none": { "tags": ["universal"] },
              "both": { "object": "crate_co", "mesh": "statue_glb" },
              "mesh_break": { "mesh": "statue_glb", "on_break": "ev", "scale": 0 },
              "bad_surf": { "shapes": [{ "min": [0, 0, 0], "max": [0.2, 0.2, 0.2], "surface": "missing" }], "materials": { "a": "stone" } },
              "bad_mat": { "object": "crate_co", "materials": { "oak": "missing" }, "weight": 0, "footprint": [0, 1] }
            }
          }
        ]
        """);

        ModuleSet set = ModuleLoader.Load(dir, [modules.Root, .. Rules.TestSearchPaths]);
        Assert.False(set.IsValid);
        Assert.Contains(set.Diagnostics, d => d.Message.Contains("exactly one backing form", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Message.Contains("non-breakable and do not trigger", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Message.Contains("scale must be greater than 0", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Message.Contains("not a surface of ps-bad:stone_set", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Message.Contains("\"materials\" remap is only valid", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Message.Contains("weight must be greater than 0", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Message.Contains("footprint is [width, depth]", StringComparison.Ordinal));
    }

    [Fact]
    public void HandAuthoredAreaPropSet_ResolvesAllThreeBackingsAndRendersInEngine()
    {
        using TempModules modules = new();
        string campDir = modules.Module(
            "ps-area",
            "campaign",
            requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        modules.Write("ps-area/module.json", """
            {
              "format": 1, "id": "ps-area", "kind": "campaign", "version": "0.1.0", "title": "Prop Set Area",
              "provenance": "Test fixture.",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "test-art", "version": "^0.1.0" }],
              "scripts": { "files": ["scripts/main.ts"] }
            }
            """);
        File.WriteAllBytes(Path.Combine(campDir, "wall.png"), TestFiles.SolidPng(4, 4, 150, 140, 130));
        File.WriteAllText(Path.Combine(campDir, "crate.cubeobject"), CrateCubeObject);
        File.Copy(SampleGlb, Path.Combine(campDir, "statue.glb"));

        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
        [
          { "type": "asset", "id": "wall_tex", "media": "image", "file": "wall.png" },
          { "type": "asset", "id": "crate_co", "media": "cube_object", "file": "crate.cubeobject" },
          { "type": "asset", "id": "statue_glb", "media": "mesh", "file": "statue.glb" },
          {
            "type": "surface_set",
            "id": "stone_set",
            "surfaces": {
              "stone": { "texture": "wall_tex", "size": [1, 1] },
              "oak": { "texture": "wall_tex", "size": [1, 1], "density": 500 },
              "iron": { "texture": "wall_tex", "size": [1, 1], "density": 2500 },
              "lamp": { "texture": "wall_tex", "size": [1, 1], "glow": "#ffeeaa" }
            }
          },
          { "type": "variable", "id": "crate_broken", "value_type": "boolean", "initial": "false" },
          {
            "type": "event",
            "id": "on_crate_break",
            "kind": "set",
            "variable": "crate_broken",
            "value": "true"
          },
          { "type": "character", "id": "hero", "name": "Hero", "race": "classic:human", "stats": { "str": 14, "dex": 12, "con": 12, "int": 10, "wis": 10, "cha": 10 }, "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } }, "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] } },
          {
            "type": "prop_set",
            "id": "room_props",
            "surfaces": "stone_set",
            "props": {
              "pillar": {
                "tags": ["universal"],
                "breakable": false,
                "shapes": [{ "min": [-0.2, -0.2, 0], "max": [0.2, 0.2, 0.5], "surface": "stone" }]
              },
              "lamp_prop": {
                "tags": ["universal"],
                "anchor": "ceiling",
                "shapes": [{ "min": [-0.15, -0.15, 0], "max": [0.15, 0.15, 0.2], "surface": "lamp" }],
                "light": { "at": [0, 0, 0.2], "color": "#ffeeaa", "intensity": 2, "range": 5 }
              },
              "wood_crate": {
                "tags": ["universal"],
                "object": "crate_co",
                "scale": 1.0,
                "on_break": "on_crate_break"
              },
              "statue": {
                "tags": ["universal"],
                "mesh": "statue_glb",
                "scale": 0.4
              }
            }
          },
          {
            "type": "area",
            "id": "hall",
            "name": "Prop Hall",
            "view": "first_person",
            "renderer": "voxels",
            "clock": { "mode": "real_time" },
            "map": [
              "+--+--+--+--+--+",
              "|              |",
              "+  +  +  +  +  +",
              "|              |",
              "+  +  +  +  +  +",
              "|              |",
              "+--+--+--+--+--+"
            ],
            "entries": { "start": { "at": [1, 1], "facing": "east" } },
            "voxels": {
              "surfaces": "stone_set",
              "walls": "stone",
              "floors": "stone",
              "ceilings": "stone",
              "breakable": true,
              "prop_sets": ["room_props"],
              "prop_shapes": {
                "legacy_box": [{ "min": [-0.2, -0.2, 0], "max": [0.2, 0.2, 0.3], "surface": "oak" }]
              },
              "props": [
                { "shape": "legacy_box", "at": [0, 0] },
                { "prop": "pillar", "at": [2, 0] },
                { "prop": "lamp_prop", "at": [2, 1] },
                { "id": "hall_crate", "prop": "wood_crate", "at": [3, 1], "yaw": 45 },
                { "prop": "statue", "at": [3, 2], "yaw": 180 }
              ]
            }
          },
          {
            "type": "campaign",
            "id": "demo",
            "name": "Prop Set Demo",
            "party": { "min": 1, "max": 4 },
            "starting_party": ["hero"],
            "start": { "area": "hall", "entry": "start" }
          }
        ]
        """);

        modules.Write("ps-area/scripts/main.ts", """
            command("smash-crate", () => {
              op({ op: "carve_voxels", pos: { x: 3.5, y: 1.5, z: 0.125 }, radius_voxels: 4.0 });
            });
            """);

        (int valCode, string valOut) = CampaignTests.Run(modules, "module", "validate", campDir, "--modules", RepoModules, "--modules", Rules.FixturesRoot);
        Assert.True(valCode == 0, valOut);

        ModuleSet loadedSet = ModuleLoader.Load(campDir, [modules.Root, .. Rules.TestSearchPaths]);
        Assert.True(loadedSet.IsValid, string.Join("\n", loadedSet.Diagnostics.Select(d => d.ToString())));
        RuleSet rules = loadedSet.Rules!;
        Definition areaDef = rules.Find(DefinitionTypes.Area, "ps-area:hall", out _)!;
        AreaVoxels voxels = AreaVoxels.Read(rules, areaDef, 5, 3);

        // 3 voxel-shape props (legacy_box + pillar + lamp_prop), 1 cube_object (wood_crate), 1 static mesh (statue).
        Assert.Equal(3, voxels.Props.Count);
        Assert.Single(voxels.PropLamps);
        Assert.Single(voxels.Objects);
        Assert.Equal("props", voxels.Objects[0].SourceList);
        Assert.Equal(3, voxels.Objects[0].Index);
        Assert.True(voxels.Objects[0].TellsBreak);
        Assert.Single(voxels.Meshes);
        Assert.Equal(180.0, voxels.Meshes[0].YawDegrees);
        Assert.Equal(0.4, voxels.Meshes[0].Scale);

        // Unbreakable shapes prop is protected in IsBreakableProtected.
        VoxelProp pillar = Assert.Single(voxels.Props, p => p.Shape == "pillar");
        Assert.False(pillar.Breakable);
        (int px, int py, int pz) = VoxelProps.PlacesOf(voxels, pillar).Keys.First();
        Assert.True(voxels.IsBreakableProtected(px, py, pz));

        // Render all three backing forms in headless Engine and blast the prop_set cube_object.
        List<string> containers = new[]
        {
            Path.Combine(RepoModules, "classic"),
            Path.Combine(Rules.FixturesRoot, "test-art"),
            campDir,
        }.Select(path => EngineContentTests.Pack(path, modules)).ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("ps-area", "99").Succeeded);

            CampaignRunner runner = session.Runner!;
            CampaignState state = runner.State;
            Definition area = runner.Rules.Find(DefinitionTypes.Area, "ps-area:hall", out _)!;

            SceneIds ids = new();
            SceneArt art = new(engine, library);
            using VoxelAreaRenderer renderer = new(new SceneServices(engine, ids, art));
            AreaScene SceneFor(CampaignRunner r, Definition a) =>
                GameAreaScene.Create(r.Rules, session.Set!, r, a, AreaViewMode.FirstPerson, dark: false, r.Lighting.EvaluateLighting(a));
            SceneFacts facts = new([], []);

            renderer.Show(SceneFor(runner, area), facts);
            Assert.Equal(1, renderer.ActiveCubeObjectCount);
            Assert.Equal(1, renderer.ActiveMeshPropCount);
            Assert.NotEmpty(facts.Appearances);

            // Carve the cube_object placed via prop_set -> triggers inherited on_break event.
            runner.Execute("smash-crate", DeterministicRandom.Shared);
            renderer.Show(SceneFor(runner, area), new SceneFacts([], []));
            renderer.Step(0.05f);
            runner.Advance(20, DeterministicRandom.Shared);
            Assert.True(state.Variables["crate_broken"].Boolean);
        });
    }

    [Fact]
    public void GeneratorPlaceProps_MatchesRoomTagsAnchorsAndEmitsCompactArea()
    {
        using TempModules modules = new();
        string dir = modules.Module("ps-gen", "extension", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "wall.png"), TestFiles.SolidPng(4, 4, 140, 140, 140));
        File.WriteAllText(Path.Combine(dir, "crate.cubeobject"), CrateCubeObject);
        File.Copy(SampleGlb, Path.Combine(dir, "statue.glb"));

        File.WriteAllText(Path.Combine(dir, "content.json"), """
        [
          { "type": "asset", "id": "wall_tex", "media": "image", "file": "wall.png" },
          { "type": "asset", "id": "crate_co", "media": "cube_object", "file": "crate.cubeobject" },
          { "type": "asset", "id": "statue_glb", "media": "mesh", "file": "statue.glb" },
          {
            "type": "surface_set",
            "id": "stone_set",
            "surfaces": {
              "stone": { "texture": "wall_tex", "size": [1, 1] },
              "oak": { "texture": "wall_tex", "size": [1, 1] },
              "iron": { "texture": "wall_tex", "size": [1, 1] },
              "lamp": { "texture": "wall_tex", "size": [1, 1], "glow": "#88eeff", "tones": {} }
            }
          },
          {
            "type": "prop_set",
            "id": "multi_theme_props",
            "surfaces": "stone_set",
            "props": {
              "lab_console": {
                "tags": ["lab"],
                "anchor": "wall",
                "weight": 4,
                "object": "crate_co"
              },
              "lab_lamp": {
                "tags": ["lab"],
                "anchor": "ceiling",
                "weight": 3,
                "shapes": [{ "min": [-0.15, -0.15, 0], "max": [0.15, 0.15, 0.2], "surface": "lamp" }],
                "light": { "at": [0, 0, 0.2], "color": "#88eeff", "intensity": 2, "range": 4 }
              },
              "cave_statue": {
                "tags": ["cave"],
                "anchor": "corner",
                "weight": 5,
                "mesh": "statue_glb",
                "scale": 0.4
              },
              "crate_univ": {
                "tags": ["universal"],
                "anchor": "floor",
                "spacing": 2,
                "weight": 1,
                "shapes": [{ "min": [-0.2, -0.2, 0], "max": [0.2, 0.2, 0.3], "surface": "oak" }]
              }
            }
          },
          {
            "type": "fragment",
            "id": "lab_room",
            "role": "start",
            "tags": ["lab"],
            "rows": [
              "#######",
              "#.....#",
              "#.E...#",
              "#.....#",
              "#.....#",
              "#.....#",
              "###.###"
            ],
            "legend": { "#": "rock", ".": "floor", "E": "floor" },
            "features": { "E": "entry" },
            "ports": [{ "edge": "south", "offset": 3, "width": 1 }]
          },
          {
            "type": "fragment",
            "id": "cave_room",
            "role": "exit",
            "tags": ["cave"],
            "rows": [
              "###.###",
              "#.....#",
              "#.....#",
              "#..X..#",
              "#.....#",
              "#.....#",
              "#######"
            ],
            "legend": { "#": "rock", ".": "floor", "X": "floor" },
            "features": { "X": "exit" },
            "ports": [{ "edge": "north", "offset": 3, "width": 1 }]
          },
          {
            "type": "generator",
            "id": "themed_level",
            "size": [17, 25],
            "terrain": {
              "rock": { "glyph": "#", "solid": true },
              "floor": { "glyph": "." }
            },
            "attempts": 5,
            "layers": [
              {
                "id": "blocks",
                "step": "assemble_blocks",
                "mode": "snap",
                "origin": [5, 2],
                "count": "2",
                "rotate": false,
                "doors": "1",
                "start": "lab_room",
                "fragments": [
                  { "fragment": "lab_room", "role": "start", "min": "1", "max": "1" },
                  { "fragment": "cave_room", "role": "exit", "min": "1", "max": "1" }
                ]
              },
              { "id": "path", "step": "mark_path", "from": "entry", "to": "exit", "channel": "main_path" },
              {
                "id": "furnish",
                "step": "place_props",
                "prop_sets": ["multi_theme_props"],
                "count": "16",
                "spacing": 2,
                "avoid_channels": ["main_path"]
              }
            ],
            "require": [{ "connected": ["entry", "exit"] }],
            "emit": {
              "view": "first_person",
              "area": {
                "name": "Themed Level",
                "renderer": "voxels",
                "voxels": {
                  "surfaces": "stone_set",
                  "walls": "stone",
                  "floors": "stone",
                  "ceilings": "stone",
                  "breakable": true
                }
              },
              "entries": { "start": "entry" }
            }
          }
        ]
        """);

        ModuleSet set = ModuleLoader.Load(dir, [modules.Root, .. Rules.TestSearchPaths]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));
        RuleSet rules = set.Rules!;
        Definition gen = rules.Find(DefinitionTypes.Generator, "ps-gen:themed_level", out _)!;

        // Deterministic across two runs with the same seed.
        GenResult run1 = GeneratorRunner.Run(rules, new GenRequest(gen, 12345), DeterministicRandom.Shared);
        GenResult run2 = GeneratorRunner.Run(rules, new GenRequest(gen, 12345), DeterministicRandom.Shared);
        Assert.Equal(run1.Canvas.PlacedProps, run2.Canvas.PlacedProps);
        Assert.NotEmpty(run1.Canvas.PlacedProps);

        // Verify room-tag matching, path/feature avoidance, and anchor constraints.
        foreach (GenPlacedProp placed in run1.Canvas.PlacedProps)
        {
            Assert.Equal(0, run1.Canvas.ChannelAt("main_path", placed.X, placed.Y));
            Assert.Null(run1.Canvas.FeatureAt(placed.X, placed.Y));

            bool isLab = run1.Canvas.ChannelAt("tag_lab", placed.X, placed.Y) > 0;
            bool isCave = run1.Canvas.ChannelAt("tag_cave", placed.X, placed.Y) > 0;
            if (placed.PropId is "lab_console" or "lab_lamp")
            {
                Assert.True(isLab, $"Expected {placed.PropId} in lab room.");
                Assert.False(isCave);
            }
            else if (placed.PropId == "cave_statue")
            {
                Assert.True(isCave, "Expected cave_statue in cave room.");
                Assert.False(isLab);
            }
        }

        Assert.Contains(run1.Canvas.PlacedProps, p => p.PropId is "lab_console" or "lab_lamp");
        Assert.Contains(run1.Canvas.PlacedProps, p => p.PropId == "cave_statue");

        // Emit generated area and confirm compact prop_sets/props JSON (no copy-pasted prop_shapes)
        // resolves cleanly into AreaVoxels with all backing forms!
        GeneratedArea generated = GeneratedAreas.Make(rules, gen, 12345, GenRequest.DefaultInstance, new Dictionary<string, decimal>());
        JsonElement emittedVoxels = generated.Area.Json.GetProperty("voxels");
        Assert.True(emittedVoxels.TryGetProperty("prop_sets", out JsonElement emittedSets));
        Assert.Contains(emittedSets.EnumerateArray().Select(s => s.GetString()), id => id == "ps-gen:multi_theme_props");
        Assert.False(emittedVoxels.TryGetProperty("prop_shapes", out _));
        Assert.True(emittedVoxels.TryGetProperty("props", out JsonElement emittedProps));
        Assert.Equal(run1.Canvas.PlacedProps.Count, emittedProps.GetArrayLength());

        RuleSet withGen = rules.With([generated.Area]);
        AreaMap map = AreaMap.Parse(generated.Area.Json.GetProperty("map").EnumerateArray().Select(r => r.GetString()!).ToList(), [])!;
        AreaVoxels areaVoxels = AreaVoxels.Read(withGen, generated.Area, map.Width, map.Height);
        Assert.Equal(run1.Canvas.PlacedProps.Count, areaVoxels.Props.Count + areaVoxels.Objects.Count + areaVoxels.Meshes.Count);
        Assert.True(areaVoxels.Meshes.Count >= 1, "Expected at least one cave_statue static .glb mesh prop.");
    }

    [Fact]
    public void ReferencedIncompletePropSetEntry_ReportsDiagnosticWithoutThrowing()
    {
        // R12816-2: incomplete prop entry (no backing) referenced by an area's prop_sets must diagnose cleanly without throwing.
        using TempModules modules = new();
        string dir = modules.Module("ps-inc", "extension", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "wall.png"), TestFiles.SolidPng(4, 4, 120, 120, 120));
        File.WriteAllText(Path.Combine(dir, "content.json"), """
        [
          { "type": "asset", "id": "wall_tex", "media": "image", "file": "wall.png" },
          { "type": "surface_set", "id": "stone_set", "surfaces": { "stone": { "texture": "wall_tex", "size": [1, 1] } } },
          {
            "type": "prop_set",
            "id": "broken_set",
            "props": {
              "crate": { "tags": ["universal"] }
            }
          },
          {
            "type": "area",
            "id": "room",
            "name": "Room",
            "view": "first_person",
            "renderer": "voxels",
            "map": ["+--+--+", "|     |", "+--+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "east" } },
            "voxels": {
              "surfaces": "stone_set",
              "walls": "stone",
              "floors": "stone",
              "prop_sets": ["broken_set"],
              "props": [{ "prop": "crate", "at": [1, 0] }]
            }
          }
        ]
        """);

        ModuleSet set = ModuleLoader.Load(dir, [modules.Root, .. Rules.TestSearchPaths]);
        Assert.False(set.IsValid);
        Assert.Contains(set.Diagnostics, d => d.Rule == "prop_set" && d.Message.Contains("exactly one backing form", StringComparison.Ordinal));
    }

    [Fact]
    public void CubeObjectPropMaterialOverride_AllowsRemappingToAreaSurfaces()
    {
        // R12816-3: overriding a catalog material mapping (oak -> pine) in a pine-only area validates cleanly; missing override fails.
        using TempModules modules = new();
        string okDir = modules.Module("ps-mat-ok", "extension", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(okDir, "wall.png"), TestFiles.SolidPng(4, 4, 120, 120, 120));
        File.WriteAllText(Path.Combine(okDir, "crate.cubeobject"), CrateCubeObject);
        File.WriteAllText(Path.Combine(okDir, "content.json"), """
        [
          { "type": "asset", "id": "wall_tex", "media": "image", "file": "wall.png" },
          { "type": "asset", "id": "crate_co", "media": "cube_object", "file": "crate.cubeobject" },
          { "type": "surface_set", "id": "pine_set", "surfaces": { "pine": { "texture": "wall_tex", "size": [1, 1] } } },
          {
            "type": "prop_set",
            "id": "shared_props",
            "props": {
              "crate": { "object": "crate_co", "materials": { "oak": "oak_default", "iron": "pine" } }
            }
          },
          {
            "type": "area",
            "id": "pine_room",
            "name": "Pine Room",
            "view": "first_person",
            "renderer": "voxels",
            "map": ["+--+--+", "|     |", "+--+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "east" } },
            "voxels": {
              "surfaces": "pine_set",
              "walls": "pine",
              "floors": "pine",
              "prop_sets": ["shared_props"],
              "props": [{ "prop": "crate", "at": [1, 0], "materials": { "oak": "pine" } }]
            }
          }
        ]
        """);

        ModuleSet okSet = ModuleLoader.Load(okDir, [modules.Root, .. Rules.TestSearchPaths]);
        Assert.True(okSet.IsValid, string.Join("\n", okSet.Diagnostics.Select(d => d.ToString())));

        // Without the override, oak_default is rejected in pine_set.
        string badDir = modules.Module("ps-mat-bad", "extension", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(badDir, "wall.png"), TestFiles.SolidPng(4, 4, 120, 120, 120));
        File.WriteAllText(Path.Combine(badDir, "crate.cubeobject"), CrateCubeObject);
        File.WriteAllText(Path.Combine(badDir, "content.json"), """
        [
          { "type": "asset", "id": "wall_tex", "media": "image", "file": "wall.png" },
          { "type": "asset", "id": "crate_co", "media": "cube_object", "file": "crate.cubeobject" },
          { "type": "surface_set", "id": "pine_set", "surfaces": { "pine": { "texture": "wall_tex", "size": [1, 1] } } },
          {
            "type": "prop_set",
            "id": "shared_props",
            "props": {
              "crate": { "object": "crate_co", "materials": { "oak": "oak_default" } }
            }
          },
          {
            "type": "area",
            "id": "pine_room",
            "name": "Pine Room",
            "view": "first_person",
            "renderer": "voxels",
            "map": ["+--+--+", "|     |", "+--+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "east" } },
            "voxels": {
              "surfaces": "pine_set",
              "walls": "pine",
              "floors": "pine",
              "prop_sets": ["shared_props"],
              "props": [{ "prop": "crate", "at": [1, 0] }]
            }
          }
        ]
        """);

        ModuleSet badSet = ModuleLoader.Load(badDir, [modules.Root, .. Rules.TestSearchPaths]);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Message.Contains("oak_default", StringComparison.Ordinal));
    }

    [Fact]
    public void PropSetIdentityValidation_CatchesDuplicateObjectIdsAndCollidingInheritedBreaksWhileDistinguishingFloorAndCeiling()
    {
        // R12816-4: duplicate cube-object IDs across props & objects are caught; colliding inherited floor on_break is caught;
        // floor + ceiling shapes props with inherited on_break in the same cell get distinct keys and pass cleanly.
        using TempModules modules = new();
        string badDir = modules.Module("ps-id-bad", "extension", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(badDir, "wall.png"), TestFiles.SolidPng(4, 4, 120, 120, 120));
        File.WriteAllText(Path.Combine(badDir, "crate.cubeobject"), CrateCubeObject);
        File.WriteAllText(Path.Combine(badDir, "content.json"), """
        [
          { "type": "asset", "id": "wall_tex", "media": "image", "file": "wall.png" },
          { "type": "asset", "id": "crate_co", "media": "cube_object", "file": "crate.cubeobject" },
          { "type": "surface_set", "id": "stone_set", "surfaces": { "stone": { "texture": "wall_tex", "size": [1, 1] } } },
          { "type": "event", "id": "ev", "kind": "text", "text": "Broke!" },
          {
            "type": "prop_set",
            "id": "p",
            "surfaces": "stone_set",
            "props": {
              "crate": { "object": "crate_co", "on_break": "ev" },
              "box": { "shapes": [{ "min": [-0.2, -0.2, 0], "max": [0.2, 0.2, 0.3], "surface": "stone" }], "on_break": "ev" }
            }
          },
          {
            "type": "area",
            "id": "room",
            "name": "Room",
            "view": "first_person",
            "renderer": "voxels",
            "map": ["+--+--+--+", "|        |", "+--+--+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "east" } },
            "voxels": {
              "surfaces": "stone_set",
              "walls": "stone",
              "floors": "stone",
              "prop_sets": ["p"],
              "props": [
                { "id": "shared_id", "prop": "crate", "at": [0, 0] },
                { "id": "shared_id", "prop": "crate", "at": [1, 0] },
                { "id": "cross_id", "prop": "crate", "at": [2, 0] },
                { "prop": "box", "at": [1, 0] },
                { "prop": "box", "at": [1, 0] }
              ],
              "objects": [
                { "id": "cross_id", "object": "crate_co", "at": [2, 0] }
              ]
            }
          }
        ]
        """);

        ModuleSet badSet = ModuleLoader.Load(badDir, [modules.Root, .. Rules.TestSearchPaths]);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Message.Contains("Duplicate cube object id 'shared_id'", StringComparison.Ordinal));
        Assert.Contains(badSet.Diagnostics, d => d.Message.Contains("Duplicate cube object id 'cross_id'", StringComparison.Ordinal));
        Assert.Contains(badSet.Diagnostics, d => d.Message.Contains("shares the same break identity", StringComparison.Ordinal));

        // Floor + ceiling inherited on_break in the SAME cell are distinct and valid.
        string okDir = modules.Module("ps-id-ok", "extension", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(okDir, "wall.png"), TestFiles.SolidPng(4, 4, 120, 120, 120));
        File.WriteAllText(Path.Combine(okDir, "content.json"), """
        [
          { "type": "asset", "id": "wall_tex", "media": "image", "file": "wall.png" },
          { "type": "surface_set", "id": "stone_set", "surfaces": { "stone": { "texture": "wall_tex", "size": [1, 1] } } },
          { "type": "event", "id": "ev_floor", "kind": "text", "text": "Floor broke!" },
          { "type": "event", "id": "ev_ceil", "kind": "text", "text": "Ceiling broke!" },
          {
            "type": "prop_set",
            "id": "p",
            "surfaces": "stone_set",
            "props": {
              "floor_box": { "anchor": "floor", "shapes": [{ "min": [-0.2, -0.2, 0], "max": [0.2, 0.2, 0.3], "surface": "stone" }], "on_break": "ev_floor" },
              "ceil_lamp": { "anchor": "ceiling", "shapes": [{ "min": [-0.2, -0.2, 0], "max": [0.2, 0.2, 0.2], "surface": "stone" }], "on_break": "ev_ceil" }
            }
          },
          {
            "type": "area",
            "id": "room",
            "name": "Room",
            "view": "first_person",
            "renderer": "voxels",
            "map": ["+--+--+", "|     |", "+--+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "east" } },
            "voxels": {
              "surfaces": "stone_set",
              "walls": "stone",
              "floors": "stone",
              "prop_sets": ["p"],
              "props": [
                { "prop": "floor_box", "at": [1, 0] },
                { "prop": "ceil_lamp", "at": [1, 0] }
              ]
            }
          }
        ]
        """);

        ModuleSet okSet = ModuleLoader.Load(okDir, [modules.Root, .. Rules.TestSearchPaths]);
        Assert.True(okSet.IsValid, string.Join("\n", okSet.Diagnostics.Select(d => d.ToString())));
    }

    [Fact]
    public void PlaceProps_PreservesClearanceAndSpacingAcrossLayers_AndRotatesMultiCellFootprints()
    {
        // R12816-6: verify rotated footprint bounds match VoxelProps.Lay pivot for all 4 turns.
        Assert.Equal((4, 5, 4, 4), GenSteps.RotatedFootprintBounds(4, 4, 2, 1, 0));
        Assert.Equal((4, 4, 4, 5), GenSteps.RotatedFootprintBounds(4, 4, 2, 1, 1));
        Assert.Equal((3, 4, 4, 4), GenSteps.RotatedFootprintBounds(4, 4, 2, 1, 2));
        Assert.Equal((4, 4, 3, 4), GenSteps.RotatedFootprintBounds(4, 4, 2, 1, 3));

        // R12816-5 & R12816-6: Layer 1 places a clearance-1, spacing-3, [2,1] bench in an open room;
        // Layer 2 fills the room with default props and must respect Layer 1's clearance, spacing, and rotated cells.
        using TempModules modules = new();
        string dir = modules.Module("ps-layers", "extension", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "wall.png"), TestFiles.SolidPng(4, 4, 120, 120, 120));
        File.WriteAllText(Path.Combine(dir, "content.json"), """
        [
          { "type": "asset", "id": "wall_tex", "media": "image", "file": "wall.png" },
          { "type": "surface_set", "id": "stone_set", "surfaces": { "stone": { "texture": "wall_tex", "size": [1, 1] } } },
          {
            "type": "prop_set",
            "id": "hero_props",
            "surfaces": "stone_set",
            "props": {
              "big_bench": {
                "tags": ["universal"],
                "anchor": "floor",
                "footprint": [2, 1],
                "clearance": 1,
                "spacing": 3,
                "shapes": [{ "min": [-0.4, -0.3, 0], "max": [1.4, 0.3, 0.4], "surface": "stone" }]
              }
            }
          },
          {
            "type": "prop_set",
            "id": "filler_props",
            "surfaces": "stone_set",
            "props": {
              "small_box": {
                "tags": ["universal"],
                "anchor": "floor",
                "shapes": [{ "min": [-0.2, -0.2, 0], "max": [0.2, 0.2, 0.2], "surface": "stone" }]
              }
            }
          },
          {
            "type": "generator",
            "id": "open_hall",
            "size": [11, 11],
            "terrain": {
              "rock": { "glyph": "#", "solid": true },
              "floor": { "glyph": "." }
            },
            "layers": [
              { "id": "room", "step": "fill", "terrain": "floor", "where": "cell.x >= 1 and cell.x <= 9 and cell.y >= 1 and cell.y <= 9" },
              { "id": "entry", "step": "place", "feature": "entry", "where": "cell.x == 1 and cell.y == 1" },
              { "id": "l1", "step": "place_props", "prop_sets": ["hero_props"], "count": "1" },
              { "id": "l2", "step": "place_props", "prop_sets": ["filler_props"], "count": "80" }
            ],
            "emit": {
              "view": "first_person",
              "area": {
                "name": "Open Hall",
                "renderer": "voxels",
                "voxels": { "surfaces": "stone_set", "walls": "stone", "floors": "stone" }
              },
              "entries": { "start": "entry" }
            }
          }
        ]
        """);

        ModuleSet set = ModuleLoader.Load(dir, [modules.Root, .. Rules.TestSearchPaths]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));
        RuleSet rules = set.Rules!;
        Definition gen = rules.Find(DefinitionTypes.Generator, "ps-layers:open_hall", out _)!;

        GenResult result = GeneratorRunner.Run(rules, new GenRequest(gen, 777), DeterministicRandom.Shared);
        GenPlacedProp bench = Assert.Single(result.Canvas.PlacedProps, p => p.PropId == "big_bench");
        Assert.Equal(1, bench.Clearance);
        Assert.Equal(3, bench.Spacing);

        (int minX, int maxX, int minY, int maxY) = GenSteps.RotatedFootprintBounds(bench.X, bench.Y, bench.FootprintWidth, bench.FootprintDepth, bench.Turn);
        // Every rotated footprint cell and clearance cell must be inside the passable room.
        for (int cy = minY - bench.Clearance; cy <= maxY + bench.Clearance; cy++)
        {
            for (int cx = minX - bench.Clearance; cx <= maxX + bench.Clearance; cx++)
            {
                Assert.True(result.Canvas.Passable(cx, cy), $"Bench rotated cell/clearance ({cx},{cy}) overlapped solid rock.");
            }
        }

        // Layer 2 props must respect BOTH the rotated clearance rectangle AND spacing 3.
        List<GenPlacedProp> fillers = result.Canvas.PlacedProps.Where(p => p.PropId == "small_box").ToList();
        Assert.NotEmpty(fillers);
        foreach (GenPlacedProp filler in fillers)
        {
            bool insideBenchClearance = filler.X >= minX - bench.Clearance && filler.X <= maxX + bench.Clearance
                && filler.Y >= minY - bench.Clearance && filler.Y <= maxY + bench.Clearance;
            Assert.False(insideBenchClearance, $"Filler at ({filler.X},{filler.Y}) violated bench clearance [{minX - 1}..{maxX + 1}, {minY - 1}..{maxY + 1}].");
            int dist = Math.Max(Math.Abs(filler.X - bench.X), Math.Abs(filler.Y - bench.Y));
            Assert.True(dist >= 3, $"Filler at ({filler.X},{filler.Y}) violated bench spacing 3 from ({bench.X},{bench.Y}) (dist={dist}).");
        }
    }

    [Fact]
    public void StaticGlbMeshProp_BlocksMovementAndShotsWhileNonSolidAndPickupsPassThrough()
    {
        // R12816-1: solid static .glb statue blocks continuous movement & shots; solid: false and interactable pickup pass through.
        using TempModules modules = new();
        string campDir = modules.Module(
            "ps-solid",
            "campaign",
            requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(campDir, "wall.png"), TestFiles.SolidPng(4, 4, 140, 140, 140));
        File.Copy(SampleGlb, Path.Combine(campDir, "statue.glb"));

        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
        [
          { "type": "asset", "id": "wall_tex", "media": "image", "file": "wall.png" },
          { "type": "asset", "id": "statue_glb", "media": "mesh", "file": "statue.glb" },
          { "type": "surface_set", "id": "stone_set", "surfaces": { "stone": { "texture": "wall_tex", "size": [1, 1] } } },
          { "type": "event", "id": "pick_ev", "kind": "text", "text": "Picked up." },
          { "type": "character", "id": "hero", "name": "Hero", "race": "classic:human", "stats": { "str": 14, "dex": 12, "con": 12, "int": 10, "wis": 10, "cha": 10 }, "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } }, "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] } },
          {
            "type": "prop_set",
            "id": "statues",
            "props": {
              "solid_statue": { "mesh": "statue_glb", "scale": 1.0, "collider": [0.8, 0.8, 0.9] },
              "ghost_statue": { "mesh": "statue_glb", "scale": 1.0, "solid": false }
            }
          },
          {
            "type": "area",
            "id": "gallery",
            "name": "Statue Gallery",
            "view": "first_person",
            "renderer": "voxels",
            "clock": { "mode": "real_time" },
            "continuous": { "bounds": { "min": [0, 0, 0], "max": [5, 3, 2] }, "eye_height": 0.5 },
            "map": [
              "+--+--+--+--+--+",
              "|              |",
              "+  +  +  +  +  +",
              "|              |",
              "+  +  +  +  +  +",
              "|              |",
              "+--+--+--+--+--+"
            ],
            "entries": { "start": { "at": [0, 1], "facing": "east" } },
            "interactables": [
              { "id": "pickup_statue", "name": "Miniature", "pos": [2.5, 2.5, 0], "mesh": "statue_glb", "scale": 0.3, "event": "pick_ev" }
            ],
            "voxels": {
              "surfaces": "stone_set",
              "walls": "stone",
              "floors": "stone",
              "ceilings": "stone",
              "prop_sets": ["statues"],
              "props": [
                { "prop": "solid_statue", "at": [2, 1] },
                { "prop": "ghost_statue", "at": [2, 0] }
              ]
            }
          },
          {
            "type": "campaign",
            "id": "demo",
            "name": "Solid Statue Demo",
            "party": { "min": 1, "max": 4 },
            "starting_party": ["hero"],
            "start": { "area": "gallery", "entry": "start" }
          }
        ]
        """);

        List<string> containers = new[]
        {
            Path.Combine(RepoModules, "classic"),
            Path.Combine(Rules.FixturesRoot, "test-art"),
            campDir,
        }.Select(path => EngineContentTests.Pack(path, modules)).ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("ps-solid", "42").Succeeded);

            CampaignRunner runner = session.Runner!;
            Definition area = runner.Rules.Find(DefinitionTypes.Area, "ps-solid:gallery", out _)!;
            ISpatialSession spatial = runner.ActiveCollisionSession(area)!;

            // Shot through solid_statue at cell (2, 1) -> center (2.5, y=0.45, z=1.5) MUST hit!
            SpatialSegmentHit solidShot = spatial.CastSegment(new SpatialVec3(0.5, 0.45, 1.5), new SpatialVec3(4.5, 0.45, 1.5));
            Assert.True(solidShot.Hit, "Expected shot to be blocked by solid static .glb statue.");
            Assert.InRange(solidShot.Point.X, 1.9, 2.6);

            // Movement step straight east (+X, yaw = PI/2) through solid_statue MUST be stopped before center x=2.5!
            SpatialSessionOptions opts = new(
                ChunkSize: 32f,
                VoxelSize: 0.125f,
                Radius: 0.25f,
                Height: 0.7f,
                MaxSlopeDegrees: 45f,
                StepHeight: 0.2f,
                WalkSpeed: 4f,
                StrafeSpeed: 4f,
                JumpSpeed: 0f,
                Gravity: 14f,
                AirControl: 0.3f);
            SpatialStepResult solidMove = spatial.ProposeCharacterStep(
                new SpatialVec3(1.5, 0.36, 1.5),
                default,
                new SpatialStepCommand(1.0, 0.0, Math.PI * 0.5, 0.0, false, false, false, false, 0, 0, 0, 0.4),
                opts);
            Assert.True(solidMove.PositionAfter.X < 2.2, $"Expected solid statue to block movement, but reached X={solidMove.PositionAfter.X:0.###}.");

            // Shot and movement through solid: false ghost_statue at cell (2, 0) MUST pass cleanly!
            SpatialSegmentHit ghostShot = spatial.CastSegment(new SpatialVec3(0.5, 0.45, 0.5), new SpatialVec3(4.5, 0.45, 0.5));
            Assert.False(ghostShot.Hit, "Expected solid: false static .glb mesh to allow shots through.");
            SpatialStepResult ghostMove = spatial.ProposeCharacterStep(
                new SpatialVec3(1.5, 0.36, 0.5),
                default,
                new SpatialStepCommand(1.0, 0.0, Math.PI * 0.5, 0.0, false, false, false, false, 0, 0, 0, 0.4),
                opts);
            Assert.True(ghostMove.PositionAfter.X > 2.3, $"Expected solid: false mesh to allow movement through, but stopped at X={ghostMove.PositionAfter.X:0.###}.");

            // Shot through interactable pickup at cell (2, 2) MUST pass cleanly (pickups stay non-solid)!
            SpatialSegmentHit pickupShot = spatial.CastSegment(new SpatialVec3(0.5, 0.45, 2.5), new SpatialVec3(4.5, 0.45, 2.5));
            Assert.False(pickupShot.Hit, "Expected interactable pickup mesh to remain non-solid.");
        });
    }
}
