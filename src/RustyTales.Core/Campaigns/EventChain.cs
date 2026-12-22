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

    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    /// <summary>Runs the queued events, in order, while nothing waits and the adventure goes on.</summary>
    internal void RunQueued(DiceRoller dice, List<PlayFact> facts)
    {
        while (!State.Ended && !runner.NeedsPlayer() && State.PendingEvents.Count > 0)
        {
            Definition next = State.PendingEvents[0];
            State.PendingEvents.RemoveAt(0);
            runner.Separately(() => Run(next, dice, facts));
        }
    }

    /// <summary>Runs events from <paramref name="start"/> until one waits for a choice, the chain ends, or the adventure does.</summary>
    internal void Run(Definition start, DiceRoller dice, List<PlayFact> facts)
    {
        if (_activeRunDepth == 0)
        {
            _activeRunSteps = 0;
        }

        _activeRunDepth++;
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
                    if (!State.PendingEvents.Contains(current))
                    {
                        State.PendingEvents.Add(current);
                    }

                    return;
                }

                if (runner.AfterActivity(current))
                {
                    return;
                }

                current = Step(current, dice, facts);
            }
        }
        finally
        {
            _activeRunDepth--;
            if (_activeRunDepth == 0)
            {
                _activeRunSteps = 0;
            }
        }
    }

    /// <summary>Shows the event's picture, plays its sound and starts its music, as it begins.</summary>
    private void Present(Definition evt, List<PlayFact> facts)
    {
        Definition? picture = evt.Json.TryGetProperty("picture", out _) ? Rules.Reference(evt, "$.picture") : null;
        Definition? sound = evt.Json.TryGetProperty("sound", out _) ? Rules.Reference(evt, "$.sound") : null;
        Definition? music = evt.Json.TryGetProperty("music", out _) ? Rules.Reference(evt, "$.music") : null;
        if (picture is null && sound is null && music is null)
        {
            return;
        }

        State.Picture = picture ?? State.Picture;
        State.Music = music ?? State.Music;
        facts.Add(new MediaFact(picture, sound, music));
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
