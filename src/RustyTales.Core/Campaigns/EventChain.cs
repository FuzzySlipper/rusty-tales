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

public sealed partial class CampaignRunner
{
    private const int MaxChainLength = 10_000;

    internal void DrainPendingEvents(DiceRoller dice, List<PlayFact> facts)
    {
        while (!_state.Ended && !IsAwaitingInput() && _state.PendingEvents.Count > 0)
        {
            Definition next = _state.PendingEvents[0];
            _state.PendingEvents.RemoveAt(0);
            RunChain(next, dice, facts);
        }
    }

    /// <summary>Runs events from <paramref name="start"/> until one waits for a choice, the chain ends, or the adventure does.</summary>
    internal void RunChain(Definition start, DiceRoller dice, List<PlayFact> facts)
    {
        Definition? current = start;
        int steps = 0;
        while (current is not null && !_state.Ended)
        {
            if (++steps > MaxChainLength)
            {
                throw new RuleFailure(new ModuleDiagnostic("event.loop", $"The event chain ran {MaxChainLength} events without stopping; events loop back on each other without a menu or an end.", current.Module, current.File, "$"));
            }

            current = Run(current, dice, facts);
        }
    }

    /// <summary>Shows the event's picture, plays its sound and starts its music, as it begins.</summary>
    private void Present(Definition evt, List<PlayFact> facts)
    {
        Definition? picture = evt.Json.TryGetProperty("picture", out _) ? _rules.Reference(evt, "$.picture") : null;
        Definition? sound = evt.Json.TryGetProperty("sound", out _) ? _rules.Reference(evt, "$.sound") : null;
        Definition? music = evt.Json.TryGetProperty("music", out _) ? _rules.Reference(evt, "$.music") : null;
        if (picture is null && sound is null && music is null)
        {
            return;
        }

        _state.Picture = picture ?? _state.Picture;
        _state.Music = music ?? _state.Music;
        facts.Add(new MediaFact(picture, sound, music));
    }

    /// <summary>Runs one event and returns the next, or null when the chain stops here.</summary>
    private Definition? Run(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        JsonElement json = evt.Json;
        Present(evt, facts);
        string kind = json.GetProperty("kind").GetString()!;
        new CampaignContext(this, dice, facts).Raise(RpgHooks.CampaignEvent, new CampaignEventRaised(evt.QualifiedId, kind));

        switch (kind)
        {
            case "text":
                _state.ViewEvent = json.TryGetProperty("views", out JsonElement views)
                    && views.ValueKind == JsonValueKind.Array
                    && views.GetArrayLength() > 0
                    ? evt
                    : null;
                _state.ViewedCharacter = null;
                facts.Add(new TextFact(json.GetProperty("text").GetString()!));
                return Next(evt, "$.next");
            case "perception":
                ResolvePerception(evt, dice, facts);
                return Next(evt, "$.next");
            case "ask":
                OpenAsk(evt, facts);
                return null;
            case "set":
                SetVariable(_rules.Reference(evt, "$.variable"), Evaluate(evt, "$.value", dice), facts);
                return Next(evt, "$.next");
            case "move_actor":
                return MoveActorByEvent(evt);
            case "branch":
                int index = 0;
                foreach (JsonElement _ in json.GetProperty("branches").EnumerateArray())
                {
                    if (Evaluate(evt, $"$.branches[{index}].when", dice).Boolean)
                    {
                        return _rules.Reference(evt, $"$.branches[{index}].next");
                    }

                    index++;
                }

                return Next(evt, "$.otherwise");
            case "teleport":
                Definition previousArea = _state.Area;
                Definition area = json.TryGetProperty("generator", out _) ? GeneratedArea(evt, dice) : _rules.Reference(evt, "$.area");
                ClearPresentation();
                PlaceAt(_state, area, area.Json.GetProperty("entries").GetProperty(json.GetProperty("entry").GetString()!));
                SnapScheduledActors(_state.Area);
                InitializeHostileActors(_state.Area, dice);
                if (CellFlag(_state.Area, _state.X, _state.Y, "spinner"))
                {
                    _state.Facing = (Facing)(dice.Roll(1, 4) - 1);
                }

                facts.Add(new ArrivedFact(area.Name, _state.X, _state.Y, _state.Facing));
                if (CellFlag(_state.Area, _state.X, _state.Y, "antimagic"))
                {
                    DispelAntiMagicConditions(facts);
                }

                Puzzles.SyncWeightedTriggers(previousArea, dice, facts);
                if (_state.Area != previousArea)
                {
                    Puzzles.SyncWeightedTriggers(_state.Area, dice, facts);
                }

                return Next(evt, "$.next");
            case "treasure":
                return Treasure(evt, dice, facts);
            case string registered when _rules.Domains.FindKind("event", registered) is { Run: { } run }:
                return (Definition?)run(Context(dice, facts), evt);
            default:
                _state.Ended = true;
                facts.Add(new EndedFact(json.GetProperty("text").GetString()!));
                return null;
        }
    }

    internal Definition? Next(Definition owner, string path)
    {
        return owner.Json.TryGetProperty(path[2..], out _) ? _rules.Reference(owner, path) : null;
    }
}
