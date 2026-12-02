using System.Buffers.Binary;
using System.Text;

namespace RustyTales.Core.Authoring.Frua;

/// <summary>One decoded cell from a FRUA <c>GEO###.DAT</c> 16×16 binary map grid.</summary>
public sealed record FruaGeoCell(
    int X,
    int Y,
    byte NorthWall,
    byte EastWall,
    byte SouthWall,
    byte WestWall,
    byte EventIndex,
    byte Zone,
    bool HasBackdrop,
    bool Darkness,
    bool Antimagic,
    bool Spinner,
    byte OverlandTile);

/// <summary>Parsed FRUA <c>GEO###.DAT</c> dungeon or overland map.</summary>
public sealed record FruaGeoLevel(
    int LevelNumber,
    string SourceFile,
    string Name,
    int Width,
    int Height,
    bool IsOverland,
    int EntryX,
    int EntryY,
    string EntryFacing,
    IReadOnlyList<FruaGeoCell> Cells);

/// <summary>
/// Parses FRUA binary <c>GEO###.DAT</c> map files (16×16 default grid, 4 bytes per cell:
/// N/E wall nibbles, S/W wall nibbles, 1-based event chain index, zone &amp; cell flags).
/// </summary>
public static class FruaGeoParser
{
    public const int DefaultDimension = 16;
    private const int HeaderSize = 32;

