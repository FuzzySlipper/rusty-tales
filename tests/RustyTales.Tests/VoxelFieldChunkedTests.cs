using System.Text.Json;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Presentation.Scene;

namespace RustyTales.Tests;

/// <summary>
/// Covers chunked/sparse <see cref="VoxelField"/> and <see cref="VoxelSolids"/> (#13186):
/// exceeding the 2.15B flat-array ceiling, all compact chunk modes, clipped chunk boundaries,
/// bit-for-bit parity with <see cref="VoxelArchitecture.Build"/>, wear/inside cross-chunk parity,
/// and <see cref="VoxelField.Differences"/> / <see cref="VoxelWalked.Become"/>.
/// </summary>
public sealed class VoxelFieldChunkedTests
{
    [Fact]
    public void VoxelField_ExceedsTwoPointOneFiveBillionPlaces_WithoutOverflowAndStaysCompact()
    {
        // 48×48 cells at 96-res (4608×4608 columns) × 147 vertical layers = 3,121,496,064 voxel places (> 1.45× Array.MaxLength).
        AreaBlock columns = new(0, 0, 48 * 96, 48 * 96);
        VoxelField field = new(columns, -1, 146);
        Assert.Equal(4608L * 4608 * 147, field.VoxelPlaces);

        // Floor slab across the entire 48×48 footprint (y = -1), plus a solid building block in the far SE corner.
        field.FillBox(0, columns.East, -1, 0, 0, columns.South, 1);
        field.FillBox(4096, 4608, -1, 145, 4096, 4608, 2);
        // Single fine-voxel relief edit at the far corner beyond 2.15B flat index.
        field[4607, 144, 4607] = 3;
        field.Compact();

        Assert.True(field.EstimatedBytes < 32L * 1024 * 1024, $"Expected compact >3B-place field under 32 MB, got {field.EstimatedBytes / (1024.0 * 1024.0):F2} MB");
        Assert.Equal(1u, field[0, -1, 0]);
        Assert.Equal(0u, field[0, 0, 0]);
        Assert.Equal(2u, field[4100, 100, 4100]);
        Assert.Equal(3u, field[4607, 144, 4607]);
        Assert.Equal(0u, field[4607, 145, 4607]);

        // Verify CopyChunk on both the floor layer (cy = -1) and far corner chunk (143, 4, 143).
        uint[] buf = new uint[VoxelField.ChunkVolume];
        Assert.True(field.CopyChunk(0, -1, 0, buf));
        Assert.Equal(1u, buf[0 + (31 * 32) + (0 * 1024)]);
        Assert.Equal(0u, buf[0 + (30 * 32) + (0 * 1024)]);

        Assert.False(field.CopyChunk(0, 1, 0, buf));

        Assert.True(field.CopyChunk(143, 4, 143, buf));
        // Local coordinates of (4607, 144, 4607) in chunk (143, 4, 143) = (31, 16, 31).
        Assert.Equal(3u, buf[31 + (16 * 32) + (31 * 1024)]);
        Assert.Equal(2u, buf[30 + (16 * 32) + (31 * 1024)]);
        Assert.Equal(0u, buf[31 + (17 * 32) + (31 * 1024)]);

        // Chunked VoxelSolids over the >3B-place field must also succeed cleanly and stay compact.
        VoxelSolids solids = new(field);
        Assert.True(solids[0, -1, 0]);
        Assert.False(solids[0, 0, 0]);
        Assert.True(solids[4607, 144, 4607]);
        Assert.False(solids[4607, 145, 4607]);
    }

