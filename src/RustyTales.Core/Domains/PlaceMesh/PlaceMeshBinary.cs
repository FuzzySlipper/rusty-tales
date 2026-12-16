using System.Buffers.Binary;
using System.Numerics;

namespace RustyTales.Core.Domains;

/// <summary>One material index range inside a <see cref="PlaceMeshBinaryPart"/>.</summary>
public readonly record struct PlaceMeshBinaryGroup(int Material, int Start, int Count);

/// <summary>
/// One contiguous part of a <see cref="PlaceMeshBinary"/> document: static geometry,
/// a movable door part, or an event-addressable switchable face group.
/// </summary>
public sealed record PlaceMeshBinaryPart(
    int? Door,
    int? Switch,
    bool StartsHidden,
    int VertexStart,
    int VertexCount,
    int IndexStart,
    int IndexCount,
    IReadOnlyList<PlaceMeshBinaryGroup> Groups,
    bool Solid = true);

/// <summary>
/// Compact little-endian binary multi-part 3D place mesh (<c>PRMESH02</c>):
/// 8-byte magic <c>PRMESH02</c>, 4 u32 counts (vertices, indices, parts, groups),
/// f32 positions (3), normals (3), UVs (2), per-vertex door travel (3), u32 part-relative indices,
/// part table (i32 door, i32 switch, u32 flags [bit 0: starts hidden, bit 1: non-solid], u32 vStart, vCount, iStart, iCount, gStart, gCount),
/// and group table (u32 material, start, count).
/// </summary>
public sealed class PlaceMeshBinary
{
    public static ReadOnlySpan<byte> Magic => "PRMESH02"u8;

    public PlaceMeshBinary(
        Vector3[] positions,
        Vector3[] normals,
        Vector2[] uvs,
        Vector3[] travel,
        uint[] indices,
        PlaceMeshBinaryPart[] parts)
    {
        Positions = positions;
        Normals = normals;
        Uvs = uvs;
        Travel = travel;
        Indices = indices;
        Parts = parts;
    }

    public ReadOnlyMemory<Vector3> Positions { get; }

    public ReadOnlyMemory<Vector3> Normals { get; }

    public ReadOnlyMemory<Vector2> Uvs { get; }

    public ReadOnlyMemory<Vector3> Travel { get; }

    public ReadOnlyMemory<uint> Indices { get; }

    public IReadOnlyList<PlaceMeshBinaryPart> Parts { get; }

    public int Triangles => Indices.Length / 3;

    /// <summary>Reads and validates a complete <c>PRMESH02</c> binary document.</summary>
    public static PlaceMeshBinary Read(ReadOnlyMemory<byte> data, string name)
    {
        ReadOnlySpan<byte> bytes = data.Span;
        if (bytes.Length < 24 || !bytes[..8].SequenceEqual(Magic))
        {
            throw new InvalidDataException($"'{name}' is not a PRMESH02 place mesh: expected magic 'PRMESH02'.");
        }

        int at = 8;
        uint U32(ReadOnlySpan<byte> src)
        {
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(src[at..]);
            at += 4;
            return value;
        }

        float F32(ReadOnlySpan<byte> src)
        {
            float value = BinaryPrimitives.ReadSingleLittleEndian(src[at..]);
            at += 4;
            return value;
        }

        int vertices = checked((int)U32(bytes));
        int indexCount = checked((int)U32(bytes));
        int partCount = checked((int)U32(bytes));
        int groupCount = checked((int)U32(bytes));
        long expected = 24L + (vertices * 44L) + (indexCount * 4L) + (partCount * 36L) + (groupCount * 12L);
        if (bytes.Length != expected)
        {
            throw new InvalidDataException(
                $"'{name}' declares {vertices} vertices, {indexCount} indices, {partCount} parts and {groupCount} groups ({expected} bytes), but file has {bytes.Length} bytes.");
        }

        Vector3[] ReadTriples(ReadOnlySpan<byte> src)
        {
            Vector3[] values = new Vector3[vertices];
            for (int i = 0; i < vertices; i++)
            {
                values[i] = new Vector3(F32(src), F32(src), F32(src));
            }

            return values;
        }

        Vector3[] positions = ReadTriples(bytes);
        Vector3[] normals = ReadTriples(bytes);
        Vector2[] uvs = new Vector2[vertices];
        for (int i = 0; i < vertices; i++)
        {
            uvs[i] = new Vector2(F32(bytes), F32(bytes));
        }

        Vector3[] travel = ReadTriples(bytes);
        uint[] indices = new uint[indexCount];
        for (int i = 0; i < indexCount; i++)
        {
            indices[i] = U32(bytes);
        }

        (int Door, int Switch, uint Flags, int VStart, int VCount, int IStart, int ICount, int GStart, int GCount)[] rows =
            new (int, int, uint, int, int, int, int, int, int)[partCount];
        for (int i = 0; i < partCount; i++)
        {
            rows[i] = (
                (int)U32(bytes),
                (int)U32(bytes),
                U32(bytes),
                (int)U32(bytes),
                (int)U32(bytes),
                (int)U32(bytes),
                (int)U32(bytes),
                (int)U32(bytes),
                (int)U32(bytes));
        }

        PlaceMeshBinaryGroup[] groups = new PlaceMeshBinaryGroup[groupCount];
        for (int i = 0; i < groupCount; i++)
        {
            groups[i] = new PlaceMeshBinaryGroup((int)U32(bytes), (int)U32(bytes), (int)U32(bytes));
        }

        PlaceMeshBinaryPart[] parts = new PlaceMeshBinaryPart[partCount];
        for (int i = 0; i < partCount; i++)
        {
            var row = rows[i];
            if (row.VStart < 0 || row.VCount < 0 || row.VStart + row.VCount > vertices
                || row.IStart < 0 || row.ICount < 0 || row.IStart + row.ICount > indexCount
                || row.GStart < 0 || row.GCount < 0 || row.GStart + row.GCount > groupCount)
            {
                throw new InvalidDataException($"'{name}' part {i} lies outside the mesh buffer.");
            }

            for (int k = row.IStart; k < row.IStart + row.ICount; k++)
            {
                if (indices[k] >= (uint)row.VCount)
                {
                    throw new InvalidDataException($"'{name}' part {i} references vertex {indices[k]} out of {row.VCount}.");
                }
            }

            PlaceMeshBinaryGroup[] partGroups = groups.AsSpan(row.GStart, row.GCount).ToArray();
            foreach (PlaceMeshBinaryGroup group in partGroups)
            {
                if (group.Start < 0 || group.Count < 0 || group.Start + group.Count > row.ICount)
                {
                    throw new InvalidDataException($"'{name}' part {i} group [{group.Start}..+{group.Count}] exceeds part index count {row.ICount}.");
                }
            }

            parts[i] = new PlaceMeshBinaryPart(
                row.Door < 0 ? null : row.Door,
                row.Switch < 0 ? null : row.Switch,
                (row.Flags & 1u) != 0,
                row.VStart,
                row.VCount,
                row.IStart,
                row.ICount,
                partGroups,
                Solid: (row.Flags & 2u) == 0);
        }

        return new PlaceMeshBinary(positions, normals, uvs, travel, indices, parts);
    }

