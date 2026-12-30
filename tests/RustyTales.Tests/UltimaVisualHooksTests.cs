using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Tests;

/// <summary>
/// Focused tests for the four unified Ultima IV–VIII visual hooks:
/// <list type="bullet">
/// <item>#11758: <c>PlaceMeshOverlay</c> per-building roof, multi-story, and camera-facing front-wall cutaway.</item>
/// <item>#11759: <c>ParahumanFigureRenderer</c> (<c>figure.kind: "parahuman"</c>) schema, bundle validation, and Mixamo sockets.</item>
/// <item>#11760: Per-item static <c>world_mesh</c> (<c>media: "mesh"</c>) and tabletop <c>surface_y</c>/<c>surface_slots</c> placement.</item>
/// <item>#11761: Scene-lit VDTM shader (<c>src/RustyTales.Game/Content/vdtm_lit.wgsl</c>) and <c>lit</c> sheet opt-in.</item>
/// </list>
/// </summary>
public sealed class UltimaVisualHooksTests
{
    private static readonly string SentinelGlb = Path.Combine(
        Rules.RepositoryRoot, "modules", "wizardry-art", "models", "clockwork_sentinel.glb");

    private static readonly string RepoRoot = Rules.RepositoryRoot;

    [Fact]
    public void PlaceMeshCutaway_TwoBuildingsUnderIsometricCamera_HidesOnlyEnteredRoofAndSwapsCameraFacingWalls()
    {
        using TempModules scratch = new();
        string campDir = WriteTwoBuildingCutawayFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        Definition village = state.Area;
        CompiledPlaceMesh mesh = PlaceMeshDomain.MeshOf(runner, village);
        CompiledPlaceMeshPart aRoof = mesh.Parts.Single(p => p.Id == "a_roof");
        CompiledPlaceMeshPart aUpper = mesh.Parts.Single(p => p.Id == "a_upper");
        CompiledPlaceMeshPart aSouthWall = mesh.Parts.Single(p => p.Id == "a_south_wall");
        CompiledPlaceMeshPart aSouthStub = mesh.Parts.Single(p => p.Id == "a_south_stub");
        CompiledPlaceMeshPart aWestWall = mesh.Parts.Single(p => p.Id == "a_west_wall");
        CompiledPlaceMeshPart aWestStub = mesh.Parts.Single(p => p.Id == "a_west_stub");
        CompiledPlaceMeshPart aEastWall = mesh.Parts.Single(p => p.Id == "a_east_wall");
        CompiledPlaceMeshPart aEastStub = mesh.Parts.Single(p => p.Id == "a_east_stub");
        CompiledPlaceMeshPart aNorthWall = mesh.Parts.Single(p => p.Id == "a_north_wall");
        CompiledPlaceMeshPart aNorthStub = mesh.Parts.Single(p => p.Id == "a_north_stub");
        CompiledPlaceMeshPart bRoof = mesh.Parts.Single(p => p.Id == "b_roof");
        CompiledPlaceMeshPart bSouthWall = mesh.Parts.Single(p => p.Id == "b_south_wall");

        // 1. Outside both buildings (party starts at [1, 1]): both roofs & full walls visible; stubs hidden.
        Assert.Empty(runner.Grid.ActiveCutawayRoofs(village));
        Assert.False(mesh.IsPartHidden(aRoof, null, null, 45.0, 0));
        Assert.False(mesh.IsPartHidden(aUpper, null, null, 45.0, 0));
        Assert.False(mesh.IsPartHidden(aSouthWall, null, null, 45.0, 0));
        Assert.True(mesh.IsPartHidden(aSouthStub, null, null, 45.0, 0));
        Assert.False(mesh.IsPartHidden(bRoof, null, null, 45.0, 0));
        Assert.False(mesh.IsPartHidden(bSouthWall, null, null, 45.0, 0));

        // 2. Step inside Building A ([3, 3]): only building_a cuts away; building_b stays intact.
        ContinuousPoseState pose = ContinuousWorldDomain.StateOf(state.Domains);
        pose.X = 3.5;
        pose.Y = 3.5;
        pose.Z = 0.0;
        state.X = 3;
        state.Y = 3;

        IReadOnlyList<string> activeList = runner.Grid.ActiveCutawayRoofs(village);
        Assert.Equal(["building_a"], activeList);
        HashSet<string> active = [.. activeList];

        // At camera yaw = 45° (camera sits southwest looking northeast), south & west walls face the camera;
        // north & east walls stay full height.
        Assert.True(mesh.IsPartHidden(aRoof, null, active, 45.0, 0));
        Assert.True(mesh.IsPartHidden(aUpper, null, active, 45.0, 0));
        Assert.False(mesh.IsPartHidden(aUpper, null, active, 45.0, 1)); // climbing to story 1 reveals upper story
        Assert.True(mesh.IsPartHidden(aSouthWall, null, active, 45.0, 0));
        Assert.False(mesh.IsPartHidden(aSouthStub, null, active, 45.0, 0));
        Assert.True(mesh.IsPartHidden(aWestWall, null, active, 45.0, 0));
        Assert.False(mesh.IsPartHidden(aWestStub, null, active, 45.0, 0));
        Assert.False(mesh.IsPartHidden(aEastWall, null, active, 45.0, 0));
        Assert.True(mesh.IsPartHidden(aEastStub, null, active, 45.0, 0));
        Assert.False(mesh.IsPartHidden(aNorthWall, null, active, 45.0, 0));
        Assert.True(mesh.IsPartHidden(aNorthStub, null, active, 45.0, 0));

        // Rotating camera to yaw = -45° (camera sits southeast) flips cutaway to south & east walls.
        Assert.True(mesh.IsPartHidden(aSouthWall, null, active, -45.0, 0));
        Assert.False(mesh.IsPartHidden(aSouthStub, null, active, -45.0, 0));
        Assert.True(mesh.IsPartHidden(aEastWall, null, active, -45.0, 0));
        Assert.False(mesh.IsPartHidden(aEastStub, null, active, -45.0, 0));
        Assert.False(mesh.IsPartHidden(aWestWall, null, active, -45.0, 0));
        Assert.True(mesh.IsPartHidden(aWestStub, null, active, -45.0, 0));

        // Building B stays completely intact while party is in Building A.
        Assert.False(mesh.IsPartHidden(bRoof, null, active, 45.0, 0));
        Assert.False(mesh.IsPartHidden(bSouthWall, null, active, 45.0, 0));

        // 3. Save/load preserves position and active cutaway roof.
        string saved = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restoredState = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "cutaway.save.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        CampaignRunner restoredRunner = new(rules, restoredState);
        Assert.Equal(["building_a"], restoredRunner.Grid.ActiveCutawayRoofs(restoredState.Area));

        // 4. Leaving Building A restores roof and full walls.
        pose.X = 1.5;
        pose.Y = 1.5;
        state.X = 1;
        state.Y = 1;
        Assert.Empty(runner.Grid.ActiveCutawayRoofs(village));
        Assert.False(mesh.IsPartHidden(aRoof, null, null, 45.0, 0));
        Assert.False(mesh.IsPartHidden(aSouthWall, null, null, 45.0, 0));
        Assert.True(mesh.IsPartHidden(aSouthStub, null, null, 45.0, 0));

        // 5. Schema documents place_mesh cutaway fields.
        string areaSchema = RunSchema(scratch.Root, "area");
        Assert.Contains("cutaway", areaSchema);
        Assert.Contains("front_wall_stub", areaSchema);
    }

