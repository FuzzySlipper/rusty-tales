using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>Something struck something, for the Game to sound (<c>strike</c>); nothing else reads it.</summary>
/// <param name="Surface">The surface of the area's <c>surface_set</c> that sounds, or null for <paramref name="Like"/>.</param>
/// <param name="Like">Which of <see cref="SurfaceSounds.Kinds"/> sounds, where no surface is named.</param>
/// <param name="Speed">World units a second.</param>
public sealed record StrikeFact(string Area, string? Surface, string? Like, double X, double Y, double Z, double Kilograms, double Speed) : PlayFact
{
    public override string Kind => "strike";

    /// <summary>It is a sound and nothing to read.</summary>
    public override bool TraceOnly => true;

    public override string Describe() => string.Create(CultureInfo.InvariantCulture, $"[strike {Surface ?? Like} @{X:0.##},{Y:0.##},{Z:0.##}]");
}

/// <summary>What a surface sounds like where something of it is hit, scraped or falls, as its <c>surface_set</c> says.</summary>
/// <param name="Like">Which of <see cref="Kinds"/> it sounds like. What the other values leave out is as that has it.</param>
/// <param name="Hollow">0 for a solid block, 1 for a drum or an empty crate.</param>
public sealed record SurfaceSounds(string Like, double Pitch = 1, double Ring = 1, double Brightness = 1, double Volume = 1, double Hollow = 0)
{
    /// <summary>What there is to sound like.</summary>
    public static IReadOnlyList<string> Kinds { get; } = ["wood", "stone", "brick", "metal", "glass", "bone", "earth"];

    private static readonly string[] Scales = ["pitch", "ring", "brightness", "volume"];

    /// <summary>The field a surface of a <c>surface_set</c> says it with.</summary>
    internal static Field Field { get; } = new(
        "sounds",
        new ObjectKind(
        [
            new("like", new EnumKind(Kinds), true, "What it sounds like, where the other fields are left out."),
            new("pitch", new NumberKind(), false, "How many times as high (above 0, default 1). Size does this by itself: a small piece sounds higher than a large one."),
            new("ring", new NumberKind(), false, "How many times as long it rings (above 0, default 1)."),
            new("brightness", new NumberKind(), false, "How many times as bright a blow on it is (above 0, default 1): lower for what is wet, covered or rotten."),
            new("volume", new NumberKind(), false, "How many times as loud it is (above 0, default 1)."),
            new("hollow", new NumberKind(), false, "How hollow what is made of it is, from 0 (default, a solid block) to 1 (a drum, an empty crate)."),
            new("hits", new ListKind(new ReferenceKind("asset", "sound")), false, "Clips of your own of single blows on it, dry and near, mixed in with the Engine's: audio assets, no sound_banks."),
        ]),
        false,
        "What it sounds like where a cut goes through it in a breakable area, and where pieces of it fall, hit and scrape. Without it, it is silent.");

    /// <summary>One blow at a place that nothing in the world makes by itself.</summary>
    public static DefinitionType StrikeOp { get; } = new(
        "strike",
        "Sounds one blow at a place in the current area: a casing that lands, a crowbar on a pipe, a jar that breaks. What falls and breaks in a breakable voxel area sounds by itself. Nothing is saved, and tales play makes no sound.",
        [
            new("pos", new ListKind(new NumberKind(), 3), true, "Where, [x, y, z] in world units (east, south, up)."),
            new("surface", new TextKind(), false, "What is struck: a surface of the area's voxels.surfaces, which sounds as its \"sounds\" say, or not at all without them."),
            new("like", new EnumKind(Kinds), false, "What it sounds like, where nothing in the area is made of it. Give this or \"surface\"."),
            new("kilograms", new NumberKind(), true, "How heavy what strikes is (above 0): a casing 0.01, a crate 20. Heavy things sound lower and louder."),
            new("speed", new NumberKind(), true, "How fast it strikes, in world units a second (above 0): what falls from a table 4."),
        ],
        """{ "op": "strike", "pos": [12.5, 8.5, 0.1], "like": "metal", "kilograms": 0.01, "speed": 3 }""");

    /// <summary>What a surface of a set says of it, or null when it is silent.</summary>
    public static SurfaceSounds? Of(JsonElement surface) =>
        surface.TryGetProperty("sounds", out JsonElement sounds)
            ? new SurfaceSounds(
                sounds.GetProperty("like").GetString()!,
                sounds.OptionalDouble("pitch") ?? 1,
                sounds.OptionalDouble("ring") ?? 1,
                sounds.OptionalDouble("brightness") ?? 1,
                sounds.OptionalDouble("volume") ?? 1,
                sounds.OptionalDouble("hollow") ?? 0)
            : null;

