using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Scene;

namespace RustyTales.Tests;

/// <summary>
/// Focused tests for #11762: configurable camera view distance (<c>far_clip</c> / <c>near_clip</c>),
/// campaign-level default <c>atmosphere</c> with indoor opt-out and <c>fog.color: "horizon"</c>,
/// and optional bilinear terrain ground-map weight blending (<c>terrain.blend: "bilinear"</c>).
/// </summary>
public sealed class OutdoorCameraAtmosphereTests
{
    [Fact]
    public void CameraClip_CampaignDefaultsAreaOverridesCommandsAndSaveRoundTrip()
    {
        using TempModules scratch = new();
        string campDir = WriteOutdoorFixture(scratch, campaignCameraJson: """{ "far_clip": 320, "near_clip": 0.1 }""");
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 11);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // 1. Outdoor area inherits campaign far_clip=320, near_clip=0.1.
        WorldCameraSpec outdoorSpec = WorldCameraDomain.ResolveFor(runner);
        Assert.Equal(320.0, outdoorSpec.FarClip, 3);
        Assert.Equal(0.1, outdoorSpec.NearClip, 3);
        Assert.True(outdoorSpec.HasExplicitFarClip);

        JsonObject proj = WorldCameraDomain.Project(runner);
        Assert.Equal(320.0, proj["far_clip"]!.GetValue<double>(), 3);
        Assert.Equal(0.1, proj["near_clip"]!.GetValue<double>(), 3);

        // 2. Area with its own camera.far_clip overrides campaign default.
        Definition dungeon = rules.OfType(DefinitionTypes.Area).Single(a => a.Id == "dungeon");
        WorldCameraSpec dungeonSpec = WorldCameraConfig.Resolve(dungeon, campaign);
        Assert.Equal(96.0, dungeonSpec.FarClip, 3);
        Assert.Equal(0.1, dungeonSpec.NearClip, 3);

        // 3. Runtime `camera far` / `camera clip` commands override and survive save/load.
        List<PlayFact> facts = runner.Execute("camera clip 0.2 512", DeterministicRandom.Shared);
        Assert.DoesNotContain(facts, f => f is RefusedFact);
        Assert.Equal(0.2, WorldCameraDomain.ResolveFor(runner).NearClip, 3);
        Assert.Equal(512.0, WorldCameraDomain.ResolveFor(runner).FarClip, 3);

