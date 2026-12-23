using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>An item someone or something has, not inside another, and how many of it lie there.</summary>
/// <param name="Holder">The character, party, vault, object state, floor stack or pickup it is with.</param>
/// <param name="Area">The area of an object or of a place on the ground; null for the others.</param>
/// <param name="Key">The ID of an object or pickup.</param>
internal readonly record struct ItemHeld(object Holder, ItemCopy Copy, int Count, Definition? Area = null, string? Key = null, int X = 0, int Y = 0)
{
    /// <summary>The holder, as transfer_item and items_in name it.</summary>
    public string Name => Holder switch
    {
        Character character => $"character:{character.Id}",
        CharacterParty party => $"party:{party.Id}",
        VaultState => "vault",
        WorldObjectState => $"object:{Area!.QualifiedId}@{Key}",
        DroppedPickup => $"pickup:{Area!.QualifiedId}@{Key}",
        _ => $"floor:{X},{Y}",
    };

    /// <summary>Whether two are with one holder: a place on the floor is one whatever lies there.</summary>
    public bool WithSame(ItemHeld other) =>
        Holder is FloorItem ? other.Holder is FloorItem && (Area, X, Y) == (other.Area, other.X, other.Y) : ReferenceEquals(Holder, other.Holder);

    public bool Is(ItemHeld other) =>
        ReferenceEquals(Holder, other.Holder) && ReferenceEquals(Copy, other.Copy) && (Count, X, Y) == (other.Count, other.X, other.Y);
}

/// <summary>
/// Who has which item: finds copies wherever they are, and raises item.moved for each that has changed hands. A move is
/// noticed by comparing who has what before and after a piece of work (a command, a clock step, something scheduled),
/// so it makes no difference which operation moved it, and what was refused or taken back raises nothing. Nothing is
/// compared while no module or domain listens.
/// </summary>
internal sealed class ItemMoves(CampaignRunner runner)
{
    /// <summary>How often what listens to a move may move something itself before the game stops with a report.</summary>
    private const int MostRounds = 1000;

    private readonly Dictionary<object, (string Reason, string? By)> _notes = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<string> _known = new(StringComparer.Ordinal);
    private readonly HashSet<CharacterParty> _knownParties = [];
    private long _knownOf = -1;
    private List<ItemHeld>? _held;

    // The area in which each character and party last let go of what it no longer has, and in which one who has since left
    // the campaign was.
    private readonly Dictionary<(object Holder, object Copy), string?> _leftIn = [];
    private readonly Dictionary<object, string?> _lastIn = new(ReferenceEqualityComparer.Instance);
    private bool _settling;

    private CampaignState State => runner.State;

    private bool Heard => runner.Rules.Domains.HasEventListeners(RpgHooks.ItemMoved, runner.Rules.Scripts);

    /// <summary>Every item in the campaign that isn't inside another, in one order. An object nobody has looked into yet has none.</summary>
    public static IEnumerable<ItemHeld> All(CampaignRunner runner)
    {
        CampaignState state = runner.State;
        foreach (Character character in state.Characters.AllCharacters.All)
        {
            foreach (ItemCopy copy in character.Equipment.Copies)
            {
                yield return new ItemHeld(character, copy, 1);
            }

            foreach (ItemCopy copy in character.Pack.Copies)
            {
                yield return new ItemHeld(character, copy, 1);
            }
        }

        foreach (CharacterParty party in state.Characters.AllCharacters.Parties)
        {
            foreach (ItemCopy copy in runner.Parties.StashOf(party.Id)!.Copies)
            {
                yield return new ItemHeld(party, copy, 1);
            }
        }

        if (state.Domains.Find(VaultDomain.Section) is VaultState vault)
        {
            foreach (ItemCopy copy in vault.Stored.Copies)
            {
                yield return new ItemHeld(vault, copy, 1);
            }
        }

        foreach ((string key, WorldObjectState held) in state.Features.ObjectStates)
        {
            if (held is { Removed: false, Contents.Count: > 0 } && AreaOf(runner, key) is Definition area)
            {
                foreach (ItemCopy copy in held.Contents)
                {
                    yield return new ItemHeld(held, copy, 1, area, key[(key.LastIndexOf('@') + 1)..]);
                }
            }
        }

        foreach (FloorItem item in state.Features.FloorItems)
        {
            yield return new ItemHeld(item, item.Copy, item.Count, item.Area, null, item.X, item.Y);
        }

        if (state.Domains.Find(WorldInteractionDomain.Section) is WorldInteractionState world)
        {
            foreach (DroppedPickup pickup in world.DroppedPickups)
            {
                if (runner.Rules.Find(DefinitionTypes.Area, pickup.AreaId, out _) is Definition area)
                {
                    yield return new ItemHeld(pickup, pickup.Copy, 1, area, pickup.Id, (int)Math.Floor(pickup.X), (int)Math.Floor(pickup.Y));
                }
            }
        }
    }

