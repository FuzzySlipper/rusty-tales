using System.Globalization;

namespace RustyTales.Core.Conditions;

/// <summary>The kind of entity holder addressed by an <see cref="EntityPlace"/>.</summary>
public enum EntityPlaceKind
{
    PartyMember = 0,
    WornItem = 1,
    PackItem = 2,
    AreaObject = 3,
    ObjectItem = 4,
    FloorItem = 5,
    AreaActor = 6,
    Tile = 7,
}

/// <summary>
/// Normalized, deterministic place address for every condition/interaction holder in a campaign:
/// party members, worn equipment, pack items (shared or member-owned, including nested containers),
/// area objects, items inside object containers, floor items, area actors, and map tiles.
/// Comparable by canonical <see cref="Key"/> so cross-area clock tie-breaks are deterministic.
/// </summary>
public sealed record EntityPlace : IComparable<EntityPlace>
{
    private EntityPlace(
        EntityPlaceKind kind,
        string key,
        int memberIndex = -1,
        string? slot = null,
        int slotPosition = 0,
        string? areaId = null,
        string? targetId = null,
        int x = 0,
        int y = 0,
        int index = 0,
        IReadOnlyList<int>? containerPath = null)
    {
        Kind = kind;
        Key = key;
        MemberIndex = memberIndex;
        Slot = slot;
        SlotPosition = slotPosition;
        AreaId = areaId;
        TargetId = targetId;
        X = x;
        Y = y;
        Index = index;
        ContainerPath = containerPath is null || containerPath.Count == 0 ? Array.Empty<int>() : containerPath.ToArray();
    }

    public EntityPlaceKind Kind { get; }

    /// <summary>Canonical stable string key (used for deduplication, tie-breaking, and diagnostics).</summary>
    public string Key { get; }

    /// <summary>0-based party member index, or -1 for shared party pack / non-party holders.</summary>
    public int MemberIndex { get; }

    /// <summary>Equipment slot ID for <see cref="EntityPlaceKind.WornItem"/>.</summary>
    public string? Slot { get; }

    /// <summary>0-based position within <see cref="Slot"/> for <see cref="EntityPlaceKind.WornItem"/>.</summary>
    public int SlotPosition { get; }

    /// <summary>Qualified area ID for world holders (objects, actors, floor items, tiles).</summary>
    public string? AreaId { get; }

    /// <summary>Object or actor local ID for <see cref="EntityPlaceKind.AreaObject"/>, <see cref="EntityPlaceKind.ObjectItem"/>, and <see cref="EntityPlaceKind.AreaActor"/>.</summary>
    public string? TargetId { get; }

    public int X { get; }

    public int Y { get; }

    /// <summary>0-based cell or list index for pack items, object items, and floor items.</summary>
    public int Index { get; }

    /// <summary>Optional nested container slot path inside the top-level item copy.</summary>
    public IReadOnlyList<int> ContainerPath { get; }

    public static EntityPlace PartyMember(int memberIndex) =>
        new(EntityPlaceKind.PartyMember, $"party:{memberIndex}", memberIndex: memberIndex);

    public static EntityPlace WornItem(int memberIndex, string slot, int slotPosition, IReadOnlyList<int>? containerPath = null) =>
        new(EntityPlaceKind.WornItem, $"worn:{memberIndex}:{slot}:{slotPosition}{FormatPath(containerPath)}",
            memberIndex: memberIndex, slot: slot, slotPosition: slotPosition, containerPath: containerPath);

    public static EntityPlace PackItem(int memberIndex, int cell, IReadOnlyList<int>? containerPath = null) =>
        new(EntityPlaceKind.PackItem, $"pack:{memberIndex}:{cell}{FormatPath(containerPath)}",
            memberIndex: memberIndex, index: cell, containerPath: containerPath);

    public static EntityPlace AreaObject(string areaId, string objectId) =>
        new(EntityPlaceKind.AreaObject, $"object:{areaId}@{objectId}", areaId: areaId, targetId: objectId);

    public static EntityPlace ObjectItem(string areaId, string objectId, int itemIndex, IReadOnlyList<int>? containerPath = null) =>
        new(EntityPlaceKind.ObjectItem, $"objitem:{areaId}@{objectId}:{itemIndex}{FormatPath(containerPath)}",
            areaId: areaId, targetId: objectId, index: itemIndex, containerPath: containerPath);

    public static EntityPlace FloorItem(string areaId, int x, int y, int itemIndex, IReadOnlyList<int>? containerPath = null) =>
        new(EntityPlaceKind.FloorItem, $"floor:{areaId}@{x},{y}:{itemIndex}{FormatPath(containerPath)}",
            areaId: areaId, x: x, y: y, index: itemIndex, containerPath: containerPath);

    public static EntityPlace AreaActor(string areaId, string actorId) =>
        new(EntityPlaceKind.AreaActor, $"actor:{areaId}@{actorId}", areaId: areaId, targetId: actorId);

    public static EntityPlace Tile(string areaId, int x, int y) =>
        new(EntityPlaceKind.Tile, $"tile:{areaId}@{x},{y}", areaId: areaId, x: x, y: y);

    public int CompareTo(EntityPlace? other) =>
        other is null ? 1 : string.CompareOrdinal(Key, other.Key);

    public bool Equals(EntityPlace? other) =>
        other is not null && string.Equals(Key, other.Key, StringComparison.Ordinal);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Key);

    public override string ToString() => Key;

    private static string FormatPath(IReadOnlyList<int>? path) =>
        path is null || path.Count == 0
            ? ""
            : "/" + string.Join("/", path.Select(i => i.ToString(CultureInfo.InvariantCulture)));
}
