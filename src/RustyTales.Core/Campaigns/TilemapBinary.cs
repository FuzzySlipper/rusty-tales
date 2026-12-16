using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace RustyTales.Core.Campaigns;

/// <summary>
/// Compact file-backed tilemap layer codec supporting both binary/gzipped
/// <c>RTMAP01</c> (<c>.rtmap</c>) files and plain UTF-8 multi-layer text grids
/// (layers separated by a blank line or <c>---</c>).
/// </summary>
public static class TilemapBinary
{
    public const string MagicString = "RTMAP01\0";
    private static readonly byte[] MagicBytes = Encoding.ASCII.GetBytes(MagicString);
    private const ushort FlagGzip = 1;

    /// <summary>Encodes rectangular glyph layers into the compact <c>RTMAP01</c> binary format.</summary>
    public static byte[] Write(IReadOnlyList<IReadOnlyList<string>> layers, bool compress = true)
    {
        if (layers.Count == 0 || layers[0].Count == 0 || layers[0][0].Length == 0)
        {
            throw new ArgumentException("Tilemap layers must be non-empty.", nameof(layers));
        }

        int height = layers[0].Count;
        int width = layers[0][0].Length;
        StringBuilder sb = new(layers.Count * height * (width + 1));
        for (int li = 0; li < layers.Count; li++)
        {
            IReadOnlyList<string> layer = layers[li];
            if (layer.Count != height)
            {
                throw new ArgumentException($"Layer {li} has {layer.Count} rows, expected {height}.", nameof(layers));
            }

            for (int y = 0; y < height; y++)
            {
                string row = layer[y];
                if (row.Length != width)
                {
                    throw new ArgumentException($"Layer {li} row {y} has length {row.Length}, expected {width}.", nameof(layers));
                }

                if (li > 0 || y > 0)
                {
                    sb.Append('\n');
                }

                sb.Append(row);
            }
        }

        byte[] rawPayload = Encoding.UTF8.GetBytes(sb.ToString());
        byte[] payload;
        ushort flags;
        if (compress)
        {
            using MemoryStream compressed = new();
            using (GZipStream gz = new(compressed, CompressionLevel.Optimal, leaveOpen: true))
            {
                gz.Write(rawPayload, 0, rawPayload.Length);
            }

            payload = compressed.ToArray();
            flags = FlagGzip;
        }
        else
        {
            payload = rawPayload;
            flags = 0;
        }

        // 20-byte header: [0..8) magic, [8..12) width, [12..16) height, [16..18) layers, [18..20) flags.
        byte[] output = new byte[20 + payload.Length];
        MagicBytes.CopyTo(output, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(8, 4), (uint)width);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(12, 4), (uint)height);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(16, 2), (ushort)layers.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(18, 2), flags);
        payload.CopyTo(output, 20);
        return output;
    }

    /// <summary>Decodes either an <c>RTMAP01</c> binary file or a plain UTF-8 text layer grid.</summary>
    public static bool TryRead(
        byte[] bytes,
        out List<IReadOnlyList<string>> layers,
        out int width,
        out int height,
        out string? error)
    {
        layers = [];
        width = 0;
        height = 0;
        error = null;

        if (bytes.Length == 0)
        {
            error = "Tilemap file is empty.";
            return false;
        }

        if (bytes.Length >= 8 && bytes.AsSpan(0, 8).SequenceEqual(MagicBytes))
        {
            return TryReadBinary(bytes, out layers, out width, out height, out error);
        }

        return TryReadPlainText(bytes, out layers, out width, out height, out error);
    }

    private static bool TryReadBinary(
        byte[] bytes,
        out List<IReadOnlyList<string>> layers,
        out int width,
        out int height,
        out string? error)
    {
        layers = [];
        width = 0;
        height = 0;
        error = null;

        if (bytes.Length < 20)
        {
            error = "RTMAP01 header is truncated (expected at least 20 bytes).";
            return false;
        }

        uint w = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8, 4));
        uint h = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12, 4));
        ushort layerCount = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(16, 2));
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(18, 2));
        if (w == 0 || h == 0 || layerCount == 0)
        {
            error = $"RTMAP01 header has invalid dimensions ({w}x{h}, {layerCount} layers).";
            return false;
        }

        byte[] payloadBytes;
        try
        {
            if ((flags & FlagGzip) != 0)
            {
                using MemoryStream src = new(bytes, 20, bytes.Length - 20);
                using GZipStream gz = new(src, CompressionMode.Decompress);
                using MemoryStream dst = new();
                gz.CopyTo(dst);
                payloadBytes = dst.ToArray();
            }
            else
            {
                payloadBytes = bytes[20..];
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            error = $"RTMAP01 payload could not be decompressed: {ex.Message}";
            return false;
        }

        string text = Encoding.UTF8.GetString(payloadBytes);
        string[] lines = text.Split('\n');
        int expectedLines = checked((int)h * layerCount);
        if (lines.Length != expectedLines)
        {
            error = $"RTMAP01 payload has {lines.Length} rows, expected {expectedLines} ({layerCount} layers × {h} rows).";
            return false;
        }

        width = (int)w;
        height = (int)h;
        for (int li = 0; li < layerCount; li++)
        {
            string[] rows = new string[height];
            int offset = li * height;
            for (int y = 0; y < height; y++)
            {
                string row = lines[offset + y];
                if (row.EndsWith('\r'))
                {
                    row = row[..^1];
                }

                if (row.Length != width)
                {
                    error = $"RTMAP01 layer {li} row {y} has length {row.Length}, expected {width}.";
                    return false;
                }

                rows[y] = row;
            }

            layers.Add(rows);
        }

        return true;
    }

    private static bool TryReadPlainText(
        byte[] bytes,
        out List<IReadOnlyList<string>> layers,
        out int width,
        out int height,
        out string? error)
    {
        layers = [];
        width = 0;
        height = 0;
        error = null;

        string text = Encoding.UTF8.GetString(bytes);
        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text[1..];
        }

        string[] rawLines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        List<string> current = [];
        foreach (string line in rawLines)
        {
            if (line.Length == 0 || line == "---")
            {
                if (current.Count > 0)
                {
                    layers.Add(current);
                    current = [];
                }

                continue;
            }

            current.Add(line);
        }

        if (current.Count > 0)
        {
            layers.Add(current);
        }

        if (layers.Count == 0 || layers[0].Count == 0 || layers[0][0].Length == 0)
        {
            error = "Tilemap text file contains no non-empty rows.";
            return false;
        }

        height = layers[0].Count;
        width = layers[0][0].Length;
        for (int li = 0; li < layers.Count; li++)
        {
            if (layers[li].Count != height)
            {
                error = $"Tilemap layer {li} has {layers[li].Count} rows, expected {height}.";
                return false;
            }

            for (int y = 0; y < height; y++)
            {
                if (layers[li][y].Length != width)
                {
                    error = $"Tilemap layer {li} row {y} has length {layers[li][y].Length}, expected {width}.";
                    return false;
                }
            }
        }

        return true;
    }
}
