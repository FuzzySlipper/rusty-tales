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
/// full 3D <see cref="FigurePose.Orientation"/> on rigged figures, screen-space weapon
/// invariance across yaw/pitch/kick, and non-spurious <c>fps_walk</c> when pitching in place.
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

        // Sample points in model-local space: torso/shoulder, right-hand grip, and weapon muzzle ahead of the eye.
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

        // 2. Across pitch = 0°, ±45°, ±80° and arbitrary yaws (including non-zero authored facing),
        //    every rig/weapon point projects through Engine CameraQueries.Project to the EXACT same screen (u, v)!
        foreach (float authoredFacing in new[] { 0f, MathF.PI * 0.5f, MathF.PI })
        {
            // Express the same front-facing rig/weapon points in the model's authored local frame (rotated by -authoredFacing).
            Quaternion toModelLocal = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -authoredFacing);
            Vector3[] authoredLocalPoints = modelPoints.Select(pt => Vector3.Transform(pt, toModelLocal)).ToArray();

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

                    Vector3 anchor = FigurePose.ResolveSolidAnchor(pose.Ground, 1.6f, true, customOrient, "hand_r");
                    Quaternion camRot = Quaternion.Normalize(
                        Quaternion.CreateFromAxisAngle(Vector3.UnitY, (float)(-yawDeg * (Math.PI / 180.0)))
                        * Quaternion.CreateFromAxisAngle(Vector3.UnitX, (float)(pitchDeg * (Math.PI / 180.0))));
                    Vector3 anchorCamLocal = Vector3.Transform(anchor - eye, Quaternion.Inverse(camRot));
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
    public void SceneView_RiggedFpsBody_TracksCameraPitchAndKickInScreenSpace_WithoutFalseWalk()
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
                    "walk": { "clip": "walk", "loop": true }
                  }
                }
              },
              { "type": "attachment", "id": "rifle_att", "socket": "hand_r", "sprite": "gun_sprite", "scale": 0.45 }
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
              { "type": "body", "id": "marine_body", "name": "Marine", "faction": "party", "step_ms": 200, "actions": [] }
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
              "provenance": "Test fixture."
            }
            """,
            ("campaign.json", """
            [
              { "type": "figure", "id": "marine_fig", "class": "fpsrig-rules:marine", "sprite": "fpsrig-art:fps_body" },
              { "type": "figure", "id": "rifle_fig", "item": "fpsrig-rules:rifle", "attachments": { "hand_r": "fpsrig-art:rifle_att" } },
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
                  "bounds": { "min": [0, 0, -2], "max": [12, 12, 6] },
                  "controls": "fps",
                  "fps_viewmodel": "rigged_body",
                  "hotbar_slots": ["main_gun"],
                  "eye_height": 1.45,
                  "pitch_min": -85,
                  "pitch_max": 85
                },
                "place_mesh": {
                  "materials": [{ "id": "floor_mat", "color": "#444444" }],
                  "parts": [{ "id": "floor", "material": "floor_mat", "boxes": [{ "min": [0, 0, -0.5], "max": [12, 12, 0] }] }]
                },
                "entries": { "start": { "at": [5, 5], "facing": "north", "pos": [5.0, 5.0, 0.0], "yaw": 0 } }
              },
              {
                "type": "tactics",
                "id": "arena",
                "area": "arena",
                "factions": { "party": { "hostile_to": [] } },
                "bodies": [{ "id": "party", "body": "fpsrig-rules:marine_body", "party": true }]
              }
            ]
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
            Assert.True(debug.Start("fpsrig-camp", "13").Succeeded);

            CampaignRunner runner = session.Runner!;
            runner.DisposeSpatial();
            runner.SpatialBackend = new EngineSpatialBackend(engine.Spatial);

            using SceneView view = new(engine, library);
            view.Show(session);

            RiggedGlbFigure rig = Assert.IsType<RiggedGlbFigure>(view.PartyLeaderFigure);
            Assert.Equal("idle", view.FpsBodyStanding);
            Transform levelPlacement = rig.Placement;

            // Sample a local weapon-muzzle point carried rigidly by the rig's Transform:
            Vector3 muzzleLocal = new(0.22f, 1.30f, 0.80f);
            Vector2 ProjectMuzzle()
            {
                Vector3 world = rig.Placement.Translation + Vector3.Transform(muzzleLocal * rig.Placement.Scale, rig.Placement.Rotation);
                CameraProjectionResult? proj = view.ProjectWorldPoint(world);
                Assert.NotNull(proj);
                Assert.True(proj!.Value.InFront);
                return proj.Value.NormalizedPoint;
            }

            Vector2 levelScreen = ProjectMuzzle();
            CameraProjectionResult? levelHandProj = view.ProjectWorldPoint(rig.Anchor("hand_r"));
            Assert.NotNull(levelHandProj);

            // Pitch up +45° in place: rig must pitch rigidly with the camera, keep exact screen alignment, and NOT trigger fps_walk!
            runner.Execute("pitch up 45", DeterministicRandom.Shared);
            view.Show(session);
            Assert.Equal("idle", view.FpsBodyStanding);
            Assert.NotEqual(levelPlacement.Rotation, rig.Placement.Rotation);
            Assert.True(Vector2.Distance(levelScreen, ProjectMuzzle()) < 1e-4f, $"Screen muzzle drifted at +45° pitch: {levelScreen} vs {ProjectMuzzle()}");

            // Pitch down to -80° (125° down from +45°): still idle and locked to exact same screen coordinates!
            runner.Execute("pitch down 125", DeterministicRandom.Shared);
            view.Show(session);
            Assert.Equal("idle", view.FpsBodyStanding);
            Assert.True(Vector2.Distance(levelScreen, ProjectMuzzle()) < 1e-4f, $"Screen muzzle drifted at -80° pitch: {levelScreen} vs {ProjectMuzzle()}");

            // Camera kick/shake impulse between Show() calls: Tick() must re-place the FPS rig on the exact same frame (zero 1-frame lag)!
            Transform beforeKick = rig.Placement;
            view.TriggerRealtimeCameraImpulse(shake: 0.4f, kick: 0.8f);
            view.Advance(simulationStep: 1, admittedSteps: 1, stepSeconds: 0.016, hostSeconds: 0.016);
            view.Tick();
            Assert.NotEqual(beforeKick, rig.Placement);
            Assert.True(Vector2.Distance(levelScreen, ProjectMuzzle()) < 1e-4f, $"Screen muzzle drifted during camera kick Tick(): {levelScreen} vs {ProjectMuzzle()}");

            // Return to level pitch deterministically (after kick decays):
            view.Advance(simulationStep: 2, admittedSteps: 20, stepSeconds: 0.016, hostSeconds: 0.32);
            view.Tick();
            runner.Execute("pitch level", DeterministicRandom.Shared);
            view.Show(session);
            Assert.Equal("idle", view.FpsBodyStanding);
            Assert.True(Vector3.Distance(levelPlacement.Translation, rig.Placement.Translation) < 1e-4f);
            Assert.True(Quaternion.Dot(levelPlacement.Rotation, rig.Placement.Rotation) > 0.9999f);

            // Actual horizontal movement MUST still trigger fps_walk!
            runner.Execute("move north 0.5", DeterministicRandom.Shared);
            view.Show(session);
            Assert.Equal("walk", view.FpsBodyStanding);
        });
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
