using System.Text;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Focused tests for:
/// - #12242: Full selected class combination exposed to creation.step and creation.finalize.
/// - #12243: Creation hooks setting and propagating character age through creation, files, CLI sheet, and saves.
/// - #12244: Dynamic race/class/ability level limits in class.max_level and advancement.max_level (with imported high-level tolerance).
/// - #12249: Runtime-created item copies with per-copy generated attributes (name, unknown_name, cost, weight, props, spells).
/// </summary>
public sealed class CreationAdvancementAndItemCopyTests
{
    private static readonly ITalesRandom Random = DeterministicRandom.Shared;

    [Fact]
    public void CreationHooks_ExposeFullClassCombination_InOrder_AndBeforeClassChecks()
    {
        using TempModules scratch = new();
        string rulesDir = WriteCreationHooksRuleset(scratch);
        LoadCompiled(scratch, rulesDir);

        // Multiclass request: vanguard,scoundrel — raw attributes are too low for combined minima,
        // and the creation.step("attributes") hook reads q.classes (both IDs in order) to clamp them
        // before CheckClass runs, plus records the exact observed class lists into maps.
        string charPath = Path.Combine(scratch.Root, "probe.json");
        (int code, string output) = CampaignTests.Run(
            scratch,
            "character", "new",
            "--module", rulesDir,
            "--class", "vanguard,scoundrel",
            "--race", "stonekin",
            "--name", "Probe",
            "--attributes", "might=7,agility=7",
            "--trait", "creed=order",
            "--seed", "1",
            "--out", charPath,
            "--json");
        Assert.True(code == 0, output);

        using JsonDocument doc = JsonDocument.Parse(output);
        JsonElement ch = doc.RootElement.GetProperty("character");
        Assert.Equal(11, ch.GetProperty("attributes").GetProperty("might").GetInt32());
        Assert.Equal(10, ch.GetProperty("attributes").GetProperty("agility").GetInt32());
        Assert.Equal(2, ch.GetProperty("maps").GetProperty("seen").GetProperty("attr_class_count").GetInt32());
        Assert.Equal(1, ch.GetProperty("maps").GetProperty("seen").GetProperty("attr_order_vs").GetInt32());
        Assert.Equal(2, ch.GetProperty("maps").GetProperty("seen").GetProperty("class_stage_count").GetInt32());
        Assert.Equal(2, ch.GetProperty("maps").GetProperty("seen").GetProperty("finalize_count").GetInt32());
        Assert.Equal(1, ch.GetProperty("maps").GetProperty("seen").GetProperty("finalize_order_vs").GetInt32());

        // Reversing order (--class scoundrel,vanguard) preserves reversed order in q.classes and class_id.
        string revPath = Path.Combine(scratch.Root, "rev.json");
        (int revCode, string revOutput) = CampaignTests.Run(
            scratch,
            "character", "new",
            "--module", rulesDir,
            "--class", "scoundrel,vanguard",
            "--race", "stonekin",
            "--name", "Rev",
            "--attributes", "might=12,agility=12",
            "--trait", "creed=order",
            "--seed", "1",
            "--out", revPath,
            "--json");
        Assert.True(revCode == 0, revOutput);

        using JsonDocument revDoc = JsonDocument.Parse(revOutput);
        JsonElement revCh = revDoc.RootElement.GetProperty("character");
        Assert.Equal(0, revCh.GetProperty("maps").GetProperty("seen").GetProperty("attr_order_vs").GetInt32());
        Assert.Equal(1, revCh.GetProperty("maps").GetProperty("seen").GetProperty("attr_order_sv").GetInt32());
        Assert.Equal(1, revCh.GetProperty("maps").GetProperty("seen").GetProperty("finalize_order_sv").GetInt32());

        // Combined alignment check in creation.step("attributes") refuses invalid multiclass trait.
        (int refusedCode, string refusedOutput) = CampaignTests.Run(
            scratch,
            "character", "new",
            "--module", rulesDir,
            "--class", "vanguard,scoundrel",
            "--race", "stonekin",
            "--name", "BadCreed",
            "--attributes", "might=12,agility=12",
            "--trait", "creed=chaos",
            "--seed", "1");
        Assert.NotEqual(0, refusedCode);
        Assert.Contains("vanguard/scoundrel cannot take creed chaos", refusedOutput, StringComparison.Ordinal);

        // Single-class request keeps existing class_id and exposes 1-element q.classes.
        (int singleCode, string singleOutput) = CampaignTests.Run(
            scratch,
            "character", "new",
            "--module", rulesDir,
            "--class", "vanguard",
            "--race", "human",
            "--name", "Solo",
            "--attributes", "might=12,agility=10",
            "--trait", "creed=chaos",
            "--seed", "1",
            "--json");
        Assert.True(singleCode == 0, singleOutput);
        using JsonDocument singleDoc = JsonDocument.Parse(singleOutput);
        Assert.Equal(1, singleDoc.RootElement.GetProperty("character").GetProperty("maps").GetProperty("seen").GetProperty("attr_class_count").GetInt32());
        Assert.Equal(1, singleDoc.RootElement.GetProperty("character").GetProperty("maps").GetProperty("seen").GetProperty("finalize_count").GetInt32());
    }

    [Fact]
    public void CreationHooks_ClasslessRequest_ReceivesEmptyClassesArray()
    {
        using TempModules scratch = new();
        string rulesDir = WriteClasslessCreationRuleset(scratch);
        ModuleSet set = LoadCompiled(scratch, rulesDir);

        List<ModuleDiagnostic> problems = [];
        Character? hero = CharacterRules.Create(
            set.Rules!,
            Character.StampsOf(set),
            new CreationRequest("Nomad", null, null, new Dictionary<string, decimal> { ["might"] = 10 }),
            new DiceRoller(Random, 1, "test.nomad"),
            problems);
        Assert.Empty(problems);
        Assert.NotNull(hero);
        Assert.Equal(0m, hero!.Maps["seen"]["step_classes"]);
        Assert.Equal(0m, hero.Maps["seen"]["finalize_classes"]);
        Assert.Equal(1m, hero.Maps["seen"]["class_id_empty"]);
    }

    [Fact]
    public void CreationHooks_Age_PropagatesThroughCreation_File_CliSheet_AndCampaignSave()
    {
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WriteAgeAndCampaignFixture(scratch);
        ModuleSet set = LoadCompiled(scratch, campDir, rulesDir);

        // Create via CLI: step("attributes") sets age = 42, bonus_points.roll reads self.age (>= 40 => +3 bonus points),
        // finalize sees character.age == 42 and finalizes age = 45.
        string charPath = Path.Combine(scratch.Root, "elder.json");
        (int code, string textOut) = CampaignTests.Run(
            scratch,
            "character", "new",
            "--module", rulesDir,
            "--class", "vanguard",
            "--race", "stonekin",
            "--name", "Elder",
            "--attributes", "might=12,agility=10",
            "--bonus", "might=3",
            "--seed", "1",
            "--out", charPath);
        Assert.True(code == 0, textOut);
        Assert.Contains("age 45", textOut, StringComparison.Ordinal);

        // CLI show (JSON) retains age = 45 and age-driven bonus points (might = 12 + 3 = 15).
        (int showCode, string showJson) = CampaignTests.Run(
            scratch,
            "character", "show", charPath,
            "--module", rulesDir,
            "--json");
        Assert.True(showCode == 0, showJson);
        using JsonDocument showDoc = JsonDocument.Parse(showJson);
        JsonElement chJson = showDoc.RootElement.GetProperty("character");
        Assert.Equal(45, chJson.GetProperty("age").GetInt32());
        Assert.Equal(15, chJson.GetProperty("attributes").GetProperty("might").GetInt32());
        Assert.Equal(42, chJson.GetProperty("maps").GetProperty("age_trace").GetProperty("bonus_draft_age").GetInt32());
        Assert.Equal(42, chJson.GetProperty("maps").GetProperty("age_trace").GetProperty("finalize_seen_age").GetInt32());

        // Load character file, start campaign with them, save campaign, reload campaign -> age still 45.
        List<ModuleDiagnostic> problems = [];
        Character? loadedChar = CharacterFile.Read(charPath, set, problems);
        Assert.Empty(problems);
        Assert.NotNull(loadedChar);
        Assert.Equal(45, loadedChar!.Age);

        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(set.Rules!, campaign, [loadedChar], 1);
        CampaignRunner runner = new(set.Rules!, state);
        runner.Begin(Random);
        Assert.Equal(45, runner.State.Party[0].Age);

        string saveJson = SaveFile.ToJson(runner.State, set);
        CampaignState? reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "age.save.json", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(reloaded);
        Assert.Equal(45, reloaded!.Party[0].Age);
        Assert.Equal(45m, new Evaluator(set.Rules!, null).Stat(reloaded.Party[0].ToCreature(), "age_stat").Number);

        // Invalid negative age from creation.finalize is cleanly refused.
        (int badCode, string badOut) = CampaignTests.Run(
            scratch,
            "character", "new",
            "--module", rulesDir,
            "--class", "vanguard",
            "--race", "stonekin",
            "--name", "BadAge",
            "--attributes", "might=12,agility=10",
            "--seed", "1");
        Assert.NotEqual(0, badCode);
        Assert.Contains("age must be a nonnegative whole number", badOut, StringComparison.Ordinal);
    }

