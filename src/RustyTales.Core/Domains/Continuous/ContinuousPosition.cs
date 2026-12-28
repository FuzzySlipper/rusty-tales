using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// The party's continuous 3D pose and runtime motion state when standing in a continuous area.
/// Persisted by <see cref="ContinuousPositionSection"/> (excluding transient solver continuation).
/// </summary>
public sealed class ContinuousPoseState
{
    public bool Active { get; set; }

    public Definition? Area { get; set; }

    public double X { get; set; }

    public double Y { get; set; }

    public double Z { get; set; }

    public double Yaw { get; set; }

    public double Pitch { get; set; }

    public bool Flying { get; set; }

    public string? SurfaceId { get; set; }

    /// <summary>Accumulated elapsed ms spent on periodic <c>on_stay</c> surfaces, keyed by surface ID (persisted).</summary>
    public Dictionary<string, long> SurfaceStayElapsedMs { get; } = new(StringComparer.Ordinal);

    /// <summary>Persisted fractional post-collision horizontal travel progress toward the next continuous travel step.</summary>
    public double StepDistanceProgress { get; set; }

    /// <summary>Transient runtime solver continuation carried across fixed steps (not saved).</summary>
    public SpatialContinuation Continuation { get; set; }

    /// <summary>Transient leap multiplier applied on the next character step (not saved).</summary>
    public double? PendingLeapScale { get; set; }

    /// <summary>Whether the current airborne arc was started by an explicit leap (exempt from fall events).</summary>
    public bool Leaping { get; set; }

    /// <summary>Monotonic solver sequence counter for this session.</summary>
    public ulong Sequence { get; set; }

    /// <summary>How many steps have been admitted since entering/teleporting into this area.</summary>
    public int StepsAdmitted { get; set; }

    /// <summary>Last landing fall height recorded above safe_height.</summary>
    public double LastFallHeight { get; set; }

    /// <summary>Optional runtime movement mode override ("free" or "step"; null uses area/campaign default).</summary>
    public string? MovementMode { get; set; }

    /// <summary>
    /// Whether a fresh spawn or freshly reloaded pose rests at ground level before the first
    /// solver step has been admitted (<see cref="StepsAdmitted"/> == 0).
    /// </summary>
    public bool InitialGrounded { get; set; }

    public bool Grounded => StepsAdmitted > 0 ? Continuation.Grounded : InitialGrounded;

    public WorldPose Pose => new(new WorldPoint(Area?.QualifiedId ?? string.Empty, X, Y, Z), Yaw, Pitch);

    public void Place(Definition area, WorldPose pose, bool? groundedAtSpawn = null)
    {
        Active = true;
        Area = area;
        X = pose.Point.X;
        Y = pose.Point.Y;
        Z = pose.Point.Z;
        Yaw = ContinuousAreaConfig.NormalizeYaw(pose.Yaw);
        Pitch = pose.Pitch;
        Flying = false;
        SurfaceId = null;
        SurfaceStayElapsedMs.Clear();
        StepDistanceProgress = 0.0;
        Continuation = default;
        PendingLeapScale = null;
        Leaping = false;
        StepsAdmitted = 0;
        LastFallHeight = 0;
        double floorZ = ContinuousAreaConfig.Read(area).Geometry?.FloorZ ?? 0.0;
        InitialGrounded = groundedAtSpawn ?? (pose.Point.Z <= floorZ + 0.08);
    }

    public void Deactivate()
    {
        Active = false;
        Area = null;
        Flying = false;
        SurfaceId = null;
        SurfaceStayElapsedMs.Clear();
        StepDistanceProgress = 0.0;
        Continuation = default;
        PendingLeapScale = null;
        Leaping = false;
        InitialGrounded = false;
        StepsAdmitted = 0;
    }
}

/// <summary>
/// Save section <c>continuous_position</c>: persists <c>(area, x, y, z, yaw, pitch, flying?, surface?)</c>
/// whenever the party stands in a continuous 3D area. Left empty on grid/tilemap campaigns so their save
/// files stay unchanged.
/// </summary>
public sealed class ContinuousPositionSection : StateSection<ContinuousPoseState>
{
    private static readonly string[] Fields = ["area", "x", "y", "z", "yaw", "pitch", "flying", "surface", "surface_stay_ms", "step_progress"];

    public override string Id => "continuous_position";

    public override int Version => 1;

    public override ContinuousPoseState Create() => new();

