using RustyTales.Core.Campaigns;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

/// <summary>Characters' advancement in a campaign: experience awards, levels, milestones, marked-skill improvement and former classes.</summary>
public sealed class Advancement(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    internal void MilestoneCommand(int member, string[] words, DiceRoller dice, List<PlayFact> facts)
    {
        if (member < 1 || member > State.Party.Count)
        {
            facts.Add(new RefusedFact($"{member} is not a party member; members are 1 to {State.Party.Count}."));
            return;
        }

        decimal amount = Rules.Advancement is Definition advancement
            && advancement.Json.TryGetProperty("milestones", out JsonElement milestones)
            && milestones.TryGetProperty("skill_raise", out JsonElement skillRaise)
            ? skillRaise.GetProperty("amount").GetDecimal()
            : 0;
        Dictionary<string, decimal> raises = [];
        List<SkillSwap> swaps = [];
        List<string> features = [];
        for (int index = 0; index < words.Length; index++)
        {
            string option = words[index];
            if (option is "--raise" or "--swap" or "--feature")
            {
                if (++index >= words.Length)
                {
                    facts.Add(new RefusedFact($"{option} needs a comma-separated value."));
                    return;
                }

                foreach (string value in words[index].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (option == "--raise")
                    {
                        raises[value] = amount;
                    }
                    else if (option == "--feature")
                    {
                        features.Add(value);
                    }
                    else
                    {
                        string[] pair = value.Split('=', 2, StringSplitOptions.TrimEntries);
                        if (pair.Length != 2 || pair.Any(string.IsNullOrWhiteSpace))
                        {
                            facts.Add(new RefusedFact($"--swap values must be from=to; got '{value}'."));
                            return;
                        }

                        swaps.Add(new SkillSwap(pair[0], pair[1]));
                    }
                }
            }
            else
            {
                facts.Add(new RefusedFact("milestone takes --raise <id>, --swap <from=to> and --feature <id> options."));
                return;
            }
        }

        List<ModuleDiagnostic> problems = [];
        if (CharacterRules.ApplyMilestone(Rules, State.Party[member - 1], new MilestoneChoices(raises, swaps, features), problems))
        {
            facts.Add(new TextFact($"Milestone choices applied to {State.Party[member - 1].Name}."));
        }
        else
        {
            facts.Add(new RefusedFact(string.Join(" ", problems.Select(problem => problem.Message))));
        }
    }

    internal void ImproveCommand(int member, DiceRoller dice, List<PlayFact> facts)
    {
        if (member < 1 || member > State.Party.Count)
        {
            facts.Add(new RefusedFact($"{member} is not a party member; members are 1 to {State.Party.Count}."));
            return;
        }

        List<ModuleDiagnostic> problems = [];
        List<SkillImprovement> results = CharacterRules.ImproveMarkedSkills(Rules, State.Party[member - 1], dice, problems);
        if (problems.Count > 0)
        {
            facts.Add(new RefusedFact(string.Join(" ", problems.Select(problem => problem.Message))));
        }
        else
        {
            string changes = string.Join(", ", results.Where(result => result.Improved).Select(result => $"{result.Skill} +{result.Amount}"));
            facts.Add(new TextFact(changes.Length == 0 ? "No marked skill improved." : $"Improved: {changes}."));
        }
    }

    /// <summary>The experience event: its amount to the party, shared as a fight's award is unless each is set.</summary>
    internal Definition? Experience(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        if (evt.Json.TryGetProperty("text", out JsonElement said))
        {
            facts.Add(new TextFact(said.GetString()!));
        }

        decimal amount = CampaignRunner.Located(evt, "$.amount", () => runner.Evaluate(evt, "$.amount", dice).Number);
        bool each = evt.Json.TryGetProperty("each", out JsonElement everyone) && everyone.GetBoolean();
        if (runner.PartyMembers.Meant(evt, facts) is not IReadOnlyList<Character> to)
        {
            return runner.Chain.Next(evt, "$.next");
        }

        Award(evt, "$.amount", amount, each, to.Select(_ => true).ToList(), dice, facts, to: to);
        return runner.Chain.Next(evt, "$.next");
    }

    internal Definition? Milestone(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        if (evt.Json.TryGetProperty("text", out JsonElement text))
        {
            facts.Add(new TextFact(text.GetString()!));
        }

        if (runner.PartyMembers.Meant(evt, facts) is not IReadOnlyList<Character> who)
        {
            return null;
        }

        Dictionary<string, decimal> raises = [];
        if (evt.Json.TryGetProperty("raises", out JsonElement givenRaises))
        {
            foreach (JsonProperty entry in givenRaises.EnumerateObject())
            {
                raises[entry.Name] = entry.Value.GetDecimal();
            }
        }

        List<SkillSwap> swaps = [];
        if (evt.Json.TryGetProperty("swaps", out JsonElement givenSwaps))
        {
            for (int index = 0; index < givenSwaps.GetArrayLength(); index++)
            {
                swaps.Add(new SkillSwap(
                    givenSwaps[index].GetProperty("from").GetString()!,
                    givenSwaps[index].GetProperty("to").GetString()!));
            }
        }

        List<string> features = evt.Json.TryGetProperty("features", out JsonElement givenFeatures)
            ? Enumerable.Range(0, givenFeatures.GetArrayLength()).Select(index => Rules.Reference(evt, $"$.features[{index}]").QualifiedId).ToList()
            : [];
        List<string> refused = [];
        foreach (Character character in who)
        {
            List<ModuleDiagnostic> problems = [];
            if (!CharacterRules.ApplyMilestone(Rules, character, new MilestoneChoices(raises, swaps, features), problems))
            {
                refused.Add($"{character.Name}: {string.Join(" ", problems.Select(problem => problem.Message))}");
            }
        }

        if (refused.Count > 0)
        {
            facts.Add(new RefusedFact(string.Join(" ", refused)));
        }
        else
        {
            facts.Add(new TextFact($"Milestone choices applied to {string.Join(", ", who.Select(character => character.Name))}."));
        }

        return runner.Chain.Next(evt, "$.next");
    }

    internal Definition? Improve(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        if (evt.Json.TryGetProperty("text", out JsonElement text))
        {
            facts.Add(new TextFact(text.GetString()!));
        }

        if (runner.PartyMembers.Meant(evt, facts) is not IReadOnlyList<Character> who)
        {
            return null;
        }

        List<string> improved = [];
        List<string> refused = [];
        foreach (Character character in who)
        {
            List<ModuleDiagnostic> problems = [];
            List<SkillImprovement> results = CharacterRules.ImproveMarkedSkills(Rules, character, dice, problems);
            improved.AddRange(results.Where(result => result.Improved).Select(result => $"{character.Name}: {result.Skill} +{result.Amount}"));
            refused.AddRange(problems.Select(problem => $"{character.Name}: {problem.Message}"));
        }

        if (refused.Count > 0)
        {
            facts.Add(new RefusedFact(string.Join(" ", refused)));
        }
        else
        {
            facts.Add(new TextFact(improved.Count == 0 ? "No marked skill improved." : $"Improved: {string.Join(", ", improved)}."));
        }

        return runner.Chain.Next(evt, "$.next");
    }

    /// <summary>
    /// Gives experience to the player's party, or to those of <paramref name="to"/> who have progression: the whole amount to each (an event's
    /// each, or experience_to "each"), or an even share (rounding down) to
    /// those the ruleset's experience_to names
    /// (<paramref name="standing"/> for survivors). Levels that need no
    /// choice come at once; the others wait for a level command.
    /// </summary>
    internal void Award(Definition owner, string path, decimal amount, bool each, List<bool> standing, DiceRoller dice, List<PlayFact> facts, string? distributionSource = null, IReadOnlyList<Character>? to = null)
    {
        string source = owner.Type == DefinitionTypes.Event
            && owner.Json.TryGetProperty("kind", out JsonElement kindEl)
            && kindEl.ValueKind == JsonValueKind.String
            ? kindEl.GetString()!
            : owner.Type.Name;
        AwardFromSource(owner, path, source, amount, each, standing, dice, facts, distributionSource, to);
    }

    internal void AwardFromSource(Definition owner, string path, string source, decimal amount, bool each, List<bool> standing, DiceRoller dice, List<PlayFact> facts, string? distributionSource = null, IReadOnlyList<Character>? to = null)
    {
        IReadOnlyList<Character> earners = to ?? State.Party;
        bool players = earners.All(State.Party.Contains);
        if (!players)
        {
            // Those who can't advance take no share.
            List<(Character Who, bool Stands)> able = [.. earners.Select((who, index) => (who, standing[index])).Where(entry => CanAdvance(entry.who))];
            earners = [.. able.Select(entry => entry.Who)];
            standing = [.. able.Select(entry => entry.Stands)];
            if (earners.Count == 0)
            {
                return;
            }
        }

        decimal? xpMult = Rules.Domains.Ask(
            RustyTales.Sdk.RpgHooks.ProgressionXpMultiplier,
            new CampaignContext(runner, dice, facts),
            new RustyTales.Sdk.ProgressionXpMultiplierQuery(source, amount, each))?.Multiplier;
        if (xpMult is decimal factor)
        {
            amount = decimal.Floor(checked(amount * Math.Max(0m, factor)));
        }

        // A keyed xp modifier rounds its result down, as the hook's multiplier does; without one the award stands.
        decimal modified = ModifiersDomain.Apply(State.Domains, ModifiersDomain.Xp, amount, source);
        if (modified != amount)
        {
            amount = decimal.Floor(modified);
        }

        string? split = Rules.Advancement?.Json.TryGetProperty("experience_to", out JsonElement how) == true ? how.GetString() : null;
        each = each || split == "each";
        bool toParty = split == "party";

        List<decimal>? customShares = ResolveXpDistribution(earners, distributionSource ?? source, amount, each, standing, dice, facts);
        if (customShares is not null)
        {
            List<(string Who, decimal Share, bool Forfeited)> shareFacts = [];
            for (int index = 0; index < earners.Count; index++)
            {
                decimal memberShare = index < customShares.Count ? Math.Max(0m, customShares[index]) : 0m;
                if (memberShare > 0m)
                {
                    shareFacts.Add((earners[index].Name, memberShare, earners[index].ForfeitsExperience));
                }
            }

            facts.Add(new ExperienceFact(shareFacts, PartyName(earners, players)));
            for (int index = 0; index < earners.Count; index++)
            {
                decimal memberShare = index < customShares.Count ? Math.Max(0m, customShares[index]) : 0m;
                if (memberShare > 0m)
                {
                    Earn(owner, path, earners[index], memberShare, dice, facts);
                }
            }

            return;
        }

        List<int> sharing = Enumerable.Range(0, earners.Count).Where(index => each || toParty || standing[index]).ToList();
        if (sharing.Count == 0)
        {
            facts.Add(new ExperienceFact([], PartyName(earners, players)));
            return;
        }

        decimal share = each ? amount : decimal.Floor(amount / sharing.Count);
        facts.Add(new ExperienceFact(sharing.Select(index => (earners[index].Name, share, earners[index].ForfeitsExperience)).ToList(), PartyName(earners, players)));
        foreach (int index in sharing)
        {
            Earn(owner, path, earners[index], share, dice, facts);
        }
    }

    /// <summary>
    /// Gives <paramref name="character"/> its share of an award and the levels that reaches: one of the player's takes
    /// those that need no choice, and anyone else takes each as its plan has it.
    /// </summary>
    private void Earn(Definition owner, string path, Character character, decimal share, DiceRoller dice, List<PlayFact> facts)
    {
        int member = State.Party.IndexOf(character) + 1;
        int before = dice.Rolls.Count;
        CharacterRules.LevelHooks hooks = Hooks(character, trained: false, dice, facts);
        List<ModuleDiagnostic> problems = [];
        List<LevelGain> gains = CampaignRunner.Located(owner, path, () =>
        {
            if (member > 0)
            {
                return CharacterRules.Award(Rules, character, share, dice, hooks);
            }

            if (character.ForfeitsExperience || Rules.AdvancementKind != "experience")
            {
                return [];
            }

            return runner.Fights.InTrueForm(character, () =>
            {
                CharacterRules.Earn(Rules, character, share);
                return LevelPlan.Take(Rules, character, dice, problems, hooks);
            });
        });
        ReportLevels(character, member, gains, before, dice, facts);
        if (member > 0 && gains.Count > 0)
        {
            BeginAdvancementSteps(character, gains, trained: false, preSuppliedChoices: null, dice, facts);
        }

        ReportUntaken(character, problems, facts);
    }

    /// <summary>Gives <paramref name="character"/> levels outright (the alter_level operation). Returns how many it could take.</summary>
    internal int GiveLevels(Character character, int count, DiceRoller dice, List<PlayFact> facts)
    {
        int member = State.Party.IndexOf(character) + 1;
        List<ModuleDiagnostic> problems = [];
        int given = LevelPlan.Give(Rules, character, count, chooses: member > 0, dice, problems, Hooks(character, trained: false, dice, facts));
        ReportLevels(character, member, [], dice.Rolls.Count, dice, facts);
        ReportUntaken(character, problems, facts);
        return given;
    }

    /// <summary>Says why someone no player controls didn't take a level they have earned.</summary>
    private static void ReportUntaken(Character character, List<ModuleDiagnostic> problems, List<PlayFact> facts)
    {
        if (problems.Count > 0)
        {
            facts.Add(new TextFact($"{character.Name} doesn't take level {character.Level + 1}: {string.Join(" ", problems.Select(problem => problem.Message))}"));
        }
    }

    private List<decimal>? ResolveXpDistribution(IReadOnlyList<Character> earners, string source, decimal amount, bool each, List<bool> standing, DiceRoller dice, List<PlayFact> facts)
    {
        List<string> members = earners.Select(c => c.Id).ToList();
        List<string> survivors = [];
        List<string> nonSurvivors = [];
        for (int index = 0; index < earners.Count; index++)
        {
            if (index < standing.Count && standing[index])
            {
                survivors.Add(earners[index].Id);
            }
            else
            {
                nonSurvivors.Add(earners[index].Id);
            }
        }

        string? json = Rules.Domains.Ask(
            RustyTales.Sdk.RpgHooks.ProgressionXpDistribute,
            new CampaignContext(runner, dice, facts),
            new RustyTales.Sdk.ProgressionXpDistributeQuery(
                source,
                amount,
                each,
                earners.Count,
                survivors.Count,
                nonSurvivors.Count,
                members,
                survivors,
                nonSurvivors))?.SharesJson;
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            facts.Add(new TextFact("Warning: progression.xp_distribute returned invalid JSON; falling back to default XP split."));
            return null;
        }

        using (doc)
        {
            List<decimal> result = Enumerable.Repeat(0m, earners.Count).ToList();
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                int idx = 0;
                foreach (JsonElement item in doc.RootElement.EnumerateArray())
                {
                    if (idx >= result.Count)
                    {
                        break;
                    }

                    if (item.ValueKind == JsonValueKind.Number && item.TryGetDecimal(out decimal val))
                    {
                        result[idx] = Math.Max(0m, val);
                    }

                    idx++;
                }

                return result;
            }

            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetDecimal(out decimal val))
                    {
                        continue;
                    }

                    int member = earners.Select(character => character.Id).ToList().IndexOf(prop.Name);
                    if (member < 0)
                    {
                        facts.Add(new TextFact($"Warning: progression.xp_distribute gave experience to '{prop.Name}', but {ScriptMembers.Unknown([.. earners], prop.Name, "active party member")}"));
                        continue;
                    }

                    result[member] = Math.Max(0m, val);
                }

                return result;
            }

            return null;
        }
    }

    /// <summary>Whether <paramref name="who"/> has progression, so experience is any use to them.</summary>
    private static bool CanAdvance(Character who) => who.Template is not Definition template || template.TryGet("progression", out _);

    /// <summary>What the other party that earns is called, or null for the player's.</summary>
    private static string? PartyName(IReadOnlyList<Character> earners, bool players) => players ? null : earners[0].Party?.Name;

    /// <summary>
    /// Who earns for beating someone in the area the player's party is in: the party of whoever did it, or they alone,
    /// or the player's party when nobody did.
    /// </summary>
    internal IReadOnlyList<Character> EarnersFor(Character? by) =>
        by is null || State.Party.Contains(by) ? State.Party : by.Party is CharacterParty party ? [.. party.Members] : [by];

    /// <summary>What the campaign's hooks do as <paramref name="character"/> takes a level.</summary>
    private CharacterRules.LevelHooks Hooks(Character character, bool trained, DiceRoller dice, List<PlayFact> facts)
    {
        bool before = Rules.Domains.HasEventListeners(RustyTales.Sdk.RpgHooks.AdvancementBeforeLevelUp, Rules.Scripts);
        bool points = Rules.Domains.HasHookHandlers(RustyTales.Sdk.RpgHooks.AdvancementLevelHp, Rules.Scripts);
        return new CharacterRules.LevelHooks(
            gain => RaiseLevelUp(character, gain, trained, dice, facts),
            before ? level => RaiseBeforeLevelUp(character, level, trained, dice, facts) : null,
            points ? request => ResolveLevelHp(character, request, trained, dice, facts) : null,
            before || points ? () => CapturePreLevelRollback(character, facts) : null);
    }

    /// <summary>
    /// Captures script, variable, map/bitset, and extra character state modified by pre-level hooks so a
    /// refused level (for example missing --feature or --boosts) leaves zero leaked script effects (R12021-3).
    /// </summary>
    private Action CapturePreLevelRollback(Character character, List<PlayFact> facts)
    {
        int factCount = facts.Count;

        // 1) Snapshot script state (module fields/timers and behavior instance fields/timers).
        RustyTales.Sdk.Scripts.ScriptState? scriptState = State.Domains.Find(RustyTales.Sdk.Scripts.ScriptsSection.Instance);
        Dictionary<string, (Dictionary<string, JsonElement> Fields, List<RustyTales.Sdk.Scripts.ScriptTimer> Timers)>? savedModules = null;
        Dictionary<string, Dictionary<string, (Dictionary<string, JsonElement> Fields, List<RustyTales.Sdk.Scripts.ScriptTimer> Timers)>>? savedBehaviors = null;
        if (scriptState is not null)
        {
            savedModules = new(StringComparer.Ordinal);
            foreach ((string modId, RustyTales.Sdk.Scripts.ModuleScriptState mod) in scriptState.Modules)
            {
                savedModules[modId] = (
                    mod.Fields.ToDictionary(kv => kv.Key, kv => kv.Value.Clone(), StringComparer.Ordinal),
                    [.. mod.Timers]);
            }

            savedBehaviors = new(StringComparer.Ordinal);
            foreach ((string owner, SortedDictionary<string, RustyTales.Sdk.Scripts.BehaviorInstanceState> byBehavior) in scriptState.Behaviors)
            {
                Dictionary<string, (Dictionary<string, JsonElement>, List<RustyTales.Sdk.Scripts.ScriptTimer>)> copy = new(StringComparer.Ordinal);
                foreach ((string behId, RustyTales.Sdk.Scripts.BehaviorInstanceState inst) in byBehavior)
                {
                    copy[behId] = (
                        inst.Fields.ToDictionary(kv => kv.Key, kv => kv.Value.Clone(), StringComparer.Ordinal),
                        [.. inst.Timers]);
                }

                savedBehaviors[owner] = copy;
            }
        }

        // 2) Snapshot campaign/area/faction variables, maps, and bitsets.
        VariableValues values = State.Values;
        Dictionary<string, RustyTales.Kernel.Expressions.Value> savedCampaignVars = new(values.Campaign, StringComparer.Ordinal);
        Dictionary<string, Dictionary<string, RustyTales.Kernel.Expressions.Value>> savedAreaVars = values.Areas.ToDictionary(
            kv => kv.Key,
            kv => new Dictionary<string, RustyTales.Kernel.Expressions.Value>(kv.Value, StringComparer.Ordinal),
            StringComparer.Ordinal);
        Dictionary<string, Dictionary<string, decimal>> savedCampaignMaps = CloneMaps(values.CampaignMaps);
        Dictionary<string, Dictionary<string, Dictionary<string, decimal>>> savedAreaMaps = values.AreaMaps.ToDictionary(kv => kv.Key, kv => CloneMaps(kv.Value), StringComparer.Ordinal);
        Dictionary<string, Dictionary<string, Dictionary<string, decimal>>> savedFactionMaps = values.FactionMaps.ToDictionary(kv => kv.Key, kv => CloneMaps(kv.Value), StringComparer.Ordinal);
        Dictionary<string, HashSet<int>> savedCampaignBits = CloneBitsets(values.CampaignBitsets);
        Dictionary<string, Dictionary<string, HashSet<int>>> savedAreaBits = values.AreaBitsets.ToDictionary(kv => kv.Key, kv => CloneBitsets(kv.Value), StringComparer.Ordinal);
        Dictionary<string, Dictionary<string, HashSet<int>>> savedFactionBits = values.FactionBitsets.ToDictionary(kv => kv.Key, kv => CloneBitsets(kv.Value), StringComparer.Ordinal);

        // 3) Snapshot EVERY active party member (plus advancing character if outside party) via Character.Copy()
        //    so pre-level hooks that heal or mutate another party member also roll back cleanly on refusal (R12021-3).
        List<(Character Live, Character Saved)> savedMembers = State.Party.Select(memberChar => (memberChar, memberChar.Copy())).ToList();
        if (!savedMembers.Any(entry => ReferenceEquals(entry.Live, character)))
        {
            savedMembers.Add((character, character.Copy()));
        }

        return () =>
        {
            // What the hooks did is undone, but a script that failed still says so.
            List<PlayFact> failures = facts.Skip(factCount).Where(fact => fact is RustyTales.Sdk.Scripts.ScriptFailedFact).ToList();
            facts.RemoveRange(factCount, facts.Count - factCount);
            facts.AddRange(failures);

            if (scriptState is not null && savedModules is not null && savedBehaviors is not null)
            {
                scriptState.Modules.Clear();
                foreach ((string modId, (Dictionary<string, JsonElement> fields, List<RustyTales.Sdk.Scripts.ScriptTimer> timers)) in savedModules)
                {
                    RustyTales.Sdk.Scripts.ModuleScriptState mod = scriptState.Of(modId);
                    foreach ((string k, JsonElement v) in fields)
                    {
                        mod.Fields[k] = v.Clone();
                    }

                    mod.Timers.AddRange(timers);
                }

                scriptState.Behaviors.Clear();
                foreach ((string owner, Dictionary<string, (Dictionary<string, JsonElement> Fields, List<RustyTales.Sdk.Scripts.ScriptTimer> Timers)> byBeh) in savedBehaviors)
                {
                    foreach ((string behId, (Dictionary<string, JsonElement> fields, List<RustyTales.Sdk.Scripts.ScriptTimer> timers)) in byBeh)
                    {
                        RustyTales.Sdk.Scripts.BehaviorInstanceState inst = scriptState.InstanceOf(owner, behId);
                        foreach ((string k, JsonElement v) in fields)
                        {
                            inst.Fields[k] = v.Clone();
                        }

                        inst.Timers.AddRange(timers);
                    }
                }
            }

            values.Campaign.Clear();
            foreach ((string k, RustyTales.Kernel.Expressions.Value v) in savedCampaignVars)
            {
                values.Campaign[k] = v;
            }

            values.Areas.Clear();
            foreach ((string area, Dictionary<string, RustyTales.Kernel.Expressions.Value> areaMap) in savedAreaVars)
            {
                values.Areas[area] = new Dictionary<string, RustyTales.Kernel.Expressions.Value>(areaMap, StringComparer.Ordinal);
            }

            RestoreMaps(values.CampaignMaps, savedCampaignMaps);
            values.AreaMaps.Clear();
            foreach ((string area, Dictionary<string, Dictionary<string, decimal>> m) in savedAreaMaps)
            {
                Dictionary<string, SortedDictionary<string, decimal>> restored = new(StringComparer.Ordinal);
                RestoreMaps(restored, m);
                values.AreaMaps[area] = restored;
            }

            values.FactionMaps.Clear();
            foreach ((string faction, Dictionary<string, Dictionary<string, decimal>> m) in savedFactionMaps)
            {
                Dictionary<string, SortedDictionary<string, decimal>> restored = new(StringComparer.Ordinal);
                RestoreMaps(restored, m);
                values.FactionMaps[faction] = restored;
            }

            RestoreBitsets(values.CampaignBitsets, savedCampaignBits);
            values.AreaBitsets.Clear();
            foreach ((string area, Dictionary<string, HashSet<int>> b) in savedAreaBits)
            {
                Dictionary<string, SortedSet<int>> restored = new(StringComparer.Ordinal);
                RestoreBitsets(restored, b);
                values.AreaBitsets[area] = restored;
            }

            values.FactionBitsets.Clear();
            foreach ((string faction, Dictionary<string, HashSet<int>> b) in savedFactionBits)
            {
                Dictionary<string, SortedSet<int>> restored = new(StringComparer.Ordinal);
                RestoreBitsets(restored, b);
                values.FactionBitsets[faction] = restored;
            }

            foreach ((Character live, Character savedChar) in savedMembers)
            {
                savedChar.CopyInto(live);
            }
        };
    }

    private static Dictionary<string, Dictionary<string, decimal>> CloneMaps(IDictionary<string, SortedDictionary<string, decimal>> source) =>
        source.ToDictionary(kv => kv.Key, kv => new Dictionary<string, decimal>(kv.Value, StringComparer.Ordinal), StringComparer.Ordinal);

    private static void RestoreMaps(IDictionary<string, SortedDictionary<string, decimal>> target, Dictionary<string, Dictionary<string, decimal>> snapshot)
    {
        target.Clear();
        foreach ((string mapName, Dictionary<string, decimal> entries) in snapshot)
        {
            target[mapName] = new SortedDictionary<string, decimal>(entries, StringComparer.Ordinal);
        }
    }

    private static Dictionary<string, HashSet<int>> CloneBitsets(IDictionary<string, SortedSet<int>> source) =>
        source.ToDictionary(kv => kv.Key, kv => new HashSet<int>(kv.Value), StringComparer.Ordinal);

    private static void RestoreBitsets(IDictionary<string, SortedSet<int>> target, Dictionary<string, HashSet<int>> snapshot)
    {
        target.Clear();
        foreach ((string name, HashSet<int> bits) in snapshot)
        {
            target[name] = new SortedSet<int>(bits);
        }
    }

    internal void RaiseBeforeLevelUp(Character character, CharacterRules.BeforeLevelUp beforeLevel, bool trained, DiceRoller dice, List<PlayFact> facts)
    {
        Rules.Domains.Raise(
            RustyTales.Sdk.RpgHooks.AdvancementBeforeLevelUp,
            new CampaignContext(runner, dice, facts),
            new RustyTales.Sdk.AdvancementBeforeLevelUpRaised(
                character.Id,
                character.Name,
                beforeLevel.Class?.QualifiedId ?? "",
                beforeLevel.CurrentLevel,
                beforeLevel.NextLevel,
                beforeLevel.CurrentClassLevel,
                beforeLevel.NextClassLevel,
                trained));
    }

    internal CharacterRules.LevelHp? ResolveLevelHp(Character character, CharacterRules.LevelHpRequest request, bool trained, DiceRoller dice, List<PlayFact> facts)
    {
        if (!Rules.Domains.HasHookHandlers(RustyTales.Sdk.RpgHooks.AdvancementLevelHp, Rules.Scripts))
        {
            return null;
        }

        bool claimed = Rules.Domains.TryAsk(
            RustyTales.Sdk.RpgHooks.AdvancementLevelHp,
            new CampaignContext(runner, dice, facts),
            new RustyTales.Sdk.AdvancementLevelHpQuery(
                character.Id,
                character.Name,
                request.Class?.QualifiedId ?? "",
                request.Level,
                request.ClassLevel,
                trained),
            out RustyTales.Sdk.AdvancementLevelHpAnswer? answer);
        if (claimed && answer is null)
        {
            return CharacterRules.LevelHp.Failed;
        }

        string? raw = answer?.Payload;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string trimmed = raw.Trim();
        if (decimal.TryParse(trimmed, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out decimal plainKept))
        {
            return new CharacterRules.LevelHp(plainKept);
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind == JsonValueKind.Number && doc.RootElement.TryGetDecimal(out decimal numKept))
            {
                return new CharacterRules.LevelHp(numKept);
            }

            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("bonus", out _) || doc.RootElement.TryGetProperty("hp_bonus", out _))
                {
                    facts.Add(new TextFact("Warning: advancement.level_hp does not accept 'bonus'/'hp_bonus' (dynamic class hp_bonus applies separately via Evaluator.LevelBonus); return only { kept } or { hp_gain }; falling back to default class HP expression."));
                    return null;
                }

                if (doc.RootElement.TryGetProperty("kept", out JsonElement keptEl))
                {
                    if (keptEl.ValueKind != JsonValueKind.Number || !keptEl.TryGetDecimal(out decimal k))
                    {
                        facts.Add(new TextFact("Warning: advancement.level_hp 'kept' must be a finite number; falling back to default class HP expression."));
                        return null;
                    }

                    return new CharacterRules.LevelHp(k);
                }

                if (doc.RootElement.TryGetProperty("hp_gain", out JsonElement gainEl))
                {
                    if (gainEl.ValueKind != JsonValueKind.Number || !gainEl.TryGetDecimal(out decimal g))
                    {
                        facts.Add(new TextFact("Warning: advancement.level_hp 'hp_gain' must be a finite number; falling back to default class HP expression."));
                        return null;
                    }

                    return new CharacterRules.LevelHp(g);
                }

                facts.Add(new TextFact("Warning: advancement.level_hp object must specify numeric 'kept' or 'hp_gain'; falling back to default class HP expression."));
                return null;
            }
        }
        catch (JsonException)
        {
            // Fall through to warning below.
        }

        facts.Add(new TextFact("Warning: advancement.level_hp returned invalid JSON; expected a number or { kept | hp_gain }; falling back to default class HP expression."));
        return null;
    }

    internal void RaiseLevelUp(Character character, LevelGain gain, bool trained, DiceRoller dice, List<PlayFact> facts)
    {
        int classLevel = gain.Class is not null
            ? character.ClassLevels().GetValueOrDefault(gain.Class)
            : 0;
        Rules.Domains.Raise(
            RustyTales.Sdk.RpgHooks.AdvancementLevelUp,
            new CampaignContext(runner, dice, facts),
            new RustyTales.Sdk.AdvancementLevelUpRaised(
                character.Id,
                character.Name,
                gain.Class?.QualifiedId ?? "",
                gain.Level,
                classLevel,
                gain.Amount,
                trained));
    }

    /// <summary>
    /// Whether a trained level could be taken now with these choices, reporting why not. Nothing changes and no
    /// hook is asked: they have their say when the level is taken, at the end of the lesson.
    /// </summary>
    internal bool CanLevel(int member, string[] options, DiceRoller dice, List<PlayFact> facts) =>
        Level(member, options, dice.Keyed(State.Seed, "tales.training.check"), facts, trained: true, tryOnly: true);

    /// <summary>The level command: takes the levels a character has the experience for, with the choices they need.</summary>
    internal bool Level(int member, string[] options, DiceRoller dice, List<PlayFact> facts, bool trained = false, bool ignoreTraining = false, bool tryOnly = false)
    {
        if (member < 1 || member > State.Party.Count)
        {
            facts.Add(new RefusedFact($"{member} is not a party member; members are 1 to {State.Party.Count}."));
            return false;
        }

        if (CharacterRules.RequiresTraining(Rules) && !trained && !ignoreTraining)
        {
            facts.Add(new RefusedFact("This ruleset requires training; use train <member> at a training event."));
            return false;
        }

        Dictionary<string, string> given = [];
        Dictionary<string, string> stepChoices = new(StringComparer.Ordinal);
        for (int index = 0; index < options.Length; index++)
        {
            if (options[index] == "--choice")
            {
                if (index + 1 >= options.Length)
                {
                    facts.Add(new RefusedFact("--choice needs a <step>=<option-id> pair."));
                    return false;
                }

                string rawPair = options[++index];
                int eq = rawPair.IndexOf('=');
                if (eq <= 0 || eq >= rawPair.Length - 1)
                {
                    facts.Add(new RefusedFact($"--choice must be <step>=<option-id>; got '{rawPair}'."));
                    return false;
                }

                stepChoices[rawPair[..eq].Trim()] = rawPair[(eq + 1)..].Trim();
                continue;
            }

            if (options[index] is not ("--class" or "--feature" or "--boosts") || index + 1 >= options.Length || given.ContainsKey(options[index]))
            {
                facts.Add(new RefusedFact($"level takes a member number, then --class <id>, --feature <id>,..., --boosts <id>,... and optional --choice <step>=<id>."));
                return false;
            }

            given[options[index]] = options[++index];
        }

        Character character = tryOnly ? State.Party[member - 1].Copy() : State.Party[member - 1];
        string? nextClass = given.GetValueOrDefault("--class");
        if (nextClass is null && !CharacterRules.ReadyToLevel(Rules, character))
        {
            facts.Add(new RefusedFact($"{character.Name} doesn't have the experience for another level."));
            return false;
        }

        static List<string>? List(string? text) => text?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        List<ModuleDiagnostic> problems = [];
        int before = dice.Rolls.Count;
        if (runner.Fights.InTrueForm(character, () => CharacterRules.AddExperience(
            Rules,
            character,
            0,
            dice,
            problems,
            nextClass,
            List(given.GetValueOrDefault("--feature")),
            List(given.GetValueOrDefault("--boosts")),
            trained: trained || ignoreTraining,
            oneLevel: trained,
            hooks: tryOnly ? null : Hooks(character, trained, dice, facts))) is not List<LevelGain> gains)
        {
            facts.Add(new RefusedFact(string.Join(" ", problems.Select(problem => problem.Message))));
            return false;
        }

        if (gains.Count == 0)
        {
            facts.Add(new RefusedFact(problems.Count > 0
                ? string.Join(" ", problems.Select(problem => problem.Message))
                : $"{character.Name} has no level available with those choices."));
            return false;
        }

        if (!tryOnly)
        {
            ReportLevels(character, member, gains, before, dice, facts);
            BeginAdvancementSteps(character, gains, trained, stepChoices.Count > 0 ? stepChoices : null, dice, facts);
        }

        if (problems.Count > 0)
        {
            facts.Add(new RefusedFact(string.Join(" ", problems.Select(problem => problem.Message))));
            return false;
        }

        return true;
    }

    /// <summary>Applies all due levels across every ready party member in deterministic 1..N order.</summary>
    internal int AdvanceAll(DiceRoller dice, List<PlayFact> facts, bool ignoreTraining = false)
    {
        if (CharacterRules.RequiresTraining(Rules) && !ignoreTraining)
        {
            facts.Add(new RefusedFact("This ruleset requires training; use train <member> at a training event."));
            return 0;
        }

        int totalGained = 0;
        for (int index = 0; index < State.Party.Count; index++)
        {
            Character character = State.Party[index];
            if (!CharacterRules.ReadyToLevel(Rules, character))
            {
                continue;
            }

            int member = index + 1;
            int before = dice.Rolls.Count;
            List<ModuleDiagnostic> problems = [];
            List<LevelGain>? gains = runner.Fights.InTrueForm(character, () => CharacterRules.AddExperience(
                Rules,
                character,
                0,
                dice,
                problems,
                trained: ignoreTraining,
                oneLevel: false,
                hooks: Hooks(character, trained: false, dice, facts)));
            if (gains is null)
            {
                facts.Add(new RefusedFact(string.Join(" ", problems.Select(problem => problem.Message))));
                continue;
            }

            if (gains.Count > 0)
            {
                totalGained += gains.Count;
                ReportLevels(character, member, gains, before, dice, facts);
                BeginAdvancementSteps(character, gains, trained: false, preSuppliedChoices: null, dice, facts);
            }

            if (problems.Count > 0)
            {
                facts.Add(new RefusedFact(string.Join(" ", problems.Select(problem => problem.Message))));
            }
        }

        if (totalGained == 0)
        {
            facts.Add(new TextFact("No party member is ready to advance a level."));
        }

        return totalGained;
    }

    /// <summary>
    /// Changes a party member's class back to level 1 of another, asking class_change_check
    /// first and raising class_changed after. With a <paramref name="trainer"/> the party
    /// pays it the ruleset's reclass cost.
    /// </summary>
    internal bool ChangeClass(int member, string classId, ChangeClassOptions? options, DiceRoller dice, List<PlayFact> facts, Definition? trainer = null)
    {
        if (member < 1 || member > State.Party.Count)
        {
            facts.Add(new RefusedFact($"{member} is not a party member; members are 1 to {State.Party.Count}."));
            return false;
        }

        if (Rules.Find(DefinitionTypes.Class, classId, out string? problem) is not Definition newClass)
        {
            facts.Add(new RefusedFact(problem ?? $"There is no class '{classId}'."));
            return false;
        }

        Character character = State.Party[member - 1];
        if (RefusesClassChange(member, character.Class, newClass, promotion: false, dice, facts))
        {
            return false;
        }

        Definition? currency = null;
        decimal price = 0;
        if (trainer is not null && Rules.Advancement is Definition advancement
            && advancement.Json.TryGetProperty("reclass", out JsonElement reclass) && reclass.TryGetProperty("cost", out _))
        {
            currency = Rules.Reference(advancement, "$.reclass.currency");
            price = runner.Temple.ServicePrice(advancement, "$.reclass.cost", character);
            if (!runner.Temple.CanPay(trainer, $"Reclass to {newClass.Name}", currency, price, facts))
            {
                return false;
            }
        }

        options ??= new ChangeClassOptions();
        int before = dice.Rolls.Count;
        List<ModuleDiagnostic> problems = [];
        ReclassResult? result = runner.Fights.InTrueForm(character, () => CharacterMutations.ChangeClass(
            Rules,
            character,
            newClass,
            runner.Packs.Shared ? State.Inventory : null,
            dice,
            problems,
            options,
            runner.Packs.Columns,
            runner.Packs.Spaces));
        if (result is null)
        {
            facts.Add(new RefusedFact(string.Join(" ", problems.Select(item => item.Message))));
            return false;
        }

        if (currency is not null && price > 0)
        {
            CurrencyLedger.Pay(State.Party, currency.Id, price, Rules.CurrencyExchange);
        }

        List<Definition> unequipped = [.. result.Unequipped];
        ClassChanged(member, result.PreviousClass, result.NewClass, result.PreviousLevel, result.PreviousExperience, promotion: false, unequipped, options.ForceUnequipCursed, dice, facts);
        facts.Add(new ReclassFact(
            member,
            character.Name,
            result.PreviousClass,
            result.NewClass,
            result.PreviousLevel,
            result.AgeAdded,
            result.NewAge,
            unequipped)
        {
            Rolls = dice.Rolls.Skip(before).ToList(),
        });
        return true;
    }

    /// <summary>Whether a class_change_check hook refuses the change; its reason is then in <paramref name="facts"/>.</summary>
    internal bool RefusesClassChange(int member, Definition? from, Definition to, bool promotion, DiceRoller dice, List<PlayFact> facts)
    {
        Character character = State.Party[member - 1];
        string? refusal = Rules.Domains.Ask(
            RustyTales.Sdk.RpgHooks.AdvancementClassChangeCheck,
            new CampaignContext(runner, dice, facts),
            new RustyTales.Sdk.AdvancementClassChangeCheckQuery(
                character.Id,
                character.Name,
                from?.QualifiedId ?? "",
                to.QualifiedId,
                character.Level,
                character.Experience,
                promotion))?.Refusal;
        if (string.IsNullOrWhiteSpace(refusal))
        {
            return false;
        }

        facts.Add(new RefusedFact(refusal));
        return true;
    }

    /// <summary>
    /// Ends every change of class: raises class_changed, then stows the gear the character
    /// can't wear any more, adding it to <paramref name="unequipped"/>. The stowing comes
    /// second because a handler may lower scores the gear needs.
    /// </summary>
    internal void ClassChanged(
        int member,
        Definition from,
        Definition to,
        int previousLevel,
        decimal previousExperience,
        bool promotion,
        List<Definition> unequipped,
        bool forceUnequipCursed,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        Character character = State.Party[member - 1];
        Rules.Domains.Raise(
            RustyTales.Sdk.RpgHooks.AdvancementClassChanged,
            new CampaignContext(runner, dice, facts),
            new RustyTales.Sdk.AdvancementClassChangedRaised(
                character.Id,
                character.Name,
                from.QualifiedId,
                to.QualifiedId,
                previousLevel,
                previousExperience,
                unequipped.Select(item => item.QualifiedId).ToList(),
                promotion));
        ReconcileIneligibleEquipment(character, unequipped, forceUnequipCursed);
    }

    private void ReconcileIneligibleEquipment(Character character, List<Definition> unequipped, bool forceUnequipCursed)
    {
        Pack destination = runner.Packs.Shared ? State.Inventory : character.Pack;
        List<Definition> added = [];
        for (int idx = character.Equipment.Count - 1; idx >= 0; idx--)
        {
            ItemCopy copy = character.Equipment.CopyAt(idx);
            if (CharacterRules.EquipmentProblem(Rules, character, copy) is not null)
            {
                if (copy.Cursed && !forceUnequipCursed)
                {
                    continue;
                }

                character.Equipment.RemoveAt(idx);
                destination.AddRect(copy, runner.Packs.Columns, runner.Packs.Spaces);
                added.Add(copy.Item);
            }
        }

        added.Reverse();
        unequipped.AddRange(added);
    }

    /// <summary>The change_class event kind: changes one or all members' class outside a training hall.</summary>
    internal Definition? ChangeClassEvent(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        if (evt.Json.TryGetProperty("text", out JsonElement text))
        {
            facts.Add(new TextFact(text.GetString()!));
        }

        if (!runner.PartyMembers.Members(evt, out List<int> members, facts))
        {
            return null;
        }

        string classId = Rules.Reference(evt, "$.class").QualifiedId;
        bool? keepHp = evt.Json.TryGetProperty("keep_hp", out JsonElement kh) ? kh.GetBoolean() : null;
        bool? keepSpells = evt.Json.TryGetProperty("keep_spells", out JsonElement ks) ? ks.GetBoolean() : null;
        bool resetXp = !evt.Json.TryGetProperty("reset_xp", out JsonElement rx) || rx.GetBoolean();
        bool forceUnequip = evt.Json.TryGetProperty("force_unequip_cursed", out JsonElement fu) && fu.GetBoolean();
        bool? unequipAllNonCursed = evt.Json.TryGetProperty("unequip_all_non_cursed", out JsonElement uanc) && uanc.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? uanc.GetBoolean()
            : null;
        bool bypass = evt.Json.TryGetProperty("bypass_requirements", out JsonElement br) && br.GetBoolean();
        List<string>? features = null;
        if (evt.Json.TryGetProperty("features", out JsonElement featsEl) && featsEl.ValueKind == JsonValueKind.Array && featsEl.GetArrayLength() > 0)
        {
            features = [];
            for (int i = 0; i < featsEl.GetArrayLength(); i++)
            {
                features.Add(Rules.Reference(evt, $"$.features[{i}]").QualifiedId);
            }
        }

        ChangeClassOptions options = new(
            RequireConfig: false,
            BypassRequirements: bypass,
            KeepHp: keepHp,
            KeepSpells: keepSpells,
            ResetExperience: resetXp,
            ForceUnequipCursed: forceUnequip,
            Features: features,
            UnequipAllNonCursed: unequipAllNonCursed);

        foreach (int index in members)
        {
            ChangeClass(index + 1, classId, options, dice, facts);
        }

        return runner.Chain.Next(evt, "$.next");
    }

    /// <summary>The former command: a dual-classed character calls on its dormant classes (forfeiting the adventure's experience) or stops.</summary>
    internal void Former(int member, bool use, List<PlayFact> facts)
    {
        if (member < 1 || member > State.Party.Count)
        {
            facts.Add(new RefusedFact($"{member} is not a party member; members are 1 to {State.Party.Count}."));
            return;
        }

        Character character = State.Party[member - 1];
        List<ModuleDiagnostic> problems = [];
        if (!CharacterRules.UseFormerClasses(Rules, character, use, problems))
        {
            facts.Add(new RefusedFact(problems[0].Message));
            return;
        }

        facts.Add(new TextFact(use
            ? $"{character.Name} calls on the old ways, and will earn no experience for the rest of this adventure."
            : $"{character.Name} sets the old ways aside."));
    }

    /// <summary>A fact for each level gained, then one if another level still waits for choices.</summary>
    internal void ReportLevels(Character character, int member, List<LevelGain> gains, int rollsBefore, DiceRoller dice, List<PlayFact> facts)
    {
        string track = Rules.LevelTrack?.Name.ToLowerInvariant() ?? "level track";
        for (int index = 0; index < gains.Count; index++)
        {
            LevelGain gain = gains[index];
            LevelFact fact = new(character.Name, member, gain.Level, $"{gain.Class.Name} {character.ClassLevels().GetValueOrDefault(gain.Class)}", gain.Amount, track);
            facts.Add(index == 0 ? fact with { Rolls = dice.Rolls.Skip(rollsBefore).ToList() } : fact);
        }

        if (member > 0 && CharacterRules.ReadyToLevel(Rules, character))
        {
            facts.Add(CharacterRules.RequiresTraining(Rules)
                ? new TextFact($"{character.Name} has the experience for a new level; use train {member} at a training event.")
                : new LevelFact(character.Name, member, character.Level + 1, "", 0, track, Waiting: true));
        }
    }

    /// <summary>The active interactive advancement choice waiting for the player, or null.</summary>
    internal PendingAdvancementState? Pending
    {
        get => PartyDomain.Find(State.Domains)?.PendingAdvancement;
        set
        {
            if (PartyDomain.Find(State.Domains) is CampaignParty party)
            {
                party.PendingAdvancement = value;
            }
        }
    }

    /// <summary>A <see cref="MenuFact"/> describing the active advancement step, or null when none waits.</summary>
    internal MenuFact? CurrentMenu() => Pending is PendingAdvancementState pending
        ? new MenuFact(pending.Prompt, pending.Options.Select((opt, idx) => (idx + 1, opt.Label)).ToList())
        : null;

    /// <summary>Starts or queues interactive <c>advancement.step</c> hooks for each level in <paramref name="gains"/>.</summary>
    internal void BeginAdvancementSteps(
        Character character,
        IReadOnlyList<LevelGain> gains,
        bool trained,
        IReadOnlyDictionary<string, string>? preSuppliedChoices,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        if (gains.Count == 0 || !Rules.Domains.HasHookHandlers(Sdk.RpgHooks.AdvancementStep, Rules.Scripts))
        {
            return;
        }

        List<PendingAdvancementTarget> targets = [];
        int totalClassLevels = gains[^1].Class is Definition lastClass
            ? character.ClassLevels().GetValueOrDefault(lastClass)
            : 0;
        for (int index = 0; index < gains.Count; index++)
        {
            LevelGain gain = gains[index];
            int classLevel = gain.Class is not null
                ? Math.Max(1, character.ClassLevels().GetValueOrDefault(gain.Class) - gains.Skip(index + 1).Count(later => later.Class == gain.Class))
                : 0;
            if (index == gains.Count - 1 && gain.Class is not null)
            {
                classLevel = totalClassLevels;
            }

            targets.Add(new PendingAdvancementTarget(
                character.Id,
                gain.Class?.QualifiedId ?? "",
                gain.Level,
                classLevel,
                trained));
        }

        if (Pending is PendingAdvancementState existing)
        {
            existing.Remaining.AddRange(targets);
            return;
        }

        StartTargetSteps(targets[0], targets.Skip(1).ToList(), preSuppliedChoices, dice, facts);
    }

    /// <summary>Submits the player's 1-based choice for the waiting <c>advancement.step</c>.</summary>
    internal void Choose(int number, DiceRoller dice, List<PlayFact> facts)
    {
        if (Pending is not PendingAdvancementState pending)
        {
            facts.Add(new RefusedFact("there is no advancement choice waiting."));
            return;
        }

        if (number < 1 || number > pending.Options.Count)
        {
            facts.Add(new RefusedFact($"{number} is not one of the options: {string.Join(", ", Enumerable.Range(1, pending.Options.Count))}."));
            return;
        }

        PendingAdvancementOption picked = pending.Options[number - 1];
        Character? character = State.Characters.AllCharacters.Find(pending.CharacterId);
        if (character is null)
        {
            Pending = null;
            facts.Add(new RefusedFact("the advancing character is no longer in the campaign."));
            return;
        }

        facts.Add(new ChoseFact(number, picked.Label));
        Dictionary<string, string> candidateChoices = new(pending.Choices, StringComparer.Ordinal)
        {
            [pending.Step] = picked.Id,
        };
        DriveStepHook(
            character,
            new PendingAdvancementTarget(pending.CharacterId, pending.ClassId, pending.Level, pending.ClassLevel, pending.Trained),
            pending.Step,
            picked.Id,
            candidateChoices,
            pending.Remaining,
            preSuppliedChoices: null,
            previousPending: pending,
            dice,
            facts);
    }

    /// <summary>Cancels the waiting <c>advancement.step</c> when allowed by its prompt.</summary>
    internal void Cancel(DiceRoller dice, List<PlayFact> facts)
    {
        if (Pending is not PendingAdvancementState pending)
        {
            facts.Add(new RefusedFact("there is no advancement choice to cancel."));
            return;
        }

        if (!pending.AllowCancel)
        {
            facts.Add(new RefusedFact("this advancement choice cannot be cancelled; choose an option (choose <n>)."));
            return;
        }

        List<PendingAdvancementTarget> remaining = [.. pending.Remaining];
        Pending = null;
        facts.Add(new TextFact("Advancement choice cancelled."));
        if (remaining.Count > 0)
        {
            StartTargetSteps(remaining[0], remaining.Skip(1).ToList(), preSuppliedChoices: null, dice, facts);
        }
    }

    private void StartTargetSteps(
        PendingAdvancementTarget target,
        List<PendingAdvancementTarget> remaining,
        IReadOnlyDictionary<string, string>? preSuppliedChoices,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        Character? character = State.Characters.AllCharacters.Find(target.CharacterId);
        if (character is null)
        {
            if (remaining.Count > 0)
            {
                StartTargetSteps(remaining[0], remaining.Skip(1).ToList(), preSuppliedChoices: null, dice, facts);
            }

            return;
        }

        DriveStepHook(
            character,
            target,
            step: "",
            selected: "",
            choices: new Dictionary<string, string>(StringComparer.Ordinal),
            remaining,
            preSuppliedChoices,
            previousPending: null,
            dice,
            facts);
    }

    private void DriveStepHook(
        Character character,
        PendingAdvancementTarget target,
        string step,
        string selected,
        Dictionary<string, string> choices,
        List<PendingAdvancementTarget> remaining,
        IReadOnlyDictionary<string, string>? preSuppliedChoices,
        PendingAdvancementState? previousPending,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        const int maxAutoSteps = 32;
        for (int iteration = 0; iteration < maxAutoSteps; iteration++)
        {
            string choicesJson = SerializeChoices(choices);
            bool claimed = Rules.Domains.TryAsk(
                Sdk.RpgHooks.AdvancementStep,
                new CampaignContext(runner, dice, facts),
                new Sdk.AdvancementStepQuery(
                    character.Id,
                    character.Name,
                    target.ClassId,
                    target.Level,
                    target.ClassLevel,
                    target.Trained,
                    step,
                    selected,
                    choicesJson),
                out Sdk.AdvancementStepAnswer? answer);

            if (claimed && answer is null)
            {
                if (previousPending is not null)
                {
                    Pending = previousPending;
                }

                return;
            }

            string? raw = answer?.ResponseJson;
            if (string.IsNullOrWhiteSpace(raw))
            {
                FinishTarget(remaining, null, dice, facts);
                return;
            }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(raw);
            }
            catch (JsonException)
            {
                facts.Add(new RefusedFact("advancement.step returned invalid JSON."));
                if (previousPending is not null)
                {
                    Pending = previousPending;
                }

                return;
            }

            using (doc)
            {
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    facts.Add(new RefusedFact("advancement.step must return a JSON object."));
                    if (previousPending is not null)
                    {
                        Pending = previousPending;
                    }

                    return;
                }

                if (root.TryGetProperty("error", out JsonElement errorEl) && errorEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(errorEl.GetString()))
                {
                    facts.Add(new RefusedFact(errorEl.GetString()!));
                    if (previousPending is not null)
                    {
                        Pending = previousPending;
                    }

                    return;
                }

                bool done = root.TryGetProperty("done", out JsonElement doneEl) && doneEl.ValueKind == JsonValueKind.True;
                string? message = root.TryGetProperty("message", out JsonElement msgEl) && msgEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(msgEl.GetString())
                    ? msgEl.GetString()
                    : null;
                if (done || !root.TryGetProperty("options", out JsonElement optionsEl))
                {
                    FinishTarget(remaining, message, dice, facts);
                    return;
                }

                string nextStep = root.TryGetProperty("step", out JsonElement stepEl) && stepEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(stepEl.GetString())
                    ? stepEl.GetString()!.Trim()
                    : "choice";
                string prompt = root.TryGetProperty("prompt", out JsonElement promptEl) && promptEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(promptEl.GetString())
                    ? promptEl.GetString()!
                    : $"Choose an advancement option for {character.Name}:";
                bool allowCancel = root.TryGetProperty("allow_cancel", out JsonElement cancelEl) && cancelEl.ValueKind == JsonValueKind.True;

                List<PendingAdvancementOption> parsedOptions = [];
                if (optionsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement optEl in optionsEl.EnumerateArray())
                    {
                        if (optEl.ValueKind == JsonValueKind.String && optEl.GetString() is string text && !string.IsNullOrWhiteSpace(text))
                        {
                            parsedOptions.Add(new PendingAdvancementOption(text, text));
                        }
                        else if (optEl.ValueKind == JsonValueKind.Object)
                        {
                            string? id = optEl.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
                            string? label = optEl.TryGetProperty("label", out JsonElement labelEl) && labelEl.ValueKind == JsonValueKind.String ? labelEl.GetString() : id;
                            string? desc = optEl.TryGetProperty("description", out JsonElement descEl) && descEl.ValueKind == JsonValueKind.String ? descEl.GetString() : null;
                            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(label))
                            {
                                parsedOptions.Add(new PendingAdvancementOption(id!, label!, desc));
                            }
                        }
                    }
                }

                if (parsedOptions.Count == 0)
                {
                    FinishTarget(remaining, message, dice, facts);
                    return;
                }

                if (message is not null)
                {
                    facts.Add(new TextFact(message));
                }

                if (preSuppliedChoices is not null && preSuppliedChoices.TryGetValue(nextStep, out string? givenValue))
                {
                    PendingAdvancementOption? matched = MatchOption(parsedOptions, givenValue, out int matchedNumber);
                    if (matched is not null)
                    {
                        facts.Add(new ChoseFact(matchedNumber, matched.Label));
                        choices[nextStep] = matched.Id;
                        step = nextStep;
                        selected = matched.Id;
                        previousPending = null;
                        continue;
                    }

                    facts.Add(new RefusedFact($"'{givenValue}' is not a valid option for advancement step '{nextStep}'. Valid options: {string.Join(", ", parsedOptions.Select(o => o.Id))}."));
                }

                PendingAdvancementState waiting = new()
                {
                    CharacterId = target.CharacterId,
                    ClassId = target.ClassId,
                    Level = target.Level,
                    ClassLevel = target.ClassLevel,
                    Trained = target.Trained,
                    Step = nextStep,
                    Prompt = prompt,
                    AllowCancel = allowCancel,
                };
                waiting.Options.AddRange(parsedOptions);
                foreach ((string k, string v) in choices)
                {
                    waiting.Choices[k] = v;
                }

                waiting.Remaining.AddRange(remaining);
                Pending = waiting;
                facts.Add(CurrentMenu()!);
                return;
            }
        }

        facts.Add(new RefusedFact("advancement.step exceeded the maximum number of chained steps."));
        Pending = null;
    }

    private void FinishTarget(List<PendingAdvancementTarget> remaining, string? message, DiceRoller dice, List<PlayFact> facts)
    {
        Pending = null;
        if (message is not null)
        {
            facts.Add(new TextFact(message));
        }

        if (remaining.Count > 0)
        {
            StartTargetSteps(remaining[0], remaining.Skip(1).ToList(), preSuppliedChoices: null, dice, facts);
        }
    }

    private static PendingAdvancementOption? MatchOption(IReadOnlyList<PendingAdvancementOption> options, string token, out int number)
    {
        number = 0;
        if (int.TryParse(token, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int idx)
            && idx >= 1 && idx <= options.Count)
        {
            number = idx;
            return options[idx - 1];
        }

        for (int i = 0; i < options.Count; i++)
        {
            if (string.Equals(options[i].Id, token, StringComparison.OrdinalIgnoreCase)
                || string.Equals(options[i].Label, token, StringComparison.OrdinalIgnoreCase))
            {
                number = i + 1;
                return options[i];
            }
        }

        return null;
    }

    private static string SerializeChoices(IReadOnlyDictionary<string, string> choices)
    {
        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            foreach ((string key, string val) in choices.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                writer.WriteString(key, val);
            }

            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }
}
