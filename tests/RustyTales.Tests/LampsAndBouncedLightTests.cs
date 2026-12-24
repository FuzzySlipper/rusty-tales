using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Lamps that shine one way and cast shadows, the light they throw back, an area's exposure and tone curve, and the
/// renderer options a campaign asks for (#12346): in a crypt drawn on edge walls with lamps placed by hand, and in a
/// voxel foundry whose generator hangs them under its ceilings.
/// </summary>
public sealed class LampsAndBouncedLightTests
{
    private const string CryptLamps = """
        [
          { "id": "lamp", "pos": [2.5, 0.5, 0.95], "color": "#ffebcf", "intensity": 8, "range": 5, "kind": "spot", "angle": 120, "softness": 0.8, "shadows": true, "shadow_size": 1024 },
          { "id": "window", "pos": [6.5, 0.1, 0.9], "intensity": 6, "range": 6, "kind": "spot", "aim": [0.5, 1, -0.5] },
          { "id": "ember", "pos": [10.5, 0.5, 0.2], "color": "#ff7733", "intensity": 1.5, "range": 3, "mode": "pulse" }
        ]
        """;

    private const string CryptLighting = """{ "ambient": "0.45", "tint": [{ "color": "#b4c2dc" }], "carried": { "when": "false" } }""";

    private const string Bounced = """{ "ambient": "0.45", "tint": [{ "color": "#b4c2dc" }], "carried": { "when": "false" }, "bounced": {}, "exposure": 1.6, "tone_mapping": "aces" }""";

    [Fact]
    public void ALightThatSaysNothingOfItsBeamIsTheEvenPointLightItWas()
    {
        LightBeam plain = LightBeam.Read(Json("""{ "id": "torch", "pos": [0, 0, 1] }"""));
        Assert.Equal(LightBeam.Plain, plain);
        Assert.Equal(("point", 0f, false), (plain.KindName, plain.Falloff, plain.CastsShadows));

        LightBeam spot = LightBeam.Read(Json("""{ "kind": "spot" }"""));
        Assert.Equal(new SpatialVec3(0, 0, -1), spot.TalesAim);
        Assert.Equal((90f, 0.5f, 2f, false), (spot.ConeAngle, spot.ConeSoftness, spot.Falloff, spot.CastsShadows));
        Assert.Equal(1f, LightBeam.Read(Json("""{ "kind": "spot", "decay": 1 }""")).Falloff);
    }

    [Fact]
    public void ASpotsShareOfLightIsInsideItsCone()
    {
        LightBeam down = LightBeam.Read(Json("""{ "kind": "spot", "angle": 90, "softness": 0.5 }"""));
        Assert.Equal(1.0, down.ShareToward(0, 0, -2), 6);
        Assert.Equal(0.0, down.ShareToward(0, 0, 2), 6);
        Assert.Equal(0.0, down.ShareToward(3, 0, -2), 6);
        Assert.InRange(down.ShareToward(1.4, 0, -2), 0.01, 0.99);
        Assert.Equal(1.0, LightBeam.Plain.ShareToward(3, 0, 2), 6);
    }

    [Theory]
    [InlineData("""{ "id": "a", "pos": [0, 0, 1], "aim": [1, 0, 0] }""", "$.lights[0].aim", "\"kind\": \"spot\"")]
    [InlineData("""{ "id": "a", "pos": [0, 0, 1], "kind": "point", "angle": 90 }""", "$.lights[0].angle", "\"kind\": \"spot\"")]
    [InlineData("""{ "id": "a", "pos": [0, 0, 1], "kind": "spot", "aim": [0, 0, 0] }""", "$.lights[0].aim", "straight down")]
    [InlineData("""{ "id": "a", "pos": [0, 0, 1], "kind": "spot", "angle": 200 }""", "$.lights[0].angle", "up to 180")]
    [InlineData("""{ "id": "a", "pos": [0, 0, 1], "kind": "spot", "softness": 1.5 }""", "$.lights[0].softness", "0 (a hard edge) to 1")]
    [InlineData("""{ "id": "a", "pos": [0, 0, 1], "decay": -1 }""", "$.lights[0].decay", "0 (none) or more")]
    [InlineData("""{ "id": "a", "pos": [0, 0, 1], "shadows": true, "shadow_size": 300 }""", "$.lights[0].shadow_size", "256, 512, 1024, 2048")]
    [InlineData("""{ "id": "a", "pos": [0, 0, 1], "kind": "cone" }""", "$.lights[0].kind", "point")]
    public void AMistakenLampNamesItsPathAndTheWayOut(string lamp, string path, string says)
    {
        using TempModules scratch = new();
        AssertProblem(ModuleLoader.Load(WriteCrypt(scratch, $"[{lamp}]"), [scratch.Root]), path, says);
    }

