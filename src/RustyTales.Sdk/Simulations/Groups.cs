using System.Text.Json;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Sdk.Simulations;

/// <summary>
/// Starts, stops, messages and wakes groups. Times are calendar milliseconds since the game began.
/// <para>
/// At one moment the clock runs physical effects and script timers first, then every group due then
/// (<see cref="WakeNext"/>, one at a time, by simulation and then ID): that is one pass. What a pass
/// makes due at the same moment, its messages and replies included, waits for the next pass, which
/// starts again from the effects. So every group in a pass sees the same moment, and what they send
/// each other arrives together. Only news of what has happened to people (<see cref="Tell"/>) reaches a
/// group that is still to wake in the pass. A wake that asks to give people up is put off until the rest
/// of the pass has woken (<see cref="GroupWake.WaitsForOthers"/>), so it always hears of a loss first.
/// </para>
/// </summary>
public static class Groups
{
    /// <summary>
    /// How many passes one moment may take before the game treats it as never settling: groups that
    /// keep answering each other without time moving.
    /// </summary>
    public const int PassLimit = 100;

    private static SimulationsState StateOf(DomainContext context) => context.State.Get(SimulationsSection.Instance);

    /// <summary>The simulation <paramref name="id"/> that a loaded module or a registered domain declares, or null.</summary>
    public static Simulation? Declared(DomainRegistry? domains, ScriptSet? scripts, string id) =>
        scripts?.FindSimulation(id) ?? domains?.Simulations.FirstOrDefault(simulation => simulation.Id == id);

    /// <summary>Starts a group; returns why it can't, or null. <paramref name="state"/> must fit the simulation's state.</summary>
    /// <param name="nextMs">When to wake it first, later than now; null to sleep until a message comes.</param>
    /// <param name="areas">Qualified IDs of the areas it is tied to (<see cref="GroupState.Areas"/>).</param>
    public static string? Start(DomainContext context, Simulation simulation, string id, JsonElement state, long? nextMs, IReadOnlyList<string>? areas = null)
    {
        SimulationsState all = StateOf(context);
        if (string.IsNullOrWhiteSpace(id))
        {
            return "a group needs an ID.";
        }

        if (all.Find(simulation.Id, id) is not null)
        {
            return $"{simulation.Id} already has a group \"{id}\".";
        }

        if (nextMs is long next && next <= context.CalendarMs)
        {
            return $"a group's first wake must be later than now ({context.CalendarMs}), not {next}.";
        }

        all.Add(new GroupState(simulation.Id, id, state, context.CalendarMs) { NextMs = nextMs, Areas = areas ?? [] });
        return null;
    }

    /// <summary>
    /// The first multiple of <paramref name="everyMs"/> after <paramref name="nowMs"/>, counted from the start of the
    /// game: when a group that acts at a regular interval acts next, however late it was started or woken.
    /// </summary>
    public static long NextMark(long nowMs, long everyMs) => checked(((nowMs / everyMs) + 1) * everyMs);

    /// <summary>
    /// Changes a group's record and next wake at once, for the C# domain that declares its simulation: what the
    /// domain's own operations do to a plan between wakes. What is waiting for the group stays.
    /// </summary>
    public static void Revise(DomainContext context, GroupState group, JsonElement state, long? nextMs)
    {
        group.State = state;
        group.NextMs = nextMs;
        group.SettledMs = context.CalendarMs;
        group.PutOff = false;
        StateOf(context).Changed();
    }

    /// <summary>Stops a group for good, with what is waiting for it; returns why it can't, or null.</summary>
    public static string? Stop(DomainContext context, string simulation, string id)
    {
        SimulationsState all = StateOf(context);
        if (all.Find(simulation, id) is not GroupState group)
        {
            return NoGroup(simulation, id);
        }

        if (all.Failure is GroupFailure failure && failure.Simulation == simulation && failure.Group == id)
        {
            return $"{simulation} \"{id}\" has a failed wake; retry it or set it aside first.";
        }

        all.Remove(group);
        return null;
    }

