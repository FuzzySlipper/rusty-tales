using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// The bodies of a real-time area's tactics, drawn as figures, and what their
/// timed motions and actions show. Each body is published where it really is
/// (where a step, dodge or turn under way will leave it) and the Engine tweens
/// it there from where it was shown, on world time: the motion's start and
/// length come from the tactics facts in kernel milliseconds, so it holds when
/// the world holds and moves at every presented frame. A cancelled move or a
/// knockback starts from wherever the body is drawn. An action's phases play
/// the figure's clips stretched over each phase, and the action's
/// <c>fx_cue</c> beats (FX, sound, a lunge) as each phase starts; cutting the
/// action short stops its clip and FX.
/// </summary>
public sealed class TacticalFigures : IDisposable
{
    /// <summary>How long a body takes to slide back to its cell when its move is cut short, or to be pushed aside at once.</summary>
    private const float SettleSeconds = 0.15f;

    /// <summary>How long a body that a current takes along glides to where it is now: past the next step of the clock, so that it never stops between two.</summary>
    private const float CarriedSeconds = 0.05f;

    /// <summary>How high above the ground a shot flies, in cells.</summary>
    private const float ShotHeight = 0.5f;

    /// <summary>The shortest life an action phase's FX gets, so a burst on a 0 ms phase still plays out.</summary>
    private const float PhaseFxSeconds = 0.6f;

    /// <summary>How far before the party's eyes a hit on it is shown, in cells: nearer, its chips fly past right before them, each as large as a box.</summary>
    private const float StruckAhead = 1.2f;

    /// <summary>How far before a wall that is nearer than that.</summary>
    private const float StruckOffWall = 0.15f;

    private static readonly IReadOnlyDictionary<string, int> NoWardrobe = new Dictionary<string, int>();

