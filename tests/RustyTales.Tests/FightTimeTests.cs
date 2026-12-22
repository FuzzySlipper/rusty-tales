using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// A separate-screen fight runs on the central clock (#12105): choosing costs nothing, a round takes exactly
/// <c>round_seconds</c>, and what falls due meanwhile happens. Three heroes meet four rats on a 500 ms clock
/// with six-second rounds.
/// </summary>
public sealed class FightTimeTests
{
    private const long Round = 6_000;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARoundTakesExactlyItsSecondsHoweverManyFightersThereAre(bool saveEveryTurn)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        StartFight(runner);
        Assert.Equal(0, runner.State.Time.GameMs);

        // Looking, planning and being refused take no time.
        for (int look = 0; look < 5; look++)
        {
            CombatDecision decision = Decision(runner);
            Assert.False(runner.Fights.SubmitCombat(new CombatCommand.UseAction(decision.ActorId, "no-such-action", []), DeterministicRandom.Shared).Accepted);
        }

        Assert.Empty(runner.Advance(60_000, DeterministicRandom.Shared));
        Assert.Equal(0, runner.State.Time.GameMs);

        List<long> times = [];
        for (int turn = 0; turn < 6; turn++)
        {
            EndTurn(runner);
            times.Add(runner.State.Time.GameMs);
            if (saveEveryTurn)
            {
                runner = Reload(set, runner);
            }
        }

        // Each of the seven turns takes a seventh; the four rats come after the three heroes.
        Assert.Equal([857, 1_714, Round, Round + 857, Round + 1_714, 2 * Round], times);
        Assert.Equal(2 * Round, runner.State.Clock.PresentMs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARoundIsNoShorterWhenAFighterDropsOut(bool save)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        StartFight(runner);
        Use(runner, "Smite", TestFighters.At(runner, 2, 1));
        Assert.Equal(1_000, runner.State.Time.GameMs);
        if (save)
        {
            runner = Reload(set, runner);
        }

        Use(runner, "Smite", TestFighters.At(runner, 2, 2));
        EndTurn(runner);
        Assert.Equal(Round, runner.State.Time.GameMs);
    }

    [Fact]
    public void RoundsUnderTimeStopTakeNoTime()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        StartFight(runner);
        Use(runner, "Halt", TestFighters.At(runner, 1, 1));
        long stopped = runner.State.Time.GameMs;
        EndTurn(runner);
        Assert.Equal(stopped, runner.State.Time.GameMs);
        while (runner.Fights.ObserveCombat(DeterministicRandom.Shared)!.Round < 4)
        {
            EndTurn(runner);
        }

