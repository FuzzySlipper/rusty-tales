using System.Text.Json.Nodes;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Tests;

public sealed class ShopDynamicCommerceTests
{
    [Fact]
    public void DynamicShopStock_PayerSettlement_Negotiate_Pool_Give_Pilfer_AndTransientSessionReset()
    {
        using TempModules scratch = new();
        scratch.Manifest("sh-art", """
            { "format": 1, "id": "sh-art", "kind": "assets", "version": "1.0.0", "title": "SH Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "sh-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "sh-rules", "kind": "ruleset", "version": "1.0.0", "title": "SH Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "mage", "name": "Mage", "levels": [ { "xp": 0, "hp": "20" } ] },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [ { "xp": 0, "hp": "30" } ] },
              { "type": "item_state", "id": "provenance", "value_type": "text", "initial": "\"unknown\"" },
              { "type": "item", "id": "arrow", "name": "Arrow", "kind": "ammo", "cost": 2, "currency": "gp", "weight": 0.1, "stackable": true, "max_stack": 99 },
              { "type": "item", "id": "wand", "name": "Arcane Wand", "kind": "tool", "cost": 50, "currency": "gp", "weight": 1, "charges": 3, "rechargeable": true, "state": { "provenance": "\"unknown\"" } },
              { "type": "item", "id": "relic", "name": "Sun Relic", "kind": "treasure", "cost": 80, "currency": "gp", "weight": 1 },
              { "type": "item", "id": "trinket", "name": "Tin Trinket", "kind": "treasure", "cost": 20, "currency": "gp", "weight": 0.5 },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "mage": { "gp": "10" }, "fighter": { "gp": "10" } } }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "sh-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "sh-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "SH Camp",
              "provenance": "Test fixture",
              "requires": [ { "id": "sh-rules", "version": ">=1.0.0" }, { "id": "sh-art", "version": ">=1.0.0" } ],
              "scripts": { "files": ["scripts/commerce.ts"], "state": { "gifts_received": 0, "pilfer_rolls": 0 } }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "found_map", "value_type": "boolean", "initial": "false" },
              {
                "type": "event",
                "id": "bazaar",
                "kind": "shop",
                "text": "Default static greeting.",
                "items": []
              },
              {
                "type": "area",
                "id": "town",
                "name": "Market",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "npc",
                "id": "aria",
                "character": {
                  "id": "aria",
                  "name": "Aria",
                  "race": "sh-rules:human",
                  "creation": "sh-rules:standard",
                  "levels": [ { "class": "sh-rules:mage", "gain": 20 } ],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gp": 100 },
                  "equipment": [],
                  "pack": ["sh-rules:trinket", "sh-rules:trinket"],
                  "conditions": []
                }
              },
              {
                "type": "npc",
                "id": "borin",
                "character": {
                  "id": "borin",
                  "name": "Borin",
                  "race": "sh-rules:human",
                  "creation": "sh-rules:standard",
                  "levels": [ { "class": "sh-rules:fighter", "gain": 30 } ],
                  "experience": 0,
                  "attributes": { "str": 14 },
                  "tracks": { "hp": { "current": 30, "max": 30 } },
                  "balances": { "gp": 60 },
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "SH Camp",
                "start": { "area": "town", "entry": "start" },
                "inventory": { "shared": false, "spaces": 12 },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["aria", "borin"]
              }
            ]
            """);

        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "commerce.ts"), """
            command("open-shop", () => {
                op({ op: "run_event", event: "sh-camp:bazaar" });
            });

            command("unlock-map", () => {
                op({ op: "set_variable", variable: "sh-camp:found_map", value: true });
            });

            project("session", () => {
                const s = shop_session();
                if (!s) {
                    return "session=null";
                }
                return `session=cash:${s.cash}|markup:${s.markup}|sell:${s.sell_rate}|dyn:${s.dynamic_stock}|haggled:${String(s.data["haggled"] ?? "none")}`;
            });

            hook("shop.stock", (q) => {
                const stock: Record<string, unknown>[] = [
                    {
                        item: "sh-rules:arrow",
                        count: 20,
                        remaining: 2,
                        offer: "sh-camp:bazaar:arrows20",
                    },
                    {
                        item: "sh-rules:wand",
                        remaining: 1,
                        charges: 5,
                        state: { provenance: "guild" },
                        offer: "sh-camp:bazaar:guild_wand",
                    },
                ];
                if (read("vars.found_map") === true && q.is_daylight) {
                    stock.push({
                        item: "sh-rules:relic",
                        remaining: 1,
                        price: 75,
                        offer: "sh-camp:bazaar:sun_relic",
                    });
                }
                return JSON.stringify({
                    greeting: `Welcome at hour ${q.hour}!`,
                    cash: 45,
                    markup: 1.25,
                    sell_rate: 0.6,
                    stock,
                    data: { open_hour: q.hour },
                });
            });

            hook("shop.transaction", {
                when: (q) => q.shop === "sh-camp:bazaar"
                    && (q.action === "negotiate"
                        || q.action === "give"
                        || q.action === "pilfer"
                        || (q.action === "buy" && q.item === "sh-rules:wand")),
                run: (q, state) => {
                    if (q.action === "buy" && q.item === "sh-rules:wand") {
                        const m = party().find(p => p.id === q.member_id);
                        if (m && m.class_id === "sh-rules:fighter") {
                            return JSON.stringify({
                                allow: false,
                                reason: "Only mages may purchase guild wands.",
                            });
                        }
                        return JSON.stringify({ allow: true });
                    }

                    if (q.action === "negotiate") {
                        const r = roll(20);
                        return JSON.stringify({
                            allow: true,
                            markup: 0.75,
                            sell_rate: 0.75,
                            data: { haggled: true, roll: r },
                            message: `Merchant agrees to a discount (rolled ${r}).`,
                        });
                    }

                    if (q.action === "give") {
                        set("gifts_received", Number(state.gifts_received) + 1);
                        return JSON.stringify({
                            allow: true,
                            message: "The merchant accepts your trinket gratefully.",
                        });
                    }

                    const r = roll(10);
                    set("pilfer_rolls", Number(state.pilfer_rolls) + 1);
                    return JSON.stringify({
                        succeeded: r >= 1,
                        message: `${q.member_name} deftly lifts the item (rolled ${r}).`,
                    });
                },
            });
            """);

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        // Verify generated typings expose new shop hooks, queries, and ops:
        string dts = File.ReadAllText(Path.Combine(campDir, "scripts", "out", "tales.d.ts"));
        Assert.Contains("\"shop.stock\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"shop.transaction\"", dts, StringComparison.Ordinal);
        Assert.Contains("shop_session(", dts, StringComparison.Ordinal);
        Assert.Contains("set_shop_session", dts, StringComparison.Ordinal);
        Assert.Contains("shop_service", dts, StringComparison.Ordinal);

        // Verify `tales schema scripts` exposes the new hooks, queries, and ops:
        using (StringWriter schemaSw = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "scripts", "--json"], schemaSw, scratch.Root, TalesDomains.Default));
            string schemaOut = schemaSw.ToString();
            Assert.Contains("shop.stock", schemaOut, StringComparison.Ordinal);
            Assert.Contains("shop.transaction", schemaOut, StringComparison.Ordinal);
            Assert.Contains("shop_session", schemaOut, StringComparison.Ordinal);
            Assert.Contains("set_shop_session", schemaOut, StringComparison.Ordinal);
            Assert.Contains("shop_service", schemaOut, StringComparison.Ordinal);
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // 1. Open shop -> dynamic stock has 2 entries (20x Arrow at 2*20*1.25 = 50 gp; Guild Wand at 50*1.25 = 62.5 gp), transient cash = 45:
        runner.Execute("open-shop", DeterministicRandom.Shared);
        ShopFact? snap1 = runner.Shop.Snapshot();
        Assert.NotNull(snap1);
        Assert.StartsWith("Welcome at hour 9!", snap1!.Text);
        Assert.Equal(45m, snap1.MerchantCash);
        Assert.Equal(1.25m, snap1.Markup);
        Assert.Equal(0.6m, snap1.SellRate);
        Assert.Equal(2, snap1.Stock.Count);
        Assert.Equal(20, snap1.Stock[0].Count);
        Assert.Equal(2m, snap1.Stock[0].Remaining);
        Assert.Equal(50m, snap1.Stock[0].Price);
        Assert.Equal(5, snap1.Stock[1].Charges);

        // 2. Class eligibility gate refuses Fighter (Borin) buying Guild Wand; gold and stock unchanged:
        List<PlayFact> refusedBuy = runner.Execute("buy 2 1 Borin", DeterministicRandom.Shared);
        Assert.Contains(refusedBuy.OfType<RefusedFact>(), r => r.Reason.Contains("Only mages", StringComparison.Ordinal));
        Assert.Equal(60m, state.Party[1].Balances["gp"]);
        Assert.Equal(1m, runner.Shop.Snapshot()!.Stock[1].Remaining);

        // 3. Individual member purchase: Aria buys 1 bundle of 20 Arrows for 50 gp (Aria 100 -> 50, Borin stays 60), stowed into Aria's pack with count = 20:
        List<PlayFact> ariaBuy = runner.Execute("buy 1 1 Aria", DeterministicRandom.Shared);
        Assert.DoesNotContain(ariaBuy, f => f is RefusedFact);
        Assert.Equal(50m, state.Party[0].Balances["gp"]);
        Assert.Equal(60m, state.Party[1].Balances["gp"]);
        ItemCopy boughtArrows = Assert.Single(state.Party[0].Pack.Copies, c => c.Item.Id == "arrow");
        Assert.Equal(20, boughtArrows.Count);
        Assert.Equal(1m, runner.Shop.Snapshot()!.Stock[0].Remaining);

        // 4. Negotiate lowers transient markup (1.25 -> 0.75) and sell_rate (0.6 -> 0.75), immediately updating live prices:
        List<PlayFact> negFacts = runner.Execute("negotiate discount Aria", DeterministicRandom.Shared);
        Assert.Contains(negFacts.OfType<TextFact>(), t => t.Text.Contains("Merchant agrees to a discount", StringComparison.Ordinal));
        ShopFact snapAfterNeg = runner.Shop.Snapshot()!;
        Assert.Equal(0.75m, snapAfterNeg.Markup);
        Assert.Equal(0.75m, snapAfterNeg.SellRate);
        Assert.Equal(30m, snapAfterNeg.Stock[0].Price); // 2 * 20 * 0.75 = 30 gp!

        // 5. Party-pool purchase: `buy 1` buys remaining bundle for 30 gp from party pool:
        List<PlayFact> poolBuy = runner.Execute("buy 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(poolBuy, f => f is RefusedFact);
        Assert.Equal(80m, state.Party[0].Balances["gp"] + state.Party[1].Balances["gp"]); // 110 - 30 = 80
        Assert.Equal(0m, runner.Shop.Snapshot()!.Stock[0].Remaining);

        // 6. Pool currency onto Aria: Borin's gold moves onto Aria (Aria = 80, Borin = 0):
        List<PlayFact> poolFacts = runner.Execute("pool gp Aria", DeterministicRandom.Shared);
        Assert.DoesNotContain(poolFacts, f => f is RefusedFact);
        Assert.Equal(80m, state.Party[0].Balances["gp"]);
        Assert.Equal(0m, state.Party[1].Balances["gp"]);

        // 7. Sell carried Trinket (cost 20 * negotiated sell_rate 0.75 = 15 gp) to Aria:
        //    Aria 80 -> 95, transient merchant cash 45 -> 30, Trinket removed:
        int trinketNum = runner.Shop.Snapshot()!.Carried.First(c => c.Item.Id == "trinket").Number;
        List<PlayFact> sellFacts = runner.Execute($"sell {trinketNum} Aria", DeterministicRandom.Shared);
        Assert.DoesNotContain(sellFacts, f => f is RefusedFact);
        Assert.Equal(95m, state.Party[0].Balances["gp"]);
        Assert.Equal(0m, state.Party[1].Balances["gp"]);
        Assert.Equal(30m, runner.Shop.Snapshot()!.MerchantCash);

        // 8. Give second Trinket to merchant via open-shop `give`:
        int trinket2Num = runner.Shop.Snapshot()!.Carried.First(c => c.Item.Id == "trinket").Number;
        List<PlayFact> giveFacts = runner.Execute($"give {trinket2Num} Aria", DeterministicRandom.Shared);
        Assert.Contains(giveFacts.OfType<TextFact>(), t => t.Text.Contains("accepts your trinket", StringComparison.Ordinal));
        Assert.DoesNotContain(state.Party[0].Pack.Copies, c => c.Item.Id == "trinket");

        // 9. Pilfer Guild Wand via `pilfer 2 Aria`: stows dynamic copy with charges=5 & state.provenance="guild", remaining 1 -> 0:
        List<PlayFact> pilferFacts = runner.Execute("pilfer 2 Aria", DeterministicRandom.Shared);
        Assert.Contains(pilferFacts.OfType<ShopTheftFact>(), f => f.Succeeded);
        ItemCopy pilferedWand = Assert.Single(state.Party[0].Pack.Copies, c => c.Item.Id == "wand");
        Assert.Equal(5, pilferedWand.Charges);
        Assert.Equal("guild", pilferedWand.State["provenance"].Text);
        Assert.Equal(0m, runner.Shop.Snapshot()!.Stock[1].Remaining);

        // 10. Leave shop -> transient session disappears (cash/markup/data NOT persisted to NPC records);
        //     reopening under the same state deterministically rebuilds initial stock, cash=45, markup=1.25!
        runner.Execute("leave", DeterministicRandom.Shared);
        string closedOut = string.Join(" ", runner.Execute("view sh-camp:session", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("session=null", closedOut, StringComparison.Ordinal);

        runner.Execute("open-shop", DeterministicRandom.Shared);
        ShopFact reopened = runner.Shop.Snapshot()!;
        Assert.Equal(45m, reopened.MerchantCash);
        Assert.Equal(1.25m, reopened.Markup);
        Assert.Equal(0.6m, reopened.SellRate);
        Assert.Equal(2, reopened.Stock.Count);
        Assert.Equal(2m, reopened.Stock[0].Remaining);
        Assert.Equal(1m, reopened.Stock[1].Remaining);
        Assert.Equal(50m, reopened.Stock[0].Price);
        string reopenedSession = string.Join(" ", runner.Execute("view sh-camp:session", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("haggled:none", reopenedSession, StringComparison.Ordinal);

        // 11. Quest state change (`found_map = true`) -> leave & reopen deterministically adds Sun Relic at 75 gp:
        runner.Execute("leave", DeterministicRandom.Shared);
        runner.Execute("unlock-map", DeterministicRandom.Shared);
        runner.Execute("open-shop", DeterministicRandom.Shared);
        ShopFact withQuest = runner.Shop.Snapshot()!;
        Assert.Equal(3, withQuest.Stock.Count);
        Assert.Equal("sh-rules:relic", withQuest.Stock[2].Item.QualifiedId);
        Assert.Equal(75m, withQuest.Stock[2].Price);

        // Verify shop projection slice exposes count, merchantCash, markup, sellRate:
        JsonNode? slice = rules.Domains.Slices.Single(s => s.Key == "shop").Project(new CampaignContext(runner, null, []));
        Assert.NotNull(slice);
        Assert.Equal(45m, slice!["merchantCash"]!.GetValue<decimal>());
        Assert.Equal(1.25m, slice["markup"]!.GetValue<decimal>());
        Assert.Equal(20, slice["stock"]![0]!["count"]!.GetValue<int>());
    }

    [Fact]
    public void BatchTotalPrice_RefusesInsufficientStockAndPackSpace_WithoutCharging()
    {
        using TempModules scratch = new();
        scratch.Manifest("bt-art", """
            { "format": 1, "id": "bt-art", "kind": "assets", "version": "1.0.0", "title": "BT Art", "requires": [], "provenance": "Test fixture" }
            """);
        string rulesDir = Path.Combine(scratch.Root, "bt-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "bt-rules", "kind": "ruleset", "version": "1.0.0", "title": "BT Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [ { "xp": 0, "hp": "20" } ] },
              { "type": "item", "id": "gem", "name": "Gem", "kind": "treasure", "cost": 15, "currency": "gp", "weight": 1 },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "fighter": { "gp": "100" } } }
            ]
            """);
        string campDir = Path.Combine(scratch.Root, "bt-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1, "id": "bt-camp", "kind": "campaign", "version": "1.0.0", "title": "BT Camp", "provenance": "Test fixture",
              "requires": [ { "id": "bt-rules", "version": ">=1.0.0" }, { "id": "bt-art", "version": ">=1.0.0" } ],
              "scripts": { "files": ["scripts/batch.ts"], "state": {} }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "gem_stock", "value_type": "number", "initial": "1" },
              { "type": "event", "id": "dyn_shop", "kind": "shop", "text": "Dynamic.", "items": [] },
              { "type": "event", "id": "auth_shop", "kind": "shop", "text": "Authored.", "items": [ { "item": "bt-rules:gem", "stock": "gem_stock" } ] },
              { "type": "area", "id": "town", "name": "Town", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              {
                "type": "npc", "id": "aria",
                "character": {
                  "id": "aria", "name": "Aria", "race": "bt-rules:human", "creation": "bt-rules:standard",
                  "levels": [ { "class": "bt-rules:fighter", "gain": 20 } ], "experience": 0,
                  "attributes": { "str": 10 }, "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gp": 100 }, "equipment": [], "pack": [], "conditions": []
                }
              },
              {
                "type": "campaign", "id": "main", "name": "BT",
                "start": { "area": "town", "entry": "start" },
                "inventory": { "shared": false, "columns": 2, "spaces": 2 },
                "party": { "min": 1, "max": 4 }, "starting_party": ["aria"]
              }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "batch.ts"), """
            command("open-dyn", () => { op({ op: "run_event", event: "bt-camp:dyn_shop" }); });
            command("open-auth", () => { op({ op: "run_event", event: "bt-camp:auth_shop" }); });
            hook("shop.stock", (q) => {
                if (q.shop !== "bt-camp:dyn_shop") {
                    return null;
                }
                return JSON.stringify({
                    cash: 50,
                    stock: [
                        { item: "bt-rules:gem", remaining: 1, offer: "dyn:one" },
                        { item: "bt-rules:gem", remaining: 5, offer: "dyn:many" },
                    ],
                });
            });
            hook("shop.transaction", {
                when: (q) => q.action === "buy",
                run: () => JSON.stringify({ total_price: 30, merchant_cash: 80 }),
            });
            """);
        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Dynamic shop: insufficient stock (remaining 1, requested 3) -> refused, 0 spent, 0 stowed, cash unchanged!
        runner.Execute("open-dyn", DeterministicRandom.Shared);
        List<PlayFact> dynShortStock = runner.Execute("buy 1 3 Aria", DeterministicRandom.Shared);
        Assert.Contains(dynShortStock, f => f is RefusedFact);
        Assert.Equal(100m, state.Party[0].Balances["gp"]);
        Assert.Empty(state.Party[0].Pack.Copies);
        Assert.Equal(1m, runner.Shop.Snapshot()!.Stock[0].Remaining);
        Assert.Equal(50m, runner.Shop.Snapshot()!.MerchantCash);

        // Dynamic shop: insufficient pack space (2 spaces, requested 3) -> refused, 0 spent, 0 stowed, stock & cash unchanged!
        List<PlayFact> dynShortPack = runner.Execute("buy 2 3 Aria", DeterministicRandom.Shared);
        Assert.Contains(dynShortPack, f => f is RefusedFact);
        Assert.Equal(100m, state.Party[0].Balances["gp"]);
        Assert.Empty(state.Party[0].Pack.Copies);
        Assert.Equal(5m, runner.Shop.Snapshot()!.Stock[1].Remaining);
        Assert.Equal(50m, runner.Shop.Snapshot()!.MerchantCash);

        // Dynamic shop: valid batch of 2 (fits in 2 spaces, 5 in stock) -> charges 30 once, delivers 2, updates merchant_cash to 80!
        List<PlayFact> dynOk = runner.Execute("buy 2 2 Aria", DeterministicRandom.Shared);
        Assert.DoesNotContain(dynOk, f => f is RefusedFact);
        Assert.Equal(70m, state.Party[0].Balances["gp"]);
        Assert.Equal(2, state.Party[0].Pack.Count);
        Assert.Equal(3m, runner.Shop.Snapshot()!.Stock[1].Remaining);
        Assert.Equal(80m, runner.Shop.Snapshot()!.MerchantCash);
        runner.Execute("leave", DeterministicRandom.Shared);

        // Authored shop: insufficient stock (gem_stock=1, requested 3) -> refused, 0 spent, stock unchanged!
        state.Party[0].Pack.Clear();
        runner.Execute("open-auth", DeterministicRandom.Shared);
        List<PlayFact> authShortStock = runner.Execute("buy 1 3 Aria", DeterministicRandom.Shared);
        Assert.Contains(authShortStock, f => f is RefusedFact);
        Assert.Equal(70m, state.Party[0].Balances["gp"]);
        Assert.Empty(state.Party[0].Pack.Copies);
        Assert.Equal(1m, state.Variables["gem_stock"].Number);
    }

    [Fact]
    public void RejectedTransactions_DoNotCommitMerchantUpdates_AndPilferChecksStockBeforeHook()
    {
        using TempModules scratch = new();
        scratch.Manifest("rj-art", """
            { "format": 1, "id": "rj-art", "kind": "assets", "version": "1.0.0", "title": "RJ Art", "requires": [], "provenance": "Test fixture" }
            """);
        string rulesDir = Path.Combine(scratch.Root, "rj-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "rj-rules", "kind": "ruleset", "version": "1.0.0", "title": "RJ Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [ { "xp": 0, "hp": "20" } ] },
              { "type": "item", "id": "gem", "name": "Gem", "kind": "treasure", "cost": 100, "currency": "gp", "weight": 1 },
              { "type": "item", "id": "trinket", "name": "Trinket", "kind": "treasure", "cost": 120, "currency": "gp", "weight": 1 },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "fighter": { "gp": "5" } } }
            ]
            """);
        string campDir = Path.Combine(scratch.Root, "rj-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1, "id": "rj-camp", "kind": "campaign", "version": "1.0.0", "title": "RJ Camp", "provenance": "Test fixture",
              "requires": [ { "id": "rj-rules", "version": ">=1.0.0" }, { "id": "rj-art", "version": ">=1.0.0" } ],
              "scripts": { "files": ["scripts/rj.ts"], "state": { "pilfer_runs": 0 } }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "event", "id": "shop", "kind": "shop", "text": "Shop.", "items": [] },
              { "type": "area", "id": "town", "name": "Town", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              {
                "type": "npc", "id": "aria",
                "character": {
                  "id": "aria", "name": "Aria", "race": "rj-rules:human", "creation": "rj-rules:standard",
                  "levels": [ { "class": "rj-rules:fighter", "gain": 20 } ], "experience": 0,
                  "attributes": { "str": 10 }, "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gp": 5 }, "equipment": [], "pack": ["rj-rules:trinket"], "conditions": []
                }
              },
              {
                "type": "campaign", "id": "main", "name": "RJ",
                "start": { "area": "town", "entry": "start" },
                "inventory": { "shared": false, "columns": 1, "spaces": 1 },
                "party": { "min": 1, "max": 4 }, "starting_party": ["aria"]
              }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "rj.ts"), """
            command("open-shop", () => { op({ op: "run_event", event: "rj-camp:shop" }); });
            project("pilfer_runs", (state) => `runs=${state.pilfer_runs}`);
            hook("shop.stock", () => JSON.stringify({
                cash: 40,
                stock: [
                    { item: "rj-rules:gem", remaining: 1, offer: "rj:gem" },
                    { item: "rj-rules:gem", remaining: 0, offer: "rj:soldout" },
                ],
            }));
            hook("shop.transaction", {
                when: (q) => q.action === "buy" || q.action === "pilfer",
                run: (q, state) => {
                    if (q.action === "buy") {
                        return JSON.stringify({ merchant_cash: 140 });
                    }
                    set("pilfer_runs", Number(state.pilfer_runs) + 1);
                    const r = roll(10);
                    return JSON.stringify({ succeeded: r >= 1, message: "Stole!" });
                },
            });
            """);
        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("open-shop", DeterministicRandom.Shared);

        // Full pack buy -> refused, merchant_cash stays 40 (NOT 140)!
        Assert.Contains(runner.Execute("buy 1 1 Aria", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal(40m, runner.Shop.Snapshot()!.MerchantCash);

        // Empty pack, still insufficient funds (5 < 100) -> refused, merchant_cash still 40!
        state.Party[0].Pack.Clear();
        Assert.Contains(runner.Execute("buy 1 1 Aria", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal(40m, runner.Shop.Snapshot()!.MerchantCash);

        // Attempting to pilfer a sold-out row refuses BEFORE running the two-phase pilfer hook!
        Assert.Contains(runner.Execute("pilfer 2 Aria", DeterministicRandom.Shared), f => f is RefusedFact);
        string runs = string.Join(" ", runner.Execute("view rj-camp:pilfer_runs", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("runs=0", runs, StringComparison.Ordinal);
    }

    [Fact]
    public void StandaloneShop_HasEmptySpeakerContext_WhileSpeakerInteractionShopBindsSpeaker()
    {
        using TempModules scratch = new();
        string spArtDir = Path.Combine(scratch.Root, "sp-art");
        Directory.CreateDirectory(spArtDir);
        File.WriteAllText(Path.Combine(spArtDir, "module.json"), """
            { "format": 1, "id": "sp-art", "kind": "assets", "version": "1.0.0", "title": "SP Art", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllBytes(Path.Combine(spArtDir, "broker.png"), Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
        File.WriteAllText(Path.Combine(spArtDir, "assets.json"), """
            [
              { "type": "asset", "id": "broker_fig", "media": "sheet", "file": "broker.png", "frame_size": [1, 1], "faces": "right", "height": 0.9 }
            ]
            """);
        string rulesDir = Path.Combine(scratch.Root, "sp-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "sp-rules", "kind": "ruleset", "version": "1.0.0", "title": "SP Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [ { "xp": 0, "hp": "20" } ] },
              { "type": "item", "id": "gem", "name": "Gem", "kind": "treasure", "cost": 10, "currency": "gp", "weight": 1 },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "fighter": { "gp": "50" } } }
            ]
            """);
        string campDir = Path.Combine(scratch.Root, "sp-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1, "id": "sp-camp", "kind": "campaign", "version": "1.0.0", "title": "SP Camp", "provenance": "Test fixture",
              "requires": [ { "id": "sp-rules", "version": ">=1.0.0" }, { "id": "sp-art", "version": ">=1.0.0" } ],
              "scripts": { "files": ["scripts/sp.ts"], "state": {} }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "event", "id": "bazaar", "kind": "shop", "text": "Bazaar.", "items": [ { "item": "sp-rules:gem" } ] },
              {
                "type": "event", "id": "broker_talk", "kind": "ask",
                "speaker": "Broker", "text": "Greetings.",
                "topics": [
                  { "keywords": ["trade"], "text": "Look at my wares.", "next": "bazaar" }
                ]
              },
              {
                "type": "area", "id": "town", "name": "Town",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "npc", "id": "aria",
                "character": {
                  "id": "aria", "name": "Aria", "race": "sp-rules:human", "creation": "sp-rules:standard",
                  "levels": [ { "class": "sp-rules:fighter", "gain": 20 } ], "experience": 0,
                  "attributes": { "str": 10 }, "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gp": 50 }, "equipment": [], "pack": [], "conditions": []
                }
              },
              {
                "type": "campaign", "id": "main", "name": "SP",
                "start": { "area": "town", "entry": "start" },
                "inventory": { "shared": false, "spaces": 12 },
                "party": { "min": 1, "max": 4 }, "starting_party": ["aria"],
                "roaming_parties": [
                  {
                    "id": "guild_broker",
                    "name": "Guild Broker",
                    "sprite": "sp-art:broker_fig",
                    "faction": "merchants",
                    "attitude": 3,
                    "hostile": false,
                    "event": "broker_talk",
                    "route": [ { "area": "town", "at": [1, 0], "wait": 99 } ]
                  }
                ]
              }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "sp.ts"), """
            command("open-standalone", () => { op({ op: "run_event", event: "sp-camp:bazaar" }); });
            project("who", () => {
                const s = shop_session();
                return s ? `speaker=${s.speaker_id}|faction=${s.speaker_faction}|att=${s.attitude}` : "none";
            });
            hook("shop.stock", (q) => JSON.stringify({
                greeting: `StockFor:${q.speaker_id || "standalone"}:${q.speaker_faction || "none"}`,
            }));
            """);
        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Talk to Guild Broker -> broker_talk opens -> ask trade -> opens bazaar bound to guild_broker / merchants / attitude 3!
        runner.Execute("talk guild", DeterministicRandom.Shared);
        runner.Execute("ask trade", DeterministicRandom.Shared);
        Assert.StartsWith("StockFor:guild_broker:merchants", runner.Shop.Snapshot()!.Text);
        string bound = string.Join(" ", runner.Execute("view sp-camp:who", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("speaker=guild_broker|faction=merchants|att=3", bound, StringComparison.Ordinal);

        // Leave shop, then leave conversation -> open standalone shop -> MUST have empty speaker/faction/attitude!
        runner.Execute("leave", DeterministicRandom.Shared);
        runner.Execute("bye", DeterministicRandom.Shared);
        runner.Execute("open-standalone", DeterministicRandom.Shared);
        Assert.StartsWith("StockFor:standalone:none", runner.Shop.Snapshot()!.Text);
        string standalone = string.Join(" ", runner.Execute("view sp-camp:who", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("speaker=|faction=|att=0", standalone, StringComparison.Ordinal);
    }

    [Fact]
    public void AuthoredTheft_WithFullThiefPack_PreservesPartyWidePlacement()
    {
        using TempModules scratch = new();
        scratch.Manifest("th-art", """
            { "format": 1, "id": "th-art", "kind": "assets", "version": "1.0.0", "title": "TH Art", "requires": [], "provenance": "Test fixture" }
            """);
        string rulesDir = Path.Combine(scratch.Root, "th-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "th-rules", "kind": "ruleset", "version": "1.0.0", "title": "TH Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "dex", "name": "Dexterity", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "rogue", "name": "Rogue", "levels": [ { "xp": 0, "hp": "20" } ] },
              { "type": "check", "id": "always_steal", "name": "Steal", "roll": "20", "target": "1", "succeeds": "at-least" },
              { "type": "item", "id": "gem", "name": "Gem", "kind": "treasure", "cost": 10, "currency": "gp", "weight": 1 },
              { "type": "item", "id": "rock", "name": "Rock", "kind": "treasure", "cost": 1, "currency": "gp", "weight": 1 },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["dex"], "attribute_roll": "10", "starting": { "rogue": { "gp": "10" } } }
            ]
            """);
        string campDir = Path.Combine(scratch.Root, "th-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1, "id": "th-camp", "kind": "campaign", "version": "1.0.0", "title": "TH Camp", "provenance": "Test fixture",
              "requires": [ { "id": "th-rules", "version": ">=1.0.0" }, { "id": "th-art", "version": ">=1.0.0" } ]
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              {
                "type": "event", "id": "shop", "kind": "shop", "text": "Shop.",
                "items": [ { "item": "th-rules:gem" } ],
                "theft": { "check": "th-rules:always_steal" }
              },
              {
                "type": "area", "id": "town", "name": "Town",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "triggers": [ { "at": [1, 0], "event": "shop" } ]
              },
              {
                "type": "npc", "id": "aria",
                "character": {
                  "id": "aria", "name": "Aria", "race": "th-rules:human", "creation": "th-rules:standard",
                  "levels": [ { "class": "th-rules:rogue", "gain": 20 } ], "experience": 0,
                  "attributes": { "dex": 16 }, "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gp": 10 }, "equipment": [], "pack": ["th-rules:rock"], "conditions": []
                }
              },
              {
                "type": "npc", "id": "borin",
                "character": {
                  "id": "borin", "name": "Borin", "race": "th-rules:human", "creation": "th-rules:standard",
                  "levels": [ { "class": "th-rules:rogue", "gain": 20 } ], "experience": 0,
                  "attributes": { "dex": 10 }, "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gp": 10 }, "equipment": [], "pack": [], "conditions": []
                }
              },
              {
                "type": "campaign", "id": "main", "name": "TH",
                "start": { "area": "town", "entry": "start" },
                "inventory": { "shared": false, "columns": 1, "spaces": 1 },
                "party": { "min": 1, "max": 4 }, "starting_party": ["aria", "borin"]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("forward", DeterministicRandom.Shared);

        // Aria's 1-space pack is full, Borin's 1-space pack is empty -> default authored theft stows in Borin's pack!
        List<PlayFact> stealFacts = runner.Execute("steal 1 1", DeterministicRandom.Shared);
        Assert.Contains(stealFacts.OfType<ShopTheftFact>(), f => f.Succeeded);
        Assert.Contains(state.Party[1].Pack.Copies, c => c.Item.Id == "gem");
    }

    [Fact]
    public void RepricedSell_ChecksAffordabilityAgainstFinalQuote_AndKeepsEligibilityChecks()
    {
        using TempModules scratch = new();
        scratch.Manifest("rs-art", """
            { "format": 1, "id": "rs-art", "kind": "assets", "version": "1.0.0", "title": "RS Art", "requires": [], "provenance": "Test fixture" }
            """);
        string rulesDir = Path.Combine(scratch.Root, "rs-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "rs-rules", "kind": "ruleset", "version": "1.0.0", "title": "RS Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [ { "xp": 0, "hp": "20" } ] },
              { "type": "item", "id": "bauble", "name": "Bauble", "kind": "treasure", "cost": 40, "currency": "gp", "weight": 1 },
              { "type": "item", "id": "crown", "name": "Crown", "kind": "treasure", "cost": 200, "currency": "gp", "weight": 1 },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "fighter": { "gp": "10" } } }
            ]
            """);
        string campDir = Path.Combine(scratch.Root, "rs-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1, "id": "rs-camp", "kind": "campaign", "version": "1.0.0", "title": "RS Camp", "provenance": "Test fixture",
              "requires": [ { "id": "rs-rules", "version": ">=1.0.0" }, { "id": "rs-art", "version": ">=1.0.0" } ],
              "scripts": { "files": ["scripts/rs.ts"], "state": {} }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              {
                "type": "event", "id": "shop", "kind": "shop", "text": "Shop.", "items": [],
                "buying": { "currency": "rs-rules:gp", "max_value": 100 }
              },
              { "type": "area", "id": "town", "name": "Town", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              {
                "type": "npc", "id": "aria",
                "character": {
                  "id": "aria", "name": "Aria", "race": "rs-rules:human", "creation": "rs-rules:standard",
                  "levels": [ { "class": "rs-rules:fighter", "gain": 20 } ], "experience": 0,
                  "attributes": { "str": 10 }, "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gp": 10 }, "equipment": [], "pack": ["rs-rules:bauble", "rs-rules:crown"], "conditions": []
                }
              },
              {
                "type": "campaign", "id": "main", "name": "RS",
                "start": { "area": "town", "entry": "start" },
                "inventory": { "shared": false, "spaces": 12 },
                "party": { "min": 1, "max": 4 }, "starting_party": ["aria"]
              }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "rs.ts"), """
            command("open-shop", () => { op({ op: "run_event", event: "rs-camp:shop" }); });
            hook("shop.stock", () => JSON.stringify({ cash: 10 }));
            hook("shop.transaction", {
                when: (q) => q.action === "sell",
                run: (q) => {
                    if (q.item === "rs-rules:bauble") {
                        return JSON.stringify({ total_price: 5 });
                    }
                    return JSON.stringify({ allow: true, total_price: 5 });
                },
            });
            """);
        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("open-shop", DeterministicRandom.Shared);

        // Preview price of bauble is 20 (> 10 cash), so preview offer.Sellable is false —
        // but hook reprices to total_price: 5, which fits in 10 cash and MUST succeed!
        ShopFact before = runner.Shop.Snapshot()!;
        ShopOffer baubleOffer = before.Carried.Single(c => c.Item.Id == "bauble");
        Assert.False(baubleOffer.Sellable);
        List<PlayFact> baubleSell = runner.Execute($"sell {baubleOffer.Number} Aria", DeterministicRandom.Shared);
        Assert.DoesNotContain(baubleSell, f => f is RefusedFact);
        Assert.Equal(15m, state.Party[0].Balances["gp"]);
        Assert.Equal(5m, runner.Shop.Snapshot()!.MerchantCash);

        // Crown exceeds max_value (200 > 100); even with allow: true & total_price: 5, max_value still refuses!
        ShopOffer crownOffer = runner.Shop.Snapshot()!.Carried.Single(c => c.Item.Id == "crown");
        List<PlayFact> crownSell = runner.Execute($"sell {crownOffer.Number} Aria", DeterministicRandom.Shared);
        Assert.Contains(crownSell.OfType<RefusedFact>(), r => r.Reason.Contains("at most", StringComparison.Ordinal));
        Assert.Equal(15m, state.Party[0].Balances["gp"]);
        Assert.Equal(5m, runner.Shop.Snapshot()!.MerchantCash);
    }

    [Fact]
    public void SaveAndReloadInOpenDynamicShop_PreservesSessionWithoutReinvokingStockHook()
    {
        using TempModules scratch = new();
        scratch.Manifest("sv-art", """
            { "format": 1, "id": "sv-art", "kind": "assets", "version": "1.0.0", "title": "SV Art", "requires": [], "provenance": "Test fixture" }
            """);
        string rulesDir = Path.Combine(scratch.Root, "sv-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "sv-rules", "kind": "ruleset", "version": "1.0.0", "title": "SV Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [ { "xp": 0, "hp": "20" } ] },
              { "type": "item", "id": "gem", "name": "Gem", "kind": "treasure", "cost": 20, "currency": "gp", "weight": 1 },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "fighter": { "gp": "100" } } }
            ]
            """);
        string campDir = Path.Combine(scratch.Root, "sv-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1, "id": "sv-camp", "kind": "campaign", "version": "1.0.0", "title": "SV Camp", "provenance": "Test fixture",
              "requires": [ { "id": "sv-rules", "version": ">=1.0.0" }, { "id": "sv-art", "version": ">=1.0.0" } ],
              "scripts": { "files": ["scripts/sv.ts"], "state": { "stock_calls": 0 } }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "event", "id": "bazaar", "kind": "shop", "text": "Static.", "items": [] },
              { "type": "area", "id": "town", "name": "Town", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              {
                "type": "npc", "id": "aria",
                "character": {
                  "id": "aria", "name": "Aria", "race": "sv-rules:human", "creation": "sv-rules:standard",
                  "levels": [ { "class": "sv-rules:fighter", "gain": 20 } ], "experience": 0,
                  "attributes": { "str": 10 }, "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gp": 100 }, "equipment": [], "pack": [], "conditions": []
                }
              },
              {
                "type": "campaign", "id": "main", "name": "SV",
                "start": { "area": "town", "entry": "start" },
                "inventory": { "shared": false, "spaces": 12 },
                "party": { "min": 1, "max": 4 }, "starting_party": ["aria"]
              }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "sv.ts"), """
            command("open-shop", () => { op({ op: "run_event", event: "sv-camp:bazaar" }); });
            project("diag", (state) => {
                const s = shop_session();
                return `calls=${state.stock_calls}|tag=${s ? String(s.data["tag"] ?? "") : "none"}|markup=${s ? String(s.markup ?? "") : "none"}`;
            });
            hook("shop.stock", {
                when: () => true,
                run: (_q, state) => {
                    const n = Number(state.stock_calls) + 1;
                    set("stock_calls", n);
                    const r = roll(10);
                    return JSON.stringify({
                        greeting: `Rolled ${r}`,
                        cash: 45,
                        markup: 1.25,
                        stock: [ { item: "sv-rules:gem", remaining: 2, offer: "sv:gem" } ],
                        data: { tag: `call_${n}_roll_${r}` },
                    });
                },
            });
            hook("shop.transaction", {
                when: (q) => q.action === "negotiate",
                run: () => JSON.stringify({ allow: true, markup: 0.75 }),
            });
            """);
        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 7);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        runner.Execute("open-shop", DeterministicRandom.Shared);
        runner.Execute("buy 1 1 Aria", DeterministicRandom.Shared);
        runner.Execute("negotiate discount Aria", DeterministicRandom.Shared);
        ShopFact beforeSave = runner.Shop.Snapshot()!;
        Assert.Equal(1m, beforeSave.Stock[0].Remaining);
        Assert.Equal(0.75m, beforeSave.Markup);

        // Save mid-shop and reload into a fresh runner:
        string saved = SaveFile.ToJson(state, set);
        List<RustyTales.Kernel.Modules.ModuleDiagnostic> problems = [];
        CampaignState loaded = SaveFile.Read(System.Text.Encoding.UTF8.GetBytes(saved), "save.json", set, problems)!;
        Assert.Empty(problems);
        CampaignRunner reloadedRunner = new(rules, loaded);

        // Observing via Snapshot(), projection slice, and shop_session() MUST NOT re-invoke shop.stock!
        ShopFact? afterLoad = reloadedRunner.Shop.Snapshot();
        Assert.NotNull(afterLoad);
        Assert.Equal(beforeSave.Text, afterLoad!.Text);
        Assert.Equal(1m, afterLoad.Stock[0].Remaining);
        Assert.Equal(45m, afterLoad.MerchantCash);
        Assert.Equal(0.75m, afterLoad.Markup);

        JsonNode? slice = rules.Domains.Slices.Single(s => s.Key == "shop").Project(new CampaignContext(reloadedRunner, null, []));
        Assert.NotNull(slice);
        Assert.Equal(0.75m, slice!["markup"]!.GetValue<decimal>());

        string diag = string.Join(" ", reloadedRunner.Execute("view sv-camp:diag", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("calls=1|", diag, StringComparison.Ordinal);
        Assert.Contains("tag=call_1_roll_", diag, StringComparison.Ordinal);
        Assert.Contains("markup=0.75", diag, StringComparison.Ordinal);
    }

    [Fact]
    public void PartialUnitPricedOrderWithMerchantUpdates_RequiresFullFulfillment()
    {
        using TempModules scratch = new();
        scratch.Manifest("pu-art", """
            { "format": 1, "id": "pu-art", "kind": "assets", "version": "1.0.0", "title": "PU Art", "requires": [], "provenance": "Test fixture" }
            """);
        string rulesDir = Path.Combine(scratch.Root, "pu-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "pu-rules", "kind": "ruleset", "version": "1.0.0", "title": "PU Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [ { "xp": 0, "hp": "20" } ] },
              { "type": "item", "id": "gem", "name": "Gem", "kind": "treasure", "cost": 10, "currency": "gp", "weight": 1 },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "fighter": { "gp": "100" } } }
            ]
            """);
        string campDir = Path.Combine(scratch.Root, "pu-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1, "id": "pu-camp", "kind": "campaign", "version": "1.0.0", "title": "PU Camp", "provenance": "Test fixture",
              "requires": [ { "id": "pu-rules", "version": ">=1.0.0" }, { "id": "pu-art", "version": ">=1.0.0" } ],
              "scripts": { "files": ["scripts/pu.ts"], "state": {} }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "gem_stock", "value_type": "number", "initial": "1" },
              { "type": "event", "id": "dyn_shop", "kind": "shop", "text": "Dyn.", "items": [] },
              { "type": "event", "id": "auth_shop", "kind": "shop", "text": "Auth.", "items": [ { "item": "pu-rules:gem", "stock": "gem_stock" } ] },
              { "type": "area", "id": "town", "name": "Town", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              {
                "type": "npc", "id": "aria",
                "character": {
                  "id": "aria", "name": "Aria", "race": "pu-rules:human", "creation": "pu-rules:standard",
                  "levels": [ { "class": "pu-rules:fighter", "gain": 20 } ], "experience": 0,
                  "attributes": { "str": 10 }, "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gp": 100 }, "equipment": [], "pack": [], "conditions": []
                }
              },
              {
                "type": "campaign", "id": "main", "name": "PU",
                "start": { "area": "town", "entry": "start" },
                "inventory": { "shared": false, "spaces": 12 },
                "party": { "min": 1, "max": 4 }, "starting_party": ["aria"]
              }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "pu.ts"), """
            command("open-dyn", () => { op({ op: "run_event", event: "pu-camp:dyn_shop" }); });
            command("open-auth", () => { op({ op: "run_event", event: "pu-camp:auth_shop" }); });
            hook("shop.stock", (q) => {
                if (q.shop === "pu-camp:dyn_shop") {
                    return JSON.stringify({ cash: 40, stock: [ { item: "pu-rules:gem", remaining: 1, offer: "pu:gem" } ] });
                }
                return JSON.stringify({ cash: 40 });
            });
            hook("shop.transaction", {
                when: (q) => q.action === "buy",
                run: (q) => JSON.stringify({ unit_price: 10, merchant_cash: q.merchant_cash + 10 * q.quantity }),
            });
            """);
        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Dynamic shop: 1 remaining, request 2 with unit_price + order-level merchant_cash -> refused atomically!
        runner.Execute("open-dyn", DeterministicRandom.Shared);
        Assert.Contains(runner.Execute("buy 1 2 Aria", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal(100m, state.Party[0].Balances["gp"]);
        Assert.Empty(state.Party[0].Pack.Copies);
        Assert.Equal(1m, runner.Shop.Snapshot()!.Stock[0].Remaining);
        Assert.Equal(40m, runner.Shop.Snapshot()!.MerchantCash);

        // Request 1 succeeds and raises merchant_cash 40 -> 50:
        Assert.DoesNotContain(runner.Execute("buy 1 1 Aria", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal(90m, state.Party[0].Balances["gp"]);
        Assert.Single(state.Party[0].Pack.Copies);
        Assert.Equal(50m, runner.Shop.Snapshot()!.MerchantCash);
        runner.Execute("leave", DeterministicRandom.Shared);

        // Authored shop: gem_stock = 1, request 2 -> refused atomically, cash unchanged at 40!
        runner.Execute("open-auth", DeterministicRandom.Shared);
        Assert.Contains(runner.Execute("buy 1 2 Aria", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal(90m, state.Party[0].Balances["gp"]);
        Assert.Equal(1m, state.Variables["gem_stock"].Number);
        Assert.Equal(40m, runner.Shop.Snapshot()!.MerchantCash);
    }

    [Fact]
    public void CanceledNpcPrompt_DoesNotLeakSpeaker_AndSavedMerchantMenu_PreservesSpeaker()
    {
        using TempModules scratch = new();
        string artDir = Path.Combine(scratch.Root, "pm-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            { "format": 1, "id": "pm-art", "kind": "assets", "version": "1.0.0", "title": "PM Art", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllBytes(Path.Combine(artDir, "npc.png"), Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
        File.WriteAllText(Path.Combine(artDir, "assets.json"), """
            [
              { "type": "asset", "id": "npc_fig", "media": "sheet", "file": "npc.png", "frame_size": [1, 1], "faces": "right", "height": 0.9 }
            ]
            """);
        string rulesDir = Path.Combine(scratch.Root, "pm-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "pm-rules", "kind": "ruleset", "version": "1.0.0", "title": "PM Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [ { "xp": 0, "hp": "20" } ] },
              { "type": "item", "id": "gem", "name": "Gem", "kind": "treasure", "cost": 10, "currency": "gp", "weight": 1 },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "fighter": { "gp": "50" } } }
            ]
            """);
        string campDir = Path.Combine(scratch.Root, "pm-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1, "id": "pm-camp", "kind": "campaign", "version": "1.0.0", "title": "PM Camp", "provenance": "Test fixture",
              "requires": [ { "id": "pm-rules", "version": ">=1.0.0" }, { "id": "pm-art", "version": ">=1.0.0" } ],
              "scripts": { "files": ["scripts/pm.ts"], "state": {} }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "event", "id": "bazaar", "kind": "shop", "text": "Bazaar.", "items": [ { "item": "pm-rules:gem" } ] },
              {
                "type": "event", "id": "riddle_prompt", "kind": "prompt",
                "text": "Speak the password (or cancel).",
                "answers": ["open"],
                "allow_cancel": true,
                "on_success": "bazaar"
              },
              {
                "type": "event", "id": "trade_menu", "kind": "menu",
                "text": "How may I help?",
                "options": [
                  { "label": "Trade", "next": "bazaar" },
                  { "label": "Leave" }
                ]
              },
              {
                "type": "area", "id": "town", "name": "Town",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "npc", "id": "aria",
                "character": {
                  "id": "aria", "name": "Aria", "race": "pm-rules:human", "creation": "pm-rules:standard",
                  "levels": [ { "class": "pm-rules:fighter", "gain": 20 } ], "experience": 0,
                  "attributes": { "str": 10 }, "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gp": 50 }, "equipment": [], "pack": [], "conditions": []
                }
              },
              {
                "type": "campaign", "id": "main", "name": "PM",
                "start": { "area": "town", "entry": "start" },
                "inventory": { "shared": false, "spaces": 12 },
                "party": { "min": 1, "max": 4 }, "starting_party": ["aria"],
                "roaming_parties": [
                  {
                    "id": "riddler", "name": "Riddler", "sprite": "pm-art:npc_fig",
                    "faction": "guild", "attitude": 4, "hostile": false,
                    "event": "riddle_prompt",
                    "route": [ { "area": "town", "at": [1, 0], "wait": 99 } ]
                  },
                  {
                    "id": "peddler", "name": "Peddler", "sprite": "pm-art:npc_fig",
                    "faction": "merchants", "attitude": 3, "hostile": false,
                    "event": "trade_menu",
                    "route": [ { "area": "town", "at": [1, 0], "wait": 99 } ]
                  }
                ]
              }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "pm.ts"), """
            command("open-standalone", () => { op({ op: "run_event", event: "pm-camp:bazaar" }); });
            project("who", () => {
                const s = shop_session();
                return s ? `speaker=${s.speaker_id}|faction=${s.speaker_faction}|att=${s.attitude}` : "none";
            });
            """);
        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // 1. Talk to Riddler -> opens cancelable prompt -> cancel -> open standalone shop -> MUST have empty speaker/faction/attitude!
        runner.Execute("talk riddler", DeterministicRandom.Shared);
        Assert.NotNull(state.PendingPrompt);
        runner.Execute("cancel", DeterministicRandom.Shared);
        Assert.Null(state.PendingPrompt);
        runner.Execute("open-standalone", DeterministicRandom.Shared);
        string afterCancel = string.Join(" ", runner.Execute("view pm-camp:who", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("speaker=|faction=|att=0", afterCancel, StringComparison.Ordinal);
        runner.Execute("leave", DeterministicRandom.Shared);

        // 2. Talk to Peddler -> opens Trade menu -> save mid-menu & reload -> choose 1 -> MUST preserve peddler / merchants / att 3!
        runner.Execute("talk peddler", DeterministicRandom.Shared);
        Assert.NotNull(state.PendingMenu);
        string saved = SaveFile.ToJson(state, set);
        List<RustyTales.Kernel.Modules.ModuleDiagnostic> problems = [];
        CampaignState loaded = SaveFile.Read(System.Text.Encoding.UTF8.GetBytes(saved), "menu.json", set, problems)!;
        Assert.Empty(problems);
        CampaignRunner reloadedRunner = new(rules, loaded);
        reloadedRunner.Execute("choose 1", DeterministicRandom.Shared);
        string afterReloadMenu = string.Join(" ", reloadedRunner.Execute("view pm-camp:who", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("speaker=peddler|faction=merchants|att=3", afterReloadMenu, StringComparison.Ordinal);
    }
}