    /// <summary>Sends a group a message; returns why it can't, or null. <paramref name="body"/> must fit the simulation's message.</summary>
    /// <param name="atMs">When it is due, now or later; null for now.</param>
    public static string? Send(DomainContext context, string simulation, string id, long? atMs, JsonElement body)
    {
        SimulationsState all = StateOf(context);
        long now = context.CalendarMs;
        if (all.Find(simulation, id) is not GroupState group)
        {
            return NoGroup(simulation, id);
        }

        if (atMs < now)
        {
            return $"a message can't be due before now ({now}), but this one is due at {atMs}.";
        }

        Deliver(all, group, atMs ?? now, now, body, null);
        return null;
    }

    /// <summary>
    /// Gives <paramref name="group"/> the right to direct someone, in place of whoever had it. Only the domain that
    /// knows who <paramref name="id"/> is calls this; it decides whether the group may.
    /// </summary>
    public static void Claim(DomainContext context, GroupState group, string id, GroupClaim claim)
    {
        Release(context, id);
        StateOf(context).Direct(group, id, claim);
    }

    /// <summary>Ends whatever claim there is on the character or party with this ID.</summary>
    public static void Release(DomainContext context, string id) => StateOf(context).Release(id);

    /// <summary>
    /// Has <paramref name="group"/> hear at this moment of something that has happened. A group that is still to wake in this
    /// pass hears it then, since the world it will read shows it already; any other hears it in the next.
    /// </summary>
    public static void Tell(DomainContext context, GroupState group, GroupNews news)
    {
        SimulationsState all = StateOf(context);
        long now = context.CalendarMs;
        if (all.PassOpen && all.MomentMs == now && IsDue(all, group))
        {
            group.Inbox.Add(new GroupMail(now, all.Pass, now, null, null, news));
            all.Changed();
            return;
        }

        Deliver(all, group, now, now, null, null, news);
    }

    /// <summary>
    /// Wakes <paramref name="group"/> at once with <paramref name="news"/>, before anything else happens, and carries out
    /// what it asks for. Returns false when it can't be woken now, because time has stopped or it was set aside; the
    /// news then waits for it. A wake that fails is recorded like any other.
    /// </summary>
    public static bool Visit(DomainContext context, GroupState group, GroupNews news)
    {
        SimulationsState all = StateOf(context);
        long now = context.CalendarMs;
        Enter(all, now);
        group.Inbox.Add(new GroupMail(now, all.Pass, now, null, null, news));
        all.Changed();
        if (group.SetAside || all.Failure is not null)
        {
            return false;
        }

        Wake(context, all, group, now, mayPutOff: false);
        return all.Failure is null;
    }

    private static string NoGroup(string simulation, string id) => $"{simulation} has no group \"{id}\".";

    private static void Deliver(SimulationsState all, GroupState group, long atMs, long nowMs, JsonElement? body, GroupReply? reply, GroupNews? news = null)
    {
        int pass = atMs > nowMs || all.MomentMs != nowMs ? 0 : all.PassOpen ? all.Pass + 1 : all.Pass;
        group.Inbox.Add(new GroupMail(atMs, pass, nowMs, body, reply, news));
        all.Changed();
    }

    /// <summary>Queues the answer to one of <paramref name="wake"/>'s requests, unless the group is gone.</summary>
    internal static void Answer(GroupWake wake, GroupReply reply)
    {
        SimulationsState all = StateOf(wake.Context);
        wake.Answers.Add(reply);
        if (all.Find(wake.Group.Simulation, wake.Id) == wake.Group)
        {
            long now = wake.Context.CalendarMs;
            Deliver(all, wake.Group, now, now, null, reply);
        }
    }

    /// <summary>When the next group is due, or null when none is or time has stopped.</summary>
    public static long? NextDueMs(DomainContext context)
    {
        SimulationsState all = StateOf(context);
        return all.Failure is null ? all.NextDueMs : null;
    }

