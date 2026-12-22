using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;
using RustyTales.Sdk.Simulations;

namespace RustyTales.Tests;

/// <summary>
/// Groups that direct people off screen and hand them back (#12121): one group at a time says where someone goes, their
/// wounds, belongings and party stay as they are, and whoever is still directed isn't there when the player comes.
/// </summary>
public sealed class ClaimsTests
{
    private const long Minute = 60_000;
    private const long Hour = 60 * Minute;

    /// <summary>
    /// A director does what it is told: a message holds operations to ask for, and <c>greet</c> what to ask for when the
    /// player arrives. It writes down everything it hears.
    /// </summary>
    private const string Script = """
        type Ops = GroupRequest[];
        simulation("directors", {
            wake(group) {
                if (read("vars.broken")) throw new Error("lost the map");
                let { log, greet, asked } = group.state;
                const at = Math.floor(group.now / 60000);
                log = [...log,
                    ...group.news.map((news) => `${at} ${[news.kind, news.area, ...news.characters, ...news.parties].filter((part) => part !== null).join(" ")}`),
                    ...group.replies.map((reply) => `${at} ${reply.ok ? "ok" : reply.reason}`)];
                const ask = (wanted: Ops) => wanted.forEach((one) => group.request(`ask ${++asked}`, one));
                for (const { message } of group.messages) {
                    if (message.kind === "ask") ask(JSON.parse(message.ops) as Ops);
                    if (message.kind === "deliver" && group.news.length === 0) ask(JSON.parse(message.ops) as Ops);
                    if (message.kind === "greet") greet = message.ops;
                }
                if (greet !== "" && group.news.some((news) => news.kind === "player_arrived")) {
                    ask(JSON.parse(greet) as Ops);
                    greet = "";
                }
                return { state: { log, greet, asked }, next: group.planned !== null && group.planned > group.now ? group.planned : null };
            },
        });
        command("found", (words) => { op({ op: "start_group", simulation: "directors", group: words[1]!, state: { log: [], greet: "", asked: 0 }, areas: words.slice(2) as Ids["area"][] }); });
        command("end", (words) => { op({ op: "stop_group", simulation: "directors", group: words[1]! }); });
        // The command line keeps no quotation marks, so the tests write ~ for them.
        const rest = (words: readonly string[], from: number) => words.slice(from).join(" ").split("~").join("\"");
        command("order", (words) => { send({ simulation: "directors", group: words[1]!, message: { kind: "ask", ops: rest(words, 2) } }); });
        command("later", (words) => { send({ simulation: "directors", group: words[1]!, at: Number(words[2]) * 60000, message: { kind: "ask", ops: rest(words, 3) } }); });
        command("deliver", (words) => { send({ simulation: "directors", group: words[1]!, at: Number(words[2]) * 60000, message: { kind: "deliver", ops: rest(words, 3) } }); });
        command("greet", (words) => { send({ simulation: "directors", group: words[1]!, message: { kind: "greet", ops: rest(words, 2) } }); });
        command("do", (words) => { op(JSON.parse(rest(words, 1)) as Operation); });
        command("people", (words) => { const all = group_people("directors", words[1]!); say(all === null ? "none" : [...all.characters, ...all.parties].join(" ")); });
        command("director", (words) => { const it = words[1]!.includes(".party.") ? party(words[1]!).director : character(words[1]!).director; say(it === null ? "nobody" : `${it.simulation} ${it.group} ${it.timers}`); });
        command("gather", (words) => {
            for (const name of ["mira", "osk", "tomas"]) op({ op: "create_character", definition: "far:porter", key: name });
            op({ op: "create_party", key: "crew", name: "Crew", members: ["mira", "osk", "tomas"].map((name) => `far.porter.${name}`), position: words[1] ? { area: words[1] as Ids["area"], at: [1, 0] } : null });
        });
        command("person", (words) => { op({ op: "create_character", definition: "far:porter", key: words[1]!, position: words[2] ? { area: words[2] as Ids["area"], at: [Number(words[3] ?? 1), 0] } : null }); });
        command("on", (words) => { op({ op: "apply", creature: words[1]!, do: JSON.parse(rest(words, 2)) as InlineOp }); });
        command("gate-of", (words) => { say(items_in(words[1]!).filter((copy) => copy.local_id === "gate").map((copy) => `${copy.state.serial}`).join(" ")); });
        command("place-of", (words) => { say(items_in(`character:${words[1]!}`).find((copy) => copy.local_id === "gate")!.place); });
        command("area-of", (words) => { say(String(character(words[1]!).position?.area)); });
        command("where", (words) => { say(String(character(words[1]!).position?.x)); });
        command("kindle", (words) => { const torch = items_in(words[1]!).find((copy) => copy.local_id === "torch")!; op({ op: "apply_systemic_condition", condition: "far:lit", target: torch.place, duration_ms: Number(words[2]) * 60000 }); });
        exportAction("release", (args) => { op({ op: "hand_over", character: args.who }); return undefined; });
        on("area.entered", (entered) => {
            const there = characters({ area: entered.area }).map((one) => one.id.split(".").pop()).sort();
            say(`entered ${entered.area}: ${there.join(" ")}`);
        });
        """;

    private const string Mira = "far.porter.mira";
    private const string Osk = "far.porter.osk";
    private const string Tomas = "far.porter.tomas";
    private const string Crew = "far.party.crew";

