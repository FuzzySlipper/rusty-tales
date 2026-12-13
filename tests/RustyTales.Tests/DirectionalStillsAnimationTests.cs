using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;

namespace RustyTales.Tests;

/// <summary>
/// Validation and animated pose playback on <c>figure.kind: "directional_stills"</c>
/// (<c>pose * views + view</c>, #11656).
/// </summary>
public sealed class DirectionalStillsAnimationTests
{
    [Fact]
    public void DirectionalStillsSchemaAndValidationAcceptMultiPoseAnimationsAndRejectOutOfRangePoses()
    {
        using (StringWriter schemaOut = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "renderers"], schemaOut, Rules.RepositoryRoot));
            Assert.Contains("pose indices p", schemaOut.ToString(), StringComparison.Ordinal);
        }

        using TempModules scratch = new();
        string modDir = WriteDirectionalSheetModule(scratch, """
            "animations": {
              "idle": { "frames": [0], "fps": 2, "loop": true },
              "walk": { "frames": [1, 2], "fps": 4, "loop": true },
              "attack": { "frames": [3, 4, 5], "fps": 6, "loop": false },
              "die": { "frames": [6, 7], "fps": 4, "loop": false }
            }
            """);

        ModuleSet valid = ModuleLoader.Load(modDir, [scratch.Root]);
        Assert.Empty(valid.Diagnostics);

        // Pose index 8 is out of range for a 32-frame, 4-view sheet (poses 0..7); -1 is also rejected.
        string badDir = WriteDirectionalSheetModule(scratch, """
            "animations": {
              "walk": { "frames": [0, 8], "fps": 4, "loop": true },
              "die": { "frames": [-1], "fps": 4, "loop": false }
            }
            """, id: "bad-dir-art");
        ModuleSet invalid = ModuleLoader.Load(badDir, [scratch.Root]);
        Assert.Contains(invalid.Diagnostics, d =>
            d.Rule == "asset.figure"
            && d.JsonPath == "$[0].animations.walk.frames[1]"
            && d.Message.Contains("Pose 8", StringComparison.Ordinal)
            && d.Message.Contains("0 to 7", StringComparison.Ordinal));
        Assert.Contains(invalid.Diagnostics, d =>
            d.Rule == "asset.figure"
            && d.JsonPath == "$[0].animations.die.frames[0]"
            && d.Message.Contains("Pose -1", StringComparison.Ordinal));
    }

    [Fact]
    public void DirectionalStillsFigureSteersPoseAndCameraViewAcrossLoopOneShotTimedAndStaticSheets()
    {
        using TempModules scratch = new();
        string animDir = WriteDirectionalSheetModule(scratch, """
            "animations": {
              "idle": { "frames": [0], "fps": 2, "loop": true },
              "walk": { "frames": [1, 2], "fps": 4, "loop": true },
              "attack": { "frames": [3, 4, 5], "fps": 6, "loop": false },
              "die": { "frames": [6, 7], "fps": 4, "loop": false }
            }
            """);
        string staticDir = WriteDirectionalSheetModule(scratch, animationsJson: null, id: "static-dir-art");

        ModuleSet animSet = ModuleLoader.Load(animDir, [scratch.Root]);
        Assert.Empty(animSet.Diagnostics);
        Definition animAsset = animSet.Rules!.Find(DefinitionTypes.Asset, "musketeer", out _)!;
        byte[] animPng = File.ReadAllBytes(Path.Combine(animDir, "sheet.png"));

        ModuleSet staticSet = ModuleLoader.Load(staticDir, [scratch.Root]);
        Assert.Empty(staticSet.Diagnostics);
        Definition staticAsset = staticSet.Rules!.Find(DefinitionTypes.Asset, "musketeer", out _)!;
        byte[] staticPng = File.ReadAllBytes(Path.Combine(staticDir, "sheet.png"));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            SceneEye eye = new() { Position = new Vector3(0f, 1f, 5f) }; // South of origin -> view 0 when yaw == 0.

            using ContentReference animRef = engine.Content.AdmitReference(new ContentAdmissionRequest("anim.png", animPng, Array.Empty<ContentSourceFile>()));
            using RenderResource animTex = engine.Graphics.OpenResourceFromContent(new RenderResourceContentRequest(animRef, TextureFilter.Nearest, TextureWrap.Clamp)).Handle;
            using SpriteArt animArt = SpriteArt.Admit(engine.Graphics, animTex, animAsset, animSet.Rules.ImageSizes[animAsset]);
            DirectionalStillsFigure figure = new(engine.Graphics, eye, animArt, views: 4, objectId: 100);
            List<IDisposable> retired = [];
            try
            {
                figure.Place(new FigurePose(Vector3.Zero, 0f, true));
                Assert.True(figure.HasAnimation("idle"));
                Assert.True(figure.HasAnimation("walk"));
                Assert.True(figure.HasAnimation("attack"));
                Assert.True(figure.HasAnimation("die"));
                Assert.False(figure.HasAnimation("dance"));

                // Looping walk: pose 1 -> 2 -> 1 at 4 fps (0.25s per pose).
                figure.Play("walk");
                Assert.Equal(1, figure.Pose);
                Assert.Equal(0, figure.View);
                Assert.Equal(4, figure.Frame); // 1 * 4 + 0

                // Mid-frame tick and duplicate Play("walk") must NOT restart the loop.
                Assert.False(figure.Step(0.15));
                figure.Play("walk");
                Assert.True(figure.Step(0.15)); // total 0.30s >= 0.25s -> pose 2!
                Assert.Equal(2, figure.Pose);
                Assert.Equal(8, figure.Frame); // 2 * 4 + 0

                // Camera orbits around the figure while pose stays at 2 (delta = 0).
                eye.Position = new Vector3(-5f, 1f, 0f); // West -> view 1
                Assert.True(figure.Step(0));
                Assert.Equal(1, figure.View);
                Assert.Equal(9, figure.Frame); // 2 * 4 + 1

                eye.Position = new Vector3(0f, 1f, -5f); // North -> view 2
                Assert.True(figure.Step(0));
                Assert.Equal(2, figure.View);
                Assert.Equal(10, figure.Frame); // 2 * 4 + 2

                eye.Position = new Vector3(5f, 1f, 0f); // East -> view 3
                Assert.True(figure.Step(0));
                Assert.Equal(3, figure.View);
                Assert.Equal(11, figure.Frame); // 2 * 4 + 3

                // Steady step with no pose or view change reports false.
                Assert.False(figure.Step(0));

                // Advancing another 0.25s wraps walk back to pose 1 while keeping view 3.
                Assert.True(figure.Step(0.25));
                Assert.Equal(1, figure.Pose);
                Assert.Equal(3, figure.View);
                Assert.Equal(7, figure.Frame); // 1 * 4 + 3

                // One-shot die: steps 6 -> 7, holds 7 forever, still follows camera orbit.
                figure.Play("die", loop: false);
                Assert.Equal(6, figure.Pose);
                Assert.Equal(27, figure.Frame); // 6 * 4 + 3

                Assert.True(figure.Step(0.3));
                Assert.Equal(7, figure.Pose);
                Assert.Equal(31, figure.Frame); // 7 * 4 + 3

                Assert.False(figure.Step(5.0));
                Assert.Equal(7, figure.Pose);

                eye.Position = new Vector3(0f, 1f, 5f); // Back to South -> view 0
                Assert.True(figure.Step(0));
                Assert.Equal(7, figure.Pose);
                Assert.Equal(0, figure.View);
                Assert.Equal(28, figure.Frame); // 7 * 4 + 0

                // PlayTimed maps attack [3, 4, 5] proportionally across 0.6s (0.2s each).
                figure.PlayTimed("attack", durationSeconds: 0.6f, elapsedSeconds: 0.25f);
                Assert.Equal(4, figure.Pose);
                Assert.Equal(16, figure.Frame); // 4 * 4 + 0

                Assert.True(figure.Step(0.2)); // 0.45s -> pose 5
                Assert.Equal(5, figure.Pose);
                Assert.Equal(20, figure.Frame); // 5 * 4 + 0

                Assert.False(figure.Step(1.0)); // stays on final pose 5
                Assert.Equal(5, figure.Pose);
            }
            finally
            {
                figure.Retire(retired);
                retired.ForEach(d => d.Dispose());
            }

            // Backward compatibility: pose-0-only sheet without animations stays at pose 0 and switches views.
            using ContentReference staticRef = engine.Content.AdmitReference(new ContentAdmissionRequest("static.png", staticPng, Array.Empty<ContentSourceFile>()));
            using RenderResource staticTex = engine.Graphics.OpenResourceFromContent(new RenderResourceContentRequest(staticRef, TextureFilter.Nearest, TextureWrap.Clamp)).Handle;
            using SpriteArt staticArt = SpriteArt.Admit(engine.Graphics, staticTex, staticAsset, staticSet.Rules.ImageSizes[staticAsset]);
            DirectionalStillsFigure staticFigure = new(engine.Graphics, eye, staticArt, views: 4, objectId: 101);
            List<IDisposable> staticRetired = [];
            try
            {
                staticFigure.Place(new FigurePose(Vector3.Zero, 0f, true));
                Assert.False(staticFigure.HasAnimation("idle"));
                staticFigure.Play("idle");
                staticFigure.PlayTimed("attack", 0.5f, 0.2f);
                eye.Position = new Vector3(-5f, 1f, 0f); // view 1
                Assert.True(staticFigure.Step(0.5));
                Assert.Equal(0, staticFigure.Pose);
                Assert.Equal(1, staticFigure.View);
                Assert.Equal(1, staticFigure.Frame);
            }
            finally
            {
                staticFigure.Retire(staticRetired);
                staticRetired.ForEach(d => d.Dispose());
            }
        });
    }

    private static string WriteDirectionalSheetModule(TempModules scratch, string? animationsJson, string id = "dir-art")
    {
        string modDir = scratch.Module(id, "assets");
        // rgba-32x96.png at frame_size [8, 12] = 4 columns (views 0..3) x 8 rows (poses 0..7) = 32 frames.
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(modDir, "sheet.png"), overwrite: true);
        string animSection = animationsJson is null ? "" : $",\n    {animationsJson}";
        scratch.Write($"{id}/assets.json", $$"""
        [
          {
            "type": "asset",
            "id": "musketeer",
            "media": "sheet",
            "file": "sheet.png",
            "frame_size": [8, 12],
            "faces": "right",
            "anchor": [4, 11],
            "height": 0.72,
            "figure": { "kind": "directional_stills", "views": 4 }{{animSection}}
          }
        ]
        """);
        return modDir;
    }
}
