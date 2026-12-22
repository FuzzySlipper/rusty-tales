using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;

namespace RustyTales.Tests;

/// <summary>World interactions that ignored personal packs, bound doors, the slot a condition holds, or who can transform (#12069).</summary>
public sealed class WorldInteractionRepairTests
{
    private const string Yard = """
        {
          "type": "area", "id": "arena", "name": "Yard", "map": ["+--+--+", "|     |", "+--+--+"],
          "entries": { "start": { "at": [0, 0], "facing": "east" } },
          "objects": [ { "id": "crate", "name": "Crate", "kind": "crate", "at": [1, 0], "tags": ["wood"], "container": { "spaces": 4 }, "items": ["rules:tonic"] } ]
        },
        { "type": "condition", "id": "frozen", "name": "Frozen", "slot": "thermal" },
        { "type": "condition", "id": "charring", "name": "Charring", "slot": "thermal" },
        { "type": "condition", "id": "waxed", "name": "Waxed", "ends": [ { "on": "rules:fire", "at_least": 1, "transform_to": "rules:tonic" } ] },
        { "type": "material", "id": "wood", "name": "Wood", "tag": "wood", "catches": [ { "on": "rules:fire", "at_least": 1, "accumulate": "charring", "value": "char", "at": 5 } ] },
        { "type": "interaction", "id": "gift", "verbs": ["gift"], "target": { "kind": "object" }, "operations": [ { "op": "give_item", "item": "rules:tonic" } ] },
        { "type": "interaction", "id": "tithe", "verbs": ["tithe"], "target": { "kind": "object" }, "operations": [ { "op": "take_item", "item": "rules:tonic" } ] },
        { "type": "interaction", "id": "rummage", "verbs": ["rummage"], "target": { "kind": "object" }, "operations": [ { "op": "take_from_container" } ] },
        { "type": "interaction", "id": "chill", "verbs": ["chill"], "target": { "kind": "object" }, "operations": [ { "op": "apply_condition", "condition": "frozen", "to": "target" } ] },
        { "type": "interaction", "id": "wax", "verbs": ["wax"], "target": { "kind": "object" }, "operations": [ { "op": "apply_condition", "condition": "waxed", "to": "actor" } ] },
        { "type": "interaction", "id": "singe", "verbs": ["singe"], "target": { "kind": "object" }, "operations": [ { "op": "deliver_stimulus", "stimulus": "rules:fire", "amount": 2, "to": "target" } ] },
        { "type": "interaction", "id": "scorch", "verbs": ["scorch"], "target": { "kind": "object" }, "operations": [ { "op": "deliver_stimulus", "stimulus": "rules:fire", "amount": 2, "to": "actor" } ] }
        """;

    private const string Fire = """, { "type": "stimulus", "id": "fire", "name": "Fire" }""";

    private const string OwnPacks = """, "inventory": { "shared": false } """;

    [Fact]
    public void ItemOperations_UseTheMembersOwnPacks()
    {
        using TempModules scratch = new();
        CampaignRunner runner = FailedHookTests.Start(scratch, "", Yard, OwnPacks, Fire);
        Character hero = runner.State.Party[0];
        Assert.Single(hero.Pack.Copies);

        runner.Execute("gift crate", DeterministicRandom.Shared);
        Assert.Equal(2, hero.Pack.Copies.Count());

        runner.Execute("rummage crate", DeterministicRandom.Shared);
        Assert.Equal(3, hero.Pack.Copies.Count());

        runner.Execute("tithe crate", DeterministicRandom.Shared);
        Assert.Equal(2, hero.Pack.Copies.Count());
        Assert.Empty(runner.State.Inventory.Copies);
    }

    [Fact]
    public void TakeItem_IsRefused_WhenThePartyHasTooFew()
    {
        using TempModules scratch = new();
        CampaignRunner runner = FailedHookTests.Start(scratch, "", Yard, OwnPacks, Fire);
        runner.Execute("tithe crate", DeterministicRandom.Shared);

        Assert.Contains(runner.Execute("tithe crate", DeterministicRandom.Shared), fact => fact is RefusedFact);
    }