    /// <summary>Whether a pass has woken some of its groups and not the rest, which come before anything else.</summary>
    public static bool InPass(DomainContext context)
    {
        SimulationsState all = StateOf(context);
        return all.PassOpen
            && all.Failure is null
            && all.MomentMs == context.CalendarMs
            && FirstDue(all) is not null;
    }

    private static GroupState? FirstDue(SimulationsState all) =>
        all.All.FirstOrDefault(group => !group.PutOff && IsDue(all, group)) ?? all.All.FirstOrDefault(group => IsDue(all, group));

    /// <summary>Whether <paramref name="group"/> is to wake in the pass at hand.</summary>
    private static bool IsDue(SimulationsState all, GroupState group) =>
        !group.SetAside
        && (group.OwedDueMs is not null || group.NextMs <= all.MomentMs || group.Inbox.Any(mail => Arrives(all, mail)));

    private static bool Arrives(SimulationsState all, GroupMail mail) =>
        mail.AtMs < all.MomentMs || (mail.AtMs == all.MomentMs && mail.Pass <= all.Pass);

    /// <summary>
    /// Starts a fresh external settle budget at the current moment when no pass is open and time has not stopped (#12212).
    /// Repeated <c>settle_moment</c> calls from outside a moment count passes from zero again, while groups that keep
    /// answering each other within one <c>settle_moment</c> still stop at <see cref="PassLimit"/>.
    /// </summary>
    public static void BeginExternalSettle(DomainContext context)
    {
        SimulationsState all = StateOf(context);
        long now = context.CalendarMs;
        if (all.MomentMs == now && !all.PassOpen && all.Failure is null && all.PassesForgiven != all.Pass)
        {
            all.PassesForgiven = all.Pass;
            all.Changed();
        }
    }

    /// <summary>Wakes the next group due now. A wake that fails is recorded, and nothing it did is kept.</summary>
    public static void WakeNext(DomainContext context)
    {
        SimulationsState all = StateOf(context);
        long now = context.CalendarMs;
        Enter(all, now);
        CloseFinishedPass(all);
        if (FirstDue(all) is not GroupState group)
        {
            return;
        }

        if (!all.PassOpen && all.Pass - all.PassesForgiven >= PassLimit)
        {
            Fail(context, all, group, now, $"the moment didn't settle in {PassLimit} passes; its groups keep giving each other more to do without letting time move (a reply wakes the group that asked, so a wake that asks again every time never ends)", tooManyPasses: true);
            return;
        }

        all.PassOpen = true;
        Wake(context, all, group, now, mayPutOff: !group.PutOff);
    }

    /// <summary>Counts passes from the start again when time has moved on.</summary>
    private static void Enter(SimulationsState all, long now)
    {
        if (all.MomentMs != now)
        {
            all.MomentMs = now;
            all.Pass = 0;
            all.PassOpen = false;
            all.PassesForgiven = 0;
        }
    }

    private static void CloseFinishedPass(SimulationsState all)
    {
        if (all.PassOpen && FirstDue(all) is null)
        {
            all.PassOpen = false;
            all.Pass++;
        }
    }

