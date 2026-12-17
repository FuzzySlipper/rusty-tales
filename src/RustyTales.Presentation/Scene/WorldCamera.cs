using System.Numerics;
using Rusty.Engine;

namespace RustyTales.Presentation.Scene;

/// <summary>Wall-inclusive room rectangle in logical cells framed as a unit by an orthographic camera.</summary>
public readonly record struct OrthoRoomBounds(int X, int Y, int Width, int Height);

/// <summary>Parameters describing one orthographic world camera view (classic overhead, 2:1 dimetric isometric, true isometric, or custom axonometric).</summary>
public readonly record struct OrthographicWorldCameraParams(
    double YawDegrees,
    double PitchDegrees,
    double? ExplicitOrthoSize,
    double Zoom,
    double Distance,
    bool ClampBounds,
    double PanX,
    double PanZ,
    Vector3? TargetOverride,
    bool IsClassicOverhead,
    double NearClip = 0.05,
    double FarClip = 64.0,
    bool HasExplicitFarClip = false,
    double SafeAreaBottom = 0.0,
    OrthoRoomBounds? ActiveRoom = null);

/// <summary>Evaluated orthographic world camera frame ready to publish to Engine <see cref="ICameraViewService"/> and query via <see cref="CameraQueries"/>.</summary>
public readonly record struct OrthographicCameraFrame(
    CameraDescriptor Descriptor,
    CameraPose Pose,
    Vector3 Target,
    double OrthoHeight,
    double Aspect);

/// <summary>Result of unprojecting a viewport point onto an area's ground surface via Engine <see cref="CameraQueries.Ray"/>.</summary>
public readonly record struct WorldPickResult(
    bool Hit,
    bool InBounds,
    Vector3 WorldPoint,
    int CellX,
    int CellY,
    CameraRay Ray);

