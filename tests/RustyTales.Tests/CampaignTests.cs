using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Core.Domains;
using System.Text.Json;
using System.Text.RegularExpressions;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;
using static RustyTales.Tests.TempModules;

using RustyTales.Game;
using RustyTales.Presentation;

namespace RustyTales.Tests;

public sealed class CampaignTests
{
    internal static string SampleCrypt => Path.Combine(Rules.FixturesRoot, "test-crypt");

    internal static string Script(string name) => Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "scripts", name);

    [Fact]
    public void ACampaignRunsWithoutTheCombatDomainAndAFightNeedsIt()
    {
        using TempModules modules = new();
        Rules.WriteSmallRuleset(modules);
        modules.Module("art", "assets");
        modules.Write("rules/stalemate.json", """
            { "type": "combat", "id": "stalemate", "name": "Stalemate", "initiative": "1", "initiative_by": "side", "initiative_order": "highest-first",
              "initiative_each": "combat", "round_seconds": 6, "round_limit": 3, "budget": [ { "id": "turn", "per_turn": 1 } ], "track": "hit_points",
              "defeated": "self.hit_points <= 0",
              "dead": "never" }
            """);
        modules.Write("rules/wait.json", """{ "type": "action", "id": "wait", "name": "Wait", "cost": { "turn": 1 }, "target": "self", "always": [ { "op": "heal", "amount": "0" } ] }""");
        modules.Write("rules/statue.json", """{ "type": "character", "id": "statue", "name": "Statue", "vitals": { "tracks": { "hit_points": "5" } }, "combat": { "actions": [ { "action": "wait" } ] } }""");
        modules.Write("rules/statues.json", """{ "type": "encounter", "id": "statues", "name": "Statues", "members": [ { "character": "statue", "count": "1" } ] }""");
        modules.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order", "starting": { "warrior": { "gold": "5" } } }""");
        modules.Write("rules/folk.json", """{ "type": "race", "id": "folk", "name": "Folk", "classes": ["warrior"] }""");
        string campaign = modules.Module("tale", "campaign", requires: $"{Require("rules", "*")}, {Require("art", "*")}");
        modules.Write("tale/hall.json", """{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } }""");
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 } }""");
        DomainRegistry noCombat = DomainRegistry.Build(
            [.. TalesDomains.BuiltIn.Where(domain => domain is not CombatDomain)],
            TalesDomains.DefaultWorld);

        // Without the domain there is no combat event kind and no combat section, and the party explores.
        ModuleSet set = ModuleLoader.Load(campaign, [modules.Root], domains: noCombat);
        Assert.Empty(set.Diagnostics);
        Assert.DoesNotContain(noCombat.Kinds, kind => kind.Shape.Name == "combat");
        List<Character> party = ShopTests.Party(modules, campaign, set);
        CampaignRunner runner = new(set.Rules!, CampaignRunner.NewState(set.Rules!, set.Rules!.Find(DefinitionTypes.Campaign, "tale", out _)!, party, 1));
        runner.Begin(DeterministicRandom.Shared);
        Assert.DoesNotContain(runner.Execute("status", DeterministicRandom.Shared), fact => fact is RefusedFact);
        Assert.Contains(runner.Execute("forward", DeterministicRandom.Shared), fact => fact is MovedFact);
        Assert.Null(runner.State.PendingCombat);
        string saved = SaveFile.ToJson(runner.State, set);
        using (JsonDocument doc = JsonDocument.Parse(saved))
        {
            Assert.False(doc.RootElement.GetProperty("sections").TryGetProperty("combat", out _));
        }

        List<ModuleDiagnostic> problems = [];
        CampaignState resumed = SaveFile.Read(System.Text.Encoding.UTF8.GetBytes(saved), "save.json", set, problems)!;
        Assert.Empty(problems);
        Assert.Equal(saved, SaveFile.ToJson(resumed, set));

        // Wandering encounters and a camp ambush start fights, so a set without the domain refuses them.
        modules.Write("tale/wild.json", """{ "type": "area", "id": "wild", "name": "Wild", "map": ["+--+", "|  |", "+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } }, "wandering": { "every": 1, "chance": 1.0, "encounters": [ { "encounter": "rules:statues" } ] } }""");
        Assert.Contains(ModuleLoader.Load(campaign, [modules.Root], domains: noCombat).Diagnostics, problem => problem.Rule == "area.wandering" && problem.JsonPath == "$.wandering.encounters");
        Assert.Empty(ModuleLoader.Load(campaign, [modules.Root]).Diagnostics);
        File.Delete(Path.Combine(modules.Root, "tale", "wild.json"));
        modules.Write("tale/camp.json", """{ "type": "event", "id": "camp", "kind": "rest", "text": "You camp.", "tracks": ["rules:hit_points"], "ambush": { "chance": 0.5, "encounter": "rules:statues" } }""");
        Assert.Contains(ModuleLoader.Load(campaign, [modules.Root], domains: noCombat).Diagnostics, problem => problem.Rule == "event.rest" && problem.JsonPath == "$.ambush");
        Assert.Empty(ModuleLoader.Load(campaign, [modules.Root]).Diagnostics);
    }

    [Fact]
    public void ACampaignRunsWithoutThePartyDomainAndWhatNeedsAPartyIsFlagged()
    {
        using TempModules modules = new();
        Rules.WriteSmallRuleset(modules);
        modules.Module("art", "assets");
        modules.Write("rules/stalemate.json", """
            { "type": "combat", "id": "stalemate", "name": "Stalemate", "initiative": "1", "initiative_by": "side", "initiative_order": "highest-first",
              "initiative_each": "combat", "round_seconds": 6, "round_limit": 3, "budget": [ { "id": "turn", "per_turn": 1 } ], "track": "hit_points",
              "defeated": "self.hit_points <= 0",
              "dead": "never" }
            """);
        modules.Write("rules/wait.json", """{ "type": "action", "id": "wait", "name": "Wait", "cost": { "turn": 1 }, "target": "self", "always": [ { "op": "heal", "amount": "0" } ] }""");
        modules.Write("rules/statue.json", """{ "type": "character", "id": "statue", "name": "Statue", "vitals": { "tracks": { "hit_points": "5" } }, "combat": { "actions": [ { "action": "wait" } ] } }""");
        modules.Write("rules/statues.json", """{ "type": "encounter", "id": "statues", "name": "Statues", "members": [ { "character": "statue", "count": "1" } ] }""");
        modules.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order", "starting": { "warrior": { "gold": "5" } } }""");
        modules.Write("rules/folk.json", """{ "type": "race", "id": "folk", "name": "Folk", "classes": ["warrior"] }""");
        string campaign = modules.Module("tale", "campaign", requires: $"{Require("rules", "*")}, {Require("art", "*")}");
        modules.Write("tale/hall.json", """{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } }""");
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" } }""");
        DomainRegistry noParty = DomainRegistry.Build(
            [.. TalesDomains.BuiltIn.Where(domain => domain is not PartyDomain)],
            TalesDomains.DefaultWorld);

        // Without the domain there are no party event kinds or section; the campaign starts with no party and explores.
        ModuleSet set = ModuleLoader.Load(campaign, [modules.Root], domains: noParty);
        Assert.Empty(set.Diagnostics);
        Assert.DoesNotContain(noParty.Kinds, kind => kind.Shape.Name is "join" or "experience");
        Definition tale = set.Rules!.Find(DefinitionTypes.Campaign, "tale", out _)!;
        RustyTales.Core.Rules.RuleFailure refused = Assert.Throws<RustyTales.Core.Rules.RuleFailure>(() => CampaignRunner.NewState(set.Rules!, tale, ShopTests.Party(modules, Path.Combine(modules.Root, "rules"), set), 1));
        Assert.Equal("play.party", refused.Diagnostic.Rule);
        CampaignRunner runner = new(set.Rules!, CampaignRunner.NewState(set.Rules!, tale, [], 1));
        runner.Begin(DeterministicRandom.Shared);
        Assert.DoesNotContain(runner.Execute("status", DeterministicRandom.Shared), fact => fact is RefusedFact);
        Assert.Contains(runner.Execute("forward", DeterministicRandom.Shared), fact => fact is MovedFact);
        Assert.Empty(runner.State.Party);
        string saved = SaveFile.ToJson(runner.State, set);
        using (JsonDocument doc = JsonDocument.Parse(saved))
        {
            Assert.False(doc.RootElement.GetProperty("sections").TryGetProperty("party", out _));
        }

        List<ModuleDiagnostic> problems = [];
        CampaignState resumed = SaveFile.Read(System.Text.Encoding.UTF8.GetBytes(saved), "save.json", set, problems)!;
        Assert.Empty(problems);
        Assert.Equal(saved, SaveFile.ToJson(resumed, set));

        // The default registry allows omitting "party" (implying a party-free 0..0 campaign).
        Assert.Empty(ModuleLoader.Load(campaign, [modules.Root]).Diagnostics);

        // A turn fight, a tavern and a starting party all need a party, so a set without the domain refuses them.
        modules.Write("tale/guards.json", """{ "type": "event", "id": "guards", "kind": "combat", "encounter": "rules:statues" }""");
        Assert.Contains(ModuleLoader.Load(campaign, [modules.Root], domains: noParty).Diagnostics, problem => problem.Rule == "event.combat" && problem.JsonPath == "$.kind");
        Assert.Empty(ModuleLoader.Load(campaign, [modules.Root]).Diagnostics);
        File.Delete(Path.Combine(modules.Root, "tale", "guards.json"));
        modules.Write("tale/inn.json", """{ "type": "event", "id": "inn", "kind": "tavern", "text": "An inn." }""");
        Assert.Contains(ModuleLoader.Load(campaign, [modules.Root], domains: noParty).Diagnostics, problem => problem.Rule == "event.tavern" && problem.JsonPath == "$.kind");
        Assert.Empty(ModuleLoader.Load(campaign, [modules.Root]).Diagnostics);
        File.Delete(Path.Combine(modules.Root, "tale", "inn.json"));
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "starting_roster": [] }""");
        Assert.Contains(ModuleLoader.Load(campaign, [modules.Root], domains: noParty).Diagnostics, problem => problem.Rule == "campaign.starting-roster" && problem.JsonPath == "$.starting_roster");
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 } }""");
        Assert.Equal([("campaign.party", "$.party")], ModuleLoader.Load(campaign, [modules.Root], domains: noParty).Diagnostics.Select(problem => (problem.Rule, problem.JsonPath)));
        Assert.Empty(ModuleLoader.Load(campaign, [modules.Root]).Diagnostics);
    }

    [Fact]
    public void ACampaignRunsWithoutTheVariablesDomainAndAVariableNeedsIt()
    {
        using TempModules modules = new();
        Rules.WriteSmallRuleset(modules);
        modules.Module("art", "assets");
        modules.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order", "starting": { "warrior": { "gold": "5" } } }""");
        modules.Write("rules/folk.json", """{ "type": "race", "id": "folk", "name": "Folk", "classes": ["warrior"] }""");
        string campaign = modules.Module("tale", "campaign", requires: $"{Require("rules", "*")}, {Require("art", "*")}");
        modules.Write("tale/hall.json", """{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } }""");
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 } }""");
        DomainRegistry noVariables = DomainRegistry.Build(
            [.. TalesDomains.BuiltIn.Where(domain => domain is not VariablesDomain)],
            TalesDomains.DefaultWorld);

        // Without the domain there is no variables section, and the party explores and saves.
        ModuleSet set = ModuleLoader.Load(campaign, [modules.Root], domains: noVariables);
        Assert.Empty(set.Diagnostics);
        List<Character> party = ShopTests.Party(modules, campaign, set);
        CampaignRunner runner = new(set.Rules!, CampaignRunner.NewState(set.Rules!, set.Rules!.Find(DefinitionTypes.Campaign, "tale", out _)!, party, 1));
        runner.Begin(DeterministicRandom.Shared);
        Assert.Contains(runner.Execute("forward", DeterministicRandom.Shared), fact => fact is MovedFact);
        string saved = SaveFile.ToJson(runner.State, set);
        using (JsonDocument doc = JsonDocument.Parse(saved))
        {
            Assert.False(doc.RootElement.GetProperty("sections").TryGetProperty("variables", out _));
        }

        List<ModuleDiagnostic> problems = [];
        CampaignState resumed = SaveFile.Read(System.Text.Encoding.UTF8.GetBytes(saved), "save.json", set, problems)!;
        Assert.Empty(problems);
        Assert.Equal(saved, SaveFile.ToJson(resumed, set));

        // A variable keeps its value in the domain, so a set without it refuses one.
        modules.Write("tale/opened.json", """{ "type": "variable", "id": "opened", "value_type": "boolean", "initial": "false" }""");
        Assert.Contains(ModuleLoader.Load(campaign, [modules.Root], domains: noVariables).Diagnostics, problem => problem.Rule == "variable.domain" && problem.JsonPath == "$");
        Assert.Empty(ModuleLoader.Load(campaign, [modules.Root]).Diagnostics);
    }

    [Fact]
    public void ACampaignRunsWithoutTheInteractionDomainAndAreaObjectsNeedIt()
    {
        using TempModules modules = new();
        Rules.WriteSmallRuleset(modules);
        modules.Module("art", "assets");
        modules.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order", "starting": { "warrior": { "gold": "5" } } }""");
        modules.Write("rules/folk.json", """{ "type": "race", "id": "folk", "name": "Folk", "classes": ["warrior"] }""");
        string campaign = modules.Module("tale", "campaign", requires: $"{Require("rules", "*")}, {Require("art", "*")}");
        modules.Write("tale/hall.json", """{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } }""");
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 } }""");
        DomainRegistry noInteraction = DomainRegistry.Build(
            [.. TalesDomains.BuiltIn.Where(domain => domain is not InteractionDomain)],
            TalesDomains.DefaultWorld);

        // Without the domain there is no ask kind, no ask section and no interaction verb, and the party explores.
        ModuleSet set = ModuleLoader.Load(campaign, [modules.Root], domains: noInteraction);
        Assert.Empty(set.Diagnostics);
        Assert.DoesNotContain(noInteraction.Kinds, kind => kind.Shape.Name == "ask");
        Assert.DoesNotContain(noInteraction.Commands, command => command.Verb is "ask" or "bye" or "interact" or "give");
        List<Character> party = ShopTests.Party(modules, campaign, set);
        CampaignRunner runner = new(set.Rules!, CampaignRunner.NewState(set.Rules!, set.Rules!.Find(DefinitionTypes.Campaign, "tale", out _)!, party, 1));
        runner.Begin(DeterministicRandom.Shared);
        Assert.Contains(runner.Execute("forward", DeterministicRandom.Shared), fact => fact is MovedFact);
        Assert.Contains(runner.Execute("interact", DeterministicRandom.Shared), fact => fact is RefusedFact);
        Assert.Contains(runner.Execute("pull lever", DeterministicRandom.Shared), fact => fact is RefusedFact);
        string saved = SaveFile.ToJson(runner.State, set);
        using (JsonDocument doc = JsonDocument.Parse(saved))
        {
            Assert.False(doc.RootElement.GetProperty("sections").TryGetProperty("ask", out _));
        }

        List<ModuleDiagnostic> problems = [];
        CampaignState resumed = SaveFile.Read(System.Text.Encoding.UTF8.GetBytes(saved), "save.json", set, problems)!;
        Assert.Empty(problems);
        Assert.Equal(saved, SaveFile.ToJson(resumed, set));

        // An area's objects are worked through the domain, so a set without it refuses them.
        modules.Write("tale/hall.json", """{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } }, "objects": [{ "id": "lever", "name": "Lever", "at": [1, 0] }] }""");
        Assert.Contains(ModuleLoader.Load(campaign, [modules.Root], domains: noInteraction).Diagnostics, problem => problem.Rule == "area.objects" && problem.JsonPath == "$.objects");
        Assert.Empty(ModuleLoader.Load(campaign, [modules.Root]).Diagnostics);
    }

    [Fact]
    public void ACampaignRunsWithoutTheChoicesDomainAndAMemberChoiceNeedsIt()
    {
        using TempModules modules = new();
        Rules.WriteSmallRuleset(modules);
        modules.Module("art", "assets");
        modules.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order", "starting": { "warrior": { "gold": "5" } } }""");
        modules.Write("rules/folk.json", """{ "type": "race", "id": "folk", "name": "Folk", "classes": ["warrior"] }""");
        modules.Write("rules/luck.json", """{ "type": "check", "id": "luck", "name": "Luck", "roll": "1d20", "target": "10", "succeeds": "at-least" }""");
        string campaign = modules.Module("tale", "campaign", requires: $"{Require("rules", "*")}, {Require("art", "*")}");
        modules.Write("tale/hall.json", """{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } }""");
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 } }""");
        DomainRegistry noChoices = DomainRegistry.Build(
            [.. TalesDomains.BuiltIn.Where(domain => domain is not ChoicesDomain)],
            TalesDomains.DefaultWorld);

        // Without the domain there are no menu or pay kinds, no choose and no choice section, and the party explores.
        ModuleSet set = ModuleLoader.Load(campaign, [modules.Root], domains: noChoices);
        Assert.Empty(set.Diagnostics);
        Assert.DoesNotContain(noChoices.Kinds, kind => kind.Shape.Name is "menu" or "pay");
        List<Character> party = ShopTests.Party(modules, campaign, set);
        CampaignRunner runner = new(set.Rules!, CampaignRunner.NewState(set.Rules!, set.Rules!.Find(DefinitionTypes.Campaign, "tale", out _)!, party, 1));
        runner.Begin(DeterministicRandom.Shared);
        Assert.Contains(runner.Execute("forward", DeterministicRandom.Shared), fact => fact is MovedFact);
        Assert.Contains(runner.Execute("choose 1", DeterministicRandom.Shared), fact => fact is RefusedFact);
        Assert.Empty(runner.Choices.Options());
        string saved = SaveFile.ToJson(runner.State, set);
        using (JsonDocument doc = JsonDocument.Parse(saved))
        {
            Assert.False(doc.RootElement.GetProperty("sections").TryGetProperty("choice", out _));
        }

        List<ModuleDiagnostic> problems = [];
        CampaignState resumed = SaveFile.Read(System.Text.Encoding.UTF8.GetBytes(saved), "save.json", set, problems)!;
        Assert.Empty(problems);
        Assert.Equal(saved, SaveFile.ToJson(resumed, set));

        // A check that waits for the player to choose its member needs the domain; one that names its member doesn't.
        modules.Write("tale/trap.json", """{ "type": "event", "id": "trap", "kind": "check", "check": "rules:luck", "member": "choose" }""");
        Assert.Contains(ModuleLoader.Load(campaign, [modules.Root], domains: noChoices).Diagnostics, problem => problem.Rule == "event.check" && problem.JsonPath == "$.member");
        Assert.Empty(ModuleLoader.Load(campaign, [modules.Root]).Diagnostics);
        modules.Write("tale/trap.json", """{ "type": "event", "id": "trap", "kind": "check", "check": "rules:luck", "member": 1 }""");
        Assert.Empty(ModuleLoader.Load(campaign, [modules.Root], domains: noChoices).Diagnostics);
    }

    [Fact]
    public void ACampaignRunsWithoutTheScenesDomainAndItsEventKindsNeedIt()
    {
        using TempModules modules = new();
        Rules.WriteSmallRuleset(modules);
        modules.Module("art", "assets");
        modules.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order", "starting": { "warrior": { "gold": "5" } } }""");
        modules.Write("rules/folk.json", """{ "type": "race", "id": "folk", "name": "Folk", "classes": ["warrior"] }""");
        modules.Write("rules/luck.json", """{ "type": "check", "id": "luck", "name": "Luck", "roll": "1d20", "target": "10", "succeeds": "at-least" }""");
        string campaign = modules.Module("tale", "campaign", requires: $"{Require("rules", "*")}, {Require("art", "*")}");
        modules.Write("tale/hall.json", """{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } }""");
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 } }""");
        DomainRegistry noScenes = DomainRegistry.Build(
            [.. TalesDomains.BuiltIn.Where(domain => domain is not ScenesDomain)],
            TalesDomains.DefaultWorld);

        // Without the domain there are no check or effect kinds, and the party explores.
        ModuleSet set = ModuleLoader.Load(campaign, [modules.Root], domains: noScenes);
        Assert.Empty(set.Diagnostics);
        Assert.DoesNotContain(noScenes.Kinds, kind => kind.Shape.Name is "check" or "effect");
        List<Character> party = ShopTests.Party(modules, campaign, set);
        CampaignRunner runner = new(set.Rules!, CampaignRunner.NewState(set.Rules!, set.Rules!.Find(DefinitionTypes.Campaign, "tale", out _)!, party, 1));
        runner.Begin(DeterministicRandom.Shared);
        Assert.Contains(runner.Execute("forward", DeterministicRandom.Shared), fact => fact is MovedFact);

        // A check event is a kind of this domain's, so a set without it refuses one.
        modules.Write("tale/trap.json", """{ "type": "event", "id": "trap", "kind": "check", "check": "rules:luck", "member": 1 }""");
        Assert.NotEmpty(ModuleLoader.Load(campaign, [modules.Root], domains: noScenes).Diagnostics);
        Assert.Empty(ModuleLoader.Load(campaign, [modules.Root]).Diagnostics);

        // The domain checks its effect's member and operations, in a set that is otherwise sound.
        File.Delete(Path.Combine(modules.Root, "tale", "trap.json"));
        modules.Write("tale/spark.json", """{ "type": "event", "id": "spark", "kind": "effect", "member": 0, "operations": [] }""");
        Assert.Equal(
            [("event.effect", "$.member"), ("event.effect", "$.operations")],
            ModuleLoader.Load(campaign, [modules.Root]).Diagnostics.Select(problem => (problem.Rule, problem.JsonPath)).Order());
    }

    [OptionalSiblingRepoFact("tales-shorts", "modules/sample-crypt/module.json")]
    public void SampleCryptPlaysFromStartToFinish()
    {
        using TempModules scratch = new();
        WriteParty(scratch, Rules.ClassicPath);
        string showcaseCrypt = Path.Combine(Rules.TalesShortsModulesRoot, "sample-crypt");

        Golden.VerifyAt(
            Path.Combine(Rules.TalesShortsRoot, "golden", "sample-crypt-play.txt"),
            CliTranscript.Run(scratch.Root,
                ["map", "render", "entrance", "--module", showcaseCrypt],
                ["play", "--campaign", showcaseCrypt, "--party", "ada.json,brom.json", "--seed", "1", "--script", Path.Combine(Rules.TalesShortsRoot, "scripts", "sample-crypt.script")],
                ["play", "--campaign", showcaseCrypt, "--party", "ada.json,brom.json", "--seed", "1", "--script", Path.Combine(Rules.TalesShortsRoot, "scripts", "sample-crypt-early-stairs.script")]));
    }

    [Fact]
    public void ASavedGameResumesExactlyAsAnUnbrokenRun()
    {
        using TempModules scratch = new();
        WriteParty(scratch, Rules.ClassicPath);
        // Split just before the door menu's choice: the save holds a waiting menu, and the
        // guard fight and treasure roll after the resume.
        string[] lines = File.ReadAllLines(Script("crypt.script"));
        int split = Array.FindIndex(lines, line => line.StartsWith("choose 1", StringComparison.Ordinal));
        File.WriteAllLines(Path.Combine(scratch.Root, "first.script"), lines[..split]);
        File.WriteAllLines(Path.Combine(scratch.Root, "second.script"), lines[split..]);

        JsonElement whole = Play(scratch, "--party", "ada.json,brom.json", "--seed", "5", "--script", Script("crypt.script"), "--save", "whole.json");
        Play(scratch, "--party", "ada.json,brom.json", "--seed", "5", "--script", "first.script", "--save", "half.json");
        Assert.Contains("barred_door", File.ReadAllText(Path.Combine(scratch.Root, "half.json")), StringComparison.Ordinal);
        JsonElement resumed = Play(scratch, "--load", "half.json", "--script", "second.script", "--save", "resumed.json");

        List<string> wholeTail = Commands(whole).TakeLast(Commands(resumed).Count).ToList();
        Assert.Equal(wholeTail, Commands(resumed));
        Assert.Contains("Combat with", string.Join("\n", Commands(resumed)), StringComparison.Ordinal);
        Assert.Equal(File.ReadAllText(Path.Combine(scratch.Root, "whole.json")), File.ReadAllText(Path.Combine(scratch.Root, "resumed.json")));
        Assert.True(resumed.GetProperty("ended").GetBoolean());
    }

    [Fact]
    public void ASaveRecordsItsAddedExtensionsAndNeedsThemToLoad()
    {
        using TempModules modules = new();
        modules.Module("house", "extension", requires: Require("classic", "^0.1.0"));
        using TempModules scratch = new();
        WriteParty(scratch, Rules.ClassicPath);
        File.WriteAllText(Path.Combine(scratch.Root, "look.script"), "status\n");
        string library = Rules.ModulesRoot;
        string fixtures = Rules.FixturesRoot;

        (int played, _) = Run(scratch, "play", "--campaign", SampleCrypt, "--party", "ada.json,brom.json", "--script", "look.script", "--save", "s.json",
            "--modules", library, "--modules", fixtures, "--modules", modules.Root, "--extension", "house");
        using JsonDocument save = JsonDocument.Parse(File.ReadAllText(Path.Combine(scratch.Root, "s.json")));
        (int without, string refused) = Run(scratch, "play", "--campaign", SampleCrypt, "--load", "s.json", "--script", "look.script", "--modules", library, "--modules", fixtures);
        (int with, _) = Run(scratch, "play", "--campaign", SampleCrypt, "--load", "s.json", "--script", "look.script",
            "--modules", library, "--modules", fixtures, "--modules", modules.Root, "--extension", "house");

        Assert.Equal(0, played);
        Assert.Equal(["house"], save.RootElement.GetProperty("extensions").EnumerateArray().Select(entry => entry.GetString()));
        Assert.NotEqual(0, without);
        Assert.Contains("added to the saved set as an extension but isn't loaded (add it with --extension house)", refused, StringComparison.Ordinal);
        Assert.Equal(0, with);
    }

    [Fact]
    public void EventPicturesLastUntilThePartyMovesAndMusicCarriesIntoSaves()
    {
        using TempModules modules = new();
        string campaign = modules.Module("tale", "campaign", requires: $"{Require("classic", "*")}, {Require("test-art", "*")}");
        modules.Write("tale/hall.json", """{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+--+", "|        |", "+--+--+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } }, "cells": [ { "at": [1, 0], "event": "shrine" } ] }""");
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 } }""");
        modules.Write("tale/shrine.json", """{ "type": "event", "id": "shrine", "kind": "text", "text": "A shrine.", "picture": "test-art:altar", "music": "test-art:crypt_music", "next": "pray" }""");
        modules.Write("tale/pray.json", """{ "type": "event", "id": "pray", "kind": "menu", "text": "Pray?", "sound": "test-art:bones_crunch", "options": [ { "label": "Yes" } ] }""");
        using TempModules scratch = new();
        WriteParty(scratch, Rules.ClassicPath);
        string library = Rules.ModulesRoot;
        string fixtures = Rules.FixturesRoot;
        File.WriteAllText(Path.Combine(scratch.Root, "first.script"), "forward\n");
        File.WriteAllText(Path.Combine(scratch.Root, "second.script"), "choose 1\nforward\n");

        (int code, string output) = Run(scratch, "play", "--campaign", campaign, "--party", "ada.json", "--script", "first.script", "--save", "s.json", "--modules", library, "--modules", fixtures);
        Assert.True(code == 0, output);
        Assert.Contains("[picture test-art:altar] [music test-art:crypt_music]", output, StringComparison.Ordinal);
        Assert.Contains("[sound test-art:bones_crunch]", output, StringComparison.Ordinal);
        using (JsonDocument waiting = JsonDocument.Parse(File.ReadAllText(Path.Combine(scratch.Root, "s.json"))))
        {
            // The menu's own sound doesn't replace the picture the chain showed.
            JsonElement events = waiting.RootElement.GetProperty("sections").GetProperty("events").GetProperty("state");
            Assert.Equal("test-art:altar", events.GetProperty("picture").GetString());
            Assert.Equal("test-art:crypt_music", events.GetProperty("music").GetString());
        }

        (code, output) = Run(scratch, "play", "--campaign", campaign, "--load", "s.json", "--script", "second.script", "--save", "t.json", "--modules", library, "--modules", fixtures);
        Assert.True(code == 0, output);
        using JsonDocument moved = JsonDocument.Parse(File.ReadAllText(Path.Combine(scratch.Root, "t.json")));
        JsonElement movedEvents = moved.RootElement.GetProperty("sections").GetProperty("events").GetProperty("state");
        Assert.False(movedEvents.TryGetProperty("picture", out _));
        Assert.Equal("test-art:crypt_music", movedEvents.GetProperty("music").GetString());
    }

    [Fact]
    public void SaveSlotsInEnginePersistenceCarryGamesBothWays()
    {
        using TempModules scratch = new();
        WriteParty(scratch, Rules.ClassicPath);
        string store = Path.Combine(scratch.Root, "persistence");
        string[] lines = File.ReadAllLines(Script("crypt.script"));
        int split = Array.FindIndex(lines, line => line.StartsWith("choose 1", StringComparison.Ordinal));
        File.WriteAllLines(Path.Combine(scratch.Root, "first.script"), lines[..split]);
        File.WriteAllLines(Path.Combine(scratch.Root, "second.script"), lines[split..]);
        Play(scratch, "--party", "ada.json,brom.json", "--seed", "5", "--script", Script("crypt.script"), "--save", "whole.json");
        Play(scratch, "--party", "ada.json,brom.json", "--seed", "5", "--script", "first.script", "--save", "half.json");

        // The CLI writes a slot; the store holds the same save JSON a file does.
        Play(scratch, "--party", "ada.json,brom.json", "--seed", "5", "--script", "first.script", "--store", store, "--save", "from-cli");
        string half = File.ReadAllText(Path.Combine(scratch.Root, "half.json"));
        using (EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = store }))
        {
            host.Call(engine =>
            {
                using SaveSlots slots = new(new EngineStateStore(engine, SaveSlots.Scope));
                Assert.Equal(half, System.Text.Encoding.UTF8.GetString(slots.Read("from-cli")!));

                // The Game writes slots through the same SaveSlots.
                slots.Write("from-game", half);
            });
        }

        // The CLI resumes the slot the Game wrote, exactly as from the file.
        Play(scratch, "--load", "from-game", "--store", store, "--script", "second.script", "--save", "resumed");
        using (EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = store }))
        {
            string resumed = host.Call(engine =>
            {
                using SaveSlots slots = new(new EngineStateStore(engine, SaveSlots.Scope));
                return System.Text.Encoding.UTF8.GetString(slots.Read("resumed")!);
            });
            Assert.Equal(File.ReadAllText(Path.Combine(scratch.Root, "whole.json")), resumed);
        }

        (int code, string output) = Run(scratch, "play", "--campaign", SampleCrypt, "--store", store, "--load", "empty-slot");
        Assert.Equal(1, code);
        Assert.Contains("save.store", output, StringComparison.Ordinal);
        Assert.Contains("The slot is empty", output, StringComparison.Ordinal);
        Assert.Equal(2, Run(scratch, "play", "--campaign", SampleCrypt, "--store", store, "--load", "../escape").Code);
    }

    [Fact]
    public void SavesWarnAboutAChangedModuleSetAndRefuseOnlyAMissingModule()
    {
        using TempModules scratch = new();
        foreach (string module in new[] { "classic", "test-art", "test-crypt" })
        {
            Copy(Rules.TestModulePath(module), Path.Combine(scratch.Root, "modules", module));
        }

        scratch.Write("tales.json", """{ "modules": ["modules"] }""");
        string campaign = Path.Combine(scratch.Root, "modules", "test-crypt");
        WriteParty(scratch, Path.Combine(scratch.Root, "modules", "classic"));
        Run(scratch, "play", "--campaign", campaign, "--party", "ada.json,brom.json", "--script", Script("crypt-early-stairs.script"), "--save", "game.json");
        string saved = File.ReadAllText(Path.Combine(scratch.Root, "game.json"));
        Assert.DoesNotContain("\"identity\"", saved, StringComparison.Ordinal);

        // A new version (and, from a directory, content that can't be compared) warns, and the game goes on.
        string manifest = Path.Combine(scratch.Root, "modules", "test-art", "module.json");
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("\"0.1.0\"", "\"0.1.1\"", StringComparison.Ordinal));
        (int code, string output) = Run(scratch, "play", "--campaign", campaign, "--load", "game.json", "--script", Script("crypt-early-stairs.script"));
        Assert.Equal(0, code);
        Assert.Contains("warning[save.modules]", output, StringComparison.Ordinal);
        Assert.Contains("test-art is 0.1.1, but this save was made with 0.1.0", output, StringComparison.Ordinal);

        (int jsonCode, string json) = Run(scratch, "play", "--campaign", campaign, "--load", "game.json", "--script", Script("crypt-early-stairs.script"), "--json");
        Assert.Equal(0, jsonCode);
        using (JsonDocument document = JsonDocument.Parse(json))
        {
            Assert.Equal("save.modules", Assert.Single(document.RootElement.GetProperty("warnings").EnumerateArray()).GetProperty("rule").GetString());
        }

        // A module the save names that isn't loaded refuses it.
        File.WriteAllText(Path.Combine(scratch.Root, "game.json"), saved.Replace("\"modules\": [", "\"modules\": [ { \"id\": \"lost\", \"version\": \"0.2.0\" },", StringComparison.Ordinal));
        (int missingCode, string missing) = Run(scratch, "play", "--campaign", campaign, "--load", "game.json", "--script", Script("crypt-early-stairs.script"));
        Assert.Equal(1, missingCode);
        Assert.Contains("error[save.file]", missing, StringComparison.Ordinal);
        Assert.Contains("lost 0.2.0 was in the saved set but isn't loaded", missing, StringComparison.Ordinal);
    }

    [Fact]
    public void SavesWarnWhenAPackedModulesContentChanged()
    {
        List<string> roots = [.. Rules.TestSearchPaths];
        ModuleSet Load(string classicIdentity)
        {
            List<ModuleSource> sources =
            [
                new Packed(new DirectoryModuleSource(Rules.TestModulePath("test-crypt")), "crypt"),
                new Packed(new DirectoryModuleSource(Rules.TestModulePath("classic")), classicIdentity),
                new Packed(new DirectoryModuleSource(Rules.TestModulePath("test-art")), "art"),
            ];
            ModuleSet set = ModuleLoader.Load(sources[0], sources, roots, "Pack it.");
            Assert.Empty(set.Diagnostics);
            return set;
        }

        using TempModules scratch = new();
        WriteParty(scratch, Rules.ClassicPath);
        ModuleSet before = Load("one");
        List<ModuleDiagnostic> problems = [];
        List<Character> party = new[] { "ada.json", "brom.json" }.Select(file => CharacterFile.Read(Path.Combine(scratch.Root, file), before, problems)!).ToList();
        Assert.Empty(problems);
        CampaignState state = CampaignRunner.NewState(before.Rules!, before.Rules!.OfType(DefinitionTypes.Campaign).Single(), party, 3);
        string saved = SaveFile.ToJson(state, before);
        Assert.Contains("\"identity\": \"one\"", saved, StringComparison.Ordinal);

        List<ModuleDiagnostic> warnings = [];
        Assert.NotNull(SaveFile.Read(System.Text.Encoding.UTF8.GetBytes(saved), "game.json", Load("two"), problems, warnings));
        Assert.Empty(problems);
        ModuleDiagnostic changed = Assert.Single(warnings);
        Assert.Equal("save.modules", changed.Rule);
        Assert.Contains("classic 0.1.0: content changed since this save", changed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ASavedItemTheModulesNoLongerHaveIsDroppedWithAWarning()
    {
        using TempModules scratch = new();
        WriteParty(scratch, Rules.ClassicPath);
        ModuleSet set = ModuleLoader.Load(SampleCrypt, []);
        List<ModuleDiagnostic> problems = [];
        List<Character> party = new[] { "ada.json", "brom.json" }.Select(file => CharacterFile.Read(Path.Combine(scratch.Root, file), set, problems)!).ToList();
        CampaignState state = CampaignRunner.NewState(set.Rules!, set.Rules!.OfType(DefinitionTypes.Campaign).Single(), party, 3);
        System.Text.Json.Nodes.JsonObject saved = System.Text.Json.Nodes.JsonNode.Parse(SaveFile.ToJson(state, set))!.AsObject();
        System.Text.Json.Nodes.JsonArray savedCharacters = saved["sections"]!["party"]!["state"]!["characters"]!.AsArray();
        System.Text.Json.Nodes.JsonNode savedFirst = savedCharacters.Single(character => character!["id"]!.GetValue<string>() == state.Party[0].Id)!;
        int savedIndex = savedCharacters.IndexOf(savedFirst);
        savedFirst["pack"] = new System.Text.Json.Nodes.JsonArray("classic:lost_relic");

        List<ModuleDiagnostic> warnings = [];
        CampaignState? resumed = SaveFile.Read(System.Text.Encoding.UTF8.GetBytes(saved.ToJsonString()), "game.json", set, problems, warnings);

        Assert.Empty(problems);
        Assert.NotNull(resumed);
        ModuleDiagnostic dropped = Assert.Single(warnings);
        Assert.Equal(("save.dropped", $"$.sections.party.state.characters[{savedIndex}].pack[0]"), (dropped.Rule, dropped.JsonPath));
        Assert.Contains("lost_relic", dropped.Message, StringComparison.Ordinal);
    }

    /// <summary>A directory standing in for a packed container with the given identity.</summary>
    private sealed class Packed(ModuleSource inner, string identity) : ModuleSource
    {
        public override string Location => inner.Location;

        public override string? Identity => identity;

        public override IReadOnlyList<string> ListFiles(string? module, List<ModuleDiagnostic> diagnostics) => inner.ListFiles(module, diagnostics);

        public override bool Contains(string relativePath) => inner.Contains(relativePath);

        public override byte[] Read(string relativePath) => inner.Read(relativePath);

        public override string PathOf(string relativePath) => inner.PathOf(relativePath);
    }

    [Fact]
    public void UndecidedFightsAndTreasureFollowTheirOwnRules()
    {
        using TempModules modules = new();
        Rules.WriteSmallRuleset(modules);
        modules.Module("art", "assets");
        modules.Write("rules/stalemate.json", """
            { "type": "combat", "id": "stalemate", "name": "Stalemate", "initiative": "1", "initiative_by": "side", "initiative_order": "highest-first",
              "initiative_each": "combat", "round_seconds": 6, "round_limit": 3, "budget": [ { "id": "turn", "per_turn": 1 } ], "track": "hit_points",
              "defeated": "self.hit_points <= 0",
              "dead": "never" }
            """);
        modules.Write("rules/wait.json", """{ "type": "action", "id": "wait", "name": "Wait", "cost": { "turn": 1 }, "target": "self", "always": [ { "op": "heal", "amount": "0" } ] }""");
        modules.Write("rules/statue.json", """{ "type": "character", "id": "statue", "name": "Statue", "vitals": { "tracks": { "hit_points": "5" } }, "combat": { "actions": [ { "action": "wait" } ] } }""");
        modules.Write("rules/statues.json", """{ "type": "encounter", "id": "statues", "name": "Statues", "members": [ { "character": "statue", "count": "1" } ] }""");
        modules.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order", "starting": { "warrior": { "gold": "5" } } }""");
        modules.Write("rules/folk.json", """{ "type": "race", "id": "folk", "name": "Folk", "classes": ["warrior"] }""");
        string campaign = modules.Module("tale", "campaign", requires: $"{Require("rules", "*")}, {Require("art", "*")}");
        modules.Write("tale/hall.json", """{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } }""");
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 }, "intro": "standoff" }""");
        modules.Write("tale/standoff.json", """{ "type": "event", "id": "standoff", "kind": "combat", "encounter": "rules:statues", "on_draw": "coins" }""");
        modules.Write("tale/coins.json", """{ "type": "event", "id": "coins", "kind": "treasure", "currency": "rules:gold", "amount": "7" }""");
        using TempModules scratch = new();
        Run(scratch, "character", "new", "--module", Path.Combine(modules.Root, "rules"), "--class", "warrior", "--race", "folk", "--name", "A", "--out", "a.json");
        Run(scratch, "character", "new", "--module", Path.Combine(modules.Root, "rules"), "--class", "warrior", "--race", "folk", "--name", "B", "--out", "b.json");
        File.WriteAllText(Path.Combine(scratch.Root, "status.script"), "status\n");

        (int code, string output) = Run(scratch, "play", "--campaign", campaign, "--party", "a.json,b.json", "--script", "status.script");

        Assert.Equal(0, code);
        Assert.Contains("neither side wins before the round limit", output, StringComparison.Ordinal);
        Assert.Contains("No side won after 3 rounds.", output, StringComparison.Ordinal);
        Assert.Contains("gold 17 (9 + 8)", output, StringComparison.Ordinal);
    }

    [Fact]
    public void ACombatFleeRunsTheOnFleeEvent()
    {
        using TempModules modules = new();
        Rules.WriteSmallRuleset(modules);
        modules.Module("art", "assets");
        modules.Write("rules/fleeing.json", """
            { "type": "combat", "id": "fleeing", "name": "Fleeing", "initiative": "self.str", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
              "round_seconds": 6, "budget": [ { "id": "turn", "per_turn": 1 } ], "track": "hit_points", "defeated": "self.hit_points <= 0", "dead": "never" }
            """);
        modules.Write("rules/run.json", """
            { "type": "action", "id": "run", "name": "Run", "cost": { "turn": 1 }, "target": "self", "always": [ { "op": "flee" } ] }
            """);
        modules.Write("rules/coward.json", """
            { "type": "character", "id": "coward", "name": "Coward", "vitals": { "tracks": { "hit_points": "10" } }, "stats": { "str": "15" }, "combat": { "acts_as": { "class": "warrior", "level": 1 }, "actions": [ { "action": "run" } ] } }
            """);
        modules.Write("rules/folk.json", """{ "type": "race", "id": "folk", "name": "Folk", "classes": ["warrior"] }""");
        modules.Write("rules/creation.json", """{ "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }""");
        modules.Write("rules/cowards.json", """
            { "type": "encounter", "id": "cowards", "name": "Cowards", "members": [ { "character": "coward", "count": "1" } ] }
            """);
        string campaign = modules.Module("tale", "campaign", requires: $"{Require("rules", "*")}, {Require("art", "*")}");
        modules.Write("tale/hall.json", """{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } }""");
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 }, "intro": "fight" }""");
        modules.Write("tale/fight.json", """{ "type": "event", "id": "fight", "kind": "combat", "encounter": "rules:cowards", "combat": "rules:fleeing", "on_flee": "fled", "on_win": "won" }""");
        modules.Write("tale/fled.json", """{ "type": "event", "id": "fled", "kind": "text", "text": "The cowards flee." }""");
        modules.Write("tale/won.json", """{ "type": "event", "id": "won", "kind": "text", "text": "The party wins." }""");

        using TempModules scratch = new();
        (int createCode, string createOutput) = Run(scratch, "character", "new", "--module", Path.Combine(modules.Root, "rules"), "--class", "warrior", "--race", "folk", "--name", "Hero", "--out", "hero.json");
        Assert.True(createCode == 0, createOutput);
        (int code, string output) = Run(scratch, "play", "--campaign", campaign, "--party", "hero.json");

        Assert.True(code == 0, output);
        Assert.Contains("Combat with Cowards: the enemies flee.", output, StringComparison.Ordinal);
        Assert.Contains("The cowards flee.", output, StringComparison.Ordinal);
        Assert.DoesNotContain("The party wins.", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public void ARestThatPreparesSpellsLetsACasterCastAgain(bool prepare, int flares)
    {
        string fixtures = Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures");
        string ascend = Path.Combine(fixtures, "ascend");
        using TempModules modules = new();
        string campaign = modules.Module("camp", "campaign", requires: $"{Require("ascend", "*")}, {Require("test-art", "*")}");
        modules.Write("camp/hall.json", """{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } }""");
        modules.Write("camp/campaign.json", """{ "type": "campaign", "id": "camp", "name": "Camp", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 }, "intro": "first" }""");
        modules.Write("camp/first.json", """{ "type": "event", "id": "first", "kind": "combat", "encounter": "ascend:imps", "on_win": "camp" }""");
        modules.Write("camp/camp.json", $$"""{ "type": "event", "id": "camp", "kind": "rest", "text": "You rest.", "tracks": ["ascend:arcana_1", "ascend:hit_points"], "prepare": {{(prepare ? "true" : "false")}}, "next": "second" }""");
        modules.Write("camp/second.json", """{ "type": "event", "id": "second", "kind": "combat", "encounter": "ascend:imps" }""");
        using TempModules scratch = new();
        Run(scratch, "character", "new", "--module", ascend, "--class", "warrior", "--race", "folk", "--name", "Kara", "--attributes", "might=16,grace=12,grit=14,wit=12", "--feature", "iron_will,improved_initiative", "--out", "kara.json");
        Run(scratch, "character", "new", "--module", ascend, "--class", "adept", "--race", "folk", "--name", "Ilse", "--attributes", "might=9,grace=12,grit=16,wit=16", "--feature", "lightning_reflexes", "--spells", "flare", "--out", "ilse.json");
        Equip(scratch, "kara.json", "ascend:longsword");
        File.WriteAllText(Path.Combine(scratch.Root, "status.script"), "status\n");

        (int code, string output) = Run(scratch, "play", "--campaign", campaign, "--party", "kara.json,ilse.json", "--script", "status.script", "--seed", "1",
            "--modules", fixtures, "--modules", Path.Combine(Rules.RepositoryRoot, "modules"), "--modules", Rules.FixturesRoot);

        Assert.Equal(0, code);
        // Ilse prepares one flare a day: a rest restores the slot either way, but only one that prepares spells gives her the copy back.
        Assert.Equal(2, Regex.Matches(output, "Combat with Cinder imps: the party wins").Count);
        Assert.Equal(flares, Regex.Matches(output, "Ilse uses Flare").Count);
    }

    [Fact]
    public void ExperienceEarnedInPlayGainsLevelsOrWaitsForChoices()
    {
        string fixtures = Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures");
        string ascend = Path.Combine(fixtures, "ascend");
        using TempModules modules = new();
        string campaign = modules.Module("deeds", "campaign", requires: $"{Require("ascend", "*")}, {Require("test-art", "*")}");
        modules.Write("deeds/hall.json", """{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } }, "cells": [ { "at": [1, 0], "event": "praise" } ] }""");
        modules.Write("deeds/campaign.json", """{ "type": "campaign", "id": "deeds", "name": "Deeds", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 }, "intro": "thanks" }""");
        modules.Write("deeds/thanks.json", """{ "type": "event", "id": "thanks", "kind": "experience", "amount": "2000", "text": "The town thanks you." }""");
        modules.Write("deeds/praise.json", """{ "type": "event", "id": "praise", "kind": "experience", "amount": "2000", "each": true }""");
        using TempModules scratch = new();
        Run(scratch, "character", "new", "--module", ascend, "--class", "warrior", "--race", "folk", "--name", "Kara", "--attributes", "might=16,grace=12,grit=14,wit=12", "--feature", "iron_will,improved_initiative", "--out", "kara.json");
        Run(scratch, "character", "new", "--module", ascend, "--class", "adept", "--race", "folk", "--name", "Ilse", "--attributes", "might=9,grace=12,grit=16,wit=16", "--feature", "lightning_reflexes", "--out", "ilse.json");
        File.WriteAllText(Path.Combine(scratch.Root, "deeds.script"), string.Join("\n",
            "status",
            "level 1",            // refused: a warrior level grants a combat feat
            "level 1 --feature weapon_focus",
            "level 1",            // nothing more yet
            "level 2 --class warrior --feature improved_initiative",
            "forward",            // 2000 each: level 3, where the advancement grants a feat too
            "level 1",
            "level 1 --feature great_fortitude",
            "status") + "\n");

        (int code, string output) = Run(scratch, "play", "--campaign", campaign, "--party", "kara.json,ilse.json", "--script", "deeds.script",
            "--modules", fixtures, "--modules", Path.Combine(Rules.RepositoryRoot, "modules"), "--modules", Rules.FixturesRoot);

        Assert.Equal(0, code);
        Golden.Verify("ascend-experience.txt", output.Replace(scratch.Root, "<scratch>", StringComparison.Ordinal).Replace(modules.Root, "<modules>", StringComparison.Ordinal));
    }

    [Fact]
    public void ExperienceToEachGivesEveryCharacterTheWholeAward()
    {
        using TempModules modules = new();
        string campaign = modules.Module("hunt", "campaign", requires: $"{Require("three-action", "*")}, {Require("test-art", "*")}");
        modules.Write("hunt/hall.json", """{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } }, "cells": [ { "at": [1, 0], "event": "wolves" } ] }""");
        modules.Write("hunt/campaign.json", """{ "type": "campaign", "id": "hunt", "name": "Hunt", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 } }""");
        modules.Write("hunt/wolves.json", """{ "type": "event", "id": "wolves", "kind": "combat", "encounter": "three-action:wolf_pack" }""");
        using TempModules scratch = new();
        string three = Path.Combine(Rules.RepositoryRoot, "modules", "three-action");
        Run(scratch, "character", "new", "--module", three, "--class", "fighter", "--race", "human", "--name", "Bram", "--feature", "skilled_human,warrior,sudden_charge",
            "--boosts", "str,con,str,dex,str,str,con,dex,wis", "--out", "bram.json");
        Run(scratch, "character", "new", "--module", three, "--class", "fighter", "--race", "dwarf", "--name", "Dagna", "--feature", "rock_dwarf,guard,vicious_swing",
            "--boosts", "str,str,con,str,str,dex,con,wis", "--out", "dagna.json");
        Equip(scratch, "bram.json", "three-action:longsword", "three-action:chain_mail", "three-action:steel_shield");
        Equip(scratch, "dagna.json", "three-action:greatsword", "three-action:full_plate");
        File.WriteAllText(Path.Combine(scratch.Root, "hunt.script"), "forward\nstatus\n");

        (int code, string output) = Run(scratch, "play", "--campaign", campaign, "--party", "bram.json,dagna.json", "--script", "hunt.script", "--seed", "1",
            "--modules", Path.Combine(Rules.RepositoryRoot, "modules"), "--modules", Rules.FixturesRoot);

        // Two wolves at 40 each: 80 to each character, not 80 shared.
        Assert.Equal(0, code);
        Assert.Contains("Experience: Bram 80, Dagna 80.", output, StringComparison.Ordinal);
    }

    [Fact]
    public void CallingOnAFormerClassForfeitsTheAdventuresExperience()
    {
        using TempModules modules = new();
        string campaign = modules.Module("trial", "campaign", requires: $"{Require("classic", "*")}, {Require("test-art", "*")}");
        modules.Write("trial/hall.json", """{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+--+", "|        |", "+--+--+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } }, "cells": [ { "at": [1, 0], "event": "guards" }, { "at": [2, 0], "event": "praise" } ] }""");
        modules.Write("trial/campaign.json", """{ "type": "campaign", "id": "trial", "name": "Trial", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 4 } }""");
        modules.Write("trial/guards.json", """{ "type": "event", "id": "guards", "kind": "combat", "encounter": "classic:crypt_guard" }""");
        modules.Write("trial/praise.json", """{ "type": "event", "id": "praise", "kind": "experience", "amount": "100", "each": true }""");
        using TempModules scratch = new();
        string classic = Rules.ClassicPath;
        Run(scratch, "character", "new", "--module", classic, "--class", "fighter", "--race", "human", "--name", "Aldo", "--attributes", "str=16,dex=12,con=13,int=17,wis=10,cha=10", "--out", "aldo.json");
        Run(scratch, "character", "level", "aldo.json", "--module", classic, "--xp", "4500", "--seed", "2", "--trained");
        Run(scratch, "character", "level", "aldo.json", "--module", classic, "--xp", "0", "--class", "magic_user", "--seed", "5", "--trained");
        Run(scratch, "character", "new", "--module", classic, "--class", "fighter", "--race", "human", "--name", "Ada", "--attributes", "str=16,dex=13,con=15,int=10,wis=9,cha=11", "--seed", "2", "--out", "ada.json");
        Equip(scratch, "aldo.json", "classic:dagger");
        Equip(scratch, "ada.json", "classic:long_sword", "classic:chain_mail", "classic:shield");
        File.WriteAllText(Path.Combine(scratch.Root, "trial.script"), string.Join("\n",
            "status",
            "former 2 on",      // Ada has no former class
            "former 1 on",      // the fighter's sword arm, at a price
            "forward",          // the guards: Aldo fights as a fighter and forfeits his share
            "former 1 off",
            "forward",          // still forfeited: the rest of the adventure
            "status") + "\n");

        (int code, string output) = Run(scratch, "play", "--campaign", campaign, "--party", "aldo.json,ada.json", "--script", "trial.script", "--seed", "3",
            "--modules", Path.Combine(Rules.RepositoryRoot, "modules"), "--modules", Rules.FixturesRoot);

        Assert.Equal(0, code);
        Golden.Verify("classic-dual-class-play.txt", output.Replace(scratch.Root, "<scratch>", StringComparison.Ordinal).Replace(modules.Root, "<modules>", StringComparison.Ordinal));
    }

    [Fact]
    public void HandEditedSavesAreRefusedWithTheirPath()
    {
        using TempModules scratch = new();
        WriteParty(scratch, Rules.ClassicPath);
        Play(scratch, "--party", "ada.json,brom.json", "--script", Script("crypt-early-stairs.script"), "--save", "game.json");
        string save = File.ReadAllText(Path.Combine(scratch.Root, "game.json"));
        System.Text.Json.Nodes.JsonNode edited = System.Text.Json.Nodes.JsonNode.Parse(save)!;
        edited["sections"]!["position"]!["state"]!["x"] = 50;
        edited["commands"] = -1;
        edited["sections"]!["choice"]!["state"]!["menu"] = 5;
        edited["sections"]!["events"]!["state"]!["fired"] = new System.Text.Json.Nodes.JsonArray(3);
        edited["sections"]!["party"]!["state"]!["parties"]![0]!["members"] = new System.Text.Json.Nodes.JsonArray();
        File.WriteAllText(Path.Combine(scratch.Root, "bad.json"), edited.ToJsonString());

        File.WriteAllText(Path.Combine(scratch.Root, "empty.script"), "");
        (int code, string output) = Run(scratch, "play", "--campaign", SampleCrypt, "--load", "bad.json", "--script", "empty.script", "--json");

        Assert.Equal(1, code);
        JsonElement diagnostics = JsonDocument.Parse(output).RootElement.GetProperty("diagnostics");
        Assert.Equal(["$.commands"], diagnostics.EnumerateArray().Select(diagnostic => diagnostic.GetProperty("jsonPath").GetString()).Order());

        edited["commands"] = 3;
        File.WriteAllText(Path.Combine(scratch.Root, "bad.json"), edited.ToJsonString());
        (_, string again) = Run(scratch, "play", "--campaign", SampleCrypt, "--load", "bad.json", "--script", "empty.script", "--json");
        Assert.Equal(
            ["$.sections.choice.state.menu", "$.sections.events.state.fired[0]", "$.sections.position.state.x"],
            JsonDocument.Parse(again).RootElement.GetProperty("diagnostics").EnumerateArray().Select(diagnostic => diagnostic.GetProperty("jsonPath").GetString()).Order());

        // The party's size is checked once every section reads.
        edited["sections"]!["choice"]!["state"]!.AsObject().Remove("menu");
        edited["sections"]!["events"]!["state"]!["fired"] = new System.Text.Json.Nodes.JsonArray();
        edited["sections"]!["position"]!["state"]!["x"] = 0;
        File.WriteAllText(Path.Combine(scratch.Root, "bad.json"), edited.ToJsonString());
        (_, string sized) = Run(scratch, "play", "--campaign", SampleCrypt, "--load", "bad.json", "--script", "empty.script", "--json");
        Assert.Equal(
            ["$.sections.party.state.members"],
            JsonDocument.Parse(sized).RootElement.GetProperty("diagnostics").EnumerateArray().Select(diagnostic => diagnostic.GetProperty("jsonPath").GetString()).Order());
    }

    [Fact]
    public void CampaignDataIsCheckedAtLoad()
    {
        using TempModules modules = new();
        modules.Module("art", "assets");
        modules.Write("art/missing.json", """{ "type": "asset", "id": "missing", "media": "image", "file": "nowhere.svg" }""");
        Rules.WriteSmallRuleset(modules);
        string campaign = modules.Module("tale", "campaign", requires: $"{Require("rules", "*")}, {Require("art", "*")}");
        modules.Write("tale/hall.json", """
            { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+", "|  X  |", "+--+--+"],
              "entries": { "in": { "at": [0, 0], "facing": "east" } } }
            """);
        modules.Write("tale/yard.json", """
            { "type": "area", "id": "yard", "name": "Yard", "map": ["+--+", "|  |", "+--+"],
              "cells": [ { "at": [3, 0], "event": "go" } ], "entries": { "in": { "at": [0, 0], "facing": "east" } } }
            """);
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "yard", "entry": "gate" }, "party": { "min": 2, "max": 1 } }""");
        modules.Write("tale/flag.json", """{ "type": "variable", "id": "flag", "value_type": "boolean", "initial": "0" }""");
        modules.Write("tale/go.json", """{ "type": "event", "id": "go", "kind": "teleport", "area": "yard", "entry": "nowhere", "next": "say" }""");
        modules.Write("tale/say.json", """{ "type": "event", "id": "say", "kind": "set", "variable": "flag", "value": "campaign.var.count + 1" }""");
        modules.Write("tale/stuck.json", """{ "type": "event", "id": "stuck", "kind": "menu", "text": "?", "options": [ { "label": "x", "when": "false" } ] }""");

        ModuleSet set = ModuleLoader.Load(campaign, []);

        Assert.Equal(
            [("area.cell", "yard.json", "$.cells[0].at"), ("area.map", "hall.json", "$.map[1]"), ("event.menu", "stuck.json", "$.options")],
            set.Diagnostics.Select(diagnostic => (diagnostic.Rule, Path.GetFileName(diagnostic.File!), diagnostic.JsonPath!)).Order());
        Assert.Contains("Column 4", set.Diagnostics.Single(diagnostic => diagnostic.Rule == "area.map").Message, StringComparison.Ordinal);

        modules.Write("tale/hall.json", """{ "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+", "|  D  |", "+--+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } }""");
        modules.Write("tale/yard.json", """{ "type": "area", "id": "yard", "name": "Yard", "map": ["+--+", "|  |", "+--+"], "cells": [ { "at": [0, 0], "event": "go" } ], "entries": { "in": { "at": [0, 0], "facing": "east" } } }""");
        modules.Write("tale/stuck.json", """{ "type": "event", "id": "stuck", "kind": "menu", "text": "?", "options": [ { "label": "x" } ] }""");
        ModuleSet again = ModuleLoader.Load(campaign, []);

        Assert.Equal(
            [
                ("area.entry", "campaign.json", "$.start.entry"),
                ("area.entry", "go.json", "$.entry"),
                ("asset.file", "missing.json", "$.file"),
                ("campaign.party", "campaign.json", "$.party"),
                ("expression.type", "flag.json", "$.initial"),
                ("expression.type", "say.json", "$.value"),
            ],
            again.Diagnostics.Select(diagnostic => (diagnostic.Rule, Path.GetFileName(diagnostic.File!), diagnostic.JsonPath!)).Order());
        Assert.Contains("'count' is not a declared variable", again.Diagnostics.Single(diagnostic => diagnostic.File!.EndsWith("say.json", StringComparison.Ordinal)).Message, StringComparison.Ordinal);
    }

    private static List<string> Commands(JsonElement transcript)
    {
        return transcript.GetProperty("transcript").EnumerateArray()
            .Where(step => step.GetProperty("command").ValueKind == JsonValueKind.String)
            .Select(step => step.GetRawText())
            .ToList();
    }

    private static JsonElement Play(TempModules scratch, params string[] args)
    {
        (int code, string output) = Run(scratch, ["play", "--campaign", SampleCrypt, "--json", .. args]);
        Assert.Equal(0, code);
        return JsonDocument.Parse(output).RootElement.Clone();
    }

    internal static (int Code, string Output) Run(TempModules scratch, params string[] args)
    {
        using StringWriter output = new();
        int code = Cli.TalesCli.Run(args, output, scratch.Root);
        return (code, output.ToString());
    }

    internal static void WriteParty(TempModules scratch, string classic)
    {
        Run(scratch, "character", "new", "--module", classic, "--class", "fighter", "--race", "human", "--name", "Ada", "--attributes", "str=16,dex=13,con=15,int=10,wis=9,cha=11", "--seed", "2", "--out", "ada.json");
        Run(scratch, "character", "new", "--module", classic, "--class", "cleric", "--race", "dwarf", "--name", "Brom", "--attributes", "str=13,dex=10,con=14,int=9,wis=15,cha=10", "--spells", "cure_light_wounds", "--seed", "4", "--out", "brom.json");
        Equip(scratch, "ada.json", "classic:long_sword", "classic:chain_mail", "classic:shield");
        Equip(scratch, "brom.json", "classic:heavy_mace", "classic:chain_mail");
    }

    private static void Equip(TempModules scratch, string file, params string[] items)
    {
        string path = Path.Combine(scratch.Root, file);
        System.Text.Json.Nodes.JsonNode node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        node["equipment"] = new System.Text.Json.Nodes.JsonArray(items.Select(item => (System.Text.Json.Nodes.JsonNode)item!).ToArray());
        File.WriteAllText(path, node.ToJsonString());
    }

    internal static void Copy(string from, string to)
    {
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }
}
