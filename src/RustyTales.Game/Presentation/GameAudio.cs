using RustyTales.Core.Domains;
using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;
using RustyTales.Presentation.Scene;

namespace RustyTales.Game.Presentation;

/// <summary>
/// The session's audio through Engine audio:
/// - Four independent Engine buses: Music, Sfx, Ambient, and Ui.
/// - One-shot event, combat, exploration, and UI cues (single audio assets or
///   randomized <c>sound_bank</c>s with bounded pitch/gain variation &amp; cooldown,
///   driven by a presentation-only PRNG isolated from Core gameplay RNG).
/// - Looping campaign music on the Music bus.
/// - Looping area ambient beds (<c>area.atmosphere.ambient</c>) on the Ambient bus.
/// - Looping spatial 3D emitters (<c>area.cells[].sounds[]</c>, <c>area.cells[].prop.sound</c>)
///   realized via Engine <see cref="AudioEmitterKind.World3d"/>, <see cref="AudioRolloff"/>,
///   and <see cref="AudioAcoustics"/>.
/// - The loops of an area's smoke, water and fire (<see cref="FlowLoop"/>), which come and go softly.
/// </summary>
internal sealed class GameAudio(IEngineContext engine, ModuleLibrary library) : IDisposable
{
    private readonly Dictionary<string, AudioClip?> _clips = [];

    /// <summary>One-shot sounds not yet finished, by signal, with their clips: a clip can't be released while one plays.</summary>
    private readonly Dictionary<ulong, AudioClip> _sounding = [];

    /// <summary>Presentation-only PRNG state for sound bank clip/pitch/gain variation (never touches Core RNG).</summary>
    private uint _bankRng = 0x5A17_A0D1u;
    private readonly Dictionary<string, int> _lastBankClip = [];
    private readonly Dictionary<string, long> _lastBankPlayMs = [];

    private ulong _lastFact;
    private AudioVoice? _music;
    private Definition? _playingMusic;
    private AudioVoice? _ambient;
    private string? _ambientKey;
    private string? _spatialAreaKey;
    private readonly List<SpatialEmitter> _spatialEmitters = [];
    private readonly Dictionary<int, (string Signature, AudioVoice Voice)> _prefabVoices = [];
    private readonly Dictionary<FlowLoop, FlowVoice> _flowVoices = [];
    private ulong _signals;
    private (float Music, float Sound, float Ambient, float Ui)? _volumes;

    /// <summary>Plays queued one-shots, updates music, ambient beds, spatial emitters, and bus volumes.</summary>
    /// <param name="seconds">How long it is since the last time, for what grows louder and softer.</param>
    public void Update(GameSession session, float seconds = 0)
    {
        if (_volumes != (session.MusicVolume, session.SoundVolume, session.AmbientVolume, session.UiVolume))
        {
            _volumes = (session.MusicVolume, session.SoundVolume, session.AmbientVolume, session.UiVolume);
            engine.Audio.SetBusVolume(new AudioBusVolumeRequest(AudioBus.Music, session.MusicVolume));
            engine.Audio.SetBusVolume(new AudioBusVolumeRequest(AudioBus.Sfx, session.SoundVolume));
            engine.Audio.SetBusVolume(new AudioBusVolumeRequest(AudioBus.Ambient, session.AmbientVolume));
            engine.Audio.SetBusVolume(new AudioBusVolumeRequest(AudioBus.Ui, session.UiVolume));
        }

        Finished();

        // Deduplicate identical sound+bus pairs within a single update tick to avoid loud stacking.
        HashSet<(string Id, AudioBus Bus)> playedThisTick = [];
        foreach (GameSession.QueuedSound queued in session.TakeSounds())
        {
            AudioBus defaultBus = queued.BusOverride ?? AudioBus.Sfx;
            if (!playedThisTick.Add((queued.Sound.QualifiedId, defaultBus)))
            {
                continue;
            }

            if (ResolveOneShot(queued.SourceSet, queued.Sound, defaultBus) is var (clip, bus, volume, pitch))
            {
                float finalVolume = Math.Clamp(volume * queued.VolumeScale, 0f, 4f);
                float finalPitch = Math.Clamp(pitch * queued.PitchScale, 0.25f, 4f);
                AudioSourceDescriptor descriptor = queued.WorldPos is Vector3 worldPos
                    ? SpatialOneShotSource(clip, bus, finalVolume, finalPitch, worldPos, queued.SpatialRange)
                    : GlobalSource(clip, bus, finalVolume, finalPitch, looping: false);
                AudioSignalHandle signal = engine.Audio.Emit(new AudioEmitRequest(
                    $"tales.sound.{++_signals}",
                    descriptor));
                _sounding[signal.Value] = clip;
            }
        }

        UpdateMusic(session);
        UpdateAmbient(session);
        UpdateSpatialEmitters(session, seconds);
    }

