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

    [Fact]
    public void LitNormalMappedSheet_ValidatesMatchingNormalAtlas_AndRejectsMismatchedDimensions()
    {
        using TempModules modules = new();
        string artDir = modules.Module("rifles-art", "assets");
        Directory.CreateDirectory(Path.Combine(artDir, "sprites"));
        File.WriteAllBytes(Path.Combine(artDir, "sprites", "guard.png"), SolidPng(64, 48, 120, 100, 90));
        File.WriteAllBytes(Path.Combine(artDir, "sprites", "guard_nrm.png"), SolidPng(64, 48, 128, 128, 255));
        File.WriteAllBytes(Path.Combine(artDir, "sprites", "wrong_size_nrm.png"), SolidPng(32, 32, 128, 128, 255));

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
