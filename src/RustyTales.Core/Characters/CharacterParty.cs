using RustyTales.Core.Definitions;

namespace RustyTales.Core.Characters;

/// <summary>
/// Some characters who belong together: the player's party, a wolf pack, a merchant's crew. Its members are
/// characters like any other, and each is in at most one party.
/// </summary>
/// <remarks>
/// The player's party is one of these, but where it is and what is in its shared pack are kept with the campaign
/// (<see cref="Campaigns.CampaignState.Position"/>, <see cref="Campaigns.CampaignState.Inventory"/>), so
/// <see cref="Position"/> and <see cref="Stash"/> are empty for it.
/// </remarks>
public sealed class CharacterParty
{
    internal CharacterParty(string id, string name, CharacterCollection characters)
    {
        Id = id;
        Name = name;
        Members = new CharacterList(characters, this);
    }

    /// <summary>Its permanent ID, made as a character's is (see <see cref="CharacterIds"/>).</summary>
    public string Id { get; internal set; }

    public string Name { get; set; }

    /// <summary>The <c>party</c> definition it was made from, or null.</summary>
    public Definition? Definition { get; set; }

    /// <summary>Its members in order.</summary>
    public CharacterList Members { get; }

    /// <summary>The ID of the member who leads it, or null for the first.</summary>
    public string? LeaderId { get; set; }

    /// <summary>The member who leads it, or null when it has no members.</summary>
    public Character? Leader => Members.FirstOrDefault(member => member.Id == LeaderId) ?? Members.FirstOrDefault();

    /// <summary>Whether it moves as one and holds the position for all its members. Else each member stands by itself.</summary>
    public bool Together { get; internal set; } = true;

    /// <summary>Where it is while it travels together, or null when it is on no map. Set by <see cref="CharacterCollection.Place(CharacterParty, CharacterPosition?)"/>.</summary>
    public CharacterPosition? Position { get; internal set; }

    /// <summary>The cell of its area it keeps to while it wanders, where it was last placed.</summary>
    public (int X, int Y)? Anchor { get; internal set; }

    /// <summary>Whether it follows its definition's route, when it has one.</summary>
    public bool OnRoute { get; set; } = true;

    /// <summary>What it carries that belongs to no one member.</summary>
    public Pack Stash { get; } = new();

    /// <summary>The money it holds in common, by currency ID.</summary>
    public Dictionary<string, decimal> Balances { get; } = new(StringComparer.Ordinal);

    /// <summary>Whether it leaves its dead where they fall, instead of carrying them along.</summary>
    public bool LeavesFallen { get; set; }

    /// <summary>The formation its members stand in, or null: then they stand in their order.</summary>
    public Definition? Formation { get; set; }

    /// <summary>Where it is in a module's own idea of the world, for a party on no map. No rule reads it.</summary>
    public string? Location { get; set; }

    /// <summary>Where it is going in a module's own idea of the world. No rule reads it.</summary>
    public string? TargetLocation { get; set; }
}