    /// <summary>
    /// Releases music, ambient beds, spatial emitters, and clips. A clip whose
    /// one-shot sound is still playing can't be released; at shutdown the Engine
    /// ends it with the product.
    /// </summary>
    public void Dispose()
    {
        StopMusic();
        StopAmbient();
        StopSpatialEmitters();
        Finished();
        HashSet<AudioClip> playing = [.. _sounding.Values];
        foreach (AudioClip? clip in _clips.Values)
        {
            if (clip is not null && !playing.Contains(clip))
            {
                clip.Dispose();
            }
        }

        _clips.Clear();
    }

    private void UpdateMusic(GameSession session)
    {
        Definition? music = session.Runner is CampaignRunner runner
            ? runner.State.Music
            : session.Screen == Screen.CampaignTitle && session.Rules is RuleSet rules
                ? CampaignTitleScreen.Read(rules, session.Campaign)?.MusicAsset
                : null;
        if (music == _playingMusic)
        {
            return;
        }

        StopMusic();
        if (music is not null && session.Set is ModuleSet loaded && Clip(loaded, music) is AudioClip track)
        {
            _music = engine.Audio.CreateVoice(GlobalSource(track, AudioBus.Music, 1f, 1f, looping: true));
            _playingMusic = music;
        }
    }

    private void UpdateAmbient(GameSession session)
    {
        if (session.Runner is not CampaignRunner runner
            || session.Set is not ModuleSet set
            || session.Rules is not RuleSet rules
            || session.Screen is not (Screen.Play or Screen.Combat))
        {
            StopAmbient();
            return;
        }

        Definition area = runner.State.Area;
        ResolvedAreaAtmosphere resolved = AreaAtmosphereResolver.Resolve(area, runner.State.Campaign, runtime: runner.State.Features.AtmosphereOverrides.GetValueOrDefault(area.QualifiedId));
        if (resolved.AmbientOwner is not Definition ambOwner
            || resolved.Ambient is not JsonElement ambEl
            || rules.TryReference(ambOwner, "$.atmosphere.ambient.sound") is not Definition soundRef)
        {
            StopAmbient();
            return;
        }

        float volume = OptionalFloat(ambEl, "volume", 0.65f);
        float pitch = OptionalFloat(ambEl, "pitch", 1f);
        string key = $"{area.QualifiedId}|{soundRef.QualifiedId}|{volume:F3}|{pitch:F3}";
        if (key == _ambientKey)
        {
            return;
        }

        StopAmbient();
        if (ResolveLooping(set, soundRef, AudioBus.Ambient, volume, pitch) is var (clip, bus, finalVolume, finalPitch))
        {
            _ambient = engine.Audio.CreateVoice(GlobalSource(clip, bus, finalVolume, finalPitch, looping: true));
            _ambientKey = key;
        }
    }

    private void UpdateSpatialEmitters(GameSession session, float seconds)
    {
        if (session.Runner is not CampaignRunner runner
            || session.Set is not ModuleSet set
            || session.Rules is not RuleSet rules
            || session.Screen != Screen.Play)
        {
            StopSpatialEmitters();
            return;
        }

        Definition area = runner.State.Area;
        string areaKey = area.QualifiedId;
        if (_spatialAreaKey != areaKey)
        {
            StopSpatialEmitters();
            _spatialAreaKey = areaKey;
            BuildSpatialEmitters(rules, set, area);
        }

        foreach (SpatialEmitter emitter in _spatialEmitters)
        {
            bool active = emitter.Kind switch
            {
                SpatialKind.Cell => runner.Grid.IsCellSoundVisible(area, emitter.CellIndex, emitter.SoundIndex),
                SpatialKind.Prop => runner.Grid.IsCellPropVisible(area, emitter.CellIndex),
                _ => false,
            };

            if (active && emitter.Voice is null)
            {
                if (ResolveLooping(set, emitter.SoundRef, AudioBus.Ambient, emitter.Volume, emitter.Pitch) is var (clip, bus, finalVolume, finalPitch))
                {
                    emitter.Voice = engine.Audio.CreateVoice(SpatialSource(
                        clip,
                        bus,
                        finalVolume,
                        finalPitch,
                        emitter.Position,
                        emitter.Range,
                        emitter.Rolloff,
                        emitter.Acoustics));
                }
            }
            else if (!active && emitter.Voice is not null)
            {
                emitter.Voice.Dispose();
                emitter.Voice = null;
            }
        }

        UpdatePrefabSpatialVoices(set, runner, area);
        UpdateFlowVoices(rules, set, area, runner.Flows is VoxelFlows flows && flows.Area == areaKey ? flows.Heard : [], seconds);
    }

