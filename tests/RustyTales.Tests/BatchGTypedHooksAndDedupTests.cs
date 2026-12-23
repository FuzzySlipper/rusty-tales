using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Cli;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

public sealed class BatchGTypedHooksAndDedupTests
{
    [Fact]
    public void TypedHooks_ValidateAnswersUniformly_PassCharacterHandles_And_SupportNamedSchemas()
    {
        // 1. Named schemas on custom hooks via HookPoint.ParseSchema(..., declaringModule):
        ModuleManifest manifest = new(
            Source: new DirectoryModuleSource(Path.GetTempPath()),
            Format: 1,
            Id: "schema-mod",
            Kind: ModuleKind.Campaign,
            Version: new ModuleVersion(1, 0, 0),
            Title: "Schema Mod",
            Requires: [],
            Provenance: "Test.",
            Schemas: new Dictionary<string, ScriptSchemaType>(StringComparer.Ordinal)
            {
                ["OfferPatch"] = new ScriptRecordType(
                [
                    new("discount", ScriptPrimitiveType.Number),
                    new("note", ScriptPrimitiveType.String with { Nullable = true }),
                ]),
            });
        using JsonDocument refSchemaDoc = JsonDocument.Parse("""{ "ref": "OfferPatch" }""");
        List<string> schemaProblems = [];
        ScriptSchemaType? parsedHookSchema = HookPoint.ParseSchema(
            refSchemaDoc.RootElement,
            manifest,
            "$.hooks.offer",
            (path, rule, msg) => schemaProblems.Add($"{path} [{rule}]: {msg}"));
        Assert.Empty(schemaProblems);
        ScriptRecordType resolvedRecord = Assert.IsType<ScriptRecordType>(parsedHookSchema);
        Assert.Contains(resolvedRecord.Fields, f => f.Name == "discount");
        Assert.Contains(resolvedRecord.Fields, f => f.Name == "note");

        // 2. End-to-end typed hooks: uniform wrong-shape ScriptFailedFact across hooks,
        //    plus character handles directly on shop.stock, shop.transaction, advancement.level_hp,
        //    advancement.step, dialogue.input, and wandering.select_encounter.
        using TempModules scratch = new();
        scratch.Manifest("bg-art", """
            { "format": 1, "id": "bg-art", "kind": "assets", "version": "1.0.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        string rulesDir = Path.Combine(scratch.Root, "bg-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "bg-rules", "kind": "ruleset", "version": "1.0.0", "title": "BG Rules", "requires": [], "provenance": "Test." }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "kind": "experience", "experience": "class", "defer_level_up": true },
              {
                "type": "class",
                "id": "fighter",
                "name": "Fighter",
                "levels": [
                  { "xp": 0, "hp": "10" },
                  { "xp": 100, "hp": "8" },
                  { "xp": 200, "hp": "8" },
                  { "xp": 300, "hp": "8" },
                  { "xp": 400, "hp": "8" }
                ]
              },
              { "type": "item", "id": "gem", "name": "Gem", "kind": "treasure", "cost": 10, "currency": "gp", "weight": 1 },
              { "type": "character-creation", "id": "standard", "name": "Standard", "method": "array", "attributes": ["str"], "array": [12] }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "bg-camp");
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "bg-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "BG Camp",
              "provenance": "Test.",
              "requires": [
                { "id": "bg-rules", "version": ">=1.0.0" },
                { "id": "bg-art", "version": ">=1.0.0" }
              ],
              "scripts": {
                "files": ["scripts/main.ts"],
                "state": {
                  "bad_mode": "",
                  "seen_handles": ""
                }
              }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              {
                "type": "area",
                "id": "town",
                "name": "Town",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "wandering": { "scripted": true, "chance": 1.0 }
              },
              { "type": "event", "id": "shop", "kind": "shop", "text": "Market.", "items": [ { "item": "bg-rules:gem" } ] },
              { "type": "event", "id": "chat", "kind": "ask", "speaker": "Guide", "scripted": true, "text": "Ask away." },
              {
                "type": "character",
                "id": "aria",
                "name": "Aria",
                "race": "bg-rules:human",
                "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
                "stats": { "str": 14 },
                "progression": { "creation": "bg-rules:standard", "levels": [{ "class": "bg-rules:fighter", "gain": 10 }], "experience": 150 },
                "belongings": { "balances": { "gp": 100 } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "BG Camp",
                "start": { "area": "town", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["aria"]
              }
            ]
            """);
        File.WriteAllText(Path.Combine(campDir, "scripts", "main.ts"), """
            command("set-bad", (words) => {
              set("bad_mode", words[1] ?? "");
            });
            command("open-shop", () => { op({ op: "run_event", event: "bg-camp:shop" }); });
            command("open-chat", () => { op({ op: "run_event", event: "bg-camp:chat" }); });
            command("show-handles", (_w, s) => { say(s.seen_handles); });

            hook("shop.stock", (q, s) => {
              const names = q.party.map(m => `${m.name}:${m.stats.attributes["str"]}`).join(",");
              set("seen_handles", `stock=${names}`);
              if (s.bad_mode === "shop_stock") {
                return 42 as unknown as { cash: number };
              }
              return { cash: 50, stock: [{ item: "bg-rules:gem", remaining: 3 }] };
            });

            hook("shop.transaction", {
              when: (q) => q.action === "buy",
              run: (q, s) => {
                set("seen_handles", `${s.seen_handles}|tx=${q.member?.name}:${q.member?.stats.attributes["str"]}`);
                if (s.bad_mode === "shop_tx") {
                  return { allow: "yes" } as unknown as { allow: boolean };
                }
                return { allow: true };
              },
            });

            hook("advancement.level_hp", {
              when: () => true,
              run: (q, s) => {
                set("seen_handles", `${s.seen_handles}|hp=${q.character.name}:${q.character.progression.level}`);
                if (s.bad_mode === "level_hp") {
                  return { bonus: 99 } as unknown as { kept: number };
                }
                return 6;
              },
            });

            hook("advancement.step", {
              when: () => true,
              run: (q, s) => {
                if (s.bad_mode === "adv_step") {
                  return "not-an-object" as unknown as { done: boolean };
                }
                return { done: true, message: `Stepped ${q.character.name}` };
              },
            });

            hook("dialogue.input", (q, s) => {
              if (s.bad_mode === "dialogue") {
                return { attitude_delta: "lots" } as unknown as { handled: boolean };
              }
              return { handled: true, text: `Heard ${q.raw_input}` };
            });

            hook("wandering.select_encounter", (_q, s) => {
              if (s.bad_mode === "wandering") {
                return { groups: "bad" } as unknown as string;
              }
              return "none";
            });
            """);

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 17));
        runner.Begin(DeterministicRandom.Shared);

        // Happy path verifies CharacterHandles work directly across hooks!
        runner.Execute("open-shop", DeterministicRandom.Shared);
        Assert.DoesNotContain(runner.Execute("buy 1 1 Aria", DeterministicRandom.Shared), f => f is RefusedFact || f is ScriptFailedFact);
        runner.Execute("leave", DeterministicRandom.Shared);
        Assert.DoesNotContain(runner.Execute("level 1", DeterministicRandom.Shared), f => f is RefusedFact || f is ScriptFailedFact);
        string handles = string.Join("", runner.Execute("show-handles", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("stock=Aria:14", handles, StringComparison.Ordinal);
        Assert.Contains("tx=Aria:14", handles, StringComparison.Ordinal);
        Assert.Contains("hp=Aria:2", handles, StringComparison.Ordinal);

        // Wrong-shaped answers produce the SAME consistent ScriptFailedFact validation error across EVERY converted hook!
        runner.Execute("set-bad shop_stock", DeterministicRandom.Shared);
        List<PlayFact> badStock = runner.Execute("open-shop", DeterministicRandom.Shared);
        Assert.Contains(badStock, f => f is ScriptFailedFact sf && sf.Call.Contains("shop.stock", StringComparison.Ordinal));
        Assert.DoesNotContain(badStock, f => f is RefusedFact r && r.Reason.Contains("JSON", StringComparison.OrdinalIgnoreCase));
        runner.Execute("leave", DeterministicRandom.Shared);

        runner.Execute("set-bad shop_tx", DeterministicRandom.Shared);
        runner.Execute("open-shop", DeterministicRandom.Shared);
        List<PlayFact> badTx = runner.Execute("buy 1 1 Aria", DeterministicRandom.Shared);
        Assert.Contains(badTx, f => f is ScriptFailedFact sf && sf.Call.Contains("shop.transaction", StringComparison.Ordinal) && sf.Reason.Contains("allow", StringComparison.Ordinal));
        runner.Execute("leave", DeterministicRandom.Shared);

        runner.Execute("set-bad level_hp", DeterministicRandom.Shared);
        runner.State.Party[0].Experience = 250m;
        List<PlayFact> badHp = runner.Execute("level 1", DeterministicRandom.Shared);
        Assert.Contains(badHp, f => f is ScriptFailedFact sf && sf.Call.Contains("advancement.level_hp", StringComparison.Ordinal) && sf.Reason.Contains("bonus", StringComparison.Ordinal));

        runner.Execute("set-bad adv_step", DeterministicRandom.Shared);
        runner.State.Party[0].Experience = 350m;
        List<PlayFact> badStep = runner.Execute("level 1", DeterministicRandom.Shared);
        Assert.Contains(badStep, f => f is ScriptFailedFact sf && sf.Call.Contains("advancement.step", StringComparison.Ordinal));

        runner.Execute("set-bad dialogue", DeterministicRandom.Shared);
        runner.Execute("open-chat", DeterministicRandom.Shared);
        List<PlayFact> badDlg = runner.Execute("hello", DeterministicRandom.Shared);
        Assert.Contains(badDlg, f => f is ScriptFailedFact sf && sf.Call.Contains("dialogue.input", StringComparison.Ordinal) && sf.Reason.Contains("attitude_delta", StringComparison.Ordinal));
        runner.Execute("bye", DeterministicRandom.Shared);

        runner.Execute("set-bad wandering", DeterministicRandom.Shared);
        List<PlayFact> badWander = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(badWander, f => f is ScriptFailedFact sf && sf.Call.Contains("wandering.select_encounter", StringComparison.Ordinal) && sf.Reason.Contains("groups", StringComparison.Ordinal));
    }

    [Fact]
    public void WorldInteraction_AutoCollectPickupSet_EmitsVariableFact()
    {
        using TempModules scratch = new();
        scratch.Manifest("wi-art", """
            { "format": 1, "id": "wi-art", "kind": "assets", "version": "1.0.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        string rulesDir = Path.Combine(scratch.Root, "wi-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "wi-rules", "kind": "ruleset", "version": "1.0.0", "title": "WI Rules", "requires": [], "provenance": "Test." }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "condition", "id": "blessed", "name": "Blessed" },
              {
                "type": "spell",
                "id": "spark",
                "name": "Spark",
                "lists": { "scout": 1 },
                "range": "touch",
                "duration": "instant",
                "area": "1",
                "casting_time": "1",
                "field": { "target": "self", "text": "Spark." },
                "description": "Spark."
              },
              { "type": "class", "id": "scout", "name": "Scout", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "method": "array", "attributes": ["str"], "array": [10] }
            ]
            """);
        string campDir = Path.Combine(scratch.Root, "wi-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1, "id": "wi-camp", "kind": "campaign", "version": "1.0.0", "title": "WI Camp", "provenance": "Test.",
              "requires": [{ "id": "wi-rules", "version": ">=1.0.0" }, { "id": "wi-art", "version": ">=1.0.0" }]
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "got_coin", "value_type": "boolean", "initial": "false" },
              {
                "type": "area",
                "id": "room",
                "name": "Room",
                "continuous": { "bounds": { "min": [0, 0, -1], "max": [10, 10, 5] }, "eye_height": 1.6, "body_radius": 0.35, "body_height": 1.8 },
                "entries": { "start": { "at": [0, 0], "facing": "east", "pos": [2.0, 2.0, 0.0], "yaw": 0.0 } },
                "interactables": [
                  {
                    "id": "lucky_coin",
                    "name": "Lucky Coin",
                    "kind": "lever",
                    "pos": [2.2, 2.0, 0.0],
                    "radius": 0.6,
                    "reach": 3.0,
                    "sight": false,
                    "set": { "got_coin": "true" }
                  }
                ]
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Hero",
                "race": "wi-rules:human",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "wi-rules:standard", "levels": [{ "class": "wi-rules:scout", "gain": 20 }] }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "WI Camp",
                "start": { "area": "room", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 3));
        runner.Begin(DeterministicRandom.Shared);

        List<PlayFact> facts = runner.Execute("use lucky_coin", DeterministicRandom.Shared);
        Assert.True(runner.State.Variables["got_coin"].Boolean);
        Assert.Contains(facts, f => f is VariableFact vf && vf.Variable == "got_coin" && vf.Value.Boolean);
    }

    [Fact]
    public void OpenGateAdmission_MatchesHelpList_And_TaggedHostFunctionsEnforceReadOnlyAndZeroCost()
    {
        using TempModules scratch = new();
        scratch.Manifest("gt-art", """
            { "format": 1, "id": "gt-art", "kind": "assets", "version": "1.0.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        string rulesDir = Path.Combine(scratch.Root, "gt-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "gt-rules", "kind": "ruleset", "version": "1.0.0", "title": "GT Rules", "requires": [], "provenance": "Test." }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "condition", "id": "blessed", "name": "Blessed" },
              {
                "type": "spell",
                "id": "spark",
                "name": "Spark",
                "lists": { "scout": 1 },
                "range": "touch",
                "duration": "instant",
                "area": "1",
                "casting_time": "1",
                "field": { "target": "self", "text": "Spark." },
                "description": "Spark."
              },
              { "type": "class", "id": "scout", "name": "Scout", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "item", "id": "gem", "name": "Gem", "kind": "treasure", "cost": 10, "currency": "gp", "weight": 1 },
              { "type": "character-creation", "id": "standard", "name": "Standard", "method": "array", "attributes": ["str"], "array": [10] }
            ]
            """);
        string campDir = Path.Combine(scratch.Root, "gt-camp");
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1, "id": "gt-camp", "kind": "campaign", "version": "1.0.0", "title": "GT Camp", "provenance": "Test.",
              "requires": [{ "id": "gt-rules", "version": ">=1.0.0" }, { "id": "gt-art", "version": ">=1.0.0" }],
              "scripts": {
                "files": ["scripts/main.ts"],
                "state": { "probe_mode": "" },
                "character_data": { "badge": { "type": "string", "default": "" } }
              }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "area", "id": "town", "name": "Town", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              { "type": "event", "id": "market", "kind": "shop", "text": "Shop.", "items": [{ "item": "gt-rules:gem" }] },
              {
                "type": "character",
                "id": "hero",
                "name": "Hero",
                "race": "gt-rules:human",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "gt-rules:standard", "levels": [{ "class": "gt-rules:scout", "gain": 20 }] },
                "belongings": { "balances": { "gp": 50 } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "GT Camp",
                "start": { "area": "town", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);
        File.WriteAllText(Path.Combine(campDir, "scripts", "main.ts"), """
            command("open-shop", () => { op({ op: "run_event", event: "gt-camp:market" }); });
            command("set-probe", (words) => { set("probe_mode", words[1] ?? ""); });

            // Zero-cost command trying to call set_character_data (tagged WorldEffect) must be refused!
            command("free-mutate", () => {
              set_character_data(party().members[0]!.id, "badge", "cheat");
            }, { costs_time: false });

            // Command form registered on an extensible always-admitted gate verb ("view") with gate: "any"
            addCommandForm("view", {
              syntax: "view seal details",
              description: "Inspect the guild seal details.",
              gate: "any",
              decide: (words) => words[1] === "seal" && words[2] === "details" ? "take" : "pass",
              run: () => { say("custom view seal"); },
            });

            // Read-only hook trying to call set_character_data or set must be refused!
            hook("shop.price_multiplier", (_q, s) => {
              if (s.probe_mode === "char_data") {
                set_character_data(party().members[0]!.id, "badge", "readonly-cheat");
              }
              if (s.probe_mode === "state") {
                set("probe_mode", "mutated");
              }
              return 1.0;
            });
            """);

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 5));
        runner.Begin(DeterministicRandom.Shared);

        // 1. Zero-cost command refusing tagged WorldEffect function `set_character_data`:
        List<PlayFact> zeroCostFacts = runner.Execute("free-mutate", DeterministicRandom.Shared);
        Assert.Contains(zeroCostFacts, f => f is ScriptFailedFact sf && sf.Reason.Contains("zero-cost", StringComparison.OrdinalIgnoreCase));

        // 2. Open shop gate: ContextualCommandList() uses real registered & built-in syntaxes for admitted verbs (preserving plain look)!
        runner.Execute("open-shop", DeterministicRandom.Shared);
        IReadOnlyList<string> syntaxes = runner.ContextualCommandList();
        Assert.Contains("leave", syntaxes);
        Assert.Contains("view <member>", syntaxes);
        Assert.Contains("status", syntaxes);
        Assert.Contains("journal [category]", syntaxes);
        Assert.Contains("codex [category]", syntaxes);
        Assert.Contains(syntaxes, s => s.StartsWith("inspect", StringComparison.Ordinal) && s.Contains("here", StringComparison.Ordinal));
        Assert.Contains("look", syntaxes);
        Assert.DoesNotContain(syntaxes, s => s.StartsWith("look ", StringComparison.Ordinal));
        Assert.Contains("help [command|all]", syntaxes);

        // ActiveCommandForms(all: false) now surfaces the gate:"any" form on "view" because CurrentGateAdmitsVerb shares OpenGateAdmitsVerb!
        Assert.Contains(runner.ActiveCommandForms(all: false), f => f.Syntax == "view seal details");
        // And executing it works inside the open shop!
        List<PlayFact> viewFacts = runner.Execute("view seal details", DeterministicRandom.Shared);
        Assert.Contains(viewFacts, f => f is ScriptSaidFact s && s.Text == "custom view seal");
        runner.Execute("leave", DeterministicRandom.Shared);

        // 3. Read-only hook refusing tagged WorldEffect (`set_character_data`) and StateWrite (`set`):
        ShopPriceMultiplierQuery priceQuery = new("gt-camp:market", "buy", "gt-rules:gem", 10m, "gt-rules:gp");

        runner.Execute("set-probe char_data", DeterministicRandom.Shared);
        List<PlayFact> roCharData = [];
        rules.Domains.Ask(RpgHooks.ShopPriceMultiplier, new CampaignContext(runner, null, roCharData), priceQuery);
        Assert.Contains(roCharData, f => f is ScriptFailedFact sf && sf.Call.Contains("shop.price_multiplier", StringComparison.Ordinal) && sf.Reason.Contains("may only read", StringComparison.OrdinalIgnoreCase));

        runner.Execute("set-probe state", DeterministicRandom.Shared);
        List<PlayFact> roState = [];
        rules.Domains.Ask(RpgHooks.ShopPriceMultiplier, new CampaignContext(runner, null, roState), priceQuery);
        Assert.Contains(roState, f => f is ScriptFailedFact sf && sf.Call.Contains("shop.price_multiplier", StringComparison.Ordinal) && sf.Reason.Contains("may only read", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void FloorItemTargetProvider_TwoStacksAtOneCell_PreserveDistinctWorldPositionsAndMutations()
    {
        using TempModules scratch = new();
        scratch.Manifest("fl-art", """
            { "format": 1, "id": "fl-art", "kind": "assets", "version": "1.0.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        string rulesDir = Path.Combine(scratch.Root, "fl-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "fl-rules", "kind": "ruleset", "version": "1.0.0", "title": "FL Rules", "requires": [], "provenance": "Test." }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "condition", "id": "blessed", "name": "Blessed" },
              {
                "type": "spell",
                "id": "spark",
                "name": "Spark",
                "lists": { "scout": 1 },
                "range": "touch",
                "duration": "instant",
                "area": "1",
                "casting_time": "1",
                "field": { "target": "self", "text": "Spark." },
                "description": "Spark."
              },
              { "type": "class", "id": "scout", "name": "Scout", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "item_state", "id": "lit", "value_type": "boolean", "initial": "false" },
              { "type": "item", "id": "torch", "name": "Torch", "kind": "tool", "weight": 1, "cost": 1, "currency": "gp", "state": { "lit": "false" } },
              { "type": "character-creation", "id": "standard", "name": "Standard", "method": "array", "attributes": ["str"], "array": [10] }
            ]
            """);
        string campDir = Path.Combine(scratch.Root, "fl-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1, "id": "fl-camp", "kind": "campaign", "version": "1.0.0", "title": "FL Camp", "provenance": "Test.",
              "requires": [{ "id": "fl-rules", "version": ">=1.0.0" }, { "id": "fl-art", "version": ">=1.0.0" }]
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "continuous": { "bounds": { "min": [0, 0, -1], "max": [10, 10, 5] }, "eye_height": 1.6, "body_radius": 0.35, "body_height": 1.8 },
                "entries": { "start": { "at": [0, 0], "facing": "east", "pos": [1.0, 1.0, 0.0], "yaw": 0.0 } }
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Hero",
                "race": "fl-rules:human",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "fl-rules:standard", "levels": [{ "class": "fl-rules:scout", "gain": 20 }] }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "FL Camp",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 5));
        runner.Begin(DeterministicRandom.Shared);

        Definition area = runner.State.Area;
        Definition torch = rules.Find(DefinitionTypes.Item, "fl-rules:torch", out _) ?? throw new InvalidOperationException();
        runner.State.Features.FloorItems.Add(new FloorItem { Area = area, X = 2, Y = 2, WorldX = 2.15, WorldY = 2.25, WorldZ = 0.0, Copy = ItemCopy.Default(torch), Count = 1 });
        runner.State.Features.FloorItems.Add(new FloorItem { Area = area, X = 2, Y = 2, WorldX = 2.85, WorldY = 2.75, WorldZ = 0.0, Copy = ItemCopy.Default(torch), Count = 1 });

        CampaignContext ctx = new(runner, new DiceRoller(DeterministicRandom.Shared, 7, "test"), []);
        IWorldTargetProvider provider = rules.Domains.TargetProviders.Single(p => p.Id == "features.floor");

        List<WorldTarget> spatial = provider.EnumerateSpatial(ctx, area.QualifiedId).ToList();
        Assert.Equal(2, spatial.Count);
        Assert.Equal(2.15, spatial[0].Position!.Value.X, 3);
        Assert.Equal(2.85, spatial[1].Position!.Value.X, 3);

        // Resolving and mutating the second stack's target MUST update the second stack's state and position, leaving stack 0 untouched!
        WorldTarget second = provider.Resolve(ctx, spatial[1].Place)!;
        Assert.Equal(2.85, second.Position!.Value.X, 3);
        Assert.Equal(2.75, second.Position!.Value.Y, 3);
        var resolvedEntity = Assert.IsType<RustyTales.Core.Domains.Systemic.ResolvedEntity>(second.OwnerPayload);
        Assert.True(resolvedEntity.UpdateItemCopy!(c => c.With("lit", Value.Of(true))));
        Assert.False(runner.State.Features.FloorItems[0].Copy.State["lit"].Boolean);
        Assert.True(runner.State.Features.FloorItems[1].Copy.State["lit"].Boolean);
    }

    [Fact]
    public void TypedHooks_ReviewRegressions_CharacterImportSchema_StandaloneFailures_NullableItemLevel_And_ItemUseTargetCharacter()
    {
        using TempModules scratch = new();
        scratch.Manifest("hr-art", """
            { "format": 1, "id": "hr-art", "kind": "assets", "version": "1.0.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        string rulesDir = Path.Combine(scratch.Root, "hr-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            {
              "format": 1, "id": "hr-rules", "kind": "ruleset", "version": "1.0.0", "title": "HR Rules", "requires": [], "provenance": "Test.",
              "scripts": { "files": ["scripts/hooks.ts"] }
            }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "condition", "id": "blessed", "name": "Blessed" },
              {
                "type": "spell",
                "id": "spark",
                "name": "Spark",
                "lists": { "scout": 1 },
                "range": "touch",
                "duration": "instant",
                "area": "1",
                "casting_time": "1",
                "field": { "target": "self", "text": "Spark." },
                "description": "Spark."
              },
              { "type": "class", "id": "scout", "name": "Scout", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "item", "id": "tonic", "name": "Tonic", "kind": "consumable", "weight": 1, "cost": 5, "currency": "gp", "use": { "target": "ally", "text": "Refreshed." } },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "method": "array",
                "attributes": ["str"],
                "array": [12],
                "starting_kits": [{ "class": "scout", "pack": ["tonic"] }]
              }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(rulesDir, "scripts"));
        File.WriteAllText(Path.Combine(rulesDir, "scripts", "hooks.ts"), """
            hook("creation.step", (q) => {
              if (q.name === "BadStep" && q.stage === "traits") {
                return { attributes: true } as unknown as { attributes: Record<string, number> };
              }
              return null;
            });

            hook("creation.finalize", (q) => {
              if (q.name === "CheckLevel") {
                const lvl = q.character.pack_items[0]?.level;
                return { traits: { item_level_state: lvl === null ? "null" : String(lvl) } };
              }
              return null;
            });

            hook("character.import", (q) => {
              if (q.format === "bad-wrapped") {
                return { character: { name: 42, attributes: false } } as unknown as { error: string };
              }
              if (q.format === "bad-bare") {
                return { name: 42, attributes: false } as unknown as { error: string };
              }
              if (q.format === "bad-log") {
                return { log: 1 } as unknown as { error: string };
              }
              if (q.format === "bad-missing-name") {
                return { attributes: {} } as unknown as { error: string };
              }
              if (q.format === "valid-bare-acts-as") {
                return {
                  name: "Lyra",
                  race: "hr-rules:human",
                  acts_as: { class: "hr-rules:scout", level: 2 },
                  attributes: { str: 14 },
                  tracks: { hp: { current: 20, max: 20 } },
                  pack: [
                    {
                      item: "hr-rules:tonic",
                      spells: ["hr-rules:spark"],
                      conditions: ["hr-rules:blessed"],
                      condition_expiry_steps: { "hr-rules:blessed": 10 },
                    },
                  ],
                };
              }
              if (q.format === "valid-wrapped-acts-as") {
                return {
                  character: {
                    name: "Orin",
                    race: "hr-rules:human",
                    acts_as: { level: 2 },
                    attributes: { str: 13 },
                    tracks: { hp: { current: 20, max: 20 } },
                    pack: [
                      {
                        item: "hr-rules:tonic",
                        spells: ["hr-rules:spark"],
                        conditions: ["hr-rules:blessed"],
                        condition_expiry_steps: { "hr-rules:blessed": 10 },
                      },
                    ],
                  },
                  log: ["wrapped-ok"],
                };
              }
              return null;
            });
            """);

        string campDir = Path.Combine(scratch.Root, "hr-camp");
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1, "id": "hr-camp", "kind": "campaign", "version": "1.0.0", "title": "HR Camp", "provenance": "Test.",
              "requires": [{ "id": "hr-rules", "version": ">=1.0.0" }, { "id": "hr-art", "version": ">=1.0.0" }],
              "scripts": {
                "files": ["scripts/main.ts"],
                "state": { "item_use_log": "" }
              }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "area", "id": "town", "name": "Town", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              {
                "type": "character",
                "id": "aria",
                "name": "Aria",
                "race": "hr-rules:human",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 12 },
                "progression": { "creation": "hr-rules:standard", "levels": [{ "class": "hr-rules:scout", "gain": 20 }] },
                "belongings": { "pack": ["hr-rules:tonic"] }
              },
              {
                "type": "character",
                "id": "bram",
                "name": "Bram",
                "race": "hr-rules:human",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 12 },
                "progression": { "creation": "hr-rules:standard", "levels": [{ "class": "hr-rules:scout", "gain": 20 }] }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "HR Camp",
                "start": { "area": "town", "entry": "start" },
                "party": { "min": 2, "max": 4 },
                "starting_party": ["aria", "bram"]
              }
            ]
            """);
        File.WriteAllText(Path.Combine(campDir, "scripts", "main.ts"), """
            command("use-text-target", () => {
              const aria = party().members[0]!;
              op({ op: "use_item", member: aria.id, item: "hr-rules:tonic", target: "north" });
            });
            hook("item.use", (q, s) => {
              const direct = q.target_character ? character(q.target) : null;
              const match = q.target_character !== null && direct !== null && q.target_character.id === direct.id && q.target_character.name === direct.name;
              const entry = `tgt=${q.target}|has=${q.target_character !== null}|match=${match}`;
              set("item_use_log", s.item_use_log ? `${s.item_use_log};${entry}` : entry);
              return true;
            });
            """);

        foreach (string dir in new[] { rulesDir, campDir })
        {
            using StringWriter sw = new();
            Assert.True(TalesCli.Run(["module", "validate", dir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        // R12076-4: Generated tales.d.ts declares nullable level on creation item summary!
        string dts = File.ReadAllText(Path.Combine(rulesDir, "scripts", "out", "tales.d.ts"));
        Assert.Contains("readonly level: number | null;", dts, StringComparison.Ordinal);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition creation = rules.Find(DefinitionTypes.CharacterCreation, "hr-rules:standard", out _) ?? throw new InvalidOperationException();
        Definition race = rules.Find(DefinitionTypes.Race, "hr-rules:human", out _) ?? throw new InvalidOperationException();
        Definition cls = rules.Find(DefinitionTypes.Class, "hr-rules:scout", out _) ?? throw new InvalidOperationException();

        // R12076-3: Single-function creation.step returning malformed { attributes: true } MUST fail creation with hook + field path!
        IReadOnlyList<ModuleStamp> stamps = Character.StampsOf(set);
        DiceRoller dice = new(DeterministicRandom.Shared, 7, "test");
        List<ModuleDiagnostic> badStepProblems = [];
        Character? badChar = CharacterRules.Create(
            rules,
            stamps,
            new CreationRequest("BadStep", cls.QualifiedId, race.QualifiedId),
            dice,
            badStepProblems);
        Assert.Null(badChar);
        Assert.Contains(badStepProblems, p => p.Message.Contains("creation.step", StringComparison.Ordinal) && p.Message.Contains("attributes", StringComparison.Ordinal));

        // R12076-4: Ordinary kit item with no level passes level === null to creation.finalize without throwing!
        List<ModuleDiagnostic> okProblems = [];
        Character? goodChar = CharacterRules.Create(
            rules,
            stamps,
            new CreationRequest("CheckLevel", cls.QualifiedId, race.QualifiedId),
            dice,
            okProblems);
        Assert.NotNull(goodChar);
        Assert.Empty(okProblems);
        Assert.Equal("null", goodChar!.Traits["item_level_state"]);

        // R12076-1 & R12076-3: Malformed wrapped, bare, and log-field character.import answers MUST fail through the shared schema validator (NOT "No character.import handler recognized format")!
        LegacyCharacterImportResult badWrapped = CharacterImport.ImportLegacy([1, 2], "bad-wrapped", "bad-wrapped.bin", set, dice: dice);
        Assert.False(badWrapped.Succeeded);
        Assert.Contains(badWrapped.Problems, p => p.Message.Contains("character.import", StringComparison.Ordinal) && p.Message.Contains("character.name", StringComparison.Ordinal));
        Assert.DoesNotContain(badWrapped.Problems, p => p.Message.Contains("recognized format", StringComparison.Ordinal));

        LegacyCharacterImportResult badBare = CharacterImport.ImportLegacy([1, 2], "bad-bare", "bad-bare.bin", set, dice: dice);
        Assert.False(badBare.Succeeded);
        Assert.Contains(badBare.Problems, p => p.Message.Contains("character.import", StringComparison.Ordinal) && p.Message.Contains("name", StringComparison.Ordinal));

        LegacyCharacterImportResult badLog = CharacterImport.ImportLegacy([1, 2], "bad-log", "bad-log.bin", set, dice: dice);
        Assert.False(badLog.Succeeded);
        Assert.Contains(badLog.Problems, p => p.Message.Contains("character.import", StringComparison.Ordinal) && p.Message.Contains("log", StringComparison.Ordinal));

        // R12076-5: Incomplete bare answer `{ attributes: {} }` MUST be rejected by the hook schema (missing name)!
        LegacyCharacterImportResult badMissingName = CharacterImport.ImportLegacy([1, 2], "bad-missing-name", "bad-missing-name.bin", set, dice: dice);
        Assert.False(badMissingName.Succeeded);
        Assert.Contains(badMissingName.Problems, p => p.Message.Contains("hook character.import", StringComparison.Ordinal) && p.Message.Contains("name", StringComparison.Ordinal));

        // R12076-5: Valid canonical bare & wrapped characters with acts_as object and inscribed/conditioned item entries MUST succeed!
        LegacyCharacterImportResult okBare = CharacterImport.ImportLegacy([1, 2], "valid-bare-acts-as", "bare.bin", set, dice: dice);
        Assert.True(okBare.Succeeded, string.Join(Environment.NewLine, okBare.Problems));
        Assert.Equal("Lyra", okBare.Character!.Name);
        Assert.Equal(2, okBare.Character.ActsAs?.Level);
        Assert.Contains("hr-rules:spark", okBare.Character.Pack.CopyAt(0)!.InscribedSpells ?? []);

        LegacyCharacterImportResult okWrapped = CharacterImport.ImportLegacy([1, 2], "valid-wrapped-acts-as", "wrapped.bin", set, dice: dice);
        Assert.True(okWrapped.Succeeded, string.Join(Environment.NewLine, okWrapped.Problems));
        Assert.Equal("Orin", okWrapped.Character!.Name);
        Assert.Equal(2, okWrapped.Character.ActsAs?.Level);
        Assert.Contains("hr-rules:spark", okWrapped.Character.Pack.CopyAt(0)!.InscribedSpells ?? []);
        Assert.Contains("wrapped-ok", okWrapped.Log);

        // R12076-2: item.use passes target_character matching character(id) for a party member target, and null for absent/text targets!
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 5));
        runner.Begin(DeterministicRandom.Shared);

        runner.Execute("use 1 hr-rules:tonic 2", DeterministicRandom.Shared);
        runner.Execute("use 1 hr-rules:tonic", DeterministicRandom.Shared);
        runner.Execute("use-text-target", DeterministicRandom.Shared);

        string useLog = runner.State.Domains.Get(ScriptsSection.Instance).Of("hr-camp").Fields["item_use_log"].GetString()!;
        Assert.Contains($"tgt={runner.State.Party[1].Id}|has=true|match=true", useLog, StringComparison.Ordinal);
        Assert.Contains("tgt=|has=false|match=false", useLog, StringComparison.Ordinal);
        Assert.Contains("tgt=north|has=false|match=false", useLog, StringComparison.Ordinal);
    }
}
