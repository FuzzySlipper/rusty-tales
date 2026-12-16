using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Focused regressions for:
/// - U4 keyword dialogue matching: full-topic prefix (`ask name please`, `ask job hunting`) and 4-char shortcut (`ask heal me` -> `health`) while keeping 3-char prefixes (`ask nam`) unresolved.
/// - U4 field-spell movement &amp; direction/arg operations: `move_party`, `teleport_party` (`destination: parent/up/down/start`, `entry: target`), `set_tile` (`direction: target`, `tile: target`, `default_tile`), and `spell.field.event`.
/// - Den #11787/#11788/#11789: widescreen HUD toggles (`show_controls`, `show_hotbar`, `show_portraits`, `map_scale`), `center_hud` panel dock, enriched `formation` slice, and compact media `grid` controls.
/// </summary>
public sealed class AskMovementAndHudExtensionsTests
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
    public void AskMatchesFullTopicPrefixesAndFourCharShortcutsWithoutMatchingThreeCharPrefix()
    {
        using TempModules scratch = new();
        scratch.Module("ask-rules", "ruleset");
        scratch.Write("ask-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "class", "id": "avatar", "name": "Avatar", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] }
            ]
            """);

        string artDir = scratch.Module("ask-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "pic.png"), SolidPng(32, 32, 80, 90, 100));
        scratch.Write("ask-art/assets.json", """
            [
              { "type": "asset", "id": "pic", "media": "image", "file": "pic.png" }
            ]
            """);

        string campDir = scratch.Module("ask-camp", "campaign", requires: """{ "id": "ask-rules", "version": "^0.1.0" }, { "id": "ask-art", "version": "^0.1.0" }""");
        scratch.Write("ask-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Avatar",
                  "creation": "ask-rules:std",
                  "levels": [{ "class": "ask-rules:avatar", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "event",
                "id": "talk_hawkwind",
                "kind": "ask",
                "speaker": "Hawkwind",
                "text": "Speak your question.",
                "default_text": "I know nothing of that.",
                "topics": [
                  { "keywords": ["name"], "text": "I am Hawkwind." },
                  { "keywords": ["job"], "text": "I see the future." },
                  { "keywords": ["health"], "text": "My spirit is hale." }
                ]
              },
              {
                "type": "area",
                "id": "castle",
                "name": "Castle",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "cells": [
                  { "at": [1, 0], "event": "talk_hawkwind" }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Ask Campaign",
                "start": { "area": "castle", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(loaded.IsValid, string.Join(Environment.NewLine, loaded.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = loaded.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("east", DeterministicRandom.Shared);

        // 1. Multi-word query beginning with full short topic ("name", "job").
        string nameReply = string.Join(" ", runner.Execute("ask name please", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("I am Hawkwind.", nameReply);

        string jobReply = string.Join(" ", runner.Execute("ask job hunting", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("I see the future.", jobReply);

        // 2. Classic 4-character prefix shortcut ("heal" -> "health") even with trailing words.
        string healReply = string.Join(" ", runner.Execute("ask heal me", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("My spirit is hale.", healReply);

        // 3. 3-character prefix ("nam") must stay unresolved (fallback).
        string namReply = string.Join(" ", runner.Execute("ask nam", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("I know nothing of that.", namReply);
    }

    [Fact]
    public void FieldSpellsSupportDirectionalMovePartyTeleportLinksSetTileAndInlineEvent()
    {
        using TempModules scratch = new();
        scratch.Module("u4-rules", "ruleset");
        scratch.Write("u4-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "int", "name": "Intelligence", "min": 1, "max": 30, "default": 16 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "track", "id": "mp", "name": "MP", "max": "50" },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["int"], "method": "roll", "attribute_roll": "16" },
              { "type": "class", "id": "mage", "name": "Mage", "actions": [], "levels": [{ "xp": 0, "hp": "30" }] },
              {
                "type": "spell",
                "id": "blink",
                "name": "Blink",
                "lists": { "mage": 1 },
                "range": "Self",
                "duration": "Instant",
                "area": "Party",
                "casting_time": "1 action",
                "description": "Teleports the party in a chosen direction.",
                "cost": { "mp": 2 },
                "field": {
                  "target": "direction",
                  "operations": [
                    { "op": "move_party", "direction": "target", "distance": "3", "require_passable": true, "step_back": true }
                  ]
                }
              },
              {
                "type": "spell",
                "id": "energy_field",
                "name": "Energy Field",
                "lists": { "mage": 1 },
                "range": "Adjacent",
                "duration": "1 turn",
                "area": "1 cell",
                "casting_time": "1 action",
                "description": "Conjures a field in a chosen direction.",
                "cost": { "mp": 2 },
                "field": {
                  "target": "direction",
                  "operations": [
                    { "op": "set_tile", "direction": "target", "tile": "target", "default_tile": "fire" }
                  ]
                }
              },
              {
                "type": "spell",
                "id": "gate",
                "name": "Gate Travel",
                "lists": { "mage": 1 },
                "range": "World",
                "duration": "Instant",
                "area": "Party",
                "casting_time": "1 action",
                "description": "Teleports the party to a named moongate.",
                "cost": { "mp": 2 },
                "field": {
                  "target": "argument",
                  "operations": [
                    { "op": "teleport_party", "entry": "target" }
                  ]
                }
              },
              {
                "type": "spell",
                "id": "xit",
                "name": "X-it",
                "lists": { "mage": 1 },
                "range": "Self",
                "duration": "Instant",
                "area": "Party",
                "casting_time": "1 action",
                "description": "Escapes to the parent area.",
                "cost": { "mp": 2 },
                "field": {
                  "target": "none",
                  "operations": [
                    { "op": "teleport_party", "destination": "parent" }
                  ]
                }
              },
              {
                "type": "spell",
                "id": "zdown",
                "name": "Z-down",
                "lists": { "mage": 1 },
                "range": "Self",
                "duration": "Instant",
                "area": "Party",
                "casting_time": "1 action",
                "description": "Descends one dungeon level.",
                "cost": { "mp": 2 },
                "field": {
                  "target": "none",
                  "operations": [
                    { "op": "teleport_party", "destination": "down" }
                  ]
                }
              },
              {
                "type": "spell",
                "id": "yup",
                "name": "Y-up",
                "lists": { "mage": 1 },
                "range": "Self",
                "duration": "Instant",
                "area": "Party",
                "casting_time": "1 action",
                "description": "Ascends one dungeon level.",
                "cost": { "mp": 2 },
                "field": {
                  "target": "none",
                  "operations": [
                    { "op": "teleport_party", "destination": "up" }
                  ]
                }
              },
              {
                "type": "event",
                "id": "peer_vision",
                "kind": "text",
                "text": "You peer across the realm."
              },
              {
                "type": "spell",
                "id": "peer",
                "name": "Peer",
                "lists": { "mage": 1 },
                "range": "Self",
                "duration": "Instant",
                "area": "Area",
                "casting_time": "1 action",
                "description": "Peers across the realm.",
                "cost": { "mp": 1 },
                "field": {
                  "target": "none",
                  "event": "peer_vision"
                }
              }
            ]
            """);

        string artDir = scratch.Module("u4-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "tiles.png"), SolidPng(128, 32, 80, 90, 100));
        scratch.Write("u4-art/assets.json", """
            [
              { "type": "asset", "id": "sheet", "media": "sheet", "file": "tiles.png", "frame_size": [32, 32], "faces": "right", "height": 1.0 }
            ]
            """);

        string campDir = scratch.Module("u4-camp", "campaign", requires: """{ "id": "u4-rules", "version": "^0.1.0" }, { "id": "u4-art", "version": "^0.1.0" }""");
        scratch.Write("u4-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "iolo",
                "character": {
                  "name": "Iolo",
                  "creation": "u4-rules:std",
                  "levels": [{ "class": "u4-rules:mage", "gain": 30 }],
                  "experience": 0,
                  "attributes": { "int": 16 },
                  "tracks": { "hp": { "current": 30, "max": 30 }, "mp": { "current": 50, "max": 50 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": [],
                  "spells": [
                    "u4-rules:blink",
                    "u4-rules:energy_field",
                    "u4-rules:gate",
                    "u4-rules:xit",
                    "u4-rules:zdown",
                    "u4-rules:yup",
                    "u4-rules:peer"
                  ]
                }
              },
              {
                "type": "tileset",
                "id": "ts",
                "name": "Dungeon Tiles",
                "sheet": "u4-art:sheet",
                "tiles": {
                  ".": { "name": "floor", "tile": 0, "passable": true },
                  "#": { "name": "wall", "tile": 1, "passable": false },
                  "F": { "name": "fire", "tile": 2, "passable": true },
                  "P": { "name": "poison", "tile": 3, "passable": true }
                }
              },
              {
                "type": "area",
                "id": "overworld",
                "name": "Britannia",
                "tilemap": {
                  "tileset": "ts",
                  "layers": [[
                    ".....",
                    ".....",
                    ".....",
                    ".....",
                    "....."
                  ]]
                },
                "entries": {
                  "start": { "at": [0, 0], "facing": "north" },
                  "moongate_2": { "at": [4, 4], "facing": "south" },
                  "exit_spot": { "at": [2, 2], "facing": "east" }
                }
              },
              {
                "type": "area",
                "id": "dungeon_1",
                "name": "Deceit L1",
                "parent": { "area": "overworld", "entry": "exit_spot" },
                "level_down": { "area": "dungeon_2", "entry": "arrival" },
                "tilemap": {
                  "tileset": "ts",
                  "layers": [[
                    "#####",
                    "#...#",
                    "#...#",
                    "#...#",
                    "#####"
                  ]]
                },
                "entries": {
                  "start": { "at": [1, 1], "facing": "north" },
                  "from_below": { "at": [2, 2], "facing": "south" }
                }
              },
              {
                "type": "area",
                "id": "dungeon_2",
                "name": "Deceit L2",
                "parent": { "area": "overworld", "entry": "exit_spot" },
                "level_up": { "area": "dungeon_1", "entry": "from_below" },
                "tilemap": {
                  "tileset": "ts",
                  "layers": [[
                    "#####",
                    "#...#",
                    "#...#",
                    "#...#",
                    "#####"
                  ]]
                },
                "entries": {
                  "arrival": { "at": [1, 2], "facing": "east" }
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "U4 Test",
                "start": { "area": "dungeon_1", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["iolo"]
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(loaded.IsValid, string.Join(Environment.NewLine, loaded.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = loaded.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 7));
        runner.Begin(DeterministicRandom.Shared);

        // 1. Blink east 3 from (1,1): (4,1) is wall '#', step_back lands on (3,1) facing east.
        runner.Execute("cast 1 blink east", DeterministicRandom.Shared);
        Assert.Equal((3, 1), (runner.State.X, runner.State.Y));
        Assert.Equal(Facing.East, runner.State.Facing);

        // 2. Energy Field south with explicit tile argument "poison" mutates (3,2) to 'P'.
        runner.Execute("cast 1 energy_field south poison", DeterministicRandom.Shared);
        Assert.True(runner.State.TryGetTileOverride(runner.State.Area, 3, 2, out char poisonGlyph));
        Assert.Equal('P', poisonGlyph);

        // 3. Energy Field west without second arg falls back to default_tile ("fire" -> 'F') at (2,1).
        runner.Execute("cast 1 energy_field west", DeterministicRandom.Shared);
        Assert.True(runner.State.TryGetTileOverride(runner.State.Area, 2, 1, out char fireGlyph));
        Assert.Equal('F', fireGlyph);

        // 4. field.event runs when casting Peer.
        string peerOut = string.Join(" ", runner.Execute("cast 1 peer", DeterministicRandom.Shared).OfType<TextFact>().Select(f => f.Text));
        Assert.Contains("You peer across the realm.", peerOut);

        // 5. Z-down moves to dungeon_2 arrival, Y-up returns to dungeon_1 from_below, X-it escapes to overworld exit_spot.
        runner.Execute("cast 1 zdown", DeterministicRandom.Shared);
        Assert.Equal("u4-camp:dungeon_2", runner.State.Area.QualifiedId);
        Assert.Equal((1, 2), (runner.State.X, runner.State.Y));

        runner.Execute("cast 1 yup", DeterministicRandom.Shared);
        Assert.Equal("u4-camp:dungeon_1", runner.State.Area.QualifiedId);
        Assert.Equal((2, 2), (runner.State.X, runner.State.Y));

        runner.Execute("cast 1 xit", DeterministicRandom.Shared);
        Assert.Equal("u4-camp:overworld", runner.State.Area.QualifiedId);
        Assert.Equal((2, 2), (runner.State.X, runner.State.Y));

        // 6. Gate Travel with target: "argument" teleports to named entry on the current area.
        runner.Execute("cast 1 gate moongate_2", DeterministicRandom.Shared);
        Assert.Equal((4, 4), (runner.State.X, runner.State.Y));
        Assert.Equal(Facing.South, runner.State.Facing);
    }

    [Fact]
    public void SkinHudTogglesCenterHudPanelAndEnrichedFormationSliceValidateAndProject()
    {
        using TempModules scratch = new();
        scratch.Module("rifles-rules", "ruleset");
        scratch.Write("rifles-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "track", "id": "stamina", "name": "Stamina", "max": "10" },
              { "type": "condition", "id": "bleeding", "name": "Bleeding" },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "class", "id": "rifleman", "name": "Rifleman", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              {
                "type": "formation",
                "id": "ring",
                "name": "Ring",
                "positions": [
                  { "at": [0, -1], "label": "front", "vital": true },
                  { "at": [-1, 0], "label": "left" },
                  { "at": [1, 0], "label": "right" }
                ]
              }
            ]
            """);

        string artDir = scratch.Module("rifles-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "ring.png"), SolidPng(64, 64, 40, 45, 55));
        scratch.Write("rifles-art/assets.json", """
            [
              { "type": "asset", "id": "ring_backdrop", "media": "image", "file": "ring.png" }
            ]
            """);

        string campDir = scratch.Module("rifles-camp", "campaign", requires: """{ "id": "rifles-rules", "version": "^0.1.0" }, { "id": "rifles-art", "version": "^0.1.0" }""");
        scratch.Write("rifles-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "voss",
                "character": {
                  "name": "Voss",
                  "creation": "rifles-rules:std",
                  "levels": [{ "class": "rifles-rules:rifleman", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 }, "stamina": { "current": 10, "max": 10 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "npc",
                "id": "maren",
                "character": {
                  "name": "Maren",
                  "creation": "rifles-rules:std",
                  "levels": [{ "class": "rifles-rules:rifleman", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 }, "stamina": { "current": 10, "max": 10 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "skin",
                "id": "darkspire",
                "name": "Darkspire",
                "layout": {
                  "preset": "widescreen_bar",
                  "show_controls": false,
                  "show_hotbar": false,
                  "show_portraits": false,
                  "map_scale": 1.75
                }
              },
              {
                "type": "panel",
                "id": "formation_hud",
                "title": "Company",
                "source": "formation",
                "placement": "hud",
                "dock": "center_hud",
                "body": [
                  {
                    "kind": "grid",
                    "cells": "positions",
                    "row": "at.1",
                    "col": "at.0",
                    "label": "{member}",
                    "picture": "portrait",
                    "meter": "hp_fraction",
                    "tone": "{portrait_state}",
                    "backdrop": "rifles-art:ring_backdrop",
                    "compact": true
                  }
                ]
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": [
                  "+--+",
                  "|  |",
                  "+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Rifles Campaign",
                "skin": "darkspire",
                "formation": "rifles-rules:ring",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 3 },
                "starting_party": ["voss", "maren"]
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(loaded.IsValid, string.Join(Environment.NewLine, loaded.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = loaded.Rules!;

        Definition skin = rules.OfType(DefinitionTypes.Skin).First();
        Assert.False(SkinLayout.ResolveShowControls(skin));
        Assert.False(SkinLayout.ResolveShowHotbar(skin));
        Assert.False(SkinLayout.ResolveShowPortraits(skin));
        Assert.Equal(1.75, skin.Json.GetProperty("layout").GetProperty("map_scale").GetDouble());

        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        List<Character> party = CampaignRunner.StartingParty(rules, campaign)!;
        party[0].Tracks["hp"].Current = 10m; // 50% -> hurt
        party[0].ActiveConditions.Apply(rules.Find(DefinitionTypes.Condition, "rifles-rules:bleeding", out _)!);

        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, party, seed: 3));
        runner.Begin(DeterministicRandom.Shared);
        CampaignContext ctx = new(runner, null, []);
        PartyFormation formation = PartyFormation.Of(ctx)!;
        JsonObject slice = formation.ProjectSlice(ctx);

        Assert.True(slice["exposed_any"]!.GetValue<bool>(), "empty right flank leaves an exposed approach");
        Assert.NotEmpty(slice["exposed_sides"]!.AsArray());

        JsonArray positions = slice["positions"]!.AsArray();
        Assert.Equal(3, positions.Count);

        JsonObject front = positions[0]!.AsObject();
        Assert.Equal("Voss", front["member"]!.GetValue<string>());
        Assert.Equal(1, front["member_index"]!.GetValue<int>());
        Assert.True(front["vital"]!.GetValue<bool>());
        Assert.True(front["alive"]!.GetValue<bool>());
        Assert.Equal(10.0, front["hp"]!.GetValue<double>());
        Assert.Equal(20.0, front["hp_max"]!.GetValue<double>());
        Assert.Equal(0.5, front["hp_fraction"]!.GetValue<double>());
        Assert.Equal(10.0, front["tracks"]!["stamina"]!["current"]!.GetValue<double>());
        Assert.Single(front["conditions"]!.AsArray());
        Assert.Equal("Bleeding", front["conditions"]![0]!["name"]!.GetValue<string>());
        Assert.False(front["moving"]!.GetValue<bool>());
        Assert.False(front["hit_recent"]!.GetValue<bool>());

        JsonObject emptySlot = positions[2]!.AsObject();
        Assert.Null(emptySlot["member"]);
        Assert.Null(emptySlot["member_index"]);
        Assert.False(emptySlot["alive"]!.GetValue<bool>());
    }
}
