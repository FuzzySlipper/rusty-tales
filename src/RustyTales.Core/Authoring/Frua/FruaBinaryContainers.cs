using System.Buffers.Binary;

namespace RustyTales.Core.Authoring.Frua;

/// <summary>One decompressed block extracted from a Gold Box <c>.DAX</c> archive or FRUA <c>.TLB</c> library.</summary>
public sealed record FruaBinaryBlock(int Id, byte[] Data);

/// <summary>One decoded 8-bit RGBA PNG extracted from a FRUA <c>.DAX</c> or <c>.TLB</c> file.</summary>
public sealed record FruaDecodedImage(int Id, string Kind, int Width, int Height, byte[] PngBytes);

/// <summary>
/// Pure-.NET reader for SSI Gold Box <c>.DAX</c> (signed-byte RLE compressed archives)
/// and FRUA <c>.TLB</c> graphic libraries, decoding EGA 16-color and VGA 256-color
/// sprites, portraits, wall textures, and bigpics directly into 8-bit RGBA PNGs.
/// </summary>
public static class FruaBinaryContainers
{
    private static readonly byte[] TlbMagic = "DATA"u8.ToArray();

    /// <summary>Standard DOS EGA 16-color RGB palette (color 0 treated as transparent on sprites when flagged).</summary>
    public static readonly (byte R, byte G, byte B)[] EgaPalette =
    [
        (0x00, 0x00, 0x00), // 0 Black
        (0x00, 0x00, 0xAA), // 1 Blue
        (0x00, 0xAA, 0x00), // 2 Green
        (0x00, 0xAA, 0xAA), // 3 Cyan
        (0xAA, 0x00, 0x00), // 4 Red
        (0xAA, 0x00, 0xAA), // 5 Magenta
        (0xAA, 0x55, 0x00), // 6 Brown
        (0xAA, 0xAA, 0xAA), // 7 Light Gray
        (0x55, 0x55, 0x55), // 8 Dark Gray
        (0x55, 0x55, 0xFF), // 9 Bright Blue
        (0x55, 0xFF, 0x55), // 10 Bright Green
        (0x55, 0xFF, 0xFF), // 11 Bright Cyan
        (0xFF, 0x55, 0x55), // 12 Bright Red
        (0xFF, 0x55, 0xFF), // 13 Bright Magenta
        (0xFF, 0xFF, 0x55), // 14 Yellow
        (0xFF, 0xFF, 0xFF), // 15 White
    ];

    /// <summary>
    /// Decompresses an SSI Gold Box <c>.DAX</c> signed-byte RLE stream:
    /// <list type="bullet">
    /// <item>Signed control byte <c>c &gt;= 0</c>: copy next <c>c + 1</c> literal bytes.</item>
    /// <item>Signed control byte <c>c &lt; 0</c>: repeat the single following byte <c>(-c) + 1</c> times.</item>
    /// </list>
    /// </summary>
    public static byte[] DecompressDaxRle(ReadOnlySpan<byte> compressed, int expectedLength)
    {
        List<byte> output = new(Math.Max(expectedLength, compressed.Length));
        int pos = 0;

        while (pos < compressed.Length && (expectedLength <= 0 || output.Count < expectedLength))
        {
            sbyte control = unchecked((sbyte)compressed[pos++]);
            if (control >= 0)
            {
                int run = control + 1;
                for (int i = 0; i < run && pos < compressed.Length; i++)
                {
                    output.Add(compressed[pos++]);
                }
            }
            else
            {
                int repeat = -control + 1;
                if (pos >= compressed.Length)
                {
                    break;
                }

                byte val = compressed[pos++];
                for (int i = 0; i < repeat; i++)
                {
                    output.Add(val);
                }
            }
        }

        return output.ToArray();
    }

