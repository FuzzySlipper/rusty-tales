using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>Anyone with progression grows as the player's characters do (#12113).</summary>
public sealed class GrowthTests
{
    private const string Alpha = "gr-woods.wolf.5";
    private const string Runt = "gr-woods.wolf.4";
    private const string Hero = "gr-woods.hero";

    /// <summary>Walkthrough 1: what two wolves' fight is worth goes to the one still standing, who takes a level and keeps it.</summary>
    [Fact]
    public void AWolfThatFightsForItsPackTakesALevelAndKeepsIt()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        Do(runner, $"hurt {Runt} 5");
        Do(runner, "loose");
        List<PlayFact> hunt = runner.Execute("wait 12s", DeterministicRandom.Shared);
        string told = string.Join('\n', hunt.Select(fact => fact.Describe()));
        Assert.True(Find(runner, Runt)!.Durable.Dead, told);
        Assert.True(!runner.State.Characters.AllCharacters.All.Any(one => one.Template?.Id == "goblin"), told);
        Character alpha = Find(runner, Alpha)!;
        Assert.Equal((2, 60m, 10m), (alpha.Level, alpha.Experience, alpha.Tracks["hp"].Max));
        decimal wounds = alpha.Tracks["hp"].Max!.Value - alpha.Tracks["hp"].Current!.Value;
        Assert.True(wounds > 0, told);