/// <summary>
/// Shared world-renderer-agnostic orthographic/isometric camera composition and projection-aware
/// ground/cell picking built directly on Engine <see cref="CameraQueries"/> (no duplicate projection math).
/// </summary>
public static class WorldCamera
{
    /// <summary>
    /// Computes the orthographic <see cref="CameraDescriptor"/> and <see cref="CameraPose"/> for any
    /// <see cref="AreaLayout"/> (tilemap, terrain heightfield, place_mesh, mesh_kit, edge_walls, voxels, or continuous).
    /// </summary>
    public static OrthographicCameraFrame BuildOrthographicFrame(
        AreaLayout layout,
        Vector3 followFocus,
        OrthographicWorldCameraParams p,
        double aspect,
        Func<float, float, float>? groundHeightAt = null)
    {
        double safeAspect = Math.Max(0.4, double.IsFinite(aspect) && aspect > 0 ? aspect : 16.0 / 9.0);
        double pitchDeg = Math.Clamp(p.PitchDegrees, 5.0, 89.0);
        double yawRad = p.YawDegrees * (Math.PI / 180.0);
        double pitchRad = pitchDeg * (Math.PI / 180.0);
        double sinP = Math.Sin(pitchRad);
        double cosP = Math.Cos(pitchRad);
        double sinY = Math.Sin(yawRad);
        double cosY = Math.Cos(yawRad);

        double safeBottom = Math.Clamp(double.IsFinite(p.SafeAreaBottom) ? p.SafeAreaBottom : 0.0, 0.0, 0.5);
        double unobstructedFrac = 1.0 - safeBottom;

        double baseOrthoHeight;
        if (p.ExplicitOrthoSize is double explicitSize && explicitSize > 0)
        {
            baseOrthoHeight = explicitSize;
        }
        else if (p.ActiveRoom is OrthoRoomBounds room && room.Width > 0 && room.Height > 0)
        {
            // Fit the entire active room rectangle (with subtle breathing margin) inside the unobstructed viewport region.
            double roomWorldW = room.Width * layout.CellSize;
            double roomWorldH = room.Height * layout.CellSize;
            double margin = 0.6 * layout.CellSize;
            double heightForRows = ((roomWorldH + margin) / unobstructedFrac) * Math.Max(0.45, sinP);
            double heightForCols = (roomWorldW + margin) / safeAspect;
            baseOrthoHeight = Math.Max(heightForRows, heightForCols);
        }
        else if (p.IsClassicOverhead)
        {
            // Preserves legacy tilemap overhead framing bit-for-bit when safeBottom == 0;
            // expands vertical span when bottom HUD covers part of the viewport so small boards still fit above it.
            double visibleTilesY = layout.OverheadZoom
                ?? (safeBottom > 1e-4
                    ? Math.Clamp((layout.Height + 0.6) / unobstructedFrac, 6.5, 16.0)
                    : Math.Clamp(layout.Height + 0.6, 6.5, 13.0));
            baseOrthoHeight = visibleTilesY * sinP;
        }
        else
        {
            double visibleTiles = layout.OverheadZoom ?? Math.Clamp(Math.Min(layout.Width, layout.Height) + 1.5, 6.5, 12.0);
            baseOrthoHeight = visibleTiles * Math.Max(0.45, sinP);
        }

        double zoom = Math.Clamp(p.Zoom, 0.25, 4.0);
        double orthoHeight = baseOrthoHeight / zoom;

        Vector3 target;
        if (p.TargetOverride is Vector3 explicitTarget)
        {
            target = explicitTarget + new Vector3((float)p.PanX, 0f, (float)p.PanZ);
        }
        else if (p.ActiveRoom is OrthoRoomBounds room && room.Width > 0 && room.Height > 0)
        {
            float centerX = ((room.X + (room.Width * 0.5f)) * layout.CellSize) + (float)p.PanX;
            float centerZ = ((room.Y + (room.Height * 0.5f)) * layout.CellSize) + (float)p.PanZ;
            if (safeBottom > 1e-4)
            {
                // Shift target south (+Z along screen-down axis) so roomCenter projects to the center of [safeBottom, 1.0].
                double shiftWorld = (safeBottom * 0.5) * (orthoHeight / Math.Max(0.1, sinP));
                centerX -= (float)(sinY * shiftWorld);
                centerZ += (float)(cosY * shiftWorld);
            }

            float targetY = p.IsClassicOverhead
                ? 0f
                : (groundHeightAt is not null ? groundHeightAt(centerX, centerZ) : followFocus.Y);
            target = new Vector3(centerX, targetY, centerZ);
        }
        else
        {
            float desiredX = followFocus.X + (float)p.PanX;
            float desiredZ = followFocus.Z + (float)p.PanZ;
            float worldW = Math.Max(1f, layout.Width * layout.CellSize);
            float worldH = Math.Max(1f, layout.Height * layout.CellSize);

            if (p.ClampBounds)
            {
                double normYaw = p.YawDegrees % 360.0;
                if (Math.Abs(normYaw) < 0.01)
                {
                    double visibleTilesY = (orthoHeight / sinP) * unobstructedFrac;
                    double visibleTilesX = orthoHeight * safeAspect;
                    desiredX = worldW <= visibleTilesX
                        ? worldW / 2f
                        : Math.Clamp(desiredX, (float)(visibleTilesX / 2.0), (float)(worldW - (visibleTilesX / 2.0)));
                    desiredZ = worldH <= visibleTilesY
                        ? worldH / 2f
                        : Math.Clamp(desiredZ, (float)(visibleTilesY / 2.0), (float)(worldH - (visibleTilesY / 2.0)));
                }
                else
                {
                    // Rotated axonometric clamp: keeps the focus inside the world footprint with soft margin.
                    float marginX = (float)Math.Min(worldW * 0.5, orthoHeight * safeAspect * 0.2);
                    float marginZ = (float)Math.Min(worldH * 0.5, orthoHeight * 0.2);
                    desiredX = worldW <= marginX * 2f ? worldW / 2f : Math.Clamp(desiredX, marginX, worldW - marginX);
                    desiredZ = worldH <= marginZ * 2f ? worldH / 2f : Math.Clamp(desiredZ, marginZ, worldH - marginZ);
                }
            }

            if (safeBottom > 1e-4)
            {
                double shiftWorld = (safeBottom * 0.5) * (orthoHeight / Math.Max(0.1, sinP));
                desiredX -= (float)(sinY * shiftWorld);
                desiredZ += (float)(cosY * shiftWorld);
            }

            float targetY = p.IsClassicOverhead
                ? 0f
                : (groundHeightAt is not null ? groundHeightAt(desiredX, desiredZ) : followFocus.Y);
            target = new Vector3(desiredX, targetY, desiredZ);
        }

        // Matches Engine CameraQueries convention: zero yaw faces -Z, positive yaw faces +X, negative pitch tilts down.
        Vector3 forward = new((float)(sinY * cosP), (float)(-sinP), (float)(-cosY * cosP));
        float dist = (float)Math.Max(2.0, p.Distance);
        CameraPose pose = new(target - (forward * dist), -pitchDeg, p.YawDegrees);
        double near = Math.Max(0.01, p.NearClip);
        double far = p.HasExplicitFarClip
            ? Math.Max(p.FarClip, dist + 8.0)
            : p.IsClassicOverhead
                ? Math.Max(64.0, p.FarClip)
                : Math.Max(Math.Max(160.0, p.FarClip), (dist * 3.0) + (Math.Max(layout.Width, layout.Height) * layout.CellSize * 1.5));

        CameraDescriptor descriptor = new(
            pose,
            CameraBasisMode.Derived,
            default,
            new CameraProjection(CameraProjectionKind.Orthographic, 0, orthoHeight, near, far),
            CameraViewports.Full);

        return new OrthographicCameraFrame(descriptor, pose, target, orthoHeight, safeAspect);
    }

    /// <summary>Projects a world point into normalized viewport coordinates (bottom-left origin) using Engine <see cref="CameraQueries.Project"/>.</summary>
    public static CameraProjectionResult Project(CameraDescriptor descriptor, double aspect, Vector3 worldPoint) =>
        CameraQueries.Project(descriptor, aspect, worldPoint);

