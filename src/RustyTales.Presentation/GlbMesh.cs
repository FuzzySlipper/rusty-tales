using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using Rusty.Engine;

namespace RustyTales.Presentation;

/// <summary>Embedded image bytes decoded from a glTF 2.0 <c>images[]</c> entry (via <c>bufferView</c> or <c>data:</c> URI).</summary>
public sealed record GlbImage(
    byte[] Bytes,
    string MimeType,
    string? Name);

/// <summary>Texture entry decoded from glTF 2.0 <c>textures[]</c> and optional <c>samplers[]</c>.</summary>
public sealed record GlbTexture(
    int ImageIndex,
    TextureFilter Filter,
    TextureWrap Wrap);

/// <summary>Material metadata read from a binary glTF (.glb) primitive.</summary>
public sealed record GlbMaterialInfo(
    string? Name,
    Vector4 BaseColor,
    float Roughness,
    float Metalness,
    Vector3 Emissive,
    string AlphaMode,
    float AlphaCutoff,
    bool DoubleSided = false,
    int? BaseColorTextureIndex = null,
    int? NormalTextureIndex = null,
    float NormalScale = 1f,
    int? EmissiveTextureIndex = null)
{
    public static GlbMaterialInfo Default { get; } = new(
        Name: null,
        BaseColor: Vector4.One,
        Roughness: 0.9f,
        Metalness: 0f,
        Emissive: Vector3.Zero,
        AlphaMode: "opaque",
        AlphaCutoff: 0.5f);
}

/// <summary>One triangle primitive decoded from a static binary glTF (.glb), with node hierarchy transforms already baked in.</summary>
public sealed record GlbPrimitive(
    Vector3[] Positions,
    Vector3[] Normals,
    Vector2[] Uvs,
    Vector4[] Colors,
    Vector4[]? Tangents,
    uint[] Indices,
    GlbMaterialInfo Material);

