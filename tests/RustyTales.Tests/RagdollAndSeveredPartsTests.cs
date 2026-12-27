using System.Numerics;
using System.Text;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk.Presentation;
using Xunit;

namespace RustyTales.Tests;

public sealed class RagdollAndSeveredPartsTests
{
    private static readonly string SentinelGlb = Path.Combine(Rules.RepositoryRoot, "modules", "wizardry-art", "models", "clockwork_sentinel.glb");

    [Fact]
    public void RagdollFigureSeverPartAndAutoDeathRagdollSimulateAndPersistOnEngineTestHost()
    {
        using TempModules scratch = new();
        string artDir = WriteModuleFiles(
            scratch,
            "rag-art",
            """{ "format": 1, "id": "rag-art", "kind": "assets", "version": "0.1.0", "title": "Ragdoll Art", "requires": [], "provenance": "Test fixture." }""",
            ("art.json", """
            [
              {
                "type": "asset",
                "id": "bot_model",
                "media": "model",
                "file": "models/sentinel.glb",
                "figure": {
                  "kind": "rigged_glb",
                  "height": 1.6,
                  "parts": { "right_arm": "upper_arm_r" },
                  "ragdoll": {
                    "preset": "auto",
                    "friction": 0.65,
                    "restitution": 0.05
                  },
                  "clips": {
                    "idle": { "clip": "idle", "loop": true },
                    "walk": { "clip": "walk", "loop": true }
                  }
                }
              }
            ]
            """));
        Directory.CreateDirectory(Path.Combine(artDir, "models"));
        File.Copy(SentinelGlb, Path.Combine(artDir, "models", "sentinel.glb"));

        string rulesDir = WriteModuleFiles(
            scratch,
            "rag-rules",
            """{ "format": 1, "id": "rag-rules", "kind": "ruleset", "version": "0.1.0", "title": "Ragdoll Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "hero", "name": "Hero", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              {
                "type": "character",
                "id": "sentinel",
                "name": "Clockwork Sentinel",
                "vitals": { "tracks": { "hp": 10 } },
                "combat": { "xp": 10 }
              },
              {
                "type": "timed_action",
                "id": "strike",
                "name": "Strike",
                "windup_ms": "50",
                "commit_ms": "50",
                "effect_ms": "50",
                "recovery_ms": "50",
                "target": { "shape": "line", "range": 6, "hits": "foes" },
                "hit": [{ "op": "damage", "track": "hp", "amount": "25" }]
              },
              { "type": "body", "id": "party_body", "name": "Party", "faction": "party", "step_ms": 200, "actions": ["strike"] },
              { "type": "body", "id": "bot_body", "name": "Sentinel", "faction": "enemy", "step_ms": 400, "ragdoll_on_death": true }
            ]
            """));

