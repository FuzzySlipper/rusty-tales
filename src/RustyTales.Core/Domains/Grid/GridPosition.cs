using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// Where the party stands in the grid world: its area, cell and facing. The
/// campaign places it when it starts (<see cref="GridExploration.PlaceAt"/>).
/// </summary>
public sealed class GridPosition
{
    public Definition? Area { get; set; }

    public int X { get; set; }

    public int Y { get; set; }

    public Facing Facing { get; set; }

    /// <summary>Optional overhead mount or vehicle the party is currently aboard (null when on foot).</summary>
    public Definition? Transport { get; set; }

    /// <summary>The spatial world's pose of the party: its area as the space, its cell, and its facing as yaw.</summary>
    public WorldPose Pose => new(GridWorld.Point(Area!, X, Y), (int)Facing * 90);
}

/// <summary>
/// The grid world's save section: the party's area, cell and facing. A save
/// whose area is gone, whose cell is off the map or whose facing is not one of
/// the four is refused, since play cannot go on without a place to stand.
/// </summary>
public sealed class PositionSection : StateSection<GridPosition>
{
    private static readonly string[] Fields = ["area", "x", "y", "facing", "transport"];

    public override string Id => "position";

    public override int Version => 1;

    public override GridPosition Create() => new();

    public override void Write(Utf8JsonWriter writer, GridPosition state)
    {
        writer.WriteString("area", state.Area!.QualifiedId);
        writer.WriteNumber("x", state.X);
        writer.WriteNumber("y", state.Y);
        writer.WriteString("facing", Facings.Name(state.Facing));
        if (state.Transport is Definition transport)
        {
            writer.WriteString("transport", transport.QualifiedId);
        }
    }

    public override GridPosition Read(JsonElement json, StateReadContext context)
    {
        GridPosition position = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Error("$", "The position state must be an object { \"area\", \"x\", \"y\", \"facing\" }.");
            return position;
        }

        foreach (JsonProperty property in json.EnumerateObject().Where(property => !Fields.Contains(property.Name)))
        {
            context.Error($"$.{property.Name}", $"'{property.Name}' is not a position field. Fields: {string.Join(", ", Fields)}.");
        }

        RuleSet rules = CampaignContext.RulesOf(context.Definitions);
        if (!json.TryGetProperty("area", out JsonElement area) || area.ValueKind != JsonValueKind.String)
        {
            context.Error("$.area", "area must be the ID of the area the party stands in.");
        }
        else if (rules.Find(DefinitionTypes.Area, area.GetString()!, out string? problem) is not Definition found)
        {
            context.Error("$.area", problem!);
        }
        else
        {
            position.Area = found;
        }

        int? x = Cell(json, "x", context);
        int? y = Cell(json, "y", context);
        if (!json.TryGetProperty("facing", out JsonElement facing) || facing.ValueKind != JsonValueKind.String || !Facings.TryParse(facing.GetString()!, out Facing parsed))
        {
            context.Error("$.facing", $"facing must be one of {string.Join(", ", Facings.Names)}.");
        }
        else
        {
            position.Facing = parsed;
        }

        if (position.Area is not Definition placed || x is not int cellX || y is not int cellY)
        {
            return position;
        }

        if (cellX < 0)
        {
            context.Error("$.x", $"[{cellX}, {cellY}] is outside {placed.QualifiedId}: x must be 0 or more.");
        }
        else if (cellY < 0)
        {
            context.Error("$.y", $"[{cellX}, {cellY}] is outside {placed.QualifiedId}: y must be 0 or more.");
        }

        position.X = cellX;
        position.Y = cellY;
        if (json.TryGetProperty("transport", out JsonElement transportEl) && transportEl.ValueKind != JsonValueKind.Null)
        {
            if (transportEl.ValueKind != JsonValueKind.String)
            {
                context.Error("$.transport", "transport must be the ID of a loaded transport definition.");
            }
            else if (rules.Find(DefinitionTypes.Transport, transportEl.GetString()!, out string? problem) is not Definition transportDef)
            {
                context.Error("$.transport", problem!);
            }
            else
            {
                position.Transport = transportDef;
            }
        }

        return position;
    }

    private static int? Cell(JsonElement json, string name, StateReadContext context)
    {
        if (json.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int cell))
        {
            return cell;
        }

        context.Error($"$.{name}", $"{name} must be a whole number: the party's cell on the area's map.");
        return null;
    }
}
