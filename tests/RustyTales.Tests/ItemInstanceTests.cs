using RustyTales.Core.Domains;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using static RustyTales.Tests.TempModules;

namespace RustyTales.Tests;

public sealed class ItemInstanceTests
{
    [Fact]
    public void UnidentifiedLootClassIdentifyShopTempleAndSaveRoundTripPreserveItemState()
    {
        using TempModules modules = new();
        WriteFixtureRuleset(modules);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("tale/module.json", """
            { "format": 1, "id": "tale", "kind": "campaign", "version": "0.1.0", "title": "Item State Tale",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("tale/campaign.json", """
            { "type": "campaign", "id": "tale", "name": "Item State Tale",
              "intro": "loot",
              "start": { "area": "hall", "entry": "in" }, "party": { "min": 2, "max": 2 } }
            """);
        modules.Write("tale/hall.json", """
            { "type": "area", "id": "hall", "name": "Hall",
              "map": ["+--+--+--+", "|        |", "+--+--+--+"],
              "cells": [
                { "at": [0, 0], "event": "loot", "once": true },
                { "at": [1, 0], "event": "shop" },
                { "at": [2, 0], "event": "temple" }
              ],
              "entries": { "in": { "at": [0, 0], "facing": "east" } } }
            """);
        modules.Write("tale/events.json", """
            [
              {
                "type": "event", "id": "loot", "kind": "treasure",
                "currency": "rules:gold", "amount": "500",
                "items": ["rules:spark_wand", "rules:cursed_band", "rules:plain_staff"],
                "unidentified": true,
                "next": "extra_gift"
              },
              {
                "type": "event", "id": "extra_gift", "kind": "give",
                "item": "rules:spark_wand", "count": 1, "unidentified": true
              },
              {
                "type": "event", "id": "shop", "kind": "shop",
                "text": "Trading post.",
                "identify_fraction": 0.5,
                "uncurse_fraction": 0.5,
                "items": [{ "item": "rules:plain_staff" }]
              },
              {
                "type": "event", "id": "temple", "kind": "temple",
                "text": "Sanctuary.",
                "services": [
                  { "label": "Identify Gear", "cost": "25", "currency": "rules:gold", "operations": [{ "op": "identify" }] },
                  { "label": "Lift Curse", "cost": "50", "currency": "rules:gold", "operations": [{ "op": "uncurse" }] }
                ]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;

        List<ModuleDiagnostic> problems = [];
        Character scholar = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Mirek", "rules:scholar", null, Attributes: new Dictionary<string, decimal> { ["mind"] = 18 }),
            new DiceRoller(DeterministicRandom.Shared, 1, "test.scholar"),
            problems)!;
        Character guard = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Bram", "rules:guard", null, Attributes: new Dictionary<string, decimal> { ["mind"] = 10 }),
            new DiceRoller(DeterministicRandom.Shared, 2, "test.guard"),
            problems)!;
        Assert.Empty(problems);

        CampaignState state = CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "tale", out _)!, [scholar, guard], 42);
        CampaignRunner runner = new(rules, state);
        List<PlayFact> intro = runner.Begin(DeterministicRandom.Shared);

        // Treasure & give with unidentified: true hide unknown_name items, while plain_staff has no unknown_name.
        TreasureFact treasure = Assert.Single(intro.OfType<TreasureFact>());
        Assert.Equal(["?Wand", "?Ring", "Plain Staff"], treasure.Items);
        ItemsFact gift = Assert.Single(intro.OfType<ItemsFact>());
        Assert.Contains("?Wand", gift.Describe());

        Assert.Equal(4, state.Inventory.Count);
        Assert.False(state.Inventory.CopyAt(0)!.Identified);
        Assert.False(state.Inventory.CopyAt(1)!.Identified);
        Assert.True(state.Inventory.CopyAt(1)!.Cursed);
        Assert.True(state.Inventory.CopyAt(2)!.Identified);
        Assert.False(state.Inventory.CopyAt(3)!.Identified);

        // Save/load preserves non-default state as objects and default plain_staff as a bare string!
        string saveJson = SaveFile.ToJson(state, set);
        using (JsonDocument doc = JsonDocument.Parse(saveJson))
        {
            JsonElement inv = doc.RootElement.GetProperty("sections").GetProperty("pack").GetProperty("state").GetProperty("cells");
            Assert.Equal(JsonValueKind.Object, inv[0].ValueKind);
            Assert.False(inv[0].GetProperty("state").GetProperty("identified").GetBoolean());
            Assert.Equal(JsonValueKind.String, inv[2].ValueKind);
            Assert.Equal("rules:plain_staff", inv[2].GetString());
        }

        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restored = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "save.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        Assert.False(restored.Inventory.CopyAt(0)!.Identified);
        Assert.True(restored.Inventory.CopyAt(1)!.Cursed);
        Assert.Equal(2, restored.Inventory.CopyAt(0)!.Charges);

        CampaignRunner resumed = new(rules, restored);

        // Guard has no identify check; scholar does and identifies pack/1 deterministically.
        List<PlayFact> guardFail = resumed.Execute("identify 2 pack/1", DeterministicRandom.Shared);
        Assert.Single(guardFail.OfType<RefusedFact>());

        List<PlayFact> scholarIdentify = resumed.Execute("identify 1 pack/1", DeterministicRandom.Shared);
        Assert.Single(scholarIdentify.OfType<SceneCheckFact>());
        ItemIdentifiedFact identified = Assert.Single(scholarIdentify.OfType<ItemIdentifiedFact>());
        Assert.Equal("Spark Wand", identified.Item.Name);
        Assert.Equal("?Wand", identified.UnknownName);
        Assert.True(restored.Inventory.CopyAt(0)!.Identified);

        // Move to shop: shop lists identify <n> and uncurse <n>, and identifies pack/2 (?Ring -> Cursed Band).
        List<PlayFact> atShop = resumed.Execute("forward", DeterministicRandom.Shared);
        ShopFact shop = Assert.Single(atShop.OfType<ShopFact>());
        Assert.True(shop.CanIdentify);
        Assert.True(shop.CanUncurse);
        Assert.Contains("identify <n>", shop.Describe());
        Assert.Contains("uncurse <n>", shop.Describe());
        Assert.Equal("?Ring", shop.Carried[1].DisplayName);

        List<PlayFact> shopId = resumed.Execute("identify 2", DeterministicRandom.Shared);
        ItemIdentifiedFact shopIdentified = Assert.Single(shopId.OfType<ItemIdentifiedFact>());
        Assert.Equal("Cursed Band", shopIdentified.Item.Name);
        Assert.True(restored.Inventory.CopyAt(1)!.Identified);
        resumed.Execute("leave", DeterministicRandom.Shared);

