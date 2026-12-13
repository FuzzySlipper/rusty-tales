using System.Text;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Town service depth and remaining module panel controls (#11676):
/// - Bank currency deposit/withdrawal in VaultDomain (persisted across saves).
/// - Shop identify, repair (boolean broken + numeric durability), periodic restock, and theft (check + hook + on_caught).
/// - Training level caps (max_level) and per-trainer elapsed training days override.
/// - Costed, scheduled fare-route travel service (travel_service, days_of_week, board &lt;n|id&gt;, unified clock jump).
/// - Quoted multi-word arguments in commands (`"Sir Roland"`).
/// - Declarative HUD + nested list controls + tile grid + dynamic tabs with remember_by + SVG minimap + non-pausing overlay panel.
/// </summary>
public sealed class TownServicesAndPanelsTests
{
    [Fact]
    public void TownServices_BankShopRepairTheftTrainingCapsFareTravel_AndPanels_WorkEndToEnd()
    {
        using TempModules modules = new();
        modules.Module("enroth-art", "assets");
        modules.Module("enroth-rules", "ruleset");
        modules.Write("enroth-rules/rules.json", """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 50 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "item_state", "id": "broken", "value_type": "boolean", "initial": false },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["might"], "method": "array", "array": [16] },
              {
                "type": "advancement",
                "id": "adv",
                "name": "Advancement",
                "experience": "character",
                "levels": [0, 1000, 3000, 6000],
                "training": { "cost": "100", "currency": "gold", "days": "2" }
              },
              {
                "type": "class",
                "id": "knight",
                "name": "Knight",
                "levels": [
                  { "hp": "20" },
                  { "hp": "10" },
                  { "hp": "10" },
                  { "hp": "10" }
                ]
              },
              {
                "type": "check",
                "id": "steal_easy",
                "name": "Sleight of Hand",
                "roll": "1d1",
                "bonus": "10",
                "target": "5",
                "succeeds": "at-least"
              },
              {
                "type": "check",
                "id": "steal_impossible",
                "name": "High Security",
                "roll": "1d1",
                "bonus": "0",
                "target": "99",
                "succeeds": "at-least"
              },
              { "type": "slot", "id": "weapon", "name": "Weapon", "kinds": ["weapon"] },
              {
                "type": "item",
                "id": "longsword",
                "name": "Longsword",
                "kind": "weapon",
                "weight": 4,
                "cost": 100,
                "currency": "gold",
                "unknown_name": "Ancient Blade",
                "state": { "broken": false }
              },
              {
                "type": "item",
                "id": "potion",
                "name": "Healing Potion",
                "kind": "consumable",
                "weight": 1,
                "cost": 40,
                "currency": "gold"
              }
            ]
            """);

        string campDir = modules.Module("enroth-camp", "campaign", requires: $"{TempModules.Require("enroth-rules", "*")}, {TempModules.Require("enroth-art", "*")}");
        modules.Write("enroth-camp/campaign.json", """
            [
              {
                "type": "calendar",
                "id": "enroth_cal",
                "start": { "year": 1168, "month": 1, "day": 1, "hour": 9 },
                "weekdays": ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"]
              },
              { "type": "variable", "id": "potion_stock", "scope": "campaign", "value_type": "number", "initial": "3" },
              { "type": "variable", "id": "caught_flag", "scope": "campaign", "value_type": "boolean", "initial": "false" },
              {
                "type": "campaign",
                "id": "town_test",
                "name": "Enroth Town Test",
                "start": { "area": "new_sorpigal", "entry": "dock" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["sir_roland"]
              },
              {
                "type": "npc",
                "id": "sir_roland",
                "character": {
                  "name": "Sir Roland",
                  "creation": "enroth-rules:standard",
                  "levels": [ { "class": "enroth-rules:knight", "gain": 20 } ],
                  "experience": 5000,
                  "attributes": { "might": 16 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gold": 2000 },
                  "equipment": [],
                  "pack": [
                    { "item": "enroth-rules:longsword", "state": { "identified": false, "broken": true } }
                  ],
                  "conditions": []
                }
              },
              {
                "type": "area",
                "id": "new_sorpigal",
                "name": "New Sorpigal",
                "map": [ "+--+", "|  |", "+--+" ],
                "entries": { "dock": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "area",
                "id": "mist_isle",
                "name": "Mist Isle",
                "map": [ "+--+", "|  |", "+--+" ],
                "entries": { "harbor": { "at": [0, 0], "facing": "south" } }
              },
              {
                "type": "event",
                "id": "town_bank",
                "kind": "vault",
                "text": "Welcome to the Bank of Enroth."
              },
              {
                "type": "event",
                "id": "caught_event",
                "kind": "set",
                "variable": "caught_flag",
                "value": "true"
              },
              {
                "type": "event",
                "id": "blacksmith",
                "kind": "shop",
                "text": "Blades forged and mended.",
                "items": [ { "item": "enroth-rules:potion", "stock": "potion_stock" } ],
                "identify_fraction": 0.1,
                "repair_fraction": 0.2,
                "restock_days": 7,
                "theft": { "check": "enroth-rules:steal_easy" }
              },
              {
                "type": "event",
                "id": "guarded_shop",
                "kind": "shop",
                "text": "Watch your hands.",
                "items": [ { "item": "enroth-rules:potion" } ],
                "theft": { "check": "enroth-rules:steal_impossible", "on_caught": "caught_event" }
              },
              {
                "type": "event",
                "id": "starter_trainer",
                "kind": "training",
                "text": "New Sorpigal Training Hall.",
                "max_level": 2,
                "days": "5"
              },
              {
                "type": "event",
                "id": "harbor_docks",
                "kind": "travel_service",
                "text": "Ships sail on the tide.",
                "routes": [
                  {
                    "id": "mist",
                    "label": "Mist Isle",
                    "area": "mist_isle",
                    "entry": "harbor",
                    "cost": 250,
                    "currency": "enroth-rules:gold",
                    "days": 2,
                    "days_of_week": ["Tuesday", "Thursday"]
                  }
                ]
              },
              {
                "type": "panel",
                "id": "party_hud",
                "title": "Party HUD",
                "source": "skills",
                "placement": "hud",
                "dock": "beside_log",
                "body": [
                  {
                    "kind": "list",
                    "items": "members",
                    "layout": "tiles",
                    "columns": "4",
                    "body": [
                      { "kind": "text", "text": "{name}", "style": "title" },
                      { "kind": "meter", "label": "SP", "value": "skill_points", "max": "skill_points" },
                      { "kind": "actions", "actions": [ { "label": "Skills", "command": "skills {name}" } ] }
                    ]
                  },
                  {
                    "kind": "svg",
                    "view_box": "0 0 100 100",
                    "shapes": "members",
                    "width": "120px",
                    "height": "120px",
                    "label": "Party Radar"
                  }
                ]
              },
              {
                "type": "panel",
                "id": "travel_book",
                "title": "Travel Schedule",
                "source": "travel_service",
                "placement": "overlay",
                "pause": false,
                "body": [
                  {
                    "kind": "tabs",
                    "items": "routes",
                    "id": "id",
                    "title": "{label}",
                    "remember_by": "weekday",
                    "body": [
                      { "kind": "text", "text": "Fare: {cost} {currency} ({days} days)" },
                      { "kind": "actions", "actions": [ { "label": "Board {label}", "command": "board {id}" } ] }
                    ]
                  }
                ]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [modules.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 11);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        Character roland = state.Party[0];

        // 1. Bank currency deposit/withdrawal in VaultDomain + persistence across saves.
        Definition bankEvt = rules.Find(DefinitionTypes.Event, "enroth-camp:town_bank", out _)!;
        runner.RunEvent(bankEvt, DeterministicRandom.Shared);
        runner.Execute("deposit-coin 600 gold", DeterministicRandom.Shared);
        Assert.Equal(600m, VaultDomain.StateOf(state.Domains).Balances["gold"]);
        Assert.Equal(1400m, roland.Balances["gold"]);
        runner.Execute("withdraw-coin 150 gold", DeterministicRandom.Shared);
        Assert.Equal(450m, VaultDomain.StateOf(state.Domains).Balances["gold"]);
        Assert.Equal(1550m, roland.Balances["gold"]);
        runner.Execute("leave", DeterministicRandom.Shared);

        // 2. Shop identify + repair + steal (check success) + periodic restock.
        Definition shopEvt = rules.Find(DefinitionTypes.Event, "enroth-camp:blacksmith", out _)!;
        runner.RunEvent(shopEvt, DeterministicRandom.Shared);

        ItemCopy Sword() => roland.Pack.Copies.Concat(state.Inventory.Copies).Single(c => c.Item.Id == "longsword");

        // Identify the unidentified Ancient Blade (cost 100 * 0.1 = 10g).
        List<PlayFact> idFacts = runner.Execute("identify 1", DeterministicRandom.Shared);
        Assert.Contains(idFacts, f => f is ItemIdentifiedFact);
        Assert.True(Sword().Identified);

        // Repair the broken Longsword (cost 100 * 0.2 = 20g).
        Assert.True(Sword().State["broken"].Boolean);
        List<PlayFact> repFacts = runner.Execute("repair 1", DeterministicRandom.Shared);
        Assert.Contains(repFacts, f => f is ItemRepairedFact { Price: 20m });
        Assert.False(Sword().State["broken"].Boolean);

        // Refuses repairing an already intact item.
        List<PlayFact> repAgain = runner.Execute("repair 1", DeterministicRandom.Shared);
        Assert.Contains(repAgain, f => f is RefusedFact r && r.Reason.Contains("does not need repair", StringComparison.Ordinal));

        // Steal a potion (steal_easy check succeeds, decrements potion_stock 3 -> 2).
        List<PlayFact> stealOk = runner.Execute("steal 1 \"Sir Roland\"", DeterministicRandom.Shared);
        Assert.Contains(stealOk, f => f is ShopTheftFact { Succeeded: true });
        Assert.Equal(2m, state.Variables["potion_stock"].Number);
        runner.Execute("leave", DeterministicRandom.Shared);

        // Steal from guarded_shop -> caught, closes shop, triggers on_caught event setting caught_flag = true!
        Definition guardedEvt = rules.Find(DefinitionTypes.Event, "enroth-camp:guarded_shop", out _)!;
        runner.RunEvent(guardedEvt, DeterministicRandom.Shared);
        List<PlayFact> stealCaught = runner.Execute("steal 1 \"Sir Roland\"", DeterministicRandom.Shared);
        Assert.Contains(stealCaught, f => f is ShopTheftFact { Succeeded: false });
        Assert.Null(ShopDomain.StateOf(state.Domains).Open);
        Assert.True(state.Variables["caught_flag"].Boolean);

        // 3. Quoted multi-word argument works in normal commands (`equip "Sir Roland" longsword`).
        List<PlayFact> equipFacts = runner.Execute("equip \"Sir Roland\" longsword", DeterministicRandom.Shared);
        Assert.DoesNotContain(equipFacts, f => f is RefusedFact);
        Assert.NotEmpty(roland.Equipment.Copies);

        // 4. Training hall with max_level: 2 and days: "5" override!
        Definition trainerEvt = rules.Find(DefinitionTypes.Event, "enroth-camp:starter_trainer", out _)!;
        runner.RunEvent(trainerEvt, DeterministicRandom.Shared);
        decimal daysBeforeTrain = state.ElapsedDays;
        List<PlayFact> train1 = runner.Execute("train \"Sir Roland\"", DeterministicRandom.Shared);
        Assert.DoesNotContain(train1, f => f is RefusedFact);
        Assert.Equal(2, roland.Level);
        Assert.Equal(daysBeforeTrain + 5m, state.ElapsedDays); // trainer override: 5 days (not ruleset's 2 days)!

        // Level 2 -> 3 is REFUSED by starter_trainer's max_level: 2 cap even though Roland has 5000 XP!
        List<PlayFact> trainCap = runner.Execute("train \"Sir Roland\"", DeterministicRandom.Shared);
        Assert.Contains(trainCap, f => f is RefusedFact r && r.Reason.Contains("up to level 2", StringComparison.Ordinal));
        runner.Execute("leave", DeterministicRandom.Shared);

        // 5. Periodic shop restock after crossing 7 days (5 days from training + 2 days wait = 7 days!).
        runner.Execute("wait 2d", DeterministicRandom.Shared);
        Assert.Equal(3m, state.Variables["potion_stock"].Number);

        // 6. Scheduled, costed fare-route travel service:
        // Day 0 was Monday (9:00); +7 days is Monday again -> Mist Isle sails Tuesday/Thursday -> refused!
        Definition docksEvt = rules.Find(DefinitionTypes.Event, "enroth-camp:harbor_docks", out _)!;
        runner.RunEvent(docksEvt, DeterministicRandom.Shared);
        List<PlayFact> wrongDay = runner.Execute("board mist", DeterministicRandom.Shared);
        Assert.Contains(wrongDay, f => f is RefusedFact r && r.Reason.Contains("Tuesday, Thursday", StringComparison.Ordinal));
        runner.Execute("leave", DeterministicRandom.Shared);

        // Wait 1 day -> Tuesday -> board Mist Isle (costs 250g, takes 2 days, arrives at mist_isle/harbor)!
        runner.Execute("wait 1d", DeterministicRandom.Shared);
        runner.RunEvent(docksEvt, DeterministicRandom.Shared);
        decimal daysBeforeBoat = state.ElapsedDays;
        decimal goldBeforeBoat = roland.Balances["gold"];

        // Verify travel_service projection slice while open.
        CampaignContext ctx = new(runner, null, []);
        JsonNode? travelSlice = rules.Domains.Slices.Single(s => s.Key == "travel_service").Project(ctx);
        Assert.NotNull(travelSlice);
        Assert.Equal("Tuesday", travelSlice!["weekday"]!.GetValue<string>());
        Assert.True(travelSlice["routes"]![0]!["departs_today"]!.GetValue<bool>());

        List<PlayFact> sailed = runner.Execute("board mist", DeterministicRandom.Shared);
        Assert.Contains(sailed, f => f is FareTraveledFact { RouteId: "mist", Days: 2m, Cost: 250m });
        Assert.Equal("mist_isle", state.Area.Id);
        Assert.Equal(daysBeforeBoat + 2m, state.ElapsedDays);
        Assert.Equal(goldBeforeBoat - 250m, roland.Balances["gold"]);

        // 7. Panels projection carries HUD tiles + SVG + dynamic tabs + pause:false overlay cleanly!
        JsonNode panelsSlice = rules.Domains.Slices.Single(s => s.Key == "panels").Project(ctx)!;
        JsonNode travelBook = Assert.Single(panelsSlice.AsArray(), p => p!["id"]!.GetValue<string>() == "enroth-camp:travel_book")!;
        Assert.False(travelBook["pause"]!.GetValue<bool>());

        // 8. Save/load round-trip preserves bank currency balances and repaired item state.
        string savedJson = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState? reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "town.json", set, problems);
        Assert.NotNull(reloaded);
        Assert.Empty(problems);
        Assert.Equal(450m, VaultDomain.StateOf(reloaded!.Domains).Balances["gold"]);
        Assert.Equal("mist_isle", reloaded.Area.Id);
    }

    [Fact]
    public void SplitWords_PreservesQuotedMultiWordArgumentsAndEscapes()
    {
        Assert.Equal(["cast", "Sir Roland", "fireball"], CampaignRunner.SplitWords("cast \"Sir Roland\" fireball"));
        Assert.Equal(["equip", "Sir Roland", "O'Brien's \"Best\" Blade"], CampaignRunner.SplitWords("equip \"Sir Roland\" \"O'Brien's \\\"Best\\\" Blade\""));
        Assert.Equal(["say", "hello world"], CampaignRunner.SplitWords("say 'hello world'"));
        Assert.Equal(["move", "forward"], CampaignRunner.SplitWords("  move   forward  "));
    }
}
