using System.Buffers.Binary;
using System.IO.Compression;

namespace RustyTales.Core.Authoring.Uaf;

/// <summary>
/// Pure-.NET image normalizer converting classic Dungeon Craft / FRUA art files
/// (<c>.png</c>, uncompressed <c>.bmp</c>, and 8-bit RLE <c>.pcx</c>) into the
/// 8-bit RGBA PNG format admitted by Rusty Engine, with zero native dependencies.
/// </summary>
public static class UafImageConverter
{
    private static readonly byte[] PngSignature = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    public static bool TryConvertToRgbaPng(string sourcePath, out byte[] pngBytes, out int width, out int height, out string? error)
    {
        pngBytes = [];
        width = 0;
        height = 0;
        error = null;

        try
        {
            byte[] data = File.ReadAllBytes(sourcePath);
            string ext = Path.GetExtension(sourcePath).ToLowerInvariant();
            if (ext == ".png" || (data.Length >= 8 && data.AsSpan(0, 8).SequenceEqual(PngSignature)))
            {
                return ConvertPng(data, out pngBytes, out width, out height, out error);
            }

            if (ext == ".bmp" || (data.Length >= 2 && data[0] == 'B' && data[1] == 'M'))
            {
                return ConvertBmp(data, out pngBytes, out width, out height, out error);
            }

            if (ext == ".pcx" || (data.Length >= 128 && data[0] == 0x0A && data[2] == 0x01))
            {
                return ConvertPcx(data, out pngBytes, out width, out height, out error);
            }

            error = $"Unsupported image format '{ext}' (supported: .png, .bmp, .pcx).";
            return false;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or IndexOutOfRangeException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool ConvertPng(byte[] data, out byte[] pngBytes, out int width, out int height, out string? error)
    {
        pngBytes = [];
        width = 0;
        height = 0;
        error = null;

        if (data.Length < 33 || !data.AsSpan(0, 8).SequenceEqual(PngSignature))
        {
            error = "Invalid PNG header.";
            return false;
        }

        byte bitDepth = 0;
        byte colorType = 0;
        byte interlace = 0;
        byte[]? palette = null;
        byte[]? trns = null;
        using MemoryStream idat = new();

        int pos = 8;
        while (pos + 12 <= data.Length)
        {
            int length = checked((int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4)));
            ReadOnlySpan<byte> type = data.AsSpan(pos + 4, 4);
            pos += 8;
            if (length < 0 || pos + length + 4 > data.Length)
            {
                error = "Truncated PNG chunk.";
                return false;
            }

            ReadOnlySpan<byte> chunk = data.AsSpan(pos, length);
            pos += length + 4;

            if (type.SequenceEqual("IHDR"u8) && length == 13)
            {
                width = checked((int)BinaryPrimitives.ReadUInt32BigEndian(chunk[0..4]));
                height = checked((int)BinaryPrimitives.ReadUInt32BigEndian(chunk[4..8]));
                bitDepth = chunk[8];
                colorType = chunk[9];
                interlace = chunk[12];
            }
            else if (type.SequenceEqual("PLTE"u8))
            {
                palette = chunk.ToArray();
            }
            else if (type.SequenceEqual("tRNS"u8))
            {
                trns = chunk.ToArray();
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                idat.Write(chunk);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                break;
            }
        }

        if (width <= 0 || height <= 0)
        {
            error = "PNG missing valid IHDR.";
            return false;
        }

        // Already valid 8-bit non-interlaced RGBA: preserve verbatim!
        if (bitDepth == 8 && colorType == 6 && interlace == 0)
        {
            pngBytes = data;
            return true;
        }

        if (bitDepth != 8 || interlace != 0 || colorType is not (2 or 3 or 0))
        {
            error = $"Unsupported PNG encoding (bitDepth={bitDepth}, colorType={colorType}, interlace={interlace}).";
            return false;
        }

        int bpp = colorType switch { 2 => 3, 3 => 1, 0 => 1, _ => 4 };
        int stride = width * bpp;
        byte[] raw = new byte[(stride + 1) * height];
        idat.Position = 0;
        using (ZLibStream zlib = new(idat, CompressionMode.Decompress))
        {
            zlib.ReadExactly(raw);
        }

        byte[] unfilt = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            byte filter = raw[y * (stride + 1)];
            int srcOff = y * (stride + 1) + 1;
            int dstOff = y * stride;
            for (int x = 0; x < stride; x++)
            {
                byte cur = raw[srcOff + x];
                byte a = x >= bpp ? unfilt[dstOff + x - bpp] : (byte)0;
                byte b = y > 0 ? unfilt[dstOff - stride + x] : (byte)0;
                byte c = x >= bpp && y > 0 ? unfilt[dstOff - stride + x - bpp] : (byte)0;
                unfilt[dstOff + x] = filter switch
                {
                    0 => cur,
                    1 => (byte)(cur + a),
                    2 => (byte)(cur + b),
                    3 => (byte)(cur + ((a + b) >> 1)),
                    4 => (byte)(cur + Paeth(a, b, c)),
                    _ => cur,
                };
            }
        }

        byte[] rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int dst = (y * width + x) * 4;
                if (colorType == 2)
                {
                    int src = (y * width + x) * 3;
                    rgba[dst] = unfilt[src];
                    rgba[dst + 1] = unfilt[src + 1];
                    rgba[dst + 2] = unfilt[src + 2];
                    rgba[dst + 3] = 255;
                }
                else if (colorType == 3 && palette is not null)
                {
                    int idx = unfilt[y * width + x];
                    int pOff = idx * 3;
                    rgba[dst] = pOff + 2 < palette.Length ? palette[pOff] : (byte)0;
                    rgba[dst + 1] = pOff + 2 < palette.Length ? palette[pOff + 1] : (byte)0;
                    rgba[dst + 2] = pOff + 2 < palette.Length ? palette[pOff + 2] : (byte)0;
                    rgba[dst + 3] = trns is not null && idx < trns.Length ? trns[idx] : (byte)255;
                }
                else
                {
                    byte g = unfilt[y * width + x];
                    rgba[dst] = g;
                    rgba[dst + 1] = g;
                    rgba[dst + 2] = g;
                    rgba[dst + 3] = 255;
                }
            }
        }

        pngBytes = StarterPng.Encode(width, height, rgba);
        return true;
    }

    private static bool ConvertBmp(byte[] data, out byte[] pngBytes, out int width, out int height, out string? error)
    {
        pngBytes = [];
        width = 0;
        height = 0;
        error = null;

        if (data.Length < 54 || data[0] != 'B' || data[1] != 'M')
        {
            error = "Invalid BMP header.";
            return false;
        }

        int pixelOffset = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(10, 4));
        int dibSize = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(14, 4));
        int rawW = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(18, 4));
        int rawH = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(22, 4));
        ushort bpp = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(28, 2));
        int compression = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(30, 4));

        if (compression != 0 || rawW <= 0 || rawH == 0 || bpp is not (8 or 24 or 32))
        {
            error = $"Unsupported BMP layout (bpp={bpp}, compression={compression}).";
            return false;
        }

        bool topDown = rawH < 0;
        width = rawW;
        height = Math.Abs(rawH);
        int rowStride = ((width * bpp + 31) / 32) * 4;
        if (pixelOffset + rowStride * height > data.Length)
        {
            error = "Truncated BMP pixel data.";
            return false;
        }

        int paletteOffset = 14 + dibSize;
        byte[] rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            int srcY = topDown ? y : height - 1 - y;
            int rowStart = pixelOffset + srcY * rowStride;
            for (int x = 0; x < width; x++)
            {
                int dst = (y * width + x) * 4;
                if (bpp == 8)
                {
                    int idx = data[rowStart + x];
                    int pOff = paletteOffset + idx * 4;
                    rgba[dst] = pOff + 2 < data.Length ? data[pOff + 2] : (byte)0;
                    rgba[dst + 1] = pOff + 2 < data.Length ? data[pOff + 1] : (byte)0;
                    rgba[dst + 2] = pOff + 2 < data.Length ? data[pOff] : (byte)0;
                    rgba[dst + 3] = 255;
                }
                else if (bpp == 24)
                {
                    int src = rowStart + x * 3;
                    rgba[dst] = data[src + 2];
                    rgba[dst + 1] = data[src + 1];
                    rgba[dst + 2] = data[src];
                    rgba[dst + 3] = 255;
                }
                else
                {
                    int src = rowStart + x * 4;
                    rgba[dst] = data[src + 2];
                    rgba[dst + 1] = data[src + 1];
                    rgba[dst + 2] = data[src];
                    rgba[dst + 3] = data[src + 3] == 0 ? (byte)255 : data[src + 3];
                }
            }
        }

        pngBytes = StarterPng.Encode(width, height, rgba);
        return true;
    }

    private static bool ConvertPcx(byte[] data, out byte[] pngBytes, out int width, out int height, out string? error)
    {
        pngBytes = [];
        width = 0;
        height = 0;
        error = null;

        if (data.Length < 128 + 769 || data[0] != 0x0A || data[2] != 0x01 || data[3] != 8 || data[65] != 1)
        {
            error = "Only 8-bit 256-color RLE PCX files are supported.";
            return false;
        }

        int xMin = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4, 2));
        int yMin = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(6, 2));
        int xMax = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(8, 2));
        int yMax = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(10, 2));
        int bytesPerLine = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(66, 2));

        width = xMax - xMin + 1;
        height = yMax - yMin + 1;
        if (width <= 0 || height <= 0 || bytesPerLine < width)
        {
            error = "Invalid PCX dimensions.";
            return false;
        }

        int paletteStart = data.Length - 769;
        if (data[paletteStart] != 0x0C)
        {
            error = "PCX missing 256-color VGA palette marker (0x0C).";
            return false;
        }

        ReadOnlySpan<byte> palette = data.AsSpan(paletteStart + 1, 768);
        byte[] indices = new byte[bytesPerLine * height];
        int src = 128;
        int dst = 0;
        while (dst < indices.Length && src < paletteStart)
        {
            byte value = data[src++];
            if ((value & 0xC0) == 0xC0)
            {
                int count = value & 0x3F;
                if (src >= paletteStart)
                {
                    break;
                }

                byte pixel = data[src++];
                for (int i = 0; i < count && dst < indices.Length; i++)
                {
                    indices[dst++] = pixel;
                }
            }
            else
            {
                indices[dst++] = value;
            }
        }

        byte[] rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int idx = indices[y * bytesPerLine + x];
                int outOff = (y * width + x) * 4;
                rgba[outOff] = palette[idx * 3];
                rgba[outOff + 1] = palette[idx * 3 + 1];
                rgba[outOff + 2] = palette[idx * 3 + 2];
                rgba[outOff + 3] = 255;
            }
        }

        pngBytes = StarterPng.Encode(width, height, rgba);
        return true;
    }

    private static byte Paeth(byte a, byte b, byte c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}
