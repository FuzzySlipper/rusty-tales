using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Tests.Beacons;

namespace RustyTales.Tests;

public sealed class CharacterCapabilityTests
{
    [Fact]
    public void ARegisteredCapabilityIsTypedCopiedSavedAndDescribed()
    {
        using TempModules modules = new();
        string campaignPath = DomainContractTests.WriteBeacons(modules, "[]");
        DomainRegistry domains = TalesDomains.Build([new TemperatureDomain()]);
        ModuleSet set = ModuleLoader.Load(campaignPath, [], domains: domains);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        Definition definition = rules.OfType(DefinitionTypes.Npc).Single();
        TemperatureCapability temperature = TemperatureDomain.Temperature;

        using JsonDocument block = JsonDocument.Parse("""{ "minimum": 10, "maximum": 20 }""");
        Assert.Null(Field.ShapeError(temperature.Shape.Fields, block.RootElement));
        List<(string Path, string Message)> errors = [];
        temperature.CheckDefinition(definition, block.RootElement, (path, message) => errors.Add((path, message)));
        Assert.Empty(errors);
        Character template = CampaignRunner.StartingParty(rules, campaign)!.Single();
        Assert.Null(template.Capabilities.Find(temperature));
        Assert.Null(template.Capabilities.View("temperature"));
        ((ICharacterCapability)temperature).CreateInto(definition, block.RootElement, rules,
            new DiceRoller(DeterministicRandom.Shared, 3, "temperature"), template.Capabilities);

        Character first = CampaignRunner.NewState(rules, campaign, [template], 3).Party.Single();
        Character second = CampaignRunner.NewState(rules, campaign, [template], 3).Party.Single();
        first.Capabilities.Find(temperature)!.Current = 13;
        Assert.Equal(10, template.Capabilities.Find(temperature)!.Current);
        Assert.Equal(10, second.Capabilities.Find(temperature)!.Current);
        ScriptArg view = first.Capabilities.View("temperature")!.Value;
        Assert.Equal(13m, view.RecordFields!.Single().Value.One!.Value.Number);

        // Scripts read it as a part of the character, like a built-in one, and only of those who have it.
        CharacterView part = Assert.Single(domains.CharacterViews, entry => entry.Id == "temperature");
        CampaignRunner warm = new(rules, CampaignRunner.NewState(rules, campaign, [first], 3));
        CampaignContext context = new(warm, null, []);
        string id = warm.State.Party.Single().Id;
        Assert.True(part.Has(context, id));
        Assert.Equal(13m, part.Fields.Single().Read(context, id).One!.Value.Number);
        CampaignRunner without = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 3));
        Assert.False(part.Has(new CampaignContext(without, null, []), without.State.Party.Single().Id));

        CampaignState state = CampaignRunner.NewState(rules, campaign, [first], 3);
        first.Capabilities.Find(temperature)!.Current = 17;
        Assert.Equal(13, state.Party.Single().Capabilities.Find(temperature)!.Current);
        string json = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(json), "capability.save.json", set, problems);
        Assert.Empty(problems);
        Assert.Equal(13, loaded!.Party.Single().Capabilities.Find(temperature)!.Current);

        using StringWriter output = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "character-capabilities", "--json"], output, modules.Root, domains));
        using JsonDocument schema = JsonDocument.Parse(output.ToString());
        JsonElement described = schema.RootElement.GetProperty("capabilities").EnumerateArray().Single();
        Assert.Equal("temperature", described.GetProperty("name").GetString());
        Assert.Equal(10, described.GetProperty("example").GetProperty("minimum").GetInt32());

        using JsonDocument invalid = JsonDocument.Parse("""{ "minimum": 20, "maximum": 10 }""");
        temperature.CheckDefinition(definition, invalid.RootElement, (path, message) => errors.Add((path, message)));
        Assert.Contains(errors, problem => problem.Path == "$.minimum" && problem.Message.Contains("maximum", StringComparison.Ordinal));
    }

    [Fact]
    public void ACharacterFileReportsAnUnknownOrUnreadableCapabilityAtItsPath()
    {
        using TempModules modules = new();
        string campaignPath = DomainContractTests.WriteBeacons(modules, "[]");
        DomainRegistry domains = TalesDomains.Build([new TemperatureDomain()]);
        ModuleSet set = ModuleLoader.Load(campaignPath, [], domains: domains);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics));
        Character character = CampaignRunner.StartingParty(set.Rules!, set.Rules!.OfType(DefinitionTypes.Campaign).Single())!.Single();
        character.Capabilities.Set(TemperatureDomain.Temperature, new TemperatureState(10, 20, 13));

        JsonObject json = JsonNode.Parse(CharacterFile.ToJson(character))!.AsObject();
        json["capabilities"]!["temperature"]!["version"] = 2;
        using JsonDocument wrongVersion = JsonDocument.Parse(json.ToJsonString());
        List<ModuleDiagnostic> problems = [];
        Assert.Null(CharacterFile.Read(wrongVersion.RootElement, "person.json", "$", set, problems));
        Assert.Contains(problems, problem => problem.JsonPath == "$.capabilities.temperature.version" && problem.Message.Contains("version 2", StringComparison.Ordinal));

        json["capabilities"]!["temperature"]!["version"] = 1;
        json["capabilities"]!["temperature"]!["state"]!["current"] = "warm";
        using JsonDocument wrongState = JsonDocument.Parse(json.ToJsonString());
        problems.Clear();
        Assert.Null(CharacterFile.Read(wrongState.RootElement, "person.json", "$", set, problems));
        Assert.Contains(problems, problem => problem.JsonPath == "$.capabilities.temperature.state.current");

        json["capabilities"]!["unknown"] = new JsonObject { ["version"] = 1, ["state"] = new JsonObject() };
        using JsonDocument unknown = JsonDocument.Parse(json.ToJsonString());
        problems.Clear();
        Assert.Null(CharacterFile.Read(unknown.RootElement, "person.json", "$", set, problems));
        Assert.Contains(problems, problem => problem.JsonPath == "$.capabilities.unknown" && problem.Message.Contains("cannot be read", StringComparison.Ordinal));
    }
}
