using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Characters;

/// <summary>Where an equipped item sits: a slot, and its place in it from 0 (a second ring is place 1).</summary>
public sealed record SlotPlacement(Definition Slot, int Position);

/// <summary>
/// A character's equipment laid out on the ruleset's slots. The equipment
/// list stays the one record of what is worn; each item sits in the first
/// slot, in declaration order, that takes its kind and still has room, so the
/// list's order decides which ring is the first. Items no slot has room for
/// (a character file with two suits of armour) are worn but in no slot.
/// </summary>
public static class EquipmentSlots
{
    /// <summary>Move commands' word for a pack: <c>pack</c>, <c>pack/3</c>, <c>2/pack/3</c>.</summary>
    public const string PackWord = "pack";

    /// <summary>Move commands' word for a character's equipment as a whole: <c>2/worn</c> equips into whichever slot takes the item.</summary>
    public const string WornWord = "worn";

    public static int CountOf(Definition slot) => slot.Json.TryGetProperty("count", out JsonElement count) ? count.GetInt32() : 1;

    public static bool Takes(Definition slot, Definition item)
    {
        string kind = item.Json.GetProperty("kind").GetString()!;
        return slot.Json.GetProperty("kinds").EnumerateArray().Any(taken => taken.GetString() == kind);
    }

    /// <summary>Each equipped item's place, index for index with <paramref name="equipment"/>; null for one in no slot.</summary>
    public static SlotPlacement?[] Place(RuleSet rules, IReadOnlyList<Definition> equipment)
    {
        SlotPlacement?[] placed = new SlotPlacement?[equipment.Count];
        Dictionary<Definition, int> filled = [];
        for (int index = 0; index < equipment.Count; index++)
        {
            foreach (Definition slot in rules.Slots)
            {
                int used = filled.GetValueOrDefault(slot);
                if (used < CountOf(slot) && Takes(slot, equipment[index]))
                {
                    placed[index] = new SlotPlacement(slot, used);
                    filled[slot] = used + 1;
                    break;
                }
            }
        }

        return placed;
    }

    /// <summary>The equipment index of the item at <paramref name="slot"/>'s <paramref name="position"/>, or -1 when it is empty.</summary>
    public static int IndexAt(RuleSet rules, IReadOnlyList<Definition> equipment, Definition slot, int position)
    {
        SlotPlacement?[] placed = Place(rules, equipment);
        return Array.FindIndex(placed, place => place?.Slot == slot && place.Position == position);
    }

    /// <summary>Why no slot can hold <paramref name="item"/>, or null when one takes its kind or the set has no slots.</summary>
    public static string? SlotProblem(RuleSet rules, Definition item)
    {
        if (rules.Slots.Count == 0 || rules.Slots.Any(slot => Takes(slot, item)))
        {
            return null;
        }

        string kind = item.Json.GetProperty("kind").GetString()!;
        return $"{item.Name} can't be worn: no equipment slot takes {kind} items. Slots: {Describe(rules)}.";
    }

    /// <summary>The slots and the kinds each takes, for guidance: "weapon (weapon), body (armour)".</summary>
    public static string Describe(RuleSet rules)
    {
        return rules.Slots.Count == 0
            ? "none"
            : string.Join(", ", rules.Slots.Select(slot =>
                $"{slot.Id}{(CountOf(slot) > 1 ? $" ×{CountOf(slot)}" : "")} ({string.Join(", ", slot.Json.GetProperty("kinds").EnumerateArray().Select(kind => kind.GetString()))})"));
    }
}
