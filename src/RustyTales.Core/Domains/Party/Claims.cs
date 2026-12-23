using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Simulations;

namespace RustyTales.Core.Domains;

/// <summary>Someone a claim is about: a character by themselves, or a party that travels as one.</summary>
internal readonly record struct Directed(Character? Character, CharacterParty? Party)
{
    public string Id => Character?.Id ?? Party!.Id;

    public string Name => Character?.Name ?? Party!.Name;

    /// <summary>Everyone it is about.</summary>
    public IReadOnlyList<Character> Members => Character is null ? [.. Party!.Members] : [Character];
}

/// <summary>
/// Which group of a simulation directs whom. A claim is the right to say where someone goes, and nothing more: their
/// wounds, belongings and party stay the campaign's own. Whoever is directed is never in the area being played, so a
/// group hands people over there, and takes them away from there by claiming them off the map.
/// The claims themselves are saved with the groups (<see cref="GroupState.Directs"/>).
/// </summary>
internal sealed class Claims(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private static SimulationsState? Groups(CampaignState state) => state.Domains.Find(SimulationsSection.Instance);

    /// <summary>The area being played, or null while the player is on a journey and in none.</summary>
    public string? LiveArea => Groups(State)?.SetOutFrom is null ? State.Area.QualifiedId : null;

    /// <summary>The group whose request is being carried out, or null.</summary>
    public GroupState? Requester => Groups(State)?.Requester;

    /// <summary>What the clocks conditions count on read now.</summary>
    public ConditionClocks Clocks => new(State.Time.GameMs, State.Clock.PresentMs, State.ElapsedSteps, runner.Calendar);

    /// <summary>What a claim on <paramref name="character"/> is kept under: the party they travel with, or themselves.</summary>
    private static string UnitOf(Character character) => character.Party is { Together: true } party ? party.Id : character.Id;

    /// <summary>The group that directs <paramref name="character"/>, by themselves or with the party they travel with, or null. Nobody directs the dead.</summary>
    public static GroupState? DirectorOf(CampaignState state, Character character) =>
        character.Durable.Dead ? null : Groups(state)?.DirectorOf(UnitOf(character));

    /// <inheritdoc cref="DirectorOf(CampaignState, Character)"/>
    public GroupState? DirectorOf(Character character) => DirectorOf(State, character);

    /// <summary>The group that directs <paramref name="party"/> as one, or null, as for one whose members go their own ways.</summary>
    public GroupState? DirectorOf(CharacterParty party) => party.Together ? Groups(State)?.DirectorOf(party.Id) : null;

    private GroupState? DirectorOf(Directed who) => who.Character is Character character ? DirectorOf(character) : DirectorOf(who.Party!);

    /// <summary>The claim on <paramref name="character"/>, or null when nobody directs them.</summary>
    public GroupClaim? ClaimOn(Character character) => DirectorOf(character)?.Directs[UnitOf(character)];

    /// <summary>Whether the timers of <paramref name="character"/>'s conditions wait while a group directs them.</summary>
    public static bool Holds(CampaignState state, Character character) =>
        DirectorOf(state, character) is GroupState group && group.Directs[UnitOf(character)].Hold;

    /// <summary>Whether the timers of the conditions on whatever is at <paramref name="place"/> wait: on someone held, or on what they wear or carry.</summary>
    public static bool Holds(CampaignState state, EntityPlace place)
    {
        CharacterCollection characters = state.Characters.AllCharacters;
        if (place.CharacterId is string id)
        {
            return characters.Find(id) is Character holder && Holds(state, holder);
        }

        // What a party has in common goes with it, or with its leader when its members go their own ways.
        return place.PartyId is string partyId && characters.FindParty(partyId) is CharacterParty party
            && (party.Together ? Groups(state)?.DirectorOf(party.Id) is GroupState group && group.Directs[party.Id].Hold
                : party.Leader is Character leader && Holds(state, leader));
    }

    /// <summary>Holds the timers in <paramref name="conditions"/>, or lets held ones go on from now. Returns whether that changed anything.</summary>
    public bool HoldTimers(ConditionSet conditions, bool held) => (held || conditions.AnyHeld) && conditions.Hold(held, Clocks);

    private DomainContext Context(List<PlayFact> facts) => new CampaignContext(runner, null, facts);

    /// <summary>Drops claims on people a changed module or save no longer has.</summary>
    public void Settle()
    {
        CharacterCollection characters = State.Characters.AllCharacters;
        foreach (GroupState group in Groups(State)?.All.ToList() ?? [])
        {
            foreach ((string id, GroupClaim claim) in group.Directs.ToList())
            {
                bool known = claim.Party
                    ? characters.FindParty(id) is { Together: true } party && !runner.Parties.IsPlayers(party)
                    : characters.Find(id) is Character character && UnitOf(character) == id && !State.Party.Contains(character);
                if (!known)
                {
                    Sdk.Simulations.Groups.Release(Context([]), id);
                }
            }
        }

        characters.Removing = Removed;
    }

    /// <summary>Why <paramref name="who"/> can't be directed by any group, or null.</summary>
    private string? Unfit(Directed who)
    {
        if (who.Members.All(member => member.Durable.Dead))
        {
            return who.Party is null ? $"{who.Name} is dead." : $"nobody in {who.Name} is alive.";
        }

        if (who.Members.FirstOrDefault(member => member.Waits != Waiting.No) is Character waiting)
        {
            return $"{waiting.Name} waits for the player's party.";
        }

        return who.Members.FirstOrDefault(State.IsFighting) is Character fighting ? $"{fighting.Name} is in a fight." : null;
    }

    private static string Describe(GroupState group) => $"{group.Simulation} \"{group.Id}\"";

    /// <summary>
    /// Has <paramref name="group"/> direct <paramref name="who"/>, whom nobody directs. Returns why not, or null; then nothing changed.
    /// </summary>
    /// <param name="split">Whether a character leaves the party they travel with to come under the claim.</param>
    /// <param name="to">Where they go, with <paramref name="placed"/>: a place, or null for no map. Without it they stay where they are.</param>
    public string? Claim(GroupState group, IReadOnlyList<Directed> who, bool hold, bool split, bool placed, CharacterPosition? to, IReadOnlyList<ResolvedItemPlace> cargo, DiceRoller dice, List<PlayFact> facts)
    {
        string? live = LiveArea;
        foreach (Directed one in who)
        {
            if (Unfit(one) is string unfit)
            {
                return unfit;
            }

            if (DirectorOf(one) is GroupState other)
            {
                return $"{one.Name} is directed by {Describe(other)} already; transfer_claim passes them on.";
            }

            if (live is not null && (placed ? to?.Area.QualifiedId : AreaOf(one)) == live)
            {
                return $"{one.Name} would still be in the area being played; give a position elsewhere, or null.";
            }
        }

        Take(cargo, who[0], split, dice, facts);
        foreach (Directed one in who)
        {
            Part(one, split, facts);
            if (placed)
            {
                Place(one, to, facts);
            }
            else
            {
                Stay(one);
            }

            Sdk.Simulations.Groups.Claim(Context(facts), group, one.Id, new GroupClaim(one.Party is not null, hold));
            Changed(one);
            facts.Add(new ClaimFact("claimed", one.Id, one.Name, group.Simulation, group.Id));
        }

        TellOthers(GroupNews.Given, group, who, facts);
        return null;
    }

    /// <summary>Has <paramref name="group"/> direct <paramref name="who"/> in place of whichever group does. Returns why not, or null; then nothing changed.</summary>
    /// <param name="hold">Whether their timers wait; null for as they do now.</param>
    public string? Transfer(GroupState group, IReadOnlyList<Directed> who, bool? hold, bool split, IReadOnlyList<ResolvedItemPlace> cargo, DiceRoller dice, List<PlayFact> facts)
    {
        foreach (Directed one in who)
        {
            if (Unfit(one) is string unfit)
            {
                return unfit;
            }

            if (DirectorOf(one) is not GroupState now)
            {
                return $"nobody directs {one.Name}; claim them instead.";
            }

            if (now == group)
            {
                return $"{Describe(group)} directs {one.Name} already.";
            }
        }

        List<(Directed One, GroupState From, GroupClaim Claim)> passed =
            [.. who.Select(one => (one, DirectorOf(one)!, one.Character is Character character ? ClaimOn(character)! : DirectorOf(one)!.Directs[one.Id]))];
        Take(cargo, who[0], split, dice, facts);
        foreach ((Directed one, GroupState _, GroupClaim claim) in passed)
        {
            Part(one, split, facts);
            Sdk.Simulations.Groups.Claim(Context(facts), group, one.Id, new GroupClaim(one.Party is not null, hold ?? claim.Hold));
            Changed(one);
            facts.Add(new ClaimFact("transferred", one.Id, one.Name, group.Simulation, group.Id));
        }

        foreach (IGrouping<GroupState, (Directed One, GroupState From, GroupClaim Claim)> lost in passed.GroupBy(entry => entry.From))
        {
            TellOthers(GroupNews.Taken, lost.Key, [.. lost.Select(entry => entry.One)], facts);
        }

        TellOthers(GroupNews.Given, group, who, facts);
        return null;
    }

    /// <summary>
    /// Ends the claim on <paramref name="who"/>, who are where <paramref name="to"/> says from then on, also in the area being
    /// played. Returns why not, or null; then nothing changed.
    /// </summary>
    /// <param name="group">Who must direct them, or null for whoever does.</param>
    public string? HandOver(GroupState? group, IReadOnlyList<Directed> who, bool split, bool placed, CharacterPosition? to, IReadOnlyList<ResolvedItemPlace> cargo, DiceRoller dice, List<PlayFact> facts)
    {
        foreach (Directed one in who)
        {
            GroupState? now = DirectorOf(one);
            if (now is null || (group is not null && now != group))
            {
                return now is null ? $"nobody directs {one.Name}." : $"{one.Name} is directed by {Describe(now)}, not {Describe(group!)}.";
            }
        }

        List<(Directed One, GroupState From)> freed = [.. who.Select(one => (one, DirectorOf(one)!))];
        Take(cargo, who[0], split, dice, facts);
        foreach ((Directed one, GroupState from) in freed)
        {
            Part(one, split, facts);
            Sdk.Simulations.Groups.Release(Context(facts), one.Id);
            if (placed)
            {
                if (one.Character is Character follower)
                {
                    runner.Actors.PartFrom(follower, to);
                }

                Place(one, to, facts);
            }
            else if (one.Character is Character character)
            {
                runner.Actors.StayPut(character);
            }

            Changed(one);
            facts.Add(new ClaimFact("handed_over", one.Id, one.Name, from.Simulation, from.Id));
        }

        foreach (IGrouping<GroupState, (Directed One, GroupState From)> lost in freed.GroupBy(entry => entry.From))
        {
            TellOthers(GroupNews.Taken, lost.Key, [.. lost.Select(entry => entry.One)], facts);
        }

        return null;
    }

    /// <summary>Stops a group for good, and leaves whoever it directed where they are.</summary>
    public string? Stop(string simulation, string id)
    {
        CharacterCollection characters = State.Characters.AllCharacters;
        List<Directed> directed = Groups(State)?.Find(simulation, id) is GroupState group
            ? [.. group.Directs.Select(entry => entry.Value.Party ? new Directed(null, characters.FindParty(entry.Key)) : new Directed(characters.Find(entry.Key), null))]
            : [];
        if (Sdk.Simulations.Groups.Stop(Context([]), simulation, id) is string kept)
        {
            return kept;
        }

        foreach (Directed one in directed)
        {
            if (one.Character is Character character)
            {
                runner.Actors.StayPut(character);
            }

            Changed(one);
        }

        return null;
    }

    /// <summary>Tells <paramref name="group"/> what changed about whom it directs, unless it asked for that itself.</summary>
    private void TellOthers(string kind, GroupState group, IReadOnlyList<Directed> who, List<PlayFact> facts)
    {
        if (group != Requester)
        {
            Tell(kind, group, null, who, facts);
        }
    }

    private void Tell(string kind, GroupState group, string? area, IReadOnlyList<Directed> who, List<PlayFact> facts) =>
        Sdk.Simulations.Groups.Tell(Context(facts), group, News(kind, area, who));

    private GroupNews News(string kind, string? area, IReadOnlyList<Directed> who) => new(
        kind,
        State.Time.GameMs,
        area,
        [.. who.Where(one => one.Party is null).Select(one => one.Id)],
        [.. who.Where(one => one.Party is not null).Select(one => one.Id)]);

    /// <summary>Takes <paramref name="who"/>'s character out of the party they travel with, for <paramref name="split"/>.</summary>
    private void Part(Directed who, bool split, List<PlayFact> facts)
    {
        if (split && who.Character is { Party: { Together: true } } character)
        {
            runner.Parties.Leave(character, facts);
        }
    }

    /// <summary>Moves <paramref name="cargo"/> to what <paramref name="who"/> carries: a character's own pack, or what a party has in common.</summary>
    private void Take(IReadOnlyList<ResolvedItemPlace> cargo, Directed who, bool split, DiceRoller dice, List<PlayFact> facts)
    {
        if (cargo.Count == 0)
        {
            return;
        }

        // What comes last in a list or container goes first, so nothing taken moves what is still to be taken.
        Comparer<IReadOnlyList<int>> byPath = Comparer<IReadOnlyList<int>>.Create(static (one, other) =>
            one.Zip(other, (a, b) => a.CompareTo(b)).FirstOrDefault(order => order != 0) is int differs and not 0 ? differs : one.Count.CompareTo(other.Count));
        foreach (ResolvedItemPlace item in cargo.OrderByDescending(item => item.Place.Index).ThenByDescending(item => item.Place.SlotPosition).ThenByDescending(item => item.Place.ContainerPath, byPath))
        {
            item.Take();
        }

        Pack into = who.Character is Character character && (split || character.Party is not { Together: true }) ? character.Pack
            : (who.Party ?? who.Character!.Party)!.Stash;
        foreach (ResolvedItemPlace item in cargo)
        {
            into.AddRect(item.Copy, runner.Packs.Columns, runner.Packs.Spaces);
            facts.Add(new TextFact($"{who.Name} takes {item.Copy.DisplayName} from {item.HolderLabel}."));
        }

        Systemic.SystemicDomain.MarkClockIndexDirty(State);
        foreach (string area in cargo.Where(item => item.Place.Kind == EntityPlaceKind.FloorItem).Select(item => item.Place.AreaId!).Distinct(StringComparer.Ordinal))
        {
            runner.Puzzles.SyncWeightedTriggers(runner.Rules.Find(DefinitionTypes.Area, area, out _)!, dice, facts);
        }
    }

    /// <summary>The area <paramref name="who"/> is in now, or null for no map.</summary>
    private string? AreaOf(Directed who) =>
        (who.Character is Character character ? Whereabouts.Of(new CampaignContext(runner, null, []), character) : runner.Parties.At(who.Party!))?.Area;

    private void Place(Directed who, CharacterPosition? to, List<PlayFact> facts)
    {
        string? fromArea = AreaOf(who);
        string? toArea = to?.Area.QualifiedId;
        bool silent = !runner.IsNoticeableArea(fromArea, toArea);
        if (who.Party is CharacterParty party)
        {
            runner.Parties.Place(party, to);
            facts.Add(new PartyPlacedFact(party.Id, party.Name, toArea, to?.X, to?.Y, Silent: silent));
        }
        else
        {
            Whereabouts.Set(runner, who.Character!, to);
            facts.Add(new CharacterPlacedFact(who.Id, who.Name, toArea, to?.X, to?.Y, Silent: silent));
        }
    }

    /// <summary>Writes down where <paramref name="who"/> is, since neither a schedule nor a body on the map moves them from now on.</summary>
    private void Stay(Directed who)
    {
        TacticsState? tactics = TacticsDomain.Find(State.Domains);
        if (who.Character is Character character)
        {
            if (tactics?.WhereIs(character.Id) is (_, { IsPerson: false }, _) && Whereabouts.Of(new CampaignContext(runner, null, []), character) is Whereabouts at)
            {
                Definition area = runner.Rules.Find(DefinitionTypes.Area, at.Area, out _)!;
                Whereabouts.Set(runner, character, new CharacterPosition(area, at.CellX, at.CellY, at.Facing, ContinuousAreaConfig.IsContinuous(area) ? new SpatialVec3(at.X, at.Y, at.Z) : null));
                return;
            }

            runner.Actors.KeepPlace(character);
        }

        foreach (Character member in who.Members)
        {
            tactics?.TakeOut(member.Id);
        }
    }

    /// <summary>After a claim on <paramref name="who"/> began, passed on or ended: their timers and turns go by the new one.</summary>
    private void Changed(Directed who)
    {
        State.Characters.AllCharacters.TimersChanged();
        Systemic.SystemicDomain.MarkClockIndexDirty(State);
        if (who.Party is CharacterParty party)
        {
            runner.Actors.ScheduleRoute(party);
        }
    }

    /// <summary>
    /// Why <paramref name="character"/> can't come into <paramref name="party"/> as things are directed, or null. One group
    /// directs everyone in a party that travels as one, and nobody directs the player's.
    /// </summary>
    public string? JoinRefusal(CharacterParty party, Character character)
    {
        if (DirectorOf(character) is not GroupState own)
        {
            return null;
        }

        if (runner.Parties.IsPlayers(party))
        {
            return $"{character.Name} is directed by {Describe(own)}, which must hand them over first.";
        }

        return !party.Together || party.Members.Count == 0 || DirectorOf(party) == own
            ? null
            : $"{character.Name} is directed by {Describe(own)} and {party.Name} is not; one group directs everyone who travels together.";
    }

    /// <summary>After <paramref name="character"/> joined <paramref name="party"/>: whoever joins a party that travels as one comes under its claim, and the first in brings theirs.</summary>
    /// <param name="claim">The claim there was on them before, or null.</param>
    public void Joined(CharacterParty party, Character character, (GroupState Group, GroupClaim Claim)? claim, List<PlayFact> facts)
    {
        if (!party.Together)
        {
            return;
        }

        Sdk.Simulations.Groups.Release(Context(facts), character.Id);
        if (claim is (GroupState group, GroupClaim own) && party.Members.Count == 1)
        {
            Sdk.Simulations.Groups.Claim(Context(facts), group, party.Id, own with { Party = true });
        }

        Changed(new Directed(null, party));
    }

    /// <summary>The group that directs <paramref name="character"/> and how, or null.</summary>
    public (GroupState Group, GroupClaim Claim)? Of(Character character) =>
        DirectorOf(character) is GroupState group ? (group, group.Directs[UnitOf(character)]) : null;

    /// <summary>After <paramref name="character"/> left <paramref name="party"/>: whoever directed it directs them still, and it too while anyone in it lives.</summary>
    public void Left(CharacterParty party, Character character, (GroupState Group, GroupClaim Claim)? claim, List<PlayFact> facts)
    {
        if (!party.Together || DirectorOf(party) is null)
        {
            return;
        }

        if (claim is (GroupState group, GroupClaim shared))
        {
            Sdk.Simulations.Groups.Claim(Context(facts), group, character.Id, shared with { Party = false });
        }

        if (party.Members.All(member => member.Durable.Dead))
        {
            Sdk.Simulations.Groups.Release(Context(facts), party.Id);
        }

        Changed(new Directed(character, null));
    }

    /// <summary>
    /// Why whoever runs an operation can't put <paramref name="who"/> at <paramref name="to"/>, or null: only the group that
    /// directs someone moves them, and never to where the player is, since they would stand there with no life of their own.
    /// </summary>
    public string? MoveRefusal(IEnumerable<Character> who, CharacterPosition? to)
    {
        foreach (Character one in who)
        {
            if (DirectorOf(one) is not GroupState group)
            {
                continue;
            }

            if (group != Requester)
            {
                return $"{one.Name} is directed by {Describe(group)}, and only its own requests move them.";
            }

            if (to is not null && to.Area.QualifiedId == LiveArea)
            {
                return $"{one.Name} is directed by {Describe(group)}; hand_over puts them in the area being played.";
            }
        }

        return null;
    }

    /// <summary>Why <paramref name="members"/> can't travel as one, as <paramref name="party"/>, or null.</summary>
    public string? GatherRefusal(string party, IEnumerable<Character> members) =>
        members.Where(member => !member.Durable.Dead).Select(DirectorOf).Distinct().Count() > 1
            ? $"{party} can't travel as one: its members aren't all directed by one group, or by none."
            : null;

    /// <summary>After <paramref name="party"/> began to travel as one, or stopped: the claim on its members becomes one on it, or the other way round.</summary>
    /// <param name="claim">The claim there was before on it, or on its members.</param>
    public void Regrouped(CharacterParty party, (GroupState Group, GroupClaim Claim)? claim)
    {
        if (claim is not (GroupState group, GroupClaim shared))
        {
            return;
        }

        DomainContext context = Context([]);
        foreach (Character member in party.Members.Where(member => !member.Durable.Dead))
        {
            if (party.Together)
            {
                Sdk.Simulations.Groups.Release(context, member.Id);
            }
            else
            {
                Sdk.Simulations.Groups.Claim(context, group, member.Id, shared with { Party = false });
            }
        }

        if (party.Together)
        {
            Sdk.Simulations.Groups.Claim(context, group, party.Id, shared with { Party = true });
        }
        else
        {
            Sdk.Simulations.Groups.Release(context, party.Id);
        }

        Changed(new Directed(null, party));
    }

    /// <summary>A party has ended, and with it the claim on it.</summary>
    public void Ended(CharacterParty party) => Sdk.Simulations.Groups.Release(Context([]), party.Id);

    /// <summary>
    /// Tells the group that directs <paramref name="character"/> that they are down or have died, at this moment and before
    /// anything else hears of it. A death ends the claim: on a party, once nobody in it lives.
    /// </summary>
    public void Fell(Character character, bool died, List<PlayFact> facts)
    {
        string unit = UnitOf(character);
        if (Groups(State)?.DirectorOf(unit) is not GroupState group)
        {
            return;
        }

        CharacterParty? party = character.Party is { Together: true } theirs ? theirs : null;
        bool ends = died && (party is null || party.Members.All(member => member.Durable.Dead));
        List<Directed> who = [new Directed(character, null)];
        if (ends && party is not null)
        {
            who.Add(new Directed(null, party));
        }

        Tell(died ? GroupNews.Died : GroupNews.Down, group, null, who, facts);
        if (ends)
        {
            Sdk.Simulations.Groups.Release(Context(facts), unit);
            Changed(who[^1]);
            facts.Add(new ClaimFact("ended", unit, who[^1].Name, group.Simulation, group.Id));
        }
        else if (died)
        {
            Changed(who[0]);
        }
    }

    /// <summary>Tells the group that directs <paramref name="character"/> that they are standing again (#12222).</summary>
    public void Recovered(Character character, List<PlayFact> facts)
    {
        string unit = UnitOf(character);
        if (Groups(State)?.DirectorOf(unit) is not GroupState group)
        {
            return;
        }

        Tell(GroupNews.Recovered, group, null, [new Directed(character, null)], facts);
    }

    /// <summary>Tells the group that directs <paramref name="character"/> that they are about to be gone from the game.</summary>
    private void Removed(Character character)
    {
        string unit = UnitOf(character);
        if (Groups(State)?.DirectorOf(unit) is not GroupState group)
        {
            return;
        }

        Tell(GroupNews.Removed, group, null, [new Directed(character, null)], []);
        if (character.Party is not { Together: true } party || party.Members.All(member => member == character || member.Durable.Dead))
        {
            Sdk.Simulations.Groups.Release(Context([]), unit);
        }
    }

    /// <summary>The player sets out on a journey, and is in no area until <see cref="PlayerArrives"/>.</summary>
    public void PlayerSetsOut(List<PlayFact> facts)
    {
        SimulationsState? all = Groups(State);
        if (all is null || all.SetOutFrom is not null)
        {
            return;
        }

        all.SetOutFrom = State.Area.QualifiedId;
        TellLeft(State.Area.QualifiedId, facts);
    }

    /// <summary>
    /// The player stands in an area they weren't in: every group tied to it, or with people there, is woken at once and hands over
    /// who is to be seen there. Nobody can see or do anything there before this ends. Whoever is still
    /// directed after it isn't there. Coming back from a journey to where it began is an arrival too.
    /// </summary>
    /// <param name="previous">The area the player was in before.</param>
    public void PlayerArrives(string previous, DiceRoller dice, List<PlayFact> facts)
    {
        SimulationsState? all = Groups(State);
        string area = State.Area.QualifiedId;
        if (all is null || (all.SetOutFrom is null && previous == area))
        {
            return;
        }

        if (all.SetOutFrom is null)
        {
            TellLeft(previous, facts);
        }

        all.SetOutFrom = null;
        List<GroupState> toAsk = [.. all.All.Where(group => group.Areas.Contains(area) || PeopleOf(group, area).Count > 0)];
        while (toAsk.Count > 0)
        {
            GroupState group = toAsk[0];
            toAsk.RemoveAt(0);
            if (all.Find(group.Simulation, group.Id) != group)
            {
                TakeAbsent();
                continue;
            }

            CampaignContext context = new(runner, dice, facts);
            bool answered = Sdk.Simulations.Groups.Visit(context, group, News(GroupNews.PlayerArrived, area, PeopleOf(group, area)));
            if (State.Area.QualifiedId != area)
            {
                // One of them sent the player elsewhere, where this has been done already.
                return;
            }

            if (!answered && group.Directs.Count > 0)
            {
                facts.Add(new PeopleAbsentFact(group.Simulation, group.Id, group.SetAside));
            }

            TakeAbsent();
        }

        // Whoever is directed now by a group that isn't still to answer, which may have been passed them by another's answer.
        void TakeAbsent()
        {
            foreach (Directed absent in all.All.Except(toAsk).SelectMany(group => PeopleOf(group, area)).ToList())
            {
                Place(absent, null, facts);
            }
        }
    }

    /// <summary>Whom <paramref name="group"/> directs in <paramref name="area"/>.</summary>
    private List<Directed> PeopleOf(GroupState group, string area)
    {
        CharacterCollection characters = State.Characters.AllCharacters;
        List<Directed> there = [];
        foreach ((string id, GroupClaim claim) in group.Directs)
        {
            Directed one = claim.Party ? new Directed(null, characters.FindParty(id)) : new Directed(characters.Find(id), null);
            if ((one.Character?.Position ?? one.Party?.Position)?.Area.QualifiedId == area)
            {
                there.Add(one);
            }
        }

        return there;
    }

    /// <summary>Tells the groups tied to <paramref name="area"/> that the player has left it, and who is still there, alive and with nobody to direct them.</summary>
    private void TellLeft(string area, List<PlayFact> facts)
    {
        List<Directed>? left = null;
        foreach (GroupState group in Groups(State)!.All.Where(group => group.Areas.Contains(area)).ToList())
        {
            left ??= LeftIn(area);
            Tell(GroupNews.PlayerLeft, group, area, left, facts);
        }
    }

    private List<Directed> LeftIn(string area)
    {
        CampaignContext context = new(runner, null, []);
        List<Directed> left = [];
        HashSet<string> withParty = new(StringComparer.Ordinal);
        foreach (CharacterParty party in runner.Actors.GoingAbout(area).Select(going => going.Party).OfType<CharacterParty>().ToList())
        {
            withParty.UnionWith(party.Members.Ids);
            if (DirectorOf(party) is null && party.Members.Any(member => !member.Durable.Dead))
            {
                left.Add(new Directed(null, party));
            }
        }

        left.AddRange(Whereabouts.IdsIn(context, area)
            .Where(id => !withParty.Contains(id))
            .Select(id => State.Characters.AllCharacters.Find(id)!)
            .Where(character => !State.Party.Contains(character) && !character.Durable.Dead && character.Waits == Waiting.No && DirectorOf(character) is null && !runner.Actors.GoesWithPlayer(character))
            .Select(character => new Directed(character, null)));
        return left;
    }
}

