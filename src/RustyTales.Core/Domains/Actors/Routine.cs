using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Domains;

/// <summary>One part of a schedule, read once.</summary>
/// <param name="Path">Where it stands in its definition.</param>
/// <param name="Area">The area it is spent in, or null where the character lives.</param>
/// <param name="Place">The place it is spent at, or null for the one the character lives at.</param>
internal sealed record RoutineSlot(string Path, JsonElement Json, bool Present, Definition? Area, CharacterPosition? Place);

/// <summary>What a character definition's <c>behavior</c> says about where it is, read once.</summary>
/// <param name="Home">Where it lives, or null when its definition gives no position.</param>
internal sealed record Routine(Definition Definition, JsonElement Behavior, CharacterPosition? Home, bool HasWhen, IReadOnlyList<RoutineSlot> Slots)
{
    /// <summary>Whether where it is depends on more than where it was put.</summary>
    public bool Varies => HasWhen || Slots.Count > 0;

    /// <summary>What <paramref name="definition"/> says, or null when it has no <c>behavior</c>.</summary>
    public static Routine? Of(RuleSet rules, Definition definition)
    {
        if (!definition.TryGet("behavior", out JsonElement behavior))
        {
            return null;
        }

        CharacterPosition? home = Placing.Written(rules, definition);
        List<RoutineSlot> slots = [];
        if (behavior.TryGetProperty("schedule", out JsonElement schedule))
        {
            for (int index = 0; index < schedule.GetArrayLength(); index++)
            {
                JsonElement slot = schedule[index];
                string path = $"$.behavior.schedule[{index}]";
                Definition? area = rules.TryReference(definition, $"{path}.area");
                CharacterPosition? place = (area ?? home?.Area) is Definition there
                    && (slot.TryGetProperty("at", out _) || slot.TryGetProperty("entry", out _))
                    ? Placing.Read(rules, slot, there, out _)
                    : null;
                bool present = !slot.TryGetProperty("present", out JsonElement shown) || shown.GetBoolean();
                slots.Add(new RoutineSlot(path, slot, present, area, place));
            }
        }

        return new Routine(definition, behavior, home, behavior.TryGetProperty("when", out _), slots);
    }
}

/// <summary>
/// The routine <paramref name="Character"/> is following now: which part of its schedule runs
/// (<see cref="CharacterBehavior.NoSlot"/> for none), where that has it stand, and where it is.
/// </summary>
/// <param name="Anchor">The place it keeps to, or null when it has none.</param>
/// <param name="At">Where it is.</param>
/// <param name="Party">The party <paramref name="Character"/> leads there, which all of it goes about as, or null for someone alone.</param>
/// <param name="After">ID of whom <paramref name="Character"/> follows, who stands at <paramref name="Anchor"/>, or null.</param>
internal sealed record Going(Character Character, Routine? Routine, int Index, CharacterPosition? Anchor, CharacterPosition At, CharacterParty? Party = null, string? After = null)
{
    /// <summary>The ID of who this is: the party's, or the character's.</summary>
    public string Id => Party?.Id ?? Character.Id;

    /// <summary>What it is called: the party's name, or the character's.</summary>
    public string Name => Party?.Name ?? Character.Name;

    /// <summary>Everyone who goes: the party's members in order, or the character alone.</summary>
    public IReadOnlyList<Character> Members => Party is null ? [Character] : [.. Party.Members];

    /// <summary>The part of its schedule that runs, or null.</summary>
    public RoutineSlot? Slot => Index >= 0 ? Routine!.Slots[Index] : null;

    /// <summary>A field of its behaviour: the running part's, else its own.</summary>
    public bool Field(string name, out JsonElement value, out string path)
    {
        if (Slot is RoutineSlot slot && slot.Json.TryGetProperty(name, out value))
        {
            path = $"{slot.Path}.{name}";
            return true;
        }

        path = $"$.behavior.{name}";
        value = default;
        return Routine is not null && Routine.Behavior.TryGetProperty(name, out value);
    }
}

public sealed partial class AreaActors
{
    private readonly Dictionary<Definition, Routine?> _routines = [];

    /// <summary>Who may come to each area by their schedule, by its qualified ID, worked out from the campaign's characters.</summary>
    private Dictionary<string, List<Character>>? _comers;

    /// <summary>The <see cref="CharacterCollection.Arrivals"/> that <see cref="_comers"/> was worked out for.</summary>
    private long _comersOf;

    /// <summary>Whose presence is being worked out, so a <c>when</c> that asks about the character itself finds it away.</summary>
    private readonly HashSet<string> _resolving = new(StringComparer.Ordinal);

    /// <summary>What <paramref name="character"/>'s definition says about where it goes, or null.</summary>
    internal Routine? RoutineOf(Character character)
    {
        if (character.Template is not Definition definition)
        {
            return null;
        }

        if (!_routines.TryGetValue(definition, out Routine? routine))
        {
            routine = Routine.Of(runner.Rules, definition);
            _routines[definition] = routine;
        }

        return routine;
    }

