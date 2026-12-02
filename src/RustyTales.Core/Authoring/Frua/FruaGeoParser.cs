using System.Buffers.Binary;
using System.Text;

namespace RustyTales.Core.Authoring.Frua;

/// <summary>Resolved wall classification combining FRUA blockage nibble and wall-set slot metadata.</summary>
public enum FruaWallKind
{
    Open = 0,
    Wall = 1,
    Door = 2,
    SecretDoor = 3,
    LockedDoor = 4,
    LockedSecretDoor = 5,
}

/// <summary>Decoded FRUA cell edge combining blockage bits, wall-set ID, and sub-slot.</summary>
public sealed record FruaWallClassification(
    FruaWallKind Kind,
    byte BlockageNibble,
    byte ArtSlot,
    byte WallSetId,
    byte SubSlot,
    byte KeyNumber);

/// <summary>One of the 8 entry points in a FRUA <c>GEO###.DAT</c> header.</summary>
public sealed record FruaEntryPoint(int Index, int X, int Y, string Facing);

/// <summary>One of the 8 per-zone rest events in a FRUA <c>GEO###.DAT</c> header.</summary>
public sealed record FruaRestEvent(int ZoneIndex, byte Minutes, byte EventIndex, byte PercentChance, bool NoRest);

/// <summary>One of the 8 step events in a FRUA <c>GEO###.DAT</c> header.</summary>
public sealed record FruaStepEvent(int Index, byte StepCount, byte EventIndex, byte ExcludedZoneMask);

/// <summary>One decoded 6-byte cell from a FRUA <c>GEO###.DAT</c> <c>MAP</c> section.</summary>
public sealed record FruaGeoCell(
    int X,
    int Y,
    byte NorthWall,
    byte EastWall,
    byte SouthWall,
    byte WestWall,
    byte EventIndex,
    byte BackdropSlot,
    byte Zone);

/// <summary>
/// Parsed authentic FRUA <c>GEO###.DAT</c> container (header, wall/backdrop metadata,
/// entry points, zones, rest/step events, 576×6-byte <c>MAP</c>, 100×20-byte <c>ENCR</c>,
/// and 6-bit packed <c>STRG</c>).
/// </summary>
public sealed record FruaGeoLevel(
    int LevelNumber,
    string SourceFile,
    string Name,
    int Width,
    int Height,
    bool IsOverland,
    bool AllowAreaView,
    byte[] WallSlots,
    byte[] BackdropSlots,
    byte DungeonCombatArtSlot,
    byte WildernessCombatArtSlot,
    IReadOnlyList<FruaEntryPoint> EntryPoints,
    IReadOnlyList<FruaRestEvent> RestEvents,
    IReadOnlyList<FruaStepEvent> StepEvents,
    IReadOnlyList<string> ZoneNames,
    byte CampPicture,
    byte TreasurePicture,
    IReadOnlyList<FruaGeoCell> Cells,
    IReadOnlyList<FruaEventRecord> EmbeddedEvents,
    IReadOnlyDictionary<int, string> EmbeddedStrings);

/// <summary>Per-sub-slot wall-art kind inside a FRUA 5-slot wall set.</summary>
public enum FruaWallSlotKind
{
    None,
    Wall,
    Door,
}

/// <summary>
/// Wall-set slot metadata for standard FRUA wall sets (1..16). Each FRUA wall set defines
/// 5 sub-slots (1..5): wall sets specify which sub-slots render as doors/openings versus
/// solid wall surfaces, so an <c>Open</c> (0x00) blockage byte resolves to an unlocked door
/// only when its active wall set and sub-slot are a door slot.
/// </summary>
public static class FruaWallSetMetadata
{
    /// <summary>Standard FRUA wall-set display names (indices 0..16).</summary>
    public static readonly string[] StandardWallSetNames =
    [
        "none",
        "Rock A",
        "Rock B",
        "Adobe",
        "Webs",
        "Brick",
        "Cave",
        "Wood A",
        "Wood B",
        "Wasteland",
        "Marble",
        "Tree A",
        "Tree B",
        "Coral A",
        "Coral B",
        "Lava",
        "Fire Brick",
    ];

