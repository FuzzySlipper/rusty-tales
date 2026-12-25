using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Domains.Flows;
using RustyTales.Kernel.Generation;

namespace RustyTales.Core.Generation;

/// <summary>The smoke, water and fire of an emitted area: a source or a full tank at each feature <c>emit.flows</c> names.</summary>
public static partial class GenEmitter
{
    private const double SourceHeight = 0.5;
    private const int PlaceDigits = 4;

    private static void ApplyEmittedFlows(JsonElement emit, GenCanvas canvas, JsonObject area)
    {
        if (!emit.TryGetProperty(FlowsDomain.FieldName, out JsonElement byKind))
        {
            return;
        }

        JsonObject flows = Child(area, FlowsDomain.FieldName);
        EmitSources(byKind, "smoke", canvas, area, flows);
        EmitSources(byKind, "water", canvas, area, flows);
        EmitSources(byKind, "fire", canvas, area, flows);
        if (!byKind.TryGetProperty("fills", out JsonElement fills))
        {
            return;
        }

        emit.TryGetProperty("voxels", out JsonElement voxels);
        JsonArray boxes = List(Child(flows, "water"), "fills");
        foreach (GenFeature feature in canvas.Features)
        {
            if (!fills.TryGetProperty(feature.Kind, out JsonElement fill))
            {
                continue;
            }

            (double width, double depth, double height) = FlowBox.Point(fill.GetProperty("size"));
            if (int.IsOddInteger(PropTurn(voxels, canvas, feature)))
            {
                (width, depth) = (depth, width);
            }

            double foot = CellFloorZ(area, feature.X, feature.Y) + (fill.TryGetProperty("height", out JsonElement up) ? up.GetDouble() : 0);
            (double x, double y) = (feature.X + 0.5, feature.Y + 0.5);
            boxes.Add((JsonNode)new JsonObject
            {
                ["min"] = Place(x - (width / 2), y - (depth / 2), foot),
                ["max"] = Place(x + (width / 2), y + (depth / 2), foot + height),
            });
        }
    }

    private static void EmitSources(JsonElement byKind, string kind, GenCanvas canvas, JsonObject area, JsonObject flows)
    {
        if (!byKind.TryGetProperty(kind, out JsonElement byFeature))
        {
            return;
        }

        JsonArray sources = List(Child(flows, kind), "sources");
        HashSet<string> used = [.. sources.Select(source => source!["id"]!.GetValue<string>())];
        Dictionary<string, int> numbers = new(StringComparer.Ordinal);
        foreach (GenFeature feature in canvas.Features)
        {
            if (!byFeature.TryGetProperty(feature.Kind, out JsonElement template))
            {
                continue;
            }

            string name = template.TryGetProperty("id", out JsonElement id) ? id.GetString()! : feature.Kind;
            bool alone = canvas.Features.Count(other => other.Kind == feature.Kind) == 1;
            int number = numbers.GetValueOrDefault(name, 1);
            JsonObject source = JsonNode.Parse(template.GetRawText())!.AsObject();
            source.Remove("height");
            source["id"] = alone && used.Add(name) ? name : NextUniqueId(name, used, ref number);
            numbers[name] = number;
            double height = template.TryGetProperty("height", out JsonElement up) ? up.GetDouble() : SourceHeight;
            source["pos"] = Place(feature.X + 0.5, feature.Y + 0.5, CellFloorZ(area, feature.X, feature.Y) + height);
            sources.Add((JsonNode)source);
        }
    }

    private static JsonArray Place(double x, double y, double z) => new(Math.Round(x, PlaceDigits), Math.Round(y, PlaceDigits), Math.Round(z, PlaceDigits));

    private static JsonObject Child(JsonObject of, string name)
    {
        if (of[name] is not JsonObject child)
        {
            of[name] = child = [];
        }

        return child;
    }

    private static JsonArray List(JsonObject of, string name)
    {
        if (of[name] is not JsonArray list)
        {
            of[name] = list = [];
        }

        return list;
    }
}