    private readonly IEngineContext _engine;
    private readonly SceneIds _ids;
    private readonly SceneRenderers _renderers;
    private readonly CombatChoreography _fx;
    private readonly Action<ModuleSet, Definition> _playSound;
    private readonly AttachmentHost? _attachmentHost;
    private readonly RagdollController? _ragdolls;
    private readonly CubeObjectSurfaceCache? _cubeObjects;
    private ulong _autoRagdollSeq;
    private readonly Dictionary<string, Drawn> _bodies = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Body, string Actor), List<CombatChoreography.PlayedFx>> _actorFx = [];
    private readonly List<Pending> _pending = [];

    /// <summary>The lunge tweens an action started, by (body, actor), so cutting it short ends them.</summary>
    private readonly Dictionary<(string Body, string Actor), List<TweenHandle>> _lunges = [];
    private float _pendingCameraShake;
    private float _pendingCameraKick;
    private float _pendingHitStopSec;

    /// <summary>Consumes any real-time camera shake / kick impulse triggered by recent <c>BodyHitFact</c> cues (#11882).</summary>
    public bool ConsumeCameraImpulse(out float shake, out float kick)
    {
        shake = _pendingCameraShake;
        kick = _pendingCameraKick;
        _pendingCameraShake = 0f;
        _pendingCameraKick = 0f;
        return shake > 0f || MathF.Abs(kick) > 1e-4f;
    }

    /// <summary>Consumes any real-time hit-stop freeze duration triggered by a confirmed party hit (#12153).</summary>
    public bool ConsumeHitStop(out float seconds)
    {
        seconds = _pendingHitStopSec;
        _pendingHitStopSec = 0f;
        return seconds > 0f;
    }

    /// <summary>Exposes whether the drawn figure for <paramref name="bodyId"/> currently displays a hit-flash (for tests, #11882).</summary>
    internal bool IsBodyHitFlashing(string bodyId) => _bodies.TryGetValue(bodyId, out Drawn? d) && d.Figure.IsHitFlashing;

    /// <summary>Exposes whether the drawn figure for <paramref name="bodyId"/> is currently paused by hit-stop (for tests, #12153).</summary>
    internal bool IsBodyPaused(string bodyId) => _bodies.TryGetValue(bodyId, out Drawn? d) && d.HitStopRemaining > 0f && d.Figure.IsPaused;

    /// <summary>Exposes how many shared custom projectile mesh appearances are cached for the active module set (for tests, #12147).</summary>
    internal int ShotMeshCacheCount => _shotMeshCache.Count;

    private readonly List<(ulong ObjectId, Vector3 Offset, float Seconds, float Elapsed, float SpinDegPerSec)> _pendingShots = [];
    private readonly List<IDisposable> _retired = [];
    private readonly List<TweenReadout> _started = [];
    private readonly Appearance _partyShot;
    private readonly Appearance _hostileShot;
    private ModuleSet? _shotVisualSet;
    private readonly Dictionary<(string Module, string File), Appearance?> _shotMeshCache = [];
    private readonly List<IDisposable> _shotMeshHandles = [];
    private readonly IdBlock _shotIds;

    /// <summary>The shots in flight drawn, by shot ID.</summary>
    private readonly Dictionary<long, AppearanceFact> _shots = [];
    private string? _areaId;

    /// <param name="fx">The choreography the phase FX play on: its own, ticked on world time.</param>
    /// <param name="playSound">Plays a phase's sound on the world-clock sfx bus.</param>
    /// <param name="partyShot">How a shot the party looses looks; <paramref name="hostileShot"/>, anyone else's.</param>
    public TacticalFigures(IEngineContext engine, SceneIds ids, SceneRenderers renderers, CombatChoreography fx, Action<ModuleSet, Definition> playSound, Appearance partyShot, Appearance hostileShot, AttachmentHost? attachmentHost = null, RagdollController? ragdolls = null, CubeObjectSurfaceCache? cubeObjects = null)
    {
        _partyShot = partyShot;
        _hostileShot = hostileShot;
        _shotIds = ids.Objects.Reserve(1_000);
        _engine = engine;
        _ids = ids;
        _renderers = renderers;
        _fx = fx;
        _playSound = playSound;
        _attachmentHost = attachmentHost;
        _ragdolls = ragdolls;
        _cubeObjects = cubeObjects;
    }

    /// <summary>The tweens the last <see cref="StartTweens"/> started, as the Engine read them back.</summary>
    public IReadOnlyList<TweenReadout> Started => _started;

    /// <summary>How many action FX are playing and how many of their decals show, for checks.</summary>
    public (int Playing, int Decals) FxShowing => (_fx.TransientCount, _fx.ActiveDecalCount);

    /// <summary>The figure drawing the body <paramref name="id"/>, if it shows.</summary>
    public IFigure? FigureOf(string id) => _bodies.TryGetValue(id, out Drawn? drawn) ? drawn.Figure : null;

    /// <summary>How many tactical body GPU figures are currently resident.</summary>
    public int ActiveFigureCount => _bodies.Count;

    /// <summary>The standing/walking clip currently held for <paramref name="id"/>, for checks.</summary>
    internal string? StandingOf(string id) => _bodies.TryGetValue(id, out Drawn? drawn) ? drawn.Standing : null;

    /// <summary>Where a body is drawn at <paramref name="nowMs"/> of the clock.</summary>
    internal Pose? DrawnAt(string id, long nowMs) => _bodies.TryGetValue(id, out Drawn? drawn) ? drawn.At(nowMs) : null;

    /// <summary>Whether the area showing has tactics bodies drawn.</summary>
    public bool IsActive => _areaId is not null;

    /// <summary>
    /// Where the party's own body is going and how long it takes, while a timed
    /// move carries it (a step or turn under way, a knockback just now); null
    /// when it stands. The camera goes with it.
    /// </summary>
    public PartyMove? Party { get; private set; }

    /// <summary>Last world-space origin where a timed-action phase FX beat started, for presentation tests (#12001).</summary>
    internal Vector3? LastPhaseFxAnchor { get; private set; }

    /// <summary>
    /// Takes in the area's tactics bodies (every one but the party's, which the
    /// camera is) and <paramref name="news"/>, the facts play reported since the
    /// last call. <paramref name="groundAt"/> is the ground's height under a
    /// scene point; <paramref name="eye"/> and <paramref name="look"/> place the
    /// party's own phase FX ahead of the camera, or <paramref name="partySocketAnchor"/>
    /// resolves an authored socket directly on the posed first-person rig (#12001). Then <see cref="Emit"/> draws
    /// them, and <see cref="StartTweens"/> runs after the scene is published.
    /// </summary>
    public void Show(AreaScene scene, IReadOnlyList<PlayFact> news, Func<float, float, float> groundAt, Vector3 eye, Vector3 look, Func<string?, Vector3>? partySocketAnchor = null)
    {
        Party = null;
        GameAreaContext ctx = scene.Game();
        RuleSet rules = ctx.Rules;
        CampaignRunner runner = ctx.Runner;
        string areaId = ctx.Area.QualifiedId;
        SyncModuleSet(ctx.Set);
        if (_areaId != areaId)
        {
            Clear();
            _areaId = areaId;
        }

        // Script-triggered one-shot FX (op({ op: "spawn_fx", ... })) work in every area, tactical or not.
        foreach (PlayFact fact in news)
        {
            if (fact is ScriptFxCueFact fxFact && fxFact.AreaId == areaId
                && rules.Find(DefinitionTypes.Fx, fxFact.FxId, out _) is Definition fxDef)
            {
                Vector3 anchor = fxFact.X.HasValue && fxFact.Y.HasValue
                    ? new Vector3(
                        (float)fxFact.X.Value,
                        fxFact.Z.HasValue ? (float)fxFact.Z.Value : groundAt((float)fxFact.X.Value, (float)fxFact.Y.Value),
                        (float)fxFact.Y.Value)
                    : eye + (look * 0.6f);
                _fx.Play(rules, ctx.Set, fxDef, anchor, MathF.Max(0.05f, (float)fxFact.DurationSec), MathF.Max(0f, (float)fxFact.DecalDurationSec));
            }
        }

        TacticsState state = TacticsDomain.StateOf(runner.State.Domains);
        if (TacticsArea.Find(rules, areaId) is not TacticsArea setup || !state.Areas.TryGetValue(areaId, out SortedDictionary<string, TacticalBody>? bodies))
        {
            ClearBodiesOnly();
            return;
        }

        SlotLayout layout = SlotLayout.For(rules, setup.Area, runner.State.Campaign);
        string? partyBody = setup.Party?.Id;
        long nowMs = runner.State.Clock.ElapsedMs;
        FigureStreamingRing ring = FigureStreamingRing.Resolve(rules, ctx.Area, bodies.Count);
        (float focusX, float focusY) = ResolveFocus(partyBody, bodies, runner, eye);
        SortedSet<string>? defeatedIds = state.Defeated.GetValueOrDefault(areaId);
        foreach ((string id, Drawn drawn) in _bodies.ToList())
        {
            if (bodies.TryGetValue(id, out TacticalBody? liveBody))
            {
                if ((drawn.Dead && !TacticsArea.TryParseCompanionBodyId(id, out _)) || drawn.Look != LookOf(runner, liveBody))
                {
                    // It got up, came back with the area or looks different now: it is drawn afresh below. A companion stands up in place.
                    RetireDrawn(drawn);
                    _bodies.Remove(id);
                    _pending.RemoveAll(p => p.Body == drawn);
                    CancelBodyLunges(id);
                }
                else if (ring.Enabled)
                {
                    (float bx, float by) = BodyPosition(liveBody);
                    if (ring.ExceedsEvict(bx, by, focusX, focusY))
                    {
                        RetireDrawn(drawn);
                        _bodies.Remove(id);
                        CancelBodyLunges(id);
                    }
                }

                continue;
            }

            if (defeatedIds?.Contains(id) == true || state.FallenWith(id) is not null)
            {
                if (!drawn.Dead)
                {
                    bool useAutoRagdoll = drawn.RagdollOnDeath && drawn.Figure.AnimationInstance is not null;
                    string? deathClip = drawn.Figure.HasAnimation("death") ? "death"
                        : drawn.Figure.HasAnimation("die") ? "die"
                        : null;
                    if (useAutoRagdoll || deathClip is not null)
                    {
                        drawn.Dead = true;
                        drawn.Standing = null;
                        drawn.MotionKey = null;
                        CancelBodyLunges(id);
                        if (useAutoRagdoll)
                        {
                            drawn.AutoRagdollActive = true;
                            drawn.AutoRagdollSeq = ++_autoRagdollSeq;
                        }
                        else if (deathClip is not null)
                        {
                            drawn.Figure.Play(deathClip, loop: false);
                        }

                        if (!drawn.KeepCorpse)
                        {
                            float holdSeconds = useAutoRagdoll
                                ? 3.5f
                                : MathF.Max(0.1f, drawn.Figure.AnimationDuration(deathClip!) ?? 0.8f);
                            drawn.DespawnAtMs = nowMs + Math.Max(100L, (long)Math.Ceiling(holdSeconds * 1000f));
                            drawn.DespawnRemaining = holdSeconds;
                        }

                        continue;
                    }
                }
                else
                {
                    bool despawnDue = !drawn.KeepCorpse
                        && ((drawn.DespawnAtMs is long despawnAt && nowMs >= despawnAt)
                            || (drawn.DespawnRemaining is <= 0f));
                    if (!despawnDue)
                    {
                        continue;
                    }
                }
            }

            RetireDrawn(drawn);
            _bodies.Remove(id);
            _pending.RemoveAll(p => p.Body == drawn);
            CancelBodyLunges(id);
        }

        foreach (TacticalBody body in bodies.Values)
        {
            if (setup.ResolvePlacement(body.Id, state, runner.State) is not BodyPlacement placement || placement.Party || _bodies.ContainsKey(body.Id))
            {
                continue;
            }

            if (ring.Enabled)
            {
                (float bx, float by) = BodyPosition(body);
                if (!ring.WithinActive(bx, by, focusX, focusY))
                {
                    continue;
                }
            }

            Definition? own = LookOf(runner, body);
            (IFigure fig, Definition? sheet) = Figure(scene, placement, body, own);
            string physicsKey = placement.CompanionId is string characterId
                ? PresentationCues.CharacterFigureKey(characterId)
                : PresentationCues.BodyFigureKey(areaId, body.Id);
            _bodies[body.Id] = new Drawn(fig)
            {
                KeepCorpse = placement.Corpse,
                RagdollOnDeath = placement.RagdollOnDeath,
                PhysicsKey = physicsKey,
                Sheet = sheet,
                Look = own,
            };
        }

        Pose PoseOf(BodyPose pose)
        {
            Facings.TryParse(pose.Facing, out Facing facing);
            return Place(layout, pose.X, pose.Y, pose.Slots, facing, groundAt);
        }

        // Place figures and update facing before processing phase/hit facts so newly spawned
        // and moved/turned bodies emit FX and lunges from their current pose, not origin or last frame.
        foreach (TacticalBody body in bodies.Values)
        {
            if (!_bodies.TryGetValue(body.Id, out Drawn? drawn))
            {
                continue;
            }

            Pose shown = body.HasWorldPose
                ? new Pose(
                    new Vector3((float)body.WorldX!.Value, (float)body.WorldZ!.Value, (float)body.WorldY!.Value),
                    WorldYaw(body.Yaw ?? 0.0))
                : body.Motion is BodyMotion motion
                    ? Place(layout, motion.X, motion.Y, motion.Slots, motion.Facing, groundAt)
                    : PoseOf(body.Pose);
            float moveDist = body.HasWorldPose && drawn.HasLastGround
                ? Vector3.Distance(shown.Ground, drawn.LastGround)
                : 0f;
            bool movedContinuous = moveDist > 1e-4f;
            Vector3 taken = new((float)(body.Taken.X - drawn.Taken.X), (float)(body.Taken.Z - drawn.Taken.Z), (float)(body.Taken.Y - drawn.Taken.Y));
            bool walked = movedContinuous && Vector3.Distance(shown.Ground, drawn.LastGround + taken) > 1e-3f;
            drawn.Taken = body.Taken;
            drawn.WalkedThisShow = walked;
            if (body.HasWorldPose && drawn.HasLastGround)
            {
                int thinkMs = 200;
                if (setup.ResolvePlacement(body.Id, state, runner.State)?.Behavior is IDefinition bhv
                    && bhv.Json.TryGetProperty("think_ms", out JsonElement thinkEl)
                    && thinkEl.TryGetInt32(out int parsedThink)
                    && parsedThink > 0)
                {
                    thinkMs = parsedThink;
                }

                float stepSec = Math.Clamp(thinkMs / 1000f, 0.06f, 0.8f);
                if (movedContinuous && moveDist < 8f)
                {
                    // Water takes a body along in short steps, often in the middle of a long one of its own: it goes on from where it is drawn.
                    Pose from = drawn.At(nowMs);
                    float seconds = walked ? stepSec : MathF.Max((drawn.GlideEndMs - nowMs) / 1000f, CarriedSeconds);
                    _pending.Add(new Pending(drawn, from, shown, seconds, 0f, TweenEasing.Linear, null));
                    (drawn.GlideFrom, drawn.GlideStartMs, drawn.GlideEndMs) = (from, nowMs, nowMs + (long)(seconds * 1000f));
                    if (walked)
                    {
                        drawn.WalkHoldUntilMs = nowMs + thinkMs + 140L;
                        drawn.WalkHoldRemaining = (thinkMs + 140) / 1000f;
                    }
                }
                else if (movedContinuous)
                {
                    drawn.GlideEndMs = nowMs;
                }
                else if (MathF.Abs(ShortestTurn(shown.Yaw - drawn.LastYaw)) > 0.02f)
                {
                    _pending.Add(new Pending(drawn, new Pose(drawn.LastGround, drawn.LastYaw), shown, SettleSeconds, 0f, TweenEasingKind.QuadOut, null));
                }
            }

            drawn.LastGround = shown.Ground;
            drawn.LastYaw = shown.Yaw;
            drawn.HasLastGround = true;
            drawn.Facing = new Vector3(MathF.Sin(shown.Yaw), 0f, MathF.Cos(shown.Yaw));
            drawn.FaceRight = FaceRight(drawn.Figure, shown.Yaw);
            drawn.Figure.Place(new FigurePose(shown.Ground, shown.Yaw, drawn.FaceRight));

            // Sync palette, socket attachments (respecting active hotbar weapon slot), condition/script clip overrides & part masks, and downed/revived visual clip (#11952, #11962).
            BodyPlacement? resolvedPlacement = setup.ResolvePlacement(body.Id, state, runner.State);
            if (resolvedPlacement?.CompanionId is string companionId
                && runner.State.Party.FirstOrDefault(member => member.Id == companionId) is Character companion)
            {
                // A palette set while the companion is drawn repaints it (and, when next emitted, what it holds).
                drawn.Figure.Paint(companion.Look?.Colors ?? FigurePalette.Empty);

                if (_attachmentHost is not null)
                {
                    HotbarDomain.ResolveActiveSlot(rules, runner.State, companion, out ItemCopy? activeWeapon);
                    FigureDress? dress = CharacterFigure.Dress(rules, companion, activeWeapon?.Item);
                    IReadOnlyList<EquippedAttachment> mounted = dress?.MountedAttachments ?? [];
                    if (mounted.Count > 0 || drawn.Attachments is not null)
                    {
                        drawn.Attachments ??= new SocketAttachments(_attachmentHost, _ids);
                        drawn.Attachments.Sync(rules, ctx.Set, mounted);
                    }
                }

                string memberKey = PresentationCues.CharacterFigureKey(companion.Id);
                ResolveFigureOverrides(drawn.Sheet, companion.Conditions, runner.State.Features, memberKey, out Dictionary<string, string> compClips, out HashSet<string> compParts);
                drawn.Figure.SetClipOverrides(compClips);
                drawn.Figure.SetHiddenParts(compParts);

                bool compDown = Core.Combat.DefeatedRule.Holds(rules, companion);
                if (compDown && !drawn.Dead)
                {
                    drawn.Dead = true;
                    drawn.Standing = null;
                    string? deathClip = drawn.Figure.HasAnimation("death") ? "death"
                        : drawn.Figure.HasAnimation("die") ? "die"
                        : null;
                    if (deathClip is not null)
                    {
                        drawn.Figure.Play(deathClip, loop: false);
                    }
                }
                else if (!compDown && drawn.Dead)
                {
                    drawn.Dead = false;
                    drawn.Stand("idle");
                }
            }
            else
            {
                IEnumerable<Definition> bodyConditions = body.Members.Values.Select(runner.State.Characters.AllCharacters.Find).OfType<Character>().SelectMany(member => member.Conditions);
                string bodyKey = PresentationCues.BodyFigureKey(areaId, body.Id);
                ResolveFigureOverrides(drawn.Sheet, bodyConditions, runner.State.Features, bodyKey, out Dictionary<string, string> bodyClips, out HashSet<string> bodyParts);
                drawn.Figure.SetClipOverrides(bodyClips);
                drawn.Figure.SetHiddenParts(bodyParts);
            }
        }

        foreach (PlayFact fact in news)
        {
            switch (fact)
            {
                case BodyMotionFact { Motion: "knockback" or "displaced" } pushed when pushed.Area == areaId && pushed.Body == partyBody:
                    // The party is pushed at once; the camera follows over the push's length.
                    Facings.TryParse(pushed.To.Facing, out Facing pushedFacing);
                    Party = new PartyMove(pushed.To.X, pushed.To.Y, pushedFacing, pushed.DurationMs / 1000f, Elapsed(nowMs, pushed.StartMs), $"{pushed.Motion}:{pushed.StartMs}");
                    break;
                case BodyMotionFact motion when motion.Area == areaId && _bodies.TryGetValue(motion.Body, out Drawn? drawn) && !drawn.Dead:
                    float seconds = motion.DurationMs / 1000f;
                    TweenEasing easing = motion.Motion switch
                    {
                        "knockback" => TweenEasingKind.CubicOut,
                        "dodge" or "displaced" => TweenEasingKind.QuadOut,
                        _ => TweenEasing.Linear,
                    };
                    _pending.Add(new Pending(drawn, PoseOf(motion.From), PoseOf(motion.To), seconds > 0f ? seconds : SettleSeconds, Elapsed(nowMs, motion.StartMs), easing, null));
                    drawn.MotionKey = $"{motion.Motion}:{motion.StartMs}";
                    break;
                case BodyCancelledFact cancelled when cancelled.Area == areaId && _bodies.TryGetValue(cancelled.Body, out Drawn? drawn) && !drawn.Dead:
                    Pose at = PoseOf(cancelled.At);
                    _pending.Add(new Pending(drawn, at, at, SettleSeconds, 0f, TweenEasingKind.QuadOut, null));
                    drawn.MotionKey = null;
                    break;
                case ActionPhaseFact phase when phase.Area == areaId:
                    StartPhase(scene, phase, nowMs, eye, look, partyBody, partySocketAnchor);
                    break;
                case ActionInterruptedFact interrupted when interrupted.Area == areaId:
                    CancelAction(interrupted.Body, interrupted.Actor);
                    break;
                case ActionDoneFact done when done.Area == areaId:
                    FinishAction(done.Body, done.Actor);
                    break;
                case BodyHitFact hit when hit.Area == areaId:
                    bool isPartyStruck = hit.Struck == partyBody;
                    bool isPartyHit = partyBody is not null
                        && string.Equals(hit.ByBody, partyBody, StringComparison.Ordinal)
                        && !isPartyStruck;
                    (float hitFlashMs, float hitRecoil, float hitShake, float hitKick, float hitStopMs) = ReadHitFeel(rules, hit, isPartyStruck);
                    if (hitShake > 0f)
                    {
                        _pendingCameraShake = MathF.Max(_pendingCameraShake, hitShake);
                    }

                    if (MathF.Abs(hitKick) > 1e-4f)
                    {
                        _pendingCameraKick = hitKick;
                    }

                    float hitStopSec = isPartyHit && hitStopMs > 0f ? hitStopMs / 1000f : 0f;
                    if (hitStopSec > 0f)
                    {
                        _pendingHitStopSec = MathF.Max(_pendingHitStopSec, hitStopSec);
                    }

                    if (bodies.ContainsKey(hit.Struck)
                        && _bodies.TryGetValue(hit.Struck, out Drawn? struckDrawn)
                        && !struckDrawn.Dead)
                    {
                        string? painClip = struckDrawn.Figure.HasAnimation("pain") ? "pain"
                            : struckDrawn.Figure.HasAnimation("hit") ? "hit"
                            : null;
                        if (painClip is not null)
                        {
                            struckDrawn.PainUntilMs = nowMs + 300;
                            struckDrawn.Standing = painClip;
                            struckDrawn.Figure.Play(painClip, loop: false);
                        }

                        if (hitStopSec > 0f)
                        {
                            struckDrawn.PendingClip = null;
                            struckDrawn.HitStopRemaining = MathF.Max(struckDrawn.HitStopRemaining, hitStopSec);
                            struckDrawn.HitStopJustStarted = true;
                            struckDrawn.Figure.SetPaused(true);
                        }

                        if (hitFlashMs > 0f)
                        {
                            struckDrawn.HitFlashRemaining = hitFlashMs / 1000f;
                            struckDrawn.Figure.SetHitFlash(true);
                        }

                        Vector3 awayFromAttacker = struckDrawn.LastGround - eye;
                        awayFromAttacker.Y = 0f;
                        Vector3 impulseDir = awayFromAttacker.LengthSquared() > 1e-4f
                            ? Vector3.Normalize(awayFromAttacker)
                            : (look.LengthSquared() > 1e-4f ? Vector3.Normalize(new Vector3(look.X, 0f, look.Z)) : Vector3.UnitZ);
                        struckDrawn.LastHitImpulse = (impulseDir * 14f) + new Vector3(0f, 3.5f, 0f);

                        if (hitRecoil > 0f)
                        {
                            _pending.Add(new Pending(
                                struckDrawn,
                                default,
                                default,
                                0.16f,
                                0f,
                                TweenEasingKind.QuadOut,
                                impulseDir * (0.22f * hitRecoil),
                                Owner: null,
                                HitRecoil: hitRecoil));
                        }
                    }

                    PlayHit(scene, hit, new Vector3(hit.X + 0.5f, groundAt(hit.X + 0.5f, hit.Y + 0.5f), hit.Y + 0.5f), hit.Struck == partyBody ? StruckAt(runner, ctx.Area, eye, look) : null);
                    break;
                case ProjectileStoppedFact stopped when stopped.Area == areaId && stopped.Reason == "wall":
                    PlayWorldHit(scene, stopped.Source, stopped.HitX, stopped.HitY, stopped.HitZ, stopped.X, stopped.Y, groundAt);
                    break;
                case ActionMissedFact missed when missed.Area == areaId && missed.Reason == "wall":
                    PlayWorldHit(scene, missed.Action, missed.ImpactX, missed.ImpactY, missed.ImpactZ, null, null, groundAt);
                    break;
            }
        }

        foreach (TacticalBody body in bodies.Values)
        {
            if (body.Id == partyBody && body.Motion is BodyMotion partyMotion)
            {
                Party = new PartyMove(partyMotion.X, partyMotion.Y, partyMotion.Facing, (partyMotion.EndMs - partyMotion.StartMs) / 1000f, Elapsed(nowMs, partyMotion.StartMs), $"{partyMotion.Kind}:{partyMotion.StartMs}");
            }

            if (!_bodies.TryGetValue(body.Id, out Drawn? drawn))
            {
                continue;
            }

            // A step, dodge or turn under way: published where it ends, and tweened there from where it began.
            if (body.Motion is BodyMotion motion)
            {
                Pose standing = PoseOf(body.Pose);
                Pose shown = Place(layout, motion.X, motion.Y, motion.Slots, motion.Facing, groundAt);
                string key = $"{motion.Kind}:{motion.StartMs}";
                if (drawn.MotionKey != key)
                {
                    drawn.MotionKey = key;
                    _pending.Add(new Pending(drawn, standing, shown, (motion.EndMs - motion.StartMs) / 1000f, Elapsed(nowMs, motion.StartMs), motion.Kind == "dodge" ? TweenEasingKind.QuadOut : TweenEasing.Linear, null));
                }
            }
            else
            {
                drawn.MotionKey = null;
            }

            if (drawn.HitStopRemaining <= 0f)
            {
                bool acting = body.Actors.Values.Any(actor => actor.Action is not null);
                bool pained = nowMs < drawn.PainUntilMs
                    || body.Members.Values.Select(runner.State.Characters.AllCharacters.Find).OfType<Character>().Any(member =>
                        member.Conditions.Any(condition => condition.Id is "pained" or "pain"));
                if (pained && !acting && !drawn.Dead)
                {
                    string? painClip = drawn.Figure.HasAnimation("pain") ? "pain"
                        : drawn.Figure.HasAnimation("hit") ? "hit"
                        : null;
                    if (painClip is not null && drawn.Standing != painClip)
                    {
                        drawn.Standing = painClip;
                        drawn.Figure.Play(painClip, loop: false);
                    }
                }
                else if (!acting && !drawn.Dead)
                {
                    bool walking = (body.Motion is { Kind: not "turn" } || drawn.WalkedThisShow || nowMs < drawn.WalkHoldUntilMs)
                        && drawn.Figure.HasAnimation("walk");
                    drawn.Stand(walking ? "walk" : "idle");
                }
            }
        }

        ShowShots(ctx, state, areaId, partyBody, nowMs, groundAt);
    }

    /// <summary>
    /// The area's shots in flight: each published at the end of its flight and tweened
    /// there on world time from where it was loosed, joined where it already is.
    /// A shot that struck or stopped is gone from the state, and from the scene.
    /// </summary>
    private void ShowShots(GameAreaContext ctx, TacticsState state, string areaId, string? partyBody, long nowMs, Func<float, float, float> groundAt)
    {
        SyncModuleSet(ctx.Set);

        HashSet<long> flying = [];
        foreach (Projectile shot in state.Projectiles.Where(shot => shot.Area == areaId && shot.Continuous))
        {
            flying.Add(shot.Id);
            (Appearance Look, float Scale, float SpinDegPerSec)? custom = ResolveShotVisual(ctx.Rules, ctx.Set, shot);
            Appearance look = custom?.Look ?? (shot.Body == partyBody ? _partyShot : _hostileShot);
            Vector3 scale = custom is not null ? new Vector3(custom.Value.Scale) : new Vector3(0.25f);
            Quaternion rotation = Quaternion.Identity;
            if (custom is not null)
            {
                Vector3 vel = new((float)shot.VelX, (float)shot.VelZ, (float)shot.VelY);
                if (vel.LengthSquared() < 1e-6f)
                {
                    vel = new Vector3((float)shot.DirX, (float)shot.DirZ, (float)shot.DirY);
                }

                if (vel.LengthSquared() >= 1e-6f)
                {
                    float yaw = MathF.Atan2(vel.X, vel.Z);
                    float horiz = MathF.Sqrt((vel.X * vel.X) + (vel.Z * vel.Z));
                    float pitch = -MathF.Atan2(vel.Y, MathF.Max(1e-5f, horiz));
                    rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, pitch);
                }

                if (MathF.Abs(custom.Value.SpinDegPerSec) > 1e-4f)
                {
                    float elapsedSec = MathF.Max(0f, (nowMs - shot.StartMs) / 1000f);
                    float spinRad = elapsedSec * custom.Value.SpinDegPerSec * (MathF.PI / 180f);
                    rotation *= Quaternion.CreateFromAxisAngle(Vector3.UnitX, spinRad);
                }
            }

            ulong objId = _shotIds.Cycle((ulong)shot.Id);
            Vector3 pos = new((float)shot.PosX, (float)shot.PosZ, (float)shot.PosY);
            _shots[shot.Id] = new AppearanceFact(objId, false, 0, new Transform(pos, rotation, scale), look, true, RenderLayer.Scene);
        }

        foreach (Projectile shot in state.Projectiles.Where(shot => shot.Area == areaId && !shot.Continuous && shot.Path.Count > 0))
        {
            flying.Add(shot.Id);
            if (_shots.ContainsKey(shot.Id))
            {
                continue;
            }

            // A shot strikes as it enters a cell, so it flies edge to edge: from the shooter's
            // cell's far side to the near side of its last cell, half a cell short of a body
            // standing there (or a quarter cell each side on a 1-cell shot so it still flies across the edge).
            (int toX, int toY) = shot.Path[^1];
            Vector3 span = new(toX - shot.FromX, 0f, toY - shot.FromY);
            float inset = shot.Path.Count <= 1 ? 0.25f : 0.5f;
            Vector3 edgeOffset = span * (inset / shot.Path.Count);
            Vector3 from = new Vector3(shot.FromX + 0.5f, groundAt(shot.FromX + 0.5f, shot.FromY + 0.5f) + ShotHeight, shot.FromY + 0.5f) + edgeOffset;
            Vector3 to = new Vector3(toX + 0.5f, groundAt(toX + 0.5f, toY + 0.5f) + ShotHeight, toY + 0.5f) - edgeOffset;
            Quaternion along = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(span.X, span.Z));
            ulong objectId = _shotIds.Cycle((ulong)shot.Id);
            (Appearance Look, float Scale, float SpinDegPerSec)? custom = ResolveShotVisual(ctx.Rules, ctx.Set, shot);
            Appearance look = custom?.Look ?? (shot.Body is not null && shot.Body == partyBody ? _partyShot : _hostileShot);
            Vector3 scale = custom is not null ? new Vector3(custom.Value.Scale) : new Vector3(0.14f, 0.14f, 0.32f);
            float spin = custom?.SpinDegPerSec ?? 0f;
            _shots[shot.Id] = new AppearanceFact(objectId, false, 0, new Transform(to, along, scale), look, true, RenderLayer.Scene);
            _pendingShots.Add((objectId, from - to, (shot.EndMs - shot.StartMs) / 1000f, Elapsed(nowMs, shot.StartMs), spin));
        }

        foreach (long gone in _shots.Keys.Where(id => !flying.Contains(id)).ToList())
        {
            _shots.Remove(gone);
        }
    }

    private (Appearance Look, float Scale, float SpinDegPerSec)? ResolveShotVisual(RuleSet rules, ModuleSet set, Projectile shot)
    {
        if (shot.FromEvent
            || _attachmentHost is null
            || rules.Find(TacticsActionTypes.TimedAction, shot.Source, out _) is not Definition action
            || !rules.TimedActionFxCues.TryGetValue(action, out Definition? cue)
            || !cue.Json.TryGetProperty("shot", out JsonElement shotEl))
        {
            return null;
        }

        string file = shotEl.GetProperty("mesh").GetString()!;
        (string Module, string File) key = (cue.Module, file);
        if (!_shotMeshCache.TryGetValue(key, out Appearance? appearance))
        {
            appearance = SocketAttachments.LoadStaticMesh(
                _attachmentHost,
                set,
                cue.Module,
                file,
                new Color(1f, 1f, 1f, 1f),
                _shotMeshHandles);
            _shotMeshCache[key] = appearance;
        }

        if (appearance is null)
        {
            return null;
        }

        float scale = shotEl.TryGetProperty("scale", out JsonElement scaleEl) ? (float)scaleEl.GetDouble() : 1f;
        float spin = shotEl.TryGetProperty("spin_deg_per_sec", out JsonElement spinEl) ? (float)spinEl.GetDouble() : 0f;
        return (appearance, scale, spin);
    }

    /// <summary>Retires cached per-module-set projectile meshes whenever the active module set changes or clears.</summary>
    public void SyncModuleSet(ModuleSet? set)
    {
        if (!ReferenceEquals(_shotVisualSet, set))
        {
            RetireShotMeshes();
            _shotVisualSet = set;
        }
    }

    private void RetireShotMeshes()
    {
        if (_shotMeshHandles.Count > 0)
        {
            _retired.AddRange(_shotMeshHandles);
            _shotMeshHandles.Clear();
        }

        _shotMeshCache.Clear();
        _shotVisualSet = null;
    }

    /// <summary>Adds the bodies' figures, the shots in flight and the phase FX playing to <paramref name="facts"/>.</summary>
    public void Emit(SceneFacts facts)
    {
        facts.Appearances.AddRange(_shots.Values);
        foreach (Drawn drawn in _bodies.Values)
        {
            drawn.Figure.Emit(true, facts);
            drawn.Attachments?.EmitFacts(drawn.Figure, drawn.FaceRight, visible: !drawn.Dead, facts);
        }

        _fx.EmitFacts(facts.Appearances);
    }

    internal static List<TweenSegment> BuildShotFlightSegments(Vector3 offset, float seconds, float spinDegPerSec)
    {
        List<TweenSegment> flight = [TweenSegment.Move(offset, Vector3.Zero, seconds, TweenEasing.Linear)];
        if (MathF.Abs(spinDegPerSec) > 1e-4f && seconds > 0f)
        {
            float totalDeg = spinDegPerSec * seconds;
            int steps = Math.Max(1, (int)MathF.Ceiling(MathF.Abs(totalDeg) / 90f));
            float stepSeconds = seconds / steps;
            for (int i = 0; i < steps; i++)
            {
                float a0 = (totalDeg * i / steps) * (MathF.PI / 180f);
                float a1 = (totalDeg * (i + 1) / steps) * (MathF.PI / 180f);
                TweenSegment rot = TweenSegment.Rotate(
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, a0),
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, a1),
                    stepSeconds,
                    TweenEasing.Linear);
                if (i > 0)
                {
                    rot = rot.At(stepSeconds * i);
                }

                flight.Add(rot);
            }
        }

        return flight;
    }

    /// <summary>Starts the Engine tweens <see cref="Show"/> chose; call after the scene it drew is published, so each starts from what was shown before.</summary>
    public void StartTweens()
    {
        _started.Clear();
        foreach ((ulong objectId, Vector3 offset, float seconds, float elapsed, float spinDegPerSec) in _pendingShots)
        {
            if (elapsed < seconds)
            {
                List<TweenSegment> flight = BuildShotFlightSegments(offset, seconds, spinDegPerSec);
                _started.Add(_engine.Tween.Start(new TweenStartRequest(objectId, flight.ToArray(), ReadOnlyMemory<TweenMarker>.Empty, 1, false, false, TweenClock.World, TweenStart.Replace, elapsed)));
            }
        }

        _pendingShots.Clear();
        // A body's last move this update wins (a knockback after the cancelled step): it starts from wherever the body is drawn.
        for (int i = _pending.Count - 1; i >= 0; i--)
        {
            Pending move = _pending[i];
            if (move.Lunge is null && _pending.FindLastIndex(later => later.Lunge is null && later.Body == move.Body) != i)
            {
                _pending.RemoveAt(i);
            }
        }

        foreach (Pending pending in _pending)
        {
            if (pending.Elapsed >= pending.Seconds
                || pending.Body.Dead
                || !_bodies.ContainsValue(pending.Body)
                || pending.Body.Figure.Objects.Count == 0)
            {
                continue;
            }

            IFigure figure = pending.Body.Figure;
            List<TweenSegment> segments = [];
            if (pending.Lunge is Vector3 lunge)
            {
                // A punch forward (attack lunge) or knockback recoil + squash impulse (hit reaction, #11882) layered over the published pose.
                float reach = pending.Seconds * (pending.HitRecoil > 0f ? 0.28f : 0.35f);
                segments.Add(TweenSegment.Move(Vector3.Zero, lunge, reach, TweenEasingKind.QuadOut));
                segments.Add(TweenSegment.Move(lunge, Vector3.Zero, pending.Seconds - reach, TweenEasingKind.QuadInOut).At(reach));

                TweenSegment[]? scaleSegments = null;
                if (pending.HitRecoil > 0f)
                {
                    float squash = Math.Clamp(pending.HitRecoil, 0f, 1f) * 0.16f;
                    Vector3 squashed = new(1f + squash, 1f - squash, 1f);
                    scaleSegments =
                    [
                        TweenSegment.Scale(Vector3.One, squashed, reach, TweenEasingKind.QuadOut),
                        TweenSegment.Scale(squashed, Vector3.One, pending.Seconds - reach, TweenEasingKind.QuadOut).At(reach),
                    ];
                }

                foreach (ulong objectId in figure.Objects)
                {
                    TweenReadout started = _engine.Tween.Start(new TweenStartRequest(objectId, segments.ToArray(), ReadOnlyMemory<TweenMarker>.Empty, 1, false, false, TweenClock.World, TweenStart.Layer, pending.Elapsed));
                    _started.Add(started);
                    if (scaleSegments is not null)
                    {
                        TweenReadout squashStarted = _engine.Tween.Start(new TweenStartRequest(objectId, scaleSegments, ReadOnlyMemory<TweenMarker>.Empty, 1, false, false, TweenClock.World, TweenStart.Layer, pending.Elapsed));
                        _started.Add(squashStarted);
                    }

                    if (pending.Owner is (string, string) owner)
                    {
                        if (!_lunges.TryGetValue(owner, out List<TweenHandle>? handles))
                        {
                            handles = [];
                            _lunges[owner] = handles;
                        }

                        handles.Add(started.Tween);
                    }
                }

                continue;
            }

            segments.Add(TweenSegment.Move(pending.From.Ground - pending.To.Ground, Vector3.Zero, pending.Seconds, pending.Easing));

            // A solid figure of one object turns about its own origin; a flat one flips, and a figure of parts keeps its parts together.
            bool turns = figure.Solid && figure.Objects.Count == 1;
            if (turns)
            {
                Quaternion turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, ShortestTurn(pending.From.Yaw - pending.To.Yaw));
                segments.Add(TweenSegment.Rotate(turn, Quaternion.Identity, pending.Seconds, pending.Easing));
            }

            foreach (ulong objectId in figure.Objects)
            {
                _started.Add(_engine.Tween.Start(new TweenStartRequest(objectId, segments.ToArray(), ReadOnlyMemory<TweenMarker>.Empty, 1, false, false, TweenClock.World, TweenStart.FromPresented, pending.Elapsed)));
            }
        }

        _pending.Clear();
    }

    /// <summary>
    /// Advances the phase FX by <paramref name="worldSeconds"/> of world time (0 while it holds)
    /// and the figures' own frames; true when what they publish changed. <paramref name="emit"/>
    /// is true when an FX ended, so the facts must be emitted again.
    /// </summary>
    public bool Tick(float worldSeconds, PlaybackFrames frames, out bool emit, float presentSeconds = 0f)
    {
        int playing = _fx.TransientCount;
        bool changed = _fx.Tick(worldSeconds, frames);
        changed |= AdvanceWalkHolds(worldSeconds);
        bool flashChanged = AdvanceHitFlashes(worldSeconds);
        float holdDt = presentSeconds > 0f ? presentSeconds : worldSeconds;
        AdvanceHitStops(holdDt);
        bool despawned = AdvanceDespawns(worldSeconds);
        foreach (Drawn drawn in _bodies.Values)
        {
            if (drawn.HitStopRemaining <= 0f)
            {
                changed |= drawn.Figure.Tick(frames);
            }

            if (drawn.Attachments is not null)
            {
                changed |= drawn.Attachments.Tick(frames, worldSeconds, drawn.Figure, visible: !drawn.Dead);
            }
        }

        emit = _fx.TransientCount != playing || despawned || flashChanged;
        return changed || emit;
    }

    private void AdvanceHitStops(float presentSeconds)
    {
        foreach (Drawn drawn in _bodies.Values)
        {
            if (drawn.HitStopRemaining > 0f)
            {
                if (drawn.HitStopJustStarted)
                {
                    drawn.HitStopJustStarted = false;
                    continue;
                }

                if (presentSeconds <= 0f)
                {
                    continue;
                }

                drawn.HitStopRemaining = MathF.Max(0f, drawn.HitStopRemaining - presentSeconds);
                if (drawn.HitStopRemaining <= 0f)
                {
                    if (drawn.Figure.IsPaused)
                    {
                        drawn.Figure.SetPaused(false);
                    }

                    drawn.FlushPendingClip();
                }
            }
        }
    }

    internal bool AdvanceHitFlashes(float worldSeconds)
    {
        if (worldSeconds <= 0f)
        {
            return false;
        }

        bool changed = false;
        foreach (Drawn drawn in _bodies.Values)
        {
            if (drawn.HitFlashRemaining > 0f)
            {
                drawn.HitFlashRemaining = MathF.Max(0f, drawn.HitFlashRemaining - worldSeconds);
                if (drawn.HitFlashRemaining <= 0f && drawn.Figure.IsHitFlashing)
                {
                    drawn.Figure.SetHitFlash(false);
                    changed = true;
                }
            }
        }

        return changed;
    }

    private bool AdvanceDespawns(float worldSeconds)
    {
        if (worldSeconds <= 0f)
        {
            return false;
        }

        bool removed = false;
        foreach ((string id, Drawn drawn) in _bodies.ToList())
        {
            if (drawn.Dead && !drawn.KeepCorpse && drawn.DespawnRemaining is float rem)
            {
                float next = MathF.Max(0f, rem - worldSeconds);
                drawn.DespawnRemaining = next;
                if (next <= 0f)
                {
                    RetireDrawn(drawn);
                    _bodies.Remove(id);
                    CancelBodyLunges(id);
                    removed = true;
                }
            }
        }

        return removed;
    }

    internal bool AdvanceWalkHolds(float worldSeconds)
    {
        if (worldSeconds <= 0f)
        {
            return false;
        }

        bool changed = false;
        foreach (Drawn drawn in _bodies.Values)
        {
            if (drawn.WalkHoldRemaining > 0f)
            {
                drawn.WalkHoldRemaining = MathF.Max(0f, drawn.WalkHoldRemaining - worldSeconds);
                if (drawn.WalkHoldRemaining == 0f && drawn.Standing == "walk" && !drawn.Dead && drawn.MotionKey is null)
                {
                    drawn.Stand("idle");
                    changed = true;
                }
            }
        }

        return changed;
    }

    /// <summary>Retires every figure and FX: the area changed, or none shows.</summary>
    public void Clear()
    {
        foreach (Drawn drawn in _bodies.Values)
        {
            RetireDrawn(drawn);
        }

        // Everything the area's actions played goes with it: phase FX, hits, decals, and lunge tweens.
        foreach (List<TweenHandle> lunges in _lunges.Values)
        {
            CancelLunges(lunges);
        }

        _fx.Reset();
        _bodies.Clear();
        _actorFx.Clear();
        _lunges.Clear();
        _pending.Clear();
        _shots.Clear();
        _pendingShots.Clear();
        _areaId = null;
        Party = null;
    }

    private void ClearBodiesOnly()
    {
        foreach (Drawn drawn in _bodies.Values)
        {
            RetireDrawn(drawn);
        }

        foreach (List<TweenHandle> lunges in _lunges.Values)
        {
            CancelLunges(lunges);
        }

        _bodies.Clear();
        _actorFx.Clear();
        _lunges.Clear();
        _pending.Clear();
        _shots.Clear();
        _pendingShots.Clear();
        Party = null;
    }

    /// <summary>Disposes what retired figures and finished FX held, after the publish that stopped showing them.</summary>
    public void ReleaseRetired()
    {
        // SpritePlaybacks reference Appearances and must be disposed first regardless of retirement order.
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
        foreach (Drawn drawn in _bodies.Values)
        {
            drawn.Attachments?.ReleaseRetired();
        }

        _fx.ReleaseRetired();
    }

    /// <summary>Syncs active ragdolls and severed physics parts for all drawn tactical figures after the scene publish.</summary>
    public void SyncRagdolls(CampaignRunner runner, string areaId)
    {
        if (_ragdolls is null || _areaId != areaId)
        {
            return;
        }

        FeatureState features = runner.State.Features;
        foreach (Drawn drawn in _bodies.Values)
        {
            if (drawn.PhysicsKey is not string key || drawn.Figure.AnimationInstance is null)
            {
                continue;
            }

            JsonElement? authoredRagdoll = ReadAuthoredRagdoll(drawn.Sheet);
            RagdollDesiredSpec? desired = null;
            if (features.FigureRagdolls.TryGetValue(key, out FigureRagdollState? scriptState))
            {
                desired = BuildRagdollSpec(scriptState, authoredRagdoll);
            }
            else if (drawn.AutoRagdollActive)
            {
                RagdollImpulseSpec? deathImpulse = drawn.LastHitImpulse is Vector3 imp
                    ? new RagdollImpulseSpec(drawn.AutoRagdollSeq, "chest", null, imp)
                    : null;
                desired = new RagdollDesiredSpec(
                    "limp",
                    1f,
                    null,
                    null,
                    null,
                    DynamicsRagdollRoot.Simulated,
                    null,
                    null,
                    0f,
                    authoredRagdoll,
                    deathImpulse);
            }

            _ragdolls.SyncRagdoll(key, drawn.Figure, desired);

            if (features.FigureSeveredParts.TryGetValue(key, out List<SeveredFigurePart>? severed) && severed.Count > 0)
            {
                _ragdolls.SyncSeveredParts(key, drawn.Figure, BuildSeveredSpecs(severed));
            }
        }
    }

    internal static JsonElement? ReadAuthoredRagdoll(Definition? sheet) =>
        sheet is not null
        && sheet.Json.TryGetProperty("figure", out JsonElement figEl) && figEl.ValueKind == JsonValueKind.Object
        && figEl.TryGetProperty("ragdoll", out JsonElement ragEl) && ragEl.ValueKind == JsonValueKind.Object
            ? ragEl
            : null;

    internal static RagdollDesiredSpec BuildRagdollSpec(FigureRagdollState state, JsonElement? authoredRagdoll)
    {
        DynamicsRagdollRoot root = string.Equals(state.RootMode, "kinematic", StringComparison.OrdinalIgnoreCase)
            ? DynamicsRagdollRoot.Kinematic
            : DynamicsRagdollRoot.Simulated;
        Vector3? wind = state.WindX is double wx && state.WindY is double wy && state.WindZ is double wz
            ? new Vector3((float)wx, (float)wz, (float)wy) // Tales (X east, Y south, Z up) -> Engine (X east, Y up, Z south)
            : null;
        RagdollImpulseSpec? impulse = state.LastImpulse is FigureRagdollImpulse imp
            ? new RagdollImpulseSpec(
                imp.Sequence,
                imp.Bone,
                imp.PosX is double px && imp.PosY is double py && imp.PosZ is double pz
                    ? new Vector3((float)px, (float)pz, (float)py)
                    : null,
                new Vector3((float)imp.DirX, (float)imp.DirZ, (float)imp.DirY))
            : null;
        return new RagdollDesiredSpec(
            state.Mode,
            state.Blend,
            state.Stiffness,
            state.Damping,
            state.MaxTorque,
            root,
            state.Preset,
            wind,
            state.WindDrag ?? 0.5f,
            authoredRagdoll,
            impulse);
    }

    internal static List<SeveredPartSpec> BuildSeveredSpecs(IReadOnlyList<SeveredFigurePart> parts)
    {
        List<SeveredPartSpec> specs = new(parts.Count);
        foreach (SeveredFigurePart p in parts)
        {
            specs.Add(new SeveredPartSpec(
                p.Sequence,
                p.Bone,
                new Vector3((float)p.VelX, (float)p.VelZ, (float)p.VelY),
                new Vector3((float)p.AngX, (float)p.AngZ, (float)p.AngY),
                p.Length,
                p.Radius,
                p.Mass));
        }

        return specs;
    }

    private void RetireDrawn(Drawn drawn)
    {
        if (drawn.PhysicsKey is string key)
        {
            _ragdolls?.RemoveFigure(key);
        }

        drawn.Figure.Retire(_retired);
        if (drawn.Attachments is SocketAttachments atts)
        {
            atts.Clear();
            _retired.Add(atts);
        }
    }

    public void Dispose()
    {
        Clear();
        RetireShotMeshes();
        ReleaseRetired();
        _fx.Dispose();
    }

    /// <summary>
    /// The scene point and yaw of a body standing on cell (<paramref name="x"/>, <paramref name="y"/>)
    /// in <paramref name="slots"/>: the cell's centre moved by the slots' mean offset, on the ground there.
    /// </summary>
    public static Pose Place(SlotLayout layout, int x, int y, IReadOnlyList<string> slots, Facing facing, Func<float, float, float> groundAt)
    {
        float dx = 0f;
        float dz = 0f;
        int count = 0;
        foreach (SlotLayout.Slot slot in layout.Slots.Where(slot => slots.Contains(slot.Id)))
        {
            dx += (float)slot.X;
            dz += (float)slot.Y;
            count++;
        }

        float px = x + 0.5f + (count > 0 ? dx / count : 0f);
        float pz = y + 0.5f + (count > 0 ? dz / count : 0f);
        return new Pose(new Vector3(px, groundAt(px, pz), pz), Yaw(facing));
    }

    /// <summary>A facing as a figure's yaw: radians about +Y, 0 looking south (+Z).</summary>
    public static float Yaw(Facing facing) => facing switch
    {
        Facing.East => MathF.PI * 0.5f,
        Facing.North => MathF.PI,
        Facing.West => -MathF.PI * 0.5f,
        _ => 0f,
    };

    /// <summary>
    /// Converts continuous compass yaw (degrees clockwise from North / -Z: 0°=N, 90°=E, 180°=S, 270°=W)
    /// into figure yaw (radians about +Y, 0 looking south / +Z, matching <see cref="Yaw(Facing)"/>).
    /// </summary>
    public static float WorldYaw(double compassDegrees) => MathF.PI - (float)(compassDegrees * Math.PI / 180.0);

    /// <summary>The party body's move: the cell and facing it ends on, its length and how far into it play is, and a key naming it.</summary>
    public sealed record PartyMove(int X, int Y, Facing Facing, float Seconds, float Elapsed, string Key);

    /// <summary>Where a body stands in the scene and which way it looks.</summary>
    public readonly record struct Pose(Vector3 Ground, float Yaw);

    private static float Elapsed(long nowMs, long startMs) => Math.Max(0f, (nowMs - startMs) / 1000f);

    private static float ShortestTurn(float radians)
    {
        float turn = radians % (MathF.PI * 2f);
        return turn > MathF.PI ? turn - (MathF.PI * 2f) : turn < -MathF.PI ? turn + (MathF.PI * 2f) : turn;
    }

    private static bool FaceRight(IFigure figure, float yaw) => figure.Solid || MathF.Sin(yaw) >= 0f ? figure.FacesRight : !figure.FacesRight;

    /// <summary>The figure someone who stands by themselves gives their body, over the one its definition has, or null.</summary>
    private static Definition? LookOf(CampaignRunner runner, TacticalBody body) => body.IsPerson ? runner.Actors.SpriteOf(body.Id) : null;

    private (IFigure Figure, Definition? Sheet) Figure(AreaScene scene, BodyPlacement placement, TacticalBody body, Definition? look)
    {
        GameAreaContext ctx = scene.Game();
        if (placement.CompanionId is string companionId
            && ctx.Runner.State.Party.FirstOrDefault(member => member.Id == companionId) is Character companion)
        {
            HotbarDomain.ResolveActiveSlot(ctx.Rules, ctx.Runner.State, companion, out ItemCopy? activeWeapon);
            if (CharacterFigure.Dress(ctx.Rules, companion, activeWeapon?.Item) is FigureDress dress
                && _renderers.CreateFigure(GameAreaScene.CreateFigureRequest(ctx.Rules, ctx.Set, dress.Sheet, dress.Params, FigureBillboard.Upright, dress.Colors)) is IFigure companionFigure)
            {
                return (companionFigure, dress.Sheet);
            }
        }

        FigureDress? worn = look is not null && ctx.Runner.State.Characters.AllCharacters.Find(body.Id) is Character person
            ? CharacterFigure.DressIn(ctx.Rules, person, look)
            : null;
        if (look is null
            && _cubeObjects is not null
            && ctx.Rules.CubeObjectFigures.TryGetValue((Definition)placement.Body, out CubeObjectFigureBinding? cubeBinding)
            && _cubeObjects.CreateFigure(ctx.Rules, ctx.Set, ctx.Area, cubeBinding.Asset, cubeBinding.SurfaceSet, cubeBinding.Materials, (float)cubeBinding.Scale) is CubeObjectFigure cubeFigure)
        {
            return (cubeFigure, cubeBinding.Asset);
        }

        if ((look ?? ctx.Rules.Figures.GetValueOrDefault((Definition)placement.Body)) is Definition sheet
            && Media.MediaOf(sheet) != "cube_object"
            && _renderers.CreateFigure(GameAreaScene.CreateFigureRequest(ctx.Rules, ctx.Set, sheet, worn?.Params ?? NoWardrobe, FigureBillboard.Upright, worn?.Colors)) is IFigure figure)
        {
            return (figure, sheet);
        }

        return (new BoxFigure(_engine.Graphics, _ids.Objects.Take(), new Color(0.62f, 0.58f, 0.5f, 1f), new Vector3(0.34f, 0.7f, 0.34f)), null);
    }

    /// <summary>
    /// Resolves combined runtime animation clip overrides and hidden part/joint names for a figure from
    /// authored <c>figure.condition_clips</c> / <c>figure.condition_hide_parts</c> plus script-driven
    /// <c>set_figure_clips</c> / <c>set_figure_parts</c> state (#11961, #11962).
    /// </summary>
    internal static void ResolveFigureOverrides(
        Definition? sheet,
        IEnumerable<Definition> conditions,
        FeatureState features,
        string targetKey,
        out Dictionary<string, string> clipOverrides,
        out HashSet<string> hiddenParts)
    {
        clipOverrides = new Dictionary<string, string>(StringComparer.Ordinal);
        hiddenParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (sheet is not null && sheet.Json.TryGetProperty("figure", out JsonElement figEl) && figEl.ValueKind == JsonValueKind.Object)
        {
            List<Definition> activeConds = conditions as List<Definition> ?? conditions.ToList();
            if (activeConds.Count > 0)
            {
                if (figEl.TryGetProperty("condition_clips", out JsonElement ccEl) && ccEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (Definition cond in activeConds)
                    {
                        foreach (JsonProperty entry in ccEl.EnumerateObject())
                        {
                            if (!MatchesConditionKey(cond, entry.Name) || entry.Value.ValueKind != JsonValueKind.Object)
                            {
                                continue;
                            }

                            foreach (JsonProperty clipMap in entry.Value.EnumerateObject())
                            {
                                if (clipMap.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(clipMap.Value.GetString()))
                                {
                                    clipOverrides[clipMap.Name] = clipMap.Value.GetString()!.Trim();
                                }
                            }
                        }
                    }
                }

                if (figEl.TryGetProperty("condition_hide_parts", out JsonElement chpEl) && chpEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (Definition cond in activeConds)
                    {
                        foreach (JsonProperty entry in chpEl.EnumerateObject())
                        {
                            if (!MatchesConditionKey(cond, entry.Name) || entry.Value.ValueKind != JsonValueKind.Array)
                            {
                                continue;
                            }

                            foreach (JsonElement partEl in entry.Value.EnumerateArray())
                            {
                                if (partEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(partEl.GetString()))
                                {
                                    hiddenParts.Add(partEl.GetString()!.Trim());
                                }
                            }
                        }
                    }
                }
            }
        }

        // Script-driven overrides layer on top of condition rules.
        if (features.FigureClipOverrides.TryGetValue(targetKey, out Dictionary<string, string>? scriptClips))
        {
            foreach ((string clip, string replacement) in scriptClips)
            {
                clipOverrides[clip] = replacement;
            }
        }

        if (features.FigureHiddenParts.TryGetValue(targetKey, out SortedSet<string>? scriptParts))
        {
            foreach (string part in scriptParts)
            {
                hiddenParts.Add(part);
            }
        }
    }

    private static bool MatchesConditionKey(Definition condition, string key) =>
        string.Equals(condition.QualifiedId, key, StringComparison.OrdinalIgnoreCase)
        || string.Equals(condition.Id, key, StringComparison.OrdinalIgnoreCase);

    /// <summary>An action enters a phase: the actor's figure plays the phase's clip over it, and the action's cue beat for the phase plays.</summary>
    private void StartPhase(AreaScene scene, ActionPhaseFact phase, long nowMs, Vector3 eye, Vector3 look, string? partyBody, Func<string?, Vector3>? partySocketAnchor)
    {
        float seconds = phase.DurationMs / 1000f;
        float elapsed = Elapsed(nowMs, phase.StartMs);
        _bodies.TryGetValue(phase.Body, out Drawn? drawn);
        if (drawn is not null && !drawn.Dead)
        {
            string local = phase.Action[(phase.Action.IndexOf(':') + 1)..];
            string clip = drawn.Figure.HasAnimation($"{local}.{phase.Phase}") ? $"{local}.{phase.Phase}"
                : drawn.Figure.HasAnimation(phase.Phase) ? phase.Phase
                : (phase.Phase is "windup" or "commit" or "effect") && drawn.Figure.HasAnimation("attack") ? "attack"
                : phase.Phase;
            drawn.PlayTimedOrDefer(clip, seconds, elapsed);
        }

        // Earlier phases' FX play out unless the action is cut short.
        GameAreaContext ctx = scene.Game();
        RuleSet rules = ctx.Rules;
        if (rules.Find(TacticsActionTypes.TimedAction, phase.Action, out _) is not Definition action
            || !rules.TimedActionFxCues.TryGetValue(action, out Definition? cue)
            || !cue.Json.TryGetProperty(phase.Phase, out JsonElement beat))
        {
            return;
        }

        string path = $"$.{phase.Phase}";
        Vector3 facing = drawn is null ? look : drawn.Facing;

        bool isPartyPhase = partyBody is not null && string.Equals(phase.Body, partyBody, StringComparison.Ordinal);
        float forward = beat.TryGetProperty("forward", out JsonElement forwardEl) ? (float)forwardEl.GetDouble() : 0f;
        if (rules.TryReference(cue, $"{path}.fx") is Definition fx && (drawn is not null || isPartyPhase))
        {
            string? socket = beat.TryGetProperty("socket", out JsonElement socketEl) ? socketEl.GetString() : null;
            Vector3 anchor = drawn is not null
                ? drawn.Figure.Anchor(socket)
                : partySocketAnchor is not null && !string.IsNullOrEmpty(socket)
                    ? partySocketAnchor(socket)
                    : eye + (look * 0.55f) - new Vector3(0f, 0.25f, 0f);
            float decal = beat.TryGetProperty("decal_duration", out JsonElement decalEl) ? (float)decalEl.GetDouble() : 6f;
            Vector3 fxOrigin = anchor + (facing * forward);
            LastPhaseFxAnchor = fxOrigin;
            CombatChoreography.PlayedFx played = _fx.Play(rules, ctx.Set, fx, fxOrigin, MathF.Max(seconds, PhaseFxSeconds), decal);
            (string, string) key = (phase.Body, phase.Actor);
            if (!_actorFx.TryGetValue(key, out List<CombatChoreography.PlayedFx>? list))
            {
                _actorFx[key] = list = [];
            }

            list.Add(played);
        }

        if (rules.TryReference(cue, $"{path}.sound") is Definition sound)
        {
            _playSound(ctx.Set, sound);
        }

        if (drawn is not null && !drawn.Dead && beat.TryGetProperty("lunge", out JsonElement lungeEl) && lungeEl.GetDouble() > 0)
        {
            _pending.Add(new Pending(drawn, default, default, MathF.Max(seconds, 0.2f), elapsed, TweenEasing.Linear, facing * (float)lungeEl.GetDouble(), (phase.Body, phase.Actor)));
        }
    }

    /// <summary>
    /// A blow or shot from a timed action struck a body: the action's <c>hit</c> beat plays
    /// at it (its figure's middle, the party's ahead of the camera, or else its cell).
    /// </summary>
    private static (float HitFlashMs, float HitRecoil, float Shake, float CameraKick, float HitStopMs) ReadHitFeel(RuleSet rules, BodyHitFact hit, bool isPartyStruck)
    {
        float flashMs = 85f;
        float recoil = 0.35f;
        float shake = isPartyStruck ? 0.24f : 0f;
        float kick = 0f;
        float hitStopMs = 0f;
        if (rules.Find(TacticsActionTypes.TimedAction, hit.Source, out _) is Definition action
            && rules.TimedActionFxCues.TryGetValue(action, out Definition? cue)
            && cue.Json.TryGetProperty("hit", out JsonElement beat))
        {
            if (beat.TryGetProperty("hit_flash_ms", out JsonElement flashEl))
            {
                flashMs = Math.Clamp((float)flashEl.GetDouble(), 0f, 500f);
            }

            if (beat.TryGetProperty("hit_recoil", out JsonElement recoilEl))
            {
                recoil = Math.Clamp((float)recoilEl.GetDouble(), 0f, 1f);
            }

            if (beat.TryGetProperty("shake", out JsonElement shakeEl))
            {
                shake = MathF.Max(shake, Math.Clamp((float)shakeEl.GetDouble(), 0f, 1f));
            }

            if (beat.TryGetProperty("camera_kick", out JsonElement kickEl))
            {
                kick = Math.Clamp((float)kickEl.GetDouble(), -1f, 1f);
            }

            if (beat.TryGetProperty("hit_stop_ms", out JsonElement hsEl))
            {
                hitStopMs = Math.Clamp((float)hsEl.GetDouble(), 0f, 250f);
            }
        }

        return (flashMs, recoil, shake, kick, hitStopMs);
    }

    /// <summary>Where a hit on the party is shown: <see cref="StruckAhead"/> along its look, or just before a wall that is nearer.</summary>
    internal static Vector3 StruckAt(CampaignRunner runner, Definition area, Vector3 eye, Vector3 look)
    {
        const float toCellEdge = 0.5f;
        bool cells = !ContinuousAreaConfig.IsContinuous(area);
        SightLine line = runner.World.Trace(Place(eye), Place(eye + (look * (StruckAhead + StruckOffWall))));
        float free = !line.Blocked ? StruckAhead + StruckOffWall
            : cells || line.Points.Count == 0 ? toCellEdge
            : Vector3.Distance(eye, line.Points[^1].InEngine());
        return eye + (look * MathF.Max(0f, free - StruckOffWall));

        WorldPoint Place(Vector3 at) => cells
            ? new WorldPoint(area.QualifiedId, MathF.Floor(at.X), MathF.Floor(at.Z), 0)
            : new WorldPoint(area.QualifiedId, at.X, at.Z, at.Y);
    }

    private void PlayHit(AreaScene scene, BodyHitFact hit, Vector3 cell, Vector3? party)
    {
        GameAreaContext ctx = scene.Game();
        RuleSet rules = ctx.Rules;
        if (rules.Find(TacticsActionTypes.TimedAction, hit.Source, out _) is not Definition action
            || !rules.TimedActionFxCues.TryGetValue(action, out Definition? cue)
            || !cue.Json.TryGetProperty("hit", out JsonElement beat))
        {
            return;
        }

        if (rules.TryReference(cue, "$.hit.fx") is Definition fx)
        {
            Vector3 at = party
                ?? (_bodies.TryGetValue(hit.Struck, out Drawn? drawn) ? drawn.Figure.Anchor(beat.TryGetProperty("socket", out JsonElement socket) ? socket.GetString() : null) : cell + new Vector3(0f, 0.6f, 0f));
            float decal = beat.TryGetProperty("decal_duration", out JsonElement decalEl) ? (float)decalEl.GetDouble() : 6f;
            _fx.Play(rules, ctx.Set, fx, at, PhaseFxSeconds, decal);
        }

        if (rules.TryReference(cue, "$.hit.sound") is Definition sound)
        {
            _playSound(ctx.Set, sound);
        }
    }

    private void PlayWorldHit(AreaScene scene, string? source, double? hitX, double? hitY, double? hitZ, int? cellX, int? cellY, Func<float, float, float> groundAt)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return;
        }

        if (hitX is null && cellX is null)
        {
            return;
        }

        GameAreaContext ctx = scene.Game();
        RuleSet rules = ctx.Rules;
        if (rules.Find(TacticsActionTypes.TimedAction, source, out _) is not Definition action
            || !rules.TimedActionFxCues.TryGetValue(action, out Definition? cue))
        {
            return;
        }

        string beatName;
        JsonElement beat;
        if (cue.Json.TryGetProperty("world_hit", out beat))
        {
            beatName = "world_hit";
        }
        else if (cue.Json.TryGetProperty("hit", out beat))
        {
            beatName = "hit";
        }
        else
        {
            return;
        }

        float wx = hitX is double hx ? (float)hx : (cellX ?? 0) + 0.5f;
        float wz = hitY is double hy ? (float)hy : (cellY ?? 0) + 0.5f;
        float wy = hitZ is double hz ? (float)hz : groundAt(wx, wz) + 0.5f;
        Vector3 at = new(wx, wy, wz);

        if (rules.TryReference(cue, $"$.{beatName}.fx") is Definition fx)
        {
            float decal = beat.TryGetProperty("decal_duration", out JsonElement decalEl) ? (float)decalEl.GetDouble() : 6f;
            _fx.Play(rules, ctx.Set, fx, at, PhaseFxSeconds, decal);
        }

        if (rules.TryReference(cue, $"$.{beatName}.sound") is Definition sound)
        {
            _playSound(ctx.Set, sound);
        }
    }

    /// <summary>An action was cut short: its FX and lunge tweens stop immediately and the figure goes back to standing.</summary>
    private void CancelAction(string body, string actor)
    {
        if (_actorFx.Remove((body, actor), out List<CombatChoreography.PlayedFx>? played))
        {
            played.ForEach(_fx.Stop);
        }

        // Its lunge ends with it: one not started yet is dropped, one under way is cancelled.
        _pending.RemoveAll(pending => pending.Owner == (body, actor));
        if (_lunges.Remove((body, actor), out List<TweenHandle>? lunges))
        {
            CancelLunges(lunges);
        }

        if (_bodies.TryGetValue(body, out Drawn? drawn) && !drawn.Dead)
        {
            drawn.Stand("idle");
        }
    }

    /// <summary>An action finished normally: detach tracking and return the figure to standing while letting playing FX and lunges finish naturally.</summary>
    private void FinishAction(string body, string actor)
    {
        _actorFx.Remove((body, actor));
        _lunges.Remove((body, actor));
        if (_bodies.TryGetValue(body, out Drawn? drawn) && !drawn.Dead)
        {
            drawn.Stand("idle");
        }
    }

    private void CancelBodyLunges(string body)
    {
        foreach ((string Body, string Actor) key in _lunges.Keys.Where(k => k.Body == body).ToList())
        {
            if (_lunges.Remove(key, out List<TweenHandle>? lunges))
            {
                CancelLunges(lunges);
            }
        }
    }

    private void CancelLunges(List<TweenHandle> lunges)
    {
        foreach (TweenHandle lunge in lunges)
        {
            if (_engine.Tween.Read(lunge).State is TweenState.Playing or TweenState.Paused)
            {
                _engine.Tween.Control(new TweenControlRequest(lunge, TweenControl.Cancel));
            }
        }
    }

    private sealed class Drawn(IFigure figure)
    {
        public IFigure Figure { get; } = figure;

        /// <summary>The motion (kind and start) already tweened, so the next update doesn't start it again.</summary>
        public string? MotionKey { get; set; }

        /// <summary>The looping animation it stands or walks in, or null while an action's clip plays.</summary>
        public string? Standing { get; set; }

        public void Stand(string animation)
        {
            if (Dead)
            {
                return;
            }

            if (Standing != animation)
            {
                Standing = animation;
                if (HitStopRemaining > 0f)
                {
                    PendingClip = (animation, true, null, 0f);
                }
                else
                {
                    Figure.Play(animation, loop: true);
                }
            }
        }

        public void PlayTimedOrDefer(string clip, float seconds, float elapsed)
        {
            Standing = null;
            if (HitStopRemaining > 0f)
            {
                PendingClip = (clip, false, seconds, elapsed);
            }
            else
            {
                Figure.PlayTimed(clip, seconds, elapsed);
            }
        }

        public void FlushPendingClip()
        {
            if (PendingClip is not { } pending)
            {
                return;
            }

            PendingClip = null;
            if (Dead)
            {
                return;
            }

            if (pending.TimedDuration is float dur)
            {
                Figure.PlayTimed(pending.Clip, dur, pending.TimedElapsed);
            }
            else
            {
                Figure.Play(pending.Clip, loop: pending.Loop);
            }
        }

        /// <summary>Which way the body faces as a flat unit vector, where it stands now (flat figures don't turn their placement).</summary>
        public Vector3 Facing { get; set; } = Vector3.UnitZ;

        /// <summary>Last world position shown, used to drive continuous 3D interpolation and walk animation.</summary>
        public Vector3 LastGround { get; set; }

        public float LastYaw { get; set; }

        public bool HasLastGround { get; set; }

        /// <summary>How far water and blasts had taken it when it was last shown.</summary>
        public SpatialVec3 Taken { get; set; }

        public bool WalkedThisShow { get; set; }

        /// <summary>Where the glide to its last place began, and when on the clock it begins and ends.</summary>
        public Pose GlideFrom { get; set; }

        public long GlideStartMs { get; set; }

        public long GlideEndMs { get; set; }

        /// <summary>Where it is drawn at <paramref name="nowMs"/>, on its way to its last place or there.</summary>
        public Pose At(long nowMs)
        {
            float left = nowMs >= GlideEndMs ? 0f : MathF.Min(1f, (GlideEndMs - nowMs) / (float)(GlideEndMs - GlideStartMs));
            return new Pose(Vector3.Lerp(LastGround, GlideFrom.Ground, left), LastYaw + (ShortestTurn(GlideFrom.Yaw - LastYaw) * left));
        }

        /// <summary>Clock ms until which a continuous moving body holds its looping walk clip between think_ms ticks.</summary>
        public long WalkHoldUntilMs { get; set; }

        /// <summary>Remaining world-clock seconds to hold the looping walk clip so paused characters transition cleanly to idle.</summary>
        public float WalkHoldRemaining { get; set; }

        /// <summary>Whether this figure is playing/holding its death clip as a defeated corpse.</summary>
        public bool Dead { get; set; }

        /// <summary>Whether this figure lingers on its final death frame after defeat (false for destructible props/hazards).</summary>
        public bool KeepCorpse { get; set; } = true;

        /// <summary>Simulation clock ms at which a non-corpse defeated figure retires once its death clip finishes.</summary>
        public long? DespawnAtMs { get; set; }

        /// <summary>Remaining world seconds before a non-corpse defeated figure retires.</summary>
        public float? DespawnRemaining { get; set; }

        /// <summary>Clock ms until which a hit-triggered pain recoil clip holds before returning to idle/walk.</summary>
        public long PainUntilMs { get; set; }

        /// <summary>Remaining world seconds to keep the white additive hit-flash active on this figure (#11882).</summary>
        public float HitFlashRemaining { get; set; }

        /// <summary>Remaining presentation seconds to hold this figure's flinch animation paused for hit-stop (#12153).</summary>
        public float HitStopRemaining { get; set; }

        /// <summary>True on the impact update where hit-stop began so the impact frame holds before timing down (#12153).</summary>
        public bool HitStopJustStarted { get; set; }

        /// <summary>Clip transition deferred while hit-stop holds the impact pose, reconciled on release (#12153).</summary>
        public (string Clip, bool Loop, float? TimedDuration, float TimedElapsed)? PendingClip { get; set; }

        /// <summary>Cached facing polarity for socket attachment emission (#11952).</summary>
        public bool FaceRight { get; set; } = true;

        /// <summary>Optional socket-mounted equipment attachments (weapons/gear) riding this body's joints (#11952).</summary>
        public SocketAttachments? Attachments { get; set; }

        /// <summary>Figure asset definition used to resolve condition-driven clip overrides and part masks (#11962).</summary>
        public Definition? Sheet { get; init; }

        /// <summary>The figure someone gives their body (<see cref="LookOf"/>), or null for the body's own.</summary>
        public Definition? Look { get; init; }

        public bool RagdollOnDeath { get; init; }

        public string? PhysicsKey { get; init; }

        public bool AutoRagdollActive { get; set; }

        public ulong AutoRagdollSeq { get; set; }

        public Vector3? LastHitImpulse { get; set; }
    }

    private static (float X, float Y) ResolveFocus(string? partyBody, SortedDictionary<string, TacticalBody> bodies, CampaignRunner runner, Vector3 eye)
    {
        if (partyBody is not null && bodies.TryGetValue(partyBody, out TacticalBody? pBody))
        {
            return BodyPosition(pBody);
        }

        if (ContinuousWorldDomain.ActivePose(runner.State) is WorldPose pose)
        {
            return ((float)pose.Point.X, (float)pose.Point.Y);
        }

        return (eye.X, eye.Z);
    }

    private static (float X, float Y) BodyPosition(TacticalBody body) =>
        body.HasWorldPose
            ? ((float)body.WorldX!.Value, (float)body.WorldY!.Value)
            : (body.Pose.X + 0.5f, body.Pose.Y + 0.5f);

    /// <summary>A tween to start after the publish: a move from <paramref name="From"/> to <paramref name="To"/>, a lunge, or a hit-recoil impulse (#11882).</summary>
    private sealed record Pending(Drawn Body, Pose From, Pose To, float Seconds, float Elapsed, TweenEasing Easing, Vector3? Lunge, (string Body, string Actor)? Owner = null, float HitRecoil = 0f);
}

