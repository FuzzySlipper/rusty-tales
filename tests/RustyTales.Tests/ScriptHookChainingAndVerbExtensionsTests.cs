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
            });
            command("roll-probe", () => {
                say(`probe=${roll(1000)},${roll(1000)},${roll(1000)}`);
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
                decide: () => ({ kind: "pass" }),
                run: () => {},
            });
            """);

        scratch.Write("ext-camp/scripts/camp_ext.ts", """
            on("turn.after", (_ev, state) => {
                set("turns", state.turns + 1);
            });

            command("set-mode", (words) => {
                set("mode", words[1] ?? "pass");
            });

            command("roll-probe", () => {
                say(`probe=${roll(1000)},${roll(1000)},${roll(1000)}`);
            });

            extendCommand("pass", {
                decide: (_words, state) => {
                    if (state.mode === "bad_roll") {
                        const r = roll(6);
                        return r > 0 ? "take" : "pass";
                    }
                    if (state.mode === "bad_op") {
                        set("bad_writes", state.bad_writes + 1);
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
        //    built-in command output, next RNG draw, ElapsedTurns, and Commands match baseline identically!
        (_, CampaignRunner baseRunner) = StartCampaign(scratch, "base-camp", seed: 777);
        (RuleSet extRules, CampaignRunner extRunner) = StartCampaign(scratch, "ext-camp", seed: 777);

        List<PlayFact> basePassFacts = baseRunner.Execute("pass", DeterministicRandom.Shared);
        List<PlayFact> extPassFacts = extRunner.Execute("pass", DeterministicRandom.Shared);
        Assert.Equal(
            basePassFacts.Select(f => f.Describe()),
            extPassFacts.Select(f => f.Describe().Replace("ext-camp:", "base-camp:", StringComparison.Ordinal)));
        Assert.Equal(baseRunner.State.ElapsedTurns, extRunner.State.ElapsedTurns);
        Assert.Equal(baseRunner.State.Commands, extRunner.State.Commands);

        List<PlayFact> baseSearchFacts = baseRunner.Execute("search", DeterministicRandom.Shared);
        List<PlayFact> extSearchFacts = extRunner.Execute("search", DeterministicRandom.Shared);
        Assert.Equal(
            baseSearchFacts.Select(f => f.Describe()),
            extSearchFacts.Select(f => f.Describe().Replace("ext-camp:", "base-camp:", StringComparison.Ordinal)));
        Assert.Equal(baseRunner.State.ElapsedTurns, extRunner.State.ElapsedTurns);

        string baseRoll = Assert.Single(baseRunner.Execute("roll-probe", DeterministicRandom.Shared).OfType<ScriptSaidFact>()).Text;
        string extRoll = Assert.Single(extRunner.Execute("roll-probe", DeterministicRandom.Shared).OfType<ScriptSaidFact>()).Text;
        Assert.Equal(baseRoll, extRoll);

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

        // 5. Attempting roll() or set()/op() during `decide` fails cleanly without mutating state or burning RNG, and falls through to built-in `pass`!
        foreach (string badMode in new[] { "bad_roll", "bad_op" })
        {
            extRunner.Execute($"set-mode {badMode}", DeterministicRandom.Shared);
            CountingRandom badCounting = new(DeterministicRandom.Shared);
            List<PlayFact> badFacts = extRunner.Execute("pass", badCounting);
            Assert.Contains(badFacts.OfType<ScriptFailedFact>(), f => f.Reason.Contains("decide phase is read-only", StringComparison.Ordinal));
            Assert.Contains(badFacts.OfType<TextFact>(), f => f.Text == "You pass a turn.");
            Assert.Equal(0, badCounting.RollCalls);
        }

        // Verify `bad_writes` was NOT incremented by `bad_op` (still 1 from earlier `camp_take`).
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
}