    [Fact]
    public void DynamicMaxLevel_StopsAtRaceClassAbilityThreshold_AndImportedAboveLimitRemainsValid()
    {
        using TempModules scratch = new();
        string rulesDir = WriteDynamicLevelLimitRuleset(scratch, putOnAdvancement: false);
        ModuleSet set = LoadCompiled(scratch, rulesDir);
        RuleSet rules = set.Rules!;
        List<ModuleDiagnostic> problems = [];

        // Stonekin Vanguard with might 16 caps at level 3.
        Character dwarf16 = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Bram", "vanguard", "stonekin", new Dictionary<string, decimal> { ["might"] = 16, ["agility"] = 10 }),
            new DiceRoller(Random, 1, "test.bram"),
            problems)!;
        Assert.Empty(problems);
        List<LevelGain> gains16 = CharacterRules.Award(rules, dwarf16, 100_000, new DiceRoller(Random, 2, "test.bram.xp"));
        Assert.Equal(2, gains16.Count); // 1 -> 2 -> 3
        Assert.Equal(3, dwarf16.Level);
        Assert.Null(dwarf16.ClassProgress(rules)[0].Next);

        // Stonekin Vanguard with might 17 caps at level 4.
        Character dwarf17 = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Torn", "vanguard", "stonekin", new Dictionary<string, decimal> { ["might"] = 17, ["agility"] = 10 }),
            new DiceRoller(Random, 1, "test.torn"),
            problems)!;
        Assert.Empty(problems);
        List<LevelGain> gains17 = CharacterRules.Award(rules, dwarf17, 100_000, new DiceRoller(Random, 2, "test.torn.xp"));
        Assert.Equal(3, gains17.Count); // 1 -> 2 -> 3 -> 4
        Assert.Equal(4, dwarf17.Level);

        // Control: Human Vanguard with might 16 advances all the way to level 6 (full table).
        Character human16 = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Alden", "vanguard", "human", new Dictionary<string, decimal> { ["might"] = 16, ["agility"] = 10 }),
            new DiceRoller(Random, 1, "test.alden"),
            problems)!;
        Assert.Empty(problems);
        List<LevelGain> gainsHuman = CharacterRules.Award(rules, human16, 100_000, new DiceRoller(Random, 2, "test.alden.xp"));
        Assert.Equal(5, gainsHuman.Count); // 1 -> 6
        Assert.Equal(6, human16.Level);

        // Multiclass Stonekin Vanguard/Scoundrel (might 16): Vanguard stops at 3, Scoundrel continues to 6.
        Character multi = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Keld", "vanguard", "stonekin", new Dictionary<string, decimal> { ["might"] = 16, ["agility"] = 12 }, AlsoClasses: ["scoundrel"]),
            new DiceRoller(Random, 1, "test.keld"),
            problems)!;
        Assert.Empty(problems);
        CharacterRules.Award(rules, multi, 200_000, new DiceRoller(Random, 2, "test.keld.xp"));
        Dictionary<Definition, int> multiLevels = multi.ClassLevels();
        Assert.Equal(3, multiLevels[rules.Find(DefinitionTypes.Class, "rules:vanguard", out _)!]);
        Assert.Equal(6, multiLevels[rules.Find(DefinitionTypes.Class, "rules:scoundrel", out _)!]);

        // Imported/saved character ALREADY above the dynamic race/ability cap (Stonekin Vanguard L6 with might 16)
        // must load cleanly as valid and simply stop advancing further!
        string overCapPath = Path.Combine(scratch.Root, "imported-overcap.json");
        string overCapJson = CharacterFile.ToJson(human16).Replace("\"race\": \"rules:human\"", "\"race\": \"rules:stonekin\"", StringComparison.Ordinal);
        File.WriteAllText(overCapPath, overCapJson);
        Character? imported = CharacterFile.Read(overCapPath, set, problems);
        Assert.Empty(problems);
        Assert.NotNull(imported);
        Assert.Equal(6, imported!.Level);
        Assert.Null(imported.ClassProgress(rules)[0].Next);
        List<LevelGain> extraGains = CharacterRules.Award(rules, imported, 50_000, new DiceRoller(Random, 3, "test.overcap.xp"));
        Assert.Empty(extraGains);
        Assert.Equal(6, imported.Level);
    }

    [Fact]
    public void DynamicMaxLevel_OnAdvancement_ReadsClassIdRaceAndStats_AndForbidsDice()
    {
        using TempModules scratch = new();
        string rulesDir = WriteDynamicLevelLimitRuleset(scratch, putOnAdvancement: true);
        ModuleSet set = LoadCompiled(scratch, rulesDir);
        RuleSet rules = set.Rules!;
        List<ModuleDiagnostic> problems = [];

        Character dwarf = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Dori", "vanguard", "stonekin", new Dictionary<string, decimal> { ["might"] = 16, ["agility"] = 12 }, AlsoClasses: ["scoundrel"]),
            new DiceRoller(Random, 1, "test.dori"),
            problems)!;
        Assert.Empty(problems);
        CharacterRules.Award(rules, dwarf, 200_000, new DiceRoller(Random, 2, "test.dori.xp"));
        Dictionary<Definition, int> levels = dwarf.ClassLevels();
        Assert.Equal(3, levels[rules.Find(DefinitionTypes.Class, "rules:vanguard", out _)!]);
        Assert.Equal(5, levels[rules.Find(DefinitionTypes.Class, "rules:scoundrel", out _)!]);

        // Dice in max_level expression must be rejected at load time.
        using TempModules badScratch = new();
        string badDir = WriteDynamicLevelLimitRuleset(badScratch, putOnAdvancement: true, badDiceCap: true);
        ModuleSet badSet = ModuleLoader.Load(badDir, [badScratch.Root]);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "advancement.max-level" && d.Message.Contains("must not roll dice", StringComparison.Ordinal));
    }

    [Fact]
    public void PerCopyItemAttributes_WorkAcrossScriptsExpressionsModifiersShopsAndSaves()
    {
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WritePerCopyItemsFixture(scratch);
        ModuleSet set = LoadCompiled(scratch, campDir, rulesDir);
        RuleSet rules = set.Rules!;

        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 1));
        runner.Begin(Random);

        // Script command mints two distinct copies of ONE static gem definition and one magical blade copy.
        List<PlayFact> minted = runner.Execute("mint-loot", Random);
        Assert.DoesNotContain(minted, f => f is RefusedFact);

        Character hero = runner.State.Party[0];
        Pack pack = runner.Packs.PackOf(runner.State, hero);
        ItemCopy[] copies = pack.Copies.ToArray();
        Assert.Equal(3, copies.Length);

        // Copy 0: Star Ruby (unidentified initially as "Red Gem", cost 800, weight 0.5, props).
        ItemCopy ruby = copies[0];
        Assert.Equal("Red Gem", ruby.DisplayName);
        Assert.False(ruby.Identified);
        Assert.Equal(800m, ruby.UnitCost);
        Assert.Equal(0.5m, ruby.UnitWeight);
        Assert.Equal(0.5m, ruby.TotalWeight);
        Assert.Equal(Value.Of(14m), ruby.Props["word_1"]);
        Assert.Equal(Value.Of("flawless"), ruby.Props["grade"]);
        Assert.Equal(Value.Of(false), ruby.Props["appraised"]);

        // Copy 1: Pale Agate (identified, cost 25, weight 2) — same item definition, distinct copy!
        ItemCopy agate = copies[1];
        Assert.Equal("Pale Agate", agate.DisplayName);
        Assert.True(agate.Identified);
        Assert.Equal(25m, agate.UnitCost);
        Assert.Equal(2m, agate.UnitWeight);
        Assert.NotEqual(ruby, agate);
        Assert.False(ItemProperties.CanMerge(ruby, agate));

        // Copy 2: Frost Blade +2 (unidentified "Cold Blade", cost 2500, weight 3, props, spells: ["rules:spark"]).
        ItemCopy blade = copies[2];
        Assert.Equal("Cold Blade", blade.DisplayName);
        Assert.Equal(2500m, blade.UnitCost);
        Assert.Equal(3m, blade.UnitWeight);
        Assert.Equal(["rules:spark"], blade.InscribedSpells);

        // Script inspection reads back custom_name, unknown_name, cost, weight, props, inscribed_spells.
        List<PlayFact> inspected = runner.Execute("inspect-loot", Random);
        Assert.Contains(inspected, f => f.Describe().Contains("ruby=Red Gem|Star Ruby|800|0.5|14|flawless", StringComparison.Ordinal));
        Assert.Contains(inspected, f => f.Describe().Contains("agate=Pale Agate|25|2|3", StringComparison.Ordinal));
        Assert.Contains(inspected, f => f.Describe().Contains("blade=Cold Blade|Frost Blade +2|2500|3|2|frost|rules:spark", StringComparison.Ordinal));

        // Equip Frost Blade +2 -> expressions read item.prop.plus (+2 attack), item.prop.save_bonus (+1 save),
        // item.prop_text.element, item.prop_flag.glowing, item.cost, and item.weight (3, not base 4).
        List<PlayFact> equipped = runner.Execute("equip 1 3", Random);
        Assert.DoesNotContain(equipped, f => f is RefusedFact);
        Evaluator evaluator = new(rules, null);
        Creature liveHero = hero.ToCreature();
        Assert.Equal(2m, evaluator.Stat(liveHero, "attack").Number);
        Assert.Equal(1m, evaluator.Stat(liveHero, "save_bonus").Number);
        Assert.Equal(1m, evaluator.Stat(liveHero, "frost_equipped").Number);
        Assert.Equal(3m, liveHero.EquippedWeight);

        // Identify all items -> Red Gem reveals "Star Ruby", Cold Blade reveals "Frost Blade +2" (R12249-3).
        List<PlayFact> revealedFacts = runner.Execute("reveal-all", Random);
        string revealedText = string.Join("\n", revealedFacts.Select(f => f.Describe()));
        Assert.Contains("identifies Red Gem as Star Ruby.", revealedText, StringComparison.Ordinal);
        Assert.Contains("identifies Cold Blade as Frost Blade +2.", revealedText, StringComparison.Ordinal);
        Assert.Equal("Star Ruby", pack.Copies.ElementAt(0).DisplayName);
        Assert.Equal("Frost Blade +2", hero.Equipment.CopyAt(0).DisplayName);

        // Appraise/update ruby via silent enchant_item -> updates cost to 1200, name to "Appraised Star Ruby", sets appraised=true, deletes word_2.
        List<PlayFact> appraised = runner.Execute("appraise-ruby", Random);
        Assert.DoesNotContain(appraised, f => f is TextFact t && t.Describe().Contains("is enchanted", StringComparison.Ordinal));
        ItemCopy appraisedRuby = pack.Copies.ElementAt(0);
        Assert.Equal("Appraised Star Ruby", appraisedRuby.DisplayName);
        Assert.Equal(1200m, appraisedRuby.UnitCost);
        Assert.Equal(Value.Of(true), appraisedRuby.Props["appraised"]);
        Assert.False(appraisedRuby.Props.ContainsKey("word_2"));

        // Shop sell prices respect per-copy UnitCost (1200 * 0.5 = 600 vs 25 * 0.5 = 12.5) and custom display names!
        runner.Execute("open-shop", Random);
        List<PlayFact> statusFacts = runner.Execute("status", Random);
        string statusText = string.Join("\n", statusFacts.Select(f => f.Describe()));
        Assert.Contains("Appraised Star Ruby", statusText, StringComparison.Ordinal);
        Assert.Contains("600", statusText, StringComparison.Ordinal);
        Assert.Contains("Pale Agate", statusText, StringComparison.Ordinal);
        runner.Execute("leave", Random);

        // Campaign save/load round-trip preserves ALL per-copy fields, props, spells, and modified stats.
        string saved = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState? loadedState = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "loot.save.json", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(loadedState);

        Character reloadedHero = loadedState!.Party[0];
        ItemCopy reloadedRuby = runner.Packs.PackOf(loadedState, reloadedHero).Copies.ElementAt(0);
        ItemCopy reloadedAgate = runner.Packs.PackOf(loadedState, reloadedHero).Copies.ElementAt(1);
        ItemCopy reloadedBlade = reloadedHero.Equipment.CopyAt(0);

        Assert.Equal("Appraised Star Ruby", reloadedRuby.DisplayName);
        Assert.Equal(1200m, reloadedRuby.UnitCost);
        Assert.Equal(0.5m, reloadedRuby.UnitWeight);
        Assert.Equal(Value.Of(14m), reloadedRuby.Props["word_1"]);
        Assert.Equal(Value.Of(true), reloadedRuby.Props["appraised"]);
        Assert.False(reloadedRuby.Props.ContainsKey("word_2"));

        Assert.Equal("Pale Agate", reloadedAgate.DisplayName);
        Assert.Equal(25m, reloadedAgate.UnitCost);

        Assert.Equal("Frost Blade +2", reloadedBlade.DisplayName);
        Assert.Equal(2500m, reloadedBlade.UnitCost);
        Assert.Equal(3m, reloadedBlade.UnitWeight);
        Assert.Equal(["rules:spark"], reloadedBlade.InscribedSpells);
        Assert.Equal(2m, evaluator.Stat(reloadedHero.ToCreature(), "attack").Number);

        // Plain copy with no overrides still serializes as bare ID string in CharacterFile.
        Definition gemDef = rules.Find(DefinitionTypes.Item, "rules:gem", out _)!;
        Assert.True(ItemCopy.Default(gemDef).IsDefault);
        Assert.False(reloadedRuby.IsDefault);
    }

    [Fact]
    public void Lifepath_CreationFinalizeAgeOverride_RoundTripsInCharacterNewAndShow()
    {
        // R12243-1: A one-term lifepath character whose creation.finalize returns { age: q.character.age + 1 }
        // must remain readable through ReadMode.Made (tales character show & CharacterFile.Read) while preserving career_terms.
        using TempModules scratch = new();
        string fixtureDir = Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "lifepath");
        string rulesDir = Path.Combine(scratch.Root, "lifepath-hooked");
        Directory.CreateDirectory(rulesDir);
        foreach (string file in Directory.EnumerateFiles(fixtureDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(fixtureDir, file);
            string dest = Path.Combine(rulesDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest);
        }

        string manifestPath = Path.Combine(rulesDir, "module.json");
        string manifestText = File.ReadAllText(manifestPath);
        int lastBrace = manifestText.LastIndexOf('}');
        File.WriteAllText(manifestPath, manifestText[..lastBrace].TrimEnd() + ",\n  \"scripts\": { \"files\": [\"scripts/age_after_service.ts\"] }\n}\n");
        Directory.CreateDirectory(Path.Combine(rulesDir, "scripts"));
        File.WriteAllText(Path.Combine(rulesDir, "scripts", "age_after_service.ts"), """
            hook("creation.finalize", (q) => ({ age: q.character.age + 1 }));
            """);

        ModuleSet set = LoadCompiled(scratch, rulesDir);
        string charPath = Path.Combine(scratch.Root, "vet.json");
        (int newCode, string newOut) = CampaignTests.Run(
            scratch,
            "character", "new",
            "--module", rulesDir,
            "--name", "Vet",
            "--lifepath", "careers",
            "--career", "maker",
            "--terms", "1",
            "--skill-table", "professional,professional",
            "--benefit", "cash",
            "--seed", "2",
            "--out", charPath,
            "--json");
        Assert.True(newCode == 0, newOut);

        (int showCode, string showOut) = CampaignTests.Run(
            scratch,
            "character", "show", charPath,
            "--module", rulesDir,
            "--json");
        Assert.True(showCode == 0, showOut);

        using JsonDocument doc = JsonDocument.Parse(showOut);
        JsonElement ch = doc.RootElement.GetProperty("character");
        int lastTermAge = ch.GetProperty("career_terms")[0].GetProperty("age_after").GetInt32();
        Assert.Equal(lastTermAge + 1, ch.GetProperty("age").GetInt32());

        List<ModuleDiagnostic> problems = [];
        Character? loaded = CharacterFile.Read(charPath, set, problems);
        Assert.Empty(problems);
        Assert.NotNull(loaded);
        Assert.Equal(lastTermAge + 1, loaded!.Age);
        Assert.Single(loaded.CareerTerms);
        Assert.Equal(lastTermAge, loaded.CareerTerms[0].AgeAfter);
    }

    [Fact]
    public void MaxLevelSchemaExamples_UseParseableIfThenElseSyntax()
    {
        // R12244-1: Both class.max_level and advancement.max_level schema examples must parse under Tales expression grammar.
        string classDesc = DefinitionTypes.Class.Fields.Single(f => f.Name == "max_level").Description;
        string advDesc = DefinitionTypes.Advancement.Fields.Single(f => f.Name == "max_level").Description;
        Assert.DoesNotContain("?", classDesc, StringComparison.Ordinal);
        Assert.DoesNotContain("?", advDesc, StringComparison.Ordinal);

        string classExample = ExtractExampleExpression(classDesc);
        string advExample = ExtractExampleExpression(advDesc);
        Assert.NotNull(Parser.Parse(classExample));
        Assert.NotNull(Parser.Parse(advExample));
    }

    [Fact]
    public void CharacterXp_DynamicAdvancementCap_EvaluatesAgainstChosenClassInBothDirections()
    {
        // R12244-2: With experience "character" and advancement.max_level = "if class.id == 'vanguard' then 3 else 10":
        // - At total level 3 (latest mage), choosing vanguard must NOT bypass the level-3 cap.
        // - At total level 3 (latest vanguard), choosing mage MUST remain eligible and reach level 4.
        using TempModules scratch = new();
        string rulesDir = WriteModule(
            scratch,
            "rules",
            """
            {
              "format": 1,
              "id": "rules",
              "title": "Char XP Cap Rules",
              "version": "1.0.0",
              "kind": "ruleset",
              "requires": [],
              "provenance": "Test fixture."
            }
            """,
            ("stats.json", """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 3, "max": 18 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "start": "self.max_hp", "min": 0 },
              { "type": "currency", "id": "gold", "name": "Gold" }
            ]
            """),
            ("rules.json", """
            [
              {
                "type": "advancement", "id": "adv", "name": "By Character",
                "experience": "character",
                "levels": [0, 100, 200, 300, 400, 500],
                "max_level": "if class.id == 'vanguard' then 3 else 10"
              },
              { "type": "race", "id": "human", "name": "Human" },
              {
                "type": "class", "id": "vanguard", "name": "Vanguard",
                "levels": [{ "hp": "10" }, { "hp": "5" }, { "hp": "5" }, { "hp": "5" }, { "hp": "5" }, { "hp": "5" }]
              },
              {
                "type": "class", "id": "mage", "name": "Mage",
                "levels": [{ "hp": "6" }, { "hp": "4" }, { "hp": "4" }, { "hp": "4" }, { "hp": "4" }, { "hp": "4" }]
              },
              { "type": "character-creation", "id": "std", "name": "Standard", "method": "roll", "attributes": ["might"], "attribute_roll": "3d6" }
            ]
            """));

        ModuleSet set = LoadCompiled(scratch, rulesDir);
        RuleSet rules = set.Rules!;
        List<ModuleDiagnostic> problems = [];

        // Direction 1: Latest class is mage at total level 3 -> choosing vanguard must stop at level 3 (no bypass to 4).
        Character mage3 = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Lyra", "mage", "human", new Dictionary<string, decimal> { ["might"] = 12 }),
            new DiceRoller(Random, 1, "test.lyra"),
            problems)!;
        Assert.Empty(problems);
        CharacterRules.AddExperience(rules, mage3, 200, new DiceRoller(Random, 2, "test.lyra.xp"), problems, nextClass: "mage");
        Assert.Equal(3, mage3.Level);

        List<LevelGain>? blockedVanguard = CharacterRules.AddExperience(rules, mage3, 1000, new DiceRoller(Random, 3, "test.lyra.van"), problems, nextClass: "vanguard");
        Assert.Empty(problems);
        Assert.NotNull(blockedVanguard);
        Assert.Empty(blockedVanguard!);
        Assert.Equal(3, mage3.Level);

        // Direction 2: Latest class is vanguard at total level 3 -> choosing mage MUST reach level 4!
        Character van3 = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Garr", "vanguard", "human", new Dictionary<string, decimal> { ["might"] = 12 }),
            new DiceRoller(Random, 1, "test.garr"),
            problems)!;
        Assert.Empty(problems);
        CharacterRules.AddExperience(rules, van3, 200, new DiceRoller(Random, 2, "test.garr.xp"), problems, nextClass: "vanguard");
        Assert.Equal(3, van3.Level);

        List<LevelGain>? legalMage = CharacterRules.AddExperience(rules, van3, 100, new DiceRoller(Random, 3, "test.garr.mage"), problems, nextClass: "mage");
        Assert.Empty(problems);
        Assert.NotNull(legalMage);
        Assert.Single(legalMage!);
        Assert.Equal(4, van3.Level);
        Assert.Equal("mage", van3.LatestClass!.Id);
    }

    [Fact]
    public void NpcLevelPlan_CappedLatestClass_TakesLegalPlannedClassLevel_WhileCappedPlanStaysBlocked()
    {
        // R12244-4: Under character XP with advancement.max_level = "if class.id == 'vanguard' then 3 else 10":
        // An NPC at level 3 vanguard with progression.plan choosing mage at level 4 must reach mage level 1 (total level 4)
        // via both LevelPlan.Take (300 XP) and LevelPlan.Give (granted level), while an NPC planning vanguard at level 4 stays blocked.
        using TempModules scratch = new();
        WriteArtModule(scratch);
        string rulesDir = WriteModule(
            scratch,
            "rules",
            """
            {
              "format": 1,
              "id": "rules",
              "title": "Char XP Plan Rules",
              "version": "1.0.0",
              "kind": "ruleset",
              "requires": [],
              "provenance": "Test fixture."
            }
            """,
            ("stats.json", """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 3, "max": 18 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "start": "self.max_hp", "min": 0 },
              { "type": "currency", "id": "gold", "name": "Gold" }
            ]
            """),
            ("rules.json", """
            [
              {
                "type": "advancement", "id": "adv", "name": "By Character",
                "experience": "character",
                "levels": [0, 100, 200, 300, 400, 500],
                "max_level": "if class.id == 'vanguard' then 3 else 10"
              },
              { "type": "race", "id": "human", "name": "Human" },
              {
                "type": "class", "id": "vanguard", "name": "Vanguard",
                "levels": [{ "hp": "10" }, { "hp": "5" }, { "hp": "5" }, { "hp": "5" }, { "hp": "5" }, { "hp": "5" }]
              },
              {
                "type": "class", "id": "mage", "name": "Mage",
                "levels": [{ "hp": "6" }, { "hp": "4" }, { "hp": "4" }, { "hp": "4" }, { "hp": "4" }, { "hp": "4" }]
              },
              { "type": "character-creation", "id": "std", "name": "Standard", "method": "roll", "attributes": ["might"], "attribute_roll": "3d6" }
            ]
            """));

        string campDir = WriteModule(
            scratch,
            "camp",
            """
            {
              "format": 1,
              "id": "camp",
              "title": "NPC Plan Camp",
              "version": "1.0.0",
              "kind": "campaign",
              "requires": [{ "id": "rules", "version": "^1.0.0" }, { "id": "art", "version": "^1.0.0" }],
              "provenance": "Test fixture.",
              "scripts": { "files": ["scripts/plan.ts"] }
            }
            """,
            ("camp.json", """
            [
              {
                "type": "character", "id": "hero", "name": "Hero",
                "race": "rules:human",
                "stats": { "might": "12" },
                "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
                "progression": { "levels": [{ "class": "rules:vanguard", "gain": 10 }] }
              },
              {
                "type": "event", "id": "award_xp", "kind": "experience",
                "amount": "300", "each": true,
                "to": ["camp.hall.npc_mage_xp", "camp.hall.npc_van_blocked"]
              },
              {
                "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+", "|  |", "+--+"],
                "characters": [
                  {
                    "id": "npc_mage_xp", "name": "Switch Guard",
                    "race": "rules:human",
                    "position": { "at": [0, 0] },
                    "stats": { "might": "12" },
                    "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                    "progression": {
                      "levels": [
                        { "class": "rules:vanguard", "gain": 10 },
                        { "class": "rules:vanguard", "gain": 5 },
                        { "class": "rules:vanguard", "gain": 5 }
                      ],
                      "plan": [{ "level": 4, "class": "rules:mage" }]
                    }
                  },
                  {
                    "id": "npc_mage_grant", "name": "Granted Guard",
                    "race": "rules:human",
                    "position": { "at": [0, 0] },
                    "stats": { "might": "12" },
                    "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                    "progression": {
                      "levels": [
                        { "class": "rules:vanguard", "gain": 10 },
                        { "class": "rules:vanguard", "gain": 5 },
                        { "class": "rules:vanguard", "gain": 5 }
                      ],
                      "plan": [{ "level": 4, "class": "rules:mage" }]
                    }
                  },
                  {
                    "id": "npc_van_blocked", "name": "Capped Guard",
                    "race": "rules:human",
                    "position": { "at": [0, 0] },
                    "stats": { "might": "12" },
                    "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                    "progression": {
                      "levels": [
                        { "class": "rules:vanguard", "gain": 10 },
                        { "class": "rules:vanguard", "gain": 5 },
                        { "class": "rules:vanguard", "gain": 5 }
                      ],
                      "plan": [{ "level": 4, "class": "rules:vanguard" }]
                    }
                  }
                ],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign", "id": "main", "name": "NPC Plan Camp",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """),
            ("scripts/plan.ts", """
            command("award-npcs", () => { op({ op: "run_event", event: "camp:award_xp" }); });
            command("grant-npcs", () => {
              op({ op: "apply", creature: "camp.hall.npc_mage_grant", do: { op: "alter_level", amount: "1" } });
              op({ op: "apply", creature: "camp.hall.npc_van_blocked", do: { op: "alter_level", amount: "1" } });
            });
            """));

        ModuleSet set = LoadCompiled(scratch, campDir, rulesDir);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 1));
        runner.Begin(Random);

        Definition mageClass = rules.Find(DefinitionTypes.Class, "rules:mage", out _)!;
        Character switcherXp = runner.State.Characters.AllCharacters.Find("camp.hall.npc_mage_xp")!;
        Character switcherGrant = runner.State.Characters.AllCharacters.Find("camp.hall.npc_mage_grant")!;
        Character capped = runner.State.Characters.AllCharacters.Find("camp.hall.npc_van_blocked")!;
        Assert.Equal(3, switcherXp.Level);
        Assert.Equal(3, switcherGrant.Level);
        Assert.Equal(3, capped.Level);

        // 1. Experience award (Advancement.Earn -> LevelPlan.Take): switcher reaches mage level 1 (total level 4), capped vanguard stays at 3.
        runner.Execute("award-npcs", Random);
        Assert.Equal(4, switcherXp.Level);
        Assert.Equal(1, switcherXp.ClassLevels().GetValueOrDefault(mageClass));
        Assert.Equal(3, capped.Level);

        // 2. alter_level grant (Advancement.GiveLevels -> LevelPlan.Give -> ReachNext): switcher reaches mage level 1 (total level 4), capped stays at 3.
        runner.Execute("grant-npcs", Random);
        Assert.Equal(4, switcherGrant.Level);
        Assert.Equal(1, switcherGrant.ClassLevels().GetValueOrDefault(mageClass));
        Assert.Equal(3, capped.Level);
    }

    [Fact]
    public void CharacterXp_XpFormula_PreservesLatestClassThreshold_WhenChoosingClassBeyondTable()
    {
        // R12244-5: Choosing a different class must NOT alter xp_formula evaluation scope when taking a level past the XP table.
        using TempModules scratch = new();
        string rulesDir = WriteModule(
            scratch,
            "rules",
            """
            {
              "format": 1,
              "id": "rules",
              "title": "Char XP Formula Rules",
              "version": "1.0.0",
              "kind": "ruleset",
              "requires": [],
              "provenance": "Test fixture."
            }
            """,
            ("stats.json", """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 3, "max": 18 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "start": "self.max_hp", "min": 0 },
              { "type": "currency", "id": "gold", "name": "Gold" }
            ]
            """),
            ("rules.json", """
            [
              {
                "type": "advancement", "id": "adv", "name": "By Character Formula",
                "experience": "character",
                "levels": [0, 100, 200],
                "max_level": 10,
                "xp_formula": "if class.id == 'mage' then class.level * 200 else class.level * 100"
              },
              { "type": "race", "id": "human", "name": "Human" },
              {
                "type": "class", "id": "vanguard", "name": "Vanguard",
                "levels": [{ "hp": "10" }, { "hp": "5" }, { "hp": "5" }]
              },
              {
                "type": "class", "id": "mage", "name": "Mage",
                "levels": [{ "hp": "6" }, { "hp": "4" }, { "hp": "4" }]
              },
              { "type": "character-creation", "id": "std", "name": "Standard", "method": "roll", "attributes": ["might"], "attribute_roll": "3d6" }
            ]
            """));

        ModuleSet set = LoadCompiled(scratch, rulesDir);
        RuleSet rules = set.Rules!;
        List<ModuleDiagnostic> problems = [];

        Character van3 = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Corin", "vanguard", "human", new Dictionary<string, decimal> { ["might"] = 12 }),
            new DiceRoller(Random, 1, "test.corin"),
            problems)!;
        Assert.Empty(problems);
        CharacterRules.AddExperience(rules, van3, 200, new DiceRoller(Random, 2, "test.corin.l3"), problems, nextClass: "vanguard");
        Assert.Equal(3, van3.Level);

        Definition mageDef = rules.Find(DefinitionTypes.Class, "rules:mage", out _)!;
        Assert.Equal(400m, van3.NextLevelExperience(rules));
        Assert.Equal(400m, van3.NextLevelExperience(rules, mageDef));

        // 400 total XP (200 existing + 200 added) qualifies for level 4 as mage (threshold 400, not 800!).
        List<LevelGain>? gains = CharacterRules.AddExperience(rules, van3, 200, new DiceRoller(Random, 3, "test.corin.l4"), problems, nextClass: "mage");
        Assert.Empty(problems);
        Assert.NotNull(gains);
        Assert.Single(gains!);
        Assert.Equal(4, van3.Level);
        Assert.Equal("mage", van3.LatestClass!.Id);
    }

    [Fact]
    public void ImportTrimming_AboveDynamicLevelCap_PreservesLevelThresholdXp_WhileBlockingFurtherAdvancement()
    {
        // R12244-3: Trimming an imported L6 character to policy max_level 5 (above dynamic cap 3)
        // must keep level 5's threshold XP (400) rather than resetting XP to 0, for both class-XP and split-XP.
        using TempModules scratch = new();
        string rulesDir = WriteDynamicLevelLimitRuleset(scratch, putOnAdvancement: false);
        ModuleSet set = LoadCompiled(scratch, rulesDir);
        RuleSet rules = set.Rules!;
        List<ModuleDiagnostic> problems = [];

        Character human6 = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Alden", "vanguard", "human", new Dictionary<string, decimal> { ["might"] = 16, ["agility"] = 10 }),
            new DiceRoller(Random, 1, "test.alden"),
            problems)!;
        Assert.Empty(problems);
        CharacterRules.Award(rules, human6, 100_000, new DiceRoller(Random, 2, "test.alden.xp"));
        Assert.Equal(6, human6.Level);

        // Turn Alden into a stonekin L6 Vanguard (dynamic cap 3) and import with policy AllowHigherLevel + MaxLevel 5.
        string overCapJson = CharacterFile.ToJson(human6).Replace("\"race\": \"rules:human\"", "\"race\": \"rules:stonekin\"", StringComparison.Ordinal);
        using JsonDocument doc = JsonDocument.Parse(overCapJson);
        CharacterImportResult imported = CharacterImport.Import(
            doc.RootElement,
            "stonekin-l6.json",
            set,
            policy: new CharacterImportPolicy(AllowHigherLevel: true, MaxLevel: 5));
        Assert.Empty(imported.Problems);
        Assert.NotNull(imported.Character);
        Assert.Equal(5, imported.Character!.Level);
        Definition vanguardDef = rules.Find(DefinitionTypes.Class, "rules:vanguard", out _)!;
        Assert.Equal(400m, imported.Character.ClassExperience[vanguardDef]);

        // Further leveling remains blocked by the dynamic cap (3).
        List<LevelGain> further = CharacterRules.Award(rules, imported.Character, 50_000, new DiceRoller(Random, 3, "test.imp.xp"));
        Assert.Empty(further);
        Assert.Equal(5, imported.Character.Level);
    }

    [Fact]
    public void PerCopyItems_Regressions_RecursiveDisplayName_FloorDrops_CopyItem_AndShopBuybackAndLimits()
    {
        // R12249-1: item.display_name referencing item.display_name is rejected at load time (and never recurses).
        using TempModules badScratch = new();
        string badDir = WriteModule(
            badScratch,
            "bad",
            """
            {
              "format": 1,
              "id": "bad",
              "title": "Bad Display Name",
              "version": "1.0.0",
              "kind": "ruleset",
              "requires": [],
              "provenance": "Test fixture."
            }
            """,
            ("items.json", """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "item", "id": "loop_gem", "name": "Loop Gem", "display_name": "item.display_name", "kind": "treasure", "cost": 10, "currency": "gold", "weight": 1 }
            ]
            """));
        ModuleSet badSet = ModuleLoader.Load(badDir, [badScratch.Root]);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "item.display-name");

        // R12249-2, R12249-3 (shop identify), R12249-4 (sell/buyback/limit/zero-cost), R12249-5 (copy_item).
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WritePerCopyShopAndWorldFixture(scratch);
        ModuleSet set = LoadCompiled(scratch, campDir, rulesDir);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 1));
        runner.Begin(Random);

        Character hero = runner.State.Party[0];
        Pack pack = runner.Packs.PackOf(runner.State, hero);

        // Mint two distinct identified gems (Ruby 800, Agate 25), one unidentified sapphire (Secret Sapphire 800), and one zero-base-cost valuable relic (800).
        runner.Execute("mint-variants", Random);
        Assert.Equal(4, pack.Copies.Count());

        // R12249-5: copy_item preserves ALL generated attributes (including custom_name, custom_unknown_name, identified=false, cost, weight, props, spells) with a fresh Identity.
        List<PlayFact> clonedFacts = runner.Execute("cast 1 clone_item at sapphire", Random);
        Assert.DoesNotContain(clonedFacts, f => f is RefusedFact);
        Assert.Equal(5, pack.Copies.Count());
        ItemCopy origSapphire = pack.Copies.ElementAt(2);
        ItemCopy clonedSapphire = pack.Copies.ElementAt(4);
        Assert.Equal("Blue Stone", clonedSapphire.DisplayName);
        Assert.False(clonedSapphire.Identified);
        Assert.Equal("Secret Sapphire", clonedSapphire.CustomName);
        Assert.Equal("Blue Stone", clonedSapphire.CustomUnknownName);
        Assert.Equal(800m, clonedSapphire.UnitCost);
        Assert.Equal(0.5m, clonedSapphire.UnitWeight);
        Assert.Equal(Value.Of(77m), clonedSapphire.Props["seed"]);
        Assert.Equal(["rules:spark"], clonedSapphire.InscribedSpells);
        Assert.Equal(origSapphire, clonedSapphire);
        Assert.False(ReferenceEquals(origSapphire, clonedSapphire));

        // R12249-6: copy_item on a container with contents preserves generated fields & fresh identity while leaving the cloned container empty (does NOT duplicate contained treasures).
        Definition satchelDef = rules.Find(DefinitionTypes.Item, "rules:satchel", out _)!;
        Definition gemDef = rules.Find(DefinitionTypes.Item, "rules:gem", out _)!;
        ItemCopy housedTreasure = ItemCopy.Default(gemDef);
        ItemCopy customSatchel = new(
            satchelDef,
            contents: [housedTreasure],
            customName: "Gilded Satchel",
            customCost: 150m,
            customWeight: 0.5m,
            props: new Dictionary<string, Value>(StringComparer.Ordinal) { ["tag"] = Value.Of(42m) });
        runner.Packs.Stow(runner.State, customSatchel);
        int gemsBeforeBagClone = pack.Copies.Count(c => c.Item.Id == "gem") + pack.Copies.SelectMany(c => c.Contents).Count(c => c is { Item.Id: "gem" });

        List<PlayFact> bagCloneFacts = runner.Execute("cast 1 clone_item at satchel", Random);
        Assert.DoesNotContain(bagCloneFacts, f => f is RefusedFact);
        ItemCopy[] satchels = [.. pack.Copies.Where(c => c.Item.Id == "satchel")];
        Assert.Equal(2, satchels.Length);
        ItemCopy origBag = satchels[0];
        ItemCopy clonedBag = satchels[1];
        Assert.Equal("Gilded Satchel", clonedBag.DisplayName);
        Assert.Equal(150m, clonedBag.UnitCost);
        Assert.Equal(0.5m, clonedBag.UnitWeight);
        Assert.Equal(Value.Of(42m), clonedBag.Props["tag"]);
        Assert.False(ReferenceEquals(origBag, clonedBag));
        Assert.Single(origBag.Contents, c => c is { Item.Id: "gem" });
        Assert.DoesNotContain(clonedBag.Contents, c => c is not null);
        int gemsAfterBagClone = pack.Copies.Count(c => c.Item.Id == "gem") + pack.Copies.SelectMany(c => c.Contents).Count(c => c is { Item.Id: "gem" });
        Assert.Equal(gemsBeforeBagClone, gemsAfterBagClone);

        // R12249-2: Drop two identified gems of the same item definition with different names/costs/props on the same grid cell -> stay separate & survive pickup!
        runner.Execute("drop 1 1", Random); // Star Ruby (800)
        runner.Execute("drop 1 2", Random); // Pale Agate (25)
        Assert.Equal(2, runner.State.FloorItems.Count);
        Assert.Equal("Star Ruby", runner.State.FloorItems[0].Copy.DisplayName);
        Assert.Equal("Pale Agate", runner.State.FloorItems[1].Copy.DisplayName);

        runner.Execute("take", Random);
        runner.Execute("take", Random);
        Assert.Empty(runner.State.FloorItems);
        Assert.Contains(pack.Copies, c => c.DisplayName == "Star Ruby" && c.UnitCost == 800m && c.Props.TryGetValue("word_1", out Value w) && w == Value.Of(14m));
        Assert.Contains(pack.Copies, c => c.DisplayName == "Pale Agate" && c.UnitCost == 25m && c.Props.TryGetValue("word_1", out Value w) && w == Value.Of(3m));

        // R12249-3 (shop identify): shop identify reveals custom unknown_name -> custom name ("Blue Stone as Secret Sapphire") and charges fraction of copy cost (800 * 0.1 = 80).
        hero.Balances["gold"] = 1000m;
        runner.Execute("service broker keeper", Random);
        int sapphireIdx = pack.Copies.Select((c, i) => (c, i)).First(p => !p.c.Identified).i + 1;
        List<PlayFact> shopIdFacts = runner.Execute($"identify {sapphireIdx}", Random);
        string shopIdText = string.Join("\n", shopIdFacts.Select(f => f.Describe()));
        Assert.Contains("identifies Blue Stone as Secret Sapphire.", shopIdText, StringComparison.Ordinal);
        Assert.Equal(920m, hero.Balances["gold"]); // 1000 - 80 (10% of 800, not 10% of 10!)

        // R12249-4 (zero-cost base item with copy cost 800 can be sold for 400 and resold back for 800, NOT 0 or 10!).
        int relicIdx = pack.Copies.Select((c, i) => (c, i)).First(p => p.c.DisplayName == "Found Relic").i + 1;
        List<PlayFact> soldRelic = runner.Execute($"sell {relicIdx}", Random);
        Assert.DoesNotContain(soldRelic, f => f is RefusedFact);
        Assert.Equal(1320m, hero.Balances["gold"]); // 920 + 400 (50% of 800)

        ShopFact keeperSnapshot = Assert.IsType<ShopFact>(runner.Shop.Snapshot());
        ShopOffer keptRelicOffer = Assert.Single(keeperSnapshot.Stock, o => o.DisplayName == "Found Relic");
        Assert.Equal(800m, keptRelicOffer.Price);

        // Buy Found Relic back (kept stock row) -> costs 800 gold (not 0 or 10!) and restores copy attributes.
        List<PlayFact> boughtBack = runner.Execute($"buy {keptRelicOffer.Number}", Random);
        Assert.DoesNotContain(boughtBack, f => f is RefusedFact);
        Assert.Equal(520m, hero.Balances["gold"]); // 1320 - 800
        Assert.Contains(pack.Copies, c => c.DisplayName == "Found Relic" && c.UnitCost == 800m && c.Props.TryGetValue("relic_id", out Value v) && v == Value.Of(9m));
        runner.Execute("leave", Random);

        // R12249-4 (buying limit between base cost 10 and copy cost 800): capped shop (maximum: 500) refuses Star Ruby (800) and buys Pale Agate (25).
        runner.Execute("open-capped", Random);
        int rubySellNum = pack.Copies.Select((c, i) => (c, i)).First(p => p.c.DisplayName == "Star Ruby").i + 1;
        int agateSellNum = pack.Copies.Select((c, i) => (c, i)).First(p => p.c.DisplayName == "Pale Agate").i + 1;
        List<PlayFact> refusedRuby = runner.Execute($"sell {rubySellNum}", Random);
        Assert.Contains(refusedRuby, f => f is RefusedFact r && r.Describe().Contains("at most 500", StringComparison.Ordinal) && r.Describe().Contains("800", StringComparison.Ordinal));
        List<PlayFact> acceptedAgate = runner.Execute($"sell {agateSellNum}", Random);
        Assert.DoesNotContain(acceptedAgate, f => f is RefusedFact);
        runner.Execute("leave", Random);
    }

    private static string ExtractExampleExpression(string description)
    {
        const string marker = "for example \"";
        int start = description.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing example in: {description}");
        start += marker.Length;
        int end = description.IndexOf('"', start);
        Assert.True(end > start, $"Unterminated example in: {description}");
        return description[start..end];
    }

    private static (string CampDir, string RulesDir) WritePerCopyShopAndWorldFixture(TempModules scratch)
    {
        WriteArtModule(scratch);
        string rulesDir = WriteModule(
            scratch,
            "rules",
            """
            {
              "format": 1,
              "id": "rules",
              "title": "Per Copy Shop Rules",
              "version": "1.0.0",
              "kind": "ruleset",
              "requires": [],
              "provenance": "Test fixture."
            }
            """,
            ("stats.json", """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 3, "max": 18 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "start": "self.max_hp", "min": 0 },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "econ", "sell_fraction": 0.5 }
            ]
            """),
            ("rules.json", """
            [
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "vanguard", "name": "Vanguard", "levels": [{ "xp": 0, "hp": "10" }] },
              { "type": "character-creation", "id": "std", "name": "Standard", "method": "roll", "attributes": ["might"], "attribute_roll": "3d6" },
              {
                "type": "spell", "id": "spark", "name": "Spark", "school": "arcane",
                "lists": { "vanguard": 1 }, "range": "touch", "duration": "instant", "area": "1 creature", "casting_time": "1 action",
                "description": "A spark.",
                "field": { "target": "self", "operations": [{ "op": "heal", "track": "hp", "amount": "1" }] }
              },
              {
                "type": "spell", "id": "clone_item", "name": "Clone Item", "school": "arcane",
                "lists": { "vanguard": 1 }, "range": "touch", "duration": "instant", "area": "1 item", "casting_time": "1 action",
                "description": "Copies an item.",
                "field": { "target": "item", "operations": [{ "op": "copy_item", "count": "1" }] }
              },
              {
                "type": "item", "id": "gem", "name": "Uncut Gem", "kind": "treasure",
                "cost": 10, "currency": "gold", "weight": 1
              },
              {
                "type": "item", "id": "sapphire", "name": "Plain Sapphire", "kind": "treasure",
                "cost": 10, "currency": "gold", "weight": 1
              },
              {
                "type": "item", "id": "relic", "name": "Blank Relic", "kind": "treasure",
                "cost": 0, "currency": "gold", "weight": 1
              },
              {
                "type": "item", "id": "satchel", "name": "Satchel", "kind": "gear",
                "cost": 5, "currency": "gold", "weight": 1, "container": { "spaces": 4 }
              }
            ]
            """));

        string campDir = WriteModule(
            scratch,
            "camp",
            """
            {
              "format": 1,
              "id": "camp",
              "title": "Per Copy Shop Camp",
              "version": "1.0.0",
              "kind": "campaign",
              "requires": [{ "id": "rules", "version": "^1.0.0" }, { "id": "art", "version": "^1.0.0" }],
              "provenance": "Test fixture.",
              "scripts": { "files": ["scripts/shop_loot.ts"] }
            }
            """,
            ("camp.json", """
            [
              {
                "type": "character", "id": "hero", "name": "Hero",
                "race": "rules:human",
                "stats": { "might": "14" },
                "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
                "progression": { "levels": [{ "class": "rules:vanguard", "gain": 10 }] },
                "spells": { "known": ["rules:clone_item"] }
              },
              {
                "type": "event", "id": "keeper_shop", "kind": "shop",
                "text": "I buy and resell fine gems.",
                "identify_fraction": 0.1,
                "items": [{ "item": "rules:gem" }]
              },
              {
                "type": "event", "id": "capped_shop", "kind": "shop",
                "text": "Nothing over 500 gold.",
                "buying": { "currency": "rules:gold", "max_value": 500 },
                "items": [{ "item": "rules:gem" }]
              },
              {
                "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+", "|  |", "+--+"],
                "characters": [
                  {
                    "id": "broker", "name": "Broker",
                    "position": { "at": [0, 0] },
                    "belongings": { "balances": { "gold": 5000 } },
                    "services": { "offers": { "trade": { "event": "keeper_shop", "name": "Keeper", "stock": "own", "till": "own" } } }
                  }
                ],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign", "id": "main", "name": "Shop Camp",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """),
            ("scripts/shop_loot.ts", """
            const HERO = "camp.hero";

            command("mint-variants", () => {
              op({
                op: "apply",
                creature: HERO,
                operations: [
                  { op: "give_item", item: "rules:gem", name: "Star Ruby", cost: 800, weight: 0.5, props: { word_1: 14 }, silent: true },
                  { op: "give_item", item: "rules:gem", name: "Pale Agate", cost: 25, weight: 2, props: { word_1: 3 }, silent: true },
                  { op: "give_item", item: "rules:sapphire", name: "Secret Sapphire", unknown_name: "Blue Stone", identified: false, cost: 800, weight: 0.5, props: { seed: 77 }, spells: ["rules:spark"], silent: true },
                  { op: "give_item", item: "rules:relic", name: "Found Relic", cost: 800, weight: 1, props: { relic_id: 9 }, silent: true },
                ],
              });
            });

            command("open-keeper", () => { op({ op: "run_event", event: "camp:keeper_shop" }); });
            command("open-capped", () => { op({ op: "run_event", event: "camp:capped_shop" }); });
            """));
        return (campDir, rulesDir);
    }

    private static ModuleSet LoadCompiled(TempModules scratch, string entryDir, params string[] extraValidateDirs)
    {
        foreach (string dir in extraValidateDirs.Append(entryDir))
        {
            (int code, string output) = CampaignTests.Run(scratch, "module", "validate", dir, "--modules", scratch.Root);
            Assert.True(code == 0, output);
        }

        ModuleSet set = ModuleLoader.Load(entryDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        return set;
    }

    private static string WriteModule(TempModules scratch, string id, string manifestJson, params (string FileName, string Content)[] files)
    {
        string dir = Path.Combine(scratch.Root, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "module.json"), manifestJson);
        foreach ((string name, string content) in files)
        {
            string target = Path.Combine(dir, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, content);
        }

        return dir;
    }

    private static string WriteArtModule(TempModules scratch) => WriteModule(
        scratch,
        "art",
        """
        {
          "format": 1,
          "id": "art",
          "kind": "assets",
          "version": "1.0.0",
          "title": "Test Art",
          "requires": [],
          "provenance": "Test fixture."
        }
        """);

    private static string WriteCreationHooksRuleset(TempModules scratch)
    {
        return WriteModule(
            scratch,
            "rules",
            """
            {
              "format": 1,
              "id": "rules",
              "title": "Creation Hooks Rules",
              "version": "1.0.0",
              "kind": "ruleset",
              "requires": [],
              "provenance": "Test fixture.",
              "scripts": { "files": ["scripts/creation.ts"] }
            }
            """,
            ("stats.json", """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 3, "max": 18 },
              { "type": "attribute", "id": "agility", "name": "Agility", "min": 3, "max": 18 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "start": "self.max_hp", "min": 0 },
              { "type": "currency", "id": "gold", "name": "Gold" }
            ]
            """),
            ("rules.json", """
            [
              { "type": "advancement", "id": "adv", "name": "Split", "experience": "split" },
              {
                "type": "race", "id": "stonekin", "name": "Stonekin",
                "multiclasses": [["vanguard", "scoundrel"]]
              },
              { "type": "race", "id": "human", "name": "Human" },
              {
                "type": "class", "id": "vanguard", "name": "Vanguard",
                "requirements": { "might": 9 },
                "levels": [{ "xp": 0, "hp": "10" }, { "xp": 1000, "hp": "5" }]
              },
              {
                "type": "class", "id": "scoundrel", "name": "Scoundrel",
                "requirements": { "agility": 9 },
                "levels": [{ "xp": 0, "hp": "6" }, { "xp": 1000, "hp": "4" }]
              },
              {
                "type": "character-creation", "id": "std", "name": "Standard",
                "method": "roll", "attributes": ["might", "agility"], "attribute_roll": "3d6",
                "traits": [
                  {
                    "id": "creed", "name": "Creed", "default": "order",
                    "options": [
                      { "id": "order", "name": "Order" },
                      { "id": "chaos", "name": "Chaos" }
                    ]
                  }
                ]
              }
            ]
            """),
            ("scripts/creation.ts", """
            hook("creation.step", (q) => {
              if (q.stage === "attributes") {
                const isVS = q.classes.length === 2 && q.classes[0] === "rules:vanguard" && q.classes[1] === "rules:scoundrel";
                const isSV = q.classes.length === 2 && q.classes[0] === "rules:scoundrel" && q.classes[1] === "rules:vanguard";
                if (isVS && q.draft.traits["creed"] === "chaos") {
                  return { error: "vanguard/scoundrel cannot take creed chaos" };
                }
                const attrs = isVS
                  ? { might: Math.max(q.draft.attributes["might"] ?? 0, 11), agility: Math.max(q.draft.attributes["agility"] ?? 0, 10) }
                  : undefined;
                return {
                  attributes: attrs,
                  maps: {
                    seen: {
                      attr_class_count: q.classes.length,
                      attr_order_vs: isVS ? 1 : 0,
                      attr_order_sv: isSV ? 1 : 0,
                    },
                  },
                };
              }
              if (q.stage === "class") {
                return { maps: { seen: { class_stage_count: q.draft.classes.length } } };
              }
              return null;
            });

            hook("creation.finalize", (q) => {
              const isVS = q.classes.length === 2 && q.classes[0] === "rules:vanguard" && q.classes[1] === "rules:scoundrel";
              const isSV = q.classes.length === 2 && q.classes[0] === "rules:scoundrel" && q.classes[1] === "rules:vanguard";
              return {
                maps: {
                  seen: {
                    finalize_count: q.character.classes.length,
                    finalize_order_vs: isVS ? 1 : 0,
                    finalize_order_sv: isSV ? 1 : 0,
                  },
                },
              };
            });
            """));
    }

    private static string WriteClasslessCreationRuleset(TempModules scratch)
    {
        return WriteModule(
            scratch,
            "rules",
            """
            {
              "format": 1,
              "id": "rules",
              "title": "Classless Rules",
              "version": "1.0.0",
              "kind": "ruleset",
              "requires": [],
              "provenance": "Test fixture.",
              "scripts": { "files": ["scripts/creation.ts"] }
            }
            """,
            ("stats.json", """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 3, "max": 18 },
              { "type": "track", "id": "hp", "name": "HP", "start": "self.max_hp", "max": "10", "min": 0 },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "character-creation", "id": "std", "name": "Standard", "method": "roll", "attributes": ["might"], "attribute_roll": "3d6" }
            ]
            """),
            ("scripts/creation.ts", """
            hook("creation.step", (q) => {
              if (q.stage === "attributes") {
                return { maps: { seen: { step_classes: q.classes.length, class_id_empty: q.class_id === "" ? 1 : 0 } } };
              }
              return null;
            });
            hook("creation.finalize", (q) => ({ maps: { seen: { finalize_classes: q.classes.length } } }));
            """));
    }

    private static (string CampDir, string RulesDir) WriteAgeAndCampaignFixture(TempModules scratch)
    {
        WriteArtModule(scratch);
        string rulesDir = WriteModule(
            scratch,
            "rules",
            """
            {
              "format": 1,
              "id": "rules",
              "title": "Age Rules",
              "version": "1.0.0",
              "kind": "ruleset",
              "requires": [],
              "provenance": "Test fixture.",
              "scripts": { "files": ["scripts/age.ts"] }
            }
            """,
            ("stats.json", """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 3, "max": 18 },
              { "type": "attribute", "id": "agility", "name": "Agility", "min": 3, "max": 18 },
              { "type": "derived", "id": "age_stat", "name": "Age Stat", "value": "self.age" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "start": "self.max_hp", "min": 0 },
              { "type": "currency", "id": "gold", "name": "Gold" }
            ]
            """),
            ("rules.json", """
            [
              { "type": "race", "id": "stonekin", "name": "Stonekin" },
              { "type": "class", "id": "vanguard", "name": "Vanguard", "levels": [{ "xp": 0, "hp": "10" }] },
              {
                "type": "character-creation", "id": "std", "name": "Standard",
                "method": "roll", "attributes": ["might", "agility"], "attribute_roll": "3d6",
                "bonus_points": { "roll": "if self.age >= 40 then 3 else 0", "cap": 18 }
              }
            ]
            """),
            ("scripts/age.ts", """
            hook("creation.step", (q) => {
              if (q.stage === "attributes") {
                return { age: 42 };
              }
              if (q.stage === "bonus") {
                return { maps: { age_trace: { bonus_draft_age: q.draft.age ?? -1 } } };
              }
              return null;
            });

            hook("creation.finalize", (q) => {
              if (q.name === "BadAge") {
                return { age: -5 };
              }
              return {
                age: 45,
                maps: { age_trace: { finalize_seen_age: q.character.age } },
              };
            });
            """));

        string campDir = WriteModule(
            scratch,
            "camp",
            """
            {
              "format": 1,
              "id": "camp",
              "title": "Age Camp",
              "version": "1.0.0",
              "kind": "campaign",
              "requires": [{ "id": "rules", "version": "^1.0.0" }, { "id": "art", "version": "^1.0.0" }],
              "provenance": "Test fixture."
            }
            """,
            ("camp.json", """
            [
              {
                "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign", "id": "main", "name": "Age Campaign",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 }
              }
            ]
            """));
        return (campDir, rulesDir);
    }

    private static string WriteDynamicLevelLimitRuleset(TempModules scratch, bool putOnAdvancement, bool badDiceCap = false)
    {
        string advCap = putOnAdvancement
            ? badDiceCap
                ? "\"max_level\": \"1d4 + 2\","
                : "\"max_level\": \"if self.race == 'stonekin' and class.id == 'vanguard' then (if self.might >= 17 then 4 else 3) else (if self.race == 'stonekin' and class.id == 'scoundrel' then 5 else 99)\","
            : "";
        string classCap = !putOnAdvancement
            ? "\"max_level\": \"if self.race == 'stonekin' then (if self.might >= 17 then 4 else 3) else 6\","
            : "";

        return WriteModule(
            scratch,
            "rules",
            """
            {
              "format": 1,
              "id": "rules",
              "title": "Level Limit Rules",
              "version": "1.0.0",
              "kind": "ruleset",
              "requires": [],
              "provenance": "Test fixture."
            }
            """,
            ("stats.json", """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 3, "max": 18 },
              { "type": "attribute", "id": "agility", "name": "Agility", "min": 3, "max": 18 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "start": "self.max_hp", "min": 0 },
              { "type": "currency", "id": "gold", "name": "Gold" }
            ]
            """),
            ("rules.json", $$"""
            [
              { "type": "advancement", "id": "adv", "name": "Split", "experience": "split", {{advCap}} "experience_to": "party" },
              { "type": "race", "id": "stonekin", "name": "Stonekin", "multiclasses": [["vanguard", "scoundrel"]] },
              { "type": "race", "id": "human", "name": "Human" },
              {
                "type": "class", "id": "vanguard", "name": "Vanguard",
                {{classCap}}
                "levels": [
                  { "xp": 0, "hp": "10" },
                  { "xp": 100, "hp": "5" },
                  { "xp": 200, "hp": "5" },
                  { "xp": 300, "hp": "5" },
                  { "xp": 400, "hp": "5" },
                  { "xp": 500, "hp": "5" }
                ]
              },
              {
                "type": "class", "id": "scoundrel", "name": "Scoundrel",
                "levels": [
                  { "xp": 0, "hp": "6" },
                  { "xp": 100, "hp": "4" },
                  { "xp": 200, "hp": "4" },
                  { "xp": 300, "hp": "4" },
                  { "xp": 400, "hp": "4" },
                  { "xp": 500, "hp": "4" }
                ]
              },
              {
                "type": "character-creation", "id": "std", "name": "Standard",
                "method": "roll", "attributes": ["might", "agility"], "attribute_roll": "3d6"
              }
            ]
            """));
    }

    private static (string CampDir, string RulesDir) WritePerCopyItemsFixture(TempModules scratch)
    {
        WriteArtModule(scratch);
        string rulesDir = WriteModule(
            scratch,
            "rules",
            """
            {
              "format": 1,
              "id": "rules",
              "title": "Per Copy Items Rules",
              "version": "1.0.0",
              "kind": "ruleset",
              "requires": [],
              "provenance": "Test fixture."
            }
            """,
            ("stats.json", """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 3, "max": 18 },
              { "type": "derived", "id": "attack", "name": "Attack", "value": "0" },
              { "type": "derived", "id": "save_bonus", "name": "Save Bonus", "value": "0" },
              { "type": "derived", "id": "frost_equipped", "name": "Frost Equipped", "value": "equipped(item.prop_text.element == 'frost' and item.prop_flag.glowing and item.cost == 2500)" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "start": "self.max_hp", "min": 0 },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "econ", "sell_fraction": 0.5 },
              { "type": "slot", "id": "weapon", "name": "Weapon", "kinds": ["weapon"], "count": 1 }
            ]
            """),
            ("rules.json", """
            [
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "vanguard", "name": "Vanguard", "levels": [{ "xp": 0, "hp": "10" }] },
              { "type": "character-creation", "id": "std", "name": "Standard", "method": "roll", "attributes": ["might"], "attribute_roll": "3d6" },
              {
                "type": "spell", "id": "spark", "name": "Spark", "school": "arcane",
                "lists": { "vanguard": 1 }, "range": "touch", "duration": "instant", "area": "1 creature", "casting_time": "1 action",
                "description": "A harmless spark.",
                "field": { "target": "self", "operations": [{ "op": "heal", "track": "hp", "amount": "1" }] }
              },
              {
                "type": "item", "id": "gem", "name": "Uncut Gem", "kind": "treasure",
                "cost": 10, "currency": "gold", "weight": 1, "stackable": true
              },
              {
                "type": "item", "id": "blade", "name": "Iron Blade", "kind": "weapon",
                "cost": 15, "currency": "gold", "weight": 4,
                "modifiers": [
                  { "stat": "attack", "value": "item.prop.plus" },
                  { "stat": "save_bonus", "value": "item.prop.save_bonus" }
                ]
              }
            ]
            """));

        string campDir = WriteModule(
            scratch,
            "camp",
            """
            {
              "format": 1,
              "id": "camp",
              "title": "Loot Camp",
              "version": "1.0.0",
              "kind": "campaign",
              "requires": [{ "id": "rules", "version": "^1.0.0" }, { "id": "art", "version": "^1.0.0" }],
              "provenance": "Test fixture.",
              "scripts": { "files": ["scripts/loot.ts"] }
            }
            """,
            ("camp.json", """
            [
              {
                "type": "character", "id": "hero", "name": "Hero",
                "race": "rules:human",
                "stats": { "might": "14" },
                "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
                "progression": { "levels": [{ "class": "rules:vanguard", "gain": 10 }] }
              },
              {
                "type": "event", "id": "appraiser_shop", "kind": "shop",
                "text": "Show me your gems.",
                "items": [{ "item": "rules:gem" }]
              },
              {
                "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign", "id": "main", "name": "Loot Campaign",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """),
            ("scripts/loot.ts", """
            const HERO = "camp.hero";

            command("mint-loot", () => {
              op({
                op: "apply",
                creature: HERO,
                operations: [
                  {
                    op: "give_item",
                    item: "rules:gem",
                    name: "Star Ruby",
                    unknown_name: "Red Gem",
                    identified: false,
                    cost: 800,
                    weight: 0.5,
                    props: { word_1: 14, word_2: 7, appraised: false, grade: "flawless" },
                    silent: true,
                  },
                  {
                    op: "give_item",
                    item: "rules:gem",
                    name: "Pale Agate",
                    cost: 25,
                    weight: 2,
                    props: { word_1: 3, grade: "common" },
                    silent: true,
                  },
                  {
                    op: "give_item",
                    item: "rules:blade",
                    name: "Frost Blade +2",
                    unknown_name: "Cold Blade",
                    identified: false,
                    cost: 2500,
                    weight: 3,
                    props: { plus: 2, save_bonus: 1, element: "frost", glowing: true },
                    spells: ["rules:spark"],
                    silent: true,
                  },
                ],
              });
            });

            command("inspect-loot", () => {
              const items = items_in("pack");
              const ruby = items[0]!;
              const agate = items[1]!;
              const blade = items[2]!;
              say(`ruby=${ruby.name}|${ruby.custom_name}|${ruby.cost}|${ruby.weight}|${ruby.props["word_1"]}|${ruby.props["grade"]}`);
              say(`agate=${agate.name}|${agate.cost}|${agate.weight}|${agate.props["word_1"]}`);
              say(`blade=${blade.name}|${blade.custom_name}|${blade.cost}|${blade.weight}|${blade.props["plus"]}|${blade.props["element"]}|${blade.inscribed_spells.join(",")}`);
            });

            command("reveal-all", () => {
              op({ op: "apply", creature: HERO, do: { op: "identify", to: "self" } });
            });

            command("appraise-ruby", () => {
              const ruby = items_in("pack")[0]!;
              op({
                op: "apply",
                creature: HERO,
                do: {
                  op: "enchant_item",
                  place: ruby.place,
                  name: "Appraised Star Ruby",
                  cost: 1200,
                  props: { appraised: true, word_2: null },
                  silent: true,
                },
              });
            });

            command("open-shop", () => {
              op({ op: "run_event", event: "camp:appraiser_shop" });
            });
            """));

        return (campDir, rulesDir);
    }
}
