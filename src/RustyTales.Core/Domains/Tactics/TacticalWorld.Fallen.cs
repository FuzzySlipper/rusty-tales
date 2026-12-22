using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Grids;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// Defeated bodies: what beating one pays, how it lies where it fell until it can no longer be
/// searched, and how it gets up again. A corpse is the character: what it carried is in its own
/// pack, gear and purse, and searching it takes them from there.
/// </summary>
internal sealed partial class TacticalWorld
{
    /// <summary>
    /// What beating <paramref name="body"/> gives, for each member not already paid for since it last stood: its xp,
    /// to the party of <paramref name="by"/> who felled it, and its loot table. Where a body can be searched the loot joins what the character carries; else the party
    /// gets it at once, or it falls to the ground, with what was in the character's pack and purse.
    /// </summary>
    private void PayFor(TacticalBody body, BodyPlacement placement, Actor? by, bool searchable)
    {
        List<Character> felled = placement.Members
            .Select(member => MemberOf(body, member))
            .OfType<Character>()
            .Where(member => !member.Durable.SpoilsPaid && !Campaign.Party.Contains(member))
            .ToList();
        felled.ForEach(member => member.Durable.SpoilsPaid = true);
        if (!searchable)
        {
            felled.ForEach(_context.Runner.Parties.YieldStash);
        }

        bool pickups = IsContinuous && placement.DropPickups && WorldInteractionDomain.Find(Campaign.Domains) is not null;
        if (IsPartyArea)
        {
            _context.Runner.PayTacticalXp(felled, by?.Member, _context.Dice, _context.FactSink);
            if (!searchable && !pickups)
            {
                _context.Runner.PayTacticalLoot(felled, _context.Dice, _context.FactSink);
                return;
            }
        }
        else if (!searchable && !pickups)
        {
            return;
        }

        foreach (Character member in felled)
        {
            _context.Runner.Loot.RollOnto(member, _context.Dice);
        }

        if (!searchable)
        {
            if (IsPartyArea)
            {
                _context.Runner.TakePurses(felled, _context.FactSink);
            }

            DropPacks(body, felled);
        }

        MarkClockDirty();
    }

    /// <summary>Leaves <paramref name="body"/> where it fell, to be searched for <paramref name="ttlMs"/>.</summary>
    private void Lay(TacticalBody body, BodyPlacement placement, int ttlMs)
    {
        body.Motion = null;
        body.WaitOrder = null;
        body.Mind = null;
        body.Actors.Clear();
        FallenBody fallen = new(Area.QualifiedId, body, placement.Name, NowMs + ttlMs);
        _state.Fallen.Add(fallen);
        SpatialVec3 at = fallen.Position;
        foreach (Character member in _state.Lying(Campaign).Where(lying => lying.Body == fallen).Select(lying => lying.Who))
        {
            _context.Emit(new CorpseDroppedFact(Area.QualifiedId, member.Id, fallen.NameOf(member), at.X, at.Y, at.Z, fallen.ExpiresAtMs));
        }

        MarkClockDirty();
    }

    /// <summary>
    /// Ends the search of the bodies here whose time is up. What they still carried is gone, or on the ground where
    /// the area says <c>"unlooted": "drop"</c>. A spawned body's members leave the campaign.
    /// </summary>
    internal void ExpireFallen(long nowMs)
    {
        foreach (FallenBody fallen in _state.Fallen.Where(fallen => fallen.Area == Area.QualifiedId && nowMs >= fallen.ExpiresAtMs).ToList())
        {
            List<Character> members = _state.Lying(Campaign).Where(lying => lying.Body == fallen).Select(lying => lying.Who).ToList();
            _state.Fallen.Remove(fallen);
            if (fallen.Body.IsPerson && members.All(member => !member.Durable.Dead))
            {
                // They are only down, so they lie on where they fell and keep what is theirs.
                MarkClockDirty();
                continue;
            }

            members.ForEach(_context.Runner.Parties.YieldStash);
            if (Setup.DropUnlooted)
            {
                DropGear(fallen.Body, members);
                DropPacks(fallen.Body, members);
            }

            foreach (Character member in members)
            {
                member.Equipment.Clear();
                member.Pack.Clear();
                member.Balances.Clear();
                _context.Emit(new CorpseExpiredFact(Area.QualifiedId, member.Id, fallen.NameOf(member), nowMs));
            }

            Disband(fallen.Body);
            MarkClockDirty();
        }
    }

