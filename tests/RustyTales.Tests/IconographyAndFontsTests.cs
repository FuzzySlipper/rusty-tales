using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using Xunit;

namespace RustyTales.Tests;

[Collection("Engine")]
public sealed class IconographyAndFontsTests
{
    private static readonly string RepoRoot = Rules.RepositoryRoot;

    [Fact]
    public void Schema_Documents_Fonts_Skin_MicroAssets_And_Icon_Figures()
    {
        using StringWriter mediaSw = new();
        Assert.Equal(0, TalesCli.Run(["schema", "media", "--json"], mediaSw, RepoRoot));
        Assert.Contains("\"font\"", mediaSw.ToString());

        using StringWriter skinSw = new();
        Assert.Equal(0, TalesCli.Run(["schema", "skin", "--json"], skinSw, RepoRoot));
        string skinJson = skinSw.ToString();
        Assert.Contains("\"body_font\"", skinJson);
        Assert.Contains("\"heading_font\"", skinJson);
        Assert.Contains("\"mono_font\"", skinJson);
        Assert.Contains("\"reticle\"", skinJson);
        Assert.Contains("\"cursor\"", skinJson);
        Assert.Contains("\"marker\"", skinJson);

        using StringWriter figSw = new();
        Assert.Equal(0, TalesCli.Run(["schema", "figure", "--json"], figSw, RepoRoot));
        string figJson = figSw.ToString();
        Assert.Contains("\"spell\"", figJson);
        Assert.Contains("\"condition\"", figJson);
        Assert.Contains("\"action\"", figJson);
        Assert.Contains("\"track\"", figJson);
        Assert.Contains("\"currency\"", figJson);
    }

