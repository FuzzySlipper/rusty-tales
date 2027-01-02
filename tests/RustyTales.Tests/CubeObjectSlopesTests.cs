using System.Text;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Game;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Scene;
using RustyTales.Presentation.Spatial;

namespace RustyTales.Tests;

/// <summary>Sloped cubes in packed <c>.cubeobject</c> assets: validation, rendering, save/reload, and solid terrain skirts.</summary>
public sealed class CubeObjectSlopesTests
{
    /// <summary>
    /// Packed by <c>rusty asset cube-objects</c>: a 4x3x4 chest with a beveled stone base (<c>slope: "under south"</c>,
    /// variant 3, turn 1 -> state 8973) and a chamfered oak lid (<c>slope: "top"</c> -> states 8704..13312).
    /// </summary>
    private const string SlopedChestCubeObject =
        """{"id":"sloped_chest","cellSize":0.0625,"stands":"floor","surfaces":["stone","oak"],"looks":[{"surface":0,"state":13},{"surface":1},{"surface":1},{"surface":0,"state":8973},{"surface":1,"state":12032},{"surface":1,"state":8704},{"surface":1,"state":12288},{"surface":1,"state":11008},{"surface":1,"state":11264},{"surface":1,"state":13056},{"surface":1,"state":9216},{"surface":1,"state":13312}],"bodies":[{"size":[4,3,4],"corner":[-2,0,-2],"runs":[[4,4],[4,3],[1,5],[2,6],[1,7],[8,3],[1,8],[2,2],[1,9],[8,3],[1,8],[2,2],[1,9],[4,4],[4,3],[1,10],[2,11],[1,12]]}]}""";

    private const string World = """
        [
          { "type": "asset", "id": "tex", "media": "image", "file": "wall.png" },
          { "type": "asset", "id": "chest", "media": "cube_object", "file": "sloped_chest.cubeobject" },
          {
            "type": "surface_set", "id": "set",
            "surfaces": {
              "wall": { "texture": "tex", "density": 1800, "stands": 300 },
              "stone": { "texture": "tex", "density": 2200, "stands": 400 },
              "oak": { "texture": "tex", "density": 500, "stands": 60 }
            }
          },
          { "type": "character", "id": "hero", "name": "Hero", "race": "classic:human", "stats": { "str": 14, "dex": 12, "con": 12, "int": 10, "wis": 10, "cha": 10 }, "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } }, "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] } },
          {
            "type": "area", "id": "room", "name": "Vault", "renderer": "voxels",
            "clock": { "mode": "real_time" },
            "continuous": { "bounds": { "min": [0, 0, 0], "max": [3, 3, 2] }, "eye_height": 0.6 },
            "voxels": {
              "surfaces": "set", "walls": "wall", "floors": "wall", "resolution": 8, "ceiling": 12, "cell_size": 1, "eye_height": 0.6, "breakable": true,
              "objects": [
                { "id": "chest_one", "object": "chest", "at": [1, 1] }
              ]
            },
            "map": ["+--+--+--+", "|        |", "+  +  +  +", "|        |", "+  +  +  +", "|        |", "+--+--+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "east" } }
          },
          { "type": "campaign", "id": "run", "name": "Vault Run", "party": { "min": 1, "max": 4 }, "starting_party": ["hero"], "start": { "area": "room", "entry": "start" } }
        ]
        """;

    [Fact]
    public void SlopedCubeObjectPreservesSlopesThroughCarveAndSaveAndStripsSlopesOnFoundationSkirts()
    {
        CubeObjectData? parsed = CubeObjectFile.Read(Encoding.UTF8.GetBytes(SlopedChestCubeObject), out string? problem);
        Assert.NotNull(parsed);
        Assert.Null(problem);
        Assert.Contains(parsed.Looks, look => VoxelCellState.HasSlope(look.State));

        using TempModules scratch = new();
        string dir = scratch.Module("slope-run", "campaign", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "wall.png"), TestFiles.SolidPng(4, 4, 120, 120, 120));
        File.WriteAllText(Path.Combine(dir, "sloped_chest.cubeobject"), SlopedChestCubeObject);
        scratch.Write("slope-run/all.json", World);
        scratch.Write("slope-run/module.json", """
            {
              "format": 1, "id": "slope-run", "kind": "campaign", "version": "0.1.0", "title": "Vault Run",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "test-art", "version": "^0.1.0" }],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/main.ts"] }
            }
            """);
        scratch.Write("slope-run/scripts/main.ts", """
            command("chip", () => {
              op({ op: "carve_voxels", pos: { x: 1.4, y: 1.4, z: 0.14 }, radius_voxels: 0.6 });
            });
            """);

        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        (int code, string output) = CampaignTests.Run(scratch, "module", "validate", dir, "--modules", repoModules, "--modules", Rules.FixturesRoot);
        Assert.True(code == 0, output);