    [Fact]
    public void VoxelField_YBandedPacking_TrimsEmptyAirLayersAndRoundTripsReadsCopiesAndMutations()
    {
        AreaBlock cols = new(0, 0, 32, 32);
        VoxelField field = new(cols, 0, 32);
        // Paint mixed 4-slot relief ONLY on y=0..1 (2 layers out of 32); y=2..31 stay air.
        for (int z = 0; z < 32; z++)
        {
            for (int x = 0; x < 32; x++)
            {
                field[x, 0, z] = (uint)(1 + ((x + z) % 3));
                if (((x ^ z) & 1) == 0)
                {
                    field[x, 1, z] = 4;
                }
            }
        }

        long bytesBefore = field.EstimatedBytes;
        long freed = field.Compact();
        Assert.True(freed > 60_000, $"Expected Y-banded compaction to release >60 KB from one 64 KB Dense16 chunk, freed {freed}");
        Assert.True(field.EstimatedBytes < 2_048, $"Expected 2-layer Dense4 chunk under 2 KB, got {field.EstimatedBytes} B (was {bytesBefore} B)");

        uint[] buf = new uint[VoxelField.ChunkVolume];
        Assert.True(field.CopyChunk(0, 0, 0, buf));
        for (int z = 0; z < 32; z++)
        {
            for (int x = 0; x < 32; x++)
            {
                uint e0 = (uint)(1 + ((x + z) % 3));
                uint e1 = ((x ^ z) & 1) == 0 ? 4u : 0u;
                Assert.Equal(e0, field[x, 0, z]);
                Assert.Equal(e1, field[x, 1, z]);
                Assert.Equal(0u, field[x, 2, z]);
                Assert.Equal(0u, field[x, 31, z]);
                Assert.Equal(e0, buf[(z << 10) | (0 << 5) | x]);
                Assert.Equal(e1, buf[(z << 10) | (1 << 5) | x]);
                Assert.Equal(0u, buf[(z << 10) | (15 << 5) | x]);
                Assert.Equal(0u, buf[(z << 10) | (31 << 5) | x]);
            }
        }

        // Mutating outside the compacted Y band promotes cleanly without losing banded layers.
        field[5, 25, 7] = 9;
        Assert.Equal(9u, field[5, 25, 7]);
        Assert.Equal(1u, field[0, 0, 0]);
        Assert.Equal(4u, field[0, 1, 0]);
        field.Compact();
        Assert.Equal(9u, field[5, 25, 7]);
        Assert.Equal(4u, field[0, 1, 0]);
        Assert.Equal(0u, field[5, 24, 7]);
    }

