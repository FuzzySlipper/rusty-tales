using System.Globalization;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;

namespace RustyTales.Core.Domains.Flows;

/// <summary>The fields that sources, bursts and operations of an area's flows share.</summary>
internal static class FlowFields
{
    internal static readonly ListKind PointKind = new(new NumberKind(), 3);

    internal static readonly Field SizeField = new("size", PointKind, false, $"How wide, deep and high it is, [east, south, up] in world units. Defaults to {FlowBox.SmallSize.ToString(CultureInfo.InvariantCulture)} each way.");

    internal static readonly Field FxField = new("fx", new ReferenceKind("fx"), false, "A looping fx drawn at its middle while it is on: flames, a jet of steam, the spray of a burst pipe.");

    internal static readonly Field SoundField = FlowSound.Field("sound", "A loop heard at its middle while it is on: a roaring boiler, a hissing pipe. It comes and goes softly, and smoke and fire are silent under water.");

    internal static readonly Field SecondsField = new("seconds", new NumberKind(), false, "Seconds of game time after which it stops by itself. Without it, it goes on until it is set again.");

    internal static readonly Field AreaField = new("area", new ReferenceKind("area"), false, "The area (defaults to the current one).");

    internal static readonly Field UntilField = new("until_ms", new NumberKind(), false, "The simulation time it stops at by itself.");

    /// <summary>The box something is let loose in at once.</summary>
    internal static readonly Field[] Box =
    [
        new("pos", PointKind, true, "Its middle, [x, y, z] in world units (east, south, up)."),
        SizeField,
    ];

    /// <summary>Whether a source gives anything, in the words of what it does.</summary>
    internal static Field On(string what) => new("on", new BooleanKind(), false, $"{what} Defaults to true.");

    /// <summary>What a source is called and where it is; <paramref name="placed"/> where nothing knows it yet.</summary>
    internal static Field[] Placed(bool placed) =>
    [
        new("id", new TextKind(), true, "Its name in the area. Setting it again changes it."),
        new("pos", PointKind, placed, "Its middle, [x, y, z] in world units (east, south, up)." + (placed ? string.Empty : " Needed for an ID the area does not have yet.")),
        SizeField,
    ];
}
