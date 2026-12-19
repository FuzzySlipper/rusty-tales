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
        command("sigil", function () {
          op({ op: "set_decal", id: "sigil_1", fx: "wizardry-art:smite_impact", at: [2, 0] });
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
        command("bad-fog", function () {
          op({ op: "set_atmosphere", fog: { mode: "linear", color: "dusk" } });
        });
        command("bad-sky-after-clear", function () {
          op({ op: "set_atmosphere", clear: ["fog", "precipitation"], sky: { color: "dusk" }, transition: 9 });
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
        command("bad-wall-action", function () {
          op({ op: "change_cells", set_walls: [{ at: [1, 0], facing: "east" }] });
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
        Assert.Contains("fog.color must be a hex colour", Failure(runner, "bad-fog"));
        Assert.Contains("sky.color must be a hex colour", Failure(runner, "bad-sky-after-clear"));

        // One decal image per view until rusty-engine #11971: a stamp on a second image is refused.
        string second = Failure(runner, "sigil");
        Assert.Contains("set_decal can't stamp wizardry-art:smite_impact in cue-test:yard: its image wizardry-art:radiant_sigil_tex would join wizardry-art:scorch_mark_tex from the stamp \"scorch_1\" (wizardry-art:firebolt_impact)", second);
        Assert.Contains("rusty-engine #11971", second);
        Assert.Contains("set_decal with remove: true", second);
        Assert.Equal("#3a2a40", Resolve(runner, area).ResolvedFogColor);
        Assert.Equal("exponential", Resolve(runner, area).Fog!.Value.GetProperty("mode").GetString());
        Assert.Equal(600, Resolve(runner, area).Precipitation!.Value.GetProperty("drops").GetInt32());
        Assert.Equal(4, state.Features.AtmosphereOverrides[area.QualifiedId].Transition);
        Assert.Equal(revision, state.Features.PresentationRevision);
        Assert.Contains("$.strenght: 'strenght' isn't a field here", Failure(runner, "bad-field"));
        Assert.Contains("strength must be > 0 and at most 1", Failure(runner, "bad-shake"));
        Assert.Contains("$.open_cells[0] [9,0] is outside cue-test:yard, whose map is 3 by 1", Failure(runner, "bad-cell"));
        Assert.Contains("has no named edge or door \"nowhere\"", Failure(runner, "bad-edge"));
        Assert.Contains("$.set_walls[0] needs \"edge\" (the edge to set), or \"toggle\": true", Failure(runner, "bad-wall-action"));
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

        // With the scorch gone the area shows no decal image, so the sigil may take it.
        Assert.DoesNotContain(after.Execute("sigil", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact);
        Assert.Equal("wizardry-art:smite_impact", Assert.Single(reloaded.Features.ScriptDecals).Value.Fx);
    }

    [Fact]
    public void Authored_data_that_needs_two_decal_images_in_one_view_is_refused()
    {
        using TempModules modules = new();
        string moduleDir = modules.Manifest("decal-test", """
        {
          "format": 1, "id": "decal-test", "kind": "campaign", "version": "1.0.0", "title": "Decal images", "provenance": "Original test fixture.",
          "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "wizardry-art", "version": "^0.1.0" }]
        }
        """);
        modules.Write("decal-test/fx.json", """
        [
          { "type": "fx", "id": "mixed", "name": "Mixed", "decals": [
            { "asset": "wizardry-art:scorch_mark_tex" }, { "asset": "wizardry-art:scorch_mark_tex" }, { "asset": "wizardry-art:radiant_sigil_tex" } ] },
          { "type": "fx", "id": "scorch", "name": "Scorch", "decals": [{ "asset": "wizardry-art:scorch_mark_tex" }] },
          { "type": "fx", "id": "sigil", "name": "Sigil", "decals": [{ "asset": "wizardry-art:radiant_sigil_tex" }] }
        ]
        """);
        modules.Write("decal-test/area.json", """
        [
          {
            "type": "area", "id": "pair", "name": "Pair",
            "map": ["+--+--+", "|     |", "+--+--+"],
            "cells": [{ "at": [0, 0], "fx": [{ "fx": "scorch" }] }, { "at": [1, 0], "fx": [{ "fx": "sigil" }] }],
            "entries": { "start": { "at": [0, 0], "facing": "east" } }
          },
          {
            "type": "area", "id": "alike", "name": "Alike",
            "map": ["+--+--+", "|     |", "+--+--+"],
            "cells": [{ "at": [0, 0], "fx": [{ "fx": "scorch" }] }, { "at": [1, 0], "fx": [{ "fx": "scorch" }] }],
            "entries": { "start": { "at": [0, 0], "facing": "east" } }
          }
        ]
        """);
        modules.Write("decal-test/campaign.json", """
        { "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 4 }, "start": { "area": "alike", "entry": "start" } }
        """);

        ModuleSet set = ModuleLoader.Load(moduleDir, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.Equal(2, set.Diagnostics.Count);
        ModuleDiagnostic fx = Assert.Single(set.Diagnostics, diagnostic => diagnostic.Rule == "fx.decals");
        Assert.Equal("$[0].decals[2].asset", fx.JsonPath);
        Assert.Contains("decal-test:mixed's decals name 2 images (wizardry-art:scorch_mark_tex, wizardry-art:radiant_sigil_tex)", fx.Message);
        Assert.Contains("rusty-engine #11971", fx.Message);
        ModuleDiagnostic area = Assert.Single(set.Diagnostics, diagnostic => diagnostic.Rule == "area.decals");
        Assert.Equal("$[0].cells[1].fx[0].fx", area.JsonPath);
        Assert.Contains("decal-test:pair shows the decal images wizardry-art:scorch_mark_tex (from decal-test:scorch) and wizardry-art:radiant_sigil_tex (from decal-test:sigil)", area.Message);
    }

    private const string TileScript = """
        command("wall-up", function () {
          op({ op: "change_cells", set_tiles: [{ at: [1, 0], tile: "Stone Wall" }] });
        });
        command("bad-tile-name", function () {
          op({ op: "change_cells", set_tiles: [{ at: [2, 0], tile: "#" }, { at: [1, 0], tile: "Lava" }] });
        });
        command("bad-tile-cell", function () {
          op({ op: "change_cells", set_tiles: [{ at: [7, 0], tile: "." }] });
        });
        command("bad-tile-direction", function () {
          op({ op: "change_cells", set_tiles: [{ direction: "west", tile: "." }] });
        });
        command("no-tile-action", function () {
          op({ op: "change_cells", set_tiles: [{ at: [1, 0] }] });
        });
        command("restore", function () {
          op({ op: "change_cells", set_tiles: [{ at: [1, 0], clear: true }] });
        });
        """;

    [Fact]
    public void Change_cells_refuses_tile_entries_it_would_skip_and_keeps_the_map()
    {
        using TempModules modules = new();
        string moduleDir = modules.Manifest("tile-cue", """
        {
          "format": 1,
          "id": "tile-cue",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Tile cue test",
          "provenance": "Original test fixture.",
          "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "placeholder-art", "version": "^0.1.0" }],
          "scripts": { "files": ["scripts/main.ts"] }
        }
        """);
        File.WriteAllBytes(Path.Combine(moduleDir, "tiles.png"), RuntimeTileMutationTests.SolidPng(64, 32, 90, 110, 120));
        modules.Write("tile-cue/map.json", """
        [
          { "type": "asset", "id": "sheet", "media": "sheet", "file": "tiles.png", "frame_size": [32, 32] },
          {
            "type": "tileset",
            "id": "tiles",
            "name": "Tiles",
            "sheet": "sheet",
            "tiles": {
              ".": { "name": "Floor", "tile": 0 },
              "#": { "name": "Stone Wall", "tile": 1, "passable": false, "blocks_sight": true }
            }
          },
          {
            "type": "area",
            "id": "hall",
            "name": "Hall",
            "view": "overhead",
            "tilemap": { "tileset": "tiles", "layers": [["...", "..."]] },
            "entries": { "start": { "at": [0, 0], "facing": "east" } }
          },
          { "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 4 }, "start": { "area": "hall", "entry": "start" } }
        ]
        """);
        modules.Write("tile-cue/scripts/main.ts", TileScript);
        modules.Write("tile-cue/scripts/out/main.js", TileScript);
        ModuleSet set = ModuleLoader.Load(moduleDir, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.Message)));
        (CampaignState state, CampaignRunner runner) = Start(modules, set);
        Definition area = set.Rules!.OfType(DefinitionTypes.Area).Single();
        string wallCell = state.CellKey(area, 1, 0);

        Assert.DoesNotContain(runner.Execute("wall-up", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact);
        Assert.Equal('#', state.Features.TileOverrides[wallCell]);

        // Each mistake names the entry and changes nothing: the wall stays, and [2, 0] isn't rewritten.
        Assert.Contains("$.set_tiles[1].tile: \"Lava\" isn't a tile of tile-cue:hall's tileset. Tiles: Floor ('.'), Stone Wall ('#')", Failure(runner, "bad-tile-name"));
        Assert.Contains("$.set_tiles[0] [7,0] is outside tile-cue:hall, whose tilemap is 3 by 2", Failure(runner, "bad-tile-cell"));
        Assert.Contains("$.set_tiles[0] [-1,0] is outside tile-cue:hall", Failure(runner, "bad-tile-direction"));
        Assert.Contains("$.set_tiles[0] needs \"tile\" (a glyph or tile name), or \"clear\": true", Failure(runner, "no-tile-action"));
        Assert.Equal('#', state.Features.TileOverrides[wallCell]);
        Assert.Single(state.Features.TileOverrides);

        Assert.DoesNotContain(runner.Execute("restore", DeterministicRandom.Shared), f => f is RefusedFact or ScriptFailedFact);
        Assert.Empty(state.Features.TileOverrides);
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
