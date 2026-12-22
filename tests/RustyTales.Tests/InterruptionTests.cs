using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;
using RustyTales.Sdk.Simulations;

namespace RustyTales.Tests;

/// <summary>
/// Waits, rest, travel and training stop partway (#12120): for something that asks for the player, for a
/// failed wake, and for too much work, and each has its result once, for the time that passed.
/// </summary>
public sealed class InterruptionTests
{
    private const long Minute = 60_000;
    private const long Hour = 60 * Minute;
    private const long Day = 24 * Hour;

    /// <summary>
    /// <c>rider MINUTES KIND [NAME]</c> has a group wake then and do one thing; <c>crowd MINUTES COUNT</c>
    /// has many wake at one moment, each asking for a tally.
    /// </summary>
    private const string Script = """
        exportAction("tally", () => { op({ op: "set_variable", variable: "road:tally", value: Number(read("vars.tally")) + 1 }); });
        exportAction("close", () => { op({ op: "set_variable", variable: "road:open", value: false }); });
        command("rider", (words) => {
            op({ op: "start_group", simulation: "riders", group: words[3] ?? "rider", state: { kind: words[2]! }, next: Number(read("campaign.game_ms")) + Number(words[1]) * 60000 });
        });
        command("crowd", (words) => {
            for (let n = 0; n < Number(words[2]); n++) {
                op({ op: "start_group", simulation: "riders", group: `walker${n}`, state: { kind: "tally" }, next: Number(read("campaign.game_ms")) + Number(words[1]) * 60000 });
            }
        });
        command("break", (words) => { op({ op: "set_variable", variable: "road:broken", value: words[1] === "yes" }); });
        command("slip", () => { op({ op: "travel", area: "road:isle", entry: "quay", days: 2, currency: "gold", cost: 10, interrupted_at: { area: "road:camp", entry: "fire" }, arrive_when: "campaign.var.open" }); });
        simulation("riders", {
            wake(group) {
                const kind = group.state.kind;
                if (kind === "break" && read("vars.broken")) throw new Error("the rider fell");
                if (group.replies.length > 0) return { state: { kind: "done" } };
                if (kind === "call") group.request("call", { op: "interrupt", reason: "A rider catches up with you.", event: "road:rider" });
                if (kind === "ask") group.request("call", { op: "interrupt", reason: "A rider has a question.", event: "road:question" });
                if (kind === "tell") group.request("call", { op: "interrupt", reason: "Snow starts to fall." });
                if (kind === "close") group.request("shut", { action: "road:close", args: {} });
                if (kind === "tally") group.request("count", { action: "road:tally", args: {} });
                return { state: group.state };
            },
        });
        on("exploration.pass", (e) => { say(`after ${e.verb}: ${read("campaign.game_ms")} in ${e.area}`); });
        on("rest.completed", (e) => { say(`rest over: ${e.hours} ${e.interrupted} ${e.reason}`); });
        on("clock.jumped", (e) => { say(`jumped: ${e.reason} ${e.game_ms} left ${e.left_game_ms}`); });
        """;

    private static string Write(TempModules scratch, string clock = "", string script = "", string rules = "")
    {
        scratch.Module("tiny-rules", "ruleset");
        scratch.Write(Path.Combine("tiny-rules", "core.json"), $$"""
            [
              {{rules}}
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "race", "id": "folk", "name": "Folk" },
              { "type": "class", "id": "warrior", "name": "Warrior", "levels": [{ "xp": 0, "hp": "50" }, { "xp": 10, "hp": "2" }, { "xp": 20, "hp": "2" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "advancement", "id": "steps", "name": "Steps", "experience": "class", "training": { "cost": "20", "currency": "gold", "days": "2" } },
              { "type": "resting", "id": "sleep", "unit": "hours", "restore": [{ "track": "hp", "amount": "1" }] },
              { "type": "combat", "id": "fight", "name": "Fight", "track": "hp", "round_seconds": 6, "budget": [{ "id": "action", "per_turn": 1 }],
                "initiative": "self.str", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "defeated": "self.hp <= 0", "dead": "never" }
            ]
            """);
        scratch.Module("tiny-art", "assets");
        string directory = scratch.Manifest("road", """
            {
              "format": 1, "id": "road", "kind": "campaign", "version": "0.1.0", "title": "Road",
              "requires": [{ "id": "tiny-rules", "version": "^0.1.0" }, { "id": "tiny-art", "version": "^0.1.0" }], "provenance": "Test.",
              "scripts": { "files": ["scripts/road.ts"], "exports": { "actions": { "tally": { "params": {} }, "close": { "params": {} } } }, "simulations": { "riders": { "state": { "record": { "kind": "string" } } } } }
            }
            """);
        string Area(string id, string name, string entry, string more = "") =>
            $$"""{ "type": "area", "id": "{{id}}", "name": "{{name}}", {{more}} "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "{{entry}}": { "at": [0, 0], "facing": "east" } } }""";
        const string OnTheWay = """ "interrupted_at": { "area": "camp", "entry": "fire" }, "arrive_when": "campaign.var.open", "closed_event": "turned_away" """;
        scratch.Write(Path.Combine("road", "campaign.json"), $$"""
            [
              { "type": "variable", "id": "open", "scope": "campaign", "value_type": "boolean", "initial": "true" },
              { "type": "variable", "id": "broken", "scope": "campaign", "value_type": "boolean", "initial": "true" },
              { "type": "variable", "id": "met", "scope": "campaign", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "tally", "scope": "campaign", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "arrived", "scope": "campaign", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "turned", "scope": "campaign", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "untaught", "scope": "campaign", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "rested", "scope": "campaign", "value_type": "number", "initial": "0" },
              { "type": "event", "id": "rider", "kind": "set", "variable": "met", "value": "campaign.var.met + 1" },
              { "type": "event", "id": "question", "kind": "menu", "text": "Which way?", "options": [{ "label": "North" }, { "label": "South", "next": "rider" }] },
              { "type": "event", "id": "arrived", "kind": "set", "variable": "arrived", "value": "campaign.var.arrived + 1" },
              { "type": "event", "id": "turned_away", "kind": "set", "variable": "turned", "value": "campaign.var.turned + 1" },
              { "type": "event", "id": "untaught", "kind": "set", "variable": "untaught", "value": "campaign.var.untaught + 1" },
              { "type": "event", "id": "rested", "kind": "set", "variable": "rested", "value": "campaign.var.rested + 1" },
              { "type": "event", "id": "voyage", "kind": "travel", "area": "isle", "entry": "quay", "days": 2, "currency": "gold", "cost": 10, "next": "arrived", {{OnTheWay}} },
              { "type": "event", "id": "ferry", "kind": "travel_service", "text": "Boats.", "routes": [
                { "id": "isle", "label": "the Isle", "area": "isle", "entry": "quay", "cost": 10, "currency": "tiny-rules:gold", "days": 2, {{OnTheWay}} },
                { "id": "direct", "label": "the Isle, direct", "area": "isle", "entry": "quay", "cost": 10, "currency": "tiny-rules:gold", "days": 2 } ] },
              { "type": "event", "id": "sleep", "kind": "rest", "text": "You sleep.", "resting": "tiny-rules:sleep", "periods": 8, "tracks": [], "next": "rested" },
              { "type": "event", "id": "school", "kind": "training", "text": "Lessons.", "interruptible": true, "unfinished_event": "untaught" },
              { "type": "event", "id": "strict_school", "kind": "training", "text": "Lessons." },
              {{Area("hall", "Hall", "start", clock)}},
              {{Area("isle", "Isle", "quay")}},
              {{Area("camp", "Camp", "fire")}},
              { "type": "campaign", "id": "quest", "name": "Quest", "start": { "area": "hall", "entry": "start" }, "party": { "min": 0, "max": 4 } }
            ]
            """);
        scratch.Write(Path.Combine("road", "scripts", "road.ts"), Script + script);
        (int code, string text) = Cli(scratch, "module", "validate", directory);
        Assert.True(code == TalesCli.Ok, text);
        return directory;
    }

