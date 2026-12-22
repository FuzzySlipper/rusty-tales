using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>Where named character IDs come from, and characters without a class or race (#12106).</summary>
public sealed class CharacterIdTests
{
    [Fact]
    public void TwoModulesMayBothSupplyAPorter()
    {
        CharacterIds ids = new();
        CharacterSource town = new("town:porter");
        CharacterSource inn = new("inn:porter");
        CharacterSource first = new("rules:porter", KeyedBy: "town", Key: "reed_house");
        CharacterSource second = new("rules:porter", KeyedBy: "inn", Key: "reed_house");
        CharacterSource nearCave = new("town:cave_near", Inside: "guard");
        CharacterSource farCave = new("town:cave_far", Inside: "guard");
        foreach (CharacterSource source in new[] { town, inn, first, second, nearCave, farCave })
        {
            Assert.True(ids.TryClaim(source, out string problem), problem);
        }

        Assert.Equal(["inn.porter", "inn.porter.reed_house", "town.cave_far.guard", "town.cave_near.guard", "town.porter", "town.porter.reed_house"], ids.Named.Keys);
    }

    [Fact]
    public void AClashNamesBothCharacters()
    {
        CharacterIds ids = new();
        Assert.True(ids.TryClaim(new("town:hall", Inside: "guard"), out _));
        Assert.False(ids.TryClaim(new("rules:hall", KeyedBy: "town", Key: "guard"), out string problem));
        Assert.Equal("The character ID 'town.hall.guard' would name both 'guard' written inside town:hall and rules:hall created by town with the key 'guard'. Rename one of them.", problem);

        // Two definitions of the same ID in different modules, keyed alike by one caller.
        Assert.True(ids.TryClaim(new("rules:porter", KeyedBy: "town", Key: "reed"), out _));
        Assert.False(ids.TryClaim(new("other:porter", KeyedBy: "town", Key: "reed"), out problem));
        Assert.Contains("rules:porter created by town", problem, StringComparison.Ordinal);
        Assert.Contains("other:porter created by town", problem, StringComparison.Ordinal);

        Assert.False(ids.TryClaim(new("rules:porter", KeyedBy: "town", Key: "reed"), out problem));
        Assert.Contains("was already used in this campaign", problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("17")]
    [InlineData("Reed")]
    [InlineData("reed.house")]
    public void AKeyThatCouldBeMistakenForAnotherIdIsRefused(string key)
    {
        CharacterIds ids = new();
        Assert.False(ids.TryClaim(new("rules:goblin", KeyedBy: "town", Key: key), out string problem));
        Assert.Contains("can't be part of a character ID", problem, StringComparison.Ordinal);
        Assert.Empty(ids.Named);
    }

    [Fact]
    public void ARemovedKeyedResidentStaysTakenAfterReload()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, Wolf);
        CampaignState state = NewState(set);
        CharacterSource reed = new("camp:wolf", KeyedBy: "camp", Key: "reed_house");
        CharacterSource guard = new("camp:hall", Inside: "guard");
        Assert.True(state.Characters.Ids.TryClaim(reed, out _));
        Assert.True(state.Characters.Ids.TryClaim(guard, out _));
        long next = state.Characters.Ids.NextNumber;

        CampaignState loaded = Reload(set, state);
        Assert.Equal(next, loaded.Characters.Ids.NextNumber);
        Assert.Equal(state.Characters.Ids.Named, loaded.Characters.Ids.Named);
        Assert.False(loaded.Characters.Ids.TryClaim(reed, out string problem));
        Assert.Contains("never used again", problem, StringComparison.Ordinal);

        JsonObject save = JsonNode.Parse(SaveFile.ToJson(state, set))!.AsObject();
        string broken = save.ToJsonString().Replace("\"key\":\"reed_house\"", "\"key\":\"17\"", StringComparison.Ordinal);
        List<ModuleDiagnostic> problems = [];
        Assert.Null(SaveFile.Read(Encoding.UTF8.GetBytes(broken), "save", set, problems));
        Assert.Contains(problems, found => found.Message.Contains("'17' can't be part of a character ID", StringComparison.Ordinal));
    }

    [Fact]
    public void OneRulesetHasAFighterWithARaceAndAWolfWithNeither()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, Wolf);
        RuleSet rules = set.Rules!;
        CampaignState state = Reload(set, NewState(set));
        Character wolf = state.Party.Single(member => member.Name == "Grey");
        Character hero = state.Party.Single(member => member.Name == "Hero");
        Assert.Null(wolf.Race);
        Assert.Null(wolf.Class);
        Assert.Equal(0, wolf.Level);
        Assert.Equal("fighter", hero.Class!.Id);

        Evaluator evaluator = new(rules, null);
        CompiledExpression fights = rules.Expression(rules.Find(DefinitionTypes.Derived, "grip", out _)!, "$.value");
        Assert.Equal(1m, evaluator.Evaluate(fights, new Scope(hero.ToCreature(), null)).Number);
        Assert.Equal(0m, evaluator.Evaluate(fights, new Scope(wolf.ToCreature(), null)).Number);

        // Experience waits: a character with no class has no level to reach until it takes one.
        using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(1, "test");
        Assert.Empty(CharacterRules.Award(rules, wolf, 500, new DiceRoller(DeterministicRandom.Shared, stream)));
        Assert.False(wolf.LevelWaiting(rules));
    }

    [Fact]
    public void ACharactersLevelsAllHaveAClassOrAllHaveNone()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, Wolf);
        Character hero = NewState(set).Party.Single(member => member.Name == "Hero");
        JsonObject json = JsonNode.Parse(CharacterFile.ToJson(hero))!.AsObject();

        json["levels"] = JsonNode.Parse("""[{ "gain": 4 }, { "gain": 3 }]""");
        Character unclassed = Read(set, json, out _)!;
        Assert.Equal((2, null), (unclassed.Level, unclassed.Class));

        json["levels"] = JsonNode.Parse("""[{ "class": "rules:fighter", "gain": 4 }, { "gain": 3 }]""");
        Assert.Null(Read(set, json, out List<ModuleDiagnostic> problems));
        ModuleDiagnostic mixed = Assert.Single(problems);
        Assert.Equal("$.levels[1].class", mixed.JsonPath);
        Assert.Contains("all have a class or all leave it out", mixed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ImportIntoTheSameRulesetGivesNobodyAClassTheyNeverHad()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, Wolf);
        Character wolf = NewState(set).Party.Single(member => member.Name == "Grey");
        CharacterImportResult result = CharacterImport.Import(JsonDocument.Parse(CharacterFile.ToJson(wolf)).RootElement, "grey.json", set);
        Assert.NotNull(result.Character);
        Assert.Null(result.Character.Race);
        Assert.Empty(result.Character.Levels);
    }

    private const string Wolf = """ "name": "Grey", "vitals": { "tracks": { "hp": { "current": 5, "max": 5 } } }, "stats": { "str": 9 } """;

    private static Character? Read(ModuleSet set, JsonObject json, out List<ModuleDiagnostic> problems)
    {
        problems = [];
        using JsonDocument document = JsonDocument.Parse(json.ToJsonString());
        return CharacterFile.Read(document.RootElement, "person.json", "$", set, problems);
    }

    private static CampaignState NewState(ModuleSet set)
    {
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        return CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, 3);
    }

    private static CampaignState Reload(ModuleSet set, CampaignState state)
    {
        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(state, set)), "save", set, problems);
        Assert.Empty(problems);
        return loaded!;
    }

    private static ModuleSet Load(TempModules scratch, string wolf)
    {
        scratch.Module("rules", "ruleset");
        scratch.Write("rules/rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true, "min": 0 },
              { "type": "derived", "id": "grip", "name": "Grip", "value": "if self.class == 'fighter' or self.race == 'folk' then 1 else 0" },
              { "type": "race", "id": "folk", "name": "Folk" },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "4" }, { "xp": 100, "hp": "4" }] }
            ]
            """);
        scratch.Module("art", "assets");
        string campaign = scratch.Module("camp", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        scratch.Write("camp/camp.json", $$"""
            [
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } },
              { "type": "character", "id": "hero", "name": "Hero", "race": "rules:folk", "vitals": { "tracks": { "hp": { "current": 4, "max": 4 } } }, "stats": { "str": 12 }, "progression": { "levels": [{ "class": "rules:fighter", "gain": 4 }] } },
              { "type": "character", "id": "wolf", {{wolf}} },
              { "type": "campaign", "id": "main", "name": "Main", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero", "wolf"] }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(campaign, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics));
        return set;
    }
}
