using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Game;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;

namespace RustyTales.Tests;

/// <summary>
/// Coverage for #11706:
/// - Symmetric angle mirroring (<c>figure.view_frames</c> + <c>figure.mirror</c>) and view-invariant clips (<c>directional: false</c>) on <c>directional_stills</c> sheets.
/// - First-person weapon <c>viewmodel</c> schema &amp; <c>SessionProjection</c> sync with equipped weapon, movement, and <c>timed_action</c> phases.
/// - <c>skin.layout: "full_viewport"</c> preset (both string shorthand and object form).
/// </summary>
public sealed class AnimatedDirectionalAndViewmodelTests
{
    [Fact]
    public void DirectionalStills_MirroredEightAngleSheetAndNonDirectionalDeathClip_ResolveFramesAndMirroring()
    {
        using TempModules scratch = new();
        // rgba-32x96.png at frame_size [8, 12] = 4 cols x 8 rows = 32 frames.
        // Using 5 stored views/pose x 5 poses = 25 frames + 4 non-directional death frames [25, 26, 27, 28] (frame_count 29).
        string modDir = scratch.Module("doom-imp-art", "assets");
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(modDir, "imp.png"), overwrite: true);
        scratch.Write("doom-imp-art/assets.json", """
            [
              {
                "type": "asset",
                "id": "imp",
                "media": "sheet",
                "file": "imp.png",
                "frame_size": [8, 12],
                "frame_count": 29,
                "faces": "right",
                "height": 1.6,
                "figure": {
                  "kind": "directional_stills",
                  "views": 8,
                  "view_frames": 5,
                  "mirror": { "5": 3, "6": 2, "7": 1 }
                },
                "animations": {
                  "idle": { "frames": [0], "fps": 2, "loop": true },
                  "walk": { "frames": [0, 1], "fps": 4, "loop": true },
                  "attack": { "frames": [2], "fps": 6, "loop": false },
                  "pain": { "frames": [3], "fps": 4, "loop": false },
                  "death": { "frames": [25, 26, 27, 28], "fps": 8, "loop": false, "directional": false }
                }
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(modDir, [scratch.Root]);
        Assert.Empty(loaded.Diagnostics);
        Definition impAsset = loaded.Rules!.Find(DefinitionTypes.Asset, "imp", out _)!;
        byte[] sheetPng = File.ReadAllBytes(Path.Combine(modDir, "imp.png"));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            SceneEye eye = new() { Position = new Vector3(0f, 1f, 5f) }; // Front -> view 0.
            using ContentReference contentRef = engine.Content.AdmitReference(new ContentAdmissionRequest("imp.png", sheetPng, Array.Empty<ContentSourceFile>()));
            using RenderResource tex = engine.Graphics.OpenResourceFromContent(new RenderResourceContentRequest(contentRef, TextureFilter.Nearest, TextureWrap.Clamp)).Handle;
            using SpriteArt art = SpriteArt.Admit(engine.Graphics, tex, impAsset, loaded.Rules.ImageSizes[impAsset]);
            Dictionary<int, int> mirror = new() { [5] = 3, [6] = 2, [7] = 1 };
            DirectionalStillsFigure figure = new(engine.Graphics, eye, art, views: 8, objectId: 200, storedViews: 5, mirror: mirror);
            List<IDisposable> retired = [];
            try
            {
                figure.Place(new FigurePose(Vector3.Zero, 0f, true));
                figure.Play("walk");

                // Pose 0, View 0 (front): frame 0, not mirrored.
                figure.Step(0);
                Assert.Equal(0, figure.View);
                Assert.Equal(0, figure.Frame);
                Assert.False(figure.Mirrored);

                // Orbit to View 2 (west of figure -> right side): frame 2, not mirrored.
                eye.Position = new Vector3(-5f, 1f, 0f);
                figure.Step(0);
                Assert.Equal(2, figure.View);
                Assert.Equal(2, figure.Frame);
                Assert.False(figure.Mirrored);

                // Orbit to View 6 (east of figure -> left side): mirrors View 2!
                eye.Position = new Vector3(5f, 1f, 0f);
                figure.Step(0);
                Assert.Equal(6, figure.View);
                Assert.Equal(2, figure.Frame);
                Assert.True(figure.Mirrored);

                // Advance walk to pose 1 while still at View 6: frame = 1 * 5 + 2 = 7, mirrored.
                figure.Step(0.26);
                Assert.Equal(1, figure.Pose);
                Assert.Equal(7, figure.Frame);
                Assert.True(figure.Mirrored);

                // Play non-directional death clip: raw atlas frames 25..28, never mirrored, invariant across camera angles.
                figure.Play("death", loop: false);
                Assert.False(figure.IsDirectionalClip);
                Assert.Equal(25, figure.Frame);
                Assert.False(figure.Mirrored);

                // Orbit camera during death -> frame stays 25 (invariant).
                eye.Position = new Vector3(0f, 1f, -5f);
                figure.Step(0);
                Assert.Equal(25, figure.Frame);
                Assert.False(figure.Mirrored);

                // Advance past end of death clip -> holds final corpse frame 28.
                figure.Step(1.0);
                Assert.Equal(28, figure.Frame);
                Assert.False(figure.Mirrored);
            }
            finally
            {
                figure.Retire(retired);
                foreach (IDisposable item in retired)
                {
                    item.Dispose();
                }
            }
        });
    }

    [Fact]
    public void ViewmodelAndFullViewportSkin_ValidateAndProjectEquippedWeaponPhaseAndSwap()
    {
        using TempModules scratch = new();
        string artDir = scratch.Module("vm-art", "assets");
        string rulesDir = scratch.Module("vm-rules", "ruleset", requires: """{ "id": "vm-art", "version": "^0.1.0" }""");
        string campDir = scratch.Module("vm-camp", "campaign", requires: """{ "id": "vm-rules", "version": "^0.1.0" }, { "id": "vm-art", "version": "^0.1.0" }""");
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(artDir, "shotgun.png"), overwrite: true);
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(artDir, "pistol.png"), overwrite: true);
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(artDir, "flash.png"), overwrite: true);

        scratch.Write("vm-art/assets.json", """
            [
              {
                "type": "asset",
                "id": "shotgun_vm",
                "media": "sheet",
                "file": "shotgun.png",
                "frame_size": [8, 12],
                "frame_count": 4,
                "faces": "right",
                "height": 1.0,
                "animations": {
                  "idle": { "frames": [0], "fps": 2, "loop": true },
                  "fire": { "frames": [1, 2], "fps": 12, "loop": false },
                  "reload": { "frames": [3, 0], "fps": 6, "loop": false }
                }
              },
              {
                "type": "asset",
                "id": "pistol_vm",
                "media": "sheet",
                "file": "pistol.png",
                "frame_size": [8, 12],
                "frame_count": 4,
                "faces": "right",
                "height": 1.0,
                "animations": {
                  "idle": { "frames": [0], "fps": 2, "loop": true },
                  "fire": { "frames": [1], "fps": 10, "loop": false }
                }
              },
              {
                "type": "asset",
                "id": "muzzle_flash",
                "media": "image",
                "file": "flash.png"
              },
              {
                "type": "skin",
                "id": "fps_hud",
                "name": "FPS Full Viewport",
                "layout": "full_viewport"
              },
              {
                "type": "skin",
                "id": "fps_hud_obj",
                "name": "FPS Full Viewport Object",
                "layout": { "preset": "full_viewport", "text_scale": 1.1 }
              }
            ]
            """);

        scratch.Write("vm-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "aim", "name": "Aim", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "currency", "id": "credits", "name": "Credits" },
              { "type": "slot", "id": "weapon", "name": "Weapon", "kinds": ["weapon"], "count": 1 },
              {
                "type": "item",
                "id": "shotgun",
                "name": "Shotgun",
                "kind": "weapon",
                "cost": 10,
                "currency": "credits",
                "weight": 4,
                "viewmodel": {
                  "sheet": "vm-art:shotgun_vm",
                  "muzzle_flash": "vm-art:muzzle_flash",
                  "clips": { "effect": "fire", "recovery": "reload" },
                  "scale": 1.15,
                  "bob_amplitude": 0.8
                }
              },
              {
                "type": "item",
                "id": "pistol",
                "name": "Pistol",
                "kind": "weapon",
                "cost": 5,
                "currency": "credits",
                "weight": 2,
                "viewmodel": {
                  "sheet": "vm-art:pistol_vm",
                  "clips": { "effect": "fire" }
                }
              },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["aim"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "marine", "name": "Marine", "levels": [{ "xp": 0, "hp": "100" }] },
              {
                "type": "action",
                "id": "bash",
                "name": "Bash",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [{ "op": "damage", "track": "hp", "amount": "5" }]
              },
              {
                "type": "combat",
                "id": "fps_combat",
                "name": "Combat",
                "track": "hp",
                "round_seconds": 6,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "initiative": "self.aim",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "defeated": "self.hp <= 0"
              }
            ]
            """);