    /// <summary>
    /// Binary header layout (32 bytes):
    /// <list type="bullet">
    /// <item><c>0..15</c>: Null-padded ASCII level name.</item>
    /// <item><c>16</c>: Width (0 defaults to 16).</item>
    /// <item><c>17</c>: Height (0 defaults to 16).</item>
    /// <item><c>18</c>: Flags (bit 0 = overland map).</item>
    /// <item><c>19</c>: Start entry X.</item>
    /// <item><c>20</c>: Start entry Y.</item>
    /// <item><c>21</c>: Start entry facing (0=N, 1=E, 2=S, 3=W).</item>
    /// <item><c>22..31</c>: Wall/backdrop slot metadata (reserved).</item>
    /// </list>
    /// Followed by <c>Width * Height * 4</c> bytes (row-major, Y outer, X inner).
    /// Also accepts headerless raw 1024-byte (16×16×4) FRUA <c>GEO###.DAT</c> dumps.
    /// </summary>
    public static FruaGeoLevel Parse(ReadOnlySpan<byte> data, int levelNumber, string sourceFile)
    {
        string name = $"Level {levelNumber}";
        int width = DefaultDimension;
        int height = DefaultDimension;
        bool isOverland = false;
        int entryX = 0;
        int entryY = 0;
        string entryFacing = "east";
        int cellOffset;

        // Raw 16x16x4 headerless dump (1024 bytes) vs 32-byte header + cell grid.
        if (data.Length == DefaultDimension * DefaultDimension * 4)
        {
            cellOffset = 0;
        }
        else if (data.Length >= HeaderSize)
        {
            string rawName = ReadNullTerminatedAscii(data[..16]);
            if (rawName.Length > 0)
            {
                name = rawName;
            }

            int hdrW = data[16];
            int hdrH = data[17];
            width = hdrW > 0 && hdrW <= 64 ? hdrW : DefaultDimension;
            height = hdrH > 0 && hdrH <= 64 ? hdrH : DefaultDimension;
            isOverland = (data[18] & 0x01) != 0;
            entryX = Math.Clamp((int)data[19], 0, width - 1);
            entryY = Math.Clamp((int)data[20], 0, height - 1);
            entryFacing = (data[21] & 0x03) switch
            {
                0 => "north",
                1 => "east",
                2 => "south",
                _ => "west",
            };
            cellOffset = HeaderSize;
        }
        else
        {
            throw new InvalidDataException($"FRUA GEO file '{sourceFile}' is too small ({data.Length} bytes).");
        }

        int expectedBytes = cellOffset + width * height * 4;
        if (data.Length < expectedBytes)
        {
            throw new InvalidDataException($"FRUA GEO file '{sourceFile}' truncated: expected at least {expectedBytes} bytes for {width}x{height} grid, got {data.Length}.");
        }

        List<FruaGeoCell> cells = new(width * height);
        int pos = cellOffset;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte b0 = data[pos];
                byte b1 = data[pos + 1];
                byte eventIndex = data[pos + 2];
                byte flags = data[pos + 3];
                pos += 4;

                byte north = (byte)(b0 & 0x0F);
                byte east = (byte)((b0 >> 4) & 0x0F);
                byte south = (byte)(b1 & 0x0F);
                byte west = (byte)((b1 >> 4) & 0x0F);

                byte zone = (byte)(flags & 0x0F);
                bool hasBackdrop = (flags & 0x10) != 0;
                bool darkness = (flags & 0x20) != 0;
                bool antimagic = (flags & 0x40) != 0;
                bool spinner = (flags & 0x80) != 0;

                cells.Add(new FruaGeoCell(
                    X: x,
                    Y: y,
                    NorthWall: north,
                    EastWall: east,
                    SouthWall: south,
                    WestWall: west,
                    EventIndex: eventIndex,
                    Zone: zone,
                    HasBackdrop: hasBackdrop,
                    Darkness: darkness,
                    Antimagic: antimagic,
                    Spinner: spinner,
                    OverlandTile: b0));
            }
        }

        return new FruaGeoLevel(
            LevelNumber: levelNumber,
            SourceFile: sourceFile,
            Name: name,
            Width: width,
            Height: height,
            IsOverland: isOverland,
            EntryX: entryX,
            EntryY: entryY,
            EntryFacing: entryFacing,
            Cells: cells);
    }

    /// <summary>Maps a 4-bit FRUA wall nibble to a Tales edge code: 0=open, 1=wall, 2=door, 3=secret, 4=locked door.</summary>
    public static int ClassifyWallNibble(byte nibble) => nibble switch
    {
        0 => 0,                  // open
        >= 1 and <= 7 => 1,      // solid wall slots 1..7
        >= 8 and <= 11 => 2,     // unlocked door
        12 or 13 => 4,           // locked door (emits DD + door declaration)
        _ => 3,                  // 14..15 = secret door (SS / S)
    };

    /// <summary>Serializes a <see cref="FruaGeoLevel"/> into FRUA binary format (used by tests and round-trip tools).</summary>
    public static byte[] Write(FruaGeoLevel level)
    {
        byte[] buffer = new byte[HeaderSize + level.Width * level.Height * 4];
        WriteFixedAscii(buffer.AsSpan(0, 16), level.Name);
        buffer[16] = (byte)level.Width;
        buffer[17] = (byte)level.Height;
        buffer[18] = (byte)(level.IsOverland ? 1 : 0);
        buffer[19] = (byte)level.EntryX;
        buffer[20] = (byte)level.EntryY;
        buffer[21] = level.EntryFacing switch
        {
            "north" => 0,
            "east" => 1,
            "south" => 2,
            _ => 3,
        };

        int pos = HeaderSize;
        foreach (FruaGeoCell cell in level.Cells)
        {
            buffer[pos] = level.IsOverland
                ? cell.OverlandTile
                : (byte)((cell.NorthWall & 0x0F) | ((cell.EastWall & 0x0F) << 4));
            buffer[pos + 1] = (byte)((cell.SouthWall & 0x0F) | ((cell.WestWall & 0x0F) << 4));
            buffer[pos + 2] = cell.EventIndex;
            byte flags = (byte)(cell.Zone & 0x0F);
            if (cell.HasBackdrop) flags |= 0x10;
            if (cell.Darkness) flags |= 0x20;
            if (cell.Antimagic) flags |= 0x40;
            if (cell.Spinner) flags |= 0x80;
            buffer[pos + 3] = flags;
            pos += 4;
        }

        return buffer;
    }

    internal static string ReadNullTerminatedAscii(ReadOnlySpan<byte> slice)
    {
        int end = slice.IndexOf((byte)0);
        ReadOnlySpan<byte> valid = end >= 0 ? slice[..end] : slice;
        return Encoding.ASCII.GetString(valid).Trim();
    }

    internal static void WriteFixedAscii(Span<byte> destination, string value)
    {
        destination.Clear();
        byte[] bytes = Encoding.ASCII.GetBytes(value);
        int count = Math.Min(bytes.Length, destination.Length);
        bytes.AsSpan(0, count).CopyTo(destination);
    }

    internal static int ExtractTrailingNumber(string fileName, int fallback = 1)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName);
        int i = stem.Length;
        while (i > 0 && char.IsDigit(stem[i - 1]))
        {
            i--;
        }

        return i < stem.Length && int.TryParse(stem[i..], out int n) ? n : fallback;
    }

    internal static ushort ReadUInt16(ReadOnlySpan<byte> span, int offset) =>
        offset + 2 <= span.Length ? BinaryPrimitives.ReadUInt16LittleEndian(span[offset..]) : (ushort)0;

    internal static short ReadInt16(ReadOnlySpan<byte> span, int offset) =>
        offset + 2 <= span.Length ? BinaryPrimitives.ReadInt16LittleEndian(span[offset..]) : (short)0;

    internal static int ReadInt32(ReadOnlySpan<byte> span, int offset) =>
        offset + 4 <= span.Length ? BinaryPrimitives.ReadInt32LittleEndian(span[offset..]) : 0;
}
