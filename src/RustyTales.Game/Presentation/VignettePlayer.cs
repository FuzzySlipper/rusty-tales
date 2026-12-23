using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation;

/// <summary>
/// Renders declarative layered narrative vignettes (<see cref="DefinitionTypes.Vignette"/>)
/// directly over the Engine view window using viewport-space UI sprites with per-layer
/// parallax pan, zoom, opacity/fade curves, additive glow blending, optional animated
/// sheet layers, and foreground viewport-space ambient FX particles (such as rising
/// embers, falling snow, or drifting mist).
/// </summary>
public sealed class VignettePlayer : IDisposable
{
    private const int MaxFxParticlesPerEmitter = 18;

    private static readonly Transform Placed = new(Vector3.Zero, Quaternion.Identity, Vector3.One);

    private readonly IEngineContext _engine;
    private readonly EnvironmentalFx _fxHost;
    private readonly List<LayerState> _layers = [];
    private readonly List<FxParticle> _particles = [];
    private readonly List<IDisposable> _owned = [];
    private readonly List<IDisposable> _retired = [];
    private Definition? _activeVignette;
    private RuleSet? _activeRules;
    private ModuleSet? _activeSet;
    private Func<ModuleSet, Definition, RenderResource?>? _activeTextureFor;
    private VignetteSequence? _sequence;
    private bool _appearancesChanged;
    private double _elapsed;
    private double _duration = 6.0;
    private bool _loop = true;
    private double _fadeIn = 0.45;
    private double _fadeOut;

    private readonly IdBlock _layerIds;
    private readonly IdBlock _particleIds;

    public VignettePlayer(IEngineContext engine, SceneIds ids, EnvironmentalFx fxHost)
    {
        _engine = engine;
        _layerIds = ids.Objects.Reserve(100);
        _particleIds = ids.Objects.Reserve(1_000);
        _fxHost = fxHost;
    }

    public bool IsActive => _activeVignette is not null && _layers.Count > 0;

    public Definition? ActiveVignette => _activeVignette;

    /// <summary>Active deterministic sequence model (single-plate or multi-beat), or null when stopped.</summary>
    public VignetteSequence? Sequence => _sequence;

    /// <summary>Current 0-based beat index (0 for single-plate vignettes).</summary>
    public int BeatIndex => _sequence?.BeatIndex ?? 0;

    /// <summary>Total number of beats in the active vignette (0 when stopped).</summary>
    public int BeatCount => _sequence?.BeatCount ?? 0;

    /// <summary>Caption text of the active beat, if any.</summary>
    public string? CurrentBeatText => _sequence?.CurrentBeat.Text;

    /// <summary>Speaker label of the active beat, if any.</summary>
    public string? CurrentBeatSpeaker => _sequence?.CurrentBeat.Speaker;

    /// <summary>Whether the active vignette sequence has finished playing (or was skipped).</summary>
    public bool IsFinished => _sequence?.IsFinished ?? false;

    /// <summary>Whether skipping is allowed on the active beat.</summary>
    public bool CanSkip => _sequence?.CanSkip ?? false;

    /// <summary>Returns the live playback snapshot for projection and UI controls, or null when stopped.</summary>
    public LiveVignetteState? CurrentState() => _sequence?.Snapshot();

    /// <summary>Returns true if beat layers/particles were rebuilt since the last consume call.</summary>
    public bool ConsumeAppearancesChanged()
    {
        bool dirty = _appearancesChanged;
        _appearancesChanged = false;
        return dirty;
    }

    /// <summary>Optional callback fired when a vignette enters a beat with audio cues (set, sound, voice, music).</summary>
    public Action<ModuleSet, Definition?, Definition?, Definition?>? OnBeatAudio { get; set; }

    /// <summary>
    /// Ensures <paramref name="vignette"/> is loaded and emits all active layer and
    /// foreground FX particle <see cref="AppearanceFact"/>s into <paramref name="facts"/>.
    /// </summary>
    public void Show(
        RuleSet rules,
        ModuleSet set,
        Definition vignette,
        Func<ModuleSet, Definition, RenderResource?> textureFor,
        List<AppearanceFact> facts)
    {
        if (_activeVignette != vignette)
        {
            Stop();
            Start(rules, set, vignette, textureFor);
        }

        EmitFacts(facts);
    }

