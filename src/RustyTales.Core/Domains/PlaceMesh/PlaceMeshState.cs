using System.Text.Json;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>Mutable runtime state for one movable door in a <c>place_mesh</c> area.</summary>
public sealed class PlaceDoorState
{
    public bool TargetOpen { get; set; }

    /// <summary>Normalized open progress: 0 = closed, 1 = open.</summary>
    public double Progress { get; set; }

    /// <summary>Optional game-clock timestamp in ms when an open door should automatically begin closing.</summary>
    public long? AutoCloseAtMs { get; set; }

    /// <summary>The next simulation-clock instant that advances an in-flight slide.</summary>
    public long? NextMotionAtMs { get; set; }

    /// <summary>Transient per-step progress delta (<c>progressAfter - progressBefore</c>) for Engine <c>CharacterMeshInstance</c> velocity.</summary>
    internal double LastStepProgressDelta { get; set; }

    /// <summary>Transient step duration in seconds matching <see cref="LastStepProgressDelta"/>.</summary>
    internal double LastStepSeconds { get; set; }

    /// <summary>When the transient collision velocity from the final slide step clears.</summary>
    internal long? NextVisualClearAtMs { get; set; }
}

/// <summary>Mutable runtime overrides for one event-addressable switchable face group.</summary>
public sealed class PlaceSwitchState
{
    public bool? Hidden { get; set; }

    public bool? Ethereal { get; set; }

    public string? Material { get; set; }

    public bool IsDefault => Hidden is null && Ethereal is null && Material is null;
}

