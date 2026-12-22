using System.Numerics;
using Rusty.Engine;

namespace RustyTales.Presentation;

/// <summary>One fx on show: the Engine emitters, sprites, lights and decals <see cref="FxBuilder"/> made for it.</summary>
internal sealed class FxInstance(Vector3 anchor, bool visible)
{
    private Vector3 _anchor = anchor;
    private bool _visible = visible;
    private float _lightStrength = 1f;

    public List<FxEmitter> Emitters { get; } = [];

    public List<FxSprite> Sprites { get; } = [];

    public List<FxLight> Lights { get; } = [];

    public List<FxDecal> Decals { get; } = [];

    /// <summary>The sprites' graphics handles, in creation order.</summary>
    public List<IDisposable> Handles { get; } = [];

    /// <summary>Moves, shows or hides the emitters, lights and decals; sprites go in the snapshot instead (<see cref="EmitSprites"/>).</summary>
    public void Place(Vector3 anchor, bool visible, double elapsedSeconds, float lightStrength = 1f)
    {
        _anchor = anchor;
        _visible = visible;
        _lightStrength = lightStrength;
        foreach (FxEmitter emitter in Emitters)
        {
            emitter.Place(anchor, visible);
        }

        foreach (FxDecal decal in Decals)
        {
            decal.Follow(anchor, visible);
        }

        Flicker(elapsedSeconds);
    }

    /// <summary>Adds the sprites to the scene's next snapshot.</summary>
    public void EmitSprites(List<AppearanceFact> facts)
    {
        foreach (FxSprite sprite in Sprites)
        {
            Transform placement = new(_anchor + sprite.Offset, Quaternion.Identity, Vector3.One);
            facts.Add(new AppearanceFact(sprite.ObjectId, false, 0, placement, sprite.Appearance, _visible, RenderLayer.Scene));
        }
    }

    /// <summary>Flickers the lights and advances animated sprites; true when a sprite's frame changed.</summary>
    public bool Tick(PlaybackFrames? frames, double elapsedSeconds)
    {
        Flicker(elapsedSeconds);
        bool changed = false;
        foreach (FxSprite sprite in Sprites)
        {
            if (frames is not null && sprite.Animation is FxSpriteAnimation animation)
            {
                changed |= frames.Advance(animation.Playback);
            }
        }

        return changed;
    }

    /// <summary>Shows animated sprites as they are <paramref name="seconds"/> after they started, for a caller with its own clock; true when one changed.</summary>
    public bool ShowSpritesAt(double seconds)
    {
        bool changed = false;
        foreach (FxSprite sprite in Sprites)
        {
            changed |= sprite.Animation?.ShowAt(seconds) ?? false;
        }

        return changed;
    }

    /// <summary>Hands over the decals to a caller that places them itself, and lets them outlast the rest of the fx.</summary>
    public List<FxDecal> TakeDecals()
    {
        List<FxDecal> taken = [.. Decals];
        Decals.Clear();
        return taken;
    }

    /// <summary>
    /// Ends the fx. Its sprites' handles go to <paramref name="retired"/>, to be disposed in reverse order
    /// once a snapshot without them has published.
    /// </summary>
    public void Retire(List<IDisposable> retired)
    {
        foreach (FxEmitter emitter in Emitters)
        {
            emitter.Dispose();
        }

        foreach (FxLight light in Lights)
        {
            light.Dispose();
        }

        foreach (FxDecal decal in Decals)
        {
            decal.Remove();
        }

        retired.AddRange(Handles);
    }

    private void Flicker(double elapsedSeconds)
    {
        foreach (FxLight light in Lights)
        {
            light.Update(_anchor, _visible, elapsedSeconds, _lightStrength);
        }
    }

    /// <summary>Whether two places are near enough that moving between them needs no Engine call.</summary>
    internal static bool SamePlace(Vector3 a, Vector3 b) => Vector3.DistanceSquared(a, b) <= 1e-6f;
}

/// <summary>One particle layer's Engine emitter.</summary>
internal sealed class FxEmitter : IDisposable
{
    private readonly IEngineContext _engine;
    private readonly ulong _id;
    private readonly string _signal;
    private readonly RenderResourceReference _sprite;
    private readonly PresentationEmitter _emitter;
    private FxParticleLayer _layer;
    private Vector3 _position;
    private bool _visible;

    public FxEmitter(IEngineContext engine, ulong id, string fxId, FxParticleLayer layer, RenderResourceReference sprite, Vector3 anchor, bool visible)
    {
        _engine = engine;
        _id = id;
        _signal = $"tales.fx.{fxId}.{id}";
        _sprite = sprite;
        _layer = layer;
        _position = anchor + layer.Offset;
        _visible = visible;
        _emitter = engine.Presentation.CreateEmitter(Describe());
    }

    public void Place(Vector3 anchor, bool visible)
    {
        Vector3 position = anchor + _layer.Offset;
        if (_visible == visible && FxInstance.SamePlace(_position, position))
        {
            return;
        }

        _position = position;
        _visible = visible;
        _engine.Presentation.UpdateEmitter(_emitter, Describe());
    }

    /// <summary>Changes how the emitter plays where it stands (the preview stage's slow motion).</summary>
    public void Play(FxParticleLayer layer)
    {
        _layer = layer;
        _engine.Presentation.UpdateEmitter(_emitter, Describe());
    }

    public void Dispose() => _emitter.Dispose();

