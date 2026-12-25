using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Game;
using RustyTales.Kernel.Modules;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk.Presentation;
using Xunit;

namespace RustyTales.Tests;

/// <summary>Half-cube relief pictures on <c>surface_set</c> definitions (#12745).</summary>
public sealed class SurfaceReliefTests
{
    private static string WriteArtModule(TempModules scratch, string surfaceSetJson)
    {
        string dir = scratch.Manifest("relief-art", """
            {
              "format": 1,
              "id": "relief-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Relief Art",
              "provenance": "Test.",
              "requires": []
            }
            """);
        File.WriteAllBytes(Path.Combine(dir, "tex.png"), TestFiles.SolidPng(4, 4, 120, 120, 125));
        scratch.Write("relief-art/surfaces.json", $$"""
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "tex.png" },
              {{surfaceSetJson}}
            ]
            """);
        return dir;
    }

    [Fact]
    public void SurfaceSetReadsNamedSharedAndInlineReliefsAndLeavesOmittedPlain()
    {
        using TempModules scratch = new();
        string dir = WriteArtModule(scratch, """
            {
              "type": "surface_set",
              "id": "foundry",
              "reliefs": {
                "plate": {
                  "picture": [
                    "  ######  ",
                    "",
                    "  #....#  ",
                    "  #.##.#  ",
                    "  ######  "
                  ],
                  "border": 4,
                  "wear": 0.25
                }
              },
              "surfaces": {
                "panel": { "texture": "tex", "tones": {}, "relief": "plate", "worn": "panel_worn" },
                "panel_worn": { "texture": "tex", "tones": {}, "relief": "plate" },
                "tread": {
                  "texture": "tex",
                  "relief": {
                    "picture": ["....", "##..", "....", "..##"]
                  }
                },
                "plain": { "texture": "tex" }
              }
            }
            """);

        ModuleSet set = ModuleLoader.Load(dir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));

        Definition foundry = set.Rules!.OfType(VoxelDomain.SurfaceSet).Single(d => d.QualifiedId == "relief-art:foundry");
        JsonElement surfaces = foundry.Json.GetProperty("surfaces");

        SurfaceRelief? panel = SurfaceRelief.Of(foundry.Json, surfaces.GetProperty("panel"));
        SurfaceRelief? panelWorn = SurfaceRelief.Of(foundry.Json, surfaces.GetProperty("panel_worn"));
        Assert.NotNull(panel);
        Assert.Equal("######\n#....#\n#.##.#\n######", panel.Picture);
        Assert.Equal(4u, panel.Border);
        Assert.Equal(0.25f, panel.Wear);
        Assert.Equal(panel, panelWorn);

        SurfaceRelief? tread = SurfaceRelief.Of(foundry.Json, surfaces.GetProperty("tread"));
        Assert.NotNull(tread);
        Assert.Equal("....\n##..\n....\n..##", tread.Picture);
        Assert.Equal(0u, tread.Border);
        Assert.Equal(0f, tread.Wear);