    private static string Write(TempModules scratch)
    {
        scratch.Module("tiny-rules", "ruleset");
        scratch.Write(Path.Combine("tiny-rules", "core.json"), """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "min": "0", "max": "10" },
              { "type": "stimulus", "id": "smoke", "name": "Smoke" },
              { "type": "action", "id": "slap", "name": "Slap", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "amount": "1" }] },
              { "type": "combat", "id": "fight", "name": "Fight", "round_seconds": 3, "track": "hp", "defeated": "self.hp <= 2", "dead": "self.hp <= 0",
                "initiative": "self.str", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "budget": [{ "id": "action", "per_turn": 1 }] }
            ]
            """);
        scratch.Module("tiny-art", "assets");
        string directory = scratch.Manifest("far", """
            {
              "format": 1, "id": "far", "kind": "campaign", "version": "0.1.0", "title": "Far",
              "requires": [{ "id": "tiny-rules", "version": "^0.1.0" }, { "id": "tiny-art", "version": "^0.1.0" }], "provenance": "Test.",
              "schemas": {
                "Director": { "record": { "log": { "list": "string" }, "greet": "string", "asked": "number" } },
                "Order": { "tagged": { "tag": "kind", "variants": { "ask": { "ops": "string" }, "greet": { "ops": "string" }, "deliver": { "ops": "string" } } } }
              },
              "scripts": { "files": ["scripts/far.ts"], "exports": { "actions": { "release": { "description": "Lets someone go.", "params": { "who": "string" } } } }, "simulations": { "directors": { "state": "Director", "message": "Order" } } }
            }
            """);
        scratch.Write(Path.Combine("far", "campaign.json"), """
            [
              { "type": "variable", "id": "broken", "scope": "campaign", "value_type": "boolean", "initial": "false" },
              { "type": "item_state", "id": "serial", "value_type": "text", "initial": "\"\"", "description": "The number stamped on it." },
              { "type": "item", "id": "gate", "name": "Sluice gate", "kind": "gear", "cost": 1, "currency": "tiny-rules:gold", "weight": 1, "state": { "serial": "\"\"" } },
              { "type": "item", "id": "torch", "name": "Torch", "kind": "gear", "cost": 1, "currency": "tiny-rules:gold", "weight": 1 },
              { "type": "condition", "id": "lit", "name": "Lit", "after_ms": 60000 },
              { "type": "condition", "id": "dazed", "name": "Dazed", "after_ms": 7200000 },
              { "type": "condition", "id": "mending", "name": "Mending", "outside_combat": "continue", "each_turn": [{ "op": "heal", "track": "tiny-rules:hp", "amount": "1" }] },
              { "type": "condition", "id": "by_steps", "name": "By steps" },
              { "type": "condition", "id": "by_days", "name": "By days" },
              { "type": "condition", "id": "by_clock", "name": "By the clock" },
              { "type": "condition", "id": "by_calendar", "name": "By the calendar" },
              { "type": "condition", "id": "smoking", "name": "Smoking", "every_minutes": 60, "emit": [{ "stimulus": "tiny-rules:smoke", "amount": 1, "to": "contents" }] },
              { "type": "item", "id": "satchel", "name": "Satchel", "kind": "gear", "cost": 1, "currency": "tiny-rules:gold", "weight": 1, "container": { "spaces": 4 } },
              { "type": "body", "id": "person", "name": "Person", "faction": "folk", "step_ms": 300, "turn_ms": 100 },
              { "type": "body", "id": "hero_body", "name": "Hero", "faction": "party", "step_ms": 300, "turn_ms": 100 },
              { "type": "tactics", "id": "camp_tactics", "area": "camp", "people": { "body": "person" }, "factions": { "folk": {}, "party": {} }, "bodies": [{ "id": "party", "body": "hero_body", "party": true }] },
              { "type": "character", "id": "miller", "name": "Miller", "vitals": { "tracks": { "hp": { "current": 6 } } }, "position": { "area": "mill", "at": [0, 0] },
                "behavior": { "movement": "still", "schedule": [{ "when": "campaign.hour >= 12", "at": [2, 0] }, { "when": "campaign.hour < 12", "at": [1, 0] }] } },
              { "type": "character", "id": "porter", "name": "Porter", "vitals": { "tracks": { "hp": { "current": 6 } } } },
              { "type": "character", "id": "hero", "name": "Hero", "vitals": { "tracks": { "hp": { "current": 10 } } }, "combat": { "actions": [{ "action": "tiny-rules:slap" }] } },
              { "type": "encounter", "id": "thieves", "name": "Thieves", "members": [{ "character": "porter", "count": 1 }] },
              { "type": "event", "id": "scrap", "kind": "combat", "encounter": "thieves", "combat": "tiny-rules:fight" },
              { "type": "event", "id": "walk", "kind": "travel", "area": "sluice", "entry": "start", "days": 1 },
              { "type": "event", "id": "back", "kind": "travel", "area": "camp", "entry": "start", "days": 1 },
              { "type": "event", "id": "door", "kind": "teleport", "area": "sluice", "entry": "start" },
              { "type": "event", "id": "visit", "kind": "teleport", "area": "mill", "entry": "start" },
              { "type": "event", "id": "home", "kind": "teleport", "area": "camp", "entry": "start" },
              { "type": "area", "id": "camp", "name": "Camp", "clock": { "mode": "real_time" }, "map": ["+--+--+--+--+", "|           |", "+--+--+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } } },
              { "type": "area", "id": "sluice", "name": "Sluice", "clock": { "mode": "real_time" }, "map": ["+--+--+--+--+", "|           |", "+--+--+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } } },
              { "type": "area", "id": "mill", "name": "Mill", "clock": { "mode": "real_time" }, "map": ["+--+--+--+--+", "|           |", "+--+--+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } } },
              { "type": "campaign", "id": "quest", "name": "Quest", "clock": { "mode": "real_time" }, "start": { "area": "camp", "entry": "start" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero"], "inventory": { "shared": false } }
            ]
            """);
        scratch.Write(Path.Combine("far", "scripts", "far.ts"), Script);
        using StringWriter output = new();
        int code = TalesCli.Run(["module", "validate", directory], output, scratch.Root, null);
        Assert.True(code == TalesCli.Ok, output.ToString());
        return directory;
    }

    private sealed class Play : IDisposable
    {
        private readonly TempModules _scratch = new();
        private readonly string _directory;
        private readonly ModuleSet _set;

        public Play()
        {
            _directory = Write(_scratch);
            _set = ModuleLoader.Load(_directory, [_scratch.Root], domains: TalesDomains.Default);
            Assert.Empty(_set.Diagnostics);
            RuleSet rules = _set.Rules!;
            Definition campaign = rules.Find(DefinitionTypes.Campaign, "far:quest", out _)!;
            Runner = new CampaignRunner(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 7));
            Runner.Begin(DeterministicRandom.Shared);
        }

        public CampaignRunner Runner { get; private set; }

        public RuleSet Rules => _set.Rules!;

        /// <summary>Runs <c>tales sim world</c> from here on.</summary>
        public (int Code, string Output) SimWorld(params string[] more)
        {
            _scratch.Write("from-here.json", Save);
            using StringWriter output = new();
            return (TalesCli.Run(["sim", "world", _directory, "--load", Path.Combine(_scratch.Root, "from-here.json"), .. more], output, _scratch.Root, null), output.ToString());
        }

        public string Save => SaveFile.ToJson(Runner.State, _set);

        public SimulationsState Groups => Runner.State.Domains.Get(SimulationsSection.Instance);

        /// <summary>What a director has heard, one line each.</summary>
        public string[] Log(string group) => [.. Groups.Find("far:directors", group)!.State.GetProperty("log").EnumerateArray().Select(line => line.GetString()!)];

        /// <summary>Whether directors fail when they wake.</summary>
        public bool Broken
        {
            set => Runner.State.Variables["broken"] = Kernel.Expressions.Value.Of(value);
        }

        public Character Who(string id) => Runner.State.Characters.AllCharacters.Find(id)!;

        public decimal Hp(string id) => Who(id).Tracks["hp"].Current!.Value;

        /// <summary>Runs one command, <c>reload</c> or <c>run EVENT</c>, and returns what was said or refused.</summary>
        public string Say(string command)
        {
            if (command == "reload")
            {
                string save = Save;
                List<ModuleDiagnostic> problems = [];
                CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(save), "save", _set, problems, []);
                Assert.Empty(problems);
                Runner = new CampaignRunner(_set.Rules!, state!);
                Assert.Equal(save, Save);
                return "";
            }

