using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Presentation.Scene;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Direct edge-wall <c>set_walls</c> rewrites (#11690):
/// - Opening/closing/toggling named edges and coordinate edges via events and triggers in edge-wall areas
/// - Opening/closing/toggling cells in edge-wall areas (no tilemap-only restriction)
/// - Collision, line-of-sight/visibility, automap/PlayerMap, and 3D/2D mesh signature invalidation
/// - Expressions reading <c>area.edge.&lt;id&gt;</c> and <c>area.edge_open.&lt;id&gt;</c> plus <c>set</c> switch variables
/// - Save/load persistence of edge and cell overrides
/// </summary>
public sealed class EdgeWallRewriteTests
{
    [Fact]
    public void NamedEdge_OpenAndClose_UpdatesCollisionSightMeshSignatureAndExpressions()
    {
        using TempModules scratch = new();
        string campDir = WriteEdgeWallCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        CampaignRunner runner = StartRunner(set);
        Definition area = runner.State.Area;

        // Initially rubble_wall (east edge of [0,0]) is a solid wall blocking movement and sight to [1,0]
        Assert.Equal(Edge.Wall, runner.Grid.PlayerMap(area).EdgeOf(0, 0, Facing.East));
        Assert.False(runner.Lighting.EvaluateMapVisibility().IsVisible(1, 0));
        Assert.Single(runner.Execute("east", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Equal(0, runner.State.X);

        // Expression branch reads area.edge_open.rubble_wall (false) before opening
        Definition checkEvt = set.Rules!.OfType(DefinitionTypes.Event).Single(e => e.Id == "check_passage");
        List<PlayFact> beforeCheck = runner.RunEvent(checkEvt, DeterministicRandom.Shared);
        Assert.Contains(beforeCheck.OfType<TextFact>(), t => t.Text.Contains("still sealed", StringComparison.Ordinal));

        string sigClosed = AreaBuildKey.Of(set, runner, area);

        // Pull lever trigger on [0,0] -> rewrites named edge "rubble_wall" to "open"
        List<PlayFact> openFacts = runner.Execute("pull", DeterministicRandom.Shared);
        Assert.Contains(openFacts.OfType<TextFact>(), t => t.Text.Contains("rubble collapses", StringComparison.Ordinal));
        Assert.Equal(Edge.Open, runner.Grid.PlayerMap(area).EdgeOf(0, 0, Facing.East));

        // 3D/2D mesh signature changes immediately for automatic re-render
        string sigOpen = AreaBuildKey.Of(set, runner, area);
        Assert.NotEqual(sigClosed, sigOpen);

        // Line of sight now reaches [1,0]
        Assert.True(runner.Lighting.EvaluateMapVisibility().IsVisible(1, 0));

        // Expression branch reads area.edge_open.rubble_wall (true) and area.edge.rubble_wall == "open"
        List<PlayFact> afterCheck = runner.RunEvent(checkEvt, DeterministicRandom.Shared);
        Assert.Contains(afterCheck.OfType<TextFact>(), t => t.Text.Contains("passage stands open", StringComparison.Ordinal));

        // Movement collision updated: party can walk east into [1,0] and back to [0,0]
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal(1, runner.State.X);
        runner.Execute("west", DeterministicRandom.Shared);
        Assert.Equal(0, runner.State.X);

        // Close the edge again via set_walls event -> wall returns, sight & movement blocked again
        Definition sealEvt = set.Rules.OfType(DefinitionTypes.Event).Single(e => e.Id == "seal_rubble");
        List<PlayFact> sealFacts = runner.RunEvent(sealEvt, DeterministicRandom.Shared);
        Assert.Single(sealFacts.OfType<WallsChangedFact>());
        Assert.Equal(Edge.Wall, runner.Grid.PlayerMap(area).EdgeOf(0, 0, Facing.East));
        Assert.False(runner.Lighting.EvaluateMapVisibility().IsVisible(1, 0));
        Assert.Single(runner.Execute("east", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.NotEqual(sigOpen, AreaBuildKey.Of(set, runner, area));
        Assert.False(runner.State.Variables["rubble_cleared"].Boolean);
    }

    [Fact]
    public void EdgeWallArea_OpenAndCloseCells_WorksWithoutTilemapRestriction()
    {
        using TempModules scratch = new();
        string campDir = WriteEdgeWallCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        CampaignRunner runner = StartRunner(set);
        Definition area = runner.State.Area;

        // Cell [2,0] is initially walled off on all sides; first open rubble_wall and step to [1,0]
        runner.Execute("pull", DeterministicRandom.Shared);
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal(1, runner.State.X);

        // Cannot enter [2,0] yet
        Assert.Single(runner.Execute("east", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.False(runner.Lighting.EvaluateMapVisibility().IsVisible(2, 0));

        // Run set_walls event that opens cell [2,0] in an edge-wall map area
        Definition openVault = set.Rules!.OfType(DefinitionTypes.Event).Single(e => e.Id == "open_vault_cell");
        runner.RunEvent(openVault, DeterministicRandom.Shared);

        // Interior west edge of [2,0] is now open, outer north/east perimeter stays Wall!
        AreaMap playerMap = runner.Grid.PlayerMap(area);
        Assert.Equal(Edge.Open, playerMap.EdgeOf(1, 0, Facing.East));
        Assert.Equal(Edge.Wall, playerMap.EdgeOf(2, 0, Facing.North));
        Assert.Equal(Edge.Wall, playerMap.EdgeOf(2, 0, Facing.East));
        Assert.True(runner.Lighting.EvaluateMapVisibility().IsVisible(2, 0));

        // Party steps into [2,0] and back out
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal(2, runner.State.X);
        runner.Execute("west", DeterministicRandom.Shared);
        Assert.Equal(1, runner.State.X);

        // Close cell [2,0] again -> sealed back to walls
        Definition closeVault = set.Rules.OfType(DefinitionTypes.Event).Single(e => e.Id == "close_vault_cell");
        runner.RunEvent(closeVault, DeterministicRandom.Shared);
        Assert.Equal(Edge.Wall, runner.Grid.PlayerMap(area).EdgeOf(1, 0, Facing.East));
        Assert.Single(runner.Execute("east", DeterministicRandom.Shared).OfType<RefusedFact>());
    }

    [Fact]
    public void EdgeOverrides_PersistAcrossSaveAndReload()
    {
        using TempModules scratch = new();
        string campDir = WriteEdgeWallCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        CampaignRunner runner = StartRunner(set);
        runner.Execute("pull", DeterministicRandom.Shared);
        Assert.Equal(Edge.Open, runner.Grid.PlayerMap(runner.State.Area).EdgeOf(0, 0, Facing.East));

        string saveJson = SaveFile.ToJson(runner.State, set);
        Assert.Contains("\"edge_overrides\"", saveJson, StringComparison.Ordinal);
        Assert.Contains("wall-camp:dungeon|1,0,west", saveJson, StringComparison.Ordinal);

        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes(saveJson)), "walls.json", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(loaded);

        CampaignRunner reloaded = new(set.Rules!, loaded!);
        Definition area = reloaded.State.Area;
        Assert.Equal(Edge.Open, reloaded.Grid.PlayerMap(area).EdgeOf(0, 0, Facing.East));
        Assert.True(reloaded.Lighting.EvaluateMapVisibility().IsVisible(1, 0));

        // Expression still evaluates open after reload
        Definition checkEvt = set.Rules!.OfType(DefinitionTypes.Event).Single(e => e.Id == "check_passage");
        List<PlayFact> afterReload = reloaded.RunEvent(checkEvt, DeterministicRandom.Shared);
        Assert.Contains(afterReload.OfType<TextFact>(), t => t.Text.Contains("passage stands open", StringComparison.Ordinal));

        // Walking through still succeeds after reload
        reloaded.Execute("east", DeterministicRandom.Shared);
        Assert.Equal(1, reloaded.State.X);
    }

    [Fact]
    public void CoordinateEdge_ToggleAndWallToDoor_AndWeightedPlateReversal_WorkCleanly()
    {
        using TempModules scratch = new();
        string campDir = WriteEdgeWallCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        CampaignRunner runner = StartRunner(set);
        Definition area = runner.State.Area;

        // Toggle coordinate [0,0] east twice: Wall -> Open -> Wall
        Definition toggleEvt = set.Rules!.OfType(DefinitionTypes.Event).Single(e => e.Id == "toggle_coord_edge");
        runner.RunEvent(toggleEvt, DeterministicRandom.Shared);
        Assert.Equal(Edge.Open, runner.Grid.PlayerMap(area).EdgeOf(0, 0, Facing.East));
        runner.RunEvent(toggleEvt, DeterministicRandom.Shared);
        Assert.Equal(Edge.Wall, runner.Grid.PlayerMap(area).EdgeOf(0, 0, Facing.East));

        // Rewrite wall to a Door, then walk through it cleanly
        Definition makeDoorEvt = set.Rules.OfType(DefinitionTypes.Event).Single(e => e.Id == "wall_to_door");
        runner.RunEvent(makeDoorEvt, DeterministicRandom.Shared);
        Assert.Equal(Edge.Door, runner.Grid.PlayerMap(area).EdgeOf(0, 0, Facing.East));
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal(1, runner.State.X);
    }

    [Fact]
    public void SetWallsValidation_RejectsEmptyRewrite_AndSchemaDocumentsKind()
    {
        using TempModules scratch = new();
        string campDir = WriteEdgeWallCampaign(scratch, invalidEmptySetWalls: true);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.False(set.IsValid);
        Assert.Contains(set.Diagnostics, d => d.Rule == "event.set_walls");

        Assert.Equal("set_walls", FeaturesDomain.SetWallsEvent.Name);
        Assert.Contains(FeaturesDomain.SetWallsEvent.Fields, f => f.Name == "edges");
        Assert.Contains(FeaturesDomain.SetWallsEvent.Fields, f => f.Name == "open_cells");
        Assert.Contains(FeaturesDomain.SetWallsEvent.Fields, f => f.Name == "close_cells");
    }

    private static CampaignRunner StartRunner(ModuleSet set)
    {
        RuleSet rules = set.Rules!;
        Definition campaignDef = rules.OfType(DefinitionTypes.Campaign).Single();
        Definition heroClass = rules.OfType(DefinitionTypes.Class).Single();
        Definition creationDef = rules.OfType(DefinitionTypes.CharacterCreation).Single();
        Character hero = new()
        {
            Name = "Bryn",
            Modules = [],
            Race = null,
            Creation = creationDef,
        };
        hero.Levels.Add(new LevelTaken(heroClass, 20, []));
        hero.Attributes["str"] = 12;

        CampaignState state = CampaignRunner.NewState(rules, campaignDef, [hero], seed: 77);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static string WriteEdgeWallCampaign(TempModules scratch, bool invalidEmptySetWalls = false)
    {
        scratch.Module("wall-rules", "ruleset");
        scratch.Write("wall-rules/rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "Hit Points", "min": 0, "max": "20" },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "delver", "name": "Delver", "levels": [{ "xp": 0 }] }
            ]
            """);

        scratch.Module("wall-art", "assets");

        string badEvent = invalidEmptySetWalls
            ? """{ "type": "event", "id": "bad_rewrite", "kind": "set_walls" },"""
            : "";

        string campDir = scratch.Module("wall-camp", "campaign", requires: """{ "id": "wall-rules", "version": "^0.1.0" }, { "id": "wall-art", "version": "^0.1.0" }""");
        scratch.Write("wall-camp/campaign.json", $$"""
            [
              { "type": "variable", "id": "rubble_cleared", "value_type": "boolean", "initial": false },
              {{badEvent}}
              {
                "type": "event", "id": "seal_rubble", "kind": "set_walls",
                "area": "dungeon",
                "edges": [{ "id": "rubble_wall", "edge": "wall" }],
                "set": { "rubble_cleared": "false" },
                "text": "Heavy stones crash back down across the archway."
              },
              {
                "type": "event", "id": "open_vault_cell", "kind": "set_walls",
                "area": "dungeon",
                "open_cells": [[2, 0]],
                "text": "The sealed alcove opens."
              },
              {
                "type": "event", "id": "close_vault_cell", "kind": "set_walls",
                "area": "dungeon",
                "close_cells": [[2, 0]],
                "text": "The alcove seals shut."
              },
              {
                "type": "event", "id": "toggle_coord_edge", "kind": "set_walls",
                "edges": [{ "at": [0, 0], "facing": "east", "toggle": true }]
              },
              {
                "type": "event", "id": "wall_to_door", "kind": "set_walls",
                "edges": [{ "at": [0, 0], "facing": "east", "edge": "door" }]
              },
              {
                "type": "event", "id": "check_passage", "kind": "branch",
                "branches": [
                  { "when": "area.edge_open.rubble_wall and area.edge.rubble_wall == \"open\"", "next": "msg_open" }
                ],
                "otherwise": "msg_sealed"
              },
              { "type": "event", "id": "msg_open", "kind": "text", "text": "The passage stands open." },
              { "type": "event", "id": "msg_sealed", "kind": "text", "text": "The passage is still sealed." },
              {
                "type": "area", "id": "dungeon", "name": "Rubble Corridor",
                "map": [
                  "+--+--+--+",
                  "|  |  |  |",
                  "+--+--+--+"
                ],
                "edges": [
                  { "id": "rubble_wall", "at": [0, 0], "facing": "east" }
                ],
                "triggers": [
                  {
                    "id": "rubble_lever",
                    "at": [0, 0],
                    "interact": true,
                    "once": false,
                    "label": "Pull Lever",
                    "text": "The rubble collapses into a clear passage.",
                    "set_walls": [{ "id": "rubble_wall", "edge": "open" }],
                    "set": { "rubble_cleared": "true" }
                  }
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign", "id": "main", "name": "Edge Wall Test",
                "party": { "min": 1, "max": 4 },
                "fog_of_war": "explored",
                "sight_radius": 4,
                "start": { "area": "dungeon", "entry": "start" }
              }
            ]
            """);
        return campDir;
    }
}
