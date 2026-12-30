using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Scene;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// The voxels area renderer's data: test-delve's Sunken Ossuary built from
/// its map and voxel profiles, played headless, and the checks on a voxels block.
/// </summary>
public sealed class VoxelAreaTests
{
    private static readonly string Delve = Path.Combine(Rules.FixturesRoot, "test-delve");

    [OptionalSiblingRepoFact("tales-shorts", "modules/wizardry-delve/module.json")]
    public void TheOssuaryPlaysHeadlesslyOverItsLogicalGrid()
    {
        string shortsModules = Rules.TalesShortsModulesRoot;
        string showcaseDelve = Path.Combine(shortsModules, "wizardry-delve");
        Golden.VerifyAt(
            Path.Combine(Rules.TalesShortsRoot, "golden", "wizardry-delve-ossuary.txt"),
            CliTranscript.Run(Rules.TalesShortsRoot,
                ["map", "render", "ossuary", "--module", showcaseDelve, "--modules", shortsModules],
                ["play", "--campaign", showcaseDelve, "--modules", shortsModules, "--seed", "7", "--fail-on-refusal",
                    "--script", Path.Combine(Rules.TalesShortsRoot, "scripts", "ossuary.script")]));
    }

    [Fact]
    public void TheOssuaryBuildsItsVoxelsFromItsMapAndProfiles()
    {
        ModuleSet set = ModuleLoader.Load(Delve, Rules.TestSearchPaths);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 7));
        runner.Begin(DeterministicRandom.Shared);
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "test-delve:descend_ossuary", out _)!, DeterministicRandom.Shared);
        Definition area = runner.State.Area;
        Assert.Equal("test-delve:ossuary", area.QualifiedId);

        // The places below are in the voxels the area is written in, each of them four a side.
        const int Detail = 4;
        AreaMap map = runner.Grid.PlayerMap(area);
        AreaVoxels voxels = AreaVoxels.Read(area, "test-rig-art:catacomb_surfaces", map.Width, map.Height);
        Assert.Equal(8 * Detail, voxels.Resolution);
        Assert.Equal(0.5f, voxels.EyeHeightInCells);
        Assert.Equal(0f, voxels.GroundAt(0.5f, 1.5f));
        Assert.Equal(3f / 8, voxels.GroundAt(3.5f, 1.5f));
        Assert.Equal(1.5f / 8, voxels.GroundAt(2.5f, 1.5f), 4);
        Assert.True(voxels.GroundAt(2.9f, 1.5f) > voxels.GroundAt(2.1f, 1.5f), "The west ramp rises east.");

        Dictionary<(int X, int Y, int Z), VoxelBlock> built = VoxelArchitecture.Build(voxels, map, runner.Grid.Map(area), sky: false);
        VoxelBlock? Of(Dictionary<(int X, int Y, int Z), VoxelBlock> from, int x, int y, int z) =>
            from.TryGetValue(((x * Detail) + 1, y * Detail, (z * Detail) + 1), out VoxelBlock block) ? block : null;

        // The bone gate on cell (5, 1)'s east edge builds an open static arch (lintel at y >= door_height)
        // in the static voxel world, while DoorsOf exposes the closed animated door slab separately (#11874).
        (int X, int Z) gate = ((6 * 8) - 1, (1 * 8) + 4);
        Assert.Null(Of(built, gate.X, 0, gate.Z));
        Assert.Null(Of(built, gate.X, 5, gate.Z));
        Assert.Equal(new VoxelBlock("stone"), Of(built, gate.X, 6, gate.Z));
        VoxelDoorSpec closedGate = Assert.Single(
            VoxelArchitecture.DoorsOf(voxels, map, runner.Grid.Map(area), area, runner.State),
            d => d.Edge == new AreaEdge(5, 1, Facing.East).Canonical);
        Assert.False(closedGate.IsOpen);

        // Solid rock fills its cell to the roof; the corridor's ceiling is at 9 and the hall's at 14.
        Assert.Equal(new VoxelBlock("stone"), Of(built, 3, 4, 3));
        Assert.Equal(new VoxelBlock("stone", Bottom: "vault"), Of(built, 4, 9, 12));
        Assert.Null(Of(built, 4, 8, 12));
        Assert.Equal(new VoxelBlock("stone", Bottom: "vault"), Of(built, (3 * 8) + 4, 14, 12));
        Assert.Null(Of(built, (3 * 8) + 4, 13, 12));

        // The dais floor is raised three voxels and wears bone; the diagonal at (2, 0) is open to the south-east.
        Assert.Equal(new VoxelBlock("stone", Top: "bone"), Of(built, (3 * 8) + 4, 2, 12));
        Assert.Null(Of(built, (3 * 8) + 4, 3, 12));
        Assert.Equal(new VoxelBlock("stone"), Of(built, (2 * 8) + 1, 4, 1));
        Assert.Null(Of(built, (2 * 8) + 6, 4, 6));

        // Opened, the static voxel arch is unchanged and DoorsOf reports the slab as open.
        runner.State.OpenedDoors.Add(runner.State.EdgeKey(area, new AreaEdge(5, 1, Facing.East)));
        Dictionary<(int X, int Y, int Z), VoxelBlock> opened = VoxelArchitecture.Build(voxels, runner.Grid.PlayerMap(area), runner.Grid.Map(area), sky: false);
        Assert.Null(Of(opened, gate.X, 0, gate.Z));
        Assert.Equal(new VoxelBlock("stone"), Of(opened, gate.X, 6, gate.Z));
        VoxelDoorSpec openGate = Assert.Single(
            VoxelArchitecture.DoorsOf(voxels, runner.Grid.PlayerMap(area), runner.Grid.Map(area), area, runner.State),
            d => d.Edge == new AreaEdge(5, 1, Facing.East).Canonical);
        Assert.True(openGate.IsOpen);
    }

    /// <summary>The crypt's timber and graves, by the rules of its kit: which piece lies where on which wall.</summary>
    [OptionalSiblingRepoFact("tales-shorts", "modules/wizardry-delve/module.json")]
    public void TheOssuaryWearsItsKit()
    {
        string shortsModules = Rules.TalesShortsModulesRoot;
        string showcaseDelve = Path.Combine(shortsModules, "wizardry-delve");
        RuleSet rules = ModuleLoader.Load(showcaseDelve, [shortsModules]).Rules!;
        VoxelDressing dressing = VoxelDressing.Read(rules, (Definition)rules.Find(DefinitionTypes.Area, "wizardry-delve:ossuary", out _)!)!;
        int cellResolution = dressing.Voxels.Resolution;
        List<string> lines = [];
        foreach (IGrouping<VoxelWall?, VoxelLaid> on in dressing.Laid.GroupBy(piece => piece.Wall))
        {
            lines.Add(on.Key is VoxelWall wall
                ? $"{Facings.Name(wall.Side)} wall from [{wall.X}, {wall.Y}], {wall.Length} by {wall.Height} voxels, {wall.Style!.Id}"
                : "floors and ceilings");
            lines.AddRange(on.GroupBy(piece => piece.Piece.Id, piece => on.Key is null ? $"[{piece.Face.Corner.X / cellResolution}, {piece.Face.Corner.Z / cellResolution}]" : $"{piece.Left}/{piece.Low}")
                .Select(places => $"  {places.Key} at {string.Join(", ", places)}"));
        }

        string expected = string.Join("\n", lines) + "\n";
        Golden.VerifyAt(Path.Combine(Rules.TalesShortsRoot, "golden", "wizardry-delve-ossuary-dressing.txt"), expected);

        using StringWriter cliOut = new();
        int code = Cli.TalesCli.Run(["map", "dressing", "ossuary", "--module", showcaseDelve, "--modules", shortsModules], cliOut, Rules.TalesShortsRoot);
        Assert.Equal(Cli.TalesCli.Ok, code);
        Assert.Equal(expected, cliOut.ToString().Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    [Fact]
    public void MapDressingCliPrintsVoxelKitPlacementAndRejectsUnkittedAreas()
    {
        using StringWriter textOut = new();
        int okText = Cli.TalesCli.Run(["map", "dressing", "ossuary", "--module", Delve, "--modules", Rules.ModulesRoot, "--modules", Rules.FixturesRoot], textOut, Rules.RepositoryRoot);
        Assert.Equal(Cli.TalesCli.Ok, okText);
        Assert.Contains("floors and ceilings", textOut.ToString(), StringComparison.Ordinal);
        Assert.Contains("wall from [", textOut.ToString(), StringComparison.Ordinal);

        using StringWriter jsonOut = new();
        int okJson = Cli.TalesCli.Run(["map", "dressing", "ossuary", "--module", Delve, "--modules", Rules.ModulesRoot, "--modules", Rules.FixturesRoot, "--json"], jsonOut, Rules.RepositoryRoot);
        Assert.Equal(Cli.TalesCli.Ok, okJson);
        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(jsonOut.ToString());
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("test-delve:ossuary", doc.RootElement.GetProperty("area").GetString());
        Assert.True(doc.RootElement.GetProperty("groups").GetArrayLength() > 0);

        using StringWriter errOut = new();
        int bad = Cli.TalesCli.Run(["map", "dressing", "entrance", "--module", CampaignTests.SampleCrypt, "--modules", Rules.ModulesRoot, "--modules", Rules.FixturesRoot], errOut, Rules.RepositoryRoot);
        Assert.Equal(Cli.TalesCli.Usage, bad);
        Assert.Contains("has no voxel kit dressing", errOut.ToString(), StringComparison.Ordinal);

        // Non-32 resolution (16-voxel preset): floor and ceiling cells must divide by the area's effective resolution, not 32 (#13230).
        using TempModules scratch = new();
        string campDir = scratch.Module(
            "res16",
            "campaign",
            requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(campDir, "stone.png"), TestFiles.SolidPng(4, 4, 140, 140, 145));
        scratch.Write("res16/world.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "stone.png" },
              {
                "type": "surface_set", "id": "set",
                "surfaces": { "stone": { "texture": "tex" } }
              },
              {
                "type": "voxel_kit", "id": "kit16", "name": "Kit 16", "surfaces": "set", "resolution": 16,
                "pieces": {
                  "coffer": {
                    "rows": [
                      "################", "#              #", "#              #", "#              #",
                      "#              #", "#              #", "#              #", "#              #",
                      "#              #", "#              #", "#              #", "#              #",
                      "#              #", "#              #", "#              #", "################"
                    ],
                    "legend": { "#": [{ "from": 0, "to": 1, "surface": "stone" }] }
                  }
                },
                "styles": {
                  "hall": {
                    "floor": { "rows": ["c"], "tiles": { "c": [{ "piece": "coffer" }] } },
                    "ceiling": { "rows": ["c"], "tiles": { "c": [{ "piece": "coffer" }] } }
                  }
                }
              },
              {
                "type": "area", "id": "room16", "name": "Room 16", "renderer": "voxels",
                "voxels": {
                  "surfaces": "set", "walls": "stone", "floors": "stone", "ceilings": "stone",
                  "kit": "kit16", "style": "hall",
                  "resolution": 16, "ceiling": 12, "cell_size": 2, "eye_height": 1.2
                },
                "map": [
                  "+--+--+",
                  "|     |",
                  "+  +  +",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign", "id": "camp", "name": "Res16",
                "start": { "area": "room16", "entry": "start" },
                "party": { "min": 1, "max": 4 }
              }
            ]
            """);

        using StringWriter res16Text = new();
        int res16Code = Cli.TalesCli.Run(["map", "dressing", "room16", "--module", campDir, "--modules", Rules.ModulesRoot, "--modules", Rules.FixturesRoot], res16Text, Rules.RepositoryRoot);
        Assert.Equal(Cli.TalesCli.Ok, res16Code);
        Assert.Contains("[0, 0]", res16Text.ToString(), StringComparison.Ordinal);
        Assert.Contains("[1, 0]", res16Text.ToString(), StringComparison.Ordinal);
        Assert.Contains("[0, 1]", res16Text.ToString(), StringComparison.Ordinal);
        Assert.Contains("[1, 1]", res16Text.ToString(), StringComparison.Ordinal);

        using StringWriter res16Json = new();
        int res16JsonCode = Cli.TalesCli.Run(["map", "dressing", "room16", "--module", campDir, "--modules", Rules.ModulesRoot, "--modules", Rules.FixturesRoot, "--json"], res16Json, Rules.RepositoryRoot);
        Assert.Equal(Cli.TalesCli.Ok, res16JsonCode);
        using System.Text.Json.JsonDocument res16Doc = System.Text.Json.JsonDocument.Parse(res16Json.ToString());
        string[] cells = res16Doc.RootElement.GetProperty("groups")
            .EnumerateArray()
            .Single(g => g.GetProperty("surface").GetString() == "floors and ceilings")
            .GetProperty("pieces")
            .EnumerateArray()
            .Single(p => p.GetProperty("piece").GetString() == "coffer")
            .GetProperty("at")
            .EnumerateArray()
            .Select(e => e.GetString()!)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["[0, 0]", "[0, 1]", "[1, 0]", "[1, 1]"], cells);
    }

    [Theory]
    [InlineData("\"walls\": \"stone\"", "\"walls\": \"marble\"", "$.voxels.walls")]
    [InlineData("\"##aub##\",", "", "$.voxels.cells")]
    [InlineData("\"##aub##\"", "\"##aXb##\"", "$.voxels.cells[0]")]
    [InlineData("\"..euw..\"", "\"#.euw..\"", "$.voxels.cells[1]")]
    [InlineData("\"shape\": \"slope\", \"rises\": \"east\", ", "\"shape\": \"slope\", ", "$.voxels.profiles['e']")]
    [InlineData("\"u\": { \"floor\": 3,", "\"u\": { \"floor\": 14,", "$.voxels.profiles['u']")]
    [InlineData("\"eye_height\": 1.5,", "\"eye_height\": 4,", "$.voxels.eye_height")]
    [InlineData("\"renderer\": \"voxels\",", "", "$.voxels")]
    public void ABadVoxelsBlockNamesItsPath(string find, string replace, string path)
    {
        using TempModules scratch = new();
        string copy = Path.Combine(scratch.Root, "test-delve");
        Directory.CreateDirectory(copy);
        foreach (string file in Directory.GetFiles(Delve))
        {
            File.Copy(file, Path.Combine(copy, Path.GetFileName(file)));
        }

        string areas = Path.Combine(copy, "areas.json");
        string text = File.ReadAllText(areas);
        Assert.Contains(find, text, StringComparison.Ordinal);
        File.WriteAllText(areas, text.Replace(find, replace, StringComparison.Ordinal));

        ModuleSet set = ModuleLoader.Load(copy, Rules.TestSearchPaths);
        Assert.True(
            set.Diagnostics.Any(d => d.Rule == "area.voxels" && d.JsonPath!.EndsWith(path[1..], StringComparison.Ordinal)),
            $"Expected area.voxels at {path}; got:{Environment.NewLine}{string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}"))}");
    }

    [Fact]
    public void PerProfileSky_MixedIndoorOutdoorCourtyard_BuildsIndoorCeilingsAndOmitsCourtyardCeilingsAndDressingAndCollision()
    {
        using TempModules scratch = new();
        string campDir = scratch.Module(
            "courtyard",
            "campaign",
            requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(campDir, "stone.png"), TestFiles.SolidPng(4, 4, 140, 140, 145));
        scratch.Write("courtyard/world.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "stone.png" },
              {
                "type": "surface_set", "id": "set",
                "surfaces": {
                  "stone": { "texture": "tex" },
                  "roof": { "texture": "tex" },
                  "lamp": { "texture": "tex", "glow": "#ffdd99" }
                }
              },
              {
                "type": "voxel_kit", "id": "kit", "name": "Kit", "surfaces": "set", "resolution": 8,
                "pieces": {
                  "coffer": {
                    "rows": ["########", "#      #", "#  ##  #", "#  ##  #", "#  ##  #", "#  ##  #", "#      #", "########"],
                    "legend": { "#": [{ "from": 0, "to": 1, "surface": "lamp" }] },
                    "light": { "at": [3, 3], "color": "#ffdd99", "intensity": 3, "range": 3 }
                  }
                },
                "styles": {
                  "hall": {
                    "ceiling": { "rows": ["c"], "tiles": { "c": [{ "piece": "coffer" }] } }
                  }
                }
              },
              { "type": "character", "id": "hero", "name": "Hero", "race": "classic:human", "stats": { "str": 14, "dex": 12, "con": 12, "int": 10, "wis": 10, "cha": 10 }, "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } }, "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] } },
              {
                "type": "area", "id": "hangar", "name": "Hangar", "renderer": "voxels",
                "clock": { "mode": "real_time" },
                "sky": { "color": "#4477aa", "horizon": "#bbddff" },
                "continuous": { "body_radius": 0.25, "body_height": 1.0, "eye_height": 0.8, "walk_speed": 4 },
                "voxels": {
                  "surfaces": "set", "walls": "stone", "floors": "stone", "ceilings": "roof",
                  "kit": "kit", "style": "hall",
                  "resolution": 8, "ceiling": 12, "cell_size": 2, "eye_height": 1.2,
                  "profiles": {
                    "o": { "sky": true, "ceiling": 10 }
                  },
                  "cells": [
                    ".o",
                    ".o"
                  ],
                  "prop_shapes": {
                    "chandelier": [{ "min": [-0.15, -0.15, 0], "max": [0.15, 0.15, 0.2], "surface": "lamp" }]
                  },
                  "props": [
                    { "shape": "chandelier", "at": [0, 0], "anchor": "ceiling" }
                  ]
                },
                "map": [
                  "+--+--+",
                  "|     |",
                  "+  +  +",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              { "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 4 }, "starting_party": ["hero"], "start": { "area": "hangar", "entry": "start" } }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, Rules.TestSearchPaths);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = set.Rules!;
        Definition area = rules.Find(DefinitionTypes.Area, "courtyard:hangar", out _)!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        AreaMap map = AutoTiler.MapOf(rules, area);
        AreaVoxels voxels = AreaVoxels.Read(rules, area, map.Width, map.Height);

        Assert.True(voxels.AreaHasSky);
        Assert.True(voxels.HasPerProfileSky);
        Assert.False(voxels.IsSkyAt(0, 0, areaSky: true));
        Assert.True(voxels.IsSkyAt(1, 0, areaSky: true));
        Assert.True(voxels.IsSkyAt(0, 0, areaSky: true, forceOpenAll: true));

        // 1. VoxelArchitecture builds solid ceilings indoors and omits them on sky: true courtyard cells.
        Dictionary<(int X, int Y, int Z), VoxelBlock> built = VoxelArchitecture.Build(voxels, map, map, sky: true);
        Assert.Equal(new VoxelBlock("stone", Bottom: "roof"), built[(4, 12, 4)]);       // indoor cell (0,0) ceiling at y=12
        Assert.False(built.ContainsKey((4, 11, 4)));                                    // indoor cell (0,0) air below ceiling
        Assert.False(built.ContainsKey(((1 * 8) + 4, 10, 4)));                          // courtyard cell (1,0) open overhead at y=10
        Assert.False(built.ContainsKey(((1 * 8) + 4, 12, 4)));                          // courtyard cell (1,0) open overhead at y=12
        Assert.True(built.ContainsKey(((1 * 8) + 7, 9, 4)));                            // courtyard east perimeter wall reaches y=9 (<10)
        Assert.False(built.ContainsKey(((1 * 8) + 7, 10, 4)));                          // courtyard east perimeter wall stops at ceiling=10

        // Overhead/isometric forceOpenAll omits all ceilings even on indoor cells.
        Dictionary<(int X, int Y, int Z), VoxelBlock> overhead = VoxelArchitecture.Build(voxels, map, map, sky: true, forceOpenAll: true);
        Assert.False(overhead.ContainsKey((4, 12, 4)));
        Assert.False(overhead.ContainsKey(((1 * 8) + 4, 10, 4)));

        // 2. VoxelDressing lays ceiling tiles and ceiling lamps ONLY on indoor cells (0,0) and (0,1).
        VoxelDressing dressing = VoxelDressing.Read(rules, area)!;
        List<(int X, int Y)> ceilingCells = dressing.Laid
            .Where(l => l.Wall is null && l.Face.Out.Y < 0)
            .Select(l => (l.Face.Corner.X / voxels.Resolution, l.Face.Corner.Z / voxels.Resolution))
            .Order()
            .ToList();
        Assert.Equal([(0, 0), (0, 1)], ceilingCells);
        Assert.Equal(2, dressing.Lamps.Count);

        // 3. Continuous collision has a real ceiling collider indoors and NO phantom ceiling collider in sky: true cells.
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 1))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            runner.Begin(DeterministicRandom.Shared);
            ISpatialSession session = runner.ActiveCollisionSession(area)!;

            // Cast straight up (Engine +Y = Tales +Z): indoor cell (0.5, 0.5) hits ceiling at y = 12/8 = 1.5; courtyard (1.5, 0.5) hits nothing.
            SpatialSegmentHit indoorUp = session.CastSegment(new SpatialVec3(0.5, 0.5, 0.5), new SpatialVec3(0.5, 4.0, 0.5));
            SpatialSegmentHit courtyardUp = session.CastSegment(new SpatialVec3(1.5, 0.5, 0.5), new SpatialVec3(1.5, 4.0, 0.5));
            Assert.True(indoorUp.Hit, "Expected solid ceiling collider above indoor cell (0,0).");
            Assert.InRange(indoorUp.Point.Y, 1.45, 1.55);
            Assert.False(courtyardUp.Hit, "Expected no phantom ceiling collider above sky: true courtyard cell (1,0).");
            runner.DisposeSpatial();
        });
    }

    [Fact]
    public void AreaSkyWithoutPerProfileSky_RemainsOpenAirEverywhere()
    {
        using TempModules scratch = new();
        string campDir = scratch.Module(
            "allsky",
            "campaign",
            requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(campDir, "stone.png"), TestFiles.SolidPng(4, 4, 140, 140, 145));
        scratch.Write("allsky/world.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "stone.png" },
              { "type": "surface_set", "id": "set", "surfaces": { "stone": { "texture": "tex" } } },
              { "type": "character", "id": "hero", "name": "Hero", "race": "classic:human", "stats": { "str": 14, "dex": 12, "con": 12, "int": 10, "wis": 10, "cha": 10 }, "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } }, "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] } },
              {
                "type": "area", "id": "yard", "name": "Yard", "renderer": "voxels",
                "sky": { "color": "#4477aa" },
                "continuous": { "body_radius": 0.25, "body_height": 1.0, "eye_height": 0.8, "walk_speed": 4 },
                "voxels": {
                  "surfaces": "set", "walls": "stone", "floors": "stone",
                  "resolution": 8, "ceiling": 12, "cell_size": 2, "eye_height": 1.2
                },
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              { "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 4 }, "starting_party": ["hero"], "start": { "area": "yard", "entry": "start" } }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, Rules.TestSearchPaths);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = set.Rules!;
        Definition area = rules.Find(DefinitionTypes.Area, "allsky:yard", out _)!;
        AreaMap map = AutoTiler.MapOf(rules, area);
        AreaVoxels voxels = AreaVoxels.Read(rules, area, map.Width, map.Height);

        Assert.True(voxels.AreaHasSky);
        Assert.False(voxels.HasPerProfileSky);
        Assert.True(voxels.IsSkyAt(0, 0, areaSky: true));
        Assert.True(voxels.IsSkyAt(1, 0, areaSky: true));

        Dictionary<(int X, int Y, int Z), VoxelBlock> built = VoxelArchitecture.Build(voxels, map, map, sky: true);
        Assert.False(built.ContainsKey((4, 12, 4)));
        Assert.False(built.ContainsKey(((1 * 8) + 4, 12, 4)));
    }

    [Fact]
    public void PerProfileSky_ValidationRejectsSkyWithoutAreaSky_AndCeilingPropInSkyCell()
    {
        using TempModules scratch = new();
        string campDir = scratch.Module(
            "badsky",
            "campaign",
            requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(campDir, "stone.png"), TestFiles.SolidPng(4, 4, 140, 140, 145));
        scratch.Write("badsky/world.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "stone.png" },
              { "type": "surface_set", "id": "set", "surfaces": { "stone": { "texture": "tex" } } },
              { "type": "character", "id": "hero", "name": "Hero", "race": "classic:human", "stats": { "str": 14, "dex": 12, "con": 12, "int": 10, "wis": 10, "cha": 10 }, "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } }, "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] } },
              {
                "type": "area", "id": "no_area_sky", "name": "No Area Sky", "renderer": "voxels",
                "voxels": {
                  "surfaces": "set", "walls": "stone", "floors": "stone",
                  "profiles": { "o": { "sky": true } },
                  "cells": [".o"]
                },
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "area", "id": "bad_ceiling_prop", "name": "Bad Ceiling Prop", "renderer": "voxels",
                "sky": { "color": "#4477aa" },
                "voxels": {
                  "surfaces": "set", "walls": "stone", "floors": "stone",
                  "profiles": { "o": { "sky": true } },
                  "cells": [".o"],
                  "prop_shapes": { "lamp": [{ "min": [-0.1, -0.1, 0], "max": [0.1, 0.1, 0.2], "surface": "stone" }] },
                  "props": [
                    { "shape": "lamp", "at": [0, 0], "anchor": "ceiling" },
                    { "shape": "lamp", "at": [1, 0], "anchor": "ceiling" }
                  ]
                },
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              { "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 4 }, "starting_party": ["hero"], "start": { "area": "no_area_sky", "entry": "start" } }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, Rules.TestSearchPaths);
        Assert.False(set.IsValid);
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.voxels" && d.JsonPath!.EndsWith("voxels.profiles['o'].sky", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.voxels" && d.JsonPath!.EndsWith("voxels.props[1].anchor", StringComparison.Ordinal));
        Assert.DoesNotContain(set.Diagnostics, d => d.JsonPath!.EndsWith("voxels.props[0].anchor", StringComparison.Ordinal));
    }
}