        Assert.Null(SurfaceRelief.Of(foundry.Json, surfaces.GetProperty("plain")));
    }

    [Theory]
    [InlineData(
        """{ "type": "surface_set", "id": "s", "surfaces": { "a": { "texture": "tex", "relief": { "picture": [] } } } }""",
        "$.surfaces.a.relief.picture",
        "at least one non-empty row")]
    [InlineData(
        """{ "type": "surface_set", "id": "s", "surfaces": { "a": { "texture": "tex", "relief": { "picture": ["   ", ""] } } } }""",
        "$.surfaces.a.relief.picture",
        "at least one non-empty row")]
    [InlineData(
        """{ "type": "surface_set", "id": "s", "surfaces": { "a": { "texture": "tex", "relief": { "picture": ["##", "##"], "border": -1 } } } }""",
        "$.surfaces.a.relief.border",
        "0 to 8")]
    [InlineData(
        """{ "type": "surface_set", "id": "s", "surfaces": { "a": { "texture": "tex", "relief": { "picture": ["##", "##"], "border": 9 } } } }""",
        "$.surfaces.a.relief.border",
        "0 to 8")]
    [InlineData(
        """{ "type": "surface_set", "id": "s", "surfaces": { "a": { "texture": "tex", "relief": { "picture": ["##", "##"], "wear": -0.1 } } } }""",
        "$.surfaces.a.relief.wear",
        "0 (crisp) to 1")]
    [InlineData(
        """{ "type": "surface_set", "id": "s", "surfaces": { "a": { "texture": "tex", "relief": { "picture": ["##", "##"], "wear": 1.2 } } } }""",
        "$.surfaces.a.relief.wear",
        "0 (crisp) to 1")]
    [InlineData(
        """{ "type": "surface_set", "id": "s", "surfaces": { "a": { "texture": "tex", "relief": "missing" } } }""",
        "$.surfaces.a.relief",
        "defines no \"reliefs\"")]
    [InlineData(
        """{ "type": "surface_set", "id": "s", "reliefs": { "plate": { "picture": ["##", "##"] } }, "surfaces": { "a": { "texture": "tex", "relief": "girder" } } }""",
        "$.surfaces.a.relief",
        "this set defines plate")]
    [InlineData(
        """{ "type": "surface_set", "id": "s", "reliefs": { "bad": { "picture": ["##"], "border": 12 } }, "surfaces": { "a": { "texture": "tex", "relief": "bad" } } }""",
        "$.reliefs.bad.border",
        "0 to 8")]
    public void InvalidReliefReportsClearPathAndRule(string surfaceSetJson, string expectedPath, string expectedText)
    {
        using TempModules scratch = new();
        ModuleSet set = ModuleLoader.Load(WriteArtModule(scratch, surfaceSetJson), [scratch.Root]);
        Assert.False(set.IsValid);
        Assert.Contains(
            set.Diagnostics,
            d => d.JsonPath == "$[1]" + expectedPath[1..] && d.Message.Contains(expectedText, StringComparison.Ordinal));
    }

    [Fact]
    public void SchemaDescribesSurfaceSetReliefsWithExample()
    {
        using StringWriter output = new();
        int code = TalesCli.Run(["schema", "surface_set"], output, Rules.RepositoryRoot);
        Assert.Equal(TalesCli.Ok, code);
        string text = output.ToString();
        Assert.Contains("reliefs", text, StringComparison.Ordinal);
        Assert.Contains("relief", text, StringComparison.Ordinal);
        Assert.Contains("picture", text, StringComparison.Ordinal);
        Assert.Contains("border", text, StringComparison.Ordinal);
        Assert.Contains("wear", text, StringComparison.Ordinal);
    }

    [Fact]
    public void VoxelAreaRendererSetsCubeReliefBeforePresentingMaterials()
    {
        using TempModules scratch = new();
        string rulesDir = Rules.WriteSmallRuleset(scratch);
        scratch.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }""");

        string artDir = WriteArtModule(scratch, """
            {
              "type": "surface_set",
              "id": "foundry",
              "reliefs": {
                "plate": {
                  "picture": ["######", "#....#", "#.##.#", "######"],
                  "border": 2,
                  "wear": 0.25
                }
              },
              "surfaces": {
                "panel": { "texture": "tex", "tones": {}, "relief": "plate", "worn": "panel_worn" },
                "panel_worn": { "texture": "tex", "tones": {}, "relief": "plate" },
                "tread": {
                  "texture": "tex",
                  "relief": { "picture": ["....", "##..", "....", "..##"] }
                },
                "plain": { "texture": "tex" }
              }
            }
            """);

        string campaignDir = scratch.Manifest("relief-campaign", """
            {
              "format": 1,
              "id": "relief-campaign",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Relief Campaign",
              "provenance": "Test.",
              "requires": [
                { "id": "rules", "version": "^0.1.0" },
                { "id": "relief-art", "version": "^0.1.0" }
              ]
            }
            """);
        scratch.Write("relief-campaign/campaign.json", """
            [
              {
                "type": "character",
                "id": "hero",
                "name": "Hero",
                "stats": { "str": 12 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": { "creation": "rules:c", "levels": [{ "class": "rules:warrior", "gain": 20 }], "experience": 0 }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "renderer": "voxels",
                "clock": { "mode": "real_time" },
                "voxels": {
                  "surfaces": "relief-art:foundry",
                  "walls": "panel",
                  "floors": "tread",
                  "ceilings": "plain",
                  "resolution": 8,
                  "wall_thickness": 1,
                  "ceiling": 12,
                  "breakable": true
                },
                "continuous": { "bounds": { "min": [0, 0, 0], "max": [3, 3, 2] }, "eye_height": 1.5 },
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+  +  +  +",
                  "|        |",
                  "+  +  +  +",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [1, 1], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Relief Test",
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"],
                "start": { "area": "hall", "entry": "start" }
              }
            ]
            """);

        List<string> containers =
        [
            EngineContentTests.Pack(rulesDir, scratch),
            EngineContentTests.Pack(artDir, scratch),
            EngineContentTests.Pack(campaignDir, scratch),
        ];

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions
        {
            Content = new Dictionary<string, ReadOnlyMemory<byte>>
            {
                ["voxel_tones.wgsl"] = File.ReadAllBytes(Path.Combine(Rules.RepositoryRoot, "modules", "voxel_tones.wgsl")),
            },
        });
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            Assert.True(new TalesDebugModule(session, engine, () => { }).Start("relief-campaign", "1").Succeeded);
            CampaignRunner runner = session.Runner!;
            runner.DisposeSpatial();
            runner.SpatialBackend = new EngineSpatialBackend(engine.Spatial);

            List<(string Event, CubeReliefRequest? Relief)> events = [];
            object graphics = Relay.Of(engine.Graphics, (method, arguments) =>
            {
                if (method.Name == nameof(IGraphicsService.SetCubeRelief) && arguments[0] is CubeReliefRequest req)
                {
                    events.Add((method.Name, req));
                }

                return null;
            });
            object scenePresentation = Relay.Of(engine.VoxelScenePresentation, (method, _) =>
            {
                if (method.Name == nameof(IVoxelScenePresentationService.ProjectSceneDirectional))
                {
                    events.Add((method.Name, null));
                }

                return null;
            });
            object bodiesPresentation = Relay.Of(engine.VoxelBodies, (method, _) =>
            {
                if (method.Name == nameof(IVoxelBodiesService.CreatePresentation))
                {
                    events.Add((method.Name, null));
                }

                return null;
            });
            IEngineContext watched = Relay.Of(engine, (method, _) => method.Name switch
            {
                "get_Graphics" => graphics,
                "get_VoxelScenePresentation" => scenePresentation,
                "get_VoxelBodies" => bodiesPresentation,
                _ => null,
            });

            using SceneArt art = new(watched, library);
            using VoxelAreaRenderer renderer = new(new SceneServices(watched, new SceneIds(), art));
            Definition area = runner.State.Area;
            renderer.Show(
                GameAreaScene.Create(
                    runner.Rules,
                    session.Set!,
                    runner,
                    area,
                    AreaViewMode.FirstPerson,
                    dark: false,
                    runner.Lighting.EvaluateLighting(area)),
                new SceneFacts([], []));

            List<CubeReliefRequest> reliefs = events
                .Where(e => e.Event == nameof(IGraphicsService.SetCubeRelief))
                .Select(e => e.Relief!.Value)
                .ToList();
            Assert.Equal(3, reliefs.Count);

            List<CubeReliefRequest> plateReliefs = reliefs.Where(r => r.Picture == "######\n#....#\n#.##.#\n######").ToList();
            Assert.Equal(2, plateReliefs.Count);
            Assert.All(plateReliefs, r =>
            {
                Assert.Equal(2u, r.Border);
                Assert.Equal(0.25f, r.Wear);
            });
            Assert.NotEqual(plateReliefs[0].Material, plateReliefs[1].Material);

            CubeReliefRequest treadRelief = Assert.Single(reliefs, r => r.Picture == "....\n##..\n....\n..##");
            Assert.Equal(0u, treadRelief.Border);
            Assert.Equal(0f, treadRelief.Wear);

            int lastReliefIndex = events.FindLastIndex(e => e.Event == nameof(IGraphicsService.SetCubeRelief));
            int firstScenePresent = events.FindIndex(e => e.Event == nameof(IVoxelScenePresentationService.ProjectSceneDirectional));
            int firstBodiesPresent = events.FindIndex(e => e.Event == nameof(IVoxelBodiesService.CreatePresentation));
            Assert.True(firstScenePresent > lastReliefIndex, "SetCubeRelief must run before VoxelScenePresentation.ProjectSceneDirectional.");
            Assert.True(firstBodiesPresent > lastReliefIndex, "SetCubeRelief must run before VoxelBodies.CreatePresentation.");

            renderer.Leave();
            runner.DisposeSpatial();
        });
    }
}
