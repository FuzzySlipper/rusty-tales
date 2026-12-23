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
/// A campaign with three areas, porters who can form a crew, and director groups that do what a test tells them:
/// what the tests of claims (#12121) and those of claims, fights and items together (#12125) are played in.
/// </summary>
internal static class CrewFixture
{
    public const long Minute = 60_000;
    public const long Hour = 60 * Minute;

    /// <summary>
    /// A director does what it is told: a message holds operations to ask for, and <c>greet</c> what to ask for when the
    /// player arrives. It writes down everything it hears.
    /// </summary>
    public const string Script = """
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
        // Says when it woke and what it drew, twice more two seconds apart.
        simulation("scouts", {
            wake(group) {
                if (read("vars.broken")) throw new Error("lost the trail");
                const seen = [...group.state.seen];
                for (const { message } of group.messages) {
                    seen.push(`${group.now} ${message.n} ${group.draw(`leg ${message.n}`, 1, 100)} ${group.roll(100)}`);
                    if (message.n < 3) send({ simulation: "scouts", group: group.id, at: group.now + 2000, message: { n: message.n + 1 } });
                }
                return { state: { seen } };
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

    public const string Mira = "far.porter.mira";
    public const string Osk = "far.porter.osk";
    public const string Tomas = "far.porter.tomas";
    public const string Crew = "far.party.crew";

    private static string Write(TempModules scratch, string script, string definitions)
    {
        scratch.Module("tiny-rules", "ruleset");
        scratch.Write(Path.Combine("tiny-rules", "core.json"), """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "attribute", "id": "aim", "name": "Aim", "min": 1, "max": 9, "default": 1 },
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
              "scripts": { "files": ["scripts/far.ts"], "state": { "heard": "" }, "exports": { "actions": { "release": { "description": "Lets someone go.", "params": { "who": "string" } } } }, "simulations": { "directors": { "state": "Director", "message": "Order" }, "scouts": { "state": { "record": { "seen": { "list": "string" } } }, "message": { "record": { "n": "number" } } } } }
            }
            """);
        if (definitions != "")
        {
            scratch.Write(Path.Combine("far", "more.json"), definitions);
        }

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
        scratch.Write(Path.Combine("far", "scripts", "far.ts"), Script + script);
        using StringWriter output = new();
        int code = TalesCli.Run(["module", "validate", directory], output, scratch.Root, null);
        Assert.True(code == TalesCli.Ok, output.ToString());
        return directory;
    }

    internal sealed class Play : IDisposable
    {
        private readonly TempModules _scratch = new();
        private readonly string _directory;
        private readonly ModuleSet _set;

        /// <param name="script">More for the campaign's script.</param>
        /// <param name="definitions">A file of further definitions.</param>
        public Play(string script = "", string definitions = "")
        {
            _directory = Write(_scratch, script, definitions);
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

        /// <summary>Goes on from a save made now. Timers that have just stopped waiting are worked out by this, as they are before time moves on.</summary>
        public void Load()
        {
            List<ModuleDiagnostic> problems = [];
            CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(Save), "save", _set, problems, []);
            Assert.Empty(problems);
            Runner = new CampaignRunner(_set.Rules!, state!) { DefaultCombatControl = Runner.DefaultCombatControl };
        }

        /// <summary>Runs one command, <c>reload</c> or <c>run EVENT</c>, and returns what was said or refused.</summary>
        public string Say(string command)
        {
            if (command == "reload")
            {
                string save = Save;
                Load();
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

    public static string Claim(string who, string more = "") => $$"""{ "op": "claim", {{Unit(who)}}{{more}} }""";

    public static string HandOver(string who, string more = "") => $$"""{ "op": "hand_over", {{Unit(who)}}{{more}} }""";

    private static string Unit(string who) => who.Contains(".party.", StringComparison.Ordinal) ? $"\"party\": \"{who}\"" : $"\"character\": \"{who}\"";

    public static string At(string area, int x) => $$""", "position": { "area": "{{area}}", "at": [{{x}}, 0] }""";

    public const string Off = """, "position": null""";

    public const string InGroup = """, "simulation": "directors", "group": "north" """;

    public static string Serial(string who) => $$"""on {{who}} { "op": "give_item", "item": "far:gate", "state": { "serial": "\"G-7\"" } }""";
}