    [Fact]
    public void Explain_ShowsNoResponse_WhenAnotherConditionHoldsTheSlot()
    {
        using TempModules scratch = new();
        CampaignRunner runner = FailedHookTests.Start(scratch, "", Yard, rulesDefinitions: Fire);
        runner.Execute("chill crate", DeterministicRandom.Shared);

        StimulusEngine.ExplainMaterialOutcome preview = Assert.Single(InteractionEngine.ExplainLive(runner, "singe", null, "crate").MaterialOutcomes!);
        IReadOnlyList<PlayFact> played = runner.Execute("singe crate", DeterministicRandom.Shared);

        Assert.Contains(played, fact => fact is StimulusDeliveredFact);
        Assert.DoesNotContain(played, fact => fact is ConditionTransitionFact);
        Assert.Empty(preview.AppliedConditions);
        Assert.Equal(["no_response"], preview.Effects);
    }

    /// <summary>The fire turns the frost to charring, and the wood then adds to that charring.</summary>
    [Fact]
    public void Explain_AddsToTheConditionThatTookTheSlot()
    {
        using TempModules scratch = new();
        string yard = Yard.Replace(
            """name": "Frozen", "slot": "thermal" }""",
            """name": "Frozen", "ends": [ { "on": "rules:fire", "at_least": 1, "becomes": "charring" } ] }""",
            StringComparison.Ordinal);
        CampaignRunner runner = FailedHookTests.Start(scratch, "", yard, rulesDefinitions: Fire);
        runner.Execute("chill crate", DeterministicRandom.Shared);

        StimulusEngine.ExplainMaterialOutcome preview = Assert.Single(InteractionEngine.ExplainLive(runner, "singe", null, "crate").MaterialOutcomes!);
        List<ConditionTransitionFact> played = runner.Execute("singe crate", DeterministicRandom.Shared).OfType<ConditionTransitionFact>().ToList();

        Assert.Equal(["end:frozen->apply:charring", "accumulate:charring(2/5)"], preview.Effects);
        Assert.Equal(["camp:charring", "camp:charring"], played.Select(fact => fact.ToCondition));
        Assert.Equal((2m, 5m), (played[1].AccumulatedValue, played[1].AccumulatedTarget));
    }

    [Fact]
    public void Explain_EndsTheCondition_WhenItsHolderCannotTransform()
    {
        using TempModules scratch = new();
        CampaignRunner runner = FailedHookTests.Start(scratch, "", Yard, rulesDefinitions: Fire);
        runner.Execute("wax crate", DeterministicRandom.Shared);

        StimulusEngine.ExplainMaterialOutcome preview = Assert.Single(InteractionEngine.ExplainLive(runner, "scorch", null, "crate").MaterialOutcomes!);
        ConditionTransitionFact played = Assert.Single(runner.Execute("scorch crate", DeterministicRandom.Shared).OfType<ConditionTransitionFact>());

        Assert.Null(played.TransformedTo);
        Assert.Null(preview.TransformTo);
        Assert.Equal(["end:waxed"], preview.Effects);
    }

    [Theory]
    [InlineData("""{ "op": "transfer_item" }""")]
    [InlineData("""{ "op": "transfer_item", "item": "rules:tonic" }""")]
    public void AnItemTakenInAFight_IsKeptWhenItEnds(string transfer)
    {
        using TempModules scratch = new();
        CampaignRunner runner = FailedHookTests.Start(scratch, """command("scuffle", () => { op({ op: "run_event", event: "camp:scuffle" }); });""", $$"""
            { "type": "area", "id": "arena", "name": "Arena", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
            { "type": "action", "id": "shuffle", "name": "Shuffle", "cost": { "act": 1 }, "target": "self", "always": [ {{transfer}} ] },
            { "type": "action", "id": "smite", "name": "Smite", "cost": { "act": 1 }, "target": "enemy", "always": [ { "op": "damage", "amount": "50" } ] },
            {
              "type": "combat", "id": "scuffle_rules", "name": "Scuffle", "initiative": "1d20", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "round",
              "track": "rules:hp", "round_seconds": 6, "budget": [ { "id": "act", "per_turn": 2 } ], "defeated": "self.hp <= 0", "dead": "never", "actions": [ { "action": "shuffle" }, { "action": "smite" } ]
            },
            { "type": "event", "id": "scuffle", "kind": "combat", "encounter": "one_imp", "combat": "scuffle_rules" }
            """, OwnPacks);

        IReadOnlyList<PlayFact> facts = runner.Execute("scuffle", DeterministicRandom.Shared);

        Assert.Contains(facts.OfType<FightFact>().SelectMany(fight => fight.Facts), fact => fact is Core.Combat.ItemTransferredFact);
        Assert.Equal("tonic", Assert.Single(runner.State.Party[0].Pack.Copies).Item.Id);
        Assert.Empty(runner.State.Inventory.Copies);
    }