    public void EmitFacts(List<AppearanceFact> facts)
    {
        if (!IsActive)
        {
            return;
        }

        for (int i = 0; i < _layers.Count; i++)
        {
            facts.Add(new AppearanceFact(_layerIds[(ulong)i], false, 0, Placed, _layers[i].Appearance, true, RenderLayer.Ui));
        }

        for (int i = 0; i < _particles.Count; i++)
        {
            facts.Add(new AppearanceFact(_particleIds[(ulong)i], false, 0, Placed, _particles[i].Appearance, true, RenderLayer.Ui));
        }
    }

    /// <summary>Advances vignette camera motion, beats, fades, sheet layers, and foreground FX particles.</summary>
    public bool Tick(PlaybackFrames frames, double deltaSeconds) =>
        Tick(frames, deltaSeconds, out _);

    /// <summary>
    /// Advances vignette camera motion, beats, fades, sheet layers, and foreground FX particles.
    /// Sets <paramref name="beatChanged"/> when a beat transition rebuilt appearances.
    /// </summary>
    public bool Tick(PlaybackFrames frames, double deltaSeconds, out bool beatChanged)
    {
        beatChanged = false;
        if (!IsActive)
        {
            return false;
        }

        bool wasFinished = _sequence?.IsFinished ?? false;
        beatChanged = _sequence is not null && _sequence.Step(deltaSeconds);
        if (beatChanged && _activeRules is not null && _activeSet is not null && _activeTextureFor is not null)
        {
            LoadCurrentBeat(_activeRules, _activeSet, _activeTextureFor);
            return true;
        }

        _elapsed = _sequence is not null ? _sequence.BeatElapsed : (_elapsed + deltaSeconds);
        bool changed = !wasFinished && (_sequence?.IsFinished ?? false);

        foreach (LayerState layer in _layers)
        {
            if (layer.Playback is SheetPlayback pb)
            {
                changed |= pb.Step(deltaSeconds) || frames.Advance(pb.Handle);
            }

            changed |= ApplyLayerTransform(layer);
        }

        if (_particles.Count > 0)
        {
            StepParticles(deltaSeconds);
            changed = true;
        }

        return changed;
    }

    /// <summary>Advances immediately to the next beat in a multi-beat vignette (returns true when state changed).</summary>
    public bool NextBeat()
    {
        if (_sequence is null)
        {
            return false;
        }

        int previousBeat = _sequence.BeatIndex;
        if (!_sequence.NextBeat())
        {
            return false;
        }

        if (_sequence.BeatIndex != previousBeat)
        {
            if (_activeRules is not null && _activeSet is not null && _activeTextureFor is not null)
            {
                LoadCurrentBeat(_activeRules, _activeSet, _activeTextureFor);
            }
        }
        else
        {
            // Finished the active beat manually without changing beats: apply final pose without re-firing entry cues.
            _elapsed = _sequence.BeatElapsed;
            foreach (LayerState layer in _layers)
            {
                ApplyLayerTransform(layer);
            }
        }

        return true;
    }

    /// <summary>Skips to the end of a skippable vignette sequence (returns true when state changed).</summary>
    public bool Skip()
    {
        if (_sequence is null)
        {
            return false;
        }

        int previousBeat = _sequence.BeatIndex;
        if (!_sequence.Skip())
        {
            return false;
        }

        if (_sequence.BeatIndex != previousBeat)
        {
            if (_activeRules is not null && _activeSet is not null && _activeTextureFor is not null)
            {
                LoadCurrentBeat(_activeRules, _activeSet, _activeTextureFor);
            }
        }
        else
        {
            // Skipped while already on the final beat: apply final pose without re-firing entry cues.
            _elapsed = _sequence.BeatElapsed;
            foreach (LayerState layer in _layers)
            {
                ApplyLayerTransform(layer);
            }
        }

        return true;
    }

    /// <summary>Stops the active vignette and queues its GPU handles for post-publish disposal.</summary>
    public void Stop()
    {
        if (_activeVignette is null && _layers.Count == 0 && _particles.Count == 0)
        {
            return;
        }

        _retired.AddRange(_owned);
        _owned.Clear();
        _layers.Clear();
        _particles.Clear();
        _activeVignette = null;
        _activeRules = null;
        _activeSet = null;
        _activeTextureFor = null;
        _sequence = null;
        _appearancesChanged = false;
        _elapsed = 0;
    }

