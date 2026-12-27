using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;

namespace RustyTales.Core.Domains.Flows;

/// <summary>How a surface burns.</summary>
/// <param name="Like">Which of <see cref="SurfaceMatter.Burning"/> it burns like, where the rest is left out.</param>
/// <param name="Seconds">How long a voxel of it burns.</param>
/// <param name="Catches">The heat in kelvin over the air at which it catches.</param>
/// <param name="Heat">Kilowatts a square metre it gives while it burns.</param>
/// <param name="Smoke">Grams of smoke a megajoule.</param>
/// <param name="Chars">The surface it wears once it has charred, or null when it does not char.</param>
/// <param name="Leaves">The surface it wears once it has burned out, or null when nothing is left of it.</param>
public sealed record SurfaceBurns(string Like, double? Seconds, double? Catches, double? Heat, double? Smoke, string? Chars, string? Leaves);

/// <summary>What the matter behind a surface does when it is blasted, burns or carries a current, as its <c>surface_set</c> says.</summary>
/// <param name="Stands">The kilopascals a wall of it one voxel thick stands, or null when no blast breaks it.</param>
/// <param name="Burns">How it burns, or null when it does not.</param>
/// <param name="Conducts">Whether a current runs through it.</param>
public sealed record SurfaceMatter(double? Stands, SurfaceBurns? Burns, bool Conducts)
{
    /// <summary>What a surface may burn like.</summary>
    public static IReadOnlyList<string> Burning { get; } = ["timber", "cloth", "thatch", "oil", "char", "glass"];

    private static readonly SurfaceMatter Inert = new(null, null, false);

    /// <summary>The fields a surface of a <c>surface_set</c> says it with.</summary>
    internal static IReadOnlyList<Field> Fields { get; } =
    [
        new("stands", new NumberKind(), false, "The kilopascals over the air outside that a wall of it one voxel thick stands, in a breakable area with flows.blasts: a window 2.5, boards 8, brick 25, concrete 120. Twice as thick stands four times that, and what is over four voxels thick loses only its face. Weight counts too: the \"density\" of a hollow door or a thin panel is not that of steel. Without it no blast breaks it, nor floors and ceilings with it."),
        new("burns", new ObjectKind(
        [
            new("like", new EnumKind(Burning), true, "What it burns like, where the other fields are left out: timber chars as it burns and goes on for minutes, cloth and thatch go up fast, oil burns off its ground, char glows, glass does not burn but cracks from thermal stress (~120 K) and falls out piece by piece to vent air and smoke."),
            new("seconds", new NumberKind(), false, "How long a voxel of it burns."),
            new("catches", new NumberKind(), false, "How much hotter than the air it must be to catch, in kelvin: boards 330, cloth 260."),
            new("heat", new NumberKind(), false, "Kilowatts a square metre of it gives while it burns: boards 110, cloth 300."),
            new("smoke", new NumberKind(), false, "Grams of smoke for each megajoule it gives: dry wood 1, foam and rubber 20."),
            new("chars", new TextKind(), false, "The surface of this set it wears once it has charred. Give that one \"burns\": { \"like\": \"char\" } to have it burn away in the end; without, it stands."),
            new("leaves", new TextKind(), false, "The surface of this set it wears once it has burned out. Without it, nothing is left of a voxel that has burned."),
        ]), false, "How it burns in an area with flows.fire. Without it, it does not. In an area whose voxels are not breakable it wears \"chars\" or \"leaves\" but never goes."),
        new("conducts", new BooleanKind(), false, "Whether a current runs through it, as the shock event sends one: metal does (default false)."),
    ];

    /// <summary>What a surface of a set says of it.</summary>
    public static SurfaceMatter Of(JsonElement surface) =>
        surface.TryGetProperty("stands", out _) || surface.TryGetProperty("burns", out _) || surface.TryGetProperty("conducts", out _)
            ? new SurfaceMatter(
                surface.OptionalDouble("stands"),
                surface.TryGetProperty("burns", out JsonElement burns)
                    ? new SurfaceBurns(
                        burns.GetProperty("like").GetString()!,
                        burns.OptionalDouble("seconds"),
                        burns.OptionalDouble("catches"),
                        burns.OptionalDouble("heat"),
                        burns.OptionalDouble("smoke"),
                        burns.OptionalText("chars"),
                        burns.OptionalText("leaves"))
                    : null,
                surface.OptionalBoolean("conducts") ?? false)
            : Inert;

    /// <summary>Reports what is wrong with it in a surface of the set <paramref name="surfaces"/>, at <paramref name="path"/>.</summary>
    internal static void Check(JsonElement surfaces, JsonElement surface, string path, Action<string, string> report)
    {
        if (surface.OptionalDouble("stands") is <= 0)
        {
            report($"{path}.stands", "stands is a pressure in kilopascals, above 0. Leave it out for what no blast breaks.");
        }

        if (!surface.TryGetProperty("burns", out JsonElement burns))
        {
            return;
        }

        foreach (string field in (string[])["seconds", "catches", "heat"])
        {
            if (burns.OptionalDouble(field) is <= 0 and double given)
            {
                report($"{path}.burns.{field}", $"{field} is above 0, not {given.ToString(CultureInfo.InvariantCulture)}.");
            }
        }

        if (burns.OptionalDouble("smoke") is < 0)
        {
            report($"{path}.burns.smoke", "smoke is a weight, 0 or more.");
        }

        foreach (string field in (string[])["chars", "leaves"])
        {
            if (burns.OptionalText(field) is string other && !surfaces.TryGetProperty(other, out _))
            {
                report($"{path}.burns.{field}", $"'{other}' is not a surface of this set.");
            }
        }
    }
}