        scratch.Write("vm-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "marine1",
                "character": {
                  "name": "Doomguy",
                  "creation": "vm-rules:standard",
                  "levels": [{ "class": "vm-rules:marine", "gain": 100 }],
                  "experience": 0,
                  "attributes": { "aim": 10 },
                  "tracks": { "hp": { "current": 100, "max": 100 } },
                  "balances": { "credits": 0 },
                  "equipment": ["vm-rules:shotgun"],
                  "pack": ["vm-rules:pistol"],
                  "conditions": []
                }
              },
              {
                "type": "timed_action",
                "id": "shoot",
                "name": "Shoot",
                "windup_ms": "60",
                "effect_ms": "100",
                "recovery_ms": "200",
                "target": { "shape": "line", "aim": "crosshair", "require_target": false, "range": 10, "hits": "any" },
                "hit": [{ "op": "damage", "track": "vm-rules:hp", "amount": "10" }]
              },
              {
                "type": "body",
                "id": "player_body",
                "name": "Marine",
                "faction": "party",
                "step_ms": 200,
                "radius": 0.4,
                "height": 1.8,
                "actions": ["shoot"]
              },
              {
                "type": "area",
                "id": "arena",
                "name": "Arena",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+--+--+",
                  "|              |",
                  "+  +  +  +  +  +",
                  "|              |",
                  "+--+--+--+--+--+"
                ],
                "continuous": {
                  "controls": "fps",
                  "fov": 90,
                  "primary_action": "shoot",
                  "hotbar_items": ["shotgun", "pistol"],
                  "geometry": { "floor_z": 0.0 }
                },
                "entries": {
                  "start": { "at": [1, 1], "facing": "east", "pos": [1.5, 1.5, 0.0], "yaw": 90, "pitch": 0 }
                }
              },
              {
                "type": "tactics",
                "id": "arena_tactics",
                "area": "arena",
                "bodies": [
                  { "id": "party", "body": "player_body", "party": true }
                ]
              },
              {
                "type": "campaign",
                "id": "fps_camp",
                "name": "FPS Viewmodel Camp",
                "start": { "area": "arena", "entry": "start" },
                "skin": "vm-art:fps_hud",
                "party": { "min": 1, "max": 1 },
                "starting_party": ["marine1"]
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.Empty(loaded.Diagnostics);
        Assert.Equal("full_viewport", SkinLayout.ResolvePreset(loaded.Rules!.Find(DefinitionTypes.Skin, "vm-art:fps_hud", out _)));
        Assert.Equal("full_viewport", SkinLayout.ResolvePreset(loaded.Rules!.Find(DefinitionTypes.Skin, "vm-art:fps_hud_obj", out _)));

        string artPak = EngineContentTests.Pack(artDir, scratch);
        string rulesPak = EngineContentTests.Pack(rulesDir, scratch);
        string campPak = EngineContentTests.Pack(campDir, scratch);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = new(new ModuleLibrary(_ =>
            [
                ProductContentBundle.OpenContainer(engine.Content, artPak),
                ProductContentBundle.OpenContainer(engine.Content, rulesPak),
                ProductContentBundle.OpenContainer(engine.Content, campPak),
            ]));
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "7" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            Assert.Equal(Screen.Play, session.Screen);

            string ImageUrl(ModuleSet _, Definition asset) => $"/assets/{asset.Id}.png";
            JsonObject proj = SessionProjection.Build(session, ImageUrl, null);
            Assert.Equal("full_viewport", proj["skin"]!["layoutPreset"]!.GetValue<string>());

            JsonObject vm = proj["viewmodel"]!.AsObject();
            Assert.Equal("vm-rules:shotgun", vm["itemId"]!.GetValue<string>());
            Assert.Equal("idle", vm["phase"]!.GetValue<string>());
            Assert.Equal("idle", vm["clip"]!.GetValue<string>());
            Assert.False(vm["moving"]!.GetValue<bool>());
            Assert.NotNull(vm["muzzleFlash"]);
            Assert.NotNull(vm["sheet"]!["animations"]!["fire"]);
            Assert.NotNull(vm["sheet"]!["animations"]!["reload"]);
            Assert.Equal(1.15, vm["scale"]!.GetValue<double>(), 3);

            // Holding forward marks viewmodel as moving (triggers walk bob).
            session.Execute(engine, "hold forward");
            JsonObject movingProj = SessionProjection.Build(session, ImageUrl, null);
            Assert.True(movingProj["viewmodel"]!["moving"]!.GetValue<bool>());
            session.Execute(engine, "release forward");

            // Starting timed_action transitions viewmodel clip through windup -> effect (fire) -> recovery (reload).
            session.Execute(engine, "act shoot");
            session.Execute(engine, "wait 80ms");
            JsonObject fireProj = SessionProjection.Build(session, ImageUrl, null);
            Assert.Equal("effect", fireProj["viewmodel"]!["phase"]!.GetValue<string>());
            Assert.Equal("fire", fireProj["viewmodel"]!["clip"]!.GetValue<string>());

            session.Execute(engine, "wait 120ms");
            JsonObject reloadProj = SessionProjection.Build(session, ImageUrl, null);
            Assert.Equal("recovery", reloadProj["viewmodel"]!["phase"]!.GetValue<string>());
            Assert.Equal("reload", reloadProj["viewmodel"]!["clip"]!.GetValue<string>());

            // Hotbar 2 swaps to pistol -> viewmodel swaps cleanly!
            session.Execute(engine, "hotbar 2");
            JsonObject swapProj = SessionProjection.Build(session, ImageUrl, null);
            Assert.Equal("vm-rules:pistol", swapProj["viewmodel"]!["itemId"]!.GetValue<string>());
            Assert.Null(swapProj["viewmodel"]!["muzzleFlash"]);
        });
    }
}
