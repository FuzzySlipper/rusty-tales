using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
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
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Focused regressions for Den #11952, #11954, #11955, #11956, #11961, #11962, #11964,
/// plus Wave 10/14 console UX fixes (bare ask topics, speaker-prefixed ask, equip name precedence).
/// </summary>
public sealed class RiggedFiguresVoxelsAndUxWaveTests
{
    private static readonly string SentinelGlb = Path.Combine(Rules.RepositoryRoot, "modules", "wizardry-art", "models", "clockwork_sentinel.glb");

    private static ModuleSet LoadValid(string moduleDir, params string[] searchRoots)
    {
        ModuleSet set = ModuleLoader.Load(moduleDir, searchRoots);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        return set;
    }

    [Fact]
    public void TitleScreenQuickStartsValidateProjectAndRejectUnknownOptions()
    {
        using TempModules scratch = new();
        WriteModuleFiles(
            scratch,
            "qs-art",
            """{ "format": 1, "id": "qs-art", "kind": "assets", "version": "0.1.0", "title": "QS Art", "requires": [], "provenance": "Test fixture." }""",
            ("art.json", "[]"));
        WriteModuleFiles(
            scratch,
            "qs-rules",
            """{ "format": 1, "id": "qs-rules", "kind": "ruleset", "version": "0.1.0", "title": "QS Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "marine", "name": "Marine", "actions": [], "levels": [{ "xp": 0, "hp": "10" }] }
            ]
            """));
        string campDir = WriteModuleFiles(
            scratch,
            "qs-camp",
            """{ "format": 1, "id": "qs-camp", "kind": "campaign", "version": "0.1.0", "title": "QS Camp", "requires": [{ "id": "qs-rules", "version": "^0.1.0" }, { "id": "qs-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              { "type": "variable", "id": "mission_mode", "scope": "campaign", "value_type": "text", "initial": "'procgen'" },
              {
                "type": "character",
                "id": "vance",
                "name": "Vance",
                "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "qs-rules:std", "levels": [{ "class": "qs-rules:marine", "gain": 10 }], "experience": 0 }
              },
              {
                "type": "area",
                "id": "bay",
                "name": "Bay",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Rust Campaign",
                "party": { "min": 1, "max": 1 },
                "start": { "area": "bay", "entry": "start" },
                "starting_party": ["vance"],
                "title_screen": {
                  "title": "TALES OF RUST",
                  "hide": ["new_game"],
                  "quick_starts": [
                    { "id": "procgen", "label": "Start Mars Procgen", "primary": true, "options": { "mission_mode": "procgen" } },
                    { "id": "hangar", "label": "Start E1M1 Hangar", "options": { "mission_mode": "hangar" } }
                  ],
                  "new_game": {
                    "options": [
                      {
                        "id": "mission_mode",
                        "label": "Mission Mode",
                        "kind": "select",
                        "default": "procgen",
                        "variable": "mission_mode",
                        "choices": [
                          { "value": "procgen", "label": "Mars Procgen" },
                          { "value": "hangar", "label": "E1M1 Hangar" }
                        ]
                      }
                    ]
                  }
                }
              }
            ]
            """));

        ModuleSet set = LoadValid(campDir, scratch.Root);
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignTitleScreenConfig cfg = CampaignTitleScreen.Read(set.Rules!, campaign)!;
        Assert.Contains("new_game", cfg.Hide);
        Assert.Equal(2, cfg.QuickStarts.Count);
        Assert.Equal("procgen", cfg.QuickStarts[0].Id);
        Assert.True(cfg.QuickStarts[0].Primary);
        Assert.Equal("hangar", cfg.QuickStarts[1].Options["mission_mode"].Text);

        // Unknown option key in quick_starts fails validation cleanly.
        string badDir = WriteModuleFiles(
            scratch,
            "qs-bad",
            """{ "format": 1, "id": "qs-bad", "kind": "campaign", "version": "0.1.0", "title": "QS Bad", "requires": [{ "id": "qs-rules", "version": "^0.1.0" }, { "id": "qs-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              {
                "type": "area",
                "id": "bay",
                "name": "Bay",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Bad",
                "party": { "min": 0, "max": 1 },
                "start": { "area": "bay", "entry": "start" },
                "title_screen": {
                  "quick_starts": [
                    { "id": "bad", "label": "Bad Mode", "options": { "nonexistent_opt": "x" } }
                  ]
                }
              }
            ]
            """));
        ModuleSet badSet = ModuleLoader.Load(badDir, [scratch.Root]);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "campaign.title_screen" && d.Message.Contains("nonexistent_opt", StringComparison.Ordinal));
    }

    [Fact]
    public void SyncCompanionsNearRearWallNeverStacksOnLeaderOrEachOther()
    {
        using TempModules scratch = new();
        WriteModuleFiles(
            scratch,
            "comp-art",
            """{ "format": 1, "id": "comp-art", "kind": "assets", "version": "0.1.0", "title": "Comp Art", "requires": [], "provenance": "Test fixture." }""",
            ("art.json", "[]"));
        WriteModuleFiles(
            scratch,
            "comp-rules",
            """{ "format": 1, "id": "comp-rules", "kind": "ruleset", "version": "0.1.0", "title": "Comp Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "marine", "name": "Marine", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "body", "id": "bot", "name": "Bot", "faction": "party", "step_ms": 200, "radius": 0.35 }
            ]
            """));
        string campDir = WriteModuleFiles(
            scratch,
            "comp-camp",
            """{ "format": 1, "id": "comp-camp", "kind": "campaign", "version": "0.1.0", "title": "Comp Camp", "requires": [{ "id": "comp-rules", "version": "^0.1.0" }, { "id": "comp-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              { "type": "character", "id": "m1", "name": "Vance", "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } }, "stats": { "str": 10 }, "progression": { "creation": "comp-rules:std", "levels": [{ "class": "comp-rules:marine", "gain": 20 }], "experience": 0 } },
              { "type": "character", "id": "m2", "name": "Chen", "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } }, "stats": { "str": 10 }, "progression": { "creation": "comp-rules:std", "levels": [{ "class": "comp-rules:marine", "gain": 20 }], "experience": 0 } },
              { "type": "character", "id": "m3", "name": "Kowalski", "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } }, "stats": { "str": 10 }, "progression": { "creation": "comp-rules:std", "levels": [{ "class": "comp-rules:marine", "gain": 20 }], "experience": 0 } },
              { "type": "character", "id": "m4", "name": "Reyes", "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } }, "stats": { "str": 10 }, "progression": { "creation": "comp-rules:std", "levels": [{ "class": "comp-rules:marine", "gain": 20 }], "experience": 0 } },
              { "type": "campaign", "id": "main", "name": "Squad Spawn", "party": { "min": 1, "max": 4 }, "clock": { "step_ms": 50, "mode": "real_time" }, "start": { "area": "alcove", "entry": "start" }, "starting_party": ["m1", "m2", "m3", "m4"] },
              {
                "type": "area",
                "id": "alcove",
                "name": "Alcove",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [10, 10, 3] },
                  "geometry": {
                    "floor_z": 0,
                    "boxes": [
                      { "min": [0, 9.2, 0], "max": [10, 10, 3] }
                    ]
                  },
                  "companions": { "enabled": true, "body": "comp-rules:bot" }
                },
                "entries": { "start": { "at": [5, 8], "facing": "north", "pos": [5.0, 8.7, 0.0], "yaw": 0 } }
              },
              {
                "type": "tactics",
                "id": "alcove",
                "area": "alcove",
                "factions": { "party": { "hostile_to": [] } },
                "bodies": [{ "id": "party", "body": "comp-rules:bot", "party": true }]
              }
            ]
            """));

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = new(rules, state) { SpatialBackend = new EngineSpatialBackend(engine.Spatial) };
            runner.Begin(DeterministicRandom.Shared);

            TacticsState tactics = TacticsDomain.Find(state.Domains)!;
            SortedDictionary<string, TacticalBody> bodies = tactics.Areas.Values.Single();
            TacticalBody leader = bodies["party"];
            List<TacticalBody> companions = bodies.Values.Where(b => b.Id != "party").ToList();
            Assert.Equal(3, companions.Count);

            List<(string Id, double X, double Y)> allPos =
            [
                ("party", leader.WorldX!.Value, leader.WorldY!.Value),
                .. companions.Select(c => (c.Id, c.WorldX!.Value, c.WorldY!.Value)),
            ];

            // Every pair (leader <-> companion and companion <-> companion) must be distinctly separated (>= 0.75m)!
            for (int i = 0; i < allPos.Count; i++)
            {
                for (int j = i + 1; j < allPos.Count; j++)
                {
                    double dist = Math.Sqrt(Math.Pow(allPos[i].X - allPos[j].X, 2) + Math.Pow(allPos[i].Y - allPos[j].Y, 2));
                    Assert.True(dist >= 0.75, $"Bodies '{allPos[i].Id}' ({allPos[i].X:F2},{allPos[i].Y:F2}) and '{allPos[j].Id}' ({allPos[j].X:F2},{allPos[j].Y:F2}) stacked (dist={dist:F2})!");
                }
            }
        });
    }

    [Fact]
    public void RiggedGlbSupportsCompanionSocketAttachmentsHitFlashClipOverridesPartHidingAndWorldHitCue()
    {
        using TempModules scratch = new();
        string artDir = WriteModuleFiles(
            scratch,
            "rig-art",
            """{ "format": 1, "id": "rig-art", "kind": "assets", "version": "0.1.0", "title": "Rig Art", "requires": [], "provenance": "Test fixture." }""",
            ("art.json", """
            [
              { "type": "asset", "id": "px", "media": "image", "file": "img/px.png" },
              {
                "type": "asset",
                "id": "gun_sprite",
                "media": "sheet",
                "file": "img/px.png",
                "frame_size": [4, 4],
                "faces": "right",
                "height": 0.4
              },
              {
                "type": "asset",
                "id": "bot_model",
                "media": "model",
                "file": "models/sentinel.glb",
                "figure": {
                  "kind": "rigged_glb",
                  "height": 1.6,
                  "sockets": { "hand_r": { "joint": "hand_r" } },
                  "parts": { "right_arm": "upper_arm_r" },
                  "condition_clips": { "leg_damaged": { "walk": "hit" } },
                  "condition_hide_parts": { "arm_blown": ["right_arm"] },
                  "clips": {
                    "idle": { "clip": "idle", "loop": true },
                    "walk": { "clip": "walk", "loop": true },
                    "hit": { "clip": "hit", "loop": true },
                    "attack": { "clip": "attack", "loop": false }
                  }
                }
              },
              { "type": "attachment", "id": "rifle_att", "socket": "hand_r", "sprite": "gun_sprite", "scale": 0.5 },
              { "type": "attachment", "id": "pistol_att", "socket": "hand_r", "sprite": "gun_sprite", "scale": 0.35 },
              { "type": "fx", "id": "body_blood", "duration": 0.25, "lights": [{ "color": "#ff2222", "intensity": 2.0, "range": 2.0 }] },
              { "type": "fx", "id": "wall_sparks", "duration": 0.25, "lights": [{ "color": "#ffdd44", "intensity": 2.0, "range": 2.0 }] }
            ]
            """));
        Directory.CreateDirectory(Path.Combine(artDir, "models"));
        File.Copy(SentinelGlb, Path.Combine(artDir, "models", "sentinel.glb"));
        Directory.CreateDirectory(Path.Combine(artDir, "img"));
        File.WriteAllBytes(Path.Combine(artDir, "img", "px.png"), SolidPng(4, 4, 240, 240, 240));

        string rulesDir = WriteModuleFiles(
            scratch,
            "rig-rules",
            """{ "format": 1, "id": "rig-rules", "kind": "ruleset", "version": "0.1.0", "title": "Rig Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "slot", "id": "main_gun", "name": "Main Gun", "kinds": ["primary_weapon"] },
              { "type": "slot", "id": "sidearm", "name": "Sidearm", "kinds": ["sidearm_weapon"] },
              { "type": "item", "id": "rifle", "name": "Pulse Rifle", "kind": "primary_weapon", "cost": 10, "currency": "coin", "weight": 3 },
              { "type": "item", "id": "pistol", "name": "Sidearm Pistol", "kind": "sidearm_weapon", "cost": 5, "currency": "coin", "weight": 1 },
              { "type": "condition", "id": "leg_damaged", "name": "Leg Damaged" },
              { "type": "condition", "id": "arm_blown", "name": "Arm Blown" },
              { "type": "class", "id": "bot_cls", "name": "Bot", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              {
                "type": "timed_action",
                "id": "shoot",
                "name": "Shoot",
                "windup_ms": "50",
                "commit_ms": "50",
                "effect_ms": "50",
                "recovery_ms": "50",
                "target": { "shape": "line", "range": 6, "hits": "foes" },
                "hit": [{ "op": "damage", "track": "hp", "amount": "4" }]
              },
              { "type": "body", "id": "bot_body", "name": "Bot", "faction": "party", "step_ms": 200, "actions": ["shoot"] }
            ]
            """));

        string campDir = WriteModuleFiles(
            scratch,
            "rig-camp",
            """
            {
              "format": 1,
              "id": "rig-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Rig Camp",
              "requires": [{ "id": "rig-rules", "version": "^0.1.0" }, { "id": "rig-art", "version": "^0.1.0" }],
              "scripts": { "files": ["scripts/rig.ts"] },
              "provenance": "Test fixture."
            }
            """,
            ("campaign.json", """
            [
              { "type": "figure", "id": "bot_cls_fig", "class": "rig-rules:bot_cls", "sprite": "rig-art:bot_model" },
              { "type": "figure", "id": "rifle_fig", "item": "rig-rules:rifle", "attachments": { "hand_r": "rig-art:rifle_att" }, "viewmodel": { "sheet": "rig-art:gun_sprite" } },
              { "type": "figure", "id": "pistol_fig", "item": "rig-rules:pistol", "attachments": { "hand_r": "rig-art:pistol_att" }, "viewmodel": { "sheet": "rig-art:gun_sprite" } },
              { "type": "fx_cue", "id": "shoot_cue", "timed_action": "rig-rules:shoot", "hit": { "fx": "rig-art:body_blood", "hit_flash_ms": 120 }, "world_hit": { "fx": "rig-art:wall_sparks" } },
              { "type": "character", "id": "lead", "name": "Vance", "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } }, "stats": { "str": 10 }, "progression": { "creation": "rig-rules:std", "levels": [{ "class": "rig-rules:bot_cls", "gain": 20 }], "experience": 0 }, "belongings": { "equipment": ["rig-rules:rifle", "rig-rules:pistol"] } },
              { "type": "character", "id": "wing", "name": "Chen", "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } }, "conditions": ["rig-rules:leg_damaged", "rig-rules:arm_blown"] }, "stats": { "str": 10 }, "progression": { "creation": "rig-rules:std", "levels": [{ "class": "rig-rules:bot_cls", "gain": 20 }], "experience": 0 }, "belongings": { "equipment": ["rig-rules:rifle", "rig-rules:pistol"] } },
              {
                "type": "campaign",
                "id": "main",
                "name": "Rig Test",
                "party": { "min": 1, "max": 2 },
                "clock": { "step_ms": 50, "mode": "real_time" },
                "start": { "area": "arena", "entry": "start" },
                "starting_party": ["lead", "wing"]
              },
              {
                "type": "area",
                "id": "arena",
                "name": "Arena",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [10, 10, 3] },
                  "controls": "fps",
                  "fps_viewmodel": "rigged_body",
                  "hotbar_slots": ["main_gun", "sidearm"],
                  "companions": { "enabled": true, "body": "rig-rules:bot_body" }
                },
                "entries": { "start": { "at": [5, 5], "facing": "north", "pos": [5.0, 5.0, 0.0], "yaw": 0 } }
              },
              {
                "type": "tactics",
                "id": "arena",
                "area": "arena",
                "factions": { "party": { "hostile_to": [] } },
                "bodies": [{ "id": "party", "body": "rig-rules:bot_body", "party": true }]
              }
            ]
            """),
            ("scripts/rig.ts", """
            command("mask-test", function () {
              op({ op: "set_figure_parts", target: "character:rig-camp.lead", hide: ["head"] });
              op({ op: "set_figure_clips", target: "character:rig-camp.lead", clips: { walk: "hit" } });
            });
            """),
            ("scripts/out/rig.js", """
            command("mask-test", function () {
              op({ op: "set_figure_parts", target: "character:rig-camp.lead", hide: ["head"] });
              op({ op: "set_figure_clips", target: "character:rig-camp.lead", clips: { walk: "hit" } });
            });
            """));

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 5);

        // 1. CharacterFigure.Dress prefers active hotbar weapon slot item for hand_r (#11952 bonus).
        Character chen = state.Party[1];
        Definition pistol = rules.Find(DefinitionTypes.Item, "rig-rules:pistol", out _)!;
        FigureDress defaultDress = CharacterFigure.Dress(rules, chen)!;
        Assert.Equal("rig-rules:rifle", Assert.Single(defaultDress.MountedAttachments).Item.QualifiedId);
        FigureDress sidearmDress = CharacterFigure.Dress(rules, chen, pistol)!;
        Assert.Equal("rig-rules:pistol", Assert.Single(sidearmDress.MountedAttachments).Item.QualifiedId);

        // 2. TS set_figure_parts / set_figure_clips persist cleanly across SaveFile round-trip (#11962).
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("mask-test", DeterministicRandom.Shared);
        Assert.Contains("head", state.Features.FigureHiddenParts["character:rig-camp.lead"]);
        Assert.Equal("hit", state.Features.FigureClipOverrides["character:rig-camp.lead"]["walk"]);
        byte[] saveBytes = Encoding.UTF8.GetBytes(SaveFile.ToJson(state, set));
        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(saveBytes, "save.json", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(loaded);
        Assert.Contains("head", loaded!.Features.FigureHiddenParts["character:rig-camp.lead"]);
        Assert.Equal("hit", loaded.Features.FigureClipOverrides["character:rig-camp.lead"]["walk"]);

        // 3. Engine-backed verification of RiggedGlbFigure SetHitFlash (#11956), companion SocketAttachments (#11952),
        //    condition clip overrides + part hiding (#11962), world_hit fx_cue (#11956), and 3D headless FPS body suppressing 2D viewmodel (#11961).
        List<string> containers = new[] { rulesDir, artDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("rig-camp", "5").Succeeded);

            CampaignRunner liveRunner = session.Runner!;
            liveRunner.DisposeSpatial();
            liveRunner.SpatialBackend = new EngineSpatialBackend(engine.Spatial);
            liveRunner.Execute("wait 50ms", DeterministicRandom.Shared);

            // Unified 3D FPS body mode suppresses 2D viewmodel projection (#11961).
            JsonObject proj = SessionProjection.Build(session, (_, _) => null);
            Assert.True(ContinuousAreaConfig.UseRiggedFpsViewmodel(liveRunner.State.Area, liveRunner.State.Campaign));
            Assert.Null(proj["viewmodel"]);

            SceneIds ids = new();
            SceneArt art = new(engine, library);
            SceneServices services = new(engine, ids, art);
            SceneRenderers renderers = GameRenderers.BuiltIn().Open(services);
            using EnvironmentalFx envFx = new(engine, ids);
            AttachmentHost attHost = new(engine, library, envFx, art.TextureFor);
            using CombatChoreography choreo = new(engine, ids, envFx, art.TextureFor);
            var shotMat = engine.Graphics.CreateMaterial(new MaterialRequest(new Color(1f, 1f, 1f, 1f), default, 0.5f, new Color(1, 1, 1, 1), Vector3.Zero, 0, false));
            var shotMesh = BoxMesh.Create(engine.Graphics, shotMat);
            var shotApp = engine.Graphics.CreateMeshAppearance(shotMesh);
            using TacticalFigures tactical = new(engine, ids, renderers, choreo, (_, _) => { }, shotApp, shotApp, attHost);

            AreaScene areaScene = GameAreaScene.Create(liveRunner.Rules, session.Set!, liveRunner, liveRunner.State.Area, AreaViewMode.FirstPerson, dark: false, liveRunner.Lighting.EvaluateLighting(liveRunner.State.Area));
            tactical.Show(areaScene, [], (_, _) => 0f, new Vector3(5f, 1.5f, 5f), -Vector3.UnitZ);

            IFigure? compFigure = tactical.FigureOf(TacticsArea.CompanionBodyId(runner.State.Party[1].Id));
            Assert.NotNull(compFigure);
            RiggedGlbFigure rigged = Assert.IsType<RiggedGlbFigure>(compFigure);

            // Condition clip override (`leg_damaged`: walk -> hit) and hidden part (`arm_blown`: right_arm) applied!
            Assert.Equal("hit", rigged.ClipOverrides["walk"]);
            Assert.Contains("right_arm", rigged.HiddenParts);
            rigged.Play("walk", loop: true);
            Assert.Equal("hit", rigged.Clip);

            // SetHitFlash toggles cleanly on RiggedGlbFigure (#11956).
            Assert.False(rigged.IsHitFlashing);
            rigged.SetHitFlash(true);
            Assert.True(rigged.IsHitFlashing);
            rigged.SetHitFlash(false);
            Assert.False(rigged.IsHitFlashing);

            // Companion SocketAttachments emit MeshJointAttachment on hand_r + AppearanceFact (#11952)!
            List<AppearanceFact> facts = [];
            List<MeshJointAttachment> jointAttachments = [];
            tactical.Emit(new SceneFacts(facts, jointAttachments));
            Assert.Contains(jointAttachments, j => j.Joint == "hand_r");
            Assert.True(facts.Count >= 2);

            // world_hit beat dispatches cleanly on wall impact (#11956)!
            ActionMissedFact wallMiss = new(liveRunner.State.Area.QualifiedId, "party", "Vance", "Vance", "rig-rules:shoot", "Shoot", "wall", 100, 5.0, 2.0, 1.0);
            tactical.Show(areaScene, [wallMiss], (_, _) => 0f, new Vector3(5f, 1.5f, 5f), -Vector3.UnitZ);
            Assert.True(tactical.FxShowing.Playing > 0);
        });
    }

    [Fact]
    public void WorldHitEventAndCarveVoxelsPreserveFloorAndPerimeterPersistAcrossSavesAndApplyIncrementally()
    {
        using TempModules scratch = new();
        string artDir = WriteModuleFiles(
            scratch,
            "vox-art",
            """{ "format": 1, "id": "vox-art", "kind": "assets", "version": "0.1.0", "title": "Vox Art", "requires": [], "provenance": "Test fixture." }""",
            ("art.json", """
            [
              { "type": "asset", "id": "stone_img", "media": "image", "file": "img/stone.png" },
              { "type": "asset", "id": "scorch_img", "media": "image", "file": "img/scorch.png" },
              {
                "type": "surface_set",
                "id": "dungeon",
                "surfaces": {
                  "stone": { "texture": "stone_img" },
                  "scorch": { "texture": "scorch_img" }
                }
              }
            ]
            """));
        Directory.CreateDirectory(Path.Combine(artDir, "img"));
        File.WriteAllBytes(Path.Combine(artDir, "img", "stone.png"), SolidPng(16, 16, 130, 130, 135));
        File.WriteAllBytes(Path.Combine(artDir, "img", "scorch.png"), SolidPng(16, 16, 32, 30, 28));

        string rulesDir = WriteModuleFiles(
            scratch,
            "vox-rules",
            """{ "format": 1, "id": "vox-rules", "kind": "ruleset", "version": "0.1.0", "title": "Vox Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "marine", "name": "Marine", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              {
                "type": "timed_action",
                "id": "blaster",
                "name": "Blaster",
                "windup_ms": "0",
                "commit_ms": "0",
                "effect_ms": "50",
                "recovery_ms": "50",
                "target": { "shape": "line", "range": 6, "hits": "foes", "require_target": false },
                "hit": [{ "op": "damage", "track": "hp", "amount": "5" }]
              },
              { "type": "body", "id": "hero", "name": "Hero", "faction": "party", "step_ms": 200, "actions": ["blaster"] }
            ]
            """));

        string campDir = WriteModuleFiles(
            scratch,
            "vox-camp",
            """
            {
              "format": 1,
              "id": "vox-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Vox Camp",
              "requires": [{ "id": "vox-rules", "version": "^0.1.0" }, { "id": "vox-art", "version": "^0.1.0" }],
              "scripts": { "files": ["scripts/carve.ts"], "state": { "world_hits": 0 } },
              "provenance": "Test fixture."
            }
            """,
            ("campaign.json", """
            [
              { "type": "character", "id": "vance", "name": "Vance", "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } }, "stats": { "str": 10 }, "progression": { "creation": "vox-rules:std", "levels": [{ "class": "vox-rules:marine", "gain": 20 }], "experience": 0 } },
              { "type": "campaign", "id": "main", "name": "Voxel Carve", "party": { "min": 1, "max": 1 }, "clock": { "step_ms": 50, "mode": "real_time" }, "start": { "area": "hall", "entry": "start" }, "starting_party": ["vance"] },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "renderer": "voxels",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+--+",
                  "|           |",
                  "+  +  +  +  +",
                  "|     |     |",
                  "+  +  +  +  +",
                  "|           |",
                  "+--+--+--+--+"
                ],
                "voxels": {
                  "surfaces": "vox-art:dungeon",
                  "walls": "stone",
                  "floors": "stone",
                  "ceilings": "stone",
                  "resolution": 4,
                  "wall_thickness": 1
                },
                "continuous": { "bounds": { "min": [0, 0, 0], "max": [4, 3, 3] }, "controls": "fps" },
                "entries": { "start": { "at": [1, 1], "facing": "east", "pos": [1.4, 1.5, 0.0], "yaw": 90 } }
              },
              {
                "type": "tactics",
                "id": "hall",
                "area": "hall",
                "factions": { "party": { "hostile_to": [] } },
                "bodies": [{ "id": "party", "body": "vox-rules:hero", "party": true }]
              }
            ]
            """),
            ("scripts/carve.ts", """
            on("tactics.world_hit", function (e, state) {
              set("world_hits", state.world_hits + 1);
              op({
                op: "carve_voxels",
                pos: e.pos,
                radius_voxels: 2.0,
                preserve_floor: true,
                preserve_perimeter: true,
                scorch_surface: "scorch"
              });
            });
            command("shot-2", function () {
              op({ op: "carve_voxels", pos: { x: 2.0, y: 1.1, z: 0.6 }, radius_voxels: 1.2, preserve_floor: true, preserve_perimeter: true, scorch_surface: "scorch" });
            });
            command("shot-3", function () {
              op({ op: "carve_voxels", pos: { x: 2.0, y: 1.9, z: 0.6 }, radius_voxels: 1.2, preserve_floor: true, preserve_perimeter: true, scorch_surface: "scorch" });
            });
            command("mend", function () {
              op({ op: "set_voxels", reset: true });
            });
            """),
            ("scripts/out/carve.js", """
            on("tactics.world_hit", function (e, state) {
              set("world_hits", state.world_hits + 1);
              op({
                op: "carve_voxels",
                pos: e.pos,
                radius_voxels: 2.0,
                preserve_floor: true,
                preserve_perimeter: true,
                scorch_surface: "scorch"
              });
            });
            command("shot-2", function () {
              op({ op: "carve_voxels", pos: { x: 2.0, y: 1.1, z: 0.6 }, radius_voxels: 1.2, preserve_floor: true, preserve_perimeter: true, scorch_surface: "scorch" });
            });
            command("shot-3", function () {
              op({ op: "carve_voxels", pos: { x: 2.0, y: 1.9, z: 0.6 }, radius_voxels: 1.2, preserve_floor: true, preserve_perimeter: true, scorch_surface: "scorch" });
            });
            command("mend", function () {
              op({ op: "set_voxels", reset: true });
            });
            """));

        List<string> containers = new[] { rulesDir, artDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("vox-camp", "9").Succeeded);

            CampaignRunner runner = session.Runner!;
            runner.DisposeSpatial();
            runner.SpatialBackend = new EngineSpatialBackend(engine.Spatial);
            CampaignState state = runner.State;

            SceneIds ids = new();
            SceneArt art = new(engine, library);
            using VoxelAreaRenderer renderer = new(new SceneServices(engine, ids, art));
            AreaScene areaScene = GameAreaScene.Create(runner.Rules, session.Set!, runner, state.Area, AreaViewMode.FirstPerson, dark: false, runner.Lighting.EvaluateLighting(state.Area));
            SceneFacts sceneFacts = new([], []);

            // Initial build creates the voxel scene (1 static build, 0 incremental edits).
            renderer.Show(areaScene, sceneFacts);
            Assert.Equal(1, renderer.StaticVoxelBuildCount);
            Assert.Equal(0, renderer.IncrementalVoxelEditCount);

            uint[] Voxels() => [.. from x in Enumerable.Range(0, 16) from y in Enumerable.Range(0, 6) from z in Enumerable.Range(0, 12) select renderer.MaterialAt(x, y, z)];
            uint[] asBuilt = Voxels();

            // Shoot east into the interior divider wall between cell [0,0] and [1,0] -> raises tactics.world_hit -> runs carve_voxels!
            runner.Execute("act blaster", DeterministicRandom.Shared);
            runner.Execute("wait 150ms", DeterministicRandom.Shared);

            Assert.True(state.Features.VoxelEditRevision > 0);
            Assert.True(state.Features.VoxelEdits.TryGetValue(state.Area.QualifiedId, out Dictionary<(int X, int Y, int Z), string?>? edits));
            Assert.Contains(edits!, kv => kv.Value is null); // at least one interior voxel carved!
            Assert.DoesNotContain(edits!, kv => kv.Value is null && kv.Key.Y <= 0); // floor NEVER carved!
            Assert.DoesNotContain(edits!, kv => kv.Value is null && (kv.Key.X == 0 || kv.Key.X == 15 || kv.Key.Z == 0 || kv.Key.Z == 11)); // perimeter NEVER carved!

            // Second Show applies the carved crater INCREMENTALLY with ZERO static rebuild!
            renderer.Show(areaScene, sceneFacts);
            Assert.Equal(1, renderer.StaticVoxelBuildCount);
            Assert.Equal(1, renderer.IncrementalVoxelEditCount);

            // #12284 / R12284-1: Second AND third distinct carve_voxels shots on the same divider wall using
            // the same already-bound "scorch" material must each call RefreshScene(_scene) and advance presented geometry.
            int refreshesBefore = renderer.PresentationRefreshCount;
            int carvedAfterShot1 = edits!.Count(kv => kv.Value is null);

            runner.Execute("shot-2", DeterministicRandom.Shared);
            int carvedAfterShot2 = edits.Count(kv => kv.Value is null);
            Assert.True(carvedAfterShot2 > carvedAfterShot1, $"Expected shot-2 to carve new voxels ({carvedAfterShot2} > {carvedAfterShot1}).");
            renderer.Show(areaScene, sceneFacts);
            Assert.Equal(1, renderer.StaticVoxelBuildCount);
            Assert.Equal(2, renderer.IncrementalVoxelEditCount);
            Assert.Equal(refreshesBefore + 1, renderer.PresentationRefreshCount);
            Assert.NotNull(renderer.LastPresentationReadout);
            VoxelScenePresentationReadout hole2 = renderer.LastPresentationReadout!.Value;
            Assert.True(hole2.Present);
            Assert.True(hole2.PublishedMeshCount > 0);

            runner.Execute("shot-3", DeterministicRandom.Shared);
            int carvedAfterShot3 = edits.Count(kv => kv.Value is null);
            Assert.True(carvedAfterShot3 > carvedAfterShot2, $"Expected shot-3 to carve new voxels ({carvedAfterShot3} > {carvedAfterShot2}).");
            renderer.Show(areaScene, sceneFacts);
            Assert.Equal(1, renderer.StaticVoxelBuildCount);
            Assert.Equal(3, renderer.IncrementalVoxelEditCount);
            Assert.Equal(refreshesBefore + 2, renderer.PresentationRefreshCount);
            VoxelScenePresentationReadout hole3 = renderer.LastPresentationReadout!.Value;
            Assert.True(hole3.Present);
            Assert.True(hole3.PublishedMeshCount > 0);
            Assert.True(hole3.SourceRevision > hole2.SourceRevision, $"Expected SourceRevision to advance on shot 3 ({hole3.SourceRevision} > {hole2.SourceRevision}).");
            Assert.True(hole3.MeshRevision > hole2.MeshRevision, $"Expected MeshRevision to advance on shot 3 ({hole3.MeshRevision} > {hole2.MeshRevision}).");

            // Save/load preserves all carved & scorched voxel coordinates cleanly.
            byte[] saved = Encoding.UTF8.GetBytes(SaveFile.ToJson(state, session.Set!));
            List<ModuleDiagnostic> problems = [];
            CampaignState? reloaded = SaveFile.Read(saved, "save.json", session.Set!, problems);
            Assert.Empty(problems);
            Assert.Equal(edits!.Count, reloaded!.Features.VoxelEdits[state.Area.QualifiedId].Count);

            // The last cut looked only at the places it wrote itself.
            Assert.InRange(renderer.PlacesLastEdited, 1, edits.Count / 2);

            // Taken back, all of it stands as it was built, and a cut goes through it again.
            uint[] shotThrough = Voxels();
            Assert.NotEqual(asBuilt, shotThrough);
            runner.Execute("mend", DeterministicRandom.Shared);
            renderer.Show(areaScene, sceneFacts);
            Assert.Equal(asBuilt, Voxels());
            runner.Execute("shot-2", DeterministicRandom.Shared);
            renderer.Show(areaScene, sceneFacts);
            uint[] again = Voxels();
            Assert.NotEqual(asBuilt, again);
            Assert.All(again.Index().Where(voxel => voxel.Item == 0), voxel => Assert.Equal(0u, shotThrough[voxel.Index]));
            Assert.Equal((1, 5), (renderer.StaticVoxelBuildCount, renderer.IncrementalVoxelEditCount));
        });
    }

    [Fact]
    public void ActiveAskAcceptsBareTopicAndSpeakerPrefixAndEquipMatchesCarriedDisplayNameOverUncarriedId()
    {
        using TempModules scratch = new();
        string artDir = WriteModuleFiles(
            scratch,
            "ux-art",
            """{ "format": 1, "id": "ux-art", "kind": "assets", "version": "0.1.0", "title": "UX Art", "requires": [], "provenance": "Test fixture." }""",
            ("art.json", """
            [
              { "type": "asset", "id": "npc_img", "media": "sheet", "file": "img/npc.png", "frame_size": [4, 4], "faces": "right", "height": 1.0 }
            ]
            """));
        Directory.CreateDirectory(Path.Combine(artDir, "img"));
        File.WriteAllBytes(Path.Combine(artDir, "img", "npc.png"), SolidPng(4, 4, 200, 180, 160));
        WriteModuleFiles(
            scratch,
            "ux-rules",
            """{ "format": 1, "id": "ux-rules", "kind": "ruleset", "version": "0.1.0", "title": "UX Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "slot", "id": "weapon", "name": "Weapon", "kinds": ["weapon"] },
              { "type": "item", "id": "spellbook", "name": "Old Grimoire", "kind": "trinket", "cost": 1, "currency": "coin", "weight": 1 },
              { "type": "item", "id": "u4_spellbook", "name": "Spellbook", "kind": "trinket", "cost": 1, "currency": "coin", "weight": 1 },
              { "type": "class", "id": "bard", "name": "Bard", "actions": [], "levels": [{ "xp": 0, "hp": "10" }] }
            ]
            """));
        string campDir = WriteModuleFiles(
            scratch,
            "ux-camp",
            """{ "format": 1, "id": "ux-camp", "kind": "campaign", "version": "0.1.0", "title": "UX Camp", "requires": [{ "id": "ux-rules", "version": "^0.1.0" }, { "id": "ux-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              {
                "type": "character",
                "id": "stranger",
                "name": "Stranger",
                "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "ux-rules:std", "levels": [{ "class": "ux-rules:bard", "gain": 10 }], "experience": 0 },
                "belongings": { "pack": ["ux-rules:u4_spellbook"] }
              },
              {
                "type": "event",
                "id": "tracie_ask",
                "kind": "ask",
                "speaker": "Tracie",
                "text": "Do you smoke?",
                "suggested": ["yes", "no"],
                "topics": [
                  { "keywords": ["yes"], "text": "Here is a light." },
                  { "keywords": ["no"], "text": "Wise choice!" }
                ]
              },
              {
                "type": "area",
                "id": "inn",
                "name": "Inn",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "characters": [
                  { "id": "tracie", "name": "Tracie", "position": { "at": [1, 0] }, "look": { "sprite": "ux-art:npc_img" }, "behavior": { "movement": "still" }, "services": { "talk": "tracie_ask" } }
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              { "type": "campaign", "id": "main", "name": "UX Test", "party": { "min": 1, "max": 1 }, "start": { "area": "inn", "entry": "start" }, "starting_party": ["stranger"] }
            ]
            """));

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // 1. `equip 1 spellbook` finds carried `u4_spellbook` ("Spellbook") instead of claiming uncarried `spellbook` is not in inventory!
        List<PlayFact> equipFacts = runner.Execute("equip 1 spellbook", DeterministicRandom.Shared);
        RefusedFact equipRefused = Assert.Single(equipFacts.OfType<RefusedFact>());
        Assert.DoesNotContain("is not in", equipRefused.Reason, StringComparison.Ordinal);

        // 2. Active `ask` prompt accepts bare `no` AND `ask tracie yes` cleanly!
        runner.Execute("talk tracie", DeterministicRandom.Shared);
        List<PlayFact> bareNo = runner.Execute("no", DeterministicRandom.Shared);
        Assert.Contains(bareNo.OfType<TextFact>(), t => t.Text.Contains("Wise choice!", StringComparison.Ordinal));

        List<PlayFact> speakerPrefixed = runner.Execute("ask tracie yes", DeterministicRandom.Shared);
        Assert.Contains(speakerPrefixed.OfType<TextFact>(), t => t.Text.Contains("Here is a light.", StringComparison.Ordinal));
    }
}
