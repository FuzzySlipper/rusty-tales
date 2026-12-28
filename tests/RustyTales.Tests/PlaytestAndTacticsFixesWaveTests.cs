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
                "map": [
                  "+--+--+--+--+--+",
                  "|              |",
                  "+--+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "yard",
                "area": "yard",
                "factions": { "party": { "hostile_to": ["foes"] }, "foes": { "hostile_to": ["party"] } },
                "companions": { "enabled": true, "body": "comp-rules:squad_member" },
                "bodies": [
                  { "id": "party", "body": "comp-rules:squad_member", "party": true },
                  { "id": "raider_1", "body": "comp-rules:raider_body", "members": [{ "id": "r1", "character": "comp-rules:raider" }], "at": [3, 0], "facing": "west" }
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
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Advance one tick so companion body `party_member_<bromId>` is spawned and synced.
        runner.Advance(50, DeterministicRandom.Shared);

        CampaignContext sliceCtx = new(runner, null, []);
        JsonObject tacticsSlice = Assert.IsType<JsonObject>(
            runner.Rules.Domains.Slices.Single(s => s.Key == "tactics").Project(sliceCtx));
        JsonArray actions = Assert.IsType<JsonArray>(tacticsSlice["actions"]);
        JsonObject shot = actions.Select(n => n!.AsObject()).Single(a => a["id"]!.GetValue<string>() == "carbine_shot");

        // Ada (leader on `party`) does NOT have a carbine, but Brom on `party_member_*` DOES!
        Assert.True(shot["available"]!.GetValue<bool>());
        Assert.Equal(2, shot["total_count"]!.GetValue<int>());
        Assert.Contains(shot["eligible_actors"]!.AsArray().Select(n => n!.GetValue<string>()), name => name == "Brom");
        Assert.Contains(shot["ready_actors"]!.AsArray().Select(n => n!.GetValue<string>()), name => name == "Brom");
        Assert.Contains(shot["targets"]!.AsArray().Select(n => n!.GetValue<string>()), id => id == "raider_1");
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
                  "brick": { "texture": "brick", "density": 1800, "stands": 25 }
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
                "type": "area",
                "id": "lab",
                "name": "Superhot Lab",
                "renderer": "voxels",
                "clock": { "mode": "real_time", "superhot": true, "superhot_action_ms": 500 },
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+  +  +  +",
                  "|        |",
                  "+--+--+--+"
                ],
                "voxels": { "surfaces": "set", "walls": "brick", "floors": "brick", "doors": "brick", "resolution": 8, "ceiling": 24, "door_height": 16, "cell_size": 1, "eye_height": 1.5 },
                "flows": {
                  "water": {
                    "sources": [
                      { "id": "tap", "pos": [1.5, 0.5, 0.4], "size": [0.4, 0.4, 0.4], "rate": 120 }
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

        host.Call(engine =>
        {
            Assert.False(session.ScenePreparing);
            Assert.True(session.HoldsWorld);

            // At rest in Superhot mode: Engine GameplayTime is held with 0 advance steps remaining.
            session.SyncGameplayTime(engine, stepSec);
            GameplayTimeReadout idle = engine.GameplayTime.Read();
            Assert.True(idle.Held);
            Assert.Equal(0u, idle.AdvanceRemainingSteps);

            // Discrete `wait 2s` advances CampaignRunner by +2000ms without disabling Superhot,
            // and queues a bounded GameplayTime.Advance of ~120 steps (2.0s at 60 Hz).
            var waited = debug.Play("wait 2s");
            Assert.True(waited.Succeeded, waited.Message);
            Assert.True(session.Runner!.SuperhotMode);
            Assert.Equal(2000L, session.Runner.State.Clock.ElapsedMs);

            GameplayTimeReadout afterWait = engine.GameplayTime.Read();
            Assert.False(afterWait.Held);
            Assert.True(afterWait.AdvanceRemainingSteps >= 119, $"Expected ~120 advance steps for 2s wait, got {afterWait.AdvanceRemainingSteps}");

            // Calling SyncGameplayTime again on subsequent idle updates does NOT cancel the active bounded advance.
            session.SyncGameplayTime(engine, stepSec);
            Assert.Equal(afterWait.AdvanceRemainingSteps, engine.GameplayTime.Read().AdvanceRemainingSteps);

            // A second discrete `wait 1s` while steps remain accumulates instead of truncating the earlier advance.
            var waitedMore = debug.Play("wait 1s");
            Assert.True(waitedMore.Succeeded, waitedMore.Message);
            Assert.Equal(3000L, session.Runner.State.Clock.ElapsedMs);
            GameplayTimeReadout afterSecondWait = engine.GameplayTime.Read();
            Assert.True(afterSecondWait.AdvanceRemainingSteps >= afterWait.AdvanceRemainingSteps + 59,
                $"Expected accumulated steps >= {afterWait.AdvanceRemainingSteps + 59}, got {afterSecondWait.AdvanceRemainingSteps}");

            // Driving Update with admitted steps during HoldsWorld steps VoxelAreaRenderer without double-advancing Clock.ElapsedMs.
            long clockBeforeAdmitted = session.Runner.State.Clock.ElapsedMs;
            view.Advance(simStep += 10, 10, stepSec, 10 * stepSec);
            session.Update(engine, 10, stepSec, changed: false);
            view.Tick();
            Assert.Equal(clockBeforeAdmitted, session.Runner.State.Clock.ElapsedMs);
        });
    }
}