    /// <summary>
    /// Exact 5-slot metadata per FRUA wall-set ID (indices 0..16; sub-slots 1..5 at offsets 0..4),
    /// matching standard FRUA wall definitions (e.g. Brick set 5 has door slots 2..5, Cave set 6
    /// has door slot 2, Webs set 4 has door slot 5).
    /// </summary>
    private static readonly FruaWallSlotKind[][] StandardWallSetSlots =
    [
        // 0: None
        [FruaWallSlotKind.None, FruaWallSlotKind.None, FruaWallSlotKind.None, FruaWallSlotKind.None, FruaWallSlotKind.None],
        // 1: Rock A
        [FruaWallSlotKind.Wall, FruaWallSlotKind.Door, FruaWallSlotKind.Door, FruaWallSlotKind.Door, FruaWallSlotKind.Door],
        // 2: Rock B
        [FruaWallSlotKind.Wall, FruaWallSlotKind.Door, FruaWallSlotKind.Door, FruaWallSlotKind.Door, FruaWallSlotKind.Wall],
        // 3: Adobe
        [FruaWallSlotKind.Wall, FruaWallSlotKind.Wall, FruaWallSlotKind.Door, FruaWallSlotKind.Door, FruaWallSlotKind.Wall],
        // 4: Webs
        [FruaWallSlotKind.Wall, FruaWallSlotKind.Wall, FruaWallSlotKind.Wall, FruaWallSlotKind.Wall, FruaWallSlotKind.Door],
        // 5: Brick
        [FruaWallSlotKind.Wall, FruaWallSlotKind.Door, FruaWallSlotKind.Door, FruaWallSlotKind.Door, FruaWallSlotKind.Door],
        // 6: Cave
        [FruaWallSlotKind.Wall, FruaWallSlotKind.Door, FruaWallSlotKind.Wall, FruaWallSlotKind.Wall, FruaWallSlotKind.Wall],
        // 7: Wood A
        [FruaWallSlotKind.Wall, FruaWallSlotKind.Wall, FruaWallSlotKind.Door, FruaWallSlotKind.Door, FruaWallSlotKind.Door],
        // 8: Wood B
        [FruaWallSlotKind.Wall, FruaWallSlotKind.Wall, FruaWallSlotKind.Door, FruaWallSlotKind.Door, FruaWallSlotKind.Wall],
        // 9: Wasteland
        [FruaWallSlotKind.None, FruaWallSlotKind.Door, FruaWallSlotKind.Wall, FruaWallSlotKind.Wall, FruaWallSlotKind.None],
        // 10: Marble
        [FruaWallSlotKind.Wall, FruaWallSlotKind.Wall, FruaWallSlotKind.Door, FruaWallSlotKind.Wall, FruaWallSlotKind.Wall],
        // 11: Tree A
        [FruaWallSlotKind.Wall, FruaWallSlotKind.Door, FruaWallSlotKind.Wall, FruaWallSlotKind.Wall, FruaWallSlotKind.Wall],
        // 12: Tree B
        [FruaWallSlotKind.None, FruaWallSlotKind.Wall, FruaWallSlotKind.Wall, FruaWallSlotKind.Wall, FruaWallSlotKind.Wall],
        // 13: Coral A
        [FruaWallSlotKind.Wall, FruaWallSlotKind.Door, FruaWallSlotKind.Door, FruaWallSlotKind.Door, FruaWallSlotKind.Wall],
        // 14: Coral B
        [FruaWallSlotKind.Wall, FruaWallSlotKind.Wall, FruaWallSlotKind.Door, FruaWallSlotKind.Wall, FruaWallSlotKind.Wall],
        // 15: Lava
        [FruaWallSlotKind.Wall, FruaWallSlotKind.Door, FruaWallSlotKind.Door, FruaWallSlotKind.Wall, FruaWallSlotKind.Wall],
        // 16: Fire Brick
        [FruaWallSlotKind.Wall, FruaWallSlotKind.Door, FruaWallSlotKind.Door, FruaWallSlotKind.Door, FruaWallSlotKind.Door],
    ];

    /// <summary>Returns the wall-art slot kind for <paramref name="subSlot"/> (1..5) of <paramref name="wallSetId"/> (1..16).</summary>
    public static FruaWallSlotKind SlotKind(byte wallSetId, byte subSlot)
    {
        if (wallSetId == 0 || wallSetId >= StandardWallSetSlots.Length || subSlot < 1 || subSlot > 5)
        {
            return FruaWallSlotKind.None;
        }

        return StandardWallSetSlots[wallSetId][subSlot - 1];
    }

