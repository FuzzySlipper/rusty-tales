using System.Text;
using System.Text.Json;
using RustyTales.Core.Domains;

namespace RustyTales.Tests;

public sealed class VoxelRunsTests
{
    private const string Area = "module:vault";

    [Fact]
    public void CutsAndFallsComeBackAsTheyWereAndTakeOneRunAColumn()
    {
        Dictionary<(int X, int Y, int Z), string?> voxels = [];
        for (int y = 3; y < 40; y++)
        {
            voxels[(7, y, 9)] = null;
            voxels[(8, y, 9)] = y == 20 ? "scorch" : "stone|flags|";
        }

        voxels[(7, 41, 9)] = null;
        string json = Json(writer => VoxelRuns.Write(writer, "voxel_cuts", new() { [Area] = voxels }));

        Assert.Equal("""{"voxel_cuts":{"module:vault":{"":[7,9,3,37,7,9,41,1],"scorch":[8,9,20,1],"stone|flags|":[8,9,3,17,8,9,21,19]}}}""", json);
        Dictionary<string, Dictionary<(int X, int Y, int Z), string?>> back = [];
        using JsonDocument read = JsonDocument.Parse(json);
        VoxelRuns.Read(read.RootElement, "voxel_cuts", back);
        Assert.Equal(voxels.OrderBy(v => v.Key), back[Area].OrderBy(v => v.Key));
    }

    [Fact]
    public void AFallenPieceComesBackAsItLay()
    {
        FallenPiece piece = new(2, 3, 1, ["stone", "scorch"], [1, 1, 0, 2, 2, 2], (1.25f, -0.5f, 3f), (0.1f, 0.2f, 0.3f, 0.9f), (40, 2, -7), true, 1);
        string json = Json(writer => VoxelRuns.WritePieces(writer, "fallen_pieces", new() { [Area] = [piece] }));

        Dictionary<string, List<FallenPiece>> back = [];
        using JsonDocument read = JsonDocument.Parse(json);
        VoxelRuns.ReadPieces(read.RootElement, "fallen_pieces", back);
        FallenPiece now = Assert.Single(back[Area]);
        Assert.Equal(piece.Voxels, now.Voxels);
        Assert.Equal(piece.Surfaces, now.Surfaces);
        Assert.Equal(piece with { Voxels = now.Voxels, Surfaces = now.Surfaces }, now);
    }

    private static string Json(Action<Utf8JsonWriter> write)
    {
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
