using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Presentation.Scene;

namespace RustyTales.Presentation;

/// <summary>
/// Presentation-only combat choreography beat queue, persistent condition auras,
/// 3D projectiles/arcs/beams, impact bursts, camera shake, and ground decals
/// for <see cref="CombatScene"/>. Never gates or mutates Core combat simulation.
/// </summary>
public sealed class CombatChoreography : IDisposable
{

    private readonly IEngineContext _engine;
    private readonly EnvironmentalFx _fxHost;
    private readonly Func<ModuleSet, Definition, RenderResource?> _textureFor;
    private readonly Action<ModuleSet, Definition>? _playSound;

    private readonly Queue<Beat> _queue = [];
    private Beat? _active;
    private BeatPhase _phase = BeatPhase.None;
    private float _phaseElapsed;
    private float _phaseDuration;

    private readonly List<TransientFx> _transients = [];
    private readonly List<ActiveTravel> _travels = [];
    private readonly Dictionary<(string CombatantId, string ConditionId), ActiveAura> _auras = [];
    private readonly List<ActiveDecal> _decals = [];
    private readonly List<IDisposable> _retired = [];

    private RenderResource? _decalAtlasTex;
    private bool _decalAtlasBound;
    private int _observedFacts;
    private string? _fightKey;
    private double _elapsedSeconds;

    private float _shakeRemaining;
    private float _shakeDuration;
    private float _shakeAmplitude;
    private ulong _nextObjectOffset;
    private ulong _nextEmitterOffset;
    private ulong _nextLightOffset;
    private ulong _nextDecalOffset;

    private readonly IdBlock _objectIds;
    private readonly IdBlock _emitterIds;
    private readonly IdBlock _lightIds;
    private readonly IdBlock _decalIds;

    public CombatChoreography(
        IEngineContext engine,
        SceneIds ids,
        EnvironmentalFx fxHost,
        Func<ModuleSet, Definition, RenderResource?> textureFor,
        Action<ModuleSet, Definition>? playSound = null)
    {
        _engine = engine;
        // Short-lived beats (projectiles, bursts, flashes, decals) go round these rings; one is long gone before its ID comes round again.
        _objectIds = ids.Objects.Reserve(2_000);
        _emitterIds = ids.Emitters.Reserve(2_000);
        _lightIds = ids.Lights.Reserve(400);
        _decalIds = ids.Decals.Reserve(500);
        _fxHost = fxHost;
        _textureFor = textureFor;
        _playSound = playSound;
    }

    public int QueuedBeats => _queue.Count + (_active is not null ? 1 : 0);

    public int ActiveTravelCount => _travels.Count;

    public int ActiveAuraCount => _auras.Count;

    public int ActiveDecalCount => _decals.Count;

    public bool HasActiveMotion => _active is not null || _queue.Count > 0 || _travels.Count > 0 || _transients.Count > 0 || _shakeRemaining > 0f;

    public Vector3 CameraShakeOffset
    {
        get
        {
            if (_shakeRemaining <= 0f || _shakeDuration <= 0f || _shakeAmplitude <= 0f)
            {
                return Vector3.Zero;
            }

            float decay = Math.Clamp(_shakeRemaining / _shakeDuration, 0f, 1f);
            float t = (float)_elapsedSeconds * 55f;
            float mag = _shakeAmplitude * 0.085f * decay;
            return new Vector3(MathF.Sin(t * 1.13f) * mag, MathF.Cos(t * 1.71f) * mag * 0.7f, 0f);
        }
    }

    public bool IsActorLunging(string combatantId) =>
        _active is not null
        && _phase is BeatPhase.Cast or BeatPhase.Travel or BeatPhase.Impact
        && _active.CasterId == combatantId;

    public string? ActiveAnimationOverride(string combatantId)
    {
        if (_active is null)
        {
            return null;
        }

        if (_phase is BeatPhase.Cast or BeatPhase.Travel && _active.CasterId == combatantId)
        {
            return "attack";
        }

        if (_phase == BeatPhase.Impact)
        {
            if (_active.DamagedTargetIds.Contains(combatantId))
            {
                return "hit";
            }

            if (_active.CasterId == combatantId && _phaseElapsed <= _active.HitStop)
            {
                return "attack";
            }
        }

        return null;
    }

    /// <summary>Resets queue, transients, auras, and decals when entering a new fight or leaving combat.</summary>
    public void Reset(string? nextFightKey = null)
    {
        _queue.Clear();
        _active = null;
        _phase = BeatPhase.None;
        _phaseElapsed = 0f;
        _phaseDuration = 0f;
        _shakeRemaining = 0f;
        _shakeDuration = 0f;
        _shakeAmplitude = 0f;
        _observedFacts = 0;
        _fightKey = nextFightKey;

        foreach (ActiveTravel travel in _travels)
        {
            travel.Retire(_retired);
        }

        _travels.Clear();

        foreach (TransientFx fx in _transients)
        {
            fx.Retire(_retired);
        }

        _transients.Clear();

        foreach (ActiveAura aura in _auras.Values)
        {
            aura.Fx.Retire(_retired);
        }

        _auras.Clear();
        ClearDecals();
    }

    /// <summary>
    /// Observes the latest combat snapshot, enqueuing newly arrived facts into choreography beats
    /// and syncing persistent condition auras on live combatants.
    /// </summary>
    public void Observe(
        string fightKey,
        string presentation,
        RuleSet? rules,
        ModuleSet? set,
        CombatObservation observation,
        Func<string, string?, Vector3?> anchorFor,
        Vector3 cameraEye,
        int width,
        int depth)
    {
        if (fightKey != _fightKey)
        {
            Reset(fightKey);
        }

        if (rules is null || set is null)
        {
            _observedFacts = observation.Facts.Count;
            return;
        }

        if (observation.Facts.Count < _observedFacts)
        {
            _observedFacts = 0;
        }

        if (observation.Facts.Count > _observedFacts)
        {
            EnqueueRange(rules, set, presentation, observation, _observedFacts, observation.Facts.Count, anchorFor, cameraEye, width, depth);
            _observedFacts = observation.Facts.Count;
        }

        SyncConditionAuras(rules, set, observation, anchorFor);
    }

