using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using RustyTales.Cli;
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
/// End-to-end verification of:
/// - tales.d.ts ergonomics: Number.isFinite/isNaN without shadowing + typed slice(...) overloads.
/// - #11715: Persistent roaming NPC parties cycling across areas on the clock/turn tick, single-area occupancy,
///   save/load, talk/contact, move_roaming_party/set_roaming_state, and combat defeat + loot.
/// - #11716: Reusable topic-table registry, per-speaker asked/once memory and attitude persisting across areas &amp; saves,
///   speaker_id/speaker_faction/speaker_roaming_party/speaker_attitude/topic_asked/topic_known expressions,
///   `topics` command, and attitude-driven shop price multiplier hook.
/// </summary>
public sealed class RoamingPartiesDialogueAndDtsTests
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
    public void RoamingParties_DialogueTopicRegistry_PerSpeakerMemory_AndTypedDts_WorkEndToEnd()
    {
        using TempModules scratch = new();
        scratch.Module("w7-rules", "ruleset");
        scratch.Write("w7-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 30, "default": 18 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "econ", "sell_fraction": 0.5 },
              { "type": "item", "id": "ration", "name": "Field Ration", "kind": "consumable", "cost": 100, "currency": "gold", "weight": 1 },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "18" },
              { "type": "class", "id": "fighter", "name": "Fighter", "actions": [{ "action": "slash" }], "levels": [{ "xp": 0, "hp": "60" }] },
              {
                "type": "action",
                "id": "slash",
                "name": "Slash",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [{ "op": "damage", "track": "hp", "amount": "50" }]
              },
              {
                "type": "monster",
                "id": "umpani_scout",
                "name": "Umpani Scout",
                "tracks": { "hp": "10" },
                "stats": { "str": 6 },
                "actions": [{ "action": "slash" }],
                "xp": 25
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
              }
            ]
            """);

        string artDir = scratch.Module("w7-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "scout.png"), SolidPng(32, 32, 120, 160, 200));
        scratch.Write("w7-art/assets.json", """
            [
              { "type": "asset", "id": "scout_fig", "media": "sheet", "file": "scout.png", "frame_size": [32, 32], "faces": "right", "height": 0.9 }
            ]
            """);

        string campDir = scratch.Module("w7-camp", "campaign");
        scratch.Write("w7-camp/module.json", """
            {
              "format": 1,
              "id": "w7-camp",
              "title": "Wizardry 7 Roaming & Dialogue Fixture",
              "kind": "campaign",
              "version": "0.1.0",
              "provenance": "Original test fixture.",
              "requires": [
                { "id": "w7-rules", "version": "^0.1.0" },
                { "id": "w7-art", "version": "^0.1.0" }
              ],
              "scripts": {
                "files": ["scripts/w7_bridge.ts"],
                "state": {
                  "probe_ok": false,
                  "last_patrol_area": "",
                  "last_attitude": 0
                }
              }
            }
            """);

        // Exercise BOTH Number.isFinite/Number.isNaN AND zero-cast typed slice(...) overloads in strict tsc!
        scratch.Write("w7-camp/scripts/w7_bridge.ts", """
            hook("shop.price_multiplier", () => {
              const dlg = slice("dialogue");
              const att = dlg.speakers["umpani_patrol"]?.attitude ?? 0;
              return att >= 2 ? 0.75 : 1.0;
            });

            command("probe-slices", () => {
              const party = slice("party");
              const balances = slice("balances");
              const pack = slice("pack");
              const roaming = slice("roaming_parties");
              const dlg = slice("dialogue");

              const parsed = Number("42");
              const finiteOk = Number.isFinite(parsed) && !Number.isNaN(parsed);
              const leadClass = party[0]?.class_id ?? "";
              const goldTotal = balances.totals["gold"] ?? 0;
              const patrol = roaming.find((p) => p.id === "umpani_patrol");

              set("probe_ok", finiteOk && leadClass === "w7-rules:fighter" && pack.shared && goldTotal >= 0);
              set("last_patrol_area", patrol?.area ?? "");
              set("last_attitude", dlg.speakers["umpani_patrol"]?.attitude ?? 0);
              say(`probe finite=${finiteOk} patrol=${patrol?.area}@${patrol?.x},${patrol?.y} att=${dlg.speakers["umpani_patrol"]?.attitude ?? 0}`);
            });

            command("provoke-patrol", () => {
              op({ op: "apply", do: { op: "set_roaming_state", party: "umpani_patrol", hostile: true } });
            });
            """);

        scratch.Write("w7-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Bardia",
                  "creation": "w7-rules:std",
                  "levels": [{ "class": "w7-rules:fighter", "gain": 60 }],
                  "experience": 0,
                  "attributes": { "str": 18 },
                  "tracks": { "hp": { "current": 60, "max": 60 } },
                  "balances": { "gold": 100 },
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "topic-table",
                "id": "umpani_lore",
                "name": "Umpani Lore",
                "topics": [
                  {
                    "keywords": ["rumor", "news"],
                    "once": true,
                    "attitude_delta": 2,
                    "text": "Rodan: The Dark Savant hunts the [astral dominae].",
                    "unlocks": ["astral dominae"]
                  },
                  {
                    "keywords": ["secret"],
                    "requires": "speaker_attitude() >= 2 and speaker_faction() == 'umpani' and speaker_roaming_party() == 'umpani_patrol'",
                    "text": "Rodan: Since we trust you, our base lies north of New City."
                  },
                  {
                    "keywords": ["astral dominae", "dominae"],
                    "requires": "topic_known('astral dominae')",
                    "text": "Rodan: Guard that relic with your life."
                  }
                ]
              },
              {
                "type": "scene",
                "id": "patrol_talk",
                "speaker": "Rodan",
                "start": "greet",
                "nodes": {
                  "greet": {
                    "say": "Halt, traveler.",
                    "ask": {
                      "topic_tables": ["umpani_lore"],
                      "suggested": ["rumor", "secret"],
                      "keywords": {
                        "name": {
                          "say": "I lead the Umpani Patrol."
                        }
                      },
                      "bye": { "say": "March on." }
                    }
                  }
                }
              },
              {
                "type": "event",
                "id": "patrol_contact",
                "kind": "branch",
                "branches": [
                  { "when": "speaker_attitude() < 0", "next": "patrol_fight" }
                ],
                "otherwise": "patrol_talk"
              },
              {
                "type": "encounter",
                "id": "patrol_enc",
                "name": "Umpani Patrol",
                "monsters": [{ "monster": "w7-rules:umpani_scout", "count": 1 }]
              },
              {
                "type": "event",
                "id": "patrol_fight",
                "kind": "combat",
                "encounter": "patrol_enc"
              },
              {
                "type": "event",
                "id": "quartermaster",
                "kind": "shop",
                "text": "Quartermaster supplies.",
                "items": [{ "item": "w7-rules:ration" }]
              },
              {
                "type": "area",
                "id": "road",
                "name": "Starter Road",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "area",
                "id": "forest",
                "name": "New City Forest",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "W7 Test",
                "start": { "area": "road", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"],
                "roaming_parties": [
                  {
                    "id": "umpani_patrol",
                    "name": "Umpani Patrol",
                    "sprite": "w7-art:scout_fig",
                    "faction": "umpani",
                    "attitude": 0,
                    "hostile": false,
                    "members": ["w7-rules:umpani_scout"],
                    "items": ["w7-rules:ration"],
                    "currency": "w7-rules:gold",
                    "currency_amount": 50,
                    "event": "patrol_talk",
                    "route": [
                      { "area": "road", "at": [1, 0], "wait": 2 },
                      { "area": "forest", "at": [1, 0], "wait": 2 }
                    ]
                  },
                  {
                    "id": "hostile_raiders",
                    "name": "Rattkin Raiders",
                    "sprite": "w7-art:scout_fig",
                    "faction": "rattkin",
                    "hostile": true,
                    "members": ["w7-rules:umpani_scout"],
                    "items": ["w7-rules:ration"],
                    "currency": "w7-rules:gold",
                    "currency_amount": 50,
                    "route": [
                      { "area": "forest", "at": [2, 0], "wait": 5 }
                    ]
                  }
                ]
              }
            ]
            """);

        // 1. Validate + compile TS (proves Number.isFinite + typed slice(...) overloads pass strict tsc!).
        using StringWriter validateOut = new();
        int exit = TalesCli.Run(["module", "validate", campDir], validateOut, scratch.Root);
        Assert.True(exit == TalesCli.Ok, $"tales module validate failed:\n{validateOut}");

        string dts = File.ReadAllText(Path.Combine(campDir, "scripts", "out", "tales.d.ts"));
        Assert.Contains("declare function slice(key: \"party\"):", dts, StringComparison.Ordinal);
        Assert.Contains("declare function slice(key: \"balances\"):", dts, StringComparison.Ordinal);
        Assert.Contains("declare function slice(key: \"roaming_parties\"):", dts, StringComparison.Ordinal);
        Assert.Contains("declare function slice(key: \"dialogue\"):", dts, StringComparison.Ordinal);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 7));
        runner.Begin(DeterministicRandom.Shared);

        Definition road = rules.Find(DefinitionTypes.Area, "w7-camp:road", out _)!;
        Definition forest = rules.Find(DefinitionTypes.Area, "w7-camp:forest", out _)!;

        // 2. Roaming party starts in `road` ONLY (never duplicated in `forest`).
        Assert.Contains(runner.Actors.InArea(road), a => a.Id == "umpani_patrol" && a.X == 1 && a.Y == 0);
        Assert.DoesNotContain(runner.Actors.InArea(forest), a => a.Id == "umpani_patrol");

        // 3. Talk to Umpani Patrol in `road` -> opens scene with topic-table + speaker context!
        runner.Execute("talk umpani", DeterministicRandom.Shared);
        Assert.NotNull(runner.State.PendingAsk);

        // Before asking `rumor` (attitude = 0), `topics` lists `rumor` and hides `secret` (requires attitude >= 2)!
        List<PlayFact> topicsBefore = runner.Execute("topics", DeterministicRandom.Shared);
        string topicsBeforeText = string.Join(" | ", topicsBefore.Select(f => f.Describe()));
        Assert.Contains("rumor", topicsBeforeText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", topicsBeforeText, StringComparison.OrdinalIgnoreCase);

        // Asking `rumor`: runs once, grants +2 attitude, unlocks `astral dominae`!
        List<PlayFact> rumorFacts = runner.Execute("ask rumor", DeterministicRandom.Shared);
        Assert.Contains(rumorFacts.OfType<TextFact>(), t => t.Text.Contains("Dark Savant"));
        Assert.Equal(2, runner.Asking.SpeakerAttitude("umpani_patrol"));
        Assert.True(runner.Asking.HasAskedTopic("rumor", "umpani_patrol"));
        Assert.True(runner.Asking.IsTopicKnown("astral dominae"));

        // Now `rumor` is spent (once: true) so it disappears from `topics`, while `secret` and `astral dominae` appear!
        List<PlayFact> topicsAfter = runner.Execute("topics", DeterministicRandom.Shared);
        string topicsAfterText = string.Join(" | ", topicsAfter.Select(f => f.Describe()));
        Assert.DoesNotContain("rumor", topicsAfterText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secret", topicsAfterText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("astral dominae", topicsAfterText, StringComparison.OrdinalIgnoreCase);

        // Leave conversation.
        runner.Execute("bye", DeterministicRandom.Shared);
        Assert.Null(runner.State.PendingAsk);

        // 4. Shop price multiplier reads persisted speaker attitude (>= 2 -> 0.75x = 75 gold instead of 100)!
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "w7-camp:quartermaster", out _)!, DeterministicRandom.Shared);
        runner.Execute("buy 1", DeterministicRandom.Shared);
        Assert.Equal(25m, runner.State.Party[0].Balances["gold"]); // 100 - 75 = 25!
        runner.Execute("leave", DeterministicRandom.Shared);

        // 5. Advance 2 ticks -> Umpani Patrol moves from `road` to `forest` [1,0] while player stays in `road`!
        runner.Execute("tick 2", DeterministicRandom.Shared);
        Assert.DoesNotContain(runner.Actors.InArea(road), a => a.Id == "umpani_patrol");
        Assert.Contains(runner.Actors.InArea(forest), a => a.Id == "umpani_patrol" && a.X == 1 && a.Y == 0);

        // 6. Save/load preserves roaming party position + per-speaker memory/attitude + known topics!
        string saved = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restoredState = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "w7.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        CampaignRunner restored = new(rules, restoredState);

        // Verify probe-slices TS command works with typed slices + Number.isFinite after restore!
        List<PlayFact> probeFacts = restored.Execute("probe-slices", DeterministicRandom.Shared);
        Assert.Contains(probeFacts, f => f.Describe().Contains("finite=true patrol=w7-camp:forest@1,0 att=2", StringComparison.Ordinal));
        JsonObject scriptsSlice = rules.Domains.Slices.Single(s => s.Key == "scripts").Project(new CampaignContext(restored, null, []))!.AsObject();
        Assert.True(scriptsSlice["w7-camp"]!["probe_ok"]!.GetValue<bool>());

        // Move player to `forest` [0,0], talk to Umpani Patrol again in Area B -> remembers attitude (+2), spent `rumor`, and unlocks `secret`!
        restored.State.Area = forest;
        (restored.State.X, restored.State.Y, restored.State.Facing) = (0, 0, Facing.East);
        restored.Execute("talk umpani", DeterministicRandom.Shared);
        List<PlayFact> rumorAgain = restored.Execute("ask rumor", DeterministicRandom.Shared);
        Assert.Contains(rumorAgain.OfType<TextFact>(), t => t.Text.Contains("know nothing")); // spent once!
        List<PlayFact> secretReply = restored.Execute("ask secret", DeterministicRandom.Shared);
        Assert.Contains(secretReply.OfType<TextFact>(), t => t.Text.Contains("north of New City"));
        restored.Execute("bye", DeterministicRandom.Shared);

        // 7. Hostile roaming party combat handoff: move Umpani Patrol out of the way, move onto [1,0] adjacent to hostile_raiders at [2,0] -> starts combat, wins, marks defeated, awards 50 gold + ration!
        restored.Actors.MoveRoamingParty("umpani_patrol", road, 1, 0, 0, []);
        decimal goldBeforeFight = restored.State.Party[0].Balances["gold"];
        int rationsBeforeFight = restored.State.CarriedCopies.Count(c => c.Item.Id == "ration");
        restored.Execute("east", DeterministicRandom.Shared); // steps onto [1,0], adjacent to hostile_raiders [2,0] -> contact combat!
        // Resolve combat if pending (auto-fighter or one attack)
        int guard = 0;
        while (restored.State.PendingCombat is not null && guard++ < 10)
        {
            restored.Execute("attack 1", DeterministicRandom.Shared);
        }

        Assert.Null(restored.State.PendingCombat);
        Assert.DoesNotContain(restored.Actors.InArea(forest), a => a.Id == "hostile_raiders");
        Assert.Equal("defeated", ActorsDomain.StateOf(restored.State.Domains).RoamingParties["hostile_raiders"].Status);
        Assert.Equal(goldBeforeFight + 50m, restored.State.Party[0].Balances["gold"]);
        Assert.Equal(rationsBeforeFight + 1, restored.State.CarriedCopies.Count(c => c.Item.Id == "ration"));
    }
}