    /// <summary>Returns true if sub-slot <paramref name="subSlot"/> (1..5) of FRUA wall set <paramref name="wallSetId"/> (1..16) is a door slot.</summary>
    public static bool IsDoorSlot(byte wallSetId, byte subSlot) =>
        SlotKind(wallSetId, subSlot) == FruaWallSlotKind.Door;

    /// <summary>
    /// Classifies a FRUA cell edge byte using both its blockage high nibble (<c>&amp; 0xF0</c>)
    /// and its wall-set metadata (<paramref name="wallSlots"/> + low nibble <c>&amp; 0x0F</c>).
    /// </summary>
    public static FruaWallClassification ClassifyWall(byte wallByte, IReadOnlyList<byte> wallSlots)
    {
        byte blockage = (byte)(wallByte & 0xF0);
        byte artSlot = (byte)(wallByte & 0x0F);

        byte wallSetId = 0;
        byte subSlot = 0;
        if (artSlot > 0)
        {
            int setIndex = (artSlot - 1) / 5;
            subSlot = (byte)(((artSlot - 1) % 5) + 1);
            if (setIndex < wallSlots.Count)
            {
                wallSetId = wallSlots[setIndex];
            }
        }

        // High nibble blockage codes (FRUA specification):
        //   0x00       = Open (door if active wall set's sub-slot is a door slot; else open)
        //   0x10       = Secret
        //   0x20       = Locked
        //   0x30       = Locked Secret
        //   0x40       = Wizard Locked
        //   0x50       = Wizard Locked Secret
        //   0x60..0xD0 = Locked: Key #1..#8
        //   0xE0       = Blocked (solid wall)
        //   0xF0       = Blocked Secret / False Door (solid wall)
        if (blockage is 0xE0 or 0xF0)
        {
            return new FruaWallClassification(FruaWallKind.Wall, blockage, artSlot, wallSetId, subSlot, KeyNumber: 0);
        }

        if (blockage == 0x10)
        {
            return new FruaWallClassification(FruaWallKind.SecretDoor, blockage, artSlot, wallSetId, subSlot, KeyNumber: 0);
        }

        if (blockage is 0x30 or 0x50)
        {
            return new FruaWallClassification(FruaWallKind.LockedSecretDoor, blockage, artSlot, wallSetId, subSlot, KeyNumber: 0);
        }

        if (blockage is 0x20 or 0x40)
        {
            return new FruaWallClassification(FruaWallKind.LockedDoor, blockage, artSlot, wallSetId, subSlot, KeyNumber: 0);
        }

        if (blockage >= 0x60 && blockage <= 0xD0)
        {
            byte keyNum = (byte)(((blockage - 0x60) >> 4) + 1);
            return new FruaWallClassification(FruaWallKind.LockedDoor, blockage, artSlot, wallSetId, subSlot, KeyNumber: keyNum);
        }

        // Open blockage (0x00): depends on wall-set metadata!
        FruaWallKind openKind = artSlot > 0 && IsDoorSlot(wallSetId, subSlot)
            ? FruaWallKind.Door
            : FruaWallKind.Open;
        return new FruaWallClassification(openKind, blockage, artSlot, wallSetId, subSlot, KeyNumber: 0);
    }
}

/// <summary>
/// Parses authentic FRUA binary <c>GEO###.DAT</c> container files (12,962 bytes:
/// <c>FORM</c>/<c>AMOD</c>/<c>HDR </c> header with height/width at bytes 26/27,
/// <c>MAP </c> section with 576 × 6-byte cells, <c>ENCR</c> section with 100 × 20-byte events,
/// and <c>STRG</c> section with 6-bit packed strings).
/// </summary>
public static class FruaGeoParser
{
    public const int StandardFileSize = 12962;
    public const int HeaderSize = 314;
    public const int MapCellSize = 6;
    public const int MaxMapCells = 576;
    public const int MapSectionPayloadSize = MaxMapCells * MapCellSize; // 3456
    public const int EncrSectionPayloadSize = FruaEventParser.MaxEncrEvents * FruaEventParser.EncrRecordSize; // 2000

    public const int StandardMapPayloadOffset = 322;
    public const int StandardEncrPayloadOffset = 3786;
    public const int StandardStrgPayloadOffset = 5794;

    private const int NumEntryPoints = 8;
    private const int NumRestEvents = 8;
    private const int NumStepEvents = 8;
    private const int NumZones = 8;