    [Fact]
    public void VoxelField_AllCompactModesAndClippedBoundaries_RoundTripExactBeforeAfterCompactAndMutation()
    {
        // Deliberately non-32-aligned bounds covering negative Y and non-zero West/North.
        AreaBlock cols = new(17, 13, 17 + 70, 13 + 70);
        int bottom = -5;
        int top = 67;
        VoxelField field = new(cols, bottom, top);

        int w = cols.East - cols.West;
        int d = cols.South - cols.North;
        int h = top - bottom;
        ushort[,,] truth = new ushort[w, h, d];

        void SetBox(int x0, int x1, int y0, int y1, int z0, int z1, ushort slot)
        {
            field.FillBox(x0, x1, y0, y1, z0, z1, slot);
            for (int z = Math.Max(z0, cols.North); z < Math.Min(z1, cols.South); z++)
            {
                for (int y = Math.Max(y0, bottom); y < Math.Min(y1, top); y++)
                {
                    for (int x = Math.Max(x0, cols.West); x < Math.Min(x1, cols.East); x++)
                    {
                        truth[x - cols.West, y - bottom, z - cols.North] = slot;
                    }
                }
            }
        }

        void SetOne(int x, int y, int z, ushort slot)
        {
            field[x, y, z] = slot;
            if (cols.Contains(x, z) && y >= bottom && y < top)
            {
                truth[x - cols.West, y - bottom, z - cols.North] = slot;
            }
        }

        // Uniform chunk region (cx=1, cy=0, cz=1 -> x=32..63, y=0..31, z=32..63)
        SetBox(32, 64, 0, 32, 32, 64, 5);
        // Layers chunk region (cx=2, cy=0, cz=1 -> horizontal layers across clipped east border)
        SetBox(64, 87, 0, 10, 32, 64, 6);
        SetBox(64, 87, 10, 20, 32, 64, 7);
        // Columns chunk region (cx=1, cy=1, cz=1 -> vertical stripe pattern across y=32..63)
        SetBox(32, 48, 32, 64, 32, 64, 8);
        SetBox(48, 64, 32, 64, 32, 64, 9);
        // Dense1 chunk region (cx=0, cy=0, cz=0 -> clipped west/north, 2 unique values: 0 and 11)
        SetOne(20, 3, 18, 11);
        SetOne(25, 19, 22, 11);
        // Dense4 chunk region (cx=1, cy=-1, cz=1 -> clipped bottom y=-5..-1, 5 unique values)
        for (int i = 0; i < 5; i++)
        {
            SetOne(35 + i, -5 + i, 35 + i, (ushort)(20 + i));
        }

        // Dense8 chunk region (cx=1, cy=0, cz=2 -> 25 unique values)
        for (int i = 0; i < 25; i++)
        {
            SetOne(32 + i, i, 64 + (i % 10), (ushort)(100 + i));
        }

        // Dense16 chunk region (cx=2, cy=1, cz=2 -> 270 unique values, >256 stays Dense16)
        for (int i = 0; i < 270; i++)
        {
            SetOne(64 + (i % 20), 32 + (i / 20), 64 + (i % 15), (ushort)(1000 + i));
        }

        void AssertExact()
        {
            for (int z = cols.North; z < cols.South; z++)
            {
                for (int x = cols.West; x < cols.East; x++)
                {
                    ReadOnlySpan<ushort> col = field.Column(x, z);
                    for (int y = bottom; y < top; y++)
                    {
                        ushort expected = truth[x - cols.West, y - bottom, z - cols.North];
                        Assert.Equal((uint)expected, field[x, y, z]);
                        Assert.Equal(expected, col[y - bottom]);
                    }
                }
            }

            // Verify CopyChunk matches truth AND emits 0 outside active bounds!
            uint[] chunkBuf = new uint[VoxelField.ChunkVolume];
            for (int cz = field.ChunkNorth; cz < field.ChunkSouth; cz++)
            {
                for (int cx = field.ChunkWest; cx < field.ChunkEast; cx++)
                {
                    for (int cy = field.ChunkBottom; cy < field.ChunkTop; cy++)
                    {
                        chunkBuf.AsSpan().Fill(0xDEAD_BEEFu);
                        bool any = field.CopyChunk(cx, cy, cz, chunkBuf);
                        bool expectedAny = false;
                        int x0 = cx << 5;
                        int y0 = cy << 5;
                        int z0 = cz << 5;
                        for (int lz = 0; lz < 32; lz++)
                        {
                            for (int ly = 0; ly < 32; ly++)
                            {
                                for (int lx = 0; lx < 32; lx++)
                                {
                                    int wx = x0 + lx;
                                    int wy = y0 + ly;
                                    int wz = z0 + lz;
                                    ushort expected = cols.Contains(wx, wz) && wy >= bottom && wy < top
                                        ? truth[wx - cols.West, wy - bottom, wz - cols.North]
                                        : (ushort)0;
                                    expectedAny |= expected != 0;
                                    if (any)
                                    {
                                        Assert.Equal((uint)expected, chunkBuf[(lz << 10) | (ly << 5) | lx]);
                                    }
                                }
                            }
                        }

                        Assert.Equal(expectedAny, any);
                    }
                }
            }
        }

        AssertExact();
        field.Compact();
        AssertExact();

        // Mutate every compacted chunk mode (Uniform, Layers, Columns, Dense1, Dense4, Dense8, Dense16) and re-verify.
        SetOne(40, 10, 40, 77);
        SetOne(70, 5, 40, 78);
        SetOne(40, 40, 40, 79);
        SetOne(20, 3, 18, 0);
        SetOne(36, -4, 36, 80);
        SetOne(34, 2, 66, 81);
        SetOne(65, 33, 65, 82);
        SetBox(30, 66, -2, 34, 30, 66, 12);
        AssertExact();
        field.Compact();
        AssertExact();
    }

