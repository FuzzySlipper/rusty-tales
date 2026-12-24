using System.Numerics;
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
/// Focused regressions for Den tasks #11873, #11874 (+ generic TS tween_object), #11875, #11876, and #11878:
/// - #11873: Crisp continuous FPS braking/acceleration (zero stale idle velocity, snappy reversal).
/// - #11874: Voxels map doors as dedicated 0..1 UV animated 3D slabs with zero voxel rebuild stall,
///   per-door collision residency toggles, secret door discovery, and generic TS tween_object transforms.
/// - #11875: Silent empty-space unqualified `use` by default + explicit `use &lt;id&gt;` + verbose mode.
/// - #11876: Continuous 3D item drop/toss with wall clamping, 2D icon billboard resolution, and `use` pickup preserving item.state.*.
/// - #11878: Fast continuous follow_party companion clamps arrival step and settles with zero jitter over 10 ticks.
/// </summary>
public sealed class ContinuousFpsAndVoxelPolishTests
{
    private sealed class CountingSpatialBackend(ISpatialBackend inner) : ISpatialBackend
    {
        public int ReplaceCollisionCount { get; private set; }
        public int ResidencyUpdateCount { get; private set; }
        public int StepCount { get; private set; }

        /// <summary>Answers every step as the Engine does for a body inside solid geometry.</summary>
        public bool Stuck { get; set; }

        public ISpatialSession OpenSession(SpatialSessionOptions options) =>
            new CountingSession(inner.OpenSession(options), this);

        private sealed class CountingSession(ISpatialSession inner, CountingSpatialBackend owner) : ISpatialSession
        {
            public void ReplaceCollision(SpatialCollisionMesh mesh)
            {
                owner.ReplaceCollisionCount++;
                inner.ReplaceCollision(mesh);
            }

            public void ApplyCollisionResidency(SpatialCollisionResidency update)
            {
                owner.ResidencyUpdateCount++;
                inner.ApplyCollisionResidency(update);
            }

            public SpatialStepResult ProposeCharacterStep(SpatialVec3 bodyCenter, SpatialContinuation continuation, SpatialStepCommand command, SpatialSessionOptions options)
            {
                owner.StepCount++;
                return owner.Stuck
                    ? new SpatialStepResult(bodyCenter, bodyCenter, default, continuation.Grounded, false, false, true, false, null, null, continuation, "stuck inside solid geometry")
                    : inner.ProposeCharacterStep(bodyCenter, continuation, command, options);
            }

            public SpatialSegmentHit CastSegment(SpatialVec3 from, SpatialVec3 to) => inner.CastSegment(from, to);

            public IReadOnlyList<SpatialPartContact> SweepCapsule(SpatialVec3 from, SpatialVec3 to, double radius, double height) =>
                inner.SweepCapsule(from, to, radius, height);

            public bool BuildNavigation(SpatialNavConfig config, SpatialSessionOptions bodyOptions) => inner.BuildNavigation(config, bodyOptions);

            public SpatialNavStep EvaluateNavigationStep(SpatialVec3 fromGround, SpatialVec3 toGround, double steeringStep = 1.0, uint steeringBudget = 256) =>
                inner.EvaluateNavigationStep(fromGround, toGround, steeringStep, steeringBudget);

            public void Dispose() => inner.Dispose();
        }
    }

