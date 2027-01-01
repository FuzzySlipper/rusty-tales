using Held = RustyTales.Core.Domains.Items.Held;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Domains;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

/// <summary>
/// Moving items between packs and what members wear. Every move names two
/// places: a pack cell (<c>pack/3</c> for the shared pack, <c>2/pack/3</c> for a
/// member's own, without the cell for its first free one), or a member's
/// equipment (<c>2/armour</c> for a slot, <c>2/ring/2</c> for its second place,
/// <c>2/worn</c> for whichever slot takes the item). An item moved onto
/// another swaps with it when each can go where the other was.
/// </summary>
public sealed class Equipment(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    private const string PlaceForms = "pack[/<cell>], <cell> (A1, C5), <member>/pack[/<cell>], <member>/<cell>, <member>/<slot>[/<n>] or <member>/worn";

    /// <summary>A place an item can be: a cell of a pack (null for the first free one) or a member's equipment.</summary>
    internal abstract record ItemPlace(string Label);

    internal sealed record CellPlace(Pack Pack, int? Cell, string Label) : ItemPlace(Label);

    /// <summary>
    /// A member's slot and its place in it, or, with no slot, their equipment
    /// as a whole: as a destination, whichever slot takes the item; as a
    /// source, the <paramref name="Position"/>th item worn in no slot.
    /// </summary>
    private sealed record WornPlace(int Member, Character Character, Definition? Slot, int Position, string Label) : ItemPlace(Label);

    /// <summary>Moves one existing carried copy from a pack (by opaque EntityPlace handle, item ID, display name, or pack cell) to whichever slot takes it or a named <paramref name="slot"/>.</summary>
    internal void Equip(int member, string itemOrPlace, List<PlayFact> facts, string? slot = null)
    {
        if (!TryPartyMember(member, "equip", out Character character, facts))
        {
            return;
        }

        Pack pack = runner.Packs.PackOf(State, character);
        CellPlace source;
        ItemCopy copy;
        if (Conditions.EntityPlace.TryParse(itemOrPlace, out Conditions.EntityPlace? parsedPlace))
        {
            if (parsedPlace is not { Kind: Conditions.EntityPlaceKind.PackItem, ContainerPath.Count: 0 })
            {
                facts.Add(new RefusedFact($"'{itemOrPlace}' must name a top-level pack item to equip."));
                return;
            }

            Pack? sourcePack;
            string sourceLabel;
            if (runner.Packs.Shared)
            {
                if (parsedPlace.PartyId != State.Characters.Id)
                {
                    facts.Add(new RefusedFact($"'{itemOrPlace}' is not in {PackLabel(character)}."));
                    return;
                }

                sourcePack = pack;
                sourceLabel = PackLabel(character);
            }
            else
            {
                Character? owner = State.Party.FirstOrDefault(candidate => candidate.Id == parsedPlace.CharacterId);
                if (owner is null)
                {
                    facts.Add(new RefusedFact($"'{itemOrPlace}' does not name a valid party member's pack."));
                    return;
                }

                sourcePack = runner.Packs.PackOf(State, owner);
                sourceLabel = PackLabel(owner);
            }

            if (parsedPlace.Index < 0
                || parsedPlace.Index >= sourcePack.CopyCells.Count
                || sourcePack.CopyAt(parsedPlace.Index) is not ItemCopy placedCopy)
            {
                facts.Add(new RefusedFact($"There is no carried item at '{itemOrPlace}' ({sourceLabel})."));
                return;
            }

            copy = placedCopy;
            source = new CellPlace(sourcePack, parsedPlace.Index, sourceLabel);
        }
        else if (Rules.Find(DefinitionTypes.Item, itemOrPlace, out _) is Definition item && pack.IndexOf(item) is int foundCell && foundCell >= 0)
        {
            copy = pack.CopyAt(foundCell)!;
            source = new CellPlace(pack, foundCell, PackLabel(character));
        }
        else if (TryResolvePackSourceOrCarriedItem(character, pack, itemOrPlace, "equip", facts, out CellPlace? resolvedSource, out ItemCopy? resolvedCopy))
        {
            source = resolvedSource!;
            copy = resolvedCopy!;
        }
        else
        {
            if (facts.Count == 0)
            {
                if (Rules.Find(DefinitionTypes.Item, itemOrPlace, out _) is Definition missingItem)
                {
                    facts.Add(new RefusedFact($"{missingItem.Name} is not in {PackLabel(character)}. {CarriedGuidance(character)}"));
                }
                else
                {
                    facts.Add(new RefusedFact($"There is no item '{itemOrPlace}' in {PackLabel(character)}. {CarriedGuidance(character)}"));
                }
            }

            return;
        }

        if ((CharacterRules.EquipmentProblem(Rules, character, copy) ?? EquipmentSlots.SlotProblem(Rules, copy.Item)) is string restriction)
        {
            facts.Add(new RefusedFact($"{restriction} {CarriedGuidance(character)}"));
            return;
        }

        WornPlace destination;
        if (!string.IsNullOrWhiteSpace(slot))
        {
            if (ParsePlace($"{member}/{slot.Trim()}", facts) is not WornPlace specificDestination)
            {
                if (facts.Count == 0)
                {
                    facts.Add(new RefusedFact($"'{slot}' is not a valid equipment slot for {character.Name}."));
                }

                return;
            }

            destination = specificDestination;
        }
        else
        {
            destination = new WornPlace(member, character, null, -1, character.Name);
        }

        MoveToWorn(source, destination, copy, facts, exactPosition: true);
    }

    /// <summary>Moves one existing equipped copy (by opaque EntityPlace handle, item ID, display name, or slot/worn place) to the first free space of the member's pack.</summary>
    internal void Unequip(int member, string itemOrSlot, List<PlayFact> facts)
    {
        if (!TryPartyMember(member, "unequip", out Character character, facts))
        {
            return;
        }

        WornPlace from;
        ItemCopy copy;
        if (Conditions.EntityPlace.TryParse(itemOrSlot, out Conditions.EntityPlace? parsedWorn))
        {
            if (parsedWorn is not { Kind: Conditions.EntityPlaceKind.WornItem, ContainerPath.Count: 0 }
                || string.IsNullOrEmpty(parsedWorn.Slot))
            {
                facts.Add(new RefusedFact($"'{itemOrSlot}' must name a worn item handle to unequip."));
                return;
            }

            if (parsedWorn.CharacterId != character.Id)
            {
                facts.Add(new RefusedFact($"'{itemOrSlot}' does not belong to {character.Name}."));
                return;
            }

            int wornIdx = Conditions.ItemPlaceResolver.FindEquipmentIndex(Rules, character, parsedWorn.Slot, parsedWorn.SlotPosition);
            if (wornIdx < 0 || wornIdx >= character.Equipment.Count)
            {
                facts.Add(new RefusedFact($"There is no equipped item at '{itemOrSlot}' on {character.Name}."));
                return;
            }

            copy = character.Equipment.CopyAt(wornIdx);
            SlotPlacement? placed = EquipmentSlots.Place(Rules, character.Equipment)[wornIdx];
            from = placed is null
                ? new WornPlace(member, character, null, Unslotted(character).IndexOf(wornIdx), character.Name)
                : new WornPlace(member, character, placed.Slot, placed.Position, $"{character.Name}'s {placed.Slot.Name}");
        }
        else if (Rules.Find(DefinitionTypes.Item, itemOrSlot, out _) is Definition item)
        {
            int index = character.Equipment.IndexOf(item);
            if (index < 0)
            {
                facts.Add(new RefusedFact($"{character.Name} does not have {item.Name} equipped. {EquippedGuidance(character)}"));
                return;
            }

            copy = character.Equipment.CopyAt(index);
            SlotPlacement? placed = EquipmentSlots.Place(Rules, character.Equipment)[index];
            from = placed is null
                ? new WornPlace(member, character, null, Unslotted(character).IndexOf(index), character.Name)
                : new WornPlace(member, character, placed.Slot, placed.Position, $"{character.Name}'s {placed.Slot.Name}");
        }
        else if (TryResolveWornSourceOrEquippedItem(member, character, itemOrSlot, facts, out WornPlace? resolvedWorn, out ItemCopy? resolvedCopy))
        {
            from = resolvedWorn!;
            copy = resolvedCopy!;
        }
        else
        {
            if (facts.Count == 0)
            {
                facts.Add(new RefusedFact($"There is no item '{itemOrSlot}' equipped on {character.Name}. {EquippedGuidance(character)}"));
            }

            return;
        }

        if (RefuseCursed(character, copy, facts))
        {
            return;
        }

        Move(from, new CellPlace(runner.Packs.PackOf(State, character), null, PackLabel(character)), copy, facts);
    }

    private bool TryMatchCarriedItem(Character character, Pack pack, string query, List<PlayFact> facts, out CellPlace? source, out ItemCopy? copy)
    {
        source = null;
        copy = null;
        string norm = AreaObjects.NormalizeNoun(query);
        if (norm.Length == 0)
        {
            return false;
        }

        List<(int Cell, ItemCopy Copy)> entries = [];
        for (int i = 0; i < pack.Cells.Count; i++)
        {
            if (pack.CopyAt(i) is ItemCopy candidate)
            {
                entries.Add((i, candidate));
            }
        }

        if (entries.Count == 0)
        {
            return false;
        }

        List<(int Cell, ItemCopy Copy)> matches = entries
            .Where(e => string.Equals(AreaObjects.NormalizeNoun(e.Copy.DisplayName), norm, StringComparison.OrdinalIgnoreCase)
                || string.Equals(AreaObjects.NormalizeNoun(e.Copy.Item.Name), norm, StringComparison.OrdinalIgnoreCase)
                || string.Equals(AreaObjects.NormalizeNoun(e.Copy.Item.Id), norm, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 0)
        {
            matches = entries
                .Where(e => AreaObjects.NormalizeNoun(e.Copy.DisplayName).StartsWith(norm, StringComparison.OrdinalIgnoreCase)
                    || AreaObjects.NormalizeNoun(e.Copy.Item.Name).StartsWith(norm, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (matches.Count == 0)
        {
            matches = entries
                .Where(e => AreaObjects.NormalizeNoun(e.Copy.DisplayName).Contains(norm, StringComparison.OrdinalIgnoreCase)
                    || AreaObjects.NormalizeNoun(e.Copy.Item.Name).Contains(norm, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (matches.Count == 0)
        {
            return false;
        }

        // Collapse duplicate copies of the exact same item definition so two Longswords aren't ambiguous.
        List<string> distinctIds = matches.Select(m => m.Copy.Item.QualifiedId).Distinct(StringComparer.Ordinal).ToList();
        if (distinctIds.Count > 1)
        {
            string choices = string.Join(", ", matches
                .GroupBy(m => m.Copy.Item.QualifiedId, StringComparer.Ordinal)
                .Select(g => $"{g.First().Copy.DisplayName} ({g.First().Copy.Item.Id})"));
            facts.Add(new RefusedFact($"'{query}' matches multiple carried items in {PackLabel(character)}: {choices}."));
            return false;
        }

        (int matchedCell, ItemCopy matchedCopy) = matches[0];
        source = new CellPlace(pack, matchedCell, PackLabel(character));
        copy = matchedCopy;
        return true;
    }

    private bool TryMatchEquippedItem(int member, Character character, string query, List<PlayFact> facts, out WornPlace? worn, out ItemCopy? copy)
    {
        worn = null;
        copy = null;
        string norm = AreaObjects.NormalizeNoun(query);
        if (norm.Length == 0 || character.Equipment.Count == 0)
        {
            return false;
        }

        List<(int Index, ItemCopy Copy)> entries = [];
        for (int i = 0; i < character.Equipment.Count; i++)
        {
            entries.Add((i, character.Equipment.CopyAt(i)));
        }

        List<(int Index, ItemCopy Copy)> matches = entries
            .Where(e => string.Equals(AreaObjects.NormalizeNoun(e.Copy.DisplayName), norm, StringComparison.OrdinalIgnoreCase)
                || string.Equals(AreaObjects.NormalizeNoun(e.Copy.Item.Name), norm, StringComparison.OrdinalIgnoreCase)
                || string.Equals(AreaObjects.NormalizeNoun(e.Copy.Item.Id), norm, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 0)
        {
            matches = entries
                .Where(e => AreaObjects.NormalizeNoun(e.Copy.DisplayName).Contains(norm, StringComparison.OrdinalIgnoreCase)
                    || AreaObjects.NormalizeNoun(e.Copy.Item.Name).Contains(norm, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (matches.Count == 0)
        {
            return false;
        }

        List<string> distinctIds = matches.Select(m => m.Copy.Item.QualifiedId).Distinct(StringComparer.Ordinal).ToList();
        if (distinctIds.Count > 1)
        {
            string choices = string.Join(", ", matches
                .GroupBy(m => m.Copy.Item.QualifiedId, StringComparer.Ordinal)
                .Select(g => $"{g.First().Copy.DisplayName} ({g.First().Copy.Item.Id})"));
            facts.Add(new RefusedFact($"'{query}' matches multiple equipped items on {character.Name}: {choices}."));
            return false;
        }

        int index = matches[0].Index;
        copy = matches[0].Copy;
        SlotPlacement? placed = EquipmentSlots.Place(Rules, character.Equipment)[index];
        worn = placed is null
            ? new WornPlace(member, character, null, Unslotted(character).IndexOf(index), character.Name)
            : new WornPlace(member, character, placed.Slot, placed.Position, $"{character.Name}'s {placed.Slot.Name}");
        return true;
    }

    internal bool TryResolvePackSourceOrCarriedItem(
        Character character,
        Pack pack,
        string target,
        string verb,
        List<PlayFact> facts,
        out CellPlace? source,
        out ItemCopy? copy)
    {
        List<PlayFact> placeFacts = [];
        if (TryResolvePackSource(character, target, verb, placeFacts, out source, out copy, out bool matchedPlaceSyntax))
        {
            return true;
        }

        if (!matchedPlaceSyntax && TryMatchCarriedItem(character, pack, target, facts, out source, out copy))
        {
            return true;
        }

        if (facts.Count == 0 && placeFacts.Count > 0)
        {
            facts.AddRange(placeFacts);
        }

        return false;
    }

    internal bool TryResolvePackSource(Character character, string target, string verb, List<PlayFact> facts, out CellPlace? source, out ItemCopy? copy) =>
        TryResolvePackSource(character, target, verb, facts, out source, out copy, out _);

    internal bool TryResolvePackSource(
        Character character,
        string target,
        string verb,
        List<PlayFact> facts,
        out CellPlace? source,
        out ItemCopy? copy,
        out bool matchedPlaceSyntax)
    {
        source = null;
        copy = null;
        matchedPlaceSyntax = false;
        if (target.Contains('/', StringComparison.Ordinal))
        {
            if (ParsePlace(target, facts) is not ItemPlace parsed)
            {
                return false;
            }

            matchedPlaceSyntax = true;
            if (parsed is not CellPlace cellPlace || cellPlace.Cell is not int at)
            {
                facts.Add(new RefusedFact($"'{target}' must name a pack cell (for example pack/3, pack/C5 or 1/C5) to {verb} from it."));
                return false;
            }

            if (cellPlace.Pack.CopyAt(at) is not ItemCopy found)
            {
                facts.Add(new RefusedFact($"There is nothing at {target} ({cellPlace.Label})."));
                return false;
            }

            source = cellPlace;
            copy = found;
            return true;
        }

        if (!PackRules.LooksLikeGridCoord(target) && !int.TryParse(target, out _))
        {
            return false;
        }

        matchedPlaceSyntax = true;
        if (!runner.Packs.TryParseCell(target, out int cellIndex, out string? cellError))
        {
            facts.Add(new RefusedFact(cellError ?? $"'{target}' isn't a pack cell."));
            return false;
        }

        Pack pack = runner.Packs.PackOf(State, character);
        int limit = Math.Max(runner.Packs.Spaces, pack.Cells.Count);
        if (cellIndex >= limit)
        {
            facts.Add(new RefusedFact($"{Capital(PackLabel(character))} has {runner.Packs.Spaces} spaces; {target} ({cellIndex + 1}) is past them."));
            return false;
        }

        if (pack.CopyAt(cellIndex) is not ItemCopy located)
        {
            facts.Add(new RefusedFact($"There is nothing at {target} ({runner.Packs.FormatCell(cellIndex)}) in {PackLabel(character)}."));
            return false;
        }

        source = new CellPlace(pack, cellIndex, PackLabel(character));
        copy = located;
        return true;
    }

    private bool TryResolveWornSourceOrEquippedItem(
        int member,
        Character character,
        string target,
        List<PlayFact> facts,
        out WornPlace? worn,
        out ItemCopy? copy)
    {
        List<PlayFact> wornFacts = [];
        if (TryResolveWornSource(member, character, target, wornFacts, out worn, out copy, out bool matchedWornSyntax))
        {
            return true;
        }

        if (!matchedWornSyntax && TryMatchEquippedItem(member, character, target, facts, out worn, out copy))
        {
            return true;
        }

        if (facts.Count == 0 && wornFacts.Count > 0)
        {
            facts.AddRange(wornFacts);
        }

        return false;
    }

    private bool TryResolveWornSource(
        int member,
        Character character,
        string target,
        List<PlayFact> facts,
        out WornPlace? worn,
        out ItemCopy? copy,
        out bool matchedWornSyntax)
    {
        worn = null;
        copy = null;
        matchedWornSyntax = false;
        string[] parts = target.Split('/');
        bool looksLikeSlotOrWorn = parts[0] == EquipmentSlots.WornWord
            || Rules.Slots.Any(slot => slot.Id == parts[0] || slot.QualifiedId == parts[0]);
        if (!looksLikeSlotOrWorn && !target.Contains('/', StringComparison.Ordinal))
        {
            return false;
        }

        string fullPlace = looksLikeSlotOrWorn ? $"{member}/{target}" : target;
        List<PlayFact> parseFacts = [];
        if (ParsePlace(fullPlace, parseFacts) is not WornPlace parsed || parsed.Member != member)
        {
            facts.AddRange(parseFacts);
            if (parseFacts.Count == 0)
            {
                facts.Add(new RefusedFact($"'{target}' does not name a worn slot on {character.Name}."));
            }

            return false;
        }

        matchedWornSyntax = true;
        if (parsed.Slot is null && parsed.Position < 0)
        {
            facts.Add(new RefusedFact($"'{target}' doesn't say which worn item; name a slot (armour) or worn item (worn/1)."));
            return false;
        }

        if (CopyAt(parsed) is not ItemCopy found)
        {
            facts.Add(new RefusedFact($"{character.Name} has nothing equipped at {target}. {EquippedGuidance(character)}"));
            return false;
        }

        worn = parsed;
        copy = found;
        return true;
    }

    internal bool TryMatchEquippedItemIndex(Character character, string query, List<PlayFact> facts, out int equipmentIndex, out ItemCopy? copy)
    {
        equipmentIndex = -1;
        copy = null;
        string norm = AreaObjects.NormalizeNoun(query);
        if (norm.Length == 0 || character.Equipment.Count == 0)
        {
            return false;
        }

        List<(int Index, ItemCopy Copy)> entries = [];
        for (int i = 0; i < character.Equipment.Count; i++)
        {
            entries.Add((i, character.Equipment.CopyAt(i)));
        }

        List<(int Index, ItemCopy Copy)> matches = entries
            .Where(e => string.Equals(AreaObjects.NormalizeNoun(e.Copy.DisplayName), norm, StringComparison.OrdinalIgnoreCase)
                || string.Equals(AreaObjects.NormalizeNoun(e.Copy.Item.Name), norm, StringComparison.OrdinalIgnoreCase)
                || string.Equals(AreaObjects.NormalizeNoun(e.Copy.Item.Id), norm, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 0)
        {
            matches = entries
                .Where(e => AreaObjects.NormalizeNoun(e.Copy.DisplayName).Contains(norm, StringComparison.OrdinalIgnoreCase)
                    || AreaObjects.NormalizeNoun(e.Copy.Item.Name).Contains(norm, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (matches.Count == 0)
        {
            return false;
        }

        List<string> distinctIds = matches.Select(m => m.Copy.Item.QualifiedId).Distinct(StringComparer.Ordinal).ToList();
        if (distinctIds.Count > 1)
        {
            string choices = string.Join(", ", matches
                .GroupBy(m => m.Copy.Item.QualifiedId, StringComparer.Ordinal)
                .Select(g => $"{g.First().Copy.DisplayName} ({g.First().Copy.Item.Id})"));
            facts.Add(new RefusedFact($"'{query}' matches multiple equipped items on {character.Name}: {choices}."));
            return false;
        }

        equipmentIndex = matches[0].Index;
        copy = matches[0].Copy;
        return true;
    }

    /// <summary>The move command: one item from one place to another.</summary>
    internal void MoveItem(string fromText, string toText, List<PlayFact> facts)
    {
        if (ParsePlace(fromText, facts) is not ItemPlace from || ParsePlace(toText, facts) is not ItemPlace to)
        {
            return;
        }

        if (from is CellPlace { Cell: null } || from is WornPlace { Slot: null, Position: < 0 })
        {
            facts.Add(new RefusedFact($"'{fromText}' doesn't say which item; name a cell (pack/3, 2/pack/3), a slot (2/armour) or a worn item (2/worn/1)."));
            return;
        }

        if (from is CellPlace srcCell && srcCell.Cell is int rawCell)
        {
            int anchor = srcCell.Pack.AnchorOf(rawCell, runner.Packs.Columns);
            if (anchor >= 0 && anchor != rawCell)
            {
                from = srcCell with { Cell = anchor };
            }
        }

        if (CopyAt(from) is not ItemCopy copy)
        {
            facts.Add(new RefusedFact($"There is nothing at {fromText} ({from.Label}). Places: {PlaceForms}."));
            return;
        }

        Move(from, to, copy, facts);
    }

    /// <summary>Takes a carried item out of the game for good, freeing its space.</summary>
    internal void Discard(string placeText, List<PlayFact> facts)
    {
        if (ParsePlace(placeText, facts) is not ItemPlace place)
        {
            return;
        }

        if (place is CellPlace discardCell && discardCell.Cell is int rawDiscardCell)
        {
            int anchor = discardCell.Pack.AnchorOf(rawDiscardCell, runner.Packs.Columns);
            if (anchor >= 0 && anchor != rawDiscardCell)
            {
                place = discardCell with { Cell = anchor };
            }
        }

        if (place is CellPlace { Cell: null } || place is WornPlace { Slot: null, Position: < 0 } || CopyAt(place) is not ItemCopy copy)
        {
            facts.Add(new RefusedFact($"There is nothing at {placeText} to discard; name a cell (pack/3, 2/pack/3), a slot (2/armour) or a worn item (2/worn/1)."));
            return;
        }

        if (place is CellPlace cell)
        {
            runner.ItemMoves.Note(copy, "destroyed", null);
            cell.Pack.RemoveAt(cell.Cell!.Value);
        }
        else
        {
            WornPlace worn = (WornPlace)place;
            if (RefuseCursed(worn.Character, copy, facts))
            {
                return;
            }

            runner.ItemMoves.Note(copy, "destroyed", null);
            worn.Character.Equipment.RemoveAt(EquipmentIndex(worn));
        }

        MarkSystemicClockDirty();
        facts.Add(new DiscardedFact(copy.Item, place.Label, copy.DisplayName));
    }

    private void MarkSystemicClockDirty() =>
        State.Domains.Find(Domains.Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();

    /// <summary>Uses <see cref="Sdk.RpgHooks.ItemIdentify"/> or a class's authored <c>identify</c> check to identify an unidentified carried or worn item.</summary>
    internal bool Identify(
        int member,
        string? placeText,
        DiceRoller dice,
        List<PlayFact> facts,
        string context = "field",
        bool force = false)
    {
        if (!TryPartyMember(member, "identify", out Character character, facts))
        {
            return false;
        }

        string normalizedContext = string.IsNullOrWhiteSpace(context) ? "field" : context.Trim().ToLowerInvariant();
        ItemCopy? copy = null;
        Action<ItemCopy>? replace = null;
        string canonicalPlace = string.Empty;
        if (placeText is not null)
        {
            if (Conditions.EntityPlace.TryParse(placeText, out Conditions.EntityPlace? parsedEntity)
                && parsedEntity is not null
                && Conditions.ItemPlaceResolver.TryResolve(runner, parsedEntity) is Conditions.ResolvedItemPlace resolvedEntity)
            {
                if (parsedEntity.CharacterId is not null && !Conditions.ItemPlaceResolver.IsPartyCarried(State, parsedEntity))
                {
                    facts.Add(new RefusedFact($"'{placeText}' is not carried by the party here."));
                    return false;
                }

                copy = resolvedEntity.Copy;
                replace = resolvedEntity.Replace;
                canonicalPlace = resolvedEntity.Place.Key;
            }
            else
            {
                if (ParsePlace(placeText, facts) is not ItemPlace place)
                {
                    return false;
                }

                if (place is CellPlace { Cell: null } || place is WornPlace { Slot: null, Position: < 0 } || CopyAt(place) is not ItemCopy foundCopy)
                {
                    facts.Add(new RefusedFact($"There is nothing at {placeText} to identify; name a cell (pack/3, 2/pack/3), a slot (2/armour) or a worn item (2/worn/1)."));
                    return false;
                }

                copy = foundCopy;
                if (place is CellPlace cellPlace)
                {
                    int cellIndex = cellPlace.Cell!.Value;
                    replace = updated => cellPlace.Pack.Put(cellIndex, updated);
                    canonicalPlace = PackKey(cellPlace.Pack, cellIndex, placeText);
                }
                else
                {
                    WornPlace wornPlace = (WornPlace)place;
                    int equipIndex = EquipmentIndex(wornPlace);
                    replace = updated => wornPlace.Character.Equipment.SetCopy(equipIndex, updated);
                    canonicalPlace = Conditions.ItemPlaceResolver.EnumerateEquipment(Rules, wornPlace.Character)
                        .FirstOrDefault(e => e.EquipmentIndex == equipIndex)?.Place.Key ?? placeText;
                }
            }

            if (copy.Identified)
            {
                facts.Add(new RefusedFact($"{copy.DisplayName} is already identified."));
                return false;
            }
        }
        else
        {
            Held? held = runner.Items.Holdings().FirstOrDefault(entry => !entry.Copy.Identified);
            if (held is null)
            {
                facts.Add(new RefusedFact("there are no unidentified items to identify."));
                return false;
            }

            copy = held.Copy;
            replace = held.Replace;
            canonicalPlace = held.Place?.Key ?? string.Empty;
        }

        if (!force)
        {
            bool hookClaimed = Rules.Domains.TryAsk(
                Sdk.RpgHooks.ItemIdentify,
                runner.Context(dice, facts),
                new Sdk.ItemIdentifyQuery(
                    normalizedContext,
                    character.Name,
                    character.Id,
                    copy.Item.QualifiedId,
                    canonicalPlace,
                    copy.Identified,
                    copy.Cursed,
                    copy.Charges ?? -1,
                    copy.Count,
                    copy.Level ?? 0,
                    0m,
                    copy.State),
                out Sdk.ItemIdentifyAnswer? hookAnswer);
            if (hookClaimed && hookAnswer is null)
            {
                return false;
            }

            if (hookAnswer?.Handled == true)
            {
                return true;
            }
        }

        if (force)
        {
            ItemCopy revealed = copy.WithIdentified(true);
            replace(revealed);
            facts.Add(new ItemIdentifiedFact(character.Name, copy.Item, copy.EffectiveUnknownName, revealed.DisplayName));
            return true;
        }

        Creature creature = character.ToCreature();
        Definition? check = null;
        foreach (Definition characterClass in creature.ClassLevels.Keys)
        {
            if (Rules.TryReference(characterClass, "$.identify") is Definition found)
            {
                check = found;
                break;
            }
        }

        if (check is null)
        {
            facts.Add(new RefusedFact($"{character.Name} has no class with an identify check."));
            return false;
        }

        Evaluator evaluator = new(Rules, dice);
        int before = dice.Rolls.Count;
        CheckResult result = CampaignRunner.Located(check, "$", () => evaluator.Check(check, creature, null));
        facts.Add(new SceneCheckFact(member, character.Name, check.Name, result)
        {
            Rolls = dice.Rolls.Skip(before).ToList(),
        });
        if (check.Json.TryGetProperty("skill", out JsonElement skill))
        {
            runner.PartyStatus.RecordSkillPractice(character, skill.GetString()!, result.Success, dice, facts);
        }

        if (result.Success)
        {
            ItemCopy revealed = copy.WithIdentified(true);
            replace(revealed);
            facts.Add(new ItemIdentifiedFact(character.Name, copy.Item, copy.EffectiveUnknownName, revealed.DisplayName));
        }

        return true;
    }

    /// <summary>Splits <paramref name="takeCount"/> units from a stackable item copy into a free cell in the same pack.</summary>
    internal bool Split(string placeText, int takeCount, List<PlayFact> facts)
    {
        Pack? pack;
        int cellIndex;
        string label;
        ItemCopy copy;
        if (Conditions.EntityPlace.TryParse(placeText, out Conditions.EntityPlace? parsedEntity)
            && parsedEntity is { Kind: Conditions.EntityPlaceKind.PackItem, ContainerPath.Count: 0 }
            && Conditions.ItemPlaceResolver.TryResolve(runner, parsedEntity) is Conditions.ResolvedItemPlace resolved)
        {
            pack = PackAt(parsedEntity);
            if (pack is null)
            {
                facts.Add(new RefusedFact($"There is nothing at '{placeText}'."));
                return false;
            }

            cellIndex = parsedEntity.Index;
            label = resolved.HolderLabel;
            copy = resolved.Copy;
        }
        else
        {
            if (ParsePlace(placeText, facts) is not ItemPlace place)
            {
                return false;
            }

            if (place is not CellPlace cellPlace || cellPlace.Cell is not int cell || cellPlace.Pack.CopyAt(cell) is not ItemCopy found)
            {
                facts.Add(new RefusedFact($"'{placeText}' must name an occupied pack cell to split."));
                return false;
            }

            pack = cellPlace.Pack;
            cellIndex = cell;
            label = cellPlace.Label;
            copy = found;
        }

        if (!copy.Carries(ItemStates.Count))
        {
            facts.Add(new RefusedFact($"{copy.DisplayName} is not stackable."));
            return false;
        }

        if (copy.Contents.Count > 0)
        {
            facts.Add(new RefusedFact($"Cannot split {copy.DisplayName} while it holds items; empty it first."));
            return false;
        }

        if (takeCount < 1 || takeCount >= copy.Count)
        {
            facts.Add(new RefusedFact($"Cannot split {takeCount} from {copy.DisplayName} (count {copy.Count}); choose 1 to {Math.Max(1, copy.Count - 1)}."));
            return false;
        }

        (int width, int height) = PackRules.ItemSize(copy.Item);
        int freeCell = pack.FindFreeRect(width, height, Math.Max(1, runner.Packs.Columns), runner.Packs.Spaces);
        if (freeCell < 0)
        {
            facts.Add(new RefusedFact($"{Capital(label)} has no free {width}x{height} space ({runner.Packs.Spaces} spaces); free space before splitting."));
            return false;
        }

        (ItemCopy kept, ItemCopy splitOff) = ItemProperties.Split(copy, takeCount);
        pack.Put(cellIndex, kept);
        pack.Put(freeCell, splitOff);
        MarkSystemicClockDirty();
        facts.Add(new StowedFact(splitOff.Item, label, splitOff.DisplayName));
        return true;
    }

    /// <summary>Merges a stackable item copy at <paramref name="fromText"/> into a compatible copy at <paramref name="toText"/>.</summary>
    internal bool Merge(string fromText, string toText, List<PlayFact> facts)
    {
        if (!TryResolvePackCell(fromText, facts, out Pack? fromPack, out int fromCell, out ItemCopy? srcCopy, out _)
            || !TryResolvePackCell(toText, facts, out Pack? toPack, out int toCell, out ItemCopy? dstCopy, out string dstLabel))
        {
            return false;
        }

        if (ReferenceEquals(fromPack, toPack) && fromCell == toCell)
        {
            facts.Add(new RefusedFact("Source and destination must be different pack cells to merge."));
            return false;
        }

        if (!ItemProperties.CanMerge(dstCopy!, srcCopy!))
        {
            facts.Add(new RefusedFact($"Cannot merge {srcCopy!.DisplayName} into {dstCopy!.DisplayName}: copies must be the same stackable item with matching state."));
            return false;
        }

        (ItemCopy merged, ItemCopy? remainder) = ItemProperties.Merge(dstCopy!, srcCopy!);
        if (!ReferenceEquals(fromPack, toPack))
        {
            int transferredCount = merged.Count - dstCopy!.Count;
            decimal addedWeight = merged.UnitWeight * transferredCount;
            Character? dstOwner = OwnerOfPack(toPack!);
            if (addedWeight > 0m && runner.Packs.WeightRefusal(runner, dstOwner, addedWeight) is string overweight)
            {
                facts.Add(new RefusedFact(overweight));
                return false;
            }
        }

        toPack!.Put(toCell, merged);
        fromPack!.Put(fromCell, remainder);
        MarkSystemicClockDirty();
        facts.Add(new StowedFact(merged.Item, dstLabel, merged.DisplayName));
        return true;
    }

    private bool TryResolvePackCell(string placeText, List<PlayFact> facts, out Pack? pack, out int cellIndex, out ItemCopy? copy, out string label)
    {
        pack = null;
        cellIndex = -1;
        copy = null;
        label = string.Empty;
        if (Conditions.EntityPlace.TryParse(placeText, out Conditions.EntityPlace? parsedEntity)
            && parsedEntity is { Kind: Conditions.EntityPlaceKind.PackItem, ContainerPath.Count: 0 }
            && Conditions.ItemPlaceResolver.TryResolve(runner, parsedEntity) is Conditions.ResolvedItemPlace resolved)
        {
            pack = PackAt(parsedEntity);
            if (pack is null)
            {
                facts.Add(new RefusedFact($"There is nothing at '{placeText}'."));
                return false;
            }

            cellIndex = parsedEntity.Index;
            copy = resolved.Copy;
            label = resolved.HolderLabel;
            return true;
        }

        if (ParsePlace(placeText, facts) is not ItemPlace place)
        {
            return false;
        }

        if (place is not CellPlace cellPlace || cellPlace.Cell is not int cell || cellPlace.Pack.CopyAt(cell) is not ItemCopy found)
        {
            facts.Add(new RefusedFact($"'{placeText}' must name an occupied pack cell."));
            return false;
        }

        pack = cellPlace.Pack;
        cellIndex = cell;
        copy = found;
        label = cellPlace.Label;
        return true;
    }

    /// <summary>Recharges (or destroys on script/forced failure) a charged item copy, asking <see cref="Sdk.RpgHooks.ItemRecharge"/> first.</summary>
    internal bool Recharge(
        int member,
        string placeText,
        int? addCharges,
        string context,
        bool destroy,
        bool force,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        if (!TryPartyMember(member, "recharge", out Character character, facts))
        {
            return false;
        }

        string normalizedContext = string.IsNullOrWhiteSpace(context) ? "field" : context.Trim().ToLowerInvariant();
        ItemCopy copy;
        Action<ItemCopy> replace;
        Action remove;
        string canonicalPlace;
        if (Conditions.EntityPlace.TryParse(placeText, out Conditions.EntityPlace? parsedEntity)
            && parsedEntity is not null
            && Conditions.ItemPlaceResolver.TryResolve(runner, parsedEntity) is Conditions.ResolvedItemPlace resolved)
        {
            if (parsedEntity.CharacterId is not null && !Conditions.ItemPlaceResolver.IsPartyCarried(State, parsedEntity))
            {
                facts.Add(new RefusedFact($"'{placeText}' is not carried by the party here."));
                return false;
            }

            copy = resolved.Copy;
            replace = resolved.Replace;
            remove = resolved.Take;
            canonicalPlace = resolved.Place.Key;
        }
        else
        {
            if (ParsePlace(placeText, facts) is not ItemPlace place)
            {
                return false;
            }

            if (place is CellPlace { Cell: null } || place is WornPlace { Slot: null, Position: < 0 } || CopyAt(place) is not ItemCopy foundCopy)
            {
                facts.Add(new RefusedFact($"There is nothing at {placeText} to recharge; name a cell (pack/3, 2/pack/3), a slot (2/armour) or a worn item (2/worn/1)."));
                return false;
            }

            copy = foundCopy;
            if (place is CellPlace cellPlace)
            {
                int cellIndex = cellPlace.Cell!.Value;
                replace = updated => cellPlace.Pack.Put(cellIndex, updated);
                remove = () => cellPlace.Pack.RemoveAt(cellIndex);
                canonicalPlace = PackKey(cellPlace.Pack, cellIndex, placeText);
            }
            else
            {
                WornPlace wornPlace = (WornPlace)place;
                int equipIndex = EquipmentIndex(wornPlace);
                replace = updated => wornPlace.Character.Equipment.SetCopy(equipIndex, updated);
                remove = () => wornPlace.Character.Equipment.RemoveAt(equipIndex);
                canonicalPlace = Conditions.ItemPlaceResolver.EnumerateEquipment(Rules, wornPlace.Character)
                    .FirstOrDefault(e => e.EquipmentIndex == equipIndex)?.Place.Key ?? placeText;
            }
        }

        int? maxCharges = ItemProperties.MaxCharges(copy.Item);
        if (!force)
        {
            bool hookClaimed = Rules.Domains.TryAsk(
                Sdk.RpgHooks.ItemRecharge,
                runner.Context(dice, facts),
                new Sdk.ItemRechargeQuery(
                    normalizedContext,
                    character.Name,
                    character.Id,
                    copy.Item.QualifiedId,
                    canonicalPlace,
                    copy.Charges ?? -1,
                    maxCharges ?? -1,
                    copy.Level ?? 0,
                    addCharges ?? 0,
                    copy.State),
                out Sdk.ItemRechargeAnswer? hookAnswer);
            if (hookClaimed && hookAnswer is null)
            {
                return false;
            }

            if (hookAnswer?.Handled == true)
            {
                return true;
            }
        }

        if (destroy)
        {
            remove();
            MarkSystemicClockDirty();
            facts.Add(new ItemDecayFact(character.Name, copy.Item, null));
            return true;
        }

        if (!copy.Carries(ItemStates.Charges))
        {
            facts.Add(new RefusedFact($"{copy.DisplayName} does not track charges and cannot be recharged."));
            return false;
        }

        if (!force && !ItemProperties.IsRechargeable(copy.Item))
        {
            facts.Add(new RefusedFact($"{copy.DisplayName} is not rechargeable."));
            return false;
        }

        int current = copy.Charges ?? 0;
        int target = addCharges is int delta ? current + Math.Max(0, delta) : (maxCharges ?? current);
        if (maxCharges is int cap)
        {
            target = Math.Min(target, cap);
        }

        ItemCopy recharged = copy.WithCharges(target);
        replace(recharged);
        MarkSystemicClockDirty();
        facts.Add(new ItemStateFact(character.Name, recharged.DisplayName, ItemStates.Charges, Kernel.Expressions.Value.Of(target)));
        return true;
    }

    private static bool RefuseCursed(Character wearer, ItemCopy copy, List<PlayFact> facts)
    {
        if (!copy.Cursed)
        {
            return false;
        }

        facts.Add(new RefusedFact($"{wearer.Name} can't remove {copy.DisplayName}: it is cursed."));
        return true;
    }

    private void Move(ItemPlace from, ItemPlace to, ItemCopy copy, List<PlayFact> facts)
    {
        if (to is CellPlace cell)
        {
            MoveToPack(from, cell, copy, facts);
        }
        else
        {
            MoveToWorn(from, (WornPlace)to, copy, facts);
        }
    }

    private void MoveToPack(ItemPlace from, CellPlace to, ItemCopy copy, List<PlayFact> facts)
    {
        int cols = Math.Max(1, runner.Packs.Columns);
        (int w, int h) = PackRules.ItemSize(copy.Item);
        int cell;
        List<int> overlapping = [];
        int? samePackSource = from is CellPlace srcSame && srcSame.Pack == to.Pack ? srcSame.Cell : null;

        if (to.Cell is int named)
        {
            int limit = Math.Max(runner.Packs.Spaces, to.Pack.Cells.Count);
            if (named >= limit)
            {
                facts.Add(new RefusedFact($"{Capital(to.Label)} has {runner.Packs.Spaces} spaces; {named + 1} is past them."));
                return;
            }

            if (!to.Pack.CanPlaceRect(named, w, h, cols, limit, ignoreOrigin: samePackSource, out overlapping, out string? boundsReason))
            {
                facts.Add(new RefusedFact($"{copy.DisplayName} ({w}×{h}) doesn't fit at {runner.Packs.FormatCell(named)} ({boundsReason})."));
                return;
            }

            if (overlapping.Count > 1)
            {
                facts.Add(new RefusedFact($"{copy.DisplayName} ({w}×{h}) overlaps more than one item at {runner.Packs.FormatCell(named)}; move them aside first."));
                return;
            }

            cell = named;
        }
        else if (from is CellPlace source && source.Pack == to.Pack)
        {
            facts.Add(new RefusedFact($"{copy.DisplayName} is already in {to.Label}; name a cell to move it to, for example {to.Label}/3."));
            return;
        }
        else
        {
            cell = to.Pack.FindFreeRect(w, h, cols, runner.Packs.Spaces);
            if (cell < 0)
            {
                string reason = w == 1 && h == 1
                    ? $"{Capital(to.Label)} is full ({runner.Packs.Spaces} spaces). Move, sell or discard something first, or name a cell to swap with."
                    : $"{Capital(to.Label)} has no free {w}×{h} space ({runner.Packs.Spaces} spaces). Move, sell or discard something first, or name a cell to swap with.";
                facts.Add(new RefusedFact(reason));
                return;
            }
        }

        int occupantAnchor = overlapping.Count == 1 ? overlapping[0] : -1;
        ItemCopy? occupant = occupantAnchor >= 0 ? to.Pack.CopyAt(occupantAnchor) : null;
        if (from is CellPlace pack)
        {
            int srcCell = pack.Cell!.Value;
            if (pack.Pack == to.Pack && srcCell == cell)
            {
                facts.Add(new RefusedFact($"{copy.DisplayName} is already there."));
                return;
            }

            if (pack.Pack != to.Pack)
            {
                Character? destOwner = OwnerOfPack(to.Pack);
                decimal netAdded = copy.TotalWeight - (occupant?.TotalWeight ?? 0m);
                if (runner.Packs.WeightRefusal(runner, destOwner, netAdded) is string destOverweight)
                {
                    facts.Add(new RefusedFact(destOverweight));
                    return;
                }

                if (occupant is not null)
                {
                    Character? srcOwner = OwnerOfPack(pack.Pack);
                    decimal srcNet = occupant.TotalWeight - copy.TotalWeight;
                    if (runner.Packs.WeightRefusal(runner, srcOwner, srcNet) is string srcOverweight)
                    {
                        facts.Add(new RefusedFact(srcOverweight));
                        return;
                    }
                }
            }

            if (occupant is not null)
            {
                (int ow, int oh) = PackRules.ItemSize(occupant.Item);
                int srcLimit = Math.Max(runner.Packs.Spaces, pack.Pack.Cells.Count);
                // Temporarily verify occupant fits at srcCell without overlapping copy (when same pack) or other items.
                bool fitsSource = pack.Pack.CanPlaceRect(srcCell, ow, oh, cols, srcLimit, ignoreOrigin: srcCell, out List<int> srcOverlap, out string? srcBounds);
                if (pack.Pack == to.Pack)
                {
                    srcOverlap.Remove(occupantAnchor);
                    int ox = srcCell % cols;
                    int oy = srcCell / cols;
                    int cx = cell % cols;
                    int cy = cell / cols;
                    bool hitsMovedCopy = ox < cx + w && ox + ow > cx && oy < cy + h && oy + oh > cy;
                    if (hitsMovedCopy)
                    {
                        fitsSource = false;
                        srcBounds = $"would overlap {copy.DisplayName}";
                    }
                }

                if (!fitsSource || srcOverlap.Count > 0)
                {
                    facts.Add(new RefusedFact($"Can't swap with {occupant.DisplayName} ({ow}×{oh}): it doesn't fit at {runner.Packs.FormatCell(srcCell)}{(srcBounds is null ? "" : $" ({srcBounds})")}."));
                    return;
                }
            }

            pack.Pack.RemoveAt(srcCell);
            if (occupantAnchor >= 0)
            {
                to.Pack.RemoveAt(occupantAnchor);
            }

            to.Pack.Put(cell, copy);
            if (occupant is not null)
            {
                pack.Pack.Put(srcCell, occupant);
            }

            MarkSystemicClockDirty();
            facts.Add(new StowedFact(copy.Item, to.Label, copy.DisplayName));
            if (occupant is not null && pack.Pack != to.Pack)
            {
                facts.Add(new StowedFact(occupant.Item, pack.Label, occupant.DisplayName));
            }

            return;
        }

        WornPlace worn = (WornPlace)from;
        if (RefuseCursed(worn.Character, copy, facts))
        {
            return;
        }

        int index = EquipmentIndex(worn);
        if (occupant is not null)
        {
            if (WearProblem(worn.Character, occupant.Item, EquipmentSlots.Place(Rules, worn.Character.Equipment)[index]?.Slot) is string problem)
            {
                facts.Add(new RefusedFact($"{occupant.DisplayName} can't take {copy.DisplayName}'s place: {problem} Move {copy.DisplayName} to a free cell instead."));
                return;
            }

            worn.Character.Equipment.SetCopy(index, occupant);
            if (occupantAnchor >= 0)
            {
                to.Pack.RemoveAt(occupantAnchor);
            }
        }
        else
        {
            worn.Character.Equipment.RemoveAt(index);
        }

        to.Pack.Put(cell, copy);
        MarkSystemicClockDirty();
        facts.Add(new EquipmentFact(false, worn.Member, worn.Character.Name, copy.Item, copy.DisplayName));
        if (occupant is not null)
        {
            facts.Add(new EquipmentFact(true, worn.Member, worn.Character.Name, occupant.Item, occupant.DisplayName));
        }
    }

    /// <summary>
    /// Wears an item. Worn items fill a slot's positions in order, so one put past an
    /// empty position settles into the first free one, unless <paramref name="exactPosition"/>
    /// refuses that.
    /// </summary>
    private void MoveToWorn(ItemPlace from, WornPlace to, ItemCopy copy, List<PlayFact> facts, bool exactPosition = false)
    {
        Character wearer = to.Character;
        Definition item = copy.Item;
        if (WearProblem(wearer, item, to.Slot) is string problem)
        {
            facts.Add(new RefusedFact(problem));
            return;
        }

        // The slot the item goes to and what is there now.
        Definition? slot = to.Slot;
        int occupied = -1;
        if (slot is not null)
        {
            occupied = EquipmentSlots.IndexAt(Rules, wearer.Equipment, slot, to.Position);
        }
        else if (Rules.Slots.Count > 0)
        {
            // Whichever slot takes it: the first with room, else the first, swapping with what is there.
            slot = FreeSlot(wearer, item);
            if (slot is null)
            {
                slot = Rules.Slots.First(each => EquipmentSlots.Takes(each, item));
                occupied = EquipmentSlots.IndexAt(Rules, wearer.Equipment, slot, 0);
            }
        }

        WornPlace? source = from as WornPlace;
        int sourceIndex = source is null ? -1 : EquipmentIndex(source);
        bool sameWearer = source is not null && source.Character == wearer;
        if (sameWearer && sourceIndex == occupied)
        {
            facts.Add(new RefusedFact($"{copy.DisplayName} is already there."));
            return;
        }

        if (source is not null && RefuseCursed(source.Character, copy, facts))
        {
            return;
        }

        // The wearer's equipment after the move, checked before anything changes.
        List<ItemCopy> worn = [.. wearer.Equipment.Copies];
        ItemCopy? occupant = occupied >= 0 ? worn[occupied] : null;
        if (occupant is not null && RefuseCursed(wearer, occupant, facts))
        {
            return;
        }

        int placedIndex;
        if (sameWearer)
        {
            if (occupied >= 0)
            {
                (worn[sourceIndex], worn[occupied]) = (worn[occupied], worn[sourceIndex]);
                placedIndex = occupied;
            }
            else
            {
                worn.RemoveAt(sourceIndex);
                worn.Add(copy);
                placedIndex = worn.Count - 1;
            }
        }
        else if (occupied >= 0)
        {
            worn[occupied] = copy;
            placedIndex = occupied;
        }
        else
        {
            worn.Add(copy);
            placedIndex = worn.Count - 1;
        }

        List<Definition> wornDefs = worn.Select(entry => entry.Item).ToList();
        SlotPlacement? resultingPlacement = EquipmentSlots.Place(Rules, wornDefs)[placedIndex];
        if (slot is not null && resultingPlacement?.Slot != slot)
        {
            facts.Add(new RefusedFact($"{copy.DisplayName} would sit in {FreeSlot(wearer, item)?.Name ?? "another slot"}, the first that takes it with room."));
            return;
        }

        if (exactPosition && slot is not null && to.Position >= 0 && resultingPlacement?.Position != to.Position)
        {
            facts.Add(new RefusedFact($"{copy.DisplayName} cannot be placed in {slot.Name}/{to.Position + 1} while an earlier {slot.Name} position is empty."));
            return;
        }

        if (EquipmentSlots.CompatibilityProblem(Rules, wearer, worn) is string compatProblem)
        {
            facts.Add(new RefusedFact(compatProblem));
            return;
        }

        if (!sameWearer && occupant is not null && source is not null
            && WearProblem(source.Character, occupant.Item, EquipmentSlots.Place(Rules, source.Character.Equipment)[sourceIndex]?.Slot) is string swap)
        {
            facts.Add(new RefusedFact($"{occupant.DisplayName} can't take {copy.DisplayName}'s place: {swap}"));
            return;
        }

        // Before mutating either holder, verify a displaced worn item's grid footprint fits at the source pack cell (R11991-2).
        if (from is CellPlace packCheck && occupant is not null)
        {
            int srcCell = packCheck.Cell!.Value;
            (int occW, int occH) = PackRules.ItemSize(occupant.Item);
            if (!packCheck.Pack.CanPlaceRect(
                    srcCell,
                    occW,
                    occH,
                    runner.Packs.Columns,
                    runner.Packs.Spaces,
                    ignoreOrigin: srcCell,
                    out List<int> overlapping,
                    out string? boundsReason)
                || overlapping.Count > 0)
            {
                string why = boundsReason is not null
                    ? $"{occupant.DisplayName} ({occW}x{occH}) does not fit at {packCheck.Label} cell {runner.Packs.FormatCell(srcCell)} ({boundsReason})."
                    : $"{occupant.DisplayName} ({occW}x{occH}) would overlap another carried item at {packCheck.Label} cell {runner.Packs.FormatCell(srcCell)}.";
                facts.Add(new RefusedFact(why));
                return;
            }
        }

        // Apply: the source gives up the item (and takes the occupant, if any), then the wearer wears the new list.
        if (from is CellPlace pack)
        {
            pack.Pack.Put(pack.Cell!.Value, occupant);
        }
        else if (!sameWearer)
        {
            if (occupant is not null)
            {
                source!.Character.Equipment.SetCopy(sourceIndex, occupant);
            }
            else
            {
                source!.Character.Equipment.RemoveAt(sourceIndex);
            }
        }

        wearer.Equipment.Replace(worn);
        MarkSystemicClockDirty();
        if (source is not null && !sameWearer)
        {
            facts.Add(new EquipmentFact(false, source.Member, source.Character.Name, copy.Item, copy.DisplayName));
        }

        if (!sameWearer || occupant is null)
        {
            facts.Add(new EquipmentFact(true, to.Member, wearer.Name, copy.Item, copy.DisplayName));
        }
        else
        {
            facts.Add(new StowedFact(copy.Item, $"{wearer.Name}'s {slot?.Name ?? "equipment"}", copy.DisplayName));
        }

        if (occupant is not null && !sameWearer)
        {
            facts.Add(new EquipmentFact(false, to.Member, wearer.Name, occupant.Item, occupant.DisplayName));
            if (source is not null)
            {
                facts.Add(new EquipmentFact(true, source.Member, source.Character.Name, occupant.Item, occupant.DisplayName));
            }
            else
            {
                facts.Add(new StowedFact(occupant.Item, from.Label, occupant.DisplayName));
            }
        }
    }

    /// <summary>Why <paramref name="wearer"/> can't wear <paramref name="item"/> (in <paramref name="slot"/>, when named), or null.</summary>
    private string? WearProblem(Character wearer, Definition item, Definition? slot)
    {
        if (CharacterRules.EquipmentProblem(Rules, wearer, item) is string refused)
        {
            return refused;
        }

        if (slot is not null && !EquipmentSlots.Takes(slot, item))
        {
            return $"{slot.Name} takes {string.Join(" or ", slot.Json.GetProperty("kinds").EnumerateArray().Select(kind => kind.GetString()))} items, and {item.Name} is {item.Json.GetProperty("kind").GetString()}.";
        }

        return EquipmentSlots.SlotProblem(Rules, item);
    }

    /// <summary>The first slot that takes <paramref name="item"/> and has room on <paramref name="wearer"/>, or null.</summary>
    private Definition? FreeSlot(Character wearer, Definition item)
    {
        SlotPlacement?[] placed = EquipmentSlots.Place(Rules, wearer.Equipment);
        return Rules.Slots.FirstOrDefault(slot => EquipmentSlots.Takes(slot, item)
            && placed.Count(place => place?.Slot == slot) < EquipmentSlots.CountOf(slot));
    }

    private ItemCopy? CopyAt(ItemPlace place)
    {
        if (place is CellPlace cell)
        {
            return cell.Cell is int at ? cell.Pack.CopyAt(at) : null;
        }

        int index = EquipmentIndex((WornPlace)place);
        return index >= 0 ? ((WornPlace)place).Character.Equipment.CopyAt(index) : null;
    }

    /// <summary>Where the item at a worn place is in its wearer's equipment list, or -1.</summary>
    private int EquipmentIndex(WornPlace place)
    {
        if (place.Slot is Definition slot)
        {
            return EquipmentSlots.IndexAt(Rules, place.Character.Equipment, slot, place.Position);
        }

        List<int> unslotted = Unslotted(place.Character);
        return place.Position >= 0 && place.Position < unslotted.Count ? unslotted[place.Position] : -1;
    }

    /// <summary>Equipment indexes of the items worn in no slot (every item, in a set without slots).</summary>
    private List<int> Unslotted(Character character)
    {
        SlotPlacement?[] placed = EquipmentSlots.Place(Rules, character.Equipment);
        return Enumerable.Range(0, placed.Length).Where(index => placed[index] is null).ToList();
    }

    /// <summary>Reads one place, or adds a refusal saying what places look like and returns null.</summary>
    private ItemPlace? ParsePlace(string text, List<PlayFact> facts)
    {
        string[] parts = text.Split('/');
        int? Number(int index, int max)
        {
            return index < parts.Length && int.TryParse(parts[index], out int value) && value >= 1 && value <= max ? value - 1 : null;
        }

        string? refusal = null;
        if (parts.Length == 1 && PackRules.LooksLikeGridCoord(text))
        {
            if (!runner.Packs.Shared)
            {
                refusal = "each member carries their own pack here; name whose: <member>/pack/<cell> or <member>/<cell>.";
            }
            else if (runner.Packs.TryParseCell(text, out int coordCell, out string? coordError))
            {
                return new CellPlace(State.Inventory, coordCell, "party inventory");
            }
            else
            {
                refusal = coordError ?? $"'{text}' isn't a pack cell.";
            }
        }
        else if (parts[0] == EquipmentSlots.PackWord)
        {
            if (!runner.Packs.Shared)
            {
                refusal = "each member carries their own pack here; name whose: <member>/pack[/<cell>].";
            }
            else if (parts.Length > 2)
            {
                refusal = $"'{text}' isn't a pack cell; use pack or pack/<cell> with a cell from 1 or a grid coordinate like C5.";
            }
            else if (parts.Length == 2)
            {
                if (runner.Packs.TryParseCell(parts[1], out int cell, out string? cellError))
                {
                    return new CellPlace(State.Inventory, cell, "party inventory");
                }

                refusal = cellError ?? $"'{text}' isn't a pack cell; use pack or pack/<cell> with a cell from 1 or a grid coordinate like C5.";
            }
            else
            {
                return new CellPlace(State.Inventory, null, "party inventory");
            }
        }
        else if (parts.Length >= 2 && CampaignRunner.TryResolveMemberToken(State.Party, parts[0], out int member))
        {
            if (member < 1 || member > State.Party.Count)
            {
                refusal = $"{member} is not a party member. Members: {MemberChoices()}.";
            }
            else
            {
                Character character = State.Party[member - 1];
                string word = parts[1];
                if (word == EquipmentSlots.PackWord && parts.Length <= 3)
                {
                    if (parts.Length == 3)
                    {
                        if (runner.Packs.TryParseCell(parts[2], out int cell, out string? cellError))
                        {
                            return new CellPlace(runner.Packs.PackOf(State, character), cell, PackLabel(character));
                        }

                        refusal = cellError ?? $"'{text}' isn't a pack cell; cells count from 1 or use a grid coordinate like C5.";
                    }
                    else
                    {
                        return new CellPlace(runner.Packs.PackOf(State, character), null, PackLabel(character));
                    }
                }
                else if (parts.Length == 2 && PackRules.LooksLikeGridCoord(word))
                {
                    if (runner.Packs.TryParseCell(word, out int coordCell, out string? coordError))
                    {
                        return new CellPlace(runner.Packs.PackOf(State, character), coordCell, PackLabel(character));
                    }

                    refusal = coordError ?? $"'{text}' isn't a pack cell.";
                }
                else if (word == EquipmentSlots.WornWord && parts.Length <= 3)
                {
                    int? position = parts.Length == 3 ? Number(2, int.MaxValue) : null;
                    if (parts.Length == 3 && position is null)
                    {
                        refusal = $"'{text}' isn't a worn item; they count from 1.";
                    }
                    else
                    {
                        return new WornPlace(member, character, null, position ?? -1, character.Name);
                    }
                }
                else if (Rules.Slots.FirstOrDefault(slot => slot.Id == word || slot.QualifiedId == word) is Definition slot && parts.Length <= 3)
                {
                    int count = EquipmentSlots.CountOf(slot);
                    int? position = parts.Length == 3 ? Number(2, count) : 0;
                    if (position is null)
                    {
                        refusal = $"{slot.Name} holds {count}; '{text}' names place {parts[2]}.";
                    }
                    else
                    {
                        return new WornPlace(member, character, slot, position.Value, $"{character.Name}'s {slot.Name}");
                    }
                }
                else
                {
                    refusal = $"'{word}' is not a pack, worn or a slot. Slots: {EquipmentSlots.Describe(Rules)}.";
                }
            }
        }

        facts.Add(new RefusedFact($"{refusal ?? $"'{text}' is not a place."} Places: {PlaceForms}."));
        return null;
    }

    private Character? OwnerOfPack(Pack pack) => State.Party.FirstOrDefault(member => ReferenceEquals(member.Pack, pack));

    private Pack? PackAt(Conditions.EntityPlace place)
    {
        if (place.IsStash)
        {
            return place.PartyId == State.Characters.Id ? State.Inventory : null;
        }

        return State.Party.FirstOrDefault(member => member.Id == place.CharacterId)?.Pack;
    }

    /// <summary>The place key of a pack's cell, named by whoever carries that pack, which need not be the member using it.</summary>
    internal string PackKey(Pack pack, int cell, string fallback)
    {
        if (ReferenceEquals(pack, State.Inventory))
        {
            return Conditions.EntityPlace.StashItem(State.Characters.Id, cell).Key;
        }

        return OwnerOfPack(pack) is Character owner ? Conditions.EntityPlace.PackItem(owner.Id, cell).Key : fallback;
    }

    private sealed record ResolvedItemRef(
        Pack RootPack,
        int RootCell,
        IReadOnlyList<int> ContainerSlots,
        ItemCopy Copy,
        string Label);

    /// <summary>Resolves a pack cell, nested container path (<c>pack/1</c>, <c>1/pack/2</c>, <c>pack/1:2</c>), or opaque <see cref="Conditions.EntityPlace"/> key (<c>stash:party.1:1/0</c>).</summary>
    private bool TryResolveNestedItem(string token, List<PlayFact> facts, out ResolvedItemRef? resolved)
    {
        resolved = null;
        if (Conditions.EntityPlace.TryParse(token, out Conditions.EntityPlace? parsedPlace)
            && parsedPlace is { Kind: Conditions.EntityPlaceKind.PackItem })
        {
            Pack? rootPack = PackAt(parsedPlace);
            if (rootPack is null || parsedPlace.Index < 0 || parsedPlace.Index >= rootPack.CopyCells.Count || rootPack.CopyAt(parsedPlace.Index) is not ItemCopy rootCopy)
            {
                facts.Add(new RefusedFact($"There is nothing at place '{token}'."));
                return false;
            }

            ItemCopy currentCopy = rootCopy;
            for (int i = 0; i < parsedPlace.ContainerPath.Count; i++)
            {
                int slot = parsedPlace.ContainerPath[i];
                if (!currentCopy.IsContainer)
                {
                    facts.Add(new RefusedFact($"{currentCopy.DisplayName} is not a container."));
                    return false;
                }

                if (slot < 0 || slot >= currentCopy.Contents.Count || currentCopy.Contents[slot] is not ItemCopy nestedChild)
                {
                    facts.Add(new RefusedFact($"Slot {slot + 1} of {currentCopy.DisplayName} is empty."));
                    return false;
                }

                currentCopy = nestedChild;
            }

            resolved = new ResolvedItemRef(rootPack, parsedPlace.Index, parsedPlace.ContainerPath, currentCopy, token);
            return true;
        }

        string[] segments = token.Split(':', StringSplitOptions.None);
        if (segments.Length == 0 || string.IsNullOrWhiteSpace(segments[0]))
        {
            facts.Add(new RefusedFact($"'{token}' is not a valid pack or container place."));
            return false;
        }

        ItemPlace? rootPlace = ParsePlace(segments[0], facts);
        if (rootPlace is not CellPlace cellPlace || cellPlace.Cell is not int rootCell)
        {
            if (rootPlace is not null)
            {
                facts.Add(new RefusedFact($"'{token}' must name a specific pack cell (for example pack/1 or 1/pack/1)."));
            }

            return false;
        }

        if (cellPlace.Pack.CopyAt(rootCell) is not ItemCopy current)
        {
            facts.Add(new RefusedFact($"There is nothing at {cellPlace.Label}."));
            return false;
        }

        List<int> slots = [];
        for (int i = 1; i < segments.Length; i++)
        {
            if (!int.TryParse(segments[i], out int slotNum) || slotNum < 1)
            {
                facts.Add(new RefusedFact($"'{segments[i]}' in '{token}' is not a valid 1-based container slot."));
                return false;
            }

            if (!current.IsContainer)
            {
                facts.Add(new RefusedFact($"{current.DisplayName} is not a container."));
                return false;
            }

            int zeroSlot = slotNum - 1;
            if (zeroSlot >= current.Contents.Count || current.Contents[zeroSlot] is not ItemCopy child)
            {
                facts.Add(new RefusedFact($"Slot {slotNum} of {current.DisplayName} is empty."));
                return false;
            }

            slots.Add(zeroSlot);
            current = child;
        }

        resolved = new ResolvedItemRef(cellPlace.Pack, rootCell, slots, current, token);
        return true;
    }

    private static ItemCopy ReplaceAtPath(ItemCopy root, IReadOnlyList<int> slots, int depth, ItemCopy? replacement)
    {
        if (depth == slots.Count)
        {
            return replacement!;
        }

        int slot = slots[depth];
        if (depth == slots.Count - 1)
        {
            return root.PutInContainer(slot, replacement);
        }

        ItemCopy child = root.Contents[slot]!;
        return root.PutInContainer(slot, ReplaceAtPath(child, slots, depth + 1, replacement));
    }

    private static void WriteNested(Pack rootPack, int rootCell, IReadOnlyList<int> slots, ItemCopy? replacement)
    {
        if (slots.Count == 0)
        {
            rootPack.Put(rootCell, replacement);
            return;
        }

        ItemCopy root = rootPack.CopyAt(rootCell)!;
        rootPack.Put(rootCell, ReplaceAtPath(root, slots, 0, replacement));
    }

    /// <summary>Stows the item at <paramref name="fromToken"/> inside the container at <paramref name="containerToken"/> (supports nested containers and checks capacity &amp; weight).</summary>
    internal void StowInContainer(string fromToken, string containerToken, List<PlayFact> facts)
    {
        if (!TryResolveNestedItem(fromToken, facts, out ResolvedItemRef? src)
            || !TryResolveNestedItem(containerToken, facts, out ResolvedItemRef? dst))
        {
            return;
        }

        ItemCopy item = src!.Copy;
        ItemCopy container = dst!.Copy;
        if (!container.IsContainer)
        {
            facts.Add(new RefusedFact($"{container.DisplayName} is not a container."));
            return;
        }

        if (item.ContainsIdentity(container.Identity))
        {
            facts.Add(new RefusedFact($"Cannot stow {item.DisplayName} inside itself."));
            return;
        }

        int resultingDepth = dst.ContainerSlots.Count + 1 + item.NestingDepth();
        if (resultingDepth > ItemCopy.MaxNestingDepth)
        {
            facts.Add(new RefusedFact($"Containers cannot be nested deeper than {ItemCopy.MaxNestingDepth} levels."));
            return;
        }

        int freeSlot = container.FreeContainerCell();
        if (freeSlot < 0)
        {
            facts.Add(new RefusedFact($"{container.DisplayName} is full ({container.ContainerSpaces} spaces)."));
            return;
        }

        if (container.ContainerMaxWeight is decimal maxWeight && container.ContentsWeight + item.TotalWeight > maxWeight)
        {
            facts.Add(new RefusedFact($"{container.DisplayName} cannot hold that much weight ({container.ContentsWeight + item.TotalWeight:0.##} > max {maxWeight:0.##})."));
            return;
        }

        // Check pack weight change (for example moving across packs, or into a container whose multiplier > 1)
        Character? dstOwner = OwnerOfPack(dst.RootPack);
        bool samePack = ReferenceEquals(src.RootPack, dst.RootPack);
        decimal dstBefore = dst.RootPack.CopyAt(dst.RootCell)!.TotalWeight;
        ItemCopy updatedDstRoot = ReplaceAtPath(dst.RootPack.CopyAt(dst.RootCell)!, [.. dst.ContainerSlots, freeSlot], 0, item);
        decimal addedWeight = samePack
            ? (updatedDstRoot.TotalWeight - dstBefore) - (src.ContainerSlots.Count == 0 ? item.TotalWeight : 0m)
            : (updatedDstRoot.TotalWeight - dstBefore);
        if (addedWeight > 0m && runner.Packs.WeightRefusal(runner, dstOwner, addedWeight) is string overweight)
        {
            facts.Add(new RefusedFact(overweight));
            return;
        }

        // Apply removal from source first, then re-resolve destination root if they shared the same root cell.
        WriteNested(src.RootPack, src.RootCell, src.ContainerSlots, null);
        WriteNested(dst.RootPack, dst.RootCell, [.. dst.ContainerSlots, freeSlot], item);
        MarkSystemicClockDirty();
        facts.Add(new StowedFact(item.Item, $"{container.DisplayName} (slot {freeSlot + 1})", item.DisplayName));
    }

    /// <summary>Takes the item at 1-based <paramref name="slot"/> from the container at <paramref name="containerToken"/> into <paramref name="toToken"/> (or the pack's first free cell).</summary>
    internal void UnpackFromContainer(string containerToken, int slot, string? toToken, List<PlayFact> facts)
    {
        if (slot < 1)
        {
            facts.Add(new RefusedFact("Container slots count from 1."));
            return;
        }

        if (!TryResolveNestedItem(containerToken, facts, out ResolvedItemRef? containerRef))
        {
            return;
        }

        ItemCopy container = containerRef!.Copy;
        if (!container.IsContainer)
        {
            facts.Add(new RefusedFact($"{container.DisplayName} is not a container."));
            return;
        }

        int zeroSlot = slot - 1;
        if (zeroSlot >= container.Contents.Count || container.Contents[zeroSlot] is not ItemCopy child)
        {
            facts.Add(new RefusedFact($"Slot {slot} of {container.DisplayName} is empty."));
            return;
        }

        Pack targetPack;
        int targetCell;
        string targetLabel;
        if (toToken is not null)
        {
            ItemPlace? parsed = ParsePlace(toToken, facts);
            if (parsed is not CellPlace dest)
            {
                if (parsed is not null)
                {
                    facts.Add(new RefusedFact($"'{toToken}' must name a pack or pack cell."));
                }

                return;
            }

            targetPack = dest.Pack;
            if (dest.Cell is int explicitCell)
            {
                (int width, int height) = PackRules.ItemSize(child.Item);
                if (!targetPack.CanPlaceRect(explicitCell, width, height, runner.Packs.Columns, runner.Packs.Spaces, ignoreOrigin: null, out List<int> covered, out string? bounds))
                {
                    facts.Add(new RefusedFact($"{child.DisplayName} doesn't fit at {dest.Label}: {bounds}."));
                    return;
                }

                if (covered.Count > 0)
                {
                    facts.Add(new RefusedFact($"{dest.Label} is occupied."));
                    return;
                }

                targetCell = explicitCell;
            }
            else
            {
                targetCell = FreeCellFor(child, targetPack);
                if (targetCell < 0)
                {
                    facts.Add(new RefusedFact($"{Capital(dest.Label)} is full ({runner.Packs.Spaces} spaces)."));
                    return;
                }
            }

            targetLabel = dest.Label;
        }
        else
        {
            targetPack = containerRef.RootPack;
            targetCell = FreeCellFor(child, targetPack);
            if (targetCell < 0)
            {
                facts.Add(new RefusedFact($"The pack is full ({runner.Packs.Spaces} spaces)."));
                return;
            }

            targetLabel = runner.Packs.Shared ? "party inventory" : $"{OwnerOfPack(targetPack)?.Name ?? "pack"}'s pack";
        }

        // Unpacking from a weight-reducing bag (weight_multiplier < 1) or across packs can increase pack weight.
        Character? destOwner = OwnerOfPack(targetPack);
        decimal srcBefore = containerRef.RootPack.CopyAt(containerRef.RootCell)!.TotalWeight;
        ItemCopy updatedContainerRoot = ReplaceAtPath(containerRef.RootPack.CopyAt(containerRef.RootCell)!, [.. containerRef.ContainerSlots, zeroSlot], 0, null);
        decimal netAdded = ReferenceEquals(containerRef.RootPack, targetPack)
            ? child.TotalWeight - (srcBefore - updatedContainerRoot.TotalWeight)
            : child.TotalWeight;
        if (netAdded > 0m && runner.Packs.WeightRefusal(runner, destOwner, netAdded) is string overweight)
        {
            facts.Add(new RefusedFact(overweight));
            return;
        }

        WriteNested(containerRef.RootPack, containerRef.RootCell, [.. containerRef.ContainerSlots, zeroSlot], null);
        targetPack.Put(targetCell, child);
        MarkSystemicClockDirty();
        facts.Add(new StowedFact(child.Item, targetLabel, child.DisplayName));
    }

    /// <summary>The first cell of <paramref name="pack"/> where <paramref name="copy"/> fits by its size, or -1.</summary>
    private int FreeCellFor(ItemCopy copy, Pack pack)
    {
        (int width, int height) = PackRules.ItemSize(copy.Item);
        return pack.FindFreeRect(width, height, runner.Packs.Columns, runner.Packs.Spaces);
    }

    /// <summary>Lists the contents, nested containers, and weight of the container at <paramref name="containerToken"/>.</summary>
    internal void ShowContents(string containerToken, List<PlayFact> facts)
    {
        if (!TryResolveNestedItem(containerToken, facts, out ResolvedItemRef? containerRef))
        {
            return;
        }

        ItemCopy container = containerRef!.Copy;
        if (!container.IsContainer)
        {
            facts.Add(new RefusedFact($"{container.DisplayName} is not a container."));
            return;
        }

        List<string> lines = [];
        for (int i = 0; i < container.Contents.Count; i++)
        {
            if (container.Contents[i] is ItemCopy child)
            {
                string extra = child.IsContainer
                    ? $" ({child.Contents.Count(c => c is not null)}/{child.ContainerSpaces} items, {child.TotalWeight:0.##} wt)"
                    : $" ({child.TotalWeight:0.##} wt)";
                lines.Add($"[{i + 1}] {child.DisplayName}{extra}");
            }
        }

        string cap = container.ContainerMaxWeight is decimal mw
            ? $"{container.ContentsWeight:0.##}/{mw:0.##} wt"
            : $"{container.ContentsWeight:0.##} wt";
        string body = lines.Count == 0 ? "empty" : string.Join(", ", lines);
        facts.Add(new TextFact($"{container.DisplayName} ({container.Contents.Count(c => c is not null)}/{container.ContainerSpaces} spaces, {cap}, total {container.TotalWeight:0.##} wt): {body}."));
    }

    internal string PackLabel(Character character) => runner.Packs.Shared ? "party inventory" : $"{character.Name}'s pack";

    private static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    internal string RoomGuidance()
    {
        return runner.Packs.Shared
            ? $"the party's pack is full ({runner.Packs.Spaces} spaces). Sell, move or discard something first."
            : $"every member's pack is full ({runner.Packs.Spaces} spaces each). Sell, move or discard something first.";
    }

    internal bool TryPartyMember(int member, string command, out Character character, List<PlayFact> facts)
    {
        if (member < 1 || member > State.Party.Count)
        {
            character = null!;
            facts.Add(new RefusedFact($"{member} is not a party member; use {command} <member> <item-id>. Members: {MemberChoices()}."));
            return false;
        }

        character = State.Party[member - 1];
        return true;
    }

    internal string CarriedGuidance(Character character, string? verb = null)
    {
        string hint = verb switch
        {
            "throw" => "Use throw <item> <direction> or throw <item> at <object|foe> with a carried item.",
            "drop" => "Use drop <item> with a carried item.",
            _ => "Use equip <member> <item-id> with a carried item.",
        };
        return $"{hint} Carried: {ItemChoices(runner.Packs.PackOf(State, character))}";
    }

    private string EquippedGuidance(Character character) => $"Use unequip <member> <item-id> with one of {character.Name}'s equipped items: {ItemChoices(character.Equipment)}";

    private string MemberChoices()
    {
        return State.Party.Count == 0
            ? "none"
            : string.Join(", ", State.Party.Select((character, index) => $"{index + 1}={character.Name}"));
    }

    internal static string ItemChoices(IEnumerable<Definition> items)
    {
        List<string> choices = items
            .GroupBy(item => item.QualifiedId, StringComparer.Ordinal)
            .Select(group => $"{group.Key}{(group.Count() == 1 ? "" : $" ×{group.Count()}")}")
            .ToList();
        return choices.Count == 0 ? "none" : string.Join(", ", choices);
    }
}

/// <summary>A single existing item copy put on or taken off by a member.</summary>
public sealed record EquipmentFact(bool Equipped, int Member, string Who, Definition Item, string? DisplayName = null) : PlayFact
{
    public override string Kind => Equipped ? "equipped" : "unequipped";

    public override string Describe() => $"{Who} {(Equipped ? "equips" : "unequips")} {DisplayName ?? Item.Name}.";
}

/// <summary>An item moved to another pack cell or slot.</summary>
public sealed record StowedFact(Definition Item, string To, string? DisplayName = null) : PlayFact
{
    public override string Kind => "stowed";

    public override string Describe() => $"{DisplayName ?? Item.Name} goes to {To}.";
}

/// <summary>An item taken out of the game to free its space.</summary>
public sealed record DiscardedFact(Definition Item, string From, string? DisplayName = null) : PlayFact
{
    public override string Kind => "discarded";

    public override string Describe() => $"{DisplayName ?? Item.Name} is discarded from {From}.";
}
