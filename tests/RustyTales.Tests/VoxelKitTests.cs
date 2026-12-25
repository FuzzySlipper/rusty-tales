using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Generation;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Scene;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>Voxel kits: what their styles lay on an area's walls, and who meets it (#12346).</summary>
public sealed class VoxelKitTests
{
    /// <summary>Voxels to a cell in every area here.</summary>
    private const int Cell = 16;

    /// <summary>The voxels a wall stands into its cell.</summary>
    private const int Wall = 2;

    private const string Pieces = """
        "kerb": { "rows": ["KKKK", "KKKK"], "legend": { "K": [{ "from": 0, "to": 1, "surface": "dark" }] } },
        "rail": { "rows": ["====", "===="], "legend": { "=": [{ "from": 0, "to": 2, "surface": "steel" }] } },
        "rib": { "rows": ["RRRR"], "legend": { "R": [{ "from": 0, "to": 4, "surface": "steel" }] }, "repeat": { "rows": [0, 0] } },
        "post": { "rows": ["PPP"], "legend": { "P": [{ "from": 0, "to": 1, "surface": "steel" }] }, "repeat": { "rows": [0, 0] } },
        "edge": { "rows": ["EE"], "legend": { "E": [{ "from": 0, "to": 1, "surface": "steel" }] }, "repeat": { "rows": [0, 0] } },
        "plate": { "rows": ["    -", "    -", "-----"], "legend": { "-": [{ "from": -1, "to": 0 }] }, "repeat": { "columns": [0, 3], "rows": [0, 1] } },
        "vent": {
          "rows": ["FFFFFFFF", "FooooooF", "FooooooF", "FooooooF", "FFFFFFFF"],
          "legend": { "F": [{ "from": 0, "to": 1, "surface": "steel" }], "o": [{ "from": -4, "to": -3, "surface": "dark" }, { "from": -3, "to": 0 }] }
        },
        "lamp": {
          "rows": ["LLLL", "LLLL"], "legend": { "L": [{ "from": 0, "to": 2, "surface": "lamp" }] },
          "light": { "at": [1, 0], "color": "#ffffff", "intensity": 4, "range": 5, "kind": "spot", "angle": 90 }
        },
        "column": { "rows": ["C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C", "C"], "legend": { "C": [{ "from": 0, "to": 1, "surface": "main" }] } },
        "frame": {
          "rows": ["FFF", "F F"], "legend": { "F": [{ "from": 0, "to": 2, "surface": "steel" }] },
          "repeat": { "columns": [1, 1], "rows": [1, 1] }
        },
        "lip": { "rows": ["l"], "legend": { "l": [{ "from": 0, "to": 1, "surface": "dark" }] } },
        "leaf": {
          "rows": ["DDDD", "DDbD", "DDDD"], "legend": { "D": [{ "from": 0, "to": 1, "surface": "main" }], "b": [{ "from": 0, "to": 1, "surface": "lamp" }] },
          "repeat": { "columns": [0, 0], "rows": [2, 2] }
        }
        """;

    private const string Hull = """
        "bands": [{ "id": "kerb", "piece": "kerb" }, { "id": "rail", "piece": "rail", "at": 18 }],
        "bay": 2, "rib": "rib", "post": "post", "edge": "edge",
        "panels": [{ "piece": "plate" }],
        "inserts": [{ "piece": "vent", "every": 4, "over": "rail" }, { "piece": "lamp", "every": 4, "over": "kerb", "stand": "top" }],
        "doorway": { "lip": "lip", "leaf": "leaf" }
        """;

    private sealed record Place(ModuleSet Set, Definition Area, AreaMap Map, AreaVoxels Voxels, VoxelDressing? Dressing)
    {
        /// <summary>The area's voxels as the party knows it, by the surface each shows; "" for air.</summary>
        public Built Build(AreaMap? known = null, IReadOnlyDictionary<string, string>? worn = null)
        {
            List<string> surfaces = [""];
            VoxelField field = VoxelArchitecture.BuildField(Voxels, known ?? Map, Map, sky: false, null, SlotOf, Dressing, worn);
            return new Built(field, surfaces);

            uint SlotOf(VoxelBlock block)
            {
                int at = surfaces.IndexOf(block.Sides);
                if (at < 0)
                {
                    at = surfaces.Count;
                    surfaces.Add(block.Sides);
                }

                return (uint)at;
            }
        }
    }

    private sealed record Built(VoxelField Field, List<string> Surfaces)
    {
        public string this[int x, int y, int z] => Surfaces[(int)Field[x, y, z]];

        public IEnumerable<(int X, int Y, int Z)> Solid(Func<string, bool>? of = null)
        {
            for (int z = 0; z < Field.Columns.South; z++)
            {
                for (int x = 0; x < Field.Columns.East; x++)
                {
                    for (int y = Field.Bottom; y < Field.Top; y++)
                    {
                        if (Field[x, y, z] != 0 && (of is null || of(this[x, y, z])))
                        {
                            yield return (x, y, z);
                        }
                    }
                }
            }
        }
    }

    /// <summary>What of <paramref name="voxels"/> hangs together with <paramref name="from"/>, side to side.</summary>
    private static HashSet<(int X, int Y, int Z)> Joined(IEnumerable<(int X, int Y, int Z)> voxels, (int X, int Y, int Z) from)
    {
        HashSet<(int X, int Y, int Z)> left = [.. voxels];
        HashSet<(int X, int Y, int Z)> joined = [from];
        Assert.True(left.Remove(from));
        Queue<(int X, int Y, int Z)> next = new([from]);
        while (next.TryDequeue(out (int X, int Y, int Z) at))
        {
            foreach ((int x, int y, int z) beside in new[] { (at.X + 1, at.Y, at.Z), (at.X - 1, at.Y, at.Z), (at.X, at.Y + 1, at.Z), (at.X, at.Y - 1, at.Z), (at.X, at.Y, at.Z + 1), (at.X, at.Y, at.Z - 1) })
            {
                if (left.Remove(beside))
                {
                    joined.Add(beside);
                    next.Enqueue(beside);
                }
            }
        }

        return joined;
    }

