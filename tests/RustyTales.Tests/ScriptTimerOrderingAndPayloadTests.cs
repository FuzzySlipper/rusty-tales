using System.Text;
using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>
/// Verification for Milestone 1.3 (#11925): backwards-compatible <c>(state, payload?)</c>
/// timer handlers, deterministic payloads, tag replacement and <c>cancel_timer(tag)</c>,
/// global chronological cross-module timer ordering with <c>(AtMs, load order, insertion order)</c>
/// tie-breaking, same-tick live liveness checks, and single-step scheduling semantics.
/// </summary>
public sealed class ScriptTimerOrderingAndPayloadTests
{
    private static readonly DomainRegistry BuiltIn = TalesDomains.Default;

    private sealed class TimedContext(DomainState state, IDefinitionLookup definitions, DomainRegistry domains, List<PlayFact> facts, ScriptSet scripts, long nowMs)
        : DomainContext(state, definitions, domains, new DiceRoller(DeterministicRandom.Shared, 1, "timer.test"), facts, scripts)
    {
        public long CurrentMs { get; set; } = nowMs;

        public override long NowMs => CurrentMs;
    }

    private static (int Code, string Output) RunCli(TempModules scratch, params string[] args)
    {
        using StringWriter output = new();
        int code = TalesCli.Run(args, output, scratch.Root, BuiltIn);
        return (code, output.ToString());
    }

    private static (string RulesDir, string CampDir) CreatePair(
        TempModules scratch,
        string rulesId,
        string campId,
        string? rulesScriptsJson,
        string campScriptsJson)
    {
        if (!Directory.Exists(Path.Combine(scratch.Root, "tiny-art")))
        {
            scratch.Manifest("tiny-art", """
                { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
                """);
        }

        string rulesScripts = rulesScriptsJson is null ? "" : $",\n  \"scripts\": {rulesScriptsJson}";
        string rulesDir = scratch.Manifest(rulesId, $$"""
            {
              "format": 1,
              "id": "{{rulesId}}",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "{{rulesId}}",
              "requires": [],
              "provenance": "Test."{{rulesScripts}}
            }
            """);
        scratch.Write(Path.Combine(rulesId, "core.json"), """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "10" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" }
            ]
            """);

        string campDir = scratch.Manifest(campId, $$"""
            {
              "format": 1,
              "id": "{{campId}}",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "{{campId}}",
              "requires": [
                { "id": "{{rulesId}}", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": {{campScriptsJson}}
            }
            """);
        scratch.Write(Path.Combine(campId, "campaign.json"), """
            [
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "quest",
                "name": "Quest",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 }
              }
            ]
            """);
        return (rulesDir, campDir);
    }

