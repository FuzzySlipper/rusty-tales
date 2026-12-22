using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;
using RustyTales.Sdk.Simulations;

namespace RustyTales.Tests;

/// <summary>
/// Groups that wake when they are due (#12118): the food, bridge, delivery and failed-floor cases of the
/// design, each the same however time is split, saved and reloaded.
/// </summary>
public sealed class SimulationGroupsTests
{
    private const long Hour = 3_600_000;
    private const long Day = 24 * Hour;

    private const string Schemas = """
        "schemas": {
          "Floor": { "record": { "food": "number", "eats": "number", "settled": "number", "iron": "number", "log": { "list": "string" } } },
          "FloorMessage": { "tagged": { "tag": "kind", "variants": {
            "stolen": { "food": "number" }, "ship": { "iron": "number", "to": "string" }, "iron": { "iron": "number" }, "stop": {} } } },
          "Bridge": { "record": { "open": "boolean", "crossed": { "list": "string" }, "heard": "number" } },
          "BridgeMessage": { "tagged": { "tag": "kind", "variants": { "cross": { "who": "string", "toll": "number" }, "sabotage": { "strength": "number" } } } },
          "Traveller": { "record": { "says": { "ref": "BridgeMessage" } } }
        }
        """;

    private const string Simulations = """
        "simulations": {
          "floors": { "state": "Floor", "message": "FloorMessage" },
          "bridges": { "state": "Bridge", "message": "BridgeMessage" },
          "travellers": { "state": "Traveller" }
        }
        """;

    private const string World = """
        const DAY = 86400000;
        const HOUR = 3600000;
        const now = () => read("campaign.game_ms") as number;

        simulation("floors", {
            wake(group) {
                let { food, eats, settled, iron, log } = group.state;
                food = Math.max(0, food - eats * (group.now - settled) / DAY);
                let next = group.planned !== null && group.planned > group.now ? group.planned : null;
                for (const { message } of group.messages) {
                    if (message.kind === "stolen") {
                        food -= message.food;
                    } else if (message.kind === "iron") {
                        iron += message.iron;
                    } else if (message.kind === "ship") {
                        iron -= message.iron;
                        send({ simulation: "floors", group: message.to, message: { kind: "iron", iron: message.iron } });
                    }
                }

                log = [...log, `${group.now / HOUR}:${Math.round(food)}`];
                if (food > 0 && eats > 0) {
                    next = group.now + Math.ceil(food / eats * DAY);
                }

                return { state: { food, eats, settled: group.now, iron, log }, next };
            },
        });

        simulation("bridges", {
            wake(group) {
                const wants = group.messages.map((each) => each.message);
                const damage = wants.reduce((sum, each) => sum + (each.kind === "sabotage" ? each.strength : 0), 0);
                const open = group.state.open && damage < 10;
                const offers = wants.flatMap((each) => each.kind === "cross" ? [each] : []);
                const best = Math.max(0, ...offers.map((each) => each.toll));
                const highest = offers.filter((each) => each.toll === best);
                const first = highest.length === 1 ? highest[0] : null;
                return { state: { open, heard: group.state.heard + wants.length, crossed: open && first ? [...group.state.crossed, first.who] : group.state.crossed } };
            },
        });

        simulation("travellers", {
            wake(group) {
                send({ simulation: "bridges", group: "river", message: group.state.says });
                return { state: group.state };
            },
        });

        command("settle", (words) => {
            const eats = Number(words[3] ?? 10);
            const food = Number(words[2]);
            op({ op: "start_group", simulation: "floors", group: words[1]!, state: { food, eats, settled: now(), iron: 0, log: [] }, ...(eats > 0 ? { next: now() + food / eats * DAY } : {}) });
        });
        command("rob", (words) => {
            send({ simulation: "floors", group: words[1]!, at: Number(words[3] ?? 0) * DAY || now(), message: { kind: "stolen", food: Number(words[2]) } });
        });
        command("food", (words) => {
            const status = group_status("floors", words[1]!);
            const stored = group_value("floors", words[1]!, "food");
            const eats = group_value("floors", words[1]!, "eats");
            if (status === null || stored === null || eats === null) return "no such floor";
            say(`${stored} stored, ${Math.round(stored - eats * (status.now - status.settled) / DAY)} now`);
            return;
        });
        command("bridge", (words) => {
            op({ op: "start_group", simulation: "bridges", group: "river", state: { open: true, crossed: [], heard: 0 } });
            for (const who of words.filter((word) => word.includes(":"))) {
                const [name, says, amount] = who.split(":") as [string, string, string];
                op({ op: "start_group", simulation: "travellers", group: name, next: now() + 12 * HOUR,
                    state: { says: says === "sabotage" ? { kind: "sabotage", strength: Number(amount) } : { kind: "cross", who: says, toll: Number(amount) } } });
            }
        });
        """;

