using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;
using RustyTales.Sdk.Simulations;

namespace RustyTales.Core.Domains;

/// <summary>
/// Groups of the distant world, woken when they are due: the clock work that wakes them, the
/// <c>simulations</c> save section, and the operations that start, stop and message them. The
/// groups' own rules belong to the modules and domains that declare the simulations.
/// </summary>
public sealed class SimulationsDomain : ITalesDomain
{
    private static readonly Field SimulationField = new("simulation", new TypeNameKind("SimulationName", "a simulation: one of this module's by name, a directly required module's as module:name, or one of Tales' own that take messages, such as actors:roaming", JsonValueKind.String), true, "The simulation the group belongs to.");

    private static readonly Field GroupField = new("group", new TextKind(), true, "The group's ID, unique in its simulation.");

    /// <summary>Script operation <c>{ "op": "start_group", "simulation": text, "group": text, "state": record, "next"?: ms }</c>.</summary>
    public static DefinitionType StartGroupOp { get; } = new(
        "start_group",
        "Starts a group of a simulation (scripts.simulations) with its first state. Tales wakes it at next; without next it sleeps until a message comes.",
        [
            SimulationField,
            GroupField,
            new("state", new TypeNameKind("GroupState", "a record that fits the simulation's state"), true, "The group's first state."),
            new("next", new NumberKind(), false, "When to wake it first: a calendar time (campaign.game_ms) later than now."),
        ],
        """{ "op": "start_group", "simulation": "floors", "group": "cellar", "state": { "food": 300 }, "next": 86400000 }""");

    /// <summary>Script operation <c>{ "op": "stop_group", "simulation": text, "group": text }</c>.</summary>
    public static DefinitionType StopGroupOp { get; } = new(
        "stop_group",
        "Stops a group for good. Its state and whatever is waiting for it are gone.",
        [SimulationField, GroupField],
        """{ "op": "stop_group", "simulation": "floors", "group": "cellar" }""");

    /// <summary>Script operation <c>{ "op": "send", "simulation": text, "group": text, "at"?: ms, "message": value }</c>.</summary>
    public static DefinitionType SendOp { get; } = new(
        "send",
        "Sends a group a message, which wakes it when the message is due. send({ ... }) is the same operation, and the form a wake may use without asking for a reply.",
        [
            SimulationField,
            GroupField,
            new("at", new NumberKind(), false, "When it is due: a calendar time (campaign.game_ms), now or later. Default now."),
            new("message", new TypeNameKind("GroupMessageBody", "a value that fits the simulation's message", null), true, "What it says."),
        ],
        """{ "op": "send", "simulation": "floors", "group": "cellar", "message": { "kind": "stolen", "food": 100 } }""");

    public string Id => "simulations";

    public string Description => "Simulations: groups of the distant world that modules and domains declare, each woken when it is due, with messages between them.";