    /// <summary>The clips of its own that a surface of a set gives, in order.</summary>
    public static IReadOnlyList<Definition> HitsOf(RuleSet rules, Definition surfaceSet, string surface) =>
        surfaceSet.Json.GetProperty("surfaces").GetProperty(surface).GetProperty("sounds").TryGetProperty("hits", out JsonElement hits)
            ? [.. Enumerable.Range(0, hits.GetArrayLength()).Select(i => rules.Reference(surfaceSet, HitPath(surface, i)))]
            : [];

    private static string HitPath(string surface, int hit) => $"$.surfaces.{surface}.sounds.hits[{hit}]";

    /// <summary>Reports what is wrong with it in a surface, at <paramref name="path"/>.</summary>
    internal static void Check(JsonElement surface, string path, Action<string, string> report)
    {
        if (!surface.TryGetProperty("sounds", out JsonElement sounds))
        {
            return;
        }

        foreach (string field in Scales)
        {
            if (sounds.OptionalDouble(field) is <= 0)
            {
                report($"{path}.sounds.{field}", $"{field} is above 0. Leave \"sounds\" out for a surface that is silent.");
            }
        }

        if (sounds.OptionalDouble("hollow") is < 0 or > 1)
        {
            report($"{path}.sounds.hollow", "hollow runs from 0 (a solid block) to 1 (a drum).");
        }
    }

    /// <summary>Reports the hits of the sets that are not clips.</summary>
    internal static void CheckHits(IDefinitionLookup definitions, Action<Definition, string, string> report)
    {
        foreach (Definition set in definitions.OfType("surface_set").Cast<Definition>())
        {
            foreach (JsonProperty surface in set.Json.GetProperty("surfaces").EnumerateObject())
            {
                if (!surface.Value.TryGetProperty("sounds", out JsonElement sounds) || !sounds.TryGetProperty("hits", out JsonElement hits))
                {
                    continue;
                }

                for (int i = 0; i < hits.GetArrayLength(); i++)
                {
                    string path = HitPath(surface.Name, i);
                    if (definitions.Reference(set, path) is Definition { Type.Name: not "asset" } other)
                    {
                        report(set, path, $"{other.QualifiedId} is a {other.Type.Name}; a hit is an audio asset. List the clips themselves.");
                    }
                }
            }
        }
    }

    /// <summary>What is wrong with a <c>strike</c> wherever it runs, or null. A field that is missing or no number is told of elsewhere.</summary>
    internal static string? Problem(JsonElement json)
    {
        if (json.TryGetProperty("surface", out _) == json.TryGetProperty("like", out _))
        {
            return "strike needs one of \"surface\" and \"like\": what is struck, or what it sounds like.";
        }

        foreach (string field in (string[])["kilograms", "speed"])
        {
            if (json.OptionalDouble(field) is <= 0)
            {
                return $"strike's {field} is above 0.";
            }
        }

        return null;
    }

    /// <summary>The blow a <c>strike</c> asks for in the area the party is in, or what is wrong with it.</summary>
    internal static (StrikeFact? Strike, string? Problem) StrikeOf(RuleSet rules, Definition area, JsonElement json)
    {
        if (Problem(json) is string wrong)
        {
            return (null, wrong);
        }

        string? surface = json.OptionalText("surface");
        if (surface is not null)
        {
            if (Campaigns.VoxelAreaResolver.SurfaceSetOf(rules, area) is not Definition set)
            {
                return (null, $"strike names the surface '{surface}', but '{area.QualifiedId}' has no \"voxels\". Say what it sounds like with \"like\".");
            }

            if (!set.Json.GetProperty("surfaces").TryGetProperty(surface, out _))
            {
                return (null, $"strike: '{surface}' is not a surface of {set.QualifiedId}, which '{area.QualifiedId}' is made of.");
            }
        }

        JsonElement pos = json.GetProperty("pos");
        return (
            new StrikeFact(
                area.QualifiedId,
                surface,
                json.OptionalText("like"),
                pos[0].GetDouble(),
                pos[1].GetDouble(),
                pos[2].GetDouble(),
                json.GetProperty("kilograms").GetDouble(),
                json.GetProperty("speed").GetDouble()),
            null);
    }
}
