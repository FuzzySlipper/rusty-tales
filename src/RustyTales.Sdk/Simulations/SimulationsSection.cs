using System.Text.Json;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Scripts;

namespace RustyTales.Sdk.Simulations;

/// <summary>Something waiting for a group: a message, the reply to one of its requests, or news.</summary>
/// <param name="AtMs">When it is due.</param>
/// <param name="Pass">The first pass of that moment that may deliver it, for one sent and due at the same moment.</param>
public sealed record GroupMail(long AtMs, int Pass, long SentMs, JsonElement? Body, GroupReply? Reply, GroupNews? News = null);

/// <summary>A group's right to direct someone.</summary>
/// <param name="Party">Whether this is a party that travels as one, instead of a character.</param>
/// <param name="Hold">Whether the timers of their conditions, and of those on what they carry, wait while it lasts.</param>
public sealed record GroupClaim(bool Party, bool Hold);

/// <summary>One group of a simulation.</summary>
public sealed class GroupState(string simulation, string id, JsonElement state, long startedMs)
{
    private readonly SortedDictionary<string, GroupClaim> _directs = new(StringComparer.Ordinal);

    public string Simulation { get; } = simulation;

    public string Id { get; } = id;

    public JsonElement State { get; internal set; } = state;

    /// <summary>When the group asked to be woken next, in calendar milliseconds; null while it sleeps.</summary>
    public long? NextMs { get; internal set; }

    public long StartedMs { get; } = startedMs;

    /// <summary>The time <see cref="State"/> was right: the group's last kept wake, or its start.</summary>
    public long SettledMs { get; internal set; } = startedMs;

    /// <summary>How many wakes have been kept. A wake's dice are keyed by it, so a retry rolls the same.</summary>
    public long Wakes { get; internal set; }

    public List<GroupMail> Inbox { get; } = [];

    /// <summary>Qualified IDs of the areas it is tied to: it is told when the player comes to one or leaves it.</summary>
    public IReadOnlyList<string> Areas { get; init; } = [];

    /// <summary>Who it directs, by character or party ID. A domain that knows who they are changes it with <see cref="Groups.Claim"/>.</summary>
    public IReadOnlyDictionary<string, GroupClaim> Directs => _directs;

    internal void Direct(string id, GroupClaim? claim)
    {
        if (claim is null)
        {
            _directs.Remove(id);
        }
        else
        {
            _directs[id] = claim;
        }
    }

    /// <summary>Whether the host set it aside after a failed wake: it isn't woken, and what is sent to it waits.</summary>
    public bool SetAside { get; internal set; }

    /// <summary>When the wake it still owes was due, from the failure until that wake is kept.</summary>
    public long? OwedDueMs { get; internal set; }

    /// <summary>Whether its wake in this pass was put off until the others due in it have woken (<see cref="GroupWake.WaitsForOthers"/>).</summary>
    internal bool PutOff { get; set; }

    internal string Key => $"{Simulation.Length}:{Simulation}.{Id.Length}:{Id}";
}

/// <summary>The wake that stopped time.</summary>
/// <param name="TooManyPasses">The moment never settled, rather than the group's own code failing.</param>
public sealed record GroupFailure(string Simulation, string Group, long AtMs, long DueMs, string Cause, bool TooManyPasses);

/// <summary>Every group, by simulation and then ID, and where the scheduler stands in the present moment.</summary>
public sealed class SimulationsState
{
    private readonly Dictionary<string, GroupState> _directors = new(StringComparer.Ordinal);
    private long? _nextDue;
    private bool _nextDueKnown;

    public SortedDictionary<string, SortedDictionary<string, GroupState>> Simulations { get; } = new(StringComparer.Ordinal);

    /// <summary>The wake that stopped time, until the host retries it or sets its group aside.</summary>
    public GroupFailure? Failure { get; internal set; }

    /// <summary>The moment <see cref="Pass"/> counts from.</summary>
    internal long MomentMs { get; set; } = -1;

    /// <summary>The pass running at <see cref="MomentMs"/>, or the next one when none is.</summary>
    internal int Pass { get; set; }

    /// <summary>Whether some of the groups due in <see cref="Pass"/> have been woken and others haven't.</summary>
    internal bool PassOpen { get; set; }

    /// <summary>The passes a retry forgave after a moment that never settled.</summary>
    internal int PassesForgiven { get; set; }

