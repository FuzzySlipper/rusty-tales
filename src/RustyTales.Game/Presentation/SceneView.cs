using RustyTales.Kernel.Facts;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Game.Presentation;

/// <summary>
/// The Engine scene in the view window at the top left (the DOM panels go
/// around it). While playing it is the first-person view: the area as one
/// generated mesh textured from its wall set, a camera at the party's cell
/// facing its way, and a picture over the view (the latest event's, else the
/// cell's backdrop) through <see cref="PictureArt"/>, animated if it is; the
/// mesh is rebuilt only when the area changes. On the combat screen it is the
/// <see cref="CombatScene"/>. Each publish sends the whole small snapshot.
/// </summary>
internal sealed class SceneView : IDisposable
{
    private static readonly Transform Placed = new(Vector3.Zero, Quaternion.Identity, Vector3.One);

    private const double FieldOfView = 70;
    private double _activeFieldOfView = FieldOfView;
    private double _activeNearClip = WorldCameraPresets.DefaultNearClip;
    private double _activeFarClip = WorldCameraPresets.DefaultFarClip;
    /// <summary>How long the camera glides over a step or turn that has no timed motion of its own (a turn-based area's).</summary>
    private const double CameraGlideSeconds = 0.165;
    private static readonly IReadOnlyDictionary<string, int> NoWardrobe = new Dictionary<string, int>();

    /// <summary>The UI anchor the camera follows: the DOM's view panel.</summary>
    public const string ViewAnchor = "hero";

    private readonly IEngineContext _engine;
    private readonly ModuleLibrary _library;
    private ModuleSet? _previewSet;
    private readonly SceneIds _ids = new();
    private readonly SceneArt _art;
    private readonly ImpactSounds _sounds;
    private readonly SceneRenderers _renderers;
    private readonly ulong _backdropObject;
    // What an area shows is numbered from the start of these blocks each step, so the same things keep their IDs.
    private readonly IdBlock _plateIds;
    private readonly IdBlock _floorItemIds;
    private readonly IdBlock _attachedIndicatorIds;
    private readonly Camera _camera;
    private readonly Material _plain;
    private readonly Material _partyProjectileMaterial;
    private readonly Material _hostileProjectileMaterial;
    private readonly Material _floorItemMaterial;
    private readonly Material _plateMaterial;
    private readonly Material _platePressedMaterial;
    private readonly Material _attachedIndicatorMaterial;
    private readonly MeshResource _partyProjectileMesh;
    private readonly MeshResource _hostileProjectileMesh;
    private readonly MeshResource _floorItemMesh;
    private readonly MeshResource _plateMesh;
    private readonly MeshResource _platePressedMesh;
    private readonly MeshResource _attachedIndicatorMesh;
    private readonly Appearance _partyProjectileAppearance;
    private readonly Appearance _hostileProjectileAppearance;
    private readonly Appearance _floorItemAppearance;
    private readonly Dictionary<string, Appearance?> _floorItemMeshes = new(StringComparer.Ordinal);
    private readonly List<IDisposable> _floorItemMeshHandles = [];
    private readonly Appearance _plateAppearance;
    private readonly Appearance _platePressedAppearance;
    private readonly Appearance _attachedIndicatorAppearance;
    private readonly SceneLights _lights;
    private readonly CombatScene _combat;
    private readonly Paperdoll _paperdoll;
    private bool _showingPaperdoll;
    private readonly List<IDisposable> _retired = [];
    private readonly List<Prop> _props = [];
    private readonly Dictionary<string, DynamicPropVisual> _dynamicProps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, InteractableVisual> _interactableVisuals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Appearance?> _interactableAppearances = new(StringComparer.Ordinal);
    private readonly List<IDisposable> _interactableSpriteHandles = [];
    private readonly CubeObjectSurfaceCache _cubeObjects;
    private readonly CubeObjectStructureOverlay _cubeStructures;
    private readonly List<ActorVisual> _actors = [];
    private bool _showingCombat;
    private bool _combatUsesAreaBackdrop;
    private (int Appearances, int Attachments) _combatFrom;
    private ulong? _viewRevision;
    private bool _showingArea;
    private bool _showingOverhead;
    private bool _isClassicOverhead;
    private string? _lastCameraPreset;
    private AreaLayout? _overheadLayout;
    private WorldCameraSpec? _worldCameraSpec;
    private double _activeSafeAreaBottom;
    private CameraDescriptor? _lastPublishedCamera;
    private double _lastPublishedAspect = 16.0 / 9.0;
    private Vector3 _lastPublishedTarget;
    private double _lastPublishedOrthoHeight;
    private string? _lastPublishedQuadKey;

    /// <summary>How the area showing now is laid out: where its floor lies, for the camera and the figures standing on it.</summary>
    private AreaLayout _layout = AreaLayout.Grid(1, 1);

    /// <summary>Where the camera stands, shared with the figures that choose a view of themselves by it.</summary>
    private readonly SceneEye _sceneEye;

    /// <summary>The area showing and the runner whose spatial world says where its ground lies.</summary>
    private (CampaignRunner Runner, Definition Area)? _groundArea;

    /// <summary>The first-person eye above the ground while it follows a smooth ground (a terrain's); null when it eases straight between cells.</summary>
    private float? _eyeOverGround;
    private IAreaRenderer? _areaRenderer;
    private string? _figuresKey;
    private string? _cameraAreaId;
    private string? _meshKitLightsKey;
    private (Definition KitDef, AreaMeshKit Kit, IReadOnlyList<MeshKitPlacement> Placements)? _meshKitLightCache;

    /// <summary>Where the area camera glides from and to, on world time; null until an area shows.</summary>
    private CameraGlide? _glide;

    /// <summary>Where the overhead party leader figure glides from and to independently of camera focus (#11879).</summary>
    private CameraGlide? _leaderGlide;
    private string? _leaderAreaId;
    private CameraRoomBounds? _lastActiveRoom;

    /// <summary>Exposes the current overhead party leader world position for presentation tests (#11879).</summary>
    internal Vector3? PartyLeaderWorldPosition => _leaderGlide?.To;

    /// <summary>Exposes the current camera focus world position for presentation tests (#11879).</summary>
    internal Vector3? CameraFocusWorldPosition => _glide?.To;

    /// <summary>Exposes the active party leader / FPS body figure for presentation tests (#12001).</summary>
    internal IFigure? PartyLeaderFigure => _partyLeader;

    /// <summary>Exposes the current FPS body locomotion state ("idle", "walk", or null during timed actions) for tests (#12001).</summary>
    internal string? FpsBodyStanding => _fpsBodyStanding;

    /// <summary>The action clip of its own the first-person body is playing, and when that action began (#12142).</summary>
    internal (string Clip, long StartMs)? FpsBodyAction => _fpsBodyAction;

    /// <summary>Remaining presentation seconds the rigged FPS body is held paused for hit-stop (for tests, #12153).</summary>
    internal float FpsHitStopRemaining => _fpsHitStopRemaining;

    /// <summary>Whether the named tactical body figure is currently paused by hit-stop (for tests, #12153).</summary>
    internal bool IsTacticalBodyPaused(string bodyId) => _tactical.IsBodyPaused(bodyId);

    /// <summary>How many shared custom projectile mesh appearances are cached in tactical presentation (for tests, #12147).</summary>
    internal int TacticalShotMeshCacheCount => _tactical.ShotMeshCacheCount;

    /// <summary>Exposes whether the active edge-wall / tilemap area renderer built double-sided walls (for tests, #12123).</summary>
    internal bool LastAreaWallDoubleSided =>
        (_areaRenderer as EdgeWallAreaRenderer)?.LastWallDoubleSided
        ?? (_areaRenderer as TilemapAreaRenderer)?.LastWallDoubleSided
        ?? false;

    /// <summary>Default party projectile bolt appearance (for tests, #12147).</summary>
    internal Appearance PartyProjectileAppearance => _partyProjectileAppearance;

    /// <summary>Exposes the party leader's socket attachments for presentation tests (#12001).</summary>
    internal SocketAttachments PartyLeaderAttachments => _partyLeaderAttachments;

    /// <summary>Exposes the last published appearance facts for presentation tests (#12001).</summary>
    internal IReadOnlyList<AppearanceFact> PublishedAppearances => _published;

    /// <summary>Exposes the last published joint attachments for presentation tests (#12001).</summary>
    internal IReadOnlyList<MeshJointAttachment> PublishedJointAttachments => _publishedAttachments;

    /// <summary>Whether the area scene is currently shown (exploration or live-area combat backdrop, #13300).</summary>
    internal bool ShowingArea => _showingArea;

    /// <summary>Whether the combat scene is currently shown.</summary>
    internal bool ShowingCombat => _showingCombat;

    /// <summary>Whether active first-person combat is rendering directly over the live area scene (#13300).</summary>
    internal bool CombatUsesAreaBackdrop => _combatUsesAreaBackdrop;

    /// <summary>Active area renderer, when an area scene is mounted (for tests, #13300).</summary>
    internal IAreaRenderer? ActiveAreaRenderer => _areaRenderer;

    /// <summary>Active combat scene instance (for tests, #13289 / #13300).</summary>
    internal CombatScene ActiveCombatScene => _combat;

    /// <summary>Exposes the last world-space phase FX origin played by tactical cues, for tests (#12001).</summary>
    internal Vector3? LastTacticalPhaseFxAnchor => _tactical.LastPhaseFxAnchor;

    /// <summary>Exposes the last camera interpolation mode published to the Engine, for tests (#12001).</summary>
    internal CameraInterpolation LastPublishedCameraInterpolation { get; private set; }

    private float _realtimeShakeRemaining;
    private float _realtimeShakeDuration;
    // Peak shake in world units: a tactics hit's impulse is scaled to it, a script's camera_cue gives it directly.
    private float _realtimeShakeAmplitude;

    // The set_atmosphere/set_decal revision and area last shown, so a script's change in place eases in.
    private ulong _cueRevision;
    private string? _cueArea;
    private float _realtimeCameraKick;

    /// <summary>Triggers a brief real-time hit camera shake/kick impulse (#11882).</summary>
    internal void TriggerRealtimeCameraImpulse(float shake, float kick)
    {
        if (shake > 0f)
        {
            _realtimeShakeAmplitude = MathF.Max(_realtimeShakeAmplitude, Math.Clamp(shake, 0f, 1f) * 0.055f);
            _realtimeShakeDuration = 0.18f;
            _realtimeShakeRemaining = 0.18f;
        }

        if (MathF.Abs(kick) > 1e-4f)
        {
            _realtimeCameraKick = Math.Clamp(kick, -1f, 1f);
            _realtimeShakeDuration = MathF.Max(_realtimeShakeDuration, 0.14f);
            _realtimeShakeRemaining = MathF.Max(_realtimeShakeRemaining, 0.14f);
        }
    }

    /// <summary>Plays a script's <c>camera_cue</c> shake: <paramref name="strength"/> world units at its peak, settling over <paramref name="seconds"/>.</summary>
    internal void ShakeCamera(float strength, float seconds)
    {
        _realtimeShakeAmplitude = MathF.Max(_realtimeShakeAmplitude, strength);
        _realtimeShakeDuration = MathF.Max(_realtimeShakeRemaining, seconds);
        _realtimeShakeRemaining = _realtimeShakeDuration;
    }

    /// <summary>Current real-time camera shake/kick remaining seconds (for tests, #11882).</summary>
    internal float RealtimeCameraImpulseRemaining => _realtimeShakeRemaining;

    /// <summary>Whether the named tactical body figure is currently displaying a hit-flash (for tests, #11882).</summary>
    internal bool IsTacticalBodyHitFlashing(string bodyId) => _tactical.IsBodyHitFlashing(bodyId);

    /// <summary>Advances tactical body hit-flashes by <paramref name="seconds"/> (for tests, #11882).</summary>
    internal bool AdvanceTacticalHitFlashes(float seconds) => _tactical.AdvanceHitFlashes(seconds);

    /// <summary>The next camera sample breaks from the last (a teleport, a new area, back from combat).</summary>
    private bool _cameraCut = true;

    /// <summary>World time at the end of this update's admitted steps, in seconds: the camera's sample time and the glides' clock.</summary>
    private double _worldSeconds;

    /// <summary>World time this update admitted (0 while the world holds).</summary>
    private double _admittedSeconds;

    private double _stepSeconds = 1.0 / 60.0;

    /// <summary>The host seconds this update covers, for what moves while the world holds (the paperdoll, a vignette, the FX studio).</summary>
    private double _presentSeconds;

    /// <summary>The overhead party leader's glide a tween still has to start, after the publish that places it.</summary>
    private bool _leaderTweenPending;
    private readonly TacticalFigures _tactical;
    private readonly RagdollController _ragdolls;
    private (SpatialSession? Session, ulong RendererRevision, int WorldRebuilds, int WorldDoors, long WorldPlace, int WorldVoxels) _ragdollCollisionKey;
    private readonly FormationViewFigures _formationView;

    /// <summary>How many appearances and joint attachments the scene published before the tactics bodies', so they can be emitted again alone.</summary>
    private (int Appearances, int Attachments) _tacticalFrom;
    private IFigure? _partyLeader;
    private Definition? _partyLeaderSheet;
    private string? _partyLeaderKey;
    private string? _partyLeaderPhysicsKey;
    private bool _partyLeaderFacingRight = true;
    private Facing _partyLeaderFacing = Facing.South;
    private bool _showingFpsBody;
    private bool _fpsBodyInWorldSpace;
    private bool _partyLeaderPublishedInWorld;
    private CampaignRunner? _pendingLeaderPhysicsRunner;
    private string? _fpsBodyStanding;
    private Vector3 _lastFpsBodyPos;
    private bool _hasLastFpsBodyPos;
    private float _fpsBodyWalkHold;
    private float _fpsBodyActionRemaining;
    private (string Clip, long StartMs)? _fpsBodyAction;
    private float _fpsHitStopRemaining;
    private bool _fpsHitStopJustStarted;
    private (string Clip, bool Loop, float? TimedDuration, float TimedElapsed)? _pendingFpsClip;
    private float _fpsBodyEyeHeight;
    private Vector3 _fpsBodyOffset;
    private Vector3 _lastFpsCameraEye;
    private double _lastFpsCameraYaw;
    private double _lastFpsCameraPitch;
    private bool _hasLastFpsCamera;
    private Definition? _shownPicture;
    private int? _shownPictureFrame;
    private SheetPlayback? _picturePlayback;
    private ResolvedView2D? _activeView2D;
    private bool _renderingView2D;
    private readonly PlaybackFrames _frames;
    private readonly EnvironmentalFx _fx;
    private readonly FxPreviewStage _fxPreview;
    private readonly VignettePlayer _vignette;
    private int _vignetteFrom;
    private int _vignetteCount;
    private bool _vignetteOverlayDirty;
    private readonly PrefabRenderer _prefabs;
    private readonly AttachmentHost _attachmentHost;
    private readonly CombatChoreography _combatChoreography;
    private readonly SocketAttachments _partyLeaderAttachments;
    private enum SceneCoverState
    {
        Ready,
        AwaitingBatch,
        WaitingForBatch,
    }

    private ulong _updateCount;
    private SceneCoverState _coverState = SceneCoverState.Ready;
    private string? _coverSceneKey;
    private string? _coverLabel;
    private ulong _coverPublishedOnUpdate;
    private ulong _coverTargetBatch;
    private bool _coverDirty;

    /// <summary>The smoke and water that the cover waits for or has waited for, and since when.</summary>
    private VoxelFlows? _coverFlows;
    private long _coverFlowsSince;
    private bool _coverFlowsLate;

    private GameSession? _activeSession;
    private AppearanceFact[] _published = [];
    private MeshJointAttachment[] _publishedAttachments = [];
    private HashSet<ulong> _publishedIds = [];

    /// <param name="renderers">The renderers to draw with, by kind; the built-in ones without it. They must match the domains the library loads modules with.</param>
    public SceneView(IEngineContext engine, ModuleLibrary library, RendererRegistry? renderers = null)
    {
        renderers ??= GameRenderers.BuiltIn();
        renderers.CheckAgainst(library.Domains);
        _engine = engine;
        _library = library;
        _art = new SceneArt(engine, library);
        SceneServices services = new(engine, _ids, _art);
        _sounds = services.Sounds;
        _sceneEye = services.Eye;
        _renderers = renderers.Open(services);
        _backdropObject = _ids.Objects.Take();
        _plateIds = _ids.Objects.Reserve(10_000);
        _floorItemIds = _ids.Objects.Reserve(10_000);
        _attachedIndicatorIds = _ids.Objects.Reserve(1024);
        _camera = engine.CameraView.CreateCamera(Camera(new CameraPose(Vector3.Zero, 0, 0)));
        engine.CameraView.SetActiveCamera(_camera);
        // The camera draws over the panels' view element wherever the layout puts it; the whole window until a page anchors it.
        engine.CameraView.SetViewportAnchor(new CameraViewportAnchorRequest(_camera, ViewAnchor));
        engine.CameraView.SetBackgroundColor(new SetBackgroundColorRequest(new Color(0.004f, 0.004f, 0.008f, 1)));
        _plain = engine.Graphics.CreateMaterial(new MaterialRequest(new Color(0.25f, 0.24f, 0.22f, 1), default, 0.95f, new Color(1, 1, 1, 1), Vector3.Zero, 0, false));
        _partyProjectileMaterial = engine.Graphics.CreateMaterial(new MaterialRequest(new Color(0.25f, 0.92f, 1.0f, 1), default, 0.2f, new Color(1, 1, 1, 1), new Vector3(0.25f, 0.92f, 1.0f), 1.4f, false) with { Unlit = true });
        _hostileProjectileMaterial = engine.Graphics.CreateMaterial(new MaterialRequest(new Color(1.0f, 0.34f, 0.18f, 1), default, 0.2f, new Color(1, 1, 1, 1), new Vector3(1.0f, 0.34f, 0.18f), 1.4f, false) with { Unlit = true });
        _floorItemMaterial = engine.Graphics.CreateMaterial(new MaterialRequest(new Color(0.54f, 0.38f, 0.10f, 1), default, 0.45f, new Color(1, 1, 1, 1), new Vector3(0.54f, 0.38f, 0.10f), 0.12f, false));
        _plateMaterial = engine.Graphics.CreateMaterial(new MaterialRequest(new Color(0.24f, 0.23f, 0.22f, 1), default, 0.92f, new Color(1, 1, 1, 1), Vector3.Zero, 0, false));
        _platePressedMaterial = engine.Graphics.CreateMaterial(new MaterialRequest(new Color(0.46f, 0.32f, 0.10f, 1), default, 0.7f, new Color(1, 1, 1, 1), new Vector3(0.46f, 0.32f, 0.10f), 0.15f, false));
        _attachedIndicatorMaterial = engine.Graphics.CreateMaterial(new MaterialRequest(new Color(0.95f, 0.80f, 0.28f, 1), default, 0.25f, new Color(1, 1, 1, 1), new Vector3(0.95f, 0.80f, 0.28f), 0.85f, false) with { Unlit = true });
        _partyProjectileMesh = CreateProjectileBoltMesh(engine.Graphics, _partyProjectileMaterial);
        _hostileProjectileMesh = CreateProjectileBoltMesh(engine.Graphics, _hostileProjectileMaterial);
        _floorItemMesh = BoxMesh.Create(engine.Graphics, _floorItemMaterial);
        _plateMesh = BoxMesh.Create(engine.Graphics, _plateMaterial);
        _platePressedMesh = BoxMesh.Create(engine.Graphics, _platePressedMaterial);
        _attachedIndicatorMesh = BoxMesh.Create(engine.Graphics, _attachedIndicatorMaterial);
        _partyProjectileAppearance = engine.Graphics.CreateMeshAppearance(_partyProjectileMesh);
        _hostileProjectileAppearance = engine.Graphics.CreateMeshAppearance(_hostileProjectileMesh);
        _floorItemAppearance = engine.Graphics.CreateMeshAppearance(_floorItemMesh);
        _plateAppearance = engine.Graphics.CreateMeshAppearance(_plateMesh);
        _platePressedAppearance = engine.Graphics.CreateMeshAppearance(_platePressedMesh);
        _attachedIndicatorAppearance = engine.Graphics.CreateMeshAppearance(_attachedIndicatorMesh);
        _lights = new SceneLights(engine, _ids, _art);
        _frames = new PlaybackFrames(engine.Graphics);
        _fx = new EnvironmentalFx(engine, _ids);
        _fxPreview = new FxPreviewStage(engine, _ids, _fx);
        _vignette = new VignettePlayer(engine, _ids, _fx);
        _vignette.OnBeatAudio = (set, sound, voice, music) =>
        {
            if (_activeSession is not GameSession session)
            {
                return;
            }

            if (sound is not null)
            {
                session.EnqueueSfx(set, sound);
            }

            if (voice is not null)
            {
                session.EnqueueSfx(set, voice);
            }

            if (music is not null && session.Runner is CampaignRunner runner)
            {
                runner.State.Music = music;
            }
        };
        _cubeObjects = new CubeObjectSurfaceCache(engine, _art);
        _cubeStructures = new CubeObjectStructureOverlay(_cubeObjects);
        _prefabs = new PrefabRenderer(engine, _ids, library, _fx, _art.SpriteArtOf, _art.TextureFor, _art.RepeatingTextureFor, _art.LinearRepeatingTextureFor, () => _art.FoliageCardsShader, _cubeObjects);
        _attachmentHost = new AttachmentHost(engine, library, _fx, _art.TextureFor);
        _combatChoreography = new CombatChoreography(
            engine,
            _ids,
            _fx,
            _art.TextureFor,
            (set, sound) => _activeSession?.EnqueueSfx(set, sound));
        _combat = new CombatScene(engine.Graphics, _ids, _plain, _renderers, _attachmentHost, _combatChoreography);
        _ragdolls = new RagdollController(engine);
        _tactical = new TacticalFigures(
            engine,
            _ids,
            _renderers,
            new CombatChoreography(engine, _ids, _fx, _art.TextureFor),
            (set, sound) => _activeSession?.EnqueueSfx(set, sound),
            _partyProjectileAppearance,
            _hostileProjectileAppearance,
            _attachmentHost,
            _ragdolls,
            _cubeObjects);
        _formationView = new FormationViewFigures(engine, _ids, _renderers, _attachmentHost);
        _paperdoll = new Paperdoll(engine, _renderers, _attachmentHost);
        _partyLeaderAttachments = new SocketAttachments(_attachmentHost, _ids);
    }

    internal CombatChoreography CombatChoreography => _combatChoreography;

    internal TacticalFigures Tactical => _tactical;

    internal RagdollController Ragdolls => _ragdolls;

    internal IAreaRenderer? AreaRendererForTests => _areaRenderer;

    internal ImpactSounds Sounds => _sounds;

    /// <summary>The voxels that muffle and echo what is heard now, or null.</summary>
    internal SpatialSession? HeardThrough { get; private set; }