        string saved = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState restored = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "cam.save.json", set, problems)!;
        Assert.Empty(problems);
        CampaignRunner restoredRunner = new(rules, restored);
        Assert.Equal(0.2, WorldCameraDomain.ResolveFor(restoredRunner).NearClip, 3);
        Assert.Equal(512.0, WorldCameraDomain.ResolveFor(restoredRunner).FarClip, 3);

        // Resetting clip restores authored values.
        runner.Execute("camera clip default", DeterministicRandom.Shared);
        Assert.Equal(320.0, WorldCameraDomain.ResolveFor(runner).FarClip, 3);

        // 4. Orthographic world camera honors explicit far_clip and near_clip.
        OrthographicCameraFrame ortho = WorldCamera.BuildOrthographicFrame(
            AreaLayout.Grid(16, 16),
            new Vector3(8f, 0f, 8f),
            new OrthographicWorldCameraParams(45, 30, 12, 1.0, 24.0, true, 0, 0, null, false, NearClip: 0.15, FarClip: 420.0, HasExplicitFarClip: true),
            16.0 / 9.0);
        Assert.Equal(0.15, ortho.Descriptor.Projection.Near, 3);
        Assert.Equal(420.0, ortho.Descriptor.Projection.Far, 3);

        // 5. Schema documents far_clip, near_clip, campaign.atmosphere, and terrain.blend.
        StringWriter campSchema = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "campaign", "--json"], campSchema, scratch.Root));
        Assert.Contains("far_clip", campSchema.ToString());
        Assert.Contains("near_clip", campSchema.ToString());
        Assert.Contains("\"atmosphere\"", campSchema.ToString());

        StringWriter areaSchema = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "area", "--json"], areaSchema, scratch.Root));
        Assert.Contains("\"blend\"", areaSchema.ToString());
        Assert.Contains("horizon", areaSchema.ToString());
    }

    [Fact]
    public void CameraClip_DefaultIs64mAndInvalidBoundsFailValidation()
    {
        using TempModules scratch = new();
        string campDir = WriteOutdoorFixture(scratch, campaignCameraJson: null);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        Definition outdoor = set.Rules!.OfType(DefinitionTypes.Area).Single(a => a.Id == "island");
        WorldCameraSpec spec = WorldCameraConfig.Resolve(outdoor, campaign);
        Assert.Equal(64.0, spec.FarClip, 3);
        Assert.Equal(0.05, spec.NearClip, 3);
        Assert.False(spec.HasExplicitFarClip);

        // Invalid far_clip / near_clip rejected cleanly.
        using TempModules badScratch = new();
        string badCamp = WriteOutdoorFixture(badScratch, campaignCameraJson: """{ "near_clip": 2.0, "far_clip": 1.0 }""");
        ModuleSet badSet = ModuleLoader.Load(badCamp, [badScratch.Root]);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "camera.far-clip");
    }

    [Fact]
    public void CampaignAtmosphere_InheritedByOutdoorSkippedByIndoorAndHorizonFogTracksLiveSky()
    {
        using TempModules scratch = new();
        string campDir = WriteOutdoorFixture(scratch, campaignCameraJson: """{ "far_clip": 320 }""", includeCampaignAtmosphere: true);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 5);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        Definition island = rules.OfType(DefinitionTypes.Area).Single(a => a.Id == "island");
        Definition dungeon = rules.OfType(DefinitionTypes.Area).Single(a => a.Id == "dungeon");
        Definition clearGlade = rules.OfType(DefinitionTypes.Area).Single(a => a.Id == "clear_glade");

        // 1. Outdoor island inherits campaign fog (color: "horizon" -> sky.horizon "#c8e4ff"), bloom, and wind.
        AreaSky daySky = runner.Lighting.EvaluateSky(island);
        ResolvedAreaAtmosphere islandAtmo = AreaAtmosphereResolver.Resolve(island, campaign, daySky);
        Assert.True(islandAtmo.HasAny);
        Assert.True(islandAtmo.Fog.HasValue);
        Assert.Equal("linear", islandAtmo.Fog.Value.GetProperty("mode").GetString());
        Assert.Equal("#c8e4ff", islandAtmo.ResolvedFogColor);
        Assert.True(islandAtmo.Wind.HasValue);
        Assert.True(islandAtmo.Bloom.HasValue);

        // Switching live sky guard to dusk updates "horizon" fog color dynamically.
        state.Variables["dusk"] = Value.Of(true);
        AreaSky duskSky = runner.Lighting.EvaluateSky(island);
        ResolvedAreaAtmosphere duskAtmo = AreaAtmosphereResolver.Resolve(island, campaign, duskSky);
        Assert.Equal("#e8a070", duskAtmo.ResolvedFogColor);

        // 2. Indoor dungeon (continuous.indoor: true) skips inherited outdoor fog & wind, while keeping bloom.
        ResolvedAreaAtmosphere dungeonAtmo = AreaAtmosphereResolver.Resolve(dungeon, campaign);
        Assert.False(dungeonAtmo.Fog.HasValue);
        Assert.False(dungeonAtmo.Wind.HasValue);
        Assert.True(dungeonAtmo.Bloom.HasValue);

        // 3. Explicit area.atmosphere.fog mode "off" overrides inherited campaign fog on an outdoor area.
        ResolvedAreaAtmosphere gladeAtmo = AreaAtmosphereResolver.Resolve(clearGlade, campaign, daySky);
        Assert.True(gladeAtmo.Fog.HasValue);
        Assert.Equal("off", gladeAtmo.Fog.Value.GetProperty("mode").GetString());
    }

    [Fact]
    public void TerrainGroundBlend_NearestVsBilinear_InterpolatesFourCornerWeights()
    {
        using TempModules scratch = new();
        string nearestCamp = WriteOutdoorFixture(scratch, terrainBlend: "nearest");
        ModuleSet nearestSet = ModuleLoader.Load(nearestCamp, [scratch.Root]);
        Assert.True(nearestSet.IsValid, string.Join(Environment.NewLine, nearestSet.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        Definition nearestArea = nearestSet.Rules!.OfType(DefinitionTypes.Area).Single(a => a.Id == "island");
        AreaTerrain nearestTerrain = AreaTerrain.Read(nearestSet.Rules!, nearestArea, 16, 16);
        Assert.False(nearestTerrain.BilinearGroundBlend);

        Span<(int Index, float Weight)> weights = stackalloc (int, float)[4];
        nearestTerrain.SampleGroundWeights(8.0, 8.0, weights, out int nearestCount);
        Assert.Equal(1, nearestCount);
        Assert.Equal(1.0f, weights[0].Weight, 4);

        using TempModules bilinearScratch = new();
        string bilinearCamp = WriteOutdoorFixture(bilinearScratch, terrainBlend: "bilinear");
        ModuleSet bilinearSet = ModuleLoader.Load(bilinearCamp, [bilinearScratch.Root]);
        Assert.True(bilinearSet.IsValid, string.Join(Environment.NewLine, bilinearSet.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        Definition bilinearArea = bilinearSet.Rules!.OfType(DefinitionTypes.Area).Single(a => a.Id == "island");
        AreaTerrain bilinearTerrain = AreaTerrain.Read(bilinearSet.Rules!, bilinearArea, 16, 16);
        Assert.True(bilinearTerrain.BilinearGroundBlend);

        // 2x2 ground map: west column = grass (0), east column = dirt (1).
        // Exact midpoint x = 8.0m across 16m width -> u = 0.5 -> 50% grass + 50% dirt.
        bilinearTerrain.SampleGroundWeights(8.0, 8.0, weights, out int midCount);
        Assert.Equal(2, midCount);
        Assert.Equal(0, weights[0].Index);
        Assert.Equal(0.5f, weights[0].Weight, 4);
        Assert.Equal(1, weights[1].Index);
        Assert.Equal(0.5f, weights[1].Weight, 4);

        // West edge x = 0.0 -> 100% grass (0); East edge x = 16.0 -> 100% dirt (1).
        bilinearTerrain.SampleGroundWeights(0.0, 0.0, weights, out int westCount);
        Assert.Equal(1, westCount);
        Assert.Equal(0, weights[0].Index);
        Assert.Equal(1.0f, weights[0].Weight, 4);

        bilinearTerrain.SampleGroundWeights(16.0, 16.0, weights, out int eastCount);
        Assert.Equal(1, eastCount);
        Assert.Equal(1, weights[0].Index);
        Assert.Equal(1.0f, weights[0].Weight, 4);
    }

    private static string WriteOutdoorFixture(
        TempModules scratch,
        string? campaignCameraJson = null,
        bool includeCampaignAtmosphere = false,
        string terrainBlend = "nearest")
    {
        Rules.WriteSmallRuleset(scratch);
        scratch.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }""");

        string art = scratch.Module("out-art", "assets");
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(art, "grass.png"));
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(art, "dirt.png"));
        File.WriteAllBytes(Path.Combine(art, "heights.png"), Create2x2Png((0, 0, 0, 255), (0, 0, 0, 255), (0, 0, 0, 255), (0, 0, 0, 255)));
        File.WriteAllBytes(Path.Combine(art, "grounds.png"), Create2x2Png((0, 255, 0, 255), (128, 64, 0, 255), (0, 255, 0, 255), (128, 64, 0, 255)));
        scratch.Write("out-art/art.json", """
            [
              { "type": "asset", "id": "grass", "media": "image", "file": "grass.png" },
              { "type": "asset", "id": "dirt", "media": "image", "file": "dirt.png" },
              { "type": "asset", "id": "heights", "media": "image", "file": "heights.png" },
              { "type": "asset", "id": "grounds", "media": "image", "file": "grounds.png" },
              {
                "type": "surface_set",
                "id": "meadow",
                "surfaces": {
                  "grass": { "texture": "grass", "size": [4, 4] },
                  "dirt": { "texture": "dirt", "size": [4, 4] }
                }
              }
            ]
            """);

        string camp = scratch.Module("camp", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("out-art", "*")}");
        scratch.Write("camp/hero.json", """
            { "type": "npc", "id": "hero", "character": { "name": "Ada", "creation": "rules:c", "levels": [{ "class": "rules:warrior", "gain": 10 }],
              "experience": 0, "attributes": { "str": 12 }, "tracks": { "hit_points": { "current": 10, "max": 10 } }, "balances": {}, "equipment": [], "conditions": [] } }
            """);

        string camLine = campaignCameraJson is not null ? $$"""  "camera": {{campaignCameraJson}},""" : "";
        string atmoLine = includeCampaignAtmosphere
            ? """
              "atmosphere": {
                "fog": { "mode": "linear", "color": "horizon", "start": 80, "end": 300 },
                "bloom": { "threshold": 1.1, "intensity": 0.25 },
                "wind": { "direction": [1, 0], "strength": 0.4, "gust": 0.1 }
              },
            """
            : "";

        scratch.Write("camp/campaign.json", $$"""
            [
              { "type": "variable", "id": "dusk", "value_type": "boolean", "initial": "false" },
              {
                "type": "area",
                "id": "island",
                "name": "Emerald Isle",
                "renderer": "terrain",
                "continuous": { "bounds": { "min": [0, 0, -2], "max": [16, 16, 12] }, "indoor": false, "walk_speed": 5.0 },
                "sky": {
                  "color": "#5ca4e8",
                  "horizon": "#c8e4ff",
                  "when": [
                    { "when": "campaign.var.dusk", "color": "#483860", "horizon": "#e8a070" }
                  ]
                },
                "terrain": {
                  "size": [16, 16],
                  "cell_size": 1.0,
                  "surfaces": "out-art:meadow",
                  "heights": { "image": "out-art:heights", "low": 0, "high": 0 },
                  "grounds": [
                    { "id": "grass", "surface": "grass", "key": "#00ff00" },
                    { "id": "dirt", "surface": "dirt", "key": "#804000" }
                  ],
                  "ground_map": "out-art:grounds",
                  "blend": "{{terrainBlend}}"
                },
                "entries": { "start": { "at": [2, 2], "pos": [2.0, 2.0, 0.0], "facing": "north" } }
              },
              {
                "type": "area",
                "id": "dungeon",
                "name": "Temple of the Moon",
                "renderer": "place_mesh",
                "camera": { "far_clip": 96 },
                "continuous": { "bounds": { "min": [0, 0, -2], "max": [16, 16, 8] }, "indoor": true, "walk_speed": 4.0 },
                "place_mesh": {
                  "materials": [{ "id": "stone", "color": "#888888" }],
                  "parts": [{ "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.2], "max": [16, 16, 0] }] }]
                },
                "entries": { "start": { "at": [2, 2], "pos": [2.0, 2.0, 0.0], "facing": "north" } }
              },
              {
                "type": "area",
                "id": "clear_glade",
                "name": "Clear Glade",
                "renderer": "terrain",
                "continuous": { "bounds": { "min": [0, 0, -2], "max": [8, 8, 8] }, "indoor": false },
                "atmosphere": { "fog": { "mode": "off" } },
                "terrain": {
                  "size": [8, 8],
                  "cell_size": 1.0,
                  "surfaces": "out-art:meadow",
                  "heights": { "image": "out-art:heights", "low": 0, "high": 0 },
                  "grounds": [{ "id": "grass", "surface": "grass" }]
                },
                "entries": { "start": { "at": [1, 1], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Outdoor Test",
                {{camLine}}
                {{atmoLine}}
                "start": { "area": "camp:island", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);
        return camp;
    }

    private static byte[] Create2x2Png(
        (byte R, byte G, byte B, byte A) tl,
        (byte R, byte G, byte B, byte A) tr,
        (byte R, byte G, byte B, byte A) bl,
        (byte R, byte G, byte B, byte A) br)
    {
        byte[] raw =
        [
            0, tl.R, tl.G, tl.B, tl.A, tr.R, tr.G, tr.B, tr.A,
            0, bl.R, bl.G, bl.B, bl.A, br.R, br.G, br.B, br.A,
        ];
        using MemoryStream idatStream = new();
        using (ZLibStream zlib = new(idatStream, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(raw, 0, raw.Length);
        }

        byte[] ihdr =
        [
            0, 0, 0, 2, // width 2
            0, 0, 0, 2, // height 2
            8, 6, 0, 0, 0, // 8-bit RGBA
        ];

        using MemoryStream png = new();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        WriteChunk(png, "IHDR", ihdr);
        WriteChunk(png, "IDAT", idatStream.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream dst, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
        dst.Write(len);
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        dst.Write(typeBytes);
        dst.Write(data);

        uint crc = Crc32(typeBytes, data);
        Span<byte> crcBytes = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        dst.Write(crcBytes);
    }

    private static uint Crc32(byte[] a, byte[] b)
    {
        uint crc = 0xFFFF_FFFFu;
        foreach (byte v in a)
        {
            crc = StepCrc(crc, v);
        }

        foreach (byte v in b)
        {
            crc = StepCrc(crc, v);
        }

        return crc ^ 0xFFFF_FFFFu;
    }

    private static uint StepCrc(uint crc, byte v)
    {
        crc ^= v;
        for (int i = 0; i < 8; i++)
        {
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB8_8320u : crc >> 1;
        }

        return crc;
    }
}
