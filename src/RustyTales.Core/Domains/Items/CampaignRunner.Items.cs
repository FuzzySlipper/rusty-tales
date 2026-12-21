using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Core.Domains;

namespace RustyTales.Core.Campaigns;

/// <summary>The party's items (<see cref="PackDomain"/>, <see cref="EquipmentDomain"/>, <see cref="LootDomain"/>) over this runner.</summary>
public sealed partial class CampaignRunner
{
    private Upkeep? _upkeep;

    /// <summary>Each step's condition and worn-item upkeep, expiry and anti-magic.</summary>
    internal Upkeep Upkeep => _upkeep ??= new(this);

    private Equipment? _equipment;
    private Items? _items;
    private Loot? _loot;
    private ItemUse? _itemUse;

    /// <summary>Equipping, moving, discarding and identifying items.</summary>
    internal Equipment Equipment => _equipment ??= new(this);

    /// <summary>What the party carries, and give and take events.</summary>
    internal Items Items => _items ??= new(this);

    /// <summary>Rolling loot tables.</summary>
    internal Loot Loot => _loot ??= new(this);

    /// <summary>Using a carried item.</summary>
    internal ItemUse ItemUse => _itemUse ??= new(this);

    /// <summary>
    /// Resolves a party member reference: a 1-based number (<c>1</c>),
    /// <c>party1</c>/<c>p1</c>, or an unambiguous party member name.
    /// </summary>
    public static bool TryResolveMemberToken(IReadOnlyList<Character> party, string token, out int member)
    {
        member = 0;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        string trimmed = token.Trim();
        if (int.TryParse(trimmed, out member))
        {
            return true;
        }

        if (trimmed.StartsWith("party", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(trimmed[5..], out member))
        {
            return true;
        }

        if ((trimmed.StartsWith('p') || trimmed.StartsWith('P'))
            && trimmed.Length > 1
            && int.TryParse(trimmed[1..], out member))
        {
            return true;
        }

        int matchedIndex = -1;
        for (int index = 0; index < party.Count; index++)
        {
            if (string.Equals(party[index].EffectiveId, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                member = index + 1;
                return true;
            }
        }

        for (int index = 0; index < party.Count; index++)
        {
            if (string.Equals(party[index].Name, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                if (matchedIndex >= 0)
                {
                    return false;
                }

                matchedIndex = index;
            }
        }

        if (matchedIndex >= 0)
        {
            member = matchedIndex + 1;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Unambiguously resolves an active party member token for typed script operations:
    /// exact stable character ID (<see cref="Character.EffectiveId"/>) first, then a 1-based
    /// integer slot index, then an unambiguous character display name. Intentionally omits
    /// CLI slot aliases (<c>p1</c>/<c>party1</c>) so a projected stable ID like <c>p2</c>
    /// never resolves to slot 2 after party reordering or removal.
    /// </summary>
    public static bool TryResolveScriptMemberToken(IReadOnlyList<Character> party, string token, out int member, out bool ambiguous)
    {
        member = 0;
        ambiguous = false;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        string trimmed = token.Trim();
        for (int index = 0; index < party.Count; index++)
        {
            if (string.Equals(party[index].EffectiveId, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                member = index + 1;
                return true;
            }
        }

        if (int.TryParse(trimmed, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int numeric))
        {
            if (numeric >= 1 && numeric <= party.Count)
            {
                member = numeric;
                return true;
            }

            return false;
        }

        int matchedIndex = -1;
        for (int index = 0; index < party.Count; index++)
        {
            if (string.Equals(party[index].Name, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                if (matchedIndex >= 0)
                {
                    ambiguous = true;
                    return false;
                }

                matchedIndex = index;
            }
        }

        if (matchedIndex >= 0)
        {
            member = matchedIndex + 1;
            return true;
        }

        return false;
    }
}
