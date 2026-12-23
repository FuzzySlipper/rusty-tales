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

        // 2. Open shop gate: ContextualCommandList() lists every always-admitted verb AND ActiveCommandForms admits gate: "any" on "journal":
        runner.Execute("open-shop", DeterministicRandom.Shared);
        IReadOnlyList<string> syntaxes = runner.ContextualCommandList();
        Assert.Contains("leave", syntaxes);
        Assert.Contains("view <member>", syntaxes);
        Assert.Contains("status", syntaxes);
        Assert.Contains("journal", syntaxes);
        Assert.Contains("codex [entry]", syntaxes);
        Assert.Contains("inspect <target>", syntaxes);
        Assert.Contains("look", syntaxes);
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
}