        runner = Reload(set, runner);
        alpha = Find(runner, Alpha)!;
        Assert.Equal((2, wounds), (alpha.Level, alpha.Tracks["hp"].Max!.Value - alpha.Tracks["hp"].Current!.Value));
        Assert.Equal(0m, runner.State.Party[0].Experience);
    }

    /// <summary>Two counted goblins leave the campaign with their bodies, unless their definition says otherwise; a module hears of it first.</summary>
    [Theory]
    [InlineData("", 0)]
    [InlineData("\"keep\": true, ", 2)]
    public void TheDeadLeaveTheCampaignWithTheirBodiesUnlessKept(string keep, int left)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Begin(Load(scratch, """, "plan": [{ "level": 3, "features": ["gr-rules:keen_nose"] }]""", keep));
        Do(runner, "loose");
        string told = string.Join('\n', runner.Execute("wait 12s", DeterministicRandom.Shared).Select(fact => fact.Describe()));
        runner = Reload(set, runner);
        List<Character> goblins = [.. runner.State.Characters.AllCharacters.All.Where(one => one.Template?.Id == "goblin")];
        Assert.Equal(left, goblins.Count);
        Assert.All(goblins, goblin => Assert.True(goblin.Durable.Dead && goblin.Position is null));
        Assert.Equal(2 - left, told.Split("is gone: body_gone").Length - 1);
    }

    /// <summary>A level that offers a choice is taken as the plan has it by anyone the player doesn't control, and waits for the player otherwise.</summary>
    [Fact]
    public void AnyoneButThePlayersCharactersChooseByTheirPlan()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        Do(runner, $"tutor {Alpha}");
        Character alpha = Find(runner, Alpha)!;
        Assert.Equal(3, alpha.Level);
        Assert.Equal(["keen_nose"], alpha.Levels[^1].Features.Select(feature => feature.Id));

        Do(runner, $"tutor {Hero}");
        Character hero = Find(runner, Hero)!;
        Assert.Equal(2, hero.Level);
        Assert.True(CharacterRules.ReadyToLevel(runner.Rules, hero));
        Do(runner, "level 1 --feature thick_hide");
        Assert.Equal(3, hero.Level);
    }

    /// <summary>An operation gives levels as well as taking them: to someone with levels, someone who only acts at one, and one of the player's.</summary>
    [Fact]
    public void AnOperationGivesLevelsToAnyone()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        Do(runner, $"raise {Alpha} 2");
        Character alpha = Find(runner, Alpha)!;
        Assert.Equal((3, 200m, 14m), (alpha.Level, alpha.Experience, alpha.Tracks["hp"].Max));
        Assert.Equal(["keen_nose"], alpha.Levels[^1].Features.Select(feature => feature.Id));
        Do(runner, $"raise {Alpha} -1");
        Assert.Equal((2, 10m), (alpha.Level, alpha.Tracks["hp"].Max));

        const string Goblin = "gr-woods.goblin.3";
        Do(runner, $"raise {Goblin} 1");
        Character goblin = Find(runner, Goblin)!;
        Assert.Equal((2, 4m), (goblin.ToCreature().Level, goblin.Tracks["hp"].Max));

        Assert.Contains("needs choices", Say(runner, $"raise {Hero} 2"), StringComparison.Ordinal);
        Character hero = Find(runner, Hero)!;
        Assert.Equal((2, true), (hero.Level, CharacterRules.ReadyToLevel(runner.Rules, hero)));
    }

    /// <summary>A module whose wolf would face a choice nobody makes is told which level and where to make it.</summary>
    [Fact]
    public void AModuleMustPlanTheChoicesNobodyMakes()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, plan: "");
        ModuleDiagnostic problem = Assert.Single(set.Diagnostics);
        Assert.Equal(("character.plan", "$.progression.plan"), (problem.Rule, problem.JsonPath));
        Assert.Contains("level 3", problem.Message, StringComparison.Ordinal);
        Assert.Contains("keen_nose", problem.Message, StringComparison.Ordinal);
    }

    /// <summary>So is one whose wolf only ever comes into play by being called up, or as a member of a body.</summary>
    [Theory]
    [InlineData("""{ "type": "event", "id": "call", "kind": "effect", "member": 1, "operations": [{ "op": "summon", "character": "cub" }] }""", true)]
    [InlineData("""{ "type": "event", "id": "call", "kind": "join", "character": "cub" }""", false)]
    [InlineData("""{ "type": "area", "id": "den", "name": "Den", "clock": { "mode": "real_time" }, "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } } }, { "type": "tactics", "id": "den_tactics", "area": "den", "factions": { "wild": {}, "party": {} }, "bodies": [{ "id": "party", "body": "hero_body", "party": true }, { "id": "lair", "body": "hunter", "at": [1, 0], "facing": "west", "members": [{ "character": "cub" }] }] }""", true)]
    public void SoMustWhoeverIsCalledUpOrStandsInABody(string use, bool needsPlan)
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, """, "plan": [{ "level": 3, "features": ["gr-rules:keen_nose"] }]""", more: $$"""
            { "type": "character", "id": "cub", "name": "Cub", "progression": { "levels": [{ "class": "gr-rules:beast", "gain": 6 }] }, "vitals": { "tracks": { "hp": { "current": 6, "max": 6 } } }, "stats": { "wit": 6 }, "faction": { "id": "wild" } },
            {{use}},
            """);
        Assert.Equal(needsPlan ? ["character.plan"] : [], set.Diagnostics.Select(problem => problem.Rule));
        Assert.All(set.Diagnostics, problem => Assert.Contains("cub", problem.Message + problem.JsonPath + problem.File, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Walkthrough 1 where characters have no levels: a milestone does the same job for someone who isn't the player's.</summary>
    [Fact]
    public void AMilestoneChangesSomeoneWhoIsntThePlayers()
    {
        using TempModules scratch = new();
        ServicesTests.CopyWithCoin(scratch, "fate-condensed");
        scratch.Module("gm-art", "assets");
        string path = scratch.Module("gm-town", "campaign", requires: TempModules.Require("fate-condensed", "^0.1.0") + ", " + TempModules.Require("gm-art", "^0.1.0"));
        scratch.Write("gm-town/town.json", """
            [
              { "type": "character", "id": "hero", "extends": "fate-condensed:thug", "name": "Hero" },
              { "type": "character", "id": "smith", "extends": "fate-condensed:thug", "name": "Smith", "position": { "area": "square", "at": [1, 0] } },
              { "type": "event", "id": "lesson", "kind": "milestone", "text": "The smith has learned from the trade.", "to": ["gm-town.smith"], "raises": { "crafts": 1 }, "features": ["fate-condensed:iron_will"] },
              { "type": "area", "id": "square", "name": "Square", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } } },
              { "type": "campaign", "id": "town", "name": "Town", "start": { "area": "square", "entry": "start" }, "party": { "min": 1, "max": 3 }, "starting_party": ["hero"] }
            ]
            """);
        (ModuleSet set, CampaignRunner runner) = Begin(path, scratch);
        decimal before = Crafts(runner, "gm-town.smith"), hero = Crafts(runner, "gm-town.hero");
        runner.RunEvent(runner.Rules.Find(DefinitionTypes.Event, "gm-town:lesson", out _)!, DeterministicRandom.Shared);
        runner = Reload(set, runner);
        Assert.Equal((before + 1, hero), (Crafts(runner, "gm-town.smith"), Crafts(runner, "gm-town.hero")));
        Assert.Equal(["iron_will"], Find(runner, "gm-town.smith")!.MilestoneFeatures.Select(feature => feature.Id));
    }

    private static decimal Crafts(CampaignRunner runner, string id) =>
        new Core.Rules.Evaluator(runner.Rules, null).Stat(Find(runner, id)!.ToCreature(), "crafts").Number;

    private static Character? Find(CampaignRunner runner, string id) => runner.State.Characters.AllCharacters.Find(id);

    private static void Do(CampaignRunner runner, string command)
    {
        foreach (PlayFact fact in runner.Execute(command, DeterministicRandom.Shared))
        {
            Assert.False(fact is ScriptRefusedFact or ScriptFailedFact or RefusedFact, $"{command}: {fact.Describe()}");
        }
    }

    private static string Say(CampaignRunner runner, string command) =>
        string.Join('\n', runner.Execute(command, DeterministicRandom.Shared).Select(fact => fact is ScriptSaidFact said ? said.Text : fact.Describe()));

    private static CampaignRunner Reload(ModuleSet set, CampaignRunner runner)
    {
        List<ModuleDiagnostic> problems = [];
        CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "save.json", set, problems);
        Assert.Empty(problems);
        return new CampaignRunner(set.Rules!, state!);
    }

    private static (ModuleSet Set, CampaignRunner Runner) Start(TempModules scratch) =>
        Begin(Load(scratch, """, "plan": [{ "level": 3, "features": ["gr-rules:keen_nose"] }]"""));

    private static (ModuleSet Set, CampaignRunner Runner) Begin(string path, TempModules scratch) => Begin(ModuleLoader.Load(path, [scratch.Root]));

    private static (ModuleSet Set, CampaignRunner Runner) Begin(ModuleSet set)
    {
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics));
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 3));
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }

    private static ModuleSet Load(TempModules scratch, string plan, string keep = "", string more = "")
    {
        scratch.Module("gr-rules", "ruleset");
        scratch.Write("gr-rules/rules.json", """
            [
              { "type": "attribute", "id": "wit", "name": "Wit", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Health", "min": "0", "from_levels": true },
              { "type": "feature", "id": "keen_nose", "name": "Keen nose", "kind": "knack" },
              { "type": "feature", "id": "thick_hide", "name": "Thick hide", "kind": "knack" },
              { "type": "class", "id": "beast", "name": "Beast", "levels": [{ "xp": 0, "hp": "6" }, { "xp": 50, "hp": "4" }, { "xp": 200, "hp": "4", "grants": [{ "kind": "knack" }] }] },
              { "type": "action", "id": "slap", "name": "Slap", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "amount": "1" }] },
              {
                "type": "combat", "id": "fight", "name": "Fight", "round_seconds": 3, "track": "hp", "defeated": "self.hp <= 0", "dead": "self.hp <= 0",
                "initiative": "self.wit", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "budget": [{ "id": "action", "per_turn": 1 }]
              }
            ]
            """);
        scratch.Module("gr-art", "assets");
        string path = scratch.Module("gr-woods", "campaign", requires: TempModules.Require("gr-rules", "^0.1.0") + ", " + TempModules.Require("gr-art", "^0.1.0"));
        scratch.Manifest("gr-woods", """
            { "format": 1, "id": "gr-woods", "kind": "campaign", "version": "0.1.0", "title": "Woods",
              "requires": [{ "id": "gr-rules", "version": "^0.1.0" }, { "id": "gr-art", "version": "^0.1.0" }],
              "provenance": "Test.", "scripts": { "files": ["scripts/woods.ts"] } }
            """);
        scratch.Write("gr-woods/scripts/out/woods.js", """
            on("character.removed", (event) => say(`${event.character} is gone: ${event.reason}`));
            const on_one = (id, work) => op({ op: "apply", creature: id, do: work });
            command("hurt", (words) => on_one(words[1], { op: "damage", track: "gr-rules:hp", amount: words[2] }));
            command("raise", (words) => on_one(words[1], { op: "alter_level", amount: words[2] }));
            command("tutor", (words) => op({ op: "run_event", event: words[1] === "gr-woods.hero" ? "gr-woods:hero_lesson" : "gr-woods:wolf_lesson" }));
            command("loose", () => op({ op: "set_position", party: "gr-woods.pack", position: { area: "gr-woods:glade", at: [3, 0] } }));
            """);
        string hunter = "\"behavior\": { \"body\": \"hunter\", \"tactics\": \"hunt\" }";
        scratch.Write("gr-woods/woods.json", $$"""
            [
              { "type": "timed_action", "id": "bite", "name": "Bite", "windup_ms": "100", "recovery_ms": "400", "target": { "shape": "line", "range": 1 }, "hit": [{ "op": "damage", "track": "gr-rules:hp", "amount": "1" }] },
              { "type": "tactical_behavior", "id": "hunt", "name": "Hunt", "sight": 9, "view": "around", "start": "chase", "states": { "chase": { "do": "chase", "act": "bite" } } },
              { "type": "body", "id": "hunter", "name": "Hunter", "faction": "wild", "step_ms": 300, "turn_ms": 100, "actions": ["bite"] },
              { "type": "body", "id": "hero_body", "name": "Hero", "faction": "party", "step_ms": 300, "turn_ms": 100 },
              {{more}}
              { "type": "character", "id": "hero", "name": "Hero", "progression": { "levels": [{ "class": "gr-rules:beast", "gain": 6 }] }, "vitals": { "tracks": { "hp": { "current": 6, "max": 6 } } }, "stats": { "wit": 9 } },
              { "type": "character", "id": "wolf", "name": "Wolf", "progression": { "levels": [{ "class": "gr-rules:beast", "gain": 6 }]{{plan}} }, "vitals": { "tracks": { "hp": { "current": 6, "max": 6 } } }, "stats": { "wit": 6 }, "faction": { "id": "wild" }, {{hunter}} },
              { "type": "character", "id": "goblin", "name": "Goblin", {{keep}}"vitals": { "tracks": { "hp": "2" } }, "stats": { "wit": 5 }, "faction": { "id": "goblins" }, {{hunter}}, "combat": { "acts_as": { "level": 1 }, "xp": 30 } },
              { "type": "party", "id": "pack", "name": "Wolf pack", "members": [{ "character": "wolf", "count": 2 }] },
              { "type": "party", "id": "goblins", "name": "Goblins", "members": [{ "character": "goblin", "count": 2 }], "position": { "area": "glade", "at": [5, 0] } },
              { "type": "event", "id": "wolf_lesson", "kind": "experience", "amount": "200", "each": true, "to": ["gr-woods.wolf.5"] },
              { "type": "event", "id": "hero_lesson", "kind": "experience", "amount": "200" },
              { "type": "area", "id": "glade", "name": "Glade", "clock": { "mode": "real_time" }, "map": ["+--+--+--+--+--+--+", "|                 |", "+--+--+--+--+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } } },
              { "type": "tactics", "id": "glade_tactics", "area": "glade", "factions": { "wild": { "hostile_to": ["goblins"] }, "goblins": { "hostile_to": ["wild"] }, "party": {} }, "bodies": [{ "id": "party", "body": "hero_body", "party": true }] },
              { "type": "campaign", "id": "woods", "name": "Woods", "clock": { "mode": "real_time", "step_ms": 50 }, "start": { "area": "glade", "entry": "start" }, "party": { "min": 1, "max": 3 }, "starting_party": ["hero"] }
            ]
            """);
        return ModuleLoader.Load(path, [scratch.Root]);
    }
}
