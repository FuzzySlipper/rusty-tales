using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using System.Text.Json;
using RustyTales.Core.Domains;
using System.Text;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;

namespace RustyTales.Tests;

/// <summary>
/// Packs and slots: a campaign's grid packs (shared or one each, with a
/// space count) and a ruleset's equipment slots, changed by the move command
/// the Game's drag and drop sends.
/// </summary>
public sealed class PackTests
{
    /// <summary>The shop fixture's original ruleset with a hand and two ring fingers, and a campaign of small, separate packs.</summary>
    private static (ModuleSet Set, List<Character> Party, Definition Campaign, TempModules Modules) Fixture(string inventory)
    {
        TempModules modules = new();
        string campaign = ShopTests.Fixture(modules);
        modules.Write("rules/slots.json", """
            [
              { "type": "slot", "id": "hand", "name": "Hand", "kinds": ["weapon"] },
              { "type": "slot", "id": "ring", "name": "Ring", "kinds": ["ring"], "count": 2 }
            ]
            """);
        modules.Write("rules/rings.json", """
            [
              { "type": "item", "id": "copper", "name": "Copper ring", "kind": "ring", "cost": 1, "currency": "gold", "weight": 0 },
              { "type": "item", "id": "silver", "name": "Silver ring", "kind": "ring", "cost": 2, "currency": "gold", "weight": 0 },
              { "type": "item", "id": "gold", "name": "Gold ring", "kind": "ring", "cost": 3, "currency": "gold", "weight": 0 }
            ]
            """);
        modules.Write("tale/campaign.json", $$"""{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 }, "inventory": {{inventory}} }""");
        ModuleSet set = ModuleLoader.Load(campaign, [modules.Root]);
        Assert.Empty(set.Diagnostics);
        return (set, ShopTests.Party(modules, campaign, set), set.Rules!.Find(DefinitionTypes.Campaign, "tale", out _)!, modules);
    }

