using System.Numerics;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Scene;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// The terrain area renderer's data: test-terrain's Barrow Downs, its ground
/// stood on through the spatial world, walked to the barrow over its grid,
/// the checks on a terrain block, and the directional stills figure's views.
/// </summary>
public sealed class TerrainAreaTests
{
    private static readonly string ModulesRoot = Path.Combine(Rules.RepositoryRoot, "modules");
    private static readonly string Vale = Path.Combine(Rules.FixturesRoot, "test-terrain");

    [Fact]
    public void TheDownsGroundIsTheSpatialWorldsAndTheGridStillDecidesTheWalk()
    {
        ModuleSet set = ModuleLoader.Load(Vale, Rules.TestSearchPaths);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        List<Character> party = [];
        foreach (string name in new[] { "Ada", "Brom" })
        {
            List<ModuleDiagnostic> problems = [];
            Character? hero = CharacterMaker.Build(
                rules,
                Character.StampsOf(set),
                new CharacterBuildSpec(name, Race: "classic:human", Classes: ["classic:fighter"]),
                new DiceRoller(DeterministicRandom.Shared, DeterministicRandom.Shared.CreateScoped(11, "test.hero")),
                problems);
            Assert.True(hero is not null, string.Join(Environment.NewLine, problems.Select(problem => problem.Message)));
            party.Add(hero!);
        }

        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, party, 7));
        runner.Begin(DeterministicRandom.Shared);
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "test-terrain:enter_downs", out _)!, DeterministicRandom.Shared);
        Definition downs = runner.State.Area;
        Assert.Equal("test-terrain:downs", downs.QualifiedId);
        Assert.Equal((1, 4), (runner.State.X, runner.State.Y));

        // The height map was decoded as the module loaded: the Game can't read its modules afterwards.
        Assert.Contains(rules.Find(DefinitionTypes.Asset, "test-terrain:downs_heights", out _)!, rules.ModuleRules.MapImages.Keys);
        AreaTerrain terrain = AreaTerrain.Read(rules, downs, 12, 8);
        Assert.Equal(5, terrain.CellSize);
        Assert.Equal((121, 81), (terrain.SamplesX, terrain.SamplesZ));
        Assert.Equal(["grass", "earth", "rock"], terrain.Grounds.Select(ground => ground.Id));
        Assert.Equal(1, terrain.GroundIndexAt(7.5, 22.5));
        Assert.Equal(1UL << 2, terrain.Vegetation.Single(growth => growth.Id == "pines").Grounds);

        // A cell's centre stands on the terrain's height there, in cells; between cells the ground runs on smoothly.
        double road = runner.Grid.GroundAt(downs, 1, 4);
        Assert.Equal(terrain.HeightAt(7.5, 22.5) / 5, road, 6);
        Assert.Equal(terrain.HeightAt(10, 22.5) / 5, runner.Grid.GroundAt(downs, 1.5, 4), 6);
        double mound = runner.Grid.GroundAt(downs, 10, 2);
        Assert.True(mound > road + 0.5, $"The barrow mound ({mound} cells) stands above the road ({road}).");

        // The walk is the map's: along the road and into the barrow, the ground changing nothing.
        foreach (string command in new[] { "forward", "forward", "forward", "forward", "forward", "forward", "forward", "forward", "left", "forward", "right", "forward" })
        {
            Assert.DoesNotContain(runner.Execute(command, DeterministicRandom.Shared), fact => fact is RefusedFact);
        }

        Assert.Equal("test-terrain:barrow", runner.State.Area.QualifiedId);
        Assert.Equal(0, runner.Grid.GroundAt(runner.State.Area, 1, 0));
    }

    [Theory]
    [InlineData("\"renderer\": \"terrain\",", "", "$.terrain")]
    [InlineData("\"surface\": \"earth\"", "\"surface\": \"mud\"", "$.terrain.grounds[1].surface")]
    [InlineData("\"key\": \"#8a6a3a\"", "\"key\": \"brown\"", "$.terrain.grounds[1].key")]
    [InlineData(", \"key\": \"#8c8c8c\"", "", "$.terrain.grounds[2]")]
    [InlineData("\"low\": 0, \"high\": 16", "\"low\": 20, \"high\": 16", "$.terrain.heights.high")]
    [InlineData("\"grounds\": [\"rock\"]", "\"grounds\": [\"scree\"]", "$.terrain.vegetation[2].grounds[0]")]
    [InlineData("\"scale\": [0.7, 1.3]", "\"scale\": [1.3, 0.7]", "$.terrain.vegetation[0].scale")]
    [InlineData("{ \"at\": [11.3, 7.2] }", "{ \"at\": [13, 7.2] }", "$.terrain.vegetation[2].placed[1].at")]
    [InlineData("\"sharpness\": 3", "\"sharpness\": 0.5", "$.terrain.sharpness")]
    [InlineData("\"cell_size\": 5,", "\"cell_size\": 5, \"size\": [10, 8],", "$.terrain.vegetation[2].placed[1].at")]
    [InlineData("\"cell_size\": 5,", "\"cell_size\": 5, \"size\": [0, 8],", "$.terrain.size")]
    public void ABadTerrainBlockNamesItsPath(string find, string replace, string path)
    {
        using TempModules scratch = new();
        string copy = CopyVale(scratch);
        string world = Path.Combine(copy, "world.json");
        string text = File.ReadAllText(world);
        Assert.Contains(find, text, StringComparison.Ordinal);
        File.WriteAllText(world, text.Replace(find, replace, StringComparison.Ordinal));

        ModuleSet set = ModuleLoader.Load(copy, Rules.TestSearchPaths);
        Assert.True(
            set.Diagnostics.Any(d => d.Rule == "area.terrain" && d.JsonPath!.EndsWith(path[1..], StringComparison.Ordinal)),
            $"Expected area.terrain at {path}; got:{Environment.NewLine}{string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}"))}");
    }

    [Theory]
    [InlineData("\"views\": 8", "\"views\": 3", "$.figure.views")]
    [InlineData("\"frame_size\": [256, 384]", "\"frame_size\": [256, 384], \"frame_count\": 6", "$.figure.views")]
    [InlineData("\"directional_stills\"", "\"rigged_glb\"", "$.figure")]
    public void ADirectionalStillsSheetHoldsWholePosesOfItsViews(string find, string replace, string path)
    {
        using TempModules scratch = new();
        string copy = CopyVale(scratch);
        string assets = Path.Combine(copy, "terrain.json");
        string text = File.ReadAllText(assets);
        Assert.Contains(find, text, StringComparison.Ordinal);
        File.WriteAllText(assets, text.Replace(find, replace, StringComparison.Ordinal));

        ModuleSet set = ModuleLoader.Load(copy, Rules.TestSearchPaths);
        Assert.True(
            set.Diagnostics.Any(d => d.Rule == "asset.figure" && d.JsonPath!.EndsWith(path[1..], StringComparison.Ordinal)),
            $"Expected asset.figure at {path}; got:{Environment.NewLine}{string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}"))}");
    }

    [Fact]
    public void AFigureShowsTheViewFromWhereTheCameraStands()
    {
        // A figure facing south (yaw 0, along +Z) at the origin, 8 views: front from the south, its right side (view 2) from the west.
        Vector3 ground = Vector3.Zero;
        Assert.Equal(0, DirectionalStillsFigure.ViewOf(new Vector3(0, 1, 5), ground, 0, 8));
        Assert.Equal(1, DirectionalStillsFigure.ViewOf(new Vector3(-3, 1, 3), ground, 0, 8));
        Assert.Equal(2, DirectionalStillsFigure.ViewOf(new Vector3(-5, 1, 0), ground, 0, 8));
        Assert.Equal(4, DirectionalStillsFigure.ViewOf(new Vector3(0, 1, -5), ground, 0, 8));
        Assert.Equal(6, DirectionalStillsFigure.ViewOf(new Vector3(5, 1, 0), ground, 0, 8));

        // Turned to face east, the camera south of it sees its right side; a view rounds to the nearest.
        Assert.Equal(2, DirectionalStillsFigure.ViewOf(new Vector3(0, 1, 5), ground, MathF.PI / 2, 8));
        Assert.Equal(0, DirectionalStillsFigure.ViewOf(new Vector3(-1, 1, 5), ground, 0, 8));
        Assert.Equal(1, DirectionalStillsFigure.ViewOf(new Vector3(-5, 1, 0), ground, 0, 4));
        Assert.Equal(0, DirectionalStillsFigure.ViewOf(new Vector3(-5, 1, 0), ground, 0, 1));
    }

    [Fact]
    public void ContinuousWorldYawMatchesCardinalDirectionalStillsFrontView()
    {
        Vector3 ground = Vector3.Zero;
        // Continuous compass yaw: 0° = North (-Z), 90° = East (+X), 180° = South (+Z), 270° = West (-X).
        // When the camera stands directly in front of the body, DirectionalStillsFigure.ViewOf must return 0 (front).
        Assert.Equal(0, DirectionalStillsFigure.ViewOf(new Vector3(0, 1, -5), ground, TacticalFigures.WorldYaw(0), 8));
        Assert.Equal(0, DirectionalStillsFigure.ViewOf(new Vector3(5, 1, 0), ground, TacticalFigures.WorldYaw(90), 8));
        Assert.Equal(0, DirectionalStillsFigure.ViewOf(new Vector3(0, 1, 5), ground, TacticalFigures.WorldYaw(180), 8));
        Assert.Equal(0, DirectionalStillsFigure.ViewOf(new Vector3(-5, 1, 0), ground, TacticalFigures.WorldYaw(270), 8));

        // And standing directly behind each cardinal returns view 4 (back).
        Assert.Equal(4, DirectionalStillsFigure.ViewOf(new Vector3(0, 1, 5), ground, TacticalFigures.WorldYaw(0), 8));
        Assert.Equal(4, DirectionalStillsFigure.ViewOf(new Vector3(-5, 1, 0), ground, TacticalFigures.WorldYaw(90), 8));
        Assert.Equal(4, DirectionalStillsFigure.ViewOf(new Vector3(0, 1, -5), ground, TacticalFigures.WorldYaw(180), 8));
        Assert.Equal(4, DirectionalStillsFigure.ViewOf(new Vector3(5, 1, 0), ground, TacticalFigures.WorldYaw(270), 8));
    }

    /// <summary>A copy of test-terrain to break, without its source folder.</summary>
    private static string CopyVale(TempModules scratch)
    {
        string copy = Path.Combine(scratch.Root, "test-terrain");
        foreach (string file in Directory.GetFiles(Vale, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(Vale, file);
            if (relative.StartsWith("source", StringComparison.Ordinal))
            {
                continue;
            }

            string target = Path.Combine(copy, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        return copy;
    }
}
