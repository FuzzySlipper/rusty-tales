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
}
