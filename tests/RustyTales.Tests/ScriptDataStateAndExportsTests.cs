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
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Kernel.Scripts;
using RustyTales.Presentation;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>
/// End-to-end verification for Milestone 1.1 (#11923) and Milestone 1.2 (#11924):
/// structured <c>scripts.state</c> with save evolution, deterministic ES2022 stdlib,
/// typed <c>"type": "data"</c> definitions and <c>"meta"</c> bags, effective post-<c>extends</c>/
/// post-<c>patch</c> <c>def()</c>/<c>defs()</c>, direct-<c>requires</c> visibility alignment,
/// and cross-module CQRS <c>exportQuery</c>/<c>exportAction</c>/<c>emitEvent</c> including
/// zero-source <c>.ts</c>-stripped packed <c>.rpak</c> discovery.
/// </summary>
public sealed class ScriptDataStateAndExportsTests
{
    private static readonly DomainRegistry BuiltIn = TalesDomains.Default;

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

    private static (string RulesDir, string CampDir) CreateMinimalRulesetAndCampaign(
        TempModules scratch,
        string rulesId,
        string campId,
        string? rulesScriptsJson = null,
        string? campScriptsJson = null,
        string? extraCampRequire = null)
    {
        EnsureTinyArt(scratch);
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
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              {
                "type": "item",
                "id": "torch",
                "name": "Torch",
                "kind": "gear",
                "weight": 1,
                "cost": 5,
                "currency": "gold",
                "meta": { "tier": 1, "tags": ["light"], "flammable": true }
              }
            ]
            """);

        string campReqs = extraCampRequire is null
            ? $"[{{ \"id\": \"{rulesId}\", \"version\": \"^0.1.0\" }}, {{ \"id\": \"tiny-art\", \"version\": \"^0.1.0\" }}]"
            : $"[{{ \"id\": \"{rulesId}\", \"version\": \"^0.1.0\" }}, {{ \"id\": \"tiny-art\", \"version\": \"^0.1.0\" }}, {extraCampRequire}]";
        string campScripts = campScriptsJson is null ? "" : $",\n  \"scripts\": {campScriptsJson}";
        string campDir = scratch.Manifest(campId, $$"""
            {
              "format": 1,
              "id": "{{campId}}",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "{{campId}}",
              "requires": {{campReqs}},
              "provenance": "Test."{{campScripts}}
            }
            """);
        scratch.Write(Path.Combine(campId, "campaign.json"), """
            [
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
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
    public void Structured_state_round_trips_through_saves_projections_and_tsc_with_empty_collections_and_6dp_rounding()
    {
        using TempModules scratch = new();
        (_, string campDir) = CreateMinimalRulesetAndCampaign(
            scratch,
            "st-rules",
            "st-camp",
            campScriptsJson: """
            {
              "files": ["scripts/state.ts"],
              "state": {
                "gold": 0,
                "visited": { "type": "string[]", "default": [] },
                "scores": { "type": { "map": "number" }, "default": {} },
                "runs": {
                  "type": {
                    "list": {
                      "record": {
                        "floor": "number",
                        "ratio": "number",
                        "outcome": { "enum": ["victory", "defeat", "retreat"] },
                        "note": "string?"
                      }
                    }
                  },
                  "default": []
                },
                "active_tag": { "type": "string?", "default": null }
              }
            }
            """);

        scratch.Write(Path.Combine("st-camp", "scripts", "state.ts"), """
            command("record", (_words, state) => {
                // Verify empty collections have exact element types (no never[]!)
                const nextVisited: string[] = [...state.visited, "crypt_1"];
                const nextScores: Record<string, number> = { ...state.scores, alpha: 1 / 3 };
                const nextRuns = [
                    ...state.runs,
                    { floor: 3, ratio: 0.1 + 0.2, outcome: "victory" as const, note: null },
                ];
                set("gold", state.gold + 25);
                set("visited", nextVisited);
                set("scores", nextScores);
                set("runs", nextRuns);
                set("active_tag", "delver");
            });

            command("report", (_words, state) => {
                const first = state.runs[0];
                const note = first ? (first.note === null ? "none" : first.note) : "missing";
                say(`gold=${state.gold} visited=${state.visited.join(",")} alpha=${state.scores["alpha"]} ratio=${first?.ratio} note=${note} tag=${state.active_tag}`);
            });
            """);

        (int code, string validateOut) = RunCli(scratch, BuiltIn, "module", "validate", campDir);
        Assert.True(code == TalesCli.Ok, validateOut);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(set.Diagnostics);

        CampaignRunner runner = StartCampaign(set, "st-rules", "st-camp");
        runner.Execute("record", DeterministicRandom.Shared);

        // Projection slice ("scripts") emits full structured JSON, not only scalars.
        DomainContext projCtx = new(runner.State.Domains, set.Rules!, BuiltIn, null, [], set.Rules!.Scripts);
        JsonNode? slice = BuiltIn.Slices.First(s => s.Key == "scripts").Project(projCtx);
        Assert.NotNull(slice);
        JsonObject campSlice = Assert.IsType<JsonObject>(slice!["st-camp"]);
        Assert.Equal(25m, campSlice["gold"]!.GetValue<decimal>());
        Assert.Equal("crypt_1", campSlice["visited"]!.AsArray()[0]!.GetValue<string>());
        Assert.Equal(0.333333m, campSlice["scores"]!["alpha"]!.GetValue<decimal>());
        Assert.Equal(0.3m, campSlice["runs"]!.AsArray()[0]!["ratio"]!.GetValue<decimal>());
        Assert.Null(campSlice["runs"]!.AsArray()[0]!["note"]);
        Assert.Equal("delver", campSlice["active_tag"]!.GetValue<string>());

        // Deterministic save/load round-trip preserves nested records, lists, maps, nulls, and 6dp rounding.
        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        List<ModuleDiagnostic> warnings = [];
        CampaignState? reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "structured.save.json", set, problems, warnings);
        Assert.Empty(problems);
        Assert.Empty(warnings);
        Assert.NotNull(reloaded);

        CampaignRunner resumed = new(set.Rules!, reloaded!);
        IReadOnlyList<PlayFact> reportFacts = resumed.Execute("report", DeterministicRandom.Shared);
        string line = Assert.Single(reportFacts.OfType<ScriptSaidFact>()).Text;
        Assert.Equal("gold=25 visited=crypt_1 alpha=0.333333 ratio=0.3 note=none tag=delver", line);
    }

