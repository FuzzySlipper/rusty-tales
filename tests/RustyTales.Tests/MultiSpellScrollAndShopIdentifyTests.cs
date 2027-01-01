using System.Text;
using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Focused regressions for Den #13406 and #13407:
/// - #13406: Multi-spell scroll/device copies preserve ordered duplicate inscriptions through
///   WithSpells, WithErasedSpell, field use, save/reload, and combat use (while spellbooks still
///   deduplicate and unrelated default copies omit per-copy state).
/// - #13407: Shop fixed-fee and fraction-fee Identify charges already-identified items before
///   reporting "already identified" without refund, while refusing cleanly when underfunded.
/// </summary>
public sealed class MultiSpellScrollAndShopIdentifyTests
{
    [Fact]
    public void MultiSpellScrollPreservesDuplicateInscriptionsAcrossFieldUseSaveReloadAndCombat()
    {
        using TempModules scratch = new();
        scratch.Module("scroll-rules", "ruleset");
        scratch.Write("scroll-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "agi", "name": "Agility", "min": 1, "max": 20, "default": 12 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "action", "id": "pass", "name": "Wait", "cost": { "action": 1 }, "target": "self", "always": [] },
              {
                "type": "spell",
                "id": "cure_light_wounds",
                "name": "Cure Light Wounds",
                "lists": { "cleric": 1 },
                "range": "Touch",
                "duration": "Instant",
                "area": "One ally",
                "casting_time": "1 action",
                "description": "Heals 2 HP.",
                "field": {
                  "target": "ally",
                  "operations": [{ "op": "heal", "track": "hp", "amount": "2" }]
                }
              },
              {
                "type": "spell",
                "id": "fireball",
                "name": "Fireball",
                "lists": { "cleric": 1 },
                "range": "30 ft",
                "duration": "Instant",
                "area": "One enemy",
                "casting_time": "1 action",
                "description": "Deals 3 damage.",
                "effect": { "action": "cast_damage" }
              },
              {
                "type": "spell",
                "id": "blink",
                "name": "Blink",
                "lists": { "cleric": 1 },
                "range": "Self",
                "duration": "Instant",
                "area": "Self",
                "casting_time": "1 action",
                "description": "Heals 1 HP.",
                "effect": { "action": "cast_blink" }
              },
              { "type": "action", "id": "cast_damage", "name": "Cast Damage", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "track": "hp", "amount": "3" }] },
              { "type": "action", "id": "cast_blink", "name": "Cast Blink", "cost": { "action": 1 }, "target": "self", "always": [{ "op": "heal", "track": "hp", "amount": "1" }] },
              { "type": "class", "id": "cleric", "name": "Cleric", "actions": [{ "action": "pass" }], "levels": [{ "xp": 0, "hp": "30" }] },
              {
                "type": "item",
                "id": "scroll_of_three_cures",
                "name": "Scroll of Three Cures",
                "kind": "scroll",
                "cost": 100,
                "currency": "gp",
                "weight": 1,
                "device_spells": ["cure_light_wounds", "cure_light_wounds", "cure_light_wounds"],
                "consume_spell": true
              },
              {
                "type": "item",
                "id": "mu_scroll_3",
                "name": "Magic User Scroll",
                "kind": "scroll",
                "cost": 200,
                "currency": "gp",
                "weight": 1,
                "device_spells": ["fireball", "blink", "blink"],
                "consume_spell": true
              },
              {
                "type": "item",
                "id": "plain_torch",
                "name": "Plain Torch",
                "kind": "misc",
                "cost": 1,
                "currency": "gp",
                "weight": 1
              },
              {
                "type": "item",
                "id": "spellbook_tome",
                "name": "Spellbook",
                "kind": "book",
                "cost": 50,
                "currency": "gp",
                "weight": 2,
                "spellbook": true,
                "spells": ["cure_light_wounds"]
              },
              {
                "type": "character",
                "id": "dummy",
                "name": "Dummy",
                "stats": { "agi": 1 },
                "vitals": { "tracks": { "hp": "40" } },
                "combat": { "xp": 5, "actions": [{ "action": "pass" }] }
              },
              {
                "type": "combat",
                "id": "duel",
                "name": "Duel",
                "initiative": "self.agi",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "round_seconds": 6,
                "round_limit": 10,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "track": "hp",
                "defeated": "self.hp <= 0",
                "dead": "never"
              }
            ]
            """);
        scratch.Module("scroll-art", "assets");
        string campDir = scratch.Module("scroll-camp", "campaign");
        scratch.Write("scroll-camp/module.json", """
            {
              "format": 1,
              "id": "scroll-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Duplicate Scroll Fixture",
              "requires": [
                { "id": "scroll-rules", "version": "^0.1.0" },
                { "id": "scroll-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture."
            }
            """);
        scratch.Write("scroll-camp/campaign.json", """
            [
              {
                "type": "character",
                "id": "cleric_hero",
                "name": "Alden",
                "stats": { "agi": 18 },
                "vitals": { "tracks": { "hp": { "current": 10, "max": 30 } } },
                "progression": { "levels": [{ "class": "scroll-rules:cleric", "gain": 30 }], "experience": 0 },
                "belongings": {
                  "pack": [
                    "scroll-rules:scroll_of_three_cures",
                    "scroll-rules:mu_scroll_3",
                    "scroll-rules:plain_torch"
                  ]
                }
              },
              {
                "type": "encounter",
                "id": "target_dummy",
                "name": "Dummy",
                "members": [{ "character": "scroll-rules:dummy", "count": 1 }]
              },
              {
                "type": "event",
                "id": "combat_evt",
                "kind": "combat",
                "encounter": "target_dummy",
                "combat": "scroll-rules:duel"
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": [
                  "+--+",
                  "|  |",
                  "+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Scroll Test",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["cleric_hero"]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.Rules is not null && set.Diagnostics.Count == 0, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));
        RuleSet rules = set.Rules!;
        Definition campDef = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campDef, CampaignRunner.StartingParty(rules, campDef)!, seed: 41);
        CampaignRunner runner = new(rules, state);

        // Spellbooks continue to deduplicate their InscribedSpells list.
        ItemCopy book = ItemCopy.Default(rules.Find(DefinitionTypes.Item, "spellbook_tome", out _)!);
        ItemCopy bookWithDup = book.WithSpells(["scroll-rules:cure_light_wounds", "scroll-rules:cure_light_wounds"]);
        Assert.Single(bookWithDup.InscribedSpells!);

        // 1. Field use: 3-copy Cure Light Wounds scroll -> cast 1 -> 2 remain.
        IReadOnlyList<PlayFact> use1 = runner.Execute("use 1 scroll_of_three_cures 1 --spell scroll-rules:cure_light_wounds", DeterministicRandom.Shared);
        Assert.DoesNotContain(use1, f => f is RefusedFact);
        Assert.Equal(12m, state.Party[0].Tracks["hp"].Current);
        ItemCopy afterUse1 = state.Inventory.CopyAt(0)!;
        Assert.NotNull(afterUse1);
        Assert.Equal(2, afterUse1.InscribedSpells!.Count);
        Assert.Equal(2, afterUse1.ResolvedDeviceSpells(rules).Count);

        // 2. Save & reload preserves both remaining duplicates while plain_torch stays a bare string.
        string saveJson = SaveFile.ToJson(state, set);
        using (JsonDocument doc = JsonDocument.Parse(saveJson))
        {
            JsonElement cells = doc.RootElement.GetProperty("sections").GetProperty("pack").GetProperty("state").GetProperty("cells");
            Assert.Equal(JsonValueKind.Object, cells[0].ValueKind);
            Assert.Equal(2, cells[0].GetProperty("spells").GetArrayLength());
            Assert.Equal(JsonValueKind.String, cells[2].ValueKind);
            Assert.Equal("scroll-rules:plain_torch", cells[2].GetString());
        }

        List<ModuleDiagnostic> saveProblems = [];
        CampaignState reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "save.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        Assert.Equal(2, reloaded.Inventory.CopyAt(0)!.InscribedSpells!.Count);
        Assert.Null(reloaded.Inventory.CopyAt(2)!.InscribedSpells);

        CampaignRunner resumed = new(rules, reloaded) { DefaultCombatControl = CombatControlMode.Manual };

        // 3. Cast 2 -> 1 copy remains and scroll is still present.
        IReadOnlyList<PlayFact> use2 = resumed.Execute("use 1 scroll_of_three_cures 1 --spell scroll-rules:cure_light_wounds", DeterministicRandom.Shared);
        Assert.DoesNotContain(use2, f => f is RefusedFact);
        Assert.Equal(14m, reloaded.Party[0].Tracks["hp"].Current);
        Assert.Single(reloaded.Inventory.CopyAt(0)!.InscribedSpells!);

        // 4. Cast 3 -> scroll consumed and removed from pack.
        IReadOnlyList<PlayFact> use3 = resumed.Execute("use 1 scroll_of_three_cures 1 --spell scroll-rules:cure_light_wounds", DeterministicRandom.Shared);
        Assert.DoesNotContain(use3, f => f is RefusedFact);
        Assert.Equal(16m, reloaded.Party[0].Tracks["hp"].Current);
        Assert.Null(reloaded.Inventory.CopyAt(0));

        // 5. Combat use: PoR-style [Fireball, Blink, Blink] scroll preserves [Blink, Blink] after casting Fireball,
        //    then [Blink] after the first Blink, and consumes the scroll after the second Blink.
        Definition combatEvt = rules.Find(DefinitionTypes.Event, "combat_evt", out _)!;
        resumed.RunEvent(combatEvt, DeterministicRandom.Shared);
        CombatObservation? obs1 = resumed.Fights.ObserveCombat(DeterministicRandom.Shared);
        Assert.NotNull(obs1);

        string heroId = obs1!.PendingDecision!.ActorId;
        string dummyId = obs1.Combatants.Single(c => c.Name == "Dummy").Id;
        string fireballAction = obs1.PendingDecision.Actions.Single(a => a.Name.Contains("Fireball", StringComparison.Ordinal)).Id;
        CampaignCombatCommandResult r1 = resumed.Fights.SubmitCombat(new CombatCommand.UseAction(heroId, fireballAction, [dummyId]), DeterministicRandom.Shared);
        Assert.True(r1.Accepted, r1.Reason);

        ItemCopy? scrollAfterFireball = reloaded.Inventory.CopyAt(1);
        Assert.NotNull(scrollAfterFireball);
        Assert.Equal(["scroll-rules:blink", "scroll-rules:blink"], scrollAfterFireball!.InscribedSpells);

        string blinkAction1 = r1.Observation.PendingDecision!.Actions.Single(a => a.Name.Contains("Blink", StringComparison.Ordinal)).Id;
        CampaignCombatCommandResult r2 = resumed.Fights.SubmitCombat(new CombatCommand.UseAction(heroId, blinkAction1, [heroId]), DeterministicRandom.Shared);
        Assert.True(r2.Accepted, r2.Reason);

        ItemCopy? scrollAfterBlink1 = reloaded.Inventory.CopyAt(1);
        Assert.NotNull(scrollAfterBlink1);
        Assert.Equal(["scroll-rules:blink"], scrollAfterBlink1!.InscribedSpells);

        string blinkAction2 = r2.Observation.PendingDecision!.Actions.Single(a => a.Name.Contains("Blink", StringComparison.Ordinal)).Id;
        CampaignCombatCommandResult r3 = resumed.Fights.SubmitCombat(new CombatCommand.UseAction(heroId, blinkAction2, [heroId]), DeterministicRandom.Shared);
        Assert.True(r3.Accepted, r3.Reason);
        Assert.Null(reloaded.Inventory.CopyAt(1));
    }

    [Fact]
    public void ShopIdentifyChargesAlreadyIdentifiedItemsWithoutRefundAndRefusesWhenUnderfunded()
    {
        using TempModules scratch = new();
        scratch.Module("shopid-rules", "ruleset");
        scratch.Write("shopid-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "class", "id": "fighter", "name": "Fighter", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              {
                "type": "item",
                "id": "broad_sword_plus_1",
                "name": "Broad Sword +1",
                "unknown_name": "Broad Sword",
                "kind": "weapon",
                "cost": 400,
                "currency": "gp",
                "weight": 4
              },
              {
                "type": "item",
                "id": "plain_sword",
                "name": "Iron Sword",
                "kind": "weapon",
                "cost": 400,
                "currency": "gp",
                "weight": 4
              }
            ]
            """);
        scratch.Module("shopid-art", "assets");
        string campDir = scratch.Module("shopid-camp", "campaign");
        scratch.Write("shopid-camp/module.json", """
            {
              "format": 1,
              "id": "shopid-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Shop Identify Fixture",
              "requires": [
                { "id": "shopid-rules", "version": "^0.1.0" },
                { "id": "shopid-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture."
            }
            """);
        scratch.Write("shopid-camp/campaign.json", """
            [
              {
                "type": "character",
                "id": "hero",
                "name": "Talia",
                "stats": { "str": 14 },
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "shopid-rules:fighter", "gain": 20 }], "experience": 0 },
                "belongings": {
                  "balances": { "gp": 250 },
                  "pack": [
                    { "item": "shopid-rules:broad_sword_plus_1", "state": { "identified": false } },
                    "shopid-rules:plain_sword"
                  ]
                }
              },
              {
                "type": "event",
                "id": "fixed_shop",
                "kind": "shop",
                "text": "Welcome to New Phlan General Store.",
                "items": [{ "item": "shopid-rules:plain_sword" }],
                "identify_cost": "200",
                "service_currency": "shopid-rules:gp"
              },
              {
                "type": "event",
                "id": "fraction_shop",
                "kind": "shop",
                "text": "Welcome to the Appraiser.",
                "items": [{ "item": "shopid-rules:plain_sword" }],
                "identify_fraction": 0.25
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
                "type": "campaign",
                "id": "main",
                "name": "Shop Identify Test",
                "start": { "area": "town", "entry": "start" },
                "intro": "fixed_shop",
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.Rules is not null && set.Diagnostics.Count == 0, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));
        RuleSet rules = set.Rules!;
        Definition campDef = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campDef, CampaignRunner.StartingParty(rules, campDef)!, seed: 53);
        CampaignRunner runner = new(rules, state);
        IReadOnlyList<PlayFact> openFacts = runner.Begin(DeterministicRandom.Shared);
        ShopFact openShop = Assert.Single(openFacts.OfType<ShopFact>());
        Assert.Contains("appraise [n]", openShop.Describe(), StringComparison.Ordinal);

        // 1. Unidentified item with 250 gp: charges 200 gp, reveals Broad Sword +1, leaves 50 gp.
        IReadOnlyList<PlayFact> firstId = runner.Execute("identify 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(firstId, f => f is RefusedFact);
        Assert.Single(firstId.OfType<ItemIdentifiedFact>());
        Assert.True(state.Inventory.CopyAt(0)!.Identified);
        Assert.Equal("Broad Sword +1", state.Inventory.CopyAt(0)!.DisplayName);
        Assert.Equal(50m, state.Party[0].Balances["gp"]);

        // 2. Already-identified item with insufficient funds (50 gp < 200 gp): refused without charging.
        IReadOnlyList<PlayFact> brokeId = runner.Execute("identify 1", DeterministicRandom.Shared);
        Assert.Contains(brokeId, f => f is RefusedFact);
        Assert.Equal(50m, state.Party[0].Balances["gp"]);

        // 3. Already-identified item with sufficient funds (250 gp): charges 200 gp (non-refunded -> 50 gp left),
        //    reports already identified without mutating the item or emitting ItemIdentifiedFact.
        state.Party[0].Balances["gp"] = 250m;
        ItemCopy beforeSecondId = state.Inventory.CopyAt(0)!;
        IReadOnlyList<PlayFact> secondId = runner.Execute("identify 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(secondId, f => f is RefusedFact);
        Assert.Empty(secondId.OfType<ItemIdentifiedFact>());
        Assert.Contains(secondId.OfType<TextFact>(), t => t.Text.Contains("already identified", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(50m, state.Party[0].Balances["gp"]);
        Assert.True(state.Inventory.CopyAt(0)!.Identified);
        Assert.Equal(beforeSecondId.DisplayName, state.Inventory.CopyAt(0)!.DisplayName);

        // 4. Fraction-fee shop (identify_fraction: 0.25 on 400 gp Iron Sword = 100 gp) also charges already-identified items.
        runner.Execute("leave", DeterministicRandom.Shared);
        state.Party[0].Balances["gp"] = 150m;
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "fraction_shop", out _)!, DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> fractionId = runner.Execute("identify 2", DeterministicRandom.Shared);
        Assert.DoesNotContain(fractionId, f => f is RefusedFact);
        Assert.Empty(fractionId.OfType<ItemIdentifiedFact>());
        Assert.Contains(fractionId.OfType<TextFact>(), t => t.Text.Contains("already identified", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(50m, state.Party[0].Balances["gp"]);
    }

    [Fact]
    public void ShopPriceMultiplierExposesStackItemCountMatchingSettlementOnPartialStacks()
    {
        using TempModules scratch = new();
        scratch.Module("stack-rules", "ruleset");
        scratch.Write("stack-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "class", "id": "archer", "name": "Archer", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              {
                "type": "item",
                "id": "arrows",
                "name": "Arrows",
                "kind": "ammo",
                "cost": 1,
                "currency": "gp",
                "weight": 0.1,
                "stackable": true,
                "max_stack": 20,
                "initial_count": 20
              }
            ]
            """);
        scratch.Module("stack-art", "assets");
        string campDir = scratch.Module("stack-camp", "campaign");
        scratch.Write("stack-camp/module.json", """
            {
              "format": 1,
              "id": "stack-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Stack Price Multiplier Fixture",
              "requires": [
                { "id": "stack-rules", "version": "^0.1.0" },
                { "id": "stack-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture.",
              "scripts": {
                "files": ["scripts/pricing.ts"],
                "state": {}
              }
            }
            """);
        scratch.Write("stack-camp/scripts/pricing.ts", """
            function partialStackTargetPrice(count: number): number {
              // Pays 3 gp per full 5-arrow sub-bundle so price depends non-linearly on item_count.
              return Math.floor(count / 5) * 3;
            }

            hook("shop.price_multiplier", (q) => {
              if (q.action === "sell" && q.item === "stack-rules:arrows" && q.base_price > 0) {
                return partialStackTargetPrice(q.item_count) / q.base_price;
              }
              return null;
            });

            hook("shop.transaction", {
              when: (q) => q.action === "sell" && q.item === "stack-rules:arrows",
              run: (q) => ({ total_price: partialStackTargetPrice(q.item_count) })
            });
            """);
        scratch.Write("stack-camp/campaign.json", """
            [
              {
                "type": "character",
                "id": "hero",
                "name": "Robin",
                "stats": { "str": 12 },
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "stack-rules:archer", "gain": 20 }], "experience": 0 },
                "belongings": {
                  "balances": { "gp": 10 },
                  "pack": [
                    { "item": "stack-rules:arrows", "state": { "count": 10 } },
                    { "item": "stack-rules:arrows", "state": { "count": 4 } }
                  ]
                }
              },
              {
                "type": "event",
                "id": "fletcher",
                "kind": "shop",
                "text": "Welcome to the Fletcher.",
                "items": [{ "item": "stack-rules:arrows" }]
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
                "type": "campaign",
                "id": "main",
                "name": "Stack Price Test",
                "start": { "area": "town", "entry": "start" },
                "intro": "fletcher",
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);

        // 1. TypeScript validation succeeds with `q.item_count` on `shop.price_multiplier`.
        using (StringWriter validateOut = new())
        {
            int valExit = TalesCli.Run(["module", "validate", campDir, "--modules", scratch.Root, "--json"], validateOut, scratch.Root);
            Assert.True(valExit == 0, $"validate failed:\n{validateOut}");
        }

        // 2. Deterministic `tales play`: appraise quoted sell price equals actual sell settlement for both partial stacks.
        string scriptPath = Path.Combine(scratch.Root, "shop.script");
        File.WriteAllText(scriptPath, "appraise 1\nappraise 2\nsell 1\nsell 1\nleave\nstatus\n");
        using StringWriter playOut = new();
        int playExit = TalesCli.Run(["play", "--campaign", campDir, "--modules", scratch.Root, "--seed", "19", "--script", scriptPath], playOut, scratch.Root);
        Assert.True(playExit == 0, $"play failed:\n{playOut}");
        string transcript = playOut.ToString();

        // Partial stack of 10 -> floor(10/5)*3 = 6 gold (NOT 12 for a 20-arrow bundle, NOT 5 default).
        Assert.True(transcript.Contains("Appraisal: [1] Arrows: sell 6 gold", StringComparison.OrdinalIgnoreCase), $"transcript:\n{transcript}");
        // Partial stack of 4 -> floor(4/5)*3 = 0 gold.
        Assert.True(transcript.Contains("Appraisal: [2] Arrows: sell 0 gold", StringComparison.OrdinalIgnoreCase), $"transcript:\n{transcript}");
        // Settling both sales adds 6 + 0 = 6 gp to starting 10 gp -> 16 gp total.
        Assert.True(transcript.Contains("16 gold", StringComparison.OrdinalIgnoreCase), $"transcript:\n{transcript}");
    }
}
