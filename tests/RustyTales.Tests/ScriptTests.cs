using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk.Scripts;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using Volley.Native;

namespace RustyTales.Tests;

/// <summary>
/// The script tier, proved on the volley fixture: volley-tale (data and
/// TypeScript, no native code of its own) answers the volley domain's
/// <c>volley.misfires</c> hook, handles its <c>volley.fired</c> event, asks for
/// its <c>volley_unload</c> operation and runs a timer on the kernel clock.
/// Tests that typecheck run the pinned TypeScript compiler through Node;
/// the runtime tests load hand-written JavaScript and need no Node.
/// </summary>
public sealed class ScriptTests
{
    private static readonly DomainRegistry Baked = TalesDomains.Build([new VolleyDomain()]);

    private const string Volley = """
        load volley:musket
        load volley:musket
        load volley:musket
        fire volley:musket   # smoke hangs; a timer will clear it in 1.5s
        """;

    private const string AfterSmoke = """
        load volley:musket
        load volley:musket
        load volley:musket
        fire volley:musket   # fired blind into the smoke: the script says it misfires
        wait 2s              # the timer clears the smoke
        load volley:musket
        load volley:musket
        load volley:musket
        fire volley:musket   # the dice decide again
        """;

    [Fact]
    public void A_script_answers_a_hook_handles_an_event_and_runs_a_timer_and_a_save_mid_timer_resumes_exactly()
    {
        using TempModules scratch = new();
        string tale = VolleyCopy.Into(scratch);
        scratch.Write("volley.script", Volley);
        scratch.Write("after.script", AfterSmoke);
        scratch.Write("whole.script", Volley + "\n" + AfterSmoke);

        Golden.Verify("script-volley.txt", CliTranscript.RunUnder(Baked, scratch.Root,
            ["module", "validate", tale],
            ["play", "--campaign", tale, "--seed", "3", "--script", "volley.script", "--save", "smoke.json"],
            ["play", "--campaign", tale, "--load", "smoke.json", "--script", "after.script", "--save", "resumed.json"],
            ["schema", "scripts"]));

        string smoke = File.ReadAllText(Path.Combine(scratch.Root, "smoke.json"));
        Assert.Contains("\"timer\": \"clear_smoke\"", smoke, StringComparison.Ordinal);
        Assert.Equal(0, Tales(scratch, "play", "--campaign", tale, "--seed", "3", "--script", "whole.script", "--save", "whole.json").Code);
        Assert.Equal(File.ReadAllText(Path.Combine(scratch.Root, "whole.json")), File.ReadAllText(Path.Combine(scratch.Root, "resumed.json")));

        // The second validate finds its inputs unchanged and doesn't run the compiler.
        string checkedPath = Path.Combine(tale, ModuleScripts.OutDirectory, "checked");
        DateTime compiled = File.GetLastWriteTimeUtc(checkedPath);
        Assert.Equal(0, Tales(scratch, "module", "validate", tale).Code);
        Assert.Equal(compiled, File.GetLastWriteTimeUtc(checkedPath));
    }

