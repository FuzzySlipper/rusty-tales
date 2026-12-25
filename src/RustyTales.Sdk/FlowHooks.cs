using RustyTales.Kernel.Expressions;

namespace RustyTales.Sdk;

/// <summary>What an area's flows do to someone, for scripts and domains to answer.</summary>
public static class FlowHooks
{
    /// <summary>Raised when the front of a charge comes to someone, once for each charge.</summary>
    public static EventPoint<BlastHitRaised> BlastHit { get; } = new(
        "flows.blast_hit",
        "The front of a charge came to someone, hard enough to hurt or to throw them. Raised after the event's damage and operations, once for each charge and body.",
        [
            new("area", ExprType.Text, "The area.", "area"),
            new("event", ExprType.Text, "The blast event (module:id).", "event"),
            new("body", ExprType.Text, "Whom it came to: \"party\", the body's ID in the area's tactics or the character's ID."),
            new("source", ExprType.Text, "The body that went off, or empty string if none."),
            new("pressure", ExprType.Number, "The most over the air outside, in kilopascals: 7 knocks down, 35 bursts eardrums, 100 kills."),
            new("wind", ExprType.Number, "The fastest the air went by them, in world units a second."),
            new("damage", ExprType.Number, "The damage it did to those in the body."),
            new("now_ms", ExprType.Number, "Game clock time in milliseconds."),
        ],
        raised =>
        [
            ("area", ScriptArg.Of(raised.Area)),
            ("event", ScriptArg.Of(raised.Event)),
            ("body", ScriptArg.Of(raised.Body)),
            ("source", ScriptArg.Of(raised.Source)),
            ("pressure", ScriptArg.Of((decimal)raised.Pressure)),
            ("wind", ScriptArg.Of((decimal)raised.Wind)),
            ("damage", ScriptArg.Of(raised.Damage)),
            ("now_ms", ScriptArg.Of(raised.NowMs)),
        ]);

    /// <summary>Raised when someone's head goes under water where they may drown.</summary>
    public static EventPoint<WentUnderRaised> WentUnder { get; } = new(
        "flows.went_under",
        "Someone's head went under water, and they hold their breath from now on. Raised only in an area with flows.wading.drowns, for those who still stand.",
        [
            new("area", ExprType.Text, "The area.", "area"),
            new("who", ExprType.Text, "Who: \"party\", the body's ID in the area's tactics or the character's ID."),
            new("now_ms", ExprType.Number, "Game clock time in milliseconds."),
        ],
        raised =>
        [
            ("area", ScriptArg.Of(raised.Area)),
            ("who", ScriptArg.Of(raised.Who)),
            ("now_ms", ScriptArg.Of(raised.NowMs)),
        ]);

    /// <summary>Raised when someone's head comes out of the water again.</summary>
    public static EventPoint<CameUpRaised> CameUp { get; } = new(
        "flows.came_up",
        "The head of someone who went under water is out again, and they have all their air. Not raised for one who drowned or left the area.",
        [
            new("area", ExprType.Text, "The area.", "area"),
            new("who", ExprType.Text, "Who: \"party\", the body's ID in the area's tactics or the character's ID."),
            new("seconds", ExprType.Number, "How long they were under."),
            new("now_ms", ExprType.Number, "Game clock time in milliseconds."),
        ],
        raised =>
        [
            ("area", ScriptArg.Of(raised.Area)),
            ("who", ScriptArg.Of(raised.Who)),
            ("seconds", ScriptArg.Of(raised.Seconds)),
            ("now_ms", ScriptArg.Of(raised.NowMs)),
        ]);
}

/// <summary>The head of <paramref name="Who"/> went under water at <paramref name="NowMs"/>.</summary>
public sealed record WentUnderRaised(string Area, string Who, long NowMs);

/// <summary>The head of <paramref name="Who"/> came out of the water at <paramref name="NowMs"/>, after so many seconds.</summary>
public sealed record CameUpRaised(string Area, string Who, decimal Seconds, long NowMs);

/// <summary>The front of the charge of <paramref name="Event"/> came to <paramref name="Body"/> at <paramref name="NowMs"/>.</summary>
public sealed record BlastHitRaised(string Area, string Event, string Body, string Source, double Pressure, double Wind, decimal Damage, long NowMs);
