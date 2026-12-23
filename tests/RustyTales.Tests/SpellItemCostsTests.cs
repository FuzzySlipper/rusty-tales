using System.Text;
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

namespace RustyTales.Tests;

/// <summary>
/// First-class per-cast item costs (<c>spell.item_costs</c>) for spells (#11680):
/// enforced and consumed in both out-of-combat field casting and turn-based combat casting,
/// refusing without spending anything when any required item is missing, and persisting across saves.
/// </summary>
public sealed class SpellItemCostsTests
{
    [Fact]
    public void SpellItemCosts_EnforcedAndConsumedInFieldAndCombatCasting_AndPersistAcrossSaves()
    {
        using TempModules modules = new();
        modules.Module("u6-art", "assets");
        modules.Module("u6-rules", "ruleset");
        modules.Write("u6-rules/rules.json", """
            [
              { "type": "attribute", "id": "int", "name": "Intelligence", "min": 1, "max": 30 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "track", "id": "mp", "name": "MP", "max": "10", "min": 0 },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["int"], "method": "array", "array": [18] },
              {
                "type": "class",
                "id": "mage",
                "name": "Mage",
                "levels": [ { "xp": 0, "hp": "20" } ]
              },
              { "type": "item", "id": "ginseng", "name": "Ginseng", "kind": "reagent", "weight": 0.1, "cost": 5, "currency": "gold" },
              { "type": "item", "id": "garlic", "name": "Garlic", "stackable": true, "kind": "reagent", "weight": 0.1, "cost": 4, "currency": "gold" },
              {
                "type": "action",
                "id": "spell_heal",
                "name": "Heal",
                "target": "ally",
                "cost": { "action": 1 },
                "always": [ { "op": "heal", "track": "hp", "amount": "5" } ]
              },
              {
                "type": "action",
                "id": "strike",
                "name": "Strike",
                "target": "enemy",
                "cost": { "action": 1 },
                "always": [ { "op": "damage", "track": "hp", "amount": "20" } ]
              },
              {
                "type": "spell",
                "id": "in_mani",
                "name": "Heal",
                "lists": { "mage": 1 },
                "range": "Touch",
                "duration": "Instantaneous",
                "area": "One ally",
                "casting_time": "1 action",
                "cost": { "mp": "2" },
                "item_costs": [
                  { "item": "ginseng", "count": 1 },
                  { "item": "garlic", "count": 1 }
                ],
                "effect": { "action": "spell_heal" },
                "field": {
                  "target": "ally",
                  "operations": [ { "op": "heal", "track": "hp", "amount": "5" } ]
                },
                "description": "Restores 5 HP using ginseng and garlic."
              },
              {
                "type": "action",
                "id": "slime_bump",
                "name": "Bump",
                "target": "enemy",
                "cost": { "action": 1 },
                "always": [ { "op": "damage", "track": "hp", "amount": "1" } ]
              },
              {
                "type": "character",
                "id": "slime",
                "name": "Slime",
                "vitals": { "tracks": { "hp": "10" } },
                "stats": { "int": 1 },
                "combat": { "xp": 10, "actions": [ { "action": "slime_bump" } ] }
              },
              {
                "type": "combat",
                "id": "skirmish",
                "name": "Skirmish",
                "round_seconds": 6,
                "initiative": "1d6",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "budget": [ { "id": "action", "per_turn": 1 } ],
                "track": "hp",
                "defeated": "self.hp <= 0",
                "dead": "never",
                "actions": [ { "action": "strike" } ]
              }
            ]
            """);

        string campDir = modules.Module("u6-camp", "campaign", requires: $"{TempModules.Require("u6-rules", "*")}, {TempModules.Require("u6-art", "*")}");
        modules.Write("u6-camp/campaign.json", """
            [
              {
                "type": "campaign",
                "id": "britannia",
                "name": "Britannia",
                "start": { "area": "castle", "entry": "in" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["avatar"]
              },
              {
                "type": "character",
                "id": "avatar",
                "name": "Avatar",
                "vitals": { "tracks": { "hp": { "current": 8, "max": 20 }, "mp": { "current": 10, "max": 10 } } },
                "stats": { "int": 18 },
                "progression": { "creation": "u6-rules:std", "levels": [ { "class": "u6-rules:mage", "gain": 20 } ], "experience": 0 },
                "belongings": {
                  "balances": { "gold": 100 },
                  "pack": [
                    { "item": "u6-rules:ginseng" },
                    { "item": "u6-rules:ginseng" },
                    { "item": "u6-rules:garlic" },
                    { "item": "u6-rules:garlic" }
                  ]
                },
                "spells": { "known": ["u6-rules:in_mani"] },
                "combat": { "control": "manual" }
              },
              {
                "type": "area",
                "id": "castle",
                "name": "Castle",
                "map": [ "+--+", "|  |", "+--+" ],
                "entries": { "in": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "encounter",
                "id": "slime_pack",
                "name": "Slime Pack",
                "members": [ { "character": "u6-rules:slime", "count": "1" } ]
              },
              {
                "type": "event",
                "id": "slime_fight",
                "kind": "combat",
                "combat": "u6-rules:skirmish",
                "encounter": "slime_pack"
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [modules.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 3);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        Character avatar = state.Party[0];

        int CountItem(string id) =>
            state.Inventory.Copies.Count(c => c.Item.Id == id) + avatar.Pack.Copies.Count(c => c.Item.Id == id);

        Assert.Equal(2, CountItem("ginseng"));
        Assert.Equal(2, CountItem("garlic"));

        // 1. Field cast #1 succeeds: consumes 1 ginseng, 1 garlic, and 2 MP; heals HP 8 -> 13.
        List<PlayFact> cast1 = runner.Execute("cast 1 in_mani 1", DeterministicRandom.Shared);
        Assert.Contains(cast1, f => f is SpellCastFact);
        Assert.Equal(1, CountItem("ginseng"));
        Assert.Equal(1, CountItem("garlic"));
        Assert.Equal(8m, avatar.Tracks["mp"].Current);
        Assert.Equal(13m, avatar.Tracks["hp"].Current);

        // 2. Combat cast #2 succeeds using the last ginseng + garlic; combat sync removes them from party pack!
        Definition fightEvt = rules.Find(DefinitionTypes.Event, "u6-camp:slime_fight", out _)!;
        runner.RunEvent(fightEvt, DeterministicRandom.Shared);
        Assert.NotNull(state.PendingCombat);

        CombatObservation obs0 = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        CombatDecision decision0 = obs0.PendingDecision!;
        CombatActionChoice? healChoice = decision0.Actions.FirstOrDefault(a => a.Name == "Heal");
        Assert.NotNull(healChoice);
        CampaignCombatCommandResult healRes = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(decision0.ActorId, healChoice!.Id, [decision0.ActorId]),
            DeterministicRandom.Shared);
        Assert.True(healRes.Accepted, healRes.Reason);

        // On Avatar's next turn, Heal must NO LONGER be offered (both reagents consumed!).
        Assert.NotNull(state.PendingCombat);
        CombatObservation obs1 = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        CombatDecision decision1 = obs1.PendingDecision!;
        Assert.DoesNotContain(decision1.Actions, a => a.Name == "Heal");
        CombatActionChoice strikeChoice = decision1.Actions.First(a => a.Name == "Strike");
        string enemyId = strikeChoice.Targets[0].Id;
        CampaignCombatCommandResult strikeRes = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(decision1.ActorId, strikeChoice.Id, [enemyId]),
            DeterministicRandom.Shared);
        Assert.True(strikeRes.Accepted, strikeRes.Reason);

        Assert.Null(state.PendingCombat);
        Assert.Equal(0, CountItem("ginseng"));
        Assert.Equal(0, CountItem("garlic"));

        // 3. Give 1 ginseng only (garlic still missing): field cast refuses and consumes NOTHING!
        state.Inventory.Add(ItemCopy.Default(rules.Find(DefinitionTypes.Item, "u6-rules:ginseng", out _)!));
        decimal mpBeforeRefused = avatar.Tracks["mp"].Current!.Value;
        List<PlayFact> refused = runner.Execute("cast 1 in_mani 1", DeterministicRandom.Shared);
        Assert.Contains(refused, f => f is RefusedFact r && r.Reason.Contains("Garlic", StringComparison.Ordinal));
        Assert.Equal(1, CountItem("ginseng"));
        Assert.Equal(0, CountItem("garlic"));
        Assert.Equal(mpBeforeRefused, avatar.Tracks["mp"].Current);

        // FieldSpellsOf also reports CanCast = false with the missing reagent reason.
        FieldSpellOffer offer = Assert.Single(runner.Spells.FieldSpellsOf(avatar));
        Assert.False(offer.CanCast);
        Assert.Contains("Garlic", offer.Reason!, StringComparison.Ordinal);

        // A stack counts for as many as are in it, and a cast takes only what it costs.
        Definition dust = rules.Find(DefinitionTypes.Item, "u6-rules:garlic", out _)!;
        state.Inventory.Add(ItemCopy.Default(dust).WithCount(3));
        Assert.True(Assert.Single(runner.Spells.FieldSpellsOf(avatar)).CanCast);
        runner.Execute("cast 1 in_mani 1", DeterministicRandom.Shared);
        Assert.Equal(0, CountItem("ginseng"));
        Assert.Equal(2, Assert.Single(state.Inventory.Copies).Count);
        state.Inventory.Clear();
        state.Inventory.Add(ItemCopy.Default(rules.Find(DefinitionTypes.Item, "u6-rules:ginseng", out _)!));

        // 4. Save/load round-trip preserves consumed reagent counts.
        string savedJson = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState? reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "reagents.json", set, problems);
        Assert.NotNull(reloaded);
        Assert.Empty(problems);
        Assert.Equal(1, reloaded!.Inventory.Copies.Count(c => c.Item.Id == "ginseng"));
        Assert.Equal(0, reloaded.Inventory.Copies.Count(c => c.Item.Id == "garlic"));
    }

    [Fact]
    public void SpellItemCosts_RejectsNonPositiveCountInValidation()
    {
        using TempModules modules = new();
        modules.Module("bad-rules", "ruleset");
        modules.Write("bad-rules/rules.json", """
            [
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "class", "id": "mage", "name": "Mage", "levels": [ { "xp": 0, "hp": "10" } ] },
              { "type": "item", "id": "ginseng", "name": "Ginseng", "kind": "reagent", "weight": 0.1, "cost": 5, "currency": "gold" },
              {
                "type": "spell",
                "id": "bad_spell",
                "name": "Bad Spell",
                "lists": { "mage": 1 },
                "range": "Touch",
                "duration": "Instant",
                "area": "One",
                "casting_time": "1",
                "item_costs": [ { "item": "ginseng", "count": 0 } ],
                "description": "Invalid reagent count."
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "bad-rules"), [modules.Root]);
        Assert.False(set.IsValid);
        Assert.Contains(set.Diagnostics, d => d.Rule == "spell.item-costs");
    }
}