        Assert.Equal(0, runner.State.Time.GameMs % Round);
        Assert.True(runner.State.Time.GameMs < 3 * Round, $"{runner.State.Time.GameMs} ms after three rounds, some of them stopped.");
    }

    /// <summary>The second hero falls to a timer that goes off as the first one's turn plays out, so the third acts next.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhatHappensAsATurnPlaysOutChangesWhoActsNextAndLasts(bool save)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        runner.Execute("arm poison 500", DeterministicRandom.Shared);
        StartFight(runner);
        EndTurn(runner);
        if (save)
        {
            runner = Reload(set, runner);
        }

        Assert.Equal(TestFighters.At(runner, 1, 3), Decision(runner).ActorId);
        Assert.Equal(857, runner.State.Time.GameMs);
        EndTurn(runner);
        Assert.Equal(Round, runner.State.Time.GameMs);
        WinWith(runner, "Smite All");
        Assert.Equal(0, runner.State.Party[1].Tracks["hp"].Current);
    }

    /// <summary>When something due fails, the turn stands, the clock stays at that moment and only the rest is still to play.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFailureWhileATurnPlaysOutIsRetriedWithoutTakingTheTurnAgain(bool save)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        runner.Execute("arm broken 500", DeterministicRandom.Shared);
        StartFight(runner);
        Assert.Throws<RuleFailure>(() => Use(runner, "Nick", TestFighters.At(runner, 2, 1)));
        Assert.Equal(500, runner.State.Time.GameMs);
        if (save)
        {
            runner = Reload(set, runner);
        }

        Assert.True(runner.Fights.WaitsForClock);
        CampaignCombatCommandResult early = runner.Fights.SubmitCombat(new CombatCommand.EndTurn(TestFighters.At(runner, 1, 2)), DeterministicRandom.Shared);
        Assert.False(early.Accepted);
        Assert.Contains("combat continue", early.Reason, StringComparison.Ordinal);

        runner.State.Variables["divisor"] = Value.Of(1);
        CampaignCombatCommandResult resumed = runner.Fights.ResumeCombat(DeterministicRandom.Shared);
        Assert.True(resumed.Accepted, resumed.Reason);
        Assert.Equal(TestFighters.At(runner, 1, 2), Decision(runner).ActorId);
        Assert.Equal(857, runner.State.Time.GameMs);
        Assert.Equal(9, resumed.Observation.Combatants.Single(member => member.Id == TestFighters.At(runner, 2, 1)).Tracks["hp"]);
        Assert.False(runner.Fights.ResumeCombat(DeterministicRandom.Shared).Accepted);
    }

    /// <summary>
    /// A group's wake that fails stops a turn's time where it is (#12118). Once it is retried, the fight goes on
    /// by itself and everything ends as if nothing had failed: in the middle of a turn, at its last moment,
    /// inside a jump that a timer made meanwhile, and before or during a fight that a timer began.
    /// </summary>
    [Theory]
    [InlineData("smite", 500, 500)]
    [InlineData("smite", 1000, 1000)]
    [InlineData("smite nap 200", 500, 500)]
    [InlineData("smite nap 200", 9000, 9000)]
    [InlineData("wait 3s", 2000, 2000)]
    [InlineData("wait 3s", 3000, 3000)]
    [InlineData("wait 3s", 3500, 3500)]
    [InlineData("wait 3s nap 1000", 1500, 1500)]
    [InlineData("rush", 2000, 2000)]
    [InlineData("rush", 3500, 3500)]
    public void AFailedWakeStopsAFightAndARetryEndsAsIfItHadNotFailed(string play, long wakeAt, long stoppedAt)
    {
        string whole = Run(broken: false, save: false);
        Assert.Equal(whole, Run(broken: true, save: false));
        Assert.Equal(whole, Run(broken: true, save: true));

        string Run(bool broken, bool save)
        {
            using TempModules scratch = new();
            string[] words = play.Split(' ');
            bool typed = words[0] == "smite";
            (ModuleSet set, CampaignRunner runner) = Start(scratch, control: typed ? "manual" : "automatic");
            runner.State.Variables["divisor"] = Value.Of(broken ? 0 : 1);
            runner.Execute($"watch {wakeAt}", DeterministicRandom.Shared);
            if (words.Contains("nap"))
            {
                runner.Execute($"arm nap {words[^1]}", DeterministicRandom.Shared);
            }

            if (typed)
            {
                StartFight(runner);
                Use(runner, "Smite", TestFighters.At(runner, 2, 1));
            }
            else
            {
                runner.Execute("arm ambush 1000", DeterministicRandom.Shared);
                runner.Execute(play.StartsWith("wait", StringComparison.Ordinal) ? "wait 3s" : "rush", DeterministicRandom.Shared);
            }

            Assert.True(broken == runner.TimeStopped, string.Join(" ", runner.Execute("simulation", DeterministicRandom.Shared).OfType<TextFact>().Select(fact => fact.Text)));
            if (broken)
            {
                Assert.Equal(stoppedAt, runner.State.Time.GameMs);
                if (typed)
                {
                    CampaignCombatCommandResult early = runner.Fights.ResumeCombat(DeterministicRandom.Shared);
                    Assert.False(early.Accepted);
                    Assert.Contains("simulation retry", early.Reason, StringComparison.Ordinal);
                }

                // A retry that fails again changes nothing.
                runner.Execute("simulation retry", DeterministicRandom.Shared);
                Assert.True(runner.TimeStopped);
                Assert.Equal(stoppedAt, runner.State.Time.GameMs);
                if (save)
                {
                    runner = Reload(set, runner);
                }

                runner.State.Variables["divisor"] = Value.Of(1);
                runner.Execute("simulation retry", DeterministicRandom.Shared);
            }

            Assert.False(runner.TimeStopped);
            Assert.False(runner.Fights.WaitsForClock);
            if (typed)
            {
                // The poison the group asked for landed before the next turn was given out.
                Assert.Equal(TestFighters.At(runner, 1, 3), Decision(runner).ActorId);
            }
            else
            {
                Assert.Null(runner.State.PendingCombat);
            }

            return SaveFile.ToJson(runner.State, set);
        }
    }

    [Fact]
    public void AnActionThatFailsBeforeItsResultTakesNoTime()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        StartFight(runner);
        Assert.Throws<RuleFailure>(() => Use(runner, "Fumble", TestFighters.At(runner, 2, 1)));
        Assert.Equal(0, runner.State.Time.GameMs);
        Assert.False(runner.Fights.WaitsForClock);
        Assert.Equal(TestFighters.At(runner, 1, 1), Decision(runner).ActorId);
        EndTurn(runner);
        Assert.Equal(857, runner.State.Time.GameMs);
    }

    /// <summary>Both timers go off exactly as the smite's time ends, so what the failure left undone has no time left to wait for.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFailureAtTheLastMomentLeavesTheRestOfThatMomentToHappen(bool save)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        runner.Execute("arm broken 1000", DeterministicRandom.Shared);
        runner.Execute("arm poison 1000", DeterministicRandom.Shared);
        StartFight(runner);
        Assert.Throws<RuleFailure>(() => Use(runner, "Smite", TestFighters.At(runner, 2, 1)));
        Assert.Equal(1_000, runner.State.Time.GameMs);
        Assert.Equal(10, runner.State.Party[1].Tracks["hp"].Current);
        if (save)
        {
            runner = Reload(set, runner);
        }

        runner.State.Variables["divisor"] = Value.Of(1);
        CampaignCombatCommandResult resumed = runner.Fights.ResumeCombat(DeterministicRandom.Shared);
        Assert.True(resumed.Accepted, resumed.Reason);
        Assert.Equal(TestFighters.At(runner, 1, 3), Decision(runner).ActorId);
        Assert.Equal(1_000, runner.State.Time.GameMs);
        Assert.Equal([0, 10, 10, 10], resumed.Observation.Combatants.Where(member => member.Side == 1).Select(member => member.Tracks["hp"]!.Value));
        Assert.Equal(0, runner.State.Party[1].Tracks["hp"].Current);
    }

    /// <summary>One round of Hexed ends as its holder's turn starts, which the clock alone would only reach a round later.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AConditionCountedInTurnsKeepsItsCountThroughASave(bool save)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        StartFight(runner);
        Use(runner, "Hex", TestFighters.At(runner, 1, 3));
        if (save)
        {
            runner = Reload(set, runner);
        }

        Assert.NotNull(runner.State.Party[2].ActiveConditions.Find(Condition(set, "hexed")));
        EndTurn(runner);
        Assert.Equal(TestFighters.At(runner, 1, 3), Decision(runner).ActorId);
        Assert.Null(runner.State.Party[2].ActiveConditions.Find(Condition(set, "hexed")));
    }

    [Fact]
    public void AFightThatATimerStartsGoesOnOnceTheClockHasFinished()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch, control: "automatic");
        runner.Execute("arm ambush 1000", DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> facts = runner.Execute("wait 3s", DeterministicRandom.Shared);
        Assert.Null(runner.State.PendingCombat);
        Assert.Single(facts.OfType<FightFact>());
        Assert.True(runner.State.Time.GameMs > 3_000, $"{runner.State.Time.GameMs} ms");
    }

    /// <summary>Two rounds of haste given on the map and in a fight run out at the same moment.</summary>
    [Fact]
    public void ACountOfRoundsIsAClockTimerOutsideAFight()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        runner.RunEvent(Event(set, "hasten"), DeterministicRandom.Shared);
        ActiveCondition haste = Held(set, runner, "haste")!;
        Assert.Equal(ConditionExpiry.SystemicGameMs(2 * Round), haste.Expiry);
        Assert.Null(haste.TurnsLeft);
        Assert.Equal(4, haste.Values["speed"]);
        runner.Execute("wait 11500ms", DeterministicRandom.Shared);
        Assert.NotNull(Held(set, runner, "haste"));
        runner.Execute("wait 500ms", DeterministicRandom.Shared);
        Assert.Null(Held(set, runner, "haste"));
    }

    [Fact]
    public void AConditionThatContinuesTakesItsTurnsOnTheClockAndOneThatEndsGoesWithTheFight()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        StartFight(runner);
        Character ann = runner.State.Party[0];
        ann.ActiveConditions.Apply(Condition(set, "burning"));
        ann.ActiveConditions.Apply(Condition(set, "dazed"));
        WinWith(runner, "Smite All");
        long over = runner.State.Time.GameMs;
        Assert.Null(Held(set, runner, "dazed"));
        Assert.Equal(over + Round, Held(set, runner, "burning")!.NextTurnMs);
        Assert.Equal(10, ann.Tracks["hp"].Current);

        runner.Execute("wait 6s", DeterministicRandom.Shared);
        Assert.Equal(8, runner.State.Party[0].Tracks["hp"].Current);
        runner = Reload(set, runner);
        runner.Execute("wait 5500ms", DeterministicRandom.Shared);
        Assert.Equal(8, runner.State.Party[0].Tracks["hp"].Current);
        runner.Execute("wait 500ms", DeterministicRandom.Shared);

        // Its third turn never comes: at 6 health its end_of_turn check puts it out.
        Assert.Equal(6, runner.State.Party[0].Tracks["hp"].Current);
        Assert.Null(Held(set, runner, "burning"));
        runner.Execute("wait 1m", DeterministicRandom.Shared);
        Assert.Equal(6, runner.State.Party[0].Tracks["hp"].Current);
    }

    /// <summary>The ascend fixture's Burning continues: caught outside a fight, it burns each round until a save puts it out.</summary>
    [Fact]
    public void AscendBurningGoesOnOutsideAFightUntilASaveEndsIt()
    {
        using TempModules modules = new();
        using TempModules scratch = new();
        string fixtures = Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures");
        string ascend = Path.Combine(fixtures, "ascend");
        string camp = modules.Module("camp", "campaign", requires: $"{TempModules.Require("ascend", "*")}, {TempModules.Require("placeholder-art", "*")}");
        modules.Write("camp/camp.json", """
            [
              { "type": "campaign", "id": "camp", "name": "Camp", "clock": { "mode": "stepped" }, "start": { "area": "room", "entry": "start" }, "party": { "min": 1, "max": 1 } },
              { "type": "event", "id": "catch_fire", "kind": "effect", "member": 1, "operations": [{ "op": "apply_condition", "condition": "ascend:burning" }] },
              { "type": "area", "id": "room", "name": "Room", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } } }
            ]
            """);
        (int made, string told) = CampaignTests.Run(scratch, "character", "new", "--module", ascend, "--class", "warrior", "--race", "folk", "--name", "Kara", "--attributes", "might=16,grace=12,grit=14,wit=12", "--feature", "iron_will,improved_initiative", "--out", "kara.json");
        Assert.True(made == 0, told);
        ModuleSet set = ModuleLoader.Load(camp, [modules.Root, fixtures, Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics));
        Definition burning = set.Rules!.Find(DefinitionTypes.Condition, "ascend:burning", out _)!;
        int longest = 0;
        for (ulong seed = 1; seed <= 8; seed++)
        {
            List<ModuleDiagnostic> problems = [];
            List<Character> party = [CharacterFile.Read(Path.Combine(scratch.Root, "kara.json"), set, problems)!];
            Assert.Empty(problems);
            decimal health = party[0].Tracks["hit_points"].Current!.Value;
            CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, set.Rules.OfType(DefinitionTypes.Campaign).Single(), party, seed));
            runner.Begin(DeterministicRandom.Shared);
            runner.RunEvent(set.Rules.Find(DefinitionTypes.Event, "camp:catch_fire", out _)!, DeterministicRandom.Shared);
            int rounds = 0;
            while (runner.State.Party[0].ActiveConditions.Contains(burning) && rounds < 50)
            {
                runner.Execute("wait 6s", DeterministicRandom.Shared);
                rounds++;
                Assert.Equal(Math.Max(0, health - (2 * rounds)), runner.State.Party[0].Tracks["hit_points"].Current);
            }

            Assert.InRange(rounds, 1, 49);
            longest = Math.Max(longest, rounds);
        }

        Assert.True(longest > 1, "Every save succeeded at once.");
    }

    [Theory]
    [InlineData("\"each_turn\": []", "each_turn only runs on turns in a fight")]
    [InlineData("\"end_of_turn\": []", "end_of_turn only runs on turns in a fight")]
    [InlineData("\"outside_combat\": \"continue\"", "no turn effects to continue")]
    [InlineData("\"outside_combat\": \"continue\", \"each_turn\": [{ \"op\": \"flee\" }]", "flee only runs in a turn-based fight")]
    [InlineData("\"outside_combat\": \"continue\", \"each_turn\": [{ \"op\": \"damage\", \"amount\": \"1\" }]", "track")]
    [InlineData("\"outside_combat\": \"continue\", \"each_turn\": [{ \"op\": \"if\", \"when\": \"combat.round > 1\", \"then\": [] }]", "combat")]
    [InlineData("\"each_turn\": [], \"each_step\": []", null)]
    [InlineData("\"outside_combat\": \"end\", \"each_turn\": [{ \"op\": \"damage\", \"amount\": \"1\" }]", null)]
    public void ATurnEffectMustSayWhatHappensOutsideAFight(string fields, string? refusal)
    {
        using TempModules scratch = new();
        Start(scratch);
        scratch.Write("ft-rules/odd.json", $$"""{ "type": "condition", "id": "odd", "name": "Odd", "modifiers": [], {{fields}} }""");
        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "ft-camp"), [scratch.Root]);
        if (refusal is null)
        {
            Assert.True(set.IsValid, string.Join('\n', set.Diagnostics));
        }
        else
        {
            Assert.Contains(refusal, Assert.Single(set.Diagnostics).Message, StringComparison.Ordinal);
        }
    }

    private static Definition Event(ModuleSet set, string id) => set.Rules!.Find(DefinitionTypes.Event, $"ft-camp:{id}", out _)!;

    private static Definition Condition(ModuleSet set, string id) => set.Rules!.Find(DefinitionTypes.Condition, $"ft-rules:{id}", out _)!;

    private static ActiveCondition? Held(ModuleSet set, CampaignRunner runner, string id) => runner.State.Party[0].ActiveConditions.Find(Condition(set, id));

    private static CombatDecision Decision(CampaignRunner runner) => runner.Fights.ObserveCombat(DeterministicRandom.Shared)!.PendingDecision!;

    private static void StartFight(CampaignRunner runner)
    {
        runner.RunEvent(runner.Rules.Find(DefinitionTypes.Event, "ft-camp:fight", out _)!, DeterministicRandom.Shared);
        Assert.NotNull(runner.State.PendingCombat);
    }

    private static void EndTurn(CampaignRunner runner)
    {
        CampaignCombatCommandResult result = runner.Fights.SubmitCombat(new CombatCommand.EndTurn(Decision(runner).ActorId), DeterministicRandom.Shared);
        Assert.True(result.Accepted, result.Reason);
    }

    private static void Use(CampaignRunner runner, string action, params string[] targets)
    {
        CombatDecision decision = Decision(runner);
        CampaignCombatCommandResult result = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(decision.ActorId, decision.Actions.Single(choice => choice.Name == action).Id, targets),
            DeterministicRandom.Shared);
        Assert.True(result.Accepted, result.Reason);
    }

    private static void WinWith(CampaignRunner runner, string action)
    {
        Use(runner, action, TestFighters.At(runner, 2, 1), TestFighters.At(runner, 2, 2), TestFighters.At(runner, 2, 3), TestFighters.At(runner, 2, 4));
        Assert.Null(runner.State.PendingCombat);
    }

    private static CampaignRunner Reload(ModuleSet set, CampaignRunner runner)
    {
        List<ModuleDiagnostic> problems = [];
        CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "game.json", set, problems);
        Assert.True(state is not null && problems.Count == 0, string.Join(Environment.NewLine, problems));
        return new CampaignRunner(set.Rules!, state!) { DefaultCombatControl = runner.DefaultCombatControl };
    }

    private const string Script = """
        command("arm", (words) => { after(Number(words[2]), words[1]); });
        timer("poison", () => op({ op: "run_event", event: "ft-camp:poison" }));
        timer("broken", () => op({ op: "run_event", event: "ft-camp:broken" }));
        timer("ambush", () => op({ op: "run_event", event: "ft-camp:fight" }));
        timer("nap", () => op({ op: "advance_time", minutes: 1 / 6, reason: "nap" }));
        command("rush", () => { op({ op: "advance_time", minutes: 0.05, reason: "rush" }); });
        on("clock.jumped", (event, state) => { set("jumps", `${state.jumps}${event.reason} ${event.game_ms} at ${read("campaign.now_ms")};`); });
        command("watch", (words) => { op({ op: "start_group", simulation: "watch", group: "poisoner", state: { woken: 0 }, next: Number(words[1]) }); });
        simulation("watch", { wake(group) {
            if (read("vars.divisor") === 0) throw new Error("planted");
            if (group.replies.length === 0) group.request("poison", { op: "run_event", event: "ft-camp:poison" });
            return { state: { woken: group.state.woken + 1 } };
        } });
        """;

    private static (ModuleSet Set, CampaignRunner Runner) Start(TempModules scratch, string control = "manual")
    {
        scratch.Module("ft-art", "assets");
        scratch.Module("ft-rules", "ruleset");
        string campaignPath = scratch.Module("ft-camp", "campaign", requires: TempModules.Require("ft-rules", "^0.1.0") + ", " + TempModules.Require("ft-art", "^0.1.0"));
        scratch.Manifest("ft-camp", """
            { "format": 1, "id": "ft-camp", "kind": "campaign", "version": "0.1.0", "title": "Fight time",
              "requires": [{ "id": "ft-rules", "version": "^0.1.0" }, { "id": "ft-art", "version": "^0.1.0" }],
              "provenance": "Test.", "scripts": { "files": ["scripts/timers.ts"], "state": { "jumps": "" }, "simulations": { "watch": { "state": { "record": { "woken": "number" } } } } } }
            """);
        scratch.Write("ft-camp/scripts/out/timers.js", Script);
        scratch.Write("ft-rules/rules.json", """
            [
              { "type": "attribute", "id": "wit", "name": "Wit", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Health", "min": "0", "from_levels": true },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "currency", "id": "gold", "name": "Gold" },
              {
                "type": "class", "id": "hero", "name": "Hero", "levels": [{ "xp": 0, "hp": "10" }],
                "actions": [{ "action": "nick" }, { "action": "smite" }, { "action": "smite_all" }, { "action": "halt" }, { "action": "hex" }, { "action": "fumble" }]
              },
              { "type": "character-creation", "id": "start", "name": "Start", "default": true, "attributes": ["wit"], "attribute_roll": "10" },
              { "type": "condition", "id": "haste", "name": "Haste", "values": { "speed": 1 }, "modifiers": [] },
              { "type": "condition", "id": "dazed", "name": "Dazed", "modifiers": [], "outside_combat": "end", "each_turn": [] },
              {
                "type": "condition", "id": "burning", "name": "Burning", "values": { "amount": 2 }, "modifiers": [], "outside_combat": "continue",
                "each_turn": [{ "op": "damage", "track": "hp", "amount": "condition.amount", "to": "self" }],
                "end_of_turn": [{ "op": "if", "when": "self.hp <= 6", "then": [{ "op": "remove_condition", "condition": "burning", "to": "self" }] }]
              },
              { "type": "action", "id": "nick", "name": "Nick", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "track": "hp", "amount": "1" }] },
              { "type": "action", "id": "smite", "name": "Smite", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "track": "hp", "amount": "50" }] },
              { "type": "action", "id": "smite_all", "name": "Smite All", "cost": { "action": 1 }, "target": "all_enemies", "always": [{ "op": "damage", "track": "hp", "amount": "50" }] },
              { "type": "action", "id": "halt", "name": "Halt", "cost": { "action": 1 }, "target": "self", "always": [{ "op": "time_stop", "rounds": "1", "affects": "others" }] },
              { "type": "condition", "id": "hexed", "name": "Hexed", "modifiers": [], "prevents_actions": true, "rounds_end": "turn_start" },
              { "type": "action", "id": "hex", "name": "Hex", "cost": { "action": 1 }, "target": "ally", "always": [{ "op": "apply_condition", "condition": "hexed", "rounds": "1" }] },
              { "type": "action", "id": "fumble", "name": "Fumble", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "track": "hp", "amount": "1 / (self.wit - self.wit)" }] },
              { "type": "action", "id": "squeak", "name": "Squeak", "cost": { "action": 1 }, "target": "self", "always": [] },
              { "type": "character", "id": "rat", "name": "Rat", "vitals": { "tracks": { "hp": "10" } }, "stats": { "wit": 5 }, "combat": { "actions": [{ "action": "squeak" }] } },
              {
                "type": "combat", "id": "fight", "name": "Fight", "round_seconds": 6, "track": "hp", "defeated": "self.hp <= 0", "dead": "never",
                "initiative": "self.wit", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "budget": [{ "id": "action", "per_turn": 1 }]
              }
            ]
            """);
        static string Hero(string id, int wit) => $$"""
            {
              "type": "character", "id": "{{id}}",
              "name": "{{id}}", "race": "ft-rules:human",
              "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
              "stats": { "wit": {{wit}} },
              "progression": { "creation": "ft-rules:start", "levels": [{ "class": "ft-rules:hero", "gain": 10 }], "experience": 0 },
              "belongings": { "balances": { "gold": 0 } }
            }
            """;
        scratch.Write("ft-camp/camp.json", $$"""
            [
              {{Hero("ann", 18)}}, {{Hero("bo", 16)}}, {{Hero("cy", 14)}},
              {
                "type": "campaign", "id": "camp", "name": "Fight time", "clock": { "mode": "stepped", "step_ms": 500 },
                "start": { "area": "room", "entry": "start" }, "party": { "min": 1, "max": 3 }, "starting_party": ["ann", "bo", "cy"]
              },
              { "type": "variable", "id": "divisor", "value_type": "number", "initial": "0" },
              { "type": "encounter", "id": "rats", "name": "Rats", "members": [{ "character": "ft-rules:rat", "count": 4 }] },
              { "type": "event", "id": "fight", "kind": "combat", "encounter": "rats", "combat": "ft-rules:fight" },
              { "type": "event", "id": "poison", "kind": "effect", "member": 2, "operations": [{ "op": "damage", "track": "ft-rules:hp", "amount": "50" }] },
              { "type": "event", "id": "broken", "kind": "effect", "member": 1, "operations": [{ "op": "damage", "track": "ft-rules:hp", "amount": "1 / campaign.var.divisor" }] },
              { "type": "event", "id": "hasten", "kind": "effect", "member": 1, "operations": [{ "op": "apply_condition", "condition": "ft-rules:haste", "rounds": "2", "values": { "speed": "4" } }] },
              { "type": "event", "id": "catch_fire", "kind": "effect", "member": 1, "operations": [{ "op": "apply_condition", "condition": "ft-rules:burning" }] },
              {
                "type": "area", "id": "room", "name": "Room", "clock": { "mode": "stepped" },
                "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } }
              }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(campaignPath, [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics));
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 3))
        {
            DefaultCombatControl = control == "manual" ? CombatControlMode.Manual : CombatControlMode.Automatic,
        };
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }
}