    [Fact]
    public void AScriptReadsALampBackTurnsItAndFindsItTurnedInALoadedSave()
    {
        using TempModules scratch = new();
        ModuleSet set = Valid(WriteCrypt(scratch, CryptLamps, script: """
            function tell(l) {
              return [l.id, l.kind, l.aim ? l.aim.join("/") : "-", l.angle, l.softness, l.decay, l.shadows, l.shadow_size].join(" ");
            }
            command("tell-lamps", function () { say(lights().map(tell).join("; ")); });
            command("tilt-lamp", function () {
              op({ op: "set_light", id: "lamp", aim: [0, 1, -1], angle: 60 });
              op({ op: "set_light", id: "ember", kind: "spot", shadows: true });
              const other = lights().filter(l => l.id === "window")[0];
              op({ op: "set_light", id: "copy", at: [1, 0], height: 0.9, kind: "spot", aim: other.aim, angle: other.angle });
            });
            command("mistake-lamp", function () { op({ op: "set_light", id: "copy", kind: "point" }); op({ op: "set_light", id: "copy", angle: 30 }); });
            """), scratch);
        CampaignRunner runner = Start(set);
        Assert.Equal(
            "lamp spot 0/0/-1 120 0.8 2 true 1024; window spot 0.5/1/-0.5 90 0.5 2 false ; ember point -   0 false ",
            Say(runner, "tell-lamps"));

        Say(runner, "tilt-lamp");
        const string turned = "lamp spot 0/1/-1 60 0.8 2 true 1024; window spot 0.5/1/-0.5 90 0.5 2 false ; ember spot 0/0/-1 90 0.5 2 true ; copy spot 0.5/1/-0.5 90 0.5 2 false ";
        Assert.Equal(turned, Say(runner, "tell-lamps"));
        AreaLight lamp = PlaceMeshDomain.ActiveLights(runner, runner.State.Area).Single(light => light.Id == "lamp");
        Assert.Equal(new Vector3(0, -1, 1), lamp.Aim);

        List<ModuleDiagnostic> problems = [];
        CampaignState loaded = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "save.json", set, problems)!;
        Assert.Empty(problems);
        Assert.Equal(turned, Say(new CampaignRunner(set.Rules!, loaded), "tell-lamps"));

