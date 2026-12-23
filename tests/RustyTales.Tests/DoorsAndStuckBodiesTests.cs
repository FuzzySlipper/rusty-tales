using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// Moving <c>place_mesh</c> doors and the bodies in their way (#12127): a door waits rather than close onto someone, a
/// lift carries whoever stands on it, and a body that is stuck inside geometry stays there, says so, and lets the game go on.
/// </summary>
public sealed class DoorsAndStuckBodiesTests
{
    private const string DropGate = """{ "id": "gate", "travel": [0, 0, 3], "duration_ms": 500, "starts_open": true }""";
    private const string SideGate = """{ "id": "gate", "travel": [0, 3, 0], "duration_ms": 500, "starts_open": true }""";
    private const string SnapGate = """{ "id": "gate", "travel": [0, 0, 3], "duration_ms": 0, "starts_open": true }""";

    [Theory]
    [InlineData(DropGate)]
    [InlineData(SideGate)]
    [InlineData(SnapGate)]
    public void Door_WaitsForTheBodyInItsWay_ThenCloses(string gate) => Play(gate, "[10.5, 5.5, 0]", (runner, area) =>
    {
        TacticalBody ogre = TacticsDomain.StateOf(runner.State.Domains).Areas[area.QualifiedId]["ogre"];
        Assert.True(PlaceMeshDomain.SetDoor(runner, area, "gate", "close", instant: false, []));
        runner.Execute("wait 2s", DeterministicRandom.Shared);

        PlaceDoorState door = Door(runner, area);
        Assert.False(door.TargetOpen);
        Assert.True(door.Progress > 0.0, "The door closed onto the ogre.");

        // It was the ogre that held it: once the doorway is clear, the door closes.
        ogre.SetWorldPose(15, 5.5, 0, 0);
        runner.Execute("wait 1s", DeterministicRandom.Shared);
        Assert.Equal(0.0, door.Progress);
    });

    [Fact]
    public void Door_WaitsForTheParty() => Play(DropGate, "[15, 5.5, 0]", (runner, area) =>
    {
        PlaceParty(runner, area, 10.5, 5.5);
        Assert.True(PlaceMeshDomain.SetDoor(runner, area, "gate", "close", instant: false, []));
        runner.Execute("wait 2s", DeterministicRandom.Shared);
        Assert.InRange(Door(runner, area).Progress, 0.01, 0.99);

        runner.Execute("goto 4 5.5", DeterministicRandom.Shared);
        runner.Execute("wait 1s", DeterministicRandom.Shared);
        Assert.InRange(ContinuousWorldDomain.StateOf(runner.State.Domains).X, 3.8, 4.2);
        Assert.Equal(0.0, Door(runner, area).Progress);
    });

