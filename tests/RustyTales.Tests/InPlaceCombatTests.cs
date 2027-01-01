using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Grids;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;

namespace RustyTales.Tests;

/// <summary>
/// Coverage for #13375: Ultima VI-style in-place combat sharing the live exploration world &amp; grid
/// across <c>terrain</c> + <c>continuous.surfaces</c> + <c>area.cube_objects[]</c> and <c>voxels</c> areas,
/// with per-combatant live deployment, mid-combat save/reload, seamless <c>combat disengage</c>,
/// post-fight party &amp; corpse world-cell sync, and live orthographic <see cref="SessionProjection"/> output.
/// </summary>
public sealed class InPlaceCombatTests
{
    private static string PackCubeObject(
        string id,
        double cellSize,
        string[] surfaces,
        int sx,
        int sy,
        int sz,
        int cx,
        int cy,
        int cz,
        Func<int, int, int, int> lookAt)
    {
        List<(int Count, int Look)> runs = [];
        int curLook = -1;
        int curCount = 0;
        for (int z = 0; z < sz; z++)
        {
            for (int y = 0; y < sy; y++)
            {
                for (int x = 0; x < sx; x++)
                {
                    int look = lookAt(x, y, z);
                    if (look == curLook)
                    {
                        curCount++;
                    }
                    else
                    {
                        if (curCount > 0)
                        {
                            runs.Add((curCount, curLook));
                        }

                        curLook = look;
                        curCount = 1;
                    }
                }
            }
        }

        if (curCount > 0)
        {
            runs.Add((curCount, curLook));
        }

        StringBuilder sb = new();
        sb.Append("{\"id\":\"").Append(id).Append("\",\"cellSize\":").Append(cellSize.ToString(System.Globalization.CultureInfo.InvariantCulture));
        sb.Append(",\"stands\":\"floor\",\"surfaces\":[");
        for (int i = 0; i < surfaces.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('"').Append(surfaces[i]).Append('"');
        }

        sb.Append("],\"looks\":[");
        for (int i = 0; i < surfaces.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("{\"surface\":").Append(i).Append('}');
        }

        sb.Append("],\"bodies\":[{\"size\":[").Append(sx).Append(',').Append(sy).Append(',').Append(sz);
        sb.Append("],\"corner\":[").Append(cx).Append(',').Append(cy).Append(',').Append(cz);
        sb.Append("],\"runs\":[");
        for (int i = 0; i < runs.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('[').Append(runs[i].Count).Append(',').Append(runs[i].Look).Append(']');
        }

        sb.Append("]}]}");
        return sb.ToString();
    }

    /// <summary>
    /// Builds a 5-cell wide by 5-cell deep hollow stone house (cellSize 0.5 -> 2 cubes per cell)
    /// centered at local (0,0) -> spans [-2.5..2.5] in X and Z, height 3 cells (6 cubes).
    /// South wall (z == sz-1) has an open 2-cube-wide doorway in the middle (x in [4..5], y in [0..3]).
    /// </summary>
    private static string HollowHouseWithSouthDoorway() =>
        PackCubeObject(
            "house_shell",
            cellSize: 0.5,
            surfaces: ["stone"],
            sx: 10,
            sy: 6,
            sz: 10,
            cx: -5,
            cy: 0,
            cz: -5,
            lookAt: (x, y, z) =>
            {
                bool perimeter = x == 0 || x == 9 || z == 0 || z == 9;
                if (!perimeter)
                {
                    return 0;
                }

                // Open south doorway centered on x in [4..5] (world x = pos.X - 0.5 .. pos.X + 0.5).
                bool isDoorway = z == 9 && x is >= 4 and <= 5 && y < 4;
                return isDoorway ? 0 : 1;
            });

    private static string FlatRoofCubeObject() =>
        PackCubeObject(
            "house_roof",
            cellSize: 0.5,
            surfaces: ["stone"],
            sx: 10,
            sy: 1,
            sz: 10,
            cx: -5,
            cy: 6,
            cz: -5,
            lookAt: (_, _, _) => 1);

    private static string WriteTerrainInPlaceCampaign(TempModules scratch, string moduleId = "in-place-terrain")
    {
        string dir = scratch.Module(
            moduleId,
            "campaign",
            requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "tex.png"), TestFiles.SolidPng(16, 16, 110, 140, 100));
        File.WriteAllBytes(Path.Combine(dir, "height.png"), TestFiles.SolidPng(16, 16, 128, 128, 128));
        // Ground map: water (blue) along px <= 3, mud (brown) along px in [4..5], grass (green) elsewhere.
        File.WriteAllBytes(Path.Combine(dir, "ground.png"), TestFiles.RgbaPng(16, 16, (px, _) =>
            px <= 3 ? ((byte)30, (byte)80, (byte)200, (byte)255)
            : px <= 5 ? ((byte)140, (byte)90, (byte)40, (byte)255)
            : ((byte)60, (byte)160, (byte)60, (byte)255)));
        File.WriteAllText(Path.Combine(dir, "house_shell.cubeobject"), HollowHouseWithSouthDoorway());
        File.WriteAllText(Path.Combine(dir, "house_roof.cubeobject"), FlatRoofCubeObject());

