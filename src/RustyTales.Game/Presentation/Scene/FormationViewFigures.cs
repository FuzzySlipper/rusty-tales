using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Kernel.Facts;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Renders living party members occupying front-rank formation positions in first-person
/// view, anchored relative to the party's interpolated camera pose. Supports every figure
/// kind (<c>rigged_glb</c>, <c>vdtm</c>, <c>billboard</c>, <c>directional_stills</c>, or a
/// fallback box) with mounted socket attachments and timed-action animation clips.
/// </summary>
public sealed class FormationViewFigures : IDisposable
{
    private static readonly IReadOnlyDictionary<string, int> NoWardrobe = new Dictionary<string, int>();

    private readonly IEngineContext _engine;
    private readonly SceneIds _ids;
    private readonly SceneRenderers _renderers;
    private readonly AttachmentHost _attachmentHost;
    private readonly Dictionary<string, SlotFigure> _slots = new(StringComparer.Ordinal);
    private readonly List<IDisposable> _retired = [];

    private FormationFirstPerson? _config;
    private float _eyeHeight;
    private Vector3 _lastEye;
    private double _lastYaw = double.NaN;
    private bool _lastGliding;

    public FormationViewFigures(IEngineContext engine, SceneIds ids, SceneRenderers renderers, AttachmentHost attachmentHost)
    {
        _engine = engine;
        _ids = ids;
        _renderers = renderers;
        _attachmentHost = attachmentHost;
    }

    /// <summary>Names of party members currently rendered in the first-person formation view.</summary>
    public IReadOnlyCollection<string> VisibleMembers => _slots.Keys;

    /// <summary>The figure currently rendered for <paramref name="memberName"/>, if visible.</summary>
    public IFigure? FigureOf(string memberName) => _slots.TryGetValue(memberName, out SlotFigure? slot) ? slot.Figure : null;

    /// <summary>
    /// Computes the world-space ground position and figure yaw for a formation position
    /// relative to an interpolated first-person camera pose.
    /// </summary>
    public static FigurePose ComputePose(FormationFirstPerson config, FormationPosition position, Vector3 eye, double yawDegrees, float eyeHeight, bool faceRight = true)
    {
        float yawRad = (float)(yawDegrees * Math.PI / 180.0);
        Vector3 forward = new(MathF.Sin(yawRad), 0f, -MathF.Cos(yawRad));
        Vector3 right = new(MathF.Cos(yawRad), 0f, MathF.Sin(yawRad));

        float ahead = (float)(config.ViewFrom.Y - position.Y) * config.Distance;
        float lateral = (float)(position.X - config.ViewFrom.X) * config.Spread;
        float groundY = eye.Y - eyeHeight + config.VerticalOffset;
        Vector3 ground = new Vector3(eye.X, groundY, eye.Z) + (forward * ahead) + (right * lateral);
        float figureYaw = MathF.PI - yawRad;
        return new FigurePose(ground, figureYaw, faceRight, config.Scale);
    }

    /// <summary>
    /// Syncs visible front-rank party figures from the campaign's committed formation and
    /// living/strikeable members, applies any timed-action phase facts, and places them
    /// relative to the current camera pose.
    /// </summary>
    public void Sync(AreaScene scene, IReadOnlyList<PlayFact> news, float eyeHeight, Vector3 eye, double yawDegrees, bool gliding)
    {
        GameAreaContext ctx = scene.Game();
        if (scene.View != AreaViewMode.FirstPerson
            || PartyFormation.Of(ctx.Rules, ctx.Runner.State) is not PartyFormation formation
            || formation.Shape.FirstPerson is not FormationFirstPerson config)
        {
            Clear();
            return;
        }

        _config = config;
        _eyeHeight = eyeHeight;

        IReadOnlyDictionary<string, string> committed = formation.Committed();
        Dictionary<string, (Character Member, FormationPosition Position)> active = new(StringComparer.Ordinal);
        foreach (Character member in ctx.Runner.State.Party)
        {
            if (!committed.TryGetValue(member.Name, out string? coord)
                || formation.Shape.Position(coord) is not FormationPosition pos
                || !config.Includes(pos)
                || !formation.Strikeable(member))
            {
                continue;
            }

            active[member.Name] = (member, pos);
        }

        // Retire anyone who was downed or moved out of the visible front-rank positions.
        foreach (string name in _slots.Keys.Where(name => !active.ContainsKey(name)).ToList())
        {
            RetireSlot(name);
        }

        foreach ((string name, (Character member, FormationPosition pos)) in active)
        {
            FigureDress? dress = CharacterFigure.Dress(ctx.Rules, member);
            string dressKey = dress is not null ? $"sheet:{dress.Sheet.QualifiedId}" : $"fallback:{name}";
            IReadOnlyDictionary<string, int> wardrobe = dress?.Params ?? NoWardrobe;

            if (!_slots.TryGetValue(name, out SlotFigure? slot) || slot.DressKey != dressKey)
            {
                if (slot is not null)
                {
                    RetireSlot(name);
                }

                IFigure figure = (dress is null ? null : _renderers.CreateFigure(GameAreaScene.CreateFigureRequest(ctx.Rules, ctx.Set, dress.Sheet, wardrobe, FigureBillboard.Upright, dress.Colors)))
                    ?? new BoxFigure(_engine.Graphics, _ids.Objects.Take(), new Color(0.28f, 0.55f, 0.92f, 1f), new Vector3(0.30f, 0.70f, 0.30f));
                SocketAttachments attachments = new(_attachmentHost, _ids);
                attachments.Sync(ctx.Rules, ctx.Set, dress?.MountedAttachments);
                slot = new SlotFigure(figure, attachments, dressKey, pos);
                slot.Stand("idle");
                _slots[name] = slot;
            }
            else
            {
                slot.Position = pos;
                slot.Figure.Wear(wardrobe, _retired);
                slot.Figure.Paint(dress?.Colors ?? FigurePalette.Empty);
                slot.Attachments.Sync(ctx.Rules, ctx.Set, dress?.MountedAttachments);
            }
        }

        // Drive timed action clips on party members standing in the front rank.
        string areaId = ctx.Area.QualifiedId;
        string? partyBodyId = TacticsArea.Find(ctx.Rules, areaId)?.Party?.Id;
        long nowMs = ctx.Runner.State.Clock.ElapsedMs;
        if (partyBodyId is not null)
        {
            foreach (PlayFact fact in news)
            {
                switch (fact)
                {
                    case ActionPhaseFact phase when phase.Area == areaId && phase.Body == partyBodyId && _slots.TryGetValue(phase.Actor, out SlotFigure? slot):
                        string local = phase.Action[(phase.Action.IndexOf(':') + 1)..];
                        string clip = slot.Figure.HasAnimation($"{local}.{phase.Phase}") ? $"{local}.{phase.Phase}" : phase.Phase;
                        float seconds = phase.DurationMs / 1000f;
                        float elapsed = Math.Max(0f, (nowMs - phase.StartMs) / 1000f);
                        slot.Figure.PlayTimed(clip, seconds, elapsed);
                        slot.Standing = null;
                        slot.Acting = true;
                        break;
                    case ActionInterruptedFact interrupted when interrupted.Area == areaId && interrupted.Body == partyBodyId && _slots.TryGetValue(interrupted.Actor, out SlotFigure? slot):
                        slot.Acting = false;
                        slot.Stand(gliding && slot.Figure.HasAnimation("walk") ? "walk" : "idle");
                        break;
                    case ActionDoneFact done when done.Area == areaId && done.Body == partyBodyId && _slots.TryGetValue(done.Actor, out SlotFigure? slot):
                        slot.Acting = false;
                        slot.Stand(gliding && slot.Figure.HasAnimation("walk") ? "walk" : "idle");
                        break;
                }
            }
        }

        PlaceAll(eye, yawDegrees, gliding);
    }

