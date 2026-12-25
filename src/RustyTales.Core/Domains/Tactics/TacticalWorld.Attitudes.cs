using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// Who here is hostile to whom. It goes one way and is asked of characters, so two in one body can feel differently:
/// a body is hostile to another when anyone standing in it is to anyone standing in the other.
/// </summary>
internal sealed partial class TacticalWorld
{
    /// <summary>Why a character that was attacked is hostile, as its attitude's reason says.</summary>
    private const string Attacked = "attacked";

    /// <summary>Whether <paramref name="from"/> is hostile to <paramref name="to"/>, and both are here and up.</summary>
    internal bool IsHostile(TacticalBody from, TacticalBody to) =>
        // Whether anyone still stands is read from their tracks, so it is asked last.
        from != to && IsFoe(from, to) && !IsAwayFighting(from) && !IsAwayFighting(to) && !IsBodyDown(from) && !IsBodyDown(to);

    /// <summary>Whether <paramref name="actor"/> itself is hostile to <paramref name="to"/>, which is here and up.</summary>
    internal bool IsHostile(Actor actor, TacticalBody to) =>
        actor.Body != to && IsFoe(actor.Body, to, actor.Member) && !IsAwayFighting(to) && !IsBodyDown(to);

    /// <summary>
    /// Whether an action of <paramref name="actor"/> that hits foes may strike <paramref name="body"/>: one it is
    /// hostile to, or the one it was told to aim at (<paramref name="named"/>), unless everyone there is its friend.
    /// </summary>
    private bool MayStrike(Actor actor, TacticalBody body, string? named) =>
        IsHostile(actor, body) || (body.Id == named && !IsBodyDown(body) && !IsFriend(actor, body));

    private bool IsFriend(Actor actor, TacticalBody to) =>
        Within(to, PlacementOf(to)).All(member => Setup.Feels(actor.Member, PlacementOf(actor.Body), actor.Body.Provoked, member, PlacementOf(to), Campaign.Party) == Attitude.Friendly);

    /// <summary>How <paramref name="from"/> feels about <paramref name="to"/>, who are both here.</summary>
    internal Attitude Feels(Actor from, Actor to) =>
        Setup.Feels(from.Member, PlacementOf(from.Body), from.Body.Provoked, to.Member, PlacementOf(to.Body), Campaign.Party);

    /// <summary>Whether anyone standing in <paramref name="from"/> (or <paramref name="who"/> in it, standing or not) is hostile to anyone standing in <paramref name="to"/>.</summary>
    private bool IsFoe(TacticalBody from, TacticalBody to, Character? who = null)
    {
        BodyPlacement placement = PlacementOf(from);
        BodyPlacement other = PlacementOf(to);
        return HasOwnFeelings(from, placement) || HasOwnFeelings(to, other)
            ? IsFoeOfItsOwn(from, placement, to, other, who)
            : Setup.FactionAttitude(placement.Faction, other.Faction) == Attitude.Hostile;
    }

