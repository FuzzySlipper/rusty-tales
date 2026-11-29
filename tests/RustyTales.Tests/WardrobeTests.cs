using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;

namespace RustyTales.Tests;

/// <summary>
/// Wardrobes: a figure sheet's puppet names outfit and head choices, a
/// character's look picks a sheet and choices, and item figures dress the
/// characters who have the item equipped.
/// </summary>
public sealed class WardrobeTests
{
    private static string Image(string name) => Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "images", name);

    /// <summary>An art module with a wardrobe sheet, and an extension of classic that dresses its plate mail.</summary>
    private static (TempModules Modules, string House, string[] Search) Wardrobe()
    {
        TempModules modules = new();
        string art = modules.Module("art", "assets");
        File.Copy(Image("rgba-32x96.png"), Path.Combine(art, "a.png"));
        Directory.CreateDirectory(Path.Combine(art, "puppets"));
        File.WriteAllBytes(Path.Combine(art, "puppets", "body.clm"), [.. "NYANPASU"u8, 5, 0, 3, 0]);
        modules.Write("art/body.json", """
            { "type": "asset", "id": "body", "media": "sheet", "file": "a.png", "puppet": "puppets/body.clm", "frame_size": [32, 48], "faces": "right", "height": 1,
              "wardrobe": { "outfit": ["tunic", "plate"], "head": ["elder", "braided"] } }
            """);
        string house = modules.Module("house", "extension", requires: $"{TempModules.Require("classic", "*")}, {TempModules.Require("art", "*")}");
        modules.Write("house/plate.json", """{ "type": "figure", "id": "plate", "item": "classic:plate_mail", "wears": { "outfit": "plate" } }""");
        return (modules, house, [modules.Root, Path.Combine(Rules.RepositoryRoot, "modules")]);
    }

    private static Character Someone(ModuleSet set, string name) => new()
    {
        Name = name,
        Modules = Character.StampsOf(set),
        Race = null,
        Creation = set.Rules!.OfType(DefinitionTypes.CharacterCreation).First(),
    };

    [Fact]
    public void AnEquippedItemsFigureDressesTheWearerOverItsOwnLook()
    {
        (TempModules modules, string house, string[] search) = Wardrobe();
        using TempModules owned = modules;
        ModuleSet set = ModuleLoader.Load(house, search);
        Assert.Empty(set.Diagnostics);
        Definition plate = set.Rules!.Find(DefinitionTypes.Item, "classic:plate_mail", out _)!;
        Assert.Equal("plate", set.Rules.Wears[plate]["outfit"]);

        Character knight = Someone(set, "Knight");
        List<ModuleDiagnostic> problems = [];
        Assert.True(CharacterFigure.SetLook(set.Rules, knight, "art:body", new Dictionary<string, string> { ["head"] = "braided", ["outfit"] = "tunic" }, problems));
        Assert.Empty(problems);

        // Its own look: the second head, the first outfit (a choice's place sets the param).
        FigureDress own = CharacterFigure.Dress(set.Rules, knight)!;
        Assert.Equal("art:body", own.Sheet.QualifiedId);
        Assert.Equal(new Dictionary<string, int> { ["head"] = 2, ["outfit"] = 1 }, own.Params);

        // Equipping the plate mail puts the plate on in place of the tunic; the head stays.
        knight.Equipment.Add(plate);
        FigureDress dressed = CharacterFigure.Dress(set.Rules, knight)!;
        Assert.Equal(new Dictionary<string, int> { ["head"] = 2, ["outfit"] = 2 }, dressed.Params);
        Assert.Equal(plate, dressed.Worn.Single(choice => choice.Param == "outfit").Item);

        // The look is saved with the character and read back checked.
        string json = CharacterFile.ToJson(knight);
        using JsonDocument saved = JsonDocument.Parse(json);
        Assert.Equal("braided", saved.RootElement.GetProperty("look").GetProperty("choices").GetProperty("head").GetString());
    }

    [Fact]
    public void LooksAndWearsNameChoicesTheirSheetsDeclare()
    {
        (TempModules modules, string house, string[] search) = Wardrobe();
        using TempModules owned = modules;
        modules.Write("house/plate.json", """{ "type": "figure", "id": "plate", "item": "classic:plate_mail", "wears": { "outfit": "chain" } }""");
        modules.Write("house/dagger.json", """{ "type": "figure", "id": "dagger", "item": "classic:dagger", "wears": { "cloak": "red" }, "sprite": "art:body" }""");
        modules.Write("house/bare.json", """{ "type": "figure", "id": "bare", "monster": "classic:giant_rat" }""");
        modules.Write("art/pic.json", """{ "type": "asset", "id": "pic", "media": "image", "file": "a.png" }""");
        modules.Write("house/mace.json", """{ "type": "figure", "id": "mace", "item": "classic:heavy_mace", "icon": "art:pic" }""");
        modules.Write("art/still.json", """{ "type": "asset", "id": "still", "media": "sheet", "file": "a.png", "frame_size": [32, 48], "wardrobe": { "outfit": ["tunic", "tunic"] } }""");
        ModuleSet set = ModuleLoader.Load(house, search);
        Assert.Equal(
            [
                ("asset.wardrobe", "still.json", "$.wardrobe"),
                ("figure.item", "dagger.json", "$.sprite"),
                ("figure.sprite", "bare.json", "$.sprite"),
                ("figure.wears", "dagger.json", "$.wears.cloak"),
                ("figure.wears", "plate.json", "$.wears.outfit"),
            ],
            set.Diagnostics.Select(diagnostic => (diagnostic.Rule, Path.GetFileName(diagnostic.File!), diagnostic.JsonPath!)).Order());
        Assert.Contains("tunic, plate", set.Diagnostics.Single(diagnostic => diagnostic.JsonPath == "$.wears.outfit").Message, StringComparison.Ordinal);

        // A look's choices come from its sheet's wardrobe.
        modules.Write("art/still.json", """{ "type": "asset", "id": "still", "media": "sheet", "file": "a.png", "frame_size": [32, 48] }""");
        File.Delete(Path.Combine(house, "dagger.json"));
        File.Delete(Path.Combine(house, "bare.json"));
        modules.Write("house/plate.json", """{ "type": "figure", "id": "plate", "item": "classic:plate_mail", "wears": { "outfit": "plate" } }""");
        set = ModuleLoader.Load(house, search);
        Assert.Empty(set.Diagnostics);

        // An item figure may only give the item an icon.
        Definition mace = set.Rules!.Find(DefinitionTypes.Item, "classic:heavy_mace", out _)!;
        Assert.Equal("art:pic", set.Rules.ItemIcons[mace].QualifiedId);
        Assert.False(set.Rules.Wears.ContainsKey(mace));
        List<ModuleDiagnostic> problems = [];
        Assert.False(CharacterFigure.SetLook(set.Rules!, Someone(set, "Elf"), "art:body", new Dictionary<string, string> { ["head"] = "pointy" }, problems));
        ModuleDiagnostic problem = Assert.Single(problems);
        Assert.Equal("$.look.choices.head", problem.JsonPath);
        Assert.Contains("elder, braided", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheWizardryPartyIsDressedByItsArmourOnWardrobePuppets()
    {
        string modulesRoot = Path.Combine(Rules.RepositoryRoot, "modules");
        ModuleSet set = ModuleLoader.Load(Path.Combine(modulesRoot, "wizardry-delve"), [modulesRoot]);
        Assert.Empty(set.Diagnostics);
        List<Character> party = CampaignRunner.StartingParty(set.Rules!, set.Rules!.OfType(DefinitionTypes.Campaign).Single())!;
        Dictionary<string, string> outfits = party.ToDictionary(
            member => member.Name,
            member => CharacterFigure.Dress(set.Rules, member)!.Worn.Single(choice => choice.Param == "outfit").Choice);
        Assert.Equal(
            new Dictionary<string, string> { ["Roland"] = "plate", ["Seraphina"] = "vestments", ["Malakor"] = "robe", ["Corvus"] = "leather" },
            outfits);

        // Each wardrobe sheet's choices are params its puppet really has, as many as the sheet names.
        using EngineTestHost host = EngineTestHost.Create();
        foreach (Definition sheet in party.Select(member => CharacterFigure.SheetOf(set.Rules, member)!).Distinct())
        {
            byte[] clm = File.ReadAllBytes(Path.Combine(modulesRoot, sheet.Module, sheet.Json.GetProperty("puppet").GetString()!));
            HashSet<string> parameters = host.Call(engine =>
            {
                PuppetResourceInfo made = engine.Puppets.CreatePuppetResource(new PuppetResourceCreateRequest(clm));
                HashSet<string> names = engine.Puppets.ReadPuppetParameters(made.Resource).ToArray().Select(parameter => parameter.Name).ToHashSet();
                made.Resource.Dispose();
                return names;
            });

            foreach (string param in CharacterFigure.Wardrobe(sheet).Keys)
            {
                Assert.Contains(param, parameters);
            }
        }
    }
}
