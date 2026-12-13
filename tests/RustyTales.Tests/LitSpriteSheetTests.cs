using System.IO.Compression;
using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Presentation;

namespace RustyTales.Tests;

/// <summary>
/// Lit and normal-mapped figure sheets (<c>media: "sheet"</c>, #11682):
/// schema validation for <c>lit</c>, <c>normal</c>, <c>roughness</c>, and <c>normal_scale</c>,
/// dimension/format parity checks on the normal atlas, unlit backward compatibility,
/// mirrored tangent-space quad construction, and cylindrical/spherical billboard orientation.
/// </summary>
public sealed class LitSpriteSheetTests
{
    private static byte[] SolidRgbaPng(int width, int height, byte r, byte g, byte b)
    {
        using MemoryStream raw = new();
        for (int y = 0; y < height; y++)
        {
            raw.WriteByte(0);
            for (int x = 0; x < width; x++)
            {
                raw.Write([r, g, b, 255]);
            }
        }

        using MemoryStream compressed = new();
        using (ZLibStream zlib = new(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            raw.Position = 0;
            raw.CopyTo(zlib);
        }

        using MemoryStream png = new();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        WriteChunk(png, "IHDR", [
            (byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width,
            (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height,
            8, 6, 0, 0, 0,
        ]);
        WriteChunk(png, "IDAT", compressed.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        byte[] typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        output.Write([(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length]);
        output.Write(typeBytes);
        output.Write(data);
        uint crc = 0xFFFF_FFFFu;
        foreach (byte b in typeBytes.Concat(data))
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB8_8320u : crc >> 1;
            }
        }

        crc ^= 0xFFFF_FFFFu;
        output.Write([(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc]);
    }

    [Fact]
    public void LitNormalMappedSheet_ValidatesMatchingNormalAtlas_AndRejectsMismatchedDimensions()
    {
        using TempModules modules = new();
        string artDir = modules.Module("rifles-art", "assets");
        Directory.CreateDirectory(Path.Combine(artDir, "sprites"));
        File.WriteAllBytes(Path.Combine(artDir, "sprites", "guard.png"), SolidRgbaPng(64, 48, 120, 100, 90));
        File.WriteAllBytes(Path.Combine(artDir, "sprites", "guard_nrm.png"), SolidRgbaPng(64, 48, 128, 128, 255));
        File.WriteAllBytes(Path.Combine(artDir, "sprites", "wrong_size_nrm.png"), SolidRgbaPng(32, 32, 128, 128, 255));

        modules.Write("rifles-art/assets.json", """
            [
              {
                "type": "asset",
                "id": "guard_lit",
                "media": "sheet",
                "file": "sprites/guard.png",
                "normal": "sprites/guard_nrm.png",
                "lit": true,
                "roughness": 0.8,
                "normal_scale": 1.2,
                "frame_size": [32, 48],
                "faces": "right",
                "height": 0.9
              },
              {
                "type": "asset",
                "id": "guard_unlit",
                "media": "sheet",
                "file": "sprites/guard.png",
                "frame_size": [32, 48],
                "faces": "right",
                "height": 0.9
              }
            ]
            """);

        ModuleSet validSet = ModuleLoader.Load(artDir, [modules.Root]);
        Assert.True(validSet.IsValid, string.Join(Environment.NewLine, validSet.Diagnostics));
        Definition litDef = validSet.Rules!.Find(DefinitionTypes.Asset, "rifles-art:guard_lit", out _)!;
        Definition unlitDef = validSet.Rules!.Find(DefinitionTypes.Asset, "rifles-art:guard_unlit", out _)!;
        Assert.True(SpriteArt.RequestsLit(litDef));
        Assert.False(SpriteArt.RequestsLit(unlitDef));

        // Now test dimension mismatch + invalid roughness/normal_scale rejection.
        modules.Write("rifles-art/assets.json", """
            [
              {
                "type": "asset",
                "id": "guard_bad",
                "media": "sheet",
                "file": "sprites/guard.png",
                "normal": "sprites/wrong_size_nrm.png",
                "roughness": 1.5,
                "normal_scale": -0.5,
                "frame_size": [32, 48],
                "faces": "right",
                "height": 0.9
              }
            ]
            """);

        ModuleSet invalidSet = ModuleLoader.Load(artDir, [modules.Root]);
        Assert.False(invalidSet.IsValid);
        Assert.Contains(invalidSet.Diagnostics, d => d.Rule == "asset.normal" && d.Message.Contains("32 x 32", StringComparison.Ordinal));
        Assert.Contains(invalidSet.Diagnostics, d => d.JsonPath?.EndsWith(".roughness", StringComparison.Ordinal) == true);
        Assert.Contains(invalidSet.Diagnostics, d => d.JsonPath?.EndsWith(".normal_scale", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void BuildLitQuad_AndBillboardRotation_PreserveTangentBasisAcrossMirroringAndCameraBearing()
    {
        UvRect frame = new(0.25f, 0.0f, 0.5f, 1.0f);
        LitQuadGeometry normal = SpriteArt.BuildLitQuad(new Vector2(0.6f, 0.9f), new Vector2(0.5f, 0f), frame, mirrored: false);
        LitQuadGeometry mirrored = SpriteArt.BuildLitQuad(new Vector2(0.6f, 0.9f), new Vector2(0.5f, 0f), frame, mirrored: true);

        // Both quads stand on y = 0 .. 0.9 with positive front-facing +Z normal.
        Assert.Equal(0f, normal.Positions[0].Y, 4);
        Assert.Equal(0.9f, normal.Positions[2].Y, 4);
        Assert.All(normal.Normals, n => Assert.Equal(Vector3.UnitZ, n));
        Assert.All(mirrored.Normals, n => Assert.Equal(Vector3.UnitZ, n));

        // UVs swap horizontally when mirrored while tangent flips X and handedness W so bitangent stays (0, -1, 0).
        Assert.Equal(0.25f, normal.Uvs[0].X, 4);
        Assert.Equal(0.50f, normal.Uvs[1].X, 4);
        Assert.Equal(0.50f, mirrored.Uvs[0].X, 4);
        Assert.Equal(0.25f, mirrored.Uvs[1].X, 4);

        Vector4 tNormal = normal.Tangents[0];
        Vector4 tMirrored = mirrored.Tangents[0];
        Assert.Equal(new Vector4(1f, 0f, 0f, -1f), tNormal);
        Assert.Equal(new Vector4(-1f, 0f, 0f, 1f), tMirrored);

        Vector3 bNormal = Vector3.Cross(Vector3.UnitZ, new Vector3(tNormal.X, tNormal.Y, tNormal.Z)) * tNormal.W;
        Vector3 bMirrored = Vector3.Cross(Vector3.UnitZ, new Vector3(tMirrored.X, tMirrored.Y, tMirrored.Z)) * tMirrored.W;
        Assert.Equal(-Vector3.UnitY, bNormal);
        Assert.Equal(-Vector3.UnitY, bMirrored);

        // Cylindrical billboard rotation turns +Z toward camera in XZ plane (keeping +Y upright).
        Quaternion cylEast = SpriteArt.BillboardRotation(Vector3.Zero, 0.9f, new Vector3(5f, 2f, 0f), BillboardMode.Cylindrical);
        Vector3 facedEast = Vector3.Transform(Vector3.UnitZ, cylEast);
        Assert.InRange(facedEast.X, 0.999f, 1.001f);
        Assert.InRange(MathF.Abs(facedEast.Y), 0f, 0.001f);
        Assert.InRange(MathF.Abs(facedEast.Z), 0f, 0.001f);

        // Spherical billboard rotation pitches +Z directly toward an elevated camera.
        Quaternion sph = SpriteArt.BillboardRotation(Vector3.Zero, 1.0f, new Vector3(0f, 3.5f, 3f), BillboardMode.Spherical);
        Vector3 facedSph = Vector3.Normalize(Vector3.Transform(Vector3.UnitZ, sph));
        Vector3 expectedDir = Vector3.Normalize(new Vector3(0f, 3.5f - 0.5f, 3f));
        Assert.True(Vector3.Dot(facedSph, expectedDir) > 0.999f);
    }
}
