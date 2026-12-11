using RustyTales.Core.Domains;
using System.Text;
using System.Text.Json.Nodes;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using static RustyTales.Tests.TempModules;

using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;

namespace RustyTales.Tests;

public sealed class SearchTests
{
    [Fact]
    public void SearchUsesTheAreaCheckRevealsASecretAndSavesIt()
    {
        using TempModules modules = new();
        string campaign = modules.Module("tale", "campaign", requires: $"{Require("classic", "*")}, {Require("placeholder-art", "*")}");
        modules.Write("tale/search.json", """{ "type": "check", "id": "search", "name": "Search", "roll": "1", "target": "1", "succeeds": "at-least" }""");
        modules.Write("tale/hall.json", """{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+", "|  S  |", "+--+--+"], "search": "search", "entries": { "in": { "at": [0, 0], "facing": "east" } } }""");
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 } }""");
        ModuleSet set = ModuleLoader.Load(campaign, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.Empty(set.Diagnostics);

        using TempModules scratch = new();
        CampaignTests.WriteParty(scratch, Rules.ClassicPath);
        List<ModuleDiagnostic> characterProblems = [];
        Character party = CharacterFile.Read(Path.Combine(scratch.Root, "ada.json"), set, characterProblems)!;
        Assert.Empty(characterProblems);
        Definition tale = set.Rules!.Find(DefinitionTypes.Campaign, "tale", out _)!;
        Definition hall = set.Rules.Find(DefinitionTypes.Area, "tale:hall", out _)!;
        CampaignState state = CampaignRunner.NewState(set.Rules, tale, [party], 11);
        CampaignRunner runner = new(set.Rules, state);

        using EngineTestHost host = EngineTestHost.Create();
        List<PlayFact> blocked = host.Call(engine => runner.Execute("forward", new EngineRandom(engine.Random)));
        Assert.Contains(blocked, fact => fact is RefusedFact refused && refused.Reason.Contains("wall", StringComparison.Ordinal));
        List<PlayFact> facts = host.Call(engine => runner.Execute("search", new EngineRandom(engine.Random)));
        SearchFact result = Assert.Single(facts.OfType<SearchFact>());
        Assert.True(result.Found);
        AreaMap playerMap = runner.Grid.PlayerMap(hall);
        Assert.Equal(Edge.Door, playerMap.EdgeOf(0, 0, Facing.East));

        string json = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restored = SaveFile.Read(Encoding.UTF8.GetBytes(json), "save.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        Assert.Equal(state.FoundSecrets, restored.FoundSecrets);

        // A found secret the map no longer has there is dropped with a warning.
        JsonObject changed = JsonNode.Parse(json)!.AsObject();
        changed["sections"]!["features"]!["state"]!["found_secrets"] = new JsonArray("tale:hall|0,0,west");
        saveProblems = [];
        List<ModuleDiagnostic> warnings = [];
        CampaignState? resumed = SaveFile.Read(Encoding.UTF8.GetBytes(changed.ToJsonString()), "changed-save.json", set, saveProblems, warnings);
        Assert.Empty(saveProblems);
        Assert.Empty(resumed!.FoundSecrets);
        ModuleDiagnostic dropped = Assert.Single(warnings);
        Assert.Equal(("save.dropped", "$.sections.features.state.found_secrets[0]"), (dropped.Rule, dropped.JsonPath));
        Assert.Contains("no longer a secret door", dropped.Message, StringComparison.Ordinal);

        // A cell or plate key whose area the modules no longer have is dropped
        // with a warning; the keys whose area is still there are kept.
        string[] keyed = ["opened_cells", "closed_cells", "explored_cells", "pressed_triggers"];
        JsonObject removed = JsonNode.Parse(json)!.AsObject();
        JsonObject features = removed["sections"]!["features"]!["state"]!.AsObject();
        foreach (string field in keyed)
        {
            string gone = field == "pressed_triggers" ? "removed:hall@trigger:0" : "removed:hall@1,2";
            features[field] = new JsonArray("tale:hall@0,0", gone);
        }

        // So is a key with no area part, and the save still loads.
        features["opened_cells"]!.AsArray().Add("no-area-here");

        saveProblems = [];
        warnings = [];
        CampaignState? kept = SaveFile.Read(Encoding.UTF8.GetBytes(removed.ToJsonString()), "removed-save.json", set, saveProblems, warnings);
        Assert.Empty(saveProblems);
        Assert.Equal(["tale:hall@0,0"], kept!.OpenedCells);
        Assert.Equal(["tale:hall@0,0"], kept.ClosedCells);
        Assert.Equal(["tale:hall@0,0"], kept.PressedTriggers);
        Assert.Contains("tale:hall@0,0", kept.ExploredCells);
        Assert.DoesNotContain(kept.ExploredCells, key => key.StartsWith("removed:", StringComparison.Ordinal));
        Assert.Equal(
            keyed.Select(field => ("save.dropped", $"$.sections.features.state.{field}[1]")).Append(("save.dropped", "$.sections.features.state.opened_cells[2]")).Order(),
            warnings.Select(warning => (warning.Rule, warning.JsonPath!)).Order());
        string rewritten = SaveFile.ToJson(kept, set);
        Assert.DoesNotContain("removed:hall", rewritten, StringComparison.Ordinal);
    }

    [Fact]
    public void SearchCheckFailuresNameTheCheckDefinition()
    {
        using TempModules modules = new();
        string campaign = modules.Module("tale", "campaign", requires: $"{Require("classic", "*")}, {Require("placeholder-art", "*")}");
        modules.Write("tale/search.json", """{ "type": "check", "id": "search", "name": "Search", "roll": "1", "bonus": "1 / (self.str - self.str)", "target": "1", "succeeds": "at-least" }""");
        modules.Write("tale/hall.json", """{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+", "|  S  |", "+--+--+"], "search": "search", "entries": { "in": { "at": [0, 0], "facing": "east" } } }""");
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 } }""");
        ModuleSet set = ModuleLoader.Load(campaign, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.Empty(set.Diagnostics);

        using TempModules scratch = new();
        CampaignTests.WriteParty(scratch, Rules.ClassicPath);
        List<ModuleDiagnostic> characterProblems = [];
        Character party = CharacterFile.Read(Path.Combine(scratch.Root, "ada.json"), set, characterProblems)!;
        Assert.Empty(characterProblems);
        Definition tale = set.Rules!.Find(DefinitionTypes.Campaign, "tale", out _)!;
        CampaignState state = CampaignRunner.NewState(set.Rules, tale, [party], 11);
        CampaignRunner runner = new(set.Rules, state);

        using EngineTestHost host = EngineTestHost.Create();
        RuleFailure failure = Assert.Throws<RuleFailure>(() => host.Call(engine => runner.Execute("search", new EngineRandom(engine.Random))));
        Assert.Equal("event.evaluate", failure.Diagnostic.Rule);
        Assert.Equal("tale", failure.Diagnostic.Module);
        Assert.Equal(Path.Combine(modules.Root, "tale/search.json"), failure.Diagnostic.File);
        Assert.Equal("$", failure.Diagnostic.JsonPath);
    }
}
