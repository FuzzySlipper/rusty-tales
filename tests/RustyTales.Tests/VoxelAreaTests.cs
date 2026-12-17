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

        AreaMap map = runner.Grid.PlayerMap(area);
        AreaVoxels voxels = AreaVoxels.Read(area, "wizardry-art:catacomb_surfaces", map.Width, map.Height);
        Assert.Equal(8, voxels.Resolution);
        Assert.Equal(0.5f, voxels.EyeHeightInCells);
        Assert.Equal(0f, voxels.GroundAt(0.5f, 1.5f));
        Assert.Equal(3f / 8, voxels.GroundAt(3.5f, 1.5f));
        Assert.Equal(1.5f / 8, voxels.GroundAt(2.5f, 1.5f), 4);
        Assert.True(voxels.GroundAt(2.9f, 1.5f) > voxels.GroundAt(2.1f, 1.5f), "The west ramp rises east.");

        Dictionary<(int X, int Y, int Z), VoxelBlock> built = VoxelArchitecture.Build(voxels, map, runner.Grid.Map(area), sky: false);

        // The bone gate on cell (5, 1)'s east edge builds an open static arch (lintel at y >= door_height)
        // in the static voxel world, while DoorsOf exposes the closed animated door slab separately (#11874).
        (int X, int Z) gate = ((6 * 8) - 1, (1 * 8) + 4);
        Assert.False(built.ContainsKey((gate.X, 0, gate.Z)));
        Assert.False(built.ContainsKey((gate.X, 5, gate.Z)));
        Assert.Equal(new VoxelBlock("stone"), built[(gate.X, 6, gate.Z)]);
        VoxelDoorSpec closedGate = Assert.Single(
            VoxelArchitecture.DoorsOf(voxels, map, runner.Grid.Map(area), area, runner.State),
            d => d.Edge == new AreaEdge(5, 1, Facing.East).Canonical);
        Assert.False(closedGate.IsOpen);

        // Solid rock fills its cell to the roof; the corridor's ceiling is at 9 and the hall's at 14.
        Assert.Equal(new VoxelBlock("stone"), built[(3, 4, 3)]);
        Assert.Equal(new VoxelBlock("stone", Bottom: "vault"), built[(4, 9, 12)]);
        Assert.False(built.ContainsKey((4, 8, 12)));
        Assert.Equal(new VoxelBlock("stone", Bottom: "vault"), built[((3 * 8) + 4, 14, 12)]);
        Assert.False(built.ContainsKey(((3 * 8) + 4, 13, 12)));

        // The dais floor is raised three voxels and wears bone; the diagonal at (2, 0) is open to the south-east.
        Assert.Equal(new VoxelBlock("stone", Top: "bone"), built[((3 * 8) + 4, 2, 12)]);
        Assert.False(built.ContainsKey(((3 * 8) + 4, 3, 12)));
        Assert.Equal(new VoxelBlock("stone"), built[((2 * 8) + 1, 4, 1)]);
        Assert.False(built.ContainsKey(((2 * 8) + 6, 4, 6)));

        // Opened, the static voxel arch is unchanged and DoorsOf reports the slab as open.
        runner.State.OpenedDoors.Add(runner.State.EdgeKey(area, new AreaEdge(5, 1, Facing.East)));
        Dictionary<(int X, int Y, int Z), VoxelBlock> opened = VoxelArchitecture.Build(voxels, runner.Grid.PlayerMap(area), runner.Grid.Map(area), sky: false);
        Assert.False(opened.ContainsKey((gate.X, 0, gate.Z)));
        Assert.Equal(new VoxelBlock("stone"), opened[(gate.X, 6, gate.Z)]);
        VoxelDoorSpec openGate = Assert.Single(
            VoxelArchitecture.DoorsOf(voxels, runner.Grid.PlayerMap(area), runner.Grid.Map(area), area, runner.State),
            d => d.Edge == new AreaEdge(5, 1, Facing.East).Canonical);
        Assert.True(openGate.IsOpen);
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
