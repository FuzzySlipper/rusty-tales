using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using Xunit;

namespace RustyTales.Tests;

public sealed class GoldBoxParityTests
{
    private static CampaignState ReadSave(string json, ModuleSet set)
    {
        List<ModuleDiagnostic> problems = [];
        CampaignState? read = SaveFile.Read(Encoding.UTF8.GetBytes(json), "save.json", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(read);
        return read!;
    }

    private static void WriteFixtureRuleset(TempModules modules)
    {
        modules.Write("art/module.json", """
        {
          "format": 1,
          "id": "art",
          "version": "0.1.0",
          "kind": "assets",
          "title": "Gold Box Fixture Art",
          "provenance": "Test fixture.",
          "requires": []
        }
        """);
        modules.Write("rules/module.json", """
        {
          "format": 1,
          "id": "rules",
          "version": "0.1.0",
          "kind": "ruleset",
          "title": "Gold Box Parity Fixture Rules",
          "provenance": "Test fixture.",
          "requires": []
        }
        """);
        modules.Write("rules/stats.json", """
        [
          { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
          { "type": "currency", "id": "cp", "name": "Copper" },
          { "type": "currency", "id": "sp", "name": "Silver" },
          { "type": "currency", "id": "gp", "name": "Gold" },
          { "type": "currency", "id": "pp", "name": "Platinum" },
          {
            "type": "economy",
            "id": "standard",
            "sell_fraction": 0.5,
            "exchange": {
              "cp": 1,
              "sp": 10,
              "gp": 100,
              "pp": 500
            }
          },
          { "type": "track", "id": "hit_points", "name": "Hit points", "from_levels": true, "min": 0 },
          { "type": "derived", "id": "ac", "name": "Armour class", "value": "10", "show_on_sheet": true },
          {
            "type": "character-creation",
            "id": "standard",
            "name": "Standard",
            "attributes": ["str"],
            "attribute_roll": "3d6",
            "default": true
          },
          { "type": "race", "id": "human", "name": "Human" }
        ]
        """);
        modules.Write("rules/combat.json", """
        [
          {
            "type": "check",
            "id": "attack",
            "name": "Attack",
            "roll": "1d20",
            "target": "1",
            "succeeds": "at-least"
          },
          {
            "type": "action",
            "id": "strike",
            "name": "Strike",
            "target": "enemy",
            "cost": { "action": 1 },
            "check": "attack",
            "outcomes": {
              "success": [{ "op": "damage", "amount": "20" }]
            }
          },
          {
            "type": "action",
            "id": "wait",
            "name": "Wait",
            "target": "self",
            "cost": { "action": 1 },
            "always": []
          },
          {
            "type": "class",
            "id": "fighter",
            "name": "Fighter",
            "levels": [{ "xp": 0, "hp": "20" }],
            "actions": [{ "action": "strike" }]
          },
          {
            "type": "combat",
            "id": "standard",
            "name": "Standard combat",
            "track": "hit_points",
            "defeated": "self.hit_points <= 0",
            "initiative": "10",
            "initiative_by": "creature",
            "initiative_order": "highest-first",
            "initiative_each": "combat",
            "round_seconds": 6,
            "budget": [{ "id": "action", "per_turn": 1 }],
            "round_limit": 20
          },
          {
            "type": "item",
            "id": "relic",
            "name": "Sun Amulet",
            "unknown_name": "?Amulet",
            "kind": "misc",
            "cost": 15,
            "currency": "sp",
            "weight": 1
          },
          {
            "type": "item",
            "id": "token",
            "name": "Ferry Token",
            "kind": "key",
            "cost": 1,
            "currency": "gp",
            "weight": 0
          },
          {
            "type": "monster",
            "id": "wolf",
            "name": "Timber Wolf",
            "xp": 15,
            "tracks": { "hit_points": "4" },
            "actions": [{ "action": "wait" }]
          }
        ]
        """);
    }

    private static ModuleSet LoadCampaign(TempModules modules, string eventsJson, string? npcsJson = null, string? extraJson = null)
    {
        WriteFixtureRuleset(modules);
        modules.Write("camp/module.json", """
        {
          "format": 1,
          "id": "camp",
          "version": "0.1.0",
          "kind": "campaign",
          "title": "Gold Box Parity Campaign",
          "provenance": "Test fixture.",
          "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }]
        }
        """);
        modules.Write("camp/npcs.json", npcsJson ?? """
        [
          {
            "type": "npc",
            "id": "alden",
            "character": {
              "name": "Alden",
              "race": "rules:human",
              "creation": "rules:standard",
              "levels": [{ "class": "rules:fighter", "gain": 20 }],
              "experience": 0,
              "attributes": { "str": 16 },
              "tracks": { "hit_points": { "current": 10, "max": 20 } },
              "balances": { "cp": 0, "sp": 0, "gp": 0, "pp": 0 },
              "equipment": [],
              "pack": [],
              "conditions": []
            }
          },
          {
            "type": "npc",
            "id": "bryn",
            "character": {
              "name": "Bryn",
              "race": "rules:human",
              "creation": "rules:standard",
              "levels": [{ "class": "rules:fighter", "gain": 20 }],
              "experience": 0,
              "attributes": { "str": 14 },
              "tracks": { "hit_points": { "current": 20, "max": 20 } },
              "balances": { "cp": 0, "sp": 0, "gp": 50, "pp": 0 },
              "equipment": [],
              "pack": [{ "item": "rules:relic", "state": { "identified": false } }, "rules:token"],
              "conditions": []
            }
          }
        ]
        """);
        modules.Write("camp/campaign.json", """
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "Main",
            "start": { "area": "town", "entry": "start" },
            "party": { "min": 1, "max": 6 },
            "inventory": { "shared": false, "spaces": 8, "columns": 4 },
            "starting_party": ["alden", "bryn"]
          },
          {
            "type": "area",
            "id": "town",
            "name": "Phlan Square",
            "map": [
              "+--+--+",
              "|     |",
              "+--+--+"
            ],
            "entries": {
              "start": { "at": [0, 0], "facing": "east" }
            }
          }
        ]
        """);
        modules.Write("camp/events.json", eventsJson);
        if (extraJson is not null)
        {
            modules.Write("camp/extra.json", extraJson);
        }

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "camp"), [modules.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));
        return set;
    }

    [Fact]
    public void VaultEventDepositsWithdrawsItemsAndCoinsAcrossSaveFile()
    {
        using TempModules modules = new();
        ModuleSet set = LoadCampaign(modules, """
        [
          {
            "type": "event",
            "id": "town_vault",
            "kind": "vault",
            "text": "The clerk opens your iron strongbox.",
            "next": "vault_done"
          },
          { "type": "event", "id": "vault_done", "kind": "text", "text": "The strongbox clicks shut." }
        ]
        """);

        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 1);
        CampaignRunner runner = new(set.Rules, state);

        IReadOnlyList<PlayFact> openFacts = runner.RunEvent(set.Rules.Find(DefinitionTypes.Event, "camp:town_vault", out _)!, DeterministicRandom.Shared);
        Assert.NotNull(VaultDomain.StateOf(state.Domains).Open);
        Assert.Single(openFacts.OfType<VaultFact>());

        // Movement is blocked while inside the vault.
        Assert.Contains(runner.Execute("east", DeterministicRandom.Shared), f => f is RefusedFact);

        // Deposit Bryn's unidentified ?Amulet (member 2, slot 1) and 40 gp.
        IReadOnlyList<PlayFact> depItem = runner.Execute("deposit 2 1", DeterministicRandom.Shared);
        Assert.Contains(depItem.OfType<VaultTransferFact>(), f => f.Action == "deposit" && f.What == "?Amulet");
        Assert.Equal(1, VaultDomain.StateOf(state.Domains).Stored.Count);

        IReadOnlyList<PlayFact> depCoin = runner.Execute("deposit-coin 40 gp", DeterministicRandom.Shared);
        Assert.Contains(depCoin.OfType<VaultTransferFact>(), f => f.Action == "deposit" && f.What.Contains("40"));
        Assert.Equal(40m, VaultDomain.StateOf(state.Domains).Balances["gp"]);
        Assert.Equal(10m, state.Party[1].Balances["gp"]);

        // Save mid-vault, reload, and verify the vault section kept the open vault, the stored item copy state and the balances.
        CampaignState reloaded = ReadSave(SaveFile.ToJson(state, set), set);
        Assert.Equal("camp:town_vault", VaultDomain.StateOf(reloaded.Domains).Open?.QualifiedId);
        Assert.Equal(40m, VaultDomain.StateOf(reloaded.Domains).Balances["gp"]);
        ItemCopy storedCopy = Assert.Single(VaultDomain.StateOf(reloaded.Domains).Stored.Copies);
        Assert.Equal("relic", storedCopy.Item.Id);
        Assert.False(storedCopy.Identified);

        // Withdraw item to Alden (member 1), withdraw 15 gp, and leave vault.
        CampaignRunner resumed = new(set.Rules, reloaded);
        resumed.Execute("withdraw 1 1", DeterministicRandom.Shared);
        Assert.Equal(0, VaultDomain.StateOf(reloaded.Domains).Stored.Count);
        ItemCopy aldenCopy = Assert.Single(reloaded.Party[0].Pack.Copies);
        Assert.Equal("relic", aldenCopy.Item.Id);
        Assert.False(aldenCopy.Identified);

        resumed.Execute("withdraw-coin 15 gp", DeterministicRandom.Shared);
        Assert.Equal(25m, VaultDomain.StateOf(reloaded.Domains).Balances["gp"]);
        Assert.Equal(25m, reloaded.Party.Sum(c => c.Balances["gp"]));

        IReadOnlyList<PlayFact> leftFacts = resumed.Execute("leave", DeterministicRandom.Shared);
        Assert.Null(VaultDomain.StateOf(reloaded.Domains).Open);
        Assert.Contains(leftFacts.OfType<TextFact>(), t => t.Text == "The strongbox clicks shut.");
    }

    [Fact]
    public void PayEventSupportsChooseSelectedAndPartyBranchesAcrossSaveFile()
    {
        using TempModules modules = new();
        ModuleSet set = LoadCampaign(modules, """
        [
          {
            "type": "event",
            "id": "who_pays_toll",
            "kind": "pay",
            "member": "choose",
            "prompt": "Who pays the 10 gold ferryman toll?",
            "currency": "rules:gp",
            "amount": "10",
            "on_success": "selected_token",
            "on_failure": "cant_pay_msg"
          },
          {
            "type": "event",
            "id": "selected_token",
            "kind": "pay",
            "member": "selected",
            "item": "rules:token",
            "count": "1",
            "on_success": "ferry_boarded",
            "on_failure": "cant_pay_msg"
          },
          {
            "type": "event",
            "id": "party_tax",
            "kind": "pay",
            "member": "party",
            "currency": "rules:gp",
            "amount": "20",
            "on_success": "ferry_boarded",
            "on_failure": "cant_pay_msg"
          },
          { "type": "event", "id": "ferry_boarded", "kind": "text", "text": "The ferry pushes off." },
          { "type": "event", "id": "cant_pay_msg", "kind": "text", "text": "The ferryman shakes his head." }
        ]
        """);

        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 2);
        CampaignRunner runner = new(set.Rules, state);
        Definition tollEvt = set.Rules.Find(DefinitionTypes.Event, "camp:who_pays_toll", out _)!;

        // Running choose-mode pay pauses in PendingPay and shows affordability hints.
        IReadOnlyList<PlayFact> promptFacts = runner.RunEvent(tollEvt, DeterministicRandom.Shared);
        Assert.NotNull(state.PendingPay);
        MenuFact menu = Assert.Single(promptFacts.OfType<MenuFact>());
        Assert.Contains("cannot pay", menu.Options[0].Label);
        Assert.Contains("can pay", menu.Options[1].Label);

        // Save mid-prompt, reload, pick Alden (0 gp) -> fails cleanly and routes to on_failure.
        CampaignState reloaded = ReadSave(SaveFile.ToJson(state, set), set);
        Assert.Equal("camp:who_pays_toll", reloaded.PendingPay?.QualifiedId);
        CampaignRunner resumed = new(set.Rules, reloaded);
        IReadOnlyList<PlayFact> failFacts = resumed.Execute("choose 1", DeterministicRandom.Shared);
        Assert.Null(reloaded.PendingPay);
        Assert.Equal(1, reloaded.SelectedMember);
        Assert.Contains(failFacts.OfType<PayFact>(), p => !p.Paid && p.Who == "Alden");
        Assert.Contains(failFacts.OfType<TextFact>(), t => t.Text == "The ferryman shakes his head.");

        // Re-run and pick Bryn (50 gp + Ferry Token) -> pays 10 gp AND hands over Ferry Token via member: "selected"!
        resumed.RunEvent(tollEvt, DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> okFacts = resumed.Execute("choose 2", DeterministicRandom.Shared);
        Assert.Equal(2, reloaded.SelectedMember);
        Assert.Equal(40m, reloaded.Party[1].Balances["gp"]);
        Assert.DoesNotContain(reloaded.Party[1].Pack.Copies, c => c.Item.Id == "token");
        Assert.Equal(2, okFacts.OfType<PayFact>().Count(p => p.Paid));
        Assert.Contains(okFacts.OfType<TextFact>(), t => t.Text == "The ferry pushes off.");

        // Pooled party pay deducts from party balances.
        IReadOnlyList<PlayFact> taxFacts = resumed.RunEvent(set.Rules.Find(DefinitionTypes.Event, "camp:party_tax", out _)!, DeterministicRandom.Shared);
        Assert.Contains(taxFacts.OfType<PayFact>(), p => p.Paid && p.Who == "The party");
        Assert.Equal(20m, reloaded.Party[1].Balances["gp"]);
    }

    [Fact]
    public void MultiCurrencyEconomyExchangeMakesExactChangeAcrossShopTempleAndPay()
    {
        using TempModules modules = new();
        ModuleSet set = LoadCampaign(modules, """
        [
          {
            "type": "event",
            "id": "curio_shop",
            "kind": "shop",
            "text": "Welcome.",
            "items": [{ "item": "rules:relic" }]
          },
          {
            "type": "event",
            "id": "shrine",
            "kind": "temple",
            "text": "Blessings.",
            "services": [
              {
                "label": "Minor Mend",
                "cost": "25",
                "currency": "rules:cp",
                "operations": [{ "op": "heal", "track": "rules:hit_points", "amount": "5" }]
              }
            ]
          },
          {
            "type": "event",
            "id": "silver_fee",
            "kind": "pay",
            "member": "party",
            "currency": "rules:gp",
            "amount": "1",
            "on_success": "paid_ok",
            "on_failure": "paid_no"
          },
          { "type": "event", "id": "paid_ok", "kind": "text", "text": "Paid." },
          { "type": "event", "id": "paid_no", "kind": "text", "text": "Short." }
        ]
        """,
        npcsJson: """
        [
          {
            "type": "npc",
            "id": "alden",
            "character": {
              "name": "Alden",
              "race": "rules:human",
              "creation": "rules:standard",
              "levels": [{ "class": "rules:fighter", "gain": 20 }],
              "experience": 0,
              "attributes": { "str": 16 },
              "tracks": { "hit_points": { "current": 10, "max": 20 } },
              "balances": { "cp": 0, "sp": 0, "gp": 0, "pp": 1 },
              "equipment": [],
              "pack": [],
              "conditions": []
            }
          },
          {
            "type": "npc",
            "id": "bryn",
            "character": {
              "name": "Bryn",
              "race": "rules:human",
              "creation": "rules:standard",
              "levels": [{ "class": "rules:fighter", "gain": 20 }],
              "experience": 0,
              "attributes": { "str": 14 },
              "tracks": { "hit_points": { "current": 20, "max": 20 } },
              "balances": { "cp": 0, "sp": 0, "gp": 0, "pp": 0 },
              "equipment": [],
              "pack": [],
              "conditions": []
            }
          }
        ]
        """);

        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 3);
        CampaignRunner runner = new(set.Rules, state);

        static decimal WealthCp(CampaignState s) =>
            s.Party.Sum(c =>
                c.Balances.GetValueOrDefault("cp")
                + c.Balances.GetValueOrDefault("sp") * 10
                + c.Balances.GetValueOrDefault("gp") * 100
                + c.Balances.GetValueOrDefault("pp") * 500);

        Assert.Equal(500m, WealthCp(state));

        // 1. Buy 15 sp (150 cp) relic using 1 pp (500 cp) -> exact change = 3 gp + 5 sp (350 cp).
        runner.RunEvent(set.Rules.Find(DefinitionTypes.Event, "camp:curio_shop", out _)!, DeterministicRandom.Shared);
        runner.Execute("buy 1", DeterministicRandom.Shared);
        runner.Execute("leave", DeterministicRandom.Shared);
        Assert.Equal(350m, WealthCp(state));
        Assert.Equal(0m, state.Party[0].Balances["pp"]);
        Assert.Equal(3m, state.Party[0].Balances["gp"]);
        Assert.Equal(5m, state.Party[0].Balances["sp"]);
        Assert.Equal(0m, state.Party[0].Balances["cp"]);

        // 2. Temple service costs 25 cp -> breaks 3 sp -> 5 cp change; total wealth = 325 cp!
        runner.RunEvent(set.Rules.Find(DefinitionTypes.Event, "camp:shrine", out _)!, DeterministicRandom.Shared);
        runner.Execute("serve 1 1", DeterministicRandom.Shared);
        runner.Execute("leave", DeterministicRandom.Shared);
        Assert.Equal(325m, WealthCp(state));
        Assert.Equal(15m, state.Party[0].Tracks["hit_points"].Current);

        // 3. Pay event charges 1 gp (100 cp) -> total wealth = 225 cp.
        IReadOnlyList<PlayFact> payFacts = runner.RunEvent(set.Rules.Find(DefinitionTypes.Event, "camp:silver_fee", out _)!, DeterministicRandom.Shared);
        Assert.Contains(payFacts.OfType<PayFact>(), p => p.Paid);
        Assert.Equal(225m, WealthCp(state));
    }

    [Fact]
    public void RestAmbushInterruptsCampAndChainsOutcomeOnWin()
    {
        using TempModules modules = new();
        ModuleSet set = LoadCampaign(modules, """
        [
          {
            "type": "event",
            "id": "dangerous_camp",
            "kind": "rest",
            "text": "You roll out your bedrolls.",
            "tracks": ["rules:hit_points"],
            "ambush": {
              "chance": 1.0,
              "encounter": "camp:wolf_pack",
              "text": "Wolves spring out of the brush!",
              "on_win": "ambush_survived"
            },
            "next": "rested_ok"
          },
          {
            "type": "event",
            "id": "safe_camp",
            "kind": "rest",
            "text": "You sleep behind barred doors.",
            "tracks": ["rules:hit_points"],
            "ambush": {
              "chance": 0.0,
              "encounter": "camp:wolf_pack",
              "on_win": "ambush_survived"
            },
            "next": "rested_ok"
          },
          { "type": "event", "id": "ambush_survived", "kind": "text", "text": "You drive off the wolves." },
          { "type": "event", "id": "rested_ok", "kind": "text", "text": "You wake refreshed." }
        ]
        """,
        extraJson: """
        [
          {
            "type": "encounter",
            "id": "wolf_pack",
            "name": "Camp Wolves",
            "monsters": [{ "monster": "rules:wolf", "count": "1" }]
          }
        ]
        """);

        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();

        // 1. chance: 1.0 always ambushes; Alden's HP stays at 10 (rest did NOT complete) and chains to ambush_survived.
        CampaignState state1 = CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 5);
        CampaignRunner runner1 = new(set.Rules, state1);
        IReadOnlyList<PlayFact> facts1 = runner1.RunEvent(set.Rules.Find(DefinitionTypes.Event, "camp:dangerous_camp", out _)!, DeterministicRandom.Shared);
        Assert.Contains(facts1.OfType<TextFact>(), t => t.Text == "Wolves spring out of the brush!");
        Assert.Contains(facts1.OfType<TextFact>(), t => t.Text == "You drive off the wolves.");
        Assert.DoesNotContain(facts1.OfType<TextFact>(), t => t.Text == "You wake refreshed.");
        Assert.Equal(10m, state1.Party[0].Tracks["hit_points"].Current);

        // 2. chance: 0.0 never ambushes; rest completes and restores Alden to 20 HP.
        CampaignState state2 = CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 5);
        CampaignRunner runner2 = new(set.Rules, state2);
        IReadOnlyList<PlayFact> facts2 = runner2.RunEvent(set.Rules.Find(DefinitionTypes.Event, "camp:safe_camp", out _)!, DeterministicRandom.Shared);
        Assert.Contains(facts2.OfType<TextFact>(), t => t.Text == "You wake refreshed.");
        Assert.Equal(20m, state2.Party[0].Tracks["hit_points"].Current);
    }

    [Fact]
    public void SecondRulesetClassicSupportsVaultPayAndRestAmbush()
    {
        string modulesRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "modules"));
        using TempModules temp = new();
        temp.Write("art/module.json", """
        {
          "format": 1,
          "id": "art",
          "version": "0.1.0",
          "kind": "assets",
          "title": "Test Art",
          "provenance": "Test fixture.",
          "requires": []
        }
        """);
        temp.Write("classic-gb/module.json", """
        {
          "format": 1,
          "id": "classic-gb",
          "version": "0.1.0",
          "kind": "campaign",
          "title": "Classic Gold Box Test",
          "provenance": "Test fixture.",
          "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }]
        }
        """);
        temp.Write("classic-gb/npcs.json", """
        [
          {
            "type": "npc",
            "id": "alden",
            "character": {
              "name": "Alden",
              "race": "classic:human",
              "creation": "classic:standard",
              "levels": [{ "class": "classic:fighter", "gain": 8 }],
              "experience": 0,
              "attributes": { "str": 15, "dex": 10, "con": 14, "int": 10, "wis": 10, "cha": 10 },
              "tracks": { "hit_points": { "current": 8, "max": 8 }, "spells_1": { "current": 0 }, "spells_2": { "current": 0 }, "spells_3": { "current": 0 }, "spells_4": { "current": 0 }, "spells_5": { "current": 0 } },
              "balances": { "gold": 50 },
              "equipment": [],
              "pack": ["classic:dagger"],
              "conditions": []
            }
          }
        ]
        """);
        temp.Write("classic-gb/campaign.json", """
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "Classic Gold Box",
            "start": { "area": "town", "entry": "start" },
            "party": { "min": 1, "max": 6 },
            "starting_party": ["alden"]
          },
          {
            "type": "area",
            "id": "town",
            "name": "Town",
            "map": [
              "+--+",
              "|  |",
              "+--+"
            ],
            "entries": { "start": { "at": [0, 0], "facing": "north" } }
          },
          {
            "type": "event",
            "id": "bank",
            "kind": "vault",
            "text": "Welcome to the Vault of Phlan."
          },
          {
            "type": "event",
            "id": "gate_fee",
            "kind": "pay",
            "member": "choose",
            "prompt": "Who pays the 5 gold gate fee?",
            "currency": "classic:gold",
            "amount": "5",
            "on_success": "bank"
          }
        ]
        """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(temp.Root, "classic-gb"), [temp.Root, modulesRoot]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 9);
        CampaignRunner runner = new(set.Rules, state);

        runner.RunEvent(set.Rules.Find(DefinitionTypes.Event, "classic-gb:gate_fee", out _)!, DeterministicRandom.Shared);
        runner.Execute("choose 1", DeterministicRandom.Shared);
        Assert.Equal(45m, state.Party[0].Balances["gold"]);
        Assert.NotNull(VaultDomain.StateOf(state.Domains).Open);

        runner.Execute("deposit 1", DeterministicRandom.Shared);
        runner.Execute("deposit-coin 20", DeterministicRandom.Shared);
        Assert.Equal(1, VaultDomain.StateOf(state.Domains).Stored.Count);
        Assert.Equal(20m, VaultDomain.StateOf(state.Domains).Balances["gold"]);
        Assert.Equal(25m, state.Party[0].Balances["gold"]);
    }

    [Fact]
    public void ValidationRejectsMalformedEconomyExchangePayAndRestAmbush()
    {
        using TempModules modules = new();
        WriteFixtureRuleset(modules);
        modules.Write("bad-gb/module.json", """
        {
          "format": 1,
          "id": "bad-gb",
          "version": "0.1.0",
          "kind": "campaign",
          "title": "Bad Gold Box",
          "provenance": "Test fixture.",
          "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }]
        }
        """);
        modules.Write("bad-gb/bad.json", """
        [
          {
            "type": "patch",
            "id": "bad_exchange",
            "target_type": "economy",
            "target": "rules:standard",
            "set": {
              "exchange": { "rules:cp": 0, "rules:gp": 100 }
            }
          },
          {
            "type": "encounter",
            "id": "wolves",
            "name": "Wolves",
            "monsters": [{ "monster": "rules:wolf", "count": "1" }]
          },
          {
            "type": "event",
            "id": "empty_pay",
            "kind": "pay",
            "member": "party"
          },
          {
            "type": "event",
            "id": "bad_pay_pair",
            "kind": "pay",
            "currency": "rules:gp",
            "count": "2"
          }
        ]
        """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "bad-gb"), [modules.Root]);
        Assert.False(set.IsValid);
        Assert.Contains(set.Diagnostics, d => d.Rule == "economy.exchange");

        // The choices domain checks pay events in a set that is otherwise sound.
        modules.Write("bad-gb/bad.json", """
        [
          { "type": "campaign", "id": "main", "name": "Camp", "start": { "area": "camp", "entry": "start" }, "party": { "min": 1, "max": 6 } },
          { "type": "area", "id": "camp", "name": "Camp", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
          { "type": "event", "id": "empty_pay", "kind": "pay", "member": "party" },
          { "type": "event", "id": "bad_pay_pair", "kind": "pay", "currency": "rules:gp", "count": "2" },
          { "type": "event", "id": "bad_pay_member", "kind": "pay", "member": 0, "item": "rules:token" }
        ]
        """);
        ModuleSet pay = ModuleLoader.Load(Path.Combine(modules.Root, "bad-gb"), [modules.Root]);
        Assert.All(pay.Diagnostics, d => Assert.Equal("event.pay", d.Rule));
        Assert.Contains(pay.Diagnostics, d => d.JsonPath == "$[2]" && d.Message.Contains("must request"));
        Assert.Contains(pay.Diagnostics, d => d.JsonPath == "$[3]" && d.Message.Contains("both"));
        Assert.Contains(pay.Diagnostics, d => d.JsonPath == "$[3].count");
        Assert.Contains(pay.Diagnostics, d => d.JsonPath == "$[4].member");

        // The rest domain checks a set that is otherwise sound.
        modules.Write("bad-gb/bad.json", """
        [
          { "type": "campaign", "id": "main", "name": "Camp", "start": { "area": "camp", "entry": "start" }, "party": { "min": 1, "max": 6 } },
          { "type": "area", "id": "camp", "name": "Camp", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
          { "type": "encounter", "id": "wolves", "name": "Wolves", "monsters": [{ "monster": "rules:wolf", "count": "1" }] },
          {
            "type": "event",
            "id": "bad_rest_ambush",
            "kind": "rest",
            "text": "Camp.",
            "tracks": ["rules:hit_points"],
            "ambush": {
              "chance": 1.5,
              "encounter": "bad-gb:wolves"
            }
          }
        ]
        """);
        ModuleSet rest = ModuleLoader.Load(Path.Combine(modules.Root, "bad-gb"), [modules.Root]);
        ModuleDiagnostic ambush = Assert.Single(rest.Diagnostics);
        Assert.Equal(("event.rest", "$[3].ambush.chance"), (ambush.Rule, ambush.JsonPath));
    }
}
