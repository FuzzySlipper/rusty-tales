using RustyTales.Core.Campaigns;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Grids;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Clock;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>The party's tags, checks and skill practice, its status, and the fallback when it is wiped out (<see cref="PartyDomain"/>), over a running campaign.</summary>
public sealed class PartyStatus(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    /// <summary>Whether any active party member carries a condition or equipped item with <paramref name="tag"/>.</summary>
    public bool HasPartyTag(string tag)
    {
        foreach (Character member in State.Party)
        {
            if (member.Conditions.Any(condition => HasDefinitionTag(condition, tag))
                || member.Equipment.Any(item => HasDefinitionTag(item, tag) || Creature.HasWearerTag(item, tag)))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool HasDefinitionTag(Definition definition, string tag)
    {
        if (!definition.Json.TryGetProperty("tags", out JsonElement tags) || tags.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (JsonElement item in tags.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && string.Equals(item.GetString(), tag, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Set while a defeated party is brought back, so that what hurts it on the way doesn't defeat it again before it has arrived.</summary>
    private bool _waking;

    /// <summary>
    /// Asks <see cref="RpgHooks.PartyDefeat"/> before a wipe policy or game-over runs. When a hook answers with a place,
    /// brings everyone back to life with what the answer says they recover (everything, unless it says otherwise), passes
    /// the time it says while they are on no map, puts them there and raises <c>party.defeated</c> with outcome
    /// <c>respawned</c>. False when nobody answers, or when nobody could stand: the defeat stands.
    /// </summary>
    internal bool TryRespawn(DiceRoller dice, List<PlayFact> facts)
    {
        CampaignContext context = new(runner, dice, facts);
        Dictionary<Character, List<Definition>> fellWith = State.Party.ToDictionary(member => member, member => member.Conditions.ToList());
        // A hook that failed can't bring the party back: the defeat stands.
        if (!Rules.Domains.TryAsk(RpgHooks.PartyDefeat, context, new PartyDefeatQuery(State.Area.QualifiedId, State.Clock.PresentMs), out PartyDefeatAnswer? answer)
            || answer is null
            || string.IsNullOrWhiteSpace(answer.Restore))
        {
            return false;
        }

        if (Unusable(answer) is string problem)
        {
            facts.Add(new RefusedFact($"party.defeat can't bring the party back: {problem}"));
            return false;
        }

        Definition fallenArea = State.Area;
        List<Character> dead = [.. State.Party.Where(member => member.Durable.Dead)];
        foreach (Character character in State.Party)
        {
            Recover(character, answer, fellWith.GetValueOrDefault(character) ?? []);
        }

        Systemic.SystemicDomain.MarkClockIndexDirty(State);
        if (!Stand())
        {
            return StillFallen();
        }

        runner.NoteFalls(State.Party, dice, facts);
        _waking = true;
        try
        {
            runner.JumpTimeAway(answer.PassMs, "defeat", dice, facts);
        }
        finally
        {
            _waking = false;
        }

        if (!Stand())
        {
            return StillFallen();
        }

        (Definition area, string entry) = Place(answer.Restore)!.Value;
        runner.MovePartyToArea(area, entry, dice, facts, carry: false);
        RaiseDefeated(fallenArea, "respawned", dice, facts);
        return true;

        bool Stand() => State.Party.Any(member => !DefeatedRule.Holds(Rules, member));

        bool StillFallen()
        {
            runner.Claims.PlayerArrives(State.Area.QualifiedId, dice, facts);
            foreach (Character character in dead)
            {
                character.Durable.Dead = true;
            }

            facts.Add(new RefusedFact("party.defeat can't bring the party back: with what it recovers, nobody could stand."));
            return false;
        }
    }

    /// <summary>What in <paramref name="answer"/> names something that isn't there, or null.</summary>
    private string? Unusable(PartyDefeatAnswer answer)
    {
        if (Place(answer.Restore!) is null)
        {
            return $"'{answer.Restore}' is no area and entry. Give \"<area>/<entry>\".";
        }

        foreach (string track in answer.Tracks?.Keys ?? [])
        {
            if (Rules.Find(DefinitionTypes.Track, track, out string? unknown) is null)
            {
                return unknown;
            }
        }

        foreach (string condition in answer.Conditions ?? [])
        {
            if (Rules.Find(DefinitionTypes.Condition, condition, out string? unknown) is null)
            {
                return unknown;
            }
        }

        return null;
    }

    private (Definition Area, string Entry)? Place(string areaAndEntry)
    {
        int slash = areaAndEntry.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || Rules.Find(DefinitionTypes.Area, areaAndEntry[..slash], out _) is not Definition area)
        {
            return null;
        }

        string entry = areaAndEntry[(slash + 1)..];
        return area.Json.TryGetProperty("entries", out JsonElement entries) && entries.TryGetProperty(entry, out _) ? (area, entry) : null;
    }

    private void Recover(Character character, PartyDefeatAnswer answer, IReadOnlyList<Definition> fellWith)
    {
        character.Durable.Dead = false;
        if (answer.Whole)
        {
            character.ActiveConditions.Clear();
        }

        foreach (Definition condition in answer.Conditions?.Select(id => Rules.Find(DefinitionTypes.Condition, id, out _)!) ?? fellWith)
        {
            character.ActiveConditions.Remove(condition);
        }

        Evaluator evaluator = new(Rules, null);
        Creature creature = character.ToCreature();
        IEnumerable<(Definition Track, decimal Amount)> recovering = answer.Tracks is null
            ? Rules.Tracks.Values.Select(track => (track, evaluator.KnownTrackMax(creature, track) is decimal max ? max - (creature.Track(track.Id).Current ?? 0) : 0))
            : answer.Tracks.Select(given => (Rules.Find(DefinitionTypes.Track, given.Key, out _)!, given.Value));
        foreach ((Definition track, decimal amount) in recovering.Where(recovery => recovery.Amount > 0).ToList())
        {
            TrackOperations.Heal(evaluator, creature, track, amount);
            character.Tracks[track.Id] = creature.Track(track.Id);
        }
    }

    /// <summary>
    /// The whole party is down outside a turn-based fight: asks <see cref="RpgHooks.PartyDefeat"/>
    /// first (allowing a respawn), else the campaign's wipe policy strands it where it fell and
    /// sends it to the wipe area, else the game ends. Either way party.defeated is raised.
    /// In a round of simultaneous turns on the map, all of that comes as the round ends.
    /// </summary>
    internal void Defeat(DiceRoller dice, List<PlayFact> facts)
    {
        if (Tactics.TacticsRounds.DefeatWaits(runner))
        {
            return;
        }

        State.PendingLootTables.Clear();
        State.PendingEvents.Clear();
        State.CallStack.Clear();
        State.MemberLoops.Clear();
        if (TryRespawn(dice, facts))
        {
            return;
        }

        if (!State.Campaign.Json.TryGetProperty("wipe", out JsonElement wipe))
        {
            const string fallenText = "The party has fallen.";
            State.Ended = true;
            State.EndedText = fallenText;
            facts.Add(new EndedFact(fallenText));
            RaiseDefeated(State.Area, "ended", dice, facts);
            return;
        }

        Definition hubArea = Strand(wipe, dice, facts);
        if (wipe.TryGetProperty("event", out _))
        {
            runner.Chain.Run(Rules.Reference(State.Campaign, "$.wipe.event"), dice, facts);
        }
        else if (NeedsEmptyPartyWipeFallback() && FindWipeFallbackTavern(hubArea) is Definition fallback)
        {
            runner.Chain.Run(fallback, dice, facts);
        }
    }

    /// <summary>The campaign's wipe policy: everyone waits for rescue where they fell, and the player goes on from the wipe area, which is returned.</summary>
    internal Definition Strand(JsonElement wipe, DiceRoller dice, List<PlayFact> facts)
    {
        Definition area = State.Area;
        CharacterPosition here = new(area, State.X, State.Y);
        List<Character> left = [.. State.Party];
        State.Party.Clear();
        foreach (Character character in left)
        {
            State.Characters.Wait(character, Waiting.Rescue);
            Whereabouts.Set(runner, character, here);
        }

        Systemic.SystemicDomain.MarkClockIndexDirty(State);
        facts.Add(new StrandedFact(area.Name, here.X, here.Y, left.Select(character => character.Name).ToList()));
        RaiseDefeated(area, "stranded", dice, facts);
        if (wipe.TryGetProperty("text", out JsonElement wipeText) && wipeText.GetString() is string narration && !string.IsNullOrWhiteSpace(narration))
        {
            facts.Add(new TextFact(narration));
        }

        Definition hub = Rules.Reference(State.Campaign, "$.wipe.area");
        runner.MovePartyToArea(hub, wipe.GetProperty("entry").GetString()!, dice, facts, carry: false);
        return hub;
    }

    /// <summary>Raises party.defeated: the whole party fell in <paramref name="area"/>, stranded by the wipe policy or with the game ended.</summary>
    internal void RaiseDefeated(Definition area, string outcome, DiceRoller dice, List<PlayFact> facts) =>
        new CampaignContext(runner, dice, facts).Raise(RpgHooks.PartyDefeated, new PartyDefeatedRaised(area.QualifiedId, outcome, State.Clock.PresentMs));

    /// <summary>
    /// Checks whether non-combat damage (stimulus tick, trap, hazard, spell) has left the entire active party
    /// defeated, and if so runs the standard <see cref="Defeat"/> pipeline (party.defeat hook, wipe policy, or end).
    /// </summary>
    internal bool CheckNonCombatPartyDefeat(DiceRoller dice, List<PlayFact> facts)
    {
        if (_waking || State.Ended || State.PendingCombat is not null || State.Party.Count == 0)
        {
            return false;
        }

        if (State.Party.All(member => DefeatedRule.Holds(Rules, member)))
        {
            Defeat(dice, facts);
            return true;
        }

        return false;
    }

    internal bool NeedsEmptyPartyWipeFallback() =>
        PartyDomain.IsIn(Rules.Domains)
        && PartyDomain.SizeOf(State.Campaign).Min > 0
        && State.Party.Count == 0
        && !State.Ended
        && State.PendingMenu is null
        && runner.OpenGate() is null
        && State.PendingCheck is null
        && State.PendingPay is null
        && State.PendingPrompt is null
        && State.PendingCombat is null;

    internal void EnsureEmptyPartyWipeFallback(Definition area, DiceRoller dice, List<PlayFact> facts)
    {
        if (NeedsEmptyPartyWipeFallback() && FindWipeFallbackTavern(area) is Definition fallbackTavern)
        {
            runner.Chain.Run(fallbackTavern, dice, facts);
        }
    }

    internal Definition? FindWipeFallbackTavern(Definition hubArea)
    {
        if (hubArea.Json.TryGetProperty("cells", out JsonElement cells))
        {
            for (int index = 0; index < cells.GetArrayLength(); index++)
            {
                if (!cells[index].TryGetProperty("event", out _))
                {
                    continue;
                }

                Definition candidate = Rules.Reference(hubArea, $"$.cells[{index}].event");
                if (candidate.Json.GetProperty("kind").GetString() == "tavern")
                {
                    return candidate;
                }
            }
        }

        return Rules.OfType(DefinitionTypes.Event)
            .FirstOrDefault(evt => evt.Json.GetProperty("kind").GetString() == "tavern");
    }

    internal bool CharacterCheck(Definition check, Character character, Evaluator evaluator, DiceRoller dice, List<PlayFact> facts)
    {
        CheckResult result = CampaignRunner.Located(check, "$", () => evaluator.Check(check, character.ToCreature(), null));
        if (check.Json.TryGetProperty("skill", out JsonElement skill))
        {
            RecordSkillPractice(character, skill.GetString()!, result.Success, dice, facts);
        }

        return result.Success;
    }

    internal void RecordSkillPractice(Character character, string skill, bool succeeded, DiceRoller dice, List<PlayFact> facts)
    {
        int before = dice.Rolls.Count;
        SkillImprovement? result = CharacterRules.PracticeSkill(Rules, character, skill, succeeded, dice, []);
        if (result is { Improved: true, Amount: > 0 })
        {
            int memberIndex = State.Party.IndexOf(character) + 1;
            string skillName = Rules.Stats.TryGetValue(skill, out Stat? stat) ? stat.Definition.Name : skill;
            decimal total = new Evaluator(Rules, null).Stat(character.ToCreature(), skill).Number;
            facts.Add(new SkillImprovedFact(memberIndex, character.Name, skillName, result.Amount, total)
            {
                Rolls = dice.Rolls.Skip(before).ToList(),
            });
        }
    }

    internal void RecordSpellSkillPractice(Character caster, Definition spell, DiceRoller dice, List<PlayFact> facts)
    {
        if (spell.Json.TryGetProperty("skill", out JsonElement skillEl))
        {
            RecordSkillPractice(caster, skillEl.GetString()!, succeeded: true, dice, facts);
        }
    }

    internal StatusFact Status()
    {
        Evaluator evaluator = new(Rules, null);
        List<string> lines = [];
        foreach (Character character in State.Party)
        {
            Creature creature = character.ToCreature();
            string tracks = string.Join(", ", Rules.Tracks.Values
                .Select(track => (Track: track, Max: evaluator.TrackMax(creature, track)))
                .Where(entry => entry.Max != 0)
                .Select(entry => $"{entry.Track.Name.ToLowerInvariant()} {CampaignRunner.Fact(creature.Track(entry.Track.Id).Current ?? 0)}/{CampaignRunner.Fact(entry.Max)}"));
            string ready = (CharacterRules.ReadyToLevel(Rules, character) ? ", level ready" : "")
                + (character.UsesFormerClasses ? ", calling on former classes" : character.ForfeitsExperience ? ", forfeiting experience" : "");
            lines.Add($"{character.Name} ({tracks}, {CampaignRunner.Fact(character.Experience)} xp{ready})");
        }

        foreach (Definition currency in Rules.Currencies.Values)
        {
            List<decimal> amounts = State.Party.Select(character => character.Balances.GetValueOrDefault(currency.Id)).ToList();
            decimal total = amounts.Sum();
            string label = currency.Name.ToLowerInvariant();
            lines.Add(amounts.Count > 1
                ? $"{label} {CampaignRunner.Fact(total)} ({string.Join(" + ", amounts.Select(CampaignRunner.Fact))})"
                : $"{label} {CampaignRunner.Fact(total)}");
        }
        if (State.Inventory.Count > 0)
        {
            lines.Add($"carrying {FormatCopies(State.Inventory.Copies)}");
        }

        foreach (Character character in State.Party.Where(character => character.Pack.Count > 0))
        {
            lines.Add($"{character.Name} carrying {FormatCopies(character.Pack.Copies)}");
        }

        IReadOnlyList<CampaignActionSummary> actions = runner.AvailableCampaignActions();
        if (actions.Count > 0)
        {
            lines.Add($"actions: {string.Join(", ", actions.Select(a => $"act {a.Id}"))}");
        }

        return new StatusFact(lines);
    }

    private static string FormatCopies(IEnumerable<ItemCopy> copies)
    {
        List<string> order = [];
        Dictionary<string, int> counts = new(StringComparer.Ordinal);
        foreach (ItemCopy copy in copies)
        {
            string label = FormatCopy(copy);
            if (counts.TryGetValue(label, out int existing))
            {
                counts[label] = existing + 1;
            }
            else
            {
                order.Add(label);
                counts[label] = 1;
            }
        }

        return string.Join(", ", order.Select(label => counts[label] > 1 ? $"{counts[label]}x {label}" : label));
    }

    private static string FormatCopy(ItemCopy copy)
    {
        if (!copy.Identified)
        {
            return copy.DisplayName;
        }

        return copy.Charges is int charges
            ? $"{copy.DisplayName} ({charges} chg)"
            : copy.DisplayName;
    }
}
