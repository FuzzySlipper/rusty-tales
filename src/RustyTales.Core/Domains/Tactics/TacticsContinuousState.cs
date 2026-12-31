using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Rules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>Live real-time &lt;-&gt; turn-based pacing state over the same <see cref="TacticsState"/>.</summary>
public sealed class TacticsPacingState
{
    public bool TurnBased { get; set; }

    /// <summary>Whether turn-based rounds are played with everyone's orders at once (<see cref="TacticsRounds"/>).</summary>
    public bool Simultaneous { get; set; }

    /// <summary>Whether the pacing was chosen or has been taken from the ruleset's combat, which says how fights begin until someone chooses.</summary>
    public bool Chosen { get; set; }

    /// <summary>Whether the party fell in the round of simultaneous turns being played: nobody acts any more, and its defeat is dealt with as the round ends.</summary>
    public bool PartyFell { get; set; }

    /// <summary>The orders given for a round of simultaneous turns, then those still to begin as it plays.</summary>
    public List<RoundOrder> Orders { get; } = [];

    /// <summary>When the round of simultaneous turns being played ends, on the simulation clock.</summary>
    public long RoundEndsMs { get; set; }

    /// <summary>Current round number (1+ when engaged in turn-based mode, 0 otherwise).</summary>
    public int Round { get; set; }

    /// <summary>Current round phase: <c>"none"</c>, <c>"action"</c> or <c>"movement"</c>; in simultaneous turns <c>"orders"</c>, <c>"landing"</c>, then <c>"movement"</c>.</summary>
    public string Phase { get; set; } = "none";

    public long RoundElapsedMs { get; set; }

    public long RoundLengthMs { get; set; }

    public long MovementLeftMs { get; set; }

    public string? CurrentActor { get; set; }

    public HashSet<string> ActedAtMoment { get; } = new(StringComparer.Ordinal);

    public HashSet<string> SkippedThisRound { get; } = new(StringComparer.Ordinal);

    public HashSet<string> WaitingThisRound { get; } = new(StringComparer.Ordinal);

    public HashSet<string> WaitedThisRound { get; } = new(StringComparer.Ordinal);

    public bool IsHolding => TurnBased && Phase != "none";

    public void ResetRoundState()
    {
        Round = 0;
        Phase = "none";
        RoundElapsedMs = 0;
        RoundLengthMs = 0;
        MovementLeftMs = 0;
        CurrentActor = null;
        Orders.Clear();
        RoundEndsMs = 0;
        PartyFell = false;
        ActedAtMoment.Clear();
        SkippedThisRound.Clear();
        WaitingThisRound.Clear();
        WaitedThisRound.Clear();
    }
}

/// <summary>
/// A defeated body lying in <paramref name="area"/> where it fell, with its members and what they carry, until it can no
/// longer be searched (<paramref name="expiresAtMs"/>) or one of them gets up. It isn't among the area's bodies meanwhile.
/// </summary>
public sealed class FallenBody(string area, TacticalBody body, string name, long expiresAtMs)
{
    public string Area { get; } = area;

    public TacticalBody Body { get; } = body;

    /// <summary>What the body was called.</summary>
    public string Name { get; } = name;

    public long ExpiresAtMs { get; } = expiresAtMs;

    public SpatialVec3 Position => Body.HasWorldPose
        ? new SpatialVec3(Body.WorldX!.Value, Body.WorldY!.Value, Body.WorldZ!.Value)
        : new SpatialVec3(Body.X + 0.5, Body.Y + 0.5, 0.0);

    /// <summary>What <paramref name="member"/> is called lying there: the body's name when no one else was in it.</summary>
    public string NameOf(Character member) => Body.Members.Count == 1 ? Name : member.Name;

    /// <summary>Whether <paramref name="member"/> has anything on them to take.</summary>
    public static bool Carries(Character member) =>
        member.Pack.Count > 0 || member.Equipment.Count > 0 || member.Balances.Values.Any(amount => amount > 0);
}

/// <summary>One deterministically spawned body record persisted for save/load &amp; respawn tracking.</summary>
public sealed record SpawnedBodyRecord(string SpawnerId, double X, double Y, double Z, double Yaw);

/// <summary>One runtime-spawned tactical body (<c>spawn_body</c>) persisted across save/load.</summary>
public sealed record DynamicBodyRecord(
    string BodyId,
    string Name,
    string Faction,
    IReadOnlyList<string> DefinitionIdsOfMembers,
    double X,
    double Y,
    double Z,
    double Yaw,
    Facing Facing,
    bool HasContinuousPos,
    string? BehaviorId = null,
    string? OnDefeatId = null,
    int? CorpseTtlMs = null,
    bool Corpse = true);

