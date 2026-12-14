using System.Text;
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

public sealed class WorldOwnershipAndContainersTests
{
    [Fact]
    public void ShopOwnedContainerTheftAndPurchasedItemOwnership_SurviveSaveLoad()
    {
        using TempModules scratch = new();
        string campDir = WriteOwnershipFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        CampaignRunner runner = StartCampaign(set, seed: 11);

        // 1. Check ownership expression predicates: owner_of, owned_by_party, owned_by_faction.
        runner.Execute("act probe_owners", DeterministicRandom.Shared);
        Assert.Equal("faction:britain", runner.State.Variables["chest_owner"].Text);
        Assert.True(runner.State.Variables["chest_is_britain"].Boolean);
        Assert.False(runner.State.Variables["chest_is_party"].Boolean);
        Assert.True(runner.State.Variables["party_box_is_party"].Boolean);

        // 2. Taking from the shop-owned container with theft_policy="refuse" refuses + emits TheftFact + runs on_theft!
        IReadOnlyList<PlayFact> refusedFacts = runner.Execute("act steal_refused", DeterministicRandom.Shared);
        TheftFact refusedTheft = Assert.Single(refusedFacts.OfType<TheftFact>());
        Assert.True(refusedTheft.Refused);
        Assert.Equal("object", refusedTheft.SourceKind);
        Assert.Equal("locked_stock", refusedTheft.SourceId);
        Assert.Equal("faction:britain", refusedTheft.Owner);
        Assert.Contains(refusedFacts, f => f is RefusedFact);
        Assert.Equal(1m, runner.State.Variables["theft_alarms"].Number);
        Assert.Empty(runner.State.Inventory.Copies);

        // 3. Taking from the shop-owned container with theft_policy="allow" moves item (carrying shop owner), emits TheftFact, and runs on_theft.
        IReadOnlyList<PlayFact> takenFacts = runner.Execute("act steal_counter", DeterministicRandom.Shared);
        TheftFact allowedTheft = Assert.Single(takenFacts.OfType<TheftFact>());
        Assert.False(allowedTheft.Refused);
        Assert.Equal("actor:smith", allowedTheft.Owner);
        Assert.Equal(2m, runner.State.Variables["theft_alarms"].Number);
        ItemCopy stolen = Assert.Single(runner.State.Inventory.Copies);
        Assert.Equal("iron_blade", stolen.Item.Id);
        Assert.Equal("actor:smith", stolen.Owner);

        // 4. Buying from the shop grants a copy owned by "party", while stolen stays owned by "actor:smith".
        runner.Execute("act open_shop", DeterministicRandom.Shared);
        runner.Execute("buy 1", DeterministicRandom.Shared);
        runner.Execute("leave", DeterministicRandom.Shared);

        runner.Execute("act probe_owners", DeterministicRandom.Shared);
        Assert.Equal(1m, runner.State.Variables["party_owned_blades"].Number);
        Assert.Equal(1m, runner.State.Variables["stolen_blades"].Number);

        // 5. Save and reload: per-copy owners AND emptied counter chest persist cleanly!
        string saveJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState restoredState = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "ownership.json", set, problems)!;
        Assert.Empty(problems);

        CampaignRunner restored = new(set.Rules!, restoredState);
        restored.Execute("act probe_owners", DeterministicRandom.Shared);
        Assert.Equal(1m, restored.State.Variables["party_owned_blades"].Number);
        Assert.Equal(1m, restored.State.Variables["stolen_blades"].Number);