    /// <summary>Whether a failed wake has stopped time in <paramref name="state"/>'s game.</summary>
    public static GroupFailure? FailureIn(DomainState state) => state.Find(SimulationsSection.Instance)?.Failure;

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(SimulationsSection.Instance);
        domain.ClockWork(new ClockWork(
            "simulations.groups",
            ClockPhase.Events,
            context => Groups.NextDueMs(context) is long at ? new ClockDeadline(ClockTimeBasis.Calendar, at) : null,
            Groups.WakeNext,
            Groups.InPass));
        domain.ScriptOperation(new ScriptOperation(StartGroupOp, ApplyStart));
        domain.ScriptOperation(new ScriptOperation(StopGroupOp, ApplyStop));
        domain.ScriptOperation(new ScriptOperation(SendOp, ApplySend));
        domain.Fact("group_failed", "A group's wake failed: nothing it did was kept, and time stopped there until `simulation retry` or `simulation set_aside`.");
        domain.ProjectionSlice(new ProjectionSlice(
            "simulations",
            Project,
            "{ readonly groups: readonly { readonly simulation: string; readonly group: string; readonly next: number | null; readonly settled: number; readonly waiting: number; readonly running: boolean }[]; readonly failure: { readonly simulation: string; readonly group: string; readonly at: number; readonly date: string; readonly cause: string } | null } | null"));
    }

    private static void ApplyStart(DomainContext context, JsonElement json)
    {
        Simulation simulation = OwnedByModule(context, SimulationOf(context, json));
        string id = json.GetProperty("group").GetString()!;
        SharedOperation.Refused(Groups.Start(context, simulation, id, Fitting(json.GetProperty("state"), simulation.State, "state"), TimeOf(json, "next")));
    }

    private static void ApplyStop(DomainContext context, JsonElement json)
    {
        SharedOperation.Refused(Groups.Stop(context, OwnedByModule(context, SimulationOf(context, json)).Id, json.GetProperty("group").GetString()!));
    }

    private static void ApplySend(DomainContext context, JsonElement json)
    {
        Simulation simulation = SimulationOf(context, json);
        if (simulation.Message is not ScriptSchemaType shape)
        {
            throw new ScriptValueException($"{simulation.Id} takes no messages; declare their shape as \"message\" in its scripts.simulations entry");
        }

        SharedOperation.Refused(Groups.Send(context, simulation.Id, json.GetProperty("group").GetString()!, TimeOf(json, "at"), Fitting(json.GetProperty("message"), shape, "message")));
    }

    private static Simulation SimulationOf(DomainContext context, JsonElement json)
    {
        return context.Scripts!.SimulationFor(context.OperatingModule!, json.GetProperty("simulation").GetString()!);
    }

    private static Simulation OwnedByModule(DomainContext context, Simulation simulation) =>
        context.Domains!.Simulations.Contains(simulation)
            ? throw new ScriptValueException($"{simulation.Id} is Tales' own, which starts and stops its groups itself; scripts can only message and read them")
            : simulation;

    private static JsonElement Fitting(JsonElement value, ScriptSchemaType shape, string field)
    {
        List<string> wrong = [];
        JsonElement? fitted = ScriptSchema.NormalizeJson(value, shape, field, (path, message) => wrong.Add($"{path}: {message}"));
        return fitted ?? throw new ScriptValueException(string.Join(" ", wrong));
    }

    /// <summary>A calendar time, taken up to the next whole millisecond so nothing is early.</summary>
    private static long? TimeOf(JsonElement json, string field)
    {
        if (!json.TryGetProperty(field, out JsonElement value))
        {
            return null;
        }

        decimal ms = value.GetDecimal();
        return ms is >= 0 and <= long.MaxValue
            ? (long)Math.Ceiling(ms)
            : throw new ScriptValueException($"{field} must be a calendar time in milliseconds, 0 or more, not {ms}");
    }

    /// <summary>Which groups there are, when each is next due and what stopped time, without their states.</summary>
    private static JsonNode? Project(DomainContext context)
    {
        SimulationsState state = context.State.Get(SimulationsSection.Instance);
        if (state.Simulations.Count == 0)
        {
            return null;
        }

        JsonArray groups = [];
        foreach (GroupState group in state.All)
        {
            groups.Add((JsonNode)new JsonObject
            {
                ["simulation"] = group.Simulation,
                ["group"] = group.Id,
                ["next"] = group.NextMs,
                ["settled"] = group.SettledMs,
                ["waiting"] = group.Inbox.Count,
                ["running"] = !group.SetAside,
            });
        }

        return new JsonObject
        {
            ["groups"] = groups,
            ["failure"] = state.Failure is not GroupFailure failure ? null : new JsonObject
            {
                ["simulation"] = failure.Simulation,
                ["group"] = failure.Group,
                ["at"] = failure.AtMs,
                ["date"] = context.CalendarText(failure.AtMs),
                ["cause"] = failure.Cause,
            },
        };
    }
}