    [Fact]
    public void PlaceMeshCutaway_UnknownRoofId_FailsValidation()
    {
        using TempModules scratch = new();
        string campDir = WriteTwoBuildingCutawayFixture(scratch, roofRefOverride: "nonexistent_roof");
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.False(set.IsValid);
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.place_mesh" && d.Message.Contains("nonexistent_roof"));
    }

    [Fact]
    public void ItemWorldMeshAndTabletopPlacement_CounterAndAnvil_ElevatesClutterAndHidesUnderUncutRoof()
    {
        using TempModules scratch = new();
        string campDir = WriteTabletopClutterFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 7);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        Definition village = state.Area;
        Definition bread = rules.OfType(DefinitionTypes.Item).Single(i => i.QualifiedId == "tt-camp:bread");
        Definition sword = rules.OfType(DefinitionTypes.Item).Single(i => i.QualifiedId == "rules:sword");

        // 1. Direct item.world_mesh and art-free figure.world_mesh both resolve with scale.
        (Definition? breadMesh, float breadScale) = FloorItemPlacement.ResolveItemWorldMesh(rules, bread);
        Assert.Equal("tt-art:bread_mesh", breadMesh?.QualifiedId);
        Assert.Equal(0.75f, breadScale, 3);

        (Definition? swordMesh, float swordScale) = FloorItemPlacement.ResolveItemWorldMesh(rules, sword);
        Assert.Equal("tt-art:sword_mesh", swordMesh?.QualifiedId);
        Assert.Equal(1.20f, swordScale, 3);

        // 2. Bakery counter (area.object with surface_y=0.78 and 2 surface_slots) elevates & spreads clutter,
        // and stacks a 3rd item slightly higher on slot 0.
        FloorItemWorldPlacement p0 = FloorItemPlacement.ComputePlacement(rules, runner, village, bread, 3, 3, 0, isClassicOverhead: false, (_, _) => 0.1f);
        FloorItemWorldPlacement p1 = FloorItemPlacement.ComputePlacement(rules, runner, village, bread, 3, 3, 1, isClassicOverhead: false, (_, _) => 0.1f);
        FloorItemWorldPlacement p2 = FloorItemPlacement.ComputePlacement(rules, runner, village, bread, 3, 3, 2, isClassicOverhead: false, (_, _) => 0.1f);