/// <summary>Script-assigned continuous movement goal (<c>set_body_goal</c>) persisted on a <see cref="TacticalBody"/>.</summary>
public sealed record ScriptBodyGoal(
    string Kind,
    SpatialVec3? Pos = null,
    double? Yaw = null,
    string? TargetBody = null,
    string? PointSet = null,
    double Distance = 0.45,
    double Right = 0.0,
    double SpeedScale = 1.0,
    bool AtFullSpeed = false,
    bool Engage = true,
    bool ClearOnArrive = false,
    IReadOnlyList<string>? IgnoreNavAreas = null);

/// <summary>Dynamic navigation area (<c>set_nav_area</c>) persisted per area in <see cref="TacticsState"/>.</summary>
public sealed record SavedNavArea(
    string Kind,
    SpatialVec3 Min,
    SpatialVec3 Max,
    uint Cost = 8,
    double Yaw = 0.0);

/// <summary>Per-area respawn generation and deterministic spawner state.</summary>
public sealed class AreaRespawnState
{
    public decimal LastVisitedDay { get; set; }

    /// <summary>The calendar millisecond the area is next due to respawn. The clock's deadline and the respawn itself both use it, so they can't disagree over a rounded day.</summary>
    public long DueGameMs(decimal respawnDays, CalendarConfig calendar) =>
        checked(calendar.DaysToGameMs(LastVisitedDay) + calendar.DaysToGameMs(respawnDays));

    public int Generation { get; set; }

    public bool Initialized { get; set; }

    public SortedDictionary<string, SpawnedBodyRecord> Spawned { get; } = new(StringComparer.Ordinal);
}

public sealed partial class TacticsState
{
    /// <summary>Live real-time / turn-based pacing state (persisted when turn-based is active).</summary>
    public TacticsPacingState Pacing { get; } = new();

    /// <summary>What lands at the moment of a round of simultaneous turns being played now; not saved, since nothing waits inside one.</summary>
    internal RoundMoment? Moment { get; set; }

    /// <summary>The defeated bodies that can still be searched, in every area.</summary>
    public List<FallenBody> Fallen { get; } = [];

    /// <summary>The defeated body <paramref name="character"/> lies in, or null.</summary>
    public FallenBody? FallenWith(string character) => Fallen.FirstOrDefault(fallen => fallen.Body.Members.ContainsValue(character));

    /// <summary>Everyone lying in a defeated body who hasn't joined the party since.</summary>
    internal IEnumerable<(FallenBody Body, Character Who)> Lying(CampaignState campaign) =>
        Fallen.SelectMany(fallen => fallen.Body.Members.Values
            .Select(campaign.Characters.AllCharacters.Find)
            .OfType<Character>()
            .Where(member => !campaign.Party.Contains(member))
            .Select(member => (fallen, member)));

    /// <summary>Per-area deterministic spawning &amp; multi-day respawn state.</summary>
    public SortedDictionary<string, AreaRespawnState> Respawn { get; } = new(StringComparer.Ordinal);

    /// <summary>Per-area runtime-spawned tactical bodies (<c>spawn_body</c>).</summary>
    public SortedDictionary<string, SortedDictionary<string, DynamicBodyRecord>> DynamicBodies { get; } = new(StringComparer.Ordinal);

    public long NextDynamicBody { get; set; } = 1;

    /// <summary>The character ID of the active pointman; null, or someone who left the party, means its first member.</summary>
    public string? ActiveLeaderId { get; set; }

    /// <summary>Ruleset-agnostic fireteam stance: <c>follow</c>, <c>hold</c>, <c>engage</c>, or <c>focus</c>.</summary>
    public string SquadStance { get; set; } = "follow";

    /// <summary>Optional tactical body ID prioritized by allies under <c>squad focus</c>.</summary>
    public string? SquadFocusTarget { get; set; }

    /// <summary>Hysteresis-damped formation heading (degrees) shared by <c>follow_party</c> followers.</summary>
    public double? FormationYaw { get; set; }

    /// <summary>Transient anchor (X, Y) where <see cref="FormationYaw"/> was last updated.</summary>
    internal (double X, double Y)? FormationAnchor { get; set; }

    /// <summary>Per-area dynamic navigation areas (<c>set_nav_area</c>) persisted across save/load.</summary>
    public SortedDictionary<string, SortedDictionary<string, SavedNavArea>> NavAreas { get; } = new(StringComparer.Ordinal);

