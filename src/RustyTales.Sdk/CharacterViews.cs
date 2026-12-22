namespace RustyTales.Sdk;

/// <summary>One field scripts read from a character. <paramref name="Read"/> works it out for the character with that ID, and only when a script asks for it.</summary>
public sealed record CharacterField(ScriptField Shape, Func<DomainContext, string, ScriptArg> Read);

/// <summary>
/// The part of a character one domain shows to scripts, read as
/// <c>character(id).&lt;view&gt;.&lt;field&gt;</c>. A script asks <c>character(id).has("&lt;view&gt;")</c>
/// before reading a part that some characters lack.
/// </summary>
/// <param name="Id">The view's name, such as <c>vitals</c>.</param>
/// <param name="TypeName">Its TypeScript interface.</param>
/// <param name="Has">Whether the character with that ID has this part.</param>
public sealed record CharacterView(string Id, string TypeName, string Description, IReadOnlyList<CharacterField> Fields, Func<DomainContext, string, bool> Has);

/// <summary>A party as scripts read it: its ID, its members' character IDs in order, and the ID of who leads it now.</summary>
public sealed record PartyMembership(string Id, IReadOnlyList<string> Members, string? Leader);

/// <summary>
/// The host's characters, looked up by permanent ID: what <c>character(id)</c>, <c>characters(...)</c>,
/// <c>party(id)</c> and <c>character_id(...)</c> read. The one domain that owns the characters registers it.
/// Methods given something that doesn't exist throw a <see cref="Kernel.Scripts.ScriptValueException"/>.
/// </summary>
public interface ICharacterDirectory
{
    /// <summary>The definition type a script creates characters from.</summary>
    string DefinitionType { get; }

    /// <summary>The fields every character has, read directly from its handle.</summary>
    IReadOnlyList<CharacterField> Fields { get; }

    bool Exists(DomainContext context, string id);

    /// <summary>Every character's ID, in ID order.</summary>
    IEnumerable<string> Ids(DomainContext context);

    /// <summary>The qualified area ID <paramref name="area"/> names.</summary>
    string AreaNamed(DomainContext context, string area);

    /// <summary>The IDs of the characters in the area with the qualified ID <paramref name="area"/>, in ID order, however they travel.</summary>
    IEnumerable<string> IdsIn(DomainContext context, string area);

    /// <summary>What else scripts read of a party, each looked up by the party's ID.</summary>
    IReadOnlyList<CharacterField> PartyFields { get; }

    /// <summary>The party with that ID, or null; for a null ID the player's, whose own ID is empty when the player has one character and no party.</summary>
    PartyMembership? Party(DomainContext context, string? id);

    /// <summary>Every party's ID, in ID order.</summary>
    IEnumerable<string> PartyIds(DomainContext context);

    /// <summary>The ID a party made by <paramref name="module"/> with <paramref name="key"/> has or would have.</summary>
    string KeyedPartyId(DomainContext context, string module, string key, string? definition);

    /// <summary>The ID a character created from <paramref name="definition"/> by <paramref name="module"/> with <paramref name="key"/> has or would have.</summary>
    string KeyedId(DomainContext context, string module, string definition, string key);

    /// <summary>Whether a registered <see cref="ICharacterCapability"/> is attached to the character.</summary>
    bool HasCapability(DomainContext context, string id, string capability);

    /// <summary>One field of the character's state for a registered <see cref="ICharacterCapability"/>, as its domain shows it.</summary>
    ScriptArg CapabilityField(DomainContext context, string id, string capability, string field);
}