    [Theory]
    [InlineData(1000, "")]
    [InlineData(1000, "hold turn_right")]
    [InlineData(0, "")]
    public void Lift_CarriesThePartyUpAndDown(int durationMs, string held) => Play(Lift(durationMs), "[15, 5.5, 0]", (runner, area) =>
    {
        PlaceParty(runner, area, 10.5, 5.5);
        if (held.Length > 0)
        {
            runner.Execute(held, DeterministicRandom.Shared);
        }

        Assert.True(PlaceMeshDomain.SetDoor(runner, area, "gate", "close", instant: false, []));
        runner.Execute("wait 2s", DeterministicRandom.Shared);
        Assert.Equal(0.0, Door(runner, area).Progress);
        Assert.InRange(ContinuousWorldDomain.StateOf(runner.State.Domains).Z, 1.95, 2.05);

        Assert.True(PlaceMeshDomain.SetDoor(runner, area, "gate", "open", instant: false, []));
        runner.Execute("wait 2s", DeterministicRandom.Shared);
        Assert.Equal(1.0, Door(runner, area).Progress);
        Assert.InRange(ContinuousWorldDomain.StateOf(runner.State.Domains).Z, -0.05, 0.05);
    }, lift: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Lift_CarriesACreature_WhoCanStillWalkOff(bool behavior) => Play(Lift(1000), "[10.5, 5.5, 0]", (runner, area) =>
    {
        TacticalBody ogre = TacticsDomain.StateOf(runner.State.Domains).Areas[area.QualifiedId]["ogre"];
        Assert.True(PlaceMeshDomain.SetDoor(runner, area, "gate", "close", instant: false, []));
        double highest = 0;
        List<PlayFact> facts = [];
        for (int step = 0; step < 40; step++)
        {
            facts.AddRange(runner.Execute("wait 50ms", DeterministicRandom.Shared));
            highest = Math.Max(highest, ogre.WorldZ!.Value);
        }

        Assert.DoesNotContain(facts, fact => fact is BodyBlockedFact);
        Assert.Equal(0.0, Door(runner, area).Progress);
        if (behavior)
        {
            Assert.True(highest > 0.1, "The lift left the ogre behind.");
            Assert.True(ogre.WorldX!.Value < 9.5, $"The ogre stayed at X={ogre.WorldX:F2}.");
        }
        else
        {
            Assert.InRange(ogre.WorldZ!.Value, 1.95, 2.05);
        }
    }, lift: true, behavior: behavior);

    [Fact]
    public void Lift_WaitsRatherThanPressItsRiderAgainstTheCeiling() => Play(Lift(1000), "[15, 5.5, 0]", (runner, area) =>
    {
        PlaceParty(runner, area, 10.5, 5.5);
        Assert.True(PlaceMeshDomain.SetDoor(runner, area, "gate", "close", instant: false, []));
        runner.Execute("wait 2s", DeterministicRandom.Shared);
        Assert.InRange(Door(runner, area).Progress, 0.01, 0.99);
        Assert.InRange(ContinuousWorldDomain.StateOf(runner.State.Domains).Z, 0.8, 1.2);

        runner.Execute("goto 4 5.5", DeterministicRandom.Shared);
        Assert.InRange(ContinuousWorldDomain.StateOf(runner.State.Domains).X, 3.8, 4.2);
    }, lift: true, ceiling: 3.0);

    [Fact]
    public void BodyInsideGeometry_StaysAndSaysWhyOnce_AndTheGameGoesOn() => Play(DropGate, "[10.5, 1.5, 0]", (runner, area) =>
    {
        TacticalBody ogre = TacticsDomain.StateOf(runner.State.Domains).Areas[area.QualifiedId]["ogre"];
        IReadOnlyList<PlayFact> facts = runner.Execute("wait 2s", DeterministicRandom.Shared);

        BodyBlockedFact blocked = Assert.Single(facts.OfType<BodyBlockedFact>());
        Assert.Equal("ogre", blocked.Body);
        Assert.Equal("stuck inside solid geometry", blocked.Reason);
        Assert.Equal((10.5, 1.5, 0.0), (ogre.WorldX!.Value, ogre.WorldY!.Value, ogre.WorldZ!.Value));

        // Out of the wall it walks again, toward the party it is after.
        ogre.SetWorldPose(15, 5.5, 0, 270);
        runner.Execute("wait 1s", DeterministicRandom.Shared);
        Assert.True(ogre.WorldX!.Value < 14.5, $"The ogre stayed at X={ogre.WorldX:F2}.");
    }, behavior: true);

    /// <summary>A lift that starts at the floor and closes upward to a height of 2.</summary>
    private static string Lift(int durationMs) =>
        $$"""{ "id": "gate", "travel": [0, 0, -2], "duration_ms": {{durationMs}}, "starts_open": true }""";

    private static PlaceDoorState Door(CampaignRunner runner, Definition area) =>
        PlaceMeshDomain.StateOf(runner.State.Domains).Area(area.QualifiedId).Doors["gate"];

    private static void PlaceParty(CampaignRunner runner, Definition area, double x, double y) =>
        ContinuousWorldDomain.StateOf(runner.State.Domains).Place(area, new WorldPose(new WorldPoint(area.QualifiedId, x, y, 0), 270));

    /// <summary>
    /// Plays a hall split at x 10 to 11 by a wall with a doorway at y 4 to 7, where the gate is. As a lift, the gate is
    /// a slab whose top is at height 2 when closed.
    /// </summary>
    private static void Play(string gate, string ogreAt, Action<CampaignRunner, Definition> play, bool lift = false, bool behavior = false, double ceiling = 6.0)
    {
        using TempModules scratch = new();
        Rules.WriteSmallRuleset(scratch);
        scratch.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }""");
        scratch.Write("rules/ogre.json", """{ "type": "character", "id": "ogre", "name": "Ogre", "vitals": { "tracks": { "hit_points": "10" } }, "stats": { "str": 8 }, "combat": { "xp": 20 } }""");
        scratch.Write("rules/bodies.json", """
            [
              { "type": "body", "id": "party_body", "name": "Party", "faction": "party", "step_ms": 250 },
              { "type": "body", "id": "ogre_body", "name": "Ogre", "faction": "monsters", "step_ms": 400, "move_speed": 3.0, "radius": 0.6, "height": 1.8 }
            ]
            """);
        scratch.Write("rules/ai.json", """
            {
              "type": "tactical_behavior", "id": "chaser", "name": "Chaser", "think_ms": 200, "sight": 30, "hearing": 30, "start": "chase",
              "states": { "chase": { "do": "chase", "to": [] } }
            }
            """);
        scratch.Module("art", "assets");
        string campDir = scratch.Module("hall", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        scratch.Write("hall/hero.json", """
            { "type": "character", "id": "hero", "name": "Ada",
              "vitals": { "tracks": { "hit_points": { "current": 12, "max": 12 } } },
              "stats": { "str": 12 },
              "progression": { "creation": "rules:c", "levels": [{ "class": "rules:warrior", "gain": 12 }], "experience": 0 } }
            """);
        scratch.Write("hall/area.json", $$"""
            {
              "type": "area", "id": "hall", "name": "Hall", "renderer": "place_mesh",
              "clock": { "mode": "real_time" },
              "continuous": { "bounds": { "min": [0, 0, -4], "max": [20, 11, 8] }, "eye_height": 1.5, "walk_speed": 5.0 },
              "place_mesh": {
                "materials": [{ "id": "stone", "color": "#888888" }],
                "parts": [
                  { "id": "room", "material": "stone", "boxes": [
                    { "min": [0, 0, -0.5], "max": [20, 11, 0] },
                    { "min": [10, 0, 0], "max": [11, 4, 6] },
                    { "min": [10, 7, 0], "max": [11, 11, 6] }
                  ] },
                  { "id": "ceiling", "material": "stone", "boxes": [
                    { "min": [0, 0, {{ceiling.ToString(System.Globalization.CultureInfo.InvariantCulture)}}], "max": [20, 11, 7] }
                  ] },
                  { "id": "gate_mesh", "material": "stone", "door": "gate", "boxes": [
                    {{(lift ? """{ "min": [10, 4, 1.5], "max": [11, 7, 2] }""" : """{ "min": [10.25, 4, 0], "max": [10.75, 7, 3] }""")}}
                  ] }
                ],
                "doors": [{{gate}}]
              },
              "entries": { "start": { "at": [2, 5], "pos": [2, 5.5, 0], "facing": "east", "yaw": 90 } }
            }
            """);
        scratch.Write("hall/tactics.json", $$"""
            {
              "type": "tactics", "id": "hall_tactics", "area": "hall",
              "factions": { "party": { "hostile_to": ["monsters"] }, "monsters": { "hostile_to": ["party"] } },
              "bodies": [
                { "id": "party", "body": "rules:party_body", "party": true },
                { "id": "ogre", "body": "rules:ogre_body", "pos": {{ogreAt}}, "yaw": 270, {{(behavior ? "\"behavior\": \"rules:chaser\"," : "")}} "members": [{ "character": "rules:ogre" }] }
              ]
            }
            """);
        scratch.Write("hall/campaign.json", """
            {
              "type": "campaign", "id": "hall", "name": "Hall", "clock": { "mode": "real_time", "step_ms": 50 },
              "start": { "area": "hall", "entry": "start" }, "party": { "min": 1, "max": 1 }, "starting_party": ["hero"]
            }
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = set.Rules!;
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42);
            CampaignRunner runner = new(rules, state) { SpatialBackend = new EngineSpatialBackend(engine.Spatial) };
            try
            {
                runner.Begin(DeterministicRandom.Shared);
                play(runner, state.Area);
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }
}