    /// <summary>Lets the loops of smoke, water and fire come, go and change softly: a level that jumps clicks.</summary>
    private void UpdateFlowVoices(RuleSet rules, ModuleSet set, Definition area, IReadOnlyList<(FlowLoop Loop, float Loudness)> heard, float seconds)
    {
        const float fadeSeconds = 0.6f, leastStep = 0.01f;
        foreach ((FlowLoop loop, float loudness) in heard)
        {
            if (!_flowVoices.ContainsKey(loop)
                && loudness > 0
                && (rules.Find(DefinitionTypes.SoundBank, loop.Sound.Id, out _, area.Module) ?? rules.Find(DefinitionTypes.Asset, loop.Sound.Id, out _, area.Module)) is Definition sound
                && ResolveLooping(set, sound, AudioBus.Ambient, (float)loop.Sound.Volume, (float)loop.Sound.Pitch) is var (clip, bus, volume, pitch))
            {
                AudioSourceDescriptor source = SpatialSource(clip, bus, volume, pitch * Detune(), loop.At, MathF.Max(1, (float)loop.Sound.Range), RolloffOf(loop.Sound.Rolloff), AcousticsOf(loop.Sound.Acoustics));
                _flowVoices[loop] = new FlowVoice(source, engine.Audio.CreateVoice(source with { Volume = 0 }));
            }
        }

        foreach ((FlowLoop loop, FlowVoice voice) in _flowVoices.ToList())
        {
            float wanted = heard.FirstOrDefault(one => one.Loop == loop).Loudness;
            voice.Level += Math.Clamp(wanted - voice.Level, -seconds / fadeSeconds, seconds / fadeSeconds);
            if (voice.Level <= 0 && wanted <= 0)
            {
                voice.Voice.Dispose();
                _flowVoices.Remove(loop);
            }
            else if (MathF.Abs(voice.Level - voice.Told) >= leastStep)
            {
                voice.Told = voice.Level;
                engine.Audio.UpdateVoice(new AudioVoiceUpdateRequest(voice.Voice, voice.Source with { Volume = voice.Source.Volume * voice.Level }));
            }
        }

        // Two of the same loop that begin together would sound as one with a hollow in it.
        float Detune() => SampleRange(0.96f, 1.04f);
    }

    private void UpdatePrefabSpatialVoices(ModuleSet set, CampaignRunner runner, Definition area)
    {
        HashSet<int> activeCells = [];
        if (area.Json.TryGetProperty("cells", out JsonElement cells))
        {
            int count = cells.GetArrayLength();
            for (int cellIndex = 0; cellIndex < count; cellIndex++)
            {
                ResolvedCellPrefab? resolved = runner.Prefabs.ResolveCellPrefab(area, cellIndex);
                if (resolved is not { Visible: true, Sound: ResolvedPrefabSound ps })
                {
                    continue;
                }

                activeCells.Add(cellIndex);
                string sig = $"{resolved.Prefab.QualifiedId}|{resolved.StateId}|{ps.Sound.QualifiedId}|{ps.Volume:F2}|{ps.Pitch:F2}|{ps.Range:F2}";
                if (_prefabVoices.TryGetValue(cellIndex, out (string Signature, AudioVoice Voice) existing))
                {
                    if (existing.Signature == sig)
                    {
                        continue;
                    }

                    existing.Voice.Dispose();
                    _prefabVoices.Remove(cellIndex);
                }

                if (ResolveLooping(set, ps.Sound, AudioBus.Ambient, ps.Volume, ps.Pitch) is var (clip, bus, vol, pitch))
                {
                    Vector3 pos = new(
                        resolved.X + 0.5f + resolved.OffsetX + ps.OffsetX,
                        0.5f + resolved.OffsetY + ps.OffsetY,
                        resolved.Y + 0.5f + resolved.OffsetZ + ps.OffsetZ);
                    AudioVoice voice = engine.Audio.CreateVoice(SpatialSource(clip, bus, vol, pitch, pos, ps.Range, RolloffOf(ps.Rolloff), AcousticsOf(ps.Acoustics)));
                    _prefabVoices[cellIndex] = (sig, voice);
                }
            }
        }

        List<int> stale = _prefabVoices.Keys.Where(k => !activeCells.Contains(k)).ToList();
        foreach (int cellIndex in stale)
        {
            _prefabVoices[cellIndex].Voice.Dispose();
            _prefabVoices.Remove(cellIndex);
        }
    }

