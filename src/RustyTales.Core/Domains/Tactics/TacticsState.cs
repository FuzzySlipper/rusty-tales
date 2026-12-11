using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>A body's motion in progress: it still stands at its source cell, and holds <see cref="Slots"/> in the destination until it commits.</summary>
/// <param name="Kind"><c>step</c>, <c>dodge</c> or <c>turn</c>.</param>
public sealed record BodyMotion(string Kind, int X, int Y, Facing Facing, IReadOnlyList<string> Slots, long StartMs, long EndMs);

/// <summary>One body's runtime state in an area: the part of the tactics domain that changes in play.</summary>
public sealed class TacticalBody(string id)
{
    public string Id { get; } = id;

    public int X { get; set; }

    public int Y { get; set; }

    public Facing Facing { get; set; }

    /// <summary>The slots of its cell the body takes, from the area's slot layout.</summary>
    public List<string> Slots { get; set; } = [];

    public BodyMotion? Motion { get; set; }

    /// <summary>For a body with a route: the index of the route cell it heads for next.</summary>
    public int RouteNext { get; set; }

    /// <summary>When the body waits for a cell another body holds: its place in the queue (lower goes first).</summary>
    public long? WaitOrder { get; set; }

    public BodyPose Pose => new(X, Y, Facings.Name(Facing), Slots.ToList());

    public BodyPose? Destination => Motion is BodyMotion motion ? new(motion.X, motion.Y, Facings.Name(motion.Facing), motion.Slots) : null;
}

/// <summary>The tactics domain's saved state: every area's bodies, as they stand and move.</summary>
public sealed class TacticsState
{
    /// <summary>Bodies by area qualified ID, then body ID. An area appears once its bodies have been placed.</summary>
    public SortedDictionary<string, SortedDictionary<string, TacticalBody>> Areas { get; } = new(StringComparer.Ordinal);

    /// <summary>The next waiting body's place in the queue.</summary>
    public long NextWait { get; set; }

    /// <summary>The game time the domain is working at (a command's step boundary, a clock step's start or a commit). Not saved: set before every use.</summary>
    internal long NowMs { get; set; }
}

/// <summary>
/// <c>{ "areas": { "&lt;area&gt;": { "&lt;body&gt;": { "at": [x, y], "facing", "slots": [...],
/// "route_next"?, "wait"?, "motion"?: { "kind", "to": [x, y], "facing", "slots", "start_ms", "end_ms" } } } },
/// "next_wait"? }</c>.
/// </summary>
public sealed class TacticsSection : StateSection<TacticsState>
{
    private static readonly string[] MotionKinds = ["step", "dodge", "turn"];

    public override string Id => "tactics";

    public override int Version => 1;

    public override TacticsState Create() => new();

