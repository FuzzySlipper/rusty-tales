using System.Text;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Scene;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// Packed <c>.cubeobject</c> assets, <c>area.voxels.objects</c> placement/breaking/save-restore,
/// cube-object interactables and figures, TS <c>spawn_voxel_object</c>/<c>remove_voxel_object</c>/<c>voxel_objects()</c>,
/// and Engine voxel debris integration (#12802).
/// </summary>
public sealed class VoxelCubeObjectsAndDebrisTests
{
    /// <summary>Packed by <c>rusty asset cube-objects</c> from a 4x4x4 crate model.</summary>
    private const string CrateCubeObject =
        """{"id":"crate","cellSize":0.0625,"stands":"floor","surfaces":["iron","oak"],"looks":[{"surface":0},{"surface":1}],"bodies":[{"size":[4,4,4],"corner":[-2,0,-2],"runs":[[5,1],[2,2],[2,1],[2,2],[6,1],[2,2],[1,1],[8,2],[1,1],[2,2],[2,1],[2,2],[1,1],[8,2],[1,1],[2,2],[6,1],[2,2],[2,1],[2,2],[5,1]]}]}""";

    /// <summary>Packed by <c>rusty asset cube-objects</c> from a 4x6x4 explosive barrel model.</summary>
    private const string BarrelCubeObject =
        """{"id":"barrel","cellSize":0.0625,"stands":"floor","surfaces":["iron","red_steel"],"looks":[{"surface":0},{"surface":1}],"bodies":[{"size":[4,6,4],"corner":[-2,0,-2],"runs":[[4,1],[16,2],[8,1],[16,2],[8,1],[16,2],[8,1],[16,2],[4,1]]}]}""";

    [Fact]
    public void CubeObjectFile_ParsesPackedModelAndRejectsMalformedPayloads()
    {
        CubeObjectData? crate = CubeObjectFile.Read(Encoding.UTF8.GetBytes(CrateCubeObject), out string? problem);
        Assert.Null(problem);
        Assert.NotNull(crate);
        Assert.Equal("crate", crate!.Id);
        Assert.Equal(0.0625, crate.CellSize);
        Assert.Equal("floor", crate.Stands);
        Assert.Equal(["iron", "oak"], crate.Surfaces);
        Assert.Single(crate.Bodies);
        (uint[] slots, _, int solid) = crate.ExpandCells(crate.Bodies[0], [1u, 2u]);
        Assert.Equal(64, slots.Length);
        Assert.Equal(64, solid);

        Assert.Null(CubeObjectFile.Read(ReadOnlySpan<byte>.Empty, out string? emptyProblem));
        Assert.Contains("empty", emptyProblem!, StringComparison.OrdinalIgnoreCase);

        Assert.Null(CubeObjectFile.Read("{\"id\":\"bad\",\"cellSize\":0,\"surfaces\":[\"oak\"],\"looks\":[{\"surface\":0}],\"bodies\":[]}"u8, out string? csProblem));
        Assert.Contains("cellSize", csProblem!, StringComparison.Ordinal);

        Assert.Null(CubeObjectFile.Read("{\"id\":\"bad\",\"cellSize\":0.05,\"surfaces\":[\"oak\"],\"looks\":[{\"surface\":0}],\"bodies\":[{\"size\":[2,2,2],\"corner\":[0,0,0],\"runs\":[[3,1]]}]}"u8, out string? runProblem));
        Assert.Contains("expected 8", runProblem!, StringComparison.Ordinal);
    }

