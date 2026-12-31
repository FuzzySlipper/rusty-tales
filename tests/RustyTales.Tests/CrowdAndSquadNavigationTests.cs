using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Generation;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>
/// End-to-end verification of Engine <c>ICrowdService</c> local avoidance, trail-following,
/// doorway yielding, dynamic <c>NavigationArea</c> cost/exclusion zones, named <c>nav_points</c>,
/// <c>set_body_goal</c> / <c>set_nav_points</c> / <c>set_nav_area</c> TS operations,
/// <c>tactics.behavior_state_changed</c> and <c>tactics.body_goal_arrived</c> events,
/// generator <c>emit.tactics.nav_points</c>, and save/load persistence across two unlike ruleset shapes.
/// </summary>
public sealed class CrowdAndSquadNavigationTests
{
    private static readonly byte[] OneByOneRgbaPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private static (string RulesDir, string ArtDir) WriteSquadFixtureBase(TempModules scratch, string prefix)
    {
        string artDir = Path.Combine(scratch.Root, $"{prefix}-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllText(Path.Combine(artDir, "module.json"), $$"""
            { "format": 1, "id": "{{prefix}}-art", "kind": "assets", "version": "1.0.0", "title": "Art", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllBytes(Path.Combine(artDir, "p.png"), OneByOneRgbaPng);
        File.WriteAllText(Path.Combine(artDir, "assets.json"), """
            [
              { "type": "asset", "id": "wall", "media": "image", "file": "p.png" }
            ]
            """);

        string rulesDir = Path.Combine(scratch.Root, $"{prefix}-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), $$"""
            { "format": 1, "id": "{{prefix}}-rules", "kind": "ruleset", "version": "1.0.0", "title": "Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Credits" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "race", "id": "bot", "name": "Bot" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "trooper", "name": "Trooper", "levels": [ { "xp": 0, "hp": "20" } ] },
              {
                "type": "character",
                "id": "lead",
                "name": "Lead-01",
                "race": "bot",
                "stats": { "str": 12 },
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "progression": { "levels": [ { "class": "trooper", "gain": 20 } ] }
              },
              {
                "type": "character",
                "id": "wing_a",
                "name": "Wing-02",
                "race": "bot",
                "stats": { "str": 12 },
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "progression": { "levels": [ { "class": "trooper", "gain": 20 } ] }
              },
              {
                "type": "character",
                "id": "wing_b",
                "name": "Wing-03",
                "race": "bot",
                "stats": { "str": 12 },
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "progression": { "levels": [ { "class": "trooper", "gain": 20 } ] }
              },
              {
                "type": "character",
                "id": "raider",
                "name": "Raider",
                "race": "bot",
                "stats": { "str": 10 },
                "vitals": { "tracks": { "hp": { "current": 15, "max": 15 } } },
                "progression": { "levels": [ { "class": "trooper", "gain": 15 } ] }
              },
              {
                "type": "action",
                "id": "poke",
                "name": "Poke",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": [ { "op": "damage", "track": "hp", "amount": "2" } ]
              },
              {
                "type": "combat",
                "id": "combat",
                "name": "Combat",
                "round_seconds": 6,
                "budget": [ { "id": "act", "per_turn": 1 } ],
                "track": "hp",
                "initiative": "1d10",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "defeated": "self.hp <= 0",
                "dead": "self.hp <= 0",
                "actions": [ { "action": "poke" } ]
              },
              {
                "type": "timed_action",
                "id": "burst",
                "name": "Burst",
                "windup_ms": 100,
                "commit_ms": 50,
                "effect_ms": 50,
                "recovery_ms": 400,
                "cooldown_ms": 600,
                "target": { "shape": "cone", "range": 14, "cone_angle": 45, "hits": "foes" },
                "hit": [ { "op": "damage", "track": "hp", "amount": "2" } ]
              }
            ]
            """);
        return (rulesDir, artDir);
    }

    [Fact]
    public void Crowd_CompanionsFollowTrailAvoidOverlapAndYieldInNarrowPassages()
    {
        using TempModules scratch = new();
        WriteSquadFixtureBase(scratch, "crw");
        string campDir = Path.Combine(scratch.Root, "crw-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "crw-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Crowd Follow Test",
              "requires": [
                { "id": "crw-rules", "version": "^1.0.0" },
                { "id": "crw-art", "version": "^1.0.0" }
              ],
              "provenance": "Test fixture"
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              {
                "type": "campaign",
                "id": "camp",
                "name": "Crowd Follow Test",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 6 },
                "starting_party": ["crw-rules:lead", "crw-rules:wing_a", "crw-rules:wing_b"]
              },
              {
                "type": "body",
                "id": "squad_body",
                "name": "Bot",
                "faction": "party",
                "step_ms": 220,
                "move_speed": 4.8,
                "radius": 0.34,
                "height": 1.7,
                "weight": 1.5,
                "room": 0.3,
                "narrows": 0.6,
                "acceleration": 20.0,
                "actions": ["crw-rules:burst"]
              },
              {
                "type": "tactical_behavior",
                "id": "follow_ai",
                "name": "Follow AI",
                "think_ms": 200,
                "sight": 16,
                "view": "around",
                "start": "follow",
                "states": {
                  "follow": {
                    "do": "follow_party",
                    "follow_min": 0.6,
                    "catchup_dist": 3.5,
                    "max_leash": 18.0,
                    "separation": 0.85
                  }
                }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Long Hall",
                "view": "first_person",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, -1], "max": [16, 10, 4] },
                  "eye_height": 1.5,
                  "body_radius": 0.35,
                  "walk_speed": 5.0,
                  "geometry": {
                    "floor_z": 0.0,
                    "boxes": [
                      { "min": [7.5, 0.0, 0.0], "max": [8.5, 3.8, 3.0] },
                      { "min": [7.5, 6.2, 0.0], "max": [8.5, 10.0, 3.0] }
                    ]
                  },
                  "companions": {
                    "enabled": true,
                    "default_behavior": "follow_ai",
                    "body": "squad_body",
                    "slots": [[-0.9, 1.5], [0.9, 1.5]]
                  }
                },
                "entries": { "start": { "at": [2, 5], "pos": [2.5, 5.0, 0.0], "facing": "east", "yaw": 90 } }
              },
              {
                "type": "tactics",
                "id": "hall_tactics",
                "area": "hall",
                "bodies": [
                  { "id": "party", "body": "squad_body", "party": true }
                ]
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
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 7);
            CampaignRunner runner = new(rules, state) { SpatialBackend = new EngineSpatialBackend(engine) };
            try
            {
                runner.Begin(DeterministicRandom.Shared);
                TacticsState tactics = TacticsDomain.StateOf(state.Domains);
                SortedDictionary<string, TacticalBody> bodies = tactics.Areas[state.Area.QualifiedId];
                List<TacticalBody> companions = bodies.Values
                    .Where(b => TacticsArea.TryParseCompanionBodyId(b.Id, out _))
                    .OrderBy(b => b.Id, StringComparer.Ordinal)
                    .ToList();
                Assert.Equal(2, companions.Count);

                // Walk player through the central doorway from X=2.5 to X=12.5 over several seconds.
                for (int step = 0; step < 5; step++)
                {
                    runner.Execute("move forward 450ms", DeterministicRandom.Shared);
                }

                runner.Execute("wait 2500ms", DeterministicRandom.Shared);

                double partyX = bodies["party"].WorldX!.Value;
                Assert.True(partyX > 10.0, $"Expected party to pass doorway past X=10, got {partyX:F2}");

                foreach (TacticalBody comp in companions)
                {
                    Assert.NotNull(comp.LastCrowdState);
                    Assert.True(comp.WorldX!.Value > 8.0, $"Expected companion {comp.Id} to navigate through doorway behind party, got X={comp.WorldX:F2}");
                }

                // Local avoidance: the two companions must maintain real physical separation rather than collapsing onto one point.
                double sep = Math.Sqrt(
                    Math.Pow(companions[0].WorldX!.Value - companions[1].WorldX!.Value, 2)
                    + Math.Pow(companions[0].WorldY!.Value - companions[1].WorldY!.Value, 2));
                Assert.True(sep >= 0.55, $"Expected local avoidance separation >= 0.55m between companions, got {sep:F2}m");
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    [Fact]
    public void Crowd_ScriptedNearestCoverFlankNavAreaIgnoreEventsAndSaveLoadRoundTrip()
    {
        using TempModules scratch = new();
        WriteSquadFixtureBase(scratch, "fear");
        string campDir = Path.Combine(scratch.Root, "fear-camp");
        Directory.CreateDirectory(campDir);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));

        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "fear-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "FEAR Choreography Test",
              "requires": [
                { "id": "fear-rules", "version": "^1.0.0" },
                { "id": "fear-art", "version": "^1.0.0" }
              ],
              "scripts": {
                "files": ["scripts/director.ts"],
                "state": {
                  "state_changes": { "type": "string[]", "default": [] },
                  "arrivals": { "type": "string[]", "default": [] },
                  "cover_count": 0
                }
              },
              "provenance": "Test fixture"
            }
            """);

        // Two-lane arena (20x14):
        // - Horizontal divider wall along Y in [5.5, 6.5] from X=5 to X=15:
        //   * North lane (direct firelane): Y in [1..5.5] — shorter straight path from (3, 3) to (17, 3)!
        //   * South lane (flank hall): Y in [6.5..13] — detour around the divider when firelane is marked dear!
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              {
                "type": "campaign",
                "id": "camp",
                "name": "FEAR Choreography Test",
                "start": { "area": "sector", "entry": "start" },
                "party": { "min": 1, "max": 6 },
                "starting_party": ["fear-rules:lead", "fear-rules:wing_a", "fear-rules:wing_b"]
              },
              {
                "type": "body",
                "id": "marine",
                "name": "Bot",
                "faction": "party",
                "step_ms": 200,
                "move_speed": 5.2,
                "radius": 0.34,
                "height": 1.7,
                "weight": 1.5,
                "room": 0.25,
                "narrows": 0.6,
                "acceleration": 24.0,
                "actions": ["fear-rules:burst"]
              },
              {
                "type": "body",
                "id": "enemy_body",
                "name": "Raider",
                "faction": "enemy",
                "step_ms": 300,
                "move_speed": 3.5,
                "radius": 0.35,
                "height": 1.7,
                "actions": ["fear-rules:burst"]
              },
              {
                "type": "tactical_behavior",
                "id": "sentry_ai",
                "name": "Sentry AI",
                "think_ms": 200,
                "sight": 20,
                "view": "around",
                "start": "watch",
                "states": {
                  "watch": {
                    "do": "alert",
                    "to": [
                      { "state": "fight", "when": "behavior.foes_seen > 0", "score": "10" }
                    ]
                  },
                  "fight": {
                    "do": "hold_range",
                    "min": 3,
                    "max": 12,
                    "act": "fear-rules:burst"
                  }
                }
              },
              {
                "type": "area",
                "id": "sector",
                "name": "Two-Lane Sector",
                "view": "first_person",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, -1], "max": [20, 14, 4] },
                  "eye_height": 1.5,
                  "body_radius": 0.35,
                  "walk_speed": 4.5,
                  "geometry": {
                    "floor_z": 0.0,
                    "boxes": [
                      { "min": [5.0, 5.2, 0.0], "max": [15.0, 6.8, 3.0] }
                    ]
                  },
                  "companions": {
                    "enabled": true,
                    "body": "marine",
                    "slots": [[-1.0, 1.4], [1.0, 1.4]]
                  }
                },
                "entries": { "start": { "at": [2, 3], "pos": [2.0, 3.0, 0.0], "facing": "east", "yaw": 90 } }
              },
              {
                "type": "tactics",
                "id": "sector_tactics",
                "area": "sector",
                "factions": {
                  "party": { "hostile_to": ["enemy"], "allies": ["party"] },
                  "enemy": { "hostile_to": ["party"], "allies": ["enemy"] }
                },
                "nav_points": {
                  "cover": [
                    [3.5, 11.0, 0.0],
                    [17.5, 11.0, 0.0]
                  ]
                },
                "bodies": [
                  { "id": "party", "body": "marine", "party": true },
                  { "id": "raider_1", "body": "enemy_body", "pos": [18.0, 3.0, 0.0], "yaw": 270, "behavior": "sentry_ai", "members": [{ "character": "fear-rules:raider" }] }
                ]
              }
            ]
            """);

        File.WriteAllText(Path.Combine(campDir, "scripts", "director.ts"), """
            on("tactics.behavior_state_changed", (ev, state) => {
                set("state_changes", [...state.state_changes, `${ev.body}:${ev.from}->${ev.to}`]);
            });

            on("tactics.body_goal_arrived", (ev, state) => {
                set("arrivals", [...state.arrivals, `${ev.body}:${ev.goal}:${ev.point_set ?? ""}`]);
            });

            command("order-flank", () => {
                const cover = nav_points("cover");
                set("cover_count", cover.length);

                // Publish a dynamic subset pointing to the nearest cover on the south-west corner.
                op({
                    op: "set_nav_points",
                    id: "cover_active",
                    points: [
                        [3.5, 10.5, 0.0],
                        [17.5, 11.0, 0.0]
                    ]
                });

                // Mark the direct north corridor (Y in [0..5.2], X in [5..15]) as an expensive firelane (cost 40).
                op({
                    op: "set_nav_area",
                    id: "north_firelane",
                    kind: "dear",
                    min: [5.0, 0.0, -1.0],
                    max: [15.0, 5.2, 3.0],
                    cost: 40
                });

                const tac = tactics();
                if (!tac) return "no tactics";
                const wings = tac.bodies.filter(b => b.id.startsWith("party_member_"));
                const wingA = wings[0];
                const wingB = wings[1];
                if (!wingA || !wingB) return "need 2 wings";

                // Wing A takes nearest active cover via CrowdGoal.GoToNearest and holds cover (clear_on_arrive: false).
                op({
                    op: "set_body_goal",
                    body: wingA.id,
                    goal: "nearest",
                    point_set: "cover_active",
                    distance: 0.6,
                    speed_scale: 1.2,
                    clear_on_arrive: false
                });

                // Wing B flanks to the far east side (17.0, 3.0) facing west (270°), routing AROUND north_firelane via south hall!
                op({
                    op: "set_body_goal",
                    body: wingB.id,
                    goal: "go_and_face",
                    pos: [17.0, 3.0, 0.0],
                    yaw: 270,
                    distance: 0.65,
                    speed_scale: 1.25,
                    engage: false,
                    clear_on_arrive: true
                });

                say("Flank and cover orders issued.");
                return;
            });

            command("order-charge", () => {
                const tac = tactics();
                if (!tac) return "no tactics";
                const wings = tac.bodies.filter(b => b.id.startsWith("party_member_"));
                const wingA = wings[0];
                if (!wingA) return "need wing";
                // Explicitly ignore north_firelane so the unit charges straight down the direct lane!
                op({
                    op: "set_body_goal",
                    body: wingA.id,
                    goal: "go",
                    pos: [17.0, 3.0, 0.0],
                    distance: 0.7,
                    speed_scale: 1.25,
                    engage: false,
                    ignore_nav_areas: ["north_firelane"]
                });
                say("Charge order issued.");
                return;
            });

            command("inspect-crowd", (_words, state) => {
                const tac = tactics();
                const summary = tac
                    ? tac.bodies.map(b => `${b.id}[state=${b.behavior_state ?? "-"},goal=${b.goal ?? "-"},crowd=${b.crowd_state ?? "-"}]`).join(";")
                    : "none";
                say(`COVER=${state.cover_count}|CHANGES=${state.state_changes.join(",")}|ARRIVALS=${state.arrivals.join(",")}|BODIES=${summary}`);
            });
            """);

        // Validate & compile the TypeScript script using the real CLI compiler (also checks generated tales.d.ts!).
        StringWriter validateOut = new();
        int validateCode = TalesCli.Run(["module", "validate", campDir], validateOut, scratch.Root);
        Assert.True(validateCode == TalesCli.Ok, validateOut.ToString());

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 11);
            CampaignRunner runner = new(rules, state) { SpatialBackend = new EngineSpatialBackend(engine) };
            try
            {
                runner.Begin(DeterministicRandom.Shared);
                string areaId = state.Area.QualifiedId;
                TacticsState tactics = TacticsDomain.StateOf(state.Domains);
                SortedDictionary<string, TacticalBody> bodies = tactics.Areas[areaId];
                List<TacticalBody> wings = bodies.Values
                    .Where(b => TacticsArea.TryParseCompanionBodyId(b.Id, out _))
                    .OrderBy(b => b.Id, StringComparer.Ordinal)
                    .ToList();
                Assert.Equal(2, wings.Count);

                // Place both wings cleanly at the west entry of the north lane so the south lane is strictly longer unless north_firelane is avoided.
                wings[0].SetWorldPose(3.0, 3.0, 0.0, 90);
                wings[1].SetWorldPose(3.0, 4.0, 0.0, 90);

                // Issue flank + nearest-cover orders from TypeScript.
                IReadOnlyList<PlayFact> orderFacts = runner.Execute("order-flank", DeterministicRandom.Shared);
                Assert.DoesNotContain(orderFacts, f => f is RefusedFact);
                Assert.Equal("nearest", wings[0].ScriptGoal?.Kind);
                Assert.Equal("go_and_face", wings[1].ScriptGoal?.Kind);
                Assert.True(tactics.NavAreas[areaId].ContainsKey("north_firelane"));
                Assert.True(tactics.NavPoints[areaId].ContainsKey("cover_active"));

                // Verify save/load round-trip preserves script_goal, nav_areas, and nav_points mid-maneuver!
                string savedJson = SaveFile.ToJson(state, set);
                List<ModuleDiagnostic> loadProblems = [];
                CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "save.json", set, loadProblems);
                Assert.NotNull(loaded);
                Assert.Empty(loadProblems);
                TacticsState loadedTactics = TacticsDomain.StateOf(loaded!.Domains);
                Assert.Equal("nearest", loadedTactics.Areas[areaId][wings[0].Id].ScriptGoal?.Kind);
                Assert.Equal("go_and_face", loadedTactics.Areas[areaId][wings[1].Id].ScriptGoal?.Kind);
                Assert.Equal(270.0, loadedTactics.Areas[areaId][wings[1].Id].ScriptGoal?.Yaw);
                Assert.True(loadedTactics.NavAreas[areaId].ContainsKey("north_firelane"));
                Assert.Equal(40u, loadedTactics.NavAreas[areaId]["north_firelane"].Cost);
                Assert.Equal(2, loadedTactics.NavPoints[areaId]["cover_active"].Count);

                // Advance time until Wing B completes its flank (clearing its goal on arrival) and track peak Y to prove south-hall detour around north_firelane!
                double wingBMaxY = wings[1].WorldY!.Value;
                for (int i = 0; i < 30 && wings[1].ScriptGoal is not null; i++)
                {
                    runner.Execute("wait 250ms", DeterministicRandom.Shared);
                    wingBMaxY = Math.Max(wingBMaxY, wings[1].WorldY!.Value);
                }

                // 1. Wing A reached nearest cover point (3.5, 10.5) and holds cover because clear_on_arrive is false.
                double distWingAToCover = Math.Sqrt(Math.Pow(wings[0].WorldX!.Value - 3.5, 2) + Math.Pow(wings[0].WorldY!.Value - 10.5, 2));
                Assert.True(distWingAToCover < 1.3, $"Expected Wing A near cover (3.5, 10.5), got ({wings[0].WorldX:F2}, {wings[0].WorldY:F2})");
                Assert.Equal("nearest", wings[0].ScriptGoal?.Kind);

                // 2. Wing B flanked around north_firelane via the south hall (Y > 6.8), arrived at (17, 3), faced west (~270°), and cleared goal.
                Assert.True(wingBMaxY > 6.8, $"Expected Wing B to detour south around dear firelane (peak Y > 6.8), got maxY={wingBMaxY:F2}");
                double distWingBToFlank = Math.Sqrt(Math.Pow(wings[1].WorldX!.Value - 17.0, 2) + Math.Pow(wings[1].WorldY!.Value - 3.0, 2));
                Assert.True(distWingBToFlank < 1.3, $"Expected Wing B at flank point (17, 3), got ({wings[1].WorldX:F2}, {wings[1].WorldY:F2})");
                Assert.Null(wings[1].ScriptGoal);
                double yawErr = Math.Abs(((wings[1].Yaw!.Value - 270.0 + 540.0) % 360.0) - 180.0);
                Assert.True(yawErr < 15.0, $"Expected Wing B facing west (~270°) on arrival, got {wings[1].Yaw:F1}°");

                // 3. TS events fired cleanly: raider_1 transitioned watch->fight, both wings emitted tactics.body_goal_arrived, and nav_points("cover") returned 2 authored points.
                IReadOnlyList<PlayFact> inspectFacts = runner.Execute("inspect-crowd", DeterministicRandom.Shared);
                string report = string.Join("\n", inspectFacts.Select(f => f.Describe()));
                Assert.Contains("COVER=2", report, StringComparison.Ordinal);
                Assert.Contains("raider_1:watch->fight", report, StringComparison.Ordinal);
                Assert.Contains($"{wings[0].Id}:nearest:cover_active", report, StringComparison.Ordinal);
                Assert.Contains($"{wings[1].Id}:go_and_face:", report, StringComparison.Ordinal);

                // 4. Explicit ignore_nav_areas lets Wing A cut directly through north_firelane (staying in Y < 5.5) instead of detouring south!
                wings[0].SetWorldPose(3.0, 3.0, 0.0, 90);
                runner.Execute("order-charge", DeterministicRandom.Shared);
                double wingAMaxY = wings[0].WorldY!.Value;
                for (int i = 0; i < 12; i++)
                {
                    runner.Execute("wait 350ms", DeterministicRandom.Shared);
                    wingAMaxY = Math.Max(wingAMaxY, wings[0].WorldY!.Value);
                }

                Assert.True(wings[0].WorldX!.Value > 14.5, $"Expected Wing A ignoring firelane to sprint east past X=14.5, got X={wings[0].WorldX:F2}");
                Assert.True(wingAMaxY < 5.5, $"Expected Wing A ignoring firelane to stay in direct north lane (max Y < 5.5), got maxY={wingAMaxY:F2}");
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    [Fact]
    public void Crowd_GeneratorEmitsNavPointsAndUnlikeRulesetFleeAndSchemaValidation()
    {
        using TempModules scratch = new();
        // Second unlike ruleset shape: non-shooter medieval town with fleeing townsfolk & procedural generator emitting shelter nav_points.
        string rulesDir = Path.Combine(scratch.Root, "town-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "town-rules", "kind": "ruleset", "version": "1.0.0", "title": "Town Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), """
            [
              { "type": "attribute", "id": "wit", "name": "Wit", "min": 1, "max": 10, "default": 5 },
              { "type": "track", "id": "hp", "name": "Resolve", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "race", "id": "folk", "name": "Townsfolk" },
              { "type": "advancement", "id": "adv", "name": "Simple", "experience": "class", "max_level": 5 },
              { "type": "class", "id": "warden", "name": "Warden", "levels": [ { "xp": 0, "hp": "10" } ] },
              {
                "type": "character",
                "id": "warden",
                "name": "Warden",
                "race": "folk",
                "stats": { "wit": 6 },
                "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
                "progression": { "levels": [ { "class": "warden", "gain": 10 } ] }
              },
              {
                "type": "character",
                "id": "villager",
                "name": "Baker",
                "race": "folk",
                "stats": { "wit": 4 },
                "vitals": { "tracks": { "hp": { "current": 6, "max": 6 } } },
                "progression": { "levels": [ { "class": "warden", "gain": 6 } ] }
              },
              {
                "type": "character",
                "id": "wolf",
                "name": "Dire Wolf",
                "race": "folk",
                "stats": { "wit": 3 },
                "vitals": { "tracks": { "hp": { "current": 8, "max": 8 } } },
                "progression": { "levels": [ { "class": "warden", "gain": 8 } ] }
              },
              {
                "type": "action",
                "id": "shove",
                "name": "Shove",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": [ { "op": "damage", "track": "hp", "amount": "1" } ]
              },
              {
                "type": "combat",
                "id": "combat",
                "name": "Skirmish",
                "round_seconds": 6,
                "budget": [ { "id": "act", "per_turn": 1 } ],
                "track": "hp",
                "initiative": "1d6",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "defeated": "self.hp <= 0",
                "dead": "self.hp <= 0",
                "actions": [ { "action": "shove" } ]
              }
            ]
            """);

        string artDir = Path.Combine(scratch.Root, "town-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            { "format": 1, "id": "town-art", "kind": "assets", "version": "1.0.0", "title": "Town Art", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllBytes(Path.Combine(artDir, "p.png"), OneByOneRgbaPng);
        File.WriteAllText(Path.Combine(artDir, "assets.json"), """
            [ { "type": "asset", "id": "wall", "media": "image", "file": "p.png" } ]
            """);

        string campDir = Path.Combine(scratch.Root, "town-camp");
        Directory.CreateDirectory(campDir);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "town-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Town Crowd Test",
              "requires": [
                { "id": "town-rules", "version": "^1.0.0" },
                { "id": "town-art", "version": "^1.0.0" }
              ],
              "scripts": {
                "files": ["scripts/town.ts"],
                "state": { "fled": false, "shelter_count": 0 }
              },
              "provenance": "Test fixture"
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              {
                "type": "campaign",
                "id": "camp",
                "name": "Town Crowd Test",
                "start": { "area": "square", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["town-rules:warden"]
              },
              {
                "type": "body",
                "id": "folk_body",
                "name": "Townsfolk",
                "faction": "town",
                "step_ms": 250,
                "move_speed": 4.2,
                "radius": 0.35,
                "height": 1.7,
                "weight": 0.8,
                "room": 0.3,
                "narrows": 0.6,
                "acceleration": 12.0
              },
              {
                "type": "body",
                "id": "wolf_body",
                "name": "Dire Wolf",
                "faction": "beast",
                "step_ms": 250,
                "move_speed": 4.0,
                "radius": 0.4,
                "height": 1.1,
                "weight": 1.2,
                "narrows": 1.0
              },
              {
                "type": "generator",
                "id": "market_gen",
                "name": "Market",
                "size": [12, 12],
                "terrain": { "wall": { "glyph": "#", "solid": true }, "cobble": { "glyph": "." } },
                "layers": [
                  { "id": "open", "step": "fill", "terrain": "cobble" },
                  { "id": "entry", "step": "place", "feature": "entry", "count": 1 },
                  { "id": "shelters", "step": "place", "feature": "shelter", "count": 3 }
                ],
                "emit": {
                  "view": "first_person",
                  "area": {
                    "name": "Generated Market",
                    "clock": { "mode": "real_time" },
                    "continuous": { "bounds": { "min": [0, 0, -1], "max": [12, 12, 4] }, "geometry": { "floor_z": 0 } }
                  },
                  "entries": { "start": "entry" },
                  "tactics": {
                    "party": { "body": "folk_body" },
                    "nav_points": { "shelters": "shelter" }
                  }
                }
              },
              {
                "type": "area",
                "id": "square",
                "name": "Town Square",
                "view": "first_person",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, -1], "max": [16, 12, 4] },
                  "eye_height": 1.5,
                  "body_radius": 0.35,
                  "walk_speed": 4.0,
                  "geometry": { "floor_z": 0.0 }
                },
                "entries": { "start": { "at": [2, 2], "pos": [2.0, 2.0, 0.0], "facing": "east", "yaw": 90 } }
              },
              {
                "type": "tactics",
                "id": "square_tactics",
                "area": "square",
                "bodies": [
                  { "id": "party", "body": "folk_body", "party": true },
                  { "id": "baker", "body": "folk_body", "pos": [6.0, 6.0, 0.0], "yaw": 0, "members": [{ "character": "town-rules:villager" }] },
                  { "id": "wolf", "body": "wolf_body", "pos": [4.5, 6.0, 0.0], "yaw": 90, "members": [{ "character": "town-rules:wolf" }] }
                ]
              }
            ]
            """);
        File.WriteAllText(Path.Combine(campDir, "scripts", "town.ts"), """
            on("tactics.body_goal_arrived", (ev) => {
                if (ev.body === "baker" && ev.goal === "flee") {
                    set("fled", true);
                }
            });

            command("panic", () => {
                op({ op: "set_body_goal", body: "baker", goal: "flee", target_body: "wolf", distance: 6.5, engage: false, clear_on_arrive: true });
                say("Baker flees!");
            });

            command("bad-goal-party", () => {
                op({ op: "set_body_goal", body: "party", goal: "stand" });
            });

            command("town-status", (_w, state) => {
                say(`FLED=${state.fled}`);
            });
            """);

        StringWriter valOut = new();
        int valCode = TalesCli.Run(["module", "validate", campDir], valOut, scratch.Root);
        Assert.True(valCode == TalesCli.Ok, valOut.ToString());

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        // 1. Verify generator emits tactics.nav_points.shelters from feature "shelter".
        Definition genDef = set.Rules!.OfType(DefinitionTypes.Generator).Single();
        GenResult genRun = GeneratorRunner.Run(set.Rules, new GenRequest(genDef, Seed: 5), DeterministicRandom.Shared);
        JsonObject? emittedTactics = GenEmitter.Tactics(genDef, genRun.Canvas);
        Assert.NotNull(emittedTactics);
        JsonArray shelters = emittedTactics!["nav_points"]!["shelters"]!.AsArray();
        Assert.Equal(3, shelters.Count);

        // 2. Verify schema documentation covers all new definitions & ops.
        foreach ((string topic, string expected) in new[]
        {
            ("body", "narrows"),
            ("tactics", "nav_points"),
            ("scripts", "set_body_goal"),
            ("scripts", "set_nav_points"),
            ("scripts", "set_nav_area"),
            ("scripts", "tactics.behavior_state_changed"),
            ("scripts", "tactics.body_goal_arrived"),
        })
        {
            StringWriter schemaOut = new();
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", topic], schemaOut, Rules.RepositoryRoot));
            Assert.Contains(expected, schemaOut.ToString(), StringComparison.Ordinal);
        }

        // 3. Verify civilian flees from wolf in real Engine crowd and raises tactics.body_goal_arrived.
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            Definition campaign = set.Rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignState state = CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 9);
            CampaignRunner runner = new(set.Rules, state) { SpatialBackend = new EngineSpatialBackend(engine) };
            try
            {
                runner.Begin(DeterministicRandom.Shared);
                // Invalid set_body_goal on party is cleanly refused.
                IReadOnlyList<PlayFact> badFacts = runner.Execute("bad-goal-party", DeterministicRandom.Shared);
                Assert.Contains(badFacts, f => f is ScriptRefusedFact or RefusedFact);

                runner.Execute("panic", DeterministicRandom.Shared);
                runner.Execute("wait 3s", DeterministicRandom.Shared);

                TacticsState tactics = TacticsDomain.StateOf(state.Domains);
                TacticalBody baker = tactics.Areas[state.Area.QualifiedId]["baker"];
                TacticalBody wolf = tactics.Areas[state.Area.QualifiedId]["wolf"];
                double dist = Math.Sqrt(Math.Pow(baker.WorldX!.Value - wolf.WorldX!.Value, 2) + Math.Pow(baker.WorldY!.Value - wolf.WorldY!.Value, 2));
                Assert.True(dist >= 6.0, $"Expected fleeing baker >= 6.0m from wolf, got {dist:F2}m");

                IReadOnlyList<PlayFact> statusFacts = runner.Execute("town-status", DeterministicRandom.Shared);
                Assert.Contains(statusFacts, f => f.Describe().Contains("FLED=true", StringComparison.Ordinal));
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });

        // 4. Verify invalid body crowd parameters fail module validation cleanly.
        string badBodyDir = scratch.Manifest("bad-crowd-body", """
            { "format": 1, "id": "bad-crowd-body", "kind": "ruleset", "version": "1.0.0", "title": "Bad", "requires": [], "provenance": "Test" }
            """);
        File.WriteAllText(Path.Combine(badBodyDir, "bad.json"), """
            [
              { "type": "body", "id": "b1", "name": "Bad", "step_ms": 200, "weight": 0, "room": -0.5, "narrows": 1.5, "acceleration": -2 }
            ]
            """);
        ModuleSet badSet = ModuleLoader.Load(badBodyDir, [scratch.Root]);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.JsonPath?.EndsWith(".weight", StringComparison.Ordinal) == true);
        Assert.Contains(badSet.Diagnostics, d => d.JsonPath?.EndsWith(".room", StringComparison.Ordinal) == true);
        Assert.Contains(badSet.Diagnostics, d => d.JsonPath?.EndsWith(".narrows", StringComparison.Ordinal) == true);
        Assert.Contains(badSet.Diagnostics, d => d.JsonPath?.EndsWith(".acceleration", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void Crowd_HazardAvoidingPatrolRespectsConditionalFluidSurfaceWhenGuard()
    {
        using TempModules scratch = new();
        WriteSquadFixtureBase(scratch, "haz");
        string campDir = Path.Combine(scratch.Root, "haz-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "haz-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Crowd Hazard Test",
              "requires": [
                { "id": "haz-rules", "version": "^1.0.0" },
                { "id": "haz-art", "version": "^1.0.0" }
              ],
              "provenance": "Test fixture"
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              {
                "type": "campaign",
                "id": "camp",
                "name": "Crowd Hazard Test",
                "start": { "area": "yard", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["haz-rules:lead"]
              },
              { "type": "variable", "id": "flooded", "value_type": "boolean", "initial": true },
              {
                "type": "body",
                "id": "scout_body",
                "name": "Scout",
                "faction": "neutral",
                "step_ms": 200,
                "move_speed": 4.5,
                "radius": 0.35,
                "height": 1.7
              },
              {
                "type": "tactical_behavior",
                "id": "patrol_ai",
                "name": "Patrol",
                "think_ms": 200,
                "sight": 6,
                "start": "patrol",
                "states": { "patrol": { "do": "patrol", "speed_scale": 1.0 } }
              },
              {
                "type": "area",
                "id": "yard",
                "name": "Flooded Yard",
                "view": "first_person",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, -1], "max": [18, 10, 4] },
                  "geometry": { "floor_z": 0.0 },
                  "surfaces": [
                    {
                      "id": "flood_trench",
                      "kind": "fluid",
                      "when": "campaign.var.flooded == true",
                      "min": [7.0, 0.0, -1.0],
                      "max": [11.0, 10.0, 2.0]
                    }
                  ]
                },
                "entries": { "start": { "at": [1, 1], "pos": [1.5, 1.5, 0.0], "facing": "east", "yaw": 90 } }
              },
              {
                "type": "tactics",
                "id": "yard_tactics",
                "area": "yard",
                "bodies": [
                  { "id": "party", "body": "scout_body", "party": true },
                  { "id": "scout", "body": "scout_body", "pos": [5.5, 5.0, 0.0], "yaw": 90, "behavior": "patrol_ai", "waypoints": [[14.5, 5.0, 0.0], [5.5, 5.0, 0.0]] }
                ]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
            CampaignState state = CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 3);
            CampaignRunner runner = new(set.Rules, state) { SpatialBackend = new EngineSpatialBackend(engine) };
            try
            {
                runner.Begin(DeterministicRandom.Shared);
                TacticsState tactics = TacticsDomain.StateOf(state.Domains);
                TacticalBody scout = tactics.Areas[state.Area.QualifiedId]["scout"];

                // While flooded == true, scout cannot enter the fluid trench X in [7..11].
                runner.Execute("wait 2s", DeterministicRandom.Shared);
                Assert.True(scout.WorldX!.Value < 7.05, $"Expected scout to stay out of active flood_trench (X < 7.05), got X={scout.WorldX:F2}");

                // Drain the trench (flooded = false) -> scout crosses freely to the east waypoint!
                state.Variables["flooded"] = Value.Of(false);
                double maxX = scout.WorldX!.Value;
                for (int i = 0; i < 12; i++)
                {
                    runner.Execute("wait 400ms", DeterministicRandom.Shared);
                    maxX = Math.Max(maxX, scout.WorldX!.Value);
                }

                Assert.True(maxX > 11.0, $"Expected scout to cross drained trench past X=11.0, got maxX={maxX:F2} (cur={scout.WorldX:F2})");
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }
}
