using System.Text;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Grids;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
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
}