    /// <summary>
    /// Updates figure placements and animations each frame to stay anchored to the
    /// interpolated camera pose. Sets <paramref name="needsEmit"/> when placements changed.
    /// </summary>
    public bool Tick(Vector3 eye, double yawDegrees, bool gliding, PlaybackFrames frames, double admittedSeconds, out bool needsEmit)
    {
        needsEmit = false;
        if (_slots.Count == 0 || _config is null)
        {
            return false;
        }

        bool poseChanged = Vector3.DistanceSquared(eye, _lastEye) > 1e-8f
            || double.IsNaN(_lastYaw)
            || Math.Abs(yawDegrees - _lastYaw) > 1e-4
            || gliding != _lastGliding;
        if (poseChanged)
        {
            PlaceAll(eye, yawDegrees, gliding);
            needsEmit = true;
        }

        bool changed = false;
        foreach (SlotFigure slot in _slots.Values)
        {
            changed |= slot.Figure.Tick(frames);
            changed |= slot.Attachments.Tick(frames, admittedSeconds, slot.Figure, visible: true);
        }

        return changed || needsEmit;
    }

    /// <summary>Adds all visible front-rank party figures and their socket attachments to <paramref name="facts"/>.</summary>
    public void Emit(SceneFacts facts)
    {
        foreach (SlotFigure slot in _slots.Values)
        {
            slot.Figure.Emit(true, facts);
            slot.Attachments.EmitFacts(slot.Figure, slot.Figure.FacesRight, true, facts);
        }
    }

    public void Clear()
    {
        foreach (string name in _slots.Keys.ToList())
        {
            RetireSlot(name);
        }

        _config = null;
        _lastYaw = double.NaN;
        _lastGliding = false;
    }

    public void ReleaseRetired()
    {
        foreach (SlotFigure slot in _slots.Values)
        {
            slot.Attachments.ReleaseRetired();
        }

        for (int i = _retired.Count - 1; i >= 0; i--)
        {
            _retired[i].Dispose();
        }

        _retired.Clear();
    }

    public void Dispose()
    {
        Clear();
        ReleaseRetired();
    }

    private void PlaceAll(Vector3 eye, double yawDegrees, bool gliding)
    {
        if (_config is not FormationFirstPerson config)
        {
            return;
        }

        _lastEye = eye;
        _lastYaw = yawDegrees;
        _lastGliding = gliding;
        foreach (SlotFigure slot in _slots.Values)
        {
            FigurePose pose = ComputePose(config, slot.Position, eye, yawDegrees, _eyeHeight, slot.Figure.FacesRight);
            slot.Figure.Place(pose);
            if (!slot.Acting)
            {
                slot.Stand(gliding && slot.Figure.HasAnimation("walk") ? "walk" : "idle");
            }
        }
    }

    private void RetireSlot(string name)
    {
        if (_slots.Remove(name, out SlotFigure? slot))
        {
            slot.Attachments.Clear();
            slot.Attachments.Dispose();
            slot.Figure.Retire(_retired);
        }
    }

    private sealed class SlotFigure(IFigure figure, SocketAttachments attachments, string dressKey, FormationPosition position)
    {
        public IFigure Figure { get; } = figure;

        public SocketAttachments Attachments { get; } = attachments;

        public string DressKey { get; } = dressKey;

        public FormationPosition Position { get; set; } = position;

        public string? Standing { get; set; }

        public bool Acting { get; set; }

        public void Stand(string animation)
        {
            if (Standing != animation)
            {
                Standing = animation;
                Figure.Play(animation, loop: true);
            }
        }
    }
}