    private static (string Campaign, string ScriptPath) Write(TempModules scratch, string script, string schemas = Schemas, string simulations = Simulations, string extraScripts = "")
    {
        scratch.Manifest("tiny-rules", """
            { "format": 1, "id": "tiny-rules", "kind": "ruleset", "version": "0.1.0", "title": "Rules", "requires": [], "provenance": "Test." }
            """);
        scratch.Write(Path.Combine("tiny-rules", "core.json"), """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "10" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" }
            ]
            """);
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        string campaign = scratch.Manifest("far", $$"""
            {
              "format": 1, "id": "far", "kind": "campaign", "version": "0.1.0", "title": "Far",
              "requires": [{ "id": "tiny-rules", "version": "^0.1.0" }, { "id": "tiny-art", "version": "^0.1.0" }], "provenance": "Test.",
              {{schemas}},
              "scripts": { "files": ["scripts/world.ts"], {{extraScripts}} {{simulations}} }
            }
            """);
        scratch.Write(Path.Combine("far", "campaign.json"), """
            [
              { "type": "area", "id": "hall", "name": "Hall", "clock": { "mode": "real_time" }, "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } } },
              { "type": "campaign", "id": "quest", "name": "Quest", "start": { "area": "hall", "entry": "start" }, "party": { "min": 0, "max": 4 } }
            ]
            """);
        scratch.Write(Path.Combine("far", "scripts", "world.ts"), script);
        Compile(scratch, campaign);
        return (campaign, Path.Combine(campaign, "scripts", "world.ts"));
    }

    private static void Compile(TempModules scratch, string campaign)
    {
        (int code, string text) = Cli(scratch, "module", "validate", campaign);
        Assert.True(code == TalesCli.Ok, text);
    }

    private static (int Code, string Output) Cli(TempModules scratch, params string[] args)
    {
        using StringWriter output = new();
        int code = TalesCli.Run(args, output, scratch.Root, null);
        return (code, output.ToString());
    }

    private static ModuleSet Load(TempModules scratch, string campaign)
    {
        ModuleSet set = ModuleLoader.Load(campaign, [scratch.Root], domains: TalesDomains.Default);
        Assert.Empty(set.Diagnostics);
        return set;
    }


    /// <summary>A game that can be saved and reloaded between any two commands.</summary>
    private sealed class Play
    {
        private readonly TempModules _scratch;
        private readonly string _campaign;
        private ModuleSet _set;

        public Play(TempModules scratch, string campaign, ulong seed = 7)
        {
            _scratch = scratch;
            _campaign = campaign;
            _set = Load(scratch, campaign);
            RuleSet rules = _set.Rules!;
            Runner = new CampaignRunner(rules, CampaignRunner.NewState(rules, rules.Find(Core.Definitions.DefinitionTypes.Campaign, "far:quest", out _)!, [], seed));
            Runner.Begin(DeterministicRandom.Shared);
        }

        public CampaignRunner Runner { get; private set; }

        public List<string> Said { get; } = [];

        public SimulationsState Groups => Runner.State.Domains.Get(SimulationsSection.Instance);

        public string Save => SaveFile.ToJson(Runner.State, _set);

        public List<PlayFact> Do(params string[] commands)
        {
            List<PlayFact> all = [];
            foreach (string command in commands)
            {
                List<PlayFact> facts = Runner.Execute(command, DeterministicRandom.Shared);
                all.AddRange(facts);
                Said.AddRange(facts.OfType<ScriptSaidFact>().Select(fact => fact.Text));
                Assert.DoesNotContain(facts, fact => fact is ScriptFailedFact);
            }

            return all;
        }

        public Play Reload()
        {
            string save = Save;
            _set = Load(_scratch, _campaign);
            List<ModuleDiagnostic> problems = [];
            CampaignState? state = SaveFile.Read(System.Text.Encoding.UTF8.GetBytes(save), "save", _set, problems, []);
            Assert.Empty(problems);
            Runner = new CampaignRunner(_set.Rules!, state!);
            Assert.Equal(save, Save);
            return this;
        }

        public JsonElement State(string simulation, string group) => Groups.Find($"far:{simulation}", group)!.State;
    }

    [Fact]
    public void A_settlement_plans_when_its_food_runs_out_and_a_theft_brings_that_forward()
    {
        using TempModules scratch = new();
        (string campaign, _) = Write(scratch, World);
        Play play = new(scratch, campaign);
        play.Do("settle cellar 300");
        Assert.Equal(30 * Day, play.Groups.Find("far:floors", "cellar")!.NextMs);

        play.Do("rob cellar 100 5", "wait 12d", "food cellar");
        Assert.Equal(20 * Day, play.Groups.Find("far:floors", "cellar")!.NextMs);
        Assert.Equal("150 stored, 80 now", Assert.Single(play.Said));

        play.Reload().Do("wait 18d");
        Assert.Equal(["120:150", "480:0"], play.State("floors", "cellar").GetProperty("log").EnumerateArray().Select(entry => entry.GetString()));
    }

