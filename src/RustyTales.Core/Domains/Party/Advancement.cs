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
        CharacterParty? party = null;
        if (evt.Json.TryGetProperty("party", out JsonElement named) && (party = runner.Parties.Find(named.GetString()!)) is null)
        {
            facts.Add(new RefusedFact($"no party has the ID '{named.GetString()}'."));
            return runner.Chain.Next(evt, "$.next");
        }

        IReadOnlyList<Character> to = party is null ? State.Party : [.. party.Members];
        Award(evt, "$.amount", amount, each, to.Select(_ => true).ToList(), dice, facts, to: to);
        return runner.Chain.Next(evt, "$.next");
    }

    internal Definition? Milestone(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        if (evt.Json.TryGetProperty("text", out JsonElement text))
        {
            facts.Add(new TextFact(text.GetString()!));
        }

        if (!runner.PartyMembers.Members(evt, out List<int> members, facts))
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
        foreach (int member in members)
        {
            List<ModuleDiagnostic> problems = [];
            if (!CharacterRules.ApplyMilestone(Rules, State.Party[member], new MilestoneChoices(raises, swaps, features), problems))
            {
                refused.Add($"{State.Party[member].Name}: {string.Join(" ", problems.Select(problem => problem.Message))}");
            }
        }

        if (refused.Count > 0)
        {
            facts.Add(new RefusedFact(string.Join(" ", refused)));
        }
        else
        {
            facts.Add(new TextFact($"Milestone choices applied to {string.Join(", ", members.Select(member => State.Party[member].Name))}."));
        }

        return runner.Chain.Next(evt, "$.next");
    }

    internal Definition? Improve(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        if (evt.Json.TryGetProperty("text", out JsonElement text))
        {
            facts.Add(new TextFact(text.GetString()!));
        }

        if (!runner.PartyMembers.Members(evt, out List<int> members, facts))
        {
            return null;
        }

        List<string> improved = [];
        List<string> refused = [];
        foreach (int member in members)
        {
            List<ModuleDiagnostic> problems = [];
            List<SkillImprovement> results = CharacterRules.ImproveMarkedSkills(Rules, State.Party[member], dice, problems);
            improved.AddRange(results.Where(result => result.Improved).Select(result => $"{State.Party[member].Name}: {result.Skill} +{result.Amount}"));
            refused.AddRange(problems.Select(problem => $"{State.Party[member].Name}: {problem.Message}"));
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
                if (memberShare <= 0m)
                {
                    continue;
                }

                Character character = earners[index];
                int memberNumber = players ? index + 1 : 0;
                int before = dice.Rolls.Count;
                (Action<CharacterRules.BeforeLevelUp>? beforeHook, Func<CharacterRules.LevelHpRequest, CharacterRules.LevelHp?>? hpHook, Func<Action>? rollback) =
                    PreLevelCallbacks(character, trained: false, dice, facts);
                List<LevelGain> gains = CampaignRunner.Located(
                    owner,
                    path,
                    () => CharacterRules.Award(
                        Rules,
                        character,
                        memberShare,
                        dice,
                        onLevelGained: gain => RaiseLevelUp(character, gain, trained: false, dice, facts),
                        onBeforeLevelUp: beforeHook,
                        resolveLevelHp: hpHook,
                        beginLevelRollback: rollback));
                ReportLevels(character, memberNumber, gains, before, dice, facts);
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
            Character character = earners[index];
            int memberNumber = players ? index + 1 : 0;
            int before = dice.Rolls.Count;
            (Action<CharacterRules.BeforeLevelUp>? beforeHook, Func<CharacterRules.LevelHpRequest, CharacterRules.LevelHp?>? hpHook, Func<Action>? rollback) =
                PreLevelCallbacks(character, trained: false, dice, facts);
            List<LevelGain> gains = CampaignRunner.Located(
                owner,
                path,
                () => CharacterRules.Award(
                    Rules,
                    character,
                    share,
                    dice,
                    onLevelGained: gain => RaiseLevelUp(character, gain, trained: false, dice, facts),
                    onBeforeLevelUp: beforeHook,
                    resolveLevelHp: hpHook,
                    beginLevelRollback: rollback));
            ReportLevels(character, memberNumber, gains, before, dice, facts);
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

    private (Action<CharacterRules.BeforeLevelUp>? Before, Func<CharacterRules.LevelHpRequest, CharacterRules.LevelHp?>? LevelHp, Func<Action>? Rollback) PreLevelCallbacks(
        Character character,
        bool trained,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        bool hasBefore = Rules.Domains.HasEventListeners(RustyTales.Sdk.RpgHooks.AdvancementBeforeLevelUp, Rules.Scripts);
        bool hasHp = Rules.Domains.HasHookHandlers(RustyTales.Sdk.RpgHooks.AdvancementLevelHp, Rules.Scripts);
        if (!hasBefore && !hasHp)
        {
            return (null, null, null);
        }

        return (
            hasBefore ? beforeLevel => RaiseBeforeLevelUp(character, beforeLevel, trained, dice, facts) : null,
            hasHp ? request => ResolveLevelHp(character, request, trained, dice, facts) : null,
            () => CapturePreLevelRollback(character, facts));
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
        for (int index = 0; index < options.Length; index++)
        {
            if (options[index] is not ("--class" or "--feature" or "--boosts") || index + 1 >= options.Length || given.ContainsKey(options[index]))
            {
                facts.Add(new RefusedFact($"level takes a member number, then --class <id>, --feature <id>,... and --boosts <id>,..., each once."));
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
        (Action<CharacterRules.BeforeLevelUp>? beforeHook, Func<CharacterRules.LevelHpRequest, CharacterRules.LevelHp?>? hpHook, Func<Action>? rollback) =
            tryOnly ? default : PreLevelCallbacks(character, trained, dice, facts);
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
            onLevelGained: tryOnly ? null : gain => RaiseLevelUp(character, gain, trained, dice, facts),
            onBeforeLevelUp: beforeHook,
            resolveLevelHp: hpHook,
            beginLevelRollback: rollback)) is not List<LevelGain> gains)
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
            (Action<CharacterRules.BeforeLevelUp>? beforeHook, Func<CharacterRules.LevelHpRequest, CharacterRules.LevelHp?>? hpHook, Func<Action>? rollback) =
                PreLevelCallbacks(character, trained: false, dice, facts);
            List<LevelGain>? gains = runner.Fights.InTrueForm(character, () => CharacterRules.AddExperience(
                Rules,
                character,
                0,
                dice,
                problems,
                trained: ignoreTraining,
                oneLevel: false,
                onLevelGained: gain => RaiseLevelUp(character, gain, trained: false, dice, facts),
                onBeforeLevelUp: beforeHook,
                resolveLevelHp: hpHook,
                beginLevelRollback: rollback));
            if (gains is null)
            {
                facts.Add(new RefusedFact(string.Join(" ", problems.Select(problem => problem.Message))));
                continue;
            }

            if (gains.Count > 0)
            {
                totalGained += gains.Count;
                ReportLevels(character, member, gains, before, dice, facts);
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
}
