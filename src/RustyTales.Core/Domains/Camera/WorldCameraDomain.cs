using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>Canonical world camera presets and projection math constants shared across Core, Presentation, CLI, and Game.</summary>
public static class WorldCameraPresets
{
    public const string FirstPerson = "first_person";
    public const string Overhead = "overhead";
    public const string Isometric = "isometric";
    public const string Dimetric = "dimetric";
    public const string TrueIsometric = "true_isometric";

    public const double OverheadYaw = 0.0;
    public const double OverheadPitch = 72.0;
    public const double OverheadDistance = 18.0;

    /// <summary>2:1 dimetric ("isometric") preset: yaw 45 deg, pitch 30 deg (square cells project to exact 2:1 diamonds).</summary>
    public const double IsometricYaw = 45.0;
    public const double IsometricPitch = 30.0;
    public const double IsometricDistance = 24.0;

    /// <summary>True mathematical isometric preset: yaw 45 deg, pitch atan(1 / sqrt(2)) ≈ 35.2643897 deg (120 deg projected axes).</summary>
    public static readonly double TrueIsometricPitch = Math.Atan(1.0 / Math.Sqrt(2.0)) * (180.0 / Math.PI);

    public const double MinZoom = 0.25;
    public const double MaxZoom = 4.0;
    public const double MinOrthoPitch = 5.0;
    public const double MaxOrthoPitch = 89.0;
    public const double DefaultNearClip = 0.05;
    public const double DefaultFarClip = 64.0;
    public const double MinNearClip = 0.01;
    public const double MaxNearClip = 4.0;
    public const double MinFarClip = 8.0;
    public const double MaxFarClip = 8000.0;
    public const double MinSafeAreaBottom = 0.0;
    public const double MaxSafeAreaBottom = 0.5;
    public const double DefaultWidescreenBarSafeAreaBottom = 0.24;

    public const string FollowParty = "party";
    public const string FollowRoom = "room";

    public static string NormalizePreset(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        Dimetric => Isometric,
        Isometric => Isometric,
        TrueIsometric or "true-isometric" or "true_iso" => TrueIsometric,
        Overhead => Overhead,
        FirstPerson or "first-person" or "fp" => FirstPerson,
        _ => raw.Trim().ToLowerInvariant(),
    };

    public static bool IsKnownPreset(string raw) => NormalizePreset(raw) is FirstPerson or Overhead or Isometric or TrueIsometric;
}

/// <summary>Wall-inclusive room rectangle (in logical cells) framed as a unit under <c>camera.follow: "room"</c>.</summary>
public readonly record struct CameraRoomBounds(int X, int Y, int Width, int Height)
{
    public bool Contains(int x, int y) => x >= X && x < X + Width && y >= Y && y < Y + Height;

    public bool ContainsInterior(int x, int y) =>
        Width > 2 && Height > 2
            ? x > X && x < X + Width - 1 && y > Y && y < Y + Height - 1
            : Contains(x, y);
}

/// <summary>Resolved, deterministic world camera configuration for an area at one step.</summary>
public sealed record WorldCameraSpec(
    string Preset,
    string Projection,
    double Yaw,
    double Pitch,
    double? OrthoSize,
    double Zoom,
    double Distance,
    bool ClampBounds,
    string InputMapping,
    double PanX,
    double PanZ,
    (double X, double Y, double Z)? TargetOverride,
    (int X, int Y)? SelectedCell,
    bool ExplicitOptIn,
    double NearClip = WorldCameraPresets.DefaultNearClip,
    double FarClip = WorldCameraPresets.DefaultFarClip,
    bool HasExplicitFarClip = false,
    string Follow = WorldCameraPresets.FollowParty,
    double? SafeAreaBottom = null,
    CameraRoomBounds? ActiveRoom = null)
{
    public bool IsOrthographic => string.Equals(Projection, "orthographic", StringComparison.Ordinal);

    /// <summary>True for the legacy 72-degree yaw-0 overhead view (preserves exact legacy framing, billboard tilt, and lighting).</summary>
    public bool IsClassicOverhead => IsOrthographic
        && string.Equals(Preset, WorldCameraPresets.Overhead, StringComparison.Ordinal)
        && Math.Abs(NormalizeAngle(Yaw) - WorldCameraPresets.OverheadYaw) < 0.01
        && Math.Abs(Pitch - WorldCameraPresets.OverheadPitch) < 0.01;

    /// <summary>True when this camera is an isometric/axonometric orthographic view rather than legacy 72-degree overhead.</summary>
    public bool IsIsometric => IsOrthographic && !IsClassicOverhead;

    public static double NormalizeAngle(double degrees)
    {
        double a = degrees % 360.0;
        if (a > 180.0)
        {
            a -= 360.0;
        }
        else if (a <= -180.0)
        {
            a += 360.0;
        }

        return a;
    }
}

/// <summary>Per-session mutable runtime camera overrides, pan/zoom, target lock, and picked cell; saved deterministically.</summary>
public sealed class WorldCameraState
{
    public string? PresetOverride { get; set; }

    public double? YawOverride { get; set; }

    public double? PitchOverride { get; set; }

    public double? OrthoSizeOverride { get; set; }

    public double? ZoomOverride { get; set; }

    public bool? ClampBoundsOverride { get; set; }

    public string? InputMappingOverride { get; set; }

    public double? NearClipOverride { get; set; }

    public double? FarClipOverride { get; set; }

    public string? FollowOverride { get; set; }

    public double? SafeAreaBottomOverride { get; set; }

    public string? LastActiveRoomAreaId { get; set; }

    public int? LastActiveRoomIndex { get; set; }

    public double PanX { get; set; }

    public double PanZ { get; set; }

    public bool HasTargetOverride { get; set; }

    public double TargetX { get; set; }

    public double TargetY { get; set; }

    public double TargetZ { get; set; }

    public bool HasSelectedCell { get; set; }

    public int SelectedCellX { get; set; }

    public int SelectedCellY { get; set; }

    public bool IsDefault =>
        PresetOverride is null
        && YawOverride is null
        && PitchOverride is null
        && OrthoSizeOverride is null
        && ZoomOverride is null
        && ClampBoundsOverride is null
        && InputMappingOverride is null
        && NearClipOverride is null
        && FarClipOverride is null
        && FollowOverride is null
        && SafeAreaBottomOverride is null
        && Math.Abs(PanX) < 1e-9
        && Math.Abs(PanZ) < 1e-9
        && !HasTargetOverride
        && !HasSelectedCell;

    public void Reset()
    {
        PresetOverride = null;
        YawOverride = null;
        PitchOverride = null;
        OrthoSizeOverride = null;
        ZoomOverride = null;
        ClampBoundsOverride = null;
        InputMappingOverride = null;
        NearClipOverride = null;
        FarClipOverride = null;
        FollowOverride = null;
        SafeAreaBottomOverride = null;
        LastActiveRoomAreaId = null;
        LastActiveRoomIndex = null;
        PanX = 0;
        PanZ = 0;
        HasTargetOverride = false;
        TargetX = 0;
        TargetY = 0;
        TargetZ = 0;
        HasSelectedCell = false;
        SelectedCellX = 0;
        SelectedCellY = 0;
    }

    public void ClearFollowOverride()
    {
        PanX = 0;
        PanZ = 0;
        HasTargetOverride = false;
        TargetX = 0;
        TargetY = 0;
        TargetZ = 0;
    }
}

