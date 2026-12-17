using System.IO.Compression;
using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Domains;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

public sealed class ActorSchedulesPatrolsAndContactTests
{
    internal static byte[] SolidPng(int width, int height, byte r, byte g, byte b)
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

    private static string WriteFixtureRuleset(string root)
    {
        string rulesDir = Path.Combine(root, "watch-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            {
              "format": 1,
              "id": "watch-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Town Watch Fixture Rules",
              "requires": [],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), """
            [
              { "type": "attribute", "id": "grit", "name": "Grit", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "vitality", "name": "Vitality", "from_levels": true },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "class", "id": "scout", "name": "Scout", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["grit"], "attribute_roll": "3d6", "assignment": "in-order" }
            ]
            """);
        return rulesDir;
    }

    private static string WriteFixtureArt(string root)
    {
        string artDir = Path.Combine(root, "watch-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            {
              "format": 1,
              "id": "watch-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Town Watch Fixture Art",
              "requires": [],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllBytes(Path.Combine(artDir, "awake.png"), SolidPng(16, 16, 60, 140, 220));
        File.WriteAllBytes(Path.Combine(artDir, "asleep.png"), SolidPng(16, 16, 110, 90, 160));
        File.WriteAllBytes(Path.Combine(artDir, "guard.png"), SolidPng(16, 16, 200, 60, 60));
        File.WriteAllBytes(Path.Combine(artDir, "tiles.png"), SolidPng(32, 16, 70, 130, 80));
        File.WriteAllText(Path.Combine(artDir, "assets.json"), """
            [
              { "type": "asset", "id": "awake_sheet", "media": "sheet", "file": "awake.png", "frame_size": [16, 16], "faces": "right", "height": 1 },
              { "type": "asset", "id": "asleep_sheet", "media": "sheet", "file": "asleep.png", "frame_size": [16, 16], "faces": "right", "height": 1 },
              { "type": "asset", "id": "guard_sheet", "media": "sheet", "file": "guard.png", "frame_size": [16, 16], "faces": "right", "height": 1 },
              { "type": "asset", "id": "tile_sheet", "media": "sheet", "file": "tiles.png", "frame_size": [16, 16] }
            ]
            """);
        return artDir;
    }

    private static string ScoutNpcJson(string id, string name) => $$"""
        {
          "type": "npc",
          "id": "{{id}}",
          "character": {
            "name": "{{name}}",
            "creation": "watch-rules:standard",
            "levels": [{ "class": "watch-rules:scout", "gain": 20 }],
            "experience": 0,
            "attributes": { "grit": 12 },
            "tracks": { "vitality": { "current": 20, "max": 20 } },
            "balances": {},
            "equipment": [],
            "pack": [],
            "conditions": []
          }
        }
        """;

    private static ModuleSet LoadValid(string campaignDir, params string[] searchRoots)
    {
        ModuleSet set = ModuleLoader.Load(campaignDir, searchRoots);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => d.ToString())));
        return set;
    }

    private static CampaignRunner StartCampaign(ModuleSet set, ulong seed = 42)
    {
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    [Fact]
    public void ActorSchedules_SnapOnAreaEnter_WalkOnLiveTransition_AndOverrideSpriteEventAndPresence()
    {
        using TempModules scratch = new();
        WriteFixtureRuleset(scratch.Root);
        WriteFixtureArt(scratch.Root);
        string campDir = Path.Combine(scratch.Root, "schedule-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "schedule-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Schedule Fixture",
              "requires": [{ "id": "watch-rules", "version": "^0.1.0" }, { "id": "watch-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), $$"""
            [
              { "type": "variable", "id": "phase", "value_type": "text", "initial": "'day'" },
              {{ScoutNpcJson("scout", "Scout")}},
              {
                "type": "tileset",
                "id": "town_tiles",
                "name": "Town Tiles",
                "sheet": "watch-art:tile_sheet",
                "tiles": {
                  ".": { "name": "Cobble", "passable": true, "tile": 0 },
                  "#": { "name": "Wall", "passable": false, "blocks_sight": true, "tile": 1 }
                }
              },
              { "type": "event", "id": "baker_day", "kind": "text", "text": "Fresh loaves at the shop!" },
              { "type": "event", "id": "baker_dusk", "kind": "text", "text": "A pint at the tavern after sunset." },
              { "type": "event", "id": "baker_night", "kind": "text", "text": "Zzz... come back at dawn." },
              { "type": "event", "id": "cart_talk", "kind": "text", "text": "Your handcart waits where you left it." },
              { "type": "event", "id": "park_cart", "kind": "move_actor", "actor": "cart", "area": "town", "at": [5, 3] },
              { "type": "event", "id": "go_road", "kind": "teleport", "area": "road", "entry": "start" },
              { "type": "event", "id": "go_town", "kind": "teleport", "area": "town", "entry": "start" },
              {
                "type": "area",
                "id": "town",
                "name": "Clockwork Town",
                "view": "overhead",
                "tilemap": {
                  "tileset": "town_tiles",
                  "layers": [
                    [
                      "#######",
                      "#.....#",
                      "#.....#",
                      "#.....#",
                      "#######"
                    ]
                  ]
                },
                "actors": [
                  {
                    "id": "baker",
                    "name": "Baker",
                    "at": [1, 1],
                    "sprite": "watch-art:awake_sheet",
                    "movement": "still",
                    "event": "baker_day",
                    "schedule": [
                      {
                        "when": "campaign.var.phase == 'away'",
                        "present": false
                      },
                      {
                        "when": "campaign.var.phase == 'night'",
                        "at": [5, 1],
                        "movement": "still",
                        "sprite": "watch-art:asleep_sheet",
                        "event": "baker_night"
                      },
                      {
                        "when": "campaign.var.phase == 'dusk'",
                        "at": [3, 2],
                        "movement": "wander",
                        "radius": 1,
                        "event": "baker_dusk"
                      }
                    ]
                  },
                  {
                    "id": "cart",
                    "name": "Handcart",
                    "at": [1, 3],
                    "sprite": "watch-art:guard_sheet",
                    "movement": "still",
                    "event": "cart_talk"
                  }
                ],
                "entries": { "start": { "at": [1, 2], "facing": "north" } }
              },
              {
                "type": "area",
                "id": "road",
                "name": "Town Road",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "clockwork",
                "name": "Clockwork",
                "start": { "area": "town", "entry": "start" },
                "party": { "min": 1, "max": 2 },
                "starting_party": ["scout"],
                "actions": [
                  { "id": "leave_town", "label": "Leave Town", "event": "go_road" },
                  { "id": "enter_town", "label": "Enter Town", "event": "go_town" },
                  { "id": "park", "label": "Park Cart", "event": "park_cart" }
                ]
              }
            ]
            """);

        ModuleSet set = LoadValid(campDir, scratch.Root);
        CampaignRunner runner = StartCampaign(set, seed: 7);

        // 1. Day slot: Baker starts at [1, 1] with awake_sheet and baker_day
        ActiveActor dayBaker = runner.Actors.InArea().Single(a => a.Id == "baker");
        Assert.Equal((1, 1), (dayBaker.X, dayBaker.Y));
        Assert.Equal("awake_sheet", dayBaker.Sprite.Id);
        Assert.Contains(runner.Execute("talk baker", DeterministicRandom.Shared).OfType<TextFact>(), t => t.Text.Contains("Fresh loaves"));

        // Park non-scheduled handcart at [5, 3]
        runner.Execute("act park", DeterministicRandom.Shared);
        Assert.Equal((5, 3), (runner.Actors.InArea().Single(a => a.Id == "cart").X, runner.Actors.InArea().Single(a => a.Id == "cart").Y));

        // 2. Live transition to night while party is in town: sprite & event flip immediately,
        // and Baker walks 1 cell per party step from [1, 1] -> [5, 1] (4 steps)!
        runner.State.Variables["phase"] = Value.Of("night");
        ActiveActor nightStart = runner.Actors.InArea().Single(a => a.Id == "baker");
        Assert.Equal("asleep_sheet", nightStart.Sprite.Id);
        Assert.Equal("baker_night", nightStart.Event!.Id);
        Assert.Equal((1, 1), (nightStart.X, nightStart.Y));

        string[] pacing = ["east", "west", "east", "west"];
        for (int step = 1; step <= 4; step++)
        {
            runner.Execute(pacing[step - 1], DeterministicRandom.Shared);
            ActiveActor walking = runner.Actors.InArea().Single(a => a.Id == "baker");
            Assert.Equal((1 + step, 1), (walking.X, walking.Y));
        }

        // 3. Snap on Area Enter: leave town, switch to dusk, re-enter town -> Baker snaps straight to [3, 2],
        // while non-scheduled parked Handcart stays at [5, 3]!
        runner.Execute("act leave_town", DeterministicRandom.Shared);
        runner.State.Variables["phase"] = Value.Of("dusk");
        runner.Execute("act enter_town", DeterministicRandom.Shared);

        ActiveActor duskBaker = runner.Actors.InArea().Single(a => a.Id == "baker");
        Assert.Equal((3, 2), (duskBaker.X, duskBaker.Y));
        Assert.Equal("baker_dusk", duskBaker.Event!.Id);
        ActiveActor parkedCart = runner.Actors.InArea().Single(a => a.Id == "cart");
        Assert.Equal((5, 3), (parkedCart.X, parkedCart.Y));

        // 4. Bounded wander radius: over 12 steps at dusk, Baker never strays beyond Manhattan distance 1 of [3, 2]
        for (int i = 0; i < 12; i++)
        {
            runner.Execute(i % 2 == 0 ? "east" : "west", DeterministicRandom.Shared);
            ActiveActor wandering = runner.Actors.InArea().Single(a => a.Id == "baker");
            Assert.True(Math.Abs(wandering.X - 3) + Math.Abs(wandering.Y - 2) <= 1,
                $"Baker wandered to ({wandering.X},{wandering.Y}), exceeding radius 1 from (3,2).");
        }

        // 5. present: false hides the actor cleanly
        runner.State.Variables["phase"] = Value.Of("away");
        Assert.DoesNotContain(runner.Actors.InArea(), a => a.Id == "baker");
    }

    [Fact]
    public void ScheduledWandererWithoutRadius_WalksToNewStation_ThenResumesWandering()
    {
        using TempModules scratch = new();
        WriteFixtureRuleset(scratch.Root);
        WriteFixtureArt(scratch.Root);
        string campDir = Path.Combine(scratch.Root, "wander-sched-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "wander-sched-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Wander Schedule Fixture",
              "requires": [{ "id": "watch-rules", "version": "^0.1.0" }, { "id": "watch-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), $$"""
            [
              { "type": "variable", "id": "shift", "value_type": "text", "initial": "'shop'" },
              {{ScoutNpcJson("scout", "Scout")}},
              {
                "type": "tileset",
                "id": "plaza_tiles",
                "name": "Plaza Tiles",
                "sheet": "watch-art:tile_sheet",
                "tiles": {
                  ".": { "name": "Cobble", "passable": true, "tile": 0 },
                  "#": { "name": "Wall", "passable": false, "blocks_sight": true, "tile": 1 }
                }
              },
              { "type": "event", "id": "keeper_talk", "kind": "text", "text": "Welcome!" },
              {
                "type": "area",
                "id": "plaza",
                "name": "Market Plaza",
                "view": "overhead",
                "tilemap": {
                  "tileset": "plaza_tiles",
                  "layers": [
                    [
                      "#######",
                      "#.....#",
                      "#.....#",
                      "#.....#",
                      "#######"
                    ]
                  ]
                },
                "actors": [
                  {
                    "id": "keeper",
                    "name": "Shopkeeper",
                    "at": [1, 1],
                    "sprite": "watch-art:awake_sheet",
                    "movement": "wander",
                    "event": "keeper_talk",
                    "schedule": [
                      { "when": "campaign.var.shift == 'shop'", "at": [1, 1] },
                      { "when": "campaign.var.shift == 'tavern'", "at": [5, 1] }
                    ]
                  }
                ],
                "entries": { "start": { "at": [1, 3], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "wander_sched",
                "name": "Wander Schedule",
                "start": { "area": "plaza", "entry": "start" },
                "party": { "min": 1, "max": 2 },
                "starting_party": ["scout"]
              }
            ]
            """);

        ModuleSet set = LoadValid(campDir, scratch.Root);
        CampaignRunner runner = StartCampaign(set, seed: 11);

        // Starts snapped at [1, 1] with omitted radius.
        ActiveActor initial = Assert.Single(runner.Actors.InArea());
        Assert.Equal((1, 1), (initial.X, initial.Y));
        Assert.Null(initial.Radius);

        // Switch schedule guard to 'tavern' ([5, 1]) while party remains in the area.
        // Without a radius, the wanderer must still walk step-by-step directly to [5, 1].
        runner.State.Variables["shift"] = Value.Of("tavern");
        for (int step = 1; step <= 2; step++)
        {
            runner.Execute(step % 2 == 1 ? "east" : "west", DeterministicRandom.Shared);
            ActiveActor moving = Assert.Single(runner.Actors.InArea());
            Assert.Equal((1 + step, 1), (moving.X, moving.Y));
        }

        // 1. Mid-transit save/load continuation: at [3, 1] en route to [5, 1], restored runner
        //    must continue walking directly to [5, 1] and produce the exact same continuation.
        string midTransitSave = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> midProblems = [];
        CampaignState midState = SaveFile.Read(Encoding.UTF8.GetBytes(midTransitSave), "mid.json", set, midProblems)!;
        Assert.Empty(midProblems);
        CampaignRunner midRestored = new(set.Rules!, midState);

        for (int step = 3; step <= 4; step++)
        {
            string cmd = step % 2 == 1 ? "east" : "west";
            runner.Execute(cmd, DeterministicRandom.Shared);
            midRestored.Execute(cmd, DeterministicRandom.Shared);
            ActiveActor origMoving = Assert.Single(runner.Actors.InArea());
            ActiveActor copyMoving = Assert.Single(midRestored.Actors.InArea());
            Assert.Equal((1 + step, 1), (origMoving.X, origMoving.Y));
            Assert.Equal((origMoving.X, origMoving.Y), (copyMoving.X, copyMoving.Y));
        }

        // After arriving at [5, 1], ordinary wandering resumes until the keeper wanders away from [5, 1].
        ActiveActor wanderedAway = Assert.Single(runner.Actors.InArea());
        for (int i = 0; i < 20 && (wanderedAway.X, wanderedAway.Y) == (5, 1); i++)
        {
            string cmd = i % 2 == 0 ? "east" : "west";
            runner.Execute(cmd, DeterministicRandom.Shared);
            midRestored.Execute(cmd, DeterministicRandom.Shared);
            wanderedAway = Assert.Single(runner.Actors.InArea());
            ActiveActor copyWander = Assert.Single(midRestored.Actors.InArea());
            Assert.Equal((wanderedAway.X, wanderedAway.Y), (copyWander.X, copyWander.Y));
        }

        Assert.NotEqual((5, 1), (wanderedAway.X, wanderedAway.Y));

        // 2. Post-arrival wandered-away save/load continuation: saving while the keeper has wandered
        //    off [5, 1] must persist its settled station so a freshly constructed runner continues
        //    wandering identically (same positions and RNG stream) rather than walking back to [5, 1].
        string settledSave = SaveFile.ToJson(runner.State, set);
        Assert.Contains("\"station\": [", settledSave);
        List<ModuleDiagnostic> settledProblems = [];
        CampaignState settledState = SaveFile.Read(Encoding.UTF8.GetBytes(settledSave), "settled.json", set, settledProblems)!;
        Assert.Empty(settledProblems);
        CampaignRunner settledRestored = new(set.Rules!, settledState);

        for (int i = 0; i < 12; i++)
        {
            string cmd = i % 2 == 0 ? "east" : "west";
            runner.Execute(cmd, DeterministicRandom.Shared);
            settledRestored.Execute(cmd, DeterministicRandom.Shared);
            ActiveActor origActor = Assert.Single(runner.Actors.InArea());
            ActiveActor copyActor = Assert.Single(settledRestored.Actors.InArea());
            Assert.Equal((origActor.X, origActor.Y), (copyActor.X, copyActor.Y));
        }

        Assert.Equal(SaveFile.ToJson(runner.State, set), SaveFile.ToJson(settledRestored.State, set));
    }

    [Fact]
    public void OnContactAndChase_RespectWalls_NoContactThroughWall_AndChasesAroundToOpenEdge()
    {
        using TempModules scratch = new();
        WriteFixtureRuleset(scratch.Root);
        WriteFixtureArt(scratch.Root);
        string campDir = Path.Combine(scratch.Root, "wall-contact-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "wall-contact-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Wall Contact Fixture",
              "requires": [{ "id": "watch-rules", "version": "^0.1.0" }, { "id": "watch-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), $$"""
            [
              { "type": "variable", "id": "hits", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "mode", "value_type": "text", "initial": "'sighted'" },
              {{ScoutNpcJson("scout", "Scout")}},
              {
                "type": "event",
                "id": "ambush",
                "kind": "set",
                "variable": "hits",
                "value": "campaign.var.hits + 1",
                "next": "ambush_msg"
              },
              { "type": "event", "id": "ambush_msg", "kind": "text", "text": "Ambush!" },
              {
                "type": "area",
                "id": "dungeon",
                "name": "Partitioned Hall",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+  +  +  +",
                  "|     |  |",
                  "+--+--+--+"
                ],
                "actors": [
                  {
                    "id": "lurker",
                    "name": "Lurker",
                    "at": [2, 1],
                    "sprite": "watch-art:guard_sheet",
                    "movement": "chase",
                    "chase_range": 4,
                    "chase_sight": true,
                    "on_contact": true,
                    "event": "ambush",
                    "schedule": [
                      { "when": "campaign.var.mode == 'sighted'", "at": [2, 1], "movement": "chase", "chase_sight": true, "on_contact": true },
                      { "when": "campaign.var.mode == 'flanker'", "at": [2, 1], "movement": "chase", "chase_sight": false, "on_contact": true }
                    ]
                  }
                ],
                "entries": { "start": { "at": [1, 0], "facing": "south" } }
              },
              {
                "type": "area",
                "id": "sealed",
                "name": "Sealed Chamber",
                "map": [
                  "+--+--+--+",
                  "|     |  |",
                  "+  +  +--+",
                  "|     |  |",
                  "+--+--+--+"
                ],
                "actors": [
                  {
                    "id": "prisoner",
                    "name": "Sealed Wraith",
                    "at": [2, 1],
                    "sprite": "watch-art:guard_sheet",
                    "movement": "chase",
                    "chase_range": 4,
                    "chase_sight": false,
                    "on_contact": true,
                    "event": "ambush"
                  }
                ],
                "entries": { "start": { "at": [1, 0], "facing": "south" } }
              },
              { "type": "event", "id": "go_dungeon", "kind": "teleport", "area": "dungeon", "entry": "start" },
              { "type": "event", "id": "go_sealed", "kind": "teleport", "area": "sealed", "entry": "start" },
              {
                "type": "campaign",
                "id": "wall_contact",
                "name": "Wall Contact",
                "start": { "area": "dungeon", "entry": "start" },
                "party": { "min": 1, "max": 2 },
                "starting_party": ["scout"],
                "actions": [
                  { "id": "reset_dungeon", "label": "Reset Dungeon", "event": "go_dungeon" },
                  { "id": "visit_sealed", "label": "Visit Sealed", "event": "go_sealed" }
                ]
              }
            ]
            """);

        ModuleSet set = LoadValid(campDir, scratch.Root);
        CampaignRunner runner = StartCampaign(set, seed: 5);

        // 1. Sighted chaser at [2,1], wall between [1,1] and [2,1]. Party steps [1,0] -> [1,1].
        //    Wall blocks both sight and physical contact -> no ambush, lurker stays at [2,1].
        IReadOnlyList<PlayFact> behindWall = runner.Execute("south", DeterministicRandom.Shared);
        Assert.Equal((1, 1), (runner.State.X, runner.State.Y));
        Assert.DoesNotContain(behindWall.OfType<TextFact>(), t => t.Text.Contains("Ambush"));
        Assert.Equal(0m, runner.State.Variables["hits"].Number);
        ActiveActor sighted = Assert.Single(runner.Actors.InArea());
        Assert.Equal((2, 1), (sighted.X, sighted.Y));

        // 2. Switch to chase_sight: false ('flanker') and re-enter at [1,0] with lurker snapped to [2,1].
        //    Party steps [1,0] -> [1,1] (Manhattan distance 1 across the wall!).
        //    Lurker must NOT treat wall-separated coordinate adjacency as arrival, and must NOT fire contact
        //    through the wall — instead it steps north to [2,0] seeking the open path around the wall.
        runner.State.Variables["mode"] = Value.Of("flanker");
        runner.Execute("act reset_dungeon", DeterministicRandom.Shared);
        Assert.Equal((1, 0), (runner.State.X, runner.State.Y));
        IReadOnlyList<PlayFact> flankStep1 = runner.Execute("south", DeterministicRandom.Shared);
        Assert.Equal((1, 1), (runner.State.X, runner.State.Y));
        Assert.DoesNotContain(flankStep1.OfType<TextFact>(), t => t.Text.Contains("Ambush"));
        Assert.Equal(0m, runner.State.Variables["hits"].Number);
        ActiveActor flanking = Assert.Single(runner.Actors.InArea());
        Assert.Equal((2, 0), (flanking.X, flanking.Y));

        // 3. Party steps north to [1,0]; now [1,0] and [2,0] share an OPEN edge -> on_contact fires!
        IReadOnlyList<PlayFact> openEdgeContact = runner.Execute("north", DeterministicRandom.Shared);
        Assert.Equal((1, 0), (runner.State.X, runner.State.Y));
        Assert.Contains(openEdgeContact.OfType<TextFact>(), t => t.Text.Contains("Ambush"));
        Assert.Equal(1m, runner.State.Variables["hits"].Number);

        // 4. Completely sealed room: actor at [2,1] walled off on all sides, chase_sight: false.
        //    Party steps [1,0] -> [1,1] adjacent across wall -> never triggers contact.
        runner.Execute("act visit_sealed", DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> sealedFacts = runner.Execute("south", DeterministicRandom.Shared);
        Assert.Equal((1, 1), (runner.State.X, runner.State.Y));
        Assert.DoesNotContain(sealedFacts.OfType<TextFact>(), t => t.Text.Contains("Ambush"));
        Assert.Equal(1m, runner.State.Variables["hits"].Number);
        ActiveActor sealedWraith = Assert.Single(runner.Actors.InArea());
        Assert.Equal((2, 1), (sealedWraith.X, sealedWraith.Y));
    }

    [Fact]
    public void ActorPatrol_CyclesWaypoints_PersistsInSaveFile_AndValidatesInModuleGraph()
    {
        using TempModules scratch = new();
        WriteFixtureRuleset(scratch.Root);
        WriteFixtureArt(scratch.Root);
        string campDir = Path.Combine(scratch.Root, "patrol-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "patrol-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Patrol Fixture",
              "requires": [{ "id": "watch-rules", "version": "^0.1.0" }, { "id": "watch-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), $$"""
            [
              { "type": "variable", "id": "curfew", "value_type": "boolean", "initial": "false" },
              {{ScoutNpcJson("scout", "Scout")}},
              {
                "type": "tileset",
                "id": "fort_tiles",
                "name": "Fort Tiles",
                "sheet": "watch-art:tile_sheet",
                "tiles": {
                  ".": { "name": "Floor", "passable": true, "tile": 0 },
                  "#": { "name": "Wall", "passable": false, "blocks_sight": true, "tile": 1 }
                }
              },
              { "type": "event", "id": "guard_day", "kind": "text", "text": "Move along, citizen." },
              { "type": "event", "id": "guard_curfew", "kind": "text", "text": "Curfew is in effect!" },
              {
                "type": "area",
                "id": "fort",
                "name": "Fort Yard",
                "view": "overhead",
                "tilemap": {
                  "tileset": "fort_tiles",
                  "layers": [
                    [
                      "#######",
                      "#.....#",
                      "#.....#",
                      "#.....#",
                      "#.....#",
                      "#######"
                    ]
                  ]
                },
                "actors": [
                  {
                    "id": "sentry",
                    "name": "Wall Sentry",
                    "at": [3, 1],
                    "sprite": "watch-art:guard_sheet",
                    "movement": "patrol",
                    "waypoints": [[3, 1], [5, 1], [5, 3], [3, 3]],
                    "event": "guard_day",
                    "schedule": [
                      { "when": "campaign.var.curfew", "event": "guard_curfew" }
                    ]
                  }
                ],
                "entries": { "start": { "at": [1, 4], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "fort_watch",
                "name": "Fort Watch",
                "start": { "area": "fort", "entry": "start" },
                "party": { "min": 1, "max": 2 },
                "starting_party": ["scout"]
              }
            ]
            """);

        ModuleSet set = LoadValid(campDir, scratch.Root);

        // ModuleGraph marks schedule slot event reachable with 0 unreachable_event warnings!
        ModuleGraph graph = ModuleGraphBuilder.Build(set);
        Assert.DoesNotContain(graph.Issues, i => i.Code == "unreachable_event");
        Assert.True(graph.Events.Single(e => e.Id == "patrol-camp:guard_curfew").Reachable);

        CampaignRunner runner = StartCampaign(set, seed: 9);

        // Sentry starts at [3, 1] and patrols: [4,1] -> [5,1] -> [5,2] -> [5,3]
        (int X, int Y)[] expectedAfter = [(4, 1), (5, 1), (5, 2)];
        for (int i = 0; i < expectedAfter.Length; i++)
        {
            runner.Execute(i % 2 == 0 ? "east" : "west", DeterministicRandom.Shared);
            ActiveActor sentry = Assert.Single(runner.Actors.InArea());
            Assert.Equal(expectedAfter[i], (sentry.X, sentry.Y));
        }

        // Save mid-patrol at (5, 2) heading to waypoint (5, 3); verify SaveFile round-trip preserves exact waypoint progress!
        string saved = SaveFile.ToJson(runner.State, set);
        Assert.Contains("\"waypoint\": ", saved);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restoredState = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "patrol.json", set, saveProblems)!;
        Assert.Empty(saveProblems);

        CampaignRunner restored = new(set.Rules!, restoredState);
        // Next 3 steps: (5,3) -> (4,3) -> (3,3)
        (int X, int Y)[] resumedSteps = [(5, 3), (4, 3), (3, 3)];
        for (int i = 0; i < resumedSteps.Length; i++)
        {
            restored.Execute(i % 2 == 0 ? "east" : "west", DeterministicRandom.Shared);
            ActiveActor sentry = Assert.Single(restored.Actors.InArea());
            Assert.Equal(resumedSteps[i], (sentry.X, sentry.Y));
        }
    }

    [Fact]
    public void ActorChaseAndOnContact_RespectsRangeAndSight_TriggersOnAdjacencyAndBump_InFixtureAndClassic()
    {
        using TempModules scratch = new();
        WriteFixtureRuleset(scratch.Root);
        WriteFixtureArt(scratch.Root);
        string campDir = Path.Combine(scratch.Root, "stalker-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "stalker-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Stalker Fixture",
              "requires": [{ "id": "watch-rules", "version": "^0.1.0" }, { "id": "watch-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), $$"""
            [
              { "type": "variable", "id": "caught_count", "value_type": "number", "initial": "0" },
              {{ScoutNpcJson("scout", "Scout")}},
              {
                "type": "tileset",
                "id": "hall_tiles",
                "name": "Hall Tiles",
                "sheet": "watch-art:tile_sheet",
                "tiles": {
                  ".": { "name": "Floor", "passable": true, "tile": 0 },
                  "#": { "name": "Pillar", "passable": false, "blocks_sight": true, "tile": 1 }
                }
              },
              {
                "type": "event",
                "id": "shadow_touch",
                "kind": "set",
                "variable": "caught_count",
                "value": "campaign.var.caught_count + 1",
                "next": "shadow_msg"
              },
              { "type": "event", "id": "shadow_msg", "kind": "text", "text": "A cold shadow grips your shoulder!" },
              {
                "type": "area",
                "id": "hall",
                "name": "Shadowed Hall",
                "view": "overhead",
                "tilemap": {
                  "tileset": "hall_tiles",
                  "layers": [
                    [
                      "#########",
                      "#..#....#",
                      "#.......#",
                      "#########"
                    ]
                  ]
                },
                "actors": [
                  {
                    "id": "shadow",
                    "name": "Shadow Wraith",
                    "at": [6, 1],
                    "sprite": "watch-art:guard_sheet",
                    "movement": "chase",
                    "chase_range": 5,
                    "chase_sight": true,
                    "on_contact": true,
                    "event": "shadow_touch"
                  }
                ],
                "entries": { "start": { "at": [1, 1], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "stalker",
                "name": "Stalker",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 2 },
                "starting_party": ["scout"]
              }
            ]
            """);

        ModuleSet set = LoadValid(campDir, scratch.Root);
        CampaignRunner runner = StartCampaign(set, seed: 3);

        // 1. Party steps from [1,1] to [2,1]: pillar at [3,1] blocks sight to Shadow at [6,1] -> Shadow stays put!
        runner.Execute("east", DeterministicRandom.Shared);
        ActiveActor hiddenShadow = Assert.Single(runner.Actors.InArea());
        Assert.Equal((6, 1), (hiddenShadow.X, hiddenShadow.Y));
        Assert.Equal(0m, runner.State.Variables["caught_count"].Number);

        // 2. Party steps south to [2,2], then east to [3,2] (within range 5 and clear LOS to [6,1]!) -> Shadow chases!
        runner.Execute("south", DeterministicRandom.Shared);
        runner.Execute("east", DeterministicRandom.Shared);
        ActiveActor chasing = Assert.Single(runner.Actors.InArea());
        Assert.True(Math.Abs(chasing.X - runner.State.X) + Math.Abs(chasing.Y - runner.State.Y) < Math.Abs(6 - runner.State.X) + Math.Abs(1 - runner.State.Y),
            $"Expected Shadow to close distance from (6,1), now at ({chasing.X},{chasing.Y}).");

        // 3. Keep stepping east until Shadow closes to adjacency and fires on_contact automatically!
        bool contacted = false;
        for (int i = 0; i < 4 && !contacted; i++)
        {
            IReadOnlyList<PlayFact> stepFacts = runner.Execute("east", DeterministicRandom.Shared);
            if (stepFacts.OfType<TextFact>().Any(t => t.Text.Contains("cold shadow")))
            {
                contacted = true;
            }
        }

        Assert.True(contacted);
        Assert.True(runner.State.Variables["caught_count"].Number >= 1m);

        // 4. Bumping directly into the on_contact actor fires its event instead of refusing with `use talk`!
        ActiveActor adjacentShadow = Assert.Single(runner.Actors.InArea());
        decimal beforeBump = runner.State.Variables["caught_count"].Number;
        string bumpDir = adjacentShadow.X > runner.State.X ? "east"
            : adjacentShadow.X < runner.State.X ? "west"
            : adjacentShadow.Y > runner.State.Y ? "south"
            : "north";
        IReadOnlyList<PlayFact> bumpFacts = runner.Execute(bumpDir, DeterministicRandom.Shared);
        Assert.DoesNotContain(bumpFacts, f => f is RefusedFact);
        Assert.Contains(bumpFacts.OfType<TextFact>(), t => t.Text.Contains("cold shadow"));
        Assert.Equal(beforeBump + 1m, runner.State.Variables["caught_count"].Number);

        // 5. Also prove scheduled patrol + contact in modules/classic (second ruleset shape!)
        string classicDir = Path.Combine(scratch.Root, "classic-watch");
        Directory.CreateDirectory(classicDir);
        File.WriteAllText(Path.Combine(classicDir, "module.json"), """
            {
              "format": 1,
              "id": "classic-watch",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Classic Watch",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "watch-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(classicDir, "campaign.json"), """
            [
              { "type": "variable", "id": "night", "value_type": "boolean", "initial": "true" },
              {
                "type": "npc",
                "id": "delver",
                "character": {
                  "name": "Delver",
                  "race": "classic:human",
                  "creation": "classic:standard",
                  "levels": [{ "class": "classic:fighter", "gain": 8 }],
                  "experience": 0,
                  "attributes": { "str": 14, "dex": 12, "con": 12, "int": 10, "wis": 10, "cha": 10 },
                  "tracks": {
                    "hit_points": { "current": 8, "max": 8 },
                    "spells_1": { "current": 0, "max": 0 },
                    "spells_2": { "current": 0, "max": 0 },
                    "spells_3": { "current": 0, "max": 0 },
                    "spells_4": { "current": 0, "max": 0 },
                    "spells_5": { "current": 0, "max": 0 }
                  },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              { "type": "event", "id": "watch_day", "kind": "text", "text": "Good day." },
              { "type": "event", "id": "watch_halt", "kind": "text", "text": "Halt! Who goes there?" },
              {
                "type": "area",
                "id": "corridor",
                "name": "Castle Corridor",
                "map": [
                  "+--+--+--+--+",
                  "|           |",
                  "+--+--+--+--+"
                ],
                "actors": [
                  {
                    "id": "watchman",
                    "name": "Watchman",
                    "at": [3, 0],
                    "sprite": "watch-art:guard_sheet",
                    "movement": "still",
                    "event": "watch_day",
                    "schedule": [
                      {
                        "when": "campaign.var.night",
                        "at": [3, 0],
                        "movement": "chase",
                        "chase_range": 4,
                        "on_contact": true,
                        "event": "watch_halt"
                      }
                    ]
                  }
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "classic_watch_run",
                "name": "Classic Watch Run",
                "start": { "area": "corridor", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["delver"]
              }
            ]
            """);

        ModuleSet classicSet = LoadValid(classicDir, scratch.Root, Path.Combine(Rules.RepositoryRoot, "modules"));
        CampaignRunner classicRunner = StartCampaign(classicSet, seed: 5);
        // Step east from [0,0] -> [1,0]; watchman chases from [3,0] -> [2,0] (adjacent!) and triggers watch_halt!
        IReadOnlyList<PlayFact> classicFacts = classicRunner.Execute("forward", DeterministicRandom.Shared);
        Assert.Contains(classicFacts.OfType<TextFact>(), t => t.Text.Contains("Halt! Who goes there?"));
    }

    [Fact]
    public void ActorScheduleValidation_AndSchemaCommand()
    {
        using TempModules scratch = new();
        WriteFixtureRuleset(scratch.Root);
        WriteFixtureArt(scratch.Root);
        string badDir = Path.Combine(scratch.Root, "bad-actors");
        Directory.CreateDirectory(badDir);
        File.WriteAllText(Path.Combine(badDir, "module.json"), """
            {
              "format": 1,
              "id": "bad-actors",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Bad Actors Fixture",
              "requires": [{ "id": "watch-rules", "version": "^0.1.0" }, { "id": "watch-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(badDir, "campaign.json"), """
            [
              { "type": "event", "id": "hi", "kind": "text", "text": "Hi." },
              {
                "type": "area",
                "id": "room",
                "name": "Room",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "actors": [
                  {
                    "id": "dup",
                    "name": "First",
                    "at": [0, 0],
                    "sprite": "watch-art:awake_sheet",
                    "movement": "patrol",
                    "radius": -1,
                    "chase_range": 0,
                    "event": "hi",
                    "schedule": [
                      {
                        "when": "true",
                        "at": [9, 9],
                        "event": "hi",
                        "scene": "hi"
                      }
                    ]
                  },
                  {
                    "id": "dup",
                    "name": "Second",
                    "at": [1, 0],
                    "sprite": "watch-art:awake_sheet",
                    "event": "hi"
                  }
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "bad",
                "name": "Bad",
                "start": { "area": "room", "entry": "start" },
                "party": { "min": 1, "max": 1 }
              }
            ]
            """);

        ModuleSet badSet = ModuleLoader.Load(badDir, [scratch.Root]);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "area.actor" && d.JsonPath!.EndsWith(".actors[0].waypoints"));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "area.actor" && d.JsonPath!.EndsWith(".actors[0].radius"));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "area.actor" && d.JsonPath!.EndsWith(".actors[0].chase_range"));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "area.actor" && d.JsonPath!.EndsWith(".actors[0].schedule[0]"));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "area.cell" && d.JsonPath!.EndsWith(".actors[0].schedule[0].at"));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "area.actor" && d.JsonPath!.EndsWith(".actors[1].id"));

        // Verify tales schema area --json documents the new actor schedule/patrol/chase/contact fields
        StringWriter areaOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "area", "--json"], areaOut, scratch.Root));
        string schema = areaOut.ToString();
        Assert.Contains("\"schedule\"", schema);
        Assert.Contains("\"waypoints\"", schema);
        Assert.Contains("\"radius\"", schema);
        Assert.Contains("\"chase_range\"", schema);
        Assert.Contains("\"chase_sight\"", schema);
        Assert.Contains("\"on_contact\"", schema);
        Assert.Contains("\"area\"", schema);
        Assert.Contains("\"entry\"", schema);
    }

    [Fact]
    public void CrossAreaScheduleTransitions_MoveAndSnapBetweenAreas_AndPersistAcrossSaves()
    {
        using TempModules scratch = new();
        WriteFixtureRuleset(scratch.Root);
        WriteFixtureArt(scratch.Root);
        string campDir = Path.Combine(scratch.Root, "cross-area-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "cross-area-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Cross Area Schedule Fixture",
              "requires": [{ "id": "watch-rules", "version": "^0.1.0" }, { "id": "watch-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), $$"""
            [
              { "type": "variable", "id": "phase", "value_type": "text", "initial": "'day'" },
              {{ScoutNpcJson("scout", "Scout")}},
              {
                "type": "tileset",
                "id": "town_tiles",
                "name": "Town Tiles",
                "sheet": "watch-art:tile_sheet",
                "tiles": {
                  ".": { "name": "Cobble", "passable": true, "tile": 0 },
                  "#": { "name": "Wall", "passable": false, "blocks_sight": true, "tile": 1 }
                }
              },
              { "type": "event", "id": "baker_town_talk", "kind": "text", "text": "Heading home along the square." },
              { "type": "event", "id": "baker_shop_talk", "kind": "text", "text": "Fresh bread behind the counter!" },
              { "type": "event", "id": "enter_shop", "kind": "teleport", "area": "shop", "entry": "door" },
              { "type": "event", "id": "exit_shop", "kind": "teleport", "area": "town", "entry": "start" },
              {
                "type": "area",
                "id": "town",
                "name": "Market Town",
                "view": "overhead",
                "tilemap": {
                  "tileset": "town_tiles",
                  "layers": [
                    [
                      "#######",
                      "#.....#",
                      "#.....#",
                      "#.....#",
                      "#######"
                    ]
                  ]
                },
                "actors": [
                  {
                    "id": "baker",
                    "name": "Baker",
                    "at": [1, 1],
                    "sprite": "watch-art:awake_sheet",
                    "movement": "still",
                    "event": "baker_town_talk",
                    "schedule": [
                      {
                        "when": "campaign.var.phase == 'day'",
                        "area": "shop",
                        "entry": "counter",
                        "movement": "wander",
                        "radius": 1,
                        "event": "baker_shop_talk"
                      },
                      {
                        "when": "campaign.var.phase == 'night'",
                        "at": [1, 1],
                        "movement": "wander",
                        "radius": 1,
                        "sprite": "watch-art:asleep_sheet"
                      }
                    ]
                  }
                ],
                "entries": { "start": { "at": [1, 3], "facing": "north" } }
              },
              {
                "type": "area",
                "id": "shop",
                "name": "Bakery Shop",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+  +  +  +",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": {
                  "door": { "at": [0, 1], "facing": "east" },
                  "counter": { "at": [2, 0], "facing": "west" }
                }
              },
              {
                "type": "campaign",
                "id": "cross_area",
                "name": "Cross Area",
                "start": { "area": "town", "entry": "start" },
                "party": { "min": 1, "max": 2 },
                "starting_party": ["scout"],
                "actions": [
                  { "id": "enter_shop", "label": "Enter Shop", "event": "enter_shop" },
                  { "id": "exit_shop", "label": "Exit Shop", "event": "exit_shop" }
                ]
              }
            ]
            """);

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        CampaignRunner runner = StartCampaign(set, seed: 21);

        // In day: baker is declared in town, scheduled into shop -> absent in town, present at shop 'counter' [2, 0]
        Assert.DoesNotContain(runner.Actors.InArea(), a => a.Id == "baker");

        runner.Execute("act enter_shop", DeterministicRandom.Shared);
        ActiveActor shopBaker = Assert.Single(runner.Actors.InArea(), a => a.Id == "baker");
        Assert.Equal((2, 0), (shopBaker.X, shopBaker.Y));
        Assert.Equal("baker_shop_talk", shopBaker.Event!.Id);

        // Walk adjacent to [1, 0] (note baker may take a wander step within radius 1, so check talk or step & save/load!)
        runner.Execute("north", DeterministicRandom.Shared);
        ActiveActor bakerInShopBeforeSave = Assert.Single(runner.Actors.InArea(), a => a.Id == "baker");
        (int savedX, int savedY) = (bakerInShopBeforeSave.X, bakerInShopBeforeSave.Y);
        Assert.True(Math.Abs(savedX - 2) + Math.Abs(savedY - 0) <= 1);

        // Save/load preserves cross-area actor state in shop with zero dropped warnings
        string saveJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restored = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "cross-area.json", set, saveProblems)!;
        Assert.Empty(saveProblems);

        CampaignRunner resumed = new(rules, restored);
        ActiveActor restoredBaker = Assert.Single(resumed.Actors.InArea(), a => a.Id == "baker");
        Assert.Equal((savedX, savedY), (restoredBaker.X, restoredBaker.Y));
        Assert.Equal("baker_shop_talk", restoredBaker.Event!.Id);

        // If the baker stayed adjacent or moved within radius 1, wait/step until talkable or check adjacent cell
        if (Math.Abs(resumed.State.X - restoredBaker.X) + Math.Abs(resumed.State.Y - restoredBaker.Y) == 1)
        {
            Assert.Contains(resumed.Execute("talk baker", DeterministicRandom.Shared).OfType<TextFact>(), t => t.Text.Contains("Fresh bread behind the counter!"));
        }

        // Flip to night: baker disappears from shop immediately and snaps to town [1, 1] on entry
        resumed.State.Variables["phase"] = Value.Of("night");
        Assert.DoesNotContain(resumed.Actors.InArea(), a => a.Id == "baker");

        resumed.Execute("act exit_shop", DeterministicRandom.Shared);
        ActiveActor townBaker = Assert.Single(resumed.Actors.InArea(), a => a.Id == "baker");
        Assert.Equal((1, 1), (townBaker.X, townBaker.Y));
        Assert.Equal("asleep_sheet", townBaker.Sprite.Id);
        Assert.Equal("baker_town_talk", townBaker.Event!.Id);
    }

    [Fact]
    public void CrossAreaScheduleValidation_CatchesBadEntryAndMissingAnchor()
    {
        using TempModules scratch = new();
        WriteFixtureRuleset(scratch.Root);
        WriteFixtureArt(scratch.Root);
        string badDir = Path.Combine(scratch.Root, "bad-cross-actors");
        Directory.CreateDirectory(badDir);
        File.WriteAllText(Path.Combine(badDir, "module.json"), """
            {
              "format": 1,
              "id": "bad-cross-actors",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Bad Cross Actors Fixture",
              "requires": [{ "id": "watch-rules", "version": "^0.1.0" }, { "id": "watch-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(badDir, "campaign.json"), """
            [
              { "type": "event", "id": "hi", "kind": "text", "text": "Hi." },
              {
                "type": "area",
                "id": "room",
                "name": "Room",
                "map": ["+--+", "|  |", "+--+"],
                "actors": [
                  {
                    "id": "traveler",
                    "name": "Traveler",
                    "at": [0, 0],
                    "sprite": "watch-art:awake_sheet",
                    "event": "hi",
                    "schedule": [
                      { "when": "true", "entry": "door" },
                      { "when": "true", "area": "other", "entry": "missing_entry" },
                      { "when": "true", "area": "other" },
                      { "when": "true", "area": "other", "at": [9, 9] }
                    ]
                  }
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "area",
                "id": "other",
                "name": "Other",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "bad_cross",
                "name": "Bad Cross",
                "start": { "area": "room", "entry": "start" },
                "party": { "min": 1, "max": 1 }
              }
            ]
            """);

        ModuleSet badSet = ModuleLoader.Load(badDir, [scratch.Root]);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "area.actor" && d.JsonPath!.EndsWith(".actors[0].schedule[0].entry"));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "area.entry" && d.JsonPath!.EndsWith(".actors[0].schedule[1].entry"));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "area.actor" && d.JsonPath!.EndsWith(".actors[0].schedule[2]"));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "area.cell" && d.JsonPath!.EndsWith(".actors[0].schedule[3].at"));
    }

    [Fact]
    public void CrossAreaMoveActorAndPresenceExpressions_FollowScheduleAndPersist_AndRejectUnreachableActor()
    {
        using TempModules scratch = new();
        WriteFixtureRuleset(scratch.Root);
        WriteFixtureArt(scratch.Root);
        string campDir = Path.Combine(scratch.Root, "cross-query-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "cross-query-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Cross Query Fixture",
              "requires": [{ "id": "watch-rules", "version": "^0.1.0" }, { "id": "watch-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), $$"""
            [
              { "type": "variable", "id": "phase", "value_type": "text", "initial": "'day'" },
              { "type": "variable", "id": "seen_area", "value_type": "text", "initial": "''" },
              { "type": "variable", "id": "seen_pos", "value_type": "text", "initial": "''" },
              { "type": "variable", "id": "seen_in_shop", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "seen_here", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "seen_x", "value_type": "number", "initial": "-1" },
              { "type": "variable", "id": "seen_y", "value_type": "number", "initial": "-1" },
              {{ScoutNpcJson("scout", "Scout")}},
              { "type": "event", "id": "smith_talk", "kind": "text", "text": "Clang!" },
              { "type": "event", "id": "enter_shop", "kind": "teleport", "area": "shop", "entry": "door" },
              { "type": "event", "id": "park_smith", "kind": "move_actor", "actor": "smith", "area": "shop", "at": [1, 1] },
              {
                "type": "event",
                "id": "probe",
                "kind": "set",
                "variable": "seen_area",
                "value": "actor_area('smith')",
                "next": "probe_pos"
              },
              { "type": "event", "id": "probe_pos", "kind": "set", "variable": "seen_pos", "value": "actor_position('smith')", "next": "probe_shop" },
              { "type": "event", "id": "probe_shop", "kind": "set", "variable": "seen_in_shop", "value": "actor_present('smith', 'shop')", "next": "probe_here" },
              { "type": "event", "id": "probe_here", "kind": "set", "variable": "seen_here", "value": "actor_present('smith')", "next": "probe_x" },
              { "type": "event", "id": "probe_x", "kind": "set", "variable": "seen_x", "value": "actor_x('smith')", "next": "probe_y" },
              { "type": "event", "id": "probe_y", "kind": "set", "variable": "seen_y", "value": "actor_y('smith')" },
              {
                "type": "area",
                "id": "town",
                "name": "Town",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+  +  +  +",
                  "|        |",
                  "+--+--+--+"
                ],
                "actors": [
                  {
                    "id": "smith",
                    "name": "Max the Smith",
                    "at": [0, 0],
                    "sprite": "watch-art:awake_sheet",
                    "movement": "still",
                    "event": "smith_talk",
                    "schedule": [
                      { "when": "campaign.var.phase == 'day'", "area": "shop", "entry": "counter", "movement": "still" },
                      { "when": "campaign.var.phase == 'lunch'", "at": [2, 1], "movement": "still" },
                      { "when": "campaign.var.phase == 'sleep'", "present": false }
                    ]
                  }
                ],
                "entries": { "start": { "at": [0, 1], "facing": "east" } }
              },
              {
                "type": "area",
                "id": "shop",
                "name": "Max's Smithy",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+  +  +  +",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": {
                  "door": { "at": [0, 1], "facing": "east" },
                  "counter": { "at": [2, 0], "facing": "west" }
                }
              },
              {
                "type": "campaign",
                "id": "cross_query",
                "name": "Cross Query",
                "start": { "area": "town", "entry": "start" },
                "party": { "min": 1, "max": 2 },
                "starting_party": ["scout"],
                "actions": [
                  { "id": "enter_shop", "label": "Enter Shop", "event": "enter_shop" },
                  { "id": "park_smith", "label": "Park Smith", "event": "park_smith" },
                  { "id": "probe", "label": "Probe", "event": "probe" }
                ]
              }
            ]
            """);

        ModuleSet set = LoadValid(campDir, scratch.Root);
        CampaignRunner runner = StartCampaign(set, seed: 31);

        // Day: Max is scheduled into shop at [2, 0] while party is in town.
        runner.Execute("act probe", DeterministicRandom.Shared);
        Assert.Equal("shop", runner.State.Variables["seen_area"].Text);
        Assert.Equal("2,0", runner.State.Variables["seen_pos"].Text);
        Assert.True(runner.State.Variables["seen_in_shop"].Boolean);
        Assert.False(runner.State.Variables["seen_here"].Boolean);
        Assert.Equal(2m, runner.State.Variables["seen_x"].Number);
        Assert.Equal(0m, runner.State.Variables["seen_y"].Number);

        // Enter shop and move cross-area visitor Max to [1, 1]; persists across save/load!
        runner.Execute("act enter_shop", DeterministicRandom.Shared);
        runner.Execute("act park_smith", DeterministicRandom.Shared);
        runner.Execute("act probe", DeterministicRandom.Shared);
        Assert.Equal("shop", runner.State.Variables["seen_area"].Text);
        Assert.Equal("1,1", runner.State.Variables["seen_pos"].Text);
        Assert.True(runner.State.Variables["seen_here"].Boolean);

        string saveJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState restoredState = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "cross-query.json", set, problems)!;
        Assert.Empty(problems);
        CampaignRunner restored = new(set.Rules!, restoredState);
        ActiveActor smith = Assert.Single(restored.Actors.InArea(), a => a.Id == "smith");
        Assert.Equal((1, 1), (smith.X, smith.Y));

        // Sleep: Max is absent; expressions return empty/-1/false and park_smith does NOT resurrect him!
        restored.State.Variables["phase"] = Value.Of("sleep");
        restored.Execute("act park_smith", DeterministicRandom.Shared);
        restored.Execute("act probe", DeterministicRandom.Shared);
        Assert.Empty(restored.Actors.InArea());
        Assert.Equal("", restored.State.Variables["seen_area"].Text);
        Assert.Equal("", restored.State.Variables["seen_pos"].Text);
        Assert.False(restored.State.Variables["seen_in_shop"].Boolean);
        Assert.False(restored.State.Variables["seen_here"].Boolean);
        Assert.Equal(-1m, restored.State.Variables["seen_x"].Number);
        Assert.Equal(-1m, restored.State.Variables["seen_y"].Number);

        // Lunch: Max returns to town at [2, 1].
        restored.State.Variables["phase"] = Value.Of("lunch");
        restored.Execute("act probe", DeterministicRandom.Shared);
        Assert.Equal("town", restored.State.Variables["seen_area"].Text);
        Assert.Equal("2,1", restored.State.Variables["seen_pos"].Text);
        Assert.False(restored.State.Variables["seen_in_shop"].Boolean);

        // Unreachable actor in move_actor still fails with event.move-actor diagnostic.
        string badMoveDir = Path.Combine(scratch.Root, "bad-move-actor");
        Directory.CreateDirectory(badMoveDir);
        File.WriteAllText(Path.Combine(badMoveDir, "module.json"), """
            {
              "format": 1,
              "id": "bad-move-actor",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Bad Move Actor",
              "requires": [{ "id": "watch-rules", "version": "^0.1.0" }, { "id": "watch-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(badMoveDir, "campaign.json"), """
            [
              { "type": "event", "id": "bad_move", "kind": "move_actor", "actor": "nobody", "area": "room", "at": [0, 0] },
              {
                "type": "area",
                "id": "room",
                "name": "Room",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "bad_move_camp",
                "name": "Bad Move Camp",
                "start": { "area": "room", "entry": "start" },
                "party": { "min": 1, "max": 1 }
              }
            ]
            """);
        ModuleSet badMoveSet = ModuleLoader.Load(badMoveDir, [scratch.Root]);
        Assert.False(badMoveSet.IsValid);
        Assert.Contains(badMoveSet.Diagnostics, d => d.Rule == "event.move-actor" && d.JsonPath!.EndsWith(".actor"));
    }

    [Fact]
    public void ClockJumpSnapsScheduledActors_AndPassStepsActorsInContinuousArea()
    {
        using TempModules scratch = new();
        WriteFixtureRuleset(scratch.Root);
        WriteFixtureArt(scratch.Root);

        // Add calendar (starts at 09:00) and hourly resting policy to watch-rules.
        File.WriteAllText(Path.Combine(scratch.Root, "watch-rules", "clock_and_rest.json"), """
            [
              {
                "type": "calendar",
                "id": "britannia_clock",
                "hours_per_day": 24,
                "minutes_per_hour": 60,
                "start": { "year": 1, "month": 1, "day": 1, "hour": 9, "minute": 0 }
              },
              {
                "type": "resting",
                "id": "hourly_wait",
                "unit": "hours",
                "restore": []
              }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "cove-clock-camp");
        Directory.CreateDirectory(Path.Combine(campDir, "scripts", "out"));
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "cove-clock-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Cove Clock Schedule Fixture",
              "requires": [{ "id": "watch-rules", "version": "^0.1.0" }, { "id": "watch-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture.",
              "scripts": {
                "files": ["scripts/clock.ts"],
                "state": {}
              }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "scripts", "clock.ts"), "export {};\n");
        File.WriteAllText(Path.Combine(campDir, "scripts", "out", "clock.js"), """
            command("skip-hours", function () {
              op({ op: "advance_time", hours: 4, reason: "meditate" });
            });
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), $$"""
            [
              {{ScoutNpcJson("scout", "Scout")}},
              { "type": "event", "id": "talk_day", "kind": "text", "text": "Good day in the square." },
              { "type": "event", "id": "talk_evening", "kind": "text", "text": "Quiet evening by the lake." },
              { "type": "event", "id": "talk_night", "kind": "text", "text": "Zzz..." },
              {
                "type": "event",
                "id": "wait4_evt",
                "kind": "rest",
                "text": "Four hours pass.",
                "resting": "watch-rules:hourly_wait",
                "periods": 4,
                "tracks": []
              },
              {
                "type": "area",
                "id": "cove",
                "name": "Cove",
                "renderer": "continuous",
                "continuous": {
                  "bounds": { "min": [0, 0, -2], "max": [24, 24, 10] },
                  "geometry": { "floor_z": 0 }
                },
                "actors": [
                  {
                    "id": "jaana",
                    "name": "Jaana",
                    "at": [6, 6],
                    "sprite": "watch-art:awake_sheet",
                    "movement": "wander",
                    "radius": 2,
                    "awareness_radius": 6,
                    "event": "talk_day",
                    "schedule": [
                      {
                        "when": "campaign.hour >= 9 and campaign.hour < 18",
                        "at": [6, 6],
                        "movement": "wander",
                        "radius": 2,
                        "awareness_radius": 6,
                        "event": "talk_day"
                      },
                      {
                        "when": "campaign.hour >= 18 and campaign.hour < 22",
                        "at": [12, 12],
                        "movement": "still",
                        "awareness_radius": 4,
                        "event": "talk_evening"
                      },
                      {
                        "when": "campaign.hour >= 22 or campaign.hour < 6",
                        "at": [2, 2],
                        "movement": "still",
                        "awareness_radius": 0,
                        "event": "talk_night"
                      }
                    ]
                  },
                  {
                    "id": "guard",
                    "name": "Cove Guard",
                    "at": [4, 4],
                    "sprite": "watch-art:awake_sheet",
                    "movement": "patrol",
                    "waypoints": [[4, 4], [7, 4]],
                    "event": "talk_day"
                  }
                ],
                "entries": { "start": { "at": [10, 10], "facing": "north", "pos": [10.5, 10.5, 0], "yaw": 0 } }
              },
              {
                "type": "campaign",
                "id": "cove_camp",
                "name": "Cove Clock Test",
                "start": { "area": "cove", "entry": "start" },
                "party": { "min": 1, "max": 2 },
                "starting_party": ["scout"],
                "actions": [
                  { "id": "wait4", "label": "Wait 4 Hours", "event": "wait4_evt" }
                ]
              }
            ]
            """);

        ModuleSet set = LoadValid(campDir, scratch.Root);
        CampaignRunner runner = StartCampaign(set, seed: 13);

        // Initial 09:00 state: Jaana is in daytime slot [6, 6], guard starts at [4, 4].
        Assert.Equal(9, runner.CurrentDate.Hour);
        ActiveActor jaanaDay = Assert.Single(runner.Actors.InArea(), a => a.Id == "jaana");
        Assert.Equal((6, 6), (jaanaDay.X, jaanaDay.Y));
        Assert.Equal("talk_day", jaanaDay.Event!.Id);
        Assert.Equal(6, jaanaDay.AwarenessRadius);

        // Passing turns in a continuous area (without per_action turn_mode) steps patrolling actors!
        runner.Execute("pass", DeterministicRandom.Shared);
        runner.Execute("pass", DeterministicRandom.Shared);
        ActiveActor guardAfterPass = Assert.Single(runner.Actors.InArea(), a => a.Id == "guard");
        Assert.True(guardAfterPass.X > 4, $"Expected patrolling guard to advance east on `pass`, stayed at ({guardAfterPass.X},{guardAfterPass.Y})");

        // Running timed `rest` (act wait4 x3: 09:00 -> 21:00) immediately snaps Jaana to evening slot [12, 12] without any teleport!
        runner.Execute("act wait4", DeterministicRandom.Shared);
        runner.Execute("act wait4", DeterministicRandom.Shared);
        runner.Execute("act wait4", DeterministicRandom.Shared);
        Assert.Equal(21, runner.CurrentDate.Hour);
        ActiveActor jaanaEvening = Assert.Single(runner.Actors.InArea(), a => a.Id == "jaana");
        Assert.Equal((12, 12), (jaanaEvening.X, jaanaEvening.Y));
        Assert.Equal("talk_evening", jaanaEvening.Event!.Id);
        Assert.Equal(4, jaanaEvening.AwarenessRadius);

        // Running TS `advance_time` (+4 hours: 21:00 -> 01:00) immediately snaps Jaana to night slot [2, 2] with awareness_radius 0!
        runner.Execute("skip-hours", DeterministicRandom.Shared);
        Assert.Equal(1, runner.CurrentDate.Hour);
        ActiveActor jaanaNight = Assert.Single(runner.Actors.InArea(), a => a.Id == "jaana");
        Assert.Equal((2, 2), (jaanaNight.X, jaanaNight.Y));
        Assert.Equal("talk_night", jaanaNight.Event!.Id);
        Assert.Equal(0, jaanaNight.AwarenessRadius);
    }
}