    private static CampaignRunner StartCampaign(ModuleSet set, string rulesId, string campId)
    {
        RuleSet rules = set.Rules!;
        Definition campaign = rules.Find(DefinitionTypes.Campaign, $"{campId}:quest", out _)!;
        List<ModuleDiagnostic> problems = [];
        Character hero = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Hero", $"{rulesId}:fighter", $"{rulesId}:human", Attributes: new Dictionary<string, decimal> { ["str"] = 12 }),
            new DiceRoller(DeterministicRandom.Shared, 7, "test.hero"),
            problems)!;
        Assert.Empty(problems);
        CampaignState state = CampaignRunner.NewState(rules, campaign, [hero], seed: 7);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    [Fact]
    public void Backwards_compat_compiled_timer_reading_state_as_arg_0_runs_alongside_payload_timers()
    {
        using TempModules scratch = new();
        (_, string campDir) = CreatePair(
            scratch,
            "bc-rules",
            "bc-camp",
            rulesScriptsJson: """
            {
              "files": ["scripts/legacy.ts"],
              "state": { "smoke": true, "shots": 4 }
            }
            """,
            campScriptsJson: """
            {
              "files": ["scripts/modern.ts"],
              "state": { "label": "camp" }
            }
            """);

        // Compile bc-camp first, then replace bc-rules' compiled JS with a hand-written legacy
        // (state)-only script and delete legacy.ts to prove an existing pre-compiled module runs
        // without recompiling alongside new (state, payload) timers.
        scratch.Write(Path.Combine("bc-rules", "scripts", "legacy.ts"), """
            command("arm-legacy", () => { after(500, "clear_smoke"); });
            timer("clear_smoke", (state) => { set("smoke", !state.smoke); });
            """);

        // Modern TypeScript compiled with tsc using (state, payload) signature.
        scratch.Write(Path.Combine("bc-camp", "scripts", "modern.ts"), """
            command("arm-modern", () => {
                after(750, "detonate", { payload: { target: "door", power: 1 / 3 }, tag: "charge" });
                after(800, "explicit_null", { payload: null, tag: "null_payload" });
            });

            timer("detonate", (state, payload) => {
                const data = payload as { target: string; power: number };
                let frozen = false;
                try {
                    data.power = 999;
                } catch {
                    frozen = true;
                }

                say(`modern:${state.label}:${data.target}:${data.power}:frozen=${frozen}`);
            });

            timer("explicit_null", function (state, payload) {
                say(`null:${state.label}:isNull=${payload === null}:argc=${arguments.length}`);
            });
            """);

        (int valCode, string valOut) = RunCli(scratch, "module", "validate", campDir);
        Assert.True(valCode == TalesCli.Ok, valOut);

        File.Delete(Path.Combine(scratch.Root, "bc-rules", "scripts", "legacy.ts"));
        File.WriteAllText(Path.Combine(scratch.Root, "bc-rules", "scripts", "out", "legacy.js"), """
            "use strict";
            command("arm-legacy", function () {
                after(500, "clear_smoke");
            });
            timer("clear_smoke", function (state) {
                set("smoke", false);
                say("legacy:smoke=" + state.smoke + ":shots=" + state.shots + ":argc=" + arguments.length);
            });
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(set.Diagnostics);

        DomainState domains = DomainState.New(BuiltIn);
        List<PlayFact> facts = [];
        TimedContext ctx = new(domains, set.Rules!, BuiltIn, facts, set.Rules!.Scripts, nowMs: 100);
        Assert.True(set.Rules!.Scripts.TryRunCommand(["arm-legacy"], ctx));
        Assert.True(set.Rules!.Scripts.TryRunCommand(["arm-modern"], ctx));

        ctx.CurrentMs = 1000;
        set.Rules!.Scripts.RunTimers(ctx, 1000);

        List<string> said = facts.OfType<ScriptSaidFact>().Select(f => f.Text).ToList();
        Assert.Equal([
            "legacy:smoke=true:shots=4:argc=1",
            "modern:camp:door:0.333333:frozen=true",
            "null:camp:isNull=true:argc=2",
        ], said);
    }

    [Fact]
    public void Timers_accept_payloads_replace_by_tag_cancel_by_tag_and_round_trip_through_saves()
    {
        using TempModules scratch = new();
        (_, string campDir) = CreatePair(
            scratch,
            "tag-rules",
            "tag-camp",
            rulesScriptsJson: null,
            campScriptsJson: """
            {
              "files": ["scripts/timers.ts"],
              "state": { "fired": { "type": "string[]", "default": [] } }
            }
            """);

        scratch.Write(Path.Combine("tag-camp", "scripts", "timers.ts"), """
            command("schedule", () => {
                after(1000, "fuse", { tag: "bomb", payload: { who: "old", dmg: 1 / 3 } });
                after(1200, "fuse", { tag: "decoy", payload: { who: "decoy", dmg: 1 } });
                after(1500, "fuse", { payload: { who: "untagged", dmg: 0.1 + 0.2 } });
            });

            command("replace-and-cancel", () => {
                // Replaces "bomb" with a later deadline and new payload; cancels "decoy".
                after(2000, "fuse", { tag: "bomb", payload: { who: "new", dmg: 7 } });
                cancel_timer("decoy");
            });

            timer("fuse", (state, payload) => {
                const p = payload as { who: string; dmg: number };
                const entry = `${p.who}:${p.dmg}`;
                set("fired", [...state.fired, entry]);
                say(`fired=${entry}`);
            });
            """);

        (int valCode, string valOut) = RunCli(scratch, "module", "validate", campDir);
        Assert.True(valCode == TalesCli.Ok, valOut);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(set.Diagnostics);
        CampaignRunner runner = StartCampaign(set, "tag-rules", "tag-camp");

        runner.Execute("schedule", DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> replaceFacts = runner.Execute("replace-and-cancel", DeterministicRandom.Shared);
        Assert.Contains(replaceFacts, f => f is ScriptTimerCancelledFact { Module: "tag-camp", Tag: "decoy", Count: 1 });

        // Save mid-timer and verify tag + normalized payload persist cleanly.
        string savedJson = SaveFile.ToJson(runner.State, set);
        Assert.Contains("\"tag\": \"bomb\"", savedJson, StringComparison.Ordinal);
        Assert.Contains("\"who\": \"new\"", savedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\"decoy\"", savedJson, StringComparison.Ordinal);

        List<ModuleDiagnostic> problems = [];
        List<ModuleDiagnostic> warnings = [];
        CampaignState? reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "mid-timer.save.json", set, problems, warnings);
        Assert.Empty(problems);
        Assert.Empty(warnings);
        Assert.NotNull(reloaded);

        List<PlayFact> fireFacts = [];
        TimedContext ctx = new(reloaded!.Domains, set.Rules!, BuiltIn, fireFacts, set.Rules!.Scripts, nowMs: 2500);
        set.Rules!.Scripts.RunTimers(ctx, 2500);

        // Second tick at 3000ms must NOT refire any already-fired timer!
        ctx.CurrentMs = 3000;
        set.Rules!.Scripts.RunTimers(ctx, 3000);

        List<string> fired = fireFacts.OfType<ScriptSaidFact>().Select(f => f.Text).ToList();
        Assert.Equal(["fired=untagged:0.3", "fired=new:7"], fired);
    }

    [Fact]
    public void Cross_module_clock_jump_fires_in_global_chronological_order_and_breaks_ties_deterministically()
    {
        using TempModules scratch = new();
        (_, string campDir) = CreatePair(
            scratch,
            "ord-rules",
            "ord-camp",
            rulesScriptsJson: """{ "files": ["scripts/r.ts"] }""",
            campScriptsJson: """{ "files": ["scripts/c.ts"] }""");

        scratch.Write(Path.Combine("ord-rules", "scripts", "r.ts"), """
            command("arm-rules", () => {
                after(5000, "r_late");
                after(2000, "r_tie_1");
                after(2000, "r_tie_2");
            });
            timer("r_late", () => say("r_late@5000"));
            timer("r_tie_1", () => say("r_tie_1@2000"));
            timer("r_tie_2", () => say("r_tie_2@2000"));
            """);

        scratch.Write(Path.Combine("ord-camp", "scripts", "c.ts"), """
            command("arm-camp", () => {
                after(1000, "c_early");
                after(2000, "c_tie");
            });
            timer("c_early", () => say("c_early@1000"));
            timer("c_tie", () => say("c_tie@2000"));
            """);

        (int valCode, string valOut) = RunCli(scratch, "module", "validate", campDir);
        Assert.True(valCode == TalesCli.Ok, valOut);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(set.Diagnostics);

        DomainState domains = DomainState.New(BuiltIn);
        List<PlayFact> facts = [];
        TimedContext ctx = new(domains, set.Rules!, BuiltIn, facts, set.Rules!.Scripts, nowMs: 0);
        Assert.True(set.Rules!.Scripts.TryRunCommand(["arm-rules"], ctx));
        Assert.True(set.Rules!.Scripts.TryRunCommand(["arm-camp"], ctx));

        // Discrete clock jump straight from 0 -> 6000ms!
        // ord-camp's 1000ms timer MUST fire before ord-rules' 5000ms timer;
        // 2000ms ties break by (module load order: ord-rules then ord-camp, then in-module insertion order).
        ctx.CurrentMs = 6000;
        set.Rules!.Scripts.RunTimers(ctx, 6000);

        List<string> order = facts.OfType<ScriptSaidFact>().Select(f => f.Text).ToList();
        Assert.Equal(["c_early@1000", "r_tie_1@2000", "r_tie_2@2000", "c_tie@2000", "r_late@5000"], order);
    }

    [Fact]
    public void Dual_fuse_same_tick_cancellation_and_cross_module_owner_destruction_suppress_second_timer()
    {
        using TempModules scratch = new();
        (_, string campDir) = CreatePair(
            scratch,
            "fuse-rules",
            "fuse-camp",
            rulesScriptsJson: """
            {
              "files": ["scripts/fuse_r.ts"],
              "exports": {
                "events": {
                  "owner_destroyed": { "payload": { "record": { "tag": "string" } } }
                }
              }
            }
            """,
            campScriptsJson: """{ "files": ["scripts/fuse_c.ts"] }""");

        scratch.Write(Path.Combine("fuse-rules", "scripts", "fuse_r.ts"), """
            command("arm-cross", () => {
                after(2000, "primary_blast", { tag: "f1" });
            });
            timer("primary_blast", () => {
                say("rules:primary_blast");
                emitEvent("owner_destroyed", { tag: "camp_fuse" });
            });
            """);

        scratch.Write(Path.Combine("fuse-camp", "scripts", "fuse_c.ts"), """
            on("fuse-rules:owner_destroyed", (ev) => {
                cancel_timer(ev.tag);
            });

            command("arm-local", () => {
                after(1000, "fuse_first", { tag: "local_1" });
                after(1000, "fuse_second", { tag: "local_2" });
                after(2000, "camp_secondary", { tag: "camp_fuse" });
            });

            timer("fuse_first", () => {
                say("camp:fuse_first");
                cancel_timer("local_2");
            });
            timer("fuse_second", () => {
                say("camp:fuse_second_SHOULD_NOT_FIRE");
            });
            timer("camp_secondary", () => {
                say("camp:secondary_SHOULD_NOT_FIRE");
            });
            """);

        (int valCode, string valOut) = RunCli(scratch, "module", "validate", campDir);
        Assert.True(valCode == TalesCli.Ok, valOut);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(set.Diagnostics);

        DomainState domains = DomainState.New(BuiltIn);
        List<PlayFact> facts = [];
        TimedContext ctx = new(domains, set.Rules!, BuiltIn, facts, set.Rules!.Scripts, nowMs: 0);
        Assert.True(set.Rules!.Scripts.TryRunCommand(["arm-cross"], ctx));
        Assert.True(set.Rules!.Scripts.TryRunCommand(["arm-local"], ctx));

        ctx.CurrentMs = 3000;
        set.Rules!.Scripts.RunTimers(ctx, 3000);

        List<string> fired = facts.OfType<ScriptSaidFact>().Select(f => f.Text).ToList();
        Assert.Equal(["camp:fuse_first", "rules:primary_blast"], fired);
    }

    [Fact]
    public void Timer_scheduled_from_inside_firing_timer_callback_waits_for_next_clock_step()
    {
        using TempModules scratch = new();
        (_, string campDir) = CreatePair(
            scratch,
            "step-rules",
            "step-camp",
            rulesScriptsJson: null,
            campScriptsJson: """{ "files": ["scripts/chain.ts"] }""");

        scratch.Write(Path.Combine("step-camp", "scripts", "chain.ts"), """
            command("arm-chain", () => {
                after(1000, "first");
            });
            timer("first", () => {
                say("first_fired");
                // Scheduled while first is firing: even though AtMs (1000 + 100 = 1100) <= untilMs (5000),
                // it MUST wait for the next clock step (single-step scheduling rule).
                after(100, "second", { payload: "deferred" });
            });
            timer("second", (_state, payload) => {
                say(`second_fired:${payload}`);
            });
            """);

        (int valCode, string valOut) = RunCli(scratch, "module", "validate", campDir);
        Assert.True(valCode == TalesCli.Ok, valOut);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(set.Diagnostics);

        DomainState domains = DomainState.New(BuiltIn);
        List<PlayFact> step1Facts = [];
        TimedContext ctx = new(domains, set.Rules!, BuiltIn, step1Facts, set.Rules!.Scripts, nowMs: 0);
        Assert.True(set.Rules!.Scripts.TryRunCommand(["arm-chain"], ctx));

        // Step 1: NowMs = 1000, untilMs = 5000 -> `first` fires and schedules `second` at 1100ms.
        ctx.CurrentMs = 1000;
        set.Rules!.Scripts.RunTimers(ctx, 5000);
        Assert.Equal(["first_fired"], step1Facts.OfType<ScriptSaidFact>().Select(f => f.Text).ToList());

        // Step 2: Next clock step fires `second`!
        List<PlayFact> step2Facts = [];
        TimedContext ctx2 = new(domains, set.Rules!, BuiltIn, step2Facts, set.Rules!.Scripts, nowMs: 5000);
        set.Rules!.Scripts.RunTimers(ctx2, 5000);
        Assert.Equal(["second_fired:deferred"], step2Facts.OfType<ScriptSaidFact>().Select(f => f.Text).ToList());
    }

    [Fact]
    public void Timer_callback_advancing_time_does_not_fire_newly_scheduled_timer_or_bypass_same_tick_cancel()
    {
        using TempModules scratch = new();
        (_, string campDir) = CreatePair(
            scratch,
            "reenter-rules",
            "reenter-camp",
            rulesScriptsJson: null,
            campScriptsJson: """
            {
              "files": ["scripts/reenter.ts"],
              "state": { "log": { "type": "string[]", "default": [] } }
            }
            """);

        scratch.Write(Path.Combine("reenter-camp", "scripts", "reenter.ts"), """
            command("arm", () => {
                after(1000, "first");
                after(1000, "fuse", { tag: "fuse" });
            });

            command("step-time", () => {
                op({ op: "advance_time", minutes: 1 });
            });

            timer("first", (state) => {
                set("log", [...state.log, "first"]);
                say("first_ran");
                // Schedule `second`, then jump the clock inside the same callback, then cancel same-tick `fuse`.
                after(100, "second", { payload: "after_jump" });
                op({ op: "advance_time", minutes: 1 });
                cancel_timer("fuse");
            });

            timer("fuse", (state) => {
                set("log", [...state.log, "fuse_BAD"]);
                say("fuse_SHOULD_NOT_FIRE");
            });

            timer("second", (state, payload) => {
                set("log", [...state.log, `second:${payload}`]);
                say(`second_ran:${payload}`);
            });
            """);

        (int valCode, string valOut) = RunCli(scratch, "module", "validate", campDir);
        Assert.True(valCode == TalesCli.Ok, valOut);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(set.Diagnostics);
        CampaignRunner runner = StartCampaign(set, "reenter-rules", "reenter-camp");

        runner.Execute("arm", DeterministicRandom.Shared);

        // First independent clock advance triggers `first`. Its nested `advance_time` must NOT re-enter
        // RunTimers to fire `second` early or fire `fuse` before `cancel_timer("fuse")` runs.
        List<PlayFact> pass1 = runner.Execute("step-time", DeterministicRandom.Shared);
        List<string> said1 = pass1.OfType<ScriptSaidFact>().Select(f => f.Text).ToList();
        Assert.Equal(["first_ran"], said1);

        // `second` must still be pending and `fuse` must be gone.
        List<ScriptTimer> pendingAfterPass1 = runner.State.Domains.Get(ScriptsSection.Instance).Of("reenter-camp").Timers;
        ScriptTimer remaining = Assert.Single(pendingAfterPass1);
        Assert.Equal("second", remaining.Name);

        // Second independent clock advance fires `second`!
        List<PlayFact> pass2 = runner.Execute("step-time", DeterministicRandom.Shared);
        List<string> said2 = pass2.OfType<ScriptSaidFact>().Select(f => f.Text).ToList();
        Assert.Equal(["second_ran:after_jump"], said2);
        Assert.Empty(runner.State.Domains.Get(ScriptsSection.Instance).Of("reenter-camp").Timers);
    }

    [Fact]
    public void Timer_payload_rejects_map_set_and_non_plain_objects_at_compile_and_runtime()
    {
        using TempModules scratch = new();
        (_, string campDir) = CreatePair(
            scratch,
            "badpay-rules",
            "badpay-camp",
            rulesScriptsJson: null,
            campScriptsJson: """{ "files": ["scripts/bad.ts"] }""");

        // 1. TypeScript authoring surface rejects Map, Set, and functions (top-level, nested, and inside interfaces).
        scratch.Write(Path.Combine("badpay-camp", "scripts", "bad.ts"), """
            interface BadInterface {
                readonly bag: Map<string, number>;
            }
            timer("fuse", (_state, _payload) => {});
            command("bad-map", () => {
                after(100, "fuse", { payload: new Map([["charges", 2]]) });
            });
            command("bad-set", () => {
                after(100, "fuse", { payload: { nested: new Set([1, 2]) } });
            });
            command("bad-fn", () => {
                after(100, "fuse", { payload: { cb: () => 1 } });
            });
            command("bad-iface", () => {
                const bad: BadInterface = { bag: new Map([["a", 1]]) };
                after(100, "fuse", { payload: bad });
            });
            command("bad-opt-map", () => {
                const opts: { tag?: string; payload?: Map<string, number> } = { payload: new Map([["a", 1]]) };
                after(100, "fuse", opts);
            });
            """);

        (int badTsCode, string badTsOut) = RunCli(scratch, "module", "validate", campDir);
        Assert.NotEqual(TalesCli.Ok, badTsCode);
        Assert.Contains("Map", badTsOut, StringComparison.Ordinal);
        Assert.Contains("Set", badTsOut, StringComparison.Ordinal);
        Assert.Contains("() => number", badTsOut, StringComparison.Ordinal);
        Assert.Contains("BadInterface", badTsOut, StringComparison.Ordinal);
        Assert.Contains("TimerOptions", badTsOut, StringComparison.Ordinal);

        // 2. TypeScript authoring surface accepts valid interface-typed payloads, State directly, and nested interface records.
        scratch.Write(Path.Combine("badpay-camp", "scripts", "bad.ts"), """
            interface FusePayload {
                target: string;
                charges: number;
            }
            interface TreePayload {
                name: string;
                next?: TreePayload;
            }
            function scheduleJson(options?: { tag?: string; payload?: ScriptJsonValue }): void {
                after(140, "fuse", options);
            }
            function scheduleFuse(options?: { tag?: string; payload?: FusePayload }): void {
                after(150, "fuse", options);
            }
            timer("fuse", (_state, payload) => {
                say(`ok:${payload === undefined ? "none" : JSON.stringify(payload)}`);
            });
            command("ok-interfaces", (_words, state) => {
                const fuse: FusePayload = { target: "door", charges: 2 };
                const tree: TreePayload = { name: "root", next: { name: "leaf" } };
                after(100, "fuse", { payload: fuse });
                after(110, "fuse", { payload: state });
                after(120, "fuse", { payload: { nested: fuse, list: [fuse], tree } });
                after(130, "fuse", { payload: { ok: true, items: [1, null, "x"] } });
                scheduleJson({ tag: "j1" });
                scheduleJson({ tag: "j2", payload: { n: 7 } });
                scheduleFuse({ tag: "f1", payload: fuse });
                scheduleFuse({ tag: "f2" });
            });
            """);
        (int okCode, string okOut) = RunCli(scratch, "module", "validate", campDir);
        Assert.True(okCode == TalesCli.Ok, okOut);

        ModuleSet validSet = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(validSet.Diagnostics);
        CampaignRunner validRunner = StartCampaign(validSet, "badpay-rules", "badpay-camp");
        validRunner.Execute("ok-interfaces", DeterministicRandom.Shared);
        List<PlayFact> okFireFacts = [];
        TimedContext okCtx = new(validRunner.State.Domains, validSet.Rules!, BuiltIn, okFireFacts, validSet.Rules!.Scripts, nowMs: 500);
        validSet.Rules!.Scripts.RunTimers(okCtx, 500);
        List<string> okSaid = okFireFacts.OfType<ScriptSaidFact>().Select(f => f.Text).ToList();
        Assert.Contains("ok:{\"charges\":2,\"target\":\"door\"}", okSaid);
        Assert.Contains("ok:{\"list\":[{\"charges\":2,\"target\":\"door\"}],\"nested\":{\"charges\":2,\"target\":\"door\"},\"tree\":{\"name\":\"root\",\"next\":{\"name\":\"leaf\"}}}", okSaid);

        File.WriteAllText(Path.Combine(scratch.Root, "badpay-camp", "scripts", "out", "bad.js"), """
            "use strict";
            timer("fuse", function (_state, _payload) {});
            command("rt-map", function () {
                after(100, "fuse", { payload: new Map([["charges", 2]]) });
            });
            command("rt-set", function () {
                after(100, "fuse", { payload: new Set([1, 2]) });
            });
            command("rt-nested-map", function () {
                after(100, "fuse", { payload: { bag: new Map([["k", 1]]) } });
            });
            command("rt-array-set", function () {
                after(100, "fuse", { payload: [1, new Set(["a"])] });
            });
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(set.Diagnostics);
        CampaignRunner runner = StartCampaign(set, "badpay-rules", "badpay-camp");

        foreach ((string cmd, string expectedType) in new[]
        {
            ("rt-map", "Map"),
            ("rt-set", "Set"),
            ("rt-nested-map", "Map"),
            ("rt-array-set", "Set"),
        })
        {
            List<PlayFact> facts = runner.Execute(cmd, DeterministicRandom.Shared);
            ScriptFailedFact failed = Assert.Single(facts.OfType<ScriptFailedFact>());
            Assert.Contains(expectedType, failed.Reason, StringComparison.Ordinal);
            Assert.Empty(runner.State.Domains.Get(ScriptsSection.Instance).Of("badpay-camp").Timers);
        }
    }

    [Fact]
    public void Timer_payload_with_proto_key_preserves_own_data_properties_across_save_and_reload()
    {
        using TempModules scratch = new();
        (_, string campDir) = CreatePair(
            scratch,
            "proto-rules",
            "proto-camp",
            rulesScriptsJson: null,
            campScriptsJson: """{ "files": ["scripts/proto.ts"] }""");

        scratch.Write(Path.Combine("proto-camp", "scripts", "proto.ts"), """
            command("arm-proto", () => {
                const payload = JSON.parse('{"__proto__":{"charges":9},"charges":2}') as ScriptJsonValue;
                after(500, "fuse", { payload, tag: "proto_test" });
            });

            timer("fuse", (_state, payload) => {
                const obj = payload as Record<string, unknown>;
                const ownKeys = Object.keys(obj);
                const protoVal = obj["__proto__"] as { charges?: number } | undefined;
                const ownProto = ownKeys.indexOf("__proto__") >= 0;
                say(`charges=${obj["charges"]}:protoCharges=${protoVal?.charges}:ownProto=${ownProto}:keys=${ownKeys.join(",")}`);
            });
            """);

        (int valCode, string valOut) = RunCli(scratch, "module", "validate", campDir);
        Assert.True(valCode == TalesCli.Ok, valOut);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(set.Diagnostics);
        CampaignRunner runner = StartCampaign(set, "proto-rules", "proto-camp");

        runner.Execute("arm-proto", DeterministicRandom.Shared);

        // Save mid-timer and reload to prove both direct JSON normalization and save/reload preserve own keys.
        string savedJson = SaveFile.ToJson(runner.State, set);
        Assert.Contains("\"__proto__\"", savedJson, StringComparison.Ordinal);
        Assert.Contains("\"charges\": 2", savedJson, StringComparison.Ordinal);

        List<ModuleDiagnostic> problems = [];
        List<ModuleDiagnostic> warnings = [];
        CampaignState? reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "proto.save.json", set, problems, warnings);
        Assert.Empty(problems);
        Assert.Empty(warnings);
        Assert.NotNull(reloaded);

        List<PlayFact> fireFacts = [];
        TimedContext ctx = new(reloaded!.Domains, set.Rules!, BuiltIn, fireFacts, set.Rules!.Scripts, nowMs: 1000);
        set.Rules!.Scripts.RunTimers(ctx, 1000);

        string line = Assert.Single(fireFacts.OfType<ScriptSaidFact>()).Text;
        Assert.Equal("charges=2:protoCharges=9:ownProto=true:keys=__proto__,charges", line);
    }
}
