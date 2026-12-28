using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.NativeProduct;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Flows;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// Focused regressions for Den #13039, #13040, #13049, and #13051:
/// <list type="bullet">
///   <item>#13039: Superhot discrete commands / <c>wait</c> request bounded Engine <c>GameplayTime.Advance</c> and step <c>VoxelAreaRenderer</c> flows without double-advancing <c>Clock.ElapsedMs</c>.</item>
///   <item>#13040: Continuous 3D spawn groundedness, <c>goto</c> stall refusals within 0.15..0.50u, and open-doorway jamb funneling/hints.</item>
///   <item>#13049: <c>tactics.actions</c> observe slice aggregates physical companion bodies (<c>party_member_*</c>).</item>
///   <item>#13051: Unseen off-screen enemy <see cref="BodyMotionFact"/> / <see cref="BodyArrivedFact"/> / <see cref="BodyCancelledFact"/> are marked <see cref="PlayFact.TraceOnly"/> and suppressed from player-facing logs.</item>
/// </list>
/// </summary>
public sealed class PlaytestAndTacticsFixesWaveTests
{
    private static string WriteModuleFiles(TempModules scratch, string id, string manifest, params (string Path, string Content)[] files)
    {
        string dir = Path.Combine(scratch.Root, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "module.json"), manifest);
        foreach ((string path, string content) in files)
        {
            string full = Path.Combine(dir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        return dir;
    }

    private static ModuleSet LoadValid(string moduleDir, params string[] searchRoots)
    {
        ModuleSet set = ModuleLoader.Load(moduleDir, searchRoots);
        Assert.Empty(set.Diagnostics);
        return set;
    }

    [Fact]
    public void Continuous3dUx_SpawnGrounded_GotoStallWithinHalfUnitRefuses_AndDoorwayFunnels()
    {
        using TempModules scratch = new();
        WriteModuleFiles(
            scratch,
            "c3d-art",
            """{ "format": 1, "id": "c3d-art", "kind": "assets", "version": "0.1.0", "title": "C3D Art", "requires": [], "provenance": "Test fixture." }""");
        WriteModuleFiles(
            scratch,
            "c3d-rules",
            """{ "format": 1, "id": "c3d-rules", "kind": "ruleset", "version": "0.1.0", "title": "C3D Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "hero", "name": "Hero", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] }
            ]
            """));
        string campDir = WriteModuleFiles(
            scratch,
            "c3d-camp",
            """{ "format": 1, "id": "c3d-camp", "kind": "campaign", "version": "0.1.0", "title": "C3D Camp", "requires": [{ "id": "c3d-rules", "version": "^0.1.0" }, { "id": "c3d-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              {
                "type": "character",
                "id": "scout",
                "name": "Scout",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "c3d-rules:std", "levels": [{ "class": "c3d-rules:hero", "gain": 20 }], "experience": 0 }
              },
              {
                "type": "area",
                "id": "rooms",
                "name": "Rooms",
                "clock": { "mode": "real_time", "superhot": true, "superhot_action_ms": 500 },
                "map": [
                  "+--+--+--+--+",
                  "|     |     |",
                  "+  +  +  +  +",
                  "|     D     |",
                  "+  +  +  +  +",
                  "|     |     |",
                  "+--+--+--+--+"
                ],
                "continuous": {
                  "bounds": { "min": [0, 0, -0.5], "max": [4, 3, 3.0] },
                  "controls": "fps",
                  "body_radius": 0.28,
                  "body_height": 1.72,
                  "eye_height": 1.45,
                  "walk_speed": 4.0
                },
                "entries": {
                  "start": { "at": [1, 0], "facing": "east", "pos": [1.72, 0.5, 0.0], "yaw": 90 }
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Continuous UX Test",
                "party": { "min": 1, "max": 1 },
                "start": { "area": "rooms", "entry": "start" },
                "starting_party": ["scout"]
              }
            ]
            """));

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
            CampaignRunner runner = new(rules, state) { SpatialBackend = new EngineSpatialBackend(engine.Spatial) };
            runner.Begin(DeterministicRandom.Shared);

            // 1. Fresh spawn at z=0.0 reports grounded=true on frame 0 in pose, projection, and `look`.
            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
            Assert.True(pose.Grounded);
            CampaignContext sliceCtx = new(runner, null, []);
            JsonNode? contSlice = runner.Rules.Domains.Slices.Single(s => s.Key == "continuous").Project(sliceCtx);
            Assert.True(contSlice!["grounded"]!.GetValue<bool>());

            IReadOnlyList<PlayFact> initialLook = runner.Execute("look", DeterministicRandom.Shared);
            Assert.Contains(initialLook.OfType<TextFact>(), f => f.Text.Contains("(grounded)", StringComparison.Ordinal));
            Assert.DoesNotContain(initialLook.OfType<TextFact>(), f => f.Text.Contains("(airborne)", StringComparison.Ordinal));

            // 2. Standing pressed against solid east wall at x=1.72 (wall at x=2.0):
            //    `goto 2.1 0.5` is 0.38u away (0.15 < remaining <= 0.5) and moves 0u -> MUST refuse with 0ms Superhot cost!
            long elapsedBefore = runner.State.Clock.ElapsedMs;
            IReadOnlyList<PlayFact> stalledRefusal = runner.Execute("goto 2.1 0.5", DeterministicRandom.Shared);
            Assert.Single(stalledRefusal.OfType<RefusedFact>());
            Assert.Empty(stalledRefusal.OfType<ContinuousMovedFact>());
            Assert.Equal(elapsedBefore, runner.State.Clock.ElapsedMs);

            // 3. Partial movement that stalls 0.28u short of a wall (`remaining` in 0.15..0.50u) reports "Stopped at...".
            pose.X = 1.2;
            pose.Y = 0.5;
            IReadOnlyList<PlayFact> partialStop = runner.Execute("goto 2.0 0.5", DeterministicRandom.Shared);
            Assert.Single(partialStop.OfType<ContinuousMovedFact>());
            Assert.Contains(partialStop.OfType<TextFact>(), f => f.Text.StartsWith("Stopped at ", StringComparison.Ordinal));

            // 4. Open doorway between cell [1, 1] and [2, 1] (doorway center [2.0, 1.5]).
            //    Standing near the south jamb at [1.65, 1.05] and running `goto 3 1` (integer Y=1)
            //    funnels smoothly through the open doorway into x > 2.0 instead of stalling silently!
            pose.X = 1.5;
            pose.Y = 1.5;
            pose.Yaw = 90;
            runner.State.X = 1;
            runner.State.Y = 1;
            runner.State.Facing = Facing.East;
            IReadOnlyList<PlayFact> openDoorFacts = runner.Execute("open east", DeterministicRandom.Shared);
            Assert.Empty(openDoorFacts.OfType<RefusedFact>());

