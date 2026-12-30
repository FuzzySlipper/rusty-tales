using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;

namespace RustyTales.Tests;

/// <summary>Shared module Style Profile (source/style.json): validation, bundle exclusion, CLI commands, and first-party art modules.</summary>
public sealed class StyleProfileTests
{
    [Fact]
    public void StyleProfileStaysExcludedFromRuntimeIdentityAndModuleLoading()
    {
        using TempModules modules = new();
        string art = modules.Module("art", "assets");
        File.WriteAllText(Path.Combine(art, BundleExclusions.FileName), BundleExclusions.Standard);
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(art, "wall.png"));
        modules.Write("art/wall.json", """{ "type": "asset", "id": "wall", "media": "image", "file": "wall.png" }""");

        ModuleSet before = ModuleLoader.Load(art, []);
        Assert.Empty(before.Diagnostics);
        string contentBefore = KeptContent.Of(before.Root!.Source);

        StringWriter initOut = new();
        Assert.Equal(0, TalesCli.Run(["style", "init", art, "--sampling", "linear", "--json"], initOut, modules.Root));
        using (JsonDocument doc = JsonDocument.Parse(initOut.ToString()))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("linear", doc.RootElement.GetProperty("style").GetProperty("sampling").GetString());
        }

        // source/style.json must never be loaded as a runtime definition or change module content identity.
        ModuleSet after = ModuleLoader.Load(art, []);
        Assert.Empty(after.Diagnostics);
        Assert.Equal(contentBefore, KeptContent.Of(after.Root!.Source));
        Assert.Single(after.Rules!.OfType(Core.Definitions.DefinitionTypes.Asset));
    }

    [Fact]
    public void InvalidStyleProfilesReportLocatedDiagnostics()
    {
        using TempModules modules = new();
        string art = modules.Module("art", "assets");
        modules.Write("art/source/style.json", """
            {
              "format": 2,
              "id": "Bad_Id",
              "title": "",
              "sampling": "cubic",
              "extra": true,
              "texel_density": { "wall_px": 0 },
              "pixelation": { "dither": "sparkles", "outline": "neon" },
              "palette": {
                "colors": { "bad": "red" },
                "ramps": { "short": ["#fff"], "bad_stop": ["#fff", "nope"] }
              },
              "lighting": { "temperature": "lava", "ambient_range": [0.8, 0.2] },
              "generation": { "denoise": 1.5, "size": 8, "loras": [ { "name": "", "strength": "high" } ] },
              "references": [ { "path": "walls/missing.png", "role": "maybe" } ]
            }
            """);

        StyleProfileResult result = StyleProfileReader.Load(art);
        Assert.True(result.Found);
        Assert.False(result.IsValid);
        Assert.Null(result.Profile);

        var actual = result.Diagnostics.Select(d => (d.Rule, d.JsonPath!)).Order().ToList();
        Assert.Contains(("style.format", "$.format"), actual);
        Assert.Contains(("style.id", "$.id"), actual);
        Assert.Contains(("style.field-type", "$.title"), actual);
        Assert.Contains(("style.sampling", "$.sampling"), actual);
        Assert.Contains(("style.unknown-field", "$.extra"), actual);
        Assert.Contains(("style.range", "$.texel_density.wall_px"), actual);
        Assert.Contains(("style.field-value", "$.pixelation.dither"), actual);
        Assert.Contains(("style.field-value", "$.pixelation.outline"), actual);
        Assert.Contains(("style.color", "$.palette.colors.bad"), actual);
        Assert.Contains(("style.ramp", "$.palette.ramps.short"), actual);
        Assert.Contains(("style.color", "$.palette.ramps.bad_stop[1]"), actual);
        Assert.Contains(("style.field-value", "$.lighting.temperature"), actual);
        Assert.Contains(("style.range", "$.lighting.ambient_range"), actual);
        Assert.Contains(("style.range", "$.generation.denoise"), actual);
        Assert.Contains(("style.range", "$.generation.size"), actual);
        Assert.Contains(("style.field-required", "$.generation.loras[0].name"), actual);
        Assert.Contains(("style.field-required", "$.generation.loras[0].strength"), actual);
        Assert.Contains(("style.reference", "$.references[0].path"), actual);
        Assert.Contains(("style.field-value", "$.references[0].role"), actual);

        // ModuleGraph surfaces invalid source/style.json as warnings without failing module load.
        ModuleSet set = ModuleLoader.Load(art, []);
        Assert.Empty(set.Diagnostics);
        ModuleGraph graph = ModuleGraphBuilder.Build(set);
        Assert.NotNull(graph.Styles);
        Assert.Empty(graph.Styles!);
        Assert.Contains(graph.Issues, issue => issue.Severity == "warning" && issue.Code == "style.format");
    }

    [Fact]
    public void StyleCliCommandsValidateReportDriftAdvisoriesAndExposeSchema()
    {
        using TempModules modules = new();
        string art = modules.Module("art", "assets");
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(art, "a.png"));
        modules.Write("art/pixel.json", """{ "type": "asset", "id": "pixel", "media": "image", "file": "a.png" }""");
        modules.Write("art/smooth.json", """{ "type": "asset", "id": "smooth", "media": "image", "file": "a.png", "sampling": "linear" }""");

        Assert.Equal(0, TalesCli.Run(["style", "init", art, "--id", "painted", "--title", "Painted", "--sampling", "linear"], new StringWriter(), modules.Root));

        StringWriter showJson = new();
        Assert.Equal(0, TalesCli.Run(["style", "show", art, "--json"], showJson, modules.Root));
        using (JsonDocument doc = JsonDocument.Parse(showJson.ToString()))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("painted", doc.RootElement.GetProperty("style").GetProperty("id").GetString());
        }

        // Validate succeeds and reports a non-fatal sampling-drift advisory for art:pixel (nearest vs style linear).
        StringWriter valJson = new();
        Assert.Equal(0, TalesCli.Run(["style", "validate", art, "--json"], valJson, modules.Root));
        using (JsonDocument doc = JsonDocument.Parse(valJson.ToString()))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            JsonElement advisory = Assert.Single(doc.RootElement.GetProperty("advisories").EnumerateArray());
            Assert.Equal("style.sampling-drift", advisory.GetProperty("rule").GetString());
            Assert.Equal("art:pixel", advisory.GetProperty("assetId").GetString());
        }

        // Schema topic documents source/style.json in text and JSON.
        StringWriter schemaText = new();
        Assert.Equal(0, TalesCli.Run(["schema", "style"], schemaText, Rules.RepositoryRoot));
        Assert.Contains("source/style.json", schemaText.ToString(), StringComparison.Ordinal);

        StringWriter schemaJson = new();
        Assert.Equal(0, TalesCli.Run(["schema", "style", "--json"], schemaJson, Rules.RepositoryRoot));
        using (JsonDocument doc = JsonDocument.Parse(schemaJson.ToString()))
        {
            Assert.Equal("source/style.json", doc.RootElement.GetProperty("path").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("examples").GetArrayLength());
        }
    }

    [OptionalSiblingRepoFact("tales-shorts", "modules/wizardry-art/source/style.json")]
    public void FirstPartyArtModulesHaveValidContrastingStyleProfiles()
    {
        (string ModuleId, string ExpectedSampling, bool ExpectedPixelArt)[] expected =
        [
            ("wizardry-art", "linear", false),
            ("jrpg-art", "nearest", true),
            ("placeholder-art", "nearest", true),
        ];

        foreach ((string moduleId, string sampling, bool pixelArt) in expected)
        {
            string moduleDir = Path.Combine(Rules.TalesShortsModulesRoot, moduleId);
            StyleProfileResult result = StyleProfileReader.Load(moduleDir);
            Assert.True(result.Found, $"{moduleId} should have source/style.json");
            Assert.Empty(result.Diagnostics);
            Assert.NotNull(result.Profile);
            Assert.Equal(sampling, result.Profile!.Sampling);
            Assert.Equal(pixelArt, result.Profile.Pixelation?.PixelArt);

            // Module itself still validates cleanly and surfaces its style profile in ModuleGraph.
            ModuleSet set = ModuleLoader.Load(moduleDir, [Path.Combine(Rules.RepositoryRoot, "modules")]);
            Assert.Empty(set.Diagnostics);
            Assert.True(set.Root!.Source.Excludes(StyleProfileReader.RelativePath));
            ModuleGraph graph = ModuleGraphBuilder.Build(set);
            Assert.Contains(graph.Styles!, s => s.Module == moduleId && s.Profile.Id == result.Profile.Id);
        }
    }
}
