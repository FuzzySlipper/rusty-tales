using RustyTales.Core.Campaigns;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

/// <summary>An area's periodic step events and floor triggers (<see cref="FeaturesDomain"/>), over a running campaign.</summary>
public sealed class StepEvents(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    /// <summary>Runs periodic <c>step_events</c> declared on the current area and campaign.</summary>
    internal bool RunPeriodicStepEvents(DiceRoller dice, List<PlayFact> facts)
    {
        if (State.ElapsedSteps <= 0 || State.Ended || runner.IsAwaitingInput())
        {
            return false;
        }

        bool ran = RunPeriodicStepEventsOn(State.Area, dice, facts);
        if (!State.Ended && !runner.IsAwaitingInput())
        {
            ran |= RunPeriodicStepEventsOn(State.Campaign, dice, facts);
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
            if (State.Ended || runner.IsAwaitingInput())
            {
                break;
            }

            string path = $"$.step_events[{index}]";
            int every = entry.GetProperty("every").GetInt32();
            if (State.ElapsedSteps % every == 0
                && (!entry.TryGetProperty("when", out _) || runner.IsTrue(owner, $"{path}.when")))
            {
                runner.Chain.Run(Rules.Reference(owner, $"{path}.event"), dice, facts);
                ran = true;
            }

            index++;
        }

        return ran;
    }

    /// <summary>Checks puzzle-room floor <c>triggers</c> declared on the current area at the party's coordinates.</summary>
    internal bool TriggerAreaFloorTriggers(DiceRoller dice, List<PlayFact> facts)
    {
        if (State.Ended || runner.IsAwaitingInput() || !State.Area.Json.TryGetProperty("triggers", out JsonElement triggers))
        {
            return false;
        }

        Definition area = State.Area;
        int px = State.X;
        int py = State.Y;
        string facingName = Facings.Name(State.Facing);
        bool ranEvent = false;

        int index = 0;
        foreach (JsonElement trigger in triggers.EnumerateArray())
        {
            if (State.Ended || runner.IsAwaitingInput() || State.Area != area || State.X != px || State.Y != py)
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

            if (trigger.TryGetProperty("when", out _) && !runner.IsTrue(area, $"{path}.when"))
            {
                index++;
                continue;
            }

            bool once = !trigger.TryGetProperty("once", out JsonElement onceEl) || onceEl.GetBoolean();
            if (once)
            {
                string key = $"{area.QualifiedId}@trigger:{index}";
                if (!State.Fired.Add(key))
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
            runner.Doors.OpenByEvent(area, doorEl.GetString()!, facts);
        }

        runner.Puzzles.ApplyTriggerCellChanges(area, trigger, dice, facts);

        if (trigger.TryGetProperty("set", out JsonElement setMap))
        {
            foreach (JsonProperty prop in setMap.EnumerateObject())
            {
                string valuePath = $"{path}.set.{prop.Name}";
                Definition variable = Rules.Reference(area, valuePath);
                Value value = runner.Evaluate(area, valuePath, dice);
                bool areaScoped = variable.Json.TryGetProperty("scope", out JsonElement scope) && scope.GetString() == "area";
                if (areaScoped)
                {
                    State.ValuesFor(area)[variable.Id] = value;
                }
                else
                {
                    State.Variables[variable.Id] = value;
                }

                facts.Add(new VariableFact(variable.Id, value));
            }
        }

        if (trigger.TryGetProperty("event", out _))
        {
            runner.Chain.Run(Rules.Reference(area, $"{path}.event"), dice, facts);
            return true;
        }

        return false;
    }
}