    /// <summary>Disposes retired resources in reverse creation order after the scene without them is published.</summary>
    public void ReleaseRetired()
    {
        for (int i = _retired.Count - 1; i >= 0; i--)
        {
            if (_retired[i] is SpritePlayback or SheetPlayback)
            {
                _retired[i].Dispose();
            }
        }

        for (int i = _retired.Count - 1; i >= 0; i--)
        {
            if (_retired[i] is not (SpritePlayback or SheetPlayback))
            {
                _retired[i].Dispose();
            }
        }

        _retired.Clear();
    }

    public void Dispose()
    {
        Stop();
        ReleaseRetired();
    }

    private void Start(RuleSet rules, ModuleSet set, Definition vignette, Func<ModuleSet, Definition, RenderResource?> textureFor)
    {
        _activeVignette = vignette;
        _activeRules = rules;
        _activeSet = set;
        _activeTextureFor = textureFor;
        _sequence = VignetteSequence.Create(rules, vignette);
        LoadCurrentBeat(rules, set, textureFor);
    }

    private void LoadCurrentBeat(RuleSet rules, ModuleSet set, Func<ModuleSet, Definition, RenderResource?> textureFor)
    {
        if (_activeVignette is null || _sequence is null || _sequence.BeatCount == 0)
        {
            return;
        }

        _retired.AddRange(_owned);
        _owned.Clear();
        _layers.Clear();
        _particles.Clear();

        Definition vignette = _activeVignette;
        VignetteBeatSpec beat = _sequence.CurrentBeat;
        _elapsed = _sequence.BeatElapsed;
        _duration = beat.Duration;
        _loop = _sequence.BeatCount == 1 && _sequence.Loop;
        _fadeIn = beat.Transition == "cut" ? 0.0 : beat.FadeIn;
        _fadeOut = beat.FadeOut;

        JsonElement json = vignette.Json;
        if (json.TryGetProperty("beats", out JsonElement beatsEl)
            && beatsEl.ValueKind == JsonValueKind.Array
            && beat.Index < beatsEl.GetArrayLength())
        {
            JsonElement beatJson = beatsEl[beat.Index];
            if (beatJson.TryGetProperty("layers", out JsonElement beatLayers) && beatLayers.ValueKind == JsonValueKind.Array)
            {
                int index = 0;
                foreach (JsonElement layerJson in beatLayers.EnumerateArray())
                {
                    Definition? asset = rules.TryReference(vignette, $"{beat.LayersJsonPath}[{index}].asset");
                    if (asset is not null && textureFor(set, asset) is RenderResource texture && rules.ImageSizes.TryGetValue(asset, out (int Width, int Height) imageSize))
                    {
                        LayerState? built = BuildLayer(asset, texture, imageSize, layerJson, index);
                        if (built is not null)
                        {
                            _layers.Add(built);
                            ApplyLayerTransform(built);
                        }
                    }

                    index++;
                }
            }
            else if (beat.Picture is Definition beatPic
                && textureFor(set, beatPic) is RenderResource picTex
                && rules.ImageSizes.TryGetValue(beatPic, out (int Width, int Height) picSize))
            {
                using JsonDocument emptyLayer = JsonDocument.Parse("{}");
                LayerState? built = BuildLayer(beatPic, picTex, picSize, emptyLayer.RootElement, 0);
                if (built is not null)
                {
                    _layers.Add(built);
                    ApplyLayerTransform(built);
                }
            }
        }
        else if (json.TryGetProperty("layers", out JsonElement layersEl) && layersEl.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement layerJson in layersEl.EnumerateArray())
            {
                Definition? asset = rules.TryReference(vignette, $"$.layers[{index}].asset");
                if (asset is not null && textureFor(set, asset) is RenderResource texture && rules.ImageSizes.TryGetValue(asset, out (int Width, int Height) imageSize))
                {
                    LayerState? built = BuildLayer(asset, texture, imageSize, layerJson, index);
                    if (built is not null)
                    {
                        _layers.Add(built);
                        ApplyLayerTransform(built);
                    }
                }

                index++;
            }
        }