    /// <summary>
    /// Unprojects a normalized viewport point (bottom-left origin, matching <see cref="CameraQueries.Ray"/>) onto the
    /// area's ground plane or heightfield and resolves the logical grid cell.
    /// </summary>
    public static WorldPickResult PickGround(
        CameraDescriptor descriptor,
        double aspect,
        Vector2 viewportBottomLeft,
        Func<float, float, float>? groundHeightAt,
        float cellSize,
        int width,
        int height,
        float fallbackPlaneY = 0f)
    {
        CameraRay ray = CameraQueries.Ray(descriptor, aspect, viewportBottomLeft);
        if (!float.IsFinite(ray.Origin.X) || !float.IsFinite(ray.Direction.Y) || MathF.Abs(ray.Direction.Y) < 1e-6f)
        {
            return new WorldPickResult(false, false, Vector3.Zero, 0, 0, ray);
        }

        float safeCell = Math.Max(1e-4f, cellSize);
        float tPlane = (fallbackPlaneY - ray.Origin.Y) / ray.Direction.Y;
        Vector3 hit;

        if (groundHeightAt is null)
        {
            if (tPlane < 0f)
            {
                return new WorldPickResult(false, false, Vector3.Zero, 0, 0, ray);
            }

            hit = ray.Origin + (ray.Direction * tPlane);
        }
        else
        {
            // March along the ray across the camera's clip span to bracket the first ground crossing, then bisect.
            float far = (float)Math.Max(64.0, descriptor.Projection.Far);
            float tStart = Math.Max(0f, tPlane - 32f);
            float tEnd = Math.Min(far, Math.Max(tStart + 4f, tPlane + 32f));
            const int samples = 64;
            float dt = (tEnd - tStart) / samples;

            float prevT = tStart;
            Vector3 prevP = ray.Origin + (ray.Direction * prevT);
            float prevDiff = prevP.Y - groundHeightAt(prevP.X, prevP.Z);
            bool bracketed = false;
            float lo = tStart;
            float hi = tEnd;

            for (int i = 1; i <= samples; i++)
            {
                float curT = tStart + (i * dt);
                Vector3 curP = ray.Origin + (ray.Direction * curT);
                float curDiff = curP.Y - groundHeightAt(curP.X, curP.Z);
                if (prevDiff >= 0f && curDiff <= 0f)
                {
                    lo = prevT;
                    hi = curT;
                    bracketed = true;
                    break;
                }

                prevT = curT;
                prevDiff = curDiff;
            }

            if (bracketed)
            {
                for (int iter = 0; iter < 18; iter++)
                {
                    float mid = 0.5f * (lo + hi);
                    Vector3 mp = ray.Origin + (ray.Direction * mid);
                    float diff = mp.Y - groundHeightAt(mp.X, mp.Z);
                    if (diff >= 0f)
                    {
                        lo = mid;
                    }
                    else
                    {
                        hi = mid;
                    }
                }

                hit = ray.Origin + (ray.Direction * (0.5f * (lo + hi)));
            }
            else if (tPlane >= 0f)
            {
                Vector3 p0 = ray.Origin + (ray.Direction * tPlane);
                hit = new Vector3(p0.X, groundHeightAt(p0.X, p0.Z), p0.Z);
            }
            else
            {
                return new WorldPickResult(false, false, Vector3.Zero, 0, 0, ray);
            }
        }

        int cellX = (int)MathF.Floor(hit.X / safeCell);
        int cellY = (int)MathF.Floor(hit.Z / safeCell);
        bool inBounds = cellX >= 0 && cellX < width && cellY >= 0 && cellY < height;
        return new WorldPickResult(true, inBounds, hit, cellX, cellY, ray);
    }

    /// <summary>Projects the four ground corners of logical cell (<paramref name="cellX"/>, <paramref name="cellY"/>) to normalized viewport points (bottom-left origin).</summary>
    public static Vector2[] ProjectCellQuad(
        CameraDescriptor descriptor,
        double aspect,
        int cellX,
        int cellY,
        float cellSize,
        Func<float, float, float>? groundHeightAt = null)
    {
        float x0 = cellX * cellSize;
        float x1 = (cellX + 1) * cellSize;
        float z0 = cellY * cellSize;
        float z1 = (cellY + 1) * cellSize;
        float eps = MathF.Max(cellSize * 0.01f, 1e-4f);
        float sx0 = x0 + eps;
        float sx1 = x1 - eps;
        float sz0 = z0 + eps;
        float sz1 = z1 - eps;
        float yCenter = groundHeightAt?.Invoke((x0 + x1) * 0.5f, (z0 + z1) * 0.5f) ?? 0f;
        Vector3[] corners =
        [
            new(x0, groundHeightAt?.Invoke(sx0, sz0) ?? yCenter, z0),
            new(x1, groundHeightAt?.Invoke(sx1, sz0) ?? yCenter, z0),
            new(x1, groundHeightAt?.Invoke(sx1, sz1) ?? yCenter, z1),
            new(x0, groundHeightAt?.Invoke(sx0, sz1) ?? yCenter, z1),
        ];
        Vector2[] projected = new Vector2[4];
        for (int i = 0; i < 4; i++)
        {
            projected[i] = CameraQueries.Project(descriptor, aspect, corners[i]).NormalizedPoint;
        }

        return projected;
    }
}
