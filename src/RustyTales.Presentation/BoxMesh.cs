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

    /// <summary>
    /// A hinge-pivoted unit door slab (<c>X in [0..1]</c>, <c>Y in [0..1]</c>, <c>Z in [-0.5..+0.5]</c>)
    /// with clean 0..1 UVs on both front and back faces so door textures map edge-to-edge without world-space tiling seams.
    /// </summary>
    public static MeshResource CreateHingedDoorSlab(IGraphicsService graphics, Material material)
    {
        Vector3[] positions =
        [
            // North face (-Z): looking from -Z toward +Z, left is +X (u=0), right is 0 (u=1)
            new(1f, 1f, -0.5f), new(0f, 1f, -0.5f), new(0f, 0f, -0.5f), new(1f, 0f, -0.5f),
            // South face (+Z): looking from +Z toward -Z, left is 0 (u=0), right is +X (u=1)
            new(0f, 1f, 0.5f), new(1f, 1f, 0.5f), new(1f, 0f, 0.5f), new(0f, 0f, 0.5f),
            // Latch edge (+X)
            new(1f, 1f, 0.5f), new(1f, 1f, -0.5f), new(1f, 0f, -0.5f), new(1f, 0f, 0.5f),
            // Hinge edge (0)
            new(0f, 1f, -0.5f), new(0f, 1f, 0.5f), new(0f, 0f, 0.5f), new(0f, 0f, -0.5f),
            // Top (+Y)
            new(0f, 1f, -0.5f), new(1f, 1f, -0.5f), new(1f, 1f, 0.5f), new(0f, 1f, 0.5f),
            // Bottom (-Y)
            new(0f, 0f, 0.5f), new(1f, 0f, 0.5f), new(1f, 0f, -0.5f), new(0f, 0f, -0.5f),
        ];
        Vector3[] normals =
        [
            -Vector3.UnitZ, -Vector3.UnitZ, -Vector3.UnitZ, -Vector3.UnitZ,
            Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ,
            Vector3.UnitX, Vector3.UnitX, Vector3.UnitX, Vector3.UnitX,
            -Vector3.UnitX, -Vector3.UnitX, -Vector3.UnitX, -Vector3.UnitX,
            Vector3.UnitY, Vector3.UnitY, Vector3.UnitY, Vector3.UnitY,
            -Vector3.UnitY, -Vector3.UnitY, -Vector3.UnitY, -Vector3.UnitY,
        ];
        Vector2[] uvs =
        [
            // North (-Z): full 0..1 door image
            new(0f, 0f), new(1f, 0f), new(1f, 1f), new(0f, 1f),
            // South (+Z): full 0..1 door image
            new(0f, 0f), new(1f, 0f), new(1f, 1f), new(0f, 1f),
            // Latch edge (+X): thin strip from edge of door texture
            new(0.92f, 0f), new(1f, 0f), new(1f, 1f), new(0.92f, 1f),
            // Hinge edge (0): thin strip from hinge edge
            new(0f, 0f), new(0.08f, 0f), new(0.08f, 1f), new(0f, 1f),
            // Top (+Y)
            new(0f, 0f), new(1f, 0f), new(1f, 0.08f), new(0f, 0.08f),
            // Bottom (-Y)
            new(0f, 0.92f), new(1f, 0.92f), new(1f, 1f), new(0f, 1f),
        ];
        uint[] indices =
        [
            0, 2, 1, 0, 3, 2,
            4, 6, 5, 4, 7, 6,
            8, 10, 9, 8, 11, 10,
            12, 14, 13, 12, 15, 14,
            16, 18, 17, 16, 19, 18,
            20, 22, 21, 20, 23, 22,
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
