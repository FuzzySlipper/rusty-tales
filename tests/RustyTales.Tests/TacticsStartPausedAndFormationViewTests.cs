using System.Numerics;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk;

namespace RustyTales.Tests;

public sealed class TacticsStartPausedAndFormationViewTests
{
    [Fact]
    public void StartPausedRealTimeAreaHoldsClockUntilResumeAndReappliesOnAreaTransition()
    {
        using TempModules scratch = new();
        scratch.Module("pause-rules", "ruleset");
        scratch.Write("pause-rules/defs.json", """
        [
          { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
          { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
          { "type": "class", "id": "soldier", "name": "Soldier", "levels": [{ "xp": 0, "hp": "10" }] },
          { "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" },
          { "type": "combat", "id": "skirmish", "name": "Skirmish", "round_seconds": 6, "track": "hp", "budget": [{ "id": "action", "per_turn": 1 }], "initiative": "1d6", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "defeated": "self.hp <= 0" },
          { "type": "monster", "id": "guard", "name": "Guard", "tracks": { "hp": "10" }, "actions": [], "xp": 10 },
          { "type": "body", "id": "squad", "name": "Squad", "faction": "party", "step_ms": 200, "turn_ms": 100, "actions": [] },
          { "type": "body", "id": "sentry", "name": "Sentry", "faction": "foe", "step_ms": 200, "turn_ms": 100, "actions": [] }
        ]
        """);
        scratch.Module("pause-art", "assets");
        string campDir = scratch.Manifest("pause-camp", $$"""
        {
          "format": 1,
          "id": "pause-camp",
          "kind": "campaign",
          "version": "0.1.0",
          "title": "Pause Camp",
          "requires": [{{TempModules.Require("pause-rules", "*")}}, {{TempModules.Require("pause-art", "*")}}],
          "provenance": "Test fixture."
        }
        """);
        scratch.Write("pause-camp/defs.json", """
        [
          {
            "type": "npc",
            "id": "ada",
            "character": {
              "name": "Ada",
              "creation": "pause-rules:c",
              "levels": [{ "class": "pause-rules:soldier", "gain": 10 }],
              "experience": 0,
              "attributes": { "str": 10 },
              "tracks": { "hp": { "current": 10, "max": 10 } },
              "balances": {},
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "event",
            "id": "to_live",
            "kind": "teleport",
            "area": "live_hall",
            "entry": "in"
          },
          {
            "type": "event",
            "id": "to_paused",
            "kind": "teleport",
            "area": "paused_hall",
            "entry": "in"
          },
          {
            "type": "area",
            "id": "paused_hall",
            "name": "Paused Hall",
            "clock": { "mode": "real_time", "start_paused": true },
            "map": [
              "+--+--+--+--+--+",
              "|              |",
              "+--+--+--+--+--+"
            ],
            "entries": { "in": { "at": [0, 0], "facing": "east" } }
          },
          {
            "type": "tactics",
            "id": "paused_hall",
            "area": "paused_hall",
            "bodies": [
              { "id": "party", "body": "pause-rules:squad", "party": true },
              { "id": "patrol", "body": "pause-rules:sentry", "name": "Hall Sentry", "at": [3, 0], "facing": "east", "route": [[3, 0], [4, 0]], "members": [{ "id": "g1", "monster": "pause-rules:guard", "name": "Guard" }] }
            ]
          },
          {
            "type": "area",
            "id": "live_hall",
            "name": "Live Hall",
            "clock": { "mode": "real_time", "start_paused": false },
            "map": [
              "+--+--+--+",
              "|        |",
              "+--+--+--+"
            ],
            "entries": { "in": { "at": [0, 0], "facing": "east" } }
          },
          {
            "type": "campaign",
            "id": "main",
            "name": "Pause Camp",
            "start": { "area": "paused_hall", "entry": "in" },
            "party": { "min": 1, "max": 1 },
            "starting_party": ["ada"]
          }
        ]
        """);

        using (StringWriter schemaOut = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "area"], schemaOut, Rules.RepositoryRoot));
            Assert.Contains("start_paused (optional)", schemaOut.ToString(), StringComparison.Ordinal);
        }

        ModuleSet loaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.Empty(loaded.Diagnostics);
        var rules = loaded.Rules!;
        var campaign = rules.OfType(Core.Definitions.DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Entered paused_hall -> clock starts paused, Advance/wait does not move time or patrol.
        Assert.True(runner.Paused);
        Assert.Equal(0, runner.State.Clock.ElapsedMs);
        Assert.Empty(runner.Advance(600, DeterministicRandom.Shared));
        Assert.Equal(0, runner.State.Clock.ElapsedMs);
        var waitPaused = runner.Execute("wait 600ms", DeterministicRandom.Shared);
        Assert.Contains(waitPaused, f => f.Describe().Contains("clock is paused", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, runner.State.Clock.ElapsedMs);

        // Resuming lets time pass and the patrol steps along its route.
        runner.Execute("resume", DeterministicRandom.Shared);
        Assert.False(runner.Paused);
        var waitResumed = runner.Execute("wait 600ms", DeterministicRandom.Shared);
        Assert.Equal(600, runner.State.Clock.ElapsedMs);
        Assert.Contains(waitResumed, f => f.Describe().Contains("Hall Sentry steps from [3, 0] to [4, 0]", StringComparison.Ordinal));

        // Transitioning to live_hall keeps unpaused; returning to paused_hall re-applies start_paused.
        runner.RunEvent(rules.Find(Core.Definitions.DefinitionTypes.Event, "to_live", out _)!, DeterministicRandom.Shared);
        Assert.False(runner.Paused);
        runner.RunEvent(rules.Find(Core.Definitions.DefinitionTypes.Event, "to_paused", out _)!, DeterministicRandom.Shared);
        Assert.True(runner.Paused);
    }

    [Fact]
    public void FormationFirstPersonConfigValidatesAndComputesCameraRelativePoses()
    {
        using (StringWriter schemaOut = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "formation"], schemaOut, Rules.RepositoryRoot));
            Assert.Contains("first_person (optional)", schemaOut.ToString(), StringComparison.Ordinal);
            Assert.Contains("view_from (optional)", schemaOut.ToString(), StringComparison.Ordinal);
        }

        FormationFirstPerson defaultAhead = new(new BoardPoint(0, 0), null, 0.36f, 0.22f, 0.55f, 0f);
        FormationPosition frontLeft = new(-1, -1, "fl", [], false);
        FormationPosition frontCenter = new(0, -1, "fc", [], false);
        FormationPosition frontRight = new(1, -1, "fr", [], false);
        FormationPosition commander = new(0, 0, "cmd", ["commander"], true, true);
        FormationPosition rear = new(0, 1, "rear", [], false);

        Assert.True(defaultAhead.Includes(frontLeft));
        Assert.True(defaultAhead.Includes(frontCenter));
        Assert.True(defaultAhead.Includes(frontRight));
        Assert.False(defaultAhead.Includes(commander));
        Assert.False(defaultAhead.Includes(rear));

        // Facing North (yaw = 0 deg): forward is -Z, right is +X, figure yaw = PI.
        Vector3 eye = new(2.5f, 0.5f, 3.5f);
        FigurePose northLeft = FormationViewFigures.ComputePose(defaultAhead, frontLeft, eye, 0.0, 0.5f);
        Assert.InRange(northLeft.Ground.X, 2.5f - 0.22f - 1e-4f, 2.5f - 0.22f + 1e-4f);
        Assert.InRange(northLeft.Ground.Y, -1e-4f, 1e-4f);
        Assert.InRange(northLeft.Ground.Z, 3.5f - 0.36f - 1e-4f, 3.5f - 0.36f + 1e-4f);
        Assert.InRange(northLeft.Yaw, MathF.PI - 1e-4f, MathF.PI + 1e-4f);
        Assert.Equal(0.55f, northLeft.Scale);

        // Facing East (yaw = 90 deg): forward is +X, right is +Z, figure yaw = PI/2.
        FigurePose eastRight = FormationViewFigures.ComputePose(defaultAhead, frontRight, eye, 90.0, 0.5f);
        Assert.InRange(eastRight.Ground.X, 2.5f + 0.36f - 1e-4f, 2.5f + 0.36f + 1e-4f);
        Assert.InRange(eastRight.Ground.Z, 3.5f + 0.22f - 1e-4f, 3.5f + 0.22f + 1e-4f);
        Assert.InRange(eastRight.Yaw, (MathF.PI * 0.5f) - 1e-4f, (MathF.PI * 0.5f) + 1e-4f);

        // Validation catches bad distance/scale/positions.
        using TempModules scratch = new();
        scratch.Module("bad-fp", "ruleset");
        scratch.Write("bad-fp/formation.json", """
        [
          {
            "type": "formation",
            "id": "bad",
            "name": "Bad",
            "positions": [{ "at": [0, -1] }, { "at": [0, 0] }],
            "first_person": { "distance": 0, "scale": -1, "positions": [[9, 9]] }
          }
        ]
        """);
        ModuleSet bad = ModuleLoader.Load(Path.Combine(scratch.Root, "bad-fp"), [scratch.Root]);
        Assert.Contains(bad.Diagnostics, d => d.JsonPath == "$[0].first_person.distance");
        Assert.Contains(bad.Diagnostics, d => d.JsonPath == "$[0].first_person.scale");
        Assert.Contains(bad.Diagnostics, d => d.JsonPath == "$[0].first_person.positions[0]");
    }
}
