using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;

namespace RustyTales.Core.Domains;

/// <summary>
/// Unified spell availability and level-gating helpers:
/// <list type="bullet">
/// <item><b>Item-owned spellbooks (<c>item.spellbook: true</c>):</b> a character can cast any spell
/// on their own sheet (<see cref="Character.Spells"/>) OR stored in any carried <c>spellbook</c> item
/// in their equipment, personal pack, or the party's shared pack (including nested containers).
/// Dropping or transferring the spellbook moves those spells with the physical item.</item>
/// <item><b>Optional spell level / circle gate:</b> enforces <c>spell.min_level</c> and/or
/// <c>spell.gate_by_circle: true</c> consistently across field and combat casting.</item>
/// </list>
/// </summary>
public static class SpellAccess
{
    /// <summary>
    /// Every spell <paramref name="character"/> can currently access: sheet spells followed by spells
    /// from any carried <c>spellbook: true</c> items (equipment, personal pack, and shared party pack).
    /// </summary>
    public static IReadOnlyList<Definition> EffectiveSpells(RuleSet rules, CampaignState? state, Character character)
    {
        List<Definition> result = [];
        HashSet<Definition> seen = [];
        foreach (Definition spell in character.Spells)
        {
            if (seen.Add(spell))
            {
                result.Add(spell);
            }
        }

        foreach (ItemCopy copy in CarriedCopiesOf(character, state))
        {
            if (!copy.IsSpellbook)
            {
                continue;
            }

            foreach (Definition spell in copy.ResolvedSpells(rules))
            {
                if (seen.Add(spell))
                {
                    result.Add(spell);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Every spell available to <paramref name="character"/> during combat: sheet spells plus spells
    /// inside carried <c>spellbook: true</c> <paramref name="combatItems"/>.
    /// </summary>
    public static IReadOnlyList<Definition> EffectiveCombatSpells(RuleSet rules, Character character, IReadOnlyList<CombatItem> combatItems)
    {
        List<Definition> result = [];
        HashSet<Definition> seen = [];
        foreach (Definition spell in character.Spells)
        {
            if (seen.Add(spell))
            {
                result.Add(spell);
            }
        }

        foreach (CombatItem entry in combatItems)
        {
            if (!entry.Copy.IsSpellbook)
            {
                continue;
            }

            foreach (ItemCopy copy in entry.Copy.AllCopiesRecursive())
            {
                if (!copy.IsSpellbook)
                {
                    continue;
                }

                foreach (Definition spell in copy.ResolvedSpells(rules))
                {
                    if (seen.Add(spell))
                    {
                        result.Add(spell);
                    }
                }
            }
        }

        return result;
    }

    /// <summary>Whether <paramref name="character"/> knows <paramref name="spell"/> or carries a spellbook containing it.</summary>
    public static bool HasSpell(RuleSet rules, CampaignState? state, Character character, Definition spell)
    {
        if (character.Spells.Contains(spell))
        {
            return true;
        }

        foreach (ItemCopy copy in CarriedCopiesOf(character, state))
        {
            if (copy.IsSpellbook && copy.ResolvedSpells(rules).Contains(spell))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether the ruleset defines any physical <c>spellbook: true</c> item (for clear refusal phrasing).</summary>
    public static bool RulesetUsesSpellbooks(RuleSet rules) =>
        rules.OfType(DefinitionTypes.Item).Any(item =>
            item.Json.TryGetProperty("spellbook", out JsonElement sbEl) && sbEl.ValueKind == JsonValueKind.True);

    /// <summary>
    /// Minimum character level required to cast <paramref name="spell"/> from <c>spell.min_level</c>
    /// and/or <c>spell.gate_by_circle: true</c>, or null when the spell is not level-gated.
    /// </summary>
    public static int? RequiredLevel(RuleSet rules, IReadOnlyDictionary<Definition, int> classLevels, Definition spell)
    {
        int? required = null;
        if (spell.Json.TryGetProperty("min_level", out JsonElement minEl) && minEl.ValueKind == JsonValueKind.Number)
        {
            int minLevel = minEl.GetInt32();
            if (minLevel > 0)
            {
                required = minLevel;
            }
        }

        if (spell.Json.TryGetProperty("gate_by_circle", out JsonElement gateEl)
            && gateEl.ValueKind == JsonValueKind.True
            && spell.Json.TryGetProperty("lists", out JsonElement listsEl)
            && listsEl.ValueKind == JsonValueKind.Object)
        {
            int? matchedCircle = null;
            int? anyCircle = null;
            foreach (JsonProperty entry in listsEl.EnumerateObject())
            {
                int circle = entry.Value.GetInt32();
                if (circle <= 0)
                {
                    continue;
                }

                if (anyCircle is null || circle < anyCircle.Value)
                {
                    anyCircle = circle;
                }

                if (rules.TryReference(spell, $"$.lists.{entry.Name}") is Definition cls && classLevels.ContainsKey(cls))
                {
                    if (matchedCircle is null || circle < matchedCircle.Value)
                    {
                        matchedCircle = circle;
                    }
                }
            }

            int? effectiveCircle = matchedCircle ?? anyCircle;
            if (effectiveCircle is int c && (required is null || c > required.Value))
            {
                required = c;
            }
        }

        return required;
    }

    /// <summary>Returns a clear refusal message when <paramref name="character"/> is below <paramref name="spell"/>'s level gate; null otherwise.</summary>
    public static string? LevelProblem(RuleSet rules, Character character, Definition spell) =>
        LevelProblem(rules, character.Name, character.Level, character.ClassLevels(), spell);

    /// <summary>Returns a clear refusal message when <paramref name="character"/> cannot learn <paramref name="spell"/> (class list, castability, or level gate); null otherwise.</summary>
    public static string? LearnProblem(RuleSet rules, Character character, Definition spell)
    {
        if (CharacterRules.SpellProblem(rules, character, spell) is string ruleProblem)
        {
            return ruleProblem;
        }

        if (RequiredLevel(rules, character.ClassLevels(), spell) is int required && character.Level < required)
        {
            return $"{character.Name} must be at least level {required} to learn {spell.Name}.";
        }

        return null;
    }

    /// <summary>Returns a clear refusal message when <paramref name="creature"/> is below <paramref name="spell"/>'s level gate; null otherwise.</summary>
    public static string? LevelProblem(RuleSet rules, string casterName, Creature creature, Definition spell) =>
        LevelProblem(rules, casterName, creature.Level ?? 0, creature.ClassLevels, spell);

    private static string? LevelProblem(RuleSet rules, string casterName, int level, IReadOnlyDictionary<Definition, int> classLevels, Definition spell)
    {
        if (RequiredLevel(rules, classLevels, spell) is int required && level < required)
        {
            return $"{casterName} must be at least level {required} to cast {spell.Name}.";
        }

        return null;
    }

    /// <summary>
    /// Inscribes <paramref name="spell"/> into a carried <c>spellbook: true</c> item copy belonging to
    /// <paramref name="recipient"/> (or shared party inventory when applicable). Updates the copy in-place
    /// so the inscribed spell moves with the book and persists across saves.
    /// </summary>
    public static bool TryInscribe(
        RuleSet rules,
        CampaignState state,
        Character? recipient,
        Definition? bookItemDef,
        Definition spell,
        out ItemCopy? updatedBook,
        out bool alreadyPresent,
        out string? error)
    {
        updatedBook = null;
        alreadyPresent = false;
        error = null;

        bool Matches(ItemCopy copy) =>
            copy.IsSpellbook && (bookItemDef is null || copy.Item == bookItemDef);

        if (recipient is not null)
        {
            if (TryInscribeInPack(rules, recipient.Pack, Matches, spell, out updatedBook, out alreadyPresent))
            {
                return true;
            }

            if (TryInscribeInEquipment(rules, recipient.Equipment, Matches, spell, out updatedBook, out alreadyPresent))
            {
                return true;
            }
        }

        if (TryInscribeInPack(rules, state.Inventory, Matches, spell, out updatedBook, out alreadyPresent))
        {
            return true;
        }

        foreach (Character ally in state.Party)
        {
            if (ReferenceEquals(ally, recipient))
            {
                continue;
            }

            if (TryInscribeInPack(rules, ally.Pack, Matches, spell, out updatedBook, out alreadyPresent)
                || TryInscribeInEquipment(rules, ally.Equipment, Matches, spell, out updatedBook, out alreadyPresent))
            {
                return true;
            }
        }

        string bookName = bookItemDef?.Name ?? "a spellbook";
        error = $"No carried {bookName} is available to inscribe {spell.Name}.";
        return false;
    }

    /// <summary>Inscribes as <see cref="TryInscribe"/> does and says so; returns why it couldn't, or null.</summary>
    internal static string? Inscribe(RuleSet rules, CampaignState state, Character? recipient, Definition? bookItem, Definition spell, List<PlayFact> facts)
    {
        if (!TryInscribe(rules, state, recipient, bookItem, spell, out ItemCopy? book, out bool alreadyPresent, out string? error))
        {
            return error ?? $"Could not inscribe {spell.Name}.";
        }

        facts.Add(new TextFact(alreadyPresent
            ? $"{spell.Name} is already inscribed in {book!.DisplayName}."
            : $"Inscribed {spell.Name} into {book!.DisplayName}."));
        return null;
    }

    private static bool TryInscribeInPack(
        RuleSet rules,
        Pack pack,
        Func<ItemCopy, bool> matches,
        Definition spell,
        out ItemCopy? updatedBook,
        out bool alreadyPresent)
    {
        for (int cell = 0; cell < pack.CopyCells.Count; cell++)
        {
            if (pack.CopyAt(cell) is not ItemCopy copy)
            {
                continue;
            }

            if (TryInscribeRecursive(rules, copy, matches, spell, out ItemCopy replaced, out updatedBook, out alreadyPresent))
            {
                pack.Put(cell, replaced);
                return true;
            }
        }

        updatedBook = null;
        alreadyPresent = false;
        return false;
    }

    private static bool TryInscribeInEquipment(
        RuleSet rules,
        ItemList equipment,
        Func<ItemCopy, bool> matches,
        Definition spell,
        out ItemCopy? updatedBook,
        out bool alreadyPresent)
    {
        for (int i = 0; i < equipment.Count; i++)
        {
            ItemCopy copy = equipment.CopyAt(i);
            if (TryInscribeRecursive(rules, copy, matches, spell, out ItemCopy replaced, out updatedBook, out alreadyPresent))
            {
                equipment.SetCopy(i, replaced);
                return true;
            }
        }

        updatedBook = null;
        alreadyPresent = false;
        return false;
    }

    private static bool TryInscribeRecursive(
        RuleSet rules,
        ItemCopy copy,
        Func<ItemCopy, bool> matches,
        Definition spell,
        out ItemCopy replaced,
        out ItemCopy? updatedBook,
        out bool alreadyPresent)
    {
        if (matches(copy))
        {
            alreadyPresent = copy.ResolvedSpells(rules).Contains(spell);
            updatedBook = alreadyPresent ? copy : copy.WithInscribedSpell(rules, spell);
            replaced = updatedBook;
            return true;
        }

        for (int i = 0; i < copy.Contents.Count; i++)
        {
            if (copy.Contents[i] is ItemCopy child
                && TryInscribeRecursive(rules, child, matches, spell, out ItemCopy replacedChild, out updatedBook, out alreadyPresent))
            {
                replaced = copy.PutInContainer(i, replacedChild);
                return true;
            }
        }

        replaced = copy;
        updatedBook = null;
        alreadyPresent = false;
        return false;
    }

    private static IEnumerable<ItemCopy> CarriedCopiesOf(Character character, CampaignState? state)
    {
        foreach (ItemCopy worn in character.Equipment.Copies)
        {
            foreach (ItemCopy nested in worn.AllCopiesRecursive())
            {
                yield return nested;
            }
        }

        foreach (ItemCopy? cell in character.Pack.CopyCells)
        {
            if (cell is null)
            {
                continue;
            }

            foreach (ItemCopy nested in cell.AllCopiesRecursive())
            {
                yield return nested;
            }
        }

        if (state is not null)
        {
            foreach (ItemCopy? cell in state.Inventory.CopyCells)
            {
                if (cell is null)
                {
                    continue;
                }

                foreach (ItemCopy nested in cell.AllCopiesRecursive())
                {
                    yield return nested;
                }
            }
        }
    }
}
