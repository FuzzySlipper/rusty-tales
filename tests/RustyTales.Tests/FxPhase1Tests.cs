using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Debugging;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Modules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;

namespace RustyTales.Tests;

/// <summary>FX Phase 1: Core declarative fx recipes, area.atmosphere validation, schema docs, and Engine SceneView realization.</summary>
public sealed class FxPhase1Tests
{
    [Fact]
    public void FxDefinitionsAreArtOnlyAndValidateAllLayerConstraints()
    {
        using TempModules modules = new();
        string rules = modules.Module("rules", "ruleset");
        modules.Write("rules/bad_fx.json", """{ "type": "fx", "id": "nope", "lights": [ { "color": "#ffaa44" } ] }""");
        Assert.Equal("fx.module", Assert.Single(ModuleLoader.Load(rules, []).Diagnostics).Rule);

        string art = modules.Module("art", "assets");
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(art, "spark.png"));
        File.WriteAllText(Path.Combine(art, "beam.wgsl"), "// wgsl placeholder\n");
        modules.Write("art/spark.json", """{ "type": "asset", "id": "spark", "media": "image", "file": "spark.png" }""");
        modules.Write("art/sheet.json", """{ "type": "asset", "id": "sheet", "media": "sheet", "file": "spark.png", "frame_size": [32, 48], "animations": { "burn": { "frames": [0, 1], "fps": 6 } } }""");

        modules.Write("art/good_fx.json", """
            {
              "type": "fx",
              "id": "good",
              "name": "Good FX",
              "duration": 1.2,
              "particles": [
                {
                  "mode": "loop",
                  "blend": "additive",
                  "sprite": "spark",
                  "rate": 10,
                  "max_particles": 24,
                  "lifetime": [0.4, 1.0],
                  "size_curve": [ { "age": 0, "value": 0.08 }, { "age": 1, "value": 0.01 } ],
                  "color_curve": [ { "age": 0, "color": "#ffaa44ff" }, { "age": 1, "color": "#ff220000" } ]
                }
              ],
              "sprites": [
                { "asset": "sheet", "animation": "burn", "blend": "additive", "emission_color": "#ffaa44", "emission_intensity": 1.4, "wind_bend": 0.2, "wind_whole_texels": true }
              ],
              "lights": [
                { "color": "#ff9e42", "intensity": 1.5, "range": 4.0, "flicker_speed": 6.0, "flicker_amount": 0.2 }
              ],
              "decals": [
                { "asset": "spark", "size": [0.8, 0.4, 0.8], "color": "#ffffffcc", "emission": "#ff6622", "emission_intensity": 1.2, "rotation": 45 }
              ],
              "shader": { "file": "beam.wgsl", "params": { "speed": 1.5 } }
            }
            """);
        Assert.Empty(ModuleLoader.Load(art, []).Diagnostics);