    /// <summary>Every copy that <paramref name="fits"/>, inside others too, with who has it and where it is.</summary>
    public static IEnumerable<(ItemHeld With, EnumeratedItemCopy Found)> Find(CampaignRunner runner, Func<ItemCopy, bool> fits)
    {
        ItemHeld? before = null;
        HashSet<(Definition, int, int)> floors = [];
        foreach (ItemHeld held in All(runner).ToList())
        {
            if (!held.Copy.AllCopiesRecursive().Any(fits)
                || (held.Holder is FloorItem ? !floors.Add((held.Area!, held.X, held.Y)) : before is ItemHeld last && last.WithSame(held)))
            {
                continue;
            }

            before = held;
            foreach (EnumeratedItemCopy found in Within(runner, held).Where(entry => fits(entry.Copy)))
            {
                yield return (held, found);
            }
        }
    }

    /// <summary>Everything where <paramref name="held"/> is, inside others too, with its place.</summary>
    private static IEnumerable<EnumeratedItemCopy> Within(CampaignRunner runner, ItemHeld held)
    {
        IEnumerable<EnumeratedItemCopy> roots = held.Holder switch
        {
            Character character => ItemPlaceResolver.EnumerateCarried(runner.Rules, character),
            CharacterParty party => ItemPlaceResolver.EnumeratePack(runner.Parties.StashOf(party.Id)!, party.Id, null, shared: true),
            VaultState => ItemPlaceResolver.EnumerateVault(runner),
            WorldObjectState => ItemPlaceResolver.EnumerateObject(runner, held.Area!, held.Key!),
            DroppedPickup pickup => [new EnumeratedItemCopy(EntityPlace.DroppedPickup(pickup.AreaId, pickup.Id), pickup.Copy, null, null, null)],
            _ => ItemPlaceResolver.EnumerateFloor(runner, held.Area!, held.X, held.Y),
        };
        return roots.SelectMany(root => WithContents(root, root.Place, []));

        static IEnumerable<EnumeratedItemCopy> WithContents(EnumeratedItemCopy at, EntityPlace root, IReadOnlyList<int> path)
        {
            yield return at;
            for (int slot = 0; slot < at.Copy.Contents.Count; slot++)
            {
                if (at.Copy.Contents[slot] is ItemCopy inside)
                {
                    int[] deeper = [.. path, slot];
                    foreach (EnumeratedItemCopy entry in WithContents(at with { Place = ItemPlaceResolver.ChildPlaceOf(root, deeper), Copy = inside, DisplayCell = slot + 1 }, root, deeper))
                    {
                        yield return entry;
                    }
                }
            }
        }
    }

    private static Definition? AreaOf(CampaignRunner runner, string objectKey) =>
        runner.Rules.Find(DefinitionTypes.Area, objectKey[..Math.Max(0, objectKey.LastIndexOf('@'))], out _);

    /// <summary>The area <paramref name="held"/> is in, or null when that is no map.</summary>
    public static string? AreaOf(CampaignRunner runner, ItemHeld held) => held.Holder switch
    {
        Character character => Whereabouts.Of(new CampaignContext(runner, null, []), character)?.Area,
        CharacterParty party => runner.Parties.At(party)?.Area,
        _ => held.Area?.QualifiedId,
    };

    /// <summary>Remembers why <paramref name="copy"/>, and what is in it, is about to move or has just moved, and who did it.</summary>
    public void Note(ItemCopy copy, string reason, Character? by)
    {
        if (_held is null)
        {
            return;
        }

        foreach (ItemCopy each in copy.AllCopiesRecursive())
        {
            _notes[each.Identity] = (reason, by?.Id);
        }
    }

