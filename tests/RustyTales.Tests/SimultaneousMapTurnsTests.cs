using System.Text;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// Simultaneous turns on the map (#12110): the clock holds while each of the party is given an order, then everyone
/// acts over one round, as long as the combat says (three seconds in the fixture's own rules). Ann and Bo stand before an ogre. Every hit takes ten of someone's ten health; a jab
/// lands after 300 ms, a blow (all the ogre has) after 500 ms, a hammer after 800 ms.
/// </summary>
public sealed class SimultaneousMapTurnsTests
{
    private const string Ann = "sm-camp.ann", Bo = "sm-camp.bo", Ogre = "sm-camp.room.ogre";

    /// <summary>Case 10 of the character-model walkthroughs on the map, in rules of hit points and in rules where a condition takes people out.</summary>
    [Theory]
    [InlineData("classic", "ogre", "hit_points", "real_time", false)]
    [InlineData("classic", "ogre", "hit_points", "stepped", true)]
    [InlineData("fate-condensed", "thug", "physical_stress", "real_time", true)]
    [InlineData("fate-condensed", "thug", "physical_stress", "stepped", false)]
    public void TwoEquallyFastKillingBlowsBothLandInOneRound(string ruleset, string body, string track, string clock, bool save)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, clock, ruleset: ruleset, body: body, track: track);
        Do(runner, "pacing simultaneous");
        long began = runner.State.Clock.ElapsedMs;
        Do(runner, "act blow bo");
        Assert.Equal(began, runner.State.Clock.ElapsedMs);
        runner = save ? Reload(set, runner) : runner;
        IReadOnlyList<PlayFact> facts = Do(runner, "pass");
        Assert.Equal(began + Round(runner), runner.State.Clock.ElapsedMs);
        Assert.Equal(2, facts.OfType<BodyHitFact>().Count());
        Assert.True(Down(runner, Ogre));
        Assert.Single(runner.State.Party, who => Down(runner, who.Id));
        Assert.False(runner.State.Ended);
    }

    [Theory]
    [InlineData("real_time", false)]
    [InlineData("real_time", true)]
    [InlineData("stepped", true)]
    public void AFasterBlowStopsASlowerOne(string clock, bool save)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, clock);
        Do(runner, "pacing simultaneous");
        Do(runner, "act jab ann");
        runner = save ? Reload(set, runner) : runner;
        IReadOnlyList<PlayFact> facts = Do(runner, "pass bo");
        Assert.Single(facts.OfType<BodyHitFact>());
        Assert.True(Down(runner, Ogre));
        Assert.DoesNotContain(runner.State.Party, who => Down(runner, who.Id));
    }

    /// <summary>When the last of the party and their foe kill each other, both deaths are there before the game is lost.</summary>
    [Fact]
    public void ThePartyIsLostOnlyOnceBothHaveFallen()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch, party: "\"ann\"");
        Do(runner, "pacing simultaneous");
        IReadOnlyList<PlayFact> facts = Do(runner, "act blow");
        Assert.Equal(2, facts.OfType<BodyHitFact>().Count());
        Assert.True(Down(runner, Ogre));
        Assert.True(runner.State.Ended);
        Assert.Equal(3_000, runner.State.Clock.ElapsedMs);
    }

    /// <summary>However the party falls, the round it falls in passes whole, once, and nobody acts in the rest of it.</summary>
    [Theory]
    [InlineData("poison", 499, false)]
    [InlineData("broken", 500, false)]
    [InlineData("broken", 500, true)]
    public void ARoundThePartyFallsInPassesWhole(string timer, int at, bool save)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, party: "\"ann\"");
        Do(runner, $"arm {timer} {at}");
        IReadOnlyList<PlayFact> facts;
        if (timer == "poison")
        {
            facts = Do(runner, "act blow");
            Assert.Empty(facts.OfType<BodyHitFact>());
        }
        else
        {
            Assert.ThrowsAny<Exception>(() => Do(runner, "act blow"));
            Assert.Equal((500, false), (runner.State.Clock.ElapsedMs, runner.State.Ended));
            runner = save ? Reload(set, runner) : runner;
            runner.State.Variables["divisor"] = Kernel.Expressions.Value.Of(1);
            facts = Do(runner, "wait 5s");
        }

        Assert.Single(facts.OfType<EndedFact>());
        Assert.Equal(3_000, runner.State.Clock.ElapsedMs);
    }

    /// <summary>The combat's own turns and round length hold on the map: nobody has to ask for them, and the actions' lengths don't matter.</summary>
    [Theory]
    [InlineData("real_time", 3)]
    [InlineData("stepped", 3)]
    [InlineData("real_time", 1)]
    public void TheCombatSaysHowFightsOnTheMapAreTaken(string clock, int seconds)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, clock, foeAct: "brace", seconds: seconds);
        Do(runner, "wait 1s");
        Assert.Equal(0, runner.State.Clock.ElapsedMs);
        runner = Reload(set, runner);
        Do(runner, "act brace ann");
        Assert.Equal(0, runner.State.Clock.ElapsedMs);
        Do(runner, "act brace bo");
        Assert.Equal(seconds * 1_000, runner.State.Clock.ElapsedMs);

        // Someone who would rather not may say so, and that is kept.
        Do(runner, "pacing real_time");
        runner = Reload(set, runner);
        Do(runner, "wait 1s");
        Assert.Equal((seconds + 1) * 1_000, runner.State.Clock.ElapsedMs);
        Do(runner, "pacing toggle");
        Do(runner, "wait 1s");
        Assert.Equal((seconds + 1) * 1_000, runner.State.Clock.ElapsedMs);
    }

    /// <summary>Until a foe notices the party, time runs as the area has it; and it does again once none is after it.</summary>
    [Fact]
    public void ARoundBeginsOnceAFoeNoticesTheParty()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch, foeAt: 3, foeAct: "brace", sight: 2);
        Do(runner, "wait 1s");
        Assert.Equal(1_000, runner.State.Clock.ElapsedMs);
        Do(runner, "forward");
        Do(runner, "wait 1s");
        Assert.InRange(runner.State.Clock.ElapsedMs, 1_001, 1_999);
        Assert.Contains(Do(runner, "pacing status").OfType<TacticsPacingFact>(), fact => fact is { Simultaneous: true, Phase: "orders", Round: 1 });
    }

    /// <summary>The same orders given in any order, straight through or saved after each, end in the same state to the last roll.</summary>
    [Fact]
    public void NeitherTheOrderOfOrdersNorASaveChangesTheResult()
    {
        string expected = Run(["act flail ann", "act flail bo"], save: false);
        Assert.Equal(expected, Run(["act flail bo", "act flail ann"], save: false));
        Assert.Equal(expected, Run(["act flail bo", "act flail ann"], save: true));

        static string Run(string[] orders, bool save)
        {
            using TempModules scratch = new();
            (ModuleSet set, CampaignRunner runner) = Start(scratch, foeAct: "flail");
            Do(runner, "pacing simultaneous");
            for (int round = 0; round < 2; round++)
            {
                foreach (string order in orders)
                {
                    Do(runner, order);
                    runner = save ? Reload(set, runner) : runner;
                }

                Do(runner, "end-move");
            }

            return SaveFile.ToJson(runner.State, set);
        }
    }

    /// <summary>Poison that kills Ann the moment her blow lands comes after the blow, and only once; a moment earlier it stops her.</summary>
    [Theory]
    [InlineData(500, true, false)]
    [InlineData(500, true, true)]
    [InlineData(499, false, false)]
    [InlineData(499, false, true)]
    public void WhatIsDueAtTheMomentOrdersLandComesAfterThem(int poisonAt, bool lands, bool save)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        Do(runner, $"arm poison {poisonAt}");
        Do(runner, "pacing simultaneous");
        Do(runner, "act blow ann");
        runner = save ? Reload(set, runner) : runner;
        IReadOnlyList<PlayFact> facts = Do(runner, "pass");
        Assert.Equal(lands, Down(runner, Ogre));
        Assert.Equal(lands, facts.OfType<BodyHitFact>().Any(hit => hit.ByActor == Ann));
        Assert.Contains(facts.OfType<BodyHitFact>(), hit => hit.ByActor == Ogre);
        Assert.True(Down(runner, Ann));
        Assert.Equal(1, runner.State.Variables["poisoned"].Number);
    }

    /// <summary>The clock fails right after both blows have landed: the round goes on from there to its end, and neither lands again.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFailureAtTheMomentOrdersLandedLeavesThemLanded(bool save)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        Do(runner, "arm broken 500");
        Do(runner, "pacing simultaneous");
        long began = runner.State.Clock.ElapsedMs;
        Do(runner, "act blow bo");
        Assert.ThrowsAny<Exception>(() => Do(runner, "pass"));
        Assert.Equal(began + 500, runner.State.Clock.ElapsedMs);
        Assert.True(Down(runner, Ogre));
        runner = save ? Reload(set, runner) : runner;
        runner.State.Variables["divisor"] = Kernel.Expressions.Value.Of(1);
        IReadOnlyList<PlayFact> facts = Do(runner, "wait 2500ms");
        Assert.Empty(facts.OfType<BodyHitFact>());
        Assert.Equal(began + Round(runner), runner.State.Clock.ElapsedMs);
        Assert.Single(runner.State.Party, who => Down(runner, who.Id));
    }

    /// <summary>A jab fells the ogre before the hammer comes down: with a fallback the hammer's bearer does that instead, and is told so.</summary>
    [Fact]
    public void AnOrderThatHasBecomeImpossibleIsLostOrGivesWayToItsFallback()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        Do(runner, "pacing simultaneous");
        Do(runner, "act jab ann");
        IReadOnlyList<PlayFact> facts = Do(runner, "act hammer bo at ogre --else brace");
        RoundOrderFact lost = Assert.Single(facts.OfType<RoundOrderFact>(), order => order.State == "lost");
        Assert.Equal((Bo, "Hammer"), (lost.ActorId, lost.Order));
        Assert.Contains("so Brace", lost.Reason, StringComparison.Ordinal);
        Assert.Contains(facts.OfType<ActionPhaseFact>(), phase => phase.Actor == Bo && phase.Action == "sm-camp:brace");
    }

    /// <summary>A hammer meant for the ogre by name isn't brought down on the troll beside it. One aimed at nobody in particular is.</summary>
    [Theory]
    [InlineData(" at ogre", true)]
    [InlineData("", false)]
    public void AnOrderAtSomeoneByNameStrikesNoOneElse(string at, bool lost)
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch, foeAct: "brace", second: true);
        Do(runner, "act jab ann at ogre");
        IReadOnlyList<PlayFact> facts = Do(runner, $"act hammer bo{at}");
        Assert.True(Down(runner, Ogre));
        Assert.Equal(!lost, Down(runner, "sm-camp.room.troll"));
        Assert.Equal(lost ? 1 : 2, facts.OfType<BodyHitFact>().Count());
        Assert.Equal(lost ? ["its target is gone"] : [], facts.OfType<RoundOrderFact>().Where(order => order.State == "lost").Select(order => order.Reason));
    }

    /// <summary>
    /// The hammer takes longer than the round, and its target falls in the first. Whatever is chosen for the next round, or
    /// even in real time, it is lost when it comes down, and hits nobody else. A newer order goes before its fallback.
    /// </summary>
    [Theory]
    [InlineData("", "pass all", false, "", 0)]
    [InlineData("", "pass all", true, "", 0)]
    [InlineData("", "pacing real_time", false, "", 0)]
    [InlineData(" --else brace", "pass all", false, ", so Brace", 1)]
    [InlineData(" --else brace", "pass all", true, ", so Brace", 1)]
    [InlineData(" --else brace", "act brace bo", false, "", 1)]
    [InlineData(" --else brace", "pacing real_time", false, "", 0)]
    public void AnOrderLongerThanItsRoundStillStrikesNoOneElse(string fallback, string next, bool save, string instead, int braces)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, foeAct: "brace", second: true, seconds: 1, hammer: 1200);
        Do(runner, "act jab ann at ogre");
        List<PlayFact> facts = [.. Do(runner, $"act hammer bo at ogre{fallback}")];
        Assert.True(Down(runner, Ogre));
        Assert.Equal(1_000, runner.State.Clock.ElapsedMs);
        Assert.DoesNotContain(facts.OfType<RoundOrderFact>(), order => order.State == "lost");
        runner = save ? Reload(set, runner) : runner;
        facts = [];
        foreach (string command in next.StartsWith("pacing", StringComparison.Ordinal) ? new[] { next, "wait 1s" } : ["end-move", next, "pass all"])
        {
            facts.AddRange(runner.State.Clock.ElapsedMs < 2_000 ? Do(runner, command) : []);
        }

        Assert.Equal(2_000, runner.State.Clock.ElapsedMs);
        Assert.Empty(facts.OfType<BodyHitFact>());
        Assert.False(Down(runner, "sm-camp.room.troll"));
        Assert.Equal([$"its target is gone{instead}"], facts.OfType<RoundOrderFact>().Where(order => order.State == "lost").Select(order => order.Reason));
        Assert.Equal(braces, facts.OfType<ActionPhaseFact>().Count(phase => phase.Actor == Bo && phase.Action == "sm-camp:brace" && phase.Phase == "windup"));
    }

    [Theory]
    [InlineData("real_time")]
    [InlineData("stepped")]
    public void OrdersCanBeTakenBackAndThePartyMovesAfterTheRound(string clock)
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch, clock, foeAct: "brace");
        Do(runner, "pacing simultaneous");
        long began = runner.State.Clock.ElapsedMs;
        Assert.Contains(Do(runner, "back"), fact => fact is RefusedFact);
        Do(runner, "act blow ann");
        Do(runner, "take-back");
        Assert.Contains(Do(runner, "take-back"), fact => fact is RefusedFact);
        Do(runner, "act brace bo");
        Assert.Equal(began, runner.State.Clock.ElapsedMs);
        IReadOnlyList<PlayFact> facts = Do(runner, "act brace ann");
        Assert.Empty(facts.OfType<BodyHitFact>());
        Assert.Equal(began + Round(runner), runner.State.Clock.ElapsedMs);
        Assert.Contains(Do(runner, "act brace ann"), fact => fact is RefusedFact);
        Do(runner, "turn left");
        Do(runner, "forward");
        Assert.Equal((0, 0), (runner.State.X, runner.State.Y));
        Assert.Equal(began + Round(runner), runner.State.Clock.ElapsedMs);
        Do(runner, "end-move");
        Do(runner, "wait 1s");
        Assert.Equal(began + Round(runner), runner.State.Clock.ElapsedMs);
        Do(runner, "pass all");
        Assert.Equal(began + (2 * Round(runner)), runner.State.Clock.ElapsedMs);
        Do(runner, "pacing real_time");
        Do(runner, "wait 1s");
        Assert.True(runner.State.Clock.ElapsedMs > began + (2 * Round(runner)));
    }

    /// <summary>A foe that has to turn or come closer first still acts in the round, once it can.</summary>
    [Fact]
    public void AFoeComesCloserAndActsInTheSameRound()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch, foeAt: 2);
        Do(runner, "pacing simultaneous");
        IReadOnlyList<PlayFact> facts = Do(runner, "pass all");
        Assert.Contains(facts, fact => fact is BodyMotionFact { Body: Ogre });
        Assert.Contains(facts.OfType<BodyHitFact>(), hit => hit.ByActor == Ogre);
    }

    /// <summary>Turns taken one by one hold a stepped area's clock as they do a real-time one's.</summary>
    [Fact]
    public void TurnsOneByOneHoldASteppedClock()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch, "stepped", foeAct: "brace");
        Do(runner, "pacing turn");
        Do(runner, "act brace ann");
        Do(runner, "act brace bo");
        Do(runner, "end-move");
        Assert.True(runner.State.Clock.ElapsedMs is > 0 and < 10_000);
    }

    [Fact]
    public void InAContinuousAreaBothBlowsLandToo()
    {
        using TempModules scratch = new();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            EngineSpatialBackend spatial = new(engine.Spatial);
            (ModuleSet set, CampaignRunner runner) = Start(scratch, spatial: spatial);
            Do(runner, "pacing simultaneous");
            long began = runner.State.Clock.ElapsedMs;
            Do(runner, "act blow bo");
            runner = Reload(set, runner, spatial);
            IReadOnlyList<PlayFact> facts = Do(runner, "pass");
            Assert.Equal(began + Round(runner), runner.State.Clock.ElapsedMs);
            Assert.Equal(2, facts.OfType<BodyHitFact>().Count());
            Assert.True(Down(runner, Ogre));
            Assert.Single(runner.State.Party, who => Down(runner, who.Id));
        });
    }

    private static IReadOnlyList<PlayFact> Do(CampaignRunner runner, string command) => runner.Execute(command, DeterministicRandom.Shared);

    private static long Round(CampaignRunner runner) => (long)Core.Combat.DefeatedRule.RoundMs(runner.Rules)!.Value;

    private static bool Down(CampaignRunner runner, string id) =>
        Core.Combat.DefeatedRule.Holds(runner.Rules, runner.State.Characters.AllCharacters.Find(id) ?? throw new InvalidOperationException($"no {id}"));

    private static CampaignRunner Reload(ModuleSet set, CampaignRunner runner, ISpatialBackend? spatial = null)
    {
        List<ModuleDiagnostic> problems = [];
        CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "game.json", set, problems);
        Assert.True(state is not null && problems.Count == 0, string.Join(Environment.NewLine, problems));
        return new CampaignRunner(set.Rules!, state!) { SpatialBackend = spatial };
    }

    private static (ModuleSet Set, CampaignRunner Runner) Start(
        TempModules scratch,
        string clock = "real_time",
        string ruleset = "sm-rules",
        string body = "",
        string track = "hp",
        string party = "\"ann\", \"bo\"",
        string foeAct = "blow",
        int foeAt = 1,
        int sight = 9,
        int seconds = 3,
        bool second = false,
        int hammer = 800,
        ISpatialBackend? spatial = null)
    {
        bool own = ruleset == "sm-rules";
        if (own)
        {
            scratch.Module(ruleset, "ruleset");
            scratch.Write($"{ruleset}/rules.json", $$"""
                [
                  { "type": "track", "id": "hp", "name": "Health", "min": "0", "max": "10" },
                  { "type": "combat", "id": "fight", "name": "Fight", "round_seconds": {{seconds}}, "track": "hp", "defeated": "self.hp <= 0", "dead": "never", "turns": "simultaneous", "budget": [{ "id": "action", "per_turn": 1 }] }
                ]
                """);
        }
        else
        {
            ServicesTests.CopyWithCoin(scratch, ruleset);
        }

        scratch.Module("sm-art", "assets");
        string campaignPath = scratch.Module("sm-camp", "campaign", requires: TempModules.Require(ruleset, "^0.1.0") + ", " + TempModules.Require("sm-art", "^0.1.0"));
        scratch.Manifest("sm-camp", $$"""
            { "format": 1, "id": "sm-camp", "kind": "campaign", "version": "0.1.0", "title": "At once",
              "requires": [{ "id": "{{ruleset}}", "version": "^0.1.0" }, { "id": "sm-art", "version": "^0.1.0" }],
              "provenance": "Test.", "scripts": { "files": ["scripts/timers.ts"] } }
            """);
        scratch.Write("sm-camp/scripts/out/timers.js", """
            command("arm", (words) => { after(Number(words[2]), words[1]); });
            timer("poison", () => op({ op: "run_event", event: "sm-camp:poison" }));
            timer("broken", () => op({ op: "run_event", event: "sm-camp:broken" }));
            """);
        string vitals = own
            ? """ "vitals": { "tracks": { "hp": { "current": 10 } } }"""
            : $$""" "extends": "{{ruleset}}:{{body}}" """;
        string Attack(string id, string windup, string amount) => $$"""
            { "type": "timed_action", "id": "{{id}}", "name": "{{char.ToUpperInvariant(id[0]) + id[1..]}}", "windup_ms": "{{windup}}", "recovery_ms": "100",
              "target": { "shape": "line", "range": 1 }, "hit": [{{(ruleset == "fate-condensed" ? """{ "op": "apply_condition", "condition": "fate-condensed:taken_out" }""" : $$"""{ "op": "damage", "track": "{{ruleset}}:{{track}}", "amount": "{{amount}}" }""")}}] },
            """;
        scratch.Write("sm-camp/camp.json", $$"""
            [
              {{Attack("jab", "300", "500")}} {{Attack("blow", "500", "500")}} {{Attack("hammer", $"{hammer}", "500")}} {{Attack("flail", "400", "1d3")}}
              { "type": "timed_action", "id": "brace", "name": "Brace", "windup_ms": "100", "recovery_ms": "0" },
              { "type": "body", "id": "hero_body", "name": "Heroes", "faction": "party", "step_ms": 300, "turn_ms": 100, "actions": ["jab", "blow", "hammer", "flail", "brace"] },
              { "type": "body", "id": "person", "name": "Person", "faction": "brutes", "step_ms": 300, "turn_ms": 100, "actions": ["blow", "flail", "brace"] },
              { "type": "tactical_behavior", "id": "fight", "name": "Fight", "sight": {{sight}}, "view": "around", "start": "fight", "states": { "fight": { "do": "chase", "act": "{{foeAct}}" } } },
              { "type": "character", "id": "ann", "name": "Ann", {{vitals}} },
              { "type": "character", "id": "bo", "name": "Bo", {{vitals}} },
              { "type": "variable", "id": "divisor", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "poisoned", "value_type": "number", "initial": "0" },
              {
                "type": "event", "id": "poison", "kind": "effect", "member": 1,
                "operations": [{ "op": "damage", "track": "{{ruleset}}:{{track}}", "amount": "500" }, { "op": "set_variable", "variable": "poisoned", "value": "campaign.var.poisoned + 1" }]
              },
              { "type": "event", "id": "broken", "kind": "effect", "member": 1, "operations": [{ "op": "damage", "track": "{{ruleset}}:{{track}}", "amount": "0 / campaign.var.divisor" }] },
              {
                "type": "area", "id": "room", "name": "Room", "clock": { "mode": "{{clock}}" },
                {{(spatial is null
                    ? """ "map": ["+--+--+--+--+", "|           |", "+  +  +  +  +", "|           |", "+--+--+--+--+"],"""
                    : """ "continuous": { "bounds": { "min": [0, 0, -2], "max": [20, 10, 8] }, "eye_height": 1.5, "geometry": { "floor_z": 0.0 } },""")}}
                "characters": [{ "id": "ogre", "name": "Ogre", "position": { "at": [{{foeAt}}, 1], "facing": "west" }, {{vitals}}, "behavior": { "body": "person", "tactics": "fight" } }{{(second ? $$""", { "id": "troll", "name": "Troll", "position": { "at": [{{foeAt}}, 1], "facing": "west" }, {{vitals}}, "behavior": { "body": "person", "tactics": "fight" } }""" : "")}}],
                "entries": { "start": { "at": [0, 1], "facing": "east" } }
              },
              {
                "type": "tactics", "id": "room_tactics", "area": "room",
                "factions": { "party": { "hostile_to": ["brutes"] }, "brutes": { "hostile_to": ["party"] } },
                "bodies": [{ "id": "party", "body": "hero_body", "party": true }]
              },
              {
                "type": "campaign", "id": "camp", "name": "At once", "clock": { "mode": "{{clock}}", "step_ms": 50 },
                "start": { "area": "room", "entry": "start" }, "party": { "min": 1, "max": 3 }, "inventory": { "shared": false }, "starting_party": [{{party}}]
              }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(campaignPath, [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics));
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 3)) { SpatialBackend = spatial };
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }
}