    private static (int Code, string Output) Cli(TempModules scratch, params string[] args)
    {
        using StringWriter output = new();
        return (TalesCli.Run(args, output, scratch.Root, null), output.ToString());
    }

    private sealed class Play
    {
        private readonly ModuleSet _set;
        private readonly int? _work;
        private readonly ISpatialBackend? _space;

        /// <param name="work">With a number, every advance pauses after that much scheduled work, and is saved and loaded there.</param>
        public Play(TempModules scratch, string directory, int? work = null, ISpatialBackend? space = null)
        {
            _work = work;
            _space = space;
            _set = ModuleLoader.Load(directory, [scratch.Root], domains: TalesDomains.Default);
            Assert.Empty(_set.Diagnostics);
            RuleSet rules = _set.Rules!;
            List<ModuleDiagnostic> problems = [];
            Character hero = CharacterRules.Create(rules, Character.StampsOf(_set), new CreationRequest("Aldo", "warrior", "folk"), new DiceRoller(DeterministicRandom.Shared, 3, "hero"), problems)!;
            Assert.Empty(problems);
            Runner = new CampaignRunner(rules, CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "road:quest", out _)!, [hero], 7)) { WorkPerTurn = work, SpatialBackend = space };
            Hero.Balances["gold"] = 100;
            Hp = 30;
            Runner.Begin(DeterministicRandom.Shared);
        }

        public CampaignRunner Runner { get; private set; }

        public Character Hero => Runner.State.Party[0];

        public decimal Gold => Hero.Balances["gold"];

        public decimal Hp
        {
            get => Hero.Tracks["hp"].Current ?? 0;
            set => Hero.Tracks["hp"].Current = value;
        }

        /// <summary>Whether the clock's save holds a journey or lesson that <c>continue</c> goes on with.</summary>
        public bool Suspended => JsonDocument.Parse(Save).RootElement.GetProperty("sections").GetProperty("clock").GetRawText().Contains("\"suspended\"", StringComparison.Ordinal);

        public string Area => Runner.State.Area.Id;

        public long Now => Runner.State.Time.GameMs;

        public int Pauses { get; private set; }

        public string Save => SaveFile.ToJson(Runner.State, _set);

        public decimal Var(string id) => Runner.State.Variables[id].Number;

        /// <summary>Commands, with <c>reload</c> for a save and a load and <c>run id</c> for an event.</summary>
        public List<PlayFact> Do(params string[] commands)
        {
            List<PlayFact> all = [];
            foreach (string command in commands)
            {
                if (command == "reload")
                {
                    Reload();
                    continue;
                }

                all.AddRange(command.StartsWith("run ", StringComparison.Ordinal)
                    ? Runner.RunEvent(_set.Rules!.Find(DefinitionTypes.Event, $"road:{command[4..]}", out _)!, DeterministicRandom.Shared)
                    : Runner.Execute(command, DeterministicRandom.Shared));
                while (Runner.StillPassing)
                {
                    Pauses++;
                    Reload();
                    all.AddRange(Runner.ContinuePassing(DeterministicRandom.Shared));
                }

                Assert.DoesNotContain(all, fact => fact is ScriptFailedFact);
            }

            return all;
        }

        private void Reload() => Load(Save);

        public void Load(string save)
        {
            List<ModuleDiagnostic> problems = [];
            CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(save), "save", _set, problems, []);
            Assert.Empty(problems);
            Runner.DisposeSpatial();
            Runner = new CampaignRunner(_set.Rules!, state!) { WorkPerTurn = _work, SpatialBackend = _space };
            Assert.Equal(save, Save);
        }
    }

    private static string Told(List<PlayFact> facts) => string.Join("\n", facts.Select(fact => fact.Describe()));

    /// <summary>
    /// A rider comes 30 hours into two days on the road. The party is at the camp with 18 hours left; it goes on
    /// after a save, pays once and arrives once.
    /// </summary>
    [Theory]
    [InlineData("run ferry", "board isle", false)]
    [InlineData("run voyage", null, true)]
    [InlineData("slip", null, false)]
    public void An_interrupted_journey_is_saved_and_goes_on_for_the_time_left(string first, string? second, bool next)
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch));
        play.Do("rider 1800 call");
        List<PlayFact> facts = play.Do([first, .. second is null ? Array.Empty<string>() : [second]]);
        InterruptedFact stopped = Assert.Single(facts.OfType<InterruptedFact>());
        Assert.Equal(("A rider catches up with you.", 30 * Hour, 18 * Hour, true), (stopped.Reason, stopped.GameMs, stopped.LeftGameMs, stopped.CanContinue));
        Assert.Equal(("camp", 30 * Hour, 90m, 1m), (play.Area, play.Now, play.Gold, play.Var("met")));
        Assert.Contains($"jumped: travel {30 * Hour} left {18 * Hour}", Told(facts));

        facts = play.Do("reload", "continue");
        Assert.DoesNotContain(facts, fact => fact is RefusedFact);
        Assert.Equal(("isle", 2 * Day, 90m), (play.Area, play.Now, play.Gold));
        Assert.Equal(next ? 1m : 0m, play.Var("arrived"));
        Assert.Single(facts, fact => fact is FareTraveledFact or PlaceTravelFact);
        Assert.Contains(play.Do("continue"), fact => fact is RefusedFact);
        Assert.Equal((2 * Day, 90m), (play.Now, play.Gold));
    }

    [Fact]
    public void A_journey_goes_on_only_from_where_it_stopped_and_one_is_unfinished_at_a_time()
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch));
        play.Do("rider 60 call", "run voyage");
        Assert.Contains(play.Do("run voyage"), fact => fact is RefusedFact { Reason: var reason } && reason.Contains("isn't finished", StringComparison.Ordinal));
        Assert.Equal((1 * Hour, 90m), (play.Now, play.Gold));

        // A journey that can't itself be interrupted may be made meanwhile.
        play.Do("run ferry", "board direct", "leave");
        Assert.Equal(("isle", 80m), (play.Area, play.Gold));
        Assert.Contains(play.Do("continue"), fact => fact is RefusedFact { Reason: var reason } && reason.Contains("goes on from Camp", StringComparison.Ordinal));
        play.Do("abandon");
        Assert.Contains(play.Do("continue", "abandon"), fact => fact is RefusedFact);
        play.Do("run voyage");
        Assert.Equal((70m, 1m), (play.Gold, play.Var("arrived")));
    }

    /// <summary>Without interrupted_at the journey goes on to its end, and only then is the rider heard.</summary>
    [Fact]
    public void A_journey_that_does_not_allow_it_is_not_interrupted()
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch));
        List<PlayFact> facts = play.Do("rider 1800 call", "run ferry", "board direct");
        Assert.Equal(("isle", 2 * Day, 1m), (play.Area, play.Now, play.Var("met")));
        Assert.True(facts.FindIndex(fact => fact is FareTraveledFact) < facts.FindIndex(fact => fact is InterruptedFact { LeftGameMs: 0 }));
    }

    [Theory]
    [InlineData("run voyage", 1)]
    [InlineData("slip", 0)]
    public void A_party_cannot_arrive_where_it_has_closed_meanwhile(string travel, int turned)
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch));
        List<PlayFact> facts = play.Do("rider 60 close", travel);
        Assert.Equal(("hall", 2 * Day, 90m, 0m), (play.Area, play.Now, play.Gold, play.Var("arrived")));
        Assert.Equal(turned, play.Var("turned"));
        Assert.DoesNotContain(facts, fact => fact is PlaceTravelFact);

        // Closed before it sets out, it doesn't, and pays nothing.
        play.Do(travel);
        Assert.Equal((2 * Day, 90m), (play.Now, play.Gold));
    }

    /// <summary>Two and a half of eight hours: two periods count, and the rest's own next event doesn't run.</summary>
    [Fact]
    public void A_shortened_rest_gives_only_what_it_earned()
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch));
        List<PlayFact> facts = play.Do("rider 150 call", "run sleep");
        Assert.Equal((150 * Minute, 32m, 0m, 1m), (play.Now, play.Hp, play.Var("rested"), play.Var("met")));
        Assert.Contains("rest over: 2.5 true A rider catches up with you.", Told(facts));
        Assert.Contains(play.Do("continue"), fact => fact is RefusedFact);

        // Asked for just as a period ends, that period counts.
        facts = play.Do("rider 60 tell other", "run sleep");
        Assert.Equal((210 * Minute, 33m), (play.Now, play.Hp));
        Assert.Contains("rest over: 1 true Snow starts to fall.", Told(facts));

        play.Do("run sleep");
        Assert.Equal((41m, 1m), (play.Hp, play.Var("rested")));
    }

    /// <summary>A rest that a failed wake stopped is the same afterwards as one that never stopped, and so is one that paused.</summary>
    [Fact]
    public void A_rest_goes_on_after_a_failed_wake()
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch));
        play.Do("rider 150 break", "run sleep");
        Assert.True(play.Runner.TimeStopped);
        Assert.Equal((150 * Minute, 32m), (play.Now, play.Hp));
        play.Runner.State.Variables["broken"] = Kernel.Expressions.Value.Of(false);
        List<PlayFact> facts = play.Do("reload", "simulation retry");
        Assert.Equal((8 * Hour, 38m, 1m), (play.Now, play.Hp, play.Var("rested")));
        Assert.Contains("rest over: 8 false", Told(facts));
    }

    [Theory]
    [InlineData("school", 1)]
    [InlineData("strict_school", 0)]
    public void A_trainee_who_dies_during_the_lesson_gets_no_level(string school, int untaught)
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch));
        play.Hero.Experience = 15;
        play.Do("rider 600 break", $"run {school}", "train 1");
        Assert.True(play.Runner.TimeStopped);
        Assert.Equal((10 * Hour, 80m, 1), (play.Now, play.Gold, play.Hero.Level));
        play.Runner.State.Variables["broken"] = Kernel.Expressions.Value.Of(false);
        play.Hp = 0;
        List<PlayFact> facts = play.Do("reload", "simulation retry");
        Assert.Equal((2 * Day, 80m, 1), (play.Now, play.Gold, play.Hero.Level));
        Assert.Equal(untaught, play.Var("untaught"));
        Assert.DoesNotContain(facts, fact => fact is LevelFact);
    }

    [Fact]
    public void An_interrupted_lesson_goes_on_for_the_time_left_and_gives_one_level()
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch));
        play.Hero.Experience = 15;
        play.Do("rider 600 ask", "run school", "train 1");
        Assert.Equal((10 * Hour, 80m, 1), (play.Now, play.Gold, play.Hero.Level));
        Assert.True(play.Suspended);
        Assert.True(play.Runner.IsAwaitingInput());
        play.Do("2", "reload");
        Assert.Equal(1m, play.Var("met"));
        List<PlayFact> facts = play.Do("continue");
        Assert.Equal((2 * Day, 80m, 2), (play.Now, play.Gold, play.Hero.Level));
        Assert.Single(facts.OfType<LevelFact>());
        Assert.Equal("school", TrainingDomain.StateOf(play.Runner.State.Domains).Open?.Id);

        play = new(scratch, Path.Combine(scratch.Root, "road"));
        play.Hero.Experience = 15;
        play.Do("rider 600 call", "run strict_school", "train 1");
        Assert.Equal(0m, play.Var("met"));
        play.Do("leave");
        Assert.Equal((2 * Day, 2, 1m), (play.Now, play.Hero.Level, play.Var("met")));
    }

    [Theory]
    [InlineData("wait 1d", "")]
    [InlineData("wait 20m", "\"clock\": { \"mode\": \"real_time\" },")]
    public void A_wait_stops_where_something_asks_for_the_player(string wait, string clock)
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch, clock));
        List<PlayFact> facts = play.Do("rider 10 call", "rider 10 tally other", wait);
        Assert.Equal((10 * Minute, 1m, 1m), (play.Now, play.Var("met"), play.Var("tally")));
        InterruptedFact stopped = Assert.Single(facts.OfType<InterruptedFact>());
        Assert.False(stopped.CanContinue);
        Assert.True(stopped.LeftGameMs > 0);
    }

    /// <summary>A failed wake stops a journey; dealt with, the journey ends as it would have, for the one fare.</summary>
    [Theory]
    [InlineData("run ferry", "board isle", "simulation retry")]
    [InlineData("run ferry", "board direct", "simulation set_aside")]
    [InlineData("run voyage", null, "simulation retry")]
    public void A_failed_wake_during_a_journey_holds_it_and_it_ends_after_a_retry(string first, string? second, string answer)
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch));
        play.Do("rider 1800 break");
        play.Do([first, .. second is null ? Array.Empty<string>() : [second]]);
        Assert.True(play.Runner.TimeStopped);
        Assert.Equal(("hall", 30 * Hour, 90m), (play.Area, play.Now, play.Gold));
        Assert.True(play.Runner.PartyAway);
        play.Runner.State.Variables["broken"] = Kernel.Expressions.Value.Of(false);
        List<PlayFact> facts = play.Do("reload", answer);
        Assert.Equal(("isle", 2 * Day, 90m), (play.Area, play.Now, play.Gold));
        Assert.Single(facts, fact => fact is FareTraveledFact or PlaceTravelFact);
        Assert.False(play.Runner.PartyAway);

        // What is left of the command waits for the journey too.
        Assert.Equal(second is null ? 0 : 1, Told(facts).Split($"after board: {2 * Day} in road:isle").Length - 1);
    }

    /// <summary>
    /// Five walkers wake together and ask, so ten wakes and five requests fall at one moment. Paused after every
    /// single one, with a save and a load each time, everything is as if nothing had paused.
    /// </summary>
    [Theory]
    [InlineData("wait 1d")]
    [InlineData("run ferry", "board direct")]
    [InlineData("run ferry", "board isle")]
    [InlineData("run school", "train 1")]
    [InlineData("run sleep")]
    [InlineData("run voyage")]
    [InlineData("slip")]
    public void A_pause_for_too_much_work_changes_nothing(params string[] commands)
    {
        using TempModules scratch = new();
        string directory = Write(scratch);
        string[] all = ["crowd 60 5", "rider 90 call", .. commands, "continue", "wait 1h"];
        Play whole = new(scratch, directory);
        Play paused = new(scratch, directory, work: 1);
        foreach (Play play in new[] { whole, paused })
        {
            play.Hero.Experience = 15;
        }

        string told = Told(whole.Do(all));
        Assert.Equal(told, Told(paused.Do(all)));
        Assert.Equal(whole.Save, paused.Save);
        Assert.Equal((5m, 1m), (paused.Var("tally"), paused.Var("met")));
        Assert.True(paused.Pauses >= 10, $"{paused.Pauses} pauses");
        Assert.Equal(0, whole.Pauses);
    }

    /// <summary>
    /// The same for what an event, a trigger, a script or a timer begins. The rest of what began it goes on
    /// first, and the events that follow the activity wait for it, also in a save made partway.
    /// </summary>
    [Theory]
    [InlineData("a rest event", "run sleep")]
    [InlineData("a travel event", "run voyage")]
    [InlineData("a travel operation", "slip")]
    [InlineData("a cell's rest", "sleep", "move forward")]
    [InlineData("a cell's journey", "voyage", "move forward")]
    [InlineData("a script's rest and what it runs next", "lodge")]
    [InlineData("a script's journey and what it runs next", "sail")]
    [InlineData("a rest a script wrote", "camp-out")]
    [InlineData("a rest from a timer in a wait", "later", "wait 1d")]
    [InlineData("a rest from a timer in clock steps", "soon", "wait 3s")]
    [InlineData("a rest and the time that the action itself takes", "superhot", "run sleep")]
    public void What_an_event_or_a_script_begins_pauses_and_changes_nothing(string what, params string[] commands)
    {
        using TempModules scratch = new();
        string place = commands[0] is "sleep" or "voyage" ? $"\"cells\": [{{ \"at\": [1, 0], \"event\": \"{commands[0]}\" }}]," : "";
        string clock = commands[0] switch
        {
            "soon" => "\"clock\": { \"mode\": \"real_time\" },",
            "superhot" => "\"clock\": { \"mode\": \"real_time\", \"superhot\": true, \"superhot_action_ms\": 500 },",
            _ => "",
        };
        string directory = Write(scratch, clock + place, """
            command("lodge", () => { op({ op: "run_event", event: "road:sleep" }); op({ op: "run_event", event: "road:arrived" }); say("a room is taken"); });
            command("sail", () => {
                op({ op: "travel", area: "road:isle", entry: "quay", days: 2, interrupted_at: { area: "road:camp", entry: "fire" } });
                op({ op: "run_event", event: "road:arrived" });
                op({ op: "run_event", event: "road:sleep" });
            });
            command("camp-out", () => { op({ op: "event", event: { kind: "rest", text: "Under the stars.", resting: "tiny-rules:sleep", periods: 3, tracks: [], next: "road:rested" } }); });
            timer("bed", () => { op({ op: "run_event", event: "road:sleep" }); op({ op: "run_event", event: "road:arrived" }); });
            command("later", () => { after(3600000, "bed"); });
            command("soon", () => { after(1000, "bed"); });
            """);
        string[] all = [commands[0] == "soon" ? "crowd 0.02 5" : "crowd 60 5", "rider 150 tally other", .. commands.Where(each => each is not ("sleep" or "voyage" or "superhot")), "wait 1h"];
        Play whole = new(scratch, directory);
        Play paused = new(scratch, directory, work: 1);
        string told = Told(whole.Do(all));
        Assert.Equal(told, Told(paused.Do(all)));
        Assert.Equal(whole.Save, paused.Save);
        Assert.Equal(6m, paused.Var("tally"));
        Assert.True(paused.Pauses >= 10, $"{what}: {paused.Pauses} pauses");
        Assert.Equal(0, whole.Pauses);
        Assert.True(whole.Hp > 30 || whole.Area == "isle", what);
    }

    /// <summary>Walking into a trigger that travels ends the walk there, and the journey pauses like any other.</summary>
    [Fact]
    public void A_journey_that_a_trigger_begins_pauses_and_changes_nothing()
    {
        using TempModules scratch = new();
        string directory = Write(scratch);
        scratch.Write(Path.Combine("road", "yard.json"), """
            [
              { "type": "event", "id": "to_yard", "kind": "teleport", "area": "yard", "entry": "gate" },
              { "type": "area", "id": "yard", "name": "Yard", "renderer": "place_mesh", "clock": { "mode": "real_time" },
                "continuous": { "bounds": { "min": [0, 0, -2], "max": [20, 10, 6] }, "eye_height": 1.5 },
                "place_mesh": {
                  "materials": [{ "id": "stone", "color": "#888888" }],
                  "parts": [{ "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [20, 10, 0] }] }],
                  "triggers": [
                    { "id": "road_out", "kind": "portal", "min": [8, 0, 0], "max": [9, 10, 3], "travel": { "area": "isle", "entry": "quay", "days": "2", "currency": "gold", "cost": "10" } },
                    { "id": "beyond", "kind": "plate", "min": [9, 0, -0.2], "max": [12, 10, 0.5], "event": "rider" }
                  ]
                },
                "entries": { "gate": { "at": [2, 5], "pos": [2, 5, 0], "facing": "east", "yaw": 90 } } }
            ]
            """);
        string[] all = ["run to_yard", "crowd 60 5", "goto 15 5", "wait 1h"];
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            Play whole = new(scratch, directory, space: new EngineSpatialBackend(engine.Spatial));
            Play paused = new(scratch, directory, work: 1, new EngineSpatialBackend(engine.Spatial));
            string told = Told(whole.Do(all));
            Assert.Equal(("isle", 90m, 0m, 5m), (whole.Area, whole.Gold, whole.Var("met"), whole.Var("tally")));
            Assert.Equal(told, Told(paused.Do(all)));
            Assert.Equal(whole.Save, paused.Save);
            Assert.True(paused.Pauses >= 5, $"{paused.Pauses} pauses");
            whole.Runner.DisposeSpatial();
            paused.Runner.DisposeSpatial();
        });
    }

    /// <summary>A request in the middle, a failure in the middle, and a pause after every wake: the rest of the script comes after the journey each time.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public void What_a_script_runs_after_a_journey_waits_for_it(int? work)
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch, script: """
            command("sail", () => {
                op({ op: "travel", area: "road:isle", entry: "quay", days: 2 });
                op({ op: "run_event", event: "road:arrived" });
                say(`cast off at ${read("campaign.game_ms")}`);
            });
            on("campaign.event", (e) => { if (e.event === "road:arrived") say(`arrived at ${read("campaign.game_ms")}`); });
            """), work);
        play.Do("rider 60 break", "crowd 60 5", "sail");
        Assert.True(play.Runner.TimeStopped);
        Assert.Equal((1 * Hour, 0m), (play.Now, play.Var("arrived")));
        play.Runner.State.Variables["broken"] = Kernel.Expressions.Value.Of(false);
        List<PlayFact> facts = play.Do("reload", "simulation retry");
        Assert.Equal(("isle", 1m, 5m), (play.Area, play.Var("arrived"), play.Var("tally")));
        Assert.Contains($"arrived at {2 * Day}", Told(facts));
        Assert.Contains($"after sail: {2 * Day} in road:isle", Told(facts));
    }

    /// <summary>
    /// A script's journey is cut short at the camp. What the script put after it waits for the arrival, and is
    /// given up with the journey. What only happened at the same time happens at the camp.
    /// </summary>
    [Theory]
    [InlineData(null, "sail")]
    [InlineData(1, "sail")]
    [InlineData(null, "tide", "wait 3h")]
    [InlineData(1, "tide", "wait 3h")]
    public void What_comes_after_an_interrupted_journey_waits_with_it(int? work, params string[] commands)
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch, script: """
            const sail = () => {
                op({ op: "travel", area: "road:isle", entry: "quay", days: 2, interrupted_at: { area: "road:camp", entry: "fire" } });
                op({ op: "run_event", event: "road:arrived" });
                op({ op: "run_event", event: "road:sleep" });
            };
            command("sail", sail);
            timer("sail", sail);
            timer("noise", () => op({ op: "run_event", event: "road:untaught" }));
            command("tide", () => { after(1000, "sail"); after(1000, "noise"); });
            on("turn.after", (e) => { if (e.verb === "sail") op({ op: "run_event", event: "road:untaught" }); });
            """), work);
        play.Do("rider 60 call", "rider 180 call again", "crowd 60 4");
        play.Do(commands);
        bool begunInWait = commands.Length > 1;
        if (begunInWait)
        {
            // A journey that begins while a wait passes is part of the wait, and stops where it does.
            Assert.Equal("camp", play.Area);
        }

        Assert.Equal(("camp", true, 0m, 0m, 1m), (play.Area, play.Suspended, play.Var("arrived"), play.Var("rested"), play.Var("untaught")));
        play.Do("reload", "continue", "reload");
        Assert.Equal(("camp", true, 0m, 0m), (play.Area, play.Suspended, play.Var("arrived"), play.Var("rested")));
        string stopped = play.Save;
        play.Do("continue");
        Assert.Equal(("isle", false, 1m, 1m), (play.Area, play.Suspended, play.Var("arrived"), play.Var("rested")));

        play.Load(stopped);
        play.Do("abandon", "wait 3d");
        Assert.Equal(("camp", false, 0m, 0m, 1m), (play.Area, play.Suspended, play.Var("arrived"), play.Var("rested"), play.Var("untaught")));
    }

    /// <summary>How the player has set the clock holds for the whole command, also when the game is saved and loaded halfway.</summary>
    [Theory]
    [InlineData(true, "superhot off", 0)]
    [InlineData(false, "superhot on", 500)]
    [InlineData(true, "pause", 0)]
    [InlineData(true, "hold pass_time", 0)]
    [InlineData(true, "hold sprint", 500)]
    public void A_pause_keeps_how_the_player_set_the_clock(bool superhot, string setting, int actionMs)
    {
        using TempModules scratch = new();
        string directory = Write(scratch, $"\"clock\": {{ \"mode\": \"real_time\", \"superhot\": {(superhot ? "true" : "false")}, \"superhot_action_ms\": 500 }},", """
            command("camp-out", () => { op({ op: "event", event: { kind: "rest", text: "Under the stars.", resting: "tiny-rules:sleep", periods: 3, tracks: [], next: "road:rested" } }); });
            """);
        Play whole = new(scratch, directory);
        Play paused = new(scratch, directory, work: 1);
        foreach (string command in new[] { "crowd 60 5", setting, "camp-out" })
        {
            string told = Told(whole.Do(command));
            Assert.Equal(told, Told(paused.Do(command)));
            Assert.Equal(whole.Save, paused.Save);
        }

        long before = superhot ? 500 : 0;
        Assert.Equal(before + (3 * Hour) + actionMs, whole.Now);
        Assert.True(paused.Pauses >= 4, $"{paused.Pauses} pauses");
    }

    /// <summary>The choice of Superhot or not is part of the game, and lasts until the party enters another area.</summary>
    [Fact]
    public void A_save_keeps_the_choice_of_superhot()
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch, "\"clock\": { \"mode\": \"real_time\", \"superhot\": true, \"superhot_action_ms\": 500 },"));
        play.Do("superhot off", "reload");
        Assert.False(play.Runner.SuperhotMode);
        play.Do("superhot on", "reload");
        Assert.True(play.Runner.SuperhotMode);
        play.Do("superhot off", "run voyage", "reload");
        Assert.False(play.Runner.SuperhotMode);
        Assert.DoesNotContain("\"superhot\"", play.Save, StringComparison.Ordinal);
    }

    /// <summary>A conversation, or a prompt that may be tried again, is open again after the rest that it led to.</summary>
    [Theory]
    [InlineData("run innkeeper", "ask bed", "ask bed")]
    [InlineData("run riddle", "answer wrong", "answer wrong")]
    public void A_conversation_is_open_again_after_a_rest(params string[] commands)
    {
        using TempModules scratch = new();
        string directory = Write(scratch);
        scratch.Write(Path.Combine("road", "inn.json"), """
            [
              { "type": "event", "id": "innkeeper", "kind": "ask", "text": "Good evening.", "topics": [{ "keywords": ["bed"], "text": "Sleep well.", "next": "sleep" }] },
              { "type": "event", "id": "riddle", "kind": "prompt", "text": "What walks on four legs?", "answers": ["man"], "retry": true, "on_failure": "sleep" }
            ]
            """);
        Play whole = new(scratch, directory);
        Play paused = new(scratch, directory, work: 1);
        string[] all = ["crowd 60 5", .. commands];
        foreach (string command in all)
        {
            string told = Told(whole.Do(command));
            Assert.Equal(told, Told(paused.Do(command)));
            Assert.Equal(whole.Save, paused.Save);
        }

        Assert.Equal((16 * Hour, 2m), (whole.Now, whole.Var("rested")));
        Assert.True(whole.Runner.IsAwaitingInput());
        Assert.True(paused.Pauses >= 5, $"{paused.Pauses} pauses");
    }

    /// <summary>1.8 of 3 seconds pass before the rider calls: one report says so, also when time stopped on the way.</summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData(1, false)]
    [InlineData(null, true)]
    [InlineData(1, true)]
    public void A_wait_in_seconds_reports_once_how_far_it_came(int? work, bool fails)
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch, "\"clock\": { \"mode\": \"real_time\" },"), work);
        play.Do("crowd 0.02 5", "rider 0.03 call");
        List<PlayFact> facts = [];
        if (fails)
        {
            play.Do("rider 0.01 break other");
            facts = play.Do("wait 3s");
            Assert.True(play.Runner.TimeStopped);
            Assert.DoesNotContain(facts, fact => fact is InterruptedFact);
            play.Runner.State.Variables["broken"] = Kernel.Expressions.Value.Of(false);
        }

        facts.AddRange(play.Do(fails ? "simulation retry" : "wait 3s"));
        InterruptedFact stopped = Assert.Single(facts.OfType<InterruptedFact>());
        Assert.Equal(("A rider catches up with you.", 1800L, 1200L), (stopped.Reason, stopped.GameMs, stopped.LeftGameMs));
        Assert.Equal((1800L, 5m, 1m), (play.Now, play.Var("tally"), play.Var("met")));
        Assert.Equal(work is null, play.Pauses == 0);
    }

    /// <summary>
    /// The time an action takes, in a Superhot or a stepped area, isn't the player's to break off: a rider who
    /// calls halfway is answered at the end of it, after what comes due later in it, also when a wake fails on the way.
    /// </summary>
    [Theory]
    [InlineData("superhot", false)]
    [InlineData("superhot", true)]
    [InlineData("stepped", false)]
    [InlineData("stepped", true)]
    public void An_action_finishes_before_what_asks_for_the_player_is_answered(string mode, bool fails)
    {
        using TempModules scratch = new();
        string clock = mode == "stepped"
            ? "\"clock\": { \"mode\": \"stepped\" },"
            : "\"clock\": { \"mode\": \"real_time\", \"superhot\": true, \"superhot_action_ms\": 500 },";
        string directory = Write(scratch, clock, """
            command("scene", (words) => {
                const at = (name: string, kind: string, ms: number) => op({ op: "start_group", simulation: "riders", group: name, state: { kind }, next: Number(read("campaign.game_ms")) + ms });
                if (words[1] === "fails") at("lame", "break", 200);
                at("caller", "call", 300);
                at("late", "tally", 400);
            });
            on("campaign.event", (e) => { if (e.event === "road:rider") say(`met at ${read("campaign.game_ms")}, tally ${read("vars.tally")}`); });
            """, """{ "type": "body", "id": "walker", "name": "Walker", "step_ms": 500 },""");
        scratch.Write(Path.Combine("road", "tactics.json"), """[{ "type": "tactics", "id": "hall_bodies", "area": "hall", "bodies": [{ "id": "party", "body": "tiny-rules:walker", "name": "Party", "party": true }] }]""");
        Play play = new(scratch, directory);
        long start = play.Now;

        // Every command is an action in a Superhot area; in a stepped one a step is, and this one isn't.
        List<PlayFact> facts = play.Do([fails ? "scene fails" : "scene now", .. mode == "stepped" ? new[] { "move forward" } : []]);
        if (fails)
        {
            Assert.True(play.Runner.TimeStopped);
            Assert.Equal((start + 200, 0m), (play.Now, play.Var("met")));
            play.Runner.State.Variables["broken"] = Kernel.Expressions.Value.Of(false);
            facts = play.Do("reload", "simulation retry");
        }

        Assert.Contains($"met at {start + 500}, tally 1", Told(facts));
        Assert.Equal((start + 500, 1m), (play.Now, play.Var("met")));
    }

    /// <summary>After the same time on the same road, only something that asks for the player gives control back to them.</summary>
    [Fact]
    public void Only_a_request_for_the_player_gives_control_back()
    {
        using TempModules scratch = new();
        string directory = Write(scratch);
        CampaignRunner Stopped(string kind, int? work)
        {
            Play play = new(scratch, directory);
            play.Do($"rider 60 {kind}", "rider 60 tally other", "run ferry");
            play.Runner.WorkPerTurn = work;
            play.Runner.Execute("board isle", DeterministicRandom.Shared);
            Assert.Equal(1 * Hour, play.Now);
            Assert.Equal(90m, play.Gold);
            return play.Runner;
        }

        CampaignRunner asked = Stopped("call", null);
        Assert.Equal((false, false, false, "camp"), (asked.StillPassing, asked.TimeStopped, asked.PartyAway, asked.State.Area.Id));
        CampaignRunner failed = Stopped("break", null);
        Assert.Equal((false, true, true, "hall"), (failed.StillPassing, failed.TimeStopped, failed.PartyAway, failed.State.Area.Id));
        Assert.Contains(failed.Execute("move forward", DeterministicRandom.Shared), fact => fact is RefusedFact);
        CampaignRunner busy = Stopped("tally", 1);
        Assert.Equal((true, false, true, "hall"), (busy.StillPassing, busy.TimeStopped, busy.PartyAway, busy.State.Area.Id));
        Assert.True(busy.GetClockStatus().Holding);

        // Whatever comes next acts on the finished journey.
        busy.Execute("look", DeterministicRandom.Shared);
        Assert.Equal((false, "isle"), (busy.StillPassing, busy.State.Area.Id));
    }

    /// <summary>Time a rule passes can't be interrupted: the request waits for the end of it.</summary>
    [Fact]
    public void Time_a_script_passes_is_not_interrupted()
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch, script: """
            command("skip", () => { op({ op: "advance_time", hours: 8 }); say(`skipped, met ${read("vars.met")}`); });
            """));
        List<PlayFact> facts = play.Do("rider 60 call", "skip");
        Assert.Equal((8 * Hour, 1m), (play.Now, play.Var("met")));
        Assert.Contains("skipped, met 0", Told(facts));
    }

    /// <summary>What burns where the party set out can't reach it on the road.</summary>
    [Fact]
    public void A_hazard_where_a_journey_began_does_not_follow_the_party()
    {
        using TempModules scratch = new();
        string directory = Write(scratch, "\"objects\": [{ \"id\": \"stove\", \"name\": \"Stove\", \"at\": [1, 0], \"tags\": [\"stove\"], \"conditions\": [\"tiny-rules:hot\"] }],", rules: """
            { "type": "stimulus", "id": "heat", "name": "Heat", "default_track": "hp" },
            { "type": "condition", "id": "hot", "name": "Hot", "every_seconds": 3600, "emit": [{ "stimulus": "heat", "amount": 2, "to": "adjacent" }] },
            """);
        Play play = new(scratch, directory);
        play.Do("wait 2h");
        Assert.Equal(26m, play.Hp);
        play.Do("run voyage");
        Assert.Equal(("isle", 26m), (play.Area, play.Hp));
    }

    [Fact]
    public void Checking_splits_pauses_between_wakes_at_one_moment()
    {
        using TempModules scratch = new();
        string directory = Write(scratch);
        Play play = new(scratch, directory);
        play.Do("crowd 60 5", "rider 120 call");
        File.WriteAllText(Path.Combine(scratch.Root, "begun.json"), play.Save);
        (int code, string text) = Cli(scratch, "sim", "world", directory, "--load", "begun.json", "--days", "1", "--check-splits");
        Assert.True(code == TalesCli.Ok, text);
        Assert.Contains("pauses for work, each saved and reloaded", text);
    }

    /// <summary>
    /// In the Game, a frame or a typed wait stops where something asks for the player, and a moment with more
    /// work than one update runs is spread over several. The recording replays to the same world.
    /// </summary>
    [Theory]
    [InlineData(null, "")]
    [InlineData(null, """{ "type": "calendar", "id": "fast", "time_scale": 7 },""")]
    [InlineData("wait 3s", "")]
    [InlineData("wait 3s", """{ "type": "calendar", "id": "fast", "time_scale": 7 },""")]
    [InlineData("wait 2h", "")]
    public void A_recorded_session_replays_through_interruptions_and_pauses(string? wait, string calendar)
    {
        using TempModules scratch = new();
        string campaign = Write(scratch, "\"clock\": { \"mode\": \"real_time\" },", rules: calendar);
        string packsDir = Path.Combine(scratch.Root, "packs");
        Directory.CreateDirectory(packsDir);
        foreach (string id in new[] { "tiny-rules", "tiny-art", "road" })
        {
            (int built, string said) = Cli(scratch, "module", "validate", Path.Combine(scratch.Root, id), "--modules", scratch.Root);
            Assert.True(built == TalesCli.Ok, said);
        }

        List<string> packs = new[] { "tiny-rules", "tiny-art", "road" }
            .Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch, Path.Combine(packsDir, id + ".rpak")))
            .ToList();
        string? logPath = null;
        string gameSave = "";
        int busy = 0;
        using (EngineTestHost host = EngineTestHost.Create())
        {
            host.Call(engine =>
            {
                GameSession session = new(new ModuleLibrary(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList()));
                session.Recorder.LogDirectory = Path.Combine(scratch.Root, "sessions");
                session.Refresh();
                Input(session, engine, new { action = "open", campaign = Assert.Single(session.Campaigns).Bundle, seed = "42" });
                if (session.Runner is null)
                {
                    Input(session, engine, new { action = "begin" });
                }

                Assert.True(session.Runner is not null, session.LastRefusal);
                logPath = session.Recorder.LogPath;
                foreach (string command in new[] { "crowd 0.02 100", "rider 0.021 tell", "rider 0.03 call two", "rider 0.08 ask three" })
                {
                    Input(session, engine, new { action = "play", command });
                }

                Frames(5);
                if (wait is not null)
                {
                    Input(session, engine, new { action = "play", command = wait });
                }

                Frames(600);
                Assert.True(session.Runner!.IsAwaitingInput());
                Input(session, engine, new { action = "play", command = "2" });
                Frames(30);
                Assert.Equal((100m, 2m), (session.Runner.State.Variables["tally"].Number, session.Runner.State.Variables["met"].Number));
                session.Recorder.Flush(session);
                gameSave = SaveFile.ToJson(session.Runner.State, session.Set!);

                void Frames(int frames)
                {
                    for (int frame = 0; frame < frames; frame++)
                    {
                        busy += session.Runner!.StillPassing ? 1 : 0;
                        session.AdvanceClock(engine, 1, 1.0 / 60.0);
                    }
                }
            });
        }

        Assert.True(busy > 1, $"{busy} updates went on with paused work");
        string scriptPath = Path.Combine(scratch.Root, "replay.script");
        (int code, string text) = Cli(scratch, "replay", "export", logPath!, "--out", scriptPath, "--json");
        Assert.True(code == TalesCli.Ok, text);
        (code, text) = Cli(scratch, "play", "--campaign", packs[2], "--modules", packsDir, "--seed", "42", "--script", scriptPath, "--save", "replayed.json");
        Assert.True(code == TalesCli.Ok, text);
        string replayed = File.ReadAllText(Path.Combine(scratch.Root, "replayed.json"));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(gameSave)!["sections"], JsonNode.Parse(replayed)!["sections"]), $"{File.ReadAllText(scriptPath)}\ngame:\n{gameSave}\nreplayed:\n{replayed}");
    }

    private static void Input(GameSession session, IEngineContext engine, object payload)
    {
        using JsonDocument input = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        GameCommands.Run(session, engine, input.RootElement);
    }
}