    /// <summary>Live spatial streaming and GPU pooling counters for the active area (used by debug telemetry and checks).</summary>
    internal SceneStreamingStats StreamingStats
    {
        get
        {
            PlaceMeshOverlay? overlay = _areaRenderer switch
            {
                PlaceMeshAreaRenderer pm => pm.Overlay,
                TerrainAreaRenderer tr => tr.PlaceMesh,
                _ => null,
            };
            AreaTerrain? terrain = _areaRenderer switch
            {
                TerrainAreaRenderer tr => tr.Terrain,
                PlaceMeshAreaRenderer pm => pm.Terrain?.Terrain,
                _ => null,
            };
            return new SceneStreamingStats(
                ResidentPlaceMeshSectors: overlay?.ResidentSectorCount ?? 0,
                TotalPlaceMeshSectors: overlay?.TotalSectorCount ?? 0,
                DrawnPlaceMeshParts: overlay?.DrawnPartCount ?? 0,
                VisiblePlaceMeshParts: overlay?.VisiblePartCount ?? 0,
                ResidentPrefabSectors: _prefabs.ResidentSectorCount,
                ActivePrefabInstances: _prefabs.ActiveInstanceCount,
                ActiveActorFigures: _actors.Count,
                ActiveTacticalFigures: _tactical.ActiveFigureCount,
                LoadedTerrainHeightPages: terrain?.LoadedHeightPageCount ?? 0,
                LoadedTerrainGroundPages: terrain?.LoadedGroundPageCount ?? 0);
        }
    }

    internal PrefabRenderer Prefabs => _prefabs;

    internal CubeObjectStructureOverlay CubeStructures => _cubeStructures;

    internal VignettePlayer Vignette => _vignette;

    internal CombatScene Combat => _combat;

    internal ResolvedView2D? ActiveView2D => _activeView2D;

    internal bool IsRenderingView2D => _renderingView2D;

    internal IFigure? FormationFigureOf(string characterId) => _formationView.FigureOf(characterId);

    internal int? ActivePictureFrame => _picturePlayback?.CurrentFrame ?? _shownPictureFrame;

    internal IReadOnlyList<IFigure> PropFigures => _props.Select(p => p.Figure).ToList();

    internal FxPreviewStage FxPreview => _fxPreview;

    /// <summary>The decal images currently placed in the view (rusty-engine #11971).</summary>
    internal DecalImage Decals => _fx.Decals;

    /// <summary>The module an FX preview takes its pictures from, loaded with what it requires, whether or not a campaign is open; null when the product doesn't have it.</summary>
    internal ModuleSet? PreviewSetFor(string module) => _previewSet = _library.Newest(module, _previewSet);

    internal RenderResource? PreviewTextureFor(ModuleSet set, Definition asset) => _art.TextureFor(set, asset);

    /// <summary>Opens the product's <c>vdtm.wgsl</c> shader early so worker compilation begins before the first fight.</summary>
    public void PrewarmVdtmShader()
    {
        _ = _art.VdtmShader;
    }

    /// <summary>The Engine's fixed simulation step duration in seconds (defaulting to 1/60 s before the first update).</summary>
    internal double StepSeconds => _stepSeconds > 0 ? _stepSeconds : (1.0 / 60.0);

    /// <summary>
    /// Takes this update's world time: where its admitted steps end, and how much they
    /// admitted. Call at the start of every update, before <see cref="Show"/> and <see cref="Tick"/>.
    /// </summary>
    public void Advance(ulong simulationStep, uint admittedSteps, double stepSeconds, double hostSeconds)
    {
        _updateCount++;
        _stepSeconds = stepSeconds > 0 ? stepSeconds : _stepSeconds;
        _worldSeconds = (simulationStep + admittedSteps) * stepSeconds;
        _admittedSeconds = admittedSteps * stepSeconds;

        // Host time when the update has it; an inspection or held-time manual step has none, and moves by its steps.
        _presentSeconds = hostSeconds > 0 ? hostSeconds : _admittedSeconds;
        _frames.SetDelta(_admittedSeconds, _presentSeconds);
    }

    /// <summary>Whether the viewport cover is currently held while the Engine prepares shaders and deferred resources for a newly entered area or fight.</summary>
    public bool IsPreparingScene => _coverState != SceneCoverState.Ready;

