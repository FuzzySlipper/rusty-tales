using System.Text;

namespace RustyTales.Kernel.Modules;

/// <summary>
/// Reads a WebM file's EBML header to check it is the video container the
/// Engine video service plays (WebM, DocType <c>webm</c>). The Engine takes a
/// product's videos as trusted content and only warns about one that doesn't
/// sniff as video, so this check, run by module validation, is where a wrong
/// file is caught.
/// </summary>
public static class WebmVideo
{
    private static ReadOnlySpan<byte> EbmlMagic => [0x1A, 0x45, 0xDF, 0xA3];

    /// <summary>Returns null for an admissible WebM container, or what is wrong with it.</summary>
    public static string? Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 12 || !bytes[..4].SequenceEqual(EbmlMagic))
        {
            return "is not a WebM video file.";
        }

        int offset = 4;
        if (!TryReadVintValue(bytes, ref offset, out ulong headerSize) || headerSize == 0)
        {
            return "has a damaged EBML header.";
        }

        if (headerSize > (ulong)(bytes.Length - offset))
        {
            return "has a truncated EBML header.";
        }

        int headerEnd = offset + (int)headerSize;
        if (headerEnd >= bytes.Length)
        {
            return "has no video segment after its EBML header.";
        }

        string? docType = null;
        while (offset < headerEnd)
        {
            if (!TryReadElementId(bytes, ref offset, headerEnd, out uint elementId))
            {
                return "has a damaged EBML header element.";
            }

            if (!TryReadVintValue(bytes, ref offset, out ulong elementSize) || elementSize > (ulong)(headerEnd - offset))
            {
                return "has a truncated EBML header element.";
            }

            if (elementId == 0x4282)
            {
                ReadOnlySpan<byte> raw = bytes.Slice(offset, (int)elementSize);
                while (!raw.IsEmpty && raw[^1] == 0)
                {
                    raw = raw[..^1];
                }

                docType = Encoding.ASCII.GetString(raw);
            }

            offset += (int)elementSize;
        }

        if (docType is null)
        {
            return "is an EBML file without a WebM DocType header.";
        }

        if (!string.Equals(docType, "webm", StringComparison.Ordinal))
        {
            return string.Equals(docType, "matroska", StringComparison.Ordinal)
                ? "is a Matroska (.mkv) file, not a WebM video."
                : $"has EBML DocType '{docType}', not 'webm'.";
        }

        return null;
    }

    private static bool TryReadElementId(ReadOnlySpan<byte> bytes, ref int offset, int limit, out uint id)
    {
        id = 0;
        if (offset >= limit)
        {
            return false;
        }

        byte first = bytes[offset];
        if (first == 0)
        {
            return false;
        }

        int length = 1;
        byte mask = 0x80;
        while ((first & mask) == 0 && length < 4)
        {
            mask >>= 1;
            length++;
        }

        if ((first & mask) == 0 || offset + length > limit)
        {
            return false;
        }

        uint value = 0;
        for (int index = 0; index < length; index++)
        {
            value = (value << 8) | bytes[offset + index];
        }

        offset += length;
        id = value;
        return true;
    }

    private static bool TryReadVintValue(ReadOnlySpan<byte> bytes, ref int offset, out ulong value)
    {
        value = 0;
        if (offset >= bytes.Length)
        {
            return false;
        }

        byte first = bytes[offset];
        if (first == 0)
        {
            return false;
        }

        int length = 1;
        byte mask = 0x80;
        while ((first & mask) == 0 && length < 8)
        {
            mask >>= 1;
            length++;
        }

        if ((first & mask) == 0 || offset + length > bytes.Length)
        {
            return false;
        }

        ulong decoded = (ulong)(first & (mask - 1));
        for (int index = 1; index < length; index++)
        {
            decoded = (decoded << 8) | bytes[offset + index];
        }

        offset += length;
        value = decoded;
        return true;
    }
}
