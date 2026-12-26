using System.Numerics;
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
using RustyTales.Presentation;
using Xunit;

namespace RustyTales.Tests;

/// <summary>Optional 3D <c>.glb</c> <c>mesh</c> and <c>model</c> visuals on <c>area.interactables</c> and generator <c>emit.interactables</c> (#12765).</summary>
public sealed class InteractableMeshTests
{
    private static readonly string SentinelGlb = Path.Combine(
        Rules.RepositoryRoot, "modules", "wizardry-art", "models", "clockwork_sentinel.glb");

    private static (string RulesDir, string ArtDir, string CampaignDir) WriteFixture(
        TempModules scratch,
        string interactablesJson,
        string? generatorJson = null)
    {
        string rulesDir = Rules.WriteSmallRuleset(scratch);
        scratch.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }""");

        string artDir = scratch.Module("mesh-art", "assets");
        Directory.CreateDirectory(Path.Combine(artDir, "meshes"));
        File.Copy(SentinelGlb, Path.Combine(artDir, "meshes", "medkit.glb"));
        File.WriteAllBytes(Path.Combine(artDir, "icon.png"), TestFiles.SolidPng(8, 8, 220, 60, 60));
        scratch.Write("mesh-art/assets.json", """
            [
              { "type": "asset", "id": "medkit_mesh", "media": "mesh", "file": "meshes/medkit.glb" },
              {
                "type": "asset",
                "id": "sentinel_model",
                "media": "model",
                "file": "meshes/medkit.glb",
                "figure": { "kind": "rigged_glb", "height": 1.6 }
              },
              { "type": "asset", "id": "icon_img", "media": "image", "file": "icon.png" },
              { "type": "asset", "id": "icon_sheet", "media": "sheet", "file": "icon.png", "frame_size": [8, 8], "faces": "right", "height": 0.8 }
            ]
            """);

        string campDir = scratch.Module(
            "mesh-camp",
            "campaign",
            requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("mesh-art", "*")}");
        scratch.Write("mesh-camp/hero.json", """
            {
              "type": "character",
              "id": "hero",
              "name": "Ada",
              "stats": { "str": 12 },
              "vitals": { "tracks": { "hit_points": { "current": 10, "max": 20 } } },
              "progression": { "creation": "rules:c", "levels": [{ "class": "rules:warrior", "gain": 20 }], "experience": 0 }
            }
            """);

        string extra = generatorJson is null ? string.Empty : $",\n{generatorJson}";
        scratch.Write("mesh-camp/campaign.json", $$"""
            [
              {
                "type": "area",
                "id": "bay",
                "name": "Bay",
                "clock": { "mode": "real_time" },
                "continuous": { "bounds": { "min": [0, 0, 0], "max": [4, 4, 3] }, "eye_height": 1.5 },
                "map": [
                  "+--+--+--+--+",
                  "|           |",
                  "+  +  +  +  +",
                  "|           |",
                  "+  +  +  +  +",
                  "|           |",
                  "+  +  +  +  +",
                  "|           |",
                  "+--+--+--+--+"
                ],
                "entries": { "start": { "at": [1, 1], "facing": "east" } },
                "interactables": {{interactablesJson}}
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Mesh Pickups",
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"],
                "start": { "area": "bay", "entry": "start" }
              }{{extra}}
            ]
            """);
        return (rulesDir, artDir, campDir);
    }

    [Fact]
    public void AreaInteractablesSupportMeshModelAndSpriteAndHideOnCollect()
    {
        using TempModules scratch = new();
        (_, _, string campDir) = WriteFixture(scratch, """
            [
              {
                "id": "medkit",
                "name": "Medkit",
                "kind": "pickup",
                "pos": [1.5, 1.5, 0.0],
                "auto_collect": true,
                "collect_radius": 1.2,
                "mesh": "mesh-art:medkit_mesh",
                "scale": 0.75,
                "yaw": 90,
                "spin_speed": 45,
                "bob": 0.08,
                "operations": [{ "op": "heal", "track": "rules:hit_points", "amount": "5" }]
              },
              {
                "id": "statue",
                "name": "Sentinel",
                "kind": "fixture",
                "pos": [2.5, 1.5, 0.0],
                "model": "mesh-art:sentinel_model",
                "scale": 0.5,
                "yaw": 180
              },
              {
                "id": "poster",
                "name": "Poster",
                "kind": "sign",
                "pos": [3.0, 2.0, 0.0],
                "sprite": "mesh-art:icon_img",
                "height": 0.6
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
            CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 1))
            {
                SpatialBackend = new RustyTales.Presentation.Spatial.EngineSpatialBackend(engine.Spatial),
            };
            runner.Begin(DeterministicRandom.Shared);

