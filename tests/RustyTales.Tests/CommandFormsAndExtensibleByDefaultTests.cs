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
/// Verification for #11984 (Campaign #11982):
/// extensible-by-default built-in gameplay commands, owner-aware <c>extendCommand</c> dispatch
/// on shared verbs (<c>identify</c>, <c>pass</c>), distinct <c>addCommandForm</c> syntax forms
/// respecting <see cref="CommandGate"/> isolation and surfaced in <c>help</c>/<c>tales schema</c>,
/// and protected non-extensible meta/modal verbs.
/// </summary>
public sealed class CommandFormsAndExtensibleByDefaultTests
{
    private static readonly DomainRegistry BuiltIn = TalesDomains.Default;

    private static (int Code, string Output) RunCli(TempModules scratch, params string[] args)
    {
        using StringWriter output = new();
        int code = TalesCli.Run(args, output, scratch.Root, BuiltIn);
        return (code, output.ToString());
    }

    private static void WriteBase(TempModules scratch, string campId, string scriptTs)
    {
        string artDir = Path.Combine(scratch.Root, "cf-art");
        if (!Directory.Exists(artDir))
        {
            scratch.Manifest("cf-art", """
                {
                  "format": 1,
                  "id": "cf-art",
                  "kind": "assets",
                  "version": "0.1.0",
                  "title": "CF Art",
                  "requires": [],
                  "provenance": "Test."
                }
                """);
            string png = Path.Combine(artDir, "sprites", "hero.png");
            Directory.CreateDirectory(Path.GetDirectoryName(png)!);
            File.WriteAllBytes(png, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
            scratch.Write("cf-art/assets.json", """
                [
                  { "type": "asset", "id": "hero_fig", "media": "sheet", "file": "sprites/hero.png", "frame_size": [1, 1], "frame_count": 1, "faces": "right", "height": 1 }
                ]
                """);
        }

        string rulesDir = Path.Combine(scratch.Root, "cf-rules");
        if (!Directory.Exists(rulesDir))
        {
            scratch.Manifest("cf-rules", """
                {
                  "format": 1,
                  "id": "cf-rules",
                  "kind": "ruleset",
                  "version": "0.1.0",
                  "title": "CF Rules",
                  "requires": [],
                  "provenance": "Test."
                }
                """);
            scratch.Write("cf-rules/rules.json", """
                [
                  { "type": "currency", "id": "gold", "name": "Gold" },
                  { "type": "economy", "id": "econ", "sell_fraction": 0.5 },
                  { "type": "slot", "id": "hand", "name": "Hand", "kinds": ["tool"] },
                  { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
                  { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
                  { "type": "race", "id": "human", "name": "Human" },
                  { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "10" }] },
                  { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
                  { "type": "item", "id": "monkey_wrench", "name": "Monkey Wrench", "kind": "tool", "weight": 1, "cost": 4, "currency": "gold" },
                  { "type": "item", "id": "mystery_key", "name": "Brass Key", "unknown_name": "Strange Key", "kind": "tool", "weight": 1, "cost": 10, "currency": "gold" },
                  { "type": "body", "id": "party_body", "name": "Party", "step_ms": 500, "actions": [] }
                ]
                """);
        }

        scratch.Manifest(campId, $$"""
            {
              "format": 1,
              "id": "{{campId}}",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "{{campId}}",
              "requires": [
                { "id": "cf-rules", "version": "^0.1.0" },
                { "id": "cf-art", "version": "^0.1.0" }
              ],
              "scripts": {
                "files": ["scripts/forms.ts"],
                "state": { "camp_bought": 0 }
              },
              "provenance": "Test."
            }
            """);

        scratch.Write(Path.Combine(campId, "campaign.json"), """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Hero",
                  "creation": "cf-rules:standard",
                  "race": "cf-rules:human",
                  "levels": [{ "class": "cf-rules:fighter", "gain": 10 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 10, "max": 10 } },
                  "balances": { "gold": 50 },
                  "equipment": [],
                  "pack": ["cf-rules:monkey_wrench", { "item": "cf-rules:mystery_key", "state": { "identified": false } }],
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "event",
                "id": "town_shop",
                "kind": "shop",
                "text": "Town Shop.",
                "identify_fraction": 0.2,
                "items": [{ "item": "cf-rules:monkey_wrench" }]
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
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "area",
                "id": "arena",
                "name": "Arena",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "arena_tactics",
                "area": "arena",
                "bodies": [{ "id": "party", "body": "cf-rules:party_body", "party": true }]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Command Forms Proof",
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"],
                "start": { "area": "hall", "entry": "start" }
              }
            ]
            """);

        scratch.Write(Path.Combine(campId, "scripts/forms.ts"), scriptTs);
    }

    private static (RuleSet Rules, CampaignRunner Runner) StartValidated(TempModules scratch, string campId)
    {
        string campDir = Path.Combine(scratch.Root, campId);
        (int valCode, string valOut) = RunCli(scratch, "module", "validate", campDir);
        Assert.True(valCode == TalesCli.Ok, valOut);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        List<Character> party = CampaignRunner.StartingParty(rules, campaign)!;
        CampaignState state = CampaignRunner.NewState(rules, campaign, party, seed: 42);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return (rules, runner);
    }

    [Fact]
    public void Proof1_SingleAvatarEquipForm_works_alongside_builtin_and_surfaces_in_help()
    {
        using TempModules scratch = new();
        WriteBase(scratch, "single-equip", """
            addCommandForm("equip", {
              syntax: "equip <item>",
              description: "Equips an item directly on the lone avatar.",
              decide: (words) => words.length === 2 ? "take" : "pass",
              run: (words) => {
                op({ op: "command", line: `equip 1 ${words[1]}` });
                say(`avatar-equipped:${words[1]}`);
              },
            });
            """);

        (_, CampaignRunner runner) = StartValidated(scratch, "single-equip");

        // `help equip` lists both built-in syntax and module-added form + description.
        string helpOut = string.Join("\n", runner.Execute("help equip", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("equip <item>", helpOut);
        Assert.Contains("Equips an item directly on the lone avatar.", helpOut);

        // Single-avatar form `equip monkey_wrench` runs the added form and equips the wrench!
        List<PlayFact> singleFacts = runner.Execute("equip monkey_wrench", DeterministicRandom.Shared);
        Assert.Contains(singleFacts.OfType<ScriptSaidFact>(), f => f.Text == "avatar-equipped:monkey_wrench");
        Assert.Contains(runner.State.Party[0].Equipment.Copies, c => c.Item.Id == "monkey_wrench");

        // Built-in form `unequip 1 monkey_wrench` + `equip 1 monkey_wrench` still hits EquipCommand directly without triggering addCommandForm.
        runner.Execute("unequip 1 monkey_wrench", DeterministicRandom.Shared);
        List<PlayFact> builtInFacts = runner.Execute("equip 1 monkey_wrench", DeterministicRandom.Shared);
        Assert.DoesNotContain(builtInFacts.OfType<ScriptSaidFact>(), f => f.Text.StartsWith("avatar-equipped:", StringComparison.Ordinal));
        Assert.Contains(runner.State.Party[0].Equipment.Copies, c => c.Item.Id == "monkey_wrench");
    }

    [Fact]
    public void Proof2_BuySell_camp_market_form_and_town_shop_passthrough_preserve_rng_and_turns()
    {
        using TempModules scratch = new();
        WriteBase(scratch, "camp-buy", """
            addCommandForm("buy", {
              syntax: "buy <item>",
              description: "Buys an item from the camp market outside town shops.",
              decide: (words) => words.length === 2 && words[1] === "wrench" ? "take" : "pass",
              run: (_words, state) => {
                set("camp_bought", state.camp_bought + 1);
                op({ op: "apply", do: { op: "give_item", item: "cf-rules:monkey_wrench" } });
                say("camp-bought-wrench");
              },
            });

            addCommandForm("sell", {
              syntax: "sell <item>",
              description: "Sells an item to the camp market outside town shops.",
              decide: (words) => words.length === 2 && words[1] === "wrench" ? "take" : "pass",
              run: () => {
                op({ op: "apply", do: { op: "take_item", item: "cf-rules:monkey_wrench", count: "1" } });
                op({ op: "apply", do: { op: "give_currency", currency: "cf-rules:gold", amount: "3" } });
                say("camp-sold-wrench");
              },
            });

            extendCommand("buy", {
              owner: "shop",
              decide: () => "pass",
              run: () => { say("should-not-run-buy"); },
            });

            extendCommand("sell", {
              owner: "shop",
              decide: () => "pass",
              run: () => { say("should-not-run-sell"); },
            });
            """);

        // Compare passing town-shop `buy 1` and `sell 1` against a baseline with zero extensions (output, gold, turn count, RNG).
        WriteBase(scratch, "camp-buy-base", "");

        (RuleSet _, CampaignRunner extRunner) = StartValidated(scratch, "camp-buy");
        (RuleSet baseRules, CampaignRunner baseRunner) = StartValidated(scratch, "camp-buy-base");

        // Outside shop: `buy wrench` and `sell wrench` hit the camp market forms.
        List<PlayFact> campBuyFacts = extRunner.Execute("buy wrench", DeterministicRandom.Shared);
        Assert.Contains(campBuyFacts.OfType<ScriptSaidFact>(), f => f.Text == "camp-bought-wrench");
        decimal goldBeforeCampSell = extRunner.State.Party[0].Balances["gold"];
        List<PlayFact> campSellFacts = extRunner.Execute("sell wrench", DeterministicRandom.Shared);
        Assert.Contains(campSellFacts.OfType<ScriptSaidFact>(), f => f.Text == "camp-sold-wrench");
        Assert.Equal(goldBeforeCampSell + 3m, extRunner.State.Party[0].Balances["gold"]);

        // Fresh extended runner vs baseline runner inside town shop: `buy 1` and `sell 1` pass through identically (facts, gold, turns, and RNG draw counts).
        (RuleSet extShopRules, CampaignRunner extShopRunner) = StartValidated(scratch, "camp-buy");
        extShopRunner.RunEvent(extShopRules.Find(DefinitionTypes.Event, "camp-buy:town_shop", out _)!, DeterministicRandom.Shared);
        baseRunner.RunEvent(baseRules.Find(DefinitionTypes.Event, "camp-buy-base:town_shop", out _)!, DeterministicRandom.Shared);

        CountingRandom extRng = new(DeterministicRandom.Shared);
        CountingRandom baseRng = new(DeterministicRandom.Shared);

        long extTurnsBeforeBuy = extShopRunner.State.ElapsedTurns;
        long baseTurnsBeforeBuy = baseRunner.State.ElapsedTurns;
        List<PlayFact> extBuy = extShopRunner.Execute("buy 1", extRng);
        List<PlayFact> baseBuy = baseRunner.Execute("buy 1", baseRng);

        Assert.Equal(baseBuy.Select(f => f.Describe()).ToList(), extBuy.Select(f => f.Describe()).ToList());
        Assert.Equal(baseRunner.State.ElapsedTurns - baseTurnsBeforeBuy, extShopRunner.State.ElapsedTurns - extTurnsBeforeBuy);
        Assert.Equal(baseRunner.State.Party[0].Balances["gold"], extShopRunner.State.Party[0].Balances["gold"]);
        Assert.Equal(baseRng.RollCalls, extRng.RollCalls);
        Assert.Equal(baseRng.ScopedCalls, extRng.ScopedCalls);
        Assert.DoesNotContain(extBuy.OfType<ScriptSaidFact>(), f => f.Text == "should-not-run-buy");

        long extTurnsBeforeSell = extShopRunner.State.ElapsedTurns;
        long baseTurnsBeforeSell = baseRunner.State.ElapsedTurns;
        List<PlayFact> extSell = extShopRunner.Execute("sell 1", extRng);
        List<PlayFact> baseSell = baseRunner.Execute("sell 1", baseRng);

        Assert.Equal(baseSell.Select(f => f.Describe()).ToList(), extSell.Select(f => f.Describe()).ToList());
        Assert.Equal(baseRunner.State.ElapsedTurns - baseTurnsBeforeSell, extShopRunner.State.ElapsedTurns - extTurnsBeforeSell);
        Assert.Equal(baseRunner.State.Party[0].Balances["gold"], extShopRunner.State.Party[0].Balances["gold"]);
        Assert.Equal(baseRng.RollCalls, extRng.RollCalls);
        Assert.Equal(baseRng.ScopedCalls, extRng.ScopedCalls);
        Assert.DoesNotContain(extSell.OfType<ScriptSaidFact>(), f => f.Text == "should-not-run-sell");
    }

    [Fact]
    public void Proof3_SharedVerb_owner_selection_and_CommandGate_isolation_cover_identify_and_pass()
    {
        using TempModules scratch = new();
        WriteBase(scratch, "owner-iso", """
            extendCommand("identify", {
              owner: "equipment",
              decide: () => "take",
              run: (_words, _state, owner) => { say(`id-owner:${owner}`); },
            });
            extendCommand("identify", {
              owner: "shop",
              decide: () => "take",
              run: (_words, _state, owner) => { say(`id-owner:${owner}`); },
            });
            extendCommand("pass", {
              owner: "clock",
              decide: () => "take",
              run: (_words, _state, owner) => { say(`pass-owner:${owner}`); },
            });
            extendCommand("pass", {
              owner: "tactics",
              decide: () => "take",
              run: (_words, _state, owner) => { say(`pass-owner:${owner}`); },
            });

            // Field-only form (no gate) vs shop-gated form on shared verb `identify`:
            addCommandForm("identify", {
              syntax: "identify bag",
              description: "Field-only bag inspection form.",
              decide: (words) => words.length === 2 && words[1] === "bag" ? "take" : "pass",
              run: (_words, _state, gate) => { say(`field-form:${gate ?? "none"}`); },
            });
            addCommandForm("identify", {
              gate: "shop",
              syntax: "identify all",
              description: "Shop-only bulk identify form.",
              decide: (words) => words.length === 2 && words[1] === "all" ? "take" : "pass",
              run: (_words, _state, gate) => { say(`shop-form:${gate ?? "none"}`); },
            });
            addCommandForm("equip", {
              syntax: "equip <item>",
              description: "Field-only equip shortcut.",
              decide: (words) => words.length === 2 ? "take" : "pass",
              run: () => { say("equip-form-ran"); },
            });
            """);

        (RuleSet rules, CampaignRunner runner) = StartValidated(scratch, "owner-iso");

        // 1. Field identify -> equipment owner; field-only `identify bag` works; shop-only `identify all` does NOT run.
        Assert.Contains(runner.Execute("identify Hero", DeterministicRandom.Shared).OfType<ScriptSaidFact>(), f => f.Text == "id-owner:equipment");
        Assert.Contains(runner.Execute("identify bag", DeterministicRandom.Shared).OfType<ScriptSaidFact>(), f => f.Text == "field-form:none");
        Assert.DoesNotContain(runner.Execute("identify all", DeterministicRandom.Shared).OfType<ScriptSaidFact>(), f => f.Text.StartsWith("shop-form:", StringComparison.Ordinal));

        // 2. Exploration pass -> clock owner.
        Assert.Contains(runner.Execute("pass", DeterministicRandom.Shared).OfType<ScriptSaidFact>(), f => f.Text == "pass-owner:clock");

        // 3. Inside open shop gate:
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "owner-iso:town_shop", out _)!, DeterministicRandom.Shared);
        // - `identify 1` routes to `shop` owner (not `equipment`).
        Assert.Contains(runner.Execute("identify 1", DeterministicRandom.Shared).OfType<ScriptSaidFact>(), f => f.Text == "id-owner:shop");
        // - `identify bag` (field-only form) must NOT hijack inside shop even though shop gate admits `identify`!
        List<PlayFact> shopBagFacts = runner.Execute("identify bag", DeterministicRandom.Shared);
        Assert.DoesNotContain(shopBagFacts.OfType<ScriptSaidFact>(), f => f.Text.StartsWith("field-form:", StringComparison.Ordinal));
        // - `identify all` (gate: "shop") DOES run inside the shop gate!
        Assert.Contains(runner.Execute("identify all", DeterministicRandom.Shared).OfType<ScriptSaidFact>(), f => f.Text == "shop-form:shop");
        // - `equip monkey_wrench` is blocked by the shop CommandGate before `addCommandForm("equip", ...)` runs!
        List<PlayFact> gatedEquip = runner.Execute("equip monkey_wrench", DeterministicRandom.Shared);
        Assert.DoesNotContain(gatedEquip.OfType<ScriptSaidFact>(), f => f.Text == "equip-form-ran");
        Assert.Contains(gatedEquip.OfType<RefusedFact>(), r => r.Reason.Contains("leave the shop", StringComparison.OrdinalIgnoreCase));
        runner.Execute("leave", DeterministicRandom.Shared);

        // 4. Inside tactical arena: `pass` routes to `tactics` owner (not `clock`).
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "owner-iso:go_arena", out _)!, DeterministicRandom.Shared);
        Assert.Contains(runner.Execute("pass", DeterministicRandom.Shared).OfType<ScriptSaidFact>(), f => f.Text == "pass-owner:tactics");
    }

    [Fact]
    public void Proof4_Protected_meta_and_modal_verbs_reject_extendCommand_and_addCommandForm()
    {
        string[] protectedVerbs = ["help", "save", "load", "quit", "choose", "answer", "cancel", "verbose", "ui-drop"];
        foreach (string verb in protectedVerbs)
        {
            Assert.DoesNotContain(verb, BuiltIn.ExtensibleVerbs);
        }

        // Verify load-time ScriptSet diagnostics refuse both extendCommand and addCommandForm on protected verbs (e.g. choose, help).
        using TempModules scratch = new();
        WriteBase(scratch, "bad-ext", """
            // @ts-expect-error protected modal verb
            extendCommand("choose", { decide: () => "pass", run: () => {} });
            // @ts-expect-error protected host verb
            addCommandForm("help", { syntax: "help custom", description: "bad", decide: () => "pass", run: () => {} });
            """);

        string campDir = Path.Combine(scratch.Root, "bad-ext");
        (int code, string outText) = RunCli(scratch, "module", "validate", campDir);
        Assert.NotEqual(TalesCli.Ok, code);
        Assert.Contains("script.command-not-extensible", outText);
    }

    [Fact]
    public void Review_R11984_1_DirectCommandForms_skills_and_spells_reach_addCommandForm_and_preserve_refusal_on_pass()
    {
        using TempModules scratch = new();
        WriteBase(scratch, "direct-forms", """
            addCommandForm("skills", {
              syntax: "skills summary",
              description: "Prints a concise module skill summary.",
              decide: (words) => words.length === 2 && words[1] === "summary" ? "take" : "pass",
              run: () => { say("skills-summary-ran"); },
            });

            addCommandForm("spells", {
              syntax: "spells catalog",
              description: "Prints the module spell catalog.",
              decide: (words) => words.length === 2 && words[1] === "catalog" ? "take" : "pass",
              run: () => { say("spells-catalog-ran"); },
            });
            """);

        (_, CampaignRunner runner) = StartValidated(scratch, "direct-forms");

        // Built-in `skills` and `spells` still work cleanly.
        Assert.DoesNotContain(runner.Execute("skills", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.DoesNotContain(runner.Execute("spells", DeterministicRandom.Shared), f => f is RefusedFact);

        // Added forms are reached instead of being swallowed by built-in usage refusals!
        Assert.Contains(runner.Execute("skills summary", DeterministicRandom.Shared).OfType<ScriptSaidFact>(), f => f.Text == "skills-summary-ran");
        Assert.Contains(runner.Execute("spells catalog", DeterministicRandom.Shared).OfType<ScriptSaidFact>(), f => f.Text == "spells-catalog-ran");

        // Passing on an unrecognized second word still falls through to a usage refusal.
        List<PlayFact> badSkills = runner.Execute("skills bogus", DeterministicRandom.Shared);
        Assert.Contains(badSkills.OfType<RefusedFact>(), r => r.Reason.Contains("skills", StringComparison.OrdinalIgnoreCase));
        List<PlayFact> badSpells = runner.Execute("spells bogus", DeterministicRandom.Shared);
        Assert.Contains(badSpells.OfType<RefusedFact>(), r => r.Reason.Contains("spells", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Review_R11984_2_AddedActForm_preserves_declared_campaign_action_precedence_and_takes_unmatched_shortcut()
    {
        using TempModules scratch = new();
        WriteBase(scratch, "act-prec", """
            addCommandForm("act", {
              syntax: "act <shortcut>",
              description: "Handles custom module act shortcuts when no built-in tactical or campaign action matches.",
              decide: (words) => words.length === 2 ? "take" : "pass",
              run: (words) => { say(`module-act:${words[1]}`); },
            });
            """);

        // Add a declared campaign action `survey` to act-prec/campaign.json.
        string campPath = Path.Combine(scratch.Root, "act-prec", "campaign.json");
        string campJson = File.ReadAllText(campPath).Replace(
            "\"start\": { \"area\": \"hall\", \"entry\": \"start\" }",
            "\"start\": { \"area\": \"hall\", \"entry\": \"start\" }, \"actions\": [{ \"id\": \"survey\", \"label\": \"Survey\", \"event\": \"survey_evt\" }]");
        int lastBracket = campJson.LastIndexOf(']');
        campJson = campJson[..lastBracket] + """
              ,
              { "type": "event", "id": "survey_evt", "kind": "text", "text": "You survey the hall carefully." }
            ]
            """;
        File.WriteAllText(campPath, campJson);

        (_, CampaignRunner runner) = StartValidated(scratch, "act-prec");

        // Declared campaign action `act survey` runs built-in precedence (does NOT get hijacked by addCommandForm!).
        List<PlayFact> surveyFacts = runner.Execute("act survey", DeterministicRandom.Shared);
        Assert.Contains(surveyFacts.OfType<TextFact>(), f => f.Text.Contains("You survey the hall carefully.", StringComparison.Ordinal));
        Assert.DoesNotContain(surveyFacts.OfType<ScriptSaidFact>(), f => f.Text == "module-act:survey");

        // Unmatched shortcut `act quick` DOES route to addCommandForm("act", ...).
        List<PlayFact> quickFacts = runner.Execute("act quick", DeterministicRandom.Shared);
        Assert.Contains(quickFacts.OfType<ScriptSaidFact>(), f => f.Text == "module-act:quick");
    }

    [Fact]
    public void Review_R11984_3_Ownerless_extendCommand_on_multi_owner_verbs_fails_validate_and_load_with_actionable_diagnostic()
    {
        using TempModules scratch = new();
        WriteBase(scratch, "ambig-owner", """
            extendCommand("identify", {
              decide: () => "take",
              run: () => { say("hijacked-identify"); },
            });
            extendCommand("pass", {
              decide: () => "take",
              run: () => { say("hijacked-pass"); },
            });
            """);

        // 1. `tales module validate` rejects ownerless multi-owner extendCommand at TS compile time.
        string campDir = Path.Combine(scratch.Root, "ambig-owner");
        (int valCode, string valOut) = RunCli(scratch, "module", "validate", campDir);
        Assert.NotEqual(TalesCli.Ok, valCode);
        Assert.Contains("owner", valOut, StringComparison.OrdinalIgnoreCase);

        // 2. Runtime `ScriptSet.Load` also rejects forged compiled JS missing `owner` on multi-owner verbs with an actionable diagnostic naming valid owners.
        scratch.Write("ambig-owner/scripts/forms.ts", """
            extendCommand("identify", {
              owner: "equipment",
              decide: () => "pass",
              run: () => {},
            });
            """);
        (int okCode, string okOut) = RunCli(scratch, "module", "validate", campDir);
        Assert.True(okCode == TalesCli.Ok, okOut);

        File.WriteAllText(Path.Combine(campDir, "scripts", "out", "forms.js"), """
            extendCommand("identify", { decide: function () { return "take"; }, run: function () {} });
            extendCommand("pass", { decide: function () { return "take"; }, run: function () {} });
            """);
        ModuleSet forged = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Contains(forged.Diagnostics, d => d.Rule == "script.command-extend-owner-required" && d.Message.Contains("equipment", StringComparison.Ordinal) && d.Message.Contains("shop", StringComparison.Ordinal));
        Assert.Contains(forged.Diagnostics, d => d.Rule == "script.command-extend-owner-required" && d.Message.Contains("clock", StringComparison.Ordinal) && d.Message.Contains("tactics", StringComparison.Ordinal));
    }

    [Fact]
    public void Review_R11984_5_AddedTalkForm_preserves_grid_conversation_precedence_and_takes_unmatched_shortcut()
    {
        using TempModules scratch = new();
        WriteBase(scratch, "talk-prec", """
            addCommandForm("talk", {
              syntax: "talk <shortcut>",
              description: "Handles custom module talk shortcuts when no grid actor matches.",
              decide: (words) => words.length === 2 ? "take" : "pass",
              run: (words) => { say(`module-talk:${words[1]}`); },
            });
            """);

        // Add a grid actor `maren` adjacent to start (1, 1) with a greeting event.
        string campPath = Path.Combine(scratch.Root, "talk-prec", "campaign.json");
        var campArr = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(campPath))!.AsArray();
        campArr.Add(System.Text.Json.Nodes.JsonNode.Parse("""
            { "type": "event", "id": "maren_chat", "kind": "text", "text": "Healer Maren greets you warmly." }
            """)!);
        var hallObj = campArr.Select(n => n!.AsObject()).Single(o => o["id"]?.GetValue<string>() == "hall");
        hallObj["actors"] = System.Text.Json.Nodes.JsonNode.Parse("""
            [
              { "id": "maren", "name": "Healer Maren", "at": [1, 0], "sprite": "cf-art:hero_fig", "event": "maren_chat" }
            ]
            """)!;
        File.WriteAllText(campPath, campArr.ToJsonString());

        (_, CampaignRunner runner) = StartValidated(scratch, "talk-prec");

        // Built-in grid conversation `talk maren` runs Healer Maren's dialogue instead of being hijacked by addCommandForm("talk", ...)!
        List<PlayFact> marenFacts = runner.Execute("talk maren", DeterministicRandom.Shared);
        Assert.Contains(marenFacts.OfType<TextFact>(), f => f.Text.Contains("Healer Maren greets you warmly.", StringComparison.Ordinal));
        Assert.DoesNotContain(marenFacts.OfType<ScriptSaidFact>(), f => f.Text == "module-talk:maren");

        // Unmatched shortcut `talk radio` DOES route to addCommandForm("talk", ...).
        List<PlayFact> radioFacts = runner.Execute("talk radio", DeterministicRandom.Shared);
        Assert.Contains(radioFacts.OfType<ScriptSaidFact>(), f => f.Text == "module-talk:radio");
    }

    [Fact]
    public void Review_R11984_6_Skills_and_Spells_preserve_original_turn_cost()
    {
        using TempModules scratch = new();
        WriteBase(scratch, "turn-cost", """
            on("turn.after", () => { say("turn-after-fired"); });
            """);

        (_, CampaignRunner runner) = StartValidated(scratch, "turn-cost");

        long beforeSkills = runner.State.ElapsedTurns;
        List<PlayFact> skillsFacts = runner.Execute("skills", DeterministicRandom.Shared);
        Assert.Equal(beforeSkills + 1, runner.State.ElapsedTurns);
        Assert.Contains(skillsFacts.OfType<ScriptSaidFact>(), f => f.Text == "turn-after-fired");

        long beforeSpells = runner.State.ElapsedTurns;
        List<PlayFact> spellsFacts = runner.Execute("spells", DeterministicRandom.Shared);
        Assert.Equal(beforeSpells + 1, runner.State.ElapsedTurns);
        Assert.Contains(spellsFacts.OfType<ScriptSaidFact>(), f => f.Text == "turn-after-fired");
    }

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
}
