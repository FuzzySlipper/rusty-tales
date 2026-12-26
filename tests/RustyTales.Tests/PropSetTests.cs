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
        Rules.RepositoryRoot, "modules", "wizardry-art", "models", "clockwork_sentinel.glb");

    [Fact]
    public void PropSetValidationAndExtendsMergesEntryByEntry()
    {
        using TempModules modules = new();
        string dir = modules.Module("ps-valid", "extension", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("placeholder-art", "^0.1.0"));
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

        ModuleSet set = ModuleLoader.Load(dir, [modules.Root, RepoModules]);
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
        string dir = modules.Module("ps-bad", "campaign", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("placeholder-art", "^0.1.0"));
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

        ModuleSet set = ModuleLoader.Load(dir, [modules.Root, RepoModules]);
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
            requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("placeholder-art", "^0.1.0"));
        modules.Write("ps-area/module.json", """
            {
              "format": 1, "id": "ps-area", "kind": "campaign", "version": "0.1.0", "title": "Prop Set Area",
              "provenance": "Test fixture.",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "placeholder-art", "version": "^0.1.0" }],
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

        (int valCode, string valOut) = CampaignTests.Run(modules, "module", "validate", campDir, "--modules", RepoModules);
        Assert.True(valCode == 0, valOut);

        ModuleSet loadedSet = ModuleLoader.Load(campDir, [modules.Root, RepoModules]);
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
            Path.Combine(RepoModules, "placeholder-art"),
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
        string dir = modules.Module("ps-gen", "extension", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("placeholder-art", "^0.1.0"));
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

        ModuleSet set = ModuleLoader.Load(dir, [modules.Root, RepoModules]);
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
}
