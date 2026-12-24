using System.Text;
using Rusty.Engine;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Scene;

namespace RustyTales.Tests;

/// <summary>Voxel props that tell when they break, and what solid parts are made of inside (#12320).</summary>
public sealed class VoxelPropTests
{
    private static ModuleSet Load(TempModules modules, string moreProps = "", bool valid = true)
    {
        string dir = modules.Module("prop-test", "campaign", requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("placeholder-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "wall.png"), TestFiles.SolidPng(4, 4, 90, 90, 95));
        modules.Write("prop-test/all.json", $$"""
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "wall.png" },
              { "type": "surface_set", "id": "set", "surfaces": { "wall": { "texture": "tex" }, "floor": { "texture": "tex" }, "wood": { "texture": "tex" }, "concrete": { "texture": "tex" } } },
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
                  ] },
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
        List<(int X, int Y, int Z)> places = VoxelArchitecture.PlacesOf(voxels, voxels.Props[0]);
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
        int[] Heights(int prop) => [.. VoxelArchitecture.PlacesOf(voxels, voxels.Props[prop]).Select(at => at.Y).Distinct().Order()];
        Assert.Equal([1, 3, 5], Heights(2));
        Assert.Equal([2, 4, 6], Heights(3));
    }

    [Theory]
    [InlineData("""{ "shape": "barrel", "at": [1, 0] }""", ".shape", "'barrel' is not one of this area's prop_shapes, which are chain, crate.")]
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
}
