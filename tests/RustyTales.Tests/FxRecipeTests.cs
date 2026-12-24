using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Debugging;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;

namespace RustyTales.Tests;

/// <summary>Every fx renderer reads and builds a definition through one parser and builder (#12075).</summary>
public sealed class FxRecipeTests
{
    [Fact]
    public void AnOmittedFieldTakesTheDefaultTheSchemaDocuments()
    {
        FxRecipe recipe = Parse("""
            {
              "particles": [
                {},
                { "mode": "burst", "lit": false },
                { "blend": "additive" },
                { "blend": "additive", "lit": true }
              ],
              "sprites": [{ "asset": "art:x" }, { "asset": "art:x", "emission_color": "#ffffff" }],
              "lights": [{ "color": "#ffffff" }],
              "decals": [{ "asset": "art:x", "emission": "#ffffff" }]
            }
            """);

        FxParticleLayer loop = recipe.Particles[0];
        Assert.Equal((10f, 0u, 32u), (loop.Rate, loop.BurstCount, loop.MaxParticles));
        Assert.Equal((0.6f, 1.2f), (loop.LifetimeMin, loop.LifetimeMax));
        Assert.Equal(new Vector3(-0.15f, 0.25f, -0.15f), loop.VelocityMin);
        Assert.Equal(new Vector3(0.15f, 0.65f, 0.15f), loop.VelocityMax);
        Assert.True(loop.Lit);
        Assert.Equal((0f, 12u), (recipe.Particles[1].Rate, recipe.Particles[1].BurstCount));
        Assert.False(recipe.Particles[1].Lit);
        Assert.False(recipe.Particles[2].Lit);
        Assert.True(recipe.Particles[3].Lit);

        Assert.Equal((0.75f, BillboardMode.Cylindrical, 0f), (recipe.Sprites[0].Height, recipe.Sprites[0].Billboard, recipe.Sprites[0].EmissionIntensity));
        Assert.Equal(1f, recipe.Sprites[1].EmissionIntensity);

        FxLightLayer light = Assert.Single(recipe.Lights);
        Assert.Equal((1.5f, 4f, new Vector3(0f, 0.7f, 0f)), (light.Intensity, light.Range, light.Offset));

        FxDecalLayer decal = Assert.Single(recipe.Decals);
        Assert.Equal((new Vector3(0.9f, 0.5f, 0.9f), Vector3.One), (decal.Size, decal.Emission));
    }

    [Fact]
    public void ALightFlickersAroundItsIntensityAndASteadyOneHoldsIt()
    {
        FxLightLayer steady = new(Vector3.One, 2f, 4f, Vector3.Zero);
        FxLightLayer torch = steady with { FlickerSpeed = 6f, FlickerAmount = 0.25f };
        float[] seen = Enumerable.Range(0, 60).Select(frame => torch.IntensityAt(frame / 60.0, phase: 1.37)).ToArray();
        Assert.All(seen, intensity => Assert.InRange(intensity, 1.5f, 2.5f));
        Assert.True(seen.Max() - seen.Min() > 0.5f);
        Assert.Equal(2f, steady.IntensityAt(12.3, phase: 1.37));
    }

