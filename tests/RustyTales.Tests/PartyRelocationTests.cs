using RustyTales.Core.Campaigns;
using RustyTales.Core.Domains;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>Every way the party lands somewhere else goes through one routine, so each does the whole job (#12074).</summary>
public sealed class PartyRelocationTests
{
    private const string Meadow = """
        {
          "type": "area", "id": "arena", "name": "Meadow", "clock": { "mode": "real_time" },
          "continuous": { "bounds": { "min": [0, 0, 0], "max": [20, 20, 4] }, "eye_height": 1.5 },
          "entries": { "start": { "at": [2, 4], "pos": [2, 4, 0], "facing": "north", "yaw": 0 } }
        },
        {
          "type": "area", "id": "far_meadow", "name": "Far Meadow", "clock": { "mode": "real_time" },
          "continuous": { "bounds": { "min": [0, 0, 0], "max": [20, 20, 4] }, "eye_height": 1.5 },
          "entries": { "start": { "at": [2, 4], "pos": [2, 4, 0], "facing": "north", "yaw": 0 } }
        },
        { "type": "area", "id": "cellar", "name": "Cellar", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } }
        """;

    private const string Floors = """
        {
          "type": "area", "id": "arena", "name": "Upper Floor",
          "map": ["+--+--+--+--+", "|           |", "+--+--+--+--+"],
          "entries": { "start": { "at": [0, 0], "facing": "east" } },
          "cells": [ { "at": [1, 0], "pit": { "to_area": "lower", "to_at": [1, 0] } } ],
          "triggers": [ { "id": "plate", "at": [0, 0], "weight_triggered": true, "event": "pressed", "on_release": { "text": "Clack." } } ],
          "objects": [ { "id": "crate", "name": "Crate", "kind": "crate", "at": [2, 0], "movable": true } ]
        },
        { "type": "area", "id": "lower", "name": "Lower Floor", "map": ["+--+--+--+--+", "|           |", "+--+--+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } } },
        { "type": "event", "id": "pressed", "kind": "text", "text": "Click." }
        """;

    [Theory]
    [InlineData("arena")]
    [InlineData("far_meadow")]
    public void TeleportingToACell_InAContinuousArea_MovesThePose(string area)
    {
        using TempModules scratch = new();
        CampaignRunner runner = FailedHookTests.Start(scratch, $$"""command("blink", () => { op({ op: "apply", do: { op: "teleport_party", area: "camp:{{area}}", at: [12, 9], facing: "east" } }); });""", Meadow);

        runner.Execute("blink", DeterministicRandom.Shared);
        ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
        Assert.Equal((area, 12, 9, Facing.East), (runner.State.Area.Id, runner.State.X, runner.State.Y, runner.State.Facing));
        Assert.Equal((12.5, 9.5, 90.0), (pose.X, pose.Y, pose.Yaw));

        runner.Execute("turn 10", DeterministicRandom.Shared);
        Assert.Equal((12, 9), (runner.State.X, runner.State.Y));
    }

    [Fact]
    public void TeleportingToACell_FromAContinuousAreaToAGrid_LeavesThePoseBehind()
    {
        using TempModules scratch = new();
        CampaignRunner runner = FailedHookTests.Start(scratch, """command("blink", () => { op({ op: "apply", do: { op: "teleport_party", area: "camp:cellar", at: [1, 0] } }); });""", Meadow);

        runner.Execute("blink", DeterministicRandom.Shared);

        Assert.Equal(("cellar", 1, 0), (runner.State.Area.Id, runner.State.X, runner.State.Y));
        Assert.False(ContinuousWorldDomain.IsActive(runner.State));
    }

    [Theory]
    [InlineData("forward")]
    [InlineData("blink")]
    public void FallingOrTeleporting_TakesCarriedObjectsAlong_AndReleasesThePlateLeftBehind(string command)
    {
        using TempModules scratch = new();
        CampaignRunner runner = FailedHookTests.Start(scratch, """
            command("clutch", () => { op({ op: "attach_object", id: "crate" }); });
            command("blink", () => { op({ op: "apply", do: { op: "teleport_party", area: "camp:lower", at: [1, 0] } }); });
            """, Floors);
        runner.Execute("clutch", DeterministicRandom.Shared);

        IReadOnlyList<PlayFact> facts = runner.Execute(command, DeterministicRandom.Shared);

        Assert.Equal(("lower", 1, 0), (runner.State.Area.Id, runner.State.X, runner.State.Y));
        Assert.Contains(facts.OfType<TextFact>(), text => text.Text == "Clack.");
        Assert.Contains(runner.State.Features.DynamicObjects.Values, thing => thing.Id == "crate" && thing.AreaId == "camp:lower");
        Assert.Equal("camp:lower", Assert.Single(runner.State.Features.AttachedObjects).AreaId);
    }

    /// <summary>One crate has no room to come along, so it stays where it is and the other can't take its cell.</summary>
    [Theory]
    [InlineData("near", "far")]
    [InlineData("far", "near")]
    public void ACarriedObjectThatStays_BlocksTheOneBehindIt(string first, string second)
    {
        using TempModules scratch = new();
        CampaignRunner runner = FailedHookTests.Start(scratch, $$"""
            command("clutch", () => { op({ op: "attach_object", id: "{{first}}" }); op({ op: "attach_object", id: "{{second}}" }); });
            command("blink", () => { op({ op: "apply", do: { op: "teleport_party", at: [1, 0] } }); });
            """, """
            {
              "type": "area", "id": "arena", "name": "Row", "map": ["+--+--+--+--+", "|           |", "+--+--+--+--+"],
              "entries": { "start": { "at": [0, 0], "facing": "east" } },
              "objects": [
                { "id": "near", "name": "Near Crate", "kind": "crate", "at": [2, 0], "movable": true, "blocking": true },
                { "id": "far", "name": "Far Crate", "kind": "crate", "at": [3, 0], "movable": true, "blocking": true }
              ]
            }
            """);
        runner.Execute("clutch", DeterministicRandom.Shared);
        Assert.Equal(2, runner.State.Features.AttachedObjects.Count);

        runner.Execute("blink", DeterministicRandom.Shared);

        Assert.Equal(1, runner.State.X);
        Assert.Equal((2, 3), (runner.Board.Find(runner.State.Area, "near")!.X, runner.Board.Find(runner.State.Area, "far")!.X));
        Assert.Empty(runner.State.Features.AttachedObjects);
    }
}
