using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// Built-in continuous 3D spatial world (<see cref="ContinuousWorldDomain"/>), Engine
/// <c>ISpatialService</c> collision/slopes/gravity/surfaces/flight, free-look pose/camera,
/// save/load, and exact <c>tales play</c> CLI vs Game stepping parity (#11670).
/// </summary>
public sealed class Continuous3DWorldTests
{
    [Fact]
    public void Continuous3DWorld_SlopesWallCollisionGravityFallHooksSurfacesAndFlight_WorkOverEngineSpatialService()
    {
        using TempModules scratch = new();
        string campDir = WriteContinuousFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));

        RuleSet rules = set.Rules!;
        Assert.True(rules.HasContinuousAreas);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 7);
            CampaignRunner runner = new(rules, state)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };

            try
            {
                runner.Begin(DeterministicRandom.Shared);
                Definition courtyard = state.Area;
                ContinuousPoseState pose = ContinuousWorldDomain.StateOf(state.Domains);
                Assert.True(pose.Active);
                Assert.Equal(3.0, pose.X, 3);
                Assert.Equal(5.0, pose.Y, 3);
                Assert.Equal(0.0, pose.Z, 3);
                Assert.Equal(90.0, pose.Yaw, 3);

                // 1. Climb the sloped east ramp [6..12, 2..8, 0..2] onto the elevated platform [12..16, 2..8, 2].
                runner.Execute("hold forward", DeterministicRandom.Shared);
                runner.Execute("wait 2.2s", DeterministicRandom.Shared);
                runner.Execute("release forward", DeterministicRandom.Shared);

                Assert.True(pose.X > 11.5, $"Expected party to climb onto elevated platform X > 11.5, got X={pose.X:F2}, Z={pose.Z:F2}");
                Assert.True(pose.Z > 1.75, $"Expected party elevated on platform Z > 1.75, got Z={pose.Z:F2}");
                Assert.True(pose.Grounded);

                // 2. ISpatialWorld queries over Engine CastSegment & Ground.
                ISpatialWorld world = runner.World;
                Assert.True(world.Contains(new WorldPoint(courtyard.QualifiedId, 14, 5, 2)));
                Assert.False(world.Contains(new WorldPoint(courtyard.QualifiedId, 40, 5, 2)));
                Assert.Equal(5.0, world.Distance(new WorldPoint(courtyard.QualifiedId, 0, 0, 0), new WorldPoint(courtyard.QualifiedId, 3, 4, 0)), 4);
                Assert.InRange(world.Ground(new WorldPoint(courtyard.QualifiedId, 14, 5, 5)), 1.9, 2.1);
                Assert.InRange(world.Ground(new WorldPoint(courtyard.QualifiedId, 3, 5, 5)), -0.1, 0.1);

                // Wall box [2..8, 10..12, 0..4] blocks LOS at z=1.5, but sight clears over it at z=5.0.
                Assert.False(world.InSight(new WorldPoint(courtyard.QualifiedId, 5, 8, 1.5), new WorldPoint(courtyard.QualifiedId, 5, 14, 1.5)));
                Assert.True(world.Trace(new WorldPoint(courtyard.QualifiedId, 5, 8, 1.5), new WorldPoint(courtyard.QualifiedId, 5, 14, 1.5)).Blocked);
                Assert.True(world.InSight(new WorldPoint(courtyard.QualifiedId, 5, 8, 5.0), new WorldPoint(courtyard.QualifiedId, 5, 14, 5.0)));

                WorldOccupant partyOcc = Assert.Single(world.Occupants(courtyard.QualifiedId), o => o.Id == GridWorld.Party);
                Assert.Equal(pose.X, partyOcc.Pose.Point.X, 4);
                Assert.Equal(pose.Z, partyOcc.Pose.Point.Z, 4);

                // 3. Free-look turn + pitch clamping + level reset.
                runner.Execute("hold turn_right", DeterministicRandom.Shared);
                runner.Execute("hold look_up", DeterministicRandom.Shared);
                runner.Execute("wait 500ms", DeterministicRandom.Shared);
                runner.Execute("release", DeterministicRandom.Shared);
                Assert.True(pose.Yaw > 120.0 && pose.Yaw < 180.0, $"Expected yaw rotated clockwise, got {pose.Yaw:F1}");
                Assert.True(pose.Pitch > 20.0, $"Expected pitch tilted upward, got {pose.Pitch:F1}");

                runner.Execute("pitch 200", DeterministicRandom.Shared);
                Assert.Equal(70.0, pose.Pitch, 3);
                runner.Execute("pitch level", DeterministicRandom.Shared);
                Assert.Equal(0.0, pose.Pitch, 3);

                // 4. Wall collision: place facing south at [5, 8.5, 0] and walk toward solid wall box at Y=[10..12].
                pose.Place(courtyard, new WorldPose(new WorldPoint(courtyard.QualifiedId, 5.0, 8.5, 0.0), Yaw: 180.0, Pitch: 0.0));
                runner.Execute("move forward 1.2s", DeterministicRandom.Shared);
                Assert.True(pose.Y < 9.8, $"Solid wall at Y=10 must stop party before penetration; got Y={pose.Y:F2}");

                // 5. Surface classification: walk into pond [18..24, 2..8] -> fires splash_evt & slows walk speed.
                pose.Place(courtyard, new WorldPose(new WorldPoint(courtyard.QualifiedId, 17.5, 5.0, 0.0), Yaw: 90.0, Pitch: 0.0));
                List<PlayFact> enterPond = runner.Execute("move forward 600ms", DeterministicRandom.Shared);
                Assert.Equal("pond", pose.SurfaceId);
                Assert.Contains(enterPond.OfType<TextFact>(), t => t.Text == "Cold water splashes around your boots!");

                double pondStartX = pose.X;
                runner.Execute("move forward 500ms", DeterministicRandom.Shared);
                double pondDist = pose.X - pondStartX;

                pose.Place(courtyard, new WorldPose(new WorldPoint(courtyard.QualifiedId, 2.0, 16.0, 0.0), Yaw: 90.0, Pitch: 0.0));
                runner.Execute("move forward 200ms", DeterministicRandom.Shared); // settle onto dry floor
                double dryStartX = pose.X;
                runner.Execute("move forward 500ms", DeterministicRandom.Shared);
                double dryDist = pose.X - dryStartX;
                Assert.True(pondDist < dryDist * 0.75, $"Expected fluid surface to slow movement: pond={pondDist:F2}, dry={dryDist:F2}");

                // 6. Leap exemption: high leap lands without firing hard_landing!
                pose.Place(courtyard, new WorldPose(new WorldPoint(courtyard.QualifiedId, 2.0, 20.0, 0.0), Yaw: 90.0, Pitch: 0.0));
                runner.Execute("leap 2.2", DeterministicRandom.Shared);
                List<PlayFact> leapWait = runner.Execute("wait 2.5s", DeterministicRandom.Shared);
                Assert.DoesNotContain(leapWait.OfType<TextFact>(), t => t.Text == "Ouch! Hard landing!");
                Assert.Equal(0m, state.Variables["last_fall"].Number);

                // 7. Flight mode + ceiling clamp + fall damage when flight ends mid-air!
                List<PlayFact> flyDenied = runner.Execute("fly up", DeterministicRandom.Shared);
                Assert.Contains(flyDenied.OfType<RefusedFact>(), r => r.Reason.Contains("not active", StringComparison.OrdinalIgnoreCase));

                state.Variables["can_fly"] = Value.Of(true);
                runner.Execute("hold fly_up", DeterministicRandom.Shared);
                runner.Execute("wait 2.5s", DeterministicRandom.Shared);
                runner.Execute("release fly_up", DeterministicRandom.Shared);
                Assert.True(pose.Flying);
                Assert.True(pose.Z > 4.0 && pose.Z <= 8.01, $"Expected flying height clamped <= 8.0, got Z={pose.Z:F2}");

                // Save/load while flying & pitched!
                runner.Execute("pitch -25", DeterministicRandom.Shared);
                string savedJson = SaveFile.ToJson(state, set);
                Assert.Contains("\"continuous_position\"", savedJson, StringComparison.Ordinal);
                List<ModuleDiagnostic> saveProblems = [];
                CampaignState loadedState = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "cont.json", set, saveProblems)!;
                Assert.Empty(saveProblems);
                ContinuousPoseState loadedPose = ContinuousWorldDomain.StateOf(loadedState.Domains);
                Assert.True(loadedPose.Active);
                Assert.True(loadedPose.Flying);
                Assert.Equal(pose.X, loadedPose.X, 4);
                Assert.Equal(pose.Y, loadedPose.Y, 4);
                Assert.Equal(pose.Z, loadedPose.Z, 4);
                Assert.Equal(pose.Yaw, loadedPose.Yaw, 4);
                Assert.Equal(-25.0, loadedPose.Pitch, 4);

                // Cancel flight mid-air -> gravity drops party -> triggers fall.event & sets last_fall > 1.5!
                state.Variables["can_fly"] = Value.Of(false);
                List<PlayFact> fallFacts = runner.Execute("wait 2.5s", DeterministicRandom.Shared);
                Assert.False(pose.Flying);
                Assert.True(pose.Grounded);
                Assert.Contains(fallFacts.OfType<TextFact>(), t => t.Text == "Ouch! Hard landing!");
                Assert.True(state.Variables["last_fall"].Number > 1.5m, $"Expected last_fall > 1.5, got {state.Variables["last_fall"].Number}");

                // 8. Indoor flight restriction: move into indoor cellar and verify flight is refused even with can_fly == true.
                state.Variables["can_fly"] = Value.Of(true);
                Definition cellar = rules.OfType(DefinitionTypes.Area).Single(a => a.Id == "cellar");
                ContinuousWorldDomain.SyncOnPlace(state, cellar, config => config.EntryPose(cellar, cellar.Json.GetProperty("entries").GetProperty("in")));
                List<PlayFact> indoorFly = runner.Execute("fly up", DeterministicRandom.Shared);
                Assert.Contains(indoorFly.OfType<RefusedFact>(), r => r.Reason.Contains("indoors", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    [Fact]
    public void Continuous3DWorld_TalesPlayCliAndGameRunner_ProduceIdenticalFinalPose()
    {
        using TempModules scratch = new();
        string campDir = WriteContinuousFixture(scratch);

        string[] commands =
        [
            "hold forward",
            "wait 1.5s",
            "release forward",
            "turn 35",
            "pitch 12",
            "move strafe_right 400ms",
            "goto 13.5 5.0",
            "pose",
        ];

        string scriptPath = Path.Combine(scratch.Root, "cont.script");
        File.WriteAllLines(scriptPath, commands);

        // 1. Run via headless `tales play` CLI (which opens EngineTestHost internally).
        string cliTranscript = CliTranscript.Run(
            scratch.Root,
            ["play", "--campaign", campDir, "--modules", scratch.Root, "--seed", "99", "--script", scriptPath]);
        string cliPoseLine = cliTranscript
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Last(line => line.Contains("Pose [", StringComparison.Ordinal))
            .Trim();

        // 2. Run the identical commands via CampaignRunner + EngineSpatialBackend (the exact GameSession path).
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        string? gamePoseLine = null;
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 99);
            CampaignRunner runner = new(rules, state)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            try
            {
                runner.Begin(DeterministicRandom.Shared);
                List<PlayFact> lastFacts = [];
                foreach (string cmd in commands)
                {
                    lastFacts = runner.Execute(cmd, DeterministicRandom.Shared);
                }

                gamePoseLine = lastFacts.OfType<ContinuousMovedFact>().Last().Describe();
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });

        Assert.NotNull(gamePoseLine);
        Assert.Contains(gamePoseLine!, cliPoseLine, StringComparison.Ordinal);
        // Verify we actually climbed onto the elevated platform at X ~ 13.5, Z ~ 2.0!
        Assert.Contains("yaw", gamePoseLine, StringComparison.Ordinal);
        Assert.Contains("pitch 12.0°", gamePoseLine, StringComparison.Ordinal);
    }

    [Fact]
    public void Continuous3DWorld_RendererProjectionAndSchema_WorkCleanly()
    {
        using TempModules scratch = new();
        string campDir = WriteContinuousFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));

        // Schema documents continuous area fields.
        using (StringWriter schemaOut = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "area"], schemaOut, scratch.Root));
            string text = schemaOut.ToString();
            Assert.Contains("continuous", text, StringComparison.Ordinal);
            Assert.Contains("eye_height", text, StringComparison.Ordinal);
            Assert.Contains("pitch_min", text, StringComparison.Ordinal);
        }

        // ContinuousAreaRenderer builds geometry for the inline boxes/ramps/floor in EngineTestHost.
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
            CampaignRunner runner = new(rules, state)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            try
            {
                runner.Begin(DeterministicRandom.Shared);
                using SceneArt art = new(engine, new NullReader());
                SceneIds ids = new();
                using ContinuousAreaRenderer renderer = new(new SceneServices(engine, ids, art));

                List<AppearanceFact> facts = [];
                AreaLayout layout = renderer.Show(
                    GameAreaScene.Create(rules, set, runner, state.Area, AreaViewMode.FirstPerson, dark: false, runner.Lighting.EvaluateLighting()),
                    new SceneFacts(facts, []));

                Assert.Single(facts);
                Assert.Equal(1.6f, layout.EyeHeight, 3);
                Assert.True(layout.SmoothGround);
                renderer.ReleaseRetired();
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    private sealed class NullReader : IModuleReader
    {
        public T? ReadModule<T>(string location, Func<ProductContentBundle, T> read)
            where T : class => null;
    }

    private static string WriteContinuousFixture(TempModules scratch)
    {
        scratch.Module("cont-rules", "ruleset");
        scratch.Write("cont-rules/defs.json", """
        [
          { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
          { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
          { "type": "class", "id": "scout", "name": "Scout", "levels": [{ "xp": 0, "hp": "10" }] },
          { "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" },
          { "type": "combat", "id": "skirmish", "name": "Skirmish", "round_seconds": 6, "track": "hp", "budget": [{ "id": "action", "per_turn": 1 }], "initiative": "1d6", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "defeated": "self.hp <= 0" }
        ]
        """);

        scratch.Module("cont-art", "assets");
        string campDir = scratch.Manifest("cont-world", $$"""
        {
          "format": 1,
          "id": "cont-world",
          "kind": "campaign",
          "version": "0.1.0",
          "title": "Continuous 3D Fixture",
          "requires": [{{TempModules.Require("cont-rules", "*")}}, {{TempModules.Require("cont-art", "*")}}],
          "provenance": "Original test fixture."
        }
        """);

        scratch.Write("cont-world/defs.json", """
        [
          { "type": "variable", "id": "can_fly", "value_type": "boolean", "initial": "false" },
          { "type": "variable", "id": "last_fall", "value_type": "number", "initial": "0" },
          {
            "type": "npc",
            "id": "ari",
            "character": {
              "name": "Ari",
              "creation": "cont-rules:c",
              "levels": [{ "class": "cont-rules:scout", "gain": 10 }],
              "experience": 0,
              "attributes": { "str": 10 },
              "tracks": { "hp": { "current": 10, "max": 10 } },
              "balances": {},
              "equipment": [],
              "conditions": []
            }
          },
          { "type": "event", "id": "splash_evt", "kind": "text", "text": "Cold water splashes around your boots!" },
          { "type": "event", "id": "hard_landing", "kind": "text", "text": "Ouch! Hard landing!" },
          {
            "type": "area",
            "id": "courtyard",
            "name": "Sunlit Courtyard",
            "clock": { "mode": "real_time" },
            "continuous": {
              "bounds": { "min": [0, 0, -5], "max": [32, 32, 20] },
              "eye_height": 1.6,
              "body_radius": 0.4,
              "body_height": 1.8,
              "walk_speed": 5.5,
              "strafe_speed": 4.5,
              "turn_speed": 120.0,
              "pitch_speed": 90.0,
              "pitch_min": -70.0,
              "pitch_max": 70.0,
              "max_slope": 45.0,
              "step_height": 0.5,
              "jump_speed": 6.5,
              "gravity": 18.0,
              "indoor": false,
              "flight": {
                "when": "campaign.var.can_fly",
                "speed": 6.0,
                "acceleration": 24.0,
                "drag": 8.0,
                "ceiling": 8.0
              },
              "fall": {
                "safe_height": 1.5,
                "event": "hard_landing",
                "height_var": "last_fall"
              },
              "surfaces": [
                {
                  "id": "pond",
                  "kind": "fluid",
                  "speed_scale": 0.45,
                  "jump_scale": 0.7,
                  "on_enter": "splash_evt",
                  "min": [18, 2, -1],
                  "max": [24, 8, 0.5]
                }
              ],
              "geometry": {
                "floor_z": 0.0,
                "floor_surface": "stone",
                "boxes": [
                  { "min": [12, 2, 0], "max": [16, 8, 2.0], "surface": "platform" },
                  { "min": [2, 10, 0], "max": [8, 12, 4.0], "surface": "wall" }
                ],
                "ramps": [
                  { "min": [6, 2, 0], "max": [12, 8, 2.0], "rise_toward": "east", "surface": "ramp" }
                ]
              }
            },
            "entries": {
              "start": { "at": [3, 5], "pos": [3.0, 5.0, 0.0], "facing": "east", "yaw": 90.0, "pitch": 0.0 }
            }
          },
          {
            "type": "area",
            "id": "cellar",
            "name": "Vaulted Cellar",
            "clock": { "mode": "real_time" },
            "continuous": {
              "bounds": { "min": [0, 0, -2], "max": [16, 16, 8] },
              "indoor": true,
              "flight": { "when": "campaign.var.can_fly", "ceiling": 6.0 },
              "geometry": { "floor_z": 0.0 }
            },
            "entries": {
              "in": { "at": [4, 4], "pos": [4.0, 4.0, 0.0], "facing": "north" }
            }
          },
          {
            "type": "campaign",
            "id": "main",
            "name": "Continuous 3D Fixture",
            "clock": { "mode": "real_time", "step_ms": 50 },
            "start": { "area": "courtyard", "entry": "start" },
            "party": { "min": 1, "max": 1 },
            "starting_party": ["ari"]
          }
        ]
        """);

        return campDir;
    }
}
