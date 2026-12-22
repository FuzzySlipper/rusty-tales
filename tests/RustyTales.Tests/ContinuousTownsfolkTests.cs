using System.Numerics;
using System.Text.Json;
using System.Text;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// Focused tests for #11763: continuous 3D <c>do: "wander"</c> &amp; <c>do: "patrol"</c> tactical behaviors,
/// smooth continuous body walk interpolation &amp; sustained <c>"walk"</c> clip hold in <see cref="TacticalFigures"/>,
/// and friendly tactical body <c>scene</c>/<c>event</c>/<c>label</c> reticle interaction.
/// </summary>
public sealed class ContinuousTownsfolkTests
{
    [Fact]
    public void ContinuousWander_TetheredToSpawnAvoidsFluidWaterAndPersistsAcrossSave()
    {
        using TempModules scratch = new();
        string campDir = WriteTownsfolkFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 37);
            CampaignRunner runner = new(rules, state) { SpatialBackend = new EngineSpatialBackend(engine.Spatial) };
            runner.Begin(DeterministicRandom.Shared);

            TacticsState tactics = TacticsDomain.StateOf(state.Domains);
            TacticalBody villager = tactics.Areas[state.Area.QualifiedId]["villager"];
            Assert.True(villager.HasWorldPose);
            double startX = villager.WorldX!.Value;
            double startY = villager.WorldY!.Value;

            bool everMoved = false;
            bool everPaused = false;
            for (int step = 0; step < 30; step++)
            {
                runner.Execute("wait 200ms", DeterministicRandom.Shared);
                double x = villager.WorldX!.Value;
                double y = villager.WorldY!.Value;

                // Never enter the fluid water zone (x >= 12.0).
                Assert.True(x < 12.0, $"Villager wandered into water at x={x:F2}, y={y:F2}");

                // Always remain within spawn tether radius (6.0u + small steering margin).
                double distFromAnchor = Math.Sqrt(((x - startX) * (x - startX)) + ((y - startY) * (y - startY)));
                Assert.True(distFromAnchor <= 7.0, $"Villager exceeded tether radius: {distFromAnchor:F2}u from spawn");

                if (distFromAnchor > 0.25)
                {
                    everMoved = true;
                }

                if (villager.Mind is { WanderPaused: true })
                {
                    everPaused = true;
                }
            }

            Assert.True(everMoved, "Expected wandering villager to stroll away from spawn.");
            Assert.True(everPaused, "Expected wandering villager to pause naturally upon arriving/re-picking.");