    [Fact]
    public void CubeObjectAssetAndPlacementValidation_ReportsExactDiagnostics()
    {
        using TempModules modules = new();
        string dir = modules.Module("co-bad", "campaign", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("placeholder-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "wall.png"), TestFiles.SolidPng(4, 4, 120, 120, 120));
        File.WriteAllText(Path.Combine(dir, "crate.cubeobject"), CrateCubeObject);
        File.WriteAllText(Path.Combine(dir, "bad.txt"), CrateCubeObject);
        modules.Write("co-bad/all.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "wall.png" },
              { "type": "asset", "id": "crate", "media": "cube_object", "file": "crate.cubeobject" },
              { "type": "asset", "id": "bad_ext", "media": "cube_object", "file": "bad.txt" },
              { "type": "surface_set", "id": "set", "surfaces": { "wall": { "texture": "tex" }, "oak": { "texture": "tex" }, "iron": { "texture": "tex" } } },
              {
                "type": "area", "id": "hall", "name": "Hall", "renderer": "voxels",
                "voxels": {
                  "surfaces": "set", "walls": "wall", "floors": "wall", "resolution": 8, "ceiling": 8,
                  "objects": [
                    { "id": "dup", "object": "crate", "at": [0, 0], "pos": [0.5, 0.5, 0] },
                    { "id": "dup", "object": "crate", "at": [9, 0], "scale": 0, "materials": { "oak": "missing_surface" } }
                  ]
                },
                "interactables": [
                  { "id": "both", "name": "Both", "pos": [0.5, 0.5, 0.2], "sprite": "tex", "cube_object": "crate" },
                  { "id": "badmat", "name": "BadMat", "pos": [0.5, 0.5, 0.2], "cube_object": "crate", "materials": { "oak": "nope" } }
                ],
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              { "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 4 }, "start": { "area": "hall", "entry": "start" } }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(dir, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.False(set.IsValid);
        Assert.Contains(set.Diagnostics, d => d.Rule == "asset.cube_object" && d.Message.Contains(".cubeobject", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.JsonPath?.EndsWith("voxels.objects[0]", StringComparison.Ordinal) == true && d.Message.Contains("not both", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.JsonPath?.EndsWith("voxels.objects[1].at", StringComparison.Ordinal) == true);
        Assert.Contains(set.Diagnostics, d => d.JsonPath?.EndsWith("voxels.objects[1].scale", StringComparison.Ordinal) == true);
        Assert.Contains(set.Diagnostics, d => d.JsonPath?.EndsWith("voxels.objects[1].id", StringComparison.Ordinal) == true && d.Message.Contains("Duplicate", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.JsonPath?.EndsWith("voxels.objects[1].materials.oak", StringComparison.Ordinal) == true);
        Assert.Contains(set.Diagnostics, d => d.JsonPath?.EndsWith("interactables[0]", StringComparison.Ordinal) == true && d.Message.Contains("cube_object", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.JsonPath?.EndsWith("interactables[1].materials.oak", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void EngineCubeObjects_PlaceBreakSaveSpawnPickupAndFigureWorkEndToEnd()
    {
        using TempModules scratch = new();
        string campDir = scratch.Module(
            "cube-test",
            "campaign",
            requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("placeholder-art", "^0.1.0"));
        scratch.Write("cube-test/module.json", """
            {
              "format": 1, "id": "cube-test", "kind": "campaign", "version": "0.1.0", "title": "Cube Test",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "placeholder-art", "version": "^0.1.0" }],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/main.ts"] }
            }
            """);
        File.WriteAllBytes(Path.Combine(campDir, "wall.png"), TestFiles.SolidPng(4, 4, 140, 140, 145));
        Directory.CreateDirectory(Path.Combine(campDir, "objects"));
        File.WriteAllText(Path.Combine(campDir, "objects/crate.cubeobject"), CrateCubeObject);
        File.WriteAllText(Path.Combine(campDir, "objects/barrel.cubeobject"), BarrelCubeObject);

        scratch.Write("cube-test/world.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "wall.png" },
              { "type": "asset", "id": "crate", "media": "cube_object", "file": "objects/crate.cubeobject" },
              { "type": "asset", "id": "barrel", "media": "cube_object", "file": "objects/barrel.cubeobject" },
              {
                "type": "surface_set", "id": "set",
                "surfaces": {
                  "wall": { "texture": "tex", "density": 1800, "stands": 300 },
                  "floor": { "texture": "tex", "density": 2200 },
                  "oak": { "texture": "tex", "density": 500, "stands": 60, "sounds": { "like": "wood" } },
                  "dark_oak": { "texture": "tex", "density": 550, "stands": 60, "sounds": { "like": "wood" } },
                  "iron": { "texture": "tex", "density": 7800, "stands": 400, "conducts": true, "sounds": { "like": "metal" } },
                  "red_steel": { "texture": "tex", "density": 7500, "stands": 200, "sounds": { "like": "metal" } }
                }
              },
              { "type": "variable", "id": "crate_broken", "value_type": "boolean", "initial": "false" },
              { "type": "event", "id": "on_crate_broken", "kind": "set", "variable": "crate_broken", "value": "true" },
              { "type": "character", "id": "hero", "name": "Hero", "race": "classic:human", "stats": { "str": 14, "dex": 12, "con": 12, "int": 10, "wis": 10, "cha": 10 }, "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } }, "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] } },
              { "type": "body", "id": "party_body", "name": "Party", "step_ms": 200 },
              { "type": "body", "id": "barrel_body", "name": "Explosive Barrel", "step_ms": 1000 },
              { "type": "figure", "id": "barrel_fig", "body": "barrel_body", "cube_object": "barrel", "scale": 1.0 },
              {
                "type": "area", "id": "room", "name": "Test Room", "renderer": "voxels",
                "clock": { "mode": "real_time" },
                "continuous": { "bounds": { "min": [0, 0, 0], "max": [4, 3, 2] }, "eye_height": 0.6 },
                "voxels": {
                  "surfaces": "set", "walls": "wall", "floors": "floor", "resolution": 8, "wall_thickness": 1, "ceiling": 12, "cell_size": 1, "eye_height": 0.6, "breakable": true,
                  "objects": [
                    { "id": "bench_crate", "object": "crate", "at": [1, 1], "yaw": 45, "materials": { "oak": "dark_oak" }, "on_break": "on_crate_broken" }
                  ]
                },
                "interactables": [
                  { "id": "crate_pickup", "name": "Supply Crate", "kind": "pickup", "pos": [2.5, 1.5, 0.0], "cube_object": "crate", "scale": 0.7, "yaw": 15, "spin_speed": 45, "bob": 0.05, "auto_collect": true, "once": true }
                ],
                "map": [
                  "+--+--+--+--+",
                  "|           |",
                  "+  +  +  +  +",
                  "|           |",
                  "+  +  +  +  +",
                  "|           |",
                  "+--+--+--+--+"
                ],
                "entries": { "start": { "at": [1, 2], "facing": "north" } }
              },
              {
                "type": "tactics", "id": "room_tactics", "area": "room",
                "bodies": [
                  { "id": "party", "body": "party_body", "party": true },
                  { "id": "explosive_1", "body": "barrel_body", "name": "Barrel", "at": [2, 2] }
                ]
              },
              { "type": "campaign", "id": "run", "name": "Cube Run", "party": { "min": 1, "max": 4 }, "starting_party": ["hero"], "start": { "area": "room", "entry": "start" } }
            ]
            """);

        scratch.Write("cube-test/scripts/main.ts", """
            command("smash-crate", () => {
              op({ op: "carve_voxels", pos: { x: 1.5, y: 1.5, z: 0.125 }, radius_voxels: 4.0 });
            });
            command("spawn-barrel", () => {
              op({ op: "spawn_voxel_object", id: "dyn_barrel", object: "cube-test:barrel", at: [2, 1], yaw: 90 });
            });
            command("remove-barrel", () => {
              op({ op: "remove_voxel_object", id: "dyn_barrel" });
            });
            command("list-objs", () => {
              const objs = voxel_objects();
              op({ op: "emit_text", text: "OBJS:" + objs.map(o => `${o.id}:${o.dynamic}:${o.broken}`).join(",") });
            });
            """);

        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        (int valCode, string valOut) = CampaignTests.Run(scratch, "module", "validate", campDir, "--modules", repoModules);
        Assert.True(valCode == 0, valOut);

        List<string> containers = new[]
        {
            Path.Combine(repoModules, "classic"),
            Path.Combine(repoModules, "placeholder-art"),
            campDir,
        }.Select(path => EngineContentTests.Pack(path, scratch)).ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            // Verify global Engine debris settings call works cleanly.
            engine.Voxel.ConfigureDebris(new VoxelDebrisSettings(0.75f, 2_048u));
            engine.Voxel.ConfigureDebris(VoxelDebrisSettings.Default);

            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("cube-test", "42").Succeeded);

            CampaignRunner runner = session.Runner!;
            CampaignState state = runner.State;
            Definition area = runner.Rules.Find(DefinitionTypes.Area, "cube-test:room", out _)!;

            // Verify SceneView renders cube-object interactable pickup and cube-object tactical body without errors.
            using SceneView sceneView = new(engine, library);
            sceneView.Show(session);
            sceneView.Advance(1, 1, 0.05, 0.05);
            sceneView.Show(session);

            // Also verify VoxelAreaRenderer directly for cube-object counts, carving/debris, on_break, TS spawn/remove, and save/restore.
            SceneIds ids = new();
            SceneArt art = new(engine, library);
            using VoxelAreaRenderer renderer = new(new SceneServices(engine, ids, art));
            AreaScene SceneFor(CampaignRunner r, Definition a) =>
                GameAreaScene.Create(r.Rules, session.Set!, r, a, AreaViewMode.FirstPerson, dark: false, r.Lighting.EvaluateLighting(a));
            SceneFacts emptyFacts = new([], []);

            renderer.Show(SceneFor(runner, area), emptyFacts);
            Assert.Equal(1, renderer.ActiveCubeObjectCount);
            Assert.Equal(1, renderer.ActiveCubeObjectBodyCount);

            // Spawn dynamic cube object via TS and verify count + query.
            runner.Execute("spawn-barrel", DeterministicRandom.Shared);
            renderer.Show(SceneFor(runner, area), emptyFacts);
            Assert.Equal(2, renderer.ActiveCubeObjectCount);

            var listRes = runner.Execute("list-objs", DeterministicRandom.Shared);
            Assert.Contains(listRes, f => f.ToString()!.Contains("OBJS:bench_crate:false:false,dyn_barrel:true:false", StringComparison.Ordinal));

            // Carve directly through bench_crate -> breaks it with Engine debris and triggers on_break!
            runner.Execute("smash-crate", DeterministicRandom.Shared);
            renderer.Show(SceneFor(runner, area), emptyFacts);
            renderer.Step(0.05f);
            runner.Advance(20, DeterministicRandom.Shared);
            Assert.True(state.Variables["crate_broken"].Boolean);

            // Save and reload round-trip preserves dynamic + broken cube-object state!
            byte[] saveBytes = Encoding.UTF8.GetBytes(SaveFile.ToJson(state, session.Set!));
            List<ModuleDiagnostic> problems = [];
            CampaignState? reloaded = SaveFile.Read(saveBytes, "cube.json", session.Set!, problems);
            Assert.Empty(problems);
            Assert.NotNull(reloaded);
            Assert.True(reloaded!.Variables["crate_broken"].Boolean);
            Assert.Contains(reloaded.Features.DynamicVoxelObjects[area.QualifiedId], o => o.Id == "dyn_barrel");
            Assert.Contains(reloaded.Features.SavedVoxelObjects[area.QualifiedId], s => s.Id == "bench_crate" && s.Broken);

            // Remove dynamic object via TS and verify count drops cleanly.
            runner.Execute("remove-barrel", DeterministicRandom.Shared);
            renderer.Show(SceneFor(runner, area), emptyFacts);
            Assert.Equal(1, renderer.ActiveCubeObjectCount);
        });
    }
}