    private PresentationParticleDescriptor Describe() => new(
        _id,
        _signal,
        new PresentationAnchor(PresentationAnchorKind.World, _position, 0, Vector3.Zero),
        _layer.Visual,
        _sprite,
        _layer.FrameCount,
        _layer.Rate,
        _layer.BurstCount,
        _layer.LifetimeMin,
        _layer.LifetimeMax,
        _layer.VelocityMin,
        _layer.VelocityMax,
        _layer.Acceleration,
        _layer.SizeCurve,
        _layer.ColorCurve,
        _layer.FlipbookFps,
        _id,
        _layer.MaxParticles,
        _visible,
        HasCollision: false,
        new PresentationParticleCollision(),
        ReadOnlyMemory<PresentationParticleCollisionVolume>.Empty,
        _layer.SizeMode,
        _layer.Blend,
        _layer.Softness,
        _layer.Backdrop);
}

/// <summary>One sprite layer: its appearance, and its place from the fx's anchor.</summary>
internal sealed record FxSprite(ulong ObjectId, Appearance Appearance, FxSpriteAnimation? Animation, Vector3 Offset);

/// <summary>A sprite layer's playing sheet animation, and the frame of it a caller that keeps its own clock chose last.</summary>
internal sealed class FxSpriteAnimation(IGraphicsService graphics, SpritePlayback playback, int frames, double framesPerSecond, bool loop)
{
    private int? _chosen;

    public SpritePlayback Playback => playback;

    /// <summary>The place in the animation <see cref="ShowAt"/> chose last; null while the Engine plays it.</summary>
    public int? Chosen => _chosen;

    /// <summary>The place in the animation shown at <paramref name="seconds"/> after it started.</summary>
    private int FrameAt(double seconds)
    {
        long passed = (long)Math.Floor((seconds * framesPerSecond) + 1e-6);
        return (int)(loop ? passed % frames : Math.Min(passed, frames - 1));
    }

    /// <summary>Stops the Engine's own playing and shows the frame at <paramref name="seconds"/>; true when that is another frame.</summary>
    public bool ShowAt(double seconds)
    {
        int frame = FrameAt(seconds);
        if (_chosen == frame)
        {
            return false;
        }

        if (_chosen is null)
        {
            graphics.ControlSpritePlayback(new SpritePlaybackControlRequest(playback, SpritePlaybackControl.Pause));
        }

        _chosen = frame;
        graphics.SelectSpritePlaybackFrame(new SpritePlaybackFrameSelectionRequest(playback, (uint)frame));
        return true;
    }
}

/// <summary>One point light, flickering as its layer says.</summary>
internal sealed class FxLight : IDisposable
{
    private readonly IEngineContext _engine;
    private readonly ulong _id;
    private readonly FxLightLayer _layer;
    private readonly Light _light;
    private Vector3 _position;
    private float _intensity;
    private bool _lit;

    public FxLight(IEngineContext engine, ulong id, FxLightLayer layer, Vector3 anchor, bool visible)
    {
        _engine = engine;
        _id = id;
        _layer = layer;
        _position = anchor + layer.Offset;
        _intensity = layer.Intensity;
        _lit = visible;
        _light = engine.Graphics.CreateLight(Describe());
    }

    /// <summary>Moves, dims or puts out the light; an unchanged one makes no Engine call.</summary>
    public void Update(Vector3 anchor, bool visible, double elapsedSeconds, float strength)
    {
        Vector3 position = anchor + _layer.Offset;
        float intensity = _layer.IntensityAt(elapsedSeconds, _id * 1.37) * strength;
        bool lit = visible && intensity > 0.01f;
        if (lit == _lit && (!lit || (intensity == _intensity && FxInstance.SamePlace(_position, position))))
        {
            return;
        }

        _position = position;
        _intensity = intensity;
        _lit = lit;
        _engine.Graphics.UpdateLight(new LightUpdateRequest(_light, Describe()));
    }

    public void Dispose() => _light.Dispose();

    private LightRequest Describe() =>
        EnvironmentalFx.PointLightRequest(_id, _lit, _position, _layer.Color, _intensity, _layer.Range, _layer.Shadows);
}

/// <summary>One projected decal.</summary>
internal sealed class FxDecal(IEngineContext engine, DecalImage decals, ulong id, FxDecalLayer layer, RenderResource texture, string image)
{
    private Vector3 _center;
    private bool _placed;

    public Vector3 Offset => layer.Offset;

    /// <summary>Keeps the decal at its place from <paramref name="anchor"/> while <paramref name="visible"/>.</summary>
    public void Follow(Vector3 anchor, bool visible)
    {
        Vector3 center = anchor + layer.Offset;
        if (!visible)
        {
            Remove();
        }
        else if (!_placed || !FxInstance.SamePlace(_center, center))
        {
            Place(center);
        }
    }

    /// <summary>Projects the decal at <paramref name="center"/>, for <paramref name="lifeSeconds"/> then a fade, or until removed when 0.</summary>
    public void Place(Vector3 center, float lifeSeconds = 0f, float fadeSeconds = 0f)
    {
        _center = center;
        _placed = true;
        decals.Place(id, image);
        engine.CameraView.SetDecal(new DecalRequest(
            id,
            center,
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, layer.Rotation * MathF.PI / 180f),
            layer.Size,
            new Vector4(0f, 0f, 1f, 1f),
            layer.Color,
            0.85f,
            0f,
            layer.Emission,
            AngleFalloff: true,
            OnVegetation: false,
            OnAnimatedMeshes: false,
            LifeSeconds: lifeSeconds,
            FadeSeconds: fadeSeconds,
            Atlas: new DecalAtlasRequest(texture, default, default)));
    }

    public void Remove()
    {
        if (_placed)
        {
            engine.CameraView.RemoveDecal(new DecalRemoval(id));
            decals.Removed(id);
            _placed = false;
        }
    }
}