    /// <summary>
    /// Where <paramref name="character"/> is by itself, following its schedule, or null when it is on no map.
    /// Its stored position holds for the part of the schedule it was stored in. In the next part it walks from there
    /// when that is in the same area, and is simply there when it isn't. Someone who travels with a party goes where it does (<see cref="GoingOf(CharacterParty)"/>).
    /// </summary>
    internal Going? GoingOf(Character character)
    {
        if (Leader(character) is Character leader)
        {
            return GoingAfter(character, leader);
        }

        // Someone with no position was taken off the map, or travels with others.
        if (character.Position is not CharacterPosition stored)
        {
            return null;
        }

        if (RoutineOf(character) is not Routine routine)
        {
            return new Going(character, null, CharacterBehavior.NoSlot, stored, stored);
        }

        // A schedule doesn't move whoever a group directs.
        if (routine.Varies && runner.Claims.DirectorOf(character) is not null)
        {
            return BehaviorCapability.Of(character).Slot == CharacterBehavior.Away ? null : new Going(character, routine, CharacterBehavior.NoSlot, stored, stored);
        }

        // Whoever is down lies where they fell, whatever their day would have had them do.
        if (routine.Varies && character.HasVitals && Combat.DefeatedRule.Holds(runner.Rules, character))
        {
            return BehaviorCapability.Of(character).Slot == CharacterBehavior.Away ? null : new Going(character, routine, CharacterBehavior.NoSlot, stored, stored);
        }

        return GoingUpright(character, routine, stored);
    }

    /// <summary>Where the schedule of <paramref name="character"/> has it, as if it weren't down, or null when that is on no map.</summary>
    private Going? GoingUpright(Character character, Routine routine, CharacterPosition stored)
    {
        if (SlotNow(character, routine, stored) is not int index)
        {
            return null;
        }

        RoutineSlot? active = index >= 0 ? routine.Slots[index] : null;
        CharacterBehavior state = BehaviorCapability.Of(character);
        if (state.Held && state.Slot == index)
        {
            return new Going(character, routine, index, state.Station is (int x, int y) ? stored with { X = x, Y = y, Point = null } : stored, stored);
        }

        if (active is { Present: false })
        {
            return null;
        }

        CharacterPosition anchor = active?.Place ?? routine.Home ?? stored;
        return new Going(character, routine, index, anchor, state.Slot is not null and not CharacterBehavior.Away && (state.Slot == index || stored.Area == anchor.Area) ? stored : anchor);
    }

    /// <summary>
    /// Writes down where the schedule of <paramref name="character"/> has it now. Someone who falls, or may in a fight,
    /// lies there from then on, and may never have been seen there.
    /// </summary>
    internal void KeepPlace(Character character)
    {
        // Whoever a group directs is where it last put them.
        if (runner.Claims.DirectorOf(character) is not null)
        {
            return;
        }

        if (After(character) is string after && State.Characters.AllCharacters.Find(after) is Character leader && character.Party is not { Together: true } && !State.Party.Contains(character))
        {
            if (GoingAfter(character, leader) is Going behind)
            {
                Step(behind, behind.At);
            }

            return;
        }

        if (character.Position is not CharacterPosition stored || RoutineOf(character) is not { Varies: true } routine)
        {
            return;
        }

        if (GoingUpright(character, routine, stored) is Going going)
        {
            Step(going, going.At);
        }
        else
        {
            CharacterBehavior state = BehaviorCapability.For(character);
            state.Slot = CharacterBehavior.Away;
            state.Held = false;
        }
    }

    /// <summary>
    /// Where a party that travels together is, or null when it is on no map. Its leader goes for all of them: they move
    /// as the leader's behavior has it, without the schedule the leader keeps when alone.
    /// </summary>
    internal Going? GoingOf(CharacterParty party)
    {
        if (!party.Together || party.Position is not CharacterPosition at || runner.Parties.ActingLeader(party) is not Character leader)
        {
            return null;
        }

        CharacterPosition anchor = party.Anchor is (int x, int y) ? at with { X = x, Y = y, Point = null } : at;
        return new Going(leader, RoutineOf(leader), CharacterBehavior.NoSlot, anchor, at, party);
    }

    /// <summary>Where the character or party with this ID goes about, or null.</summary>
    internal Going? GoingOf(string id)
    {
        CharacterCollection characters = State.Characters.AllCharacters;
        return characters.Find(id) is Character character ? GoingOf(character)
            : characters.FindParty(id) is CharacterParty party ? GoingOf(party)
            : null;
    }

    /// <summary>The part of its schedule that runs, <see cref="CharacterBehavior.NoSlot"/> for none, or null when it isn't about at all.</summary>
    private int? SlotNow(Character character, Routine routine, CharacterPosition stored)
    {
        if (!routine.Varies)
        {
            return CharacterBehavior.NoSlot;
        }

        if (!_resolving.Add(character.Id))
        {
            return null;
        }

        try
        {
            Definition area = (routine.Home ?? stored).Area;
            if (routine.HasWhen && !runner.IsTrue(routine.Definition, "$.behavior.when", area))
            {
                return null;
            }

            for (int slot = 0; slot < routine.Slots.Count; slot++)
            {
                if (runner.IsTrue(routine.Definition, $"{routine.Slots[slot].Path}.when", area))
                {
                    return slot;
                }
            }

            return CharacterBehavior.NoSlot;
        }
        finally
        {
            _resolving.Remove(character.Id);
        }
    }