        // Move to temple: temple Identify Gear identifies pack/4 (?Wand) and Lift Curse uncurses Cursed Band.
        resumed.Execute("forward", DeterministicRandom.Shared);
        List<PlayFact> templeId = resumed.Execute("serve 1 1", DeterministicRandom.Shared);
        Assert.Single(templeId.OfType<ItemIdentifiedFact>());
        Assert.True(restored.Inventory.CopyAt(3)!.Identified);

        List<PlayFact> templeUncurse = resumed.Execute("serve 2 1", DeterministicRandom.Shared);
        Assert.Single(templeUncurse.OfType<ItemUncursedFact>());
        Assert.False(restored.Inventory.CopyAt(1)!.Cursed);
    }

    [Fact]
    public void CursedEquippedItemBlocksRemovalSwapDiscardAndSaleUntilUncursed()
    {
        using TempModules modules = new();
        WriteFixtureRuleset(modules);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("tale/module.json", """
            { "format": 1, "id": "tale", "kind": "campaign", "version": "0.1.0", "title": "Curse Lock Tale",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("tale/campaign.json", """
            { "type": "campaign", "id": "tale", "name": "Curse Lock Tale",
              "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 1 } }
            """);
        modules.Write("tale/hall.json", """
            { "type": "area", "id": "hall", "name": "Hall",
              "map": ["+--+--+", "|     |", "+--+--+"],
              "cells": [{ "at": [1, 0], "event": "shop" }],
              "entries": { "in": { "at": [0, 0], "facing": "east" } } }
            """);
        modules.Write("tale/shop.json", """
            { "type": "event", "id": "shop", "kind": "shop", "text": "Trading post.",
              "uncurse_fraction": 0.5,
              "items": [{ "item": "rules:plain_staff" }] }
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;

        List<ModuleDiagnostic> problems = [];
        Character guard = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Bram", "rules:guard", null, Attributes: new Dictionary<string, decimal> { ["mind"] = 10 }),
            new DiceRoller(DeterministicRandom.Shared, 1, "test.guard"),
            problems)!;
        Assert.Empty(problems);
        guard.Balances["gold"] = 200;

        Definition cursedBand = rules.Find(DefinitionTypes.Item, "rules:cursed_band", out _)!;
        Definition safeBand = rules.Find(DefinitionTypes.Item, "rules:safe_band", out _)!;
        guard.Equipment.Add(ItemCopy.Default(cursedBand));
        guard.Pack.Add(ItemCopy.Default(safeBand));

        CampaignState state = CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "tale", out _)!, [guard], 11);
        guard = state.Party[0];
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Equipped cursed band refuses unequip, move to pack, swapping safe_band onto its slot, and discard.
        Assert.Contains("cursed", Assert.Single(runner.Execute("unequip 1 rules:cursed_band", DeterministicRandom.Shared).OfType<RefusedFact>()).Reason);
        Assert.Contains("cursed", Assert.Single(runner.Execute("move 1/ring pack", DeterministicRandom.Shared).OfType<RefusedFact>()).Reason);
        Assert.Contains("cursed", Assert.Single(runner.Execute("move pack/1 1/ring", DeterministicRandom.Shared).OfType<RefusedFact>()).Reason);
        Assert.Contains("cursed", Assert.Single(runner.Execute("discard 1/ring", DeterministicRandom.Shared).OfType<RefusedFact>()).Reason);

        // CharacterFile round-trip keeps the cursed state on equipment.
        string charJson = CharacterFile.ToJson(guard);
        List<ModuleDiagnostic> charProblems = [];
        Character reloaded = CharacterFile.Read(JsonDocument.Parse(charJson).RootElement, "bram.json", "$", set, charProblems)!;
        Assert.Empty(charProblems);
        Assert.True(reloaded.Equipment.CopyAt(0).Cursed);

        // At shop: selling the equipped cursed item is refused, uncursing succeeds, then selling/unequipping works!
        List<PlayFact> atShop = runner.Execute("forward", DeterministicRandom.Shared);
        ShopFact shop = Assert.Single(atShop.OfType<ShopFact>());
        ShopOffer cursedOffer = shop.Carried.Single(offer => offer.Item == cursedBand);
        Assert.False(cursedOffer.Sellable);
        Assert.Contains("cursed", cursedOffer.RefusalReason);
        Assert.Single(runner.Execute($"sell {cursedOffer.Number}", DeterministicRandom.Shared).OfType<RefusedFact>());

        List<PlayFact> uncursed = runner.Execute($"uncurse {cursedOffer.Number}", DeterministicRandom.Shared);
        Assert.Single(uncursed.OfType<ItemUncursedFact>());
        Assert.False(guard.Equipment.CopyAt(0).Cursed);
        runner.Execute("leave", DeterministicRandom.Shared);

        // Now unequip succeeds cleanly!
        List<PlayFact> unequipped = runner.Execute("unequip 1 rules:cursed_band", DeterministicRandom.Shared);
        Assert.Single(unequipped.OfType<EquipmentFact>());
        Assert.Empty(guard.Equipment);
    }

    [Fact]
    public void InCombatItemUseTracksChargesDecaySharedPackSaveContinuationAndPostCombatSync()
    {
        using TempModules modules = new();
        WriteFixtureRuleset(modules);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("tale/module.json", """
            { "format": 1, "id": "tale", "kind": "campaign", "version": "0.1.0", "title": "Combat Items Tale",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("tale/campaign.json", """
            { "type": "campaign", "id": "tale", "name": "Combat Items Tale",
              "start": { "area": "hall", "entry": "in" }, "party": { "min": 2, "max": 2 } }
            """);
        modules.Write("tale/hall.json", """
            { "type": "area", "id": "hall", "name": "Hall",
              "map": ["+--+--+", "|     |", "+--+--+"],
              "cells": [{ "at": [1, 0], "event": "fight", "once": true }],
              "entries": { "in": { "at": [0, 0], "facing": "east" } } }
            """);
        modules.Write("tale/fight.json", """
            [
              { "type": "encounter", "id": "slime_pack", "name": "Slime", "members": [{ "character": "rules:slime", "count": "1" }] },
              { "type": "event", "id": "fight", "kind": "combat", "encounter": "slime_pack", "combat": "rules:standard" }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;

        List<ModuleDiagnostic> problems = [];
        Character hero1 = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Kael", "rules:guard", null, Attributes: new Dictionary<string, decimal> { ["mind"] = 14 }),
            new DiceRoller(DeterministicRandom.Shared, 1, "test.h1"),
            problems)!;
        Character hero2 = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Lyra", "rules:guard", null, Attributes: new Dictionary<string, decimal> { ["mind"] = 12 }),
            new DiceRoller(DeterministicRandom.Shared, 2, "test.h2"),
            problems)!;
        Assert.Empty(problems);
        hero1.Tracks["hp"].Current = 12;
        hero1.Tracks["hp"].Max = 20;
        hero2.Tracks["hp"].Current = 15;
        hero2.Tracks["hp"].Max = 20;

        Definition decayingStaff = rules.Find(DefinitionTypes.Item, "rules:decaying_staff", out _)!;
        Definition plainStaff = rules.Find(DefinitionTypes.Item, "rules:plain_staff", out _)!;
        Definition sparkWand = rules.Find(DefinitionTypes.Item, "rules:spark_wand", out _)!;
        Definition combatTonic = rules.Find(DefinitionTypes.Item, "rules:combat_tonic", out _)!;
        Definition cursedBand = rules.Find(DefinitionTypes.Item, "rules:cursed_band", out _)!;

        // Hero 1 equips decaying_staff + cursed_band (to prove SyncParty preserves cursed state too!).
        hero1.Equipment.Add(ItemCopy.Default(decayingStaff));
        hero1.Equipment.Add(ItemCopy.Default(cursedBand));

        CampaignState state = CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "tale", out _)!, [hero1, hero2], 99);
        // Shared pack holds: identified spark_wand (2 charges), identified combat_tonic (single-use), and an unidentified spark_wand.
        state.Inventory.Add(ItemCopy.Default(sparkWand));
        state.Inventory.Add(ItemCopy.Default(combatTonic));
        state.Inventory.Add(ItemCopy.Default(sparkWand, identified: false));

        CampaignRunner runner = new(rules, state) { DefaultCombatControl = CombatControlMode.Manual };
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("forward", DeterministicRandom.Shared);

        CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Equal(CombatPhase.AwaitingAction, obs.Phase);
        CombatDecision decision1 = obs.PendingDecision!;

        // Unidentified wand must NOT appear as a combat choice; identified wand, tonic, and decaying_staff MUST appear!
        Assert.Single(decision1.Actions, action => action.ItemId == "rules:spark_wand" && action.ItemCharges == 2);
        CombatActionChoice staffChoice = Assert.Single(decision1.Actions, action => action.ItemId == "rules:decaying_staff");
        CombatActionChoice tonicChoice = Assert.Single(decision1.Actions, action => action.ItemId == "rules:combat_tonic");
        string enemyId = staffChoice.Targets[0].Id;

        // Hero 1 invokes decaying_staff (100% decay_chance -> decays into plain_staff immediately).
        CampaignCombatCommandResult step1 = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(decision1.ActorId, staffChoice.Id, [enemyId]),
            DeterministicRandom.Shared);
        Assert.True(step1.Accepted);
        Assert.Contains(step1.Observation.Facts, fact => fact.Kind == "item_decay" && fact.Describe().Contains("Plain Staff"));

        // Save and reload mid-combat!
        string midSave = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restoredState = SaveFile.Read(Encoding.UTF8.GetBytes(midSave), "mid-combat.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        CampaignRunner resumed = new(rules, restoredState) { DefaultCombatControl = CombatControlMode.Manual };

        // Hero 2's turn after reload: uses shared combat_tonic on Hero 1, consuming it from the shared pack.
        CombatObservation obs2 = resumed.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Equal(CombatPhase.AwaitingAction, obs2.Phase);
        CombatDecision decision2 = obs2.PendingDecision!;
        CombatActionChoice tonic2 = Assert.Single(decision2.Actions, action => action.ItemId == "rules:combat_tonic");
        string hero1Id = tonic2.Targets.Single(t => t.Name == "Kael").Id;
        CampaignCombatCommandResult step2 = resumed.Fights.SubmitCombat(
            new CombatCommand.UseAction(decision2.ActorId, tonic2.Id, [hero1Id]),
            DeterministicRandom.Shared);
        Assert.True(step2.Accepted);

        // Next turn for Hero 1: decaying_staff is gone (decayed), combat_tonic is gone (consumed by Hero 2),
        // and spark_wand has 2 charges. Use spark_wand to finish off the slime!
        CombatObservation obs3 = step2.Observation;
        Assert.Equal(CombatPhase.AwaitingAction, obs3.Phase);
        CombatDecision decision3 = obs3.PendingDecision!;
        Assert.DoesNotContain(decision3.Actions, action => action.ItemId == "rules:decaying_staff");
        Assert.DoesNotContain(decision3.Actions, action => action.ItemId == "rules:combat_tonic");
        CombatActionChoice wandChoice = Assert.Single(decision3.Actions, action => action.ItemId == "rules:spark_wand" && action.ItemCharges == 2);
        CampaignCombatCommandResult step3 = resumed.Fights.SubmitCombat(
            new CombatCommand.UseAction(decision3.ActorId, wandChoice.Id, [wandChoice.Targets[0].Id]),
            DeterministicRandom.Shared);
        Assert.True(step3.Accepted);
        Assert.Equal(CombatPhase.Ended, step3.Observation.Phase);
        Assert.Null(restoredState.PendingCombat);

        // Post-combat sync check:
        // 1. Hero 1's decaying_staff decayed into plain_staff, and cursed_band is STILL cursed!
        Assert.Equal(plainStaff, restoredState.Party[0].Equipment[0]);
        Assert.Equal(cursedBand, restoredState.Party[0].Equipment[1]);
        Assert.True(restoredState.Party[0].Equipment.CopyAt(1).Cursed);
        // 2. Shared pack: spark_wand has 1 charge left, combat_tonic was removed (null), unidentified wand untouched!
        Assert.Equal(1, restoredState.Inventory.CopyAt(0)!.Charges);
        Assert.Null(restoredState.Inventory.CopyAt(1));
        Assert.False(restoredState.Inventory.CopyAt(2)!.Identified);
        Assert.Equal(2, restoredState.Inventory.CopyAt(2)!.Charges);
    }

    [Fact]
    public void ClassicRulesetExtensionWandWorksInCombatAndSyncsCharges()
    {
        using TempModules modules = new();
        modules.Write("wands/module.json", """
            { "format": 1, "id": "wands", "kind": "extension", "version": "0.1.0", "title": "Classic Wands",
              "requires": [{ "id": "classic", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("wands/wand.json", """
            {
              "type": "item", "id": "wand_of_missiles", "name": "Wand of Missiles",
              "kind": "misc", "cost": 100, "currency": "classic:gold", "weight": 1,
              "unknown_name": "?Wand",
              "charges": 2,
              "combat_use": { "spell": "classic:magic_missile" }
            }
            """);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("tale/module.json", """
            { "format": 1, "id": "tale", "kind": "campaign", "version": "0.1.0", "title": "Wand Tale",
              "requires": [
                { "id": "classic", "version": "^0.1.0" },
                { "id": "wands", "version": "^0.1.0" },
                { "id": "art", "version": "^0.1.0" }
              ], "provenance": "Test" }
            """);
        modules.Write("tale/campaign.json", """
            { "type": "campaign", "id": "tale", "name": "Wand Tale",
              "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 1 } }
            """);
        modules.Write("tale/hall.json", """
            { "type": "area", "id": "hall", "name": "Hall",
              "map": ["+--+--+", "|     |", "+--+--+"],
              "cells": [{ "at": [1, 0], "event": "fight", "once": true }],
              "entries": { "in": { "at": [0, 0], "facing": "east" } } }
            """);
        modules.Write("tale/fight.json", """
            [
              { "type": "encounter", "id": "ogre_pack", "name": "Ogre", "members": [{ "character": "classic:ogre", "count": "1" }] },
              { "type": "event", "id": "fight", "kind": "combat", "encounter": "ogre_pack", "combat": "classic:standard",
                "party_start": [3, 2], "enemies_start": [6, 2] }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root, Path.Combine(RepoRoot, "modules")]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;

        List<ModuleDiagnostic> problems = [];
        Character fighter = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Alden", "classic:fighter", "classic:human", Attributes: new Dictionary<string, decimal>
            {
                ["str"] = 14, ["dex"] = 12, ["con"] = 12, ["int"] = 10, ["wis"] = 10, ["cha"] = 10,
            }),
            new DiceRoller(DeterministicRandom.Shared, 7, "test.fighter"),
            problems)!;
        Assert.Empty(problems);

        Definition wand = rules.Find(DefinitionTypes.Item, "wands:wand_of_missiles", out _)!;
        CampaignState state = CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "tale", out _)!, [fighter], 7);
        state.Inventory.Add(ItemCopy.Default(wand));

        // Fighter has no spell slots, yet can fire Wand of Missiles in manual combat.
        CampaignRunner runner = new(rules, state) { DefaultCombatControl = CombatControlMode.Manual };
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("forward", DeterministicRandom.Shared);

        CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Equal(CombatPhase.AwaitingAction, obs.Phase);
        CombatActionChoice wandChoice = Assert.Single(obs.PendingDecision!.Actions, action => action.ItemId == "wands:wand_of_missiles");
        Assert.Equal(2, wandChoice.ItemCharges);

        CampaignCombatCommandResult fire = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(obs.PendingDecision.ActorId, wandChoice.Id, [wandChoice.Targets[0].Id]),
            DeterministicRandom.Shared);
        Assert.True(fire.Accepted);
        Assert.Contains(fire.Observation.Facts, fact => fact.Kind == "action" && fact.Describe().Contains("Wand of Missiles"));

        // Verify charge decremented (either in live combat or synced back if the goblin died in 1 shot).
        if (fire.Observation.Phase == CombatPhase.Ended)
        {
            Assert.Equal(1, state.Inventory.CopyAt(0)!.Charges);
        }
        else
        {
            CombatActionChoice? nextWand = fire.Observation.PendingDecision?.Actions.FirstOrDefault(action => action.ItemId == "wands:wand_of_missiles");
            if (nextWand is not null)
            {
                Assert.Equal(1, nextWand.ItemCharges);
            }
        }
    }

    [Fact]
    public void ItemAndShopValidationRejectsInvalidChargesDecayCombatUseAndFractions()
    {
        using TempModules modules = new();
        WriteFixtureRuleset(modules);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("bad/module.json", """
            { "format": 1, "id": "bad", "kind": "campaign", "version": "0.1.0", "title": "Bad Items",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("bad/campaign.json", """
            { "type": "campaign", "id": "bad", "name": "Bad",
              "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 1 } }
            """);
        modules.Write("bad/hall.json", """
            { "type": "area", "id": "hall", "name": "Hall",
              "map": ["+--+", "|  |", "+--+"],
              "entries": { "in": { "at": [0, 0], "facing": "east" } } }
            """);
        modules.Write("bad/items.json", """
            [
              { "type": "item", "id": "zero_charges", "name": "Zero", "kind": "misc", "cost": 1, "currency": "rules:gold", "weight": 1, "charges": 0 },
              { "type": "item", "id": "bad_decay", "name": "Bad Decay", "kind": "misc", "cost": 1, "currency": "rules:gold", "weight": 1, "decay_chance": 1.5 },
              { "type": "item", "id": "both_combat", "name": "Both", "kind": "misc", "cost": 1, "currency": "rules:gold", "weight": 1,
                "combat_use": { "spell": "rules:spark", "action": { "action": "rules:strike", "damage": "1" } } },
              { "type": "event", "id": "bad_shop", "kind": "shop", "text": "Bad", "identify_fraction": 2, "uncurse_fraction": -0.1, "items": [] }
            ]
            """);

        ModuleSet readerBad = ModuleLoader.Load(Path.Combine(modules.Root, "bad"), [modules.Root]);
        Assert.Contains(readerBad.Diagnostics, d => d.Rule == "item.charges" && d.JsonPath!.EndsWith(".charges", StringComparison.Ordinal));
        Assert.Contains(readerBad.Diagnostics, d => d.Rule == "item.decay-chance" && d.JsonPath!.EndsWith(".decay_chance", StringComparison.Ordinal));
        Assert.Contains(readerBad.Diagnostics, d => d.Rule == "item.combat-use" && d.JsonPath!.EndsWith(".combat_use", StringComparison.Ordinal));
        Assert.Contains(readerBad.Diagnostics, d => d.Rule == "event.shop.identify" && d.JsonPath!.EndsWith(".identify_fraction", StringComparison.Ordinal));
        Assert.Contains(readerBad.Diagnostics, d => d.Rule == "event.shop.uncurse" && d.JsonPath!.EndsWith(".uncurse_fraction", StringComparison.Ordinal));

        modules.Write("bad/items.json", """
            [
              { "type": "item", "id": "unused_charges", "name": "Unused", "kind": "misc", "cost": 1, "currency": "rules:gold", "weight": 1, "charges": 3 },
              { "type": "item", "id": "field_only_combat", "name": "Field Only", "kind": "misc", "cost": 1, "currency": "rules:gold", "weight": 1,
                "combat_use": { "spell": "rules:inspect_spell" } }
            ]
            """);

        ModuleSet ruleBad = ModuleLoader.Load(Path.Combine(modules.Root, "bad"), [modules.Root]);
        Assert.Contains(ruleBad.Diagnostics, d => d.Rule == "item.charges" && d.JsonPath!.EndsWith(".charges", StringComparison.Ordinal));
        Assert.Contains(ruleBad.Diagnostics, d => d.Rule == "item.combat-use" && d.JsonPath!.EndsWith(".combat_use.spell", StringComparison.Ordinal));
    }

    [Fact]
    public void CharacterExportAndImportPreservesPerCopyEquipmentState()
    {
        using TempModules modules = new();
        WriteFixtureRuleset(modules);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("tale/module.json", """
            { "format": 1, "id": "tale", "kind": "campaign", "version": "0.1.0", "title": "Import Equipment Tale",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("tale/campaign.json", """
            { "type": "campaign", "id": "tale", "name": "Import Equipment Tale",
              "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 1 } }
            """);
        modules.Write("tale/hall.json", """
            { "type": "area", "id": "hall", "name": "Hall",
              "map": ["+--+", "|  |", "+--+"],
              "entries": { "in": { "at": [0, 0], "facing": "east" } } }
            """);
        modules.Write("tale/items.json", """
            [
              {
                "type": "item", "id": "charged_staff", "name": "Charged Staff", "kind": "weapon",
                "unknown_name": "?Staff", "cost": 120, "currency": "rules:gold", "weight": 2,
                "charges": 3, "parameters": { "damage": "4" },
                "combat_use": { "spell": "rules:spark" }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;

        List<ModuleDiagnostic> problems = [];
        Character guard = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Sera", "rules:guard", null, Attributes: new Dictionary<string, decimal> { ["mind"] = 12 }),
            new DiceRoller(DeterministicRandom.Shared, 1, "test.guard"),
            problems)!;
        Assert.Empty(problems);

        Definition chargedStaff = rules.Find(DefinitionTypes.Item, "tale:charged_staff", out _)!;
        Definition cursedBand = rules.Find(DefinitionTypes.Item, "rules:cursed_band", out _)!;
        guard.Equipment.Add(ItemCopy.Default(chargedStaff, identified: false).WithCharges(1));
        guard.Equipment.Add(ItemCopy.Default(cursedBand).WithCursed(false));

        string exported = CharacterFile.ToJson(guard);
        using JsonDocument doc = JsonDocument.Parse(exported);
        JsonElement equipmentArray = doc.RootElement.GetProperty("equipment");
        Assert.Equal(2, equipmentArray.GetArrayLength());
        Assert.Equal(JsonValueKind.Object, equipmentArray[0].ValueKind);
        Assert.Equal(JsonValueKind.Object, equipmentArray[1].ValueKind);

        CharacterImportResult imported = CharacterImport.Import(doc.RootElement, "sera.json", set);
        Assert.True(imported.Succeeded, string.Join("; ", imported.Problems.Select(p => p.Message)));
        Character importedChar = imported.Character!;
        Assert.Equal(2, importedChar.Equipment.Count);

        ItemCopy importedStaff = importedChar.Equipment.CopyAt(0);
        Assert.Equal(chargedStaff, importedStaff.Item);
        Assert.False(importedStaff.Identified);
        Assert.False(importedStaff.Cursed);
        Assert.Equal(1, importedStaff.Charges);

        ItemCopy importedBand = importedChar.Equipment.CopyAt(1);
        Assert.Equal(cursedBand, importedBand.Item);
        Assert.True(importedBand.Identified);
        Assert.False(importedBand.Cursed);
        Assert.Null(importedBand.Charges);

        // Bare string entries in older character files still import with item defaults.
        JsonObject legacy = JsonNode.Parse(exported)!.AsObject();
        legacy["equipment"] = new JsonArray("rules:cursed_band");
        using JsonDocument legacyDoc = JsonDocument.Parse(legacy.ToJsonString());
        CharacterImportResult legacyImport = CharacterImport.Import(legacyDoc.RootElement, "legacy.json", set);
        Assert.True(legacyImport.Succeeded);
        ItemCopy legacyBand = Assert.Single(legacyImport.Character!.Equipment.Copies);
        Assert.Equal(cursedBand, legacyBand.Item);
        Assert.True(legacyBand.Cursed);
    }

    [Fact]
    public void EquippedWeaponDecayAndConsumptionRefreshFromItemActionsLiveAndAcrossReload()
    {
        using TempModules modules = new();
        WriteFixtureRuleset(modules);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("tale/module.json", """
            { "format": 1, "id": "tale", "kind": "campaign", "version": "0.1.0", "title": "Weapon Decay Tale",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("tale/campaign.json", """
            { "type": "campaign", "id": "tale", "name": "Weapon Decay Tale",
              "start": { "area": "hall", "entry": "in" }, "party": { "min": 2, "max": 2 } }
            """);
        modules.Write("tale/hall.json", """
            { "type": "area", "id": "hall", "name": "Hall",
              "map": ["+--+--+", "|     |", "+--+--+"],
              "cells": [{ "at": [1, 0], "event": "fight", "once": true }],
              "entries": { "in": { "at": [0, 0], "facing": "east" } } }
            """);
        modules.Write("tale/defs.json", """
            [
              {
                "type": "class", "id": "weapon_master", "name": "Weapon Master",
                "levels": [{ "xp": 0, "hp": "30" }],
                "actions": [
                  { "action": "rules:strike", "from_item": "weapon" },
                  { "action": "rules:mend", "amount": "1" }
                ]
              },
              {
                "type": "item", "id": "heavy_decay_staff", "name": "Heavy Decay Staff", "kind": "weapon",
                "cost": 100, "currency": "rules:gold", "weight": 2,
                "decay_chance": 1, "decay_to": "rules:plain_staff",
                "parameters": { "damage": "7" },
                "combat_use": { "spell": "rules:spark" }
              },
              {
                "type": "item", "id": "fragile_blade", "name": "Fragile Blade", "kind": "weapon",
                "cost": 100, "currency": "rules:gold", "weight": 2,
                "charges": 1,
                "parameters": { "damage": "6" },
                "combat_use": { "spell": "rules:spark" }
              },
              {
                "type": "character", "id": "troll", "name": "Troll",
                "vitals": { "tracks": { "hp": "60" } },
                "stats": { "mind": 3 },
                "combat": { "xp": 50, "actions": [{ "action": "rules:strike", "damage": "1" }] }
              },
              { "type": "encounter", "id": "troll_pack", "name": "Troll", "members": [{ "character": "troll", "count": "1" }] },
              { "type": "event", "id": "fight", "kind": "combat", "encounter": "troll_pack", "combat": "rules:standard" }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;

        List<ModuleDiagnostic> problems = [];
        Character hero1 = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Kael", "tale:weapon_master", null, Attributes: new Dictionary<string, decimal> { ["mind"] = 18 }),
            new DiceRoller(DeterministicRandom.Shared, 1, "test.hero1"),
            problems)!;
        Character hero2 = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Lyra", "tale:weapon_master", null, Attributes: new Dictionary<string, decimal> { ["mind"] = 14 }),
            new DiceRoller(DeterministicRandom.Shared, 2, "test.hero2"),
            problems)!;
        Assert.Empty(problems);

        Definition heavyStaff = rules.Find(DefinitionTypes.Item, "tale:heavy_decay_staff", out _)!;
        Definition fragileBlade = rules.Find(DefinitionTypes.Item, "tale:fragile_blade", out _)!;
        hero1.Equipment.Add(ItemCopy.Default(heavyStaff));
        hero2.Equipment.Add(ItemCopy.Default(fragileBlade));

        CampaignState state = CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "tale", out _)!, [hero1, hero2], 31);
        CampaignRunner runner = new(rules, state) { DefaultCombatControl = CombatControlMode.Manual };
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("forward", DeterministicRandom.Shared);

        // Round 1, Hero 1: initially has Strike (Heavy Decay Staff); invokes its combat_use -> decays into Plain Staff.
        CombatDecision r1Hero1 = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!.PendingDecision!;
        Assert.Contains(r1Hero1.Actions, action => action.Name == "Strike (Heavy Decay Staff)");
        CombatActionChoice staffUse = Assert.Single(r1Hero1.Actions, action => action.ItemId == "tale:heavy_decay_staff");
        CampaignCombatCommandResult afterStaffDecay = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(r1Hero1.ActorId, staffUse.Id, [staffUse.Targets[0].Id]),
            DeterministicRandom.Shared);
        Assert.True(afterStaffDecay.Accepted);

        // Round 1, Hero 2: initially has Strike (Fragile Blade); invokes its 1-charge combat_use -> consumed completely.
        CombatDecision r1Hero2 = afterStaffDecay.Observation.PendingDecision!;
        Assert.Contains(r1Hero2.Actions, action => action.Name == "Strike (Fragile Blade)");
        CombatActionChoice bladeUse = Assert.Single(r1Hero2.Actions, action => action.ItemId == "tale:fragile_blade");
        CampaignCombatCommandResult afterBladeConsume = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(r1Hero2.ActorId, bladeUse.Id, [bladeUse.Targets[0].Id]),
            DeterministicRandom.Shared);
        Assert.True(afterBladeConsume.Accepted);

        // Round 2, Hero 1 (LIVE): old Heavy Decay Staff strike is replaced by Plain Staff strike dealing 1 damage (not 7).
        CombatDecision r2Hero1 = afterBladeConsume.Observation.PendingDecision!;
        Assert.DoesNotContain(r2Hero1.Actions, action => action.Name == "Strike (Heavy Decay Staff)");
        CombatActionChoice plainStrikeLive = Assert.Single(r2Hero1.Actions, action => action.Name == "Strike (Plain Staff)");
        CampaignCombatCommandResult afterLiveStrike = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(r2Hero1.ActorId, plainStrikeLive.Id, [plainStrikeLive.Targets[0].Id]),
            DeterministicRandom.Shared);
        Assert.True(afterLiveStrike.Accepted);
        DamageFact liveDamage = afterLiveStrike.Observation.Facts.OfType<DamageFact>().Last();
        Assert.Equal("Troll", liveDamage.Who);
        Assert.Equal(1, liveDamage.Amount);

        // Round 2, Hero 2 (LIVE): Fragile Blade strike is gone because the equipped weapon was consumed (only Mend remains).
        CombatDecision r2Hero2Live = afterLiveStrike.Observation.PendingDecision!;
        Assert.Equal(r1Hero2.ActorId, r2Hero2Live.ActorId);
        Assert.DoesNotContain(r2Hero2Live.Actions, action => action.Name.Contains("Strike"));
        Assert.Contains(r2Hero2Live.Actions, action => action.Name == "Mend");

        // Save and reload mid-combat right on Hero 2's turn.
        string midSave = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restoredState = SaveFile.Read(Encoding.UTF8.GetBytes(midSave), "mid-combat.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        CampaignRunner resumed = new(rules, restoredState) { DefaultCombatControl = CombatControlMode.Manual };

        // Round 2, Hero 2 (AFTER RELOAD): Fragile Blade strike is STILL gone.
        CombatDecision r2Hero2Reloaded = resumed.Fights.ObserveCombat(DeterministicRandom.Shared)!.PendingDecision!;
        Assert.Equal(r1Hero2.ActorId, r2Hero2Reloaded.ActorId);
        Assert.DoesNotContain(r2Hero2Reloaded.Actions, action => action.Name.Contains("Strike"));
        Assert.Contains(r2Hero2Reloaded.Actions, action => action.Name == "Mend");
        CampaignCombatCommandResult afterHero2Pass = resumed.Fights.SubmitCombat(
            new CombatCommand.EndTurn(r2Hero2Reloaded.ActorId),
            DeterministicRandom.Shared);
        Assert.True(afterHero2Pass.Accepted);

        // Round 3, Hero 1 (AFTER RELOAD): Heavy Decay Staff strike is STILL gone and Plain Staff strike deals 1 damage.
        CombatDecision r3Hero1Reloaded = afterHero2Pass.Observation.PendingDecision!;
        Assert.Equal(r1Hero1.ActorId, r3Hero1Reloaded.ActorId);
        Assert.DoesNotContain(r3Hero1Reloaded.Actions, action => action.Name == "Strike (Heavy Decay Staff)");
        CombatActionChoice plainStrikeReloaded = Assert.Single(r3Hero1Reloaded.Actions, action => action.Name == "Strike (Plain Staff)");
        CampaignCombatCommandResult afterReloadStrike = resumed.Fights.SubmitCombat(
            new CombatCommand.UseAction(r3Hero1Reloaded.ActorId, plainStrikeReloaded.Id, [plainStrikeReloaded.Targets[0].Id]),
            DeterministicRandom.Shared);
        Assert.True(afterReloadStrike.Accepted);
        DamageFact reloadDamage = afterReloadStrike.Observation.Facts.OfType<DamageFact>().Last();
        Assert.Equal("Troll", reloadDamage.Who);
        Assert.Equal(1, reloadDamage.Amount);
    }

    [Fact]
    public void CommittedTargetSelectionFromConsumedAndDecayedCombatItemsSurvivesSaveReload()
    {
        using TempModules modules = new();
        WriteFixtureRuleset(modules);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("tale/module.json", """
            { "format": 1, "id": "tale", "kind": "campaign", "version": "0.1.0", "title": "Committed Target Item Tale",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("tale/campaign.json", """
            { "type": "campaign", "id": "tale", "name": "Committed Target Item Tale",
              "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 1 } }
            """);
        modules.Write("tale/hall.json", """
            { "type": "area", "id": "hall", "name": "Hall",
              "map": ["+--+--+", "|     |", "+--+--+"],
              "cells": [{ "at": [1, 0], "event": "fight", "once": true }],
              "entries": { "in": { "at": [0, 0], "facing": "east" } } }
            """);
        modules.Write("tale/defs.json", """
            [
              {
                "type": "action", "id": "arc_bolt", "name": "Arc Bolt",
                "cost": { "action": 1 }, "target": "enemy", "max_targets": "2", "parameters": ["damage"],
                "always": [{ "op": "damage", "to": "target", "amount": "use.damage" }]
              },
              {
                "type": "item", "id": "one_shot_wand", "name": "One-Shot Arc Wand", "kind": "misc",
                "cost": 50, "currency": "rules:gold", "weight": 1, "charges": 1,
                "combat_use": { "action": { "action": "arc_bolt", "damage": "9" } }
              },
              {
                "type": "item", "id": "weak_arc_wand", "name": "Weak Arc Wand", "kind": "misc",
                "cost": 20, "currency": "rules:gold", "weight": 1, "charges": 3,
                "combat_use": { "action": { "action": "arc_bolt", "damage": "2" } }
              },
              {
                "type": "item", "id": "decay_arc_staff", "name": "Decay Arc Staff", "kind": "weapon",
                "cost": 80, "currency": "rules:gold", "weight": 2,
                "decay_chance": 1, "decay_to": "rules:plain_staff",
                "parameters": { "damage": "5" },
                "combat_use": { "action": { "action": "arc_bolt", "damage": "8" } }
              },
              {
                "type": "character", "id": "ogre", "name": "Ogre",
                "vitals": { "tracks": { "hp": "30" } },
                "stats": { "mind": 3 },
                "combat": { "xp": 30, "actions": [{ "action": "rules:strike", "damage": "1" }] }
              },
              { "type": "encounter", "id": "ogre_pair", "name": "Ogres", "members": [{ "character": "ogre", "count": "2" }] },
              { "type": "event", "id": "fight", "kind": "combat", "encounter": "ogre_pair", "combat": "rules:standard" }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;

        List<ModuleDiagnostic> problems = [];
        Character hero = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Kael", "rules:guard", null, Attributes: new Dictionary<string, decimal> { ["mind"] = 18 }),
            new DiceRoller(DeterministicRandom.Shared, 1, "test.hero"),
            problems)!;
        Assert.Empty(problems);
        hero.Tracks["hp"].Current = 40;
        hero.Tracks["hp"].Max = 40;

        Definition oneShotWand = rules.Find(DefinitionTypes.Item, "tale:one_shot_wand", out _)!;
        Definition weakWand = rules.Find(DefinitionTypes.Item, "tale:weak_arc_wand", out _)!;
        Definition decayStaff = rules.Find(DefinitionTypes.Item, "tale:decay_arc_staff", out _)!;
        hero.Equipment.Add(ItemCopy.Default(decayStaff));
        hero.Pack.Add(ItemCopy.Default(oneShotWand));
        hero.Pack.Add(ItemCopy.Default(weakWand));

        CampaignState state = CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "tale", out _)!, [hero], 43);
        CampaignRunner runner = new(rules, state) { DefaultCombatControl = CombatControlMode.Manual };
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("forward", DeterministicRandom.Shared);

        // Round 1: Invoke the 1-charge One-Shot Arc Wand (9 dmg) with empty target list -> enters Targets prompt.
        // Its charge is spent and its UseOption is removed from actor.Uses while Weak Arc Wand (2 dmg) shifts into its slot!
        CombatDecision r1Decision = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!.PendingDecision!;
        CombatActionChoice oneShotChoice = Assert.Single(r1Decision.Actions, a => a.ItemId == "tale:one_shot_wand");
        CampaignCombatCommandResult commit1 = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(r1Decision.ActorId, oneShotChoice.Id, []),
            DeterministicRandom.Shared);
        Assert.True(commit1.Accepted);
        Assert.Equal(CombatDecisionKind.Targets, commit1.Observation.PendingDecision!.Kind);

        // Save at the Targets prompt and reload!
        string save1 = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> saveProblems1 = [];
        CampaignState restored1 = SaveFile.Read(Encoding.UTF8.GetBytes(save1), "targets-consumed.json", set, saveProblems1)!;
        Assert.Empty(saveProblems1);
        CampaignRunner resumed1 = new(rules, restored1) { DefaultCombatControl = CombatControlMode.Manual };

        CombatDecision reloadedTargets1 = resumed1.Fights.ObserveCombat(DeterministicRandom.Shared)!.PendingDecision!;
        Assert.Equal(CombatDecisionKind.Targets, reloadedTargets1.Kind);
        string[] enemyIds = reloadedTargets1.Actions[0].Targets.Select(t => t.Id).ToArray();
        Assert.Equal(2, enemyIds.Length);

        // Submit the two targets after reload: must resolve the original 9-damage One-Shot Arc Wand (NOT the 2-damage Weak Arc Wand!)
        // and must NOT spend Weak Arc Wand charges or refuse the committed target choice!
        CampaignCombatCommandResult resolved1 = resumed1.Fights.SubmitCombat(
            new CombatCommand.UseAction(reloadedTargets1.ActorId, reloadedTargets1.ActionId!, enemyIds),
            DeterministicRandom.Shared);
        Assert.True(resolved1.Accepted, resolved1.Reason ?? "");
        List<DamageFact> ogreHits1 = resolved1.Observation.Facts.OfType<DamageFact>().Where(d => d.Who.StartsWith("Ogre")).ToList();
        Assert.Equal(2, ogreHits1.Count);
        Assert.All(ogreHits1, hit => Assert.Equal(9m, hit.Amount));

        // Round 2: One-Shot Arc Wand is gone; Weak Arc Wand still has all 3 charges; now commit Decay Arc Staff (8 dmg, 100% decay -> Plain Staff)!
        CombatDecision r2Decision = resolved1.Observation.PendingDecision!;
        Assert.DoesNotContain(r2Decision.Actions, a => a.ItemId == "tale:one_shot_wand");
        CombatActionChoice weakChoice = Assert.Single(r2Decision.Actions, a => a.ItemId == "tale:weak_arc_wand");
        Assert.Equal(3, weakChoice.ItemCharges);
        CombatActionChoice decayChoice = Assert.Single(r2Decision.Actions, a => a.ItemId == "tale:decay_arc_staff");

        CampaignCombatCommandResult commit2 = resumed1.Fights.SubmitCombat(
            new CombatCommand.UseAction(r2Decision.ActorId, decayChoice.Id, []),
            DeterministicRandom.Shared);
        Assert.True(commit2.Accepted);
        Assert.Equal(CombatDecisionKind.Targets, commit2.Observation.PendingDecision!.Kind);

        // Save at the Targets prompt AFTER decay transformed the staff into Plain Staff, reload, and resolve!
        string save2 = SaveFile.ToJson(restored1, set);
        List<ModuleDiagnostic> saveProblems2 = [];
        CampaignState restored2 = SaveFile.Read(Encoding.UTF8.GetBytes(save2), "targets-decayed.json", set, saveProblems2)!;
        Assert.Empty(saveProblems2);
        CampaignRunner resumed2 = new(rules, restored2) { DefaultCombatControl = CombatControlMode.Manual };

        CombatDecision reloadedTargets2 = resumed2.Fights.ObserveCombat(DeterministicRandom.Shared)!.PendingDecision!;
        Assert.Equal(CombatDecisionKind.Targets, reloadedTargets2.Kind);
        CampaignCombatCommandResult resolved2 = resumed2.Fights.SubmitCombat(
            new CombatCommand.UseAction(reloadedTargets2.ActorId, reloadedTargets2.ActionId!, enemyIds),
            DeterministicRandom.Shared);
        Assert.True(resolved2.Accepted, resolved2.Reason ?? "");
        List<DamageFact> ogreHits2 = resolved2.Observation.Facts.OfType<DamageFact>().Where(d => d.Who.StartsWith("Ogre")).ToList();
        Assert.Equal(2, ogreHits2.Count);
        Assert.All(ogreHits2, hit => Assert.Equal(8m, hit.Amount));

        // Round 3: Decay Arc Staff is now gone and Weak Arc Wand STILL has all 3 charges untouched!
        CombatDecision r3Decision = resolved2.Observation.PendingDecision!;
        Assert.DoesNotContain(r3Decision.Actions, a => a.ItemId == "tale:decay_arc_staff");
        Assert.Equal(3, Assert.Single(r3Decision.Actions, a => a.ItemId == "tale:weak_arc_wand").ItemCharges);
    }

    private static void WriteFixtureRuleset(TempModules modules)
    {
        modules.Write("rules/module.json", """
            { "format": 1, "id": "rules", "kind": "ruleset", "version": "0.1.0", "title": "Item Fixture Rules", "requires": [], "provenance": "Test" }
            """);
        modules.Write("rules/defs.json", """
            [
              { "type": "attribute", "id": "mind", "name": "Mind", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "slot", "id": "weapon", "name": "Weapon", "kinds": ["weapon"] },
              { "type": "slot", "id": "ring", "name": "Ring", "kinds": ["ring"] },
              { "type": "check", "id": "lore_check", "name": "Lore", "roll": "1d1", "bonus": "self.mind", "target": "10", "succeeds": "at-least" },
              { "type": "action", "id": "strike", "name": "Strike", "cost": { "action": 1 }, "target": "enemy", "parameters": ["damage"],
                "always": [{ "op": "damage", "to": "target", "amount": "use.damage" }] },
              { "type": "action", "id": "mend", "name": "Mend", "cost": { "action": 1 }, "target": "ally", "parameters": ["amount"],
                "always": [{ "op": "heal", "to": "target", "amount": "use.amount" }] },
              { "type": "spell", "id": "spark", "name": "Spark", "lists": {},
                "range": "Sight", "duration": "Instant", "area": "1 foe", "casting_time": "1 action", "description": "Fires a spark.",
                "effect": { "action": "strike", "damage": "10" } },
              { "type": "spell", "id": "inspect_spell", "name": "Inspect", "lists": {},
                "range": "Touch", "duration": "Instant", "area": "Self", "casting_time": "1 action", "description": "Identifies gear.",
                "field": { "target": "self", "operations": [{ "op": "identify" }] } },
              { "type": "item", "id": "plain_staff", "name": "Plain Staff", "kind": "weapon", "cost": 10, "currency": "gold", "weight": 2,
                "parameters": { "damage": "1" } },
              { "type": "item", "id": "decaying_staff", "name": "Decaying Staff", "kind": "weapon", "cost": 100, "currency": "gold", "weight": 2,
                "unknown_name": "?Staff", "decay_chance": 1, "decay_to": "plain_staff",
                "parameters": { "damage": "1" },
                "combat_use": { "spell": "spark" } },
              { "type": "item", "id": "spark_wand", "name": "Spark Wand", "kind": "misc", "cost": 80, "currency": "gold", "weight": 1,
                "unknown_name": "?Wand", "charges": 2,
                "combat_use": { "spell": "spark" } },
              { "type": "item", "id": "combat_tonic", "name": "Combat Tonic", "kind": "consumable", "cost": 20, "currency": "gold", "weight": 1,
                "combat_use": { "action": { "action": "mend", "amount": "5" } },
                "use": { "operations": [{ "op": "heal", "track": "hp", "amount": "5" }] } },
              { "type": "item", "id": "cursed_band", "name": "Cursed Band", "kind": "ring", "cost": 100, "currency": "gold", "weight": 0.1,
                "unknown_name": "?Ring", "cursed": true,
                "modifiers": [{ "damage_type": "fire", "multiplier": "1.5" }] },
              { "type": "item", "id": "safe_band", "name": "Safe Band", "kind": "ring", "cost": 40, "currency": "gold", "weight": 0.1 },
              { "type": "class", "id": "scholar", "name": "Scholar", "identify": "lore_check",
                "levels": [{ "xp": 0, "hp": "10" }],
                "actions": [{ "action": "strike", "damage": "1" }] },
              { "type": "class", "id": "guard", "name": "Guard",
                "levels": [{ "xp": 0, "hp": "20" }],
                "actions": [{ "action": "strike", "damage": "1" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["mind"], "attribute_roll": "3d6", "assignment": "in-order" },
              { "type": "character", "id": "slime", "name": "Slime",
                "vitals": { "tracks": { "hp": "18" } },
                "stats": { "mind": 5 },
                "combat": { "xp": 10, "actions": [{ "action": "strike", "damage": "1" }] } },
              { "type": "combat", "id": "standard", "name": "Standard", "track": "hp", "defeated": "self.hp <= 0", "dead": "never",
                "initiative": "self.mind", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "round_seconds": 6, "round_limit": 10, "budget": [{ "id": "action", "per_turn": 1 }] }
            ]
            """);
    }

    private static string RepoRoot
    {
        get
        {
            DirectoryInfo? dir = new(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RustyTales.slnx")))
            {
                dir = dir.Parent;
            }

            return dir!.FullName;
        }
    }
}
