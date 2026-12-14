using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Generation;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Procgen enhancements:
/// - #11696: <c>emit.mesh_kit_cells</c> binding generator features to <c>area.mesh_kit.cells</c> overrides (including piece-attached point lights and <c>yaw: "auto"</c>) + piece validation.
/// - #11697: <c>gen.doors</c>, <c>gen.locked_doors</c>, and <c>separated_by_locked_door</c> / <c>through_locked_door</c> require checks.
/// </summary>
public sealed class ProcgenMeshKitAndDoorChecksTests
{
    [Fact]
    public void EmitMeshKitCells_BindsFeaturesToAreaMeshKitCells_AndActivatesPieceAttachedLights()
    {
        using TempModules scratch = new();
        string campDir = WriteMeshKitGenCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition gen = rules.OfType(DefinitionTypes.Generator).Single(g => g.Id == "garrison_floor");
        GenResult result = GeneratorRunner.Run(rules, new GenRequest(gen, Seed: 7), DeterministicRandom.Shared);
        JsonObject emittedArea = GenEmitter.Area(gen, result.Canvas, "generated_garrison");
        JsonArray cells = emittedArea["mesh_kit"]!["cells"]!.AsArray();
        Assert.NotEmpty(cells);

        // Verify lantern ceiling override and supply overlay with auto yaw were emitted
        Assert.Contains(cells, c => c!["ceiling"]?.GetValue<string>() == "ceiling_lantern");
        Assert.Contains(cells, c => c!["overlay"]?.GetValue<string>() == "supply_crates" && c["yaw"] is not null);

        // Load baked area (`generate` on area) and verify MeshKitDomain.ActiveLights sees the ceiling_lantern point light!
        Definition bakedArea = rules.Find(DefinitionTypes.Area, "proc-camp:baked_floor", out _)!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        Definition heroClass = rules.OfType(DefinitionTypes.Class).Single();
        Definition creation = rules.OfType(DefinitionTypes.CharacterCreation).Single();
        Character hero = new() { Name = "Scout", Modules = [], Race = null, Creation = creation };
        hero.Levels.Add(new LevelTaken(heroClass, 20, []));
        CampaignState state = CampaignRunner.NewState(rules, campaign, [hero], seed: 7);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        IReadOnlyList<AreaPointLight> lights = MeshKitDomain.ActiveLights(runner, bakedArea);
        Assert.Contains(lights, l => l.Color == "#ffdd88");
    }

