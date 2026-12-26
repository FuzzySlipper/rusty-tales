using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Debugging;
using RustyTales.Core.Authoring;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Modules;
using RustyTales.Presentation;

namespace RustyTales.Game;

/// <summary>
/// The Engine product: runs Core campaigns from the module bundles under
/// Engine input and persistence, draws the first-person view, and publishes
/// the session as a projection for the DOM panels.
/// </summary>
public sealed class RustyTalesProduct : IEngineProduct, IDebugCommandModuleSource
{
    private const string UiStreamId = "rusty-tales";
    private const string UiContract = "rusty.tales.session";
    private readonly IEngineContext _engine;
    private readonly UiStream _uiStream;
    private readonly GameSession _session;
    private readonly SceneView _view;
    private readonly UiImages _images;
    private readonly UiFonts _fonts;
    private readonly GameAudio _audio;
    private readonly GameVideo _video;
    private readonly TalesDebugModule _debug;
    private readonly Func<Core.Modules.ModuleSet, Core.Definitions.Definition, string?> _imageUrl;
    private readonly Func<Core.Modules.ModuleSet, Core.Definitions.Definition, string?> _fontUrl;

    public RustyTalesProduct(ProductCreateContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _engine = context.Engine;
        WorkspaceModules workspaces = WorkspaceModules.FromEnvironment();
        ModuleLibrary library = new(
            problems => OpenModules(context.Content, context.Engine, workspaces, problems),
            problems => workspaces.Prepare(context.Engine.Content, problems),
            GameComposition.Domains);
        _session = new GameSession(library);
        string? envSessionDir = Environment.GetEnvironmentVariable("TALES_SESSION_LOG_DIR");
        _session.Recorder.LogDirectory = string.Equals(envSessionDir, "off", StringComparison.OrdinalIgnoreCase)
            ? null
            : !string.IsNullOrWhiteSpace(envSessionDir)
                ? envSessionDir
                : Path.Combine(Environment.CurrentDirectory, ".runtime", "sessions");
        _view = new SceneView(_engine, library, GameComposition.Renderers());
        _images = new UiImages(_engine, library);
        _fonts = new UiFonts(_engine, library);
        _imageUrl = _images.Url;
        _fontUrl = _fonts.Url;
        _audio = new GameAudio(_engine, library);
        _video = new GameVideo(_engine, library);
        _debug = new TalesDebugModule(_session, _engine, Publish, _view, workspaces);
        _uiStream = _engine.Ui.OpenStream(new UiStreamRequest(UiStreamId, UiContract));
    }

    public void RegisterDebugCommands(IDebugCommandModuleRegistrar registrar)
    {
        ArgumentNullException.ThrowIfNull(registrar);
        registrar.Register(_debug);
    }

    public void Start()
    {
        _view.PrewarmVdtmShader();
        _session.Refresh();
        SaveIndexStore.Load(_engine, _session);
        _session.Choices = new PlayerChoices(_engine, _session);
        _session.Choices.Follow();
        CharacterStable.Load(_engine, _session);
        OpenPageStart();
        Publish();
    }

    /// <summary>
    /// A page exported with <c>tales workspace export --web</c> names its
    /// campaign in the list it installs, and opens on that campaign's title
    /// rather than the list of campaigns.
    /// </summary>
    private void OpenPageStart()
    {
        if (!OperatingSystem.IsBrowser())
        {
            return;
        }

        string installed = _engine.Host.ReadInstalledContentText();
        if (installed.Length > 0 && PageWorkspace.Read(installed)?.Start is string start)
        {
            _session.Open(start, (ulong)DateTime.UtcNow.Ticks);
        }
    }

