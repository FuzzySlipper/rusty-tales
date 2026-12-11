using RustyTales.Core.Campaigns;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using Xunit;

namespace RustyTales.Tests;

/// <summary>An area's authored sun, carried light and night sky, a campaign's rendering, and the checks on each.</summary>
public sealed class AuthoredLightingTests
{
    private const string Meadow = "\"name\": \"South Meadow\",";

    private const string Lit = """
        "name": "South Meadow",
                        "lighting": {
                          "ambient": "0.8",
                          "sun": { "time": "campaign.steps + 12", "color": "#fff0d0", "intensity": "1.4", "shadows": true },
                          "carried": { "color": "#ffb060", "intensity": 2.5, "range": 6, "decay": 2, "shadows": true, "when": "campaign.var.time_of_day == 'night'" }
                        },
        """;

    private const string Campaign = "\"name\": \"Sky Sector Trial\",";

    private const string Rendering = """
        "name": "Sky Sector Trial",
                        "rendering": { "shadows": true, "shadow_budget": 8, "ambient_occlusion": "screen_space", "cursor": "confined" },
        """;

    [Fact]
    public void AnAreaSunFollowsTheHourAndTheCarriedLightItsGuard()
    {
        using TempModules scratch = new();
        OutdoorSectorsAndRestBuffsTests.WriteOutdoorFixture(scratch.Root);
        Edit(scratch.Root, text => text
            .Replace(Meadow, Lit, StringComparison.Ordinal)
            .Replace("\"horizon\": \"#c8e4ff\",", "\"horizon\": \"#c8e4ff\", \"night\": { \"color\": \"#0a1030\" }, \"light\": 0.5,", StringComparison.Ordinal)
            .Replace(Campaign, Rendering, StringComparison.Ordinal));
        ModuleSet set = Load(scratch.Root);
        Assert.True(set.IsValid, Problems(set));
        CampaignRunner runner = OutdoorSectorsAndRestBuffsTests.Start(set);

        AreaLighting noon = runner.Lighting.EvaluateLighting(runner.State.Area);
        AreaSun sun = Assert.IsType<AreaSun>(noon.Sun);
        Assert.True(sun.Up);
        Assert.InRange(sun.Elevation, 0.99f, 1.0f);
        Assert.True(sun.DirectionY < -0.9f, "At noon the sun shines down.");
        Assert.True(sun.Shadows);
        Assert.Equal(1.4f, sun.Intensity);

        AreaCarriedLight carried = Assert.IsType<AreaCarriedLight>(noon.Carried);
        Assert.Equal(false, carried.Lit);
        Assert.Equal(6f, carried.Range);
        Assert.True(carried.Shadows);

        AreaSky sky = runner.Lighting.EvaluateSky(runner.State.Area);
        Assert.Equal("#0a1030", sky.NightColor);
        Assert.Equal(0.5f, sky.Light);

        // At 21 the sun is down; the guard lights the carried light at night.
        Edit(scratch.Root, text => text
            .Replace("campaign.steps + 12", "campaign.steps + 21", StringComparison.Ordinal)
            .Replace("\"initial\": \"'day'\"", "\"initial\": \"'night'\"", StringComparison.Ordinal));
        CampaignRunner night = OutdoorSectorsAndRestBuffsTests.Start(Load(scratch.Root));
        AreaLighting late = night.Lighting.EvaluateLighting(night.State.Area);
        Assert.False(late.Sun!.Up);
        Assert.Equal(true, late.Carried!.Lit);

        // Morning: up in the east, so its light travels west (-x).
        Edit(scratch.Root, text => text.Replace("campaign.steps + 21", "campaign.steps + 8", StringComparison.Ordinal));
        CampaignRunner morning = OutdoorSectorsAndRestBuffsTests.Start(Load(scratch.Root));
        AreaSun early = morning.Lighting.EvaluateLighting(morning.State.Area).Sun!;
        Assert.True(early.Up);
        Assert.True(early.DirectionX < 0);
        Assert.InRange(early.Elevation, 0.4f, 0.6f);
    }