            List<PlayFact> facts = command.StartsWith("run ", StringComparison.Ordinal)
                ? Runner.RunEvent(_set.Rules!.Find(DefinitionTypes.Event, $"far:{command[4..]}", out _)!, DeterministicRandom.Shared)
                : Runner.Execute(command.Replace('"', '~'), DeterministicRandom.Shared);
            Assert.DoesNotContain(facts, fact => fact is ScriptFailedFact);
            return string.Join('\n', facts.Where(fact => fact is ScriptSaidFact or ScriptRefusedFact or RefusedFact or PeopleAbsentFact).Select(fact => fact is ScriptSaidFact said ? said.Text : fact.Describe()));
        }

        /// <summary>Runs commands none of which may be refused; what a group asks for as time passes may be, and it hears so.</summary>
        public Play Do(params string[] commands)
        {
            foreach (string command in commands)
            {
                string said = Say(command);
                Assert.False(!command.StartsWith("wait", StringComparison.Ordinal) && said.Contains("refused", StringComparison.OrdinalIgnoreCase), $"{command}: {said}");
            }

            return this;
        }

        /// <summary>Waits an hour, <paramref name="work"/> pieces of scheduled work at a time with a reload between.</summary>
        public void WaitHour(int work)
        {
            Runner.WorkPerTurn = work;
            Say("wait 1h");
            while (Runner.StillPassing)
            {
                Say("reload");
                Runner.WorkPerTurn = work;
                Runner.ContinuePassing(DeterministicRandom.Shared);
            }
        }

        public void Dispose() => _scratch.Dispose();
    }

    private static string Claim(string who, string more = "") => $$"""{ "op": "claim", {{Unit(who)}}{{more}} }""";

    private static string HandOver(string who, string more = "") => $$"""{ "op": "hand_over", {{Unit(who)}}{{more}} }""";

    private static string Unit(string who) => who.Contains(".party.", StringComparison.Ordinal) ? $"\"party\": \"{who}\"" : $"\"character\": \"{who}\"";

    private static string At(string area, int x) => $$""", "position": { "area": "{{area}}", "at": [{{x}}, 0] }""";

    private const string Off = """, "position": null""";

    private const string InGroup = """, "simulation": "directors", "group": "north" """;

    private static string Serial(string who) => $$"""on {{who}} { "op": "give_item", "item": "far:gate", "state": { "serial": "\"G-7\"" } }""";

    /// <summary>
    /// The design's crew: three carry a stamped gate. One dies on the way and one is captured before the last arrives, as the player
    /// does. The gate has one holder and nobody moves or ages twice, with a save anywhere.
    /// </summary>
    [Theory]
    [InlineData("", "")]
    [InlineData("reload", "")]
    [InlineData("", "reload")]
    [InlineData("reload", "reload")]
    public void A_crew_carries_a_gate_and_loses_two_before_the_last_arrives_with_the_player(string before, string after)
    {
        using Play play = new();
        void Maybe(string command)
        {
            if (command != "")
            {
                play.Do(command);
            }
        }

        play.Do("found north far:sluice", "found gang", "gather far:mill", Serial(Osk));
        play.Do($"order north [{Claim(Crew, Off)}]", "wait 1ms");
        Assert.Equal(["0 ok"], play.Log("north"));
        play.Do($"on {Mira} {{ \"op\": \"apply_condition\", \"condition\": \"far:dazed\" }}", "wait 1h");

        play.Do($"on {Tomas} {{ \"op\": \"kill\" }}");
        play.Do("wait 1ms");
        Assert.Equal($"60 died {Tomas}", play.Log("north")[^1]);

        string taken = $$"""{ "op": "transfer_claim", "character": "{{Osk}}", "split": true, "cargo": [] }""";
        string gate = play.Runner.Execute($"gate-of character:{Osk}", DeterministicRandom.Shared).OfType<ScriptSaidFact>().Single().Text;
        Assert.Equal("G-7", gate);
        Maybe(before);

        // Osk is captured, and Mira has the gate from then on.
        string place = play.Runner.State.Characters.AllCharacters.Find(Osk)!.Pack.Copies.Any() ? $"character:{Osk}" : "";
        Assert.NotEqual("", place);
        play.Do($"on {Osk} {{ \"op\": \"transfer_item\", \"item\": \"far:gate\", \"from\": \"character:{Osk}\", \"to\": \"character:{Mira}\" }}");
        play.Do($"order gang [{taken}]", "wait 1ms");
        Assert.Equal(["60 ok"], play.Log("gang"));
        Assert.Equal($"60 taken {Osk}", play.Log("north")[^1]);
        Maybe(before);

        play.Do($"greet north [{HandOver(Crew, At("far:sluice", 2))}]");
        Maybe(before);
        string entered = play.Say("run walk");
        Assert.Contains("entered far:sluice: hero mira tomas", entered, StringComparison.Ordinal);
        Maybe(after);
        play.Do("wait 1ms");

        Assert.Equal("nobody", play.Say($"director {Mira}"));
        Assert.Equal("far:directors gang run", play.Say($"director {Osk}"));
        Assert.Equal("G-7", play.Say($"gate-of character:{Mira}"));
        Assert.Equal("", play.Say($"gate-of character:{Osk}"));
        Assert.Equal(2, play.Who(Mira).Position is null ? play.Who(Mira).Party!.Position!.X : play.Who(Mira).Position!.X);
        Assert.Empty(play.Who(Mira).Conditions);
        Assert.Equal(1500, play.Runner.State.Time.GameMs / Minute);
        Assert.Equal(
            ["0 ok", $"60 died {Tomas}", $"60 taken {Osk}", "1500 player_arrived far:sluice", "1500 ok"],
            play.Log("north"));
    }

    /// <summary>
    /// What another group does to a crew at the moment of its delivery reaches the crew's group before it settles that,
    /// whichever of them sorts first, whether the crew is handed over or passed on, and wherever the moment is saved.
    /// </summary>
    [Theory]
    [InlineData("""{ "op": "apply", "creature": "far.porter.tomas", "do": { "op": "kill" } }""", "died far.porter.tomas")]
    [InlineData("""{ "op": "apply", "creature": "far.porter.tomas", "do": { "op": "damage", "track": "tiny-rules:hp", "amount": "5" } }""", "down far.porter.tomas")]
    [InlineData("""{ "op": "set_temporary", "character": "far.porter.tomas", "lasts_ms": 0 }""", "removed far.porter.tomas")]
    [InlineData("""{ "op": "transfer_claim", "character": "far.porter.tomas", "split": true }""", "taken far.porter.tomas")]
    public void A_loss_at_the_moment_of_a_delivery_is_heard_before_it_is_settled(string loss, string news)
    {
        string passOn = $$"""{ "op": "transfer_claim", "party": "{{Crew}}", "simulation": "directors", "group": "south" }""";
        foreach (string other in new[] { "gang", "west" })
        {
            foreach (string delivery in new[] { HandOver(Crew, At("far:sluice", 2)), passOn })
            {
                foreach (int work in new[] { int.MaxValue, 1 })
                {
                    using Play play = new();
                    play.Do("found north", "found south", $"found {other}", "gather far:mill", $"order north [{Claim(Crew)}]", "wait 1ms");
                    play.Do($"later {other} 60 [{loss}]", $"deliver north 60 [{delivery}]", "reload").WaitHour(work);
                    Assert.Equal(["0 ok", $"60 {news}"], play.Log("north"));
                    Assert.Equal("60 ok", Assert.Single(play.Log(other)));
                    Assert.Equal("far:mill", play.Runner.State.Characters.AllCharacters.FindParty(Crew)!.Position!.Area.QualifiedId);
                    Assert.Equal("far:directors north run", play.Say($"director {Crew}"));
                }
            }
        }
    }

    /// <summary>Groups that all give people up at one moment each do so, once, with nothing lost on the way.</summary>
    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(1)]
    public void Deliveries_at_one_moment_all_go_through(int work)
    {
        using Play play = new();
        const string Ann = "far.porter.ann", Bob = "far.porter.bob";
        play.Do("found north", "found south", "found west", "person ann far:mill", "person bob far:mill 2", $"order north [{Claim(Ann)}]", $"order south [{Claim(Bob)}]", "wait 1ms");
        long before = play.Groups.Find("far:directors", "north")!.Wakes;
        play.Do($"deliver north 60 [{HandOver(Ann, At("far:sluice", 1))}]", $"deliver south 60 [{HandOver(Bob, At("far:sluice", 2))}]", "later west 60 []").WaitHour(work);
        Assert.Equal(["0 ok", "60 ok"], play.Log("north"));
        Assert.Equal(["0 ok", "60 ok"], play.Log("south"));
        Assert.Equal(("far:sluice", "far:sluice"), (play.Who(Ann).Position!.Area.QualifiedId, play.Who(Bob).Position!.Area.QualifiedId));

        // The delivery and its reply: a wake that was put off isn't one.
        Assert.Equal(before + 2, play.Groups.Find("far:directors", "north")!.Wakes);
    }

    /// <summary>Of two groups that hand someone over with the same thing at one moment, the first by ID has it, whoever else wakes then.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("abbey")]
    [InlineData("oak")]
    [InlineData("west")]
    public void Who_gets_contested_cargo_does_not_depend_on_who_else_wakes(string bystander)
    {
        foreach (int work in new[] { int.MaxValue, 1 })
        {
            using Play play = new();
            const string Ann = "far.porter.ann", Bob = "far.porter.bob", Cat = "far.porter.cat";
            play.Do("found north", "found south", "person ann far:mill", "person bob far:mill 2", "person cat far:mill 3", Serial(Cat));
            play.Do($"order north [{Claim(Ann)}]", $"order south [{Claim(Bob)}]", "wait 1ms");
            string cargo = $", \"cargo\": [\"{play.Say($"place-of {Cat}")}\"]";
            play.Do($"deliver north 60 [{HandOver(Ann, cargo)}]", $"deliver south 60 [{HandOver(Bob, cargo)}]");
            if (bystander != "")
            {
                play.Do($"found {bystander}", $"later {bystander} 60 []");
            }

            play.WaitHour(work);
            Assert.Equal(("G-7", ""), (play.Say($"gate-of character:{Ann}"), play.Say($"gate-of character:{Bob}")));
            Assert.Equal("60 ok", play.Log("north")[^1]);
            Assert.Contains("no item is at", play.Log("south")[^1], StringComparison.Ordinal);
            Assert.Equal("far:directors south run", play.Say($"director {Bob}"));
        }
    }

    /// <summary>A hand-over inside an action can't wait for the others, so it is refused, and says what to ask for instead.</summary>
    [Fact]
    public void A_group_asks_for_a_hand_over_itself()
    {
        using Play play = new();
        const string Ann = "far.porter.ann";
        play.Do("found north", "person ann far:mill", $"order north [{Claim(Ann)}]", "wait 1ms");
        play.Do($$"""order north [{ "action": "far:release", "args": { "who": "{{Ann}}" } }]""");
        Assert.Contains("needs a group.request of its own", play.Say("wait 1ms"), StringComparison.Ordinal);
        Assert.Equal("far:directors north run", play.Say($"director {Ann}"));
        play.Do($"order north [{HandOver(Ann)}]", "wait 1ms");
        Assert.Equal("nobody", play.Say($"director {Ann}"));
    }

    /// <summary>A group that answers the player's arrival by passing someone on hasn't handed them over: they aren't there, whether the other was asked before, after or not at all.</summary>
    [Theory]
    [InlineData("gang", "")]
    [InlineData("gang", " far:sluice")]
    [InlineData("west", "")]
    [InlineData("west", " far:sluice")]
    public void Someone_passed_on_as_the_player_arrives_is_not_there(string to, string areas)
    {
        using Play play = new();
        const string Ann = "far.porter.ann";
        play.Do("found north", $"found {to}{areas}", "person ann far:sluice", $"order north [{Claim(Ann)}]");
        play.Do($$"""greet north [{ "op": "transfer_claim", "character": "{{Ann}}", "simulation": "directors", "group": "{{to}}" }]""", "wait 1ms");
        Assert.Contains("entered far:sluice: hero", play.Say("run door").Split('\n'));
        Assert.Null(play.Who(Ann).Position);
        play.Do("reload", "wait 1ms");
        Assert.Equal($"far:directors {to} run", play.Say($"director {Ann}"));
        Assert.Contains($"0 given {Ann}", play.Log(to));

        play.Do($"order {to} [{HandOver(Ann, At("far:sluice", 2))}]", "wait 1ms");
        Assert.Equal(("nobody", 2), (play.Say($"director {Ann}"), play.Who(Ann).Position!.X));
    }

    [Fact]
    public void Only_one_group_directs_someone_and_nobody_directed_stands_where_the_player_is()
    {
        using Play play = new();
        play.Do("found north", "found south", "person ann far:mill", "person bob far:camp");
        const string Ann = "far.porter.ann", Bob = "far.porter.bob";
        play.Do($"order north [{Claim(Ann)}, {Claim(Ann)}]", $"order south [{Claim(Ann)}, {Claim(Bob)}, {Claim(Bob, At("far:camp", 2))}]", "wait 1ms");
        Assert.Equal("0 ok", play.Log("north")[0]);
        Assert.Contains("directed by far:directors \"north\" already", play.Log("north")[1], StringComparison.Ordinal);
        Assert.Contains("directed by far:directors \"north\" already", play.Log("south")[0], StringComparison.Ordinal);
        Assert.Contains("still be in the area being played", play.Log("south")[1], StringComparison.Ordinal);
        Assert.Contains("still be in the area being played", play.Log("south")[2], StringComparison.Ordinal);
        Assert.Equal((Ann, ""), (play.Say("people north"), play.Say("people south")));
        Assert.Equal("far:camp", play.Who(Bob).Position!.Area.QualifiedId);

        // Off the map he can be claimed from in front of the player, and only the group's own requests move either.
        play.Do($"order south [{Claim(Bob, Off)}]", "wait 1ms");
        Assert.Null(play.Who(Bob).Position);
        Assert.Contains("only its own requests move them", play.Say($$"""do { "op": "set_position", "character": "{{Bob}}", "position": null }"""), StringComparison.Ordinal);
        play.Do($$"""order south [{ "op": "set_position", "character": "{{Bob}}", "position": { "area": "far:mill", "at": [3, 0] } }, { "op": "set_position", "character": "{{Bob}}", "position": { "area": "far:camp", "at": [3, 0] } }]""", "wait 1ms");
        Assert.Contains("hand_over puts them", play.Log("south")[^1], StringComparison.Ordinal);
        Assert.Equal(("far:mill", 3), (play.Who(Bob).Position!.Area.QualifiedId, play.Who(Bob).Position!.X));
        Assert.Contains("one of the player's own", play.Say($"do {Claim("far.hero", InGroup)}"), StringComparison.Ordinal);
    }

    /// <summary>A death or a removal reaches the director first, though a delivery is due at the same moment.</summary>
    [Fact]
    public void A_death_a_fall_and_a_removal_reach_the_director_at_that_moment()
    {
        using Play play = new();
        play.Do("found north", "person ann far:mill", "person bob far:mill", "person cat far:mill");
        play.Do($"order north [{Claim("far.porter.ann")}, {Claim("far.porter.bob")}, {Claim("far.porter.cat")}]", "wait 1h");
        play.Do("""on far.porter.ann { "op": "damage", "track": "tiny-rules:hp", "amount": "4" }""", "wait 1ms");
        Assert.Equal("60 down far.porter.ann", play.Log("north")[^1]);
        play.Do("""on far.porter.ann { "op": "damage", "track": "tiny-rules:hp", "amount": "4" }""", "reload");
        play.Do($"order north [{HandOver("far.porter.ann", Off)}]", "wait 1ms");
        Assert.Equal(["60 died far.porter.ann", "60 nobody directs Porter."], play.Log("north")[^2..]);
        play.Do("""do { "op": "manage_roster", "action": "delete", "member": "far.porter.cat" }""", "reload", "wait 1ms");
        Assert.Equal("60 removed far.porter.cat", play.Log("north")[^1]);
        Assert.Equal("far.porter.bob", play.Say("people north"));
    }

    [Fact]
    public void A_party_changes_directors_as_one_until_someone_is_split_from_it()
    {
        using Play play = new();
        play.Do("found north", "found south", "gather far:mill", "person ann far:mill");
        play.Do($"order north [{Claim(Mira)}, {Claim(Crew)}]", "wait 1ms");
        Assert.Contains("name the party, or give split", play.Log("north")[0], StringComparison.Ordinal);
        play.Do($$"""order south [{ "op": "transfer_claim", "party": "{{Crew}}", "timers": "hold" }]""", "wait 1ms");
        Assert.Equal(("", Crew, "far:directors south hold"), (play.Say("people north"), play.Say("people south"), play.Say($"director {Mira}")));

        // Split, she is directed by another group; the rest stay with the first.
        play.Do($$"""order north [{ "op": "transfer_claim", "character": "{{Mira}}", "split": true }]""", "wait 1ms", "reload");
        Assert.Equal((Mira, Crew, "far:directors north hold"), (play.Say("people north"), play.Say("people south"), play.Say($"director {Mira}")));

        // Who joins comes under the party's director, and nobody brings one of their own.
        play.Do($$"""do { "op": "join_party", "party": "{{Crew}}", "character": "far.porter.ann" }""");
        Assert.Equal("far:directors south hold", play.Say("director far.porter.ann"));
        Assert.Contains("one group directs everyone", play.Say($$"""do { "op": "join_party", "party": "{{Crew}}", "character": "{{Mira}}" }"""), StringComparison.Ordinal);

        // Apart, each has the claim; together again, the party does.
        play.Do($$"""do { "op": "set_party", "party": "{{Crew}}", "together": false }""");
        Assert.Equal((3, "nobody"), (play.Say("people south").Split(' ').Length, play.Say($"director {Crew}")));
        play.Do($$"""do { "op": "set_party", "party": "{{Crew}}", "together": true }""", "reload");
        Assert.Equal((Crew, "far:directors south hold"), (play.Say("people south"), play.Say($"director {Crew}")));
        play.Do($$"""do { "op": "leave_party", "character": "{{Osk}}" }""");
        Assert.Equal("far:directors south hold", play.Say($"director {Osk}"));
        play.Do("end south");
        Assert.Equal(("nobody", "nobody"), (play.Say($"director {Osk}"), play.Say($"director {Crew}")));
    }

    /// <summary>A party made of people a group directs is directed as one, and nobody gets into the player's sight or party, or a fight, that way.</summary>
    [Fact]
    public void People_a_group_directs_stay_out_of_what_others_do()
    {
        using Play play = new();
        const string Ann = "far.porter.ann", Bob = "far.porter.bob", Cat = "far.porter.cat";
        play.Do("found north", "found south", "person ann far:mill", "person bob far:mill", "person cat far:mill");
        play.Do($"order north [{Claim(Ann)}, {Claim(Bob)}]", $"order south [{Claim(Cat)}]", "wait 1ms");
        string Made(string key, string more, params string[] members) => $$"""do { "op": "create_party", "key": "{{key}}", "name": "Two", "members": [{{string.Join(", ", members.Select(id => $"\"{id}\""))}}]{{more}} }""";
        Assert.Contains("aren't all directed by one group", play.Say(Made("mixed", "", Ann, Cat)), StringComparison.Ordinal);
        Assert.Contains("only its own requests move them", play.Say(Made("seen", ", \"position\": { \"at\": [1, 0] }", Ann, Bob)), StringComparison.Ordinal);
        Assert.Contains("must hand them over first", play.Say($$"""do { "op": "join_party", "party": "{{play.Runner.State.Characters.PlayerParty!.Id}}", "character": "{{Ann}}" }"""), StringComparison.Ordinal);
        Assert.Contains("a group directs them", play.Say($$"""do { "op": "start_combat", "against": ["{{Ann}}"] }"""), StringComparison.Ordinal);
        Assert.Equal((Ann + " " + Bob, Cat), (play.Say("people north"), play.Say("people south")));

        play.Do(Made("apart", ", \"together\": false", Ann, Cat));
        Assert.Contains("aren't all directed by one group", play.Say($$"""do { "op": "set_party", "party": "far.party.apart", "leader": "{{Cat}}", "together": true }"""), StringComparison.Ordinal);
        Assert.Equal(Ann, play.Runner.State.Characters.AllCharacters.FindParty("far.party.apart")!.Leader!.Id);

        play.Do(Made("two", "", Ann, Bob), "reload");
        Assert.Equal("far.party.two", play.Say("people north"));
        Assert.Equal("far:directors north run", play.Say($"director {Bob}"));
    }

    /// <summary>Held, a condition and a lit torch have as long left as when the claim began; otherwise they run on.</summary>
    [Theory]
    [InlineData("run", false, 0, false)]
    [InlineData("hold", true, 60, true)]
    public void Timers_run_or_wait_while_someone_is_directed(string timers, bool stillDazed, long minutesLeft, bool stillLit)
    {
        using Play play = new();
        const string Ann = "far.porter.ann";
        play.Do("found north far:sluice", "person ann far:mill",
            $"on {Ann} {{ \"op\": \"apply_condition\", \"condition\": \"far:dazed\" }}",
            $"on {Ann} {{ \"op\": \"give_item\", \"item\": \"far:torch\" }}",
            $"kindle character:{Ann} 90", "wait 1h");
        string hold = $", \"timers\": \"{timers}\"";
        play.Do($"order north [{Claim(Ann, Off + hold)}]", "wait 1ms", "wait 3h", "reload", "wait 2h", $"greet north [{HandOver(Ann, At("far:sluice", 1))}]", "run door", "wait 1ms");
        Assert.Equal(stillDazed, play.Who(Ann).Conditions.Any(condition => condition.Id == "dazed"));
        Assert.Equal(stillLit, play.Who(Ann).Pack.Copies.Single().Conditions.Any());
        if (stillDazed)
        {
            Definition dazed = play.Who(Ann).Conditions.Single(condition => condition.Id == "dazed");
            Assert.True(play.Who(Ann).ActiveConditions.TryGetExpiryMs(dazed, out long at));
            Assert.Equal(minutesLeft * Minute, at - play.Runner.State.Time.GameMs + 1);
            play.Do("reload", "wait 29m");
            Assert.Single(play.Who(Ann).Pack.Copies.Single().Conditions);
            play.Do("wait 1m");
            Assert.Empty(play.Who(Ann).Pack.Copies.Single().Conditions);
            play.Do("wait 29m");
            Assert.Single(play.Who(Ann).Conditions);
            play.Do("wait 1m");
            Assert.Empty(play.Who(Ann).Conditions);
        }
    }

    /// <summary>However the player comes, who is there is settled before anything can see it, and whoever is still directed is not there.</summary>
    [Theory]
    [InlineData("run walk", 1440)]
    [InlineData("run door", 0)]
    public void A_group_answers_before_the_player_sees_the_place(string way, long minute)
    {
        using Play play = new();
        play.Do("found north far:sluice", "person ann far:sluice", "person bob far:sluice 2");
        play.Do($"order north [{Claim("far.porter.ann")}, {Claim("far.porter.bob")}]", $"greet north [{HandOver("far.porter.ann")}]", "wait 1ms");
        Assert.Contains("entered far:sluice: ann hero", play.Say(way).Split('\n'));
        Assert.Null(play.Who("far.porter.bob").Position);
        play.Do("wait 1ms");
        string[] log = play.Log("north");
        Assert.Contains($"{minute} player_arrived far:sluice far.porter.ann far.porter.bob", log);
        play.Do("run home", "wait 1ms");
        Assert.Equal($"{minute} player_left far:sluice far.porter.ann", play.Log("north")[^1]);
    }

    /// <summary>
    /// Whoever follows someone goes where a group says while it directs them. Handed over in another area than whom they
    /// followed they stay there, and in the same one they go on after them.
    /// </summary>
    [Theory]
    [InlineData("far:sluice", "", "far:sluice")]
    [InlineData("far:sluice", "end", "far:sluice")]
    [InlineData("far:mill", "", "far:camp")]
    [InlineData("far:mill", "place", "far:camp")]
    public void Someone_who_follows_another_goes_where_their_group_says(string left, string how, string then)
    {
        using Play play = new();
        const string Ann = "far.porter.ann", Bob = "far.porter.bob";
        string AreaOf(string who) => play.Say($"area-of {who}");
        string Moved(string area) => $$"""do { "op": "set_position", "character": "{{Bob}}", "position": { "area": "{{area}}", "at": [2, 0] } }""";
        play.Do("found north", "person ann far:mill", "person bob far:mill 2", $$"""do { "op": "set_behavior", "character": "{{Ann}}", "follow": "{{Bob}}" }""");
        play.Do($"order north [{Claim(Ann)}]", "wait 1ms");
        play.Do($$"""order north [{ "op": "set_position", "character": "{{Ann}}", "position": { "area": "{{left}}", "at": [3, 0] } }]""", "reload", "wait 1ms");
        Assert.Equal((left, 3), (AreaOf(Ann), play.Who(Ann).Position!.X));

        play.Do(Moved("far:camp"), "reload");
        Assert.Equal((left, 3), (AreaOf(Ann), play.Who(Ann).Position!.X));
        play.Do(Moved("far:mill"));

        play.Do(how == "end" ? "end north" : $"order north [{HandOver(Ann, how == "place" ? At(left, 1) : "")}]", "wait 1ms", "reload");
        Assert.Equal((left, "nobody"), (AreaOf(Ann), play.Say($"director {Ann}")));
        play.Do(Moved("far:camp"), "reload");
        Assert.Equal(then, AreaOf(Ann));
    }

    /// <summary>Whoever follows the player goes along on a journey, so they aren't left behind for a group to take.</summary>
    [Theory]
    [InlineData("run walk")]
    [InlineData("run door")]
    public void Whoever_follows_the_player_is_not_left_behind(string way)
    {
        using Play play = new();
        play.Do("found north far:camp", "person ann far:camp", "person bob far:camp 2", "person cat far:camp 3");
        play.Do("""do { "op": "set_behavior", "character": "far.porter.ann", "follow": "far.hero" }""", """do { "op": "set_behavior", "character": "far.porter.bob", "follow": "far.porter.ann" }""");
        play.Do(way, "wait 1ms");
        Assert.Contains("0 player_left far:camp far.porter.cat", play.Log("north"));
        Assert.Equal(("far:sluice", "far:sluice", "far:camp"), (play.Say("area-of far.porter.ann"), play.Say("area-of far.porter.bob"), play.Say("area-of far.porter.cat")));
    }

    /// <summary>On a journey the player is in no area, and neither is someone a group keeps off the map; that doesn't bring them together for a fight.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Someone_a_group_directs_is_in_no_fight_on_the_way(bool directed)
    {
        using Play play = new();
        const string Ann = "far.porter.ann";
        play.Do("found north", "person ann", $$"""do { "op": "set_temporary", "character": "{{Ann}}", "bound_to": "far.hero" }""");
        play.Do($$"""later north 600 [{ "op": "run_event", "event": "far:scrap" }]""");
        if (directed)
        {
            play.Do($"order north [{Claim(Ann, Off)}]");
        }

        play.Do("wait 1ms");
        FightFact fight = Assert.Single(play.Runner.RunEvent(play.Rules.Find(DefinitionTypes.Event, "far:walk", out _)!, DeterministicRandom.Shared).OfType<FightFact>());
        Assert.Equal(!directed, fight.Members.Any(member => member.Id == Ann));
    }

    /// <summary>A party taken elsewhere on its way has arrived there, though the journey's time goes on, in one go or spread over several calls.</summary>
    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(1)]
    public void A_party_taken_elsewhere_on_its_way_is_there(int workPerTurn)
    {
        using Play play = new();
        play.Do("found north far:mill far:sluice", "person ann far:mill", $"order north [{Claim("far.porter.ann")}]", $"greet north [{HandOver("far.porter.ann")}]",
            """later north 600 [{ "op": "apply", "do": { "op": "teleport_party", "area": "far:mill", "entry": "start" } }]""", "later north 900 []", "later north 1000 []", "wait 1ms");
        play.Runner.WorkPerTurn = workPerTurn;
        play.Say("run walk");
        while (play.Runner.StillPassing)
        {
            play.Runner.ContinuePassing(DeterministicRandom.Shared);
        }

        Assert.Equal(("far:mill", 24 * Hour), (play.Runner.State.Area.QualifiedId, play.Runner.State.Time.GameMs - 1));
        Assert.Null(play.Groups.SetOutFrom);
        Assert.Equal("far:mill", play.Who("far.porter.ann").Position!.Area.QualifiedId);
        Assert.Equal(["0 ok", "600 player_arrived far:mill far.porter.ann", "600 ok", "600 ok"], play.Log("north"));
    }

    [Fact]
    public void A_group_set_aside_keeps_its_people_away_and_the_player_is_told_why()
    {
        using Play play = new();
        play.Do("found north far:sluice", "person ann far:sluice", $"order north [{Claim("far.porter.ann")}]", "wait 1ms", "order north []");
        play.Broken = true;
        play.Do("wait 1ms", "simulation set_aside");
        Assert.Contains("set aside after it failed", play.Say("run door"), StringComparison.Ordinal);
        Assert.Null(play.Who("far.porter.ann").Position);
        Assert.Equal("far:directors north run", play.Say("director far.porter.ann"));
    }

    /// <summary>Crew and cargo go in one step: when any of it can't be, the gate stays where it was.</summary>
    [Fact]
    public void A_refused_handing_over_leaves_the_crew_and_the_gate_as_they_were()
    {
        using Play play = new();
        play.Do("found north", "found south", "gather far:mill", "person ann far:mill", Serial("far.porter.ann"));
        string cargo = $", \"cargo\": [\"{Place(play, "far.porter.ann")}\"]";
        play.Do($"order south [{Claim("far.porter.ann")}]", "wait 1ms", $"order north [{Claim(Crew, cargo)}]", "wait 1ms");
        Assert.Equal(("G-7", ""), (play.Say($"gate-of party:{Crew}"), play.Say("gate-of character:far.porter.ann")));

        // The place is no more, and then the position and then the group are wrong: nothing moves.
        string back = $", \"cargo\": [\"{Place(play, null)}\"]";
        Assert.Contains("no item is at", play.Say($"do {HandOver(Crew, cargo)}"), StringComparison.Ordinal);
        Assert.Contains("hand_over", play.Say($"do {HandOver(Crew, back + At("far:sluice", 40))}"), StringComparison.Ordinal);
        Assert.Contains("already", play.Say($"do {Claim("far.porter.ann", back + InGroup)}"), StringComparison.Ordinal);
        Assert.Equal("G-7", play.Say($"gate-of party:{Crew}"));
        Assert.Equal(Crew, play.Say("people north"));
    }

    private static string Place(Play play, string? carrier) => carrier is null
        ? EntityPlace.StashItem(Crew, 0).Key
        : EntityPlace.PackItem(carrier, 0).Key;

    /// <summary>A delivery settles once, with one reply, whether the game is saved before it, between it and its reply, or after a retry.</summary>
    [Theory]
    [InlineData("later")]
    [InlineData("reload")]
    [InlineData("retry")]
    public void A_delivery_settles_once(string how)
    {
        using Play play = new();
        play.Do("found north", "gather far:mill", Serial(Osk), $"order north [{Claim(Crew, Off)}]", "wait 1ms");
        play.Do($"later north 60 [{HandOver(Crew, At("far:sluice", 2))}]");
        play.Do("wait 59m");
        if (how == "retry")
        {
            play.Broken = true;
            play.Do("wait 1h");
            Assert.Equal((Hour, "far:mill"), (play.Runner.State.Time.GameMs, play.Who(Osk).Party!.Position?.Area.QualifiedId ?? "far:mill"));
            play.Do("reload");
            play.Broken = false;
            play.Do("simulation retry");
        }

        if (how == "reload")
        {
            play.Do("reload");
        }

        play.Do("wait 1m");
        if (how == "reload")
        {
            play.Do("reload");
        }

        play.Do("wait 1h");
        Assert.Equal(["0 ok", "60 ok"], play.Log("north"));
        Assert.Equal("G-7", play.Say($"gate-of character:{Osk}"));
        Assert.Equal(("far:sluice", 2), (play.Who(Osk).Party!.Position!.Area.QualifiedId, play.Who(Osk).Party!.Position!.X));
    }

    private static readonly string[] Timed = ["by_steps", "by_days", "by_clock", "by_calendar", "smoking", "mending"];

    /// <summary>Every kind of timer a condition has: held, each has as long left as when the claim began.</summary>
    [Theory]
    [InlineData("hold", false)]
    [InlineData("hold", true)]
    [InlineData("run", false)]
    public void Every_kind_of_timer_waits_only_while_it_is_held(string timers, bool reload)
    {
        using Play play = new();
        const string Ann = "far.porter.ann";
        play.Do("found north", "person ann far:mill", "run door", "wait 1h", "east", "west");
        ConditionSet conditions = play.Who(Ann).ActiveConditions;
        CampaignState state = play.Runner.State;
        Definition Named(string id) => play.Rules.Find(DefinitionTypes.Condition, $"far:{id}", out _)!;
        conditions.Apply(Named("by_steps"), ConditionExpiry.Steps(state.ElapsedSteps + 3));
        conditions.Apply(Named("by_days"), ConditionExpiry.Days(1.5m));
        conditions.Apply(Named("by_clock"), ConditionExpiry.GameMs(state.Clock.PresentMs + (24 * Hour)));
        conditions.Apply(Named("by_calendar"), ConditionExpiry.SystemicGameMs(state.Time.GameMs + (24 * Hour)));
        play.Do($"on {Ann} {{ \"op\": \"apply_condition\", \"condition\": \"far:smoking\" }}", $"on {Ann} {{ \"op\": \"apply_condition\", \"condition\": \"far:mending\" }}");
        SystemicIndex(play);

        long[] Left() =>
        [
            .. Timed.Select(id => play.Who(Ann).ActiveConditions.Entries.SingleOrDefault(entry => entry.Condition.Id == id)).Select(entry => entry is null ? -1 : entry.Condition.Id switch
            {
                "by_steps" => entry.Expiry.LongValue - play.Runner.State.ElapsedSteps,
                "by_days" => play.Runner.Calendar.DaysToGameMs(entry.Expiry.DecimalValue) - play.Runner.State.Time.GameMs,
                "by_clock" => entry.Expiry.LongValue - play.Runner.State.Clock.PresentMs,
                "by_calendar" => entry.Expiry.LongValue - play.Runner.State.Time.GameMs,
                "smoking" => entry.NextEmitGameMs!.Value - play.Runner.State.Time.GameMs,
                _ => entry.NextTurnMs!.Value - play.Runner.State.Time.GameMs,
            }),
        ];

        long[] before = Left();
        decimal hp = play.Hp(Ann);
        play.Do($"do {Claim(Ann, $", \"timers\": \"{timers}\"" + InGroup)}", "wait 2h", "east", "west");
        if (reload)
        {
            play.Do("reload");
        }

        play.Do("wait 90m", $"do {HandOver(Ann)}");
        SystemicIndex(play);
        if (timers == "hold")
        {
            Assert.Equal(before, Left());
            Assert.Equal(hp, play.Hp(Ann));
            play.Do("wait 10s");
            Assert.True(play.Hp(Ann) > hp);
        }
        else
        {
            Assert.All(before.Zip(Left()).Take(4), left => Assert.True(left.Second < left.First));
            Assert.Equal(10, play.Hp(Ann));
        }
    }

    /// <summary>What is due is worked out again before time moves; none passes here.</summary>
    private static void SystemicIndex(Play play) => Core.Domains.Systemic.SystemicDomain.RebuildIndex(play.Runner);

    /// <summary>A torch in what a party has in common, and one in a satchel someone carries, wait with the party.</summary>
    [Fact]
    public void What_a_party_carries_waits_with_it()
    {
        using Play play = new();
        play.Do("found north", "gather far:mill",
            $$"""do { "op": "apply", "do": { "op": "give_item", "item": "far:torch", "place": "party:{{Crew}}" } }""");
        Definition Item(string id) => play.Rules.Find(DefinitionTypes.Item, $"far:{id}", out _)!;
        play.Who(Mira).Pack.Add(new ItemCopy(Item("satchel"), contents: [ItemCopy.Default(Item("torch"))]));
        ItemCopy Shared() => play.Runner.State.Characters.AllCharacters.FindParty(Crew)!.Stash.Copies.Single();
        ItemCopy Inside() => play.Who(Mira).Pack.Copies.Single().Contents!.OfType<ItemCopy>().Single();
        play.Do($$"""do { "op": "apply_systemic_condition", "condition": "far:lit", "target": "{{EntityPlace.StashItem(Crew, 0).Key}}", "duration_ms": 1800000 }""",
            $$"""do { "op": "apply_systemic_condition", "condition": "far:lit", "target": "{{EntityPlace.PackItem(Mira, 0, [0]).Key}}", "duration_ms": 1800000 }""");
        Assert.Equal((1, 1), (Shared().Conditions.Count, Inside().Conditions.Count));
        play.Do("wait 10m", $"do {Claim(Crew, ", \"timers\": \"hold\"" + InGroup)}", "wait 5h", "reload", "wait 5h", $"do {HandOver(Crew)}", "wait 19m");
        Assert.Equal((1, 1), (Shared().Conditions.Count, Inside().Conditions.Count));
        play.Do("wait 1m");
        Assert.Equal((0, 0), (Shared().Conditions.Count, Inside().Conditions.Count));
    }

    /// <summary>The character model's wounded porter, with the journey run by a group: the same three come back as they left.</summary>
    [Theory]
    [InlineData("whole")]
    [InlineData("split")]
    [InlineData("death")]
    public void A_group_runs_the_wounded_porters_journey(string how)
    {
        using Play play = new();
        play.Do("found north far:sluice", "gather far:camp", Serial(Mira));
        foreach (string porter in new[] { Mira, Osk, Tomas })
        {
            play.Do($$"""on {{porter}} { "op": "damage", "track": "tiny-rules:hp", "amount": "1" }""");
        }

        play.Do($$"""on {{Mira}} { "op": "apply_condition", "condition": "far:dazed" }""",
            $$"""do { "op": "set_party", "party": "{{Crew}}", "fallen": "left" }""",
            $"order north [{Claim(Crew, Off)}]", "wait 1ms", "reload", "wait 1h");
        CharacterParty Party() => play.Runner.State.Characters.AllCharacters.FindParty(Crew)!;
        play.Do($$"""order north [{ "op": "set_position", "party": "{{Crew}}", "position": { "area": "far:mill", "at": [1, 0] } }]""", "wait 1ms");
        if (how == "split")
        {
            play.Do($"order north [{HandOver(Mira, ", \"split\": true")}]", "wait 1ms");
        }
        else if (how == "death")
        {
            play.Do($$"""on {{Mira}} { "op": "kill" }""", "wait 1ms");
            Assert.Equal($"60 died {Mira}", play.Log("north")[^1]);
        }

        play.Do("wait 2h", "reload", $"greet north [{HandOver(Crew, At("far:sluice", 2))}]");
        string there = play.Say("run door");
        Assert.Contains(how == "whole" ? "entered far:sluice: hero mira osk tomas" : "entered far:sluice: hero osk tomas", there, StringComparison.Ordinal);
        play.Do("reload");
        Assert.Equal(how == "whole" ? 3 : 2, Party().Members.Count);
        Assert.Equal(("nobody", 5m, 5m), (play.Say($"director {Osk}"), play.Hp(Osk), play.Hp(Tomas)));
        Assert.Equal("G-7", play.Say($"gate-of character:{Mira}"));
        Assert.Equal(4 + 1, play.Runner.State.Characters.AllCharacters.All.Count());
        if (how == "death")
        {
            Assert.True(play.Who(Mira).Durable.Dead);
            Assert.Contains("is dead", play.Say($"do {Claim(Mira, Off + InGroup)}"), StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(5m, play.Hp(Mira));
            Assert.Empty(play.Who(Mira).Conditions);
        }

        if (how != "whole")
        {
            Assert.Equal(("far:mill", 1), (play.Who(Mira).Position!.Area.QualifiedId, play.Who(Mira).Position!.X));
        }
    }

    /// <summary>Someone in front of the player leaves the map with the body they stood in, and is back in one the moment they are handed over there.</summary>
    [Fact]
    public void Someone_who_stands_on_a_tactical_map_goes_and_comes_with_their_body()
    {
        using Play play = new();
        const string Ann = "far.porter.ann";
        play.Do("found north", "person ann far:camp 2", "wait 1s");
        Core.Domains.Tactics.TacticsState Bodies() => Core.Domains.Tactics.TacticsDomain.Find(play.Runner.State.Domains)!;
        Assert.NotNull(Bodies().WhereIs(Ann));
        play.Do($"do {Claim(Ann, Off + InGroup)}", "wait 1s");
        Assert.Null(Bodies().WhereIs(Ann));
        play.Do("reload", $"do {HandOver(Ann, At("far:camp", 3))}", "wait 1s");
        Assert.Equal("far:camp", Bodies().WhereIs(Ann)!.Value.Area);
    }

    /// <summary>A schedule moves nobody a group directs, and takes them up again at its next change.</summary>
    [Fact]
    public void A_schedule_waits_while_a_group_directs_someone()
    {
        using Play play = new();
        play.Do("found north", $"do {Claim("far.miller", InGroup)}", "wait 13h");
        Assert.Equal("1", play.Say("where far.miller"));
        play.Do($$"""order north [{ "op": "set_position", "character": "far.miller", "position": { "area": "far:mill", "at": [3, 0] } }, {{HandOver("far.miller")}}]""", "wait 1ms", "reload", "run visit", "wait 1h");
        Assert.Equal("3", play.Say("where far.miller"));
        play.Do("run home", "wait 11h", "run visit");
        Assert.Equal("1", play.Say("where far.miller"));

        // Whom nobody directs keeps to it from the start.
        using Play free = new();
        free.Do("wait 13h", "run visit");
        Assert.Equal("2", free.Say("where far.miller"));
    }

    /// <summary>Claims, held timers, moves and handing over come out the same however time is split, saved and reloaded.</summary>
    [Fact]
    public void Directing_people_is_the_same_however_time_is_split()
    {
        using Play play = new();
        play.Do("found north", "found south", "gather far:mill", "person ann far:sluice", Serial(Mira),
            $"on {Mira} {{ \"op\": \"apply_condition\", \"condition\": \"far:dazed\" }}",
            $"on {Osk} {{ \"op\": \"give_item\", \"item\": \"far:torch\" }}", $"kindle character:{Osk} 600",
            $"later north 60 [{Claim(Crew, Off + ", \"timers\": \"hold\"")}, {Claim("far.porter.ann")}]",
            $"later south 60 [{Claim("far.porter.ann")}]",
            $$"""later south 400 [{ "op": "transfer_claim", "character": "{{Osk}}", "split": true, "timers": "run" }]""",
            $$"""later north 500 [{ "op": "set_position", "party": "{{Crew}}", "position": { "area": "far:mill", "at": [3, 0] } }]""",
            $"later north 700 [{HandOver(Crew, At("far:sluice", 1))}]",
            $"later south 1200 [{HandOver(Osk, At("far:sluice", 3))}]");
        (int code, string text) = play.SimWorld("--days", "2", "--check-splits");
        Assert.True(code == TalesCli.Ok, text);
        Assert.Contains("the same as in one jump", text, StringComparison.Ordinal);
    }
}