    /// <summary>Writes a campaign with one area over <paramref name="map"/> dressed by a kit, which <paramref name="voxels"/> adds to.</summary>
    private static (string Rules, string Art, string Run) Write(TempModules scratch, string[] map, string voxels, string style = Hull, string pieces = Pieces, string area = "")
    {
        string rules = scratch.Module("relief-rules", "ruleset");
        scratch.Write("relief-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "class", "id": "delver", "name": "Delver", "actions": [], "levels": [{ "xp": 0, "hp": "30" }] }
            ]
            """);
        string art = scratch.Module("relief-art", "assets");
        File.WriteAllBytes(Path.Combine(art, "grey.png"), TestFiles.SolidPng(16, 16, 110, 110, 120));
        scratch.Write("relief-art/art.json", $$"""
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "grey.png" },
              { "type": "surface_set", "id": "set", "surfaces": {
                "stone": { "texture": "tex" }, "floor": { "texture": "tex" }, "steel": { "texture": "tex" }, "dark": { "texture": "tex" },
                "lamp": { "texture": "tex" }, "door": { "texture": "tex" }
              } },
              { "type": "voxel_kit", "id": "hull", "name": "Hull", "surfaces": "set", "resolution": 16, "pieces": { {{pieces}} }, "styles": { "hull": { {{style}} } } }
            ]
            """);
        string run = scratch.Manifest("relief-run", """
            {
              "format": 1, "id": "relief-run", "kind": "campaign", "version": "0.1.0", "title": "Relief", "provenance": "Test fixture.",
              "requires": [{ "id": "relief-rules", "version": "^0.1.0" }, { "id": "relief-art", "version": "^0.1.0" }],
              "scripts": { "files": ["scripts/run.ts"], "state": { "lit": { "type": "boolean", "default": true } } }
            }
            """);
        string script = """
            const carve = (x: number, y: number, z: number, radius: number) => op({ op: "carve_voxels", pos: { x, y, z }, radius_voxels: radius, preserve_floor: true });
            command("cut", () => { carve(4.0, 1.125, 0.75, 5); });
            command("hit-panel", () => { carve(4.5, 1.125, 0.5, 5); });
            command("hit-door", () => { carve(4.0, 1.5, 1.0, 1.5); });
            command("nick-lamp", () => { carve(73.5 / 16, 19 / 16, 6.5 / 16, 0.5); });
            command("break-lamp", () => { carve(71.5 / 16, 19 / 16, 7.5 / 16, 0.5); });
            const scorch = (share: number, x: number) => op({ op: "carve_voxels", pos: { x, y: 1.125, z: 0.75 }, radius_voxels: 5, scorch_surface: "dark", scorch_share: share });
            command("scorch-all", () => { scorch(1, 4.5); });
            command("scorch-some", () => { scorch(0.4, 4.5); });
            command("scorch-rib", () => { scorch(1, 3.0); });
            const opening = [...Array(20 * 30 * 6).keys()].map((i) => [100 + (i % 20), 1 + (Math.trunc(i / 20) % 30), 16 + Math.trunc(i / 600)]);
            command("open-wall", () => { op({ op: "set_voxels", edits: opening.map((at) => ({ at, clear: true })) }); });
            command("close-wall", () => { op({ op: "set_voxels", edits: opening.map((at) => ({ at, surface: "dark" })) }); });
            command("dim", () => { op({ op: "set_light", id: lights()[0]!.id, on: false }); });
            command("lamps", () => { say(lights().map((l) => `${l.id}=${l.on}`).join(" ")); });
            command("before-panel", () => { say(light_at(4.5, 1.9) > 0.2 ? "light" : "dark"); });
            command("show-lamp", () => { op({ op: "set_voxel_piece", id: "panel", piece: "lamp" }); });
            command("show-none", () => { op({ op: "set_voxel_piece", id: "panel", piece: null }); });
            command("show-written", () => { op({ op: "set_voxel_piece", id: "panel", reset: true }); });
            command("wrong-piece", () => { op({ op: "set_voxel_piece", id: "panel", piece: "nothing" }); });
            command("too-high", () => { op({ op: "set_voxel_piece", id: "panel", piece: "column" }); });
            command("wrong-id", () => { op({ op: "set_voxel_piece", id: "nobody", piece: "lamp" }); });
            command("no-piece", () => { op({ op: "set_voxel_piece", id: "panel" }); });
            command("pieces", () => { say(voxel_pieces().map((p) => `${p.id}=${p.piece} at ${p.x},${p.y} ${p.wall}${p.broken ? " broken" : ""}`).join("; ")); });
            """;
        scratch.Write("relief-run/scripts/run.ts", script);
        scratch.Write("relief-run/scripts/out/run.js", script.Replace("]!.", "].", StringComparison.Ordinal).Replace(": number", "", StringComparison.Ordinal));
        scratch.Write("relief-run/all.json", $$"""
            [
              {
                "type": "area", "id": "hall", "name": "Hall", "renderer": "voxels", "clock": { "mode": "real_time" },
                "continuous": { "controls": "fps", "eye_height": 1.6, "body_radius": 0.34, "body_height": 1.8, "walk_speed": 4.5, "strafe_speed": 4.5 },
                "voxels": {
                  "surfaces": "relief-art:set", "walls": "stone", "floors": "floor", "doors": "door", "resolution": 8, "detail": 2, "cell_size": 1,
                  "ceiling": 20, "door_height": 15, "wall_thickness": 1, "breakable": true{{voxels}}
                },
                "map": {{JsonSerializer.Serialize(map)}},
                "entries": { "start": { "at": [0, 0], "facing": "east" } }{{area}}
              },
              { "type": "event", "id": "smashed", "kind": "treasure", "currency": "relief-rules:coin", "amount": "7" },
              {
                "type": "character", "id": "hero", "name": "Ada", "vitals": { "tracks": { "hp": { "current": 30, "max": 30 } } }, "stats": { "str": 12 },
                "progression": { "creation": "relief-rules:std", "levels": [{ "class": "relief-rules:delver", "gain": 30 }], "experience": 0 }
              },
              {
                "type": "campaign", "id": "run", "name": "Run", "clock": { "step_ms": 50 }, "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"], "start": { "area": "hall", "entry": "start" }
              }
            ]
            """);
        return (rules, art, run);
    }

    private const string Dressed = """, "kit": "relief-art:hull", "style": "hull" """;

    private static Place Load(TempModules scratch, string[] map, string voxels = Dressed, string style = Hull, string pieces = Pieces, string area = "")
    {
        (_, _, string run) = Write(scratch, map, voxels, style, pieces, area);
        ModuleSet set = ModuleLoader.Load(run, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(problem => $"{problem.JsonPath}: {problem.Message}")));
        Definition hall = set.Rules!.OfType(DefinitionTypes.Area).Single();
        List<(int Row, int Column, string Message)> problems = [];
        AreaMap written = AreaMap.Parse(map, problems)!;
        Assert.Empty(problems);
        return new Place(
            set,
            hall,
            written,
            AreaVoxels.Read(hall, set.Rules.Reference(hall, "$.voxels.surfaces").QualifiedId, written.Width, written.Height),
            VoxelDressing.Read(set.Rules, hall));
    }

    /// <summary>What the loader says of a mistake: one problem, at <paramref name="path"/>.</summary>
    private static string Refused(string path, string voxels = Dressed, string style = Hull, string pieces = Pieces, string[]? map = null)
    {
        using TempModules scratch = new();
        (_, _, string run) = Write(scratch, map ?? Corridor(4), voxels, style, pieces);
        ModuleDiagnostic problem = Assert.Single(ModuleLoader.Load(run, [scratch.Root]).Diagnostics);
        Assert.Equal(path, problem.JsonPath);
        return problem.Message;
    }

    /// <summary>Rooms one cell deep and side by side, each so many cells long.</summary>
    private static string[] Rooms(int rooms, int cells)
    {
        string wall = "+" + string.Concat(Enumerable.Repeat("--+", rooms * cells));
        string inside = "|" + string.Concat(Enumerable.Repeat(string.Concat(Enumerable.Repeat("   ", cells - 1)) + "  |", rooms));
        return [wall, inside, wall];
    }

    private static string[] Corridor(int cells) => Rooms(1, cells);

    /// <summary>A corridor of eleven cells. The outermost cells never break, so it lies within a ring of rock.</summary>
    private static readonly string[] Dug =
    [
        "+--+--+--+--+--+--+--+--+--+--+--+--+--+",
        "|  |  |  |  |  |  |  |  |  |  |  |  |  |",
        "+--+--+--+--+--+--+--+--+--+--+--+--+--+",
        "|  |                                |  |",
        "+--+--+--+--+--+--+--+--+--+--+--+--+--+",
        "|  |  |  |  |  |  |  |  |  |  |  |  |  |",
        "+--+--+--+--+--+--+--+--+--+--+--+--+--+",
    ];

    /// <summary>A corridor within rock with a door in its middle, between its third and fourth cells.</summary>
    private static readonly string[] Doored = [.. Dug.Select((row, at) => at == 3 ? "|  |        D                       |  |" : row)];

    private static AreaEdge Middle => new AreaEdge(3, 1, Facing.East).Canonical;

    private const string Rock = """, "profiles": { "#": { "shape": "solid" } }, "cells": ["#############", "#...........#", "#############"] """;

    /// <summary>A vent in the northern wall of the corridor's fourth cell, columns 68 to 75 and rows 6 to 10 of the area.</summary>
    private const string Panel = """, "pieces": [{ "id": "panel", "piece": "vent", "at": [4, 1], "wall": "north", "height": 6, "on_break": "smashed" }] """;

    private static IEnumerable<VoxelLaid> Of(Place place, string piece) => place.Dressing!.Laid.Where(laid => laid.Piece.Id == piece);

    // ---- the rules ----

    [Fact]
    public void AnInsertComesOnceForEverySoManyCellsOfWall()
    {
        // Nine cells in one wall hold two of one for every four; a short wall has one now and then.
        using TempModules nine = new();
        Place corridor = Load(nine, Corridor(9), style: """ "inserts": [{ "piece": "vent", "every": 4 }]""", pieces: Pieces.Replace("-3,", "-1,", StringComparison.Ordinal).Replace("-4,", "-2,", StringComparison.Ordinal));
        foreach (VoxelWall wall in corridor.Dressing!.Walls.Where(wall => wall.Side is Facing.North or Facing.South))
        {
            Assert.InRange(corridor.Dressing.Laid.Count(laid => laid.Wall == wall), 2, 3);
        }

        using TempModules many = new();
        Place rooms = Load(many, Rooms(40, 2), style: """ "inserts": [{ "piece": "lamp", "every": 4 }]""");
        int laid = rooms.Dressing!.Laid.Count(laid => laid.Wall!.Side is Facing.North or Facing.South);
        Assert.InRange(laid, 25, 55);
    }

    [Fact]
    public void APlaceLooksTheSameEveryTimeAndUnlikeAnotherOfItsShape()
    {
        using TempModules scratch = new();
        Place place = Load(scratch, Corridor(12));
        VoxelKit kit = VoxelKit.Read(place.Set.Rules!.OfType(VoxelKitDomain.KitType).Single());
        string Described(string name) => string.Join(
            "\n",
            VoxelDressing.Of(place.Voxels, place.Map, kit, sky: false, name).Laid.Select(laid => string.Create(CultureInfo.InvariantCulture, $"{laid.Piece.Id} {laid.Face.Corner} {laid.Left} {laid.Low} {laid.Width} {laid.Height}")));

        Assert.Equal(Described("one"), Described("one"));
        Assert.Contains(Enumerable.Range(0, 6), i => Described("one") != Described($"other {i}"));
    }

    [Fact]
    public void NothingIsCutThroughTheMapsBorder()
    {
        // Beyond the border is nothing at all, so a vent four deep only goes where there is rock behind the wall.
        using TempModules scratch = new();
        Place place = Load(
            scratch,
            [
                "+--+--+--+--+--+--+",
                "|     |  |        |",
                "+  +  +--+  +  +  +",
                "|     |  |        |",
                "+--+--+--+--+--+--+",
            ],
            Dressed + """, "profiles": { "#": { "shape": "solid" } }, "cells": ["..#...", "..#..."] """,
            style: """ "inserts": [{ "piece": "vent", "every": 1 }]""");
        Assert.NotEmpty(Of(place, "vent"));
        Assert.All(Of(place, "vent"), vent => Assert.Contains(vent.Wall!.Side, new[] { Facing.East, Facing.West }));
        Built built = place.Build();
        for (int x = 0; x < built.Field.Columns.East; x++)
        {
            for (int y = 0; y < 40; y++)
            {
                Assert.NotEqual("", built[x, y, 0]);
            }
        }
    }

    // ---- what it looks like ----

    /// <summary>Rooms with an inner corner, a pillar, a door, a low passage and a raised floor.</summary>
    private static readonly string[] Station =
    [
        "+--+--+--+--+--+--+",
        "|           |     |",
        "+  +  +  +  +  +  +",
        "|        D        |",
        "+--+--+  +--+  +  +",
        "|     |     |     |",
        "+  +  +  +  +--+--+",
        "|                 |",
        "+--+--+--+--+--+--+",
    ];

    private const string StationVoxels = Dressed + """
        , "profiles": { "=": { "ceiling": 16 }, "^": { "ceiling": 26 }, "s": { "floor": 1 } },
        "cells": ["^^^^..", "^^^^..", "..==..", "ss==.."]
        """;

    [Fact]
    public void ReliefHangsTogetherWithTheWallsItIsOn()
    {
        using TempModules scratch = new();
        Place place = Load(scratch, Station, StationVoxels, style: Hull.Replace("\"lip\": \"lip\"", "\"frame\": \"frame\", \"lip\": \"lip\"", StringComparison.Ordinal));
        Built built = place.Build();
        List<(int X, int Y, int Z)> solid = [.. built.Solid()];
        HashSet<(int X, int Y, int Z)> joined = Joined(solid, (0, -1, 0));
        Assert.True(joined.Count == solid.Count, $"{solid.Count - joined.Count} voxels hang in the air, the first at {solid.Find(at => !joined.Contains(at))}.");
        foreach (string piece in new[] { "kerb", "rail", "rib", "post", "edge", "plate", "lip" })
        {
            Assert.NotEmpty(Of(place, piece));
        }
    }

    [Fact]
    public void ABandRunsUnbrokenRoundCornersThatStandIntoTheRoom()
    {
        // The wall that ends in the middle of the room is one kerb with the walls it comes from.
        using TempModules scratch = new();
        Place place = Load(
            scratch,
            [
                "+--+--+--+--+",
                "|     |     |",
                "+  +  +  +  +",
                "|           |",
                "+--+--+--+--+",
            ],
            style: """ "bands": [{ "id": "rail", "piece": "rail", "at": 10 }]""");
        Built built = place.Build();
        List<(int X, int Y, int Z)> rail = [.. built.Solid(surface => surface == "steel").Where(at => at.Y == 10)];
        Assert.Equal(rail.Count, Joined(rail, rail[0]).Count);

        // Round the wall's end, two voxels out of it on every side.
        for (int x = (2 * Cell) - Wall - 2; x < (2 * Cell) + Wall + 2; x++)
        {
            Assert.Equal("steel", built[x, 10, Cell + Wall + 1]);
            Assert.Equal("", built[x, 10, Cell + Wall + 2]);
            Assert.Equal("", built[x, 12, Cell + Wall + 1]);
        }
    }

    [Fact]
    public void ASecretDoorIsDressedAsTheWallItPassesForUntilItIsFound()
    {
        string[] map = ["+--+--+--+--+--+--+", "|        S        |", "+--+--+--+--+--+--+"];
        using TempModules scratch = new();
        Place secret = Load(scratch, map, style: Hull + """, "materials": { } """);
        using TempModules other = new();
        Place wall = Load(other, [map[0], map[1].Replace('S', '|'), map[2]], style: Hull + """, "materials": { } """);
        Built hidden = secret.Build();
        Built plain = wall.Build();
        Assert.Equal(plain.Solid().Select(at => (at, plain[at.X, at.Y, at.Z])), hidden.Solid().Select(at => (at, hidden[at.X, at.Y, at.Z])));

        // Found, its way is free up to the door's height, and no piece of what hid it hangs there.
        AreaMap found = AreaMap.Parse([map[0], map[1].Replace('S', 'D'), map[2]], [])!;
        Built open = secret.Build(found);
        for (int x = (3 * Cell) - Wall; x < (3 * Cell) + Wall; x++)
        {
            for (int z = Wall; z < Cell - Wall; z++)
            {
                for (int y = 0; y < 30; y++)
                {
                    Assert.Equal("", open[x, y, z]);
                }
            }
        }

        List<(int X, int Y, int Z)> solid = [.. open.Solid()];
        Assert.Equal(solid.Count, Joined(solid, (0, -1, 0)).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheWaysThroughAWallStayFree(bool framed)
    {
        // Three doors side by side, the floor of one cell higher than the others'.
        using TempModules scratch = new();
        Place place = Load(
            scratch,
            [
                "+--+--+--+",
                "|        |",
                "+DD+DD+DD+",
                "|        |",
                "+--+--+--+",
            ],
            Dressed + """, "profiles": { "s": { "floor": 1 } }, "cells": ["...", ".s."] """,
            style: framed ? Hull.Replace("\"lip\": \"lip\"", "\"frame\": \"frame\", \"lip\": \"lip\"", StringComparison.Ordinal) : Hull);
        Built built = place.Build();
        for (int door = 0; door < 3; door++)
        {
            for (int x = (door * Cell) + Wall; x < ((door + 1) * Cell) - Wall; x++)
            {
                // Before the middle door nothing stands either; the walls beside the outer two wear their relief up to them.
                int before = door == 1 ? 6 : 0;
                for (int z = Cell - Wall - before; z < Cell + Wall + before; z++)
                {
                    int floor = door == 1 && z >= Cell ? 2 : 0;
                    for (int y = floor; y < 28; y++)
                    {
                        Assert.Equal("", built[x, y, z]);
                    }
                }

                Assert.NotEqual("", built[x, 32, Cell]);
            }
        }
    }

    [Fact]
    public void OuterEdgesWearToTheSurfaceThatIsNamed()
    {
        using TempModules scratch = new();
        Place place = Load(scratch, Corridor(8));
        Built fresh = place.Build();
        Built worn = place.Build(worn: new Dictionary<string, string> { ["steel"] = "lamp" });
        (int X, int Y, int Z)[] changed = [.. fresh.Solid().Where(at => fresh[at.X, at.Y, at.Z] != worn[at.X, at.Y, at.Z])];
        Assert.NotEmpty(changed);
        Assert.All(changed, at =>
        {
            Assert.Equal(("steel", "lamp"), (fresh[at.X, at.Y, at.Z], worn[at.X, at.Y, at.Z]));
            int open = (fresh[at.X - 1, at.Y, at.Z] == "" || fresh[at.X + 1, at.Y, at.Z] == "" ? 1 : 0)
                + (fresh[at.X, at.Y - 1, at.Z] == "" || fresh[at.X, at.Y + 1, at.Z] == "" ? 1 : 0)
                + (fresh[at.X, at.Y, at.Z - 1] == "" || fresh[at.X, at.Y, at.Z + 1] == "" ? 1 : 0);
            Assert.True(open >= 2);
        });
        Assert.Equal(fresh.Solid().Count(), worn.Solid().Count());
    }

    // ---- what play changes ----

    /// <summary>Rooms with a door, a secret one, an illusion, and a cell of rock with a room on either side.</summary>
    private static readonly string[] Passages =
    [
        "+--+--+--+--+--+--+--+--+--+--+--+--+",
        "|           |     |                 |",
        "+  +  +  +  +  +  +  +  +  +--+--+  +",
        "|        D        S        |  |  |  |",
        "+--+--+  +--+  +  +--+--+--+  +--+  +",
        "|     |     |     |     I     |     |",
        "+  +  +  +  +--+--+  +  +  +--+--+  +",
        "|                 |                 |",
        "+--+--+--+--+--+--+--+--+--+--+--+--+",
    ];

    private const string PassagesVoxels = Dressed + """
        , "profiles": { "#": { "shape": "solid" }, "=": { "ceiling": 16 }, "^": { "ceiling": 26 }, "s": { "floor": 1 } },
        "cells": ["^^^^........", "^^^^..==..#.", "..==......^^", "ss==......^^"],
        "pieces": [
          { "id": "panel", "piece": "vent", "at": [9, 1], "wall": "east", "height": 6 },
          { "id": "sign", "piece": "lamp", "at": [2, 3], "wall": "south", "height": 6 }
        ]
        """;

    /// <summary>Whether two fields have the same voxels in the columns that <paramref name="where"/> takes.</summary>
    private static bool Same(VoxelField one, VoxelField other, Func<int, int, bool> where)
    {
        AreaBlock columns = other.Columns;
        for (int z = columns.North; z < columns.South; z++)
        {
            for (int x = columns.West; x < columns.East; x++)
            {
                if (where(x, z) && !one.Column(x, z).SequenceEqual(other.Column(x, z)))
                {
                    return false;
                }
            }
        }

        return true;
    }

    [Fact]
    public void WhatIsBuiltAnewAboutAChangeIsAsInTheWholeArea()
    {
        using TempModules scratch = new();
        Place place = Load(scratch, Passages, PassagesVoxels);
        CampaignRunner runner = Start(place.Set);
        Dictionary<string, string> worn = new() { ["steel"] = "lamp" };
        Dictionary<VoxelBlock, uint> slots = [];
        uint Slot(VoxelBlock block) => slots.TryGetValue(block, out uint slot) ? slot : slots[block] = (uint)slots.Count + 1;
        AreaEdge door = new AreaEdge(2, 1, Facing.East).Canonical;
        VoxelPlan Plan(char secret, char illusion, AreaEdge[] jambs, params (string Id, string? Piece)[] shown)
        {
            runner.State.Features.VoxelPieces[place.Area.QualifiedId] = shown.ToDictionary(entry => entry.Id, entry => entry.Piece);
            AreaMap known = AreaMap.Parse([.. Passages.Select(row => row.Replace('S', secret).Replace('I', illusion))], [])!;
            return new VoxelPlan(place.Voxels, known, place.Map, sky: false, jambs.ToDictionary(edge => edge, _ => "steel"), VoxelDressing.Read(runner.Rules, runner.State, place.Area), worn);
        }

        VoxelPlan before = Plan('S', 'I', []);
        Assert.Empty(before.ChangesSince(Plan('S', 'I', []))!);
        (string What, VoxelPlan Plan, int Blocks)[] steps =
        [
            ("a secret is found", Plan('D', 'I', []), 1),
            ("an illusion is seen through", Plan('D', ' ', []), 1),
            ("a door's jambs change", Plan('D', ' ', [door]), 1),
            ("a piece shows another", Plan('D', ' ', [door], ("panel", "lamp")), 1),
            ("one goes and another changes", Plan('D', ' ', [door], ("panel", null), ("sign", "kerb")), 2),
            ("all of it is as at first", Plan('S', 'I', []), 1),
        ];
        foreach ((string what, VoxelPlan after, int blocks) in steps)
        {
            IReadOnlyList<AreaBlock> parts = after.ChangesSince(before)!;
            Assert.True(parts.Count == blocks, $"{what}: {string.Join(", ", parts)}");
            (Func<VoxelPlan, AreaBlock, VoxelField> Of, string Voxels)[] fields =
            [
                ((plan, cells) => plan.Shown(Slot, cells), "shown"),
                ((plan, cells) => plan.Walked(cells), "walked"),
            ];
            foreach ((Func<VoxelPlan, AreaBlock, VoxelField> of, string voxels) in fields)
            {
                VoxelField was = of(before, before.Cells);
                VoxelField now = of(after, after.Cells);
                Assert.True(Same(was, now, (x, z) => !parts.Any(part => part.Columns(Cell).Contains(x, z))), $"{what}: more of what is {voxels} differs");
                Assert.All(parts, part => Assert.True(Same(of(after, part.Grown(after.Around, after.Cells)), now, part.Columns(Cell).Contains), $"{what}: {part} of what is {voxels}"));
                Assert.True(voxels == "walked" || !Same(was, now, (_, _) => true), $"{what}: nothing differs");
            }

            before = after;
        }

        // With something new in two corners as well it is most of the area, which is then built whole.
        Assert.Null(Plan('D', ' ', [door, new AreaEdge(0, 0, Facing.North), new AreaEdge(11, 3, Facing.South)]).ChangesSince(before));
    }

    [Fact]
    public void AChangeLeavesTheCutsAndTheWaysAboutItAsTheyWere()
    {
        Play(
            [.. Dug.Select((row, at) => at == 3 ? "|  |                 S              |  |" : row)],
            Dressed + Rock + Panel,
            stage =>
            {
                CampaignRunner runner = stage.Runner;
                (int, int) Builds() => (stage.Renderer.StaticVoxelBuildCount, stage.Renderer.PartialVoxelBuildCount);
                double[] Hole() => [.. Enumerable.Range(54, 12).Select(column => ShotAt(runner, column, 12))];
                Say(runner, "cut");
                stage.Show();
                double[] hole = Hole();
                Assert.Contains(-Wall, hole);

                // The save says nothing of the outermost cells, which the cut reaches and which never break.
                Assert.All(runner.State.Features.VoxelEdits[stage.Area.QualifiedId].Keys, at => Assert.True(at.Z >= Cell));
                List<(double X, double Y)> way = Walk(runner, 1.6, 1.5, 70, 45);
                Assert.InRange(way[^1].X, 6.4, 6.6);

                Say(runner, "show-lamp");
                stage.Show();
                Assert.Equal((1, 1), Builds());
                Assert.Equal(hole, Hole());
                Assert.Equal(way, Walk(runner, 1.6, 1.5, 70, 45));

                // The secret door found and opened, the way goes on.
                string edge = runner.State.EdgeKey(stage.Area, new AreaEdge(6, 1, Facing.East).Canonical);
                runner.State.FoundSecrets.Add(edge);
                stage.Show();
                Assert.Equal((1, 2), Builds());
                Assert.InRange(Walk(runner, 1.6, 1.5, 70, 45)[^1].X, 6.4, 6.6);
                runner.State.OpenedDoors.Add(edge);
                stage.Show();
                Assert.Equal((1, 2), Builds());
                Assert.True(Walk(runner, 1.6, 1.5, 70, 45)[^1].X > 7.5);
                Assert.Equal(hole, Hole());
            },
            style: "");
    }

    // ---- pieces placed by hand ----

    [Fact]
    public void AScriptHasAWallPieceShowAnotherAndASaveKeepsIt()
    {
        using TempModules scratch = new();
        Place place = Load(scratch, Dug, Dressed + Rock + Panel, style: "");
        CampaignRunner runner = Start(place.Set);
        string Shown(CampaignRunner of) =>
            VoxelDressing.Read(of.Rules, of.State, place.Area)!.Laid.SingleOrDefault(laid => laid.Id == "panel")?.Piece.Id ?? "none";

        Assert.Equal(("panel=vent at 4,1 north", "vent", ""), (Say(runner, "pieces"), Shown(runner), Say(runner, "lamps")));
        Say(runner, "show-lamp");
        Assert.Equal(("panel=lamp at 4,1 north", "lamp", "panel=true"), (Say(runner, "pieces"), Shown(runner), Say(runner, "lamps")));

        List<ModuleDiagnostic> problems = [];
        byte[] saved = Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, place.Set));
        CampaignRunner loaded = Start(place.Set, SaveFile.Read(saved, "save.json", place.Set, problems, problems)!);
        Assert.Empty(problems);
        Assert.Equal(("lamp", "panel=true"), (Shown(loaded), Say(loaded, "lamps")));

        Say(runner, "show-none");
        Assert.Equal(("panel=null at 4,1 north", "none", ""), (Say(runner, "pieces"), Shown(runner), Say(runner, "lamps")));
        Say(runner, "show-written");
        Assert.Equal(("panel=vent at 4,1 north", "vent"), (Say(runner, "pieces"), Shown(runner)));

        Assert.Contains("'nothing' is not a piece of relief-art:hull, which has ", Fails(runner, "wrong-piece"), StringComparison.Ordinal);
        Assert.Contains("The piece 'column' is 36 voxels high, and this wall 40: \"height\" is from 0 to 4.", Fails(runner, "too-high"), StringComparison.Ordinal);
        Assert.Contains("'nobody' is not one of relief-run:hall's voxels.pieces (panel)", Fails(runner, "wrong-id"), StringComparison.Ordinal);
        Assert.Contains("needs \"piece\"", Fails(runner, "no-piece"), StringComparison.Ordinal);
    }

    [Fact]
    public void ASaveWhoseWallPieceIsGoneLoadsWithoutIt()
    {
        using TempModules scratch = new();
        Place place = Load(scratch, Dug, Dressed + Rock + Panel, style: "");
        CampaignRunner runner = Start(place.Set);
        Say(runner, "show-lamp");
        byte[] saved = Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, place.Set));

        using TempModules later = new();
        Place without = Load(later, Dug, Dressed + Rock, style: "");
        List<ModuleDiagnostic> problems = [];
        List<ModuleDiagnostic> warnings = [];
        CampaignState loaded = SaveFile.Read(saved, "save.json", without.Set, problems, warnings)!;
        Assert.Empty(problems);
        Assert.Contains("'panel'", Assert.Single(warnings).Message, StringComparison.Ordinal);
        Assert.Empty(loaded.Features.VoxelPieces);
    }

    [Theory]
    [InlineData("[]", ".voxel_pieces")]
    [InlineData("""{ "relief-run:hall": "lamp" }""", ".voxel_pieces['relief-run:hall']")]
    [InlineData("""{ "relief-run:hall": { "panel": 3 } }""", ".voxel_pieces['relief-run:hall']['panel']")]
    public void ADamagedSaveLoadsWithoutWhatItsWallPiecesShowed(string damaged, string path)
    {
        using TempModules scratch = new();
        Place place = Load(scratch, Dug, Dressed + Rock + Panel, style: "");
        CampaignRunner runner = Start(place.Set);
        Say(runner, "show-lamp");
        JsonNode save = JsonNode.Parse(SaveFile.ToJson(runner.State, place.Set))!;
        JsonNode features = save["sections"]!["features"]!["state"]!;
        Assert.Equal("lamp", features["voxel_pieces"]!["relief-run:hall"]!["panel"]!.GetValue<string>());
        features["voxel_pieces"] = JsonNode.Parse(damaged);

        List<ModuleDiagnostic> problems = [];
        List<ModuleDiagnostic> warnings = [];
        CampaignState loaded = SaveFile.Read(Encoding.UTF8.GetBytes(save.ToJsonString()), "save.json", place.Set, problems, warnings)!;
        Assert.Empty(problems);
        Assert.EndsWith(path, Assert.Single(warnings).JsonPath, StringComparison.Ordinal);
        Assert.Empty(loaded.Features.VoxelPieces);
    }

    [Fact]
    public void TheWallStandsAsThePieceItShowsAndTellsOnceThatItBroke()
    {
        Play(
            Dug,
            Dressed + Rock + Panel,
            stage =>
            {
                // The vent's frame, its middle cut in, and the plain wall beside it.
                CampaignRunner runner = stage.Runner;
                double[] Shots() => [ShotAt(runner, 68, 8), ShotAt(runner, 71, 8), ShotAt(runner, 71, 6), ShotAt(runner, 66, 8)];
                Assert.Equal([1, -3, 1, 0], Shots());
                Say(runner, "show-lamp");
                stage.Show();
                Assert.Equal([0, 0, 2, 0], Shots());
                Say(runner, "show-none");
                stage.Show();
                Assert.Equal([0, 0, 0, 0], Shots());
                Say(runner, "show-written");
                stage.Show();
                Assert.Equal([1, -3, 1, 0], Shots());

                List<PlayFact> Next() => runner.Advance(100, DeterministicRandom.Shared);
                Assert.Empty(Next().OfType<TreasureFact>());
                Say(runner, "hit-panel");
                stage.Show();
                Assert.Single(Next().OfType<TreasureFact>());
                Assert.Equal("panel=vent at 4,1 north broken", Say(runner, "pieces"));
                stage.Show();
                Assert.Empty(Next().OfType<TreasureFact>());
            },
            style: "");
    }

    [Fact]
    public void AWallPieceFitsTheWallItIsOn()
    {
        string Place(string at, string more = "") => Dressed + Rock + $$""", "pieces": [{ "id": "panel", "piece": "vent", "at": {{at}}, "wall": "north"{{more}} }] """;
        Assert.Contains("\"height\" is from 0 to 35", Refused("$[0].voxels.pieces[0].height", Place("[4, 1]", """, "height": 36"""), "", map: Dug), StringComparison.Ordinal);
        Assert.Contains("is no room with straight walls", Refused("$[0].voxels.pieces[0].at", Place("[4, 0]"), "", map: Dug), StringComparison.Ordinal);
        Assert.Contains("has no wall to the east", Refused("$[0].voxels.pieces[0].wall", Place("[4, 1]").Replace("north", "east", StringComparison.Ordinal), "", map: Dug), StringComparison.Ordinal);
        Assert.Contains("there is nothing of it to break", Refused("$[0].voxels.pieces[0].on_break", Place("[4, 1]", """, "on_break": "smashed" """).Replace("vent", "plate", StringComparison.Ordinal), "", map: Dug), StringComparison.Ordinal);
    }

    [Fact]
    public void WhatIsPutUpByHandStandsFreeOfWhatTheRulesLay()
    {
        // Every bay has inserts, a rib stands where the piece goes, and a rail runs across it. The middle of the bay it is in, with that bay's inserts, begins a few columns on.
        const int ToTheMiddle = 10;
        string busy = Hull.Replace("\"every\": 4", "\"every\": 1", StringComparison.Ordinal);
        using TempModules without = new();
        using TempModules with = new();
        Place bare = Load(without, Dug, Dressed + Rock, busy);
        Place place = Load(with, Dug, Dressed + Rock + Panel.Replace("[4, 1]", "[5, 1]", StringComparison.Ordinal).Replace("\"height\": 6", "\"height\": 16", StringComparison.Ordinal), busy);
        VoxelLaid panel = Assert.Single(place.Dressing!.Laid, laid => laid.Id == "panel");
        HashSet<string> InItsBay(Place on) =>
        [
            .. on.Dressing!.Laid
                .Where(laid => laid.Id is null && laid.Wall is not null && laid.Face == panel.Face && laid.Left < panel.Left + panel.Width + ToTheMiddle && panel.Left - ToTheMiddle < laid.Left + laid.Width)
                .Select(laid => laid.Piece.Id),
        ];
        Assert.Superset(new HashSet<string> { "rib", "rail", "lamp" }, InItsBay(bare));
        Assert.Equal(["kerb", "plate", "rail"], InItsBay(place).Order());

        Built built = place.Build();
        for (int up = 0; up < panel.Height; up++)
        {
            for (int across = 0; across < panel.Width; across++)
            {
                bool frame = up == 0 || up == panel.Height - 1 || across == 0 || across == panel.Width - 1;
                for (int outward = 0; outward < 4; outward++)
                {
                    (int x, int y, int z) = panel.Face.At(panel.Left + across, panel.Low + up, outward);
                    Assert.Equal(frame && outward == 0 ? "steel" : "", built[x, y, z]);
                }
            }
        }
    }

    // ---- lights ----

    [Fact]
    public void APiecesLightShinesFromBeforeItAndGoesOutWithIt()
    {
        // The lamp fills columns 70 to 73 and rows 6 and 7, two voxels out of the wall, whose face is 18 voxels south of the
        // map's edge. Its light is at the second column of the upper row.
        string lamp = Panel.Replace("vent", "lamp", StringComparison.Ordinal);
        Play(
            Dug,
            Dressed + Rock + lamp,
            stage =>
            {
                CampaignRunner runner = stage.Runner;
                AreaLight light = Assert.Single(PlaceMeshDomain.ActiveLights(runner, stage.Area));
                Assert.Equal("panel", light.Id);
                Assert.Equal(new Vector3(71.5f, 7.5f, 20.5f) / Cell, light.Position);
                Assert.Equal(Vector3.UnitZ, light.Aim);

                Say(runner, "dim");
                Assert.Equal("panel=false", Say(runner, "lamps"));
                Assert.Empty(PlaceMeshDomain.ActiveLights(runner, stage.Area));
            },
            style: "");
        Play(
            Dug,
            Dressed + Rock + lamp,
            stage =>
            {
                Say(stage.Runner, "hit-panel");
                stage.Show();
                Assert.Equal("panel=false", Say(stage.Runner, "lamps"));
                Assert.Empty(PlaceMeshDomain.ActiveLights(stage.Runner, stage.Area));
            },
            style: "");
    }

    [Fact]
    public void WhatStillStandsOfALampThatWasShotOutGoesDark()
    {
        // The lamp fills columns 70 to 73, rows 6 and 7 and the depths 18 and 19. Its light is at column 71 of row 7.
        string spent = Pieces.Replace("\"angle\": 90", "\"angle\": 90, \"spent\": { \"lamp\": \"dark\" }", StringComparison.Ordinal);
        Play(
            Dug,
            Dressed + Rock + Panel.Replace("vent", "lamp", StringComparison.Ordinal),
            stage =>
            {
                uint[] Lamp() => [.. from y in Enumerable.Range(6, 2) from x in Enumerable.Range(70, 4) from z in Enumerable.Range(18, 2) select stage.Renderer.MaterialAt(x, y, z)];
                uint burning = Assert.Single(Lamp().Distinct());

                Say(stage.Runner, "nick-lamp");
                stage.Show();
                Assert.Equal("panel=true", Say(stage.Runner, "lamps"));
                Assert.Equal((2, 14), (Lamp().Count(voxel => voxel == 0), Lamp().Count(voxel => voxel == burning)));

                Say(stage.Runner, "break-lamp");
                stage.Show();
                Assert.Equal("panel=false", Say(stage.Runner, "lamps"));
                Assert.Equal(4, Lamp().Count(voxel => voxel == 0));
                Assert.DoesNotContain(burning, Lamp());
                Assert.Single(Lamp().Where(voxel => voxel != 0).Distinct());
            },
            style: "",
            pieces: spent);
    }

    [Fact]
    public void ALampKnowsEveryVoxelThatGoesDarkWithIt()
    {
        using TempModules scratch = new();
        Place place = Load(
            scratch,
            Corridor(6),
            style: """ "bands": [{ "id": "strip", "piece": "lamp", "at": 12 }], "inserts": [{ "piece": "lamp", "every": 1, "over": "strip" }]""",
            pieces: Pieces.Replace("\"angle\": 90", "\"angle\": 90, \"spent\": { \"lamp\": \"dark\" }", StringComparison.Ordinal));
        HashSet<(int, int, int)> known = [];
        foreach (VoxelLamp lamp in place.Dressing!.Lamps)
        {
            (List<(int, int, int)> its, List<string> shows) = (place.Dressing.SpentBy(lamp).Select(voxel => voxel.At).ToList(), place.Dressing.SpentBy(lamp).Select(voxel => voxel.Surface).Distinct().ToList());
            Assert.Equal(16, its.Count);
            Assert.Contains(lamp.Voxel, its);
            Assert.Equal(["dark"], shows);
            known.UnionWith(its);
        }

        Assert.Equal(place.Build().Solid(surface => surface == "lamp").Order(), known.Order());
    }

    [Fact]
    public void EveryLampAStyleLaysHasALightWithANameOfItsOwn()
    {
        using TempModules scratch = new();
        Place place = Load(scratch, Rooms(12, 2), style: """ "inserts": [{ "piece": "lamp", "every": 1 }]""");
        Assert.True(place.Dressing!.Lamps.Count > 12);
        Assert.Equal(Of(place, "lamp").Count(), place.Dressing.Lamps.Count);
        Assert.Equal(place.Dressing.Lamps.Count, place.Dressing.Lamps.Select(lamp => lamp.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.All(place.Dressing.Lamps, lamp =>
        {
            // It shines out of its wall into its own cell.
            (int dx, int dy) = Facings.Step(lamp.Wall!.Value.Side);
            Assert.Equal((-dx, 0, -dy), ((int)lamp.Aim.X, (int)lamp.Aim.Y, (int)lamp.Aim.Z));
            Assert.Equal((lamp.Wall.Value.X, lamp.Wall.Value.Y), ((int)(lamp.From.X / Cell), (int)(lamp.From.Z / Cell)));
        });
    }

    [Theory]
    [InlineData("false", "")]
    [InlineData("true", "panel")]
    public void APiecesLightShinesWhileItsGuardHolds(string when, string lit)
    {
        using TempModules scratch = new();
        string guarded = Pieces.Replace("\"kind\": \"spot\"", $"\"when\": \"{when}\", \"kind\": \"spot\"", StringComparison.Ordinal);
        Place place = Load(scratch, Dug, Dressed + Rock + Panel.Replace("vent", "lamp", StringComparison.Ordinal), style: "", pieces: guarded);
        CampaignRunner runner = Start(place.Set);
        Assert.Equal(lit, string.Join(" ", PlaceMeshDomain.ActiveLights(runner, place.Area).Select(light => light.Id)));
    }

    [Fact]
    public void APiecesLampLightsThePlaceBeforeItForTheRulesToo()
    {
        using TempModules scratch = new();
        string lamp = Panel.Replace("vent", "lamp", StringComparison.Ordinal);
        Place place = Load(scratch, Dug, Dressed + Rock + lamp, style: "", area: """, "lighting": { "ambient": "0.1" }""");
        CampaignRunner runner = Start(place.Set);
        Assert.Equal("light", Say(runner, "before-panel"));
        Say(runner, "dim");
        Assert.Equal("dark", Say(runner, "before-panel"));
    }

    // ---- doors ----

    [Theory]
    [InlineData("lift", 0, 27.6, 0)]
    [InlineData("slide", 0, 0, -11.04)]
    [InlineData("swing", 0, 0, 0)]
    public void ADressedDoorMovesAsItsAreaSays(string motion, double east, double up, double south)
    {
        Play(
            Doored,
            Dressed + Rock + $$""", "door_motion": "{{motion}}" """,
            stage =>
            {
                Transform shut = Assert.Single(stage.Bodies.OfType<VoxelBodyCreateRequest>()).Transform;
                stage.Runner.State.OpenedDoors.Add(stage.Runner.State.EdgeKey(stage.Area, Middle));
                stage.Show();
                stage.Renderer.Step(0.05f);
                Transform moving = stage.Bodies.OfType<VoxelBodyPoseRequest>().Last().Transform;
                stage.Renderer.Step(5);
                Transform open = stage.Bodies.OfType<VoxelBodyPoseRequest>().Last().Transform;
                Assert.NotEqual(shut, moving);
                Assert.NotEqual(open, moving);
                if (motion == "swing")
                {
                    // A quarter turn about its hinge, so that its width runs along the corridor.
                    Assert.Equal(1, MathF.Abs(Vector3.Transform(Vector3.UnitX, open.Rotation).X), 3);
                    Assert.Equal(0, Vector3.Transform(Vector3.UnitX, shut.Rotation).X, 3);
                }
                else
                {
                    Assert.Equal(shut.Rotation, open.Rotation);
                    Vector3 way = (open.Translation - shut.Translation) * Cell;
                    Assert.Equal((east, up, south), (Math.Round(way.X, 2), Math.Round(way.Y, 2), Math.Round(way.Z, 2)));
                }
            },
            style: """ "doorway": { "leaf": "leaf" } """);
    }

    [Fact]
    public void ADressedDoorBreaksAsItStood()
    {
        Play(
            Doored,
            Dressed + Rock,
            stage =>
            {
                // Where its voxels are drawn is where they stand once it breaks, but for the gap at its rim.
                CampaignRunner runner = stage.Runner;
                VoxelBodyCreateRequest drawn = Assert.Single(stage.Bodies.OfType<VoxelBodyCreateRequest>());
                Dictionary<(int X, int Y, int Z), uint> seen = [];
                (int wide, int high, int deep) = ((int)drawn.Size.X, (int)drawn.Size.Y, (int)drawn.Size.Z);
                uint[] slots = drawn.MaterialSlots.ToArray();
                for (int i = 0; i < slots.Length; i++)
                {
                    Vector3 middle = new Vector3((i % wide) + 0.5f, (i / wide % high) + 0.5f, (i / wide / high) + 0.5f) * (float)drawn.CellSize;
                    Vector3 at = (drawn.Transform.Translation + Vector3.Transform(middle, drawn.Transform.Rotation)) * Cell;
                    seen.Add(((int)MathF.Floor(at.X), (int)MathF.Floor(at.Y), (int)MathF.Floor(at.Z)), slots[i]);
                }

                Assert.Equal((12, 30, 4), (wide, high, deep));
                AreaVoxels voxels = AreaVoxels.Read(stage.Area, "relief-art:set", 13, 3);
                AreaMap map = runner.Grid.Map(stage.Area);
                VoxelDoorSpec door = Assert.Single(VoxelArchitecture.DoorsOf(voxels, map, map, stage.Area, runner.State));
                (VoxelPiece piece, VoxelStyle style) = VoxelDressing.Read(runner.Rules, stage.Area)!.LeafAt(door.Edge)!.Value;
                VoxelLeaf leaf = new(piece, style, "door", wide, high, 1);
                Dictionary<uint, VoxelBlock> blocks = [];
                foreach ((int x, int y, int z, VoxelBlock block) in leaf.Standing(door, Cell))
                {
                    uint slot = seen[(x, y, z)];
                    Assert.True(slot != 0 && (!blocks.TryGetValue(slot, out VoxelBlock known) || known == block), $"({x}, {y}, {z}) is {block}");
                    blocks[slot] = block;
                }

                Assert.Equal(["door", "lamp"], blocks.Values.Select(block => block.Sides).Order(StringComparer.Ordinal));

                // Shot through at half its height, it stands on below the hole, which goes from room to room. What held bodies
                // back while it was shut goes with the game's next step.
                Say(runner, "hit-door");
                stage.Show();
                runner.Advance(100, DeterministicRandom.Shared);
                Assert.Contains(door.EdgeKey, runner.State.Features.BrokenDoors);
                Vector3 Before(int up) => new(56, up + 0.5f, 24.5f);
                Vector3 Behind(int up) => new(72, up + 0.5f, 24.5f);
                Assert.Null(stage.Shot(Before(15), Behind(15)));
                Assert.Equal(62, stage.Shot(Before(4), Behind(4))!.Value.X, 3);
                Assert.Equal(66, stage.Shot(Behind(4), Before(4))!.Value.X, 3);
            },
            style: """ "doorway": { "leaf": "leaf" } """);
    }

    [Fact]
    public void ALipRunsAlongTheWallsLowerEdgeOverADoor()
    {
        using TempModules scratch = new();
        Built lipped = Load(scratch, Doored, Dressed + Rock, style: """ "doorway": { "lip": "lip" } """).Build();
        using TempModules other = new();
        Built bare = Load(other, Doored, Dressed + Rock, style: "").Build();

        // One voxel out of the wall on either side, right over the door's thirty and as wide as the way.
        IEnumerable<(int X, int Y, int Z)> along = Enumerable.Range(18, 12).SelectMany(z => new[] { (61, 30, z), (66, 30, z) });
        Assert.Equal(along, lipped.Solid().Where(at => bare[at.X, at.Y, at.Z] == ""));
        Assert.All(along, at => Assert.Equal("dark", lipped[at.X, at.Y, at.Z]));
    }

    [Fact]
    public void AShareOfARimIsScorchedInPatches()
    {
        using TempModules scratch = new();
        Place place = Load(scratch, Dug, Rock);
        Dictionary<(int X, int Y, int Z), string?> After(string command)
        {
            CampaignRunner runner = Start(place.Set);
            Say(runner, command);
            return runner.State.Features.VoxelEdits[place.Area.QualifiedId];
        }

        Dictionary<(int X, int Y, int Z), string?> all = After("scorch-all");
        Dictionary<(int X, int Y, int Z), string?> some = After("scorch-some");
        Assert.All(some, edit => Assert.Equal(all[edit.Key], edit.Value));
        Assert.Equal(all.Count(edit => edit.Value is null), some.Count(edit => edit.Value is null));
        (int whole, int patches) = (all.Count(edit => edit.Value == "dark"), some.Count(edit => edit.Value == "dark"));
        Assert.InRange(patches / (double)whole, 0.25, 0.55);

        // Patches, not grains: most scorched voxels have another beside them.
        Assert.True(some.Count(edit => edit.Value == "dark" && (some.GetValueOrDefault((edit.Key.X + 1, edit.Key.Y, edit.Key.Z)) == "dark"
            || some.GetValueOrDefault((edit.Key.X - 1, edit.Key.Y, edit.Key.Z)) == "dark"
            || some.GetValueOrDefault((edit.Key.X, edit.Key.Y + 1, edit.Key.Z)) == "dark"
            || some.GetValueOrDefault((edit.Key.X, edit.Key.Y - 1, edit.Key.Z)) == "dark")) > patches * 0.7);
    }

    // ---- generated areas ----

    /// <summary>Adds a generator to the campaign: a room of five by three cells with lockers, a cable and panels.</summary>
    private static string WithWorks(TempModules scratch, string emitted, string kit = """ "kit": "relief-art:hull", "style": "hull", """)
    {
        (_, _, string run) = Write(scratch, Corridor(4), Dressed);
        scratch.Write("relief-run/works.json", $$"""
            {
              "type": "generator", "id": "works", "size": [7, 5],
              "terrain": { "rock": { "glyph": "#", "solid": true }, "floor": { "glyph": "." } },
              "layers": [
                { "id": "hall", "step": "fill", "terrain": "floor", "where": "cell.x >= 1 and cell.x <= 5 and cell.y >= 1 and cell.y <= 3" },
                { "id": "entry", "step": "place", "feature": "entry", "where": "cell.x == 1 and cell.y == 2" },
                { "id": "east", "step": "place", "feature": "locker", "where": "cell.x == 5 and cell.y == 2" },
                { "id": "north", "step": "place", "feature": "locker", "where": "cell.x == 3 and cell.y == 1" },
                { "id": "free", "step": "place", "feature": "locker", "where": "cell.x == 3 and cell.y == 2" },
                { "id": "cable", "step": "place", "feature": "cable", "where": "cell.x == 4 and cell.y == 2" },
                { "id": "panel", "step": "place", "feature": "panel", "where": "cell.x == 2 and cell.y == 3" },
                { "id": "lost", "step": "place", "feature": "panel", "where": "cell.x == 2 and cell.y == 2" }
              ],
              "emit": {
                "view": "first_person",
                "area": {
                  "name": "Works", "renderer": "voxels",
                  "voxels": {
                    "surfaces": "relief-art:set", {{kit}} "walls": "stone", "floors": "floor", "resolution": 8, "detail": 2, "cell_size": 1, "ceiling": 20, "breakable": true,
                    "prop_shapes": {
                      "locker": [{ "min": [-0.3, -0.375, 0], "max": [0.3, -0.125, 1.5], "surface": "steel" }],
                      "cable": [{ "min": [-0.0625, -0.0625, 0], "max": [0.0625, 0.0625, 0.5], "surface": "dark" }]
                    }
                  }
                },
                "voxels": { {{emitted}} },
                "entries": { "start": "entry" }
              }
            }
            """);
        scratch.Write("relief-run/made.json", """{ "type": "area", "id": "made", "name": "Made", "generate": { "generator": "works", "seed": 5 } }""");
        return run;
    }

    private const string Furnished = """
        "feature_props": { "locker": "locker", "cable": "cable" }, "feature_mounts": { "locker": "wall", "cable": "ceiling" },
        "feature_pieces": { "panel": { "piece": "vent", "height": 6 } }, "feature_breaks": { "locker": "smashed", "panel": "smashed" }
        """;

    [Fact]
    public void AGeneratorStandsPropsAtWallsHangsThemAndPutsPiecesOnWalls()
    {
        using TempModules scratch = new();
        ModuleSet set = ModuleLoader.Load(WithWorks(scratch, Furnished), [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(problem => $"{problem.JsonPath}: {problem.Message}")));
        Definition made = set.Rules!.OfType(DefinitionTypes.Area).Single(area => area.Id == "made");
        JsonElement voxels = made.Json.GetProperty("voxels");
        Assert.Equal(
            [
                """{"shape":"locker","at":[5,2],"turn":1,"on_break":"smashed"}""",
                """{"shape":"locker","at":[3,1],"turn":0,"on_break":"smashed"}""",
                """{"shape":"locker","at":[3,2],"turn":0,"on_break":"smashed"}""",
                """{"shape":"cable","at":[4,2],"turn":0,"anchor":"ceiling"}""",
            ],
            voxels.GetProperty("props").EnumerateArray().Select(prop => JsonSerializer.Serialize(prop)));

        // The second panel stands in the open, where no wall is beside it.
        Assert.Equal(
            ["""{"id":"panel_1","piece":"vent","at":[2,3],"wall":"south","height":6,"on_break":"smashed"}"""],
            voxels.GetProperty("pieces").EnumerateArray().Select(piece => JsonSerializer.Serialize(piece)));

        // A locker's back is drawn to the north, and stands at the wall it was turned to.
        AreaVoxels read = AreaVoxels.Read(made, "relief-art:set", 7, 5);
        Assert.All(VoxelArchitecture.PlacesOf(read, read.Props[0]), at => Assert.InRange(at.X, (5 * Cell) + 10, (6 * Cell) - 3));
        Assert.All(VoxelArchitecture.PlacesOf(read, read.Props[1]), at => Assert.InRange(at.Z, Cell + 2, Cell + 5));
        Assert.Contains(VoxelDressing.Read(set.Rules, made)!.Laid, laid => laid.Id == "panel_1");
        Assert.Contains(VoxelDressing.Read(set.Rules, made)!.Laid, laid => laid.Piece.Id == "rib");
    }

    [Theory]
    [InlineData(""" "feature_props": { "locker": "barrel" } """, "feature_props.locker", "'barrel' is not one of emit.area.voxels.prop_shapes (cable, locker).")]
    [InlineData(""" "feature_mounts": { "locker": "wall" } """, "feature_mounts.locker", "feature_props has none for 'locker'")]
    [InlineData(""" "feature_pieces": { "panel": { "piece": "door" } } """, "feature_pieces.panel.piece", "'door' is not a piece of relief-art:hull")]
    [InlineData(""" "feature_breaks": { "panel": "smashed" } """, "feature_breaks.panel", "Neither feature_props nor feature_pieces has anything for 'panel'")]
    [InlineData(""" "feature_pieces": { "panel": { "piece": "vent" } } """, "feature_pieces", "Name the kit in emit.area.voxels.kit.", "")]
    public void AGeneratorsMistakeNamesItsPlace(string emitted, string path, string says, string? kit = null)
    {
        using TempModules scratch = new();
        string run = kit is null ? WithWorks(scratch, emitted) : WithWorks(scratch, emitted, kit);
        ModuleDiagnostic problem = Assert.Single(ModuleLoader.Load(run, [scratch.Root]).Diagnostics, problem => problem.Rule == "generator.emit");
        Assert.Equal($"$.emit.voxels.{path}", problem.JsonPath);
        Assert.Contains(says, problem.Message, StringComparison.Ordinal);
    }

    // ---- mistakes ----

    /// <summary>Each case's own piece, "odd", drawn in one mark, and the style or the area that uses it.</summary>
    [Theory]
    [InlineData("pieces.odd.legend['o'][0]", "isn't below", """ "rows": ["o"], "legend": { "o": [{ "from": 1, "to": 1 }] } """)]
    [InlineData("pieces.odd.rows[1]", "as long as its first, 2", """ "rows": ["oo", "o"], "legend": { "o": [{ "from": 0, "to": 1 }] } """)]
    [InlineData("pieces.odd.rows[0]", "'x' is not in the piece's legend", """ "rows": ["ox"], "legend": { "o": [{ "from": 0, "to": 1 }] } """)]
    [InlineData("pieces.odd.legend['oo']", "keyed by the one character", """ "rows": ["o"], "legend": { "o": [{ "from": 0, "to": 1 }], "oo": [] } """)]
    [InlineData("pieces.odd.repeat.columns", "from 0 to 1, not [0, 2]", """ "rows": ["oo"], "legend": { "o": [{ "from": 0, "to": 1 }] }, "repeat": { "columns": [0, 2] } """)]
    [InlineData("pieces.odd.size[1]", "Only repeating rows", """ "rows": ["oo"], "legend": { "o": [{ "from": 0, "to": 1 }] }, "repeat": { "columns": [0, 1] }, "size": [6, 3] """)]
    [InlineData("pieces.odd.light.at", "lies outside the piece", """ "rows": ["oo"], "legend": { "o": [{ "from": 0, "to": 1 }] }, "light": { "at": [2, 0] } """)]
    [InlineData("pieces.odd.light.spent.tube", "made of 'tube'. It has steel", """ "rows": ["oo"], "legend": { "o": [{ "from": 0, "to": 1, "surface": "steel" }] }, "light": { "spent": { "tube": "dark" } } """)]
    [InlineData("pieces.odd.legend['o'][0].surface", "'copper' is neither one of the kit's materials", """ "rows": ["o"], "legend": { "o": [{ "from": 0, "to": 1, "surface": "copper" }] } """)]
    [InlineData("styles.hull.rib", "'nothing' is not a piece", null, """ "rib": "nothing" """)]
    [InlineData("styles.hull.rib", "Give it \"repeat\"", null, """ "rib": "kerb" """)]
    [InlineData("styles.hull.panels[0].piece", "needs \"repeat\" with both", null, """ "panels": [{ "piece": "rib" }] """)]
    [InlineData("styles.hull.panels[0].over", "not a band of this style, which has kerb", null, """ "bands": [{ "id": "kerb", "piece": "kerb" }], "panels": [{ "piece": "plate", "over": "rail" }] """)]
    [InlineData("styles.hull.bands[1].id", "Another band", null, """ "bands": [{ "id": "kerb", "piece": "kerb" }, { "id": "kerb", "piece": "rail", "at": 9 }] """)]
    [InlineData("styles.hull.inserts[0].every", "above 0", null, """ "inserts": [{ "piece": "vent", "every": 0 }] """)]
    [InlineData("styles.hull.inserts[0].piece", "a bay of 0.25 cells is never wider than 2", null, """ "bay": 0.25, "rib": "rib", "inserts": [{ "piece": "vent", "every": 2 }] """)]
    [InlineData("styles.hull.doorway.frame", "A frame grows with the opening", null, """ "doorway": { "frame": "kerb" } """)]
    [InlineData("styles.hull.doorway.frame", "so they stay blank there", null, """ "doorway": { "frame": "plate" } """)]
    [InlineData("styles.hull.floor.tiles['f'][0].piece", "16 by 16 voxels, and 'kerb' is 4 by 2", null, """ "floor": { "rows": ["f"], "tiles": { "f": [{ "piece": "kerb" }] } } """)]
    public void AKitsMistakesNameTheirPlace(string path, string says, string? odd, string style = "") =>
        Assert.Contains(says, Refused($"$[2].{path}", style: style, pieces: odd is null ? Pieces : $"{Pieces}, \"odd\": {{ {odd} }}"), StringComparison.Ordinal);

    /// <summary>A kit's piece that the area is too low, too thin or too narrow for.</summary>
    [Theory]
    [InlineData("style", "'crypt' is not a style of relief-art:hull, which has hull", "", """, "kit": "relief-art:hull", "style": "crypt" """)]
    [InlineData("style", "sees from 5 away", """ "rib": "far" """)]
    [InlineData("style", "is cut 12 voxels into the wall", """ "inserts": [{ "piece": "deep", "every": 2 }] """)]
    [InlineData("style", "is 4 by 1 voxels, and doors here are 12 by 30", """ "doorway": { "leaf": "small" } """)]
    [InlineData("style", "takes it into a wall only 2 thick", """ "doorway": { "leaf": "thick" } """, Dressed + """, "door_motion": "slide" """)]
    [InlineData("style", "hangs 14 voxels down over the cell [0, 0], to 26 above its floor, and whoever stands there sees from 25.6", """ "ceiling": { "rows": ["h"], "tiles": { "h": [{ "piece": "hung" }] } } """)]
    [InlineData("style", "stands 3 voxels up, and feet go through", """ "floor": { "rows": ["h"], "tiles": { "h": [{ "piece": "step" }] } } """)]
    public void AnAreaSaysWhichPieceItHasNoRoomFor(string path, string says, string style, string voxels = Dressed)
    {
        string tile = string.Join(", ", Enumerable.Repeat("\"oooooooooooooooo\"", 16));
        string pieces = Pieces + $$"""
            , "far": { "rows": ["oooo"], "legend": { "o": [{ "from": 0, "to": 5 }] }, "repeat": { "rows": [0, 0] } },
            "small": { "rows": ["oooo"], "legend": { "o": [{ "from": 0, "to": 1 }] } },
            "deep": { "rows": ["oo"], "legend": { "o": [{ "from": -12, "to": 0 }] } },
            "thick": { "rows": ["oo"], "legend": { "o": [{ "from": 0, "to": 2 }] }, "repeat": { "columns": [0, 1], "rows": [0, 0] } },
            "hung": { "rows": [{{tile}}], "legend": { "o": [{ "from": 0, "to": 14 }] } },
            "step": { "rows": [{{tile}}], "legend": { "o": [{ "from": 0, "to": 3 }] } }
            """;
        Assert.Contains(says, Refused($"$[0].voxels.{path}", voxels, style, pieces, ["+--+--+--+--+", "|     D     |", "+--+--+--+--+"]), StringComparison.Ordinal);
    }

    /// <summary>Changes the kit's own fields in the module that has been written.</summary>
    private static void EditKit(TempModules scratch, string was, string now)
    {
        string art = Path.Combine(scratch.Root, "relief-art", "art.json");
        string written = File.ReadAllText(art);
        Assert.Contains(was, written, StringComparison.Ordinal);
        File.WriteAllText(art, written.Replace(was, now, StringComparison.Ordinal));
    }

    [Fact]
    public void AnAreaIsAsFineAsItsKitIsDrawn()
    {
        using TempModules scratch = new();
        (_, _, string run) = Write(scratch, Corridor(4), Dressed);
        EditKit(scratch, "\"resolution\": 16,", "\"resolution\": 12,");
        ModuleDiagnostic problem = Assert.Single(ModuleLoader.Load(run, [scratch.Root]).Diagnostics);
        Assert.Equal("$[0].voxels.kit", problem.JsonPath);
        Assert.Contains("drawn at 12 voxels to a cell, and this area has 16", problem.Message, StringComparison.Ordinal);
    }

    /// <summary>A placed piece on a wall without a style is made of what the kit itself names.</summary>
    [Fact]
    public void APieceOnABareWallWearsTheKitsOwnMaterials()
    {
        using TempModules scratch = new();
        (_, _, string run) = Write(scratch, Corridor(4), """, "kit": "relief-art:hull", "pieces": [{ "id": "panel", "piece": "kerb", "at": [1, 0], "wall": "north" }] """, pieces: Pieces.Replace("\"dark\"", "\"soot\"", StringComparison.Ordinal));
        EditKit(scratch, "\"resolution\": 16,", "\"resolution\": 16, \"materials\": { \"soot\": \"dark\" },");
        ModuleSet set = ModuleLoader.Load(run, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(problem => $"{problem.JsonPath}: {problem.Message}")));
        VoxelLaid laid = Assert.Single(VoxelDressing.Read(set.Rules!, set.Rules!.OfType(DefinitionTypes.Area).Single())!.Laid);
        Assert.Equal("dark", laid.Surface("soot"));
    }

    // ---- who meets it ----

    /// <summary>The campaign in the Engine's test host, its area shown as the game shows it.</summary>
    private sealed record Stage(CampaignRunner Runner, ModuleSet Set, VoxelAreaRenderer Renderer, List<object> Bodies)
    {
        public Definition Area => Runner.State.Area;

        public void Show() => Renderer.Show(
            GameAreaScene.Create(Runner.Rules, Set, Runner, Area, AreaViewMode.FirstPerson, false, Runner.Lighting.EvaluateLighting(Area)),
            new SceneFacts([], []));

        /// <summary>The same place from a save of it.</summary>
        public Stage Loaded()
        {
            List<ModuleDiagnostic> problems = [];
            byte[] saved = Encoding.UTF8.GetBytes(SaveFile.ToJson(Runner.State, Set));
            Stage loaded = this with
            {
                Runner = new CampaignRunner(Set.Rules!, SaveFile.Read(saved, "save.json", Set, problems, problems)!) { HostFillsVoxels = true, SpatialBackend = Runner.SpatialBackend },
            };
            Assert.Empty(problems);
            loaded.Show();
            return loaded;
        }

        /// <summary>What a shot from one place to another, in voxels, meets; null when it meets nothing.</summary>
        public Vector3? Shot(Vector3 from, Vector3 to)
        {
            static SpatialVec3 InCells(Vector3 at) => new(at.X / Cell, at.Y / Cell, at.Z / Cell);
            SpatialSegmentHit hit = Runner.VoxelSession(Area)!.CastSegment(InCells(from), InCells(to));
            return hit.Hit ? new Vector3((float)hit.Point.X, (float)hit.Point.Y, (float)hit.Point.Z) * Cell : null;
        }
    }

    /// <summary>Starts the campaign and shows its area. The stage keeps what is asked of the Engine's voxel bodies.</summary>
    private static void Play(string[] map, string voxels, Action<Stage> play, string style = Hull, string pieces = Pieces)
    {
        using TempModules scratch = new();
        (string rules, string art, string run) = Write(scratch, map, voxels, style, pieces);
        List<string> containers = [EngineContentTests.Pack(rules, scratch), EngineContentTests.Pack(art, scratch), EngineContentTests.Pack(run, scratch)];
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            Assert.True(new TalesDebugModule(session, engine, () => { }).Start("relief-run", "5").Succeeded);
            CampaignRunner runner = session.Runner!;
            runner.DisposeSpatial();
            runner.SpatialBackend = new EngineSpatialBackend(engine.Spatial);
            using SceneArt pictures = new(engine, library);
            List<object> asked = [];
            object bodies = Relay.Of(engine.VoxelBodies, (_, arguments) =>
            {
                asked.AddRange(arguments.OfType<object>());
                return null;
            });
            IEngineContext watched = Relay.Of(engine, (method, _) => method.Name == "get_VoxelBodies" ? bodies : null);
            using VoxelAreaRenderer renderer = new(new SceneServices(watched, new SceneIds(), pictures));
            Stage stage = new(runner, session.Set!, renderer, asked);
            stage.Show();
            play(stage);
            renderer.Leave();
            runner.DisposeSpatial();
        });
    }

    /// <summary>What a command of the campaign's script says.</summary>
    private static string Say(CampaignRunner runner, string command)
    {
        List<PlayFact> facts = runner.Execute(command, DeterministicRandom.Shared);
        Assert.DoesNotContain(facts, fact => fact is ScriptFailedFact or RefusedFact);
        return string.Join("\n", facts.OfType<ScriptSaidFact>().Select(said => said.Text));
    }

    /// <summary>Why a command of the campaign's script fails.</summary>
    private static string Fails(CampaignRunner runner, string command) =>
        Assert.Single(runner.Execute(command, DeterministicRandom.Shared).OfType<ScriptFailedFact>()).Reason;

    private static CampaignRunner Start(ModuleSet set, CampaignState? saved = null)
    {
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, saved ?? CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 3));
        if (saved is null)
        {
            runner.Begin(DeterministicRandom.Shared);
        }

        return runner;
    }

    /// <summary>Walks from a point for a while, its heading in degrees from the north, and gives the way it took.</summary>
    private static List<(double X, double Y)> Walk(CampaignRunner runner, double x, double y, double yaw, int steps)
    {
        ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
        (pose.X, pose.Y, pose.Z, pose.Yaw) = (x, y, 0, yaw);
        runner.Execute("hold forward", DeterministicRandom.Shared);
        List<(double X, double Y)> way = [];
        for (int i = 0; i < steps; i++)
        {
            runner.Advance(50, DeterministicRandom.Shared);
            way.Add((pose.X, pose.Y));
        }

        runner.Execute("release forward", DeterministicRandom.Shared);
        for (int i = 0; i < 6; i++)
        {
            runner.Advance(50, DeterministicRandom.Shared);
        }

        return way;
    }

    /// <summary>Where a shot at the northern wall from the middle of the second row of cells meets it, in voxels before the wall's face.</summary>
    private static double ShotAt(CampaignRunner runner, double column, double up)
    {
        SpatialVec3 muzzle = new((column + 0.5) / Cell, (up + 0.5) / Cell, 1.5);
        SpatialSegmentHit hit = runner.VoxelSession(runner.State.Area)!.CastSegment(muzzle, muzzle with { Z = 0 });
        return hit.Hit ? (hit.Point.Z * Cell) - Cell - Wall : double.NegativeInfinity;
    }

    [Fact]
    public void BodiesPassReliefAsIfItWereNotThereAndShotsMeetIt()
    {
        // Ribs four voxels out at every cell, and the plates between them grooved. A body is five and a half wide to a side.
        const string Ribbed = """ "bay": 1, "rib": "rib", "panels": [{ "piece": "plate" }]""";
        List<(double X, double Y)>[] plain = [];
        List<(double X, double Y)>[] dressed = [];
        List<(double X, double Y)>[] Walks(Stage stage)
        {
            // Pressed against the northern wall, then the southern, then the northern once a hole is shot in it.
            CampaignRunner runner = stage.Runner;
            List<(double X, double Y)> north = Walk(runner, 1.6, 1.5, 70, 45);
            List<(double X, double Y)> south = Walk(runner, 1.6, 1.5, 110, 45);
            Say(runner, "cut");
            stage.Show();
            return [north, south, Walk(runner, 1.6, 1.5, 70, 45)];
        }

        Play(Dug, Rock, stage => plain = Walks(stage));
        Play(
            Dug,
            Dressed + Rock,
            stage =>
            {
                CampaignRunner runner = stage.Runner;
                Definition area = stage.Area;
                VoxelDressing dressing = VoxelDressing.Read(runner.Rules, area)!;
                List<int> ribs = [.. dressing.Laid.Where(laid => laid.Piece.Id == "rib" && laid.Wall!.Side == Facing.North).Select(laid => laid.Face.At(laid.Left + 1, 0, 0).X)];
                Assert.True(ribs.Count >= 8);
                int groove = Enumerable.Range(0, 13 * Cell).First(x => dressing.Laid.Any(laid => laid.Piece.Id == "plate" && laid.Wall!.Side == Facing.North && laid.Face.At(laid.Left + laid.Width - 1, 0, 0).X == x));
                Assert.All(ribs, rib => Assert.Equal(4, ShotAt(runner, rib, 12), 3));
                Assert.Equal(-1, ShotAt(runner, groove, 12), 3);
                Assert.Equal(0, ShotAt(runner, groove - 1, 12), 3);

                dressed = Walks(stage);

                // Rib and wall alike are gone where the hole is, down to the rock of the outermost cells.
                int hit = ribs.MinBy(rib => Math.Abs(rib - (4 * Cell)));
                Assert.Equal(-Wall, ShotAt(runner, hit, 12), 3);
                Assert.Equal(4, ShotAt(runner, ribs.Max(), 12), 3);
            },
            Ribbed);

        for (int i = 0; i < plain.Length; i++)
        {
            Assert.True(plain[i][^1].X > 6, $"walk {i} came only to {plain[i][^1]}");
            Assert.Equal(plain[i], dressed[i]);
        }

        // It went by within its own radius of the ribs' faces, so they did stand in its way.
        Assert.Contains(dressed[0], at => at.Y < ((Cell + Wall + 4) / (double)Cell) + 0.33);
    }

    [Fact]
    public void ReliefStaysOutOfABodysWayWhateverIsPaintedOnIt()
    {
        // Ribs four voxels out, of which a scorch blackens the ends about its hole; a lamp two out that goes dark when it is shot;
        // and a piece of wall with a rib on it that a script takes and sets again.
        const string Ribbed = """ "bay": 1, "rib": "rib" """;
        string spent = Pieces.Replace("\"angle\": 90", "\"angle\": 90, \"spent\": { \"lamp\": \"dark\" }", StringComparison.Ordinal);
        (string Command, int Column, int Up, double Out)[] marks =
        [
            ("scorch-rib", 48, 21, 4),
            ("break-lamp", 72, 6, 2),
            ("open-wall", 110, 12, -Wall),
            ("close-wall", 110, 12, 4),
        ];
        List<List<(double X, double Y)>> Walks(Stage stage, Action<Stage, int> look)
        {
            List<List<(double X, double Y)>> walks = [Walk(stage.Runner, 1.6, 1.5, 70, 45)];
            for (int i = 0; i < marks.Length; i++)
            {
                Say(stage.Runner, marks[i].Command);
                stage.Show();
                look(stage, i);
                walks.Add(Walk(stage.Runner, 1.6, 1.5, 70, 45));
            }

            Stage loaded = stage.Loaded();
            Assert.All([0, 1, 3], mark => look(loaded, mark));
            walks.Add(Walk(loaded.Runner, 1.6, 1.5, 70, 45));
            loaded.Renderer.Leave();
            loaded.Runner.DisposeSpatial();
            return walks;
        }

        List<List<(double X, double Y)>> plain = [];
        List<List<(double X, double Y)>> dressed = [];
        Play(Dug, Rock, stage => plain = Walks(stage, (_, _) => { }));
        Play(
            Dug,
            Dressed + Rock + Panel.Replace("vent", "lamp", StringComparison.Ordinal),
            stage =>
            {
                uint dark = 0;
                dressed = Walks(stage, (now, i) =>
                {
                    // What the mark left is still there for a shot, and dark.
                    (string command, int column, int up, double stands) = marks[i];
                    Assert.Equal(stands, ShotAt(now.Runner, column, up), 3);
                    if (command != "open-wall")
                    {
                        uint shows = now.Renderer.MaterialAt(column, up, Cell + Wall + (int)stands - 1);
                        dark = dark == 0 ? shows : dark;
                        Assert.True(now.Runner != stage.Runner || shows == dark, $"{command}: {shows}, not {dark}");
                    }
                });
            },
            Ribbed,
            spent);

        Assert.All(plain, way => Assert.True(way[^1].X > 6, $"came only to {way[^1]}"));
        Assert.Equal(plain, dressed);
    }
}
