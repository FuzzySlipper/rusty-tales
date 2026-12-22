using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>The people an area writes are characters like any other, who live there (#12111).</summary>
public sealed class AreaCharactersTests
{
    [Fact]
    public void AnAreasPeopleAreDefinitionsThatOthersInheritAndPatch()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics));
        RuleSet rules = set.Rules!;
        string[] ids = [.. rules.OfType(DefinitionTypes.Character).Select(character => character.QualifiedId).Order(StringComparer.Ordinal)];
        Assert.Equal(
            ["ac-camp:annex.guard", "ac-camp:annex.smith", "ac-camp:hero", "ac-camp:sentry", "ac-camp:yard.guard", "ac-camp:yard.smith", "ac-rules:hall.warden"],
            ids);

        // A patch reaches someone in another module's area, and the guard is a sentry in all it doesn't say itself.
        Assert.Equal("Old Warden", rules.Find(DefinitionTypes.Character, "ac-rules:hall.warden", out _)!.Name);
        Definition guard = rules.Find(DefinitionTypes.Character, "ac-camp:yard.guard", out _)!;
        Assert.Equal("Sentry", guard.Name);
        Assert.Equal("wander", guard.Json.GetProperty("behavior").GetProperty("movement").GetString());
        Assert.Equal(2, guard.Json.GetProperty("behavior").GetProperty("radius").GetInt32());
    }

    [Fact]
    public void EveryoneIsInTheCampaignFromItsStartAndKeepsWhatTheyDidWhereverTheyAre()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics));
        CampaignRunner runner = Start(set);
        Assert.Equal(("ac-camp:annex", 1, 0), PlaceOf(runner, "ac-camp.annex.smith"));

        // Nobody has been to the annex; its smith can still be changed there, and only that one is.
        string said = Say(runner, "change");
        Assert.True(said.EndsWith("changed", StringComparison.Ordinal), said);
        runner = Reload(set, runner);
        Assert.Equal(("ac-camp:yard", 3, 0), PlaceOf(runner, "ac-camp.annex.smith"));
        Assert.Equal(("ac-camp:yard", 2, 0), PlaceOf(runner, "ac-camp.yard.smith"));
        Assert.Equal("forging true true", Say(runner, "inquire annex"));
        Assert.Equal("default false false", Say(runner, "inquire yard"));
        Assert.Equal(
            ["ac-camp.annex.smith", "ac-camp.yard.guard", "ac-camp.yard.smith"],
            runner.Actors.InArea().Select(actor => actor.Id).Order(StringComparer.Ordinal));
        Assert.Single(runner.State.Characters.AllCharacters.All, character => character.Id == "ac-camp.annex.smith");
    }

    [Fact]
    public void SomeoneWithoutHealthOfTheirOwnSavesAndLoadsWithoutAWord()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        CampaignRunner runner = Start(set);
        Assert.False(Who(runner, "ac-camp.yard.smith").HasVitals);

        List<ModuleDiagnostic> problems = [];
        Assert.NotNull(SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "save.json", set, problems));
        Assert.Empty(problems);
    }

    [Theory]
    [InlineData("""{ "name": "Nobody" }""", "area.characters", ".characters[0].id")]
    [InlineData("""{ "id": "a", "type": "character", "name": "A" }""", "area.characters", ".characters[0].type")]
    [InlineData("""{ "id": "a", "name": "A", "position": { "at": [0, 0] } }, { "id": "a", "name": "B", "position": { "at": [1, 0] } }""", "area.characters", ".characters[1].id")]
    [InlineData("""{ "id": "a", "name": "A", "position": { "at": [40, 0] } }""", "character.position", ".characters[0].position")]
    [InlineData("""{ "id": "a", "name": "A", "position": { "at": [1, 0] }, "behavior": { "movement": "patrol" } }""", "character.behavior", ".characters[0].behavior.waypoints")]
    public void WhatIsWrongWithSomeoneIsReportedWhereItIsWritten(string characters, string rule, string path)
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, characters);
        ModuleDiagnostic problem = Assert.Single(set.Diagnostics, diagnostic => diagnostic.Rule == rule);
        Assert.Equal("camp.json", Path.GetFileName(problem.File));
        Assert.EndsWith(path, problem.JsonPath, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAreaThatStillHasActorsIsPointedToTheGuide()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, field: "actors");
        Assert.Contains(set.Diagnostics, problem => problem.JsonPath!.EndsWith(".actors", StringComparison.Ordinal)
            && problem.Message.Contains("area-characters.md", StringComparison.Ordinal));
    }

    private static Character Who(CampaignRunner runner, string id) => runner.State.Characters.AllCharacters.Find(id)!;

    private static (string Area, int X, int Y) PlaceOf(CampaignRunner runner, string id) =>
        Who(runner, id).Position is CharacterPosition at ? (at.Area.QualifiedId, at.X, at.Y) : ("", 0, 0);

    private static string Say(CampaignRunner runner, string command) =>
        string.Join('\n', runner.Execute(command, DeterministicRandom.Shared).Select(fact => fact is TextFact said ? said.Text : fact.Describe()));

    private static CampaignRunner Start(ModuleSet set)
    {
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 3));
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static CampaignRunner Reload(ModuleSet set, CampaignRunner runner)
    {
        List<ModuleDiagnostic> problems = [];
        CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "save.json", set, problems);
        Assert.Empty(problems);
        return new CampaignRunner(set.Rules!, state!);
    }

    private const string People = """
        { "id": "smith", "name": "Smith", "position": { "at": [2, 0] } },
        { "id": "guard", "extends": "sentry", "position": { "at": [5, 0] }, "behavior": { "radius": 2 } }
        """;

    private static ModuleSet Load(TempModules scratch, string characters = People, string field = "characters")
    {
        scratch.Module("ac-art", "assets");
        scratch.Module("ac-rules", "ruleset");
        string campaignPath = scratch.Module("ac-camp", "campaign", requires: TempModules.Require("ac-rules", "^0.1.0") + ", " + TempModules.Require("ac-art", "^0.1.0"));
        scratch.Manifest("ac-camp", """
            { "format": 1, "id": "ac-camp", "kind": "campaign", "version": "0.1.0", "title": "Yard",
              "requires": [{ "id": "ac-rules", "version": "^0.1.0" }, { "id": "ac-art", "version": "^0.1.0" }],
              "provenance": "Test.", "scripts": { "files": ["scripts/yard.ts"] } }
            """);
        scratch.Write("ac-camp/scripts/out/yard.js", """
            command("change", () => {
              const smith = "ac-camp.annex.smith";
              op({ op: "set_position", character: smith, position: { area: "ac-camp:yard", at: [3, 0] } });
              op({ op: "set_behavior", character: smith, state: "forging" });
              op({ op: "apply", do: { op: "set_character_tag", character: smith, add_tag: "busy" } });
              op({ op: "run_event", event: "ac-camp:remember" });
              say("changed");
            });
            command("inquire", (words) => {
              const id = `ac-camp.${words[1]}.smith`;
              say(`${character(id).has("behavior") ? character(id).behavior.state : expr(`behavior_state('${id}')`)} ${expr(`character_has_tag('${id}', 'busy')`)} ${expr(`memory_flag('${id}', 'paid')`)}`);
            });
            """);
        scratch.Write("ac-rules/rules.json", """
            [
              { "type": "attribute", "id": "wit", "name": "Wit", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Health", "min": "0", "max": "10" },
              {
                "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+--+--+", "|        |", "+--+--+--+"],
                "characters": [{ "id": "warden", "name": "Warden", "position": { "at": [2, 0] } }],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              }
            ]
            """);
        bool whole = characters == People && field == "characters";
        scratch.Write("ac-camp/camp.json", $$"""
            [
              {
                "type": "area", "id": "yard", "name": "Yard",
                "map": ["+--+--+--+--+--+--+--+--+", "|                       |", "+--+--+--+--+--+--+--+--+"],
                "{{field}}": [{{characters}}],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {{(whole ? """
              { "type": "area", "id": "annex", "name": "Annex", "extends": "yard", "characters": [
                { "id": "smith", "name": "Smith", "position": { "at": [1, 0] } }, { "id": "guard", "extends": "yard.guard", "position": { "at": [4, 0] } } ] },
              { "type": "patch", "id": "older", "target_type": "character", "target": "ac-rules:hall.warden", "set": { "name": "Old Warden" } },
              """ : "")}}
              { "type": "character", "id": "sentry", "name": "Sentry", "behavior": { "movement": "wander", "radius": 5 } },
              { "type": "event", "id": "remember", "kind": "set_memory", "who": "ac-camp.annex.smith", "key": "paid", "value": "true" },
              { "type": "character", "id": "hero", "name": "Hero", "vitals": { "tracks": { "hp": { "current": 10 } } } },
              {
                "type": "campaign", "id": "camp", "name": "Yard",
                "start": { "area": "yard", "entry": "start" }, "party": { "min": 1, "max": 2 }, "starting_party": ["hero"]
              }
            ]
            """);
        return ModuleLoader.Load(campaignPath, [scratch.Root]);
    }
}