        List<string> containers = new[] { Path.Combine(repoModules, "classic"), Path.Combine(Rules.FixturesRoot, "test-art"), dir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            Assert.True(new TalesDebugModule(session, engine, () => { }).Start("slope-run", "42").Succeeded);
            CampaignRunner runner = session.Runner!;
            Definition area = runner.Rules.Find(DefinitionTypes.Area, "slope-run:room", out _)!;
            Definition chestAsset = runner.Rules.Find(DefinitionTypes.Asset, "slope-run:chest", out _)!;

            SceneArt art = new(engine, library);
            SceneIds ids = new();
            AreaScene SceneFor(CampaignRunner of) =>
                GameAreaScene.Create(of.Rules, session.Set!, of, area, AreaViewMode.FirstPerson, dark: false, of.Lighting.EvaluateLighting(area));

            // 1. VoxelAreaRenderer / VoxelCubeObjects preserves slope states across placement, carving, and save/reload.
            byte[] save;
            HashSet<(long X, long Y, long Z, uint State)> remainingSloped;
            using (VoxelAreaRenderer renderer = new(new SceneServices(engine, ids, art)))
            {
                renderer.Show(SceneFor(runner), new SceneFacts([], []));
                HashSet<(long X, long Y, long Z, uint State)> initialSloped = SlopedCells(engine, renderer.CubeObjectBodiesForTests("chest_one"));
                // 8 sloped stone base cubes (state 8973) + 12 sloped oak lid edge/corner cubes = 20 sloped cubes.
                Assert.Equal(20, initialSloped.Count);
                Assert.Equal(8, initialSloped.Count(c => c.State == 8973));

                runner.Execute("chip", DeterministicRandom.Shared);
                renderer.Show(SceneFor(runner), new SceneFacts([], []));
                remainingSloped = SlopedCells(engine, renderer.CubeObjectBodiesForTests("chest_one"));
                Assert.InRange(remainingSloped.Count, 1, 19);
                save = Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, session.Set!));
            }

            List<ModuleDiagnostic> problems = [];
            CampaignState reloaded = SaveFile.Read(save, "slope.json", session.Set!, problems)!;
            Assert.Empty(problems);
            CampaignRunner again = new(session.Set!.Rules!, reloaded) { SpatialBackend = new EngineSpatialBackend(engine.Spatial), HostFillsVoxels = true };
            using (VoxelAreaRenderer restored = new(new SceneServices(engine, ids, art)))
            {
                restored.Show(SceneFor(again), new SceneFacts([], []));
                Assert.Equal(remainingSloped, SlopedCells(engine, restored.CubeObjectBodiesForTests("chest_one")));
            }

            // 2. CubeObjectSurfaceCache foundation skirt strips slope bits while keeping quarter turns and plain variant.
            using CubeObjectSurfaceCache cache = new(engine, art);
            using CubeObjectFigure? figure = cache.CreateFigure(runner.Rules, session.Set!, area, chestAsset, null, null, 1f, extraSkirtRows: 2);
            Assert.NotNull(figure);
            Assert.Equal(1, figure.SkirtBodyCount);
            VoxelBodyReference[] bodies = figure.BodiesForTests();
            Assert.Equal(2, bodies.Length);

            // Main body keeps its 20 sloped cells.
            Assert.Equal(20, SlopedCells(engine, [bodies[0]]).Count);

            // Extruded skirt body has zero sloped cells and preserves (turns=1, variant=3) -> state 13 from the beveled base.
            VoxelBodyCellValue[] skirtCells = engine.VoxelBodies.ReadCells(bodies[1]).ToArray();
            Assert.Empty(SlopedCells(engine, [bodies[1]]));
            uint plainBaseState = VoxelCellState.Encode(1, 3);
            Assert.Equal(13u, plainBaseState);
            Assert.Equal(16, skirtCells.Count(c => c.MaterialSlot != 0 && c.State == plainBaseState));
        });
    }

    private static HashSet<(long X, long Y, long Z, uint State)> SlopedCells(IEngineContext engine, IEnumerable<VoxelBodyReference> bodies)
    {
        HashSet<(long X, long Y, long Z, uint State)> sloped = [];
        foreach (VoxelBodyReference body in bodies)
        {
            VoxelBodyReadout read = engine.VoxelBodies.Read(body);
            VoxelBodyCellValue[] cells = engine.VoxelBodies.ReadCells(body).ToArray();
            for (int index = 0; index < cells.Length; index++)
            {
                if (cells[index].MaterialSlot != 0 && VoxelCellState.HasSlope(cells[index].State))
                {
                    long x = index % read.Size.X;
                    long y = index / read.Size.X % read.Size.Y;
                    long z = index / (read.Size.X * read.Size.Y);
                    sloped.Add((read.TextureOrigin.X + x, read.TextureOrigin.Y + y, read.TextureOrigin.Z + z, cells[index].State));
                }
            }
        }

        return sloped;
    }
}
