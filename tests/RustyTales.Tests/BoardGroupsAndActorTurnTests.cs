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
/// Focused end-to-end regressions for Wave 2 (#11792 + #11793):
/// - #11792: 4-connected board object groups (<c>board_groups</c>, <c>has_group</c>, <c>group_count</c>,
///   <c>largest_group</c>), multi-cell piece counting once, TS-composed catalyst recipes, live
///   <c>area.doors[].open_when</c> passability gating, <c>slice("board")</c> groups/actors projection,
///   and save/load determinism.
/// - #11793: Turn-based exploration actor hooks (<c>actor.turn</c>, <c>movement: "script"</c>,
///   <c>acts_every_turns</c> persisted countdown, <c>initial_state</c>, <c>state_sprites</c> live sprite swap),
///   <c>move_actor</c>, <c>push_party</c>, <c>set_actor_state</c>, and <c>actor_behavior_state</c>.
/// </summary>
public sealed class BoardGroupsAndActorTurnTests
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
    public void BoardGroupsDetectConnectedComponentsDriveTsRecipesGateDoorsAndSurviveSaveLoad()
    {
        using TempModules scratch = new();
        scratch.Module("grp-rules", "ruleset");
        scratch.Write("grp-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "class", "id": "ranger", "name": "Ranger", "actions": [], "levels": [{ "xp": 0, "hp": "30" }] }
            ]
            """);

        string artDir = scratch.Module("grp-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "piece.png"), SolidPng(32, 32, 80, 180, 220));
        scratch.Write("grp-art/assets.json", """
            [
              { "type": "asset", "id": "piece", "media": "sheet", "file": "piece.png", "frame_size": [32, 32], "faces": "right", "height": 1.0 }
            ]
            """);

        string campDir = scratch.Module("grp-camp", "campaign");
        scratch.Write("grp-camp/module.json", """
            {
              "format": 1,
              "id": "grp-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Board Groups Fixture",
              "requires": [
                { "id": "grp-rules", "version": "^0.1.0" },
                { "id": "grp-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture.",
              "scripts": {
                "files": ["scripts/recipes.ts"],
                "state": {
                  "forges": 0
                }
              }
            }
            """);
        scratch.Write("grp-camp/scripts/recipes.ts", "// source stub for precompiled test script\n");
        scratch.Write("grp-camp/scripts/out/recipes.js", """
            command("shove", (words, state) => {
              if (words.length !== 3) return;
              op({ op: "slide_object", id: words[1], direction: words[2] });
            });

            command("nudge", (words, state) => {
              if (words.length !== 3) return;
              op({ op: "move_object", id: words[1], direction: words[2], steps: 1 });
            });

            command("probe-groups", (words, state) => {
              op({ op: "run_event", event: "grp-camp:probe_groups" });
            });

            // TS-composed group recipe: 3 connected 'ore' pieces adjacent to an 'anvil' catalyst
            // merge into one 'bar' piece while preserving the catalyst.
            on("turn.after", (evt, state) => {
              const board = slice("board");
              if (!board) return;
              const anvils = board.objects.filter((o) => o.kind === "anvil");
              if (anvils.length === 0) return;

              const oreGroups = board_groups("ore", 3);
              for (const g of oreGroups) {
                const touchingAnvil = g.cells.some((c) =>
                  anvils.some((a) => Math.abs(a.x - c.x) + Math.abs(a.y - c.y) === 1));
                if (!touchingAnvil) continue;

                const anchor = g.cells[0];
                for (const id of g.ids) {
                  op({ op: "destroy_object", id: id });
                }
                op({
                  op: "spawn_object",
                  id: "forged_bar_" + String(state.forges + 1),
                  kind: "bar",
                  name: "Forged Bar",
                  at: [anchor.x, anchor.y],
                  blocking: true,
                  tags: ["metal"],
                  sprite: "grp-art:piece"
                });
                set("forges", state.forges + 1);
                say("Three ores fuse at the anvil into a Forged Bar!");
                break;
              }
            });
            """);

        scratch.Write("grp-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "lyra",
                "character": {
                  "name": "Lyra",
                  "creation": "grp-rules:std",
                  "levels": [{ "class": "grp-rules:ranger", "gain": 30 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 30, "max": 30 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              { "type": "variable", "id": "has3", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "largest", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "count2", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "count3", "value_type": "number", "initial": "0" },
              {
                "type": "event",
                "id": "probe_groups",
                "kind": "set",
                "variable": "has3",
                "value": "has_group('crystal', 3)",
                "next": "probe_largest"
              },
              {
                "type": "event",
                "id": "probe_largest",
                "kind": "set",
                "variable": "largest",
                "value": "largest_group('crystal')",
                "next": "probe_count2"
              },
              {
                "type": "event",
                "id": "probe_count2",
                "kind": "set",
                "variable": "count2",
                "value": "group_count('crystal', 2)",
                "next": "probe_count3"
              },
              {
                "type": "event",
                "id": "probe_count3",
                "kind": "set",
                "variable": "count3",
                "value": "group_count('crystal', 3)"
              },
              {
                "type": "area",
                "id": "vault",
                "name": "Crystal Vault",
                "turn_mode": "per_action",
                "board": { "objects_block": true },
                "map": [
                  "+--+--+--+--+--+--+--+--+--+--+",
                  "|                             |",
                  "+--+--+--+--+--+DD+--+--+--+--+",
                  "|                             |",
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|                             |",
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|                             |",
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|                             |",
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|                             |",
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|                             |",
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|                             |",
                  "+--+--+--+--+--+--+--+--+--+--+"
                ],
                "doors": [
                  { "id": "north_gate", "at": [5, 1], "facing": "north", "locked": true, "open_when": "has_group('crystal', 3)" }
                ],
                "objects": [
                  { "id": "c1", "name": "Wide Crystal", "kind": "crystal", "at": [1, 3], "footprint": [2, 1], "blocking": true, "movable": true, "tags": ["crystal"], "sprite": "grp-art:piece" },
                  { "id": "c2", "name": "Crystal Two", "kind": "crystal", "at": [3, 3], "blocking": true, "movable": true, "tags": ["crystal"], "sprite": "grp-art:piece" },
                  { "id": "c3", "name": "Crystal Three", "kind": "crystal", "at": [6, 3], "blocking": true, "movable": true, "tags": ["crystal"], "sprite": "grp-art:piece" },
                  { "id": "c4", "name": "Loose Crystal", "kind": "crystal", "at": [8, 6], "blocking": true, "movable": true, "tags": ["crystal"], "sprite": "grp-art:piece" },
                  { "id": "anvil", "name": "Rune Anvil", "kind": "anvil", "at": [1, 6], "blocking": true, "movable": false, "tags": ["catalyst"], "sprite": "grp-art:piece" },
                  { "id": "o1", "name": "Ore A", "kind": "ore", "at": [2, 6], "blocking": true, "movable": true, "tags": ["ore"], "sprite": "grp-art:piece" },
                  { "id": "o2", "name": "Ore B", "kind": "ore", "at": [3, 6], "blocking": true, "movable": true, "tags": ["ore"], "sprite": "grp-art:piece" },
                  { "id": "o3", "name": "Ore C", "kind": "ore", "at": [6, 6], "blocking": true, "movable": true, "tags": ["ore"], "sprite": "grp-art:piece" }
                ],
                "entries": {
                  "start": { "at": [5, 1], "facing": "north" }
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Group Test",
                "start": { "area": "vault", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["lyra"]
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(loaded.IsValid, string.Join(Environment.NewLine, loaded.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = loaded.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 77));
        runner.Begin(DeterministicRandom.Shared);

        // Multi-cell crystal c1 (at [1,3]..[2,3]) touches c2 (at [3,3]) -> group of 2 distinct objects (NOT 3 cells!).
        // Loose crystal c3 (at [6,3]) and c4 (at [8,6]) are separate.
        runner.Execute("probe-groups", DeterministicRandom.Shared);
        Assert.False(runner.State.Variables["has3"].Boolean);
        Assert.Equal(2m, runner.State.Variables["largest"].Number);
        Assert.Equal(1m, runner.State.Variables["count2"].Number);
        Assert.Equal(0m, runner.State.Variables["count3"].Number);

        // Door at (5,1) north is locked while crystal group < 3.
        List<PlayFact> blockedDoor = runner.Execute("north", DeterministicRandom.Shared);
        Assert.Contains(blockedDoor, f => f is RefusedFact);
        Assert.Equal((5, 1), (runner.State.X, runner.State.Y));

        // Only 2 ores touch the anvil (o1 at [2,6], o2 at [3,6]) -> recipe must NOT fire on pass.
        runner.Execute("pass", DeterministicRandom.Shared);
        Assert.NotNull(runner.Board.Find(runner.State.Area, "o1"));
        Assert.NotNull(runner.Board.Find(runner.State.Area, "o2"));
        Assert.Null(runner.Board.Find(runner.State.Area, "forged_bar_1"));

        // Slide o3 west from [6,6] -> stops at [4,6], forming a 3-ore group touching the anvil!
        // TS turn.after destroys o1, o2, o3, preserves anvil, and spawns forged_bar_1!
        List<PlayFact> forgeFacts = runner.Execute("shove o3 west", DeterministicRandom.Shared);
        Assert.Contains(forgeFacts, f => f.Describe().Contains("Forged Bar", StringComparison.Ordinal));
        Assert.Null(runner.Board.Find(runner.State.Area, "o1"));
        Assert.Null(runner.Board.Find(runner.State.Area, "o2"));
        Assert.Null(runner.Board.Find(runner.State.Area, "o3"));
        Assert.NotNull(runner.Board.Find(runner.State.Area, "anvil"));
        Assert.NotNull(runner.Board.Find(runner.State.Area, "forged_bar_1"));

        // Slide c3 west from [6,3] -> stops at [4,3], touching c2 (which touches 2x1 c1) -> crystal group of 3!
        runner.Execute("shove c3 west", DeterministicRandom.Shared);
        runner.Execute("probe-groups", DeterministicRandom.Shared);
        Assert.True(runner.State.Variables["has3"].Boolean);
        Assert.Equal(3m, runner.State.Variables["largest"].Number);
        Assert.Equal(1m, runner.State.Variables["count3"].Number);

        // Check slice("board") includes groups array with the 3-crystal group.
        JsonObject boardSlice = runner.Board.ProjectBoardSlice(runner.State.Area);
        JsonArray groupsArr = boardSlice["groups"]!.AsArray();
        Assert.Contains(groupsArr, g => g!["key"]!.GetValue<string>() == "crystal" && g["count"]!.GetValue<int>() == 3);

        // Door now opens live via open_when -> party steps north into (5,0)!
        List<PlayFact> enteredVault = runner.Execute("north", DeterministicRandom.Shared);
        Assert.DoesNotContain(enteredVault, f => f is RefusedFact);
        Assert.Equal((5, 0), (runner.State.X, runner.State.Y));

        // Step back south, save & reload, verify gate still open and forged bar persisted.
        runner.Execute("south", DeterministicRandom.Shared);
        Assert.Equal((5, 1), (runner.State.X, runner.State.Y));
        string saved = SaveFile.ToJson(runner.State, loaded);
        List<ModuleDiagnostic> problems = [];
        CampaignState? reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "groups.save.json", loaded, problems);
        Assert.NotNull(reloadedState);
        Assert.Empty(problems);
        CampaignRunner reloaded = new(rules, reloadedState!);
        Assert.NotNull(reloaded.Board.Find(reloaded.State.Area, "forged_bar_1"));
        Assert.True(reloaded.Board.HasGroup(reloaded.State.Area, "crystal", 3));

        // Nudge c3 east away from c2 -> crystal group drops back to 2 -> door closes again!
        reloaded.Execute("nudge c3 east", DeterministicRandom.Shared);
        Assert.False(reloaded.Board.HasGroup(reloaded.State.Area, "crystal", 3));
        List<PlayFact> reclosed = reloaded.Execute("north", DeterministicRandom.Shared);
        Assert.Contains(reclosed, f => f is RefusedFact);
        Assert.Equal((5, 1), (reloaded.State.X, reloaded.State.Y));
    }

    [Fact]
    public void TurnBasedActorHooksDriveEaterPusherMutatorFollowerWithSpriteSwapAndCadenceSaveLoad()
    {
        using TempModules scratch = new();
        scratch.Module("act-rules", "ruleset");
        scratch.Write("act-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "class", "id": "ranger", "name": "Ranger", "actions": [], "levels": [{ "xp": 0, "hp": "30" }] }
            ]
            """);

        string artDir = scratch.Module("act-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "larva.png"), SolidPng(32, 32, 180, 220, 90));
        File.WriteAllBytes(Path.Combine(artDir, "adult.png"), SolidPng(32, 32, 220, 80, 180));
        File.WriteAllBytes(Path.Combine(artDir, "piece.png"), SolidPng(32, 32, 120, 120, 220));
        scratch.Write("act-art/assets.json", """
            [
              { "type": "asset", "id": "larva", "media": "sheet", "file": "larva.png", "frame_size": [32, 32], "faces": "right", "height": 1.0 },
              { "type": "asset", "id": "adult", "media": "sheet", "file": "adult.png", "frame_size": [32, 32], "faces": "right", "height": 1.0 },
              { "type": "asset", "id": "piece", "media": "sheet", "file": "piece.png", "frame_size": [32, 32], "faces": "right", "height": 1.0 }
            ]
            """);

        string campDir = scratch.Module("act-camp", "campaign");
        scratch.Write("act-camp/module.json", """
            {
              "format": 1,
              "id": "act-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Actor Hooks Fixture",
              "requires": [
                { "id": "act-rules", "version": "^0.1.0" },
                { "id": "act-art", "version": "^0.1.0" }
              ],
              "provenance": "Test fixture.",
              "scripts": {
                "files": ["scripts/actors.ts"],
                "state": {
                  "eater_digest": 0,
                  "mutator_turns": 0,
                  "gems": 0
                }
              }
            }
            """);
        scratch.Write("act-camp/scripts/actors.ts", "// source stub for precompiled test script\n");
        scratch.Write("act-camp/scripts/out/actors.js", """
            command("probe-mutator", (words, state) => {
              op({ op: "run_event", event: "act-camp:probe_mutator" });
            });

            on("actor.turn", (e, state) => {
              const board = slice("board");
              if (!board) return;

              // 1. Eater/producer: eats adjacent 'food' piece, digests for 1 turn, then produces a 'gem'.
              if (e.actor === "eater") {
                if (e.state === "digesting") {
                  if (state.eater_digest <= 1) {
                    const gx = e.x + 1;
                    const gy = e.y;
                    op({
                      op: "spawn_object",
                      id: "gem_" + String(state.gems + 1),
                      kind: "gem",
                      name: "Gem",
                      at: [gx, gy],
                      blocking: true,
                      tags: ["gem"],
                      sprite: "act-art:piece"
                    });
                    set("gems", state.gems + 1);
                    set("eater_digest", 0);
                    op({ op: "set_actor_state", actor: "eater", state: "hungry" });
                  } else {
                    set("eater_digest", state.eater_digest - 1);
                  }
                  return;
                }

                const food = board.objects.find((o) =>
                  o.tags.includes("food") && Math.abs(o.x - e.x) + Math.abs(o.y - e.y) === 1);
                if (food) {
                  op({ op: "destroy_object", id: food.id });
                  op({ op: "set_actor_state", actor: "eater", state: "digesting" });
                  set("eater_digest", 1);
                }
                return;
              }

              // 2. Pusher: when adjacent to party, pushes party 1 cell away from pusher.
              if (e.actor === "pusher" && e.distance === 1) {
                const dx = e.party_x - e.x;
                const dy = e.party_y - e.y;
                const dir = dx > 0 ? "east" : dx < 0 ? "west" : dy > 0 ? "south" : "north";
                op({ op: "push_party", direction: dir, distance: 1 });
                return;
              }

              // 3. Mutator (acts_every_turns: 2): hatches from larva -> adult on its first scheduled turn.
              if (e.actor === "mutator") {
                set("mutator_turns", state.mutator_turns + 1);
                if (e.state === "larva") {
                  op({ op: "set_actor_state", actor: "mutator", state: "adult" });
                }
                return;
              }

              // 4. Follower: steps toward the party each turn, respecting walls and blocking pieces.
              if (e.actor === "follower" && e.distance > 1) {
                op({ op: "move_actor", actor: "follower", direction: "toward_party", steps: 1 });
              }
            });
            """);

        scratch.Write("act-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "tarin",
                "character": {
                  "name": "Tarin",
                  "creation": "act-rules:std",
                  "levels": [{ "class": "act-rules:ranger", "gain": 30 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 30, "max": 30 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              { "type": "variable", "id": "mutator_stage", "value_type": "text", "initial": "''" },
              {
                "type": "event",
                "id": "probe_mutator",
                "kind": "set",
                "variable": "mutator_stage",
                "value": "actor_behavior_state('mutator')"
              },
              {
                "type": "area",
                "id": "meadow",
                "name": "Puzzle Meadow",
                "turn_mode": "per_action",
                "board": { "objects_block": true },
                "map": [
                  "+--+--+--+--+--+--+--+--+",
                  "|                       |",
                  "+  +  +  +  +  +  +  +  +",
                  "|                       |",
                  "+  +  +  +  +  +  +  +  +",
                  "|                       |",
                  "+  +  +  +  +  +  +  +  +",
                  "|                       |",
                  "+  +  +  +  +  +  +  +  +",
                  "|                       |",
                  "+  +  +  +  +  +  +  +  +",
                  "|                       |",
                  "+--+--+--+--+--+--+--+--+"
                ],
                "objects": [
                  { "id": "berry", "name": "Berry", "kind": "berry", "at": [1, 1], "blocking": true, "movable": true, "tags": ["food"], "sprite": "act-art:piece" },
                  { "id": "boulder", "name": "Boulder", "kind": "boulder", "at": [6, 3], "blocking": true, "movable": false, "tags": ["rock"], "sprite": "act-art:piece" }
                ],
                "actors": [
                  { "id": "eater", "name": "Nibbler", "at": [0, 1], "sprite": "act-art:larva", "movement": "script", "initial_state": "hungry", "acts_every_turns": 1 },
                  { "id": "pusher", "name": "Bumper", "at": [3, 3], "sprite": "act-art:adult", "movement": "script", "acts_every_turns": 1 },
                  {
                    "id": "mutator",
                    "name": "Chrysalis",
                    "at": [0, 5],
                    "sprite": "act-art:larva",
                    "movement": "script",
                    "acts_every_turns": 2,
                    "initial_state": "larva",
                    "state_sprites": {
                      "larva": "act-art:larva",
                      "adult": "act-art:adult"
                    }
                  },
                  { "id": "follower", "name": "Pup", "at": [7, 5], "sprite": "act-art:larva", "movement": "script", "acts_every_turns": 1 }
                ],
                "entries": {
                  "start": { "at": [4, 3], "facing": "west" }
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Actor Hook Test",
                "start": { "area": "meadow", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["tarin"]
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(loaded.IsValid, string.Join(Environment.NewLine, loaded.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = loaded.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 99));
        runner.Begin(DeterministicRandom.Shared);

        // Initial checks: mutator is in larva state with larva sprite and countdown 2.
        ActiveActor initialMutator = runner.Actors.InArea().Single(a => a.Id == "mutator");
        Assert.Equal("larva", initialMutator.BehaviorState);
        Assert.Equal("act-art:larva", initialMutator.Sprite.QualifiedId);
        Assert.Equal(2, initialMutator.ActsEveryTurns);
        Assert.Equal(2, initialMutator.TurnsUntilAct);

        // Turn 1 (pass):
        // - Eater eats berry at [1,1], becomes 'digesting'
        // - Pusher at [3,3] is adjacent to party at [4,3] -> pushes party east to [5,3]!
        // - Mutator (acts_every_turns: 2) decrements countdown 2 -> 1 and skips turn!
        // - Follower at [7,5] steps 1 cell closer to party at [5,3].
        List<PlayFact> turn1 = runner.Execute("pass", DeterministicRandom.Shared);
        Assert.Null(runner.Board.Find(runner.State.Area, "berry"));
        Assert.Equal("digesting", runner.Actors.BehaviorStateOf(runner.State.Area, "eater"));
        Assert.Contains(turn1, f => f is PartyPushedFact pushed && pushed.Direction == "east" && pushed.ToX == 5 && pushed.ToY == 3);
        Assert.Equal((5, 3), (runner.State.X, runner.State.Y));

        ActiveActor midMutator = runner.Actors.InArea().Single(a => a.Id == "mutator");
        Assert.Equal("larva", midMutator.BehaviorState);
        Assert.Equal(1, midMutator.TurnsUntilAct);

        ActiveActor follower1 = runner.Actors.InArea().Single(a => a.Id == "follower");
        Assert.Equal(3, Math.Abs(follower1.X - 5) + Math.Abs(follower1.Y - 3));

        // Save and reload mid-cadence (while mutator's countdown is 1 and eater is digesting)!
        string saved = SaveFile.ToJson(runner.State, loaded);
        List<ModuleDiagnostic> problems = [];
        CampaignState? reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "actors.save.json", loaded, problems);
        Assert.NotNull(reloadedState);
        Assert.Empty(problems);
        CampaignRunner reloaded = new(rules, reloadedState!);

        ActiveActor reloadedMutator = reloaded.Actors.InArea().Single(a => a.Id == "mutator");
        Assert.Equal("larva", reloadedMutator.BehaviorState);
        Assert.Equal(1, reloadedMutator.TurnsUntilAct);
        Assert.Equal("digesting", reloaded.Actors.BehaviorStateOf(reloaded.State.Area, "eater"));

        // Turn 2 (after reload):
        // - Eater finishes digesting, spawns gem_1 at [1,1], returns to 'hungry'
        // - Mutator countdown hits 1 -> fires actor.turn -> transitions to 'adult' with live sprite swap to act-art:adult!
        // - Follower steps 1 cell closer to party at [5,3] (never stepping onto boulder at [6,3]!).
        reloaded.Execute("pass", DeterministicRandom.Shared);
        Assert.NotNull(reloaded.Board.Find(reloaded.State.Area, "gem_1"));
        Assert.Equal("hungry", reloaded.Actors.BehaviorStateOf(reloaded.State.Area, "eater"));

        ActiveActor adultMutator = reloaded.Actors.InArea().Single(a => a.Id == "mutator");
        Assert.Equal("adult", adultMutator.BehaviorState);
        Assert.Equal("act-art:adult", adultMutator.Sprite.QualifiedId);
        Assert.Equal(2, adultMutator.TurnsUntilAct);

        // Verify actor_behavior_state('mutator') expression evaluates to "adult".
        reloaded.Execute("probe-mutator", DeterministicRandom.Shared);
        Assert.Equal("adult", reloaded.State.Variables["mutator_stage"].Text);

        ActiveActor follower2 = reloaded.Actors.InArea().Single(a => a.Id == "follower");
        Assert.NotEqual((6, 3), (follower2.X, follower2.Y)); // Boulder blocked [6,3]
        Assert.Equal(1, Math.Abs(follower2.X - 5) + Math.Abs(follower2.Y - 3)); // 2 turns after turn1 (pass + probe-mutator): dist 3 -> 2 -> 1!

        // Verify slice("board").actors carries live behavior state, sprite, and cadence fields.
        JsonObject boardSlice = reloaded.Board.ProjectBoardSlice(reloaded.State.Area);
        JsonArray actorsArr = boardSlice["actors"]!.AsArray();
        JsonNode? mutatorNode = actorsArr.Single(a => a!["id"]!.GetValue<string>() == "mutator");
        Assert.Equal("adult", mutatorNode!["state"]!.GetValue<string>());
        Assert.Equal("act-art:adult", mutatorNode["sprite"]!.GetValue<string>());
        Assert.Equal(2, mutatorNode["acts_every_turns"]!.GetValue<int>());
        Assert.Equal(1, mutatorNode["turns_until_act"]!.GetValue<int>()); // decremented on probe-mutator turn

        // On another pass, follower stays adjacent (does not overwrite party) and eater stays idle (no food left).
        reloaded.Execute("pass", DeterministicRandom.Shared);
        ActiveActor follower3 = reloaded.Actors.InArea().Single(a => a.Id == "follower");
        Assert.Equal((follower2.X, follower2.Y), (follower3.X, follower3.Y));
        Assert.NotEqual((5, 3), (follower3.X, follower3.Y));
        Assert.Null(reloaded.Board.Find(reloaded.State.Area, "gem_2"));
    }
}
