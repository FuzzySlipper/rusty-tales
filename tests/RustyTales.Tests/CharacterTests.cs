using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Characters;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

public sealed class CharacterTests
{
    private static string Ascend => Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "ascend");

    private static string Degrees => Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "degrees");

    [Fact]
    public void LevellingStopsAtTheLastLevel()
    {
        ModuleSet set = ModuleLoader.Load(Ascend, []);
        Character character = Build(set, new CharacterBuildSpec("x", Race: "folk", Classes: ["warrior"], Attributes: Scores(12, 13, 10, 10), Features: ["iron_will", "improved_initiative"]))!;

        List<ModuleDiagnostic> problems = [];
        List<LevelGain>? gains = WithDice(dice => CharacterRules.AddExperience(
            set.Rules!, character, 1_000_000, dice, problems, features: ["lightning_reflexes", "weapon_focus", "might_increase", "dodge"]));

        Assert.Empty(problems);
        Assert.Equal([2, 3, 4, 5], gains!.Select(gain => gain.Level));
        Assert.Equal(5, character.Level);
        Assert.True(character.LevelWaiting(set.Rules!));
        Assert.Equal(character.Levels.Sum(level => level.Gain), character.Tracks["hit_points"].Max);

        // The waiting levels go to another class, up to the last character level.
        gains = WithDice(dice => CharacterRules.AddExperience(set.Rules!, character, 0, dice, problems, "adept", ["great_fortitude", "might_increase"]));
        Assert.Empty(problems);
        Assert.Equal([6, 7, 8], gains!.Select(gain => gain.Level));
        Assert.Equal(new Dictionary<string, int> { ["warrior"] = 5, ["adept"] = 3 }, character.ClassLevels().ToDictionary(entry => entry.Key.Id, entry => entry.Value));
        Assert.Null(character.NextLevelExperience(set.Rules!));
    }

    [Fact]
    public void ExperienceAwardedInPlayLevelsWithoutChoicesAndOtherwiseWaits()
    {
        ModuleSet classic = ModuleLoader.Load(Rules.ClassicPath, []);
        Character fighter = Build(classic, new CharacterBuildSpec("Ada", Race: "human", Classes: ["fighter"], Attributes: new Dictionary<string, decimal> { ["str"] = 16, ["dex"] = 13, ["con"] = 15, ["int"] = 10, ["wis"] = 9, ["cha"] = 11 }))!;

        // Classic experience waits for paid training even when no choices are needed.
        List<LevelGain> gains = WithDice(dice => CharacterRules.Award(classic.Rules!, fighter, 2001, dice));
        Assert.Empty(gains);
        Assert.Equal(1, fighter.Level);
        Assert.True(CharacterRules.ReadyToLevel(classic.Rules!, fighter));

        // Ascend's levels take a class (and here a feat): the experience is kept, the level waits, and a failed try changes nothing.
        ModuleSet set = ModuleLoader.Load(Ascend, []);
        Character warrior = Build(set, new CharacterBuildSpec("x", Race: "folk", Classes: ["warrior"], Attributes: Scores(12, 13, 10, 10), Features: ["iron_will", "improved_initiative"]))!;
        Assert.Empty(WithDice(dice => CharacterRules.Award(set.Rules!, warrior, 1000, dice)));
        Assert.True(CharacterRules.ReadyToLevel(set.Rules!, warrior));
        string before = CharacterFile.ToJson(warrior);
        List<ModuleDiagnostic> problems = [];
        Assert.Null(WithDice(dice => CharacterRules.AddExperience(set.Rules!, warrior, 0, dice, problems)));
        Assert.Equal(before, CharacterFile.ToJson(warrior));
        Assert.NotNull(WithDice(dice => CharacterRules.AddExperience(set.Rules!, warrior, 0, dice, [], features: ["weapon_focus"])));
        Assert.Equal(2, warrior.Level);
    }

    [Fact]
    public void HitPointBonusesFollowTheStatsTheyRead()
    {
        ModuleSet set = ModuleLoader.Load(Ascend, []);
        Character character = Build(set, new CharacterBuildSpec("x", Race: "folk", Classes: ["warrior"], Attributes: Scores(14, 10, 14, 10), Features: ["iron_will", "improved_initiative"]))!;
        List<ModuleDiagnostic> problems = [];
        WithDice(dice => CharacterRules.AddExperience(set.Rules!, character, 3000, dice, problems, features: ["lightning_reflexes", "weapon_focus"]));
        Assert.Empty(problems);
        decimal before = MaxHitPoints(set, character);
        Assert.Equal(character.Levels.Sum(level => level.Gain) + (3 * 2), before);

        // The charm raises grit from 14 to 16, so every one of the three levels gains one more.
        character.Equipment.Add(set.Rules!.Find(Core.Definitions.DefinitionTypes.Item, "grit_charm", out _)!);

        Assert.Equal(before + 3, MaxHitPoints(set, character));
    }

    [Fact]
    public void MultiClassedRacesTakeTheMoreOrLessRestrictiveEquipmentRule()
    {
        ModuleSet set = ModuleLoader.Load(Rules.ClassicPath, []);
        RuleSet rules = set.Rules!;
        Dictionary<string, decimal> scores = new() { ["str"] = 15, ["dex"] = 14, ["con"] = 15, ["int"] = 12, ["wis"] = 10, ["cha"] = 9 };
        Character dwarf = Build(set, new CharacterBuildSpec("Thror", Race: "dwarf", Classes: ["fighter", "thief"], Attributes: scores))!;
        Character elf = Build(set, new CharacterBuildSpec("Lir", Race: "elf", Classes: ["fighter", "thief"], Attributes: scores))!;
        Core.Definitions.Definition chain = rules.Find(Core.Definitions.DefinitionTypes.Item, "chain_mail", out _)!;
        Core.Definitions.Definition sword = rules.Find(Core.Definitions.DefinitionTypes.Item, "long_sword", out _)!;

        // Dwarves take the more restrictive rule (the thief's), elves the less (the fighter's).
        Assert.Equal("Thror can't equip Chain mail: Thief doesn't allow it.", CharacterRules.EquipmentProblem(rules, dwarf, chain));
        Assert.Null(CharacterRules.EquipmentProblem(rules, dwarf, sword));
        Assert.Null(CharacterRules.EquipmentProblem(rules, elf, chain));
    }

    [Fact]
    public void RequirementsAreCheckedWithTheScoresOfTheirLevel()
    {
        using TempModules modules = new();
        ModuleSet set = ModuleLoader.Load(Degrees, []);
        Character tor = Build(set, new CharacterBuildSpec("Tor", Race: "hillfolk", Classes: ["vanguard"],
            Attributes: new Dictionary<string, decimal> { ["brawn"] = 16, ["finesse"] = 12, ["stamina"] = 14, ["intellect"] = 10, ["insight"] = 14, ["presence"] = 8 },
            Features: ["stonehide", "sentry", "hill_toughness", "shield_ward"]))!;
        List<ModuleDiagnostic> problems = [];
        WithDice(dice => CharacterRules.AddExperience(set.Rules!, tor, 4000, dice, problems, features: ["battle_cry", "steady_stance", "hill_lore"], boosts: ["brawn", "stamina", "insight", "finesse"]));
        Assert.Empty(problems);
        Assert.Equal(18m, tor.Attributes["brawn"]);
        string file = Path.Combine(modules.Root, "tor.json");
        File.WriteAllText(file, CharacterFile.ToJson(tor));
        Assert.NotNull(CharacterFile.Read(file, set, problems));

        // Stone fist needs brawn 18, which only level 5's boost gives, after that level's feat is chosen.
        System.Text.Json.Nodes.JsonNode edited = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
        edited["levels"]![4]!["features"]![0] = "degrees:stone_fist";
        File.WriteAllText(file, edited.ToJsonString());

        Assert.Null(CharacterFile.Read(file, set, problems));
        Assert.Contains("Level 5 (Vanguard): Tor doesn't meet degrees:stone_fist's requirements", Assert.Single(problems).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AFileWithEquipmentTheClassForbidsIsRefused()
    {
        using TempModules modules = new();
        ModuleSet set = ModuleLoader.Load(Rules.ClassicPath, []);
        Character mage = Build(set, new CharacterBuildSpec("Mira", Race: "human", Classes: ["magic_user"], Attributes: new Dictionary<string, decimal> { ["str"] = 9, ["dex"] = 12, ["con"] = 12, ["int"] = 16, ["wis"] = 10, ["cha"] = 10 }))!;
        mage.Equipment.Add(set.Rules!.Find(Core.Definitions.DefinitionTypes.Item, "chain_mail", out _)!);
        string file = Path.Combine(modules.Root, "mira.json");
        File.WriteAllText(file, CharacterFile.ToJson(mage));
        List<ModuleDiagnostic> problems = [];

        Assert.Null(CharacterFile.Read(file, set, problems));
        Assert.Equal(("character.file", "$.equipment[0]"), (Assert.Single(problems).Rule, problems[0].JsonPath));
    }

    [Fact]
    public void ImprovementAdvancementMarksSuccessfulSkillsAndPersistsThem()
    {
        using TempModules modules = new();
        string root = Rules.WriteSmallRuleset(modules);
        modules.Write("rules/craft.json", """{ "type": "derived", "id": "craft", "name": "Craft", "value": "self.str" }""");
        modules.Write("rules/advancement.json", """
            { "type": "advancement", "id": "improving", "name": "Improving skills", "kind": "improvement",
              "improvement": { "checks": [ { "skill": "craft", "when": "self.craft >= 10", "amount": "1" } ] } }
            """);
        modules.Write("rules/craft_check.json", """{ "type": "check", "id": "craft_check", "name": "Craft check", "roll": "1", "skill": "craft", "target": "1", "succeeds": "at-least" }""");

        ModuleSet set = ModuleLoader.Load(root, []);
        Assert.Empty(set.Diagnostics);
        Character character = Build(set, new CharacterBuildSpec("Ada", Classes: ["warrior"], Attributes: new Dictionary<string, decimal> { ["str"] = 10 }))!;
        List<ModuleDiagnostic> problems = [];

        Assert.True(CharacterRules.MarkSkillUse(set.Rules!, character, "craft", problems));
        Assert.Empty(problems);
        Assert.Equal(1, character.SkillMarks["craft"]);

        string file = Path.Combine(modules.Root, "ada.json");
        File.WriteAllText(file, CharacterFile.ToJson(character));
        Character loaded = CharacterFile.Read(file, set, problems)!;
        Assert.Empty(problems);
        Assert.Equal(1, loaded.SkillMarks["craft"]);

        List<SkillImprovement> improvements = WithDice(dice => CharacterRules.ImproveMarkedSkills(set.Rules!, loaded, dice, problems));
        Assert.Empty(problems);
        Assert.Equal(new SkillImprovement("craft", 1, 1, true), Assert.Single(improvements));
        Assert.Equal(1, loaded.StatBonuses["craft"]);
        Assert.Empty(loaded.SkillMarks);
    }

    [Fact]
    public void MilestoneAdvancementRaisesSkillsAndAddsStunts()
    {
        using TempModules modules = new();
        string root = Rules.WriteSmallRuleset(modules);
        modules.Write("rules/craft.json", """{ "type": "derived", "id": "craft", "name": "Craft", "value": "self.str" }""");
        modules.Write("rules/stunt.json", """{ "type": "feature", "id": "stunt", "name": "Stunt", "kind": "stunt" }""");
        modules.Write("rules/advancement.json", """
            { "type": "advancement", "id": "milestones", "name": "Milestones", "kind": "milestone",
              "milestones": { "skill_raise": { "count": 1, "amount": 1 }, "skill_swap": { "count": 0 }, "feature": { "kind": "stunt", "count": 1 } } }
            """);

        ModuleSet set = ModuleLoader.Load(root, []);
        Assert.Empty(set.Diagnostics);
        Character character = Build(set, new CharacterBuildSpec("Ada", Classes: ["warrior"], Attributes: new Dictionary<string, decimal> { ["str"] = 10 }))!;
        List<ModuleDiagnostic> problems = [];

        Assert.True(CharacterRules.ApplyMilestone(set.Rules!, character,
            new MilestoneChoices(new Dictionary<string, decimal> { ["craft"] = 1 }, Features: ["stunt"]), problems));
        Assert.Empty(problems);
        Assert.Equal(1, character.StatBonuses["craft"]);
        Assert.Equal("stunt", Assert.Single(character.MilestoneFeatures).Id);

        string file = Path.Combine(modules.Root, "ada.json");
        File.WriteAllText(file, CharacterFile.ToJson(character));
        Character loaded = CharacterFile.Read(file, set, problems)!;
        Assert.Empty(problems);
        Assert.Equal(1, loaded.StatBonuses["craft"]);
        Assert.Equal("stunt", Assert.Single(loaded.MilestoneFeatures).Id);
    }

    [Fact]
    public void FateModuleUsesMilestoneChoices()
    {
        string module = Path.Combine(Rules.RepositoryRoot, "modules", "fate-condensed");
        ModuleSet set = ModuleLoader.Load(module, []);
        Assert.Empty(set.Diagnostics);
        Character character = Build(set, new CharacterBuildSpec("Ruth", Features: ["quick_feet", "heavy_hitter", "iron_will"]))!;
        List<ModuleDiagnostic> problems = [];

        decimal before = character.Attributes["fight"];
        Assert.True(CharacterRules.ApplyMilestone(set.Rules!, character,
            new MilestoneChoices(new Dictionary<string, decimal> { ["fight"] = 1 }, Features: ["deadeye"]), problems));
        Assert.Empty(problems);
        Assert.Equal(before + 1, character.Attributes["fight"]);
        Assert.Contains(character.MilestoneFeatures, feature => feature.Id == "deadeye");
    }

    [Fact]
    public void ExperienceAwardDoesNotAssumeEveryAdvancementHasAnExperienceField()
    {
        string module = Path.Combine(Rules.RepositoryRoot, "modules", "fate-condensed");
        ModuleSet set = ModuleLoader.Load(module, []);
        Character character = Build(set, new CharacterBuildSpec("Ruth", Features: ["quick_feet", "heavy_hitter", "iron_will"]))!;

        List<LevelGain> gains = WithDice(dice => CharacterRules.Award(set.Rules!, character, 25, dice));

        Assert.Empty(gains);
        Assert.Equal(25, character.Experience);
    }

    [Fact]
    public void ClassfulNonExperienceAdvancementCanBeCreatedThroughCli()
    {
        using TempModules modules = new();
        string module = Rules.WriteSmallRuleset(modules);
        modules.Write("rules/warrior.json", """{ "type": "class", "id": "warrior", "name": "Warrior", "levels": [ { "hp": "1" } ] }""");
        modules.Write("rules/advancement.json", """
            { "type": "advancement", "id": "milestones", "name": "Milestones", "kind": "milestone",
              "milestones": { "skill_raise": { "count": 0, "amount": 1 }, "skill_swap": { "count": 0 }, "feature": { "kind": "stunt", "count": 0 } } }
            """);

        (int code, string output) = CampaignTests.Run(modules, "character", "make", "--module", module,
            "--class", "warrior", "--name", "Ada", "--attributes", "str=10", "--out", "ada.json");

        Assert.True(code == 0, output);
        Assert.True(File.Exists(Path.Combine(modules.Root, "ada.json")), output);
        Assert.Contains("Warrior", output, StringComparison.Ordinal);
    }

    [Fact]
    public void NonExperienceAdvancementRefusesExplicitExperienceLevel()
    {
        using TempModules scratch = new();
        string module = Path.Combine(Rules.RepositoryRoot, "modules", "fate-condensed");
        (int created, string creationOutput) = CampaignTests.Run(scratch, "character", "make", "--module", module,
            "--name", "Ruth", "--attributes", "fight=4,athletics=3,physique=3,notice=2,will=2,shoot=2,empathy=1,lore=1,provoke=1,stealth=1",
            "--feature", "quick_feet,heavy_hitter,iron_will", "--out", "ruth.json");
        Assert.True(created == 0, creationOutput);

        (int code, string output) = CampaignTests.Run(scratch, "character", "level", "ruth.json", "--module", module, "--xp", "100");

        Assert.Equal(1, code);
        Assert.Contains("milestone", output, StringComparison.Ordinal);
        Assert.Contains("no experience levels", output, StringComparison.Ordinal);
        ModuleSet set = ModuleLoader.Load(module, []);
        List<ModuleDiagnostic> problems = [];
        Character saved = CharacterFile.Read(Path.Combine(scratch.Root, "ruth.json"), set, problems)!;
        Assert.Empty(problems);
        Assert.Equal(0, saved.Experience);
    }

    [Fact]
    public void UniversalD100ModuleMarksAndImprovesADeclaredSkill()
    {
        string module = Path.Combine(Rules.RepositoryRoot, "modules", "universal-d100");
        ModuleSet set = ModuleLoader.Load(module, []);
        Assert.Empty(set.Diagnostics);
        Character character = Build(set, new CharacterBuildSpec("Rook",
            Attributes: new Dictionary<string, decimal>
            {
                ["str"] = 12, ["con"] = 12, ["siz"] = 12, ["int"] = 18, ["pow"] = 12, ["dex"] = 12, ["cha"] = 12,
            }, Features: ["warrior"]))!;
        List<ModuleDiagnostic> problems = [];

        Assert.True(CharacterRules.MarkSkillUse(set.Rules!, character, "sword", problems));
        Assert.Empty(problems);
        List<SkillImprovement> results = WithDice(dice => CharacterRules.ImproveMarkedSkills(set.Rules!, character, dice, problems));
        Assert.Empty(problems);
        Assert.Equal("sword", Assert.Single(results).Skill);
        Assert.Empty(character.SkillMarks);
    }

    [Fact]
    public void ToughnessRaisesTheMaximumEachTimeItIsTaken()
    {
        ModuleSet set = ModuleLoader.Load(Ascend, []);
        Character character = Build(set, new CharacterBuildSpec("x", Race: "folk", Classes: ["warrior"], Attributes: Scores(12, 10, 10, 10), Features: ["toughness", "improved_initiative"]))!;
        decimal before = MaxHitPoints(set, character);
        Assert.Equal(character.Levels[0].Gain + 3, before);
        Assert.Equal(before, character.Tracks["hit_points"].Current);

        List<ModuleDiagnostic> problems = [];
        WithDice(dice => CharacterRules.AddExperience(set.Rules!, character, 3000, dice, problems, features: ["weapon_focus", "toughness"]));
        Assert.Empty(problems);
        Assert.Equal(character.Levels.Sum(level => level.Gain) + 6, MaxHitPoints(set, character));
        Assert.Equal(MaxHitPoints(set, character), character.Tracks["hit_points"].Current);
    }

    [Fact]
    public void AFileWithAChoiceNoLevelGrantedIsRefused()
    {
        using TempModules modules = new();
        ModuleSet set = ModuleLoader.Load(Ascend, []);
        Character character = Build(set, new CharacterBuildSpec("Ilse", Race: "folk", Classes: ["adept"], Attributes: Scores(9, 12, 10, 16), Features: ["iron_will"]))!;
        System.Text.Json.Nodes.JsonNode edited = System.Text.Json.Nodes.JsonNode.Parse(CharacterFile.ToJson(character))!;
        edited["levels"]![0]!["features"]!.AsArray().Add("ascend:great_fortitude");
        string file = Path.Combine(modules.Root, "ilse.json");
        File.WriteAllText(file, edited.ToJsonString());
        List<ModuleDiagnostic> problems = [];

        Assert.Null(CharacterFile.Read(file, set, problems));
        ModuleDiagnostic problem = Assert.Single(problems);
        Assert.Equal(("character.file", "$.levels"), (problem.Rule, problem.JsonPath));
        Assert.Contains("Level 1 (Adept): Nothing granted a feat for ascend:great_fortitude", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ANewClassMustAcceptTheCharacter()
    {
        ModuleSet set = ModuleLoader.Load(Ascend, []);
        Character weak = Build(set, new CharacterBuildSpec("x", Race: "folk", Classes: ["warrior"], Attributes: Scores(12, 10, 10, 9), Features: ["iron_will", "improved_initiative"]))!;
        List<ModuleDiagnostic> problems = [];

        Assert.Null(WithDice(dice => CharacterRules.AddExperience(set.Rules!, weak, 1000, dice, problems, "adept")));
        Assert.Equal("character.class", Assert.Single(problems).Rule);
        Assert.Equal(1, weak.Level);
    }

    [Fact]
    public void ClassExperienceKeepsOneClass()
    {
        ModuleSet set = ModuleLoader.Load(Rules.ClassicPath, []);
        Character fighter = Build(set, new CharacterBuildSpec("x", Race: "human", Classes: ["fighter"], Attributes: new Dictionary<string, decimal> { ["str"] = 15, ["dex"] = 12, ["con"] = 12, ["int"] = 12, ["wis"] = 12, ["cha"] = 12 }))!;
        List<ModuleDiagnostic> problems = [];

        Assert.Null(WithDice(dice => CharacterRules.AddExperience(set.Rules!, fighter, 5000, dice, problems, "thief", trained: true)));
        Assert.Equal("character.multiclass", Assert.Single(problems).Rule);
    }

    [Fact]
    public void CharacterFilesRoundTripAndNeedTheirModules()
    {
        using TempModules modules = new();
        ModuleSet set = ModuleLoader.Load(Ascend, []);
        Character made = Build(set, new CharacterBuildSpec("Kara", Race: "folk", Classes: ["warrior"], Attributes: Scores(16, 12, 14, 10), Features: ["iron_will", "improved_initiative"]))!;
        string file = Path.Combine(modules.Root, "kara.json");
        File.WriteAllText(file, CharacterFile.ToJson(made));

        List<ModuleDiagnostic> problems = [];
        Character? read = CharacterFile.Read(file, set, problems);
        Assert.Empty(problems);
        Assert.Equal(CharacterFile.ToJson(made), CharacterFile.ToJson(read!));

        ModuleSet other = ModuleLoader.Load(Rules.ClassicPath, []);
        problems.Clear();
        Assert.Null(CharacterFile.Read(file, other, problems));
        ModuleDiagnostic mismatch = problems.First(problem => problem.JsonPath == "$.modules");
        Assert.Contains("ascend 0.1.0 is not loaded", mismatch.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAddedExtensionsClassBringsItsOwnStartingBalancesAndIsStamped()
    {
        using TempModules modules = new();
        string degrees = Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "degrees");
        modules.Module("blades", "extension", requires: TempModules.Require("degrees", "^0.1.0"));
        string level = """{ "hp": "if self.level == 1 then 8 + self.ancestry_hp else 8", "hp_bonus": "self.stamina_mod" }""";
        string levels = string.Join(", ", Enumerable.Repeat(level, 5));
        modules.Write("blades/classes/duelist.json", $$"""{ "type": "class", "id": "duelist", "name": "Duelist", "levels": [ {{levels}} ], "boosts": [ { "from": ["finesse"] } ], "starting": { "degrees:gold": "20" } }""");
        ModuleSet set = ModuleLoader.Load(degrees, [modules.Root, Path.GetDirectoryName(degrees)!], extensions: ["blades"]);
        Assert.Empty(set.Diagnostics);

        Character duelist = Build(set, new CharacterBuildSpec("Vex", Race: "sylvan", Classes: ["duelist"],
            Attributes: new Dictionary<string, decimal> { ["brawn"] = 12, ["finesse"] = 14, ["stamina"] = 10, ["intellect"] = 12, ["insight"] = 14, ["presence"] = 12 },
            Features: ["duskwood", "scribe", "sylvan_step"]))!;
        Assert.Equal(20, duelist.Balances["gold"]);
        Assert.Equal(["degrees", "blades"], duelist.Modules.Select(module => module.Id));

        // Read back without the extension, the character is refused with the ID to add.
        string file = Path.Combine(modules.Root, "vex.json");
        File.WriteAllText(file, CharacterFile.ToJson(duelist));
        List<ModuleDiagnostic> problems = [];
        Assert.Null(CharacterFile.Read(file, ModuleLoader.Load(degrees, []), problems));
        Assert.Contains(problems, problem => problem.Message.Contains("--extension blades", StringComparison.Ordinal));
    }

    [Fact]
    public void FailingRuleExpressionsNameTheirDefinition()
    {
        using TempModules modules = new();
        string ascend = CopyAscend(modules);
        modules.Write("ascend/classes/adept.json", File.ReadAllText(Path.Combine(Ascend, "classes", "adept.json")).Replace("then 6 else", "then 6 / (self.grit_mod - self.grit_mod) else", StringComparison.Ordinal));
        ModuleSet set = ModuleLoader.Load(ascend, []);
        Assert.Empty(set.Diagnostics);

        ModuleDiagnostic hitPoints = Assert.Single(ProblemDiagnostics(set, new CharacterBuildSpec("x", Race: "folk", Classes: ["adept"], Attributes: Scores(10, 10, 10, 12), Features: ["iron_will"])));
        Assert.Equal(("character.evaluate", "$.levels[0].hp"), (hitPoints.Rule, hitPoints.JsonPath));
        Assert.Contains("Division by zero", hitPoints.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void HugeExperienceIsAProblemNotACrash()
    {
        ModuleSet set = ModuleLoader.Load(Ascend, []);
        Character character = Build(set, new CharacterBuildSpec("x", Race: "folk", Classes: ["warrior"], Attributes: Scores(12, 10, 10, 10), Features: ["iron_will", "improved_initiative"]))!;
        character.Experience = decimal.MaxValue - 1;
        List<ModuleDiagnostic> problems = [];

        Assert.Null(WithDice(dice => CharacterRules.AddExperience(set.Rules!, character, 10, dice, problems)));
        Assert.Equal("character.number", Assert.Single(problems).Rule);
    }

    [Fact]
    public void MalformedCharacterFilesNameTheBadField()
    {
        using TempModules modules = new();
        ModuleSet set = ModuleLoader.Load(Ascend, []);
        string file = Path.Combine(modules.Root, "bad.json");
        File.WriteAllText(file, """
            { "format": 1, "name": 5, "modules": ["ascend"], "race": "folk", "levels": "x", "experience": -5,
              "attributes": { "might": 10, "grace": 10, "grit": 10, "wit": 10 }, "tracks": { "hit_points": { "max": 5, "current": 5 } }, "balances": { "gold": 0 } }
            """);
        List<ModuleDiagnostic> problems = [];

        Assert.Null(CharacterFile.Read(file, set, problems));

        Assert.Contains(problems, problem => problem.JsonPath == "$.modules[0]");
        Assert.Contains(problems, problem => problem.JsonPath == "$.name");
        Assert.All(problems, problem => Assert.Equal("character.file", problem.Rule));
        File.WriteAllText(file, """
            { "format": 1, "name": "x", "modules": [ { "id": "ascend", "version": "0.1.0" } ], "race": "folk", "levels": [ { "class": "warrior", "gain": 5, "features": [ "iron_will", "improved_initiative" ] } ], "experience": -5,
              "attributes": { "might": 10, "grace": 10, "grit": 10, "wit": 10 }, "tracks": { "hit_points": { "max": 5, "current": 5 }, "arcana_1": { "current": 0 } }, "balances": { "gold": 0 } }
            """);
        problems.Clear();
        Assert.Null(CharacterFile.Read(file, set, problems));
        Assert.Equal(["$.experience"], problems.Select(problem => problem.JsonPath));
    }

    private static string CopyAscend(TempModules modules)
    {
        string target = Path.Combine(modules.Root, "ascend");
        foreach (string file in Directory.EnumerateFiles(Ascend, "*", SearchOption.AllDirectories))
        {
            string destination = Path.Combine(target, Path.GetRelativePath(Ascend, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }

        return target;
    }

    private static List<ModuleDiagnostic> ProblemDiagnostics(ModuleSet set, CharacterBuildSpec spec)
    {
        List<ModuleDiagnostic> problems = [];
        Assert.Null(WithDice(dice => CharacterMaker.Build(set.Rules!, Character.StampsOf(set), spec, dice, problems)));
        return problems;
    }

    private static decimal MaxHitPoints(ModuleSet set, Character character)
    {
        return CharacterSheet.Tracks(set.Rules!, character).Single(track => track.Track.Id == "hit_points").Max!.Value;
    }

    private static Dictionary<string, decimal> Scores(decimal might, decimal grace, decimal grit, decimal wit)
    {
        return new Dictionary<string, decimal> { ["might"] = might, ["grace"] = grace, ["grit"] = grit, ["wit"] = wit };
    }

    private static Character? Build(ModuleSet set, CharacterBuildSpec spec)
    {
        List<ModuleDiagnostic> problems = [];
        Character? character = WithDice(dice => CharacterMaker.Build(set.Rules!, Character.StampsOf(set), spec, dice, problems));
        Assert.Empty(problems);
        return character;
    }

    private static T WithDice<T>(Func<DiceRoller, T> work)
    {
        return WithDice(1, work);
    }

    private static T WithDice<T>(ulong seed, Func<DiceRoller, T> work)
    {
        using EngineTestHost host = EngineTestHost.Create();
        return host.Call(engine =>
        {
            ITalesRandom streamRandom = new EngineRandom(engine.Random);
            using ITalesRandomStream stream = streamRandom.CreateScoped(seed, "tests");
            return work(new DiceRoller(streamRandom, stream));
        });
    }

    [Fact]
    public void ACharacterCanHaveAPortraitFromTheModuleSet()
    {
        using TempModules scratch = new();
        string crypt = Path.Combine(Rules.FixturesRoot, "test-crypt");
        (int code, string output) = CampaignTests.Run(scratch, "character", "make", "--module", crypt, "--class", "fighter", "--race", "human", "--name", "Ada",
            "--attributes", "str=16,dex=13,con=15,int=10,wis=9,cha=11", "--portrait", "test-art:fighter_portrait", "--out", "ada.json");
        Assert.True(code == 0, output);
        Assert.Contains("portrait test-art:fighter_portrait", output, StringComparison.Ordinal);
        Assert.Contains("\"portrait\": \"test-art:fighter_portrait\"", File.ReadAllText(Path.Combine(scratch.Root, "ada.json")), StringComparison.Ordinal);

        // Saves carry it with the party.
        File.WriteAllText(Path.Combine(scratch.Root, "look.script"), "look\n");
        Assert.Equal(0, CampaignTests.Run(scratch, "play", "--campaign", crypt, "--party", "ada.json", "--script", "look.script", "--save", "game.json").Code);
        Assert.Contains("test-art:fighter_portrait", File.ReadAllText(Path.Combine(scratch.Root, "game.json")), StringComparison.Ordinal);

        // A portrait is a picture slot: any visual media fits, an animated sheet as well as an image.
        (int sheet, string drawn) = CampaignTests.Run(scratch, "character", "make", "--module", crypt, "--class", "fighter", "--race", "human",
            "--attributes", "str=16,dex=13,con=15,int=10,wis=9,cha=11", "--portrait", "test-art:skeleton");
        Assert.True(sheet == 0, drawn);
        (int refused, string message) = CampaignTests.Run(scratch, "character", "make", "--module", crypt, "--class", "fighter", "--race", "human",
            "--attributes", "str=16,dex=13,con=15,int=10,wis=9,cha=11", "--portrait", "test-art:nowhere");
        Assert.Equal(1, refused);
        Assert.Contains("test-art:nowhere", message, StringComparison.Ordinal);

        string edited = File.ReadAllText(Path.Combine(scratch.Root, "ada.json")).Replace("fighter_portrait", "nowhere", StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(scratch.Root, "ada.json"), edited);
        (int unread, string why) = CampaignTests.Run(scratch, "character", "show", "ada.json", "--module", crypt);
        Assert.Equal(1, unread);
        Assert.Contains("$.portrait", why, StringComparison.Ordinal);
    }
}