    private void BuildSpatialEmitters(RuleSet rules, ModuleSet set, Definition area)
    {
        if (!area.Json.TryGetProperty("cells", out JsonElement cells))
        {
            return;
        }

        int cellIndex = 0;
        foreach (JsonElement cell in cells.EnumerateArray())
        {
            JsonElement at = cell.GetProperty("at");
            int cx = at[0].GetInt32();
            int cy = at[1].GetInt32();
            Vector3 cellBase = new(cx + 0.5f, 0.5f, cy + 0.5f);

            if (cell.TryGetProperty("sounds", out JsonElement sounds))
            {
                int soundIndex = 0;
                foreach (JsonElement entry in sounds.EnumerateArray())
                {
                    string path = $"$.cells[{cellIndex}].sounds[{soundIndex}]";
                    if (rules.TryReference(area, $"{path}.sound") is Definition soundRef)
                    {
                        _spatialEmitters.Add(ReadSpatialEmitter(SpatialKind.Cell, cellIndex, soundIndex, cellBase, entry, soundRef));
                    }

                    soundIndex++;
                }
            }

            if (cell.TryGetProperty("prop", out JsonElement prop)
                && prop.TryGetProperty("sound", out JsonElement propSound)
                && rules.TryReference(area, $"$.cells[{cellIndex}].prop.sound.sound") is Definition propSoundRef)
            {
                _spatialEmitters.Add(ReadSpatialEmitter(SpatialKind.Prop, cellIndex, -1, cellBase, propSound, propSoundRef));
            }

            cellIndex++;
        }

        _ = set;
    }

    private static SpatialEmitter ReadSpatialEmitter(SpatialKind kind, int cellIndex, int soundIndex, Vector3 cellBase, JsonElement obj, Definition soundRef)
    {
        Vector3 offset = obj.TryGetProperty("offset", out JsonElement off)
            ? new Vector3((float)off[0].GetDouble(), (float)off[1].GetDouble(), (float)off[2].GetDouble())
            : Vector3.Zero;
        float volume = OptionalFloat(obj, "volume", 0.85f);
        float pitch = OptionalFloat(obj, "pitch", 1f);
        float range = OptionalFloat(obj, "range", 8f);
        return new SpatialEmitter(kind, cellIndex, soundIndex, cellBase + offset, soundRef, volume, pitch, range, RolloffOf(Name("rolloff")), AcousticsOf(Name("acoustics")));

        string? Name(string field) => obj.TryGetProperty(field, out JsonElement name) ? name.GetString() : null;
    }

    private static AudioRolloff RolloffOf(string? name) => name == "linear_db" ? AudioRolloff.LinearDecibels : AudioRolloff.Linear;

    private static AudioAcoustics AcousticsOf(string? name) => name == "dry" ? AudioAcoustics.Dry : AudioAcoustics.World;

    private (AudioClip Clip, AudioBus Bus, float Volume, float Pitch)? ResolveOneShot(ModuleSet set, Definition soundOrBank, AudioBus defaultBus)
    {
        if (soundOrBank.Type == DefinitionTypes.Asset)
        {
            return Clip(set, soundOrBank) is AudioClip clip ? (clip, defaultBus, 1f, 1f) : null;
        }

        if (soundOrBank.Type != DefinitionTypes.SoundBank || set.Rules is not RuleSet rules)
        {
            return null;
        }

        JsonElement json = soundOrBank.Json;
        if (json.TryGetProperty("cooldown_ms", out JsonElement cdEl))
        {
            int cooldownMs = cdEl.GetInt32();
            long now = Environment.TickCount64;
            if (cooldownMs > 0
                && _lastBankPlayMs.TryGetValue(soundOrBank.QualifiedId, out long lastMs)
                && now - lastMs < cooldownMs)
            {
                return null;
            }

            _lastBankPlayMs[soundOrBank.QualifiedId] = now;
        }

        return PickFromBank(set, rules, soundOrBank, defaultBus, 1f, 1f);
    }

