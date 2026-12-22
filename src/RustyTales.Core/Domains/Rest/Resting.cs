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
        if (json.TryGetProperty("resting", out _))
        {
            Sleep(new RestPeriod(evt, 0, State.Time.GameMs), dice, facts);
            return null;
        }

        if (TryRestAmbush(evt, dice, facts, out Definition? ambushNext))
        {
            RaiseRestCompleted(0m, "ambush", dice, facts);
            return ambushNext;
        }

        return Complete(evt, 0m, dice, facts);
    }

    /// <summary>How long a period is, and what a timed rest does at the end of each.</summary>
    private sealed class Timing
    {
        private readonly CalendarConfig _calendar;
        private readonly long? _tickMs;
        private readonly decimal _days;

        public Timing(RuleSet rules, Definition evt, Definition policy, CalendarConfig calendar)
        {
            JsonElement json = evt.Json;
            _calendar = calendar;
            Unit = policy.Json.GetProperty("unit").GetString()!;
            int unitMinutes = Unit == "minutes" && policy.Json.TryGetProperty("unit_minutes", out JsonElement unitMinEl)
                ? Math.Max(1, unitMinEl.GetInt32())
                : 1;
            _tickMs = Unit switch
            {
                "minutes" => checked((long)unitMinutes * calendar.MsPerMinute),
                "hours" when calendar.Declared => calendar.MsPerHour,
                "rounds" when calendar.Declared => (long)decimal.Round(rules.Reference(policy, "$.combat").Json.GetProperty("round_seconds").GetDecimal() * 1000m, MidpointRounding.AwayFromZero),
                _ => null,
            };
            _days = _tickMs is long ms
                ? calendar.GameMsToDays(ms)
                : Unit switch
                {
                    "hours" => 1m / 24m,
                    "rounds" => rules.Reference(policy, "$.combat").Json.GetProperty("round_seconds").GetDecimal() / 86400m,
                    _ => 1m,
                };
            CheckEvery = json.TryGetProperty("check_every", out JsonElement evtCheckEl)
                ? Math.Max(1, evtCheckEl.GetInt32())
                : (policy.Json.TryGetProperty("check_every", out JsonElement polCheckEl)
                    ? Math.Max(1, polCheckEl.GetInt32())
                    : 1);
            AdvanceRoaming = json.TryGetProperty("advance_roaming", out JsonElement evtRoamEl)
                ? evtRoamEl.GetBoolean()
                : (!policy.Json.TryGetProperty("advance_roaming", out JsonElement polRoamEl) || polRoamEl.GetBoolean());
            Periods = json.GetProperty("periods").GetInt32();
            UnitLabel = Unit == "minutes" && unitMinutes > 1 ? $"{unitMinutes} minutes" : Unit;
        }

        public string Unit { get; }

        public string UnitLabel { get; }

        public int CheckEvery { get; }

        public bool AdvanceRoaming { get; }

        public int Periods { get; }

        public long PeriodMs => _tickMs ?? _calendar.DaysToGameMs(_days);

        /// <summary>The hours that <paramref name="periods"/> whole periods take.</summary>
        public decimal Hours(int periods)
        {
            if (_tickMs is long ms)
            {
                return (decimal)checked(ms * periods) / _calendar.MsPerHour;
            }

            // Added one at a time, as the periods pass.
            decimal days = 0m;
            for (int period = 0; period < periods; period++)
            {
                days += _days;
            }

            return days * _calendar.HoursPerDay;
        }
    }

    private Timing TimingOf(Definition evt) => new(Rules, evt, Rules.Reference(evt, "$.resting"), runner.Calendar);

    /// <summary>Passes the rest's periods from <paramref name="rest"/> on, each with its own checks and recovery, and runs what follows.</summary>
    private void Sleep(RestPeriod rest, DiceRoller dice, List<PlayFact> facts)
    {
        Timing timing = TimingOf(rest.Event);
        while (true)
        {
            RestPeriod period = rest;
            CampaignRunner.JumpEnd end = CampaignRunner.Located(period.Event, "$.periods", () =>
            {
                if (!timing.AdvanceRoaming)
                {
                    runner.Actors.HoldRoamingTurnsUntil(State.Time.GameMs + timing.PeriodMs);
                }

                return runner.Undergo(period, timing.PeriodMs, dice, facts);
            });

            if (end.Owed || AfterPeriod(period, timing, end.LeftGameMs, dice, facts))
            {
                return;
            }

            rest = rest with { Period = rest.Period + 1 };
        }
    }

    /// <summary>Goes on with a rest whose time was stopped in <paramref name="rest"/>, now that the period has passed.</summary>
    internal void Resume(RestPeriod rest, decimal leftGameMs, DiceRoller dice, List<PlayFact> facts)
    {
        if (!AfterPeriod(rest, TimingOf(rest.Event), leftGameMs, dice, facts))
        {
            Sleep(rest with { Period = rest.Period + 1 }, dice, facts);
        }
    }

    /// <summary>
    /// What one period gives, and what may break the rest off. Returns whether the rest is over, having run
    /// whatever follows it. A period that was cut short gives nothing.
    /// </summary>
    private bool AfterPeriod(RestPeriod rest, Timing timing, decimal leftGameMs, DiceRoller dice, List<PlayFact> facts)
    {
        Definition evt = rest.Event;
        JsonElement json = evt.Json;
        Definition policy = Rules.Reference(evt, "$.resting");
        int tickNum = rest.Period + 1;

        // Keyed by the rest and the period, so a rest that a failed wake stopped rolls the same afterwards.
        dice = dice.Keyed(State.Seed, FormattableString.Invariant($"tales.rest.{evt.QualifiedId}.{rest.StartedMs}.{tickNum}"));
        decimal elapsedHours = timing.Hours(tickNum) - (leftGameMs / runner.Calendar.MsPerHour);
        bool isCheckTick = timing.CheckEvery <= 1 || tickNum % timing.CheckEvery == 0;
        if (leftGameMs > 0 && !timing.AdvanceRoaming)
        {
            runner.Actors.HoldRoamingTurnsUntil(State.Time.GameMs);
        }

        bool BreakOff(string reason, Definition? next = null)
        {
            RaiseRestCompleted(elapsedHours, reason, dice, facts);
            if (next is not null)
            {
                runner.Chain.Run(next, dice, facts);
            }

            return true;
        }

        // If a clock jump handler or timer opened combat or a modal interaction, stop rest immediately (R12005-1).
        if (State.Ended || runner.IsAwaitingInput() || leftGameMs > 0)
        {
            return BreakOff(runner.WantsPlayer is string reason ? reason : "held");
        }

        if (runner.WantsPlayer is string wanted)
        {
            // Asked for as the period ended, so the period counts.
            Recover(policy, dice, facts);
            return BreakOff(wanted);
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
                timing.Periods,
                timing.Unit,
                elapsedHours,
                isCheckTick),
            out Sdk.RestTickAnswer? tickAnswer);
        if (State.Ended || runner.IsAwaitingInput())
        {
            return BreakOff("held");
        }

        if (tickClaimed && tickAnswer is null)
        {
            // The hook failed partway through the tick, so the rest is broken off.
            return BreakOff("rest.tick");
        }

        bool complete = false;
        if (!string.IsNullOrWhiteSpace(tickAnswer?.Action))
        {
            string directive = tickAnswer.Action.Trim();
            complete = string.Equals(directive, "complete", StringComparison.OrdinalIgnoreCase);
            if (string.Equals(directive, "interrupt", StringComparison.OrdinalIgnoreCase))
            {
                return BreakOff("rest.tick");
            }

            if (!complete && !string.Equals(directive, "continue", StringComparison.OrdinalIgnoreCase))
            {
                return BreakOff("rest.tick", Rules.Find(DefinitionTypes.Event, directive, out _));
            }
        }

        if (!complete)
        {
            int before = dice.Rolls.Count;
            bool interrupted = isCheckTick
                && json.TryGetProperty("wandering", out _)
                && CampaignRunner.Located(evt, "$.wandering.when", () => runner.Evaluate(evt, "$.wandering.when", dice).Boolean);
            facts.Add(new TextFact($"Rest period {tickNum}/{timing.Periods} ({timing.UnitLabel}); campaign time: {CampaignRunner.Fact(Math.Round(State.ElapsedDays, 2))} days{(interrupted ? "; interrupted by a wandering encounter" : "")}.") { Rolls = dice.Rolls.Skip(before).ToList() });
            if (interrupted)
            {
                // Use the same campaign combat event and outcome chains; the rest's next is not taken.
                return BreakOff("wandering", Rules.Reference(evt, "$.wandering.event"));
            }

            if (isCheckTick && TryRestAmbush(evt, dice, facts, out Definition? ambushNext))
            {
                return BreakOff("ambush", ambushNext);
            }

            Recover(policy, dice, facts);
            if (tickNum < timing.Periods)
            {
                return false;
            }
        }

        if (Complete(evt, elapsedHours, dice, facts) is Definition next)
        {
            runner.Chain.Run(next, dice, facts);
        }

        return true;
    }

    /// <summary>What a rest gives once all of it has passed; returns the event that follows.</summary>
    private Definition? Complete(Definition evt, decimal elapsedHours, DiceRoller dice, List<PlayFact> facts)
    {
        JsonElement json = evt.Json;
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
        RaiseRestCompleted(elapsedHours, null, dice, facts);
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

            if (placement.Members.Count > 0 && body.Members.Values.All(id => State.Characters.AllCharacters.Find(id) is not Character member || Combat.DefeatedRule.Holds(Rules, member)))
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

    /// <param name="brokenOff">Why the rest ended early, or null when all of it passed.</param>
    private void RaiseRestCompleted(decimal elapsedHours, string? brokenOff, DiceRoller dice, List<PlayFact> facts)
    {
        new CampaignContext(runner, dice, facts).Raise(
            RustyTales.Sdk.RpgHooks.RestCompleted,
            new RustyTales.Sdk.RestCompletedRaised(State.Area.QualifiedId, elapsedHours, brokenOff is not null, brokenOff ?? ""));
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
