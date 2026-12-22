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

    /// <summary>Current round number (1+ when engaged in turn-based mode, 0 otherwise).</summary>
    public int Round { get; set; }

    /// <summary>Current round phase: <c>"none"</c>, <c>"action"</c>, or <c>"movement"</c>.</summary>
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
        ActedAtMoment.Clear();
        SkippedThisRound.Clear();
        WaitingThisRound.Clear();
        WaitedThisRound.Clear();
    }
}

/// <summary>One searchable defeated-body corpse resting in the world until looted or expired.</summary>
public sealed class TacticalCorpse
{
    public required string Id { get; init; }

    public required string Area { get; init; }

    public required string SourceBodyId { get; init; }

    public required string Name { get; init; }

    public double X { get; init; }

    public double Y { get; init; }

    public double Z { get; init; }

    public long ExpiresAtMs { get; init; }

    public SortedDictionary<string, decimal> Currency { get; } = new(StringComparer.Ordinal);

    public List<ItemCopy> Items { get; } = [];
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

    /// <summary>Searchable corpses resting in tactical areas until looted or expired.</summary>
    public List<TacticalCorpse> Corpses { get; } = [];

    public long NextCorpse { get; set; } = 1;

    /// <summary>Per-area deterministic spawning &amp; multi-day respawn state.</summary>
    public SortedDictionary<string, AreaRespawnState> Respawn { get; } = new(StringComparer.Ordinal);

    /// <summary>Per-area provoked faction pairs ("attackerFaction->victimFaction").</summary>
    public SortedDictionary<string, SortedSet<string>> ProvokedFactions { get; } = new(StringComparer.Ordinal);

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
        }

        if (body.Provoked)
        {
            writer.WriteBoolean("provoked", true);
        }

        if (body.SpawnerId is string spawnerId)
        {
            writer.WriteString("spawner", spawnerId);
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

        if (json.TryGetProperty("provoked", out JsonElement provEl) && provEl.ValueKind == JsonValueKind.True)
        {
            body.Provoked = true;
        }

        if (json.TryGetProperty("spawner", out JsonElement spEl) && spEl.ValueKind == JsonValueKind.String)
        {
            body.SpawnerId = spEl.GetString();
        }
    }

    private static void WriteContinuousExtensions(Utf8JsonWriter writer, TacticsState state)
    {
        if (state.Pacing.TurnBased)
        {
            TacticsPacingState p = state.Pacing;
            writer.WriteStartObject("pacing");
            writer.WriteBoolean("turn_based", true);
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

        if (state.Corpses.Count > 0)
        {
            writer.WriteStartArray("corpses");
            foreach (TacticalCorpse c in state.Corpses)
            {
                writer.WriteStartObject();
                writer.WriteString("id", c.Id);
                writer.WriteString("area", c.Area);
                writer.WriteString("source_body", c.SourceBodyId);
                writer.WriteString("name", c.Name);
                writer.WriteStartArray("pos");
                writer.WriteNumberValue(c.X);
                writer.WriteNumberValue(c.Y);
                writer.WriteNumberValue(c.Z);
                writer.WriteEndArray();
                writer.WriteNumber("expires_at_ms", c.ExpiresAtMs);
                if (c.Currency.Count > 0)
                {
                    writer.WriteStartObject("currency");
                    foreach ((string coin, decimal amt) in c.Currency)
                    {
                        writer.WriteNumber(coin, amt);
                    }

                    writer.WriteEndObject();
                }

                if (c.Items.Count > 0)
                {
                    writer.WriteStartArray("items");
                    foreach (ItemCopy item in c.Items)
                    {
                        CharacterFile.WriteItemCopy(writer, item);
                    }

                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        if (state.NextCorpse != 1)
        {
            writer.WriteNumber("next_corpse", state.NextCorpse);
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

        if (state.ProvokedFactions.Count > 0)
        {
            writer.WriteStartObject("provoked_factions");
            foreach ((string areaId, SortedSet<string> pairs) in state.ProvokedFactions)
            {
                if (pairs.Count == 0) continue;
                writer.WriteStartArray(areaId);
                foreach (string pair in pairs)
                {
                    writer.WriteStringValue(pair);
                }

                writer.WriteEndArray();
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

    private static void ReadContinuousExtensions(JsonElement json, TacticsState state, StateReadContext context)
    {
        if (json.TryGetProperty("pacing", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.Object)
        {
            TacticsPacingState p = state.Pacing;
            p.TurnBased = pEl.TryGetProperty("turn_based", out JsonElement tbEl) && tbEl.GetBoolean();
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

        if (json.TryGetProperty("next_corpse", out JsonElement ncEl) && ncEl.TryGetInt64(out long nc) && nc >= 1)
        {
            state.NextCorpse = nc;
        }

        if (json.TryGetProperty("corpses", out JsonElement corpsesEl) && corpsesEl.ValueKind == JsonValueKind.Array)
        {
            RuleSet rules = CampaignContext.RulesOf(context.Definitions);
            int cIdx = 0;
            foreach (JsonElement cEl in corpsesEl.EnumerateArray())
            {
                string cPath = $"$.corpses[{cIdx}]";
                cIdx++;
                JsonElement posEl = cEl.GetProperty("pos");
                TacticalCorpse corpse = new()
                {
                    Id = cEl.GetProperty("id").GetString()!,
                    Area = cEl.GetProperty("area").GetString()!,
                    SourceBodyId = cEl.GetProperty("source_body").GetString()!,
                    Name = cEl.GetProperty("name").GetString()!,
                    X = posEl[0].GetDouble(),
                    Y = posEl[1].GetDouble(),
                    Z = posEl[2].GetDouble(),
                    ExpiresAtMs = cEl.GetProperty("expires_at_ms").GetInt64(),
                };
                if (cEl.TryGetProperty("currency", out JsonElement curEl) && curEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty cp in curEl.EnumerateObject())
                    {
                        corpse.Currency[cp.Name] = cp.Value.GetDecimal();
                    }
                }

                if (cEl.TryGetProperty("items", out JsonElement itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
                {
                    int iIdx = 0;
                    foreach (JsonElement item in itemsEl.EnumerateArray())
                    {
                        if (CharacterFile.ReadItemCopy(item, $"{cPath}.items[{iIdx}]", rules, context.Dropped, context.Dropped) is ItemCopy copy)
                        {
                            corpse.Items.Add(copy);
                        }

                        iIdx++;
                    }
                }

                state.Corpses.Add(corpse);
            }
        }

        if (json.TryGetProperty("provoked_factions", out JsonElement pfEl) && pfEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty ap in pfEl.EnumerateObject())
            {
                SortedSet<string> set = new(StringComparer.Ordinal);
                if (ap.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in ap.Value.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String) set.Add(item.GetString()!);
                    }
                }

                if (set.Count > 0)
                {
                    state.ProvokedFactions[ap.Name] = set;
                }
            }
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