        string campDir = WriteModuleFiles(
            scratch,
            "rag-camp",
            """
            {
              "format": 1,
              "id": "rag-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Ragdoll Arena",
              "requires": [
                { "id": "rag-rules", "version": "^0.1.0" },
                { "id": "rag-art", "version": "^0.1.0" }
              ],
              "scripts": { "files": ["scripts/rag.ts"] },
              "provenance": "Test fixture."
            }
            """,
            ("campaign.json", """
            [
              { "type": "figure", "id": "bot_fig", "body": "rag-rules:bot_body", "sprite": "rag-art:bot_model" },
              { "type": "character", "id": "vance", "name": "Vance", "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } }, "stats": { "str": 10 }, "progression": { "creation": "rag-rules:std", "levels": [{ "class": "rag-rules:hero", "gain": 20 }], "experience": 0 } },
              {
                "type": "campaign",
                "id": "main",
                "name": "Ragdoll Test",
                "party": { "min": 1, "max": 1 },
                "clock": { "step_ms": 50, "mode": "real_time" },
                "start": { "area": "arena", "entry": "start" },
                "starting_party": ["vance"]
              },
              {
                "type": "area",
                "id": "arena",
                "name": "Arena",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+--+",
                  "|           |",
                  "+  +  +  +  +",
                  "|           |",
                  "+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "arena_tactics",
                "area": "arena",
                "factions": { "party": { "hostile_to": ["enemy"] }, "enemy": { "hostile_to": ["party"] } },
                "bodies": [
                  { "id": "party", "body": "rag-rules:party_body", "party": true },
                  { "id": "bot_1", "body": "rag-rules:bot_body", "at": [2, 0], "facing": "west", "members": [{ "character": "rag-rules:sentinel" }] },
                  { "id": "bot_2", "body": "rag-rules:bot_body", "at": [2, 1], "facing": "west", "members": [{ "character": "rag-rules:sentinel" }] }
                ]
              }
            ]
            """),
            ("scripts/rag.ts", """
            command("rag-limp", function () {
              op({ op: "ragdoll_figure", target: "body:bot_1", mode: "limp", impulse: { bone: "right_arm", vector: [12, 0, 8] } });
            });
            command("rag-active", function () {
              op({ op: "ragdoll_figure", target: "body:bot_1", mode: "active", stiffness: 140, damping: 20, max_torque: 50, root: "kinematic", wind: { vector: [4, 0, 0], drag: 0.6 } });
            });
            command("rag-sever", function () {
              op({ op: "sever_figure_part", target: "body:bot_1", bone: "right_arm", velocity: [3, 0, 4], angular_velocity: [1, 3, 0.5] });
            });
            command("rag-off", function () {
              op({ op: "ragdoll_figure", target: "body:bot_1", mode: "off" });
            });
            """),
            ("scripts/out/rag.js", """
            command("rag-limp", function () {
              op({ op: "ragdoll_figure", target: "body:bot_1", mode: "limp", impulse: { bone: "right_arm", vector: [12, 0, 8] } });
            });
            command("rag-active", function () {
              op({ op: "ragdoll_figure", target: "body:bot_1", mode: "active", stiffness: 140, damping: 20, max_torque: 50, root: "kinematic", wind: { vector: [4, 0, 0], drag: 0.6 } });
            });
            command("rag-sever", function () {
              op({ op: "sever_figure_part", target: "body:bot_1", bone: "right_arm", velocity: [3, 0, 4], angular_velocity: [1, 3, 0.5] });
            });
            command("rag-off", function () {
              op({ op: "ragdoll_figure", target: "body:bot_1", mode: "off" });
            });
            """));

