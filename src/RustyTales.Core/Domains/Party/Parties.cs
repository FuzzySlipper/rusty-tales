using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Simulations;

namespace RustyTales.Core.Domains;

/// <summary>
/// Parties over a running campaign, the player's and any other: who joins and leaves, where each one is, and what
/// becomes of its dead and its stash. Every way into or out of a party that isn't the player forming their own goes
/// through here.
/// </summary>
internal sealed class Parties(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private CharacterCollection Characters => State.Characters.AllCharacters;

    /// <summary>The party with this ID, or null.</summary>
    public CharacterParty? Find(string id) => Characters.FindParty(id);

    /// <summary>The characters <paramref name="ids"/> name, and everyone in the parties named, each once. Null, and why, when one of the IDs names nobody.</summary>
    internal List<Character>? Named(IEnumerable<string> ids, out string? problem)
    {
        List<Character> found = [];
        foreach (string id in ids)
        {
            IEnumerable<Character>? named = Characters.Find(id) is Character one ? [one] : Find(id)?.Members;
            if (named is null)
            {
                problem = $"no character or party has the ID '{id}'.";
                return null;
            }

            found.AddRange(named.Where(who => !found.Contains(who)));
        }

        problem = null;
        return found;
    }

    public bool IsPlayers(CharacterParty party) => party == State.Characters.PlayerParty;

    /// <summary>What the party with this ID carries that belongs to no one member, or null when there is no such party.</summary>
    public Pack? StashOf(string? id) => id is null || Find(id) is not CharacterParty party ? null : IsPlayers(party) ? State.Inventory : party.Stash;

    /// <summary>Where <paramref name="party"/> is while it travels together, or null.</summary>
    public Whereabouts? At(CharacterParty party) =>
        IsPlayers(party) ? (runner.PartyAway ? null : Whereabouts.OfPartyMember(new CampaignContext(runner, null, []), -1))
        : party is { Together: true, Position: CharacterPosition at } ? Whereabouts.Of(runner, at)
        : null;

    /// <summary>Whether anyone in <paramref name="party"/> is up.</summary>
    public bool Stands(CharacterParty party) => party.Members.Any(member => !IsDown(member));

    private bool IsDown(Character member) => member.HasVitals && DefeatedRule.Holds(runner.Rules, member);

    /// <summary>Who acts for <paramref name="party"/> on the map: its leader, or the first member still up while the leader is down.</summary>
    public Character? ActingLeader(CharacterParty party) =>
        party.Leader is Character leader && IsDown(leader) ? party.Members.FirstOrDefault(member => !IsDown(member)) ?? leader : party.Leader;

    /// <summary>
    /// Adds <paramref name="character"/> to <paramref name="party"/>, at place <paramref name="index"/> or last. Whoever is
    /// in another party leaves it first. Returns why not, or null.
    /// </summary>
    public string? Join(CharacterParty party, Character character, int? index, List<PlayFact> facts)
    {
        if (character.Party == party)
        {
            return $"{character.Name} is already in {party.Name}.";
        }

        if (IsPlayers(party) && State.Party.Count >= PartyDomain.SizeOf(State.Campaign).Max)
        {
            return "the party is at its campaign maximum.";
        }

        if (runner.Claims.JoinRefusal(party, character) is string directed)
        {
            return directed;
        }

        (GroupState, GroupClaim)? claim = runner.Claims.Of(character);
        if (WhyNotFree([character]) is string kept)
        {
            return kept;
        }

        // They come from where they stand, alone or with the party they leave; the first of a party that travels together brings it there.
        CharacterPosition? own = character.Party is CharacterParty before ? PositionOf(before, character) : character.Position;
        if (character.Party is CharacterParty left)
        {
            PutOut(left, character, facts);
        }

        Tactics.TacticsDomain.Find(State.Domains)?.TakeOut(character.Id);
        int at = Math.Clamp(index ?? party.Members.Count, 0, party.Members.Count);
        party.Members.Insert(at, character);
        if (!IsPlayers(party) && party.Together && party.Members.Count == 1 && party.Position is null && own is not null)
        {
            Place(party, own);
        }
        else if (!party.Together && character.Position is null && own is not null)
        {
            Whereabouts.Set(runner, character, own);
        }

        runner.Claims.Joined(party, character, claim, facts);
        if (IsPlayers(party))
        {
            runner.Packs.Settle(State);
            Tactics.PartyFormation.Settle(runner.Rules, State);
        }

        SystemicDomain.MarkClockIndexDirty(State);
        facts.Add(Changed(true, party, character));
        return null;
    }

    /// <summary>Why <paramref name="leaving"/>, together, can't leave the parties they are in for another, or null.</summary>
    internal string? WhyNotFree(IReadOnlyList<Character> leaving)
    {
        int players = leaving.Count(State.Party.Contains);
        return players == 0 ? null
            : State.Characters.PlayerParty is null ? $"{State.Party[0].Name} is the player's character, who is in no party."
            : State.Party.Count - players < PartyDomain.SizeOf(State.Campaign).Min ? "leaving would take the party below its campaign minimum."
            : null;
    }

    /// <summary>
    /// Takes <paramref name="character"/> out of their party and leaves them standing where it is now. The others go on
    /// with the stash; the last to leave ends the party. Returns why not, or null.
    /// </summary>
    public string? Leave(Character character, List<PlayFact> facts)
    {
        if (character.Party is not CharacterParty party)
        {
            return $"{character.Name} is in no party.";
        }

        if (WhyNotFree([character]) is string kept)
        {
            return kept;
        }

        PartWith(party, character, facts);
        return null;
    }

    private void PartWith(CharacterParty party, Character character, List<PlayFact> facts)
    {
        CharacterPosition? here = PositionOf(party, character);
        PutOut(party, character, facts);
        Whereabouts.Set(runner, character, here);
    }

    /// <summary>
    /// After <paramref name="character"/> died: a party that leaves its dead leaves them lying where they fell. It keeps
    /// them when nobody else in it stands, since then the whole party has fallen and lies there together. In a fight on
    /// a separate screen this waits for its end. The campaign's minimum is for those who choose to go, not for the dead.
    /// </summary>
    public void LeaveIfDead(Character character, DiceRoller dice, List<PlayFact> facts)
    {
        if (State.PendingCombat is null && character.Durable.Dead && character.Party is { LeavesFallen: true } party && Stands(party))
        {
            PartWith(party, character, facts);
            Tactics.TacticalWorld.LeaveBehind(new CampaignContext(runner, dice, facts), character, pays: !IsPlayers(party));
        }
    }

    /// <summary>
    /// Whether <paramref name="who"/>, down, has anything on them to take. What a party carried in common is found on
    /// its leader once nobody in it stands.
    /// </summary>
    public bool HasBelongings(Character who) =>
        Tactics.FallenBody.Carries(who) || (HoldsStash(who) is CharacterParty party && (party.Stash.Count > 0 || party.Balances.Values.Any(amount => amount > 0)));

    /// <summary>Puts what the fallen party <paramref name="who"/> led carried in common on them, before they are searched or lost.</summary>
    public void YieldStash(Character who)
    {
        if (HoldsStash(who) is not CharacterParty party)
        {
            return;
        }

        foreach (ItemCopy copy in party.Stash.Copies.ToList())
        {
            who.Pack.AddRect(copy, runner.Packs.Columns, runner.Packs.Spaces);
        }

        foreach ((string currency, decimal amount) in party.Balances)
        {
            who.Balances[currency] = checked(who.Balances.GetValueOrDefault(currency) + amount);
        }

        party.Stash.Clear();
        party.Balances.Clear();
        SystemicDomain.MarkClockIndexDirty(State);
    }

    private CharacterParty? HoldsStash(Character who) =>
        who.Party is CharacterParty party && !IsPlayers(party) && party.Leader == who && !Stands(party) ? party : null;

    private PartyFact Changed(bool joined, CharacterParty party, Character character) =>
        new(joined, character.Id, character.Template, character.Name, party.Members.Count, party.Id, IsPlayers(party) ? null : party.Name);

    /// <summary>Where <paramref name="character"/> would stand if they left <paramref name="party"/> now.</summary>
    private CharacterPosition? PositionOf(CharacterParty party, Character character)
    {
        if (IsPlayers(party))
        {
            return runner.PartyAway ? null : PlayerPosition();
        }

        return party.Together ? party.Position : character.Position;
    }

    /// <summary>Where the player's characters are, as a position.</summary>
    internal CharacterPosition PlayerPosition()
    {
        Whereabouts at = Whereabouts.OfPartyMember(new CampaignContext(runner, null, []), -1);
        return new CharacterPosition(State.Area, State.X, State.Y, State.Facing, ContinuousAreaConfig.IsContinuous(State.Area) ? new SpatialVec3(at.X, at.Y, at.Z) : null);
    }

    /// <summary>Takes <paramref name="character"/> out of <paramref name="party"/>, which ends when they were its last. Whoever calls this says where they are next.</summary>
    internal void PutOut(CharacterParty party, Character character, List<PlayFact> facts)
    {
        if (IsPlayers(party))
        {
            // Whoever travelled with the player stays in the campaign, whatever becomes of them.
            character.Keep ??= true;
        }

        if (IsPlayers(party) && ReferenceEquals(State.ViewedCharacter, character))
        {
            State.ViewedCharacter = null;
            State.Picture = null;
        }

        CharacterPosition? here = PositionOf(party, character);
        (GroupState, GroupClaim)? claim = runner.Claims.Of(character);
        Tactics.TacticsDomain.Find(State.Domains)?.TakeOut(character.Id);
        party.Members.Remove(character);
        runner.Claims.Left(party, character, claim, facts);
        SystemicDomain.MarkClockIndexDirty(State);
        facts.Add(Changed(false, party, character));
        if (IsPlayers(party))
        {
            Tactics.PartyFormation.Settle(runner.Rules, State);
        }
        else if (party.Members.Count == 0)
        {
            Disband(party, character, here);
        }
    }

    /// <summary>Ends a party whose <paramref name="last"/> member has left it at <paramref name="here"/>: its stash is put down there, or goes to them when they are on no map.</summary>
    private void Disband(CharacterParty party, Character last, CharacterPosition? here)
    {
        foreach (ItemCopy copy in party.Stash.Copies.ToList())
        {
            if (here is null)
            {
                last.Pack.AddRect(copy, runner.Packs.Columns, runner.Packs.Spaces);
            }
            else if (ContinuousAreaConfig.IsContinuous(here.Area))
            {
                Whereabouts at = Whereabouts.Of(runner, here);
                Puzzles.AddFloorItemToState(State, here.Area, here.X, here.Y, copy, 1, at.X, at.Y, at.Z);
            }
            else
            {
                Puzzles.AddFloorItemToState(State, here.Area, here.X, here.Y, copy);
            }
        }

        party.Stash.Clear();
        foreach ((string currency, decimal amount) in party.Balances)
        {
            last.Balances[currency] = checked(last.Balances.GetValueOrDefault(currency) + amount);
        }

        runner.Claims.Ended(party);
        Characters.Remove(party);
        runner.Actors.ScheduleRoute(party);
    }

    /// <summary>Puts <paramref name="party"/> somewhere, or takes it off the map for null: as one, or each of its members. The player's goes by its own commands.</summary>
    public void Place(CharacterParty party, CharacterPosition? position)
    {
        Tactics.TacticsState? tactics = Tactics.TacticsDomain.Find(State.Domains);
        if (party.Together)
        {
            foreach (string member in party.Members.Ids.ToList())
            {
                tactics?.TakeOut(member);
            }

            Characters.Place(party, position);
            party.Anchor = position is null ? null : (position.X, position.Y);
            if (ActingLeader(party) is Character leader)
            {
                BehaviorCapability.For(leader).Waypoint = 0;
            }
        }
        else
        {
            foreach (Character member in party.Members.ToList())
            {
                Whereabouts.Set(runner, member, position);
            }
        }

        SystemicDomain.MarkClockIndexDirty(State);
        runner.Actors.ScheduleRoute(party);
    }

    /// <summary>
    /// Has <paramref name="party"/> travel as one, or each member by themselves. Those who gather do so where their leader
    /// is, and those who part stand where the party was. Returns why not, or null.
    /// </summary>
    public string? SetTogether(CharacterParty party, bool together)
    {
        if (party.Together == together)
        {
            return null;
        }

        if (together && runner.Claims.GatherRefusal(party.Name, party.Members) is string refusal)
        {
            return refusal;
        }

        (GroupState, GroupClaim)? claim = party.Members.FirstOrDefault(member => !member.Durable.Dead) is Character living ? runner.Claims.Of(living) : null;
        CharacterPosition? here = together ? ActingLeader(party)?.Position : party.Position;
        if (together)
        {
            foreach (Character member in party.Members)
            {
                Characters.Place(member, null);
            }
        }
        else
        {
            Characters.Place(party, null);
        }

        party.Together = together;
        Place(party, here);
        runner.Claims.Regrouped(party, claim);
        return null;
    }
}

/// <summary>A party was placed somewhere, or taken off the map (no area).</summary>
public sealed record PartyPlacedFact(string Party, string Name, string? Area, int? X, int? Y, bool Silent = false) : PlayFact
{
    public override string Kind => "party_placed";

    public override bool TraceOnly => Silent;

    public override string Describe() => Area is null ? $"{Name} is on no map now." : $"{Name} is at ({X},{Y}) in {Area} now.";

    public override (string Key, object Value)? Details => ("party", new { id = Party, name = Name, area = Area, at = Area is null ? null : new[] { X!.Value, Y!.Value } });
}