    private void DropGear(TacticalBody body, IReadOnlyList<Character> members)
    {
        foreach (Character member in members)
        {
            foreach (ItemCopy copy in member.Equipment.Copies.ToList())
            {
                PutDown(body, copy);
            }

            member.Equipment.Clear();
        }
    }

    private void DropPacks(TacticalBody body, IReadOnlyList<Character> members)
    {
        foreach (Character member in members)
        {
            foreach (ItemCopy copy in member.Pack.Copies.ToList())
            {
                PutDown(body, copy);
            }

            member.Pack.Clear();
        }
    }

    /// <summary>Puts an item on the ground where <paramref name="body"/> is: a pickup in a continuous area, else on the cell's floor.</summary>
    private void PutDown(TacticalBody body, ItemCopy copy)
    {
        if (IsContinuous && WorldInteractionDomain.Find(Campaign.Domains) is WorldInteractionState world)
        {
            SpatialVec3 at = WorldPosOf(body);
            int number = 0;
            while (world.DroppedPickups.Any(pickup => pickup.Id == $"drop_{body.Id}_{NowMs}_{number}"))
            {
                number++;
            }

            world.DroppedPickups.Add(new DroppedPickup($"drop_{body.Id}_{NowMs}_{number}", Area.QualifiedId, at.X, at.Y, at.Z, copy));
            return;
        }

        Puzzles.AddFloorItemToState(Campaign, Area, body.X, body.Y, copy);
    }

    /// <summary>
    /// Searches bodies near the party and takes what they carried: the character or body <paramref name="wanted"/> names
    /// (a <c>character:</c> place too), else the nearest with anything on it. Returns why not, or null.
    /// </summary>
    public string? Loot(string? wanted)
    {
        ExpireFallen(NowMs);
        List<(FallenBody Body, Character Who)> here = _state.Lying(Campaign).Where(lying => lying.Body.Area == Area.QualifiedId).ToList();
        if (here.Count == 0)
        {
            return "there are no searchable corpses here.";
        }

        if (wanted is not null)
        {
            string id = wanted.StartsWith("character:", StringComparison.Ordinal) ? wanted["character:".Length..] : wanted;
            here = here.Where(lying => lying.Who.Id.Equals(id, StringComparison.OrdinalIgnoreCase) || lying.Body.Body.Id.Equals(id, StringComparison.OrdinalIgnoreCase) || (lying.Body.Body.IsPerson && IsCalled(lying.Who, id))).ToList();
            if (here.Count == 0)
            {
                return $"there is no corpse '{wanted}' here.";
            }
        }

        List<(FallenBody Body, Character Who)> laden = here.Where(lying => _context.Runner.Parties.HasBelongings(lying.Who)).ToList();
        if (laden.Count == 0)
        {
            return wanted is null ? "the bodies here have nothing left on them." : $"{here[0].Body.NameOf(here[0].Who)} has nothing left on them.";
        }

        FallenBody nearest = laden.Select(lying => lying.Body).OrderBy(DistanceToParty).ThenBy(body => body.Body.Id, StringComparer.Ordinal).First();
        foreach ((FallenBody body, Character who) in laden.Where(lying => lying.Body == nearest))
        {
            if (OutOfReach(body, who) is string far)
            {
                return far;
            }

            string name = body.NameOf(who);
            (int items, decimal coins, string? refusal) = _context.Runner.TakeBelongings(who, _context.FactSink);
            MarkClockDirty();
            if (items > 0 || coins > 0m)
            {
                _context.Emit(new CorpseLootedFact(Area.QualifiedId, who.Id, name, items, coins));
            }

            if (refusal is not null)
            {
                return refusal;
            }
        }

        return null;
    }