    /// <summary>Serializes a <see cref="PlaceMeshBinary"/> into the canonical <c>PRMESH02</c> byte format.</summary>
    public byte[] Write()
    {
        int vertices = Positions.Length;
        int indexCount = Indices.Length;
        int partCount = Parts.Count;
        int groupCount = Parts.Sum(p => p.Groups.Count);
        byte[] output = new byte[24 + (vertices * 44) + (indexCount * 4) + (partCount * 36) + (groupCount * 12)];
        Magic.CopyTo(output);
        int at = 8;

        void WriteU32(uint v)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(at), v);
            at += 4;
        }

        void WriteF32(float v)
        {
            BinaryPrimitives.WriteSingleLittleEndian(output.AsSpan(at), v);
            at += 4;
        }

        WriteU32((uint)vertices);
        WriteU32((uint)indexCount);
        WriteU32((uint)partCount);
        WriteU32((uint)groupCount);

        ReadOnlySpan<Vector3> pos = Positions.Span;
        for (int i = 0; i < vertices; i++) { WriteF32(pos[i].X); WriteF32(pos[i].Y); WriteF32(pos[i].Z); }
        ReadOnlySpan<Vector3> norm = Normals.Span;
        for (int i = 0; i < vertices; i++) { WriteF32(norm[i].X); WriteF32(norm[i].Y); WriteF32(norm[i].Z); }
        ReadOnlySpan<Vector2> uv = Uvs.Span;
        for (int i = 0; i < vertices; i++) { WriteF32(uv[i].X); WriteF32(uv[i].Y); }
        ReadOnlySpan<Vector3> trv = Travel.Span;
        for (int i = 0; i < vertices; i++) { WriteF32(trv[i].X); WriteF32(trv[i].Y); WriteF32(trv[i].Z); }
        ReadOnlySpan<uint> idx = Indices.Span;
        for (int i = 0; i < indexCount; i++) { WriteU32(idx[i]); }

        int groupCursor = 0;
        foreach (PlaceMeshBinaryPart part in Parts)
        {
            WriteU32((uint)(part.Door ?? -1));
            WriteU32((uint)(part.Switch ?? -1));
            uint flags = (part.StartsHidden ? 1u : 0u) | (part.Solid ? 0u : 2u);
            WriteU32(flags);
            WriteU32((uint)part.VertexStart);
            WriteU32((uint)part.VertexCount);
            WriteU32((uint)part.IndexStart);
            WriteU32((uint)part.IndexCount);
            WriteU32((uint)groupCursor);
            WriteU32((uint)part.Groups.Count);
            groupCursor += part.Groups.Count;
        }

        foreach (PlaceMeshBinaryPart part in Parts)
        {
            foreach (PlaceMeshBinaryGroup group in part.Groups)
            {
                WriteU32((uint)group.Material);
                WriteU32((uint)group.Start);
                WriteU32((uint)group.Count);
            }
        }

        return output;
    }
}