    /// <summary>Advances the beat queue, traveling projectiles/beams, bursts, auras, decals, and shake by <c>dt</c> seconds of world time.</summary>
    public bool Tick(
        float dt,
        PlaybackFrames? frames,
        Action<string, string>? playAnimation = null)
    {
        _elapsedSeconds += dt;
        bool changed = false;

        if (_shakeRemaining > 0f)
        {
            _shakeRemaining = MathF.Max(0f, _shakeRemaining - dt);
            changed = true;
        }

        // Advance active beat queue.
        if (_active is null && _queue.Count > 0)
        {
            StartBeat(_queue.Dequeue(), playAnimation);
            changed = true;
        }

        if (_active is not null)
        {
            _phaseElapsed += dt;
            if (_phase == BeatPhase.Travel && _travels.Count > 0)
            {
                float u = _phaseDuration > 1e-4f ? Math.Clamp(_phaseElapsed / _phaseDuration, 0f, 1f) : 1f;
                foreach (ActiveTravel travel in _travels)
                {
                    travel.Update(_engine, u, _elapsedSeconds);
                }

                changed = true;
            }

            if (_phaseElapsed >= _phaseDuration)
            {
                AdvancePhase(playAnimation);
                changed = true;
            }
        }

        // Advance transient cast/impact FX lifetimes and retire finished ones.
        for (int i = _transients.Count - 1; i >= 0; i--)
        {
            TransientFx fx = _transients[i];
            changed |= fx.Tick(_engine, frames, dt, _elapsedSeconds);
            if (fx.IsExpired)
            {
                fx.Retire(_retired);
                _transients.RemoveAt(i);
                changed = true;
            }
        }

        // Advance persistent condition aura animations and flickering lights.
        foreach (ActiveAura aura in _auras.Values)
        {
            changed |= aura.Fx.Tick(_engine, frames, dt, _elapsedSeconds);
        }

        // Expire temporary ground decals.
        for (int i = _decals.Count - 1; i >= 0; i--)
        {
            ActiveDecal decal = _decals[i];
            if (decal.RemainingSeconds > 0f)
            {
                decal.RemainingSeconds -= dt;
                if (decal.RemainingSeconds <= 0f)
                {
                    _engine.CameraView.RemoveDecal(new DecalRemoval(decal.DecalId));
                    _decals.RemoveAt(i);
                }
            }
        }

        return changed;
    }

    /// <summary>Emits active dynamic choreography objects (projectiles, beams, cast/impact/aura sprites).</summary>
    public void EmitFacts(List<AppearanceFact> facts)
    {
        foreach (ActiveTravel travel in _travels)
        {
            travel.EmitFacts(facts);
        }

        foreach (TransientFx fx in _transients)
        {
            fx.EmitFacts(facts);
        }

        foreach (ActiveAura aura in _auras.Values)
        {
            aura.Fx.EmitFacts(facts);
        }
    }

    /// <summary>Disposes retired graphics handles in reverse creation order after the next publish snapshot.</summary>
    public void ReleaseRetired()
    {
        for (int i = _retired.Count - 1; i >= 0; i--)
        {
            _retired[i].Dispose();
        }

        _retired.Clear();
    }

    public void Dispose()
    {
        Reset();
        ReleaseRetired();
    }

    private void EnqueueRange(
        RuleSet rules,
        ModuleSet set,
        string presentation,
        CombatObservation observation,
        int start,
        int end,
        Func<string, string?, Vector3?> anchorFor,
        Vector3 cameraEye,
        int width,
        int depth)
    {
        Dictionary<string, CombatantObservation> byId = observation.Combatants.ToDictionary(m => m.Id, StringComparer.Ordinal);
        int i = start;
        while (i < end)
        {
            CombatFact fact = observation.Facts[i];
            if (fact is ActionFact action)
            {
                string? casterId = action.SubjectIds.FirstOrDefault();
                List<string> targetIds = [.. action.TargetIds];
                HashSet<string> damagedIds = [];
                HashSet<string> healedIds = [];
                string? damageType = null;
                bool anyHeal = false;
                bool anyDamage = false;

                int j = i + 1;
                while (j < end && observation.Facts[j] is not ActionFact and not MoveFact and not RoundFact)
                {
                    CombatFact sub = observation.Facts[j];
                    if (sub is PortionFact portion)
                    {
                        foreach (string tid in portion.TargetIds)
                        {
                            if (!targetIds.Contains(tid))
                            {
                                targetIds.Add(tid);
                            }
                        }
                    }
                    else if (sub is DamageFact dmg)
                    {
                        anyDamage = true;
                        damageType ??= dmg.DamageType;
                        foreach (string id in dmg.SubjectIds)
                        {
                            damagedIds.Add(id);
                            if (!targetIds.Contains(id))
                            {
                                targetIds.Add(id);
                            }
                        }
                    }
                    else if (sub is HealFact heal)
                    {
                        anyHeal = true;
                        foreach (string id in heal.SubjectIds)
                        {
                            healedIds.Add(id);
                            if (!targetIds.Contains(id))
                            {
                                targetIds.Add(id);
                            }
                        }
                    }

                    j++;
                }

                ResolvedCombatFxCue cue = FxCueResolver.ResolveAction(rules, action, damageType, isHeal: anyHeal && !anyDamage);
                Vector3 origin = ResolveOrigin(casterId, cue.Cast?.Socket, presentation, byId, anchorFor, cameraEye, width, depth);
                List<Vector3> targetPoints = [];
                foreach (string tid in targetIds)
                {
                    targetPoints.Add(ResolveTarget(tid, presentation, byId, anchorFor, cameraEye, width, depth));
                }

                if (targetPoints.Count == 0 && casterId is not null)
                {
                    targetPoints.Add(origin);
                }

                bool hitsCamera = presentation == "first_person"
                    && targetIds.Any(tid => byId.TryGetValue(tid, out CombatantObservation? t) && t.Side == 0);

                // Keep queue brisk and skippable when rapid AI turns burst together.
                while (_queue.Count >= 3)
                {
                    _queue.Dequeue();
                }

                _queue.Enqueue(new Beat(
                    rules,
                    set,
                    casterId,
                    targetIds,
                    damagedIds,
                    healedIds,
                    origin,
                    targetPoints,
                    cue,
                    hitsCamera));

                i = j;
                continue;
            }

            // Standalone damage or heal without an enclosing ActionFact (e.g. burn tick or field trap).
            if (fact is DamageFact loneDmg)
            {
                ResolvedCombatFxCue cue = FxCueResolver.ResolveAction(rules, null, loneDmg.DamageType, isHeal: false);
                if (cue.Impact is not null)
                {
                    List<string> tids = [.. loneDmg.SubjectIds];
                    List<Vector3> pts = tids.Select(tid => ResolveTarget(tid, presentation, byId, anchorFor, cameraEye, width, depth)).ToList();
                    bool hitsCamera = presentation == "first_person"
                        && tids.Any(tid => byId.TryGetValue(tid, out CombatantObservation? t) && t.Side == 0);
                    _queue.Enqueue(new Beat(rules, set, null, tids, [.. tids], [], pts.FirstOrDefault(), pts, cue with { Cast = null, Travel = null }, hitsCamera));
                }
            }
            else if (fact is HealFact loneHeal)
            {
                ResolvedCombatFxCue cue = FxCueResolver.ResolveAction(rules, null, null, isHeal: true);
                if (cue.Impact is not null)
                {
                    List<string> tids = [.. loneHeal.SubjectIds];
                    List<Vector3> pts = tids.Select(tid => ResolveTarget(tid, presentation, byId, anchorFor, cameraEye, width, depth)).ToList();
                    _queue.Enqueue(new Beat(rules, set, null, tids, [], [.. tids], pts.FirstOrDefault(), pts, cue with { Cast = null, Travel = null }, false));
                }
            }

            i++;
        }
    }