        for (int fxIdx = 0; fxIdx < beat.Fx.Count; fxIdx++)
        {
            BuildFxOverlay(rules, set, beat.Fx[fxIdx], textureFor, fxIdx);
        }

        _appearancesChanged = true;

        if (beat.Sound is not null || beat.Voice is not null || beat.Music is not null)
        {
            OnBeatAudio?.Invoke(set, beat.Sound, beat.Voice, beat.Music);
        }
    }

    private LayerState? BuildLayer(Definition asset, RenderResource texture, (int Width, int Height) image, JsonElement layerJson, int layerIndex)
    {
        JsonElement assetJson = asset.Json;
        (int frameWidth, int frameHeight) = image;
        int count = 1;
        if (Media.MediaOf(asset) == "sheet")
        {
            frameWidth = assetJson.GetProperty("frame_size")[0].GetInt32();
            frameHeight = assetJson.GetProperty("frame_size")[1].GetInt32();
            int cells = (image.Width / frameWidth) * (image.Height / frameHeight);
            count = assetJson.TryGetProperty("frame_count", out JsonElement declared) ? declared.GetInt32() : cells;
        }

        int columns = Math.Max(1, image.Width / frameWidth);
        SpriteAtlasFrame[] frames = new SpriteAtlasFrame[count];
        for (int f = 0; f < count; f++)
        {
            int x = (f % columns) * frameWidth;
            int y = (f / columns) * frameHeight;
            frames[f] = TextureSampling.Frame(asset, (uint)f, x, y, frameWidth, frameHeight, image, new Vector2(frameWidth, frameHeight));
        }

        SpriteAtlas atlas = _engine.Graphics.CreateSpriteAtlas(new SpriteAtlasCreateRequest(texture, frames));
        _owned.Add(atlas);

        bool additive = layerJson.TryGetProperty("blend", out JsonElement blendEl) && blendEl.GetString() == "additive";
        SpriteMaterialDescriptor mat = new(
            SpriteLightingMode.Unlit,
            default,
            default,
            0f,
            0f,
            SpriteAlphaMode.Blend,
            0f,
            SpriteShadowPolicy.None,
            additive ? SpriteBlendMode.Additive : SpriteBlendMode.Alpha,
            0f,
            default,
            Vector3.Zero,
            0f,
            default,
            0f,
            false);

        float opacityFrom = OptionalFloat(layerJson, "opacity_from", 1.0f);
        float opacityTo = OptionalFloat(layerJson, "opacity_to", opacityFrom);
        float initialAlpha = Math.Clamp((opacityFrom + opacityTo) * 0.5f, 0.05f, 1.0f);
        int sortOrder = 100 + layerIndex;

        Appearance sprite = _engine.Graphics.CreateSpriteFromAtlas(new SpriteFromAtlasRequest(
            atlas,
            0,
            new Vector2(0.5f, 0.5f),
            Vector2.One,
            BillboardMode.None,
            SpriteSizeMode.Pixel,
            sortOrder,
            SpriteDepthPolicy.DepthTestOff,
            new Color(1f, 1f, 1f, initialAlpha),
            mat));
        _owned.Add(sprite);

        SheetPlayback? playback = null;
        if (SheetAnimationTiming.TryReadFirst(asset, out _, out SheetAnimationClip clip))
        {
            playback = SheetPlayback.Start(_engine.Graphics, sprite, atlas, count, clip);
            _owned.Add(playback);
        }

        Vector2 panFrom = OptionalVec2(layerJson, "pan_from", Vector2.Zero);
        Vector2 panTo = OptionalVec2(layerJson, "pan_to", panFrom);
        float zoomFrom = OptionalFloat(layerJson, "zoom_from", 1.0f);
        float zoomTo = OptionalFloat(layerJson, "zoom_to", zoomFrom);
        float depth = OptionalFloat(layerJson, "depth", 0.0f);
        double delay = layerJson.TryGetProperty("delay", out JsonElement delayEl) ? Math.Max(0.0, delayEl.GetDouble()) : 0.0;
        string easing = layerJson.TryGetProperty("easing", out JsonElement easingEl) ? easingEl.GetString() ?? "ease_in_out" : "ease_in_out";
        string fitName = layerJson.TryGetProperty("fit", out JsonElement fitEl) ? fitEl.GetString() ?? "cover" : "cover";
        SpriteViewportFit fit = fitName == "contain" ? SpriteViewportFit.Contain : SpriteViewportFit.Stretch;

        return new LayerState(
            atlas,
            sprite,
            playback,
            mat,
            sortOrder,
            depth,
            panFrom,
            panTo,
            zoomFrom,
            zoomTo,
            opacityFrom,
            opacityTo,
            delay,
            easing,
            fit,
            initialAlpha);
    }

    private bool ApplyLayerTransform(LayerState layer)
    {
        double localTime = Math.Max(0.0, _elapsed - layer.Delay);
        double rawT = localTime / _duration;
        double progress;
        if (_loop)
        {
            // Smooth ping-pong cycle: 0 -> 1 -> 0 so looping vignettes never jump.
            double phase = rawT % 2.0;
            progress = phase <= 1.0 ? phase : 2.0 - phase;
        }
        else
        {
            progress = Math.Clamp(rawT, 0.0, 1.0);
        }

        float t = (float)Ease(progress, layer.Easing);

        // Subtle continuous parallax breathing scaled by layer depth.
        float breathX = (float)(Math.Sin(_elapsed * 0.75) * 0.014 * layer.Depth);
        float breathY = (float)(Math.Cos(_elapsed * 0.55) * 0.008 * layer.Depth);

        Vector2 pan = Vector2.Lerp(layer.PanFrom, layer.PanTo, t) + new Vector2(breathX, breathY);
        float zoom = layer.ZoomFrom + ((layer.ZoomTo - layer.ZoomFrom) * t);

        float globalFade = 1f;
        if (_fadeIn > 0.001)
        {
            globalFade *= (float)Math.Clamp(_elapsed / _fadeIn, 0.0, 1.0);
        }

        if (!_loop && _fadeOut > 0.001 && _elapsed > _duration - _fadeOut)
        {
            globalFade *= (float)Math.Clamp((_duration - _elapsed) / _fadeOut, 0.0, 1.0);
        }

        float layerFade = _elapsed < layer.Delay ? 0f : 1f;
        float alpha = Math.Clamp((layer.OpacityFrom + ((layer.OpacityTo - layer.OpacityFrom) * t)) * globalFade * layerFade, 0f, 1f);

        Vector2 size = new(zoom, zoom);
        Vector2 pos = new(((1f - zoom) * 0.5f) + pan.X, ((1f - zoom) * 0.5f) + pan.Y);
        _engine.Graphics.SetSpriteViewport(new SpriteViewportUpdateRequest(
            layer.Appearance,
            true,
            pos,
            size,
            new Vector2(0.5f, 0.5f),
            layer.Fit));

        if (Math.Abs(alpha - layer.LastAlpha) >= 0.015f)
        {
            layer.LastAlpha = alpha;
        }

        return true;
    }

    private void BuildFxOverlay(RuleSet rules, ModuleSet set, Definition fxDef, Func<ModuleSet, Definition, RenderResource?> textureFor, int fxIndex)
    {
        if (!fxDef.Json.TryGetProperty("particles", out JsonElement emitters) || emitters.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        int emitterIndex = 0;
        foreach (JsonElement em in emitters.EnumerateArray())
        {
            RenderResource? tex = null;
            if (rules.TryReference(fxDef, $"$.particles[{emitterIndex}].sprite") is Definition spriteAsset)
            {
                tex = textureFor(set, spriteAsset);
            }

            tex ??= _fxHost.Builder.SoftDot();
            SpriteAtlas atlas = _engine.Graphics.CreateSpriteAtlas(new SpriteAtlasCreateRequest(
                tex,
                new[] { new SpriteAtlasFrame(0, Vector2.Zero, Vector2.One, true, new Vector2(16f, 16f)) }));
            _owned.Add(atlas);

            bool additive = !em.TryGetProperty("blend", out JsonElement blendEl) || blendEl.GetString() != "alpha";
            Color startColor = new(1.0f, 0.78f, 0.34f, 0.92f);
            if (em.TryGetProperty("color_curve", out JsonElement cc) && cc.ValueKind == JsonValueKind.Array && cc.GetArrayLength() > 0)
            {
                JsonElement pick = cc.GetArrayLength() > 1 ? cc[1] : cc[0];
                startColor = ParseColor(pick, "color", startColor);
            }

            Vector3 velMin = OptionalVec3(em, "velocity_min", new Vector3(-0.08f, 0.14f, 0f));
            Vector3 velMax = OptionalVec3(em, "velocity_max", new Vector3(0.08f, 0.32f, 0f));
            float baseSize = 0.055f;
            if (em.TryGetProperty("size_curve", out JsonElement sc) && sc.ValueKind == JsonValueKind.Array && sc.GetArrayLength() > 0 && sc[0].TryGetProperty("value", out JsonElement sv))
            {
                baseSize = (float)sv.GetDouble();
            }

            float sizeMin = Math.Clamp(baseSize * 0.14f, 0.006f, 0.015f);
            float lifeMax = 2.4f;
            if (em.TryGetProperty("lifetime", out JsonElement lt) && lt.ValueKind == JsonValueKind.Array && lt.GetArrayLength() >= 2)
            {
                lifeMax = Math.Clamp((float)lt[1].GetDouble() * 1.4f, 0.9f, 5.0f);
            }

            SpriteMaterialDescriptor mat = new(
                SpriteLightingMode.Unlit,
                default,
                default,
                0f,
                0f,
                SpriteAlphaMode.Blend,
                0f,
                SpriteShadowPolicy.None,
                additive ? SpriteBlendMode.Additive : SpriteBlendMode.Alpha,
                0f,
                default,
                new Vector3(startColor.R, startColor.G, startColor.B),
                additive ? 0.55f : 0f,
                default,
                0f,
                false);

            uint seed = (uint)(0x9E3779B9u ^ (uint)((fxIndex * 31) + (emitterIndex * 7) + 13));
            for (int p = 0; p < MaxFxParticlesPerEmitter; p++)
            {
                float r0 = NextFloat(ref seed);
                float r1 = NextFloat(ref seed);
                float r2 = NextFloat(ref seed);
                float r3 = NextFloat(ref seed);

                // Map 3D Y-up emitter velocity to 2D viewport Y-down (positive Y in 3D rises => negative viewport Y).
                float vx = (velMin.X + ((velMax.X - velMin.X) * r2)) * 0.16f;
                float vy = -(velMin.Y + ((velMax.Y - velMin.Y) * r3)) * 0.24f;
                if (Math.Abs(vy) < 0.02f)
                {
                    vy = -0.07f;
                }

                float scale = sizeMin * (0.65f + (r2 * 0.9f));
                Appearance app = _engine.Graphics.CreateSpriteFromAtlas(new SpriteFromAtlasRequest(
                    atlas,
                    0,
                    new Vector2(0.5f, 0.5f),
                    Vector2.One,
                    BillboardMode.None,
                    SpriteSizeMode.Pixel,
                    120 + p,
                    SpriteDepthPolicy.DepthTestOff,
                    startColor,
                    mat));
                _owned.Add(app);

                FxParticle particle = new(
                    app,
                    x: r0,
                    y: r1,
                    vx: vx,
                    vy: vy,
                    size: scale,
                    age: r1 * lifeMax,
                    lifetime: lifeMax * (0.7f + (r3 * 0.6f)),
                    swayPhase: r0 * MathF.Tau);
                _particles.Add(particle);
                UpdateParticleViewport(particle);
            }

            emitterIndex++;
        }
    }

    private void StepParticles(double dt)
    {
        float fdt = (float)dt;
        for (int i = 0; i < _particles.Count; i++)
        {
            FxParticle p = _particles[i];
            p.Age += fdt;
            p.X += (p.Vx + (MathF.Sin((float)_elapsed * 1.8f + p.SwayPhase) * 0.025f)) * fdt;
            p.Y += p.Vy * fdt;

            if (p.Age >= p.Lifetime || p.Y < -0.08f || p.Y > 1.08f)
            {
                p.Age = 0f;
                p.Y = p.Vy < 0f ? 1.04f : -0.04f;
                p.X = ((p.X + 0.37f) % 1.0f + 1.0f) % 1.0f;
            }
            else if (p.X < -0.05f)
            {
                p.X += 1.1f;
            }
            else if (p.X > 1.05f)
            {
                p.X -= 1.1f;
            }

            UpdateParticleViewport(p);
        }
    }

    private void UpdateParticleViewport(FxParticle p)
    {
        float lifeT = Math.Clamp(p.Age / Math.Max(0.1f, p.Lifetime), 0f, 1f);
        float pulse = MathF.Sin(lifeT * MathF.PI);
        float sz = Math.Max(0.004f, p.Size * (0.55f + (0.65f * pulse)));
        _engine.Graphics.SetSpriteViewport(new SpriteViewportUpdateRequest(
            p.Appearance,
            true,
            new Vector2(p.X - (sz * 0.5f), p.Y - (sz * 0.5f)),
            new Vector2(sz, sz * 1.5f),
            new Vector2(0.5f, 0.5f),
            SpriteViewportFit.Contain));
    }

    private static double Ease(double t, string easing) => easing switch
    {
        "linear" => t,
        "ease_out" => 1.0 - Math.Pow(1.0 - t, 3.0),
        _ => t < 0.5 ? 2.0 * t * t : 1.0 - (Math.Pow((-2.0 * t) + 2.0, 2.0) / 2.0),
    };

    private static float NextFloat(ref uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return (state & 0x00FFFFFFu) / (float)0x01000000u;
    }

    private static float OptionalFloat(JsonElement obj, string name, float fallback) =>
        obj.TryGetProperty(name, out JsonElement el) ? (float)el.GetDouble() : fallback;

    private static Vector2 OptionalVec2(JsonElement obj, string name, Vector2 fallback) =>
        obj.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.Array && el.GetArrayLength() >= 2
            ? new Vector2((float)el[0].GetDouble(), (float)el[1].GetDouble())
            : fallback;

    private static Vector3 OptionalVec3(JsonElement obj, string name, Vector3 fallback) =>
        obj.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.Array && el.GetArrayLength() >= 3
            ? new Vector3((float)el[0].GetDouble(), (float)el[1].GetDouble(), (float)el[2].GetDouble())
            : fallback;

    private static Color ParseColor(JsonElement obj, string name, Color fallback)
    {
        if (!obj.TryGetProperty(name, out JsonElement el) || el.GetString() is not string hex)
        {
            return fallback;
        }

        string s = hex.Trim().TrimStart('#');
        if (s.Length is not (6 or 8))
        {
            return fallback;
        }

        if (!byte.TryParse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r)
            || !byte.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g)
            || !byte.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            return fallback;
        }

        byte a = 255;
        if (s.Length == 8)
        {
            byte.TryParse(s[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out a);
        }

        return new Color(r / 255f, g / 255f, b / 255f, a / 255f);
    }

    private sealed class LayerState(
        SpriteAtlas atlas,
        Appearance appearance,
        SheetPlayback? playback,
        SpriteMaterialDescriptor material,
        int sortOrder,
        float depth,
        Vector2 panFrom,
        Vector2 panTo,
        float zoomFrom,
        float zoomTo,
        float opacityFrom,
        float opacityTo,
        double delay,
        string easing,
        SpriteViewportFit fit,
        float lastAlpha)
    {
        public SpriteAtlas Atlas { get; } = atlas;
        public Appearance Appearance { get; } = appearance;
        public SheetPlayback? Playback { get; } = playback;
        public SpriteMaterialDescriptor Material { get; } = material;
        public int SortOrder { get; } = sortOrder;
        public float Depth { get; } = depth;
        public Vector2 PanFrom { get; } = panFrom;
        public Vector2 PanTo { get; } = panTo;
        public float ZoomFrom { get; } = zoomFrom;
        public float ZoomTo { get; } = zoomTo;
        public float OpacityFrom { get; } = opacityFrom;
        public float OpacityTo { get; } = opacityTo;
        public double Delay { get; } = delay;
        public string Easing { get; } = easing;
        public SpriteViewportFit Fit { get; } = fit;
        public float LastAlpha { get; set; } = lastAlpha;
    }

    private sealed class FxParticle(
        Appearance appearance,
        float x,
        float y,
        float vx,
        float vy,
        float size,
        float age,
        float lifetime,
        float swayPhase)
    {
        public Appearance Appearance { get; } = appearance;
        public float X { get; set; } = x;
        public float Y { get; set; } = y;
        public float Vx { get; } = vx;
        public float Vy { get; } = vy;
        public float Size { get; } = size;
        public float Age { get; set; } = age;
        public float Lifetime { get; } = lifetime;
        public float SwayPhase { get; } = swayPhase;
    }
}