    private static (string RulesDir, string ArtDir, string CampDir) WriteVoxelContinuousFixture(TempModules scratch, string prefix)
    {
        string rulesId = $"{prefix}-rules";
        string artId = $"{prefix}-art";
        string campId = $"{prefix}-camp";

        string rulesDir = scratch.Module(rulesId, "ruleset");
        scratch.Write($"{rulesId}/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "class", "id": "delver", "name": "Delver", "actions": [], "levels": [{ "xp": 0, "hp": "30" }] },
              { "type": "item_state", "id": "affix", "value_type": "text", "initial": "\"normal\"" },
              {
                "type": "item",
                "id": "ruby_wand",
                "name": "Ruby Wand",
                "kind": "weapon",
                "cost": 25,
                "currency": "coin",
                "weight": 1,
                "charges": 5,
                "use": { "operations": [{ "op": "journal_entry", "text": "The wand sparks." }] },
                "state": { "affix": "\"normal\"" },
                "modifiers": []
              }
            ]
            """);

        string artDir = scratch.Module(artId, "assets");
        File.WriteAllBytes(Path.Combine(artDir, "stone.png"), SolidPng(32, 32, 110, 110, 120));
        File.WriteAllBytes(Path.Combine(artDir, "door.png"), SolidPng(32, 32, 140, 90, 50));
        File.WriteAllBytes(Path.Combine(artDir, "wand_icon.png"), SolidPng(32, 32, 220, 40, 60));
        scratch.Write($"{artId}/assets.json", $$"""
            [
              { "type": "asset", "id": "stone_tex", "media": "image", "file": "stone.png" },
              { "type": "asset", "id": "door_tex", "media": "image", "file": "door.png" },
              { "type": "asset", "id": "wand_icon", "media": "image", "file": "wand_icon.png" },
              {
                "type": "surface_set",
                "id": "crypt_surf",
                "surfaces": {
                  "wall": { "texture": "{{artId}}:stone_tex", "size": [3, 3] },
                  "floor": { "texture": "{{artId}}:stone_tex", "size": [3, 3] },
                  "door": { "texture": "{{artId}}:door_tex", "size": [3, 3] }
                }
              }
            ]
            """);

        string campDir = scratch.Module(campId, "campaign");
        scratch.Write($"{campId}/module.json", $$"""
            {
              "format": 1,
              "id": "{{campId}}",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Voxel Continuous Fixture",
              "requires": [
                { "id": "{{rulesId}}", "version": "^0.1.0" },
                { "id": "{{artId}}", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture.",
              "scripts": {
                "files": ["scripts/anim.ts"],
                "state": {}
              }
            }
            """);
        string animScript = """
            command("swing-gate", () => {
              op({ op: "tween_object", id: "hall_door", rotation: [0, 90, 0], duration: 0.35, easing: "quad_out" });
              say("Gate tweened.");
            });
            """;
        scratch.Write($"{campId}/scripts/anim.ts", animScript);
        scratch.Write($"{campId}/scripts/out/anim.js", animScript);

        scratch.Write($"{campId}/campaign.json", $$"""
            [
              {
                "type": "figure",
                "id": "wand_fig",
                "item": "{{rulesId}}:ruby_wand",
                "icon": "{{artId}}:wand_icon"
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Delver",
                "vitals": { "tracks": { "hp": { "current": 30, "max": 30 } } },
                "stats": { "str": 12 },
                "progression": { "creation": "{{rulesId}}:std", "levels": [{ "class": "{{rulesId}}:delver", "gain": 30 }], "experience": 0 },
                "belongings": { "pack": ["{{rulesId}}:ruby_wand"] }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Vault Hall",
                "renderer": "voxels",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "controls": "fps",
                  "eye_height": 0.56,
                  "body_radius": 0.22,
                  "body_height": 0.90,
                  "walk_speed": 4.5,
                  "strafe_speed": 4.5
                },
                "voxels": {
                  "surfaces": "{{artId}}:crypt_surf",
                  "walls": "wall",
                  "floors": "floor",
                  "doors": "door",
                  "door_motion": "swing",
                  "resolution": 8,
                  "ceiling": 8,
                  "door_height": 6,
                  "wall_thickness": 1
                },
                "map": [
                  "+--+--+--+--+",
                  "|           |",
                  "+  +  +  +  +",
                  "|  D     S  |",
                  "+--+--+--+--+"
                ],
                "doors": [
                  { "id": "hall_door", "at": [0, 1], "facing": "east", "locked": false }
                ],
                "interactables": [
                  { "id": "far_chest", "name": "Far Chest", "kind": "chest", "pos": [3.5, 1.5, 0.2], "text": "You open the chest." }
                ],
                "entries": {
                  "start": { "at": [0, 1], "facing": "east", "pos": [0.5, 1.5, 0.0], "yaw": 90 }
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Voxel Continuous Test",
                "clock": { "step_ms": 50 },
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);

        return (rulesDir, artDir, campDir);
    }

    [Fact]
    public void ContinuousFpsBrakesToZeroOnIdleAndReversesCrisplyWithoutStaleMomentum()
    {
        using TempModules scratch = new();
        (_, _, string campDir) = WriteVoxelContinuousFixture(scratch, "fps");
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 5))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            runner.Begin(DeterministicRandom.Shared);

            // Start in the open upper corridor facing east (yaw = 90) so we can run +X, stop, and reverse -X cleanly.
            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
            pose.X = 0.6;
            pose.Y = 0.5;
            pose.Z = 0.0;
            pose.Yaw = 90.0;

            // 1. Accelerate forward (+X) for 5 ticks (250ms).
            runner.Execute("hold forward", DeterministicRandom.Shared);
            for (int i = 0; i < 5; i++)
            {
                runner.Advance(50, DeterministicRandom.Shared);
            }

            double peakX = pose.X;
            Assert.True(peakX > 1.1, $"Expected forward travel > 1.1, got {peakX:F3}");

            // 2. Release forward and tick 3 idle ticks (150ms): horizontal momentum must settle to exact zero (#11873).
            runner.Execute("release forward", DeterministicRandom.Shared);
            for (int i = 0; i < 3; i++)
            {
                runner.Advance(50, DeterministicRandom.Shared);
            }

            Assert.Equal(0f, pose.Continuation.VelocityX);
            Assert.Equal(0f, pose.Continuation.VelocityZ);
            Assert.Null(pose.Continuation.HostState);

            double stoppedX = pose.X;
            // 3. Reversing (back = -X) on the very next tick must move immediately backward without skating forward!
            runner.Execute("hold back", DeterministicRandom.Shared);
            runner.Advance(50, DeterministicRandom.Shared);
            Assert.True(pose.X < stoppedX - 0.02, $"Expected immediate reversal < {stoppedX - 0.02:F3}, got {pose.X:F3}");
            runner.Advance(50, DeterministicRandom.Shared);
            Assert.True(pose.X < stoppedX - 0.12, $"Expected crisp continued reversal < {stoppedX - 0.12:F3}, got {pose.X:F3}");

            runner.DisposeSpatial();
        });
    }

    [Fact]
    public void AStuckPartyStandingStillIsTriedNowAndThenAndAtOnceWhenItMoves()
    {
        const int StepMs = 50;
        using TempModules scratch = new();
        (_, _, string campDir) = WriteVoxelContinuousFixture(scratch, "stuck");
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CountingSpatialBackend spy = new(new EngineSpatialBackend(engine.Spatial)) { Stuck = true };
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 5))
            {
                SpatialBackend = spy,
            };
            runner.Begin(DeterministicRandom.Shared);
            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
            pose.Place(runner.State.Area, new WorldPose(new WorldPoint(runner.State.Area.QualifiedId, 0.6, 0.5, 0), 90.0));

            int StepsIn(int milliseconds)
            {
                int before = spy.StepCount;
                for (int passed = 0; passed < milliseconds; passed += StepMs)
                {
                    runner.Advance(StepMs, DeterministicRandom.Shared);
                }

                return spy.StepCount - before;
            }

            // Two seconds are 40 clock steps; standing still, the party is tried only about twice a second.
            Assert.InRange(StepsIn(2000), 2, 5);

            // A player who wants out is answered on every clock step.
            runner.Execute("hold forward", DeterministicRandom.Shared);
            Assert.Equal(4, StepsIn(4 * StepMs));
            runner.Execute("release forward", DeterministicRandom.Shared);

            // Once nothing holds it any more, it finds its feet by itself.
            spy.Stuck = false;
            StepsIn(1000);
            Assert.True(pose.Grounded);
            Assert.Equal(0, StepsIn(500));

            runner.DisposeSpatial();
        });
    }

    [Fact]
    public void VoxelDoorsRenderAsSeparateSlabsWithZeroRebuildHitchAndSupportGenericTweenObject()
    {
        using TempModules scratch = new();
        (string rulesDir, string artDir, string campDir) = WriteVoxelContinuousFixture(scratch, "vd");
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 9));
        runner.Begin(DeterministicRandom.Shared);
        Definition area = runner.State.Area;

        // 1. Pure-C# VoxelArchitecture check: door opening has NO baked door voxels (only static arch lintel),
        // while undiscovered secret door at (2,1) east IS still baked as solid wall.
        Definition surfaceSet = rules.Reference(area, "$.voxels.surfaces");
        AreaVoxels voxels = AreaVoxels.Read(area, surfaceSet.QualifiedId, 4, 2);
        Assert.Equal("swing", voxels.DoorMotion);

        Dictionary<(int X, int Y, int Z), VoxelBlock> builtBefore = VoxelArchitecture.Build(
            voxels, runner.Grid.PlayerMap(area), runner.Grid.Map(area), sky: false);
        // Doorway at cell (0,1) east edge -> x = 7, z = 11..12, y = 2 (below door_height = 6): must be OPEN in static voxels!
        Assert.False(builtBefore.ContainsKey((7, 2, 12)), "Door opening must not bake static door voxels");
        // Lintel above door_height (y = 6) must remain static wall.
        Assert.True(builtBefore.ContainsKey((7, 6, 12)), "Doorway lintel must remain in static voxels");
        // Undiscovered secret door at cell (2,1) east edge -> x = 23, z = 12, y = 2: must remain solid wall until discovered!
        Assert.True(builtBefore.ContainsKey((23, 2, 12)), "Undiscovered secret door must look like matching solid wall");

        // DoorsOf lists only the known door (hall_door), omitting undiscovered secret door.
        List<VoxelDoorSpec> doorsClosed = VoxelArchitecture.DoorsOf(voxels, runner.Grid.PlayerMap(area), runner.Grid.Map(area), area, runner.State);
        VoxelDoorSpec hallDoor = Assert.Single(doorsClosed);
        Assert.Equal("hall_door", hallDoor.DoorId);
        Assert.False(hallDoor.IsOpen);

        // 2. Discover the secret door -> now DoorsOf reports 2 doors!
        AreaEdge secretEdge = new AreaEdge(2, 1, Facing.East).Canonical;
        runner.State.FoundSecrets.Add(runner.State.EdgeKey(area, secretEdge));
        List<VoxelDoorSpec> doorsAfterSecret = VoxelArchitecture.DoorsOf(voxels, runner.Grid.PlayerMap(area), runner.Grid.Map(area), area, runner.State);
        Assert.Equal(2, doorsAfterSecret.Count);

        // 3. Per-door collision residency & zero voxel rebuild stall inside EngineTestHost!
        List<string> containers = new[] { rulesDir, artDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("vd-camp", "9").Succeeded);

            CampaignRunner liveRunner = session.Runner!;
            Definition liveArea = liveRunner.State.Area;

            // Attach a counting spatial backend spy so we verify exact ISpatialSession.ReplaceCollision vs ApplyCollisionResidency counts.
            CountingSpatialBackend spatialSpy = new(new EngineSpatialBackend(engine.Spatial));
            liveRunner.DisposeSpatial();
            liveRunner.SpatialBackend = spatialSpy;

            // Prime continuous spatial session via WorldInteraction.Evaluate -> ReplaceCollisionCount == 1.
            WorldInteraction.Evaluate(liveRunner);
            Assert.Equal(1, spatialSpy.ReplaceCollisionCount);
            Assert.Equal(0, spatialSpy.ResidencyUpdateCount);

            // Render once with VoxelAreaRenderer, then open the door -> StaticVoxelBuildCount must stay 1 (ZERO voxel rebuild stall!).
            SceneIds ids = new();
            SceneArt art = new(engine, library);
            SceneServices services = new(engine, ids, art);
            using VoxelAreaRenderer voxelRenderer = new(services);
            AreaScene areaScene = GameAreaScene.Create(liveRunner.Rules, session.Set!, liveRunner, liveArea, AreaViewMode.FirstPerson, false, liveRunner.Lighting.EvaluateLighting(liveArea));
            List<AppearanceFact> facts1 = [];
            voxelRenderer.Show(areaScene, new SceneFacts(facts1, []));
            Assert.Equal(1, voxelRenderer.StaticVoxelBuildCount);
            Assert.Equal(1, voxelRenderer.ActiveDoorCount);

            // Open the door in front of the player via `use` -> incremental door collision residency update (NOT full ReplaceCollision!) + zero voxel rebuild!
            liveRunner.Execute("use", DeterministicRandom.Shared);
            WorldInteraction.Evaluate(liveRunner);
            Assert.Equal(1, spatialSpy.ReplaceCollisionCount);
            Assert.Equal(1, spatialSpy.ResidencyUpdateCount);

            List<AppearanceFact> facts2 = [];
            AreaScene areaScene2 = GameAreaScene.Create(liveRunner.Rules, session.Set!, liveRunner, liveArea, AreaViewMode.FirstPerson, false, liveRunner.Lighting.EvaluateLighting(liveArea));
            voxelRenderer.Show(areaScene2, new SceneFacts(facts2, []));
            Assert.Equal(1, voxelRenderer.StaticVoxelBuildCount);

            // 4. Generic TS `tween_object` script op sets persisted WorldTransformOverride cleanly.
            IReadOnlyList<PlayFact> tweenFacts = liveRunner.Execute("swing-gate", DeterministicRandom.Shared);
            Assert.Contains(tweenFacts, f => f.Describe().Contains("Gate tweened.", StringComparison.Ordinal));
            string trKey = BoardObjects.KeyOf(liveArea.QualifiedId, "hall_door");
            Assert.True(liveRunner.State.Features.ObjectTransforms.TryGetValue(trKey, out WorldTransformOverride? tr));
            Assert.Equal(90.0, tr!.RotYaw);
            Assert.Equal(0.35, tr.Duration);
            Assert.Equal("quad_out", tr.Easing);

            art.Dispose();
        });
    }

    [Fact]
    public void WorldInteractionEmptySpaceUseIsSilentByDefaultAndReportsInVerboseMode()
    {
        using TempModules scratch = new();
        (_, _, string campDir) = WriteVoxelContinuousFixture(scratch, "wi");
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 13))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            runner.Begin(DeterministicRandom.Shared);

            // Face west (away from the door, looking at a blank wall while `far_chest` sits behind walls across the hall).
            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
            pose.Yaw = 270.0;

            // 1. Default interactive play: unqualified `use` is a silent no-op (zero facts, never surfaces `far_chest`).
            IReadOnlyList<PlayFact> silentFacts = runner.Execute("use", DeterministicRandom.Shared);
            Assert.Empty(silentFacts);

            // 2. Explicit targeted `use far_chest` still reports specific refusal ("blocked from view" / "out of reach").
            IReadOnlyList<PlayFact> explicitFacts = runner.Execute("use far_chest", DeterministicRandom.Shared);
            Assert.Contains(explicitFacts, f => f is RefusedFact r && r.Reason.Contains("blocked from view", StringComparison.OrdinalIgnoreCase));

            // 3. Verbose mode (`verbose on`) restores diagnostic refusal feedback on unqualified `use` for CLI/agent playtesters.
            runner.Execute("verbose on", DeterministicRandom.Shared);
            Assert.True(runner.VerboseFeedback);
            IReadOnlyList<PlayFact> verboseFacts = runner.Execute("use", DeterministicRandom.Shared);
            Assert.Contains(verboseFacts, f => f is RefusedFact);

            runner.DisposeSpatial();
        });
    }

    [Fact]
    public void ContinuousItemDropTossesForwardWithIconBillboardAndReticlePickupPreservesState()
    {
        using TempModules scratch = new();
        (_, _, string campDir) = WriteVoxelContinuousFixture(scratch, "drop");
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 17))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            runner.Begin(DeterministicRandom.Shared);

            // Stand in the open upper corridor facing east (clear space ahead) and tag the wand with custom item.state.* & charges.
            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
            pose.X = 0.6;
            pose.Y = 0.5;
            pose.Z = 0.0;
            pose.Yaw = 90.0;

            Character hero = runner.State.Party[0];
            Pack pack = runner.Packs.Shared ? runner.State.Inventory : hero.Pack;
            int wandCell = -1;
            for (int i = 0; i < pack.CopyCells.Count; i++)
            {
                if (pack.CopyCells[i] is ItemCopy)
                {
                    wandCell = i;
                    break;
                }
            }
            Assert.True(wandCell >= 0);
            ItemCopy originalWand = pack.CopyCells[wandCell]!.WithCharges(3).With("affix", Value.Of("blazing"));
            pack.Put(wandCell, originalWand);

            // 1. Toss via `drop` -> lands forward in +X with WorldX/Y/Z populated and 2D icon asset resolvable.
            IReadOnlyList<PlayFact> dropFacts = runner.Execute("drop ruby_wand", DeterministicRandom.Shared);
            Assert.Contains(dropFacts, f => f.Describe().Contains("Ruby Wand", StringComparison.Ordinal));
            Assert.Empty(pack.CopyCells.OfType<ItemCopy>());

            FloorItem dropped = Assert.Single(runner.Puzzles.FloorItemsInArea(runner.State.Area));
            Assert.NotNull(dropped.WorldX);
            Assert.NotNull(dropped.WorldY);
            Assert.True(dropped.WorldX!.Value > pose.X + 0.4, $"Dropped item should toss forward (+X); pose.X={pose.X}, dropped.X={dropped.WorldX}");

            // Icon billboard fallback resolves the patched 2D icon when no world_mesh exists.
            Assert.Null(FloorItemPlacement.ResolveItemWorldMesh(rules, dropped.Copy.Item).MeshAsset);
            Definition? iconAsset = FloorItemPlacement.ResolveItemIconAsset(rules, dropped.Copy.Item);
            Assert.NotNull(iconAsset);
            Assert.Equal("wand_icon", iconAsset!.Id);

            // 2. Reticle discovers the dropped item and `use` picks it back up preserving exact charges + item.state.*.
            WorldInteraction.Evaluation eval = WorldInteraction.Evaluate(runner);
            Assert.NotNull(eval.Focused);
            Assert.Equal("pickup", eval.Focused!.Kind);
            Assert.Contains("Ruby Wand", eval.Focused.Label, StringComparison.Ordinal);

            IReadOnlyList<PlayFact> pickupFacts = runner.Execute("use", DeterministicRandom.Shared);
            Assert.Contains(pickupFacts, f => f.Describe().Contains("picks up Ruby Wand", StringComparison.Ordinal));
            Assert.Empty(runner.Puzzles.FloorItemsInArea(runner.State.Area));

            ItemCopy recovered = Assert.Single(pack.CopyCells.OfType<ItemCopy>());
            Assert.Equal(3, recovered.Charges);
            Assert.Equal(Value.Of("blazing"), recovered.State["affix"]);

            runner.DisposeSpatial();
        });
    }

    [Fact]
    public void FastContinuousFollowPartyCompanionClampsArrivalAndSettlesWithZeroJitterOverTenTicks()
    {
        using TempModules scratch = new();
        string rulesDir = scratch.Module("ft-rules", "ruleset");
        scratch.Write("ft-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "class", "id": "marine", "name": "Marine", "actions": [], "levels": [{ "xp": 0, "hp": "30" }] },
              {
                "type": "body",
                "id": "wingman_body",
                "name": "Wingman",
                "faction": "party",
                "step_ms": 200,
                "move_speed": 8.5,
                "radius": 0.4,
                "height": 1.8,
                "actions": []
              },
              {
                "type": "tactical_behavior",
                "id": "wingman_ai",
                "name": "Wingman AI",
                "think_ms": 250,
                "sight": 16,
                "view": "around",
                "start": "follow",
                "states": {
                  "follow": {
                    "do": "follow_party",
                    "follow_min": 0.65,
                    "catchup_dist": 3.0,
                    "max_leash": 10.0,
                    "separation": 0.65
                  }
                }
              }
            ]
            """);
        string artDir = scratch.Module("ft-art", "assets");
        string campDir = scratch.Module("ft-camp", "campaign");
        scratch.Write("ft-camp/module.json", """
            {
              "format": 1,
              "id": "ft-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Follow Jitter Fixture",
              "requires": [
                { "id": "ft-rules", "version": "^0.1.0" },
                { "id": "ft-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture."
            }
            """);
        scratch.Write("ft-camp/campaign.json", """
            [
              {
                "type": "character",
                "id": "leader",
                "name": "Sarge",
                "vitals": { "tracks": { "hp": { "current": 30, "max": 30 } } },
                "stats": { "str": 12 },
                "progression": { "creation": "ft-rules:std", "levels": [{ "class": "ft-rules:marine", "gain": 30 }], "experience": 0 }
              },
              {
                "type": "character",
                "id": "wingman_npc",
                "name": "Wingman",
                "vitals": { "tracks": { "hp": { "current": 30, "max": 30 } } },
                "stats": { "str": 12 },
                "progression": { "creation": "ft-rules:std", "levels": [{ "class": "ft-rules:marine", "gain": 30 }], "experience": 0 }
              },
              {
                "type": "area",
                "id": "deck",
                "name": "Deck",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, -2], "max": [20, 20, 6] },
                  "controls": "fps",
                  "walk_speed": 6.0,
                  "geometry": { "floor_z": 0.0 }
                },
                "entries": {
                  "start": { "at": [10, 10], "facing": "north", "pos": [10.0, 10.0, 0.0], "yaw": 0 }
                }
              },
              {
                "type": "tactics",
                "id": "deck_tactics",
                "area": "deck",
                "companions": {
                  "enabled": true,
                  "default_behavior": "ft-rules:wingman_ai",
                  "body": "ft-rules:wingman_body",
                  "slots": [[-1.1, 1.5]]
                },
                "factions": {
                  "party": { "hostile_to": [] }
                },
                "bodies": [
                  { "id": "party", "body": "ft-rules:wingman_body", "party": true }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Follow Jitter Test",
                "clock": { "step_ms": 250, "mode": "real_time" },
                "start": { "area": "deck", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["leader", "wingman_npc"]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 23))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            runner.Begin(DeterministicRandom.Shared);

            // Start the companion ~4.5u behind its formation slot so it approaches at 8.5 u/s with think_ms=250 (2.125u/step).
            TacticalBody ally = TacticsDomain.StateOf(runner.State.Domains).Areas[runner.State.Area.QualifiedId].Values
                .Single(b => b.Id != "party");
            ally.WorldX = 10.0;
            ally.WorldY = 16.0;

            // Advance 6 ticks so the fast wingman approaches and lands cleanly on its slot without overshooting.
            for (int i = 0; i < 6; i++)
            {
                runner.Advance(250, DeterministicRandom.Shared);
            }

            double settledX = ally.WorldX!.Value;
            double settledY = ally.WorldY!.Value;

            // Over 10 consecutive ticks behind the stationary leader, the settled companion must stay rock-steady (zero jitter).
            for (int tick = 0; tick < 10; tick++)
            {
                runner.Advance(250, DeterministicRandom.Shared);
                double drift = Math.Sqrt(Math.Pow(ally.WorldX!.Value - settledX, 2) + Math.Pow(ally.WorldY!.Value - settledY, 2));
                Assert.True(drift < 1e-4, $"Companion jittered by {drift:F4}u on settled tick {tick + 1}");
            }

            runner.DisposeSpatial();
        });
    }
}
