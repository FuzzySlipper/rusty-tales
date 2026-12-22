using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>
/// The one way a script names a character: by its exact permanent ID. A number or a name can
/// come to mean someone else after a reorder or a rename, so only commands a player types
/// accept them (<see cref="CharacterSelector"/>).
/// </summary>
internal static class ScriptMembers
{
    /// <summary>The 1-based party number of the member whose ID is the operation's <paramref name="field"/>; refuses the operation when there is none.</summary>
    public static int Require(CampaignContext campaign, JsonElement operation, string opName, string field = "member")
    {
        string? id = operation.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new Kernel.Scripts.ScriptValueException($"{opName} needs {field}, as a character ID.");
        }

        return Require(campaign, id, opName);
    }

    public static int Require(CampaignContext campaign, string id, string opName)
    {
        int index = IndexOf(campaign.Campaign.Party, id);
        return index >= 0 ? index + 1 : throw new ScriptRefusedException($"{opName}: {Unknown(campaign.Campaign.Party, id, "active party member")}");
    }

    /// <summary>The character in <paramref name="characters"/> with this exact ID, or null.</summary>
    public static Character? Find(IReadOnlyList<Character> characters, string? id)
    {
        int index = id is null ? -1 : IndexOf(characters, id);
        return index >= 0 ? characters[index] : null;
    }

    /// <summary>Says that <paramref name="id"/> names nobody in <paramref name="characters"/>, and lists the IDs that do.</summary>
    public static string Unknown(IReadOnlyList<Character> characters, string id, string what) => characters.Count == 0
        ? $"no {what} has the ID '{id}'; there are none."
        : $"no {what} has the ID '{id}'. Scripts name characters by ID: {string.Join(", ", characters.Select(character => $"{character.Id} ({character.Name})"))}.";

    private static int IndexOf(IReadOnlyList<Character> characters, string id)
    {
        for (int index = 0; index < characters.Count; index++)
        {
            if (string.Equals(characters[index].Id, id, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }
}
