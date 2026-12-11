using System.Numerics;
using System.Text.Json;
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

    private static readonly Color DefaultBackgroundColor = new(0.004f, 0.004f, 0.008f, 1);
    private const double EyeHeight = 0.5;
    private const double FieldOfView = 70;
    private const double OverheadPitch = 72;
    // Smooth step and turn transitions over 5 ticks (~165ms at 30 Hz).
    private const int CameraTweenSteps = 5;
    private static readonly IReadOnlyDictionary<string, int> NoWardrobe = new Dictionary<string, int>();

    /// <summary>The UI anchor the camera follows: the DOM's view panel.</summary>
    public const string ViewAnchor = "hero";

    private readonly IEngineContext _engine;
    private readonly ModuleLibrary _library;
    private readonly SceneIds _ids = new();
    private readonly SceneArt _art;
    private readonly SceneRenderers _renderers;
    private readonly ulong _backdropObject;
    private readonly ulong _horizonObject;
    // What an area shows is numbered from the start of these blocks each step, so the same things keep their IDs.
    private readonly IdBlock _projectileIds;
    private readonly IdBlock _plateIds;
    private readonly IdBlock _floorItemIds;
    private readonly ulong _hemisphereLightId;
    private readonly ulong _torchLightId;
    private readonly Camera _camera;
    private readonly Material _plain;
    private readonly Material _partyProjectileMaterial;
    private readonly Material _hostileProjectileMaterial;
    private readonly Material _floorItemMaterial;
    private readonly Material _plateMaterial;
    private readonly Material _platePressedMaterial;
    private readonly MeshResource _partyProjectileMesh;
    private readonly MeshResource _hostileProjectileMesh;
    private readonly MeshResource _floorItemMesh;
    private readonly MeshResource _plateMesh;
    private readonly MeshResource _platePressedMesh;
    private readonly Appearance _partyProjectileAppearance;
    private readonly Appearance _hostileProjectileAppearance;
    private readonly Appearance _floorItemAppearance;
    private readonly Appearance _plateAppearance;
    private readonly Appearance _platePressedAppearance;
    private readonly Light _hemisphereLight;
    private readonly Light _torchLight;
    private readonly CombatScene _combat;
    private readonly Paperdoll _paperdoll;
    private bool _showingPaperdoll;
    private readonly List<IDisposable> _retired = [];
    private readonly List<Prop> _props = [];
    private readonly List<ActorVisual> _actors = [];
    private bool _showingCombat;
    private ulong? _viewRevision;
    private bool _showingArea;
    private bool _showingOverhead;
    private bool _isDark;
    private bool _firstPersonDaylight;
    private string? _lightKey;
    private string? _skyKey;
    private bool _overheadTorchEnabled;
    private Vector3 _overheadTorchColor = new(1.0f, 0.80f, 0.54f);
    private float _overheadTorchIntensity = 1.9f;
    private float _overheadTorchRange = 7.0f;
    private AreaLayout? _overheadLayout;
    private IAreaRenderer? _areaRenderer;
    private string? _areaKey;
    private string? _figuresKey;
    private string? _horizonKey;
    private string? _cameraAreaId;
    private Vector3 _cameraFrom;
    private Vector3 _cameraTo;
    private double _yawFrom;
    private double _yawTo;
    private int _cameraTweenStep;
    private bool _hasCameraPose;
    private MeshResource? _horizonMesh;
    private Appearance? _horizon;
    private Material? _horizonMaterial;
    private IFigure? _partyLeader;
    private string? _partyLeaderKey;
    private bool _partyLeaderFacingRight = true;
    private Facing _partyLeaderFacing = Facing.South;
    private Definition? _shownPicture;
    private SpritePlayback? _picturePlayback;
    private readonly PlaybackFrames _frames;
    private readonly EnvironmentalFx _fx;
    private readonly FxPreviewStage _fxPreview;
    private readonly VignettePlayer _vignette;
    private readonly PrefabRenderer _prefabs;
    private readonly AttachmentHost _attachmentHost;
    private readonly CombatChoreography _combatChoreography;
    private readonly SocketAttachments _partyLeaderAttachments;
    private GameSession? _activeSession;
    private AppearanceFact[] _published = [];
    private MeshJointAttachment[] _publishedAttachments = [];
    private HashSet<ulong> _publishedIds = [];

    /// <param name="renderers">The renderers to draw with, by kind; the built-in ones without it. They must match the domains the library loads modules with.</param>
    public SceneView(IEngineContext engine, ModuleLibrary library, RendererRegistry? renderers = null)
    {
        renderers ??= RendererRegistry.BuiltIn();
        renderers.CheckAgainst(library.Domains);
        _engine = engine;
        _library = library;
        _art = new SceneArt(engine, library);
        _renderers = renderers.Open(new SceneServices(engine, _ids, _art));
        _backdropObject = _ids.Objects.Take();
        _horizonObject = _ids.Objects.Take();
        _projectileIds = _ids.Objects.Reserve(10_000);
        _plateIds = _ids.Objects.Reserve(10_000);
        _floorItemIds = _ids.Objects.Reserve(10_000);
        _hemisphereLightId = _ids.Lights.Take();
        _torchLightId = _ids.Lights.Take();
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
        _partyProjectileMesh = CreateProjectileBoltMesh(engine.Graphics, _partyProjectileMaterial);
        _hostileProjectileMesh = CreateProjectileBoltMesh(engine.Graphics, _hostileProjectileMaterial);
        _floorItemMesh = BoxMesh.Create(engine.Graphics, _floorItemMaterial);
        _plateMesh = BoxMesh.Create(engine.Graphics, _plateMaterial);
        _platePressedMesh = BoxMesh.Create(engine.Graphics, _platePressedMaterial);
        _partyProjectileAppearance = engine.Graphics.CreateMeshAppearance(_partyProjectileMesh);
        _hostileProjectileAppearance = engine.Graphics.CreateMeshAppearance(_hostileProjectileMesh);
        _floorItemAppearance = engine.Graphics.CreateMeshAppearance(_floorItemMesh);
        _plateAppearance = engine.Graphics.CreateMeshAppearance(_plateMesh);
        _platePressedAppearance = engine.Graphics.CreateMeshAppearance(_platePressedMesh);
        // Hemisphere lighting illuminates both upward-facing floors and downward-facing dungeon ceilings.
        _hemisphereLight = engine.Graphics.CreateLight(new LightRequest(
            _hemisphereLightId,
            false,
            0,
            new LightDescriptor(
                LightKind.Hemisphere,
                new Vector3(0.86f, 0.82f, 0.76f),
                0.65f,
                true,
                Vector3.Zero,
                -Vector3.UnitY,
                false,
                0,
                0,
                0,
                0,
                LightShadowIntent.Disabled,
                0,
                0,
                false,
                new Vector3(0.76f, 0.68f, 0.60f))));
        _torchLight = engine.Graphics.CreateLight(TorchRequest(_torchLightId, false, Vector3.Zero));
        _frames = new PlaybackFrames(engine.Graphics);
        _fx = new EnvironmentalFx(engine, _ids);
        _fxPreview = new FxPreviewStage(engine, _ids, _fx);
        _vignette = new VignettePlayer(engine, _ids, _fx);
        _prefabs = new PrefabRenderer(engine, _ids, library, _fx, _art.SpriteArtOf, _art.TextureFor);
        _attachmentHost = new AttachmentHost(engine, library, _fx, _art.TextureFor);
        _combatChoreography = new CombatChoreography(
            engine,
            _ids,
            _fx,
            _art.TextureFor,
            (set, sound) => _activeSession?.EnqueueSfx(set, sound));
        _combat = new CombatScene(engine.Graphics, _ids, _plain, _renderers, _attachmentHost, _combatChoreography);
        _paperdoll = new Paperdoll(engine, _renderers, _attachmentHost);
        _partyLeaderAttachments = new SocketAttachments(_attachmentHost, _ids);
    }

    internal CombatChoreography CombatChoreography => _combatChoreography;

    internal PrefabRenderer Prefabs => _prefabs;

    internal VignettePlayer Vignette => _vignette;

    internal FxPreviewStage FxPreview => _fxPreview;

    internal RenderResource? PreviewTextureFor(ModuleSet set, Definition asset) => _art.TextureFor(set, asset);

    /// <summary>Opens the product's <c>vdtm.wgsl</c> shader early so worker compilation begins before the first fight.</summary>
    public void PrewarmVdtmShader()
    {
        _ = _art.VdtmShader;
    }

    /// <summary>Shows the session: the area around the party while playing, the fight on the combat screen, nothing otherwise.</summary>
    public void Show(GameSession session)
    {
        _activeSession = session;
        List<AppearanceFact> facts = [];
        List<MeshJointAttachment> jointAttachments = [];
        bool paperdoll = false;
        _showingCombat = false;
        _showingArea = false;
        _showingOverhead = false;
        _overheadLayout = null;
        if (_fxPreview.IsActive)
        {
            _fx.Clear();
            _prefabs.Clear();
            _combat.Leave();
            if (_showingPaperdoll)
            {
                _showingPaperdoll = false;
                _engine.CameraView.SetActiveCamera(_camera);
                _paperdoll.Hide();
            }

            ApplyLighting(false, null);
            ApplySky(false, true, new AreaSky(false, null, null), null, facts);
            _firstPersonDaylight = false;
            _overheadTorchEnabled = false;
            RetireHorizon();
            StopPicture();
            _vignette.Stop();
            RetirePartyLeader();
            UpdateTorch(false, Vector3.Zero);
            _hasCameraPose = false;
            _cameraAreaId = null;

            _fxPreview.Show(_camera, facts);
            PublishScene(facts, jointAttachments);
            _frames.Published();
            _combat.ReleaseRetired();
            _fx.ReleaseRetired();
            _fxPreview.ReleaseRetired();
            _vignette.ReleaseRetired();
            _prefabs.ReleaseRetired();
            _paperdoll.ReleaseRetired();
            _partyLeaderAttachments.ReleaseRetired();
            ReleaseRetired();
            return;
        }

        if (session.Runner is CampaignRunner runner && session.Set is not null && session.Rules is RuleSet rules)
        {
            CampaignState state = runner.State;
            if (session.Screen == Screen.Combat && session.Combat is CombatObservation live && session.CombatMetadata is PendingCombatState pending)
            {
                _showingCombat = true;
                RustyTales.Core.Grids.ProjectedBattlefield? projected = runner.ProjectedBattlefieldFor(pending);
                CombatField? field = CombatField.ForPending(rules, pending, projected);
                string presentation = session.CombatPresentation(pending.Combat);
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
                    Floor(rules, session.Set, state.Area),
                    CombatBackdrop(rules, session.Set, state, pending.Event),
                    RoomWalls(rules, session.Set, state.Area),
                    facts,
                    tiledFloor,
                    jointAttachments,
                    rules,
                    session.Set);
                FitCombatCamera(force: true);
            }
            else if (session.Screen == Screen.Play)
            {
                _showingArea = true;
                bool dark = runner.IsDarkAtParty();
                AreaLighting lighting = runner.EvaluateLighting(state.Area);
                AreaSky sky = runner.EvaluateSky(state.Area);
                ApplyLighting(dark, lighting);
                bool isOverhead = AutoTiler.ViewOf(state.Area) == "overhead" && rules.AreaTilemaps.ContainsKey(state.Area);
                _showingOverhead = isOverhead;
                _firstPersonDaylight = !isOverhead && sky.HasSky && !dark && (!lighting.HasLighting || lighting.Ambient >= 0.7f);

                ApplySky(dark, isOverhead, sky, runner.PlayerMap(state.Area), facts);
                SceneFacts scene = new(facts, jointAttachments);
                AreaLayout layout = ShowArea(new AreaScene(rules, session.Set, runner, state.Area, isOverhead ? AreaViewMode.Overhead : AreaViewMode.FirstPerson, dark, lighting), scene);
                _overheadLayout = isOverhead ? layout : null;
                ShowProps(runner, state.Area, scene, dark, lighting);
                _prefabs.Sync(rules, session.Set, runner, state.Area, dark, lighting, isOverhead, facts);
                ShowPlates(runner, state.Area, facts, dark, isOverhead, lighting);
                ShowFloorItems(runner, state.Area, facts, dark, isOverhead, lighting);
                ShowActors(rules, session.Set, runner, state, scene, dark, lighting);
                ShowProjectiles(runner, state.Area, facts, dark, isOverhead, lighting);
                if (isOverhead)
                {
                    SetOverheadCamera(state.Area.QualifiedId, new Vector3(state.X + 0.5f, 0f, state.Y + 0.5f), state.Facing);
                    ConfigureOverheadTorch(dark, lighting, CurrentCameraEye());
                    ShowPartyLeader(rules, session.Set, runner, state, facts, jointAttachments);
                    FitOverheadCamera(force: true);
                }
                else
                {
                    _overheadTorchEnabled = false;
                    RetirePartyLeader();
                    SetFirstPersonCamera(state.Area.QualifiedId, new Vector3(state.X + 0.5f, (float)EyeHeight, state.Y + 0.5f), (int)state.Facing * 90);
                }

                // The inventory covers the view with the member's paperdoll; the picture would draw over it.
                if (session.InventoryMember is int member)
                {
                    paperdoll = true;
                    Character character = state.Party[member];
                    CombatLook? look = CharacterFigure.Dress(rules, character) is FigureDress dress
                        ? new CombatLook(rules, session.Set, dress.Sheet, dress.Params, dress.MountedAttachments)
                        : null;
                    _paperdoll.Show(look, facts, jointAttachments);
                }

                if (!paperdoll)
                {
                    _fx.Show(rules, session.Set, runner, state.Area, _areaKey ?? state.Area.QualifiedId, _art.TextureFor, dark, lighting, facts);
                }
                else
                {
                    _fx.Clear();
                }

                // An event's picture covers the view until the party moves; otherwise the cell's backdrop shows.
                Definition? shown = paperdoll ? null : state.Picture ?? Backdrop(rules, state);
                if (shown is not null && shown.Type == DefinitionTypes.Vignette)
                {
                    StopPicture();
                    _vignette.Show(rules, session.Set, shown, _art.TextureFor, facts);
                }
                else
                {
                    _vignette.Stop();
                    if (shown is not null && _art.PictureOf(rules, session.Set, shown) is PictureArt picture)
                    {
                        if (shown != _shownPicture)
                        {
                            StopPicture();
                            _shownPicture = shown;
                            _picturePlayback = picture.Play();
                        }

                        facts.Add(new AppearanceFact(_backdropObject, false, 0, Placed, picture.Sprite, true, RenderLayer.Ui));
                    }
                    else
                    {
                        StopPicture();
                    }
                }
            }
        }

        if (!_showingArea)
        {
            _fx.Clear();
            _prefabs.Clear();
        }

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
            ApplyLighting(false, null);
            ApplySky(false, true, new AreaSky(false, null, null), null, facts);
            _firstPersonDaylight = false;
            _overheadTorchEnabled = false;
            RetireHorizon();
            StopPicture();
            _vignette.Stop();
            RetirePartyLeader();
            UpdateTorch(false, Vector3.Zero);
            _hasCameraPose = false;
            _cameraAreaId = null;
        }

        PublishScene(facts, jointAttachments);
        _frames.Published();
        _combat.ReleaseRetired();
        _fx.ReleaseRetired();
        _vignette.ReleaseRetired();
        _prefabs.ReleaseRetired();
        _paperdoll.ReleaseRetired();
        _partyLeaderAttachments.ReleaseRetired();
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
    /// Fits the combat camera, steps first-person camera transitions and advances animations; call in every update.
    /// The renderer shows a playback's frame as of the latest snapshot, so when any frame changes
    /// the same snapshot is published again.
    /// </summary>
    public void Tick()
    {
        if (_fxPreview.IsActive)
        {
            _fxPreview.Tick(_frames);
            return;
        }

        bool changed = false;
        bool rebuildCombat = false;
        if (_showingCombat)
        {
            changed |= _combat.Tick(_frames, out rebuildCombat);
            changed |= FitCombatCamera(force: _combat.NeedsCameraShakeUpdate);
        }

        if (_showingPaperdoll)
        {
            changed |= _paperdoll.Tick(_frames);
        }

        if (_showingArea)
        {
            if (_showingOverhead)
            {
                changed |= StepOverheadCamera();
                changed |= FitOverheadCamera();
                if (_partyLeader is IFigure leader)
                {
                    changed |= leader.Tick(_frames);
                }
            }
            else
            {
                StepFirstPersonCamera();
            }

            if (_picturePlayback is SpritePlayback picture)
            {
                changed |= _frames.Advance(picture);
            }

            if (_vignette.IsActive)
            {
                changed |= _vignette.Tick(_frames);
            }

            changed |= _areaRenderer?.Tick(_frames) == true;
            foreach (Prop prop in _props)
            {
                changed |= prop.Figure.Tick(_frames);
            }

            foreach (ActorVisual actor in _actors)
            {
                changed |= actor.Figure.Tick(_frames);
            }

            if (!_showingPaperdoll)
            {
                changed |= _fx.Tick(_frames);
                changed |= _prefabs.Tick(_frames);
                if (_showingOverhead)
                {
                    changed |= _partyLeaderAttachments.Tick(_frames, _partyLeader, visible: true);
                }
            }
        }

        if (rebuildCombat)
        {
            List<AppearanceFact> facts = [];
            List<MeshJointAttachment> jointAttachments = [];
            _combat.RebuildFacts(facts, jointAttachments);
            PublishScene(facts, jointAttachments);
            _frames.Published();
            _combat.ReleaseRetired();
        }
        else if (changed)
        {
            _engine.Graphics.PublishChanges(new AppearanceChangesRequest(_published, Array.Empty<ulong>(), _publishedAttachments));
        }
    }

    /// <summary>Smoothly eases adjacent first-person steps and turns; snaps on area changes or teleports.</summary>
    private void SetFirstPersonCamera(string areaId, Vector3 targetEye, double targetYaw)
    {
        if (!_hasCameraPose || _cameraAreaId != areaId || Vector3.Distance(CurrentCameraEye(), targetEye) > 1.5f)
        {
            _cameraAreaId = areaId;
            _cameraFrom = targetEye;
            _cameraTo = targetEye;
            _yawFrom = targetYaw;
            _yawTo = targetYaw;
            _cameraTweenStep = CameraTweenSteps;
            _hasCameraPose = true;
            _engine.CameraView.UpdateCamera(new CameraUpdateRequest(_camera, Camera(new CameraPose(targetEye, 0, targetYaw))));
            UpdateTorch(true, targetEye);
            return;
        }

        Vector3 currentEye = CurrentCameraEye();
        double currentYaw = CurrentCameraYaw();
        if (Vector3.DistanceSquared(currentEye, targetEye) < 1e-6f && Math.Abs(ShortestAngleDelta(currentYaw, targetYaw)) < 1e-4)
        {
            UpdateTorch(true, currentEye);
            return;
        }

        _cameraFrom = currentEye;
        _cameraTo = targetEye;
        _yawFrom = currentYaw;
        _yawTo = currentYaw + ShortestAngleDelta(currentYaw, targetYaw);
        _cameraTweenStep = 0;
    }

    private void StepFirstPersonCamera()
    {
        if (!_hasCameraPose || _cameraTweenStep >= CameraTweenSteps)
        {
            return;
        }

        _cameraTweenStep++;
        Vector3 eye = CurrentCameraEye();
        _engine.CameraView.UpdateCamera(new CameraUpdateRequest(_camera, Camera(new CameraPose(eye, 0, CurrentCameraYaw()))));
        UpdateTorch(true, eye);
    }

    private void SetOverheadCamera(string areaId, Vector3 targetGround, Facing facing)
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

        if (!_hasCameraPose || _cameraAreaId != areaId || Vector3.Distance(CurrentCameraEye(), targetGround) > 1.6f)
        {
            _cameraAreaId = areaId;
            _cameraFrom = targetGround;
            _cameraTo = targetGround;
            _yawFrom = 0;
            _yawTo = 0;
            _cameraTweenStep = CameraTweenSteps;
            _hasCameraPose = true;
            return;
        }

        Vector3 current = CurrentCameraEye();
        if (Vector3.DistanceSquared(current, targetGround) < 1e-6f)
        {
            return;
        }

        _cameraFrom = current;
        _cameraTo = targetGround;
        _cameraTweenStep = 0;
    }

    private bool StepOverheadCamera()
    {
        if (!_hasCameraPose || _cameraTweenStep >= CameraTweenSteps)
        {
            if (_partyLeader is { Solid: true } resting)
            {
                resting.Play("idle", loop: true);
            }

            return false;
        }

        _cameraTweenStep++;
        FitOverheadCamera(force: true);
        Vector3 spot = CurrentCameraEye();
        if (_overheadTorchEnabled)
        {
            UpdateOverheadTorchPosition(spot);
        }

        if (_partyLeader is not IFigure leader)
        {
            return false;
        }

        // A solid leader walks while the party moves and stands idle when it stops.
        if (leader.Solid)
        {
            leader.Play(_cameraTweenStep < CameraTweenSteps && leader.HasAnimation("walk") ? "walk" : "idle", loop: true);
        }

        leader.Place(PartyLeaderPose(spot, leader));
        SceneFacts moved = new();
        leader.Emit(true, moved);
        bool updated = false;
        foreach (AppearanceFact fact in moved.Appearances)
        {
            for (int i = 0; i < _published.Length; i++)
            {
                if (_published[i].ObjectId == fact.ObjectId)
                {
                    _published[i] = _published[i] with { Transform = fact.Transform };
                    updated = true;
                }
            }
        }

        return updated;
    }

    private bool FitOverheadCamera(bool force = false)
    {
        if (_overheadLayout is not AreaLayout tilemap)
        {
            return false;
        }

        CameraViewportAnchorReadout anchor = _engine.CameraView.ReadViewportAnchor(new(ViewAnchor));
        CameraSurfaceReadout surface = _engine.CameraView.ReadSurface();
        if (!force && _viewRevision == anchor.Revision)
        {
            return false;
        }

        _viewRevision = anchor.Revision;
        double width = (anchor.Reported ? anchor.Width : 1) * surface.CssWidth;
        double height = (anchor.Reported ? anchor.Height : 1) * surface.CssHeight;
        double aspect = Math.Max(0.4, width > 0 && height > 0 ? width / height : 16.0 / 9.0);

        double pitchRad = OverheadPitch * Math.PI / 180.0;
        double sinP = Math.Sin(pitchRad);
        double cosP = Math.Cos(pitchRad);

        double visibleTilesY = tilemap.OverheadZoom ?? Math.Clamp(tilemap.Height + 0.6, 6.5, 13.0);
        double orthoH = visibleTilesY * sinP;
        double orthoW = orthoH * aspect;
        double visibleTilesX = orthoW;

        Vector3 focus = CurrentCameraEye();
        float cx = tilemap.Width <= visibleTilesX
            ? tilemap.Width / 2f
            : Math.Clamp(focus.X, (float)(visibleTilesX / 2.0), (float)(tilemap.Width - (visibleTilesX / 2.0)));
        float cz = tilemap.Height <= visibleTilesY
            ? tilemap.Height / 2f
            : Math.Clamp(focus.Z, (float)(visibleTilesY / 2.0), (float)(tilemap.Height - (visibleTilesY / 2.0)));

        Vector3 forward = new(0f, (float)-sinP, (float)-cosP);
        Vector3 target = new(cx, 0f, cz);
        CameraPose pose = new(target - (forward * 18f), -OverheadPitch, 0);
        _engine.CameraView.UpdateCamera(new CameraUpdateRequest(_camera, OrthographicCamera(pose, orthoH)));
        return false;
    }

    private void ShowPartyLeader(RuleSet rules, ModuleSet set, CampaignRunner runner, CampaignState state, List<AppearanceFact> facts, List<MeshJointAttachment> jointAttachments)
    {
        Definition? overrideSheet = runner.ActivePartySprite();
        FigureDress? dress = overrideSheet is null && state.Party.FirstOrDefault() is Character leader
            ? CharacterFigure.Dress(rules, leader)
            : null;
        Definition? sheet = overrideSheet ?? dress?.Sheet;
        IReadOnlyDictionary<string, int> held = dress?.Params ?? NoWardrobe;

        string key = sheet is not null ? $"sprite:{sheet.QualifiedId}" : "fallback:party_leader";
        if (_partyLeaderKey != key)
        {
            RetirePartyLeader();
            _partyLeaderKey = key;
            _partyLeader = (sheet is null ? null : _renderers.CreateFigure(new FigureRequest(rules, set, sheet, held, FigureBillboard.Facing)))
                ?? new BoxFigure(_engine.Graphics, _ids.Objects.Take(), new Color(0.28f, 0.55f, 0.92f, 1f), new Vector3(0.42f, 0.72f, 0.42f));
            _partyLeader.Play("idle", loop: true);
        }
        else
        {
            _partyLeader!.Wear(held, _retired);
        }

        _partyLeaderAttachments.Sync(rules, set, dress?.MountedAttachments);

        SceneFacts scene = new(facts, jointAttachments);
        _partyLeader.Place(PartyLeaderPose(CurrentCameraEye(), _partyLeader));
        _partyLeader.Emit(true, scene);
        _partyLeaderAttachments.EmitFacts(_partyLeader, _partyLeaderFacingRight, true, scene);
    }

    /// <summary>Where the overhead party token stands over <paramref name="spot"/>: a solid figure turned to the party's facing, a flat one flipped to its last east or west.</summary>
    private FigurePose PartyLeaderPose(Vector3 spot, IFigure leader)
    {
        if (leader.Solid)
        {
            float yaw = _partyLeaderFacing switch
            {
                Facing.East => MathF.PI * 0.5f,
                Facing.North => MathF.PI,
                Facing.West => -MathF.PI * 0.5f,
                _ => 0f,
            };
            return new FigurePose(new Vector3(spot.X, 0.02f, spot.Z), yaw, _partyLeaderFacingRight);
        }

        // Lifted a hair off the tiles, so it never fights the ground for depth.
        return new FigurePose(new Vector3(spot.X, 0.04f, spot.Z), 0f, _partyLeaderFacingRight);
    }

    private void RetirePartyLeader()
    {
        _partyLeaderAttachments.Clear();
        _partyLeader?.Retire(_retired);
        _partyLeader = null;
        _partyLeaderKey = null;
    }

    private void ApplyLighting(bool dark, AreaLighting? lighting)
    {
        _isDark = dark;
        float intensity;
        float exposure;
        Vector3 skyColor;
        Vector3 groundColor;
        if (dark)
        {
            intensity = 0.02f;
            exposure = 1.0f;
            skyColor = new Vector3(0.86f, 0.82f, 0.76f);
            groundColor = new Vector3(0.76f, 0.68f, 0.60f);
        }
        else if (lighting is { HasLighting: true })
        {
            float clamped = Math.Clamp(lighting.Ambient, 0f, 1f);
            intensity = 0.02f + (MathF.Pow(clamped, 1.6f) * 0.63f);
            exposure = 0.14f + (clamped * 0.86f);
            if (TryParseHexColor(lighting.Tint, out Vector3 tint))
            {
                skyColor = tint;
                groundColor = tint * 0.85f;
            }
            else
            {
                skyColor = new Vector3(0.86f, 0.82f, 0.76f);
                groundColor = new Vector3(0.76f, 0.68f, 0.60f);
            }
        }
        else
        {
            intensity = 0.65f;
            exposure = 1.0f;
            skyColor = new Vector3(0.86f, 0.82f, 0.76f);
            groundColor = new Vector3(0.76f, 0.68f, 0.60f);
        }

        string key = $"{intensity:F3}|{exposure:F3}|{skyColor.X:F3},{skyColor.Y:F3},{skyColor.Z:F3}|{groundColor.X:F3},{groundColor.Y:F3},{groundColor.Z:F3}";
        if (key == _lightKey)
        {
            return;
        }

        _lightKey = key;
        _engine.CameraView.SetToneMapping(new ToneMappingRequest(ToneMappingOperator.None, exposure));
        _engine.Graphics.UpdateLight(new LightUpdateRequest(_hemisphereLight, new LightRequest(
            _hemisphereLightId,
            false,
            0,
            new LightDescriptor(
                LightKind.Hemisphere,
                skyColor,
                intensity,
                true,
                Vector3.Zero,
                -Vector3.UnitY,
                false,
                0,
                0,
                0,
                0,
                LightShadowIntent.Disabled,
                0,
                0,
                false,
                groundColor))));
    }

    private void ConfigureOverheadTorch(bool dark, AreaLighting lighting, Vector3 spot)
    {
        if (dark || !lighting.HasLighting || !lighting.HasTorch)
        {
            _overheadTorchEnabled = false;
            UpdateTorch(false, Vector3.Zero);
            return;
        }

        _overheadTorchEnabled = true;
        _overheadTorchColor = new Vector3(1.0f, 0.70f, 0.28f);
        _overheadTorchIntensity = Math.Clamp(((1f - lighting.Ambient) * 14.0f) + 1.5f, 1.5f, 15.0f);
        _overheadTorchRange = lighting.EffectiveRadius > 0
            ? Math.Max(3.5f, (lighting.EffectiveRadius * 1.45f) + 1.0f)
            : 7.5f;

        UpdateOverheadTorchPosition(spot);
    }

    private void UpdateOverheadTorchPosition(Vector3 spot)
    {
        Vector3 position = new(spot.X, 1.9f, spot.Z);
        _engine.Graphics.UpdateLight(new LightUpdateRequest(_torchLight, new LightRequest(
            _torchLightId,
            false,
            0,
            new LightDescriptor(
                LightKind.Point,
                _overheadTorchColor,
                _overheadTorchIntensity,
                true,
                position,
                -Vector3.UnitY,
                true,
                _overheadTorchRange,
                1.5f,
                0,
                0,
                LightShadowIntent.Disabled))));
    }

    private static bool TryParseHexColor(string? hex, out Vector3 rgb)
    {
        rgb = Vector3.One;
        if (string.IsNullOrWhiteSpace(hex) || hex[0] != '#')
        {
            return false;
        }

        string body = hex[1..];
        if (body.Length == 3
            && int.TryParse(body[0..1], System.Globalization.NumberStyles.HexNumber, null, out int r3)
            && int.TryParse(body[1..2], System.Globalization.NumberStyles.HexNumber, null, out int g3)
            && int.TryParse(body[2..3], System.Globalization.NumberStyles.HexNumber, null, out int b3))
        {
            rgb = new Vector3((r3 * 17) / 255f, (g3 * 17) / 255f, (b3 * 17) / 255f);
            return true;
        }

        if ((body.Length == 6 || body.Length == 8)
            && int.TryParse(body[0..2], System.Globalization.NumberStyles.HexNumber, null, out int r6)
            && int.TryParse(body[2..4], System.Globalization.NumberStyles.HexNumber, null, out int g6)
            && int.TryParse(body[4..6], System.Globalization.NumberStyles.HexNumber, null, out int b6))
        {
            rgb = new Vector3(r6 / 255f, g6 / 255f, b6 / 255f);
            return true;
        }

        return false;
    }

    private void ApplySky(bool dark, bool isOverhead, AreaSky sky, AreaMap? map, List<AppearanceFact> facts)
    {
        Vector3 skySrgb = default;
        bool openSky = !dark && !isOverhead && sky.HasSky && TryParseHexColor(sky.Color, out skySrgb);
        Color targetBg = openSky
            ? new Color(SrgbToLinear(skySrgb.X), SrgbToLinear(skySrgb.Y), SrgbToLinear(skySrgb.Z), 1f)
            : DefaultBackgroundColor;
        string bgKey = $"{targetBg.R:F4},{targetBg.G:F4},{targetBg.B:F4}";
        if (bgKey != _skyKey)
        {
            _skyKey = bgKey;
            _engine.CameraView.SetBackgroundColor(new SetBackgroundColorRequest(targetBg));
        }

        if (openSky && map is not null && TryParseHexColor(sky.Horizon, out Vector3 horizonSrgb))
        {
            Color horColor = new(SrgbToLinear(horizonSrgb.X), SrgbToLinear(horizonSrgb.Y), SrgbToLinear(horizonSrgb.Z), 1f);
            string hKey = $"{map.Width}x{map.Height}|{horColor.R:F4},{horColor.G:F4},{horColor.B:F4}";
            if (hKey != _horizonKey)
            {
                RetireHorizon();
                _horizonKey = hKey;
                AreaGeometry horGeo = AreaMesh.HorizonBand(map.Width, map.Height);
                _horizonMaterial = _engine.Graphics.CreateMaterial(new MaterialRequest(
                    horColor,
                    default,
                    1.0f,
                    new Color(1, 1, 1, 1),
                    Vector3.Zero,
                    0,
                    false) with { Unlit = true });
                _horizonMesh = _engine.Graphics.CreateMeshResource(new MeshResourceCreateRequest(
                    horGeo.Positions,
                    horGeo.Normals,
                    horGeo.Uvs,
                    horGeo.Indices,
                    horGeo.Groups.Select(group => new MeshGroup(group.Slot, group.Start, group.Count)).ToArray(),
                    horGeo.Groups.Select(group => new MeshMaterialBinding(group.Slot, _horizonMaterial)).ToArray()));
                _horizon = _engine.Graphics.CreateMeshAppearance(_horizonMesh);
            }

            if (_horizon is not null)
            {
                facts.Add(new AppearanceFact(_horizonObject, false, 0, Placed, _horizon, true, RenderLayer.Scene));
            }
        }
        else
        {
            RetireHorizon();
        }
    }

    private void RetireHorizon()
    {
        if (_horizon is not null)
        {
            _retired.Add(_horizon);
            _retired.Add(_horizonMesh!);
        }

        if (_horizonMaterial is not null)
        {
            _retired.Add(_horizonMaterial);
        }

        _horizon = null;
        _horizonMesh = null;
        _horizonMaterial = null;
        _horizonKey = null;
    }

    private static float SrgbToLinear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);

    private void UpdateTorch(bool enabled, Vector3 eye)
    {
        bool lit = enabled && !_isDark && !_firstPersonDaylight;
        Vector3 position = lit ? eye + new Vector3(0, 0.1f, 0) : Vector3.Zero;
        _engine.Graphics.UpdateLight(new LightUpdateRequest(_torchLight, TorchRequest(_torchLightId, lit, position)));
    }

    private static LightRequest TorchRequest(ulong torchLightId, bool enabled, Vector3 position)
    {
        return new LightRequest(
            torchLightId,
            false,
            0,
            new LightDescriptor(
                LightKind.Point,
                new Vector3(1.0f, 0.80f, 0.54f),
                1.9f,
                enabled,
                position,
                -Vector3.UnitZ,
                true,
                7.0f,
                1.4f,
                0,
                0,
                LightShadowIntent.Disabled));
    }

    private Vector3 CurrentCameraEye()
    {
        float eased = EaseOutCubic((float)_cameraTweenStep / CameraTweenSteps);
        return Vector3.Lerp(_cameraFrom, _cameraTo, eased);
    }

    private double CurrentCameraYaw()
    {
        double eased = EaseOutCubic((float)_cameraTweenStep / CameraTweenSteps);
        return _yawFrom + ((_yawTo - _yawFrom) * eased);
    }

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
        return true;
    }

    public void Dispose()
    {
        // Nothing may still be published when it is released.
        _engine.Graphics.PublishChanges(new AppearanceChangesRequest(Array.Empty<AppearanceFact>(), _publishedIds.ToArray(), Array.Empty<MeshJointAttachment>()));
        _publishedIds.Clear();
        _combat.Dispose();
        _combatChoreography.Dispose();
        _paperdoll.Dispose();
        _partyLeaderAttachments.Dispose();
        _prefabs.Dispose();
        _vignette.Dispose();
        _fxPreview.Dispose();
        _fx.Dispose();
        StopPicture();
        RetirePartyLeader();
        RetireAreaFigures();
        RetireHorizon();
        ReleaseRetired();
        _renderers.Dispose();
        _art.Dispose();
        _torchLight.Dispose();
        _hemisphereLight.Dispose();
        _partyProjectileAppearance.Dispose();
        _hostileProjectileAppearance.Dispose();
        _floorItemAppearance.Dispose();
        _plateAppearance.Dispose();
        _platePressedAppearance.Dispose();
        _partyProjectileMesh.Dispose();
        _hostileProjectileMesh.Dispose();
        _floorItemMesh.Dispose();
        _plateMesh.Dispose();
        _platePressedMesh.Dispose();
        _partyProjectileMaterial.Dispose();
        _hostileProjectileMaterial.Dispose();
        _floorItemMaterial.Dispose();
        _plateMaterial.Dispose();
        _platePressedMaterial.Dispose();
        _plain.Dispose();
        _camera.Dispose();
    }

    /// <summary>
    /// Draws the area with the renderer for its kind, and rebuilds its props
    /// and actors when the party enters another area (or its module reloads).
    /// </summary>
    private AreaLayout ShowArea(AreaScene area, SceneFacts facts)
    {
        IAreaRenderer renderer = _renderers.AreaFor(area.Area);
        if (renderer != _areaRenderer)
        {
            _areaRenderer?.Leave();
            _areaRenderer = renderer;
        }

        _areaKey = AreaBuildKey.Of(area.Set, area.Runner, area.Area);
        string figuresKey = $"{area.Area.QualifiedId}@{SceneArt.SourceOf(area.Set, area.Area).Identity}";
        if (figuresKey != _figuresKey)
        {
            RetireAreaFigures();
            _figuresKey = figuresKey;
            BuildProps(area.Rules, area.Set, area.Area, area.View == AreaViewMode.Overhead);
            BuildActors(area.Rules, area.Set, area.Area, area.View == AreaViewMode.Overhead);
        }

        return renderer.Show(area, facts);
    }

    /// <summary>A figure for an area's prop or actor: turned to the camera, and lifted a hair off the tiles from above.</summary>
    private IFigure? AreaFigure(RuleSet rules, ModuleSet set, Definition asset, bool overhead)
    {
        return _renderers.CreateFigure(new FigureRequest(rules, set, asset, NoWardrobe, overhead ? FigureBillboard.Facing : FigureBillboard.Upright));
    }

    /// <summary>Each cell's prop and each area object, standing at its cell's centre.</summary>
    private void BuildProps(RuleSet rules, ModuleSet set, Definition area, bool overhead)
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

                JsonElement at = cell.GetProperty("at");
                int cellX = at[0].GetInt32();
                int cellY = at[1].GetInt32();
                figure.Play("idle");
                figure.Place(new FigurePose(new Vector3(cellX + 0.5f, overhead ? 0.04f : 0f, cellY + 0.5f), 0f, figure.FacesRight));
                _props.Add(new Prop(figure, cellIndex, cellX, cellY));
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
                figure.Play("idle");
                figure.Place(new FigurePose(new Vector3(objX + 0.5f, overhead ? 0.05f : 0f, objY + 0.5f), 0f, figure.FacesRight));
                _props.Add(new Prop(figure, objectIndex, objX, objY, IsAreaObject: true));
            }
        }
    }

    private void ShowProps(CampaignRunner runner, Definition area, SceneFacts facts, bool dark, AreaLighting lighting)
    {
        foreach (Prop prop in _props)
        {
            bool visible = prop.IsAreaObject
                ? runner.IsObjectPropVisible(area, prop.CellIndex)
                : runner.IsCellPropVisible(area, prop.CellIndex);
            bool there = !dark && visible && runner.IsCellVisible(prop.X, prop.Y, lighting);
            prop.Figure.Emit(there, facts);
        }
    }

    private void BuildActors(RuleSet rules, ModuleSet set, Definition area, bool overhead)
    {
        if (!area.Json.TryGetProperty("actors", out JsonElement actors))
        {
            return;
        }

        int index = 0;
        foreach (JsonElement actor in actors.EnumerateArray())
        {
            string path = $"$.actors[{index}]";
            index++;
            Definition sprite = rules.Reference(area, $"{path}.sprite");
            if (AreaFigure(rules, set, sprite, overhead) is not IFigure figure)
            {
                continue;
            }

            figure.Play("idle");
            _actors.Add(new ActorVisual(actor.GetProperty("id").GetString()!, sprite, figure, overhead));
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

    private void ShowActors(RuleSet rules, ModuleSet set, CampaignRunner runner, CampaignState state, SceneFacts facts, bool dark, AreaLighting lighting)
    {
        if (_actors.Count == 0)
        {
            return;
        }

        Definition area = state.Area;
        Dictionary<string, ActiveActor> active = runner.ActorsInArea(area)
            .ToDictionary(actor => actor.Id, StringComparer.Ordinal);
        Dictionary<(int X, int Y), int> cellTotals = [];
        if (!dark)
        {
            for (int i = 0; i < _actors.Count; i++)
            {
                if (active.TryGetValue(_actors[i].Id, out ActiveActor? actor) && runner.IsCellVisible(actor.X, actor.Y, lighting))
                {
                    (int X, int Y) key = (actor.X, actor.Y);
                    cellTotals[key] = cellTotals.GetValueOrDefault(key) + 1;
                }
            }
        }

        Dictionary<(int X, int Y), int> cellSlots = [];
        for (int i = 0; i < _actors.Count; i++)
        {
            ActorVisual visual = _actors[i];
            if (!dark && active.TryGetValue(visual.Id, out ActiveActor? actor) && runner.IsCellVisible(actor.X, actor.Y, lighting))
            {
                if (actor.Sprite != visual.Sprite && AreaFigure(rules, set, actor.Sprite, visual.Overhead) is IFigure next)
                {
                    visual.Figure.Retire(_retired);
                    next.Play("idle");
                    visual = new ActorVisual(visual.Id, actor.Sprite, next, visual.Overhead);
                    _actors[i] = visual;
                }

                (int X, int Y) cellKey = (actor.X, actor.Y);
                int slotIndex = cellSlots.GetValueOrDefault(cellKey);
                cellSlots[cellKey] = slotIndex + 1;
                int slotCount = cellTotals.GetValueOrDefault(cellKey, 1);
                (float offsetX, float offsetZ, float scaleFactor) = ActorSubCellSlot(slotIndex, slotCount);

                Vector3 ground = new(actor.X + 0.5f + offsetX, visual.Overhead ? 0.04f : 0f, actor.Y + 0.5f + offsetZ);
                // A solid actor turns to face the party.
                float yaw = MathF.Atan2(state.X + 0.5f - ground.X, state.Y + 0.5f - ground.Z);
                visual.Figure.Place(new FigurePose(ground, yaw, visual.Figure.FacesRight, scaleFactor));
                visual.Figure.Emit(true, facts);
            }
            else
            {
                visual.Figure.Emit(false, facts);
            }
        }
    }

    private void ShowProjectiles(CampaignRunner runner, Definition area, List<AppearanceFact> facts, bool dark, bool isOverhead, AreaLighting lighting)
    {
        if (dark)
        {
            return;
        }

        IReadOnlyList<MapProjectile> projectiles = runner.ProjectilesInArea(area);
        if (projectiles.Count == 0)
        {
            return;
        }

        ulong id = 0;
        float height = isOverhead ? 0.18f : 0.48f;
        foreach (MapProjectile proj in projectiles)
        {
            if (!runner.IsCellVisible(proj.X, proj.Y, lighting))
            {
                continue;
            }

            Vector3 scale = proj.Direction is Facing.East or Facing.West
                ? new Vector3(0.32f, 0.14f, 0.14f)
                : new Vector3(0.14f, 0.14f, 0.32f);
            Transform placement = new(
                new Vector3(proj.X + 0.5f, height, proj.Y + 0.5f),
                Quaternion.Identity,
                scale);
            Appearance appearance = proj.FromParty ? _partyProjectileAppearance : _hostileProjectileAppearance;
            facts.Add(new AppearanceFact(_projectileIds[id++], false, 0, placement, appearance, true, RenderLayer.Scene));
        }
    }

    private void ShowPlates(CampaignRunner runner, Definition area, List<AppearanceFact> facts, bool dark, bool isOverhead, AreaLighting lighting)
    {
        if (dark)
        {
            return;
        }

        IReadOnlyList<WeightedPlateInfo> plates = runner.ActiveWeightedPlates(area);
        if (plates.Count == 0)
        {
            return;
        }

        ulong id = 0;
        foreach (WeightedPlateInfo plate in plates)
        {
            if (!runner.IsCellVisible(plate.X, plate.Y, lighting))
            {
                continue;
            }

            float slabHeight = plate.Pressed ? 0.012f : 0.028f;
            float baseY = isOverhead ? 0.03f : 0f;
            Transform placement = new(
                new Vector3(plate.X + 0.5f, baseY + (slabHeight * 0.5f), plate.Y + 0.5f),
                Quaternion.Identity,
                new Vector3(0.56f, slabHeight, 0.56f));
            Appearance appearance = plate.Pressed ? _platePressedAppearance : _plateAppearance;
            facts.Add(new AppearanceFact(_plateIds[id++], false, 0, placement, appearance, true, RenderLayer.Scene));
        }
    }

    private void ShowFloorItems(CampaignRunner runner, Definition area, List<AppearanceFact> facts, bool dark, bool isOverhead, AreaLighting lighting)
    {
        if (dark)
        {
            return;
        }

        IReadOnlyList<FloorItem> items = runner.FloorItemsInArea(area);
        if (items.Count == 0)
        {
            return;
        }

        ulong id = 0;
        Dictionary<(int X, int Y), int> cellSlots = [];
        float baseY = isOverhead ? 0.06f : 0.045f;
        foreach (FloorItem stack in items)
        {
            if (!runner.IsCellVisible(stack.X, stack.Y, lighting))
            {
                continue;
            }

            (int X, int Y) cellKey = (stack.X, stack.Y);
            int slot = cellSlots.GetValueOrDefault(cellKey);
            cellSlots[cellKey] = slot + 1;
            float offsetX = slot switch
            {
                0 => 0f,
                1 => -0.18f,
                2 => 0.18f,
                _ => ((slot % 3) - 1) * 0.16f,
            };
            float offsetZ = slot == 0 ? 0f : (slot % 2 == 0 ? 0.14f : -0.14f);
            Transform placement = new(
                new Vector3(stack.X + 0.5f + offsetX, baseY, stack.Y + 0.5f + offsetZ),
                Quaternion.Identity,
                new Vector3(0.14f, 0.06f, 0.14f));
            facts.Add(new AppearanceFact(_floorItemIds[id++], false, 0, placement, _floorItemAppearance, true, RenderLayer.Scene));
        }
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
            retired.Dispose();
        }

        _retired.Clear();
    }

    private static Definition? Backdrop(RuleSet rules, CampaignState state)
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
    }

    /// <summary>A camera drawing into the view panel; its vertical field of view holds, so a wider panel sees more to the sides.</summary>
    private CameraDescriptor Camera(CameraPose pose, double fieldOfView = FieldOfView)
    {
        return new CameraDescriptor(
            pose,
            CameraBasisMode.Derived,
            default,
            new CameraProjection(CameraProjectionKind.Perspective, fieldOfView, 0, 0.05, 64),
            // The view anchor places it; this is where it draws when no page has anchored it.
            CameraViewports.Full);
    }

    /// <summary>An orthographic top-down camera drawing into the view panel for Gold Box / SKALD-style tactical fights.</summary>
    private CameraDescriptor OrthographicCamera(CameraPose pose, double verticalSize)
    {
        return new CameraDescriptor(
            pose,
            CameraBasisMode.Derived,
            default,
            new CameraProjection(CameraProjectionKind.Orthographic, 0, verticalSize, 0.05, 64),
            CameraViewports.Full);
    }

    /// <summary>What a monster or class is drawn with, from the set's figures.</summary>
    private static CombatLook? FigureFor(RuleSet rules, ModuleSet set, Definition kind)
    {
        return rules.Figures.TryGetValue(kind, out Definition? sprite) ? new CombatLook(rules, set, sprite, NoWardrobe) : null;
    }

    /// <summary>
    /// How a combatant is drawn: a party member as its character's figure
    /// dresses it (its look and what it has equipped), anyone else by its
    /// monster's or class's figure.
    /// </summary>
    private CombatLook? LiveLook(RuleSet rules, ModuleSet set, CampaignState state, PendingCombatState pending, CombatObservation observation, string id)
    {
        PendingCombatantSource? source = pending.Participants.FirstOrDefault(participant => participant.Id == id);
        if (source?.PartyIndex is int partyIndex && partyIndex < state.Party.Count)
        {
            return CharacterFigure.Dress(rules, state.Party[partyIndex]) is FigureDress dress
                ? new CombatLook(rules, set, dress.Sheet, dress.Params, dress.MountedAttachments)
                : null;
        }

        CombatantObservation? observed = observation.Combatants.FirstOrDefault(member => member.Id == id);
        Definition? kind = observed?.MonsterId is string summonedMonster
            ? rules.Find(DefinitionTypes.Monster, summonedMonster, out _)
            : LiveKind(rules, pending, id);
        if (kind is null)
        {
            return null;
        }

        if (observed is { Identified: false } && rules.UnknownFigures.TryGetValue(kind, out Definition? unknownSheet))
        {
            return new CombatLook(rules, set, unknownSheet, NoWardrobe);
        }

        return FigureFor(rules, set, kind);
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
            if (member.MonsterId is string monster)
            {
                return rules.Find(DefinitionTypes.Monster, monster, out _);
            }

            if (member.ClassId is string characterClass)
            {
                return rules.Find(DefinitionTypes.Class, characterClass, out _);
            }
        }

        return null;
    }

    /// <summary>The area's wall set floor, which combat in the area stands on.</summary>
    private (Material Material, UvRect Frame)? Floor(RuleSet rules, ModuleSet set, Definition area)
    {
        if (!area.Json.TryGetProperty("wall_set", out _))
        {
            return null;
        }

        Definition wallSet = rules.Reference(area, "$.wall_set");
        Dictionary<string, UvRect> frames = SceneArt.Regions(wallSet, rules.ImageSizes[wallSet]);
        return frames.TryGetValue("floor", out UvRect floor) && _art.ArtFor(set, wallSet) is SceneArt.Art art ? (art.Material, floor) : null;
    }

    /// <summary>The area's wall and cap frames for perimeter walls around an orthographic tactical arena.</summary>
    private (Material Material, UvRect Wall, UvRect? Cap)? RoomWalls(RuleSet rules, ModuleSet set, Definition area)
    {
        if (!area.Json.TryGetProperty("wall_set", out _))
        {
            return null;
        }

        Definition wallSet = rules.Reference(area, "$.wall_set");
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

        if (state.Area.Json.TryGetProperty("wall_set", out _))
        {
            Definition wallSet = rules.Reference(state.Area, "$.wall_set");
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
    private sealed record Prop(IFigure Figure, int CellIndex, int X, int Y, bool IsAreaObject = false);

    /// <summary>An area actor: the figure it shows now, and the asset it was made from (an actor can change look).</summary>
    private sealed record ActorVisual(string Id, Definition Sprite, IFigure Figure, bool Overhead);
}