        List<string> containers = new[] { rulesDir, artDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        GameSession? session = null;
        SceneView? view = null;
        string bot1Key = "";
        string bot2Key = "";

        try
        {
            // Frame 1: start campaign and publish initial rigged figures so Engine evaluates their pose.
            host.Call(engine =>
            {
                ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
                session = new GameSession(library);
                TalesDebugModule debug = new(session, engine, () => { });
                Assert.True(debug.Start("rag-camp", "11").Succeeded);

                string areaId = session.Runner!.State.Area.QualifiedId;
                bot1Key = PresentationCues.BodyFigureKey(areaId, "bot_1");
                bot2Key = PresentationCues.BodyFigureKey(areaId, "bot_2");

                view = new SceneView(engine, library);
                view.Show(session);
                view.Tick();
            });

            // Frame 2: Engine has now evaluated the previous frame's animation poses; test TS ragdoll_figure,
            // impulse, active drive + wind, sever_figure_part, save/load, off, and auto ragdoll_on_death!
            host.Call(engine =>
            {
                CampaignRunner runner = session!.Runner!;

                // 1. Trigger limp ragdoll + impulse on bot_1 from TS.
                session.Execute(engine, "rag-limp");
                Assert.True(runner.State.Features.FigureRagdolls.ContainsKey(bot1Key));
                view!.Show(session);
                view.Ragdolls.Step(0.05f);
                Assert.Equal(1, view.Ragdolls.ActiveRagdollCount);
                Assert.True(view.Ragdolls.TryReadRagdoll(bot1Key, out DynamicsRagdollResult beforeStep));
                Assert.True(beforeStep.Bones.Length >= 2);
                Vector3 initialRoot = beforeStep.Bones.Span[0].Translation;

                // Step physics forward: bones should visibly move under gravity + impulse!
                for (int i = 0; i < 10; i++)
                {
                    view.Ragdolls.Step(0.05f);
                }

                Assert.True(view.Ragdolls.TryReadRagdoll(bot1Key, out DynamicsRagdollResult afterStep));
                Vector3 movedRoot = afterStep.Bones.Span[0].Translation;
                Assert.True(Vector3.Distance(initialRoot, movedRoot) > 0.01f, $"Expected ragdoll root to move under gravity/impulse (before={initialRoot}, after={movedRoot}).");

                // 2. Switch to active motor-driven ragdoll + wind cleanly.
                session.Execute(engine, "rag-active");
                view.Show(session);
                view.Ragdolls.Step(0.05f);
                Assert.Equal(1, view.Ragdolls.ActiveRagdollCount);

                // 3. Sever right_arm -> spawns a live tumbling severed part in DynamicsWorld!
                session.Execute(engine, "rag-sever");
                view.Show(session);
                view.Ragdolls.Step(0.05f);
                Assert.Equal(1, view.Ragdolls.ActiveSeveredPartCount);
                Assert.True(view.Ragdolls.TryReadSeveredPart(bot1Key, out DynamicsSeveredPartReadout severedBefore));
                for (int i = 0; i < 6; i++)
                {
                    view.Ragdolls.Step(0.05f);
                }

                Assert.True(view.Ragdolls.TryReadSeveredPart(bot1Key, out DynamicsSeveredPartReadout severedAfter));
                Assert.True(Vector3.Distance(severedBefore.Placement.Translation, severedAfter.Placement.Translation) > 0.01f);

                // 4. Save/load preserves ragdoll state and severed parts with zero diagnostics.
                byte[] saved = Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, session.Set!));
                List<ModuleDiagnostic> problems = [];
                CampaignState? reloaded = SaveFile.Read(saved, "save.json", session.Set!, problems);
                Assert.Empty(problems);
                Assert.NotNull(reloaded);
                Assert.Equal("active", reloaded!.Features.FigureRagdolls[bot1Key].Mode);
                Assert.Equal("kinematic", reloaded.Features.FigureRagdolls[bot1Key].RootMode);
                Assert.Single(reloaded.Features.FigureSeveredParts[bot1Key]);
                Assert.Equal("right_arm", reloaded.Features.FigureSeveredParts[bot1Key][0].Bone);

                // 5. Turn off bot_1 ragdoll cleanly.
                session.Execute(engine, "rag-off");
                view.Show(session);
                Assert.Equal(0, view.Ragdolls.ActiveRagdollCount);

                // 6. Auto ragdoll_on_death: strike and defeat bot_1 (standing east at [2, 0] with ragdoll_on_death: true).
                session.Execute(engine, "act strike");
                session.Execute(engine, "wait 250ms");
                view.Show(session);
                view.Ragdolls.Step(0.05f);
                Assert.Equal(1, view.Ragdolls.ActiveRagdollCount);
                Assert.True(view.Ragdolls.TryReadRagdoll(bot1Key, out DynamicsRagdollResult deathRagdoll));
                Assert.True(deathRagdoll.Bones.Length >= 2);
                Assert.False(view.Ragdolls.TryReadRagdoll(bot2Key, out _));
                Assert.Equal(1, view.Ragdolls.ActiveSeveredPartCount);

                // 7. The FX preview stage replaces the area, so nothing of the area keeps simulating behind it (#12083).
                TalesDebugModule debug = new(session, engine, () => view.Show(session), view);
                string spark = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{ "type": "fx", "id": "spark", "lights": [{ "color": "#ffffff" }] }"""));
                var preview = debug.FxPreview("b64:" + spark, null, null, null);
                Assert.True(preview.Succeeded, preview.Message);
                Assert.True(view.FxPreview.IsActive);
                Assert.Equal((0, 0), (view.Ragdolls.ActiveRagdollCount, view.Ragdolls.ActiveSeveredPartCount));
            });
        }
        finally
        {
            if (view is not null)
            {
                host.Call(_ => view.Dispose());
            }
        }
    }

    [Fact]
    public void PhysicsWorldsWarmBindOnLoad_AndRagdollFliesThroughNewlyBlownVoxelHole()
    {
        // Covers #12877 (both VoxelBreaks and RagdollController pre-bind & warm-step collision on area load with zero
        // redundant binds when unchanged) and #12876 (ragdoll thrown at a hole blown in a voxel wall passes through it).
        using TempModules scratch = new();
        string artDir = WriteModuleFiles(
            scratch,
            "ragvox-art",
            """{ "format": 1, "id": "ragvox-art", "kind": "assets", "version": "0.1.0", "title": "RagVox Art", "requires": [], "provenance": "Test fixture." }""",
            ("art.json", """
            [
              { "type": "asset", "id": "stone_tex", "media": "image", "file": "stone.png" },
              { "type": "surface_set", "id": "set", "surfaces": { "stone": { "texture": "stone_tex", "density": 1800 } } },
              {
                "type": "asset",
                "id": "bot_model",
                "media": "model",
                "file": "models/sentinel.glb",
                "figure": {
                  "kind": "rigged_glb",
                  "height": 0.9,
                  "parts": { "torso": "spine" },
                  "ragdoll": { "preset": "auto", "friction": 0.4, "restitution": 0.05 },
                  "clips": { "idle": { "clip": "idle", "loop": true } }
                }
              }
            ]
            """));
        File.WriteAllBytes(Path.Combine(artDir, "stone.png"), TestFiles.SolidPng(4, 4, 140, 140, 145));
        Directory.CreateDirectory(Path.Combine(artDir, "models"));
        File.Copy(SentinelGlb, Path.Combine(artDir, "models", "sentinel.glb"));

        string rulesDir = WriteModuleFiles(
            scratch,
            "ragvox-rules",
            """{ "format": 1, "id": "ragvox-rules", "kind": "ruleset", "version": "0.1.0", "title": "RagVox Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "hero", "name": "Hero", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "character", "id": "sentinel", "name": "Sentinel", "vitals": { "tracks": { "hp": 10 } }, "combat": { "xp": 10 } },
              { "type": "body", "id": "party_body", "name": "Party", "faction": "party", "step_ms": 200 },
              { "type": "body", "id": "bot_body", "name": "Sentinel", "faction": "enemy", "step_ms": 400 }
            ]
            """));

        string campDir = WriteModuleFiles(
            scratch,
            "ragvox-camp",
            """
            {
              "format": 1,
              "id": "ragvox-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Ragdoll Wall Breach",
              "requires": [
                { "id": "ragvox-rules", "version": "^0.1.0" },
                { "id": "ragvox-art", "version": "^0.1.0" }
              ],
              "scripts": { "files": ["scripts/rag.ts"] },
              "provenance": "Test fixture."
            }
            """,
            ("campaign.json", """
            [
              { "type": "figure", "id": "bot_fig", "body": "ragvox-rules:bot_body", "sprite": "ragvox-art:bot_model" },
              { "type": "character", "id": "vance", "name": "Vance", "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } }, "stats": { "str": 10 }, "progression": { "creation": "ragvox-rules:std", "levels": [{ "class": "ragvox-rules:hero", "gain": 20 }], "experience": 0 } },
              {
                "type": "campaign",
                "id": "main",
                "name": "Wall Breach Test",
                "party": { "min": 1, "max": 1 },
                "clock": { "step_ms": 50, "mode": "real_time" },
                "start": { "area": "bunker", "entry": "start" },
                "starting_party": ["vance"]
              },
              {
                "type": "area",
                "id": "bunker",
                "name": "Bunker",
                "renderer": "voxels",
                "clock": { "mode": "real_time" },
                "continuous": { "body_radius": 0.25, "body_height": 1.0, "eye_height": 0.8, "walk_speed": 4 },
                "voxels": {
                  "surfaces": "ragvox-art:set", "walls": "stone", "floors": "stone", "ceilings": "stone",
                  "resolution": 8, "ceiling": 12, "cell_size": 2, "eye_height": 1.0, "breakable": true
                },
                "map": [
                  "+--+--+--+--+",
                  "|     |     |",
                  "+  +  +  +  +",
                  "|     |     |",
                  "+  +  +  +  +",
                  "|     |     |",
                  "+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 1], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "bunker_tactics",
                "area": "bunker",
                "factions": { "party": { "hostile_to": ["enemy"] }, "enemy": { "hostile_to": ["party"] } },
                "bodies": [
                  { "id": "party", "body": "ragvox-rules:party_body", "party": true },
                  { "id": "bot_1", "body": "ragvox-rules:bot_body", "pos": [1.55, 1.5, 0], "facing": "east", "members": [{ "character": "ragvox-rules:sentinel" }] },
                  { "id": "bot_2", "body": "ragvox-rules:bot_body", "pos": [1.55, 1.5, 0], "facing": "east", "members": [{ "character": "ragvox-rules:sentinel" }] }
                ]
              }
            ]
            """),
            ("scripts/rag.ts", """
            command("throw-1", function () {
              op({ op: "ragdoll_figure", target: "body:bot_1", mode: "limp", impulse: { vector: [160, 0, 20] } });
            });
            command("throw-2", function () {
              op({ op: "ragdoll_figure", target: "body:bot_2", mode: "limp", impulse: { vector: [160, 0, 20] } });
            });
            command("blow-hole", function () {
              op({ op: "carve_voxels", pos: { x: 2.0, y: 1.5, z: 0.65 }, radius_voxels: 5.5 });
            });
            """));

        (int valCode, string valOut) = CampaignTests.Run(scratch, "module", "validate", campDir, "--modules", scratch.Root);
        Assert.True(valCode == 0, valOut);

        List<string> containers = new[] { rulesDir, artDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        GameSession? session = null;
        SceneView? view = null;
        string bot1Key = "";
        string bot2Key = "";

        try
        {
            // Frame 1: load bunker -> BOTH VoxelBreaks and RagdollController warm-bind collision on load (#12877).
            host.Call(engine =>
            {
                ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
                session = new GameSession(library);
                TalesDebugModule debug = new(session, engine, () => { });
                Assert.True(debug.Start("ragvox-camp", "11").Succeeded);

                string areaId = session.Runner!.State.Area.QualifiedId;
                bot1Key = PresentationCues.BodyFigureKey(areaId, "bot_1");
                bot2Key = PresentationCues.BodyFigureKey(areaId, "bot_2");

                view = new SceneView(engine, library);
                view.Show(session);
                view.Tick();

                VoxelAreaRenderer voxelRenderer = Assert.IsType<VoxelAreaRenderer>(view.AreaRendererForTests);
                Assert.True(view.Ragdolls.HasWorld, "Expected RagdollController to pre-create physics world on load (#12877).");
                Assert.Equal(1, view.Ragdolls.CollisionBindCount);
                Assert.Equal(1, voxelRenderer.BreaksCollisionBindCount);

                // Stepping/showing again with no edits must NOT issue redundant BindWorldCollision calls.
                view.Show(session);
                view.Tick();
                Assert.Equal(1, view.Ragdolls.CollisionBindCount);
                Assert.Equal(1, voxelRenderer.BreaksCollisionBindCount);
            });

            // Frame 2: throw bot_1 against the INTACT wall at x = 2.0 -> wall stops it; then blow a hole in the wall
            // and throw bot_2 at the exact same spot -> RagdollController rebinds and bot_2 flies THROUGH the hole (#12876)!
            host.Call(engine =>
            {
                // 1. Throw bot_1 into the intact wall at x = 2.0.
                session!.Execute(engine, "throw-1");
                view!.Show(session);
                for (int i = 0; i < 20; i++)
                {
                    view.Ragdolls.Step(0.05f);
                }

                Assert.True(view.Ragdolls.TryReadRagdoll(bot1Key, out DynamicsRagdollResult blocked));
                float maxBlockedX = 0f;
                foreach (Transform bone in blocked.Bones.Span)
                {
                    maxBlockedX = MathF.Max(maxBlockedX, bone.Translation.X);
                }

                Assert.True(maxBlockedX < 2.05f, $"Expected intact wall at x=2.0 to stop bot_1 (maxX={maxBlockedX:F2}).");

                // 2. Blow a hole through the wall at x = 2.0, y = 1.5, z = 0.65.
                int bindsBeforeBlast = view.Ragdolls.CollisionBindCount;
                session.Execute(engine, "blow-hole");
                view.Show(session);
                view.Advance(1, 1, 1.0 / 60.0, 1.0 / 60.0);
                view.Tick();
                Assert.True(view.Ragdolls.CollisionBindCount > bindsBeforeBlast, "Expected RagdollController to rebind collision after voxel hole edit (#12876).");

                // 3. Throw bot_2 directly through the newly blown hole!
                session.Execute(engine, "throw-2");
                view.Show(session);
                for (int i = 0; i < 25; i++)
                {
                    view.Ragdolls.Step(0.05f);
                }

                Assert.True(view.Ragdolls.TryReadRagdoll(bot2Key, out DynamicsRagdollResult through));
                float maxThroughX = 0f;
                foreach (Transform bone in through.Bones.Span)
                {
                    maxThroughX = MathF.Max(maxThroughX, bone.Translation.X);
                }

                Assert.True(maxThroughX > 2.25f, $"Expected bot_2 ragdoll thrown at blown wall hole to pass through x=2.0 (maxX={maxThroughX:F2}).");
            });
        }
        finally
        {
            if (view is not null)
            {
                host.Call(_ => view.Dispose());
            }
        }
    }

    [Fact]
    public void WakingSettledRubbleRebindsRagdollCollision_WithNoFurtherBindsOnUnchangedFrames()
    {
        // Regression test for R12876-1: waking a lying rubble piece (e.g. via water lift or nearby blast without
        // breaking more cubes) removes its static collision part from the shared spatial session and must propagate
        // to RagdollController before the next active step or ragdoll spawn, with zero binds on unchanged frames.
        using TempModules scratch = new();
        string artDir = WriteModuleFiles(
            scratch,
            "wake-art",
            """{ "format": 1, "id": "wake-art", "kind": "assets", "version": "0.1.0", "title": "Wake Art", "requires": [], "provenance": "Test fixture." }""",
            ("art.json", """
            [
              { "type": "asset", "id": "stone_tex", "media": "image", "file": "stone.png" },
              { "type": "surface_set", "id": "set", "surfaces": { "stone": { "texture": "stone_tex", "density": 1800 } } },
              {
                "type": "asset",
                "id": "bot_model",
                "media": "model",
                "file": "models/sentinel.glb",
                "figure": {
                  "kind": "rigged_glb",
                  "height": 0.9,
                  "parts": { "torso": "spine" },
                  "ragdoll": { "preset": "auto", "friction": 0.4, "restitution": 0.05 },
                  "clips": { "idle": { "clip": "idle", "loop": true } }
                }
              }
            ]
            """));
        File.WriteAllBytes(Path.Combine(artDir, "stone.png"), TestFiles.SolidPng(4, 4, 140, 140, 145));
        Directory.CreateDirectory(Path.Combine(artDir, "models"));
        File.Copy(SentinelGlb, Path.Combine(artDir, "models", "sentinel.glb"));

        string rulesDir = WriteModuleFiles(
            scratch,
            "wake-rules",
            """{ "format": 1, "id": "wake-rules", "kind": "ruleset", "version": "0.1.0", "title": "Wake Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "hero", "name": "Hero", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "character", "id": "sentinel", "name": "Sentinel", "vitals": { "tracks": { "hp": 10 } }, "combat": { "xp": 10 } },
              { "type": "body", "id": "party_body", "name": "Party", "faction": "party", "step_ms": 200 },
              { "type": "body", "id": "bot_body", "name": "Sentinel", "faction": "enemy", "step_ms": 400 }
            ]
            """));

        string campDir = WriteModuleFiles(
            scratch,
            "wake-camp",
            """
            {
              "format": 1,
              "id": "wake-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Wake Rubble Test",
              "requires": [
                { "id": "wake-rules", "version": "^0.1.0" },
                { "id": "wake-art", "version": "^0.1.0" }
              ],
              "scripts": { "files": ["scripts/wake.ts"] },
              "provenance": "Test fixture."
            }
            """,
            ("campaign.json", """
            [
              { "type": "figure", "id": "bot_fig", "body": "wake-rules:bot_body", "sprite": "wake-art:bot_model" },
              { "type": "character", "id": "vance", "name": "Vance", "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } }, "stats": { "str": 10 }, "progression": { "creation": "wake-rules:std", "levels": [{ "class": "wake-rules:hero", "gain": 20 }], "experience": 0 } },
              {
                "type": "campaign",
                "id": "main",
                "name": "Wake Rubble Test",
                "party": { "min": 1, "max": 1 },
                "clock": { "step_ms": 50, "mode": "real_time" },
                "start": { "area": "hall", "entry": "start" },
                "starting_party": ["vance"]
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "renderer": "voxels",
                "clock": { "mode": "real_time" },
                "continuous": { "body_radius": 0.25, "body_height": 1.0, "eye_height": 0.8, "walk_speed": 4 },
                "voxels": {
                  "surfaces": "wake-art:set", "walls": "stone", "floors": "stone", "ceilings": "stone",
                  "resolution": 8, "ceiling": 12, "cell_size": 2, "eye_height": 1.0, "breakable": true
                },
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+  +  +  +",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "hall_tactics",
                "area": "hall",
                "factions": { "party": { "hostile_to": ["enemy"] }, "enemy": { "hostile_to": ["party"] } },
                "bodies": [
                  { "id": "party", "body": "wake-rules:party_body", "party": true },
                  { "id": "bot_1", "body": "wake-rules:bot_body", "pos": [1.5, 1.5, 0], "facing": "east", "members": [{ "character": "wake-rules:sentinel" }] },
                  { "id": "bot_2", "body": "wake-rules:bot_body", "pos": [2.2, 1.5, 0], "facing": "west", "members": [{ "character": "wake-rules:sentinel" }] }
                ]
              }
            ]
            """),
            ("scripts/wake.ts", """
            command("rag-1", function () {
              op({ op: "ragdoll_figure", target: "body:bot_1", mode: "limp" });
            });
            command("rag-2", function () {
              op({ op: "ragdoll_figure", target: "body:bot_2", mode: "limp" });
            });
            """));

        (int valCode, string valOut) = CampaignTests.Run(scratch, "module", "validate", campDir, "--modules", scratch.Root);
        Assert.True(valCode == 0, valOut);

        List<string> containers = new[] { rulesDir, artDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        GameSession? session = null;
        SceneView? view = null;

        try
        {
            // Seed two lying rubble pieces before initial Show so VoxelBreaks restores them as static lying colliders.
            host.Call(engine =>
            {
                ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
                session = new GameSession(library);
                TalesDebugModule debug = new(session, engine, () => { });
                Assert.True(debug.Start("wake-camp", "11").Succeeded);

                string areaId = session.Runner!.State.Area.QualifiedId;
                ushort[] blockVoxels = Enumerable.Repeat((ushort)1, 2 * 2 * 2).ToArray();
                session.Runner.State.Features.FallenPieces[areaId] =
                [
                    new FallenPiece(2, 2, 2, ["stone"], blockVoxels, (1.5f, 0.25f, 0.5f), (0f, 0.3826834f, 0f, 0.9238795f), (0, 0, 0), Falling: false, Breaks: 0),
                    new FallenPiece(2, 2, 2, ["stone"], blockVoxels, (2.5f, 0.25f, 0.5f), (0f, 0.3826834f, 0f, 0.9238795f), (0, 0, 0), Falling: false, Breaks: 0),
                ];

                view = new SceneView(engine, library);
                view.Show(session);
                view.Tick();

                VoxelAreaRenderer voxelRenderer = Assert.IsType<VoxelAreaRenderer>(view.AreaRendererForTests);
                Assert.Equal(2, voxelRenderer.LyingRubbleCountForTests);
                Assert.Equal(1, view.Ragdolls.CollisionBindCount);
            });

            // Case A: Wake rubble #1 with NO live ragdoll yet -> stays deferred (0 binds while idle), then rebinds on spawn!
            // Case B: Wake rubble #2 with a LIVE ragdoll -> rebinds on the very next Tick/Step, then 0 binds on unchanged frames!
            host.Call(engine =>
            {
                VoxelAreaRenderer voxelRenderer = Assert.IsType<VoxelAreaRenderer>(view!.AreaRendererForTests);
                ulong revBeforeWake1 = voxelRenderer.CollisionRevision;

                // Wake rubble #1 with no live ragdoll yet: CollisionRevision increments, no bind yet while idle.
                voxelRenderer.WakeLyingRubbleForTests(new Vector3(1.5f, 0.25f, 0.5f), 0.5f);
                Assert.Equal(1, voxelRenderer.LyingRubbleCountForTests);
                Assert.True(voxelRenderer.CollisionRevision > revBeforeWake1, "Waking lying rubble must increment CollisionRevision.");
                view.Advance(1, 1, 1.0 / 60.0, 1.0 / 60.0);
                view.Tick();
                Assert.Equal(1, view.Ragdolls.CollisionBindCount);

                // Spawning ragdoll #1 flushes the pending dirty bind before CreateRagdoll!
                session!.Execute(engine, "rag-1");
                view.Show(session);
                Assert.Equal(1, view.Ragdolls.ActiveRagdollCount);
                Assert.Equal(2, view.Ragdolls.CollisionBindCount);

                // Unchanged frames with a live ragdoll must NOT rebind again.
                view.Advance(2, 1, 1.0 / 60.0, 1.0 / 60.0);
                view.Tick();
                Assert.Equal(2, view.Ragdolls.CollisionBindCount);

                // Now wake rubble #2 while ragdoll #1 is LIVE: Tick detects CollisionRevision change and rebinds before Step!
                ulong revBeforeWake2 = voxelRenderer.CollisionRevision;
                voxelRenderer.WakeLyingRubbleForTests(new Vector3(2.5f, 0.25f, 0.5f), 0.5f);
                Assert.Equal(0, voxelRenderer.LyingRubbleCountForTests);
                Assert.True(voxelRenderer.CollisionRevision > revBeforeWake2);

                view.Advance(3, 1, 1.0 / 60.0, 1.0 / 60.0);
                view.Tick();
                Assert.Equal(3, view.Ragdolls.CollisionBindCount);

                // Subsequent unchanged frames must issue ZERO further binds.
                view.Advance(4, 1, 1.0 / 60.0, 1.0 / 60.0);
                view.Tick();
                Assert.Equal(3, view.Ragdolls.CollisionBindCount);
            });
        }
        finally
        {
            if (view is not null)
            {
                host.Call(_ => view.Dispose());
            }
        }
    }
}
