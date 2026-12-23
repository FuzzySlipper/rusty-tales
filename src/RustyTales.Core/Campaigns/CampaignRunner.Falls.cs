using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    /// <summary>
    /// Whether the player can currently notice changes to <paramref name="character"/>:
    /// party members, anyone in an active fight, or anyone located in the player's current area (#12221).
    /// </summary>
    internal bool IsNoticeable(Character? character)
    {
        if (character is null || _state.Party.Contains(character) || Fights.FighterOf(character) is not null)
        {
            return true;
        }

        return Domains.Whereabouts.Of(new Domains.CampaignContext(this, null, []), character) is Domains.Whereabouts at
            && string.Equals(at.Area, _state.Area.QualifiedId, StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether a placement change between <paramref name="fromArea"/> and <paramref name="toArea"/>
    /// touches the player's current area (#12221).
    /// </summary>
    internal bool IsNoticeableArea(string? fromArea, string? toArea)
    {
        string current = _state.Area.QualifiedId;
        return string.Equals(fromArea, current, StringComparison.Ordinal)
            || string.Equals(toArea, current, StringComparison.Ordinal);
    }

    /// <summary>
    /// After something changed <paramref name="characters"/>: marks those the ruleset's <c>dead</c> rule now holds
    /// for, lets a body whose member is no longer down get up, and raises character.down and character.died for each who has just fallen. Someone in a turn-based
    /// fight is left to it (<see cref="CombatRunner"/>), since it goes by its own combat's rules.
    /// </summary>
    internal void NoteFalls(IEnumerable<Character> characters, DiceRoller dice, List<PlayFact> facts, IReadOnlySet<Character>? silentCharacters = null)
    {
        foreach (Character character in characters.Where(character => Fights.FighterOf(character) is null).ToList())
        {
            if (DefeatedRule.MarkDeath(_rules, character.ToLiveCreature(character.Name), DefeatedRule.DefaultCombat(_rules), new Evaluator(_rules, null)))
            {
                bool silent = (silentCharacters is not null && silentCharacters.Contains(character)) || !IsNoticeable(character);
                facts.Add(new SceneDeathFact(_state.Party.IndexOf(character) + 1, character.Name, Revived: false, Silent: silent));
            }

            bool down = DefeatedRule.Holds(_rules, character);
            if (!down)
            {
                Domains.Tactics.TacticalWorld.Rise(Context(dice, facts), character);
            }

            if (down && character.Durable.FallRaised == Fall.None)
            {
                Actors.KeepPlace(character);
            }

            Fall fall = character.Durable.Dead ? Fall.Dead : down ? Fall.Down : Fall.None;
            if (fall > character.Durable.FallRaised)
            {
                Claims.Fell(character, died: fall == Fall.Dead, facts);
            }
            else if (fall == Fall.None && character.Durable.FallRaised != Fall.None)
            {
                Claims.Recovered(character, facts);
            }

            RaiseFall(character, down, _state.Party.Contains(character), _state.Clock.PresentMs, () => Context(dice, facts), _rules.Domains);
            Parties.LeaveIfDead(character, dice, facts);
        }
    }

    /// <summary>Raises character.down, character.died, and character.recovered for <paramref name="character"/> on each state transition. Returns whether it raised any.</summary>
    internal static bool RaiseFall(Character character, bool down, bool inParty, long nowMs, Func<DomainContext> context, DomainRegistry domains)
    {
        Fall before = character.Durable.FallRaised;
        Fall now = character.Durable.Dead ? Fall.Dead : down ? Fall.Down : Fall.None;
        character.Durable.FallRaised = now;
        CharacterFellRaised raised = new(character.Id, character.Template?.QualifiedId ?? "", inParty, nowMs);
        if (now != Fall.None && before == Fall.None)
        {
            domains.Raise(RpgHooks.CharacterDown, context(), raised);
        }

        if (now == Fall.Dead && before != Fall.Dead)
        {
            domains.Raise(RpgHooks.CharacterDied, context(), raised);
        }

        if (now == Fall.None && before != Fall.None)
        {
            domains.Raise(RpgHooks.CharacterRecovered, context(), raised);
        }

        return now != before;
    }
}