    private static void Wake(DomainContext context, SimulationsState all, GroupState group, long now, bool mayPutOff)
    {
        // OrderBy is stable, so what is due at one time stays in the order it was sent.
        List<GroupMail> mail = group.Inbox.Where(entry => Arrives(all, entry)).OrderBy(entry => entry.AtMs).ToList();
        DomainContext scheduled = context.ForScheduledWork(FormattableString.Invariant($"tales.group.{group.Key}.{group.StartedMs}.{group.Wakes}.{now}"));
        GroupWake wake = new(
            scheduled,
            group,
            now,
            group.OwedDueMs ?? now,
            mail.Where(entry => entry.Body is not null).Select(entry => new GroupMessage(entry.AtMs, entry.SentMs, entry.Body!.Value)).ToList(),
            mail.Where(entry => entry.Reply is not null).Select(entry => entry.Reply!).ToList(),
            mail.Where(entry => entry.News is not null).Select(entry => entry.News!).ToList());
        GroupResult result;
        try
        {
            Simulation simulation = Declared(context.Domains, context.Scripts, group.Simulation)
                ?? throw new GroupFailedException($"no loaded module or domain declares {group.Simulation}");
            result = simulation.Wake(wake);
            if (result.NextMs is long next && next <= now)
            {
                throw new GroupFailedException($"it asked to be woken next at {next}, which isn't later than now ({now})");
            }
        }
        catch (GroupFailedException failed)
        {
            Fail(context, all, group, wake.DueMs, failed.Message, tooManyPasses: false);
            return;
        }

        // Also after those already put off, or the last to ask would go before them.
        if (mayPutOff && wake.WaitsForOthers && all.All.Any(other => other != group && IsDue(all, other)))
        {
            group.PutOff = true;
            return;
        }

        JsonElement before = group.State;
        long? planned = group.NextMs;
        bool broughtBack = group.OwedDueMs is not null;
        int pass = all.Pass;
        group.State = result.State;
        group.NextMs = result.NextMs;
        group.SettledMs = now;
        group.OwedDueMs = null;
        group.PutOff = false;
        group.Wakes++;
        group.Inbox.RemoveAll(mail.Contains);
        all.Changed();
        long wakes = group.Wakes;
        int rolls = scheduled.DiceOrNull?.Rolls.Count ?? 0;
        try
        {
            foreach (Action apply in wake.Effects)
            {
                apply();
            }
        }
        finally
        {
            // A request that passed time has already finished this pass and moved on from it.
            if (all.MomentMs == now)
            {
                CloseFinishedPass(all);
            }
        }

        if (all.Trace is Action<GroupTrace> trace)
        {
            List<string> causes = [];
            if (broughtBack)
            {
                causes.Add("brought back");
            }
            else if (planned <= now)
            {
                causes.Add("planned");
            }

            if (wake.Messages.Count > 0)
            {
                causes.Add("message");
            }

            if (wake.Replies.Count > 0)
            {
                causes.Add("reply");
            }

            if (wake.News.Count > 0)
            {
                causes.Add("news");
            }

            trace(new GroupTrace(group.Simulation, group.Id, now, wake.DueMs, pass, string.Join(" and ", causes), wake.Messages, wake.Replies, wake.News, before, group.State, group.NextMs, wakes, rolls, wake.Answers));
        }
    }

    private static void Fail(DomainContext context, SimulationsState all, GroupState group, long due, string cause, bool tooManyPasses)
    {
        all.Failure = new GroupFailure(group.Simulation, group.Id, all.MomentMs, due, cause, tooManyPasses);
        context.Emit(new GroupFailedFact(group.Simulation, group.Id, all.MomentMs, context.CalendarText(all.MomentMs), cause));
    }

    /// <summary>Lets time go on to the failed wake again: the same wake, with the same messages and dice.</summary>
    public static void Retry(SimulationsState all)
    {
        if (all.Failure is { TooManyPasses: true })
        {
            all.PassesForgiven = all.Pass;
        }

        all.Failure = null;
        all.Changed();
    }

    /// <summary>Lets time go on without the group whose wake failed, which keeps its state, its plan and what is sent to it.</summary>
    public static GroupState? SetAside(SimulationsState all)
    {
        if (all.Failure is not GroupFailure failure || all.Find(failure.Simulation, failure.Group) is not GroupState group)
        {
            return null;
        }

        group.SetAside = true;
        group.PutOff = false;
        group.OwedDueMs = failure.DueMs;
        all.Failure = null;
        all.Changed();
        return group;
    }

    /// <summary>Makes a group that was set aside due now, for the wake it still owes; returns why it can't, or null.</summary>
    public static string? BringBack(SimulationsState all, string simulation, string id)
    {
        if (all.Find(simulation, id) is not GroupState group)
        {
            return NoGroup(simulation, id);
        }

        if (!group.SetAside)
        {
            return $"{simulation} \"{id}\" isn't set aside.";
        }

        group.SetAside = false;
        all.Changed();
        return null;
    }
}