        // Counter chest is still empty after reload.
        IReadOnlyList<PlayFact> retryFacts = restored.Execute("act steal_counter", DeterministicRandom.Shared);
        Assert.DoesNotContain(retryFacts, f => f is TheftFact);
        Assert.Contains(retryFacts.OfType<TextFact>(), t => t.Text.Contains("no matching item"));
    }

    [Fact]
    public void PackToContainerSaveLoadBackToPack_PreservesItemStatesAndOwners()
    {
        using TempModules scratch = new();
        string campDir = WriteOwnershipFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        CampaignRunner runner = StartCampaign(set, seed: 17);
        Definition wandDef = set.Rules!.Find(DefinitionTypes.Item, "own-rules:spark_wand", out _)!;

        // Place a charged, unidentified, party-owned wand into the pack.
        ItemCopy original = ItemCopy.Default(wandDef, identified: false).WithCharges(3).WithOwner("party");
        runner.Packs.Stow(runner.State, original);
        Assert.Single(runner.State.Inventory.Copies);

        // 1. Transfer pack -> party_box (world container object).
        runner.Execute("act stow_to_box", DeterministicRandom.Shared);
        Assert.Empty(runner.State.Inventory.Copies);

        // 2. Save & load while the wand rests inside party_box.
        string saveJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState restoredState = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "container-roundtrip.json", set, problems)!;
        Assert.Empty(problems);

        // 3. Transfer party_box -> pack after reload and verify exact copy state + owner survived!
        CampaignRunner restored = new(set.Rules!, restoredState);
        restored.Execute("act take_from_box", DeterministicRandom.Shared);
        ItemCopy returned = Assert.Single(restored.State.Inventory.Copies);
        Assert.Equal(wandDef, returned.Item);
        Assert.False(returned.Identified);
        Assert.Equal(3, returned.Charges);
        Assert.Equal("party", returned.Owner);
        Assert.Equal(original, returned);
    }

    private static CampaignRunner StartCampaign(ModuleSet set, ulong seed)
    {
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static string WriteOwnershipFixture(TempModules scratch)
    {
        scratch.Module("own-rules", "ruleset");
        scratch.Write("own-rules/rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "Hit Points", "min": 0, "max": "20" },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "item", "id": "iron_blade", "name": "Iron Blade", "kind": "weapon", "cost": 10, "currency": "gold", "weight": 2 },
              { "type": "item", "id": "spark_wand", "name": "Spark Wand", "unknown_name": "Carved Wand", "kind": "consumable", "cost": 25, "currency": "gold", "weight": 1, "charges": 5, "use": { "operations": [{ "op": "heal", "track": "hp", "amount": "1" }] } },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "scout", "name": "Scout", "levels": [{ "xp": 0 }] }
            ]
            """);

        scratch.Module("own-art", "assets");
        string campDir = scratch.Module("own-camp", "campaign", requires: """{ "id": "own-rules", "version": "^0.1.0" }, { "id": "own-art", "version": "^0.1.0" }""");

        scratch.Write("own-camp/campaign.json", """
            [
              { "type": "variable", "id": "chest_owner", "value_type": "text", "initial": "''" },
              { "type": "variable", "id": "chest_is_britain", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "chest_is_party", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "party_box_is_party", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "party_owned_blades", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "stolen_blades", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "theft_alarms", "value_type": "number", "initial": "0" },
              {
                "type": "npc",
                "id": "avatar",
                "character": {
                  "name": "Avatar",
                  "creation": "own-rules:standard",
                  "levels": [{ "class": "own-rules:scout", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gold": 100 },
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "event",
                "id": "theft_alarm",
                "kind": "set",
                "variable": "theft_alarms",
                "value": "campaign.var.theft_alarms + 1"
              },
              {
                "type": "event",
                "id": "probe_owners",
                "kind": "set",
                "variable": "chest_owner",
                "value": "owner_of('object:locked_stock')",
                "next": "probe_2"
              },
              { "type": "event", "id": "probe_2", "kind": "set", "variable": "chest_is_britain", "value": "owned_by_faction('locked_stock', 'britain')", "next": "probe_3" },
              { "type": "event", "id": "probe_3", "kind": "set", "variable": "chest_is_party", "value": "owned_by_party('locked_stock')", "next": "probe_4" },
              { "type": "event", "id": "probe_4", "kind": "set", "variable": "party_box_is_party", "value": "owned_by_party('party_box')", "next": "probe_5" },
              { "type": "event", "id": "probe_5", "kind": "set", "variable": "party_owned_blades", "value": "carried(item.id == 'iron_blade' and item.owner == 'party')", "next": "probe_6" },
              { "type": "event", "id": "probe_6", "kind": "set", "variable": "stolen_blades", "value": "carried(item.id == 'iron_blade' and item.owner == 'actor:smith')" },
              {
                "type": "event",
                "id": "steal_refused",
                "kind": "effect",
                "member": 1,
                "operations": [{ "op": "transfer_item", "from": "object:locked_stock", "to": "pack", "item": "own-rules:iron_blade" }]
              },
              {
                "type": "event",
                "id": "steal_counter",
                "kind": "effect",
                "member": 1,
                "operations": [{ "op": "transfer_item", "from": "object:counter_chest", "to": "pack", "item": "own-rules:iron_blade" }]
              },
              {
                "type": "event",
                "id": "stow_to_box",
                "kind": "effect",
                "member": 1,
                "operations": [{ "op": "transfer_item", "from": "pack", "to": "object:party_box", "item": "own-rules:spark_wand" }]
              },
              {
                "type": "event",
                "id": "take_from_box",
                "kind": "effect",
                "member": 1,
                "operations": [{ "op": "transfer_item", "from": "object:party_box", "to": "pack", "item": "own-rules:spark_wand" }]
              },
              {
                "type": "event",
                "id": "open_shop",
                "kind": "shop",
                "text": "Fine steel for sale.",
                "owner": "actor:smith",
                "items": [{ "item": "own-rules:iron_blade" }]
              },
              {
                "type": "area",
                "id": "smithy",
                "name": "Britain Smithy",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "objects": [
                  {
                    "id": "locked_stock",
                    "name": "Locked Stock Chest",
                    "at": [1, 0],
                    "owner": "faction:britain",
                    "theft_policy": "refuse",
                    "on_theft": "theft_alarm",
                    "container": { "spaces": 8 },
                    "items": ["own-rules:iron_blade"]
                  },
                  {
                    "id": "counter_chest",
                    "name": "Counter Chest",
                    "at": [1, 0],
                    "owner": "actor:smith",
                    "theft_policy": "allow",
                    "on_theft": "theft_alarm",
                    "container": { "spaces": 8 },
                    "items": ["own-rules:iron_blade"]
                  },
                  {
                    "id": "party_box",
                    "name": "Travel Chest",
                    "at": [0, 0],
                    "owner": "party",
                    "container": { "spaces": 8 }
                  }
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "own_camp",
                "name": "Ownership Test",
                "start": { "area": "smithy", "entry": "start" },
                "party": { "min": 1, "max": 2 },
                "starting_party": ["avatar"],
                "actions": [
                  { "id": "probe_owners", "label": "Probe", "event": "probe_owners" },
                  { "id": "steal_refused", "label": "Steal Refused", "event": "steal_refused" },
                  { "id": "steal_counter", "label": "Steal Counter", "event": "steal_counter" },
                  { "id": "stow_to_box", "label": "Stow", "event": "stow_to_box" },
                  { "id": "take_from_box", "label": "Take", "event": "take_from_box" },
                  { "id": "open_shop", "label": "Shop", "event": "open_shop" }
                ]
              }
            ]
            """);
        return campDir;
    }
}