/// <summary>A group began to direct someone, or no longer does.</summary>
/// <param name="What"><c>claimed</c>, <c>transferred</c> to the group named, <c>handed_over</c> or, by a death, <c>ended</c>.</param>
public sealed record ClaimFact(string What, string Id, string Name, string Simulation, string Group) : PlayFact
{
    public override string Kind => "claim";

    public override bool TraceOnly => true;

    public override string Describe() => What switch
    {
        "claimed" or "transferred" => $"{Name} is directed by {Simulation} \"{Group}\" now.",
        _ => $"{Simulation} \"{Group}\" no longer directs {Name}.",
    };

    public override (string Key, object Value)? Details => ("claim", new { what = What, id = Id, name = Name, simulation = Simulation, group = Group });
}

/// <summary>The player came where a group's people might have been, and it couldn't say who is there.</summary>
public sealed record PeopleAbsentFact(string Simulation, string Group, bool SetAside) : PlayFact
{
    public override string Kind => "people_absent";

    public override string Describe() => SetAside
        ? $"The people {Simulation} \"{Group}\" directs aren't here: it was set aside after it failed."
        : $"The people {Simulation} \"{Group}\" directs aren't here: time has stopped, and it can't say where they are.";

    public override (string Key, object Value)? Details => ("group", new { simulation = Simulation, group = Group, set_aside = SetAside });
}