    /// <summary>How long the cover waits for an area's smoke and water at the most. It is shown without them then, and they come when they come.</summary>
    internal TimeSpan LongestForFlows { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Whether the area shown has smoke and water that aren't there yet, because the Engine still reads its rooms. Without
    /// the cover the player and their foes would see a clear and dry room for a moment (#12657).
    /// </summary>
    private bool AwaitsFlows(GameSession? session)
    {
        if (!_showingArea || session?.Runner is not { Flows: VoxelFlows flows } runner || flows.Area != runner.State.Area.QualifiedId || !flows.Pending)
        {
            return false;
        }

        if (_coverFlows != flows)
        {
            (_coverFlows, _coverFlowsSince, _coverFlowsLate) = (flows, Stopwatch.GetTimestamp(), false);
        }

        if (!_coverFlowsLate && Stopwatch.GetElapsedTime(_coverFlowsSince) >= LongestForFlows)
        {
            _coverFlowsLate = true;
            session.Log.Add($"Warning: {runner.State.Area.Name} is shown without its smoke and water, which weren't there after {LongestForFlows.TotalSeconds:0} s.");
        }

        return !_coverFlowsLate;
    }

    /// <summary>
    /// Advances the area-load cover. It waits for the area's smoke and water first, since what draws them is prepared only once
    /// they are there, and then for the shaders. On the update after a new scene's first publish, or after its smoke and water came,
    /// reads <see cref="IGraphicsService.ReadResourcePreparation"/>.<see cref="ResourcePreparationReadout.LastBatch"/>
    /// once and keeps it, then lifts the cover when <see cref="ResourcePreparationReadout.CompletedBatch"/> reaches it.
    /// </summary>
    public bool PollResourcePreparation()
    {
        if (_coverState == SceneCoverState.Ready)
        {
            return false;
        }

        if (AwaitsFlows(_activeSession))
        {
            (_coverState, _coverPublishedOnUpdate) = (SceneCoverState.AwaitingBatch, _updateCount);
            return true;
        }

        if (_coverState == SceneCoverState.AwaitingBatch)
        {
            if (_updateCount <= _coverPublishedOnUpdate)
            {
                return true;
            }

            ResourcePreparationReadout prep = _engine.Graphics.ReadResourcePreparation();
            _coverTargetBatch = prep.LastBatch;
            if (prep.CompletedBatch >= _coverTargetBatch)
            {
                _coverState = SceneCoverState.Ready;
                _coverDirty = true;
                return false;
            }

            _coverState = SceneCoverState.WaitingForBatch;
            return true;
        }

        ResourcePreparationReadout current = _engine.Graphics.ReadResourcePreparation();
        if (current.CompletedBatch >= _coverTargetBatch)
        {
            _coverState = SceneCoverState.Ready;
            _coverDirty = true;
            return false;
        }

        return true;
    }

    /// <summary>UI readout for the viewport cover while a newly entered scene's pipelines are being prepared.</summary>
    public JsonObject SceneCoverReadout()
    {
        _coverDirty = false;
        return new()
        {
            ["active"] = IsPreparingScene,
            ["label"] = IsPreparingScene ? _coverLabel : null,
        };
    }

    private void ShowFxPreview()
    {
        List<AppearanceFact> facts = [];
        _fxPreview.Show(_camera, facts);
        PublishScene(facts, []);
        _frames.Published();
        _fxPreview.ReleaseRetired();
    }

    /// <summary>
    /// Shows the session: the area around the party while playing, the fight on
    /// the combat screen, nothing otherwise. The FX preview stage takes the
    /// place of all of them while it is open.
    /// </summary>
    public void Show(GameSession session)
    {
        _activeSession = session;
        List<PlayFact> news = session.TakeSceneFacts();
        _lights.ShowCampaign(session.Campaign);
        _tactical.SyncModuleSet(session.Set);
        List<AppearanceFact> facts = [];
        List<MeshJointAttachment> jointAttachments = [];
        bool paperdoll = false;
        _showingCombat = false;
        _combatUsesAreaBackdrop = false;
        _combatFrom = default;
        _showingArea = false;
        _showingOverhead = false;
        _isClassicOverhead = false;
        _overheadLayout = null;
        _worldCameraSpec = null;
        _activeView2D = null;
        _renderingView2D = false;
        CombatLightingState? combatLighting = null;
        session.ActiveCombatAreaBackdrop = null;
        session.ActiveCombatInPlaceFrame = null;
        if (!_fxPreview.IsActive && session.Runner is CampaignRunner runner && session.Set is not null && session.Rules is RuleSet rules)
        {
            CampaignState state = runner.State;
            if (session.Screen == Screen.Combat && session.Combat is CombatObservation live && session.CombatMetadata is PendingCombatState pending)
            {
                string presentation = session.CombatPresentation(pending.Combat);
                string backdropMode = session.CombatFirstPersonBackdrop(pending.Combat);
                WorldCameraSpec combatAreaCamera = WorldCameraDomain.ResolveFor(runner);
                bool inPlaceCombat = session.IsInPlaceCombat(pending)
                    && AreaView2D.ResolveForParty(runner) is null;
                bool canUseAreaBackdrop = !inPlaceCombat
                    && string.Equals(presentation, "first_person", StringComparison.Ordinal)
                    && string.Equals(backdropMode, "area", StringComparison.Ordinal)
                    && !combatAreaCamera.IsOrthographic
                    && AreaView2D.ResolveForParty(runner) is null;

                RustyTales.Core.Grids.ProjectedBattlefield? projected = runner.Fights.ProjectedBattlefieldFor(pending);
                CombatField? field = CombatField.ForPending(rules, pending, projected);
                CombatAreaBackdrop? areaBackdrop = null;

                if (inPlaceCombat && projected is not null)
                {
                    HashSet<string> participantIds = pending.Participants.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
                    ShowLiveArea(
                        session,
                        runner,
                        rules,
                        state,
                        news,
                        facts,
                        jointAttachments,
                        forCombatBackdrop: true,
                        out _,
                        keepOverheadCamera: true,
                        excludedActorIds: participantIds);
                    PublishAreaCamera();
                    CombatInPlaceFrame inPlaceFrame = ComputeCombatInPlaceFrame(projected, combatAreaCamera);
                    _showingCombat = true;
                    _combatUsesAreaBackdrop = true;
                    session.ActiveCombatInPlaceFrame = inPlaceFrame;
                    _combatFrom = (facts.Count, jointAttachments.Count);
                    _combat.Show(
                        pending.Continuation.RandomScope!,
                        presentation,
                        live,
                        id => LiveLook(rules, session.Set, state, pending, live, id),
                        key => field is not null && rules.TerrainFigures.TryGetValue((field.Combat, key), out Definition? sprite) ? new CombatLook(rules, session.Set, sprite!, NoWardrobe) : null,
                        field,
                        floor: null,
                        backdrop: null,
                        roomWalls: null,
                        facts,
                        tiledFloor: null,
                        jointAttachments,
                        rules,
                        session.Set,
                        areaBackdrop: null,
                        inPlaceFrame: inPlaceFrame);
                }
                else if (canUseAreaBackdrop)
                {
                    ShowLiveArea(session, runner, rules, state, news, facts, jointAttachments, forCombatBackdrop: true, out _);
                    areaBackdrop = ComputeCombatAreaBackdrop(runner, state, _layout);
                    _showingCombat = true;
                    _combatUsesAreaBackdrop = true;
                    session.ActiveCombatAreaBackdrop = areaBackdrop;
                    _combatFrom = (facts.Count, jointAttachments.Count);
                    _combat.Show(
                        pending.Continuation.RandomScope!,
                        presentation,
                        live,
                        id => LiveLook(rules, session.Set, state, pending, live, id),
                        key => field is not null && rules.TerrainFigures.TryGetValue((field.Combat, key), out Definition? sprite) ? new CombatLook(rules, session.Set, sprite!, NoWardrobe) : null,
                        field,
                        floor: null,
                        backdrop: null,
                        roomWalls: null,
                        facts,
                        tiledFloor: null,
                        jointAttachments,
                        rules,
                        session.Set,
                        areaBackdrop: areaBackdrop);
                }
                else
                {
                    // The outgoing area (its fx, prefabs and tactical action decals) lets go of the camera's decal image
                    // before the fight places its own.
                    _fx.Clear();
                    _cubeStructures.Clear();
                    _prefabs.Clear();
                    _tactical.Clear();
                    _showingCombat = true;
                    combatLighting = live.Lighting;
                    (ResolvedTilemap Tilemap, Material Material, Definition Sheet, (int Width, int Height) Size)? tiledFloor = null;
                    ResolvedTilemap? visualTilemap = projected?.Tilemap
                        ?? (rules.EncounterTilemaps.TryGetValue(pending.Encounter, out ResolvedTilemap? encTm) ? encTm : null);
                    if (visualTilemap is not null && _art.ArtFor(session.Set, visualTilemap.Tileset.Sheet) is SceneArt.Art encArt)
                    {
                        tiledFloor = (visualTilemap, encArt.GetAlphaMaskMaterial(_engine.Graphics), visualTilemap.Tileset.Sheet, rules.ImageSizes[visualTilemap.Tileset.Sheet]);
                    }

                    _combat.Show(
                        pending.Continuation.RandomScope!,
                        presentation,
                        live,
                        id => LiveLook(rules, session.Set, state, pending, live, id),
                        key => field is not null && rules.TerrainFigures.TryGetValue((field.Combat, key), out Definition? sprite) ? new CombatLook(rules, session.Set, sprite!, NoWardrobe) : null,
                        field,
                        Floor(rules, session.Set, state, state.Area),
                        CombatBackdrop(rules, session.Set, state, pending.Event),
                        RoomWalls(rules, session.Set, state, state.Area),
                        facts,
                        tiledFloor,
                        jointAttachments,
                        rules,
                        session.Set,
                        areaBackdrop: null);
                    FitCombatCamera(force: true);
                }
            }
            else if (session.Screen == Screen.Play)
            {
                // The fight lets go of the camera's decal image (and its impact decals) before the area places its own.
                _combat.Leave();
                ShowLiveArea(session, runner, rules, state, news, facts, jointAttachments, forCombatBackdrop: false, out paperdoll);
            }
        }

        if (!_showingArea)
        {
            _tactical.Clear();
            _formationView.Clear();
            _fx.Clear();
            _cubeStructures.Clear();
            _prefabs.Clear();
            _ragdolls.Clear();
            _ragdollCollisionKey = default;
            RetireAreaFigures();

            // A renderer may keep its own retained presentation (a voxel scene), which shows until it leaves.
            _areaRenderer?.Leave();
            _areaRenderer = null;
            _layout = AreaLayout.Grid(1, 1);
            _groundArea = null;
            _sounds.Leave();
        }

        HearThrough(_showingOverhead ? null : _areaRenderer?.CollisionSession);
        if (!_showingCombat)
        {
            _combat.Leave();
        }

        // One camera draws at a time: the paperdoll's while the inventory is open, else the view's.
        if (paperdoll != _showingPaperdoll)
        {
            _showingPaperdoll = paperdoll;
            _engine.CameraView.SetActiveCamera(paperdoll ? _paperdoll.Camera : _camera);
            if (!paperdoll)
            {
                _paperdoll.Hide();
            }
        }

        if (!_showingArea)
        {
            if (_showingCombat && combatLighting is not null)
            {
                _lights.ShowCombatLighting((float)(combatLighting.Ambient ?? (combatLighting.Darkness ? 0.05m : 0.65m)), combatLighting.Tint, combatLighting.Darkness);
            }
            else
            {
                _lights.ShowNeutral();
            }

            StopPicture();
            _vignette.Stop();
            _vignetteFrom = 0;
            _vignetteCount = 0;
            SyncActiveVignette(session);
            RetirePartyLeader();
            ForgetCamera();
        }

        if (_fxPreview.IsActive)
        {
            _fxPreview.Show(_camera, facts);
        }

        bool leaderWasEvaluatedInWorld = _partyLeaderPublishedInWorld;
        PublishScene(facts, jointAttachments);
        if (_showingArea)
        {
            PublishAreaCamera();
        }
        _partyLeaderPublishedInWorld = _showingArea && _partyLeader is not null && (!_showingFpsBody || _fpsBodyInWorldSpace);

        string? nextCoverKey = null;
        string? nextCoverLabel = null;
        if (_showingArea && session.Runner is CampaignRunner areaRunner)
        {
            nextCoverKey = $"area:{areaRunner.State.Area.QualifiedId}";
            nextCoverLabel = areaRunner.State.Area.Name;
        }
        else if (_showingCombat && session.CombatMetadata is PendingCombatState combatMeta)
        {
            nextCoverKey = $"combat:{combatMeta.Combat.QualifiedId}";
            nextCoverLabel = combatMeta.Combat.Name;
        }

        if (nextCoverKey is null)
        {
            ResetSceneCover();
        }
        else if (!string.Equals(nextCoverKey, _coverSceneKey, StringComparison.Ordinal) || (_coverState == SceneCoverState.Ready && AwaitsFlows(session)))
        {
            _coverSceneKey = nextCoverKey;
            _coverLabel = nextCoverLabel;
            _coverTargetBatch = 0;
            _coverState = SceneCoverState.AwaitingBatch;
            _coverPublishedOnUpdate = _updateCount;
        }

        _frames.Published();

        // Timed moves start from what was shown before this publish, so they start after it.
        _areaRenderer?.StartTweens();
        _prefabs.StartTweens();
        _tactical.StartTweens();
        StartLeaderTween();
        if (_showingArea && session.Runner is CampaignRunner physicsRunner)
        {
            SyncAreaRagdolls(physicsRunner, leaderWasEvaluatedInWorld);
        }

        _combat.ReleaseRetired();
        _fx.ReleaseRetired();
        _vignette.ReleaseRetired();
        _cubeStructures.ReleaseRetired();
        _prefabs.ReleaseRetired();
        _paperdoll.ReleaseRetired();
        _partyLeaderAttachments.ReleaseRetired();
        _tactical.ReleaseRetired();
        _formationView.ReleaseRetired();
        _fxPreview.ReleaseRetired();
        ReleaseRetired();
    }

    private void PublishScene(List<AppearanceFact> facts, List<MeshJointAttachment> jointAttachments)
    {
        AppearanceFact[] next = facts.ToArray();
        MeshJointAttachment[] nextAttachments = jointAttachments.ToArray();
        HashSet<ulong> nextIds = next.Select(fact => fact.ObjectId).ToHashSet();
        ulong[] removed = _publishedIds.Where(id => !nextIds.Contains(id)).ToArray();

        _published = next;
        _publishedAttachments = nextAttachments;
        _publishedIds = nextIds;
        _engine.Graphics.PublishChanges(new AppearanceChangesRequest(_published, removed, _publishedAttachments));
    }

    /// <summary>
    /// Fits the combat camera, publishes the area camera's sample and advances animations; call in every update.
    /// The renderer shows a playback's frame as of the latest snapshot, so when any frame changes
    /// the same snapshot is published again.
    /// </summary>
    public void Tick()
    {
        if (_fxPreview.IsActive)
        {
            if (_fxPreview.Tick(_presentSeconds))
            {
                ShowFxPreview();
            }

            return;
        }

        _sounds.Step((float)_admittedSeconds);
        bool changed = false;
        bool rebuildCombat = false;
        if (_showingCombat)
        {
            changed |= _combat.Tick(_frames, (float)_admittedSeconds, out rebuildCombat);
            if (!_combatUsesAreaBackdrop)
            {
                changed |= FitCombatCamera(force: _combat.NeedsCameraShakeUpdate);
            }
            else if (_combat.NeedsCameraShakeUpdate)
            {
                changed = true;
            }
        }

        if (_showingPaperdoll)
        {
            _frames.SetDelta(_presentSeconds);
            changed |= _paperdoll.Tick(_frames, _presentSeconds);
            _frames.SetDelta(_admittedSeconds);
        }

        if (_realtimeShakeRemaining > 0f && _admittedSeconds > 0)
        {
            _realtimeShakeRemaining = MathF.Max(0f, _realtimeShakeRemaining - (float)_admittedSeconds);
            if (_realtimeShakeRemaining <= 0f)
            {
                _realtimeShakeAmplitude = 0f;
                _realtimeCameraKick = 0f;
            }

            changed = true;
        }

        bool emitTactical = false;
        bool emitFormation = false;
        bool emitFpsBody = false;
        if (_showingArea)
        {
            PublishAreaCamera();
            if (_showingOverhead && _partyLeader is IFigure leader)
            {
                // A solid leader walks while the party moves and stands idle when it stops.
                if (leader.Solid)
                {
                    leader.Play(Gliding && leader.HasAnimation("walk") ? "walk" : "idle", loop: true);
                }

                changed |= leader.Tick(_frames);
            }
            else if (_showingFpsBody && _partyLeader is IFigure fpsLeader)
            {
                bool hitStopHeld = false;
                if (_fpsHitStopRemaining > 0f)
                {
                    if (_fpsHitStopJustStarted)
                    {
                        _fpsHitStopJustStarted = false;
                        hitStopHeld = true;
                    }
                    else
                    {
                        _fpsHitStopRemaining = MathF.Max(0f, _fpsHitStopRemaining - (float)_presentSeconds);
                        if (_fpsHitStopRemaining > 0f)
                        {
                            hitStopHeld = true;
                        }
                        else
                        {
                            if (fpsLeader.IsPaused)
                            {
                                fpsLeader.SetPaused(false);
                            }

                            FlushPendingFpsClip(fpsLeader);
                        }
                    }
                }

                if (!hitStopHeld && _fpsBodyActionRemaining > 0f)
                {
                    _fpsBodyActionRemaining = MathF.Max(0f, _fpsBodyActionRemaining - (float)_admittedSeconds);
                }

                if (_fpsBodyWalkHold > 0f)
                {
                    _fpsBodyWalkHold = MathF.Max(0f, _fpsBodyWalkHold - (float)_admittedSeconds);
                    if (_fpsBodyWalkHold <= 0f && _fpsBodyStanding == "walk")
                    {
                        string idleClip = fpsLeader.HasAnimation("fps_idle") ? "fps_idle" : "idle";
                        PlayFpsClip(fpsLeader, idleClip, loop: true);
                        _fpsBodyStanding = "idle";
                    }
                }

                if (_glide is not null && !_showingPaperdoll)
                {
                    (Vector3 liveEye, double liveYaw, double livePitch) = CurrentFirstPersonCamera();
                    bool cameraChanged = !_hasLastFpsCamera
                        || Vector3.DistanceSquared(liveEye, _lastFpsCameraEye) > 1e-8f
                        || Math.Abs(liveYaw - _lastFpsCameraYaw) > 1e-5
                        || Math.Abs(livePitch - _lastFpsCameraPitch) > 1e-5;
                    if (cameraChanged)
                    {
                        if (_fpsBodyInWorldSpace)
                        {
                            fpsLeader.Place(ComputeFpsBodyPose(liveEye, liveYaw, livePitch, _fpsBodyEyeHeight, _fpsBodyOffset));
                        }

                        _lastFpsCameraEye = liveEye;
                        _lastFpsCameraYaw = liveYaw;
                        _lastFpsCameraPitch = livePitch;
                        _hasLastFpsCamera = true;
                        emitFpsBody = true;
                    }
                }

                if (!hitStopHeld)
                {
                    changed |= fpsLeader.Tick(_frames);
                }
            }

            if (!_showingPaperdoll && !_renderingView2D)
            {
                changed |= _tactical.Tick((float)_admittedSeconds, _frames, out emitTactical, (float)_presentSeconds);
                if (_pendingLeaderPhysicsRunner is CampaignRunner pendingLeaderRunner && _partyLeaderPublishedInWorld)
                {
                    SyncLeaderRagdollPhysics(pendingLeaderRunner);
                    _pendingLeaderPhysicsRunner = null;
                }

                _areaRenderer?.Step((float)_admittedSeconds);
                SyncRagdollCollision(_activeSession?.Runner, warmOnNewSession: false);
                _ragdolls.Step((float)_admittedSeconds);
                if (!_showingOverhead)
                {
                    (Vector3 fpEye, double fpYaw, _) = CameraAt(_worldSeconds);
                    changed |= _formationView.Tick(fpEye, fpYaw, Gliding, _frames, _admittedSeconds, out emitFormation);
                }
            }

            if (_picturePlayback is SheetPlayback picture)
            {
                changed |= picture.Tick(_frames, usePresentClock: true);
            }

            bool rebuildVignette = false;
            if (_vignette.IsActive)
            {
                if (_activeSession is GameSession vignetteSession)
                {
                    while (vignetteSession.TakeVignetteNextRequested())
                    {
                        if (_vignette.NextBeat())
                        {
                            changed = true;
                            rebuildVignette = true;
                        }
                    }

                    if (vignetteSession.TakeVignetteSkipRequested())
                    {
                        if (_vignette.Skip())
                        {
                            changed = true;
                            rebuildVignette = true;
                        }
                        else if (!_vignette.IsFinished)
                        {
                            vignetteSession.Notes.Add("This vignette beat cannot be skipped.");
                            _vignetteOverlayDirty = true;
                        }
                    }
                }

                changed |= _vignette.Tick(_frames, _presentSeconds, out bool vignetteBeatChanged);
                rebuildVignette |= vignetteBeatChanged || _vignette.ConsumeAppearancesChanged();
                SyncActiveVignette(_activeSession);
            }

            changed |= _areaRenderer?.Tick(_frames) == true;
            double propDt = _frames.DeltaSeconds > 0 ? _frames.DeltaSeconds : _frames.PresentDeltaSeconds;
            CampaignState? propState = _activeSession?.Runner?.State;
            foreach (Prop prop in _props)
            {
                changed |= prop.Figure.Tick(_frames);
                if (propDt > 0 && prop.SaveKey is string saveKey && prop.Figure.ActiveAnimation is not null)
                {
                    prop.ElapsedMs += propDt * 1000.0;
                    if (propState is not null)
                    {
                        propState.Features.PropAnimationElapsedMs[saveKey] = prop.ElapsedMs;
                    }
                }
            }

            foreach (DynamicPropVisual dyn in _dynamicProps.Values)
            {
                changed |= dyn.Figure.Tick(_frames);
            }

            foreach (InteractableVisual iv in _interactableVisuals.Values)
            {
                if (iv.Figure is not null)
                {
                    if (iv.Animated && _admittedSeconds > 0 && UpdatePublishedInteractableFigure(iv, _worldSeconds))
                    {
                        changed = true;
                    }

                    changed |= iv.Figure.Tick(_frames);
                }
                else if (iv.Animated && iv.Appearance is not null && _admittedSeconds > 0 && UpdatePublishedInteractableTransform(iv, _worldSeconds))
                {
                    changed = true;
                }
            }

            foreach (ActorVisual actor in _actors)
            {
                changed |= actor.Figure.Tick(_frames);
            }

            if (!_showingPaperdoll && !_renderingView2D)
            {
                changed |= _fx.Tick(_frames, _admittedSeconds);
                changed |= _lights.TickSky(_admittedSeconds);
                changed |= _prefabs.Tick(_frames, _admittedSeconds);
                if (_showingOverhead || _showingFpsBody)
                {
                    Transform? worldFrame = _showingFpsBody && !_fpsBodyInWorldSpace ? CurrentFirstPersonCameraTransform() : null;
                    changed |= _partyLeaderAttachments.Tick(_frames, _admittedSeconds, _partyLeader, visible: true, worldFrame: worldFrame);
                }
            }

            if (rebuildVignette)
            {
                int beforeCount = Math.Clamp(_vignetteFrom, 0, _published.Length);
                int oldEnd = Math.Clamp(_vignetteFrom + _vignetteCount, beforeCount, _published.Length);
                List<AppearanceFact> facts = [.. _published.AsSpan(0, beforeCount)];
                _vignette.EmitFacts(facts);
                int newVignetteCount = facts.Count - beforeCount;
                int delta = newVignetteCount - _vignetteCount;
                _vignetteCount = newVignetteCount;

                List<MeshJointAttachment> jointAttachments = [.. _publishedAttachments];
                if (!_renderingView2D && (emitTactical || emitFormation || emitFpsBody))
                {
                    int tailStart = Math.Clamp(_tacticalFrom.Appearances, oldEnd, _published.Length);
                    if (tailStart > oldEnd)
                    {
                        facts.AddRange(_published.AsSpan(oldEnd, tailStart - oldEnd));
                    }

                    _tacticalFrom = (facts.Count, Math.Min(_tacticalFrom.Attachments, jointAttachments.Count));
                    jointAttachments = [.. _publishedAttachments.AsSpan(0, _tacticalFrom.Attachments)];
                    SceneFacts tail = new(facts, jointAttachments);
                    _tactical.Emit(tail);
                    _formationView.Emit(tail);
                    if (_showingFpsBody && !_showingPaperdoll && _partyLeader is IFigure fpsLeaderFig)
                    {
                        EmitFpsBody(fpsLeaderFig, facts, jointAttachments);
                    }

                    emitTactical = false;
                    emitFormation = false;
                    emitFpsBody = false;
                }
                else
                {
                    if (oldEnd < _published.Length)
                    {
                        facts.AddRange(_published.AsSpan(oldEnd));
                    }

                    _tacticalFrom = (Math.Max(facts.Count - (_published.Length - _tacticalFrom.Appearances), Math.Max(0, _tacticalFrom.Appearances + delta)), _tacticalFrom.Attachments);
                }

                PublishScene(facts, jointAttachments);
                _frames.Published();
                _vignette.ReleaseRetired();
                _tactical.ReleaseRetired();
                _formationView.ReleaseRetired();
                _partyLeaderAttachments.ReleaseRetired();
                _vignetteOverlayDirty = true;
                return;
            }
        }

        if (rebuildCombat)
        {
            if (_combatUsesAreaBackdrop)
            {
                List<AppearanceFact> facts = [.. _published.AsSpan(0, Math.Min(_combatFrom.Appearances, _published.Length))];
                List<MeshJointAttachment> jointAttachments = [.. _publishedAttachments.AsSpan(0, Math.Min(_combatFrom.Attachments, _publishedAttachments.Length))];
                _combat.RebuildFacts(facts, jointAttachments);
                PublishScene(facts, jointAttachments);
                _frames.Published();
                _combat.ReleaseRetired();
            }
            else
            {
                List<AppearanceFact> facts = [];
                List<MeshJointAttachment> jointAttachments = [];
                _combat.RebuildFacts(facts, jointAttachments);
                PublishScene(facts, jointAttachments);
                _frames.Published();
                _combat.ReleaseRetired();
            }
        }
        else if (!_renderingView2D && (emitTactical || emitFormation || emitFpsBody))
        {
            // A phase FX ended, front-rank formation figures moved, or the camera-driven FPS rig updated: emit them again over what else shows.
            List<AppearanceFact> facts = [.. _published.AsSpan(0, Math.Min(_tacticalFrom.Appearances, _published.Length))];
            List<MeshJointAttachment> jointAttachments = [.. _publishedAttachments.AsSpan(0, Math.Min(_tacticalFrom.Attachments, _publishedAttachments.Length))];
            SceneFacts tail = new(facts, jointAttachments);
            _tactical.Emit(tail);
            _formationView.Emit(tail);
            if (_showingFpsBody && !_showingPaperdoll && _partyLeader is IFigure fpsLeaderFig)
            {
                EmitFpsBody(fpsLeaderFig, facts, jointAttachments);
            }

            PublishScene(facts, jointAttachments);
            _frames.Published();
            _tactical.ReleaseRetired();
            _formationView.ReleaseRetired();
            _partyLeaderAttachments.ReleaseRetired();
        }
        else if (changed)
        {
            _engine.Graphics.PublishChanges(new AppearanceChangesRequest(_published, Array.Empty<ulong>(), _publishedAttachments));
        }
    }

    /// <summary>
    /// Glides the first-person camera to <paramref name="targetEye"/> and <paramref name="targetYaw"/> (degrees):
    /// over the party's timed move when one carries it, else over a short ease; cuts on area changes and teleports.
    /// </summary>
    private void SetFirstPersonCamera(string areaId, Vector3 targetEye, double targetYaw, TacticalFigures.PartyMove? move)
    {
        bool presetChanged = _lastCameraPreset is not null && !string.Equals(_lastCameraPreset, WorldCameraPresets.FirstPerson, StringComparison.Ordinal);
        _lastCameraPreset = WorldCameraPresets.FirstPerson;
        if (presetChanged)
        {
            _cameraCut = true;
            _cameraAreaId = areaId;
            _glide = new CameraGlide(targetEye, targetEye, targetYaw, targetYaw, 0, 0, _worldSeconds, 0, false, null);
            return;
        }

        AimCamera(areaId, targetEye, targetYaw, 0, 1.5f, move);
    }

    private void SetContinuousCamera(string areaId, Vector3 targetEye, double targetYaw, double targetPitch, double trackSeconds)
    {
        _lastCameraPreset = WorldCameraPresets.FirstPerson;
        (Vector3 eye, double currentYaw, double currentPitch) = CameraAt(_worldSeconds);
        if (_glide is not CameraGlide glide || _cameraAreaId != areaId || Vector3.Distance(eye, targetEye) > 4.0f)
        {
            _cameraAreaId = areaId;
            _glide = new CameraGlide(targetEye, targetEye, targetYaw, targetYaw, targetPitch, targetPitch, _worldSeconds, 0, true, null);
            _cameraCut = true;
            return;
        }

        bool sameTarget = Vector3.DistanceSquared(glide.To, targetEye) < 1e-6f
            && Math.Abs(ShortestAngleDelta(glide.ToYaw, targetYaw)) < 1e-4
            && Math.Abs(glide.ToPitch - targetPitch) < 1e-4;
        if (sameTarget)
        {
            return;
        }

        if (trackSeconds <= 1e-4)
        {
            // Direct continuous FPS tracking: Engine's CameraInterpolation.Pose smooths fixed steps without extra SceneView glide lag (#11873).
            _glide = new CameraGlide(
                targetEye,
                targetEye,
                targetYaw,
                targetYaw,
                targetPitch,
                targetPitch,
                _worldSeconds,
                0.0,
                Linear: true,
                Key: null);
            return;
        }

        double seconds = Math.Clamp(trackSeconds, 0.016, 0.12);
        _glide = new CameraGlide(
            eye,
            targetEye,
            currentYaw,
            currentYaw + ShortestAngleDelta(currentYaw, targetYaw),
            currentPitch,
            targetPitch,
            _worldSeconds,
            seconds,
            Linear: true,
            Key: null);
    }

    private void SetOverheadCamera(string areaId, Vector3 cameraFocus, Vector3 partySpot, Facing facing, TacticalFigures.PartyMove? move, WorldCameraSpec spec)
    {
        _partyLeaderFacing = facing;
        if (facing == Facing.East)
        {
            _partyLeaderFacingRight = true;
        }
        else if (facing == Facing.West)
        {
            _partyLeaderFacingRight = false;
        }

        bool presetChanged = !string.Equals(_lastCameraPreset, spec.Preset, StringComparison.Ordinal);
        bool roomChanged = _lastActiveRoom != spec.ActiveRoom;
        _lastCameraPreset = spec.Preset;
        _lastActiveRoom = spec.ActiveRoom;

        if (presetChanged || (spec.ActiveRoom is not null && roomChanged))
        {
            _cameraCut = true;
            _cameraAreaId = areaId;
            _glide = new CameraGlide(cameraFocus, cameraFocus, spec.Yaw, spec.Yaw, spec.Pitch, spec.Pitch, _worldSeconds, 0, false, null);
        }
        else
        {
            AimCamera(areaId, cameraFocus, spec.Yaw, spec.Pitch, 1.6f, spec.ActiveRoom is not null ? null : move);
        }

        // Track party leader placement & step tweening independently of camera focus so camera.follow="room"
        // keeps the camera locked to the room center while _partyLeader walks cell-by-cell (#11879).
        AimPartyLeader(areaId, partySpot, move, cut: _cameraCut);
    }

    private void AimPartyLeader(string areaId, Vector3 target, TacticalFigures.PartyMove? move, bool cut)
    {
        Vector3 current = LeaderAt(_worldSeconds);
        if (cut || _leaderGlide is not CameraGlide glide || _leaderAreaId != areaId || Vector3.Distance(current, target) > 1.61f)
        {
            _leaderAreaId = areaId;
            _leaderGlide = new CameraGlide(target, target, 0, 0, 0, 0, _worldSeconds, 0, false, null);
            _leaderTweenPending = false;
            return;
        }

        bool sameTarget = Vector3.DistanceSquared(glide.To, target) < 1e-6f;
        if (move is not null ? glide.Key == move.Key : sameTarget)
        {
            return;
        }

        double seconds = move is null ? CameraGlideSeconds : Math.Max(0, move.Seconds - move.Elapsed);
        _leaderGlide = new CameraGlide(current, target, 0, 0, 0, 0, _worldSeconds, seconds, move is not null, move?.Key);
        _leaderTweenPending = seconds > 0;
    }

    private Vector3 LeaderAt(double time)
    {
        if (_leaderGlide is not CameraGlide glide)
        {
            return Vector3.Zero;
        }

        float t = glide.Seconds > 0 ? (float)Math.Clamp((time - glide.Start) / glide.Seconds, 0, 1) : 1f;
        float eased = glide.Linear ? t : EaseOutCubic(t);
        return Vector3.Lerp(glide.From, glide.To, eased);
    }

    /// <summary>
    /// Starts a glide to <paramref name="target"/>, or keeps the one under way when it already
    /// goes there. A glide the party's own move times lasts what is left of the move.
    /// </summary>
    private void AimCamera(string areaId, Vector3 target, double yaw, double pitch, float teleport, TacticalFigures.PartyMove? move)
    {
        (Vector3 eye, double currentYaw, double currentPitch) = CameraAt(_worldSeconds);
        if (_glide is not CameraGlide glide || _cameraAreaId != areaId || Vector3.Distance(eye, target) > teleport + 0.01f)
        {
            _cameraAreaId = areaId;
            _glide = new CameraGlide(target, target, yaw, yaw, pitch, pitch, _worldSeconds, 0, false, null);
            _cameraCut = true;
            return;
        }

        bool sameTarget = Vector3.DistanceSquared(glide.To, target) < 1e-6f
            && Math.Abs(ShortestAngleDelta(glide.ToYaw, yaw)) < 1e-4
            && Math.Abs(glide.ToPitch - pitch) < 1e-4;
        if (move is not null ? glide.Key == move.Key : sameTarget)
        {
            return;
        }

        double seconds = move is null ? CameraGlideSeconds : Math.Max(0, move.Seconds - move.Elapsed);
        _glide = new CameraGlide(eye, target, currentYaw, currentYaw + ShortestAngleDelta(currentYaw, yaw), currentPitch, pitch, _worldSeconds, seconds, move is not null, move?.Key);
    }

    /// <summary>The area camera starts over: the next area it shows, it cuts to.</summary>
    private void ForgetCamera()
    {
        _glide = null;
        _cameraAreaId = null;
        _leaderGlide = null;
        _leaderAreaId = null;
        _lastActiveRoom = null;
        _lastCameraPreset = null;
        _cameraCut = true;
        _leaderTweenPending = false;
    }

    /// <summary>Whether the area camera is still gliding at world time.</summary>
    private bool Gliding => _glide is CameraGlide glide && _worldSeconds < glide.Start + glide.Seconds;

    /// <summary>
    /// Publishes the area camera as a sample at this update's world time: the Engine
    /// interpolates between samples at every presented frame, one step behind, and
    /// holds when world time does. Fits the overhead camera to the view's shape.
    /// </summary>
    private void PublishAreaCamera()
    {
        if (_glide is null)
        {
            return;
        }

        (Vector3 eye, double yaw, double pitch) = CameraAt(_worldSeconds);
        double aspect = ReadViewportAspect();
        CameraDescriptor descriptor;
        if (_overheadLayout is AreaLayout layout && _worldCameraSpec is WorldCameraSpec spec)
        {
            Vector3? targetOverride = spec.TargetOverride is { } t
                ? new Vector3((float)t.X, (float)t.Y, (float)t.Z)
                : null;
            OrthoRoomBounds? activeRoom = spec.ActiveRoom is { } room
                ? new OrthoRoomBounds(room.X, room.Y, room.Width, room.Height)
                : null;
            OrthographicWorldCameraParams camParams = new(
                YawDegrees: yaw,
                PitchDegrees: pitch,
                ExplicitOrthoSize: spec.OrthoSize,
                Zoom: spec.Zoom,
                Distance: spec.Distance,
                ClampBounds: spec.ClampBounds,
                PanX: spec.PanX,
                PanZ: spec.PanZ,
                TargetOverride: targetOverride,
                IsClassicOverhead: spec.IsClassicOverhead,
                NearClip: spec.NearClip,
                FarClip: spec.FarClip,
                HasExplicitFarClip: spec.HasExplicitFarClip,
                SafeAreaBottom: _activeSafeAreaBottom,
                ActiveRoom: activeRoom);
            OrthographicCameraFrame frame = WorldCamera.BuildOrthographicFrame(
                layout,
                eye,
                camParams,
                aspect,
                spec.IsClassicOverhead ? null : GroundUnder);
            descriptor = frame.Descriptor;

            // A shake slides the view across the ground: an orthographic camera shows no movement along its own axis.
            Vector3 shake = ShakeOffset();
            if (shake != Vector3.Zero)
            {
                Vector3 across = new(shake.X, 0f, shake.Z);
                descriptor = new CameraDescriptor(
                    frame.Pose with { Position = frame.Pose.Position + across },
                    CameraBasisMode.Derived,
                    default,
                    frame.Descriptor.Projection,
                    frame.Descriptor.Viewport);
            }

            _sceneEye.Position = frame.Pose.Position;
            _lastPublishedCamera = descriptor;
            _lastPublishedAspect = frame.Aspect;
            _lastPublishedTarget = frame.Target;
            _lastPublishedOrthoHeight = frame.OrthoHeight;
        }
        else
        {
            (Vector3 finalEye, double finalYaw, double finalPitch) = CurrentFirstPersonCamera();
            if (_combatUsesAreaBackdrop)
            {
                finalEye += _combat.CameraShakeOffset;
            }

            descriptor = Camera(new CameraPose(finalEye, finalPitch, finalYaw), _activeFieldOfView, _activeNearClip, _activeFarClip);
            _sceneEye.Position = finalEye;
            _lastPublishedCamera = descriptor;
            _lastPublishedAspect = aspect;
            _lastPublishedTarget = finalEye;
            _lastPublishedOrthoHeight = 0;
        }

        _lights.Carry(eye, _worldSeconds);
        // When a camera-local FPS viewmodel is active, publish the latest camera immediately so world-space
        // muzzle flashes, mounted particle emitters, and lights align with the viewmodel on every mouselook/kick frame (#12001).
        CameraInterpolation sampling = _showingFpsBody ? CameraInterpolation.Latest : CameraInterpolation.Pose;
        LastPublishedCameraInterpolation = sampling;
        _engine.CameraView.UpdateCameraSample(new CameraSampleRequest(_camera, descriptor, _worldSeconds, _stepSeconds, sampling, (byte)(_cameraCut ? 1 : 0)));
        _cameraCut = false;
    }

    /// <summary>Live first-person camera eye, yaw, and pitch including active shake and kick on the current frame (#12001).</summary>
    private (Vector3 Eye, double Yaw, double Pitch) CurrentFirstPersonCamera()
    {
        (Vector3 eye, double yaw, double pitch) = CameraAt(_worldSeconds);
        Vector3 finalEye = eye + ShakeOffset();
        double finalPitch = pitch;
        if (_realtimeShakeRemaining > 0f && _realtimeShakeDuration > 0f && MathF.Abs(_realtimeCameraKick) > 1e-4f)
        {
            float decay = Math.Clamp(_realtimeShakeRemaining / _realtimeShakeDuration, 0f, 1f);
            finalPitch += _realtimeCameraKick * 2.8 * decay;
        }

        return (finalEye, yaw, finalPitch);
    }

    /// <summary>Camera-to-world rotation quaternion for compass <paramref name="yawDegrees"/> and upward-positive <paramref name="pitchDegrees"/> (#12001).</summary>
    internal static Quaternion CameraRotation(double yawDegrees, double pitchDegrees)
    {
        float yawRad = (float)(yawDegrees * (Math.PI / 180.0));
        float pitchRad = (float)(pitchDegrees * (Math.PI / 180.0));
        return Quaternion.Normalize(
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, -yawRad)
            * Quaternion.CreateFromAxisAngle(Vector3.UnitX, pitchRad));
    }

    /// <summary>Current live world-space camera transform for lifting viewmodel sockets/lights into world space (#12001).</summary>
    private Transform CurrentFirstPersonCameraTransform()
    {
        (Vector3 liveEye, double liveYaw, double livePitch) = CurrentFirstPersonCamera();
        return new Transform(liveEye, CameraRotation(liveYaw, livePitch), Vector3.One);
    }

    /// <summary>Resolves a socket on a camera-local viewmodel figure into world space using the live camera transform (#12001).</summary>
    private static Vector3 ResolveViewmodelSocketInWorld(IFigure viewmodelFigure, string? socket, Transform cameraWorld)
    {
        Vector3 cameraLocal = viewmodelFigure.Anchor(socket);
        return cameraWorld.Translation + Vector3.Transform(cameraLocal, cameraWorld.Rotation);
    }

    /// <summary>
    /// Computes the camera-local <see cref="FigurePose"/> for a first-person rigged body drawn on
    /// <see cref="RenderLayer.Viewmodel"/>, keeping the rig and held weapon locked to the presented
    /// camera frame across every yaw, pitch, glide, and kick (#12001).
    /// </summary>
    internal static FigurePose ComputeFpsViewmodelPose(float eyeHeight, Vector3 fpsOffset) =>
        ComputeFpsBodyPose(Vector3.Zero, 0.0, 0.0, eyeHeight, fpsOffset);

