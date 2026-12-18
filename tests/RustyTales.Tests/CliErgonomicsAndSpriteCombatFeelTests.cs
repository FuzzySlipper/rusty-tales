using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Presentation.Spatial;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Focused regressions for:
/// - CLI agent ergonomics (tales-ultima Studio #53): duplicate item stacking in `status`,
///   campaign action discoverability in `status`, bare `1..N` menu choice acceptance,
///   and gating internal ScriptStateFact/ScriptOperationFact behind `--trace`/`--verbose`.
/// - Den #11882: procedural viewmodel motion rig fields + live charge projection,
///   real-time hit-confirm feedback (hit_stop_ms, hit_marker, camera shake/kick),
///   and 3D billboard sprite hit-flash + recoil reaction on BodyHitFact.
/// </summary>
public sealed class CliErgonomicsAndSpriteCombatFeelTests
{
    private static byte[] SolidPng(int width, int height, byte r, byte g, byte b)
    {
        using MemoryStream raw = new();
        for (int y = 0; y < height; y++)
        {
            raw.WriteByte(0);
            for (int x = 0; x < width; x++)
            {
                raw.Write([r, g, b, 255]);
            }
        }

        using MemoryStream compressed = new();
        using (ZLibStream zlib = new(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            raw.Position = 0;
            raw.CopyTo(zlib);
        }

        using MemoryStream png = new();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        WriteChunk(png, "IHDR", [
            (byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width,
            (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height,
            8, 6, 0, 0, 0,
        ]);
        WriteChunk(png, "IDAT", compressed.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream dst, string type, byte[] data)
    {
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        dst.Write([(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length]);
        dst.Write(typeBytes);
        dst.Write(data);
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in typeBytes.Concat(data))
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        crc ^= 0xFFFFFFFFu;
        dst.Write([(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc]);
    }

    [Fact]
    public void CliPlayStacksDuplicateItemsSurfacesActionsAcceptsBareChoiceAndGatesScriptTraces()
    {
        using TempModules scratch = new();
        string rulesDir = scratch.Module("erg-rules", "ruleset");
        scratch.Write("erg-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "class", "id": "scout", "name": "Scout", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "item", "id": "food", "name": "Food", "kind": "consumable", "cost": 1, "currency": "coin", "weight": 1 },
              { "type": "item", "id": "torch", "name": "Torch", "kind": "tool", "cost": 2, "currency": "coin", "weight": 1, "charges": 3, "use": { "operations": [{ "op": "journal_entry", "text": "Torch flares." }] } }
            ]
            """);
        scratch.Module("erg-art", "assets");
        string campDir = scratch.Module("erg-camp", "campaign");
        scratch.Write("erg-camp/module.json", """
            {
              "format": 1,
              "id": "erg-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "CLI Ergonomics Fixture",
              "requires": [
                { "id": "erg-rules", "version": "^0.1.0" },
                { "id": "erg-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture.",
              "scripts": {
                "files": ["scripts/erg.ts"],
                "state": { "ticks": 0 }
              }
            }
            """);
        string scriptJs = """
            command("bump", () => {
              set("ticks", 1);
              op({ op: "set_variable", variable: "erg-camp:flag", value: true });
              say("Bumped cleanly.");
            });
            """;
        scratch.Write("erg-camp/scripts/erg.ts", scriptJs);
        scratch.Write("erg-camp/scripts/out/erg.js", scriptJs);
        scratch.Write("erg-camp/campaign.json", """
            [
              { "type": "variable", "id": "flag", "value_type": "boolean", "initial": "false" },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Avatar",
                  "creation": "erg-rules:std",
                  "levels": [{ "class": "erg-rules:scout", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "coin": 50 },
                  "equipment": [],
                  "pack": [
                    "erg-rules:food",
                    "erg-rules:food",
                    "erg-rules:food",
                    "erg-rules:food",
                    "erg-rules:food",
                    "erg-rules:torch",
                    { "item": "erg-rules:torch", "state": { "charges": 1 } }
                  ],
                  "conditions": []
                }
              },
              { "type": "event", "id": "light_evt", "kind": "text", "text": "You light a fresh torch." },
              { "type": "event", "id": "rest_evt", "kind": "text", "text": "You rest by the roadside." },
              {
                "type": "event",
                "id": "intro_menu",
                "kind": "menu",
                "text": "Choose your path:",
                "options": [
                  { "label": "Honor", "next": "honor_text" },
                  { "label": "Valor", "next": "valor_text" }
                ]
              },
              { "type": "event", "id": "honor_text", "kind": "text", "text": "You chose Honor." },
              { "type": "event", "id": "valor_text", "kind": "text", "text": "You chose Valor." },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": [
                  "+--+",
                  "|  |",
                  "+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Ergonomics Test",
                "start": { "area": "hall", "entry": "start" },
                "intro": "intro_menu",
                "actions": [
                  { "id": "light_torch", "label": "Light Torch", "event": "light_evt" },
                  { "id": "camp_rest", "label": "Camp & Rest", "event": "rest_evt" }
                ],
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);

        string scriptFile = Path.Combine(scratch.Root, "play.script");
        File.WriteAllText(scriptFile, "1\nstatus\nbump\nact light_torch\n");

        // 1. Default `tales play`: bare `1` answers menu, `status` collapses `5x Food` while keeping distinct torch charges,
        //    `status` surfaces `actions: act light_torch, act camp_rest`, and internal script state/op traces are omitted.
        using StringWriter quietOut = new();
        int quietExit = TalesCli.Run(["play", "--campaign", campDir, "--modules", scratch.Root, "--seed", "7", "--script", scriptFile], quietOut, scratch.Root);
        Assert.Equal(0, quietExit);
        string quietText = quietOut.ToString();
        Assert.Contains("You chose Honor.", quietText, StringComparison.Ordinal);
        Assert.Contains("5x Food", quietText, StringComparison.Ordinal);
        Assert.DoesNotContain("Food, Food", quietText, StringComparison.Ordinal);
        Assert.Contains("Torch (3 chg)", quietText, StringComparison.Ordinal);
        Assert.Contains("Torch (1 chg)", quietText, StringComparison.Ordinal);
        Assert.Contains("actions: act light_torch, act camp_rest", quietText, StringComparison.Ordinal);
        Assert.True(quietText.Contains("Bumped cleanly.", StringComparison.Ordinal), $"quietText was:\n{quietText}");
        Assert.Contains("You light a fresh torch.", quietText, StringComparison.Ordinal);
        Assert.DoesNotContain("erg-camp: ticks is now", quietText, StringComparison.Ordinal);
        Assert.DoesNotContain("{\"op\":\"set_variable\"", quietText, StringComparison.Ordinal);

        // 2. With `--trace`, internal script state and op trace lines appear as expected.
        using StringWriter traceOut = new();
        int traceExit = TalesCli.Run(["play", "--campaign", campDir, "--modules", scratch.Root, "--seed", "7", "--trace", "--script", scriptFile], traceOut, scratch.Root);
        Assert.Equal(0, traceExit);
        string traceText = traceOut.ToString();
        Assert.Contains("erg-camp: ticks is now 1.", traceText, StringComparison.Ordinal);
        Assert.Contains("set_variable", traceText, StringComparison.Ordinal);
    }

    [Fact]
    public void ProceduralViewmodelFieldsHitConfirmAndBillboardHitFlashWorkEndToEnd()
    {
        using TempModules scratch = new();
        string rulesDir = scratch.Module("sf-rules", "ruleset");
        scratch.Write("sf-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "class", "id": "delver", "name": "Delver", "actions": [], "levels": [{ "xp": 0, "hp": "40" }] },
              { "type": "item", "id": "sword", "name": "Iron Sword", "kind": "weapon", "tags": ["weapon"], "cost": 10, "currency": "coin", "weight": 2 },
              { "type": "monster", "id": "goblin", "name": "Goblin", "tracks": { "hp": "50" }, "actions": [], "xp": 10 },
              {
                "type": "timed_action",
                "id": "slash",
                "name": "Slash",
                "uses": "weapon",
                "windup_ms": "150",
                "commit_ms": "50",
                "effect_ms": "50",
                "recovery_ms": "150",
                "hold_windup": true,
                "full_charge_ms": 400,
                "max_hold_ms": 1200,
                "target": { "shape": "cone", "range": 3.5, "cone_angle": 60, "hits": "foes" },
                "hit": [{ "op": "damage", "track": "hp", "amount": "8" }]
              },
              { "type": "body", "id": "hero_body", "name": "Hero", "faction": "party", "step_ms": 200, "move_speed": 4.5, "actions": ["slash"] },
              { "type": "body", "id": "goblin_body", "name": "Goblin", "faction": "foes", "step_ms": 300, "move_speed": 2.0, "radius": 0.45, "height": 1.4, "actions": [] }
            ]
            """);

        string artDir = scratch.Module("sf-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "sword_vm.png"), SolidPng(128, 64, 210, 210, 220));
        File.WriteAllBytes(Path.Combine(artDir, "goblin.png"), SolidPng(32, 32, 80, 170, 70));
        scratch.Write("sf-art/assets.json", """
            [
              {
                "type": "asset",
                "id": "sword_vm",
                "media": "sheet",
                "file": "sword_vm.png",
                "frame_size": [64, 64],
                "faces": "right",
                "height": 1.0,
                "animations": {
                  "idle": { "frames": [0], "fps": 6, "loop": true },
                  "fire": { "frames": [0, 1], "fps": 12, "loop": false }
                }
              },
              {
                "type": "asset",
                "id": "goblin_sprite",
                "media": "sheet",
                "file": "goblin.png",
                "frame_size": [32, 32],
                "faces": "right",
                "height": 1.4,
                "animations": {
                  "idle": { "frames": [0], "fps": 4, "loop": true }
                }
              }
            ]
            """);

        string campDir = scratch.Module("sf-camp", "campaign");
        scratch.Write("sf-camp/module.json", """
            {
              "format": 1,
              "id": "sf-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Sprite Combat Feel Fixture",
              "requires": [
                { "id": "sf-rules", "version": "^0.1.0" },
                { "id": "sf-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture."
            }
            """);
        scratch.Write("sf-camp/campaign.json", """
            [
              {
                "type": "figure",
                "id": "sword_fig",
                "item": "sf-rules:sword",
                "viewmodel": {
                  "sheet": "sf-art:sword_vm",
                  "offset_x": 12,
                  "offset_y": -3,
                  "sway_amplitude": 1.25,
                  "motion_profile": "slash_arc"
                }
              },
              {
                "type": "figure",
                "id": "goblin_fig",
                "body": "sf-rules:goblin_body",
                "sprite": "sf-art:goblin_sprite"
              },
              {
                "type": "fx_cue",
                "id": "slash_cue",
                "timed_action": "sf-rules:slash",
                "hit": {
                  "hit_stop_ms": 55,
                  "shake": 0.4,
                  "camera_kick": 0.5,
                  "hit_marker": true,
                  "hit_flash_ms": 95,
                  "hit_recoil": 0.5
                }
              },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Delver",
                  "creation": "sf-rules:std",
                  "levels": [{ "class": "sf-rules:delver", "gain": 40 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 40, "max": 40 } },
                  "balances": {},
                  "equipment": ["sf-rules:sword"],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "area",
                "id": "arena",
                "name": "Arena",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, -1], "max": [12, 12, 5] },
                  "controls": "fps",
                  "walk_speed": 4.5,
                  "geometry": { "floor_z": 0.0 }
                },
                "entries": { "start": { "at": [4, 4], "facing": "east", "pos": [4.0, 4.0, 0.0], "yaw": 90 } }
              },
              {
                "type": "tactics",
                "id": "arena_tactics",
                "area": "arena",
                "factions": {
                  "party": { "hostile_to": ["foes"] },
                  "foes": { "hostile_to": ["party"] }
                },
                "bodies": [
                  { "id": "party", "body": "sf-rules:hero_body", "party": true },
                  { "id": "foe", "body": "sf-rules:goblin_body", "pos": [5.8, 4.0, 0.0], "yaw": 270, "members": [{ "monster": "sf-rules:goblin", "count": 1 }] }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Sprite Feel Test",
                "clock": { "step_ms": 50, "mode": "real_time" },
                "start": { "area": "arena", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);

        List<string> containers = new[] { rulesDir, artDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("sf-camp", "11").Succeeded);

            // 1. Hold primary slash and advance 250ms -> SessionProjection exposes procedural fields + live charge > 0.
            var actRes = debug.Act("""{"action":"play","command":"act slash"}""");
            Assert.True(actRes.Succeeded, actRes.Message);
            session.AdvanceClock(engine, 5, 0.05);
            JsonObject projHolding = SessionProjection.Build(session, (_, asset) => $"/img/{asset.Id}.png");
            JsonObject vmNode = Assert.IsType<JsonObject>(projHolding["viewmodel"]);
            Assert.Equal(12.0, vmNode["offsetX"]!.GetValue<double>(), 3);
            Assert.Equal(-3.0, vmNode["offsetY"]!.GetValue<double>(), 3);
            Assert.Equal(1.25, vmNode["swayAmplitude"]!.GetValue<double>(), 3);
            Assert.Equal("slash_arc", vmNode["motionProfile"]!.GetValue<string>());
            Assert.True(vmNode["holding"]!.GetValue<bool>(), $"Not holding! phase={vmNode["phase"]} log={string.Join(" | ", session.Log)}");
            Assert.True(vmNode["charge"]!.GetValue<double>() > 0.4, $"Expected charge > 0.4, got {vmNode["charge"]}");

            // 2. Prime SceneView and release slash -> hits foe, sets RealtimeHitSeq/hitStopMs/hitMarker,
            //    activates 3D billboard white hit-flash, and triggers real-time camera shake/kick impulse!
            using SceneView view = new(engine, library);
            view.Show(session);
            Assert.False(view.IsTacticalBodyHitFlashing("foe"));

            Assert.True(debug.Act("""{"action":"play","command":"release"}""").Succeeded);
            session.AdvanceClock(engine, 4, 0.05);

            Assert.Equal(1, session.RealtimeHitSeq);
            Assert.Equal(55, session.RealtimeHitStopMs);
            Assert.True(session.RealtimeHitMarker);
            JsonObject projHit = SessionProjection.Build(session);
            JsonObject fb = Assert.IsType<JsonObject>(projHit["combatFeedback"]);
            Assert.Equal(1, fb["hitSeq"]!.GetValue<int>());
            Assert.Equal(55, fb["hitStopMs"]!.GetValue<int>());
            Assert.True(fb["hitMarker"]!.GetValue<bool>());

            view.Show(session);
            Assert.True(view.IsTacticalBodyHitFlashing("foe"), "Struck 3D billboard foe must activate white additive hit-flash");
            Assert.True(view.RealtimeCameraImpulseRemaining > 0.1f, "Confirmed hit cue with shake/camera_kick must trigger real-time camera impulse");

            // Advancing past hit_flash_ms (95ms -> 110ms) cleanly clears the hit-flash!
            Assert.True(view.AdvanceTacticalHitFlashes(0.11f));
            Assert.False(view.IsTacticalBodyHitFlashing("foe"));
        });
    }
}