    /// <summary>
    /// <see cref="IsFoe"/>, asked of each character. Whether someone still stands is an expression to evaluate, so it is
    /// asked last, and not of someone alone in a body: callers ask whether the body is down.
    /// </summary>
    private bool IsFoeOfItsOwn(TacticalBody from, BodyPlacement placement, TacticalBody to, BodyPlacement other, Character? who = null)
    {
        CharacterList party = Campaign.Party;
        foreach (Character? feeling in who is null ? Within(from, placement) : [who])
        {
            foreach (Character? about in Within(to, other))
            {
                if (Setup.Feels(feeling, placement, from.Provoked, about, other, party) == Attitude.Hostile
                    && !DownAmongOthers(about, to, other)
                    && (who is not null || !DownAmongOthers(feeling, from, placement)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// <see cref="IsFoeOfItsOwn"/> both ways between <paramref name="body"/>, in which <paramref name="standing"/> are
    /// up, and <paramref name="other"/>, asking of each one there only once whether they stand.
    /// </summary>
    private (bool Foe, bool Threat) OpposeOfTheirOwn(TacticalBody body, BodyPlacement self, List<Character?> standing, TacticalBody other, BodyPlacement placement)
    {
        CharacterList party = Campaign.Party;
        (bool foe, bool threat) = (false, false);
        foreach (Character? member in Within(other, placement))
        {
            (bool hated, bool hates) = (false, false);
            foreach (Character? one in standing)
            {
                hated |= !foe && Setup.Feels(one, self, body.Provoked, member, placement, party) == Attitude.Hostile;
                hates |= !threat && Setup.Feels(member, placement, other.Provoked, one, self, party) == Attitude.Hostile;
            }

            if ((hated || hates) && !DownAmongOthers(member, other, placement))
            {
                (foe, threat) = (foe || hated, threat || hates);
                if (foe && threat)
                {
                    break;
                }
            }
        }

        return (foe, threat);
    }

    /// <summary>Whether <paramref name="member"/> is down in a body that others may still be standing in.</summary>
    private bool DownAmongOthers(Character? member, TacticalBody body, BodyPlacement placement) =>
        member is not null && (placement.Party || body.Members.Count > 1) && DefeatedRule.Holds(_context.Rules, member);

    /// <summary>The characters in <paramref name="body"/>, standing or not, or a single null for a body that acts as itself.</summary>
    private IEnumerable<Character?> Within(TacticalBody body, BodyPlacement placement)
    {
        if (placement.Party || placement.CompanionId is not null)
        {
            foreach (Actor actor in ActorsOf(body))
            {
                yield return actor.Member;
            }
        }
        else if (placement.Members.Count == 0)
        {
            yield return null;
        }
        else
        {
            foreach (string id in body.Members.Values)
            {
                if (Characters.Find(id) is Character member)
                {
                    yield return member;
                }
            }
        }
    }

    /// <summary>Whether anything but its faction says how <paramref name="body"/> feels: anyone in it has an attitude or a faction of their own, or it acts as itself and is roused.</summary>
    private bool HasOwnFeelings(TacticalBody body, BodyPlacement placement)
    {
        if (body.Provoked && placement.Members.Count == 0)
        {
            return true;
        }

        if (placement.Party || placement.CompanionId is not null)
        {
            foreach (Character member in Campaign.Party)
            {
                if (member.Attitudes.Count > 0 || member.Faction is not null)
                {
                    return true;
                }
            }

            return false;
        }

        foreach (string id in body.Members.Values)
        {
            if (Characters.Find(id) is Character member && (member.Attitudes.Count > 0 || member.Faction is not null))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The characters <paramref name="actor"/> can perceive who are hostile to it, nearest first, then by ID. A body with
    /// a behavior sees and hears as that says; any other sees whatever nothing blocks from view.
    /// </summary>
    internal List<string> Threats(Actor actor)
    {
        TacticalBehavior? behavior = BehaviorOf(actor.Body);
        List<(double Distance, string Id)> found = [];
        foreach (TacticalBody other in _bodies.Values.Where(other => IsHostile(other, actor.Body)))
        {
            List<Actor> hostile = [.. ActorsOf(other).Where(foe => foe.Member is not null && !Down(foe) && Feels(foe, actor) == Attitude.Hostile)];
            if (hostile.Count > 0 && (behavior is null ? Sees(actor.Body, other).Seen : Notices(actor.Body, behavior, other)))
            {
                double distance = IsContinuous ? Distance3D(actor.Body, other) : Steps(actor.Body, (other.X, other.Y));
                found.AddRange(hostile.Select(foe => (distance, foe.Id)));
            }
        }

        return [.. found.OrderBy(threat => threat.Distance).ThenBy(threat => threat.Id, StringComparer.Ordinal).Select(threat => threat.Id)];
    }

    /// <summary>
    /// <paramref name="attacker"/> strikes at <paramref name="struck"/>: everyone standing in it who has no attitude of
    /// their own to the attacker is now hostile to it, and so are their allies near enough to come to their help
    /// (<c>aggro_radius</c>, <c>provocation_radius</c>). A blow from their own party or faction changes nothing.
    /// </summary>
    internal void ProvokeAround(TacticalBody struck, Actor? attacker)
    {
        if (attacker is null || attacker.Body == struck)
        {
            return;
        }

        BodyPlacement placement = PlacementOf(struck);
        string attackerFaction = attacker.Member?.Faction ?? PlacementOf(attacker.Body).Faction;
        if (string.Equals(placement.Faction, attackerFaction, StringComparison.Ordinal))
        {
            return;
        }

        Provoke(struck, attacker, attackerFaction);
        double radius = Math.Max(placement.AggroRadius, Setup.ProvocationRadius);
        if (radius <= 0)
        {
            return;
        }

        FactionRule? rule = Setup.Factions.GetValueOrDefault(placement.Faction);
        foreach (TacticalBody ally in _bodies.Values.ToList())
        {
            if (ally == struck || ally == attacker.Body)
            {
                continue;
            }

            BodyPlacement allyPlacement = PlacementOf(ally);
            bool helps = string.Equals(allyPlacement.Faction, placement.Faction, StringComparison.Ordinal)
                || (rule is not null && rule.Allies.Contains(allyPlacement.Faction));
            if (!helps || Distance3D(struck, ally) > radius)
            {
                continue;
            }

            bool before = ally.Provoked;
            Provoke(ally, attacker, attackerFaction);
            if (ally.Provoked && !before)
            {
                _context.Emit(new BodyProvokedFact(Area.QualifiedId, ally.Id, allyPlacement.Name, allyPlacement.Faction, attacker.Body.Id, NowMs));
            }
        }
    }

    /// <summary>Those standing in <paramref name="body"/> resent <paramref name="attacker"/>; one that then has a foe in it is roused and turns to it.</summary>
    private void Provoke(TacticalBody body, Actor attacker, string attackerFaction)
    {
        BodyPlacement placement = PlacementOf(body);
        string toward = attacker.Member is Character known ? Attitudes.TowardCharacter(known.Id) : Attitudes.TowardFaction(attackerFaction);
        bool byParty = InParty(attacker);
        foreach (Actor actor in ActorsOf(body).Where(actor => actor.Member is not null && !Down(actor)).ToList())
        {
            Character member = actor.Member!;
            if (Attitudes.Personal(member, attacker.Member, byParty, attackerFaction) is null && Feels(actor, attacker) != Attitude.Hostile)
            {
                member.Attitudes[toward] = new PersonalAttitude(Attitude.Hostile, Attacked, UntilCalm: true);
                _context.Raise(RpgHooks.CharacterProvoked, new CharacterProvokedRaised(member.Id, attacker.Member?.Id, attacker.Body.Id, Area.QualifiedId, NowMs));
            }
        }

        // The party and its companions are the player's to command, and one who spares the attacker isn't roused.
        if (placement.Party || placement.CompanionId is not null || (placement.Members.Count > 0 && !IsFoe(body, attacker.Body)))
        {
            return;
        }

        (body.Provoked, body.ProvokedBy) = (true, attacker.Member?.Id ?? attacker.Body.Id);
        if (body.Mind is BehaviorMind mind)
        {
            mind.ReturningHome = false;
        }

        WakeBodyToward(body, attacker.Body);
    }

    /// <summary><paramref name="body"/> gives up on whoever attacked it: it isn't roused, and hostile only to whom it was before.</summary>
    private void Calm(TacticalBody body)
    {
        (body.Provoked, body.ProvokedBy) = (false, null);
        foreach (Character member in body.Members.Values.Select(Characters.Find).OfType<Character>())
        {
            foreach (string toward in member.Attitudes.Where(own => own.Value.UntilCalm).Select(own => own.Key).ToList())
            {
                member.Attitudes.Remove(toward);
            }
        }
    }
}
