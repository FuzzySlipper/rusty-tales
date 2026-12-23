using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Campaigns;

/// <summary>Live playback snapshot of an active vignette sequence for UI projection and controls.</summary>
public sealed record LiveVignetteState(
    string VignetteId,
    int BeatIndex,
    int BeatCount,
    string? Text,
    string? Speaker,
    bool Skippable,
    bool BeatSkippable,
    bool Finished);

/// <summary>One authored beat of a declarative <see cref="DefinitionTypes.Vignette"/> sequence.</summary>
public sealed record VignetteBeatSpec(
    int Index,
    double Duration,
    double FadeIn,
    double FadeOut,
    string Transition,
    string? Text,
    string? Speaker,
    Definition? Sound,
    Definition? Voice,
    Definition? Music,
    IReadOnlyList<Definition> Fx,
    Definition? Picture,
    string LayersJsonPath,
    bool Skippable);

/// <summary>
/// Deterministic, host-agnostic playback state machine for single-plate and multi-beat
/// <see cref="DefinitionTypes.Vignette"/> cutscenes: advances beats by elapsed time,
/// supports manual beat stepping (<see cref="NextBeat"/>) and skipping (<see cref="Skip"/>),
/// and exposes exact beat/text/audio/transition state for both <c>VignettePlayer</c>
/// and headless tests.
/// </summary>
public sealed class VignetteSequence
{
    private readonly List<VignetteBeatSpec> _beats;
    private readonly bool _loop;
    private int _beatIndex;
    private double _beatElapsed;
    private double _totalElapsed;
    private bool _finished;

    private VignetteSequence(Definition vignette, List<VignetteBeatSpec> beats, bool loop, bool skippable)
    {
        Vignette = vignette;
        _beats = beats;
        _loop = loop;
        Skippable = skippable;
    }

    public Definition Vignette { get; }

    public IReadOnlyList<VignetteBeatSpec> Beats => _beats;

    public int BeatCount => _beats.Count;

    public bool Loop => _loop;

    public bool Skippable { get; }

    public int BeatIndex => _beatIndex;

    public VignetteBeatSpec CurrentBeat => _beats[_beatIndex];

    public double BeatElapsed => _beatElapsed;

    public double TotalElapsed => _totalElapsed;

    public bool IsFinished => _finished;

    /// <summary>Builds a <see cref="VignetteSequence"/> from a validated <c>vignette</c> definition.</summary>
    public static VignetteSequence Create(RuleSet rules, Definition vignette)
    {
        JsonElement json = vignette.Json;
        double defaultDuration = json.TryGetProperty("duration", out JsonElement durEl) ? Math.Max(0.1, durEl.GetDouble()) : 6.0;
        bool loop = !json.TryGetProperty("loop", out JsonElement loopEl) || loopEl.GetBoolean();
        double defaultFadeIn = json.TryGetProperty("fade_in", out JsonElement fiEl) ? Math.Max(0.0, fiEl.GetDouble()) : 0.45;
        double defaultFadeOut = json.TryGetProperty("fade_out", out JsonElement foEl) ? Math.Max(0.0, foEl.GetDouble()) : 0.0;
        bool defaultSkippable = !json.TryGetProperty("skippable", out JsonElement skipEl) || skipEl.GetBoolean();

        List<VignetteBeatSpec> beats = [];
        if (json.TryGetProperty("beats", out JsonElement beatsEl)
            && beatsEl.ValueKind == JsonValueKind.Array
            && beatsEl.GetArrayLength() > 0)
        {
            // Multi-beat vignettes default loop to false unless explicitly authored true so cutscenes complete cleanly.
            bool multiLoop = json.TryGetProperty("loop", out JsonElement explicitLoop) && explicitLoop.GetBoolean();
            int index = 0;
            foreach (JsonElement beatJson in beatsEl.EnumerateArray())
            {
                string beatPath = $"$.beats[{index}]";
                double duration = beatJson.TryGetProperty("duration", out JsonElement bd) ? Math.Max(0.1, bd.GetDouble()) : defaultDuration;
                double fadeIn = beatJson.TryGetProperty("fade_in", out JsonElement bfi) ? Math.Max(0.0, bfi.GetDouble()) : defaultFadeIn;
                double fadeOut = beatJson.TryGetProperty("fade_out", out JsonElement bfo) ? Math.Max(0.0, bfo.GetDouble()) : defaultFadeOut;
                string transition = beatJson.TryGetProperty("transition", out JsonElement tr) && tr.GetString() is string t ? t : "fade";
                string? text = beatJson.TryGetProperty("text", out JsonElement tx) ? tx.GetString() : null;
                string? speaker = beatJson.TryGetProperty("speaker", out JsonElement sp) ? sp.GetString() : null;
                Definition? sound = rules.TryReference(vignette, $"{beatPath}.sound");
                Definition? voice = rules.TryReference(vignette, $"{beatPath}.voice");
                Definition? music = rules.TryReference(vignette, $"{beatPath}.music");
                Definition? picture = rules.TryReference(vignette, $"{beatPath}.picture");
                bool beatSkippable = beatJson.TryGetProperty("skippable", out JsonElement bs) ? bs.GetBoolean() : defaultSkippable;

                List<Definition> fx = ReadFxList(rules, vignette, beatJson, $"{beatPath}.fx");
                beats.Add(new VignetteBeatSpec(
                    index,
                    duration,
                    fadeIn,
                    fadeOut,
                    transition,
                    text,
                    speaker,
                    sound,
                    voice,
                    music,
                    fx,
                    picture,
                    $"{beatPath}.layers",
                    beatSkippable));
                index++;
            }

            return new VignetteSequence(vignette, beats, multiLoop, defaultSkippable);
        }

        // Single-plate vignette: 1 beat carrying the root layers, sound, music, and fx.
        Definition? rootSound = rules.TryReference(vignette, "$.sound");
        Definition? rootMusic = rules.TryReference(vignette, "$.music");
        List<Definition> rootFx = ReadFxList(rules, vignette, json, "$.fx");
        beats.Add(new VignetteBeatSpec(
            0,
            defaultDuration,
            defaultFadeIn,
            defaultFadeOut,
            "fade",
            Text: null,
            Speaker: null,
            rootSound,
            Voice: null,
            rootMusic,
            rootFx,
            Picture: null,
            "$.layers",
            defaultSkippable));

        return new VignetteSequence(vignette, beats, loop, defaultSkippable);
    }