    /// <summary>
    /// Parses a FRUA <c>GEO###.DAT</c> container file.
    /// Reads header metadata (height at offset 26, width at offset 27, wall/backdrop slots,
    /// 8 entry points, rest/step events, area &amp; zone names), locates and parses the
    /// <c>MAP</c> (576×6-byte cells), <c>ENCR</c> (100×20-byte events), and <c>STRG</c>
    /// (6-bit packed string table) sections.
    /// </summary>
    public static FruaGeoLevel Parse(ReadOnlySpan<byte> data, int levelNumber, string sourceFile)
    {
        if (data.Length < StandardMapPayloadOffset + MapCellSize)
        {
            throw new InvalidDataException(
                $"FRUA GEO file '{sourceFile}' is too small ({data.Length} bytes; expected a FRUA GEO container of at least {StandardMapPayloadOffset + MapSectionPayloadSize} bytes).");
        }

        // Locate container sections via IFF/AMOD tags (with fallback to standard FRUA offsets).
        LocateSections(data, out int mapOffset, out int mapSize, out int encrOffset, out int encrSize, out int strgOffset, out int strgSize);

        if (mapOffset < 0 || mapOffset + MapCellSize > data.Length)
        {
            throw new InvalidDataException($"FRUA GEO file '{sourceFile}' is missing a valid MAP section.");
        }

        // Header fields (offsets match DOS/Mac FRUA GEO###.DAT container):
        //   26: ModuleHeight, 27: ModuleWidth
        //   28..30: WallSlots[3] (all 255 => overland)
        //   31: AreaViewFlag (0 => allow area view)
        //   32..35: BackdropSlots[4]
        //   36: DungeonCombatArtSlot, 37: WildernessCombatArtSlot
        //   38..69: 8 EntryPoints × 4 bytes (row, col, facing, unused)
        //   70..101: 8 RestEvents × 4 bytes (minutes, unused, eventCode, chance|noRest)
        //   102..133: 8 StepEvents × 4 bytes (numSteps, unused, eventCode, excludedZoneMask)
        //   142..157: ModuleName (16 bytes ASCII)
        //   158..285: 8 ZoneNames × 16 bytes ASCII
        //   312: CampPicture, 313: TreasurePicture
        int height = data[26];
        int width = data[27];
        if (height <= 0 || width <= 0 || height * width > MaxMapCells)
        {
            throw new InvalidDataException(
                $"FRUA GEO file '{sourceFile}' has invalid dimensions width={width}, height={height} (product must be 1..{MaxMapCells}).");
        }

        byte[] wallSlots = [data[28], data[29], data[30]];
        bool isOverland = wallSlots[0] == 255 && wallSlots[1] == 255 && wallSlots[2] == 255;
        bool allowAreaView = data[31] == 0;
        byte[] backdropSlots = [data[32], data[33], data[34], data[35]];
        byte dungeonCombatArt = data[36];
        byte wildernessCombatArt = data[37];

        List<FruaEntryPoint> entryPoints = new(NumEntryPoints);
        for (int i = 0; i < NumEntryPoints; i++)
        {
            int off = 38 + i * 4;
            int row = data[off];
            int col = data[off + 1];
            string facing = DecodeEntryFacing(data[off + 2]);
            entryPoints.Add(new FruaEntryPoint(i + 1, col, row, facing));
        }

        List<FruaRestEvent> restEvents = new(NumRestEvents);
        for (int i = 0; i < NumRestEvents; i++)
        {
            int off = 70 + i * 4;
            byte minutes = data[off];
            byte evIdx = data[off + 2];
            byte chanceByte = data[off + 3];
            restEvents.Add(new FruaRestEvent(
                ZoneIndex: i,
                Minutes: minutes,
                EventIndex: evIdx,
                PercentChance: (byte)(chanceByte & 0x7F),
                NoRest: (chanceByte & 0x80) != 0));
        }

        List<FruaStepEvent> stepEvents = new(NumStepEvents);
        for (int i = 0; i < NumStepEvents; i++)
        {
            int off = 102 + i * 4;
            stepEvents.Add(new FruaStepEvent(
                Index: i + 1,
                StepCount: data[off],
                EventIndex: data[off + 2],
                ExcludedZoneMask: data[off + 3]));
        }

        string name = ReadNullTerminatedAscii(data.Slice(142, 16));
        if (name.Length == 0)
        {
            name = $"Level {levelNumber}";
        }

        List<string> zoneNames = new(NumZones);
        for (int i = 0; i < NumZones; i++)
        {
            zoneNames.Add(ReadNullTerminatedAscii(data.Slice(158 + i * 16, 16)));
        }

        byte campPic = data[312];
        byte treasurePic = data[313];

        // Parse MAP section: width * height cells, 6 bytes each (row-major: index = y * width + x).
        int neededMapBytes = width * height * MapCellSize;
        if (mapOffset + neededMapBytes > data.Length || mapSize < neededMapBytes)
        {
            throw new InvalidDataException(
                $"FRUA GEO file '{sourceFile}' MAP section truncated: need {neededMapBytes} bytes for {width}x{height}, got {Math.Min(mapSize, data.Length - mapOffset)}.");
        }

        List<FruaGeoCell> cells = new(width * height);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int cellOff = mapOffset + (y * width + x) * MapCellSize;
                byte north = data[cellOff];
                byte east = data[cellOff + 1];
                byte south = data[cellOff + 2];
                byte west = data[cellOff + 3];
                byte evIdx = data[cellOff + 4];
                byte backdropAndZone = data[cellOff + 5];

                byte backdropSlot = (byte)(backdropAndZone & 0x03);
                byte zone = (byte)((backdropAndZone >> 2) & 0x07);

                cells.Add(new FruaGeoCell(
                    X: x,
                    Y: y,
                    NorthWall: north,
                    EastWall: east,
                    SouthWall: south,
                    WestWall: west,
                    EventIndex: evIdx,
                    BackdropSlot: backdropSlot,
                    Zone: zone));
            }
        }

        // Parse embedded ENCR section (100 × 20-byte events).
        List<FruaEventRecord> embeddedEvents = [];
        if (encrOffset >= 0 && encrOffset + FruaEventParser.EncrRecordSize <= data.Length)
        {
            int actualEncrLen = Math.Min(encrSize, data.Length - encrOffset);
            embeddedEvents = FruaEventParser.ParseEncrEvents(data.Slice(encrOffset, actualEncrLen), levelNumber, sourceFile);
        }

        // Parse embedded STRG section (6-bit packed string table).
        Dictionary<int, string> embeddedStrings = [];
        if (strgOffset >= 0 && strgOffset + FruaEventParser.StrgHeaderSize + FruaEventParser.MaxGeoStrings <= data.Length)
        {
            int actualStrgLen = Math.Min(strgSize, data.Length - strgOffset);
            embeddedStrings = FruaEventParser.ParseGeoStrings(data.Slice(strgOffset, actualStrgLen));
        }

        return new FruaGeoLevel(
            LevelNumber: levelNumber,
            SourceFile: sourceFile,
            Name: name,
            Width: width,
            Height: height,
            IsOverland: isOverland,
            AllowAreaView: allowAreaView,
            WallSlots: wallSlots,
            BackdropSlots: backdropSlots,
            DungeonCombatArtSlot: dungeonCombatArt,
            WildernessCombatArtSlot: wildernessCombatArt,
            EntryPoints: entryPoints,
            RestEvents: restEvents,
            StepEvents: stepEvents,
            ZoneNames: zoneNames,
            CampPicture: campPic,
            TreasurePicture: treasurePic,
            Cells: cells,
            EmbeddedEvents: embeddedEvents,
            EmbeddedStrings: embeddedStrings);
    }

    private static void LocateSections(
        ReadOnlySpan<byte> data,
        out int mapOffset,
        out int mapSize,
        out int encrOffset,
        out int encrSize,
        out int strgOffset,
        out int strgSize)
    {
        mapOffset = -1;
        mapSize = 0;
        encrOffset = -1;
        encrSize = 0;
        strgOffset = -1;
        strgSize = 0;

        // First, attempt structured chunk walk if FORM/AMOD or HDR chunk tags are present.
        int walkStart = 0;
        if (data.Length >= 16 && IsTag(data[..4], "FORM"))
        {
            walkStart = IsTag(data.Slice(8, 4), "AMOD") ? 16 : 8;
        }
        else if (data.Length >= 8 && IsTag(data[..4], "AMOD"))
        {
            walkStart = 8;
        }

        if (walkStart > 0 && walkStart + 8 <= data.Length && IsTag(data.Slice(walkStart, 4), "HDR "))
        {
            int pos = walkStart;
            while (pos + 8 <= data.Length)
            {
                ReadOnlySpan<byte> tag = data.Slice(pos, 4);
                int chunkSize = ReadChunkSize(data.Slice(pos + 4, 4), data.Length - (pos + 8));
                int payloadStart = pos + 8;

                if (IsMapTag(tag))
                {
                    mapOffset = payloadStart;
                    mapSize = chunkSize > 0 ? chunkSize : MapSectionPayloadSize;
                }
                else if (IsTag(tag, "ENCR"))
                {
                    encrOffset = payloadStart;
                    encrSize = chunkSize > 0 ? chunkSize : EncrSectionPayloadSize;
                }
                else if (IsTag(tag, "STRG"))
                {
                    strgOffset = payloadStart;
                    strgSize = chunkSize > 0 ? chunkSize : FruaEventParser.StrgSectionSize;
                }

                if (chunkSize <= 0)
                {
                    break;
                }

                int step = 8 + chunkSize + (chunkSize & 1);
                if (pos + step <= pos)
                {
                    break;
                }

                pos += step;
            }
        }

        // Fallback to standard fixed FRUA GEO###.DAT section offsets (supporting raw or DOS-tagged layouts).
        if (mapOffset < 0 && data.Length >= StandardMapPayloadOffset + MapCellSize)
        {
            if (IsMapTag(data.Slice(314, 4)) || data.Length >= StandardMapPayloadOffset + MapSectionPayloadSize)
            {
                mapOffset = StandardMapPayloadOffset;
                mapSize = Math.Min(MapSectionPayloadSize, data.Length - mapOffset);
            }
        }

        if (encrOffset < 0 && data.Length >= StandardEncrPayloadOffset + FruaEventParser.EncrRecordSize)
        {
            if (IsTag(data.Slice(3778, 4), "ENCR") || data.Length >= StandardEncrPayloadOffset + EncrSectionPayloadSize)
            {
                encrOffset = StandardEncrPayloadOffset;
                encrSize = Math.Min(EncrSectionPayloadSize, data.Length - encrOffset);
            }
        }

        if (strgOffset < 0 && data.Length >= StandardStrgPayloadOffset + FruaEventParser.StrgHeaderSize + FruaEventParser.MaxGeoStrings)
        {
            if (IsTag(data.Slice(5786, 4), "STRG") || data.Length >= StandardFileSize)
            {
                strgOffset = StandardStrgPayloadOffset;
                strgSize = Math.Min(FruaEventParser.StrgSectionSize, data.Length - strgOffset);
            }
        }
    }

    private static int ReadChunkSize(ReadOnlySpan<byte> sizeBytes, int maxRemaining)
    {
        uint be = BinaryPrimitives.ReadUInt32BigEndian(sizeBytes);
        if (be > 0 && be <= (uint)maxRemaining)
        {
            return (int)be;
        }

        uint le = BinaryPrimitives.ReadUInt32LittleEndian(sizeBytes);
        if (le > 0 && le <= (uint)maxRemaining)
        {
            return (int)le;
        }

        return 0;
    }

    private static bool IsTag(ReadOnlySpan<byte> bytes, string expected)
    {
        if (bytes.Length < 4)
        {
            return false;
        }

        for (int i = 0; i < 4; i++)
        {
            char actual = char.ToUpperInvariant((char)bytes[i]);
            char want = char.ToUpperInvariant(expected[i]);
            if (actual != want)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsMapTag(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 4
        && char.ToUpperInvariant((char)bytes[0]) == 'M'
        && char.ToUpperInvariant((char)bytes[1]) == 'A'
        && char.ToUpperInvariant((char)bytes[2]) == 'P'
        && (bytes[3] == (byte)' ' || bytes[3] == 0);

    private static string DecodeEntryFacing(byte raw) => (raw & 0x07) switch
    {
        2 => "east",
        4 => "south",
        6 => "west",
        1 => "east",
        3 => "west",
        _ => "north",
    };

    public static string ReadNullTerminatedAscii(ReadOnlySpan<byte> slice)
    {
        int len = slice.IndexOf((byte)0);
        ReadOnlySpan<byte> valid = len >= 0 ? slice[..len] : slice;
        return Encoding.ASCII.GetString(valid).Trim();
    }

    public static int ExtractTrailingNumber(string fileName, int fallback)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName);
        int end = stem.Length;
        int start = end;
        while (start > 0 && char.IsDigit(stem[start - 1]))
        {
            start--;
        }

        return start < end && int.TryParse(stem[start..end], out int num) && num > 0 ? num : fallback;
    }
}
