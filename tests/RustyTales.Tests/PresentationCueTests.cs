using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>
/// The named presentation cues a script calls (<c>set_atmosphere</c>, <c>set_decal</c>, <c>camera_cue</c>,
/// <c>change_cells</c>): checked against what's loaded, recorded headlessly as facts or saved state, and
/// read back after a save.
/// </summary>
public sealed class PresentationCueTests
{
    private const string Script = """
        command("dusk", function () {
          op({ op: "set_atmosphere", fog: { mode: "exponential", color: "#3a2a40", density: 0.3 }, sky: { color: "#1a1024", horizon: "#5a3050" }, transition: 4 });
        });
        command("rain", function () {
          op({ op: "set_atmosphere", precipitation: { drops: 600, shape: "streak" } });
        });
        command("clear-fog", function () {
          op({ op: "set_atmosphere", clear: ["fog"] });
        });
        command("reset", function () {
          op({ op: "set_atmosphere", reset: true });
        });
        command("scorch", function () {
          op({ op: "set_decal", id: "scorch_1", fx: "wizardry-art:firebolt_impact", at: [1, 0], rotation: 30 });
        });
        command("unscorch", function () {
          op({ op: "set_decal", id: "scorch_1", remove: true });
        });
        command("shake", function () {
          op({ op: "camera_cue", cue: "shake", strength: 0.2, duration: 0.5 });
        });
        command("break-wall", function () {
          op({ op: "change_cells", set_walls: [{ at: [1, 0], facing: "east", edge: "open" }] });
        });
        command("bad-decal", function () {
          op({ op: "set_decal", id: "x", fx: "cue-test:plain_glow" });
        });
        command("bad-colour", function () {
          op({ op: "set_atmosphere", sky: { color: "dusk" } });
        });
        command("bad-field", function () {
          op({ op: "camera_cue", cue: "shake", strenght: 0.2 });
        });
        command("bad-cell", function () {
          op({ op: "change_cells", open_cells: [[9, 0]] });
        });
        command("bad-edge", function () {
          op({ op: "change_cells", set_walls: [{ id: "nowhere", edge: "open" }] });
        });
        command("bad-shake", function () {
          op({ op: "camera_cue", cue: "shake", strength: 4 });
        });
        """;

