using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;

namespace RustyTales.Core.Authoring;

/// <summary>
/// One place a definition names another, from the references the loader
/// recorded, with the authored objects around it: <paramref name="Containers"/>
/// runs from the definition itself to the object holding the field.
/// </summary>
internal sealed record GraphSite(Definition Target, string Path, IReadOnlyList<JsonElement> Containers)
{
    private JsonElement Owner => Containers[^1];

    /// <summary>The definition's own field this site is under: <c>actors</c> in <c>$.actors[0].event</c>.</summary>
    public string TopField => Path.Split('.', 3)[1].Split('[')[0];

    /// <summary>The field that names the target: <c>on_stay</c> in <c>$.continuous.surfaces[0].on_stay</c>.</summary>
    public string Field => Path[(Path.LastIndexOf('.') + 1)..];

    /// <summary>The nearest <c>when</c> around the site, not counting the definition's own.</summary>
    public string? Guard => Containers.Skip(1).Reverse().Select(container => Text(container, "when")).FirstOrDefault(when => when is not null);

    /// <summary>The ID of the placed thing this site belongs to: the actor, object, trigger or interactable.</summary>
    public string? PlacedId => Containers.Skip(1).Select(container => Text(container, "id")).FirstOrDefault(id => id is not null);

    /// <summary>The nearest map cell around the site (its <c>at</c>, or the one its <c>pos</c> is in), or null for something with no place.</summary>
    public (int X, int Y)? Cell => Containers.Skip(1).Reverse()
        .Select(container => CellOf(container, "at") ?? CellOf(container, "pos"))
        .FirstOrDefault(at => at is not null);

    /// <summary>
    /// Where the party arrives when this site names an area it travels to:
    /// an entry, or for a pit a cell. Null when the site only refers to the area.
    /// </summary>
    public (string? Entry, (int X, int Y)? At)? Arrival =>
        (Text(Owner, "entry") ?? Text(Owner, "to_entry")) is string entry ? (entry, null)
        : Field == "to_area" ? (null, CellOf(Owner, "to_at") ?? Cell)
        : null;

    public string? OwnerText(string field) => Text(Owner, field);

    /// <summary>The first text in a list beside the site, such as a topic's first keyword.</summary>
    public string? FirstOwnerText(string field) =>
        Owner.TryGetProperty(field, out JsonElement list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0
            ? list[0].GetString()
            : null;

    /// <summary>The wandering zone this site is for, when it is for one.</summary>
    public string? Zone => Path.Split('.') is [_, "wandering", "zones", string zone, ..] ? zone : null;

    /// <summary>The nearest <c>once</c> around the site.</summary>
    public bool Once(bool otherwise)
    {
        foreach (JsonElement container in Containers.Skip(1).Reverse())
        {
            if (container.TryGetProperty("once", out JsonElement once))
            {
                return once.ValueKind == JsonValueKind.True;
            }
        }

        return otherwise;
    }

    /// <summary>The number in the site's first list, counting from 1.</summary>
    public int Ordinal
    {
        get
        {
            int open = Path.IndexOf('[');
            return int.Parse(Path.AsSpan(open + 1, Path.IndexOf(']') - open - 1), System.Globalization.CultureInfo.InvariantCulture) + 1;
        }
    }

    /// <summary>Every place <paramref name="definition"/> names a loaded definition of <paramref name="type"/>.</summary>
    public static IEnumerable<GraphSite> Of(RuleSet rules, Definition definition, DefinitionType type)
    {
        foreach (ReferenceSite site in definition.References)
        {
            if (site.Kind is ReferenceKind reference
                && reference.DefinitionType == type.Name
                && rules.TryReference(definition, site.JsonPath) is Definition target
                && target.Type == type)
            {
                yield return new GraphSite(target, site.JsonPath, ContainersOf(definition.Json, site.JsonPath));
            }
        }
    }

    private static List<JsonElement> ContainersOf(JsonElement root, string path)
    {
        List<JsonElement> containers = [root];
        JsonElement current = root;
        string[] segments = path.Split('.');
        foreach (string segment in segments[1..^1])
        {
            string[] parts = segment.Split('[');
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(parts[0], out current))
            {
                break;
            }

            foreach (string index in parts[1..])
            {
                current = current[int.Parse(index.AsSpan(0, index.Length - 1), System.Globalization.CultureInfo.InvariantCulture)];
            }

            if (current.ValueKind == JsonValueKind.Object)
            {
                containers.Add(current);
            }
        }

        return containers;
    }

    private static string? Text(JsonElement container, string field) =>
        container.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static (int X, int Y)? CellOf(JsonElement container, string field) =>
        container.TryGetProperty(field, out JsonElement at)
        && at.ValueKind == JsonValueKind.Array
        && at.GetArrayLength() >= 2
            ? ((int)Math.Floor(at[0].GetDouble()), (int)Math.Floor(at[1].GetDouble()))
            : null;
}
