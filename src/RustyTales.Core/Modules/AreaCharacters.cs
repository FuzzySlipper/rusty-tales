using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Modules;

/// <summary>A character an area writes in its own <c>characters</c>, as the character definition it is.</summary>
/// <param name="Origins">Where its fields come from, when that isn't the area's own file: a parent area or a patch.</param>
internal sealed record WrittenCharacter(RawDefinition Raw, Dictionary<string, FieldOrigin>? Origins);

/// <summary>
/// An area can write the people who live in it inline. Each entry is an ordinary <c>character</c> definition, with the
/// ID <c>&lt;area&gt;.&lt;id&gt;</c> and a position in that area; from here on nothing tells it from one written on its own.
/// </summary>
internal static class AreaCharacters
{
    public const string FieldName = "characters";

    /// <summary>Whether <paramref name="id"/> is a character's ID as an area gives it: the area's, a dot and its own.</summary>
    public static bool IsWrittenId(string id) => id.Split('.') is [string area, string own] && DefinitionIds.IsValid(area) && DefinitionIds.IsValid(own);

    /// <summary>The character definitions <paramref name="area"/> writes.</summary>
    /// <param name="listOrigin">Where the area's list comes from, when a parent area or a patch gave it.</param>
    public static List<WrittenCharacter> Of(
        JsonElement area,
        string module,
        string file,
        string rootPath,
        FieldOrigin? listOrigin,
        List<ModuleDiagnostic> diagnostics)
    {
        List<WrittenCharacter> written = [];
        if (area.ValueKind != JsonValueKind.Object
            || !area.TryGetProperty(FieldName, out JsonElement entries) || entries.ValueKind != JsonValueKind.Array
            || !area.TryGetProperty("id", out JsonElement idElement) || idElement.GetString() is not string areaId || !DefinitionIds.IsValid(areaId))
        {
            // The area's own check says what is wrong with it.
            return written;
        }

        FieldOrigin list = listOrigin ?? new FieldOrigin(module, file, rootPath);
        bool elsewhere = list.Module != module || list.File != file || list.RootPath != rootPath;
        HashSet<string> ids = new(StringComparer.Ordinal);
        for (int index = 0; index < entries.GetArrayLength(); index++)
        {
            string path = $"$.{FieldName}[{index}]";
            void Error(string at, string message) =>
                diagnostics.Add(new ModuleDiagnostic("area.characters", message, list.Module, list.File, list.FormatPath(at)));

            if (entries[index].ValueKind != JsonValueKind.Object)
            {
                // Reported as the wrong type with the area's other fields.
                continue;
            }

            JsonObject json = JsonNode.Parse(entries[index].GetRawText())!.AsObject();
            string? own = json["id"] is JsonValue text && text.TryGetValue(out string? given) ? given : null;
            if (own is null || !DefinitionIds.IsValid(own))
            {
                Error($"{path}.id", $"A character written in an area needs an \"id\" of its own there: {DefinitionIds.FormatDescription}.");
                continue;
            }

            if (!ids.Add(own))
            {
                Error($"{path}.id", $"Another character in this area has the ID '{own}'. Give each its own.");
                continue;
            }

            if (json.ContainsKey("type"))
            {
                Error($"{path}.type", "Leave \"type\" out: everyone in an area's characters is a character.");
                continue;
            }

            json["type"] = DefinitionTypes.Character.Name;
            json["id"] = $"{areaId}.{own}";
            json["position"] ??= new JsonObject();
            bool here = json["position"] is JsonObject position && position.TryAdd("area", $"{module}:{areaId}");

            Dictionary<string, FieldOrigin>? origins = null;
            if (elsewhere)
            {
                FieldOrigin entry = list with { FieldPrefix = $"{list.FieldPrefix ?? "$"}{path[1..]}", AttributeErrorsToOrigin = true };
                origins = json.ToDictionary(field => field.Key, _ => entry, StringComparer.Ordinal);
                if (here)
                {
                    origins["position.area"] = new FieldOrigin(module, file, rootPath);
                }
            }

            using JsonDocument document = JsonDocument.Parse(json.ToJsonString());
            written.Add(new WrittenCharacter(
                new RawDefinition(DefinitionTypes.Character, module, file, Definition.CombinePath(rootPath, path), document.RootElement.Clone()),
                origins));
        }

        return written;
    }
}
