using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Debugging;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Modules;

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

    public RustyTalesProduct(ProductCreateContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _engine = context.Engine;
        WorkspaceModules workspaces = WorkspaceModules.FromEnvironment();
        ModuleLibrary library = new(
            problems => OpenModules(context.Content, context.Engine.Content, workspaces, problems),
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
        PlayerSettings.Load(_engine, _session);
        CharacterStable.Load(_engine, _session);
        Publish();
    }

    public ProductUpdateResult Update(ProductUpdate update)
    {
        _view.Advance(update.Facts.SimulationStep, update.Facts.AdmittedStepCount, update.Facts.FixedDeltaSeconds, update.Facts.HostElapsedSeconds);
        _session.ScenePreparing = _view.PollResourcePreparation();
        bool changed = false;
        foreach (ProductInputEvent input in update.Input)
        {
            changed |= GameCommands.Apply(_session, _engine, input, _view);
        }

        changed |= _session.Installer.Tick(_engine);
        changed = _session.Update(_engine, update.Facts.AdmittedStepCount, update.Facts.FixedDeltaSeconds, changed);
        HoldWorld(_session.HoldsWorld);
        _session.Wake.Tick(_engine);
        if (_session.Installer.LibraryChanged)
        {
            _session.Installer.LibraryChanged = false;
            _session.Refresh();
            changed = true;
        }

        changed |= _video.Update(_session);

        if (changed)
        {
            Publish();
        }

        _view.Tick();
        if (_view.NeedsOverlayRepublish())
        {
            PublishUiProjection();
        }

        _audio.Update(_session);

        return ProductUpdateResult.None;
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
        _session.Wake.Dispose();
        _video.Dispose();
        _view.Dispose();
        _audio.Dispose();
        _fonts.Dispose();
        _images.Dispose();
        _uiStream.Dispose();
    }

    /// <summary>The product's own module bundles, the modules installed in the module library, then any workspace modules in their place.</summary>
    private static List<ProductContentBundle> OpenModules(ProductContent content, IContentService service, WorkspaceModules workspaces, List<string> problems)
    {
        List<ProductContentBundle> modules = [];
        try
        {
            foreach (ContentBundleInfo info in content.ListBundles().Span)
            {
                modules.Add(content.OpenBundle(info.Id));
            }

            EngineContainerOpener.OpenAll(service, InstalledModules.DefaultDirectory(), modules, problems);
            workspaces.Open(service, modules, problems);
            return modules;
        }
        catch
        {
            // Nothing returns to dispose these, so release them before failing.
            modules.ForEach(bundle => bundle.Dispose());
            throw;
        }
    }

    private void Publish()
    {
        _view.Show(_session);
        _session.ScenePreparing = _view.IsPreparingScene;
        HoldWorld(_session.HoldsWorld);
        PendingTurn turn = _session.Wake.Observe(_session);
        if (_session.Table is PartyTable table && !_session.Hosting.Active)
        {
            table.ViewSent(_session, turn.TurnId);
        }

        PublishUiProjection();
    }

    private void PublishUiProjection()
    {
        JsonObject projection = SessionProjection.Build(_session, (set, asset) => _images.Url(set, asset), (set, asset) => _fonts.Url(set, asset));
        _view.EnrichCameraProjection(projection["camera"] as JsonObject);
        projection["hosting"] = _session.Hosting.Readout(_engine);
        projection["video"] = _video.Readout();
        projection["fxPreview"] = _view.FxPreview.Readout();
        projection["sceneCover"] = _view.SceneCoverReadout();
        UiValue value = SessionProjection.ToUiValue(projection);
        _engine.Ui.PublishProjection(new UiProjection(_uiStream, value));
    }
}
