using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;

namespace RustyTales.Presentation.Scene;

/// <summary>Gives the scene's <see cref="ImpactSounds"/> what a module says its surfaces sound like, and the blows it asks for.</summary>
internal static class SurfaceImpacts
{
    /// <summary>The material a surface of a set sounds as, or null when it is silent.</summary>
    public static uint? MaterialOf(this ImpactSounds sounds, RuleSet rules, ModuleSet set, Definition surfaceSet, string surface) =>
        SurfaceSounds.Of(surfaceSet.Json.GetProperty("surfaces").GetProperty(surface)) is SurfaceSounds like
            ? sounds.MaterialOf(SceneResources.Of(rules, set), Sounding(like), SurfaceSounds.HitsOf(rules, surfaceSet, surface))
            : null;

    /// <summary>Sounds the blow of a <c>strike</c> in <paramref name="area"/>.</summary>
    public static void Play(this ImpactSounds sounds, RuleSet rules, ModuleSet set, Definition area, StrikeFact strike)
    {
        uint? material = strike.Surface is string surface
            ? sounds.MaterialOf(rules, set, RustyTales.Core.Campaigns.VoxelAreaResolver.SurfaceSetOf(rules, area)!, surface)
            : sounds.MaterialOf(SceneResources.Of(rules, set), Sounding(new SurfaceSounds(strike.Like!)));
        if (material is uint sounding)
        {
            sounds.Strike(new ImpactStrike(new Vector3((float)strike.X, (float)strike.Z, (float)strike.Y), sounding, 0, (float)strike.Kilograms, 0, (float)strike.Speed));
        }
    }

    /// <summary>What sounds as a surface says it does, without a number.</summary>
    public static ImpactMaterial Sounding(SurfaceSounds sounds) => new ImpactMaterial(0, SoundOf(sounds.Like)) with
    {
        Pitch = (float)sounds.Pitch,
        Ring = (float)sounds.Ring,
        Brightness = (float)sounds.Brightness,
        Volume = (float)sounds.Volume,
        Hollow = (float)sounds.Hollow,
    };

    private static ImpactSound SoundOf(string like) => like switch
    {
        "wood" => ImpactSound.Wood,
        "stone" => ImpactSound.Stone,
        "brick" => ImpactSound.Brick,
        "metal" => ImpactSound.Metal,
        "glass" => ImpactSound.Glass,
        "bone" => ImpactSound.Bone,
        "earth" => ImpactSound.Earth,
        _ => throw new ArgumentOutOfRangeException(nameof(like), like, "Not one of SurfaceSounds.Kinds."),
    };
}
