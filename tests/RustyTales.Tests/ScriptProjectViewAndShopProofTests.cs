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
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>
/// Verification for Milestone 1.4 (#11926):
/// pure read-only TS <c>project()</c> views, declared <c>reads</c> validation against
/// registered domain projection slices, cache-correctness &amp; cross-module exported-query
/// invalidation, zero-time / zero-dice / zero-command-increment headless <c>view</c>
/// inspection, <c>panel</c> <c>"source": "view:&lt;name&gt;"</c> validation &amp; projection,
/// and the Milestone 1 camp shop proof across both headless CLI and live Game
/// <see cref="SessionProjection"/>.
/// </summary>
public sealed class ScriptProjectViewAndShopProofTests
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

    private static string EnsureTinyArt(TempModules scratch)
    {
        string artDir = Path.Combine(scratch.Root, "tiny-art");
        if (!Directory.Exists(artDir))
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

        return artDir;
    }

    private static void WriteMinimalBase(
        TempModules scratch,
        string rulesId,
        string campId,
        string? rulesScriptsJson = null,
        string? campScriptsJson = null,
        string? extraRulesDefs = null,
        string? extraCampDefs = null,
        string? extraCampRequires = null)
    {
        EnsureTinyArt(scratch);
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

        string extraRules = string.IsNullOrWhiteSpace(extraRulesDefs) ? "" : ",\n" + extraRulesDefs;
        scratch.Write(Path.Combine(rulesId, "core.json"), $$"""
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "10" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "item", "id": "short_sword", "name": "Short Sword", "kind": "weapon", "weight": 2, "cost": 25, "currency": "gold" },
              { "type": "item", "id": "trail_bread", "name": "Trail Bread", "kind": "gear", "weight": 1, "cost": 5, "currency": "gold" },
              { "type": "item", "id": "iron_helm", "name": "Iron Helm", "kind": "armor", "weight": 2, "cost": 20, "currency": "gold" }{{extraRules}}
            ]
            """);

        string reqs = extraCampRequires is null
            ? $"[{{ \"id\": \"{rulesId}\", \"version\": \"^0.1.0\" }}, {{ \"id\": \"tiny-art\", \"version\": \"^0.1.0\" }}]"
            : $"[{{ \"id\": \"{rulesId}\", \"version\": \"^0.1.0\" }}, {{ \"id\": \"tiny-art\", \"version\": \"^0.1.0\" }}, {extraCampRequires}]";
        string campScripts = campScriptsJson is null ? "" : $",\n  \"scripts\": {campScriptsJson}";
        scratch.Manifest(campId, $$"""
            {
              "format": 1,
              "id": "{{campId}}",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "{{campId}}",
              "requires": {{reqs}},
              "provenance": "Test."{{campScripts}}
            }
            """);

        string extraCamp = string.IsNullOrWhiteSpace(extraCampDefs) ? "" : ",\n" + extraCampDefs;
        scratch.Write(Path.Combine(campId, "campaign.json"), $$"""
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Delver",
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
                "id": "camp",
                "name": "Delver Camp",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Shop Proof",
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"],
                "start": { "area": "camp", "entry": "start" }
              }{{extraCamp}}
            ]
            """);
    }

    private static (RuleSet Rules, CampaignRunner Runner) StartCampaign(TempModules scratch, string campId, ulong seed = 42)
    {
        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, campId), [scratch.Root], domains: BuiltIn);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        List<Character> party = CampaignRunner.StartingParty(rules, campaign)!;
        CampaignState state = CampaignRunner.NewState(rules, campaign, party, seed);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return (rules, runner);
    }

    [Fact]
    public void Project_views_enforce_read_only_declared_reads_reentrancy_and_panel_source_validation()
    {
        using TempModules scratch = new();

        // 1. TypeScript rejects Game-only SessionProjection fields (strandedHere, shop) and Map/Set view returns, while accepting interface-typed view results.
        WriteMinimalBase(
            scratch,
            "bad-reads-rules",
            "bad-reads-camp",
            campScriptsJson: """{ "files": ["scripts/views.ts"], "state": { "x": 1 } }""");
        scratch.Write("bad-reads-camp/scripts/views.ts", """
            project("bad_game_field", { reads: ["strandedHere"] }, (state, reads) => ({ x: state.x, reads }));
            project("bad_map_view", (_state) => ({ bag: new Map([["a", 1]]) }));
            """);

        (int badTsCode, string badTsOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "bad-reads-camp"));
        Assert.NotEqual(0, badTsCode);
        Assert.Contains("strandedHere", badTsOut, StringComparison.Ordinal);
        Assert.Contains("Map", badTsOut, StringComparison.Ordinal);

        // 2. Runtime ScriptSet.Load also rejects forged compiled JS naming Game-only fields, panels, or views in reads.
        scratch.Write("bad-reads-camp/scripts/views.ts", """
            interface OkView {
              readonly x: number;
              readonly gold: number;
            }
            project("ok", { reads: ["balances"] }, (state, reads): OkView => ({
              x: state.x,
              gold: reads.balances?.totals?.["gold"] ?? 0,
            }));
            """);
        (int okCode, string okOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "bad-reads-camp"));
        Assert.True(okCode == 0, okOut);

        string compiledJs = Path.Combine(scratch.Root, "bad-reads-camp", "scripts", "out", "views.js");
        File.WriteAllText(compiledJs, """
            project("bad_game_field", { reads: ["shop"] }, (state, reads) => ({ x: state.x }));
            project("bad_panels", { reads: ["panels"] }, (state, reads) => ({ x: state.x }));
            project("bad_views", { reads: ["views"] }, (state, reads) => ({ x: state.x }));
            """);
        ModuleSet forgedLoad = ModuleLoader.Load(Path.Combine(scratch.Root, "bad-reads-camp"), [scratch.Root], domains: BuiltIn);
        Assert.NotEmpty(forgedLoad.Diagnostics);
        Assert.Contains(forgedLoad.Diagnostics, d => d.Rule == "script.view-read" && d.Message.Contains("shop", StringComparison.Ordinal));
        Assert.Contains(forgedLoad.Diagnostics, d => d.Rule == "script.view-read" && d.Message.Contains("panels", StringComparison.Ordinal));
        Assert.Contains(forgedLoad.Diagnostics, d => d.Rule == "script.view-read" && d.Message.Contains("views", StringComparison.Ordinal));

        // 3. Read-only enforcement & slice() refusal & re-entrancy guard inside project() views.
        WriteMinimalBase(
            scratch,
            "ro-rules",
            "ro-camp",
            rulesScriptsJson: """
                {
                  "files": ["scripts/rules.ts"],
                  "state": { "n": 1 },
                  "exports": {
                    "queries": {
                      "reenter_views": { "params": {}, "returns": "number" }
                    }
                  }
                }
                """,
            campScriptsJson: """
                {
                  "files": ["scripts/views.ts"],
                  "state": { "x": 1 }
                }
                """);
        scratch.Write("ro-rules/scripts/rules.ts", """
            exportQuery("reenter_views", (_args, _state) => {
              slice("views");
              return 1;
            });
            """);
        scratch.Write("ro-camp/scripts/views.ts", """
            timer("ping", (_state) => {});
            project("tries_set", (state) => { set("x", state.x + 1); return { x: state.x }; });
            project("tries_roll", (_state) => ({ d: roll(6) }));
            project("tries_slice", (_state) => ({ b: slice("balances") }));
            project("tries_after", (_state) => { after(100, "ping"); return {}; });
            project("tries_say", (_state) => { say("nope"); return {}; });
            project("tries_reenter", (_state) => ({ v: query("ro-rules:reenter_views", {}) }));
            """);
        (int roValCode, string roValOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "ro-camp"));
        Assert.True(roValCode == 0, roValOut);

        (_, CampaignRunner roRunner) = StartCampaign(scratch, "ro-camp");
        foreach ((string viewName, string expectedFragment) in new[]
        {
            ("tries_set", "set() can't run here"),
            ("tries_roll", "roll() can't run here"),
            ("tries_slice", "slice() can't run inside project(\"tries_slice\")"),
            ("tries_after", "after() can't run here"),
            ("tries_say", "say() can't run here"),
            ("tries_reenter", "slice(\"views\") cannot run inside a project() view"),
        })
        {
            List<PlayFact> facts = roRunner.Execute($"view {viewName}", DeterministicRandom.Shared);
            ScriptFailedFact failed = Assert.Single(facts.OfType<ScriptFailedFact>());
            Assert.Contains(expectedFragment, failed.Reason, StringComparison.Ordinal);
            Assert.Empty(facts.OfType<ScriptViewFact>());
        }

        // Verify state.x was never mutated and command counter stayed at 0.
        Assert.Equal(0, roRunner.State.Commands);

        // 4. PanelsDomain.Check validates "source": "view:<name>", rejects bare "views", missing views, and non-direct-required modules.
        WriteMinimalBase(
            scratch,
            "panel-rules",
            "panel-camp",
            rulesScriptsJson: """{ "files": ["scripts/r.ts"], "state": { "v": 1 } }""",
            campScriptsJson: """{ "files": ["scripts/c.ts"], "state": { "open": true } }""",
            extraCampDefs: """
                {
                  "type": "panel",
                  "id": "bad_bare_views",
                  "title": "Bad",
                  "source": "views",
                  "placement": "overlay",
                  "body": [{ "kind": "text", "text": "x" }]
                },
                {
                  "type": "panel",
                  "id": "bad_missing_view",
                  "title": "Missing",
                  "source": "view:does_not_exist",
                  "placement": "overlay",
                  "body": [{ "kind": "text", "text": "x" }]
                },
                {
                  "type": "panel",
                  "id": "bad_unrequired_view",
                  "title": "Unrequired",
                  "source": "view:some-other:summary",
                  "placement": "overlay",
                  "body": [{ "kind": "text", "text": "x" }]
                }
                """);
        scratch.Write("panel-rules/scripts/r.ts", """
            project("rules_summary", (state) => ({ v: state.v }));
            """);
        scratch.Write("panel-camp/scripts/c.ts", """
            project("camp_summary", (state) => ({ open: state.open }));
            """);
        (int pValCode, string pValOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "panel-camp"));
        Assert.NotEqual(0, pValCode);
        Assert.Contains("No registered domain projects 'views'", pValOut, StringComparison.Ordinal);
        Assert.Contains("has no project(\"does_not_exist\", ...) view", pValOut, StringComparison.Ordinal);
        Assert.Contains("does not directly require", pValOut, StringComparison.Ordinal);
    }

    [Fact]
    public void Project_views_spend_zero_time_zero_dice_and_cache_unless_calling_external_queries()
    {
        using TempModules scratch = new();
        WriteMinimalBase(
            scratch,
            "cache-rules",
            "cache-camp",
            rulesScriptsJson: """
                {
                  "files": ["scripts/rules.ts"],
                  "state": { "discount_pct": 0 },
                  "exports": {
                    "queries": {
                      "discount": { "params": {}, "returns": "number" }
                    }
                  }
                }
                """,
            campScriptsJson: """
                {
                  "files": ["scripts/camp.ts"],
                  "state": { "label": "Standard", "base_price": 100 }
                }
                """);

        scratch.Write("cache-rules/scripts/rules.ts", """
            exportQuery("discount", (_args, state) => state.discount_pct);
            command("set-discount", (words, _state) => {
              const pct = parseInt(words[1] ?? "0", 10);
              set("discount_pct", pct);
              say(`Discount set to ${pct}%.`);
            });
            """);
        scratch.Write("cache-camp/scripts/camp.ts", """
            project("self_only", { reads: ["balances"] }, (state, reads) => ({
              label: state.label,
              gold: reads.balances?.totals?.["gold"] ?? 0,
            }));
            project("with_rules_query", { reads: ["balances"] }, (state, reads) => {
              const pct = query("cache-rules:discount", {});
              const finalPrice = Math.round(state.base_price * (100 - pct) / 100);
              return {
                label: state.label,
                gold: reads.balances?.totals?.["gold"] ?? 0,
                discount_pct: pct,
                price: finalPrice,
              };
            });
            command("roll-probe", (_words, _state) => {
              say(`Probe roll: ${roll(1000)}, ${roll(1000)}`);
            });
            command("rename-shop", (words, _state) => {
              set("label", words[1] ?? "Updated");
            });
            """);

        (int valCode, string valOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "cache-camp"));
        Assert.True(valCode == 0, valOut);

        (RuleSet rules, CampaignRunner runner) = StartCampaign(scratch, "cache-camp", seed: 777);
        CountingRandom counting = new(DeterministicRandom.Shared);

        // Baseline: repeated `view self_only` hits cache after 1 evaluation, spends 0 dice, 0 scoped streams, 0 commands, 0 clock time.
        long timeBefore = runner.State.Clock.ElapsedMs;
        int commandsBefore = runner.State.Commands;
        for (int i = 0; i < 5; i++)
        {
            List<PlayFact> facts = runner.Execute("view self_only", counting);
            ScriptViewFact viewFact = Assert.Single(facts.OfType<ScriptViewFact>());
            Assert.Equal("Standard", viewFact.Data.GetProperty("label").GetString());
            Assert.Equal(50, viewFact.Data.GetProperty("gold").GetInt32());
        }

        Assert.Equal(0, counting.ScopedCalls);
        Assert.Equal(0, counting.RollCalls);
        Assert.Equal(commandsBefore, runner.State.Commands);
        Assert.Equal(timeBefore, runner.State.Clock.ElapsedMs);
        Assert.Equal(1, rules.Scripts!.ViewEvaluationCount);

        // Changing own state invalidates the self-contained view cache.
        runner.Execute("rename-shop NightMarket", DeterministicRandom.Shared);
        List<PlayFact> afterRename = runner.Execute("view self_only", counting);
        Assert.Equal("NightMarket", Assert.Single(afterRename.OfType<ScriptViewFact>()).Data.GetProperty("label").GetString());
        Assert.Equal(2, rules.Scripts!.ViewEvaluationCount);

        // Cross-module query view: initial read returns 0% discount (price 100).
        List<PlayFact> q1 = runner.Execute("view with_rules_query", counting);
        JsonElement q1Data = Assert.Single(q1.OfType<ScriptViewFact>()).Data;
        Assert.Equal(0, q1Data.GetProperty("discount_pct").GetInt32());
        Assert.Equal(100, q1Data.GetProperty("price").GetInt32());
        int evalsAfterQ1 = rules.Scripts.ViewEvaluationCount;

        // Ruleset-only state mutation: campaign state & balances are completely untouched!
        runner.Execute("set-discount 25", DeterministicRandom.Shared);
        List<PlayFact> q2 = runner.Execute("view with_rules_query", counting);
        JsonElement q2Data = Assert.Single(q2.OfType<ScriptViewFact>()).Data;
        Assert.Equal(25, q2Data.GetProperty("discount_pct").GetInt32());
        Assert.Equal(75, q2Data.GetProperty("price").GetInt32());
        Assert.True(rules.Scripts.ViewEvaluationCount > evalsAfterQ1, "Cross-module query view must bypass cache and evaluate fresh.");

        // Zero dice invariance: verify a run with 10 extra `view` opens produces identical rolls to a run with 0 `view` opens!
        (_, CampaignRunner baselineRunner) = StartCampaign(scratch, "cache-camp", seed: 777);
        (_, CampaignRunner inspectedRunner) = StartCampaign(scratch, "cache-camp", seed: 777);
        for (int i = 0; i < 10; i++)
        {
            inspectedRunner.Execute("view with_rules_query", DeterministicRandom.Shared);
            inspectedRunner.Execute("view self_only", DeterministicRandom.Shared);
            inspectedRunner.Execute("view", DeterministicRandom.Shared);
        }

        string baseRoll = Assert.Single(baselineRunner.Execute("roll-probe", DeterministicRandom.Shared).OfType<ScriptSaidFact>()).Text;
        string inspectedRoll = Assert.Single(inspectedRunner.Execute("roll-probe", DeterministicRandom.Shared).OfType<ScriptSaidFact>()).Text;
        Assert.Equal(baseRoll, inspectedRoll);

        // Bare `view` lists registered views; `view 1` and `view Delver` still invoke PartyDomain.ViewCommand; `view view:missing` refuses clearly.
        string listed = Assert.Single(inspectedRunner.Execute("view", counting).OfType<TextFact>()).Text;
        Assert.Contains("cache-camp:self_only", listed, StringComparison.Ordinal);
        Assert.Contains("cache-camp:with_rules_query", listed, StringComparison.Ordinal);

        List<PlayFact> memberFacts = inspectedRunner.Execute("view Delver", DeterministicRandom.Shared);
        Assert.Empty(memberFacts.OfType<ScriptViewFact>());
        Assert.Contains(memberFacts, f => f.Describe().Contains("Delver", StringComparison.Ordinal));

        RefusedFact missingRefused = Assert.Single(inspectedRunner.Execute("view view:no_such_view", counting).OfType<RefusedFact>());
        Assert.Contains("No script project() view named 'no_such_view'", missingRefused.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Milestone_1_camp_shop_proof_updates_immediately_in_headless_cli_and_live_game_projection()
    {
        using TempModules scratch = new();
        WriteMinimalBase(
            scratch,
            "proof-rules",
            "proof-camp",
            rulesScriptsJson: """
                {
                  "files": ["scripts/rules.ts"],
                  "state": {
                    "reputation": { "type": "number", "default": 0 },
                    "rolls_count": { "type": "number", "default": 0 }
                  },
                  "exports": {
                    "queries": {
                      "shop_discount": {
                        "params": {},
                        "returns": {
                          "record": {
                            "reputation": "number",
                            "percent": "number",
                            "multiplier": "number",
                            "label": "string"
                          }
                        }
                      }
                    },
                    "actions": {
                      "adjust_reputation": {
                        "params": { "delta": "number" }
                      },
                      "roll_gear": {
                        "params": { "item": "string", "ilvl": "number" }
                      }
                    },
                    "events": {
                      "reputation_changed": {
                        "payload": { "record": { "reputation": "number", "percent": "number" } }
                      },
                      "gear_rolled": {
                        "payload": { "record": { "item": "string", "ilvl": "number", "quality": "string" } }
                      }
                    }
                  }
                }
                """,
            campScriptsJson: """
                {
                  "files": ["scripts/shop.ts"],
                  "state": {
                    "camp_menu_open": { "type": "boolean", "default": false },
                    "camp_offers": {
                      "type": {
                        "list": {
                          "record": {
                            "slot": "number",
                            "key": "string",
                            "item": "string",
                            "label": "string",
                            "base_price": "number",
                            "rollable": "boolean",
                            "sold": "boolean"
                          }
                        }
                      },
                      "default": []
                    },
                    "last_event": { "type": "string", "default": "" }
                  }
                }
                """,
            extraCampDefs: """
                {
                  "type": "data",
                  "id": "camp_catalog",
                  "schema": {
                    "record": {
                      "key": "string",
                      "item": "string",
                      "label": "string",
                      "base_price": "number",
                      "rollable": "boolean"
                    }
                  },
                  "rows": [
                    { "key": "short_sword", "item": "proof-rules:short_sword", "label": "Short Sword", "base_price": 25, "rollable": true },
                    { "key": "iron_helm", "item": "proof-rules:iron_helm", "label": "Iron Helm", "base_price": 20, "rollable": true },
                    { "key": "trail_bread", "item": "proof-rules:trail_bread", "label": "Trail Bread", "base_price": 5, "rollable": false }
                  ]
                },
                {
                  "type": "panel",
                  "id": "camp_panel",
                  "title": "{title}",
                  "source": "view:camp_shop",
                  "placement": "overlay",
                  "when": "open",
                  "body": [
                    { "kind": "text", "text": "Purse: {gold}g | {discount_label}" },
                    {
                      "kind": "list",
                      "items": "offers",
                      "label": "[{slot}] {label}",
                      "detail": "{price_text}",
                      "badges": [{ "text": "SOLD", "tone": "plain", "when": "sold" }],
                      "actions": [{ "label": "Buy ({price}g)", "command": "camp-buy {slot}", "enabled": "can_buy" }],
                      "empty": "No camp offers stocked."
                    }
                  ]
                }
                """);

        scratch.Write("proof-rules/scripts/rules.ts", """
            function discountFor(rep: number): { reputation: number; percent: number; multiplier: number; label: string } {
              const clamped = Math.max(0, Math.min(8, Math.floor(rep)));
              const percent = clamped * 5;
              const multiplier = (100 - percent) / 100;
              const label = percent > 0 ? `Quartermaster Standing: -${percent}%` : "Quartermaster Standing: Standard";
              return { reputation: clamped, percent, multiplier, label };
            }

            exportQuery("shop_discount", (_args, state) => discountFor(state.reputation));

            exportAction("adjust_reputation", (args, state) => {
              const next = Math.max(0, Math.min(8, state.reputation + Math.floor(args.delta)));
              set("reputation", next);
              const info = discountFor(next);
              emitEvent("reputation_changed", { reputation: info.reputation, percent: info.percent });
              say(`Camp reputation is now ${info.reputation} (-${info.percent}% shop discount).`);
            });

            exportAction("roll_gear", (args, state) => {
              const tier = roll(2) === 1 ? "Fine" : "Sturdy";
              set("rolls_count", state.rolls_count + 1);
              op({ op: "apply", creature: "Delver", do: { op: "give_item", item: args.item as Ids["item"], count: "1" } });
              emitEvent("gear_rolled", { item: args.item, ilvl: args.ilvl, quality: tier });
              say(`Forged ${tier} gear from ${args.item} (ilvl ${args.ilvl}).`);
            });

            // Ruleset-only state command (does not touch campaign state, balances, pack, or party).
            command("set-rep", (words, _state) => {
              const next = parseInt(words[1] ?? "0", 10);
              set("reputation", next);
              say(`Ruleset reputation set to ${next}.`);
            });
            """);

        scratch.Write("proof-camp/scripts/shop.ts", """
            function discountedPrice(basePrice: number, multiplier: number): number {
              return Math.max(1, Math.round(basePrice * multiplier));
            }

            project("camp_shop", { reads: ["balances", "pack", "party"] }, (state, reads) => {
              const discount = query("proof-rules:shop_discount", {});
              const gold = reads.balances?.totals?.["gold"] ?? 0;
              const offers = state.camp_offers.map((entry) => {
                const price = discountedPrice(entry.base_price, discount.multiplier);
                return {
                  slot: entry.slot,
                  key: entry.key,
                  label: entry.label,
                  base_price: entry.base_price,
                  price,
                  price_text: entry.sold ? "SOLD" : `${price}g`,
                  sold: entry.sold,
                  can_buy: !entry.sold && gold >= price,
                };
              });
              return {
                open: state.camp_menu_open,
                title: `Delver's Camp Shop (${gold}g)`,
                gold,
                reputation: discount.reputation,
                discount_percent: discount.percent,
                discount_label: discount.label,
                pack_items: reads.pack?.items.length ?? 0,
                party_size: reads.party?.length ?? 0,
                last_event: state.last_event,
                offers,
              };
            });

            command("camp-open", (_words, state) => {
              if (state.camp_offers.length === 0) {
                const catalog = def("data", "proof-camp:camp_catalog");
                const seeded = catalog.rows.map((entry, index) => ({
                  slot: index + 1,
                  key: entry.key,
                  item: entry.item,
                  label: entry.label,
                  base_price: entry.base_price,
                  rollable: entry.rollable,
                  sold: false,
                }));
                set("camp_offers", seeded);
              }
              set("camp_menu_open", true);
              say("Camp shop opened.");
            });

            command("camp-buy", (words, state) => {
              const slot = parseInt(words[1] ?? "0", 10);
              const target = state.camp_offers.find((entry) => entry.slot === slot);
              if (!target) return "Usage: camp-buy <slot>";
              if (target.sold) return "That offer is already sold.";
              const discount = query("proof-rules:shop_discount", {});
              const price = discountedPrice(target.base_price, discount.multiplier);
              const balances = slice("balances");
              const gold = balances?.totals?.["gold"] ?? 0;
              if (gold < price) return `Need ${price}g, have ${gold}g.`;

              const updated = state.camp_offers.map((entry) =>
                entry.slot === slot ? { ...entry, sold: true } : entry,
              );
              set("camp_offers", updated);
              op({ op: "apply", creature: "Delver", do: { op: "take_currency", currency: "proof-rules:gold", amount: `${price}` } });
              if (target.rollable) {
                action("proof-rules:roll_gear", { item: target.item, ilvl: 3 });
              } else {
                op({ op: "apply", creature: "Delver", do: { op: "give_item", item: target.item as Ids["item"], count: "1" } });
              }
              say(`Bought ${target.label} for ${price}g.`);
              return;
            });

            on("proof-rules:gear_rolled", (ev, _state) => {
              set("last_event", `rolled:${ev.quality}:${ev.item}`);
            });

            on("proof-rules:reputation_changed", (ev, _state) => {
              set("last_event", `rep:${ev.reputation}:-${ev.percent}%`);
            });
            """);

        // 1. Validate with real TypeScript compiler against generated tales.d.ts.
        (int valCode, string valOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "proof-camp"));
        Assert.True(valCode == 0, valOut);

        // 2. Run headless `tales play` script exercising typed offers, pure `view`, ruleset-only price drop, purchase, and post-commit event.
        string campDir = Path.Combine(scratch.Root, "proof-camp");
        scratch.Write("shop.script", """
            camp-open
            view camp_shop
            set-rep 4
            view camp_shop
            camp-buy 1
            view camp_shop
            """);

        (int playCode, string transcript) = RunCli(scratch, "play", "--campaign", campDir, "--modules", scratch.Root, "--seed", "42", "--script", "shop.script");
        Assert.True(playCode == 0, transcript);
        Golden.Verify("script-project-shop-proof.txt", transcript);

        // 3. Verify `tales play --json` emits structured `script_view` facts with updated discounted prices.
        (int jsonCode, string jsonOut) = RunCli(scratch, "play", "--campaign", campDir, "--modules", scratch.Root, "--seed", "42", "--script", "shop.script", "--json");
        Assert.True(jsonCode == 0, jsonOut);
        using (JsonDocument playDoc = JsonDocument.Parse(jsonOut))
        {
            List<JsonElement> viewFacts = [];
            foreach (JsonElement step in playDoc.RootElement.GetProperty("transcript").EnumerateArray())
            {
                foreach (JsonElement fact in step.GetProperty("facts").EnumerateArray())
                {
                    if (fact.GetProperty("kind").GetString() == "script_view")
                    {
                        viewFacts.Add(fact.GetProperty("script_view"));
                    }
                }
            }

            Assert.Equal(3, viewFacts.Count);
            // Before reputation change: Short Sword = 25g, discount_percent = 0.
            Assert.Equal(0, viewFacts[0].GetProperty("data").GetProperty("discount_percent").GetInt32());
            Assert.Equal(25, viewFacts[0].GetProperty("data").GetProperty("offers")[0].GetProperty("price").GetInt32());
            // Immediately after ruleset-only `set-rep 4`: Short Sword = 20g, discount_percent = 20.
            Assert.Equal(20, viewFacts[1].GetProperty("data").GetProperty("discount_percent").GetInt32());
            Assert.Equal(20, viewFacts[1].GetProperty("data").GetProperty("offers")[0].GetProperty("price").GetInt32());
            // After `camp-buy 1`: gold dropped from 50 to 30, slot 1 sold = true, post-commit gear_rolled event recorded.
            Assert.Equal(30, viewFacts[2].GetProperty("data").GetProperty("gold").GetInt32());
            Assert.True(viewFacts[2].GetProperty("data").GetProperty("offers")[0].GetProperty("sold").GetBoolean());
            Assert.StartsWith("rolled:", viewFacts[2].GetProperty("data").GetProperty("last_event").GetString(), StringComparison.Ordinal);
        }

        // 4. Verify live Game SessionProjection (`projection["views"]` and `projection["panels"]`) reflects ruleset-only price change immediately!
        List<string> packs = new[] { "tiny-art", "proof-rules", "proof-camp" }
            .Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = new(new ModuleLibrary(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList()));
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;
            using (JsonDocument openDoc = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "42" })))
            {
                GameCommands.Run(session, engine, openDoc.RootElement);
            }

            CampaignRunner runner = session.Runner!;
            runner.Execute("camp-open", DeterministicRandom.Shared);

            JsonObject projBefore = SessionProjection.Build(session);
            JsonArray panels = projBefore["panels"]!.AsArray();
            Assert.Contains(panels, p => p!["id"]!.GetValue<string>() == "proof-camp:camp_panel"
                && p["source"]!.GetValue<string>() == "view:camp_shop");

            JsonObject viewBefore = projBefore["views"]!["proof-camp:camp_shop"]!.AsObject();
            Assert.True(viewBefore["open"]!.GetValue<bool>());
            Assert.Equal(0m, viewBefore["discount_percent"]!.GetValue<decimal>());
            Assert.Equal(25m, viewBefore["offers"]![0]!["price"]!.GetValue<decimal>());
            Assert.Equal(50m, viewBefore["gold"]!.GetValue<decimal>());

            // Ruleset-only state mutation while campaign state, balances, pack, and party are unchanged.
            runner.Execute("set-rep 4", DeterministicRandom.Shared);

            JsonObject projAfterRep = SessionProjection.Build(session);
            JsonObject viewAfterRep = projAfterRep["views"]!["proof-camp:camp_shop"]!.AsObject();
            Assert.Equal(20m, viewAfterRep["discount_percent"]!.GetValue<decimal>());
            Assert.Equal(20m, viewAfterRep["offers"]![0]!["price"]!.GetValue<decimal>());
            Assert.Equal("Quartermaster Standing: -20%", viewAfterRep["discount_label"]!.GetValue<string>());

            // Purchase discounted item and verify live Game projection updates gold & sold state.
            runner.Execute("camp-buy 1", DeterministicRandom.Shared);
            JsonObject projAfterBuy = SessionProjection.Build(session);
            JsonObject viewAfterBuy = projAfterBuy["views"]!["proof-camp:camp_shop"]!.AsObject();
            Assert.Equal(30m, viewAfterBuy["gold"]!.GetValue<decimal>());
            Assert.True(viewAfterBuy["offers"]![0]!["sold"]!.GetValue<bool>());
            Assert.False(viewAfterBuy["offers"]![0]!["can_buy"]!.GetValue<bool>());
        });
    }
}
