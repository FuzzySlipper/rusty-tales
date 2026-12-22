using RustyTales.Core.Campaigns;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

/// <summary>A rest event run over the party: timed periods under a resting policy, wandering and ambush interruptions, and recovery.</summary>
public sealed class Resting(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    internal Definition? Rest(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        JsonElement json = evt.Json;
        if (json.TryGetProperty("resting", out _) && runner.TimeRefusal is string refusal)
        {
            facts.Add(new RefusedFact(refusal));
            return null;
        }

        if (IsRestBlockedByHostiles(json, out string unsafeReason))
        {
            facts.Add(new RefusedFact(unsafeReason));
            return null;
        }

        facts.Add(new TextFact(json.GetProperty("text").GetString()!));
        decimal elapsedDays = 0m;
        decimal elapsedHoursTotal = 0m;
        if (json.TryGetProperty("resting", out _))
        {
            Definition policy = Rules.Reference(evt, "$.resting");
            string unit = policy.Json.GetProperty("unit").GetString()!;
            int unitMinutes = unit == "minutes" && policy.Json.TryGetProperty("unit_minutes", out JsonElement unitMinEl)
                ? Math.Max(1, unitMinEl.GetInt32())
                : 1;
            CalendarConfig calendar = runner.Calendar;
            long? tickMs = unit switch
            {
                "minutes" => checked((long)unitMinutes * calendar.MsPerMinute),
                "hours" when calendar.Declared => calendar.MsPerHour,
                "rounds" when calendar.Declared => (long)decimal.Round(Rules.Reference(policy, "$.combat").Json.GetProperty("round_seconds").GetDecimal() * 1000m, MidpointRounding.AwayFromZero),
                _ => null,
            };
            decimal days = tickMs is long ms
                ? calendar.GameMsToDays(ms)
                : unit switch
                {
                    "hours" => 1m / 24m,
                    "rounds" => Rules.Reference(policy, "$.combat").Json.GetProperty("round_seconds").GetDecimal() / 86400m,
                    _ => 1m,
                };
            int checkEvery = json.TryGetProperty("check_every", out JsonElement evtCheckEl)
                ? Math.Max(1, evtCheckEl.GetInt32())
                : (policy.Json.TryGetProperty("check_every", out JsonElement polCheckEl)
                    ? Math.Max(1, polCheckEl.GetInt32())
                    : 1);
            bool advanceRoaming = json.TryGetProperty("advance_roaming", out JsonElement evtRoamEl)
                ? evtRoamEl.GetBoolean()
                : (!policy.Json.TryGetProperty("advance_roaming", out JsonElement polRoamEl) || polRoamEl.GetBoolean());
            int periods = json.GetProperty("periods").GetInt32();
            string unitLabel = unit == "minutes" && unitMinutes > 1 ? $"{unitMinutes} minutes" : unit;
            long elapsedMs = 0L;
            long periodEndsMs = State.Time.GameMs;
            for (int period = 0; period < periods; period++)
            {
                CampaignRunner.Located(evt, "$.periods", () =>
                {
                    long periodMs = tickMs ?? calendar.DaysToGameMs(days);
                    if (!advanceRoaming)
                    {
                        // After a failed wake the clock stands still here, and each period's time follows the last one's.
                        periodEndsMs = Math.Max(periodEndsMs, State.Time.GameMs) + periodMs;
                        runner.Actors.HoldRoamingTurnsUntil(periodEndsMs);
                    }

                    runner.JumpTime(periodMs, "rest", dice, facts, emitFact: false);
                    return true;
                });

                if (tickMs is long addedMs)
                {
                    elapsedMs = checked(elapsedMs + addedMs);
                    elapsedDays = calendar.GameMsToDays(elapsedMs);
                }
                else
                {
                    elapsedDays += days;
                }

                decimal elapsedHours = tickMs is not null
                    ? (decimal)elapsedMs / calendar.MsPerHour
                    : elapsedDays * calendar.HoursPerDay;
                elapsedHoursTotal = elapsedHours;
                int tickNum = period + 1;
                bool isCheckTick = checkEvery <= 1 || tickNum % checkEvery == 0;

                // If a clock jump handler or timer opened combat or a modal interaction, stop rest immediately (R12005-1).
                if (State.Ended || State.PendingCombat is not null || runner.IsAwaitingInput())
                {
                    RaiseRestCompleted(elapsedHoursTotal, interrupted: true, dice, facts);
                    return null;
                }

                // Ask rest.tick hook so rulesets can run custom world turns, roaming ticks,
                // periodic encounter checks, safe-cell logic, aging, or auto-rest completion.
                bool tickClaimed = Rules.Domains.TryAsk(
                    Sdk.RpgHooks.RestTick,
                    new CampaignContext(runner, dice, facts),
                    new Sdk.RestTickQuery(
                        evt.QualifiedId,
                        policy.QualifiedId,
                        State.Area.QualifiedId,
                        State.X,
                        State.Y,
                        tickNum,
                        periods,
                        unit,
                        elapsedHours,
                        isCheckTick),
                    out Sdk.RestTickAnswer? tickAnswer);
                if (State.Ended || State.PendingCombat is not null || runner.IsAwaitingInput())
                {
                    RaiseRestCompleted(elapsedHoursTotal, interrupted: true, dice, facts);
                    return null;
                }

                if (tickClaimed && tickAnswer is null)
                {
                    // The hook failed partway through the tick, so the rest is broken off.
                    RaiseRestCompleted(elapsedHoursTotal, interrupted: true, dice, facts);
                    return null;
                }

                if (!string.IsNullOrWhiteSpace(tickAnswer?.Action))
                {
                    string directive = tickAnswer.Action.Trim();
                    if (string.Equals(directive, "interrupt", StringComparison.OrdinalIgnoreCase))
                    {
                        RaiseRestCompleted(elapsedHoursTotal, interrupted: true, dice, facts);
                        return null;
                    }

                    if (string.Equals(directive, "complete", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

                    if (!string.Equals(directive, "continue", StringComparison.OrdinalIgnoreCase))
                    {
                        RaiseRestCompleted(elapsedHoursTotal, interrupted: true, dice, facts);
                        return Rules.Find(DefinitionTypes.Event, directive, out _);
                    }
                }

                int before = dice.Rolls.Count;
                bool interrupted = isCheckTick
                    && json.TryGetProperty("wandering", out _)
                    && CampaignRunner.Located(evt, "$.wandering.when", () => runner.Evaluate(evt, "$.wandering.when", dice).Boolean);
                facts.Add(new TextFact($"Rest period {tickNum}/{periods} ({unitLabel}); campaign time: {CampaignRunner.Fact(Math.Round(State.ElapsedDays, 2))} days{(interrupted ? "; interrupted by a wandering encounter" : "")}.") { Rolls = dice.Rolls.Skip(before).ToList() });
                if (interrupted)
                {
                    RaiseRestCompleted(elapsedHoursTotal, interrupted: true, dice, facts);
                    // Use the same campaign combat event and outcome chains; the rest's next is not taken.
                    return Rules.Reference(evt, "$.wandering.event");
                }

                if (isCheckTick && TryRestAmbush(evt, dice, facts, out Definition? ambushNext))
                {
                    RaiseRestCompleted(elapsedHoursTotal, interrupted: true, dice, facts);
                    return ambushNext;
                }

                Recover(policy, dice, facts);
            }
        }
        else if (TryRestAmbush(evt, dice, facts, out Definition? immediateAmbushNext))
        {
            RaiseRestCompleted(elapsedHoursTotal, interrupted: true, dice, facts);
            return immediateAmbushNext;
        }

        Evaluator evaluator = new(Rules, null);
        for (int index = 0; index < json.GetProperty("tracks").GetArrayLength(); index++)
        {
            Definition track = Rules.Reference(evt, $"$.tracks[{index}]");
            foreach (Character character in State.Party)
            {
                Creature creature = character.ToCreature();
                CampaignRunner.Located(track, "$", () =>
                {
                    if (evaluator.KnownTrackMax(creature, track) is decimal max)
                    {
                        decimal current = creature.Track(track.Id).Current ?? 0;
                        TrackOperations.Heal(evaluator, creature, track, max - current);
                        character.Tracks[track.Id] = creature.Track(track.Id);
                    }

                    return true;
                });
            }
        }

        if (json.TryGetProperty("prepare", out JsonElement prepare) && prepare.GetBoolean())
        {
            runner.Spells.PrepareAfterRest();
        }

        ClearRestConditions(facts);
        RaiseRestCompleted(elapsedHoursTotal, interrupted: false, dice, facts);
        return runner.Chain.Next(evt, "$.next");
    }

    private bool IsRestBlockedByHostiles(JsonElement json, out string reason)
    {
        reason = string.Empty;
        bool hasRadius = json.TryGetProperty("safe_radius", out JsonElement radEl) && radEl.ValueKind == JsonValueKind.Number;
        bool requireSafe = hasRadius || (json.TryGetProperty("require_safe", out JsonElement safeEl) && safeEl.ValueKind == JsonValueKind.True);
        if (!requireSafe)
        {
            return false;
        }

        if (TacticsArea.Find(Rules, State.Area.QualifiedId) is not TacticsArea setup
            || TacticsDomain.Find(State.Domains) is not TacticsState tacticsState
            || !tacticsState.Areas.TryGetValue(State.Area.QualifiedId, out SortedDictionary<string, TacticalBody>? bodies))
        {
            return false;
        }

        ContinuousPoseState? contPose = ContinuousWorldDomain.Find(State.Domains) is { Active: true } cp && cp.Area == State.Area
            ? cp
            : null;
        bool isContinuous = contPose is not null;
        double safeRadius = hasRadius ? radEl.GetDouble() : (isContinuous ? 24.0 : 8.0);
        string? partyId = setup.Party?.Id;

        foreach (TacticalBody body in bodies.Values)
        {
            BodyPlacement? placement = setup.ResolvePlacement(body.Id, tacticsState);
            if (placement is null || placement.Party)
            {
                continue;
            }

            if (placement.Members.Count > 0 && body.Members.Values.All(m => m.Defeated))
            {
                continue;
            }

            if (setup.DispositionRelativeToParty(placement.Faction, body.Provoked, tacticsState) != "hostile")
            {
                continue;
            }

            bool pursuing = partyId is not null
                && body.Mind is BehaviorMind mind
                && string.Equals(mind.Target, partyId, StringComparison.Ordinal)
                && !mind.ReturningHome
                && placement.Behavior is Kernel.Definitions.IDefinition behDef
                && TacticalBehavior.Of(Rules, behDef).States.TryGetValue(mind.State, out BehaviorState? behState)
                && behState.Do is "chase" or "hold_range" or "alert";

            double distance;
            if (contPose is not null && body.HasWorldPose)
            {
                double dx = body.WorldX!.Value - contPose.X;
                double dy = body.WorldY!.Value - contPose.Y;
                double dz = body.WorldZ!.Value - contPose.Z;
                distance = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
            }
            else
            {
                distance = Math.Abs(body.X - State.X) + Math.Abs(body.Y - State.Y);
            }

            if (pursuing || distance <= safeRadius)
            {
                reason = json.TryGetProperty("unsafe_text", out JsonElement msgEl) && msgEl.GetString() is string custom && !string.IsNullOrWhiteSpace(custom)
                    ? custom
                    : "You cannot rest while enemies are nearby!";
                return true;
            }
        }

        return false;
    }

    private void RaiseRestCompleted(decimal elapsedHours, bool interrupted, DiceRoller dice, List<PlayFact> facts)
    {
        new CampaignContext(runner, dice, facts).Raise(
            RustyTales.Sdk.RpgHooks.RestCompleted,
            new RustyTales.Sdk.RestCompletedRaised(State.Area.QualifiedId, elapsedHours, interrupted));
    }

    private void ClearRestConditions(List<PlayFact> facts)
    {
        for (int index = 0; index < State.Party.Count; index++)
        {
            Character character = State.Party[index];
            List<Definition> cleared = character.Conditions
                .Where(condition => condition.Json.TryGetProperty("clear_on_rest", out JsonElement flag) && flag.GetBoolean())
                .ToList();
            foreach (Definition condition in cleared)
            {
                character.ActiveConditions.Remove(condition);
                facts.Add(new SceneConditionFact(index + 1, character.Name, condition.Name, false));
            }
        }
    }

    private bool TryRestAmbush(Definition evt, DiceRoller dice, List<PlayFact> facts, out Definition? next)
    {
        next = null;
        if (!evt.Json.TryGetProperty("ambush", out JsonElement ambush))
        {
            return false;
        }

        decimal chance = ambush.GetProperty("chance").GetDecimal();
        if (chance <= 0)
        {
            return false;
        }

        int threshold = (int)Math.Round(chance * 10000m, MidpointRounding.AwayFromZero);
        if (threshold < 10000 && dice.Roll(1, 10000) > threshold)
        {
            return false;
        }

        string text = ambush.TryGetProperty("text", out JsonElement textEl) && !string.IsNullOrWhiteSpace(textEl.GetString())
            ? textEl.GetString()!
            : "Your camp is ambushed!";
        facts.Add(new TextFact(text));
        Definition encounter = Rules.Reference(evt, "$.ambush.encounter");
        Definition combat = ambush.TryGetProperty("combat", out _)
            ? Rules.Reference(evt, "$.ambush.combat")
            : Rules.OfType(DefinitionTypes.Combat).Single();
        next = runner.Fights.StartFight(evt, encounter, combat, dice, facts);
        return true;
    }

    private void Recover(Definition policy, DiceRoller dice, List<PlayFact> facts)
    {
        Evaluator evaluator = new(Rules, dice);
        JsonElement restore = policy.Json.GetProperty("restore");
        for (int index = 0; index < restore.GetArrayLength(); index++)
        {
            string path = $"$.restore[{index}]";
            Definition track = Rules.Reference(policy, $"{path}.track");
            foreach (Character character in State.Party)
            {
                int before = dice.Rolls.Count;
                Creature creature = character.ToCreature();
                decimal healed = CampaignRunner.Located(policy, $"{path}.amount", () =>
                {
                    decimal amount = evaluator.Evaluate(Rules.Expression(policy, $"{path}.amount"), creature, null).Number;
                    return TrackOperations.Heal(evaluator, creature, track, amount);
                });
                character.Tracks[track.Id] = creature.Track(track.Id);
                facts.Add(new TextFact($"{character.Name} recovers {CampaignRunner.Fact(healed)} {track.Name.ToLowerInvariant()}.") { Rolls = dice.Rolls.Skip(before).ToList() });
            }
        }
    }
}