    private void StartBeat(Beat beat, Action<string, string>? playAnimation)
    {
        _active = beat;
        _phaseElapsed = 0f;

        if (beat.Cue.Cast is ResolvedFxCast cast)
        {
            _phase = BeatPhase.Cast;
            _phaseDuration = MathF.Max(0.06f, cast.Duration);
            if (beat.CasterId is string cid)
            {
                playAnimation?.Invoke(cid, "attack");
            }

            if (cast.Sound is Definition sfx)
            {
                _playSound?.Invoke(beat.Set, sfx);
            }

            if (cast.Fx is Definition castFx)
            {
                SpawnTransient(beat.Rules, beat.Set, castFx, beat.Origin, MathF.Max(0.35f, cast.Duration + 0.2f), decalDuration: 0f, flashColorHex: null);
            }

            return;
        }

        if (beat.Cue.Travel is not null && beat.Targets.Count > 0)
        {
            EnterTravel(beat, playAnimation);
            return;
        }

        EnterImpact(beat, playAnimation);
    }

    private void AdvancePhase(Action<string, string>? playAnimation)
    {
        if (_active is null)
        {
            return;
        }

        if (_phase == BeatPhase.Cast)
        {
            if (_active.Cue.Travel is not null && _active.Targets.Count > 0)
            {
                EnterTravel(_active, playAnimation);
                return;
            }

            EnterImpact(_active, playAnimation);
            return;
        }

        if (_phase == BeatPhase.Travel)
        {
            ClearTravels();
            EnterImpact(_active, playAnimation);
            return;
        }

        // Impact complete: return combatants to idle unless another beat is queued.
        Beat finished = _active;
        _active = null;
        _phase = BeatPhase.None;
        _phaseElapsed = 0f;
        _phaseDuration = 0f;

        if (_queue.Count > 0)
        {
            StartBeat(_queue.Dequeue(), playAnimation);
        }
        else
        {
            if (finished.CasterId is string cid)
            {
                playAnimation?.Invoke(cid, "idle");
            }

            foreach (string tid in finished.DamagedTargetIds)
            {
                playAnimation?.Invoke(tid, "idle");
            }
        }
    }

    private void EnterTravel(Beat beat, Action<string, string>? playAnimation)
    {
        ResolvedFxTravel travel = beat.Cue.Travel!;
        _phase = BeatPhase.Travel;
        _phaseElapsed = 0f;
        if (beat.CasterId is string cid)
        {
            playAnimation?.Invoke(cid, "attack");
        }

        if (travel.Sound is Definition sfx)
        {
            _playSound?.Invoke(beat.Set, sfx);
        }

        float maxDist = 0.5f;
        foreach (Vector3 end in beat.Targets)
        {
            maxDist = MathF.Max(maxDist, Vector3.Distance(beat.Origin, end));
        }

        _phaseDuration = travel.Duration is float explicitDur
            ? MathF.Max(0.08f, explicitDur)
            : Math.Clamp(maxDist / MathF.Max(1f, travel.Speed), 0.14f, 0.70f);

        ClearTravels();
        Color color = EnvironmentalFx.ParseHexColor(travel.ColorHex);
        foreach (Vector3 target in beat.Targets)
        {
            _travels.Add(CreateTravelVisual(beat.Rules, beat.Set, travel, beat.Origin, target, color));
        }
    }

    private void EnterImpact(Beat beat, Action<string, string>? playAnimation)
    {
        _phase = BeatPhase.Impact;
        _phaseElapsed = 0f;
        ResolvedFxImpact? impact = beat.Cue.Impact;
        float duration = impact?.Duration ?? 0.22f;
        float hitStop = impact?.HitStop ?? 0.05f;
        _phaseDuration = MathF.Max(0.10f, duration + hitStop);

        foreach (string tid in beat.DamagedTargetIds)
        {
            playAnimation?.Invoke(tid, "hit");
        }

        if (impact?.Sound is Definition sfx)
        {
            _playSound?.Invoke(beat.Set, sfx);
        }

        float shake = impact?.Shake ?? 0f;
        if (beat.HitsCamera && shake <= 0f && beat.DamagedTargetIds.Count > 0)
        {
            shake = 0.28f;
        }

        if (shake > 0f)
        {
            _shakeAmplitude = MathF.Max(_shakeAmplitude, shake);
            _shakeDuration = 0.24f;
            _shakeRemaining = 0.24f;
        }

        if (impact is not null)
        {
            float fxLifetime = MathF.Max(0.55f, impact.Duration + 0.35f);
            foreach (Vector3 pt in beat.Targets)
            {
                if (impact.Fx is Definition impactFx)
                {
                    SpawnTransient(beat.Rules, beat.Set, impactFx, pt, fxLifetime, impact.DecalDuration, impact.FlashColorHex);
                }
                else if (impact.FlashColorHex is string flashHex)
                {
                    SpawnFlashLightOnly(pt, flashHex, fxLifetime * 0.6f);
                }
            }
        }
    }

    private void ClearTravels()
    {
        foreach (ActiveTravel travel in _travels)
        {
            travel.Retire(_retired);
        }

        _travels.Clear();
    }

    private void SyncConditionAuras(
        RuleSet rules,
        ModuleSet set,
        CombatObservation observation,
        Func<string, string?, Vector3?> anchorFor)
    {
        HashSet<(string, string)> desired = [];
        foreach (CombatantObservation member in observation.Combatants)
        {
            if (member.Defeated || member.Escaped || member.Conditions is null || member.Conditions.Count == 0)
            {
                continue;
            }

            foreach (string condId in member.Conditions)
            {
                if (FxCueResolver.ResolveConditionAura(rules, condId) is not ResolvedFxAura auraSpec)
                {
                    continue;
                }

                (string, string) key = (member.Id, condId);
                desired.Add(key);
                Vector3 basePos = anchorFor(member.Id, auraSpec.Socket) ?? Vector3.Zero;
                Vector3 anchor = basePos + new Vector3(auraSpec.OffsetX, auraSpec.OffsetY, auraSpec.OffsetZ);
                if (_auras.TryGetValue(key, out ActiveAura? existing))
                {
                    existing.Fx.MoveTo(_engine, anchor);
                }
                else
                {
                    TransientFx fx = BuildFxInstance(rules, set, auraSpec.Fx, anchor, lifetimeSeconds: 0f, decalDuration: 0f, flashColorHex: null);
                    _auras[key] = new ActiveAura(fx);
                    if (auraSpec.Sound is Definition sfx)
                    {
                        _playSound?.Invoke(set, sfx);
                    }
                }
            }
        }

        List<(string, string)> stale = _auras.Keys.Where(k => !desired.Contains(k)).ToList();
        foreach ((string, string) key in stale)
        {
            _auras[key].Fx.Retire(_retired);
            _auras.Remove(key);
        }
    }