    /// <summary>Everyone by themselves in <paramref name="area"/> now, in ID order, then the parties that travel together there.</summary>
    internal IEnumerable<Going> GoingAbout(string area)
    {
        CharacterCollection characters = State.Characters.AllCharacters;
        IReadOnlyList<Character> placed = characters.PlacedIn(area);
        List<Character> others = Comers(characters).TryGetValue(area, out List<Character>? comers)
            ? [.. comers.Where(character => character.Position is CharacterPosition at && at.Area.QualifiedId != area)]
            : [];
        others.AddRange(Followers().Select(entry => entry.Who).Where(character => character.Position?.Area.QualifiedId != area && !others.Contains(character)));
        IEnumerable<Character> all = others.Count > 0 ? placed.Concat(others).OrderBy(character => character.Id, StringComparer.Ordinal) : placed;
        foreach (Character character in all.ToList())
        {
            if (GoingOf(character) is Going going && going.At.Area.QualifiedId == area)
            {
                yield return going;
            }
        }

        foreach (CharacterParty party in characters.PartiesIn(area))
        {
            if (GoingOf(party) is Going together)
            {
                yield return together;
            }
        }
    }

    private Dictionary<string, List<Character>> Comers(CharacterCollection characters)
    {
        if (_comers is not null && _comersOf == characters.Arrivals)
        {
            return _comers;
        }

        _comers = new Dictionary<string, List<Character>>(StringComparer.Ordinal);
        _comersOf = characters.Arrivals;
        foreach (Character character in characters.All)
        {
            if (RoutineOf(character) is not { Slots.Count: > 0 } routine)
            {
                continue;
            }

            foreach (string area in routine.Slots.Select(slot => slot.Area ?? routine.Home?.Area).Append(routine.Home?.Area)
                .OfType<Definition>().Select(area => area.QualifiedId).Distinct(StringComparer.Ordinal))
            {
                if (!_comers.TryGetValue(area, out List<Character>? list))
                {
                    list = [];
                    _comers[area] = list;
                }

                list.Add(character);
            }
        }

        return _comers;
    }

    /// <summary>Stands <paramref name="going"/>'s character in a cell of the area it is in, as part of what it is doing.</summary>
    private void Step(Going going, int x, int y) => Step(going, going.At with { X = x, Y = y, Point = null });

    /// <summary>The tactics body of the character or party with this ID has taken it to <paramref name="at"/>, as part of what it is doing.</summary>
    internal void Stand(string id, CharacterPosition at)
    {
        CharacterCollection characters = State.Characters.AllCharacters;
        if (characters.FindParty(id) is CharacterParty party)
        {
            characters.Place(party, at);
        }
        else if (characters.Find(id) is Character character)
        {
            if (GoingOf(character) is { Routine: not null } going)
            {
                Step(going, at);
            }
            else
            {
                characters.Place(character, at);
            }
        }
    }

    private void Step(Going going, CharacterPosition at)
    {
        if (going.Party is CharacterParty party)
        {
            State.Characters.AllCharacters.Place(party, at);
            return;
        }

        CharacterBehavior state = BehaviorCapability.For(going.Character);
        state.Held &= state.Slot == going.Index;
        state.Slot = going.Index;
        State.Characters.AllCharacters.Place(going.Character, at);
    }

    /// <summary>Keeps <paramref name="character"/> where it has just been placed until its schedule moves on.</summary>
    internal void Hold(Character character)
    {
        if (RoutineOf(character) is not Routine routine || character.Position is not CharacterPosition at)
        {
            return;
        }

        CharacterBehavior state = BehaviorCapability.For(character);
        state.Slot = SlotNow(character, routine, at) ?? CharacterBehavior.NoSlot;
        state.Held = true;
        state.Station = (at.X, at.Y);
        state.Waypoint = 0;
    }

    /// <summary>Has <paramref name="character"/>, whom a group no longer directs, stay where it left them until their schedule moves on, unless that had them on no map all along. They no longer follow someone who is elsewhere.</summary>
    internal void StayPut(Character character)
    {
        PartFrom(character, character.Position);
        if (BehaviorCapability.Of(character).Slot != CharacterBehavior.Away)
        {
            Hold(character);
        }
    }

    /// <summary>Sends <paramref name="character"/> back to where it lives and what it does there. Someone with no home stays off the map.</summary>
    internal void SendHome(Character character)
    {
        if (character.Template is not Definition definition || Placing.Written(runner.Rules, definition) is not CharacterPosition home)
        {
            return;
        }

        State.Characters.AllCharacters.Place(character, home);
        if (character.Capabilities.Find(ActorsDomain.Behavior) is CharacterBehavior state)
        {
            (state.Slot, state.Held, state.Station, state.Waypoint) = (null, false, null, 0);
        }
    }
}