    [Fact]
    public void Validate_reports_type_errors_undeclared_ids_and_the_clock_or_ambient_randomness()
    {
        using TempModules scratch = new();
        string tale = VolleyCopy.Into(scratch);
        File.WriteAllText(Path.Combine(tale, "scripts", "drill.ts"), """
            hook("volley.misfires", (shot, state) => {
                if (shot.firearm === "volley:rifle") {
                    return true;
                }

                const now: number = Date.now();
                return Math.random() < shot.chance + now;
            });

            on("volley.fired", () => {
                set("volleys", "three");
            });
            """);

        (int code, string output) = Tales(scratch, "module", "validate", tale);

        Assert.Equal(TalesCli.Invalid, code);
        Assert.Contains("error[script.ts2367]", output, StringComparison.Ordinal);
        Assert.Contains("scripts/drill.ts(2,9)", output, StringComparison.Ordinal);
        Assert.Contains("'\"volley:rifle\"'", output, StringComparison.Ordinal);
        Assert.Contains("error[script.ts2304]", output, StringComparison.Ordinal);
        Assert.Contains("Cannot find name 'Date'", output, StringComparison.Ordinal);
        Assert.Contains("error[script.ts2339]", output, StringComparison.Ordinal);
        Assert.Contains("Property 'random' does not exist on type 'Math'", output, StringComparison.Ordinal);
        Assert.Contains("error[script.ts2345]", output, StringComparison.Ordinal);
        Assert.DoesNotContain("script.not-compiled", output, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(tale, "scripts", "out", "drill.js")));
    }

    [Fact]
    public void Each_call_runs_fresh_without_date_or_random_and_a_failing_call_applies_nothing()
    {
        using TempModules scratch = new();
        string tale = Probe(scratch, """
            "use strict";
            var calls = 0;
            hook("volley.misfires", function (shot, state) {
                calls++;
                say("call " + calls + "; Date is " + typeof Date + "; Math.random is " + typeof Math.random + "; volleys " + state.volleys);
                if (shot.shots >= 1) {
                    while (true) { }
                }
                return false;
            });
            on("volley.fired", function (shot, state) {
                try { state.volleys = 99; } catch (e) { say("state is read-only"); }
                set("volleys", state.volleys + 1);
            });
            """);
        scratch.Write("probe.script", """
            load volley:musket
            load volley:musket
            load volley:musket
            fire volley:musket
            load volley:musket
            load volley:musket
            load volley:musket
            fire volley:musket
            """);

        (int code, string output) = Tales(scratch, "play", "--campaign", tale, "--seed", "3", "--script", "probe.script");

        Assert.Equal(0, code);
        Assert.Contains("call 1; Date is undefined; Math.random is undefined; volleys 0", output, StringComparison.Ordinal);
        Assert.Contains("state is read-only", output, StringComparison.Ordinal);
        Assert.Contains($"Script error in volley-tale (hook volley.misfires): the script ran more than {ScriptProgram.StatementBudget} statements in one call.", output, StringComparison.Ordinal);

        // The failed call's say() didn't apply, and its domain rolled the dice instead.
        Assert.DoesNotContain("call 2", output, StringComparison.Ordinal);
        Assert.Contains("Shots so far", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_hook_point_asks_a_script_then_csharp_hooks_then_its_owners_rule_and_an_event_runs_csharp_then_scripts()
    {
        // The pistol never misfires by its own rule (chance 0); the probe's blunderbuss always does (chance 1).
        // The jammed lock (C#) misfires the pistol and declines the blunderbuss; the answering script
        // fires the pistol and returns undefined for the blunderbuss.
        const string Answering = """
            "use strict";
            hook("volley.misfires", function (shot) { return shot.firearm === "volley:pistol" ? false : undefined; });
            on("volley.fired", function (shot) { say("The script saw the " + shot.firearm + " fire."); });
            """;
        const string Listening = """
            "use strict";
            on("volley.fired", function (shot) { say("The script saw the " + shot.firearm + " fire."); });
            """;
        const string Shots = """
            load volley:pistol
            load volley:pistol
            fire volley:pistol
            load volley-tale:blunderbuss
            fire volley-tale:blunderbuss
            """;
        DomainRegistry jammed = TalesDomains.Build([new VolleyDomain(), new JammedLock()]);

        string Play(DomainRegistry registry, string javascript)
        {
            using TempModules scratch = new();
            string tale = Probe(scratch, javascript);
            scratch.Write("shots.script", Shots);
            scratch.Write(Path.Combine("modules", "volley-tale", "blunderbuss.json"), """
                { "type": "firearm", "id": "blunderbuss", "name": "Blunderbuss", "drill": ["cram the barrel"], "misfire": 1 }
                """);
            using StringWriter output = new();
            int code = TalesCli.Run(["play", "--campaign", tale, "--seed", "3", "--script", "shots.script"], output, scratch.Root, registry);
            Assert.True(code == TalesCli.Ok, output.ToString());
            Assert.DoesNotContain("Script error", output.ToString(), StringComparison.Ordinal);
            return output.ToString();
        }

        string owner = Play(Baked, Listening);
        string csharp = Play(jammed, Listening);
        string script = Play(Baked, Answering);
        string both = Play(jammed, Answering);
        const string PistolFires = "The Pistol fires.";
        const string PistolMisfires = "The Pistol flashes in the pan: a misfire.";
        const string BlunderbussMisfires = "The Blunderbuss flashes in the pan: a misfire.";

        Assert.Contains(PistolFires, owner, StringComparison.Ordinal);
        Assert.Contains(BlunderbussMisfires, owner, StringComparison.Ordinal);

        // A C# hook answers before the owner's rule; one that declines leaves the owner's rule.
        Assert.Contains(PistolMisfires, csharp, StringComparison.Ordinal);
        Assert.Contains(BlunderbussMisfires, csharp, StringComparison.Ordinal);

        // A script's undefined leaves the owner's rule.
        Assert.Contains(PistolFires, script, StringComparison.Ordinal);
        Assert.Contains(BlunderbussMisfires, script, StringComparison.Ordinal);

        // Both: the script answers before the C# hook; its undefined passes on through the declining hook to the owner's rule.
        Assert.Contains(PistolFires, both, StringComparison.Ordinal);
        Assert.Contains(BlunderbussMisfires, both, StringComparison.Ordinal);

        // An event runs its C# handlers, then the scripts.
        int handler = both.IndexOf("The jammed lock clicks after the volley:pistol.", StringComparison.Ordinal);
        int scripted = both.IndexOf("The script saw the volley:pistol fire.", StringComparison.Ordinal);
        Assert.True(handler >= 0 && scripted > handler, both);

        Assert.Contains("volley.misfires (script volley-tale, then hook volley.misfires.jammed, then hook volley.misfires.dice)", SchemaOf(jammed, Answering), StringComparison.Ordinal);
    }

    private static string SchemaOf(DomainRegistry registry, string javascript)
    {
        using TempModules scratch = new();
        string tale = Probe(scratch, javascript);
        using StringWriter output = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "--module", tale], output, scratch.Root, registry));
        return output.ToString();
    }

    /// <summary>A native-style domain answering the volley hook and event in C#: the pistol's lock is jammed; other firearms it leaves to the next answer.</summary>
    private sealed class JammedLock : ITalesDomain
    {
        public string Id => "jammed-lock";

        public string Description => "Test: a jammed pistol lock.";

        public void Register(DomainRegistration domain)
        {
            domain.Hook(VolleyDomain.Misfires, "volley.misfires.jammed", "The pistol's lock is jammed; other firearms are left to the next answer.", (_, query) => query.Firearm == "volley:pistol" ? new MisfireAnswer(true) : null);
            domain.On(VolleyDomain.Fired, "volley.fired.jammed", "The lock clicks after every shot.", (context, fired) => context.Emit(new LockClickedFact(fired.Firearm)));
        }
    }

    private sealed record LockClickedFact(string Firearm) : PlayFact
    {
        public override string Kind => "lock_clicked";

        public override string Describe() => $"The jammed lock clicks after the {Firearm}.";
    }

    [Fact]
    public void A_script_reads_records_and_lists_of_records_in_a_query_and_the_declarations_name_them()
    {
        // The script takes the first candidate in its own lane (side 0); the data rule takes the nearest.
        const string OwnLane = """
            "use strict";
            hook("lineup.pick", function (query) {
                var own = query.candidates.filter(function (candidate) { return candidate.side === 0; });
                return own.length === 0 ? undefined : own[0].id + " at " + (query.origin.x + own[0].distance);
            });
            """;
        // A record is frozen like every field: writing to one fails the call, and the data rule answers.
        const string Writing = """
            "use strict";
            hook("lineup.pick", function (query) { query.candidates[0].distance = 0; return "cheat"; });
            """;
        DomainRegistry registry = TalesDomains.Build([new VolleyDomain(), new Lineup()]);

        string Play(string javascript)
        {
            using TempModules scratch = new();
            string tale = Probe(scratch, javascript);
            scratch.Write("pick.script", "lineup");
            using StringWriter output = new();
            int code = TalesCli.Run(["play", "--campaign", tale, "--seed", "3", "--script", "pick.script"], output, scratch.Root, registry);
            Assert.True(code == TalesCli.Ok, output.ToString());
            return output.ToString();
        }

        string ownLane = Play(OwnLane);
        Assert.True(ownLane.Contains("Picked lane at 3.5.", StringComparison.Ordinal), ownLane);
        string writing = Play(Writing);
        Assert.Contains("Picked near.", writing, StringComparison.Ordinal);
        Assert.Contains("lineup.pick", writing, StringComparison.Ordinal);

        using TempModules probe = new();
        ModuleSet set = ModuleLoader.Load(Probe(probe, OwnLane), [Path.Combine(probe.Root, "modules")], domains: registry);
        string declarations = ScriptDeclarations.Generate(registry, [], set.LoadOrder.Last().Manifest);
        Assert.Contains("interface LineupCandidate {", declarations, StringComparison.Ordinal);
        Assert.Contains("readonly distance: number;", declarations, StringComparison.Ordinal);
        Assert.Contains("\"lineup.pick\": (query: { readonly origin: LineupCell; readonly candidates: readonly (LineupCandidate)[]; }, state: State) => string | null | undefined;", declarations, StringComparison.Ordinal);

        using StringWriter schema = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "scripts"], schema, probe.Root, registry));
        Assert.Contains("lineup.pick(origin: LineupCell, candidates: LineupCandidate[]) => string | null (query)", schema.ToString(), StringComparison.Ordinal);
        Assert.Contains("  LineupCandidate { id: string, side: number, distance: number }: A body the pick may choose.", schema.ToString(), StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => TalesDomains.Build([new Lineup(), new Imposter()]));
    }

    [Fact]
    public void Two_modules_scripts_answering_one_hook_point_dont_load()
    {
        using TempModules scratch = new();
        string tale = Probe(scratch, """
            "use strict";
            hook("volley.misfires", function () { return false; });
            """);
        string volley = Path.Combine(scratch.Root, "modules", "volley", "module.json");
        File.WriteAllText(volley, File.ReadAllText(volley).Replace("\"requires\": [],", "\"requires\": [],\n  \"scripts\": { \"files\": [\"scripts/rival.ts\"] },", StringComparison.Ordinal));
        scratch.Write(Path.Combine("modules", "volley", "scripts", "rival.ts"), "hook(\"volley.misfires\", () => true);");
        scratch.Write(Path.Combine("modules", "volley", "scripts", "out", "rival.js"), "\"use strict\";\nhook(\"volley.misfires\", function () { return true; });");

        (int code, string output) = Tales(scratch, "play", "--campaign", tale, "--seed", "3", "--script", "none.script");
        Assert.NotEqual(0, code);
        Assert.Contains("script.hook-twice", output, StringComparison.Ordinal);
        Assert.Contains("one module answers a hook", output, StringComparison.Ordinal);
    }

    /// <summary>A test domain whose hook point hands scripts a record and a list of records, as a targeting or AI hook does.</summary>
    private sealed class Lineup : ITalesDomain
    {
        public static readonly ScriptRecord Cell = new("LineupCell", "Where the picker stands.", [new("x", ExprType.Number, "Its column."), new("y", ExprType.Number, "Its row.")]);

        public static readonly ScriptRecord Candidate = new("LineupCandidate", "A body the pick may choose.",
        [
            new("id", ExprType.Text, "The body."),
            new("side", ExprType.Number, "Cells to the right (negative: left)."),
            new("distance", ExprType.Number, "How far it is."),
        ]);

        public static readonly HookPoint<IReadOnlyList<(string Id, decimal Side, decimal Distance)>, string> Pick = new(
            "lineup.pick",
            "Which body to pick.",
            [ScriptField.RecordOf("origin", Cell, "Where the picker stands."), ScriptField.RecordOf("candidates", Candidate, "The bodies, nearest first.", list: true)],
            candidates =>
            [
                ("origin", ScriptArg.Record(("x", ScriptArg.Of(2.5m)), ("y", ScriptArg.Of(0m)))),
                ("candidates", ScriptArg.Records(candidates.Select(candidate => (IReadOnlyList<(string, ScriptArg)>)[("id", ScriptArg.Of(candidate.Id)), ("side", ScriptArg.Of(candidate.Side)), ("distance", ScriptArg.Of(candidate.Distance))]))),
            ],
            ExprType.Text,
            answer => answer?.Text ?? "",
            answerMayBeNull: true,
            readOnly: true);

        public string Id => "lineup";

        public string Description => "Test: a pick among lined-up bodies.";

        public void Register(DomainRegistration domain)
        {
            domain.HookPoint(Pick);
            domain.Hook(Pick, "lineup.pick.nearest", "The nearest body.", (_, candidates) => candidates[0].Id);
            domain.Fact("picked", "The body picked.");
            domain.Command(new PickCommand());
        }
    }

    private sealed class Imposter : ITalesDomain
    {
        public string Id => "imposter";

        public string Description => "Test: a different record that takes a used name.";

        public void Register(DomainRegistration domain) => domain.HookPoint(new HookPoint<string, string>(
            "imposter.pick",
            "Clashes.",
            [ScriptField.RecordOf("cell", new ScriptRecord("LineupCell", "Another cell.", []), "A cell.")],
            _ => [],
            ExprType.Text,
            answer => answer?.Text ?? ""));
    }

    private sealed class PickCommand : Command<bool>
    {
        public override string Verb => "lineup";

        public override IReadOnlyList<string> Syntax => ["lineup"];

        public override string Description => "Picks a body.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
        {
            payload = true;
            return words.Count == 1 && words[0] == "lineup";
        }

        public override void Run(DomainContext context, bool payload) =>
            context.Emit(new PickedFact(context.Ask(Lineup.Pick, [("near", -1m, 1m), ("lane", 0m, 1m), ("far", 0m, 3m)])!));
    }

    private sealed record PickedFact(string Body) : PlayFact
    {
        public override string Kind => "picked";

        public override string Describe() => $"Picked {Body}.";
    }

    [Fact]
    public void A_script_that_acts_at_its_top_level_or_names_an_unknown_hook_doesnt_load()
    {
        using TempModules scratch = new();
        string tale = Probe(scratch, """
            "use strict";
            say("too early");
            """);

        (int code, string output) = Tales(scratch, "play", "--campaign", tale, "--seed", "3", "--script", "none.script");
        Assert.NotEqual(0, code);
        Assert.Contains("error[script.load]", output, StringComparison.Ordinal);
        Assert.Contains("say() runs only inside a hook, event or timer handler", output, StringComparison.Ordinal);

        File.WriteAllText(Path.Combine(tale, "scripts", "out", "probe.js"), """hook("volley.reloads", function () { return true; });""");
        (code, output) = Tales(scratch, "play", "--campaign", tale, "--seed", "3", "--script", "none.script");
        Assert.NotEqual(0, code);
        Assert.Contains("error[script.unknown-hook]", output, StringComparison.Ordinal);
        Assert.Contains("Hooks: tactics.interrupt, tactics.follow_up, tactics.select_target, tactics.screen, tactics.behavior_guard, tactics.behavior_score, combat.guard, combat.rank, volley.misfires", output, StringComparison.Ordinal);
    }

    private const string EventTactics = """
        // The gallery's sentries, scripted beside their authored behaviors.
        on("campaign.event", (e, state) => {
            if (e.event === "tactical-expedition:sentries") {
                set("policy", "hold");
            }

            if (e.event === "tactical-expedition:sentries_down") {
                set("cleared", state.cleared + 1);
                op({ op: "set_variable", variable: "tactical-expedition:sentries_cleared", value: true });
            }
        });

        """;

    private const string GuardTactics = EventTactics + """
        // While the policy holds, the skirmisher holds its fire: its volley rule is vetoed,
        // so it waits until the party closes and then withdraws.
        hook("combat.guard", (rule, state) =>
            state.policy === "hold" && rule.behavior === "tactical-bestiaire:skirmisher" && rule.rule === 1 ? false : undefined);
        """;

    private const string RankTactics = EventTactics + """
        // The skirmisher holds its fire for the first round only...
        hook("combat.guard", (rule, state) =>
            state.policy === "hold" && rule.behavior === "tactical-bestiaire:skirmisher" && rule.rule === 1 && rule.round === 1 ? false : undefined);

        // ... and then ranks its volley above withdrawing, so it never withdraws.
        hook("combat.rank", (rule) =>
            rule.behavior === "tactical-bestiaire:skirmisher" && rule.rule === 1 ? 50 : undefined);
        """;

    [Fact]
    public void A_script_guards_or_ranks_combat_behavior_rules_and_handles_campaign_events()
    {
        string modules = Path.Combine(Rules.RepositoryRoot, "modules");
        (FightFact baseline, _) = Gallery(ModuleLoader.Load(Path.Combine(modules, "tactical-expedition"), [modules]));
        Assert.Contains(baseline.Facts.OfType<ActionFact>(), fact => fact.Who == "Glasswing" && fact.Action == "Needle volley");
        Assert.DoesNotContain(baseline.Facts.OfType<ActionFact>(), fact => fact.Who == "Glasswing" && fact.Action == "Withdraw");

        using TempModules scratch = new();
        StringBuilder transcript = new();
        foreach ((string name, string script) in new[] { ("guard", GuardTactics), ("rank", RankTactics) })
        {
            string tale = ScriptedGallery(scratch, name, script);
            (int code, string validated) = Tales(scratch, "module", "validate", tale, "--modules", modules);
            Assert.True(code == 0, validated);

            ModuleSet set = ModuleLoader.Load(tale, [modules]);
            Assert.Empty(set.Diagnostics);
            (FightFact fight, List<PlayFact> facts) = Gallery(set);
            Assert.Equal(FightOutcome.Won, fight.Outcome);
            Assert.Contains(facts, fact => fact is VariableFact { Variable: "sentries_cleared" });
            Assert.Contains(facts, fact => fact is ScriptStateFact { Field: "cleared" });

            transcript.AppendLine($"== {name}: {fight.Outcome}");
            foreach (CombatBehaviorTrace trace in fight.Ending.BehaviorTraces.Where(trace => trace.BehaviorId == "tactical-bestiaire:skirmisher").Take(3))
            {
                transcript.AppendLine($"round {trace.Round}: {trace.ActionId} (rule {trace.RuleIndex}, rank {trace.Rank})");
                foreach (CombatBehaviorAlternativeTrace alternative in trace.Alternatives)
                {
                    transcript.AppendLine($"  rule {alternative.RuleIndex}: {alternative.Status}{(alternative.Script is null ? "" : $" [{alternative.Script}]")}");
                }
            }

            foreach (PlayFact fact in facts.Where(fact => fact is not FightFact))
            {
                transcript.AppendLine($"{fact.Kind}: {fact.Describe()}");
            }

            // The guard opens the withdraw rule; the rank puts the volley back above it.
            // Guarded, the skirmisher never fires and withdraws once the party closes;
            // ranked, it fires from round 2 and never withdraws.
            IReadOnlyList<string> glasswing = fight.Facts.OfType<ActionFact>().Where(fact => fact.Who == "Glasswing").Select(fact => fact.Action).ToList();
            Assert.Equal(name == "guard", glasswing.Contains("Withdraw"));
            Assert.Equal(name == "rank", glasswing.Contains("Needle volley"));
        }

        Golden.Verify("script-gallery.txt", transcript.ToString());
    }

    [Fact]
    public void A_csharp_domain_guards_combat_behavior_rules_and_handles_campaign_events_like_a_script()
    {
        string modules = Path.Combine(Rules.RepositoryRoot, "modules");
        DomainRegistry holding = TalesDomains.Build([new HoldFire()]);
        ModuleSet set = ModuleLoader.Load(Path.Combine(modules, "tactical-expedition"), [modules], domains: holding);
        Assert.Empty(set.Diagnostics);

        (FightFact fight, List<PlayFact> facts) = Gallery(set);

        IReadOnlyList<string> glasswing = fight.Facts.OfType<ActionFact>().Where(fact => fact.Who == "Glasswing").Select(fact => fact.Action).ToList();
        Assert.DoesNotContain("Needle volley", glasswing);
        Assert.Contains("Withdraw", glasswing);
        Assert.Contains(fight.Ending.BehaviorTraces.SelectMany(trace => trace.Alternatives), alternative => alternative.Script == "combat.guard answered false");
        Assert.Contains(facts, fact => fact is EventSeenFact { Event: "tactical-expedition:sentries" });
    }

    /// <summary>A native-style domain: the skirmisher holds its volley (combat.guard), and every authored event is noted (campaign.event).</summary>
    private sealed class HoldFire : ITalesDomain
    {
        public string Id => "hold-fire";

        public string Description => "Test: the skirmisher holds its fire.";

        public void Register(DomainRegistration domain)
        {
            domain.Hook(RpgHooks.CombatGuard, "combat.guard.hold-fire", "The skirmisher's volley rule never applies.", (_, query) =>
                query.Rule.Behavior == "tactical-bestiaire:skirmisher" && query.Rule.Rule == 1 ? new CombatGuardAnswer(false) : null);
            domain.On(RpgHooks.CampaignEvent, "campaign.event.seen", "Notes every authored event.", (context, raised) => context.Emit(new EventSeenFact(raised.Event)));
        }
    }

    private sealed record EventSeenFact(string Event) : PlayFact
    {
        public override string Kind => "event_seen";

        public override string Describe() => $"Event {Event} began.";
    }

    [Fact]
    public void A_query_hook_may_only_read_and_its_failure_leaves_the_rule_its_own_guard()
    {
        string modules = Path.Combine(Rules.RepositoryRoot, "modules");
        using TempModules scratch = new();
        string tale = ScriptedGallery(scratch, "query", "");
        File.Delete(Path.Combine(tale, "scripts", "tactics.ts"));
        scratch.Write(Path.Combine("query", "tactical-expedition", "scripts", "out", "tactics.js"), """
            "use strict";
            hook("combat.guard", function (rule) {
                set("policy", "changed");
                return false;
            });
            """);

        ModuleSet set = ModuleLoader.Load(tale, [modules]);
        Assert.Empty(set.Diagnostics);
        (FightFact fight, List<PlayFact> facts) = Gallery(set);

        CombatBehaviorAlternativeTrace refused = fight.Ending.BehaviorTraces.SelectMany(trace => trace.Alternatives).First(alternative => alternative.Script is not null);
        Assert.Contains("combat.guard failed, so the rule's own guard stands", refused.Script, StringComparison.Ordinal);
        Assert.Contains("set() can't run here: hook combat.guard is a query", refused.Script, StringComparison.Ordinal);
        Assert.Contains(fight.Facts.OfType<ActionFact>(), fact => fact.Who == "Glasswing" && fact.Action == "Needle volley");
        Assert.DoesNotContain(facts, fact => fact is ScriptStateFact);
    }

    [Fact]
    public void Operation_numbers_convert_like_set_and_an_unrepresentable_one_fails_the_call()
    {
        string modules = Path.Combine(Rules.RepositoryRoot, "modules");
        using TempModules scratch = new();
        string tale = ScriptedGallery(scratch, "numbers", "");
        File.Delete(Path.Combine(tale, "scripts", "tactics.ts"));
        File.WriteAllText(Path.Combine(tale, "module.json"), File.ReadAllText(Path.Combine(tale, "module.json")).Replace("\"policy\": \"\"", "\"policy\": 0", StringComparison.Ordinal));
        scratch.Write(Path.Combine("numbers", "tactical-expedition", "variables", "third.json"), """{ "type": "variable", "id": "third", "value_type": "number", "initial": "0" }""");
        scratch.Write(Path.Combine("numbers", "tactical-expedition", "scripts", "out", "tactics.js"), """
            "use strict";
            on("campaign.event", function (e) {
                if (e.event === "tactical-expedition:sentries") {
                    set("policy", 1 / 3);
                    op({ op: "set_variable", variable: "tactical-expedition:third", value: 1 / 3 });
                }

                if (e.event === "tactical-expedition:sentries_down") {
                    set("cleared", 1);
                    op({ op: "set_variable", variable: "tactical-expedition:third", value: Math.pow(10, 100) });
                }
            });
            """);

        ModuleSet set = ModuleLoader.Load(tale, [modules]);
        Assert.Empty(set.Diagnostics);
        List<PlayFact> facts = Gallery(set).Facts;

        Assert.Equal(0.333333m, Assert.Single(facts.OfType<ScriptStateFact>()).Value.Number);
        Assert.Equal(0.333333m, Assert.Single(facts.OfType<VariableFact>(), fact => fact.Variable == "third").Value.Number);
        ScriptFailedFact failed = Assert.Single(facts.OfType<ScriptFailedFact>());
        Assert.Contains("on campaign.event", failed.Call, StringComparison.Ordinal);
        Assert.Contains("op.value must be a finite number", failed.Reason, StringComparison.Ordinal);

        // The failed call applied nothing: neither its set() nor its operation.
        Assert.DoesNotContain(facts, fact => fact is ScriptStateFact { Field: "cleared" });
        Assert.Equal("""{"op":"set_variable","variable":"tactical-expedition:third","value":0.333333}""", Assert.Single(facts.OfType<ScriptOperationFact>()).Json);
    }

    /// <summary>A copy of the tactical gallery campaign named <paramref name="name"/> carrying <paramref name="script"/> and a variable for it to set.</summary>
    private static string ScriptedGallery(TempModules scratch, string name, string script)
    {
        string from = Path.Combine(Rules.RepositoryRoot, "modules", "tactical-expedition");
        string tale = Path.Combine(scratch.Root, name, "tactical-expedition");
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(tale, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        string manifest = Path.Combine(tale, "module.json");
        string text = File.ReadAllText(manifest).TrimEnd();
        File.WriteAllText(manifest, text[..^1].TrimEnd() + """
            ,
              "scripts": { "files": ["scripts/tactics.ts"], "state": { "policy": "", "cleared": 0 } }
            }
            """);
        scratch.Write(Path.Combine(name, "tactical-expedition", "variables", "sentries_cleared.json"), """{ "type": "variable", "id": "sentries_cleared", "value_type": "boolean", "initial": "false" }""");
        scratch.Write(Path.Combine(name, "tactical-expedition", "scripts", "tactics.ts"), script);
        return tale;
    }

    /// <summary>Plays the gallery's sentries fight with an automatic party; the fight and the facts of the step that ran it.</summary>
    private static (FightFact Fight, List<PlayFact> Facts) Gallery(ModuleSet set)
    {
        List<Character> party = AuthoredTacticsTests.BuildThreeActionParty(set, 11);
        Definition campaign = set.Rules!.Find(DefinitionTypes.Campaign, "tactical-expedition:tactical_expedition", out _)!;
        CampaignState state = CampaignRunner.NewState(set.Rules!, campaign, party, 9345);
        CampaignRunner runner = new(set.Rules!, state) { CollectCombatBehaviorTraces = true };
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("choose 1", DeterministicRandom.Shared);
        List<PlayFact> facts = runner.Execute("forward", DeterministicRandom.Shared);
        return (Assert.Single(facts.OfType<FightFact>()), facts);
    }

    [Fact]
    public void Numbers_cross_the_boundary_rounded_to_six_places()
    {
        Assert.Equal(0.3m, ScriptValues.Number(0.1 + 0.2, "x"));
        Assert.Equal(2.5m, ScriptValues.Number(2.5, "x"));
        Assert.Equal(0.000002m, ScriptValues.Number(0.0000015, "x"));
        Assert.Throws<ScriptValueException>(() => ScriptValues.Number(double.NaN, "x"));
        Assert.Equal(Value.Of(0.25m).Number, ScriptValues.FromScript(ScriptValues.ToScript(Value.Of(0.25m)), ExprType.Number, "x").Number);
    }

    [Fact]
    public void The_manifest_declares_scripts_and_their_state_and_reports_a_malformed_one()
    {
        using TempModules scratch = new();
        string good = scratch.Manifest("good", """
            { "format": 1, "id": "good", "kind": "campaign", "version": "0.1.0", "title": "Good", "requires": [], "provenance": "Test.",
              "scripts": { "files": ["scripts/a.ts", "scripts/deep/b.ts"], "state": { "phase": "idle", "count": 0, "lit": false } } }
            """);
        List<ModuleDiagnostic> problems = [];
        ModuleScripts scripts = ManifestReader.Read(good, problems)!.Scripts!;
        Assert.Empty(problems);
        Assert.Equal(["scripts/a.ts", "scripts/deep/b.ts"], scripts.Files);
        Assert.Equal("scripts/out/deep/b.js", ModuleScripts.CompiledPath("scripts/deep/b.ts"));
        Assert.Equal([("phase", Value.Of("idle")), ("count", Value.Of(0m)), ("lit", Value.Of(false))], scripts.State);

        string bad = scratch.Manifest("bad", """
            { "format": 1, "id": "bad", "kind": "campaign", "version": "0.1.0", "title": "Bad", "requires": [], "provenance": "Test.",
              "scripts": { "files": ["drill.js", "scripts/out/x.ts"], "state": { "Phase": "idle", "list": [] }, "entry": "x" } }
            """);
        Assert.Null(ManifestReader.Read(bad, problems));
        Assert.Contains(problems, problem => problem.Rule == "manifest.unknown-field" && problem.JsonPath == "$.scripts.entry");
        Assert.Contains(problems, problem => problem.Rule == "manifest.scripts.files" && problem.JsonPath == "$.scripts.files[0]");
        Assert.Contains(problems, problem => problem.Rule == "manifest.scripts.files" && problem.JsonPath == "$.scripts.files[1]");
        Assert.Contains(problems, problem => problem.Rule == "manifest.scripts.state" && problem.JsonPath == "$.scripts.state.Phase");
        Assert.Contains(problems, problem => problem.Rule == "manifest.scripts.state" && problem.JsonPath == "$.scripts.state.list");
    }

    /// <summary>A volley copy whose campaign module carries <paramref name="javascript"/> as its compiled script, with no TypeScript.</summary>
    private static string Probe(TempModules scratch, string javascript)
    {
        string tale = VolleyCopy.Into(scratch);
        File.Delete(Path.Combine(tale, "scripts", "drill.ts"));
        // The sergeant's panel sends the drill script's muster command, which a probe doesn't have.
        File.Delete(Path.Combine(tale, "panels.json"));
        string manifest = Path.Combine(tale, "module.json");
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("scripts/drill.ts", "scripts/probe.ts", StringComparison.Ordinal));
        scratch.Write(Path.Combine("modules", "volley-tale", "scripts", "out", "probe.js"), javascript);
        scratch.Write("none.script", "status");
        return tale;
    }

    private static (int Code, string Output) Tales(TempModules scratch, params string[] args)
    {
        using StringWriter output = new();
        int code = TalesCli.Run(args, output, scratch.Root, Baked);
        return (code, output.ToString());
    }
}
