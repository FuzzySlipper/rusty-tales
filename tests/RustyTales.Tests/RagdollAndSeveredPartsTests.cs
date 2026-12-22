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
                "type": "monster",
                "id": "sentinel",
                "name": "Clockwork Sentinel",
                "tracks": { "hp": 10 },
                "actions": [],
                "xp": 10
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
              { "type": "npc", "id": "vance", "character": { "name": "Vance", "creation": "rag-rules:std", "levels": [{ "class": "rag-rules:hero", "gain": 20 }], "experience": 0, "attributes": { "str": 10 }, "tracks": { "hp": { "current": 20, "max": 20 } }, "balances": {}, "equipment": [], "pack": [], "conditions": [] } },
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
                  { "id": "bot_1", "body": "rag-rules:bot_body", "at": [2, 0], "facing": "west", "members": [{ "monster": "rag-rules:sentinel" }] },
                  { "id": "bot_2", "body": "rag-rules:bot_body", "at": [2, 1], "facing": "west", "members": [{ "monster": "rag-rules:sentinel" }] }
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
}
