using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    private Definition? ChangeItems(Definition evt, List<PlayFact> facts)
    {
        Definition item = _rules.Reference(evt, "$.item");
        int count = evt.Json.TryGetProperty("count", out var copies) ? copies.GetInt32() : 1;
        bool given = evt.Json.GetProperty("kind").GetString() == "give";
        if (given)
        {
            for (int index = 0; index < count; index++)
            {
                Packs.Stow(_state, item);
            }
        }
        else
        {
            if (_state.CarriedItems.Count(carried => carried == item) < count)
            {
                facts.Add(new RefusedFact($"the party needs {count} × {item.Name}."));
                return Next(evt, "$.on_refused");
            }

            for (int remaining = count; remaining > 0; remaining--)
            {
                Holdings().First(held => held.Item == item).Take();
            }
        }

        facts.Add(new ItemsFact(given, item, count));
        return Next(evt, "$.next");
    }

    /// <summary>One carried copy, where it is, and how to take it away.</summary>
    private sealed record Held(Definition Item, string? Holder, Action Take);

    /// <summary>
    /// Every carried copy, in the order items are offered or removed: the
    /// shared pack, then each member's own pack and equipment. Taking one
    /// changes the places after it, so look again after each take.
    /// </summary>
    private IEnumerable<Held> Holdings()
    {
        for (int cell = 0; cell < _state.Inventory.Cells.Count; cell++)
        {
            if (_state.Inventory[cell] is Definition item)
            {
                int taken = cell;
                yield return new Held(item, null, () => _state.Inventory.RemoveAt(taken));
            }
        }

        foreach (Character character in _state.Party)
        {
            for (int cell = 0; cell < character.Pack.Cells.Count; cell++)
            {
                if (character.Pack[cell] is Definition item)
                {
                    int taken = cell;
                    yield return new Held(item, character.Name, () => character.Pack.RemoveAt(taken));
                }
            }

            for (int index = 0; index < character.Equipment.Count; index++)
            {
                int taken = index;
                yield return new Held(character.Equipment[index], character.Name, () => character.Equipment.RemoveAt(taken));
            }
        }
    }
}
