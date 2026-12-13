using System.Numerics;
using RustyTales.Core.Campaigns;

namespace RustyTales.Presentation;

/// <summary>
/// Identifies a material slot in a combined <see cref="CombinedAreaMesh"/>:
/// either a named material from the <c>mesh_kit</c>'s <c>materials</c> map, or
/// a deduplicated untextured PBR fallback synthesized from a <c>.glb</c>
/// primitive's own material properties.
/// </summary>
public sealed record MeshKitMaterialKey(string? KitMaterialName, GlbMaterialInfo? FallbackMaterial);

/// <summary>
/// One combined area mesh built from many placed <c>mesh_kit</c> pieces:
/// vertices are transformed into area world space and grouped by material slot
/// so every distinct material across the area renders in a single drawcall group.
/// </summary>
public sealed record CombinedAreaMesh(
    Vector3[] Positions,
    Vector3[] Normals,
    Vector2[] Uvs,
    Vector4[] Colors,
    Vector4[]? Tangents,
    uint[] Indices,
    IReadOnlyList<(uint Slot, uint Start, uint Count)> Groups,
    IReadOnlyList<MeshKitMaterialKey> Materials);

/// <summary>
/// Combines placed modular <c>.glb</c> kit pieces into a single coherent
/// <see cref="CombinedAreaMesh"/> grouped by material slot. Plain C# so
/// assembly, transforms, and drawcall-group counts are tested without the Engine.
/// </summary>
public static class MeshKitGeometry
{
    public static CombinedAreaMesh Build(
        IReadOnlyList<MeshKitPlacement> placements,
        AreaMeshKit kit,
        Func<string, GlbMesh?> meshFor)
    {
        Dictionary<MeshKitMaterialKey, Bucket> buckets = [];
        List<MeshKitMaterialKey> materialOrder = [];
        bool needTangents = false;

        foreach (MeshKitPlacement placement in placements)
        {
            GlbMesh? mesh = meshFor(placement.MeshPath);
            if (mesh is null)
            {
                continue;
            }

            Matrix4x4 world = PlacementMatrix(placement);
            Matrix4x4 normalMatrix = GlbMesh.NormalMatrixOf(world);
            bool flipWinding = world.GetDeterminant() < 0f;
            float handednessSign = flipWinding ? -1f : 1f;

            foreach (GlbPrimitive prim in mesh.Primitives)
            {
                MeshKitMaterialKey key = ResolveMaterial(placement, prim, kit);
                if (!buckets.TryGetValue(key, out Bucket? bucket))
                {
                    bucket = new Bucket();
                    buckets[key] = bucket;
                    materialOrder.Add(key);
                }

                if (prim.Tangents is not null
                    || (key.KitMaterialName is string matName
                        && kit.Materials.TryGetValue(matName, out MeshKitMaterial? mat)
                        && mat.NormalId is not null))
                {
                    needTangents = true;
                }

                uint baseVertex = (uint)bucket.Positions.Count;
                for (int i = 0; i < prim.Positions.Length; i++)
                {
                    bucket.Positions.Add(Vector3.Transform(prim.Positions[i], world));
                    Vector3 n = Vector3.TransformNormal(prim.Normals[i], normalMatrix);
                    bucket.Normals.Add(n.LengthSquared() > 1e-12f ? Vector3.Normalize(n) : Vector3.UnitY);
                    bucket.Uvs.Add(prim.Uvs[i]);
                    bucket.Colors.Add(prim.Colors[i]);
                    if (prim.Tangents is not null)
                    {
                        Vector4 rawT = prim.Tangents[i];
                        Vector3 t = Vector3.TransformNormal(new Vector3(rawT.X, rawT.Y, rawT.Z), normalMatrix);
                        Vector3 tn = t.LengthSquared() > 1e-12f ? Vector3.Normalize(t) : Vector3.UnitX;
                        bucket.Tangents.Add(new Vector4(tn, rawT.W * handednessSign));
                    }
                    else
                    {
                        bucket.Tangents.Add(Vector4.Zero);
                    }
                }

                for (int i = 0; i + 2 < prim.Indices.Length; i += 3)
                {
                    uint i0 = baseVertex + prim.Indices[i];
                    uint i1 = baseVertex + prim.Indices[i + 1];
                    uint i2 = baseVertex + prim.Indices[i + 2];
                    if (flipWinding)
                    {
                        (i1, i2) = (i2, i1);
                    }

                    bucket.Indices.Add(i0);
                    bucket.Indices.Add(i1);
                    bucket.Indices.Add(i2);
                }
            }
        }

        List<Vector3> positions = [];
        List<Vector3> normals = [];
        List<Vector2> uvs = [];
        List<Vector4> colors = [];
        List<Vector4>? tangents = needTangents ? [] : null;
        List<uint> indices = [];
        List<(uint Slot, uint Start, uint Count)> groups = [];
        List<MeshKitMaterialKey> usedMaterials = [];

        for (int i = 0; i < materialOrder.Count; i++)
        {
            MeshKitMaterialKey key = materialOrder[i];
            Bucket bucket = buckets[key];
            if (bucket.Indices.Count == 0)
            {
                continue;
            }

            uint slot = (uint)usedMaterials.Count;
            usedMaterials.Add(key);

            uint baseVertex = (uint)positions.Count;
            uint startIndex = (uint)indices.Count;
            positions.AddRange(bucket.Positions);
            normals.AddRange(bucket.Normals);
            uvs.AddRange(bucket.Uvs);
            colors.AddRange(bucket.Colors);

            if (tangents is not null)
            {
                FillMissingTangents(bucket);
                tangents.AddRange(bucket.Tangents);
            }

            foreach (uint idx in bucket.Indices)
            {
                indices.Add(baseVertex + idx);
            }

            groups.Add((slot, startIndex, (uint)bucket.Indices.Count));
        }

        return new CombinedAreaMesh(
            positions.ToArray(),
            normals.ToArray(),
            uvs.ToArray(),
            colors.ToArray(),
            tangents?.ToArray(),
            indices.ToArray(),
            groups,
            usedMaterials);
    }

