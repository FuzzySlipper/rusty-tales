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

    /// <summary>Resolves a party ID, number, alias, or unambiguous name.</summary>
    public static bool TryResolveMemberToken(IReadOnlyList<Character> party, string token, out int member)
    {
        return CharacterSelector.TryPartyMember(party, token, aliases: true, out member, out _);
    }

    /// <summary>Resolves a script member token without interpreting player-only aliases.</summary>
    public static bool TryResolveScriptMemberToken(IReadOnlyList<Character> party, string token, out int member, out bool ambiguous)
    {
        return CharacterSelector.TryPartyMember(party, token, aliases: false, out member, out ambiguous);
    }
}
