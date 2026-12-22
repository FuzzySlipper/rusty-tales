using System.Globalization;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Persistence;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Cli;

/// <summary><c>tales character new | skills | level | milestone | mark | improve | show</c>.</summary>
internal static class CharacterCommand
{
    private const string RandomScope = "tales.character";

    public const string Usage =
        "Usage: tales character new --module <path> [--class <id>] [--race <id>] [--name <name>] [--trait <k>=<v>,...] [--attributes <id>=<n>,...] [--bonus <id>=<n>,...] [--priority <id>,...] [--creation <id>] [--feature <id>,...] [--skill <id>=profession:<n>+personal:<n>,...] [--pool <pool>:<skill>=<n>,...] [--spell-pick <id>,...] [--boosts <id>,...] [--spells <id>,...] [--equipment <id>,...] [--portrait <asset>] [--look <sheet>] [--choices <param>=<choice>,...] [--palette <zone>=#rrggbb,...] [--lifepath <id> --career <id>[,<id>...] [--terms <n>] [--skill-table <id>,...] [--benefit cash|material,...]] [--seed <n>] [--out <file>]\n"
        + "       tales character skills <file> --module <path> --skill <id>=profession:<n>+personal:<n>,... [--lifepath <id> --career <id>[,<id>...] [--terms <n>] [--skill-table <id>,...] [--benefit cash|material,...]] [--seed <n>]\n"
        + "       tales character level <file> --module <path> --xp <n> [--trained] [--class <id>] [--feature <id>,...] [--boosts <id>,...] [--seed <n>]\n"
        + "       tales character spells <file> --module <path> [--set <id>,...] [--memorise <id>,...]\n"
        + "       tales character milestone <file> --module <path> [--raise <id>,...] [--swap <from=to>,...] [--feature <id>,...]\n"
        + "       tales character mark <file> --module <path> --skill <id>\n"
        + "       tales character improve <file> --module <path> [--seed <n>]\n"
        + "       tales character former <file> --module <path> on|off\n"
        + "       tales character definition <file> --module <path> --id <id> --out <character.json>\n"
        + "       tales character import <file> --module <path> [--format <id>] [--seed <n>] [--allow-higher-level] [--max-level <n>] [--out <file>]  (legacy --format defaults --seed to 1)\n"
        + "       tales character roster list|create|add|inspect|rename|delete|activate|deactivate|import --store <dir> [...]  (roster import defaults --seed to 1)\n"
        + "       tales character show <file> --module <path>\n"
        + "Each also takes [--modules <dir>]... and [--extension <id>,...] (extension modules added to the set).";

    public static int Run(IReadOnlyList<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        if (args.Count == 0)
        {
            return output.UsageError(Usage);
        }

        return args[0] switch
        {
            "new" => New(args.Skip(1), output, workingDirectory, domains),
            "skills" => Skills(args.Skip(1), output, workingDirectory, domains),
            "level" => Level(args.Skip(1), output, workingDirectory, domains),
            "milestone" => Milestone(args.Skip(1), output, workingDirectory, domains),
            "mark" => Mark(args.Skip(1), output, workingDirectory, domains),
            "improve" => Improve(args.Skip(1), output, workingDirectory, domains),
            "show" => Show(args.Skip(1), output, workingDirectory, domains),
            "spells" => Spells(args.Skip(1), output, workingDirectory, domains),
            "definition" => WriteDefinition(args.Skip(1), output, workingDirectory, domains),
            "import" => Import(args.Skip(1), output, workingDirectory, domains),
            "roster" => Roster(args.Skip(1), output, workingDirectory, domains),
            "former" => Former(args.Skip(1), output, workingDirectory, domains),
            _ => output.UsageError($"Unknown command 'character {args[0]}'. Character commands are new, skills, level, milestone, mark, improve, spells, former, definition, import, roster and show.\n{Usage}"),
        };
    }

