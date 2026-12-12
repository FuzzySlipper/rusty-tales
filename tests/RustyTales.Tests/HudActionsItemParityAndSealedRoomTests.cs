using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Domains;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

public sealed class HudActionsItemParityAndSealedRoomTests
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

    private static string WriteFixtureRuleset(string root)
    {
        string rulesDir = Path.Combine(root, "voyage-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            {
              "format": 1,
              "id": "voyage-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Voyage Fixture Rules",
              "requires": [],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), """
            [
              { "type": "attribute", "id": "grit", "name": "Grit", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "vitality", "name": "Vitality", "from_levels": true },
              { "type": "currency", "id": "silver", "name": "Silver" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "condition", "id": "warded", "name": "Warded", "modifiers": [] },
              {
                "type": "item",
                "id": "ally_salve",
                "name": "Ally Salve",
                "kind": "consumable",
                "cost": 5,
                "currency": "silver",
                "weight": 0.1,
                "use": {
                  "target": "ally",
                  "text": "Cool balm mends the wound.",
                  "operations": [
                    { "op": "heal", "track": "vitality", "amount": "4" }
                  ]
                }
              },
              {
                "type": "item",
                "id": "party_hymn",
                "name": "Party Hymn Scroll",
                "kind": "consumable",
                "cost": 8,
                "currency": "silver",
                "weight": 0.1,
                "use": {
                  "target": "party",
                  "text": "A warm chord steadies the whole crew.",
                  "duration_steps": "5",
                  "operations": [
                    { "op": "heal", "track": "vitality", "amount": "3" },
                    { "op": "apply_condition", "condition": "warded" }
                  ]
                }
              },
              {
                "type": "item",
                "id": "self_draught",
                "name": "Self Draught",
                "kind": "consumable",
                "cost": 4,
                "currency": "silver",
                "weight": 0.1,
                "use": {
                  "target": "self",
                  "operations": [
                    { "op": "heal", "track": "vitality", "amount": "2" }
                  ]
                }
              },
              {
                "type": "item",
                "id": "sextant",
                "name": "Brass Sextant",
                "kind": "tool",
                "cost": 20,
                "currency": "silver",
                "weight": 0.5,
                "charges": 2,
                "use": {
                  "target": "none",
                  "locate": true,
                  "text": "You sight the stars with the sextant."
                }
              },
              {
                "type": "item",
                "id": "recall_stone",
                "name": "Recall Stone",
                "kind": "tool",
                "cost": 25,
                "currency": "silver",
                "weight": 0.2,
                "use": {
                  "target": "none",
                  "return_to_start": true,
                  "text": "The stone flashes, pulling the party home."
                }
              },
              { "type": "class", "id": "sailor", "name": "Sailor", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["grit"], "attribute_roll": "3d6", "assignment": "in-order" },
              {
                "type": "action",
                "id": "strike",
                "name": "Strike",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "1",
                "always": [
                  { "op": "damage", "track": "vitality", "amount": "6" }
                ]
              },
              {
                "type": "action",
                "id": "advance",
                "name": "Advance",
                "cost": { "move": 1 },
                "target": "enemy",
                "always": [
                  { "op": "move", "distance": "5" }
                ]
              },
              {
                "type": "combat",
                "id": "skirmish",
                "name": "Skirmish",
                "track": "vitality",
                "initiative": "self.grit",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "round_seconds": 6,
                "round_limit": 12,
                "budget": [{ "id": "action", "per_turn": 1 }, { "id": "move", "per_turn": 1 }],
                "defeated": "self.vitality <= 0",
                "actions": [{ "action": "advance" }, { "action": "strike" }],
                "field": {
                  "width": 7,
                  "height": 5,
                  "metric": "manhattan",
                  "terrain": {
                    "#": { "name": "Wall", "passable": false, "blocks_sight": true }
                  }
                }
              },
              {
                "type": "monster",
                "id": "sentinel",
                "name": "Vault Sentinel",
                "xp": 10,
                "tracks": { "vitality": 12 },
                "stats": { "grit": 8 },
                "actions": [{ "action": "advance" }, { "action": "strike" }]
              }
            ]
            """);
        return rulesDir;
    }

    private static string WriteFixtureArt(string root)
    {
        string artDir = Path.Combine(root, "voyage-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            {
              "format": 1,
              "id": "voyage-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Voyage Fixture Art",
              "requires": [],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllBytes(Path.Combine(artDir, "sailor.png"), SolidPng(16, 16, 40, 120, 210));
        File.WriteAllBytes(Path.Combine(artDir, "ship.png"), SolidPng(16, 16, 180, 120, 50));
        File.WriteAllBytes(Path.Combine(artDir, "tiles.png"), SolidPng(32, 16, 60, 150, 70));
        File.WriteAllText(Path.Combine(artDir, "assets.json"), """
            [
              { "type": "asset", "id": "sailor_sheet", "media": "sheet", "file": "sailor.png", "frame_size": [16, 16], "faces": "right", "height": 1 },
              { "type": "asset", "id": "ship_sheet", "media": "sheet", "file": "ship.png", "frame_size": [16, 16], "faces": "right", "height": 1 },
              { "type": "asset", "id": "tile_sheet", "media": "sheet", "file": "tiles.png", "frame_size": [16, 16] }
            ]
            """);
        return artDir;
    }

    private static string SailorNpcJson(string id, string name, string packJson = "[]")
    {
        return $$"""
            {
              "type": "npc",
              "id": "{{id}}",
              "character": {
                "name": "{{name}}",
                "creation": "voyage-rules:standard",
                "levels": [{ "class": "voyage-rules:sailor", "gain": 20 }],
                "experience": 0,
                "attributes": { "grit": 12 },
                "tracks": { "vitality": { "current": 20, "max": 20 } },
                "balances": {},
                "equipment": [],
                "pack": {{packJson}},
                "conditions": []
              }
            }
            """;
    }

    private static ModuleSet LoadFixture(string campaignDir, params string[] searchRoots)
    {
        ModuleSet set = ModuleLoader.Load(campaignDir, searchRoots);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => d.ToString())));
        return set;
    }

    private static CampaignRunner StartCampaign(ModuleSet set, ulong seed = 11)
    {
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    [Fact]
    public void ModuleGraph_MarksAreaWanderingZoneEventsAndCampaignActionsReachable()
    {
        using TempModules scratch = new();
        WriteFixtureRuleset(scratch.Root);
        WriteFixtureArt(scratch.Root);
        string campDir = Path.Combine(scratch.Root, "graph-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "graph-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Graph Reachability Fixture",
              "requires": [{ "id": "voyage-rules", "version": "^0.1.0" }, { "id": "voyage-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), $$"""
            [
              { "type": "variable", "id": "wind", "value_type": "text", "initial": "'North'" },
              {{SailorNpcJson("captain", "Captain")}},
              {
                "type": "encounter",
                "id": "sea_patrol",
                "name": "Sea Patrol",
                "monsters": [{ "monster": "voyage-rules:sentinel", "count": "1" }]
              },
              {
                "type": "event",
                "id": "wander_default",
                "kind": "combat",
                "encounter": "sea_patrol"
              },
              {
                "type": "event",
                "id": "wander_reef",
                "kind": "combat",
                "encounter": "sea_patrol"
              },
              {
                "type": "event",
                "id": "shift_wind",
                "kind": "set",
                "variable": "wind",
                "value": "'East'"
              },
              {
                "type": "area",
                "id": "bay",
                "name": "Quiet Bay",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "cells": [
                  { "at": [1, 0], "zone": "reef" }
                ],
                "wandering": {
                  "chance": 0.1,
                  "event": "wander_default",
                  "zones": {
                    "reef": { "chance": 0.5, "event": "wander_reef" }
                  }
                },
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "voyage",
                "name": "Voyage",
                "start": { "area": "bay", "entry": "start" },
                "party": { "min": 1, "max": 2 },
                "starting_party": ["captain"],
                "actions": [
                  { "id": "trim", "label": "Trim Sails", "event": "shift_wind" }
                ]
              }
            ]
            """);

        ModuleSet set = LoadFixture(campDir, scratch.Root);
        ModuleGraph graph = ModuleGraphBuilder.Build(set);

        Assert.DoesNotContain(graph.Issues, i => i.Code == "unreachable_event");
        Assert.True(graph.Events.Single(e => e.Id == "graph-camp:wander_default").Reachable);
        Assert.True(graph.Events.Single(e => e.Id == "graph-camp:wander_reef").Reachable);
        Assert.True(graph.Events.Single(e => e.Id == "graph-camp:shift_wind").Reachable);
    }

    [Fact]
    public void ItemUse_SupportsTargetModesLocateReturnToStartAndText_InFixtureAndClassicRulesets()
    {
        using TempModules scratch = new();
        WriteFixtureRuleset(scratch.Root);
        WriteFixtureArt(scratch.Root);
        string campDir = Path.Combine(scratch.Root, "item-parity-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "item-parity-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Item Use Parity Fixture",
              "requires": [{ "id": "voyage-rules", "version": "^0.1.0" }, { "id": "voyage-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        string packJson = """
            [
              "voyage-rules:ally_salve",
              "voyage-rules:ally_salve",
              "voyage-rules:party_hymn",
              "voyage-rules:self_draught",
              "voyage-rules:sextant",
              "voyage-rules:recall_stone"
            ]
            """;
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), $$"""
            [
              {{SailorNpcJson("captain", "Captain", packJson)}},
              {{SailorNpcJson("mate", "First Mate")}},
              {
                "type": "area",
                "id": "deck",
                "name": "Foredeck",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "parity",
                "name": "Parity Voyage",
                "start": { "area": "deck", "entry": "start" },
                "party": { "min": 1, "max": 2 },
                "starting_party": ["captain", "mate"]
              }
            ]
            """);

        ModuleSet set = LoadFixture(campDir, scratch.Root);
        CampaignRunner runner = StartCampaign(set, seed: 11);

        Character captain = runner.State.Party[0];
        Character mate = runner.State.Party[1];
        captain.Tracks["vitality"].Current = 10m;
        mate.Tracks["vitality"].Current = 8m;

        // 1. target: "ally" with explicit target member 2
        IReadOnlyList<PlayFact> allyFacts = runner.Execute("use 1 ally_salve 2", DeterministicRandom.Shared);
        Assert.Contains(allyFacts.OfType<TextFact>(), t => t.Text.Contains("Cool balm"));
        Assert.Equal(10m, captain.Tracks["vitality"].Current);
        Assert.Equal(12m, mate.Tracks["vitality"].Current);

        // 2. target: "ally" with omitted target defaults to user (member 1)
        runner.Execute("use 1 ally_salve", DeterministicRandom.Shared);
        Assert.Equal(14m, captain.Tracks["vitality"].Current);

        // 3. target: "self" refuses targeting another member, succeeds on self
        IReadOnlyList<PlayFact> badSelf = runner.Execute("use 1 self_draught 2", DeterministicRandom.Shared);
        Assert.Contains(badSelf, f => f is RefusedFact);
        runner.Execute("use 1 self_draught", DeterministicRandom.Shared);
        Assert.Equal(16m, captain.Tracks["vitality"].Current);

        // 4. target: "party" refuses explicit target, heals + applies timed condition to all members
        IReadOnlyList<PlayFact> badParty = runner.Execute("use 1 party_hymn 1", DeterministicRandom.Shared);
        Assert.Contains(badParty, f => f is RefusedFact);
        IReadOnlyList<PlayFact> partyFacts = runner.Execute("use 1 party_hymn", DeterministicRandom.Shared);
        Assert.Contains(partyFacts.OfType<TextFact>(), t => t.Text.Contains("warm chord"));
        Assert.Equal(19m, captain.Tracks["vitality"].Current);
        Assert.Equal(15m, mate.Tracks["vitality"].Current);
        Assert.Contains(captain.Conditions, c => c.Id == "warded");
        Assert.Contains(mate.Conditions, c => c.Id == "warded");

        // 5. target: "none" with locate: true (no operations required) + consumes 1 of 2 charges
        runner.Execute("forward", DeterministicRandom.Shared);
        Assert.Equal((1, 0), (runner.State.X, runner.State.Y));
        IReadOnlyList<PlayFact> sextantFacts = runner.Execute("use 1 sextant", DeterministicRandom.Shared);
        Assert.Contains(sextantFacts.OfType<TextFact>(), t => t.Text.Contains("sight the stars"));
        LookFact look = Assert.Single(sextantFacts.OfType<LookFact>());
        Assert.Equal(1, look.X);
        Assert.Equal(0, look.Y);

        // 6. target: "none" with return_to_start: true teleports party back to [0, 0]
        IReadOnlyList<PlayFact> recallFacts = runner.Execute("use 1 recall_stone", DeterministicRandom.Shared);
        Assert.Contains(recallFacts.OfType<TextFact>(), t => t.Text.Contains("pulling the party home"));
        Assert.Contains(recallFacts.OfType<ArrivedFact>(), a => a.X == 0 && a.Y == 0);
        Assert.Equal((0, 0), (runner.State.X, runner.State.Y));

        // 7. Also prove item.use parity against modules/classic (second ruleset shape)
        string classicCampDir = Path.Combine(scratch.Root, "classic-parity");
        Directory.CreateDirectory(classicCampDir);
        File.WriteAllText(Path.Combine(classicCampDir, "module.json"), """
            {
              "format": 1,
              "id": "classic-parity",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Classic Item Parity",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "voyage-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(classicCampDir, "campaign.json"), """
            [
              {
                "type": "item",
                "id": "escape_gem",
                "name": "Escape Gem",
                "kind": "consumable",
                "cost": 10,
                "currency": "classic:gold",
                "weight": 0.1,
                "use": {
                  "target": "none",
                  "return_to_start": true,
                  "text": "The gem shatters in silver light."
                }
              },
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
                  "pack": ["escape_gem"],
                  "conditions": []
                }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Entry Hall",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "classic_run",
                "name": "Classic Run",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["delver"]
              }
            ]
            """);

        ModuleSet classicSet = LoadFixture(classicCampDir, scratch.Root, Path.Combine(Rules.RepositoryRoot, "modules"));
        CampaignRunner classicRunner = StartCampaign(classicSet, seed: 13);
        classicRunner.Execute("forward", DeterministicRandom.Shared);
        Assert.Equal(1, classicRunner.State.X);
        IReadOnlyList<PlayFact> gemFacts = classicRunner.Execute("use 1 escape_gem", DeterministicRandom.Shared);
        Assert.Contains(gemFacts.OfType<ArrivedFact>(), a => a.X == 0 && a.Y == 0);
        Assert.Equal(0, classicRunner.State.X);

        // 8. Load-time validation rejects invalid item.use combinations
        string invalidDir = Path.Combine(scratch.Root, "invalid-use");
        Directory.CreateDirectory(invalidDir);
        File.WriteAllText(Path.Combine(invalidDir, "module.json"), """
            {
              "format": 1,
              "id": "invalid-use",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Invalid Item Use",
              "requires": [{ "id": "voyage-rules", "version": "^0.1.0" }, { "id": "voyage-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(invalidDir, "campaign.json"), """
            [
              {
                "type": "item",
                "id": "empty_use",
                "name": "Empty Use",
                "kind": "consumable",
                "cost": 1,
                "currency": "voyage-rules:silver",
                "weight": 0.1,
                "use": {}
              },
              {
                "type": "item",
                "id": "none_with_ops",
                "name": "None With Ops",
                "kind": "consumable",
                "cost": 1,
                "currency": "voyage-rules:silver",
                "weight": 0.1,
                "use": {
                  "target": "none",
                  "operations": [{ "op": "heal", "track": "voyage-rules:vitality", "amount": "1" }]
                }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "bad",
                "name": "Bad",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 1 }
              }
            ]
            """);

        ModuleSet invalidSet = ModuleLoader.Load(invalidDir, [scratch.Root]);
        Assert.False(invalidSet.IsValid);
        Assert.Contains(invalidSet.Diagnostics, d => d.Rule == "item.use" && d.JsonPath!.EndsWith(".use"));
        Assert.Contains(invalidSet.Diagnostics, d => d.Rule == "item.use" && d.JsonPath!.EndsWith(".use.target"));
    }

    [Fact]
    public void SealedRoom_AutoCombat_SeeksWallOpeningTriggerAndAdvancesWhenUnbreachable()
    {
        using TempModules scratch = new();
        WriteFixtureRuleset(scratch.Root);
        WriteFixtureArt(scratch.Root);
        string campDir = Path.Combine(scratch.Root, "sealed-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "sealed-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Sealed Room Fixture",
              "requires": [{ "id": "voyage-rules", "version": "^0.1.0" }, { "id": "voyage-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), $$"""
            [
              {{SailorNpcJson("captain", "Captain")}},
              {
                "type": "encounter",
                "id": "switch_vault",
                "name": "Switch Vault",
                "terrain": [
                  "...#...",
                  "...#...",
                  "...#...",
                  "...#...",
                  "...#..."
                ],
                "monsters": [{ "monster": "voyage-rules:sentinel", "count": "1" }],
                "triggers": [
                  {
                    "id": "floor_plate",
                    "at": [1, 0],
                    "side": "party",
                    "open": [[3, 2]],
                    "text": "The stone partition slides open!"
                  }
                ]
              },
              {
                "type": "encounter",
                "id": "solid_vault",
                "name": "Solid Vault",
                "terrain": [
                  "...#...",
                  "...#...",
                  "...#...",
                  "...#...",
                  "...#..."
                ],
                "monsters": [{ "monster": "voyage-rules:sentinel", "count": "1" }]
              },
              {
                "type": "area",
                "id": "vault",
                "name": "Vault",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "sealed",
                "name": "Sealed",
                "start": { "area": "vault", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["captain"]
              }
            ]
            """);

        ModuleSet set = LoadFixture(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition combat = rules.OfType(DefinitionTypes.Combat).Single();
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        // Case A: Switch vault — party fighter walks to trigger [1, 0], opens [3, 2], breaches wall, and wins!
        Character partyA = CampaignRunner.StartingParty(rules, campaign)![0];
        Definition switchEnc = rules.Find(DefinitionTypes.Encounter, "switch_vault", out _)!;
        DiceRoller diceA = new(DeterministicRandom.Shared, 42UL, "switch_vault");
        CombatSide partySideA = new("Party", [Combatant.FromCharacter(rules, partyA)]);
        CombatSide monsterSideA = new(switchEnc.Name, Encounters.Spawn(rules, switchEnc, diceA));
        CombatSetup sealedSetup = new([new Cell(0, 2), new Cell(6, 2)]);
        CombatResult switchResult = CombatRunner.Run(
            rules,
            combat,
            [partySideA, monsterSideA],
            diceA,
            maxRounds: 12,
            encounter: switchEnc,
            setup: sealedSetup);

        Assert.Contains(switchResult.Facts.OfType<FieldTriggerFact>(), f => f.At == new Cell(1, 0) && f.OpenedCells.Contains(new Cell(3, 2)));
        Assert.Equal(0, switchResult.Winner);

        // Case B: Solid vault with no switch — both sides still advance up to the wall instead of standing still!
        Character partyB = CampaignRunner.StartingParty(rules, campaign)![0];
        Definition solidEnc = rules.Find(DefinitionTypes.Encounter, "solid_vault", out _)!;
        DiceRoller diceB = new(DeterministicRandom.Shared, 42UL, "solid_vault");
        CombatSide partySideB = new("Party", [Combatant.FromCharacter(rules, partyB)]);
        CombatSide monsterSideB = new(solidEnc.Name, Encounters.Spawn(rules, solidEnc, diceB));
        CombatResult solidResult = CombatRunner.Run(
            rules,
            combat,
            [partySideB, monsterSideB],
            diceB,
            maxRounds: 4,
            encounter: solidEnc,
            setup: sealedSetup);

        Assert.Null(solidResult.Winner);
        List<MoveFact> moves = solidResult.Facts.OfType<MoveFact>().ToList();
        Assert.Contains(moves, m => m.Who == "Captain" && m.To.X == 2);
        Assert.Contains(moves, m => m.Who.Contains("Vault Sentinel") && m.To.X == 4);
    }

    [Fact]
    public void CampaignHudActionsAndMoveActor_WorkInCliSaveLoadAndSessionProjection()
    {
        using TempModules scratch = new();
        string rulesDir = WriteFixtureRuleset(scratch.Root);
        string artDir = WriteFixtureArt(scratch.Root);
        string campDir = Path.Combine(scratch.Root, "hud-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "hud-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "HUD, Actions, MoveActor Fixture",
              "requires": [{ "id": "voyage-rules", "version": "^0.1.0" }, { "id": "voyage-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), $$"""
            [
              { "type": "variable", "id": "wind", "value_type": "text", "initial": "'North'" },
              { "type": "variable", "id": "food", "value_type": "number", "initial": "42" },
              { "type": "variable", "id": "sailing", "value_type": "boolean", "initial": "true" },
              {
                "type": "figure",
                "id": "sailor_fig",
                "class": "voyage-rules:sailor",
                "sprite": "voyage-art:sailor_sheet"
              },
              {{SailorNpcJson("captain", "Captain", "[\"voyage-rules:sextant\"]")}},
              {
                "type": "tileset",
                "id": "sea_tiles",
                "name": "Sea Tiles",
                "sheet": "voyage-art:tile_sheet",
                "tiles": {
                  "w": { "name": "Water", "passable": true, "tile": 0 },
                  "g": { "name": "Grass", "passable": true, "tile": 1 }
                }
              },
              {
                "type": "event",
                "id": "board_ship",
                "kind": "set",
                "variable": "sailing",
                "value": "true",
                "next": "board_msg"
              },
              {
                "type": "event",
                "id": "board_msg",
                "kind": "text",
                "text": "You climb aboard the frigate."
              },
              {
                "type": "event",
                "id": "disembark_park",
                "kind": "move_actor",
                "actor": "frigate",
                "next": "disembark_flag"
              },
              {
                "type": "event",
                "id": "disembark_flag",
                "kind": "set",
                "variable": "sailing",
                "value": "false",
                "next": "disembark_msg"
              },
              {
                "type": "event",
                "id": "disembark_msg",
                "kind": "text",
                "text": "You anchor the frigate here and step ashore."
              },
              {
                "type": "event",
                "id": "recall_harbor",
                "kind": "move_actor",
                "actor": "frigate",
                "area": "coast",
                "at": [0, 0],
                "next": "recall_msg"
              },
              {
                "type": "event",
                "id": "recall_msg",
                "kind": "text",
                "text": "The frigate returns to harbor."
              },
              {
                "type": "area",
                "id": "coast",
                "name": "Emerald Coast",
                "view": "overhead",
                "tilemap": {
                  "tileset": "sea_tiles",
                  "layers": [
                    [
                      "www",
                      "wgg",
                      "ggg"
                    ]
                  ]
                },
                "actors": [
                  {
                    "id": "frigate",
                    "name": "Parked Frigate",
                    "at": [0, 0],
                    "sprite": "voyage-art:ship_sheet",
                    "when": "not campaign.var.sailing",
                    "event": "board_ship"
                  }
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "hud_voyage",
                "name": "HUD Voyage",
                "start": { "area": "coast", "entry": "start" },
                "party": { "min": 1, "max": 2 },
                "starting_party": ["captain"],
                "hud": [
                  { "id": "wind_dir", "label": "Wind", "value": "campaign.var.wind", "slot": "top" },
                  { "id": "food_count", "label": "Food", "value": "campaign.var.food" },
                  { "id": "at_sea", "label": "Helm", "value": "'Under sail'", "when": "campaign.var.sailing" }
                ],
                "actions": [
                  { "id": "disembark", "label": "Disembark", "when": "campaign.var.sailing", "event": "disembark_park" },
                  { "id": "harbor", "label": "Tow to Harbor", "when": "not campaign.var.sailing", "event": "recall_harbor" }
                ]
              }
            ]
            """);

        ModuleSet set = LoadFixture(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        CampaignRunner runner = StartCampaign(set, seed: 5);

        // Initial HUD & actions while sailing at [0, 0]
        IReadOnlyList<HudEntry> initialHud = runner.EvaluateHud();
        Assert.Equal(3, initialHud.Count);
        Assert.Contains(initialHud, h => h.Id == "wind_dir" && h.Label == "Wind" && h.Value == "North" && h.Slot == "top");
        Assert.Contains(initialHud, h => h.Id == "food_count" && h.Label == "Food" && h.Value == "42" && h.Slot == "context");
        Assert.Contains(initialHud, h => h.Id == "at_sea" && h.Value == "Under sail");
        Assert.Equal(["disembark"], runner.AvailableCampaignActions().Select(a => a.Id));

        // Guarded unavailable action is refused cleanly via both `act <id>` and direct `<id>`
        Assert.Contains(runner.Execute("act harbor", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Contains(runner.Execute("harbor", DeterministicRandom.Shared), f => f is RefusedFact);

        // Sail to [2, 1] and disembark using direct `<id>` verb (parks frigate at [2, 1] while `sailing` is still true, then clears `sailing`)
        runner.Execute("east", DeterministicRandom.Shared);
        runner.Execute("east", DeterministicRandom.Shared);
        runner.Execute("south", DeterministicRandom.Shared);
        Assert.Equal((2, 1), (runner.State.X, runner.State.Y));
        IReadOnlyList<PlayFact> disembarkFacts = runner.Execute("disembark", DeterministicRandom.Shared);
        Assert.Contains(disembarkFacts.OfType<TextFact>(), t => t.Text.Contains("anchor the frigate"));

        ActiveActor parked = Assert.Single(runner.Actors.InArea());
        Assert.Equal("frigate", parked.Id);
        Assert.Equal((2, 1), (parked.X, parked.Y));
        Assert.DoesNotContain(runner.EvaluateHud(), h => h.Id == "at_sea");
        Assert.Equal(["harbor"], runner.AvailableCampaignActions().Select(a => a.Id));

        // SaveFile round-trip preserves parked actor position
        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restoredState = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "parked.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        CampaignRunner restored = new(rules, restoredState);
        ActiveActor restoredShip = Assert.Single(restored.Actors.InArea());
        Assert.Equal((2, 1), (restoredShip.X, restoredShip.Y));

        // Explicit `act harbor` invokes `move_actor` with explicit `area` + `at: [0, 0]`
        restored.Execute("act harbor", DeterministicRandom.Shared);
        ActiveActor backInHarbor = Assert.Single(restored.Actors.InArea());
        Assert.Equal((0, 0), (backInHarbor.X, backInHarbor.Y));

        // Verify SessionProjection exposes hud, campaignActions, item.useTarget, and member.figurePicture
        string rulesPak = EngineContentTests.Pack(rulesDir, scratch);
        string artPak = EngineContentTests.Pack(artDir, scratch);
        string campPak = EngineContentTests.Pack(campDir, scratch);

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
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "5" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            JsonObject projection = SessionProjection.Build(session, (_, asset) => $"/assets/{asset.QualifiedId}");
            JsonArray hud = Assert.IsType<JsonArray>(projection["hud"]);
            Assert.Equal(3, hud.Count);
            Assert.Equal("Wind", hud[0]!["label"]!.GetValue<string>());
            Assert.Equal("North", hud[0]!["value"]!.GetValue<string>());
            Assert.Equal("top", hud[0]!["slot"]!.GetValue<string>());

            JsonArray actions = Assert.IsType<JsonArray>(projection["campaignActions"]);
            JsonObject disembarkAction = Assert.Single(actions.OfType<JsonObject>());
            Assert.Equal("disembark", disembarkAction["id"]!.GetValue<string>());
            Assert.Equal("Disembark", disembarkAction["label"]!.GetValue<string>());

            JsonObject captainProj = projection["party"]!.AsArray().OfType<JsonObject>().Single();
            Assert.Null(captainProj["portraitPicture"]);
            JsonObject figurePicture = Assert.IsType<JsonObject>(captainProj["figurePicture"]);
            Assert.Equal("/assets/voyage-art:sailor_sheet", figurePicture["url"]!.GetValue<string>());

            JsonObject sextantItem = projection["packs"]!["cells"]!.AsArray().OfType<JsonObject>().Single(i => i["id"]!.GetValue<string>() == "voyage-rules:sextant");
            Assert.True(sextantItem["usable"]!.GetValue<bool>());
            Assert.Equal("none", sextantItem["useTarget"]!.GetValue<string>());
        });

        // Load-time validation rejects invalid HUD, actions, and move_actor
        string badCampDir = Path.Combine(scratch.Root, "bad-hud-camp");
        Directory.CreateDirectory(badCampDir);
        File.WriteAllText(Path.Combine(badCampDir, "module.json"), """
            {
              "format": 1,
              "id": "bad-hud-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Bad HUD Fixture",
              "requires": [{ "id": "voyage-rules", "version": "^0.1.0" }, { "id": "voyage-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(badCampDir, "campaign.json"), """
            [
              { "type": "event", "id": "noop", "kind": "text", "text": "Hi." },
              { "type": "event", "id": "bad_move", "kind": "move_actor", "actor": "missing", "area": "room", "at": [9, 9] },
              {
                "type": "area",
                "id": "room",
                "name": "Room",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "bad_camp",
                "name": "Bad Camp",
                "start": { "area": "room", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "hud": [
                  { "id": "dup", "label": " ", "value": "'x'" },
                  { "id": "dup", "label": "Valid", "value": "'y'" }
                ],
                "actions": [
                  { "id": "two words", "label": "Bad Id", "event": "noop" },
                  { "id": "dup_act", "label": "First", "event": "noop" },
                  { "id": "dup_act", "label": "Second", "event": "noop" }
                ]
              }
            ]
            """);

        ModuleSet badSet = ModuleLoader.Load(badCampDir, [scratch.Root]);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "campaign.hud" && d.JsonPath!.EndsWith(".hud[0].label"));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "campaign.hud" && d.JsonPath!.EndsWith(".hud[1].id"));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "campaign.actions" && d.JsonPath!.EndsWith(".actions[0].id"));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "campaign.actions" && d.JsonPath!.EndsWith(".actions[2].id"));

        // The actors domain checks move_actor once the rest of the set holds.
        string badMoveDir = Path.Combine(scratch.Root, "bad-move-camp");
        Directory.CreateDirectory(badMoveDir);
        File.WriteAllText(Path.Combine(badMoveDir, "module.json"), File.ReadAllText(Path.Combine(badCampDir, "module.json")).Replace("bad-hud-camp", "bad-move-camp", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(badMoveDir, "campaign.json"), """
            [
              { "type": "event", "id": "bad_move", "kind": "move_actor", "actor": "missing", "area": "room", "at": [9, 9] },
              {
                "type": "area",
                "id": "room",
                "name": "Room",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "bad_camp",
                "name": "Bad Camp",
                "start": { "area": "room", "entry": "start" },
                "party": { "min": 1, "max": 1 }
              }
            ]
            """);
        ModuleSet badMoveSet = ModuleLoader.Load(badMoveDir, [scratch.Root]);
        Assert.Contains(badMoveSet.Diagnostics, d => d.Rule == "event.move-actor" && d.JsonPath!.EndsWith(".actor"));
        Assert.Contains(badMoveSet.Diagnostics, d => d.Rule == "event.move-actor" && d.JsonPath!.EndsWith(".at"));
    }

    [Fact]
    public void SchemaCommand_DescribesHudActionsMoveActorAndItemUseParity()
    {
        using TempModules scratch = new();

        StringWriter campOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "campaign", "--json"], campOut, scratch.Root));
        Assert.Contains("\"hud\"", campOut.ToString());
        Assert.Contains("\"actions\"", campOut.ToString());

        StringWriter itemOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "item", "--json"], itemOut, scratch.Root));
        Assert.Contains("\"locate\"", itemOut.ToString());
        Assert.Contains("\"return_to_start\"", itemOut.ToString());

        StringWriter eventsOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "events", "--json"], eventsOut, scratch.Root));
        Assert.Contains("\"move_actor\"", eventsOut.ToString());
    }
}
