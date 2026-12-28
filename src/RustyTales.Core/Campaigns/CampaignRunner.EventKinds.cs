using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    /// <summary>
    /// Runs one of the built-in event kinds (text, perception, ask, set,
    /// branch, teleport, treasure, and the end) and returns the
    /// next event, or null when the chain stops here. <see cref="EventChain"/>
    /// runs the kinds a domain registers itself.
    /// </summary>
    internal Definition? RunBuiltInEvent(Definition evt, string kind, DiceRoller dice, List<PlayFact> facts)
    {
        JsonElement json = evt.Json;
        switch (kind)
        {
            case "text":
                _state.ViewEvent = json.TryGetProperty("views", out JsonElement views)
                    && views.ValueKind == JsonValueKind.Array
                    && views.GetArrayLength() > 0
                    ? evt
                    : null;
                _state.ViewedCharacter = null;
                string? messageId = json.TryGetProperty("message_id", out JsonElement msgIdEl) && msgIdEl.ValueKind == JsonValueKind.String
                    ? msgIdEl.GetString()
                    : null;
                bool pageWait = json.TryGetProperty("page_wait", out JsonElement pageWaitEl) && pageWaitEl.ValueKind == JsonValueKind.True;
                facts.Add(new TextFact(json.GetProperty("text").GetString()!, messageId, pageWait));
                Definition? nextText = Chain.Next(evt, "$.next");
                if (PauseOnPageWait && pageWait)
                {
                    _awaitingPageWait = true;
                    _pendingPageWaitNext = nextText;
                    return null;
                }

                return nextText;
            case "perception":
                ResolvePerception(evt, dice, facts);
                return Chain.Next(evt, "$.next");
            case "set":
                SetVariable(_rules.Reference(evt, "$.variable"), Evaluate(evt, "$.value", dice), facts);
                return Chain.Next(evt, "$.next");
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

                return Chain.Next(evt, "$.otherwise");
            case "teleport":
                Definition area = json.TryGetProperty("generator", out _) ? AreaGeneration.GeneratedArea(evt, dice) : _rules.Reference(evt, "$.area");
                MovePartyToArea(area, json.GetProperty("entry").GetString()!, dice, facts);
                return Chain.Next(evt, "$.next");
            case "call":
                if (Chain.Next(evt, "$.next") is Definition returnNext)
                {
                    _state.CallStack.Add(returnNext);
                }

                return _rules.Reference(evt, "$.event");
            case "return":
                if (_state.CallStack.Count > Chain.UnwindFloor)
                {
                    int top = _state.CallStack.Count - 1;
                    Definition resumed = _state.CallStack[top];
                    _state.CallStack.RemoveAt(top);
                    return resumed;
                }

                return null;
            case "picture":
                return Chain.Next(evt, "$.next");
            case "end":
                string endText = json.GetProperty("text").GetString()!;
                _state.Ended = true;
                _state.EndedText = endText;
                facts.Add(new EndedFact(endText));
                return null;
            default:
                throw new InvalidOperationException($"Unhandled built-in event kind '{kind}' on {evt.QualifiedId}.");
        }
    }

    /// <summary>
    /// Moves the party to a named entry. <paramref name="facing"/> overrides the entry's own; without
    /// <paramref name="carry"/> (a wiped or respawned party) whatever it had attached stays behind.
    /// </summary>
    internal void MovePartyToArea(
        Definition area,
        string entryName,
        DiceRoller dice,
        List<PlayFact> facts,
        Facing? facing = null,
        bool carry = true)
    {
        Definition previousArea = _state.Area;
        GridExploration.PlaceAt(_state, area, area.Json.GetProperty("entries").GetProperty(entryName));
        if (facing is Facing turned)
        {
            GridExploration.Face(_state, turned);
        }

        ArriveFrom(previousArea, entryName, carry, dice, facts);
    }

    /// <summary>Moves the party to a cell with no entry of its own: a teleport's or a pit's landing, or across a sector's edge.</summary>
    internal void MovePartyToCell(Definition area, int x, int y, Facing facing, DiceRoller dice, List<PlayFact> facts)
    {
        Definition previousArea = _state.Area;
        GridExploration.PlaceAt(_state, area, x, y, facing);
        ArriveFrom(previousArea, "", carry: true, dice, facts);
    }

    /// <summary>Everything that follows from the party standing somewhere it didn't walk to, whichever way it got there.</summary>
    private void ArriveFrom(Definition previousArea, string entryName, bool carry, DiceRoller dice, List<PlayFact> facts)
    {
        Definition area = _state.Area;
        ContinuousWorldDomain.RefreshInitialGrounded(this);
        ClearPresentation();
        Board.HandleRelocation(previousArea, area, _state.X, _state.Y, carry, facts);
        Actors.SnapScheduled(area);
        Domains.Systemic.SystemicDomain.InitializeCurrentArea(this);
        if (Grid.CellFlag(area, _state.X, _state.Y, "spinner"))
        {
            GridExploration.Face(_state, (Facing)(dice.Roll(1, 4) - 1));
        }

        facts.Add(new ArrivedFact(area.Name, _state.X, _state.Y, _state.Facing));
        Claims.PlayerArrives(previousArea.QualifiedId, dice, facts);
        if (_state.Area != area)
        {
            // Whoever is here sent the party on, and it has arrived there.
            return;
        }

        SyncTactics(dice, facts);
        Lighting.RecordExploredCells();
        if (Grid.CellFlag(area, _state.X, _state.Y, "antimagic"))
        {
            Upkeep.DispelAntiMagicConditions(dice, facts);
        }

        Puzzles.SyncWeightedTriggers(previousArea, dice, facts);
        if (_state.Area != previousArea)
        {
            Puzzles.SyncWeightedTriggers(_state.Area, dice, facts);
        }

        if (area != previousArea || entryName.Length > 0)
        {
            RaiseAreaEntered(previousArea.QualifiedId, entryName, dice, facts);
        }
    }
}
