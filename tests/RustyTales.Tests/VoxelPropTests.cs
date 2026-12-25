using System.Numerics;
using System.Text;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>Voxel props that tell when they break, and what solid parts are made of inside (#12320).</summary>
public sealed class VoxelPropTests
{
    private static ModuleSet Load(TempModules modules, string moreProps = "", bool valid = true, string lights = "")
    {
        string dir = modules.Module("prop-test", "campaign", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("placeholder-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "wall.png"), TestFiles.SolidPng(4, 4, 90, 90, 95));
        modules.Write("prop-test/all.json", $$"""
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "wall.png" },
              { "type": "surface_set", "id": "set", "surfaces": { "wall": { "texture": "tex" }, "floor": { "texture": "tex" }, "wood": { "texture": "tex" }, "concrete": { "texture": "tex" }, "glass": { "texture": "tex" }, "soot": { "texture": "tex" } } },
              { "type": "event", "id": "smashed", "kind": "treasure", "currency": "classic:gold", "amount": "7" },
              {
                "type": "area", "id": "hall", "name": "Hall", "renderer": "voxels", "clock": { "mode": "real_time" },
                "voxels": {
                  "surfaces": "set", "walls": "wall", "floors": "floor", "inside": "concrete", "resolution": 8, "wall_thickness": 1, "ceiling": 8, "breakable": true,
                  "profiles": { "#": { "shape": "solid" } }, "cells": ["..#"],
                  "prop_shapes": { "crate": [
                    { "min": [-0.4, -0.4, 0], "max": [0.4, 0.4, 0.8], "surface": "wood" },
                    { "min": [-0.25, -0.25, 0.1], "max": [0.25, 0.25, 0.7] }
                  ], "chain": [
                    { "min": [-0.125, -0.125, 0.125], "max": [0.125, 0.125, 0.25], "surface": "wood", "repeat": { "by": [0, 0, 0.25], "times": 3 } }
                  ], "lantern": [
                    { "min": [-0.125, -0.125, 0], "max": [0.125, 0.125, 0.75], "surface": "wood" },
                    { "min": [-0.125, -0.125, 0.5], "max": [0.125, 0, 0.75], "surface": "glass" }
                  ] },{{lights}}
                  "props": [{ "shape": "crate", "at": [0, 0], "on_break": "smashed" }, { "shape": "crate", "at": [1, 0] }{{moreProps}}]
                },
                "map": ["+--+--+--+", "|     |  |", "+--+--+--+"],
                "entries": { "start": { "at": [1, 0], "facing": "west" } }
              },
              { "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 4 }, "start": { "area": "hall", "entry": "start" } }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(dir, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(set.IsValid == valid, string.Join("\n", set.Diagnostics.Select(d => d.Message)));
        return set;
    }

    [Fact]
    public void TwoPropsInOneCellCannotBothTellThatTheyBreak()
    {
        using TempModules quiet = new();
        Load(quiet, """, { "shape": "crate", "at": [0, 0] }""");

        using TempModules modules = new();
        ModuleDiagnostic problem = Assert.Single(Load(modules, """, { "shape": "crate", "at": [0, 0], "on_break": "smashed" }""", valid: false).Diagnostics);
        Assert.EndsWith("voxels.props[2].on_break", problem.JsonPath, StringComparison.Ordinal);
    }

    [Fact]
    public void APropsVoxelsAreItsOwnAndSolidPartsAreConcreteInside()
    {
        using TempModules modules = new();
        Definition area = Load(modules).Rules!.OfType(DefinitionTypes.Area).Single();
        AreaVoxels voxels = AreaVoxels.Read(area, "prop-test:set", 3, 1);
        AreaMap map = AreaMap.Parse(["+--+--+--+", "|     |  |", "+--+--+--+"], [])!;
        List<string> surfaces = [""];
        VoxelField field = VoxelArchitecture.BuildField(voxels, map, map, sky: false, null, block =>
        {
            if (!surfaces.Contains(block.Sides))
            {
                surfaces.Add(block.Sides);
            }

            return (uint)surfaces.IndexOf(block.Sides);
        });

        // The cell's west, north and south walls stand beside the crate and are no part of it.
        List<(int X, int Y, int Z)> places = [.. VoxelProps.PlacesOf(voxels, voxels.Props[0]).Keys];
        Assert.NotEmpty(places);
        Assert.All(places, at => Assert.Equal("wood", surfaces[(int)field[at.X, at.Y, at.Z]]));
        Assert.DoesNotContain(places, at => at is { X: 4, Y: 3, Z: 4 });
        Assert.True(voxels.Props[0].TellsBreak);
        Assert.False(voxels.Props[1].TellsBreak);

        Assert.Equal("wall", surfaces[(int)field[15, 4, 4]]);
        Assert.Equal("concrete", surfaces[(int)field[19, 4, 4]]);
    }

    [Fact]
    public void APropHangsFromTheCeilingAndABoxStandsAsOftenAsItIsRepeated()
    {
        // Links of one voxel with one between them: from the floor at 1, 3 and 5, and as far under the ceiling at 8.
        using TempModules modules = new();
        Definition area = Load(modules, """, { "shape": "chain", "at": [1, 0] }, { "shape": "chain", "at": [1, 0], "anchor": "ceiling" }""").Rules!.OfType(DefinitionTypes.Area).Single();
        AreaVoxels voxels = AreaVoxels.Read(area, "prop-test:set", 3, 1);
        int[] Heights(int prop) => [.. VoxelProps.PlacesOf(voxels, voxels.Props[prop]).Keys.Select(at => at.Y).Distinct().Order()];
        Assert.Equal([1, 3, 5], Heights(2));
        Assert.Equal([2, 4, 6], Heights(3));
    }

    [Theory]
    [InlineData("""{ "shape": "barrel", "at": [1, 0] }""", ".shape", "'barrel' is not one of this area's prop_shapes, which are chain, crate, lantern.")]
    [InlineData("""{ "shape": "crate", "at": [3, 0] }""", ".at", "[3, 0] is outside the map, which is 3 by 1.")]
    public void AMistakenPropNamesItsPlace(string prop, string path, string says)
    {
        using TempModules modules = new();
        ModuleDiagnostic problem = Assert.Single(Load(modules, $", {prop}", valid: false).Diagnostics);
        Assert.EndsWith($"voxels.props[2]{path}", problem.JsonPath, StringComparison.Ordinal);
        Assert.Equal(says, problem.Message);
    }

    [Fact]
    public void ABrokenPropRunsItsEventOnceAlsoAfterALoad()
    {
        using TempModules modules = new();
        ModuleSet set = Load(modules);
        RuleSet rules = set.Rules!;
        Definition area = rules.OfType(DefinitionTypes.Area).Single();
        string heroPath = Path.Combine(modules.Root, "hero.json");
        Assert.Equal(TalesCli.Ok, TalesCli.Run(
            ["character", "new", "--module", "modules/classic", "--class", "fighter", "--race", "human", "--name", "Ada", "--attributes", "str=16,dex=13,con=15,int=10,wis=9,cha=11", "--seed", "2", "--out", heroPath],
            new StringWriter(),
            Rules.RepositoryRoot));
        Character hero = CharacterFile.Read(heroPath, set, [])!;
        CampaignState state = CampaignRunner.NewState(rules, rules.OfType(DefinitionTypes.Campaign).Single(), [hero], seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        state.Features.PropsToBreak.Add((area, "props", 0));
        Assert.Single(runner.Advance(200, DeterministicRandom.Shared).OfType<TreasureFact>());
        Assert.Empty(state.Features.PropsToBreak);

        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(state, set)), "save.json", set, problems);
        Assert.True(loaded is not null && problems.Count == 0, string.Join("\n", problems.Select(problem => problem.Message)));
        Assert.Equal(state.Features.BrokenProps, loaded.Features.BrokenProps);
        loaded.Features.PropsToBreak.Add((area, "props", 0));
        Assert.Empty(new CampaignRunner(rules, loaded).Advance(200, DeterministicRandom.Shared).OfType<TreasureFact>());
        Assert.Empty(loaded.Features.PropsToBreak);
    }

    private const string Lanterns = """, { "shape": "lantern", "at": [1, 0], "turn": 1 }, { "shape": "lantern", "at": [0, 0], "anchor": "ceiling" }""";

    private static string Lit(string spent) =>
        $$""" "prop_lights": { "lantern": { "at": [0, -0.25, 0.625], "range": 2, "kind": "spot", "aim": [0, -1, 0]{{spent}} } },""";

    [Theory]
    // Of 24 voxels, 4 are glass, in its upper third.
    [InlineData(12, 0, true, false)]
    [InlineData(12, 0, true, true)]
    [InlineData(13, 0, false, false)]
    [InlineData(13, 0, false, true)]
    [InlineData(0, 2, true, false)]
    [InlineData(0, 2, true, true)]
    [InlineData(0, 3, false, false)]
    [InlineData(0, 3, false, true)]
    public void APropsLampGoesOutWithMostOfItOrOfItsGlassAndASaveKeepsIt(int wood, int glass, bool shines, bool blast)
    {
        using TempModules modules = new();
        ModuleSet set = Load(modules, Lanterns, lights: Lit(""", "spent": { "glass": "soot" }"""));
        RuleSet rules = set.Rules!;
        Definition area = rules.OfType(DefinitionTypes.Area).Single();
        CampaignState state = CampaignRunner.NewState(rules, rules.OfType(DefinitionTypes.Campaign).Single(), [Hero(modules, set)], seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // The turned one shines east of its middle, 5 of 8 voxels up; the hanging one north of its own, as far under the ceiling.
        List<AreaLight> lights = [.. PlaceMeshDomain.ActiveLights(runner, area)];
        Assert.Equal(["lantern:1,0", "lantern:0,0"], lights.Select(light => light.Id));
        Assert.Equal((new Vector3(1.75f, 0.625f, 0.5f), Vector3.UnitX), (lights[0].Position, lights[0].Aim));
        Assert.Equal((new Vector3(0.5f, 0.375f, 0.25f), -Vector3.UnitZ), (lights[1].Position, lights[1].Aim));

        AreaVoxels voxels = AreaVoxels.Read(area, "prop-test:set", 3, 1);
        Dictionary<(int X, int Y, int Z), string> places = VoxelProps.PlacesOf(voxels, voxels.Props[2]);
        (int X, int Y, int Z)[] Of(string surface) => [.. places.Where(place => place.Value == surface).Select(place => place.Key)];
        Assert.Equal((20, 4), (Of("wood").Length, Of("glass").Length));

        (int X, int Y, int Z)[] cut = [.. Of("wood").Take(wood), .. Of("glass").Take(glass)];
        // What a blast takes is written down as fallen, and nothing else is written of an area that was whole.
        Dictionary<string, Dictionary<(int X, int Y, int Z), string?>> gone = blast ? state.Features.VoxelFalls : state.Features.VoxelEdits;
        gone[area.QualifiedId] = cut.ToDictionary(at => at, _ => (string?)null);
        VoxelKitDomain.PutOut(runner, area);
        runner.VoxelsChanged();
        Check(runner);

        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(state, set)), "save.json", set, problems);
        Assert.True(loaded is not null && problems.Count == 0, string.Join("\n", problems.Select(problem => problem.Message)));
        Check(new CampaignRunner(rules, loaded));

        void Check(CampaignRunner played)
        {
            Assert.Equal(shines ? ["lantern:1,0", "lantern:0,0"] : ["lantern:0,0"], PlaceMeshDomain.ActiveLights(played, area).Select(light => light.Id));
            Dictionary<(int X, int Y, int Z), string?> edits = played.State.Features.VoxelEdits.GetValueOrDefault(area.QualifiedId) ?? [];
            Assert.Equal(blast ? [] : cut.Order(), edits.Where(edit => edit.Value is null).Select(edit => edit.Key).Order());
            Assert.Equal(shines ? [] : Of("glass").Except(cut).Order(), edits.Where(edit => edit.Value == "soot").Select(edit => edit.Key).Order());
        }
    }

    [Theory]
    [InlineData(""" "prop_lights": { "barrel": { "at": [0, 0, 1] } },""", "prop_lights.barrel", "'barrel' is not one of this area's prop_shapes, which are chain, crate, lantern.")]
    [InlineData(""" "prop_lights": { "lantern": { "at": [0, 0, 1], "spent": { "steel": "soot" } } },""", "prop_lights.lantern.spent.steel", "Nothing of the shape is made of 'steel'. It has glass, wood.")]
    [InlineData(""" "prop_lights": { "lantern": { "at": [0, 0, 1], "range": 0 } },""", "prop_lights.lantern.range", "light range must be above 0.")]
    public void AMistakenPropLightNamesItsPlace(string lights, string path, string says)
    {
        using TempModules modules = new();
        ModuleDiagnostic problem = Assert.Single(Load(modules, valid: false, lights: lights).Diagnostics);
        Assert.EndsWith($"voxels.{path}", problem.JsonPath, StringComparison.Ordinal);
        Assert.Equal(says, problem.Message);
    }

    private static Character Hero(TempModules modules, ModuleSet set)
    {
        string path = Path.Combine(modules.Root, "hero.json");
        Assert.Equal(TalesCli.Ok, TalesCli.Run(
            ["character", "new", "--module", "modules/classic", "--class", "fighter", "--race", "human", "--name", "Ada", "--attributes", "str=16,dex=13,con=15,int=10,wis=9,cha=11", "--seed", "2", "--out", path],
            new StringWriter(),
            Rules.RepositoryRoot));
        return CharacterFile.Read(path, set, [])!;
    }

    [Fact]
    public void BrokenDiscoveredSecretDoor_SurvivesSaveAndReload()
    {
        using TempModules modules = new();
        string dir = modules.Module("sec-test", "campaign", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("placeholder-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "wall.png"), TestFiles.SolidPng(4, 4, 90, 90, 95));
        modules.Write("sec-test/all.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "wall.png" },
              { "type": "surface_set", "id": "set", "surfaces": { "wall": { "texture": "tex" }, "floor": { "texture": "tex" } } },
              {
                "type": "area", "id": "crypt", "name": "Crypt", "renderer": "voxels", "clock": { "mode": "real_time" },
                "voxels": { "surfaces": "set", "walls": "wall", "floors": "floor", "resolution": 8, "wall_thickness": 1, "ceiling": 8, "breakable": true },
                "map": [
                  "+--+--+--+",
                  "|  S     |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              { "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 4 }, "start": { "area": "crypt", "entry": "start" } }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(dir, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.Message)));
        RuleSet rules = set.Rules!;
        Definition area = rules.OfType(DefinitionTypes.Area).Single();
        string heroPath = Path.Combine(modules.Root, "hero.json");
        Assert.Equal(TalesCli.Ok, TalesCli.Run(
            ["character", "new", "--module", "modules/classic", "--class", "fighter", "--race", "human", "--name", "Ada", "--attributes", "str=16,dex=13,con=15,int=10,wis=9,cha=11", "--seed", "2", "--out", heroPath],
            new StringWriter(),
            Rules.RepositoryRoot));
        Character hero = CharacterFile.Read(heroPath, set, [])!;
        CampaignState state = CampaignRunner.NewState(rules, rules.OfType(DefinitionTypes.Campaign).Single(), [hero], seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Discover the secret door, then shoot it apart (Break records both OpenedDoors and BrokenDoors).
        AreaEdge secretEdge = new AreaEdge(0, 0, Facing.East).Canonical;
        string secretKey = state.EdgeKey(area, secretEdge);
        state.FoundSecrets.Add(secretKey);
        Assert.True(runner.Doors.Break(area, secretEdge));
        Assert.Contains(secretKey, state.OpenedDoors);
        Assert.Contains(secretKey, state.Features.BrokenDoors);

        // R12320-2: Save and reload must keep both OpenedDoors and BrokenDoors for the discovered secret door!
        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(state, set)), "secret_broken.json", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(loaded);
        Assert.Contains(secretKey, loaded!.FoundSecrets);
        Assert.Contains(secretKey, loaded.OpenedDoors);
        Assert.Contains(secretKey, loaded.Features.BrokenDoors);
    }

    [Fact]
    public void PressurePlateRelease_DoesNotCloseOrRestoreCollisionOnBrokenDoor()
    {
        using TempModules modules = new();
        string dir = modules.Module("plate-test", "campaign", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("placeholder-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "wall.png"), TestFiles.SolidPng(4, 4, 90, 90, 95));
        modules.Write("plate-test/all.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "wall.png" },
              { "type": "surface_set", "id": "set", "surfaces": { "wall": { "texture": "tex" }, "floor": { "texture": "tex" } } },
              {
                "type": "area", "id": "hall", "name": "Hall", "renderer": "voxels",
                "voxels": { "surfaces": "set", "walls": "wall", "floors": "floor", "resolution": 8, "wall_thickness": 1, "ceiling": 8, "breakable": true },
                "continuous": { "bounds": { "min": [0, 0, 0], "max": [3, 1, 2] }, "eye_height": 0.5, "step_stride": 1.0 },
                "map": [
                  "+--+--+--+",
                  "|     D  |",
                  "+--+--+--+"
                ],
                "doors": [{ "id": "gate", "at": [1, 0], "facing": "east", "locked": false }],
                "triggers": [{ "id": "plate", "at": [1, 0], "weight_triggered": true, "open": "gate" }],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              { "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 4 }, "start": { "area": "hall", "entry": "start" } }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(dir, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.Message)));
        RuleSet rules = set.Rules!;
        Definition area = rules.OfType(DefinitionTypes.Area).Single();
        string heroPath = Path.Combine(modules.Root, "hero.json");
        Assert.Equal(TalesCli.Ok, TalesCli.Run(
            ["character", "new", "--module", "modules/classic", "--class", "fighter", "--race", "human", "--name", "Ada", "--attributes", "str=16,dex=13,con=15,int=10,wis=9,cha=11", "--seed", "2", "--out", heroPath],
            new StringWriter(),
            Rules.RepositoryRoot));
        Character hero = CharacterFile.Read(heroPath, set, [])!;
        CampaignState state = CampaignRunner.NewState(rules, rules.OfType(DefinitionTypes.Campaign).Single(), [hero], seed: 1);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = new(rules, state) { SpatialBackend = new EngineSpatialBackend(engine.Spatial) };
            runner.Begin(DeterministicRandom.Shared);

            AreaEdge gateEdge = new AreaEdge(1, 0, Facing.East).Canonical;
            string gateKey = state.EdgeKey(area, gateEdge);
            Assert.True(runner.Doors.Break(area, gateEdge));
            Assert.Contains(gateKey, state.OpenedDoors);
            Assert.Contains(gateKey, state.Features.BrokenDoors);

            // R12320-3: Stepping onto the plate and stepping off releases the weighted trigger (CloseDoorById), which must keep the broken door open!
            runner.Execute("east", DeterministicRandom.Shared);
            Assert.Equal((1, 0), (state.X, state.Y));
            runner.Execute("west", DeterministicRandom.Shared);
            Assert.Equal((0, 0), (state.X, state.Y));
            Assert.Contains(gateKey, state.OpenedDoors);
            Assert.Contains(gateKey, state.Features.BrokenDoors);

            // BuildMapDoorResidencyUpdate must NOT re-insert a solid door slab collider for a broken door.
            ContinuousAreaConfig cfg = ContinuousAreaConfig.Read(area);
            HashSet<string> previouslyOpened = new(StringComparer.Ordinal) { gateKey };
            SpatialCollisionResidency? residency = cfg.BuildMapDoorResidencyUpdate(area, rules, runner, previouslyOpened, out HashSet<string> nextOpened);
            Assert.Null(residency);
            Assert.Contains(gateKey, nextOpened);

            // And walking east twice crosses the broken door edge into cell (2, 0) without collision.
            runner.Execute("east", DeterministicRandom.Shared);
            runner.Execute("east", DeterministicRandom.Shared);
            Assert.Equal((2, 0), (state.X, state.Y));
        });
    }

    [Fact]
    public void CrossAreaCarve_AndProtectedCeilingOuterVoxels_StayConsistentBeforeAndAfterReload()
    {
        using TempModules scratch = new();
        string campDir = scratch.Module("brk-test", "campaign", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("placeholder-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(campDir, "wall.png"), TestFiles.SolidPng(4, 4, 90, 90, 95));
        scratch.Write("brk-test/module.json", """
            {
              "format": 1, "id": "brk-test", "kind": "campaign", "version": "0.1.0", "title": "Break Test",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "placeholder-art", "version": "^0.1.0" }],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/carve.ts"] }
            }
            """);
        scratch.Write("brk-test/all.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "wall.png" },
              { "type": "surface_set", "id": "set", "surfaces": { "wall": { "texture": "tex" }, "floor": { "texture": "tex" }, "scorch": { "texture": "tex" } } },
              { "type": "character", "id": "hero", "name": "Hero", "race": "classic:human", "stats": { "str": 14, "dex": 12, "con": 12, "int": 10, "wis": 10, "cha": 10 }, "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } }, "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] } },
              {
                "type": "area", "id": "area_a", "name": "Area A", "renderer": "voxels", "clock": { "mode": "real_time" },
                "voxels": { "surfaces": "set", "walls": "wall", "floors": "floor", "resolution": 8, "wall_thickness": 1, "ceiling": 8, "breakable": true },
                "continuous": { "bounds": { "min": [0, 0, 0], "max": [4, 3, 2] }, "eye_height": 0.5 },
                "map": [
                  "+--+--+--+--+",
                  "|           |",
                  "+  +  +  +  +",
                  "|     D     |",
                  "+  +  +  +  +",
                  "|           |",
                  "+--+--+--+--+"
                ],
                "entries": { "start": { "at": [1, 1], "facing": "east" } }
              },
              {
                "type": "area", "id": "area_b", "name": "Area B", "renderer": "voxels", "clock": { "mode": "real_time" },
                "voxels": { "surfaces": "set", "walls": "wall", "floors": "floor", "resolution": 8, "wall_thickness": 1, "ceiling": 8, "breakable": true },
                "continuous": { "bounds": { "min": [0, 0, 0], "max": [4, 3, 2] }, "eye_height": 0.5 },
                "map": [
                  "+--+--+--+--+",
                  "|           |",
                  "+  +  +  +  +",
                  "|     D     |",
                  "+  +  +  +  +",
                  "|           |",
                  "+--+--+--+--+"
                ],
                "entries": { "start": { "at": [1, 1], "facing": "east" } }
              },
              { "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 1 }, "starting_party": ["hero"], "start": { "area": "area_a", "entry": "start" } }
            ]
            """);
        scratch.Write("brk-test/scripts/carve.ts", """
            command("carve-other-door", () => {
              op({ op: "carve_voxels", area: "brk-test:area_b", pos: { x: 2.0, y: 1.5, z: 0.45 }, radius_voxels: 2.5 });
            });
            command("shoot-ceiling-and-outer", () => {
              op({ op: "carve_voxels", pos: { x: 1.5, y: 1.5, z: 1.0 }, radius_voxels: 2.0 });
              op({ op: "carve_voxels", pos: { x: 0.5, y: 1.5, z: 0.5 }, radius_voxels: 2.0 });
            });
            command("goto-b", () => {
              op({ op: "apply", do: { op: "teleport_party", area: "brk-test:area_b", at: [1, 1], facing: "east" } });
            });
            """);

        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        (int valCode, string valOut) = CampaignTests.Run(scratch, "module", "validate", campDir, "--modules", repoModules);
        Assert.True(valCode == 0, valOut);

        List<string> containers = new[]
        {
            Path.Combine(repoModules, "classic"),
            Path.Combine(repoModules, "placeholder-art"),
            campDir,
        }.Select(path => EngineContentTests.Pack(path, scratch)).ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("brk-test", "42").Succeeded);

            CampaignRunner runner = session.Runner!;
            CampaignState state = runner.State;
            Definition areaA = runner.Rules.Find(DefinitionTypes.Area, "brk-test:area_a", out _)!;
            Definition areaB = runner.Rules.Find(DefinitionTypes.Area, "brk-test:area_b", out _)!;
            string doorKeyA = state.EdgeKey(areaA, new AreaEdge(1, 1, Facing.East).Canonical);
            string doorKeyB = state.EdgeKey(areaB, new AreaEdge(1, 1, Facing.East).Canonical);

            SceneIds ids = new();
            SceneArt art = new(engine, library);
            using VoxelAreaRenderer renderer = new(new SceneServices(engine, ids, art));
            AreaScene SceneFor(CampaignRunner r, Definition a) =>
                GameAreaScene.Create(r.Rules, session.Set!, r, a, AreaViewMode.FirstPerson, dark: false, r.Lighting.EvaluateLighting(a));
            SceneFacts emptyFacts = new([], []);

            // Initial build of area_a: ceiling voxel at (12, 8, 12) and outer-cell wall voxel at (0, 4, 12) are solid.
            renderer.Show(SceneFor(runner, areaA), emptyFacts);
            uint ceilBefore = renderer.MaterialAt(12, 8, 12);
            uint outerBefore = renderer.MaterialAt(0, 4, 12);
            Assert.NotEqual(0u, ceilBefore);
            Assert.NotEqual(0u, outerBefore);

            // R12320-1: Carve targeting area_b while in area_a must NOT break area_a's door and must keep area_b's carve queued!
            runner.Execute("carve-other-door", DeterministicRandom.Shared);
            renderer.Show(SceneFor(runner, areaA), emptyFacts);
            Assert.DoesNotContain(doorKeyA, state.Features.BrokenDoors);
            Assert.DoesNotContain(doorKeyA, state.OpenedDoors);
            Assert.Contains(state.Features.VoxelCarves, c => c.Area == areaB.QualifiedId);

            // R12320-4: Shooting directly into ceiling and outer cell leaves both intact AND writes no null edits on protected voxels!
            runner.Execute("shoot-ceiling-and-outer", DeterministicRandom.Shared);
            renderer.Show(SceneFor(runner, areaA), emptyFacts);
            Assert.Equal(ceilBefore, renderer.MaterialAt(12, 8, 12));
            Assert.Equal(outerBefore, renderer.MaterialAt(0, 4, 12));
            if (state.Features.VoxelEdits.TryGetValue(areaA.QualifiedId, out Dictionary<(int X, int Y, int Z), string?>? editsA))
            {
                AreaVoxels voxelsA = AreaVoxels.Read(areaA, "brk-test:set", 4, 3);
                Assert.DoesNotContain(editsA, kv => kv.Value is null && voxelsA.IsBreakableProtected(kv.Key.X, kv.Key.Y, kv.Key.Z));
            }

            // Also test reloading a save containing a stale null edit on a protected ceiling voxel -> Build still protects it!
            if (!state.Features.VoxelEdits.TryGetValue(areaA.QualifiedId, out Dictionary<(int X, int Y, int Z), string?>? savedA))
            {
                savedA = [];
                state.Features.VoxelEdits[areaA.QualifiedId] = savedA;
            }
            savedA[(12, 8, 12)] = null;
            byte[] savedBytes = Encoding.UTF8.GetBytes(SaveFile.ToJson(state, session.Set!));
            List<ModuleDiagnostic> problems = [];
            CampaignState? reloadedState = SaveFile.Read(savedBytes, "brk.json", session.Set!, problems);
            Assert.Empty(problems);
            Assert.NotNull(reloadedState);
            CampaignRunner reloadedRunner = new(runner.Rules, reloadedState!)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
                HostFillsVoxels = true,
            };
            using VoxelAreaRenderer reloadedRenderer = new(new SceneServices(engine, new SceneIds(), art));
            reloadedRenderer.Show(SceneFor(reloadedRunner, areaA), emptyFacts);
            Assert.Equal(ceilBefore, reloadedRenderer.MaterialAt(12, 8, 12));
            Assert.Equal(outerBefore, reloadedRenderer.MaterialAt(0, 4, 12));
            Assert.DoesNotContain(doorKeyA, reloadedState!.Features.BrokenDoors);
            Assert.DoesNotContain(doorKeyA, reloadedState.OpenedDoors);
            Assert.Contains(reloadedState.Features.VoxelCarves, c => c.Area == areaB.QualifiedId);

            // R12320-1 & R12320-5: Entering area_b on the RESTORED run consumes area_b's persisted carve, breaks area_b's door once, and leaves area_a untouched!
            reloadedRunner.Execute("goto-b", DeterministicRandom.Shared);
            reloadedRenderer.Show(SceneFor(reloadedRunner, areaB), emptyFacts);
            Assert.Contains(doorKeyB, reloadedState.Features.BrokenDoors);
            Assert.Contains(doorKeyB, reloadedState.OpenedDoors);
            Assert.DoesNotContain(doorKeyA, reloadedState.Features.BrokenDoors);
            Assert.DoesNotContain(doorKeyA, reloadedState.OpenedDoors);
            Assert.DoesNotContain(reloadedState.Features.VoxelCarves, c => c.Area == areaB.QualifiedId);

            // Re-saving after entering area_b must persist zero pending carves for area_b and keep B broken / A untouched.
            List<ModuleDiagnostic> secondProblems = [];
            CampaignState? afterBState = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(reloadedState, session.Set!)), "brk2.json", session.Set!, secondProblems);
            Assert.Empty(secondProblems);
            Assert.NotNull(afterBState);
            Assert.Empty(afterBState!.Features.VoxelCarves);
            Assert.Contains(doorKeyB, afterBState.Features.BrokenDoors);
            Assert.Contains(doorKeyB, afterBState.OpenedDoors);
            Assert.DoesNotContain(doorKeyA, afterBState.Features.BrokenDoors);
        });
    }
}
