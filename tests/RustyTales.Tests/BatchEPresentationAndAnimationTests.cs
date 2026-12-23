using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk.Presentation;
using Xunit;

namespace RustyTales.Tests;

[Collection("Engine")]
public sealed class BatchEPresentationAndAnimationTests
{
    private static readonly string RepoRoot = Rules.RepositoryRoot;

    private static string FixtureImage(string name) =>
        Path.Combine(RepoRoot, "tests", "Fixtures", "images", name);

    private static string ModulesRoot => Path.Combine(RepoRoot, "modules");

    private static byte[] MakeSolidRgbaPng(int width, int height, byte r = 120, byte g = 180, byte b = 90, byte a = 255)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = r;
            rgba[i + 1] = g;
            rgba[i + 2] = b;
            rgba[i + 3] = a;
        }

        return EnvironmentalFx.EncodeRgbaPng(width, height, rgba);
    }

    private static byte[] MinimalWav()
    {
        // Valid minimal 44-byte PCM WAV header with 4 bytes of silence.
        byte[] wav = new byte[48];
        System.Text.Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
        BitConverter.GetBytes(40).CopyTo(wav, 4);
        System.Text.Encoding.ASCII.GetBytes("WAVE").CopyTo(wav, 8);
        System.Text.Encoding.ASCII.GetBytes("fmt ").CopyTo(wav, 12);
        BitConverter.GetBytes(16).CopyTo(wav, 16);
        BitConverter.GetBytes((short)1).CopyTo(wav, 20);
        BitConverter.GetBytes((short)1).CopyTo(wav, 22);
        BitConverter.GetBytes(22050).CopyTo(wav, 24);
        BitConverter.GetBytes(22050).CopyTo(wav, 28);
        BitConverter.GetBytes((short)1).CopyTo(wav, 32);
        BitConverter.GetBytes((short)8).CopyTo(wav, 34);
        System.Text.Encoding.ASCII.GetBytes("data").CopyTo(wav, 36);
        BitConverter.GetBytes(4).CopyTo(wav, 40);
        return wav;
    }

    private static byte[] MakeTreeCutoutRgbaPng(int width, int height)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int idx = (y * width + x) * 4;
                if (y >= height / 2)
                {
                    // Bottom half: opaque mossy forest floor tile.
                    rgba[idx] = 48;
                    rgba[idx + 1] = 110;
                    rgba[idx + 2] = 42;
                    rgba[idx + 3] = 255;
                }
                else
                {
                    // Top half (wall & door regions): tree trunk + canopy silhouette with alpha=0 sky cutouts.
                    int lx = x % (width / 2);
                    int ly = y;
                    int cellW = width / 2;
                    int cellH = height / 2;
                    bool inTrunk = Math.Abs(lx - (cellW / 2)) <= cellW / 8 && ly >= cellH / 2;
                    int dx = lx - (cellW / 2);
                    int dy = ly - (cellH / 3);
                    bool inCanopy = (dx * dx) + (dy * dy) <= (cellW / 3) * (cellW / 3);
                    if (inTrunk)
                    {
                        rgba[idx] = 92;
                        rgba[idx + 1] = 60;
                        rgba[idx + 2] = 36;
                        rgba[idx + 3] = 255;
                    }
                    else if (inCanopy)
                    {
                        rgba[idx] = 36;
                        rgba[idx + 1] = 148;
                        rgba[idx + 2] = 52;
                        rgba[idx + 3] = 255;
                    }
                    else
                    {
                        rgba[idx] = 0;
                        rgba[idx + 1] = 0;
                        rgba[idx + 2] = 0;
                        rgba[idx + 3] = 0;
                    }
                }
            }
        }

        return EnvironmentalFx.EncodeRgbaPng(width, height, rgba);
    }

    // =========================================================================
    // #12123 — Alpha-clipped wall_set textures & optional sprite_quads edge walls
    // =========================================================================

    [Fact]
    public void WallSet_AlphaMode_And_WallStyle_Validate_And_Expose_Schema()
    {
        using StringWriter assetOut = new();
        Assert.Equal(0, TalesCli.Run(["schema", "asset", "--json"], assetOut, RepoRoot));
        using JsonDocument assetDoc = JsonDocument.Parse(assetOut.ToString());
        string[] assetFields = assetDoc.RootElement.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()!).ToArray();
        Assert.Contains("alpha_mode", assetFields);
        Assert.Contains("alpha_cutoff", assetFields);
        Assert.Contains("wall_style", assetFields);

        using StringWriter areaOut = new();
        Assert.Equal(0, TalesCli.Run(["schema", "area", "--json"], areaOut, RepoRoot));
        using JsonDocument areaDoc = JsonDocument.Parse(areaOut.ToString());
        string[] areaFields = areaDoc.RootElement.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()!).ToArray();
        Assert.Contains("wall_style", areaFields);
        Assert.Contains("view_2d", areaFields);

        using TempModules scratch = new();
        string art = scratch.Module("forest-art", "assets");
        File.WriteAllBytes(Path.Combine(art, "forest_walls.png"), MakeSolidRgbaPng(64, 64));
        File.WriteAllBytes(Path.Combine(art, "bad_sheet.png"), MakeSolidRgbaPng(64, 32));
        scratch.Write("forest-art/assets.json", """
            [
              {
                "type": "asset",
                "id": "forest_walls",
                "media": "image",
                "file": "forest_walls.png",
                "alpha_mode": "mask",
                "alpha_cutoff": 0.45,
                "wall_style": "sprite_quads",
                "regions": {
                  "wall": [0, 0, 32, 32],
                  "door": [32, 0, 32, 32],
                  "floor": [0, 32, 32, 32]
                }
              },
              {
                "type": "asset",
                "id": "bad_alpha",
                "media": "image",
                "file": "forest_walls.png",
                "alpha_mode": "mask",
                "alpha_cutoff": 1.5
              },
              {
                "type": "asset",
                "id": "bad_sheet_wall_style",
                "media": "sheet",
                "file": "bad_sheet.png",
                "frame_size": [32, 32],
                "wall_style": "sprite_quads"
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(art, []);
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "asset.alpha" && d.JsonPath!.Contains("alpha_cutoff"));
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "asset.wall-style" && d.JsonPath!.Contains("wall_style"));
        Assert.DoesNotContain(loaded.Diagnostics, d => d.Message.Contains("forest_walls"));
    }

    [Fact]
    public void AreaMesh_SpriteQuads_Omits_SlabSides_And_CornerPosts_And_Separates_Opaque_Flats()
    {
        // 2x2 area with an internal partial wall creating an exposed corner vertex at (1, 1)
        AreaMap map = AreaMap.Parse(
        [
            "+--+--+",
            "|  |  |",
            "+  +  +",
            "|     |",
            "+--+--+",
        ], [])!;

        Dictionary<string, UvRect> frames = new()
        {
            ["wall"] = new UvRect(0f, 0f, 0.5f, 0.5f),
            ["door"] = new UvRect(0.5f, 0f, 1f, 0.5f),
            ["floor"] = new UvRect(0f, 0.5f, 0.5f, 1f),
            ["ceiling"] = new UvRect(0.5f, 0.5f, 1f, 1f),
        };

        AreaGeometry slab = AreaMesh.Build(map, frames, includeFloor: true, includeCeiling: true);
        AreaGeometry spriteQuads = AreaMesh.Build(
            map,
            frames,
            includeFloor: true,
            includeCeiling: true,
            wallStyle: AreaWallStyle.SpriteQuads,
            separateOpaqueFlats: true);

        // Slab has inset vertices at WallHalfThickness (0.0625) and protruding corner posts.
        Assert.Contains(slab.Positions, p => MathF.Abs(p.X - AreaMesh.WallHalfThickness) < 1e-4f);
        Assert.Single(slab.Groups);
        Assert.Equal(AreaMesh.TexturedSlot, slab.Groups[0].Slot);

        // SpriteQuads has zero-thickness quads right on integer cell edges (0, 1, 2), no inset slab sides or corner posts,
        // and separates opaque floor/ceiling faces onto FloorCeilingSlot.
        Assert.DoesNotContain(spriteQuads.Positions, p => MathF.Abs(p.X - AreaMesh.WallHalfThickness) < 1e-4f);
        Assert.DoesNotContain(spriteQuads.Positions, p => MathF.Abs(p.Z - AreaMesh.WallHalfThickness) < 1e-4f);
        Assert.True(spriteQuads.Indices.Length < slab.Indices.Length);

        // 8 outer boundary walls + 1 deduplicated interior wall = 9 wall quads = 54 indices on TexturedSlot.
        (uint Slot, uint Start, uint Count) wallGroup = Assert.Single(spriteQuads.Groups, g => g.Slot == AreaMesh.TexturedSlot);
        Assert.Equal(9u * 6u, wallGroup.Count);

        // 4 floor quads + 4 ceiling quads = 8 flat quads = 48 indices on FloorCeilingSlot.
        (uint Slot, uint Start, uint Count) flatGroup = Assert.Single(spriteQuads.Groups, g => g.Slot == AreaMesh.FloorCeilingSlot);
        Assert.Equal(8u * 6u, flatGroup.Count);
    }

    [Fact]
    public void EdgeWallAreaRenderer_Renders_AlphaMasked_SpriteQuads_And_Opaque_Slab_In_Engine()
    {
        using TempModules scratch = new();
        string artDir = scratch.Module("w7-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "forest.png"), MakeTreeCutoutRgbaPng(64, 64));
        File.WriteAllBytes(Path.Combine(artDir, "stone.png"), MakeSolidRgbaPng(64, 64, 120, 120, 120, 255));
        scratch.Write("w7-art/assets.json", """
            [
              {
                "type": "asset",
                "id": "forest_walls",
                "media": "image",
                "file": "forest.png",
                "alpha_mode": "mask",
                "alpha_cutoff": 0.4,
                "wall_style": "sprite_quads",
                "regions": { "wall": [0, 0, 32, 32], "door": [32, 0, 32, 32], "floor": [0, 32, 32, 32] }
              },
              {
                "type": "asset",
                "id": "stone_walls",
                "media": "image",
                "file": "stone.png",
                "regions": { "wall": [0, 0, 32, 32], "door": [32, 0, 32, 32], "floor": [0, 32, 32, 32] }
              }
            ]
            """);

        string campDir = scratch.Module("w7-camp", "campaign", requires: $"{TempModules.Require("classic", "*")}, {TempModules.Require("w7-art", "*")}");
        scratch.Write("w7-camp/campaign.json", """
            [
              {
                "type": "area",
                "id": "forest",
                "name": "Forest",
                "wall_set": "w7-art:forest_walls",
                "wall_style": "sprite_quads",
                "sky": { "color": "#5ca4e8" },
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "in": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "area",
                "id": "crypt",
                "name": "Crypt",
                "wall_set": "w7-art:stone_walls",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "in": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "area",
                "id": "plain_quads",
                "name": "Plain Quads",
                "wall_style": "sprite_quads",
                "map": [
                  "+--+--+",
                  "|  |  |",
                  "+--+--+"
                ],
                "entries": {
                  "left": { "at": [0, 0], "facing": "east" },
                  "right": { "at": [1, 0], "facing": "west" }
                }
              },
              {
                "type": "event",
                "id": "to_crypt",
                "kind": "teleport",
                "area": "crypt",
                "entry": "in"
              },
              {
                "type": "event",
                "id": "to_plain_left",
                "kind": "teleport",
                "area": "plain_quads",
                "entry": "left"
              },
              {
                "type": "event",
                "id": "to_plain_right",
                "kind": "teleport",
                "area": "plain_quads",
                "entry": "right"
              },
              {
                "type": "campaign",
                "id": "w7",
                "name": "W7 Forest Test",
                "start": { "area": "forest", "entry": "in" },
                "party": { "min": 0, "max": 0 }
              }
            ]
            """);

        ModuleSet validated = ModuleLoader.Load(campDir, [scratch.Root, ModulesRoot]);
        Assert.Empty(validated.Diagnostics);

        List<string> rpaks = PackModules(scratch.Root, [Path.Combine(ModulesRoot, "classic"), artDir, campDir]);
        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = Path.Combine(scratch.Root, "persistence") });
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => rpaks.Select(p => ProductContentBundle.OpenContainer(engine.Content, p)).ToList());
            GameSession session = new(library);
            session.Refresh();
            using SceneView scene = new(engine, library);

            CampaignChoice choice = Assert.Single(session.Campaigns, c => c.Id == "w7-camp");
            RunUi(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = choice.Bundle, seed = "1" }));
            RunUi(session, engine, """{ "action": "begin" }""");
            scene.Show(session);

            // Verify SceneArt reads alpha_mode: mask + cutoff 0.4 and creates separate opaque/double-sided materials
            Definition forestWs = session.Rules!.Find(DefinitionTypes.Asset, "w7-art:forest_walls", out _)!;
            (MaterialAlphaMode mode, float cutoff) = SceneArt.ReadImageAlpha(forestWs);
            Assert.Equal(MaterialAlphaMode.Mask, mode);
            Assert.Equal(0.4f, cutoff, 3);

            Definition stoneWs = session.Rules.Find(DefinitionTypes.Asset, "w7-art:stone_walls", out _)!;
            (MaterialAlphaMode stoneMode, _) = SceneArt.ReadImageAlpha(stoneWs);
            Assert.Equal(MaterialAlphaMode.Opaque, stoneMode);

            // Movement & collision still honor the edge map: east succeeds to (1,0), east again hits boundary wall.
            session.Execute(engine, "forward");
            Assert.Equal((1, 0), (session.Runner!.State.X, session.Runner.State.Y));
            session.Execute(engine, "forward");
            Assert.Equal((1, 0), (session.Runner.State.X, session.Runner.State.Y));
            Assert.NotEmpty(scene.PublishedAppearances);

            // Transition to opaque slab crypt: default slab rendering builds cleanly (single-sided opaque slabs).
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Event("to_crypt").Succeeded);
            scene.Show(session);
            Assert.Equal("w7-camp:crypt", session.Runner.State.Area.QualifiedId);
            Assert.False(scene.LastAreaWallDoubleSided);
            Assert.NotEmpty(scene.PublishedAppearances);

            // R12123-2: Plain sprite_quads area with NO wall_set uses double-sided plain wall material so shared wall renders from both left and right cells while blocking movement.
            Assert.True(debug.Event("to_plain_left").Succeeded);
            scene.Show(session);
            Assert.True(scene.LastAreaWallDoubleSided, "Plain sprite_quads wall without wall_set must use a double-sided material.");
            Assert.NotEmpty(scene.PublishedAppearances);
            // Movement from left (0,0) east is blocked by the shared wall.
            session.Execute(engine, "forward");
            Assert.Equal((0, 0), (session.Runner.State.X, session.Runner.State.Y));

            // From right cell (1,0) looking west, the shared wall renders via the same double-sided material and blocks movement west.
            Assert.True(debug.Event("to_plain_right").Succeeded);
            scene.Show(session);
            Assert.True(scene.LastAreaWallDoubleSided);
            Assert.NotEmpty(scene.PublishedAppearances);
            session.Execute(engine, "forward");
            Assert.Equal((1, 0), (session.Runner.State.X, session.Runner.State.Y));
        });
    }

    // =========================================================================
    // #12131 — Sheet animations: per-frame delays (frame_delays_ms) & loop_from
    // =========================================================================

    [Fact]
    public void SheetAnimation_Validation_And_Schema_Cover_FrameDelaysMs_And_LoopFrom()
    {
        using StringWriter mediaOut = new();
        Assert.Equal(0, TalesCli.Run(["schema", "media", "--json"], mediaOut, RepoRoot));
        using JsonDocument mediaDoc = JsonDocument.Parse(mediaOut.ToString());
        JsonElement timing = mediaDoc.RootElement.GetProperty("sheetTiming");
        string[] timingFields = timing.GetProperty("fields").EnumerateArray().Select(e => e.GetString()!).ToArray();
        Assert.Contains("frame_delays_ms", timingFields);
        Assert.Contains("loop_from", timingFields);

        using TempModules scratch = new();
        string art = scratch.Module("anim-art", "assets");
        File.WriteAllBytes(Path.Combine(art, "strip.png"), MakeSolidRgbaPng(128, 32));
        scratch.Write("anim-art/assets.json", """
            [
              {
                "type": "asset",
                "id": "valid_delays",
                "media": "sheet",
                "file": "strip.png",
                "frame_size": [32, 32],
                "animations": {
                  "tour": {
                    "frames": [0, 1, 2, 3],
                    "frame_delays_ms": [100, 50, 100, 200],
                    "loop": true,
                    "loop_from": 1
                  },
                  "legacy_fps": {
                    "frames": [0, 1],
                    "fps": 4
                  }
                }
              },
              {
                "type": "asset",
                "id": "invalid_timing",
                "media": "sheet",
                "file": "strip.png",
                "frame_size": [32, 32],
                "animations": {
                  "no_timing": { "frames": [0, 1] },
                  "bad_len": { "frames": [0, 1, 2], "frame_delays_ms": [100, 50] },
                  "zero_delay": { "frames": [0, 1], "frame_delays_ms": [100, 0] },
                  "bad_loop_from": { "frames": [0, 1], "fps": 4, "loop_from": 2 }
                }
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(art, []);
        Assert.Contains(loaded.Diagnostics, d => d.JsonPath!.Contains("no_timing"));
        Assert.Contains(loaded.Diagnostics, d => d.JsonPath!.Contains("bad_len.frame_delays_ms"));
        Assert.Contains(loaded.Diagnostics, d => d.JsonPath!.Contains("zero_delay.frame_delays_ms[1]"));
        Assert.Contains(loaded.Diagnostics, d => d.JsonPath!.Contains("bad_loop_from.loop_from"));
        Assert.DoesNotContain(loaded.Diagnostics, d => d.Message.Contains("valid_delays"));
    }

    [Fact]
    public void SheetAnimationTiming_And_Engine_PictureArt_Honor_FrameDelaysMs_And_LoopFrom()
    {
        using JsonDocument doc = JsonDocument.Parse("""
            {
              "frames": [0, 1, 2, 3],
              "fps": 60,
              "frame_delays_ms": [100, 50, 100, 200],
              "loop": true,
              "loop_from": 1
            }
            """);
        SheetAnimationClip clip = SheetAnimationTiming.Parse(doc.RootElement);
        Assert.True(clip.HasExplicitDelays);
        Assert.Equal(450.0, clip.TotalDurationMs, 3);
        Assert.Equal(100.0, clip.IntroDurationMs, 3);
        Assert.Equal(350.0, clip.LoopDurationMs, 3);

        // First pass: 0 (0..99), 1 (100..149), 2 (150..249), 3 (250..449)
        Assert.Equal(0, SheetAnimationTiming.SampleFrame(clip, 0));
        Assert.Equal(0, SheetAnimationTiming.SampleFrame(clip, 99));
        Assert.Equal(1, SheetAnimationTiming.SampleFrame(clip, 100));
        Assert.Equal(1, SheetAnimationTiming.SampleFrame(clip, 149));
        Assert.Equal(2, SheetAnimationTiming.SampleFrame(clip, 150));
        Assert.Equal(2, SheetAnimationTiming.SampleFrame(clip, 249));
        Assert.Equal(3, SheetAnimationTiming.SampleFrame(clip, 250));
        Assert.Equal(3, SheetAnimationTiming.SampleFrame(clip, 449));

        // Second pass loops from frame index 1 (never returns to frame 0)
        Assert.Equal(1, SheetAnimationTiming.SampleFrame(clip, 450));
        Assert.Equal(2, SheetAnimationTiming.SampleFrame(clip, 500));
        Assert.Equal(3, SheetAnimationTiming.SampleFrame(clip, 600));
        Assert.Equal(1, SheetAnimationTiming.SampleFrame(clip, 800));

        // One-shot holds final frame 3
        SheetAnimationClip oneShot = clip.WithLoop(false);
        Assert.Equal(3, SheetAnimationTiming.SampleFrame(oneShot, 450));
        Assert.Equal(3, SheetAnimationTiming.SampleFrame(oneShot, 5000));
        Assert.True(SheetAnimationTiming.IsComplete(oneShot, 450));

        // Engine PictureArt.PlaySheet + SessionProjection test
        using TempModules scratch = new();
        string art = scratch.Module("por-art", "assets");
        byte[] png = MakeSolidRgbaPng(128, 32);
        File.WriteAllBytes(Path.Combine(art, "tour.png"), png);
        scratch.Write("por-art/assets.json", """
            [
              {
                "type": "asset",
                "id": "tour",
                "media": "sheet",
                "file": "tour.png",
                "frame_size": [32, 32],
                "animations": {
                  "play": {
                    "frames": [0, 1, 2, 3],
                    "frame_delays_ms": [100, 50, 100, 200],
                    "loop": true,
                    "loop_from": 1
                  }
                }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(art, []);
        Assert.Empty(set.Diagnostics);
        Definition tour = set.Rules!.Find(DefinitionTypes.Asset, "tour", out _)!;

        // ModuleGraph exports without crashing when fps is omitted in favor of frame_delays_ms
        ModuleGraph graph = ModuleGraphBuilder.Build(set);
        Assert.Single(graph.Assets);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            using ContentReference reference = engine.Content.AdmitReference(new ContentAdmissionRequest("tour.png", png, Array.Empty<ContentSourceFile>()));
            using RenderResource tex = engine.Graphics.OpenResourceFromContent(new RenderResourceContentRequest(reference, TextureFilter.Nearest, TextureWrap.Clamp)).Handle;
            using PictureArt pic = PictureArt.Admit(engine.Graphics, tex, tour, set.Rules.ImageSizes[tour]);
            using SheetPlayback pb = pic.PlaySheet()!;

            Assert.Equal(0, pb.CurrentFrame);
            Assert.True(pb.Step(0.100));
            Assert.Equal(1, pb.CurrentFrame);
            Assert.True(pb.Step(0.050));
            Assert.Equal(2, pb.CurrentFrame);
            Assert.True(pb.Step(0.100));
            Assert.Equal(3, pb.CurrentFrame);
            Assert.True(pb.Step(0.200));
            Assert.Equal(1, pb.CurrentFrame); // Looped back to frame 1!
        });
    }

    [Fact]
    public void Fx_Preview_And_SocketAttachment_Sheets_Honor_FrameDelaysMs_And_LoopFrom()
    {
        using TempModules scratch = new();
        string artDir = scratch.Module("fx-timing-art", "assets");
        byte[] stripPng = MakeSolidRgbaPng(128, 32);
        File.WriteAllBytes(Path.Combine(artDir, "strip.png"), stripPng);
        scratch.Write("fx-timing-art/assets.json", """
            [
              {
                "type": "asset",
                "id": "spark_sheet",
                "media": "sheet",
                "file": "strip.png",
                "frame_size": [32, 32],
                "animations": {
                  "burn": {
                    "frames": [0, 1, 2, 3],
                    "frame_delays_ms": [100, 50, 100, 200],
                    "loop": true,
                    "loop_from": 1
                  }
                }
              },
              {
                "type": "fx",
                "id": "spark_fx",
                "name": "Spark FX",
                "sprites": [
                  { "asset": "spark_sheet", "animation": "burn" }
                ]
              },
              {
                "type": "attachment",
                "id": "spark_wand",
                "name": "Spark Wand",
                "socket": "hand_r",
                "sprite": "spark_sheet"
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(artDir, [scratch.Root]);
        Assert.Empty(loaded.Diagnostics);
        List<string> rpaks = PackModules(scratch.Root, [artDir]);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => rpaks.Select(p => ProductContentBundle.OpenContainer(engine.Content, p)).ToList());
            ModuleSet bundleSet = library.Newest("fx-timing-art", null)!;
            SceneIds ids = new();
            using SceneArt art = new(engine, library);
            using EnvironmentalFx envFx = new(engine, ids);

            Definition fxDef = bundleSet.Rules!.Find(DefinitionTypes.Fx, "fx-timing-art:spark_fx", out _)!;
            FxRecipe recipe = FxRecipe.Of(bundleSet.Rules, fxDef);

            // 1) Live FX sprite playback: 160 ms -> frame 2, 450 ms -> frame 1 (loop_from: 1, not intro 0).
            FxIds fxIds = new(ids.Objects.Take, ids.Emitters.Take, ids.Lights.Take, ids.Decals.Take);
            FxInstance liveFx = envFx.Builder.Build(
                recipe,
                bundleSet.Rules,
                asset => art.TextureFor(bundleSet, asset),
                fxIds,
                Vector3.Zero,
                visible: true,
                FxBuilder.Centred,
                spriteOrder: 10);
            FxSpriteAnimation liveAnim = Assert.Single(liveFx.Sprites).Animation!;
            Assert.Equal(0, liveAnim.CurrentFrame);

            PlaybackFrames frames = new(engine.Graphics);
            frames.SetDelta(0.160, 0.160);
            Assert.True(liveFx.Tick(frames, 0.160));
            Assert.Equal(2, liveAnim.CurrentFrame);

            frames.SetDelta(0.290, 0.290);
            Assert.True(liveFx.Tick(frames, 0.450));
            Assert.Equal(1, liveAnim.CurrentFrame);

            List<IDisposable> retired = [];
            liveFx.Retire(retired);
            for (int i = retired.Count - 1; i >= 0; i--)
            {
                retired[i].Dispose();
            }

            // 2) FX preview ShowSpritesAt: omits fps, uses frame_delays_ms + loop_from.
            FxInstance previewFx = envFx.Builder.Build(
                recipe,
                bundleSet.Rules,
                asset => art.TextureFor(bundleSet, asset),
                fxIds,
                Vector3.Zero,
                visible: true,
                FxBuilder.Centred,
                spriteOrder: 10);
            FxSpriteAnimation previewAnim = Assert.Single(previewFx.Sprites).Animation!;
            Assert.True(previewFx.ShowSpritesAt(0.0));
            Assert.Equal(0, previewAnim.Chosen);
            Assert.True(previewFx.ShowSpritesAt(0.160));
            Assert.Equal(2, previewAnim.Chosen);
            Assert.True(previewFx.ShowSpritesAt(0.450));
            Assert.Equal(1, previewAnim.Chosen);
            Assert.True(previewFx.ShowSpritesAt(0.500));
            Assert.Equal(2, previewAnim.Chosen);

            List<IDisposable> previewRetired = [];
            previewFx.Retire(previewRetired);
            for (int i = previewRetired.Count - 1; i >= 0; i--)
            {
                previewRetired[i].Dispose();
            }

            // 3) Socket-attached sheet playback: 160 ms -> frame 2, 450 ms -> frame 1 (loop_from: 1).
            using SocketAttachments held = new(new AttachmentHost(engine, library, envFx, art.TextureFor), ids);
            Definition wand = bundleSet.Rules.Find(DefinitionTypes.Attachment, "fx-timing-art:spark_wand", out _)!;
            held.Sync(bundleSet.Rules, bundleSet, [new EquippedAttachment("hand_r", wand, wand)]);
            Assert.Equal([0], held.ActiveSpriteFrames);

            frames.SetDelta(0.160, 0.160);
            Assert.True(held.Tick(frames, 0.160));
            Assert.Equal([2], held.ActiveSpriteFrames);

            frames.SetDelta(0.290, 0.290);
            Assert.True(held.Tick(frames, 0.290));
            Assert.Equal([1], held.ActiveSpriteFrames);

            held.Clear();
            held.ReleaseRetired();
        });
    }

    [Fact]
    public void TimedActionSheets_Honor_FrameDelaysMs_On_Entry_And_Subsequent_Ticks()
    {
        using TempModules scratch = new();
        string artDir = scratch.Module("timed-art", "assets");
        byte[] stripPng = MakeSolidRgbaPng(128, 32);
        File.WriteAllBytes(Path.Combine(artDir, "strip.png"), stripPng);
        scratch.Write("timed-art/assets.json", """
            [
              {
                "type": "asset",
                "id": "unlit_hero",
                "media": "sheet",
                "file": "strip.png",
                "frame_size": [32, 32],
                "height": 1.0,
                "faces": "right",
                "animations": {
                  "strike": {
                    "frames": [0, 1, 2, 3],
                    "frame_delays_ms": [100, 50, 100, 200],
                    "loop": true,
                    "loop_from": 1
                  }
                }
              },
              {
                "type": "asset",
                "id": "lit_hero",
                "media": "sheet",
                "file": "strip.png",
                "frame_size": [32, 32],
                "height": 1.0,
                "faces": "right",
                "lit": true,
                "animations": {
                  "strike": {
                    "frames": [0, 1, 2, 3],
                    "frame_delays_ms": [100, 50, 100, 200],
                    "loop": true,
                    "loop_from": 1
                  }
                }
              },
              {
                "type": "asset",
                "id": "dir_hero",
                "media": "sheet",
                "file": "strip.png",
                "frame_size": [32, 32],
                "height": 1.0,
                "faces": "right",
                "figure": { "kind": "directional_stills", "views": 1 },
                "animations": {
                  "strike": {
                    "frames": [0, 1, 2, 3],
                    "frame_delays_ms": [100, 50, 100, 200],
                    "loop": true,
                    "loop_from": 1
                  }
                }
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(artDir, [scratch.Root]);
        Assert.Empty(loaded.Diagnostics);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            using ContentReference reference = engine.Content.AdmitReference(new ContentAdmissionRequest("strip.png", stripPng, Array.Empty<ContentSourceFile>()));
            using RenderResource tex = engine.Graphics.OpenResourceFromContent(new RenderResourceContentRequest(reference, TextureFilter.Nearest, TextureWrap.Clamp)).Handle;
            SceneEye eye = new() { Position = new Vector3(0, 1, 5) };

            Definition unlitDef = loaded.Rules!.Find(DefinitionTypes.Asset, "timed-art:unlit_hero", out _)!;
            Definition litDef = loaded.Rules.Find(DefinitionTypes.Asset, "timed-art:lit_hero", out _)!;
            Definition dirDef = loaded.Rules.Find(DefinitionTypes.Asset, "timed-art:dir_hero", out _)!;

            // 1) Unlit BillboardFigure: join mid-phase at 160 ms of 450 ms -> frame 2, then advance without jumping back.
            using SpriteArt unlitArt = SpriteArt.Admit(engine.Graphics, tex, unlitDef, loaded.Rules.ImageSizes[unlitDef]);
            BillboardFigure unlit = new(unlitArt, unlitArt.CreateFigure(), eye, BillboardMode.Cylindrical, 1001);
            unlit.PlayTimed("strike", durationSeconds: 0.450f, elapsedSeconds: 0.160f);
            Assert.Equal(2, unlit.CurrentFrame);
            Assert.False(unlit.Step(0.050)); // 210 ms: still frame 2, does not jump back to 0!
            Assert.Equal(2, unlit.CurrentFrame);
            Assert.True(unlit.Step(0.045)); // 255 ms: advances to frame 3!
            Assert.Equal(3, unlit.CurrentFrame);
            Assert.False(unlit.Step(0.500)); // 755 ms: one-shot holds final frame 3!
            Assert.Equal(3, unlit.CurrentFrame);
            Assert.True(unlit.IsAnimationComplete);

            // Stretched 900 ms phase scales delays proportionally: 320 ms -> frame 2, +190 ms (510 ms) -> frame 3.
            unlit.PlayTimed("strike", durationSeconds: 0.900f, elapsedSeconds: 0.320f);
            Assert.Equal(2, unlit.CurrentFrame);
            Assert.True(unlit.Step(0.190));
            Assert.Equal(3, unlit.CurrentFrame);

            List<IDisposable> retired = [];
            unlit.Retire(retired);
            for (int i = retired.Count - 1; i >= 0; i--)
            {
                retired[i].Dispose();
            }

            // 2) Lit BillboardFigure: same weighted mid-phase join and subsequent ticks.
            using SpriteArt litArt = SpriteArt.Admit(engine.Graphics, tex, litDef, loaded.Rules.ImageSizes[litDef]);
            BillboardFigure lit = new(litArt, eye, BillboardMode.Cylindrical, 1002);
            lit.PlayTimed("strike", durationSeconds: 0.450f, elapsedSeconds: 0.160f);
            Assert.Equal(2, lit.CurrentFrame);
            Assert.False(lit.Step(0.050));
            Assert.Equal(2, lit.CurrentFrame);
            Assert.True(lit.Step(0.045));
            Assert.Equal(3, lit.CurrentFrame);
            Assert.False(lit.Step(0.500));
            Assert.Equal(3, lit.CurrentFrame);
            Assert.True(lit.IsAnimationComplete);

            lit.PlayTimed("strike", durationSeconds: 0.900f, elapsedSeconds: 0.320f);
            Assert.Equal(2, lit.CurrentFrame);
            Assert.True(lit.Step(0.190));
            Assert.Equal(3, lit.CurrentFrame);

            // 3) DirectionalStillsFigure: same weighted mid-phase join and subsequent ticks.
            using SpriteArt dirArt = SpriteArt.Admit(engine.Graphics, tex, dirDef, loaded.Rules.ImageSizes[dirDef]);
            DirectionalStillsFigure dir = new(engine.Graphics, eye, dirArt, views: 1, objectId: 1003);
            dir.PlayTimed("strike", durationSeconds: 0.450f, elapsedSeconds: 0.160f);
            Assert.Equal(2, dir.Pose);
            Assert.False(dir.Step(0.050));
            Assert.Equal(2, dir.Pose);
            Assert.True(dir.Step(0.045));
            Assert.Equal(3, dir.Pose);
            Assert.False(dir.Step(0.500));
            Assert.Equal(3, dir.Pose);
            Assert.True(dir.IsAnimationComplete);

            dir.PlayTimed("strike", durationSeconds: 0.900f, elapsedSeconds: 0.320f);
            Assert.Equal(2, dir.Pose);
            Assert.True(dir.Step(0.190));
            Assert.Equal(3, dir.Pose);

            List<IDisposable> dirRetired = [];
            dir.Retire(dirRetired);
            for (int i = dirRetired.Count - 1; i >= 0; i--)
            {
                dirRetired[i].Dispose();
            }
        });
    }

    // =========================================================================
    // #12132 — Per-cell/facing 2D picture/sheet view provider (area.view_2d)
    // =========================================================================

    [Fact]
    public void AreaView2D_Selects_Eight_Distinct_Assets_Overrides_With_Event_And_Restores_3D()
    {
        using TempModules scratch = new();
        string artDir = scratch.Module("gb-art", "assets");
        byte[] png = MakeSolidRgbaPng(64, 64);
        byte[] sheetPng = MakeSolidRgbaPng(128, 32);
        string[] viewNames = ["c0_n", "c0_e", "c0_s", "c0_w", "c1_n", "c1_e", "c1_s", "c1_w", "evt_pic"];
        foreach (string name in viewNames)
        {
            File.WriteAllBytes(Path.Combine(artDir, $"{name}.png"), png);
        }

        File.WriteAllBytes(Path.Combine(artDir, "anim_view.png"), sheetPng);
        File.WriteAllBytes(Path.Combine(artDir, "walls.png"), png);

        JsonArray assets = new();
        foreach (string name in viewNames)
        {
            assets.Add((JsonNode)new JsonObject
            {
                ["type"] = "asset",
                ["id"] = name,
                ["media"] = "image",
                ["file"] = $"{name}.png",
            });
        }

        assets.Add((JsonNode)new JsonObject
        {
            ["type"] = "asset",
            ["id"] = "anim_view",
            ["media"] = "sheet",
            ["file"] = "anim_view.png",
            ["frame_size"] = new JsonArray(32, 32),
            ["animations"] = new JsonObject
            {
                ["shimmer"] = new JsonObject
                {
                    ["frames"] = new JsonArray(0, 1, 2, 3),
                    ["frame_delays_ms"] = new JsonArray(100, 50, 100, 200),
                    ["loop"] = true,
                    ["loop_from"] = 1,
                },
            },
        });
        assets.Add((JsonNode)new JsonObject
        {
            ["type"] = "asset",
            ["id"] = "walls",
            ["media"] = "image",
            ["file"] = "walls.png",
            ["regions"] = new JsonObject
            {
                ["wall"] = new JsonArray(0, 0, 32, 32),
                ["door"] = new JsonArray(32, 0, 32, 32),
            },
        });
        scratch.Write("gb-art/assets.json", assets.ToJsonString());

        string campDir = scratch.Module("gb-camp", "campaign", requires: $"{TempModules.Require("classic", "*")}, {TempModules.Require("gb-art", "*")}");
        scratch.Write("gb-camp/campaign.json", """
            [
              { "type": "variable", "id": "use_2d", "value_type": "boolean", "initial": "true" },
              {
                "type": "event",
                "id": "show_banner",
                "kind": "text",
                "text": "A painted tapestry covers the wall.",
                "picture": "gb-art:evt_pic"
              },
              {
                "type": "event",
                "id": "disable_2d",
                "kind": "set",
                "variable": "use_2d",
                "value": "false"
              },
              {
                "type": "event",
                "id": "go_3d",
                "kind": "teleport",
                "area": "dungeon_3d",
                "entry": "in"
              },
              {
                "type": "area",
                "id": "dungeon_2d",
                "name": "2D View Hall",
                "wall_set": "gb-art:walls",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "view_2d": {
                  "when": "campaign.var.use_2d",
                  "cells": [
                    {
                      "at": [0, 0],
                      "views": {
                        "north": "gb-art:c0_n",
                        "east": "gb-art:c0_e",
                        "south": "gb-art:c0_s",
                        "west": "gb-art:c0_w"
                      }
                    },
                    {
                      "at": [1, 0],
                      "views": {
                        "north": "gb-art:c1_n",
                        "east": "gb-art:c1_e",
                        "south": "gb-art:c1_s",
                        "west": "gb-art:anim_view"
                      }
                    }
                  ]
                },
                "cells": [
                  { "at": [1, 0], "event": "show_banner", "interact": true, "label": "Inspect" }
                ],
                "entries": { "in": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "area",
                "id": "dungeon_3d",
                "name": "3D Hall",
                "wall_set": "gb-art:walls",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "in": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "gb",
                "name": "Gold Box 2D View",
                "start": { "area": "dungeon_2d", "entry": "in" },
                "party": { "min": 0, "max": 0 },
                "actions": [
                  { "id": "toggle3d", "label": "Toggle 3D", "event": "disable_2d" },
                  { "id": "leave2d", "label": "Leave", "event": "go_3d" }
                ]
              }
            ]
            """);

        ModuleSet validated = ModuleLoader.Load(campDir, [scratch.Root, ModulesRoot]);
        Assert.Empty(validated.Diagnostics);

        List<string> rpaks = PackModules(scratch.Root, [Path.Combine(ModulesRoot, "classic"), artDir, campDir]);
        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = Path.Combine(scratch.Root, "persistence") });
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => rpaks.Select(p => ProductContentBundle.OpenContainer(engine.Content, p)).ToList());
            GameSession session = new(library);
            session.Refresh();
            using SceneView scene = new(engine, library);
            using UiImages uiImages = new(engine, library);

            CampaignChoice choice = Assert.Single(session.Campaigns, c => c.Id == "gb-camp");
            RunUi(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = choice.Bundle, seed = "7" }));
            RunUi(session, engine, """{ "action": "begin" }""");

            HashSet<string> seenAssets = [];
            void CheckView(string expectedId)
            {
                scene.Show(session);
                Assert.True(scene.IsRenderingView2D);
                Assert.Equal(expectedId, scene.ActiveView2D?.Asset.QualifiedId);
                seenAssets.Add(expectedId);
                // Only UI layer backdrop is emitted (3D scene mesh suppressed)
                Assert.All(scene.PublishedAppearances, f => Assert.Equal(RenderLayer.Ui, f.Layer));
            }

            // Cell (0,0) across all 4 facings
            CheckView("gb-art:c0_n");
            session.Execute(engine, "right");
            CheckView("gb-art:c0_e");
            session.Execute(engine, "right");
            CheckView("gb-art:c0_s");
            session.Execute(engine, "right");
            CheckView("gb-art:c0_w");

            // Edge-wall collision still works: west is blocked by outer wall
            session.Execute(engine, "forward");
            Assert.Equal((0, 0), (session.Runner!.State.X, session.Runner.State.Y));

            // Turn east and move into (1,0), check all 4 facings there
            session.Execute(engine, "right"); // north
            session.Execute(engine, "right"); // east
            session.Execute(engine, "forward");
            Assert.Equal((1, 0), (session.Runner.State.X, session.Runner.State.Y));
            CheckView("gb-art:c1_e");
            session.Execute(engine, "right");
            CheckView("gb-art:c1_s");
            session.Execute(engine, "right");
            CheckView("gb-art:anim_view"); // Animated sheet view!
            Assert.Equal(0, scene.ActivePictureFrame);
            scene.Advance(1, 1, 0.10, 0.10);
            scene.Tick();
            Assert.Equal(1, scene.ActivePictureFrame); // Honored #12131 timing!
            session.Execute(engine, "right");
            CheckView("gb-art:c1_n");

            Assert.Equal(8, seenAssets.Count);

            // Event picture overrides view_2d
            session.Execute(engine, "interact");
            scene.Show(session);
            JsonObject overrideProj = SessionProjection.Build(session, uiImages.Url);
            Assert.True(overrideProj["view2d"]!["overridden"]!.GetValue<bool>());
            Assert.NotNull(overrideProj["picture"]);

            // Clearing the provider (when -> false) restores normal 3D scene rendering
            session.Execute(engine, "act toggle3d");
            scene.Show(session);
            Assert.False(scene.IsRenderingView2D);
            Assert.Contains(scene.PublishedAppearances, f => f.Layer == RenderLayer.Scene);

            // Re-enabling and exiting to another area also restores 3D rendering
            session.Runner.State.Variables["use_2d"] = Value.Of(true);
            scene.Show(session);
            Assert.True(scene.IsRenderingView2D);
            session.Execute(engine, "act leave2d");
            scene.Show(session);
            Assert.False(scene.IsRenderingView2D);
            Assert.Contains(scene.PublishedAppearances, f => f.Layer == RenderLayer.Scene);
        });
    }

    [Fact]
    public void AreaView2D_Suppresses_3D_Formation_Figures_During_Camera_Glide_And_Restores_When_Cleared()
    {
        using TempModules scratch = new();
        string artDir = scratch.Module("gb-glide-art", "assets");
        byte[] png = MakeSolidRgbaPng(64, 64);
        foreach (string name in new[] { "c0_n", "c0_e", "c0_s", "c0_w", "walls" })
        {
            File.WriteAllBytes(Path.Combine(artDir, $"{name}.png"), png);
        }

        scratch.Write("gb-glide-art/assets.json", """
            [
              { "type": "asset", "id": "c0_n", "media": "image", "file": "c0_n.png" },
              { "type": "asset", "id": "c0_e", "media": "image", "file": "c0_e.png" },
              { "type": "asset", "id": "c0_s", "media": "image", "file": "c0_s.png" },
              { "type": "asset", "id": "c0_w", "media": "image", "file": "c0_w.png" },
              {
                "type": "asset",
                "id": "walls",
                "media": "image",
                "file": "walls.png",
                "regions": { "wall": [0, 0, 32, 32], "door": [32, 0, 32, 32] }
              }
            ]
            """);

        string campDir = scratch.Module("gb-glide-camp", "campaign", requires: $"{TempModules.Require("classic", "*")}, {TempModules.Require("gb-glide-art", "*")}");
        scratch.Write("gb-glide-camp/campaign.json", """
            [
              { "type": "variable", "id": "use_2d", "value_type": "boolean", "initial": "true" },
              {
                "type": "formation",
                "id": "frontline",
                "name": "Frontline",
                "positions": [
                  { "at": [0, 0], "label": "front" },
                  { "at": [0, 1], "label": "rear" }
                ],
                "first_person": { "view_from": [0, 1], "distance": 0.36, "spread": 0.22, "scale": 0.5 }
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Hero",
                "race": "classic:human",
                "stats": { "str": 14, "dex": 12, "con": 12, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 12, "max": 12 } } }
              },
              {
                "type": "event",
                "id": "disable_2d",
                "kind": "set",
                "variable": "use_2d",
                "value": "false"
              },
              {
                "type": "area",
                "id": "hall_2d",
                "name": "2D Formation Hall",
                "wall_set": "gb-glide-art:walls",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "view_2d": {
                  "when": "campaign.var.use_2d",
                  "cells": [
                    {
                      "at": [0, 0],
                      "views": {
                        "north": "gb-glide-art:c0_n",
                        "east": "gb-glide-art:c0_e",
                        "south": "gb-glide-art:c0_s",
                        "west": "gb-glide-art:c0_w"
                      }
                    }
                  ]
                },
                "entries": { "in": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "gb_glide",
                "name": "2D Formation Glide Test",
                "start": { "area": "hall_2d", "entry": "in" },
                "formation": "frontline",
                "starting_party": ["hero"],
                "party": { "min": 1, "max": 2 },
                "actions": [
                  { "id": "toggle3d", "label": "Toggle 3D", "event": "disable_2d" }
                ]
              }
            ]
            """);

        ModuleSet validated = ModuleLoader.Load(campDir, [scratch.Root, ModulesRoot]);
        Assert.Empty(validated.Diagnostics);

        List<string> rpaks = PackModules(scratch.Root, [Path.Combine(ModulesRoot, "classic"), artDir, campDir]);
        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = Path.Combine(scratch.Root, "persistence") });
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => rpaks.Select(p => ProductContentBundle.OpenContainer(engine.Content, p)).ToList());
            GameSession session = new(library);
            session.Refresh();
            using SceneView scene = new(engine, library);

            CampaignChoice choice = Assert.Single(session.Campaigns, c => c.Id == "gb-glide-camp");
            RunUi(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = choice.Bundle, seed = "3" }));
            RunUi(session, engine, """{ "action": "begin" }""");

            // Initial Show in 2D mode: UI-only, no formation figure created.
            string heroId = Assert.Single(session.Runner!.State.Party).Id;
            scene.Advance(0, 1, 1.0 / 60.0, 1.0 / 60.0);
            scene.Show(session);
            Assert.True(scene.IsRenderingView2D);
            Assert.Null(scene.FormationFigureOf(heroId));
            Assert.All(scene.PublishedAppearances, f => Assert.Equal(RenderLayer.Ui, f.Layer));

            // Turn right to trigger a first-person camera glide, Show, then advance world time mid-glide and Tick.
            session.Execute(engine, "right");
            scene.Advance(1, 1, 1.0 / 60.0, 1.0 / 60.0);
            scene.Show(session);
            Assert.True(scene.IsRenderingView2D);
            Assert.Null(scene.FormationFigureOf(heroId));

            for (ulong step = 2; step <= 8; step++)
            {
                scene.Advance(step, 1, 0.03, 0.03);
                scene.Tick();
                Assert.True(scene.IsRenderingView2D);
                Assert.Null(scene.FormationFigureOf(heroId));
                Assert.All(scene.PublishedAppearances, f => Assert.Equal(RenderLayer.Ui, f.Layer));
            }

            // Clearing the 2D provider restores 3D scene rendering AND the front-rank formation figure.
            session.Execute(engine, "act toggle3d");
            scene.Advance(9, 1, 1.0 / 60.0, 1.0 / 60.0);
            scene.Show(session);
            Assert.False(scene.IsRenderingView2D);
            IFigure restored = Assert.IsAssignableFrom<IFigure>(scene.FormationFigureOf(heroId));
            Assert.Contains(scene.PublishedAppearances, f => f.Layer == RenderLayer.Scene && restored.Objects.Contains(f.ObjectId));
        });
    }

    // =========================================================================
    // #12159 Studio #2 — Animated world prop billboards
    // =========================================================================

    [Fact]
    public void WorldPropBillboard_Plays_Animated_Sheet_OneShot_LoopFrom_And_Static_Fallback()
    {
        using TempModules scratch = new();
        string artDir = scratch.Module("prop-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "torch.png"), MakeSolidRgbaPng(128, 32));
        File.WriteAllBytes(Path.Combine(artDir, "pillar.png"), MakeSolidRgbaPng(32, 32));
        scratch.Write("prop-art/assets.json", """
            [
              {
                "type": "asset",
                "id": "torch_prop",
                "media": "sheet",
                "file": "torch.png",
                "frame_size": [32, 32],
                "faces": "right",
                "anchor": [16, 31],
                "height": 0.75,
                "animations": {
                  "burn": {
                    "frames": [0, 1, 2, 3],
                    "frame_delays_ms": [100, 50, 100, 200],
                    "loop": true,
                    "loop_from": 1
                  },
                  "ignite": {
                    "frames": [0, 2, 3],
                    "frame_delays_ms": [80, 80, 80],
                    "loop": false
                  }
                }
              },
              {
                "type": "asset",
                "id": "static_pillar",
                "media": "sheet",
                "file": "pillar.png",
                "frame_size": [32, 32],
                "faces": "right",
                "height": 0.9
              }
            ]
            """);

        string campDir = scratch.Module("prop-camp", "campaign", requires: $"{TempModules.Require("classic", "*")}, {TempModules.Require("prop-art", "*")}");
        scratch.Write("prop-camp/campaign.json", """
            [
              {
                "type": "area",
                "id": "shrine",
                "name": "Shrine",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+--+--+--+"
                ],
                "cells": [
                  { "at": [1, 0], "prop": { "sprite": "prop-art:torch_prop" } },
                  { "at": [2, 0], "prop": { "sprite": "prop-art:static_pillar" } }
                ],
                "objects": [
                  {
                    "id": "brazier",
                    "name": "Brazier",
                    "at": [1, 0],
                    "sprite": "prop-art:torch_prop",
                    "animation": "ignite",
                    "loop": false
                  }
                ],
                "entries": { "in": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "props",
                "name": "Animated Props Test",
                "start": { "area": "shrine", "entry": "in" },
                "party": { "min": 0, "max": 0 }
              }
            ]
            """);

        ModuleSet validated = ModuleLoader.Load(campDir, [scratch.Root, ModulesRoot]);
        Assert.Empty(validated.Diagnostics);

        List<string> rpaks = PackModules(scratch.Root, [Path.Combine(ModulesRoot, "classic"), artDir, campDir]);
        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = Path.Combine(scratch.Root, "persistence") });
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => rpaks.Select(p => ProductContentBundle.OpenContainer(engine.Content, p)).ToList());
            GameSession session = new(library);
            session.Refresh();
            CampaignChoice choice = Assert.Single(session.Campaigns, c => c.Id == "prop-camp");
            using (SceneView scene = new(engine, library))
            {
                RunUi(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = choice.Bundle, seed = "5" }));
                RunUi(session, engine, """{ "action": "begin" }""");
                scene.Show(session);

                Assert.Equal(3, scene.PropFigures.Count);
                IFigure torchCellProp = scene.PropFigures[0];
                IFigure staticPillar = scene.PropFigures[1];
                IFigure brazierObject = scene.PropFigures[2];

                // Cell prop defaulted to first declared animation "burn" (no "idle" declared!)
                Assert.Equal("burn", torchCellProp.ActiveAnimation);
                Assert.Equal(0, torchCellProp.CurrentFrame);

                // Static sheet falls back cleanly to frame 0
                Assert.Null(staticPillar.ActiveAnimation);
                Assert.Equal(0, staticPillar.CurrentFrame);

                // Area object explicitly plays one-shot "ignite"
                Assert.Equal("ignite", brazierObject.ActiveAnimation);
                Assert.Equal(0, brazierObject.CurrentFrame);

                // Advance world time deterministically
                scene.Advance(1, 1, 0.100, 0.100);
                scene.Tick();
                Assert.Equal(1, torchCellProp.CurrentFrame); // 100ms -> frame 1
                Assert.Equal(2, brazierObject.CurrentFrame); // 100ms -> frames[1] == 2

                scene.Advance(2, 1, 0.350, 0.350);
                scene.Tick();
                // torch total 450ms -> loops from frame index 1 (frame 1)!
                Assert.Equal(1, torchCellProp.CurrentFrame);
                // brazier total 450ms >= 240ms -> one-shot completed and holding last frame 3!
                Assert.Equal(3, brazierObject.CurrentFrame);
                Assert.True(brazierObject.IsAnimationComplete);
                Assert.Equal(0, staticPillar.CurrentFrame);

                // Save while props have progressed 450ms
                session.Save(engine, "prop-slot");
                Assert.Null(session.LastRefusal);
            }

            // Save & load preserves prop animation progress in a fresh scene across the next frame boundary (R12159-1)
            string savedJson = SaveFile.ToJson(session.Runner!.State, session.Set!);
            List<ModuleDiagnostic> saveProblems = [];
            CampaignState? restored = SaveFile.Read(System.Text.Encoding.UTF8.GetBytes(savedJson), "prop-save.json", session.Set!, saveProblems);
            Assert.Empty(saveProblems);
            Assert.NotNull(restored);

            GameSession reloadedSession = new(library);
            reloadedSession.Refresh();
            RunUi(reloadedSession, engine, JsonSerializer.Serialize(new { action = "open", campaign = choice.Bundle, seed = "5" }));
            RunUi(reloadedSession, engine, """{ "action": "load", "slot": "prop-slot" }""");
            Assert.Null(reloadedSession.LastRefusal);
            Assert.Equal(Screen.Play, reloadedSession.Screen);
            using SceneView freshScene = new(engine, library);
            freshScene.Show(reloadedSession);

            Assert.NotEmpty(session.Runner!.State.Features.PropAnimationElapsedMs);
            Assert.NotEmpty(restored.Features.PropAnimationElapsedMs);
            Assert.NotEmpty(reloadedSession.Runner!.State.Features.PropAnimationElapsedMs);
            Assert.Equal(3, freshScene.PropFigures.Count);
            IFigure freshTorch = freshScene.PropFigures[0];
            IFigure freshStatic = freshScene.PropFigures[1];
            IFigure freshBrazier = freshScene.PropFigures[2];
            Assert.Equal(1, freshTorch.CurrentFrame);
            Assert.Equal(3, freshBrazier.CurrentFrame);
            Assert.True(freshBrazier.IsAnimationComplete);
            Assert.Equal(0, freshStatic.CurrentFrame);

            // Advance 50 ms across the next frame boundary (450 ms -> 500 ms): burn moves 1 -> 2, ignite stays at 3!
            freshScene.Advance(1, 1, 0.050, 0.050);
            freshScene.Tick();
            Assert.Equal(2, freshTorch.CurrentFrame);
            Assert.Equal(3, freshBrazier.CurrentFrame);
            Assert.True(freshBrazier.IsAnimationComplete);
        });
    }

    // =========================================================================
    // #12159 Studio #3 — Multi-frame combat character/monster sprite sequences
    // =========================================================================

    [Fact]
    public void CombatScene_Plays_Figure_Sprite_Sequences_Idle_Attack_Cast_Hurt_Death_NonBlocking()
    {
        using TempModules scratch = new();
        string artDir = scratch.Module("cbt-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "sheet.png"), MakeSolidRgbaPng(160, 32));
        scratch.Write("cbt-art/assets.json", """
            [
              {
                "type": "asset",
                "id": "fighter_sheet",
                "media": "sheet",
                "file": "sheet.png",
                "frame_size": [32, 32],
                "faces": "right",
                "height": 0.9,
                "animations": {
                  "idle": { "frames": [0, 1], "fps": 4 }
                }
              },
              {
                "type": "asset",
                "id": "slime_sheet",
                "media": "sheet",
                "file": "sheet.png",
                "frame_size": [32, 32],
                "faces": "left",
                "height": 0.7
              }
            ]
            """);

        string campDir = scratch.Module("cbt-camp", "campaign", requires: $"{TempModules.Require("classic", "*")}, {TempModules.Require("cbt-art", "*")}");
        scratch.Write("cbt-camp/campaign.json", """
            [
              {
                "type": "figure",
                "id": "hero_fig",
                "class": "classic:fighter",
                "sprite": "cbt-art:fighter_sheet",
                "animations": {
                  "idle": { "frames": [0, 1], "frame_delays_ms": [120, 120], "loop": true },
                  "attack": { "frames": [2, 3], "frame_delays_ms": [80, 80], "loop": false },
                  "cast": { "frames": [3, 4], "frame_delays_ms": [90, 90], "loop": false },
                  "hurt": { "frames": [4], "fps": 4, "loop": false },
                  "death": { "frames": [4, 0], "frame_delays_ms": [100, 100], "loop": false }
                }
              },
              {
                "type": "figure",
                "id": "rat_fig",
                "character": "classic:giant_rat",
                "sprite": "cbt-art:slime_sheet",
                "animations": {
                  "idle": { "frames": [0, 1], "fps": 4 },
                  "hurt": { "frames": [2], "fps": 6, "loop": false },
                  "death": { "frames": [3, 4], "frame_delays_ms": [100, 100], "loop": false }
                }
              },
              {
                "type": "area",
                "id": "arena",
                "name": "Arena",
                "map": [ "+--+", "|  |", "+--+" ],
                "entries": { "in": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "cbt",
                "name": "Combat Sprite Test",
                "start": { "area": "arena", "entry": "in" },
                "party": { "min": 0, "max": 0 }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root, ModulesRoot]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition fighterClass = rules.Find(DefinitionTypes.Class, "classic:fighter", out _)!;
        Definition ratDef = rules.Find(DefinitionTypes.Character, "classic:giant_rat", out _)!;
        Assert.True(rules.FigureAnimations.ContainsKey(fighterClass));
        Assert.True(rules.FigureAnimations.ContainsKey(ratDef));

        List<string> rpaks = PackModules(scratch.Root, [Path.Combine(ModulesRoot, "classic"), artDir, campDir]);
        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = Path.Combine(scratch.Root, "persistence") });
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => rpaks.Select(p => ProductContentBundle.OpenContainer(engine.Content, p)).ToList());
            library.Present();
            ModuleSet libSet = library.Load(library.NewestBundleOf("cbt-camp")!, []);
            Assert.Empty(libSet.Diagnostics);
            RuleSet libRules = libSet.Rules!;
            Definition libFighterClass = libRules.Find(DefinitionTypes.Class, "classic:fighter", out _)!;
            Definition libRatDef = libRules.Find(DefinitionTypes.Character, "classic:giant_rat", out _)!;
            using SceneArt art = new(engine, library);
            SceneIds ids = new();
            SceneServices services = new(engine, ids, art);
            using SceneRenderers renderers = GameRenderers.BuiltIn().Open(services);
            using Material plain = engine.Graphics.CreateMaterial(new MaterialRequest(new Color(0.25f, 0.25f, 0.25f, 1), default, 0.9f, new Color(1, 1, 1, 1), Vector3.Zero, 0, false));
            using CombatScene combatScene = new(engine.Graphics, ids, plain, renderers);

            Definition fighterSheet = libRules.Find(DefinitionTypes.Asset, "cbt-art:fighter_sheet", out _)!;
            Definition slimeSheet = libRules.Find(DefinitionTypes.Asset, "cbt-art:slime_sheet", out _)!;
            Definition magicMissile = libRules.OfType(DefinitionTypes.Spell).First();
            Definition hpTrack = libRules.OfType(DefinitionTypes.Track).First();

            CombatLook? LookFor(string id) => id switch
            {
                "hero" => new CombatLook(libRules, libSet, fighterSheet, new Dictionary<string, int>(), AnimationOverrides: libRules.FigureAnimations[libFighterClass]),
                "rat" => new CombatLook(libRules, libSet, slimeSheet, new Dictionary<string, int>(), AnimationOverrides: libRules.FigureAnimations[libRatDef]),
                _ => null,
            };

            CombatantObservation heroAlive = new(
                "hero",
                "Hero",
                0,
                CombatControlMode.Manual,
                false,
                false,
                0m,
                new Cell(1, 2),
                new Dictionary<string, int>(),
                new Dictionary<string, decimal?> { ["hp"] = 10m });
            CombatantObservation ratAlive = new(
                "rat",
                "Giant Rat",
                1,
                CombatControlMode.Automatic,
                false,
                false,
                0m,
                new Cell(4, 2),
                new Dictionary<string, int>(),
                new Dictionary<string, decimal?> { ["hp"] = 6m },
                DefinitionId: "classic:giant_rat");

            List<AppearanceFact> facts = [];
            PlaybackFrames frames = new(engine.Graphics);

            // 1. Idle plays at start
            CombatObservation startObs = new(CombatPhase.AwaitingAction, 1, "hero", null, null, null, [], [heroAlive, ratAlive]);
            combatScene.Show("fight-1", "tactical", startObs, LookFor, _ => null, null, null, null, null, facts);
            Assert.Equal("idle", combatScene.ActiveAnimationOf("hero"));
            Assert.Equal("idle", combatScene.ActiveAnimationOf("rat"));
            Assert.Equal(0, combatScene.ActiveFrameOf("hero"));

            frames.SetDelta(0.120);
            combatScene.Tick(frames, 0.120f);
            Assert.Equal(1, combatScene.ActiveFrameOf("hero"));

            // 2. Melee attack -> hero plays "attack", damaged rat plays "hurt"
            CombatFact[] meleeFacts =
            [
                new ActionFact("Hero", "attack", "Giant Rat") { SubjectIds = ["hero"], TargetIds = ["rat"] },
                new DamageFact("Giant Rat", hpTrack, 3m, 3m, "slashing") { SubjectIds = ["rat"] },
            ];
            CombatObservation meleeObs = new(
                CombatPhase.AwaitingAction,
                1,
                "hero",
                null,
                null,
                null,
                meleeFacts,
                [heroAlive, ratAlive with { Tracks = new Dictionary<string, decimal?> { ["hp"] = 3m } }]);
            facts.Clear();
            combatScene.Show("fight-1", "tactical", meleeObs, LookFor, _ => null, null, null, null, null, facts);
            Assert.Equal("attack", combatScene.ActiveAnimationOf("hero"));
            Assert.Equal("hurt", combatScene.ActiveAnimationOf("rat"));
            Assert.Equal(2, combatScene.ActiveFrameOf("hero"));
            Assert.Equal(2, combatScene.ActiveFrameOf("rat"));

            // 3. Spell cast -> hero plays "cast"
            CombatFact[] castFacts =
            [
                .. meleeFacts,
                new ActionFact("Hero", "cast", "Giant Rat", SpellDefinition: magicMissile) { SubjectIds = ["hero"], TargetIds = ["rat"] },
                new DamageFact("Giant Rat", hpTrack, 3m, 0m, "force") { SubjectIds = ["rat"] },
            ];
            CombatObservation killObs = new(
                CombatPhase.Ended,
                1,
                null,
                null,
                0,
                null,
                castFacts,
                [heroAlive, ratAlive with { Tracks = new Dictionary<string, decimal?> { ["hp"] = 0m }, Defeated = true }]);
            facts.Clear();
            combatScene.Show("fight-1", "tactical", killObs, LookFor, _ => null, null, null, null, null, facts);
            Assert.Equal("cast", combatScene.ActiveAnimationOf("hero"));
            Assert.Equal("death", combatScene.ActiveAnimationOf("rat"));
            Assert.Equal(3, combatScene.ActiveFrameOf("rat"));
            Assert.True(combatScene.IsCombatantVisible("rat"));

            // Step death animation to completion: holds final death frame 4
            frames.SetDelta(0.100);
            combatScene.Tick(frames, 0.100f);
            Assert.Equal(4, combatScene.ActiveFrameOf("rat"));
        });
    }

    [Fact]
    public void CombatScene_StaticIdleFallback_And_QueuedChoreographyResetsEarlierParticipants()
    {
        using TempModules scratch = new();
        string artDir = scratch.Module("cbt-choreo-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "sheet.png"), MakeSolidRgbaPng(160, 32));
        scratch.Write("cbt-choreo-art/assets.json", """
            [
              {
                "type": "asset",
                "id": "static_sheet",
                "media": "sheet",
                "file": "sheet.png",
                "frame_size": [32, 32],
                "faces": "right",
                "height": 0.9
              }
            ]
            """);

        string campDir = scratch.Module("cbt-choreo-camp", "campaign", requires: $"{TempModules.Require("classic", "*")}, {TempModules.Require("cbt-choreo-art", "*")}");
        scratch.Write("cbt-choreo-camp/campaign.json", """
            [
              {
                "type": "figure",
                "id": "no_idle_fig",
                "class": "classic:fighter",
                "sprite": "cbt-choreo-art:static_sheet",
                "animations": {
                  "death": { "frames": [3, 4], "frame_delays_ms": [100, 100], "loop": false },
                  "attack": { "frames": [1, 2], "frame_delays_ms": [80, 80], "loop": false }
                }
              },
              {
                "type": "figure",
                "id": "full_fig",
                "character": "classic:giant_rat",
                "sprite": "cbt-choreo-art:static_sheet",
                "animations": {
                  "idle": { "frames": [0], "fps": 4, "loop": true },
                  "attack": { "frames": [1, 2], "frame_delays_ms": [80, 80], "loop": true },
                  "hurt": { "frames": [3], "fps": 4, "loop": true },
                  "death": { "frames": [4], "fps": 4, "loop": false }
                }
              },
              {
                "type": "area",
                "id": "arena",
                "name": "Arena",
                "map": [ "+--+", "|  |", "+--+" ],
                "entries": { "in": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "cbt_choreo",
                "name": "Combat Choreography Test",
                "start": { "area": "arena", "entry": "in" },
                "party": { "min": 0, "max": 0 }
              }
            ]
            """);

        ModuleSet validated = ModuleLoader.Load(campDir, [scratch.Root, ModulesRoot]);
        Assert.Empty(validated.Diagnostics);
        List<string> rpaks = PackModules(scratch.Root, [Path.Combine(ModulesRoot, "classic"), artDir, campDir]);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => rpaks.Select(p => ProductContentBundle.OpenContainer(engine.Content, p)).ToList());
            library.Present();
            ModuleSet libSet = library.Load(library.NewestBundleOf("cbt-choreo-camp")!, []);
            RuleSet libRules = libSet.Rules!;
            Definition fighterClass = libRules.Find(DefinitionTypes.Class, "classic:fighter", out _)!;
            Definition ratDef = libRules.Find(DefinitionTypes.Character, "classic:giant_rat", out _)!;
            Definition sheet = libRules.Find(DefinitionTypes.Asset, "cbt-choreo-art:static_sheet", out _)!;
            Definition hpTrack = libRules.OfType(DefinitionTypes.Track).First();

            SceneIds ids = new();
            using SceneArt art = new(engine, library);
            SceneServices services = new(engine, ids, art);
            using SceneRenderers renderers = GameRenderers.BuiltIn().Open(services);
            using EnvironmentalFx envFx = new(engine, ids);
            AttachmentHost attHost = new(engine, library, envFx, art.TextureFor);
            using CombatChoreography choreography = new(engine, ids, envFx, art.TextureFor);
            using Material plain = engine.Graphics.CreateMaterial(new MaterialRequest(new Color(0.25f, 0.25f, 0.25f, 1), default, 0.9f, new Color(1, 1, 1, 1), Vector3.Zero, 0, false));
            using CombatScene combatScene = new(engine.Graphics, ids, plain, renderers, attHost, choreography);

            CombatLook? LookFor(string id) => id switch
            {
                "hero1" => new CombatLook(libRules, libSet, sheet, new Dictionary<string, int>(), AnimationOverrides: libRules.FigureAnimations[fighterClass]),
                "hero2" => new CombatLook(libRules, libSet, sheet, new Dictionary<string, int>(), AnimationOverrides: libRules.FigureAnimations[ratDef]),
                "rat1" => new CombatLook(libRules, libSet, sheet, new Dictionary<string, int>(), AnimationOverrides: libRules.FigureAnimations[ratDef]),
                "rat2" => new CombatLook(libRules, libSet, sheet, new Dictionary<string, int>(), AnimationOverrides: libRules.FigureAnimations[ratDef]),
                _ => null,
            };

            CombatantObservation Make(string id, string name, int side, int x, int hp, bool defeated = false) => new(
                id,
                name,
                side,
                side == 0 ? CombatControlMode.Manual : CombatControlMode.Automatic,
                defeated,
                false,
                0m,
                new Cell(x, 2),
                new Dictionary<string, int>(),
                new Dictionary<string, decimal?> { ["hp"] = hp });

            List<AppearanceFact> facts = [];
            PlaybackFrames frames = new(engine.Graphics);

            // R12159-4: hero1 has ONLY death + attack (no idle clip) -> must rest on static frame 0 at start, NOT play death!
            CombatObservation startObs = new(CombatPhase.AwaitingAction, 1, "hero1", null, null, null, [],
                [Make("hero1", "Hero 1", 0, 1, 10), Make("hero2", "Hero 2", 0, 1, 10), Make("rat1", "Rat 1", 1, 4, 10), Make("rat2", "Rat 2", 1, 4, 10)]);
            combatScene.Show("fight-choreo", "tactical", startObs, LookFor, _ => null, null, null, null, null, facts, rules: libRules, set: libSet);
            Assert.Null(combatScene.ActiveAnimationOf("hero1"));
            Assert.Equal(0, combatScene.ActiveFrameOf("hero1"));
            Assert.Equal("idle", combatScene.ActiveAnimationOf("hero2"));
            Assert.Equal("idle", combatScene.ActiveAnimationOf("rat1"));
            Assert.Equal("idle", combatScene.ActiveAnimationOf("rat2"));

            // R12159-5: Two distinct actors act in succession before playback catches up (Beat 1: hero1 -> rat1, Beat 2 queued: hero2 -> rat2, defeating rat2).
            CombatFact[] twoActions =
            [
                new ActionFact("Hero 1", "attack", "Rat 1") { SubjectIds = ["hero1"], TargetIds = ["rat1"] },
                new DamageFact("Rat 1", hpTrack, 3m, 7m, "slashing") { SubjectIds = ["rat1"] },
                new ActionFact("Hero 2", "attack", "Rat 2") { SubjectIds = ["hero2"], TargetIds = ["rat2"] },
                new DamageFact("Rat 2", hpTrack, 10m, 0m, "slashing") { SubjectIds = ["rat2"] },
            ];
            CombatObservation queuedObs = new(CombatPhase.AwaitingAction, 1, "hero1", null, null, null, twoActions,
                [Make("hero1", "Hero 1", 0, 1, 10), Make("hero2", "Hero 2", 0, 1, 10), Make("rat1", "Rat 1", 1, 4, 7), Make("rat2", "Rat 2", 1, 4, 0, defeated: true)]);
            facts.Clear();
            combatScene.Show("fight-choreo", "tactical", queuedObs, LookFor, _ => null, null, null, null, null, facts, rules: libRules, set: libSet);

            // First tick starts Beat 1 from the choreography queue: hero1 attacks, rat1 plays hurt, defeated rat2 stays in death.
            frames.SetDelta(0.016);
            combatScene.Tick(frames, 0.016f);
            Assert.Equal("attack", combatScene.ActiveAnimationOf("hero1"));
            Assert.Equal("hurt", combatScene.ActiveAnimationOf("rat1"));
            Assert.Equal("death", combatScene.ActiveAnimationOf("rat2"));

            // Tick through Beat 1 until Beat 2 begins (hero2 starts attacking).
            bool sawBeat2 = false;
            for (int step = 0; step < 30; step++)
            {
                frames.SetDelta(0.100);
                combatScene.Tick(frames, 0.100f);
                if (combatScene.ActiveAnimationOf("hero2") == "attack")
                {
                    sawBeat2 = true;
                    // Beat 1's participants MUST already be reset (hero1 -> static idle null/frame 0, rat1 -> idle)!
                    Assert.Null(combatScene.ActiveAnimationOf("hero1"));
                    Assert.Equal(0, combatScene.ActiveFrameOf("hero1"));
                    Assert.Equal("idle", combatScene.ActiveAnimationOf("rat1"));
                    break;
                }
            }

            Assert.True(sawBeat2, "Queued second beat should start after Beat 1 finishes.");

            // Tick through Beat 2 to completion: hero2 returns to idle, defeated rat2 stays in death!
            for (int step = 0; step < 30; step++)
            {
                frames.SetDelta(0.100);
                combatScene.Tick(frames, 0.100f);
            }

            Assert.Null(combatScene.ActiveAnimationOf("hero1"));
            Assert.Equal(0, combatScene.ActiveFrameOf("hero1"));
            Assert.Equal("idle", combatScene.ActiveAnimationOf("hero2"));
            Assert.Equal("idle", combatScene.ActiveAnimationOf("rat1"));
            Assert.Equal("death", combatScene.ActiveAnimationOf("rat2"));
        });
    }

    // =========================================================================
    // #12159 Studio #4 — Multi-beat cutscene vignette & scene beats stepping/skip
    // =========================================================================

    [Fact]
    public void Cutscene_MultiBeat_Vignette_And_Scene_Beats_Step_And_Skip_Deterministically()
    {
        using TempModules scratch = new();
        string artDir = scratch.Module("cut-art", "assets");
        byte[] png = MakeSolidRgbaPng(64, 64);
        File.WriteAllBytes(Path.Combine(artDir, "b1.png"), png);
        File.WriteAllBytes(Path.Combine(artDir, "b2.png"), png);
        File.WriteAllBytes(Path.Combine(artDir, "b3.png"), png);
        File.WriteAllBytes(Path.Combine(artDir, "chime.wav"), MinimalWav());
        scratch.Write("cut-art/assets.json", """
            [
              { "type": "asset", "id": "b1", "media": "image", "file": "b1.png" },
              { "type": "asset", "id": "b2", "media": "image", "file": "b2.png" },
              { "type": "asset", "id": "b3", "media": "image", "file": "b3.png" },
              { "type": "asset", "id": "chime", "media": "audio", "file": "chime.wav" },
              {
                "type": "vignette",
                "id": "intro_seq",
                "name": "Intro Sequence",
                "skippable": true,
                "beats": [
                  { "picture": "b1", "duration": 2.0, "transition": "fade", "speaker": "Narrator", "text": "Long ago...", "voice": "chime" },
                  { "picture": "b2", "duration": 1.5, "transition": "cut", "speaker": "King", "text": "The tower fell." },
                  { "layers": [{ "asset": "b3", "depth": 0.5 }], "duration": 2.0, "text": "Now your quest begins." }
                ]
              }
            ]
            """);

        string campDir = scratch.Module("cut-camp", "campaign", requires: $"{TempModules.Require("classic", "*")}, {TempModules.Require("cut-art", "*")}");
        scratch.Write("cut-camp/campaign.json", """
            [
              { "type": "variable", "id": "intro_done", "value_type": "boolean", "initial": "false" },
              {
                "type": "scene",
                "id": "town_intro",
                "start": "opening",
                "nodes": {
                  "opening": {
                    "skippable": true,
                    "beats": [
                      { "picture": "cut-art:b1", "speaker": "Herald", "say": "Beat one of the town intro.", "voice": "cut-art:chime", "duration": 3.0 },
                      { "picture": "cut-art:b2", "speaker": "Herald", "say": "Beat two shows the market.", "transition": "cut", "duration": 2.5 },
                      { "picture": "cut-art:b3", "say": "Beat three concludes the arrival." }
                    ],
                    "set": { "intro_done": "true" },
                    "goto": "done"
                  },
                  "done": {
                    "say": "You stand in the town square."
                  }
                }
              },
              {
                "type": "area",
                "id": "town",
                "name": "Town",
                "map": [ "+--+", "|  |", "+--+" ],
                "entries": { "in": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "cut",
                "name": "Cutscene Test",
                "start": { "area": "town", "entry": "in" },
                "intro": "town_intro",
                "party": { "min": 0, "max": 0 }
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(campDir, [scratch.Root, ModulesRoot]);
        Assert.Empty(loaded.Diagnostics);
        RuleSet rules = loaded.Rules!;

        // 1. Multi-beat vignette headless sequence stepping + skip + fallback still
        Definition vigDef = rules.Find(DefinitionTypes.Vignette, "cut-art:intro_seq", out _)!;
        Assert.Equal("cut-art:b1", rules.PictureStill(vigDef)?.QualifiedId);

        VignetteSequence seq = VignetteSequence.Create(rules, vigDef);
        Assert.Equal(3, seq.BeatCount);
        Assert.Equal(0, seq.BeatIndex);
        Assert.Equal("Long ago...", seq.CurrentBeat.Text);
        Assert.Equal("Narrator", seq.CurrentBeat.Speaker);
        Assert.Equal("cut-art:chime", seq.CurrentBeat.Voice?.QualifiedId);

        Assert.True(seq.Step(2.0));
        Assert.Equal(1, seq.BeatIndex);
        Assert.Equal("The tower fell.", seq.CurrentBeat.Text);
        Assert.Equal("cut", seq.CurrentBeat.Transition);

        Assert.True(seq.NextBeat());
        Assert.Equal(2, seq.BeatIndex);
        Assert.Equal("Now your quest begins.", seq.CurrentBeat.Text);
        Assert.False(seq.IsFinished);

        Assert.True(seq.Skip());
        Assert.True(seq.IsFinished);

        // 2. Multi-beat scene headless stepping (Continue beat by beat)
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner1 = new(rules, CampaignRunner.NewState(rules, campaign, [], 1));
        runner1.Begin(DeterministicRandom.Shared);
        Assert.Equal("cut-art:b1", runner1.State.Picture?.QualifiedId);
        Assert.True(runner1.IsAwaitingInput());
        Assert.Equal(Value.Of(false), runner1.State.Variables["intro_done"]);

        runner1.Execute("choose 1", DeterministicRandom.Shared); // Continue -> beat 2
        Assert.Equal("cut-art:b2", runner1.State.Picture?.QualifiedId);
        Assert.True(runner1.IsAwaitingInput());

        runner1.Execute("choose 1", DeterministicRandom.Shared); // Continue -> beat 3
        Assert.Equal("cut-art:b3", runner1.State.Picture?.QualifiedId);
        Assert.True(runner1.IsAwaitingInput());

        runner1.Execute("choose 1", DeterministicRandom.Shared); // Continue -> sets intro_done & runs "done"
        Assert.Equal(Value.Of(true), runner1.State.Variables["intro_done"]);
        Assert.False(runner1.IsAwaitingInput());

        // 3. Multi-beat scene skip (Skip from beat 1 jumps straight to post-beat effects & done!)
        CampaignRunner runner2 = new(rules, CampaignRunner.NewState(rules, campaign, [], 1));
        runner2.Begin(DeterministicRandom.Shared);
        Assert.Equal("cut-art:b1", runner2.State.Picture?.QualifiedId);
        runner2.Execute("choose 2", DeterministicRandom.Shared); // Skip
        Assert.Equal(Value.Of(true), runner2.State.Variables["intro_done"]);
        Assert.False(runner2.IsAwaitingInput());

        // 4. Multi-beat VignettePlayer live inside EngineTestHost
        List<string> rpaks = PackModules(scratch.Root, [Path.Combine(ModulesRoot, "classic"), artDir, campDir]);
        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = Path.Combine(scratch.Root, "persistence") });
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => rpaks.Select(p => ProductContentBundle.OpenContainer(engine.Content, p)).ToList());
            library.Present();
            ModuleSet libSet = library.Load(library.NewestBundleOf("cut-camp")!, []);
            Assert.Empty(libSet.Diagnostics);
            RuleSet libRules = libSet.Rules!;
            Definition libVigDef = libRules.Find(DefinitionTypes.Vignette, "cut-art:intro_seq", out _)!;
            SceneIds ids = new();
            using SceneArt art = new(engine, library);
            using EnvironmentalFx fx = new(engine, ids);
            using VignettePlayer player = new(engine, ids, fx);
            List<string> audioCues = [];
            player.OnBeatAudio = (_, sound, voice, _) =>
            {
                if (sound is not null)
                {
                    audioCues.Add(sound.QualifiedId);
                }

                if (voice is not null)
                {
                    audioCues.Add(voice.QualifiedId);
                }
            };

            List<AppearanceFact> facts = [];
            PlaybackFrames frames = new(engine.Graphics);
            player.Show(libRules, libSet, libVigDef, art.TextureFor, facts);
            Assert.True(player.IsActive);
            Assert.Equal(3, player.BeatCount);
            Assert.Equal(0, player.BeatIndex);
            Assert.Equal(["cut-art:chime"], audioCues);

            Assert.True(player.Tick(frames, 2.1));
            Assert.Equal(1, player.BeatIndex);
            Assert.Equal("The tower fell.", player.CurrentBeatText);

            Assert.True(player.Skip());
            Assert.True(player.IsFinished);
        });
    }

    [Fact]
    public void TimedVignette_LiveTransitions_PublishNewAppearances_RouteAudioAndCaptions_AndHonorPerBeatSkip()
    {
        using TempModules scratch = new();
        string artDir = scratch.Module("vig-live-art", "assets");
        byte[] png1 = MakeSolidRgbaPng(64, 64, 180, 40, 40);
        byte[] png2 = MakeSolidRgbaPng(64, 64, 40, 180, 40);
        byte[] png3 = MakeSolidRgbaPng(64, 64, 40, 40, 180);
        byte[] wav = MinimalWav();
        File.WriteAllBytes(Path.Combine(artDir, "p1.png"), png1);
        File.WriteAllBytes(Path.Combine(artDir, "p2.png"), png2);
        File.WriteAllBytes(Path.Combine(artDir, "p3.png"), png3);
        File.WriteAllBytes(Path.Combine(artDir, "sfx1.wav"), wav);
        File.WriteAllBytes(Path.Combine(artDir, "voice1.wav"), wav);
        File.WriteAllBytes(Path.Combine(artDir, "song1.wav"), wav);
        File.WriteAllBytes(Path.Combine(artDir, "sfx2.wav"), wav);
        File.WriteAllBytes(Path.Combine(artDir, "voice2.wav"), wav);
        File.WriteAllBytes(Path.Combine(artDir, "song2.wav"), wav);

        scratch.Write("vig-live-art/assets.json", """
            [
              { "type": "asset", "id": "p1", "media": "image", "file": "p1.png" },
              { "type": "asset", "id": "p2", "media": "image", "file": "p2.png" },
              { "type": "asset", "id": "p3", "media": "image", "file": "p3.png" },
              { "type": "asset", "id": "sfx1", "media": "audio", "file": "sfx1.wav" },
              { "type": "asset", "id": "voice1", "media": "audio", "file": "voice1.wav" },
              { "type": "asset", "id": "song1", "media": "audio", "file": "song1.wav" },
              { "type": "asset", "id": "sfx2", "media": "audio", "file": "sfx2.wav" },
              { "type": "asset", "id": "voice2", "media": "audio", "file": "voice2.wav" },
              { "type": "asset", "id": "song2", "media": "audio", "file": "song2.wav" },
              {
                "type": "vignette",
                "id": "chronicle",
                "name": "Chronicle",
                "skippable": true,
                "beats": [
                  {
                    "picture": "p1",
                    "duration": 2.0,
                    "speaker": "Chronicler",
                    "text": "First beat cannot be skipped.",
                    "sound": "sfx1",
                    "voice": "voice1",
                    "music": "song1",
                    "skippable": false
                  },
                  {
                    "picture": "p2",
                    "duration": 1.5,
                    "speaker": "Oracle",
                    "text": "Second beat switches music and voice.",
                    "sound": "sfx2",
                    "voice": "voice2",
                    "music": "song2",
                    "skippable": true
                  },
                  {
                    "layers": [{ "asset": "p3" }, { "asset": "p1", "depth": 0.4 }],
                    "duration": 2.0,
                    "speaker": "Oracle",
                    "text": "Final beat has two layers."
                  }
                ]
              }
            ]
            """);

        string campDir = scratch.Module("vig-live-camp", "campaign", requires: $"{TempModules.Require("classic", "*")}, {TempModules.Require("vig-live-art", "*")}");
        scratch.Write("vig-live-camp/campaign.json", """
            [
              {
                "type": "event",
                "id": "open_chronicle",
                "kind": "text",
                "text": "The chronicle unfolds.",
                "picture": "vig-live-art:chronicle"
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": [ "+--+", "|  |", "+--+" ],
                "entries": { "in": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "vig_camp",
                "name": "Live Vignette Test",
                "start": { "area": "hall", "entry": "in" },
                "intro": "open_chronicle",
                "party": { "min": 0, "max": 0 }
              }
            ]
            """);

        ModuleSet validated = ModuleLoader.Load(campDir, [scratch.Root, ModulesRoot]);
        Assert.Empty(validated.Diagnostics);
        List<string> rpaks = PackModules(scratch.Root, [Path.Combine(ModulesRoot, "classic"), artDir, campDir]);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => rpaks.Select(p => ProductContentBundle.OpenContainer(engine.Content, p)).ToList());
            GameSession session = new(library);
            session.Refresh();
            using SceneView scene = new(engine, library);
            using UiImages uiImages = new(engine, library);

            CampaignChoice choice = Assert.Single(session.Campaigns, c => c.Id == "vig-live-camp");
            RunUi(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = choice.Bundle, seed = "11" }));
            RunUi(session, engine, """{ "action": "begin" }""");
            scene.Show(session);

            // R12159-2: Beat 0 delivers BOTH sound and voice AND sets music; projection reflects Beat 0 + skippable=false!
            List<string> beat0Sounds = session.TakeSounds().Select(s => s.Sound.QualifiedId).ToList();
            Assert.Contains("vig-live-art:sfx1", beat0Sounds);
            Assert.Contains("vig-live-art:voice1", beat0Sounds);
            Assert.Equal("vig-live-art:song1", session.Runner!.State.Music?.QualifiedId);

            JsonObject proj0 = SessionProjection.Build(session, uiImages.Url);
            Assert.Equal(0, proj0["vignette"]!["beatIndex"]!.GetValue<int>());
            Assert.Equal("Chronicler", proj0["vignette"]!["speaker"]!.GetValue<string>());
            Assert.Equal("First beat cannot be skipped.", proj0["vignette"]!["text"]!.GetValue<string>());
            Assert.False(proj0["vignette"]!["skippable"]!.GetValue<bool>());

            // R12159-3: Trying to skip Beat 0 (skippable: false despite root skippable: true) via player console command MUST be refused!
            RunUi(session, engine, """{ "action": "console", "command": "skip" }""");
            scene.Advance(1, 1, 0.05, 0.05);
            scene.Tick();
            Assert.Equal(0, scene.Vignette.BeatIndex);
            Assert.False(scene.Vignette.IsFinished);

            // Capture Beat 0's published UI appearances before timer-only transition.
            Appearance beat0Appearance = Assert.Single(scene.PublishedAppearances, f => f.Layer == RenderLayer.Ui).Appearance;

            // R12159-6 & R12159-2: Timer-only transition (no Show() call, no input) into Beat 1!
            scene.Advance(2, 1, 2.05, 2.05);
            scene.Tick();
            Assert.Equal(1, scene.Vignette.BeatIndex);
            Assert.True(scene.NeedsOverlayRepublish());

            // Published UI appearance handle changed to Beat 1's fresh layer (old handle replaced & retired)!
            Appearance beat1Appearance = Assert.Single(scene.PublishedAppearances, f => f.Layer == RenderLayer.Ui).Appearance;
            Assert.NotEqual(beat0Appearance, beat1Appearance);

            // Beat 1 delivered distinct sfx2 + voice2 AND switched music to song2!
            List<string> beat1Sounds = session.TakeSounds().Select(s => s.Sound.QualifiedId).ToList();
            Assert.Contains("vig-live-art:sfx2", beat1Sounds);
            Assert.Contains("vig-live-art:voice2", beat1Sounds);
            Assert.Equal("vig-live-art:song2", session.Runner.State.Music?.QualifiedId);

            // Live projection updated to Beat 1's speaker, caption, and skippable=true!
            JsonObject proj1 = SessionProjection.Build(session, uiImages.Url);
            Assert.Equal(1, proj1["vignette"]!["beatIndex"]!.GetValue<int>());
            Assert.Equal("Oracle", proj1["vignette"]!["speaker"]!.GetValue<string>());
            Assert.Equal("Second beat switches music and voice.", proj1["vignette"]!["text"]!.GetValue<string>());
            Assert.True(proj1["vignette"]!["skippable"]!.GetValue<bool>());
            Assert.Equal("vig-live-art:song2", proj1["music"]!.GetValue<string>());

            // R12159-3: Skip succeeds on Beat 1 via player console command -> jumps to Beat 2 (2 UI layers) and finishes!
            RunUi(session, engine, """{ "action": "console", "command": "skip" }""");
            scene.Advance(3, 1, 0.016, 0.016);
            scene.Tick();
            Assert.Equal(2, scene.Vignette.BeatIndex);
            Assert.True(scene.Vignette.IsFinished);
            Assert.Equal(2, scene.PublishedAppearances.Count(f => f.Layer == RenderLayer.Ui));

            JsonObject proj2 = SessionProjection.Build(session, uiImages.Url);
            Assert.Equal(2, proj2["vignette"]!["beatIndex"]!.GetValue<int>());
            Assert.Equal("Final beat has two layers.", proj2["vignette"]!["text"]!.GetValue<string>());
            Assert.True(proj2["vignette"]!["finished"]!.GetValue<bool>());
        });
    }

    [Fact]
    public void CellBackdropVignette_ProjectsLiveCaptionsWithoutEventPicture_AndManualFinalBeatCompletionDoesNotReplayAudio()
    {
        using TempModules scratch = new();
        string artDir = scratch.Module("vig-bd-art", "assets");
        byte[] png1 = MakeSolidRgbaPng(64, 64, 150, 90, 40);
        byte[] png2 = MakeSolidRgbaPng(64, 64, 40, 120, 160);
        byte[] wav = MinimalWav();
        File.WriteAllBytes(Path.Combine(artDir, "b1.png"), png1);
        File.WriteAllBytes(Path.Combine(artDir, "b2.png"), png2);
        File.WriteAllBytes(Path.Combine(artDir, "last_sfx.wav"), wav);
        File.WriteAllBytes(Path.Combine(artDir, "last_voice.wav"), wav);

        scratch.Write("vig-bd-art/assets.json", """
            [
              { "type": "asset", "id": "b1", "media": "image", "file": "b1.png" },
              { "type": "asset", "id": "b2", "media": "image", "file": "b2.png" },
              { "type": "asset", "id": "last_sfx", "media": "audio", "file": "last_sfx.wav" },
              { "type": "asset", "id": "last_voice", "media": "audio", "file": "last_voice.wav" },
              {
                "type": "vignette",
                "id": "shrine_story",
                "name": "Shrine Story",
                "skippable": true,
                "beats": [
                  {
                    "picture": "b1",
                    "duration": 2.0,
                    "speaker": "Keeper",
                    "text": "Backdrop beat one.",
                    "skippable": false
                  },
                  {
                    "picture": "b2",
                    "duration": 3.0,
                    "speaker": "Keeper",
                    "text": "Backdrop beat two final.",
                    "sound": "last_sfx",
                    "voice": "last_voice",
                    "skippable": true
                  }
                ]
              }
            ]
            """);

        string campDir = scratch.Module("vig-bd-camp", "campaign", requires: $"{TempModules.Require("classic", "*")}, {TempModules.Require("vig-bd-art", "*")}");
        scratch.Write("vig-bd-camp/campaign.json", """
            [
              {
                "type": "area",
                "id": "shrine",
                "name": "Shrine",
                "map": [ "+--+", "|  |", "+--+" ],
                "cells": [
                  { "at": [0, 0], "backdrop": "vig-bd-art:shrine_story" }
                ],
                "entries": { "in": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "vig_bd",
                "name": "Backdrop Vignette Test",
                "start": { "area": "shrine", "entry": "in" },
                "party": { "min": 0, "max": 0 }
              }
            ]
            """);

        ModuleSet validated = ModuleLoader.Load(campDir, [scratch.Root, ModulesRoot]);
        Assert.Empty(validated.Diagnostics);
        List<string> rpaks = PackModules(scratch.Root, [Path.Combine(ModulesRoot, "classic"), artDir, campDir]);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => rpaks.Select(p => ProductContentBundle.OpenContainer(engine.Content, p)).ToList());
            GameSession session = new(library);
            session.Refresh();
            using UiImages uiImages = new(engine, library);

            // Part A: Cell backdrop with NO state.Picture projects live Beat 0 -> Beat 1 captions & skip policy (R12159-7),
            // and manual Continue on final beat does NOT replay last_sfx / last_voice (R12159-8).
            CampaignChoice choice = Assert.Single(session.Campaigns, c => c.Id == "vig-bd-camp");
            using (SceneView scene = new(engine, library))
            {
                RunUi(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = choice.Bundle, seed = "1" }));
                RunUi(session, engine, """{ "action": "begin" }""");
                Assert.Null(session.Runner!.State.Picture);
                scene.Show(session);

                JsonObject p0 = SessionProjection.Build(session, uiImages.Url);
                Assert.NotNull(p0["vignette"]);
                Assert.Equal(0, p0["vignette"]!["beatIndex"]!.GetValue<int>());
                Assert.Equal("Keeper", p0["vignette"]!["speaker"]!.GetValue<string>());
                Assert.Equal("Backdrop beat one.", p0["vignette"]!["text"]!.GetValue<string>());
                Assert.False(p0["vignette"]!["skippable"]!.GetValue<bool>());

                // Advance to final Beat 1 -> fires last_sfx and last_voice ONCE.
                RunUi(session, engine, """{ "action": "vignette-next" }""");
                scene.Advance(1, 1, 0.016, 0.016);
                scene.Tick();

                JsonObject p1 = SessionProjection.Build(session, uiImages.Url);
                Assert.NotNull(p1["vignette"]);
                Assert.Equal(1, p1["vignette"]!["beatIndex"]!.GetValue<int>());
                Assert.Equal("Backdrop beat two final.", p1["vignette"]!["text"]!.GetValue<string>());
                Assert.True(p1["vignette"]!["skippable"]!.GetValue<bool>());
                Assert.False(p1["vignette"]!["finished"]!.GetValue<bool>());

                List<string> entrySounds = session.TakeSounds().Select(s => s.Sound.QualifiedId).ToList();
                Assert.Equal(1, entrySounds.Count(id => id == "vig-bd-art:last_sfx"));
                Assert.Equal(1, entrySounds.Count(id => id == "vig-bd-art:last_voice"));

                // Manual Continue on final beat finishes without replaying last_sfx or last_voice!
                RunUi(session, engine, """{ "action": "vignette-next" }""");
                scene.Advance(2, 1, 0.016, 0.016);
                scene.Tick();
                Assert.True(scene.Vignette.IsFinished);
                Assert.Empty(session.TakeSounds());

                JsonObject pDone = SessionProjection.Build(session, uiImages.Url);
                Assert.True(pDone["vignette"]!["finished"]!.GetValue<bool>());
            }

            // Part B: Manual Skip while already on the final beat also finishes without replaying audio (R12159-8).
            GameSession session2 = new(library);
            session2.Refresh();
            using (SceneView scene2 = new(engine, library))
            {
                RunUi(session2, engine, JsonSerializer.Serialize(new { action = "open", campaign = choice.Bundle, seed = "2" }));
                RunUi(session2, engine, """{ "action": "begin" }""");
                scene2.Show(session2);

                RunUi(session2, engine, """{ "action": "vignette-next" }""");
                scene2.Advance(1, 1, 0.016, 0.016);
                scene2.Tick();
                List<string> entrySounds = session2.TakeSounds().Select(s => s.Sound.QualifiedId).ToList();
                Assert.Equal(1, entrySounds.Count(id => id == "vig-bd-art:last_sfx"));
                Assert.Equal(1, entrySounds.Count(id => id == "vig-bd-art:last_voice"));

                RunUi(session2, engine, """{ "action": "vignette-skip" }""");
                scene2.Advance(2, 1, 0.016, 0.016);
                scene2.Tick();
                Assert.True(scene2.Vignette.IsFinished);
                Assert.Empty(session2.TakeSounds());
            }
        });
    }

    private static List<string> PackModules(string tempRoot, IReadOnlyList<string> dirs)
    {
        List<string> rpaks = [];
        foreach (string dir in dirs)
        {
            string name = Path.GetFileName(dir);
            string rpak = Path.Combine(tempRoot, $"{name}.rpak");
            Assert.Null(ContentPacker.Pack(dir, rpak));
            rpaks.Add(rpak);
        }

        return rpaks;
    }

    private static void RunUi(GameSession session, IEngineContext engine, string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        GameCommands.Run(session, engine, doc.RootElement);
    }
}