/// <summary>Mutable runtime state for one <c>place_mesh</c> area.</summary>
public sealed class PlaceMeshAreaState
{
    public Dictionary<string, PlaceDoorState> Doors { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, PlaceSwitchState> Switches { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, bool> Lights { get; } = new(StringComparer.Ordinal);

    public HashSet<string> FiredTriggers { get; } = new(StringComparer.Ordinal);

    /// <summary>Accumulated elapsed ms spent inside periodic <c>on_stay</c> triggers (persisted).</summary>
    public Dictionary<string, long> TriggerStayElapsedMs { get; } = new(StringComparer.Ordinal);

    /// <summary>Transient set of trigger IDs currently containing the party (edge detection).</summary>
    internal HashSet<string> InsideTriggers { get; } = new(StringComparer.Ordinal);

    /// <summary>Transient sets of door/switch IDs needing Engine collision residency upsert/removal.</summary>
    internal HashSet<string> DirtyCollisionDoors { get; } = new(StringComparer.Ordinal);

    internal HashSet<string> DirtyCollisionSwitches { get; } = new(StringComparer.Ordinal);

    public long CollisionRevision { get; internal set; }

    public long VisualRevision { get; internal set; }

    public bool HasSavedData =>
        Doors.Count > 0 || Switches.Count > 0 || Lights.Count > 0 || FiredTriggers.Count > 0 || TriggerStayElapsedMs.Count > 0;
}

/// <summary>Campaign-wide durable state for all <c>place_mesh</c> areas (persisted in <c>sections.place_mesh</c>).</summary>
public sealed class PlaceMeshState
{
    public Dictionary<string, PlaceMeshAreaState> Areas { get; } = new(StringComparer.Ordinal);

    public PlaceMeshAreaState? FindArea(string areaId) =>
        Areas.TryGetValue(areaId, out PlaceMeshAreaState? state) ? state : null;

    public PlaceMeshAreaState Area(string areaId)
    {
        if (!Areas.TryGetValue(areaId, out PlaceMeshAreaState? state))
        {
            state = new PlaceMeshAreaState();
            Areas[areaId] = state;
        }

        return state;
    }

    public bool HasAnySavedData => Areas.Values.Any(a => a.HasSavedData);
}

/// <summary>Save section <c>place_mesh</c> (v1); omitted when empty so grid-only saves remain unchanged.</summary>
internal sealed class PlaceMeshSection : StateSection<PlaceMeshState>
{
    public override string Id => "place_mesh";

    public override int Version => 1;

    public override PlaceMeshState Create() => new();

    public override void Write(Utf8JsonWriter writer, PlaceMeshState state)
    {
        if (!state.HasAnySavedData)
        {
            return;
        }

        foreach ((string areaId, PlaceMeshAreaState area) in state.Areas.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (!area.HasSavedData)
            {
                continue;
            }

            writer.WritePropertyName(areaId);
            writer.WriteStartObject();

            if (area.Doors.Count > 0)
            {
                writer.WritePropertyName("doors");
                writer.WriteStartObject();
                foreach ((string id, PlaceDoorState door) in area.Doors.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(id);
                    writer.WriteStartObject();
                    writer.WriteBoolean("target_open", door.TargetOpen);
                    writer.WriteNumber("progress", door.Progress);
                    if (door.AutoCloseAtMs is long ac)
                    {
                        writer.WriteNumber("auto_close_at_ms", ac);
                    }

                    if (door.NextMotionAtMs is long motion)
                    {
                        writer.WriteNumber("next_motion_at_ms", motion);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            if (area.Switches.Count > 0)
            {
                writer.WritePropertyName("switches");
                writer.WriteStartObject();
                foreach ((string id, PlaceSwitchState sw) in area.Switches.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    if (sw.IsDefault)
                    {
                        continue;
                    }

                    writer.WritePropertyName(id);
                    writer.WriteStartObject();
                    if (sw.Hidden is bool h) writer.WriteBoolean("hidden", h);
                    if (sw.Ethereal is bool e) writer.WriteBoolean("ethereal", e);
                    if (sw.Material is string m) writer.WriteString("material", m);
                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            if (area.Lights.Count > 0)
            {
                writer.WritePropertyName("lights");
                writer.WriteStartObject();
                foreach ((string id, bool on) in area.Lights.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    writer.WriteBoolean(id, on);
                }

                writer.WriteEndObject();
            }

            if (area.FiredTriggers.Count > 0)
            {
                writer.WritePropertyName("fired_triggers");
                writer.WriteStartArray();
                foreach (string id in area.FiredTriggers.Order(StringComparer.Ordinal))
                {
                    writer.WriteStringValue(id);
                }

                writer.WriteEndArray();
            }

            if (area.TriggerStayElapsedMs.Count > 0)
            {
                writer.WritePropertyName("trigger_stay_ms");
                writer.WriteStartObject();
                foreach ((string id, long ms) in area.TriggerStayElapsedMs.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    if (ms > 0)
                    {
                        writer.WriteNumber(id, ms);
                    }
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }
    }

    public override PlaceMeshState Read(JsonElement json, StateReadContext context)
    {
        PlaceMeshState state = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Error("$", "The place_mesh section must be an object keyed by area ID.");
            return state;
        }

        foreach (JsonProperty areaProp in json.EnumerateObject())
        {
            if (areaProp.Value.ValueKind != JsonValueKind.Object)
            {
                context.Error($"$.{areaProp.Name}", "Area entry in place_mesh must be an object.");
                continue;
            }

            PlaceMeshAreaState area = state.Area(areaProp.Name);
            if (areaProp.Value.TryGetProperty("doors", out JsonElement doorsEl) && doorsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty dp in doorsEl.EnumerateObject())
                {
                    PlaceDoorState ds = new()
                    {
                        TargetOpen = dp.Value.TryGetProperty("target_open", out JsonElement toEl) && toEl.GetBoolean(),
                        Progress = dp.Value.TryGetProperty("progress", out JsonElement prEl) ? Math.Clamp(prEl.GetDouble(), 0.0, 1.0) : 0.0,
                        AutoCloseAtMs = dp.Value.TryGetProperty("auto_close_at_ms", out JsonElement acEl) ? acEl.GetInt64() : null,
                        NextMotionAtMs = dp.Value.TryGetProperty("next_motion_at_ms", out JsonElement motionEl) ? motionEl.GetInt64() : null,
                    };
                    area.Doors[dp.Name] = ds;
                }
            }

            if (areaProp.Value.TryGetProperty("switches", out JsonElement swEl) && swEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty sp in swEl.EnumerateObject())
                {
                    PlaceSwitchState ss = new()
                    {
                        Hidden = sp.Value.TryGetProperty("hidden", out JsonElement hEl) ? hEl.GetBoolean() : null,
                        Ethereal = sp.Value.TryGetProperty("ethereal", out JsonElement eEl) ? eEl.GetBoolean() : null,
                        Material = sp.Value.TryGetProperty("material", out JsonElement mEl) ? mEl.GetString() : null,
                    };
                    if (!ss.IsDefault)
                    {
                        area.Switches[sp.Name] = ss;
                    }
                }
            }

            if (areaProp.Value.TryGetProperty("lights", out JsonElement lightsEl) && lightsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty lp in lightsEl.EnumerateObject())
                {
                    area.Lights[lp.Name] = lp.Value.GetBoolean();
                }
            }

            if (areaProp.Value.TryGetProperty("fired_triggers", out JsonElement ftEl) && ftEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in ftEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        area.FiredTriggers.Add(item.GetString()!);
                    }
                }
            }

            if (areaProp.Value.TryGetProperty("trigger_stay_ms", out JsonElement stayEl) && stayEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty sp in stayEl.EnumerateObject())
                {
                    if (sp.Value.ValueKind == JsonValueKind.Number && sp.Value.TryGetInt64(out long ms) && ms > 0)
                    {
                        area.TriggerStayElapsedMs[sp.Name] = ms;
                    }
                }
            }
        }

        return state;
    }
}
