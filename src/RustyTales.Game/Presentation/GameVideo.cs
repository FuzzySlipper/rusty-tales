using System.Text.Json.Nodes;
using Rusty.Engine;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;

namespace RustyTales.Game.Presentation;

/// <summary>
/// Cutscene video playback through the pinned Engine video service: plays
/// WebM (<c>.webm</c>) video assets triggered by events via
/// <see cref="IVideoService.PlayFromContent"/>, handles skip/stop requests,
/// drains completion/skip/failure realization facts, and lets the scene's
/// fallback still remain visible once playback ends or when video cannot play.
/// </summary>
internal sealed class GameVideo(IEngineContext engine, ModuleLibrary library) : IDisposable
{
    private VideoPlaybackHandle? _active;
    private Definition? _playing;
    private ulong _lastFact;
    private string? _outcome;
    private string? _failure;

    /// <summary>Whether an Engine video playback started by the product is currently active.</summary>
    public bool Active => _active.HasValue && engine.Video.Read().Active;

    /// <summary>The video asset currently playing, or null when idle.</summary>
    public Definition? Playing => Active ? _playing : null;

    /// <summary>The latest realization outcome (<c>completed</c>, <c>skipped</c>, <c>failed</c>), or null.</summary>
    public string? Outcome => _outcome;

    /// <summary>The latest failure reason (<c>decode_failed</c>, <c>host_failure</c>), or null.</summary>
    public string? Failure => _failure;

    /// <summary>
    /// Drains Engine video realization facts, applies skip/stop requests, and starts
    /// any new cutscene video triggered by the session. Returns true when video state changed.
    /// </summary>
    public bool Update(GameSession session)
    {
        bool changed = DrainFacts(session);

        if (_active.HasValue && !engine.Video.Read().Active)
        {
            _active = null;
            _playing = null;
            changed = true;
        }

        if (session.Screen is not (Screen.Play or Screen.Combat))
        {
            _ = session.TakeVideo();
            _ = session.TakeSkipVideoRequested();
            _ = session.TakeStopVideoRequested();
            if (_active.HasValue)
            {
                Stop();
                changed = true;
            }

            return changed;
        }

        if (session.TakeStopVideoRequested() && _active.HasValue)
        {
            Stop();
            changed = true;
        }

        if (session.TakeSkipVideoRequested())
        {
            changed |= Skip();
        }

        if (session.TakeVideo() is Definition video && session.Set is ModuleSet set)
        {
            changed |= Start(session, set, video);
        }

        return changed;
    }

    /// <summary>Requests that the active video skip cleanly through the Engine.</summary>
    public bool Skip()
    {
        if (_active is not VideoPlaybackHandle handle)
        {
            return false;
        }

        engine.Video.Skip(handle);
        _outcome = "skipped";
        _failure = null;
        if (!engine.Video.Read().Active)
        {
            _active = null;
            _playing = null;
        }

        return true;
    }

    /// <summary>Stops any active video immediately.</summary>
    public void Stop()
    {
        if (_active is VideoPlaybackHandle handle)
        {
            engine.Video.Stop(handle);
            _active = null;
            _playing = null;
        }
    }

    /// <summary>Projection snapshot describing active playback and the latest realization outcome.</summary>
    public JsonObject Readout() => new()
    {
        ["active"] = Active,
        ["asset"] = Playing?.QualifiedId,
        ["outcome"] = _outcome,
        ["failure"] = _failure,
    };

    public void Dispose()
    {
        Stop();
    }

    private bool Start(GameSession session, ModuleSet set, Definition video)
    {
        Stop();
        _outcome = null;
        _failure = null;

        ModuleSource source = set.LoadOrder.First(loaded => loaded.Manifest.Id == video.Module).Manifest.Source;
        string file = video.Json.GetProperty("file").GetString()!;
        try
        {
            VideoPlaybackHandle? started = null;
            library.ReadModule(source.Location, bundle =>
            {
                using ContentReference reference = bundle.OpenReference(file);
                started = engine.Video.PlayFromContent(new PlayVideoFromContentRequest(reference));
                return string.Empty;
            });

            if (started is VideoPlaybackHandle handle && handle.Value != 0)
            {
                _active = handle;
                _playing = video;
                return true;
            }

            _outcome = "failed";
            _failure = "host_failure";
            session.Notes.Add($"Could not open video '{video.QualifiedId}'.");
            return true;
        }
        catch (EngineCallException exception)
        {
            _outcome = "failed";
            _failure = "host_failure";
            session.Notes.Add($"Video '{video.QualifiedId}' could not play: {exception.Message}");
            return true;
        }
    }

    private bool DrainFacts(GameSession session)
    {
        bool changed = false;
        foreach (VideoRealizationFact fact in engine.Video.ReadRealization().Facts.Span)
        {
            if (fact.FactId <= _lastFact)
            {
                continue;
            }

            _lastFact = fact.FactId;
            if (_active is VideoPlaybackHandle active && fact.Handle == active)
            {
                _active = null;
                _playing = null;
            }

            switch (fact.Kind)
            {
                case VideoRealizationFactKind.Completed:
                    _outcome = "completed";
                    _failure = null;
                    changed = true;
                    break;
                case VideoRealizationFactKind.Skipped:
                    _outcome = "skipped";
                    _failure = null;
                    changed = true;
                    break;
                case VideoRealizationFactKind.Failed:
                    _outcome = "failed";
                    _failure = fact.Failure switch
                    {
                        VideoFailureCode.DecodeFailed => "decode_failed",
                        VideoFailureCode.HostFailure => "host_failure",
                        _ => "unknown",
                    };
                    session.Notes.Add($"Video playback failed ({_failure}); showing fallback.");
                    changed = true;
                    break;
            }
        }

        return changed;
    }
}
