using System.Text.Json.Nodes;

namespace RustyTales.Core.Authoring.Uaf;

/// <summary>Writes the <c>character</c> definitions the importers make of a design's monster and character records.</summary>
internal static class ImportedCharacters
{
    /// <summary>A monster record: its health is rolled for each one met, and it fights as a class at a level.</summary>
    /// <param name="classRef">The class it fights as, or null to keep the one it extends or patches.</param>
    public static JsonObject Creature(string name, string? classRef, int level, string hitPointsTrack, string hitPoints, JsonObject stats, JsonArray actions, int xp)
    {
        JsonObject actsAs = [];
        if (classRef is not null)
        {
            actsAs["class"] = classRef;
        }

        actsAs["level"] = level;
        return new JsonObject
        {
            ["name"] = name,
            ["vitals"] = new JsonObject { ["tracks"] = new JsonObject { [hitPointsTrack.Split(':')[^1]] = hitPoints } },
            ["stats"] = stats,
            ["combat"] = new JsonObject { ["acts_as"] = actsAs, ["actions"] = actions, ["xp"] = xp },
        };
    }

    /// <summary>A character record: someone who can join the party, made at first level with <paramref name="hitPoints"/>.</summary>
    public static JsonObject Person(
        string id, string name, string? race, string? creation, string? classRef, int hitPoints, JsonObject attributes, JsonObject tracks, JsonObject balances, JsonArray equipment)
    {
        JsonObject belongings = new() { ["balances"] = balances };
        if (equipment.Count > 0)
        {
            belongings["equipment"] = equipment;
        }

        return new JsonObject
        {
            ["type"] = "character",
            ["id"] = id,
            ["name"] = name,
            ["race"] = race,
            ["vitals"] = new JsonObject { ["tracks"] = tracks },
            ["stats"] = attributes,
            ["progression"] = new JsonObject
            {
                ["creation"] = creation,
                ["levels"] = new JsonArray((JsonNode)new JsonObject { ["class"] = classRef, ["gain"] = hitPoints }),
                ["experience"] = 0,
            },
            ["belongings"] = belongings,
        };
    }
}