    public override void Write(Utf8JsonWriter writer, TacticsState state)
    {
        writer.WriteStartObject("areas");
        foreach ((string area, SortedDictionary<string, TacticalBody> bodies) in state.Areas)
        {
            writer.WriteStartObject(area);
            foreach (TacticalBody body in bodies.Values)
            {
                writer.WriteStartObject(body.Id);
                WriteCell(writer, "at", body.X, body.Y);
                writer.WriteString("facing", Facings.Name(body.Facing));
                WriteSlots(writer, body.Slots);
                if (body.RouteNext != 0)
                {
                    writer.WriteNumber("route_next", body.RouteNext);
                }

                if (body.WaitOrder is long wait)
                {
                    writer.WriteNumber("wait", wait);
                }

                if (body.Motion is BodyMotion motion)
                {
                    writer.WriteStartObject("motion");
                    writer.WriteString("kind", motion.Kind);
                    WriteCell(writer, "to", motion.X, motion.Y);
                    writer.WriteString("facing", Facings.Name(motion.Facing));
                    WriteSlots(writer, motion.Slots);
                    writer.WriteNumber("start_ms", motion.StartMs);
                    writer.WriteNumber("end_ms", motion.EndMs);
                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
        if (state.NextWait != 0)
        {
            writer.WriteNumber("next_wait", state.NextWait);
        }
    }

    public override TacticsState Read(JsonElement json, StateReadContext context)
    {
        TacticsState state = new();
        if (json.TryGetProperty("next_wait", out JsonElement nextWait))
        {
            if (nextWait.TryGetInt64(out long next) && next >= 0)
            {
                state.NextWait = next;
            }
            else
            {
                context.Error("$.next_wait", "next_wait is a whole number, 0 or more.");
            }
        }

        if (!json.TryGetProperty("areas", out JsonElement areas) || areas.ValueKind != JsonValueKind.Object)
        {
            context.Error("$.areas", "areas is an object of each area's bodies.");
            return state;
        }

        foreach (JsonProperty area in areas.EnumerateObject())
        {
            string areaPath = $"$.areas.{area.Name}";
            TacticsArea? setup = TacticsArea.Find(context.Definitions, area.Name);
            if (setup is null)
            {
                context.Dropped(areaPath, $"The loaded modules declare no tactics for area '{area.Name}'; its bodies are left out.");
                continue;
            }

            SortedDictionary<string, TacticalBody> bodies = new(StringComparer.Ordinal);
            foreach (JsonProperty entry in area.Value.EnumerateObject())
            {
                string path = $"{areaPath}.{entry.Name}";
                if (setup.Placement(entry.Name) is null)
                {
                    context.Dropped(path, $"The tactics for '{area.Name}' no longer place a body '{entry.Name}'; it is left out.");
                    continue;
                }

                if (ReadBody(entry.Name, entry.Value, path, context) is TacticalBody body)
                {
                    bodies[body.Id] = body;
                }
            }

            state.Areas[area.Name] = bodies;
        }

        return state;
    }

    private static TacticalBody? ReadBody(string id, JsonElement json, string path, StateReadContext context)
    {
        TacticalBody body = new(id);
        if (!TryCell(json, "at", out int x, out int y) || !TryFacing(json, out Facing facing) || !TrySlots(json, out List<string> slots))
        {
            context.Error(path, "A body has at [x, y], a facing and its slots.");
            return null;
        }

        (body.X, body.Y, body.Facing, body.Slots) = (x, y, facing, slots);
        if (json.TryGetProperty("route_next", out JsonElement routeNext))
        {
            if (!routeNext.TryGetInt32(out int next) || next < 0)
            {
                context.Error($"{path}.route_next", "route_next is a route index, 0 or more.");
                return null;
            }

            body.RouteNext = next;
        }

        if (json.TryGetProperty("wait", out JsonElement wait))
        {
            if (!wait.TryGetInt64(out long order) || order < 0)
            {
                context.Error($"{path}.wait", "wait is a queue place, 0 or more.");
                return null;
            }

            body.WaitOrder = order;
        }

        if (json.TryGetProperty("motion", out JsonElement motion))
        {
            string? kind = motion.TryGetProperty("kind", out JsonElement kindEl) && kindEl.ValueKind == JsonValueKind.String ? kindEl.GetString() : null;
            if (kind is null || !MotionKinds.Contains(kind)
                || !TryCell(motion, "to", out int toX, out int toY)
                || !TryFacing(motion, out Facing toFacing)
                || !TrySlots(motion, out List<string> toSlots)
                || !motion.TryGetProperty("start_ms", out JsonElement startEl) || !startEl.TryGetInt64(out long start) || start < 0
                || !motion.TryGetProperty("end_ms", out JsonElement endEl) || !endEl.TryGetInt64(out long end) || end < start)
            {
                context.Error($"{path}.motion", "A motion has a kind (step, dodge or turn), to [x, y], a facing, slots, start_ms and end_ms (not before start_ms).");
                return null;
            }

            body.Motion = new BodyMotion(kind, toX, toY, toFacing, toSlots, start, end);
        }

        return body;
    }

    private static void WriteCell(Utf8JsonWriter writer, string name, int x, int y)
    {
        writer.WriteStartArray(name);
        writer.WriteNumberValue(x);
        writer.WriteNumberValue(y);
        writer.WriteEndArray();
    }

    private static void WriteSlots(Utf8JsonWriter writer, IEnumerable<string> slots)
    {
        writer.WriteStartArray("slots");
        foreach (string slot in slots)
        {
            writer.WriteStringValue(slot);
        }

        writer.WriteEndArray();
    }

    private static bool TryCell(JsonElement json, string name, out int x, out int y)
    {
        x = y = 0;
        return json.TryGetProperty(name, out JsonElement cell)
            && cell.ValueKind == JsonValueKind.Array
            && cell.GetArrayLength() == 2
            && cell[0].TryGetInt32(out x)
            && cell[1].TryGetInt32(out y);
    }

    private static bool TryFacing(JsonElement json, out Facing facing)
    {
        facing = Facing.North;
        return json.TryGetProperty("facing", out JsonElement value)
            && value.ValueKind == JsonValueKind.String
            && Facings.TryParse(value.GetString()!, out facing);
    }

    private static bool TrySlots(JsonElement json, out List<string> slots)
    {
        slots = [];
        if (!json.TryGetProperty("slots", out JsonElement value) || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
        {
            return false;
        }

        foreach (JsonElement slot in value.EnumerateArray())
        {
            if (slot.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            slots.Add(slot.GetString()!);
        }

        return true;
    }
}