        Assert.True(p0.OnTabletop);
        Assert.Equal(3.5f - 0.25f, p0.X, 3);
        Assert.Equal(3.5f - 0.15f, p0.Z, 3);
        Assert.Equal(0.1f + 0.78f, p0.Y, 3);

        Assert.Equal(3.5f + 0.25f, p1.X, 3);
        Assert.Equal(3.5f + 0.15f, p1.Z, 3);
        Assert.Equal(0.1f + 0.78f, p1.Y, 3);

        Assert.Equal(p0.X, p2.X, 3);
        Assert.Equal(p0.Z, p2.Z, 3);
        Assert.Equal(p0.Y + 0.08f, p2.Y, 3);

        // 3. Smithy anvil (cell prefab with surface_y=0.85) elevates outdoor sword onto anvil top.
        FloorItemWorldPlacement anvil = FloorItemPlacement.ComputePlacement(rules, runner, village, sword, 6, 3, 0, isClassicOverhead: false, (_, _) => 0.0f);
        Assert.True(anvil.OnTabletop);
        Assert.Equal(0.85f, anvil.Y, 3);
        Assert.Equal("tt-art:sword_mesh", anvil.WorldMeshAsset?.QualifiedId);

        // 4. Roof cutaway hides bakery counter items while party is outside bakery_roof and reveals them inside.
        Assert.True(FloorItemPlacement.IsHiddenByRoof(runner, village, 3, 3, isTopDownView: true));
        Assert.False(FloorItemPlacement.IsHiddenByRoof(runner, village, 6, 3, isTopDownView: true)); // anvil is outdoors

        state.X = 3;
        state.Y = 3;
        Assert.False(FloorItemPlacement.IsHiddenByRoof(runner, village, 3, 3, isTopDownView: true));

        // 5. Taking and dropping updates floor items live and survives save/load.
        Assert.Single(state.FloorItems, f => f.X == 3 && f.Y == 3 && f.Copy.Item == bread);
        List<PlayFact> takeFacts = runner.Execute("take bread", DeterministicRandom.Shared);
        Assert.DoesNotContain(takeFacts, f => f is RefusedFact);
        Assert.DoesNotContain(state.FloorItems, f => f.X == 3 && f.Y == 3 && f.Copy.Item == bread);

        List<PlayFact> dropFacts = runner.Execute("drop bread", DeterministicRandom.Shared);
        Assert.DoesNotContain(dropFacts, f => f is RefusedFact);
        Assert.Single(state.FloorItems, f => f.X == 3 && f.Y == 3 && f.Copy.Item == bread);