/// <summary>Schema, resolution, validation, and screen-relative cardinal mapping for area/campaign world cameras.</summary>
public static class WorldCameraConfig
{
    public static ObjectKind FieldKind { get; } = new(
    [
        new("preset", new EnumKind([WorldCameraPresets.FirstPerson, WorldCameraPresets.Overhead, WorldCameraPresets.Isometric, WorldCameraPresets.Dimetric, WorldCameraPresets.TrueIsometric]), false,
            "Named camera preset: \"isometric\" (or \"dimetric\": orthographic 2:1 dimetric, yaw 45 deg / pitch 30 deg), \"true_isometric\" (orthographic yaw 45 deg / pitch ~35.264 deg), \"overhead\" (orthographic yaw 0 deg / pitch 72 deg), or \"first_person\" (perspective)."),
        new("projection", new EnumKind(["perspective", "orthographic"]), false,
            "Camera projection kind (\"orthographic\" or \"perspective\"). Inferred from preset when omitted."),
        new("yaw", new NumberKind(), false,
            "Horizontal camera yaw in degrees (0 looks north/-Z; +45 looks northeast from the southwest; +90 looks east/+X)."),
        new("pitch", new NumberKind(), false,
            "Downward camera tilt in degrees (positive tilts down: 30 for 2:1 dimetric, 35.264 for true isometric, 72 for overhead)."),
        new("ortho_size", new NumberKind(), false,
            "Orthographic vertical world span in world units before zoom (omit to frame from the area layout / tilemap zoom)."),
        new("zoom", new NumberKind(), false,
            "Zoom multiplier (> 1 zooms in, < 1 zooms out; range 0.25..4.0, default 1.0)."),
        new("distance", new NumberKind(), false,
            "Camera pullback distance in world units along -forward from the target point (default 24 for isometric, 18 for overhead)."),
        new("clamp_bounds", new BooleanKind(), false,
            "If true (the default), clamps the camera focus inside the area's bounds when the area is wider than the viewport; false allows free pan/follow beyond edges."),
        new("input_mapping", new EnumKind(["cardinal", "screen"]), false,
            "How directional movement keys map under top-down/isometric views: \"cardinal\" (default: W/A/S/D = north/west/south/east on the logical grid) or \"screen\" (maps screen up/right/down/left to the nearest cardinal direction under the current camera yaw)."),
        new("target", new ListKind(new NumberKind(), 3), false,
            "Optional static world target override [x, y, z] in world units (omit to follow the party)."),
        new("near_clip", new NumberKind(), false,
            "Near clip plane distance in world units (0.01..4.0; default 0.05)."),
        new("far_clip", new NumberKind(), false,
            "Far clip plane / view distance in world units (8..8000; default 64 for perspective/classic overhead). Raise for large outdoor terrain/place_mesh worlds (for example 320 or 512) paired with atmosphere.fog."),
        new("follow", new EnumKind([WorldCameraPresets.FollowParty, WorldCameraPresets.FollowRoom]), false,
            "How an orthographic/overhead camera tracks movement: \"party\" (default: follows the party's world position) or \"room\" (snaps fixed orthographic framing to the active wall-inclusive room rectangle from area.rooms or the full area bounds when crossing doorways, without emitting Journal camera facts)."),
        new("safe_area_bottom", new NumberKind(), false,
            "Optional normalized bottom HUD safe-area inset fraction (0.0..0.5). Shifts overhead/room framing upward and adjusts vertical span so all room rows remain unobstructed above docked bottom HUD panels. Omit to auto-infer from the active skin layout preset (0.24 in widescreen_bar, 0 otherwise)."),
    ]);

    /// <summary>Resolves the active <see cref="WorldCameraSpec"/> for <paramref name="area"/> (layering campaign default, area view/camera, and live runtime state).</summary>
    public static WorldCameraSpec Resolve(
        Definition area,
        Definition? campaign,
        WorldCameraState? runtime = null,
        bool hasTilemap = false,
        int? partyX = null,
        int? partyY = null,
        Facing partyFacing = Facing.North,
        int areaWidth = 0,
        int areaHeight = 0)
    {
        bool hasCampaignCam = campaign is not null && campaign.Json.TryGetProperty("camera", out JsonElement campCam) && campCam.ValueKind == JsonValueKind.Object;
        bool hasAreaCam = area.Json.TryGetProperty("camera", out JsonElement areaCam) && areaCam.ValueKind == JsonValueKind.Object;
        string areaView = AutoTiler.ViewOf(area);

        string preset = WorldCameraPresets.FirstPerson;
        bool explicitOptIn = false;

        if (hasCampaignCam)
        {
            ApplyPresetFromJson(campaign!.Json.GetProperty("camera"), ref preset, ref explicitOptIn);
        }

        if (string.Equals(areaView, WorldCameraPresets.Isometric, StringComparison.Ordinal))
        {
            preset = WorldCameraPresets.Isometric;
            explicitOptIn = true;
        }
        else if (string.Equals(areaView, WorldCameraPresets.Overhead, StringComparison.Ordinal))
        {
            if (!hasAreaCam && (!hasCampaignCam || preset == WorldCameraPresets.FirstPerson))
            {
                preset = WorldCameraPresets.Overhead;
            }

            if (hasTilemap)
            {
                explicitOptIn = true;
            }
        }
        else if (area.Json.TryGetProperty("view", out JsonElement vEl) && vEl.ValueKind == JsonValueKind.String
            && string.Equals(vEl.GetString(), WorldCameraPresets.FirstPerson, StringComparison.Ordinal)
            && !hasAreaCam)
        {
            preset = WorldCameraPresets.FirstPerson;
            explicitOptIn = false;
        }

        if (hasAreaCam)
        {
            ApplyPresetFromJson(area.Json.GetProperty("camera"), ref preset, ref explicitOptIn);
        }

        if (runtime?.PresetOverride is string runtimePreset)
        {
            preset = WorldCameraPresets.NormalizePreset(runtimePreset);
            explicitOptIn = preset != WorldCameraPresets.FirstPerson;
        }

        (string projection, double yaw, double pitch, double distance) = PresetDefaults(preset);
        double? orthoSize = null;
        double zoom = 1.0;
        bool clampBounds = true;
        string inputMapping = "cardinal";
        (double X, double Y, double Z)? targetOverride = null;
        double nearClip = WorldCameraPresets.DefaultNearClip;
        double farClip = WorldCameraPresets.DefaultFarClip;
        bool hasExplicitFarClip = false;
        string follow = WorldCameraPresets.FollowParty;
        double? safeAreaBottom = null;

        if (hasCampaignCam)
        {
            ApplyFieldsFromJson(campaign!.Json.GetProperty("camera"), ref projection, ref yaw, ref pitch, ref orthoSize, ref zoom, ref distance, ref clampBounds, ref inputMapping, ref targetOverride, ref nearClip, ref farClip, ref hasExplicitFarClip, ref follow, ref safeAreaBottom, ref explicitOptIn);
        }

        if (hasAreaCam)
        {
            ApplyFieldsFromJson(area.Json.GetProperty("camera"), ref projection, ref yaw, ref pitch, ref orthoSize, ref zoom, ref distance, ref clampBounds, ref inputMapping, ref targetOverride, ref nearClip, ref farClip, ref hasExplicitFarClip, ref follow, ref safeAreaBottom, ref explicitOptIn);
        }

        // Preserve legacy behavior: `"view": "overhead"` without a tilemap and without an explicit camera block
        // does not switch to orthographic unless explicitly opted in via `camera` or runtime override.
        if (preset == WorldCameraPresets.Overhead && !explicitOptIn && !hasTilemap)
        {
            projection = "perspective";
            preset = WorldCameraPresets.FirstPerson;
            yaw = 0.0;
            pitch = 0.0;
        }

        if (runtime is not null)
        {
            if (runtime.PresetOverride is not null)
            {
                (projection, yaw, pitch, distance) = PresetDefaults(preset);
            }

            if (runtime.YawOverride is double ry)
            {
                yaw = ry;
            }

            if (runtime.PitchOverride is double rp)
            {
                pitch = rp;
            }

            if (runtime.OrthoSizeOverride is double ro)
            {
                orthoSize = ro;
            }

            if (runtime.ZoomOverride is double rz)
            {
                zoom = rz;
            }

            if (runtime.ClampBoundsOverride is bool rc)
            {
                clampBounds = rc;
            }

            if (runtime.InputMappingOverride is string rm)
            {
                inputMapping = rm;
            }

            if (runtime.NearClipOverride is double rNear)
            {
                nearClip = rNear;
            }

            if (runtime.FarClipOverride is double rFar)
            {
                farClip = rFar;
                hasExplicitFarClip = true;
            }

            if (runtime.FollowOverride is string rFollow)
            {
                follow = rFollow;
            }

            if (runtime.SafeAreaBottomOverride is double rSafe)
            {
                safeAreaBottom = rSafe;
            }

            if (runtime.HasTargetOverride)
            {
                targetOverride = (runtime.TargetX, runtime.TargetY, runtime.TargetZ);
            }
        }

        if (projection == "orthographic")
        {
            pitch = Math.Clamp(pitch, WorldCameraPresets.MinOrthoPitch, WorldCameraPresets.MaxOrthoPitch);
        }

        zoom = Math.Clamp(zoom, WorldCameraPresets.MinZoom, WorldCameraPresets.MaxZoom);
        distance = Math.Max(2.0, distance);
        yaw = WorldCameraSpec.NormalizeAngle(yaw);
        nearClip = Math.Clamp(nearClip, WorldCameraPresets.MinNearClip, WorldCameraPresets.MaxNearClip);
        farClip = Math.Clamp(farClip, Math.Max(WorldCameraPresets.MinFarClip, nearClip + 1.0), WorldCameraPresets.MaxFarClip);
        if (safeAreaBottom is double sab)
        {
            safeAreaBottom = Math.Clamp(sab, WorldCameraPresets.MinSafeAreaBottom, WorldCameraPresets.MaxSafeAreaBottom);
        }

        CameraRoomBounds? activeRoom = null;
        if (projection == "orthographic" && string.Equals(follow, WorldCameraPresets.FollowRoom, StringComparison.Ordinal))
        {
            int? prevIndex = runtime is not null && string.Equals(runtime.LastActiveRoomAreaId, area.QualifiedId, StringComparison.Ordinal)
                ? runtime.LastActiveRoomIndex
                : null;
            activeRoom = ResolveRoomBounds(area, partyX ?? 0, partyY ?? 0, partyFacing, areaWidth, areaHeight, prevIndex, out int? resolvedIndex);
            if (runtime is not null)
            {
                runtime.LastActiveRoomAreaId = area.QualifiedId;
                runtime.LastActiveRoomIndex = resolvedIndex;
            }
        }

        (int X, int Y)? selectedCell = runtime is { HasSelectedCell: true }
            ? (runtime.SelectedCellX, runtime.SelectedCellY)
            : null;

        return new WorldCameraSpec(
            preset,
            projection,
            yaw,
            pitch,
            orthoSize,
            zoom,
            distance,
            clampBounds,
            inputMapping,
            runtime?.PanX ?? 0.0,
            runtime?.PanZ ?? 0.0,
            targetOverride,
            selectedCell,
            explicitOptIn,
            nearClip,
            farClip,
            hasExplicitFarClip,
            follow,
            safeAreaBottom,
            activeRoom);
    }