            IReadOnlyList<WorldInteraction.InteractableSpriteVisual> visuals = WorldInteraction.VisibleInteractableSprites(runner, runner.State.Area);
            Assert.Equal(3, visuals.Count);

            WorldInteraction.InteractableSpriteVisual medkit = Assert.Single(visuals, v => v.Id == "medkit");
            Assert.Equal(WorldInteraction.InteractableVisualKind.Mesh, medkit.Kind);
            Assert.Equal("mesh-art:medkit_mesh", medkit.Asset.QualifiedId);
            Assert.Equal(0.75f, medkit.Scale);
            Assert.Equal(90f, medkit.YawDegrees);
            Assert.Equal(45f, medkit.SpinSpeedDegrees);
            Assert.Equal(0.08f, medkit.BobAmplitude);

            WorldInteraction.InteractableSpriteVisual statue = Assert.Single(visuals, v => v.Id == "statue");
            Assert.Equal(WorldInteraction.InteractableVisualKind.Model, statue.Kind);
            Assert.Equal(0.8f, statue.Height, 3);
            Assert.Equal(180f, statue.YawDegrees);

            WorldInteraction.InteractableSpriteVisual poster = Assert.Single(visuals, v => v.Id == "poster");
            Assert.Equal(WorldInteraction.InteractableVisualKind.Sprite, poster.Kind);
            Assert.Equal(0.6f, poster.Height, 3);