            pose.X = 1.65;
            pose.Y = 1.05;
            IReadOnlyList<PlayFact> funnelFacts = runner.Execute("goto 3 1", DeterministicRandom.Shared);
            Assert.Empty(funnelFacts.OfType<RefusedFact>());
            Assert.True(pose.X > 2.1, $"Expected doorway funnel to carry party through x=2.0 doorway, ended at [{pose.X:F2}, {pose.Y:F2}]");
        });
    }

    [Fact]
    public void Continuous3dUx_RaisedVoxelFloorSpawn_FirstTurnReportsGroundedWithAndWithoutObserve()
    {
        using TempModules scratch = new();
        WriteModuleFiles(
            scratch,
            "rf-art",
            """{ "format": 1, "id": "rf-art", "kind": "assets", "version": "0.1.0", "title": "RF Art", "requires": [], "provenance": "Test fixture." }""");
        WriteModuleFiles(
            scratch,
            "rf-rules",
            """{ "format": 1, "id": "rf-rules", "kind": "ruleset", "version": "0.1.0", "title": "RF Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "hero", "name": "Hero", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] }
            ]
            """));
        string campDir = WriteModuleFiles(
            scratch,
            "rf-camp",
            """{ "format": 1, "id": "rf-camp", "kind": "campaign", "version": "0.1.0", "title": "RF Camp", "requires": [{ "id": "rf-rules", "version": "^0.1.0" }, { "id": "rf-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              { "type": "asset", "id": "brick", "media": "image", "file": "brick.png" },
              {
                "type": "surface_set",
                "id": "set",
                "surfaces": {
                  "brick": { "texture": "brick", "density": 1800, "stands": 25 }
                }
              },
              {
                "type": "character",
                "id": "ada",
                "name": "Ada",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "rf-rules:std", "levels": [{ "class": "rf-rules:hero", "gain": 20 }], "experience": 0 }
              },
              {
                "type": "area",
                "id": "ledge",
                "name": "Raised Ledge",
                "renderer": "voxels",
                "clock": { "mode": "real_time" },
                "continuous": { "walk_speed": 4, "body_radius": 0.25, "body_height": 1.7, "eye_height": 1.5 },
                "voxels": {
                  "surfaces": "set", "walls": "brick", "floors": "brick", "doors": "brick",
                  "resolution": 8, "ceiling": 24, "door_height": 16, "cell_size": 1, "eye_height": 1.5,
                  "profiles": { "r": { "floor": 8 } },
                  "cells": ["r."]
                },
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "pos": [0.5, 0.5, 1.0], "facing": "east", "yaw": 90 } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Raised Floor Spawn",
                "party": { "min": 1, "max": 1 },
                "clock": { "step_ms": 50, "mode": "real_time" },
                "start": { "area": "ledge", "entry": "start" },
                "starting_party": ["ada"]
              }
            ]
            """));
        File.WriteAllBytes(Path.Combine(campDir, "brick.png"), TestFiles.SolidPng(4, 4, 120, 70, 60));

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        // Run A: Immediate first turn WITHOUT any intervening projection/observe.
        CampaignState stateNoObserve = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner runnerNoObserve = new(rules, stateNoObserve);
        runnerNoObserve.Begin(DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> turnWithoutObserve = runnerNoObserve.Execute("turn 45", DeterministicRandom.Shared);
        ContinuousMovedFact movedWithoutObserve = Assert.Single(turnWithoutObserve.OfType<ContinuousMovedFact>());
        Assert.True(movedWithoutObserve.Grounded);

        // Run B: Project continuous slice first (must be read-only and report grounded=true), then identical first turn.
        CampaignState stateWithObserve = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner runnerWithObserve = new(rules, stateWithObserve);
        runnerWithObserve.Begin(DeterministicRandom.Shared);
        ContinuousPoseState poseWithObserve = ContinuousWorldDomain.StateOf(runnerWithObserve.State.Domains);
        bool groundedBeforeObserve = poseWithObserve.InitialGrounded;
        JsonNode? slice = runnerWithObserve.Rules.Domains.Slices.Single(s => s.Key == "continuous").Project(new CampaignContext(runnerWithObserve, null, []));
        Assert.True(slice!["grounded"]!.GetValue<bool>());
        Assert.Equal(groundedBeforeObserve, poseWithObserve.InitialGrounded);

        IReadOnlyList<PlayFact> turnWithObserve = runnerWithObserve.Execute("turn 45", DeterministicRandom.Shared);
        ContinuousMovedFact movedWithObserve = Assert.Single(turnWithObserve.OfType<ContinuousMovedFact>());
        Assert.True(movedWithObserve.Grounded);
        Assert.Equal(movedWithoutObserve.Grounded, movedWithObserve.Grounded);
    }

    [Fact]
    public void TacticsObserveSlice_IncludesPhysicalCompanionBodiesActionsAndTargets()
    {
        using TempModules scratch = new();
        WriteModuleFiles(
            scratch,
            "comp-art",
            """{ "format": 1, "id": "comp-art", "kind": "assets", "version": "0.1.0", "title": "Comp Art", "requires": [], "provenance": "Test fixture." }""");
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
              { "type": "class", "id": "trooper", "name": "Trooper", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              {
                "type": "item",
                "id": "carbine",
                "name": "Carbine",
                "kind": "weapon",
                "cost": 10,
                "currency": "coin",
                "weight": 4,
                "tags": ["carbine"]
              },
              {
                "type": "timed_action",
                "id": "carbine_shot",
                "name": "Carbine Shot",
                "uses": "carbine",
                "windup_ms": "200",
                "recovery_ms": "400",
                "cooldown_ms": "2000",
                "target": { "shape": "line", "range": 6, "sight": true },
                "effect": [{ "op": "damage", "amount": "5", "track": "hp" }]
              },
              {
                "type": "body",
                "id": "squad_member",
                "name": "Trooper",
                "faction": "party",
                "step_ms": 250,
                "actions": ["carbine_shot"]
              },
              {
                "type": "character",
                "id": "raider",
                "name": "Raider",
                "vitals": { "tracks": { "hp": 12 } }
              },
              {
                "type": "body",
                "id": "raider_body",
                "name": "Raider",
                "faction": "foes",
                "step_ms": 300,
                "actions": []
              }
            ]
            """));
        string campDir = WriteModuleFiles(
            scratch,
            "comp-camp",
            """{ "format": 1, "id": "comp-camp", "kind": "campaign", "version": "0.1.0", "title": "Comp Camp", "requires": [{ "id": "comp-rules", "version": "^0.1.0" }, { "id": "comp-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              {
                "type": "character",
                "id": "ada",
                "name": "Ada",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "comp-rules:std", "levels": [{ "class": "comp-rules:trooper", "gain": 20 }], "experience": 0 }
              },
              {
                "type": "character",
                "id": "brom",
                "name": "Brom",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "comp-rules:std", "levels": [{ "class": "comp-rules:trooper", "gain": 20 }], "experience": 0 },
                "belongings": { "equipment": ["comp-rules:carbine"] }
              },
              {
                "type": "area",
                "id": "yard",
                "name": "Yard",
                "clock": { "mode": "real_time" },
                "continuous": { "walk_speed": 4, "body_radius": 0.25, "body_height": 1.7, "eye_height": 1.5 },
                "map": [
                  "+--+--+--+--+--+",
                  "|              |",
                  "+  +  +  +  +  +",
                  "|              |",
                  "+  +  +  +  +  +",
                  "|              |",
                  "+--+--+--+--+--+"
                ],
                "entries": { "start": { "at": [1, 1], "pos": [1.5, 1.5, 0.0], "facing": "east", "yaw": 90 } }
              },
              {
                "type": "tactics",
                "id": "yard",
                "area": "yard",
                "factions": { "party": { "hostile_to": ["foes"] }, "foes": { "hostile_to": ["party"] } },
                "companions": { "enabled": true, "body": "comp-rules:squad_member" },
                "bodies": [
                  { "id": "party", "body": "comp-rules:squad_member", "party": true },
                  { "id": "raider_1", "body": "comp-rules:raider_body", "members": [{ "id": "r1", "character": "comp-rules:raider" }], "at": [3, 1], "facing": "west" }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Companion Observe Test",
                "party": { "min": 1, "max": 4 },
                "clock": { "step_ms": 50, "mode": "real_time" },
                "start": { "area": "yard", "entry": "start" },
                "starting_party": ["ada", "brom"]
              }
            ]
            """));

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
            CampaignRunner runner = new(rules, state) { SpatialBackend = new EngineSpatialBackend(engine.Spatial) };
            runner.Begin(DeterministicRandom.Shared);
            runner.SyncTactics(DeterministicRandom.Shared);

            // Verify physical companion body `party_member_<bromId>` spawned in this continuous area before any action starts.
            string areaId = runner.State.Area.QualifiedId;
            SortedDictionary<string, TacticalBody> areaBodies = TacticsDomain.StateOf(runner.State.Domains).Areas[areaId];
            string bromId = runner.State.Party.Single(m => m.Name == "Brom").Id;
            string companionBodyId = TacticsArea.CompanionBodyId(bromId);
            Assert.True(areaBodies.ContainsKey(companionBodyId), $"Expected separate physical companion body '{companionBodyId}', found: {string.Join(", ", areaBodies.Keys)}");

            CampaignContext sliceCtx = new(runner, null, []);
            JsonObject tacticsSlice = Assert.IsType<JsonObject>(
                runner.Rules.Domains.Slices.Single(s => s.Key == "tactics").Project(sliceCtx));
            JsonArray actions = Assert.IsType<JsonArray>(tacticsSlice["actions"]);
            JsonObject shot = actions.Select(n => n!.AsObject()).Single(a => a["id"]!.GetValue<string>() == "carbine_shot");

            // Ada (leader on `party`) does NOT have a carbine, while Brom on physical `party_member_*` DOES!
            Assert.True(shot["available"]!.GetValue<bool>(), $"Expected carbine_shot available via Brom; slice={shot.ToJsonString()}");
            Assert.Equal(2, shot["total_count"]!.GetValue<int>());
            Assert.Contains(shot["eligible_actors"]!.AsArray().Select(n => n!.GetValue<string>()), name => name == "Brom");
            Assert.Contains(shot["ready_actors"]!.AsArray().Select(n => n!.GetValue<string>()), name => name == "Brom");
            Assert.Contains(shot["targets"]!.AsArray().Select(n => n!.GetValue<string>()), id => id == "raider_1");

            // When Brom is on cooldown while Ada still lacks a carbine, `reason` must report Brom's readiness failure
            // rather than Ada's missing-item capability failure.
            TacticalBody bromBody = areaBodies[companionBodyId];
            bromBody.Actors[bromId] = new ActorState();
            bromBody.Actors[bromId].Cooldowns["comp-rules:carbine_shot"] = runner.State.Clock.PresentMs + 2000;

            JsonObject cooldownSlice = Assert.IsType<JsonObject>(
                runner.Rules.Domains.Slices.Single(s => s.Key == "tactics").Project(new CampaignContext(runner, null, [])));
            JsonObject shotCooldown = cooldownSlice["actions"]!.AsArray().Select(n => n!.AsObject()).Single(a => a["id"]!.GetValue<string>() == "carbine_shot");
            Assert.False(shotCooldown["available"]!.GetValue<bool>());
            Assert.Equal(2, shotCooldown["total_count"]!.GetValue<int>());
            Assert.Contains(shotCooldown["eligible_actors"]!.AsArray().Select(n => n!.GetValue<string>()), name => name == "Brom");
            Assert.Empty(shotCooldown["ready_actors"]!.AsArray());
            string reason = shotCooldown["reason"]!.GetValue<string>();
            Assert.Contains("cooling down", reason, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void TacticsOffScreenPatrol_SuppressesUnseenEnemyMotionInPlayerLogWithoutLeakingCoords()
    {
        using TempModules scratch = new();
        string artDir = WriteModuleFiles(
            scratch,
            "fog-art",
            """{ "format": 1, "id": "fog-art", "kind": "assets", "version": "0.1.0", "title": "Fog Art", "requires": [], "provenance": "Test fixture." }""");
        string rulesDir = WriteModuleFiles(
            scratch,
            "fog-rules",
            """{ "format": 1, "id": "fog-rules", "kind": "ruleset", "version": "0.1.0", "title": "Fog Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "hero", "name": "Hero", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "body", "id": "hero_body", "name": "Hero", "faction": "party", "step_ms": 200, "actions": [] },
              { "type": "character", "id": "guard", "name": "Wall Guard", "vitals": { "tracks": { "hp": 10 } } },
              { "type": "body", "id": "guard_body", "name": "Wall Guard", "faction": "foes", "step_ms": 200, "actions": [] }
            ]
            """));
        string campDir = WriteModuleFiles(
            scratch,
            "fog-camp",
            """{ "format": 1, "id": "fog-camp", "kind": "campaign", "version": "0.1.0", "title": "Fog Camp", "requires": [{ "id": "fog-rules", "version": "^0.1.0" }, { "id": "fog-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              {
                "type": "character",
                "id": "ada",
                "name": "Ada",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "fog-rules:std", "levels": [{ "class": "fog-rules:hero", "gain": 20 }], "experience": 0 }
              },
              {
                "type": "area",
                "id": "bunker",
                "name": "Bunker",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+--+--+--+",
                  "|        |        |",
                  "+--+--+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "bunker",
                "area": "bunker",
                "factions": { "party": { "hostile_to": ["foes"] }, "foes": { "hostile_to": ["party"] } },
                "bodies": [
                  { "id": "party", "body": "fog-rules:hero_body", "party": true },
                  {
                    "id": "visible_guard",
                    "body": "fog-rules:guard_body",
                    "name": "Hall Sentry",
                    "members": [{ "id": "g1", "character": "fog-rules:guard" }],
                    "at": [1, 0],
                    "facing": "east",
                    "route": [[1, 0], [2, 0]]
                  },
                  {
                    "id": "hidden_guard",
                    "body": "fog-rules:guard_body",
                    "name": "Bunker Patrol",
                    "members": [{ "id": "g2", "character": "fog-rules:guard" }],
                    "at": [4, 0],
                    "facing": "east",
                    "route": [[4, 0], [5, 0]]
                  }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Fog Patrol Test",
                "party": { "min": 1, "max": 1 },
                "clock": { "step_ms": 50, "mode": "real_time" },
                "start": { "area": "bunker", "entry": "start" },
                "starting_party": ["ada"]
              }
            ]
            """));

        List<string> containers = new[] { artDir, rulesDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("fog-camp", "1").Succeeded);
            Assert.False(session.VerboseJournal);

            // Step clock via wait 600ms: both guards move, but hidden_guard is behind a solid wall at [4,0]<->[5,0].
            var waited = debug.Play("wait 600ms");
            Assert.True(waited.Succeeded, waited.Message);

            // Visible Hall Sentry motion IS reported; hidden Bunker Patrol behind the wall is suppressed (no coord leak!).
            Assert.Contains("Hall Sentry", waited.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("Bunker Patrol", waited.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("[4, 0]", waited.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("[5, 0]", waited.Message, StringComparison.Ordinal);

            // Direct runner facts still carry hidden_guard's BodyMotionFact with VisibleToParty == false
            // so animation/replay consumers and JSON transcripts remain deterministic.
            List<PlayFact> rawFacts = session.Runner!.Advance(600, DeterministicRandom.Shared);
            BodyMotionFact hiddenMotion = Assert.IsType<BodyMotionFact>(rawFacts.First(f => f is BodyMotionFact { Body: "hidden_guard" }));
            Assert.False(hiddenMotion.VisibleToParty);

            // VerboseJournal surfaces hidden motion diagnostics when explicitly enabled.
            session.SetVerboseJournal(true);
            var verboseWait = debug.Play("wait 600ms");
            Assert.True(verboseWait.Succeeded, verboseWait.Message);
            Assert.Contains("Bunker Patrol", verboseWait.Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void TacticsOffScreenPatrol_ClearCorridorCampaignSightRadiusSuppressesDistantPatrol()
    {
        using TempModules scratch = new();
        string artDir = WriteModuleFiles(
            scratch,
            "cor-art",
            """{ "format": 1, "id": "cor-art", "kind": "assets", "version": "0.1.0", "title": "Cor Art", "requires": [], "provenance": "Test fixture." }""");
        string rulesDir = WriteModuleFiles(
            scratch,
            "cor-rules",
            """{ "format": 1, "id": "cor-rules", "kind": "ruleset", "version": "0.1.0", "title": "Cor Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "hero", "name": "Hero", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "body", "id": "hero_body", "name": "Hero", "faction": "party", "step_ms": 200, "actions": [] },
              { "type": "character", "id": "scout", "name": "Far Scout", "vitals": { "tracks": { "hp": 10 } } },
              { "type": "body", "id": "scout_body", "name": "Far Scout", "faction": "foes", "step_ms": 200, "actions": [] }
            ]
            """));
        string border = "+" + string.Concat(Enumerable.Repeat("--+", 28));
        string lane = "|" + new string(' ', (28 * 3) - 1) + "|";
        string campDir = WriteModuleFiles(
            scratch,
            "cor-camp",
            """{ "format": 1, "id": "cor-camp", "kind": "campaign", "version": "0.1.0", "title": "Cor Camp", "requires": [{ "id": "cor-rules", "version": "^0.1.0" }, { "id": "cor-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", $$"""
            [
              {
                "type": "character",
                "id": "ada",
                "name": "Ada",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "cor-rules:std", "levels": [{ "class": "cor-rules:hero", "gain": 20 }], "experience": 0 }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Long Hall",
                "clock": { "mode": "real_time" },
                "map": [
                  "{{border}}",
                  "{{lane}}",
                  "{{border}}"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "hall",
                "area": "hall",
                "factions": { "party": { "hostile_to": ["foes"] }, "foes": { "hostile_to": ["party"] } },
                "bodies": [
                  { "id": "party", "body": "cor-rules:hero_body", "party": true },
                  {
                    "id": "far_patrol",
                    "body": "cor-rules:scout_body",
                    "name": "Far Patrol",
                    "members": [{ "id": "s1", "character": "cor-rules:scout" }],
                    "at": [25, 0],
                    "facing": "east",
                    "route": [[25, 0], [26, 0]]
                  }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Clear Corridor Sight Test",
                "sight_radius": 5,
                "party": { "min": 1, "max": 1 },
                "clock": { "step_ms": 50, "mode": "real_time" },
                "start": { "area": "hall", "entry": "start" },
                "starting_party": ["ada"]
              }
            ]
            """));

        List<string> containers = new[] { artDir, rulesDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("cor-camp", "1").Succeeded);

            var waited = debug.Play("wait 600ms");
            Assert.True(waited.Succeeded, waited.Message);

            // Clear LOS down the corridor, but campaign sight_radius=5 excludes [25,0]/[26,0] from player text.
            Assert.DoesNotContain("Far Patrol", waited.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("[25, 0]", waited.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("[26, 0]", waited.Message, StringComparison.Ordinal);

            // Raw deterministic simulation facts still emit with VisibleToParty == false.
            List<PlayFact> rawFacts = session.Runner!.Advance(600, DeterministicRandom.Shared);
            BodyMotionFact farMotion = Assert.IsType<BodyMotionFact>(rawFacts.First(f => f is BodyMotionFact { Body: "far_patrol" }));
            Assert.False(farMotion.VisibleToParty);
        });
    }

    [Fact]
    public void SuperhotDiscreteCommands_QueueBoundedGameplayTimeAdvanceAndStepFlowsWithoutDoubleClock()
    {
        using TempModules scratch = new();
        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        string campDir = WriteModuleFiles(
            scratch,
            "sh-flow",
            """
            {
              "format": 1,
              "id": "sh-flow",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Superhot Flows Test",
              "requires": [
                { "id": "classic", "version": "^0.1.0" },
                { "id": "placeholder-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture."
            }
            """,
            ("campaign.json", """
            [
              { "type": "asset", "id": "brick", "media": "image", "file": "brick.png" },
              {
                "type": "surface_set",
                "id": "set",
                "surfaces": {
                  "brick": { "texture": "brick", "density": 1800, "stands": 25 },
                  "oak": { "texture": "brick", "density": 600, "stands": 8, "burns": { "like": "timber", "chars": "coal", "seconds": 40 } },
                  "coal": { "texture": "brick", "density": 300, "stands": 4, "burns": { "like": "char" } }
                }
              },
              {
                "type": "character",
                "id": "chief",
                "name": "Chief",
                "race": "classic:human",
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "stats": { "str": 10, "dex": 10, "con": 10, "int": 10, "wis": 10, "cha": 10 },
                "progression": { "creation": "classic:standard", "levels": [{ "class": "classic:fighter", "gain": 20 }], "experience": 0 }
              },
              {
                "type": "event",
                "id": "open_valves",
                "kind": "set_flows",
                "pours": [{ "pos": [1.5, 0.5, 0.4], "size": [0.8, 0.8, 0.4], "litres": 240 }],
                "flares": [{ "pos": [2.5, 1.5, 0.2], "size": [1.2, 1.2, 0.6], "heat": 500, "seconds": 10 }],
                "puffs": [{ "pos": [2.5, 1.5, 1.0], "size": [1.0, 1.0, 0.8], "smoke": 12, "heat": 10 }]
              },
              {
                "type": "area",
                "id": "lab",
                "name": "Superhot Lab",
                "renderer": "voxels",
                "clock": { "mode": "real_time", "superhot": true, "superhot_action_ms": 500 },
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+  +--+--+",
                  "|        |",
                  "+--+--+--+"
                ],
                "cells": [
                  { "at": [1, 0], "event": "open_valves" }
                ],
                "voxels": { "surfaces": "set", "walls": "brick", "floors": "oak", "doors": "brick", "resolution": 8, "ceiling": 24, "door_height": 16, "cell_size": 1, "eye_height": 1.5 },
                "flows": {
                  "smoke": { "settles": 600 },
                  "water": {
                    "sources": [
                      { "id": "tap", "pos": [1.5, 0.5, 0.4], "size": [0.4, 0.4, 0.4], "rate": 120, "on": false }
                    ]
                  },
                  "fire": {
                    "covers": [
                      { "pos": [2.5, 1.5, 0.2], "size": [1.2, 1.2, 0.6], "seconds": 16 }
                    ],
                    "sources": [
                      { "id": "burner", "pos": [2.5, 1.5, 0.15], "heat": 40, "on": false }
                    ]
                  }
                },
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Superhot Flow Sync",
                "party": { "min": 1, "max": 1 },
                "start": { "area": "lab", "entry": "start" },
                "starting_party": ["chief"]
              }
            ]
            """));
        File.WriteAllBytes(Path.Combine(campDir, "brick.png"), TestFiles.SolidPng(4, 4, 120, 70, 60));

        List<string> containers = new[]
        {
            Path.Combine(repoModules, "classic"),
            Path.Combine(repoModules, "placeholder-art"),
            campDir,
        }.Select(path => EngineContentTests.Pack(path, scratch)).ToList();

        using EngineTestHost host = EngineTestHost.Create();
        (GameSession session, SceneView view, TalesDebugModule debug) = host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession s = new(library);
            SceneView v = new(engine, library, GameComposition.Renderers());
            TalesDebugModule d = new(s, engine, () =>
            {
                v.Show(s);
                s.ScenePreparing = v.IsPreparingScene;
                s.SyncGameplayTime(engine, v.StepSeconds);
            }, v);
            Assert.True(d.Start("sh-flow", "1").Succeeded);
            return (s, v, d);
        });

        // Wait for the initial voxel room scan cover to lift.
        const double stepSec = 1.0 / 60.0;
        ulong simStep = 0;
        for (int i = 0; i < 400; i++)
        {
            bool preparing = host.Call(engine =>
            {
                view.Advance(simStep, 0, stepSec, stepSec);
                session.ScenePreparing = view.PollResourcePreparation();
                session.SyncGameplayTime(engine, view.StepSeconds);
                view.Show(session);
                session.ScenePreparing = view.IsPreparingScene;
                session.SyncGameplayTime(engine, view.StepSeconds);
                view.Tick();
                return session.ScenePreparing;
            });
            if (!preparing)
            {
                break;
            }

            Thread.Sleep(10);
        }

        // 1. Accepted discrete action (`forward`, 500ms superhot cost) + `wait 2s` queue bounded GameplayTime.Advance
        //    and drive water, smoke, and fire delivery through VoxelAreaRenderer.Step -> VoxelFlows.Step -> VoxelFire.Step
        //    without double-advancing Clock.ElapsedMs.
        host.Call(engine =>
        {
            Assert.False(session.ScenePreparing);
            Assert.True(session.HoldsWorld);

            session.SyncGameplayTime(engine, stepSec);
            GameplayTimeReadout idle = engine.GameplayTime.Read();
            Assert.True(idle.Held);
            Assert.Equal(0u, idle.AdvanceRemainingSteps);

            FlowSummary beforeFlows = session.Runner!.Flows!.Summary();
            Assert.Equal(0, beforeFlows.WaterCubicMetres);
            Assert.Equal(0, beforeFlows.SmokeGrams);

            var stepped = debug.Play("forward");
            Assert.True(stepped.Succeeded, stepped.Message);
            Assert.True(session.Runner!.SuperhotMode);
            Assert.Equal(500L, session.Runner.State.Clock.ElapsedMs);
            GameplayTimeReadout afterAction = engine.GameplayTime.Read();
            Assert.False(afterAction.Held);
            Assert.True(afterAction.AdvanceRemainingSteps >= 29, $"Expected ~30 advance steps for 500ms discrete action, got {afterAction.AdvanceRemainingSteps}");

            // Before admitted Engine steps run VoxelAreaRenderer.Step, the queued pour, puff, and flare sit un-stepped
            // and VoxelFire has received 0 simulated seconds while idle.
            AreaFlowState queued = FlowsDomain.StateOf(session.Runner.State.Domains).For(session.Runner.State.Area);
            Assert.Single(queued.Pours);
            Assert.Single(queued.Puffs);
            Assert.Single(queued.Flares);
            Assert.Equal(0.0, Assert.IsType<RustyTales.Presentation.Scene.VoxelFlows>(session.Runner.Flows).FireSteppedSecondsForTests);

            var waited = debug.Play("wait 2s");
            Assert.True(waited.Succeeded, waited.Message);
            Assert.Equal(2500L, session.Runner.State.Clock.ElapsedMs);
            GameplayTimeReadout afterWait = engine.GameplayTime.Read();
            Assert.True(afterWait.AdvanceRemainingSteps >= 149, $"Expected ~150 accumulated advance steps for 2.5s, got {afterWait.AdvanceRemainingSteps}");

            // Calling SyncGameplayTime again on subsequent idle updates does NOT cancel the active bounded advance.
            session.SyncGameplayTime(engine, stepSec);
            Assert.Equal(afterWait.AdvanceRemainingSteps, engine.GameplayTime.Read().AdvanceRemainingSteps);
        });

        // Drive the 150 admitted Engine steps (2.5s) while HoldsWorld stays true; assert water, smoke, and fire stepping
        // independently and verify CampaignRunner.Clock.ElapsedMs is never double-advanced.
        double maxWaterM3 = 0;
        double maxSmokeGrams = 0;
        for (int batch = 0; batch < 15; batch++)
        {
            host.Call(engine =>
            {
                view.Advance(simStep += 10, 10, stepSec, 10 * stepSec);
                session.Update(engine, 10, stepSec, changed: false);
                view.Show(session);
                view.Tick();
                session.SyncGameplayTime(engine, stepSec);
                Assert.Equal(2500L, session.Runner!.State.Clock.ElapsedMs);
                if (session.Runner.Flows is IAreaFlows flows)
                {
                    FlowSummary summary = flows.Summary();
                    maxWaterM3 = Math.Max(maxWaterM3, summary.WaterCubicMetres);
                    maxSmokeGrams = Math.Max(maxSmokeGrams, summary.SmokeGrams);
                }
            });
            Thread.Sleep(25);
        }

        // Poll idle ticks until Engine water & smoke workers publish their completed readouts.
        for (int poll = 0; poll < 80 && (maxWaterM3 <= 0 || maxSmokeGrams <= 0); poll++)
        {
            host.Call(engine =>
            {
                view.Advance(simStep, 0, stepSec, stepSec);
                view.Show(session);
                view.Tick();
                if (session.Runner!.Flows is IAreaFlows flows)
                {
                    FlowSummary summary = flows.Summary();
                    maxWaterM3 = Math.Max(maxWaterM3, summary.WaterCubicMetres);
                    maxSmokeGrams = Math.Max(maxSmokeGrams, summary.SmokeGrams);
                }
            });
            Thread.Sleep(25);
        }

        // Assert water, smoke, and fire stepping independently:
        // - Water & smoke confirm Engine PlaceWater/Smoke received the stepped pour & puff.
        // - Drained Flares + instance-scoped VoxelFire.Step elapsed time (~2.5s across 150 steps, 0s during idle polls)
        //   confirm VoxelFire.Step received the full admitted Superhot time (fails if Step is omitted or passed 0f).
        Assert.True(maxWaterM3 > 0, $"Expected observable water volume after Superhot discrete steps, got {maxWaterM3}");
        Assert.True(maxSmokeGrams > 0, $"Expected observable smoke mass after Superhot discrete steps, got {maxSmokeGrams}");
        double fireSteppedAfterFirstWindow = host.Call(_ =>
        {
            AreaFlowState afterStep = FlowsDomain.StateOf(session.Runner!.State.Domains).For(session.Runner.State.Area);
            Assert.Empty(afterStep.Pours);
            Assert.Empty(afterStep.Puffs);
            Assert.Empty(afterStep.Flares);
            double steppedSeconds = Assert.IsType<RustyTales.Presentation.Scene.VoxelFlows>(session.Runner.Flows).FireSteppedSecondsForTests;
            Assert.InRange(steppedSeconds, 2.45, 2.55);
            return steppedSeconds;
        });

        // 2. R13039-1: Interrupted bounded advance (wait 5s -> 1s drained -> hold pass_time for 2s -> release)
        //    must preserve the remaining 4s of discrete simulation time and queue it once live input stops.
        host.Call(engine =>
        {
            session.SyncGameplayTime(engine, stepSec);
            Assert.True(engine.GameplayTime.Read().Held);

            long baseClock = session.Runner!.State.Clock.ElapsedMs;
            var wait5 = debug.Play("wait 5s");
            Assert.True(wait5.Succeeded, wait5.Message);
            Assert.Equal(baseClock + 5000L, session.Runner.State.Clock.ElapsedMs);
            Assert.True(engine.GameplayTime.Read().AdvanceRemainingSteps >= 299);

            // 1s (60 steps) drains while idle: campaign clock stays at base+5000, ~4s debt remains.
            view.Advance(simStep += 60, 60, stepSec, 60 * stepSec);
            session.Update(engine, 60, stepSec, changed: false);
            view.Tick();
            Assert.Equal(baseClock + 5000L, session.Runner.State.Clock.ElapsedMs);

            // Hold pass_time -> HoldsWorld becomes false, Engine switches to RunRealtime, 2s of live steps run.
            session.Runner.Execute("hold pass_time", DeterministicRandom.Shared);
            Assert.False(session.HoldsWorld);
            session.SyncGameplayTime(engine, stepSec);
            Assert.False(engine.GameplayTime.Read().Held);
            Assert.Equal(0u, engine.GameplayTime.Read().AdvanceRemainingSteps);

            for (int live = 0; live < 2; live++)
            {
                view.Advance(simStep += 60, 60, stepSec, 60 * stepSec);
                session.Update(engine, 60, stepSec, changed: false);
                view.Tick();
            }

            Assert.Equal(baseClock + 7000L, session.Runner.State.Clock.ElapsedMs);

            // Release pass_time -> HoldsWorld is true again; SyncGameplayTime MUST re-queue the remaining ~4s (~240 steps)!
            session.Runner.Execute("release pass_time", DeterministicRandom.Shared);
            Assert.True(session.HoldsWorld);
            session.SyncGameplayTime(engine, stepSec);
            GameplayTimeReadout resumedAdvance = engine.GameplayTime.Read();
            Assert.False(resumedAdvance.Held);
            Assert.InRange(resumedAdvance.AdvanceRemainingSteps, 238u, 242u);

            // Draining those 240 steps while idle leaves CampaignRunner.Clock at base+7000, delivers the full 7.0s
            // (1s + 2s live + 4s resumed) to VoxelFire.Step, and returns Engine to Held.
            view.Advance(simStep += 240, 240, stepSec, 240 * stepSec);
            session.Update(engine, 240, stepSec, changed: false);
            view.Tick();
            Assert.Equal(baseClock + 7000L, session.Runner.State.Clock.ElapsedMs);
            double totalFireStepped = Assert.IsType<RustyTales.Presentation.Scene.VoxelFlows>(session.Runner.Flows).FireSteppedSecondsForTests;
            Assert.InRange(totalFireStepped - fireSteppedAfterFirstWindow, 6.95, 7.05);
            // Force a fresh callback check of SyncGameplayTime after draining the 240 steps -> Engine holds.
            engine.GameplayTime.Hold();
            session.SyncGameplayTime(engine, stepSec);
            Assert.True(engine.GameplayTime.Read().Held);
            Assert.Equal(0u, engine.GameplayTime.Read().AdvanceRemainingSteps);
        });
    }

    [Fact]
    public void TacticsOffScreenBlockedPatrol_SuppressesUnseenBodyBlockedFactInPlayerLogWithoutLeakingCoords()
    {
        using TempModules scratch = new();
        string artDir = WriteModuleFiles(
            scratch,
            "blk-art",
            """{ "format": 1, "id": "blk-art", "kind": "assets", "version": "0.1.0", "title": "Blk Art", "requires": [], "provenance": "Test fixture." }""");
        string rulesDir = WriteModuleFiles(
            scratch,
            "blk-rules",
            """{ "format": 1, "id": "blk-rules", "kind": "ruleset", "version": "0.1.0", "title": "Blk Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "hero", "name": "Hero", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "body", "id": "hero_body", "name": "Hero", "faction": "party", "step_ms": 200, "actions": [] },
              { "type": "character", "id": "guard", "name": "Guard", "vitals": { "tracks": { "hp": 10 } } },
              { "type": "body", "id": "large_guard", "name": "Heavy Guard", "faction": "foes", "size": 1, "step_ms": 200, "actions": [] }
            ]
            """));
        string campDir = WriteModuleFiles(
            scratch,
            "blk-camp",
            """{ "format": 1, "id": "blk-camp", "kind": "campaign", "version": "0.1.0", "title": "Blk Camp", "requires": [{ "id": "blk-rules", "version": "^0.1.0" }, { "id": "blk-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              {
                "type": "character",
                "id": "ada",
                "name": "Ada",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "blk-rules:std", "levels": [{ "class": "blk-rules:hero", "gain": 20 }], "experience": 0 }
              },
              {
                "type": "area",
                "id": "vault",
                "name": "Vault",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+--+--+--+",
                  "|     |           |",
                  "+--+--+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "vault",
                "area": "vault",
                "factions": { "party": { "hostile_to": ["foes"] }, "foes": { "hostile_to": ["party"] } },
                "bodies": [
                  { "id": "party", "body": "blk-rules:hero_body", "party": true },
                  {
                    "id": "blocker",
                    "body": "blk-rules:large_guard",
                    "name": "Hidden Blocker",
                    "members": [{ "id": "b1", "character": "blk-rules:guard" }],
                    "at": [4, 0],
                    "facing": "west"
                  },
                  {
                    "id": "blocked_patrol",
                    "body": "blk-rules:large_guard",
                    "name": "Hidden Patroller",
                    "members": [{ "id": "b2", "character": "blk-rules:guard" }],
                    "at": [3, 0],
                    "facing": "east",
                    "route": [[3, 0], [4, 0]]
                  }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Hidden Blocked Patrol Test",
                "party": { "min": 1, "max": 1 },
                "clock": { "step_ms": 50, "mode": "real_time" },
                "start": { "area": "vault", "entry": "start" },
                "starting_party": ["ada"]
              }
            ]
            """));

        List<string> containers = new[] { artDir, rulesDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("blk-camp", "1").Succeeded);
            Assert.False(session.VerboseJournal);

            // Hidden Patroller at [3,0] tries to enter [4,0] held by Hidden Blocker behind the wall at x=2.
            // Player-facing output must suppress BodyBlockedFact and never leak [4, 0] or the hidden body names.
            var waited = debug.Play("wait 400ms");
            Assert.True(waited.Succeeded, waited.Message);
            Assert.DoesNotContain("waits for", waited.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("Hidden Patroller", waited.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("[4, 0]", waited.Message, StringComparison.Ordinal);
        });

        // Deterministic core facts still carry BodyBlockedFact with VisibleToParty == false (and JSON/verbose consumers retain it).
        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        List<PlayFact> rawFacts = runner.Advance(400, DeterministicRandom.Shared);
        BodyBlockedFact hiddenBlocked = Assert.IsType<BodyBlockedFact>(rawFacts.First(f => f is BodyBlockedFact { Body: "blocked_patrol" }));
        Assert.False(hiddenBlocked.VisibleToParty);
        Assert.Equal((4, 0), (hiddenBlocked.X, hiddenBlocked.Y));

        // R13066-1: Open corridor with sight_radius=3, visible blocker at [3,0], hidden patroller at [4,0] routing to [3,0].
        // Even though the attempted destination [3,0] is visible, the patroller itself never left [4,0] (outside sight),
        // so player-facing output MUST NOT reveal `Hidden Patroller waits for [3, 0]`.
        string openCampDir = WriteModuleFiles(
            scratch,
            "blk-open-camp",
            """{ "format": 1, "id": "blk-open-camp", "kind": "campaign", "version": "0.1.0", "title": "Blk Open Camp", "requires": [{ "id": "blk-rules", "version": "^0.1.0" }, { "id": "blk-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              {
                "type": "character",
                "id": "ada",
                "name": "Ada",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "blk-rules:std", "levels": [{ "class": "blk-rules:hero", "gain": 20 }], "experience": 0 }
              },
              {
                "type": "area",
                "id": "corridor",
                "name": "Open Corridor",
                "sight_radius": 3,
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+--+--+--+",
                  "|                 |",
                  "+--+--+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "corridor",
                "area": "corridor",
                "factions": { "party": { "hostile_to": ["foes"] }, "foes": { "hostile_to": ["party"] } },
                "bodies": [
                  { "id": "party", "body": "blk-rules:hero_body", "party": true },
                  {
                    "id": "visible_blocker",
                    "body": "blk-rules:large_guard",
                    "name": "Visible Guard",
                    "members": [{ "id": "vb1", "character": "blk-rules:guard" }],
                    "at": [3, 0],
                    "facing": "west"
                  },
                  {
                    "id": "hidden_patrol",
                    "body": "blk-rules:large_guard",
                    "name": "Hidden Patroller",
                    "members": [{ "id": "hp1", "character": "blk-rules:guard" }],
                    "at": [4, 0],
                    "facing": "west",
                    "route": [[4, 0], [3, 0]]
                  }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Visible Target Hidden Mover Test",
                "party": { "min": 1, "max": 1 },
                "clock": { "step_ms": 50, "mode": "real_time" },
                "start": { "area": "corridor", "entry": "start" },
                "starting_party": ["ada"]
              }
            ]
            """));

        List<string> openContainers = new[] { artDir, rulesDir, openCampDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => openContainers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("blk-open-camp", "1").Succeeded);

            var waited = debug.Play("wait 400ms");
            Assert.True(waited.Succeeded, waited.Message);
            Assert.DoesNotContain("Hidden Patroller", waited.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("waits for", waited.Message, StringComparison.Ordinal);
        });

        ModuleSet openSet = LoadValid(openCampDir, scratch.Root);
        RuleSet openRules = openSet.Rules!;
        Definition openCampaign = openRules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState openState = CampaignRunner.NewState(openRules, openCampaign, CampaignRunner.StartingParty(openRules, openCampaign)!, seed: 1);
        CampaignRunner openRunner = new(openRules, openState);
        openRunner.Begin(DeterministicRandom.Shared);
        List<PlayFact> openRawFacts = openRunner.Advance(400, DeterministicRandom.Shared);
        BodyBlockedFact openHiddenBlocked = Assert.IsType<BodyBlockedFact>(openRawFacts.First(f => f is BodyBlockedFact { Body: "hidden_patrol" }));
        Assert.False(openHiddenBlocked.VisibleToParty);
        Assert.Equal((3, 0), (openHiddenBlocked.X, openHiddenBlocked.Y));
    }

    [Fact]
    public void WorldInteraction_TrimsFarOutOfReachDoorsAndPrioritizesNearbyInteractables()
    {
        using TempModules scratch = new();
        WriteModuleFiles(
            scratch,
            "wi-art",
            """{ "format": 1, "id": "wi-art", "kind": "assets", "version": "0.1.0", "title": "WI Art", "requires": [], "provenance": "Test fixture." }""");
        WriteModuleFiles(
            scratch,
            "wi-rules",
            """{ "format": 1, "id": "wi-rules", "kind": "ruleset", "version": "0.1.0", "title": "WI Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "hero", "name": "Hero", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] }
            ]
            """));
        string border = "+" + string.Concat(Enumerable.Repeat("--+", 12));
        string lane = "|" + new string(' ', (12 * 3) - 1) + "|";
        string campDir = WriteModuleFiles(
            scratch,
            "wi-camp",
            """{ "format": 1, "id": "wi-camp", "kind": "campaign", "version": "0.1.0", "title": "WI Camp", "requires": [{ "id": "wi-rules", "version": "^0.1.0" }, { "id": "wi-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", $$"""
            [
              {
                "type": "character",
                "id": "ada",
                "name": "Ada",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "wi-rules:std", "levels": [{ "class": "wi-rules:hero", "gain": 20 }], "experience": 0 }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Long Hall",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "walk_speed": 4,
                  "body_radius": 0.25,
                  "body_height": 1.7,
                  "eye_height": 1.5,
                  "reticle": { "scan_radius": 15, "reach": 2.2 }
                },
                "map": [
                  "{{border}}",
                  "{{lane}}",
                  "{{border}}"
                ],
                "interactables": [
                  { "id": "far_door", "name": "Far Bulkhead", "kind": "door", "pos": [10.5, 0.5, 1.0], "reach": 2.0 },
                  { "id": "mid_door", "name": "Mid Door", "kind": "door", "pos": [4.5, 0.5, 1.0], "reach": 2.0 },
                  { "id": "near_switch", "name": "Wall Switch", "kind": "lever", "pos": [5.2, 0.5, 1.0], "reach": 2.0 },
                  { "id": "close_door", "name": "Close Door", "kind": "door", "pos": [1.8, 0.5, 1.0], "reach": 2.2 }
                ],
                "entries": { "start": { "at": [0, 0], "pos": [0.5, 0.5, 0.0], "facing": "east", "yaw": 90 } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "WI Trim Test",
                "party": { "min": 1, "max": 1 },
                "clock": { "step_ms": 50, "mode": "real_time" },
                "start": { "area": "hall", "entry": "start" },
                "starting_party": ["ada"]
              }
            ]
            """));

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
            CampaignRunner runner = new(rules, state) { SpatialBackend = new EngineSpatialBackend(engine.Spatial) };
            runner.Begin(DeterministicRandom.Shared);

            WorldInteraction.Evaluation eval = WorldInteraction.Evaluate(runner);
            List<string> ids = eval.Candidates.Select(c => c.Id).ToList();

            // Far out-of-reach door (> 6u) is trimmed; in-reach door and nearby switch appear ahead of out-of-reach mid_door.
            Assert.DoesNotContain("far_door", ids);
            Assert.Contains("close_door", ids);
            Assert.Contains("near_switch", ids);
            Assert.Contains("mid_door", ids);
            Assert.True(ids.IndexOf("close_door") < ids.IndexOf("near_switch"));
            Assert.True(ids.IndexOf("near_switch") < ids.IndexOf("mid_door"));
        });
    }

    [Fact]
    public void Continuous3dStride_SidestepsSmallBarrelAndNamesBlockingBodyWhenTrapped()
    {
        using TempModules scratch = new();
        WriteModuleFiles(
            scratch,
            "obs-art",
            """{ "format": 1, "id": "obs-art", "kind": "assets", "version": "0.1.0", "title": "Obs Art", "requires": [], "provenance": "Test fixture." }""");
        WriteModuleFiles(
            scratch,
            "obs-rules",
            """{ "format": 1, "id": "obs-rules", "kind": "ruleset", "version": "0.1.0", "title": "Obs Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "hero", "name": "Hero", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "body", "id": "hero_body", "name": "Hero", "faction": "party", "step_ms": 200, "actions": [] },
              { "type": "character", "id": "ally", "name": "Scout Mira", "vitals": { "tracks": { "hp": 10 } } },
              { "type": "body", "id": "ally_body", "name": "Scout Mira", "faction": "party", "step_ms": 200, "radius": 0.35, "actions": [] }
            ]
            """));
        string campDir = WriteModuleFiles(
            scratch,
            "obs-camp",
            """{ "format": 1, "id": "obs-camp", "kind": "campaign", "version": "0.1.0", "title": "Obs Camp", "requires": [{ "id": "obs-rules", "version": "^0.1.0" }, { "id": "obs-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              {
                "type": "character",
                "id": "ada",
                "name": "Ada",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "obs-rules:std", "levels": [{ "class": "obs-rules:hero", "gain": 20 }], "experience": 0 }
              },
              {
                "type": "area",
                "id": "courtyard",
                "name": "Courtyard",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "walk_speed": 4,
                  "strafe_speed": 4,
                  "step_distance": 2.0,
                  "body_radius": 0.25,
                  "body_height": 1.7,
                  "eye_height": 1.5,
                  "geometry": {
                    "floor_z": 0.0,
                    "boxes": [
                      { "min": [2.0, 1.35, 0.0], "max": [2.3, 1.65, 1.0] },
                      { "min": [5.5, -2.0, 0.0], "max": [5.8, 2.8, 2.0] },
                      { "min": [1.0, 6.7, 0.0], "max": [3.5, 7.0, 2.0] },
                      { "min": [1.0, 8.0, 0.0], "max": [3.5, 8.3, 2.0] },
                      { "min": [2.0, 7.0, 0.0], "max": [2.5, 8.0, 1.2] }
                    ]
                  }
                },
                "interactables": [
                  { "id": "supply_crate", "name": "Supply Crate", "kind": "container", "pos": [2.25, 7.5, 1.25], "reach": 2.0 }
                ],
                "entries": { "start": { "at": [1, 1], "pos": [1.0, 1.5, 0.0], "facing": "east", "yaw": 90 } }
              },
              {
                "type": "tactics",
                "id": "courtyard",
                "area": "courtyard",
                "bodies": [
                  { "id": "party", "body": "obs-rules:hero_body", "party": true },
                  { "id": "hidden_bystander", "body": "obs-rules:ally_body", "name": "Hidden Bystander", "members": [{ "id": "b1", "character": "obs-rules:ally" }], "at": [6, 1], "pos": [6.0, 1.5, 0.0], "facing": "west" },
                  { "id": "scout_mira", "body": "obs-rules:ally_body", "name": "Scout Mira", "members": [{ "id": "m1", "character": "obs-rules:ally" }], "at": [2, 4], "pos": [2.0, 4.0, 0.0], "facing": "west" }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Obstacle Sidestep Test",
                "party": { "min": 1, "max": 1 },
                "clock": { "step_ms": 50, "mode": "real_time" },
                "start": { "area": "courtyard", "entry": "start" },
                "starting_party": ["ada"]
              }
            ]
            """));

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
            CampaignRunner runner = new(rules, state) { SpatialBackend = new EngineSpatialBackend(engine.Spatial) };
            runner.Begin(DeterministicRandom.Shared);

            // 1. Mid-stride small barrel box at [2.0..2.3, 1.35..1.65] ~1.0u ahead of [1.0, 1.5] with step_distance=2.0:
            //    `east` sidesteps past the barrel WITHOUT restarting a second full 2.0u stride (R13067-2).
            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
            IReadOnlyList<PlayFact> eastFacts = runner.Execute("east", DeterministicRandom.Shared);
            Assert.Empty(eastFacts.OfType<RefusedFact>());
            Assert.True(pose.X > 2.35, $"Expected cardinal `east` to slide past mid-stride barrel, ended at [{pose.X:F2}, {pose.Y:F2}]");
            Assert.True(pose.X <= 3.15, $"Expected sidestep not to overshoot 2.0u stride from x=1.0, ended at x={pose.X:F2}");

            // 2. Wall refusal with a bystander behind the solid wall (x=6.0 behind wall at x=5.5, R13067-1):
            //    keeps generic terrain refusal and NEVER leaks Hidden Bystander's name or coordinates through the wall.
            pose.X = 5.22;
            pose.Y = 1.5;
            pose.Yaw = 90;
            IReadOnlyList<PlayFact> wallBlocked = runner.Execute("east", DeterministicRandom.Shared);
            RefusedFact wallRefused = Assert.Single(wallBlocked.OfType<RefusedFact>());
            Assert.Contains("terrain or obstacle", wallRefused.Reason, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Hidden Bystander", wallRefused.Reason, StringComparison.Ordinal);
            Assert.DoesNotContain("6.0", wallRefused.Reason, StringComparison.Ordinal);

            // 3. Open lane (no wall anywhere along y=4.0) with friendly companion Scout Mira on the step line
            //    starting without overlap (1.0u apart, R13067-3): cardinal `east` passes cleanly past her.
            pose.X = 1.0;
            pose.Y = 4.0;
            pose.Yaw = 90;
            IReadOnlyList<PlayFact> companionLane = runner.Execute("east", DeterministicRandom.Shared);
            Assert.Empty(companionLane.OfType<RefusedFact>());
            Assert.True(pose.X > 2.35, $"Expected `east` on open lane to pass friendly Scout Mira at [2.0, 4.0], ended at [{pose.X:F2}, {pose.Y:F2}]");
            Assert.True(pose.X <= 3.15, $"Expected open-lane step past companion not to overshoot 2.0u stride, ended at x={pose.X:F2}");

            // 4. Narrow alley with open space beyond (no forward wall) blocked solely by a solid Supply Crate:
            //    refusal names the blocking prop and suggests `goto`/sidestep rather than a generic wall message.
            pose.X = 1.73;
            pose.Y = 7.5;
            pose.Yaw = 90;
            IReadOnlyList<PlayFact> crateBlocked = runner.Execute("east", DeterministicRandom.Shared);
            RefusedFact crateRefused = Assert.Single(crateBlocked.OfType<RefusedFact>());
            Assert.Contains("Supply Crate", crateRefused.Reason, StringComparison.Ordinal);
            Assert.Contains("goto", crateRefused.Reason, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void VoxelFire_FuelMatterHoldsWaterWhileOilMatterStaysWaterproof()
    {
        FireMatter fuel = RustyTales.Presentation.Scene.VoxelFire.FuelMatterForTests;
        FireMatter oil = RustyTales.Presentation.Scene.VoxelFire.OilMatterForTests;

        // #13069: flare/relight kindling holds water so `douse` can extinguish it; explicit Class-B oil stays waterproof.
        Assert.InRange(fuel.Holds, 0.4f, 0.6f);
        Assert.Equal(0.0f, oil.Holds);
    }
}
