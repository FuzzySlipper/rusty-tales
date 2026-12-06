using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Game;
using RustyTales.Game.Presentation;

namespace RustyTales.Tests;

/// <summary>WebM video media: Core header/slot checks, schema docs, Engine video playback, skip, and still fallback.</summary>
public sealed class VideoMediaTests
{
    private static string VideoFixture(string name) => Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "videos", name);

    [Fact]
    public void TheVideoCheckAgreesWithTheEngineVideoService()
    {
        byte[] validWebm = File.ReadAllBytes(VideoFixture("sample.webm"));
        byte[] matroska = File.ReadAllBytes(VideoFixture("sample.mkv"));
        byte[] png = File.ReadAllBytes(AssetTests.Image("rgba-32x96.png"));
        byte[] ebmlOnly = [0x1A, 0x45, 0xDF, 0xA3, 0x00, 0x00, 0x00, 0x00];

        (string Name, byte[] Bytes)[] cases =
        [
            ("sample.webm", validWebm),
            ("matroska.webm", matroska),
            ("png.webm", png),
            ("ebml-only.webm", ebmlOnly),
        ];

        using EngineTestHost host = EngineTestHost.Create();
        foreach ((string name, byte[] bytes) in cases)
        {
            bool admitted = host.Call(engine =>
            {
                using ContentReference reference = engine.Content.AdmitReference(new ContentAdmissionRequest(name, bytes, Array.Empty<ContentSourceFile>()));
                try
                {
                    VideoPlaybackHandle handle = engine.Video.PlayFromContent(new PlayVideoFromContentRequest(reference));
                    engine.Video.Stop(handle);
                    return true;
                }
                catch (EngineCallException)
                {
                    return false;
                }
            });

            Assert.Equal(admitted, WebmVideo.Read(bytes) is null);
        }
    }

    [Fact]
    public void VideoFitsPictureSlotsWithOptionalFallbackStillAndRejectsInvalidUses()
    {
        using TempModules modules = new();
        modules.Module("rules", "ruleset");
        string art = modules.Module("art", "assets");
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(art, "still.png"));
        File.Copy(VideoFixture("sample.webm"), Path.Combine(art, "intro.webm"));
        File.Copy(VideoFixture("sample.mkv"), Path.Combine(art, "wrong.mkv"));
        File.Copy(VideoFixture("sample.mkv"), Path.Combine(art, "wrong.webm"));

        modules.Write("art/still.json", """{ "type": "asset", "id": "still", "media": "image", "file": "still.png" }""");
        modules.Write("art/intro.json", """{ "type": "asset", "id": "intro", "media": "video", "file": "intro.webm", "fallback": "still" }""");
        modules.Write("art/bare.json", """{ "type": "asset", "id": "bare", "media": "video", "file": "intro.webm" }""");
        ModuleSet artSet = ModuleLoader.Load(art, []);
        Assert.Empty(artSet.Diagnostics);
        Definition intro = artSet.Rules!.Find(DefinitionTypes.Asset, "intro", out _)!;
        Definition bare = artSet.Rules.Find(DefinitionTypes.Asset, "bare", out _)!;
        Definition still = artSet.Rules.Find(DefinitionTypes.Asset, "still", out _)!;
        Assert.Equal(still, artSet.Rules.PictureStill(intro));
        Assert.Null(artSet.Rules.PictureStill(bare));
        Assert.Equal(still, artSet.Rules.PictureStill(still));

        // Bad extension, non-WebM EBML, picture-only fields, video-to-video fallback, and fallback on an image.
        modules.Write("art/bad-ext.json", """{ "type": "asset", "id": "bad_ext", "media": "video", "file": "wrong.mkv" }""");
        modules.Write("art/bad-body.json", """{ "type": "asset", "id": "bad_body", "media": "video", "file": "wrong.webm", "sampling": "linear" }""");
        modules.Write("art/chain.json", """{ "type": "asset", "id": "chain", "media": "video", "file": "intro.webm", "fallback": "bare" }""");
        modules.Write("art/img-fb.json", """{ "type": "asset", "id": "img_fb", "media": "image", "file": "still.png", "fallback": "still" }""");
        Assert.Equal(
            [
                ("asset.video", "bad-body.json", "$.file"),
                ("asset.video", "bad-body.json", "$.sampling"),
                ("asset.video", "bad-ext.json", "$.file"),
                ("asset.video", "chain.json", "$.fallback"),
                ("asset.video", "img-fb.json", "$.fallback"),
            ],
            ModuleLoader.Load(art, []).Diagnostics.Select(diagnostic => (diagnostic.Rule, Path.GetFileName(diagnostic.File!), diagnostic.JsonPath!)).Order());

        File.Delete(Path.Combine(art, "bad-ext.json"));
        File.Delete(Path.Combine(art, "bad-body.json"));
        File.Delete(Path.Combine(art, "chain.json"));
        File.Delete(Path.Combine(art, "img-fb.json"));

        // Video fits picture slots (event picture, cell backdrop), and is refused in wall_set, border, and sound.
        string tale = modules.Module("tale", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 1 } }""");
        modules.Write("tale/hall.json", """{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "wall_set": "art:intro", "cells": [ { "at": [0, 0], "backdrop": "art:intro" } ], "entries": { "in": { "at": [0, 0], "facing": "north" } } }""");
        modules.Write("tale/event.json", """{ "type": "event", "id": "cutscene", "kind": "text", "text": "The doors open.", "picture": "art:intro", "sound": "art:intro" }""");
        Assert.Equal(
            [
                ("$.sound", "art:intro is a video, but a sound is audio."),
                ("$.wall_set", "art:intro is a video, but a wall set is an image with wall and door regions."),
            ],
            ModuleLoader.Load(tale, []).Diagnostics.Select(diagnostic => (diagnostic.JsonPath!, diagnostic.Message)).Order());
    }

    [Fact]
    public void EventVideoPlaysSkipsAndUsesFallbackStillWhereVideoCannotPlay()
    {
        using TempModules modules = new();
        string rulesDir = modules.Module("rules", "ruleset");
        modules.Write("rules/attr.json", """{ "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20 }""");
        modules.Write("rules/hp.json", """{ "type": "track", "id": "hp", "name": "HP", "max": "10" }""");
        modules.Write("rules/creation.json", """{ "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "array", "array": [12], "default": true }""");

        string artDir = modules.Module("art", "assets");
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(artDir, "still.png"));
        File.Copy(VideoFixture("sample.webm"), Path.Combine(artDir, "intro.webm"));
        modules.Write("art/still.json", """{ "type": "asset", "id": "still", "media": "image", "file": "still.png" }""");
        modules.Write("art/intro.json", """{ "type": "asset", "id": "intro", "media": "video", "file": "intro.webm", "fallback": "still", "tags": ["portrait"] }""");
        modules.Write("art/bare.json", """{ "type": "asset", "id": "bare", "media": "video", "file": "intro.webm" }""");

        string taleDir = modules.Module("tale", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Video Tale", "intro": "opening", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 1 } }""");
        modules.Write("tale/hall.json", """
            {
              "type": "area",
              "id": "hall",
              "name": "Hall",
              "map": ["+--+--+", "|     |", "+--+--+"],
              "cells": [
                { "at": [1, 0], "event": "bare_cutscene" }
              ],
              "entries": { "in": { "at": [0, 0], "facing": "east" } }
            }
            """);
        modules.Write("tale/events.json", """
            [
              { "type": "event", "id": "opening", "kind": "text", "text": "The ancient gate rises.", "picture": "art:intro" },
              { "type": "event", "id": "bare_cutscene", "kind": "text", "text": "A flash of darkness.", "picture": "art:bare" }
            ]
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
            using UiImages images = new(engine, library);
            using GameVideo video = new(engine, library);

            string campaignBundle = Assert.Single(session.Campaigns).Bundle;
            Run(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = campaignBundle, seed = "1" }));
            Assert.Equal(Screen.Party, session.Screen);
            // Video asset tagged as portrait resolves its still fallback in the portrait chooser without crashing.
            JsonObject partyProjection = SessionProjection.Build(session, (set, asset) => images.Url(set, asset));
            JsonNode? portraitEntry = partyProjection["portraits"]!.AsArray().Single();
            Assert.NotNull(portraitEntry!["picture"]!["url"]);

            Run(session, engine, """{ "action": "roll", "name": "Ada", "portrait": "art:intro" }""");
            Assert.Single(session.Party);
            Run(session, engine, """{ "action": "begin" }""");
            Assert.Equal(Screen.Play, session.Screen);

            // Event picture is art:intro (video with fallback still): GameVideo plays it, SceneView and projection show the still fallback.
            Assert.True(video.Update(session));
            Assert.True(video.Active);
            Assert.True(engine.Video.Read().Active);
            Assert.Equal("art:intro", video.Readout()["asset"]!.GetValue<string>());

            view.Show(session);
            JsonObject playProjection = SessionProjection.Build(session, (set, asset) => images.Url(set, asset));
            Assert.NotNull(playProjection["picture"]!["url"]);
            Assert.NotNull(playProjection["party"]![0]!["portraitPicture"]!["url"]);

            // Console "skip" translates to skip-video and skips playback through Engine video.
            Run(session, engine, """{ "action": "console", "command": "skip" }""");
            Assert.True(video.Update(session));
            Assert.False(video.Active);
            Assert.False(engine.Video.Read().Active);
            Assert.Equal("skipped", video.Outcome);

            // Stepping onto bare_cutscene (video without fallback) plays the video and gracefully omits a still fallback.
            Run(session, engine, """{ "action": "play", "command": "forward" }""");
            Assert.True(video.Update(session));
            Assert.True(video.Active);
            Assert.Equal("art:bare", video.Readout()["asset"]!.GetValue<string>());
            view.Show(session);
            JsonObject bareProjection = SessionProjection.Build(session, (set, asset) => images.Url(set, asset));
            Assert.Null(bareProjection["picture"]);

            // Quitting stops any active video cleanly.
            session.Quit();
            Assert.True(video.Update(session));
            Assert.False(video.Active);
            Assert.False(engine.Video.Read().Active);
        });
    }

    [Fact]
    public void SchemaMediaDocumentsVideoMediaAndExample()
    {
        StringWriter text = new();
        Assert.Equal(0, TalesCli.Run(["schema", "media"], text, Rules.RepositoryRoot));
        Assert.Contains("video", text.ToString(), StringComparison.Ordinal);
        Assert.Contains(".webm", text.ToString(), StringComparison.Ordinal);

        StringWriter jsonOut = new();
        Assert.Equal(0, TalesCli.Run(["schema", "media", "--json"], jsonOut, Rules.RepositoryRoot));
        using JsonDocument doc = JsonDocument.Parse(jsonOut.ToString());
        Assert.Contains("video", doc.RootElement.GetProperty("media").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("WebM (.webm)", doc.RootElement.GetProperty("videoFormats").EnumerateArray().Select(e => e.GetString()));
    }

    private static void Run(GameSession session, IEngineContext engine, string payload)
    {
        using JsonDocument doc = JsonDocument.Parse(payload);
        GameCommands.Run(session, engine, doc.RootElement);
    }
}