    [Theory]
    [InlineData("a:caravan:5", "b:rival:3", "c:sabotage:4", "caravan")]
    [InlineData("c:caravan:5", "a:rival:3", "b:sabotage:4", "caravan")]
    [InlineData("a:caravan:5", "b:rival:5", "c:sabotage:4", "")]
    [InlineData("a:caravan:5", "b:rival:3", "c:sabotage:10", "")]
    public void What_a_bridge_hears_at_noon_is_settled_once_whoever_sent_it(string one, string two, string three, string crossed)
    {
        using TempModules scratch = new();
        (string campaign, _) = Write(scratch, World);
        Play play = new(scratch, campaign);
        List<GroupTrace> wakes = [];
        play.Do($"bridge {one} {two} {three}");
        play.Groups.Trace = wakes.Add;
        play.Do("wait 1d");

        Assert.Equal(4, wakes.Count);
        Assert.Equal((12 * Hour, 1, "message", 3), (wakes[3].NowMs, wakes[3].Pass, wakes[3].Cause, wakes[3].Messages.Count));
        Assert.All(wakes.Take(3), wake => Assert.Equal((12 * Hour, 0, "planned"), (wake.NowMs, wake.Pass, wake.Cause)));
        Assert.Equal(crossed, string.Join(",", play.State("bridges", "river").GetProperty("crossed").EnumerateArray().Select(who => who.GetString())));
    }

    /// <summary>
    /// Hour 8 of the Underworlds case: iron leaves the mine unless a stop has already arrived. A stop sent
    /// in the same pass comes one pass later, which is too late.
    /// </summary>
    private const string Delivery = """
        const HOUR = 3600000;
        simulation("mines", {
            wake(group) {
                let { iron, sent, stopped, refusals } = group.state;
                const heard = group.messages.length;
                if (heard > 0 && sent) refusals++;
                stopped ||= heard > 0;
                if (!stopped && !sent && group.now >= 8 * HOUR) {
                    send({ simulation: "forges", group: "forge", message: { iron: 3 } });
                    iron -= 3;
                    sent = true;
                }
                return { state: { iron, sent, stopped, refusals }, next: group.planned !== null && group.planned > group.now ? group.planned : null };
            },
        });
        simulation("forges", { wake: (group) => ({ state: { iron: group.state.iron + group.messages.reduce((sum, each) => sum + each.message.iron, 0) } }) });
        simulation("clerks", { wake(group) { send({ simulation: "mines", group: "mine", message: { stop: true } }); return { state: group.state }; } });
        command("found", (words) => {
            op({ op: "start_group", simulation: "mines", group: "mine", state: { iron: 3, sent: false, stopped: false, refusals: 0 }, next: 8 * HOUR });
            op({ op: "start_group", simulation: "forges", group: "forge", state: { iron: 0 } });
            op({ op: "start_group", simulation: "clerks", group: words[1]!, state: { n: 0 }, next: Number(words[2]) * HOUR });
        });
        """;

    private const string DeliverySimulations = """
        "simulations": {
          "mines": { "state": { "record": { "iron": "number", "sent": "boolean", "stopped": "boolean", "refusals": "number" } }, "message": { "record": { "stop": "boolean" } } },
          "forges": { "state": { "record": { "iron": "number" } }, "message": { "record": { "iron": "number" } } },
          "clerks": { "state": { "record": { "n": "number" } } }
        }
        """;

    [Theory]
    [InlineData("found clerk 7", 0, 0)]
    [InlineData("found clerk 8", 3, 1)]
    [InlineData("found zed 8", 3, 1)]
    public void A_stop_already_there_prevents_a_delivery_and_one_in_the_next_pass_is_too_late(string open, int delivered, int refusals)
    {
        using TempModules scratch = new();
        (string campaign, _) = Write(scratch, Delivery, "\"schemas\": {}", DeliverySimulations);
        Play play = new(scratch, campaign);
        play.Do(open, "wait 7h");
        play.Reload().Do("wait 1h");
        play.Reload().Do("wait 1h");
        Assert.Equal(delivered, play.State("forges", "forge").GetProperty("iron").GetInt32());
        Assert.Equal(3 - delivered, play.State("mines", "mine").GetProperty("iron").GetInt32());
        Assert.Equal(refusals, play.State("mines", "mine").GetProperty("refusals").GetInt32());
    }