    /// <summary>The group whose request is being carried out, or null.</summary>
    public GroupState? Requester { get; internal set; }

    /// <summary>
    /// Whether a group's request is being carried out. The clock can't move then: the group would hear the
    /// answer only after whatever that time brought.
    /// </summary>
    public bool Requesting => Requester is not null;

    /// <summary>The operation <see cref="Requester"/> asked for itself, or null while an action it asked for runs.</summary>
    public DefinitionType? Requested { get; internal set; }

    /// <summary>The area the player set out from, while they are on a journey and in no area; else null.</summary>
    public string? SetOutFrom { get; set; }

    /// <summary>The group that directs the character or party with this ID, or null.</summary>
    public GroupState? DirectorOf(string id) => _directors.GetValueOrDefault(id);

    internal void Direct(GroupState group, string id, GroupClaim claim)
    {
        group.Direct(id, claim);
        _directors[id] = group;
    }

    internal void Release(string id)
    {
        if (_directors.Remove(id, out GroupState? group))
        {
            group.Direct(id, null);
        }
    }

    /// <summary>Told of each kept wake; not saved.</summary>
    public Action<GroupTrace>? Trace { get; set; }

    public GroupState? Find(string simulation, string group) =>
        Simulations.TryGetValue(simulation, out SortedDictionary<string, GroupState>? groups)
        && groups.TryGetValue(group, out GroupState? found)
            ? found
            : null;

    /// <summary>Every group in the order one pass wakes them.</summary>
    public IEnumerable<GroupState> All => Simulations.Values.SelectMany(groups => groups.Values);

    internal void Add(GroupState group)
    {
        if (!Simulations.TryGetValue(group.Simulation, out SortedDictionary<string, GroupState>? groups))
        {
            groups = new SortedDictionary<string, GroupState>(StringComparer.Ordinal);
            Simulations[group.Simulation] = groups;
        }

        groups.Add(group.Id, group);
        foreach (string directed in group.Directs.Keys)
        {
            _directors[directed] = group;
        }

        Changed();
    }

    internal void Remove(GroupState group)
    {
        foreach (string directed in group.Directs.Keys)
        {
            _directors.Remove(directed);
        }

        SortedDictionary<string, GroupState> groups = Simulations[group.Simulation];
        groups.Remove(group.Id);
        if (groups.Count == 0)
        {
            Simulations.Remove(group.Simulation);
        }

        Changed();
    }

    /// <summary>Call after changing when any group is due.</summary>
    internal void Changed() => _nextDueKnown = false;

    /// <summary>When the next group is due, or null. Clock steps ask this, so it is kept until something changes.</summary>
    internal long? NextDueMs
    {
        get
        {
            if (Simulations.Count == 0)
            {
                return null;
            }

            if (!_nextDueKnown)
            {
                _nextDue = All.Select(DueOf).Min();
                _nextDueKnown = true;
            }

            return _nextDue;
        }
    }

    private static long? DueOf(GroupState group)
    {
        if (group.SetAside)
        {
            return null;
        }

        long? due = group.OwedDueMs ?? group.NextMs;
        foreach (GroupMail mail in group.Inbox)
        {
            due = due is long earliest ? Math.Min(earliest, mail.AtMs) : mail.AtMs;
        }

        return due;
    }
}

/// <summary>The <c>simulations</c> save section.</summary>
public sealed class SimulationsSection : StateSection<SimulationsState>
{
    public static SimulationsSection Instance { get; } = new();

    public override string Id => "simulations";

    public override int Version => 2;

    public override SimulationsState Create() => new();

