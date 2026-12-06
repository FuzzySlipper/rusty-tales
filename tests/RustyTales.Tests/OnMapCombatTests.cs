using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using Xunit;

namespace RustyTales.Tests;

public sealed class OnMapCombatTests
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

    private static CampaignRunner Start(ModuleSet set, ulong seed = 42UL)
    {
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static void WriteFixtureModules(
        string root,
        string? extraAreaJson = null,
        string? campaignOverrides = null,
        string? hostileActorsJson = null)
    {
        string rulesDir = Path.Combine(root, "corridor-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "corridor-rules", "kind": "ruleset", "version": "1.0.0", "title": "Corridor Fixture Rules", "requires": [], "provenance": "Original test fixture." }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 30, "default": 12 },
              { "type": "attribute", "id": "aim", "name": "Aim", "min": 1, "max": 30, "default": 12 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "derived", "id": "defense", "name": "Defense", "value": "10" },
              { "type": "derived", "id": "move_speed", "name": "Speed", "value": "3" },
              { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true },
              { "type": "track", "id": "mp", "name": "Mana", "max": "12" },
              { "type": "condition", "id": "poisoned", "name": "Poisoned", "tags": ["poison"], "modifiers": [] },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "default": true,
                "attributes": ["might", "aim"],
                "attribute_roll": "3d6",
                "assignment": "in-order"
              },
              {
                "type": "advancement",
                "id": "xp_levels",
                "name": "XP",
                "kind": "experience",
                "experience": "class",
                "experience_to": "survivors",
                "training": { "cost": "0", "currency": "coin", "days": "1" }
              },
              {
                "type": "check",
                "id": "auto_hit",
                "name": "Strike Roll",
                "roll": "1d20",
                "bonus": "10",
                "target": "target.defense",
                "succeeds": "at-least"
              },
              {
                "type": "action",
                "id": "weapon_strike",
                "name": "Weapon Strike",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "use.range",
                "parameters": ["damage", "range"],
                "check": "auto_hit",
                "outcomes": {
                  "success": [
                    { "op": "damage", "track": "hp", "amount": "use.damage", "damage_type": "physical" }
                  ]
                }
              },
              {
                "type": "action",
                "id": "fire_volley",
                "name": "Flame Burst",
                "cost": { "action": 1 },
                "target": "all_enemies",
                "range": "4",
                "always": [
                  { "op": "damage", "track": "hp", "amount": "6", "damage_type": "fire" }
                ]
              },
              {
                "type": "action",
                "id": "monster_hit",
                "name": "Claw",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "use.range",
                "parameters": ["damage", "range"],
                "always": [
                  { "op": "damage", "track": "hp", "amount": "use.damage", "damage_type": "physical" }
                ]
              },
              {
                "type": "spell",
                "id": "flame_burst",
                "name": "Flame Burst",
                "lists": { "arcanist": 1 },
                "range": "4 tiles",
                "duration": "instantaneous",
                "area": "enemy group",
                "casting_time": "1 action",
                "description": "Scorches every monster in the target pack for 6 fire damage.",
                "cost": { "mp": "4" },
                "effect": { "action": "fire_volley" }
              },
              {
                "type": "item",
                "id": "blade",
                "name": "Short Blade",
                "kind": "weapon",
                "cost": 10,
                "currency": "coin",
                "weight": 2,
                "parameters": { "damage": "6", "range": "1" }
              },
              {
                "type": "item",
                "id": "bow",
                "name": "Hunting Bow",
                "kind": "weapon",
                "cost": 20,
                "currency": "coin",
                "weight": 2,
                "parameters": { "damage": "5", "range": "4" }
              },
              {
                "type": "class",
                "id": "scout",
                "name": "Scout",
                "levels": [
                  { "xp": 0, "hp": "24" },
                  { "xp": 500, "hp": "1d8" }
                ],
                "actions": [
                  { "action": "weapon_strike", "from_item": "weapon" }
                ]
              },
              {
                "type": "class",
                "id": "arcanist",
                "name": "Arcanist",
                "levels": [
                  { "xp": 0, "hp": "18" },
                  { "xp": 500, "hp": "1d6" }
                ],
                "actions": [
                  { "action": "weapon_strike", "from_item": "weapon" }
                ]
              },
              {
                "type": "loot-table",
                "id": "goblin_pouch",
                "name": "Goblin Pouch",
                "currency": "coin",
                "amount": "12"
              },
              {
                "type": "monster",
                "id": "goblin",
                "name": "Goblin",
                "xp": 25,
                "tracks": { "hp": "10", "mp": "0" },
                "stats": { "might": 10, "aim": 10, "defense": 10, "move_speed": 3 },
                "loot_table": "goblin_pouch",
                "actions": [
                  { "action": "monster_hit", "name": "Rusty Dirk", "damage": "3", "range": "1" }
                ]
              },
              {
                "type": "monster",
                "id": "slinger",
                "name": "Goblin Slinger",
                "xp": 30,
                "tracks": { "hp": "12", "mp": "0" },
                "stats": { "might": 10, "aim": 12, "defense": 10, "move_speed": 3 },
                "loot_table": "goblin_pouch",
                "actions": [
                  { "action": "monster_hit", "name": "Stone Sling", "damage": "2", "range": "3" }
                ]
              },
              {
                "type": "monster",
                "id": "titan",
                "name": "Corridor Titan",
                "xp": 100,
                "tracks": { "hp": "80", "mp": "0" },
                "stats": { "might": 25, "aim": 20, "defense": 12, "move_speed": 3 },
                "actions": [
                  { "action": "monster_hit", "name": "Crushing Blow", "damage": "60", "range": "2" }
                ]
              },
              {
                "type": "combat",
                "id": "skirmish",
                "name": "Skirmish",
                "initiative": "1d10",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "round_seconds": 6,
                "budget": [ { "id": "action", "per_turn": 1 } ],
                "track": "hp",
                "defeated": "self.hp <= 0",
                "presentation": "first_person"
              }
            ]
            """);

        string artDir = Path.Combine(root, "corridor-art");
        Directory.CreateDirectory(artDir);
        byte[] spritePng = SolidPng(16, 16, 200, 70, 70);
        byte[] wallPng = SolidPng(512, 128, 100, 100, 110);
        File.WriteAllBytes(Path.Combine(artDir, "goblin.png"), spritePng);
        File.WriteAllBytes(Path.Combine(artDir, "wall.png"), wallPng);
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            { "format": 1, "id": "corridor-art", "kind": "assets", "version": "1.0.0", "title": "Corridor Art", "requires": [], "provenance": "Original test fixture." }
            """);
        File.WriteAllText(Path.Combine(artDir, "assets.json"), """
            [
              { "type": "asset", "id": "goblin_sprite", "media": "sheet", "file": "goblin.png", "frame_size": [16, 16], "faces": "right", "height": 1 },
              {
                "type": "asset",
                "id": "stone_wall",
                "media": "image",
                "file": "wall.png",
                "regions": {
                  "wall": [0, 0, 128, 128],
                  "door": [128, 0, 128, 128],
                  "floor": [256, 0, 128, 128],
                  "ceiling": [384, 0, 128, 128]
                }
              }
            ]
            """);

        string campDir = Path.Combine(root, "corridor-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "corridor-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Corridor Trial",
              "provenance": "Original test fixture.",
              "requires": [
                { "id": "corridor-rules", "version": "^1.0.0" },
                { "id": "corridor-art", "version": "^1.0.0" }
              ]
            }
            """);

        string actorsBlock = hostileActorsJson ?? """
              {
                "id": "corridor_goblin",
                "name": "Corridor Goblin",
                "at": [3, 0],
                "sprite": "corridor-art:goblin_sprite",
                "movement": "chase",
                "monster": "corridor-rules:goblin",
                "aggro_range": 4,
                "on_defeat": "mark_cleared"
              },
              {
                "id": "hidden_goblin",
                "name": "Hidden Lurker",
                "at": [2, 1],
                "sprite": "corridor-art:goblin_sprite",
                "movement": "still",
                "monster": "corridor-rules:goblin"
              }
            """;

        File.WriteAllText(Path.Combine(campDir, "campaign.json"), $$"""
            [
              { "type": "variable", "id": "corridor_cleared", "value_type": "boolean", "initial": "false" },
              {
                "type": "npc",
                "id": "archer",
                "character": {
                  "name": "Vex",
                  "creation": "corridor-rules:standard",
                  "levels": [{ "class": "corridor-rules:scout", "gain": 24 }],
                  "experience": 0,
                  "attributes": { "might": 12, "aim": 16 },
                  "tracks": { "hp": { "current": 24, "max": 24 }, "mp": { "current": 12, "max": 12 } },
                  "balances": { "coin": 50 },
                  "equipment": ["corridor-rules:bow", "corridor-rules:blade"],
                  "pack": [],
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "npc",
                "id": "mage",
                "character": {
                  "name": "Lyra",
                  "creation": "corridor-rules:standard",
                  "levels": [{ "class": "corridor-rules:arcanist", "gain": 18 }],
                  "experience": 0,
                  "attributes": { "might": 10, "aim": 14 },
                  "tracks": { "hp": { "current": 18, "max": 18 }, "mp": { "current": 12, "max": 12 } },
                  "balances": { "coin": 20 },
                  "equipment": ["corridor-rules:blade"],
                  "pack": [],
                  "spells": ["corridor-rules:flame_burst"],
                  "conditions": []
                }
              },
              {
                "type": "event",
                "id": "mark_cleared",
                "kind": "set",
                "variable": "corridor_cleared",
                "value": "true",
                "next": "cleared_msg"
              },
              {
                "type": "event",
                "id": "cleared_msg",
                "kind": "text",
                "text": "The corridor stands clear!"
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Stone Corridor",
                "view": "first_person",
                "wall_set": "corridor-art:stone_wall",
                "map": [
                  "+--+--+--+--+--+",
                  "|              |",
                  "+--+--+--+--+  +",
                  "|  |           |",
                  "+--+--+--+--+--+"
                ],
                "entries": {
                  "start": { "at": [0, 0], "facing": "east" }
                },
                "actors": [
                  {{actorsBlock}}
                ]
              }
              {{(extraAreaJson is null ? "" : "," + extraAreaJson)}},
              {
                "type": "campaign",
                "id": "main",
                "name": "Corridor Trial",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["archer", "mage"]
                {{(campaignOverrides is null ? "" : "," + campaignOverrides)}}
              }
            ]
            """);
    }

    private static ModuleSet LoadValid(string root)
    {
        ModuleSet set = ModuleLoader.Load(Path.Combine(root, "corridor-camp"), [root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        return set;
    }

    [Fact]
    public void RangedShootAndCorridorLosInFirstPerson()
    {
        using TempModules scratch = new();
        WriteFixtureModules(scratch.Root);
        ModuleSet set = LoadValid(scratch.Root);
        CampaignRunner runner = Start(set, 42UL);

        // 1. LOS check: corridor_goblin at [3,0] is visible down the corridor; hidden_goblin at [2,1] is behind a wall!
        IReadOnlyList<VisibleHostile> visible = runner.VisibleHostiles();
        Assert.Single(visible);
        Assert.Equal("corridor_goblin", visible[0].Actor.Id);
        Assert.Equal(3, visible[0].Distance);
        Assert.Equal(Facing.East, visible[0].Direction);

        IReadOnlyList<PlayFact> lookFacts = runner.Execute("look", DeterministicRandom.Shared);
        string lookText = string.Join(" ", Assert.Single(lookFacts.OfType<LookFact>()).Sides);
        Assert.Contains("Corridor Goblin", lookText, StringComparison.Ordinal);
        Assert.DoesNotContain("Hidden Lurker", lookText, StringComparison.Ordinal);

        // Attempting to target a hidden enemy behind a wall is refused.
        IReadOnlyList<PlayFact> badTarget = runner.Execute("shoot 1 hidden_goblin", DeterministicRandom.Shared);
        Assert.Contains(badTarget, f => f is RefusedFact);

        // Attempting melee-only member 2 (only Short Blade, range 1) from distance 3 is refused cleanly.
        IReadOnlyList<PlayFact> outOfRange = runner.Execute("attack 2 corridor_goblin", DeterministicRandom.Shared);
        Assert.Contains(outOfRange, f => f is RefusedFact r && r.Reason.Contains("out of range", StringComparison.OrdinalIgnoreCase));

        // 2. Member 1 (Vex with Hunting Bow, range 4) shoots corridor_goblin (10 HP, bow deals 5):
        //    Goblin drops to 5 HP and chases 1 tile closer ([3,0] -> [2,0]) without double-attacking.
        IReadOnlyList<PlayFact> shot1 = runner.Execute("shoot 1 corridor_goblin", DeterministicRandom.Shared);
        Assert.DoesNotContain(shot1, f => f is RefusedFact);
        VisibleHostile afterShot1 = runner.VisibleHostiles().Single();
        Assert.Equal(5, afterShot1.LeadHp);
        Assert.Equal(2, afterShot1.Distance);

        // 3. Second shot kills Corridor Goblin (5 -> 0 HP): awards 25 XP, rolls 12 coin loot, removes actor, fires on_defeat!
        decimal coinBefore = runner.State.Party.Sum(c => c.Balances.GetValueOrDefault("coin"));
        IReadOnlyList<PlayFact> shot2 = runner.Execute("shoot 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(shot2, f => f is RefusedFact);
        Assert.Empty(runner.VisibleHostiles());
        Assert.DoesNotContain(runner.ActorsInArea(), a => a.Id == "corridor_goblin");
        Assert.True(runner.State.Variables["corridor_cleared"].Boolean);
        Assert.Contains(shot2, f => f is TextFact t && t.Text.Contains("The corridor stands clear!", StringComparison.Ordinal));
        Assert.Contains(shot2, f => f is TreasureFact);
        Assert.True(runner.State.Party.Sum(c => c.Balances.GetValueOrDefault("coin")) > coinBefore);
        Assert.True(runner.State.Party[0].Experience > 0);
    }

    [Fact]
    public void MultiMonsterPackAoESpellAndQuickFight()
    {
        using TempModules scratch = new();
        WriteFixtureModules(
            scratch.Root,
            hostileActorsJson: """
              {
                "id": "sling_pack",
                "name": "Goblin Slingers",
                "at": [2, 0],
                "sprite": "corridor-art:goblin_sprite",
                "movement": "still",
                "monster": "corridor-rules:slinger",
                "count": 2,
                "aggro_range": 4,
                "on_defeat": "mark_cleared"
              }
            """);

        ModuleSet set = LoadValid(scratch.Root);
        CampaignRunner runner = Start(set, 77UL);

        // Pack of 2 slingers (12 HP each = 24 total HP) at distance 2.
        VisibleHostile initial = runner.VisibleHostiles().Single();
        Assert.Equal(2, initial.AliveCount);
        Assert.Equal(24, initial.TotalHp);

        // Mage (member 2) casts offensive spell `flame_burst` (target: "enemies", 6 fire damage to BOTH slingers, costs 4 mp)!
        IReadOnlyList<PlayFact> castFacts = runner.Execute("cast 2 flame_burst sling_pack", DeterministicRandom.Shared);
        Assert.DoesNotContain(castFacts, f => f is RefusedFact);
        Assert.Equal(8, runner.State.Party[1].Tracks["mp"].Current);

        VisibleHostile afterBurst = runner.VisibleHostiles().Single();
        Assert.Equal(2, afterBurst.AliveCount);
        Assert.Equal(12, afterBurst.TotalHp); // 6 HP left on each slinger!
        // Surviving slingers shot back at range 2 (each deals 2 damage = 4 total damage taken by party).
        Assert.Equal(42 - 4, runner.State.Party[0].Tracks["hp"].Current + runner.State.Party[1].Tracks["hp"].Current);

        // Step 1 tile east to [1,0] (adjacent to [2,0]) -> Quick Fight lets both Vex (blade 6) and Lyra (blade 6) finish the pack!
        runner.Execute("east", DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> quickFacts = runner.Execute("quick", DeterministicRandom.Shared);
        Assert.DoesNotContain(quickFacts, f => f is RefusedFact);
        Assert.Empty(runner.VisibleHostiles());
        Assert.True(runner.State.Variables["corridor_cleared"].Boolean);
    }

    [Fact]
    public void SaveAndLoadPreservesMidFightHostileHpDefeatAndDeterminism()
    {
        using TempModules scratch = new();
        WriteFixtureModules(
            scratch.Root,
            hostileActorsJson: """
              {
                "id": "front_goblin",
                "name": "Front Goblin",
                "at": [1, 0],
                "sprite": "corridor-art:goblin_sprite",
                "movement": "still",
                "monster": "corridor-rules:goblin"
              },
              {
                "id": "back_pack",
                "name": "Back Slingers",
                "at": [3, 0],
                "sprite": "corridor-art:goblin_sprite",
                "movement": "still",
                "monster": "corridor-rules:slinger",
                "count": 2,
                "aggro_range": 4
              }
            """);

        ModuleSet set = LoadValid(scratch.Root);
        CampaignRunner original = Start(set, 101UL);

        // Kill front_goblin (10 HP) with 2 attacks and wound back_pack with Flame Burst.
        original.Execute("attack 1 front_goblin", DeterministicRandom.Shared);
        original.Execute("attack 1 front_goblin", DeterministicRandom.Shared);
        Assert.DoesNotContain(original.ActorsInArea(), a => a.Id == "front_goblin");

        original.Execute("cast 2 flame_burst back_pack", DeterministicRandom.Shared);
        VisibleHostile woundedBeforeSave = original.VisibleHostiles().Single();
        Assert.Equal("back_pack", woundedBeforeSave.Actor.Id);
        Assert.Equal(12, woundedBeforeSave.TotalHp);

        string saveJson = SaveFile.ToJson(original.State, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState? loadedState = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "save.json", set, saveProblems);
        Assert.Empty(saveProblems);
        Assert.NotNull(loadedState);

        CampaignRunner restored = new(set.Rules!, loadedState!);
        Assert.DoesNotContain(restored.ActorsInArea(), a => a.Id == "front_goblin");
        VisibleHostile woundedAfterLoad = restored.VisibleHostiles().Single();
        Assert.Equal("back_pack", woundedAfterLoad.Actor.Id);
        Assert.Equal(12, woundedAfterLoad.TotalHp);
        Assert.Equal(2, woundedAfterLoad.AliveCount);

        // Continuation parity: identical next command produces identical facts and remaining HP.
        IReadOnlyList<PlayFact> origNext = original.Execute("cast 2 flame_burst back_pack", DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> restNext = restored.Execute("cast 2 flame_burst back_pack", DeterministicRandom.Shared);
        Assert.Equal(
            origNext.Select(f => f.ToString()),
            restNext.Select(f => f.ToString()));
        Assert.Empty(restored.VisibleHostiles());
    }

    [Fact]
    public void ValidationGraphSchemaAndProjectionSupportHostileActors()
    {
        using TempModules scratch = new();
        WriteFixtureModules(scratch.Root);
        ModuleSet set = LoadValid(scratch.Root);

        // 1. ModuleGraph recognizes on_defeat as reachable with 0 issues.
        ModuleGraph graph = ModuleGraphBuilder.Build(set);
        Assert.Empty(graph.Issues);

        // 2. tales schema area documents monster, count, combat, aggro_range, on_defeat.
        using StringWriter schemaOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "area"], schemaOut, scratch.Root));
        string schemaText = schemaOut.ToString();
        Assert.Contains("monster", schemaText, StringComparison.Ordinal);
        Assert.Contains("aggro_range", schemaText, StringComparison.Ordinal);
        Assert.Contains("on_defeat", schemaText, StringComparison.Ordinal);

        // 3. SessionProjection exposes hostiles and actor hostile/talkable flags.
        string rulesPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "corridor-rules"), scratch);
        string artPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "corridor-art"), scratch);
        string campPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "corridor-camp"), scratch);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = new(new ModuleLibrary(_ =>
            [
                ProductContentBundle.OpenContainer(engine.Content, rulesPak),
                ProductContentBundle.OpenContainer(engine.Content, artPak),
                ProductContentBundle.OpenContainer(engine.Content, campPak),
            ]));
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "42" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            JsonObject proj = SessionProjection.Build(session);
            JsonArray hostiles = Assert.IsType<JsonArray>(proj["hostiles"]);
            Assert.Single(hostiles);
            Assert.Equal("corridor_goblin", hostiles[0]!["id"]!.GetValue<string>());
            Assert.Equal(3, hostiles[0]!["distance"]!.GetValue<int>());
            Assert.Equal("east", hostiles[0]!["direction"]!.GetValue<string>());

            JsonArray actors = Assert.IsType<JsonArray>(proj["actors"]);
            JsonObject goblinProj = Assert.IsType<JsonObject>(actors.Single(a => a!["id"]!.GetValue<string>() == "corridor_goblin"));
            Assert.True(goblinProj["hostile"]!.GetValue<bool>());
            Assert.False(goblinProj["talkable"]!.GetValue<bool>());
        });

        // 4. Malformed hostile actor diagnostics (count < 1, aggro_range < 0).
        string campFile = Path.Combine(scratch.Root, "corridor-camp", "campaign.json");
        string badJson = File.ReadAllText(campFile).Replace(
            """
                "aggro_range": 4,
            """,
            """
                "count": 0,
                "aggro_range": -2,
            """);
        File.WriteAllText(campFile, badJson);
        ModuleSet badSet = ModuleLoader.Load(Path.Combine(scratch.Root, "corridor-camp"), [scratch.Root]);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "area.actor" && d.JsonPath!.EndsWith(".count", StringComparison.Ordinal));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "area.actor" && d.JsonPath!.EndsWith(".aggro_range", StringComparison.Ordinal));
    }

    [Fact]
    public void OnMapPartyDefeatTriggersCampaignWipePolicy()
    {
        using TempModules scratch = new();
        WriteFixtureModules(
            scratch.Root,
            extraAreaJson: """
              {
                "type": "area",
                "id": "hub",
                "name": "Safe Hub",
                "view": "first_person",
                "wall_set": "corridor-art:stone_wall",
                "map": [
                  "+--+",
                  "|  |",
                  "+--+"
                ],
                "entries": { "town": { "at": [0, 0], "facing": "north" } }
              }
            """,
            campaignOverrides: """
              "wipe": {
                "area": "hub",
                "entry": "town",
                "text": "The party falls in the corridor!"
              }
            """,
            hostileActorsJson: """
              {
                "id": "corridor_titan",
                "name": "Corridor Titan",
                "at": [1, 0],
                "sprite": "corridor-art:goblin_sprite",
                "movement": "still",
                "monster": "corridor-rules:titan",
                "count": 2,
                "aggro_range": 3
              }
            """);

        ModuleSet set = LoadValid(scratch.Root);
        CampaignRunner runner = Start(set, 5UL);

        // Two titans strike back for 60 damage each, wiping both party members -> campaign wipe policy strands them & returns to hub!
        IReadOnlyList<PlayFact> facts = runner.Execute("attack 1 corridor_titan", DeterministicRandom.Shared);
        Assert.Contains(facts, f => f is StrandedFact);
        Assert.Equal("hub", runner.State.Area.Id);
        Assert.Equal(2, runner.State.Stranded.Count);
        Assert.Empty(runner.State.Party);
    }
}