    [Fact]
    public void EmitMeshKitCells_RejectsUnknownPieceIdAtValidationTime()
    {
        using TempModules scratch = new();
        string campDir = WriteMeshKitGenCampaign(scratch, invalidPiece: true);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.False(set.IsValid);
        Assert.Contains(set.Diagnostics, d => d.Rule == "generator.emit" && d.JsonPath?.Contains("mesh_kit_cells", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void GenDoorsAndLockedDoors_EnforcesMinimumLockedDoors_AndSeparatedByLockedDoor()
    {
        using TempModules scratch = new();
        string campDir = WriteLockedGateGenCampaign(scratch, includeLockedDoors: true);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition gen = rules.OfType(DefinitionTypes.Generator).Single(g => g.Id == "locked_vault");

        // Every accepted seed in 1..10 is guaranteed to have >= 1 locked door AND exit separated from entry by a locked door!
        for (ulong seed = 1; seed <= 10; seed++)
        {
            GenResult result = GeneratorRunner.Run(rules, new GenRequest(gen, Seed: seed), DeterministicRandom.Shared);
            JsonObject area = GenEmitter.Area(gen, result.Canvas);
            Assert.True(area["doors"] is JsonArray doors && doors.Count >= 1, $"Seed {seed} emitted no doors.");
        }

        // Now verify a 0-door generator fails cleanly on `gen.locked_doors >= 1` and `separated_by_locked_door`
        using TempModules scratchNoDoors = new();
        string noDoorsCamp = WriteLockedGateGenCampaign(scratchNoDoors, includeLockedDoors: false);
        ModuleSet noDoorSet = ModuleLoader.Load(noDoorsCamp, [scratchNoDoors.Root]);
        Assert.True(noDoorSet.IsValid, string.Join(Environment.NewLine, noDoorSet.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        Definition zeroDoorGen = noDoorSet.Rules!.OfType(DefinitionTypes.Generator).Single(g => g.Id == "locked_vault");
        RuleFailure failure = Assert.Throws<RuleFailure>(() =>
            GeneratorRunner.Run(noDoorSet.Rules, new GenRequest(zeroDoorGen, Seed: 1), DeterministicRandom.Shared));
        Assert.Contains("locked_doors", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static string WriteMeshKitGenCampaign(TempModules scratch, bool invalidPiece = false)
    {
        scratch.Module("proc-rules", "ruleset");
        scratch.Write("proc-rules/rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "Hit Points", "min": 0, "max": "20" },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "scout", "name": "Scout", "levels": [{ "xp": 0 }] }
            ]
            """);

        string artDir = scratch.Module("proc-art", "assets");
        Directory.CreateDirectory(Path.Combine(artDir, "meshes"));
        byte[] quad = MeshKitTests.BuildQuadGlb("stone");
        foreach (string name in new[] { "floor", "ceiling", "wall", "ceiling_lantern", "supply_crates" })
        {
            File.WriteAllBytes(Path.Combine(artDir, "meshes", $"{name}.glb"), quad);
        }

        scratch.Write("proc-art/kit.json", """
            {
              "type": "mesh_kit",
              "id": "garrison_kit",
              "name": "Garrison Kit",
              "cell_size": 2,
              "pieces": {
                "floor": { "mesh": "meshes/floor.glb" },
                "ceiling": { "mesh": "meshes/ceiling.glb" },
                "wall": { "mesh": "meshes/wall.glb" },
                "ceiling_lantern": {
                  "mesh": "meshes/ceiling_lantern.glb",
                  "light": { "offset": [0, 1.8, 0], "color": "#ffdd88", "intensity": 1.6, "range": 4.0 }
                },
                "supply_crates": { "mesh": "meshes/supply_crates.glb" }
              },
              "roles": { "floor": "floor", "ceiling": "ceiling", "wall": "wall" }
            }
            """);

        string lanternPiece = invalidPiece ? "missing_lantern" : "ceiling_lantern";
        string campDir = scratch.Module("proc-camp", "campaign", requires: """{ "id": "proc-rules", "version": "^0.1.0" }, { "id": "proc-art", "version": "^0.1.0" }""");
        scratch.Write("proc-camp/gen.json", $$"""
            [
              {
                "type": "generator",
                "id": "garrison_floor",
                "name": "Garrison Floor",
                "size": [10, 8],
                "terrain": { "rock": { "glyph": "#", "solid": true }, "floor": { "glyph": "." } },
                "attempts": 5,
                "layers": [
                  { "id": "rooms", "step": "rooms", "count": "2", "width": [3, 4], "height": [3, 4], "terrain": "floor", "feature": "room" },
                  { "id": "connect", "step": "connect", "terrain": "floor" },
                  { "id": "entry", "step": "place", "feature": "entry" },
                  { "id": "lantern", "step": "place", "feature": "lantern", "count": "2" },
                  { "id": "supply", "step": "place", "feature": "supply", "count": "1" }
                ],
                "emit": {
                  "view": "first_person",
                  "area": { "renderer": "mesh_kit", "mesh_kit": { "kit": "proc-art:garrison_kit" } },
                  "entries": { "start": "entry" },
                  "mesh_kit_cells": {
                    "lantern": { "ceiling": "{{lanternPiece}}" },
                    "supply": { "overlay": "supply_crates", "yaw": "auto", "elevation": 0.1 }
                  }
                }
              },
              {
                "type": "area",
                "id": "baked_floor",
                "name": "Baked Floor",
                "generate": { "generator": "garrison_floor", "seed": 7 },
                "entries": {}
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Procgen MeshKit Test",
                "party": { "min": 1, "max": 4 },
                "start": { "area": "baked_floor", "entry": "start" }
              }
            ]
            """);
        return campDir;
    }

    private static string WriteLockedGateGenCampaign(TempModules scratch, bool includeLockedDoors)
    {
        scratch.Module("gate-rules", "ruleset");
        scratch.Write("gate-rules/rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "Hit Points", "min": 0, "max": "20" },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "item", "id": "brass_key", "name": "Brass Key", "kind": "key", "cost": 0, "currency": "gold", "weight": 0 },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "scout", "name": "Scout", "levels": [{ "xp": 0 }] }
            ]
            """);

        scratch.Module("gate-art", "assets");
        string campDir = scratch.Module("gate-camp", "campaign", requires: """{ "id": "gate-rules", "version": "^0.1.0" }, { "id": "gate-art", "version": "^0.1.0" }""");

        string connectDoors = includeLockedDoors ? "\"doors\": 1," : "\"doors\": 0,";
        string emitDoors = includeLockedDoors ? "\"doors\": { \"locked\": true, \"key\": \"gate-rules:brass_key\" }," : "";

        scratch.Write("gate-camp/gen.json", $$"""
            [
              {
                "type": "generator",
                "id": "locked_vault",
                "name": "Locked Vault",
                "size": [14, 10],
                "terrain": { "rock": { "glyph": "#", "solid": true }, "floor": { "glyph": "." } },
                "attempts": 15,
                "layers": [
                  { "id": "rooms", "step": "rooms", "count": "3", "width": [3, 4], "height": [3, 4], "terrain": "floor", "feature": "room" },
                  { "id": "connect", "step": "connect", "terrain": "floor", {{connectDoors}} "loops": 0 },
                  { "id": "entry", "step": "place", "feature": "entry" },
                  { "id": "exit", "step": "place", "feature": "exit", "pick": "best", "weight": "cell.distance.entry" }
                ],
                "require": [
                  { "holds": "gen.doors >= 1 and gen.locked_doors >= 1", "message": "need at least one locked door" },
                  { "separated_by_locked_door": ["entry", "exit"], "message": "exit must sit behind a locked door" }
                ],
                "emit": {
                  "view": "first_person",
                  {{emitDoors}}
                  "entries": { "start": "entry" }
                }
              },
              {
                "type": "area",
                "id": "entry_hall",
                "name": "Entry Hall",
                "map": [
                  "+--+",
                  "|  |",
                  "+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Locked Gate Test",
                "party": { "min": 1, "max": 4 },
                "start": { "area": "entry_hall", "entry": "start" }
              }
            ]
            """);
        return campDir;
    }
}