    /// <summary>
    /// Three floors due at noon in this order: early keeps, broken fails while its module is broken, and late
    /// waits for it. Broken asks for the gate, and its reply says whether it got it.
    /// </summary>
    private static string Gate(bool broken, long hour = Hour) => $$"""
        const HOUR = {{hour}};
        simulation("floors", {
            wake(group) {
                const { log, asked } = group.state;
                const roll = group.roll(1000);
                const replies = group.replies.map((reply) => `${reply.request}:${reply.ok}:${reply.reason}`);
                {{(broken ? "if (group.id === \"broken\" && !asked) throw new Error(\"no such stair\");" : "")}}
                if (group.id === "broken" && !asked) group.request("gate", { action: "far:take_gate", args: { who: "broken" } });
                if (group.id === "alpha" && !asked) group.request("nobody", { op: "stop_group", simulation: "floors", group: "nobody" });
                return { state: { asked: true, log: [...log, `${group.due / HOUR}/${group.now / HOUR}:${roll}:${replies.join()}:${group.messages.length}`] } };
            },
        });
        exportAction("take_gate", (args, state) => {
            if (state.holder !== "") return `${state.holder} already has the gate`;
            set("holder", args.who);
            set("moves", state.moves + 1);
            return;
        });
        command("seize", (words) => { action("far:take_gate", { who: words[1]! }); });
        command("nudge", (words) => { send({ simulation: "floors", group: words[1]!, message: { n: 1 } }); });
        command("found", () => {
            for (const id of ["broken", "early", "late"]) {
                op({ op: "start_group", simulation: "floors", group: id === "early" ? "alpha" : id, state: { asked: false, log: [] }, next: 12 * HOUR });
            }
        });
        timer("bell", (state) => { say(`bell ${(read("campaign.game_ms") as number) / HOUR}`); });
        command("bell", () => { after(18 * HOUR, "bell"); });
        timer("doze", () => {
            op({ op: "advance_time", minutes: 10 * HOUR / 60000, reason: "doze" });
        });
        on("clock.jumped", (event, state) => { if (event.reason === "doze") set("holder", `${state.holder}${event.reason}@${event.game_ms / HOUR};`); });
        command("doze", () => { after(6 * HOUR, "doze"); });
        """;

    private const string GateSimulations = """
        "simulations": { "floors": { "state": { "record": { "asked": "boolean", "log": { "list": "string" } } }, "message": { "record": { "n": "number" } } } }
        """;

    private const string GateScripts = """
        "state": { "holder": "", "moves": 0 },
        "exports": { "actions": { "take_gate": { "params": { "who": "string" } } } },
        """;

    private static (string Campaign, string ScriptPath) WriteGate(TempModules scratch, bool broken, long hour = Hour) =>
        Write(scratch, Gate(broken, hour), "\"schemas\": {}", GateSimulations, GateScripts);

    private static string LogOf(Play play, string group) =>
        string.Join(" | ", play.State("floors", group).GetProperty("log").EnumerateArray().Select(entry => entry.GetString()));

    [Theory]
    [InlineData("wait 20h", Hour)]
    [InlineData("wait 20s", 1000)]
    public void A_failed_wake_stops_time_and_a_retry_after_a_fix_ends_as_if_it_had_never_failed(string wait, long hour)
    {
        using TempModules scratch = new();
        (string campaign, string script) = WriteGate(scratch, broken: false, hour);
        Play whole = new(scratch, campaign);
        whole.Do("found", "bell", wait);

        File.WriteAllText(script, Gate(broken: true, hour));
        Compile(scratch, campaign);
        Play play = new(scratch, campaign);
        List<PlayFact> facts = play.Do("found", "bell", wait);
        GroupFailedFact failed = Assert.Single(facts.OfType<GroupFailedFact>());
        Assert.Contains("no such stair", failed.Cause);
        Assert.Equal(12 * hour, play.Runner.State.Time.GameMs);
        Assert.Equal("", LogOf(play, "late"));
        Assert.NotEqual("", LogOf(play, "alpha"));
        Assert.Single(play.Groups.Find("far:floors", "alpha")!.Inbox);
        Assert.Empty(play.Said);

        // The world stays as it was: it can be looked at, and nothing else runs, changes or counts.
        string stopped = play.Save;
        foreach (string refused in new[] { "seize player", "wait 1h", "forward", "nudge late", "tick 5", "simulation bring_back far:floors broken" })
        {
            Assert.Contains("time stopped", Assert.Single(play.Do(refused).OfType<RefusedFact>()).Reason);
        }

        Assert.Empty(play.Do("status", "look", "simulation", "help").OfType<RefusedFact>());
        Assert.Empty(play.Runner.Advance(100, DeterministicRandom.Shared));
        Assert.Equal(stopped, play.Save);

        // Retrying without a fix fails the same way, and leaves the same moment.
        play.Reload().Do("simulation retry");
        Assert.Equal(stopped, play.Save);

        File.WriteAllText(script, Gate(broken: false, hour));
        Compile(scratch, campaign);
        play.Reload().Do("simulation retry");
        Assert.False(play.Runner.TimeStopped);
        Assert.Equal(whole.Save, play.Save);
        Assert.Equal(["bell 18"], play.Said);
        Assert.Matches("^12/12:[0-9]+::0 \\| 12/12:[0-9]+:nobody:false:far:floors has no group \"nobody\".:0$", LogOf(play, "alpha"));
    }

