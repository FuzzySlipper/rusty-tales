using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using Xunit;

namespace RustyTales.Tests;

public sealed class MultiActorCellTests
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

    private static void WriteFixture(
        string root,
        string? campaignExtra = null,
        string? areaExtra = null,
        string? mapJson = null,
        string? actorsJson = null,
        string? eventsJson = null)
    {
        string rulesDir = Path.Combine(root, "multi-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "multi-rules", "kind": "ruleset", "version": "1.0.0", "title": "Multi Rules", "requires": [], "provenance": "Original test fixture." }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 30, "default": 14 },
              { "type": "slot_layout", "id": "slots2", "name": "2 to a cell", "slots": [ { "id": "s1", "x": 0, "y": 0 }, { "id": "s2", "x": 0, "y": 0 } ] },
              { "type": "slot_layout", "id": "slots3", "name": "3 to a cell", "slots": [ { "id": "s1", "x": 0, "y": 0 }, { "id": "s2", "x": 0, "y": 0 }, { "id": "s3", "x": 0, "y": 0 } ] },
              { "type": "slot_layout", "id": "slots4", "name": "4 to a cell", "slots": [ { "id": "s1", "x": 0, "y": 0 }, { "id": "s2", "x": 0, "y": 0 }, { "id": "s3", "x": 0, "y": 0 }, { "id": "s4", "x": 0, "y": 0 } ] },
              { "type": "slot_layout", "id": "slots6", "name": "6 to a cell", "slots": [ { "id": "s1", "x": 0, "y": 0 }, { "id": "s2", "x": 0, "y": 0 }, { "id": "s3", "x": 0, "y": 0 }, { "id": "s4", "x": 0, "y": 0 }, { "id": "s5", "x": 0, "y": 0 }, { "id": "s6", "x": 0, "y": 0 } ] },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "derived", "id": "defense", "name": "Defense", "value": "10" },
              { "type": "derived", "id": "move_speed", "name": "Speed", "value": "3" },
              { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true },
              { "type": "track", "id": "mp", "name": "Mana", "max": "10" },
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
                "id": "slash",
                "name": "Slash",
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
                "id": "monster_bite",
                "name": "Bite",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "use.range",
                "parameters": ["damage", "range"],
                "always": [{ "op": "damage", "track": "hp", "amount": "use.damage", "damage_type": "physical" }]
              },
              {
                "type": "item",
                "id": "blade",
                "name": "Iron Blade",
                "kind": "weapon",
                "cost": 10,
                "currency": "gold",
                "weight": 2,
                "parameters": { "damage": "5", "range": "1" }
              },
              {
                "type": "class",
                "id": "warrior",
                "name": "Warrior",
                "levels": [
                  { "xp": 0, "hp": "40" },
                  { "xp": 500, "hp": "1d10" }
                ],
                "actions": [
                  { "action": "slash", "from_item": "weapon" }
                ]
              },
              {
                "type": "monster",
                "id": "goblin",
                "name": "Goblin",
                "xp": 10,
                "tracks": { "hp": "10", "mp": "0" },
                "stats": { "might": 10, "defense": 10, "move_speed": 3 },
                "actions": [{ "action": "monster_bite", "name": "Dirk", "damage": "1", "range": "1" }]
              },
              {
                "type": "monster",
                "id": "orc",
                "name": "Orc",
                "xp": 20,
                "tracks": { "hp": "15", "mp": "0" },
                "stats": { "might": 14, "defense": 10, "move_speed": 3 },
                "actions": [{ "action": "monster_bite", "name": "Cleaver", "damage": "1", "range": "1" }]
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
              }
            ]
            """);

        string artDir = Path.Combine(root, "multi-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllBytes(Path.Combine(artDir, "walls.png"), SolidPng(512, 128, 110, 110, 120));
        File.WriteAllBytes(Path.Combine(artDir, "actor.png"), SolidPng(16, 16, 180, 60, 60));
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            { "format": 1, "id": "multi-art", "kind": "assets", "version": "1.0.0", "title": "Multi Art", "requires": [], "provenance": "Original test fixture." }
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
              {
                "type": "asset",
                "id": "actor_sprite",
                "media": "sheet",
                "file": "actor.png",
                "frame_size": [16, 16],
                "faces": "right",
                "height": 1
              }
            ]
            """);

        string campDir = Path.Combine(root, "multi-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "multi-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Multi-Actor Cell Probe",
              "requires": [
                { "id": "multi-rules", "version": "^1.0.0" },
                { "id": "multi-art", "version": "^1.0.0" }
              ],
              "provenance": "Original test fixture."
            }
            """);

        string map = mapJson ?? """
            [
              "+--+--+--+--+--+",
              "|              |",
              "+--+--+--+--+--+"
            ]
            """;
        string campaignProps = string.IsNullOrWhiteSpace(campaignExtra) ? "" : $"\n    {campaignExtra.Trim().TrimEnd(',')},";
        string areaProps = string.IsNullOrWhiteSpace(areaExtra) ? "" : $"\n    {areaExtra.Trim().TrimEnd(',')},";
        string actors = actorsJson ?? "[]";
        string extraEvents = string.IsNullOrWhiteSpace(eventsJson) ? "" : ",\n" + eventsJson.Trim().TrimEnd(',');

        File.WriteAllText(Path.Combine(campDir, "campaign.json"), $$"""
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Aric",
                  "creation": "multi-rules:standard",
                  "levels": [{ "class": "multi-rules:warrior", "gain": 40 }],
                  "experience": 0,
                  "attributes": { "might": 16 },
                  "tracks": { "hp": { "current": 40, "max": 40 }, "mp": { "current": 10, "max": 10 } },
                  "balances": { "gold": 50 },
                  "equipment": ["multi-rules:blade"],
                  "pack": [],
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "campaign",
                "id": "probe",
                "name": "Probe",{{campaignProps}}
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Stone Hall",
                "wall_set": "multi-art:walls",{{areaProps}}
                "map": {{map}},
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "actors": {{actors}}
              }{{extraEvents}}
            ]
            """);
    }

    [Fact]
    public void SchemaDescribesAndRejectsInvalidCellSlots()
    {
        using StringWriter areaOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "area"], areaOut, Rules.RepositoryRoot));
        Assert.Contains("cell_slots", areaOut.ToString(), StringComparison.Ordinal);

        using StringWriter campOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "campaign"], campOut, Rules.RepositoryRoot));
        Assert.Contains("cell_slots", campOut.ToString(), StringComparison.Ordinal);

        using TempModules badArea = new();
        WriteFixture(badArea.Root, areaExtra: """ "cell_slots": "multi-rules:nowhere" """);
        ModuleSet badAreaSet = ModuleLoader.Load(Path.Combine(badArea.Root, "multi-camp"), [badArea.Root]);
        Assert.Contains(badAreaSet.Diagnostics, d => d.JsonPath!.EndsWith(".cell_slots", StringComparison.Ordinal));

        // Campaign default + area override resolution: the layout's slot count.
        using TempModules inherited = new();
        WriteFixture(inherited.Root, campaignExtra: """ "cell_slots": "multi-rules:slots3" """);
        ModuleSet inheritedSet = ModuleLoader.Load(Path.Combine(inherited.Root, "multi-camp"), [inherited.Root]);
        Assert.True(inheritedSet.IsValid, string.Join('\n', inheritedSet.Diagnostics.Select(d => d.ToString())));
        CampaignRunner inheritedRunner = Start(inheritedSet);
        Assert.Equal(3, inheritedRunner.MaxActorsPerCell());

        using TempModules overridden = new();
        WriteFixture(overridden.Root, campaignExtra: """ "cell_slots": "multi-rules:slots3" """, areaExtra: """ "cell_slots": "multi-rules:slots4" """);
        ModuleSet overriddenSet = ModuleLoader.Load(Path.Combine(overridden.Root, "multi-camp"), [overridden.Root]);
        Assert.True(overriddenSet.IsValid, string.Join('\n', overriddenSet.Diagnostics.Select(d => d.ToString())));
        CampaignRunner overriddenRunner = Start(overriddenSet);
        Assert.Equal(4, overriddenRunner.MaxActorsPerCell());
    }

    [Fact]
    public void CoLocatedHostilesReportOnLookTargetByIdOrLeadAndSurviveSaveLoad()
    {
        using TempModules scratch = new();
        WriteFixture(
            scratch.Root,
            areaExtra: """ "cell_slots": "multi-rules:slots4" """,
            actorsJson: """
            [
              { "id": "goblin_a", "name": "Goblin A", "at": [1, 0], "sprite": "multi-art:actor_sprite", "movement": "still", "monster": "multi-rules:goblin" },
              { "id": "orc_b", "name": "Orc B", "at": [1, 0], "sprite": "multi-art:actor_sprite", "movement": "still", "monster": "multi-rules:orc" },
              { "id": "goblin_c", "name": "Goblin C", "at": [1, 0], "sprite": "multi-art:actor_sprite", "movement": "still", "monster": "multi-rules:goblin" }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "multi-camp"), [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        CampaignRunner runner = Start(set);

        IReadOnlyList<ActiveActor> atCell = runner.ActorsAt(1, 0);
        Assert.Equal(["goblin_a", "orc_b", "goblin_c"], atCell.Select(a => a.Id).ToArray());

        // Look reports all 3 co-located hostiles.
        LookFact look = Assert.Single(runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        string hostilesLine = Assert.Single(look.Sides, s => s.StartsWith("Hostiles:", StringComparison.Ordinal));
        Assert.Contains("[goblin_a]", hostilesLine, StringComparison.Ordinal);
        Assert.Contains("[orc_b]", hostilesLine, StringComparison.Ordinal);
        Assert.Contains("[goblin_c]", hostilesLine, StringComparison.Ordinal);

        // Walking into the co-located hostile square refuses and names the blockers.
        RefusedFact blocked = Assert.Single(runner.Execute("east", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("Goblin A, Orc B, and Goblin C block the way east", blocked.Reason, StringComparison.Ordinal);
        Assert.Equal((0, 0), (runner.State.X, runner.State.Y));

        // Explicit ID targets Orc B without touching Goblin A or Goblin C.
        runner.Execute("attack 1 orc_b", DeterministicRandom.Shared);
        IReadOnlyList<VisibleHostile> afterOrcHit = runner.VisibleHostiles();
        Assert.Equal(10, afterOrcHit.Single(h => h.Actor.Id == "goblin_a").LeadHp);
        Assert.Equal(10, afterOrcHit.Single(h => h.Actor.Id == "orc_b").LeadHp);
        Assert.Equal(10, afterOrcHit.Single(h => h.Actor.Id == "goblin_c").LeadHp);

        // Omitted target hits deterministic lead target (goblin_a).
        runner.Execute("attack 1", DeterministicRandom.Shared);
        IReadOnlyList<VisibleHostile> afterLeadHit = runner.VisibleHostiles();
        Assert.Equal(5, afterLeadHit.Single(h => h.Actor.Id == "goblin_a").LeadHp);
        Assert.Equal(10, afterLeadHit.Single(h => h.Actor.Id == "orc_b").LeadHp);

        // Save and reload preserves all co-located positions and individual HP.
        string saved = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadErrors = [];
        CampaignState reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "multi-save.json", set, loadErrors)!;
        Assert.Empty(loadErrors);
        CampaignRunner resumed = new(set.Rules!, reloaded);
        Assert.Equal(["goblin_a", "orc_b", "goblin_c"], resumed.ActorsAt(1, 0).Select(a => a.Id).ToArray());
        IReadOnlyList<VisibleHostile> resumedHostiles = resumed.VisibleHostiles();
        Assert.Equal(5, resumedHostiles.Single(h => h.Actor.Id == "goblin_a").LeadHp);
        Assert.Equal(10, resumedHostiles.Single(h => h.Actor.Id == "orc_b").LeadHp);
        Assert.Equal(10, resumedHostiles.Single(h => h.Actor.Id == "goblin_c").LeadHp);

        // Defeating goblin_a leaves orc_b and goblin_c holding [1, 0].
        resumed.Execute("attack 1 goblin_a", DeterministicRandom.Shared);
        Assert.Equal(["orc_b", "goblin_c"], resumed.ActorsAt(1, 0).Select(a => a.Id).ToArray());
        RefusedFact stillBlocked = Assert.Single(resumed.Execute("east", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("Orc B and Goblin C block the way east", stillBlocked.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void MovementStackingRespectsMaxActorsPerCellAndNeverEntersPartySquare()
    {
        string corridorActors = """
            [
              { "id": "raider_1", "name": "Raider 1", "at": [1, 0], "sprite": "multi-art:actor_sprite", "movement": "chase", "aggro_range": 5, "monster": "multi-rules:orc" },
              { "id": "raider_2", "name": "Raider 2", "at": [2, 0], "sprite": "multi-art:actor_sprite", "movement": "chase", "aggro_range": 5, "monster": "multi-rules:orc" },
              { "id": "raider_3", "name": "Raider 3", "at": [3, 0], "sprite": "multi-art:actor_sprite", "movement": "chase", "aggro_range": 5, "monster": "multi-rules:orc" }
            ]
            """;

        // Capacity 2: raider_2 stacks onto [1, 0] with raider_1; raider_3 holds at [3, 0] while [1, 0] is full,
        // then advances and stacks with raider_2 once raider_1 is defeated.
        using (TempModules capped = new())
        {
            WriteFixture(capped.Root, areaExtra: """ "cell_slots": "multi-rules:slots2" """, actorsJson: corridorActors);
            ModuleSet set = ModuleLoader.Load(Path.Combine(capped.Root, "multi-camp"), [capped.Root]);
            Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
            CampaignRunner runner = Start(set);

            Assert.DoesNotContain(runner.Execute("attack 1 raider_1", DeterministicRandom.Shared), f => f is RefusedFact);
            Assert.DoesNotContain(runner.Execute("attack 1 raider_1", DeterministicRandom.Shared), f => f is RefusedFact);

            Assert.Empty(runner.ActorsAt(0, 0));
            Assert.Equal(["raider_1", "raider_2"], runner.ActorsAt(1, 0).Select(a => a.Id).ToArray());
            Assert.Equal(["raider_3"], runner.ActorsAt(3, 0).Select(a => a.Id).ToArray());

            // 3rd hit defeats raider_1 (15 HP / 5 dmg), freeing a slot on [1, 0] so raider_3 advances to [2, 0].
            Assert.DoesNotContain(runner.Execute("attack 1 raider_1", DeterministicRandom.Shared), f => f is RefusedFact);
            Assert.Equal(["raider_2"], runner.ActorsAt(1, 0).Select(a => a.Id).ToArray());
            Assert.Equal(["raider_3"], runner.ActorsAt(2, 0).Select(a => a.Id).ToArray());

            // Next turn raider_3 steps into [1, 0] alongside raider_2 (reaching cap 2 again), never entering [0, 0].
            Assert.DoesNotContain(runner.Execute("attack 1 raider_2", DeterministicRandom.Shared), f => f is RefusedFact);
            Assert.Empty(runner.ActorsAt(0, 0));
            Assert.Equal(["raider_2", "raider_3"], runner.ActorsAt(1, 0).Select(a => a.Id).ToArray());
        }

        // Default capacity 1: raider_2 cannot stack onto [1, 0] and stays queued at [2, 0].
        using (TempModules single = new())
        {
            WriteFixture(single.Root, actorsJson: corridorActors);
            ModuleSet set = ModuleLoader.Load(Path.Combine(single.Root, "multi-camp"), [single.Root]);
            Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
            CampaignRunner runner = Start(set);

            Assert.DoesNotContain(runner.Execute("attack 1 raider_1", DeterministicRandom.Shared), f => f is RefusedFact);
            Assert.DoesNotContain(runner.Execute("attack 1 raider_1", DeterministicRandom.Shared), f => f is RefusedFact);

            Assert.Empty(runner.ActorsAt(0, 0));
            Assert.Equal(["raider_1"], runner.ActorsAt(1, 0).Select(a => a.Id).ToArray());
            Assert.Equal(["raider_2"], runner.ActorsAt(2, 0).Select(a => a.Id).ToArray());
            Assert.Equal(["raider_3"], runner.ActorsAt(3, 0).Select(a => a.Id).ToArray());
        }
    }

    [Fact]
    public void CoLocatedFriendlyNpcsDisambiguateTalkByNameAndAllowMixedCellTalk()
    {
        using TempModules scratch = new();
        WriteFixture(
            scratch.Root,
            areaExtra: """ "cell_slots": "multi-rules:slots4" """,
            actorsJson: """
            [
              { "id": "alice", "name": "Alice", "at": [1, 0], "sprite": "multi-art:actor_sprite", "movement": "still", "event": "alice_talk" },
              { "id": "bob", "name": "Bob", "at": [1, 0], "sprite": "multi-art:actor_sprite", "movement": "still", "event": "bob_talk" },
              { "id": "sage", "name": "Sage", "at": [2, 0], "sprite": "multi-art:actor_sprite", "movement": "still", "event": "sage_talk" },
              { "id": "sentry", "name": "Sentry", "at": [2, 0], "sprite": "multi-art:actor_sprite", "movement": "still", "monster": "multi-rules:goblin" }
            ]
            """,
            eventsJson: """
              { "type": "event", "id": "alice_talk", "kind": "text", "text": "Alice greets you." },
              { "type": "event", "id": "bob_talk", "kind": "text", "text": "Bob nods." },
              { "type": "event", "id": "sage_talk", "kind": "text", "text": "The sage whispers advice." }
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "multi-camp"), [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        CampaignRunner runner = Start(set);

        // Look lists both co-located NPCs.
        LookFact look = Assert.Single(runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        string nearbyLine = Assert.Single(look.Sides, s => s.StartsWith("Nearby:", StringComparison.Ordinal));
        Assert.Contains("Alice (east)", nearbyLine, StringComparison.Ordinal);
        Assert.Contains("Bob (east)", nearbyLine, StringComparison.Ordinal);

        // Walking east refuses naming both.
        RefusedFact walkBlocked = Assert.Single(runner.Execute("east", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("Alice and Bob are standing east", walkBlocked.Reason, StringComparison.Ordinal);

        // Ambiguous talk and talk east prompt for talk <name>.
        RefusedFact ambig1 = Assert.Single(runner.Execute("talk", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("Alice [alice]", ambig1.Reason, StringComparison.Ordinal);
        Assert.Contains("Bob [bob]", ambig1.Reason, StringComparison.Ordinal);

        RefusedFact ambig2 = Assert.Single(runner.Execute("talk east", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("Alice [alice]", ambig2.Reason, StringComparison.Ordinal);
        Assert.Contains("Bob [bob]", ambig2.Reason, StringComparison.Ordinal);

        // Explicit talk <name> reaches each NPC cleanly.
        TextFact aliceText = Assert.Single(runner.Execute("talk alice", DeterministicRandom.Shared).OfType<TextFact>());
        Assert.Equal("Alice greets you.", aliceText.Text);
        TextFact bobText = Assert.Single(runner.Execute("talk bob", DeterministicRandom.Shared).OfType<TextFact>());
        Assert.Equal("Bob nods.", bobText.Text);

        // Move to [3, 0] facing west toward mixed cell [2, 0] (1 friendly Sage + 1 hostile Sentry).
        runner.State.X = 3;
        runner.State.Y = 0;
        runner.State.Facing = Facing.West;
        TextFact sageText = Assert.Single(runner.Execute("talk west", DeterministicRandom.Shared).OfType<TextFact>());
        Assert.Equal("The sage whispers advice.", sageText.Text);
    }

    [Fact]
    public void ScheduledActorsRespectCellCapacityOnAreaEntry()
    {
        using TempModules scratch = new();
        WriteFixture(
            scratch.Root,
            areaExtra: """ "cell_slots": "multi-rules:slots2" """,
            actorsJson: """
            [
              { "id": "npc_1", "name": "NPC 1", "at": [4, 0], "sprite": "multi-art:actor_sprite", "movement": "still", "event": "greet", "schedule": [{ "when": "true", "at": [2, 0] }] },
              { "id": "npc_2", "name": "NPC 2", "at": [4, 0], "sprite": "multi-art:actor_sprite", "movement": "still", "event": "greet", "schedule": [{ "when": "true", "at": [2, 0] }] },
              { "id": "npc_3", "name": "NPC 3", "at": [4, 0], "sprite": "multi-art:actor_sprite", "movement": "still", "event": "greet", "schedule": [{ "when": "true", "at": [2, 0] }] }
            ]
            """,
            eventsJson: """
              { "type": "event", "id": "greet", "kind": "text", "text": "Hello." }
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "multi-camp"), [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        CampaignRunner runner = Start(set);

        Assert.Equal(["npc_1", "npc_2"], runner.ActorsAt(2, 0).Select(a => a.Id).ToArray());
        ActiveActor spilled = runner.ActorsInArea().Single(a => a.Id == "npc_3");
        Assert.NotEqual((2, 0), (spilled.X, spilled.Y));
        Assert.Equal(1, Math.Abs(spilled.X - 2) + Math.Abs(spilled.Y - 0));
    }

    [Fact]
    public void SceneViewSubCellSlotsAndProjectionHandleCoLocatedActorsCleanly()
    {
        // Single actor stays centered at full scale.
        (float x1, float z1, float s1) = SceneView.ActorSubCellSlot(0, 1);
        Assert.Equal((0f, 0f, 1f), (x1, z1, s1));

        // 2, 3, 4, and 5 actors get pairwise distinct offsets strictly within cell bounds and scaled down.
        // For 2..4 actors, X and Z coordinates are also pairwise distinct so cardinal first-person views avoid stacking directly behind another actor.
        foreach (int count in (int[])[2, 3, 4, 5])
        {
            List<(float X, float Z, float S)> slots = Enumerable.Range(0, count)
                .Select(i => SceneView.ActorSubCellSlot(i, count))
                .ToList();
            Assert.Equal(count, slots.Select(p => (MathF.Round(p.X, 3), MathF.Round(p.Z, 3))).Distinct().Count());
            if (count <= 4)
            {
                Assert.Equal(count, slots.Select(p => MathF.Round(p.X, 3)).Distinct().Count());
                Assert.Equal(count, slots.Select(p => MathF.Round(p.Z, 3)).Distinct().Count());
            }

            Assert.All(slots, slot =>
            {
                Assert.InRange(slot.X, -0.35f, 0.35f);
                Assert.InRange(slot.Z, -0.35f, 0.35f);
                Assert.InRange(slot.S, 0.5f, 0.9f);
            });
        }

        // SessionProjection emits all co-located visible actors and hostiles cleanly.
        using TempModules scratch = new();
        WriteFixture(
            scratch.Root,
            areaExtra: """ "cell_slots": "multi-rules:slots4" """,
            actorsJson: """
            [
              { "id": "goblin_a", "name": "Goblin A", "at": [1, 0], "sprite": "multi-art:actor_sprite", "movement": "still", "monster": "multi-rules:goblin" },
              { "id": "orc_b", "name": "Orc B", "at": [1, 0], "sprite": "multi-art:actor_sprite", "movement": "still", "monster": "multi-rules:orc" },
              { "id": "guide", "name": "Guide", "at": [1, 0], "sprite": "multi-art:actor_sprite", "movement": "still", "event": "hi" }
            ]
            """,
            eventsJson: """
              { "type": "event", "id": "hi", "kind": "text", "text": "Hi!" }
            """);

        string rulesPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "multi-rules"), scratch);
        string artPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "multi-art"), scratch);
        string campPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "multi-camp"), scratch);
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

            JsonObject projection = SessionProjection.Build(session);
            JsonArray actors = Assert.IsType<JsonArray>(projection["actors"]);
            Assert.Equal(3, actors.Count);
            Assert.All(actors, a =>
            {
                Assert.Equal(1, a!["x"]!.GetValue<int>());
                Assert.Equal(0, a["y"]!.GetValue<int>());
                Assert.True(a["adjacent"]!.GetValue<bool>());
            });

            JsonArray hostiles = Assert.IsType<JsonArray>(projection["hostiles"]);
            Assert.Equal(["goblin_a", "orc_b"], hostiles.Select(h => h!["id"]!.GetValue<string>()).ToArray());
        });
    }
}