            // Advance clock -> party at [1.5, 1.5] auto-collects medkit, hiding its 3D mesh while leaving statue & poster.
            runner.Advance(100, DeterministicRandom.Shared);
            IReadOnlyList<WorldInteraction.InteractableSpriteVisual> after = WorldInteraction.VisibleInteractableSprites(runner, runner.State.Area);
            Assert.DoesNotContain(after, v => v.Id == "medkit");
            Assert.Contains(after, v => v.Id == "statue");
            Assert.Contains(after, v => v.Id == "poster");
            runner.DisposeSpatial();
        });
    }

    [Fact]
    public void GeneratorEmittedInteractablesPreserveMeshAndSetWallMountYaw()
    {
        using TempModules scratch = new();
        (_, _, string campDir) = WriteFixture(
            scratch,
            "[]",
            generatorJson: """
                {
                  "type": "generator",
                  "id": "gen_bay",
                  "size": [5, 5],
                  "terrain": {
                    "rock": { "glyph": "#", "solid": true },
                    "floor": { "glyph": "." }
                  },
                  "layers": [
                    { "id": "fill", "step": "fill", "terrain": "rock" },
                    { "id": "room", "step": "rooms", "count": "1", "width": [2, 2], "height": [2, 2], "terrain": "floor" },
                    { "id": "entry", "step": "place", "feature": "entry", "terrain": "floor" },
                    { "id": "med", "step": "place", "feature": "med", "terrain": "floor" },
                    { "id": "panel", "step": "place", "feature": "panel", "terrain": "floor" }
                  ],
                  "emit": {
                    "view": "first_person",
                    "area": {
                      "name": "Generated Bay",
                      "clock": { "mode": "real_time" },
                      "continuous": { "bounds": { "min": [0, 0, 0], "max": [5, 5, 3] }, "eye_height": 1.5 }
                    },
                    "entries": { "start": "entry" },
                    "interactables": {
                      "med": {
                        "name": "Stimpack",
                        "kind": "pickup",
                        "auto_collect": true,
                        "mesh": "mesh-art:medkit_mesh",
                        "scale": 0.6,
                        "spin_speed": 60,
                        "bob": 0.05
                      },
                      "panel": {
                        "name": "Wall Switch",
                        "kind": "lever",
                        "mount": "wall",
                        "mesh": "mesh-art:medkit_mesh",
                        "scale": 0.5
                      }
                    }
                  }
                },
                {
                  "type": "area",
                  "id": "gen_area",
                  "name": "Gen Area",
                  "generate": { "generator": "gen_bay", "seed": 7 }
                }
                """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));

        Definition genArea = set.Rules!.OfType(DefinitionTypes.Area).Single(a => a.Id == "gen_area");
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        IReadOnlyList<WorldInteraction.InteractableSpriteVisual> visuals = WorldInteraction.VisibleInteractableSprites(runner, genArea);
        WorldInteraction.InteractableSpriteVisual med = Assert.Single(visuals, v => v.Id == "med_1");
        Assert.Equal(WorldInteraction.InteractableVisualKind.Mesh, med.Kind);
        Assert.Equal(0.6f, med.Scale);
        Assert.Equal(60f, med.SpinSpeedDegrees);
        Assert.Equal(0.05f, med.BobAmplitude);

        WorldInteraction.InteractableSpriteVisual panel = Assert.Single(visuals, v => v.Id == "panel_1");
        Assert.Equal(WorldInteraction.InteractableVisualKind.Mesh, panel.Kind);
        Assert.NotNull(panel.YawDegrees);
    }

    [Theory]
    [InlineData(
        """[{ "id": "dup", "name": "Dup", "pos": [1, 1, 0], "sprite": "mesh-art:icon_img", "mesh": "mesh-art:medkit_mesh" }]""",
        "at most one of sprite, mesh, model, or cube_object")]
    [InlineData(
        """[{ "id": "dup2", "name": "Dup2", "pos": [1, 1, 0], "mesh": "mesh-art:medkit_mesh", "model": "mesh-art:sentinel_model" }]""",
        "at most one of sprite, mesh, model, or cube_object")]
    [InlineData(
        """[{ "id": "negbob", "name": "BadBob", "pos": [1, 1, 0], "mesh": "mesh-art:medkit_mesh", "bob": -0.2 }]""",
        "bob must be >= 0")]
    [InlineData(
        """[{ "id": "badmodel", "name": "BadModel", "pos": [1, 1, 0], "model": "mesh-art:icon_sheet" }]""",
        "must be a 3D model asset")]
    public void InvalidInteractableVisualsReportDiagnostics(string interactablesJson, string expectedMessage)
    {
        using TempModules scratch = new();
        (_, _, string campDir) = WriteFixture(scratch, interactablesJson);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.False(set.IsValid);
        Assert.Contains(set.Diagnostics, d => d.Message.Contains(expectedMessage, StringComparison.Ordinal));
    }

    [Fact]
    public void SceneViewRendersInteractableMeshSpinsBobsAndRemovesWhenCollected()
    {
        using TempModules scratch = new();
        (string rulesDir, string artDir, string campDir) = WriteFixture(scratch, """
            [
              {
                "id": "medkit",
                "name": "Medkit",
                "kind": "pickup",
                "pos": [2.5, 1.5, 0.2],
                "auto_collect": true,
                "collect_radius": 0.4,
                "mesh": "mesh-art:medkit_mesh",
                "scale": 0.5,
                "yaw": 90,
                "spin_speed": 90,
                "bob": 0.1,
                "operations": [{ "op": "heal", "track": "rules:hit_points", "amount": "5" }]
              }
            ]
            """);

        List<string> containers =
        [
            EngineContentTests.Pack(rulesDir, scratch),
            EngineContentTests.Pack(artDir, scratch),
            EngineContentTests.Pack(campDir, scratch),
        ];

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            List<AppearanceFact[]> publishedBatches = [];
            object graphics = Relay.Of(engine.Graphics, (method, arguments) =>
            {
                if (method.Name == nameof(IGraphicsService.PublishChanges) && arguments[0] is AppearanceChangesRequest req)
                {
                    (ReadOnlyMemory<AppearanceFact> upserts, _, _) = req;
                    publishedBatches.Add(upserts.ToArray());
                }

                return null;
            });
            IEngineContext watched = Relay.Of(engine, (method, _) => method.Name == "get_Graphics" ? graphics : null);

            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            Assert.True(new TalesDebugModule(session, watched, () => { }).Start("mesh-camp", "1").Succeeded);

            using SceneView view = new(watched, library);
            view.Advance(0, 1, 1.0 / 60.0, 1.0 / 60.0);
            view.Show(session);

            // At least one published AppearanceFact has the medkit's world position (2.5, 0.2, 1.5) and scale 0.5.
            AppearanceFact initial = Assert.Single(
                publishedBatches.Last(),
                f => MathF.Abs(f.Transform.Translation.X - 2.5f) < 0.01f
                    && MathF.Abs(f.Transform.Translation.Z - 1.5f) < 0.01f
                    && MathF.Abs(f.Transform.Scale.X - 0.5f) < 0.01f);
            ulong meshObjectId = initial.ObjectId;
            Quaternion rot0 = initial.Transform.Rotation;
            float y0 = initial.Transform.Translation.Y;

            // Advance 0.5 s and Tick() -> spin_speed & bob update the published transform without rebuilding the area.
            int beforeTick = publishedBatches.Count;
            view.Advance(30, 30, 1.0 / 60.0, 0.5);
            view.Tick();
            Assert.True(publishedBatches.Count > beforeTick);
            AppearanceFact spun = Assert.Single(publishedBatches.Last(), f => f.ObjectId == meshObjectId);
            Assert.NotEqual(rot0, spun.Transform.Rotation);
            Assert.NotEqual(y0, spun.Transform.Translation.Y);

            // Mark collected and Show() -> mesh disappears from published scene.
            WorldInteractionDomain.StateOf(session.Runner!.State.Domains).Opened.Add(WorldInteractionState.Key(session.Runner.State.Area.QualifiedId, "medkit"));
            view.Show(session);
            Assert.DoesNotContain(publishedBatches.Last(), f => f.ObjectId == meshObjectId);
        });
    }

    [Fact]
    public void SceneViewModelInteractableSpinsBobsMatchesDefaultYawAndPreservesSmallScales()
    {
        using TempModules scratch = new();
        (string rulesDir, string artDir, string campDir) = WriteFixture(scratch, """
            [
              {
                "id": "model_default_yaw",
                "name": "Model Default Yaw",
                "kind": "pickup",
                "pos": [2.0, 1.5, 0.2],
                "model": "mesh-art:sentinel_model",
                "spin_speed": 90,
                "bob": 0.1
              },
              {
                "id": "model_zero_yaw",
                "name": "Model Zero Yaw",
                "kind": "pickup",
                "pos": [3.0, 1.5, 0.2],
                "model": "mesh-art:sentinel_model",
                "yaw": 0
              },
              {
                "id": "tiny_mesh",
                "name": "Tiny Millimetre Mesh",
                "kind": "pickup",
                "pos": [2.0, 2.5, 0.0],
                "mesh": "mesh-art:medkit_mesh",
                "scale": 0.001
              },
              {
                "id": "tiny_model",
                "name": "Tiny Model",
                "kind": "pickup",
                "pos": [3.0, 2.5, 0.0],
                "model": "mesh-art:sentinel_model",
                "scale": 0.02
              }
            ]
            """);

        List<string> containers =
        [
            EngineContentTests.Pack(rulesDir, scratch),
            EngineContentTests.Pack(artDir, scratch),
            EngineContentTests.Pack(campDir, scratch),
        ];

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            List<AppearanceFact[]> publishedBatches = [];
            object graphics = Relay.Of(engine.Graphics, (method, arguments) =>
            {
                if (method.Name == nameof(IGraphicsService.PublishChanges) && arguments[0] is AppearanceChangesRequest req)
                {
                    (ReadOnlyMemory<AppearanceFact> upserts, _, _) = req;
                    publishedBatches.Add(upserts.ToArray());
                }

                return null;
            });
            IEngineContext watched = Relay.Of(engine, (method, _) => method.Name == "get_Graphics" ? graphics : null);

            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            Assert.True(new TalesDebugModule(session, watched, () => { }).Start("mesh-camp", "1").Succeeded);

            IReadOnlyList<WorldInteraction.InteractableSpriteVisual> visuals = WorldInteraction.VisibleInteractableSprites(session.Runner!, session.Runner!.State.Area);
            Assert.Equal(0.001f, Assert.Single(visuals, v => v.Id == "tiny_mesh").Scale, 6);
            Assert.Equal(0.032f, Assert.Single(visuals, v => v.Id == "tiny_model").Height, 5);

            using SceneView view = new(watched, library);
            view.Advance(0, 1, 1.0 / 60.0, 0.0);
            view.Show(session);

            AppearanceFact[] initial = publishedBatches.Last();
            AppearanceFact defaultYawModel = Assert.Single(initial, f => MathF.Abs(f.Transform.Translation.X - 2.0f) < 0.01f && MathF.Abs(f.Transform.Translation.Z - 1.5f) < 0.01f);
            AppearanceFact zeroYawModel = Assert.Single(initial, f => MathF.Abs(f.Transform.Translation.X - 3.0f) < 0.01f && MathF.Abs(f.Transform.Translation.Z - 1.5f) < 0.01f);
            AppearanceFact tinyMesh = Assert.Single(initial, f => MathF.Abs(f.Transform.Translation.X - 2.0f) < 0.01f && MathF.Abs(f.Transform.Translation.Z - 2.5f) < 0.01f);
            AppearanceFact tinyModel = Assert.Single(initial, f => MathF.Abs(f.Transform.Translation.X - 3.0f) < 0.01f && MathF.Abs(f.Transform.Translation.Z - 2.5f) < 0.01f);

            // R12765-2: Omitting model yaw matches explicit yaw: 0.
            Assert.True(MathF.Abs(Quaternion.Dot(defaultYawModel.Transform.Rotation, zeroYawModel.Transform.Rotation)) > 0.9999f,
                $"Expected omitted yaw {defaultYawModel.Transform.Rotation} to match explicit yaw:0 {zeroYawModel.Transform.Rotation}.");

            // R12765-3: Small positive mesh and model scales are preserved without billboard clamping.
            Assert.Equal(0.001f, tinyMesh.Transform.Scale.X, 6);
            Assert.Equal(zeroYawModel.Transform.Scale.Y * 0.02f, tinyModel.Transform.Scale.Y, 5);

            // R12765-1: Advancing and calling Tick() without another Show() updates the model's published rotation and Y.
            ulong modelObjectId = defaultYawModel.ObjectId;
            Quaternion rot0 = defaultYawModel.Transform.Rotation;
            float y0 = defaultYawModel.Transform.Translation.Y;
            int beforeTick = publishedBatches.Count;
            view.Advance(30, 30, 1.0 / 60.0, 0.5);
            view.Tick();
            Assert.True(publishedBatches.Count > beforeTick);
            AppearanceFact ticked = Assert.Single(publishedBatches.Last(), f => f.ObjectId == modelObjectId);
            Assert.True(MathF.Abs(Quaternion.Dot(rot0, ticked.Transform.Rotation)) < 0.95f, "Expected model rotation to advance on Tick.");
            Assert.NotEqual(y0, ticked.Transform.Translation.Y);
        });
    }
}
