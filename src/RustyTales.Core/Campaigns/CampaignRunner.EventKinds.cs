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
                facts.Add(new TextFact(json.GetProperty("text").GetString()!));
                return Chain.Next(evt, "$.next");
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

    internal void MovePartyToArea(Definition area, string entryName, DiceRoller dice, List<PlayFact> facts)
    {
        Definition previousArea = _state.Area;
        ClearPresentation();
        GridExploration.PlaceAt(_state, area, area.Json.GetProperty("entries").GetProperty(entryName));
        Board.HandleAreaTransition(previousArea, area, _state.X, _state.Y, facts);
        Actors.SnapScheduled(_state.Area);
        Domains.Systemic.SystemicDomain.InitializeCurrentArea(this);
        if (Grid.CellFlag(_state.Area, _state.X, _state.Y, "spinner"))
        {
            _state.Facing = (Facing)(dice.Roll(1, 4) - 1);
        }

        facts.Add(new ArrivedFact(area.Name, _state.X, _state.Y, _state.Facing));
        SyncTactics(dice, facts);
        if (Grid.CellFlag(_state.Area, _state.X, _state.Y, "antimagic"))
        {
            Upkeep.DispelAntiMagicConditions(facts);
        }

        Puzzles.SyncWeightedTriggers(previousArea, dice, facts);
        if (_state.Area != previousArea)
        {
            Puzzles.SyncWeightedTriggers(_state.Area, dice, facts);
        }

        RaiseAreaEntered(previousArea.QualifiedId, entryName, dice, facts);
    }
}
