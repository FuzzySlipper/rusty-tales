using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    /// <summary>Runs periodic <c>step_events</c> declared on the current area and campaign.</summary>
    internal bool RunPeriodicStepEvents(DiceRoller dice, List<PlayFact> facts)
    {
        if (_state.ElapsedSteps <= 0 || _state.Ended || IsAwaitingInput())
        {
            return false;
        }

        bool ran = RunPeriodicStepEventsOn(_state.Area, dice, facts);
        if (!_state.Ended && !IsAwaitingInput())
        {
            ran |= RunPeriodicStepEventsOn(_state.Campaign, dice, facts);
        }

        return ran;
    }

    private bool RunPeriodicStepEventsOn(Definition owner, DiceRoller dice, List<PlayFact> facts)
    {
        if (!owner.Json.TryGetProperty("step_events", out JsonElement stepEvents))
        {
            return false;
        }

        bool ran = false;
        int index = 0;
        foreach (JsonElement entry in stepEvents.EnumerateArray())
        {
            if (_state.Ended || IsAwaitingInput())
            {
                break;
            }

            string path = $"$.step_events[{index}]";
            int every = entry.GetProperty("every").GetInt32();
            if (_state.ElapsedSteps % every == 0
                && (!entry.TryGetProperty("when", out _) || IsTrue(owner, $"{path}.when")))
            {
                Chain.Run(_rules.Reference(owner, $"{path}.event"), dice, facts);
                ran = true;
            }

            index++;
        }

        return ran;
    }

    /// <summary>Checks puzzle-room floor <c>triggers</c> declared on the current area at the party's coordinates.</summary>
    internal bool TriggerAreaFloorTriggers(DiceRoller dice, List<PlayFact> facts)
    {
        if (_state.Ended || IsAwaitingInput() || !_state.Area.Json.TryGetProperty("triggers", out JsonElement triggers))
        {
            return false;
        }

        Definition area = _state.Area;
        int px = _state.X;
        int py = _state.Y;
        string facingName = Facings.Name(_state.Facing);
        bool ranEvent = false;

        int index = 0;
        foreach (JsonElement trigger in triggers.EnumerateArray())
        {
            if (_state.Ended || IsAwaitingInput() || _state.Area != area || _state.X != px || _state.Y != py)
            {
                break;
            }

            if ((trigger.TryGetProperty("interact", out JsonElement interactEl) && interactEl.GetBoolean())
                || (trigger.TryGetProperty("weight_triggered", out JsonElement weightEl) && weightEl.GetBoolean()))
            {
                index++;
                continue;
            }

            string path = $"$.triggers[{index}]";
            JsonElement at = trigger.GetProperty("at");
            if (at[0].GetInt32() != px || at[1].GetInt32() != py)
            {
                index++;
                continue;
            }

            if (trigger.TryGetProperty("facing", out JsonElement trigFacing) && trigFacing.GetString() != facingName)
            {
                index++;
                continue;
            }

            if (trigger.TryGetProperty("when", out _) && !IsTrue(area, $"{path}.when"))
            {
                index++;
                continue;
            }

            bool once = !trigger.TryGetProperty("once", out JsonElement onceEl) || onceEl.GetBoolean();
            if (once)
            {
                string key = $"{area.QualifiedId}@trigger:{index}";
                if (!_state.Fired.Add(key))
                {
                    index++;
                    continue;
                }
            }

            if (ApplyFloorTrigger(area, trigger, path, dice, facts))
            {
                ranEvent = true;
            }

            index++;
        }

        return ranEvent;
    }

    internal bool ApplyFloorTrigger(Definition area, JsonElement trigger, string path, DiceRoller dice, List<PlayFact> facts)
    {
        if (trigger.TryGetProperty("text", out JsonElement textEl))
        {
            facts.Add(new TextFact(textEl.GetString()!));
        }

        if (trigger.TryGetProperty("open", out JsonElement doorEl))
        {
            Doors.OpenByEvent(area, doorEl.GetString()!, facts);
        }

        Puzzles.ApplyTriggerCellChanges(area, trigger);

        if (trigger.TryGetProperty("set", out JsonElement setMap))
        {
            foreach (JsonProperty prop in setMap.EnumerateObject())
            {
                string valuePath = $"{path}.set.{prop.Name}";
                Definition variable = _rules.Reference(area, valuePath);
                Value value = Evaluate(area, valuePath, dice);
                bool areaScoped = variable.Json.TryGetProperty("scope", out JsonElement scope) && scope.GetString() == "area";
                if (areaScoped)
                {
                    _state.ValuesFor(area)[variable.Id] = value;
                }
                else
                {
                    _state.Variables[variable.Id] = value;
                }

                facts.Add(new VariableFact(variable.Id, value));
            }
        }

        if (trigger.TryGetProperty("event", out _))
        {
            Chain.Run(_rules.Reference(area, $"{path}.event"), dice, facts);
            return true;
        }

        return false;
    }
}
