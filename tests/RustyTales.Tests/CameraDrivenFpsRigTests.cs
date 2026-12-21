using System.IO.Compression;
using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Presentation.Spatial;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Focused regressions for Den #12001: camera-driven FPS rigged body placement,
/// <see cref="RenderLayer.Viewmodel"/> lock across camera interpolation/mouselook/kick,
/// current-frame model-space joint FX composition, player socket action FX routing,
/// action clip preservation across look-only republishes, and non-spurious <c>fps_walk</c>.
/// </summary>
public sealed class CameraDrivenFpsRigTests
{
    private static readonly string SentinelGlb = Path.Combine(Rules.RepositoryRoot, "modules", "wizardry-art", "models", "clockwork_sentinel.glb");

    [Fact]
    public void ComputeFpsBodyPose_MatchesLegacyAtLevelPitch_AndKeepsRigPointsScreenSpaceInvariantAcrossPitchesAndYaws()
    {
        Vector3 eye = new(5.25f, 1.45f, 4.75f);
        float eyeHeight = 1.45f;
        Vector3 fpsOffset = new(0.04f, -0.06f, -0.18f);
        const float boundsMinY = -0.12f;
        const float scale = 0.85f;
        const double aspect = 16.0 / 9.0;

        // Sample points in figure-front space (+Z forward): shoulder, right-hand grip, and weapon muzzle ahead of the eye.
        Vector3[] modelPoints =
        [
            new(0.24f, 1.32f, 0.55f),
            new(0.18f, 1.28f, 0.95f),
            new(-0.15f, 1.36f, 0.72f),
        ];

        static CameraDescriptor MakePerspectiveCamera(Vector3 pos, double pitchDeg, double yawDeg) =>
            new(
                new CameraPose(pos, pitchDeg, yawDeg),
                CameraBasisMode.Derived,
                default,
                new CameraProjection(CameraProjectionKind.Perspective, 60.0, 0.0, 0.05, 64.0),
                CameraViewports.Full);

        // 1. At level pitch (0°): pose.Ground matches legacy horizontal fps_offset formula 1:1 across all yaws.
        foreach (double yawDeg in new[] { 0.0, 37.5, 90.0, 180.0, 270.0 })
        {
            FigurePose levelPose = SceneView.ComputeFpsBodyPose(eye, yawDeg, 0.0, eyeHeight, fpsOffset);
            double rad = yawDeg * (Math.PI / 180.0);
            Vector3 legacyGround = new(
                eye.X + ((float)Math.Cos(rad) * fpsOffset.X) + ((float)Math.Sin(rad) * fpsOffset.Z),
                (eye.Y - eyeHeight) + fpsOffset.Y,
                eye.Z + ((float)Math.Sin(rad) * fpsOffset.X) + ((float)(-Math.Cos(rad)) * fpsOffset.Z));

            Assert.True(Vector3.Distance(legacyGround, levelPose.Ground) < 1e-5f, $"Level ground mismatch at yaw {yawDeg}: expected {legacyGround}, got {levelPose.Ground}");
            Assert.NotNull(levelPose.Orientation);

            // Level orientation rotates local +Z to the exact same world direction as upright WorldYaw(yaw).
            Quaternion upright = Quaternion.CreateFromAxisAngle(Vector3.UnitY, TacticalFigures.WorldYaw(yawDeg));
            Vector3 fwdOriented = Vector3.Transform(Vector3.UnitZ, levelPose.Orientation!.Value);
            Vector3 fwdUpright = Vector3.Transform(Vector3.UnitZ, upright);
            Assert.True(Vector3.Distance(fwdOriented, fwdUpright) < 1e-5f, $"Level forward mismatch at yaw {yawDeg}: {fwdOriented} vs {fwdUpright}");
        }

        // 2. Across pitch = 0°, ±45°, ±80° and arbitrary yaws (including non-zero authored facing):
        //    - ResolveSolidPlacement matches Compose(camTransform, viewmodelPlacement) bit-for-bit,
        //    - every rig/weapon point projects through Engine CameraQueries.Project to the EXACT same screen (u, v),
        //    - ResolveSolidAnchor stays camera-space invariant.
        foreach (float authoredFacing in new[] { 0f, MathF.PI * 0.5f, MathF.PI })
        {
            Quaternion toModelLocal = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -authoredFacing);
            Vector3[] authoredLocalPoints = modelPoints.Select(pt => Vector3.Transform(pt, toModelLocal)).ToArray();

            FigurePose vmPose = SceneView.ComputeFpsViewmodelPose(eyeHeight, fpsOffset);
            Transform vmPlacement = vmPose.ResolveSolidPlacement(boundsMinY, scale, authoredFacing, out _);

            CameraDescriptor refCam = MakePerspectiveCamera(eye, pitchDeg: 0.0, yawDeg: 0.0);
            FigurePose refPose = SceneView.ComputeFpsBodyPose(eye, yawDegrees: 0.0, pitchDegrees: 0.0, eyeHeight, fpsOffset);
            Transform refPlacement = refPose.ResolveSolidPlacement(boundsMinY, scale, authoredFacing, out Quaternion? refCustomOrient);
            Assert.NotNull(refCustomOrient);
            Vector3 refAnchor = FigurePose.ResolveSolidAnchor(refPose.Ground, 1.6f, true, refCustomOrient, "hand_r");
            Vector3 refAnchorCamLocal = refAnchor - eye;

            Vector2[] refScreen = authoredLocalPoints
                .Select(pt =>
                {
                    Vector3 worldPt = refPlacement.Translation + Vector3.Transform(pt * refPlacement.Scale, refPlacement.Rotation);
                    CameraProjectionResult proj = WorldCamera.Project(refCam, aspect, worldPt);
                    Assert.True(proj.InFront, $"Reference point {pt} should be in front of camera.");
                    return proj.NormalizedPoint;
                })
                .ToArray();

            foreach (double yawDeg in new[] { 0.0, 37.5, 90.0, 180.0, 270.0 })
            {
                foreach (double pitchDeg in new[] { 0.0, 45.0, -45.0, 80.0, -80.0 })
                {
                    CameraDescriptor cam = MakePerspectiveCamera(eye, pitchDeg, yawDeg);
                    FigurePose pose = SceneView.ComputeFpsBodyPose(eye, yawDeg, pitchDeg, eyeHeight, fpsOffset);
                    Transform placed = pose.ResolveSolidPlacement(boundsMinY, scale, authoredFacing, out Quaternion? customOrient);
                    Assert.NotNull(customOrient);

                    // Viewmodel-layer placement lifted by the camera world transform matches world-space ComputeFpsBodyPose!
                    Transform camWorld = new(eye, SceneView.CameraRotation(yawDeg, pitchDeg), Vector3.One);
                    Transform liftedVm = FigurePose.Compose(camWorld, vmPlacement);
                    Assert.True(Vector3.Distance(placed.Translation, liftedVm.Translation) < 1e-4f);
                    Assert.True(MathF.Abs(Quaternion.Dot(placed.Rotation, liftedVm.Rotation)) > 0.9999f);

                    Vector3 anchor = FigurePose.ResolveSolidAnchor(pose.Ground, 1.6f, true, customOrient, "hand_r");
                    Vector3 anchorCamLocal = Vector3.Transform(anchor - eye, Quaternion.Inverse(camWorld.Rotation));
                    Assert.True(
                        Vector3.Distance(refAnchorCamLocal, anchorCamLocal) < 1e-4f,
                        $"Fallback anchor drifted in camera space at facing={authoredFacing}, yaw={yawDeg}, pitch={pitchDeg}: ref={refAnchorCamLocal}, got={anchorCamLocal}");

                    for (int i = 0; i < authoredLocalPoints.Length; i++)
                    {
                        Vector3 worldPt = placed.Translation + Vector3.Transform(authoredLocalPoints[i] * placed.Scale, placed.Rotation);
                        CameraProjectionResult proj = WorldCamera.Project(cam, aspect, worldPt);
                        Assert.True(proj.InFront, $"Point {i} fell behind camera at yaw={yawDeg}, pitch={pitchDeg}");
                        Assert.True(
                            Vector2.Distance(refScreen[i], proj.NormalizedPoint) < 1e-4f,
                            $"Screen projection drifted at facing={authoredFacing}, yaw={yawDeg}, pitch={pitchDeg}, pt={i}: ref={refScreen[i]}, got={proj.NormalizedPoint}");
                    }
                }
            }
        }
    }

    [Fact]
    public void SceneView_RiggedFpsBody_UsesViewmodelLayer_RoutesSocketActionFx_PreservesActionClip_AndUpdatesWeaponFxImmediately()
    {
        using TempModules scratch = new();
        string artDir = WriteModuleFiles(
            scratch,
            "fpsrig-art",
            """{ "format": 1, "id": "fpsrig-art", "kind": "assets", "version": "0.1.0", "title": "FPS Rig Art", "requires": [], "provenance": "Test fixture." }""",
            ("art.json", """
            [
              { "type": "asset", "id": "gun_sprite", "media": "image", "file": "img/px.png" },
              {
                "type": "asset",
                "id": "fps_body",
                "media": "model",
                "file": "models/sentinel.glb",
                "figure": {
                  "kind": "rigged_glb",
                  "height": 1.6,
                  "fps_offset": [0.02, -0.04, -0.18],
                  "sockets": { "hand_r": { "joint": "hand_r" } },
                  "clips": {
                    "idle": { "clip": "idle", "loop": true },
                    "walk": { "clip": "walk", "loop": true },
                    "attack": { "clip": "attack", "loop": false }
                  }
                }
              },
              {
                "type": "fx",
                "id": "muzzle_fx",
                "duration": 0.25,
                "lights": [{ "color": "#ffdd88", "intensity": 2.0, "range": 3.0 }],
                "sprites": [{ "asset": "gun_sprite", "height": 0.12, "offset": [0, 0, 0] }]
              },
              {
                "type": "attachment",
                "id": "rifle_att",
                "socket": "hand_r",
                "sprite": "gun_sprite",
                "scale": 0.45,
                "fx": "muzzle_fx",
                "fx_offset": [0.0, 0.08, 0.35]
              }
            ]
            """));
        Directory.CreateDirectory(Path.Combine(artDir, "models"));
        File.Copy(SentinelGlb, Path.Combine(artDir, "models", "sentinel.glb"));
        Directory.CreateDirectory(Path.Combine(artDir, "img"));
        File.WriteAllBytes(Path.Combine(artDir, "img", "px.png"), SolidPng(4, 4, 240, 240, 240));

        string rulesDir = WriteModuleFiles(
            scratch,
            "fpsrig-rules",
            """{ "format": 1, "id": "fpsrig-rules", "kind": "ruleset", "version": "0.1.0", "title": "FPS Rig Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "slot", "id": "main_gun", "name": "Main Gun", "kinds": ["primary_weapon"] },
              { "type": "item", "id": "rifle", "name": "Pulse Rifle", "kind": "primary_weapon", "cost": 10, "currency": "coin", "weight": 3 },
              { "type": "class", "id": "marine", "name": "Marine", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "monster", "id": "target_dummy", "name": "Target Dummy", "tracks": { "hp": "20" }, "actions": [], "xp": 10 },
              {
                "type": "timed_action",
                "id": "shoot",
                "name": "Shoot",
                "windup_ms": "200",
                "commit_ms": "200",
                "effect_ms": "100",
                "recovery_ms": "100",
                "target": { "shape": "line", "range": 6, "hits": "foes" },
                "hit": [{ "op": "damage", "track": "hp", "amount": "4" }]
              },
              {
                "type": "timed_action",
                "id": "rally",
                "name": "Rally",
                "windup_ms": "200",
                "commit_ms": "100",
                "effect_ms": "50",
                "recovery_ms": "50"
              },
              { "type": "body", "id": "marine_body", "name": "Marine", "faction": "party", "step_ms": 200, "actions": ["shoot"] },
              { "type": "body", "id": "dummy_body", "name": "Dummy", "faction": "foes", "step_ms": 400, "actions": ["rally"] }
            ]
            """));

        string campDir = WriteModuleFiles(
            scratch,
            "fpsrig-camp",
            """
            {
              "format": 1,
              "id": "fpsrig-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "FPS Rig Camp",
              "requires": [{ "id": "fpsrig-rules", "version": "^0.1.0" }, { "id": "fpsrig-art", "version": "^0.1.0" }],
              "scripts": { "files": ["scripts/fps.ts"] },
              "provenance": "Test fixture."
            }
            """,
            ("campaign.json", """
            [
              { "type": "figure", "id": "marine_fig", "class": "fpsrig-rules:marine", "sprite": "fpsrig-art:fps_body" },
              { "type": "figure", "id": "rifle_fig", "item": "fpsrig-rules:rifle", "attachments": { "hand_r": "fpsrig-art:rifle_att" } },
              {
                "type": "fx_cue",
                "id": "shoot_cue",
                "timed_action": "fpsrig-rules:shoot",
                "windup": { "fx": "fpsrig-art:muzzle_fx", "socket": "hand_r" }
              },
              {
                "type": "fx_cue",
                "id": "rally_cue",
                "timed_action": "fpsrig-rules:rally",
                "windup": { "fx": "fpsrig-art:muzzle_fx", "socket": "hand_r" }
              },
              { "type": "npc", "id": "lead", "character": { "name": "Doomguy", "creation": "fpsrig-rules:std", "levels": [{ "class": "fpsrig-rules:marine", "gain": 20 }], "experience": 0, "attributes": { "str": 10 }, "tracks": { "hp": { "current": 20, "max": 20 } }, "balances": {}, "equipment": ["fpsrig-rules:rifle"], "pack": [], "conditions": [] } },
              {
                "type": "campaign",
                "id": "main",
                "name": "FPS Rig Test",
                "party": { "min": 1, "max": 1 },
                "clock": { "step_ms": 50, "mode": "real_time" },
                "start": { "area": "arena", "entry": "start" },
                "starting_party": ["lead"]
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
                  "hotbar_slots": ["main_gun"],
                  "eye_height": 1.45,
                  "pitch_min": -85,
                  "pitch_max": 85
                },
                "sectors": "sectors/manifest.json",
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
                  { "id": "party", "body": "fpsrig-rules:marine_body", "party": true },
                  { "id": "dummy", "body": "fpsrig-rules:dummy_body", "name": "Target Dummy", "at": [25, 22], "pos": [25.0, 22.0, 0.0], "members": [{ "id": "d1", "monster": "fpsrig-rules:target_dummy", "name": "Target Dummy" }] },
                  { "id": "far_npc", "body": "fpsrig-rules:dummy_body", "name": "Distant Scout", "at": [39, 39], "pos": [39.0, 39.0, 0.0], "members": [{ "id": "f1", "monster": "fpsrig-rules:target_dummy", "name": "Distant Scout" }] }
                ]
              }
            ]
            """),
            ("sectors/manifest.json", """
            { "schema": "sectors/1", "sector_size": 10, "active_radius": 0, "hysteresis_radius": 0, "sectors": [] }
            """),
            ("scripts/fps.ts", """
            command("leader-rag", function () {
              op({ op: "ragdoll_figure", target: "member:1", mode: "limp" });
              op({ op: "sever_figure_part", target: "member:1", bone: "hand_r", velocity: [1, 0, 2] });
            });
            command("far-rally", function () {
              op({ op: "start_action", actor: "far_npc", action: "fpsrig-rules:rally" });
            });
            """),
            ("scripts/out/fps.js", """
            command("leader-rag", function () {
              op({ op: "ragdoll_figure", target: "member:1", mode: "limp" });
              op({ op: "sever_figure_part", target: "member:1", bone: "hand_r", velocity: [1, 0, 2] });
            });
            command("far-rally", function () {
              op({ op: "start_action", actor: "far_npc", action: "fpsrig-rules:rally" });
            });
            """));

        List<string> containers = new[] { rulesDir, artDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        GameSession? session = null;
        SceneView? view = null;
        RiggedGlbFigure? rig = null;

        try
        {
            // Frame 1: Start campaign and publish initial RenderLayer.Viewmodel FPS rig + hand_r weapon so Engine evaluates joints.
            host.Call(engine =>
            {
                ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
                session = new GameSession(library);
                TalesDebugModule debug = new(session, engine, () => { });
                Assert.True(debug.Start("fpsrig-camp", "13").Succeeded);

                CampaignRunner runner = session.Runner!;
                runner.DisposeSpatial();
                runner.SpatialBackend = new EngineSpatialBackend(engine.Spatial);

                view = new SceneView(engine, library);
                view.Show(session);
                view.Tick();

                rig = Assert.IsType<RiggedGlbFigure>(view.PartyLeaderFigure);
                Assert.Equal("idle", view.FpsBodyStanding);

                // R12001-3 & R12001-7 & R12001-8:
                // - Camera publishes with CameraInterpolation.Latest (no _stepSeconds lag behind viewmodel).
                // - Rig, held hand_r weapon, AND mounted weapon FX sprite ALL publish on RenderLayer.Viewmodel,
                //   and BOTH weapon and FX sprite are joint-parented to rig's hand_r via MeshJointAttachment
                //   so they track skeleton animation every frame even at fixed aim without scene republishes!
                Assert.Equal(CameraInterpolation.Latest, view.LastPublishedCameraInterpolation);
                ulong rigObjId = rig.Objects[0];
                AppearanceFact rigFact = Assert.Single(view.PublishedAppearances, f => f.ObjectId == rigObjId);
                Assert.Equal(RenderLayer.Viewmodel, rigFact.Layer);

                MeshJointAttachment[] handJointAtts = view.PublishedJointAttachments.Where(j => j.Joint == "hand_r").ToArray();
                Assert.Equal(2, handJointAtts.Length); // held weapon mesh + mounted FX sprite!
                foreach (MeshJointAttachment att in handJointAtts)
                {
                    (ulong childObjId, _) = att;
                    AppearanceFact childFact = Assert.Single(view.PublishedAppearances, f => f.ObjectId == childObjId);
                    Assert.Equal(RenderLayer.Viewmodel, childFact.Layer);
                    Assert.True(childFact.HasParentObject);
                    Assert.Equal(rigObjId, childFact.ParentObjectId);
                }
            });

            // Frame 2: Engine has now evaluated Frame 1's animation poses (ReadJointPose.Reported == true).
            host.Call(engine =>
            {
                CampaignRunner runner = session!.Runner!;
                AnimationJointPoseResult evaluated = engine.Animation.ReadJointPose(rig!.AnimationInstance!);
                Assert.True(evaluated.Reported, "Expected Engine to report evaluated joint poses on Frame 2.");

                // Verify FigurePose.Compose(Placement, joint.Model) matches Engine's evaluated joint.World!
                FigureSocket handSocket = rig.Socket("hand_r")!;
                JointPose handPose = evaluated.Joints.Span[handSocket.JointIndex];
                Transform composed = FigurePose.Compose(rig.Placement, handPose.Model);
                Assert.True(
                    Vector3.Distance(composed.Translation, handPose.World.Translation) < 1e-4f,
                    $"Composed model joint diverged from Engine World joint: {composed.Translation} vs {handPose.World.Translation}");

                // Refresh at level pitch now that Engine joints are reported so levelWorldFx reflects the real hand_r joint pose.
                view!.Show(session);
                Transform vmPlacementAtLevel = rig.Placement;
                Vector3 levelWorldFx = view.PartyLeaderAttachments.LastFxWorldAnchors["hand_r"];
                Vector3 levelEye = new(25.0f, 1.45f, 25.0f);
                Vector3 levelFxCamLocal = levelWorldFx - levelEye;

                // R12001-9: Joint-bound FX sprite on a scaled attachment (scale 0.45, fx_offset [0, 0.08, 0.35],
                // zero per-layer sprite/light offset) MUST resolve to the EXACT same socket origin as the world light!
                MeshJointAttachment[] levelHandAtts = view.PublishedJointAttachments.Where(j => j.Joint == "hand_r").ToArray();
                Assert.Equal(2, levelHandAtts.Length);
                AppearanceFact spriteJointFact = levelHandAtts
                    .Select(a => { (ulong oid, _) = a; return view.PublishedAppearances.Single(f => f.ObjectId == oid); })
                    .Single(f => f.Transform.Scale == Vector3.One);
                Transform handWorldAtLevel = FigurePose.Compose(
                    new Transform(levelEye, SceneView.CameraRotation(0.0, 0.0), Vector3.One),
                    composed);
                Vector3 resolvedSpriteWorld = handWorldAtLevel.Translation
                    + Vector3.Transform(spriteJointFact.Transform.Translation * handWorldAtLevel.Scale, handWorldAtLevel.Rotation);
                Assert.True(
                    Vector3.Distance(levelWorldFx, resolvedSpriteWorld) < 1e-4f,
                    $"Joint-bound FX sprite shifted away from light/FX origin on scaled attachment: light={levelWorldFx}, sprite={resolvedSpriteWorld}");

                // R12001-4: Pitch sharply to +45° and check on the VERY SAME pitch frame (before next Engine joint readout)
                // that mounted weapon world FX moved immediately to the new pitched grip pose!
                session.Execute(engine, "pitch up 45");
                view.Show(session);
                Assert.Equal("idle", view.FpsBodyStanding);
                Assert.Equal(vmPlacementAtLevel, rig.Placement); // Camera-local viewmodel placement stays invariant!

                Vector3 pitched45WorldFx = view.PartyLeaderAttachments.LastFxWorldAnchors["hand_r"];
                Assert.True(
                    Vector3.Distance(levelWorldFx, pitched45WorldFx) > 0.1f,
                    $"Expected mounted weapon world FX to move immediately on +45° pitch frame (before={levelWorldFx}, after={pitched45WorldFx}).");
                Quaternion camRot45 = SceneView.CameraRotation(0.0, 45.0);
                Vector3 pitched45FxCamLocal = Vector3.Transform(pitched45WorldFx - levelEye, Quaternion.Inverse(camRot45));
                Assert.True(
                    Vector3.Distance(levelFxCamLocal, pitched45FxCamLocal) < 1e-4f,
                    $"Mounted weapon FX drifted in camera space on +45° pitch: ref={levelFxCamLocal}, got={pitched45FxCamLocal}");

                // R12001-8 & R12001-1 DURING an active camera kick + pitch transition (NOT waiting for kick to settle!):
                // Trigger kick, tick once, and IMMEDIATELY fire `act shoot` with `windup.socket = "hand_r"`:
                // Camera uses CameraInterpolation.Latest, so the presented camera, viewmodel hand_r, weapon world FX,
                // AND the shoot muzzle phase FX all align on the exact kicked+pitched frame!
                Vector3 beforeKickFx = view.PartyLeaderAttachments.LastFxWorldAnchors["hand_r"];
                view.TriggerRealtimeCameraImpulse(shake: 0.4f, kick: 0.8f);
                view.Advance(simulationStep: 1, admittedSteps: 1, stepSeconds: 0.016, hostSeconds: 0.016);
                view.Tick();
                Assert.Equal(CameraInterpolation.Latest, view.LastPublishedCameraInterpolation);
                Vector3 duringKickFx = view.PartyLeaderAttachments.LastFxWorldAnchors["hand_r"];
                Assert.True(
                    Vector3.Distance(beforeKickFx, duringKickFx) > 1e-3f,
                    "Expected mounted weapon world FX anchor to track camera kick immediately on Tick().");

                session.Execute(engine, "act shoot");
                view.Show(session);
                Assert.NotNull(view.LastTacticalPhaseFxAnchor);
                Vector3 kickedCameraEye = new(
                    (float)view.CameraReadout()["pose"]!["position"]![0]!.GetValue<double>(),
                    (float)view.CameraReadout()["pose"]!["position"]![1]!.GetValue<double>(),
                    (float)view.CameraReadout()["pose"]!["position"]![2]!.GetValue<double>());
                double kickedYaw = view.CameraReadout()["pose"]!["yaw"]!.GetValue<double>();
                double kickedPitch = view.CameraReadout()["pose"]!["pitch"]!.GetValue<double>();
                Assert.True(kickedPitch > 45.5, $"Expected active kick to pitch camera above 45°, got {kickedPitch}");
                Quaternion kickedCamRot = SceneView.CameraRotation(kickedYaw, kickedPitch);
                Vector3 expectedKickedHandWorld = kickedCameraEye + Vector3.Transform(rig.Anchor("hand_r"), kickedCamRot);
                Assert.True(
                    Vector3.Distance(expectedKickedHandWorld, view.LastTacticalPhaseFxAnchor!.Value) < 1e-2f,
                    $"Expected shoot phase FX at kicked+pitched hand_r {expectedKickedHandWorld}, got {view.LastTacticalPhaseFxAnchor.Value}");

                // R12001-5: A streamed-out non-party NPC body (`far_npc`, outside figure_streaming radius) starting
                // a self-targeted action with `windup.socket = "hand_r"` MUST NOT borrow the player's FPS weapon socket!
                Vector3 savedPartyFxAnchor = view.LastTacticalPhaseFxAnchor!.Value;
                // Pitch down first so if `far_npc` mistakenly borrowed the player's socket, the anchor would move!
                session.Execute(engine, "pitch down 20");
                session.Execute(engine, "far-rally");
                view.Show(session);
                Assert.Equal(savedPartyFxAnchor, view.LastTacticalPhaseFxAnchor.Value);

                // Let kick decay before testing look-only action preservation and ragdoll.
                view.Advance(simulationStep: 2, admittedSteps: 20, stepSeconds: 0.016, hostSeconds: 0.32);
                view.Tick();

                // R12001-2: Pitching while `shoot` action clip is in progress (look-only republish, no new ActionPhaseFact):
                // MUST preserve the active `attack` clip instead of cutting it back to `idle`!
                Assert.Equal("attack", rig.Clip);
                Assert.Null(view.FpsBodyStanding);
                session.Execute(engine, "pitch up 10");
                view.Show(session);
                Assert.Equal("attack", rig.Clip);
                Assert.Null(view.FpsBodyStanding);

                // Once the action finishes (ActionDoneFact), it transitions cleanly back to idle!
                session.Execute(engine, "wait 700ms");
                view.Show(session);
                Assert.Equal("idle", rig.Clip);
                Assert.Equal("idle", view.FpsBodyStanding);

                // Actual horizontal movement still triggers `fps_walk` / `walk`!
                session.Execute(engine, "move north 0.5");
                view.Show(session);
                Assert.Equal("walk", view.FpsBodyStanding);

                // R12001-6: Trigger `ragdoll_figure` and `sever_figure_part` on the FPS leader away from world origin (~25, 25):
                // Frame 2 switches the leader to RenderLayer.Scene at world position and defers Dynamics spawn by 1 evaluation;
                // Frame 3 spawns both ragdoll and severed part near (25, ~1, 25), NEVER near camera-local (0, 0, 0)!
                session.Execute(engine, "leader-rag");
                view.Show(session);
                AppearanceFact ragLeaderFact = Assert.Single(view.PublishedAppearances, f => f.ObjectId == rig.Objects[0]);
                Assert.Equal(RenderLayer.Scene, ragLeaderFact.Layer);
                Assert.True(ragLeaderFact.Transform.Translation.X > 20f && ragLeaderFact.Transform.Translation.Z > 20f);
                Assert.Equal(0, view.Ragdolls.ActiveRagdollCount); // Deferred 1 frame until Engine evaluates world pose!
            });

            // Frame 3: Engine has now evaluated the world-space leader publish at ~(25, 0, 25); Tick() spawns physics there!
            host.Call(_ =>
            {
                view!.Advance(simulationStep: 23, admittedSteps: 1, stepSeconds: 0.016, hostSeconds: 0.016);
                view.Tick();
                Assert.Equal(1, view.Ragdolls.ActiveRagdollCount);
                Assert.True(view.Ragdolls.TryReadRagdoll("member:1", out DynamicsRagdollResult ragResult));
                Assert.True(ragResult.Bones.Length >= 2);
                Vector3 ragRoot = ragResult.Bones.Span[0].Translation;
                Assert.True(
                    ragRoot.X > 20f && ragRoot.Z > 20f,
                    $"Expected leader ragdoll away from origin near (25, *, 25), got {ragRoot}");

                Assert.Equal(1, view.Ragdolls.ActiveSeveredPartCount);
                Assert.True(view.Ragdolls.TryReadSeveredPart("member:1", out DynamicsSeveredPartReadout sevReadout));
                Assert.True(
                    sevReadout.Placement.Translation.X > 20f && sevReadout.Placement.Translation.Z > 20f,
                    $"Expected leader severed part away from origin near (25, *, 25), got {sevReadout.Placement.Translation}");
            });
        }
        finally
        {
            host.Call(_ =>
            {
                view?.Dispose();
            });
        }
    }

    private static string WriteModuleFiles(TempModules scratch, string dirName, string manifestJson, params (string RelPath, string Content)[] files)
    {
        string moduleDir = scratch.Manifest(dirName, manifestJson);
        foreach ((string rel, string content) in files)
        {
            string full = Path.Combine(moduleDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        return moduleDir;
    }

    private static byte[] SolidPng(int width, int height, byte r, byte g, byte b, byte a = 255)
    {
        using MemoryStream png = new();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);

        byte[] ihdr = new byte[13];
        WriteBigEndian(ihdr, 0, width);
        WriteBigEndian(ihdr, 4, height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        WriteChunk(png, "IHDR", ihdr);

        byte[] raw = new byte[height * (1 + (width * 4))];
        for (int y = 0; y < height; y++)
        {
            int row = y * (1 + (width * 4));
            raw[row] = 0;
            for (int x = 0; x < width; x++)
            {
                int px = row + 1 + (x * 4);
                raw[px] = r;
                raw[px + 1] = g;
                raw[px + 2] = b;
                raw[px + 3] = a;
            }
        }

        using MemoryStream compressed = new();
        using (ZLibStream zlib = new(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(raw, 0, raw.Length);
        }

        WriteChunk(png, "IDAT", compressed.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteBigEndian(byte[] target, int offset, int value)
    {
        target[offset] = (byte)(value >> 24);
        target[offset + 1] = (byte)(value >> 16);
        target[offset + 2] = (byte)(value >> 8);
        target[offset + 3] = (byte)value;
    }

    private static void WriteChunk(Stream target, string type, byte[] data)
    {
        byte[] len = new byte[4];
        WriteBigEndian(len, 0, data.Length);
        target.Write(len);
        byte[] typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        target.Write(typeBytes);
        target.Write(data);

        uint crc = 0xFFFFFFFFu;
        foreach (byte b in typeBytes)
        {
            crc = UpdateCrc(crc, b);
        }

        foreach (byte b in data)
        {
            crc = UpdateCrc(crc, b);
        }

        byte[] crcBytes = new byte[4];
        WriteBigEndian(crcBytes, 0, (int)(crc ^ 0xFFFFFFFFu));
        target.Write(crcBytes);
    }

    private static uint UpdateCrc(uint crc, byte b)
    {
        crc ^= b;
        for (int i = 0; i < 8; i++)
        {
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }

        return crc;
    }
}
