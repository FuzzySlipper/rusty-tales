using System.Globalization;
using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Scene;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;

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
        "frame": {
          "rows": ["FFF", "F F"], "legend": { "F": [{ "from": 0, "to": 2, "surface": "steel" }] },
          "repeat": { "columns": [1, 1], "rows": [1, 1] }
        },
        "lip": { "rows": ["l"], "legend": { "l": [{ "from": 0, "to": 1, "surface": "dark" }] } },
        "leaf": { "rows": ["DDb", "DDD"], "legend": { "D": [{ "from": 0, "to": 1 , "surface": "main" }], "b": [{ "from": 0, "to": 1, "surface": "lamp" }] }, "repeat": { "columns": [0, 0], "rows": [1, 1] } }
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
            for (int z = 0; z < Field.Depth; z++)
            {
                for (int x = 0; x < Field.Width; x++)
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
            command("cut", () => { op({ op: "carve_voxels", pos: { x: 4.0, y: 1.125, z: 0.75 }, radius_voxels: 5, preserve_floor: true }); });
            command("dim", () => { op({ op: "set_light", id: lights()[0]!.id, on: false }); });
            command("lamps", () => { say(lights().map((l) => `${l.id}=${l.on}`).join(" ")); });
            """;
        scratch.Write("relief-run/scripts/run.ts", script);
        scratch.Write("relief-run/scripts/out/run.js", script.Replace("]!.", "].", StringComparison.Ordinal));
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
            VoxelDressing.Read(set.Rules, hall, written));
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
        for (int x = 0; x < built.Field.Width; x++)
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

    // ---- mistakes ----

    [Fact]
    public void AKitsMistakesNameTheirPlace()
    {
        Assert.Contains("'nothing' is not a piece", Refused("$[2].styles.hull.rib", style: """ "rib": "nothing" """), StringComparison.Ordinal);
    }

    // ---- who meets it ----

    /// <summary>Starts the campaign in the Engine's test host and shows its area, as the game does.</summary>
    private static void Play(string[] map, string voxels, Action<IEngineContext, CampaignRunner, Action> play, string style = Hull, string pieces = Pieces)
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
            using VoxelAreaRenderer renderer = new(new SceneServices(engine, new SceneIds(), pictures));
            void Show()
            {
                Definition area = runner.State.Area;
                renderer.Show(
                    GameAreaScene.Create(runner.Rules, session.Set!, runner, area, AreaViewMode.FirstPerson, false, runner.Lighting.EvaluateLighting(area)),
                    new SceneFacts([], []));
            }

            Show();
            play(engine, runner, Show);
            renderer.Leave();
            runner.DisposeSpatial();
        });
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
        // The outermost cells never break, so the corridor lies within a ring of rock.
        string[] map =
        [
            "+--+--+--+--+--+--+--+--+--+--+--+--+--+",
            "|  |  |  |  |  |  |  |  |  |  |  |  |  |",
            "+--+--+--+--+--+--+--+--+--+--+--+--+--+",
            "|  |                                |  |",
            "+--+--+--+--+--+--+--+--+--+--+--+--+--+",
            "|  |  |  |  |  |  |  |  |  |  |  |  |  |",
            "+--+--+--+--+--+--+--+--+--+--+--+--+--+",
        ];
        const string Rock = """, "profiles": { "#": { "shape": "solid" } }, "cells": ["#############", "#...........#", "#############"] """;
        const string Ribbed = """ "bay": 1, "rib": "rib", "panels": [{ "piece": "plate" }]""";
        List<(double X, double Y)>[] plain = [];
        List<(double X, double Y)>[] dressed = [];
        List<(double X, double Y)>[] Walks(CampaignRunner runner, Action show)
        {
            // Pressed against the northern wall, then the southern, then the northern once a hole is shot in it.
            List<(double X, double Y)> north = Walk(runner, 1.6, 1.5, 70, 45);
            List<(double X, double Y)> south = Walk(runner, 1.6, 1.5, 110, 45);
            runner.Execute("cut", DeterministicRandom.Shared);
            show();
            return [north, south, Walk(runner, 1.6, 1.5, 70, 45)];
        }

        Play(map, Rock, (_, runner, show) => plain = Walks(runner, show));
        Play(
            map,
            Dressed + Rock,
            (_, runner, show) =>
            {
                Definition area = runner.State.Area;
                VoxelDressing dressing = VoxelDressing.Read(runner.Rules, area, runner.Grid.Map(area))!;
                List<int> ribs = [.. dressing.Laid.Where(laid => laid.Piece.Id == "rib" && laid.Wall!.Side == Facing.North).Select(laid => laid.Face.At(laid.Left + 1, 0, 0).X)];
                Assert.True(ribs.Count >= 8);
                int groove = Enumerable.Range(0, 13 * Cell).First(x => dressing.Laid.Any(laid => laid.Piece.Id == "plate" && laid.Wall!.Side == Facing.North && laid.Face.At(laid.Left + laid.Width - 1, 0, 0).X == x));
                Assert.All(ribs, rib => Assert.Equal(4, ShotAt(runner, rib, 12), 3));
                Assert.Equal(-1, ShotAt(runner, groove, 12), 3);
                Assert.Equal(0, ShotAt(runner, groove - 1, 12), 3);

                dressed = Walks(runner, show);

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
}
