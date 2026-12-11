using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    /// <summary>
    /// Runs one of the built-in event kinds (text, perception, ask, set,
    /// move_actor, branch, teleport, treasure, and the end) and returns the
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
            case "ask":
                OpenAsk(evt, facts);
                return null;
            case "set":
                SetVariable(_rules.Reference(evt, "$.variable"), Evaluate(evt, "$.value", dice), facts);
                return Chain.Next(evt, "$.next");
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

                return Chain.Next(evt, "$.otherwise");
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

                return Chain.Next(evt, "$.next");
            case "treasure":
                return Treasure(evt, dice, facts);
            default:
                _state.Ended = true;
                facts.Add(new EndedFact(json.GetProperty("text").GetString()!));
                return null;
        }
    }
}