    private static int Milestone(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--module", "--modules", "--extension", "--raise", "--swap", "--feature"], []);
        if (error is null && (parsed.Positionals.Count != 1 || parsed.Single("--module") is null))
        {
            error = Usage;
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        (ModuleSet set, Character? character, string path, int? failure) = LoadCharacter(parsed, output, workingDirectory, domains);
        if (failure is int code)
        {
            return code;
        }

        decimal amount = set.Rules!.Advancement is Definition advancement
            && advancement.Json.TryGetProperty("milestones", out System.Text.Json.JsonElement milestones)
            && milestones.TryGetProperty("skill_raise", out System.Text.Json.JsonElement skillRaise)
            ? skillRaise.GetProperty("amount").GetDecimal()
            : 0;
        Dictionary<string, decimal> raises = [];
        foreach (string skill in Values(parsed, "--raise"))
        {
            raises[skill] = amount;
        }

        List<SkillSwap> swaps = [];
        foreach (string value in Values(parsed, "--swap"))
        {
            string[] pair = value.Split('=', 2, StringSplitOptions.TrimEntries);
            if (pair.Length != 2 || pair.Any(string.IsNullOrWhiteSpace))
            {
                return output.UsageError($"--swap values must be <from>=<to>, but '{value}' isn't.\n{Usage}");
            }

            swaps.Add(new SkillSwap(pair[0], pair[1]));
        }

        List<ModuleDiagnostic> problems = [];
        if (!CharacterRules.ApplyMilestone(set.Rules, character!, new MilestoneChoices(raises, swaps, Values(parsed, "--feature")), problems))
        {
            return output.Problems(problems.Select(problem => problem.File is null ? problem with { File = path } : problem).ToList());
        }

        if (Save(path, character!, output) is int failed)
        {
            return failed;
        }

        output.CharacterSheet(set.Rules, character!, path, null, [], []);
        return TalesCli.Ok;
    }

    private static int Mark(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--module", "--modules", "--extension", "--skill"], []);
        if (error is null && (parsed.Positionals.Count != 1 || parsed.Single("--module") is null || parsed.Single("--skill") is null))
        {
            error = Usage;
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        (ModuleSet set, Character? character, string path, int? failure) = LoadCharacter(parsed, output, workingDirectory, domains);
        if (failure is int code)
        {
            return code;
        }

        List<ModuleDiagnostic> problems = [];
        if (!CharacterRules.MarkSkillUse(set.Rules!, character!, parsed.Single("--skill")!, problems))
        {
            return output.Problems(problems.Select(problem => problem.File is null ? problem with { File = path } : problem).ToList());
        }

        if (Save(path, character!, output) is int failed)
        {
            return failed;
        }

        output.CharacterSheet(set.Rules!, character!, path, null, [], []);
        return TalesCli.Ok;
    }

    private static int Improve(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--module", "--modules", "--extension", "--seed"], []);
        if (error is null && (parsed.Positionals.Count != 1 || parsed.Single("--module") is null))
        {
            error = Usage;
        }

        ulong seed = 1;
        error ??= ParseSeed(parsed, ref seed);
        if (error is not null)
        {
            return output.UsageError(error);
        }

        (ModuleSet set, Character? character, string path, int? failure) = LoadCharacter(parsed, output, workingDirectory, domains);
        if (failure is int code)
        {
            return code;
        }

        List<ModuleDiagnostic> problems = [];
        (List<SkillImprovement> results, IReadOnlyList<DiceRoll> rolls) = EngineDice.Run(seed, RandomScope, dice => CharacterRules.ImproveMarkedSkills(set.Rules!, character!, dice, problems));
        if (problems.Count > 0)
        {
            return output.Problems(problems.Select(problem => problem.File is null ? problem with { File = path } : problem).ToList());
        }

        if (Save(path, character!, output) is int failed)
        {
            return failed;
        }

        output.CharacterSheet(set.Rules!, character!, path, seed, rolls, []);
        return TalesCli.Ok;
    }

    private static int WriteDefinition(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--module", "--modules", "--extension", "--id", "--out"], []);
        if (error is null && (parsed.Positionals.Count != 1 || parsed.Single("--module") is null || parsed.Single("--out") is null || !RustyTales.Kernel.Definitions.DefinitionIds.IsValid(parsed.Single("--id") ?? "")))
        {
            error = Usage;
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        var loaded = LoadCharacter(parsed, output, workingDirectory, domains);
        if (loaded.Failure is int failure)
        {
            return failure;
        }

        string path = Path.GetFullPath(parsed.Single("--out")!, workingDirectory);
        try
        {
            File.WriteAllText(path, CharacterDefinitions.ToJson(loaded.Character!, parsed.Single("--id")!));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return output.Problems([new ModuleDiagnostic("character.write", $"Can't write the character definition: {exception.Message}", File: path)]);
        }

        if (output.Json)
        {
            output.WriteJson(new { ok = true, character = parsed.Single("--id"), path });
        }
        else
        {
            output.Line($"Character definition {parsed.Single("--id")} saved to {path}.");
        }

        return TalesCli.Ok;
    }

    private static int New(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--module", "--modules", "--extension", "--class", "--race", "--name", "--trait", "--attributes", "--bonus", "--priority", "--creation", "--feature", "--skill", "--pool", "--spell-pick", "--boosts", "--spells", "--equipment", "--portrait", "--look", "--choices", "--palette", "--lifepath", "--career", "--terms", "--skill-table", "--benefit", "--seed", "--out"], []);
        if (error is null && (parsed.Positionals.Count != 0 || parsed.Single("--module") is null))
        {
            error = Usage;
        }

        ulong seed = 1;
        Dictionary<string, decimal>? attributes = null;
        Dictionary<string, decimal>? bonusAllocations = null;
        Dictionary<string, string>? traits = null;
        Dictionary<string, IReadOnlyDictionary<string, decimal>>? poolAllocations = null;
        List<SkillAllocation>? skillPoints = null;
        int terms = 0;
        error ??= ParseSeed(parsed, ref seed)
            ?? ParseAttributes(parsed.Single("--attributes"), out attributes)
            ?? ParseAttributes(parsed.Single("--bonus"), out bonusAllocations)
            ?? ParseTraits(parsed, out traits)
            ?? ParsePoolAllocations(parsed, out poolAllocations)
            ?? ParseSkillPoints(parsed, out skillPoints)
            ?? ParseTerms(parsed, ref terms);
        if (error is not null)
        {
            return output.UsageError(error);
        }

        ModuleSet set = Load(parsed, workingDirectory, domains);
        if (set.Rules is null || !set.IsValid)
        {
            return output.ModuleErrors(set);
        }

        IReadOnlyList<string>? priority = parsed.Single("--priority")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        // Core asks for a class and race only where the ruleset has them.
        string[] classes = parsed.Single("--class")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
        List<string> careers = Values(parsed, "--career");
        List<string> spellPicks = Values(parsed, "--spell-pick");
        List<string> equipmentPicks = parsed.All("--equipment").Count > 0 ? Values(parsed, "--equipment") : [];
        CreationRequest request = new(
            parsed.Single("--name") ?? "Unnamed",
            classes.FirstOrDefault(),
            parsed.Single("--race"),
            attributes,
            priority,
            parsed.Single("--creation"),
            Features(parsed),
            parsed.Single("--boosts")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
            AlsoClasses: classes.Skip(1).ToList(),
            SkillPoints: skillPoints,
            Lifepath: parsed.Single("--lifepath"),
            Careers: careers.Count == 0 ? null : careers,
            SkillTables: Values(parsed, "--skill-table"),
            Benefits: Values(parsed, "--benefit"),
            Terms: terms,
            Traits: traits,
            BonusAllocations: bonusAllocations,
            PoolAllocations: poolAllocations,
            SpellPicks: spellPicks.Count == 0 ? null : spellPicks,
            EquipmentPicks: equipmentPicks.Count == 0 ? null : equipmentPicks);
        List<ModuleDiagnostic> problems = [];
        CreationStageMetadata? creationMeta = null;
        (Character? character, IReadOnlyList<DiceRoll> rolls) = EngineDice.Run(seed, RandomScope, dice =>
            CharacterRules.CreateWithMetadata(set.Rules, Character.StampsOf(set), request, dice, problems, out creationMeta));
        if (character is null
            || (parsed.Single("--portrait") is string portrait && !CharacterRules.SetPortrait(set.Rules, character, portrait, problems))
            || ((parsed.Single("--look") is not null || parsed.Single("--choices") is not null)
                && !CharacterFigure.SetLook(set.Rules, character, parsed.Single("--look"), Choices(parsed.Single("--choices")), problems))
            || (parsed.Single("--palette") is string palette && !CharacterFigure.SetPalette(character, Choices(palette), clear: false, problems))
            || (parsed.Single("--spells") is string spells && !CharacterRules.SetSpells(set.Rules, character, List(spells), problems)))
        {
            return output.Problems(problems, creationMeta);
        }

        string? outPath = parsed.Single("--out") is string target ? Path.GetFullPath(target, workingDirectory) : null;
        if (outPath is not null && Save(outPath, character, output) is int failed)
        {
            return failed;
        }

        output.CharacterSheet(set.Rules, character, outPath, seed, rolls, [], creationMeta);
        return TalesCli.Ok;
    }

    private static int Skills(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--module", "--modules", "--extension", "--skill", "--seed"], []);
        if (error is null && (parsed.Positionals.Count != 1 || parsed.Single("--module") is null || parsed.All("--skill").Count == 0))
        {
            error = Usage;
        }

        List<SkillAllocation>? allocations = null;
        ulong seed = 1;
        error ??= ParseSeed(parsed, ref seed) ?? ParseSkillPoints(parsed, out allocations);
        if (error is not null)
        {
            return output.UsageError(error);
        }

        (ModuleSet set, Character? character, string path, int? failure) = LoadCharacter(parsed, output, workingDirectory, domains);
        if (failure is int code)
        {
            return code;
        }

        List<ModuleDiagnostic> problems = [];
        (bool applied, _) = EngineDice.Run(seed, RandomScope, dice => CharacterRules.ApplySkillPoints(set.Rules!, character!, allocations!, dice, problems));
        if (!applied || problems.Count > 0)
        {
            return output.Problems(problems.Select(problem => problem.File is null ? problem with { File = path } : problem).ToList());
        }

        if (Save(path, character!, output) is int failed)
        {
            return failed;
        }

        output.CharacterSheet(set.Rules!, character!, path, seed, [], []);
        return TalesCli.Ok;
    }

    private static int Level(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--module", "--modules", "--extension", "--xp", "--class", "--feature", "--boosts", "--seed"], ["--trained"]);
        if (error is null && (parsed.Positionals.Count != 1 || parsed.Single("--module") is null || parsed.Single("--xp") is null))
        {
            error = Usage;
        }

        ulong seed = 1;
        decimal experience = 0;
        error ??= ParseSeed(parsed, ref seed);
        if (error is null && (!decimal.TryParse(parsed.Single("--xp"), NumberStyles.None, CultureInfo.InvariantCulture, out experience)))
        {
            error = $"--xp must be a whole number of experience points 0 or more, but was '{parsed.Single("--xp")}'.";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        (ModuleSet set, Character? character, string path, int? failure) = LoadCharacter(parsed, output, workingDirectory, domains);
        if (failure is int code)
        {
            return code;
        }

        List<ModuleDiagnostic> problems = [];
        (List<LevelGain>? gains, IReadOnlyList<DiceRoll> rolls) = EngineDice.Run(seed, RandomScope, dice =>
            CharacterRules.AddExperience(set.Rules!, character!, experience, dice, problems, parsed.Single("--class"), Features(parsed), parsed.Single("--boosts")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), trained: parsed.Has("--trained")));
        if (gains is null)
        {
            // Problems from ruleset expressions name their definition; the rest are about this character.
            return output.Problems(problems.Select(problem => problem.File is null ? problem with { File = path } : problem).ToList());
        }

        if (Save(path, character!, output) is int failed)
        {
            return failed;
        }

        output.CharacterSheet(set.Rules!, character!, path, seed, rolls, gains);
        return TalesCli.Ok;
    }

    /// <summary>--feature ids, comma-separated, in the order the grants take them.</summary>
    private static IReadOnlyList<string> Features(Arguments parsed)
    {
        return parsed.Single("--feature")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
    }

    private static List<string> Values(Arguments parsed, string option)
    {
        return parsed.All(option)
            .SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .ToList();
    }

    /// <summary>
    /// Parses staged creation spends. A value is
    /// <c>skill=profession:n+personal:n</c>; a bare amount is personal
    /// points for the short form <c>skill:n</c>.
    /// </summary>
    private static string? ParseSkillPoints(Arguments parsed, out List<SkillAllocation>? allocations)
    {
        allocations = null;
        if (parsed.All("--skill").Count == 0)
        {
            return null;
        }

        List<SkillAllocation> parsedAllocations = [];
        foreach (string value in parsed.All("--skill").SelectMany(entry => entry.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)))
        {
            string[] pair = value.Split('=', 2, StringSplitOptions.TrimEntries);
            if (pair.Length != 2 || string.IsNullOrWhiteSpace(pair[0]) || string.IsNullOrWhiteSpace(pair[1]))
            {
                return $"--skill values must be <id>=profession:<n>+personal:<n>, but '{value}' isn't.\n{Usage}";
            }

            decimal profession = 0;
            decimal personal = 0;
            foreach (string part in pair[1].Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                string[] amount = part.Split(':', 2, StringSplitOptions.TrimEntries);
                string kind = amount.Length == 1 ? "personal" : amount[0].ToLowerInvariant();
                string number = amount.Length == 1 ? amount[0] : amount[1];
                if (!decimal.TryParse(number, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal points) || points < 0)
                {
                    return $"--skill amount '{number}' must be a nonnegative number in '{value}'.\n{Usage}";
                }

                try
                {
                    switch (kind)
                    {
                        case "profession":
                            profession = checked(profession + points);
                            break;
                        case "personal":
                            personal = checked(personal + points);
                            break;
                        default:
                            return $"--skill allocation '{kind}' must be profession or personal in '{value}'.\n{Usage}";
                    }
                }
                catch (OverflowException)
                {
                    return $"--skill allocation in '{value}' is too large to calculate safely.\n{Usage}";
                }
            }

            parsedAllocations.Add(new SkillAllocation(pair[0], profession, personal));
        }

        allocations = parsedAllocations;
        return null;
    }

    private static string[] List(string text) => text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    /// <summary><c>character spells</c>: sets the spells a character knows, checked against its classes and tracks.</summary>
    private static int Spells(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--module", "--modules", "--extension", "--set", "--memorise"], []);
        if (error is null && (parsed.Positionals.Count != 1 || parsed.Single("--module") is null || (parsed.Single("--set") is null && parsed.Single("--memorise") is null)))
        {
            error = Usage;
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        (ModuleSet set, Character? character, string path, int? failure) = LoadCharacter(parsed, output, workingDirectory, domains);
        if (failure is int code)
        {
            return code;
        }

        List<ModuleDiagnostic> problems = [];
        if ((parsed.Single("--set") is string known && !CharacterRules.SetSpells(set.Rules!, character!, List(known), problems))
            || (parsed.Single("--memorise") is string memorised && !CharacterRules.SetMemorised(set.Rules!, character!, List(memorised), problems)))
        {
            return output.Problems(problems);
        }

        if (Save(path, character!, output) is int failed)
        {
            return failed;
        }

        output.CharacterSheet(set.Rules!, character!, path, null, [], []);
        return TalesCli.Ok;
    }

    /// <summary><c>character former</c>: a dual-classed character calls on its dormant classes (forfeiting experience) or stops.</summary>
    private static int Former(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--module", "--modules", "--extension"], []);
        if (error is null && (parsed.Positionals.Count != 2 || parsed.Single("--module") is null || parsed.Positionals[1] is not ("on" or "off")))
        {
            error = Usage;
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        (ModuleSet set, Character? character, string path, int? failure) = LoadCharacter(parsed, output, workingDirectory, domains);
        if (failure is int code)
        {
            return code;
        }

        List<ModuleDiagnostic> problems = [];
        if (!CharacterRules.UseFormerClasses(set.Rules!, character!, parsed.Positionals[1] == "on", problems))
        {
            return output.Problems(problems);
        }

        if (Save(path, character!, output) is int failed)
        {
            return failed;
        }

        output.CharacterSheet(set.Rules!, character!, path, null, [], []);
        return TalesCli.Ok;
    }

    private static int Show(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--module", "--modules", "--extension"], []);
        if (error is null && (parsed.Positionals.Count != 1 || parsed.Single("--module") is null))
        {
            error = Usage;
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        (ModuleSet set, Character? character, string path, int? failure) = LoadCharacter(parsed, output, workingDirectory, domains);
        if (failure is int code)
        {
            return code;
        }

        output.CharacterSheet(set.Rules!, character!, null, null, [], []);
        return TalesCli.Ok;
    }

    private static int Import(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--module", "--modules", "--extension", "--format", "--max-level", "--seed", "--out"], ["--allow-higher-level"]);
        if (error is null && (parsed.Positionals.Count != 1 || parsed.Single("--module") is null))
        {
            error = Usage;
        }

        ulong seed = 1;
        error ??= ParseSeed(parsed, ref seed);

        int? maxLevel = null;
        if (error is null && parsed.Single("--max-level") is string maxText)
        {
            if (!int.TryParse(maxText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedMax) || parsedMax < 1)
            {
                error = $"--max-level must be a positive whole number, but was '{maxText}'.";
            }
            else
            {
                maxLevel = parsedMax;
            }
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        ModuleSet set = Load(parsed, workingDirectory, domains);
        if (set.Rules is null || !set.IsValid)
        {
            return output.ModuleErrors(set);
        }

        Definition? campaign = set.Rules.OfType(DefinitionTypes.Campaign).FirstOrDefault(definition => definition.Module == set.Root?.Id);
        CharacterImportPolicy policy = parsed.Has("--allow-higher-level") || maxLevel is not null
            ? new CharacterImportPolicy(parsed.Has("--allow-higher-level") || maxLevel is not null, maxLevel)
            : CharacterImportPolicy.FromCampaign(campaign);

        string sourcePath = Path.GetFullPath(parsed.Positionals[0], workingDirectory);
        Character? importedChar;
        IReadOnlyList<string> importLog;
        IReadOnlyDictionary<string, Kernel.Expressions.Value>? storyFlags = null;

        if (parsed.Single("--format") is string legacyFormat && !string.IsNullOrWhiteSpace(legacyFormat))
        {
            (LegacyCharacterImportResult legacy, _) = EngineDice.Run(seed, RandomScope, dice =>
                CharacterImport.ImportLegacyFile(sourcePath, legacyFormat, set, campaign, policy, dice));
            if (!legacy.Succeeded)
            {
                return output.Problems(legacy.Problems.ToList());
            }

            importedChar = legacy.Character!;
            importLog = legacy.Log;
            storyFlags = legacy.StoryFlags;
        }
        else
        {
            CharacterImportResult result = CharacterImport.ImportFile(sourcePath, set, campaign, policy);
            if (!result.Succeeded)
            {
                return output.Problems(result.Problems.ToList());
            }

            importedChar = result.Character!;
            importLog = result.Log;
        }

        string? outPath = parsed.Single("--out") is string outFile ? Path.GetFullPath(outFile, workingDirectory) : null;
        if (outPath is not null && Save(outPath, importedChar, output) is int failed)
        {
            return failed;
        }

        if (output.Json)
        {
            Dictionary<string, object?>? flagsObj = storyFlags is not null && storyFlags.Count > 0
                ? storyFlags.ToDictionary(e => e.Key, e => e.Value.Type switch
                {
                    Kernel.Expressions.ExprType.Boolean => (object?)e.Value.Boolean,
                    Kernel.Expressions.ExprType.Number => e.Value.Number,
                    _ => e.Value.Text,
                }, StringComparer.Ordinal)
                : null;
            output.WriteJson(new
            {
                ok = true,
                name = importedChar.Name,
                level = importedChar.Level,
                class_text = importedChar.ClassText,
                traits = importedChar.Traits,
                portrait = importedChar.Portrait?.QualifiedId,
                path = outPath,
                import_log = importLog,
                story_flags = flagsObj,
            });
        }
        else
        {
            output.CharacterSheet(set.Rules, importedChar, outPath, null, [], []);
            if (importLog.Count > 0)
            {
                output.Line("Import log:");
                foreach (string entry in importLog)
                {
                    output.Line($"  - {entry}");
                }
            }
        }

        return TalesCli.Ok;
    }

    private static int Roster(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        List<string> list = args.ToList();
        if (list.Count == 0)
        {
            return output.UsageError(Usage);
        }

        string sub = list[0];
        IEnumerable<string> rest = list.Skip(1);
        (Arguments parsed, string? error) = Arguments.Parse(
            rest,
            ["--store", "--module", "--modules", "--extension", "--name", "--class", "--race", "--trait", "--attributes", "--bonus", "--priority", "--creation", "--feature", "--skill", "--pool", "--spell-pick", "--portrait", "--format", "--max-slots", "--max-active", "--seed"],
            ["--active"]);
        if (error is not null)
        {
            return output.UsageError(error);
        }

        if (parsed.Single("--store") is not string storeArg || string.IsNullOrWhiteSpace(storeArg))
        {
            return output.UsageError("character roster requires --store <dir>.");
        }

        int maxSlots = CharacterRoster.DefaultMaxSlots;
        if (parsed.Single("--max-slots") is string msText && (!int.TryParse(msText, NumberStyles.None, CultureInfo.InvariantCulture, out maxSlots) || maxSlots < 1))
        {
            return output.UsageError($"--max-slots must be a positive whole number, but was '{msText}'.");
        }

        int maxActive = CharacterRoster.DefaultMaxActive;
        if (parsed.Single("--max-active") is string maText && (!int.TryParse(maText, NumberStyles.None, CultureInfo.InvariantCulture, out maxActive) || maxActive < 1))
        {
            return output.UsageError($"--max-active must be a positive whole number, but was '{maText}'.");
        }

        string storeDir = Path.GetFullPath(storeArg, workingDirectory);
        using FileStateStore store = new(storeDir, CharacterStableStore.Scope);
        List<string> warnings = [];
        List<StableEntry> entries = CharacterStableStore.Load(store, warnings);

        switch (sub)
        {
            case "list":
            {
                if (output.Json)
                {
                    output.WriteJson(new
                    {
                        ok = true,
                        count = entries.Count,
                        active_count = entries.Count(e => e.Active),
                        max_slots = maxSlots,
                        max_active = maxActive,
                        entries = entries.Select((e, i) => new
                        {
                            slot = i + 1,
                            id = e.Id,
                            name = e.Name,
                            race = e.Race,
                            class_text = e.ClassText,
                            level = e.Level,
                            portrait = e.PortraitId,
                            active = e.Active,
                        }).ToList(),
                        warnings,
                    });
                }
                else
                {
                    for (int i = 0; i < entries.Count; i++)
                    {
                        StableEntry e = entries[i];
                        output.Line($"{i + 1}. {e.Name} [{e.Id}] ({e.ClassText}){(e.Active ? " [ACTIVE]" : "")}");
                    }
                }

                return TalesCli.Ok;
            }
            case "inspect":
            {
                if (parsed.Positionals.Count != 1)
                {
                    return output.UsageError("Usage: tales character roster inspect <id|slot> --store <dir>");
                }

                int idx = CharacterRoster.FindIndex(entries, parsed.Positionals[0]);
                if (idx < 0)
                {
                    return output.UsageError($"No roster character matches '{parsed.Positionals[0]}'.");
                }

                StableEntry e = entries[idx];
                if (output.Json)
                {
                    output.WriteJson(new { ok = true, slot = idx + 1, id = e.Id, name = e.Name, race = e.Race, class_text = e.ClassText, level = e.Level, portrait = e.PortraitId, active = e.Active, data = e.Data });
                }
                else
                {
                    output.Line($"{e.Name} [{e.Id}] ({e.ClassText}){(e.Active ? " [ACTIVE]" : "")}");
                }

                return TalesCli.Ok;
            }
            case "rename":
            {
                if (parsed.Positionals.Count != 1 || parsed.Single("--name") is not string newName)
                {
                    return output.UsageError("Usage: tales character roster rename <id|slot> --name <new-name> --store <dir>");
                }

                if (!CharacterRoster.TryRename(entries, parsed.Positionals[0], newName, out StableEntry? updated, out string? err))
                {
                    return output.UsageError(err!);
                }

                CharacterStableStore.Save(store, entries);
                if (output.Json)
                {
                    output.WriteJson(new { ok = true, id = updated!.Id, name = updated.Name });
                }
                else
                {
                    output.Line($"Renamed {updated!.Id} to {updated.Name}.");
                }

                return TalesCli.Ok;
            }
            case "delete":
            {
                if (parsed.Positionals.Count != 1)
                {
                    return output.UsageError("Usage: tales character roster delete <id|slot> --store <dir>");
                }

                if (!CharacterRoster.TryDelete(entries, parsed.Positionals[0], out StableEntry? removed, out string? err))
                {
                    return output.UsageError(err!);
                }

                CharacterStableStore.Save(store, entries);
                if (output.Json)
                {
                    output.WriteJson(new { ok = true, removed = removed!.Id, count = entries.Count });
                }
                else
                {
                    output.Line($"Deleted {removed!.Name} [{removed.Id}].");
                }

                return TalesCli.Ok;
            }
            case "activate":
            case "deactivate":
            {
                if (parsed.Positionals.Count != 1)
                {
                    return output.UsageError($"Usage: tales character roster {sub} <id|slot> --store <dir>");
                }

                bool targetActive = sub == "activate";
                if (!CharacterRoster.TrySetActive(entries, parsed.Positionals[0], targetActive, out StableEntry? updated, out string? err, maxActive))
                {
                    return output.UsageError(err!);
                }

                CharacterStableStore.Save(store, entries);
                if (output.Json)
                {
                    output.WriteJson(new { ok = true, id = updated!.Id, active = updated.Active, active_count = entries.Count(e => e.Active) });
                }
                else
                {
                    output.Line($"{updated!.Name} [{updated.Id}] is now {(updated.Active ? "active" : "inactive")}.");
                }

                return TalesCli.Ok;
            }
            case "add":
            {
                if (parsed.Positionals.Count != 1 || parsed.Single("--module") is null)
                {
                    return output.UsageError("Usage: tales character roster add <character.json> --module <path> --store <dir> [--active]");
                }

                (ModuleSet set, Character? character, _, int? failure) = LoadCharacter(parsed, output, workingDirectory, domains);
                if (failure is int code)
                {
                    return code;
                }

                StableEntry entry = CharacterRoster.CreateEntry(set, character!, existing: entries) with { Active = parsed.Has("--active") };
                if (!CharacterRoster.TryAdd(entries, entry, out string? err, maxSlots, maxActive))
                {
                    return output.UsageError(err!);
                }

                CharacterStableStore.Save(store, entries);
                if (output.Json)
                {
                    output.WriteJson(new { ok = true, id = entry.Id, name = entry.Name, active = entry.Active, count = entries.Count });
                }
                else
                {
                    output.Line($"Added {entry.Name} [{entry.Id}] to roster ({entries.Count}/{maxSlots}).");
                }

                return TalesCli.Ok;
            }
            case "create":
            {
                if (parsed.Single("--module") is null)
                {
                    return output.UsageError("Usage: tales character roster create --module <path> --store <dir> [--name <name>] [...]");
                }

                ulong seed = 1;
                Dictionary<string, decimal>? attributes = null;
                Dictionary<string, decimal>? bonusAllocations = null;
                Dictionary<string, string>? traits = null;
                Dictionary<string, IReadOnlyDictionary<string, decimal>>? poolAllocations = null;
                List<SkillAllocation>? skillPoints = null;
                string? parseErr = ParseSeed(parsed, ref seed)
                    ?? ParseAttributes(parsed.Single("--attributes"), out attributes)
                    ?? ParseAttributes(parsed.Single("--bonus"), out bonusAllocations)
                    ?? ParseTraits(parsed, out traits)
                    ?? ParsePoolAllocations(parsed, out poolAllocations)
                    ?? ParseSkillPoints(parsed, out skillPoints);
                if (parseErr is not null)
                {
                    return output.UsageError(parseErr);
                }

                ModuleSet set = Load(parsed, workingDirectory, domains);
                if (set.Rules is null || !set.IsValid)
                {
                    return output.ModuleErrors(set);
                }

                string[] classes = parsed.Single("--class")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
                List<string> spellPicks = Values(parsed, "--spell-pick");
                CreationRequest req = new(
                    parsed.Single("--name") ?? "Unnamed",
                    classes.FirstOrDefault(),
                    parsed.Single("--race"),
                    attributes,
                    parsed.Single("--priority")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
                    parsed.Single("--creation"),
                    Features(parsed),
                    AlsoClasses: classes.Skip(1).ToList(),
                    SkillPoints: skillPoints,
                    Traits: traits,
                    BonusAllocations: bonusAllocations,
                    PoolAllocations: poolAllocations,
                    SpellPicks: spellPicks.Count == 0 ? null : spellPicks,
                    Portrait: parsed.Single("--portrait"));

                List<ModuleDiagnostic> problems = [];
                (Character? created, _) = EngineDice.Run(seed, RandomScope, dice =>
                    CharacterRules.Create(set.Rules, Character.StampsOf(set), req, dice, problems));
                if (created is null || problems.Count > 0)
                {
                    return output.Problems(problems);
                }

                StableEntry entry = CharacterRoster.CreateEntry(set, created, existing: entries) with { Active = parsed.Has("--active") };
                if (!CharacterRoster.TryAdd(entries, entry, out string? addErr, maxSlots, maxActive))
                {
                    return output.UsageError(addErr!);
                }

                CharacterStableStore.Save(store, entries);
                if (output.Json)
                {
                    output.WriteJson(new { ok = true, id = entry.Id, name = entry.Name, active = entry.Active, count = entries.Count });
                }
                else
                {
                    output.Line($"Created {entry.Name} [{entry.Id}] in roster ({entries.Count}/{maxSlots}).");
                }

                return TalesCli.Ok;
            }
            case "import":
            {
                if (parsed.Positionals.Count != 1 || parsed.Single("--module") is null)
                {
                    return output.UsageError("Usage: tales character roster import <file> --format <id> --module <path> --store <dir> [--seed <n>] [--active] (--seed defaults to 1)");
                }

                ulong seed = 1;
                if (ParseSeed(parsed, ref seed) is string seedErr)
                {
                    return output.UsageError(seedErr);
                }

                ModuleSet set = Load(parsed, workingDirectory, domains);
                if (set.Rules is null || !set.IsValid)
                {
                    return output.ModuleErrors(set);
                }

                Definition? campaign = set.Rules.OfType(DefinitionTypes.Campaign).FirstOrDefault(definition => definition.Module == set.Root?.Id);
                string sourcePath = Path.GetFullPath(parsed.Positionals[0], workingDirectory);
                string format = parsed.Single("--format") ?? "auto";
                (LegacyCharacterImportResult legacy, _) = EngineDice.Run(seed, RandomScope, dice =>
                    CharacterImport.ImportLegacyFile(sourcePath, format, set, campaign, dice: dice));
                if (!legacy.Succeeded)
                {
                    return output.Problems(legacy.Problems.ToList());
                }

                StableEntry entry = CharacterRoster.CreateEntry(set, legacy.Character!, existing: entries) with { Active = parsed.Has("--active") };
                if (!CharacterRoster.TryAdd(entries, entry, out string? addErr, maxSlots, maxActive))
                {
                    return output.UsageError(addErr!);
                }

                CharacterStableStore.Save(store, entries);
                if (output.Json)
                {
                    output.WriteJson(new { ok = true, id = entry.Id, name = entry.Name, active = entry.Active, count = entries.Count, import_log = legacy.Log });
                }
                else
                {
                    output.Line($"Imported {entry.Name} [{entry.Id}] into roster ({entries.Count}/{maxSlots}).");
                }

                return TalesCli.Ok;
            }
            default:
                return output.UsageError($"Unknown roster subcommand '{sub}'. Use list, create, add, inspect, rename, delete, activate, deactivate, or import.");
        }
    }

    private static (ModuleSet Set, Character? Character, string Path, int? Failure) LoadCharacter(Arguments parsed, Output output, string workingDirectory, DomainRegistry domains)
    {
        string path = Path.GetFullPath(parsed.Positionals[0], workingDirectory);
        ModuleSet set = Load(parsed, workingDirectory, domains);
        if (set.Rules is null || !set.IsValid)
        {
            return (set, null, path, output.ModuleErrors(set));
        }

        List<ModuleDiagnostic> problems = [];
        Character? character = CharacterFile.Read(path, set, problems);
        return character is null ? (set, null, path, output.Problems(problems)) : (set, character, path, null);
    }

    private static ModuleSet Load(Arguments parsed, string workingDirectory, DomainRegistry domains)
    {
        return ModuleSets.Load(
            Path.GetFullPath(parsed.Single("--module")!, workingDirectory),
            parsed.All("--modules").Select(directory => Path.GetFullPath(directory, workingDirectory)).ToList(),
            domains,
            ModuleSets.Extensions(parsed));
    }

    private static int? Save(string path, Character character, Output output)
    {
        try
        {
            File.WriteAllText(path, CharacterFile.ToJson(character));
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return output.Problems([new ModuleDiagnostic("character.write", $"Can't write the character: {exception.Message}", File: path)]);
        }
    }

    private static string? ParseSeed(Arguments parsed, ref ulong seed)
    {
        if (parsed.Single("--seed") is string text && !ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out seed))
        {
            return $"--seed must be a whole number from 0 to {ulong.MaxValue}, but was '{text}'.";
        }

        return null;
    }

    private static string? ParseTerms(Arguments parsed, ref int terms)
    {
        if (parsed.Single("--terms") is not string value)
        {
            return null;
        }

        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out terms) && terms >= 0
            ? null
            : $"--terms must be a nonnegative whole number, but was '{value}'.";
    }

    private static string? ParseAttributes(string? text, out Dictionary<string, decimal>? attributes)
    {
        attributes = null;
        if (text is null)
        {
            return null;
        }

        attributes = [];
        foreach (string pair in text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = pair.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !decimal.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out decimal score))
            {
                return $"--attributes must be <id>=<number> pairs separated by commas, like str=16,dex=12; '{pair}' isn't.";
            }

            if (!attributes.TryAdd(parts[0], score))
            {
                return $"--attributes gives {parts[0]} more than once.";
            }
        }

        return null;
    }

    private static string? ParseTraits(Arguments parsed, out Dictionary<string, string>? traits)
    {
        traits = null;
        List<string> raw = Values(parsed, "--trait");
        if (raw.Count == 0)
        {
            return null;
        }

        traits = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string pair in raw)
        {
            string[] parts = pair.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
            {
                return $"--trait must be <id>=<value> pairs, like gender=female; '{pair}' isn't.";
            }

            traits[parts[0]] = parts[1];
        }

        return null;
    }

    private static string? ParsePoolAllocations(Arguments parsed, out Dictionary<string, IReadOnlyDictionary<string, decimal>>? allocations)
    {
        allocations = null;
        List<string> raw = Values(parsed, "--pool");
        if (raw.Count == 0)
        {
            return null;
        }

        Dictionary<string, Dictionary<string, decimal>> mutable = new(StringComparer.Ordinal);
        foreach (string entry in raw)
        {
            string[] eqParts = entry.Split('=', 2, StringSplitOptions.TrimEntries);
            if (eqParts.Length != 2 || !decimal.TryParse(eqParts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out decimal amount))
            {
                return $"--pool must be <pool>:<skill>=<n> pairs, like weaponry:sword=3; '{entry}' isn't.";
            }

            string[] target = eqParts[0].Split(':', 2, StringSplitOptions.TrimEntries);
            if (target.Length != 2 || string.IsNullOrWhiteSpace(target[0]) || string.IsNullOrWhiteSpace(target[1]))
            {
                return $"--pool must be <pool>:<skill>=<n> pairs, like weaponry:sword=3; '{entry}' isn't.";
            }

            if (!mutable.TryGetValue(target[0], out Dictionary<string, decimal>? poolMap))
            {
                poolMap = new Dictionary<string, decimal>(StringComparer.Ordinal);
                mutable[target[0]] = poolMap;
            }

            poolMap[target[1]] = amount;
        }

        allocations = mutable.ToDictionary(e => e.Key, e => (IReadOnlyDictionary<string, decimal>)e.Value, StringComparer.Ordinal);
        return null;
    }

    /// <summary>"head=braided,outfit=robe" as wardrobe choices by param, or "primary=#5f6e44,glow=#ffaa22" as palette colours by zone.</summary>
    private static Dictionary<string, string> Choices(string? text)
    {
        Dictionary<string, string> choices = [];
        foreach (string pair in List(text ?? ""))
        {
            int equals = pair.IndexOf('=', StringComparison.Ordinal);
            choices[equals < 0 ? pair : pair[..equals]] = equals < 0 ? "" : pair[(equals + 1)..];
        }

        return choices;
    }
}