    internal static Matrix4x4 PlacementMatrix(MeshKitPlacement placement)
    {
        float yawRad = -placement.YawDegrees * (MathF.PI / 180f);
        return Matrix4x4.CreateScale(placement.Scale)
            * Matrix4x4.CreateRotationY(yawRad)
            * Matrix4x4.CreateTranslation(placement.Position);
    }

    private static MeshKitMaterialKey ResolveMaterial(MeshKitPlacement placement, GlbPrimitive prim, AreaMeshKit kit)
    {
        if (placement.MaterialOverride is string pieceMat && kit.Materials.ContainsKey(pieceMat))
        {
            return new MeshKitMaterialKey(pieceMat, null);
        }

        if (prim.Material.Name is string glbMat && kit.Materials.ContainsKey(glbMat))
        {
            return new MeshKitMaterialKey(glbMat, null);
        }

        if (kit.DefaultMaterial is string defaultMat && kit.Materials.ContainsKey(defaultMat))
        {
            return new MeshKitMaterialKey(defaultMat, null);
        }

        // Deduplicate untextured fallbacks by PBR values (ignoring arbitrary glTF material names).
        GlbMaterialInfo normalized = prim.Material with { Name = null };
        return new MeshKitMaterialKey(null, normalized);
    }

    private static void FillMissingTangents(Bucket bucket)
    {
        bool anyMissing = false;
        for (int i = 0; i < bucket.Tangents.Count; i++)
        {
            if (bucket.Tangents[i] == Vector4.Zero)
            {
                anyMissing = true;
                break;
            }
        }

        if (!anyMissing)
        {
            return;
        }

        Vector3[] tan1 = new Vector3[bucket.Positions.Count];
        Vector3[] tan2 = new Vector3[bucket.Positions.Count];
        for (int i = 0; i + 2 < bucket.Indices.Count; i += 3)
        {
            int i0 = (int)bucket.Indices[i];
            int i1 = (int)bucket.Indices[i + 1];
            int i2 = (int)bucket.Indices[i + 2];
            Vector3 p0 = bucket.Positions[i0];
            Vector3 p1 = bucket.Positions[i1];
            Vector3 p2 = bucket.Positions[i2];
            Vector2 uv0 = bucket.Uvs[i0];
            Vector2 uv1 = bucket.Uvs[i1];
            Vector2 uv2 = bucket.Uvs[i2];

            Vector3 e1 = p1 - p0;
            Vector3 e2 = p2 - p0;
            float du1 = uv1.X - uv0.X;
            float dv1 = uv1.Y - uv0.Y;
            float du2 = uv2.X - uv0.X;
            float dv2 = uv2.Y - uv0.Y;
            float det = du1 * dv2 - du2 * dv1;
            if (MathF.Abs(det) < 1e-8f)
            {
                continue;
            }

            float invDet = 1f / det;
            Vector3 sdir = (e1 * dv2 - e2 * dv1) * invDet;
            Vector3 tdir = (e2 * du1 - e1 * du2) * invDet;
            tan1[i0] += sdir;
            tan1[i1] += sdir;
            tan1[i2] += sdir;
            tan2[i0] += tdir;
            tan2[i1] += tdir;
            tan2[i2] += tdir;
        }

        for (int i = 0; i < bucket.Tangents.Count; i++)
        {
            if (bucket.Tangents[i] != Vector4.Zero)
            {
                continue;
            }

            Vector3 n = bucket.Normals[i];
            Vector3 t = tan1[i];
            Vector3 ortho = t - n * Vector3.Dot(n, t);
            if (ortho.LengthSquared() < 1e-8f)
            {
                Vector3 up = MathF.Abs(n.Y) < 0.99f ? Vector3.UnitY : Vector3.UnitX;
                ortho = Vector3.Cross(up, n);
            }

            ortho = Vector3.Normalize(ortho);
            float w = Vector3.Dot(Vector3.Cross(n, ortho), tan2[i]) < 0f ? -1f : 1f;
            bucket.Tangents[i] = new Vector4(ortho, w);
        }
    }

    private sealed class Bucket
    {
        public List<Vector3> Positions { get; } = [];
        public List<Vector3> Normals { get; } = [];
        public List<Vector2> Uvs { get; } = [];
        public List<Vector4> Colors { get; } = [];
        public List<Vector4> Tangents { get; } = [];
        public List<uint> Indices { get; } = [];
    }
}
