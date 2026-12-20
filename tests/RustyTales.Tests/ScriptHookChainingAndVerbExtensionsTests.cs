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
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>
/// Verification for Milestone 2.1 (#11934):
/// requires-ordered multi-module hook chaining (dependent first), side-effect-free pass semantics
/// (discarding queued effects on <c>undefined</c> and blocking eager RNG draws before read-only
/// <c>when</c> gates), and two-phase opt-in built-in domain verb extensions (<c>extendCommand</c>).
/// </summary>
public sealed class ScriptHookChainingAndVerbExtensionsTests
{
    private static readonly DomainRegistry BuiltIn = TalesDomains.Default;

    private sealed class CountingRandom(ITalesRandom inner) : ITalesRandom
    {
        public int ScopedCalls { get; private set; }

        public int RollCalls { get; private set; }

        public ITalesRandomStream CreateScoped(ulong seed, string scope)
        {
            ScopedCalls++;
            return new CountingStream(inner.CreateScoped(seed, scope), this);
        }

        public uint DrawKeyed(ulong seed, string scope, string key, uint exclusiveMaximum)
        {
            RollCalls++;
            return inner.DrawKeyed(seed, scope, key, exclusiveMaximum);
        }

        private sealed class CountingStream(ITalesRandomStream innerStream, CountingRandom owner) : ITalesRandomStream
        {
            public uint NextBounded(uint exclusiveMaximum)
            {
                owner.RollCalls++;
                return innerStream.NextBounded(exclusiveMaximum);
            }

            public void Dispose() => innerStream.Dispose();
        }
    }

    private static (int Code, string Output) RunCli(TempModules scratch, params string[] args)
    {
        using StringWriter output = new();
        int code = TalesCli.Run(args, output, scratch.Root, BuiltIn);
        return (code, output.ToString());
    }

