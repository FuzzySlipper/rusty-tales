using System.Numerics;
using Rusty.Engine;

namespace RustyTales.Presentation.Scene;

/// <summary>Voxels of one kind side by side that a blast broke, and how they leave.</summary>
/// <param name="Slot">What they are of, by material slot.</param>
/// <param name="Middle">In the Engine's frame.</param>
internal sealed record VoxelLump(VoxelAddress[] Voxels, uint Slot, Vector3 Middle, Vector3 Velocity);

/// <summary>What is seen of a charge as it goes off, of what it breaks, and of a current.</summary>
internal sealed class BlastEffects : IDisposable
{
    private const uint Stirrer = 0x7A1E;
    private const float FlashSeconds = 0.35f;
    private const float FlashIntensity = 160f;
    private const float FlashRange = 16f;
    private const float FlashLift = 0.3f;
    private const float StirSeconds = 0.1f;

    /// <summary>Flames, sparks and dust of a kilogram, by the metre; they grow with the cube root of it, as its fronts do.</summary>
    private const float FlameSize = 1.6f;
    private const uint FlameCount = 16;
    private const uint SparkCount = 260;
    private const float FlameSpeed = 22f;
    private const float SparkSpeed = 26f;
    private const float DustSize = 1.4f;
    private const float StirSize = 1.5f;
    private const float StirSpeed = 14f;
    private const float EveryWay = 180f;
    private const float Brightest = 2f;

    private const int MostLumps = 40;
    private const uint ChipsAVoxel = 3;
    private const uint MostChips = 80;
    private const float ChipSize = 0.035f;
    private const float ChipCone = 40f;
    private const float LumpDust = 0.8f;

    private const int MostSparked = 40;
    private const uint SparksEach = 12;
    private const float ShockSparkSpeed = 3f;

    private static readonly Vector3 FlashColour = new(1, 0.66f, 0.34f);
    private static readonly Color DustColour = new(0.42f, 0.37f, 0.31f, 0.5f);
    private static readonly Color ChipColour = new(0.3f, 0.26f, 0.22f, 1);

    private readonly IEngineContext _engine;
    private readonly ulong _lightId;
    private readonly Light _flash;
    private Vector3 _at;
    private float _since = float.PositiveInfinity;
    private float _strength;
    private ulong _seed;

    public BlastEffects(IEngineContext engine, ulong lightId)
    {
        (_engine, _lightId) = (engine, lightId);
        _flash = engine.Graphics.CreateLight(FlashLight());
    }

    /// <summary>The flash, the ball of fire, sparks, dust, and what it stirs.</summary>
    public void Flash(Vector3 at, float kilograms)
    {
        float size = MathF.Cbrt(kilograms);
        (_at, _since, _strength) = (at, 0, MathF.Min(size, Brightest));
        PresentationParticleDescriptor flames = ParticleEffects.MuzzleFlash(at, Vector3.UnitY, ++_seed, FlameSize * size);
        _engine.Presentation.EmitParticles(flames with
        {
            BurstCount = FlameCount,
            MaxParticles = FlameCount,
            LifetimeMinSeconds = 0.06f,
            LifetimeMaxSeconds = 0.2f,
            Motion = flames.Motion with { ConeDegrees = EveryWay, ConeSpeedMin = 2 * size, ConeSpeedMax = FlameSpeed * size },
        });
        PresentationParticleDescriptor sparks = ParticleEffects.Sparks(at, Vector3.UnitY, ++_seed, SparkCount, SparkSpeed * size);
        _engine.Presentation.EmitParticles(sparks with { Motion = sparks.Motion with { ConeDegrees = EveryWay } });
        _engine.Presentation.EmitParticles(ParticleEffects.Impact(at, Vector3.UnitY, ++_seed, DustSize * size, DustColour));
        _engine.CameraView.SetFogStirrer(new FogStirrerRequest(Stirrer, at, Vector3.Zero, StirSize * size, 0, 0, StirSpeed * size));
    }

    /// <summary>Splinters and dust of what broke, a burst for each of the largest lumps.</summary>
    public void Shatter(IReadOnlyList<VoxelLump> lumps)
    {
        foreach (VoxelLump lump in lumps.OrderByDescending(lump => lump.Voxels.Length).Take(MostLumps))
        {
            float speed = lump.Velocity.Length();
            Vector3 way = speed > 0 ? lump.Velocity / speed : Vector3.UnitY;
            PresentationParticleDescriptor chips = ParticleEffects.Chips(lump.Middle, way, ++_seed, ChipSize, Math.Min((uint)lump.Voxels.Length * ChipsAVoxel, MostChips), ChipColour);
            _engine.Presentation.EmitParticles(chips with { Motion = chips.Motion with { ConeDegrees = ChipCone, ConeSpeedMin = speed / 4, ConeSpeedMax = speed } });
            _engine.Presentation.EmitParticles(ParticleEffects.Impact(lump.Middle, way, ++_seed, LumpDust, DustColour));
        }
    }

    /// <summary>Sparks where a current ran, over as much of it as is worth drawing.</summary>
    public static void Spark(IEngineContext engine, ReadOnlySpan<VoxelPlaceShocked> reached, ulong seed)
    {
        int every = 1 + (reached.Length / MostSparked);
        for (int i = 0; i < reached.Length; i += every)
        {
            engine.Presentation.EmitParticles(ParticleEffects.Sparks(reached[i].At, Vector3.UnitY, seed + (ulong)i, SparksEach, ShockSparkSpeed));
        }
    }

    public void Step(float seconds)
    {
        if (_since > FlashSeconds)
        {
            return;
        }

        if (_since < StirSeconds && _since + seconds >= StirSeconds)
        {
            _engine.CameraView.RemoveFogStirrer(new FogStirrerRemoval(Stirrer));
        }

        _since += seconds;
        _engine.Graphics.UpdateLight(new LightUpdateRequest(_flash, FlashLight()));
    }

    public void Dispose()
    {
        if (_since < StirSeconds)
        {
            _engine.CameraView.RemoveFogStirrer(new FogStirrerRemoval(Stirrer));
        }

        _flash.Dispose();
    }

    private LightRequest FlashLight()
    {
        float left = MathF.Max(1 - (_since / FlashSeconds), 0);
        return new LightRequest(_lightId, false, 0, new LightDescriptor(
            LightKind.Point, FlashColour, FlashIntensity * _strength * left * left * left, left > 0, _at + new Vector3(0, FlashLift, 0), -Vector3.UnitY, true, FlashRange, 2, 0, 0, LightShadowIntent.Requested));
    }
}
