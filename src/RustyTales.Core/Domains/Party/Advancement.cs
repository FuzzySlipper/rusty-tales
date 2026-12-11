using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    private void MilestoneCommand(int member, string[] words, DiceRoller dice, List<PlayFact> facts)
    {
        if (member < 1 || member > _state.Party.Count)
        {
            facts.Add(new RefusedFact($"{member} is not a party member; members are 1 to {_state.Party.Count}."));
            return;
        }

        decimal amount = _rules.Advancement is Definition advancement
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
        if (CharacterRules.ApplyMilestone(_rules, _state.Party[member - 1], new MilestoneChoices(raises, swaps, features), problems))
        {
            facts.Add(new TextFact($"Milestone choices applied to {_state.Party[member - 1].Name}."));
        }
        else
        {
            facts.Add(new RefusedFact(string.Join(" ", problems.Select(problem => problem.Message))));
        }
    }

    private void ImproveCommand(int member, DiceRoller dice, List<PlayFact> facts)
    {
        if (member < 1 || member > _state.Party.Count)
        {
            facts.Add(new RefusedFact($"{member} is not a party member; members are 1 to {_state.Party.Count}."));
            return;
        }

        List<ModuleDiagnostic> problems = [];
        List<SkillImprovement> results = CharacterRules.ImproveMarkedSkills(_rules, _state.Party[member - 1], dice, problems);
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

    private Definition? Milestone(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        if (evt.Json.TryGetProperty("text", out JsonElement text))
        {
            facts.Add(new TextFact(text.GetString()!));
        }

        if (!Members(evt, out List<int> members, facts))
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
            ? Enumerable.Range(0, givenFeatures.GetArrayLength()).Select(index => _rules.Reference(evt, $"$.features[{index}]").QualifiedId).ToList()
            : [];
        List<string> refused = [];
        foreach (int member in members)
        {
            List<ModuleDiagnostic> problems = [];
            if (!CharacterRules.ApplyMilestone(_rules, _state.Party[member], new MilestoneChoices(raises, swaps, features), problems))
            {
                refused.Add($"{_state.Party[member].Name}: {string.Join(" ", problems.Select(problem => problem.Message))}");
            }
        }

        if (refused.Count > 0)
        {
            facts.Add(new RefusedFact(string.Join(" ", refused)));
        }
        else
        {
            facts.Add(new TextFact($"Milestone choices applied to {string.Join(", ", members.Select(member => _state.Party[member].Name))}."));
        }

        return Next(evt, "$.next");
    }

    private Definition? Improve(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        if (evt.Json.TryGetProperty("text", out JsonElement text))
        {
            facts.Add(new TextFact(text.GetString()!));
        }

        if (!Members(evt, out List<int> members, facts))
        {
            return null;
        }

        List<string> improved = [];
        List<string> refused = [];
        foreach (int member in members)
        {
            List<ModuleDiagnostic> problems = [];
            List<SkillImprovement> results = CharacterRules.ImproveMarkedSkills(_rules, _state.Party[member], dice, problems);
            improved.AddRange(results.Where(result => result.Improved).Select(result => $"{_state.Party[member].Name}: {result.Skill} +{result.Amount}"));
            refused.AddRange(problems.Select(problem => $"{_state.Party[member].Name}: {problem.Message}"));
        }

        if (refused.Count > 0)
        {
            facts.Add(new RefusedFact(string.Join(" ", refused)));
        }
        else
        {
            facts.Add(new TextFact(improved.Count == 0 ? "No marked skill improved." : $"Improved: {string.Join(", ", improved)}."));
        }

        return Next(evt, "$.next");
    }

    internal bool Members(Definition evt, out List<int> members, List<PlayFact> facts)
    {
        members = [];
        if (evt.Json.TryGetProperty("member", out JsonElement member))
        {
            int index = member.GetInt32() - 1;
            if (index < 0 || index >= _state.Party.Count)
            {
                facts.Add(new RefusedFact($"{member.GetInt32()} is not a party member; members are 1 to {_state.Party.Count}."));
                return false;
            }

            members.Add(index);
            return true;
        }

        members.AddRange(Enumerable.Range(0, _state.Party.Count));
        return true;
    }
    /// <summary>
    /// Gives experience to the party: the whole amount to each (an event's
    /// each, or experience_to "each"), or an even share (rounding down) to
    /// those the ruleset's experience_to names
    /// (<paramref name="standing"/> for survivors). Levels that need no
    /// choice come at once; the others wait for a level command.
    /// </summary>
    internal void Award(Definition owner, string path, decimal amount, bool each, List<bool> standing, DiceRoller dice, List<PlayFact> facts)
    {
        string? to = _rules.Advancement?.Json.TryGetProperty("experience_to", out JsonElement split) == true ? split.GetString() : null;
        each = each || to == "each";
        bool toParty = to == "party";
        List<int> sharing = Enumerable.Range(0, _state.Party.Count).Where(index => each || toParty || standing[index]).ToList();
        if (sharing.Count == 0)
        {
            facts.Add(new ExperienceFact([]));
            return;
        }

        decimal share = each ? amount : decimal.Floor(amount / sharing.Count);
        facts.Add(new ExperienceFact(sharing.Select(index => (_state.Party[index].Name, share, _state.Party[index].ForfeitsExperience)).ToList()));
        foreach (int index in sharing)
        {
            Character character = _state.Party[index];
            int before = dice.Rolls.Count;
            List<LevelGain> gains = Located(owner, path, () => CharacterRules.Award(_rules, character, share, dice));
            ReportLevels(character, index + 1, gains, before, dice, facts);
        }
    }

    /// <summary>The level command: takes the levels a character has the experience for, with the choices they need.</summary>
    internal bool Level(int member, string[] options, DiceRoller dice, List<PlayFact> facts, bool trained = false)
    {
        if (member < 1 || member > _state.Party.Count)
        {
            facts.Add(new RefusedFact($"{member} is not a party member; members are 1 to {_state.Party.Count}."));
            return false;
        }

        if (CharacterRules.RequiresTraining(_rules) && !trained)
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

        Character character = _state.Party[member - 1];
        string? nextClass = given.GetValueOrDefault("--class");
        if (nextClass is null && !CharacterRules.ReadyToLevel(_rules, character))
        {
            facts.Add(new RefusedFact($"{character.Name} doesn't have the experience for another level."));
            return false;
        }

        static List<string>? List(string? text) => text?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        List<ModuleDiagnostic> problems = [];
        int before = dice.Rolls.Count;
        if (CharacterRules.AddExperience(_rules, character, 0, dice, problems, nextClass, List(given.GetValueOrDefault("--feature")), List(given.GetValueOrDefault("--boosts")), trained: trained, oneLevel: trained) is not List<LevelGain> gains)
        {
            facts.Add(new RefusedFact(string.Join(" ", problems.Select(problem => problem.Message))));
            return false;
        }

        if (gains.Count == 0)
        {
            facts.Add(new RefusedFact($"{character.Name} has no level available with those choices."));
            return false;
        }

        ReportLevels(character, member, gains, before, dice, facts);
        return true;
    }

    /// <summary>The former command: a dual-classed character calls on its dormant classes (forfeiting the adventure's experience) or stops.</summary>
    private void Former(int member, bool use, List<PlayFact> facts)
    {
        if (member < 1 || member > _state.Party.Count)
        {
            facts.Add(new RefusedFact($"{member} is not a party member; members are 1 to {_state.Party.Count}."));
            return;
        }

        Character character = _state.Party[member - 1];
        List<ModuleDiagnostic> problems = [];
        if (!CharacterRules.UseFormerClasses(_rules, character, use, problems))
        {
            facts.Add(new RefusedFact(problems[0].Message));
            return;
        }

        facts.Add(new TextFact(use
            ? $"{character.Name} calls on the old ways, and will earn no experience for the rest of this adventure."
            : $"{character.Name} sets the old ways aside."));
    }

    /// <summary>A fact for each level gained, then one if another level still waits for choices.</summary>
    private void ReportLevels(Character character, int member, List<LevelGain> gains, int rollsBefore, DiceRoller dice, List<PlayFact> facts)
    {
        string track = _rules.LevelTrack?.Name.ToLowerInvariant() ?? "level track";
        for (int index = 0; index < gains.Count; index++)
        {
            LevelGain gain = gains[index];
            LevelFact fact = new(character.Name, member, gain.Level, $"{gain.Class.Name} {character.ClassLevels().GetValueOrDefault(gain.Class)}", gain.Amount, track);
            facts.Add(index == 0 ? fact with { Rolls = dice.Rolls.Skip(rollsBefore).ToList() } : fact);
        }

        if (CharacterRules.ReadyToLevel(_rules, character))
        {
            facts.Add(CharacterRules.RequiresTraining(_rules)
                ? new TextFact($"{character.Name} has the experience for a new level; use train {member} at a training event.")
                : new LevelFact(character.Name, member, character.Level + 1, "", 0, track, Waiting: true));
        }
    }
}
