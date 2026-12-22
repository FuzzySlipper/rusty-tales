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
    VaultItem = 8,
    ActorItem = 9,
    Custom = 10,
    DroppedPickup = 11,
    CorpseItem = 12,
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
        string? characterId = null,
        string? partyId = null,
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
        CharacterId = characterId;
        PartyId = partyId;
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

    /// <summary>Permanent character ID for a character or its belongings.</summary>
    public string? CharacterId { get; }

    /// <summary>Party ID for an item in its shared stash.</summary>
    public string? PartyId { get; }

    public bool IsStash => PartyId is not null;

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

    public static EntityPlace PartyMember(string characterId) =>
        new(EntityPlaceKind.PartyMember, $"character:{characterId}", characterId: characterId);

    public static EntityPlace WornItem(string characterId, string slot, int slotPosition, IReadOnlyList<int>? containerPath = null) =>
        new(EntityPlaceKind.WornItem, $"worn:{characterId}:{slot}:{slotPosition}{FormatPath(containerPath)}",
            characterId: characterId, slot: slot, slotPosition: slotPosition, containerPath: containerPath);

    public static EntityPlace PackItem(string characterId, int cell, IReadOnlyList<int>? containerPath = null) =>
        new(EntityPlaceKind.PackItem, $"pack:{characterId}:{cell}{FormatPath(containerPath)}",
            characterId: characterId, index: cell, containerPath: containerPath);

    public static EntityPlace StashItem(string partyId, int cell, IReadOnlyList<int>? containerPath = null) =>
        new(EntityPlaceKind.PackItem, $"stash:{partyId}:{cell}{FormatPath(containerPath)}",
            partyId: partyId, index: cell, containerPath: containerPath);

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

    public static EntityPlace VaultItem(int cell, IReadOnlyList<int>? containerPath = null) =>
        new(EntityPlaceKind.VaultItem, $"vault:{cell}{FormatPath(containerPath)}",
            index: cell, containerPath: containerPath);

    public static EntityPlace ActorItem(string areaId, string actorId, int itemIndex, IReadOnlyList<int>? containerPath = null) =>
        new(EntityPlaceKind.ActorItem, $"actoritem:{areaId}@{actorId}:{itemIndex}{FormatPath(containerPath)}",
            areaId: areaId, targetId: actorId, index: itemIndex, containerPath: containerPath);

    public static EntityPlace DroppedPickup(string areaId, string pickupId, IReadOnlyList<int>? containerPath = null) =>
        new(EntityPlaceKind.DroppedPickup, $"pickup:{areaId}@{pickupId}{FormatPath(containerPath)}",
            areaId: areaId, targetId: pickupId, containerPath: containerPath);

    public static EntityPlace CorpseItem(string areaId, string corpseId, int itemIndex, IReadOnlyList<int>? containerPath = null) =>
        new(EntityPlaceKind.CorpseItem, $"corpseitem:{areaId}@{corpseId}:{itemIndex}{FormatPath(containerPath)}",
            areaId: areaId, targetId: corpseId, index: itemIndex, containerPath: containerPath);

    /// <summary>Wraps any domain-registered opaque place key (for example <c>body:...</c>, <c>bodymember:...</c>, <c>beacon:...</c>).</summary>
    public static EntityPlace Custom(string key, string? areaId = null, string? targetId = null, int x = 0, int y = 0) =>
        new(EntityPlaceKind.Custom, key, areaId: areaId, targetId: targetId, x: x, y: y);

    /// <summary>
    /// Parses a canonical <see cref="Key"/> back into an <see cref="EntityPlace"/>, returning
    /// <see langword="false"/> if the string is not a well-formed place key.
    /// </summary>
    public static bool TryParse(string? key, out EntityPlace? place)
    {
        place = null;
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        string trimmed = key.Trim();
        int slash = trimmed.IndexOf('/', StringComparison.Ordinal);
        string head = slash >= 0 ? trimmed[..slash] : trimmed;
        int[]? containerPath = null;
        if (slash >= 0)
        {
            string[] segs = trimmed[(slash + 1)..].Split('/');
            containerPath = new int[segs.Length];
            for (int i = 0; i < segs.Length; i++)
            {
                if (!int.TryParse(segs[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int slot) || slot < 0)
                {
                    return false;
                }

                containerPath[i] = slot;
            }
        }

        int firstColon = head.IndexOf(':', StringComparison.Ordinal);
        if (firstColon <= 0 || firstColon == head.Length - 1)
        {
            return false;
        }

        string prefix = head[..firstColon];
        string body = head[(firstColon + 1)..];

        switch (prefix)
        {
            case "character":
                if (containerPath is not null)
                {
                    return false;
                }

                if (IsIdentity(body))
                {
                    place = PartyMember(body);
                    return true;
                }

                return false;

            case "pack":
            case "stash":
            {
                int sep = body.IndexOf(':', StringComparison.Ordinal);
                if (sep <= 0 || sep == body.Length - 1)
                {
                    return false;
                }

                string ownerId = body[..sep];
                if (IsIdentity(ownerId)
                    && int.TryParse(body[(sep + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cell)
                    && cell >= 0)
                {
                    place = prefix == "stash" ? StashItem(ownerId, cell, containerPath) : PackItem(ownerId, cell, containerPath);
                    return true;
                }

                return false;
            }

            case "worn":
            {
                int sep1 = body.IndexOf(':', StringComparison.Ordinal);
                int sep2 = body.LastIndexOf(':');
                if (sep1 <= 0 || sep2 <= sep1 + 1 || sep2 == body.Length - 1)
                {
                    return false;
                }

                string slot = body[(sep1 + 1)..sep2];
                string characterId = body[..sep1];
                if (IsIdentity(characterId)
                    && int.TryParse(body[(sep2 + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int slotPos)
                    && slotPos >= 0)
                {
                    place = WornItem(characterId, slot, slotPos, containerPath);
                    return true;
                }

                return false;
            }

            case "vault":
                if (int.TryParse(body, NumberStyles.Integer, CultureInfo.InvariantCulture, out int vaultCell) && vaultCell >= 0)
                {
                    place = VaultItem(vaultCell, containerPath);
                    return true;
                }

                return false;

            case "object":
            {
                if (containerPath is not null)
                {
                    return false;
                }

                int at = body.IndexOf('@', StringComparison.Ordinal);
                if (at > 0 && at < body.Length - 1)
                {
                    place = AreaObject(body[..at], body[(at + 1)..]);
                    return true;
                }

                return false;
            }

            case "objitem":
            {
                int at = body.IndexOf('@', StringComparison.Ordinal);
                int lastColon = body.LastIndexOf(':');
                if (at > 0 && lastColon > at + 1 && lastColon < body.Length - 1
                    && int.TryParse(body[(lastColon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx)
                    && idx >= 0)
                {
                    place = ObjectItem(body[..at], body[(at + 1)..lastColon], idx, containerPath);
                    return true;
                }

                return false;
            }

            case "actoritem":
            {
                int at = body.IndexOf('@', StringComparison.Ordinal);
                int lastColon = body.LastIndexOf(':');
                if (at > 0 && lastColon > at + 1 && lastColon < body.Length - 1
                    && int.TryParse(body[(lastColon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx)
                    && idx >= 0)
                {
                    place = ActorItem(body[..at], body[(at + 1)..lastColon], idx, containerPath);
                    return true;
                }

                return false;
            }

            case "pickup":
            {
                int at = body.IndexOf('@', StringComparison.Ordinal);
                if (at > 0 && at < body.Length - 1)
                {
                    place = DroppedPickup(body[..at], body[(at + 1)..], containerPath);
                    return true;
                }

                return false;
            }

            case "corpseitem":
            {
                int at = body.IndexOf('@', StringComparison.Ordinal);
                int lastColon = body.LastIndexOf(':');
                if (at > 0 && lastColon > at + 1 && lastColon < body.Length - 1
                    && int.TryParse(body[(lastColon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx)
                    && idx >= 0)
                {
                    place = CorpseItem(body[..at], body[(at + 1)..lastColon], idx, containerPath);
                    return true;
                }

                return false;
            }

            case "floor":
            {
                int at = body.IndexOf('@', StringComparison.Ordinal);
                int lastColon = body.LastIndexOf(':');
                if (at > 0 && lastColon > at + 1 && lastColon < body.Length - 1
                    && int.TryParse(body[(lastColon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx)
                    && idx >= 0)
                {
                    string coords = body[(at + 1)..lastColon];
                    int comma = coords.IndexOf(',', StringComparison.Ordinal);
                    if (comma > 0 && comma < coords.Length - 1
                        && int.TryParse(coords[..comma], NumberStyles.Integer, CultureInfo.InvariantCulture, out int x)
                        && int.TryParse(coords[(comma + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int y))
                    {
                        place = FloorItem(body[..at], x, y, idx, containerPath);
                        return true;
                    }
                }

                return false;
            }

            case "actor":
            {
                if (containerPath is not null)
                {
                    return false;
                }

                int at = body.IndexOf('@', StringComparison.Ordinal);
                if (at > 0 && at < body.Length - 1)
                {
                    place = AreaActor(body[..at], body[(at + 1)..]);
                    return true;
                }

                return false;
            }

            case "tile":
            {
                if (containerPath is not null)
                {
                    return false;
                }

                int at = body.IndexOf('@', StringComparison.Ordinal);
                if (at > 0 && at < body.Length - 1)
                {
                    string coords = body[(at + 1)..];
                    int comma = coords.IndexOf(',', StringComparison.Ordinal);
                    if (comma > 0 && comma < coords.Length - 1
                        && int.TryParse(coords[..comma], NumberStyles.Integer, CultureInfo.InvariantCulture, out int x)
                        && int.TryParse(coords[(comma + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int y))
                    {
                        place = Tile(body[..at], x, y);
                        return true;
                    }
                }

                return false;
            }

            default:
                return false;
        }
    }

    public int CompareTo(EntityPlace? other) =>
        other is null ? 1 : string.CompareOrdinal(Key, other.Key);

    public bool Equals(EntityPlace? other) =>
        other is not null && string.Equals(Key, other.Key, StringComparison.Ordinal);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Key);

    public override string ToString() => Key;

    private static bool IsIdentity(string value) => value.Length > 2
        && value[0] is (>= 'a' and <= 'z') or (>= '0' and <= '9')
        && value[^1] != '.' && value.Contains('.') && !value.Contains("..", StringComparison.Ordinal)
        && value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-' or '.');

    private static string FormatPath(IReadOnlyList<int>? path) =>
        path is null || path.Count == 0
            ? ""
            : "/" + string.Join("/", path.Select(i => i.ToString(CultureInfo.InvariantCulture)));
}
