using System.IO.Compression;
using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

public sealed class TimeWorldAndCellConditionTests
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

    private static string WriteMoongateFixture(string root)
    {
        string rulesDir = Path.Combine(root, "moon-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            {
              "format": 1,
              "id": "moon-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Moongate Fixture Rules",
              "requires": [],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), """
            [
              { "type": "attribute", "id": "will", "name": "Will", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "life", "name": "Life", "from_levels": true },
              { "type": "currency", "id": "silver", "name": "Silver" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "resting", "id": "camp", "unit": "days", "restore": [{ "track": "life", "amount": "2" }] },
              { "type": "item", "id": "moon_key", "name": "Moon Key", "kind": "token", "cost": 0, "currency": "silver", "weight": 0, "tags": ["moon_key"] },
              { "type": "class", "id": "wanderer", "name": "Wanderer", "levels": [{ "xp": 0, "hp": "16" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["will"], "attribute_roll": "3d6", "assignment": "in-order" },
              {
                "type": "combat",
                "id": "skirmish",
                "name": "Skirmish",
                "track": "life",
                "initiative": "self.will",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "round_seconds": 6,
                "round_limit": 10,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "defeated": "self.life <= 0"
              },
              {
                "type": "npc",
                "id": "pilgrim",
                "character": {
                  "name": "Lyra",
                  "creation": "moon-rules:standard",
                  "levels": [{ "class": "moon-rules:wanderer", "gain": 16 }],
                  "experience": 0,
                  "attributes": { "will": 10 },
                  "tracks": { "life": { "current": 16, "max": 16 } },
                  "balances": {},
                  "equipment": [],
                  "conditions": []
                }
              }
            ]
            """);

        string artDir = Path.Combine(root, "moon-art");
        Directory.CreateDirectory(Path.Combine(artDir, "art"));
        File.WriteAllBytes(Path.Combine(artDir, "art", "tiles.png"), SolidPng(32, 16, 0x33, 0x44, 0x77));
        File.WriteAllBytes(Path.Combine(artDir, "art", "gate.png"), SolidPng(16, 16, 0x99, 0xCC, 0xFF));
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            {
              "format": 1,
              "id": "moon-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Moongate Fixture Art",
              "requires": [],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(artDir, "assets.json"), """
            [
              {
                "type": "asset",
                "id": "tiles",
                "media": "sheet",
                "file": "art/tiles.png",
                "frame_size": [16, 16]
              },
              {
                "type": "asset",
                "id": "gate_prop",
                "media": "sheet",
                "file": "art/gate.png",
                "frame_size": [16, 16],
                "faces": "right",
                "height": 0.9
              }
            ]
            """);

        string campDir = Path.Combine(root, "moon-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "moon-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Twin Moons Test",
              "requires": [
                { "id": "moon-rules", "version": "^0.1.0" },
                { "id": "moon-art", "version": "^0.1.0" }
              ],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "world.json"), """
            [
              { "type": "variable", "id": "steps", "value_type": "number", "initial": "99" },
              { "type": "variable", "id": "days", "value_type": "number", "initial": "77" },
              { "type": "variable", "id": "suppress_gate", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "shrine_claimed", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "dawn_seen", "value_type": "boolean", "initial": "false" },
              {
                "type": "event",
                "id": "gate_route",
                "kind": "branch",
                "branches": [
                  { "when": "floor(campaign.steps / 2) % 2 == 0", "next": "to_north_isle" }
                ],
                "otherwise": "to_south_isle"
              },
              {
                "type": "event",
                "id": "to_north_isle",
                "kind": "teleport",
                "area": "north_isle",
                "entry": "landing",
                "next": "arrived_north"
              },
              {
                "type": "event",
                "id": "arrived_north",
                "kind": "text",
                "text": "The twin moons cast you onto the North Isle."
              },
              {
                "type": "event",
                "id": "to_south_isle",
                "kind": "teleport",
                "area": "south_isle",
                "entry": "landing",
                "next": "arrived_south"
              },
              {
                "type": "event",
                "id": "arrived_south",
                "kind": "text",
                "text": "The twin moons cast you onto the South Isle."
              },
              {
                "type": "event",
                "id": "claim_shrine",
                "kind": "set",
                "variable": "shrine_claimed",
                "value": "true",
                "next": "claim_shrine_text"
              },
              {
                "type": "event",
                "id": "claim_shrine_text",
                "kind": "text",
                "text": "The shrine recognizes the Moon Key!"
              },
              {
                "type": "event",
                "id": "camp_rest",
                "kind": "rest",
                "text": "You make camp until dawn.",
                "tracks": ["moon-rules:life"],
                "resting": "moon-rules:camp",
                "periods": 1
              },
              {
                "type": "event",
                "id": "dawn_omen",
                "kind": "set",
                "variable": "dawn_seen",
                "value": "true",
                "next": "dawn_text"
              },
              {
                "type": "event",
                "id": "dawn_text",
                "kind": "text",
                "text": "At dawn on day one, the obelisk awakens."
              },
              {
                "type": "event",
                "id": "check_shadow_vars",
                "kind": "branch",
                "branches": [
                  { "when": "campaign.var.steps == 99 and campaign.var.days == 77 and campaign.steps != 99 and campaign.days != 77", "next": "vars_distinct_text" }
                ],
                "otherwise": "vars_collided_text"
              },
              {
                "type": "event",
                "id": "vars_distinct_text",
                "kind": "text",
                "text": "Variables and clocks remain distinct."
              },
              {
                "type": "event",
                "id": "vars_collided_text",
                "kind": "text",
                "text": "Collision detected!"
              },
              {
                "type": "tileset",
                "id": "meadow_ts",
                "name": "Meadow Tiles",
                "sheet": "moon-art:tiles",
                "tiles": {
                  "g": { "name": "Meadow", "tile": 0 }
                }
              },
              {
                "type": "area",
                "id": "plains",
                "name": "Moon Plains",
                "view": "overhead",
                "tilemap": {
                  "tileset": "meadow_ts",
                  "layers": [
                    [
                      "ggggg",
                      "ggggg"
                    ]
                  ]
                },
                "cells": [
                  {
                    "at": [1, 0],
                    "prop": {
                      "sprite": "moon-art:gate_prop",
                      "when": "floor(campaign.steps / 4) % 3 == 1",
                      "hidden": "campaign.var.suppress_gate"
                    },
                    "event": "gate_route",
                    "when": "floor(campaign.steps / 4) % 3 == 1"
                  },
                  {
                    "at": [2, 0],
                    "event": "claim_shrine",
                    "when": "carried(item.tag.moon_key) > 0",
                    "once": true
                  },
                  {
                    "at": [3, 0],
                    "event": "camp_rest"
                  },
                  {
                    "at": [4, 0],
                    "prop": {
                      "sprite": "moon-art:gate_prop",
                      "when": "campaign.days >= 1"
                    },
                    "event": "dawn_omen",
                    "when": "campaign.days >= 1"
                  },
                  {
                    "at": [0, 1],
                    "event": "check_shadow_vars"
                  }
                ],
                "entries": {
                  "start": { "at": [0, 0], "facing": "east" }
                }
              },
              {
                "type": "area",
                "id": "north_isle",
                "name": "North Isle",
                "view": "overhead",
                "tilemap": {
                  "tileset": "meadow_ts",
                  "layers": [["gg"]]
                },
                "entries": {
                  "landing": { "at": [0, 0], "facing": "south" }
                }
              },
              {
                "type": "area",
                "id": "south_isle",
                "name": "South Isle",
                "view": "overhead",
                "tilemap": {
                  "tileset": "meadow_ts",
                  "layers": [["gg"]]
                },
                "entries": {
                  "landing": { "at": [0, 0], "facing": "south" }
                }
              },
              {
                "type": "campaign",
                "id": "twin_moons",
                "name": "Twin Moons",
                "start": { "area": "plains", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["moon-rules:pilgrim"]
              }
            ]
            """);

        return campDir;
    }

    [Fact]
    public void CyclicMoongatesTimedPropsOnceGuardAndSavePersistenceWork()
    {
        using TempModules scratch = new();
        string campDir = WriteMoongateFixture(scratch.Root);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.Message)));

        // ModuleGraph exposes cell.when and prop.when.
        ModuleGraph graph = ModuleGraphBuilder.Build(set);
        GraphArea plainsGraph = Assert.Single(graph.Areas, a => a.LocalId == "plains");
        GraphCell gateCell = Assert.Single(plainsGraph.Cells, c => c.X == 1 && c.Y == 0);
        Assert.Equal("floor(campaign.steps / 4) % 3 == 1", gateCell.When);
        Assert.Equal("floor(campaign.steps / 4) % 3 == 1", gateCell.PropWhen);

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        Definition plains = rules.Find(DefinitionTypes.Area, "moon-camp:plains", out _)!;
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 9);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Step 0: phase = floor(0/4) % 3 == 0 -> moongate prop hidden, stepping on [1,0] does not trigger.
        Assert.False(runner.Grid.IsCellPropVisible(plains, 0));
        List<PlayFact> step1 = runner.Execute("east", DeterministicRandom.Shared); // steps = 1, at [1,0]
        Assert.Equal(1, state.ElapsedSteps);
        Assert.Equal("plains", state.Area.Id);
        Assert.DoesNotContain(step1.OfType<TextFact>(), f => f.Text.Contains("North Isle", StringComparison.Ordinal));

        // Step 2 onto [2,0] (once: true, when: carried(moon_key) > 0) WITHOUT key:
        // must NOT trigger and must NOT consume the once-only flag!
        runner.Execute("east", DeterministicRandom.Shared); // steps = 2, at [2,0]
        Assert.False(state.Variables["shrine_claimed"].Boolean);
        Assert.Empty(state.Fired);

        // Step 3 onto [1,0] (still phase 0) -> no gate yet.
        runner.Execute("west", DeterministicRandom.Shared); // steps = 3, at [1,0]
        Assert.Equal("plains", state.Area.Id);
        Assert.False(runner.Grid.IsCellPropVisible(plains, 0));

        // Step 4 west to [0,0]: now campaign.steps == 4 -> phase = floor(4/4) % 3 == 1!
        // Moongate prop becomes visible!
        runner.Execute("west", DeterministicRandom.Shared); // steps = 4, at [0,0]
        Assert.Equal(4, state.ElapsedSteps);
        Assert.True(runner.Grid.IsCellPropVisible(plains, 0));

        // Combining prop.hidden with prop.when: setting suppress_gate hides it even while when is true.
        state.Variables["suppress_gate"] = Value.Of(true);
        Assert.False(runner.Grid.IsCellPropVisible(plains, 0));
        state.Variables["suppress_gate"] = Value.Of(false);
        Assert.True(runner.Grid.IsCellPropVisible(plains, 0));

        // Verify campaign.var.steps/days do NOT collide with campaign.steps/days!
        List<PlayFact> varCheck = runner.Execute("south", DeterministicRandom.Shared); // steps = 5, at [0,1]
        Assert.Contains(varCheck.OfType<TextFact>(), f => f.Text.Contains("Variables and clocks remain distinct.", StringComparison.Ordinal));

        // Save and reload at steps = 5; then move north to [0,0] (steps = 6) and east to [1,0] (steps = 7).
        // At steps = 7: Trammel = floor(7/4) % 3 == 1 (gate active!), Felucca = floor(7/2) % 2 == 1 -> South Isle!
        string saved = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "moons.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        Assert.Equal(5, reloaded.ElapsedSteps);

        CampaignRunner resumed = new(rules, reloaded);
        Assert.True(resumed.Grid.IsCellPropVisible(plains, 0));
        resumed.Execute("north", DeterministicRandom.Shared); // steps = 6, at [0,0]
        List<PlayFact> toSouth = resumed.Execute("east", DeterministicRandom.Shared); // steps = 7, at [1,0]
        Assert.Equal("south_isle", reloaded.Area.Id);
        Assert.Contains(toSouth.OfType<TextFact>(), f => f.Text.Contains("South Isle", StringComparison.Ordinal));

        // Test Felucca == 0 route -> North Isle at steps == 4 (floor(4/4)%3 == 1, floor(4/2)%2 == 0).
        CampaignState northState = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 9);
        northState.ElapsedSteps = 3;
        CampaignRunner northRunner = new(rules, northState);
        List<PlayFact> toNorth = northRunner.Execute("east", DeterministicRandom.Shared); // steps = 4, at [1,0]
        Assert.Equal("north_isle", northState.Area.Id);
        Assert.Contains(toNorth.OfType<TextFact>(), f => f.Text.Contains("North Isle", StringComparison.Ordinal));

        // Now verify guarded once: true cell [2,0] fires once the party carries moon_key, and then stays fired.
        CampaignState shrineState = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 9);
        CampaignRunner shrineRunner = new(rules, shrineState);
        shrineRunner.Execute("east", DeterministicRandom.Shared); // [1,0], steps=1
        shrineRunner.Execute("east", DeterministicRandom.Shared); // [2,0], steps=2 (no key -> does not fire or burn once)
        Assert.False(shrineState.Variables["shrine_claimed"].Boolean);

        shrineState.Inventory.Add(rules.Find(DefinitionTypes.Item, "moon-rules:moon_key", out _)!);
        shrineRunner.Execute("west", DeterministicRandom.Shared); // [1,0], steps=3
        shrineRunner.Execute("south", DeterministicRandom.Shared); // [1,1], steps=4 (avoid gate at [1,0])
        shrineRunner.Execute("east", DeterministicRandom.Shared); // [2,1], steps=5
        List<PlayFact> claimed = shrineRunner.Execute("north", DeterministicRandom.Shared); // [2,0], steps=6 -> FIRES!
        Assert.True(shrineState.Variables["shrine_claimed"].Boolean);
        Assert.Contains(claimed.OfType<TextFact>(), f => f.Text.Contains("recognizes the Moon Key", StringComparison.Ordinal));

        // Re-entering [2,0] does not fire a second time because once: true is now recorded.
        shrineRunner.Execute("south", DeterministicRandom.Shared);
        List<PlayFact> secondEntry = shrineRunner.Execute("north", DeterministicRandom.Shared);
        Assert.DoesNotContain(secondEntry.OfType<TextFact>(), f => f.Text.Contains("recognizes the Moon Key", StringComparison.Ordinal));

        // Verify campaign.days advances via rest at [3,0] and unlocks dawn prop/event at [4,0].
        Assert.False(shrineRunner.Grid.IsCellPropVisible(plains, 3)); // cell index 3 is [4,0], days == 0
        shrineRunner.Execute("east", DeterministicRandom.Shared); // [3,0] -> camp_rest (+1 day)
        Assert.Equal(1m, shrineState.ElapsedDays);
        Assert.True(shrineRunner.Grid.IsCellPropVisible(plains, 3));

        List<PlayFact> dawn = shrineRunner.Execute("east", DeterministicRandom.Shared); // [4,0] -> dawn_omen
        Assert.True(shrineState.Variables["dawn_seen"].Boolean);
        Assert.Contains(dawn.OfType<TextFact>(), f => f.Text.Contains("obelisk awakens", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidationRejectsCellWhenWithoutEventAndOutOfScopeCampaignClocks()
    {
        using TempModules scratch = new();
        string campDir = WriteMoongateFixture(scratch.Root);

        // 1. Cell with `when` but no `event` fails area.cell validation.
        string worldPath = Path.Combine(campDir, "world.json");
        string mutatedWorld = File.ReadAllText(worldPath).Replace(
            """
            "event": "check_shadow_vars"
            """,
            """
            "when": "campaign.steps > 0"
            """);
        File.WriteAllText(worldPath, mutatedWorld);

        ModuleSet badCellSet = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.False(badCellSet.IsValid);
        Assert.Contains(badCellSet.Diagnostics, d => d.Rule == "area.cell" && d.JsonPath?.Contains(".when", StringComparison.Ordinal) == true);

        // 2. Reading campaign.steps inside a ruleset derived stat (no Roots.Campaign) fails expression checking.
        string rulesPath = Path.Combine(scratch.Root, "moon-rules", "rules.json");
        string badRules = File.ReadAllText(rulesPath).Replace(
            """
            { "type": "currency", "id": "silver", "name": "Silver" },
            """,
            """
            { "type": "currency", "id": "silver", "name": "Silver" },
              { "type": "derived", "id": "bad_clock", "name": "Bad Clock", "value": "campaign.steps + 1" },
            """);
        File.WriteAllText(rulesPath, badRules);

        ModuleSet badClockSet = ModuleLoader.Load(Path.Combine(scratch.Root, "moon-rules"), [scratch.Root]);
        Assert.False(badClockSet.IsValid);
        Assert.Contains(badClockSet.Diagnostics, d => d.Message.Contains("campaign.steps", StringComparison.Ordinal));
    }

    [Fact]
    public void ClassicRulesetTimedCellEventAndSchemaDocsWork()
    {
        using TempModules scratch = new();
        string campDir = Path.Combine(scratch.Root, "classic-clock");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "classic-clock",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Classic Timed Gate",
              "requires": [
                { "id": "classic", "version": "^0.1.0" },
                { "id": "placeholder-art", "version": "^0.1.0" }
              ],
              "provenance": "Test campaign over licensed classic ruleset."
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "world.json"), """
            [
              {
                "type": "event",
                "id": "chime",
                "kind": "text",
                "text": "The even-step bell chimes."
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Clock Hall",
                "wall_set": "placeholder-art:stone_wall",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "cells": [
                  {
                    "at": [1, 0],
                    "prop": { "sprite": "placeholder-art:pillar", "when": "campaign.steps % 2 == 0" },
                    "event": "chime",
                    "when": "campaign.steps % 2 == 0"
                  }
                ],
                "entries": {
                  "in": { "at": [0, 0], "facing": "east" }
                }
              },
              {
                "type": "campaign",
                "id": "clock_quest",
                "name": "Clock Quest",
                "start": { "area": "hall", "entry": "in" },
                "party": { "min": 1, "max": 4 }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.Message)));
        RuleSet rules = set.Rules!;
        Definition hall = rules.Find(DefinitionTypes.Area, "classic-clock:hall", out _)!;

        List<ModuleDiagnostic> problems = [];
        Character hero = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Vesper", "classic:fighter", "classic:human", Attributes: new Dictionary<string, decimal>
            {
                ["str"] = 14,
                ["dex"] = 12,
                ["con"] = 12,
                ["int"] = 10,
                ["wis"] = 10,
                ["cha"] = 10,
            }),
            new DiceRoller(DeterministicRandom.Shared, 1, "classic.clock"),
            problems)!;
        Assert.Empty(problems);

        CampaignState state = CampaignRunner.NewState(rules, rules.OfType(DefinitionTypes.Campaign).Single(), [hero], seed: 3);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Steps = 0 (even): prop visible.
        Assert.True(runner.Grid.IsCellPropVisible(hall, 0));

        // Step 1 (odd) onto [1,0]: prop hidden, chime does not fire.
        List<PlayFact> oddStep = runner.Execute("east", DeterministicRandom.Shared);
        Assert.False(runner.Grid.IsCellPropVisible(hall, 0));
        Assert.DoesNotContain(oddStep.OfType<TextFact>(), f => f.Text.Contains("bell chimes", StringComparison.Ordinal));

        // Step 2 (even) back to [0,0], Step 3 (odd) to [1,0] (no chime), Step 4 (even) back, wait:
        // To enter [1,0] on an even step, start at steps=1 on [0,0]:
        state.X = 0;
        state.Y = 0;
        state.ElapsedSteps = 1;
        List<PlayFact> evenStep = runner.Execute("east", DeterministicRandom.Shared); // steps = 2
        Assert.True(runner.Grid.IsCellPropVisible(hall, 0));
        Assert.Contains(evenStep.OfType<TextFact>(), f => f.Text.Contains("bell chimes", StringComparison.Ordinal));

        // Verify CLI schema output documents campaign.steps, campaign.days, %, and cell/prop when.
        using StringWriter exprSchema = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "expressions"], exprSchema, scratch.Root));
        Assert.Contains("campaign.steps", exprSchema.ToString(), StringComparison.Ordinal);
        Assert.Contains("campaign.days", exprSchema.ToString(), StringComparison.Ordinal);
        Assert.Contains("%", exprSchema.ToString(), StringComparison.Ordinal);

        using StringWriter areaSchema = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "area"], areaSchema, scratch.Root));
        Assert.Contains("floor(campaign.steps / 16) % 8 == 3", areaSchema.ToString(), StringComparison.Ordinal);
    }
}
