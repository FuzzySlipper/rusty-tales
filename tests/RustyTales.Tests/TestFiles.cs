global using static RustyTales.Tests.TestFiles;

using System.IO.Compression;
using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Domains;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// The files and command runs most tests need: small PNGs, module directories, directory copies
/// and in-process <c>tales</c> calls. Every test can call these by name (a global using).
/// </summary>
internal static class TestFiles
{
    /// <summary>An RGBA PNG of one colour.</summary>
    /// <summary>A hundredth of a second of silence.</summary>
    public static byte[] QuietWav()
    {
        using MemoryStream ms = new();
        using BinaryWriter bw = new(ms);
        const int sampleCount = 256;
        const int dataBytes = sampleCount * 2;
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(22050);
        bw.Write(22050 * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(dataBytes);
        for (int i = 0; i < sampleCount; i++)
        {
            bw.Write((short)0);
        }

        return ms.ToArray();
    }

    public static byte[] SolidPng(int width, int height, byte r, byte g, byte b, byte a = 255) =>
        RgbaPng(width, height, (_, _) => (r, g, b, a));

    /// <summary>An 8-bit RGBA PNG whose pixels <paramref name="pixel"/> gives by column and row.</summary>
    public static byte[] RgbaPng(int width, int height, Func<int, int, (byte R, byte G, byte B, byte A)> pixel)
    {
        byte[] rows = new byte[height * (1 + (width * 4))];
        int at = 0;
        for (int y = 0; y < height; y++)
        {
            rows[at++] = 0;
            for (int x = 0; x < width; x++)
            {
                (rows[at], rows[at + 1], rows[at + 2], rows[at + 3]) = pixel(x, y);
                at += 4;
            }
        }

        return Png(width, height, colourType: 6, rows);
    }

    /// <summary>An 8-bit PNG from its filtered rows; colour type 2 is RGB and 6 is RGBA.</summary>
    public static byte[] Png(int width, int height, byte colourType, byte[] rows)
    {
        using MemoryStream compressed = new();
        using (ZLibStream zlib = new(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(rows);
        }

        using MemoryStream png = new();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        WriteChunk(png, "IHDR", [.. BigEndian((uint)width), .. BigEndian((uint)height), 8, colourType, 0, 0, 0]);
        WriteChunk(png, "IDAT", compressed.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    /// <summary>Runs one <c>tales</c> command in process from the scratch directory, with the built-in domains.</summary>
    public static (int Code, string Output) RunCli(TempModules scratch, params string[] args) =>
        RunCli(scratch, TalesDomains.Default, args);

    /// <summary>Runs one <c>tales</c> command in process from the scratch directory.</summary>
    public static (int Code, string Output) RunCli(TempModules scratch, DomainRegistry domains, params string[] args)
    {
        using StringWriter output = new();
        int code = TalesCli.Run(args, output, scratch.Root, domains);
        return (code, output.ToString());
    }

    /// <summary>Writes a module's manifest and files under the scratch directory; returns the module directory.</summary>
    public static string WriteModuleFiles(TempModules scratch, string directory, string manifest, params (string Path, string Content)[] files)
    {
        foreach ((string path, string content) in files)
        {
            scratch.Write(Path.Combine(directory, path), content);
        }

        return scratch.Manifest(directory, manifest);
    }

    /// <summary>Copies a directory and everything under it.</summary>
    public static void CopyDirectory(string from, string to)
    {
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    private static void WriteChunk(Stream png, string type, byte[] data)
    {
        byte[] body = [.. Encoding.ASCII.GetBytes(type), .. data];
        uint crc = 0xFFFF_FFFFu;
        foreach (byte value in body)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB8_8320u : crc >> 1;
            }
        }

        png.Write(BigEndian((uint)data.Length));
        png.Write(body);
        png.Write(BigEndian(crc ^ 0xFFFF_FFFFu));
    }

    private static byte[] BigEndian(uint value) =>
        [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];
}