    /// <summary>
    /// Told that <paramref name="holder"/>, a character or a party, has <paramref name="after"/> in the place of
    /// <paramref name="before"/>: what is no longer there it let go of where it is now.
    /// </summary>
    private void Lost(object holder, ItemCopy before, ItemCopy? after)
    {
        if (_held is null)
        {
            return;
        }

        List<ItemCopy> stays = after is null ? [] : [.. after.AllCopiesRecursive()];
        List<ItemCopy> gone = [.. before.AllCopiesRecursive().Where(copy => !stays.Any(other => ReferenceEquals(other.Identity, copy.Identity) && other.Count >= copy.Count))];
        if (gone.Count == 0)
        {
            return;
        }

        string? area = AreaOf(runner, new ItemHeld(holder, before, 1));
        foreach (ItemCopy copy in gone)
        {
            _leftIn[(holder, copy.Identity)] = area;
        }
    }

    /// <summary>Told that <paramref name="character"/> is leaving the campaign, while they are still where they were: what they have goes from there.</summary>
    public void Leaving(Character character)
    {
        if (_held is not null && !_lastIn.ContainsKey(character))
        {
            _lastIn[character] = AreaOf(runner, new ItemHeld(character, null!, 0));
        }
    }

    /// <summary>Where <paramref name="from"/> was with its holder when it left them.</summary>
    private string? AreaLeft(Some from) =>
        _leftIn.TryGetValue((from.With.Holder, from.Copy.Identity), out string? area) || _lastIn.TryGetValue(from.With.Holder, out area)
            ? area
            : AreaOf(runner, from.With);

    /// <summary>Takes note of who has what now, when anything listens to what moves.</summary>
    public void Begin()
    {
        if (Heard)
        {
            Remember([.. All(runner)]);
        }
    }

    /// <summary>Raises item.moved for whatever has changed hands since this was last called, and for what that moves in turn.</summary>
    public void Settle(DiceRoller dice, List<PlayFact> facts)
    {
        if (_held is null || _settling || State.Ended)
        {
            return;
        }

        _settling = true;
        try
        {
            for (int round = 0; Moved() is { Count: > 0 } moved; round++)
            {
                if (round == MostRounds)
                {
                    throw new RuleFailure(new ModuleDiagnostic(
                        "items.restless",
                        $"{moved[0].Item} was still changing hands after item.moved had been raised {MostRounds} times in a row. What a module does about a moved item must come to an end.",
                        State.Campaign.Module,
                        State.Campaign.File));
                }

                foreach (ItemMovedRaised raised in moved)
                {
                    runner.Context(dice, facts).Raise(RpgHooks.ItemMoved, raised);
                }
            }
        }
        finally
        {
            _settling = false;
        }
    }

    private void Remember(List<ItemHeld> held)
    {
        _held = held;
        _leftIn.Clear();
        _lastIn.Clear();
        _notes.Clear();
        foreach (WorldObjectState state in State.Features.ObjectStates.Values)
        {
            state.FirstContents = null;
        }

        CharacterCollection characters = State.Characters.AllCharacters;
        if (_knownOf != characters.Arrivals)
        {
            _knownOf = characters.Arrivals;
            _known.Clear();
            _known.UnionWith(characters.All.Select(character => character.Id));
            foreach (Character character in characters.All)
            {
                character.Pack.Losing = character.Equipment.Losing = (before, after) => Lost(character, before, after);
            }
        }

        foreach (CharacterParty party in characters.Parties.Where(party => !_knownParties.Contains(party)))
        {
            runner.Parties.StashOf(party.Id)!.Losing = (before, after) => Lost(party, before, after);
        }

        _knownParties.Clear();
        _knownParties.UnionWith(characters.Parties);
    }

    /// <summary>What objects looked into for the first time since then held all along.</summary>
    private IEnumerable<ItemHeld> FirstSeen() =>
        from entry in State.Features.ObjectStates
        where entry.Value.FirstContents is { Count: > 0 }
        let area = AreaOf(runner, entry.Key)
        where area is not null
        from copy in entry.Value.FirstContents!
        select new ItemHeld(entry.Value, copy, 1, area, entry.Key[(entry.Key.LastIndexOf('@') + 1)..]);

    private bool AsBefore()
    {
        if (FirstSeen().Any())
        {
            return false;
        }

        int at = 0;
        foreach (ItemHeld held in All(runner))
        {
            if (at >= _held!.Count || !held.Is(_held[at]))
            {
                return false;
            }

            at++;
        }

        return at == _held!.Count;
    }

    /// <summary>So many of one kind of copy with one holder.</summary>
    private sealed class Some(ItemHeld with, ItemCopy copy, int count)
    {
        public ItemHeld With => with;

        public ItemCopy Copy => copy;

        public int Left { get; set; } = count;
    }

