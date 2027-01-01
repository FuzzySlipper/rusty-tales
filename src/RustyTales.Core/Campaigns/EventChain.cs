using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Campaigns;

/// <summary>
/// Runs an event chain: each event in turn, from one to the next, until one
/// waits for the player, the chain ends or the adventure does. It shows each
/// event's media and raises the campaign-event hook, runs the kinds domains
/// register, and leaves the built-in kinds to the runner. Events queued while
/// something waits run once nothing does.
/// </summary>
public sealed class EventChain(CampaignRunner runner)
{
    private const int MaxChainLength = 10_000;

    private int _activeRunDepth;
    private int _activeRunSteps;
    private int _unwindFloor;

    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    /// <summary>Whether there are queued events, active member-loop frames, or saved subroutine return frames waiting to resume.</summary>
    internal bool HasContinuations => State.PendingEvents.Count > 0 || State.CallStack.Count > 0 || State.MemberLoops.Count > 0;

    /// <summary>Bottom call-stack index that the active <see cref="Run"/> may unwind to.</summary>
    internal int UnwindFloor => _unwindFloor;

    /// <summary>Runs the queued events and resumes any saved call-stack continuations while nothing waits and the adventure goes on.</summary>
    internal void RunQueued(DiceRoller dice, List<PlayFact> facts)
    {
        while (!State.Ended && !runner.NeedsPlayer() && HasContinuations)
        {
            // A queued subroutine call waits until any active CallStack frames from the previous
            // wait finish unwinding, even when that wait ended without a next event (R12266-2).
            if (State.PendingEvents.Count > 0 && (State.CallStack.Count == 0 || !State.PendingEvents[0].IsCall))
            {
                PendingEvent queued = State.PendingEvents[0];
                State.PendingEvents.RemoveAt(0);
                if (queued.ReturnNext is Definition returnNext)
                {
                    State.CallStack.Add(returnNext);
                }

                runner.Separately(() => Run(queued.Event, dice, facts, drainQueueBeforeUnwind: !queued.IsCall));
            }
            else if (State.MemberLoops.Count > 0 && State.CallStack.Count <= State.MemberLoops[^1].CallStackFloor)
            {
                if (runner.AdvanceMemberLoop() is Definition loopNext)
                {
                    runner.Separately(() => Run(loopNext, dice, facts));
                }
            }
            else if (State.CallStack.Count > 0)
            {
                int top = State.CallStack.Count - 1;
                Definition next = State.CallStack[top];
                State.CallStack.RemoveAt(top);
                runner.Separately(() => Run(next, dice, facts));
            }
        }
    }

    /// <summary>Runs events from <paramref name="start"/> until one waits for a choice, the chain ends, or the adventure does.</summary>
    internal void Run(Definition start, DiceRoller dice, List<PlayFact> facts, bool drainQueueBeforeUnwind = false)
    {
        if (_activeRunDepth == 0)
        {
            _activeRunSteps = 0;
        }

        _activeRunDepth++;
        int previousFloor = _unwindFloor;
        _unwindFloor = _activeRunDepth == 1 ? 0 : State.CallStack.Count;
        try
        {
            Definition? current = start;
            while (current is not null && !State.Ended)
            {
                if (++_activeRunSteps > MaxChainLength)
                {
                    throw new RuleFailure(new ModuleDiagnostic("event.loop", $"The event chain ran {MaxChainLength} events without stopping; events loop back on each other without a menu or an end.", current.Module, current.File, "$"));
                }

                if (runner.Fights.Playing && current.Json.GetProperty("kind").GetString() != "effect")
                {
                    // The party is in a fight: what the world does to it lands now, and what it has to say waits for the end.
                    if (!State.PendingEvents.Any(entry => entry.Event == current && entry.ReturnNext is null))
                    {
                        State.PendingEvents.Add(new PendingEvent(current));
                    }

                    return;
                }

                if (runner.AfterActivity(current))
                {
                    return;
                }

                current = Step(current, dice, facts);
                while (current is null && !State.Ended && !runner.NeedsPlayer())
                {
                    if (drainQueueBeforeUnwind && State.PendingEvents.Count > 0)
                    {
                        break;
                    }

                    if (State.MemberLoops.Count > 0 && State.CallStack.Count <= State.MemberLoops[^1].CallStackFloor)
                    {
                        current = runner.AdvanceMemberLoop();
                        continue;
                    }

                    if (State.CallStack.Count > _unwindFloor)
                    {
                        int top = State.CallStack.Count - 1;
                        current = State.CallStack[top];
                        State.CallStack.RemoveAt(top);
                        continue;
                    }

                    break;
                }
            }
        }
        finally
        {
            _unwindFloor = previousFloor;
            _activeRunDepth--;
            if (_activeRunDepth == 0)
            {
                _activeRunSteps = 0;
            }
        }
    }

    /// <summary>Shows or clears the event's picture, plays its sound and starts its music, as it begins.</summary>
    private void Present(Definition evt, List<PlayFact> facts)
    {
        bool clearPicture = string.Equals(evt.Json.GetProperty("kind").GetString(), "picture", StringComparison.Ordinal)
            && evt.Json.TryGetProperty("clear", out JsonElement clearEl)
            && clearEl.ValueKind == JsonValueKind.True;
        Definition? picture = evt.Json.TryGetProperty("picture", out _) ? Rules.Reference(evt, "$.picture") : null;
        Definition? sound = evt.Json.TryGetProperty("sound", out _) ? Rules.Reference(evt, "$.sound") : null;
        Definition? music = evt.Json.TryGetProperty("music", out _) ? Rules.Reference(evt, "$.music") : null;
        if (!clearPicture && picture is null && sound is null && music is null)
        {
            return;
        }

        if (clearPicture)
        {
            State.Picture = null;
        }
        else if (picture is not null)
        {
            State.Picture = picture;
        }

        State.Music = music ?? State.Music;
        facts.Add(new MediaFact(picture, sound, music, clearPicture));
    }

    /// <summary>Runs one event and returns the next, or null when the chain stops here.</summary>
    private Definition? Step(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        if (OpeningHoursSchedule.TryRead(evt.Json) is OpeningHoursSchedule schedule)
        {
            (bool isOpen, string? closedMessage) = schedule.Check(runner.CurrentDate);
            if (!isOpen)
            {
                if (schedule.ClosedEventPath is string closedEventPath)
                {
                    return Rules.Reference(evt, closedEventPath);
                }

                facts.Add(new RefusedFact(closedMessage!));
                return null;
            }
        }

        Present(evt, facts);
        string kind = evt.Json.GetProperty("kind").GetString()!;
        CampaignContext context = new(runner, dice, facts);
        context.Raise(RpgHooks.CampaignEvent, new CampaignEventRaised(evt.QualifiedId, kind, runner.TriggerCellX, runner.TriggerCellY));
        if (Rules.Domains.FindKind("event", kind) is { Run: { } run })
        {
            return (Definition?)run(context, evt);
        }

        return runner.RunBuiltInEvent(evt, kind, dice, facts);
    }

    /// <summary>The event <paramref name="owner"/> names at <paramref name="path"/>, or null when it names none.</summary>
    internal Definition? Next(Definition owner, string path)
    {
        return owner.Json.TryGetProperty(path[2..], out _) ? Rules.Reference(owner, path) : null;
    }
}
