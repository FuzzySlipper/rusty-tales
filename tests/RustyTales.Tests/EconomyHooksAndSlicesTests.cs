using System.Text.Json.Nodes;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// End-to-end verification of economy/progression multiplier hooks, shop/rest lifecycle events,
/// and enriched <c>slice("party")</c> metadata (<c>classes</c>, <c>age</c>, <c>derived</c>, <c>skills</c>).
/// </summary>
public sealed class EconomyHooksAndSlicesTests
{
    [Fact]
    public void EconomyHooks_LifecycleEvents_AndEnrichedPartySlice_WorkEndToEnd()
    {
        using TempModules scratch = new();
        scratch.Module("econ-art", "assets");
        string rulesDir = scratch.Module("econ-rules", "ruleset");
        scratch.Write("econ-rules/module.json", """
            {
              "format": 1,
              "id": "econ-rules",
              "title": "Economy Hooks Ruleset",
              "kind": "ruleset",
              "version": "0.1.0",
              "provenance": "Original test fixture.",
              "requires": [],
              "scripts": {
                "files": ["scripts/economy_hooks.ts"],
                "state": {
                  "buy_mult": 0.8,
                  "sell_mult": 1.2,
                  "loot_mult": 1.5,
                  "xp_mult": 1.25,
                  "theft_caught_count": 0,
                  "theft_success_count": 0,
                  "last_theft_cost": 0,
                  "rest_count": 0,
                  "last_rest_hours": 0,
                  "last_rest_interrupted": false,
                  "last_class_id": "",
                  "last_derived_power": 0
                }
              }
            }
            """);

        scratch.Write("econ-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 99, "default": 14 },
              { "type": "derived", "id": "power_rating", "name": "Power Rating", "value": "self.might * 2 + self.level" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "econ", "sell_fraction": 0.5 },
              { "type": "item", "id": "blade", "name": "Steel Blade", "kind": "weapon", "cost": 100, "currency": "gold", "weight": 3 },
              { "type": "item", "id": "gem", "name": "Ruby", "kind": "misc", "cost": 100, "currency": "gold", "weight": 0.1 },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["might"], "method": "roll", "attribute_roll": "14" },
              { "type": "class", "id": "knight", "name": "Knight", "levels": [{ "xp": 0, "hp": "30" }, { "xp": 1000, "hp": "10" }] },
              { "type": "check", "id": "impossible_steal", "name": "Impossible Steal", "roll": "1d20", "target": "99", "succeeds": "at-least" },
              { "type": "resting", "id": "camp_hours", "unit": "hours", "restore": [{ "track": "hp", "amount": "1" }] },
              {
                "type": "loot-table",
                "id": "pouch",
                "name": "Coin Pouch",
                "currency": "gold",
                "amount": "40"
              }
            ]
            """);

        scratch.Write("econ-rules/scripts/economy_hooks.ts", """
            hook("shop.price_multiplier", (ctx, state) => {
              return ctx.action === "buy" ? state.buy_mult : state.sell_mult;
            });

            hook("shop.theft", (ctx) => {
              // Fall back to C# theft.check for blades; force success for gems.
              if (ctx.item === "econ-rules:gem") {
                return true;
              }
              return null;
            });

            on("shop.theft_resolved", (ctx, state) => {
              set("last_theft_cost", ctx.cost);
              if (ctx.succeeded) {
                set("theft_success_count", state.theft_success_count + 1);
              } else {
                set("theft_caught_count", state.theft_caught_count + 1);
              }
            });

            hook("loot.currency_multiplier", (_ctx, state) => {
              return state.loot_mult;
            });

            hook("progression.xp_multiplier", (_ctx, state) => {
              return state.xp_mult;
            });

            on("rest.completed", (ctx, state) => {
              set("rest_count", state.rest_count + 1);
              set("last_rest_hours", ctx.hours);
              set("last_rest_interrupted", ctx.interrupted);
            });