    private void SpawnTransient(
        RuleSet rules,
        ModuleSet set,
        Definition fxDef,
        Vector3 anchor,
        float lifetimeSeconds,
        float decalDuration,
        string? flashColorHex)
    {
        float authoredDur = fxDef.Json.TryGetProperty("duration", out JsonElement dEl) ? (float)dEl.GetDouble() : 0f;
        float life = MathF.Max(lifetimeSeconds, authoredDur);
        _transients.Add(BuildFxInstance(rules, set, fxDef, anchor, life, decalDuration, flashColorHex));
    }

    /// <summary>
    /// Plays <paramref name="fxDef"/> at <paramref name="anchor"/> on its own, outside a beat:
    /// an action phase's FX. It lasts its authored duration or <paramref name="lifetimeSeconds"/>,
    /// whichever is longer, unless <see cref="Stop"/> ends it first.
    /// </summary>
    public PlayedFx Play(RuleSet rules, ModuleSet set, Definition fxDef, Vector3 anchor, float lifetimeSeconds, float decalDuration)
    {
        float authored = fxDef.Json.TryGetProperty("duration", out JsonElement durationEl) ? (float)durationEl.GetDouble() : 0f;
        TransientFx fx = BuildFxInstance(rules, set, fxDef, anchor, MathF.Max(lifetimeSeconds, authored), decalDuration, flashColorHex: null);
        _transients.Add(fx);
        return new PlayedFx(fx);
    }

    /// <summary>Ends an FX <see cref="Play"/> started, if it is still showing: its particles, sprites and lights go at the next publish.</summary>
    public void Stop(PlayedFx played)
    {
        TransientFx fx = (TransientFx)played.Fx;
        if (_transients.Remove(fx))
        {
            fx.Retire(_retired);
        }
    }

    /// <summary>How many FX play on their own or for a beat: when it changes, what this choreography emits changed.</summary>
    public int TransientCount => _transients.Count;

    /// <summary>An FX played on its own, for <see cref="Stop"/>.</summary>
    public sealed class PlayedFx
    {
        internal PlayedFx(object fx)
        {
            Fx = fx;
        }

        internal object Fx { get; }
    }

    private void SpawnFlashLightOnly(Vector3 anchor, string flashColorHex, float lifetimeSeconds)
    {
        ulong lightId = AllocLightId();
        Vector3 rgb = EnvironmentalFx.ParseRgb(flashColorHex);
        Light light = _engine.Graphics.CreateLight(EnvironmentalFx.PointLightRequest(lightId, true, anchor + new Vector3(0f, 0.25f, 0f), rgb, 2.2f, 3.5f));
        _transients.Add(new TransientFx(
            anchor,
            lifetimeSeconds,
            [],
            [],
            [new FxLight(light, lightId, new Vector3(0f, 0.25f, 0f), rgb, 2.2f, 3.5f, 0f, 0f, decay: true)],
            []));
    }