    [Fact]
    public void Script_cues_are_checked_recorded_and_saved()
    {
        using TempModules modules = new();
        string moduleDir = WriteFixture(modules);
        ModuleSet set = ModuleLoader.Load(moduleDir, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.Message)));

        string dts = ScriptDeclarations.Generate(TalesDomains.Default, [], set.LoadOrder.Last().Manifest);
        foreach (string op in new[] { "set_atmosphere", "set_decal", "camera_cue", "change_cells" })
        {
            Assert.Contains($"\"{op}\"", dts);
        }

        RuleSet rules = set.Rules!;
        Definition area = rules.OfType(DefinitionTypes.Area).Single();
        (CampaignState state, CampaignRunner runner) = Start(modules, set);

        // Authored: a clear day.
        Assert.Equal("#6fa8dc", runner.Lighting.EvaluateSky(area).Color);
        Assert.Equal("#ffffff", Resolve(runner, area).ResolvedFogColor);

        Assert.DoesNotContain(runner.Execute("dusk", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact);
        AreaSky sky = runner.Lighting.EvaluateSky(area);
        Assert.Equal("#1a1024", sky.Color);
        Assert.Equal("#5a3050", sky.Horizon);
        ResolvedAreaAtmosphere dusk = Resolve(runner, area);
        Assert.Equal("#3a2a40", dusk.ResolvedFogColor);
        Assert.Equal("exponential", dusk.Fog!.Value.GetProperty("mode").GetString());
        Assert.NotNull(dusk.Wind); // Authored blocks the override doesn't name stay.
        Assert.Equal(4, state.Features.AtmosphereOverrides[area.QualifiedId].Transition);

        Assert.DoesNotContain(runner.Execute("rain", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact);
        Assert.Equal(600, Resolve(runner, area).Precipitation!.Value.GetProperty("drops").GetInt32());
        Assert.Equal("#3a2a40", Resolve(runner, area).ResolvedFogColor); // A later call keeps earlier blocks.

        Assert.DoesNotContain(runner.Execute("scorch", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact);
        ScriptDecal decal = state.Features.ScriptDecals[$"{area.QualifiedId}@scorch_1"];
        Assert.Equal(new ScriptDecal("wizardry-art:firebolt_impact", 1, 0, 30), decal);

        List<PlayFact> shake = runner.Execute("shake", DeterministicRandom.Shared);
        ScriptCameraCueFact cue = Assert.Single(shake.OfType<ScriptCameraCueFact>());
        Assert.Equal("[camera shake 0.2 for 0.5s]", cue.Describe());

        Assert.DoesNotContain(runner.Execute("break-wall", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact);
        Assert.Equal(Edge.Open, runner.Grid.PlayerMap(area).EdgeOf(1, 0, Facing.East));

        // Mistakes name the op, the field and what it takes, and change nothing.
        ulong revision = state.Features.PresentationRevision;
        Assert.Contains("declares no decals", Failure(runner, "bad-decal"));
        Assert.Contains("sky.color must be a hex colour", Failure(runner, "bad-colour"));
        Assert.Contains("$.strenght: 'strenght' isn't a field here", Failure(runner, "bad-field"));
        Assert.Contains("strength must be > 0 and at most 1", Failure(runner, "bad-shake"));
        Assert.Contains("$.open_cells[0] [9,0] is outside cue-test:yard, whose map is 3 by 1", Failure(runner, "bad-cell"));
        Assert.Contains("has no named edge or door \"nowhere\"", Failure(runner, "bad-edge"));
        Assert.Equal("#1a1024", runner.Lighting.EvaluateSky(area).Color);
        Assert.Single(state.Features.ScriptDecals);

        // A save carries the atmosphere, the decal and the opened wall.
        CampaignState reloaded = Reload(state, set);
        CampaignRunner after = new(rules, reloaded);
        Assert.Equal("#1a1024", after.Lighting.EvaluateSky(area).Color);
        Assert.Equal("#3a2a40", Resolve(after, area).ResolvedFogColor);
        Assert.Equal(600, Resolve(after, area).Precipitation!.Value.GetProperty("drops").GetInt32());
        Assert.Equal(4, reloaded.Features.AtmosphereOverrides[area.QualifiedId].Transition);
        Assert.Equal(decal, reloaded.Features.ScriptDecals[$"{area.QualifiedId}@scorch_1"]);
        Assert.Equal(Edge.Open, after.Grid.PlayerMap(area).EdgeOf(1, 0, Facing.East));
        Assert.True(reloaded.Features.PresentationRevision >= revision);

        // Clearing a block goes back to the authored one; reset drops the whole override.
        Assert.DoesNotContain(after.Execute("clear-fog", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact);
        Assert.Equal("#ffffff", Resolve(after, area).ResolvedFogColor);
        Assert.Equal("#1a1024", after.Lighting.EvaluateSky(area).Color);
        Assert.DoesNotContain(after.Execute("reset", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact);
        Assert.Equal("#6fa8dc", after.Lighting.EvaluateSky(area).Color);
        Assert.Null(Resolve(after, area).Precipitation);
        Assert.DoesNotContain(after.Execute("unscorch", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact);
        Assert.Empty(reloaded.Features.ScriptDecals);
    }

    private static ResolvedAreaAtmosphere Resolve(CampaignRunner runner, Definition area) => AreaAtmosphereResolver.Resolve(
        area,
        runner.State.Campaign,
        runner.Lighting.EvaluateSky(area),
        runner.State.Features.AtmosphereOverrides.GetValueOrDefault(area.QualifiedId));

    private static string Failure(CampaignRunner runner, string command)
    {
        List<PlayFact> facts = runner.Execute(command, DeterministicRandom.Shared);
        return Assert.Single(facts.OfType<ScriptFailedFact>()).Reason;
    }

    private static (CampaignState State, CampaignRunner Runner) Start(TempModules modules, ModuleSet set)
    {
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        string heroPath = Path.Combine(modules.Root, "hero.json");
        Assert.Equal(TalesCli.Ok, TalesCli.Run(
            ["character", "new", "--module", "modules/classic", "--class", "fighter", "--race", "human", "--name", "Ada", "--attributes", "str=16,dex=13,con=15,int=10,wis=9,cha=11", "--seed", "2", "--out", heroPath],
            new StringWriter(),
            Rules.RepositoryRoot));
        List<ModuleDiagnostic> problems = [];
        Character hero = CharacterFile.Read(heroPath, set, problems)!;
        Assert.Empty(problems);
        CampaignState state = CampaignRunner.NewState(rules, campaign, [hero], seed: 5);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return (state, runner);
    }

    private static CampaignState Reload(CampaignState state, ModuleSet set)
    {
        byte[] save = Encoding.UTF8.GetBytes(SaveFile.ToJson(state, set));
        List<ModuleDiagnostic> problems = [];
        CampaignState? reloaded = SaveFile.Read(save, "save.json", set, problems);
        Assert.Empty(problems);
        return reloaded!;
    }

    private static string WriteFixture(TempModules modules)
    {
        string moduleDir = modules.Manifest("cue-test", """
        {
          "format": 1,
          "id": "cue-test",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Presentation cue test",
          "provenance": "Original test fixture.",
          "requires": [
            { "id": "classic", "version": "^0.1.0" },
            { "id": "wizardry-art", "version": "^0.1.0" }
          ],
          "scripts": { "files": ["scripts/main.ts"] }
        }
        """);
        modules.Write("cue-test/fx.json", """
        { "type": "fx", "id": "plain_glow", "name": "Plain glow", "lights": [{ "color": "#ffcc88", "intensity": 1.0, "range": 3.0 }] }
        """);
        modules.Write("cue-test/area.json", """
        {
          "type": "area",
          "id": "yard",
          "name": "Yard",
          "map": [
            "+--+--+--+",
            "|     |  |",
            "+--+--+--+"
          ],
          "sky": { "color": "#6fa8dc", "horizon": "#f2c58c" },
          "atmosphere": {
            "fog": { "mode": "linear", "color": "#ffffff", "start": 3, "end": 12 },
            "wind": { "direction": [1, 0], "strength": 0.4 }
          },
          "entries": { "start": { "at": [0, 0], "facing": "east" } }
        }
        """);
        modules.Write("cue-test/campaign.json", """
        { "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 4 }, "start": { "area": "yard", "entry": "start" } }
        """);
        modules.Write("cue-test/scripts/main.ts", Script);
        modules.Write("cue-test/scripts/out/main.js", Script);
        return moduleDir;
    }
}