            command("inspect-party", () => {
              const members = slice("party") as Array<{
                class_id: string | null;
                derived: { power_rating: number };
                age: number;
                classes: Array<{ id: string; level: number }>;
              }>;
              const lead = members[0]!;
              set("last_class_id", lead.class_id ?? "");
              set("last_derived_power", lead.derived.power_rating);
              say(`class=${lead.class_id} power=${lead.derived.power_rating} age=${lead.age} clsCount=${lead.classes.length}`);
            });
            """);

        string campDir = scratch.Module("econ-camp", "campaign");
        scratch.Write("econ-camp/module.json", """
            {
              "format": 1,
              "id": "econ-camp",
              "title": "Economy Hooks Campaign",
              "kind": "campaign",
              "version": "0.1.0",
              "provenance": "Original test fixture.",
              "requires": [
                { "id": "econ-rules", "version": "^0.1.0" },
                { "id": "econ-art", "version": "^0.1.0" }
              ]
            }
            """);

        scratch.Write("econ-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "roland",
                "character": {
                  "name": "Roland",
                  "creation": "econ-rules:std",
                  "levels": [{ "class": "econ-rules:knight", "gain": 30 }],
                  "experience": 0,
                  "attributes": { "might": 14 },
                  "tracks": { "hp": { "current": 30, "max": 30 } },
                  "balances": { "gold": 0 },
                  "equipment": [],
                  "pack": [],
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "area",
                "id": "town",
                "name": "Market Square",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "event",
                "id": "bazaar",
                "kind": "shop",
                "text": "Welcome to the Bazaar.",
                "items": [
                  { "item": "econ-rules:blade" },
                  { "item": "econ-rules:gem" }
                ],
                "theft": {
                  "check": "econ-rules:impossible_steal",
                  "close_on_caught": false
                }
              },
              {
                "type": "event",
                "id": "chest",
                "kind": "treasure",
                "currency": "econ-rules:gold",
                "amount": "100",
                "loot_table": "econ-rules:pouch"
              },
              {
                "type": "event",
                "id": "quest_xp",
                "kind": "experience",
                "text": "Quest complete.",
                "amount": "200"
              },
              {
                "type": "event",
                "id": "inn_rest",
                "kind": "rest",
                "text": "You rest at the inn.",
                "tracks": ["econ-rules:hp"],
                "resting": "econ-rules:camp_hours",
                "periods": 8
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Economy Test",
                "start": { "area": "town", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["roland"]
              }
            ]
            """);

        // Validate + compile TS for ruleset and campaign via CLI.
        using StringWriter validateRulesOut = new();
        int rulesExit = TalesCli.Run(["module", "validate", rulesDir], validateRulesOut, scratch.Root);
        Assert.True(rulesExit == TalesCli.Ok, $"tales module validate rulesDir failed:\n{validateRulesOut}");

        using StringWriter validateCampOut = new();
        int campExit = TalesCli.Run(["module", "validate", campDir], validateCampOut, scratch.Root);
        Assert.True(campExit == TalesCli.Ok, $"tales module validate campDir failed:\n{validateCampOut}");

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // 1. Loot currency multiplier: treasure (100 * 1.5 = 150) + loot_table (40 * 1.5 = 60) => 210 gold.
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "econ-camp:chest", out _)!, DeterministicRandom.Shared);
        Assert.Equal(210m, runner.State.Party[0].Balances["gold"]);

        // 2. Shop price multiplier: buy Steel Blade (base 100 * 0.8 = 80), leaving 130 gold.
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "econ-camp:bazaar", out _)!, DeterministicRandom.Shared);
        runner.Execute("buy 1", DeterministicRandom.Shared);
        Assert.Equal(130m, runner.State.Party[0].Balances["gold"]);

        // Sell Steel Blade (base 100 * sell_fraction 0.5 = 50; * sell_mult 1.2 = 60), bringing gold to 190.
        runner.Execute("sell 1", DeterministicRandom.Shared);
        Assert.Equal(190m, runner.State.Party[0].Balances["gold"]);

        // 3. Shop theft fallback (item 1 blade -> hook returns null -> impossible_steal fails -> shop.theft_resolved caught)
        //    and forced success (item 2 gem -> hook returns true -> shop.theft_resolved succeeded).
        runner.Execute("steal 1", DeterministicRandom.Shared);
        runner.Execute("steal 2", DeterministicRandom.Shared);
        runner.Execute("leave", DeterministicRandom.Shared);

        // 4. XP multiplier: 200 * 1.25 = 250 XP.
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "econ-camp:quest_xp", out _)!, DeterministicRandom.Shared);
        Assert.Equal(250m, runner.State.Party[0].Experience);

        // 5. Rest completed event: 8 hours, not interrupted.
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "econ-camp:inn_rest", out _)!, DeterministicRandom.Shared);

        // 6. Enriched party slice (class_id, derived.power_rating = 14*2 + 1 = 29, age, classes).
        List<PlayFact> inspectFacts = runner.Execute("inspect-party", DeterministicRandom.Shared);
        Assert.Contains(inspectFacts, f => f.Describe().Contains("class=econ-rules:knight power=29 age=0 clsCount=1", StringComparison.Ordinal));

        JsonObject scriptsSlice = rules.Domains.Slices
            .Single(s => s.Key == "scripts")
            .Project(new CampaignContext(runner, null, []))!
            .AsObject();
        JsonObject rulesState = scriptsSlice["econ-rules"]!.AsObject();
        Assert.Equal(1m, rulesState["theft_caught_count"]!.GetValue<decimal>());
        Assert.Equal(1m, rulesState["theft_success_count"]!.GetValue<decimal>());
        Assert.Equal(80m, rulesState["last_theft_cost"]!.GetValue<decimal>());
        Assert.Equal(1m, rulesState["rest_count"]!.GetValue<decimal>());
        Assert.Equal(8m, rulesState["last_rest_hours"]!.GetValue<decimal>());
        Assert.False(rulesState["last_rest_interrupted"]!.GetValue<bool>());
        Assert.Equal("econ-rules:knight", rulesState["last_class_id"]!.GetValue<string>());
        Assert.Equal(29m, rulesState["last_derived_power"]!.GetValue<decimal>());
    }
}