    /// <summary>Per-area runtime named navigation point sets (<c>set_nav_points</c>) persisted across save/load.</summary>
    public SortedDictionary<string, SortedDictionary<string, List<SpatialVec3>>> NavPoints { get; } = new(StringComparer.Ordinal);

    /// <summary>Game-clock ms of the last continuous Engine crowd step for the active area (transient, not saved).</summary>
    internal long LastCrowdStepMs { get; set; } = -1;

    /// <summary>Active area ID for transient crowd stepping state (not saved).</summary>
    internal string? LastCrowdAreaId { get; set; }

    /// <summary>Monotonic revision bumped whenever <see cref="NavAreas"/> or <see cref="NavPoints"/> change (transient).</summary>
    internal long NavOverlaysRevision { get; set; }
}

public sealed partial class TacticsSection
{
    private static void WriteBodyContinuous(Utf8JsonWriter writer, TacticalBody body)
    {
        if (body.HasWorldPose)
        {
            writer.WriteStartArray("pos");
            writer.WriteNumberValue(body.WorldX!.Value);
            writer.WriteNumberValue(body.WorldY!.Value);
            writer.WriteNumberValue(body.WorldZ!.Value);
            writer.WriteEndArray();
            writer.WriteNumber("yaw", body.Yaw ?? 0.0);
            if (body.CarriedContinuation is { HasData: true, Grounded: false })
            {
                // Whoever a current took over an edge may never take a step of their own to come down by.
                writer.WriteBoolean("falling", true);
            }
        }

        if (body.Provoked)
        {
            writer.WriteBoolean("provoked", true);
            if (body.ProvokedBy is string attacker)
            {
                writer.WriteString("provoked_by", attacker);
            }
        }

        if (body.SpawnerId is string spawnerId)
        {
            writer.WriteString("spawner", spawnerId);
        }

        if (body.ScriptGoal is ScriptBodyGoal goal)
        {
            writer.WriteStartObject("script_goal");
            writer.WriteString("kind", goal.Kind);
            if (goal.Pos is SpatialVec3 gp)
            {
                writer.WriteStartArray("pos");
                writer.WriteNumberValue(gp.X);
                writer.WriteNumberValue(gp.Y);
                writer.WriteNumberValue(gp.Z);
                writer.WriteEndArray();
            }

            if (goal.Yaw is double gy) writer.WriteNumber("yaw", gy);
            if (goal.TargetBody is string tb) writer.WriteString("target_body", tb);
            if (goal.PointSet is string ps) writer.WriteString("point_set", ps);
            writer.WriteNumber("distance", goal.Distance);
            if (goal.Right != 0.0) writer.WriteNumber("right", goal.Right);
            if (goal.SpeedScale != 1.0) writer.WriteNumber("speed_scale", goal.SpeedScale);
            if (goal.AtFullSpeed) writer.WriteBoolean("at_full_speed", true);
            if (!goal.Engage) writer.WriteBoolean("engage", false);
            if (goal.ClearOnArrive) writer.WriteBoolean("clear_on_arrive", true);
            if (goal.IgnoreNavAreas is { Count: > 0 } ignored)
            {
                writer.WriteStartArray("ignore_nav_areas");
                foreach (string areaName in ignored)
                {
                    writer.WriteStringValue(areaName);
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }
    }

    private static void ReadBodyContinuous(TacticalBody body, JsonElement json)
    {
        if (json.TryGetProperty("pos", out JsonElement posEl) && posEl.ValueKind == JsonValueKind.Array && posEl.GetArrayLength() == 3)
        {
            body.WorldX = posEl[0].GetDouble();
            body.WorldY = posEl[1].GetDouble();
            body.WorldZ = posEl[2].GetDouble();
        }

        if (json.TryGetProperty("yaw", out JsonElement yawEl) && yawEl.ValueKind == JsonValueKind.Number)
        {
            body.Yaw = ContinuousAreaConfig.NormalizeYaw(yawEl.GetDouble());
        }

        if (body.WorldZ is double height && json.TryGetProperty("falling", out JsonElement falling) && falling.ValueKind == JsonValueKind.True)
        {
            // From rest, as the party falls on after a load.
            body.CarriedContinuation = new SpatialContinuation(0, 0, 0, Grounded: false, PeakY: (float)height, FallOriginY: (float)height, HasData: true);
        }

        if (json.TryGetProperty("provoked", out JsonElement provEl) && provEl.ValueKind == JsonValueKind.True)
        {
            body.Provoked = true;
            body.ProvokedBy = json.TryGetProperty("provoked_by", out JsonElement by) && by.ValueKind == JsonValueKind.String ? by.GetString() : null;
        }

        if (json.TryGetProperty("spawner", out JsonElement spEl) && spEl.ValueKind == JsonValueKind.String)
        {
            body.SpawnerId = spEl.GetString();
        }

        if (json.TryGetProperty("script_goal", out JsonElement sgEl) && sgEl.ValueKind == JsonValueKind.Object
            && sgEl.TryGetProperty("kind", out JsonElement kindEl) && kindEl.ValueKind == JsonValueKind.String)
        {
            SpatialVec3? gp = sgEl.TryGetProperty("pos", out JsonElement gpEl) && gpEl.ValueKind == JsonValueKind.Array && gpEl.GetArrayLength() == 3
                ? new SpatialVec3(gpEl[0].GetDouble(), gpEl[1].GetDouble(), gpEl[2].GetDouble())
                : null;
            double? gy = sgEl.TryGetProperty("yaw", out JsonElement gyEl) && gyEl.ValueKind == JsonValueKind.Number
                ? ContinuousAreaConfig.NormalizeYaw(gyEl.GetDouble())
                : null;
            string? tb = sgEl.TryGetProperty("target_body", out JsonElement tbEl) && tbEl.ValueKind == JsonValueKind.String ? tbEl.GetString() : null;
            string? ps = sgEl.TryGetProperty("point_set", out JsonElement psEl) && psEl.ValueKind == JsonValueKind.String ? psEl.GetString() : null;
            double dist = sgEl.TryGetProperty("distance", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.Number ? dEl.GetDouble() : 0.45;
            double right = sgEl.TryGetProperty("right", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.Number ? rEl.GetDouble() : 0.0;
            double spd = sgEl.TryGetProperty("speed_scale", out JsonElement spdEl) && spdEl.ValueKind == JsonValueKind.Number ? Math.Max(0.05, spdEl.GetDouble()) : 1.0;
            bool full = sgEl.TryGetProperty("at_full_speed", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.True;
            bool engage = !sgEl.TryGetProperty("engage", out JsonElement eEl) || eEl.ValueKind != JsonValueKind.False;
            bool clear = sgEl.TryGetProperty("clear_on_arrive", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.True;
            List<string>? ignored = null;
            if (sgEl.TryGetProperty("ignore_nav_areas", out JsonElement igEl) && igEl.ValueKind == JsonValueKind.Array)
            {
                ignored = [];
                foreach (JsonElement item in igEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    {
                        ignored.Add(item.GetString()!);
                    }
                }
            }

            body.ScriptGoal = new ScriptBodyGoal(kindEl.GetString()!, gp, gy, tb, ps, dist, right, spd, full, engage, clear, ignored);
        }
    }

    private static void WriteContinuousExtensions(Utf8JsonWriter writer, TacticsState state)
    {
        if (state.Pacing.TurnBased || state.Pacing.Chosen)
        {
            TacticsPacingState p = state.Pacing;
            writer.WriteStartObject("pacing");
            writer.WriteBoolean("turn_based", p.TurnBased);
            if (p.PartyFell) writer.WriteBoolean("party_fell", true);
            if (p.Simultaneous) writer.WriteBoolean("simultaneous", true);
            if (p.RoundEndsMs > 0) writer.WriteNumber("round_ends_ms", p.RoundEndsMs);
            if (p.Orders.Count > 0)
            {
                writer.WriteStartArray("orders");
                p.Orders.ForEach(order => WriteOrder(writer, order));
                writer.WriteEndArray();
            }

            if (p.Round > 0) writer.WriteNumber("round", p.Round);
            if (p.Phase != "none") writer.WriteString("phase", p.Phase);
            if (p.RoundElapsedMs > 0) writer.WriteNumber("round_elapsed_ms", p.RoundElapsedMs);
            if (p.RoundLengthMs > 0) writer.WriteNumber("round_length_ms", p.RoundLengthMs);
            if (p.MovementLeftMs > 0) writer.WriteNumber("movement_left_ms", p.MovementLeftMs);
            if (p.CurrentActor is string cur) writer.WriteString("current_actor", cur);
            WriteStringSet(writer, "acted", p.ActedAtMoment);
            WriteStringSet(writer, "skipped", p.SkippedThisRound);
            WriteStringSet(writer, "waiting", p.WaitingThisRound);
            WriteStringSet(writer, "waited", p.WaitedThisRound);
            writer.WriteEndObject();
        }

        if (state.Fallen.Count > 0)
        {
            writer.WriteStartArray("fallen");
            foreach (FallenBody fallen in state.Fallen)
            {
                writer.WriteStartObject();
                writer.WriteString("area", fallen.Area);
                writer.WriteString("id", fallen.Body.Id);
                writer.WriteString("name", fallen.Name);
                writer.WriteNumber("expires_at_ms", fallen.ExpiresAtMs);
                writer.WritePropertyName("body");
                WriteBody(writer, fallen.Body);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        if (state.Respawn.Count > 0)
        {
            writer.WriteStartObject("respawn");
            foreach ((string areaId, AreaRespawnState r) in state.Respawn)
            {
                writer.WriteStartObject(areaId);
                writer.WriteNumber("last_visited_day", r.LastVisitedDay);
                writer.WriteNumber("generation", r.Generation);
                writer.WriteBoolean("initialized", r.Initialized);
                if (r.Spawned.Count > 0)
                {
                    writer.WriteStartObject("spawned");
                    foreach ((string bodyId, SpawnedBodyRecord rec) in r.Spawned)
                    {
                        writer.WriteStartObject(bodyId);
                        writer.WriteString("spawner", rec.SpawnerId);
                        writer.WriteStartArray("pos");
                        writer.WriteNumberValue(rec.X);
                        writer.WriteNumberValue(rec.Y);
                        writer.WriteNumberValue(rec.Z);
                        writer.WriteEndArray();
                        writer.WriteNumber("yaw", rec.Yaw);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        if (state.DynamicBodies.Count > 0)
        {
            writer.WriteStartObject("dynamic_bodies");
            foreach ((string areaId, SortedDictionary<string, DynamicBodyRecord> areaBodies) in state.DynamicBodies)
            {
                if (areaBodies.Count == 0) continue;
                writer.WriteStartObject(areaId);
                foreach ((string bodyId, DynamicBodyRecord rec) in areaBodies)
                {
                    writer.WriteStartObject(bodyId);
                    writer.WriteString("body", rec.BodyId);
                    writer.WriteString("name", rec.Name);
                    writer.WriteString("faction", rec.Faction);
                    writer.WriteStartArray("members");
                    foreach (string m in rec.DefinitionIdsOfMembers)
                    {
                        writer.WriteStringValue(m);
                    }

                    writer.WriteEndArray();
                    writer.WriteStartArray("pos");
                    writer.WriteNumberValue(rec.X);
                    writer.WriteNumberValue(rec.Y);
                    writer.WriteNumberValue(rec.Z);
                    writer.WriteEndArray();
                    writer.WriteNumber("yaw", rec.Yaw);
                    writer.WriteString("facing", Facings.Name(rec.Facing));
                    writer.WriteBoolean("continuous", rec.HasContinuousPos);
                    if (rec.BehaviorId is not null) writer.WriteString("behavior", rec.BehaviorId);
                    if (rec.OnDefeatId is not null) writer.WriteString("on_defeat", rec.OnDefeatId);
                    if (rec.CorpseTtlMs is int ttl) writer.WriteNumber("corpse_ttl_ms", ttl);
                    if (!rec.Corpse) writer.WriteBoolean("corpse", false);
                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        if (state.NextDynamicBody != 1)
        {
            writer.WriteNumber("next_dynamic_body", state.NextDynamicBody);
        }

        if (state.ActiveLeaderId is string leader)
        {
            writer.WriteString("active_leader", leader);
        }

        if (!string.Equals(state.SquadStance, "follow", StringComparison.Ordinal))
        {
            writer.WriteString("squad_stance", state.SquadStance);
        }

        if (!string.IsNullOrWhiteSpace(state.SquadFocusTarget))
        {
            writer.WriteString("squad_focus_target", state.SquadFocusTarget);
        }

        if (state.FormationYaw is double fYaw)
        {
            writer.WriteNumber("formation_yaw", fYaw);
        }

        if (state.NavAreas.Count > 0)
        {
            writer.WriteStartObject("nav_areas");
            foreach ((string areaId, SortedDictionary<string, SavedNavArea> areas) in state.NavAreas)
            {
                if (areas.Count == 0) continue;
                writer.WriteStartObject(areaId);
                foreach ((string navId, SavedNavArea nav) in areas)
                {
                    writer.WriteStartObject(navId);
                    writer.WriteString("kind", nav.Kind);
                    writer.WriteStartArray("min");
                    writer.WriteNumberValue(nav.Min.X);
                    writer.WriteNumberValue(nav.Min.Y);
                    writer.WriteNumberValue(nav.Min.Z);
                    writer.WriteEndArray();
                    writer.WriteStartArray("max");
                    writer.WriteNumberValue(nav.Max.X);
                    writer.WriteNumberValue(nav.Max.Y);
                    writer.WriteNumberValue(nav.Max.Z);
                    writer.WriteEndArray();
                    if (nav.Kind == "dear") writer.WriteNumber("cost", nav.Cost);
                    if (nav.Kind == "solid" && nav.Yaw != 0.0) writer.WriteNumber("yaw", nav.Yaw);
                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        if (state.NavPoints.Count > 0)
        {
            writer.WriteStartObject("nav_points");
            foreach ((string areaId, SortedDictionary<string, List<SpatialVec3>> sets) in state.NavPoints)
            {
                if (sets.Count == 0) continue;
                writer.WriteStartObject(areaId);
                foreach ((string setId, List<SpatialVec3> pts) in sets)
                {
                    writer.WriteStartArray(setId);
                    foreach (SpatialVec3 pt in pts)
                    {
                        writer.WriteStartArray();
                        writer.WriteNumberValue(pt.X);
                        writer.WriteNumberValue(pt.Y);
                        writer.WriteNumberValue(pt.Z);
                        writer.WriteEndArray();
                    }

                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }
    }

    private static void ReadRespawnBeforeAreas(JsonElement json, TacticsState state)
    {
        if (!json.TryGetProperty("respawn", out JsonElement respawnEl) || respawnEl.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty areaProp in respawnEl.EnumerateObject())
        {
            if (areaProp.Value.ValueKind != JsonValueKind.Object) continue;
            AreaRespawnState r = new()
            {
                LastVisitedDay = areaProp.Value.TryGetProperty("last_visited_day", out JsonElement dEl) ? dEl.GetDecimal() : 0m,
                Generation = areaProp.Value.TryGetProperty("generation", out JsonElement gEl) ? gEl.GetInt32() : 0,
                Initialized = areaProp.Value.TryGetProperty("initialized", out JsonElement iEl) && iEl.GetBoolean(),
            };
            if (areaProp.Value.TryGetProperty("spawned", out JsonElement spEl) && spEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty sProp in spEl.EnumerateObject())
                {
                    JsonElement posEl = sProp.Value.GetProperty("pos");
                    r.Spawned[sProp.Name] = new SpawnedBodyRecord(
                        sProp.Value.GetProperty("spawner").GetString()!,
                        posEl[0].GetDouble(),
                        posEl[1].GetDouble(),
                        posEl[2].GetDouble(),
                        sProp.Value.TryGetProperty("yaw", out JsonElement yEl) ? yEl.GetDouble() : 0.0);
                }
            }

            state.Respawn[areaProp.Name] = r;
        }
    }

    private static void WriteOrder(Utf8JsonWriter writer, RoundOrder order)
    {
        writer.WriteStartObject();
        writer.WriteString("actor", order.Key);
        if (order.Action is not null) writer.WriteString("action", order.Action);
        if (order.Target is not null) writer.WriteString("target", order.Target);
        if (order.AtMs > 0) writer.WriteNumber("at_ms", order.AtMs);
        if (order.Otherwise is RoundOrder otherwise)
        {
            writer.WritePropertyName("otherwise");
            WriteOrder(writer, otherwise);
        }

        writer.WriteEndObject();
    }

    private static RoundOrder ReadOrder(JsonElement json) => new(
        json.GetProperty("actor").GetString()!,
        json.TryGetProperty("action", out JsonElement action) ? action.GetString() : null,
        json.TryGetProperty("target", out JsonElement target) ? target.GetString() : null,
        json.TryGetProperty("otherwise", out JsonElement otherwise) ? ReadOrder(otherwise) : null,
        json.TryGetProperty("at_ms", out JsonElement at) ? at.GetInt64() : 0);

    private static void ReadContinuousExtensions(JsonElement json, TacticsState state, StateReadContext context)
    {
        if (json.TryGetProperty("pacing", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.Object)
        {
            TacticsPacingState p = state.Pacing;
            p.Chosen = true;
            p.PartyFell = pEl.TryGetProperty("party_fell", out JsonElement fellEl) && fellEl.GetBoolean();
            p.TurnBased = pEl.TryGetProperty("turn_based", out JsonElement tbEl) && tbEl.GetBoolean();
            p.Simultaneous = pEl.TryGetProperty("simultaneous", out JsonElement simEl) && simEl.GetBoolean();
            p.RoundEndsMs = pEl.TryGetProperty("round_ends_ms", out JsonElement endsEl) ? endsEl.GetInt64() : 0;
            if (pEl.TryGetProperty("orders", out JsonElement ordersEl))
            {
                p.Orders.AddRange(ordersEl.EnumerateArray().Select(ReadOrder));
            }

            p.Round = pEl.TryGetProperty("round", out JsonElement rEl) ? rEl.GetInt32() : 0;
            p.Phase = pEl.TryGetProperty("phase", out JsonElement phEl) && phEl.ValueKind == JsonValueKind.String ? phEl.GetString()! : "none";
            p.RoundElapsedMs = pEl.TryGetProperty("round_elapsed_ms", out JsonElement reEl) ? reEl.GetInt64() : 0;
            p.RoundLengthMs = pEl.TryGetProperty("round_length_ms", out JsonElement rlEl) ? rlEl.GetInt64() : 0;
            p.MovementLeftMs = pEl.TryGetProperty("movement_left_ms", out JsonElement mlEl) ? mlEl.GetInt64() : 0;
            p.CurrentActor = pEl.TryGetProperty("current_actor", out JsonElement caEl) && caEl.ValueKind == JsonValueKind.String ? caEl.GetString() : null;
            ReadStringSet(pEl, "acted", p.ActedAtMoment);
            ReadStringSet(pEl, "skipped", p.SkippedThisRound);
            ReadStringSet(pEl, "waiting", p.WaitingThisRound);
            ReadStringSet(pEl, "waited", p.WaitedThisRound);
        }

        if (json.TryGetProperty("next_dynamic_body", out JsonElement ndbEl) && ndbEl.TryGetInt64(out long ndb) && ndb >= 1)
        {
            state.NextDynamicBody = ndb;
        }

        if (json.TryGetProperty("active_leader", out JsonElement alEl) && alEl.ValueKind == JsonValueKind.String)
        {
            state.ActiveLeaderId = alEl.GetString();
        }

        if (json.TryGetProperty("squad_stance", out JsonElement ssEl) && ssEl.ValueKind == JsonValueKind.String)
        {
            string stance = ssEl.GetString()!;
            if (stance is "follow" or "hold" or "engage" or "focus")
            {
                state.SquadStance = stance;
            }
        }

        if (json.TryGetProperty("squad_focus_target", out JsonElement sfEl) && sfEl.ValueKind == JsonValueKind.String)
        {
            state.SquadFocusTarget = sfEl.GetString();
        }

        if (json.TryGetProperty("formation_yaw", out JsonElement fyEl) && fyEl.ValueKind == JsonValueKind.Number)
        {
            state.FormationYaw = ContinuousAreaConfig.NormalizeYaw(fyEl.GetDouble());
        }

        if (json.TryGetProperty("nav_areas", out JsonElement naEl) && naEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty ap in naEl.EnumerateObject())
            {
                if (ap.Value.ValueKind != JsonValueKind.Object) continue;
                SortedDictionary<string, SavedNavArea> areaNavs = new(StringComparer.Ordinal);
                foreach (JsonProperty np in ap.Value.EnumerateObject())
                {
                    JsonElement entry = np.Value;
                    if (entry.ValueKind != JsonValueKind.Object
                        || !entry.TryGetProperty("kind", out JsonElement kEl) || kEl.ValueKind != JsonValueKind.String
                        || !entry.TryGetProperty("min", out JsonElement minEl) || minEl.ValueKind != JsonValueKind.Array || minEl.GetArrayLength() != 3
                        || !entry.TryGetProperty("max", out JsonElement maxEl) || maxEl.ValueKind != JsonValueKind.Array || maxEl.GetArrayLength() != 3)
                    {
                        continue;
                    }

                    uint cost = entry.TryGetProperty("cost", out JsonElement cEl) && cEl.TryGetUInt32(out uint c) ? Math.Max(1u, c) : 8u;
                    double yaw = entry.TryGetProperty("yaw", out JsonElement yEl) && yEl.ValueKind == JsonValueKind.Number ? yEl.GetDouble() : 0.0;
                    areaNavs[np.Name] = new SavedNavArea(
                        kEl.GetString()!,
                        new SpatialVec3(minEl[0].GetDouble(), minEl[1].GetDouble(), minEl[2].GetDouble()),
                        new SpatialVec3(maxEl[0].GetDouble(), maxEl[1].GetDouble(), maxEl[2].GetDouble()),
                        cost,
                        yaw);
                }

                if (areaNavs.Count > 0)
                {
                    state.NavAreas[ap.Name] = areaNavs;
                }
            }
        }

        if (json.TryGetProperty("nav_points", out JsonElement npEl) && npEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty ap in npEl.EnumerateObject())
            {
                if (ap.Value.ValueKind != JsonValueKind.Object) continue;
                SortedDictionary<string, List<SpatialVec3>> areaSets = new(StringComparer.Ordinal);
                foreach (JsonProperty sp in ap.Value.EnumerateObject())
                {
                    if (sp.Value.ValueKind != JsonValueKind.Array) continue;
                    List<SpatialVec3> pts = [];
                    foreach (JsonElement pt in sp.Value.EnumerateArray())
                    {
                        if (pt.ValueKind == JsonValueKind.Array && pt.GetArrayLength() >= 2)
                        {
                            pts.Add(new SpatialVec3(
                                pt[0].GetDouble(),
                                pt[1].GetDouble(),
                                pt.GetArrayLength() >= 3 ? pt[2].GetDouble() : 0.0));
                        }
                    }

                    areaSets[sp.Name] = pts;
                }

                if (areaSets.Count > 0)
                {
                    state.NavPoints[ap.Name] = areaSets;
                }
            }
        }

        if (json.TryGetProperty("dynamic_bodies", out JsonElement dbEl) && dbEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty ap in dbEl.EnumerateObject())
            {
                if (ap.Value.ValueKind != JsonValueKind.Object) continue;
                SortedDictionary<string, DynamicBodyRecord> areaBodies = new(StringComparer.Ordinal);
                foreach (JsonProperty bp in ap.Value.EnumerateObject())
                {
                    JsonElement entry = bp.Value;
                    if (entry.ValueKind != JsonValueKind.Object) continue;
                    string? bodyDefId = entry.TryGetProperty("body", out JsonElement bdEl) && bdEl.ValueKind == JsonValueKind.String ? bdEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(bodyDefId)) continue;
                    string name = entry.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString()! : bp.Name;
                    string faction = entry.TryGetProperty("faction", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.String ? fEl.GetString()! : "enemy";
                    List<string> members = [];
                    if (entry.TryGetProperty("members", out JsonElement mArr) && mArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement m in mArr.EnumerateArray())
                        {
                            if (m.ValueKind == JsonValueKind.String) members.Add(m.GetString()!);
                        }
                    }

                    double x = 0, y = 0, z = 0;
                    if (entry.TryGetProperty("pos", out JsonElement pArr) && pArr.ValueKind == JsonValueKind.Array && pArr.GetArrayLength() == 3)
                    {
                        x = pArr[0].GetDouble();
                        y = pArr[1].GetDouble();
                        z = pArr[2].GetDouble();
                    }

                    double yaw = entry.TryGetProperty("yaw", out JsonElement yEl) && yEl.ValueKind == JsonValueKind.Number ? yEl.GetDouble() : 0.0;
                    Facing facing = entry.TryGetProperty("facing", out JsonElement fcEl) && fcEl.ValueKind == JsonValueKind.String && Facings.TryParse(fcEl.GetString()!, out Facing parsedF)
                        ? parsedF
                        : ContinuousAreaConfig.NearestFacing(yaw);
                    bool cont = entry.TryGetProperty("continuous", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.True;
                    string? behavior = entry.TryGetProperty("behavior", out JsonElement bhEl) && bhEl.ValueKind == JsonValueKind.String ? bhEl.GetString() : null;
                    string? onDefeat = entry.TryGetProperty("on_defeat", out JsonElement odEl) && odEl.ValueKind == JsonValueKind.String ? odEl.GetString() : null;
                    int? corpseTtl = entry.TryGetProperty("corpse_ttl_ms", out JsonElement ctEl) && ctEl.ValueKind == JsonValueKind.Number ? ctEl.GetInt32() : null;
                    bool corpse = !entry.TryGetProperty("corpse", out JsonElement cpEl) || cpEl.ValueKind != JsonValueKind.False;
                    areaBodies[bp.Name] = new DynamicBodyRecord(bodyDefId, name, faction, members, x, y, z, yaw, facing, cont, behavior, onDefeat, corpseTtl, corpse);
                }

                if (areaBodies.Count > 0)
                {
                    state.DynamicBodies[ap.Name] = areaBodies;
                }
            }
        }
    }

    private static void WriteStringSet(Utf8JsonWriter writer, string name, HashSet<string> set)
    {
        if (set.Count == 0) return;
        writer.WriteStartArray(name);
        foreach (string item in set.Order(StringComparer.Ordinal))
        {
            writer.WriteStringValue(item);
        }

        writer.WriteEndArray();
    }

    private static void ReadStringSet(JsonElement obj, string name, HashSet<string> target)
    {
        if (!obj.TryGetProperty(name, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array) return;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String) target.Add(item.GetString()!);
        }
    }
}