    public ProductUpdateResult Update(ProductUpdate update)
    {
        try
        {
            _view.Advance(update.Facts.SimulationStep, update.Facts.AdmittedStepCount, update.Facts.FixedDeltaSeconds, update.Facts.HostElapsedSeconds);
            _session.ScenePreparing = _view.PollResourcePreparation();
            bool changed = _session.Choices!.Follow();
            bool onlyClock = !changed;
            foreach (ProductInputEvent input in update.Input)
            {
                if (GameCommands.Apply(_session, _engine, input, _view))
                {
                    changed = true;
                    onlyClock &= GameCommands.IsSteering(input);
                }
            }

            if (_session.Installer.Tick(_engine))
            {
                changed = true;
                onlyClock = false;
            }

            changed = _session.Update(_engine, update.Facts.AdmittedStepCount, update.Facts.FixedDeltaSeconds, changed);
            HoldWorld(_session.HoldsWorld);
            _session.Wake.Tick(_engine);
            if (_session.Installer.LibraryChanged)
            {
                _session.Installer.LibraryChanged = false;
                _session.Refresh();
                changed = true;
                onlyClock = false;
            }

            if (_video.Update(_session))
            {
                changed = true;
                onlyClock = false;
            }

            _uiSeconds += update.Facts.HostElapsedSeconds;
            if (changed)
            {
                PublishScene();
                _uiOwed = true;
            }

            // A refusal lasts one step, and an inspection step has no host time: both are shown at once.
            bool mayWait = _session.LastRefusal is null && _session.RunsRealTime && _session.Table is null && update.Facts.HostElapsedSeconds > 0;
            _uiDue |= _session.TakePlayerMoment() || !onlyClock || _uiSeconds >= UiSecondsApart;
            if (_uiOwed && (!mayWait || _uiDue))
            {
                // A step of the clock and a whole view in one update is what made a fight stutter, so the view goes with the next one.
                if (mayWait && _session.SteppedClock && !_uiPutOff)
                {
                    _uiPutOff = true;
                }
                else
                {
                    PublishUiProjection();
                }
            }

            _view.Tick();
            List<string> decalWarnings = _view.Decals.TakeWarnings();
            _session.Log.AddRange(decalWarnings.Select(warning => $"Warning: {warning}"));
            if (decalWarnings.Count > 0 || _view.NeedsOverlayRepublish())
            {
                PublishUiProjection();
            }

            _audio.Update(_session, (float)update.Facts.HostElapsedSeconds);
        }
        catch (Exception ex)
        {
            ReportProductException("Update", ex);
        }

        return ProductUpdateResult.None;
    }

    private string? _lastErrorSignature;
    private long _lastErrorTicks;

