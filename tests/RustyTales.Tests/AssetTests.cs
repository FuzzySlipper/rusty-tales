using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;

namespace RustyTales.Tests;

/// <summary>Presentation assets: RGBA PNG images, wall-set frames and kind-checked references.</summary>
public sealed class AssetTests
{
    internal static string Image(string name) => Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "images", name);

    [Fact]
    public void TheImageCheckAdmitsOnlyEightBitRgbaPngs()
    {
        // The Engine takes a product's images as trusted content and no longer
        // refuses one when the Game opens it, so module validation is the one
        // place a wrong image is caught.
        Assert.Null(PngImage.Read(File.ReadAllBytes(Image("rgba-32x96.png")), out int width, out int height));
        Assert.Equal((32, 96), (width, height));
        foreach (string refused in new[] { "rgb.png", "grey.png", "grey-alpha.png", "palette.png" })
        {
            Assert.NotNull(PngImage.Read(File.ReadAllBytes(Image(refused)), out _, out _));
        }
    }

    [Fact]
    public void AnImagesRegionsLieInsideIt()
    {
        using TempModules modules = new();
        string art = modules.Module("art", "assets");
        File.Copy(Image("rgba-32x96.png"), Path.Combine(art, "strip.png"));

        // A vertical strip of non-square regions: the format fixes no layout or size.
        modules.Write("art/strip.json", """{ "type": "asset", "id": "strip", "media": "image", "file": "strip.png", "regions": { "wall": [0, 0, 32, 48], "door": [0, 48, 32, 48] } }""");
        ModuleSet set = ModuleLoader.Load(art, []);
        Assert.Empty(set.Diagnostics);
        Assert.Equal((32, 96), set.Rules!.ImageSizes.Single().Value);

        // Any names: what a use needs is the slot's business.
        modules.Write("art/strip.json", """{ "type": "asset", "id": "strip", "media": "image", "file": "strip.png", "regions": { "wall": [0, 60, 32, 48], "window": [0, 0, 1, 1] } }""");
        modules.Write("art/frames.json", """{ "type": "asset", "id": "frames", "media": "sheet", "file": "strip.png", "frame_size": [32, 48], "regions": { "wall": [0, 0, 1, 1] } }""");
        Assert.Equal(
            [("asset.regions", "$.regions"), ("asset.regions", "$.regions.wall")],
            ModuleLoader.Load(art, []).Diagnostics.Select(diagnostic => (diagnostic.Rule, diagnostic.JsonPath!)).Order());
    }

    [Fact]
    public void AFigureSheetsPuppetIsACatchlightModelInItsModule()
    {
        using TempModules modules = new();
        string art = modules.Module("art", "assets");
        File.Copy(Image("rgba-32x96.png"), Path.Combine(art, "a.png"));
        Directory.CreateDirectory(Path.Combine(art, "puppets"));
        File.WriteAllBytes(Path.Combine(art, "puppets", "guard.clm"), [.. "NYANPASU"u8, 5, 0, 3, 0]);
        File.WriteAllText(Path.Combine(art, "puppets", "fake.clm"), "not a model");
        modules.Write("art/guard.json", """
            { "type": "asset", "id": "guard", "media": "sheet", "file": "a.png", "puppet": "puppets/guard.clm", "frame_size": [32, 48], "faces": "right", "height": 1,
              "animations": { "idle": { "frames": [0], "fps": 2 }, "hit": { "frames": [1], "fps": 2, "loop": false, "clip": "recoil" } } }
            """);
        Assert.Empty(ModuleLoader.Load(art, []).Diagnostics);

        // Each problem names the field to fix: a missing file, a file that isn't a model,
        // a puppet that can't stand (no faces or height), a puppet on an image, a clip without a puppet.
        modules.Write("art/gone.json", """{ "type": "asset", "id": "gone", "media": "sheet", "file": "a.png", "puppet": "puppets/gone.clm", "frame_size": [32, 48], "faces": "right", "height": 1 }""");
        modules.Write("art/fake.json", """{ "type": "asset", "id": "fake", "media": "sheet", "file": "a.png", "puppet": "puppets/fake.clm", "frame_size": [32, 48], "faces": "right", "height": 1 }""");
        modules.Write("art/flat.json", """{ "type": "asset", "id": "flat", "media": "sheet", "file": "a.png", "puppet": "puppets/guard.clm", "frame_size": [32, 48] }""");
        modules.Write("art/still.json", """{ "type": "asset", "id": "still", "media": "image", "file": "a.png", "puppet": "puppets/guard.clm" }""");
        modules.Write("art/loose.json", """{ "type": "asset", "id": "loose", "media": "sheet", "file": "a.png", "frame_size": [32, 48], "animations": { "hit": { "frames": [1], "fps": 2, "clip": "recoil" } } }""");
        Assert.Equal(
            [
                ("asset.puppet", "fake.json", "$.puppet"),
                ("asset.puppet", "flat.json", "$.puppet"),
                ("asset.puppet", "gone.json", "$.puppet"),
                ("asset.puppet", "loose.json", "$.animations.hit.clip"),
                ("asset.sheet", "still.json", "$.puppet"),
            ],
            ModuleLoader.Load(art, []).Diagnostics.Select(diagnostic => (diagnostic.Rule, Path.GetFileName(diagnostic.File!), diagnostic.JsonPath!)).Order());
    }

    [Fact]
    public void AFigureSheetsVdtmDescriptorAndFilesAreChecked()
    {
        using TempModules modules = new();
        string art = modules.Module("art", "assets");
        File.Copy(Image("rgba-32x96.png"), Path.Combine(art, "a.png"));
        Directory.CreateDirectory(Path.Combine(art, "puppets"));
        File.WriteAllBytes(Path.Combine(art, "puppets", "guard.vdtm.glb"), [.. "glTF"u8, 2, 0, 0, 0]);
        File.Copy(Image("rgba-32x96.png"), Path.Combine(art, "puppets", "guard.vdtm_color.png"));
        File.Copy(Image("rgba-32x96.png"), Path.Combine(art, "puppets", "guard.vdtm_depth.png"));
        File.WriteAllText(Path.Combine(art, "puppets", "guard.vdtm"), """
            {
              "format": "rvdtm-engine-v1",
              "mesh": "guard.vdtm.glb",
              "color": "guard.vdtm_color.png",
              "depth": "guard.vdtm_depth.png"
            }
            """);
        File.WriteAllText(Path.Combine(art, "puppets", "badfmt.vdtm"), """{ "format": "wrong" }""");
        File.WriteAllText(Path.Combine(art, "puppets", "badmesh.vdtm"), """
            { "format": "rvdtm-engine-v1", "mesh": "missing.glb", "color": "guard.vdtm_color.png", "depth": "guard.vdtm_depth.png" }
            """);

        modules.Write("art/guard.json", """
            { "type": "asset", "id": "guard", "media": "sheet", "file": "a.png", "vdtm": "puppets/guard.vdtm", "frame_size": [32, 48], "faces": "right", "height": 1,
              "wardrobe": { "outfit": ["plate"] },
              "animations": { "idle": { "frames": [0], "fps": 2 }, "hit": { "frames": [1], "fps": 2, "loop": false, "clip": "recoil" } } }
            """);
        Assert.Empty(ModuleLoader.Load(art, []).Diagnostics);

        modules.Write("art/badfmt.json", """{ "type": "asset", "id": "badfmt", "media": "sheet", "file": "a.png", "vdtm": "puppets/badfmt.vdtm", "frame_size": [32, 48], "faces": "right", "height": 1 }""");
        modules.Write("art/badmesh.json", """{ "type": "asset", "id": "badmesh", "media": "sheet", "file": "a.png", "vdtm": "puppets/badmesh.vdtm", "frame_size": [32, 48], "faces": "right", "height": 1 }""");
        modules.Write("art/flat.json", """{ "type": "asset", "id": "flat", "media": "sheet", "file": "a.png", "vdtm": "puppets/guard.vdtm", "frame_size": [32, 48] }""");
        Assert.Equal(
            [
                ("asset.vdtm", "badfmt.json", "$.vdtm"),
                ("asset.vdtm", "badmesh.json", "$.vdtm.mesh"),
                ("asset.vdtm", "flat.json", "$.vdtm"),
            ],
            ModuleLoader.Load(art, []).Diagnostics.Select(diagnostic => (diagnostic.Rule, Path.GetFileName(diagnostic.File!), diagnostic.JsonPath!)).Order());
    }

    [Fact]
    public void AModulesSourceFolderIsNeverLoadedOrReferenced()
    {
        using TempModules modules = new();
        string art = modules.Module("art", "assets");
        File.Copy(Image("rgba-32x96.png"), Path.Combine(art, "a.png"));
        Directory.CreateDirectory(Path.Combine(art, "source", "rig"));
        File.Copy(Image("rgba-32x96.png"), Path.Combine(art, "source", "rig", "painting.png"));

        // Tool files that look like JSON definitions (a rig's character.json) are not read.
        File.WriteAllText(Path.Combine(art, "source", "rig", "character.json"), """{ "spec": "puppet-character/1", "name": "Guard" }""");
        modules.Write("art/a.json", """{ "type": "asset", "id": "a", "media": "image", "file": "a.png" }""");
        ModuleSet set = ModuleLoader.Load(art, []);
        Assert.Empty(set.Diagnostics);
        Assert.Single(set.Rules!.OfType(DefinitionTypes.Asset));

        // Runtime files live outside it.
        modules.Write("art/raw.json", """{ "type": "asset", "id": "raw", "media": "image", "file": "source/rig/painting.png" }""");
        ModuleDiagnostic diagnostic = Assert.Single(ModuleLoader.Load(art, []).Diagnostics);
        Assert.Equal(("asset.file", "$.file"), (diagnostic.Rule, diagnostic.JsonPath));
        Assert.Contains("source/", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void VisualAssetsDeclareSamplingAndDefaultToNearest()
    {
        using TempModules modules = new();
        string art = modules.Module("art", "assets");
        File.Copy(Image("rgba-32x96.png"), Path.Combine(art, "a.png"));
        modules.Write("art/pixel.json", """{ "type": "asset", "id": "pixel", "media": "image", "file": "a.png" }""");
        modules.Write("art/illustrated.json", """{ "type": "asset", "id": "illustrated", "media": "image", "file": "a.png", "sampling": "linear" }""");

        ModuleSet set = ModuleLoader.Load(art, []);
        Assert.Empty(set.Diagnostics);
        Assert.Equal("nearest", Media.SamplingOf(set.Rules!.Find(DefinitionTypes.Asset, "pixel", out _)!));
        Assert.Equal("linear", Media.SamplingOf(set.Rules.Find(DefinitionTypes.Asset, "illustrated", out _)!));

        modules.Write("art/bad.json", """{ "type": "asset", "id": "bad", "media": "image", "file": "a.png", "sampling": "cubic" }""");
        ModuleDiagnostic diagnostic = Assert.Single(ModuleLoader.Load(art, []).Diagnostics);
        Assert.Equal("definition.field-value", diagnostic.Rule);
        Assert.Equal("$.sampling", diagnostic.JsonPath);
        Assert.Contains("nearest", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("linear", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LinearCroppedFramesInsetTheirAtlasUvWithoutChangingNearestFrames()
    {
        using TempModules modules = new();
        string art = modules.Module("art", "assets");
        File.Copy(Image("rgba-32x96.png"), Path.Combine(art, "a.png"));
        modules.Write("art/pixel.json", """{ "type": "asset", "id": "pixel", "media": "sheet", "file": "a.png", "frame_size": [32, 48] }""");
        modules.Write("art/smooth.json", """{ "type": "asset", "id": "smooth", "media": "sheet", "file": "a.png", "sampling": "linear", "frame_size": [32, 48] }""");
        ModuleSet set = ModuleLoader.Load(art, []);
        Assert.Empty(set.Diagnostics);
        Definition pixel = set.Rules!.Find(DefinitionTypes.Asset, "pixel", out _)!;
        Definition smooth = set.Rules.Find(DefinitionTypes.Asset, "smooth", out _)!;
        Assert.Equal(TextureFilter.Nearest, RustyTales.Presentation.TextureSampling.Filter(pixel));
        Assert.Equal(TextureFilter.Linear, RustyTales.Presentation.TextureSampling.Filter(smooth));

        Rusty.Engine.SpriteAtlasFrame nearest = RustyTales.Presentation.TextureSampling.Frame(
            pixel, 1, 0, 48, 32, 48, (32, 96), new System.Numerics.Vector2(32, 48));
        Rusty.Engine.SpriteAtlasFrame linear = RustyTales.Presentation.TextureSampling.Frame(
            smooth, 1, 0, 48, 32, 48, (32, 96), new System.Numerics.Vector2(32, 48));

        Assert.Equal(new System.Numerics.Vector2(0, 0.5f), nearest.UvMin);
        Assert.Equal(new System.Numerics.Vector2(1, 1), nearest.UvMax);
        Assert.Equal(new System.Numerics.Vector2(0, 48.5f / 96), linear.UvMin);
        Assert.Equal(new System.Numerics.Vector2(1, 95.5f / 96), linear.UvMax);
    }

    [Fact]
    public void LinearOnePixelCropsGiveAnActionableSamplingDiagnostic()
    {
        using TempModules modules = new();
        string art = modules.Module("art", "assets");
        File.Copy(Image("rgba-32x96.png"), Path.Combine(art, "a.png"));
        modules.Write("art/smooth.json", """{ "type": "asset", "id": "smooth", "media": "sheet", "file": "a.png", "sampling": "linear", "frame_size": [1, 96] }""");

        ModuleDiagnostic diagnostic = Assert.Single(ModuleLoader.Load(art, []).Diagnostics);
        Assert.Equal(("asset.sampling", "$.frame_size"), (diagnostic.Rule, diagnostic.JsonPath));
        Assert.Contains("degenerate UV rectangle", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("CSHARP_SPRITE_ATLAS_FRAME warning", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("nearest", diagnostic.Message, StringComparison.Ordinal);

        // The restriction belongs to the linear crop; existing nearest pixel art keeps working.
        modules.Write("art/smooth.json", """{ "type": "asset", "id": "smooth", "media": "sheet", "file": "a.png", "frame_size": [1, 96] }""");
        Assert.Empty(ModuleLoader.Load(art, []).Diagnostics);

        modules.Write("art/region.json", """{ "type": "asset", "id": "region", "media": "image", "file": "a.png", "sampling": "linear", "regions": { "pixel": [0, 0, 1, 96] } }""");
        diagnostic = Assert.Single(ModuleLoader.Load(art, []).Diagnostics);
        Assert.Equal(("asset.sampling", "$.regions.pixel"), (diagnostic.Rule, diagnostic.JsonPath));
        Assert.Contains("width", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AudioFitsSoundAndMusicSlotsOnly()
    {
        using TempModules modules = new();
        modules.Module("rules", "ruleset");
        string art = modules.Module("art", "assets");
        File.Copy(Image("rgba-32x96.png"), Path.Combine(art, "a.png"));
        File.Copy(Path.Combine(Rules.RepositoryRoot, "modules", "placeholder-art", "sounds", "bones.wav"), Path.Combine(art, "crack.wav"));
        modules.Write("art/picture.json", """{ "type": "asset", "id": "picture", "media": "image", "file": "a.png" }""");
        modules.Write("art/crack.json", """{ "type": "asset", "id": "crack", "media": "audio", "file": "crack.wav" }""");
        Assert.Empty(ModuleLoader.Load(art, []).Diagnostics);

        // A PNG isn't audio, and audio has no picture fields.
        modules.Write("art/fake.json", """{ "type": "asset", "id": "fake", "media": "audio", "file": "a.png", "frame_size": [1, 1] }""");
        Assert.Equal([("asset.audio", "$.file"), ("asset.audio", "$.frame_size")],
            ModuleLoader.Load(art, []).Diagnostics.Select(diagnostic => (diagnostic.Rule, diagnostic.JsonPath!)).Order());
        File.Delete(Path.Combine(art, "fake.json"));

        string tale = modules.Module("tale", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 1 } }""");
        modules.Write("tale/hall.json", """{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "in": { "at": [0, 0], "facing": "north" } } }""");
        modules.Write("tale/swapped.json", """{ "type": "event", "id": "swapped", "kind": "text", "text": "!", "picture": "art:crack", "sound": "art:picture", "music": "art:crack" }""");

        Assert.Equal(
            [("$.picture", "art:crack is audio, but a picture is something seen."), ("$.sound", "art:picture is a picture (image), but a sound is audio.")],
            ModuleLoader.Load(tale, []).Diagnostics.Select(diagnostic => (diagnostic.JsonPath!, diagnostic.Message)).Order());
    }

    [Fact]
    public void ASkinIsArtWithThemeColoursAndNineSliceBorders()
    {
        using TempModules modules = new();
        string art = modules.Module("art", "assets");
        File.Copy(Image("rgba-32x96.png"), Path.Combine(art, "a.png"));
        modules.Write("art/edge.json", """{ "type": "asset", "id": "edge", "media": "image", "file": "a.png" }""");
        modules.Write("art/strip.json", """{ "type": "asset", "id": "strip", "media": "sheet", "file": "a.png", "frame_size": [32, 48] }""");
        modules.Write("art/good.json", """{ "type": "skin", "id": "good", "name": "Good", "colors": { "text": "#fff", "background": "#10101880" }, "panel": "strip", "frame": { "picture": "edge", "slice": 15 } }""");
        Assert.Empty(ModuleLoader.Load(art, []).Diagnostics);

        // Colours must be named theme colours in hex; a slice must leave a middle; a border is an image.
        modules.Write("art/bad.json", """{ "type": "skin", "id": "bad", "name": "Bad", "colors": { "text": "white", "glow": "#fff" }, "frame": { "picture": "edge", "slice": 16 }, "button": { "picture": "strip", "slice": 2 } }""");
        Assert.Equal(
            [("reference.media", "$.button.picture"), ("skin.color", "$.colors.glow"), ("skin.color", "$.colors.text"), ("skin.slice", "$.frame.slice")],
            ModuleLoader.Load(art, []).Diagnostics.Select(diagnostic => (diagnostic.Rule, diagnostic.JsonPath!)).Order());

        // A layout sets known proportions within their ranges, and the arrangements mustn't overlap.
        File.Delete(Path.Combine(art, "bad.json"));
        modules.Write("art/roomy.json", """{ "type": "skin", "id": "roomy", "name": "Roomy", "colors": { "page": "#f0e8d0" }, "layout": { "log_share": 0.5, "text_scale": 1.2 } }""");
        Assert.Empty(ModuleLoader.Load(art, []).Diagnostics);
        modules.Write("art/cramped.json", """{ "type": "skin", "id": "cramped", "name": "Cramped", "layout": { "log_share": 0.9, "tall_below": 2.5 } }""");
        List<ModuleDiagnostic> layout = [.. ModuleLoader.Load(art, []).Diagnostics];
        Assert.Equal([("skin.layout", "$.layout.log_share"), ("skin.layout", "$.layout.tall_below"), ("skin.layout", "$.layout.tall_below")],
            layout.Select(diagnostic => (diagnostic.Rule, diagnostic.JsonPath!)).Order());
        Assert.Contains(layout, diagnostic => diagnostic.Message == "log_share is 0.9; it must be from 0.15 to 0.7.");
        Assert.Contains(layout, diagnostic => diagnostic.Message.StartsWith("tall_below (2.5) must be under ultrawide_from (2.1)", StringComparison.Ordinal));

        // Rulesets carry no art.
        File.Delete(Path.Combine(art, "cramped.json"));
        string rules = modules.Module("rules", "ruleset", requires: TempModules.Require("art", "*"));
        modules.Write("rules/look.json", """{ "type": "skin", "id": "look", "name": "Look" }""");
        Assert.Equal("skin.module", Assert.Single(ModuleLoader.Load(rules, []).Diagnostics).Rule);
    }

    [Fact]
    public void ImagesMustBeRgbaPngs()
    {
        using TempModules modules = new();
        string art = modules.Module("art", "assets");
        File.Copy(Image("rgb.png"), Path.Combine(art, "rgb.png"));
        modules.Write("art/notes.bmp", "not-a-png");
        modules.Write("art/notes.svg", "<svg/>");
        modules.Write("art/rgb.json", """{ "type": "asset", "id": "rgb", "media": "image", "file": "rgb.png" }""");
        modules.Write("art/bmp.json", """{ "type": "asset", "id": "bmp", "media": "image", "file": "notes.bmp" }""");
        modules.Write("art/svg.json", """{ "type": "asset", "id": "svg", "media": "image", "file": "notes.svg" }""");

        List<ModuleDiagnostic> diagnostics = ModuleLoader.Load(art, []).Diagnostics.OrderBy(diagnostic => diagnostic.File, StringComparer.Ordinal).ToList();

        Assert.Equal(["asset.image", "asset.image", "asset.image"], diagnostics.Select(diagnostic => diagnostic.Rule));
        Assert.Contains("is not a PNG file", diagnostics[0].Message, StringComparison.Ordinal);
        Assert.Contains("8-bit RGB PNG", diagnostics[1].Message, StringComparison.Ordinal);
        Assert.Contains("must declare positive dimensions", diagnostics[2].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SlotsDecideWhichMediaFit()
    {
        using TempModules modules = new();
        modules.Module("rules", "ruleset");
        string art = modules.Module("art", "assets");
        File.Copy(Image("rgba-32x96.png"), Path.Combine(art, "a.png"));
        modules.Write("art/picture.json", """{ "type": "asset", "id": "picture", "media": "image", "file": "a.png" }""");
        modules.Write("art/flicker.json", """{ "type": "asset", "id": "flicker", "media": "sheet", "file": "a.png", "frame_size": [32, 48], "animations": { "flicker": { "frames": [0, 1], "fps": 4 } } }""");
        string tale = modules.Module("tale", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 1 } }""");
        void Hall(string wallSet) => modules.Write("tale/hall.json", $$"""{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+", "|     |", "+--+--+"], "wall_set": "{{wallSet}}", "cells": [ { "at": [0, 0], "backdrop": "art:picture" }, { "at": [1, 0], "backdrop": "art:flicker" } ], "entries": { "in": { "at": [0, 0], "facing": "north" } } }""");

        // A picture slot takes an image or a sheet; a wall set needs an image with wall and door regions.
        Hall("art:picture");
        ModuleDiagnostic regions = Assert.Single(ModuleLoader.Load(tale, []).Diagnostics);
        Hall("art:flicker");
        ModuleDiagnostic sheet = Assert.Single(ModuleLoader.Load(tale, []).Diagnostics);

        Assert.Equal(("reference.media", "$.wall_set"), (regions.Rule, regions.JsonPath));
        Assert.Equal("art:picture is used as a wall set, so it needs \"wall\" and \"door\" in its \"regions\" (pixel rectangles in the image).", regions.Message);
        Assert.Equal("art:flicker is a sheet, but a wall set is an image with wall and door regions.", sheet.Message);
    }

    [Fact]
    public void ASheetIsAWholeGridOfFramesWithAnimationsThatPlayFramesItHas()
    {
        using TempModules modules = new();
        string art = modules.Module("art", "assets");
        File.Copy(Image("rgba-32x96.png"), Path.Combine(art, "sheet.png"));

        // Two 32 x 48 frames down a strip, any size: the format fixes no layout.
        modules.Write("art/walker.json", """{ "type": "asset", "id": "walker", "media": "sheet", "file": "sheet.png", "frame_size": [32, 48], "faces": "left", "height": 1.5, "anchor": [16, 47], "animations": { "walk": { "frames": [0, 1], "fps": 6 } } }""");
        Assert.Empty(ModuleLoader.Load(art, []).Diagnostics);

        modules.Write("art/walker.json", """{ "type": "asset", "id": "walker", "media": "sheet", "file": "sheet.png", "frame_size": [32, 40], "faces": "left", "height": 1 }""");
        modules.Write("art/runner.json", """{ "type": "asset", "id": "runner", "media": "sheet", "file": "sheet.png", "frame_size": [16, 48], "frame_count": 5, "height": 0 }""");
        modules.Write("art/jumper.json", """{ "type": "asset", "id": "jumper", "media": "sheet", "file": "sheet.png", "frame_size": [32, 48], "frame_count": 2, "faces": "right", "height": 1, "anchor": [32, 0], "animations": { "jump": { "frames": [0, 2], "fps": 0 } } }""");
        modules.Write("art/still.json", """{ "type": "asset", "id": "still", "media": "image", "file": "sheet.png", "faces": "left" }""");
        Assert.Equal(
            [
                ("jumper.json", "$.anchor"),
                ("jumper.json", "$.animations.jump.fps"),
                ("jumper.json", "$.animations.jump.frames[1]"),
                ("runner.json", "$.frame_count"),
                ("runner.json", "$.height"),
                ("still.json", "$.faces"),
                ("walker.json", "$.frame_size"),
            ],
            ModuleLoader.Load(art, []).Diagnostics.Select(diagnostic => (Path.GetFileName(diagnostic.File!), diagnostic.JsonPath!)).Order());
    }

    [Fact]
    public void TheSampleSpriteBecomesAnEngineAtlasWithAnimations()
    {
        ModuleSet set = ModuleLoader.Load(Path.Combine(Rules.RepositoryRoot, "modules", "placeholder-art"), []);
        Definition skeleton = set.Rules!.Find(Core.Definitions.DefinitionTypes.Asset, "skeleton", out _)!;
        byte[] png = File.ReadAllBytes(Path.Combine(Rules.RepositoryRoot, "modules", "placeholder-art", "sprites", "skeleton.png"));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            using ContentReference reference = engine.Content.AdmitReference(new ContentAdmissionRequest("skeleton.png", png, Array.Empty<ContentSourceFile>()));
            using RenderResource texture = engine.Graphics.OpenResourceFromContent(new RenderResourceContentRequest(reference, TextureFilter.Nearest, TextureWrap.Clamp)).Handle;
            using RustyTales.Presentation.SpriteArt art = RustyTales.Presentation.SpriteArt.Admit(engine.Graphics, texture, skeleton, set.Rules.ImageSizes[skeleton]);
            using Appearance figure = art.CreateFigure();

            Assert.Equal(["idle", "attack"], art.Animations);
            using SpritePlayback idle = art.Play(figure, "idle")!;
            Assert.Null(art.Play(figure, "dance"));
            Assert.Equal(new System.Numerics.Vector3(-1, 1, 1), art.Scale(faceRight: false));

            // A flipped figure publishes like any other.
            engine.Graphics.PublishSnapshot(new[]
            {
                new AppearanceFact(1, false, 0, new Transform(System.Numerics.Vector3.Zero, System.Numerics.Quaternion.Identity, art.Scale(faceRight: false)), figure, true, RenderLayer.Scene),
            });

            // Unpublish before the figure, atlas and texture are released.
            engine.Graphics.PublishSnapshot(Array.Empty<AppearanceFact>());
        });
    }

    [Fact]
    public void AnyPictureBecomesAViewWindowSpriteAndASheetPlaysItsFirstAnimation()
    {
        ModuleSet set = ModuleLoader.Load(Path.Combine(Rules.RepositoryRoot, "modules", "placeholder-art"), []);
        string root = Path.Combine(Rules.RepositoryRoot, "modules", "placeholder-art");

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            foreach ((string id, string file, bool animated) in new[] { ("altar", "pictures/altar.png", true), ("crypt", "backdrops/crypt.png", false) })
            {
                Definition asset = set.Rules!.Find(Core.Definitions.DefinitionTypes.Asset, id, out _)!;
                using ContentReference reference = engine.Content.AdmitReference(new ContentAdmissionRequest(file, File.ReadAllBytes(Path.Combine(root, file)), Array.Empty<ContentSourceFile>()));
                using RenderResource texture = engine.Graphics.OpenResourceFromContent(new RenderResourceContentRequest(reference, TextureFilter.Nearest, TextureWrap.Clamp)).Handle;
                using RustyTales.Presentation.PictureArt picture = RustyTales.Presentation.PictureArt.Admit(engine.Graphics, texture, asset, set.Rules.ImageSizes[asset]);
                using SpritePlayback? playback = picture.Play();

                Assert.Equal(animated, picture.Animated);
                Assert.Equal(animated, playback is not null);
                engine.Graphics.PublishSnapshot(new[] { new AppearanceFact(1, false, 0, new Transform(System.Numerics.Vector3.Zero, System.Numerics.Quaternion.Identity, System.Numerics.Vector3.One), picture.Sprite, true, RenderLayer.Ui) });
                engine.Graphics.PublishSnapshot(Array.Empty<AppearanceFact>());
            }
        });
    }

    [Fact]
    public void AFigureDrawsOneMonsterOrClassWithASheet()
    {
        using TempModules modules = new();
        string art = modules.Module("art", "assets");
        File.Copy(Image("rgba-32x96.png"), Path.Combine(art, "a.png"));
        modules.Write("art/rat.json", """{ "type": "asset", "id": "rat", "media": "sheet", "file": "a.png", "frame_size": [32, 48], "faces": "left", "height": 0.4 }""");
        modules.Write("art/picture.json", """{ "type": "asset", "id": "picture", "media": "image", "file": "a.png" }""");
        string house = modules.Module("house", "extension", requires: $"{TempModules.Require("classic", "*")}, {TempModules.Require("art", "*")}");
        modules.Write("house/rat.json", """{ "type": "figure", "id": "rat", "character": "classic:giant_rat", "sprite": "art:rat" }""");
        string[] search = [modules.Root, Path.Combine(Rules.RepositoryRoot, "modules")];

        ModuleSet set = ModuleLoader.Load(house, search);
        Assert.Empty(set.Diagnostics);
        Assert.Equal("art:rat", set.Rules!.Figures.Single().Value.QualifiedId);
        Assert.Empty(set.Rules.Icons);

        File.Copy(Image("rgba-32x96.png"), Path.Combine(art, "i.png"));
        modules.Write("art/badge.json", """{ "type": "asset", "id": "badge", "media": "image", "file": "i.png" }""");
        modules.Write("house/rat.json", """{ "type": "figure", "id": "rat", "character": "classic:giant_rat", "sprite": "art:rat", "icon": "art:badge" }""");
        Assert.Equal("art:badge", ModuleLoader.Load(house, search).Rules!.Icons.Single().Value.QualifiedId);

        modules.Write("house/again.json", """{ "type": "figure", "id": "again", "character": "classic:giant_rat", "sprite": "art:rat" }""");
        modules.Write("house/nothing.json", """{ "type": "figure", "id": "nothing", "sprite": "art:rat" }""");
        modules.Write("house/portrait.json", """{ "type": "figure", "id": "portrait", "class": "classic:thief", "sprite": "art:picture" }""");
        Assert.Equal(
            [("nothing.json", "figure.subject"), ("portrait.json", "reference.media"), ("rat.json", "figure.duplicate")],
            ModuleLoader.Load(house, search).Diagnostics.Select(diagnostic => (Path.GetFileName(diagnostic.File!), diagnostic.Rule)).Order());
    }

    [Fact]
    public void AFigureCanDrawACombatFieldsTerrain()
    {
        // The sample crypt draws classic's pillars with the placeholder pillar.
        ModuleSet crypt = ModuleLoader.Load(Path.Combine(Rules.RepositoryRoot, "modules", "sample-crypt"), []);
        Assert.Empty(crypt.Diagnostics);
        ((Definition combat, char key), Definition sprite) = crypt.Rules!.TerrainFigures.Single();
        Assert.Equal(("classic:standard", '#', "placeholder-art:pillar"), (combat.QualifiedId, key, sprite.QualifiedId));

        using TempModules modules = new();
        string house = modules.Module("house", "extension", requires: $"{TempModules.Require("classic", "*")}, {TempModules.Require("placeholder-art", "*")}");
        modules.Write("house/mud.json", """{ "type": "figure", "id": "mud", "combat": "classic:standard", "terrain": "~", "sprite": "placeholder-art:pillar" }""");
        modules.Write("house/loose.json", """{ "type": "figure", "id": "loose", "terrain": "#", "sprite": "placeholder-art:pillar" }""");
        Assert.Equal(
            [("loose.json", "$.combat"), ("mud.json", "$.terrain")],
            ModuleLoader.Load(house, [Path.Combine(Rules.RepositoryRoot, "modules")]).Diagnostics
                .Select(diagnostic => (Path.GetFileName(diagnostic.File!), diagnostic.JsonPath!)).Order());
    }

    [Fact]
    public void APropIsASheetWithABooleanCondition()
    {
        using TempModules modules = new();
        modules.Module("rules", "ruleset");
        string art = modules.Module("art", "assets");
        File.Copy(Image("rgba-32x96.png"), Path.Combine(art, "a.png"));
        modules.Write("art/chest.json", """{ "type": "asset", "id": "chest", "media": "sheet", "file": "a.png", "frame_size": [32, 48], "faces": "right", "height": 0.5 }""");
        modules.Write("art/picture.json", """{ "type": "asset", "id": "picture", "media": "image", "file": "a.png" }""");
        string tale = modules.Module("tale", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        modules.Write("tale/opened.json", """{ "type": "variable", "id": "opened", "value_type": "boolean", "initial": "false" }""");
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 1 } }""");
        void Hall(string cells) => modules.Write("tale/hall.json", $$"""{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+", "|     |", "+--+--+"], "cells": [{{cells}}], "entries": { "in": { "at": [0, 0], "facing": "east" } } }""");

        Hall("""{ "at": [1, 0], "prop": { "sprite": "art:chest", "hidden": "campaign.var.opened" } }""");
        Assert.Empty(ModuleLoader.Load(tale, []).Diagnostics);

        Hall("""{ "at": [1, 0], "prop": { "sprite": "art:picture", "hidden": "1 + 1" } }""");
        Assert.Equal(
            [("expression.type", "$.cells[0].prop.hidden"), ("reference.media", "$.cells[0].prop.sprite")],
            ModuleLoader.Load(tale, []).Diagnostics.Select(diagnostic => (diagnostic.Rule, diagnostic.JsonPath!)).Order());
    }
}