    /// <summary>
    /// Computes the camera-driven 3D <see cref="FigurePose"/> for a first-person rigged body,
    /// pivoting rigidly around <paramref name="eye"/> so the held weapon and arms stay locked to
    /// screen space at every yaw and pitch angle while matching legacy <c>fps_offset</c> 1:1 at level pitch (#12001).
    /// </summary>
    internal static FigurePose ComputeFpsBodyPose(
        Vector3 eye,
        double yawDegrees,
        double pitchDegrees,
        float eyeHeight,
        Vector3 fpsOffset)
    {
        Quaternion camRot = CameraRotation(yawDegrees, pitchDegrees);
        Quaternion figureOrient = Quaternion.Normalize(
            camRot * Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI));
        // Camera-local coordinates: +X right, +Y up, -Z forward; fpsOffset is authored as (right, up, forward).
        Vector3 localOffset = new(fpsOffset.X, fpsOffset.Y - eyeHeight, -fpsOffset.Z);
        Vector3 ground = eye + Vector3.Transform(localOffset, camRot);
        float figureYaw = TacticalFigures.WorldYaw(yawDegrees);
        return new FigurePose(ground, figureYaw, FaceRight: true, Scale: 1f, Orientation: figureOrient);
    }

    /// <summary>Where a running shake (a hit, or a script's camera_cue) moves the camera at this world time; zero when none runs.</summary>
    private Vector3 ShakeOffset()
    {
        if (_realtimeShakeRemaining <= 0f || _realtimeShakeDuration <= 0f || _realtimeShakeAmplitude <= 0f)
        {
            return Vector3.Zero;
        }

        float decay = Math.Clamp(_realtimeShakeRemaining / _realtimeShakeDuration, 0f, 1f);
        float phase = (float)(_worldSeconds * 48.0);
        float mag = _realtimeShakeAmplitude * decay;
        return new Vector3(MathF.Sin(phase) * mag, MathF.Cos(phase * 1.37f) * mag * 0.7f, MathF.Cos(phase * 0.83f) * mag);
    }

    private double ReadViewportAspect()
    {
        CameraViewportAnchorReadout anchor = _engine.CameraView.ReadViewportAnchor(new(ViewAnchor));
        CameraSurfaceReadout surface = _engine.CameraView.ReadSurface();
        double width = (anchor.Reported ? anchor.Width : 1) * surface.CssWidth;
        double height = (anchor.Reported ? anchor.Height : 1) * surface.CssHeight;
        return Math.Max(0.4, width > 0 && height > 0 ? width / height : 16.0 / 9.0);
    }

    /// <summary>Unprojects a normalized bottom-left viewport coordinate through the active camera via Engine <see cref="CameraQueries.Ray"/>.</summary>
    public WorldPickResult PickViewport(float u, float v)
    {
        if (_lastPublishedCamera is not CameraDescriptor desc)
        {
            return new WorldPickResult(false, false, Vector3.Zero, 0, 0, default);
        }

        return WorldCamera.PickGround(
            desc,
            _lastPublishedAspect,
            new Vector2(u, v),
            _isClassicOverhead ? null : GroundUnder,
            _layout.CellSize,
            _layout.Width,
            _layout.Height,
            _lastPublishedTarget.Y);
    }

    /// <summary>Projects a world point through the active camera via Engine <see cref="CameraQueries.Project"/>.</summary>
    public CameraProjectionResult? ProjectWorldPoint(Vector3 worldPoint)
    {
        if (_lastPublishedCamera is not CameraDescriptor desc)
        {
            return null;
        }

        return WorldCamera.Project(desc, _lastPublishedAspect, worldPoint);
    }

    /// <summary>Returns a deterministic JSON readout of the live Engine camera descriptor, aspect, and projected selection diamond.</summary>
    public JsonObject CameraReadout()
    {
        JsonObject obj = new()
        {
            ["aspect"] = Math.Round(_lastPublishedAspect, 4),
            ["orthoHeight"] = Math.Round(_lastPublishedOrthoHeight, 4),
            ["target"] = new JsonArray(Math.Round(_lastPublishedTarget.X, 4), Math.Round(_lastPublishedTarget.Y, 4), Math.Round(_lastPublishedTarget.Z, 4)),
        };

        if (_lastPublishedCamera is CameraDescriptor desc)
        {
            obj["pose"] = new JsonObject
            {
                ["position"] = new JsonArray(Math.Round(desc.Pose.Position.X, 4), Math.Round(desc.Pose.Position.Y, 4), Math.Round(desc.Pose.Position.Z, 4)),
                ["yaw"] = Math.Round(desc.Pose.YawDegrees, 4),
                ["pitch"] = Math.Round(desc.Pose.PitchDegrees, 4),
            };
            obj["projectionKind"] = desc.Projection.Kind.ToString().ToLowerInvariant();
            obj["near"] = desc.Projection.Near;
            obj["far"] = desc.Projection.Far;
            if (desc.Projection.Kind == CameraProjectionKind.Orthographic && _layout.CellSize > 1e-4f)
            {
                float y0 = _isClassicOverhead ? 0f : _lastPublishedTarget.Y;
                CameraProjectionResult p00 = WorldCamera.Project(desc, _lastPublishedAspect, new Vector3(0f, y0, 0f));
                CameraProjectionResult p10 = WorldCamera.Project(desc, _lastPublishedAspect, new Vector3(_layout.CellSize, y0, 0f));
                CameraProjectionResult p01 = WorldCamera.Project(desc, _lastPublishedAspect, new Vector3(0f, y0, _layout.CellSize));
                obj["orthoGrid"] = new JsonObject
                {
                    ["u0"] = Math.Round(p00.NormalizedPoint.X, 6),
                    ["v0"] = Math.Round(p00.NormalizedPoint.Y, 6),
                    ["duDx"] = Math.Round(p10.NormalizedPoint.X - p00.NormalizedPoint.X, 6),
                    ["dvDx"] = Math.Round(p10.NormalizedPoint.Y - p00.NormalizedPoint.Y, 6),
                    ["duDy"] = Math.Round(p01.NormalizedPoint.X - p00.NormalizedPoint.X, 6),
                    ["dvDy"] = Math.Round(p01.NormalizedPoint.Y - p00.NormalizedPoint.Y, 6),
                    ["width"] = _layout.Width,
                    ["height"] = _layout.Height,
                };
            }

            if (_worldCameraSpec is { SelectedCell: { } cell })
            {
                Vector2[] corners = WorldCamera.ProjectCellQuad(
                    desc,
                    _lastPublishedAspect,
                    cell.X,
                    cell.Y,
                    _layout.CellSize,
                    _isClassicOverhead ? null : GroundUnder);
                JsonArray screenCorners = new();
                foreach (Vector2 c in corners)
                {
                    // Convert Engine bottom-left normalized [0..1] to DOM top-left [0..1] for SVG overlay.
                    screenCorners.Add((JsonNode)new JsonArray(Math.Round(c.X, 5), Math.Round(1.0 - c.Y, 5)));
                }

                obj["selectedCellScreen"] = screenCorners;
            }
        }

        return obj;
    }

    /// <summary>Merges live camera readout (pose, aspect, orthoHeight, projected selected cell quad) into <paramref name="cameraProjection"/>.</summary>
    public void EnrichCameraProjection(JsonObject? cameraProjection)
    {
        if (cameraProjection is null || !_showingArea)
        {
            _lastPublishedQuadKey = null;
            return;
        }

        JsonObject live = CameraReadout();
        foreach (KeyValuePair<string, JsonNode?> kv in live)
        {
            cameraProjection[kv.Key] = kv.Value?.DeepClone();
        }

        _lastPublishedQuadKey = live.TryGetPropertyValue("selectedCellScreen", out JsonNode? quad)
            ? quad?.ToJsonString()
            : null;
    }

    private void ResetSceneCover()
    {
        if (_coverState != SceneCoverState.Ready || _coverSceneKey is not null)
        {
            _coverState = SceneCoverState.Ready;
            _coverSceneKey = null;
            _coverLabel = null;
            _coverTargetBatch = 0;
            _coverFlows = null;
            _coverDirty = true;
        }
    }

    private void SyncActiveVignette(GameSession? session)
    {
        if (session is null)
        {
            return;
        }

        LiveVignetteState? next = _vignette.IsActive ? _vignette.CurrentState() : null;
        if (!Equals(session.ActiveVignette, next))
        {
            session.ActiveVignette = next;
            _vignetteOverlayDirty = true;
        }
    }

    /// <summary>Whether the projected selected-cell overlay, vignette beat caption, or area-load cover changed since the last UI projection.</summary>
    public bool NeedsOverlayRepublish()
    {
        if (_coverDirty || _vignetteOverlayDirty)
        {
            _coverDirty = false;
            _vignetteOverlayDirty = false;
            return true;
        }

        if (!_showingArea || _lastPublishedCamera is not CameraDescriptor desc || _worldCameraSpec is not { SelectedCell: { } cell })
        {
            return false;
        }

        Vector2[] corners = WorldCamera.ProjectCellQuad(
            desc,
            _lastPublishedAspect,
            cell.X,
            cell.Y,
            _layout.CellSize,
            _isClassicOverhead ? null : GroundUnder);
        JsonArray screenCorners = new();
        foreach (Vector2 c in corners)
        {
            screenCorners.Add((JsonNode)new JsonArray(Math.Round(c.X, 5), Math.Round(1.0 - c.Y, 5)));
        }

        return !string.Equals(screenCorners.ToJsonString(), _lastPublishedQuadKey, StringComparison.Ordinal);
    }

    /// <summary>
    /// The overhead leader stands where the party is going; the Engine tweens it there
    /// from where it was shown, over the camera's glide, on world time.
    /// </summary>
    private void StartLeaderTween()
    {
        if (!_leaderTweenPending || _partyLeader is not IFigure leader || _leaderGlide is not CameraGlide glide)
        {
            _leaderTweenPending = false;
            return;
        }

        _leaderTweenPending = false;
        double left = glide.Start + glide.Seconds - _worldSeconds;
        if (left <= 0)
        {
            return;
        }

        Vector3 from = new(glide.From.X - glide.To.X, 0f, glide.From.Z - glide.To.Z);
        TweenSegment[] segments = [TweenSegment.Move(from, Vector3.Zero, (float)left, glide.Linear ? TweenEasing.Linear : TweenEasingKind.CubicOut)];
        foreach (ulong objectId in leader.Objects)
        {
            _engine.Tween.Start(new TweenStartRequest(objectId, segments, ReadOnlyMemory<TweenMarker>.Empty, 1, false, false, TweenClock.World, TweenStart.FromPresented, 0));
        }
    }

    private void ShowPartyLeader(RuleSet rules, ModuleSet set, CampaignRunner runner, CampaignState state, List<AppearanceFact> facts, List<MeshJointAttachment> jointAttachments)
    {
        Definition? overrideSheet = runner.Grid.ActivePartySprite();
        FigureDress? dress = overrideSheet is null && state.Party.FirstOrDefault() is Character leader
            ? CharacterFigure.Dress(rules, leader)
            : null;
        Definition? sheet = overrideSheet ?? dress?.Sheet;
        IReadOnlyDictionary<string, int> held = dress?.Params ?? NoWardrobe;

        string billboardTag = _isClassicOverhead ? "face" : "up";
        string key = sheet is not null ? $"sprite:{sheet.QualifiedId}:{billboardTag}" : $"fallback:party_leader:{billboardTag}";
        if (_partyLeaderKey != key)
        {
            RetirePartyLeader();
            _partyLeaderKey = key;
            FigureBillboard billboard = _isClassicOverhead ? FigureBillboard.Facing : FigureBillboard.Upright;
            _partyLeader = (sheet is null ? null : _renderers.CreateFigure(GameAreaScene.CreateFigureRequest(rules, set, sheet, held, billboard, dress?.Colors)))
                ?? new BoxFigure(_engine.Graphics, _ids.Objects.Take(), new Color(0.28f, 0.55f, 0.92f, 1f), new Vector3(0.42f, 0.72f, 0.42f));
            _partyLeader.Play("idle", loop: true);
        }
        else
        {
            _partyLeader!.Wear(held, _retired);
            _partyLeader.Paint(dress?.Colors ?? FigurePalette.Empty);
        }

        _partyLeaderSheet = sheet;
        _partyLeaderPhysicsKey = TacticsDomain.ActiveLeader(state) is Character pointman ? PresentationCues.CharacterFigureKey(pointman.Id) : null;
        _partyLeaderAttachments.Sync(rules, set, dress?.MountedAttachments);

        SceneFacts scene = new(facts, jointAttachments);
        _partyLeader.Place(PartyLeaderPose(_leaderGlide?.To ?? Vector3.Zero, _partyLeader));
        _partyLeader.Emit(true, scene);
        _partyLeaderAttachments.EmitFacts(_partyLeader, _partyLeaderFacingRight, true, scene);
    }

    /// <summary>Where the overhead party token stands over <paramref name="spot"/>: a solid figure turned to the party's facing, a flat one flipped to its last east or west.</summary>
    private FigurePose PartyLeaderPose(Vector3 spot, IFigure leader)
    {
        float groundY = _isClassicOverhead ? 0f : spot.Y;
        if (leader.Solid)
        {
            float yaw = _partyLeaderFacing switch
            {
                Facing.East => MathF.PI * 0.5f,
                Facing.North => MathF.PI,
                Facing.West => -MathF.PI * 0.5f,
                _ => 0f,
            };
            return new FigurePose(new Vector3(spot.X, groundY + (_isClassicOverhead ? 0.02f : 0f), spot.Z), yaw, _partyLeaderFacingRight);
        }

        // Lifted a hair off flat tiles so it never fights the ground for depth; grounded cleanly on 3D worlds.
        return new FigurePose(new Vector3(spot.X, groundY + (_isClassicOverhead ? 0.04f : 0.01f), spot.Z), 0f, _partyLeaderFacingRight);
    }

    /// <summary>
    /// Renders the active pointman's headless 3D rig (rigged_glb / parahuman) anchored to the player's
    /// first-person pose with their active hotbar weapon GLB riding <c>hand_r</c> (#11961).
    /// Returns false when the active pointman has no solid 3D rigged figure (falling back to 2D viewmodel).
    /// </summary>
    private bool ShowFpsBody(
        RuleSet rules,
        ModuleSet set,
        CampaignRunner runner,
        CampaignState state,
        IReadOnlyList<PlayFact> news,
        WorldPose pose,
        float eyeHeight)
    {
        int leaderIdx = TacticsDomain.ActiveLeaderIndex(state);
        if (leaderIdx < 0 || leaderIdx >= state.Party.Count)
        {
            return false;
        }

        Character leader = state.Party[leaderIdx];
        HotbarDomain.ResolveActiveSlot(rules, state, leader, out ItemCopy? activeWeapon);
        FigureDress? dress = CharacterFigure.Dress(rules, leader, activeWeapon?.Item);
        if (dress is null
            || !dress.Sheet.Json.TryGetProperty("figure", out JsonElement figEl)
            || !figEl.TryGetProperty("kind", out JsonElement kindEl)
            || kindEl.ValueKind != JsonValueKind.String
            || kindEl.GetString() is not (RendererKinds.RiggedGlb or RendererKinds.Parahuman))
        {
            return false;
        }

        Definition renderSheet = rules.TryReference(dress.Sheet, "$.figure.headless_model") ?? dress.Sheet;
        bool usingPrebakedHeadless = renderSheet != dress.Sheet;
        string key = $"fps:{leader.Id}:{renderSheet.QualifiedId}";
        if (_partyLeaderKey != key)
        {
            RetirePartyLeader();
            _partyLeaderKey = key;
            _partyLeader = _renderers.CreateFigure(GameAreaScene.CreateFigureRequest(rules, set, renderSheet, dress.Params, FigureBillboard.Upright, dress.Colors));
            if (_partyLeader is null)
            {
                _partyLeaderKey = null;
                return false;
            }

            string initIdle = _partyLeader.HasAnimation("fps_idle") ? "fps_idle" : "idle";
            _partyLeader.Play(initIdle, loop: true);
            _fpsBodyStanding = "idle";
        }
        else
        {
            _partyLeader!.Wear(dress.Params, _retired);
            _partyLeader.Paint(dress.Colors);
        }

        string memberKey = PresentationCues.CharacterFigureKey(leader.Id);
        _partyLeaderSheet = renderSheet;
        _partyLeaderPhysicsKey = memberKey;
        TacticalFigures.ResolveFigureOverrides(dress.Sheet, leader.Conditions, state.Features, memberKey, out Dictionary<string, string> clipOverrides, out HashSet<string> hiddenParts);
        if (!usingPrebakedHeadless)
        {
            if (figEl.TryGetProperty("fps_hide_parts", out JsonElement hideEl) && hideEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement pEl in hideEl.EnumerateArray())
                {
                    if (pEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(pEl.GetString()))
                    {
                        hiddenParts.Add(pEl.GetString()!.Trim());
                    }
                }
            }
            else
            {
                hiddenParts.Add("head");
                hiddenParts.Add("neck");
            }
        }

        _partyLeader!.SetClipOverrides(clipOverrides);
        _partyLeader.SetHiddenParts(hiddenParts);

        // Anchor the headless 3D rig rigidly in camera space around the live eye pivot so the arms and held weapon
        // stay locked to screen space and crosshair alignment at every yaw/pitch angle (#12001).
        Vector3 fpsOffset = new(0f, 0f, -0.18f);
        if (figEl.TryGetProperty("fps_offset", out JsonElement offEl) && offEl.ValueKind == JsonValueKind.Array && offEl.GetArrayLength() >= 3)
        {
            fpsOffset = new Vector3((float)offEl[0].GetDouble(), (float)offEl[1].GetDouble(), (float)offEl[2].GetDouble());
        }

        _fpsBodyEyeHeight = eyeHeight;
        _fpsBodyOffset = fpsOffset;

        // Compare actual player world position (not pitched rig ground) so looking up/down in place never triggers fps_walk (#12001).
        Vector3 playerPos = new((float)pose.Point.X, (float)pose.Point.Z, (float)pose.Point.Y);
        bool moved = _hasLastFpsBodyPos && Vector3.Distance(playerPos, _lastFpsBodyPos) > 1e-3f
            && news.OfType<ContinuousMovedFact>().LastOrDefault() is not { Walked: false };
        _lastFpsBodyPos = playerPos;
        _hasLastFpsBodyPos = true;

        string? partyBodyId = TacticsArea.Find(rules, state.Area.QualifiedId)?.Party?.Id;
        bool startedActionClip = false;
        foreach (PlayFact fact in news)
        {
            if (fact is ActionPhaseFact phase
                && phase.Area == state.Area.QualifiedId
                && phase.Body == partyBodyId
                && string.Equals(phase.Actor, leader.Id, StringComparison.Ordinal))
            {
                string local = phase.Action[(phase.Action.IndexOf(':') + 1)..];
                string own = $"fps_{local}";
                if (_partyLeader.HasAnimation(own))
                {
                    // The action's own clip plays once, from the windup to the end of the recovery: later phases carry on in it (#12142).
                    if (_fpsBodyAction != (own, phase.ActionStartMs))
                    {
                        float into = (phase.StartMs - phase.ActionStartMs) / 1000f;
                        float whole = MathF.Max(0.08f, phase.ActionMs / 1000f);
                        PlayFpsClipTimed(_partyLeader, own, whole, into);
                        _fpsBodyAction = (own, phase.ActionStartMs);
                        _fpsBodyActionRemaining = MathF.Max(0.08f, whole - into);
                    }

                    _fpsBodyStanding = null;
                    startedActionClip = true;
                    continue;
                }

                if (phase.Phase is "windup" or "commit" or "effect")
                {
                    string clip = _partyLeader.HasAnimation($"{local}.{phase.Phase}") ? $"{local}.{phase.Phase}"
                        : _partyLeader.HasAnimation("fps_attack") ? "fps_attack"
                        : _partyLeader.HasAnimation("attack") ? "attack"
                        : phase.Phase;
                    float dur = MathF.Max(0.08f, phase.DurationMs / 1000f);
                    PlayFpsClipTimed(_partyLeader, clip, dur, 0f);
                    _fpsBodyAction = null;
                    _fpsBodyActionRemaining = dur;
                    _fpsBodyStanding = null;
                    startedActionClip = true;
                }
            }
            else if ((fact is ActionDoneFact done && done.Area == state.Area.QualifiedId && done.Body == partyBodyId && string.Equals(done.Actor, leader.Id, StringComparison.Ordinal))
                || (fact is ActionInterruptedFact interrupted && interrupted.Area == state.Area.QualifiedId && interrupted.Body == partyBodyId && string.Equals(interrupted.Actor, leader.Id, StringComparison.Ordinal)))
            {
                _fpsBodyActionRemaining = 0f;
                _fpsBodyAction = null;
                string idleClip = _partyLeader.HasAnimation("fps_idle") ? "fps_idle" : "idle";
                PlayFpsClip(_partyLeader, idleClip, loop: true);
                _fpsBodyStanding = "idle";
            }
        }

        if (!startedActionClip)
        {
            RunningAction? activeRunning = ActiveLeaderRunningAction(state, partyBodyId, leader.Id);
            if (_fpsBodyAction is null && activeRunning is not null)
            {
                string local = activeRunning.Action[(activeRunning.Action.IndexOf(':') + 1)..];
                string own = $"fps_{local}";
                if (_partyLeader.HasAnimation(own))
                {
                    long actionStartMs = activeRunning.PhaseStartMs - activeRunning.Durations.Take(activeRunning.Phase).Sum();
                    long actionMs = activeRunning.Durations.Sum();
                    float into = MathF.Max(0f, (state.Clock.ElapsedMs - actionStartMs) / 1000f);
                    float whole = MathF.Max(0.08f, actionMs / 1000f);
                    PlayFpsClipTimed(_partyLeader, own, whole, into);
                    _fpsBodyAction = (own, actionStartMs);
                    _fpsBodyActionRemaining = MathF.Max(0.08f, whole - into);
                    _fpsBodyStanding = null;
                    startedActionClip = true;
                }
            }
        }

        if (!startedActionClip)
        {
            // Keep an in-progress timed action clip playing across look-only republishes until its phase/action ends (#12001).
            bool actionActive = _fpsBodyActionRemaining > 0f || ActiveLeaderRunningAction(state, partyBodyId, leader.Id) is not null;
            if (!actionActive)
            {
                if (moved)
                {
                    _fpsBodyWalkHold = 0.22f;
                    if (_fpsBodyStanding != "walk")
                    {
                        string walkClip = _partyLeader.HasAnimation("fps_walk") ? "fps_walk"
                            : _partyLeader.HasAnimation("walk") ? "walk"
                            : "idle";
                        PlayFpsClip(_partyLeader, walkClip, loop: true);
                        _fpsBodyStanding = "walk";
                    }
                }
                else if (_fpsBodyStanding is null && _fpsBodyWalkHold <= 0f)
                {
                    string idleClip = _partyLeader.HasAnimation("fps_idle") ? "fps_idle" : "idle";
                    PlayFpsClip(_partyLeader, idleClip, loop: true);
                    _fpsBodyStanding = "idle";
                }
            }
        }

        _partyLeaderAttachments.Sync(rules, set, dress.MountedAttachments);
        // When the leader has an active ragdoll or pending severed part, keep the rig in world space (RenderLayer.Scene)
        // so Dynamics seeds physics bodies at the player's actual world position rather than camera-local origin (#12001).
        bool leaderHasRagdoll = state.Features.FigureRagdolls.ContainsKey(memberKey);
        bool leaderHasPendingSever = state.Features.FigureSeveredParts.TryGetValue(memberKey, out List<SeveredFigurePart>? sevList)
            && sevList.Count > 0
            && _ragdolls.HasUnappliedSeveredParts(memberKey, sevList.Select(s => s.Sequence));
        _fpsBodyInWorldSpace = leaderHasRagdoll || leaderHasPendingSever;

        (Vector3 liveEye, double liveYaw, double livePitch) = CurrentFirstPersonCamera();
        _partyLeader.Place(_fpsBodyInWorldSpace
            ? ComputeFpsBodyPose(liveEye, liveYaw, livePitch, eyeHeight, fpsOffset)
            : ComputeFpsViewmodelPose(eyeHeight, fpsOffset));
        _lastFpsCameraEye = liveEye;
        _lastFpsCameraYaw = liveYaw;
        _lastFpsCameraPitch = livePitch;
        _hasLastFpsCamera = true;
        return true;
    }

    private void PlayFpsClip(IFigure leader, string clip, bool loop)
    {
        if (_fpsHitStopRemaining > 0f)
        {
            _pendingFpsClip = (clip, loop, null, 0f);
            return;
        }

        leader.Play(clip, loop: loop);
    }

    private void PlayFpsClipTimed(IFigure leader, string clip, float duration, float elapsed)
    {
        if (_fpsHitStopRemaining > 0f)
        {
            _pendingFpsClip = (clip, false, duration, elapsed);
            return;
        }

        leader.PlayTimed(clip, duration, elapsed);
    }

    private void FlushPendingFpsClip(IFigure leader)
    {
        if (_pendingFpsClip is not { } pending)
        {
            return;
        }

        _pendingFpsClip = null;
        if (pending.TimedDuration is float dur)
        {
            leader.PlayTimed(pending.Clip, dur, pending.TimedElapsed);
        }
        else
        {
            leader.Play(pending.Clip, loop: pending.Loop);
        }
    }

    private void EmitFpsBody(IFigure fpsLeaderFig, List<AppearanceFact> facts, List<MeshJointAttachment> jointAttachments)
    {
        if (_fpsBodyInWorldSpace)
        {
            SceneFacts worldScene = new(facts, jointAttachments, RenderLayer.Scene);
            fpsLeaderFig.Emit(true, worldScene);
            _partyLeaderAttachments.EmitFacts(fpsLeaderFig, true, true, worldScene);
        }
        else
        {
            SceneFacts viewmodelScene = new(facts, jointAttachments, RenderLayer.Viewmodel);
            fpsLeaderFig.Emit(true, viewmodelScene);
            _partyLeaderAttachments.EmitFacts(fpsLeaderFig, true, true, viewmodelScene, CurrentFirstPersonCameraTransform());
        }
    }

    private static RunningAction? ActiveLeaderRunningAction(CampaignState state, string? partyBodyId, string leaderId)
    {
        if (partyBodyId is null)
        {
            return null;
        }

        TacticsState tactics = TacticsDomain.StateOf(state.Domains);
        if (!tactics.Areas.TryGetValue(state.Area.QualifiedId, out SortedDictionary<string, TacticalBody>? bodies)
            || !bodies.TryGetValue(partyBodyId, out TacticalBody? partyBody))
        {
            return null;
        }

        return partyBody.Actors.TryGetValue(leaderId, out ActorState? leaderActor)
            ? leaderActor.Action
            : null;
    }

    /// <summary>
    /// Names what stands between a sound and the ear, or nothing, where sounds are only quieter farther off. The ear is the
    /// camera's, so an area seen from above is not heard through its own ceilings.
    /// </summary>
    private void HearThrough(SpatialSession? walls)
    {
        if (walls == HeardThrough)
        {
            return;
        }

        HeardThrough = walls;
        if (walls is null)
        {
            _engine.Audio.ClearAcousticSpace();
        }
        else
        {
            _engine.Audio.SetAcousticSpace(walls);
        }
    }

    private void SyncRagdollCollision(CampaignRunner? runner, bool warmOnNewSession)
    {
        SpatialSession? collisionSession = _areaRenderer?.CollisionSession;
        if (collisionSession is null && runner is not null && runner.ActiveCollisionSession(runner.State.Area) is ISpatialSession activeSpatial)
        {
            collisionSession = RustyTales.Presentation.Spatial.EngineSpatialBackend.NativeSessionOf(activeSpatial);
        }

        ulong rendererRev = _areaRenderer?.CollisionRevision ?? 0;
        (int rebuilds, int doors, long place, int voxels) = runner is not null
            ? runner.SpatialCollisionRevision
            : (0, 0, 0L, 0);
        var key = (collisionSession, rendererRev, rebuilds, doors, place, voxels);
        if (!ReferenceEquals(collisionSession, _ragdollCollisionKey.Session))
        {
            _ragdollCollisionKey = key;
            if (warmOnNewSession && collisionSession is not null)
            {
                _ragdolls.WarmCollision(collisionSession);
            }
            else
            {
                _ragdolls.BindCollision(collisionSession);
            }

            return;
        }

        if (key != _ragdollCollisionKey)
        {
            _ragdollCollisionKey = key;
            _ragdolls.MarkCollisionDirty();
        }
    }

    private void SyncAreaRagdolls(CampaignRunner runner, bool leaderWasEvaluatedInWorld)
    {
        SyncRagdollCollision(runner, warmOnNewSession: true);
        _tactical.SyncRagdolls(runner, runner.State.Area.QualifiedId);

        if (_partyLeader is not null && _partyLeaderPhysicsKey is string leaderKey && _partyLeader.AnimationInstance is not null)
        {
            FeatureState features = runner.State.Features;
            bool wantsRagdoll = features.FigureRagdolls.ContainsKey(leaderKey);
            bool wantsSever = features.FigureSeveredParts.TryGetValue(leaderKey, out List<SeveredFigurePart>? sev)
                && sev.Count > 0
                && _ragdolls.HasUnappliedSeveredParts(leaderKey, sev.Select(s => s.Sequence));
            if (_showingFpsBody && (wantsRagdoll || wantsSever) && !leaderWasEvaluatedInWorld)
            {
                // The leader just switched from RenderLayer.Viewmodel to RenderLayer.Scene this call; wait one Engine
                // pose evaluation so Dynamics seeds ragdoll/severed bones from world coordinates, not camera-local origin (#12001).
                _pendingLeaderPhysicsRunner = runner;
                return;
            }

            _pendingLeaderPhysicsRunner = null;
            SyncLeaderRagdollPhysics(runner);
        }
    }

    private void SyncLeaderRagdollPhysics(CampaignRunner runner)
    {
        if (_partyLeader is null || _partyLeaderPhysicsKey is not string leaderKey || _partyLeader.AnimationInstance is null)
        {
            return;
        }

        FeatureState features = runner.State.Features;
        RagdollDesiredSpec? leaderDesired = features.FigureRagdolls.TryGetValue(leaderKey, out FigureRagdollState? leaderState)
            ? TacticalFigures.BuildRagdollSpec(leaderState, TacticalFigures.ReadAuthoredRagdoll(_partyLeaderSheet))
            : null;
        _ragdolls.SyncRagdoll(leaderKey, _partyLeader, leaderDesired);
        if (features.FigureSeveredParts.TryGetValue(leaderKey, out List<SeveredFigurePart>? severed) && severed.Count > 0)
        {
            _ragdolls.SyncSeveredParts(leaderKey, _partyLeader, TacticalFigures.BuildSeveredSpecs(severed));
        }
    }

    private void RetirePartyLeader()
    {
        if (_partyLeaderPhysicsKey is string physKey)
        {
            _ragdolls.RemoveFigure(physKey);
        }

        _partyLeaderAttachments.Clear();
        _partyLeader?.Retire(_retired);
        _partyLeader = null;
        _partyLeaderSheet = null;
        _partyLeaderKey = null;
        _partyLeaderPhysicsKey = null;
        _showingFpsBody = false;
        _fpsBodyInWorldSpace = false;
        _partyLeaderPublishedInWorld = false;
        _pendingLeaderPhysicsRunner = null;
        _fpsBodyStanding = null;
        _hasLastFpsBodyPos = false;
        _fpsBodyWalkHold = 0f;
        _fpsBodyActionRemaining = 0f;
        _fpsBodyAction = null;
        _fpsHitStopRemaining = 0f;
        _fpsHitStopJustStarted = false;
        _pendingFpsClip = null;
        _hasLastFpsCamera = false;
    }

    /// <summary>Where the area camera's glide has it at world time <paramref name="time"/>: its eye (or overhead focus), yaw, and pitch in degrees.</summary>
    private (Vector3 Eye, double Yaw, double Pitch) CameraAt(double time)
    {
        if (_glide is not CameraGlide glide)
        {
            return (Vector3.Zero, 0, 0);
        }

        float t = glide.Seconds > 0 ? (float)Math.Clamp((time - glide.Start) / glide.Seconds, 0, 1) : 1f;
        float eased = glide.Linear ? t : EaseOutCubic(t);
        Vector3 eye = Vector3.Lerp(glide.From, glide.To, eased);

        // Over a smooth ground the eye walks on it, rather than cutting through a rise between two cells.
        eye = _eyeOverGround is float above ? eye with { Y = GroundUnder(eye.X, eye.Z) + above } : eye;
        return (eye, glide.FromYaw + ((glide.ToYaw - glide.FromYaw) * eased), glide.FromPitch + ((glide.ToPitch - glide.FromPitch) * eased));
    }

    /// <summary>
    /// The area camera's glide from one pose to the next, on world time: an eased one for a
    /// turn-based step, a linear one over a timed move (<paramref name="Key"/> names the move).
    /// </summary>
    private readonly record struct CameraGlide(Vector3 From, Vector3 To, double FromYaw, double ToYaw, double FromPitch, double ToPitch, double Start, double Seconds, bool Linear, string? Key);

    private static float EaseOutCubic(float t)
    {
        float clamped = Math.Clamp(t, 0f, 1f);
        float inv = 1f - clamped;
        return 1f - (inv * inv * inv);
    }

    private static double ShortestAngleDelta(double fromDegrees, double toDegrees)
    {
        double delta = (toDegrees - fromDegrees) % 360.0;
        if (delta > 180.0)
        {
            delta -= 360.0;
        }
        else if (delta <= -180.0)
        {
            delta += 360.0;
        }

        return delta;
    }

    /// <summary>Renders the live exploration area scene — either for play, live first-person backdrop (#13300), or in-place combat (#13375).</summary>
    private void ShowLiveArea(
        GameSession session,
        CampaignRunner runner,
        RuleSet rules,
        CampaignState state,
        List<PlayFact> news,
        List<AppearanceFact> facts,
        List<MeshJointAttachment> jointAttachments,
        bool forCombatBackdrop,
        out bool paperdoll,
        bool keepOverheadCamera = false,
        IReadOnlySet<string>? excludedActorIds = null)
    {
        paperdoll = false;
        _showingArea = true;
        bool dark = runner.Grid.IsDarkAtParty();
        AreaLighting lighting = runner.Lighting.EvaluateLighting(state.Area);
        AreaSky sky = runner.Lighting.EvaluateSky(state.Area);
        // A script's set_atmosphere eases in over its transition when it changes the area the party is in;
        // entering an area or loading a save shows its atmosphere at once.
        double atmosphereTransition = 0;
        ulong cueRevision = state.Features.PresentationRevision;
        if (cueRevision != _cueRevision
            && _cueArea == state.Area.QualifiedId
            && state.Features.AtmosphereOverrides.TryGetValue(state.Area.QualifiedId, out AtmosphereOverride? atmosphereOverride))
        {
            atmosphereTransition = atmosphereOverride.Transition;
        }

        _cueRevision = cueRevision;
        _cueArea = state.Area.QualifiedId;
        WorldCameraSpec cameraSpec = WorldCameraDomain.ResolveFor(runner);
        bool isOverhead = (!forCombatBackdrop || keepOverheadCamera) && cameraSpec.IsOrthographic;
        bool isClassicOverhead = (!forCombatBackdrop || keepOverheadCamera) && cameraSpec.IsClassicOverhead;
        bool isTilemap = AreaPresentation.EffectiveTilemap(rules, state, state.Area) is not null;
        AreaViewMode areaViewMode = !isOverhead
            ? AreaViewMode.FirstPerson
            : (isClassicOverhead ? AreaViewMode.Overhead : AreaViewMode.Isometric);
        _showingOverhead = isOverhead;
        _isClassicOverhead = isClassicOverhead;
        _worldCameraSpec = cameraSpec;
        _activeSafeAreaBottom = cameraSpec.SafeAreaBottom
            ?? (session.ActiveSkin is var (_, activeSkin)
                && string.Equals(SkinLayout.ResolvePreset(activeSkin), "widescreen_bar", StringComparison.Ordinal)
                    ? WorldCameraPresets.DefaultWidescreenBarSafeAreaBottom
                    : 0.0);
        _activeNearClip = cameraSpec.NearClip;
        _activeFarClip = cameraSpec.FarClip;
        IReadOnlyList<AreaLight> stationaryLights = CollectStationaryLights(session.Set!, runner, state.Area);
        _lights.ShowArea(rules, session.Set!, state.Area, dark, isClassicOverhead, lighting, sky, stationaryLights, atmosphereTransition);
        // Seed the shared eye position before opening a new area so retained terrain streamers focus on the party cell on frame 0.
        if (_cameraAreaId != state.Area.QualifiedId)
        {
            if (ContinuousWorldDomain.ActivePose(state) is WorldPose initPose)
            {
                float eh = (float)ContinuousAreaConfig.Read(state.Area).EyeHeight;
                _sceneEye.Position = new Vector3((float)initPose.Point.X, (float)(initPose.Point.Z + eh), (float)initPose.Point.Y);
            }
            else
            {
                _sceneEye.Position = new Vector3(state.X + 0.5f, (float)runner.Grid.GroundAt(state.Area, state.X, state.Y), state.Y + 0.5f);
            }
        }

        if (_groundArea != (runner, state.Area))
        {
            _sounds.Leave();
        }

        SceneFacts scene = new(facts, jointAttachments);
        ResolvedView2D? view2d = !isOverhead && !forCombatBackdrop ? AreaView2D.ResolveForParty(runner) : null;
        _activeView2D = view2d;
        bool useView2D = view2d is not null && !paperdoll;
        _renderingView2D = useView2D;

        AreaScene areaScene = GameAreaScene.Create(rules, session.Set!, runner, state.Area, areaViewMode, dark, lighting);
        AreaLayout layout;
        if (useView2D)
        {
            // Suppress 3D area mesh and world props while the 2D view provider supplies the main view;
            // leaving the renderer ensures exiting the area or clearing view_2d restores 3D cleanly.
            _areaRenderer?.Leave();
            _areaRenderer = null;
            RetireAreaFigures();
            _cubeStructures.Clear();
            _prefabs.Clear();
            _fx.Clear();
            _tactical.Clear();
            _formationView.Clear();
            _groundArea = (runner, state.Area);
            AreaMap view2dMap = runner.Grid.PlayerMap(state.Area);
            layout = AreaLayout.Grid(view2dMap.Width, view2dMap.Height);
            _layout = layout;
        }
        else
        {
            layout = ShowArea(areaScene, scene);
            _overheadLayout = isOverhead ? layout : null;
            ShowProps(rules, session.Set!, runner, state.Area, scene, dark, lighting, isOverhead);
            ShowAttachedBoardIndicators(runner, state.Area, facts, dark, isOverhead, lighting);
            (float focusX, float focusY) = ContinuousWorldDomain.ActivePose(state) is WorldPose focusPose
                ? ((float)focusPose.Point.X, (float)focusPose.Point.Y)
                : (state.X + 0.5f, state.Y + 0.5f);
            _cubeStructures.Sync(rules, session.Set!, runner, state.Area, dark, (focusX, focusY));
            _prefabs.Sync(rules, session.Set!, runner, state.Area, dark, lighting, isClassicOverhead, facts, isClassicOverhead && isTilemap ? null : Floor, (focusX, focusY), isClassicOverhead && isTilemap ? null : GroundUnder);
            ShowPlates(runner, state.Area, facts, dark, isClassicOverhead, lighting);
            ShowFloorItems(rules, session.Set!, runner, state.Area, facts, dark, isClassicOverhead, isOverhead, lighting);
            ShowInteractables(rules, session.Set!, runner, state.Area, scene, dark, isOverhead);
            ShowActors(rules, session.Set!, runner, state, scene, dark, lighting, focusX, focusY, excludedActorIds);
        }

        WorldPose? continuousPose = ContinuousWorldDomain.ActivePose(state);
        _activeFieldOfView = session.FieldOfViewOverride is double fovOverride
            ? Math.Clamp(fovOverride, 30.0, 130.0)
            : ContinuousAreaConfig.ResolveFov(state.Area, state.Campaign);

        if (forCombatBackdrop)
        {
            _tactical.Clear();
            _formationView.Clear();
            _showingFpsBody = false;
            RetirePartyLeader();
            StopPicture();
            _vignette.Stop();
            _vignetteFrom = 0;
            _vignetteCount = 0;
            SyncActiveVignette(session);
            if (isOverhead)
            {
                _eyeOverGround = null;
                Vector3 partySpot = continuousPose is WorldPose isoContPose
                    ? new Vector3((float)isoContPose.Point.X, (float)isoContPose.Point.Z, (float)isoContPose.Point.Y)
                    : new Vector3(state.X + 0.5f, isClassicOverhead ? 0f : Floor(state.X, state.Y), state.Y + 0.5f);
                Vector3 focus;
                if (cameraSpec.ActiveRoom is { } activeRoom && cameraSpec.TargetOverride is null)
                {
                    float rx = (activeRoom.X + (activeRoom.Width * 0.5f)) * layout.CellSize;
                    float rz = (activeRoom.Y + (activeRoom.Height * 0.5f)) * layout.CellSize;
                    focus = new Vector3(rx, isClassicOverhead ? 0f : GroundUnder(rx, rz), rz);
                }
                else
                {
                    focus = partySpot;
                }

                SetOverheadCamera(state.Area.QualifiedId, focus, partySpot, state.Facing, null, cameraSpec);
            }
            else if (continuousPose is WorldPose cPoseCombat)
            {
                _eyeOverGround = null;
                float eyeHeight = (float)ContinuousAreaConfig.Read(state.Area).EyeHeight;
                Vector3 continuousEye = new((float)cPoseCombat.Point.X, (float)(cPoseCombat.Point.Z + eyeHeight), (float)cPoseCombat.Point.Y);
                SetContinuousCamera(state.Area.QualifiedId, continuousEye, cPoseCombat.Yaw, cPoseCombat.Pitch, trackSeconds: 0.0);
            }
            else
            {
                bool remoteInArea = state.Features.RemoteView is RemoteViewState remoteEye
                    && string.Equals(remoteEye.AreaId, state.Area.QualifiedId, StringComparison.Ordinal);
                int partyX = remoteInArea ? state.Features.RemoteView!.X : state.X;
                int partyY = remoteInArea ? state.Features.RemoteView!.Y : state.Y;
                Facing partyFacing = remoteInArea ? state.Features.RemoteView!.Facing : state.Facing;
                _eyeOverGround = layout.SmoothGround ? layout.EyeHeight : null;
                Vector3 eye = new(partyX + 0.5f, Floor(partyX, partyY) + layout.EyeHeight, partyY + 0.5f);
                double yaw = (int)partyFacing * 90.0;
                _lastCameraPreset = WorldCameraPresets.FirstPerson;
                _cameraAreaId = state.Area.QualifiedId;
                _glide = new CameraGlide(eye, eye, yaw, yaw, 0, 0, _worldSeconds, 0, false, null);
            }

            _fx.Show(rules, session.Set!, runner, state.Area, AreaBuildKey.AreaIdentity(session.Set!, runner, state.Area), _art.TextureFor, dark, lighting, facts, _showingOverhead ? null : Floor, suppressFog: _showingOverhead, sky: sky, transition: atmosphereTransition);
            _tacticalFrom = (facts.Count, jointAttachments.Count);
            return;
        }

        foreach (StrikeFact strike in news.OfType<StrikeFact>().Where(strike => strike.Area == state.Area.QualifiedId))
        {
            _sounds.Play(rules, session.Set!, state.Area, strike);
        }

        foreach (ScriptCameraCueFact cue in news.OfType<ScriptCameraCueFact>())
        {
            ShakeCamera((float)cue.Strength, (float)cue.DurationSec);
        }

        // In continuous first-person areas, set up the live camera and FPS rigged body BEFORE TacticalFigures.Show
        // so timed player action phase FX resolve authored sockets (e.g. hand_r) on the current pitched rig (#12001).
        Vector3 tacticalEye;
        Vector3 tacticalLook;
        Func<string?, Vector3>? partySocketAnchor = null;
        if (!isOverhead && continuousPose is WorldPose cPosePre)
        {
            _eyeOverGround = null;
            float eyeHeight = (float)ContinuousAreaConfig.Read(state.Area).EyeHeight;
            Vector3 continuousEye = new((float)cPosePre.Point.X, (float)(cPosePre.Point.Z + eyeHeight), (float)cPosePre.Point.Y);
            double glideSeconds = string.Equals(session.EffectiveMovementMode, "step", StringComparison.OrdinalIgnoreCase)
                ? 0.16
                : 0.0;
            SetContinuousCamera(state.Area.QualifiedId, continuousEye, cPosePre.Yaw, cPosePre.Pitch, glideSeconds);
            if (ContinuousAreaConfig.UseRiggedFpsViewmodel(state.Area, state.Campaign)
                && ShowFpsBody(rules, session.Set!, runner, state, news, cPosePre, eyeHeight))
            {
                _showingFpsBody = true;
                _formationView.Clear();
            }
            else
            {
                _showingFpsBody = false;
                RetirePartyLeader();
                (Vector3 fpEye, double fpYaw, _) = CameraAt(_worldSeconds);
                _formationView.Sync(GameAreaScene.Create(rules, session.Set!, runner, state.Area, AreaViewMode.FirstPerson, dark, lighting), news, eyeHeight, fpEye, fpYaw, Gliding);
            }

            (Vector3 liveEye, double liveYaw, double livePitch) = CurrentFirstPersonCamera();
            Quaternion camRot = CameraRotation(liveYaw, livePitch);
            tacticalEye = liveEye;
            tacticalLook = Vector3.Transform(-Vector3.UnitZ, camRot);
            if (_showingFpsBody && _partyLeader is IFigure fpsFig)
            {
                Transform camWorld = new(liveEye, camRot, Vector3.One);
                partySocketAnchor = _fpsBodyInWorldSpace
                    ? socket => fpsFig.Anchor(socket)
                    : socket => ResolveViewmodelSocketInWorld(fpsFig, socket, camWorld);
            }
        }
        else
        {
            float facingRadians = (int)state.Facing * MathF.PI / 2f;
            tacticalLook = new Vector3(MathF.Sin(facingRadians), 0f, -MathF.Cos(facingRadians));
            tacticalEye = new Vector3(state.X + 0.5f, Floor(state.X, state.Y) + layout.EyeHeight, state.Y + 0.5f);
        }

        // The party's own timed move (a real-time area's step, turn or push) carries the camera over its length.
        _tactical.Show(areaScene, news, GroundUnder, tacticalEye, tacticalLook, partySocketAnchor);
        if (_tactical.ConsumeCameraImpulse(out float rtShake, out float rtKick))
        {
            TriggerRealtimeCameraImpulse(rtShake, rtKick);
        }

        if (_tactical.ConsumeHitStop(out float rtHitStop) && _showingFpsBody && _partyLeader is not null)
        {
            _fpsHitStopRemaining = MathF.Max(_fpsHitStopRemaining, rtHitStop);
            _fpsHitStopJustStarted = true;
            _partyLeader.SetPaused(true);
        }

        TacticalFigures.PartyMove? party = _tactical.Party;
        bool remoteInAreaPlay = state.Features.RemoteView is RemoteViewState remoteEyePlay
            && string.Equals(remoteEyePlay.AreaId, state.Area.QualifiedId, StringComparison.Ordinal);
        int partyXPlay = remoteInAreaPlay ? state.Features.RemoteView!.X : (party?.X ?? state.X);
        int partyYPlay = remoteInAreaPlay ? state.Features.RemoteView!.Y : (party?.Y ?? state.Y);
        Facing partyFacingPlay = remoteInAreaPlay ? state.Features.RemoteView!.Facing : (party?.Facing ?? state.Facing);
        if (isOverhead)
        {
            _eyeOverGround = null;
            Vector3 partySpot = continuousPose is WorldPose isoContPose
                ? new Vector3((float)isoContPose.Point.X, (float)isoContPose.Point.Z, (float)isoContPose.Point.Y)
                : new Vector3(partyXPlay + 0.5f, isClassicOverhead ? 0f : Floor(partyXPlay, partyYPlay), partyYPlay + 0.5f);
            Vector3 focus;
            if (cameraSpec.ActiveRoom is { } activeRoom && cameraSpec.TargetOverride is null)
            {
                float rx = (activeRoom.X + (activeRoom.Width * 0.5f)) * layout.CellSize;
                float rz = (activeRoom.Y + (activeRoom.Height * 0.5f)) * layout.CellSize;
                focus = new Vector3(rx, isClassicOverhead ? 0f : GroundUnder(rx, rz), rz);
            }
            else
            {
                focus = partySpot;
            }

            SetOverheadCamera(state.Area.QualifiedId, focus, partySpot, partyFacingPlay, party, cameraSpec);
            _showingFpsBody = false;
            ShowPartyLeader(rules, session.Set!, runner, state, facts, jointAttachments);
        }
        else if (continuousPose is null)
        {
            _showingFpsBody = false;
            RetirePartyLeader();
            _eyeOverGround = layout.SmoothGround ? layout.EyeHeight : null;
            SetFirstPersonCamera(state.Area.QualifiedId, new Vector3(partyXPlay + 0.5f, Floor(partyXPlay, partyYPlay) + layout.EyeHeight, partyYPlay + 0.5f), (int)partyFacingPlay * 90, party);
            if (!useView2D)
            {
                (Vector3 fpEye, double fpYaw, _) = CameraAt(_worldSeconds);
                _formationView.Sync(areaScene, news, layout.EyeHeight, fpEye, fpYaw, Gliding);
            }
        }

        if (isOverhead || useView2D)
        {
            _formationView.Clear();
        }

        // The inventory shows a 3D paperdoll only when the member has a figure; for 2D-portrait
        // characters, keep the world camera active so the live 3D scene stays visible behind compact
        // inventory drawers and accepts item drag-and-drop.
        if (session.InventoryMember is int member)
        {
            Character character = state.Party[member];
            CombatLook? look = CharacterFigure.Dress(rules, character) is FigureDress dress
                ? new CombatLook(rules, session.Set!, dress.Sheet, dress.Params, dress.MountedAttachments, dress.Colors)
                : null;
            if (look is not null)
            {
                paperdoll = true;
                _paperdoll.Show(look, facts, jointAttachments);
            }
        }

        if (!paperdoll && !useView2D)
        {
            _fx.Show(rules, session.Set!, runner, state.Area, AreaBuildKey.AreaIdentity(session.Set!, runner, state.Area), _art.TextureFor, dark, lighting, facts, _showingOverhead ? null : Floor, suppressFog: _showingOverhead, sky: sky, transition: atmosphereTransition);
        }
        else
        {
            _fx.Clear();
        }

        // An event's picture covers the view until the party moves; otherwise the cell's backdrop or area view_2d shows.
        Definition? shown = paperdoll ? null : state.Picture ?? Backdrop(rules, state) ?? view2d?.Asset;
        int? shownFrame = paperdoll || state.Picture is not null || Backdrop(rules, state) is not null
            ? null
            : view2d?.FrameIndex;
        if (shown is not null && shown.Type == DefinitionTypes.Vignette)
        {
            StopPicture();
            _vignetteFrom = facts.Count;
            _vignette.Show(rules, session.Set!, shown, _art.TextureFor, facts);
            _vignetteCount = facts.Count - _vignetteFrom;
            _vignette.ConsumeAppearancesChanged();
            SyncActiveVignette(session);
        }
        else
        {
            _vignette.Stop();
            _vignetteFrom = 0;
            _vignetteCount = 0;
            SyncActiveVignette(session);
            if (shown is not null && _art.PictureOf(rules, session.Set!, shown) is PictureArt picture)
            {
                if (shown != _shownPicture || shownFrame != _shownPictureFrame)
                {
                    StopPicture();
                    _shownPicture = shown;
                    _shownPictureFrame = shownFrame;
                    _picturePlayback = shownFrame is int explicitFrame
                        ? picture.ShowFrame(explicitFrame)
                        : picture.PlaySheet();
                }

                facts.Add(new AppearanceFact(_backdropObject, false, 0, Placed, picture.Sprite, true, RenderLayer.Ui));
            }
            else
            {
                StopPicture();
            }
        }

        // Last, so an FX ending, first-person formation glide, or camera-driven FPS rig update between publishes can emit them again alone.
        _tacticalFrom = (facts.Count, jointAttachments.Count);
        if (!paperdoll && !useView2D)
        {
            _tactical.Emit(scene);
            _formationView.Emit(scene);
            if (_showingFpsBody && _partyLeader is IFigure fpsLeaderFig)
            {
                EmitFpsBody(fpsLeaderFig, facts, jointAttachments);
            }
        }
    }

    /// <summary>Builds the live world &amp; camera frame for Ultima VI-style in-place combat (#13375).</summary>
    private CombatInPlaceFrame ComputeCombatInPlaceFrame(
        RustyTales.Core.Grids.ProjectedBattlefield projected,
        WorldCameraSpec cameraSpec)
    {
        bool isOrtho = _showingOverhead && _lastPublishedOrthoHeight > 0;
        Vector3 camPos = _lastPublishedCamera is CameraDescriptor publishedCam ? publishedCam.Pose.Position : _sceneEye.Position;
        double camYaw = isOrtho ? cameraSpec.Yaw : (_lastPublishedCamera is CameraDescriptor camY ? camY.Pose.YawDegrees : cameraSpec.Yaw);
        double camPitch = isOrtho ? cameraSpec.Pitch : (_lastPublishedCamera is CameraDescriptor camP ? camP.Pose.PitchDegrees : cameraSpec.Pitch);
        return new CombatInPlaceFrame(
            projected.WorldOriginX,
            projected.WorldOriginY,
            projected.CellSize,
            (wx, wz) => RustyTales.Core.Grids.AreaCombatProjector.SampleWalkableFloor(projected, wx, wz, GroundUnder),
            IsOrthographic: isOrtho,
            CameraTarget: _lastPublishedTarget,
            CameraPosition: camPos,
            CameraYawDegrees: camYaw,
            CameraPitchDegrees: camPitch,
            CameraFovDegrees: _activeFieldOfView,
            OrthoHeight: _lastPublishedOrthoHeight,
            GroundAtFloor: (wx, wz, floor) => RustyTales.Core.Grids.AreaCombatProjector.SampleWalkableFloor(projected, wx, wz, GroundUnder, floor));
    }

    /// <summary>Computes camera-anchored enemy lineup framing over the live first-person area scene with wall clearance clamping (#13300).</summary>
    private CombatAreaBackdrop ComputeCombatAreaBackdrop(CampaignRunner runner, CampaignState state, AreaLayout layout)
    {
        (Vector3 camEye, double camYaw, double camPitch) = _glide is CameraGlide g
            ? (g.To, g.ToYaw, g.ToPitch)
            : CurrentFirstPersonCamera();
        float yawRad = (float)(camYaw * Math.PI / 180.0);
        Vector3 forwardXZ = new(MathF.Sin(yawRad), 0f, -MathF.Cos(yawRad));
        Vector3 rightXZ = new(MathF.Cos(yawRad), 0f, MathF.Sin(yawRad));

        float groundY = ContinuousWorldDomain.ActivePose(state) is WorldPose cp
            ? (float)cp.Point.Z
            : Floor(state.X, state.Y);
        float eyeHeight = MathF.Max(0.25f, camEye.Y - groundY);
        double aspect = ReadViewportAspect();
        double fovDeg = _activeFieldOfView;
        double tanY = Math.Tan(fovDeg * Math.PI / 360.0);
        double tanX = tanY * Math.Max(0.4, aspect);

        float nominalFront = (float)Math.Max(0.85, Math.Max(1.5 / (0.88 * tanX), 0.54 / (0.86 * tanY)));
        if (eyeHeight > 0.75f)
        {
            nominalFront = MathF.Max(nominalFront, (float)(eyeHeight / (0.82 * tanY)));
        }

        float probeRange = nominalFront + 1.2f;
        float forwardClearance = probeRange;
        float lateralHalfWidth = 0f;

        // 1. Grid map edge clearance (covers wall_set and voxel grid dungeons).
        if (state.Area.Json.TryGetProperty("map", out _))
        {
            AreaMap map = runner.Grid.Map(state.Area);
            float cellSize = layout.CellSize > 0f ? layout.CellSize : 1f;
            Facing facing = ContinuousAreaConfig.NearestFacing(camYaw);
            Facing leftDir = (Facing)(((int)facing + 3) & 3);
            Facing rightDir = (Facing)(((int)facing + 1) & 3);
            int cx = state.X;
            int cy = state.Y;
            int openAhead = 0;
            for (int step = 0; step < 4; step++)
            {
                if (AreaMap.EffectiveEdge(map.EdgeOf(cx, cy, facing), facing) != Edge.Open)
                {
                    break;
                }

                (int dx, int dy) = facing switch
                {
                    Facing.North => (0, -1),
                    Facing.East => (1, 0),
                    Facing.South => (0, 1),
                    _ => (-1, 0),
                };
                int nx = cx + dx;
                int ny = cy + dy;
                if (!map.Contains(nx, ny))
                {
                    break;
                }

                openAhead++;
                cx = nx;
                cy = ny;
            }

            forwardClearance = MathF.Min(forwardClearance, (openAhead + 0.5f) * cellSize);

            int sampleX = state.X;
            int sampleY = state.Y;
            if (openAhead > 0)
            {
                (int dx, int dy) = facing switch
                {
                    Facing.North => (0, -1),
                    Facing.East => (1, 0),
                    Facing.South => (0, 1),
                    _ => (-1, 0),
                };
                sampleX += dx;
                sampleY += dy;
            }

            bool leftBlocked = AreaMap.EffectiveEdge(map.EdgeOf(sampleX, sampleY, leftDir), leftDir) != Edge.Open;
            bool rightBlocked = AreaMap.EffectiveEdge(map.EdgeOf(sampleX, sampleY, rightDir), rightDir) != Edge.Open;
            if (leftBlocked || rightBlocked)
            {
                lateralHalfWidth = MathF.Max(0.24f, (0.5f * cellSize) - 0.12f);
            }
        }

        // 2. Engine / spatial raycast clearance (covers voxel wall thickness, place_mesh, and continuous worlds).
        float? CastWallDistance(Vector3 origin, Vector3 dir, float maxDist)
        {
            Vector3 end = origin + (dir * maxDist);
            if (_areaRenderer?.CollisionSession is SpatialSession engineSpatial)
            {
                SpatialHit hit = _engine.Spatial.CastSegment(new SpatialSegmentCastRequest(
                    engineSpatial,
                    origin,
                    end,
                    new SpatialQueryFilter(0, 0),
                    ReadOnlyMemory<SpatialEntityCollider>.Empty,
                    ReadOnlyMemory<ulong>.Empty,
                    ReadOnlyMemory<SpatialEntityCollider>.Empty));
                if (hit.Present)
                {
                    return Vector3.Distance(origin, hit.Point);
                }
            }

            if (runner.ActiveCollisionSession(state.Area) is ISpatialSession spatial)
            {
                SpatialSegmentHit hit = spatial.CastSegment(
                    new SpatialVec3(origin.X, origin.Y, origin.Z),
                    new SpatialVec3(end.X, end.Y, end.Z));
                if (hit.Hit)
                {
                    return (float)hit.Distance;
                }
            }

            return null;
        }

        if (CastWallDistance(camEye, forwardXZ, probeRange) is float hitFront)
        {
            forwardClearance = MathF.Min(forwardClearance, hitFront);
        }

        float frontDist = Math.Clamp(forwardClearance - 0.14f, 0.32f, nominalFront);
        Vector3 lineupCenter = camEye + (forwardXZ * frontDist);
        float? hitLeft = CastWallDistance(lineupCenter, -rightXZ, 2.0f);
        float? hitRight = CastWallDistance(lineupCenter, rightXZ, 2.0f);
        if (hitLeft is float hl || hitRight is float hr)
        {
            float sideMin = MathF.Min(hitLeft ?? 2.0f, hitRight ?? 2.0f);
            float rayHalfWidth = MathF.Max(0.24f, sideMin - 0.14f);
            lateralHalfWidth = lateralHalfWidth > 0f ? MathF.Min(lateralHalfWidth, rayHalfWidth) : rayHalfWidth;
        }

        float scale = Math.Clamp(frontDist / nominalFront, 0.05f, 1.0f);
        float frustumHalfWidth = (float)(frontDist * tanX * 0.82);
        if (frustumHalfWidth > 0f)
        {
            lateralHalfWidth = lateralHalfWidth > 0f
                ? MathF.Min(lateralHalfWidth, frustumHalfWidth)
                : frustumHalfWidth;
        }

        float backDist = Math.Clamp(
            frontDist + (0.55f * scale),
            frontDist + 0.08f,
            MathF.Max(frontDist + 0.08f, forwardClearance - 0.08f));
        float effectiveGroundY = scale < 0.999f ? camEye.Y - (eyeHeight * scale) : groundY;
        return new CombatAreaBackdrop(camEye, camYaw, camPitch, fovDeg, effectiveGroundY, frontDist, backDist, scale, lateralHalfWidth);
    }

    /// <summary>Fit to the Engine's current view rectangle, including layout-only changes.</summary>
    private bool FitCombatCamera(bool force = false)
    {
        CameraViewportAnchorReadout anchor = _engine.CameraView.ReadViewportAnchor(new(ViewAnchor));
        CameraSurfaceReadout surface = _engine.CameraView.ReadSurface();
        if (!force && _viewRevision == anchor.Revision)
        {
            return false;
        }

        _viewRevision = anchor.Revision;
        // Before the page reports its anchor, the camera covers the full surface.
        double width = (anchor.Reported ? anchor.Width : 1) * surface.CssWidth;
        double height = (anchor.Reported ? anchor.Height : 1) * surface.CssHeight;
        double aspect = width > 0 && height > 0 ? width / height : 16.0 / 9;
        CameraPose basePose = _combat.PoseIn(aspect);
        Vector3 shake = _combat.CameraShakeOffset;
        CameraPose posed = shake == Vector3.Zero ? basePose : basePose with { Position = basePose.Position + shake };
        CameraDescriptor descriptor = _combat.IsOrthographic
            ? OrthographicCamera(posed, _combat.OrthographicHeightIn(aspect))
            : Camera(posed, _combat.ActiveFieldOfView);
        _engine.CameraView.UpdateCamera(new CameraUpdateRequest(_camera, descriptor));
        _sceneEye.Position = posed.Position;
        return true;
    }

    public void Dispose()
    {
        // Nothing may still be published when it is released.
        _engine.Graphics.PublishChanges(new AppearanceChangesRequest(Array.Empty<AppearanceFact>(), _publishedIds.ToArray(), Array.Empty<MeshJointAttachment>()));
        _publishedIds.Clear();
        _combat.Dispose();
        _combatChoreography.Dispose();
        _ragdolls.Dispose();
        _tactical.Dispose();
        _formationView.Dispose();
        _paperdoll.Dispose();
        _partyLeaderAttachments.Dispose();
        _cubeStructures.Dispose();
        _prefabs.Dispose();
        _vignette.Dispose();
        _fxPreview.Dispose();
        _fx.Dispose();
        StopPicture();
        RetirePartyLeader();
        RetireAreaFigures();
        ReleaseRetired();
        _cubeObjects.Dispose();
        _renderers.Dispose();
        _sounds.Dispose();
        _art.Dispose();
        _lights.Dispose();
        _partyProjectileAppearance.Dispose();
        _hostileProjectileAppearance.Dispose();
        _floorItemAppearance.Dispose();
        foreach (IDisposable handle in _floorItemMeshHandles)
        {
            handle.Dispose();
        }

        _floorItemMeshHandles.Clear();
        _floorItemMeshes.Clear();
        foreach (IDisposable handle in _interactableSpriteHandles)
        {
            handle.Dispose();
        }

        _interactableSpriteHandles.Clear();
        _interactableAppearances.Clear();
        _plateAppearance.Dispose();
        _platePressedAppearance.Dispose();
        _attachedIndicatorAppearance.Dispose();
        _partyProjectileMesh.Dispose();
        _hostileProjectileMesh.Dispose();
        _floorItemMesh.Dispose();
        _plateMesh.Dispose();
        _platePressedMesh.Dispose();
        _attachedIndicatorMesh.Dispose();
        _partyProjectileMaterial.Dispose();
        _hostileProjectileMaterial.Dispose();
        _floorItemMaterial.Dispose();
        _plateMaterial.Dispose();
        _platePressedMaterial.Dispose();
        _attachedIndicatorMaterial.Dispose();
        _plain.Dispose();
        _camera.Dispose();
    }

    /// <summary>
    /// Draws the area with the renderer for its kind, and rebuilds its props
    /// and actors when the party enters another area (or its module reloads).
    /// </summary>
    private IReadOnlyList<AreaLight> CollectStationaryLights(ModuleSet set, CampaignRunner runner, Definition area)
    {
        IReadOnlyList<AreaLight> placeLights = PlaceMeshDomain.ActiveLights(runner, area);
        if (!area.Json.TryGetProperty("mesh_kit", out _))
        {
            _meshKitLightsKey = null;
            _meshKitLightCache = null;
            return placeLights;
        }

        string buildKey = AreaBuildKey.Of(set, runner, area);
        if (buildKey != _meshKitLightsKey || _meshKitLightCache is null)
        {
            _meshKitLightsKey = buildKey;
            Definition kitDef = runner.Rules.Reference(area, "$.mesh_kit.kit");
            bool hasMap = area.Json.TryGetProperty("map", out _);
            AreaMap? playerMap = hasMap ? runner.Grid.PlayerMap(area) : null;
            AreaMap? authoredMap = hasMap ? runner.Grid.Map(area) : null;
            bool sky = area.Json.TryGetProperty("sky", out _);
            HashSet<(int X, int Y)>? pitCells = AreaMaterials.PitCells(runner, area);
            AreaMeshKit meshKit = AreaMeshKit.Read(area, kitDef, playerMap?.Width ?? 0, playerMap?.Height ?? 0);
            IReadOnlyList<MeshKitPlacement> placements = meshKit.HasPieceLights
                ? meshKit.Plan(playerMap, authoredMap, sky, pitCells, runner.State.Seed)
                : [];
            _meshKitLightCache = (kitDef, meshKit, placements);
        }

        (Definition cachedKitDef, AreaMeshKit cachedKit, IReadOnlyList<MeshKitPlacement> cachedPlacements) = _meshKitLightCache.Value;
        IReadOnlyList<AreaLight> kitLights = cachedKit.HasPieceLights
            ? cachedKit.PlanLights(cachedPlacements, whenPath => runner.IsTrue(cachedKitDef, whenPath))
            : [];
        if (kitLights.Count == 0)
        {
            return placeLights;
        }

        if (placeLights.Count == 0)
        {
            return kitLights;
        }

        List<AreaLight> merged = new(placeLights.Count + kitLights.Count);
        merged.AddRange(placeLights);
        merged.AddRange(kitLights);
        return merged;
    }

    private AreaLayout ShowArea(AreaScene area, SceneFacts facts)
    {
        GameAreaContext ctx = area.Game();
        IAreaRenderer renderer = _renderers.AreaFor(area.Area);
        if (renderer != _areaRenderer)
        {
            _areaRenderer?.Leave();
            _areaRenderer = renderer;
        }

        _layout = renderer.Show(area, facts);
        _groundArea = (ctx.Runner, ctx.Area);
        string figuresKey = $"{AreaBuildKey.AreaIdentity(ctx.Set, ctx.Runner, ctx.Area)}@{area.View}";
        if (figuresKey != _figuresKey)
        {
            RetireAreaFigures();
            _figuresKey = figuresKey;
            BuildProps(ctx.Rules, ctx.Set, ctx.Area, area.View == AreaViewMode.Overhead, ctx.Runner.State);
        }

        return _layout;
    }

    /// <summary>Which way a prop faces, as a yaw (0 along +Z, south): its "facing", or south toward a party coming from the north.</summary>
    private static float PropYaw(JsonElement prop)
    {
        if (!prop.TryGetProperty("facing", out JsonElement facing) || !Facings.TryParse(facing.GetString()!, out Facing side))
        {
            return 0f;
        }

        return side switch
        {
            Facing.North => MathF.PI,
            Facing.East => MathF.PI / 2,
            Facing.West => -MathF.PI / 2,
            _ => 0f,
        };
    }

    /// <summary>The floor's height at the centre of cell (x, y) of the area showing, in world units.</summary>
    private float Floor(int x, int y) => GroundUnder(x + 0.5f, y + 0.5f);

    /// <summary>The ground's height in world units under world point (x, z) of the area showing, as its spatial world says; 0 with no area showing.</summary>
    private float GroundUnder(float x, float z)
    {
        if (_groundArea is not { } shown)
        {
            return 0f;
        }

        // GridWorld.Ground treats integer (x, y) as cell centre (adding +0.5), whereas ContinuousWorld.Ground
        // samples directly in continuous world coordinates without a half-cell shift.
        bool continuous = ContinuousAreaConfig.IsContinuous(shown.Area);
        double gx = continuous ? x : x - 0.5;
        double gz = continuous ? z : z - 0.5;
        return (float)shown.Runner.Grid.GroundAt(shown.Area, gx, gz) * _layout.CellSize;
    }

    /// <summary>A figure for an area's prop or person, dressed as they are: turned to the camera, and lifted a hair off the tiles from above.</summary>
    private IFigure? AreaFigure(RuleSet rules, ModuleSet set, Definition asset, bool overhead, Character? who = null)
    {
        FigureDress? dress = who is null ? null : CharacterFigure.DressIn(rules, who, asset);
        FigureBillboard billboard = overhead ? FigureBillboard.Facing : FigureBillboard.Upright;
        return _renderers.CreateFigure(GameAreaScene.CreateFigureRequest(rules, set, asset, dress?.Params ?? NoWardrobe, billboard, dress?.Colors));
    }

    /// <summary>Each cell's prop and each area object, standing at its cell's centre.</summary>
    private void BuildProps(RuleSet rules, ModuleSet set, Definition area, bool overhead, CampaignState? state)
    {
        if (area.Json.TryGetProperty("cells", out JsonElement cells))
        {
            int index = 0;
            foreach (JsonElement cell in cells.EnumerateArray())
            {
                int cellIndex = index;
                string path = $"$.cells[{cellIndex}]";
                index++;
                if (!cell.TryGetProperty("prop", out _) || AreaFigure(rules, set, rules.Reference(area, $"{path}.prop.sprite"), overhead) is not IFigure figure)
                {
                    continue;
                }

                JsonElement propEl = cell.GetProperty("prop");
                JsonElement at = cell.GetProperty("at");
                int cellX = at[0].GetInt32();
                int cellY = at[1].GetInt32();
                string saveKey = $"{area.QualifiedId}|cell:{cellX},{cellY}";
                double restoredMs = StartPropAnimation(figure, propEl, state, saveKey);
                figure.Place(new FigurePose(new Vector3(cellX + 0.5f, Floor(cellX, cellY) + (overhead ? 0.04f : 0f), cellY + 0.5f), PropYaw(propEl), figure.FacesRight));
                _props.Add(new Prop(figure, cellIndex, cellX, cellY, SaveKey: saveKey) { ElapsedMs = restoredMs });
            }
        }

        if (area.Json.TryGetProperty("objects", out JsonElement objects))
        {
            int index = 0;
            foreach (JsonElement obj in objects.EnumerateArray())
            {
                int objectIndex = index;
                string path = $"$.objects[{objectIndex}]";
                index++;
                if (!obj.TryGetProperty("sprite", out _) || AreaFigure(rules, set, rules.Reference(area, $"{path}.sprite"), overhead) is not IFigure figure)
                {
                    continue;
                }

                JsonElement at = obj.GetProperty("at");
                int objX = at[0].GetInt32();
                int objY = at[1].GetInt32();
                (int objW, int objH) = BoardObjects.ReadFootprint(obj);
                string objId = obj.GetProperty("id").GetString()!;
                string saveKey = $"{area.QualifiedId}|obj:{objId}";
                double restoredMs = StartPropAnimation(figure, obj, state, saveKey);
                Vector3 initialPos = ContinuousAreaConfig.IsContinuous(area)
                    && obj.TryGetProperty("pos", out JsonElement objPosEl)
                    && objPosEl.ValueKind == JsonValueKind.Array
                    && objPosEl.GetArrayLength() == 3
                    ? new Vector3((float)objPosEl[0].GetDouble(), (float)objPosEl[2].GetDouble() + (overhead ? 0.05f : 0f), (float)objPosEl[1].GetDouble())
                    : new Vector3(objX + (objW * 0.5f), Floor(objX, objY) + (overhead ? 0.05f : 0f), objY + (objH * 0.5f));
                figure.Place(new FigurePose(initialPos, 0f, figure.FacesRight));
                _props.Add(new Prop(figure, objectIndex, objX, objY, IsAreaObject: true, ObjectId: objId, Width: objW, Height: objH, SaveKey: saveKey) { ElapsedMs = restoredMs });
            }
        }
    }

    private static double StartPropAnimation(IFigure figure, JsonElement placement, CampaignState? state, string saveKey)
    {
        string? requested = placement.TryGetProperty("animation", out JsonElement animEl) && animEl.ValueKind == JsonValueKind.String
            ? animEl.GetString()
            : null;
        bool? loopOverride = placement.TryGetProperty("loop", out JsonElement loopEl) && (loopEl.ValueKind == JsonValueKind.True || loopEl.ValueKind == JsonValueKind.False)
            ? loopEl.GetBoolean()
            : null;
        string? clip = !string.IsNullOrEmpty(requested) && figure.HasAnimation(requested)
            ? requested
            : figure.DefaultAnimation;
        if (clip is null)
        {
            return 0.0;
        }

        figure.Play(clip, loopOverride);
        if (state is not null
            && state.Features.PropAnimationElapsedMs.TryGetValue(saveKey, out double savedMs)
            && savedMs > 0.0)
        {
            figure.SeekAnimation(savedMs / 1000.0);
            return savedMs;
        }

        return 0.0;
    }

    private bool IsWithinOverheadCull(int x, int y, CampaignState state)
    {
        if (_overheadLayout is not AreaLayout layout || (layout.Width <= 64 && layout.Height <= 64))
        {
            return true;
        }

        int radius = Math.Max(48, (int)Math.Ceiling((layout.OverheadZoom ?? 16.0) * 2.0));
        return Math.Abs(x - state.X) <= radius && Math.Abs(y - state.Y) <= radius;
    }

    private void ShowProps(RuleSet rules, ModuleSet set, CampaignRunner runner, Definition area, SceneFacts facts, bool dark, AreaLighting lighting, bool overhead)
    {
        CampaignState state = runner.State;
        foreach (Prop prop in _props)
        {
            int px = prop.X;
            int py = prop.Y;
            if (prop.IsAreaObject && prop.ObjectId is string objId
                && area.Json.TryGetProperty("objects", out JsonElement objects)
                && prop.CellIndex >= 0 && prop.CellIndex < objects.GetArrayLength())
            {
                JsonElement objJson = objects[prop.CellIndex];
                if (ContinuousAreaConfig.IsContinuous(area))
                {
                    (double wx, double wy, double wz, _, _) = runner.AreaObjects.ResolveContinuousPose(area, objId, objJson);
                    px = (int)Math.Floor(wx);
                    py = (int)Math.Floor(wy);
                    prop.Figure.Place(new FigurePose(new Vector3((float)wx, (float)wz + (overhead ? 0.05f : 0f), (float)wy), 0f, prop.Figure.FacesRight));
                }
                else
                {
                    (px, py) = runner.AreaObjects.EffectiveObjectCell(area, objId, objJson);
                    prop.Figure.Place(new FigurePose(new Vector3(px + (prop.Width * 0.5f), Floor(px, py) + (overhead ? 0.05f : 0f), py + (prop.Height * 0.5f)), 0f, prop.Figure.FacesRight));
                }
            }

            if (!IsWithinOverheadCull(px, py, state))
            {
                prop.Figure.Emit(false, facts);
                continue;
            }

            bool visible = prop.IsAreaObject
                ? runner.AreaObjects.IsObjectPropVisible(area, prop.CellIndex)
                : runner.Grid.IsCellPropVisible(area, prop.CellIndex);
            bool there = !dark
                && visible
                && runner.Lighting.IsCellVisible(px, py, lighting)
                && !(_showingOverhead && runner.Grid.IsRoofVisibleAt(area, px, py));
            prop.Figure.Emit(there, facts);
        }

        // Sync runtime-spawned board objects with declared sprite assets.
        HashSet<string> activeDynamicKeys = new(StringComparer.Ordinal);
        foreach (BoardObject dyn in runner.Board.AllInArea(area))
        {
            if (!dyn.Dynamic || string.IsNullOrWhiteSpace(dyn.Sprite))
            {
                continue;
            }

            string key = BoardObjects.KeyOf(area.QualifiedId, dyn.Id);
            activeDynamicKeys.Add(key);
            if (!_dynamicProps.TryGetValue(key, out DynamicPropVisual? visual) || !string.Equals(visual.SpriteId, dyn.Sprite, StringComparison.Ordinal))
            {
                if (visual is not null)
                {
                    visual.Figure.Retire(_retired);
                    _dynamicProps.Remove(key);
                }

                if (rules.Find(DefinitionTypes.Asset, dyn.Sprite, out _) is not Definition spriteAsset
                    || AreaFigure(rules, set, spriteAsset, overhead) is not IFigure figure)
                {
                    continue;
                }

                string? dynAnim = dyn.State.TryGetValue("animation", out string? stateAnim) && figure.HasAnimation(stateAnim)
                    ? stateAnim
                    : figure.DefaultAnimation;
                if (dynAnim is not null)
                {
                    bool? dynLoop = dyn.State.TryGetValue("loop", out string? loopText) && bool.TryParse(loopText, out bool parsedLoop)
                        ? parsedLoop
                        : null;
                    figure.Play(dynAnim, dynLoop);
                }

                visual = new DynamicPropVisual(dyn.Sprite, figure);
                _dynamicProps[key] = visual;
            }

            if (!IsWithinOverheadCull(dyn.X, dyn.Y, state))
            {
                visual.Figure.Emit(false, facts);
                continue;
            }

            visual.Figure.Place(new FigurePose(
                new Vector3(dyn.X + (dyn.Width * 0.5f), Floor(dyn.X, dyn.Y) + (overhead ? 0.05f : 0f), dyn.Y + (dyn.Height * 0.5f)),
                0f,
                visual.Figure.FacesRight));
            bool there = !dark
                && runner.Lighting.IsCellVisible(dyn.X, dyn.Y, lighting)
                && !(_showingOverhead && runner.Grid.IsRoofVisibleAt(area, dyn.X, dyn.Y));
            visual.Figure.Emit(there, facts);
        }

        foreach (string staleKey in _dynamicProps.Keys.Where(k => !activeDynamicKeys.Contains(k)).ToList())
        {
            _dynamicProps[staleKey].Figure.Retire(_retired);
            _dynamicProps.Remove(staleKey);
        }
    }

    /// <summary>
    /// Computes deterministic world-space sub-cell offset and scale factor for an actor occupying
    /// slot <paramref name="slotIndex"/> of <paramref name="slotCount"/> co-located visible actors
    /// in a 1×1 map cell (1 centered at full scale, 2 staggered side-by-side, 3–4 in a 2×2 quadrant,
    /// 5+ in a ring within the cell bounds).
    /// </summary>
    internal static (float OffsetX, float OffsetZ, float ScaleFactor) ActorSubCellSlot(int slotIndex, int slotCount)
    {
        if (slotCount <= 1)
        {
            return (0f, 0f, 1f);
        }

        if (slotCount == 2)
        {
            return slotIndex == 0
                ? (-0.24f, -0.20f, 0.74f)
                : (0.24f, 0.20f, 0.74f);
        }

        if (slotCount == 3)
        {
            return slotIndex switch
            {
                0 => (-0.28f, -0.22f, 0.58f),
                1 => (0.04f, 0.28f, 0.58f),
                _ => (0.26f, -0.04f, 0.58f),
            };
        }

        if (slotCount == 4)
        {
            return slotIndex switch
            {
                0 => (-0.27f, -0.14f, 0.56f),
                1 => (0.14f, -0.27f, 0.56f),
                2 => (-0.14f, 0.27f, 0.56f),
                _ => (0.27f, 0.14f, 0.56f),
            };
        }

        float angle = (2f * MathF.PI * slotIndex / slotCount) + (MathF.PI / 7f);
        return (MathF.Cos(angle) * 0.27f, MathF.Sin(angle) * 0.27f, 0.52f);
    }

    private void ShowActors(RuleSet rules, ModuleSet set, CampaignRunner runner, CampaignState state, SceneFacts facts, bool dark, AreaLighting lighting, float focusX, float focusY, IReadOnlySet<string>? excludedActorIds = null)
    {
        Definition area = state.Area;
        Dictionary<string, ActiveActor> active = runner.Actors.InArea(area)
            .Where(actor => !actor.HasBody && (excludedActorIds is null || !excludedActorIds.Contains(actor.Id)))
            .ToDictionary(actor => actor.Id, StringComparer.Ordinal);
        bool overheadArea = _isClassicOverhead;
        bool continuousArea = ContinuousAreaConfig.IsContinuous(area);
        FigureStreamingRing ring = FigureStreamingRing.Resolve(rules, area, active.Count);
        Dictionary<string, (double X, double Y, double Z)> continuousPoses = [];
        if (continuousArea)
        {
            foreach (ActiveActor a in active.Values)
            {
                continuousPoses[a.Id] = runner.Actors.PoseOf(a);
            }
        }

        if (ring.Enabled)
        {
            for (int i = _actors.Count - 1; i >= 0; i--)
            {
                ActorVisual existing = _actors[i];
                if (!active.TryGetValue(existing.Id, out ActiveActor? live))
                {
                    existing.Figure.Retire(_retired);
                    _actors.RemoveAt(i);
                    continue;
                }

                (float rx, float ry) = continuousPoses.TryGetValue(live.Id, out (double X, double Y, double Z) cp)
                    ? ((float)cp.X, (float)cp.Y)
                    : (live.X + 0.5f, live.Y + 0.5f);
                if (ring.ExceedsEvict(rx, ry, focusX, focusY))
                {
                    existing.Figure.Retire(_retired);
                    _actors.RemoveAt(i);
                }
            }
        }

        HashSet<string> residentIds = new(_actors.Count, StringComparer.Ordinal);
        for (int i = 0; i < _actors.Count; i++)
        {
            residentIds.Add(_actors[i].Id);
        }

        foreach (ActiveActor dynActor in active.Values)
        {
            if (residentIds.Contains(dynActor.Id))
            {
                continue;
            }

            (float ax, float ay) = continuousPoses.TryGetValue(dynActor.Id, out (double X, double Y, double Z) cp)
                ? ((float)cp.X, (float)cp.Y)
                : (dynActor.X + 0.5f, dynActor.Y + 0.5f);
            if (ring.Enabled && !ring.WithinActive(ax, ay, focusX, focusY))
            {
                continue;
            }

            if (dynActor.Sprite is Definition drawn && AreaFigure(rules, set, drawn, overheadArea, dynActor.Character) is IFigure dynFigure)
            {
                _actors.Add(new ActorVisual(dynActor.Id, drawn, dynFigure, overheadArea, Shown: Pose(dynFigure, dynActor.Down), Down: dynActor.Down));
                residentIds.Add(dynActor.Id);
            }
        }

        if (_actors.Count == 0)
        {
            return;
        }
        Dictionary<(int X, int Y, int Level), int> cellTotals = [];
        if (!dark)
        {
            for (int i = 0; i < _actors.Count; i++)
            {
                if (active.TryGetValue(_actors[i].Id, out ActiveActor? actor))
                {
                    (int cx, int cy, int level) = continuousPoses.TryGetValue(actor.Id, out (double X, double Y, double Z) cp)
                        ? ((int)Math.Floor(cp.X), (int)Math.Floor(cp.Y), (int)Math.Round(cp.Z * 2.0))
                        : (actor.X, actor.Y, 0);
                    if (IsWithinOverheadCull(cx, cy, state)
                        && runner.Lighting.IsCellVisible(cx, cy, lighting)
                        && !(_showingOverhead && runner.Grid.IsRoofVisibleAt(area, cx, cy)))
                    {
                        (int X, int Y, int Level) key = (cx, cy, level);
                        cellTotals[key] = cellTotals.GetValueOrDefault(key) + 1;
                    }
                }
            }
        }

        Dictionary<(int X, int Y, int Level), int> cellSlots = [];
        for (int i = 0; i < _actors.Count; i++)
        {
            ActorVisual visual = _actors[i];
            if (!dark && active.TryGetValue(visual.Id, out ActiveActor? actor))
            {
                bool hasContinuousPose = continuousPoses.TryGetValue(actor.Id, out (double X, double Y, double Z) cp);
                (int cx, int cy, int level) = hasContinuousPose
                    ? ((int)Math.Floor(cp.X), (int)Math.Floor(cp.Y), (int)Math.Round(cp.Z * 2.0))
                    : (actor.X, actor.Y, 0);
                if (IsWithinOverheadCull(cx, cy, state)
                    && runner.Lighting.IsCellVisible(cx, cy, lighting)
                    && !(_showingOverhead && runner.Grid.IsRoofVisibleAt(area, cx, cy)))
                {
                    if (actor.Sprite is Definition now && now != visual.Sprite && AreaFigure(rules, set, now, visual.Overhead, actor.Character) is IFigure next)
                    {
                        visual.Figure.Retire(_retired);
                        visual = new ActorVisual(visual.Id, now, next, visual.Overhead, Shown: Pose(next, actor.Down), Down: actor.Down);
                        _actors[i] = visual;
                    }
                    else if (visual.Down != actor.Down)
                    {
                        visual = visual with { Shown = Pose(visual.Figure, actor.Down), Down = actor.Down };
                        _actors[i] = visual;
                    }

                    (int X, int Y, int Level) cellKey = (cx, cy, level);
                    int slotIndex = cellSlots.GetValueOrDefault(cellKey);
                    cellSlots[cellKey] = slotIndex + 1;
                    int slotCount = cellTotals.GetValueOrDefault(cellKey, 1);
                    (float offsetX, float offsetZ, float scaleFactor) = ActorSubCellSlot(slotIndex, slotCount);

                    Vector3 ground = hasContinuousPose
                        ? new Vector3((float)cp.X + offsetX, (float)cp.Z + (visual.Overhead ? 0.04f : 0f), (float)cp.Y + offsetZ)
                        : new Vector3(actor.X + 0.5f + offsetX, GroundUnder(actor.X + 0.5f + offsetX, actor.Y + 0.5f + offsetZ) + (visual.Overhead ? 0.04f : 0f), actor.Y + 0.5f + offsetZ);
                    // A solid actor turns to face the party.
                    float lookX = hasContinuousPose ? focusX : state.X + 0.5f;
                    float lookZ = hasContinuousPose ? focusY : state.Y + 0.5f;
                    float yaw = MathF.Atan2(lookX - ground.X, lookZ - ground.Z);
                    visual.Figure.Place(new FigurePose(ground, yaw, visual.Figure.FacesRight, scaleFactor));
                    visual.Figure.Emit(visual.Shown, facts);
                    continue;
                }
            }

            visual.Figure.Emit(false, facts);
        }
    }

    /// <summary>Has someone's figure stand, or lie where they fell. False when it can't be shown lying: like a body's, a figure with no death clip isn't drawn then.</summary>
    private static bool Pose(IFigure figure, bool down)
    {
        string? clip = !down ? "idle"
            : figure.HasAnimation("death") ? "death"
            : figure.HasAnimation("die") ? "die"
            : null;
        if (clip is not null)
        {
            figure.Play(clip, loop: down ? false : null);
        }

        return clip is not null;
    }

    private void ShowAttachedBoardIndicators(CampaignRunner runner, Definition area, List<AppearanceFact> facts, bool dark, bool isOverhead, AreaLighting lighting)
    {
        if (dark)
        {
            return;
        }

        CampaignState state = runner.State;
        ulong id = 0;
        const float barThickness = 0.065f;
        const float barHeight = 0.018f;
        const float inset = 0.055f;
        float partyCx = state.X + 0.5f;
        float partyCz = state.Y + 0.5f;

        foreach (BoardObject obj in runner.Board.AllInArea(area))
        {
            if (!obj.Attached || id + 5 > 1024)
            {
                continue;
            }

            if (!IsWithinOverheadCull(obj.X, obj.Y, state)
                || !runner.Lighting.IsCellVisible(obj.X, obj.Y, lighting)
                || (_showingOverhead && runner.Grid.IsRoofVisibleAt(area, obj.X, obj.Y)))
            {
                continue;
            }

            float y = Floor(obj.X, obj.Y) + (isOverhead ? 0.042f : 0.018f);
            float cx = obj.X + (obj.Width * 0.5f);
            float cz = obj.Y + (obj.Height * 0.5f);
            float spanX = Math.Max(0.2f, obj.Width - (inset * 2f));
            float spanZ = Math.Max(0.2f, obj.Height - (inset * 2f));
            float halfX = spanX * 0.5f;
            float halfZ = spanZ * 0.5f;

            // 4-edge ground highlight frame around the attached object's footprint.
            facts.Add(new AppearanceFact(_attachedIndicatorIds[id++], false, 0, new Transform(new Vector3(cx, y, cz - halfZ), Quaternion.Identity, new Vector3(spanX + barThickness, barHeight, barThickness)), _attachedIndicatorAppearance, true, RenderLayer.Scene));
            facts.Add(new AppearanceFact(_attachedIndicatorIds[id++], false, 0, new Transform(new Vector3(cx, y, cz + halfZ), Quaternion.Identity, new Vector3(spanX + barThickness, barHeight, barThickness)), _attachedIndicatorAppearance, true, RenderLayer.Scene));
            facts.Add(new AppearanceFact(_attachedIndicatorIds[id++], false, 0, new Transform(new Vector3(cx - halfX, y, cz), Quaternion.Identity, new Vector3(barThickness, barHeight, spanZ)), _attachedIndicatorAppearance, true, RenderLayer.Scene));
            facts.Add(new AppearanceFact(_attachedIndicatorIds[id++], false, 0, new Transform(new Vector3(cx + halfX, y, cz), Quaternion.Identity, new Vector3(barThickness, barHeight, spanZ)), _attachedIndicatorAppearance, true, RenderLayer.Scene));

            // Subtle ground tether linking the party cell to the held board object.
            float dx = cx - partyCx;
            float dz = cz - partyCz;
            float dist = MathF.Sqrt((dx * dx) + (dz * dz));
            if (dist > 0.25f)
            {
                float tetherLen = Math.Max(0.1f, dist - 0.35f);
                float midX = partyCx + (dx * 0.5f);
                float midZ = partyCz + (dz * 0.5f);
                float angle = MathF.Atan2(dx, dz);
                Quaternion rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, angle);
                facts.Add(new AppearanceFact(_attachedIndicatorIds[id++], false, 0, new Transform(new Vector3(midX, y - 0.004f, midZ), rot, new Vector3(0.045f, barHeight * 0.75f, tetherLen)), _attachedIndicatorAppearance, true, RenderLayer.Scene));
            }
        }
    }

    private void ShowPlates(CampaignRunner runner, Definition area, List<AppearanceFact> facts, bool dark, bool isOverhead, AreaLighting lighting)
    {
        if (dark)
        {
            return;
        }

        IReadOnlyList<WeightedPlateInfo> plates = runner.Puzzles.ActiveWeightedPlates(area);
        if (plates.Count == 0)
        {
            return;
        }

        ulong id = 0;
        foreach (WeightedPlateInfo plate in plates)
        {
            if (!runner.Lighting.IsCellVisible(plate.X, plate.Y, lighting))
            {
                continue;
            }

            float slabHeight = plate.Pressed ? 0.012f : 0.028f;
            float baseY = isOverhead ? 0.03f : 0f;
            Transform placement = new(
                new Vector3(plate.X + 0.5f, Floor(plate.X, plate.Y) + baseY + (slabHeight * 0.5f), plate.Y + 0.5f),
                Quaternion.Identity,
                new Vector3(0.56f, slabHeight, 0.56f));
            Appearance appearance = plate.Pressed ? _platePressedAppearance : _plateAppearance;
            facts.Add(new AppearanceFact(_plateIds[id++], false, 0, placement, appearance, true, RenderLayer.Scene));
        }
    }

    private void ShowFloorItems(RuleSet rules, ModuleSet set, CampaignRunner runner, Definition area, List<AppearanceFact> facts, bool dark, bool isClassicOverhead, bool isTopDownView, AreaLighting lighting)
    {
        if (dark)
        {
            return;
        }

        IReadOnlyList<FloorItem> items = runner.Puzzles.FloorItemsInArea(area);
        if (items.Count == 0)
        {
            return;
        }

        ulong id = 0;
        Dictionary<(int X, int Y), int> cellSlots = [];
        foreach (FloorItem stack in items)
        {
            if (!runner.Lighting.IsCellVisible(stack.X, stack.Y, lighting)
                || FloorItemPlacement.IsHiddenByRoof(runner, area, stack.X, stack.Y, isTopDownView))
            {
                continue;
            }

            (int X, int Y) cellKey = (stack.X, stack.Y);
            int slot = cellSlots.GetValueOrDefault(cellKey);
            cellSlots[cellKey] = slot + 1;

            FloorItemWorldPlacement placed = FloorItemPlacement.ComputePlacement(
                rules,
                runner,
                area,
                stack.Copy.Item,
                stack.X,
                stack.Y,
                slot,
                isClassicOverhead,
                GroundUnder,
                stack.WorldX,
                stack.WorldY,
                stack.WorldZ);

            Appearance? meshAppearance = placed.WorldMeshAsset is Definition meshAsset
                ? ResolveFloorItemMesh(set, meshAsset)
                : null;
            Appearance? iconBillboard = meshAppearance is null
                && FloorItemPlacement.ResolveItemIconAsset(rules, stack.Copy.Item) is Definition iconAsset
                    ? ResolveInteractableBillboard(rules, set, iconAsset, height: 0.36f, overhead: isTopDownView)
                    : null;
            Appearance appearance = meshAppearance ?? iconBillboard ?? _floorItemAppearance;
            Vector3 scale = meshAppearance is not null
                ? new Vector3(placed.Scale, placed.Scale, placed.Scale)
                : iconBillboard is not null
                    ? Vector3.One
                    : new Vector3(0.14f, 0.06f, 0.14f);
            float y = meshAppearance is not null || iconBillboard is not null || !placed.OnTabletop
                ? placed.Y
                : placed.Y + 0.03f;
            Transform placement = new(
                new Vector3(placed.X, y, placed.Z),
                Quaternion.Identity,
                scale);
            facts.Add(new AppearanceFact(_floorItemIds[id++], false, 0, placement, appearance, true, RenderLayer.Scene));
        }
    }

    private Appearance? ResolveFloorItemMesh(ModuleSet set, Definition meshAsset)
    {
        ModuleSource source = set.LoadOrder.First(loaded => loaded.Manifest.Id == meshAsset.Module).Manifest.Source;
        string cacheKey = $"{meshAsset.QualifiedId}@{source.CacheKey}";
        if (_floorItemMeshes.TryGetValue(cacheKey, out Appearance? cached))
        {
            return cached;
        }

        string file = meshAsset.Json.GetProperty("file").GetString()!;
        byte[]? bytes = _library.ReadModule(source.Location, bundle => bundle.ReadBytes(file).ToArray());
        Appearance? loaded = bytes is not null
            ? SocketAttachments.LoadGlbStaticMesh(_engine, bytes, new Color(1f, 1f, 1f, 1f), _floorItemMeshHandles)
            : null;
        _floorItemMeshes[cacheKey] = loaded;
        return loaded;
    }

    private void ShowInteractables(RuleSet rules, ModuleSet set, CampaignRunner runner, Definition area, SceneFacts facts, bool dark, bool overhead)
    {
        IReadOnlyList<WorldInteraction.InteractableSpriteVisual> visuals = WorldInteraction.VisibleInteractableSprites(runner, area);
        if (visuals.Count == 0 && _interactableVisuals.Count == 0)
        {
            return;
        }

        HashSet<string> activeKeys = new(StringComparer.Ordinal);
        foreach (WorldInteraction.InteractableSpriteVisual v in visuals)
        {
            string key = $"{area.QualifiedId}@{v.Id}";
            string spriteKey = $"{v.Kind}@{v.Asset.QualifiedId}@{v.Height:G9}@{v.Scale:G9}@{overhead}";
            activeKeys.Add(key);

            if (!_interactableVisuals.TryGetValue(key, out InteractableVisual? entry)
                || !string.Equals(entry.SpriteKey, spriteKey, StringComparison.Ordinal))
            {
                if (entry?.Figure is not null)
                {
                    entry.Figure.Retire(_retired);
                }

                entry = CreateInteractableVisual(rules, set, area, v, overhead, spriteKey);
                if (entry is null)
                {
                    _interactableVisuals.Remove(key);
                    continue;
                }

                _interactableVisuals[key] = entry;
            }

            Vector3 worldPos = new((float)v.X, (float)v.Z, (float)v.Y);
            entry.BasePosition = worldPos;
            entry.YawDegrees = v.YawDegrees;
            entry.SpinSpeedDegrees = v.SpinSpeedDegrees;
            entry.BobAmplitude = v.BobAmplitude;
            entry.MeshScale = v.Kind == WorldInteraction.InteractableVisualKind.Mesh ? v.Scale : 1f;

            if (entry.Figure is IFigure fig)
            {
                PlaceInteractableFigure(entry, _worldSeconds);
                fig.Emit(!dark, facts);
            }
            else if (!dark && entry.Appearance is Appearance app)
            {
                Transform placement = InteractableTransform(entry, _worldSeconds);
                facts.Appearances.Add(new AppearanceFact(entry.ObjectId, false, 0, placement, app, true, RenderLayer.Scene));
            }
        }

        foreach (string staleKey in _interactableVisuals.Keys.Where(k => !activeKeys.Contains(k)).ToList())
        {
            if (_interactableVisuals[staleKey].Figure is IFigure staleFig)
            {
                staleFig.Retire(_retired);
            }

            _interactableVisuals.Remove(staleKey);
        }
    }

    private InteractableVisual? CreateInteractableVisual(RuleSet rules, ModuleSet set, Definition area, WorldInteraction.InteractableSpriteVisual v, bool overhead, string spriteKey)
    {
        Definition asset = v.Asset;
        if (v.Kind == WorldInteraction.InteractableVisualKind.CubeObject)
        {
            if (_cubeObjects.CreateFigure(rules, set, area, asset, v.SurfaceSet, v.Materials, v.Scale) is not CubeObjectFigure cubeFig)
            {
                return null;
            }

            return new InteractableVisual(spriteKey, v.Kind, cubeFig, 1f, 0, null);
        }

        if (v.Kind == WorldInteraction.InteractableVisualKind.Mesh)
        {
            Appearance? meshApp = ResolveFloorItemMesh(set, asset);
            return meshApp is null
                ? null
                : new InteractableVisual(spriteKey, v.Kind, null, 1f, _ids.Objects.Take(), meshApp);
        }

        if (v.Kind == WorldInteraction.InteractableVisualKind.Model)
        {
            if (AreaFigure(rules, set, asset, overhead) is not IFigure modelFig)
            {
                return null;
            }

            modelFig.Play("idle", loop: true);
            float baseH = asset.Json.TryGetProperty("figure", out JsonElement figEl)
                && figEl.TryGetProperty("height", out JsonElement fhEl)
                && fhEl.GetDouble() > 0
                ? (float)fhEl.GetDouble()
                : 1f;
            float figScale = v.Height / baseH;
            return new InteractableVisual(spriteKey, v.Kind, modelFig, figScale, 0, null);
        }

        if (string.Equals(Media.MediaOf(asset), "sheet", StringComparison.Ordinal)
            && asset.Json.TryGetProperty("faces", out _)
            && asset.Json.TryGetProperty("height", out JsonElement sheetHeightEl)
            && AreaFigure(rules, set, asset, overhead) is IFigure fig)
        {
            fig.Play("idle", loop: true);
            float baseH = (float)Math.Max(0.05, sheetHeightEl.GetDouble());
            return new InteractableVisual(spriteKey, v.Kind, fig, v.Height / baseH, 0, null);
        }

        Appearance? app = ResolveInteractableBillboard(rules, set, asset, v.Height, overhead);
        return app is null ? null : new InteractableVisual(spriteKey, v.Kind, null, 1f, _ids.Objects.Take(), app);
    }

    private static float InteractableBobOffset(float amplitude, double seconds) =>
        amplitude > 0f ? (float)(Math.Sin(seconds * 2.5) * amplitude) : 0f;

    private static void PlaceInteractableFigure(InteractableVisual entry, double seconds)
    {
        if (entry.Figure is not IFigure fig)
        {
            return;
        }

        Vector3 pos = entry.BasePosition with { Y = entry.BasePosition.Y + InteractableBobOffset(entry.BobAmplitude, seconds) };
        float yawRad = entry.Kind is WorldInteraction.InteractableVisualKind.Model or WorldInteraction.InteractableVisualKind.CubeObject
            ? MathF.PI - (float)(((entry.YawDegrees ?? 0f) + (entry.SpinSpeedDegrees * seconds)) * Math.PI / 180.0)
            : 0f;
        fig.Place(new FigurePose(pos, yawRad, fig.FacesRight, entry.FigureScale));
    }

    private bool UpdatePublishedInteractableFigure(InteractableVisual entry, double seconds)
    {
        if (entry.Figure is not IFigure fig)
        {
            return false;
        }

        PlaceInteractableFigure(entry, seconds);
        List<AppearanceFact> emitted = [];
        fig.Emit(true, new SceneFacts(emitted, []));
        bool updated = false;
        foreach (AppearanceFact fact in emitted)
        {
            for (int i = 0; i < _published.Length; i++)
            {
                if (_published[i].ObjectId == fact.ObjectId)
                {
                    _published[i] = _published[i] with { Transform = fact.Transform };
                    updated = true;
                    break;
                }
            }
        }

        return updated;
    }

    private static Transform InteractableTransform(InteractableVisual entry, double seconds)
    {
        Vector3 pos = entry.BasePosition with { Y = entry.BasePosition.Y + InteractableBobOffset(entry.BobAmplitude, seconds) };
        if (entry.Kind != WorldInteraction.InteractableVisualKind.Mesh)
        {
            return new Transform(pos, Quaternion.Identity, Vector3.One);
        }

        double totalDegrees = (entry.YawDegrees ?? 0f) + (entry.SpinSpeedDegrees * seconds);
        Quaternion rot = totalDegrees != 0.0
            ? Quaternion.CreateFromAxisAngle(Vector3.UnitY, (float)(-totalDegrees * Math.PI / 180.0))
            : Quaternion.Identity;
        return new Transform(pos, rot, new Vector3(entry.MeshScale));
    }

    private bool UpdatePublishedInteractableTransform(InteractableVisual entry, double seconds)
    {
        for (int i = 0; i < _published.Length; i++)
        {
            if (_published[i].ObjectId == entry.ObjectId)
            {
                _published[i] = _published[i] with { Transform = InteractableTransform(entry, seconds) };
                return true;
            }
        }

        return false;
    }

    private Appearance? ResolveInteractableBillboard(RuleSet rules, ModuleSet set, Definition asset, float height, bool overhead)
    {
        ModuleSource source = set.LoadOrder.First(loaded => loaded.Manifest.Id == asset.Module).Manifest.Source;
        string cacheKey = $"{asset.QualifiedId}@{source.CacheKey}@{height:F3}@{overhead}";
        if (_interactableAppearances.TryGetValue(cacheKey, out Appearance? cached))
        {
            return cached;
        }

        if (_art.TextureFor(set, asset) is not RenderResource tex
            || !rules.ImageSizes.TryGetValue(asset, out (int Width, int Height) imgSize)
            || imgSize.Width <= 0
            || imgSize.Height <= 0)
        {
            _interactableAppearances[cacheKey] = null;
            return null;
        }

        JsonElement fs = default;
        bool isSheet = string.Equals(Media.MediaOf(asset), "sheet", StringComparison.Ordinal)
            && asset.Json.TryGetProperty("frame_size", out fs)
            && fs.ValueKind == JsonValueKind.Array
            && fs.GetArrayLength() == 2;
        int fw = isSheet ? fs[0].GetInt32() : imgSize.Width;
        int fh = isSheet ? fs[1].GetInt32() : imgSize.Height;
        Vector2 worldSize = new(height * fw / Math.Max(1, fh), height);
        SpriteAtlasFrame frame = TextureSampling.Frame(asset, 0, 0, 0, fw, fh, imgSize, worldSize);
        SpriteAtlas atlas = _engine.Graphics.CreateSpriteAtlas(new SpriteAtlasCreateRequest(tex, new[] { frame }));
        _interactableSpriteHandles.Add(atlas);
        SpriteMaterialDescriptor mat = new(
            SpriteLightingMode.Unlit,
            default,
            default,
            0f,
            0f,
            SpriteAlphaMode.Mask,
            0.5f,
            SpriteShadowPolicy.None);
        Appearance app = _engine.Graphics.CreateSpriteFromAtlas(new SpriteFromAtlasRequest(
            atlas,
            0,
            new Vector2(0.5f, 0f),
            Vector2.One,
            overhead ? BillboardMode.Spherical : BillboardMode.Cylindrical,
            SpriteSizeMode.World,
            20,
            SpriteDepthPolicy.Default,
            new Color(1f, 1f, 1f, 1f),
            mat));
        _interactableSpriteHandles.Add(app);
        _interactableAppearances[cacheKey] = app;
        return app;
    }

    private static MeshResource CreateProjectileBoltMesh(IGraphicsService graphics, Material material)
    {
        // Compact diamond octahedron scaled per projectile flight axis.
        Vector3[] positions =
        [
            new(0f, 0.5f, 0f),
            new(0.5f, 0f, 0f),
            new(0f, 0f, 0.5f),
            new(-0.5f, 0f, 0f),
            new(0f, 0f, -0.5f),
            new(0f, -0.5f, 0f),
        ];
        Vector3[] normals =
        [
            Vector3.UnitY,
            Vector3.UnitX,
            Vector3.UnitZ,
            -Vector3.UnitX,
            -Vector3.UnitZ,
            -Vector3.UnitY,
        ];
        Vector2[] uvs = new Vector2[6];
        uint[] indices =
        [
            0, 2, 1,  0, 3, 2,  0, 4, 3,  0, 1, 4,
            5, 1, 2,  5, 2, 3,  5, 3, 4,  5, 4, 1,
        ];
        return graphics.CreateMeshResource(new MeshResourceCreateRequest(
            positions,
            normals,
            uvs,
            indices,
            new[] { new MeshGroup(0, 0, (uint)indices.Length) },
            new[] { new MeshMaterialBinding(0, material) }));
    }

    /// <summary>Takes the current area's props and actors out of use; they are released after the next publish.</summary>
    private void RetireAreaFigures()
    {
        foreach (Prop prop in _props)
        {
            prop.Figure.Retire(_retired);
        }

        _props.Clear();
        foreach (DynamicPropVisual dyn in _dynamicProps.Values)
        {
            dyn.Figure.Retire(_retired);
        }

        _dynamicProps.Clear();
        foreach (InteractableVisual iv in _interactableVisuals.Values)
        {
            iv.Figure?.Retire(_retired);
        }

        _interactableVisuals.Clear();
        foreach (ActorVisual actor in _actors)
        {
            actor.Figure.Retire(_retired);
        }

        _actors.Clear();
        _figuresKey = null;
    }

    private void ReleaseRetired()
    {
        foreach (IAreaRenderer area in _renderers.Areas)
        {
            area.ReleaseRetired();
        }

        foreach (IDisposable retired in _retired)
        {
            if (retired is SpritePlayback or SheetPlayback)
            {
                retired.Dispose();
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

    internal static Definition? Backdrop(RuleSet rules, CampaignState state)
    {
        if (!state.Area.Json.TryGetProperty("cells", out JsonElement cells))
        {
            return null;
        }

        int index = 0;
        foreach (JsonElement cell in cells.EnumerateArray())
        {
            JsonElement at = cell.GetProperty("at");
            if (at[0].GetInt32() == state.X && at[1].GetInt32() == state.Y && cell.TryGetProperty("backdrop", out _))
            {
                return rules.Reference(state.Area, $"$.cells[{index}].backdrop");
            }

            index++;
        }

        return null;
    }

    /// <summary>Ends the shown picture's animation; the next picture shown starts its own.</summary>
    private void StopPicture()
    {
        _picturePlayback?.Dispose();
        _picturePlayback = null;
        _shownPicture = null;
        _shownPictureFrame = null;
    }

    /// <summary>A camera drawing into the view panel; its vertical field of view holds, so a wider panel sees more to the sides.</summary>
    private CameraDescriptor Camera(CameraPose pose, double fieldOfView = FieldOfView, double nearClip = WorldCameraPresets.DefaultNearClip, double farClip = WorldCameraPresets.DefaultFarClip)
    {
        return new CameraDescriptor(
            pose,
            CameraBasisMode.Derived,
            default,
            new CameraProjection(CameraProjectionKind.Perspective, fieldOfView, 0, nearClip, farClip),
            // The view anchor places it; this is where it draws when no page has anchored it.
            CameraViewports.Full);
    }

    /// <summary>An orthographic top-down camera drawing into the view panel for Gold Box / SKALD-style tactical fights.</summary>
    private CameraDescriptor OrthographicCamera(CameraPose pose, double verticalSize, double nearClip = WorldCameraPresets.DefaultNearClip, double farClip = WorldCameraPresets.DefaultFarClip)
    {
        return new CameraDescriptor(
            pose,
            CameraBasisMode.Derived,
            default,
            new CameraProjection(CameraProjectionKind.Orthographic, 0, verticalSize, nearClip, farClip),
            CameraViewports.Full);
    }

    /// <summary>What a character or class is drawn with, from the set's figures.</summary>
    private static CombatLook? FigureFor(RuleSet rules, ModuleSet set, Definition kind)
    {
        if (!rules.Figures.TryGetValue(kind, out Definition? sprite))
        {
            return null;
        }

        rules.FigureAnimations.TryGetValue(kind, out IReadOnlyDictionary<string, SheetAnimationClip>? anims);
        float combatScale = rules.FigureCombatScales.TryGetValue(kind, out float cs) ? cs : 1f;
        return new CombatLook(rules, set, sprite, NoWardrobe, AnimationOverrides: anims, CombatScale: combatScale);
    }

    /// <summary>
    /// How a combatant is drawn: a party member as its character's figure
    /// dresses it (its look and what it has equipped), anyone else by its
    /// character's or class's figure.
    /// </summary>
    private CombatLook? LiveLook(RuleSet rules, ModuleSet set, CampaignState state, PendingCombatState pending, CombatObservation observation, string id)
    {
        CombatantObservation? observed = observation.Combatants.FirstOrDefault(member => member.Id == id);
        if (observed?.FormId is string transformedId
            && rules.Find(DefinitionTypes.Character, transformedId, out _) is Definition form)
        {
            return FigureFor(rules, set, form);
        }

        Definition? kind = observed?.DefinitionId is string definitionId
            ? rules.Find(DefinitionTypes.Character, definitionId, out _)
            : LiveKind(rules, pending, id);
        if (observed is { Identified: false } && kind is not null && rules.UnknownFigures.TryGetValue(kind, out Definition? unknownSheet))
        {
            float unknownScale = rules.FigureCombatScales.TryGetValue(kind, out float ucs) ? ucs : 1f;
            return new CombatLook(rules, set, unknownSheet, NoWardrobe, CombatScale: unknownScale);
        }

        PendingCombatantSource? source = pending.Participants.FirstOrDefault(participant => participant.Id == id);
        if (source?.Id is string characterId
            && state.Characters.AllCharacters.Find(characterId) is Character character
            && CharacterFigure.Dress(rules, character) is FigureDress dress)
        {
            IReadOnlyDictionary<string, SheetAnimationClip>? anims = null;
            if (character.Class is Definition cls && rules.FigureAnimations.TryGetValue(cls, out IReadOnlyDictionary<string, SheetAnimationClip>? clsAnims))
            {
                anims = clsAnims;
            }

            if (character.Template is Definition tpl && rules.FigureAnimations.TryGetValue(tpl, out IReadOnlyDictionary<string, SheetAnimationClip>? tplAnims))
            {
                anims = tplAnims;
            }

            if (kind is not null && rules.FigureAnimations.TryGetValue(kind, out IReadOnlyDictionary<string, SheetAnimationClip>? charAnims))
            {
                anims = charAnims;
            }

            Definition? sheetSubject = CharacterFigure.FigureSubjectOf(rules, character);
            float combatScale = sheetSubject is not null && rules.FigureCombatScales.TryGetValue(sheetSubject, out float resolvedScale)
                ? resolvedScale
                : 1f;

            return new CombatLook(rules, set, dress.Sheet, dress.Params, dress.MountedAttachments, dress.Colors, anims, combatScale);
        }

        return kind is null ? null : FigureFor(rules, set, kind);
    }

    private static Definition? LiveKind(RuleSet rules, PendingCombatState pending, string id)
    {
        for (int index = 0; index < pending.Participants.Count; index++)
        {
            PendingCombatantSource source = pending.Participants[index];
            if (source.Id != id || index >= pending.Members.Count)
            {
                continue;
            }

            PendingFightMember member = pending.Members[index];
            if (member.DefinitionId is string template)
            {
                return rules.Find(DefinitionTypes.Character, template, out _);
            }

            if (member.ClassId is string characterClass)
            {
                return rules.Find(DefinitionTypes.Class, characterClass, out _);
            }
        }

        return null;
    }

    /// <summary>The area's wall set floor, which combat in the area stands on.</summary>
    private (Material Material, UvRect Frame)? Floor(RuleSet rules, ModuleSet set, CampaignState state, Definition area)
    {
        if (AreaPresentation.EffectiveWallSet(rules, state, area) is not Definition wallSet)
        {
            return null;
        }

        Dictionary<string, UvRect> frames = SceneArt.Regions(wallSet, rules.ImageSizes[wallSet]);
        return frames.TryGetValue("floor", out UvRect floor) && _art.ArtFor(set, wallSet) is SceneArt.Art art ? (art.GetOpaqueMaterial(_engine.Graphics), floor) : null;
    }

    /// <summary>The area's wall and cap frames for perimeter walls around an orthographic tactical arena.</summary>
    private (Material Material, UvRect Wall, UvRect? Cap)? RoomWalls(RuleSet rules, ModuleSet set, CampaignState state, Definition area)
    {
        if (AreaPresentation.EffectiveWallSet(rules, state, area) is not Definition wallSet)
        {
            return null;
        }

        Dictionary<string, UvRect> frames = SceneArt.Regions(wallSet, rules.ImageSizes[wallSet]);
        if (!frames.TryGetValue("wall", out UvRect wall) || _art.ArtFor(set, wallSet) is not SceneArt.Art art)
        {
            return null;
        }

        UvRect? cap = frames.TryGetValue("ceiling", out UvRect ceiling) ? ceiling : null;
        return (art.Material, wall, cap);
    }

    /// <summary>Stage backdrop for first-person and side-view combat: event picture, else cell backdrop, else combat event's cell backdrop, else area wall tile.</summary>
    private (Material Material, UvRect Frame, bool Tile)? CombatBackdrop(RuleSet rules, ModuleSet set, CampaignState state, Definition? combatEvent)
    {
        Definition? picture = combatEvent is not null && combatEvent.Json.TryGetProperty("picture", out _)
            ? rules.Reference(combatEvent, "$.picture")
            : Backdrop(rules, state) ?? (combatEvent is null ? null : EventCellBackdrop(rules, state.Area, combatEvent));
        Definition? still = picture is null ? null : rules.PictureStill(picture);
        if (still is not null && Media.MediaOf(still) == "image" && _art.ArtFor(set, still) is SceneArt.Art pictureArt)
        {
            return (pictureArt.Material, new UvRect(0, 0, 1, 1), false);
        }

        if (AreaPresentation.EffectiveWallSet(rules, state, state.Area) is Definition wallSet)
        {
            Dictionary<string, UvRect> frames = SceneArt.Regions(wallSet, rules.ImageSizes[wallSet]);
            if (frames.TryGetValue("wall", out UvRect wall) && _art.ArtFor(set, wallSet) is SceneArt.Art wallArt)
            {
                return (wallArt.Material, wall, true);
            }
        }

        return null;
    }

    private static Definition? EventCellBackdrop(RuleSet rules, Definition area, Definition combatEvent)
    {
        if (!area.Json.TryGetProperty("cells", out JsonElement cells))
        {
            return null;
        }

        int index = 0;
        foreach (JsonElement cell in cells.EnumerateArray())
        {
            if (cell.TryGetProperty("backdrop", out _)
                && cell.TryGetProperty("event", out _)
                && rules.Reference(area, $"$.cells[{index}].event").QualifiedId == combatEvent.QualifiedId)
            {
                return rules.Reference(area, $"$.cells[{index}].backdrop");
            }

            index++;
        }

        return null;
    }

    /// <summary>A cell's prop or area object: its figure, and the cell whose condition hides it.</summary>
    private sealed record Prop(IFigure Figure, int CellIndex, int X, int Y, bool IsAreaObject = false, string? ObjectId = null, int Width = 1, int Height = 1, string? SaveKey = null)
    {
        public double ElapsedMs { get; set; }
    }

    private sealed record DynamicPropVisual(string SpriteId, IFigure Figure);

    private sealed record InteractableVisual(
        string SpriteKey,
        WorldInteraction.InteractableVisualKind Kind,
        IFigure? Figure,
        float FigureScale,
        ulong ObjectId,
        Appearance? Appearance)
    {
        public Vector3 BasePosition { get; set; }

        public float? YawDegrees { get; set; }

        public float SpinSpeedDegrees { get; set; }

        public float BobAmplitude { get; set; }

        public float MeshScale { get; set; } = 1f;

        public bool Animated => SpinSpeedDegrees != 0f || BobAmplitude > 0f;
    }

    /// <summary>Someone on the map: the figure they show now, and the asset it was made from (their look can change).</summary>
    private sealed record ActorVisual(string Id, Definition Sprite, IFigure Figure, bool Overhead, bool Shown, bool Down);
}

internal readonly record struct SceneStreamingStats(
    int ResidentPlaceMeshSectors,
    int TotalPlaceMeshSectors,
    int DrawnPlaceMeshParts,
    int VisiblePlaceMeshParts,
    int ResidentPrefabSectors,
    int ActivePrefabInstances,
    int ActiveActorFigures,
    int ActiveTacticalFigures,
    int LoadedTerrainHeightPages,
    int LoadedTerrainGroundPages);
