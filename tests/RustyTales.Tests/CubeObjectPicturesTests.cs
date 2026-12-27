using System.Text;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Scene;
using RustyTales.Presentation.Spatial;

namespace RustyTales.Tests;

/// <summary>Pictures laid over chosen cubes of a <c>.cubeobject</c>: reading them, naming their images and drawing them.</summary>
public sealed class CubeObjectPicturesTests
{
    /// <summary>Packed by <c>rusty asset cube-objects</c>: an oak case with a label on its front and a picture on its lid.</summary>
    private const string CaseCubeObject =
        """{"id":"case","cellSize":0.0625,"stands":"floor","surfaces":["oak"],"looks":[{"surface":0},{"surface":0},{"surface":0},{"surface":0,"state":16386},{"surface":0,"state":16388}],"bodies":[{"size":[8,6,4],"corner":[-4,0,-2],"runs":[[40,2],[8,4],[40,2],[8,4],[40,2],[8,4],[2,2],[4,5],[4,2],[4,5],[4,2],[4,5],[4,2],[4,5],[10,2],[8,4]]}],"pictures":[{"name":"label","shows":"wine","side":"south","from":[-2,0,1],"to":[2,4,2],"looks":[5]},{"name":"lid","shows":"lid","side":"top","from":[-4,5,-2],"to":[4,6,2],"turn":2,"looks":[4]}]}""";

    private const string World = """
        [
          { "type": "asset", "id": "tex", "media": "image", "file": "wall.png" },
          { "type": "asset", "id": "wine_label", "media": "image", "file": "wine.png", "sampling": "linear" },
          { "type": "asset", "id": "cider_label", "media": "image", "file": "cider.png" },
          { "type": "asset", "id": "case", "media": "cube_object", "file": "case.cubeobject", "pictures": { "wine": "wine_label", "lid": "wine_label" } },
          { "type": "asset", "id": "cider_case", "media": "cube_object", "file": "case.cubeobject", "pictures": { "wine": "cider_label", "lid": "wine_label" } },
          {
            "type": "surface_set", "id": "set",
            "surfaces": { "wall": { "texture": "tex", "density": 1800, "stands": 300 }, "oak": { "texture": "tex", "density": 500, "stands": 60 }, "pine": { "texture": "tex" } }
          },
          { "type": "character", "id": "hero", "name": "Hero", "race": "classic:human", "stats": { "str": 14, "dex": 12, "con": 12, "int": 10, "wis": 10, "cha": 10 }, "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } }, "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] } },
          {
            "type": "area", "id": "room", "name": "Cellar", "renderer": "voxels",
            "clock": { "mode": "real_time" },
            "continuous": { "bounds": { "min": [0, 0, 0], "max": [3, 3, 2] }, "eye_height": 0.6 },
            "voxels": {
              "surfaces": "set", "walls": "wall", "floors": "wall", "resolution": 8, "ceiling": 12, "cell_size": 1, "eye_height": 0.6, "breakable": true,
              "objects": [
                { "id": "wine", "object": "case", "at": [1, 1] },
                { "id": "more_wine", "object": "case", "at": [0, 1] },
                { "id": "pine_wine", "object": "case", "at": [0, 2], "materials": { "oak": "pine" } },
                { "id": "cider", "object": "cider_case", "at": [2, 1] }
              ]
            },
            "interactables": [
              { "id": "bottle", "name": "Case", "kind": "pickup", "pos": [1.5, 0.5, 0.0], "cube_object": "case", "auto_collect": true, "once": true }
            ],
            "map": ["+--+--+--+", "|        |", "+  +  +  +", "|        |", "+  +  +  +", "|        |", "+--+--+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "east" } }
          },
          { "type": "campaign", "id": "run", "name": "Cellar Run", "party": { "min": 1, "max": 4 }, "starting_party": ["hero"], "start": { "area": "room", "entry": "start" } }
        ]
        """;

