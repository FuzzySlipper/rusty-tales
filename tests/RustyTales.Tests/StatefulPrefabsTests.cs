using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Definitions;
using Xunit;

namespace RustyTales.Tests;

/// <summary>Task #11448: Composite stateful world prop prefabs (schema, validation, ModuleGraph, CampaignRunner state guards, and live SceneView PrefabRenderer).</summary>
public sealed class StatefulPrefabsTests
{
    private static string RepoRoot => Rules.RepositoryRoot;

    [Fact]
    public void PrefabValidationRejectsInvalidDefinitionsAndDocumentsSchema()
    {
        DefinitionType? schema = DefinitionTypes.Find("prefab");
        Assert.NotNull(schema);
        Assert.Contains(schema!.Fields, f => f.Name == "states");
        Assert.Contains(schema.Fields, f => f.Name == "anchor");
        Assert.Contains(schema.Fields, f => f.Name == "fx");
        Assert.Contains(schema.Fields, f => f.Name == "light");
        Assert.Contains(schema.Fields, f => f.Name == "sound");

        using TempModules temp = new();
        temp.Write("rules/module.json", """{ "format": 1, "id": "rules", "version": "1.0.0", "kind": "ruleset", "title": "R", "requires": [], "provenance": "Test" }""");
        temp.Write("rules/rules.json", """
        [
          { "type": "prefab", "id": "bad_in_ruleset", "anchor": "floor" }
        ]
        """);

        ModuleSet badRuleset = ModuleLoader.Load(Path.Combine(temp.Root, "rules"), [temp.Root]);
        Assert.Contains(badRuleset.Diagnostics, d => d.Rule == "prefab.module");

        string modulesRoot = Path.Combine(RepoRoot, "modules");
        temp.Write("badpref/module.json", """
        {
          "format": 1,
          "id": "badpref",
          "version": "1.0.0",
          "kind": "campaign",
          "title": "Bad Prefab Camp",
          "provenance": "Test",
          "requires": [
            { "id": "wizardry-rules", "version": ">=0.1.0" },
            { "id": "test-rig-art", "version": ">=0.1.0" }
          ]
        }
        """);
        temp.Write("badpref/prefabs.json", """
        [
          {
            "type": "prefab",
            "id": "dup_states",
            "default_state": "missing_state",
            "scale": 0,
            "states": [
              { "id": "lit", "sprite": "test-rig-art:brazier_lit", "light": { "color": "nothex", "intensity": -1, "range": 0 } },
              { "id": "lit", "sprite": "test-rig-art:brazier_unlit" }
            ]
          },
          {
            "type": "prefab",
            "id": "empty_prefab"
          },
          {
            "type": "area",
            "id": "test_area",
            "name": "Test Area",
            "wall_set": "test-rig-art:catacomb_wall",
            "map": [
              "+--+",
              "|  |",
              "+--+"
            ],
            "cells": [
              { "at": [0, 0], "prefab": { "prefab": "dup_states", "state": "nope", "var": "undeclared_var" } }
            ],
            "entries": { "start": { "at": [0, 0], "facing": "north" } }
          }
        ]
        """);

        ModuleSet badCamp = ModuleLoader.Load(Path.Combine(temp.Root, "badpref"), [temp.Root, .. Rules.TestSearchPaths]);
        Assert.Contains(badCamp.Diagnostics, d => d.Rule == "prefab.scale");
        Assert.Contains(badCamp.Diagnostics, d => d.Rule == "prefab.state-duplicate");
        Assert.Contains(badCamp.Diagnostics, d => d.Rule == "prefab.default-state");
        Assert.Contains(badCamp.Diagnostics, d => d.Rule == "prefab.color");
        Assert.Contains(badCamp.Diagnostics, d => d.Rule == "prefab.light");
        Assert.Contains(badCamp.Diagnostics, d => d.Rule == "prefab.empty");

        // An area's cell prefabs are checked with the world features, once the prefabs themselves hold.
        temp.Write("badpref/prefabs.json", """
        [
          { "type": "prefab", "id": "brazier", "states": [{ "id": "lit", "sprite": "test-rig-art:brazier_lit" }] },
          {
            "type": "area",
            "id": "test_area",
            "name": "Test Area",
            "wall_set": "test-rig-art:catacomb_wall",
            "map": ["+--+", "|  |", "+--+"],
            "cells": [{ "at": [0, 0], "prefab": { "prefab": "brazier", "state": "nope", "var": "undeclared_var" } }],
            "entries": { "start": { "at": [0, 0], "facing": "north" } }
          },
          { "type": "campaign", "id": "camp", "name": "Camp", "start": { "area": "test_area", "entry": "start" }, "party": { "min": 1, "max": 6 } }
        ]
        """);
        ModuleSet badPlacement = ModuleLoader.Load(Path.Combine(temp.Root, "badpref"), [temp.Root, .. Rules.TestSearchPaths]);
        Assert.Contains(badPlacement.Diagnostics, d => d.Rule == "area.prefab-state");
        Assert.Contains(badPlacement.Diagnostics, d => d.Rule == "area.prefab-var");
    }