    private (AudioClip Clip, AudioBus Bus, float Volume, float Pitch)? ResolveLooping(
        ModuleSet set,
        Definition soundOrBank,
        AudioBus defaultBus,
        float volumeScale,
        float pitchScale)
    {
        if (soundOrBank.Type == DefinitionTypes.Asset)
        {
            return Clip(set, soundOrBank) is AudioClip clip
                ? (clip, defaultBus, Math.Clamp(volumeScale, 0f, 2f), Math.Clamp(pitchScale, 0.25f, 4f))
                : null;
        }

        if (soundOrBank.Type != DefinitionTypes.SoundBank || set.Rules is not RuleSet rules)
        {
            return null;
        }

        return PickFromBank(set, rules, soundOrBank, defaultBus, volumeScale, pitchScale);
    }

    private (AudioClip Clip, AudioBus Bus, float Volume, float Pitch)? PickFromBank(
        ModuleSet set,
        RuleSet rules,
        Definition bank,
        AudioBus defaultBus,
        float volumeScale,
        float pitchScale)
    {
        JsonElement json = bank.Json;
        int clipCount = json.GetProperty("clips").GetArrayLength();
        if (clipCount == 0)
        {
            return null;
        }

        int picked = NextInt(clipCount);
        if (clipCount > 1 && _lastBankClip.TryGetValue(bank.QualifiedId, out int last) && picked == last)
        {
            picked = (picked + 1) % clipCount;
        }

        _lastBankClip[bank.QualifiedId] = picked;
        if (rules.TryReference(bank, $"$.clips[{picked}]") is not Definition clipDef
            || Clip(set, clipDef) is not AudioClip clip)
        {
            return null;
        }

        float vol = 1f;
        if (json.TryGetProperty("volume", out JsonElement volRange))
        {
            vol = SampleRange((float)volRange[0].GetDouble(), (float)volRange[1].GetDouble());
        }

        float pitch = 1f;
        if (json.TryGetProperty("pitch", out JsonElement pitchRange))
        {
            pitch = SampleRange((float)pitchRange[0].GetDouble(), (float)pitchRange[1].GetDouble());
        }

        AudioBus bus = json.TryGetProperty("bus", out JsonElement busEl) ? ParseBus(busEl.GetString()!, defaultBus) : defaultBus;
        return (clip, bus, Math.Clamp(vol * volumeScale, 0f, 2f), Math.Clamp(pitch * pitchScale, 0.25f, 4f));
    }

    private uint NextUInt()
    {
        uint x = _bankRng;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _bankRng = x;
        return x;
    }

    private int NextInt(int exclusiveMax) => (int)(NextUInt() % (uint)exclusiveMax);

    private float SampleRange(float min, float max)
    {
        if (max <= min)
        {
            return min;
        }

        float t = (NextUInt() & 0x00FF_FFFFu) / (float)0x0100_0000u;
        return min + ((max - min) * t);
    }

    private static AudioBus ParseBus(string name, AudioBus fallback) => name switch
    {
        "sfx" => AudioBus.Sfx,
        "ambient" => AudioBus.Ambient,
        "ui" => AudioBus.Ui,
        "music" => AudioBus.Music,
        _ => fallback,
    };

    private static float OptionalFloat(JsonElement obj, string name, float fallback) =>
        obj.TryGetProperty(name, out JsonElement el) ? (float)el.GetDouble() : fallback;

    /// <summary>Forgets the one-shot sounds the Engine reports finished (or failed).</summary>
    private void Finished()
    {
        foreach (AudioRealizationFact fact in engine.Audio.ReadRealization().Facts.Span)
        {
            if (fact.FactId <= _lastFact)
            {
                continue;
            }

            _lastFact = fact.FactId;
            _sounding.Remove(fact.SignalHandle);
        }
    }

    private void StopMusic()
    {
        _music?.Dispose();
        _music = null;
        _playingMusic = null;
    }

    private void StopAmbient()
    {
        _ambient?.Dispose();
        _ambient = null;
        _ambientKey = null;
    }

