using System.Text.Json;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Scripts;

namespace RustyTales.Sdk.Simulations;

/// <summary>
/// A part of the world a game runs in groups: each group keeps a record of its own and says when it
/// next needs to act, and Tales wakes it then (<see cref="Groups"/>). What a group stands for and what
/// happens when it wakes belong to the module or domain that declares the simulation.
/// </summary>
/// <param name="Id"><c>module:name</c> for a module's, <c>domain:name</c> for a C# domain's.</param>
/// <param name="State">The record each group keeps.</param>
/// <param name="Message">What can be sent to a group, or null when its groups take no messages.</param>
/// <param name="Wake">
/// Runs one wake: returns the group's new state and when to wake it next. It changes nothing itself;
/// what it wants done to the world goes through <see cref="GroupWake.Request"/> and <see cref="GroupWake.Then"/>,
/// which run once the wake has been kept. Throws <see cref="GroupFailedException"/> when it can't finish.
/// </param>
/// <param name="Open">
/// For a C# domain whose groups follow from what the modules define: starts the ones a game should have and
/// hasn't. Called whenever a game is opened, new or loaded, before anything else happens in it.
/// </param>
/// <param name="Description">
/// For a C# domain whose groups take messages: what they are, for the scripts that can read and message them.
/// Only the domain starts and stops them.
/// </param>
public sealed record Simulation(string Id, ScriptRecordType State, ScriptSchemaType? Message, Func<GroupWake, GroupResult> Wake, Action<DomainContext>? Open = null, string? Description = null);

/// <summary>What a wake leaves its group with.</summary>
/// <param name="NextMs">When to wake it next, in calendar milliseconds later than now; null to sleep until a message comes.</param>
public sealed record GroupResult(JsonElement State, long? NextMs = null);

/// <summary>A wake that can't finish. Nothing it did is kept, and time stops there until the host chooses what to do.</summary>
public sealed class GroupFailedException(string message) : Exception(message);

/// <summary>A message as its group gets it: when it was due, when it was sent, and what it says.</summary>
public sealed record GroupMessage(long AtMs, long SentMs, JsonElement Body);

/// <summary>What became of a request a group made: the game did it, or why not.</summary>
public sealed record GroupReply(string Request, bool Ok, string? Reason);

/// <summary>
/// Something a group is told because it is tied to an area or directs someone (<see cref="Groups.Claim"/>), and not
/// because anyone sent it a message.
/// </summary>
/// <param name="Kind">One of the kinds named here.</param>
/// <param name="Area">The area, for the player's coming and going; else null.</param>
/// <param name="Characters">The characters it is about, each by themselves.</param>
/// <param name="Parties">The parties it is about, each as one.</param>
public sealed record GroupNews(string Kind, long AtMs, string? Area, IReadOnlyList<string> Characters, IReadOnlyList<string> Parties)
{
    /// <summary>The player is entering the area, and sees whoever the wake hands over there.</summary>
    public const string PlayerArrived = "player_arrived";

    /// <summary>The player has left the area, and these are still there with nobody directing them.</summary>
    public const string PlayerLeft = "player_left";

    /// <summary>Someone the group directed died, and it directs them no more.</summary>
    public const string Died = "died";

    /// <summary>Someone the group directs is down.</summary>
    public const string Down = "down";

    /// <summary>Someone the group directs was down and is standing again.</summary>
    public const string Recovered = "recovered";

    /// <summary>Someone the group directed is no longer in the game.</summary>
    public const string Removed = "removed";

    /// <summary>The group directs someone now without having asked.</summary>
    public const string Given = "given";

    /// <summary>The group directs someone no more, without having asked.</summary>
    public const string Taken = "taken";

    public static IReadOnlyList<string> Kinds { get; } = [PlayerArrived, PlayerLeft, Died, Down, Recovered, Removed, Given, Taken];
}

/// <summary>One wake of one group: what it knows, and what it asks for.</summary>
public sealed class GroupWake
{
    private readonly List<Action> _effects = [];
    private readonly HashSet<string> _requests = new(StringComparer.Ordinal);

    internal GroupWake(DomainContext context, GroupState group, long nowMs, long dueMs, IReadOnlyList<GroupMessage> messages, IReadOnlyList<GroupReply> replies, IReadOnlyList<GroupNews> news)
    {
        Context = context;
        Group = group;
        NowMs = nowMs;
        DueMs = dueMs;
        Messages = messages;
        Replies = replies;
        News = news;
    }

    /// <summary>The game, with this wake's own dice.</summary>
    public DomainContext Context { get; }

    internal GroupState Group { get; }

    public string Id => Group.Id;

    /// <summary>The group's simulation, as <c>module:name</c> or <c>domain:name</c>.</summary>
    public string Simulation => Group.Simulation;

    public JsonElement State => Group.State;

    /// <summary>The calendar time now, in milliseconds since the game began.</summary>
    public long NowMs { get; }

