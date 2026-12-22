using System.Text;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>Declared per-copy item state: item_state, an item's state, item.state.&lt;key&gt; and set_item_state.</summary>
public sealed class ItemStateTests
{
    [Fact]
    public void ACopyInItsStartStateIsABareIdAndAChangedOneRoundTripsItsState()
    {
        using TempModules modules = new();
        WriteModules(modules);
        ModuleSet set = Load(modules);
        RuleSet rules = set.Rules!;
        Definition lantern = rules.Find(DefinitionTypes.Item, "rules:lantern", out _)!;
        Definition charm = rules.Find(DefinitionTypes.Item, "rules:charm", out _)!;

        ItemCopy fresh = ItemCopy.Default(lantern);
        Assert.Equal(Value.Of(3m), fresh.State["fuel"]);
        Assert.Equal(Value.Of(true), fresh.State["lit"]);
        Assert.False(fresh.Carries("charges"));
        Assert.True(fresh.IsDefault);
        Assert.Empty(ItemCopy.Default(charm).State);

        ItemCopy burnt = fresh.With("fuel", Value.Of(1m)).With("lit", Value.Of(false));
        Assert.Same(burnt, burnt.With("ammo", Value.Of(1m)));

        CampaignState state = NewCampaign(rules, set, out _);
        state.Inventory.Add(fresh);
        state.Inventory.Add(burnt);
        string json = SaveFile.ToJson(state, set);
        using (JsonDocument doc = JsonDocument.Parse(json))
        {
            JsonElement inventory = doc.RootElement.GetProperty("sections").GetProperty("pack").GetProperty("state").GetProperty("cells");
            Assert.Equal("rules:lantern", inventory[0].GetString());
            Assert.Equal("rules:lantern", inventory[1].GetProperty("item").GetString());
            JsonElement saved = inventory[1].GetProperty("state");
            Assert.Equal(1m, saved.GetProperty("fuel").GetDecimal());
            Assert.False(saved.GetProperty("lit").GetBoolean());
        }

        List<ModuleDiagnostic> problems = [];
        CampaignState restored = SaveFile.Read(Encoding.UTF8.GetBytes(json), "save.json", set, problems)!;
        Assert.Empty(problems);
        Assert.Equal(fresh, restored.Inventory.CopyAt(0));
        Assert.Equal(burnt, restored.Inventory.CopyAt(1));

        // A key the item doesn't carry, or a value of the wrong type, drops that copy with a warning
        // that names the path and the keys it carries, and the game goes on.
        foreach ((string replacement, string path, string says) in new[]
        {
            ("\"lit\": 2", "$.sections.pack.state.cells[1].state.lit", "boolean"),
            ("\"ammo\": 2", "$.sections.pack.state.cells[1].state.ammo", "carries: fuel, lit"),
        })
        {
            string broken = json.Replace("\"lit\": false", replacement, StringComparison.Ordinal);
            List<ModuleDiagnostic> warnings = [];
            CampaignState? resumed = SaveFile.Read(Encoding.UTF8.GetBytes(broken), "save.json", set, problems, warnings);
            Assert.Empty(problems);
            Assert.Equal(fresh, resumed!.Inventory.CopyAt(0));
            Assert.Null(resumed.Inventory.CopyAt(1));
            Assert.Contains(warnings, warning => warning.Rule == "save.dropped" && warning.JsonPath == path && warning.Message.Contains(says, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void ItemStateReadsTypecheckAtLoadAndEvaluateOnTheCopy()
    {
        using TempModules modules = new();
        WriteModules(modules);
        ModuleSet set = Load(modules);
        RuleSet rules = set.Rules!;
        CampaignState state = NewCampaign(rules, set, out Character keeper);
        Definition lantern = rules.Find(DefinitionTypes.Item, "rules:lantern", out _)!;

        // The class only equips a light with fuel in it: the rule reads the copy being equipped.
        Assert.Null(CharacterRules.EquipmentProblem(rules, keeper, ItemCopy.Default(lantern)));
        Assert.NotNull(CharacterRules.EquipmentProblem(rules, keeper, ItemCopy.Default(lantern).With("fuel", Value.Of(0m))));
        Assert.NotNull(state);

        // An undeclared key is a load error that lists the declared ones.
        modules.Write("rules/broken.json", """
            { "type": "derived", "id": "ammo_carried", "name": "Ammo", "value": "equipped(item.state.ammo > 0)" }
            """);
        ModuleSet brokenSet = Load(modules, expectClean: false);
        ModuleDiagnostic undeclared = Assert.Single(brokenSet.Diagnostics, problem => problem.Message.Contains("'ammo' is not item state", StringComparison.Ordinal));
        Assert.Contains("identified, cursed, charges, count, level, fuel, lit", undeclared.Message, StringComparison.Ordinal);

        // A declared key read as the wrong type is a type error.
        modules.Write("rules/broken.json", """
            { "type": "derived", "id": "lit_count", "name": "Lit", "value": "equipped(item.state.lit > 0)" }
            """);
        Assert.NotEmpty(Load(modules, expectClean: false).Diagnostics);
    }

    [Fact]
    public void SetItemStateChangesTheUsedAndTheWornCopyAndIsCheckedAtLoad()
    {
        using TempModules modules = new();
        WriteModules(modules);
        ModuleSet set = Load(modules);
        RuleSet rules = set.Rules!;
        CampaignState state = NewCampaign(rules, set, out Character keeper);
        Definition lantern = rules.Find(DefinitionTypes.Item, "rules:lantern", out _)!;
        Definition flask = rules.Find(DefinitionTypes.Item, "rules:oil_flask", out _)!;
        keeper.Equipment.Add(ItemCopy.Default(lantern));
        state.Inventory.Add(ItemCopy.Default(flask));
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Each step burns one fuel from the worn lantern.
        List<PlayFact> step = runner.Execute("forward", DeterministicRandom.Shared);
        ItemStateFact burned = Assert.Single(step.OfType<ItemStateFact>());
        Assert.Equal(("fuel", Value.Of(2m)), (burned.State, burned.Value));
        Assert.Equal(Value.Of(2m), keeper.Equipment.CopyAt(0).State["fuel"]);

        // Using the flask sets its own copy's state after the use spent a charge.
        List<PlayFact> used = runner.Execute("use 1 oil_flask", DeterministicRandom.Shared);
        Assert.Single(used.OfType<ItemStateFact>());
        ItemCopy flaskAfter = state.Inventory.Copies.Single(copy => copy.Item == flask);
        Assert.Equal(1, flaskAfter.Charges);
        Assert.Equal(Value.Of(true), flaskAfter.State["opened"]);

        // The state survives a save.
        List<ModuleDiagnostic> problems = [];
        CampaignState restored = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(state, set)), "save.json", set, problems)!;
        Assert.Empty(problems);
        Assert.Equal(Value.Of(2m), restored.Party[0].Equipment.CopyAt(0).State["fuel"]);
        Assert.Equal(flaskAfter, restored.Inventory.Copies.Single(copy => copy.Item == flask));

        // set_item_state names a declared key and takes a value of its type.
        modules.Write("rules/broken.json", """
            [
              { "type": "item", "id": "bad_type", "name": "Bad", "kind": "misc", "cost": 1, "currency": "gold", "weight": 1, "state": { "fuel": "1" },
                "each_step": [{ "op": "set_item_state", "state": "fuel", "value": "true" }] },
              { "type": "item", "id": "bad_key", "name": "Bad", "kind": "misc", "cost": 1, "currency": "gold", "weight": 1,
                "each_step": [{ "op": "set_item_state", "state": "ammo", "value": "1" }] }
            ]
            """);
        ModuleSet broken = Load(modules, expectClean: false);
        Assert.Contains(broken.Diagnostics, problem => problem.JsonPath == "$[0].each_step[0].value" && problem.Message.Contains("item state 'fuel' is number", StringComparison.Ordinal));
        Assert.Contains(broken.Diagnostics, problem => problem.JsonPath == "$[1].each_step[0].state" && problem.Message.Contains("'ammo' is not item state", StringComparison.Ordinal));

        // It needs an item copy to run for: a condition's operations have none.
        modules.Write("rules/broken.json", """
            { "type": "condition", "id": "no_item", "name": "No item", "modifiers": [],
              "each_step": [{ "op": "set_item_state", "state": "fuel", "value": "1" }] }
            """);
        Assert.Contains(Load(modules, expectClean: false).Diagnostics, problem => problem.JsonPath == "$.each_step[0].op");
    }

    [Fact]
    public void AConsumedCopysUseStillReadsItsStateAsItWasUsed()
    {
        using TempModules modules = new();
        WriteModules(modules);
        ModuleSet set = Load(modules);
        RuleSet rules = set.Rules!;
        CampaignState state = NewCampaign(rules, set, out Character keeper);
        Definition salve = rules.Find(DefinitionTypes.Item, "rules:salve", out _)!;
        state.Inventory.Add(ItemCopy.Default(salve).With("potency", Value.Of(5m)));
        keeper.Tracks["hp"].Current = 2;
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // The salve is single-use, so it is gone before its heal reads item.state.potency.
        runner.Execute("use 1 salve", DeterministicRandom.Shared);

        Assert.Equal(7m, keeper.Tracks["hp"].Current);
        Assert.DoesNotContain(state.Inventory.Copies, copy => copy.Item == salve);
    }

    [Fact]
    public void ItemStateDefinitionsAreCheckedAndListedBySchema()
    {
        using TempModules modules = new();
        WriteModules(modules);
        modules.Write("rules/broken.json", """
            [
              { "type": "item_state", "id": "charges", "value_type": "number", "initial": "0" },
              { "type": "item_state", "id": "wet", "value_type": "boolean", "initial": "1d2" },
              { "type": "item", "id": "mislabelled", "name": "Bad", "kind": "misc", "cost": 1, "currency": "gold", "weight": 1, "state": { "lit": "3" } }
            ]
            """);
        ModuleSet broken = Load(modules, expectClean: false);
        Assert.Contains(broken.Diagnostics, problem => problem.Rule == "item-state.reserved");
        Assert.Contains(broken.Diagnostics, problem => problem.JsonPath == "$[1].initial");
        Assert.Contains(broken.Diagnostics, problem => problem.JsonPath == "$[2].state.lit" && problem.Message.Contains("item_state 'lit' is boolean", StringComparison.Ordinal));

        Assert.Contains(DefinitionTypes.All, type => type.Name == "item_state");
        Assert.Contains(OperationTypes.All, type => type.Name == "set_item_state");
    }

    private static ModuleSet Load(TempModules modules, bool expectClean = true)
    {
        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root]);
        if (expectClean)
        {
            Assert.Empty(set.Diagnostics);
        }

        return set;
    }

