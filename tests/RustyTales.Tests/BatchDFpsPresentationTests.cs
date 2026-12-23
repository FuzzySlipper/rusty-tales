using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Presentation.Spatial;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Focused tests for Batch D FPS presentation features:
/// - Den #12142: first-person action's own clip (<c>fps_&lt;action&gt;</c>) played once across all phases and late-join recovery.
/// - Den #12147: optional per-action projectile mesh (<c>fx_cue.shot</c>) validation, schema, rendering, sharing, and retirement.
/// - Den #12153: <c>hit_stop_ms</c> holding rigged FPS arms and struck figure flinch on confirmed hit (not miss) without stopping rules clock or camera shake.
/// </summary>
public sealed class BatchDFpsPresentationTests
{
    private static readonly string SentinelGlb = Path.Combine(Rules.RepositoryRoot, "modules", "wizardry-art", "models", "clockwork_sentinel.glb");

    private static string WriteModule(TempModules scratch, string id, string manifestJson, params (string Path, string Content)[] files)
    {
        string dir = Path.Combine(scratch.Root, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "module.json"), manifestJson);
        foreach ((string rel, string content) in files)
        {
            string full = Path.Combine(dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        return dir;
    }

    private static (string RulesDir, string ArtDir, string CampDir) BuildFixture(
        TempModules scratch,
        string prefix,
        string? customShotCueJson = null,
        string? extraHitCueFields = null)
    {
        string rulesId = $"{prefix}-rules";
        string artId = $"{prefix}-art";
        string campId = $"{prefix}-camp";

        string rulesDir = WriteModule(
            scratch,
            rulesId,
            $$"""{ "format": 1, "id": "{{rulesId}}", "kind": "ruleset", "version": "0.1.0", "title": "Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "marine", "name": "Marine", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              {
                "type": "character",
                "id": "target_dummy",
                "name": "Target Dummy",
                "vitals": { "tracks": { "hp": { "current": 100, "max": 100 } } }
              },
              {
                "type": "timed_action",
                "id": "lob_orb",
                "name": "Lob Orb",
                "windup_ms": "40",
                "commit_ms": "40",
                "effect_ms": "40",
                "recovery_ms": "80",
                "target": {
                  "shape": "line",
                  "range": 12,
                  "units_per_sec": 6,
                  "aim": "crosshair",
                  "require_target": false,
                  "hits": "foes"
                },
                "hit": [{ "op": "damage", "track": "hp", "amount": "2" }]
              },
              {
                "type": "timed_action",
                "id": "bolt_shot",
                "name": "Bolt Shot",
                "windup_ms": "40",
                "commit_ms": "40",
                "effect_ms": "40",
                "recovery_ms": "80",
                "target": {
                  "shape": "line",
                  "range": 12,
                  "units_per_sec": 6,
                  "aim": "crosshair",
                  "require_target": false,
                  "hits": "foes"
                },
                "hit": [{ "op": "damage", "track": "hp", "amount": "2" }]
              },
              {
                "type": "timed_action",
                "id": "strike",
                "name": "Strike",
                "windup_ms": "60",
                "commit_ms": "60",
                "effect_ms": "60",
                "recovery_ms": "220",
                "target": { "shape": "line", "range": 6, "aim": "crosshair", "require_target": false, "hits": "foes" },
                "hit": [{ "op": "damage", "track": "hp", "amount": "2" }]
              },
              { "type": "body", "id": "marine_body", "name": "Marine", "faction": "party", "step_ms": 200, "actions": ["lob_orb", "bolt_shot", "strike"] },
              { "type": "body", "id": "dummy_body", "name": "Dummy", "faction": "foes", "step_ms": 400, "actions": [] }
            ]
            """));

        string artDir = WriteModule(
            scratch,
            artId,
            $$"""{ "format": 1, "id": "{{artId}}", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test fixture." }""",
            ("art.json", """
            [
              {
                "type": "asset",
                "id": "fps_body",
                "media": "model",
                "file": "models/sentinel.glb",
                "figure": {
                  "kind": "rigged_glb",
                  "height": 1.6,
                  "fps_offset": [0.0, -0.04, -0.18],
                  "clips": {
                    "idle": { "clip": "idle", "loop": true },
                    "walk": { "clip": "walk", "loop": true },
                    "attack": { "clip": "attack", "loop": false },
                    "pain": { "clip": "attack", "loop": false },
                    "fps_strike": { "clip": "attack", "loop": false }
                  }
                }
              }
            ]
            """));

        string modelsDir = Path.Combine(artDir, "models");
        Directory.CreateDirectory(modelsDir);
        File.Copy(SentinelGlb, Path.Combine(modelsDir, "sentinel.glb"), overwrite: true);

        string shotCue = customShotCueJson ?? $$"""
            {
              "type": "fx_cue",
              "id": "lob_orb_cue",
              "timed_action": "{{rulesId}}:lob_orb",
              "shot": {
                "mesh": "meshes/orb.glb",
                "scale": 0.35,
                "spin_deg_per_sec": 360
              }
            }
            """;

        string hitFields = extraHitCueFields ?? "\"hit_stop_ms\": 80, \"shake\": 0.4, \"camera_kick\": 0.3";

        string campDir = WriteModule(
            scratch,
            campId,
            $$"""{ "format": 1, "id": "{{campId}}", "kind": "campaign", "version": "0.1.0", "title": "Camp", "requires": [{ "id": "{{rulesId}}", "version": "^0.1.0" }, { "id": "{{artId}}", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("camp.json", $$"""
            [
              { "type": "figure", "id": "lead_fig", "class": "{{rulesId}}:marine", "sprite": "{{artId}}:fps_body" },
              { "type": "figure", "id": "dummy_fig", "body": "{{rulesId}}:dummy_body", "sprite": "{{artId}}:fps_body" },
              {{shotCue}},
              {
                "type": "fx_cue",
                "id": "strike_cue",
                "timed_action": "{{rulesId}}:strike",
                "hit": { {{hitFields}} }
              },
              {
                "type": "character",
                "id": "lead",
                "name": "Lead",
                "vitals": { "tracks": { "hp": { "current": 40, "max": 40 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "{{rulesId}}:std", "levels": [{ "class": "{{rulesId}}:marine", "gain": 20 }], "experience": 0 }
              },
              {
                "type": "area",
                "id": "arena",
                "name": "Arena",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, -2], "max": [40, 40, 6] },
                  "controls": "fps",
                  "fps_viewmodel": "rigged_body",
                  "eye_height": 1.45,
                  "pitch_min": -85,
                  "pitch_max": 85
                },
                "place_mesh": {
                  "materials": [{ "id": "floor_mat", "color": "#444444" }],
                  "parts": [{ "id": "floor", "material": "floor_mat", "boxes": [{ "min": [0, 0, -0.5], "max": [40, 40, 0] }] }]
                },
                "entries": { "start": { "at": [25, 25], "facing": "north", "pos": [25.0, 25.0, 0.0], "yaw": 0 } }
              },
              {
                "type": "tactics",
                "id": "arena",
                "area": "arena",
                "factions": { "party": { "hostile_to": ["foes"] }, "foes": { "hostile_to": ["party"] } },
                "bodies": [
                  { "id": "party", "body": "{{rulesId}}:marine_body", "party": true },
                  { "id": "dummy", "body": "{{rulesId}}:dummy_body", "name": "Target Dummy", "at": [25, 22], "pos": [25.0, 22.0, 0.0], "members": [{ "id": "d1", "character": "{{rulesId}}:target_dummy", "name": "Target Dummy" }] }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Main",
                "party": { "min": 1, "max": 4 },
                "starting_party": ["lead"],
                "start": { "area": "arena", "entry": "start" },
                "clock": { "mode": "real_time", "step_ms": 20 }
              }
            ]
            """));

        string campMeshes = Path.Combine(campDir, "meshes");
        Directory.CreateDirectory(campMeshes);
        File.Copy(SentinelGlb, Path.Combine(campMeshes, "orb.glb"), overwrite: true);

        return (rulesDir, artDir, campDir);
    }

    [Fact]
    public void FxCueShotSchemaAndValidation_ReportMissingMeshAndBadScale_AndAllowShotOnlyCue()
    {
        // Schema exposes shot (mesh, scale, spin_deg_per_sec) on fx_cue.
        Assert.Contains(DefinitionTypes.FxCue.Fields, f => f.Name == "shot");

        using TempModules scratch = new();
        (_, _, string campDir) = BuildFixture(scratch, "shotval");
        ModuleSet valid = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.Empty(valid.Diagnostics);

        // Missing GLB mesh file -> fx_cue.shot.mesh error.
        using TempModules badMeshScratch = new();
        (_, _, string c2) = BuildFixture(
            badMeshScratch,
            "shotbadmesh",
            customShotCueJson: """
            {
              "type": "fx_cue",
              "id": "lob_orb_cue",
              "timed_action": "shotbadmesh-rules:lob_orb",
              "shot": { "mesh": "meshes/missing.glb", "scale": 0.5 }
            }
            """);
        ModuleSet badMesh = ModuleLoader.Load(c2, [badMeshScratch.Root]);
        Assert.Contains(badMesh.Diagnostics, d => d.Rule == "fx_cue.shot.mesh");

        // Non-positive scale -> fx_cue.shot.scale error.
        using TempModules badScaleScratch = new();
        (_, _, string c3) = BuildFixture(
            badScaleScratch,
            "shotbadscale",
            customShotCueJson: """
            {
              "type": "fx_cue",
              "id": "lob_orb_cue",
              "timed_action": "shotbadscale-rules:lob_orb",
              "shot": { "mesh": "meshes/orb.glb", "scale": 0 }
            }
            """);
        ModuleSet badScale = ModuleLoader.Load(c3, [badScaleScratch.Root]);
        Assert.Contains(badScale.Diagnostics, d => d.Rule == "fx_cue.shot.scale");
    }

    [Fact]
    public void ProjectileShotMesh_DrawsCustomGlbSharesAppearanceAndFallsBackToDefaultBolt()
    {
        using TempModules scratch = new();
        (string rulesDir, string artDir, string campDir) = BuildFixture(scratch, "shotmesh");
        List<string> containers = new[] { rulesDir, artDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        SceneView? view = null;
        try
        {
            host.Call(engine =>
            {
                ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
                GameSession session = new(library);
                TalesDebugModule debug = new(session, engine, () => { });
                Assert.True(debug.Start("shotmesh-camp", "701").Succeeded);

                CampaignRunner runner = session.Runner!;
                runner.DisposeSpatial();
                runner.SpatialBackend = new EngineSpatialBackend(engine.Spatial);

                view = new SceneView(engine, library);
                view.Advance(simulationStep: 1, admittedSteps: 1, stepSeconds: 0.016, hostSeconds: 0.016);
                view.Show(session);

                // Look slightly east so shots fly past the dummy and remain in flight.
                session.Execute(engine, "turn right 35");
                session.Execute(engine, "act lob_orb");
                session.Execute(engine, "wait 100ms");
                view.Show(session);

                TacticsState tactics = TacticsDomain.StateOf(session.Runner!.State.Domains);
                Projectile firstOrb = Assert.Single(tactics.Projectiles, p => p.Source.EndsWith(":lob_orb", StringComparison.Ordinal));
                AppearanceFact orbFact = Assert.Single(
                    view.PublishedAppearances,
                    f => f.Layer == RenderLayer.Scene
                        && Vector3.Distance(f.Transform.Translation, new Vector3((float)firstOrb.PosX, (float)firstOrb.PosZ, (float)firstOrb.PosY)) < 1e-3f);
                Assert.NotEqual(view.PartyProjectileAppearance, orbFact.Appearance);
                Assert.True(Vector3.Distance(orbFact.Transform.Scale, new Vector3(0.35f)) < 1e-4f);
                Assert.Equal(1, view.TacticalShotMeshCacheCount);

                Quaternion rotBefore = orbFact.Transform.Rotation;
                session.Execute(engine, "wait 120ms");
                view.Show(session);
                AppearanceFact orbFactLater = Assert.Single(view.PublishedAppearances, f => f.ObjectId == orbFact.ObjectId);
                Assert.Equal(orbFact.Appearance, orbFactLater.Appearance);
                Assert.True(MathF.Abs(Quaternion.Dot(rotBefore, orbFactLater.Transform.Rotation)) < 0.99f, "Expected spin_deg_per_sec to rotate custom projectile in flight.");

                // Fire a second lob_orb while the first is still flying: both share the exact same cached Appearance.
                session.Execute(engine, "act lob_orb");
                session.Execute(engine, "wait 100ms");
                view.Show(session);
                Assert.Equal(1, view.TacticalShotMeshCacheCount);
                Assert.Equal(2, view.PublishedAppearances.Count(f => f.Appearance == orbFact.Appearance));

                // Action without fx_cue.shot draws the default party bolt appearance.
                session.Execute(engine, "wait 100ms");
                session.Execute(engine, "act bolt_shot");
                session.Execute(engine, "wait 100ms");
                view.Show(session);
                Assert.Contains(view.PublishedAppearances, f => f.Appearance == view.PartyProjectileAppearance);
                Assert.Equal(1, view.TacticalShotMeshCacheCount);

                // Retiring the module set by showing a fresh session with a different ModuleSet releases cached shot meshes.
                ModuleLibrary otherLibrary = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
                GameSession otherSession = new(otherLibrary);
                TalesDebugModule otherDebug = new(otherSession, engine, () => { });
                Assert.True(otherDebug.Start("shotmesh-camp", "702").Succeeded);
                Assert.NotSame(session.Set, otherSession.Set);
                view.Show(otherSession);
                Assert.Equal(0, view.TacticalShotMeshCacheCount);
            });
        }
        finally
        {
            host.Call(_ => view?.Dispose());
        }
    }

    [Fact]
    public void HitStopMs_FreezesRiggedFpsArmsAndStruckFlinchOnHit_NotOnMiss_AndKeepsRulesClockAndShakeRunning()
    {
        using TempModules scratch = new();
        (string rulesDir, string artDir, string campDir) = BuildFixture(scratch, "hitstop");
        List<string> containers = new[] { rulesDir, artDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        SceneView? view = null;
        try
        {
            host.Call(engine =>
            {
                ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
                GameSession session = new(library);
                TalesDebugModule debug = new(session, engine, () => { });
                Assert.True(debug.Start("hitstop-camp", "703").Succeeded);

                CampaignRunner runner = session.Runner!;
                runner.DisposeSpatial();
                runner.SpatialBackend = new EngineSpatialBackend(engine.Spatial);

                view = new SceneView(engine, library);
                view.Advance(simulationStep: 1, admittedSteps: 1, stepSeconds: 0.016, hostSeconds: 0.016);
                view.Show(session);

                IFigure fpsRig = Assert.IsAssignableFrom<IFigure>(view.PartyLeaderFigure);
                Assert.False(fpsRig.IsPaused);
                Assert.Equal(0f, view.FpsHitStopRemaining);

                // 1. Confirmed hit on dummy (standing straight ahead at [25, 22], party at [25, 25] facing north):
                session.Execute(engine, "act strike");
                view.Show(session);
                // Advance to effect phase (windup 60ms + commit 60ms = 120ms -> strike hits!).
                session.Execute(engine, "wait 140ms");
                view.Show(session);

                Assert.True(view.FpsHitStopRemaining > 0.05f, $"Expected ~0.08s FPS hit-stop, got {view.FpsHitStopRemaining}");
                Assert.True(fpsRig.IsPaused, "Expected rigged FPS arms to be paused during hit_stop_ms.");
                Assert.True(view.IsTacticalBodyPaused("dummy"), "Expected struck enemy flinch to be paused during hit_stop_ms.");
                float shakeAtImpact = view.RealtimeCameraImpulseRemaining;
                Assert.True(shakeAtImpact > 0.1f, "Expected camera shake/kick to start on impact.");

                // 2. Advance 40ms of presentation & world time: still held paused, camera shake keeps ticking, rules clock keeps running!
                long clockBefore = session.Runner!.State.Clock.ElapsedMs;
                session.Execute(engine, "wait 40ms");
                Assert.Equal(clockBefore + 40, session.Runner.State.Clock.ElapsedMs);

                view.Advance(simulationStep: 2, admittedSteps: 2, stepSeconds: 0.02, hostSeconds: 0.04);
                view.Tick();
                Assert.True(fpsRig.IsPaused, "FPS rig should still be held halfway through 80ms hit-stop.");
                Assert.True(view.IsTacticalBodyPaused("dummy"), "Struck figure should still be held halfway through 80ms hit-stop.");
                Assert.True(view.RealtimeCameraImpulseRemaining < shakeAtImpact, "Camera shake/kick must keep ticking through hit-stop.");

                // 3. Advance another 50ms of presentation time (total 90ms > 80ms): both resume cleanly!
                view.Advance(simulationStep: 4, admittedSteps: 2, stepSeconds: 0.025, hostSeconds: 0.05);
                view.Tick();
                Assert.Equal(0f, view.FpsHitStopRemaining);
                Assert.False(fpsRig.IsPaused, "FPS rig must resume after hit_stop_ms elapses.");
                Assert.False(view.IsTacticalBodyPaused("dummy"), "Struck figure must resume after hit_stop_ms elapses.");

                // Wait for recovery to finish.
                session.Execute(engine, "wait 300ms");
                view.Show(session);

                // 4. Miss: turn away from dummy and strike empty air -> NO hit-stop!
                session.Execute(engine, "turn right 180");
                session.Execute(engine, "act strike");
                session.Execute(engine, "wait 140ms");
                view.Show(session);

                Assert.Equal(0f, view.FpsHitStopRemaining);
                Assert.False(fpsRig.IsPaused, "A miss must NOT trigger hit-stop pause on the FPS rig.");
                Assert.False(view.IsTacticalBodyPaused("dummy"), "A miss must NOT pause unhit figures.");
            });
        }
        finally
        {
            host.Call(_ => view?.Dispose());
        }
    }

    [Fact]
    public void FpsOwnActionClip_LateJoinAfterRetire_ResumesAtElapsedOffset()
    {
        using TempModules scratch = new();
        (string rulesDir, string artDir, string campDir) = BuildFixture(scratch, "latejoin");
        List<string> containers = new[] { rulesDir, artDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        SceneView? view = null;
        try
        {
            host.Call(engine =>
            {
                ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
                GameSession session = new(library);
                TalesDebugModule debug = new(session, engine, () => { });
                Assert.True(debug.Start("latejoin-camp", "704").Succeeded);

                CampaignRunner runner = session.Runner!;
                runner.DisposeSpatial();
                runner.SpatialBackend = new EngineSpatialBackend(engine.Spatial);

                view = new SceneView(engine, library);
                view.Advance(simulationStep: 1, admittedSteps: 1, stepSeconds: 0.016, hostSeconds: 0.016);
                view.Show(session);

                session.Execute(engine, "turn right 180");
                session.Execute(engine, "act strike");
                view.Show(session);
                (string Clip, long StartMs) initial = Assert.NotNull(view.FpsBodyAction);
                Assert.Equal("fps_strike", initial.Clip);

                // Advance mid-action, retire the view, and create a fresh SceneView (simulating save reload / late join with no ActionPhaseFact in news).
                session.Execute(engine, "wait 100ms");
                view.Show(session); // drains news
                view.Dispose();
                view = null;
                using SceneView joinedView = new(engine, library);
                joinedView.Advance(simulationStep: 2, admittedSteps: 1, stepSeconds: 0.016, hostSeconds: 0.016);
                joinedView.Show(session);

                (string Clip, long StartMs) joined = Assert.NotNull(joinedView.FpsBodyAction);
                Assert.Equal(initial, joined);
                Assert.Null(joinedView.FpsBodyStanding);
            });
        }
        finally
        {
            host.Call(_ => view?.Dispose());
        }
    }
}