    [Theory]
    [InlineData(8, 1, 1, false)]
    [InlineData(12, 1, 2, true)]
    [InlineData(16, 3, 2, true)]
    public void VoxelArchitecture_BuildField_MatchesReferenceBuildBitForBitAcrossResolutionsAndShapes(int resolution, int detail, int wallThickness, bool sky)
    {
        AreaMap authored = AreaMap.Parse(
        [
            "+--+--+DD+--+",
            "|  |  |     |",
            "+DD+  +  +--+",
            "|     |     |",
            "+--+--+--+--+",
        ], [])!;
        AreaMap known = AreaMap.Parse(
        [
            "+--+--+  +--+",
            "|  |  |     |",
            "+DD+  +  +--+",
            "|     |     |",
            "+--+--+--+--+",
        ], [])!;

        int doorHeight = Math.Max(2, resolution - 2);
        string areaJson = $$"""
            {
              "type": "area",
              "id": "parity",
              "name": "Parity",
              "voxels": {
                "surfaces": "test:surf",
                "resolution": {{resolution}},
                "detail": {{detail}},
                "ceiling": {{resolution}},
                "wall_thickness": {{wallThickness}},
                "door_height": {{doorHeight}},
                "walls": "stone",
                "floors": "flagstone",
                "ceilings": "plank",
                "doors": "wood_door",
                "profiles": {
                  "#": { "shape": "solid", "walls": "rock" },
                  "/": { "shape": "slope", "rises": "east", "rise": {{resolution / 2}}, "floors": "stair" },
                  "d": { "shape": "diagonal", "open": "south_west", "walls": "brick" }
                },
                "cells": [
                  "#...",
                  "./.d"
                ]
              }
            }
            """;
        using JsonDocument doc = JsonDocument.Parse(areaJson);
        Definition area = new(DefinitionTypes.Area, "test", "parity", "parity.json", doc.RootElement.Clone(), [], [], "$");
        AreaVoxels voxels = AreaVoxels.Read(area, "test:surf", authored.Width, authored.Height);

        Dictionary<AreaEdge, string> jambs = new()
        {
            [new AreaEdge(2, 0, Facing.North).Canonical] = "trim",
            [new AreaEdge(0, 0, Facing.South).Canonical] = "trim",
        };

        Dictionary<(int X, int Y, int Z), VoxelBlock> reference = VoxelArchitecture.Build(voxels, known, authored, sky, jambs);
        Dictionary<VoxelBlock, uint> slots = [];
        uint Slot(VoxelBlock b) => slots.TryGetValue(b, out uint id) ? id : slots[b] = (uint)slots.Count + 1;
        VoxelField field = VoxelArchitecture.BuildField(voxels, known, authored, sky, jambs, Slot);
        field.Compact();

        for (int z = field.Columns.North; z < field.Columns.South; z++)
        {
            for (int x = field.Columns.West; x < field.Columns.East; x++)
            {
                for (int y = field.Bottom; y < field.Top; y++)
                {
                    uint expected = reference.TryGetValue((x, y, z), out VoxelBlock block) ? Slot(block) : 0u;
                    Assert.Equal(expected, field[x, y, z]);
                }
            }
        }
    }

