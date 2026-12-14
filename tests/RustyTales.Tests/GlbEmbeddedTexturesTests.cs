using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Modules;
using RustyTales.Presentation;

namespace RustyTales.Tests;

/// <summary>
/// Coverage for #11710:
/// - Decoding embedded glTF 2.0 <c>images</c>, <c>samplers</c>, <c>textures</c>,
///   <c>baseColorTexture</c>, <c>normalTexture</c>, <c>emissiveFactor</c>, and <c>metallicFactor</c>
///   in <see cref="GlbMesh"/> and <see cref="SocketAttachments.LoadGlbStaticMesh"/>.
/// - Clean reverse-order disposal of embedded <see cref="RenderResource"/> handles alongside material/mesh/appearance.
/// - Backwards compatibility with untextured <c>baseColorFactor</c>-only <c>.glb</c> meshes.
/// - Optional <c>prefab.materials</c> surface-override map validation.
/// </summary>
public sealed class GlbEmbeddedTexturesTests
{
    [Fact]
    public void GlbMeshAndLoadGlbStaticMesh_DecodeBindAndDisposeEmbeddedBaseColorAndNormalTextures()
    {
        byte[] albedoPng = File.ReadAllBytes(AssetTests.Image("rgba-32x96.png"));
        byte[] normalPng = File.ReadAllBytes(AssetTests.Image("rgba-32x96.png"));
        byte[] glb = BuildTestGlb(albedoPng, normalPng);

        GlbMesh? decoded = GlbMesh.Read(glb, out string? problem);
        Assert.Null(problem);
        Assert.NotNull(decoded);
        Assert.NotNull(decoded.Images);
        Assert.Equal(2, decoded.Images.Count);
        Assert.Equal(albedoPng.Length, decoded.Images[0].Bytes.Length);
        Assert.Equal(normalPng.Length, decoded.Images[1].Bytes.Length);
        Assert.NotNull(decoded.Textures);
        Assert.Equal(2, decoded.Textures.Count);
        Assert.Equal(TextureFilter.Nearest, decoded.Textures[0].Filter);
        Assert.Equal(TextureWrap.Clamp, decoded.Textures[0].Wrap);
        Assert.Equal(TextureFilter.Linear, decoded.Textures[1].Filter);
        Assert.Equal(TextureWrap.Repeat, decoded.Textures[1].Wrap);

        GlbPrimitive prim = Assert.Single(decoded.Primitives);
        Assert.Equal("etched_brass", prim.Material.Name);
        Assert.Equal(0, prim.Material.BaseColorTextureIndex);
        Assert.Equal(1, prim.Material.NormalTextureIndex);
        Assert.Equal(1.4f, prim.Material.NormalScale, 3);
        Assert.Equal(0.4f, prim.Material.Roughness, 3);
        Assert.Equal(0.7f, prim.Material.Metalness, 3);
        Assert.Equal(new Vector3(0.3f, 0.2f, 0.05f), prim.Material.Emissive);
        Assert.True(prim.Material.DoubleSided);

        // Verify computed UV tangents are unit-length when the GLB omits TANGENT.
        Assert.Null(prim.Tangents);
        Vector4[] computedTangents = GlbMesh.ComputeTangents(prim.Positions, prim.Normals, prim.Uvs, prim.Indices);
        Assert.Equal(prim.Positions.Length, computedTangents.Length);
        foreach (Vector4 tan in computedTangents)
        {
            float len = new Vector3(tan.X, tan.Y, tan.Z).Length();
            Assert.InRange(len, 0.99f, 1.01f);
            Assert.True(MathF.Abs(tan.W) == 1f);
        }

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            List<IDisposable> handles = [];
            try
            {
                Appearance? appearance = SocketAttachments.LoadGlbStaticMesh(engine, glb, new Color(1f, 1f, 1f, 1f), handles);
                Assert.NotNull(appearance);

                // Expect 2 RenderResources (albedo sRGB + normal linear), 1 Material, 1 MeshResource, 1 Appearance.
                Assert.Equal(2, handles.OfType<RenderResource>().Count());
                Assert.Single(handles.OfType<Material>());
                Assert.Single(handles.OfType<MeshResource>());
                Assert.Single(handles.OfType<Appearance>());

                // Verify disposal order safety: RenderResources appear before Material, MeshResource, Appearance.
                int lastTexIdx = handles.FindLastIndex(h => h is RenderResource);
                int matIdx = handles.FindIndex(h => h is Material);
                int meshIdx = handles.FindIndex(h => h is MeshResource);
                int appIdx = handles.FindIndex(h => h is Appearance);
                Assert.True(lastTexIdx < matIdx && matIdx < meshIdx && meshIdx < appIdx);
            }
            finally
            {
                for (int i = handles.Count - 1; i >= 0; i--)
                {
                    handles[i].Dispose();
                }
            }
        });
    }

    [Fact]
    public void LoadGlbStaticMesh_UntexturedBaseColorFactorGlb_ContinuesToLoadWithoutTextureHandles()
    {
        byte[] glb = BuildTestGlb(albedoPng: null, normalPng: null);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            List<IDisposable> handles = [];
            try
            {
                Appearance? appearance = SocketAttachments.LoadGlbStaticMesh(engine, glb, new Color(0.8f, 0.9f, 1f, 1f), handles);
                Assert.NotNull(appearance);
                Assert.Empty(handles.OfType<RenderResource>());
                Assert.Single(handles.OfType<Material>());
                Assert.Single(handles.OfType<MeshResource>());
                Assert.Single(handles.OfType<Appearance>());
            }
            finally
            {
                for (int i = handles.Count - 1; i >= 0; i--)
                {
                    handles[i].Dispose();
                }
            }
        });
    }

    [Fact]
    public void PrefabSchema_AcceptsOptionalMaterialsSurfaceOverrideMap()
    {
        using TempModules scratch = new();
        string artDir = scratch.Module("prefab-mat-art", "assets");
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(artDir, "brass_albedo.png"), overwrite: true);
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(artDir, "brass_normal.png"), overwrite: true);
        File.WriteAllBytes(Path.Combine(artDir, "valve.glb"), BuildTestGlb(albedoPng: null, normalPng: null));

        scratch.Write("prefab-mat-art/assets.json", """
            [
              { "type": "asset", "id": "brass_albedo", "media": "image", "file": "brass_albedo.png" },
              { "type": "asset", "id": "brass_normal", "media": "image", "file": "brass_normal.png" },
              {
                "type": "prefab",
                "id": "steam_valve",
                "name": "Steam Valve",
                "mesh": "valve.glb",
                "materials": {
                  "etched_brass": {
                    "texture": "brass_albedo",
                    "normal": "brass_normal",
                    "normal_scale": 1.2,
                    "color": "#d4b46a",
                    "roughness": 0.35,
                    "metalness": 0.85,
                    "glow": "#221100"
                  }
                }
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(artDir, [scratch.Root]);
        Assert.Empty(loaded.Diagnostics);
    }

    private static byte[] BuildTestGlb(byte[]? albedoPng, byte[]? normalPng)
    {
        // Quad geometry: 4 vertices, 2 triangles (6 uint16 indices).
        Vector3[] positions =
        [
            new(-0.5f, 0f, 0f),
            new(0.5f, 0f, 0f),
            new(0.5f, 1f, 0f),
            new(-0.5f, 1f, 0f),
        ];
        Vector3[] normals = [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ];
        Vector2[] uvs = [new(0f, 1f), new(1f, 1f), new(1f, 0f), new(0f, 0f)];
        ushort[] indices = [0, 1, 2, 0, 2, 3];

        using MemoryStream bin = new();
        List<object> bufferViews = [];

        int AppendView(byte[] data)
        {
            while (bin.Length % 4 != 0)
            {
                bin.WriteByte(0);
            }

            int offset = (int)bin.Length;
            bin.Write(data, 0, data.Length);
            int idx = bufferViews.Count;
            bufferViews.Add(new { buffer = 0, byteOffset = offset, byteLength = data.Length });
            return idx;
        }

        byte[] PackVec3(Vector3[] arr)
        {
            byte[] buf = new byte[arr.Length * 12];
            for (int i = 0; i < arr.Length; i++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(i * 12, 4), arr[i].X);
                BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(i * 12 + 4, 4), arr[i].Y);
                BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(i * 12 + 8, 4), arr[i].Z);
            }

            return buf;
        }

        byte[] PackVec2(Vector2[] arr)
        {
            byte[] buf = new byte[arr.Length * 8];
            for (int i = 0; i < arr.Length; i++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(i * 8, 4), arr[i].X);
                BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(i * 8 + 4, 4), arr[i].Y);
            }

            return buf;
        }

        byte[] PackU16(ushort[] arr)
        {
            byte[] buf = new byte[arr.Length * 2];
            for (int i = 0; i < arr.Length; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(i * 2, 2), arr[i]);
            }

            return buf;
        }

        int posBv = AppendView(PackVec3(positions));
        int normBv = AppendView(PackVec3(normals));
        int uvBv = AppendView(PackVec2(uvs));
        int idxBv = AppendView(PackU16(indices));

        List<object> images = [];
        List<object> samplers = [];
        List<object> textures = [];
        Dictionary<string, object> pbr = new()
        {
            ["baseColorFactor"] = new[] { 1.0, 1.0, 1.0, 1.0 },
            ["roughnessFactor"] = 0.4,
            ["metallicFactor"] = 0.7,
        };
        Dictionary<string, object> mat = new()
        {
            ["name"] = "etched_brass",
            ["pbrMetallicRoughness"] = pbr,
            ["emissiveFactor"] = new[] { 0.3, 0.2, 0.05 },
            ["doubleSided"] = true,
        };

        if (albedoPng is not null)
        {
            int imgBv = AppendView(albedoPng);
            int imgIdx = images.Count;
            images.Add(new { bufferView = imgBv, mimeType = "image/png", name = "albedo" });
            int sampIdx = samplers.Count;
            samplers.Add(new { magFilter = 9728, minFilter = 9728, wrapS = 33071, wrapT = 33071 });
            int texIdx = textures.Count;
            textures.Add(new { source = imgIdx, sampler = sampIdx });
            pbr["baseColorTexture"] = new { index = texIdx };
        }

        if (normalPng is not null)
        {
            int imgBv = AppendView(normalPng);
            int imgIdx = images.Count;
            images.Add(new { bufferView = imgBv, mimeType = "image/png", name = "normal" });
            int sampIdx = samplers.Count;
            samplers.Add(new { magFilter = 9729, minFilter = 9729, wrapS = 10497, wrapT = 10497 });
            int texIdx = textures.Count;
            textures.Add(new { source = imgIdx, sampler = sampIdx });
            mat["normalTexture"] = new { index = texIdx, scale = 1.4 };
        }

        while (bin.Length % 4 != 0)
        {
            bin.WriteByte(0);
        }

        byte[] binBytes = bin.ToArray();
        Dictionary<string, object> gltf = new()
        {
            ["asset"] = new { version = "2.0" },
            ["buffers"] = new[] { new { byteLength = binBytes.Length } },
            ["bufferViews"] = bufferViews,
            ["accessors"] = new object[]
            {
                new { bufferView = posBv, componentType = 5126, count = 4, type = "VEC3", min = new[] { -0.5, 0.0, 0.0 }, max = new[] { 0.5, 1.0, 0.0 } },
                new { bufferView = normBv, componentType = 5126, count = 4, type = "VEC3" },
                new { bufferView = uvBv, componentType = 5126, count = 4, type = "VEC2" },
                new { bufferView = idxBv, componentType = 5123, count = 6, type = "SCALAR" },
            },
            ["materials"] = new[] { mat },
            ["meshes"] = new[]
            {
                new
                {
                    primitives = new[]
                    {
                        new
                        {
                            attributes = new { POSITION = 0, NORMAL = 1, TEXCOORD_0 = 2 },
                            indices = 3,
                            material = 0,
                        },
                    },
                },
            },
        };
        if (images.Count > 0)
        {
            gltf["images"] = images;
            gltf["samplers"] = samplers;
            gltf["textures"] = textures;
        }

        byte[] rawJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(gltf));
        int paddedJsonLen = (rawJson.Length + 3) & ~3;
        byte[] jsonBytes = new byte[paddedJsonLen];
        Array.Copy(rawJson, jsonBytes, rawJson.Length);
        for (int i = rawJson.Length; i < paddedJsonLen; i++)
        {
            jsonBytes[i] = (byte)' ';
        }

        uint totalLen = (uint)(12 + 8 + jsonBytes.Length + 8 + binBytes.Length);
        byte[] result = new byte[totalLen];
        Encoding.ASCII.GetBytes("glTF").CopyTo(result, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8, 4), totalLen);

        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(12, 4), (uint)jsonBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(16, 4), 0x4E4F534Au); // JSON
        jsonBytes.CopyTo(result, 20);

        int binStart = 20 + jsonBytes.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(binStart, 4), (uint)binBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(binStart + 4, 4), 0x004E4942u); // BIN\0
        binBytes.CopyTo(result, binStart + 8);
        return result;
    }
}