    private void StopSpatialEmitters()
    {
        foreach (SpatialEmitter emitter in _spatialEmitters)
        {
            emitter.Voice?.Dispose();
            emitter.Voice = null;
        }

        _spatialEmitters.Clear();
        foreach ((_, AudioVoice voice) in _prefabVoices.Values)
        {
            voice.Dispose();
        }

        _prefabVoices.Clear();
        foreach (FlowVoice voice in _flowVoices.Values)
        {
            voice.Voice.Dispose();
        }

        _flowVoices.Clear();
        _spatialAreaKey = null;
    }

    /// <summary>The asset's clip, or null when its module can't be opened.</summary>
    private AudioClip? Clip(ModuleSet set, Definition asset)
    {
        ModuleSource source = set.LoadOrder.First(loaded => loaded.Manifest.Id == asset.Module).Manifest.Source;
        string key = $"{asset.QualifiedId}@{source.CacheKey}";
        if (!_clips.TryGetValue(key, out AudioClip? clip))
        {
            string file = asset.Json.GetProperty("file").GetString()!;
            clip = library.ReadModule(source.Location, bundle =>
            {
                using ContentReference reference = bundle.OpenReference(file);
                return engine.Audio.OpenClipFromContent(new AudioClipFromContentRequest(reference));
            });
            _clips[key] = clip;
        }

        return clip;
    }

    /// <summary>A sound heard everywhere alike (no position, no panning).</summary>
    private static AudioSourceDescriptor GlobalSource(AudioClip clip, AudioBus bus, float volume, float pitch, bool looping)
    {
        return new AudioSourceDescriptor(clip, bus, volume, pitch, looping, 0f, 1f, AudioRolloff.Linear, 0f, AudioEmitterKind.Global2d, Vector3.Zero, 0, Vector3.Zero, AudioAcoustics.Dry);
    }

    /// <summary>A 3D world-positioned one-shot sound with distance attenuation.</summary>
    private static AudioSourceDescriptor SpatialOneShotSource(
        AudioClip clip,
        AudioBus bus,
        float volume,
        float pitch,
        Vector3 position,
        float maxDistance)
    {
        return new AudioSourceDescriptor(clip, bus, volume, pitch, false, 1f, MathF.Max(1.5f, maxDistance), AudioRolloff.Linear, 0f, AudioEmitterKind.World3d, position, 0, Vector3.Zero, AudioAcoustics.Dry);
    }

    /// <summary>A 3D world-positioned looping emitter with distance attenuation and acoustics.</summary>
    private static AudioSourceDescriptor SpatialSource(
        AudioClip clip,
        AudioBus bus,
        float volume,
        float pitch,
        Vector3 position,
        float maxDistance,
        AudioRolloff rolloff,
        AudioAcoustics acoustics)
    {
        return new AudioSourceDescriptor(clip, bus, volume, pitch, true, 1f, maxDistance, rolloff, 0f, AudioEmitterKind.World3d, position, 0, Vector3.Zero, acoustics);
    }

    /// <summary>A loop of smoke, water or fire as it plays.</summary>
    /// <param name="source">It at its loudest.</param>
    private sealed class FlowVoice(AudioSourceDescriptor source, AudioVoice voice)
    {
        public AudioSourceDescriptor Source { get; } = source;

        public AudioVoice Voice { get; } = voice;

        /// <summary>The share of its volume it now has, and the one the Engine was told.</summary>
        public float Level { get; set; }

        public float Told { get; set; }
    }

    private enum SpatialKind
    {
        Cell,
        Prop,
    }

    private sealed class SpatialEmitter(
        SpatialKind kind,
        int cellIndex,
        int soundIndex,
        Vector3 position,
        Definition soundRef,
        float volume,
        float pitch,
        float range,
        AudioRolloff rolloff,
        AudioAcoustics acoustics)
    {
        public SpatialKind Kind { get; } = kind;

        public int CellIndex { get; } = cellIndex;

        public int SoundIndex { get; } = soundIndex;

        public Vector3 Position { get; } = position;

        public Definition SoundRef { get; } = soundRef;

        public float Volume { get; } = volume;

        public float Pitch { get; } = pitch;

        public float Range { get; } = range;

        public AudioRolloff Rolloff { get; } = rolloff;

        public AudioAcoustics Acoustics { get; } = acoustics;

        public AudioVoice? Voice { get; set; }
    }
}