    private void ReportProductException(string phase, Exception ex)
    {
        string signature = $"{phase}:{ex.GetType().FullName}:{ex.Message}";
        long nowTicks = Environment.TickCount64;
        bool repeated = string.Equals(signature, _lastErrorSignature, StringComparison.Ordinal)
            && (nowTicks - _lastErrorTicks) < 2000;
        _lastErrorSignature = signature;
        _lastErrorTicks = nowTicks;

        string summary = $"[PRODUCT ERROR] {ex.GetType().Name} in {phase}: {ex.Message}";
        string[] stackLines = (ex.StackTrace ?? "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Take(6)
            .ToArray();

        if (!repeated)
        {
            Console.Error.WriteLine(summary);
            if (!string.IsNullOrWhiteSpace(ex.StackTrace))
            {
                Console.Error.WriteLine(ex.StackTrace);
            }

            _session.Notes.Clear();
            _session.Notes.Add(summary);
            _session.Log.Add(summary);
            foreach (string frame in stackLines)
            {
                _session.Log.Add($"  {frame}");
            }

            if (_session.Log.Count > GameSession.LogLines)
            {
                _session.Log.RemoveRange(0, _session.Log.Count - GameSession.LogLines);
            }

            if (_session.Recorder.LogDirectory is string logDir && !string.IsNullOrWhiteSpace(logDir))
            {
                try
                {
                    Directory.CreateDirectory(logDir);
                    File.AppendAllText(
                        Path.Combine(logDir, "product-error.log"),
                        $"[{DateTime.UtcNow:O}] {summary}\n{ex}\n\n");
                }
                catch
                {
                    // Best-effort diagnostics write.
                }
            }
        }

        try
        {
            PublishUiProjection();
        }
        catch
        {
            // Avoid secondary crash while reporting an error to the UI stream.
        }
    }

    /// <summary>Holds or runs the Engine's gameplay time with the campaign clock. Nothing is selected until the first hold.</summary>
    private void HoldWorld(bool hold)
    {
        if (hold == _worldHeld)
        {
            return;
        }

        _worldHeld = hold;
        if (hold)
        {
            _engine.GameplayTime.Hold();
        }
        else
        {
            _engine.GameplayTime.RunRealtime();
        }
    }

    private bool _worldHeld;

    public void Pause()
    {
    }

    public void Resume()
    {
    }

    public void Restart()
    {
        _video.Stop();
        _session.Quit();
        _session.Refresh();
        Publish();
    }

    public void Shutdown()
    {
    }

    public void Dispose()
    {
        _session.DisposeHelpers();
        _session.Choices?.Dispose();
        _session.Wake.Dispose();
        _video.Dispose();
        _view.Dispose();
        _audio.Dispose();
        _fonts.Dispose();
        _images.Dispose();
        _uiStream.Dispose();
    }

    /// <summary>
    /// The product's own module bundles, the modules installed in the module
    /// library, then any workspace modules in their place: on a desktop those
    /// <c>TALES_WORKSPACES</c> names, in a browser page those the page
    /// installed (<c>tales workspace pack</c>, <c>talesWorkspace.reload()</c>).
    /// </summary>
    private static List<ProductContentBundle> OpenModules(ProductContent content, IEngineContext engine, WorkspaceModules workspaces, List<string> problems)
    {
        IContentService service = engine.Content;
        List<ProductContentBundle> modules = [];
        try
        {
            foreach (ContentBundleInfo info in content.ListBundles().Span)
            {
                modules.Add(content.OpenBundle(info.Id));
            }

            EngineContainerOpener.OpenAll(service, InstalledModules.DefaultDirectory(), modules, problems);
            workspaces.Open(service, modules, problems);
            if (OperatingSystem.IsBrowser())
            {
                WorkspaceModules.OpenInstalledByPage(service, engine.Host.ReadInstalledContentText(), modules, problems);
            }

            return modules;
        }
        catch
        {
            // Nothing returns to dispose these, so release them before failing.
            modules.ForEach(bundle => bundle.Dispose());
            throw;
        }
    }

    /// <summary>
    /// How often a running clock sends the UI what changed. Building the whole view cost more than the fight it showed
    /// when every step with news sent one; what a player does, and what befalls them, is still shown at once, or one update
    /// later when the clock has just stepped, and the page moves the weapon on between views.
    /// </summary>
    private const double UiSecondsApart = 0.1;

    private double _uiSeconds;
    private bool _uiOwed;
    private bool _uiDue;
    private bool _uiPutOff;

    private void Publish()
    {
        if (PublishScene())
        {
            PublishUiProjection();
        }
    }

    private bool PublishScene()
    {
        try
        {
            _view.Show(_session);
            _session.ScenePreparing = _view.IsPreparingScene;
            HoldWorld(_session.HoldsWorld);
            PendingTurn turn = _session.Wake.Observe(_session);
            if (_session.Table is PartyTable table && !_session.Hosting.Active)
            {
                table.ViewSent(_session, turn.TurnId);
            }

            return true;
        }
        catch (Exception ex)
        {
            ReportProductException("Publish", ex);
            return false;
        }
    }

    private void PublishUiProjection()
    {
        _uiOwed = _uiDue = _uiPutOff = false;
        _uiSeconds = 0;
        UiValue value = SessionProjection.BuildUiValue(
            _session,
            _imageUrl,
            _fontUrl,
            ProjectionOptions.ForUi,
            enrichCamera: _view.EnrichCameraProjection,
            extraFields:
            [
                ("hosting", _session.Hosting.Readout(_engine)),
                ("video", _video.Readout()),
                ("fxPreview", _view.FxPreview.Readout()),
                ("decals", _view.Decals.Readout()),
                ("sceneCover", _view.SceneCoverReadout()),
            ]);
        _engine.Ui.PublishProjection(new UiProjection(_uiStream, value));
    }
}