    /// <summary>Compresses bytes using SSI Gold Box signed-byte RLE.</summary>
    public static byte[] CompressDaxRle(ReadOnlySpan<byte> raw)
    {
        using MemoryStream ms = new();
        int i = 0;
        while (i < raw.Length)
        {
            // Check for a repeat run of at least 3 identical bytes.
            int runLen = 1;
            while (i + runLen < raw.Length && runLen < 128 && raw[i + runLen] == raw[i])
            {
                runLen++;
            }

            if (runLen >= 3)
            {
                ms.WriteByte(unchecked((byte)(sbyte)(-(runLen - 1))));
                ms.WriteByte(raw[i]);
                i += runLen;
                continue;
            }

            // Emit literal run up to 128 bytes or until a repeat run of >= 3 starts.
            int litStart = i;
            int litLen = 0;
            while (i < raw.Length && litLen < 128)
            {
                if (i + 2 < raw.Length && raw[i] == raw[i + 1] && raw[i] == raw[i + 2])
                {
                    break;
                }

                i++;
                litLen++;
            }

            if (litLen == 0)
            {
                litLen = 1;
                i++;
            }

            ms.WriteByte((byte)(litLen - 1));
            ms.Write(raw.Slice(litStart, litLen));
        }

        return ms.ToArray();
    }

    /// <summary>
    /// Reads all blocks from an SSI Gold Box <c>.DAX</c> archive.
    /// Header format: <c>uint16 headerBytes</c>, followed by <c>headerBytes / 9</c> entries of
    /// <c>(byte id, int32 offset, uint16 rawSize, uint16 compressedSize)</c>.
    /// </summary>
    public static List<FruaBinaryBlock> ReadDax(ReadOnlySpan<byte> data)
    {
        List<FruaBinaryBlock> blocks = [];
        if (data.Length < 2)
        {
            return blocks;
        }

        ushort headerBytes = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(0, 2));
        if (headerBytes < 9 || 2 + headerBytes > data.Length)
        {
            return blocks;
        }

        int dataBase = 2 + headerBytes;
        int entryCount = headerBytes / 9;