    [Fact]
    public void Font_Asset_Validation_Rejects_Bad_Magic_And_Wrong_Slot()
    {
        using TempModules scratch = new();
        string dir = Path.Combine(scratch.Root, "bad-font-art");
        Directory.CreateDirectory(Path.Combine(dir, "fonts"));
        File.WriteAllText(Path.Combine(dir, "fonts", "fake.ttf"), "NOT_A_FONT_HEADER");
        File.WriteAllText(Path.Combine(dir, "module.json"), """
            {
              "format": 1,
              "id": "bad-font-art",
              "version": "0.1.0",
              "kind": "assets",
              "title": "Bad Font Art",
              "requires": [],
              "provenance": "Test fixture"
            }
            """);
        File.WriteAllText(Path.Combine(dir, "assets.json"), """
            [
              { "type": "asset", "id": "bad_font", "media": "font", "file": "fonts/fake.ttf", "sampling": "linear" },
              {
                "type": "skin",
                "id": "broken_skin",
                "name": "Broken",
                "panel": "bad_font"
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(dir, []);
        Assert.Contains(set.Diagnostics, d => d.Rule == "asset.font" && d.JsonPath!.EndsWith(".file", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "asset.font" && d.JsonPath!.EndsWith(".sampling", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "reference.media" && d.JsonPath!.EndsWith(".panel", StringComparison.Ordinal));
    }

    [Fact]
    public void Icon_Cli_Init_Export_And_Check_Read_Style_Profile()
    {
        using TempModules scratch = new();
        string dir = Path.Combine(scratch.Root, "icon-lab");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "module.json"), """
            {
              "format": 1,
              "id": "icon-lab",
              "version": "0.1.0",
              "kind": "assets",
              "title": "Icon Lab",
              "requires": [],
              "provenance": "Test fixture"
            }
            """);

        // Init style.json first so icon init inherits defaults
        using StringWriter styleSw = new();
        Assert.Equal(0, TalesCli.Run(["style", "init", dir, "--json"], styleSw, RepoRoot));

        using StringWriter initSw = new();
        Assert.Equal(0, TalesCli.Run(["icon", "init", dir, "--size", "48", "--json"], initSw, RepoRoot));
        using JsonDocument initDoc = JsonDocument.Parse(initSw.ToString());
        Assert.True(initDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(initDoc.RootElement.GetProperty("styleFound").GetBoolean());

        // Copy a real crisp icon painting to satisfy the scaffolded example_spell entry
        File.Copy(
            Path.Combine(RepoRoot, "modules", "wizardry-art", "icons", "spell_firebolt.png"),
            Path.Combine(dir, "source", "icons", "paintings", "example_spell.png"),
            overwrite: true);

        using StringWriter expSw = new();
        Assert.Equal(0, TalesCli.Run(["icon", "export", dir, "--json"], expSw, RepoRoot));
        using JsonDocument expDoc = JsonDocument.Parse(expSw.ToString());
        Assert.True(expDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(1, expDoc.RootElement.GetProperty("exportedCount").GetInt32());
        Assert.True(File.Exists(Path.Combine(dir, "icons", "example_spell.png")));

        using StringWriter chkSw = new();
        Assert.Equal(0, TalesCli.Run(["icon", "check", dir, "--display-size", "24", "--strict", "--json"], chkSw, RepoRoot));
        using JsonDocument chkDoc = JsonDocument.Parse(chkSw.ToString());
        Assert.True(chkDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(1, chkDoc.RootElement.GetProperty("passed").GetInt32());
    }

    [Fact]
    public void Contrasting_Modules_Load_Custom_Fonts_And_Project_Icons_Through_Engine_UiFonts()
    {
        string modulesRoot = Path.Combine(RepoRoot, "modules");
        using TempModules scratch = new();
        List<string> containers = new[] { "wizardry-rules", "wizardry-art", "wizardry-delve", "jrpg-rules", "jrpg-art", "crystal-keep" }
            .Select(id =>
            {
                string rpak = Path.Combine(scratch.Root, $"{id}.rpak");
                Assert.Null(ContentPacker.Pack(Path.Combine(modulesRoot, id), rpak));
                return rpak;
            })
            .ToList();

        // Graph exposes custom fonts & reticles on both contrasting skins
        ModuleSet wizSet = ModuleLoader.Load(Path.Combine(modulesRoot, "wizardry-delve"), [modulesRoot]);
        ModuleGraph wizGraph = ModuleGraphBuilder.Build(wizSet);
        GraphSkin grimoire = Assert.Single(wizGraph.Skins, s => s.LocalId == "grimoire");
        Assert.Equal("wizardry-art:grimoire_heading_font", grimoire.HeadingFont);
        Assert.Equal("wizardry-art:grimoire_body_font", grimoire.BodyFont);
        Assert.Equal("wizardry-art:reticle_grimoire", grimoire.ReticleAsset);

        ModuleSet jrpgSet = ModuleLoader.Load(Path.Combine(modulesRoot, "crystal-keep"), [modulesRoot]);
        ModuleGraph jrpgGraph = ModuleGraphBuilder.Build(jrpgSet);
        GraphSkin crystal = Assert.Single(jrpgGraph.Skins, s => s.LocalId == "crystal");
        Assert.Equal("jrpg-art:crystal_heading_font", crystal.HeadingFont);
        Assert.Equal("jrpg-art:crystal_body_font", crystal.BodyFont);
        Assert.Equal("jrpg-art:reticle_crystal", crystal.ReticleAsset);

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions
        {
            Content = new Dictionary<string, ReadOnlyMemory<byte>>
            {
                ["vdtm.wgsl"] = File.ReadAllBytes(Path.Combine(modulesRoot, "vdtm.wgsl")),
            },
        });
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            using UiImages uiImages = new(engine, library);
            using UiFonts uiFonts = new(engine, library);

            // 1. Wizardry Delve (Gothic Grimoire fonts, reticle, spell/action/condition icons)
            CampaignChoice delve = Assert.Single(session.Campaigns, c => c.Id == "wizardry-delve");
            Run(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = delve.Bundle, seed = "42" }));
            Run(session, engine, """{ "action": "begin" }""");
            session.TriggerEvent(engine, session.Set!.Rules!.Find(DefinitionTypes.Event, "boss_fight", out _)!);
            Assert.Equal(Screen.Combat, session.Screen);

            JsonObject wizProj = SessionProjection.Build(session, uiImages.Url, uiFonts.Url);
            JsonObject wizFonts = wizProj["skin"]!["fonts"]!.AsObject();
            string wizHeadingUrl = wizFonts["heading"]!["url"]!.GetValue<string>();
            string wizBodyUrl = wizFonts["body"]!["url"]!.GetValue<string>();
            Assert.False(string.IsNullOrWhiteSpace(wizHeadingUrl));
            Assert.False(string.IsNullOrWhiteSpace(wizBodyUrl));
            Assert.NotNull(wizProj["skin"]!["reticle"]?["url"]);

            JsonArray wizActions = wizProj["fight"]!["decision"]!["actions"]!.AsArray();
            Assert.Contains(wizActions, a => a!["iconPicture"]?["url"] is not null);

            // Use Parry to apply Guarding condition and verify conditionIcons projects cond_guarding_icon!
            JsonObject parryChoice = wizActions.Select(a => a!.AsObject()).First(a => a["actionId"]!.GetValue<string>().Contains("guard"));
            string actorId = wizProj["fight"]!["decision"]!["actorId"]!.GetValue<string>();
            string[] parryTargets = parryChoice["targets"]!.AsArray().Select(t => t!["id"]!.GetValue<string>()).Take(1).ToArray();
            Run(session, engine, JsonSerializer.Serialize(new { action = "combat-action", actor = actorId, choice = parryChoice["id"]!.GetValue<string>(), targets = parryTargets }));

            JsonObject afterParry = SessionProjection.Build(session, uiImages.Url, uiFonts.Url);
            JsonObject guardedMember = afterParry["fight"]!["members"]!.AsArray().Select(m => m!.AsObject()).First(m => m["id"]!.GetValue<string>() == actorId);
            Assert.Equal("guarding", guardedMember["portraitState"]!.GetValue<string>());
            JsonArray condIcons = guardedMember["conditionIcons"]!.AsArray();
            Assert.NotEmpty(condIcons);
            Assert.NotNull(condIcons[0]!["iconPicture"]?["url"]);

            // 2. Crystal Keep (Space Grotesk fonts, crystal reticle, JRPG spell/action icons)
            session.Quit();
            CampaignChoice keep = Assert.Single(session.Campaigns, c => c.Id == "crystal-keep");
            Run(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = keep.Bundle, seed = "42" }));
            Run(session, engine, """{ "action": "begin" }""");
            session.TriggerEvent(engine, session.Set!.Rules!.Find(DefinitionTypes.Event, "slime_fight", out _)!);
            Assert.Equal(Screen.Combat, session.Screen);

            JsonObject jrpgProj = SessionProjection.Build(session, uiImages.Url, uiFonts.Url);
            JsonObject jrpgFonts = jrpgProj["skin"]!["fonts"]!.AsObject();
            string jrpgHeadingUrl = jrpgFonts["heading"]!["url"]!.GetValue<string>();
            string jrpgBodyUrl = jrpgFonts["body"]!["url"]!.GetValue<string>();
            Assert.False(string.IsNullOrWhiteSpace(jrpgHeadingUrl));
            Assert.False(string.IsNullOrWhiteSpace(jrpgBodyUrl));
            Assert.NotEqual(wizHeadingUrl, jrpgHeadingUrl);
            Assert.NotNull(jrpgProj["skin"]!["reticle"]?["url"]);

            JsonArray jrpgActions = jrpgProj["fight"]!["decision"]!["actions"]!.AsArray();
            Assert.Contains(jrpgActions, a => a!["iconPicture"]?["url"] is not null);
        });
    }

    private static void Run(GameSession session, IEngineContext engine, string payload)
    {
        using JsonDocument doc = JsonDocument.Parse(payload);
        GameCommands.Run(session, engine, doc.RootElement);
    }
}