    private TransientFx BuildFxInstance(
        RuleSet rules,
        ModuleSet set,
        Definition fxDef,
        Vector3 anchor,
        float lifetimeSeconds,
        float decalDuration,
        string? flashColorHex)
    {
        List<FxEmitter> emitters = [];
        List<FxSprite> sprites = [];
        List<FxLight> lights = [];
        List<IDisposable> handles = [];

        if (fxDef.Json.TryGetProperty("particles", out JsonElement particlesEl))
        {
            int idx = 0;
            foreach (JsonElement p in particlesEl.EnumerateArray())
            {
                string layerPath = $"$.particles[{idx++}]";
                bool burst = p.TryGetProperty("mode", out JsonElement mEl) && mEl.GetString() == "burst";
                float rate = EnvironmentalFx.OptionalFloat(p, "rate", burst ? 0f : 10f);
                uint burstCount = (uint)Math.Max(0, EnvironmentalFx.OptionalInt(p, "burst", burst ? 12 : 0));
                uint maxParticles = (uint)Math.Clamp(EnvironmentalFx.OptionalInt(p, "max_particles", 32), 1, 1024);
                (float minLife, float maxLife) = p.TryGetProperty("lifetime", out JsonElement lt) && lt.GetArrayLength() >= 2
                    ? ((float)lt[0].GetDouble(), (float)lt[1].GetDouble())
                    : (0.4f, 0.9f);
                Vector3 velMin = EnvironmentalFx.OptionalVec3(p, "velocity_min", new Vector3(-0.3f, 0.2f, -0.3f));
                Vector3 velMax = EnvironmentalFx.OptionalVec3(p, "velocity_max", new Vector3(0.3f, 0.8f, 0.3f));
                Vector3 accel = EnvironmentalFx.OptionalVec3(p, "acceleration", Vector3.Zero);
                Vector3 localOff = EnvironmentalFx.OptionalVec3(p, "offset", Vector3.Zero);
                bool additive = p.TryGetProperty("blend", out JsonElement bEl) && bEl.GetString() == "additive";
                bool cube = p.TryGetProperty("visual", out JsonElement vEl) && vEl.GetString() == "cube";
                bool screenSize = p.TryGetProperty("size_mode", out JsonElement smEl) && smEl.GetString() == "screen";
                float softness = EnvironmentalFx.OptionalFloat(p, "softness", 0f);
                bool backdrop = EnvironmentalFx.OptionalBool(p, "backdrop", false);

                RenderResourceReference spriteRef = default;
                ushort frameCount = (ushort)Math.Clamp(EnvironmentalFx.OptionalInt(p, "frame_count", 1), 1, ushort.MaxValue);
                float flipbookFps = EnvironmentalFx.OptionalFloat(p, "flipbook_fps", 0f);
                if (!cube)
                {
                    if (rules.TryReference(fxDef, $"{layerPath}.sprite") is Definition sprAsset
                        && _textureFor(set, sprAsset) is RenderResource customTex)
                    {
                        spriteRef = customTex;
                        if (!p.TryGetProperty("frame_count", out _) && sprAsset.Json.TryGetProperty("frame_count", out JsonElement fc))
                        {
                            frameCount = (ushort)Math.Clamp(fc.GetInt32(), 1, ushort.MaxValue);
                        }
                    }
                    else
                    {
                        bool nearest = p.TryGetProperty("sampling", out JsonElement samp) && samp.GetString() == "nearest";
                        spriteRef = nearest ? _fxHost.GetPixelSquareTexture() : _fxHost.GetSoftDotTexture();
                    }
                }

                PresentationParticleScalarKey[] sizeCurve = EnvironmentalFx.ParseSizeCurve(p);
                PresentationParticleColorKey[] colorCurve = EnvironmentalFx.ParseColorCurve(p);
                ulong emitterId = AllocEmitterId();
                string signalId = $"tales.combat_fx.{fxDef.Id}.{emitterId}";
                PresentationParticleDescriptor desc = new(
                    emitterId,
                    signalId,
                    new PresentationAnchor(PresentationAnchorKind.World, anchor + localOff, 0, Vector3.Zero),
                    cube ? PresentationParticleVisual.Cube : PresentationParticleVisual.Billboard,
                    spriteRef,
                    frameCount,
                    rate,
                    burstCount,
                    minLife,
                    maxLife,
                    velMin,
                    velMax,
                    accel,
                    sizeCurve,
                    colorCurve,
                    flipbookFps,
                    emitterId,
                    maxParticles,
                    Visible: true,
                    HasCollision: false,
                    new PresentationParticleCollision(),
                    ReadOnlyMemory<PresentationParticleCollisionVolume>.Empty,
                    screenSize ? PresentationParticleSizeMode.Screen : PresentationParticleSizeMode.World,
                    additive ? PresentationParticleBlendMode.Additive : PresentationParticleBlendMode.Alpha,
                    softness,
                    backdrop);
                PresentationEmitter emitter = _engine.Presentation.CreateEmitter(desc);
                emitters.Add(new FxEmitter(emitter, desc, localOff, sizeCurve, colorCurve));
            }
        }

        if (fxDef.Json.TryGetProperty("sprites", out JsonElement spritesEl))
        {
            int idx = 0;
            foreach (JsonElement s in spritesEl.EnumerateArray())
            {
                string layerPath = $"$.sprites[{idx++}]";
                if (rules.TryReference(fxDef, $"{layerPath}.asset") is not Definition asset
                    || _textureFor(set, asset) is not RenderResource tex
                    || !rules.ImageSizes.TryGetValue(asset, out (int Width, int Height) imgSize))
                {
                    continue;
                }

                float height = EnvironmentalFx.OptionalFloat(s, "height", 0.75f);
                Vector3 localOff = EnvironmentalFx.OptionalVec3(s, "offset", Vector3.Zero);
                bool spherical = !s.TryGetProperty("billboard", out JsonElement bb) || bb.GetString() == "spherical";
                bool additive = s.TryGetProperty("blend", out JsonElement bl) && bl.GetString() == "additive";
                float softness = EnvironmentalFx.OptionalFloat(s, "softness", 0f);
                Color tint = EnvironmentalFx.ParseColor(s, "tint", new Color(1f, 1f, 1f, 1f));
                Vector3 emColor = s.TryGetProperty("emission_color", out JsonElement ec) ? EnvironmentalFx.ParseRgb(ec.GetString()!) : Vector3.Zero;
                float emIntensity = EnvironmentalFx.OptionalFloat(s, "emission_intensity", 0f);
                bool isSheet = Media.MediaOf(asset) == "sheet";
                int fw = isSheet ? asset.Json.GetProperty("frame_size")[0].GetInt32() : imgSize.Width;
                int fh = isSheet ? asset.Json.GetProperty("frame_size")[1].GetInt32() : imgSize.Height;
                Vector2 worldSize = new(height * fw / Math.Max(1, fh), height);
                int cols = Math.Max(1, imgSize.Width / Math.Max(1, fw));
                int rows = Math.Max(1, imgSize.Height / Math.Max(1, fh));
                int count = isSheet && asset.Json.TryGetProperty("frame_count", out JsonElement fc) ? fc.GetInt32() : cols * rows;
                SpriteAtlasFrame[] atlasFrames = new SpriteAtlasFrame[count];
                for (int f = 0; f < count; f++)
                {
                    atlasFrames[f] = TextureSampling.Frame(asset, (uint)f, (f % cols) * fw, (f / cols) * fh, fw, fh, imgSize, worldSize);
                }

                SpriteAtlas atlas = _engine.Graphics.CreateSpriteAtlas(new SpriteAtlasCreateRequest(tex, atlasFrames));
                handles.Add(atlas);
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
                    softness,
                    default,
                    emColor,
                    emIntensity,
                    default,
                    0f,
                    false);
                Appearance app = _engine.Graphics.CreateSpriteFromAtlas(new SpriteFromAtlasRequest(
                    atlas,
                    0,
                    new Vector2(0.5f, 0.5f),
                    Vector2.One,
                    spherical ? BillboardMode.Spherical : BillboardMode.Cylindrical,
                    SpriteSizeMode.World,
                    25,
                    SpriteDepthPolicy.Default,
                    tint,
                    mat));
                handles.Add(app);

                SpritePlayback? playback = null;
                if (isSheet && asset.Json.TryGetProperty("animations", out JsonElement anims))
                {
                    string? chosen = s.TryGetProperty("animation", out JsonElement animName) ? animName.GetString() : null;
                    JsonElement animEl = default;
                    bool found = false;
                    if (chosen is not null && anims.TryGetProperty(chosen, out animEl))
                    {
                        found = true;
                    }
                    else
                    {
                        using JsonElement.ObjectEnumerator enumerator = anims.EnumerateObject();
                        if (enumerator.MoveNext())
                        {
                            animEl = enumerator.Current.Value;
                            found = true;
                        }
                    }

                    if (found)
                    {
                        double sec = 1.0 / Math.Max(0.1, animEl.GetProperty("fps").GetDouble());
                        bool loop = !animEl.TryGetProperty("loop", out JsonElement lEl) || lEl.GetBoolean();
                        SpritePlaybackFrame[] played = animEl.GetProperty("frames").EnumerateArray()
                            .Select(i => new SpritePlaybackFrame((uint)i.GetInt32(), sec))
                            .ToArray();
                        if (played.Length > 0)
                        {
                            playback = _engine.Graphics.CreateSpritePlayback(new SpritePlaybackCreateRequest(
                                app,
                                atlas,
                                played,
                                ReadOnlyMemory<SpritePlaybackMarker>.Empty,
                                loop ? SpritePlaybackLoopMode.Loop : SpritePlaybackLoopMode.OneShot,
                                1));
                            _engine.Graphics.ControlSpritePlayback(new SpritePlaybackControlRequest(playback, SpritePlaybackControl.Start));
                            handles.Add(playback);
                        }
                    }
                }

                sprites.Add(new FxSprite(AllocObjectId(), app, playback, localOff));
            }
        }

        if (fxDef.Json.TryGetProperty("lights", out JsonElement lightsEl))
        {
            foreach (JsonElement l in lightsEl.EnumerateArray())
            {
                Vector3 color = EnvironmentalFx.ParseRgb(l.GetProperty("color").GetString()!);
                float intensity = EnvironmentalFx.OptionalFloat(l, "intensity", 1.5f);
                float range = EnvironmentalFx.OptionalFloat(l, "range", 4f);
                Vector3 localOff = EnvironmentalFx.OptionalVec3(l, "offset", new Vector3(0f, 0.3f, 0f));
                float flickerSpeed = EnvironmentalFx.OptionalFloat(l, "flicker_speed", 0f);
                float flickerAmount = EnvironmentalFx.OptionalFloat(l, "flicker_amount", 0f);
                ulong lightId = AllocLightId();
                Light light = _engine.Graphics.CreateLight(EnvironmentalFx.PointLightRequest(lightId, true, anchor + localOff, color, intensity, range));
                lights.Add(new FxLight(light, lightId, localOff, color, intensity, range, flickerSpeed, flickerAmount, decay: lifetimeSeconds > 0f));
            }
        }

