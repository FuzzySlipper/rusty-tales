using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Focused regressions for Den #11775, #11776, #11777, and #11778:
/// - #11778: Allied faction disposition ("friendly", hostile: false) and requires-filtered per-member tactical actions.
/// - #11777: Tactical behavior leash / behavior.home_distance / return_home + safe-rest hostility guard.
/// - #11775 &amp; #11776: Triplanar terrain/surface_set metadata and double-sided foliage lighting / ambient_lift parsing.
/// </summary>
public sealed class TacticsAndRenderingTests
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
    public void TacticsProjection_RespectsAlliedFactionsAndFiltersRequiresPerMember()
    {
        using TempModules scratch = new();
        scratch.Module("tr-rules", "ruleset");
        scratch.Write("tr-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 30, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "track", "id": "sp", "name": "SP", "max": "15" },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "class", "id": "knight", "name": "Knight", "actions": [{ "action": "hit" }], "levels": [{ "xp": 0, "hp": "30" }] },
              { "type": "class", "id": "mage", "name": "Mage", "actions": [{ "action": "hit" }], "levels": [{ "xp": 0, "hp": "20" }] },
              {
                "type": "action",
                "id": "hit",
                "name": "Hit",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [{ "op": "damage", "track": "hp", "amount": "5" }]
              },
              {
                "type": "combat",
                "id": "std_combat",
                "name": "Standard Combat",
                "track": "hp",
                "round_seconds": 6,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "initiative": "self.str",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "defeated": "self.hp <= 0"
              },
              { "type": "monster", "id": "bug", "name": "Bug", "xp": 10, "stats": { "str": 10 }, "tracks": { "hp": 10 }, "actions": [{ "action": "hit" }] }
            ]
            """);

        scratch.Module("tr-art", "assets");
        scratch.Write("tr-art/assets.json", "[]");

        string campDir = scratch.Module("tr-camp", "campaign");
        scratch.Write("tr-camp/module.json", """
            {
              "format": 1,
              "id": "tr-camp",
              "title": "Tactics Projection Fixture",
              "kind": "campaign",
              "version": "0.1.0",
              "provenance": "Original test fixture.",
              "requires": [
                { "id": "tr-rules", "version": "^0.1.0" },
                { "id": "tr-art", "version": "^0.1.0" }
              ]
            }
            """);
        scratch.Write("tr-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "roderick",
                "character": {
                  "name": "Roderick",
                  "creation": "tr-rules:std",
                  "levels": [{ "class": "tr-rules:knight", "gain": 30 }],
                  "experience": 0,
                  "attributes": { "str": 14 },
                  "tracks": { "hp": { "current": 30, "max": 30 }, "sp": { "current": 0, "max": 0 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "npc",
                "id": "zoltan",
                "character": {
                  "name": "Zoltan",
                  "creation": "tr-rules:std",
                  "levels": [{ "class": "tr-rules:mage", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 20, "max": 20 }, "sp": { "current": 15, "max": 15 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "timed_action",
                "id": "sword_swing",
                "name": "Sword Swing",
                "windup_ms": "100",
                "effect_ms": "50",
                "recovery_ms": "150",
                "target": { "shape": "lane", "range": 1 },
                "hit": [{ "op": "damage", "track": "tr-rules:hp", "amount": "4" }]
              },
              {
                "type": "timed_action",
                "id": "fire_bolt",
                "name": "Fire Bolt",
                "requires": "self.sp >= 1",
                "unready": "no spell points",
                "windup_ms": "100",
                "effect_ms": "50",
                "recovery_ms": "200",
                "target": { "shape": "lane", "range": 4 },
                "hit": [{ "op": "damage", "track": "tr-rules:hp", "amount": "6" }]
              },
              { "type": "body", "id": "party_body", "name": "Party", "faction": "party", "step_ms": 200, "actions": ["sword_swing", "fire_bolt"] },
              { "type": "body", "id": "guard_body", "name": "Town Guard", "faction": "townsfolk", "step_ms": 200 },
              { "type": "body", "id": "bug_body", "name": "Dragonfly", "faction": "monsters", "step_ms": 200 },
              {
                "type": "area",
                "id": "square",
                "name": "Town Square",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+--+--+",
                  "|              |",
                  "+  +  +  +  +  +",
                  "|              |",
                  "+--+--+--+--+--+"
                ],
                "entries": { "start": { "at": [1, 0], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "square_tactics",
                "area": "square",
                "factions": {
                  "party": { "allies": ["townsfolk"], "hostile_to": ["monsters"] },
                  "townsfolk": { "allies": ["party"], "hostile_to": ["monsters"] },
                  "monsters": { "hostile_to": ["party", "townsfolk"] }
                },
                "bodies": [
                  { "id": "party", "body": "party_body", "party": true },
                  { "id": "town_guard", "body": "guard_body", "at": [2, 0] },
                  { "id": "bug_1", "body": "bug_body", "at": [3, 0], "members": [{ "id": "m1", "monster": "tr-rules:bug" }] }
                ]
              },
              {
                "type": "campaign",
                "id": "tr_fixture",
                "name": "Tactics Fixture",
                "start": { "area": "square", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["roderick", "zoltan"]
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(loaded.IsValid, string.Join(Environment.NewLine, loaded.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = loaded.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        // #11778 part 1: Allied faction 'townsfolk' resolves to "friendly" (not "hostile"), and 'monsters' resolves to "hostile".
        TacticsArea setup = TacticsArea.Find(rules, runner.State.Area.QualifiedId)!;
        TacticsState tacticsState = TacticsDomain.Find(runner.State.Domains)!;
        Assert.Equal("friendly", setup.DispositionRelativeToParty("townsfolk", false, tacticsState));
        Assert.Equal("hostile", setup.DispositionRelativeToParty("townsfolk", true, tacticsState));
        Assert.Equal("hostile", setup.DispositionRelativeToParty("monsters", false, tacticsState));

        // Check projected tactics slice: town_guard is friendly/non-hostile; Roderick's actor.actions excludes fire_bolt while Zoltan's includes it!
        CampaignContext sliceCtx = new(runner, null, []);
        JsonObject? slice = rules.Domains.Slices.Single(s => s.Key == "tactics").Project(sliceCtx) as JsonObject;
        Assert.NotNull(slice);
        JsonArray bodies = slice!["bodies"]!.AsArray();
        JsonObject guardBody = bodies.Select(n => n!.AsObject()).Single(b => b["id"]!.GetValue<string>() == "town_guard");
        Assert.Equal("friendly", guardBody["disposition"]!.GetValue<string>());
        Assert.False(guardBody["hostile"]!.GetValue<bool>());

        JsonObject partyBody = bodies.Select(n => n!.AsObject()).Single(b => b["party"]!.GetValue<bool>());
        JsonArray partyActors = partyBody["actors"]!.AsArray();
        JsonObject roderick = partyActors.Select(n => n!.AsObject()).Single(a => a["name"]!.GetValue<string>() == "Roderick");
        JsonObject zoltan = partyActors.Select(n => n!.AsObject()).Single(a => a["name"]!.GetValue<string>() == "Zoltan");
        string[] rodActions = roderick["actions"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        string[] zolActions = zoltan["actions"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Contains("sword_swing", rodActions);
        Assert.DoesNotContain("fire_bolt", rodActions);
        Assert.Contains("fire_bolt", zolActions);

        JsonArray actions = slice["actions"]!.AsArray();
        JsonObject fireBolt = actions.Select(n => n!.AsObject()).Single(a => a["id"]!.GetValue<string>() == "fire_bolt");
        string[] eligible = fireBolt["eligible_actors"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Equal(["Zoltan"], eligible);
    }

    [Fact]
    public void TacticalBehaviorLeash_ReturnsHomeAndSafeRestRefusesWhileHostilesNearby()
    {
        using TempModules scratch = new();
        scratch.Module("lr-rules", "ruleset");
        scratch.Write("lr-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 30, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "class", "id": "hero", "name": "Hero", "actions": [{ "action": "hit" }], "levels": [{ "xp": 0, "hp": "30" }] },
              {
                "type": "action",
                "id": "hit",
                "name": "Hit",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [{ "op": "damage", "track": "hp", "amount": "5" }]
              },
              {
                "type": "combat",
                "id": "std_combat",
                "name": "Standard Combat",
                "track": "hp",
                "round_seconds": 6,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "initiative": "self.str",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "defeated": "self.hp <= 0"
              },
              { "type": "monster", "id": "hound", "name": "Hound", "xp": 10, "stats": { "str": 10 }, "tracks": { "hp": 10 }, "actions": [{ "action": "hit" }] }
            ]
            """);

        scratch.Module("lr-art", "assets");
        scratch.Write("lr-art/assets.json", "[]");

        string campDir = scratch.Module("lr-camp", "campaign");
        scratch.Write("lr-camp/module.json", """
            {
              "format": 1,
              "id": "lr-camp",
              "title": "Leash and Safe Rest Fixture",
              "kind": "campaign",
              "version": "0.1.0",
              "provenance": "Original test fixture.",
              "requires": [
                { "id": "lr-rules", "version": "^0.1.0" },
                { "id": "lr-art", "version": "^0.1.0" }
              ]
            }
            """);
        scratch.Write("lr-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "scout",
                "character": {
                  "name": "Scout",
                  "creation": "lr-rules:std",
                  "levels": [{ "class": "lr-rules:hero", "gain": 30 }],
                  "experience": 0,
                  "attributes": { "str": 14 },
                  "tracks": { "hp": { "current": 10, "max": 30 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "tactical_behavior",
                "id": "leashed_hound",
                "name": "Leashed Hound",
                "think_ms": 100,
                "sight": 6,
                "leash": 2,
                "view": "around",
                "start": "watch",
                "states": {
                  "watch": {
                    "do": "alert",
                    "to": [{ "state": "chase", "when": "behavior.foes_seen > 0" }]
                  },
                  "chase": {
                    "do": "chase",
                    "to": [{ "state": "go_home", "when": "behavior.home_distance > 2" }]
                  },
                  "go_home": {
                    "do": "return_home",
                    "to": [{ "state": "watch", "when": "behavior.home_distance == 0" }]
                  }
                }
              },
              {
                "type": "event",
                "id": "safe_camp",
                "kind": "rest",
                "text": "You make camp and recover.",
                "tracks": ["lr-rules:hp"],
                "require_safe": true,
                "safe_radius": 3
              },
              { "type": "body", "id": "party_body", "name": "Party", "faction": "party", "step_ms": 200 },
              { "type": "body", "id": "hound_body", "name": "Hound", "faction": "monsters", "step_ms": 100 },
              {
                "type": "area",
                "id": "lane",
                "name": "Long Lane",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+--+--+--+--+--+",
                  "|                       |",
                  "+--+--+--+--+--+--+--+--+"
                ],
                "entries": { "start": { "at": [1, 0], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "lane_tactics",
                "area": "lane",
                "bodies": [
                  { "id": "party", "body": "party_body", "party": true },
                  { "id": "hound", "body": "hound_body", "at": [5, 0], "behavior": "leashed_hound", "members": [{ "id": "m1", "monster": "lr-rules:hound" }] }
                ]
              },
              {
                "type": "campaign",
                "id": "lr_fixture",
                "name": "Leash Fixture",
                "start": { "area": "lane", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["scout"]
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(loaded.IsValid, string.Join(Environment.NewLine, loaded.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = loaded.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 2));
        runner.Begin(DeterministicRandom.Shared);

        // Hound starts at [5, 0], party at [1, 0] (distance 4 > safe_radius 3, not yet chasing) -> rest succeeds if hound isn't pursuing yet!
        TacticsState tactics = TacticsDomain.Find(runner.State.Domains)!;
        TacticalBody hound = tactics.Areas[runner.State.Area.QualifiedId]["hound"];

        // Step clock so hound spots party at distance 4 (<= sight 6), enters chase, and pursues toward party!
        runner.Execute("wait 300ms", DeterministicRandom.Shared);
        Assert.Equal("chase", hound.Mind?.State);

        // While hound is actively pursuing the party, safe_camp refuses rest cleanly!
        Definition restEvt = rules.Find(DefinitionTypes.Event, "lr-camp:safe_camp", out _)!;
        List<PlayFact> refusedRest = runner.RunEvent(restEvt, DeterministicRandom.Shared);
        Assert.Contains(refusedRest.OfType<RefusedFact>(), r => r.Reason.Contains("cannot rest", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(10m, runner.State.Party[0].Tracks["hp"].Current);

        // Push hound past its leash (spawn [5, 0], place at [2, 0] = distance 3 > leash 2) and move party out of sight:
        // hound breaks off, clears Provoked, enters go_home, and walks all the way back to [5, 0] and settles into watch!
        hound.X = 2;
        hound.Provoked = true;
        hound.Motion = null;
        runner.Execute("wait 200ms", DeterministicRandom.Shared);
        Assert.Equal("go_home", hound.Mind?.State);
        Assert.False(hound.Provoked);

        // Wait enough ticks for hound to walk back to [5, 0] and settle back into watch (move party away after breaking leash so it doesn't re-aggro at home).
        runner.State.X = 7;
        tactics.Areas[runner.State.Area.QualifiedId]["party"].X = 7;
        // Wait: sight is 6, so place party back at [0, 0] and keep sight=4? Even simpler: tick 400ms (200ms * 2) while hound walks 2 -> 3 -> 4 -> 5!
        tactics.Areas[runner.State.Area.QualifiedId]["party"].X = 0;
        runner.State.X = 0;
        for (int i = 0; i < 6; i++)
        {
            runner.Execute("wait 200ms", DeterministicRandom.Shared);
            if (hound.X == 5 && hound.Mind?.State == "watch")
            {
                break;
            }
        }

        Assert.Equal(5, hound.X);
        Assert.Equal("watch", hound.Mind?.State);

        // Party at [0, 0] (distance 5 > safe_radius 3) and hound watching at [5, 0] -> safe_camp succeeds and restores HP!
        List<PlayFact> okRest = runner.RunEvent(restEvt, DeterministicRandom.Shared);
        Assert.DoesNotContain(okRest, f => f is RefusedFact);
        Assert.Equal(30m, runner.State.Party[0].Tracks["hp"].Current);
    }

    [Fact]
    public void TerrainTriplanarAndPrefabFoliageMaterialSpecs_ValidateAndParse()
    {
        using TempModules scratch = new();
        scratch.Module("mat-rules", "ruleset");
        scratch.Write("mat-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 30, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "class", "id": "hero", "name": "Hero", "actions": [{ "action": "hit" }], "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "action", "id": "hit", "name": "Hit", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "track": "hp", "amount": "4" }] },
              {
                "type": "combat",
                "id": "std_combat",
                "name": "Standard Combat",
                "track": "hp",
                "round_seconds": 6,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "initiative": "self.str",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "defeated": "self.hp <= 0"
              }
            ]
            """);

        string artDir = scratch.Module("mat-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "grass.png"), SolidPng(16, 16, 70, 140, 60));
        File.WriteAllBytes(Path.Combine(artDir, "cliff.png"), SolidPng(16, 16, 120, 115, 110));
        File.WriteAllBytes(Path.Combine(artDir, "cliff_n.png"), SolidPng(16, 16, 128, 128, 255));
        File.WriteAllBytes(Path.Combine(artDir, "heights.png"), SolidPng(16, 16, 64, 0, 0));
        File.WriteAllBytes(Path.Combine(artDir, "ground_map.png"), SolidPng(16, 16, 0, 255, 0));
        File.WriteAllBytes(Path.Combine(artDir, "oak_leaves.png"), SolidPng(16, 16, 60, 110, 45));
        scratch.Write("mat-art/assets.json", """
            [
              { "type": "asset", "id": "grass_tex", "media": "image", "file": "grass.png" },
              { "type": "asset", "id": "cliff_tex", "media": "image", "file": "cliff.png" },
              { "type": "asset", "id": "cliff_norm", "media": "image", "file": "cliff_n.png" },
              { "type": "asset", "id": "heights_img", "media": "image", "file": "heights.png" },
              { "type": "asset", "id": "ground_img", "media": "image", "file": "ground_map.png" },
              { "type": "asset", "id": "oak_leaves_tex", "media": "image", "file": "oak_leaves.png" },
              {
                "type": "surface_set",
                "id": "alpine_surfaces",
                "surfaces": {
                  "grass": { "texture": "grass_tex", "size": [3, 3] },
                  "cliff": { "texture": "cliff_tex", "normal": "cliff_norm", "bump_strength": 1.4, "projection": "triplanar", "triplanar_sharpness": 5.0, "size": [3, 3] }
                }
              },
              {
                "type": "prefab",
                "id": "oak_tree",
                "name": "Oak Tree",
                "light": { "color": "#88cc66", "intensity": 0.2, "range": 2.0 },
                "materials": {
                  "foliage": {
                    "texture": "oak_leaves_tex",
                    "alpha_mode": "mask",
                    "alpha_cutoff": 0.5,
                    "foliage_lighting": true,
                    "ambient_lift": 0.3,
                    "double_sided": true,
                    "wind_flutter": 0.04
                  }
                }
              }
            ]
            """);

        string campDir = scratch.Module("mat-camp", "campaign");
        scratch.Write("mat-camp/module.json", """
            {
              "format": 1,
              "id": "mat-camp",
              "title": "Terrain & Foliage Fixture",
              "kind": "campaign",
              "version": "0.1.0",
              "provenance": "Original test fixture.",
              "requires": [
                { "id": "mat-rules", "version": "^0.1.0" },
                { "id": "mat-art", "version": "^0.1.0" }
              ]
            }
            """);
        scratch.Write("mat-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "hiker",
                "character": {
                  "name": "Hiker",
                  "creation": "mat-rules:std",
                  "levels": [{ "class": "mat-rules:hero", "gain": 20 }],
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
                "type": "area",
                "id": "ridge",
                "name": "Alpine Ridge",
                "renderer": "terrain",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "terrain": {
                  "surfaces": "mat-art:alpine_surfaces",
                  "cell_size": 4,
                  "heights": { "image": "mat-art:heights_img", "low": 0, "high": 20 },
                  "ground_map": "mat-art:ground_img",
                  "triplanar_slope": 0.75,
                  "grounds": [
                    { "id": "grass", "surface": "grass", "key": "#00ff00" },
                    { "id": "cliff", "surface": "cliff", "key": "#808080", "projection": "triplanar", "triplanar_sharpness": 6.0, "bump_strength": 1.5 }
                  ]
                },
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "mat_fixture",
                "name": "Material Fixture",
                "start": { "area": "ridge", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hiker"]
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(loaded.IsValid, string.Join(Environment.NewLine, loaded.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = loaded.Rules!;
        Definition ridge = rules.Find(DefinitionTypes.Area, "mat-camp:ridge", out _)!;
        AreaTerrain terrain = AreaTerrain.Read(rules, ridge, 2, 1);
        Assert.True(terrain.TriplanarSharpness >= 6.0);
        Assert.Equal("planar", terrain.Grounds[0].Projection);
        Assert.Equal("triplanar", terrain.Grounds[1].Projection);
        Assert.Equal(6.0, terrain.Grounds[1].TriplanarSharpness);
        Assert.Equal(1.5, terrain.Grounds[1].BumpStrength);
    }
}