    private static CampaignState NewCampaign(RuleSet rules, ModuleSet set, out Character keeper)
    {
        List<ModuleDiagnostic> problems = [];
        keeper = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Ilse", "rules:keeper", null, Attributes: new Dictionary<string, decimal> { ["mind"] = 10 }),
            new DiceRoller(DeterministicRandom.Shared, 1, "test.keeper"),
            problems)!;
        Assert.Empty(problems);
        CampaignState state = CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "tale", out _)!, [keeper], 7);
        keeper = state.Party[0];
        return state;
    }

    private static void WriteModules(TempModules modules)
    {
        modules.Write("rules/module.json", """
            { "format": 1, "id": "rules", "kind": "ruleset", "version": "0.1.0", "title": "Item State Rules", "requires": [], "provenance": "Test" }
            """);
        modules.Write("rules/defs.json", """
            [
              { "type": "attribute", "id": "mind", "name": "Mind", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "slot", "id": "hand", "name": "Hand", "kinds": ["light"] },
              { "type": "item_state", "id": "fuel", "value_type": "number", "initial": "0", "description": "Turns of oil left." },
              { "type": "item_state", "id": "lit", "value_type": "boolean", "initial": "false" },
              { "type": "item_state", "id": "opened", "value_type": "boolean", "initial": "false" },
              { "type": "item_state", "id": "potency", "value_type": "number", "initial": "0" },
              { "type": "item", "id": "salve", "name": "Salve", "kind": "misc", "cost": 1, "currency": "gold", "weight": 0,
                "state": { "potency": "4" },
                "use": { "target": "self", "operations": [{ "op": "heal", "track": "hp", "amount": "item.state.potency" }] } },
              { "type": "item", "id": "lantern", "name": "Lantern", "kind": "light", "cost": 10, "currency": "gold", "weight": 1,
                "state": { "fuel": "3", "lit": "true" },
                "each_step": [{ "op": "set_item_state", "state": "fuel", "value": "max(item.state.fuel - 1, 0)" }] },
              { "type": "item", "id": "oil_flask", "name": "Oil flask", "kind": "misc", "cost": 2, "currency": "gold", "weight": 1, "charges": 2,
                "state": { "opened": "false" },
                "use": { "target": "self", "operations": [
                  { "op": "set_item_state", "state": "opened", "value": "item.state.charges < 2" },
                  { "op": "heal", "track": "hp", "amount": "0" } ] } },
              { "type": "item", "id": "charm", "name": "Charm", "kind": "misc", "cost": 1, "currency": "gold", "weight": 0 },
              { "type": "class", "id": "keeper", "name": "Keeper", "equipment": "item.kind != 'light' or item.state.fuel > 0",
                "levels": [{ "xp": 0, "hp": "10" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["mind"], "attribute_roll": "3d6", "assignment": "in-order" }
            ]
            """);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("tale/module.json", """
            { "format": 1, "id": "tale", "kind": "campaign", "version": "0.1.0", "title": "Item State Tale",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("tale/campaign.json", """
            { "type": "campaign", "id": "tale", "name": "Item State Tale",
              "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 1 } }
            """);
        modules.Write("tale/hall.json", """
            { "type": "area", "id": "hall", "name": "Hall",
              "map": ["+--+--+--+", "|        |", "+--+--+--+"],
              "entries": { "in": { "at": [0, 0], "facing": "east" } } }
            """);
    }
}