    private static void WriteMinimalBase(
        TempModules scratch,
        string rulesId,
        string campId,
        string? rulesScriptsJson = null,
        string? campScriptsJson = null,
        string? extraCampRequire = null)
    {
        if (!Directory.Exists(Path.Combine(scratch.Root, "tiny-art")))
        {
            scratch.Manifest("tiny-art", """
                {
                  "format": 1,
                  "id": "tiny-art",
                  "kind": "assets",
                  "version": "0.1.0",
                  "title": "Tiny Art",
                  "requires": [],
                  "provenance": "Test."
                }
                """);
        }

        string rulesScripts = rulesScriptsJson is null ? "" : $",\n  \"scripts\": {rulesScriptsJson}";
        scratch.Manifest(rulesId, $$"""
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
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "10" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "item", "id": "torch", "name": "Torch", "kind": "gear", "weight": 1, "cost": 5, "currency": "gold" }
            ]
            """);

        string campScripts = campScriptsJson is null ? "" : $",\n  \"scripts\": {campScriptsJson}";
        string extraReq = extraCampRequire is null ? "" : $",\n    {extraCampRequire}";
        scratch.Manifest(campId, $$"""
            {
              "format": 1,
              "id": "{{campId}}",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "{{campId}}",
              "requires": [
                { "id": "{{rulesId}}", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }{{extraReq}}
              ],
              "provenance": "Test."{{campScripts}}
            }
            """);

        scratch.Write(Path.Combine(campId, "campaign.json"), $$"""
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Hero",
                  "creation": "{{rulesId}}:standard",
                  "race": "{{rulesId}}:human",
                  "levels": [{ "class": "{{rulesId}}:fighter", "gain": 10 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 10, "max": 10 } },
                  "balances": { "gold": 50 },
                  "equipment": [],
                  "pack": [],
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Main",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);
    }

    private static (RuleSet Rules, CampaignRunner Runner) StartCampaign(TempModules scratch, string campId, ulong seed = 42, IReadOnlyList<string>? extensions = null)
    {
        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, campId), [scratch.Root], extensions: extensions, domains: BuiltIn);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).First();
        List<Character> party = CampaignRunner.StartingParty(rules, campaign)!;
        CampaignState state = CampaignRunner.NewState(rules, campaign, party, seed);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return (rules, runner);
    }

    [Fact]
    public void Multi_module_hooks_chain_dependent_first_discard_passing_effects_and_reject_unrelated_modules()
    {
        using TempModules scratch = new();
        WriteMinimalBase(
            scratch,
            "chain-rules",
            "chain-camp",
            rulesScriptsJson: """
                {
                  "files": ["scripts/rules.ts"],
                  "state": { "defeat_handled": 0 }
                }
                """,
            campScriptsJson: """
                {
                  "files": ["scripts/camp.ts"],
                  "state": { "mode": "pass", "leaked": 0 }
                }
                """,
            extraCampRequire: """{ "id": "chain-ext", "version": "^0.1.0" }""");

        scratch.Manifest("chain-ext", """
            {
              "format": 1,
              "id": "chain-ext",
              "kind": "extension",
              "version": "0.1.0",
              "title": "Chain Ext",
              "requires": [{ "id": "chain-rules", "version": "^0.1.0" }],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/ext.ts"],
                "state": { "ext_handled": 0, "allow_ext": false }
              }
            }
            """);

        // Ruleset (lowest precedence in chain)
        scratch.Write("chain-rules/scripts/rules.ts", """
            hook("loot.currency_multiplier", () => 1.5);
            hook("party.defeat", {
                when: () => true,
                run: (_q, state) => {
                    set("defeat_handled", state.defeat_handled + 1);
                    say("rules respawned");
                    return "chain-camp:hall/start";
                },
            });
            """);

        // Extension (middle precedence: requires chain-rules, required by chain-camp)
        scratch.Write("chain-ext/scripts/ext.ts", """
            hook("loot.currency_multiplier", (q) => q.currency === "chain-rules:gold" ? 2.0 : undefined);
            hook("party.defeat", {
                when: (_q, state) => state.allow_ext,
                run: (_q, state) => {
                    const lucky = roll(6);
                    set("ext_handled", state.ext_handled + 1);
                    say(`ext respawned roll=${lucky}`);
                    return "chain-camp:hall/start";
                },
            });
            command("ext-allow", (words) => {
                set("allow_ext", words[1] === "on");
            });
            """);

        // Campaign (highest precedence: requires chain-ext -> chain-rules)
        scratch.Write("chain-camp/scripts/camp.ts", """
            hook("loot.currency_multiplier", (q, state) => {
                if (state.mode === "camp_wins") return 3.0;
                return undefined;
            });

            // Single-function mutating hook in a chain: returning undefined MUST discard queued set()/say(),
            // and calling roll() in a chained single-function hook MUST fail without drawing dice!
            hook("party.defeat", (_q, state) => {
                if (state.mode === "camp_roll_illegal") {
                    const r = roll(6);
                    say(`bad roll=${r}`);
                    return "chain-camp:hall/start";
                }
                if (state.mode === "pass") {
                    set("leaked", state.leaked + 1);
                    say("THIS MUST BE DISCARDED ON PASS");
                    return undefined;
                }
                say("camp respawned");
                return "chain-camp:hall/start";
            });

            command("set-mode", (words) => {
                set("mode", words[1] ?? "pass");
            });

            command("trigger-defeat", (words) => {
                op({ op: "defeat_party", reason: words[1] ?? "test_wipe" });
            });
            """);

        (int valCode, string valOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "chain-camp"));
        Assert.True(valCode == TalesCli.Ok, valOut);

        (RuleSet rules, CampaignRunner runner) = StartCampaign(scratch, "chain-camp", seed: 42);

        // 1. Read-only hook chain: dependent (camp) passes -> ext answers for gold (2.0); ext passes for silver -> rules answers (1.5).
        DomainContext readCtx = new(runner.State.Domains, rules, BuiltIn, null, [], rules.Scripts);
        Assert.Equal(2.0m, readCtx.Ask(RpgHooks.LootCurrencyMultiplier, new LootCurrencyMultiplierQuery("chain-camp:hall", "chain-rules:gold", 10m))?.Multiplier);
        Assert.Equal(1.5m, readCtx.Ask(RpgHooks.LootCurrencyMultiplier, new LootCurrencyMultiplierQuery("chain-camp:hall", "chain-rules:silver", 10m))?.Multiplier);

        // When camp answers, dependent wins over ext and rules!
        runner.Execute("set-mode camp_wins", DeterministicRandom.Shared);
        Assert.Equal(3.0m, readCtx.Ask(RpgHooks.LootCurrencyMultiplier, new LootCurrencyMultiplierQuery("chain-camp:hall", "chain-rules:gold", 10m))?.Multiplier);

        // 2. Mutating hook chain with side-effect-free pass:
        //    camp returns undefined after queueing set("leaked", ...) & say(...):
        //    ALL queued effects MUST be discarded, ext's `when` returns false (0 dice), rules answers!
        runner.Execute("set-mode pass", DeterministicRandom.Shared);
        CountingRandom counting = new(DeterministicRandom.Shared);
        List<PlayFact> passFacts = runner.Execute("trigger-defeat test_wipe", counting);
        Assert.DoesNotContain(passFacts.OfType<ScriptSaidFact>(), f => f.Text.Contains("DISCARDED", StringComparison.Ordinal));
        Assert.Contains(passFacts.OfType<ScriptSaidFact>(), f => f.Text == "rules respawned");
        Assert.Equal(0, ScriptSet.Field(readCtx, rules.Scripts.FindModule("chain-camp")!, "leaked").GetInt32());
        Assert.Equal(1, ScriptSet.Field(readCtx, rules.Scripts.FindModule("chain-rules")!, "defeat_handled").GetInt32());
        Assert.Equal(0, ScriptSet.Field(readCtx, rules.Scripts.FindModule("chain-ext")!, "ext_handled").GetInt32());
        Assert.Equal(0, counting.RollCalls);

        // 3. When allow_ext is on: camp passes (0 effects, 0 dice), ext's read-only `when` accepts -> ext's `run` rolls & answers!
        runner.Execute("ext-allow on", DeterministicRandom.Shared);
        CountingRandom extCounting = new(DeterministicRandom.Shared);
        List<PlayFact> extFacts = runner.Execute("trigger-defeat ext_save", extCounting);
        Assert.Contains(extFacts.OfType<ScriptSaidFact>(), f => f.Text.StartsWith("ext respawned roll=", StringComparison.Ordinal));
        Assert.Equal(1, extCounting.RollCalls);
        Assert.Equal(0, ScriptSet.Field(readCtx, rules.Scripts.FindModule("chain-camp")!, "leaked").GetInt32());
        Assert.Equal(1, ScriptSet.Field(readCtx, rules.Scripts.FindModule("chain-ext")!, "ext_handled").GetInt32());

        // 4. Chained single-function hook attempting roll() fails cleanly with 0 RNG draws and falls through to rules!
        runner.Execute("ext-allow off", DeterministicRandom.Shared);
        runner.Execute("set-mode camp_roll_illegal", DeterministicRandom.Shared);
        CountingRandom illegalCounting = new(DeterministicRandom.Shared);
        List<PlayFact> illegalFacts = runner.Execute("trigger-defeat test_wipe", illegalCounting);
        Assert.Contains(illegalFacts.OfType<ScriptFailedFact>(), f => f.Reason.Contains("chained single-function hook party.defeat", StringComparison.Ordinal));
        Assert.Contains(illegalFacts.OfType<ScriptSaidFact>(), f => f.Text == "rules respawned");
        Assert.Equal(0, illegalCounting.RollCalls);

        // 5. Two UNRELATED extensions answering the same global hook fail at load time with script.hook-twice!
        scratch.Manifest("rival-ext", """
            {
              "format": 1,
              "id": "rival-ext",
              "kind": "extension",
              "version": "0.1.0",
              "title": "Rival Ext",
              "requires": [{ "id": "chain-rules", "version": "^0.1.0" }],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/rival.ts"] }
            }
            """);
        scratch.Write("rival-ext/scripts/rival.ts", """hook("loot.currency_multiplier", () => 9.0);""");
        (int rivalValCode, string rivalValOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "rival-ext"));
        Assert.True(rivalValCode == TalesCli.Ok, rivalValOut);

        ModuleSet conflictSet = ModuleLoader.Load(Path.Combine(scratch.Root, "chain-camp"), [scratch.Root], extensions: ["rival-ext"], domains: BuiltIn);
        Assert.Contains(conflictSet.Diagnostics, d => d.Rule == "script.hook-twice"
            && d.Message.Contains("chain-ext", StringComparison.Ordinal)
            && d.Message.Contains("rival-ext", StringComparison.Ordinal));
    }

    [Fact]
    public void Two_phase_opt_in_verb_extensions_pass_identically_refuse_cleanly_take_with_rng_and_work_in_game()
    {
        using TempModules scratch = new();

        // Baseline campaign with NO verb extensions.
        WriteMinimalBase(
            scratch,
            "base-rules",
            "base-camp",
            campScriptsJson: """
                {
                  "files": ["scripts/probe.ts"],
                  "state": { "turns": 0 }
                }
                """);
        scratch.Write("base-camp/scripts/probe.ts", """
            on("turn.after", (_ev, state) => {
                set("turns", state.turns + 1);
                say(`turn_roll=${roll(1000)}`);
            });
            """);
        (int baseVal, string baseValOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "base-camp"));
        Assert.True(baseVal == TalesCli.Ok, baseValOut);

        // Extended campaign (ext-camp requires ext-rules; both extend opted-in built-in verbs "pass" and "search").
        WriteMinimalBase(
            scratch,
            "ext-rules",
            "ext-camp",
            rulesScriptsJson: """
                {
                  "files": ["scripts/rules_ext.ts"],
                  "state": { "taken": 0 }
                }
                """,
            campScriptsJson: """
                {
                  "files": ["scripts/camp_ext.ts"],
                  "state": { "mode": "pass", "turns": 0, "bad_writes": 0 }
                }
                """);

        scratch.Write("ext-rules/scripts/rules_ext.ts", """
            extendCommand("search", {
                owner: "features",
                decide: (words) => {
                    if (words[1] === "secret-stash") return "take";
                    return "pass";
                },
                run: (_words, state) => {
                    const loot = roll(100);
                    set("taken", state.taken + 1);
                    say(`Rules extension found secret stash (${loot}g)!`);
                },
            });

            extendCommand("pass", {
                owner: "clock",
                decide: () => ({ kind: "pass" }),
                run: () => {},
            });
            """);

        scratch.Write("ext-camp/scripts/camp_ext.ts", """
            on("turn.after", (_ev, state) => {
                set("turns", state.turns + 1);
                say(`turn_roll=${roll(1000)}`);
            });

            command("set-mode", (words) => {
                set("mode", words[1] ?? "pass");
            });

            extendCommand("pass", {
                owner: "clock",
                decide: (_words, state) => {
                    if (state.mode === "bad_roll") {
                        const r = roll(6);
                        return r > 0 ? "take" : "pass";
                    }
                    if (state.mode === "bad_set") {
                        set("bad_writes", state.bad_writes + 1);
                        return "take";
                    }
                    if (state.mode === "bad_op") {
                        op({ op: "advance_time", minutes: 1 });
                        return "take";
                    }
                    if (state.mode === "refuse") {
                        return { kind: "refuse", reason: "You cannot rest here right now." };
                    }
                    if (state.mode === "take_readonly") {
                        return "take";
                    }
                    return "pass";
                },
                run: (_words, state) => {
                    if (state.mode === "take_readonly") {
                        say("Camp took pass without mutating.");
                    }
                },
            });

            extendCommand("search", {
                owner: "features",
                decide: (words, state) => {
                    if (state.mode === "camp_take" && words[1] === "secret-stash") return "take";
                    if (state.mode === "refuse_search") return { kind: "refuse", reason: "Too dark to search." };
                    return "pass";
                },
                run: () => {
                    say("Camp override took secret-stash first!");
                    set("bad_writes", 1);
                },
            });
            """);

        (int extVal, string extValOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "ext-camp"));
        Assert.True(extVal == TalesCli.Ok, extValOut);

        // 1. Seeded bit-for-bit invariance when extensions return "pass":
        //    built-in command output, same-command RNG stream position (via turn.after roll),
        //    draw count, ElapsedTurns, and Commands match baseline identically!
        (_, CampaignRunner baseRunner) = StartCampaign(scratch, "base-camp", seed: 777);
        (RuleSet extRules, CampaignRunner extRunner) = StartCampaign(scratch, "ext-camp", seed: 777);

        CountingRandom basePassRng = new(DeterministicRandom.Shared);
        CountingRandom extPassRng = new(DeterministicRandom.Shared);
        List<PlayFact> basePassFacts = baseRunner.Execute("pass", basePassRng);
        List<PlayFact> extPassFacts = extRunner.Execute("pass", extPassRng);
        Assert.Equal(
            basePassFacts.Select(f => f.Describe()),
            extPassFacts.Select(f => f.Describe().Replace("ext-camp:", "base-camp:", StringComparison.Ordinal)));
        string basePassRoll = Assert.Single(basePassFacts.OfType<ScriptSaidFact>(), f => f.Text.StartsWith("turn_roll=", StringComparison.Ordinal)).Text;
        string extPassRoll = Assert.Single(extPassFacts.OfType<ScriptSaidFact>(), f => f.Text.StartsWith("turn_roll=", StringComparison.Ordinal)).Text;
        Assert.Equal(basePassRoll, extPassRoll);
        Assert.Equal(basePassRng.RollCalls, extPassRng.RollCalls);
        Assert.Equal(1, extPassRng.RollCalls);
        Assert.Equal(baseRunner.State.ElapsedTurns, extRunner.State.ElapsedTurns);
        Assert.Equal(baseRunner.State.Commands, extRunner.State.Commands);

        CountingRandom baseSearchRng = new(DeterministicRandom.Shared);
        CountingRandom extSearchRng = new(DeterministicRandom.Shared);
        List<PlayFact> baseSearchFacts = baseRunner.Execute("search", baseSearchRng);
        List<PlayFact> extSearchFacts = extRunner.Execute("search", extSearchRng);
        Assert.Equal(
            baseSearchFacts.Select(f => f.Describe()),
            extSearchFacts.Select(f => f.Describe().Replace("ext-camp:", "base-camp:", StringComparison.Ordinal)));
        string baseSearchRoll = Assert.Single(baseSearchFacts.OfType<ScriptSaidFact>(), f => f.Text.StartsWith("turn_roll=", StringComparison.Ordinal)).Text;
        string extSearchRoll = Assert.Single(extSearchFacts.OfType<ScriptSaidFact>(), f => f.Text.StartsWith("turn_roll=", StringComparison.Ordinal)).Text;
        Assert.Equal(baseSearchRoll, extSearchRoll);
        Assert.Equal(baseSearchRng.RollCalls, extSearchRng.RollCalls);
        Assert.Equal(baseRunner.State.ElapsedTurns, extRunner.State.ElapsedTurns);

        // 2. Dependent passes -> required ruleset extension returns "take" -> runs with RNG + mutation and advances turn!
        long turnsBeforeTake = extRunner.State.ElapsedTurns;
        List<PlayFact> rulesTakeFacts = extRunner.Execute("search secret-stash", DeterministicRandom.Shared);
        Assert.Contains(rulesTakeFacts.OfType<ScriptSaidFact>(), f => f.Text.StartsWith("Rules extension found secret stash (", StringComparison.Ordinal));
        Assert.Equal(turnsBeforeTake + 1, extRunner.State.ElapsedTurns);

        // 3. Dependent returns "take" -> dependent wins over required ruleset!
        extRunner.Execute("set-mode camp_take", DeterministicRandom.Shared);
        List<PlayFact> campTakeFacts = extRunner.Execute("search secret-stash", DeterministicRandom.Shared);
        Assert.Contains(campTakeFacts.OfType<ScriptSaidFact>(), f => f.Text == "Camp override took secret-stash first!");
        Assert.DoesNotContain(campTakeFacts.OfType<ScriptSaidFact>(), f => f.Text.Contains("Rules extension", StringComparison.Ordinal));

        // 4. Read-only `decide` returning `{ kind: "refuse", reason }`: emits RefusedFact, 0 turns, 0 RNG!
        extRunner.Execute("set-mode refuse", DeterministicRandom.Shared);
        long turnsBeforeRefuse = extRunner.State.ElapsedTurns;
        CountingRandom refuseCounting = new(DeterministicRandom.Shared);
        List<PlayFact> refuseFacts = extRunner.Execute("pass", refuseCounting);
        Assert.Contains(refuseFacts.OfType<RefusedFact>(), f => f.Reason == "You cannot rest here right now.");
        Assert.Equal(turnsBeforeRefuse, extRunner.State.ElapsedTurns);
        Assert.Equal(0, refuseCounting.RollCalls);

        // 5. Attempting roll(), set(), or op() during `decide` fails cleanly with the specific refusal diagnostic
        //    without mutating state, advancing the clock via advance_time, or burning extra RNG, and falls through to built-in `pass`!
        long normalPassElapsedDelta;
        {
            long beforeNormalPass = extRunner.State.Clock.ElapsedMs;
            extRunner.Execute("set-mode pass", DeterministicRandom.Shared);
            extRunner.Execute("pass", DeterministicRandom.Shared);
            normalPassElapsedDelta = extRunner.State.Clock.ElapsedMs - beforeNormalPass;
        }

        foreach ((string badMode, string expectedFn) in new[] { ("bad_roll", "roll()"), ("bad_set", "set()"), ("bad_op", "op()") })
        {
            extRunner.Execute($"set-mode {badMode}", DeterministicRandom.Shared);
            long elapsedBefore = extRunner.State.Clock.ElapsedMs;
            CountingRandom badCounting = new(DeterministicRandom.Shared);
            List<PlayFact> badFacts = extRunner.Execute("pass", badCounting);
            Assert.Contains(badFacts.OfType<ScriptFailedFact>(), f =>
                f.Reason.Contains($"{expectedFn} can't run here", StringComparison.Ordinal)
                && f.Reason.Contains("decide phase is read-only", StringComparison.Ordinal));
            Assert.Contains(badFacts.OfType<TextFact>(), f => f.Text == "You pass a turn.");
            // Exactly 1 draw from turn.after of built-in `pass`; 0 draws from decide!
            Assert.Equal(1, badCounting.RollCalls);
            // `bad_op` tried op({ op: "advance_time", minutes: 1 }) (+60,000 ms), which must NOT apply!
            Assert.Equal(normalPassElapsedDelta, extRunner.State.Clock.ElapsedMs - elapsedBefore);
        }

        // Verify `bad_writes` was NOT incremented by `bad_set` (still 1 from earlier `camp_take`).
        DomainContext checkCtx = new(extRunner.State.Domains, extRules, BuiltIn, null, [], extRules.Scripts);
        Assert.Equal(1, ScriptSet.Field(checkCtx, extRules.Scripts.FindModule("ext-camp")!, "bad_writes").GetInt32());

        // 6. Works identically in CLI (`tales play --fail-on-refusal`) and live `GameSession`!
        scratch.Write("ext.script", """
            pass
            search secret-stash
            set-mode refuse
            pass
            """);
        (int playCode, string playOut) = RunCli(scratch, "play", "--campaign", Path.Combine(scratch.Root, "ext-camp"), "--modules", scratch.Root, "--seed", "777", "--script", "ext.script", "--fail-on-refusal");
        Assert.Equal(TalesCli.Invalid, playCode);
        Assert.Contains("You pass a turn.", playOut, StringComparison.Ordinal);
        Assert.Contains("Rules extension found secret stash (", playOut, StringComparison.Ordinal);
        Assert.Contains("You cannot rest here right now.", playOut, StringComparison.Ordinal);

        List<string> packs = new[] { "tiny-art", "ext-rules", "ext-camp" }
            .Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = new(new ModuleLibrary(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList()));
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;
            using (JsonDocument openDoc = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "777" })))
            {
                GameCommands.Run(session, engine, openDoc.RootElement);
            }

            List<PlayFact> gameTake = session.Runner!.Execute("search secret-stash", DeterministicRandom.Shared);
            Assert.Contains(gameTake.OfType<ScriptSaidFact>(), f => f.Text.StartsWith("Rules extension found secret stash (", StringComparison.Ordinal));

            session.Runner.Execute("set-mode refuse", DeterministicRandom.Shared);
            List<PlayFact> gameRefuse = session.Runner.Execute("pass", DeterministicRandom.Shared);
            Assert.Contains(gameRefuse.OfType<RefusedFact>(), f => f.Reason == "You cannot rest here right now.");
        });
    }

    [Fact]
    public void Protected_host_verbs_and_unrelated_verb_extensions_are_rejected()
    {
        using TempModules scratch = new();
        WriteMinimalBase(
            scratch,
            "guard-rules",
            "guard-camp",
            campScriptsJson: """{ "files": ["scripts/bad.ts"] }""");

        // 1. Extending a protected host verb ("help") fails TypeScript validation!
        scratch.Write("guard-camp/scripts/bad.ts", """
            extendCommand("help", {
                decide: () => "pass",
                run: () => {},
            });
            """);
        (int tsCode, string tsOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "guard-camp"));
        Assert.Equal(TalesCli.Invalid, tsCode);
        Assert.Contains("script.ts", tsOut, StringComparison.Ordinal);

        // 2. Even with hand-written JS bypassing tsc, ScriptSet.Load refuses non-extensible verbs!
        scratch.Write("guard-camp/scripts/out/bad.js", """
            "use strict";
            extendCommand("help", { decide: function () { return "pass"; }, run: function () {} });
            """);
        ModuleSet badSet = ModuleLoader.Load(Path.Combine(scratch.Root, "guard-camp"), [scratch.Root], domains: BuiltIn);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "script.command-not-extensible" && d.Message.Contains("\"help\"", StringComparison.Ordinal));

        // 3. Two unrelated extensions extending the same opted-in verb fail at load with script.command-extend-conflict!
        scratch.Write("guard-camp/scripts/bad.ts", """command("noop", () => {});""");
        (int okCamp, string okCampOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "guard-camp"));
        Assert.True(okCamp == TalesCli.Ok, okCampOut);

        foreach (string extId in new[] { "vext-a", "vext-b" })
        {
            scratch.Manifest(extId, $$"""
                {
                  "format": 1,
                  "id": "{{extId}}",
                  "kind": "extension",
                  "version": "0.1.0",
                  "title": "{{extId}}",
                  "requires": [{ "id": "guard-rules", "version": "^0.1.0" }],
                  "provenance": "Test.",
                  "scripts": { "files": ["scripts/ext.ts"] }
                }
                """);
            scratch.Write(Path.Combine(extId, "scripts", "ext.ts"), """
                extendCommand("search", {
                    owner: "features",
                    decide: () => "pass",
                    run: () => {},
                });
                """);
            (int extCode, string extOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, extId));
            Assert.True(extCode == TalesCli.Ok, extOut);
        }

        ModuleSet conflictSet = ModuleLoader.Load(Path.Combine(scratch.Root, "guard-camp"), [scratch.Root], extensions: ["vext-a", "vext-b"], domains: BuiltIn);
        Assert.Contains(conflictSet.Diagnostics, d => d.Rule == "script.command-extend-conflict"
            && d.Message.Contains("vext-a", StringComparison.Ordinal)
            && d.Message.Contains("vext-b", StringComparison.Ordinal));
    }

    private sealed class SentinelDefeatHookDomain(Action onHook) : ITalesDomain
    {
        public string Id => "test-sentinel-defeat-hook";

        public string Description => "Test sentinel defeat hook.";

        public void Register(DomainRegistration domain)
        {
            domain.Hook(RpgHooks.PartyDefeat, "test.sentinel-party-defeat", "Sentinel defeat hook.", (_, _) =>
            {
                onHook();
                return new PartyDefeatAnswer("fail-camp:hall/start");
            });
        }
    }

    [Fact]
    public void Two_phase_hook_failure_after_roll_owns_outcome_and_does_not_fall_through_to_module_or_csharp_hooks()
    {
        using TempModules scratch = new();
        WriteMinimalBase(
            scratch,
            "fail-rules",
            "fail-camp",
            rulesScriptsJson: """
                {
                  "files": ["scripts/rules.ts"],
                  "state": { "fallback_runs": 0 }
                }
                """,
            campScriptsJson: """
                {
                  "files": ["scripts/camp.ts"],
                  "state": { "mode": "undefined_after_roll", "leaked": 0 }
                }
                """);

        // Required module fallback that rolls on the same stream if reached.
        scratch.Write("fail-rules/scripts/rules.ts", """
            hook("party.defeat", {
                when: () => true,
                run: (_q, state) => {
                    const fallbackRoll = roll(6);
                    set("fallback_runs", state.fallback_runs + 1);
                    say(`rules fallback roll=${fallbackRoll}`);
                    return "fail-camp:hall/start";
                },
            });
            """);

        // Dependent two-phase hook whose `when` accepts and whose `run` rolls before failing
        // (either returning undefined via a missing map lookup or throwing an error).
        scratch.Write("fail-camp/scripts/camp.ts", """
            const destinations = new Map<string, string>();
            hook("party.defeat", {
                when: () => true,
                run: (_q, state) => {
                    const consumed = roll(6);
                    set("leaked", state.leaked + 1);
                    say(`MUST BE DISCARDED roll=${consumed}`);
                    if (state.mode === "throw_after_roll") {
                        throw new Error("boom after roll");
                    }
                    return destinations.get("missing")!;
                },
            });
            command("set-mode", (words) => {
                set("mode", words[1] ?? "undefined_after_roll");
            });
            """);

        (int valCode, string valOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "fail-camp"));
        Assert.True(valCode == TalesCli.Ok, valOut);

        int csharpFallbackCalls = 0;
        DomainRegistry registryWithCsharpHook = DomainRegistry.Build(
            BuiltIn.Domains.Concat([new SentinelDefeatHookDomain(() => csharpFallbackCalls++)]),
            defaultWorld: BuiltIn.World?.Id);

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "fail-camp"), [scratch.Root], domains: registryWithCsharpHook);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).First();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 99);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        foreach (string mode in new[] { "undefined_after_roll", "throw_after_roll" })
        {
            runner.Execute($"set-mode {mode}", DeterministicRandom.Shared);

            CountingRandom counting = new(DeterministicRandom.Shared);
            using ITalesRandomStream stream = counting.CreateScoped(99, $"test:{mode}");
            DiceRoller dice = new(counting, stream);
            List<PlayFact> facts = [];
            DomainContext ctx = new(state.Domains, rules, registryWithCsharpHook, dice, facts, rules.Scripts);

            PartyDefeatAnswer? answer = registryWithCsharpHook.Ask(
                RpgHooks.PartyDefeat,
                ctx,
                new PartyDefeatQuery("fail-camp:hall", 0));

            Assert.Null(answer);
            Assert.Contains(facts.OfType<ScriptFailedFact>(), f => f.Call == "hook party.defeat");
            Assert.DoesNotContain(facts.OfType<ScriptSaidFact>(), f => f.Text.Contains("MUST BE DISCARDED", StringComparison.Ordinal));
            Assert.DoesNotContain(facts.OfType<ScriptSaidFact>(), f => f.Text.Contains("rules fallback", StringComparison.Ordinal));
            Assert.Equal(0, ScriptSet.Field(ctx, rules.Scripts.FindModule("fail-camp")!, "leaked").GetInt32());
            Assert.Equal(0, ScriptSet.Field(ctx, rules.Scripts.FindModule("fail-rules")!, "fallback_runs").GetInt32());
            Assert.Equal(0, csharpFallbackCalls);
            // Only the accepted phase's own roll ran; no fallback rolled on the mutated stream.
            Assert.Equal(1, counting.RollCalls);
        }
    }

    [Fact]
    public void Command_extensions_honor_opt_in_of_owning_command_not_shared_verb_name()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            {
              "format": 1,
              "id": "tiny-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Tiny Art",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Write("tiny-art/healer_sprite.json", """
            { "type": "asset", "id": "healer_sprite", "media": "sheet", "file": "healer.png", "frame_size": [1, 1], "frame_count": 1, "faces": "right", "height": 0.75, "animations": { "idle": { "frames": [0], "fps": 1 } } }
            """);
        File.WriteAllBytes(
            Path.Combine(scratch.Root, "tiny-art", "healer.png"),
            Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));

        scratch.Manifest("own-rules", """
            {
              "format": 1,
              "id": "own-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Own Rules",
              "requires": [],
              "provenance": "Test."
            }
            """);

        scratch.Write("own-rules/core.json", """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "10" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "item", "id": "relic", "name": "Relic", "unknown_name": "Strange Trinket", "kind": "gear", "weight": 1, "cost": 100, "currency": "gold" },
              { "type": "body", "id": "party_body", "name": "Party", "faction": "party", "step_ms": 200 }
            ]
            """);

        scratch.Manifest("own-camp", """
            {
              "format": 1,
              "id": "own-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Own Camp",
              "requires": [
                { "id": "own-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/ext.ts"] }
            }
            """);

        scratch.Write("own-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Hero",
                  "creation": "own-rules:standard",
                  "race": "own-rules:human",
                  "levels": [{ "class": "own-rules:fighter", "gain": 10 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 10, "max": 10 } },
                  "balances": { "gold": 100 },
                  "equipment": [],
                  "pack": [{ "item": "own-rules:relic", "state": { "identified": false } }],
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "event",
                "id": "curio_shop",
                "kind": "shop",
                "text": "Welcome to the Curio Shop.",
                "items": [{ "item": "own-rules:relic" }],
                "identify_fraction": 0.1
              },
              {
                "type": "event",
                "id": "go_arena",
                "kind": "teleport",
                "area": "arena",
                "entry": "start"
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "area",
                "id": "arena",
                "name": "Arena",
                "clock": { "mode": "real_time" },
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "arena_tactics",
                "area": "arena",
                "bodies": [{ "id": "party", "body": "own-rules:party_body", "party": true }]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Main",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);

        scratch.Write("own-camp/scripts/ext.ts", """
            extendCommand("identify", {
                owner: "equipment",
                decide: () => "take",
                run: () => {
                    say("ext-identify-handled");
                },
            });
            extendCommand("pass", {
                owner: "clock",
                decide: () => "take",
                run: () => {
                    say("ext-pass-handled");
                },
            });
            """);

        (int valCode, string valOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "own-camp"));
        Assert.True(valCode == TalesCli.Ok, valOut);

        (RuleSet rules, CampaignRunner runner) = StartCampaign(scratch, "own-camp", seed: 17);

        // 1. In an open shop, `identify 1` belongs to ShopDomain (not opted in), NOT EquipmentDomain!
        Definition shopEvt = rules.Find(DefinitionTypes.Event, "own-camp:curio_shop", out _)!;
        runner.RunEvent(shopEvt, DeterministicRandom.Shared);
        List<PlayFact> shopIdFacts = runner.Execute("identify 1", DeterministicRandom.Shared);
        Assert.Contains(shopIdFacts, f => f is ItemIdentifiedFact);
        Assert.DoesNotContain(shopIdFacts.OfType<ScriptSaidFact>(), f => f.Text == "ext-identify-handled");

        // 2. Outside the shop, `identify Hero` belongs to EquipmentDomain (opted in), so the extension intercepts it!
        runner.Execute("leave", DeterministicRandom.Shared);
        List<PlayFact> fieldIdFacts = runner.Execute("identify Hero", DeterministicRandom.Shared);
        Assert.Contains(fieldIdFacts.OfType<ScriptSaidFact>(), f => f.Text == "ext-identify-handled");

        // 3. In a non-tactical exploration area, `pass` belongs to ClockDomain (opted in), so the extension intercepts it!
        List<PlayFact> explorePassFacts = runner.Execute("pass", DeterministicRandom.Shared);
        Assert.Contains(explorePassFacts.OfType<ScriptSaidFact>(), f => f.Text == "ext-pass-handled");

        // 4. In a tactical area, `pass` belongs to TacticsCommands (not opted in), so the extension must NOT intercept it!
        Definition goArenaEvt = rules.Find(DefinitionTypes.Event, "own-camp:go_arena", out _)!;
        runner.RunEvent(goArenaEvt, DeterministicRandom.Shared);
        runner.Execute("pacing turn_based", DeterministicRandom.Shared);
        List<PlayFact> tacPassFacts = runner.Execute("pass", DeterministicRandom.Shared);
        Assert.DoesNotContain(tacPassFacts.OfType<ScriptSaidFact>(), f => f.Text == "ext-pass-handled");
        Assert.DoesNotContain(tacPassFacts.OfType<TextFact>(), f => f.Text == "You pass a turn.");
        Assert.Contains(tacPassFacts, f => f is RustyTales.Core.Domains.Tactics.TacticsPacingFact || (f is RefusedFact r && r.Reason.Contains("turn-based", StringComparison.Ordinal)));
    }

    [Fact]
    public void Two_phase_shop_theft_hook_rejects_null_delegation_and_never_shifts_fallback_check_draw()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            {
              "format": 1,
              "id": "tiny-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Tiny Art",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Write("tiny-art/healer_sprite.json", """
            { "type": "asset", "id": "healer_sprite", "media": "sheet", "file": "healer.png", "frame_size": [1, 1], "frame_count": 1, "faces": "right", "height": 0.75, "animations": { "idle": { "frames": [0], "fps": 1 } } }
            """);
        File.WriteAllBytes(
            Path.Combine(scratch.Root, "tiny-art", "healer.png"),
            Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));

        scratch.Manifest("theft-rules", """
            {
              "format": 1,
              "id": "theft-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Theft Rules",
              "requires": [],
              "provenance": "Test."
            }
            """);

        scratch.Write("theft-rules/core.json", """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "10" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "item", "id": "blade", "name": "Steel Blade", "kind": "gear", "weight": 3, "cost": 100, "currency": "gold" },
              { "type": "check", "id": "bazaar_steal", "name": "Bazaar Steal", "roll": "1d20", "target": "15", "succeeds": "at-least" }
            ]
            """);

        const string CampaignDefsJson = """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Hero",
                  "creation": "theft-rules:standard",
                  "race": "theft-rules:human",
                  "levels": [{ "class": "theft-rules:fighter", "gain": 10 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 10, "max": 10 } },
                  "balances": { "gold": 50 },
                  "equipment": [],
                  "pack": [],
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "area",
                "id": "market",
                "name": "Market",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "event",
                "id": "bazaar",
                "kind": "shop",
                "text": "Welcome to the Bazaar.",
                "items": [{ "item": "theft-rules:blade" }],
                "theft": {
                  "check": "theft-rules:bazaar_steal",
                  "close_on_caught": false
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Main",
                "start": { "area": "market", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """;

        // 1. Baseline campaign with no shop.theft hook.
        scratch.Manifest("theft-base", """
            {
              "format": 1,
              "id": "theft-base",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Theft Base",
              "requires": [
                { "id": "theft-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test."
            }
            """);
        scratch.Write("theft-base/campaign.json", CampaignDefsJson);
        (int baseVal, string baseValOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "theft-base"));
        Assert.True(baseVal == TalesCli.Ok, baseValOut);

        // 2. Typed two-phase shop.theft hook returning `null` MUST fail TypeScript validation!
        scratch.Manifest("theft-camp", """
            {
              "format": 1,
              "id": "theft-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Theft Camp",
              "requires": [
                { "id": "theft-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/theft.ts"],
                "state": { "mode": "pass", "leaked": 0 }
              }
            }
            """);
        scratch.Write("theft-camp/campaign.json", CampaignDefsJson);
        scratch.Write("theft-camp/scripts/theft.ts", """
            hook("shop.theft", {
                when: () => true,
                run: () => {
                    roll(20);
                    return null;
                },
            });
            """);
        (int badNullVal, string badNullOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "theft-camp"));
        Assert.Equal(TalesCli.Invalid, badNullVal);
        Assert.Contains("script.ts", badNullOut, StringComparison.Ordinal);

        // 3. Valid two-phase shop.theft hook covering: pass (when: false), runtime null escape after roll,
        //    throw after roll, and terminal boolean success after roll.
        scratch.Write("theft-camp/scripts/theft.ts", """
            hook("shop.theft", {
                when: (_q, state) => state.mode !== "pass",
                run: (_q, state) => {
                    const drawn = roll(20);
                    set("leaked", state.leaked + 1);
                    say(`hook_draw=${drawn}`);
                    if (state.mode === "null_after_roll") {
                        return null as unknown as boolean;
                    }
                    if (state.mode === "throw_after_roll") {
                        throw new Error("boom in theft run");
                    }
                    if (state.mode === "caught") {
                        return false;
                    }
                    return true;
                },
            });
            command("set-mode", (words) => {
                set("mode", words[1] ?? "pass");
            });
            """);
        (int campVal, string campValOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "theft-camp"));
        Assert.True(campVal == TalesCli.Ok, campValOut);

        (RuleSet baseRules, CampaignRunner baseRunner) = StartCampaign(scratch, "theft-base", seed: 123);
        (RuleSet campRules, CampaignRunner campRunner) = StartCampaign(scratch, "theft-camp", seed: 123);

        baseRunner.RunEvent(baseRules.Find(DefinitionTypes.Event, "theft-base:bazaar", out _)!, DeterministicRandom.Shared);
        campRunner.RunEvent(campRules.Find(DefinitionTypes.Event, "theft-camp:bazaar", out _)!, DeterministicRandom.Shared);

        // Passing two-phase hook (`when` returns false) leaves built-in `theft.check` on exact baseline 1d20 draw!
        CountingRandom baseStealRng = new(DeterministicRandom.Shared);
        CountingRandom passStealRng = new(DeterministicRandom.Shared);
        List<PlayFact> baseStealFacts = baseRunner.Execute("steal 1", baseStealRng);
        List<PlayFact> passStealFacts = campRunner.Execute("steal 1", passStealRng);
        ShopTheftFact baseTheft = Assert.Single(baseStealFacts.OfType<ShopTheftFact>());
        ShopTheftFact passTheft = Assert.Single(passStealFacts.OfType<ShopTheftFact>());
        Assert.Equal(baseTheft.Succeeded, passTheft.Succeeded);
        Assert.Single(baseTheft.Rolls);
        Assert.Single(passTheft.Rolls);
        Assert.Equal(baseTheft.Rolls[0].Faces, passTheft.Rolls[0].Faces);
        Assert.Equal(baseStealRng.RollCalls, passStealRng.RollCalls);
        DomainContext campCtx = new(campRunner.State.Domains, campRules, BuiltIn, null, [], campRules.Scripts);
        Assert.Equal(0, ScriptSet.Field(campCtx, campRules.Scripts.FindModule("theft-camp")!, "leaked").GetInt32());

        // Accepted two-phase hook that rolls and returns null or throws MUST discard effects,
        // surface ScriptFailedFact, and NEVER fall back to `theft.check` on the mutated RNG stream!
        foreach (string failMode in new[] { "null_after_roll", "throw_after_roll" })
        {
            campRunner.Execute("leave", DeterministicRandom.Shared);
            campRunner.Execute($"set-mode {failMode}", DeterministicRandom.Shared);
            campRunner.RunEvent(campRules.Find(DefinitionTypes.Event, "theft-camp:bazaar", out _)!, DeterministicRandom.Shared);

            int packCountBefore = campRunner.State.Party[0].Pack.Copies.Count();
            CountingRandom failRng = new(DeterministicRandom.Shared);
            List<PlayFact> failFacts = campRunner.Execute("steal 1", failRng);

            Assert.Contains(failFacts.OfType<ScriptFailedFact>(), f => f.Call == "hook shop.theft");
            Assert.DoesNotContain(failFacts.OfType<ScriptSaidFact>(), f => f.Text.StartsWith("hook_draw=", StringComparison.Ordinal));
            Assert.Empty(failFacts.OfType<ShopTheftFact>());
            Assert.Equal(1, failRng.RollCalls); // Only the hook's own roll(20); theft.check did NOT run!
            Assert.Equal(0, ScriptSet.Field(campCtx, campRules.Scripts.FindModule("theft-camp")!, "leaked").GetInt32());
            Assert.Equal(packCountBefore, campRunner.State.Party[0].Pack.Copies.Count());
        }

        // Accepted two-phase hook returning a concrete boolean (`true`) commits effects and resolves cleanly without theft.check.
        campRunner.Execute("leave", DeterministicRandom.Shared);
        campRunner.Execute("set-mode succeed", DeterministicRandom.Shared);
        campRunner.RunEvent(campRules.Find(DefinitionTypes.Event, "theft-camp:bazaar", out _)!, DeterministicRandom.Shared);
        CountingRandom okRng = new(DeterministicRandom.Shared);
        List<PlayFact> okFacts = campRunner.Execute("steal 1", okRng);
        ShopTheftFact okTheft = Assert.Single(okFacts.OfType<ShopTheftFact>());
        Assert.True(okTheft.Succeeded);
        Assert.Empty(okTheft.Rolls); // Decided by hook, not theft.check.
        Assert.Equal(1, okRng.RollCalls);
        Assert.Contains(okFacts.OfType<ScriptSaidFact>(), f => f.Text.StartsWith("hook_draw=", StringComparison.Ordinal));
        Assert.Equal(1, ScriptSet.Field(campCtx, campRules.Scripts.FindModule("theft-camp")!, "leaked").GetInt32());

        // `false` remains a valid terminal caught answer for two-phase `shop.theft` (not a pass!).
        campRunner.Execute("leave", DeterministicRandom.Shared);
        campRunner.Execute("set-mode caught", DeterministicRandom.Shared);
        campRunner.RunEvent(campRules.Find(DefinitionTypes.Event, "theft-camp:bazaar", out _)!, DeterministicRandom.Shared);
        CountingRandom caughtRng = new(DeterministicRandom.Shared);
        List<PlayFact> caughtFacts = campRunner.Execute("steal 1", caughtRng);
        ShopTheftFact caughtTheft = Assert.Single(caughtFacts.OfType<ShopTheftFact>());
        Assert.False(caughtTheft.Succeeded);
        Assert.Empty(caughtTheft.Rolls); // Decided by hook (`false` = caught), not theft.check.
        Assert.Equal(1, caughtRng.RollCalls);
        Assert.Equal(2, ScriptSet.Field(campCtx, campRules.Scripts.FindModule("theft-camp")!, "leaked").GetInt32());
    }

    [Fact]
    public void Two_phase_false_delegating_hooks_reject_false_and_preserve_fallback_rng()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            {
              "format": 1,
              "id": "tiny-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Tiny Art",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Write("tiny-art/healer_sprite.json", """
            { "type": "asset", "id": "healer_sprite", "media": "sheet", "file": "healer.png", "frame_size": [1, 1], "frame_count": 1, "faces": "right", "height": 0.75, "animations": { "idle": { "frames": [0], "fps": 1 } } }
            """);
        File.WriteAllBytes(
            Path.Combine(scratch.Root, "tiny-art", "healer.png"),
            Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));

        scratch.Manifest("spell-rules", """
            {
              "format": 1,
              "id": "spell-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Spell Rules",
              "requires": [],
              "provenance": "Test."
            }
            """);

        scratch.Write("spell-rules/core.json", """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "cleric", "name": "Cleric", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              {
                "type": "spell",
                "id": "mend",
                "name": "Mend",
                "lists": { "cleric": 1 },
                "range": "self",
                "duration": "instant",
                "area": "party",
                "casting_time": "1 round",
                "description": "Heals 1d8 HP.",
                "field": {
                  "target": "ally",
                  "text": "Fallback heal runs.",
                  "operations": [{ "op": "heal", "track": "spell-rules:hp", "amount": "1d8" }]
                }
              }
            ]
            """);

        const string CampaignDefsJson = """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Hero",
                  "creation": "spell-rules:standard",
                  "race": "spell-rules:human",
                  "levels": [{ "class": "spell-rules:cleric", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 5, "max": 20 } },
                  "balances": { "gold": 50 },
                  "equipment": [],
                  "pack": [],
                  "spells": ["spell-rules:mend"],
                  "conditions": []
                }
              },
              {
                "type": "area",
                "id": "chapel",
                "name": "Chapel",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Main",
                "start": { "area": "chapel", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """;

        // 1. Baseline campaign with no spell.field_cast hook.
        scratch.Manifest("spell-base", """
            {
              "format": 1,
              "id": "spell-base",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Spell Base",
              "requires": [
                { "id": "spell-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test."
            }
            """);
        scratch.Write("spell-base/campaign.json", CampaignDefsJson);
        (int baseVal, string baseValOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "spell-base"));
        Assert.True(baseVal == TalesCli.Ok, baseValOut);

        // 2. Typed two-phase spell.field_cast hook returning `false` MUST fail TypeScript validation!
        scratch.Manifest("spell-camp", """
            {
              "format": 1,
              "id": "spell-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Spell Camp",
              "requires": [
                { "id": "spell-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/spell.ts"],
                "state": { "mode": "pass", "leaked": 0, "cast_events": 0, "script_handled_casts": 0 }
              }
            }
            """);
        scratch.Write("spell-camp/campaign.json", CampaignDefsJson);
        scratch.Write("spell-camp/scripts/spell.ts", """
            hook("spell.field_cast", {
                when: () => true,
                run: () => {
                    roll(8);
                    say("leaked");
                    return false;
                },
            });
            """);
        (int badFalseVal, string badFalseOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "spell-camp"));
        Assert.Equal(TalesCli.Invalid, badFalseVal);
        Assert.Contains("script.ts", badFalseOut, StringComparison.Ordinal);

        // 3. Runtime check: passing (`when: false`) preserves exact 1d8 heal draw; runtime `false` escape or throw
        //    after `roll(8)` discards queued effects, emits ScriptFailedFact, and does NOT run the authored 1d8 heal!
        scratch.Write("spell-camp/scripts/spell.ts", """
            hook("spell.field_cast", {
                when: (_q, state) => state.mode !== "pass",
                run: (_q, state) => {
                    const drawn = roll(8);
                    set("leaked", state.leaked + 1);
                    say(`hook_roll=${drawn}`);
                    if (state.mode === "false_after_roll") {
                        return false as unknown as true;
                    }
                    if (state.mode === "throw_after_roll") {
                        throw new Error("boom in field_cast");
                    }
                    return true;
                },
            });
            on("spell.cast", (ev, state) => {
                set("cast_events", state.cast_events + 1);
                if (ev.handled_by_script) {
                    set("script_handled_casts", state.script_handled_casts + 1);
                }
                say(`spell_cast_event=${ev.spell}:handled=${ev.handled_by_script}`);
            });
            command("set-mode", (words) => {
                set("mode", words[1] ?? "pass");
            });
            """);
        (int campVal, string campValOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "spell-camp"));
        Assert.True(campVal == TalesCli.Ok, campValOut);

        (_, CampaignRunner baseRunner) = StartCampaign(scratch, "spell-base", seed: 321);
        (RuleSet campRules, CampaignRunner campRunner) = StartCampaign(scratch, "spell-camp", seed: 321);

        // Passing two-phase hook (`when` returns false) produces the exact same 1d8 heal as baseline!
        CountingRandom baseCastRng = new(DeterministicRandom.Shared);
        CountingRandom passCastRng = new(DeterministicRandom.Shared);
        List<PlayFact> baseCastFacts = baseRunner.Execute("cast 1 mend 1", baseCastRng);
        List<PlayFact> passCastFacts = campRunner.Execute("cast 1 mend 1", passCastRng);
        Assert.Equal(baseRunner.State.Party[0].Tracks["hp"].Current, campRunner.State.Party[0].Tracks["hp"].Current);
        Assert.True(campRunner.State.Party[0].Tracks["hp"].Current > 5m);
        Assert.Equal(baseCastRng.RollCalls, passCastRng.RollCalls);
        Assert.Contains(passCastFacts.OfType<TextFact>(), f => f.Text == "Fallback heal runs.");
        Assert.Contains(passCastFacts.OfType<ScriptSaidFact>(), f => f.Text == "spell_cast_event=spell-rules:mend:handled=false");
        DomainContext campCtx = new(campRunner.State.Domains, campRules, BuiltIn, null, [], campRules.Scripts);
        Assert.Equal(0, ScriptSet.Field(campCtx, campRules.Scripts.FindModule("spell-camp")!, "leaked").GetInt32());
        Assert.Equal(1, ScriptSet.Field(campCtx, campRules.Scripts.FindModule("spell-camp")!, "cast_events").GetInt32());
        Assert.Equal(0, ScriptSet.Field(campCtx, campRules.Scripts.FindModule("spell-camp")!, "script_handled_casts").GetInt32());

        // Accepted two-phase hook that rolls 1d8 then returns `false` (escaped) or throws MUST discard effects,
        // emit ScriptFailedFact, NEVER fall back to the authored 1d8 heal, and NEVER raise `spell.cast` completion!
        foreach (string failMode in new[] { "false_after_roll", "throw_after_roll" })
        {
            campRunner.Execute($"set-mode {failMode}", DeterministicRandom.Shared);
            decimal hpBefore = campRunner.State.Party[0].Tracks["hp"].Current!.Value;
            CountingRandom failRng = new(DeterministicRandom.Shared);
            List<PlayFact> failFacts = campRunner.Execute("cast 1 mend 1", failRng);

            Assert.Contains(failFacts.OfType<ScriptFailedFact>(), f => f.Call == "hook spell.field_cast");
            Assert.DoesNotContain(failFacts.OfType<ScriptSaidFact>(), f => f.Text.StartsWith("hook_roll=", StringComparison.Ordinal));
            Assert.DoesNotContain(failFacts.OfType<ScriptSaidFact>(), f => f.Text.StartsWith("spell_cast_event=", StringComparison.Ordinal));
            Assert.DoesNotContain(failFacts.OfType<TextFact>(), f => f.Text == "Fallback heal runs.");
            Assert.Equal(hpBefore, campRunner.State.Party[0].Tracks["hp"].Current);
            Assert.Equal(1, failRng.RollCalls); // Only the hook's own roll(8); authored 1d8 heal did NOT run!
            Assert.Equal(0, ScriptSet.Field(campCtx, campRules.Scripts.FindModule("spell-camp")!, "leaked").GetInt32());
            Assert.Equal(1, ScriptSet.Field(campCtx, campRules.Scripts.FindModule("spell-camp")!, "cast_events").GetInt32());
            Assert.Equal(0, ScriptSet.Field(campCtx, campRules.Scripts.FindModule("spell-camp")!, "script_handled_casts").GetInt32());
        }

        // Accepted two-phase hook returning `true` commits effects, skips authored field block, and raises `spell.cast` with handled_by_script=true.
        campRunner.Execute("set-mode handle", DeterministicRandom.Shared);
        decimal hpBeforeHandle = campRunner.State.Party[0].Tracks["hp"].Current!.Value;
        CountingRandom handleRng = new(DeterministicRandom.Shared);
        List<PlayFact> handleFacts = campRunner.Execute("cast 1 mend 1", handleRng);
        Assert.Contains(handleFacts.OfType<ScriptSaidFact>(), f => f.Text.StartsWith("hook_roll=", StringComparison.Ordinal));
        Assert.Contains(handleFacts.OfType<ScriptSaidFact>(), f => f.Text == "spell_cast_event=spell-rules:mend:handled=true");
        Assert.DoesNotContain(handleFacts.OfType<TextFact>(), f => f.Text == "Fallback heal runs.");
        Assert.Equal(hpBeforeHandle, campRunner.State.Party[0].Tracks["hp"].Current);
        Assert.Equal(1, handleRng.RollCalls);
        Assert.Equal(1, ScriptSet.Field(campCtx, campRules.Scripts.FindModule("spell-camp")!, "leaked").GetInt32());
        Assert.Equal(2, ScriptSet.Field(campCtx, campRules.Scripts.FindModule("spell-camp")!, "cast_events").GetInt32());
        Assert.Equal(1, ScriptSet.Field(campCtx, campRules.Scripts.FindModule("spell-camp")!, "script_handled_casts").GetInt32());
    }

    private sealed class BlankUiDropHookDomain : ITalesDomain
    {
        public string Id => "test-blank-ui-drop";

        public string Description => "Test native blank ui.drop hook.";

        public void Register(DomainRegistration domain)
        {
            domain.Hook(UiHooks.UiDrop, "test.blank-ui-drop", "Returns blank string to fall through.", (_, _) => new UiDropAnswer("   "));
        }
    }

    [Fact]
    public void Ui_drop_blank_answers_fall_through_for_single_function_and_native_hooks_and_fail_cleanly_for_two_phase()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            {
              "format": 1,
              "id": "tiny-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Tiny Art",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Write("tiny-art/healer_sprite.json", """
            { "type": "asset", "id": "healer_sprite", "media": "sheet", "file": "healer.png", "frame_size": [1, 1], "frame_count": 1, "faces": "right", "height": 0.75, "animations": { "idle": { "frames": [0], "fps": 1 } } }
            """);
        File.WriteAllBytes(
            Path.Combine(scratch.Root, "tiny-art", "healer.png"),
            Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));

        scratch.Manifest("drop-rules", """
            {
              "format": 1,
              "id": "drop-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Drop Rules",
              "requires": [],
              "provenance": "Test."
            }
            """);

        scratch.Write("drop-rules/core.json", """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "cleric", "name": "Cleric", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              {
                "type": "spell",
                "id": "mend",
                "name": "Mend",
                "lists": { "cleric": 1 },
                "range": "self",
                "duration": "instant",
                "area": "party",
                "casting_time": "1 round",
                "description": "Heals 1d8 HP.",
                "field": {
                  "target": "ally",
                  "operations": [{ "op": "heal", "track": "drop-rules:hp", "amount": "1d8" }]
                }
              }
            ]
            """);

        const string CampaignDefsJson = """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Hero",
                  "creation": "drop-rules:standard",
                  "race": "drop-rules:human",
                  "levels": [{ "class": "drop-rules:cleric", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 5, "max": 20 } },
                  "balances": { "gold": 50 },
                  "equipment": [],
                  "pack": [],
                  "spells": ["drop-rules:mend"],
                  "conditions": []
                }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Main",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """;

        // 1. Single-function ui.drop returning "" falls through cleanly to built-in hotbar binding and raises ui.drop.
        scratch.Manifest("drop-single", """
            {
              "format": 1,
              "id": "drop-single",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Drop Single",
              "requires": [
                { "id": "drop-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/drops.ts"],
                "state": { "leaked": 0, "last_outcome": "" }
              }
            }
            """);
        scratch.Write("drop-single/campaign.json", CampaignDefsJson);
        scratch.Write("drop-single/scripts/drops.ts", """
            hook("ui.drop", (_q, state) => {
                set("leaked", state.leaked + 1);
                say("SHOULD BE DISCARDED");
                return "";
            });
            on("ui.drop", (ev) => {
                set("last_outcome", ev.outcome);
            });
            """);
        (int singleVal, string singleValOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "drop-single"));
        Assert.True(singleVal == TalesCli.Ok, singleValOut);

        (RuleSet singleRules, CampaignRunner singleRunner) = StartCampaign(scratch, "drop-single", seed: 9);
        List<PlayFact> singleFacts = singleRunner.Execute("ui-drop spell drop-rules:mend hotbar 3 1 -", DeterministicRandom.Shared);
        Assert.Equal("drop-rules:mend", HotbarDomain.StateOf(singleRunner.State.Domains).SlotsForMember(1)[3].Id);
        Assert.DoesNotContain(singleFacts.OfType<ScriptSaidFact>(), f => f.Text == "SHOULD BE DISCARDED");
        DomainContext singleCtx = new(singleRunner.State.Domains, singleRules, BuiltIn, null, [], singleRules.Scripts);
        Assert.Equal(0, ScriptSet.Field(singleCtx, singleRules.Scripts.FindModule("drop-single")!, "leaked").GetInt32());
        Assert.Equal("hotbar", ScriptSet.Field(singleCtx, singleRules.Scripts.FindModule("drop-single")!, "last_outcome").GetString());

        // 2. Native C# Hook returning blank string falls through cleanly to built-in hotbar binding.
        scratch.Manifest("drop-native", """
            {
              "format": 1,
              "id": "drop-native",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Drop Native",
              "requires": [
                { "id": "drop-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test."
            }
            """);
        scratch.Write("drop-native/campaign.json", CampaignDefsJson);
        DomainRegistry registryWithBlankDrop = DomainRegistry.Build(
            BuiltIn.Domains.Concat([new BlankUiDropHookDomain()]),
            defaultWorld: BuiltIn.World?.Id);
        ModuleSet nativeSet = ModuleLoader.Load(Path.Combine(scratch.Root, "drop-native"), [scratch.Root], domains: registryWithBlankDrop);
        Assert.Empty(nativeSet.Diagnostics);
        RuleSet nativeRules = nativeSet.Rules!;
        Definition nativeCamp = nativeRules.OfType(DefinitionTypes.Campaign).First();
        CampaignState nativeState = CampaignRunner.NewState(nativeRules, nativeCamp, CampaignRunner.StartingParty(nativeRules, nativeCamp)!, seed: 9);
        CampaignRunner nativeRunner = new(nativeRules, nativeState);
        nativeRunner.Begin(DeterministicRandom.Shared);
        nativeRunner.Execute("ui-drop spell drop-rules:mend hotbar 4 1 -", DeterministicRandom.Shared);
        Assert.Equal("drop-rules:mend", HotbarDomain.StateOf(nativeRunner.State.Domains).SlotsForMember(1)[4].Id);

        // 3. Two-phase ui.drop returning blank string after roll() emits ScriptFailedFact, discards queued effects,
        //    and aborts without invoking built-in portrait heal on the mutated dice stream!
        scratch.Manifest("drop-two-phase", """
            {
              "format": 1,
              "id": "drop-two-phase",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Drop Two Phase",
              "requires": [
                { "id": "drop-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/drops.ts"],
                "state": { "leaked": 0 }
              }
            }
            """);
        scratch.Write("drop-two-phase/campaign.json", CampaignDefsJson);
        scratch.Write("drop-two-phase/scripts/drops.ts", """
            hook("ui.drop", {
                when: () => true,
                run: (_q, state) => {
                    const r = roll(6);
                    set("leaked", state.leaked + 1);
                    say(`leaked_roll=${r}`);
                    return "   ";
                },
            });
            """);
        (int tpVal, string tpValOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "drop-two-phase"));
        Assert.True(tpVal == TalesCli.Ok, tpValOut);

        (RuleSet tpRules, CampaignRunner tpRunner) = StartCampaign(scratch, "drop-two-phase", seed: 9);
        CountingRandom tpRng = new(DeterministicRandom.Shared);
        List<PlayFact> tpFacts = tpRunner.Execute("ui-drop spell drop-rules:mend portrait 1 1 -", tpRng);
        Assert.Contains(tpFacts.OfType<ScriptFailedFact>(), f =>
            f.Call == "hook ui.drop"
            && f.Reason.Contains("a blank string", StringComparison.Ordinal));
        Assert.DoesNotContain(tpFacts.OfType<ScriptSaidFact>(), f => f.Text.StartsWith("leaked_roll=", StringComparison.Ordinal));
        Assert.Equal(5m, tpRunner.State.Party[0].Tracks["hp"].Current); // Built-in portrait mend (1d8) did NOT run!
        Assert.Equal(1, tpRng.RollCalls); // Only the hook's own roll(6)!
        DomainContext tpCtx = new(tpRunner.State.Domains, tpRules, BuiltIn, null, [], tpRules.Scripts);
        Assert.Equal(0, ScriptSet.Field(tpCtx, tpRules.Scripts.FindModule("drop-two-phase")!, "leaked").GetInt32());
    }

    [Fact]
    public void Passing_extension_reading_failing_views_slice_does_not_leak_diagnostics_into_builtin_output()
    {
        using TempModules scratch = new();
        WriteMinimalBase(
            scratch,
            "view-base-rules",
            "view-base-camp",
            campScriptsJson: """{ "files": ["scripts/view.ts"] }""");
        scratch.Write("view-base-camp/scripts/view.ts", """
            project("summary", () => {
                throw new Error("summary unavailable");
            });
            """);
        (int baseVal, string baseValOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "view-base-camp"));
        Assert.True(baseVal == TalesCli.Ok, baseValOut);

        WriteMinimalBase(
            scratch,
            "view-ext-rules",
            "view-ext-camp",
            campScriptsJson: """
                {
                  "files": ["scripts/view_ext.ts"],
                  "state": { "mode": "pass" }
                }
                """);
        scratch.Write("view-ext-camp/scripts/view_ext.ts", """
            project("summary", () => {
                throw new Error("summary unavailable");
            });
            command("set-mode", (words) => {
                set("mode", words[1] ?? "pass");
            });
            extendCommand("pass", {
                owner: "clock",
                decide: (_words, state) => {
                    slice("views");
                    if (state.mode === "bad_op") {
                        op({ op: "advance_time", minutes: 1 });
                    }
                    return "pass";
                },
                run: () => {},
            });
            """);
        (int extVal, string extValOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "view-ext-camp"));
        Assert.True(extVal == TalesCli.Ok, extValOut);

        scratch.Write("pass.script", "pass\n");
        (int baseCode, string baseOut) = RunCli(scratch, "play", "--campaign", Path.Combine(scratch.Root, "view-base-camp"), "--modules", scratch.Root, "--seed", "77", "--script", "pass.script");
        (int extCode, string extOut) = RunCli(scratch, "play", "--campaign", Path.Combine(scratch.Root, "view-ext-camp"), "--modules", scratch.Root, "--seed", "77", "--script", "pass.script");
        Assert.Equal(TalesCli.Ok, baseCode);
        Assert.Equal(TalesCli.Ok, extCode);
        Assert.DoesNotContain("summary unavailable", extOut, StringComparison.Ordinal);
        Assert.Equal(baseOut, extOut.Replace("view-ext-camp", "view-base-camp", StringComparison.Ordinal));

        // When `decide` itself fails (e.g. attempts op()), its own ScriptFailedFact MUST still be reported.
        scratch.Write("bad_op.script", "set-mode bad_op\npass\n");
        (int badCode, string badOut) = RunCli(scratch, "play", "--campaign", Path.Combine(scratch.Root, "view-ext-camp"), "--modules", scratch.Root, "--seed", "77", "--script", "bad_op.script");
        Assert.Equal(TalesCli.Ok, badCode);
        Assert.Contains("op() can't run here", badOut, StringComparison.Ordinal);
        Assert.DoesNotContain("summary unavailable", badOut, StringComparison.Ordinal);
    }

    [Fact]
    public void Refused_give_extension_preserves_open_conversation_while_passing_give_auto_closes_it()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            {
              "format": 1,
              "id": "tiny-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Tiny Art",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Write("tiny-art/healer_sprite.json", """
            { "type": "asset", "id": "healer_sprite", "media": "sheet", "file": "healer.png", "frame_size": [1, 1], "frame_count": 1, "faces": "right", "height": 0.75, "animations": { "idle": { "frames": [0], "fps": 1 } } }
            """);
        File.WriteAllBytes(
            Path.Combine(scratch.Root, "tiny-art", "healer.png"),
            Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));

        scratch.Manifest("give-rules", """
            {
              "format": 1,
              "id": "give-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Give Rules",
              "requires": [],
              "provenance": "Test."
            }
            """);

        scratch.Write("give-rules/core.json", """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "10" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "item", "id": "gold_ring", "name": "Gold Ring", "kind": "gear", "weight": 1, "cost": 10, "currency": "gold" }
            ]
            """);

        scratch.Manifest("give-camp", """
            {
              "format": 1,
              "id": "give-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Give Camp",
              "requires": [
                { "id": "give-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/give_ext.ts"],
                "state": { "block_give": true }
              }
            }
            """);

        scratch.Write("give-camp/campaign.json", """
            [
              { "type": "variable", "id": "ring_returned", "scope": "campaign", "value_type": "boolean", "initial": "false" },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Hero",
                  "creation": "give-rules:standard",
                  "race": "give-rules:human",
                  "levels": [{ "class": "give-rules:fighter", "gain": 10 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 10, "max": 10 } },
                  "balances": { "gold": 50 },
                  "equipment": [],
                  "pack": [{ "item": "give-rules:gold_ring" }],
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "event",
                "id": "healer_talk",
                "kind": "ask",
                "text": "Good day, traveler. Ask about my ring or herbs.",
                "topics": [
                  { "keywords": ["ring"], "text": "A magpie stole my wedding ring.", "unlocks": ["magpie"] },
                  { "keywords": ["herbs"], "text": "Fresh sage grows by the brook." }
                ],
                "default_text": "I mostly tend herbs here."
              },
              {
                "type": "event",
                "id": "ring_thanks",
                "kind": "text",
                "text": "Bless you for returning my ring!"
              },
              {
                "type": "area",
                "id": "glade",
                "name": "Healer's Glade",
                "map": ["+--+--+", "|     |", "+  +  +", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "actors": [
                  { "id": "maren", "name": "Healer Maren", "at": [0, 1], "sprite": "tiny-art:healer_sprite", "event": "healer_talk" }
                ],
                "objects": [
                  {
                    "id": "healer_counter",
                    "name": "Healer's Counter",
                    "at": [0, 0],
                    "aliases": ["counter", "healer"],
                    "verbs": [
                      {
                        "verb": "give",
                        "once": true,
                        "requires_item": "give-rules:gold_ring",
                        "consume_item": true,
                        "set": { "ring_returned": "true" },
                        "event": "ring_thanks"
                      }
                    ]
                  }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Main",
                "start": { "area": "glade", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);

        scratch.Write("give-camp/scripts/give_ext.ts", """
            extendCommand("give", {
                decide: (_words, state) => {
                    if (state.block_give) {
                        return { kind: "refuse", reason: "Keep the ring" };
                    }
                    return "pass";
                },
                run: () => {},
            });
            command("allow-give", () => {
                set("block_give", false);
            });
            """);

        (int valCode, string valOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "give-camp"));
        Assert.True(valCode == TalesCli.Ok, valOut);

        (RuleSet rules, CampaignRunner runner) = StartCampaign(scratch, "give-camp", seed: 31);
        runner.State.Inventory.Add(rules.Find(DefinitionTypes.Item, "give-rules:gold_ring", out _)!);

        // 1. Open conversation with Maren and discover the "magpie" topic.
        runner.Execute("talk to maren", DeterministicRandom.Shared);
        Assert.NotNull(runner.State.PendingAsk);
        runner.Execute("ask ring", DeterministicRandom.Shared);
        Assert.Contains("magpie", runner.State.DiscoveredAskKeywords, StringComparer.OrdinalIgnoreCase);

        // 2. Refused `give` extension MUST preserve PendingAsk and DiscoveredAskKeywords!
        List<PlayFact> refusedGive = runner.Execute("give gold_ring to healer", DeterministicRandom.Shared);
        Assert.Contains(refusedGive.OfType<RefusedFact>(), f => f.Reason == "Keep the ring");
        Assert.NotNull(runner.State.PendingAsk);
        Assert.Contains("magpie", runner.State.DiscoveredAskKeywords, StringComparer.OrdinalIgnoreCase);
        Assert.False(runner.State.Variables["ring_returned"].Boolean);

        // Conversation is still active and answers follow-up topics normally.
        List<PlayFact> followUpAsk = runner.Execute("ask herbs", DeterministicRandom.Shared);
        Assert.Contains(followUpAsk.OfType<TextFact>(), f => f.Text.Contains("Fresh sage", StringComparison.Ordinal));

        // 3. When the extension passes, the normal gift path still auto-closes PendingAsk and completes the gift!
        runner.Execute("bye", DeterministicRandom.Shared);
        runner.Execute("allow-give", DeterministicRandom.Shared);
        runner.Execute("talk to maren", DeterministicRandom.Shared);
        Assert.NotNull(runner.State.PendingAsk);
        List<PlayFact> passedGive = runner.Execute("give gold_ring to healer", DeterministicRandom.Shared);
        Assert.DoesNotContain(passedGive, f => f is RefusedFact);
        Assert.Null(runner.State.PendingAsk);
        Assert.Empty(runner.State.DiscoveredAskKeywords);
        Assert.True(runner.State.Variables["ring_returned"].Boolean);
    }

    [Fact]
    public void Single_function_hook_commits_queued_dice_using_op_on_answer_and_discards_it_on_pass()
    {
        using TempModules scratch = new();
        WriteMinimalBase(
            scratch,
            "op-rules",
            "op-camp",
            campScriptsJson: """
                {
                  "files": ["scripts/drops.ts"],
                  "state": { "handled_count": 0 }
                }
                """);

        scratch.Write("op-camp/scripts/drops.ts", """
            hook("ui.drop", (q, state) => {
                op({ op: "advance_turn", cost: 3 });
                if (q.target_kind === "panel" && q.target_id === "alchemy_pot") {
                    set("handled_count", state.handled_count + 1);
                    say(`Brewed ${q.source_id}`);
                    return "handled";
                }
                say("SHOULD BE DISCARDED");
                return null;
            });
            """);

        (int valCode, string valOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "op-camp"));
        Assert.True(valCode == TalesCli.Ok, valOut);

        (RuleSet rules, CampaignRunner runner) = StartCampaign(scratch, "op-camp", seed: 19);

        // 1. Answering "handled" commits the queued `advance_turn` (cost: 3) op using the original dice-bearing context!
        long turnsBeforeHandle = runner.State.ElapsedTurns;
        List<PlayFact> handleFacts = runner.Execute("ui-drop item op-rules:torch panel alchemy_pot 1 -", DeterministicRandom.Shared);
        Assert.DoesNotContain(handleFacts, f => f is ScriptFailedFact);
        Assert.Contains(handleFacts.OfType<ScriptOperationFact>(), f => f.Operation == "advance_turn");
        Assert.Contains(handleFacts.OfType<ScriptSaidFact>(), f => f.Text == "Brewed op-rules:torch");
        Assert.Equal(turnsBeforeHandle + 4, runner.State.ElapsedTurns); // +3 from advance_turn op, +1 from ui-drop itself
        DomainContext ctx = new(runner.State.Domains, rules, BuiltIn, null, [], rules.Scripts);
        Assert.Equal(1, ScriptSet.Field(ctx, rules.Scripts.FindModule("op-camp")!, "handled_count").GetInt32());

        // 2. Passing (`null`) discards the queued `advance_turn` (cost: 3) op and falls through cleanly to hotbar bind!
        long turnsBeforePass = runner.State.ElapsedTurns;
        List<PlayFact> passFacts = runner.Execute("ui-drop item op-rules:torch hotbar 2 1 -", DeterministicRandom.Shared);
        Assert.DoesNotContain(passFacts, f => f is ScriptFailedFact);
        Assert.DoesNotContain(passFacts.OfType<ScriptOperationFact>(), f => f.Operation == "advance_turn");
        Assert.DoesNotContain(passFacts.OfType<ScriptSaidFact>(), f => f.Text == "SHOULD BE DISCARDED");
        Assert.Equal(turnsBeforePass + 1, runner.State.ElapsedTurns); // Only ui-drop's own 1 turn, not the discarded +3!
        Assert.Equal("op-rules:torch", HotbarDomain.StateOf(runner.State.Domains).SlotsForMember(1)[2].Id);
        Assert.Equal(1, ScriptSet.Field(ctx, rules.Scripts.FindModule("op-camp")!, "handled_count").GetInt32());
    }

    [Fact]
    public void Single_function_tactics_follow_up_hook_cannot_burn_dice_before_csharp_handler_and_preserves_terminal_null()
    {
        using TempModules scratch = new();
        CampaignTests.Copy(TacticsMovementTests.Fixtures, scratch.Root);
        string art = Path.Combine(Rules.RepositoryRoot, "modules");

        // Give `reload` a rolling windup so any draw consumed before `tactics.follow_up.data` shifts its timing!
        string actionsPath = Path.Combine(scratch.Root, "tactics-rules", "actions.json");
        File.WriteAllText(
            actionsPath,
            File.ReadAllText(actionsPath).Replace("\"windup_ms\": \"2000\"", "\"windup_ms\": \"2000 + 1d6 * 100\"", StringComparison.Ordinal));

        string fireScript = """
            act fire 1
            wait 700ms
            act fire 1
            """;
        scratch.Write("fire.script", fireScript);

        // 1. Baseline without tactics-drill: `tactics.follow_up.data` starts Reload with its seeded `2000 + 1d6 * 100` windup.
        string baseTranscript = CliTranscript.Run(
            scratch.Root,
            ["play", "--campaign", "tactics-skirmish", "--modules", ".", "--modules", art, "--seed", "7", "--script", "fire.script"]);
        string? baseReloadLine = baseTranscript.Split('\n').FirstOrDefault(l => l.Contains("Hale goes on to Reload: windup (", StringComparison.Ordinal));
        Assert.True(baseReloadLine is not null, baseTranscript);

        // 2. Sole single-function `tactics.follow_up` script attempting `roll(6)` before returning `undefined`:
        //    `roll()` MUST be blocked with 0 draws consumed so C# `tactics.follow_up.data` rolls the exact same Reload windup!
        string drillTs = Path.Combine(scratch.Root, "tactics-drill", "scripts", "drill.ts");
        File.WriteAllText(drillTs, """
            hook("tactics.follow_up", () => {
                roll(6);
                return undefined;
            });
            """);
        string badTranscript = CliTranscript.Run(
            scratch.Root,
            ["module", "validate", "tactics-drill", "--modules", ".", "--modules", art],
            ["play", "--campaign", "tactics-skirmish", "--modules", ".", "--modules", art, "--extension", "tactics-drill", "--seed", "7", "--script", "fire.script"]);
        Assert.Contains("roll() can't run here", badTranscript, StringComparison.Ordinal);
        string? badReloadLine = badTranscript.Split('\n').FirstOrDefault(l => l.Contains("Hale goes on to Reload: windup (", StringComparison.Ordinal));
        Assert.Equal(baseReloadLine, badReloadLine);

        // 3. Two-phase `tactics.follow_up` returning `null` preserves `null` as the terminal "no follow-up" answer!
        File.WriteAllText(drillTs, """
            hook("tactics.follow_up", {
                when: () => true,
                run: () => null,
            });
            """);
        string nullTranscript = CliTranscript.Run(
            scratch.Root,
            ["module", "validate", "tactics-drill", "--modules", ".", "--modules", art],
            ["play", "--campaign", "tactics-skirmish", "--modules", ".", "--modules", art, "--extension", "tactics-drill", "--seed", "7", "--script", "fire.script"]);
        Assert.DoesNotContain("Script error", nullTranscript, StringComparison.Ordinal);
        Assert.DoesNotContain("Hale goes on to Reload", nullTranscript, StringComparison.Ordinal);
    }

    [Fact]
    public void Failed_two_phase_interaction_handle_preserves_consumed_subject_while_terminal_null_still_consumes_it()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            {
              "format": 1,
              "id": "tiny-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Tiny Art",
              "requires": [],
              "provenance": "Test."
            }
            """);

        scratch.Manifest("chem-rules", """
            {
              "format": 1,
              "id": "chem-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Chem Rules",
              "requires": [],
              "provenance": "Test."
            }
            """);

        scratch.Write("chem-rules/core.json", """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "10" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "item", "id": "herb", "name": "Herb", "kind": "gear", "weight": 1, "cost": 5, "currency": "gold", "tags": ["ingredient"] },
              { "type": "item", "id": "spice", "name": "Spice", "kind": "gear", "weight": 1, "cost": 5, "currency": "gold", "tags": ["spice"] },
              { "type": "item", "id": "tart", "name": "Baked Tart", "kind": "gear", "weight": 1, "cost": 15, "currency": "gold" },
              { "type": "condition", "id": "oven_lit", "name": "Lit", "light_radius": 2 }
            ]
            """);

        scratch.Manifest("chem-camp", """
            {
              "format": 1,
              "id": "chem-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Chem Camp",
              "requires": [
                { "id": "chem-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/sys.ts"],
                "state": { "mode": "throw" }
              }
            }
            """);

        scratch.Write("chem-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Hero",
                  "creation": "chem-rules:standard",
                  "race": "chem-rules:human",
                  "levels": [{ "class": "chem-rules:fighter", "gain": 10 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 10, "max": 10 } },
                  "balances": { "gold": 50 },
                  "equipment": [],
                  "pack": [{ "item": "chem-rules:herb" }, { "item": "chem-rules:spice" }],
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "interaction",
                "id": "bake_herb",
                "verbs": ["use"],
                "subject": { "kind": "item", "tags": ["ingredient"] },
                "target": { "kind": "object", "tags": ["oven"] },
                "consume_subject": true,
                "operations": [{ "op": "text", "text": "You start the recipe." }],
                "handler": "chem-camp:bake_herb"
              },
              {
                "type": "interaction",
                "id": "bake_tart",
                "verbs": ["use"],
                "subject": { "kind": "item", "tags": ["spice"] },
                "target": { "kind": "object", "tags": ["oven"] },
                "consume_subject": true,
                "operations": [{ "op": "give_item", "item": "chem-rules:tart" }],
                "handler": "chem-camp:bake_herb"
              },
              {
                "type": "area",
                "id": "kitchen",
                "name": "Kitchen",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "objects": [
                  { "id": "oven", "name": "Stone Oven", "at": [0, 0], "tags": ["oven"] }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Main",
                "start": { "area": "kitchen", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);

        scratch.Write("chem-camp/scripts/sys.ts", """
            hook("interaction.handle", {
                when: (q) => q.handler === "chem-camp:bake_herb",
                run: (q, state) => {
                    op({ op: "apply_systemic_condition", condition: "chem-rules:oven_lit", target: q.target });
                    if (state.mode === "throw") {
                        throw new Error("oven jammed");
                    }
                    return null;
                },
            });
            command("set-mode", (words) => {
                set("mode", words[1] ?? "throw");
            });
            """);

        (int valCode, string valOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "chem-camp"));
        Assert.True(valCode == TalesCli.Ok, valOut);

        (RuleSet rules, CampaignRunner runner) = StartCampaign(scratch, "chem-camp", seed: 13);
        Definition ovenLit = rules.Find(DefinitionTypes.Condition, "chem-rules:oven_lit", out _)!;
        string ovenKey = $"{runner.State.Area.QualifiedId}@oven";
        IEnumerable<ItemCopy> CarriedHerbs() => runner.State.Party[0].Pack.Copies
            .Concat(runner.State.Inventory.Copies)
            .Where(c => c.Item.QualifiedId == "chem-rules:herb");

        Assert.Single(CarriedHerbs());

        // 1. Failing two-phase interaction.handle discards the queued condition AND preserves the carried herb!
        List<PlayFact> failFacts = runner.Execute("use herb on oven", DeterministicRandom.Shared);
        Assert.Contains(failFacts.OfType<ScriptFailedFact>(), f => f.Call == "hook interaction.handle");
        Assert.Single(CarriedHerbs());
        Assert.False(runner.State.Features.ObjectStates.TryGetValue(ovenKey, out var failedOven) && failedOven.ActiveConditions.Contains(ovenLit));

        // 2. Mixed rule (authored `give_item` + throwing two-phase handler + `consume_subject: true`):
        //    because the authored reward already ran, the spice MUST be consumed so repeating the command
        //    cannot farm multiple tarts from one ingredient!
        IEnumerable<ItemCopy> CarriedItem(string qid) => runner.State.Party[0].Pack.Copies
            .Concat(runner.State.Inventory.Copies)
            .Where(c => c.Item.QualifiedId == qid);
        Assert.Single(CarriedItem("chem-rules:spice"));
        Assert.Empty(CarriedItem("chem-rules:tart"));

        List<PlayFact> mixedFirst = runner.Execute("use spice on oven", DeterministicRandom.Shared);
        Assert.Contains(mixedFirst.OfType<ScriptFailedFact>(), f => f.Call == "hook interaction.handle");
        Assert.Empty(CarriedItem("chem-rules:spice"));
        Assert.Single(CarriedItem("chem-rules:tart"));

        // Repeating the command with no spice left cannot grant a second tart!
        runner.Execute("use spice on oven", DeterministicRandom.Shared);
        Assert.Single(CarriedItem("chem-rules:tart"));

        // 3. Successful handler-only two-phase interaction.handle returning valid terminal `null` (no extra narration)
        //    commits the oven condition AND consumes the herb!
        runner.Execute("set-mode ok", DeterministicRandom.Shared);
        List<PlayFact> okFacts = runner.Execute("use herb on oven", DeterministicRandom.Shared);
        Assert.DoesNotContain(okFacts, f => f is ScriptFailedFact);
        Assert.Empty(CarriedHerbs());
        Assert.True(runner.State.Features.ObjectStates[ovenKey].ActiveConditions.Contains(ovenLit));
    }
}