    [Theory]
    [InlineData("""{ "id": "gate", "name": "Portcullis", "kind": "door", "door": "portcullis", "pos": [5.2, 5, 1.5], "locked": true, "prompt": false }""")]
    [InlineData("""{ "id": "gate", "name": "Portcullis", "kind": "door", "door": "portcullis", "pos": [5.2, 5, 1.5], "locked": true, "when": "1 == 2" }""")]
    [InlineData("""{ "id": "gate", "name": "Portcullis", "kind": "door", "door": "portcullis", "pos": [5.2, 5, 1.5], "locked": true, "perception": { "min_stat": "str", "threshold": 30 } }""")]
    public void ADoorWhoseInteractableIsHidden_IsNotOfferedUnlocked(string interactable)
    {
        using TempModules scratch = new();
        string campDir = PlaceMesh3DTests.WriteIndoorDungeonFixture(scratch);
        string dungeonPath = Path.Combine(scratch.Root, "pm", "dungeon.json");
        File.WriteAllText(dungeonPath, File.ReadAllText(dungeonPath).Replace("\"entries\": {", $$"""
            "interactables": [ {{interactable}} ],
            "entries": {
            """, StringComparison.Ordinal));
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 23))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            runner.Begin(DeterministicRandom.Shared);

            Assert.DoesNotContain(WorldInteraction.Evaluate(runner).Candidates, candidate => candidate.Id is "portcullis" or "gate");
            Assert.Contains(runner.Execute("open portcullis", DeterministicRandom.Shared), fact => fact is RefusedFact);
        });
    }

    [Fact]
    public void ANameSeveralThingsShare_MeansTheNearest()
    {
        using TempModules scratch = new();
        CampaignRunner runner = FailedHookTests.Start(scratch, "", """
            {
              "type": "area", "id": "arena", "name": "Hall", "clock": { "mode": "real_time" },
              "continuous": { "bounds": { "min": [0, 0, 0], "max": [20, 10, 4] }, "eye_height": 1.5 },
              "interactables": [
                { "id": "far_lever", "name": "Lever", "kind": "lever", "pos": [15, 2, 1], "description": "Far." },
                { "id": "near_lever", "name": "Lever", "kind": "lever", "pos": [2.5, 2, 1], "description": "Near." }
              ],
              "entries": { "start": { "at": [1, 2], "facing": "east" } }
            }
            """);

        WorldInteractionFact used = Assert.Single(runner.Execute("use lever", DeterministicRandom.Shared).OfType<WorldInteractionFact>());

        Assert.Equal("near_lever", used.TargetId);
    }

    [Fact]
    public void AnAreaEdge_PrintsItsKey()
    {
        Assert.Equal("2,4,north", new AreaEdge(2, 3, Facing.South).ToString());
    }

    [Fact]
    public void AChestsCurrency_CountsAsTreasure()
    {
        using TempModules scratch = new();
        CampaignRunner runner = FailedHookTests.Start(scratch, """hook("loot.currency_multiplier", (query) => query.source === "treasure" ? 3 : null);""", """
            {
              "type": "area", "id": "arena", "name": "Hall", "clock": { "mode": "real_time" },
              "continuous": { "bounds": { "min": [0, 0, 0], "max": [10, 10, 4] }, "eye_height": 1.5 },
              "interactables": [ { "id": "chest", "name": "Chest", "kind": "chest", "pos": [2, 2, 0.5], "currency": "rules:gp", "amount": "10" } ],
              "entries": { "start": { "at": [2, 4], "pos": [2, 4, 0], "facing": "north", "yaw": 0 } }
            }
            """);

        Assert.Equal(30m, Assert.Single(runner.Execute("open chest", DeterministicRandom.Shared).OfType<TreasureFact>()).Amount);
    }
}