/// <summary>
/// Proximity-ring GPU figure pooling policy shared by <see cref="TacticalFigures"/> and <c>SceneView.ShowActors</c>.
/// Keeps Core CPU schedule/AI simulation running for every continent character while realizing GPU figures only inside
/// <see cref="ActiveRadius"/> and retiring them beyond <see cref="EvictRadius"/>.
/// </summary>
internal readonly record struct FigureStreamingRing(bool Enabled, float ActiveRadius, float EvictRadius)
{
    public static FigureStreamingRing Disabled => new(false, float.PositiveInfinity, float.PositiveInfinity);

    public bool WithinActive(float x, float y, float focusX, float focusY) =>
        !Enabled || MathF.Max(MathF.Abs(x - focusX), MathF.Abs(y - focusY)) <= ActiveRadius;

    public bool ExceedsEvict(float x, float y, float focusX, float focusY) =>
        Enabled && MathF.Max(MathF.Abs(x - focusX), MathF.Abs(y - focusY)) > EvictRadius;

    public static FigureStreamingRing Resolve(RuleSet rules, Definition area, int totalCount)
    {
        if (PlaceMeshSectors.ManifestOf(rules, area) is SectorManifest manifest)
        {
            float active = (manifest.ActiveRadius + 0.5f) * manifest.SectorSize;
            float evict = (manifest.HysteresisRadius + 0.5f) * manifest.SectorSize;
            return new FigureStreamingRing(true, active, MathF.Max(evict, active + manifest.SectorSize));
        }

        if (totalCount > 48 && AreaMaxExtent(area) > 128)
        {
            return new FigureStreamingRing(true, 128f, 192f);
        }

        return Disabled;
    }

    private static double AreaMaxExtent(Definition area)
    {
        if (area.Json.TryGetProperty("terrain", out JsonElement terrain)
            && terrain.ValueKind == JsonValueKind.Object
            && terrain.TryGetProperty("size", out JsonElement tSize)
            && tSize.ValueKind == JsonValueKind.Array
            && tSize.GetArrayLength() >= 2)
        {
            return Math.Max(tSize[0].GetDouble(), tSize[1].GetDouble());
        }

        if (area.Json.TryGetProperty("tilemap", out JsonElement tilemap)
            && tilemap.ValueKind == JsonValueKind.Object
            && tilemap.TryGetProperty("size", out JsonElement tmSize)
            && tmSize.ValueKind == JsonValueKind.Array
            && tmSize.GetArrayLength() >= 2)
        {
            return Math.Max(tmSize[0].GetDouble(), tmSize[1].GetDouble());
        }

        if (area.Json.TryGetProperty("continuous", out JsonElement cont)
            && cont.ValueKind == JsonValueKind.Object
            && cont.TryGetProperty("bounds", out JsonElement bounds)
            && bounds.TryGetProperty("min", out JsonElement min)
            && bounds.TryGetProperty("max", out JsonElement max))
        {
            return Math.Max(max[0].GetDouble() - min[0].GetDouble(), max[1].GetDouble() - min[1].GetDouble());
        }

        if (area.Json.TryGetProperty("map", out JsonElement map)
            && map.ValueKind == JsonValueKind.Array
            && map.GetArrayLength() > 0)
        {
            int rows = map.GetArrayLength();
            int cols = map[0].GetString()?.Length ?? 0;
            return Math.Max(rows, cols);
        }

        return 0;
    }
}
