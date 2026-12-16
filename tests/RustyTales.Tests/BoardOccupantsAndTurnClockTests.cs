using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Focused end-to-end regressions for Wave 1 (#11791 + #11790):
/// - #11791: Persisted exploration turn clock (<c>campaign.turns</c>), <c>pass</c>, opt-in <c>turn_mode: "per_action"</c>,
///   <c>each_action_turn</c> conditions and <c>each_turn</c> equipped items, <c>turn.after</c> hook (no double-firing,
///   never fired on refusals/look/status/read-only commands), and save/load persistence.
/// - #11790: Blocking grid board occupants (static + multi-cell + runtime-spawned), <c>spawn_object</c> / <c>destroy_object</c> /
///   <c>move_object</c> / <c>slide_object</c> / <c>attach_object</c> / <c>detach_object</c> / <c>set_object_state</c>,
///   TS-implemented multi-side <c>grab</c>/<c>fling</c> over C# primitives, <c>each_step</c> charging while carrying,
///   exact collision landing (wall, edge, occupant), expressions &amp; <c>slice("board")</c>, and save/load determinism.
/// </summary>
public sealed class BoardOccupantsAndTurnClockTests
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

    [Fact]
    public void PerActionTurnClockAdvancesOncePerActionTicksEachTurnUpkeepStepsActorsAndSurvivesSaveLoad()
    {
        using TempModules scratch = new();
        scratch.Module("turn-rules", "ruleset");
        scratch.Write("turn-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "track", "id": "energy", "name": "Energy", "max": "100" },
              { "type": "slot", "id": "ring", "name": "Ring", "kinds": ["ring"] },
              {
                "type": "condition",
                "id": "chilled",
                "name": "Chilled",
                "modifiers": [],
                "each_action_turn": [
                  { "op": "damage", "track": "hp", "amount": "1" }
                ]
              },
              {
                "type": "item",
                "id": "charger_ring",
                "name": "Charger Ring",
                "kind": "ring",
                "cost": 10,
                "currency": "coin",
                "weight": 0,
                "modifiers": [],
                "each_turn": [
                  { "op": "heal", "track": "energy", "amount": "2" }
                ]
              },
              {
                "type": "item",
                "id": "tonic",
                "name": "Tonic",
                "kind": "consumable",
                "cost": 5,
                "currency": "coin",
                "weight": 0,
                "use": {
                  "target": "self",
                  "operations": [{ "op": "heal", "track": "hp", "amount": "3" }],
                  "text": "You drink the tonic."
                }
              },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "class", "id": "ranger", "name": "Ranger", "actions": [], "levels": [{ "xp": 0, "hp": "30" }] }
            ]
            """);

        string artDir = scratch.Module("turn-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "sprite.png"), SolidPng(32, 32, 90, 120, 90));
        scratch.Write("turn-art/assets.json", """
            [
              { "type": "asset", "id": "critter", "media": "sheet", "file": "sprite.png", "frame_size": [32, 32], "faces": "right", "height": 1.0 }
            ]
            """);

        string campDir = scratch.Module("turn-camp", "campaign");
        scratch.Write("turn-camp/module.json", """
            {
              "format": 1,
              "id": "turn-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Turn Clock Fixture",
              "requires": [
                { "id": "turn-rules", "version": "^0.1.0" },
                { "id": "turn-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture.",
              "scripts": {
                "files": ["scripts/turn_tracker.ts"],
                "state": {
                  "hook_fires": 0,
                  "last_action": "",
                  "pokes": 0
                }
              }
            }
            """);
        scratch.Write("turn-camp/scripts/turn_tracker.ts", "// source stub for precompiled test script\n");
        scratch.Write("turn-camp/scripts/out/turn_tracker.js", """
            on("turn.after", (evt, state) => {
              set("hook_fires", state.hook_fires + 1);
              set("last_action", evt.action + ":" + String(evt.turn));
            });
            command("poke", (words, state) => {
              set("pokes", state.pokes + 1);
              say("Poked #" + String(state.pokes + 1));
            });
            command("peek", (words, state) => {
              say("Turns=" + String(read("campaign.turns")) + " Hooks=" + String(state.hook_fires) + " Last=" + state.last_action);
            });
            """);
        scratch.Write("turn-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Aria",
                  "creation": "turn-rules:std",
                  "levels": [{ "class": "turn-rules:ranger", "gain": 30 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 25, "max": 30 }, "energy": { "current": 10, "max": 100 } },
                  "balances": {},
                  "equipment": ["turn-rules:charger_ring"],
                  "pack": ["turn-rules:tonic"],
                  "conditions": ["turn-rules:chilled"]
                }
              },
              { "type": "event", "id": "scout_hi", "kind": "text", "text": "The scout nods." },
              {
                "type": "area",
                "id": "glade",
                "name": "Glade",
                "turn_mode": "per_action",
                "map": [
                  "+--+--+--+--+--+",
                  "|              |",
                  "+  +  +  +  +  +",
                  "|              |",
                  "+--+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "objects": [
                  {
                    "id": "bell",
                    "name": "Brass Bell",
                    "at": [1, 0],
                    "verbs": [{ "verb": "ring", "text": "The brass bell chimes." }]
                  }
                ],
                "actors": [
                  {
                    "id": "scout",
                    "name": "Patrol Scout",
                    "at": [4, 1],
                    "sprite": "turn-art:critter",
                    "event": "scout_hi",
                    "movement": "patrol",
                    "waypoints": [[4, 1], [3, 1], [2, 1], [1, 1], [0, 1]]
                  }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Turn Clock Test",
                "start": { "area": "glade", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(loaded.IsValid, string.Join(Environment.NewLine, loaded.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = loaded.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 11));
        runner.Begin(DeterministicRandom.Shared);

        // Read-only commands and refusals advance 0 turns and do NOT fire turn.after.
        runner.Execute("look", DeterministicRandom.Shared);
        runner.Execute("status", DeterministicRandom.Shared);
        runner.Execute("peek", DeterministicRandom.Shared);
        runner.Execute("north", DeterministicRandom.Shared); // wall refusal
        Assert.Equal(0, runner.State.ElapsedTurns);
        Assert.Equal(0, runner.State.ElapsedSteps);
        Assert.Equal(25m, runner.State.Party[0].Tracks["hp"].Current);
        Assert.Equal(10m, runner.State.Party[0].Tracks["energy"].Current);
        Assert.Equal(4, runner.Actors.InArea().Single().X);

        // 1. Move east -> Turn 1, Step 1, actor steps from x=4 to x=3, hp 25->24, energy 10->12.
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal(1, runner.State.ElapsedTurns);
        Assert.Equal(1, runner.State.ElapsedSteps);
        Assert.Equal(24m, runner.State.Party[0].Tracks["hp"].Current);
        Assert.Equal(12m, runner.State.Party[0].Tracks["energy"].Current);
        Assert.Equal(3, runner.Actors.InArea().Single().X);

        // 2. pass -> Turn 2, Step stays 1, actor steps to x=2, hp 24->23, energy 12->14.
        runner.Execute("pass", DeterministicRandom.Shared);
        Assert.Equal(2, runner.State.ElapsedTurns);
        Assert.Equal(1, runner.State.ElapsedSteps);
        Assert.Equal(23m, runner.State.Party[0].Tracks["hp"].Current);
        Assert.Equal(14m, runner.State.Party[0].Tracks["energy"].Current);
        Assert.Equal(2, runner.Actors.InArea().Single().X);

        // 3. Interact (`ring bell`) -> Turn 3, Step stays 1, actor steps to x=1.
        runner.Execute("ring bell", DeterministicRandom.Shared);
        Assert.Equal(3, runner.State.ElapsedTurns);
        Assert.Equal(1, runner.State.ElapsedSteps);
        Assert.Equal(1, runner.Actors.InArea().Single().X);

        // 4. Use consumable (`use 1 tonic`) -> Turn 4, Step stays 1, actor steps to x=0.
        runner.Execute("use 1 tonic", DeterministicRandom.Shared);
        Assert.Equal(4, runner.State.ElapsedTurns);
        Assert.Equal(1, runner.State.ElapsedSteps);
        Assert.Equal(0, runner.Actors.InArea().Single().X);

        // 5. Mutating custom TS command (`poke`) -> Turn 5, hook_fires == 5 (no double-firing!).
        runner.Execute("poke", DeterministicRandom.Shared);
        Assert.Equal(5, runner.State.ElapsedTurns);
        string peek = string.Join(" ", runner.Execute("peek", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("Turns=5 Hooks=5 Last=command:5", peek);

        // 6. Save and reload preserves ElapsedTurns and resumes seamlessly.
        string saved = SaveFile.ToJson(runner.State, loaded);
        List<ModuleDiagnostic> problems = [];
        CampaignState? reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "turns.save.json", loaded, problems);
        Assert.NotNull(reloadedState);
        Assert.Empty(problems);
        CampaignRunner resumed = new(rules, reloadedState!);
        Assert.Equal(5, resumed.State.ElapsedTurns);
        Assert.Equal(1, resumed.State.ElapsedSteps);
        resumed.Execute("pass", DeterministicRandom.Shared);
        Assert.Equal(6, resumed.State.ElapsedTurns);
        string peekAfterReload = string.Join(" ", resumed.Execute("peek", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("Turns=6 Hooks=6 Last=pass:6", peekAfterReload);
    }

    [Fact]
    public void GridBoardOccupantsCarryThrowSlideMultiCellFootprintAndSaveLoadAreDeterministic()
    {
        using TempModules scratch = new();
        scratch.Module("pz-rules", "ruleset");
        scratch.Write("pz-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "track", "id": "charge", "name": "Charge", "max": "10" },
              { "type": "slot", "id": "ring", "name": "Ring", "kinds": ["ring"] },
              {
                "type": "item",
                "id": "stride_band",
                "name": "Stride Band",
                "kind": "ring",
                "cost": 10,
                "currency": "coin",
                "weight": 0,
                "modifiers": [],
                "each_step": [
                  { "op": "heal", "track": "charge", "amount": "1" }
                ]
              },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "class", "id": "ranger", "name": "Ranger", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] }
            ]
            """);

        string artDir = scratch.Module("pz-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "tiles.png"), SolidPng(128, 32, 60, 100, 70));
        scratch.Write("pz-art/assets.json", """
            [
              { "type": "asset", "id": "sheet", "media": "sheet", "file": "tiles.png", "frame_size": [32, 32], "faces": "right", "height": 1.0 }
            ]
            """);

        string campDir = scratch.Module("pz-camp", "campaign");
        scratch.Write("pz-camp/module.json", """
            {
              "format": 1,
              "id": "pz-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Board Puzzle Fixture",
              "requires": [
                { "id": "pz-rules", "version": "^0.1.0" },
                { "id": "pz-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture.",
              "scripts": {
                "files": ["scripts/puzzle.ts"],
                "state": {
                  "flings": 0
                }
              }
            }
            """);
        scratch.Write("pz-camp/scripts/puzzle.ts", "// source stub for precompiled test script\n");
        scratch.Write("pz-camp/scripts/out/puzzle.js", """
            command("lift", (words, state) => {
              const board = slice("board");
              if (!board) return "no board";
              const px = board.party.x;
              const py = board.party.y;
              const liftable = board.objects.filter(o =>
                !o.attached && o.movable && o.tags.indexOf("liftable") >= 0 &&
                (Math.abs(o.x - px) + Math.abs(o.y - py) === 1));
              if (liftable.length === 0) return "nothing adjacent to lift.";
              for (const obj of liftable) {
                op({ op: "attach_object", id: obj.id });
              }
              say("Lifted " + String(liftable.length) + " pieces.");
            });
            command("fling", (words, state) => {
              const board = slice("board");
              if (!board || board.attached.length === 0) return "carrying nothing to fling.";
              for (const att of board.attached) {
                let dir = "north";
                if (att.dx > 0) dir = "east";
                else if (att.dx < 0) dir = "west";
                else if (att.dy > 0) dir = "south";
                else if (att.dy < 0) dir = "north";
                op({ op: "slide_object", id: att.id, direction: dir, max_distance: 20 });
              }
              set("flings", state.flings + 1);
              say("Flung all carried pieces.");
            });
            command("spawn-gem", (words, state) => {
              const x = Number(words[1]);
              const y = Number(words[2]);
              op({ op: "spawn_object", id: "gem_1", kind: "gem", name: "Forest Gem", at: [x, y], blocking: true, sprite: "pz-art:sheet", tags: ["liftable", "gem"], state: { power: "5" } });
            });
            command("burn-gem", (words, state) => {
              op({ op: "destroy_object", id: "gem_1" });
            });
            command("check-board-expr", (words, state) => {
              say("expr="
                + String(expr("attached_count()")) + "|"
                + String(expr("is_attached('tree_n')")) + "|"
                + String(expr("object_kind_at(4, 3)")) + "|"
                + String(expr("object_has_tag('tree_n', 'plant')")) + "|"
                + String(expr("object_state('tree_n', 'tier')")) + "|"
                + String(expr("object_state('gem_1', 'power')")));
            });
            """);
        scratch.Write("pz-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Ranger",
                  "creation": "pz-rules:std",
                  "levels": [{ "class": "pz-rules:ranger", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 }, "charge": { "current": 0, "max": 10 } },
                  "balances": {},
                  "equipment": ["pz-rules:stride_band"],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "tileset",
                "id": "ts",
                "name": "Forest Tiles",
                "sheet": "pz-art:sheet",
                "tiles": {
                  ".": { "name": "clearing", "tile": 0, "passable": true },
                  "#": { "name": "rock_wall", "tile": 1, "passable": false }
                }
              },
              { "type": "event", "id": "deer_hi", "kind": "text", "text": "The deer watches calmly." },
              {
                "type": "area",
                "id": "forest",
                "name": "Clearing 10x8",
                "view": "overhead",
                "turn_mode": "per_action",
                "board": { "objects_block": true, "carry_across_areas": true },
                "tilemap": {
                  "tileset": "ts",
                  "layers": [[
                    "....#.....",
                    "..........",
                    "..........",
                    "..........",
                    "..........",
                    "..........",
                    "..........",
                    ".........."
                  ]]
                },
                "entries": { "start": { "at": [4, 4], "facing": "north" } },
                "objects": [
                  { "id": "boulder", "kind": "boulder", "name": "Twin Boulder", "at": [1, 1], "footprint": [2, 1], "blocking": true, "movable": false, "tags": ["heavy"] },
                  { "id": "tree_n", "kind": "sapling", "name": "North Sapling", "at": [4, 3], "tags": ["liftable", "plant"], "states": { "tier": "1" } },
                  { "id": "tree_e", "kind": "sapling", "name": "East Sapling", "at": [5, 4], "tags": ["liftable", "plant"] },
                  { "id": "tree_w", "kind": "sapling", "name": "West Sapling", "at": [3, 4], "tags": ["liftable", "plant"] },
                  { "id": "pillar", "kind": "pillar", "name": "Stone Pillar", "at": [1, 6], "blocking": true, "movable": false }
                ],
                "actors": [
                  { "id": "deer", "name": "White Deer", "at": [8, 6], "sprite": "pz-art:sheet", "event": "deer_hi", "movement": "still" }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Board Puzzle Test",
                "start": { "area": "forest", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(loaded.IsValid, string.Join(Environment.NewLine, loaded.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = loaded.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        string RunTranscript(out CampaignRunner finalRunner)
        {
            CampaignRunner r = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42));
            List<string> lines = [];
            void Run(string cmd)
            {
                List<PlayFact> facts = r.Execute(cmd, DeterministicRandom.Shared);
                lines.Add($"> {cmd}");
                lines.AddRange(facts.Select(f => f.Describe()));
            }

            r.Begin(DeterministicRandom.Shared);

            // 1. Blocking object at (4, 3) refuses stepping north before grabbing.
            Run("north");
            Assert.Equal((4, 4), (r.State.X, r.State.Y));

            // 2. Multi-cell 2x1 boulder covers both (1, 1) and (2, 1).
            Assert.Equal("boulder", r.Board.BlockingAt(r.State.Area, 1, 1)?.Id);
            Assert.Equal("boulder", r.Board.BlockingAt(r.State.Area, 2, 1)?.Id);
            Assert.Null(r.Board.BlockingAt(r.State.Area, 3, 1));

            // 3. `lift` lifts all 3 adjacent liftable pieces (north, east, west) simultaneously!
            Run("lift");
            Assert.Equal(3, r.Board.AttachedIdsIn(r.State.Area).Count);
            string exprOut = string.Join(" ", r.Execute("check-board-expr", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("expr=3|true|sapling|true|1|", exprOut);

            // 4. Carry south 2 steps -> party moves (4,4)->(4,6), all 3 carried pieces move atomically,
            //    and Stride Band's `each_step` charges track from 0 -> 2!
            Run("south");
            Run("south");
            Assert.Equal((4, 6), (r.State.X, r.State.Y));
            Assert.Equal((4, 5), (r.Board.Find(r.State.Area, "tree_n")!.X, r.Board.Find(r.State.Area, "tree_n")!.Y));
            Assert.Equal((5, 6), (r.Board.Find(r.State.Area, "tree_e")!.X, r.Board.Find(r.State.Area, "tree_e")!.Y));
            Assert.Equal((3, 6), (r.Board.Find(r.State.Area, "tree_w")!.X, r.Board.Find(r.State.Area, "tree_w")!.Y));
            Assert.Equal(2m, r.State.Party[0].Tracks["charge"].Current);

            // 5. Save & reload mid-carry restores pieces, offsets, and runtime-spawned objects cleanly.
            Run("spawn-gem 7 2");
            Assert.Equal("gem", r.Board.Find(r.State.Area, "gem_1")?.Kind);
            string gemExpr = string.Join(" ", r.Execute("check-board-expr", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("|5", gemExpr);
            string saveJson = SaveFile.ToJson(r.State, loaded);
            List<ModuleDiagnostic> problems = [];
            CampaignState? reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "board.save.json", loaded, problems);
            Assert.NotNull(reloadedState);
            Assert.Empty(problems);
            r = new CampaignRunner(rules, reloadedState!);
            Assert.Equal(3, r.Board.AttachedIdsIn(r.State.Area).Count);
            Assert.Equal("gem", r.Board.Find(r.State.Area, "gem_1")?.Kind);

            // 6. Move west once (party (4,6)->(3,6), tree_w moves (3,6)->(2,6)); second west is REFUSED because tree_w would collide with pillar at (1,6)!
            Run("west");
            Assert.Equal((3, 6), (r.State.X, r.State.Y));
            Assert.Equal((2, 6), (r.Board.Find(r.State.Area, "tree_w")!.X, r.Board.Find(r.State.Area, "tree_w")!.Y));
            Run("west");
            Assert.Equal((3, 6), (r.State.X, r.State.Y)); // refused cleanly!

            // Move back east to (4,6) and `fling` all 3 carried pieces along their fixed sides:
            // - tree_n (from 4,5 north): stops at wall '#' at (4,0) -> lands on (4,1)!
            // - tree_e (from 5,6 east): stops before actor 'deer' at (8,6) -> lands on (7,6)!
            // - tree_w (from 3,6 west): stops before blocking object 'pillar' at (1,6) -> lands on (2,6)!
            Run("east");
            Run("fling");
            Assert.Empty(r.Board.AttachedIdsIn(r.State.Area));
            Assert.Equal((4, 1), (r.Board.Find(r.State.Area, "tree_n")!.X, r.Board.Find(r.State.Area, "tree_n")!.Y));
            Assert.Equal((7, 6), (r.Board.Find(r.State.Area, "tree_e")!.X, r.Board.Find(r.State.Area, "tree_e")!.Y));
            Assert.Equal((2, 6), (r.Board.Find(r.State.Area, "tree_w")!.X, r.Board.Find(r.State.Area, "tree_w")!.Y));

            // 7. Slide gem_1 north from (7,2) -> stops at room edge (7,0), then destroy it.
            List<PlayFact> slideFacts = [];
            ObjectSlideResult? edgeSlide = r.Board.Slide(r.State.Area, "gem_1", Facing.North, 20, slideFacts, out string? slideErr);
            Assert.Null(slideErr);
            Assert.NotNull(edgeSlide);
            Assert.Equal((7, 0), (edgeSlide!.ToX, edgeSlide.ToY));
            Assert.Equal("edge", edgeSlide.StoppedBy);

            Run("burn-gem");
            Assert.Null(r.Board.Find(r.State.Area, "gem_1"));

            // 8. Board slice projects exact live state.
            JsonObject slice = r.Board.ProjectBoardSlice(r.State.Area);
            Assert.Equal(10, slice["width"]!.GetValue<int>());
            Assert.Equal(8, slice["height"]!.GetValue<int>());
            Assert.Empty(slice["attached"]!.AsArray());

            finalRunner = r;
            return string.Join("\n", lines);
        }

        string transcript1 = RunTranscript(out _);
        string transcript2 = RunTranscript(out _);
        Assert.Equal(transcript1, transcript2);
    }
}
