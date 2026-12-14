using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// An area's NPC actors: where each stands, how it wanders, patrols, chases
/// or keeps its schedule, talking to it, its <c>on_contact</c> event and the
/// <c>move_actor</c> event kind. Its section saves the places actors have
/// moved to. Without it a module set declares no area actors.
/// </summary>
public sealed class ActorsDomain : ITalesDomain
{
    /// <summary>Where the area actors stand, saved.</summary>
    public static ActorsSection Section { get; } = new();

    /// <summary>The move_actor event: moves or parks an area actor.</summary>
    public static DefinitionType MoveActor { get; } = new(
        "move_actor",
        "Moves or parks a named actor in the current area (or another named area) to the party's current cell or explicit [x, y] coordinates, persisted across turns and saves.",
        [
            new("actor", new TextKind(), true, "The actor ID declared in or scheduled to visit the target area."),
            new("area", new ReferenceKind("area"), false, "Optional target area; omit to move an actor in the current area."),
            new("at", new ListKind(new IntegerKind(), 2), false, "Optional destination [x, y] cell; omit to park the actor at the party's current cell (requires the target area to be the current area)."),
            EventTypes.Next,
            EventTypes.Picture,
            EventTypes.Sound,
            EventTypes.Music,
        ],
        """{ "type": "event", "id": "park_ship", "kind": "move_actor", "actor": "ship", "next": "on_shore" }""");

    public string Id => "actors";

    public string Description => "Area actors (NPCs): where they stand, wandering, patrols, chasing and schedules, talking to them, on_contact and move_actor.";

    /// <summary>Where the area actors of a running campaign stand.</summary>
    public static ActorPlaces StateOf(DomainState state) => state.Get(Section);

    /// <summary>Whether <paramref name="domains"/> has this domain.</summary>
    public static bool IsIn(DomainRegistry domains) => domains.Sections.Contains(Section);

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
        domain.Kind(new DefinitionKind("event", MoveActor, RunMoveActor));
        domain.SetCheck("event.move-actor", CheckMoveActor);
    }

    private static IDefinition? RunMoveActor(DomainContext context, IDefinition evt) =>
        CampaignContext.Of(context).Runner.Actors.MoveByEvent((Definition)evt);

    private static void CheckMoveActor(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        foreach (Definition definition in rules.OfType(DefinitionTypes.Event).Where(evt => evt.Json.GetProperty("kind").GetString() == MoveActor.Name))
        {
            void Error(string path, string message)
            {
                (string module, string file, string jsonPath) = definition.DiagnosticLocation(path);
                report(new ModuleDiagnostic("event.move-actor", message, module, file, jsonPath));
            }

            string actorId = definition.Json.GetProperty("actor").GetString()!;
            if (string.IsNullOrWhiteSpace(actorId))
            {
                Error("$.actor", "A move_actor event needs the ID of an actor declared on the target area.");
                continue;
            }

            if (!rules.References.TryGetValue((definition, "$.area"), out Definition? area))
            {
                continue;
            }

            if (!AreaActors.CanAppearIn(rules, area, actorId))
            {
                Error("$.actor", $"Actor '{actorId}' is not declared in or scheduled to visit area '{area.QualifiedId}'.");
            }

            if (definition.Json.TryGetProperty("at", out JsonElement at))
            {
                int x = at[0].GetInt32();
                int y = at[1].GetInt32();
                AreaMap map = AutoTiler.MapOf(rules, area);
                if (!map.Contains(x, y))
                {
                    Error("$.at", $"Destination [{x}, {y}] is outside area '{area.QualifiedId}' ({map.Width}×{map.Height}).");
                }
            }
        }
    }
}