        // A point light takes no angle, and a script is told so as an author is.
        ScriptFailedFact mistake = Assert.Single(runner.Execute("mistake-lamp", DeterministicRandom.Shared).OfType<ScriptFailedFact>());
        Assert.Contains("Only a spot takes angle", mistake.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ASpotLightsThePlaceItShinesOnForTheRulesToo()
    {
        // Both places are well inside the lamps' range; a cone of 60 degrees reaches the floor 1.3 cells around.
        using TempModules scratch = new();
        CampaignRunner runner = Start(Valid(WriteFoundry(scratch, angle: 60, script: """
            command("levels", function () { say([light_at(2.5, 2.5), light_at(4.5, 1.5)].map(level => level > 0.5 ? "lit" : "dark").join(" ")); });
            """), scratch));
        Assert.Equal("lit dark", Say(runner, "levels"));
    }

    [Fact]
    public void AGeneratorHangsItsLampsUnderTheCeilingOfTheirOwnCells()
    {
        using TempModules scratch = new();
        Definition works = Valid(WriteFoundry(scratch), scratch).Rules!.OfType(DefinitionTypes.Area).Single();
        JsonElement[] lamps = [.. works.Json.GetProperty("place_mesh").GetProperty("lights").EnumerateArray()];

        // 20 voxels of 8 to a cell in the hall, 28 over the vat; the floor's own height plays no part.
        Assert.Equal(["[2.5,2.5,2.25]", "[6.5,2.5,3.25]"], lamps.Select(lamp => lamp.GetProperty("pos").GetRawText()));
        Assert.All(lamps, lamp =>
        {
            Assert.Equal("spot", lamp.GetProperty("kind").GetString());
            Assert.Equal(150, lamp.GetProperty("angle").GetDouble());
            Assert.True(lamp.GetProperty("shadows").GetBoolean());
            Assert.False(lamp.TryGetProperty("mount", out _) || lamp.TryGetProperty("drop", out _));
        });

        // Edge walls stand one cell high, and a lamp hangs a tenth of that lower unless it says.
        using TempModules other = new();
        Definition vault = Valid(WriteFoundry(other, renderer: "edge_walls", drop: null), other).Rules!.OfType(DefinitionTypes.Area).Single();
        Assert.All(vault.Json.GetProperty("place_mesh").GetProperty("lights").EnumerateArray(), lamp => Assert.Equal(0.9, lamp.GetProperty("pos")[2].GetDouble()));
    }

    [Fact]
    public void AGeneratorsMistakenLampsAndProbesAreFoundWithoutRunningIt()
    {
        using TempModules scratch = new();
        ModuleSet set = ModuleLoader.Load(WriteFoundry(scratch, renderer: null, drop: -1, angle: 0, bounced: """{ "spacing": 9, "bounces": 5 }"""), [scratch.Root]);
        AssertProblem(set, "$.emit.lights.lamp.mount", "\"renderer\": \"voxels\" or \"edge_walls\"");
        AssertProblem(set, "$.emit.lights.lamp.drop", "0 or more");
        AssertProblem(set, "$.emit.lights.lamp.angle", "above 0");
        AssertProblem(set, "$.emit.area.lighting.bounced", "nothing says what box this \"place_mesh\" area fills");

        using TempModules other = new();
        set = ModuleLoader.Load(WriteFoundry(other, bounced: """{ "spacing": 9, "bounces": 5 }"""), [other.Root]);
        AssertProblem(set, "$.emit.area.lighting.bounced.spacing", "0.5 to 8");
        AssertProblem(set, "$.emit.area.lighting.bounced.bounces", "1 to 4");
    }

    [Fact]
    public void ATooFineSpacingIsToldTheOneThatFits()
    {
        using TempModules scratch = new();
        const string huge = """{ "ambient": "0.2", "bounced": { "spacing": 0.5 } }""";
        AssertProblem(
            ModuleLoader.Load(WriteCrypt(scratch, lighting: huge, cells: (600, 300)), [scratch.Root]),
            "$.lighting.bounced.spacing",
            "fill this area's 600 x 300 x 1 box with 3,627,045, and the Engine keeps at most 262,144, 512 along a side. Give a spacing of 1.45 or more.");

        using TempModules other = new();
        Valid(WriteCrypt(other, lighting: huge.Replace("0.5", "1.45", StringComparison.Ordinal), cells: (600, 300)), other);
    }

    [Theory]
    [InlineData("\"exposure\": 0", "$.lighting.exposure", "above 0")]
    [InlineData("\"tone_mapping\": \"filmic\"", "$.lighting.tone_mapping", "aces")]
    [InlineData("\"bounced\": { \"spacing\": 0.1 }", "$.lighting.bounced.spacing", "0.5 to 8")]
    public void AMistakenPictureNamesItsPath(string field, string path, string says)
    {
        using TempModules scratch = new();
        AssertProblem(ModuleLoader.Load(WriteCrypt(scratch, lighting: $$"""{ "ambient": "0.5", {{field}} }"""), [scratch.Root]), path, says);
    }

    [Theory]
    [InlineData("\"antialiasing\": \"fxaa\"", "$.rendering.antialiasing", "temporal")]
    [InlineData("\"ambient_occlusion_strength\": -1", "$.rendering.ambient_occlusion_strength", "0 (none) or more")]
    [InlineData("\"ambient_occlusion_radius\": 0", "$.rendering.ambient_occlusion_radius", "above 0")]
    public void AMistakenRendererOptionNamesItsPath(string option, string path, string says)
    {
        using TempModules scratch = new();
        AssertProblem(ModuleLoader.Load(WriteCrypt(scratch, rendering: $$"""{ {{option}} }"""), [scratch.Root]), path, says);
    }

    [Fact]
    public void ALampReachesTheEngineAsItIsWritten()
    {
        InCrypt(CryptLamps, CryptLighting, (stage, lights, runner) =>
        {
            stage.Show(lights, runner);
            Dictionary<string, LightDescriptor> sent = stage.Created();
            Assert.Equal(3, sent.Count);

            LightDescriptor lamp = sent["2.5"];
            Assert.Equal(LightKind.Spot, lamp.Kind);
            Assert.Equal(new Vector3(2.5f, 0.95f, 0.5f), lamp.Position);
            Assert.Equal(-Vector3.UnitY, lamp.Direction);
            Assert.Equal(float.DegreesToRadians(60), lamp.OuterAngleRadians, 5);
            Assert.Equal((0.8f, 2f, 1024u, LightShadowIntent.Requested), (lamp.Penumbra, lamp.Decay, lamp.ShadowResolution, lamp.ShadowIntent));

            LightDescriptor window = sent["6.5"];
            Assert.Equal(Vector3.Normalize(new Vector3(0.5f, -0.5f, 1f)), window.Direction);
            Assert.Equal((0u, LightShadowIntent.Disabled), (window.ShadowResolution, window.ShadowIntent));

            // A light that says nothing of its beam is what it always was.
            Assert.Equal(
                new LightDescriptor(LightKind.Point, sent["10.5"].Color, sent["10.5"].Intensity, true, new Vector3(10.5f, 0.2f, 0.5f), -Vector3.UnitY, true, 3f, 0f, 0f, 0f, LightShadowIntent.Disabled),
                sent["10.5"]);
        });
    }

    [Fact]
    public void AWalkPastARowOfLampsSendsNoneOfThemAgain()
    {
        InCrypt(CryptLamps.Replace(", \"mode\": \"pulse\"", "", StringComparison.Ordinal), CryptLighting, (stage, lights, runner) =>
        {
            stage.Show(lights, runner);
            stage.Forget();
            for (float x = 0.5f; x < 12; x += 0.25f)
            {
                lights.Carry(new Vector3(x, 0.5f, 0.5f), x);
            }

            // The scene is shown again too whenever something in the area changes.
            stage.Show(lights, runner);
            Assert.Empty(stage.Lights);

            // One lamp turned is one light sent, and one put out leaves the others alone.
            Say(runner, "tilt-lamp");
            stage.Show(lights, runner);
            LightDescriptor turned = Assert.Single(stage.Lights);
            Assert.Equal(Vector3.Normalize(new Vector3(0, -1, 1)), turned.Direction);
            stage.Forget();
            Say(runner, "douse-lamp");
            stage.Show(lights, runner);
            Assert.Empty(stage.Lights);
            Assert.Equal(["ember", "window"], lights.ActiveStationaryLights.Select(light => light.Id).Order());
        });
    }

    [Fact]
    public void AnAnimatedLampSendsOnlyItsBrightness()
    {
        InCrypt(CryptLamps, CryptLighting, (stage, lights, runner) =>
        {
            stage.Show(lights, runner);
            LightDescriptor first = stage.Created()["10.5"];
            stage.Forget();
            for (int step = 1; step <= 5; step++)
            {
                lights.Carry(new Vector3(0.5f, 0.5f, 0.5f), step * 0.1);
            }

            Assert.Equal(5, stage.Lights.Count);
            Assert.All(stage.Lights, sent => Assert.Equal(first with { Intensity = sent.Intensity }, sent));
            Assert.Equal(5, stage.Lights.Select(sent => sent.Intensity).Distinct().Count());
        });
    }

    [Theory]
    [InlineData(true, 60)]
    [InlineData(false, SceneLights.MaxUnclusteredLights)]
    public void EveryLampIsShownUnlessTheRendererGoesThroughThemAllAtEveryPixel(bool clustered, int shown)
    {
        InCrypt("[]", CryptLighting, (stage, lights, runner) =>
        {
            stage.Clustered = clustered;
            AreaLight[] row = [.. Enumerable.Range(0, 60).Select(i => new AreaLight($"lamp_{i}", new Vector3(i, 0.9f, 0.5f), "#ffffff", 5, 4) { Beam = new LightBeam("spot") })];
            stage.Show(lights, runner, row);
            Assert.Equal(shown, stage.Of(nameof(IGraphicsService.CreateLight)).Count);
            Assert.Contains(lights.ActiveStationaryLights, light => light.Id == "lamp_0");
            stage.Forget();

            // Along the row the nearest take the places of those left behind, and the rest stay as they are.
            lights.Carry(new Vector3(25, 0.5f, 0.5f));
            Assert.Equal(shown, lights.ActiveStationaryLights.Count);
            Assert.Equal(clustered, lights.ActiveStationaryLights.Any(light => light.Id == "lamp_0"));
            Assert.Equal(clustered ? 0 : 6, stage.Of(nameof(IGraphicsService.CreateLight)).Count);
            Assert.Empty(stage.Of(nameof(IGraphicsService.UpdateLight)));
        });
    }

    [Fact]
    public void BouncedLightFillsTheAreaPutsTheKeyLightOutAndGoesWithTheScene()
    {
        InCrypt(CryptLamps, Bounced, (stage, lights, runner) =>
        {
            stage.Forget();
            stage.Show(lights, runner);

            // 12 x 1 cells, one high, and a spacing more on every side; the Engine's y is up.
            IndirectLightRequest probes = Assert.IsType<IndirectLightRequest>(Assert.Single(stage.Of(nameof(ICameraViewService.SetIndirectLight))));
            Assert.Equal(new Vector3(6, 0.5f, 0.5f), probes.Center);
            Assert.Equal(new Vector3(6.5f, 1, 1), probes.Extent);
            Assert.Equal((0.5f, 3u, IndirectAmbient.Floor), (probes.Spacing, probes.Bounces, probes.Ambient));
            Assert.Equal(new ToneMappingRequest(ToneMappingOperator.AcesFilmic, 1.6f), stage.Of(nameof(ICameraViewService.SetToneMapping)).Last());

            Assert.False(stage.Lights.Last(light => light.Kind == LightKind.Directional).Enabled);
            LightDescriptor fill = stage.Lights.Last(light => light.Kind is LightKind.Ambient or LightKind.Hemisphere);
            Assert.Equal((LightKind.Ambient, 0.45f), (fill.Kind, fill.Intensity));
            Assert.Equal(0.456f, fill.Color.X, 3);
            Assert.Equal(0.539f, fill.Color.Y, 3);
            Assert.Equal(0.716f, fill.Color.Z, 3);

            // Shown again as it is, it is not baked again.
            stage.Forget();
            stage.Show(lights, runner);
            Assert.Empty(stage.Of(nameof(ICameraViewService.SetIndirectLight)));

            lights.ShowNeutral();
            Assert.Equal(default(IndirectLightRequest), Assert.Single(stage.Of(nameof(ICameraViewService.SetIndirectLight))));
            Assert.Equal(new ToneMappingRequest(ToneMappingOperator.None, 1f), stage.Of(nameof(ICameraViewService.SetToneMapping)).Last());
            Assert.True(stage.Lights.Last(light => light.Kind == LightKind.Directional).Enabled);
            Assert.Equal(LightKind.Hemisphere, stage.Lights.Last(light => light.Kind is LightKind.Ambient or LightKind.Hemisphere).Kind);
            Assert.Empty(lights.ActiveStationaryLights);
        });
    }

    [Fact]
    public void AnAreaWithNoneOfItIsLitAsBefore()
    {
        InCrypt("[]", CryptLighting, (stage, lights, runner) =>
        {
            stage.Forget();
            stage.Show(lights, runner);
            Assert.Empty(stage.Of(nameof(ICameraViewService.SetIndirectLight)));
            Assert.Equal(new ToneMappingRequest(ToneMappingOperator.None, 0.14f + (0.45f * 0.86f)), Assert.Single(stage.Of(nameof(ICameraViewService.SetToneMapping))));
            Assert.Contains(stage.Lights, light => light.Kind == LightKind.Hemisphere);
            Assert.True(stage.Lights.Last(light => light.Kind == LightKind.Directional).Enabled);
        });
    }

    [Fact]
    public void ACampaignsRendererOptionsGoBackToTheGamesOwnWithoutIt()
    {
        using TempModules scratch = new();
        Definition all = Campaign(scratch, "all", """{ "shadows": true, "shadow_budget": 24, "steady_sun_shadows": false, "ambient_occlusion": "screen_space", "ambient_occlusion_strength": 1, "ambient_occlusion_radius": 0.45, "antialiasing": "temporal" }""");
        Definition some = Campaign(scratch, "some", """{ "antialiasing": "off" }""");
        Definition someReloaded = Campaign(scratch, "some", """{ "shadows": true }""");
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            // The game's own project asks for occlusion of its own strength, and no campaign has been shown.
            RendererSettingsRequest own = engine.RendererSettings.Read().Requested with { AmbientOcclusionStrength = 0.8f, SteadySunShadows = true };
            engine.RendererSettings.Set(own);
            SceneIds ids = new();
            using SceneArt art = new(engine, new NoModules());
            using SceneLights lights = new(engine, ids, art);
            RendererSettingsRequest Asked(Definition? campaign)
            {
                lights.ShowCampaign(campaign);
                return engine.RendererSettings.Read().Requested;
            }

            Assert.Equal(own, Asked(null));
            Assert.Equal(
                own with
                {
                    Shadows = true,
                    ShadowBudget = 24,
                    SteadySunShadows = false,
                    AmbientOcclusion = AmbientOcclusionMode.ScreenSpace,
                    AmbientOcclusionStrength = 1f,
                    AmbientOcclusionRadius = 0.45f,
                    Antialiasing = Antialiasing.Temporal,
                },
                Asked(all));
            Assert.Equal(own with { Antialiasing = Antialiasing.Off }, Asked(some));
            Assert.Equal(own with { Shadows = true }, Asked(someReloaded));
            Assert.Equal(own, Asked(null));
        });

