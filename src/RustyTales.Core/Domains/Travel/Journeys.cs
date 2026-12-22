using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// Journeys that take time: a fare route's (<see cref="TravelServiceDomain"/>) and every <c>travel</c>
/// (<see cref="PlaceMeshDomain"/>). The fare is paid when one begins. The party is on no map until it
/// ends, and arrives once, by the same routine as any other arrival.
/// </summary>
public sealed class Journeys(CampaignRunner runner)
{
    /// <summary>The fields with which every kind of travel says what may happen on the way.</summary>
    internal static Field[] OnTheWay { get; } =
    [
        new("interrupted_at", new ObjectKind(
        [
            new("area", new ReferenceKind("area"), true, "Area where the party is when the journey is interrupted."),
            new("entry", new TextKind(), true, "Entry in that area."),
        ]), false, "Lets what asks for the player (the interrupt operation) stop the journey partway, and says where that happens. `continue` goes on from there with the time left and no second fare; `abandon` gives the journey up. Events put after the journey run when it has ended, and not when it is given up. Without it, a request for the player waits until the journey ends."),
        new("arrive_when", EventTypes.Guard, false, "Condition for getting in. Checked before the fare is paid, and again at the end of the journey."),
        new("closed_event", new ReferenceKind("event"), false, "Event run instead of the arrival when arrive_when no longer holds. Without it, the party is back where it set out."),
    ];

    /// <summary>Why the journey can't begin, or null. Asked before the fare is paid.</summary>
    internal string? Refusal(Journey journey)
    {
        if (journey.Days > 0 && runner.TimeRefusal is string refusal)
        {
            return refusal;
        }

        if (runner.UnfinishedRefusal(journey) is string unfinished)
        {
            return unfinished;
        }

        return IsOpen(journey) ? null : $"{journey.Route?.Label ?? journey.To.Name} can't be entered now.";
    }

    /// <summary>How the journey ends: the party arrives, is stopped on the way, or can't get in.</summary>
    internal void Conclude(Journey journey, decimal leftGameMs, DiceRoller dice, List<PlayFact> facts)
    {
        CampaignState state = runner.State;
        if (state.Area != journey.From)
        {
            // Something on the way took the party elsewhere, and it stays there.
            return;
        }

        if (leftGameMs > 0 && journey.Stop is JourneyStop stop)
        {
            PlaceMeshDomain.ForgetTriggers(state, state.Area);
            runner.MovePartyToArea(stop.Area, stop.Entry, dice, facts);
            runner.Suspend(journey, leftGameMs, stop.Area);
            return;
        }

        if (!IsOpen(journey))
        {
            // It is back where it set out.
            runner.Claims.PlayerArrives(state.Area.QualifiedId, dice, facts);
            facts.Add(new TextFact($"{journey.Route?.Label ?? journey.To.Name} can't be entered any more."));
            if (journey.Closed is Definition closed)
            {
                runner.Chain.Run(closed, dice, facts);
            }

            return;
        }

        if (journey.Route is (string id, string label))
        {
            Definition currency = runner.Rules.Find(DefinitionTypes.Currency, journey.Currency!, out _)!;
            facts.Add(new FareTraveledFact(id, label, journey.To.QualifiedId, journey.Entry, journey.Days, journey.Cost, currency));
        }
        else
        {
            if (!string.IsNullOrEmpty(journey.Text))
            {
                facts.Add(new TextFact(journey.Text));
            }

            facts.Add(new PlaceTravelFact(state.Area.QualifiedId, journey.To.QualifiedId, journey.Entry, journey.Days, journey.Currency, journey.Cost));
        }

        PlaceMeshDomain.ForgetTriggers(state, state.Area);
        runner.MovePartyToArea(journey.To, journey.Entry, dice, facts);
        if (journey.Next is Definition next)
        {
            runner.Chain.Run(next, dice, facts);
        }
    }

    private bool IsOpen(Journey journey) => journey.ArriveWhen switch
    {
        null => true,
        { Owner: Definition owner, Text: string path } => runner.IsTrue(owner, path),
        { Text: string text } => new CampaignContext(runner, null, []).Evaluate(text).Boolean,
    };

    /// <summary>Reads <see cref="OnTheWay"/> from the object <paramref name="fields"/>, which is at <paramref name="path"/> of its definition.</summary>
    internal (JourneyStop? Stop, JourneyGuard? ArriveWhen, Definition? Closed) ReadOnTheWay(Definition owner, string path, JsonElement fields) => (
        fields.TryGetProperty("interrupted_at", out JsonElement stop)
            ? new JourneyStop(runner.Rules.Reference(owner, $"{path}.interrupted_at.area"), stop.GetProperty("entry").GetString()!)
            : null,
        fields.TryGetProperty("arrive_when", out _) ? new JourneyGuard(owner, $"{path}.arrive_when") : null,
        fields.TryGetProperty("closed_event", out _) ? runner.Rules.Reference(owner, $"{path}.closed_event") : null);

    /// <summary>Reports an <c>interrupted_at</c> that names an entry its area doesn't have.</summary>
    internal static void CheckStop(RuleSet rules, Definition owner, string path, JsonElement fields, Action<string, string> problem)
    {
        if (fields.TryGetProperty("interrupted_at", out JsonElement stop)
            && rules.References.TryGetValue((owner, $"{path}.interrupted_at.area"), out Definition? area)
            && stop.GetProperty("entry").GetString() is string entry
            && !HasEntry(area, entry))
        {
            problem($"{path}.interrupted_at.entry", $"Area '{area.QualifiedId}' has no entry '{entry}'.");
        }
    }

    internal static bool HasEntry(Definition area, string entry) =>
        area.Json.TryGetProperty("entries", out JsonElement entries) && entries.TryGetProperty(entry, out _);
}
