using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Scene;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// The voxels area renderer's data: wizardry-delve's Sunken Ossuary built from
/// its map and voxel profiles, played headless, and the checks on a voxels block.
/// </summary>
public sealed class VoxelAreaTests
{
    private static readonly string ModulesRoot = Path.Combine(Rules.RepositoryRoot, "modules");
    private static readonly string Delve = Path.Combine(ModulesRoot, "wizardry-delve");

    [Fact]
    public void TheOssuaryPlaysHeadlesslyOverItsLogicalGrid()
    {
        Golden.Verify("wizardry-delve-ossuary.txt", CliTranscript.Run(Rules.RepositoryRoot,
            ["map", "render", "ossuary", "--module", Delve, "--modules", ModulesRoot],
            ["play", "--campaign", Delve, "--modules", ModulesRoot, "--seed", "7", "--fail-on-refusal",
                "--script", CampaignTests.Script("ossuary.script")]));
    }

    [Fact]
    public void TheOssuaryBuildsItsVoxelsFromItsMapAndProfiles()
    {
        ModuleSet set = ModuleLoader.Load(Delve, [ModulesRoot]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 7));
        runner.Begin(DeterministicRandom.Shared);
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "wizardry-delve:descend_ossuary", out _)!, DeterministicRandom.Shared);
        Definition area = runner.State.Area;
        Assert.Equal("wizardry-delve:ossuary", area.QualifiedId);

        // The places below are in the voxels the area is written in, each of them four a side.
        const int Detail = 4;
        AreaMap map = runner.Grid.PlayerMap(area);
        AreaVoxels voxels = AreaVoxels.Read(area, "wizardry-art:catacomb_surfaces", map.Width, map.Height);
        Assert.Equal(8 * Detail, voxels.Resolution);
        Assert.Equal(0.5f, voxels.EyeHeightInCells);
        Assert.Equal(0f, voxels.GroundAt(0.5f, 1.5f));
        Assert.Equal(3f / 8, voxels.GroundAt(3.5f, 1.5f));
        Assert.Equal(1.5f / 8, voxels.GroundAt(2.5f, 1.5f), 4);
        Assert.True(voxels.GroundAt(2.9f, 1.5f) > voxels.GroundAt(2.1f, 1.5f), "The west ramp rises east.");

        Dictionary<(int X, int Y, int Z), VoxelBlock> built = VoxelArchitecture.Build(voxels, map, runner.Grid.Map(area), sky: false);
        VoxelBlock? Of(Dictionary<(int X, int Y, int Z), VoxelBlock> from, int x, int y, int z) =>
            from.TryGetValue(((x * Detail) + 1, y * Detail, (z * Detail) + 1), out VoxelBlock block) ? block : null;

        // The bone gate on cell (5, 1)'s east edge builds an open static arch (lintel at y >= door_height)
        // in the static voxel world, while DoorsOf exposes the closed animated door slab separately (#11874).
        (int X, int Z) gate = ((6 * 8) - 1, (1 * 8) + 4);
        Assert.Null(Of(built, gate.X, 0, gate.Z));
        Assert.Null(Of(built, gate.X, 5, gate.Z));
        Assert.Equal(new VoxelBlock("stone"), Of(built, gate.X, 6, gate.Z));
        VoxelDoorSpec closedGate = Assert.Single(
            VoxelArchitecture.DoorsOf(voxels, map, runner.Grid.Map(area), area, runner.State),
            d => d.Edge == new AreaEdge(5, 1, Facing.East).Canonical);
        Assert.False(closedGate.IsOpen);

        // Solid rock fills its cell to the roof; the corridor's ceiling is at 9 and the hall's at 14.
        Assert.Equal(new VoxelBlock("stone"), Of(built, 3, 4, 3));
        Assert.Equal(new VoxelBlock("stone", Bottom: "vault"), Of(built, 4, 9, 12));
        Assert.Null(Of(built, 4, 8, 12));
        Assert.Equal(new VoxelBlock("stone", Bottom: "vault"), Of(built, (3 * 8) + 4, 14, 12));
        Assert.Null(Of(built, (3 * 8) + 4, 13, 12));

        // The dais floor is raised three voxels and wears bone; the diagonal at (2, 0) is open to the south-east.
        Assert.Equal(new VoxelBlock("stone", Top: "bone"), Of(built, (3 * 8) + 4, 2, 12));
        Assert.Null(Of(built, (3 * 8) + 4, 3, 12));
        Assert.Equal(new VoxelBlock("stone"), Of(built, (2 * 8) + 1, 4, 1));
        Assert.Null(Of(built, (2 * 8) + 6, 4, 6));

        // Opened, the static voxel arch is unchanged and DoorsOf reports the slab as open.
        runner.State.OpenedDoors.Add(runner.State.EdgeKey(area, new AreaEdge(5, 1, Facing.East)));
        Dictionary<(int X, int Y, int Z), VoxelBlock> opened = VoxelArchitecture.Build(voxels, runner.Grid.PlayerMap(area), runner.Grid.Map(area), sky: false);
        Assert.Null(Of(opened, gate.X, 0, gate.Z));
        Assert.Equal(new VoxelBlock("stone"), Of(opened, gate.X, 6, gate.Z));
        VoxelDoorSpec openGate = Assert.Single(
            VoxelArchitecture.DoorsOf(voxels, runner.Grid.PlayerMap(area), runner.Grid.Map(area), area, runner.State),
            d => d.Edge == new AreaEdge(5, 1, Facing.East).Canonical);
        Assert.True(openGate.IsOpen);
    }

    /// <summary>The crypt's timber and graves, by the rules of its kit: which piece lies where on which wall.</summary>
    [Fact]
    public void TheOssuaryWearsItsKit()
    {
        RuleSet rules = ModuleLoader.Load(Delve, [ModulesRoot]).Rules!;
        VoxelDressing dressing = VoxelDressing.Read(rules, (Definition)rules.Find(DefinitionTypes.Area, "wizardry-delve:ossuary", out _)!)!;
        List<string> lines = [];
        foreach (IGrouping<VoxelWall?, VoxelLaid> on in dressing.Laid.GroupBy(piece => piece.Wall))
        {
            lines.Add(on.Key is VoxelWall wall
                ? $"{Facings.Name(wall.Side)} wall from [{wall.X}, {wall.Y}], {wall.Length} by {wall.Height} voxels, {wall.Style!.Id}"
                : "floors and ceilings");
            lines.AddRange(on.GroupBy(piece => piece.Piece.Id, piece => on.Key is null ? $"[{piece.Face.Corner.X / 32}, {piece.Face.Corner.Z / 32}]" : $"{piece.Left}/{piece.Low}")
                .Select(places => $"  {places.Key} at {string.Join(", ", places)}"));
        }

        Golden.Verify("wizardry-delve-ossuary-dressing.txt", string.Join("\n", lines) + "\n");
    }

    [Theory]
    [InlineData("\"walls\": \"stone\"", "\"walls\": \"marble\"", "$.voxels.walls")]
    [InlineData("\"##aub##\",", "", "$.voxels.cells")]
    [InlineData("\"##aub##\"", "\"##aXb##\"", "$.voxels.cells[0]")]
    [InlineData("\"..euw..\"", "\"#.euw..\"", "$.voxels.cells[1]")]
    [InlineData("\"shape\": \"slope\", \"rises\": \"east\", ", "\"shape\": \"slope\", ", "$.voxels.profiles['e']")]
    [InlineData("\"u\": { \"floor\": 3,", "\"u\": { \"floor\": 14,", "$.voxels.profiles['u']")]
    [InlineData("\"eye_height\": 1.5,", "\"eye_height\": 4,", "$.voxels.eye_height")]
    [InlineData("\"renderer\": \"voxels\",", "", "$.voxels")]
    public void ABadVoxelsBlockNamesItsPath(string find, string replace, string path)
    {
        using TempModules scratch = new();
        string copy = Path.Combine(scratch.Root, "wizardry-delve");
        Directory.CreateDirectory(copy);
        foreach (string file in Directory.GetFiles(Delve))
        {
            File.Copy(file, Path.Combine(copy, Path.GetFileName(file)));
        }

        string areas = Path.Combine(copy, "areas.json");
        string text = File.ReadAllText(areas);
        Assert.Contains(find, text, StringComparison.Ordinal);
        File.WriteAllText(areas, text.Replace(find, replace, StringComparison.Ordinal));

        ModuleSet set = ModuleLoader.Load(copy, [ModulesRoot]);
        Assert.True(
            set.Diagnostics.Any(d => d.Rule == "area.voxels" && d.JsonPath!.EndsWith(path[1..], StringComparison.Ordinal)),
            $"Expected area.voxels at {path}; got:{Environment.NewLine}{string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}"))}");
    }
}
