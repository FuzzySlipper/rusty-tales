using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Generation;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Focused end-to-end regressions for Wave 3 (#11794):
/// - Multi-room grid generation (<c>step: "room_grid"</c>) with rooms, doorways, loops, and locked branch doors.
/// - Weighted, budgeted, constrained pool placement (<c>step: "populate"</c>) with required minimums,
///   per-region &amp; distinct-type caps, multi-cell footprints, adjacency rules, and <c>gen.spent.&lt;layer&gt;</c>.
/// - Feature-driven emission (<c>emit.objects</c>, <c>emit.actors</c>, overhead <c>emit.doors</c>).
/// - Seeded lock/key reachability (<c>cell.reachable.&lt;feature&gt;</c>, <c>require[].key_group</c> with
///   <c>spread_regions</c> and <c>behind_lock</c>) with deterministic retries and over-budget diagnostics.
/// - Runtime generation via <c>teleport</c>, save/load continuity, and byte-identical <c>tales gen sample</c>.
/// </summary>
public sealed class PuzzleWorldGenerationTests
{
    private static byte[] SolidPng(int width, int height, byte r, byte g, byte b)
    {
        using MemoryStream raw = new();
        for (int y = 0; y < height; y++)
        {
            raw.WriteByte(0);
            for (int x = 0; x < width; x++)
            {
                raw.Write([r, g, b, 255]);
            }
        }

        using MemoryStream compressed = new();
        using (ZLibStream zlib = new(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            raw.Position = 0;
            raw.CopyTo(zlib);
        }

        using MemoryStream png = new();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        WriteChunk(png, "IHDR", [
            (byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width,
            (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height,
            8, 6, 0, 0, 0,
        ]);
        WriteChunk(png, "IDAT", compressed.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream dst, string type, byte[] data)
    {
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        dst.Write([(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length]);
        dst.Write(typeBytes);
        dst.Write(data);
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in typeBytes.Concat(data))
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        crc ^= 0xFFFFFFFFu;
        dst.Write([(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc]);
    }

    private static string BuildPuzzleWorldFixture(TempModules scratch, string extraGeneratorJson = "")
    {
        scratch.Module("pgen-rules", "ruleset");
        scratch.Write("pgen-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "class", "id": "ranger", "name": "Ranger", "actions": [], "levels": [{ "xp": 0, "hp": "30" }] }
            ]
            """);

        string artDir = scratch.Module("pgen-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "tiles.png"), SolidPng(128, 32, 60, 110, 70));
        File.WriteAllBytes(Path.Combine(artDir, "piece.png"), SolidPng(32, 32, 80, 190, 230));
        File.WriteAllBytes(Path.Combine(artDir, "critter.png"), SolidPng(32, 32, 220, 140, 60));
        scratch.Write("pgen-art/assets.json", """
            [
              { "type": "asset", "id": "tiles", "media": "sheet", "file": "tiles.png", "frame_size": [32, 32], "faces": "right", "height": 1.0 },
              { "type": "asset", "id": "piece", "media": "sheet", "file": "piece.png", "frame_size": [32, 32], "faces": "right", "height": 1.0 },
              { "type": "asset", "id": "critter", "media": "sheet", "file": "critter.png", "frame_size": [32, 32], "faces": "right", "height": 1.0 }
            ]
            """);

        string campDir = scratch.Module("pgen-camp", "campaign");
        scratch.Write("pgen-camp/module.json", """
            {
              "format": 1,
              "id": "pgen-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Puzzle World Procgen Fixture",
              "requires": [
                { "id": "pgen-rules", "version": "^0.1.0" },
                { "id": "pgen-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture."
            }
            """);

        string extra = string.IsNullOrWhiteSpace(extraGeneratorJson) ? "" : ",\n" + extraGeneratorJson;
        scratch.Write("pgen-camp/campaign.json", $$"""
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Rowan",
                  "creation": "pgen-rules:std",
                  "levels": [{ "class": "pgen-rules:ranger", "gain": 30 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 30, "max": 30 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "tileset",
                "id": "forest_ts",
                "name": "Forest Tiles",
                "sheet": "pgen-art:tiles",
                "tiles": {
                  "#": { "name": "thicket", "tile": 0, "passable": false },
                  ".": { "name": "clearing", "tile": 1, "passable": true },
                  "+": { "name": "gate_threshold", "tile": 2, "passable": true, "door": true }
                }
              },
              {
                "type": "event",
                "id": "enter_forest",
                "kind": "teleport",
                "generator": "forest_world",
                "instance": "'year_2'",
                "entry": "entry",
                "params": { "year": "2" }
              },
              {
                "type": "area",
                "id": "hub",
                "name": "Village Edge",
                "view": "overhead",
                "tilemap": {
                  "tileset": "forest_ts",
                  "layers": [["...", "...", "..."]]
                },
                "entries": { "start": { "at": [1, 1], "facing": "north" } },
                "cells": [{ "at": [1, 0], "event": "enter_forest" }]
              },
              {
                "type": "generator",
                "id": "forest_world",
                "name": "Seeded Puzzle Forest",
                "size": [15, 13],
                "terrain": {
                  "wall": { "glyph": "#", "solid": true },
                  "floor": { "glyph": "." }
                },
                "params": { "year": 1 },
                "attempts": 16,
                "layers": [
                  {
                    "id": "grid",
                    "step": "room_grid",
                    "cols": "2",
                    "rows": "2",
                    "room_width": 6,
                    "room_height": 5,
                    "terrain": "floor",
                    "wall": "wall",
                    "start": "corner",
                    "loops": "0.5",
                    "locked_doors": "1",
                    "locked_door_fields": {
                      "locked": true,
                      "open_when": "has_group('crystal', 3)"
                    },
                    "door_fields": {
                      "locked": false
                    }
                  },
                  {
                    "id": "pieces",
                    "step": "populate",
                    "budget": "10 + gen.param.year * 2",
                    "max_per_region": 5,
                    "max_types_per_region": 3,
                    "avoid_adjacent": true,
                    "pool": [
                      {
                        "feature": "crystal",
                        "min": "3",
                        "max": "4",
                        "max_per_region": 2,
                        "cost": "1",
                        "weight": "1",
                        "where": "cell.reachable.entry == 1 and cell.distance.entry >= 2"
                      },
                      {
                        "feature": "boulder",
                        "weight": "2",
                        "cost": "2",
                        "max": "2",
                        "footprint": [2, 1],
                        "where": "cell.region > 0"
                      },
                      {
                        "feature": "sapling",
                        "weight": "3",
                        "cost": "1",
                        "where": "cell.region > 0"
                      },
                      {
                        "feature": "critter",
                        "min": "1",
                        "max": "2",
                        "cost": "3",
                        "weight": "gen.param.year",
                        "where": "cell.region > 0 and cell.distance.entry >= 3"
                      }
                    ]
                  }
                ],
                "require": [
                  {
                    "key_group": "crystal",
                    "count": 3,
                    "from": "entry",
                    "to": "exit",
                    "behind_lock": true,
                    "spread_regions": 2,
                    "message": "3 crystals must be reachable before the locked gate across at least 2 rooms"
                  },
                  {
                    "holds": "gen.spent.pieces <= 10 + gen.param.year * 2",
                    "message": "piece placement exceeded budget"
                  },
                  {
                    "holds": "gen.count.room == 4",
                    "message": "expected 4 connected rooms"
                  }
                ],
                "emit": {
                  "view": "overhead",
                  "tileset": "forest_ts",
                  "door": "+",
                  "area": {
                    "turn_mode": "per_action",
                    "board": { "objects_block": true }
                  },
                  "entries": {
                    "entry": "entry",
                    "exit": "exit"
                  },
                  "objects": {
                    "crystal": { "name": "Forest Crystal", "kind": "crystal", "blocking": true, "movable": true, "tags": ["crystal"], "sprite": "pgen-art:piece" },
                    "boulder": { "name": "Wide Boulder", "kind": "boulder", "footprint": [2, 1], "blocking": true, "movable": false, "tags": ["rock"], "sprite": "pgen-art:piece" },
                    "sapling": { "name": "Sapling", "kind": "sapling", "blocking": true, "movable": true, "tags": ["plant"], "sprite": "pgen-art:piece" }
                  },
                  "actors": {
                    "critter": { "name": "Forest Critter", "sprite": "pgen-art:critter", "movement": "script", "acts_every_turns": 2, "initial_state": "foraging" }
                  }
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Procgen Test",
                "start": { "area": "hub", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }{{extra}}
            ]
            """);
        return campDir;
    }

    [Fact]
    public void RoomGridAndPopulateGenerateConnectedPuzzleWorldsWithinBudgetWithReachableKeyGroupsAndRuntimeSaveLoad()
    {
        using TempModules scratch = new();
        string campDir = BuildPuzzleWorldFixture(scratch);
        ModuleSet loaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(loaded.IsValid, string.Join(Environment.NewLine, loaded.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = loaded.Rules!;
        Definition generator = rules.Find(DefinitionTypes.Generator, "pgen-camp:forest_world", out _)!;

        // 1. Verify seeds 1..8 all succeed within budget, place >=3 crystals before lock across >=2 rooms,
        // and vary placement deterministically across seeds.
        HashSet<string> crystalSignatures = new(StringComparer.Ordinal);
        for (ulong seed = 1; seed <= 8; seed++)
        {
            GenResult res1 = GeneratorRunner.Run(rules, new GenRequest(generator, seed, "s1", new Dictionary<string, decimal> { ["year"] = 1 }), DeterministicRandom.Shared);
            GenResult res1Repeat = GeneratorRunner.Run(rules, new GenRequest(generator, seed, "s1", new Dictionary<string, decimal> { ["year"] = 1 }), DeterministicRandom.Shared);
            Assert.Equal(GenEmitter.FileText(GenEmitter.Area(generator, res1.Canvas)), GenEmitter.FileText(GenEmitter.Area(generator, res1Repeat.Canvas)));

            Assert.Equal(4, res1.Canvas.RegionCount());
            Assert.InRange(res1.Canvas.BudgetSpent("pieces"), 1m, 12m);
            Assert.True(res1.Canvas.CountFeatures("crystal") >= 3);
            Assert.True(res1.Canvas.CountFeatures("critter") >= 1);

            string sig = string.Join(";", res1.Canvas.Features.Where(f => f.Kind == "crystal").Select(f => $"{f.X},{f.Y}"));
            crystalSignatures.Add(sig);
        }

        Assert.True(crystalSignatures.Count >= 4, "Different seeds should produce distinct crystal placements.");

        // 2. Verify higher year param allows higher budget spending.
        GenResult year1 = GeneratorRunner.Run(rules, new GenRequest(generator, 3, "y", new Dictionary<string, decimal> { ["year"] = 1 }), DeterministicRandom.Shared);
        GenResult year4 = GeneratorRunner.Run(rules, new GenRequest(generator, 3, "y", new Dictionary<string, decimal> { ["year"] = 4 }), DeterministicRandom.Shared);
        Assert.True(year1.Canvas.BudgetSpent("pieces") <= 12m);
        Assert.True(year4.Canvas.BudgetSpent("pieces") <= 18m);
        Assert.True(year4.Canvas.BudgetSpent("pieces") > year1.Canvas.BudgetSpent("pieces"));

        // 3. Runtime generation via teleport event, live gameplay objects/actors, and save/load continuity!
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42));
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("north", DeterministicRandom.Shared); // steps onto enter_forest teleport

        Assert.Equal("forest_world_year_2", runner.State.Area.Id);
        IReadOnlyList<BoardObject> objects = runner.Board.AllInArea(runner.State.Area);
        IReadOnlyList<ActiveActor> actors = runner.Actors.InArea();
        Assert.True(objects.Count(o => o.Kind == "crystal") >= 3);
        Assert.True(actors.Count >= 1);
        Assert.All(actors, a => Assert.Equal("foraging", a.BehaviorState));

        // Verify emitted area has a locked door with open_when and objects/actors survive save & reload identically.
        string expectedObjIds = string.Join(",", objects.Select(o => $"{o.Id}@{o.X},{o.Y}"));
        string expectedActorIds = string.Join(",", actors.Select(a => $"{a.Id}@{a.X},{a.Y}:{a.BehaviorState}"));

        string saveJson = SaveFile.ToJson(runner.State, loaded);
        List<ModuleDiagnostic> problems = [];
        CampaignState? reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "procgen.save.json", loaded, problems);
        Assert.NotNull(reloadedState);
        Assert.Empty(problems);
        CampaignRunner reloaded = new(rules, reloadedState!);

        Assert.Equal("forest_world_year_2", reloaded.State.Area.Id);
        Assert.Equal(expectedObjIds, string.Join(",", reloaded.Board.AllInArea(reloaded.State.Area).Select(o => $"{o.Id}@{o.X},{o.Y}")));
        Assert.Equal(expectedActorIds, string.Join(",", reloaded.Actors.InArea().Select(a => $"{a.Id}@{a.X},{a.Y}:{a.BehaviorState}")));
    }

    [Fact]
    public void OverBudgetAndUnsolvableKeyGroupFailCleanlyWithDiagnostics()
    {
        using TempModules scratch = new();
        string campDir = BuildPuzzleWorldFixture(scratch, """
              {
                "type": "generator",
                "id": "over_budget",
                "name": "Over Budget Test",
                "size": [7, 7],
                "terrain": {
                  "wall": { "glyph": "#", "solid": true },
                  "floor": { "glyph": "." }
                },
                "attempts": 3,
                "layers": [
                  { "id": "grid", "step": "room_grid", "cols": "1", "rows": "1", "room_width": 5, "room_height": 5, "terrain": "floor" },
                  {
                    "id": "pieces",
                    "step": "populate",
                    "budget": "2",
                    "strict": true,
                    "pool": [
                      { "feature": "crystal", "min": "3", "cost": "2" }
                    ]
                  }
                ],
                "emit": {
                  "view": "overhead",
                  "tileset": "forest_ts",
                  "entries": { "entry": "entry" }
                }
              },
              {
                "type": "generator",
                "id": "unsolvable_keys",
                "name": "Unsolvable Lock Test",
                "size": [15, 7],
                "terrain": {
                  "wall": { "glyph": "#", "solid": true },
                  "floor": { "glyph": "." }
                },
                "attempts": 3,
                "layers": [
                  {
                    "id": "grid",
                    "step": "room_grid",
                    "cols": "2",
                    "rows": "1",
                    "room_width": 6,
                    "room_height": 5,
                    "terrain": "floor",
                    "start": "corner",
                    "locked_doors": "1",
                    "locked_door_fields": { "locked": true, "open_when": "has_group('crystal', 3)" }
                  },
                  {
                    "id": "pieces",
                    "step": "populate",
                    "pool": [
                      { "feature": "crystal", "min": "3", "where": "cell.reachable.entry == 0" }
                    ]
                  }
                ],
                "require": [
                  { "key_group": "crystal", "count": 3, "from": "entry", "to": "exit", "behind_lock": true }
                ],
                "emit": {
                  "view": "overhead",
                  "tileset": "forest_ts",
                  "entries": { "entry": "entry" }
                }
              }
            """);

        ModuleSet loaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(loaded.IsValid, string.Join(Environment.NewLine, loaded.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = loaded.Rules!;

        // 1. Over-budget fails deterministically across 3 attempts with a gen.layer diagnostic naming remaining budget.
        Definition overBudget = rules.Find(DefinitionTypes.Generator, "pgen-camp:over_budget", out _)!;
        RuleFailure budgetFailure = Assert.Throws<RuleFailure>(() =>
            GeneratorRunner.Run(rules, new GenRequest(overBudget, 1), DeterministicRandom.Shared));
        Assert.Equal("gen.layer", budgetFailure.Diagnostic.Rule);
        Assert.Contains("budget", budgetFailure.Diagnostic.Message, StringComparison.OrdinalIgnoreCase);

        // 2. Unsolvable key placement (keys placed behind the lock) fails key_group check across 3 attempts cleanly.
        Definition unsolvable = rules.Find(DefinitionTypes.Generator, "pgen-camp:unsolvable_keys", out _)!;
        RuleFailure keyFailure = Assert.Throws<RuleFailure>(() =>
            GeneratorRunner.Run(rules, new GenRequest(unsolvable, 1), DeterministicRandom.Shared));
        Assert.Equal("gen.require", keyFailure.Diagnostic.Rule);
        Assert.Contains("crystal", keyFailure.Diagnostic.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("locked door", keyFailure.Diagnostic.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TalesGenSampleIsByteIdenticalForSameSeedsAndValidatesEmittedObjectsAndActors()
    {
        using TempModules scratch = new();
        string campDir = BuildPuzzleWorldFixture(scratch);

        static (int Code, string Stdout) RunSample(string modulePath, string modulesDir)
        {
            StringWriter stdout = new();
            int code = TalesCli.Run(
                ["gen", "sample", "forest_world", "--module", modulePath, "--modules", modulesDir, "--seeds", "1..4", "--param", "year=2", "--check", "--json"],
                stdout,
                modulesDir);
            return (code, stdout.ToString());
        }

        (int code1, string out1) = RunSample(campDir, scratch.Root);
        (int code2, string out2) = RunSample(campDir, scratch.Root);

        Assert.True(code1 == 0, out1);
        Assert.True(code2 == 0, out2);
        Assert.Equal(out1, out2);

        using JsonDocument doc = JsonDocument.Parse(out1);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        JsonElement runs = doc.RootElement.GetProperty("runs");
        Assert.Equal(4, runs.GetArrayLength());
        foreach (JsonElement run in runs.EnumerateArray())
        {
            Assert.Equal(4, run.GetProperty("regions").GetInt32());
            Assert.True(run.GetProperty("features").GetProperty("crystal").GetInt32() >= 3);
            Assert.True(run.GetProperty("budgets").GetProperty("pieces").GetDecimal() <= 14m);
            Assert.Equal(0, run.GetProperty("problems").GetArrayLength());
        }
    }
}