    [Fact]
    public void VoxelField_WearFillInsideDifferencesAndVoxelSolidsBecome_MatchGroundTruthAcrossChunkBoundaries()
    {
        // Straddles chunk boundary x=31|32, y=-1|0 and 31|32, z=31|32.
        AreaBlock cols = new(0, 0, 40, 40);
        VoxelField field = new(cols, -2, 38);
        field.FillBox(0, 40, -2, 38, 0, 40, 1);
        // Carve an open room across chunk boundaries so exposed edges and interior cores straddle 32.
        field.FillBox(28, 36, 0, 34, 28, 36, 0);

        // Snapshot before wear to compute exact brute-force ground truth.
        ushort[,,] snap = new ushort[40, 40, 40];
        for (int z = 0; z < 40; z++)
        {
            for (int y = -2; y < 38; y++)
            {
                for (int x = 0; x < 40; x++)
                {
                    snap[x, y + 2, z] = (ushort)field[x, y, z];
                }
            }
        }

        VoxelRelief.Wear(field, new Dictionary<ushort, ushort> { [1] = 2 });
        VoxelPatches patches = new(0.23f);
        for (int z = 1; z < 39; z++)
        {
            for (int y = 1; y < 39; y++)
            {
                for (int x = 1; x < 39; x++)
                {
                    if (snap[x, y, z] != 1)
                    {
                        continue;
                    }

                    int ways = (snap[x - 1, y, z] == 0 || snap[x + 1, y, z] == 0 ? 1 : 0)
                        + (snap[x, y - 1, z] == 0 || snap[x, y + 1, z] == 0 ? 1 : 0)
                        + (snap[x, y, z - 1] == 0 || snap[x, y, z + 1] == 0 ? 1 : 0);
                    uint expected = ways >= 2 && patches.Takes(x, y, z) ? 2u : 1u;
                    Assert.Equal(expected, field[x, y - 2, z]);
                }
            }
        }

        // FillInterior should paint only voxels with all 6 neighbors non-zero (and leave outer skin untouched).
        field.FillInterior(9);
        Assert.Equal(1u, field[0, -2, 0]);
        Assert.Equal(9u, field[5, 5, 5]);
        Assert.Equal(9u, field[31, 31, 5]);
        Assert.Equal(9u, field[32, 32, 5]);
        // Voxel adjacent to carved room at x=27, y=10, z=30 must NOT become interior slot 9.
        Assert.NotEqual(9u, field[27, 10, 30]);

        // Differences + VoxelWalked.Become across chunk boundaries.
        VoxelField next = new(cols, -2, 38);
        next.FillBox(0, 40, -2, 38, 0, 40, 1);
        next.FillBox(28, 37, 0, 34, 28, 36, 0);
        next.FillBox(5, 8, 5, 8, 5, 8, 0);
        next.Compact();

        List<VoxelEdit> diffs = VoxelField.Differences(field, next, cols);
        foreach (VoxelEdit edit in diffs)
        {
            field[(int)edit.Address.X, (int)edit.Address.Y, (int)edit.Address.Z] = edit.MaterialSlot;
        }

        for (int z = 0; z < 40; z++)
        {
            for (int y = -2; y < 38; y++)
            {
                for (int x = 0; x < 40; x++)
                {
                    Assert.Equal(next[x, y, z], field[x, y, z]);
                }
            }
        }

        VoxelWalked walked = new(new VoxelSolids(field), deepest: 2);
        VoxelField changedField = new(cols, -2, 38);
        changedField.FillBox(0, 40, -2, 38, 0, 40, 1);
        changedField.FillBox(30, 34, 10, 14, 30, 34, 0);
        VoxelSolids targetSolids = new(changedField);
        walked.Become(targetSolids, cols);
        VoxelEdit[] walkedEdits = walked.TakeChanges();
        Assert.NotEmpty(walkedEdits);
        for (int z = 0; z < 40; z++)
        {
            for (int y = -2; y < 38; y++)
            {
                for (int x = 0; x < 40; x++)
                {
                    Assert.Equal(targetSolids[x, y, z], walked.Solids[x, y, z]);
                }
            }
        }
    }
}