    [Fact]
    public void MovesFillSlotsSwapOccupantsAndKeepEachMembersPackWithinItsSpaces()
    {
        (ModuleSet set, List<Character> party, Definition campaign, TempModules modules) = Fixture("""{ "shared": false, "spaces": 4, "columns": 2 }""");
        using TempModules owned = modules;
        Definition Item(string id) => set.Rules!.Find(DefinitionTypes.Item, id, out _)!;
        (Definition blade, Definition tool, Definition copper, Definition silver, Definition gold) = (Item("blade"), Item("tool"), Item("copper"), Item("silver"), Item("gold"));

        // What the party finds goes to the first member with a free space: A takes four, B the fifth.
        CampaignState state = CampaignRunner.NewState(set.Rules!, campaign, party, 3);
        state.Inventory.AddRange([blade, copper, silver, gold, tool]);
        CampaignRunner runner = new(set.Rules!, state);
        runner.Packs.Settle(state);
        (Character a, Character b) = (state.Party[0], state.Party[1]);
        Assert.Empty(state.Inventory);
        Assert.Equal([blade, copper, silver, gold], a.Pack.Cells);
        Assert.Equal([tool], b.Pack.Cells);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            List<PlayFact> Run(string command) => runner.Execute(command, new EngineRandom(engine.Random));
            string Refusal(string command) => Assert.IsType<RefusedFact>(Assert.Single(Run(command))).Reason;
            Definition? At(Character who, string slot, int position)
            {
                int index = EquipmentSlots.IndexAt(set.Rules!, who.Equipment, set.Rules!.Slots.Single(each => each.Id == slot), position);
                return index < 0 ? null : who.Equipment[index];
            }

            // Into whichever slot takes it, and into a named one; the cell they leave stays empty.
            Assert.True(Assert.Single(Run("move 1/pack/1 1/worn").OfType<EquipmentFact>()).Equipped);
            Run("move 1/pack/2 1/ring/2");
            Run("move 1/pack/3 1/worn");
            Assert.Equal((blade, copper, silver), (At(a, "hand", 0), At(a, "ring", 0), At(a, "ring", 1)));
            Assert.Equal([null, null, null, gold], a.Pack.Cells);

            // Onto a full place: the two swap.
            Run("move 1/pack/4 1/ring/1");
            Assert.Equal((gold, silver), (At(a, "ring", 0), At(a, "ring", 1)));
            Assert.Equal(copper, a.Pack[3]);
            Run("move 1/ring/2 1/ring/1");
            Assert.Equal((silver, gold), (At(a, "ring", 0), At(a, "ring", 1)));

            // Refusals say why and change nothing.
            Assert.Contains("Hand takes weapon items", Refusal("move 1/pack/4 1/hand"), StringComparison.Ordinal);
            Assert.Contains("no equipment slot takes gear items", Refusal("move 2/pack/1 2/worn"), StringComparison.Ordinal);
            Assert.Contains("each member carries their own pack", Refusal("move pack/1 1/worn"), StringComparison.Ordinal);
            Assert.Contains("4 spaces", Refusal("move 1/pack/4 1/pack/5"), StringComparison.Ordinal);
            Assert.Equal(copper, a.Pack[3]);

            // To another member's first free space, until it is full.
            Run("move 1/pack/4 2/pack");
            Assert.Equal([tool, copper], b.Pack.Cells);
            b.Pack.AddRange([Item("tool"), Item("tool")]);
            Assert.Contains("is full (4 spaces)", Refusal("move 1/hand 2/pack"), StringComparison.Ordinal);
            Assert.Contains("Tool can't take Blade's place", Refusal("move 1/hand 2/pack/1"), StringComparison.Ordinal);
            Assert.Equal(blade, At(a, "hand", 0));

            // Discarding frees the space for good.
            Assert.IsType<DiscardedFact>(Assert.Single(Run("discard 2/pack/1")));
            Assert.Equal([null, copper, tool, tool], b.Pack.Cells);
            Run("move 1/hand 2/pack");
            Assert.Equal(blade, b.Pack[0]);
            Assert.Null(At(a, "hand", 0));
        });

        // A save keeps every cell where it was.
        List<ModuleDiagnostic> problems = [];
        CampaignState restored = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(state, set)), "packs", set, problems)!;
        Assert.Empty(problems);
        Assert.Equal(b.Pack.Cells.Select(item => item?.QualifiedId), restored.Party[1].Pack.Cells.Select(item => item?.QualifiedId));
        Assert.Equal(a.Equipment.Select(item => item.QualifiedId), restored.Party[0].Equipment.Select(item => item.QualifiedId));
    }

    [Fact]
    public void ASharedPackKeepsItsGapsAndRefusesAPurchaseWithNoRoom()
    {
        (ModuleSet set, List<Character> party, Definition campaign, TempModules modules) = Fixture("""{ "spaces": 2, "columns": 2 }""");
        using TempModules owned = modules;
        Definition blade = set.Rules!.Find(DefinitionTypes.Item, "blade", out _)!;
        party[0].Pack.Add(blade);
        CampaignState state = CampaignRunner.NewState(set.Rules!, campaign, party, 5);
        Assert.Equal([blade], state.Inventory.Cells);
        Assert.Empty(state.Party[0].Pack);
        CampaignRunner runner = new(set.Rules!, state);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            runner.Execute("move pack/1 pack/2", new EngineRandom(engine.Random));
            Assert.Equal([null, blade], state.Inventory.Cells);
            state.Inventory.Put(0, blade);
            ShopDomain.StateOf(state.Domains).Open = set.Rules.Find(DefinitionTypes.Event, "store", out _);
            RefusedFact full = Assert.IsType<RefusedFact>(Assert.Single(runner.Execute("buy 1", new EngineRandom(engine.Random))));
            Assert.Contains("the party's pack is full (2 spaces)", full.Reason, StringComparison.Ordinal);
        });

        ShopDomain.StateOf(state.Domains).Open = null;
        List<ModuleDiagnostic> problems = [];
        CampaignState restored = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(state, set)), "shared", set, problems)!;
        Assert.Empty(problems);
        Assert.Equal(2, restored.Inventory.Cells.Count);
    }

    [Theory]
    [InlineData("""{ "spaces": 10, "columns": 4 }""", "$.inventory.spaces", "Use 8 or 12")]
    [InlineData("""{ "spaces": 0 }""", "$.inventory.spaces", "at least 1 space")]
    public void SpacesFillWholeRows(string inventory, string path, string message)
    {
        using TempModules modules = new();
        string campaign = ShopTests.Fixture(modules);
        modules.Write("tale/campaign.json", $$"""{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 }, "inventory": {{inventory}} }""");
        ModuleSet set = ModuleLoader.Load(campaign, [modules.Root]);
        ModuleDiagnostic spaces = Assert.Single(set.Diagnostics, diagnostic => diagnostic.Rule == "campaign.inventory");
        Assert.Equal(path, spaces.JsonPath);
        Assert.Contains(message, spaces.Message, StringComparison.Ordinal);

        // A bad slot is the ruleset's error; the pack domain checks a set without one.
        modules.Write("rules/slot.json", """{ "type": "slot", "id": "worn", "name": "Worn", "kinds": [] }""");
        ModuleSet badSlot = ModuleLoader.Load(campaign, [modules.Root]);
        Assert.Equal(["slot.id", "slot.kinds"], badSlot.Diagnostics.Where(diagnostic => diagnostic.Rule.StartsWith("slot.", StringComparison.Ordinal)).Select(diagnostic => diagnostic.Rule).Order());
    }

    [Fact]
    public void ACampaignRunsWithoutThePackEquipmentAndLootDomains()
    {
        using TempModules modules = new();
        string campaign = ShopTests.Fixture(modules);
        DomainRegistry noItems = DomainRegistry.Build(
            [.. TalesDomains.BuiltIn.Where(domain => domain is not (PackDomain or EquipmentDomain or LootDomain))],
            TalesDomains.DefaultWorld);
        ModuleSet set = ModuleLoader.Load(campaign, [modules.Root], domains: noItems);
        Assert.Empty(set.Diagnostics);
        List<Character> party = ShopTests.Party(modules, campaign, set);
        CampaignRunner runner = new(set.Rules!, CampaignRunner.NewState(set.Rules!, set.Rules!.Find(DefinitionTypes.Campaign, "tale", out _)!, party, 1));
        party = [.. runner.State.Party];

        // No shared pack: what the party buys goes into a member's own pack.
        Assert.False(runner.Packs.Shared);
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("buy 1", DeterministicRandom.Shared);
        Assert.Equal("tool", Assert.Single(party[0].Pack).Id);
        Assert.Empty(runner.State.Inventory);
        Assert.Contains(runner.Execute("leave", DeterministicRandom.Shared), fact => fact is TextFact { Text: "Safe travels." });

        Assert.Contains(runner.Execute("status", DeterministicRandom.Shared), fact => fact is not RefusedFact);
        Assert.IsType<MovedFact>(Assert.Single(runner.Execute("forward", DeterministicRandom.Shared)));

        // The item commands are the domain's: without it, nothing takes them.
        foreach (string command in new[] { "equip 1 tool", "use 1 tool", "discard pack/1" })
        {
            Assert.IsType<RefusedFact>(Assert.Single(runner.Execute(command, DeterministicRandom.Shared)));
        }

        // The interaction domain's use … on aims at an object here; the equipment domain's own use is gone.
        Assert.DoesNotContain(noItems.Commands, command => command.Verb is "equip" or "discard" || (command.Verb == "use" && !command.Syntax.Any(syntax => syntax.Contains(" on "))));
        Assert.DoesNotContain(noItems.Kinds, kind => kind.Shape.Name == "treasure");
        Assert.Contains(TalesDomains.Default.Kinds, kind => kind.Shape.Name == "treasure");

        // Its saves have neither section, and load back to the same game.
        string saved = SaveFile.ToJson(runner.State, set);
        using (JsonDocument doc = JsonDocument.Parse(saved))
        {
            JsonElement sections = doc.RootElement.GetProperty("sections");
            Assert.False(sections.TryGetProperty("pack", out _));
            Assert.False(sections.TryGetProperty("loot", out _));
        }

        List<ModuleDiagnostic> problems = [];
        CampaignState resumed = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "save.json", set, problems)!;
        Assert.Empty(problems);
        Assert.Equal(saved, SaveFile.ToJson(resumed, set));
    }

    [OptionalSiblingRepoFact("tales-shorts", "modules/wizardry-delve/module.json")]
    public void TheWizardryPartyCarriesItsOwnPacksAndWearsAWeaponAndArmour()
    {
        string root = Rules.TalesShortsModulesRoot;
        ModuleSet set = ModuleLoader.Load(Path.Combine(root, "wizardry-delve"), [root]);
        Assert.Empty(set.Diagnostics);
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, 1);
        CampaignRunner runner = new(set.Rules, state);
        Assert.Equal(new PackRules(false, 12, 6), runner.Packs);
        Assert.All(set.Rules.OfType(DefinitionTypes.Item), item => Assert.Equal($"wizardry-art:{item.Id}_icon", set.Rules.ItemIcons[item].QualifiedId));
        Assert.Empty(state.Inventory);

        Character corvus = state.Party.Single(member => member.Name == "Corvus");
        Assert.Equal(["wizardry-rules:tonic", null, "wizardry-rules:iron_dagger"], corvus.Pack.Cells.Select(item => item?.QualifiedId));
        Assert.Equal(["weapon", "armour"], EquipmentSlots.Place(set.Rules, corvus.Equipment).Select(place => place!.Slot.Id));

        // Corvus swaps the spare dagger into his hand; the one he held takes its cell.
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine => runner.Execute("move 4/pack/3 4/weapon", new EngineRandom(engine.Random)));
        Assert.Equal("wizardry-rules:iron_dagger", corvus.Pack[2]!.QualifiedId);
        Assert.Equal(2, corvus.Equipment.Count);
    }
}