/// <summary>
/// Where area actors stand, keyed by area qualified ID then actor ID: the
/// cell each has moved to, a patrolling actor's next waypoint, and the
/// station a scheduled actor has settled at. An actor not listed stands at
/// its authored place.
/// </summary>
public sealed class ActorPlaces
{
    public Dictionary<string, Dictionary<string, (int X, int Y)>> Positions { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, Dictionary<string, int>> Waypoints { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, Dictionary<string, (int X, int Y)>> Stations { get; } = new(StringComparer.Ordinal);

    /// <summary>The cell <paramref name="actorId"/> stands in, or its authored <paramref name="home"/>.</summary>
    public (int X, int Y) PositionOf(Definition area, string actorId, (int X, int Y) home) =>
        Positions.TryGetValue(area.QualifiedId, out Dictionary<string, (int X, int Y)>? actors) && actors.TryGetValue(actorId, out (int X, int Y) at)
            ? at
            : home;

    public void SetPosition(Definition area, string actorId, int x, int y) => For(Positions, area.QualifiedId)[actorId] = (x, y);

    /// <summary>The index of the waypoint a patrolling actor heads for next (0 when it has none saved).</summary>
    public int WaypointOf(Definition area, string actorId) =>
        Waypoints.TryGetValue(area.QualifiedId, out Dictionary<string, int>? actors) && actors.TryGetValue(actorId, out int index) ? index : 0;

    public void SetWaypoint(Definition area, string actorId, int index) => For(Waypoints, area.QualifiedId)[actorId] = index;

    /// <summary>The station a scheduled actor has settled at, or null while it walks.</summary>
    public (int X, int Y)? StationOf(Definition area, string actorId) =>
        Stations.TryGetValue(area.QualifiedId, out Dictionary<string, (int X, int Y)>? actors) && actors.TryGetValue(actorId, out (int X, int Y) at)
            ? at
            : null;

    public void SetStation(Definition area, string actorId, int x, int y) => For(Stations, area.QualifiedId)[actorId] = (x, y);

    public void ClearStation(Definition area, string actorId)
    {
        if (Stations.TryGetValue(area.QualifiedId, out Dictionary<string, (int X, int Y)>? actors) && actors.Remove(actorId) && actors.Count == 0)
        {
            Stations.Remove(area.QualifiedId);
        }
    }

    private static Dictionary<string, T> For<T>(Dictionary<string, Dictionary<string, T>> map, string area)
    {
        if (!map.TryGetValue(area, out Dictionary<string, T>? actors))
        {
            actors = new Dictionary<string, T>(StringComparer.Ordinal);
            map[area] = actors;
        }

        return actors;
    }
}

/// <summary>
/// <c>{ "&lt;module:area&gt;": { "&lt;actor&gt;": { "at"?: [x, y], "waypoint"?: n,
/// "station"?: [x, y] } } }</c>, each actor left out when it has nothing saved.
/// An entry whose area or actor the modules no longer have, whose cell is
/// off the area's map, or that isn't in this shape is dropped with a
/// warning, and that actor stands at its authored place.
/// </summary>
public sealed class ActorsSection : StateSection<ActorPlaces>
{
    private static readonly string[] Fields = ["at", "waypoint", "station"];

    public override string Id => "actors";

    public override int Version => 1;

    public override ActorPlaces Create() => new();

    public override void Write(Utf8JsonWriter writer, ActorPlaces state)
    {
        IEnumerable<string> areas = state.Positions.Keys.Concat(state.Waypoints.Keys).Concat(state.Stations.Keys).Distinct().Order(StringComparer.Ordinal);
        foreach (string area in areas)
        {
            Dictionary<string, (int X, int Y)>? positions = state.Positions.GetValueOrDefault(area);
            Dictionary<string, int>? waypoints = state.Waypoints.GetValueOrDefault(area);
            Dictionary<string, (int X, int Y)>? stations = state.Stations.GetValueOrDefault(area);
            List<string> actors = [.. Keys(positions).Concat(Keys(waypoints)).Concat(Keys(stations)).Distinct().Order(StringComparer.Ordinal)];
            if (actors.Count == 0)
            {
                continue;
            }

            writer.WriteStartObject(area);
            foreach (string actor in actors)
            {
                writer.WriteStartObject(actor);
                if (positions?.TryGetValue(actor, out (int X, int Y) at) == true)
                {
                    WriteCell(writer, "at", at);
                }

                if (waypoints?.TryGetValue(actor, out int waypoint) == true)
                {
                    writer.WriteNumber("waypoint", waypoint);
                }

                if (stations?.TryGetValue(actor, out (int X, int Y) station) == true)
                {
                    WriteCell(writer, "station", station);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }
    }

    public override ActorPlaces Read(JsonElement json, StateReadContext context)
    {
        ActorPlaces state = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Dropped("$", "The actors state must be an object mapping area IDs to their actors.");
            return state;
        }

        RuleSet rules = CampaignContext.RulesOf(context.Definitions);
        foreach (JsonProperty areaEntry in json.EnumerateObject())
        {
            string areaPath = $"$.{areaEntry.Name}";
            if (rules.Find(DefinitionTypes.Area, areaEntry.Name, out string? problem) is not Definition area)
            {
                context.Dropped(areaPath, problem!);
                continue;
            }

            if (areaEntry.Value.ValueKind != JsonValueKind.Object)
            {
                context.Dropped(areaPath, "An area's entry must be an object mapping its actor IDs to their places.");
                continue;
            }

            AreaMap map = AutoTiler.MapOf(rules, area);
            foreach (JsonProperty actorEntry in areaEntry.Value.EnumerateObject())
            {
                ReadActor(actorEntry, $"{areaPath}.{actorEntry.Name}", rules, area, map, state, context);
            }
        }

        return state;
    }

    private static void ReadActor(JsonProperty entry, string path, RuleSet rules, Definition area, AreaMap map, ActorPlaces state, StateReadContext context)
    {
        string actor = entry.Name;
        if (!AreaActors.CanAppearIn(rules, area, actor))
        {
            context.Dropped(path, $"'{actor}' is not an actor of area '{area.QualifiedId}'.");
            return;
        }

        if (entry.Value.ValueKind != JsonValueKind.Object)
        {
            context.Dropped(path, "An actor's place must be an object { \"at\"?, \"waypoint\"?, \"station\"? }.");
            return;
        }

        foreach (JsonProperty property in entry.Value.EnumerateObject().Where(property => !Fields.Contains(property.Name)))
        {
            context.Dropped($"{path}.{property.Name}", $"'{property.Name}' is not an actor place field. Fields: {string.Join(", ", Fields)}.");
        }

        if (entry.Value.TryGetProperty("at", out JsonElement at))
        {
            if (Cell(at, map) is (int x, int y))
            {
                state.SetPosition(area, actor, x, y);
            }
            else
            {
                context.Dropped($"{path}.at", $"at must be [x, y] inside area '{area.QualifiedId}'.");
            }
        }

        if (entry.Value.TryGetProperty("waypoint", out JsonElement waypoint))
        {
            if (waypoint.ValueKind == JsonValueKind.Number && waypoint.TryGetInt32(out int index) && index >= 0)
            {
                state.SetWaypoint(area, actor, index);
            }
            else
            {
                context.Dropped($"{path}.waypoint", "waypoint must be a nonnegative whole number.");
            }
        }

        if (entry.Value.TryGetProperty("station", out JsonElement station))
        {
            if (Cell(station, map) is (int x, int y))
            {
                state.SetStation(area, actor, x, y);
            }
            else
            {
                context.Dropped($"{path}.station", $"station must be [x, y] inside area '{area.QualifiedId}'.");
            }
        }
    }

    private static (int X, int Y)? Cell(JsonElement json, AreaMap map) =>
        json.ValueKind == JsonValueKind.Array
        && json.GetArrayLength() == 2
        && json[0].ValueKind == JsonValueKind.Number
        && json[1].ValueKind == JsonValueKind.Number
        && json[0].TryGetInt32(out int x)
        && json[1].TryGetInt32(out int y)
        && map.Contains(x, y)
            ? (x, y)
            : null;

    private static IEnumerable<string> Keys<T>(Dictionary<string, T>? actors) => actors?.Keys ?? Enumerable.Empty<string>();

    private static void WriteCell(Utf8JsonWriter writer, string name, (int X, int Y) cell)
    {
        writer.WriteStartArray(name);
        writer.WriteNumberValue(cell.X);
        writer.WriteNumberValue(cell.Y);
        writer.WriteEndArray();
    }
}