    /// <summary>Why the party can't search <paramref name="who"/> from where it stands, or null when it can.</summary>
    internal string? OutOfReach(FallenBody body, Character who)
    {
        if (DistanceToParty(body) > (IsContinuous ? 3.5 : 1.75))
        {
            return $"{body.NameOf(who)}'s corpse is too far away to search.";
        }

        if (IsContinuous && _context.Rules.Domains.ResolveTarget(_context, Conditions.EntityPlace.Character(who.Id).Key) is WorldTarget target)
        {
            SpatialVec3 party = PartyPosition();
            SpatialVec3 eye = new(party.X, party.Y, party.Z + ContinuousAreaConfig.Read(Area).EyeHeight);
            if (!ContinuousSpatialTargeting.HasSight(_context.Runner, Area, eye, target))
            {
                return $"{body.NameOf(who)}'s corpse is blocked from view.";
            }
        }

        return null;
    }

    private SpatialVec3 PartyPosition() => Setup.Party is BodyPlacement placement && Body(placement.Id) is TacticalBody party
        ? WorldPosOf(party)
        : new SpatialVec3(Campaign.X + 0.5, Campaign.Y + 0.5, 0.0);

    private double DistanceToParty(FallenBody body)
    {
        SpatialVec3 party = PartyPosition();
        SpatialVec3 at = body.Position;
        (double dx, double dy, double dz) = (at.X - party.X, at.Y - party.Y, at.Z - party.Z);
        return Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
    }

    /// <summary>
    /// <paramref name="character"/> is no longer down: beating them pays again, and if they lay where their body fell,
    /// the body gets up there with everyone in it. A body spawned since under the same ID keeps it, and this one lies on.
    /// </summary>
    internal static void Rise(CampaignContext context, Character character)
    {
        character.Durable.SpoilsPaid = false;
        if (TacticsDomain.Find(context.State) is not TacticsState tactics
            || tactics.FallenWith(character.Id) is not FallenBody fallen
            || context.Campaign.Party.Contains(character)
            || tactics.Areas.GetValueOrDefault(fallen.Area)?.ContainsKey(fallen.Body.Id) != false
            || TacticsArea.Find(context.Definitions, fallen.Area) is not TacticsArea setup)
        {
            return;
        }

        if (fallen.Body.IsPerson && fallen.Area != context.Campaign.Area.QualifiedId)
        {
            // They get up where they lay, and have a body again when the party is there.
            tactics.Fallen.Remove(fallen);
            return;
        }

        new TacticalWorld(context, setup, tactics.Now(context.Campaign.Clock), skipSetup: true).StandUp(fallen);
    }

    private void StandUp(FallenBody fallen)
    {
        TacticalBody body = fallen.Body;
        _state.Fallen.Remove(fallen);
        _state.Defeated.GetValueOrDefault(fallen.Area)?.Remove(body.Id);
        _bodies[body.Id] = body;
        if (!IsContinuous)
        {
            (body.X, body.Y, body.Slots) = NearestRoom(body);
        }

        KeepPlace(body);
        _context.Emit(new BodyRoseFact(Area.QualifiedId, body.Id, fallen.Name, body.X, body.Y, NowMs));
        MarkClockDirty();
    }

    /// <summary>The nearest cell with room for <paramref name="body"/> that open edges lead to from its own, or its own when none has.</summary>
    private (int X, int Y, List<string> Slots) NearestRoom(TacticalBody body)
    {
        HashSet<(int X, int Y)> seen = [(body.X, body.Y)];
        Queue<(int X, int Y)> next = new(seen);
        while (next.TryDequeue(out (int X, int Y) cell))
        {
            if (Fit(body, cell.X, cell.Y).Slots is IReadOnlyList<string> slots)
            {
                return (cell.X, cell.Y, slots.ToList());
            }

            foreach (Facing way in new[] { Facing.North, Facing.East, Facing.South, Facing.West })
            {
                if (_context.Runner.TacticalEdgeOpen(Area, cell.X, cell.Y, way, party: false)
                    && _context.Runner.Grid.Map(Area).StepFrom(cell.X, cell.Y, way) is (int x, int y)
                    && seen.Add((x, y)))
                {
                    next.Enqueue((x, y));
                }
            }
        }

        return (body.X, body.Y, body.Slots);
    }

    private void MarkClockDirty() => Systemic.SystemicDomain.MarkClockIndexDirty(Campaign);
}