        scratch.Write($"{moduleId}/world.json", $$"""
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "tex.png" },
              { "type": "asset", "id": "height_img", "media": "image", "file": "height.png" },
              { "type": "asset", "id": "ground_img", "media": "image", "file": "ground.png" },
              { "type": "asset", "id": "house_shell", "media": "cube_object", "file": "house_shell.cubeobject" },
              { "type": "asset", "id": "house_roof", "media": "cube_object", "file": "house_roof.cubeobject" },
              {
                "type": "surface_set",
                "id": "mats",
                "surfaces": {
                  "grass": { "texture": "tex" },
                  "water": { "texture": "tex" },
                  "mud": { "texture": "tex" },
                  "stone": { "texture": "tex" }
                }
              },
              {
                "type": "item",
                "id": "bandit_coin",
                "name": "Bandit Coin",
                "kind": "trinket",
                "cost": 5,
                "currency": "classic:gold",
                "weight": 0.1
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Avatar",
                "race": "classic:human",
                "stats": { "str": 16, "dex": 14, "con": 14, "int": 12, "wis": 12, "cha": 12 },
                "vitals": { "tracks": { "hit_points": { "current": 40, "max": 40 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 40 }] },
                "belongings": { "equipment": ["classic:long_sword"] }
              },
              {
                "type": "character",
                "id": "iolo",
                "name": "Iolo",
                "race": "classic:human",
                "stats": { "str": 14, "dex": 16, "con": 12, "int": 12, "wis": 12, "cha": 12 },
                "vitals": { "tracks": { "hit_points": { "current": 30, "max": 30 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 30 }] },
                "belongings": { "equipment": ["classic:long_sword"] }
              },
              {
                "type": "character",
                "id": "bandit_tpl",
                "name": "House Bandit",
                "race": "classic:human",
                "stats": { "str": 10, "dex": 8, "con": 10, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 2, "max": 2 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 2 }] },
                "belongings": { "pack": ["bandit_coin"] }
              },
              {
                "type": "combat",
                "id": "in_place_tactical",
                "extends": "classic:standard",
                "name": "In-Place Skirmish",
                "presentation": "in_place",
                "layout": "in_place",
                "field": { "width": 11, "height": 11, "metric": "chebyshev" }
              },
              {
                "type": "event",
                "id": "ambush_house",
                "kind": "combat",
                "combat": "in_place_tactical",
                "against": ["{{moduleId}}.meadow.bandit"]
              },
              {
                "type": "area",
                "id": "meadow",
                "name": "Britannia Meadow",
                "renderer": "terrain",
                "camera": { "preset": "isometric", "pitch": 55, "yaw": 45, "ortho_size": 10 },
                "continuous": {
                  "bounds": { "min": [0, 0, -2], "max": [16, 16, 12] },
                  "step_height": 0.4,
                  "body_height": 1.6,
                  "eye_height": 1.4,
                  "surfaces": [
                    { "id": "water", "passable_when": "false" },
                    { "id": "mud", "speed_scale": 0.5 }
                  ]
                },
                "terrain": {
                  "size": [16, 16],
                  "cell_size": 1.0,
                  "surfaces": "mats",
                  "heights": { "image": "height_img", "low": 0.0, "high": 0.0 },
                  "ground_map": "ground_img",
                  "grounds": [
                    { "id": "grass", "surface": "grass", "key": "#3ca03c" },
                    { "id": "water", "surface": "water", "key": "#1e50c8" },
                    { "id": "mud", "surface": "mud", "key": "#8c5a28" }
                  ]
                },
                "roofs": [
                  { "id": "house_roof_zone", "rect": [7, 5, 6, 6] }
                ],
                "cube_objects": [
                  {
                    "id": "cottage",
                    "pos": [10.5, 8.0, 0.0],
                    "surfaces": "mats",
                    "roof": "house_roof_zone",
                    "parts": [
                      { "id": "walls", "cube_object": "house_shell", "solid": true },
                      { "id": "roof", "cube_object": "house_roof", "cutaway": { "role": "roof" } }
                    ]
                  }
                ],
                "characters": [
                  { "id": "bandit", "extends": "bandit_tpl", "name": "House Bandit", "position": { "at": [10, 8] } }
                ],
                "entries": {
                  "start": { "at": [9, 11], "facing": "north", "pos": [9.5, 11.5, 0.0], "yaw": 0 }
                }
              },
              {
                "type": "campaign",
                "id": "ultima_demo",
                "name": "Ultima VI In-Place Test",
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero", "iolo"],
                "combat_presentation": "in_place",
                "combat_layout": "in_place",
                "start": { "area": "meadow", "entry": "start" }
              }
            ]
            """);
        return dir;
    }

    private static (ModuleSet Set, RuleSet Rules, CampaignRunner Runner) LoadCampaign(TempModules scratch, string dir)
    {
        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        ModuleSet set = ModuleLoader.Load(dir, [scratch.Root, repoModules, Rules.FixturesRoot], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        List<Character> party = CampaignRunner.StartingParty(rules, campaign)!;
        CampaignState state = CampaignRunner.NewState(rules, campaign, party, seed: 42);
        CampaignRunner runner = new(rules, state) { DefaultCombatControl = CombatControlMode.Manual };
        runner.Begin(DeterministicRandom.Shared);
        return (set, rules, runner);
    }

    [Fact]
    public void InPlaceCombat_TerrainWithSurfacesAndCubeObjectBuilding_RespectsWaterMudWallsAndOpenDoorway()
    {
        using TempModules scratch = new();
        string dir = WriteTerrainInPlaceCampaign(scratch);
        (_, RuleSet rules, CampaignRunner runner) = LoadCampaign(scratch, dir);

        // Place party outside the cottage's south doorway at (9, 11); bandit stands inside at (10, 8).
        Definition evt = rules.Find(DefinitionTypes.Event, "in-place-terrain:ambush_house", out _)!;
        var rng = DeterministicRandom.Shared;
        runner.RunEvent(evt, rng);

        PendingCombatState pending = runner.State.PendingCombat!;
        Assert.NotNull(pending);
        Assert.NotNull(pending.AreaOrigin);
        Assert.True(pending.AreaOrigin!.Value.InPlace);

        CombatObservation obs = runner.Fights.ObserveCombat(rng)!;
        Assert.True(obs.InPlace);
        Assert.True(obs.CanDisengage);
        Assert.NotNull(obs.WorldOrigin);
        Assert.Equal(1f, obs.CellSize);

        ProjectedBattlefield projected = runner.Fights.ProjectedBattlefieldFor(pending)!;
        Assert.True(projected.InPlace);
        Assert.NotNull(projected.GroundHeights);
        CombatField field = CombatField.ForPending(rules, pending, projected)!;

        int ox = projected.WorldOriginX;
        int oy = projected.WorldOriginY;
        Cell Local(int wx, int wy) => new(wx - ox, wy - oy);

        // 1. Live per-combatant deployment: Avatar starts at exact live cell (9, 11), Bandit starts at exact live cell (10, 8) inside cottage.
        PendingFightMember avatarStart = pending.Members.Single(c => c.Name == "Avatar");
        PendingFightMember ioloStart = pending.Members.Single(c => c.Name == "Iolo");
        PendingFightMember banditStart = pending.Members.Single(c => c.Name == "House Bandit");
        Assert.Equal(Local(9, 11), avatarStart.Position);
        Assert.Equal(Local(10, 8), banditStart.Position);
        Assert.NotNull(ioloStart.Position);
        Assert.NotEqual(avatarStart.Position, ioloStart.Position);
        Assert.True(field.Distance(avatarStart.Position!.Value, ioloStart.Position!.Value) <= 2);

        // 2. Continuous surface rules: mud cell at world x=5 has movement cost 2; water cell at world x=2 is impassable.
        Cell mudCell = Local(5, 11);
        Assert.True(field.Contains(mudCell));
        Assert.True(field.Passable(mudCell));
        Assert.Equal(2, field.Cost(mudCell));

        ProjectedBattlefield westProj = AreaCombatProjector.ProjectInPlace(
            runner,
            runner.State.Area,
            runner.Grid.Map(runner.State.Area),
            originX: 4,
            originY: 8,
            width: 9,
            height: 9);
        CombatField westField = CombatField.Of(rules, pending.Combat, pending.Encounter, westProj.Terrain, westProj.Tilemap, westProj.BlockedEdges)!;
        Cell waterLocal = new(2 - westProj.WorldOriginX, 8 - westProj.WorldOriginY);
        Assert.False(westField.Passable(waterLocal));

        // 3. CubeObject building:
        // House center is (10.0, 8.0), walls sit along X in [7.5..8.0] & [12.0..12.5], Y in [5.5..6.0] & [10.0..10.5].
        // South wall at Y=10.0..10.5 blocks movement & LOS at world X=8 (between (8,9) inside and (8,11) outside),
        // while the open south doorway at world X=9.5..10.5 permits walking & seeing between (10,9) and (10,11)!
        Cell insideSolidWallSide = Local(8, 9);
        Cell outsideSolidWallSide = Local(8, 11);
        Assert.True(field.Passable(insideSolidWallSide));
        Assert.True(field.Passable(outsideSolidWallSide));
        Assert.False(field.CanSee(outsideSolidWallSide, insideSolidWallSide));

        Cell southWallCell = Local(8, 10);
        Assert.False(field.Passable(southWallCell) && field.CanStep(outsideSolidWallSide, southWallCell) && field.CanStep(southWallCell, insideSolidWallSide));

        Cell insideDoor = Local(10, 9);
        Cell doorThreshold = Local(10, 10);
        Cell outsideDoor = Local(10, 11);
        Assert.True(field.Passable(insideDoor));
        Assert.True(field.Passable(doorThreshold));
        Assert.True(field.Passable(outsideDoor));
        Assert.True(field.CanStep(outsideDoor, doorThreshold));
        Assert.True(field.CanStep(doorThreshold, insideDoor));
        Assert.True(field.CanSee(outsideDoor, insideDoor));
    }

    [Fact]
    public void InPlaceCombat_VoxelArea_RespectsClosedVsOpenedDoorSolidVoxelAndEdgeLos()
    {
        using TempModules scratch = new();
        string dir = scratch.Module(
            "in-place-voxels",
            "campaign",
            requires: TempModules.Require("scifi-2d6", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "tex.png"), TestFiles.SolidPng(16, 16, 120, 120, 130));
        scratch.Write("in-place-voxels/world.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "tex.png" },
              { "type": "surface_set", "id": "hull", "surfaces": { "metal": { "texture": "tex" } } },
              {
                "type": "character",
                "id": "marine",
                "extends": "scifi-2d6:guard",
                "name": "Marine"
              },
              {
                "type": "character",
                "id": "drone_tpl",
                "extends": "scifi-2d6:guard",
                "name": "Sentry Drone"
              },
              {
                "type": "combat",
                "id": "deck_skirmish",
                "extends": "scifi-2d6:standard",
                "name": "Deck Skirmish",
                "presentation": "in_place",
                "layout": "in_place",
                "field": { "width": 7, "height": 7, "metric": "chebyshev" }
              },
              {
                "type": "event",
                "id": "fight_drone",
                "kind": "combat",
                "combat": "deck_skirmish",
                "against": ["in-place-voxels.deck_a.sentry"]
              },
              {
                "type": "area",
                "id": "deck_a",
                "name": "Starship Deck A",
                "renderer": "voxels",
                "voxels": {
                  "surfaces": "hull",
                  "cell_size": 3.0,
                  "resolution": 8,
                  "walls": "metal",
                  "floors": "metal",
                  "ceilings": "metal",
                  "profiles": {
                    "#": { "shape": "solid" }
                  },
                  "cells": [
                    ".......",
                    ".......",
                    "....#..",
                    ".......",
                    ".......",
                    ".......",
                    "......."
                  ]
                },
                "map": [
                  "+--+--+--+--+--+--+--+",
                  "|                    |",
                  "+  +  +  +  +  +  +  +",
                  "|                    |",
                  "+  +  +  +  +--+  +  +",
                  "|        |  |  |     |",
                  "+  +  +  +  +--+  +  +",
                  "|        D           |",
                  "+  +  +  +  +  +  +  +",
                  "|        |           |",
                  "+  +  +  +  +  +  +  +",
                  "|                    |",
                  "+  +  +  +  +  +  +  +",
                  "|                    |",
                  "+--+--+--+--+--+--+--+"
                ],
                "characters": [
                  { "id": "sentry", "extends": "drone_tpl", "name": "Sentry Drone", "position": { "at": [4, 3] } }
                ],
                "entries": {
                  "start": { "at": [1, 3], "facing": "east" }
                }
              },
              {
                "type": "campaign",
                "id": "deck_campaign",
                "name": "Deck In-Place Campaign",
                "party": { "min": 1, "max": 4 },
                "starting_party": ["marine"],
                "start": { "area": "deck_a", "entry": "start" }
              }
            ]
            """);

        (_, RuleSet rules, CampaignRunner runner) = LoadCampaign(scratch, dir);
        Definition evt = rules.Find(DefinitionTypes.Event, "in-place-voxels:fight_drone", out _)!;
        var rng = DeterministicRandom.Shared;

        // 1. With the door at (2,3) east CLOSED, crossing (2,3)->(3,3) is blocked for both movement and sight.
        runner.RunEvent(evt, rng);
        PendingCombatState pendingClosed = runner.State.PendingCombat!;
        ProjectedBattlefield projClosed = runner.Fights.ProjectedBattlefieldFor(pendingClosed)!;
        CombatField fieldClosed = CombatField.ForPending(rules, pendingClosed, projClosed)!;

        Assert.Equal(3f, projClosed.CellSize);
        Assert.False(fieldClosed.Passable(new Cell(4, 2))); // Solid voxel pillar at (4,2)
        Assert.False(fieldClosed.CanStep(new Cell(2, 2), new Cell(3, 2))); // Wall edge
        Assert.False(fieldClosed.CanStep(new Cell(2, 3), new Cell(3, 3))); // Closed door edge
        Assert.False(fieldClosed.CanSee(new Cell(1, 3), new Cell(4, 3))); // Closed door blocks LOS

        // Disengage cleanly, open the door, and start a fresh in-place fight.
        CampaignCombatCommandResult dis = runner.Fights.SubmitCombat(new CombatCommand.Disengage(0), rng);
        Assert.True(dis.Accepted, dis.Reason);
        Assert.Null(runner.State.PendingCombat);

        string doorKey = runner.State.EdgeKey(runner.State.Area, new AreaEdge(2, 3, Facing.East));
        runner.State.OpenedDoors.Add(doorKey);

        runner.RunEvent(evt, rng);
        PendingCombatState pendingOpen = runner.State.PendingCombat!;
        ProjectedBattlefield projOpen = runner.Fights.ProjectedBattlefieldFor(pendingOpen)!;
        CombatField fieldOpen = CombatField.ForPending(rules, pendingOpen, projOpen)!;

        // Opened door now permits movement and LOS straight through (2,3)->(3,3), while adjacent walls and solid pillar still block!
        Assert.True(fieldOpen.CanStep(new Cell(2, 3), new Cell(3, 3)));
        Assert.True(fieldOpen.CanSee(new Cell(1, 3), new Cell(4, 3)));
        Assert.False(fieldOpen.CanStep(new Cell(2, 2), new Cell(3, 2)));
        Assert.False(fieldOpen.Passable(new Cell(4, 2)));
    }

    [Fact]
    public void InPlaceCombat_SaveReload_DisengageAndVictoryCorpseWorldSync()
    {
        using TempModules scratch = new();
        string dir = WriteTerrainInPlaceCampaign(scratch, "in-place-sync");
        (ModuleSet set, RuleSet rules, CampaignRunner runner) = LoadCampaign(scratch, dir);
        Definition evt = rules.Find(DefinitionTypes.Event, "in-place-sync:ambush_house", out _)!;
        var rng = DeterministicRandom.Shared;

        // Start in-place fight: Avatar at (9, 11), Bandit inside at (10, 8).
        runner.RunEvent(evt, rng);
        CombatObservation obs0 = runner.Fights.ObserveCombat(rng)!;
        Assert.True(obs0.InPlace);
        Cell origin = obs0.WorldOrigin!.Value;

        CombatDecision? dec = obs0.PendingDecision;
        Assert.NotNull(dec);
        CombatantObservation avatarBefore = obs0.Combatants.Single(c => c.Name == "Avatar");
        Cell targetStep = new(avatarBefore.Position!.Value.X + 1, avatarBefore.Position.Value.Y); // world (10, 11)
        if (dec!.ActorId != avatarBefore.Id)
        {
            runner.Fights.SubmitCombat(new CombatCommand.EndTurn(dec.ActorId), rng);
            dec = runner.Fights.ObserveCombat(rng)!.PendingDecision!;
        }

        if (dec.ActorId == avatarBefore.Id)
        {
            CombatActionChoice moveAction = dec.Actions.First(a => a.IsMoveAction);
            CampaignCombatCommandResult moveRes = runner.Fights.SubmitCombat(
                new CombatCommand.UseAction(avatarBefore.Id, moveAction.Id, [avatarBefore.Id], [targetStep]),
                rng);
            Assert.True(moveRes.Accepted, moveRes.Reason);
        }

        // 1. Mid-combat save & reload must preserve InPlace, WorldOrigin, CellSize, CanDisengage, and moved position!
        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadProblems = [];
        CampaignState? loadedState = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "in-place-save", set, loadProblems);
        Assert.NotNull(loadedState);
        Assert.Empty(loadProblems);

        CampaignRunner restored = new(rules, loadedState!) { DefaultCombatControl = CombatControlMode.Manual };
        CombatObservation restoredObs = restored.Fights.ObserveCombat(rng)!;
        Assert.True(restoredObs.InPlace);
        Assert.Equal(origin, restoredObs.WorldOrigin);
        Assert.Equal(1f, restoredObs.CellSize);
        Assert.True(restoredObs.CanDisengage);
        CombatantObservation restoredAvatar = restoredObs.Combatants.Single(c => c.Name == "Avatar");
        Assert.Equal(targetStep, restoredAvatar.Position);

        // 2. Seamless disengage syncs party live world position to Avatar's moved combat cell (10, 11) without reloading area!
        CampaignCombatCommandResult disengageRes = restored.Fights.SubmitCombat(new CombatCommand.Disengage(0), rng);
        Assert.True(disengageRes.Accepted, disengageRes.Reason);
        Assert.Null(restored.State.PendingCombat);
        Assert.Equal(origin.X + targetStep.X, restored.State.X);
        Assert.Equal(origin.Y + targetStep.Y, restored.State.Y);
        ContinuousPoseState restoredPose = ContinuousWorldDomain.StateOf(restored.State.Domains);
        Assert.Equal(origin.X + targetStep.X + 0.5, restoredPose.X, precision: 3);
        Assert.Equal(origin.Y + targetStep.Y + 0.5, restoredPose.Y, precision: 3);

        // 3. Now run a fight to victory against the bandit and confirm the bandit's corpse & loot stay on its exact final world cell!
        restored.State.X = 10;
        restored.State.Y = 9;
        restoredPose.X = 10.5;
        restoredPose.Y = 9.5;
        restored.DefaultCombatControl = CombatControlMode.Automatic;
        restored.RunEvent(evt, rng);
        Assert.Null(restored.State.PendingCombat);

        Character banditChar = restored.State.Characters.AllCharacters.Find("in-place-sync.meadow.bandit")!;
        Assert.True(DefeatedRule.Holds(rules, banditChar));
        Whereabouts? corpsePos = Whereabouts.Of(new CampaignContext(restored, null, []), banditChar);
        Assert.NotNull(corpsePos);
        Assert.Equal(restored.State.Area.QualifiedId, corpsePos!.Value.Area);
        Assert.InRange(corpsePos.Value.CellX, 8, 12);
        Assert.InRange(corpsePos.Value.CellY, 6, 10);
        Assert.Contains(banditChar.Pack.Copies, i => i.Item.Id == "bandit_coin");
    }

    [Fact]
    public void InPlaceCombat_SessionProjection_EmitsLiveOrthographicCameraGroundHeightsAndWorldSpots()
    {
        using TempModules scratch = new();
        string dir = WriteTerrainInPlaceCampaign(scratch, "in-place-proj");
        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        List<string> containers = new[]
        {
            Path.Combine(repoModules, "classic"),
            Path.Combine(Rules.FixturesRoot, "test-art"),
            dir,
        }.Select(path => EngineContentTests.Pack(path, scratch)).ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("in-place-proj", "42").Succeeded);
            Assert.True(debug.Event("ambush_house").Succeeded);

            Assert.Equal(Screen.Combat, session.Screen);
            Assert.True(session.IsInPlaceCombat(session.CombatMetadata));

            JsonObject projection = SessionProjection.Build(session);
            JsonObject fight = projection["fight"]!.AsObject();
            Assert.True(fight["inPlace"]!.GetValue<bool>());
            Assert.True(fight["canDisengage"]!.GetValue<bool>());
            Assert.Equal("in_place", fight["presentation"]!.GetValue<string>());

            JsonObject worldOrigin = fight["worldOrigin"]!.AsObject();
            int ox = worldOrigin["x"]!.GetValue<int>();
            int oy = worldOrigin["y"]!.GetValue<int>();

            JsonObject fieldObj = fight["field"]!.AsObject();
            int w = fieldObj["width"]!.GetValue<int>();
            int d = fieldObj["depth"]!.GetValue<int>();
            JsonArray groundHeights = fieldObj["groundHeights"]!.AsArray();
            Assert.Equal(w * d, groundHeights.Count);
            Assert.NotNull(fieldObj["blockedEdges"]);

            JsonObject camera = fight["camera"]!.AsObject();
            Assert.True(camera["inPlace"]!.GetValue<bool>());
            Assert.True(camera["orthographic"]!.GetValue<bool>());
            Assert.True(camera["orthoHeight"]!.GetValue<double>() > 0);
            Assert.Equal(3, camera["target"]!.AsArray().Count);

            // Every combatant's worldPos aligns with (worldOrigin + position + 0.5).
            foreach (JsonNode? node in fight["members"]!.AsArray())
            {
                JsonObject member = node!.AsObject();
                JsonObject pos = member["position"]!.AsObject();
                JsonObject wp = member["worldPos"]!.AsObject();
                Assert.Equal(ox + pos["x"]!.GetValue<int>() + 0.5, wp["x"]!.GetValue<double>(), precision: 2);
                Assert.Equal(oy + pos["y"]!.GetValue<int>() + 0.5, wp["z"]!.GetValue<double>(), precision: 2);
            }
        });
    }

    /// <summary>R13375-1: Headless CLI <c>combat inspect --json</c> exposes field terrain, blocked edges, and move/freeMoves.</summary>
    [Fact]
    public void InPlaceCombat_HeadlessCliInspect_ExposesFieldBlockedEdgesAndFreeMoves()
    {
        using TempModules scratch = new();
        string voxelDir = scratch.Module(
            "in-place-cli-voxels",
            "campaign",
            requires: TempModules.Require("scifi-2d6", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(voxelDir, "tex.png"), TestFiles.SolidPng(16, 16, 120, 120, 130));
        scratch.Write("in-place-cli-voxels/world.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "tex.png" },
              { "type": "surface_set", "id": "hull", "surfaces": { "metal": { "texture": "tex" } } },
              { "type": "character", "id": "marine", "extends": "scifi-2d6:guard", "name": "Marine" },
              { "type": "character", "id": "drone_tpl", "extends": "scifi-2d6:guard", "name": "Sentry Drone" },
              {
                "type": "combat",
                "id": "deck_skirmish",
                "extends": "scifi-2d6:standard",
                "name": "Deck Skirmish",
                "presentation": "in_place",
                "layout": "in_place",
                "field": { "width": 7, "height": 7, "metric": "chebyshev" }
              },
              {
                "type": "event",
                "id": "fight_drone",
                "kind": "combat",
                "combat": "deck_skirmish",
                "against": ["in-place-cli-voxels.deck_a.sentry"]
              },
              {
                "type": "area",
                "id": "deck_a",
                "name": "Starship Deck A",
                "renderer": "voxels",
                "voxels": {
                  "surfaces": "hull",
                  "cell_size": 3.0,
                  "resolution": 8,
                  "walls": "metal",
                  "floors": "metal",
                  "ceilings": "metal",
                  "profiles": { "#": { "shape": "solid" } },
                  "cells": [
                    ".......",
                    ".......",
                    "....#..",
                    ".......",
                    ".......",
                    ".......",
                    "......."
                  ]
                },
                "map": [
                  "+--+--+--+--+--+--+--+",
                  "|                    |",
                  "+  +  +  +  +  +  +  +",
                  "|                    |",
                  "+  +  +  +  +--+  +  +",
                  "|        |  |  |     |",
                  "+  +  +  +  +--+  +  +",
                  "|        D           |",
                  "+  +  +  +  +  +  +  +",
                  "|        |           |",
                  "+  +  +  +  +  +  +  +",
                  "|                    |",
                  "+  +  +  +  +  +  +  +",
                  "|                    |",
                  "+--+--+--+--+--+--+--+"
                ],
                "doors": [
                  { "id": "bulkhead", "at": [2, 3], "facing": "east", "locked": false }
                ],
                "triggers": [
                  { "at": [2, 3], "event": "fight_drone", "once": false }
                ],
                "characters": [
                  { "id": "sentry", "extends": "drone_tpl", "name": "Sentry Drone", "position": { "at": [4, 3] } }
                ],
                "entries": { "start": { "at": [1, 3], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "deck_campaign",
                "name": "Deck CLI Campaign",
                "party": { "min": 1, "max": 4 },
                "starting_party": ["marine"],
                "start": { "area": "deck_a", "entry": "start" }
              }
            ]
            """);

        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        string scriptPath = Path.Combine(scratch.Root, "inspect-door.script");
        File.WriteAllText(scriptPath, """
            forward
            combat inspect
            combat disengage
            open
            back
            forward
            combat inspect
            """);

        (int code, string output) = CampaignTests.Run(
            scratch,
            "play",
            "--campaign", voxelDir,
            "--modules", repoModules,
            "--modules", Rules.FixturesRoot,
            "--seed", "7",
            "--combat-control", "manual",
            "--script", scriptPath,
            "--json");
        Assert.Equal(TalesCli.Ok, code);

        using JsonDocument doc = JsonDocument.Parse(output);
        List<JsonElement> inspects = doc.RootElement.GetProperty("transcript").EnumerateArray()
            .Where(step => step.GetProperty("command").GetString() == "combat inspect")
            .Select(step => step.GetProperty("combat"))
            .ToList();
        Assert.Equal(2, inspects.Count);

        static bool HasEdge(JsonElement fieldEl, int fx, int fy, int tx, int ty) =>
            fieldEl.GetProperty("blockedEdges").EnumerateArray().Any(e =>
                e.GetProperty("from").GetProperty("x").GetInt32() == fx
                && e.GetProperty("from").GetProperty("y").GetInt32() == fy
                && e.GetProperty("to").GetProperty("x").GetInt32() == tx
                && e.GetProperty("to").GetProperty("y").GetInt32() == ty
                && e.GetProperty("blocksMovement").GetBoolean()
                && e.GetProperty("blocksSight").GetBoolean());

        JsonElement closedField = inspects[0].GetProperty("field");
        Assert.Equal(7, closedField.GetProperty("width").GetInt32());
        Assert.Equal(7, closedField.GetProperty("height").GetInt32());
        Assert.Contains(closedField.GetProperty("terrain").EnumerateArray(), t =>
            t.GetProperty("x").GetInt32() == 4
            && t.GetProperty("y").GetInt32() == 2
            && !t.GetProperty("passable").GetBoolean()
            && t.GetProperty("blocksSight").GetBoolean());
        Assert.True(HasEdge(closedField, 2, 3, 3, 3)); // Closed door blocks movement & sight
        Assert.True(HasEdge(closedField, 2, 2, 3, 2)); // Adjacent wall blocks movement & sight

        JsonElement openedField = inspects[1].GetProperty("field");
        Assert.False(HasEdge(openedField, 2, 3, 3, 3)); // Opened door clears the edge
        Assert.True(HasEdge(openedField, 2, 2, 3, 2));  // Adjacent wall still blocks

        // Also check classic ruleset in-place CLI JSON exposes isMove + freeMoves on pendingDecision actions.
        string terrainDir = WriteTerrainInPlaceCampaign(scratch, "in-place-cli-terrain");
        (ModuleSet terrainSet, RuleSet terrainRules, CampaignRunner terrainRunner) = LoadCampaign(scratch, terrainDir);
        Definition ambush = terrainRules.Find(DefinitionTypes.Event, "in-place-cli-terrain:ambush_house", out _)!;
        terrainRunner.RunEvent(ambush, DeterministicRandom.Shared);
        string saveFile = Path.Combine(scratch.Root, "terrain-pending.json");
        File.WriteAllText(saveFile, SaveFile.ToJson(terrainRunner.State, terrainSet));
        string inspectOnly = Path.Combine(scratch.Root, "inspect-only.script");
        File.WriteAllText(inspectOnly, "combat inspect\n");

        (int tCode, string tOutput) = CampaignTests.Run(
            scratch,
            "play",
            "--campaign", terrainDir,
            "--modules", repoModules,
            "--modules", Rules.FixturesRoot,
            "--load", saveFile,
            "--script", inspectOnly,
            "--json");
        Assert.Equal(TalesCli.Ok, tCode);
        using JsonDocument tDoc = JsonDocument.Parse(tOutput);
        JsonElement tCombat = tDoc.RootElement.GetProperty("transcript").EnumerateArray()
            .Single(step => step.GetProperty("command").GetString() == "combat inspect")
            .GetProperty("combat");
        Assert.True(tCombat.GetProperty("field").GetProperty("terrain").GetArrayLength() > 0);
        JsonElement actions = tCombat.GetProperty("pendingDecision").GetProperty("actions");
        Assert.Contains(actions.EnumerateArray(), a => a.GetProperty("isMove").GetBoolean());
        Assert.Contains(actions.EnumerateArray(), a =>
            a.TryGetProperty("freeMoves", out JsonElement fm)
            && fm.ValueKind == JsonValueKind.Array
            && fm.GetArrayLength() > 0);
    }

    /// <summary>R13375-2: Ordinary spawned encounter enemies leave loot-bearing corpses at their final world cells in-place.</summary>
    [Fact]
    public void InPlaceCombat_SpawnedEncounterEnemies_LeaveLootBearingCorpsesAtFinalWorldCells()
    {
        using TempModules scratch = new();
        string dir = scratch.Module(
            "in-place-encounter-loot",
            "campaign",
            requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "tex.png"), TestFiles.SolidPng(16, 16, 110, 140, 100));
        File.WriteAllBytes(Path.Combine(dir, "height.png"), TestFiles.SolidPng(16, 16, 128, 128, 128));
        scratch.Write("in-place-encounter-loot/world.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "tex.png" },
              { "type": "asset", "id": "height_img", "media": "image", "file": "height.png" },
              { "type": "surface_set", "id": "mats", "surfaces": { "grass": { "texture": "tex" } } },
              {
                "type": "item",
                "id": "raider_token",
                "name": "Raider Token",
                "kind": "trinket",
                "cost": 5,
                "currency": "classic:gold",
                "weight": 0.1
              },
              {
                "type": "item",
                "id": "encounter_gem",
                "name": "Encounter Gem",
                "kind": "trinket",
                "cost": 25,
                "currency": "classic:gold",
                "weight": 0.1
              },
              {
                "type": "loot-table",
                "id": "raider_spoils",
                "name": "Raider Spoils",
                "entries": [
                  { "item": "encounter_gem", "weight": 1, "count": 1 }
                ]
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Avatar",
                "race": "classic:human",
                "stats": { "str": 18, "dex": 16, "con": 16, "int": 12, "wis": 12, "cha": 12 },
                "vitals": { "tracks": { "hit_points": { "current": 60, "max": 60 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 60 }] },
                "belongings": { "equipment": ["classic:long_sword"] }
              },
              {
                "type": "character",
                "id": "raider_tpl",
                "name": "Meadow Raider",
                "race": "classic:human",
                "stats": { "str": 8, "dex": 8, "con": 8, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 2, "max": 2 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 2 }] },
                "belongings": { "pack": ["raider_token"] }
              },
              {
                "type": "encounter",
                "id": "meadow_ambush",
                "name": "Meadow Ambush",
                "members": [{ "character": "raider_tpl", "count": 1 }],
                "loot_table": "raider_spoils"
              },
              {
                "type": "combat",
                "id": "in_place_tactical",
                "extends": "classic:standard",
                "name": "In-Place Skirmish",
                "presentation": "in_place",
                "layout": "in_place",
                "field": { "width": 9, "height": 9, "metric": "chebyshev" }
              },
              {
                "type": "event",
                "id": "spawn_raider",
                "kind": "combat",
                "combat": "in_place_tactical",
                "encounter": "meadow_ambush"
              },
              {
                "type": "area",
                "id": "meadow",
                "name": "Meadow",
                "renderer": "terrain",
                "continuous": { "bounds": { "min": [0, 0, -2], "max": [16, 16, 12] } },
                "terrain": {
                  "size": [16, 16],
                  "cell_size": 1.0,
                  "surfaces": "mats",
                  "heights": { "image": "height_img", "low": 0.0, "high": 0.0 },
                  "grounds": [{ "id": "grass", "surface": "grass", "key": "#3ca03c" }]
                },
                "entries": { "start": { "at": [8, 8], "facing": "north", "pos": [8.5, 8.5, 0.0] } }
              },
              {
                "type": "campaign",
                "id": "enc_loot_demo",
                "name": "Encounter Loot Demo",
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"],
                "start": { "area": "meadow", "entry": "start" }
              }
            ]
            """);

        (_, RuleSet rules, CampaignRunner runner) = LoadCampaign(scratch, dir);
        runner.DefaultCombatControl = CombatControlMode.Automatic;
        Definition evt = rules.Find(DefinitionTypes.Event, "in-place-encounter-loot:spawn_raider", out _)!;
        runner.RunEvent(evt, DeterministicRandom.Shared);
        Assert.Null(runner.State.PendingCombat);

        Character? corpse = runner.State.Characters.AllCharacters.All
            .FirstOrDefault(c => c.Name.StartsWith("Meadow Raider", StringComparison.Ordinal));
        Assert.NotNull(corpse);
        Assert.True(DefeatedRule.Holds(rules, corpse!));
        Whereabouts? pos = Whereabouts.Of(new CampaignContext(runner, null, []), corpse!);
        Assert.NotNull(pos);
        Assert.Equal(runner.State.Area.QualifiedId, pos!.Value.Area);
        Assert.InRange(pos.Value.CellX, 4, 12);
        Assert.InRange(pos.Value.CellY, 4, 12);
        Assert.Contains(corpse!.Pack.Copies, i => i.Item.Id == "raider_token");
        Assert.Contains(corpse!.Pack.Copies, i => i.Item.Id == "encounter_gem");
    }

    /// <summary>R13375-3: Automatic combat movement detours around closed doors and steps through opened doors.</summary>
    [Fact]
    public void InPlaceCombat_AutoMovement_DetoursAroundClosedDoorAndStepsThroughOpenedDoor()
    {
        using TempModules scratch = new();
        string dir = scratch.Module(
            "in-place-automove",
            "campaign",
            requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "tex.png"), TestFiles.SolidPng(16, 16, 120, 120, 130));
        scratch.Write("in-place-automove/world.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "tex.png" },
              { "type": "surface_set", "id": "hull", "surfaces": { "metal": { "texture": "tex" } } },
              {
                "type": "character",
                "id": "brawler",
                "name": "Brawler",
                "race": "classic:human",
                "stats": { "str": 16, "dex": 18, "con": 14, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 40, "max": 40 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 40 }] },
                "belongings": { "equipment": ["classic:long_sword"] }
              },
              {
                "type": "character",
                "id": "foe_tpl",
                "name": "Foe",
                "race": "classic:human",
                "stats": { "str": 10, "dex": 4, "con": 10, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] },
                "belongings": { "equipment": ["classic:long_sword"] }
              },
              {
                "type": "combat",
                "id": "deck_skirmish",
                "extends": "classic:standard",
                "name": "Deck Skirmish",
                "initiative": "self.dex",
                "presentation": "in_place",
                "layout": "in_place",
                "field": { "width": 7, "height": 7, "metric": "manhattan" }
              },
              {
                "type": "event",
                "id": "fight_foe",
                "kind": "combat",
                "combat": "deck_skirmish",
                "against": ["in-place-automove.deck_a.foe"]
              },
              {
                "type": "area",
                "id": "deck_a",
                "name": "Deck A",
                "renderer": "voxels",
                "voxels": {
                  "surfaces": "hull",
                  "cell_size": 3.0,
                  "resolution": 8,
                  "walls": "metal",
                  "floors": "metal",
                  "ceilings": "metal"
                },
                "map": [
                  "+--+--+--+--+--+--+--+",
                  "|                    |",
                  "+  +  +  +  +  +  +  +",
                  "|                    |",
                  "+  +  +  +  +  +  +  +",
                  "|        |           |",
                  "+  +  +  +  +  +  +  +",
                  "|        D           |",
                  "+  +  +  +  +  +  +  +",
                  "|        |           |",
                  "+  +  +  +  +  +  +  +",
                  "|                    |",
                  "+  +  +  +  +  +  +  +",
                  "|                    |",
                  "+--+--+--+--+--+--+--+"
                ],
                "characters": [
                  { "id": "foe", "extends": "foe_tpl", "name": "Foe", "position": { "at": [4, 3] } }
                ],
                "entries": { "start": { "at": [2, 3], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "deck_campaign",
                "name": "AutoMove Campaign",
                "party": { "min": 1, "max": 4 },
                "starting_party": ["brawler"],
                "start": { "area": "deck_a", "entry": "start" }
              }
            ]
            """);

        (_, RuleSet rules, CampaignRunner runner) = LoadCampaign(scratch, dir);
        Definition evt = rules.Find(DefinitionTypes.Event, "in-place-automove:fight_foe", out _)!;
        var rng = DeterministicRandom.Shared;

        // 1. Closed door at (2,3)->(3,3): automatic actor stepping from (2,3) toward (4,3) MUST NOT cross (2,3)->(3,3).
        runner.RunEvent(evt, rng);
        CombatObservation obsClosed = runner.Fights.ObserveCombat(rng)!;
        CombatantObservation brawlerClosed = obsClosed.Combatants.Single(c => c.Name == "Brawler");
        Assert.Equal(new Cell(2, 3), brawlerClosed.Position);

        CampaignCombatCommandResult stepClosed = runner.Fights.StepCombatAutomatically(brawlerClosed.Id, rng);
        Assert.True(stepClosed.Accepted, stepClosed.Reason);
        foreach (CombatFact fact in stepClosed.Observation.Facts)
        {
            if (fact is MoveFact mv && mv.Who == "Brawler")
            {
                bool crossedClosedDoor = (mv.From == new Cell(2, 3) && mv.To == new Cell(3, 3))
                    || (mv.From == new Cell(3, 3) && mv.To == new Cell(2, 3));
                Assert.False(crossedClosedDoor, $"Automatic movement crossed closed door: {mv.From} -> {mv.To}");
            }
        }

        // 2. Disengage, open door at (2,3) east, reset brawler to (2,3), and confirm automatic movement steps directly through (2,3)->(3,3).
        Assert.True(runner.Fights.SubmitCombat(new CombatCommand.Disengage(0), rng).Accepted);
        runner.State.X = 2;
        runner.State.Y = 3;
        runner.State.OpenedDoors.Add(runner.State.EdgeKey(runner.State.Area, new AreaEdge(2, 3, Facing.East)));
        Character foeChar = runner.State.Characters.AllCharacters.Find("in-place-automove.deck_a.foe")!;
        runner.State.Characters.AllCharacters.Place(foeChar, new CharacterPosition(runner.State.Area, 4, 3, Facing.West));

        runner.RunEvent(evt, rng);
        CombatObservation obsOpen = runner.Fights.ObserveCombat(rng)!;
        CombatantObservation brawlerOpen = obsOpen.Combatants.Single(c => c.Name == "Brawler");
        Assert.Equal(new Cell(2, 3), brawlerOpen.Position);

        CampaignCombatCommandResult stepOpen = runner.Fights.StepCombatAutomatically(brawlerOpen.Id, rng);
        Assert.True(stepOpen.Accepted, stepOpen.Reason);
        Assert.Contains(stepOpen.Observation.Facts.OfType<MoveFact>(), mv =>
            mv.Who == "Brawler" && mv.From == new Cell(2, 3) && mv.To == new Cell(3, 3));
    }

    /// <summary>R13375-4: In-place combat frames distant live <c>against</c> opponents without clamping or teleporting them on disengage.</summary>
    [Fact]
    public void InPlaceCombat_LiveOpponentWindow_CoversDistantAgainstNpcWithoutClampingOnDisengage()
    {
        using TempModules scratch = new();
        string dir = scratch.Module(
            "in-place-window",
            "campaign",
            requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "tex.png"), TestFiles.SolidPng(16, 16, 110, 140, 100));
        File.WriteAllBytes(Path.Combine(dir, "height.png"), TestFiles.SolidPng(32, 32, 128, 128, 128));
        scratch.Write("in-place-window/world.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "tex.png" },
              { "type": "asset", "id": "height_img", "media": "image", "file": "height.png" },
              { "type": "surface_set", "id": "mats", "surfaces": { "grass": { "texture": "tex" } } },
              {
                "type": "action",
                "id": "deck_cone",
                "name": "Deck Cone",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "6",
                "area": { "shape": "cone", "size": "3", "width": "60", "origin": "self", "hits": "enemies", "blocked_by_walls": false },
                "always": [{ "op": "damage", "amount": "6" }]
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Avatar",
                "race": "classic:human",
                "stats": { "str": 16, "dex": 18, "con": 14, "int": 12, "wis": 12, "cha": 12 },
                "vitals": { "tracks": { "hit_points": { "current": 40, "max": 40 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 40 }] },
                "belongings": { "equipment": ["classic:long_sword"] },
                "combat": { "actions": [{ "action": "deck_cone" }] }
              },
              {
                "type": "character",
                "id": "foe_tpl",
                "name": "Scout",
                "race": "classic:human",
                "stats": { "str": 10, "dex": 6, "con": 10, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 10 }] }
              },
              {
                "type": "combat",
                "id": "in_place_tactical",
                "extends": "classic:standard",
                "name": "Wide Skirmish",
                "initiative": "self.dex",
                "presentation": "in_place",
                "layout": "in_place",
                "field": { "width": 11, "height": 11, "metric": "chebyshev" }
              },
              {
                "type": "event",
                "id": "engage_scouts",
                "kind": "combat",
                "combat": "in_place_tactical",
                "against": ["in-place-window.plains.near_foe", "in-place-window.plains.far_foe"]
              },
              {
                "type": "event",
                "id": "engage_only_far",
                "kind": "combat",
                "combat": "in_place_tactical",
                "against": ["in-place-window.plains.far_foe"]
              },
              {
                "type": "encounter",
                "id": "empty_conditional_encounter",
                "name": "Empty Conditional Encounter",
                "members": [{ "character": "foe_tpl", "count": 1, "when": "false" }]
              },
              {
                "type": "event",
                "id": "empty_win_text",
                "kind": "text",
                "text": "Empty conditional encounter routed to on_win."
              },
              {
                "type": "event",
                "id": "regular_empty_fight",
                "kind": "combat",
                "combat": "classic:standard",
                "encounter": "empty_conditional_encounter",
                "on_win": "empty_win_text"
              },
              {
                "type": "area",
                "id": "plains",
                "name": "Wide Plains",
                "renderer": "terrain",
                "continuous": { "bounds": { "min": [0, 0, -2], "max": [32, 32, 12] } },
                "terrain": {
                  "size": [32, 32],
                  "cell_size": 1.0,
                  "surfaces": "mats",
                  "heights": { "image": "height_img", "low": 0.0, "high": 0.0 },
                  "grounds": [{ "id": "grass", "surface": "grass", "key": "#3ca03c" }]
                },
                "characters": [
                  { "id": "near_foe", "extends": "foe_tpl", "name": "Near Scout", "position": { "at": [27, 20] } },
                  { "id": "far_foe", "extends": "foe_tpl", "name": "Far Scout", "position": { "at": [2, 20] } }
                ],
                "entries": { "start": { "at": [20, 20], "facing": "east", "pos": [20.5, 20.5, 0.0] } }
              },
              {
                "type": "campaign",
                "id": "window_demo",
                "name": "Window Demo",
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"],
                "start": { "area": "plains", "entry": "start" }
              }
            ]
            """);

        (_, RuleSet rules, CampaignRunner runner) = LoadCampaign(scratch, dir);
        Definition evt = rules.Find(DefinitionTypes.Event, "in-place-window:engage_scouts", out _)!;
        var rng = DeterministicRandom.Shared;

        // R13375-14: Give Far Scout a scheduled outside-combat condition deadline and verify mixed-fight exclusion preserves it!
        Definition anyCond = rules.OfType(DefinitionTypes.Condition).First();
        Character farCharPre = runner.State.Characters.AllCharacters.Find("in-place-window.plains.far_foe")!;
        farCharPre.ActiveConditions.Apply(anyCond);
        farCharPre.ActiveConditions.Entries[0].NextTurnMs = 123_456L;

        runner.RunEvent(evt, rng);
        Assert.Equal(123_456L, farCharPre.ActiveConditions.Entries[0].NextTurnMs); // Excluded scout's deadline untouched!
        PendingCombatState pending = runner.State.PendingCombat!;
        CombatAreaOrigin origin = pending.AreaOrigin!.Value;

        // Near Scout at world (27, 20) fits in the shifted 11x11 window alongside Avatar at (20, 20) with ZERO clamping!
        // Far Scout at world (2, 20) is outside the 11x11 window, so it is NOT placed at an invented cell in local combat (R13375-10)!
        PendingFightMember avatarStart = pending.Members.Single(m => m.Name == "Avatar");
        PendingFightMember nearStart = pending.Members.Single(m => m.Name == "Near Scout");
        Assert.DoesNotContain(pending.Members, m => m.Name == "Far Scout");
        Assert.Equal(20, origin.WorldOriginX + avatarStart.Position!.Value.X);
        Assert.Equal(20, origin.WorldOriginY + avatarStart.Position!.Value.Y);
        Assert.Equal(27, origin.WorldOriginX + nearStart.Position!.Value.X);
        Assert.Equal(20, origin.WorldOriginY + nearStart.Position!.Value.Y);

        // Take a real turn (let Near Scout take a turn too!) before disengaging: Far Scout stays untouched at (2, 20)!
        CombatObservation obs0 = runner.Fights.ObserveCombat(rng)!;
        Assert.DoesNotContain(obs0.Combatants, c => c.Name == "Far Scout");
        CampaignCombatCommandResult endHeroTurn = runner.Fights.SubmitCombat(new CombatCommand.EndTurn(obs0.PendingDecision!.ActorId), rng);
        Assert.True(endHeroTurn.Accepted, endHeroTurn.Reason);

        CampaignCombatCommandResult dis = runner.Fights.SubmitCombat(new CombatCommand.Disengage(0), rng);
        Assert.True(dis.Accepted, dis.Reason);

        CampaignContext ctx = new(runner, null, []);
        Character nearChar = runner.State.Characters.AllCharacters.Find("in-place-window.plains.near_foe")!;
        Character farChar = runner.State.Characters.AllCharacters.Find("in-place-window.plains.far_foe")!;
        Whereabouts nearAfter = Whereabouts.Of(ctx, nearChar)!.Value;
        Whereabouts farAfter = Whereabouts.Of(ctx, farChar)!.Value;
        Assert.InRange(nearAfter.CellX, 20, 27); // Near Scout walked west toward Avatar on its real turn
        Assert.Equal(20, nearAfter.CellY);
        Assert.Equal(2, farAfter.CellX); // Far Scout NEVER teleported even after a full turn!
        Assert.Equal(20, farAfter.CellY);
        Assert.False(DefeatedRule.Holds(rules, farChar));

        // R13375-11 & R13375-14: Even when ONLY far_foe is named in against (every opponent is out of window),
        // it must NOT be deployed at an invented cell or teleported, AND Avatar's scheduled condition deadline survives intact!
        Character heroChar = runner.State.Party[0];
        heroChar.ActiveConditions.Apply(anyCond);
        heroChar.ActiveConditions.Entries[0].NextTurnMs = 987_654L;

        IReadOnlyList<PlayFact> loneFarFacts = runner.RunEvent(
            rules.Find(DefinitionTypes.Event, "in-place-window:engage_only_far", out _)!,
            rng);
        Assert.Null(runner.State.PendingCombat);
        Assert.Contains(loneFarFacts.OfType<TextFact>(), t => t.Text.Contains("combat range", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(987_654L, heroChar.ActiveConditions.Entries[0].NextTurnMs); // Party deadline preserved!
        Assert.Equal(123_456L, farCharPre.ActiveConditions.Entries[0].NextTurnMs); // Excluded scout deadline preserved!
        Whereabouts farAfterLone = Whereabouts.Of(ctx, farChar)!.Value;
        Assert.Equal(2, farAfterLone.CellX);
        Assert.Equal(20, farAfterLone.CellY);
        Assert.False(DefeatedRule.Holds(rules, farChar));

        // R13375-15: Ordinary non-in-place encounter whose conditional enemy group spawns zero members still wins immediately and follows on_win!
        IReadOnlyList<PlayFact> emptyRegularFacts = runner.RunEvent(
            rules.Find(DefinitionTypes.Event, "in-place-window:regular_empty_fight", out _)!,
            rng);
        Assert.Null(runner.State.PendingCombat);
        Assert.Contains(emptyRegularFacts.OfType<TextFact>(), t => t.Text == "Empty conditional encounter routed to on_win.");
    }

    /// <summary>R13375-5: Walkable raised <c>.cubeobject</c> floor slabs share one consistent height across projection, figures, and post-combat restore.</summary>
    [Fact]
    public void InPlaceCombat_RaisedCubeSlab_UsesConsistentFloorHeightAcrossProjectionFiguresAndExit()
    {
        using TempModules scratch = new();
        string dir = scratch.Module(
            "in-place-slab",
            "campaign",
            requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "tex.png"), TestFiles.SolidPng(16, 16, 120, 120, 120));
        File.WriteAllBytes(Path.Combine(dir, "height.png"), TestFiles.SolidPng(16, 16, 128, 128, 128));
        // Walkable stone dais: 5x5 cells centered at (10.5, 10.5), cellSize 0.25, sy=1 => slab top is z = 0.25 (< step_height 0.4).
        File.WriteAllText(
            Path.Combine(dir, "dais.cubeobject"),
            PackCubeObject("dais", cellSize: 0.25, surfaces: ["stone"], sx: 20, sy: 1, sz: 20, cx: -10, cy: 0, cz: -10, lookAt: (_, _, _) => 1));

        scratch.Write("in-place-slab/world.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "tex.png" },
              { "type": "asset", "id": "height_img", "media": "image", "file": "height.png" },
              { "type": "asset", "id": "dais_mesh", "media": "cube_object", "file": "dais.cubeobject" },
              { "type": "surface_set", "id": "mats", "surfaces": { "grass": { "texture": "tex" }, "stone": { "texture": "tex" } } },
              {
                "type": "action",
                "id": "deck_cone",
                "name": "Deck Cone",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "6",
                "area": { "shape": "cone", "size": "3", "width": "60", "origin": "self", "hits": "enemies", "blocked_by_walls": false },
                "always": [{ "op": "damage", "amount": "6" }]
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Avatar",
                "race": "classic:human",
                "stats": { "str": 16, "dex": 18, "con": 14, "int": 12, "wis": 12, "cha": 12 },
                "vitals": { "tracks": { "hit_points": { "current": 40, "max": 40 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 40 }] },
                "belongings": { "equipment": ["classic:long_sword"] },
                "combat": { "actions": [{ "action": "deck_cone" }] }
              },
              {
                "type": "character",
                "id": "guard_tpl",
                "name": "Dais Guard",
                "race": "classic:human",
                "stats": { "str": 10, "dex": 6, "con": 10, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 15, "max": 15 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 15 }] }
              },
              {
                "type": "combat",
                "id": "in_place_tactical",
                "extends": "classic:standard",
                "name": "Dais Skirmish",
                "presentation": "in_place",
                "layout": "in_place",
                "field": { "width": 9, "height": 9, "metric": "chebyshev" }
              },
              {
                "type": "event",
                "id": "fight_guard",
                "kind": "combat",
                "combat": "in_place_tactical",
                "against": ["in-place-slab.plaza.guard"]
              },
              {
                "type": "area",
                "id": "plaza",
                "name": "Stone Plaza",
                "renderer": "terrain",
                "camera": { "preset": "isometric", "pitch": 55, "yaw": 45, "ortho_size": 10 },
                "continuous": {
                  "bounds": { "min": [0, 0, -2], "max": [16, 16, 12] },
                  "step_height": 0.4,
                  "body_height": 1.6,
                  "eye_height": 1.4
                },
                "terrain": {
                  "size": [16, 16],
                  "cell_size": 1.0,
                  "surfaces": "mats",
                  "heights": { "image": "height_img", "low": 0.0, "high": 0.0 },
                  "grounds": [{ "id": "grass", "surface": "grass", "key": "#3ca03c" }]
                },
                "cube_objects": [
                  {
                    "id": "dais",
                    "pos": [10.5, 10.5, 0.0],
                    "surfaces": "mats",
                    "parts": [{ "id": "slab", "cube_object": "dais_mesh", "solid": true }]
                  }
                ],
                "characters": [
                  { "id": "guard", "extends": "guard_tpl", "name": "Dais Guard", "position": { "at": [10, 9] } }
                ],
                "entries": { "start": { "at": [10, 11], "facing": "north", "pos": [10.5, 11.5, 0.25] } }
              },
              {
                "type": "campaign",
                "id": "slab_demo",
                "name": "Slab Demo",
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"],
                "start": { "area": "plaza", "entry": "start" }
              }
            ]
            """);

        // 1. Core projection + headless continuous ground + post-combat pose restore all agree on slab top 0.25!
        (_, RuleSet rules, CampaignRunner runner) = LoadCampaign(scratch, dir);
        Assert.Equal(0.25, runner.Grid.GroundAt(runner.State.Area, 10.5, 11.5), precision: 2);
        Definition evt = rules.Find(DefinitionTypes.Event, "in-place-slab:fight_guard", out _)!;
        var rng = DeterministicRandom.Shared;
        runner.RunEvent(evt, rng);

        PendingCombatState pending = runner.State.PendingCombat!;
        ProjectedBattlefield projected = runner.Fights.ProjectedBattlefieldFor(pending)!;
        int lx = 10 - projected.WorldOriginX;
        int ly = 11 - projected.WorldOriginY;
        Assert.Equal(0.25f, projected.GroundHeights![lx, ly], precision: 2);
        Assert.Equal(0.25f, AreaCombatProjector.SampleWalkableFloor(projected, 10.5f, 11.5f, (_, _) => 0f), precision: 2);

        // Disengage on the dais: restored ContinuousPoseState.Z and guard world Z both stay at 0.25 (not bare terrain 0.0)!
        Assert.True(runner.Fights.SubmitCombat(new CombatCommand.Disengage(0), rng).Accepted);
        ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
        Assert.Equal(0.25, pose.Z, precision: 2);

        // 2. Game SessionProjection emits worldPos.y = 0.25 and matching field.groundHeights = 0.25 on the dais!
        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        List<string> containers = new[]
        {
            Path.Combine(repoModules, "classic"),
            Path.Combine(Rules.FixturesRoot, "test-art"),
            dir,
        }.Select(path => EngineContentTests.Pack(path, scratch)).ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("in-place-slab", "42").Succeeded);
            Assert.True(debug.Event("fight_guard").Succeeded);

            JsonObject projection = SessionProjection.Build(session);
            JsonObject fight = projection["fight"]!.AsObject();
            JsonObject fieldObj = fight["field"]!.AsObject();
            int w = fieldObj["width"]!.GetValue<int>();
            JsonArray heights = fieldObj["groundHeights"]!.AsArray();
            JsonObject avatarMember = fight["members"]!.AsArray()
                .Select(n => n!.AsObject())
                .Single(m => m["name"]!.GetValue<string>() == "Avatar");
            int px = avatarMember["position"]!["x"]!.GetValue<int>();
            int py = avatarMember["position"]!["y"]!.GetValue<int>();
            double cellHeight = heights[(py * w) + px]!.GetValue<double>();
            double memberY = avatarMember["worldPos"]!["y"]!.GetValue<double>();
            Assert.Equal(0.25, cellHeight, precision: 2);
            Assert.Equal(0.25 + 0.04, memberY, precision: 2);
        });
    }

    /// <summary>R13375-6: Wall-blocked line AoEs stop at closed door edges and thin side walls, and extend once the door opens.</summary>
    [Fact]
    public void InPlaceCombat_WallBlockedLineSpell_StopsAtClosedDoorAndExtendsWhenOpened()
    {
        Dictionary<(Cell From, Cell To), BlockedEdge> closedEdges = new()
        {
            [(new Cell(2, 2), new Cell(3, 2))] = new BlockedEdge(true, true),
            [(new Cell(3, 2), new Cell(2, 2))] = new BlockedEdge(true, true),
            [(new Cell(2, 3), new Cell(3, 3))] = new BlockedEdge(true, true), // Closed door
            [(new Cell(3, 3), new Cell(2, 3))] = new BlockedEdge(true, true),
            [(new Cell(2, 4), new Cell(3, 4))] = new BlockedEdge(true, true),
            [(new Cell(3, 4), new Cell(2, 4))] = new BlockedEdge(true, true),
            [(new Cell(2, 3), new Cell(2, 2))] = new BlockedEdge(true, true), // Side wall blocking northern lateral cell
            [(new Cell(2, 2), new Cell(2, 3))] = new BlockedEdge(true, true),
        };
        RuleSet classicRules = Rules.Classic();
        Definition combatDef = classicRules.OfType(DefinitionTypes.Combat).First();
        CombatField closedField = CombatField.Of(classicRules, combatDef, encounter: null, baseTerrain: new Dictionary<Cell, Terrain>(), tilemapOverride: null, blockedEdges: closedEdges)!;

        IReadOnlyList<Cell> closedHit = CombatGeometry.AreaCells(
            closedField,
            shape: "line",
            size: 5,
            width: 3,
            caster: new Cell(1, 3),
            aim: new Cell(2, 3),
            blockedByWalls: true);

        Assert.Contains(new Cell(2, 3), closedHit);
        Assert.Contains(new Cell(2, 4), closedHit);
        Assert.DoesNotContain(new Cell(2, 2), closedHit); // Blocked laterally by wall edge (2,3)->(2,2)
        Assert.DoesNotContain(new Cell(3, 3), closedHit); // Blocked forward by closed door (2,3)->(3,3)
        Assert.DoesNotContain(new Cell(4, 3), closedHit);

        Dictionary<(Cell From, Cell To), BlockedEdge> openedEdges = new(closedEdges);
        openedEdges.Remove((new Cell(2, 3), new Cell(3, 3)));
        openedEdges.Remove((new Cell(3, 3), new Cell(2, 3)));
        CombatField openedField = CombatField.Of(classicRules, combatDef, encounter: null, baseTerrain: new Dictionary<Cell, Terrain>(), tilemapOverride: null, blockedEdges: openedEdges)!;

        IReadOnlyList<Cell> openedHit = CombatGeometry.AreaCells(
            openedField,
            shape: "line",
            size: 5,
            width: 3,
            caster: new Cell(1, 3),
            aim: new Cell(2, 3),
            blockedByWalls: true);

        Assert.Contains(new Cell(2, 3), openedHit);
        Assert.Contains(new Cell(3, 3), openedHit);
        Assert.Contains(new Cell(4, 3), openedHit);
        Assert.Contains(new Cell(5, 3), openedHit);
        Assert.DoesNotContain(new Cell(2, 2), openedHit); // Side wall still blocks (2,2)
    }

    /// <summary>R13375-8: Configurable combat stride and metre-based movement budgets convert cleanly across previews, execution, and AI while checking intermediate barriers.</summary>
    [Fact]
    public void InPlaceCombat_StrideAndMetreMovementBudget_RespectsCellSizeAndIntermediateBarriers()
    {
        using TempModules scratch = new();
        string dir = scratch.Module(
            "in-place-stride",
            "campaign",
            requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "tex.png"), TestFiles.SolidPng(16, 16, 100, 150, 100));
        File.WriteAllBytes(Path.Combine(dir, "height.png"), TestFiles.SolidPng(16, 16, 128, 128, 128));
        // Water barrier column at px == 10 (world x == 10), open grass elsewhere.
        File.WriteAllBytes(Path.Combine(dir, "ground.png"), TestFiles.RgbaPng(16, 16, (px, _) =>
            px == 10 ? ((byte)30, (byte)80, (byte)200, (byte)255) : ((byte)60, (byte)160, (byte)60, (byte)255)));

        scratch.Write("in-place-stride/world.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "tex.png" },
              { "type": "asset", "id": "height_img", "media": "image", "file": "height.png" },
              { "type": "asset", "id": "ground_img", "media": "image", "file": "ground.png" },
              { "type": "surface_set", "id": "mats", "surfaces": { "grass": { "texture": "tex" }, "water": { "texture": "tex" } } },
              {
                "type": "action",
                "id": "step_one",
                "name": "Step",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [{ "op": "move", "distance": "1", "within": "1" }]
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Runner",
                "race": "classic:human",
                "stats": { "str": 14, "dex": 18, "con": 12, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 30, "max": 30 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 30 }] },
                "combat": { "actions": [{ "action": "step_one" }] }
              },
              {
                "type": "character",
                "id": "foe_tpl",
                "name": "Target",
                "race": "classic:human",
                "stats": { "str": 10, "dex": 4, "con": 10, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] }
              },
              {
                "type": "combat",
                "id": "stride_fight",
                "extends": "classic:standard",
                "name": "Stride Fight",
                "surprise": "0",
                "initiative": "self.dex",
                "presentation": "in_place",
                "layout": "in_place",
                "field": { "width": 11, "height": 11, "metric": "manhattan", "stride": 1.0 },
                "actions": [{ "action": "step_one" }]
              },
              {
                "type": "combat",
                "id": "metre_fight",
                "extends": "classic:standard",
                "name": "Metre Fight",
                "surprise": "0",
                "initiative": "self.dex",
                "presentation": "in_place",
                "layout": "in_place",
                "field": { "width": 11, "height": 11, "metric": "manhattan", "movement_unit": "metres" },
                "actions": [{ "action": "step_one" }]
              },
              {
                "type": "event",
                "id": "fight_stride",
                "kind": "combat",
                "combat": "stride_fight",
                "against": ["in-place-stride.field_a.foe"]
              },
              {
                "type": "event",
                "id": "fight_metres",
                "kind": "combat",
                "combat": "metre_fight",
                "against": ["in-place-stride.field_a.foe"]
              },
              {
                "type": "area",
                "id": "field_a",
                "name": "Half-Metre Field",
                "renderer": "terrain",
                "continuous": {
                  "bounds": { "min": [0, 0, -2], "max": [16, 16, 12] },
                  "surfaces": [{ "id": "water", "passable_when": "false" }]
                },
                "terrain": {
                  "size": [16, 16],
                  "cell_size": 0.5,
                  "surfaces": "mats",
                  "heights": { "image": "height_img", "low": 0.0, "high": 0.0 },
                  "ground_map": "ground_img",
                  "grounds": [
                    { "id": "grass", "surface": "grass", "key": "#3ca03c" },
                    { "id": "water", "surface": "water", "key": "#1e50c8" }
                  ]
                },
                "characters": [
                  { "id": "foe", "extends": "foe_tpl", "name": "Target", "position": { "at": [4, 8] } }
                ],
                "entries": { "start": { "at": [9, 8], "facing": "west", "pos": [9.5, 8.5, 0.0] } }
              },
              {
                "type": "campaign",
                "id": "stride_demo",
                "name": "Stride Demo",
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"],
                "start": { "area": "field_a", "entry": "start" }
              }
            ]
            """);

        (_, RuleSet rules, CampaignRunner runner) = LoadCampaign(scratch, dir);
        var rng = DeterministicRandom.Shared;

        // 1. Stride 1.0 m on 0.5 m ground => distance=1 yields 2 cells in preview, execution, and AI, while water at x=10 blocks jumping to x=11!
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "in-place-stride:fight_stride", out _)!, rng);
        CombatObservation obsStride = runner.Fights.ObserveCombat(rng)!;
        Assert.Equal(0.5f, obsStride.CellSize);
        Assert.Equal(1.0f, obsStride.Field!.Stride);
        CombatantObservation hero = obsStride.Combatants.Single(c => c.Name == "Runner");
        Cell start = hero.Position!.Value;
        CombatActionChoice stepChoice = obsStride.PendingDecision!.Actions.Single(a => a.ActionId == "in-place-stride:step_one");
        // FreeMoves reaches 2 cells west (start.X - 2, start.Y) on open grass, but CANNOT cross the water barrier at world x=10 to (start.X + 2, start.Y)!
        Assert.Contains(stepChoice.FreeMoves!, m => m.Destination == new Cell(start.X - 2, start.Y) && m.Cost == 2);
        Assert.DoesNotContain(stepChoice.FreeMoves!, m => m.Destination == new Cell(start.X + 2, start.Y));

        // Automatic turn (AI) also steps 2 full cells west toward Foe at (4, 8) using distance=1!
        CampaignCombatCommandResult aiStep = runner.Fights.StepCombatAutomatically(hero.Id, rng);
        Assert.True(aiStep.Accepted, aiStep.Reason);
        MoveFact mv = aiStep.Observation.Facts.OfType<MoveFact>().First(f => f.Who == "Runner");
        Assert.Equal(2, mv.Cells);
        Assert.Equal(new Cell(start.X - 2, start.Y), mv.To);

        // Disengage and reset to (9, 8) to verify movement_unit="metres" identically!
        Assert.True(runner.Fights.SubmitCombat(new CombatCommand.Disengage(0), rng).Accepted);
        runner.State.X = 9;
        runner.State.Y = 8;
        ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
        pose.X = 9.5;
        pose.Y = 8.5;

        runner.RunEvent(rules.Find(DefinitionTypes.Event, "in-place-stride:fight_metres", out _)!, rng);
        CombatObservation obsMetres = runner.Fights.ObserveCombat(rng)!;
        Assert.Equal("metres", obsMetres.Field!.MovementUnit);
        Cell startM = obsMetres.Combatants.Single(c => c.Name == "Runner").Position!.Value;
        CombatActionChoice stepM = obsMetres.PendingDecision!.Actions.Single(a => a.ActionId == "in-place-stride:step_one");
        Assert.Contains(stepM.FreeMoves!, m => m.Destination == new Cell(startM.X - 2, startM.Y) && m.Cost == 2);
        Assert.DoesNotContain(stepM.FreeMoves!, m => m.Destination == new Cell(startM.X + 2, startM.Y));
    }

    /// <summary>R13375-7: Multi-cell actor footprints (2x2) reserve all cells on deployment/occupancy, require sufficiently wide doorways, and work with targeting and AoE.</summary>
    [Fact]
    public void InPlaceCombat_MultiCellFootprint_BlocksFullSpaceAndRequiresWideDoorway()
    {
        using TempModules scratch = new();
        string dir = scratch.Module(
            "in-place-footprint",
            "campaign",
            requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "tex.png"), TestFiles.SolidPng(16, 16, 120, 120, 120));
        scratch.Write("in-place-footprint/world.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "tex.png" },
              { "type": "surface_set", "id": "hull", "surfaces": { "stone": { "texture": "tex" } } },
              {
                "type": "action",
                "id": "fire_burst",
                "name": "Fire Burst",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "8",
                "area": { "shape": "radius", "size": "0", "origin": "cell", "hits": "enemies", "blocked_by_walls": false },
                "always": [{ "op": "damage", "amount": "5" }]
              },
              {
                "type": "character",
                "id": "dragon_hero",
                "name": "Hatchling Dragon",
                "footprint": [2, 2],
                "race": "classic:human",
                "stats": { "str": 16, "dex": 18, "con": 14, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 50, "max": 50 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 50 }] },
                "belongings": { "equipment": ["classic:long_sword"] }
              },
              {
                "type": "character",
                "id": "knight_tpl",
                "name": "Knight",
                "race": "classic:human",
                "stats": { "str": 14, "dex": 14, "con": 12, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 30, "max": 30 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 30 }] },
                "belongings": { "equipment": ["classic:long_sword"] },
                "combat": { "actions": [{ "action": "fire_burst" }] }
              },
              {
                "type": "combat",
                "id": "hall_skirmish",
                "extends": "classic:standard",
                "name": "Hall Skirmish",
                "surprise": "0",
                "initiative": "self.dex",
                "presentation": "in_place",
                "layout": "in_place",
                "field": { "width": 7, "height": 7, "metric": "manhattan" }
              },
              {
                "type": "event",
                "id": "dragon_fight",
                "kind": "combat",
                "combat": "hall_skirmish",
                "against": ["in-place-footprint.hall.knight"]
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Pillared Hall",
                "renderer": "voxels",
                "voxels": {
                  "surfaces": "hull",
                  "cell_size": 2.0,
                  "resolution": 8,
                  "walls": "stone",
                  "floors": "stone",
                  "ceilings": "stone"
                },
                "map": [
                  "+--+--+--+--+--+--+--+",
                  "|        |           |",
                  "+  +  +  +  +  +  +  +",
                  "|                    |",
                  "+  +  +  +  +  +  +  +",
                  "|        |           |",
                  "+  +  +  +  +  +  +  +",
                  "|        |           |",
                  "+  +  +  +  +  +  +  +",
                  "|                    |",
                  "+  +  +  +  +  +  +  +",
                  "|                    |",
                  "+  +  +  +  +  +  +  +",
                  "|        |           |",
                  "+--+--+--+--+--+--+--+"
                ],
                "characters": [
                  { "id": "knight", "extends": "knight_tpl", "name": "Knight", "position": { "at": [5, 1] } }
                ],
                "entries": { "start": { "at": [1, 1], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "fp_demo",
                "name": "Footprint Demo",
                "party": { "min": 1, "max": 4 },
                "starting_party": ["dragon_hero"],
                "start": { "area": "hall", "entry": "start" }
              }
            ]
            """);

        (_, RuleSet rules, CampaignRunner runner) = LoadCampaign(scratch, dir);
        var rng = DeterministicRandom.Shared;
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "in-place-footprint:dragon_fight", out _)!, rng);

        CombatObservation obs = runner.Fights.ObserveCombat(rng)!;
        CombatantObservation dragon = obs.Combatants.Single(c => c.Name == "Hatchling Dragon");
        Assert.Equal(2, dragon.FootprintWidth);
        Assert.Equal(2, dragon.FootprintHeight);
        Assert.Equal(new Cell(1, 1), dragon.Position);

        // Dividing wall sits between x=2 and x=3, with:
        // - a 1-cell narrow opening at row 1 (y=1 open, y=0 and y=2 walled),
        // - a 2-cell wide opening at rows 4..5 (both y=4 and y=5 open)!
        CombatField field = CombatField.ForPending(rules, runner.State.PendingCombat!, runner.Fights.ProjectedBattlefieldFor(runner.State.PendingCombat!)!)!;
        // 2x2 dragon CANNOT step through the 1-cell doorway at row 1 (either (1,1)->(2,1) or (2,1)->(3,1))!
        Assert.False(field.CanStepFootprint(new Cell(1, 1), new Cell(2, 1), 2, 2));
        Assert.False(field.CanStepFootprint(new Cell(2, 1), new Cell(3, 1), 2, 2));
        Assert.False(field.CanStepFootprint(new Cell(1, 0), new Cell(2, 0), 2, 2));
        // 2x2 dragon CAN step directly through the 2-cell doorway at rows 4..5!
        Assert.True(field.CanStepFootprint(new Cell(1, 4), new Cell(2, 4), 2, 2));
        Assert.True(field.CanStepFootprint(new Cell(2, 4), new Cell(3, 4), 2, 2));

        CombatActionChoice moveAction = obs.PendingDecision!.Actions.First(a => a.IsMoveAction);
        // Any path from (1,1) to (3,0) or (3,1) must detour south through the 2-cell doorway (cost >= 8, never crossing (2,1) or (2,0))!
        CombatMoveChoice? toEastNorth = moveAction.FreeMoves!.FirstOrDefault(m => m.Destination == new Cell(3, 0));
        if (toEastNorth is not null)
        {
            Assert.True(toEastNorth.Cost >= 8, $"Expected detour cost >= 8 around 1-cell door, got {toEastNorth.Cost}");
            Assert.DoesNotContain(new Cell(2, 0), toEastNorth.Path);
            Assert.DoesNotContain(new Cell(2, 1), toEastNorth.Path);
        }

        // 2x2 dragon CAN walk south and cross through the 2-cell opening at rows 4..5 to anchor at (3, 4)!
        Assert.Contains(moveAction.FreeMoves!, m => m.Destination == new Cell(3, 4));

        // Verify a 1x1 Knight cannot step onto ANY of the dragon's 4 occupied cells {(1,1),(2,1),(1,2),(2,2)},
        // AND can hit the dragon with melee from (3, 1) (adjacent to its eastern cell (2,1)) or AoE targeting its bottom-right cell (2,2)!
        Assert.Equal(1, field.FootprintDistance(new Cell(1, 1), 2, 2, new Cell(3, 1), 1, 1)); // Adjacent to east cell (2,1)!
        Assert.Equal(1, field.FootprintDistance(new Cell(1, 1), 2, 2, new Cell(2, 3), 1, 1)); // Adjacent to south-east cell (2,2)!

        // End dragon's turn -> Knight's turn (set Knight manual so we can inspect its blocked cells & cast radius-0 AoE on dragon's SE cell (2,2)!).
        CombatantObservation knightObs = obs.Combatants.Single(c => c.Name == "Knight");
        Assert.True(runner.Fights.SetCombatController(knightObs.Id, CombatControlMode.Manual, rng).Accepted);
        CampaignCombatCommandResult afterDragonEnd = runner.Fights.SubmitCombat(new CombatCommand.EndTurn(dragon.Id), rng);
        Assert.True(afterDragonEnd.Accepted, afterDragonEnd.Reason);
        CombatDecision knightDec = afterDragonEnd.Observation.PendingDecision!;
        Assert.Equal(knightObs.Id, knightDec.ActorId);

        // Knight cannot move into ANY of the dragon's 4 cells (specifically (2,1) right across the 1-cell doorway!).
        CombatActionChoice knightMove = knightDec.Actions.First(a => a.IsMoveAction);
        Assert.DoesNotContain(knightMove.FreeMoves!, m => m.Destination == new Cell(2, 1));
        Assert.DoesNotContain(knightMove.FreeMoves!, m => m.Destination == new Cell(2, 2));

        // Radius-0 Fire Burst aimed at dragon's northeast occupied cell (2, 1) (visible through row-1 doorway, NOT its anchor (1, 1)) hits the dragon!
        CombatActionChoice burst = knightDec.Actions.Single(a => a.ActionId == "in-place-footprint:fire_burst");
        CampaignCombatCommandResult burstRes = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(knightObs.Id, burst.Id, [], null, TargetCell: new Cell(2, 1)),
            rng);
        Assert.True(burstRes.Accepted, burstRes.Reason);
        Assert.Equal(45m, burstRes.Observation.Combatants.Single(c => c.Id == dragon.Id).Tracks["hit_points"]);
    }

    /// <summary>R13375-9: Multi-story building supports stacked actors at the same XY, ladder/stair floor traversal, 3D LOS across stories, SessionProjection heights, and Floor 1 exit pose restore.</summary>
    [Fact]
    public void InPlaceCombat_MultiStoryBuilding_SupportsStackedActorsStairsLadderLosProjectionAndExit()
    {
        using TempModules scratch = new();
        string dir = scratch.Module(
            "in-place-multistory",
            "campaign",
            requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "tex.png"), TestFiles.SolidPng(16, 16, 120, 120, 120));
        File.WriteAllBytes(Path.Combine(dir, "height.png"), TestFiles.SolidPng(16, 16, 128, 128, 128));

        // Second-floor deck: 4x4 cells (world X in [8..12], Y in [8..12]), slab occupies z in [2.5..3.0] => walkable top at z = 3.0!
        // Ground floor beneath (z = 0.0) has 2.5 cells of clear headroom (> body_height 1.6), so both Floor 0 (z=0.0) and Floor 1 (z=3.0) are walkable!
        File.WriteAllText(
            Path.Combine(dir, "upper_deck.cubeobject"),
            PackCubeObject("upper_deck", cellSize: 0.5, surfaces: ["stone"], sx: 8, sy: 1, sz: 8, cx: -4, cy: 5, cz: -4, lookAt: (_, _, _) => 1));

        scratch.Write("in-place-multistory/world.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "tex.png" },
              { "type": "asset", "id": "height_img", "media": "image", "file": "height.png" },
              { "type": "asset", "id": "upper_deck", "media": "cube_object", "file": "upper_deck.cubeobject" },
              { "type": "surface_set", "id": "mats", "surfaces": { "grass": { "texture": "tex" }, "stone": { "texture": "tex" } } },
              {
                "type": "action",
                "id": "deck_cone",
                "name": "Deck Cone",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "6",
                "area": { "shape": "cone", "size": "3", "width": "60", "origin": "self", "hits": "enemies", "blocked_by_walls": false },
                "always": [{ "op": "damage", "amount": "6" }]
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Avatar",
                "race": "classic:human",
                "stats": { "str": 16, "dex": 18, "con": 14, "int": 12, "wis": 12, "cha": 12 },
                "vitals": { "tracks": { "hit_points": { "current": 40, "max": 40 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 40 }] },
                "belongings": { "equipment": ["classic:long_sword"] },
                "combat": { "actions": [{ "action": "deck_cone" }] }
              },
              {
                "type": "character",
                "id": "guard_tpl",
                "name": "Tower Guard",
                "race": "classic:human",
                "stats": { "str": 10, "dex": 6, "con": 10, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 15, "max": 15 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 15 }] }
              },
              {
                "type": "combat",
                "id": "tower_skirmish",
                "extends": "classic:standard",
                "name": "Tower Skirmish",
                "surprise": "0",
                "initiative": "self.dex",
                "presentation": "in_place",
                "layout": "in_place",
                "field": { "width": 9, "height": 9, "metric": "manhattan" }
              },
              {
                "type": "event",
                "id": "fight_tower",
                "kind": "combat",
                "combat": "tower_skirmish",
                "against": [
                  "in-place-multistory.tower.ground_guard",
                  "in-place-multistory.tower.upper_guard",
                  "in-place-multistory.tower.under_upper_guard",
                  "in-place-multistory.tower.courtyard_guard"
                ]
              },
              {
                "type": "area",
                "id": "tower",
                "name": "Two-Story Tower",
                "renderer": "terrain",
                "camera": { "preset": "isometric", "pitch": 55, "yaw": 45, "ortho_size": 10 },
                "continuous": {
                  "bounds": { "min": [0, 0, -2], "max": [16, 16, 12] },
                  "step_height": 0.4,
                  "body_height": 1.6,
                  "eye_height": 1.4
                },
                "terrain": {
                  "size": [16, 16],
                  "cell_size": 1.0,
                  "surfaces": "mats",
                  "heights": { "image": "height_img", "low": 0.0, "high": 0.0 },
                  "grounds": [{ "id": "grass", "surface": "grass", "key": "#3ca03c" }]
                },
                "cube_objects": [
                  {
                    "id": "second_floor",
                    "pos": [10.0, 10.0, 0.0],
                    "surfaces": "mats",
                    "parts": [{ "id": "deck", "cube_object": "upper_deck", "solid": true }]
                  }
                ],
                "objects": [
                  { "id": "tower_ladder", "name": "Wooden Ladder", "at": [11, 10] }
                ],
                "characters": [
                  { "id": "ground_guard", "extends": "guard_tpl", "name": "Ground Guard", "position": { "at": [9, 9], "pos": [9.5, 9.5, 0.0] } },
                  { "id": "upper_guard", "extends": "guard_tpl", "name": "Upper Guard", "position": { "at": [10, 9], "pos": [10.5, 9.5, 3.0] } },
                  { "id": "under_upper_guard", "extends": "guard_tpl", "name": "Under Guard", "position": { "at": [10, 9], "pos": [10.5, 9.5, 0.0] } },
                  { "id": "courtyard_guard", "extends": "guard_tpl", "name": "Courtyard Guard", "position": { "at": [9, 13], "pos": [9.5, 13.5, 0.0] } }
                ],
                "entries": { "start": { "at": [9, 9], "facing": "south", "pos": [9.5, 9.5, 3.0] } }
              },
              {
                "type": "campaign",
                "id": "tower_demo",
                "name": "Tower Demo",
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"],
                "start": { "area": "tower", "entry": "start" }
              }
            ]
            """);

        // 1. Core multi-story deployment, stacked actors, 3D LOS, ladder transition, and Floor 1 exit pose restore!
        (_, RuleSet rules, CampaignRunner runner) = LoadCampaign(scratch, dir);
        var rng = DeterministicRandom.Shared;
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "in-place-multistory:fight_tower", out _)!, rng);

        PendingCombatState pending = runner.State.PendingCombat!;
        ProjectedBattlefield projected = runner.Fights.ProjectedBattlefieldFor(pending)!;
        CombatField field = CombatField.ForPending(rules, pending, projected)!;
        Assert.True(field.HasMultiStory);

        CombatObservation obs = runner.Fights.ObserveCombat(rng)!;
        CombatantObservation avatar = obs.Combatants.Single(c => c.Name == "Avatar");
        CombatantObservation groundGuard = obs.Combatants.Single(c => c.Name == "Ground Guard");
        CombatantObservation courtyardGuard = obs.Combatants.Single(c => c.Name == "Courtyard Guard");

        // Stacked actors at the exact same world (9, 9) occupy Floor 1 (z=3.0) and Floor 0 (z=0.0) without colliding!
        Cell avatarCell = avatar.Position!.Value;
        Cell groundCell = groundGuard.Position!.Value;
        Cell courtyardCell = courtyardGuard.Position!.Value;
        Assert.Equal(avatarCell.X, groundCell.X);
        Assert.Equal(avatarCell.Y, groundCell.Y);
        Assert.Equal(1, avatarCell.Floor);
        Assert.Equal(0, groundCell.Floor);
        Assert.Equal(3.0f, field.FloorHeights[avatarCell], precision: 2);
        Assert.Equal(0.0f, field.FloorHeights[groundCell], precision: 2);

        // Elevation-aware 3D LOS:
        // - Through solid 2nd-floor slab directly beneath Avatar -> BLOCKED!
        Assert.False(field.CanSee(avatarCell, groundCell));
        // - From south balcony edge (world 9,11 Floor 1) out into open courtyard (world 9,13 Floor 0) -> CLEAR!
        Cell balconyEdge = new(9 - projected.WorldOriginX, 11 - projected.WorldOriginY, 1);
        Assert.True(field.CanSee(balconyEdge, courtyardCell));

        // Ladder at world (11, 10) links Floor 1 <-> Floor 0 cleanly, while stepping off non-ladder balcony edge to ground is blocked!
        Cell ladderTop = new(11 - projected.WorldOriginX, 10 - projected.WorldOriginY, 1);
        Cell ladderBottom = new(11 - projected.WorldOriginX, 10 - projected.WorldOriginY, 0);
        Assert.True(field.CanStep(ladderTop, ladderBottom));
        Assert.True(field.CanStep(ladderBottom, ladderTop));
        Cell belowBalcony = new(9 - projected.WorldOriginX, 12 - projected.WorldOriginY, 0);
        Assert.False(field.CanStep(balconyEdge, belowBalcony));

        // FreeMoves from Avatar (Floor 1) can walk to the ladder and climb down to Floor 0!
        CombatActionChoice moveChoice = obs.PendingDecision!.Actions.First(a => a.IsMoveAction);
        Assert.Contains(moveChoice.FreeMoves!, m => m.Destination == ladderBottom);

        // R13375-12: Cone spell cast upstairs from Floor 1 toward Upper Guard (10,9,Floor 1) hits Upper Guard on Floor 1
        // and MUST NOT hit Under Guard directly beneath on Floor 0 (even with blocked_by_walls: false)!
        CombatantObservation upperGuard = obs.Combatants.Single(c => c.Name == "Upper Guard");
        CombatantObservation underGuard = obs.Combatants.Single(c => c.Name == "Under Guard");
        Assert.Equal(1, upperGuard.Position!.Value.Floor);
        Assert.Equal(0, underGuard.Position!.Value.Floor);
        CombatActionChoice coneChoice = obs.PendingDecision.Actions.Single(a => a.ActionId == "in-place-multistory:deck_cone");
        CampaignCombatCommandResult coneRes = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(avatar.Id, coneChoice.Id, [upperGuard.Id], null),
            rng);
        Assert.True(coneRes.Accepted, coneRes.Reason);
        Assert.Equal(9m, coneRes.Observation.Combatants.Single(c => c.Id == upperGuard.Id).Tracks["hit_points"]); // 15 - 6 = 9 on Floor 1!
        Assert.Equal(15m, coneRes.Observation.Combatants.Single(c => c.Id == underGuard.Id).Tracks["hit_points"]); // Untouched on Floor 0!

        // Disengaging while still on Floor 1 restores ContinuousPoseState.Z = 3.0 (NOT ground 0.0), and Ground Guard stays at Z = 0.0!
        Assert.True(runner.Fights.SubmitCombat(new CombatCommand.Disengage(0), rng).Accepted);
        ContinuousPoseState poseAfter = ContinuousWorldDomain.StateOf(runner.State.Domains);
        Assert.Equal(3.0, poseAfter.Z, precision: 2);
        Character groundChar = runner.State.Characters.AllCharacters.Find("in-place-multistory.tower.ground_guard")!;
        Whereabouts groundAfter = Whereabouts.Of(new CampaignContext(runner, null, []), groundChar)!.Value;
        Assert.Equal(0.0, groundAfter.Z, precision: 2);

        // 2. Game SessionProjection + GameCommands carry `floor` through MoveChoice and combat-action paths (R13375-13)!
        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        List<string> containers = new[]
        {
            Path.Combine(repoModules, "classic"),
            Path.Combine(Rules.FixturesRoot, "test-art"),
            dir,
        }.Select(path => EngineContentTests.Pack(path, scratch)).ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("in-place-multistory", "42").Succeeded);
            Assert.True(debug.Event("fight_tower").Succeeded);

            JsonObject projection = SessionProjection.Build(session);
            JsonObject fight = projection["fight"]!.AsObject();
            JsonObject fieldObj = fight["field"]!.AsObject();
            Assert.NotNull(fieldObj["floorLevels"]);
            Assert.NotNull(fieldObj["verticalLinks"]);

            JsonObject avatarMember = fight["members"]!.AsArray().Select(n => n!.AsObject()).Single(m => m["name"]!.GetValue<string>() == "Avatar");
            JsonObject groundMember = fight["members"]!.AsArray().Select(n => n!.AsObject()).Single(m => m["name"]!.GetValue<string>() == "Ground Guard");
            Assert.Equal(1, avatarMember["position"]!["floor"]!.GetValue<int>());
            Assert.Equal(3.0 + 0.04, avatarMember["worldPos"]!["y"]!.GetValue<double>(), precision: 2);
            Assert.Equal(0.0 + 0.04, groundMember["worldPos"]!["y"]!.GetValue<double>(), precision: 2);

            // Find an upper-deck move (destination on floor 1) and a ladder descent move (path steps from floor 1 down to floor 0) in projection!
            JsonObject dec = fight["decision"]!.AsObject();
            string actorId = dec["actorId"]!.GetValue<string>();
            JsonObject projMoveAction = dec["actions"]!.AsArray().Select(n => n!.AsObject()).First(a => a["isMove"]!.GetValue<bool>());
            string moveChoiceId = projMoveAction["id"]!.GetValue<string>();
            JsonArray freeMoves = projMoveAction["freeMoves"]!.AsArray();

            JsonObject upperDeckMove = freeMoves.Select(n => n!.AsObject()).First(m =>
                m["destination"]!["floor"]?.GetValue<int>() == 1
                && m["destination"]!["x"]!.GetValue<int>() == avatarMember["position"]!["x"]!.GetValue<int>()
                && m["destination"]!["y"]!.GetValue<int>() == avatarMember["position"]!["y"]!.GetValue<int>() + 1);
            JsonObject ladderDescentMove = freeMoves.Select(n => n!.AsObject()).First(m =>
                (m["destination"]!["floor"]?.GetValue<int>() ?? 0) == 0
                && m["destination"]!["x"]!.GetValue<int>() == ladderBottom.X
                && m["destination"]!["y"]!.GetValue<int>() == ladderBottom.Y);

            // Execute upper-deck move (floor 1 -> floor 1) via GameCommands.Run JSON payload!
            string upperPayload = JsonSerializer.Serialize(new
            {
                action = "combat-action",
                actor = actorId,
                choice = moveChoiceId,
                targets = Array.Empty<string>(),
                path = upperDeckMove["path"],
            });
            using (JsonDocument cmdDoc = JsonDocument.Parse(upperPayload))
            {
                GameCommands.Run(session, engine, cmdDoc.RootElement);
            }

            JsonObject afterUpper = SessionProjection.Build(session)["fight"]!.AsObject();
            JsonObject avatarAfterUpper = afterUpper["members"]!.AsArray().Select(n => n!.AsObject()).Single(m => m["name"]!.GetValue<string>() == "Avatar");
            Assert.Equal(1, avatarAfterUpper["position"]!["floor"]!.GetValue<int>());
            Assert.Equal(upperDeckMove["destination"]!["y"]!.GetValue<int>(), avatarAfterUpper["position"]!["y"]!.GetValue<int>());

            // Restart fight fresh and execute ladder descent (floor 1 -> floor 0) via GameCommands.Run JSON payload!
            Assert.True(debug.Start("in-place-multistory", "42").Succeeded);
            Assert.True(debug.Event("fight_tower").Succeeded);
            string ladderPayload = JsonSerializer.Serialize(new
            {
                action = "combat-action",
                actor = actorId,
                choice = moveChoiceId,
                targets = Array.Empty<string>(),
                path = ladderDescentMove["path"],
            });
            using (JsonDocument cmdDoc = JsonDocument.Parse(ladderPayload))
            {
                GameCommands.Run(session, engine, cmdDoc.RootElement);
            }

            JsonObject afterLadder = SessionProjection.Build(session)["fight"]!.AsObject();
            JsonObject avatarAfterLadder = afterLadder["members"]!.AsArray().Select(n => n!.AsObject()).Single(m => m["name"]!.GetValue<string>() == "Avatar");
            Assert.Equal(0, avatarAfterLadder["position"]!["floor"]?.GetValue<int>() ?? 0);
            Assert.Equal(ladderBottom.X, avatarAfterLadder["position"]!["x"]!.GetValue<int>());
            Assert.Equal(ladderBottom.Y, avatarAfterLadder["position"]!["y"]!.GetValue<int>());
            Assert.Equal(0.0 + 0.04, avatarAfterLadder["worldPos"]!["y"]!.GetValue<double>(), precision: 2);
        });
    }
}