            // Save/load preserves mind wander state cleanly.
            string saved = SaveFile.ToJson(state, set);
            List<ModuleDiagnostic> problems = [];
            CampaignState restored = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "wander.save.json", set, problems)!;
            Assert.Empty(problems);
            TacticalBody restoredVillager = TacticsDomain.StateOf(restored.Domains).Areas[restored.Area.QualifiedId]["villager"];
            Assert.NotNull(restoredVillager.Mind);
            Assert.Equal(villager.Mind!.WanderPaused, restoredVillager.Mind!.WanderPaused);
            Assert.Equal(villager.Mind.WanderUntilMs, restoredVillager.Mind.WanderUntilMs);
        });
    }

    [Fact]
    public void ContinuousPatrol_LoopsThroughWaypoints()
    {
        using TempModules scratch = new();
        string campDir = WriteTownsfolkFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 11);
            CampaignRunner runner = new(rules, state) { SpatialBackend = new EngineSpatialBackend(engine.Spatial) };
            runner.Begin(DeterministicRandom.Shared);

            TacticsState tactics = TacticsDomain.StateOf(state.Domains);
            TacticalBody guard = tactics.Areas[state.Area.QualifiedId]["guard"];
            double startX = guard.WorldX!.Value;

            HashSet<int> visitedWaypoints = [];
            for (int step = 0; step < 60; step++)
            {
                runner.Execute("wait 250ms", DeterministicRandom.Shared);
                if (guard.Mind is BehaviorMind m)
                {
                    visitedWaypoints.Add(m.WaypointIndex);
                }
            }

            Assert.True(visitedWaypoints.Contains(1) && visitedWaypoints.Contains(2),
                $"Expected patrol guard to traverse waypoints cleanly (visited: {string.Join(", ", visitedWaypoints.Order())}, pos=({guard.WorldX:F2}, {guard.WorldY:F2})).");
        });
    }

    [Fact]
    public void FriendlyTacticalBody_ReticleUseAndTalk_TurnsTowardPartyPausesWanderAndRunsEvent()
    {
        using TempModules scratch = new();
        string campDir = WriteTownsfolkFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 9);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Place party just south of villager [8, 8], facing north (yaw = 0).
        ContinuousPoseState pose = ContinuousWorldDomain.StateOf(state.Domains);
        pose.X = 8.0;
        pose.Y = 9.5;
        pose.Z = 0.0;
        pose.Yaw = 0.0;
        pose.Pitch = 0.0;

        // Ensure villager starts facing north (away from party).
        TacticalBody villager = TacticsDomain.StateOf(state.Domains).Areas[state.Area.QualifiedId]["villager"];
        villager.SetWorldPose(8.0, 8.0, 0.0, 0.0);
        villager.Mind = new BehaviorMind { State = "stroll", SinceMs = 0, NextMs = 200, WanderGoal = (6.0, 6.0), WanderPaused = false };

        WorldInteraction.Evaluation eval = WorldInteraction.Evaluate(runner);
        Assert.NotNull(eval.Focused);
        Assert.Equal("villager", eval.Focused!.Id);
        Assert.Equal("character", eval.Focused.Kind);
        Assert.Equal("Greet Villager", eval.Focused.Label);
        Assert.True(eval.Focused.Acquirable);

        // Hostile goblin (even if configured with an event) must NOT appear as an interactable NPC.
        Assert.DoesNotContain(eval.Candidates, c => c.Id == "goblin");

        // `use` triggers talk on friendly tactical body: turns villager south (~180 deg) toward party, pauses wander, runs event.
        List<PlayFact> useFacts = runner.Execute("use", DeterministicRandom.Shared);
        Assert.Contains(useFacts, f => f is WorldInteractionFact wif && wif.TargetId == "villager" && wif.TargetKind == "character");
        Assert.Contains(useFacts, f => f is TextFact tf && tf.Text.Contains("Fine day on Emerald Isle"));
        Assert.True(state.Variables["greeted"].Boolean);
        Assert.InRange(villager.Yaw!.Value, 175.0, 185.0);
        Assert.True(villager.Mind!.WanderPaused);

        // Explicit `talk villager` also works directly.
        List<PlayFact> talkFacts = runner.Execute("talk villager", DeterministicRandom.Shared);
        Assert.Contains(talkFacts, f => f is TextFact tf && tf.Text.Contains("Fine day on Emerald Isle"));
    }

    [Fact]
    public void SchemaAndValidation_DocumentsWanderWaypointsAndRejectsDualSceneEvent()
    {
        using TempModules scratch = new();
        StringWriter behSchema = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "tactical_behavior", "--json"], behSchema, scratch.Root));
        Assert.Contains("wander", behSchema.ToString());
        Assert.Contains("pause_min_ms", behSchema.ToString());
        Assert.Contains("speed_scale", behSchema.ToString());

        StringWriter tacSchema = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "tactics", "--json"], tacSchema, scratch.Root));
        Assert.Contains("waypoints", tacSchema.ToString());
        Assert.Contains("label", tacSchema.ToString());

        // Dual scene + event fails validation cleanly.
        string badDir = WriteTownsfolkFixture(scratch, dualInteract: true);
        ModuleSet badSet = ModuleLoader.Load(badDir, [scratch.Root]);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Message.Contains("at most one of \"scene\" or \"event\""));
    }

    [Fact]
    public void TacticalFigures_ContinuousStep_TweensSmoothlyAndHoldsWalkBetweenThinkTicks()
    {
        using TempModules scratch = new();
        string campDir = WriteTownsfolkFixture(scratch, includeAnimatedSprite: true);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        List<string> packs = new[] { "rules", "town-art", "town" }
            .Select(dir => EngineContentTests.Pack(Path.Combine(scratch.Root, dir), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;
            ModuleSet loadedSet = library.Load(bundle, []);
            RuleSet rules = loadedSet.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 5);
            CampaignRunner runner = new(rules, state) { SpatialBackend = new EngineSpatialBackend(engine.Spatial) };
            runner.Begin(DeterministicRandom.Shared);

            SceneIds ids = new();
            using SceneArt art = new(engine, library);
            SceneServices services = new(engine, ids, art);
            using SceneRenderers renderers = GameRenderers.BuiltIn().Open(services);
            using EnvironmentalFx envFx = new(engine, ids);
            using CombatChoreography fx = new(engine, ids, envFx, art.TextureFor);
            using Appearance shotApp = engine.Graphics.CreatePrimitive(new PrimitiveAppearanceRequest(PrimitiveGeometry.Cube, false, new Color(1f, 1f, 0f, 1f)));
            using TacticalFigures figures = new(engine, ids, renderers, fx, (_, _) => { }, shotApp, shotApp);

            Definition area = state.Area;
            AreaLighting lighting = runner.Lighting.EvaluateLighting(area);
            AreaScene areaScene = GameAreaScene.Create(rules, loadedSet, runner, area, AreaViewMode.FirstPerson, false, lighting);
            TacticalBody villager = TacticsDomain.StateOf(state.Domains).Areas[area.QualifiedId]["villager"];
            // Keep villager paused so Advance() moves the clock cleanly without triggering extra AI steps in the middle of our frame assertions.
            villager.Mind = new BehaviorMind { State = "stroll", SinceMs = 0, NextMs = 10_000, WanderPaused = true, WanderUntilMs = 10_000 };

            // Frame 1: initial placement at [8, 8].
            villager.SetWorldPose(8.0, 8.0, 0.0, 90.0);
            figures.Show(areaScene, [], (_, _) => 0f, Vector3.Zero, Vector3.UnitZ);
            SceneFacts f1 = new([], []);
            figures.Emit(f1);
            engine.Graphics.PublishChanges(new AppearanceChangesRequest(f1.Appearances.ToArray(), Array.Empty<ulong>(), Array.Empty<MeshJointAttachment>()));
            figures.StartTweens();
            Assert.Empty(figures.Started);

            // Frame 2: villager advances 0.5u east on a think tick -> smooth linear world-clock tween starts.
            villager.SetWorldPose(8.5, 8.0, 0.0, 90.0);
            figures.Show(areaScene, [], (_, _) => 0f, Vector3.Zero, Vector3.UnitZ);
            SceneFacts f2 = new([], []);
            figures.Emit(f2);
            engine.Graphics.PublishChanges(new AppearanceChangesRequest(f2.Appearances.ToArray(), Array.Empty<ulong>(), Array.Empty<MeshJointAttachment>()));
            figures.StartTweens();
            Assert.NotEmpty(figures.Started);
            Assert.Equal("walk", figures.StandingOf("villager"));

            // Frame 3: 50ms later (between 200ms think ticks, no new position delta yet) -> walk clip stays held without flickering to idle.
            runner.Advance(50, DeterministicRandom.Shared);
            figures.Show(areaScene, [], (_, _) => 0f, Vector3.Zero, Vector3.UnitZ);
            Assert.Equal("walk", figures.StandingOf("villager"));

            // Frame 4: after grace window elapses with no further movement -> returns cleanly to idle.
            runner.Advance(450, DeterministicRandom.Shared);
            figures.Show(areaScene, [], (_, _) => 0f, Vector3.Zero, Vector3.UnitZ);
            Assert.Equal("idle", figures.StandingOf("villager"));

            // Also verify world-time AdvanceWalkHolds() alone returns a stopped figure to idle even without another Show() call.
            villager.SetWorldPose(9.0, 8.0, 0.0, 90.0);
            figures.Show(areaScene, [], (_, _) => 0f, Vector3.Zero, Vector3.UnitZ);
            Assert.Equal("walk", figures.StandingOf("villager"));
            Assert.True(figures.AdvanceWalkHolds(0.5f));
            Assert.Equal("idle", figures.StandingOf("villager"));

            // Verify unlit sprite figures default to alpha-mask (writing depth so horizon distance fog never bleeds through).
            Definition spriteAsset = rules.OfType(DefinitionTypes.Asset).Single(a => a.Id == "villager_sprite");
            SpriteArt? admitted = art.SpriteArtOf(GameAreaScene.CreateFigureRequest(rules, loadedSet, spriteAsset, new Dictionary<string, int>(), FigureBillboard.Upright).Resources, spriteAsset);
            Assert.NotNull(admitted);
            Assert.Equal(SpriteAlphaMode.Mask, admitted!.UnlitAlphaMode);

            // Verify GameSession.AdvanceClock signals scene refresh on silent continuous wander/patrol steps without adding journal entries.
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "77" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            Assert.NotNull(session.Runner);
            session.Runner!.SpatialBackend = new EngineSpatialBackend(engine.Spatial);
            int beforeLog = session.Log.Count;
            int visualUpdates = 0;
            for (int i = 0; i < 40; i++)
            {
                if (session.AdvanceClock(engine, 3, 1.0 / 60.0))
                {
                    visualUpdates++;
                }
            }

            Assert.True(visualUpdates > 0, "Expected AdvanceClock to signal visual refresh on silent continuous wander/patrol ticks.");
            Assert.Equal(beforeLog, session.Log.Count);
        });
    }

    private static string WriteTownsfolkFixture(TempModules scratch, bool dualInteract = false, bool includeAnimatedSprite = false)
    {
        Rules.WriteSmallRuleset(scratch);
        scratch.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }""");

        string art = scratch.Module("town-art", "assets");
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(art, "tex.png"));
        string spriteJson = includeAnimatedSprite
            ? """
              ,
              {
                "type": "asset",
                "id": "villager_sprite",
                "media": "sheet",
                "file": "tex.png",
                "frame_size": [32, 32],
                "faces": "right",
                "height": 1.6,
                "animations": {
                  "idle": { "frames": [0], "fps": 4, "loop": true },
                  "walk": { "frames": [1, 2], "fps": 6, "loop": true }
                }
              }
            """
            : "";
        scratch.Write("town-art/art.json", $$"""
            [
              { "type": "asset", "id": "grass", "media": "image", "file": "tex.png" },
              { "type": "surface_set", "id": "meadow", "surfaces": { "grass": { "texture": "grass", "size": [4, 4] } } }
              {{spriteJson}}
            ]
            """);

        string camp = scratch.Module("town", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("town-art", "*")}");
        scratch.Write("town/hero.json", """
            { "type": "character", "id": "hero", "name": "Ada",
              "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 } } },
              "stats": { "str": 12 },
              "progression": { "creation": "rules:c", "levels": [{ "class": "rules:warrior", "gain": 10 }], "experience": 0 } }
            """);

        string extraInteract = dualInteract ? """  "scene": "town:greet_villager", "event": "town:greet_villager",""" : """  "event": "town:greet_villager",""";
        string figureJson = includeAnimatedSprite
            ? """{ "type": "figure", "id": "villager_fig", "body": "town:townsperson", "sprite": "town-art:villager_sprite" },"""
            : "";

        scratch.Write("town/campaign.json", $$"""
            [
              { "type": "variable", "id": "greeted", "value_type": "boolean", "initial": "false" },
              {
                "type": "event",
                "id": "greet_villager",
                "kind": "set",
                "variable": "town:greeted",
                "value": "true",
                "next": "town:greet_text"
              },
              {
                "type": "event",
                "id": "greet_text",
                "kind": "text",
                "text": "Fine day on Emerald Isle, traveler!"
              },
              { "type": "body", "id": "party_body", "name": "Party", "faction": "party", "step_ms": 200 },
              { "type": "body", "id": "townsperson", "name": "Villager", "faction": "town", "step_ms": 400, "move_speed": 2.4, "radius": 0.45, "height": 1.65 },
              { "type": "body", "id": "goblin_body", "name": "Goblin", "faction": "monsters", "step_ms": 400, "move_speed": 3.0, "radius": 0.45, "height": 1.4 },
              {{figureJson}}
              {
                "type": "tactical_behavior",
                "id": "stroll_behavior",
                "name": "Town Stroll",
                "think_ms": 200,
                "sight": 6,
                "start": "stroll",
                "states": {
                  "stroll": {
                    "do": "wander",
                    "radius": 6.0,
                    "pause_min_ms": 400,
                    "pause_max_ms": 800,
                    "speed_scale": 0.6
                  }
                }
              },
              {
                "type": "tactical_behavior",
                "id": "patrol_behavior",
                "name": "Town Patrol",
                "think_ms": 200,
                "sight": 6,
                "start": "patrol",
                "states": {
                  "patrol": {
                    "do": "patrol",
                    "speed_scale": 0.8
                  }
                }
              },
              {
                "type": "area",
                "id": "isle",
                "name": "Emerald Isle",
                "renderer": "terrain",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, -2], "max": [24, 24, 12] },
                  "indoor": false,
                  "walk_speed": 5.0,
                  "surfaces": [
                    { "id": "ocean", "kind": "fluid", "min": [12, 0, -2], "max": [24, 24, 2] }
                  ]
                },
                "terrain": {
                  "size": [24, 24],
                  "cell_size": 1.0,
                  "surfaces": "town-art:meadow",
                  "heights": { "image": "town-art:grass", "low": 0, "high": 0 },
                  "grounds": [{ "id": "grass", "surface": "grass" }]
                },
                "entries": { "start": { "at": [2, 2], "pos": [2.0, 2.0, 0.0], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "isle_tactics",
                "area": "town:isle",
                "factions": {
                  "monsters": { "hostile_to": ["party"] }
                },
                "bodies": [
                  { "id": "party", "body": "town:party_body", "party": true },
                  {
                    "id": "villager",
                    "body": "town:townsperson",
                    "name": "Peasant",
                    "pos": [8.0, 8.0, 0.0],
                    "yaw": 0,
                    "behavior": "town:stroll_behavior",
                    {{extraInteract}}
                    "label": "Greet Villager",
                    "reach": 3.5
                  },
                  {
                    "id": "guard",
                    "body": "town:townsperson",
                    "name": "Town Guard",
                    "pos": [4.0, 4.0, 0.0],
                    "yaw": 90,
                    "behavior": "town:patrol_behavior",
                    "waypoints": [[4.0, 4.0], [10.0, 4.0], [10.0, 10.0], [4.0, 10.0]]
                  },
                  {
                    "id": "goblin",
                    "body": "town:goblin_body",
                    "name": "Goblin",
                    "pos": [8.0, 8.2, 0.0],
                    "event": "town:greet_villager"
                  }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Townsfolk Test",
                "clock": { "mode": "real_time", "step_ms": 50 },
                "start": { "area": "town:isle", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);
        return camp;
    }
}