    public override void Write(Utf8JsonWriter writer, SimulationsState state)
    {
        if (state.MomentMs >= 0)
        {
            writer.WriteStartObject("moment");
            writer.WriteNumber("at", state.MomentMs);
            writer.WriteNumber("pass", state.Pass);
            if (state.PassOpen)
            {
                writer.WriteBoolean("open", true);
            }

            if (state.PassesForgiven > 0)
            {
                writer.WriteNumber("forgiven", state.PassesForgiven);
            }

            writer.WriteEndObject();
        }

        if (state.SetOutFrom is string left)
        {
            writer.WriteString("set_out_from", left);
        }

        if (state.Failure is GroupFailure failure)
        {
            writer.WriteStartObject("failure");
            writer.WriteString("simulation", failure.Simulation);
            writer.WriteString("group", failure.Group);
            writer.WriteNumber("at", failure.AtMs);
            writer.WriteNumber("due", failure.DueMs);
            writer.WriteString("cause", failure.Cause);
            if (failure.TooManyPasses)
            {
                writer.WriteBoolean("too_many_passes", true);
            }

            writer.WriteEndObject();
        }

        if (state.Simulations.Count == 0)
        {
            return;
        }

        writer.WriteStartObject("groups");
        foreach ((string simulation, SortedDictionary<string, GroupState> groups) in state.Simulations)
        {
            writer.WriteStartObject(simulation);
            foreach (GroupState group in groups.Values)
            {
                writer.WritePropertyName(group.Id);
                WriteGroup(writer, group);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void WriteGroup(Utf8JsonWriter writer, GroupState group)
    {
        writer.WriteStartObject();
        writer.WriteNumber("started", group.StartedMs);
        writer.WriteNumber("settled", group.SettledMs);
        writer.WriteNumber("wakes", group.Wakes);
        if (group.NextMs is long next)
        {
            writer.WriteNumber("next", next);
        }

        if (group.SetAside)
        {
            writer.WriteBoolean("set_aside", true);
        }

        if (group.OwedDueMs is long due)
        {
            writer.WriteNumber("owed_due", due);
        }

        if (group.PutOff)
        {
            writer.WriteBoolean("put_off", true);
        }

        if (group.Areas.Count > 0)
        {
            WriteTexts(writer, "areas", group.Areas);
        }

        if (group.Directs.Count > 0)
        {
            writer.WriteStartObject("directs");
            foreach ((string id, GroupClaim claim) in group.Directs)
            {
                writer.WriteStartObject(id);
                writer.WriteString("as", claim.Party ? "party" : "character");
                writer.WriteString("timers", claim.Hold ? "hold" : "run");
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        if (group.Inbox.Count > 0)
        {
            writer.WriteStartArray("inbox");
            foreach (GroupMail mail in group.Inbox)
            {
                writer.WriteStartObject();
                writer.WriteNumber("at", mail.AtMs);
                writer.WriteNumber("pass", mail.Pass);
                writer.WriteNumber("sent", mail.SentMs);
                if (mail.Body is JsonElement body)
                {
                    writer.WritePropertyName("message");
                    body.WriteTo(writer);
                }

                if (mail.Reply is GroupReply reply)
                {
                    writer.WriteStartObject("reply");
                    writer.WriteString("request", reply.Request);
                    writer.WriteBoolean("ok", reply.Ok);
                    if (reply.Reason is not null)
                    {
                        writer.WriteString("reason", reply.Reason);
                    }

                    writer.WriteEndObject();
                }

                if (mail.News is GroupNews news)
                {
                    writer.WriteStartObject("news");
                    writer.WriteString("kind", news.Kind);
                    if (news.Area is not null)
                    {
                        writer.WriteString("area", news.Area);
                    }

                    WriteTexts(writer, "characters", news.Characters);
                    WriteTexts(writer, "parties", news.Parties);
                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WritePropertyName("state");
        group.State.WriteTo(writer);
        writer.WriteEndObject();
    }

    private static void WriteTexts(Utf8JsonWriter writer, string field, IReadOnlyList<string> values)
    {
        writer.WriteStartArray(field);
        foreach (string value in values)
        {
            writer.WriteStringValue(value);
        }

        writer.WriteEndArray();
    }

    public override SimulationsState Read(JsonElement json, StateReadContext context)
    {
        SimulationsState state = new();
        Reader reader = new(context);
        reader.Fields(json, "$", "moment", "set_out_from", "failure", "groups");
        state.SetOutFrom = json.TryGetProperty("set_out_from", out _) ? reader.Text(json, "$", "set_out_from") : null;
        if (json.TryGetProperty("moment", out JsonElement moment) && reader.Object(moment, "$.moment"))
        {
            reader.Fields(moment, "$.moment", "at", "pass", "open", "forgiven");
            state.MomentMs = reader.Time(moment, "$.moment", "at");
            state.Pass = (int)Math.Min(int.MaxValue, reader.Time(moment, "$.moment", "pass"));
            state.PassOpen = reader.Flag(moment, "$.moment", "open");
            state.PassesForgiven = (int)Math.Min(int.MaxValue, reader.OptionalTime(moment, "$.moment", "forgiven") ?? 0);
        }

        if (json.TryGetProperty("groups", out JsonElement simulations) && reader.Object(simulations, "$.groups"))
        {
            foreach (JsonProperty entry in simulations.EnumerateObject())
            {
                string at = $"$.groups.{entry.Name}";
                if (Groups.Declared(context.Definitions.Domains, context.Definitions.Scripts, entry.Name) is not Simulation simulation)
                {
                    context.Dropped(at, $"The save has groups of the simulation '{entry.Name}', which no loaded module or domain declares.");
                }
                else if (reader.Object(entry.Value, at))
                {
                    foreach (JsonProperty group in entry.Value.EnumerateObject())
                    {
                        if (ReadGroup(reader, context, simulation, group, $"{at}.{group.Name}") is GroupState read)
                        {
                            state.Add(read);
                        }
                    }
                }
            }
        }

        if (json.TryGetProperty("failure", out JsonElement failure) && reader.Object(failure, "$.failure"))
        {
            reader.Fields(failure, "$.failure", "simulation", "group", "at", "due", "cause", "too_many_passes");
            GroupFailure read = new(
                reader.Text(failure, "$.failure", "simulation"),
                reader.Text(failure, "$.failure", "group"),
                reader.Time(failure, "$.failure", "at"),
                reader.Time(failure, "$.failure", "due"),
                reader.Text(failure, "$.failure", "cause"),
                reader.Flag(failure, "$.failure", "too_many_passes"));

            // Without its group, which was left out with a warning above, nothing is left to retry.
            state.Failure = state.Find(read.Simulation, read.Group) is null ? null : read;
        }

        return state;
    }

    private static GroupState? ReadGroup(Reader reader, StateReadContext context, Simulation simulation, JsonProperty entry, string at)
    {
        JsonElement json = entry.Value;
        if (!reader.Object(json, at))
        {
            return null;
        }

        reader.Fields(json, at, "started", "settled", "wakes", "next", "set_aside", "owed_due", "put_off", "areas", "directs", "inbox", "state");
        if (!json.TryGetProperty("state", out JsonElement stateJson))
        {
            context.Error(at, $"Group \"{entry.Name}\" of {simulation.Id} has no state.");
            return null;
        }

        if (ScriptSchema.NormalizeJson(stateJson, simulation.State, $"{at}.state", context.Error) is not JsonElement state)
        {
            return null;
        }

        GroupState group = new(simulation.Id, entry.Name, state, reader.Time(json, at, "started"))
        {
            SettledMs = reader.Time(json, at, "settled"),
            Wakes = reader.Time(json, at, "wakes"),
            NextMs = reader.OptionalTime(json, at, "next"),
            SetAside = reader.Flag(json, at, "set_aside"),
            OwedDueMs = reader.OptionalTime(json, at, "owed_due"),
            PutOff = reader.Flag(json, at, "put_off"),
            Areas = reader.Texts(json, at, "areas"),
        };
        if (json.TryGetProperty("directs", out JsonElement directs) && reader.Object(directs, $"{at}.directs"))
        {
            foreach (JsonProperty directed in directs.EnumerateObject())
            {
                string directedAt = $"{at}.directs.{directed.Name}";
                if (reader.Object(directed.Value, directedAt))
                {
                    reader.Fields(directed.Value, directedAt, "as", "timers");
                    group.Direct(directed.Name, new GroupClaim(
                        reader.Choice(directed.Value, directedAt, "as", ["character", "party"]) == "party",
                        reader.Choice(directed.Value, directedAt, "timers", ["run", "hold"]) == "hold"));
                }
            }
        }

        if (!json.TryGetProperty("inbox", out JsonElement inbox))
        {
            return group;
        }

        if (inbox.ValueKind != JsonValueKind.Array)
        {
            context.Error($"{at}.inbox", "inbox must be an array.");
            return group;
        }

        int index = 0;
        foreach (JsonElement mail in inbox.EnumerateArray())
        {
            string mailAt = $"{at}.inbox[{index++}]";
            if (!reader.Object(mail, mailAt))
            {
                continue;
            }

            reader.Fields(mail, mailAt, "at", "pass", "sent", "message", "reply", "news");
            JsonElement? body = null;
            GroupReply? reply = null;
            GroupNews? news = null;
            if (mail.TryGetProperty("reply", out JsonElement replyJson) && reader.Object(replyJson, $"{mailAt}.reply"))
            {
                reader.Fields(replyJson, $"{mailAt}.reply", "request", "ok", "reason");
                reply = new GroupReply(
                    reader.Text(replyJson, $"{mailAt}.reply", "request"),
                    reader.Flag(replyJson, $"{mailAt}.reply", "ok"),
                    replyJson.TryGetProperty("reason", out _) ? reader.Text(replyJson, $"{mailAt}.reply", "reason") : null);
            }
            else if (mail.TryGetProperty("news", out JsonElement newsJson) && reader.Object(newsJson, $"{mailAt}.news"))
            {
                reader.Fields(newsJson, $"{mailAt}.news", "kind", "area", "characters", "parties");
                news = new GroupNews(
                    reader.Choice(newsJson, $"{mailAt}.news", "kind", GroupNews.Kinds),
                    reader.Time(mail, mailAt, "at"),
                    newsJson.TryGetProperty("area", out _) ? reader.Text(newsJson, $"{mailAt}.news", "area") : null,
                    reader.Texts(newsJson, $"{mailAt}.news", "characters"),
                    reader.Texts(newsJson, $"{mailAt}.news", "parties"));
            }
            else if (!mail.TryGetProperty("message", out JsonElement message) || simulation.Message is null)
            {
                context.Error(mailAt, $"Waiting mail needs a reply, news, or a message that {simulation.Id} takes.");
                continue;
            }
            else
            {
                body = ScriptSchema.NormalizeJson(message, simulation.Message, $"{mailAt}.message", context.Error);
            }

            group.Inbox.Add(new GroupMail(
                reader.Time(mail, mailAt, "at"),
                (int)Math.Min(int.MaxValue, reader.Time(mail, mailAt, "pass")),
                reader.Time(mail, mailAt, "sent"),
                body,
                reply,
                news));
        }

        return group;
    }

    /// <summary>Reads the section's plain fields, reporting what is wrong with them.</summary>
    private sealed class Reader(StateReadContext context)
    {
        public bool Object(JsonElement json, string at)
        {
            if (json.ValueKind == JsonValueKind.Object)
            {
                return true;
            }

            context.Error(at, "Expected an object.");
            return false;
        }

        public void Fields(JsonElement json, string at, params string[] known)
        {
            foreach (JsonProperty property in json.EnumerateObject().Where(property => !known.Contains(property.Name)))
            {
                context.Error($"{at}.{property.Name}", $"'{property.Name}' is not a field here. Fields are: {string.Join(", ", known)}.");
            }
        }

        public long Time(JsonElement json, string at, string field)
        {
            if (OptionalTime(json, at, field) is long value)
            {
                return value;
            }

            if (!json.TryGetProperty(field, out _))
            {
                context.Error($"{at}.{field}", $"{field} is missing.");
            }

            return 0;
        }

        public long? OptionalTime(JsonElement json, string at, string field)
        {
            if (!json.TryGetProperty(field, out JsonElement value))
            {
                return null;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long whole) && whole >= 0)
            {
                return whole;
            }

            context.Error($"{at}.{field}", $"{field} must be a whole number, 0 or more.");
            return null;
        }

        public bool Flag(JsonElement json, string at, string field)
        {
            if (!json.TryGetProperty(field, out JsonElement value))
            {
                return false;
            }

            if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                context.Error($"{at}.{field}", $"{field} must be true or false.");
                return false;
            }

            return value.GetBoolean();
        }

        public IReadOnlyList<string> Texts(JsonElement json, string at, string field)
        {
            if (!json.TryGetProperty(field, out JsonElement values))
            {
                return [];
            }

            if (values.ValueKind == JsonValueKind.Array && values.EnumerateArray().All(value => value.ValueKind == JsonValueKind.String))
            {
                return [.. values.EnumerateArray().Select(value => value.GetString()!)];
            }

            context.Error($"{at}.{field}", $"{field} must be a list of texts.");
            return [];
        }

        public string Choice(JsonElement json, string at, string field, IReadOnlyList<string> choices)
        {
            string value = Text(json, at, field);
            if (value.Length > 0 && !choices.Contains(value))
            {
                context.Error($"{at}.{field}", $"{field} must be one of {string.Join(", ", choices)}.");
            }

            return value;
        }

        public string Text(JsonElement json, string at, string field)
        {
            if (json.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString()!;
            }

            context.Error($"{at}.{field}", $"{field} must be text.");
            return "";
        }
    }
}