    /// <summary>An fx with every layer, on the preview stage and on a weapon: neither drops one.</summary>
    [Fact]
    public void ThePreviewAndAnAttachmentShowEveryLayer()
    {
        using TempModules modules = new();
        string rulesDir = modules.Module("rules", "ruleset");
        modules.Write("rules/attr.json", """{ "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20 }""");
        modules.Write("rules/hp.json", """{ "type": "track", "id": "hp", "name": "HP", "max": "10" }""");
        modules.Write("rules/creation.json", """{ "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "array", "array": [12], "default": true }""");
        string artDir = modules.Module("art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "flame.png"), TestFiles.SolidPng(32, 16, 240, 160, 40));
        File.WriteAllBytes(Path.Combine(artDir, "sigil.png"), TestFiles.SolidPng(16, 16, 240, 220, 120));
        const string fxJson = """
            {
              "type": "fx", "id": "everything", "name": "Everything", "duration": 0.3,
              "particles": [{ "mode": "burst" }],
              "sprites": [{ "asset": "art:flame" }],
              "lights": [{ "color": "#ffaa44", "flicker_speed": 5, "flicker_amount": 0.2 }],
              "decals": [{ "asset": "art:sigil" }]
            }
            """;
        modules.Write("art/assets.json", $$"""
            [
              { "type": "asset", "id": "flame", "media": "sheet", "file": "flame.png", "frame_size": [16, 16] },
              { "type": "asset", "id": "doll", "media": "sheet", "file": "flame.png", "frame_size": [16, 16], "height": 1, "faces": "right", "animations": { "idle": { "frames": [0], "fps": 1 } } },
              { "type": "asset", "id": "sigil", "media": "image", "file": "sigil.png" },
              { "type": "attachment", "id": "brand", "socket": "hand_r", "sprite": "sigil", "fx": "everything" },
              {{fxJson}}
            ]
            """);
        string taleDir = modules.Module("tale", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        modules.Write("tale/campaign.json", """
            [
              { "type": "campaign", "id": "tale", "name": "Fx Tale", "start": { "area": "yard", "entry": "in" }, "party": { "min": 1, "max": 1 } },
              { "type": "area", "id": "yard", "name": "Yard", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } }
            ]
            """);
        string packedDir = Path.Combine(modules.Root, "packed");
        Directory.CreateDirectory(packedDir);
        List<string> containers = [];
        foreach (string dir in new[] { rulesDir, artDir, taleDir })
        {
            string rpak = Path.Combine(packedDir, $"{Path.GetFileName(dir)}.rpak");
            Assert.Null(ContentPacker.Pack(dir, rpak));
            containers.Add(rpak);
        }

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = Assert.Single(session.Campaigns).Bundle, seed = "1" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            Assert.True(session.Rules is not null, string.Join("; ", session.Notes));

            using (SceneView view = new(engine, library))
            {
                TalesDebugModule debug = new(session, engine, () => view.Show(session), view);
                DebugCommandResult shown = debug.FxPreview("b64:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(fxJson)), null, null, null);
                Assert.True(shown.Succeeded, shown.Message);
                AssertEveryLayer(debug);

                // The burst replays on its own after a while; the replay must keep the sprite and the decal.
                for (int frame = 0; frame < 150; frame++)
                {
                    view.Advance((ulong)frame, 1, 1.0 / 60.0, 1.0 / 60.0);
                    view.Tick();
                }

                Assert.True(view.FxPreview.TriggerCount > 1);
                AssertEveryLayer(debug);
                Assert.Equal(["art:sigil"], view.Decals.Images);
                Assert.True(debug.FxClear().Succeeded);
                Assert.Empty(view.Decals.Images);
            }

            SceneIds ids = new();
            using SceneArt art = new(engine, library);
            using SceneRenderers renderers = GameRenderers.BuiltIn().Open(new SceneServices(engine, ids, art));
            using EnvironmentalFx fx = new(engine, ids);
            using SocketAttachments held = new(new AttachmentHost(engine, library, fx, art.TextureFor), ids);
            Definition brand = session.Rules!.Find(DefinitionTypes.Attachment, "art:brand", out _)!;
            Definition holder = session.Rules.Find(DefinitionTypes.Asset, "art:doll", out _)!;
            IFigure figure = renderers.CreateFigure(GameAreaScene.CreateFigureRequest(session.Rules, session.Set!, holder, new Dictionary<string, int>(), FigureBillboard.Facing))!;
            figure.Place(new FigurePose(Vector3.Zero, 0f, FaceRight: true));
            held.Sync(session.Rules, session.Set, [new EquippedAttachment("hand_r", brand, brand)]);
            SceneFacts facts = new();
            held.EmitFacts(figure, faceRight: true, visible: true, facts);
            Assert.Equal(2, facts.Appearances.Count);
            Assert.Equal(["art:sigil"], fx.Decals.Images);
            Assert.Equal(1u, engine.Presentation.Read().ActiveEmitters);
            held.Clear();
            Assert.Empty(fx.Decals.Images);
        });
    }

    /// <summary>
    /// FX Studio's preview starts the Game at its title screen: the recipe's pictures come from the module it
    /// names, a strip without a frame_count plays every frame, and its sprites follow the preview's own clock.
    /// </summary>
    [Fact]
    public void AFreshPreviewShowsItsModulesPicturesAtThePreviewsSpeed()
    {
        using TempModules modules = new();
        string artDir = modules.Module("art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "strip.png"), TestFiles.SolidPng(32, 16, 240, 160, 40));
        modules.Write("art/assets.json", """
            [
              { "type": "asset", "id": "strip", "media": "sheet", "file": "strip.png", "frame_size": [16, 16], "animations": { "burn": { "frames": [0, 1], "fps": 10 } } },
              { "type": "asset", "id": "sigil", "media": "image", "file": "strip.png" }
            ]
            """);
        string rpak = Path.Combine(modules.Root, "art.rpak");
        Assert.Null(ContentPacker.Pack(artDir, rpak));
        const string fxJson = """
            {
              "id": "everything", "name": "Everything",
              "particles": [{ "sprite": "strip", "flipbook_fps": 8 }],
              "sprites": [{ "asset": "art:strip" }],
              "lights": [{ "color": "#ffaa44" }],
              "decals": [{ "asset": "sigil" }]
            }
            """;

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => [ProductContentBundle.OpenContainer(engine.Content, rpak)]);
            GameSession session = new(library);
            session.Refresh();
            Assert.Null(session.Set);
            using SceneView view = new(engine, library);
            TalesDebugModule debug = new(session, engine, () => view.Show(session), view);
            string payload = "b64:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(fxJson));

            JsonNode bare = JsonNode.Parse(debug.FxPreview(payload, null, null, null, "-").Message)!;
            Assert.Equal(["strip", "art:strip", "sigil"], bare["missing"]!.AsArray().Select(name => name!.GetValue<string>()));
            Assert.False(debug.FxPreview(payload, null, null, null, "nowhere").Succeeded);

            DebugCommandResult shown = debug.FxPreview(payload, null, null, null, "art");
            Assert.True(shown.Succeeded, shown.Message);
            Assert.Empty(JsonNode.Parse(shown.Message)!["missing"]!.AsArray());
            AssertEveryLayer(debug);
            Assert.Equal(2, Assert.Single(view.FxPreview.Recipe!.Particles).FrameCount);

            // At 10 frames a second, the second frame comes after 100 ms: six of the Game's frames, or 24 at a quarter speed.
            void Play(int updates)
            {
                for (int update = 0; update < updates; update++)
                {
                    view.Advance((ulong)update, 1, 1.0 / 60.0, 1.0 / 60.0);
                    view.Tick();
                }
            }

            Assert.Equal([0], view.FxPreview.SpriteFrames);
            Play(7);
            Assert.Equal([1], view.FxPreview.SpriteFrames);
            debug.FxTrigger();
            debug.FxTimeScale("0.25");
            Play(20);
            Assert.Equal([0], view.FxPreview.SpriteFrames);
            Play(8);
            Assert.Equal([1], view.FxPreview.SpriteFrames);

            // Paused, only stepping moves it.
            debug.FxTimeScale("0");
            debug.FxTrigger();
            Play(60);
            Assert.Equal([0], view.FxPreview.SpriteFrames);
            debug.FxStep("20");
            Assert.Equal([0], view.FxPreview.SpriteFrames);
            debug.FxStep("8");
            Assert.Equal([1], view.FxPreview.SpriteFrames);
        });
    }

    /// <summary>A picture may be a vignette, which fx draw as its still: the same one in the preview as in play.</summary>
    [Fact]
    public void APreviewDrawsAVignettesStillAsPlayDoes()
    {
        using TempModules modules = new();
        string artDir = modules.Module("art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "still.png"), TestFiles.SolidPng(16, 16, 240, 160, 40));
        const string layers = """
            "particles": [{ "sprite": "scene" }], "sprites": [{ "asset": "scene" }], "lights": [{ "color": "#ffaa44" }], "decals": [{ "asset": "still" }]
            """;
        modules.Write("art/assets.json", $$"""
            [
              { "type": "asset", "id": "still", "media": "image", "file": "still.png" },
              { "type": "asset", "id": "layer", "media": "image", "file": "still.png" },
              { "type": "vignette", "id": "scene", "name": "Scene", "duration": 2, "fallback": "still", "layers": [{ "asset": "layer" }] },
              { "type": "fx", "id": "glimpse", "name": "Glimpse", {{layers}} }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(artDir, [modules.Root]);
        Assert.Empty(set.Diagnostics);
        Definition fx = set.Rules!.Find(DefinitionTypes.Fx, "art:glimpse", out _)!;
        string rpak = Path.Combine(modules.Root, "art.rpak");
        Assert.Null(ContentPacker.Pack(artDir, rpak));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => [ProductContentBundle.OpenContainer(engine.Content, rpak)]);
            GameSession session = new(library);
            session.Refresh();
            using SceneView view = new(engine, library);
            TalesDebugModule debug = new(session, engine, () => view.Show(session), view);
            string payload = "b64:" + Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{ "id": "glimpse", "name": "Glimpse", {{layers}} }"""));
            DebugCommandResult shown = debug.FxPreview(payload, null, null, null, "art");
            Assert.True(shown.Succeeded, shown.Message);
            Assert.Empty(JsonNode.Parse(shown.Message)!["missing"]!.AsArray());
            AssertEveryLayer(debug);
            Assert.Equal(Pictures(FxRecipe.Of(set.Rules, fx)), Pictures(view.FxPreview.Recipe!));
        });

        static List<string?> Pictures(FxRecipe recipe) =>
            [recipe.Particles[0].Sprite?.QualifiedId, recipe.Sprites[0].Picture?.QualifiedId, recipe.Decals[0].Picture?.QualifiedId];
    }

    private static void AssertEveryLayer(TalesDebugModule debug)
    {
        JsonNode status = JsonNode.Parse(debug.FxStatus().Message)!;
        Assert.Equal(
            (1, 1, 1, 1),
            (status["emitters"]!.GetValue<int>(), status["sprites"]!.GetValue<int>(), status["lights"]!.GetValue<int>(), status["decals"]!.GetValue<int>()));
    }

    private static FxRecipe Parse(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return FxRecipe.Parse("test", document.RootElement, null, (_, _) => null);
    }
}