    [Fact]
    public void Save_evolution_resets_mismatched_or_removed_script_state_fields_with_warning()
    {
        using TempModules scratch = new();
        (_, string campDir) = CreateMinimalRulesetAndCampaign(
            scratch,
            "evo-rules",
            "evo-camp",
            campScriptsJson: """
            {
              "files": ["scripts/evo.ts"],
              "state": {
                "runs": 5,
                "legacy_flag": true,
                "kept": "hello"
              }
            }
            """);
        scratch.Write(Path.Combine("evo-camp", "scripts", "evo.ts"), """
            command("touch", () => {
                set("runs", 42);
                set("legacy_flag", false);
                set("kept", "preserved");
            });
            """);

        (int code1, string out1) = RunCli(scratch, BuiltIn, "module", "validate", campDir);
        Assert.True(code1 == TalesCli.Ok, out1);

        ModuleSet v1Set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(v1Set.Diagnostics);
        CampaignRunner v1Runner = StartCampaign(v1Set, "evo-rules", "evo-camp");
        v1Runner.Execute("touch", DeterministicRandom.Shared);
        string v1Save = SaveFile.ToJson(v1Runner.State, v1Set);

        // Evolve module schema: `runs` becomes a typed string list, `legacy_flag` is removed, `kept` stays string.
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "evo-camp",
              "kind": "campaign",
              "version": "0.2.0",
              "title": "evo-camp",
              "requires": [{ "id": "evo-rules", "version": "^0.1.0" }, { "id": "tiny-art", "version": "^0.1.0" }],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/evo.ts"],
                "state": {
                  "runs": { "type": "string[]", "default": ["fresh"] },
                  "kept": "hello"
                }
              }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "scripts", "evo.ts"), """
            command("inspect-state", (_words, state) => {
                say(`runs=${state.runs.join(",")} kept=${state.kept}`);
            });
            """);

        (int code2, string out2) = RunCli(scratch, BuiltIn, "module", "validate", campDir);
        Assert.True(code2 == TalesCli.Ok, out2);

        ModuleSet v2Set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(v2Set.Diagnostics);

        List<ModuleDiagnostic> problems = [];
        List<ModuleDiagnostic> warnings = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(v1Save), "v1.save.json", v2Set, problems, warnings);
        Assert.Empty(problems);
        Assert.NotNull(loaded);
        Assert.Contains(warnings, w => w.Rule == "save.dropped" && w.Message.Contains("evo-camp.runs", StringComparison.Ordinal) && w.Message.Contains("Resetting it to its declared default", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Rule == "save.dropped" && w.Message.Contains("legacy_flag", StringComparison.Ordinal));

        CampaignRunner v2Runner = new(v2Set.Rules!, loaded!);
        IReadOnlyList<PlayFact> facts = v2Runner.Execute("inspect-state", DeterministicRandom.Shared);
        Assert.Equal("runs=fresh kept=preserved", Assert.Single(facts.OfType<ScriptSaidFact>()).Text);
    }

    [Fact]
    public void Es2022_stdlib_compiles_with_tsc_and_executes_deterministically_in_jint()
    {
        using TempModules scratch = new();
        (_, string campDir) = CreateMinimalRulesetAndCampaign(
            scratch,
            "std-rules",
            "std-camp",
            campScriptsJson: """{ "files": ["scripts/stdlib.ts"] }""");
        scratch.Write(Path.Combine("std-camp", "scripts", "stdlib.ts"), """
            command("probe-stdlib", () => {
                const map = new Map<string, number>([["a", 1], ["b", 2]]);
                map.set("c", 3);
                const set = new Set<string>(["x", "y", "x"]);
                set.add("z");

                const obj = Object.fromEntries(map.entries());
                const vals = Object.values(obj);
                const pairs = Object.entries(obj).map(([k, v]) => `${k}:${v}`);

                const flat = [[1, 2], [3]].flatMap(chunk => chunk);
                const removed = flat.splice(1, 1, 99);

                const json = JSON.stringify({ pairs, set: Array.from(set), flat, removed, sum: vals.reduce((a, b) => a + b, 0) });
                const parsed = JSON.parse(json) as { sum: number; flat: number[]; set: string[] };
                say(`sum=${parsed.sum} flat=${parsed.flat.join(",")} set=${parsed.set.join(",")} isArr=${Array.isArray(parsed.flat)}`);
            });
            """);

        (int code, string validateOut) = RunCli(scratch, BuiltIn, "module", "validate", campDir);
        Assert.True(code == TalesCli.Ok, validateOut);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(set.Diagnostics);
        CampaignRunner runner = StartCampaign(set, "std-rules", "std-camp");
        IReadOnlyList<PlayFact> facts = runner.Execute("probe-stdlib", DeterministicRandom.Shared);
        Assert.Equal("sum=6 flat=1,99,3 set=x,y,z isArr=true", Assert.Single(facts.OfType<ScriptSaidFact>()).Text);
    }

    [Fact]
    public void Data_definitions_and_meta_bags_validate_compose_with_extends_and_patch_and_expose_typed_def_and_defs()
    {
        using TempModules scratch = new();
        (string rulesDir, string campDir) = CreateMinimalRulesetAndCampaign(
            scratch,
            "dt-rules",
            "dt-camp",
            campScriptsJson: """{ "files": ["scripts/read_defs.ts"] }""");

        scratch.Write(Path.Combine("dt-rules", "tables.json"), """
            [
              {
                "type": "data",
                "id": "catalog",
                "name": "Base Catalog",
                "meta": { "source": "rules" },
                "schema": {
                  "record": {
                    "item": "string",
                    "cost": "number",
                    "stock": "number?"
                  }
                },
                "rows": [
                  { "item": "dt-rules:torch", "cost": 5, "stock": 10 },
                  { "item": "dt-rules:ration", "cost": 12 }
                ]
              },
              {
                "type": "data",
                "id": "tuning",
                "schema": {
                  "record": {
                    "xp_scale": "number",
                    "mode": { "enum": ["normal", "brutal"] }
                  }
                },
                "value": { "xp_scale": 1.25, "mode": "normal" }
              }
            ]
            """);

        // Campaign patches both the ruleset item (cost + meta) and the ruleset data table, and extends another data table.
        scratch.Write(Path.Combine("dt-camp", "overrides.json"), """
            [
              {
                "type": "patch",
                "id": "expensive_torch",
                "target_type": "item",
                "target": "dt-rules:torch",
                "set": {
                  "cost": 15,
                  "meta": { "tier": 3, "blessed": true }
                }
              },
              {
                "type": "patch",
                "id": "patch_tuning",
                "target_type": "data",
                "target": "dt-rules:tuning",
                "set": {
                  "value": { "xp_scale": 2.5, "mode": "brutal" }
                }
              },
              {
                "type": "data",
                "id": "camp_catalog",
                "extends": "dt-rules:catalog",
                "name": "Camp Catalog",
                "rows": [
                  { "item": "dt-rules:torch", "cost": 8, "stock": 4 },
                  { "item": "dt-rules:torch", "cost": 9 }
                ]
              }
            ]
            """);

        scratch.Write(Path.Combine("dt-camp", "scripts", "read_defs.ts"), """
            command("probe-defs", () => {
                const torch = def("item", "dt-rules:torch");
                const tuning = def("data", "dt-rules:tuning");
                const campCat = def("data", "dt-camp:camp_catalog");
                const items = defs("item");

                // Verify frozen: mutating must fail at runtime.
                let frozen = false;
                try {
                    (torch as { cost: number }).cost = 999;
                } catch {
                    frozen = true;
                }

                const secondStock = campCat.rows[1]?.stock === null ? "null" : String(campCat.rows[1]?.stock);
                const tier = torch.meta?.["tier"];
                const blessed = torch.meta?.["blessed"];
                say(`cost=${torch.cost} tier=${tier} blessed=${blessed} mode=${tuning.value.mode} scale=${tuning.value.xp_scale} row0=${campCat.rows[0]?.cost} row1stock=${secondStock} count=${items.length} qid=${items[0]?.qualified_id} frozen=${frozen}`);
            });
            """);

        (int code, string validateOut) = RunCli(scratch, BuiltIn, "module", "validate", campDir);
        Assert.True(code == TalesCli.Ok, validateOut);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(set.Diagnostics);
        CampaignRunner runner = StartCampaign(set, "dt-rules", "dt-camp");
        IReadOnlyList<PlayFact> facts = runner.Execute("probe-defs", DeterministicRandom.Shared);
        Assert.Equal("cost=15 tier=3 blessed=true mode=brutal scale=2.5 row0=8 row1stock=null count=1 qid=dt-rules:torch frozen=true", Assert.Single(facts.OfType<ScriptSaidFact>()).Text);

        // Verify invalid data rows report exact file and JSON path.
        scratch.Write(Path.Combine("dt-rules", "bad_data.json"), """
            {
              "type": "data",
              "id": "broken",
              "schema": { "record": { "item": "string", "cost": "number" } },
              "rows": [
                { "item": "ok", "cost": 1 },
                { "item": "bad", "cost": "nope" }
              ]
            }
            """);
        ModuleSet badSet = ModuleLoader.Load(rulesDir, [scratch.Root], domains: BuiltIn);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "data.row" && d.JsonPath == "$.rows[1].cost" && d.File!.EndsWith("bad_data.json", StringComparison.Ordinal));
    }

    [Fact]
    public void Direct_requires_enforced_for_tales_dts_and_runtime_def_and_defs()
    {
        using TempModules scratch = new();
        // Valid transitive extension chain:
        // base-rules <- leaf-ext <- mid-ext <- top-camp
        // top-camp directly requires base-rules, mid-ext, tiny-art (NOT leaf-ext).
        CreateMinimalRulesetAndCampaign(scratch, "base-rules", "unused-camp");

        scratch.Manifest("leaf-ext", """
            {
              "format": 1,
              "id": "leaf-ext",
              "kind": "extension",
              "version": "0.1.0",
              "title": "Leaf Extension",
              "requires": [{ "id": "base-rules", "version": "^0.1.0" }],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine("leaf-ext", "leaf.json"), """
            [
              { "type": "item", "id": "secret_ring", "name": "Secret Ring", "kind": "gear", "weight": 1, "cost": 99, "currency": "base-rules:gold" },
              { "type": "data", "id": "secret_table", "schema": "string", "rows": ["hidden"] }
            ]
            """);

        scratch.Manifest("mid-ext", """
            {
              "format": 1,
              "id": "mid-ext",
              "kind": "extension",
              "version": "0.1.0",
              "title": "Mid Extension",
              "requires": [{ "id": "base-rules", "version": "^0.1.0" }, { "id": "leaf-ext", "version": "^0.1.0" }],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine("mid-ext", "mid_items.json"), """
            [
              { "type": "item", "id": "lantern", "name": "Lantern", "kind": "gear", "weight": 1, "cost": 12, "currency": "base-rules:gold" },
              { "type": "data", "id": "mid_table", "schema": "number", "rows": [1, 2] }
            ]
            """);

        string topDir = scratch.Manifest("top-camp", """
            {
              "format": 1,
              "id": "top-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Top Campaign",
              "requires": [
                { "id": "base-rules", "version": "^0.1.0" },
                { "id": "mid-ext", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/check.ts"] }
            }
            """);
        scratch.Write(Path.Combine("top-camp", "campaign.json"), """
            [
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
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

        // 1. Attempting to reference transitive leaf-ext:secret_ring or leaf-ext:secret_table fails tsc validation!
        scratch.Write(Path.Combine("top-camp", "scripts", "check.ts"), """
            command("bad", () => {
                const t = def("item", "leaf-ext:secret_ring");
                const d = def("data", "leaf-ext:secret_table");
                say(`${t.name} ${d.rows.length}`);
            });
            """);
        (int badCode, string badOut) = RunCli(scratch, BuiltIn, "module", "validate", topDir);
        Assert.Equal(TalesCli.Invalid, badCode);
        Assert.Contains("script.ts", badOut, StringComparison.Ordinal);

        // 2. Valid script references direct require mid-ext:lantern; runtime def() refuses transitive leaf-ext, and defs() excludes leaf-ext.
        scratch.Write(Path.Combine("top-camp", "scripts", "check.ts"), """
            command("good", () => {
                const lantern = def("item", "mid-ext:lantern");
                const items = defs("item");
                say(`lantern=${lantern.cost} visible=${items.map(i => i.qualified_id).join(",")}`);
            });
            """);
        (int okCode, string okOut) = RunCli(scratch, BuiltIn, "module", "validate", topDir);
        Assert.True(okCode == TalesCli.Ok, okOut);

        // Inject a runtime call bypassing TypeScript to verify runtime refusal of transitive def().
        string compiledPath = Path.Combine(topDir, "scripts", "out", "check.js");
        File.AppendAllText(compiledPath, """

            command("sneak", function () {
                def("item", "leaf-ext:secret_ring");
            });
            """);

        ModuleSet set = ModuleLoader.Load(topDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(set.Diagnostics);
        CampaignRunner runner = StartCampaign(set, "base-rules", "top-camp");

        IReadOnlyList<PlayFact> goodFacts = runner.Execute("good", DeterministicRandom.Shared);
        Assert.Equal("lantern=12 visible=base-rules:torch,mid-ext:lantern", Assert.Single(goodFacts.OfType<ScriptSaidFact>()).Text);

        IReadOnlyList<PlayFact> sneakFacts = runner.Execute("sneak", DeterministicRandom.Shared);
        ScriptFailedFact failed = Assert.Single(sneakFacts.OfType<ScriptFailedFact>());
        Assert.Contains("does not directly require", failed.Reason, StringComparison.Ordinal);
        Assert.Contains("leaf-ext", failed.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Cross_module_queries_actions_and_typed_events_enforce_cqrs_ordering_refusal_rollback_and_visibility()
    {
        using TempModules scratch = new();
        (_, string campDir) = CreateMinimalRulesetAndCampaign(
            scratch,
            "vault-rules",
            "vault-camp",
            rulesScriptsJson: """
            {
              "files": ["scripts/vault.ts"],
              "state": {
                "gold": 100,
                "ledger": { "type": { "list": { "record": { "delta": "number", "tag": "string" } } }, "default": [] }
              },
              "exports": {
                "queries": {
                  "balance": {
                    "description": "Returns the vault balance and optional discounted quote.",
                    "params": { "discount": "number?" },
                    "returns": { "record": { "gold": "number", "effective": "number", "entries": "number" } }
                  }
                },
                "actions": {
                  "spend": {
                    "description": "Spends gold from the vault; refuses if insufficient and throws if negative.",
                    "params": { "amount": "number", "tag": "string" }
                  }
                },
                "events": {
                  "spent": {
                    "description": "Emitted after a spend commits.",
                    "payload": { "record": { "amount": "number", "remaining": "number", "tag": "string" } }
                  }
                }
              }
            }
            """,
            campScriptsJson: """
            {
              "files": ["scripts/camp.ts"],
              "state": {
                "step": 0,
                "observed": { "type": "string[]", "default": [] }
              }
            }
            """);

        scratch.Write(Path.Combine("vault-rules", "scripts", "vault.ts"), """
            exportQuery("balance", (args, state) => {
                const factor = args.discount === null ? 1 : 1 - args.discount;
                return {
                    gold: state.gold,
                    effective: state.gold * factor,
                    entries: state.ledger.length,
                };
            });

            exportAction("spend", (args, state) => {
                if (args.amount < 0) {
                    set("gold", 9999);
                    throw new Error("negative spend");
                }

                if (args.amount > state.gold) {
                    set("gold", -1);
                    return `insufficient gold (have ${state.gold}, need ${args.amount})`;
                }

                const remaining = state.gold - args.amount;
                // Intentionally call emitEvent BEFORE set() to prove post-commit ordering!
                emitEvent("spent", { amount: args.amount, remaining, tag: args.tag });
                set("gold", remaining);
                set("ledger", [...state.ledger, { delta: -args.amount, tag: args.tag }]);
                return undefined;
            });
            """);

        scratch.Write(Path.Combine("vault-camp", "scripts", "camp.ts"), """
            // Read-only hook calls exported query synchronously!
            hook("shop.price_multiplier", () => {
                const b = query("vault-rules:balance", { discount: 0.25 });
                return b.gold >= 50 ? 0.8 : 1.0;
            });

            // Typed post-commit event handler observes committed state of vault-rules via query()!
            on("vault-rules:spent", (ev, state) => {
                const live = query("vault-rules:balance");
                set("observed", [...state.observed, `${ev.tag}:ev=${ev.remaining}:live=${live.gold}:entries=${live.entries}`]);
            });

            command("buy-sequence", () => {
                set("step", 1);
                action("vault-rules:spend", { amount: 30, tag: "sword" });
                action("vault-rules:spend", { amount: 999, tag: "castle" }); // refuses; earlier effects must stand!
                action("vault-rules:spend", { amount: -5, tag: "bug" }); // throws; action rolls back, earlier effects stand!
                set("step", 2);
            });

            command("caller-throws", () => {
                set("step", 99);
                action("vault-rules:spend", { amount: 10, tag: "never" });
                throw new Error("caller aborted");
            });

            command("vault-status", (_words, state) => {
                const b = query("vault-rules:balance", { discount: 0.1 });
                say(`step=${state.step} gold=${b.gold} eff=${b.effective} obs=${state.observed.join("|")}`);
            });
            """);

        (int code, string validateOut) = RunCli(scratch, BuiltIn, "module", "validate", campDir);
        Assert.True(code == TalesCli.Ok, validateOut);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(set.Diagnostics);
        CampaignRunner runner = StartCampaign(set, "vault-rules", "vault-camp");

        // 1. Sequence: first spend commits + emits post-commit typed event, second refuses, third throws, step=2 still commits.
        IReadOnlyList<PlayFact> seqFacts = runner.Execute("buy-sequence", DeterministicRandom.Shared);
        Assert.Contains(seqFacts, f => f is ScriptActionFact { Target: "vault-rules:spend" });
        Assert.Contains(seqFacts, f => f is ScriptRefusedFact { Call: "action vault-rules:spend" } r && r.Reason.Contains("insufficient gold", StringComparison.Ordinal));
        Assert.Contains(seqFacts, f => f is ScriptFailedFact { Call: "action vault-rules:spend" } e && e.Reason.Contains("negative spend", StringComparison.Ordinal));

        // 2. Caller throws -> rolls back BOTH caller's set(step=99) AND queued spend(10).
        IReadOnlyList<PlayFact> throwFacts = runner.Execute("caller-throws", DeterministicRandom.Shared);
        Assert.Contains(throwFacts, f => f is ScriptFailedFact { Call: "command caller-throws" });

        // 3. Verify committed state via synchronous query + observed post-commit event!
        IReadOnlyList<PlayFact> statusFacts = runner.Execute("vault-status", DeterministicRandom.Shared);
        Assert.Equal("step=2 gold=70 eff=63 obs=sword:ev=70:live=70:entries=1", Assert.Single(statusFacts.OfType<ScriptSaidFact>()).Text);

        // 4. Verify read-only hook (shop.price_multiplier) successfully runs synchronous exported query!
        DomainContext hookCtx = new(runner.State.Domains, set.Rules!, BuiltIn, null, [], set.Rules!.Scripts);
        decimal? mult = hookCtx.Ask(RpgHooks.ShopPriceMultiplier, new ShopPriceMultiplierQuery("camp_shop", "buy", "vault-rules:torch", 10m, "vault-rules:gold"))?.Multiplier;
        Assert.Equal(0.8m, mult);

        // 5. Verify direct-requires visibility blocks transitive access to an extension's exports.
        scratch.Manifest("hidden-ext", """
            {
              "format": 1,
              "id": "hidden-ext",
              "kind": "extension",
              "version": "0.1.0",
              "title": "Hidden Ext",
              "requires": [{ "id": "vault-rules", "version": "^0.1.0" }],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/hidden.ts"],
                "exports": {
                  "queries": { "ping": { "params": {}, "returns": "string" } },
                  "events": { "pinged": { "payload": { "record": { "msg": "string" } } } }
                }
              }
            }
            """);
        scratch.Write(Path.Combine("hidden-ext", "scripts", "hidden.ts"), """
            exportQuery("ping", () => "secret");
            """);
        scratch.Manifest("bridge-ext", """
            {
              "format": 1,
              "id": "bridge-ext",
              "kind": "extension",
              "version": "0.1.0",
              "title": "Bridge",
              "requires": [{ "id": "vault-rules", "version": "^0.1.0" }, { "id": "hidden-ext", "version": "^0.1.0" }],
              "provenance": "Test."
            }
            """);
        string transitiveCamp = scratch.Manifest("trans-camp", """
            {
              "format": 1,
              "id": "trans-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Transitive Camp",
              "requires": [
                { "id": "vault-rules", "version": "^0.1.0" },
                { "id": "bridge-ext", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/trans.ts"] }
            }
            """);
        scratch.Write(Path.Combine("trans-camp", "campaign.json"), """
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
        scratch.Write(Path.Combine("trans-camp", "scripts", "trans.ts"), """
            on("hidden-ext:pinged", () => {});
            command("peek", () => {
                query("hidden-ext:ping");
            });
            """);
        (int transValCode, string transValOut) = RunCli(scratch, BuiltIn, "module", "validate", transitiveCamp);
        Assert.Equal(TalesCli.Invalid, transValCode);
        Assert.Contains("script.ts", transValOut, StringComparison.Ordinal);

        // Even with hand-written JS bypassing tsc, ScriptSet.Load refuses transitive event subscription!
        scratch.Write(Path.Combine("trans-camp", "scripts", "out", "trans.js"), """
            "use strict";
            on("hidden-ext:pinged", function () {});
            """);
        ModuleSet transSet = ModuleLoader.Load(transitiveCamp, [scratch.Root], domains: BuiltIn);
        Assert.Contains(transSet.Diagnostics, d => d.Rule == "script.event-visibility" && d.Message.Contains("hidden-ext", StringComparison.Ordinal));
    }

    [Fact]
    public void Ts_stripped_packed_rpak_ruleset_supports_inspect_and_dependent_campaign_tsc_and_play()
    {
        using TempModules scratch = new();
        (string rulesDir, _) = CreateMinimalRulesetAndCampaign(
            scratch,
            "pack-rules",
            "pack-unused",
            rulesScriptsJson: """
            {
              "files": ["scripts/api.ts"],
              "state": { "charges": 3 },
              "exports": {
                "queries": {
                  "remaining": {
                    "description": "Reports remaining charges.",
                    "params": {},
                    "returns": "number"
                  }
                },
                "actions": {
                  "consume": {
                    "description": "Consumes one charge and emits drained.",
                    "params": { "label": "string" }
                  }
                },
                "events": {
                  "drained": {
                    "description": "Fired after a charge is consumed.",
                    "payload": { "record": { "label": "string", "left": "number" } }
                  }
                }
              }
            }
            """);

        scratch.Write(Path.Combine("pack-rules", "scripts", "api.ts"), """
            exportQuery("remaining", (_args, state) => state.charges);
            exportAction("consume", (args, state) => {
                if (state.charges <= 0) {
                    return "no charges left";
                }

                const left = state.charges - 1;
                set("charges", left);
                emitEvent("drained", { label: args.label, left });
                return undefined;
            });
            """);

        // First validate/compile while scripts/api.ts is present, then exclude raw .ts sources so ONLY module.json + scripts/out/*.js ship in the .rpak!
        (int preValCode, string preValOut) = RunCli(scratch, BuiltIn, "module", "validate", rulesDir);
        Assert.True(preValCode == TalesCli.Ok, preValOut);

        scratch.Write(Path.Combine("pack-rules", ".rusty-exclude"), "source/**\nscripts/*.ts\n");

        string rpakDir = Path.Combine(scratch.Root, "packed-repo");
        Directory.CreateDirectory(rpakDir);
        string rulesPak = Path.Combine(rpakDir, "pack-rules-0.1.0.rpak");
        (int packCode, string packOut) = RunCli(scratch, BuiltIn, "module", "pack", rulesDir, "--output", rulesPak);
        Assert.True(packCode == TalesCli.Ok, packOut);

        string artDir = EnsureTinyArt(scratch);
        string artPak = Path.Combine(rpakDir, "tiny-art-0.1.0.rpak");
        (int artPackCode, string artPackOut) = RunCli(scratch, BuiltIn, "module", "pack", artDir, "--output", artPak);
        Assert.True(artPackCode == TalesCli.Ok, artPackOut);

        // Confirm the packed .rpak contains zero raw .ts source files!
        using (EngineTestHost host = EngineTestHost.Create())
        {
            host.Call(engine =>
            {
                using ProductContentBundle bundle = ProductContentBundle.OpenContainer(engine.Content, rulesPak);
                BundleModuleSource source = new(bundle);
                Assert.False(source.Contains("scripts/api.ts"), "Expected scripts/api.ts to be stripped from packed .rpak.");
                Assert.True(source.Contains("scripts/out/api.js"), "Expected compiled scripts/out/api.js inside packed .rpak.");
            });
        }

        // Remove the loose pack-rules directory completely to guarantee zero loose source access.
        Directory.Delete(rulesDir, recursive: true);

        // 1. Discover all exported queries, actions, and events directly from the .ts-stripped .rpak via `tales module inspect`!
        (int inspectCode, string inspectJson) = RunCli(scratch, BuiltIn, "module", "inspect", rulesPak, "exports", "--json");
        Assert.True(inspectCode == TalesCli.Ok, inspectJson);
        using (JsonDocument doc = JsonDocument.Parse(inspectJson))
        {
            JsonElement mod = doc.RootElement.GetProperty("exports")[0];
            Assert.Equal("pack-rules", mod.GetProperty("module").GetString());
            Assert.Equal("pack-rules:remaining", mod.GetProperty("queries")[0].GetProperty("qualified").GetString());
            Assert.Equal("number", mod.GetProperty("queries")[0].GetProperty("returns_ts").GetString());
            Assert.Equal("pack-rules:consume", mod.GetProperty("actions")[0].GetProperty("qualified").GetString());
            Assert.Equal("pack-rules:drained", mod.GetProperty("events")[0].GetProperty("qualified").GetString());
        }

        (int summaryCode, string summaryText) = RunCli(scratch, BuiltIn, "module", "inspect", rulesPak);
        Assert.True(summaryCode == TalesCli.Ok, summaryText);
        Assert.Contains("pack-rules:remaining", summaryText, StringComparison.Ordinal);
        Assert.Contains("pack-rules:consume", summaryText, StringComparison.Ordinal);
        Assert.Contains("pack-rules:drained", summaryText, StringComparison.Ordinal);

        // 2. Author a dependent campaign in a fresh folder referencing ONLY the .ts-stripped .rpak!
        string campDir = Path.Combine(scratch.Root, "consumer", "pack-camp");
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "pack-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Packed Consumer",
              "requires": [{ "id": "pack-rules", "version": "^0.1.0" }, { "id": "tiny-art", "version": "^0.1.0" }],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/use_pack.ts"],
                "state": { "log": { "type": "string[]", "default": [] } }
              }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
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
        File.WriteAllText(Path.Combine(campDir, "scripts", "use_pack.ts"), """
            on("pack-rules:drained", (ev, state) => {
                set("log", [...state.log, `${ev.label}:${ev.left}`]);
            });

            command("zap", (_words, state) => {
                const before = query("pack-rules:remaining");
                say(`before=${before} log=${state.log.join(",")}`);
                action("pack-rules:consume", { label: "spark" });
            });
            """);

        // Validate compiles TypeScript against tales.d.ts projected from the .ts-stripped .rpak!
        (int valCode, string valOut) = RunCli(scratch, BuiltIn, "module", "validate", campDir, "--modules", rpakDir);
        Assert.True(valCode == TalesCli.Ok, valOut);

        // Play executes the campaign against the .ts-stripped .rpak!
        string heroPath = Path.Combine(scratch.Root, "hero.json");
        (int charCode, string charOut) = RunCli(scratch, BuiltIn, "character", "new", "--module", rulesPak, "--name", "Hero", "--class", "pack-rules:fighter", "--race", "pack-rules:human", "--seed", "5", "--out", heroPath);
        Assert.True(charCode == TalesCli.Ok, charOut);

        string playScript = Path.Combine(scratch.Root, "zap.script");
        File.WriteAllText(playScript, "zap\nzap\n");
        (int playCode, string playOut) = RunCli(scratch, BuiltIn, "play", "--campaign", campDir, "--modules", rpakDir, "--party", heroPath, "--seed", "5", "--script", playScript);
        Assert.True(playCode == TalesCli.Ok, playOut);
        Assert.Contains("before=3 log=", playOut, StringComparison.Ordinal);
        Assert.Contains("before=2 log=spark:2", playOut, StringComparison.Ordinal);
    }

    [Fact]
    public void Def_and_defs_resolve_definition_references_to_qualified_ids_without_clobbering_map_values()
    {
        using TempModules scratch = new();
        (string rulesDir, string campDir) = CreateMinimalRulesetAndCampaign(
            scratch,
            "ref-rules",
            "ref-camp",
            campScriptsJson: """{ "files": ["scripts/refs.ts"] }""");

        // Add a class with a MapKind(ReferenceKind("currency"), expression) field to ensure map values aren't clobbered.
        File.WriteAllText(Path.Combine(rulesDir, "classes.json"), """
            [
              {
                "type": "class",
                "id": "merchant",
                "name": "Merchant",
                "levels": [{ "xp": 0, "hp": "8" }],
                "starting": { "gold": "50" }
              }
            ]
            """);

        scratch.Write(Path.Combine("ref-camp", "scripts", "refs.ts"), """
            command("check-refs", () => {
                const torch = def("item", "ref-rules:torch");
                const currency = torch.currency!;
                const currencyDef = def("currency", currency);

                const quest = def("campaign", "ref-camp:quest");
                const startAreaDef = def("area", quest.start.area);

                const listedTorch = defs("item").find((item) => item.qualified_id === "ref-rules:torch");
                const merchant = def("class", "ref-rules:merchant");
                const startingGoldExpr = merchant.starting?.["gold"] ?? "";

                say(`cur=${currency}:${currencyDef.name} area=${quest.start.area}:${startAreaDef.name} listCur=${listedTorch?.currency} start=${startingGoldExpr}`);
            });
            """);

        (int valCode, string valOut) = RunCli(scratch, BuiltIn, "module", "validate", campDir);
        Assert.True(valCode == TalesCli.Ok, valOut);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(set.Diagnostics);
        CampaignRunner runner = StartCampaign(set, "ref-rules", "ref-camp");

        IReadOnlyList<PlayFact> facts = runner.Execute("check-refs", DeterministicRandom.Shared);
        Assert.DoesNotContain(facts, f => f is ScriptFailedFact);
        Assert.Equal(
            "cur=ref-rules:gold:Gold area=ref-camp:hall:Hall listCur=ref-rules:gold start=50",
            Assert.Single(facts.OfType<ScriptSaidFact>()).Text);
    }

    [Fact]
    public void Refused_or_readonly_exported_actions_and_nonexistent_cancel_timer_do_not_advance_turns_and_fail_on_refusal()
    {
        using TempModules scratch = new();
        (_, string campDir) = CreateMinimalRulesetAndCampaign(
            scratch,
            "turn-rules",
            "turn-camp",
            rulesScriptsJson: """
            {
              "files": ["scripts/shop.ts"],
              "state": { "gold": 10 },
              "exports": {
                "actions": {
                  "buy": { "params": { "cost": "number" } },
                  "peek": { "params": {} }
                }
              }
            }
            """,
            campScriptsJson: """
            {
              "files": ["scripts/play.ts"],
              "state": { "turns_seen": 0 }
            }
            """);

        scratch.Write(Path.Combine("turn-rules", "scripts", "shop.ts"), """
            exportAction("buy", (args, state) => {
                if (state.gold < args.cost) {
                    return `Not enough gold: need ${args.cost}, have ${state.gold}.`;
                }
                set("gold", state.gold - args.cost);
                say(`Bought for ${args.cost}g.`);
                return;
            });

            exportAction("peek", (_args, state) => {
                say(`Wallet: ${state.gold}g.`);
            });
            """);

        scratch.Write(Path.Combine("turn-camp", "scripts", "play.ts"), """
            on("turn.after", (_ev, state) => {
                set("turns_seen", state.turns_seen + 1);
            });

            timer("ping", () => {
                say("ping");
            });

            command("buy-expensive", () => {
                action("turn-rules:buy", { cost: 99 });
            });

            command("buy-cheap", () => {
                action("turn-rules:buy", { cost: 4 });
            });

            command("peek-wallet", () => {
                action("turn-rules:peek", {});
            });

            command("cancel-missing", () => {
                cancel_timer("nonexistent_tag");
            });

            command("arm-timer", () => {
                after(1000, "ping", { tag: "t1" });
            });

            command("cancel-existing", () => {
                cancel_timer("t1");
            });
            """);

        (int valCode, string valOut) = RunCli(scratch, BuiltIn, "module", "validate", campDir);
        Assert.True(valCode == TalesCli.Ok, valOut);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(set.Diagnostics);
        CampaignRunner runner = StartCampaign(set, "turn-rules", "turn-camp");

        // 1. Refused exported purchase: 0 turns advanced, ScriptRefusedFact emitted.
        IReadOnlyList<PlayFact> refusedFacts = runner.Execute("buy-expensive", DeterministicRandom.Shared);
        Assert.Contains(refusedFacts, f => f is ScriptRefusedFact { Call: "action turn-rules:buy" });
        Assert.Equal(0, runner.State.ElapsedTurns);

        // 2. Read-only exported action (say only): 0 turns advanced.
        IReadOnlyList<PlayFact> peekFacts = runner.Execute("peek-wallet", DeterministicRandom.Shared);
        Assert.Contains(peekFacts, f => f is ScriptSaidFact { Text: "Wallet: 10g." });
        Assert.Equal(0, runner.State.ElapsedTurns);

        // 3. Cancelling a nonexistent timer: 0 turns advanced.
        IReadOnlyList<PlayFact> cancelMissingFacts = runner.Execute("cancel-missing", DeterministicRandom.Shared);
        Assert.Empty(cancelMissingFacts.OfType<ScriptTimerCancelledFact>());
        Assert.Equal(0, runner.State.ElapsedTurns);

        // 4. Actual mutations (cheap purchase, arming timer, cancelling existing timer) DO advance turns.
        runner.Execute("buy-cheap", DeterministicRandom.Shared);
        Assert.Equal(1, runner.State.ElapsedTurns);
        runner.Execute("arm-timer", DeterministicRandom.Shared);
        Assert.Equal(2, runner.State.ElapsedTurns);
        runner.Execute("cancel-existing", DeterministicRandom.Shared);
        Assert.Equal(3, runner.State.ElapsedTurns);

        // 5. CLI `--fail-on-refusal` exits non-zero on refused exported action and zero on read-only action.
        string heroPath = Path.Combine(scratch.Root, "hero.json");
        (int charCode, string charOut) = RunCli(scratch, BuiltIn, "character", "new", "--module", Path.Combine(scratch.Root, "turn-rules"), "--name", "Hero", "--class", "turn-rules:fighter", "--race", "turn-rules:human", "--seed", "7", "--out", heroPath);
        Assert.True(charCode == TalesCli.Ok, charOut);

        string refusedScript = Path.Combine(scratch.Root, "refused.script");
        File.WriteAllText(refusedScript, "buy-expensive\n");
        (int failCode, string failOut) = RunCli(scratch, BuiltIn, "play", "--campaign", campDir, "--modules", scratch.Root, "--party", heroPath, "--seed", "7", "--script", refusedScript, "--fail-on-refusal");
        Assert.Equal(TalesCli.Invalid, failCode);
        Assert.Contains("Not enough gold", failOut, StringComparison.Ordinal);

        string okScript = Path.Combine(scratch.Root, "ok.script");
        File.WriteAllText(okScript, "peek-wallet\ncancel-missing\nbuy-cheap\n");
        (int okCode, string okOut) = RunCli(scratch, BuiltIn, "play", "--campaign", campDir, "--modules", scratch.Root, "--party", heroPath, "--seed", "7", "--script", okScript, "--fail-on-refusal");
        Assert.Equal(TalesCli.Ok, okCode);
        Assert.Contains("Bought for 4g.", okOut, StringComparison.Ordinal);
    }

    [Fact]
    public void Defs_data_preserves_declared_schema_via_discriminated_union_narrowing()
    {
        using TempModules scratch = new();
        (string rulesDir, string campDir) = CreateMinimalRulesetAndCampaign(
            scratch,
            "union-rules",
            "union-camp",
            campScriptsJson: """{ "files": ["scripts/narrow.ts"] }""");

        File.WriteAllText(Path.Combine(rulesDir, "tables.json"), """
            [
              {
                "type": "data",
                "id": "shop_items",
                "schema": { "record": { "sku": "string", "price": "number" } },
                "rows": [
                  { "sku": "lantern", "price": 12 },
                  { "sku": "rope", "price": 4 }
                ]
              },
              {
                "type": "data",
                "id": "shop_config",
                "schema": { "record": { "tax_rate": "number", "label": "string" } },
                "value": { "tax_rate": 0.1, "label": "Market" }
              }
            ]
            """);

        // Must typecheck strictly with ZERO casts by narrowing defs("data") on qualified_id!
        scratch.Write(Path.Combine("union-camp", "scripts", "narrow.ts"), """
            command("inspect-data", () => {
                let totalPrice = 0;
                let taxLabel = "";
                for (const table of defs("data")) {
                    if (table.qualified_id === "union-rules:shop_items") {
                        for (const row of table.rows) {
                            totalPrice += row.price;
                        }
                    } else if (table.qualified_id === "union-rules:shop_config") {
                        taxLabel = `${table.value.label}@${table.value.tax_rate}`;
                    }
                }
                say(`total=${totalPrice} cfg=${taxLabel}`);
            });
            """);

        (int valCode, string valOut) = RunCli(scratch, BuiltIn, "module", "validate", campDir);
        Assert.True(valCode == TalesCli.Ok, valOut);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(set.Diagnostics);
        CampaignRunner runner = StartCampaign(set, "union-rules", "union-camp");

        IReadOnlyList<PlayFact> facts = runner.Execute("inspect-data", DeterministicRandom.Shared);
        Assert.Equal("total=16 cfg=Market@0.1", Assert.Single(facts.OfType<ScriptSaidFact>()).Text);
    }

    [Fact]
    public void Named_schemas_work_in_data_and_scripts_with_narrowed_tagged_variants()
    {
        using TempModules scratch = new();
        (string rulesDir, string campDir) = CreateMinimalRulesetAndCampaign(scratch, "shape-rules", "shape-camp");
        JsonObject rulesManifest = JsonNode.Parse(File.ReadAllText(Path.Combine(rulesDir, "module.json")))!.AsObject();
        rulesManifest["schemas"] = JsonNode.Parse("""
            {
              "Notice": { "tagged": { "tag": "kind", "variants": {
                "sale": { "item": "string", "price": "number" },
                "closure": { "reason": "string" }
              } } }
            }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), rulesManifest.ToJsonString());
        scratch.Write(Path.Combine("shape-rules", "notices.json"), """
            [
              { "type": "data", "id": "notices", "schema": { "ref": "Notice" },
                "rows": [{ "kind": "sale", "item": "lantern", "price": 4 }, { "kind": "closure", "reason": "holiday" }] },
              { "type": "data", "id": "patch_target", "schema": "string", "value": "before" }
            ]
            """);

        JsonObject campManifest = JsonNode.Parse(File.ReadAllText(Path.Combine(campDir, "module.json")))!.AsObject();
        campManifest["schemas"] = JsonNode.Parse("""
            {
              "FloorMessage": { "tagged": { "tag": "kind", "variants": {
                "stop": { "journey": "string", "leg": "number" },
                "depart": { "crew": "string[]", "cargo": { "map": "number" } }
              } } },
              "OddTag": { "tagged": { "tag": "kind", "variants": { "line\nend": {} } } },
              "Person": { "record": { "household": "string", "note": "string?" } }
            }
            """);
        campManifest["scripts"] = JsonNode.Parse("""
            { "files": ["scripts/shapes.ts"], "state": {
              "first": { "type": { "ref": "Person" }, "default": { "household": "north" } },
              "second": { "type": { "ref": "Person" }, "default": { "household": "south", "note": "guard" } },
              "message": { "type": { "ref": "FloorMessage" }, "default": { "kind": "stop", "journey": "f7/1", "leg": 0 } }
            } }
            """);
        File.WriteAllText(Path.Combine(campDir, "module.json"), campManifest.ToJsonString());
        scratch.Write(Path.Combine("shape-camp", "composed.json"), """
            [
              { "type": "data", "id": "inherited", "extends": "shape-rules:notices",
                "rows": [{ "kind": "sale", "item": "rope", "price": 2 }] },
              { "type": "patch", "id": "patch_schema", "target_type": "data", "target": "shape-rules:patch_target",
                "set": { "schema": { "ref": "FloorMessage" }, "value": { "kind": "stop", "journey": "patched", "leg": 2 } } }
            ]
            """);
        scratch.Write(Path.Combine("shape-camp", "scripts", "shapes.ts"), """
            command("shapes", (_words, state) => {
                const odd: ModuleSchemas["OddTag"] = { kind: "line\nend" };
                const m: ModuleSchemas["FloorMessage"] = state.message;
                if (m.kind === "stop") {
                    const leg: number = m.leg;
                    // @ts-expect-error stop messages do not have crew
                    const wrong = m.crew;
                    say(`${m.journey}:${leg}:${state.first.note}:${state.second.household}`);
                } else {
                    const crew: readonly string[] = m.crew;
                    // @ts-expect-error departures do not have a leg
                    const wrong = m.leg;
                    say(`${crew.length}:${m.cargo["iron"]}`);
                }
                const notices = def("data", "shape-rules:notices").rows;
                const inherited = def("data", "shape-camp:inherited").rows[0];
                if (inherited?.kind === "sale") { const price: number = inherited.price; }
                const patched = def("data", "shape-rules:patch_target").value;
                if (patched.kind === "stop") { const leg: number = patched.leg; }
                for (const notice of notices) {
                    if (notice.kind === "sale") say(`${notice.item}:${notice.price}`);
                    else say(notice.reason);
                }
                set("message", { kind: "depart", crew: ["porter"], cargo: { iron: 3 } });
            });
            command("bad-shape", () => {
                set("message", { kind: "stop", journey: "f7/1", leg: "wrong" } as unknown as State["message"]);
            });
            """);

        (int dataCode, string dataOutput) = RunCli(scratch, BuiltIn, "module", "validate", rulesDir);
        Assert.True(dataCode == TalesCli.Ok, dataOutput);
        (int code, string output) = RunCli(scratch, BuiltIn, "module", "validate", campDir);
        Assert.True(code == TalesCli.Ok, output);
        string declarations = File.ReadAllText(Path.Combine(campDir, "scripts", "out", "tales.d.ts"));
        Assert.Contains("interface ModuleSchemas", declarations, StringComparison.Ordinal);
        Assert.Contains("readonly \"FloorMessage\"", declarations, StringComparison.Ordinal);
        (int schemaCode, string schemaOutput) = RunCli(scratch, BuiltIn, "schema", "scripts");
        Assert.Equal(TalesCli.Ok, schemaCode);
        Assert.Contains("\"tagged\"", schemaOutput, StringComparison.Ordinal);
        (int jsonSchemaCode, string jsonSchemaOutput) = RunCli(scratch, BuiltIn, "schema", "scripts", "--json");
        Assert.Equal(TalesCli.Ok, jsonSchemaCode);
        Assert.Contains("Notice", jsonSchemaOutput, StringComparison.Ordinal);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(set.Diagnostics);
        CampaignRunner runner = StartCampaign(set, "shape-rules", "shape-camp");
        IReadOnlyList<PlayFact> facts = runner.Execute("shapes", DeterministicRandom.Shared);
        Assert.Equal(["f7/1:0:null:south", "lantern:4", "holiday"], facts.OfType<ScriptSaidFact>().Select(f => f.Text));
        ScriptFailedFact failed = Assert.Single(runner.Execute("bad-shape", DeterministicRandom.Shared).OfType<ScriptFailedFact>());
        Assert.Contains("message.leg", failed.Reason, StringComparison.Ordinal);

        scratch.Write(Path.Combine("shape-rules", "notices.json"), """
            { "type": "data", "id": "notices", "schema": { "ref": "Notice" },
              "rows": [{ "kind": "sale", "item": "lantern", "price": "wrong" }] }
            """);
        ModuleSet invalid = ModuleLoader.Load(rulesDir, [scratch.Root], domains: BuiltIn);
        Assert.Contains(invalid.Diagnostics, d => d.Rule == "data.row" && d.Module == "shape-rules"
            && d.File!.EndsWith("notices.json", StringComparison.Ordinal) && d.JsonPath == "$.rows[0].price");

        scratch.Write(Path.Combine("shape-rules", "notices.json"), """
            { "type": "data", "id": "notices", "schema": { "ref": "Missing" }, "value": {} }
            """);
        ModuleSet unknown = ModuleLoader.Load(rulesDir, [scratch.Root], domains: BuiltIn);
        Assert.Contains(unknown.Diagnostics, d => d.Module == "shape-rules" && d.File!.EndsWith("notices.json", StringComparison.Ordinal)
            && d.JsonPath == "$.schema.ref" && d.Message.Contains("Missing", StringComparison.Ordinal));
    }

    [Fact]
    public void Same_named_local_and_dependency_schemas_keep_exported_types_in_their_own_module()
    {
        using TempModules scratch = new();
        (_, string campDir) = CreateMinimalRulesetAndCampaign(
            scratch,
            "cross-rules",
            "cross-camp",
            campScriptsJson: """{ "files": ["scripts/camp.ts"] }""",
            extraCampRequire: """{ "id": "cross-ext", "version": "^0.1.0" }""");
        scratch.Manifest("cross-ext", """
            {
              "format": 1, "id": "cross-ext", "kind": "extension", "version": "0.1.0",
              "title": "Cross Extension", "requires": [{ "id": "cross-rules", "version": "^0.1.0" }],
              "provenance": "Test.",
              "schemas": { "FloorMessage": { "tagged": { "tag": "kind", "variants": {
                "delivered": { "receipt": "number" }, "refused": { "reason": "string" }
              } } } },
              "scripts": {
                "files": ["scripts/ext.ts"],
                "exports": {
                  "queries": { "status": { "returns": { "ref": "FloorMessage" } } },
                  "events": { "notice": { "payload": { "ref": "FloorMessage" } } }
                }
              }
            }
            """);
        scratch.Write(Path.Combine("cross-ext", "scripts", "ext.ts"), """
            exportQuery("status", () => ({ kind: "delivered", receipt: 7 }));
            command("publish-cross", () => emitEvent("notice", { kind: "refused", reason: "closed" }));
            command("bad-cross", () => emitEvent("notice", { kind: "delivered", receipt: "wrong" } as unknown as ModuleSchemas["FloorMessage"]));
            """);
        JsonObject campManifest = JsonNode.Parse(File.ReadAllText(Path.Combine(campDir, "module.json")))!.AsObject();
        campManifest["schemas"] = JsonNode.Parse("""
            { "FloorMessage": { "tagged": { "tag": "kind", "variants": {
              "stop": { "journey": "string", "leg": "number" },
              "depart": { "crew": "string[]", "cargo": { "map": "number" } }
            } } } }
            """);
        File.WriteAllText(Path.Combine(campDir, "module.json"), campManifest.ToJsonString());
        scratch.Write(Path.Combine("cross-camp", "scripts", "camp.ts"), """
            // Existing module-local names remain available beside the generated index.
            interface Floor { label: string }
            type FloorMessage = { kind: "legacy"; floor: Floor };

            command("read-cross", () => {
                const original: FloorMessage = { kind: "legacy", floor: { label: "kept" } };
                const local: ModuleSchemas["FloorMessage"] = { kind: "stop", journey: "f7/1", leg: 2 };
                if (local.kind === "stop") {
                    // @ts-expect-error the local stop has no receipt from the dependency
                    const wrong = local.receipt;
                    say(`${original.floor.label}:${local.journey}:${local.leg}`);
                }
                const remote = query("cross-ext:status");
                if (remote.kind === "delivered") {
                    // @ts-expect-error the dependency's delivered variant has no journey
                    const wrong = remote.journey;
                    say(`receipt:${remote.receipt}`);
                } else {
                    say(`reason:${remote.reason}`);
                }
            });
            on("cross-ext:notice", (notice) => {
                if (notice.kind === "refused") say(`event:${notice.reason}`);
                else say(`event receipt:${notice.receipt}`);
            });
            """);

        (int code, string output) = RunCli(scratch, BuiltIn, "module", "validate", campDir);
        Assert.True(code == TalesCli.Ok, output);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(set.Diagnostics);
        CampaignRunner runner = StartCampaign(set, "cross-rules", "cross-camp");
        Assert.Equal(["kept:f7/1:2", "receipt:7"], runner.Execute("read-cross", DeterministicRandom.Shared).OfType<ScriptSaidFact>().Select(f => f.Text));
        Assert.Equal("event:closed", Assert.Single(runner.Execute("publish-cross", DeterministicRandom.Shared).OfType<ScriptSaidFact>()).Text);
        ScriptFailedFact failed = Assert.Single(runner.Execute("bad-cross", DeterministicRandom.Shared).OfType<ScriptFailedFact>());
        Assert.Contains("receipt", failed.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Named_variants_validate_json_and_script_values_equally_and_keep_bounds()
    {
        using JsonDocument declaration = JsonDocument.Parse("""
            { "Alias": { "ref": "Message" }, "Message": { "tagged": { "tag": "kind", "variants": {
              "stop": { "journey": "string", "leg": "number", "note": "string?" },
              "depart": { "crew": "string[]" }
            } } } }
            """);
        List<string> problems = [];
        IReadOnlyDictionary<string, ScriptSchemaType> schemas = ScriptSchema.ParseDeclarations(declaration.RootElement, "$.schemas", (_, at, message) => problems.Add($"{at}: {message}"));
        Assert.Empty(problems);
        ScriptSchemaType schema = schemas["Alias"];
        using JsonDocument json = JsonDocument.Parse("""{ "kind": "stop", "journey": "f7/1", "leg": 1.23456789 }""");
        JsonElement normalized = ScriptSchema.NormalizeJson(json.RootElement, schema, "$.value", (at, message) => problems.Add($"{at}: {message}"))!.Value;
        Jint.Engine engine = new();
        JsonElement fromScript = ScriptSchema.FromScript(engine.Evaluate("({kind: 'stop', journey: 'f7/1', leg: 1.23456789})"), schema, "$.value");
        Assert.Equal(normalized.GetRawText(), fromScript.GetRawText());
        Assert.Equal(JsonValueKind.Null, normalized.GetProperty("note").ValueKind);

        using JsonDocument invalid = JsonDocument.Parse("""{ "kind": "stop", "journey": "f7/1", "leg": "wrong" }""");
        Assert.Null(ScriptSchema.NormalizeJson(invalid.RootElement, schema, "$.value", (at, message) => problems.Add($"{at}: {message}")));
        Assert.Contains(problems, p => p.StartsWith("$.value.leg:", StringComparison.Ordinal));
        ScriptValueException jsError = Assert.Throws<ScriptValueException>(() => ScriptSchema.FromScript(engine.Evaluate("({kind: 'stop', journey: 'f7/1', leg: 'wrong'})"), schema, "$.value"));
        Assert.Contains("$.value.leg", jsError.Message, StringComparison.Ordinal);

        problems.Clear();
        using JsonDocument missing = JsonDocument.Parse("""{ "kind": "stop", "journey": "f7/1" }""");
        Assert.Null(ScriptSchema.NormalizeJson(missing.RootElement, schema, "$.value", (at, message) => problems.Add($"{at}: {message}")));
        Assert.Contains(problems, p => p.StartsWith("$.value.leg:", StringComparison.Ordinal));
        problems.Clear();
        using JsonDocument unknownTag = JsonDocument.Parse("""{ "kind": "unknown" }""");
        Assert.Null(ScriptSchema.NormalizeJson(unknownTag.RootElement, schema, "$.value", (at, message) => problems.Add($"{at}: {message}")));
        Assert.Contains(problems, p => p.StartsWith("$.value.kind:", StringComparison.Ordinal));
        ScriptValueException tagError = Assert.Throws<ScriptValueException>(() => ScriptSchema.FromScript(engine.Evaluate("({kind: 'unknown'})"), schema, "$.value"));
        Assert.Contains("$.value.kind", tagError.Message, StringComparison.Ordinal);

        using JsonDocument nullableRef = JsonDocument.Parse("""{ "ref": "Message", "nullable": true }""");
        ScriptSchemaType optional = ScriptSchema.Parse(nullableRef.RootElement, "$.type", (_, at, message) => problems.Add($"{at}: {message}"), declarations: schemas)!;
        Assert.True(optional.Nullable);
        using JsonDocument nullValue = JsonDocument.Parse("null");
        Assert.Equal(JsonValueKind.Null, ScriptSchema.NormalizeJson(nullValue.RootElement, optional, "$.value", (at, message) => problems.Add($"{at}: {message}"))!.Value.ValueKind);

        string many = "[" + string.Join(",", Enumerable.Repeat("\"person\"", ScriptSchema.MaxNodes)) + "]";
        using JsonDocument huge = JsonDocument.Parse($$"""{ "kind": "depart", "crew": {{many}} }""");
        List<string> bounds = [];
        Assert.Null(ScriptSchema.NormalizeJson(huge.RootElement, schema, "$.value", (at, message) => bounds.Add(message)));
        Assert.Contains(bounds, message => message.Contains("limit", StringComparison.Ordinal));
        ScriptValueException boundError = Assert.Throws<ScriptValueException>(() =>
            ScriptSchema.FromScript(engine.Evaluate($"({{kind: 'depart', crew: {many}}})"), schema, "$.value"));
        Assert.Contains("limit", boundError.Message, StringComparison.Ordinal);

        using JsonDocument cyclic = JsonDocument.Parse("""{ "One": { "ref": "Two" }, "Two": { "ref": "One" } }""");
        List<string> cycles = [];
        ScriptSchema.ParseDeclarations(cyclic.RootElement, "$.schemas", (_, at, message) => cycles.Add($"{at}: {message}"));
        Assert.Contains(cycles, message => message.Contains("circular", StringComparison.Ordinal));
    }
}