        if (flashColorHex is not null && lights.Count == 0)
        {
            ulong lightId = AllocLightId();
            Vector3 rgb = EnvironmentalFx.ParseRgb(flashColorHex);
            Light light = _engine.Graphics.CreateLight(EnvironmentalFx.PointLightRequest(lightId, true, anchor + new Vector3(0f, 0.25f, 0f), rgb, 2.0f, 3.5f));
            lights.Add(new FxLight(light, lightId, new Vector3(0f, 0.25f, 0f), rgb, 2.0f, 3.5f, 0f, 0f, decay: true));
        }

        if (fxDef.Json.TryGetProperty("decals", out JsonElement decalsEl))
        {
            int idx = 0;
            foreach (JsonElement d in decalsEl.EnumerateArray())
            {
                string layerPath = $"$.decals[{idx++}]";
                if (rules.TryReference(fxDef, $"{layerPath}.asset") is Definition asset
                    && _textureFor(set, asset) is RenderResource tex)
                {
                    if (!_decalAtlasBound || _decalAtlasTex != tex)
                    {
                        _engine.CameraView.SetDecalAtlas(new DecalAtlasRequest(tex, default, default));
                        _decalAtlasTex = tex;
                        _decalAtlasBound = true;
                    }
                }
                else if (!_decalAtlasBound)
                {
                    RenderResource fallback = _fxHost.GetSoftDotTexture();
                    _engine.CameraView.SetDecalAtlas(new DecalAtlasRequest(fallback, default, default));
                    _decalAtlasTex = fallback;
                    _decalAtlasBound = true;
                }

                Vector3 rawSize = EnvironmentalFx.OptionalVec3(d, "size", new Vector3(0.95f, 0.5f, 0.95f));
                Vector3 size = new(
                    MathF.Max(0.05f, float.IsFinite(rawSize.X) ? rawSize.X : 0.95f),
                    MathF.Max(0.05f, float.IsFinite(rawSize.Y) ? rawSize.Y : 0.5f),
                    MathF.Max(0.05f, float.IsFinite(rawSize.Z) ? rawSize.Z : 0.95f));
                Vector3 localOff = EnvironmentalFx.OptionalVec3(d, "offset", Vector3.Zero);
                Color color = EnvironmentalFx.ParseColor(d, "color", new Color(1f, 1f, 1f, 0.9f));
                Vector3 rawEmission = d.TryGetProperty("emission", out JsonElement emEl)
                    ? EnvironmentalFx.ParseRgb(emEl.GetString()!) * MathF.Max(0f, EnvironmentalFx.OptionalFloat(d, "emission_intensity", 1f))
                    : Vector3.Zero;
                Vector3 emission = new(MathF.Max(0f, rawEmission.X), MathF.Max(0f, rawEmission.Y), MathF.Max(0f, rawEmission.Z));
                float yawRad = EnvironmentalFx.OptionalFloat(d, "rotation", 0f) * MathF.PI / 180f;
                ulong decalId = AllocDecalId();
                Vector3 floorCenter = new(anchor.X + localOff.X, 0.02f + localOff.Y, anchor.Z + localOff.Z);
                float life = decalDuration > 0f && float.IsFinite(decalDuration) ? decalDuration : 0f;
                float fade = life > 0f ? MathF.Min(life, MathF.Min(1.2f, life * 0.35f)) : 0f;
                _engine.CameraView.SetDecal(new DecalRequest(
                    decalId,
                    floorCenter,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawRad),
                    size,
                    new Vector4(0f, 0f, 1f, 1f),
                    color,
                    0.85f,
                    0f,
                    emission,
                    AngleFalloff: true,
                    OnVegetation: false,
                    OnAnimatedMeshes: false,
                    LifeSeconds: life,
                    FadeSeconds: fade));
                _decals.Add(new ActiveDecal(decalId, life));
            }
        }

        return new TransientFx(anchor, lifetimeSeconds, emitters, sprites, lights, handles);
    }

    private ActiveTravel CreateTravelVisual(
        RuleSet rules,
        ModuleSet set,
        ResolvedFxTravel travel,
        Vector3 start,
        Vector3 end,
        Color color)
    {
        List<IDisposable> handles = [];
        bool isBeam = travel.Style == "beam";
        float radius = MathF.Max(0.03f, travel.Size * (isBeam ? 0.35f : 0.65f));
        Appearance appearance;
        if (isBeam)
        {
            Vector3 emRgb = new(color.R * 1.8f, color.G * 1.8f, color.B * 1.8f);
            Material mat = _engine.Graphics.CreateMaterial(new MaterialRequest(
                color,
                default,
                0.25f,
                color,
                emRgb,
                1.6f,
                false)
            with
            {
                Unlit = true,
            });
            handles.Add(mat);
            MeshResource mesh = CreateUnitBeamMesh(mat, radius);
            handles.Add(mesh);
            appearance = _engine.Graphics.CreateMeshAppearance(mesh);
            handles.Add(appearance);
        }
        else
        {
            // Soft glowing additive orb billboard for crisp painterly projectiles & spells.
            float diameter = MathF.Max(0.14f, travel.Size * 2.4f);
            RenderResource softTex = _fxHost.GetSoftDotTexture();
            SpriteAtlas atlas = _engine.Graphics.CreateSpriteAtlas(new SpriteAtlasCreateRequest(
                softTex,
                new[] { new SpriteAtlasFrame(0, Vector2.Zero, Vector2.One, true, new Vector2(diameter, diameter)) }));
            handles.Add(atlas);
            SpriteMaterialDescriptor smat = new(
                SpriteLightingMode.Unlit,
                default,
                default,
                0f,
                0f,
                SpriteAlphaMode.Blend,
                0f,
                SpriteShadowPolicy.None,
                SpriteBlendMode.Additive,
                0.1f,
                default,
                new Vector3(color.R * 1.8f, color.G * 1.8f, color.B * 1.8f),
                1.6f,
                default,
                0f,
                false);
            appearance = _engine.Graphics.CreateSpriteFromAtlas(new SpriteFromAtlasRequest(
                atlas,
                0,
                new Vector2(0.5f, 0.5f),
                Vector2.One,
                BillboardMode.Spherical,
                SpriteSizeMode.World,
                28,
                SpriteDepthPolicy.Default,
                new Color(color.R, color.G, color.B, 0.96f),
                smat));
            handles.Add(appearance);
        }

        TransientFx? riderFx = travel.Fx is Definition travelFx
            ? BuildFxInstance(rules, set, travelFx, isBeam ? Vector3.Lerp(start, end, 0.5f) : start, lifetimeSeconds: 0f, decalDuration: 0f, flashColorHex: null)
            : null;

        ulong objId = AllocObjectId();
        Transform initialTx = isBeam
            ? BeamTransform(start, end, 1f)
            : new Transform(start, Quaternion.Identity, Vector3.One);
        return new ActiveTravel(objId, appearance, handles, riderFx, start, end, travel.ArcHeight, isBeam, initialTx);
    }

    private MeshResource CreateOctahedronMesh(Material mat, float r)
    {
        Vector3[] v =
        [
            new(0, r, 0), new(r, 0, 0), new(0, 0, r),
            new(-r, 0, 0), new(0, 0, -r), new(0, -r, 0),
        ];
        uint[] idx =
        [
            0, 2, 1,  0, 3, 2,  0, 4, 3,  0, 1, 4,
            5, 1, 2,  5, 2, 3,  5, 3, 4,  5, 4, 1,
        ];
        Vector3[] norms = v.Select(p => Vector3.Normalize(p)).ToArray();
        Vector2[] uvs = new Vector2[v.Length];
        Color[] cols = Enumerable.Repeat(new Color(1f, 1f, 1f, 1f), v.Length).ToArray();
        return _engine.Graphics.CreateMeshResource(new MeshResourceCreateRequest(
            v, norms, uvs, cols, idx,
            new[] { new MeshGroup(0, 0, (uint)idx.Length) },
            new[] { new MeshMaterialBinding(0, mat) }));
    }

    private MeshResource CreateUnitBeamMesh(Material mat, float r)
    {
        // Unit prism along +Z from z=0 to z=1, scaled in Z by beam length.
        Vector3[] v =
        [
            new(-r, -r, 0), new(r, -r, 0), new(r, r, 0), new(-r, r, 0),
            new(-r, -r, 1), new(r, -r, 1), new(r, r, 1), new(-r, r, 1),
        ];
        uint[] idx =
        [
            0, 1, 5,  0, 5, 4,
            1, 2, 6,  1, 6, 5,
            2, 3, 7,  2, 7, 6,
            3, 0, 4,  3, 4, 7,
            4, 5, 6,  4, 6, 7,
            0, 3, 2,  0, 2, 1,
        ];
        Vector3[] norms = v.Select(p => Vector3.Normalize(new Vector3(p.X, p.Y, 0.01f))).ToArray();
        Vector2[] uvs = new Vector2[v.Length];
        Color[] cols = Enumerable.Repeat(new Color(1f, 1f, 1f, 1f), v.Length).ToArray();
        return _engine.Graphics.CreateMeshResource(new MeshResourceCreateRequest(
            v, norms, uvs, cols, idx,
            new[] { new MeshGroup(0, 0, (uint)idx.Length) },
            new[] { new MeshMaterialBinding(0, mat) }));
    }

    private static Transform BeamTransform(Vector3 start, Vector3 end, float thicknessScale)
    {
        Vector3 delta = end - start;
        float len = delta.Length();
        if (len < 1e-4f)
        {
            return new Transform(start, Quaternion.Identity, new Vector3(thicknessScale, thicknessScale, 0.05f));
        }

        Vector3 dir = delta / len;
        float yaw = MathF.Atan2(dir.X, dir.Z);
        float horiz = MathF.Sqrt((dir.X * dir.X) + (dir.Z * dir.Z));
        float pitch = -MathF.Atan2(dir.Y, horiz);
        Quaternion rot = Quaternion.CreateFromYawPitchRoll(yaw, pitch, 0f);
        return new Transform(start, rot, new Vector3(thicknessScale, thicknessScale, len));
    }

    private static Vector3 ResolveOrigin(
        string? casterId,
        string? socket,
        string presentation,
        Dictionary<string, CombatantObservation> byId,
        Func<string, string?, Vector3?> anchorFor,
        Vector3 cameraEye,
        int width,
        int depth)
    {
        if (casterId is not null)
        {
            if (presentation == "first_person"
                && byId.TryGetValue(casterId, out CombatantObservation? member)
                && member.Side == 0)
            {
                // Party members stand behind the eye-level camera in first_person: launch from lower-center forward of the camera.
                int partyIndex = byId.Values.Where(m => m.Side == 0).Select(m => m.Id).ToList().IndexOf(casterId);
                float spread = (partyIndex - 1.5f) * 0.16f;
                return new Vector3(cameraEye.X + spread, MathF.Max(0.25f, cameraEye.Y - 0.24f), cameraEye.Z - 0.72f);
            }

            if (anchorFor(casterId, socket) is Vector3 pos)
            {
                return pos;
            }
        }

        return new Vector3(width / 2f, 0.55f, depth * 0.65f);
    }

    private static Vector3 ResolveTarget(
        string targetId,
        string presentation,
        Dictionary<string, CombatantObservation> byId,
        Func<string, string?, Vector3?> anchorFor,
        Vector3 cameraEye,
        int width,
        int depth)
    {
        if (presentation == "first_person"
            && byId.TryGetValue(targetId, out CombatantObservation? member)
            && member.Side == 0)
        {
            return new Vector3(cameraEye.X, MathF.Max(0.3f, cameraEye.Y - 0.10f), cameraEye.Z - 0.55f);
        }

        if (anchorFor(targetId, null) is Vector3 pos)
        {
            return pos;
        }

        return new Vector3(width / 2f, 0.55f, depth * 0.45f);
    }

    private void ClearDecals()
    {
        foreach (ActiveDecal d in _decals)
        {
            _engine.CameraView.RemoveDecal(new DecalRemoval(d.DecalId));
        }

        _decals.Clear();
        if (_decalAtlasBound)
        {
            _engine.CameraView.SetDecalAtlas(new DecalAtlasRequest(default, default, default));
            _decalAtlasBound = false;
            _decalAtlasTex = null;
        }
    }

    private ulong AllocObjectId() => _objectIds.Cycle(_nextObjectOffset++);

    private ulong AllocEmitterId() => _emitterIds.Cycle(_nextEmitterOffset++);

    private ulong AllocLightId() => _lightIds.Cycle(_nextLightOffset++);

    private ulong AllocDecalId() => _decalIds.Cycle(_nextDecalOffset++);

    private enum BeatPhase
    {
        None,
        Cast,
        Travel,
        Impact,
    }

    private sealed record Beat(
        RuleSet Rules,
        ModuleSet Set,
        string? CasterId,
        List<string> TargetIds,
        HashSet<string> DamagedTargetIds,
        HashSet<string> HealedTargetIds,
        Vector3 Origin,
        List<Vector3> Targets,
        ResolvedCombatFxCue Cue,
        bool HitsCamera)
    {
        public float HitStop => Cue.Impact?.HitStop ?? 0.05f;
    }

    private sealed class ActiveDecal(ulong decalId, float remainingSeconds)
    {
        public ulong DecalId { get; } = decalId;

        public float RemainingSeconds { get; set; } = remainingSeconds;
    }

    private sealed class ActiveAura(TransientFx fx)
    {
        public TransientFx Fx { get; } = fx;
    }

    private sealed class ActiveTravel(
        ulong objectId,
        Appearance appearance,
        List<IDisposable> handles,
        TransientFx? riderFx,
        Vector3 start,
        Vector3 end,
        float arcHeight,
        bool isBeam,
        Transform initialTransform)
    {
        private Transform _transform = initialTransform;

        public void Update(IEngineContext engine, float u, double elapsedSeconds)
        {
            if (isBeam)
            {
                float fadeScale = MathF.Max(0.15f, 1f - (u * 0.75f));
                _transform = BeamTransform(start, end, fadeScale);
                riderFx?.MoveTo(engine, Vector3.Lerp(start, end, u));
                return;
            }

            Vector3 pos = Vector3.Lerp(start, end, u);
            pos.Y += 4f * u * (1f - u) * arcHeight;
            Quaternion spin = Quaternion.CreateFromYawPitchRoll((float)elapsedSeconds * 7f, (float)elapsedSeconds * 5f, 0f);
            _transform = new Transform(pos, spin, Vector3.One);
            riderFx?.MoveTo(engine, pos);
        }

        public void EmitFacts(List<AppearanceFact> facts)
        {
            facts.Add(new AppearanceFact(objectId, false, 0, _transform, appearance, true, RenderLayer.Scene));
            riderFx?.EmitFacts(facts);
        }

        public void Retire(List<IDisposable> retired)
        {
            riderFx?.Retire(retired);
            retired.AddRange(handles);
        }
    }

    private sealed class FxEmitter(
        PresentationEmitter emitter,
        PresentationParticleDescriptor descriptor,
        Vector3 localOffset,
        PresentationParticleScalarKey[] sizeCurve,
        PresentationParticleColorKey[] colorCurve) : IDisposable
    {
        private PresentationParticleDescriptor _desc = descriptor;
        private Vector3 _lastPos = new(float.NaN, float.NaN, float.NaN);

        public void MoveTo(IEngineContext engine, Vector3 anchor)
        {
            Vector3 nextPos = anchor + localOffset;
            if (Vector3.DistanceSquared(_lastPos, nextPos) > 1e-6f)
            {
                _lastPos = nextPos;
                PresentationParticleDescriptor d = _desc;
                _desc = new PresentationParticleDescriptor(
                    d.LogicalId, d.SignalId,
                    new PresentationAnchor(PresentationAnchorKind.World, nextPos, 0, Vector3.Zero),
                    d.Visual, d.Sprite, d.SpriteFrameCount,
                    d.RatePerSecond, d.BurstCount,
                    d.LifetimeMinSeconds, d.LifetimeMaxSeconds,
                    d.VelocityMin, d.VelocityMax, d.Acceleration,
                    sizeCurve, colorCurve,
                    d.FlipbookFramesPerSecond, d.Seed, d.MaxParticles,
                    true, d.HasCollision, d.Collision, d.CollisionVolumes,
                    d.SizeMode, d.Blend, d.SoftnessMetres, d.Backdrop);
                engine.Presentation.UpdateEmitter(emitter, _desc);
            }
        }

        public void Dispose() => emitter.Dispose();
    }

    private sealed class FxSprite(ulong objectId, Appearance appearance, SpritePlayback? playback, Vector3 localOffset)
    {
        public ulong ObjectId { get; } = objectId;

        public Appearance Appearance { get; } = appearance;

        public SpritePlayback? Playback { get; } = playback;

        public Vector3 LocalOffset { get; } = localOffset;
    }

    private sealed class FxLight(
        Light light,
        ulong lightId,
        Vector3 localOffset,
        Vector3 color,
        float baseIntensity,
        float range,
        float flickerSpeed,
        float flickerAmount,
        bool decay) : IDisposable
    {
        private Vector3 _lastAnchor;

        public void Update(IEngineContext engine, Vector3 anchor, float lifeRatio, double elapsedSeconds)
        {
            _lastAnchor = anchor;
            float intensity = baseIntensity;
            if (decay)
            {
                intensity *= Math.Clamp(lifeRatio, 0f, 1f);
            }
            else if (flickerSpeed > 0f && flickerAmount > 0f)
            {
                float wave = MathF.Sin((float)(elapsedSeconds * flickerSpeed * Math.Tau)) * 0.65f
                    + MathF.Sin((float)(elapsedSeconds * flickerSpeed * 2.13 * Math.Tau)) * 0.35f;
                intensity = MathF.Max(0f, baseIntensity * (1f + (wave * flickerAmount)));
            }

            engine.Graphics.UpdateLight(new LightUpdateRequest(
                light,
                EnvironmentalFx.PointLightRequest(lightId, intensity > 0.01f, anchor + localOffset, color, intensity, range)));
        }

        public void MoveTo(IEngineContext engine, Vector3 anchor)
        {
            if (Vector3.DistanceSquared(_lastAnchor, anchor) > 1e-6f)
            {
                _lastAnchor = anchor;
                engine.Graphics.UpdateLight(new LightUpdateRequest(
                    light,
                    EnvironmentalFx.PointLightRequest(lightId, true, anchor + localOffset, color, baseIntensity, range)));
            }
        }

        public void Dispose() => light.Dispose();
    }

    private sealed class TransientFx(
        Vector3 anchor,
        float lifetimeSeconds,
        List<FxEmitter> emitters,
        List<FxSprite> sprites,
        List<FxLight> lights,
        List<IDisposable> handles)
    {
        private Vector3 _anchor = anchor;
        private float _age;

        public bool IsExpired => lifetimeSeconds > 0f && _age >= lifetimeSeconds;

        public void MoveTo(IEngineContext engine, Vector3 nextAnchor)
        {
            _anchor = nextAnchor;
            foreach (FxEmitter e in emitters)
            {
                e.MoveTo(engine, nextAnchor);
            }

            foreach (FxLight l in lights)
            {
                l.MoveTo(engine, nextAnchor);
            }
        }

        public bool Tick(IEngineContext engine, PlaybackFrames? frames, float dt, double elapsedSeconds)
        {
            _age += dt;
            bool changed = false;
            float remainingRatio = lifetimeSeconds > 0f ? Math.Clamp(1f - (_age / lifetimeSeconds), 0f, 1f) : 1f;
            foreach (FxLight l in lights)
            {
                l.Update(engine, _anchor, remainingRatio, elapsedSeconds);
            }

            if (frames is not null)
            {
                foreach (FxSprite s in sprites)
                {
                    if (s.Playback is SpritePlayback pb)
                    {
                        changed |= frames.Advance(pb);
                    }
                }
            }

            return changed;
        }

        public void EmitFacts(List<AppearanceFact> facts)
        {
            foreach (FxSprite s in sprites)
            {
                facts.Add(new AppearanceFact(
                    s.ObjectId,
                    false,
                    0,
                    new Transform(_anchor + s.LocalOffset, Quaternion.Identity, Vector3.One),
                    s.Appearance,
                    true,
                    RenderLayer.Scene));
            }
        }

        public void Retire(List<IDisposable> retired)
        {
            foreach (FxEmitter e in emitters)
            {
                e.Dispose();
            }

            foreach (FxLight l in lights)
            {
                l.Dispose();
            }

            retired.AddRange(handles);
        }
    }
}
