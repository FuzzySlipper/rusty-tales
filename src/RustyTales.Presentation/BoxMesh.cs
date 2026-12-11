using System.Numerics;
using Rusty.Engine;

namespace RustyTales.Presentation;

/// <summary>A unit cube mesh, open at the bottom, for floor items, pressure plates and the FX preview stage.</summary>
public static class BoxMesh
{
    public static MeshResource Create(IGraphicsService graphics, Material material)
    {
        Vector3[] positions =
        [
            // Top (+Y)
            new(-0.5f, 0.5f, -0.5f), new(0.5f, 0.5f, -0.5f), new(0.5f, 0.5f, 0.5f), new(-0.5f, 0.5f, 0.5f),
            // North (-Z)
            new(0.5f, 0.5f, -0.5f), new(-0.5f, 0.5f, -0.5f), new(-0.5f, -0.5f, -0.5f), new(0.5f, -0.5f, -0.5f),
            // South (+Z)
            new(-0.5f, 0.5f, 0.5f), new(0.5f, 0.5f, 0.5f), new(0.5f, -0.5f, 0.5f), new(-0.5f, -0.5f, 0.5f),
            // East (+X)
            new(0.5f, 0.5f, 0.5f), new(0.5f, 0.5f, -0.5f), new(0.5f, -0.5f, -0.5f), new(0.5f, -0.5f, 0.5f),
            // West (-X)
            new(-0.5f, 0.5f, -0.5f), new(-0.5f, 0.5f, 0.5f), new(-0.5f, -0.5f, 0.5f), new(-0.5f, -0.5f, -0.5f),
        ];
        Vector3[] normals =
        [
            Vector3.UnitY, Vector3.UnitY, Vector3.UnitY, Vector3.UnitY,
            -Vector3.UnitZ, -Vector3.UnitZ, -Vector3.UnitZ, -Vector3.UnitZ,
            Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ,
            Vector3.UnitX, Vector3.UnitX, Vector3.UnitX, Vector3.UnitX,
            -Vector3.UnitX, -Vector3.UnitX, -Vector3.UnitX, -Vector3.UnitX,
        ];
        Vector2[] uvs = new Vector2[positions.Length];
        uint[] indices =
        [
            0, 2, 1, 0, 3, 2,
            4, 6, 5, 4, 7, 6,
            8, 10, 9, 8, 11, 10,
            12, 14, 13, 12, 15, 14,
            16, 18, 17, 16, 19, 18,
        ];
        return graphics.CreateMeshResource(new MeshResourceCreateRequest(
            positions,
            normals,
            uvs,
            indices,
            new[] { new MeshGroup(0, 0, (uint)indices.Length) },
            new[] { new MeshMaterialBinding(0, material) }));
    }
}