/// <summary>Static triangle geometry and embedded texture metadata decoded from a binary glTF 2.0 (.glb) file.</summary>
public sealed record GlbMesh(
    IReadOnlyList<GlbPrimitive> Primitives,
    IReadOnlyList<GlbImage>? Images = null,
    IReadOnlyList<GlbTexture>? Textures = null)
{
    private const int ComponentByte = 5120;
    private const int ComponentUnsignedByte = 5121;
    private const int ComponentShort = 5122;
    private const int ComponentUnsignedShort = 5123;
    private const int ComponentUnsignedInt = 5125;
    private const int ComponentFloat = 5126;

    /// <summary>Decodes static triangle geometry from binary glTF 2.0 <paramref name="bytes"/>.</summary>
    public static GlbMesh? Read(ReadOnlySpan<byte> bytes, out string? problem)
    {
        if (bytes.Length < 20 || !bytes[..4].SequenceEqual("glTF"u8))
        {
            problem = "is not a binary glTF (.glb) file (missing 'glTF' magic).";
            return null;
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]) != 2)
        {
            problem = "is not glTF 2.0.";
            return null;
        }

        uint totalLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..]);
        if (totalLength > (uint)bytes.Length)
        {
            problem = "is truncated (header length exceeds file size).";
            return null;
        }

        uint jsonLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]);
        if (!bytes[16..20].SequenceEqual("JSON"u8) || jsonLength > totalLength - 20)
        {
            problem = "is missing a valid JSON chunk.";
            return null;
        }

        ReadOnlySpan<byte> jsonSlice = bytes.Slice(20, (int)jsonLength);
        ReadOnlySpan<byte> binSlice = ReadOnlySpan<byte>.Empty;
        int binChunkStart = 20 + (int)jsonLength;
        if (binChunkStart + 8 <= (int)totalLength)
        {
            uint binLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes[binChunkStart..]);
            if (bytes.Slice(binChunkStart + 4, 4).SequenceEqual("BIN\0"u8) && binChunkStart + 8 + binLength <= totalLength)
            {
                binSlice = bytes.Slice(binChunkStart + 8, (int)binLength);
            }
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(jsonSlice.ToArray());
        }
        catch (JsonException ex)
        {
            problem = $"has invalid glTF JSON: {ex.Message}";
            return null;
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (!root.TryGetProperty("meshes", out JsonElement meshesEl) || meshesEl.ValueKind != JsonValueKind.Array || meshesEl.GetArrayLength() == 0)
            {
                problem = "contains no meshes.";
                return null;
            }

            List<byte[]> buffers = ReadBuffers(root, binSlice);
            List<BufferView> bufferViews = ReadBufferViews(root);
            List<Accessor> accessors = ReadAccessors(root);
            List<GlbImage> images = ReadImages(root, buffers, bufferViews);
            List<GlbTexture> textures = ReadTextures(root);
            List<GlbMaterialInfo> materials = ReadMaterials(root);

            List<GlbPrimitive> primitives = [];
            if (root.TryGetProperty("nodes", out JsonElement nodesEl) && nodesEl.ValueKind == JsonValueKind.Array && nodesEl.GetArrayLength() > 0)
            {
                int nodeCount = nodesEl.GetArrayLength();
                List<int> roots = CollectRootNodes(root, nodesEl, nodeCount);
                foreach (int rootIdx in roots)
                {
                    WalkNode(nodesEl, meshesEl, rootIdx, Matrix4x4.Identity, buffers, bufferViews, accessors, materials, primitives, 0);
                }
            }
            else
            {
                for (int i = 0; i < meshesEl.GetArrayLength(); i++)
                {
                    DecodeMesh(meshesEl[i], Matrix4x4.Identity, buffers, bufferViews, accessors, materials, primitives);
                }
            }

            if (primitives.Count == 0)
            {
                problem = "contains no triangle primitives.";
                return null;
            }

            problem = null;
            return new GlbMesh(primitives, images, textures);
        }
    }

    private static List<int> CollectRootNodes(JsonElement root, JsonElement nodesEl, int nodeCount)
    {
        if (root.TryGetProperty("scenes", out JsonElement scenesEl) && scenesEl.ValueKind == JsonValueKind.Array && scenesEl.GetArrayLength() > 0)
        {
            int sceneIdx = root.TryGetProperty("scene", out JsonElement sceneIdxEl) ? sceneIdxEl.GetInt32() : 0;
            if (sceneIdx >= 0 && sceneIdx < scenesEl.GetArrayLength()
                && scenesEl[sceneIdx].TryGetProperty("nodes", out JsonElement sceneNodes)
                && sceneNodes.ValueKind == JsonValueKind.Array)
            {
                List<int> list = [];
                foreach (JsonElement n in sceneNodes.EnumerateArray())
                {
                    int idx = n.GetInt32();
                    if (idx >= 0 && idx < nodeCount)
                    {
                        list.Add(idx);
                    }
                }

                if (list.Count > 0)
                {
                    return list;
                }
            }
        }

        bool[] hasParent = new bool[nodeCount];
        for (int i = 0; i < nodeCount; i++)
        {
            if (nodesEl[i].TryGetProperty("children", out JsonElement children) && children.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement c in children.EnumerateArray())
                {
                    int idx = c.GetInt32();
                    if (idx >= 0 && idx < nodeCount)
                    {
                        hasParent[idx] = true;
                    }
                }
            }
        }

        List<int> roots = [];
        for (int i = 0; i < nodeCount; i++)
        {
            if (!hasParent[i])
            {
                roots.Add(i);
            }
        }

        return roots;
    }

    private static void WalkNode(
        JsonElement nodesEl,
        JsonElement meshesEl,
        int nodeIdx,
        Matrix4x4 parentWorld,
        List<byte[]> buffers,
        List<BufferView> bufferViews,
        List<Accessor> accessors,
        List<GlbMaterialInfo> materials,
        List<GlbPrimitive> primitives,
        int depth)
    {
        if (depth > 64 || nodeIdx < 0 || nodeIdx >= nodesEl.GetArrayLength())
        {
            return;
        }

        JsonElement node = nodesEl[nodeIdx];
        Matrix4x4 local = NodeTransform(node);
        Matrix4x4 world = local * parentWorld;

        if (node.TryGetProperty("mesh", out JsonElement meshIdxEl) && meshIdxEl.ValueKind == JsonValueKind.Number)
        {
            int meshIdx = meshIdxEl.GetInt32();
            if (meshIdx >= 0 && meshIdx < meshesEl.GetArrayLength())
            {
                DecodeMesh(meshesEl[meshIdx], world, buffers, bufferViews, accessors, materials, primitives);
            }
        }

        if (node.TryGetProperty("children", out JsonElement children) && children.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement child in children.EnumerateArray())
            {
                WalkNode(nodesEl, meshesEl, child.GetInt32(), world, buffers, bufferViews, accessors, materials, primitives, depth + 1);
            }
        }
    }

    private static Matrix4x4 NodeTransform(JsonElement node)
    {
        if (node.TryGetProperty("matrix", out JsonElement m) && m.ValueKind == JsonValueKind.Array && m.GetArrayLength() == 16)
        {
            // glTF column-major [m0..m15] maps directly to System.Numerics row-vector Matrix4x4.
            return new Matrix4x4(
                m[0].GetSingle(), m[1].GetSingle(), m[2].GetSingle(), m[3].GetSingle(),
                m[4].GetSingle(), m[5].GetSingle(), m[6].GetSingle(), m[7].GetSingle(),
                m[8].GetSingle(), m[9].GetSingle(), m[10].GetSingle(), m[11].GetSingle(),
                m[12].GetSingle(), m[13].GetSingle(), m[14].GetSingle(), m[15].GetSingle());
        }

        Vector3 scale = node.TryGetProperty("scale", out JsonElement s)
            ? new Vector3(s[0].GetSingle(), s[1].GetSingle(), s[2].GetSingle())
            : Vector3.One;
        Quaternion rot = node.TryGetProperty("rotation", out JsonElement r)
            ? Quaternion.Normalize(new Quaternion(r[0].GetSingle(), r[1].GetSingle(), r[2].GetSingle(), r[3].GetSingle()))
            : Quaternion.Identity;
        Vector3 trans = node.TryGetProperty("translation", out JsonElement t)
            ? new Vector3(t[0].GetSingle(), t[1].GetSingle(), t[2].GetSingle())
            : Vector3.Zero;
        return Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rot) * Matrix4x4.CreateTranslation(trans);
    }

    private static void DecodeMesh(
        JsonElement meshEl,
        Matrix4x4 world,
        List<byte[]> buffers,
        List<BufferView> bufferViews,
        List<Accessor> accessors,
        List<GlbMaterialInfo> materials,
        List<GlbPrimitive> primitives)
    {
        if (!meshEl.TryGetProperty("primitives", out JsonElement primsEl) || primsEl.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        bool flipWinding = world.GetDeterminant() < 0f;
        Matrix4x4 normalMatrix = NormalMatrixOf(world);

        foreach (JsonElement prim in primsEl.EnumerateArray())
        {
            int mode = prim.TryGetProperty("mode", out JsonElement modeEl) ? modeEl.GetInt32() : 4;
            if (mode != 4)
            {
                continue; // TRIANGLES only.
            }

            if (!prim.TryGetProperty("attributes", out JsonElement attrs)
                || !attrs.TryGetProperty("POSITION", out JsonElement posAccEl))
            {
                continue;
            }

            Vector3[]? rawPositions = ReadVec3(posAccEl.GetInt32(), buffers, bufferViews, accessors);
            if (rawPositions is null || rawPositions.Length == 0)
            {
                continue;
            }

            int vertexCount = rawPositions.Length;
            Vector3[] positions = new Vector3[vertexCount];
            for (int i = 0; i < vertexCount; i++)
            {
                positions[i] = Vector3.Transform(rawPositions[i], world);
            }

            uint[] indices;
            if (prim.TryGetProperty("indices", out JsonElement idxAccEl))
            {
                uint[]? decoded = ReadIndices(idxAccEl.GetInt32(), buffers, bufferViews, accessors);
                if (decoded is null || decoded.Length < 3)
                {
                    continue;
                }

                indices = decoded;
            }
            else
            {
                indices = new uint[vertexCount];
                for (uint i = 0; i < (uint)vertexCount; i++)
                {
                    indices[i] = i;
                }
            }

            if (flipWinding)
            {
                for (int i = 0; i + 2 < indices.Length; i += 3)
                {
                    (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
                }
            }

            Vector3[] normals;
            if (attrs.TryGetProperty("NORMAL", out JsonElement normAccEl)
                && ReadVec3(normAccEl.GetInt32(), buffers, bufferViews, accessors) is { } rawNormals
                && rawNormals.Length == vertexCount)
            {
                normals = new Vector3[vertexCount];
                for (int i = 0; i < vertexCount; i++)
                {
                    Vector3 n = Vector3.TransformNormal(rawNormals[i], normalMatrix);
                    normals[i] = n.LengthSquared() > 1e-12f ? Vector3.Normalize(n) : Vector3.UnitY;
                }
            }
            else
            {
                normals = ComputeNormals(positions, indices);
            }

            Vector2[] uvs;
            if (attrs.TryGetProperty("TEXCOORD_0", out JsonElement uvAccEl)
                && ReadVec2(uvAccEl.GetInt32(), buffers, bufferViews, accessors) is { } rawUvs
                && rawUvs.Length == vertexCount)
            {
                uvs = rawUvs;
            }
            else
            {
                uvs = new Vector2[vertexCount];
            }

            Vector4[] colors;
            if (attrs.TryGetProperty("COLOR_0", out JsonElement colAccEl)
                && ReadColor(colAccEl.GetInt32(), buffers, bufferViews, accessors) is { } rawColors
                && rawColors.Length == vertexCount)
            {
                colors = rawColors;
            }
            else
            {
                colors = new Vector4[vertexCount];
                Array.Fill(colors, Vector4.One);
            }

            Vector4[]? tangents = null;
            if (attrs.TryGetProperty("TANGENT", out JsonElement tanAccEl)
                && ReadVec4(tanAccEl.GetInt32(), buffers, bufferViews, accessors) is { } rawTangents
                && rawTangents.Length == vertexCount)
            {
                tangents = new Vector4[vertexCount];
                float handednessSign = flipWinding ? -1f : 1f;
                for (int i = 0; i < vertexCount; i++)
                {
                    Vector3 t = Vector3.TransformNormal(new Vector3(rawTangents[i].X, rawTangents[i].Y, rawTangents[i].Z), normalMatrix);
                    Vector3 tn = t.LengthSquared() > 1e-12f ? Vector3.Normalize(t) : Vector3.UnitX;
                    tangents[i] = new Vector4(tn, rawTangents[i].W * handednessSign);
                }
            }

            GlbMaterialInfo material = GlbMaterialInfo.Default;
            if (prim.TryGetProperty("material", out JsonElement matIdxEl) && matIdxEl.ValueKind == JsonValueKind.Number)
            {
                int matIdx = matIdxEl.GetInt32();
                if (matIdx >= 0 && matIdx < materials.Count)
                {
                    material = materials[matIdx];
                }
            }

            primitives.Add(new GlbPrimitive(positions, normals, uvs, colors, tangents, indices, material));
        }
    }

    internal static Matrix4x4 NormalMatrixOf(Matrix4x4 world)
    {
        Matrix4x4 linear = world;
        linear.M41 = 0f;
        linear.M42 = 0f;
        linear.M43 = 0f;
        linear.M44 = 1f;
        return Matrix4x4.Invert(linear, out Matrix4x4 inv) ? Matrix4x4.Transpose(inv) : linear;
    }

    private static Vector3[] ComputeNormals(Vector3[] positions, uint[] indices)
    {
        Vector3[] normals = new Vector3[positions.Length];
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            uint i0 = indices[i];
            uint i1 = indices[i + 1];
            uint i2 = indices[i + 2];
            if (i0 >= (uint)positions.Length || i1 >= (uint)positions.Length || i2 >= (uint)positions.Length)
            {
                continue;
            }

            Vector3 e1 = positions[i1] - positions[i0];
            Vector3 e2 = positions[i2] - positions[i0];
            Vector3 face = Vector3.Cross(e1, e2);
            normals[i0] += face;
            normals[i1] += face;
            normals[i2] += face;
        }

        for (int i = 0; i < normals.Length; i++)
        {
            normals[i] = normals[i].LengthSquared() > 1e-12f ? Vector3.Normalize(normals[i]) : Vector3.UnitY;
        }

        return normals;
    }

    private static List<byte[]> ReadBuffers(JsonElement root, ReadOnlySpan<byte> binSlice)
    {
        List<byte[]> result = [];
        if (!root.TryGetProperty("buffers", out JsonElement buffersEl) || buffersEl.ValueKind != JsonValueKind.Array)
        {
            if (!binSlice.IsEmpty)
            {
                result.Add(binSlice.ToArray());
            }

            return result;
        }

        int index = 0;
        foreach (JsonElement buf in buffersEl.EnumerateArray())
        {
            if (buf.TryGetProperty("uri", out JsonElement uriEl) && uriEl.ValueKind == JsonValueKind.String)
            {
                string uri = uriEl.GetString()!;
                int comma = uri.IndexOf(",", StringComparison.Ordinal);
                if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma > 0)
                {
                    result.Add(Convert.FromBase64String(uri[(comma + 1)..]));
                }
                else
                {
                    result.Add([]);
                }
            }
            else if (index == 0 && !binSlice.IsEmpty)
            {
                result.Add(binSlice.ToArray());
            }
            else
            {
                result.Add([]);
            }

            index++;
        }

        return result;
    }

    private static List<BufferView> ReadBufferViews(JsonElement root)
    {
        List<BufferView> views = [];
        if (!root.TryGetProperty("bufferViews", out JsonElement viewsEl) || viewsEl.ValueKind != JsonValueKind.Array)
        {
            return views;
        }

        foreach (JsonElement view in viewsEl.EnumerateArray())
        {
            views.Add(new BufferView(
                view.GetProperty("buffer").GetInt32(),
                view.TryGetProperty("byteOffset", out JsonElement off) ? off.GetInt32() : 0,
                view.GetProperty("byteLength").GetInt32(),
                view.TryGetProperty("byteStride", out JsonElement stride) ? stride.GetInt32() : 0));
        }

        return views;
    }

    private static List<Accessor> ReadAccessors(JsonElement root)
    {
        List<Accessor> list = [];
        if (!root.TryGetProperty("accessors", out JsonElement accEl) || accEl.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (JsonElement acc in accEl.EnumerateArray())
        {
            list.Add(new Accessor(
                acc.TryGetProperty("bufferView", out JsonElement bv) ? bv.GetInt32() : -1,
                acc.TryGetProperty("byteOffset", out JsonElement off) ? off.GetInt32() : 0,
                acc.GetProperty("componentType").GetInt32(),
                acc.GetProperty("count").GetInt32(),
                acc.GetProperty("type").GetString()!,
                acc.TryGetProperty("normalized", out JsonElement norm) && norm.GetBoolean()));
        }

        return list;
    }

    /// <summary>
    /// Computes glTF-convention vertex tangents (<c>xyz</c> along +U, <c>w</c> bitangent handedness)
    /// from positions, normals, UVs and triangle indices when a normal-mapped mesh omits <c>TANGENT</c>.
    /// </summary>
    public static Vector4[] ComputeTangents(Vector3[] positions, Vector3[] normals, Vector2[] uvs, uint[] indices)
    {
        int count = positions.Length;
        Vector3[] tan1 = new Vector3[count];
        Vector3[] tan2 = new Vector3[count];

        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            uint i0 = indices[i];
            uint i1 = indices[i + 1];
            uint i2 = indices[i + 2];
            if (i0 >= (uint)count || i1 >= (uint)count || i2 >= (uint)count)
            {
                continue;
            }

            Vector3 p0 = positions[i0];
            Vector3 p1 = positions[i1];
            Vector3 p2 = positions[i2];
            Vector2 w0 = i0 < (uint)uvs.Length ? uvs[i0] : Vector2.Zero;
            Vector2 w1 = i1 < (uint)uvs.Length ? uvs[i1] : Vector2.Zero;
            Vector2 w2 = i2 < (uint)uvs.Length ? uvs[i2] : Vector2.Zero;

            Vector3 e1 = p1 - p0;
            Vector3 e2 = p2 - p0;
            float du1 = w1.X - w0.X;
            float dv1 = w1.Y - w0.Y;
            float du2 = w2.X - w0.X;
            float dv2 = w2.Y - w0.Y;
            float det = (du1 * dv2) - (du2 * dv1);
            if (MathF.Abs(det) < 1e-8f)
            {
                continue;
            }

            float invDet = 1f / det;
            Vector3 sdir = ((e1 * dv2) - (e2 * dv1)) * invDet;
            Vector3 tdir = ((e2 * du1) - (e1 * du2)) * invDet;

            tan1[i0] += sdir;
            tan1[i1] += sdir;
            tan1[i2] += sdir;
            tan2[i0] += tdir;
            tan2[i1] += tdir;
            tan2[i2] += tdir;
        }

        Vector4[] tangents = new Vector4[count];
        for (int i = 0; i < count; i++)
        {
            Vector3 n = i < normals.Length && normals[i].LengthSquared() > 1e-12f
                ? Vector3.Normalize(normals[i])
                : Vector3.UnitY;
            Vector3 t = tan1[i] - (n * Vector3.Dot(n, tan1[i]));
            if (t.LengthSquared() > 1e-10f)
            {
                t = Vector3.Normalize(t);
                float w = Vector3.Dot(Vector3.Cross(n, t), tan2[i]) < 0f ? -1f : 1f;
                tangents[i] = new Vector4(t, w);
            }
            else
            {
                Vector3 fallbackAxis = MathF.Abs(n.Y) < 0.99f ? Vector3.UnitY : Vector3.UnitX;
                Vector3 fallbackT = Vector3.Normalize(Vector3.Cross(fallbackAxis, n));
                tangents[i] = new Vector4(fallbackT, 1f);
            }
        }

        return tangents;
    }

    private static List<GlbImage> ReadImages(JsonElement root, List<byte[]> buffers, List<BufferView> bufferViews)
    {
        List<GlbImage> list = [];
        if (!root.TryGetProperty("images", out JsonElement imagesEl) || imagesEl.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (JsonElement img in imagesEl.EnumerateArray())
        {
            string? name = img.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String
                ? nameEl.GetString()
                : null;
            string mimeType = img.TryGetProperty("mimeType", out JsonElement mimeEl) && mimeEl.ValueKind == JsonValueKind.String
                ? mimeEl.GetString()!
                : "image/png";
            byte[] bytes = [];

            if (img.TryGetProperty("bufferView", out JsonElement bvEl) && bvEl.ValueKind == JsonValueKind.Number)
            {
                int bvIdx = bvEl.GetInt32();
                if (bvIdx >= 0 && bvIdx < bufferViews.Count)
                {
                    BufferView bv = bufferViews[bvIdx];
                    if (bv.Buffer >= 0 && bv.Buffer < buffers.Count)
                    {
                        byte[] buf = buffers[bv.Buffer];
                        if (bv.ByteOffset >= 0 && bv.ByteLength > 0 && bv.ByteOffset + bv.ByteLength <= buf.Length)
                        {
                            bytes = buf.AsSpan(bv.ByteOffset, bv.ByteLength).ToArray();
                        }
                    }
                }
            }
            else if (img.TryGetProperty("uri", out JsonElement uriEl) && uriEl.ValueKind == JsonValueKind.String)
            {
                string uri = uriEl.GetString()!;
                int comma = uri.IndexOf(",", StringComparison.Ordinal);
                if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma > 0)
                {
                    string header = uri[5..comma];
                    int semi = header.IndexOf(';', StringComparison.Ordinal);
                    if (semi > 0)
                    {
                        mimeType = header[..semi];
                    }

                    try
                    {
                        bytes = Convert.FromBase64String(uri[(comma + 1)..]);
                    }
                    catch (FormatException)
                    {
                        bytes = [];
                    }
                }
            }

            list.Add(new GlbImage(bytes, mimeType, name));
        }

        return list;
    }

    private static List<GlbTexture> ReadTextures(JsonElement root)
    {
        List<(TextureFilter Filter, TextureWrap Wrap)> samplers = [];
        if (root.TryGetProperty("samplers", out JsonElement samplersEl) && samplersEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement s in samplersEl.EnumerateArray())
            {
                int mag = s.TryGetProperty("magFilter", out JsonElement magEl) && magEl.ValueKind == JsonValueKind.Number ? magEl.GetInt32() : 9729;
                int min = s.TryGetProperty("minFilter", out JsonElement minEl) && minEl.ValueKind == JsonValueKind.Number ? minEl.GetInt32() : 9729;
                TextureFilter filter = mag == 9728 || min is 9728 or 9984 or 9986 ? TextureFilter.Nearest : TextureFilter.Linear;
                int wrapS = s.TryGetProperty("wrapS", out JsonElement wsEl) && wsEl.ValueKind == JsonValueKind.Number ? wsEl.GetInt32() : 10497;
                TextureWrap wrap = wrapS == 33071 ? TextureWrap.Clamp : TextureWrap.Repeat;
                samplers.Add((filter, wrap));
            }
        }

        List<GlbTexture> textures = [];
        if (!root.TryGetProperty("textures", out JsonElement texturesEl) || texturesEl.ValueKind != JsonValueKind.Array)
        {
            return textures;
        }

        foreach (JsonElement tex in texturesEl.EnumerateArray())
        {
            int source = tex.TryGetProperty("source", out JsonElement srcEl) && srcEl.ValueKind == JsonValueKind.Number ? srcEl.GetInt32() : -1;
            int samplerIdx = tex.TryGetProperty("sampler", out JsonElement sampEl) && sampEl.ValueKind == JsonValueKind.Number ? sampEl.GetInt32() : -1;
            (TextureFilter filter, TextureWrap wrap) = samplerIdx >= 0 && samplerIdx < samplers.Count
                ? samplers[samplerIdx]
                : (TextureFilter.Linear, TextureWrap.Repeat);
            textures.Add(new GlbTexture(source, filter, wrap));
        }

        return textures;
    }

    private static List<GlbMaterialInfo> ReadMaterials(JsonElement root)
    {
        List<GlbMaterialInfo> list = [];
        if (!root.TryGetProperty("materials", out JsonElement matsEl) || matsEl.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (JsonElement mat in matsEl.EnumerateArray())
        {
            string? name = mat.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String
                ? nameEl.GetString()
                : null;
            Vector4 baseColor = Vector4.One;
            float roughness = 0.9f;
            float metalness = 0f;
            int? baseColorTex = null;
            if (mat.TryGetProperty("pbrMetallicRoughness", out JsonElement pbr))
            {
                if (pbr.TryGetProperty("baseColorFactor", out JsonElement bc) && bc.GetArrayLength() == 4)
                {
                    baseColor = new Vector4(bc[0].GetSingle(), bc[1].GetSingle(), bc[2].GetSingle(), bc[3].GetSingle());
                }

                if (pbr.TryGetProperty("baseColorTexture", out JsonElement bcTex)
                    && bcTex.TryGetProperty("index", out JsonElement bcTexIdx)
                    && bcTexIdx.ValueKind == JsonValueKind.Number)
                {
                    baseColorTex = bcTexIdx.GetInt32();
                }

                if (pbr.TryGetProperty("roughnessFactor", out JsonElement rf))
                {
                    roughness = rf.GetSingle();
                }

                if (pbr.TryGetProperty("metallicFactor", out JsonElement mf))
                {
                    metalness = mf.GetSingle();
                }
            }

            int? normalTex = null;
            float normalScale = 1f;
            if (mat.TryGetProperty("normalTexture", out JsonElement normTexEl))
            {
                if (normTexEl.TryGetProperty("index", out JsonElement normIdx) && normIdx.ValueKind == JsonValueKind.Number)
                {
                    normalTex = normIdx.GetInt32();
                }

                if (normTexEl.TryGetProperty("scale", out JsonElement normScaleEl) && normScaleEl.ValueKind == JsonValueKind.Number)
                {
                    normalScale = Math.Max(0f, normScaleEl.GetSingle());
                }
            }

            Vector3 emissive = Vector3.Zero;
            if (mat.TryGetProperty("emissiveFactor", out JsonElement ef) && ef.GetArrayLength() == 3)
            {
                emissive = new Vector3(ef[0].GetSingle(), ef[1].GetSingle(), ef[2].GetSingle());
            }

            int? emissiveTex = null;
            if (mat.TryGetProperty("emissiveTexture", out JsonElement emTexEl)
                && emTexEl.TryGetProperty("index", out JsonElement emIdx)
                && emIdx.ValueKind == JsonValueKind.Number)
            {
                emissiveTex = emIdx.GetInt32();
            }

            string alphaMode = mat.TryGetProperty("alphaMode", out JsonElement am) && am.ValueKind == JsonValueKind.String
                ? am.GetString()!.ToLowerInvariant()
                : "opaque";
            float alphaCutoff = mat.TryGetProperty("alphaCutoff", out JsonElement ac) ? ac.GetSingle() : 0.5f;
            bool doubleSided = mat.TryGetProperty("doubleSided", out JsonElement ds) && ds.ValueKind == JsonValueKind.True;
            list.Add(new GlbMaterialInfo(
                name,
                baseColor,
                roughness,
                metalness,
                emissive,
                alphaMode,
                alphaCutoff,
                doubleSided,
                baseColorTex,
                normalTex,
                normalScale,
                emissiveTex));
        }

        return list;
    }

    private static bool ResolveSlice(
        int accessorIdx,
        List<byte[]> buffers,
        List<BufferView> bufferViews,
        List<Accessor> accessors,
        int elementBytes,
        out Accessor acc,
        out byte[] buffer,
        out int startOffset,
        out int stride)
    {
        acc = default;
        buffer = [];
        startOffset = 0;
        stride = 0;
        if (accessorIdx < 0 || accessorIdx >= accessors.Count)
        {
            return false;
        }

        acc = accessors[accessorIdx];
        if (acc.BufferView < 0 || acc.BufferView >= bufferViews.Count)
        {
            return false;
        }

        BufferView view = bufferViews[acc.BufferView];
        if (view.Buffer < 0 || view.Buffer >= buffers.Count)
        {
            return false;
        }

        buffer = buffers[view.Buffer];
        startOffset = view.ByteOffset + acc.ByteOffset;
        stride = view.ByteStride > 0 ? view.ByteStride : elementBytes;
        if (acc.Count < 0 || startOffset < 0)
        {
            return false;
        }

        if (acc.Count == 0)
        {
            return true;
        }

        long endOffset = startOffset + (long)(acc.Count - 1) * stride + elementBytes;
        return endOffset <= buffer.Length;
    }

    private static Vector3[]? ReadVec3(int accessorIdx, List<byte[]> buffers, List<BufferView> views, List<Accessor> accessors)
    {
        if (accessorIdx < 0 || accessorIdx >= accessors.Count || accessors[accessorIdx].Type != "VEC3")
        {
            return null;
        }

        int compBytes = ComponentSize(accessors[accessorIdx].ComponentType);
        if (compBytes == 0 || !ResolveSlice(accessorIdx, buffers, views, accessors, compBytes * 3, out Accessor acc, out byte[] buf, out int off, out int stride))
        {
            return null;
        }

        Vector3[] result = new Vector3[acc.Count];
        for (int i = 0; i < acc.Count; i++)
        {
            int o = off + i * stride;
            result[i] = new Vector3(
                ReadComponent(buf, o, acc.ComponentType, acc.Normalized),
                ReadComponent(buf, o + compBytes, acc.ComponentType, acc.Normalized),
                ReadComponent(buf, o + compBytes * 2, acc.ComponentType, acc.Normalized));
        }

        return result;
    }

    private static Vector2[]? ReadVec2(int accessorIdx, List<byte[]> buffers, List<BufferView> views, List<Accessor> accessors)
    {
        if (accessorIdx < 0 || accessorIdx >= accessors.Count || accessors[accessorIdx].Type != "VEC2")
        {
            return null;
        }

        int compBytes = ComponentSize(accessors[accessorIdx].ComponentType);
        if (compBytes == 0 || !ResolveSlice(accessorIdx, buffers, views, accessors, compBytes * 2, out Accessor acc, out byte[] buf, out int off, out int stride))
        {
            return null;
        }

        Vector2[] result = new Vector2[acc.Count];
        for (int i = 0; i < acc.Count; i++)
        {
            int o = off + i * stride;
            result[i] = new Vector2(
                ReadComponent(buf, o, acc.ComponentType, acc.Normalized),
                ReadComponent(buf, o + compBytes, acc.ComponentType, acc.Normalized));
        }

        return result;
    }

    private static Vector4[]? ReadVec4(int accessorIdx, List<byte[]> buffers, List<BufferView> views, List<Accessor> accessors)
    {
        if (accessorIdx < 0 || accessorIdx >= accessors.Count || accessors[accessorIdx].Type != "VEC4")
        {
            return null;
        }

        int compBytes = ComponentSize(accessors[accessorIdx].ComponentType);
        if (compBytes == 0 || !ResolveSlice(accessorIdx, buffers, views, accessors, compBytes * 4, out Accessor acc, out byte[] buf, out int off, out int stride))
        {
            return null;
        }

        Vector4[] result = new Vector4[acc.Count];
        for (int i = 0; i < acc.Count; i++)
        {
            int o = off + i * stride;
            result[i] = new Vector4(
                ReadComponent(buf, o, acc.ComponentType, acc.Normalized),
                ReadComponent(buf, o + compBytes, acc.ComponentType, acc.Normalized),
                ReadComponent(buf, o + compBytes * 2, acc.ComponentType, acc.Normalized),
                ReadComponent(buf, o + compBytes * 3, acc.ComponentType, acc.Normalized));
        }

        return result;
    }

    private static Vector4[]? ReadColor(int accessorIdx, List<byte[]> buffers, List<BufferView> views, List<Accessor> accessors)
    {
        if (accessorIdx < 0 || accessorIdx >= accessors.Count)
        {
            return null;
        }

        Accessor raw = accessors[accessorIdx];
        int comps = raw.Type == "VEC4" ? 4 : raw.Type == "VEC3" ? 3 : 0;
        int compBytes = ComponentSize(raw.ComponentType);
        if (comps == 0 || compBytes == 0 || !ResolveSlice(accessorIdx, buffers, views, accessors, compBytes * comps, out Accessor acc, out byte[] buf, out int off, out int stride))
        {
            return null;
        }

        bool norm = acc.Normalized || acc.ComponentType is ComponentUnsignedByte or ComponentUnsignedShort;
        Vector4[] result = new Vector4[acc.Count];
        for (int i = 0; i < acc.Count; i++)
        {
            int o = off + i * stride;
            float r = ReadComponent(buf, o, acc.ComponentType, norm);
            float g = ReadComponent(buf, o + compBytes, acc.ComponentType, norm);
            float b = ReadComponent(buf, o + compBytes * 2, acc.ComponentType, norm);
            float a = comps == 4 ? ReadComponent(buf, o + compBytes * 3, acc.ComponentType, norm) : 1f;
            result[i] = new Vector4(r, g, b, a);
        }

        return result;
    }

    private static uint[]? ReadIndices(int accessorIdx, List<byte[]> buffers, List<BufferView> views, List<Accessor> accessors)
    {
        if (accessorIdx < 0 || accessorIdx >= accessors.Count || accessors[accessorIdx].Type != "SCALAR")
        {
            return null;
        }

        int compBytes = ComponentSize(accessors[accessorIdx].ComponentType);
        if (compBytes == 0 || !ResolveSlice(accessorIdx, buffers, views, accessors, compBytes, out Accessor acc, out byte[] buf, out int off, out int stride))
        {
            return null;
        }

        uint[] result = new uint[acc.Count];
        for (int i = 0; i < acc.Count; i++)
        {
            int o = off + i * stride;
            result[i] = acc.ComponentType switch
            {
                ComponentUnsignedByte => buf[o],
                ComponentUnsignedShort => BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(o, 2)),
                ComponentUnsignedInt => BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(o, 4)),
                _ => 0,
            };
        }

        return result;
    }

    private static int ComponentSize(int componentType) => componentType switch
    {
        ComponentByte or ComponentUnsignedByte => 1,
        ComponentShort or ComponentUnsignedShort => 2,
        ComponentUnsignedInt or ComponentFloat => 4,
        _ => 0,
    };

    private static float ReadComponent(byte[] buf, int offset, int componentType, bool normalized) => componentType switch
    {
        ComponentFloat => BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(offset, 4)),
        ComponentUnsignedByte => normalized ? buf[offset] / 255f : buf[offset],
        ComponentUnsignedShort => normalized
            ? BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(offset, 2)) / 65535f
            : BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(offset, 2)),
        ComponentByte => normalized ? Math.Max((sbyte)buf[offset] / 127f, -1f) : (sbyte)buf[offset],
        ComponentShort => normalized
            ? Math.Max(BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(offset, 2)) / 32767f, -1f)
            : BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(offset, 2)),
        ComponentUnsignedInt => BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(offset, 4)),
        _ => 0f,
    };

    private readonly record struct BufferView(int Buffer, int ByteOffset, int ByteLength, int ByteStride);
    private readonly record struct Accessor(int BufferView, int ByteOffset, int ComponentType, int Count, string Type, bool Normalized);
}
