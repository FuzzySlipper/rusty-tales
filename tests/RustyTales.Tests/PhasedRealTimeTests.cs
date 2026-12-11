using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using Xunit;

namespace RustyTales.Tests;

public sealed class PhasedRealTimeTests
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
            zlib.Write(raw.ToArray());
        }

        using MemoryStream png = new();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        WriteChunk(png, "IHDR",
        [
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

    internal static void WriteFixture(
        string root,
        string? campaignExtra = null,
        string? areaExtra = null,
        string? actorsJson = null,
        string? extraRulesJson = null,
        string? h4Class = null,
        string? h4Equipment = null,
        string? h4Spells = null,
        string? h4Pack = null)
    {
        string rulesDir = Path.Combine(root, "phased-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "phased-rules", "kind": "ruleset", "version": "1.0.0", "title": "Phased Rules", "requires": [], "provenance": "Original test fixture." }
            """);
        string extraRules = string.IsNullOrWhiteSpace(extraRulesJson) ? "" : $",\n{extraRulesJson.Trim().TrimStart(',').TrimEnd(',')}";
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), $$"""
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 30, "default": 14 },
              { "type": "slot_layout", "id": "slots2", "name": "2 to a cell", "slots": [ { "id": "s1", "x": 0, "y": 0 }, { "id": "s2", "x": 0, "y": 0 } ] },
              { "type": "slot_layout", "id": "slots3", "name": "3 to a cell", "slots": [ { "id": "s1", "x": 0, "y": 0 }, { "id": "s2", "x": 0, "y": 0 }, { "id": "s3", "x": 0, "y": 0 } ] },
              { "type": "slot_layout", "id": "slots4", "name": "4 to a cell", "slots": [ { "id": "s1", "x": 0, "y": 0 }, { "id": "s2", "x": 0, "y": 0 }, { "id": "s3", "x": 0, "y": 0 }, { "id": "s4", "x": 0, "y": 0 } ] },
              { "type": "slot_layout", "id": "slots6", "name": "6 to a cell", "slots": [ { "id": "s1", "x": 0, "y": 0 }, { "id": "s2", "x": 0, "y": 0 }, { "id": "s3", "x": 0, "y": 0 }, { "id": "s4", "x": 0, "y": 0 }, { "id": "s5", "x": 0, "y": 0 }, { "id": "s6", "x": 0, "y": 0 } ] },
              { "type": "formation", "id": "rows2", "name": "Two by two", "ranks": 2, "files": 2, "positions": [ { "id": "front-left", "rank": 0, "file": 0 }, { "id": "front-right", "rank": 0, "file": 1 }, { "id": "back-left", "rank": 1, "file": 0 }, { "id": "back-right", "rank": 1, "file": 1 } ] },
              { "type": "formation", "id": "pair", "name": "A pair", "ranks": 1, "files": 2, "positions": [ { "id": "left", "rank": 0, "file": 0 }, { "id": "right", "rank": 0, "file": 1 } ] },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "derived", "id": "defense", "name": "Defense", "value": "10" },
              { "type": "derived", "id": "move_speed", "name": "Speed", "value": "3" },
              { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true },
              { "type": "track", "id": "mp", "name": "Mana", "max": "12" },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "default": true,
                "attributes": ["might"],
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
                "training": { "cost": "0", "currency": "gold", "days": "1" }
              },
              {
                "type": "check",
                "id": "sure_hit",
                "name": "Strike",
                "roll": "1d20",
                "bonus": "100",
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
                "check": "sure_hit",
                "outcomes": {
                  "success": [{ "op": "damage", "track": "hp", "amount": "use.damage", "damage_type": "physical" }]
                }
              },
              {
                "type": "action",
                "id": "monster_attack",
                "name": "Monster Attack",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "use.range",
                "parameters": ["damage", "range"],
                "always": [{ "op": "damage", "track": "hp", "amount": "use.damage", "damage_type": "physical" }]
              },
              {
                "type": "item",
                "id": "sword",
                "name": "Longsword",
                "kind": "weapon",
                "cost": 15,
                "currency": "gold",
                "weight": 3,
                "parameters": { "damage": "6", "range": "1" }
              },
              {
                "type": "item",
                "id": "bow",
                "name": "Short Bow",
                "kind": "weapon",
                "cost": 20,
                "currency": "gold",
                "weight": 2,
                "parameters": { "damage": "5", "range": "4" }
              },
              {
                "type": "class",
                "id": "fighter",
                "name": "Fighter",
                "levels": [
                  { "xp": 0, "hp": "30" },
                  { "xp": 500, "hp": "1d10" }
                ],
                "actions": [{ "action": "weapon_strike", "from_item": "weapon" }]
              },
              {
                "type": "monster",
                "id": "goblin",
                "name": "Goblin",
                "xp": 15,
                "tracks": { "hp": "20", "mp": "0" },
                "stats": { "might": 10, "defense": 10, "move_speed": 3 },
                "actions": [{ "action": "monster_attack", "name": "Dirk", "damage": "3", "range": "1" }]
              },
              {
                "type": "monster",
                "id": "archer",
                "name": "Skeleton Archer",
                "xp": 25,
                "tracks": { "hp": "12", "mp": "0" },
                "stats": { "might": 10, "defense": 10, "move_speed": 3 },
                "actions": [{ "action": "monster_attack", "name": "Bone Bow", "damage": "4", "range": "4" }]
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
                "budget": [{ "id": "action", "per_turn": 1 }],
                "track": "hp",
                "defeated": "self.hp <= 0",
                "presentation": "first_person"
              }{{extraRules}}
            ]
            """);

        string artDir = Path.Combine(root, "phased-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllBytes(Path.Combine(artDir, "walls.png"), SolidPng(512, 128, 100, 100, 110));
        File.WriteAllBytes(Path.Combine(artDir, "mob.png"), SolidPng(16, 16, 180, 60, 60));
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            { "format": 1, "id": "phased-art", "kind": "assets", "version": "1.0.0", "title": "Phased Art", "requires": [], "provenance": "Original test fixture." }
            """);
        File.WriteAllText(Path.Combine(artDir, "assets.json"), """
            [
              {
                "type": "asset",
                "id": "walls",
                "media": "image",
                "file": "walls.png",
                "regions": {
                  "wall": [0, 0, 128, 128],
                  "door": [128, 0, 128, 128],
                  "floor": [256, 0, 128, 128],
                  "ceiling": [384, 0, 128, 128]
                }
              },
              { "type": "asset", "id": "mob_sprite", "media": "sheet", "file": "mob.png", "frame_size": [16, 16], "faces": "right", "height": 1 }
            ]
            """);

        string campDir = Path.Combine(root, "phased-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "phased-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Phased Probe",
              "requires": [
                { "id": "phased-rules", "version": "^1.0.0" },
                { "id": "phased-art", "version": "^1.0.0" }
              ],
              "provenance": "Original test fixture."
            }
            """);

        string campProps = string.IsNullOrWhiteSpace(campaignExtra) ? "" : $"\n    {campaignExtra.Trim().TrimEnd(',')},";
        string areaProps = string.IsNullOrWhiteSpace(areaExtra) ? "" : $"\n    {areaExtra.Trim().TrimEnd(',')},";
        string actors = actorsJson ?? "[]";
        string h4ClassRef = h4Class ?? "phased-rules:fighter";
        string h4Equip = h4Equipment ?? """["phased-rules:bow"]""";
        string h4SpellList = h4Spells ?? "[]";
        string h4PackList = h4Pack ?? "[]";

        File.WriteAllText(Path.Combine(campDir, "campaign.json"), $$"""
            [
              {
                "type": "npc",
                "id": "h1",
                "character": {
                  "name": "Alden",
                  "creation": "phased-rules:standard",
                  "levels": [{ "class": "phased-rules:fighter", "gain": 30 }],
                  "experience": 0,
                  "attributes": { "might": 16 },
                  "tracks": { "hp": { "current": 30, "max": 30 }, "mp": { "current": 12, "max": 12 } },
                  "balances": { "gold": 50 },
                  "equipment": ["phased-rules:sword"],
                  "pack": [],
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "npc",
                "id": "h2",
                "character": {
                  "name": "Bryn",
                  "creation": "phased-rules:standard",
                  "levels": [{ "class": "phased-rules:fighter", "gain": 30 }],
                  "experience": 0,
                  "attributes": { "might": 15 },
                  "tracks": { "hp": { "current": 30, "max": 30 }, "mp": { "current": 12, "max": 12 } },
                  "balances": { "gold": 50 },
                  "equipment": ["phased-rules:sword"],
                  "pack": [],
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "npc",
                "id": "h3",
                "character": {
                  "name": "Cora",
                  "creation": "phased-rules:standard",
                  "levels": [{ "class": "phased-rules:fighter", "gain": 25 }],
                  "experience": 0,
                  "attributes": { "might": 12 },
                  "tracks": { "hp": { "current": 25, "max": 25 }, "mp": { "current": 12, "max": 12 } },
                  "balances": { "gold": 50 },
                  "equipment": ["phased-rules:sword"],
                  "pack": [],
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "npc",
                "id": "h4",
                "character": {
                  "name": "Dax",
                  "creation": "phased-rules:standard",
                  "levels": [{ "class": "{{h4ClassRef}}", "gain": 25 }],
                  "experience": 0,
                  "attributes": { "might": 12 },
                  "tracks": { "hp": { "current": 25, "max": 25 }, "mp": { "current": 12, "max": 12 } },
                  "balances": { "gold": 50 },
                  "equipment": {{h4Equip}},
                  "pack": {{h4PackList}},
                  "spells": {{h4SpellList}},
                  "conditions": []
                }
              },
              {
                "type": "campaign",
                "id": "probe",
                "name": "Probe",{{campProps}}
                "start": { "area": "sewer", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["h1", "h2", "h3", "h4"]
              },
              {
                "type": "area",
                "id": "sewer",
                "name": "Upper Sewer",
                "wall_set": "phased-art:walls",
                "cell_slots": "phased-rules:slots4",{{areaProps}}
                "map": [
                  "+--+--+--+--+--+",
                  "|              |",
                  "+  +  +  +  +  +",
                  "|              |",
                  "+--+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "actors": {{actors}}
              }
            ]
            """);
    }

    [Fact]
    public void SchemaDescribesAndValidatesClockAndFrontRowSize()
    {
        using StringWriter areaOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "area"], areaOut, Rules.RepositoryRoot));
        Assert.Contains("clock", areaOut.ToString(), StringComparison.Ordinal);

        using StringWriter campOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "campaign"], campOut, Rules.RepositoryRoot));
        string campText = campOut.ToString();
        Assert.Contains("clock", campText, StringComparison.Ordinal);
        Assert.Contains("formation", campText, StringComparison.Ordinal);

        using TempModules badTick = new();
        WriteFixture(badTick.Root, campaignExtra: """ "clock": { "mode": "real_time", "tick_ms": 50 } """);
        ModuleSet badTickSet = ModuleLoader.Load(Path.Combine(badTick.Root, "phased-camp"), [badTick.Root]);
        Assert.Contains(badTickSet.Diagnostics, d => d.Rule == "campaign.clock");

        // An area's beat must land on the campaign clock's steps too.
        using TempModules badAreaTick = new();
        WriteFixture(badAreaTick.Root, campaignExtra: """ "clock": { "mode": "real_time", "step_ms": 20 } """, areaExtra: """ "clock": { "mode": "real_time", "tick_ms": 450 } """);
        ModuleSet badAreaTickSet = ModuleLoader.Load(Path.Combine(badAreaTick.Root, "phased-camp"), [badAreaTick.Root]);
        Assert.Contains(badAreaTickSet.Diagnostics, d => d.Rule == "area.clock" && d.Message.Contains("multiple of 20", StringComparison.Ordinal));

        using TempModules badFront = new();
        WriteFixture(badFront.Root, campaignExtra: """ "formation": "phased-rules:pair" """);
        ModuleSet badFrontSet = ModuleLoader.Load(Path.Combine(badFront.Root, "phased-camp"), [badFront.Root]);
        Assert.Contains(badFrontSet.Diagnostics, d => d.Rule == "formation.party" && d.Message.Contains("places for 2", StringComparison.Ordinal));

        using TempModules overridden = new();
        WriteFixture(
            overridden.Root,
            campaignExtra: """ "clock": { "mode": "real_time", "tick_ms": 700, "party_cooldown_ticks": 3 }, "formation": "phased-rules:rows2" """,
            areaExtra: """ "clock": { "mode": "real_time", "tick_ms": 440, "party_cooldown_ticks": 2, "hostile_cooldown_ticks": 4 } """);
        ModuleSet set = ModuleLoader.Load(Path.Combine(overridden.Root, "phased-camp"), [overridden.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        CampaignRunner runner = Start(set);
        AreaClock clock = runner.EvaluateClock();
        Assert.True(clock.IsRealTime);
        Assert.Equal(440, clock.TickMs);
        Assert.Equal(2, clock.PartyCooldownTicks);
        Assert.Equal(4, clock.HostileCooldownTicks);
        Assert.Equal([0, 0, 1, 1], runner.State.Party.Select(member => runner.FormationRank(member)!.Value).ToArray());
    }

    [Fact]
    public void PhasedModeCooldownsAndFrontBackRowReachWorkDeterministically()
    {
        using TempModules scratch = new();
        WriteFixture(
            scratch.Root,
            campaignExtra: """ "clock": { "mode": "real_time", "tick_ms": 500, "party_cooldown_ticks": 2, "hostile_cooldown_ticks": 3 }, "formation": "phased-rules:rows2" """,
            actorsJson: """
            [
              { "id": "goblin_1", "name": "Sewer Goblin", "at": [1, 0], "sprite": "phased-art:mob_sprite", "movement": "still", "monster": "phased-rules:goblin", "aggro_range": 4 }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "phased-camp"), [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        CampaignRunner runner = Start(set);

        // Front-row member 1 (Alden) strikes immediately without triggering global goblin retaliation.
        Assert.DoesNotContain(runner.Execute("attack 1 goblin_1", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal(2, runner.State.CooldownOf(runner.State.Party[0]));
        Assert.Equal(0, runner.State.CooldownOf(runner.State.Party[1]));
        Assert.Equal(30, runner.State.Party[0].Tracks["hp"].Current);
        Assert.Equal(14, runner.VisibleHostiles().Single().LeadHp);

        // Member 1 cannot double-strike while recovering.
        RefusedFact recovering = Assert.Single(runner.Execute("attack 1 goblin_1", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("recovering (2 ticks left)", recovering.Reason, StringComparison.Ordinal);

        // Front-row member 2 (Bryn) is ready and strikes immediately!
        Assert.DoesNotContain(runner.Execute("attack 2 goblin_1", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal(2, runner.State.CooldownOf(runner.State.Party[1]));
        Assert.Equal(8, runner.VisibleHostiles().Single().LeadHp);

        // Back-row member 3 (Cora, melee-only) cannot melee from row 3.
        RefusedFact backRow = Assert.Single(runner.Execute("attack 3 goblin_1", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("can't reach past the member standing ahead in the formation", backRow.Reason, StringComparison.Ordinal);

        // Back-row member 4 (Dax, bow) CAN attack adjacent target with ranged weapon!
        Assert.DoesNotContain(runner.Execute("attack 4 goblin_1", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal(3, runner.VisibleHostiles().Single().LeadHp);

        // Advancing 2 ticks recovers cooldowns to 0 AND lets ready goblin strike once (setting goblin cooldown to 3).
        runner.Execute("tick 2", DeterministicRandom.Shared);
        Assert.Equal(2, runner.State.ElapsedTicks);
        Assert.Equal(0, runner.State.CooldownOf(runner.State.Party[0]));
        decimal frontHpSum = (runner.State.Party[0].Tracks["hp"].Current ?? 0) + (runner.State.Party[1].Tracks["hp"].Current ?? 0);
        Assert.Equal(57, frontHpSum); // Goblin struck once for 3 dmg on tick 1, then on cooldown for tick 2!
    }

    [Fact]
    public void CorridorProjectilesAdvanceOneTilePerTickCanBeSidestepDodgedAndSurviveSaveLoad()
    {
        using TempModules scratch = new();
        WriteFixture(
            scratch.Root,
            campaignExtra: """ "clock": { "mode": "real_time", "tick_ms": 500, "party_cooldown_ticks": 2, "hostile_cooldown_ticks": 4 }, "formation": "phased-rules:rows2" """,
            actorsJson: """
            [
              { "id": "skel_archer", "name": "Skeleton Archer", "at": [3, 0], "sprite": "phased-art:mob_sprite", "movement": "still", "monster": "phased-rules:archer", "aggro_range": 5 }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "phased-camp"), [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        CampaignRunner runner = Start(set);

        // Tick 1: Skeleton Archer at [3, 0] fires west -> spawns projectile at [2, 0] heading west.
        runner.Execute("tick", DeterministicRandom.Shared);
        MapProjectile enemyShot = Assert.Single(runner.ProjectilesInArea());
        Assert.False(enemyShot.FromParty);
        Assert.Equal((2, 0), (enemyShot.X, enemyShot.Y));
        Assert.Equal(Facing.West, enemyShot.Direction);

        // Save and reload with projectile mid-flight!
        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadErrors = [];
        CampaignState reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "phased-save.json", set, loadErrors)!;
        Assert.Empty(loadErrors);
        CampaignRunner resumed = new(set.Rules!, reloaded);
        MapProjectile restoredShot = Assert.Single(resumed.ProjectilesInArea());
        Assert.Equal((2, 0), (restoredShot.X, restoredShot.Y));
        Assert.Equal(Facing.West, restoredShot.Direction);

        // Tick 2: enemy arrow advances [2, 0] -> [1, 0]. Party sidesteps south to [0, 1] to dodge!
        resumed.Execute("tick", DeterministicRandom.Shared);
        Assert.Equal((1, 0), (resumed.ProjectilesInArea().Single().X, resumed.ProjectilesInArea().Single().Y));
        resumed.Execute("south", DeterministicRandom.Shared);
        Assert.Equal((0, 1), (resumed.State.X, resumed.State.Y));

        // Tick 3: enemy arrow passes harmlessly through [0, 0]; Tick 4: hits west wall and vanishes! Party took 0 damage!
        resumed.Execute("tick", DeterministicRandom.Shared);
        Assert.Equal((0, 0), (resumed.ProjectilesInArea().Single().X, resumed.ProjectilesInArea().Single().Y));
        resumed.Execute("tick", DeterministicRandom.Shared);
        Assert.Empty(resumed.ProjectilesInArea());
        Assert.Equal(30, resumed.State.Party[0].Tracks["hp"].Current);
        Assert.Equal(30, resumed.State.Party[1].Tracks["hp"].Current);

        // Step back to [0, 0] and fire Dax's bow east at [3, 0] -> spawns party projectile at [1, 0] heading east!
        resumed.Execute("north", DeterministicRandom.Shared);
        Assert.DoesNotContain(resumed.Execute("shoot 4 skel_archer", DeterministicRandom.Shared), f => f is RefusedFact);
        MapProjectile partyShot = Assert.Single(resumed.ProjectilesInArea(), p => p.FromParty);
        Assert.Equal((1, 0), (partyShot.X, partyShot.Y));
        Assert.Equal(Facing.East, partyShot.Direction);

        // Advance 2 ticks: [1, 0] -> [2, 0] -> [3, 0] impacting Skeleton Archer (12 -> 7 HP)!
        resumed.Execute("tick 2", DeterministicRandom.Shared);
        Assert.Equal(7, resumed.VisibleHostiles().Single().LeadHp);
    }

    [Fact]
    public void GameSessionRealTimeClockPauseAndProjectionExposeClockCooldownsAndProjectiles()
    {
        using TempModules scratch = new();
        WriteFixture(
            scratch.Root,
            campaignExtra: """ "clock": { "mode": "real_time", "tick_ms": 500, "party_cooldown_ticks": 2, "hostile_cooldown_ticks": 4 }, "formation": "phased-rules:rows2" """,
            actorsJson: """
            [
              { "id": "skel_archer", "name": "Skeleton Archer", "at": [3, 0], "sprite": "phased-art:mob_sprite", "movement": "still", "monster": "phased-rules:archer", "aggro_range": 5 }
            ]
            """);

        string rulesPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "phased-rules"), scratch);
        string artPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "phased-art"), scratch);
        string campPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "phased-camp"), scratch);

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

            // Pause via command -> Engine elapsed time does not advance ticks!
            using (JsonDocument pauseCmd = JsonDocument.Parse("""{"action":"pause","paused":true}"""))
            {
                GameCommands.Run(session, engine, pauseCmd.RootElement);
            }

            Assert.True(session.ClockPaused);
            Assert.True(session.HoldsWorld);
            Assert.False(Frames(session, engine, 15));
            Assert.False(Frames(session, engine, 15));
            Assert.False(Frames(session, engine, 15));
            Assert.Equal(0, session.Runner!.State.Clock.Step);

            // Resume -> 500 ms of 60 Hz frames reaches the first grid beat -> enemy fires projectile at [2, 0]!
            using (JsonDocument resumeCmd = JsonDocument.Parse("""{"action":"pause","paused":false}"""))
            {
                GameCommands.Run(session, engine, resumeCmd.RootElement);
            }

            Assert.False(session.ClockPaused);
            Assert.False(session.HoldsWorld);
            Assert.False(Frames(session, engine, 15)); // steps ran, but nothing the player sees changed
            Assert.Equal(12, session.Runner.State.Clock.Step); // 250 ms: twelve 20 ms steps and 10 ms toward the next
            Assert.Equal(0, session.Runner.State.ElapsedTicks);
            Assert.True(Frames(session, engine, 15));
            Assert.Equal(1, session.Runner.State.ElapsedTicks);
            Assert.Equal(25, session.Runner.State.Clock.Step);

            // Shoot with Dax (member 4, back row) -> cooldown 2 & party projectile at [1, 0].
            session.Execute(engine, "shoot 4 skel_archer");

            JsonObject projection = SessionProjection.Build(session);
            JsonObject clock = Assert.IsType<JsonObject>(projection["clock"]);
            Assert.Equal("real_time", clock["mode"]!.GetValue<string>());
            Assert.Equal(20, clock["stepMs"]!.GetValue<int>());
            Assert.Equal(500, clock["elapsedMs"]!.GetValue<long>());
            Assert.Equal(500, clock["tickMs"]!.GetValue<int>());
            Assert.False(clock["paused"]!.GetValue<bool>());
            Assert.Equal(1, clock["elapsedTicks"]!.GetValue<long>());

            JsonArray party = Assert.IsType<JsonArray>(projection["party"]);
            Assert.Equal("front", party[0]!["row"]!.GetValue<string>());
            Assert.Equal("front", party[1]!["row"]!.GetValue<string>());
            Assert.Equal("back", party[2]!["row"]!.GetValue<string>());
            Assert.Equal("back", party[3]!["row"]!.GetValue<string>());
            Assert.Equal(2, party[3]!["cooldown"]!.GetValue<int>());
            Assert.Equal(2, party[3]!["maxCooldown"]!.GetValue<int>());

            JsonArray projectiles = Assert.IsType<JsonArray>(projection["projectiles"]);
            Assert.Equal(2, projectiles.Count);
            Assert.Contains(projectiles, p => p!["fromParty"]!.GetValue<bool>() && p["x"]!.GetValue<int>() == 1);
            Assert.Contains(projectiles, p => !p!["fromParty"]!.GetValue<bool>() && p["x"]!.GetValue<int>() == 2);

            // R11463-1: Opening a DOM menu/sheet overlay halts the phased clock without clobbering ClockPaused.
            using (JsonDocument openOverlay = JsonDocument.Parse("""{"action":"overlay","open":true}"""))
            {
                GameCommands.Run(session, engine, openOverlay.RootElement);
            }

            Assert.True(session.OverlayOpen);
            Assert.False(session.ClockPaused);
            Assert.True(session.HoldsWorld);
            Assert.False(Frames(session, engine, 60));
            Assert.Equal(1, session.Runner.State.ElapsedTicks);

            // Closing the overlay resumes ticking when not explicitly paused.
            using (JsonDocument closeOverlay = JsonDocument.Parse("""{"action":"overlay","open":false}"""))
            {
                GameCommands.Run(session, engine, closeOverlay.RootElement);
            }

            Assert.False(session.OverlayOpen);
            Assert.False(Frames(session, engine, 15));
            Assert.Equal(1, session.Runner.State.ElapsedTicks);
            Assert.True(Frames(session, engine, 15));
            Assert.Equal(2, session.Runner.State.ElapsedTicks);

            // Opening and closing an overlay while explicitly paused preserves explicit ClockPaused = true.
            using (JsonDocument pauseAgain = JsonDocument.Parse("""{"action":"pause","paused":true}"""))
            {
                GameCommands.Run(session, engine, pauseAgain.RootElement);
            }

            using (JsonDocument openOverlay2 = JsonDocument.Parse("""{"action":"overlay","open":true}"""))
            {
                GameCommands.Run(session, engine, openOverlay2.RootElement);
            }

            using (JsonDocument closeOverlay2 = JsonDocument.Parse("""{"action":"overlay","open":false}"""))
            {
                GameCommands.Run(session, engine, closeOverlay2.RootElement);
            }

            Assert.True(session.ClockPaused);
            Assert.False(Frames(session, engine, 60));
            Assert.Equal(2, session.Runner.State.ElapsedTicks);
        });
    }

    [Fact]
    public void AGameSessionsClockReplaysExactlyFromItsExportedScript()
    {
        using TempModules scratch = new();
        WriteFixture(
            scratch.Root,
            campaignExtra: """ "clock": { "mode": "real_time", "tick_ms": 500, "party_cooldown_ticks": 2, "hostile_cooldown_ticks": 4 }, "formation": "phased-rules:rows2" """,
            actorsJson: """
            [
              { "id": "skel_archer", "name": "Skeleton Archer", "at": [3, 0], "sprite": "phased-art:mob_sprite", "movement": "still", "monster": "phased-rules:archer", "aggro_range": 5 }
            ]
            """);
        List<string> packs = new[] { "phased-rules", "phased-art", "phased-camp" }
            .Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch))
            .ToList();
        string sessionsDir = Path.Combine(scratch.Root, "sessions");
        string? logPath = null;
        List<string> gameFacts = [];
        long gameStep = 0;
        List<(string Command, long Step)> commandSteps = [];

        using (EngineTestHost host = EngineTestHost.Create())
        {
            host.Call(engine =>
            {
                GameSession session = new(new ModuleLibrary(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList()));
                session.Recorder.LogDirectory = sessionsDir;
                session.Refresh();
                string bundle = Assert.Single(session.Campaigns).Bundle;
                using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "42" })))
                {
                    GameCommands.Run(session, engine, open.RootElement);
                }

                Assert.True(session.Recorder.Active);
                logPath = session.Recorder.LogPath;

                // One 30 Hz frame leaves part of a step (33 ms: step 1, 13 ms over); a typed wait then
                // finishes it (step 2, 3 ms over), and a wait typed while paused passes nothing.
                Assert.False(session.AdvanceClock(engine, 1, 1.0 / 30.0));
                Assert.Equal(13, session.Runner!.State.Clock.RemainderMs);
                Input(session, engine, """{"action":"play","command":"wait 10ms"}""");
                Assert.Equal(2, session.Runner.Step);
                Input(session, engine, """{"action":"pause","paused":true}""");
                Input(session, engine, """{"action":"play","command":"wait 1s"}""");
                Input(session, engine, """{"action":"pause","paused":false}""");
                Assert.Equal(2, session.Runner.Step);

                // 30 Hz frames, a shot between steps, a pause the Engine holds, then 60 Hz frames.
                for (int i = 0; i < 17; i++)
                {
                    session.AdvanceClock(engine, 1, 1.0 / 30.0);
                }

                Input(session, engine, """{"action":"play","command":"shoot 4 skel_archer"}""");
                for (int i = 0; i < 23; i++)
                {
                    session.AdvanceClock(engine, 1, 1.0 / 30.0);
                }

                Input(session, engine, """{"action":"pause","paused":true}""");
                Assert.False(Frames(session, engine, 40));
                Input(session, engine, """{"action":"pause","paused":false}""");
                Frames(session, engine, 61);
                Input(session, engine, """{"action":"play","command":"shoot 4 skel_archer"}""");
                Frames(session, engine, 47);
                session.Recorder.Flush(session);

                commandSteps = session.Recorder.Entries
                    .Where(entry => entry.Action != "wait" && entry.Accepted && entry.ScriptLines.Count > 0)
                    .Select(entry => (entry.ScriptLines[0], entry.Step!.Value))
                    .ToList();
                gameStep = session.Runner!.Step;
                gameFacts = session.Log.Where(line => !line.StartsWith("> ", StringComparison.Ordinal)).ToList();
                Assert.Contains(session.Recorder.Entries, entry => entry.Action == "wait" && entry.Step == 0);
                Assert.All(session.Recorder.Entries.Where(entry => entry.Action == "play"), entry => Assert.NotNull(entry.Step));
            });
        }

        string scriptPath = Path.Combine(scratch.Root, "replay.script");
        using StringWriter exportOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["replay", "export", logPath!, "--out", scriptPath, "--json"], exportOut, scratch.Root));
        using JsonDocument export = JsonDocument.Parse(exportOut.ToString());
        List<string> partyFiles = export.RootElement.GetProperty("partyFiles").EnumerateArray().Select(file => file.GetString()!).ToList();
        string script = File.ReadAllText(scriptPath);
        // Every command the Game took is reached at the same step by the exported waits (20 ms steps).
        List<(string Command, long Step)> replaySteps = [];
        long replayMs = 0;
        bool paused = false;
        foreach (string line in script.ReplaceLineEndings("\n").Split('\n').Where(line => line.Length > 0 && !line.StartsWith('#')))
        {
            paused = line == "pause" || (paused && line != "resume");
            if (line.StartsWith("wait ", StringComparison.Ordinal) && !paused)
            {
                int ms = CampaignRunner.ParseDuration(line[5..])!.Value;
                Assert.Equal(0, ms % 20);
                replayMs += ms;
            }
            else
            {
                replaySteps.Add((line, replayMs / 20));
            }
        }

        Assert.Equal(commandSteps, replaySteps);
        Assert.Equal([("pause", 2L), ("wait 1s", 2L), ("resume", 2L)], replaySteps.Take(3));
        Assert.Equal(("shoot 4 skel_archer", 30L), replaySteps[3]); // 18 frames are 600 ms: 30 steps
        Assert.DoesNotContain("tick", script, StringComparison.Ordinal);

        using StringWriter playOut = new();
        string savePath = Path.Combine(scratch.Root, "replayed.json");
        List<string> playArgs = ["play", "--campaign", "phased-camp", "--modules", ".", "--seed", "42", "--script", scriptPath, "--save", savePath, "--fail-on-refusal"];
        if (partyFiles.Count > 0)
        {
            playArgs.AddRange(["--party", string.Join(',', partyFiles)]);
        }

        int code = TalesCli.Run(playArgs, playOut, scratch.Root);
        Assert.True(code == TalesCli.Ok, playOut.ToString());
        List<string> replayFacts = playOut.ToString().Split('\n')
            .Where(line => line.StartsWith("  ", StringComparison.Ordinal))
            .Select(line => Regex.Replace(line[2..].TrimEnd('\r'), @"  \[[^\]]*\]$", ""))
            .ToList();
        Assert.Equal(gameFacts, replayFacts);
        Assert.Contains(gameFacts, fact => fact.Contains("Skeleton Archer", StringComparison.Ordinal));

        using JsonDocument replayed = JsonDocument.Parse(File.ReadAllText(savePath));
        Assert.Equal(gameStep * 20, replayed.RootElement.GetProperty("clock").GetProperty("elapsed_ms").GetInt64());
    }

    [Fact]
    public void CorridorProjectilesResolveAuthoredChecksAndFullCombatOperationsAcrossSaveLoad()
    {
        using TempModules scratch = new();
        WriteFixture(
            scratch.Root,
            campaignExtra: """ "clock": { "mode": "real_time", "tick_ms": 500, "party_cooldown_ticks": 2, "hostile_cooldown_ticks": 4 }, "formation": "phased-rules:rows2" """,
            actorsJson: """
            [
              { "id": "wild_archer", "name": "Wild Archer", "at": [3, 0], "sprite": "phased-art:mob_sprite", "movement": "still", "monster": "phased-rules:wild_archer", "aggro_range": 5 }
            ]
            """,
            extraRulesJson: """
              {
                "type": "check",
                "id": "always_miss",
                "name": "Wild Shot",
                "roll": "1d20",
                "bonus": "-100",
                "target": "target.defense",
                "succeeds": "at-least"
              },
              {
                "type": "condition",
                "id": "venom",
                "name": "Venom",
                "modifiers": [],
                "end_of_turn": [
                  { "op": "damage", "track": "hp", "amount": "2", "damage_type": "poison" }
                ]
              },
              {
                "type": "action",
                "id": "wild_bow",
                "name": "Wild Bow",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "4",
                "check": "always_miss",
                "outcomes": {
                  "success": [{ "op": "damage", "track": "hp", "amount": "10", "damage_type": "physical" }]
                }
              },
              {
                "type": "action",
                "id": "venom_arrow",
                "name": "Venom Arrow",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "4",
                "check": "sure_hit",
                "outcomes": {
                  "success": [
                    { "op": "damage", "track": "hp", "amount": "3", "damage_type": "poison" },
                    { "op": "apply_condition", "condition": "venom", "rounds": "2" }
                  ]
                }
              },
              {
                "type": "class",
                "id": "ranger",
                "name": "Ranger",
                "levels": [
                  { "xp": 0, "hp": "25" },
                  { "xp": 500, "hp": "1d8" }
                ],
                "actions": [{ "action": "venom_arrow", "from_item": "weapon" }]
              },
              {
                "type": "monster",
                "id": "wild_archer",
                "name": "Wild Archer",
                "xp": 25,
                "tracks": { "hp": "20", "mp": "0" },
                "stats": { "might": 10, "defense": 10, "move_speed": 3 },
                "actions": [{ "action": "wild_bow", "name": "Crooked Bow" }]
              }
            """,
            h4Class: "phased-rules:ranger");

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "phased-camp"), [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        CampaignRunner runner = Start(set);

        // Tick 1: Wild Archer fires guaranteed-miss Crooked Bow -> projectile spawns at [2, 0].
        runner.Execute("tick", DeterministicRandom.Shared);
        // Dax fires Venom Arrow east -> projectile spawns at [1, 0].
        Assert.DoesNotContain(runner.Execute("shoot 4 wild_archer", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal(2, runner.ProjectilesInArea().Count);

        // Save and reload with both projectiles mid-flight to verify authored action identity round-trips.
        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadErrors = [];
        CampaignState reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "proj-ops-save.json", set, loadErrors)!;
        Assert.Empty(loadErrors);
        CampaignRunner resumed = new(set.Rules!, reloaded);

        // Advance 2 ticks: enemy arrow reaches [0, 0] and misses (0 dmg!); Dax's Venom Arrow hits [3, 0] for 3 dmg + Venom!
        resumed.Execute("tick 2", DeterministicRandom.Shared);
        Assert.Empty(resumed.ProjectilesInArea());
        Assert.Equal(30, resumed.State.Party[0].Tracks["hp"].Current);
        Assert.Equal(30, resumed.State.Party[1].Tracks["hp"].Current);
        Assert.Equal(17, resumed.VisibleHostiles().Single().LeadHp);
        ActorCombatantState archerState = resumed.State.ActorCombatantOf(resumed.State.Area, "wild_archer")!;
        Definition venomCond = Assert.Single(archerState.Members[0].State.Conditions, c => c.Id == "venom");
        Assert.Equal(2, archerState.Members[0].State.ConditionRounds[venomCond]);
    }

    [Fact]
    public void PhasedHostileTurnsEnforcePreventsActionsPeriodicDamageAndTimedConditionExpiry()
    {
        using TempModules scratch = new();
        WriteFixture(
            scratch.Root,
            campaignExtra: """ "clock": { "mode": "real_time", "tick_ms": 500, "party_cooldown_ticks": 1, "hostile_cooldown_ticks": 2 }, "formation": "phased-rules:rows2" """,
            actorsJson: """
            [
              { "id": "goblin_1", "name": "Sewer Goblin", "at": [1, 0], "sprite": "phased-art:mob_sprite", "movement": "still", "monster": "phased-rules:goblin", "aggro_range": 4 }
            ]
            """,
            extraRulesJson: """
              {
                "type": "condition",
                "id": "searing_hold",
                "name": "Paralyzed",
                "modifiers": [],
                "prevents_actions": true,
                "end_of_turn": [
                  { "op": "damage", "track": "hp", "amount": "4", "damage_type": "fire" }
                ]
              },
              {
                "type": "action",
                "id": "hold_bolt",
                "name": "Hold Bolt",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "4",
                "check": "sure_hit",
                "outcomes": {
                  "success": [
                    { "op": "apply_condition", "condition": "searing_hold", "rounds": "2" }
                  ]
                }
              },
              {
                "type": "class",
                "id": "hexer",
                "name": "Hexer",
                "levels": [
                  { "xp": 0, "hp": "25" },
                  { "xp": 500, "hp": "1d6" }
                ],
                "actions": [{ "action": "hold_bolt", "from_item": "weapon" }]
              }
            """,
            h4Class: "phased-rules:hexer");

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "phased-camp"), [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        CampaignRunner runner = Start(set);

        // Apply searing_hold (prevents_actions: true, 4 fire dmg end_of_turn, 2 rounds) to adjacent goblin.
        Assert.DoesNotContain(runner.Execute("attack 4 goblin_1", DeterministicRandom.Shared), f => f is RefusedFact);
        ActorCombatantState goblinState = runner.State.ActorCombatantOf(runner.State.Area, "goblin_1")!;
        Definition holdCond = Assert.Single(goblinState.Members[0].State.Conditions, c => c.Id == "searing_hold");
        Assert.Equal(2, goblinState.Members[0].State.ConditionRounds[holdCond]);

        // Tick 1 (goblin ready): prevented from attacking party, takes 4 end_of_turn DoT (20 -> 16), rounds 2 -> 1, cooldown = 2.
        runner.Execute("tick", DeterministicRandom.Shared);
        Assert.Equal(60, (runner.State.Party[0].Tracks["hp"].Current ?? 0) + (runner.State.Party[1].Tracks["hp"].Current ?? 0));
        Assert.Equal(16, runner.VisibleHostiles().Single().LeadHp);
        Assert.Equal(1, goblinState.Members[0].State.ConditionRounds[holdCond]);
        Assert.Equal(2, goblinState.Members[0].Cooldown);

        // Tick 2 (goblin on cooldown 2 -> 1): no DoT, no attack.
        runner.Execute("tick", DeterministicRandom.Shared);
        Assert.Equal(16, runner.VisibleHostiles().Single().LeadHp);
        Assert.Equal(1, goblinState.Members[0].Cooldown);

        // Tick 3 (goblin ready): still prevented from attacking, takes 4 DoT (16 -> 12), condition expires!
        runner.Execute("tick", DeterministicRandom.Shared);
        Assert.Equal(60, (runner.State.Party[0].Tracks["hp"].Current ?? 0) + (runner.State.Party[1].Tracks["hp"].Current ?? 0));
        Assert.Equal(12, runner.VisibleHostiles().Single().LeadHp);
        Assert.DoesNotContain(goblinState.Members[0].State.Conditions, c => c.Id == "searing_hold");

        // Tick 4 (cooldown 2 -> 1), Tick 5 (ready): condition has expired -> goblin strikes front row for 3 damage!
        runner.Execute("tick 2", DeterministicRandom.Shared);
        Assert.Equal(57, (runner.State.Party[0].Tracks["hp"].Current ?? 0) + (runner.State.Party[1].Tracks["hp"].Current ?? 0));
    }

    [Fact]
    public void PartyProjectilePreservesShooterAndWeaponParametersAcrossReorderUnequipAndSaveLoad()
    {
        using TempModules scratch = new();
        WriteFixture(
            scratch.Root,
            campaignExtra: """ "clock": { "mode": "real_time", "tick_ms": 500, "party_cooldown_ticks": 2, "hostile_cooldown_ticks": 6 }, "formation": "phased-rules:rows2" """,
            actorsJson: """
            [
              { "id": "skel_archer", "name": "Skeleton Archer", "at": [3, 0], "sprite": "phased-art:mob_sprite", "movement": "still", "monster": "phased-rules:archer", "aggro_range": 5 }
            ]
            """,
            h4Pack: """["phased-rules:sword"]""");

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "phased-camp"), [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));

        foreach (bool roundTripSave in new[] { false, true })
        {
            CampaignRunner runner = Start(set);

            // Dax (slot 4, Short Bow 5 dmg) shoots east at Skeleton Archer (12 HP).
            Assert.DoesNotContain(runner.Execute("shoot 4 skel_archer", DeterministicRandom.Shared), f => f is RefusedFact);
            Assert.Single(runner.ProjectilesInArea(), p => p.FromParty);

            // Reorder Dax (4) <-> Alden (1), then unequip Dax's Short Bow and equip Longsword (6 dmg).
            Assert.DoesNotContain(runner.Execute("reorder 4 1", DeterministicRandom.Shared), f => f is RefusedFact);
            Assert.Equal("Dax", runner.State.Party[0].Name);
            Assert.Equal("Alden", runner.State.Party[3].Name);
            Assert.DoesNotContain(runner.Execute("unequip 1 bow", DeterministicRandom.Shared), f => f is RefusedFact);
            Assert.DoesNotContain(runner.Execute("equip 1 sword", DeterministicRandom.Shared), f => f is RefusedFact);

            CampaignRunner active = runner;
            if (roundTripSave)
            {
                string savedJson = SaveFile.ToJson(runner.State, set);
                List<ModuleDiagnostic> loadErrors = [];
                CampaignState reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "reorder-proj-save.json", set, loadErrors)!;
                Assert.Empty(loadErrors);
                active = new CampaignRunner(set.Rules!, reloaded);
            }

            // Advance 2 ticks: projectile reaches [3, 0] and impacts Skeleton Archer.
            IReadOnlyList<PlayFact> impactFacts = active.Execute("tick 2", DeterministicRandom.Shared);
            string log = string.Join('\n', impactFacts.OfType<TextFact>().Select(f => f.Text));

            // Original shooter (Dax) and original bow parameters (5 dmg -> 7 HP, NOT Longsword's 6 dmg -> 6 HP) must survive.
            Assert.Equal(7, active.VisibleHostiles().Single().LeadHp);
            Assert.Contains("Dax", log, StringComparison.Ordinal);
            Assert.Contains("Short Bow", log, StringComparison.Ordinal);
            Assert.DoesNotContain("Alden", log, StringComparison.Ordinal);
            Assert.DoesNotContain("Longsword", log, StringComparison.Ordinal);
        }
    }

    /// <summary>Feeds the session <paramref name="frames"/> Engine updates of one 60 Hz step each.</summary>
    private static bool Frames(GameSession session, IEngineContext engine, int frames)
    {
        bool ran = false;
        for (int i = 0; i < frames; i++)
        {
            ran |= session.AdvanceClock(engine, 1, 1.0 / 60.0);
        }

        return ran;
    }

    private static void Input(GameSession session, IEngineContext engine, string json)
    {
        using JsonDocument input = JsonDocument.Parse(json);
        GameCommands.Run(session, engine, input.RootElement);
    }
}
