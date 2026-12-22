using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>What play does to a character: levels lost, stats changed, classes changed, and a save that loads afterwards (#12068).</summary>
public sealed class PlayedCharacterTests
{
    [Fact]
    public void LosingEveryLevelOfANewClassGoesBackToTheOneLeft()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        Character ada = runner.State.Party[0];
        Definition fighter = Find(set, DefinitionTypes.Class, "fighter");
        ada.LeftClasses.Add(fighter);
        ada.Levels.Add(new LevelTaken(Find(set, DefinitionTypes.Class, "mage"), 2, []));

        Assert.Equal(-1, CharacterMutations.ApplyAlterLevel(set.Rules!, ada, -1, out int level));
        Assert.Equal(1, level);
        Assert.Equal([fighter], ada.AdvancingClasses());
        CharacterRules.Award(set.Rules!, ada, 50, new DiceRoller(DeterministicRandom.Shared, 1, "test.award"));
        Assert.Equal(50, ada.ClassExperience[fighter]);
    }

    [Fact]
    public void AClassDrainedAwayIsNotOneItLeft()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        Character ada = runner.State.Party[0];
        Definition fighter = Find(set, DefinitionTypes.Class, "fighter");
        Definition mage = Find(set, DefinitionTypes.Class, "mage");
        ada.LeftClasses.AddRange([fighter, mage]);
        ada.Levels.Add(new LevelTaken(mage, 2, []));
        ada.Levels.Add(new LevelTaken(Find(set, DefinitionTypes.Class, "thief"), 2, []));

        Assert.Equal(-2, CharacterMutations.ApplyAlterLevel(set.Rules!, ada, -2, out _));
        Assert.Empty(ada.LeftClasses);

        // Taken again, the mage is the class that advances.
        ada.LeftClasses.Add(fighter);
        ada.Levels.Add(new LevelTaken(mage, 2, []));
        CharacterRules.Award(set.Rules!, ada, 20, new DiceRoller(DeterministicRandom.Shared, 1, "test.award"));
        Assert.Equal(20, ada.ClassExperience[mage]);
    }

    [Fact]
    public void LosingALevelNeverRaisesTheMaximum()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        RuleSet rules = set.Rules!;
        Character ada = runner.State.Party[0];
        ada.Levels.Add(new LevelTaken(Find(set, DefinitionTypes.Class, "fighter"), 2, []));
        ada.ActiveConditions.Apply(Find(set, DefinitionTypes.Condition, "hardy"));
        Assert.True(CharacterMutations.ChangeStat(rules, ada, "max_hp", 4, 0, out _, out _));

        Assert.Equal(-1, CharacterMutations.ApplyAlterLevel(rules, ada, -1, out _));
        Assert.Equal(2, new Evaluator(rules, null).TrackMax(ada.ToCreature(), rules.Tracks["hp"]));
        Assert.Equal(2, ada.Tracks["hp"].Current);
    }

    [Fact]
    public void ASceneReportsTheMaximumItLeaves()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        Character ada = runner.State.Party[0];
        Definition hp = set.Rules!.Tracks["hp"];

        SceneStatAlteredFact cut = Assert.Single(runner.Execute("forward", DeterministicRandom.Shared).OfType<SceneStatAlteredFact>());
        Assert.Equal((-12m, 3m), (cut.Delta, cut.After));
        Assert.Equal(3, new Evaluator(set.Rules, null).TrackMax(ada.ToCreature(), hp));
    }

    [Fact]
    public void APromotionIntoAClassWithFewerLevelsLoads()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        Character ada = runner.State.Party[0];
        ada.Levels.Add(new LevelTaken(Find(set, DefinitionTypes.Class, "fighter"), 5, []));
        Assert.Contains(runner.Execute("promote 1 captain", DeterministicRandom.Shared), fact => fact is ClassPromotedFact);

        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "game.json", set, problems);
        Assert.Empty(problems);
        Assert.Equal(2, loaded!.Party[0].ClassLevels()[Find(set, DefinitionTypes.Class, "captain")]);
    }

    [Fact]
    public void APromotionIntoAClassWithFewerLevelsImports()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        Character ada = runner.State.Party[0];
        Definition captain = Find(set, DefinitionTypes.Class, "captain");
        ada.Levels.Add(new LevelTaken(Find(set, DefinitionTypes.Class, "fighter"), 5, []));
        ada.Tracks["hp"].Max = 15;
        Assert.Contains(runner.Execute("promote 1 captain", DeterministicRandom.Shared), fact => fact is ClassPromotedFact);
        JsonObject saved = JsonNode.Parse(CharacterFile.ToJson(ada))!.AsObject();

        CharacterImportResult same = Import(saved);
        Assert.Equal(2, same.Character!.ClassLevels()[captain]);
        Assert.Equal([10, 5], same.Character.Levels.Select(level => level.Gain));
        Assert.Equal(15, same.Character.Tracks["hp"].Max);
        Assert.DoesNotContain(same.Log, line => line.Contains("level", StringComparison.OrdinalIgnoreCase));

        // Another version of the ruleset holds the character to the class's levels, and what they gave goes with them.
        JsonObject stamp = saved["modules"]!.AsArray().Select(node => node!.AsObject()).Single(node => (string?)node["id"] == captain.Module);
        stamp["version"] = "0.1.1";
        CharacterImportResult other = Import(saved);
        Assert.Equal(1, other.Character!.ClassLevels()[captain]);
        Assert.Equal(10, other.Character.Tracks["hp"].Max);
        Assert.Contains("Trimmed excess level in 'Captain' (target ruleset caps 'Captain' at level 1).", other.Log);
        Assert.Contains("Changed the maximum Hit points from 15 to 10, for level 1.", other.Log);

        CharacterImportResult Import(JsonObject character)
        {
            using JsonDocument document = JsonDocument.Parse(character.ToJsonString());
            CharacterImportResult result = CharacterImport.Import(document.RootElement, "ada.json", set, policy: new CharacterImportPolicy(AllowHigherLevel: true));
            Assert.Empty(result.Problems);
            return result;
        }
    }

    [Fact]
    public void AMaximumChangesByWhatWasAskedWhateverModifiersAddToIt()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        RuleSet rules = set.Rules!;
        Character ada = runner.State.Party[0];
        ada.ActiveConditions.Apply(Find(set, DefinitionTypes.Condition, "hardy"));
        foreach ((string track, decimal start) in new[] { ("hp", 15m), ("mana", 11m) })
        {
            Definition definition = rules.Tracks[track];
            Assert.Equal(start, Max(ada, definition));

            Assert.True(CharacterMutations.ChangeStat(rules, ada, $"max_{track}", null, 2, out _, out decimal after));
            Assert.Equal(start + 2, after);
            Assert.Equal(start + 2, Max(ada, definition));

            Assert.True(CharacterMutations.ChangeStat(rules, ada, $"max_{track}", 9, 0, out decimal delta, out after));
            Assert.Equal((9, 9 - (start + 2)), (after, delta));
            Assert.Equal(9, Max(ada, definition));
        }

        decimal Max(Character character, Definition track) => new Evaluator(rules, null).TrackMax(character.ToCreature(), track);
    }

    [Fact]
    public void SpellSlotsKeepTheLastRowPastTheEndOfTheTable()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        Character ada = runner.State.Party[0];
        ada.Levels.Clear();
        Definition mage = Find(set, DefinitionTypes.Class, "mage");
        for (int level = 0; level < 3; level++)
        {
            ada.Levels.Add(new LevelTaken(mage, 2, []));
        }

        Assert.Equal([3], ada.SpellSlots().Single().Slots);
        Assert.Equal(3, new Evaluator(set.Rules!, null).Stat(ada.ToCreature(), "slots").Number);
    }

    [Fact]
    public void ALevelRecordsScoresWhenABoostDependsOnThem()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        Character ada = runner.State.Party[0];
        List<ModuleDiagnostic> problems = [];
        CharacterRules.AddExperience(set.Rules!, ada, 100, new DiceRoller(DeterministicRandom.Shared, 1, "test.level"), problems, boosts: ["wit"]);
        Assert.Empty(problems);
        Assert.Equal(2, ada.Level);

        // The boost was granted for a might of 12. Weakened since, the character still explains how it got it.
        ada.Attributes["might"] = 11;
        using System.Text.Json.JsonDocument file = System.Text.Json.JsonDocument.Parse(CharacterFile.ToJson(ada));
        Assert.NotNull(CharacterFile.Read(file.RootElement, "ada.json", "$", set, problems));
        Assert.Empty(problems);
    }

    [Fact]
    public void ASaveLoadsACharacterThatCouldNotBeMadeThatWay()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        Character ada = runner.State.Party[0];

        // Weakened below what her first feature asks, and wearing mail her new class forbids.
        Assert.True(CharacterMutations.ChangeStat(set.Rules!, ada, "might", null, -4, out _, out _));
        ada.Levels[0] = ada.Levels[0] with { Class = Find(set, DefinitionTypes.Class, "mage") };
        ada.ClassExperience.Clear();

        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "game.json", set, problems);
        Assert.Empty(problems);
        Assert.Equal(CharacterFile.ToJson(ada), CharacterFile.ToJson(loaded!.Party[0]));

        // The same character from an author is refused, for both reasons' first.
        using System.Text.Json.JsonDocument file = System.Text.Json.JsonDocument.Parse(CharacterFile.ToJson(ada));
        Assert.Null(CharacterFile.Read(file.RootElement, "ada.json", "$", set, problems));
        Assert.Contains(problems, problem => problem.JsonPath == "$.equipment[0]");
    }

    [Fact]
    public void CreatingARosterCharacterWithAScoreGivenAsTextIsRefusedByName()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        IReadOnlyList<PlayFact> facts = runner.Execute("recruit", DeterministicRandom.Shared);
        Assert.Contains("have no might", Assert.Single(facts.OfType<RefusedFact>()).Reason, StringComparison.Ordinal);
        Assert.Empty(runner.State.Roster);
    }

    private static Definition Find(ModuleSet set, DefinitionType type, string id) => set.Rules!.Find(type, $"played:{id}", out _)!;

    private static (ModuleSet Set, CampaignRunner Runner) Start(TempModules scratch)
    {
        scratch.Module("played-art", "assets");
        scratch.Module("played", "ruleset");
        scratch.Write("played/rules.json", """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 20, "default": 10 },
              { "type": "attribute", "id": "wit", "name": "Wit", "min": 1, "max": 20, "default": 10 },
              { "type": "derived", "id": "slots", "name": "Slots", "value": "spell_slots(1)" },
              { "type": "track", "id": "hp", "name": "Hit points", "from_levels": true, "min": 0 },
              { "type": "track", "id": "mana", "name": "Mana", "max": "6", "min": 0 },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "condition", "id": "hardy", "name": "Hardy", "modifiers": [{ "track": "hp", "value": "5" }, { "track": "mana", "value": "5" }] },
              { "type": "item", "id": "mail", "name": "Mail", "kind": "armor", "cost": 1, "currency": "gold", "weight": 1 },
              { "type": "feature", "id": "brawny", "name": "Brawny", "kind": "talent", "requirements": "self.might >= 11" },
              { "type": "table", "id": "raises", "name": "Raises", "keys": [{ "name": "score", "type": "number" }], "value": "number", "rows": [["1+", 1]] },
              {
                "type": "advancement", "id": "standard", "name": "Standard", "experience": "split",
                "level_boosts": [{ "count": 1, "when": "self.level == 2 and self.might >= 12", "amounts": "raises" }]
              },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "10" }, { "xp": 100, "hp": "5" }], "actions": [], "promotions": [{ "to": "captain", "stage": 1 }] },
              { "type": "class", "id": "captain", "name": "Captain", "levels": [{ "xp": 0, "hp": "10" }], "actions": [] },
              { "type": "class", "id": "thief", "name": "Thief", "levels": [{ "xp": 0, "hp": "4" }], "actions": [] },
              {
                "type": "class", "id": "mage", "name": "Mage", "levels": [{ "xp": 0, "hp": "2" }, { "xp": 50, "hp": "2" }], "xp_formula": "class.level * 50", "hp_formula": "2", "max_level": 5,
                "spell_slots": [[1], [3]], "equipment": "item.kind != 'armor'", "actions": []
              },
              {
                "type": "combat", "id": "fight", "name": "Fight", "track": "hp", "defeated": "self.hp <= 0", "dead": "never", "initiative": "self.wit",
                "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "round_seconds": 6,
                "budget": [{ "id": "action", "per_turn": 1 }]
              },
              { "type": "character-creation", "id": "standard", "name": "Standard", "default": true, "attributes": ["might", "wit"], "attribute_roll": "10", "features": [{ "kind": "talent", "count": 1 }] },
              { "type": "character-creation", "id": "plain", "name": "Plain", "attributes": ["might", "wit"], "attribute_roll": "10" }
            ]
            """);
        scratch.Write("played-camp/module.json", """
            {
              "format": 1, "id": "played-camp", "kind": "campaign", "version": "0.1.0", "title": "Played", "provenance": "Test fixture.",
              "requires": [{ "id": "played", "version": "^0.1.0" }, { "id": "played-art", "version": "^0.1.0" }],
              "scripts": { "files": ["scripts/camp.ts"], "state": {} }
            }
            """);
        scratch.Write("played-camp/scripts/camp.ts", "export {};\n");
        scratch.Write("played-camp/scripts/out/camp.js", """
            command("recruit", function () {
              op({
                op: "manage_roster", action: "create",
                request_json: JSON.stringify({ name: "Bo", race: "played:human", class: "played:fighter", creation: "played:plain", attributes: { wit: 13, might: "15" } })
              });
            });
            """);
        scratch.Write("played-camp/campaign.json", """
            [
              { "type": "campaign", "id": "main", "name": "Main", "start": { "area": "hall", "entry": "start" }, "party": { "min": 1, "max": 1 }, "starting_party": ["ada"] },
              {
                "type": "character", "id": "ada", "name": "Ada", "race": "played:human",
                "vitals": { "tracks": { "hp": { "current": 10, "max": 10 }, "mana": { "current": 6 } } },
                "stats": { "might": 12, "wit": 12 },
                "progression": {
                  "creation": "played:standard",
                  "levels": [{ "class": "played:fighter", "gain": 10, "features": ["played:brawny"] }],
                  "class_experience": { "played:fighter": 0 }
                },
                "belongings": { "equipment": ["played:mail"] }
              },
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "triggers": [{ "at": [1, 0], "event": "curse" }] },
              {
                "type": "event", "id": "curse", "kind": "effect", "member": 1,
                "operations": [
                  { "op": "apply_condition", "condition": "played:hardy" },
                  { "op": "alter_stat", "stat": "max_hp", "amount": "0 - 12" }
                ]
              }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "played-camp"), [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }
}