    [Theory]
    [InlineData("wait 20h", Hour)]
    [InlineData("wait 20s", 1000)]
    public void A_jump_made_by_a_timer_and_stopped_by_a_failed_wake_still_arrives_once(string wait, long hour)
    {
        using TempModules scratch = new();
        (string campaign, string script) = WriteGate(scratch, broken: false, hour);
        Play whole = new(scratch, campaign);
        whole.Do("found", "doze", wait);
        Assert.Contains("doze@16;", whole.Save);

        File.WriteAllText(script, Gate(broken: true, hour));
        Compile(scratch, campaign);
        Play play = new(scratch, campaign);
        play.Do("found", "doze", wait);
        Assert.Equal(12 * hour, play.Runner.State.Time.GameMs);
        Assert.DoesNotContain("doze@", play.Save);

        File.WriteAllText(script, Gate(broken: false, hour));
        Compile(scratch, campaign);
        play.Reload().Do("simulation retry");
        Assert.Equal(30 * hour, play.Runner.State.Time.GameMs);
        Assert.Equal(whole.Save, play.Save);
    }

    /// <summary>
    /// A session in the Game where a wake fails in the middle of a frame, or of a typed wait. Its recording
    /// replays to the same failure, and through the set aside to the same end.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void A_recorded_session_replays_through_a_failed_wake(bool typedWait, bool setAside)
    {
        using TempModules scratch = new();
        (string campaign, _) = WriteGate(scratch, broken: true, hour: 101);
        Compile(scratch, Path.Combine(scratch.Root, "tiny-rules"));
        string packsDir = Path.Combine(scratch.Root, "packs");
        Directory.CreateDirectory(packsDir);
        List<string> packs = new[] { "tiny-rules", "tiny-art", "far" }
            .Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch, Path.Combine(packsDir, id + ".rpak")))
            .ToList();
        string? logPath = null;
        string gameSave = "";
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
                PlayCommand(session, engine, "found");
                Frames(session, engine, 5);
                if (typedWait)
                {
                    PlayCommand(session, engine, "wait 1500ms");
                }

                Frames(session, engine, 120);
                Assert.True(session.Runner!.TimeStopped);
                Assert.True(session.HoldsWorld);
                Assert.Equal(12 * 101, session.Runner.State.Time.GameMs);
                Assert.StartsWith("Time stopped at ", Watched(session, engine).TimeStopped, StringComparison.Ordinal);
                if (setAside)
                {
                    PlayCommand(session, engine, "simulation set_aside");
                    Assert.False(session.Runner.TimeStopped);
                    Frames(session, engine, 30);
                    PlayCommand(session, engine, "seize player");
                    PlayCommand(session, engine, "simulation bring_back far:floors late");
                    Frames(session, engine, 3);
                    Assert.Null(Watched(session, engine).TimeStopped);
                }

                session.Recorder.Flush(session);
                gameSave = SaveFile.ToJson(session.Runner.State, session.Set!);
            });
        }

        string scriptPath = Path.Combine(scratch.Root, "replay.script");
        (int code, string text) = Cli(scratch, "replay", "export", logPath!, "--out", scriptPath, "--json");
        Assert.True(code == TalesCli.Ok, text);
        (code, text) = Cli(scratch, "play", "--campaign", packs[2], "--modules", packsDir, "--seed", "42", "--script", scriptPath, "--save", "replayed.json");
        Assert.True(code == (setAside ? TalesCli.Ok : TalesCli.Invalid), text);
        string replayed = File.ReadAllText(Path.Combine(scratch.Root, "replayed.json"));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(gameSave)!["sections"], JsonNode.Parse(replayed)!["sections"]), $"{File.ReadAllText(scriptPath)}\ngame:\n{gameSave}\nreplayed:\n{replayed}");
    }

    /// <summary>What <c>tales replay watch</c> sees of the game after a step; it ends with a failure if time is stopped after the last.</summary>
    private static ReplayCommand.WatchStateSnapshot Watched(GameSession session, IEngineContext engine) =>
        ReplayCommand.ReadWatchState(new TalesDebugModule(session, engine, () => { }).Observe(ReplayCommand.WatchSections).Message);

    private static void PlayCommand(GameSession session, IEngineContext engine, string command) =>
        Input(session, engine, new { action = "play", command });

    private static void Input(GameSession session, IEngineContext engine, object payload)
    {
        using JsonDocument input = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        GameCommands.Run(session, engine, input.RootElement);
    }

    private static void Frames(GameSession session, IEngineContext engine, int frames)
    {
        for (int frame = 0; frame < frames; frame++)
        {
            session.AdvanceClock(engine, 1, 1.0 / 60.0);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_group_set_aside_comes_back_late_and_its_request_is_refused_once(bool reload)
    {
        using TempModules scratch = new();
        (string campaign, string script) = WriteGate(scratch, broken: true);
        Play play = new(scratch, campaign);
        play.Do("found", "wait 13h", "simulation set_aside");
        Assert.Equal(13 * Hour, play.Runner.State.Time.GameMs);
        Assert.NotEqual("", LogOf(play, "late"));
        play.Do("nudge broken", "wait 1h", "seize player");
        Assert.Equal("", LogOf(play, "broken"));

        File.WriteAllText(script, Gate(broken: false));
        Compile(scratch, campaign);
        play.Reload().Do("wait 6h", "simulation bring_back far:floors broken");
        if (reload)
        {
            play.Reload();
        }

        play.Do("wait 2h");
        string[] log = LogOf(play, "broken").Split(" | ");
        Assert.Equal(2, log.Length);
        Assert.Matches("^12/20:[0-9]+::1$", log[0]);
        Assert.Matches("^20/20:[0-9]+:gate:false:player already has the gate:0$", log[1]);
        Assert.Contains("\"holder\": \"player\"", play.Save);
        Assert.Contains("\"moves\": 1", play.Save);
        Assert.Contains("isn't set aside", Assert.Single(play.Do("simulation bring_back far:floors broken").OfType<RefusedFact>()).Reason);
    }

    [Fact]
    public void Play_and_sim_world_stop_at_a_failed_wake_exit_with_a_failure_and_save_it()
    {
        using TempModules scratch = new();
        (string campaign, _) = WriteGate(scratch, broken: true);
        scratch.Write("open.txt", "found\nwait 20h\nseize player\n");
        (int code, string text) = Cli(scratch, "play", "--campaign", campaign, "--script", "open.txt", "--save", "noon.json");
        Assert.Equal(TalesCli.Invalid, code);
        Assert.Contains("simulation.failed", text);
        Assert.Contains("no such stair", text);
        Assert.DoesNotContain("> seize player", text);

        (code, text) = Cli(scratch, "sim", "world", campaign, "--load", "noon.json", "--days", "1");
        Assert.Equal(TalesCli.Invalid, code);
        Assert.Contains("time stopped", text);
        Assert.True(File.Exists(Path.Combine(scratch.Root, "failed-wake.json")));

        scratch.Write("aside.txt", "simulation set_aside\nseize player\n");
        (code, text) = Cli(scratch, "play", "--campaign", campaign, "--load", "noon.json", "--script", "aside.txt", "--fail-on-refusal");
        Assert.True(code == TalesCli.Ok, text);
    }

    [Fact]
    public void At_one_moment_timers_run_then_every_group_due_and_then_what_they_sent()
    {
        using TempModules scratch = new();
        (string campaign, _) = Write(
            scratch,
            """
            simulation("ones", { wake(group) {
                say(`${group.id}${group.messages.length}`);
                if (group.id === "a" && group.messages.length === 0) {
                    send({ simulation: "ones", group: "a", message: { n: 1 } });
                }
                return { state: group.state };
            } });
            timer("chime", () => { say("chime"); });
            command("found", () => { for (const id of ["a", "b", "c"]) op({ op: "start_group", simulation: "ones", group: id, state: { n: 0 }, next: 5000 }); after(5000, "chime"); });
            """,
            "\"schemas\": {}",
            """ "simulations": { "ones": { "state": { "record": { "n": "number" } }, "message": { "record": { "n": "number" } } } } """);
        foreach (string wait in new[] { "wait 1m", "wait 60s" })
        {
            Play play = new(scratch, campaign);
            play.Do("found", wait);
            Assert.Equal(["chime", "a0", "b0", "c0", "a1"], play.Said);
        }
    }

    [Fact]
    public void Groups_that_answer_each_other_at_one_moment_forever_are_a_failed_wake()
    {
        using TempModules scratch = new();
        (string campaign, _) = Write(
            scratch,
            """
            simulation("echoes", { wake(group) { send({ simulation: "echoes", group: group.id === "a" ? "b" : "a", message: { n: 1 } }); return { state: { n: group.state.n + 1 } }; } });
            command("found", () => { for (const id of ["a", "b"]) op({ op: "start_group", simulation: "echoes", group: id, state: { n: 0 }, ...(id === "a" ? { next: 3600000 } : {}) }); });
            """,
            "\"schemas\": {}",
            """ "simulations": { "echoes": { "state": { "record": { "n": "number" } }, "message": { "record": { "n": "number" } } } } """);
        Play play = new(scratch, campaign);
        Assert.Contains("didn't settle in 100 passes", Assert.Single(play.Do("found", "wait 2h").OfType<GroupFailedFact>()).Cause);
        Assert.Equal(100, play.State("echoes", "a").GetProperty("n").GetInt32() + play.State("echoes", "b").GetProperty("n").GetInt32());
        play.Reload().Do("simulation set_aside");
        Assert.Equal(2 * Hour, play.Runner.State.Time.GameMs);
    }

    private const string Busy = """
        const HOUR = 3600000;
        simulation("bands", {
            wake(group) {
                const heard = group.messages.reduce((sum, each) => sum + each.message.n, 0);
                const replies = group.replies.filter((reply) => reply.ok).length;
                const leg = group.state.leg + (group.now >= group.state.arrives ? 1 : 0);
                const arrives = group.now >= group.state.arrives ? group.now + group.draw(`journey:${leg}`, 5, 40) * HOUR + 7 : group.state.arrives;
                if (leg !== group.state.leg) {
                    send({ simulation: "bands", group: `band_${group.roll(4)}`, at: group.now + group.roll(3) * HOUR, message: { n: group.roll(6) } });
                    group.request("tally", { action: "far:tally", args: { n: heard + 1 } });
                }
                return { state: { leg, arrives, heard: group.state.heard + heard, replies: group.state.replies + replies }, next: arrives };
            },
        });
        exportAction("tally", (args, state) => {
            if (state.total % 5 === 4) { set("total", state.total + 2); return "not now"; }
            set("total", state.total + args.n);
            after(1000 * args.n, "tick", { payload: args.n });
            return;
        });
        timer("tick", (state) => { set("ticks", state.ticks * 31 % 9973 + roll(100)); });
        command("found", () => {
            for (let id = 1; id <= 4; id++) op({ op: "start_group", simulation: "bands", group: `band_${id}`, state: { leg: 0, arrives: id * HOUR, heard: 0, replies: 0 }, next: id * HOUR });
        });
        """;

    private const string BusySimulations = """
        "simulations": { "bands": { "state": { "record": { "leg": "number", "arrives": "number", "heard": "number", "replies": "number" } }, "message": { "record": { "n": "number" } } } }
        """;

    private const string BusyScripts = """
        "state": { "total": 0, "ticks": 1 },
        "exports": { "actions": { "tally": { "params": { "n": "number" } } } },
        """;

    /// <summary>
    /// Hour 1 asks for two hours and plans hour 2. The clock can't move before the answer comes, so the answer
    /// is a refusal at hour 1, whichever way the time was asked for, and hour 2 comes after it.
    /// </summary>
    [Theory]
    [InlineData("{ op: \"advance_time\", hours: 2 }", false)]
    [InlineData("{ op: \"apply\", do: { op: \"advance_time\", hours: \"2\" } }", false)]
    [InlineData("{ op: \"travel\", area: \"far:hall\", entry: \"start\", days: 1 }", false)]
    [InlineData("{ action: \"far:doze\", args: {} }", true)]
    public void A_request_cant_pass_time_before_its_reply_comes(string wanted, bool ok)
    {
        using TempModules scratch = new();
        (string campaign, _) = Write(scratch, $$"""
            const HOUR = 3600000;
            exportAction("doze", () => { op({ op: "advance_time", hours: 2 }); });
            simulation("clerks", { wake(group) {
                if (group.now === HOUR && group.replies.length === 0) group.request("doze", {{wanted}});
                return { state: { log: [...group.state.log, `${group.now / HOUR}:${group.replies.map((reply) => reply.ok).join()}`] }, next: group.now < 2 * HOUR ? 2 * HOUR : undefined };
            } });
            command("found", () => { op({ op: "start_group", simulation: "clerks", group: "clerk", state: { log: [] }, next: HOUR }); });
            """, "\"schemas\": {}", "\"simulations\": { \"clerks\": { \"state\": { \"record\": { \"log\": { \"list\": \"string\" } } } } }", "\"exports\": { \"actions\": { \"doze\": {} } },");
        Play play = new(scratch, campaign);
        play.Runner.Execute("found", DeterministicRandom.Shared);
        play.Runner.Execute("wait 3h", DeterministicRandom.Shared);
        Assert.Equal(3 * Hour, play.Runner.State.Time.GameMs);
        Assert.Equal(["1:", $"1:{(ok ? "true" : "false")}", "2:"], play.State("clerks", "clerk").GetProperty("log").EnumerateArray().Select(entry => entry.GetString()));
    }

    /// <summary>A timer due at hour 6 jumps ten hours, over the ends of the pieces a split makes; the day asked for still passes in full.</summary>
    [Fact]
    public void Check_splits_passes_the_same_time_when_a_timer_jumps_on_the_way()
    {
        const string dozing = """
            const HOUR = 3600000;
            timer("doze", () => { op({ op: "advance_time", hours: 10 }); });
            simulation("clerks", { wake: (group) => ({ state: { n: group.state.n + 1 }, next: group.now + 5 * HOUR }) });
            command("found", () => {
                after(6 * HOUR, "doze");
                op({ op: "start_group", simulation: "clerks", group: "clerk", state: { n: 0 }, next: 5 * HOUR });
            });
            """;
        using TempModules scratch = new();
        (string campaign, string script) = Write(scratch, dozing, "\"schemas\": {}", "\"simulations\": { \"clerks\": { \"state\": { \"record\": { \"n\": \"number\" } }, \"message\": { \"record\": { \"n\": \"number\" } } } }");
        scratch.Write("found.txt", "found\n");
        (int code, string text) = Cli(scratch, "play", "--campaign", campaign, "--script", "found.txt", "--save", "start.json");
        Assert.True(code == TalesCli.Ok, text);
        (code, text) = Cli(scratch, "sim", "world", campaign, "--load", "start.json", "--days", "1", "--check-splits");
        Assert.True(code == TalesCli.Ok, text);
        Assert.Contains("6 wakes", text);

        // Only shorter waits end at hour 22, twelve hours of waiting in.
        File.WriteAllText(script, dozing + """

            on("clock.jumped", () => { if (Number(read("campaign.game_ms")) >= 22 * HOUR) send({ simulation: "clerks", group: "clerk", message: { n: 1 } }); });
            """);
        Compile(scratch, campaign);
        (code, text) = Cli(scratch, "sim", "world", campaign, "--load", "start.json", "--days", "1", "--check-splits");
        Assert.True(code == TalesCli.Invalid, text);
        Assert.Contains("(79200000 ms), when far:clerks \"clerk\" woke", text);
    }

    [Fact]
    public void Check_splits_passes_thirty_days_and_names_the_first_moment_of_a_planted_difference()
    {
        using TempModules scratch = new();
        (string campaign, string script) = Write(scratch, Busy, "\"schemas\": {}", BusySimulations, BusyScripts);
        scratch.Write("found.txt", "found\n");
        (int code, string text) = Cli(scratch, "play", "--campaign", campaign, "--script", "found.txt", "--save", "start.json");
        Assert.True(code == TalesCli.Ok, text);
        (code, text) = Cli(scratch, "sim", "world", campaign, "--load", "start.json", "--days", "30", "--check-splits");
        Assert.True(code == TalesCli.Ok, text);
        Assert.Contains("the same as in one jump: smaller jumps, uneven jumps, saves and reloads, pauses for work, each saved and reloaded, clock steps around each wake", text);

        // How far the clock has gone in steps since the last jump is what a script may not depend on.
        File.WriteAllText(script, Busy + """

            on("clock.jumped", () => { if (group_value("bands", "band_1", "leg")! >= 3) send({ simulation: "bands", group: "band_1", message: { n: 1 } }); });
            """);
        Compile(scratch, campaign);
        (code, text) = Cli(scratch, "sim", "world", campaign, "--load", "start.json", "--days", "30", "--check-splits");
        Assert.Equal(TalesCli.Invalid, code);
        Assert.Matches(@"error: one jump and smaller jumps differ first at .* \([0-9]+ ms\)", text);
    }

    [Fact]
    public void A_draw_for_one_purpose_is_the_same_whatever_else_wakes_or_rolls()
    {
        using TempModules scratch = new();
        (string campaign, _) = Write(
            scratch,
            """
            simulation("roads", { wake(group) {
                for (let extra = 0; extra < group.messages.length; extra++) group.roll(6);
                const delays = [2, 1, 1].map((leg) => group.draw(`trip:${leg}`, -3, 40));
                return { state: { delays: [...group.state.delays, delays.join()] } };
            } });
            command("found", () => { op({ op: "start_group", simulation: "roads", group: "north", state: { delays: [] }, next: 3600000 }); });
            command("nudge", () => { send({ simulation: "roads", group: "north", message: { n: 1 } }); });
            """,
            "\"schemas\": {}",
            """ "simulations": { "roads": { "state": { "record": { "delays": { "list": "string" } } }, "message": { "record": { "n": "number" } } } } """);
        Play play = new(scratch, campaign);
        play.Do("found", "nudge", "wait 1h", "nudge", "nudge", "wait 1h");
        List<string> delays = play.State("roads", "north").GetProperty("delays").EnumerateArray().Select(entry => entry.GetString()!).ToList();
        Assert.Equal(2, delays.Count);
        Assert.Single(delays.Distinct());
        string[] legs = delays[0].Split(',');
        Assert.Equal(legs[1], legs[2]);
    }

    [Theory]
    [InlineData("return { state: { n: 1 }, next: group.now };", "isn't later than now")]
    [InlineData("return { state: { n: \"x\" } } as never;", "state.n")]
    [InlineData("return { state: { n: 1 }, nxt: 5 } as never;", "unknown property 'nxt'")]
    [InlineData("op({ op: \"stop_group\", simulation: \"far:ones\", group: \"one\" }); return { state: { n: 1 } };", "group.request")]
    [InlineData("while (true) { }", "statement")]
    public void A_wake_that_breaks_the_contract_fails_with_the_reason(string body, string reason)
    {
        using TempModules scratch = new();
        (string campaign, _) = Write(
            scratch,
            $$"""
            simulation("ones", { wake(group) { send({ simulation: "ones", group: "two", message: { n: 1 } }); {{body}} } });
            command("found", () => { for (const id of ["one", "two"]) op({ op: "start_group", simulation: "ones", group: id, state: { n: 0 }, ...(id === "one" ? { next: 5 } : {}) }); });
            """,
            "\"schemas\": {}",
            """ "simulations": { "ones": { "state": { "record": { "n": "number" } }, "message": { "record": { "n": "number" } } } } """);
        Play play = new(scratch, campaign);
        Assert.Contains(reason, Assert.Single(play.Do("found", "wait 1h").OfType<GroupFailedFact>()).Cause);
        Assert.Empty(play.Groups.Find("far:ones", "two")!.Inbox);
        Assert.Equal(0, play.State("ones", "one").GetProperty("n").GetInt32());
    }
}