    public override void Write(Utf8JsonWriter writer, ContinuousPoseState state)
    {
        if (!state.Active || state.Area is null)
        {
            return;
        }

        writer.WriteString("area", state.Area.QualifiedId);
        writer.WriteNumber("x", state.X);
        writer.WriteNumber("y", state.Y);
        writer.WriteNumber("z", state.Z);
        writer.WriteNumber("yaw", state.Yaw);
        writer.WriteNumber("pitch", state.Pitch);
        if (state.Flying)
        {
            writer.WriteBoolean("flying", true);
        }

        if (!string.IsNullOrEmpty(state.SurfaceId))
        {
            writer.WriteString("surface", state.SurfaceId);
        }

        if (state.SurfaceStayElapsedMs.Count > 0)
        {
            writer.WriteStartObject("surface_stay_ms");
            foreach ((string surfId, long elapsed) in state.SurfaceStayElapsedMs.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (elapsed > 0)
                {
                    writer.WriteNumber(surfId, elapsed);
                }
            }

            writer.WriteEndObject();
        }

        if (state.StepDistanceProgress > 0.0 && double.IsFinite(state.StepDistanceProgress))
        {
            writer.WriteNumber("step_progress", state.StepDistanceProgress);
        }
    }

    public override ContinuousPoseState Read(JsonElement json, StateReadContext context)
    {
        ContinuousPoseState state = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Error("$", "continuous_position must be a JSON object.");
            return state;
        }

        if (!json.EnumerateObject().Any())
        {
            return state;
        }

        foreach (JsonProperty property in json.EnumerateObject().Where(p => !Fields.Contains(p.Name)))
        {
            context.Error($"$.{property.Name}", $"'{property.Name}' is not a continuous_position field. Fields: {string.Join(", ", Fields)}.");
        }

        RuleSet rules = CampaignContext.RulesOf(context.Definitions);
        if (!json.TryGetProperty("area", out JsonElement areaEl) || areaEl.ValueKind != JsonValueKind.String)
        {
            context.Error("$.area", "area must be the qualified ID of the continuous area.");
            return state;
        }

        if (rules.Find(DefinitionTypes.Area, areaEl.GetString()!, out string? problem) is not Definition area)
        {
            context.Error("$.area", problem!);
            return state;
        }

        double? x = ReadNumber(json, "x", context);
        double? y = ReadNumber(json, "y", context);
        double? z = ReadNumber(json, "z", context);
        double? yaw = ReadNumber(json, "yaw", context);
        double? pitch = ReadNumber(json, "pitch", context);
        if (x is null || y is null || z is null || yaw is null || pitch is null)
        {
            return state;
        }

        state.Active = true;
        state.Area = area;
        state.X = x.Value;
        state.Y = y.Value;
        state.Z = z.Value;
        state.Yaw = ContinuousAreaConfig.NormalizeYaw(yaw.Value);
        state.Pitch = pitch.Value;
        state.Flying = json.TryGetProperty("flying", out JsonElement flyEl) && flyEl.ValueKind == JsonValueKind.True;
        double loadedFloorZ = ContinuousAreaConfig.Read(area).Geometry?.FloorZ ?? 0.0;
        state.InitialGrounded = !state.Flying && state.Z <= loadedFloorZ + 0.08;
        state.SurfaceId = json.TryGetProperty("surface", out JsonElement surfEl) && surfEl.ValueKind == JsonValueKind.String
            ? surfEl.GetString()
            : null;
        if (json.TryGetProperty("surface_stay_ms", out JsonElement stayObj) && stayObj.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in stayObj.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt64(out long ms) && ms > 0)
                {
                    state.SurfaceStayElapsedMs[prop.Name] = ms;
                }
            }
        }

        if (json.TryGetProperty("step_progress", out JsonElement stepProgEl))
        {
            if (stepProgEl.ValueKind == JsonValueKind.Number && stepProgEl.TryGetDouble(out double sp) && double.IsFinite(sp) && sp >= 0.0)
            {
                state.StepDistanceProgress = sp;
            }
            else
            {
                context.Error("$.step_progress", "step_progress must be a non-negative finite number.");
            }
        }

        return state;
    }

    private static double? ReadNumber(JsonElement json, string name, StateReadContext context)
    {
        if (json.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double d) && double.IsFinite(d))
        {
            return d;
        }

        context.Error($"$.{name}", $"{name} must be a finite number.");
        return null;
    }
}