        for (int i = 0; i < entryCount; i++)
        {
            int off = 2 + i * 9;
            byte id = data[off];
            int relOffset = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(off + 1, 4));
            ushort rawSize = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(off + 5, 2));
            ushort compSize = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(off + 7, 2));

            int absOffset = dataBase + relOffset;
            int readLen = compSize > 0 ? compSize : rawSize;
            if (relOffset < 0 || readLen <= 0 || absOffset + readLen > data.Length)
            {
                continue;
            }

            ReadOnlySpan<byte> slice = data.Slice(absOffset, readLen);
            byte[] payload = compSize > 0 && compSize != rawSize
                ? DecompressDaxRle(slice, rawSize)
                : slice.ToArray();
            blocks.Add(new FruaBinaryBlock(id, payload));
        }

        return blocks;
    }

    /// <summary>Writes blocks into a standard SSI Gold Box <c>.DAX</c> RLE archive.</summary>
    public static byte[] WriteDax(IReadOnlyList<FruaBinaryBlock> blocks)
    {
        int headerBytes = blocks.Count * 9;
        using MemoryStream body = new();
        byte[] header = new byte[2 + headerBytes];
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0, 2), (ushort)headerBytes);

        for (int i = 0; i < blocks.Count; i++)
        {
            FruaBinaryBlock block = blocks[i];
            byte[] compressed = CompressDaxRle(block.Data);
            bool useCompressed = compressed.Length < block.Data.Length;
            byte[] payload = useCompressed ? compressed : block.Data;

            int relOffset = (int)body.Position;
            body.Write(payload);

            int off = 2 + i * 9;
            header[off] = (byte)block.Id;
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(off + 1, 4), relOffset);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(off + 5, 2), (ushort)block.Data.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(off + 7, 2), (ushort)(useCompressed ? compressed.Length : 0));
        }

        byte[] result = new byte[header.Length + body.Length];
        header.CopyTo(result, 0);
        body.ToArray().CopyTo(result, header.Length);
        return result;
    }

    /// <summary>
    /// Reads all resource blocks from a FRUA <c>.TLB</c> (or <c>.GLB</c>) indexed library.
    /// Standard 16-byte header with entry count at offset 0 (uint16) and ASCII <c>"DATA"</c>
    /// signature at offset 12..15, followed by <c>count + 1</c> 4-byte little-endian offsets.
    /// </summary>
    public static List<FruaBinaryBlock> ReadTlb(ReadOnlySpan<byte> data)
    {
        List<FruaBinaryBlock> blocks = [];
        if (data.Length < 20 || !data.Slice(12, 4).SequenceEqual(TlbMagic))
        {
            return blocks;
        }

        int count = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(0, 2));
        if (count == 0)
        {
            count = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(7, 2));
        }

        int tableEnd = 16 + (count + 1) * 4;
        if (count <= 0 || tableEnd > data.Length)
        {
            return blocks;
        }

        for (int i = 0; i < count; i++)
        {
            int start = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(16 + i * 4, 4));
            int end = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(16 + (i + 1) * 4, 4));
            if (start < tableEnd || end <= start || end > data.Length)
            {
                continue;
            }

            blocks.Add(new FruaBinaryBlock(i + 1, data.Slice(start, end - start).ToArray()));
        }

        return blocks;
    }

    /// <summary>Writes resource blocks into a FRUA <c>.TLB</c> indexed library.</summary>
    public static byte[] WriteTlb(IReadOnlyList<FruaBinaryBlock> blocks)
    {
        int tableSize = 16 + (blocks.Count + 1) * 4;
        using MemoryStream body = new();
        int[] offsets = new int[blocks.Count + 1];

        for (int i = 0; i < blocks.Count; i++)
        {
            offsets[i] = tableSize + (int)body.Position;
            body.Write(blocks[i].Data);
        }

        offsets[blocks.Count] = tableSize + (int)body.Position;

        byte[] result = new byte[tableSize + body.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(0, 2), (ushort)blocks.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(7, 2), (ushort)blocks.Count);
        TlbMagic.CopyTo(result, 12);
        for (int i = 0; i < offsets.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(16 + i * 4, 4), offsets[i]);
        }

        body.ToArray().CopyTo(result, tableSize);
        return result;
    }

    /// <summary>
    /// Decodes a FRUA / Gold Box EGA (4-bit) or VGA (8-bit, optional 768-byte 6-bit DAC palette)
    /// image block into an 8-bit RGBA PNG.
    /// Block header (12 bytes):
    /// <list type="bullet">
    /// <item><c>0..1</c>: Width (uint16).</item>
    /// <item><c>2..3</c>: Height (uint16).</item>
    /// <item><c>4</c>: Format (<c>4</c> = 4-bit EGA nibble-packed, <c>8</c> = 8-bit VGA chunky).</item>
    /// <item><c>5</c>: Flags (bit 0 = index 0 transparent, bit 1 = 768-byte 6-bit VGA palette precedes pixels, bit 2 = RLE pixel data).</item>
    /// <item><c>6</c>: Asset kind hint (<c>0</c> = picture, <c>1</c> = icon/figure, <c>2</c> = wall).</item>
    /// <item><c>7..11</c>: Reserved.</item>
    /// </list>
    /// </summary>
    public static bool TryDecodeGraphicBlock(
        ReadOnlySpan<byte> block,
        int id,
        out FruaDecodedImage? image)
    {
        image = null;
        if (block.Length < 12)
        {
            return false;
        }

        int width = BinaryPrimitives.ReadUInt16LittleEndian(block.Slice(0, 2));
        int height = BinaryPrimitives.ReadUInt16LittleEndian(block.Slice(2, 2));
        byte bpp = block[4];
        byte flags = block[5];
        byte kindHint = block[6];

        if (width <= 0 || height <= 0 || width > 1024 || height > 1024 || (bpp != 4 && bpp != 8))
        {
            return false;
        }

        bool transparentZero = (flags & 0x01) != 0;
        bool hasVgaPalette = (flags & 0x02) != 0;
        bool isRle = (flags & 0x04) != 0;

        int pos = 12;
        (byte R, byte G, byte B)[] palette = EgaPalette;
        if (bpp == 8)
        {
            palette = new (byte, byte, byte)[256];
            if (hasVgaPalette && pos + 768 <= block.Length)
            {
                for (int c = 0; c < 256; c++)
                {
                    // Classic VGA DAC uses 6-bit components (0..63) scaled to 0..255; support 8-bit values gracefully too.
                    byte r = block[pos + c * 3];
                    byte g = block[pos + c * 3 + 1];
                    byte b = block[pos + c * 3 + 2];
                    if (r <= 63 && g <= 63 && b <= 63)
                    {
                        r = (byte)((r << 2) | (r >> 4));
                        g = (byte)((g << 2) | (g >> 4));
                        b = (byte)((b << 2) | (b >> 4));
                    }

                    palette[c] = (r, g, b);
                }

                pos += 768;
            }
            else
            {
                // Default VGA palette: EGA 16 colors + grayscale ramp.
                for (int c = 0; c < 16; c++)
                {
                    palette[c] = EgaPalette[c];
                }

                for (int c = 16; c < 256; c++)
                {
                    byte v = (byte)c;
                    palette[c] = (v, v, v);
                }
            }
        }

        int pixelCount = width * height;
        int expectedRawBytes = bpp == 4 ? (pixelCount + 1) / 2 : pixelCount;
        ReadOnlySpan<byte> payloadSlice = block[pos..];
        byte[] rawPixels = isRle ? DecompressDaxRle(payloadSlice, expectedRawBytes) : payloadSlice.ToArray();

        if (rawPixels.Length < expectedRawBytes)
        {
            return false;
        }

        byte[] rgba = new byte[pixelCount * 4];
        for (int p = 0; p < pixelCount; p++)
        {
            int colorIndex = bpp == 4
                ? ((p & 1) == 0 ? (rawPixels[p / 2] >> 4) & 0x0F : rawPixels[p / 2] & 0x0F)
                : rawPixels[p];

            (byte r, byte g, byte b) = colorIndex < palette.Length ? palette[colorIndex] : ((byte)0, (byte)0, (byte)0);
            byte a = transparentZero && colorIndex == 0 ? (byte)0 : (byte)255;
            int outIdx = p * 4;
            rgba[outIdx] = r;
            rgba[outIdx + 1] = g;
            rgba[outIdx + 2] = b;
            rgba[outIdx + 3] = a;
        }

        byte[] pngBytes = StarterPng.Encode(width, height, rgba);
        string kind = kindHint switch
        {
            1 => "figure",
            2 => "wall",
            _ => "picture",
        };

        image = new FruaDecodedImage(id, kind, width, height, pngBytes);
        return true;
    }

    /// <summary>Encodes a synthetic EGA 4-bit or VGA 8-bit graphic block for tests.</summary>
    public static byte[] EncodeGraphicBlock(
        int width,
        int height,
        byte bpp,
        byte[] indices,
        (byte R, byte G, byte B)[]? vgaPalette6Bit = null,
        bool transparentZero = false,
        bool useRle = false,
        byte kindHint = 0)
    {
        using MemoryStream ms = new();
        byte[] header = new byte[12];
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(2, 2), (ushort)height);
        header[4] = bpp;
        byte flags = 0;
        if (transparentZero) flags |= 0x01;
        if (vgaPalette6Bit is not null && bpp == 8) flags |= 0x02;
        if (useRle) flags |= 0x04;
        header[5] = flags;
        header[6] = kindHint;
        ms.Write(header);

        if (vgaPalette6Bit is not null && bpp == 8)
        {
            byte[] pal = new byte[768];
            for (int i = 0; i < Math.Min(256, vgaPalette6Bit.Length); i++)
            {
                pal[i * 3] = (byte)(vgaPalette6Bit[i].R >> 2);
                pal[i * 3 + 1] = (byte)(vgaPalette6Bit[i].G >> 2);
                pal[i * 3 + 2] = (byte)(vgaPalette6Bit[i].B >> 2);
            }

            ms.Write(pal);
        }

        byte[] packed;
        if (bpp == 4)
        {
            packed = new byte[(width * height + 1) / 2];
            for (int p = 0; p < width * height && p < indices.Length; p++)
            {
                if ((p & 1) == 0)
                {
                    packed[p / 2] |= (byte)((indices[p] & 0x0F) << 4);
                }
                else
                {
                    packed[p / 2] |= (byte)(indices[p] & 0x0F);
                }
            }
        }
        else
        {
            packed = indices;
        }

        ms.Write(useRle ? CompressDaxRle(packed) : packed);
        return ms.ToArray();
    }
}