    /// <summary>Resolves the wall-inclusive room rectangle containing (<paramref name="partyX"/>, <paramref name="partyY"/>) from <c>area.rooms</c>, or falls back to the full area bounds.</summary>
    public static CameraRoomBounds? ResolveRoomBounds(
        Definition area,
        int partyX,
        int partyY,
        Facing partyFacing,
        int areaWidth,
        int areaHeight,
        int? previousRoomIndex,
        out int? resolvedRoomIndex)
    {
        resolvedRoomIndex = null;
        if (area.Json.TryGetProperty("rooms", out JsonElement roomsEl) && roomsEl.ValueKind == JsonValueKind.Array && roomsEl.GetArrayLength() > 0)
        {
            List<CameraRoomBounds> rooms = new(roomsEl.GetArrayLength());
            foreach (JsonElement r in roomsEl.EnumerateArray())
            {
                if (r.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                int rx = r.GetProperty("x").GetInt32();
                int ry = r.GetProperty("y").GetInt32();
                int rw = r.GetProperty("width").GetInt32();
                int rh = r.GetProperty("height").GetInt32();
                if (rw > 0 && rh > 0)
                {
                    rooms.Add(new CameraRoomBounds(rx, ry, rw, rh));
                }
            }

            if (rooms.Count > 0)
            {
                // 1. Prefer a room whose interior uniquely contains the party cell (clears shared doorway walls cleanly).
                for (int i = 0; i < rooms.Count; i++)
                {
                    if (rooms[i].ContainsInterior(partyX, partyY))
                    {
                        resolvedRoomIndex = i;
                        return rooms[i];
                    }
                }

                // 2. On a shared doorway/wall cell, keep the previous room stable until stepping into the next room's interior.
                if (previousRoomIndex is int prev && prev >= 0 && prev < rooms.Count && rooms[prev].Contains(partyX, partyY))
                {
                    resolvedRoomIndex = prev;
                    return rooms[prev];
                }

                // 3. Otherwise, prefer the room whose interior lies immediately ahead of the party's facing.
                (int dx, int dy) = partyFacing switch
                {
                    Facing.North => (0, -1),
                    Facing.East => (1, 0),
                    Facing.South => (0, 1),
                    _ => (-1, 0),
                };
                for (int i = 0; i < rooms.Count; i++)
                {
                    if (rooms[i].ContainsInterior(partyX + dx, partyY + dy))
                    {
                        resolvedRoomIndex = i;
                        return rooms[i];
                    }
                }

                // 4. First room containing the cell on its perimeter.
                for (int i = 0; i < rooms.Count; i++)
                {
                    if (rooms[i].Contains(partyX, partyY))
                    {
                        resolvedRoomIndex = i;
                        return rooms[i];
                    }
                }

                // 5. Fallback to nearest room center.
                int nearestIdx = 0;
                double bestDist = double.MaxValue;
                for (int i = 0; i < rooms.Count; i++)
                {
                    double cx = rooms[i].X + (rooms[i].Width * 0.5);
                    double cy = rooms[i].Y + (rooms[i].Height * 0.5);
                    double d = ((cx - partyX) * (cx - partyX)) + ((cy - partyY) * (cy - partyY));
                    if (d < bestDist)
                    {
                        bestDist = d;
                        nearestIdx = i;
                    }
                }

                resolvedRoomIndex = nearestIdx;
                return rooms[nearestIdx];
            }
        }

        if (areaWidth > 0 && areaHeight > 0)
        {
            return new CameraRoomBounds(0, 0, areaWidth, areaHeight);
        }

        return null;
    }

    /// <summary>
    /// Maps a directional intent (<c>"party.forward"</c>, <c>"party.back"</c>, <c>"party.left"</c>, <c>"party.right"</c>)
    /// to a cardinal movement verb (<c>"north"</c>, <c>"east"</c>, <c>"south"</c>, <c>"west"</c>) under <paramref name="spec"/>.
    /// </summary>
    public static string MapDirectionalIntent(string intent, WorldCameraSpec spec)
    {
        if (!string.Equals(spec.InputMapping, "screen", StringComparison.Ordinal))
        {
            return intent switch
            {
                "party.forward" => "north",
                "party.back" => "south",
                "party.left" => "west",
                "party.right" => "east",
                _ => intent,
            };
        }

        // Under "screen" mapping, rotate cardinal axes by the nearest 90-degree clockwise step of yaw:
        // yaw in [-45, 45] => up=north, right=east, down=south, left=west (classic 45-deg iso keeps W=north, D=east).
        // yaw in (45, 135] => up=east, right=south, down=west, left=north, etc.
        int baseStep = intent switch
        {
            "party.forward" => 0,
            "party.right" => 1,
            "party.back" => 2,
            "party.left" => 3,
            _ => -1,
        };
        if (baseStep < 0)
        {
            return intent;
        }

        // Subtract tiny epsilon so exact +45 deg stays on quadrant 0 (W=north, D=east) rather than flipping at the tie boundary.
        int quarterTurns = (int)Math.Floor((spec.Yaw + 45.0 - 1e-6) / 90.0);
        int idx = ((baseStep + quarterTurns) % 4 + 4) % 4;
        return idx switch
        {
            0 => "north",
            1 => "east",
            2 => "south",
            _ => "west",
        };
    }

    internal static void ValidateConfig(Definition owner, JsonElement cam, string path, Action<ModuleDiagnostic> report)
    {
        void Error(string code, string p, string msg)
        {
            (string module, string file, string jsonPath) = owner.DiagnosticLocation(p);
            report(new ModuleDiagnostic(code, msg, module, file, jsonPath));
        }

        if (cam.TryGetProperty("pitch", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.Number)
        {
            double pitch = pEl.GetDouble();
            string proj = InferProjection(cam);
            if (proj == "orthographic" && (pitch < WorldCameraPresets.MinOrthoPitch || pitch > WorldCameraPresets.MaxOrthoPitch))
            {
                Error("camera.pitch", $"{path}.pitch",
                    $"Orthographic camera pitch must be between {WorldCameraPresets.MinOrthoPitch} and {WorldCameraPresets.MaxOrthoPitch} degrees (got {pitch}).");
            }
        }

        if (cam.TryGetProperty("zoom", out JsonElement zEl) && zEl.ValueKind == JsonValueKind.Number)
        {
            double zoom = zEl.GetDouble();
            if (zoom < WorldCameraPresets.MinZoom || zoom > WorldCameraPresets.MaxZoom)
            {
                Error("camera.zoom", $"{path}.zoom",
                    $"Camera zoom must be between {WorldCameraPresets.MinZoom} and {WorldCameraPresets.MaxZoom} (got {zoom}).");
            }
        }

        if (cam.TryGetProperty("ortho_size", out JsonElement oEl) && oEl.ValueKind == JsonValueKind.Number && oEl.GetDouble() <= 0.0)
        {
            Error("camera.ortho-size", $"{path}.ortho_size", "Camera ortho_size must be greater than 0.");
        }

        if (cam.TryGetProperty("distance", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.Number && dEl.GetDouble() <= 0.0)
        {
            Error("camera.distance", $"{path}.distance", "Camera distance must be greater than 0.");
        }

        double? nearVal = null;
        if (cam.TryGetProperty("near_clip", out JsonElement nearEl) && nearEl.ValueKind == JsonValueKind.Number)
        {
            nearVal = nearEl.GetDouble();
            if (nearVal < WorldCameraPresets.MinNearClip || nearVal > WorldCameraPresets.MaxNearClip)
            {
                Error("camera.near-clip", $"{path}.near_clip",
                    $"Camera near_clip must be between {WorldCameraPresets.MinNearClip} and {WorldCameraPresets.MaxNearClip} (got {nearVal}).");
            }
        }

        if (cam.TryGetProperty("far_clip", out JsonElement farEl) && farEl.ValueKind == JsonValueKind.Number)
        {
            double farVal = farEl.GetDouble();
            if (farVal < WorldCameraPresets.MinFarClip || farVal > WorldCameraPresets.MaxFarClip)
            {
                Error("camera.far-clip", $"{path}.far_clip",
                    $"Camera far_clip must be between {WorldCameraPresets.MinFarClip} and {WorldCameraPresets.MaxFarClip} (got {farVal}).");
            }
            else if (nearVal is double nv && farVal <= nv)
            {
                Error("camera.far-clip", $"{path}.far_clip",
                    $"Camera far_clip ({farVal}) must be greater than near_clip ({nv}).");
            }
        }

        if (cam.TryGetProperty("safe_area_bottom", out JsonElement sabEl) && sabEl.ValueKind == JsonValueKind.Number)
        {
            double sab = sabEl.GetDouble();
            if (sab < WorldCameraPresets.MinSafeAreaBottom || sab > WorldCameraPresets.MaxSafeAreaBottom)
            {
                Error("camera.safe-area-bottom", $"{path}.safe_area_bottom",
                    $"Camera safe_area_bottom must be between {WorldCameraPresets.MinSafeAreaBottom} and {WorldCameraPresets.MaxSafeAreaBottom} (got {sab}).");
            }
        }
    }

    private static string InferProjection(JsonElement cam)
    {
        if (cam.TryGetProperty("projection", out JsonElement projEl) && projEl.ValueKind == JsonValueKind.String)
        {
            return projEl.GetString()!;
        }

        if (cam.TryGetProperty("preset", out JsonElement preEl) && preEl.ValueKind == JsonValueKind.String)
        {
            return WorldCameraPresets.NormalizePreset(preEl.GetString()!) == WorldCameraPresets.FirstPerson
                ? "perspective"
                : "orthographic";
        }

        return cam.TryGetProperty("ortho_size", out _) ? "orthographic" : "perspective";
    }

    private static (string Projection, double Yaw, double Pitch, double Distance) PresetDefaults(string preset) => preset switch
    {
        WorldCameraPresets.Overhead => ("orthographic", WorldCameraPresets.OverheadYaw, WorldCameraPresets.OverheadPitch, WorldCameraPresets.OverheadDistance),
        WorldCameraPresets.Isometric => ("orthographic", WorldCameraPresets.IsometricYaw, WorldCameraPresets.IsometricPitch, WorldCameraPresets.IsometricDistance),
        WorldCameraPresets.TrueIsometric => ("orthographic", WorldCameraPresets.IsometricYaw, WorldCameraPresets.TrueIsometricPitch, WorldCameraPresets.IsometricDistance),
        _ => ("perspective", 0.0, 0.0, 0.0),
    };

    private static void ApplyPresetFromJson(JsonElement cam, ref string preset, ref bool explicitOptIn)
    {
        if (cam.TryGetProperty("preset", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.String)
        {
            preset = WorldCameraPresets.NormalizePreset(pEl.GetString()!);
            explicitOptIn = preset != WorldCameraPresets.FirstPerson;
        }
        else if (cam.TryGetProperty("projection", out JsonElement prEl) && prEl.ValueKind == JsonValueKind.String
            && string.Equals(prEl.GetString(), "orthographic", StringComparison.Ordinal))
        {
            if (preset == WorldCameraPresets.FirstPerson)
            {
                preset = WorldCameraPresets.Isometric;
            }

            explicitOptIn = true;
        }
    }

    private static void ApplyFieldsFromJson(
        JsonElement cam,
        ref string projection,
        ref double yaw,
        ref double pitch,
        ref double? orthoSize,
        ref double zoom,
        ref double distance,
        ref bool clampBounds,
        ref string inputMapping,
        ref (double X, double Y, double Z)? targetOverride,
        ref double nearClip,
        ref double farClip,
        ref bool hasExplicitFarClip,
        ref string follow,
        ref double? safeAreaBottom,
        ref bool explicitOptIn)
    {
        if (cam.TryGetProperty("projection", out JsonElement prEl) && prEl.ValueKind == JsonValueKind.String)
        {
            projection = prEl.GetString()!;
            if (projection == "orthographic")
            {
                explicitOptIn = true;
            }
        }

        if (cam.TryGetProperty("yaw", out JsonElement yEl) && yEl.ValueKind == JsonValueKind.Number)
        {
            yaw = yEl.GetDouble();
        }

        if (cam.TryGetProperty("pitch", out JsonElement piEl) && piEl.ValueKind == JsonValueKind.Number)
        {
            pitch = piEl.GetDouble();
        }

        if (cam.TryGetProperty("ortho_size", out JsonElement osEl) && osEl.ValueKind == JsonValueKind.Number)
        {
            orthoSize = osEl.GetDouble();
        }

        if (cam.TryGetProperty("zoom", out JsonElement zEl) && zEl.ValueKind == JsonValueKind.Number)
        {
            zoom = zEl.GetDouble();
        }

        if (cam.TryGetProperty("distance", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.Number)
        {
            distance = dEl.GetDouble();
        }

        if (cam.TryGetProperty("clamp_bounds", out JsonElement cbEl) && cbEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            clampBounds = cbEl.GetBoolean();
        }

        if (cam.TryGetProperty("input_mapping", out JsonElement imEl) && imEl.ValueKind == JsonValueKind.String)
        {
            inputMapping = imEl.GetString()!;
        }

        if (cam.TryGetProperty("target", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.Array && tEl.GetArrayLength() == 3)
        {
            targetOverride = (tEl[0].GetDouble(), tEl[1].GetDouble(), tEl[2].GetDouble());
        }

        if (cam.TryGetProperty("near_clip", out JsonElement nearEl) && nearEl.ValueKind == JsonValueKind.Number)
        {
            nearClip = nearEl.GetDouble();
        }

        if (cam.TryGetProperty("far_clip", out JsonElement farEl) && farEl.ValueKind == JsonValueKind.Number)
        {
            farClip = farEl.GetDouble();
            hasExplicitFarClip = true;
        }

        if (cam.TryGetProperty("follow", out JsonElement flEl) && flEl.ValueKind == JsonValueKind.String)
        {
            follow = flEl.GetString()!;
        }

        if (cam.TryGetProperty("safe_area_bottom", out JsonElement sabEl) && sabEl.ValueKind == JsonValueKind.Number)
        {
            safeAreaBottom = sabEl.GetDouble();
        }
    }
}

/// <summary>Fact emitted when a deterministic <c>camera</c> command updates or inspects the world camera.</summary>
public sealed record WorldCameraFact(
    string Action,
    string Preset,
    string Projection,
    double Yaw,
    double Pitch,
    double Zoom,
    double PanX,
    double PanZ,
    string Summary) : PlayFact
{
    public override string Kind => "camera";

    public override string Describe() => Summary;

    public override (string Key, object Value)? Details => ("camera", new
    {
        action = Action,
        preset = Preset,
        projection = Projection,
        yaw = Yaw,
        pitch = Pitch,
        zoom = Zoom,
        pan = new[] { PanX, PanZ },
        summary = Summary,
    });
}

/// <summary>Save section persisting runtime camera overrides, pan/zoom, target lock, and picked cell.</summary>
public sealed class WorldCameraSection : StateSection<WorldCameraState>
{
    public override string Id => "world_camera";

    public override int Version => 1;

    public override WorldCameraState Create() => new();

    public override void Write(Utf8JsonWriter writer, WorldCameraState state)
    {
        if (state.IsDefault)
        {
            return;
        }

        if (state.PresetOverride is string preset)
        {
            writer.WriteString("preset", preset);
        }

        if (state.YawOverride is double yaw)
        {
            writer.WriteNumber("yaw", yaw);
        }

        if (state.PitchOverride is double pitch)
        {
            writer.WriteNumber("pitch", pitch);
        }

        if (state.OrthoSizeOverride is double ortho)
        {
            writer.WriteNumber("ortho_size", ortho);
        }

        if (state.ZoomOverride is double zoom)
        {
            writer.WriteNumber("zoom", zoom);
        }

        if (state.ClampBoundsOverride is bool clamp)
        {
            writer.WriteBoolean("clamp_bounds", clamp);
        }

        if (state.InputMappingOverride is string mapping)
        {
            writer.WriteString("input_mapping", mapping);
        }

        if (state.NearClipOverride is double nearClip)
        {
            writer.WriteNumber("near_clip", nearClip);
        }

        if (state.FarClipOverride is double farClip)
        {
            writer.WriteNumber("far_clip", farClip);
        }

        if (state.FollowOverride is string follow)
        {
            writer.WriteString("follow", follow);
        }

        if (state.SafeAreaBottomOverride is double safeAreaBottom)
        {
            writer.WriteNumber("safe_area_bottom", safeAreaBottom);
        }

        if (Math.Abs(state.PanX) > 1e-9 || Math.Abs(state.PanZ) > 1e-9)
        {
            writer.WriteStartArray("pan");
            writer.WriteNumberValue(state.PanX);
            writer.WriteNumberValue(state.PanZ);
            writer.WriteEndArray();
        }

        if (state.HasTargetOverride)
        {
            writer.WriteStartArray("target");
            writer.WriteNumberValue(state.TargetX);
            writer.WriteNumberValue(state.TargetY);
            writer.WriteNumberValue(state.TargetZ);
            writer.WriteEndArray();
        }

        if (state.HasSelectedCell)
        {
            writer.WriteStartArray("selected_cell");
            writer.WriteNumberValue(state.SelectedCellX);
            writer.WriteNumberValue(state.SelectedCellY);
            writer.WriteEndArray();
        }
    }

    public override WorldCameraState Read(JsonElement json, StateReadContext context)
    {
        WorldCameraState state = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            return state;
        }

        if (json.TryGetProperty("preset", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.String)
        {
            state.PresetOverride = pEl.GetString();
        }

        if (json.TryGetProperty("yaw", out JsonElement yEl) && yEl.ValueKind == JsonValueKind.Number)
        {
            state.YawOverride = yEl.GetDouble();
        }

        if (json.TryGetProperty("pitch", out JsonElement piEl) && piEl.ValueKind == JsonValueKind.Number)
        {
            state.PitchOverride = piEl.GetDouble();
        }

        if (json.TryGetProperty("ortho_size", out JsonElement osEl) && osEl.ValueKind == JsonValueKind.Number)
        {
            state.OrthoSizeOverride = osEl.GetDouble();
        }

        if (json.TryGetProperty("zoom", out JsonElement zEl) && zEl.ValueKind == JsonValueKind.Number)
        {
            state.ZoomOverride = zEl.GetDouble();
        }

        if (json.TryGetProperty("clamp_bounds", out JsonElement cbEl) && cbEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            state.ClampBoundsOverride = cbEl.GetBoolean();
        }

        if (json.TryGetProperty("input_mapping", out JsonElement imEl) && imEl.ValueKind == JsonValueKind.String)
        {
            state.InputMappingOverride = imEl.GetString();
        }

        if (json.TryGetProperty("near_clip", out JsonElement nearEl) && nearEl.ValueKind == JsonValueKind.Number)
        {
            state.NearClipOverride = nearEl.GetDouble();
        }

        if (json.TryGetProperty("far_clip", out JsonElement farEl) && farEl.ValueKind == JsonValueKind.Number)
        {
            state.FarClipOverride = farEl.GetDouble();
        }

        if (json.TryGetProperty("follow", out JsonElement flEl) && flEl.ValueKind == JsonValueKind.String)
        {
            state.FollowOverride = flEl.GetString();
        }

        if (json.TryGetProperty("safe_area_bottom", out JsonElement sabEl) && sabEl.ValueKind == JsonValueKind.Number)
        {
            state.SafeAreaBottomOverride = sabEl.GetDouble();
        }

        if (json.TryGetProperty("pan", out JsonElement panEl) && panEl.ValueKind == JsonValueKind.Array && panEl.GetArrayLength() == 2)
        {
            state.PanX = panEl[0].GetDouble();
            state.PanZ = panEl[1].GetDouble();
        }

        if (json.TryGetProperty("target", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.Array && tEl.GetArrayLength() == 3)
        {
            state.HasTargetOverride = true;
            state.TargetX = tEl[0].GetDouble();
            state.TargetY = tEl[1].GetDouble();
            state.TargetZ = tEl[2].GetDouble();
        }

        if (json.TryGetProperty("selected_cell", out JsonElement scEl) && scEl.ValueKind == JsonValueKind.Array && scEl.GetArrayLength() == 2)
        {
            state.HasSelectedCell = true;
            state.SelectedCellX = scEl[0].GetInt32();
            state.SelectedCellY = scEl[1].GetInt32();
        }

        return state;
    }
}

/// <summary>
/// Built-in world camera domain: validates area/campaign camera blocks, persists deterministic
/// runtime camera state (preset, angles, zoom, pan, target lock, selected cell), exposes the
/// <c>world_camera</c> projection slice, and registers the <c>camera</c> CLI/console command.
/// </summary>
public sealed class WorldCameraDomain : ITalesDomain
{
    public static WorldCameraSection Section { get; } = new();

    public string Id => "world_camera";

    public string Description => "Configurable world-renderer-agnostic orthographic/isometric camera presets, pan/zoom/target controls, and picked-cell state.";

    public static WorldCameraState StateOf(DomainState state) => state.Get(Section);

    public static WorldCameraState? Find(DomainState state) => state.Find(Section);

    public static WorldCameraSpec ResolveFor(CampaignRunner runner)
    {
        AreaMap map = runner.Grid.Map(runner.State.Area);
        WorldCameraState? runtime = Find(runner.State.Domains);
        bool remoteInArea = runner.State.Features.RemoteView is RemoteViewState remoteEye
            && string.Equals(remoteEye.AreaId, runner.State.Area.QualifiedId, StringComparison.Ordinal);
        int focusX = remoteInArea ? runner.State.Features.RemoteView!.X : runner.State.X;
        int focusY = remoteInArea ? runner.State.Features.RemoteView!.Y : runner.State.Y;
        Facing focusFacing = remoteInArea ? runner.State.Features.RemoteView!.Facing : runner.State.Facing;
        return WorldCameraConfig.Resolve(
            runner.State.Area,
            runner.State.Campaign,
            runtime,
            runner.Rules.AreaTilemaps.ContainsKey(runner.State.Area),
            focusX,
            focusY,
            focusFacing,
            map.Width,
            map.Height);
    }

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
        domain.SetCheck("world_camera.config", ValidateCameraConfigs);
        domain.Command(new CameraCommand());

        const string sliceType = "{ preset: string; projection: string; yaw: number; pitch: number; ortho_size: number | null; zoom: number; distance: number; clamp_bounds: boolean; input_mapping: string; follow: string; safe_area_bottom: number | null; active_room: { x: number; y: number; width: number; height: number } | null; pan: [number, number]; target: [number, number, number] | null; selected_cell: [number, number] | null }";
        domain.ProjectionSlice(new ProjectionSlice("world_camera", context => Project(CampaignContext.Of(context).Runner), sliceType));
        domain.Fact("camera", "World camera preset, angle, zoom, pan, target, or selected cell inspected or changed.");
    }

    private static void ValidateCameraConfigs(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        foreach (Definition area in rules.OfType(DefinitionTypes.Area))
        {
            if (area.Json.TryGetProperty("camera", out JsonElement cam) && cam.ValueKind == JsonValueKind.Object)
            {
                WorldCameraConfig.ValidateConfig(area, cam, "$.camera", report);
            }
        }

        foreach (Definition campaign in rules.OfType(DefinitionTypes.Campaign))
        {
            if (campaign.Json.TryGetProperty("camera", out JsonElement cam) && cam.ValueKind == JsonValueKind.Object)
            {
                WorldCameraConfig.ValidateConfig(campaign, cam, "$.camera", report);
            }
        }
    }

    public static JsonObject Project(CampaignRunner runner)
    {
        WorldCameraSpec spec = ResolveFor(runner);
        return new JsonObject
        {
            ["preset"] = spec.Preset,
            ["projection"] = spec.Projection,
            ["yaw"] = Math.Round(spec.Yaw, 4),
            ["pitch"] = Math.Round(spec.Pitch, 4),
            ["ortho_size"] = spec.OrthoSize is double os ? Math.Round(os, 4) : null,
            ["zoom"] = Math.Round(spec.Zoom, 4),
            ["distance"] = Math.Round(spec.Distance, 4),
            ["clamp_bounds"] = spec.ClampBounds,
            ["input_mapping"] = spec.InputMapping,
            ["follow"] = spec.Follow,
            ["safe_area_bottom"] = spec.SafeAreaBottom is double sab ? Math.Round(sab, 4) : null,
            ["active_room"] = spec.ActiveRoom is { } room
                ? new JsonObject
                {
                    ["x"] = room.X,
                    ["y"] = room.Y,
                    ["width"] = room.Width,
                    ["height"] = room.Height,
                }
                : null,
            ["near_clip"] = Math.Round(spec.NearClip, 4),
            ["far_clip"] = Math.Round(spec.FarClip, 4),
            ["pan"] = new JsonArray(Math.Round(spec.PanX, 4), Math.Round(spec.PanZ, 4)),
            ["target"] = spec.TargetOverride is { } t ? new JsonArray(Math.Round(t.X, 4), Math.Round(t.Y, 4), Math.Round(t.Z, 4)) : null,
            ["selected_cell"] = spec.SelectedCell is { } sc ? new JsonArray(sc.X, sc.Y) : null,
        };
    }

    private sealed class CameraCommand : Command<IReadOnlyList<string>>
    {
        public override string Verb => "camera";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax =>
        [
            "camera [status]",
            "camera preset <isometric|dimetric|true_isometric|overhead|first_person|default>",
            "camera yaw <deg> | camera pitch <deg> | camera angle <yaw> <pitch>",
            "camera ortho <units|auto> | camera zoom <factor|in|out|reset>",
            "camera pan <dx> <dz> | camera pan <north|south|east|west> [steps]",
            "camera target <x> <z> | camera target <x> <y> <z> | camera follow [party|room|default]",
            "camera safe-area <0..0.5|auto>",
            "camera clamp <on|off|default> | camera input <cardinal|screen|default>",
            "camera far <units|default> | camera clip <near> <far>",
            "camera cell <x> <y> | camera cell clear | camera reset",
        ];

        public override string Description => "Inspect or adjust the world camera (preset, yaw, pitch, angle, ortho, zoom, pan, target, follow, clamp, input, cell, reset).";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out IReadOnlyList<string> parsed)
        {
            if (words.Count >= 1 && words[0].Equals("camera", StringComparison.OrdinalIgnoreCase))
            {
                parsed = words;
                return true;
            }

            parsed = [];
            return false;
        }

        public override void Run(DomainContext context, IReadOnlyList<string> words)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            CampaignRunner runner = campaign.Runner;
            WorldCameraState state = StateOf(runner.State.Domains);

            string sub = words.Count >= 2 ? words[1].ToLowerInvariant() : "status";
            switch (sub)
            {
                case "status":
                case "info":
                {
                    Emit(runner, "status", campaign.FactSink);
                    return;
                }

                case "preset":
                {
                    if (words.Count < 3)
                    {
                        campaign.FactSink.Add(new RefusedFact("Usage: camera preset <isometric|dimetric|true_isometric|overhead|first_person|default>"));
                        return;
                    }

                    string raw = words[2].ToLowerInvariant();
                    if (raw is "default" or "auto" or "none")
                    {
                        state.PresetOverride = null;
                        state.YawOverride = null;
                        state.PitchOverride = null;
                        Emit(runner, "preset", campaign.FactSink);
                        return;
                    }

                    if (!WorldCameraPresets.IsKnownPreset(raw))
                    {
                        campaign.FactSink.Add(new RefusedFact($"Unknown camera preset '{words[2]}'. Use isometric, dimetric, true_isometric, overhead, first_person, or default."));
                        return;
                    }

                    state.PresetOverride = WorldCameraPresets.NormalizePreset(raw);
                    state.YawOverride = null;
                    state.PitchOverride = null;
                    Emit(runner, "preset", campaign.FactSink);
                    return;
                }

                case "yaw":
                {
                    if (words.Count < 3 || !TryDouble(words[2], out double yaw))
                    {
                        campaign.FactSink.Add(new RefusedFact("Usage: camera yaw <degrees>"));
                        return;
                    }

                    state.YawOverride = WorldCameraSpec.NormalizeAngle(yaw);
                    Emit(runner, "yaw", campaign.FactSink);
                    return;
                }

                case "pitch":
                {
                    if (words.Count < 3 || !TryDouble(words[2], out double pitch))
                    {
                        campaign.FactSink.Add(new RefusedFact("Usage: camera pitch <degrees>"));
                        return;
                    }

                    WorldCameraSpec cur = ResolveFor(runner);
                    if (cur.IsOrthographic && (pitch < WorldCameraPresets.MinOrthoPitch || pitch > WorldCameraPresets.MaxOrthoPitch))
                    {
                        campaign.FactSink.Add(new RefusedFact($"Orthographic pitch must be between {WorldCameraPresets.MinOrthoPitch} and {WorldCameraPresets.MaxOrthoPitch} degrees."));
                        return;
                    }

                    state.PitchOverride = pitch;
                    Emit(runner, "pitch", campaign.FactSink);
                    return;
                }

                case "angle":
                {
                    if (words.Count < 4 || !TryDouble(words[2], out double yaw) || !TryDouble(words[3], out double pitch))
                    {
                        campaign.FactSink.Add(new RefusedFact("Usage: camera angle <yaw_deg> <pitch_deg>"));
                        return;
                    }

                    state.YawOverride = WorldCameraSpec.NormalizeAngle(yaw);
                    state.PitchOverride = Math.Clamp(pitch, WorldCameraPresets.MinOrthoPitch, WorldCameraPresets.MaxOrthoPitch);
                    Emit(runner, "angle", campaign.FactSink);
                    return;
                }

                case "ortho":
                case "size":
                {
                    if (words.Count < 3)
                    {
                        campaign.FactSink.Add(new RefusedFact("Usage: camera ortho <world_units|auto>"));
                        return;
                    }

                    if (words[2].Equals("auto", StringComparison.OrdinalIgnoreCase) || words[2].Equals("default", StringComparison.OrdinalIgnoreCase))
                    {
                        state.OrthoSizeOverride = null;
                        Emit(runner, "ortho", campaign.FactSink);
                        return;
                    }

                    if (!TryDouble(words[2], out double size) || size <= 0.0)
                    {
                        campaign.FactSink.Add(new RefusedFact("camera ortho expects a positive number or 'auto'."));
                        return;
                    }

                    state.OrthoSizeOverride = size;
                    Emit(runner, "ortho", campaign.FactSink);
                    return;
                }

                case "zoom":
                {
                    if (words.Count < 3)
                    {
                        campaign.FactSink.Add(new RefusedFact("Usage: camera zoom <factor|in|out|reset>"));
                        return;
                    }

                    WorldCameraSpec cur = ResolveFor(runner);
                    string arg = words[2].ToLowerInvariant();
                    if (arg is "reset" or "default")
                    {
                        state.ZoomOverride = null;
                    }
                    else if (arg == "in")
                    {
                        state.ZoomOverride = Math.Clamp(cur.Zoom * 1.25, WorldCameraPresets.MinZoom, WorldCameraPresets.MaxZoom);
                    }
                    else if (arg == "out")
                    {
                        state.ZoomOverride = Math.Clamp(cur.Zoom / 1.25, WorldCameraPresets.MinZoom, WorldCameraPresets.MaxZoom);
                    }
                    else if (TryDouble(arg, out double factor) && factor > 0.0)
                    {
                        state.ZoomOverride = Math.Clamp(factor, WorldCameraPresets.MinZoom, WorldCameraPresets.MaxZoom);
                    }
                    else
                    {
                        campaign.FactSink.Add(new RefusedFact($"Invalid camera zoom '{words[2]}'. Use a number ({WorldCameraPresets.MinZoom}..{WorldCameraPresets.MaxZoom}), in, out, or reset."));
                        return;
                    }

                    Emit(runner, "zoom", campaign.FactSink);
                    return;
                }

                case "pan":
                {
                    if (words.Count < 3)
                    {
                        campaign.FactSink.Add(new RefusedFact("Usage: camera pan <dx> <dz> | camera pan <north|south|east|west> [amount]"));
                        return;
                    }

                    if (words.Count >= 4 && TryDouble(words[2], out double dx) && TryDouble(words[3], out double dz))
                    {
                        state.PanX += dx;
                        state.PanZ += dz;
                        Emit(runner, "pan", campaign.FactSink);
                        return;
                    }

                    double step = words.Count >= 4 && TryDouble(words[3], out double parsedStep) ? parsedStep : 1.0;
                    switch (words[2].ToLowerInvariant())
                    {
                        case "north" or "n":
                            state.PanZ -= step;
                            break;
                        case "south" or "s":
                            state.PanZ += step;
                            break;
                        case "east" or "e":
                            state.PanX += step;
                            break;
                        case "west" or "w":
                            state.PanX -= step;
                            break;
                        default:
                            campaign.FactSink.Add(new RefusedFact("Usage: camera pan <dx> <dz> | camera pan <north|south|east|west> [amount]"));
                            return;
                    }

                    Emit(runner, "pan", campaign.FactSink);
                    return;
                }

                case "target":
                {
                    if (words.Count < 4 || !TryDouble(words[2], out double tx) || !TryDouble(words[3], out double tyOrZ))
                    {
                        campaign.FactSink.Add(new RefusedFact("Usage: camera target <x> <z> | camera target <x> <y> <z>"));
                        return;
                    }

                    state.HasTargetOverride = true;
                    state.PanX = 0;
                    state.PanZ = 0;
                    if (words.Count >= 5 && TryDouble(words[4], out double tz))
                    {
                        state.TargetX = tx;
                        state.TargetY = tyOrZ;
                        state.TargetZ = tz;
                    }
                    else
                    {
                        state.TargetX = tx;
                        state.TargetY = runner.Grid.GroundAt(runner.State.Area, tx - 0.5, tyOrZ - 0.5);
                        state.TargetZ = tyOrZ;
                    }

                    Emit(runner, "target", campaign.FactSink);
                    return;
                }

                case "follow":
                {
                    if (words.Count >= 3)
                    {
                        string mode = words[2].ToLowerInvariant();
                        if (mode == "default")
                        {
                            state.FollowOverride = null;
                        }
                        else if (mode is WorldCameraPresets.FollowParty or WorldCameraPresets.FollowRoom)
                        {
                            state.FollowOverride = mode;
                        }
                        else
                        {
                            campaign.FactSink.Add(new RefusedFact("camera follow expects party, room, or default."));
                            return;
                        }
                    }

                    state.ClearFollowOverride();
                    Emit(runner, "follow", campaign.FactSink);
                    return;
                }

                case "safe-area":
                case "safe_area":
                {
                    if (words.Count < 3)
                    {
                        campaign.FactSink.Add(new RefusedFact("Usage: camera safe-area <0..0.5|auto>"));
                        return;
                    }

                    if (words[2].Equals("auto", StringComparison.OrdinalIgnoreCase) || words[2].Equals("default", StringComparison.OrdinalIgnoreCase))
                    {
                        state.SafeAreaBottomOverride = null;
                        Emit(runner, "safe-area", campaign.FactSink);
                        return;
                    }

                    if (!TryDouble(words[2], out double sab) || sab < WorldCameraPresets.MinSafeAreaBottom || sab > WorldCameraPresets.MaxSafeAreaBottom)
                    {
                        campaign.FactSink.Add(new RefusedFact($"camera safe-area expects a number between {WorldCameraPresets.MinSafeAreaBottom} and {WorldCameraPresets.MaxSafeAreaBottom}, or auto."));
                        return;
                    }

                    state.SafeAreaBottomOverride = sab;
                    Emit(runner, "safe-area", campaign.FactSink);
                    return;
                }

                case "clamp":
                {
                    if (words.Count < 3)
                    {
                        campaign.FactSink.Add(new RefusedFact("Usage: camera clamp <on|off|default>"));
                        return;
                    }

                    state.ClampBoundsOverride = words[2].ToLowerInvariant() switch
                    {
                        "on" or "true" => true,
                        "off" or "false" => false,
                        "default" => null,
                        _ => state.ClampBoundsOverride,
                    };
                    Emit(runner, "clamp", campaign.FactSink);
                    return;
                }

                case "input":
                {
                    if (words.Count < 3)
                    {
                        campaign.FactSink.Add(new RefusedFact("Usage: camera input <cardinal|screen|default>"));
                        return;
                    }

                    string mode = words[2].ToLowerInvariant();
                    if (mode is "default")
                    {
                        state.InputMappingOverride = null;
                    }
                    else if (mode is "cardinal" or "screen")
                    {
                        state.InputMappingOverride = mode;
                    }
                    else
                    {
                        campaign.FactSink.Add(new RefusedFact("camera input expects cardinal, screen, or default."));
                        return;
                    }

                    Emit(runner, "input", campaign.FactSink);
                    return;
                }

                case "cell":
                case "pick":
                {
                    if (words.Count >= 3 && words[2].Equals("clear", StringComparison.OrdinalIgnoreCase))
                    {
                        state.HasSelectedCell = false;
                        Emit(runner, "cell", campaign.FactSink);
                        return;
                    }

                    if (words.Count < 4 || !int.TryParse(words[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cx)
                        || !int.TryParse(words[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cy))
                    {
                        campaign.FactSink.Add(new RefusedFact("Usage: camera cell <x> <y> | camera cell clear"));
                        return;
                    }

                    state.HasSelectedCell = true;
                    state.SelectedCellX = cx;
                    state.SelectedCellY = cy;
                    Emit(runner, "cell", campaign.FactSink);
                    return;
                }

                case "far":
                {
                    if (words.Count < 3)
                    {
                        campaign.FactSink.Add(new RefusedFact("Usage: camera far <units|default>"));
                        return;
                    }

                    if (words[2].Equals("default", StringComparison.OrdinalIgnoreCase))
                    {
                        state.FarClipOverride = null;
                        Emit(runner, "far", campaign.FactSink);
                        return;
                    }

                    if (!TryDouble(words[2], out double far) || far < WorldCameraPresets.MinFarClip || far > WorldCameraPresets.MaxFarClip)
                    {
                        campaign.FactSink.Add(new RefusedFact($"camera far expects a number between {WorldCameraPresets.MinFarClip} and {WorldCameraPresets.MaxFarClip}, or default."));
                        return;
                    }

                    state.FarClipOverride = far;
                    Emit(runner, "far", campaign.FactSink);
                    return;
                }

                case "clip":
                {
                    if (words.Count >= 3 && words[2].Equals("default", StringComparison.OrdinalIgnoreCase))
                    {
                        state.NearClipOverride = null;
                        state.FarClipOverride = null;
                        Emit(runner, "clip", campaign.FactSink);
                        return;
                    }

                    if (words.Count < 4 || !TryDouble(words[2], out double near) || !TryDouble(words[3], out double far)
                        || near < WorldCameraPresets.MinNearClip || near > WorldCameraPresets.MaxNearClip
                        || far < WorldCameraPresets.MinFarClip || far > WorldCameraPresets.MaxFarClip
                        || far <= near)
                    {
                        campaign.FactSink.Add(new RefusedFact("Usage: camera clip <near 0.01..4> <far 8..8000> | camera clip default"));
                        return;
                    }

                    state.NearClipOverride = near;
                    state.FarClipOverride = far;
                    Emit(runner, "clip", campaign.FactSink);
                    return;
                }

                case "reset":
                {
                    state.Reset();
                    Emit(runner, "reset", campaign.FactSink);
                    return;
                }

                default:
                {
                    campaign.FactSink.Add(new RefusedFact($"Unknown camera subcommand '{words[1]}'. Use status, preset, yaw, pitch, angle, ortho, zoom, pan, target, follow, clamp, input, cell, or reset."));
                    return;
                }
            }
        }

        private static void Emit(CampaignRunner runner, string action, List<PlayFact> facts)
        {
            WorldCameraSpec spec = ResolveFor(runner);
            string targetDesc = spec.TargetOverride is { } t
                ? $"target=[{t.X:0.##},{t.Y:0.##},{t.Z:0.##}]"
                : $"follow=({runner.State.X},{runner.State.Y})";
            string cellDesc = spec.SelectedCell is { } sc ? $" cell=[{sc.X},{sc.Y}]" : "";
            string summary = $"Camera ({spec.Preset}/{spec.Projection}): yaw {spec.Yaw:0.##} deg, pitch {spec.Pitch:0.##} deg, zoom {spec.Zoom:0.##}x, pan [{spec.PanX:0.##},{spec.PanZ:0.##}], {targetDesc}, input={spec.InputMapping}{cellDesc}.";
            facts.Add(new WorldCameraFact(action, spec.Preset, spec.Projection, spec.Yaw, spec.Pitch, spec.Zoom, spec.PanX, spec.PanZ, summary));
        }

        private static bool TryDouble(string raw, out double value) =>
            double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }
}