        static Definition Campaign(TempModules scratch, string id, string rendering) =>
            Valid(WriteCrypt(scratch, rendering: rendering, id: id), scratch).Rules!.OfType(DefinitionTypes.Campaign).Single();
    }

    /// <summary>Runs <paramref name="act"/> with a crypt's lights shown on an Engine whose calls are kept.</summary>
    private static void InCrypt(string lamps, string lighting, Action<Stage, SceneLights, CampaignRunner> act)
    {
        using TempModules scratch = new();
        ModuleSet set = Valid(WriteCrypt(scratch, lamps, lighting, script: """
            command("tilt-lamp", function () { op({ op: "set_light", id: "lamp", aim: [0, 1, -1] }); });
            command("douse-lamp", function () { op({ op: "set_light", id: "lamp", on: false }); });
            """), scratch);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(real =>
        {
            Stage stage = new(real, set);
            SceneIds ids = new();
            using SceneArt art = new(real, new NoModules());
            using SceneLights lights = new(stage.Engine, ids, art);
            act(stage, lights, Start(set));
        });
    }

    private static CampaignRunner Start(ModuleSet set)
    {
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 3));
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static string Say(CampaignRunner runner, string command)
    {
        List<PlayFact> facts = runner.Execute(command, DeterministicRandom.Shared);
        Assert.DoesNotContain(facts, fact => fact is ScriptFailedFact or RefusedFact);
        return string.Join("\n", facts.OfType<ScriptSaidFact>().Select(said => said.Text));
    }

    private static ModuleSet Valid(string module, TempModules scratch)
    {
        ModuleSet set = ModuleLoader.Load(module, [scratch.Root]);
        Assert.True(set.IsValid, Problems(set));
        return set;
    }

    private static void AssertProblem(ModuleSet set, string path, string says)
    {
        Assert.False(set.IsValid);
        Assert.True(
            set.Diagnostics.Any(d => d.JsonPath == path && d.Message.Contains(says, StringComparison.Ordinal)),
            $"Expected \"{says}\" at {path}; got:{Environment.NewLine}{Problems(set)}");
    }

    private static string Problems(ModuleSet set) => string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.File} {d.JsonPath}: {d.Message}"));

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    private static string WriteCrypt(
        TempModules scratch,
        string lamps = "[]",
        string lighting = CryptLighting,
        string? rendering = null,
        string? script = null,
        (int Width, int Height)? cells = null,
        string id = "crypt")
    {
        scratch.Module("art", "assets");
        string module = WriteCampaignModule(scratch, id, script);
        (int width, int height) = cells ?? (12, 1);
        string wall = "+" + string.Concat(Enumerable.Repeat("--+", width));
        string open = "+" + string.Concat(Enumerable.Repeat("  +", width));
        string row = "|" + new string(' ', (width * 3) - 1) + "|";
        IEnumerable<string> map = Enumerable.Repeat(new[] { row, open }, height).SelectMany(rows => rows).SkipLast(1).Prepend(wall).Append(wall);
        scratch.Write($"{id}/nave.json", $$"""
            {
              "type": "area", "id": "nave", "name": "Nave",
              "map": {{JsonSerializer.Serialize(map)}},
              "lighting": {{lighting}},
              "lights": {{lamps}},
              "entries": { "start": { "at": [0, 0], "facing": "east" } }
            }
            """);
        scratch.Write($"{id}/campaign.json", $$"""
            {
              "type": "campaign", "id": "main", "name": "Crypt", "party": { "min": 1, "max": 1 }, "starting_party": ["hero"],
              "start": { "area": "nave", "entry": "start" }{{(rendering is null ? "" : $", \"rendering\": {rendering}")}}
            }
            """);
        return module;
    }

    private static string WriteFoundry(
        TempModules scratch,
        string? renderer = "voxels",
        double? drop = 0.25,
        double angle = 150,
        string bounced = """{ "spacing": 0.5, "bounces": 3 }""",
        string? script = null)
    {
        string art = scratch.Module("art", "assets");
        File.WriteAllBytes(Path.Combine(art, "plate.png"), EnvironmentalFx.EncodeRgbaPng(2, 2, [.. Enumerable.Repeat((byte)200, 16)]));
        scratch.Write("art/steel.json", """
            [
              { "type": "asset", "id": "plate", "media": "image", "file": "plate.png" },
              { "type": "surface_set", "id": "steel", "surfaces": { "plate": { "texture": "plate" } } }
            ]
            """);
        string module = WriteCampaignModule(scratch, "foundry", script);
        string drawn = renderer switch
        {
            "voxels" => """
                "renderer": "voxels",
                "voxels": {
                  "surfaces": "art:steel", "resolution": 8, "ceiling": 20, "walls": "plate", "floors": "plate",
                  "profiles": { "v": { "floor": 4, "ceiling": 28 } }
                },
                """,
            null => "",
            _ => $"\"renderer\": \"{renderer}\",",
        };
        scratch.Write("foundry/works.json", $$"""
            {
              "type": "generator", "id": "works", "size": [9, 5],
              "terrain": { "rock": { "glyph": "#", "solid": true }, "floor": { "glyph": "." }, "vat": { "glyph": "v" } },
              "layers": [
                { "id": "hall", "step": "fill", "terrain": "floor", "where": "cell.x >= 1 and cell.x <= 4 and cell.y >= 1 and cell.y <= 3" },
                { "id": "vat", "step": "fill", "terrain": "vat", "where": "cell.x >= 5 and cell.x <= 7 and cell.y >= 1 and cell.y <= 3" },
                { "id": "entry", "step": "place", "feature": "entry", "where": "cell.x == 1 and cell.y == 2" },
                { "id": "low", "step": "place", "feature": "lamp", "where": "cell.x == 2 and cell.y == 2" },
                { "id": "high", "step": "place", "feature": "lamp", "where": "cell.x == 6 and cell.y == 2" }
              ],
              "emit": {
                "view": "first_person",
                "area": {
                  "name": "Works", {{drawn}}
                  "lighting": { "ambient": "0.3", "bounced": {{bounced}}, "exposure": 1.6, "tone_mapping": "aces" }
                },
                {{(renderer == "voxels" ? "\"voxels\": { \"terrain_profiles\": { \"vat\": \"v\" } }," : "")}}
                "entries": { "start": "entry" },
                "lights": {
                  "lamp": {
                    "kind": "spot", "mount": "ceiling", {{(drop is double hangs ? FormattableString.Invariant($"\"drop\": {hangs},") : "")}}
                    "angle": {{angle.ToString(CultureInfo.InvariantCulture)}}, "intensity": 10, "range": 7, "shadows": true
                  }
                }
              }
            }
            """);
        scratch.Write("foundry/floor.json", """{ "type": "area", "id": "floor", "name": "Floor", "generate": { "generator": "works", "seed": 5 } }""");
        scratch.Write("foundry/campaign.json", """
            {
              "type": "campaign", "id": "main", "name": "Foundry", "party": { "min": 1, "max": 1 }, "starting_party": ["hero"],
              "start": { "area": "floor", "entry": "start" }
            }
            """);
        return module;
    }

    /// <summary>Writes a campaign module with a hero of the small rules, and those rules; it requires the module <c>art</c>.</summary>
    private static string WriteCampaignModule(TempModules scratch, string id, string? script)
    {
        Rules.WriteSmallRuleset(scratch);
        scratch.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }""");
        scratch.Write($"{id}/hero.json", """
            {
              "type": "character", "id": "hero", "name": "Ada",
              "vitals": { "tracks": { "hit_points": { "current": 12, "max": 12 } } },
              "stats": { "str": 14 },
              "progression": { "creation": "rules:c", "levels": [{ "class": "rules:warrior", "gain": 12 }], "experience": 0 }
            }
            """);
        string requires = $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}";
        if (script is null)
        {
            return scratch.Module(id, "campaign", requires: requires);
        }

        scratch.Write($"{id}/scripts/main.ts", script);
        scratch.Write($"{id}/scripts/out/main.js", script);
        return scratch.Manifest(id, $$"""
            {
              "format": 1, "id": "{{id}}", "kind": "campaign", "version": "0.1.0", "title": "{{id}}", "provenance": "Test fixture.",
              "requires": [{{requires}}], "scripts": { "files": ["scripts/main.ts"] }
            }
            """);
    }

    /// <summary>An Engine whose calls on lights, the camera's view and the renderer's settings are passed on and kept.</summary>
    private sealed class Stage
    {
        private readonly ModuleSet _set;

        public Stage(IEngineContext real, ModuleSet set)
        {
            _set = set;
            object graphics = Relay.Of(real.Graphics, Keep);
            object view = Relay.Of(real.CameraView, Keep);
            object settings = Relay.Of(real.RendererSettings, (method, _) => method.Name == nameof(IRendererSettingsService.Read) ? Settings(real) : null);
            Engine = Relay.Of(real, (method, _) => method.Name switch
            {
                "get_Graphics" => graphics,
                "get_CameraView" => view,
                "get_RendererSettings" => settings,
                _ => null,
            });
        }

        public IEngineContext Engine { get; }

        /// <summary>Whether the renderer says it sorts its lights into clusters.</summary>
        public bool Clustered { get; set; } = true;

        public List<(string Method, object? Request)> Calls { get; } = [];

        /// <summary>The lights created and updated, in order.</summary>
        public IReadOnlyList<LightDescriptor> Lights => [.. Calls.Select(call => call.Request switch
        {
            LightRequest created => created.Descriptor,
            LightUpdateRequest updated => updated.Replacement.Descriptor,
            _ => (LightDescriptor?)null,
        }).OfType<LightDescriptor>()];

        public IReadOnlyList<object?> Of(string method) => [.. Calls.Where(call => call.Method == method).Select(call => call.Request)];

        public void Forget() => Calls.Clear();

        /// <summary>Shows the area the party is in with its lamps, or <paramref name="lamps"/>, from where it starts.</summary>
        public void Show(SceneLights lights, CampaignRunner runner, IReadOnlyList<AreaLight>? lamps = null)
        {
            if (lamps is null)
            {
                Forget();
            }

            Definition area = runner.State.Area;
            lights.ShowArea(
                runner.Rules,
                _set,
                area,
                dark: false,
                overhead: false,
                runner.Lighting.EvaluateLighting(area),
                runner.Lighting.EvaluateSky(area),
                lamps ?? PlaceMeshDomain.ActiveLights(runner, area));
            if (lamps is not null)
            {
                Forget();
            }

            lights.Carry(new Vector3(0.5f, 0.5f, 0.5f));
        }

        /// <summary>The stationary lights created, by how far east they stand.</summary>
        public Dictionary<string, LightDescriptor> Created() => Of(nameof(IGraphicsService.CreateLight))
            .Select(request => ((LightRequest)request!).Descriptor)
            .ToDictionary(light => light.Position.X.ToString("0.0", CultureInfo.InvariantCulture));

        private object? Keep(MethodInfo method, object?[] arguments)
        {
            Calls.Add((method.Name, arguments.FirstOrDefault()));
            return null;
        }

        private RendererSettingsReadout Settings(IEngineContext real)
        {
            RendererSettingsReadout readout = real.RendererSettings.Read();
            return readout with { Effective = readout.Effective with { ClusteredLighting = Clustered } };
        }
    }

    /// <summary>Stands for an Engine service: asks a test first, and passes on what it doesn't answer.</summary>
    private class Relay : DispatchProxy
    {
        private object _target = null!;
        private Func<MethodInfo, object?[], object?> _ask = null!;

        public static T Of<T>(T target, Func<MethodInfo, object?[], object?> ask)
            where T : class
        {
            T proxy = Create<T, Relay>();
            Relay relay = (Relay)(object)proxy;
            relay._target = target;
            relay._ask = ask;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? arguments) =>
            _ask(method!, arguments ?? []) ?? method!.Invoke(_target, BindingFlags.DoNotWrapExceptions, null, arguments, null);
    }

    private sealed class NoModules : IModuleReader
    {
        public T? ReadModule<T>(string location, Func<ProductContentBundle, T> read)
            where T : class => throw new InvalidOperationException($"These scenes read no module, and '{location}' was asked for.");
    }
}
