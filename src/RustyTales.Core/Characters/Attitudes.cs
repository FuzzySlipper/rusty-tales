using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;

namespace RustyTales.Core.Characters;

/// <summary>How one character feels about another. It goes one way: a wolf can hunt a porter who isn't its enemy.</summary>
public enum Attitude
{
    Hostile,
    Neutral,
    Friendly,
}

/// <summary>
/// An attitude a character has of its own, whatever its faction says. One with <paramref name="UntilCalm"/> came from
/// being attacked, and goes when the character gives up the chase and is home again.
/// </summary>
public sealed record PersonalAttitude(Attitude Attitude, string? Reason = null, bool UntilCalm = false);

/// <summary>
/// What a personal attitude can be toward: <c>character:&lt;id&gt;</c>, <c>party:&lt;id&gt;</c> (whoever is in that
/// party), <c>party</c> (whoever is in the player's) or <c>faction:&lt;id&gt;</c>, and which of a character's own
/// applies to someone.
/// </summary>
public static class Attitudes
{
    /// <summary>The faction of the player's party where nothing gives it another.</summary>
    internal const string PartyFaction = "party";

    /// <summary>What <c>toward</c> says for the player's party.</summary>
    public const string Party = "party";

    /// <summary>What <c>set_attitude</c> takes to forget one.</summary>
    internal const string None = "none";

    /// <summary>What <c>toward</c> may say, for descriptions and errors.</summary>
    internal const string TowardForms = "\"character:<id>\", \"party:<id>\" (whoever is in that party), \"party\" (whoever is in the player's party) or \"faction:<id>\"";

    private const string CharacterPrefix = "character:";
    private const string PartyPrefix = "party:";
    private const string FactionPrefix = "faction:";

    /// <summary>The attitudes by name, from worst to best.</summary>
    public static IReadOnlyList<string> Names { get; } = [.. Enum.GetValues<Attitude>().Select(Name)];

    public static string Name(Attitude attitude) => attitude.ToString().ToLowerInvariant();

    /// <summary>The attitude with that name, or null.</summary>
    public static Attitude? Named(string? name) => Names.ToList().IndexOf(name ?? "") is int index and >= 0 ? (Attitude)index : null;

    public static string TowardCharacter(string id) => CharacterPrefix + id;

    public static string TowardFaction(string faction) => FactionPrefix + faction;

    /// <summary>Whether <paramref name="toward"/> has one of the forms it may have.</summary>
    public static bool IsToward(string? toward) => toward is not null
        && (toward == Party
            || (toward.StartsWith(CharacterPrefix, StringComparison.Ordinal) && toward.Length > CharacterPrefix.Length)
            || (toward.StartsWith(PartyPrefix, StringComparison.Ordinal) && toward.Length > PartyPrefix.Length)
            || (toward.StartsWith(FactionPrefix, StringComparison.Ordinal) && toward.Length > FactionPrefix.Length));

    /// <summary>
    /// The attitude <paramref name="who"/> has of its own to someone: to <paramref name="about"/> themselves, else to the
    /// party they are in, else to the player's party when they are in it, else to their faction. Null when it has none.
    /// </summary>
    public static Attitude? Personal(Character who, Character? about, bool inParty, string? faction)
    {
        string? id = about?.Id;
        string? party = about?.Party?.Id;
        PersonalAttitude? toTheirs = null;
        // Asked of every pair in view each time a creature looks around, so it builds no keys.
        PersonalAttitude? toParty = null;
        PersonalAttitude? toFaction = null;
        for (int index = 0; index < who.Attitudes.Count; index++)
        {
            string toward = who.Attitudes.GetKeyAtIndex(index);
            PersonalAttitude own = who.Attitudes.GetValueAtIndex(index);
            if (Is(toward, CharacterPrefix, id))
            {
                return own.Attitude;
            }

            if (Is(toward, PartyPrefix, party))
            {
                toTheirs = own;
            }
            else if (inParty && toward == Party)
            {
                toParty = own;
            }
            else if (Is(toward, FactionPrefix, faction))
            {
                toFaction = own;
            }
        }

        return (toTheirs ?? toParty ?? toFaction)?.Attitude;

        static bool Is(string toward, string prefix, string? id) => id is not null
            && toward.Length == prefix.Length + id.Length
            && toward.StartsWith(prefix, StringComparison.Ordinal)
            && toward.EndsWith(id, StringComparison.Ordinal);
    }

    /// <summary>
    /// Does a checked <c>set_attitude</c> operation for <paramref name="who"/>. <c>self</c> is the character with ID
    /// <paramref name="self"/>, and <paramref name="nameOf"/> gives a character's name by ID. Returns what changed, or null when it was so already.
    /// </summary>
    internal static AttitudeSetFact? Set(Character who, JsonElement operation, string? self, Func<string, string?> nameOf)
    {
        string toward = operation.GetProperty("toward").GetString()!;
        if (toward == "self")
        {
            if (self is null || self == who.Id)
            {
                return null;
            }

            toward = TowardCharacter(self);
        }

        string attitude = operation.GetProperty("attitude").GetString()!;
        string? reason = operation.TryGetProperty("reason", out JsonElement why) ? why.GetString() : null;
        PersonalAttitude? before = who.Attitudes.GetValueOrDefault(toward);
        PersonalAttitude? now = Named(attitude) is Attitude named ? new PersonalAttitude(named, reason) : null;
        if (before == now)
        {
            return null;
        }

        if (now is null)
        {
            who.Attitudes.Remove(toward);
        }
        else
        {
            who.Attitudes[toward] = now;
        }

        string towardName = toward == Party ? "the party"
            : toward.StartsWith(CharacterPrefix, StringComparison.Ordinal)
                ? nameOf(toward[CharacterPrefix.Length..]) ?? toward[CharacterPrefix.Length..]
                : toward[(toward.IndexOf(':', StringComparison.Ordinal) + 1)..];
        return new AttitudeSetFact(who.Id, who.Name, toward, towardName, attitude, reason);
    }

    /// <summary>A set attitude as people read it.</summary>
    internal static string Describe(string who, string toward, string attitude, string? reason) => attitude == None
        ? $"{who} no longer feels any particular way about {toward}."
        : $"{who} is now {attitude} toward {toward}{(reason is null ? "" : $": {reason}")}.";
}

/// <summary>Whom an attitude is toward; an operation may also say <c>self</c>, the creature acting.</summary>
internal sealed record AttitudeTowardKind(bool Self = false) : FieldKind
{
    public override string Describe() => Attitudes.TowardForms + (Self ? ", or \"self\", the creature acting" : "");

    public override string? ShapeError(JsonElement value, string path) =>
        Unless(value.ValueKind == JsonValueKind.String && ((Self && value.ValueEquals("self")) || Attitudes.IsToward(value.GetString())), value, path);

    public override string? ScriptType(Func<string, bool> hasType) => "string";
}

/// <summary>A character's own attitude to someone was set, or forgotten when <paramref name="Attitude"/> is <c>none</c>.</summary>
public sealed record AttitudeSetFact(string Character, string Name, string Toward, string TowardName, string Attitude, string? Reason) : PlayFact
{
    public override string Kind => "attitude_set";

    public override string Describe() => Attitudes.Describe(Name, TowardName, Attitude, Reason);

    public override (string Key, object Value)? Details =>
        ("attitude", new { character = Character, toward = Toward, attitude = Attitude, reason = Reason });
}
