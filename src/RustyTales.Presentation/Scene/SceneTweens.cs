using System.Numerics;
using Rusty.Engine;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Shared helper that drives Engine <see cref="ITweenService"/> transforms (move / rotate / scale)
/// for any scene entity (voxel doors, props, dynamic objects, prefabs) from a published target
/// <see cref="Transform"/> and a prior pose.
/// </summary>
public static class SceneTweens
{
    public static TweenEasing ParseEasing(string? name) => (name ?? "quad_out").Trim().ToLowerInvariant() switch
    {
        "linear" => TweenEasing.Linear,
        "quad_in" => TweenEasingKind.QuadIn,
        "quad_in_out" => TweenEasingKind.QuadInOut,
        "cubic_in" => TweenEasingKind.CubicIn,
        "cubic_out" => TweenEasingKind.CubicOut,
        "cubic_in_out" => TweenEasingKind.CubicInOut,
        _ => TweenEasingKind.QuadOut,
    };

    /// <summary>
    /// Computes the target <see cref="Transform"/> in Engine Y-up axes from a rest transform plus an optional
    /// Tales-axis override (position X east, Y south, Z up; rotation [pitch, yaw, roll] degrees; scale [sx, sy, sz]).
    /// </summary>
    public static Transform ComposeOverride(
        Transform rest,
        (double X, double Y, double Z)? position,
        (double Pitch, double Yaw, double Roll)? rotationDeg,
        (double X, double Y, double Z)? scale,
        bool relative)
    {
        Vector3 targetPos = rest.Translation;
        if (position is { } p)
        {
            // Tales axes (X east, Y south, Z up) -> Engine axes (X east, Y up, Z south).
            Vector3 engPos = new((float)p.X, (float)p.Z, (float)p.Y);
            targetPos = relative ? rest.Translation + engPos : engPos;
        }

        Quaternion targetRot = rest.Rotation;
        if (rotationDeg is { } r)
        {
            const float d2r = MathF.PI / 180f;
            Quaternion q = Quaternion.CreateFromYawPitchRoll((float)r.Yaw * d2r, (float)r.Pitch * d2r, (float)r.Roll * d2r);
            targetRot = relative ? Quaternion.Normalize(rest.Rotation * q) : Quaternion.Normalize(q);
        }

        Vector3 targetScale = rest.Scale;
        if (scale is { } s)
        {
            Vector3 engScale = new((float)s.X, (float)s.Z, (float)s.Y);
            targetScale = relative
                ? new Vector3(rest.Scale.X * engScale.X, rest.Scale.Y * engScale.Y, rest.Scale.Z * engScale.Z)
                : engScale;
        }

        return new Transform(targetPos, targetRot, targetScale);
    }

    /// <summary>
    /// Starts an Engine <see cref="ITweenService"/> animation on <paramref name="objectId"/> from
    /// <paramref name="from"/> to its newly published target <paramref name="to"/> over <paramref name="durationSeconds"/>.
    /// </summary>
    public static TweenReadout? StartTransformTween(
        IEngineContext engine,
        ulong objectId,
        Transform from,
        Transform to,
        double durationSeconds,
        string? easingName = "quad_out")
    {
        if (durationSeconds <= 1e-4)
        {
            return null;
        }

        float dur = (float)Math.Clamp(durationSeconds, 0.01, 30.0);
        TweenEasing easing = ParseEasing(easingName);
        List<TweenSegment> segments = [];

        Vector3 moveDelta = from.Translation - to.Translation;
        if (moveDelta.LengthSquared() > 1e-6f)
        {
            segments.Add(TweenSegment.Move(moveDelta, Vector3.Zero, dur, easing));
        }

        Quaternion rotDelta = Quaternion.Normalize(from.Rotation * Quaternion.Inverse(to.Rotation));
        if (rotDelta.W < 0f)
        {
            rotDelta = new Quaternion(-rotDelta.X, -rotDelta.Y, -rotDelta.Z, -rotDelta.W);
        }

        if (MathF.Abs(1f - rotDelta.W) > 1e-5f)
        {
            segments.Add(TweenSegment.Rotate(rotDelta, Quaternion.Identity, dur, easing));
        }

        if (segments.Count == 0)
        {
            return null;
        }

        return engine.Tween.Start(new TweenStartRequest(
            objectId,
            segments.ToArray(),
            ReadOnlyMemory<TweenMarker>.Empty,
            1,
            false,
            false,
            TweenClock.World,
            TweenStart.FromPresented,
            0));
    }
}