    [Fact]
    public void ModuleGraphExportsStatefulPrefabsAndAreaPlacements()
    {
        string modulesRoot = Path.Combine(RepoRoot, "modules");
        ModuleSet delve = ModuleLoader.Load(Path.Combine(Rules.FixturesRoot, "test-delve"), Rules.TestSearchPaths);
        Assert.Empty(delve.Diagnostics);

        ModuleGraph graph = ModuleGraphBuilder.Build(delve);
        Assert.NotNull(graph.Prefabs);
        Assert.Contains(graph.Prefabs!, p => p.LocalId == "catacomb_brazier" && p.States.Count == 2 && p.PlacedIn.Any(pl => pl.Contains("[0,1]")));
        Assert.Contains(graph.Prefabs!, p => p.LocalId == "oracle_shrine_prefab" && p.States.Count == 2 && p.PlacedIn.Any(pl => pl.Contains("[1,2]")));

        GraphArea catacombs = Assert.Single(graph.Areas, a => a.LocalId == "catacombs");
        Assert.Contains(catacombs.Cells, c => c.X == 0 && c.Y == 1 && c.PrefabId == "test-delve:catacomb_brazier");
        Assert.Contains(catacombs.Cells, c => c.X == 1 && c.Y == 2 && c.PrefabId == "test-delve:oracle_shrine_prefab");
    }

    [Fact]
    public void PrefabsTransitionStatesLiveAcrossCoreRunnerAndEngineSceneView()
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
            using SceneView view = new(engine, library);

            CampaignChoice delve = Assert.Single(session.Campaigns, c => c.Id == "test-delve");
            Run(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = delve.Bundle, seed = "1" }));
            Run(session, engine, """{ "action": "begin" }""");
            Assert.Equal(Screen.Play, session.Screen);

            view.Show(session);
            // Initially both prefabs are in their unlit / dormant default states (0 prefab lights, 0 prefab emitters).
            Assert.Equal(2, view.Prefabs.ActiveInstanceCount);
            Assert.Equal("unlit", view.Prefabs.ActiveStateForCell(1));
            Assert.Equal("dormant", view.Prefabs.ActiveStateForCell(3));
            Assert.Equal(0, view.Prefabs.ActiveLightCount);
            Assert.Equal(0, view.Prefabs.ActiveEmitterCount);
            Assert.Empty(engine.Presentation.Read().ParticleDiagnostics.ToArray());

            // 1. Interact at [0, 2] to light the corridor brazier -> live state transitions unlit -> lit!
            session.Execute(engine, "interact");
            view.Show(session);
            Assert.Equal("lit", view.Prefabs.ActiveStateForCell(1));
            Assert.True(view.Prefabs.ActiveLightCount >= 1, "Expected lit brazier to spawn dynamic point light.");
            Assert.True(view.Prefabs.ActiveEmitterCount >= 1, "Expected lit brazier to spawn catacomb_embers emitter.");
            Assert.Empty(engine.Presentation.Read().ParticleDiagnostics.ToArray());

            // 2. Trigger oracle_shrine (sets shrine_blessed = true) -> oracle_shrine_prefab transitions dormant -> blessed!
            Definition shrineEvt = session.Set!.Rules!.OfType(DefinitionTypes.Event).Single(e => e.Id == "oracle_shrine");
            Assert.True(session.TriggerEvent(engine, shrineEvt));
            view.Show(session);
            Assert.Equal("blessed", view.Prefabs.ActiveStateForCell(3));
            Assert.True(view.Prefabs.ActiveLightCount >= 2, "Expected both lit brazier and blessed shrine lights active.");
            Assert.True(view.Prefabs.ActiveEmitterCount >= 2, "Expected both lit brazier and blessed shrine FX emitters active.");
            Assert.Empty(engine.Presentation.Read().ParticleDiagnostics.ToArray());

            // 3. Interact again to snuff the brazier -> returns to unlit cleanly retiring its FX and light!
            session.Execute(engine, "interact");
            view.Show(session);
            Assert.Equal("unlit", view.Prefabs.ActiveStateForCell(1));
            Assert.Equal("blessed", view.Prefabs.ActiveStateForCell(3));

            session.Quit();
            view.Show(session);
            Assert.Equal(0, view.Prefabs.ActiveInstanceCount);
        });
    }

    private static void Run(GameSession session, IEngineContext engine, string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        GameCommands.Run(session, engine, doc.RootElement);
    }
}