    /// <summary>When this wake was due: now, except for a group that was set aside and brought back.</summary>
    public long DueMs { get; }

    /// <summary>The time the group last asked to be woken at, which this wake's result replaces; null when it was asleep.</summary>
    public long? PlannedMs => Group.NextMs;

    /// <summary>What has arrived since the last wake, by when it was due and then in the order sent.</summary>
    public IReadOnlyList<GroupMessage> Messages { get; }

    /// <summary>The answers to earlier requests, one for each.</summary>
    public IReadOnlyList<GroupReply> Replies { get; }

    /// <summary>What has become of the people it directs, and whether the player came or went, in the order it happened.</summary>
    public IReadOnlyList<GroupNews> News { get; }

    /// <summary>
    /// Whether what this wake asks for depends on what others do at the same moment, such as giving up people one of them may
    /// kill. While others in the pass are still to wake, nothing of it is kept; the group wakes again after them, with the
    /// same dice and whatever news they made.
    /// </summary>
    public bool WaitsForOthers { get; set; }

    internal IReadOnlyList<Action> Effects => _effects;

    internal List<GroupReply> Answers { get; } = [];

    /// <summary>
    /// A whole number from <paramref name="min"/> to <paramref name="max"/> that belongs to
    /// <paramref name="purpose"/>: this group always draws the same one for the same purpose,
    /// however often it asks and whatever else it has rolled.
    /// </summary>
    public long Draw(string purpose, int min, int max)
    {
        if (string.IsNullOrWhiteSpace(purpose))
        {
            throw new GroupFailedException("draw(purpose, min, max) needs a purpose, such as a journey and its leg");
        }

        if (min > max || (long)max - min >= int.MaxValue)
        {
            throw new GroupFailedException($"draw(\"{purpose}\", {min}, {max}) needs a range from low to high of fewer than {int.MaxValue} numbers");
        }

        return min - 1 + Context.ForScheduledWork($"tales.group_draw.{Group.Key}.{purpose}").Dice.Roll(1, max - min + 1);
    }

    /// <summary>
    /// Asks the game to do something once this wake has been kept. The answer comes back in
    /// <see cref="Replies"/> on the next pass, under <paramref name="name"/>. It can't pass time.
    /// </summary>
    /// <param name="apply">Does it, and returns why it couldn't, or null.</param>
    public void Request(string name, Func<DomainContext, string?> apply) => Then(Asking(name, apply));

    /// <summary>A request that its maker queues itself, among other effects.</summary>
    internal Action Asking(string name, Func<DomainContext, string?> apply)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new GroupFailedException("a request needs a name, which its reply carries");
        }

        if (!_requests.Add(name))
        {
            throw new GroupFailedException($"request \"{name}\" is made twice in one wake; each needs its own name, since each gets its own reply");
        }

        return () =>
        {
            SimulationsState all = Context.State.Get(SimulationsSection.Instance);
            string? refusal;
            GroupState? before = all.Requester;
            all.Requester = Group;
            try
            {
                refusal = apply(Context);
            }
            catch
            {
                Groups.Answer(this, new GroupReply(name, false, "the game stopped with an error while doing it"));
                throw;
            }
            finally
            {
                all.Requester = before;
            }

            Groups.Answer(this, new GroupReply(name, refusal is null, refusal));
        };
    }

    /// <summary>Something to do once this wake has been kept, in order with its requests, with no reply.</summary>
    public void Then(Action apply) => _effects.Add(apply);
}

/// <summary>What one kept wake did, for <c>tales sim world --trace</c>.</summary>
/// <param name="Cause">Why it woke: <c>planned</c>, <c>message</c>, <c>reply</c>, <c>news</c>, <c>brought back</c>, or several of them.</param>
/// <param name="Pass">Which pass of this moment it ran in, from 0.</param>
/// <param name="Wakes">How many times the group has been woken, this one included; its dice are keyed by it.</param>
public sealed record GroupTrace(
    string Simulation,
    string Group,
    long NowMs,
    long DueMs,
    int Pass,
    string Cause,
    IReadOnlyList<GroupMessage> Messages,
    IReadOnlyList<GroupReply> Replies,
    IReadOnlyList<GroupNews> News,
    JsonElement Before,
    JsonElement After,
    long? NextMs,
    long Wakes,
    int Rolls,
    IReadOnlyList<GroupReply> Requests);

/// <summary>A group's wake failed, and time stopped there.</summary>
public sealed record GroupFailedFact(string Simulation, string Group, long AtMs, string Date, string Cause) : PlayFact
{
    public override string Kind => "group_failed";

    public override string Describe() =>
        $"Time stopped at {Date}: {Simulation} \"{Group}\" failed: {Cause}. `simulation retry` runs it again; `simulation set_aside` goes on without it.";

    public override (string Key, object Value)? Details => ("group_failed", new { simulation = Simulation, group = Group, at_ms = AtMs, cause = Cause });
}