        // Broken FX definitions report exact rule IDs and JSON paths.
        modules.Write("art/empty_fx.json", """{ "type": "fx", "id": "empty" }""");
        modules.Write("art/broken_fx.json", """
            {
              "type": "fx",
              "id": "broken",
              "duration": 0,
              "particles": [
                {
                  "max_particles": 2000,
                  "lifetime": [1.5, 0.5],
                  "size_curve": [ { "age": 0.8, "value": 0.1 }, { "age": 0.2, "value": -1 } ],
                  "color_curve": [ { "age": 0, "color": "orange" } ]
                }
              ],
              "sprites": [ { "asset": "sheet", "animation": "missing", "height": 0 } ],
              "lights": [ { "color": "warm", "range": 0, "flicker_amount": 1.5 } ],
              "decals": [ { "asset": "sheet", "size": [0, 1, 1] } ],
              "shader": { "file": "source/nope.glsl" }
            }
            """);
        var diags = ModuleLoader.Load(art, []).Diagnostics.Select(d => (d.Rule, Path.GetFileName(d.File!), d.JsonPath!)).Order().ToList();
        Assert.Contains(("fx.empty", "empty_fx.json", "$"), diags);
        Assert.Contains(("fx.duration", "broken_fx.json", "$.duration"), diags);
        Assert.Contains(("fx.particles", "broken_fx.json", "$.particles[0].max_particles"), diags);
        Assert.Contains(("fx.particles", "broken_fx.json", "$.particles[0].lifetime"), diags);
        Assert.Contains(("fx.particles", "broken_fx.json", "$.particles[0].size_curve[1].age"), diags);
        Assert.Contains(("fx.particles", "broken_fx.json", "$.particles[0].size_curve[1].value"), diags);
        Assert.Contains(("fx.color", "broken_fx.json", "$.particles[0].color_curve[0].color"), diags);
        Assert.Contains(("fx.sprites", "broken_fx.json", "$.sprites[0].animation"), diags);
        Assert.Contains(("fx.sprites", "broken_fx.json", "$.sprites[0].height"), diags);
        Assert.Contains(("fx.color", "broken_fx.json", "$.lights[0].color"), diags);
        Assert.Contains(("fx.lights", "broken_fx.json", "$.lights[0].range"), diags);
        Assert.Contains(("fx.lights", "broken_fx.json", "$.lights[0].flicker_amount"), diags);
        Assert.Contains(("fx.decals", "broken_fx.json", "$.decals[0].asset"), diags);
        Assert.Contains(("fx.decals", "broken_fx.json", "$.decals[0].size[0]"), diags);
        Assert.Contains(("fx.shader", "broken_fx.json", "$.shader.file"), diags);
    }

    [Fact]
    public void EnvironmentalFxRealizesAtmosphereEmittersSpritesLightsAndDecalsThroughEngine()
    {
        using TempModules modules = new();
        string rulesDir = modules.Module("rules", "ruleset");
        modules.Write("rules/attr.json", """{ "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20 }""");
        modules.Write("rules/hp.json", """{ "type": "track", "id": "hp", "name": "HP", "max": "10" }""");
        modules.Write("rules/creation.json", """{ "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "array", "array": [12], "default": true }""");

        string artDir = modules.Module("art", "assets");
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(artDir, "sheet.png"));
        modules.Write("art/assets.json", """
            [
              { "type": "asset", "id": "sigil", "media": "image", "file": "sheet.png" },
              { "type": "asset", "id": "flame", "media": "sheet", "file": "sheet.png", "frame_size": [32, 48], "animations": { "burn": { "frames": [0, 1], "fps": 6 } } }
            ]
            """);
        modules.Write("art/fx.json", """
            [
              {
                "type": "fx",
                "id": "dust",
                "particles": [ { "mode": "loop", "rate": 6, "max_particles": 16, "sampling": "linear" } ]
              },
              {
                "type": "fx",
                "id": "brazier",
                "particles": [ { "mode": "loop", "blend": "additive", "rate": 12, "max_particles": 24, "sampling": "nearest", "softness": 0.1 } ],
                "sprites": [ { "asset": "flame", "animation": "burn", "blend": "additive", "height": 0.6, "emission_color": "#ffaa44", "emission_intensity": 1.3, "wind_bend": 0.15, "wind_whole_texels": true } ],
                "lights": [ { "color": "#ff9e42", "intensity": 1.6, "range": 4.0, "flicker_speed": 5.0, "flicker_amount": 0.2 } ],
                "decals": [ { "asset": "sigil", "size": [0.8, 0.4, 0.8], "emission": "#ff7722", "emission_intensity": 1.2 } ]
              }
            ]
            """);

        string taleDir = modules.Module("tale", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        modules.Write("tale/campaign.json", """
            [
              { "type": "campaign", "id": "tale", "name": "FX Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 1 } },
              { "type": "variable", "id": "lit", "value_type": "boolean", "initial": "true" }
            ]
            """);
        modules.Write("tale/hall.json", """
            {
              "type": "area",
              "id": "hall",
              "name": "Hall",
              "atmosphere": {
                "fog": { "mode": "linear", "color": "#121018", "start": 1.5, "end": 6.0 },
                "bloom": { "threshold": 1.05, "intensity": 0.35 },
                "wind": { "direction": [1, 0], "strength": 0.4, "gust": 0.15 },
                "precipitation": { "drops": 20, "shape": "flake", "velocity": [0, -0.3, 0], "size": 0.02, "color": "#ffffff66", "pixel_size": 2 },
                "fx": ["art:dust"]
              },
              "map": ["+--+--+", "|     |", "+--+--+"],
              "cells": [
                { "at": [1, 0], "fx": [ { "fx": "art:brazier", "offset": [0, 0.1, 0], "when": "campaign.var.lit" } ] }
              ],
              "entries": { "in": { "at": [0, 0], "facing": "east" } }
            }
            """);

        Assert.Empty(ModuleLoader.Load(taleDir, [modules.Root]).Diagnostics);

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
            using SceneView view = new(engine, library);

            string campaignBundle = Assert.Single(session.Campaigns).Bundle;
            Run(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = campaignBundle, seed = "1" }));
            Run(session, engine, """{ "action": "roll", "name": "Ada" }""");
            Run(session, engine, """{ "action": "begin" }""");

            view.Show(session);
            PresentationFactsResult facts = engine.Presentation.Read();
            Assert.Empty(facts.ParticleDiagnostics.ToArray());
            Assert.Equal(2u, facts.ActiveEmitters);
            Assert.Equal(1u, engine.CameraView.ReadDecals().Decals);
            Assert.Equal(1u, engine.CameraView.ReadDecals().Emissive);

            // Opening inventory for a character without a 3D paperdoll figure keeps the world camera
            // and area FX live behind compact inventory drawers.
            session.ShowInventory(0);
            view.Show(session);
            Assert.Equal(2u, engine.Presentation.Read().ActiveEmitters);
            Assert.Equal(1u, engine.CameraView.ReadDecals().Decals);

            // Closing inventory leaves area FX intact.
            session.ShowInventory(null);
            view.Show(session);
            Assert.Equal(2u, engine.Presentation.Read().ActiveEmitters);
            Assert.Equal(1u, engine.CameraView.ReadDecals().Decals);

            // Quitting clears all emitters and decals cleanly.
            session.Quit();
            view.Show(session);
            Assert.Equal(0u, engine.Presentation.Read().ActiveEmitters);
            Assert.Equal(0u, engine.CameraView.ReadDecals().Decals);
        });
    }

    [Fact]
    public void AViewDrawsOneDecalImageAndReportsADecalOnAnother()
    {
        // rusty-goldbox #11938 review: two stamps on different images drew the first image for both. Until
        // rusty-engine #11971 a view shows one decal image; a decal on another isn't drawn and is reported.
        using TempModules modules = new();
        string rulesDir = modules.Module("rules", "ruleset");
        modules.Write("rules/attr.json", """{ "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20 }""");
        modules.Write("rules/hp.json", """{ "type": "track", "id": "hp", "name": "HP", "max": "10" }""");
        modules.Write("rules/creation.json", """{ "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "array", "array": [12], "default": true }""");
        string artDir = modules.Module("art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "scorch.png"), RuntimeTileMutationTests.SolidPng(16, 16, 40, 30, 20));
        File.WriteAllBytes(Path.Combine(artDir, "sigil.png"), RuntimeTileMutationTests.SolidPng(16, 16, 240, 220, 120));
        modules.Write("art/assets.json", """
            [
              { "type": "asset", "id": "scorch", "media": "image", "file": "scorch.png" },
              { "type": "asset", "id": "sigil", "media": "image", "file": "sigil.png" }
            ]
            """);
        string taleDir = modules.Module("tale", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        modules.Write("tale/campaign.json", """
            [
              { "type": "campaign", "id": "tale", "name": "Decal Tale", "start": { "area": "yard", "entry": "in" }, "party": { "min": 1, "max": 1 } },
              { "type": "area", "id": "yard", "name": "Yard", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } },
              { "type": "fx", "id": "scorch", "name": "Scorch", "decals": [{ "asset": "art:scorch" }] },
              { "type": "fx", "id": "sigil", "name": "Sigil", "decals": [{ "asset": "art:sigil" }] }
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
            Run(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = Assert.Single(session.Campaigns).Bundle, seed = "1" }));
            Run(session, engine, """{ "action": "roll", "name": "Ada" }""");
            Run(session, engine, """{ "action": "begin" }""");
            Core.Campaigns.CampaignRunner runner = session.Runner!;
            Core.Definitions.Definition area = runner.State.Area;

            SceneIds ids = new();
            SceneArt art = new(engine, library);
            using EnvironmentalFx fx = new(engine, ids);
            void Show() => fx.Show(
                session.Rules!, session.Set!, runner, area, area.QualifiedId, art.TextureFor, false,
                runner.Lighting.EvaluateLighting(area), []);

            // Two stamps on different images, as a save made before set_decal refused the second holds.
            Dictionary<string, Core.Domains.ScriptDecal> stamps = runner.State.Features.ScriptDecals;
            stamps[$"{area.QualifiedId}@burn"] = new Core.Domains.ScriptDecal("tale:scorch", 0, 0, 0);
            stamps[$"{area.QualifiedId}@mark"] = new Core.Domains.ScriptDecal("tale:sigil", 1, 0, 0);
            Show();
            Assert.Equal("art:scorch", fx.Decals.Image);
            Assert.Equal(["art:sigil"], fx.Decals.NotDrawn);
            string warning = Assert.Single(fx.Decals.TakeWarnings());
            Assert.Equal("A decal on art:sigil isn't drawn: this view shows art:scorch, and the Engine draws one decal image per view (rusty-engine #11971).", warning);
            Assert.Equal(1, fx.Decals.Readout()["placed"]!.GetValue<int>());

            // Showing the area again reports nothing new.
            Show();
            Assert.Empty(fx.Decals.TakeWarnings());

            // Once the scorch is gone, the sigil takes the view.
            stamps.Remove($"{area.QualifiedId}@burn");
            Show();
            Assert.Equal("art:sigil", fx.Decals.Image);
            Assert.Empty(fx.Decals.NotDrawn);
            Assert.Empty(fx.Decals.TakeWarnings());

            stamps.Clear();
            Show();
            Assert.Null(fx.Decals.Image);

            // Review round 2: a fight's impact decal still holds the sigil when the area shows again. The scorch
            // waits, and is placed on the first tick after the impact goes.
            stamps[$"{area.QualifiedId}@burn"] = new Core.Domains.ScriptDecal("tale:scorch", 0, 0, 0);
            Core.Definitions.Definition sigil = session.Rules!.Find(Core.Definitions.DefinitionTypes.Asset, "art:sigil", out _)!;
            Assert.True(fx.Decals.Place(ulong.MaxValue, art.TextureFor(session.Set!, sigil)!, "art:sigil"));
            Show();
            Assert.Equal("art:sigil", fx.Decals.Image);
            Assert.Single(fx.Decals.TakeWarnings());
            fx.Decals.Removed(ulong.MaxValue);
            Assert.Null(fx.Decals.Image);
            fx.Tick(new PlaybackFrames(engine.Graphics), 0.016);
            Assert.Equal("art:scorch", fx.Decals.Image);
            Assert.Equal(1, fx.Decals.Readout()["placed"]!.GetValue<int>());
        });
    }

    [Fact]
    public void TheFxPreviewShowsItsDecalOnTheFirstPublishOverAnAreaDecalOnAnotherImage()
    {
        // rusty-goldbox #11938 review round 3: a preview decal on another image than a visible area stamp
        // was refused before the area let go of the view's decal image.
        using TempModules modules = new();
        string rulesDir = modules.Module("rules", "ruleset");
        modules.Write("rules/attr.json", """{ "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20 }""");
        modules.Write("rules/hp.json", """{ "type": "track", "id": "hp", "name": "HP", "max": "10" }""");
        modules.Write("rules/creation.json", """{ "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "array", "array": [12], "default": true }""");
        string artDir = modules.Module("art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "scorch.png"), RuntimeTileMutationTests.SolidPng(16, 16, 40, 30, 20));
        File.WriteAllBytes(Path.Combine(artDir, "sigil.png"), RuntimeTileMutationTests.SolidPng(16, 16, 240, 220, 120));
        modules.Write("art/assets.json", """
            [
              { "type": "asset", "id": "scorch", "media": "image", "file": "scorch.png" },
              { "type": "asset", "id": "sigil", "media": "image", "file": "sigil.png" }
            ]
            """);
        string taleDir = modules.Module("tale", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        modules.Write("tale/campaign.json", """
            [
              { "type": "campaign", "id": "tale", "name": "Decal Tale", "start": { "area": "yard", "entry": "in" }, "party": { "min": 1, "max": 1 } },
              { "type": "area", "id": "yard", "name": "Yard", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } },
              { "type": "fx", "id": "scorch", "name": "Scorch", "decals": [{ "asset": "art:scorch" }] }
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
            Run(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = Assert.Single(session.Campaigns).Bundle, seed = "1" }));
            Run(session, engine, """{ "action": "roll", "name": "Ada" }""");
            Run(session, engine, """{ "action": "begin" }""");
            Core.Definitions.Definition area = session.Runner!.State.Area;
            session.Runner.State.Features.ScriptDecals[$"{area.QualifiedId}@burn"] = new Core.Domains.ScriptDecal("tale:scorch", 0, 0, 0);

            using SceneView view = new(engine, library);
            TalesDebugModule debug = new(session, engine, () => view.Show(session), view);
            view.Show(session);
            Assert.Equal("art:scorch", view.Decals.Image);

            string sigil = """{ "id": "sigil", "decals": [{ "asset": "art:sigil" }] }""";
            DebugCommandResult preview = debug.FxPreview("b64:" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(sigil)), null, null, null);
            Assert.True(preview.Succeeded, preview.Message);
            Assert.Equal("art:sigil", view.Decals.Image);
            Assert.Equal(1, view.Decals.Readout()["placed"]!.GetValue<int>());
            Assert.Empty(view.Decals.TakeWarnings());

            // Leaving the preview gives the view back to the area's scorch.
            Assert.True(debug.FxClear().Succeeded);
            Assert.Equal("art:scorch", view.Decals.Image);
            Assert.Empty(view.Decals.TakeWarnings());
        });
    }

    [Fact]
    public void ATimedFogAndBloomCueEasesInAndOutOfAClearArea()
    {
        // rusty-goldbox #11938 review: in an area with no atmosphere of its own, a set_atmosphere with a
        // transition used to send its fog and bloom at once, and clearing it again snapped back.
        using TempModules modules = new();
        string rulesDir = modules.Module("rules", "ruleset");
        modules.Write("rules/attr.json", """{ "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20 }""");
        modules.Write("rules/hp.json", """{ "type": "track", "id": "hp", "name": "HP", "max": "10" }""");
        modules.Write("rules/creation.json", """{ "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "array", "array": [12], "default": true }""");
        string artDir = modules.Module("art", "assets");
        string taleDir = modules.Module("tale", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        modules.Write("tale/campaign.json", """
            [
              { "type": "campaign", "id": "tale", "name": "Clear Tale", "start": { "area": "yard", "entry": "in" }, "party": { "min": 1, "max": 1 } },
              { "type": "area", "id": "yard", "name": "Yard", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } },
              { "type": "area", "id": "court", "name": "Court", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } }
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
            Run(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = Assert.Single(session.Campaigns).Bundle, seed = "1" }));
            Run(session, engine, """{ "action": "roll", "name": "Ada" }""");
            Run(session, engine, """{ "action": "begin" }""");
            Core.Campaigns.CampaignRunner runner = session.Runner!;
            Core.Definitions.Definition area = runner.State.Area;

            SceneIds ids = new();
            SceneArt art = new(engine, library);
            PlaybackFrames frames = new(engine.Graphics);
            using EnvironmentalFx fx = new(engine, ids);
            void Show(double transition) => fx.Show(
                session.Rules!, session.Set!, runner, area, area.QualifiedId, art.TextureFor, false,
                runner.Lighting.EvaluateLighting(area), [], transition: transition);

            Show(0);
            Assert.Null(fx.Shown.Fog);

            using JsonDocument fog = JsonDocument.Parse("""{ "mode": "exponential", "color": "#3a2a40", "density": 0.3 }""");
            using JsonDocument bloom = JsonDocument.Parse("""{ "threshold": 0.9, "intensity": 0.6 }""");
            runner.State.Features.AtmosphereOverrides[area.QualifiedId] = new Core.Domains.AtmosphereOverride
            {
                Fog = fog.RootElement.Clone(),
                Bloom = bloom.RootElement.Clone(),
                Transition = 4,
            };
            Show(4);
            fx.Tick(frames, 1);
            Assert.InRange(fx.Shown.Fog!.Value.Density, 0.01f, 0.29f);
            Assert.InRange(fx.Shown.Bloom!.Value.Intensity, 0.01f, 0.59f);
            fx.Tick(frames, 3);
            Assert.Equal(0.3f, fx.Shown.Fog!.Value.Density, 3);
            Assert.Equal(0.6f, fx.Shown.Bloom!.Value.Intensity, 3);

            // Clearing the blocks with a transition eases back out to clear air.
            runner.State.Features.AtmosphereOverrides[area.QualifiedId] = new Core.Domains.AtmosphereOverride { Transition = 4 };
            Show(4);
            fx.Tick(frames, 1);
            Assert.InRange(fx.Shown.Fog!.Value.Density, 0.01f, 0.29f);
            Assert.InRange(fx.Shown.Bloom!.Value.Intensity, 0.01f, 0.59f);
            fx.Tick(frames, 3);
            Assert.Equal(0f, fx.Shown.Fog!.Value.Density, 3);
            Assert.Equal(0f, fx.Shown.Bloom!.Value.Intensity, 3);

            // Review round 2: leaving the scene part way through a fade out (into a fight) ends it in clear air.
            void FogIn()
            {
                runner.State.Features.AtmosphereOverrides[area.QualifiedId] = new Core.Domains.AtmosphereOverride
                {
                    Fog = fog.RootElement.Clone(),
                    Bloom = bloom.RootElement.Clone(),
                    Transition = 4,
                };
                Show(4);
                fx.Tick(frames, 4);
                Assert.Equal(0.3f, fx.Shown.Fog!.Value.Density, 3);
            }

            void AssertClear()
            {
                Assert.Equal(FogMode.Off, fx.Shown.Fog!.Value.Mode);
                Assert.Equal(0f, fx.Shown.Fog!.Value.Density, 3);
                Assert.Equal(0f, fx.Shown.Bloom!.Value.Intensity, 3);
            }

            FogIn();
            runner.State.Features.AtmosphereOverrides[area.QualifiedId] = new Core.Domains.AtmosphereOverride { Transition = 4 };
            Show(4);
            fx.Tick(frames, 1);
            Assert.InRange(fx.Shown.Fog!.Value.Density, 0.01f, 0.29f);
            fx.Clear();
            AssertClear();
            fx.Tick(frames, 1);
            AssertClear();

            // Walking into another clear area part way through a fade out shows it clear at once.
            FogIn();
            runner.State.Features.AtmosphereOverrides[area.QualifiedId] = new Core.Domains.AtmosphereOverride { Transition = 4 };
            Show(4);
            fx.Tick(frames, 1);
            Assert.InRange(fx.Shown.Fog!.Value.Density, 0.01f, 0.29f);
            Core.Definitions.Definition court = session.Rules!.Find(Core.Definitions.DefinitionTypes.Area, "tale:court", out _)!;
            fx.Show(session.Rules!, session.Set!, runner, court, court.QualifiedId, art.TextureFor, false, runner.Lighting.EvaluateLighting(court), [], transition: 4);
            AssertClear();
            fx.Tick(frames, 1);
            AssertClear();
        });
    }

    [Fact]
    public void SchemaDocumentsFxAndShowcaseModulesValidateCleanly()
    {
        StringWriter text = new();
        Assert.Equal(0, TalesCli.Run(["schema", "fx"], text, Rules.RepositoryRoot));
        Assert.Contains("particles", text.ToString(), StringComparison.Ordinal);
        Assert.Contains("lights", text.ToString(), StringComparison.Ordinal);
        Assert.Contains("decals", text.ToString(), StringComparison.Ordinal);

        string modulesRoot = Path.Combine(Rules.RepositoryRoot, "modules");
        Assert.Empty(ModuleLoader.Load(Path.Combine(modulesRoot, "wizardry-delve"), [modulesRoot]).Diagnostics);
        Assert.Empty(ModuleLoader.Load(Path.Combine(modulesRoot, "ultima-vale"), [modulesRoot]).Diagnostics);
    }

    private static void Run(GameSession session, IEngineContext engine, string payload)
    {
        using JsonDocument doc = JsonDocument.Parse(payload);
        GameCommands.Run(session, engine, doc.RootElement);
    }
}
