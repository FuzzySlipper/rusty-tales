using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using Xunit;

namespace RustyTales.Tests;

[Collection("Engine")]
public sealed class VignettesAndPortraitsTests
{
    private static readonly string RepoRoot = Rules.RepositoryRoot;

    [Fact]
    public void Vignette_Schema_And_Validation_Enforce_Rules()
    {
        using StringWriter sw = new();
        Assert.Equal(0, TalesCli.Run(["schema", "vignette", "--json"], sw, RepoRoot));
        using JsonDocument doc = JsonDocument.Parse(sw.ToString());
        Assert.Equal("vignette", doc.RootElement.GetProperty("name").GetString());

        // Invalid vignette inside a ruleset + bad layer properties
        using TempModules scratch = new();
        string dir = Path.Combine(scratch.Root, "bad-vig-rules");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "module.json"), """
            {
              "format": 1,
              "id": "bad-vig-rules",
              "version": "0.1.0",
              "kind": "ruleset",
              "title": "Bad Vignette Rules",
              "requires": [],
              "provenance": "Test fixture"
            }
            """);
        File.WriteAllText(Path.Combine(dir, "vignettes.json"), """
            [
              {
                "type": "vignette",
                "id": "broken_plate",
                "duration": 0,
                "fade_in": -1,
                "layers": []
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(dir, []);
        Assert.Contains(set.Diagnostics, d => d.Rule == "vignette.module-kind");
        Assert.Contains(set.Diagnostics, d => d.Rule == "vignette.duration");
        Assert.Contains(set.Diagnostics, d => d.Rule == "vignette.fade");
        Assert.Contains(set.Diagnostics, d => d.Rule == "vignette.layers");
    }

    [Fact]
    public void PortraitResolver_Prioritizes_States_With_Graceful_Fallback()
    {
        string modulesRoot = Path.Combine(RepoRoot, "modules");
        ModuleSet delve = ModuleLoader.Load(Path.Combine(Rules.FixturesRoot, "test-delve"), Rules.TestSearchPaths);
        Assert.Empty(delve.Diagnostics);
        RuleSet rules = delve.Rules!;

        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        List<Character> party = CampaignRunner.StartingParty(rules, campaign)!;
        Character roland = party.First(c => c.Name == "Roland");

        // Normal full HP -> base portrait
        ResolvedPortrait? normal = PortraitResolver.Resolve(rules, roland, vitalCurrent: 18m, vitalMax: 18m);
        Assert.NotNull(normal);
        Assert.Equal("normal", normal!.State);
        Assert.Equal("test-rig-art:knight_portrait", normal.Asset.QualifiedId);
        Assert.False(normal.IsVariant);

        // Hurt (<= 65%) -> knight_portrait_hurt
        ResolvedPortrait? hurt = PortraitResolver.Resolve(rules, roland, vitalCurrent: 10m, vitalMax: 18m);
        Assert.NotNull(hurt);
        Assert.Equal("hurt", hurt!.State);
        Assert.Equal("test-rig-art:knight_portrait_hurt", hurt.Asset.QualifiedId);
        Assert.True(hurt.IsVariant);

        // Critical (<= 25%) -> knight_portrait_critical
        ResolvedPortrait? crit = PortraitResolver.Resolve(rules, roland, vitalCurrent: 3m, vitalMax: 18m);
        Assert.NotNull(crit);
        Assert.Equal("critical", crit!.State);
        Assert.Equal("test-rig-art:knight_portrait_critical", crit.Asset.QualifiedId);
        Assert.True(crit.IsVariant);

        // Active condition with explicit variant (guarding) wins over hurt
        ResolvedPortrait? guard = PortraitResolver.Resolve(rules, roland, vitalCurrent: 10m, vitalMax: 18m, activeConditions: ["guarding"]);
        Assert.NotNull(guard);
        Assert.Equal("guarding", guard!.State);
        Assert.Equal("test-rig-art:knight_portrait_guarding", guard.Asset.QualifiedId);
        Assert.True(guard.IsVariant);

        // Dead overrides everything
        ResolvedPortrait? dead = PortraitResolver.Resolve(rules, roland, defeated: true, vitalCurrent: 0m, vitalMax: 18m, activeConditions: ["guarding"]);
        Assert.NotNull(dead);
        Assert.Equal("dead", dead!.State);
        Assert.Equal("test-rig-art:knight_portrait_dead", dead.Asset.QualifiedId);
        Assert.True(dead.IsVariant);

        // Unknown condition with no explicit variant falls back cleanly to base portrait while preserving semantic state
        ResolvedPortrait? unknownCond = PortraitResolver.Resolve(rules, roland, vitalCurrent: 18m, vitalMax: 18m, activeConditions: ["blessed"]);
        Assert.NotNull(unknownCond);
        Assert.Equal("blessed", unknownCond!.State);
        Assert.Equal("test-rig-art:knight_portrait", unknownCond.Asset.QualifiedId);
        Assert.False(unknownCond.IsVariant);
    }

    [Fact]
    public void Portrait_Cli_Crop_And_States_Produce_Valid_Rgba_Pngs()
    {
        using TempModules scratch = new();
        string tmp = scratch.Root;
        string sheetPath = Path.Combine(Rules.FixturesRoot, "test-rig-art", "sprites", "dread_knight.png");
        string croppedPath = Path.Combine(tmp, "dread_bust.png");

        using StringWriter cropOut = new();
        int cropExit = TalesCli.Run([
            "portrait", "crop", sheetPath,
            "--out", croppedPath,
            "--frame-size", "203x192",
            "--size", "96",
            "--head-ratio", "0.45",
            "--json",
        ], cropOut, RepoRoot);
        Assert.Equal(0, cropExit);
        Assert.True(File.Exists(croppedPath));
        using JsonDocument cropDoc = JsonDocument.Parse(cropOut.ToString());
        Assert.True(cropDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(96, cropDoc.RootElement.GetProperty("width").GetInt32());
        Assert.Equal(96, cropDoc.RootElement.GetProperty("height").GetInt32());

        using StringWriter statesOut = new();
        int statesExit = TalesCli.Run([
            "portrait", "states", croppedPath,
            "--out-dir", tmp,
            "--prefix", "dread_bust",
            "--states", "hurt,dead,guarding",
            "--json",
        ], statesOut, RepoRoot);
        Assert.Equal(0, statesExit);
        Assert.True(File.Exists(Path.Combine(tmp, "dread_bust_hurt.png")));
        Assert.True(File.Exists(Path.Combine(tmp, "dread_bust_dead.png")));
        Assert.True(File.Exists(Path.Combine(tmp, "dread_bust_guarding.png")));
    }

    [Fact]
    public void WizardryDelve_Graph_Exports_Vignette_With_Layers_And_Fx()
    {
        string modulesRoot = Path.Combine(RepoRoot, "modules");
        ModuleSet delve = ModuleLoader.Load(Path.Combine(Rules.FixturesRoot, "test-delve"), Rules.TestSearchPaths);
        Assert.Empty(delve.Diagnostics);

        ModuleGraph graph = ModuleGraphBuilder.Build(delve);
        Assert.NotNull(graph.Vignettes);
        GraphVignette vig = Assert.Single(graph.Vignettes!, v => v.Id == "test-rig-art:catacomb_intro_vignette");
        Assert.Equal(4, vig.LayerAssets.Count);
        Assert.Contains("test-rig-art:catacomb_embers", vig.Fx);
        Assert.Contains("event:test-delve:intro", vig.UsedBy);
        Assert.Equal("test-rig-art:sanctum", vig.FallbackAsset);
    }

    [Fact]
    public void Game_SceneView_Renders_Vignette_And_Projects_Reactive_Portraits()
    {
        string modulesRoot = Path.Combine(RepoRoot, "modules");
        using TempModules scratch = new();
        List<string> containers = new[] { "wizardry-rules", "test-rig-art", "test-delve" }
            .Select(id =>
            {
                string rpak = Path.Combine(scratch.Root, $"{id}.rpak");
                Assert.Null(ContentPacker.Pack(Rules.TestModulePath(id), rpak));
                return rpak;
            })
            .ToList();

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions
        {
            Content = new Dictionary<string, ReadOnlyMemory<byte>>
            {
                ["vdtm.wgsl"] = File.ReadAllBytes(Path.Combine(Rules.GameContentRoot, "vdtm.wgsl")),
            },
        });
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            using SceneView scene = new(engine, library);
            using UiImages uiImages = new(engine, library);

            CampaignChoice delve = Assert.Single(session.Campaigns, c => c.Id == "test-delve");
            Run(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = delve.Bundle, seed = "42" }));
            Run(session, engine, """{ "action": "begin" }""");
            Assert.Equal(Screen.Play, session.Screen);

            // Intro event shows layered vignette catacomb_intro_vignette!
            scene.Show(session);
            Assert.True(scene.Vignette.IsActive);
            Assert.Equal("test-rig-art:catacomb_intro_vignette", scene.Vignette.ActiveVignette?.QualifiedId);

            JsonObject introProj = SessionProjection.Build(session, uiImages.Url);
            Assert.Equal("test-rig-art:catacomb_intro_vignette", introProj["vignette"]?["id"]?.GetValue<string>());

            // Moving forward clears the intro vignette cleanly
            session.Execute(engine, "forward");
            scene.Show(session);
            Assert.False(scene.Vignette.IsActive);

            // Damage Roland and verify reactive portrait switches from normal -> hurt -> critical -> dead
            Character roland = session.Runner!.State.Party.First(c => c.Name == "Roland");
            JsonObject healthyProj = SessionProjection.Build(session, uiImages.Url);
            JsonObject healthyRoland = healthyProj["party"]!.AsArray().Select(n => n!.AsObject()).First(m => m["name"]!.GetValue<string>() == "Roland");
            Assert.Equal("normal", healthyRoland["portraitState"]!.GetValue<string>());
            string normalUrl = healthyRoland["portraitPicture"]!["url"]!.GetValue<string>();

            roland.Tracks["hp"].Current = 9m; // 9/18 = 50% -> hurt
            JsonObject hurtProj = SessionProjection.Build(session, uiImages.Url);
            JsonObject hurtRoland = hurtProj["party"]!.AsArray().Select(n => n!.AsObject()).First(m => m["name"]!.GetValue<string>() == "Roland");
            Assert.Equal("hurt", hurtRoland["portraitState"]!.GetValue<string>());
            string hurtUrl = hurtRoland["portraitPicture"]!["url"]!.GetValue<string>();
            Assert.NotEqual(normalUrl, hurtUrl);

            roland.Tracks["hp"].Current = 3m; // 3/18 = 16.7% -> critical
            JsonObject critProj = SessionProjection.Build(session, uiImages.Url);
            JsonObject critRoland = critProj["party"]!.AsArray().Select(n => n!.AsObject()).First(m => m["name"]!.GetValue<string>() == "Roland");
            Assert.Equal("critical", critRoland["portraitState"]!.GetValue<string>());
            string critUrl = critRoland["portraitPicture"]!["url"]!.GetValue<string>();
            Assert.NotEqual(hurtUrl, critUrl);

            roland.Tracks["hp"].Current = 0m; // 0/18 -> dead
            JsonObject deadProj = SessionProjection.Build(session, uiImages.Url);
            JsonObject deadRoland = deadProj["party"]!.AsArray().Select(n => n!.AsObject()).First(m => m["name"]!.GetValue<string>() == "Roland");
            Assert.Equal("dead", deadRoland["portraitState"]!.GetValue<string>());
            string deadUrl = deadRoland["portraitPicture"]!["url"]!.GetValue<string>();
            Assert.NotEqual(critUrl, deadUrl);
        });
    }

    private static void Run(GameSession session, IEngineContext engine, string payload)
    {
        using JsonDocument doc = JsonDocument.Parse(payload);
        GameCommands.Run(session, engine, doc.RootElement);
    }
}