    /// <summary>
    /// Advances elapsed time by <paramref name="deltaSeconds"/>. Returns <see langword="true"/>
    /// when the active beat index changed (so a player can swap beat layers and fire beat audio).
    /// </summary>
    public bool Step(double deltaSeconds)
    {
        if (_finished || deltaSeconds <= 0 || _beats.Count == 0)
        {
            return false;
        }

        _totalElapsed += deltaSeconds;
        _beatElapsed += deltaSeconds;

        if (_beats.Count == 1)
        {
            if (!_loop && _beatElapsed >= _beats[0].Duration)
            {
                _finished = true;
            }

            return false;
        }

        bool beatChanged = false;
        while (!_finished && _beatElapsed >= _beats[_beatIndex].Duration)
        {
            double overflow = _beatElapsed - _beats[_beatIndex].Duration;
            if (_beatIndex + 1 < _beats.Count)
            {
                _beatIndex++;
                _beatElapsed = overflow;
                beatChanged = true;
            }
            else if (_loop)
            {
                _beatIndex = 0;
                _beatElapsed = overflow;
                beatChanged = true;
            }
            else
            {
                _beatElapsed = _beats[_beatIndex].Duration;
                _finished = true;
            }
        }

        return beatChanged;
    }

    /// <summary>
    /// Advances immediately to the next beat, or finishes the sequence if on the last beat.
    /// Returns <see langword="true"/> when the beat changed or the sequence finished.
    /// </summary>
    public bool NextBeat()
    {
        if (_finished || _beats.Count == 0)
        {
            return false;
        }

        if (_beatIndex + 1 < _beats.Count)
        {
            _beatIndex++;
            _beatElapsed = 0;
            return true;
        }

        if (_loop)
        {
            _beatIndex = 0;
            _beatElapsed = 0;
            return true;
        }

        _beatElapsed = _beats[_beatIndex].Duration;
        _finished = true;
        return true;
    }

    /// <summary>Whether skipping is permitted on the currently active beat.</summary>
    public bool CanSkip => !_finished && (_beats.Count > 0 ? CurrentBeat.Skippable : Skippable);

    /// <summary>Returns an immutable snapshot of the active beat's caption, progress, and resolved skip policy.</summary>
    public LiveVignetteState Snapshot()
    {
        VignetteBeatSpec? beat = _beats.Count > 0 ? _beats[_beatIndex] : null;
        return new LiveVignetteState(
            Vignette.QualifiedId,
            _beatIndex,
            _beats.Count,
            beat?.Text,
            beat?.Speaker,
            Skippable,
            beat?.Skippable ?? Skippable,
            _finished);
    }

    /// <summary>Skips to the end of the sequence when the active beat is skippable; returns true when state changed.</summary>
    public bool Skip()
    {
        if (!CanSkip)
        {
            return false;
        }

        _beatIndex = Math.Max(0, _beats.Count - 1);
        _beatElapsed = _beats.Count > 0 ? _beats[_beatIndex].Duration : 0;
        _finished = true;
        return true;
    }

    private static List<Definition> ReadFxList(RuleSet rules, Definition vignette, JsonElement container, string pathPrefix)
    {
        List<Definition> list = [];
        if (container.TryGetProperty("fx", out JsonElement fxEl) && fxEl.ValueKind == JsonValueKind.Array)
        {
            int count = fxEl.GetArrayLength();
            for (int i = 0; i < count; i++)
            {
                if (rules.TryReference(vignette, $"{pathPrefix}[{i}]") is Definition fxDef)
                {
                    list.Add(fxDef);
                }
            }
        }

        return list;
    }
}