        string saved = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState loaded = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "tabletop.save.json", set, problems)!;
        Assert.Empty(problems);
        Assert.Single(loaded.FloorItems, f => f.X == 3 && f.Y == 3 && f.Copy.Item == bread);
    }

    [Fact]
    public void ParahumanFigure_SchemaBundleValidationWardrobeAndSockets()
    {
        // 1. Registered in SDK and Presentation registries, and documented in schema.
        Assert.Contains(RendererKinds.BuiltIn, k => k.Name == RendererKinds.Parahuman && k.Subject == RendererSubject.Figure);
        Assert.Contains(RendererKinds.Parahuman, RendererRegistry.BuiltInFigures().FigureKinds);
        Assert.Contains(RendererKinds.Parahuman, GameRenderers.BuiltIn().FigureKinds);
        Assert.Equal("mixamorig:RightHand", ParahumanArt.DefaultMixamoSockets["hand_r"]);
        Assert.Equal("mixamorig:LeftHand", ParahumanArt.DefaultMixamoSockets["hand_l"]);
        Assert.Equal("mixamorig:Spine2", ParahumanArt.DefaultMixamoSockets["back"]);

        using TempModules scratch = new();
        string assetSchema = RunSchema(scratch.Root, "asset");
        Assert.Contains("parahuman", assetSchema);
        Assert.Contains("parahuman_bundle", assetSchema);
        string bundleSchema = RunSchema(scratch.Root, "parahuman_bundle");
        Assert.Contains("default_clips", bundleSchema);
        Assert.Contains("overlays", bundleSchema);

        // 2. Valid parahuman_bundle + parahuman model asset + wardrobe + item figure wears validates cleanly.
        string art = scratch.Module("ph-art", "assets");
        Directory.CreateDirectory(Path.Combine(art, "people"));
        File.WriteAllText(Path.Combine(art, "people", "tilda.parahuman.json"), """
            {
              "schema": "parahuman/1",
              "preset": "medieval",
              "gender": "female",
              "seed": 101,
              "wardrobe": { "hair": "braid" },
              "params": { "outfit.top": "tunic", "outfit.cloak": "apron" }
            }
            """);
        scratch.Write("ph-art/bundle.json", """
            {
              "type": "parahuman_bundle",
              "id": "britannia_folk",
              "base": "people/parahuman/base/manifest.json",
              "overlay": "people/parahuman/britannia/manifest.json",
              "clips": "people/parahuman/townsfolk.clips.glb",
              "lod": "low",
              "skin_texture_size": 256,
              "nearest": true,
              "default_clips": {
                "idle": { "clip": "idle", "loop": true },
                "walk": { "clip": "walk", "loop": true },
                "work": { "clip": "work", "loop": true },
                "talk": { "clip": "talk", "loop": true }
              }
            }
            """);
        scratch.Write("ph-art/tilda.json", """
            {
              "type": "asset",
              "id": "tilda",
              "media": "model",
              "file": "people/tilda.parahuman.json",
              "wardrobe": { "outfit": ["smith_apron", "plate"] },
              "figure": {
                "kind": "parahuman",
                "height": 1.68,
                "parahuman_bundle": "ph-art:britannia_folk",
                "wardrobe_overrides": {
                  "outfit=plate": {
                    "params": { "outfit.armor": "plate" }
                  }
                }
              }
            }
            """);

        ModuleSet validSet = ModuleLoader.Load(art, [scratch.Root]);
        Assert.True(validSet.IsValid, string.Join(Environment.NewLine, validSet.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        // 3. Malformed recipe (wrong schema) and missing bundle both fail cleanly.
        File.WriteAllText(Path.Combine(art, "people", "bad.parahuman.json"), """{ "schema": "wrong/0" }""");
        scratch.Write("ph-art/bad.json", """
            {
              "type": "asset",
              "id": "bad_actor",
              "media": "model",
              "file": "people/bad.parahuman.json",
              "figure": { "kind": "parahuman" }
            }
            """);

        ModuleSet badSet = ModuleLoader.Load(art, [scratch.Root]);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "asset.figure" && d.Message.Contains("parahuman_bundle"));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "asset.parahuman" && d.Message.Contains("parahuman/1"));
    }

    [Fact]
    public void VdtmLitShader_ExistsImportsStandardShadeAndSchemaDocumentsLit()
    {
        string litShaderPath = Path.Combine(Rules.GameContentRoot, "vdtm_lit.wgsl");
        Assert.True(File.Exists(litShaderPath), $"Expected lit VDTM shader at {litShaderPath}");
        string source = File.ReadAllText(litShaderPath, Encoding.UTF8);
        Assert.Contains("#import rusty::shade::standard_shade", source);
        Assert.Contains("standard_shade(s)", source);

        using TempModules scratch = new();
        string assetSchema = RunSchema(scratch.Root, "asset");
        Assert.Contains("vdtm_lit.wgsl", assetSchema);
    }

    private static string RunSchema(string cwd, string topic)
    {
        StringWriter output = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", topic, "--json"], output, cwd));
        return output.ToString();
    }

    private static string WriteTwoBuildingCutawayFixture(TempModules scratch, string? roofRefOverride = null)
    {
        Rules.WriteSmallRuleset(scratch);
        scratch.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }""");

        string art = scratch.Module("cut-art", "assets");
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(art, "tex.png"));
        scratch.Write("cut-art/art.json", """
            [
              { "type": "asset", "id": "stone", "media": "image", "file": "tex.png" },
              { "type": "asset", "id": "grass", "media": "image", "file": "tex.png" },
              { "type": "surface_set", "id": "meadow", "surfaces": { "grass": { "texture": "grass", "size": [4, 4] } } }
            ]
            """);

        string roofIdA = roofRefOverride ?? "building_a";
        string camp = scratch.Module("cut-camp", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("cut-art", "*")}");
        scratch.Write("cut-camp/hero.json", """
            { "type": "character", "id": "hero", "name": "Avatar",
              "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 } } },
              "stats": { "str": 12 },
              "progression": { "creation": "rules:c", "levels": [{ "class": "rules:warrior", "gain": 10 }], "experience": 0 } }
            """);
        scratch.Write("cut-camp/campaign.json", $$"""
            [
              {
                "type": "area",
                "id": "alderbrook",
                "name": "Alderbrook",
                "renderer": "terrain",
                "camera": { "preset": "isometric", "yaw": 45, "pitch": 30 },
                "continuous": { "bounds": { "min": [0, 0, -2], "max": [16, 16, 12] }, "walk_speed": 4.0 },
                "terrain": {
                  "size": [16, 16],
                  "cell_size": 1.0,
                  "surfaces": "cut-art:meadow",
                  "heights": { "image": "cut-art:grass", "low": 0, "high": 0 },
                  "grounds": [{ "id": "grass", "surface": "grass" }]
                },
                "roofs": [
                  { "id": "building_a", "rect": [2, 2, 4, 4] },
                  { "id": "building_b", "rect": [10, 2, 4, 4] }
                ],
                "entries": { "start": { "at": [1, 1], "pos": [1.5, 1.5, 0.0], "facing": "east" } },
                "place_mesh": {
                  "materials": [{ "id": "stone", "texture": "cut-art:stone", "roughness": 0.9 }],
                  "parts": [
                    { "id": "a_roof", "material": "stone", "cutaway": { "roof": "{{roofIdA}}", "role": "roof" },
                      "boxes": [{ "min": [2, 2, 3], "max": [6, 6, 3.2] }] },
                    { "id": "a_upper", "material": "stone", "cutaway": { "roof": "building_a", "role": "upper_story", "story": 1 },
                      "boxes": [{ "min": [2, 2, 4], "max": [6, 6, 4.2] }] },
                    { "id": "a_south_wall", "material": "stone", "cutaway": { "roof": "building_a", "role": "front_wall", "facing": "south" },
                      "boxes": [{ "min": [2, 5.8, 0], "max": [6, 6, 3] }] },
                    { "id": "a_south_stub", "material": "stone", "cutaway": { "roof": "building_a", "role": "front_wall_stub", "facing": "south" },
                      "boxes": [{ "min": [2, 5.8, 0], "max": [6, 6, 0.8] }] },
                    { "id": "a_west_wall", "material": "stone", "cutaway": { "roof": "building_a", "role": "front_wall", "facing": "west" },
                      "boxes": [{ "min": [2, 2, 0], "max": [2.2, 6, 3] }] },
                    { "id": "a_west_stub", "material": "stone", "cutaway": { "roof": "building_a", "role": "front_wall_stub", "facing": "west" },
                      "boxes": [{ "min": [2, 2, 0], "max": [2.2, 6, 0.8] }] },
                    { "id": "a_east_wall", "material": "stone", "cutaway": { "roof": "building_a", "role": "front_wall", "facing": "east" },
                      "boxes": [{ "min": [5.8, 2, 0], "max": [6, 6, 3] }] },
                    { "id": "a_east_stub", "material": "stone", "cutaway": { "roof": "building_a", "role": "front_wall_stub", "facing": "east" },
                      "boxes": [{ "min": [5.8, 2, 0], "max": [6, 6, 0.8] }] },
                    { "id": "a_north_wall", "material": "stone", "cutaway": { "roof": "building_a", "role": "front_wall", "facing": "north" },
                      "boxes": [{ "min": [2, 2, 0], "max": [6, 2.2, 3] }] },
                    { "id": "a_north_stub", "material": "stone", "cutaway": { "roof": "building_a", "role": "front_wall_stub", "facing": "north" },
                      "boxes": [{ "min": [2, 2, 0], "max": [6, 2.2, 0.8] }] },
                    { "id": "b_roof", "material": "stone", "cutaway": { "roof": "building_b", "role": "roof" },
                      "boxes": [{ "min": [10, 2, 3], "max": [14, 6, 3.2] }] },
                    { "id": "b_south_wall", "material": "stone", "cutaway": { "roof": "building_b", "role": "front_wall", "facing": "south" },
                      "boxes": [{ "min": [10, 5.8, 0], "max": [14, 6, 3] }] }
                  ]
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Alderbrook Test",
                "start": { "area": "cut-camp:alderbrook", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);
        return camp;
    }

    private static string WriteTabletopClutterFixture(TempModules scratch)
    {
        string art = scratch.Module("tt-art", "assets");
        Directory.CreateDirectory(Path.Combine(art, "meshes"));
        File.Copy(SentinelGlb, Path.Combine(art, "meshes", "bread.glb"));
        File.Copy(SentinelGlb, Path.Combine(art, "meshes", "sword.glb"));
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(art, "tiles.png"));
        scratch.Write("tt-art/art.json", """
            [
              { "type": "asset", "id": "bread_mesh", "media": "mesh", "file": "meshes/bread.glb" },
              { "type": "asset", "id": "sword_mesh", "media": "mesh", "file": "meshes/sword.glb" },
              { "type": "asset", "id": "tiles_img", "media": "sheet", "file": "tiles.png", "frame_size": [32, 32] },
              { "type": "tileset", "id": "village_tiles", "name": "Village Tiles", "sheet": "tt-art:tiles_img",
                "tiles": { ".": { "name": "Grass", "tile": 0 }, "R": { "name": "Roof", "tile": 1 } } },
              { "type": "prefab", "id": "anvil", "name": "Anvil", "mesh": "meshes/sword.glb", "surface_y": 0.85 }
            ]
            """);

        Rules.WriteSmallRuleset(scratch);
        scratch.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }""");
        scratch.Write("rules/extra_items.json", """
            [
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "item", "id": "sword", "name": "Iron Sword", "kind": "weapon", "cost": 15, "currency": "rules:gp", "weight": 3 }
            ]
            """);

        string camp = scratch.Module("tt-camp", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("tt-art", "*")}");
        scratch.Write("tt-camp/hero.json", """
            { "type": "character", "id": "hero", "name": "Avatar",
              "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 } } },
              "stats": { "str": 12 },
              "progression": { "creation": "rules:c", "levels": [{ "class": "rules:warrior", "gain": 10 }], "experience": 0 } }
            """);
        scratch.Write("tt-camp/campaign.json", """
            [
              {
                "type": "item",
                "id": "bread",
                "name": "Bread",
                "kind": "consumable",
                "cost": 2,
                "currency": "rules:gp",
                "weight": 0.5,
                "world_mesh": "tt-art:bread_mesh",
                "world_scale": 0.75
              },
              {
                "type": "figure",
                "id": "sword_fig",
                "item": "rules:sword",
                "world_mesh": "tt-art:sword_mesh",
                "world_scale": 1.2
              },
              {
                "type": "area",
                "id": "village",
                "name": "Alderbrook",
                "camera": { "preset": "isometric" },
                "tilemap": {
                  "tileset": "tt-art:village_tiles",
                  "roof_layer": 1,
                  "layers": [
                    [
                      "........",
                      "........",
                      "........",
                      "........",
                      "........",
                      "........"
                    ],
                    [
                      "        ",
                      "        ",
                      "  RRR   ",
                      "  RRR   ",
                      "  RRR   ",
                      "        "
                    ]
                  ]
                },
                "roofs": [
                  { "id": "bakery_roof", "rect": [2, 2, 3, 3] }
                ],
                "cells": [
                  { "at": [6, 3], "prefab": { "prefab": "tt-art:anvil" } }
                ],
                "objects": [
                  {
                    "id": "bakery_counter",
                    "name": "Bakery Counter",
                    "at": [3, 3],
                    "surface_y": 0.78,
                    "surface_slots": [[-0.25, -0.15], [0.25, 0.15]]
                  }
                ],
                "floor_items": [
                  { "at": [3, 3], "item": "tt-camp:bread" },
                  { "at": [6, 3], "item": "rules:sword" }
                ],
                "entries": { "start": { "at": [1, 1], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Tabletop Test",
                "start": { "area": "tt-camp:village", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);
        return camp;
    }

    [Fact]
    public void ContinuousAreaTeleportWithActors_SessionProjectionBuildsWithoutIntToDoubleError()
    {
        using TempModules scratch = new();
        Rules.WriteSmallRuleset(scratch);
        scratch.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }""");

        string art = scratch.Module("tp-art", "assets");
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(art, "actor.png"));
        scratch.Write("tp-art/art.json", """
            [
              {
                "type": "asset",
                "id": "townsfolk_sheet",
                "media": "sheet",
                "file": "actor.png",
                "frame_size": [32, 32],
                "faces": "right",
                "height": 1.6,
                "animations": { "idle": { "frames": [0], "fps": 1 } }
              }
            ]
            """);

        string camp = scratch.Module("tp-camp", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("tp-art", "*")}");
        scratch.Write("tp-camp/hero.json", """
            { "type": "character", "id": "hero", "name": "Avatar",
              "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 } } },
              "stats": { "str": 12 },
              "progression": { "creation": "rules:c", "levels": [{ "class": "rules:warrior", "gain": 10 }], "experience": 0 } }
            """);
        scratch.Write("tp-camp/campaign.json", """
            [
              {
                "type": "event",
                "id": "talk_tilda",
                "kind": "text",
                "text": "Good day!"
              },
              {
                "type": "event",
                "id": "go_cottage",
                "kind": "teleport",
                "area": "tp-camp:cove",
                "entry": "cottage"
              },
              {
                "type": "event",
                "id": "go_gatehouse",
                "kind": "teleport",
                "area": "tp-camp:cove",
                "entry": "gatehouse"
              },
              {
                "type": "area",
                "id": "cove",
                "name": "Cove",
                "continuous": {},
                "map": [
                  "+--+--+--+--+--+--+",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+--+--+--+--+--+--+"
                ],
                "entries": {
                  "start": { "at": [1, 1], "facing": "east" },
                  "cottage": { "at": [2, 2], "facing": "north" },
                  "gatehouse": { "at": [4, 4], "facing": "south" }
                },
                "characters": [
                  { "id": "tilda", "name": "Tilda", "position": { "at": [3, 2] }, "look": { "sprite": "tp-art:townsfolk_sheet" }, "services": { "talk": "tp-camp:talk_tilda" } }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Cove Teleport Repro",
                "start": { "area": "tp-camp:cove", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);

        string rulesPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "rules"), scratch);
        string artPak = EngineContentTests.Pack(art, scratch);
        string campPak = EngineContentTests.Pack(camp, scratch);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = new(new ModuleLibrary(_ =>
            [
                ProductContentBundle.OpenContainer(engine.Content, rulesPak),
                ProductContentBundle.OpenContainer(engine.Content, artPak),
                ProductContentBundle.OpenContainer(engine.Content, campPak),
            ]));
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "1" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            // Build projection at start, after first teleport (go_cottage), and after second teleport (go_gatehouse).
            JsonObject initial = SessionProjection.Build(session);
            JsonObject initialMap = Assert.IsType<JsonObject>(initial["continuousMap"]);
            JsonArray initialActors = Assert.IsType<JsonArray>(initialMap["actors"]);
            JsonObject tildaInitial = Assert.IsType<JsonObject>(Assert.Single(initialActors));
            Assert.Equal("tp-camp.cove.tilda", tildaInitial["id"]!.GetValue<string>());
            Assert.Equal(3.0, tildaInitial["x"]!.GetValue<double>(), 3);
            Assert.Equal(2.0, tildaInitial["y"]!.GetValue<double>(), 3);

            Definition goCottage = session.Rules!.Find(DefinitionTypes.Event, "tp-camp:go_cottage", out _)!;
            Assert.True(session.TriggerEvent(engine, goCottage));
            JsonObject afterCottage = SessionProjection.Build(session);
            Assert.NotNull(afterCottage["continuousMap"]!["actors"]);

            Definition goGatehouse = session.Rules.Find(DefinitionTypes.Event, "tp-camp:go_gatehouse", out _)!;
            Assert.True(session.TriggerEvent(engine, goGatehouse));
            JsonObject afterGatehouse = SessionProjection.Build(session);
            JsonArray gatehouseActors = Assert.IsType<JsonArray>(afterGatehouse["continuousMap"]!["actors"]);
            JsonObject tildaAfter = Assert.IsType<JsonObject>(Assert.Single(gatehouseActors));
            Assert.Equal(3.0, tildaAfter["x"]!.GetValue<double>(), 3);
            Assert.Equal(2.0, tildaAfter["y"]!.GetValue<double>(), 3);
        });
    }

    [Fact]
    public void ParahumanBundleRuntime_CandidatePathsAndFailureDiagnostics()
    {
        // Built-in simple module directory prefixes moduleLocation before falling back to raw path.
        IReadOnlyList<string> builtIn = ParahumanBundleRuntime.CandidateContentPaths("cove-slice-art", "people/parahuman/base/manifest.json");
        Assert.Equal(
            ["cove-slice-art/people/parahuman/base/manifest.json", "people/parahuman/base/manifest.json"],
            builtIn);

        // Already-prefixed or non-simple paths are not double-prefixed.
        Assert.Equal(
            ["cove-slice-art/people/base.json"],
            ParahumanBundleRuntime.CandidateContentPaths("cove-slice-art", "cove-slice-art/people/base.json"));
        Assert.Equal(
            ["people/base.json"],
            ParahumanBundleRuntime.CandidateContentPaths("/tmp/ext/cove-slice-art.rpak", "people/base.json"));

        // Failing to open a missing clip pack emits a clear diagnostic naming the bundle and candidates (never silent).
        List<string> warnings = [];
        Action<string>? previousSink = ParahumanBundleRuntime.DiagnosticSink;
        ParahumanBundleRuntime.DiagnosticSink = warnings.Add;
        try
        {
            using TempModules scratch = new();
            string art = scratch.Module("ph-miss", "assets");
            ModuleSource source = new DirectoryModuleSource(art);
            using EngineTestHost host = EngineTestHost.Create();
            host.Call(engine =>
            {
                ParahumanBundleRuntime? opened = ParahumanBundleRuntime.TryOpen(
                    engine,
                    new EmptyModuleReader(),
                    "ph-miss:britannia_folk",
                    source,
                    "people/parahuman/base/manifest.json",
                    [],
                    "people/parahuman/missing.clips.glb");
                Assert.Null(opened);
            });
        }
        finally
        {
            ParahumanBundleRuntime.DiagnosticSink = previousSink;
        }

        Assert.Contains(warnings, w =>
            w.Contains("[parahuman]", StringComparison.Ordinal)
            && w.Contains("ph-miss:britannia_folk", StringComparison.Ordinal)
            && w.Contains("people/parahuman/missing.clips.glb", StringComparison.Ordinal));
    }

    [Fact]
    public void ParahumanBundleRuntime_OpensBaseAndOverlayFromExternalRpakContainer()
    {
        using TempModules scratch = new();
        string art = scratch.Module("ph-ext", "assets");
        scratch.Write("ph-ext/people/parahuman/base/manifest.json", """
            {
              "schema": "parahuman-data/1",
              "boneMap": "bone-map.json",
              "facesIndex": "faces/index.json",
              "garmentsIndex": "garments/index.json",
              "wardrobeIndex": "wardrobe/index.json"
            }
            """);
        scratch.Write("ph-ext/people/parahuman/base/bone-map.json", """
            {
              "schema": "parahuman-bone-map/1",
              "sourceProfile": "mpfb2-125",
              "targetProfile": "mixamo-22+eyes",
              "maxWeightsPerVertex": 4,
              "rollupPolicy": "walk-parent-chain",
              "joints": [
                { "index": 0, "id": "mixamorig:Hips", "parent": null, "mpfb": ["pelvis"] }
              ],
              "expressions": [],
              "eyeLookLimitsDeg": { "yawMin": -26.0, "yawMax": 26.0, "pitchMin": -16.0, "pitchMax": 16.0 }
            }
            """);
        scratch.Write("ph-ext/people/parahuman/base/faces/index.json", """{ "schema": "parahuman-faces-index/1", "layers": [] }""");
        scratch.Write("ph-ext/people/parahuman/base/garments/index.json", """{ "schema": "parahuman-garments-index/1", "textures": [] }""");
        scratch.Write("ph-ext/people/parahuman/base/wardrobe/index.json", """{ "schema": "parahuman-wardrobe-index/1", "pieces": [] }""");
        scratch.Write("ph-ext/people/parahuman/overlay/manifest.json", """
            {
              "schema": "parahuman-overlay/1",
              "id": "ext-overlay",
              "label": "External Overlay",
              "version": 1,
              "wardrobeIndex": "wardrobe/index.json",
              "garmentsIndex": "garments/index.json"
            }
            """);
        scratch.Write("ph-ext/people/parahuman/overlay/wardrobe/index.json", """{ "schema": "parahuman-wardrobe-index/1", "pieces": [] }""");
        scratch.Write("ph-ext/people/parahuman/overlay/garments/index.json", """{ "schema": "parahuman-garments-index/1", "textures": [] }""");

        // Pack into an external .rpak container — never present in product content/.
        string artPak = EngineContentTests.Pack(art, scratch);

        List<string> warnings = [];
        Action<string>? previousSink = ParahumanBundleRuntime.DiagnosticSink;
        ParahumanBundleRuntime.DiagnosticSink = warnings.Add;
        try
        {
            using EngineTestHost host = EngineTestHost.Create();
            host.Call(engine =>
            {
                ModuleLibrary library = new(_ => [ProductContentBundle.OpenContainer(engine.Content, artPak)]);
                string location = library.NewestBundleOf("ph-ext")!;
                ModuleSet loaded = library.Load(location, []);
                Assert.True(loaded.IsValid, string.Join(Environment.NewLine, loaded.Diagnostics.Select(d => d.Message)));
                ModuleSource bundleSource = loaded.Root!.Source;

                CharacterBundleHandle? opened = ParahumanBundleRuntime.TryOpenCharacterBundle(
                    engine,
                    library,
                    "ph-ext:folk",
                    bundleSource,
                    "people/parahuman/base/manifest.json");
                Assert.Null(opened);

                // Calling TryExtendCharacterBundle with an unknown handle still proves
                // ExtendBundleFromContent was invoked with the .rpak ContentReference.
                bool extended = ParahumanBundleRuntime.TryExtendCharacterBundle(
                    engine,
                    library,
                    new CharacterBundleHandle(0),
                    "ph-ext:folk",
                    bundleSource,
                    "people/parahuman/overlay/manifest.json");
                Assert.False(extended);
            });
        }
        finally
        {
            ParahumanBundleRuntime.DiagnosticSink = previousSink;
        }

        // OpenBundleFromContent read manifest.json and sibling bone-map.json out of the external .rpak
        // container (advancing all the way to checking for binary mesh.aspack), rather than failing
        // on product-content lookup.
        Assert.Contains(warnings, w =>
            w.Contains("Characters.OpenBundleFromContent", StringComparison.Ordinal)
            && w.Contains("mesh.aspack", StringComparison.Ordinal));
        Assert.Contains(warnings, w =>
            w.Contains("Characters.ExtendBundleFromContent", StringComparison.Ordinal));
    }

    private sealed class EmptyModuleReader : IModuleReader
    {
        public T? ReadModule<T>(string location, Func<ProductContentBundle, T> read)
            where T : class => null;
    }
}