    private static List<Some> Counted(List<ItemHeld> held) =>
        [.. held.SelectMany(each => each.Copy.AllCopiesRecursive().Select(copy => new Some(each, copy, each.Count * copy.Count)))];

    /// <summary>What has changed hands since the last time, which is forgotten then.</summary>
    private List<ItemMovedRaised> Moved()
    {
        if (AsBefore())
        {
            Remember(_held!);
            return [];
        }

        List<ItemHeld> held = [.. All(runner)];
        List<Some> was = Counted([.. _held!, .. FirstSeen()]);
        List<Some> now = Counted(held);
        List<(Some? From, Some? To, int Count)> moves = [];

        // One physical copy is found again by its identity. Stacks are split and joined, and some work makes copies anew, so
        // the rest goes by what they are, their state included; whatever is still with the same holder hasn't moved.
        Match(was, now, some => some.Copy.Identity, ReferenceEqualityComparer.Instance, same: true, moves);
        Match(was, now, some => some.Copy.Identity, ReferenceEqualityComparer.Instance, same: false, moves);
        Match(was, now, some => LikeOf(some.Copy), EqualityComparer<object>.Default, same: true, moves);
        Match(was, now, some => LikeOf(some.Copy), EqualityComparer<object>.Default, same: false, moves);

        // What someone new came with was made with them, not given to them.
        moves.AddRange(now.Where(some => some.Left > 0 && IsKnown(some.With.Holder)).Select(some => ((Some?)null, (Some?)some, some.Left)));
        moves.AddRange(was.Where(some => some.Left > 0).Select(some => ((Some?)some, (Some?)null, some.Left)));
        List<ItemMovedRaised> raised = [.. moves.Select(move => Raised(move.From, move.To, move.Count))];
        Remember(held);
        return raised;
    }

    private bool IsKnown(object holder) => holder switch
    {
        Character character => _known.Contains(character.Id),
        CharacterParty party => _knownParties.Contains(party),
        _ => true,
    };

    /// <summary>What <paramref name="copy"/> is apart from how many there are.</summary>
    private static string LikeOf(ItemCopy copy) =>
        $"{copy.Item.QualifiedId}|{string.Join('|', copy.State.Where(entry => entry.Key != ItemStates.Count).Select(entry => $"{entry.Key}={entry.Value}"))}";

    private static void Match(List<Some> was, List<Some> now, Func<Some, object> like, IEqualityComparer<object> comparer, bool same, List<(Some? From, Some? To, int Count)> moves)
    {
        Dictionary<object, List<Some>> before = new(comparer);
        foreach (Some some in was.Where(some => some.Left > 0))
        {
            object key = like(some);
            if (!before.TryGetValue(key, out List<Some>? alike))
            {
                before[key] = alike = [];
            }

            alike.Add(some);
        }

        foreach (Some to in now.Where(some => some.Left > 0))
        {
            foreach (Some from in before.GetValueOrDefault(like(to)) ?? [])
            {
                int count = Math.Min(from.Left, to.Left);
                if (count == 0 || (same && !from.With.WithSame(to.With)))
                {
                    continue;
                }

                from.Left -= count;
                to.Left -= count;
                if (!same)
                {
                    moves.Add((from, to, count));
                }
            }
        }
    }

    private ItemMovedRaised Raised(Some? from, Some? to, int count)
    {
        ItemCopy copy = (to ?? from!).Copy;
        (string reason, string? by) = to is not null && _notes.TryGetValue(to.Copy.Identity, out (string, string?) note) ? note
            : from is not null && _notes.TryGetValue(from.Copy.Identity, out note) ? note
            : (Reason(from?.With.Holder, to?.With.Holder), null);
        return new ItemMovedRaised(
            copy.Item.QualifiedId,
            count,
            copy.State,
            copy.Owner,
            from?.With.Name,
            from is null ? null : AreaLeft(from),
            to?.With.Name,
            to is null ? null : AreaOf(runner, to.With),
            to is null ? null : Within(runner, to.With).First(entry => ReferenceEquals(entry.Copy, copy)).Place.Key,
            by,
            reason,
            State.Clock.PresentMs);
    }

    private string Reason(object? from, object? to)
    {
        bool carried = from is Character or CharacterParty;
        return to switch
        {
            null => carried && (from is not Character who || State.Characters.AllCharacters.Find(who.Id) is not null) ? "consumed" : "destroyed",
            _ when from is null => "made",
            FloorItem or DroppedPickup => "dropped",
            WorldObjectState or VaultState => "stored",
            _ => carried ? "given" : "taken",
        };
    }
}