    [Fact]
    public void PicturesLieOnTheirCubesAsTheEngineLaysThem()
    {
        // Every side, on cubes that stand each way round, with a picture for this side and one for the other side of the same cubes.
        List<string> files = [];
        foreach (string side in new[] { "north", "east", "south", "west", "top", "under" })
        {
            for (int own = 0; own < 4; own++)
            {
                string[] turns = side is "top" or "under" ? [$"\"turn\":{own},", $"\"turn\":{(own + 2) % 4},"] : [string.Empty];
                files.AddRange(turns.Select(turn =>
                    $$"""{"id":"box","cellSize":0.05,"stands":"floor","surfaces":["pine"],"looks":[{"surface":0},{"surface":0,"state":{{(4096 << 2) | own}}}],"bodies":[{"size":[5,4,3],"corner":[-2,0,-1],"runs":[[60,2]]}],"pictures":[{"name":"a","shows":"a","side":"{{side}}","from":[-2,0,-1],"to":[3,4,2],{{turn}}"looks":[2]}]}"""));
            }
        }

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions
        {
            Content = files.Select((text, index) => (text, index)).ToDictionary(file => $"box{file.index}.cubeobject", file => (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(file.text)),
        });
        host.Call(engine =>
        {
            for (int index = 0; index < files.Count; index++)
            {
                CubeObjectData model = CubeObjectFile.Read(Encoding.UTF8.GetBytes(files[index]), out string? problem)!;
                Assert.Null(problem);
                CubeObjectPictureFit ours = Assert.Single(model.PictureFits());

                using VoxelBodyModel opened = engine.VoxelBodies.OpenModel(new($"box{index}.cubeobject"));
                engine.VoxelBodies.SetModelSlots(new(opened, new uint[] { 1 }));
                VoxelBodyModelPictureFit theirs = Assert.Single(engine.VoxelBodies.ReadModel(opened).PictureFits.ToArray());
                Assert.Equal(theirs.Variant, ours.Variant);
                Assert.Equal(theirs.Face, CubeObjectPictures.FaceOf(ours.Side));
                Assert.Equal(theirs.TextureScale.X, ours.ScaleX, 5);
                Assert.Equal(theirs.TextureScale.Y, ours.ScaleY, 5);
                Assert.Equal(theirs.TextureOffset.X, ours.OffsetX, 5);
                Assert.Equal(theirs.TextureOffset.Y, ours.OffsetY, 5);
            }
        });
    }

    [Theory]
    [InlineData("\"side\":\"south\"", "\"side\":\"front\"", "side")]
    [InlineData("\"to\":[2,4,2]", "\"to\":[-2,4,2]", "box")]
    [InlineData("\"to\":[2,4,2]", "\"to\":[2,\"4\",2]", "box")]
    [InlineData("\"looks\":[5]", "\"looks\":[9]", "look")]
    [InlineData("\"turn\":2", "\"turn\":4", "turn")]
    [InlineData("\"shows\":\"wine\",", "", "shows")]
    public void MalformedPicturesAreRefused(string valid, string broken, string says)
    {
        string text = CaseCubeObject.Replace(valid, broken, StringComparison.Ordinal);
        Assert.NotEqual(CaseCubeObject, text);
        Assert.Null(CubeObjectFile.Read(Encoding.UTF8.GetBytes(text), out string? problem));
        Assert.Contains(says, problem!, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAssetNamesAnImageForEachOfItsPictures()
    {
        using TempModules modules = new();
        string dir = WriteModule(modules, "case-bad", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "wall.png", "pictures": { "wine": "tex" } },
              { "type": "asset", "id": "sheet", "media": "sheet", "file": "wall.png", "frame_size": [4, 4] },
              { "type": "asset", "id": "good", "media": "cube_object", "file": "case.cubeobject", "pictures": { "wine": "tex", "lid": "tex" } },
              { "type": "asset", "id": "half", "media": "cube_object", "file": "case.cubeobject", "pictures": { "wine": "tex", "label": "tex" } },
              { "type": "asset", "id": "moving", "media": "cube_object", "file": "case.cubeobject", "pictures": { "wine": "sheet", "lid": "tex" } }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(dir, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        ModuleDiagnostic[] pictures = [.. set.Diagnostics.Where(d => d.JsonPath?.Contains("pictures", StringComparison.Ordinal) == true)];
        Assert.Contains(pictures, d => d.JsonPath!.EndsWith("$[3].pictures", StringComparison.Ordinal) && d.Message.Contains("'lid'", StringComparison.Ordinal));
        Assert.Contains(pictures, d => d.JsonPath!.EndsWith("$[3].pictures.label", StringComparison.Ordinal) && d.Message.Contains("'lid', 'wine'", StringComparison.Ordinal));
        Assert.Contains(pictures, d => d.JsonPath!.EndsWith("$[4].pictures.wine", StringComparison.Ordinal) && d.Message.Contains("is a sheet", StringComparison.Ordinal));
        Assert.Contains(pictures, d => d.JsonPath!.EndsWith("$[0].pictures", StringComparison.Ordinal) && d.Message.Contains("Only a cube object", StringComparison.Ordinal));
        Assert.Equal(4, pictures.Length);
    }

    [Fact]
    public void ObjectsShowTheirPicturesAndKeepThemOnTheirPiecesThroughASave()
    {
        using TempModules scratch = new();
        string dir = WriteModule(scratch, "case-run", World);
        scratch.Write("case-run/module.json", """
            {
              "format": 1, "id": "case-run", "kind": "campaign", "version": "0.1.0", "title": "Cellar Run",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "placeholder-art", "version": "^0.1.0" }],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/main.ts"] }
            }
            """);
        scratch.Write("case-run/scripts/main.ts", """
            command("shoot", () => {
              op({ op: "carve_voxels", pos: { x: 1.4, y: 1.62, z: 0.22 }, radius_voxels: 0.5 });
            });
            """);
        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        (int code, string output) = CampaignTests.Run(scratch, "module", "validate", dir, "--modules", repoModules);
        Assert.True(code == 0, output);
        List<string> containers = new[] { Path.Combine(repoModules, "classic"), Path.Combine(repoModules, "placeholder-art"), dir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            Assert.True(new TalesDebugModule(session, engine, () => { }).Start("case-run", "42").Succeeded);
            CampaignRunner runner = session.Runner!;
            Definition area = runner.Rules.Find(DefinitionTypes.Area, "case-run:room", out _)!;
            using (SceneView view = new(engine, library))
            {
                // The pickup is drawn by the cache that figures use too.
                view.Show(session);
                view.Advance(1, 1, 0.05, 0.05);
                view.Show(session);
            }

            SceneArt art = new(engine, library);
            SceneIds ids = new();
            AreaScene SceneFor(CampaignRunner of) =>
                GameAreaScene.Create(of.Rules, session.Set!, of, area, AreaViewMode.FirstPerson, dark: false, of.Lighting.EvaluateLighting(area));

            byte[] save;
            HashSet<(long X, long Y, long Z, uint State)> left;
            using (VoxelAreaRenderer renderer = new(new SceneServices(engine, ids, art)))
            {
                renderer.Show(SceneFor(runner), new SceneFacts([], []));
                Assert.Equal(4, renderer.ActiveCubeObjectCount);

                // Two cases of wine share a look; the pine one and the cider have one each.
                Assert.Equal(3, renderer.ActiveCubeObjectPicturedLookCount);
                Assert.Equal(32, Pictured(engine, renderer, "wine").Count(cube => cube.State == 16386));
                Assert.Equal(16, Pictured(engine, renderer, "wine").Count(cube => cube.State == 16388));

                // A shot takes a corner off the label, and what stays keeps its part of both pictures.
                runner.Execute("shoot", DeterministicRandom.Shared);
                renderer.Show(SceneFor(runner), new SceneFacts([], []));
                left = Pictured(engine, renderer, "wine");
                Assert.InRange(left.Count, 33, 47);
                save = Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, session.Set!));
            }

            List<ModuleDiagnostic> problems = [];
            CampaignState reloaded = SaveFile.Read(save, "case.json", session.Set!, problems)!;
            Assert.Empty(problems);
            CampaignRunner again = new(session.Set!.Rules!, reloaded) { SpatialBackend = new EngineSpatialBackend(engine.Spatial), HostFillsVoxels = true };
            using VoxelAreaRenderer restored = new(new SceneServices(engine, ids, art));
            restored.Show(SceneFor(again), new SceneFacts([], []));
            Assert.Equal(3, restored.ActiveCubeObjectPicturedLookCount);
            Assert.Equal(left, Pictured(engine, restored, "wine"));
        });
    }