    [Theory]
    [InlineData("\"sun\": { \"time\": \"12\", \"direction\": [0, -1, 0] }", "area.lighting", "$.lighting.sun")]
    [InlineData("\"sun\": { \"color\": \"#fff\" }", "area.lighting", "$.lighting.sun")]
    [InlineData("\"sun\": { \"direction\": [0, 0, 0] }", "area.lighting", "$.lighting.sun.direction")]
    [InlineData("\"sun\": { \"time\": \"12\", \"color\": \"#ffffff80\" }", "area.lighting", "$.lighting.sun.color")]
    [InlineData("\"carried\": { \"range\": 0 }", "area.lighting", "$.lighting.carried.range")]
    [InlineData("\"carried\": { \"decay\": -1 }", "area.lighting", "$.lighting.carried.decay")]
    [InlineData("\"carried\": { \"color\": \"torch\" }", "area.lighting", "$.lighting.carried.color")]
    [InlineData("\"carried\": { \"shadows\": \"yes\" }", "definition.field-type", "$.lighting.carried.shadows")]
    public void ABadLightNamesItsPath(string light, string rule, string path)
    {
        using TempModules scratch = new();
        OutdoorSectorsAndRestBuffsTests.WriteOutdoorFixture(scratch.Root);
        Edit(scratch.Root, text => text.Replace(Meadow, $"{Meadow} \"lighting\": {{ \"ambient\": \"1\", {light} }},", StringComparison.Ordinal));
        AssertProblem(Load(scratch.Root), rule, path);
    }

    [Theory]
    [InlineData("\"sky\": {", "\"sky\": { \"night\": { \"color\": \"#000010\" },", "area.sky", "$.sky.night")]
    [InlineData("\"sky\": {", "\"sky\": { \"night\": {},", "area.sky", "$.sky.night")]
    [InlineData("\"color\": \"#5ca4e8\",", "", "area.sky", "$.sky")]
    [InlineData("\"sky\": {", "\"sky\": { \"light\": -1,", "area.sky", "$.sky.light")]
    [InlineData(Campaign, "\"name\": \"Sky Sector Trial\", \"rendering\": { \"shadow_budget\": -2 },", "campaign.rendering", "$.rendering.shadow_budget")]
    [InlineData(Campaign, "\"name\": \"Sky Sector Trial\", \"rendering\": { \"cursor\": \"locked\" },", "definition.field-value", "$.rendering.cursor")]
    [InlineData(Meadow, "\"name\": \"South Meadow\", \"atmosphere\": { \"fog\": { \"mode\": \"linear\", \"color\": \"grey\", \"start\": 2, \"end\": 9 } },", "area.atmosphere", "$.atmosphere.fog.color")]
    public void ABadSkyFogOrRenderingNamesItsPath(string find, string replace, string rule, string path)
    {
        using TempModules scratch = new();
        OutdoorSectorsAndRestBuffsTests.WriteOutdoorFixture(scratch.Root);
        Edit(scratch.Root, text => text.Replace(find, replace, StringComparison.Ordinal));
        AssertProblem(Load(scratch.Root), rule, path);
    }

    // Array files report a definition's index first: "$[13].sky.night" for "$.sky.night".
    private static void AssertProblem(ModuleSet set, string rule, string path)
    {
        Assert.False(set.IsValid);
        Assert.True(
            set.Diagnostics.Any(d => d.Rule == rule && d.JsonPath!.EndsWith(path[1..], StringComparison.Ordinal)),
            $"Expected {rule} at {path}; got:{Environment.NewLine}{Problems(set)}");
    }

    private static void Edit(string root, Func<string, string> change)
    {
        string file = Path.Combine(root, "sky-camp", "campaign.json");
        string before = File.ReadAllText(file);
        string after = change(before);
        Assert.NotEqual(before, after);
        File.WriteAllText(file, after);
    }

    private static ModuleSet Load(string root) => ModuleLoader.Load(Path.Combine(root, "sky-camp"), [root]);

    private static string Problems(ModuleSet set) => string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}"));
}