    /// <summary>The cubes of an object that show a picture, by their place in its model.</summary>
    private static HashSet<(long X, long Y, long Z, uint State)> Pictured(IEngineContext engine, VoxelAreaRenderer renderer, string objectId)
    {
        HashSet<(long X, long Y, long Z, uint State)> cubes = [];
        foreach (VoxelBodyReference body in renderer.CubeObjectBodiesForTests(objectId))
        {
            VoxelBodyReadout read = engine.VoxelBodies.Read(body);
            VoxelBodyCellValue[] cells = engine.VoxelBodies.ReadCells(body).ToArray();
            for (int index = 0; index < cells.Length; index++)
            {
                if (cells[index].MaterialSlot != 0 && cells[index].State >= 4096 << 2)
                {
                    long x = index % read.Size.X;
                    long y = index / read.Size.X % read.Size.Y;
                    long z = index / (read.Size.X * read.Size.Y);
                    cubes.Add((read.TextureOrigin.X + x, read.TextureOrigin.Y + y, read.TextureOrigin.Z + z, cells[index].State));
                }
            }
        }

        return cubes;
    }

    private static string WriteModule(TempModules modules, string id, string definitions)
    {
        string dir = modules.Module(id, "campaign", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("placeholder-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "wall.png"), TestFiles.SolidPng(4, 4, 120, 120, 120));
        File.WriteAllBytes(Path.Combine(dir, "wine.png"), TestFiles.SolidPng(16, 16, 140, 30, 50));
        File.WriteAllBytes(Path.Combine(dir, "cider.png"), TestFiles.SolidPng(16, 16, 200, 160, 40));
        File.WriteAllText(Path.Combine(dir, "case.cubeobject"), CaseCubeObject);
        modules.Write($"{id}/all.json", definitions);
        return dir;
    }
}
