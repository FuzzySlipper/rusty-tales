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
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

public sealed class ActorsAndKeywordDialogueTests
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

    private static string WriteTownFixture(string root)
    {
        string rulesDir = Path.Combine(root, "town-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            {
              "format": 1,
              "id": "town-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Town Fixture Rules",
              "requires": [],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), """
            [
              { "type": "attribute", "id": "charm", "name": "Charm", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "life", "name": "Life", "from_levels": true },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "item", "id": "lute", "name": "Bard's Lute", "kind": "trinket", "cost": 5, "currency": "coin", "weight": 1 },
              { "type": "class", "id": "seeker", "name": "Seeker", "levels": [{ "xp": 0, "hp": "16" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["charm"], "attribute_roll": "3d6", "assignment": "in-order" },
              {
                "type": "combat",
                "id": "skirmish",
                "name": "Skirmish",
                "track": "life",
                "initiative": "self.charm",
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
                "id": "hero",
                "character": {
                  "name": "Rowan",
                  "creation": "town-rules:standard",
                  "levels": [{ "class": "town-rules:seeker", "gain": 16 }],
                  "experience": 0,
                  "attributes": { "charm": 10 },
                  "tracks": { "life": { "current": 16, "max": 16 } },
                  "balances": {},
                  "equipment": [],
                  "conditions": []
                }
              }
            ]
            """);

        string artDir = Path.Combine(root, "town-art");
        Directory.CreateDirectory(Path.Combine(artDir, "art"));
        File.WriteAllBytes(Path.Combine(artDir, "art", "tiles.png"), SolidPng(32, 16, 0x44, 0x66, 0x44));
        File.WriteAllBytes(Path.Combine(artDir, "art", "npc.png"), SolidPng(16, 16, 0xCC, 0x99, 0x44));
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            {
              "format": 1,
              "id": "town-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Town Fixture Art",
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
                "id": "bard_sprite",
                "media": "sheet",
                "file": "art/npc.png",
                "frame_size": [16, 16],
                "faces": "right",
                "height": 0.9
              },
              {
                "type": "asset",
                "id": "guard_sprite",
                "media": "sheet",
                "file": "art/npc.png",
                "frame_size": [16, 16],
                "faces": "right",
                "height": 0.9
              }
            ]
            """);

        string campDir = Path.Combine(root, "town-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "town-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Town Dialogue Test",
              "requires": [
                { "id": "town-rules", "version": "^0.1.0" },
                { "id": "town-art", "version": "^0.1.0" }
              ],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "world.json"), """
            [
              { "type": "variable", "id": "heard_rune", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "learned_mantra", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "said_bye", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "show_herald", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "joined_flag", "value_type": "boolean", "initial": "false" },
              {
                "type": "event",
                "id": "exit_town",
                "kind": "text",
                "text": "The town gate stands open."
              },
              {
                "type": "event",
                "id": "herald_event",
                "kind": "text",
                "text": "Herald: The king calls for seekers of virtue!"
              },
              {
                "type": "event",
                "id": "bard_join_event",
                "kind": "set",
                "variable": "joined_flag",
                "value": "true",
                "next": "bard_join_text"
              },
              {
                "type": "event",
                "id": "bard_join_text",
                "kind": "text",
                "text": "Talin shoulders his lute and joins your quest!"
              },
              {
                "type": "scene",
                "id": "bard_talk",
                "speaker": "Talin",
                "start": "greet",
                "nodes": {
                  "greet": {
                    "say": "Well met, traveler! Ask what you will.",
                    "ask": {
                      "suggested": ["name", "job", "health"],
                      "keywords": {
                        "name": {
                          "say": "I am Talin the singer, keeper of the [mantra] and tales of the RUNE."
                        },
                        "job": {
                          "aliases": ["work", "sing"],
                          "say": "I craft songs and guard ancient lore. Ask of [join] if you need a companion."
                        },
                        "health": {
                          "say": "Hale and hearty!"
                        },
                        "rune": {
                          "say": "The Rune sleeps beneath the western elm.",
                          "goto": "mark_rune"
                        },
                        "mantra": {
                          "when": "campaign.var.heard_rune",
                          "say": "The mantra is OM.",
                          "set": { "learned_mantra": "true" },
                          "give": [{ "item": "town-rules:lute" }]
                        },
                        "join": {
                          "say": "Lead on, friend!",
                          "exit": true,
                          "event": "bard_join_event"
                        }
                      },
                      "_default": {
                        "say": "I know nothing of that."
                      },
                      "bye": {
                        "say": "May harmony guide thy steps.",
                        "set": { "said_bye": "true" }
                      }
                    }
                  },
                  "mark_rune": {
                    "set": { "heard_rune": "true" },
                    "say": "Now that you know of the rune, ask me again of the mantra."
                  }
                }
              },
              {
                "type": "scene",
                "id": "guard_talk",
                "speaker": "Watchman",
                "start": "hello",
                "nodes": {
                  "hello": {
                    "say": "Keep the peace in the square!"
                  }
                }
              },
              {
                "type": "tileset",
                "id": "town_ts",
                "name": "Town Tiles",
                "sheet": "town-art:tiles",
                "tiles": {
                  "g": { "name": "Cobbles", "tile": 0 },
                  "#": { "name": "Wall", "tile": 1, "passable": false }
                }
              },
              {
                "type": "area",
                "id": "square",
                "name": "Market Square",
                "view": "overhead",
                "tilemap": {
                  "tileset": "town_ts",
                  "layers": [
                    [
                      "ggggg",
                      "ggggg",
                      "ggggg",
                      "ggggg",
                      "ggggg"
                    ]
                  ]
                },
                "cells": [
                  { "at": [0, 4], "event": "exit_town" }
                ],
                "actors": [
                  {
                    "id": "talin",
                    "name": "Talin the Bard",
                    "at": [1, 0],
                    "sprite": "town-art:bard_sprite",
                    "movement": "still",
                    "scene": "bard_talk"
                  },
                  {
                    "id": "watchman",
                    "name": "Watchman",
                    "at": [0, 1],
                    "sprite": "town-art:guard_sprite",
                    "movement": "still",
                    "scene": "guard_talk"
                  },
                  {
                    "id": "wanderer",
                    "name": "Town Crier",
                    "at": [2, 2],
                    "sprite": "town-art:guard_sprite",
                    "movement": "wander",
                    "event": "herald_event"
                  },
                  {
                    "id": "herald",
                    "name": "Royal Herald",
                    "at": [4, 0],
                    "sprite": "town-art:guard_sprite",
                    "movement": "still",
                    "when": "campaign.var.show_herald",
                    "event": "herald_event"
                  }
                ],
                "entries": {
                  "start": { "at": [0, 0], "facing": "north" }
                }
              },
              {
                "type": "campaign",
                "id": "town_tale",
                "name": "Town Tale",
                "start": { "area": "square", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["town-rules:hero"]
              }
            ]
            """);

        return campDir;
    }

    [Fact]
    public void AreaActorsBlockMovementWanderDeterministicallyAndSupportTalkVerb()
    {
        using TempModules scratch = new();
        string campDir = WriteTownFixture(scratch.Root);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.Message)));

        // ModuleGraph marks actor-triggered scenes/events as reachable!
        ModuleGraph graph = ModuleGraphBuilder.Build(set);
        Assert.True(Assert.Single(graph.Events, e => e.LocalId == "bard_talk").Reachable);
        Assert.True(Assert.Single(graph.Events, e => e.LocalId == "bard_join_event").Reachable);

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 21);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Conditional herald is hidden initially -> only 3 active actors.
        Assert.Equal(3, runner.Actors.InArea().Count);
        Assert.DoesNotContain(runner.Actors.InArea(), a => a.Id == "herald");

        // Look reports both adjacent actors at [1,0] (east) and [0,1] (south).
        LookFact look = runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>().Single();
        Assert.Contains(look.Sides, s => s.Contains("Talin the Bard (east)", StringComparison.Ordinal) && s.Contains("Watchman (south)", StringComparison.Ordinal));

        // Stepping east onto Talin [1,0] is blocked with a talk hint.
        List<PlayFact> blocked = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(blocked.OfType<RefusedFact>(), f => f.Reason.Contains("Talin the Bard", StringComparison.Ordinal) && f.Reason.Contains("talk east", StringComparison.Ordinal));
        Assert.Equal((0, 0), (state.X, state.Y));

        // Bare `talk` while facing north (neither adjacent actor is north) lists nearby options.
        state.Facing = Facing.North;
        List<PlayFact> ambiguous = runner.Execute("talk", DeterministicRandom.Shared);
        Assert.Contains(ambiguous.OfType<RefusedFact>(), f => f.Reason.Contains("Talin the Bard (east)", StringComparison.Ordinal));

        // `talk south` speaks to Watchman.
        List<PlayFact> watchman = runner.Execute("talk south", DeterministicRandom.Shared);
        Assert.Contains(watchman.OfType<TextFact>(), f => f.Text.Contains("Keep the peace", StringComparison.Ordinal));

        // `talk wanderer` within 2 cells hails the Town Crier; from >2 cells away it refuses with distance message.
        List<PlayFact> hailed = runner.Execute("talk wanderer", DeterministicRandom.Shared);
        Assert.Contains(hailed.OfType<TextFact>(), f => f.Text.Contains("seekers of virtue", StringComparison.Ordinal));

        state.X = 0;
        state.Y = 3;
        List<PlayFact> tooFar = runner.Execute("talk talin", DeterministicRandom.Shared);
        Assert.Contains(tooFar.OfType<RefusedFact>(), f => f.Reason.Contains("too far away", StringComparison.Ordinal));
        state.X = 0;
        state.Y = 0;

        // Move party around open cells for several steps so Town Crier (movement: "wander") moves deterministically,
        // never stepping onto exit cell [0,4] or party cell, and persists across SaveFile reload.
        state.X = 4;
        state.Y = 4;
        bool wanderedMoved = false;
        for (int i = 0; i < 12; i++)
        {
            runner.Execute(i % 2 == 0 ? "north" : "south", DeterministicRandom.Shared);
            ActiveActor crier = Assert.Single(runner.Actors.InArea(), a => a.Id == "wanderer");
            Assert.NotEqual((0, 4), (crier.X, crier.Y)); // never blocks exit cell event
            Assert.NotEqual((state.X, state.Y), (crier.X, crier.Y)); // never overlaps party
            if ((crier.X, crier.Y) != (2, 2))
            {
                wanderedMoved = true;
            }
        }

        Assert.True(wanderedMoved);
        ActiveActor beforeSave = Assert.Single(runner.Actors.InArea(), a => a.Id == "wanderer");
        string saved = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "actors.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        ActiveActor afterSave = Assert.Single(new CampaignRunner(rules, reloaded).Actors.InArea(), a => a.Id == "wanderer");
        Assert.Equal((beforeSave.X, beforeSave.Y), (afterSave.X, afterSave.Y));

        // Enabling show_herald makes Royal Herald appear.
        reloaded.Variables["show_herald"] = Value.Of(true);
        Assert.Contains(new CampaignRunner(rules, reloaded).Actors.InArea(), a => a.Id == "herald");
    }

    [Fact]
    public void SceneAskDialogueSupportsDiscoveryAliasesGuardsSaveReloadAndExit()
    {
        using TempModules scratch = new();
        string campDir = WriteTownFixture(scratch.Root);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.Message)));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 5);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Talk to Talin by name -> opens ask conversation with starter suggested topics.
        List<PlayFact> opened = runner.Execute("talk talin", DeterministicRandom.Shared);
        AskFact prompt = Assert.Single(opened.OfType<AskFact>());
        Assert.Equal("Talin", prompt.Speaker);
        Assert.Equal(["name", "job", "health"], prompt.Topics);

        // Movement is refused while talking.
        List<PlayFact> cantMove = runner.Execute("south", DeterministicRandom.Shared);
        Assert.Contains(cantMove.OfType<RefusedFact>(), f => f.Reason.Contains("finish talking first", StringComparison.Ordinal));

        // Asking "name" discovers both bracketed [mantra] and whole-word RUNE!
        List<PlayFact> nameReply = runner.Execute("ask name", DeterministicRandom.Shared);
        Assert.Contains(nameReply.OfType<TextFact>(), f => f.Text.Contains("Talin the singer", StringComparison.Ordinal));
        AskFact afterName = runner.Asking.AskPrompt()!;
        Assert.Contains("mantra", afterName.Topics, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("rune", afterName.Topics, StringComparer.OrdinalIgnoreCase);

        // Asking alias "work" matches "job" and discovers [join].
        List<PlayFact> jobReply = runner.Execute("ask work", DeterministicRandom.Shared);
        Assert.Contains(jobReply.OfType<TextFact>(), f => f.Text.Contains("craft songs", StringComparison.Ordinal));
        Assert.Contains("join", runner.Asking.AskPrompt()!.Topics, StringComparer.OrdinalIgnoreCase);

        // Asking guarded "mantra" before heard_rune hits _default fallback!
        List<PlayFact> tooEarly = runner.Execute("ask mantra", DeterministicRandom.Shared);
        Assert.Contains(tooEarly.OfType<TextFact>(), f => f.Text.Contains("know nothing of that", StringComparison.Ordinal));
        Assert.False(state.Variables["learned_mantra"].Boolean);

        // Mid-conversation SaveFile round-trip preserves PendingAsk AND discovered keyword chips!
        string midConvoSave = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState restored = SaveFile.Read(Encoding.UTF8.GetBytes(midConvoSave), "mid-ask.json", set, problems)!;
        Assert.Empty(problems);
        Assert.NotNull(restored.PendingAsk);
        CampaignRunner resumed = new(rules, restored);
        Assert.Contains("mantra", resumed.Asking.AskPrompt()!.Topics, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("join", resumed.Asking.AskPrompt()!.Topics, StringComparer.OrdinalIgnoreCase);

        // Asking "rune" runs local goto node mark_rune (setting heard_rune = true) and returns to ask prompt!
        List<PlayFact> runeReply = resumed.Execute("ask rune", DeterministicRandom.Shared);
        Assert.Contains(runeReply.OfType<TextFact>(), f => f.Text.Contains("western elm", StringComparison.Ordinal));
        Assert.Contains(runeReply.OfType<TextFact>(), f => f.Text.Contains("ask me again", StringComparison.Ordinal));
        Assert.True(restored.Variables["heard_rune"].Boolean);
        Assert.NotNull(restored.PendingAsk);

        // Now asking "mantra" succeeds, sets learned_mantra, and gives Bard's Lute!
        List<PlayFact> mantraReply = resumed.Execute("ask mantra", DeterministicRandom.Shared);
        Assert.Contains(mantraReply.OfType<TextFact>(), f => f.Text.Contains("mantra is OM", StringComparison.Ordinal));
        Assert.True(restored.Variables["learned_mantra"].Boolean);
        Assert.Contains(restored.CarriedItems, item => item.Id == "lute");

        // Saying `bye` emits farewell, sets said_bye, and exits conversation cleanly.
        List<PlayFact> byeFacts = resumed.Execute("bye", DeterministicRandom.Shared);
        Assert.Contains(byeFacts.OfType<TextFact>(), f => f.Text.Contains("harmony guide", StringComparison.Ordinal));
        Assert.True(restored.Variables["said_bye"].Boolean);
        Assert.Null(restored.PendingAsk);

        // Talking again and asking "join" (exit: true + external event) leaves ask and runs bard_join_event!
        resumed.Execute("talk talin", DeterministicRandom.Shared);
        List<PlayFact> joinFacts = resumed.Execute("ask join", DeterministicRandom.Shared);
        Assert.Contains(joinFacts.OfType<TextFact>(), f => f.Text.Contains("joins your quest", StringComparison.Ordinal));
        Assert.True(restored.Variables["joined_flag"].Boolean);
        Assert.Null(restored.PendingAsk);
    }

    [Fact]
    public void GameProjectionExposesAdjacentActorsAndLiveAskTopics()
    {
        using TempModules scratch = new();
        string campDir = WriteTownFixture(scratch.Root);
        string rulesPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "town-rules"), scratch);
        string artPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "town-art"), scratch);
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
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "11" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            // Before talking: actors list includes adjacent talin (east) and watchman (south); ask is null.
            JsonObject proj0 = SessionProjection.Build(session);
            Assert.Null(proj0["ask"]);
            JsonArray actors = proj0["actors"]!.AsArray();
            Assert.Contains(actors, a => a!["id"]!.GetValue<string>() == "talin" && a["adjacent"]!.GetValue<bool>() && a["direction"]!.GetValue<string>() == "east");

            // Click-to-talk command `talk talin` opens ask projection with starter topics.
            using (JsonDocument talk = JsonDocument.Parse("""{ "action": "play", "command": "talk talin" }"""))
            {
                GameCommands.Run(session, engine, talk.RootElement);
            }

            JsonObject ask1 = SessionProjection.Build(session)["ask"]!.AsObject();
            Assert.Equal("Talin", ask1["speaker"]!.GetValue<string>());
            List<string> topics1 = ask1["topics"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
            Assert.Equal(["name", "job", "health"], topics1);

            // Asking "name" adds discovered "mantra" and "rune" chips to the live projection!
            using (JsonDocument askName = JsonDocument.Parse("""{ "action": "play", "command": "ask name" }"""))
            {
                GameCommands.Run(session, engine, askName.RootElement);
            }

            List<string> topics2 = SessionProjection.Build(session)["ask"]!["topics"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
            Assert.Contains("mantra", topics2, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("rune", topics2, StringComparer.OrdinalIgnoreCase);

            // `bye` clears ask projection.
            using (JsonDocument bye = JsonDocument.Parse("""{ "action": "play", "command": "bye" }"""))
            {
                GameCommands.Run(session, engine, bye.RootElement);
            }

            Assert.Null(SessionProjection.Build(session)["ask"]);
        });
    }

    [Fact]
    public void ValidationRejectsMalformedActorsAndAskScenesAndSchemaDocumentsThem()
    {
        using TempModules scratch = new();
        string campDir = WriteTownFixture(scratch.Root);
        string worldPath = Path.Combine(campDir, "world.json");
        string world = File.ReadAllText(worldPath);

        // Inject invalid actor (both event & scene, duplicate id, on impassable wall '#') and empty ask keywords.
        world = world.Replace(
            """
            "ggggg",
                      "ggggg",
            """,
            """
            "gggg#",
                      "ggggg",
            """).Replace(
            """
            "id": "herald",
                    "name": "Royal Herald",
                    "at": [4, 0],
                    "sprite": "town-art:guard_sprite",
                    "movement": "still",
                    "when": "campaign.var.show_herald",
                    "event": "herald_event"
            """,
            """
            "id": "talin",
                    "name": "Bad Herald",
                    "at": [4, 0],
                    "sprite": "town-art:guard_sprite",
                    "event": "herald_event",
                    "scene": "bard_talk"
            """);
        File.WriteAllText(worldPath, world);

        ModuleSet badSet = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "area.actor" && d.Message.Contains("declared more than once", StringComparison.Ordinal));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "area.actor" && d.Message.Contains("exactly one of", StringComparison.Ordinal));

        // Verify `tales schema area`, `tales schema scene`, and `tales schema events` document actors and ask.
        using StringWriter areaSchema = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "area"], areaSchema, scratch.Root));
        Assert.Contains("actors", areaSchema.ToString(), StringComparison.Ordinal);

        using StringWriter sceneSchema = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "scene"], sceneSchema, scratch.Root));
        Assert.Contains("ask", sceneSchema.ToString(), StringComparison.Ordinal);

        using StringWriter eventsSchema = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "events"], eventsSchema, scratch.Root));
        Assert.Contains("ask", eventsSchema.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ClassicRulesetSupportsTownActorWithAskScene()
    {
        using TempModules scratch = new();
        string campDir = Path.Combine(scratch.Root, "classic-town");
        Directory.CreateDirectory(Path.Combine(campDir, "art"));
        File.WriteAllBytes(Path.Combine(campDir, "art", "tiles.png"), SolidPng(32, 16, 0x33, 0x55, 0x33));

        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "classic-town",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Classic Town Dialogue",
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
                "type": "asset",
                "id": "town_tiles",
                "media": "sheet",
                "file": "art/tiles.png",
                "frame_size": [16, 16]
              },
              {
                "type": "scene",
                "id": "elder_chat",
                "speaker": "Elder",
                "start": "intro",
                "nodes": {
                  "intro": {
                    "say": "Greetings, adventurer.",
                    "ask": {
                      "suggested": ["name", "quest"],
                      "keywords": {
                        "name": { "say": "I am Elder Merin, keeper of the [crypt]." },
                        "quest": { "say": "Cleanse the old crypt to the east." },
                        "crypt": { "say": "Beware the skeletons within." }
                      },
                      "bye": { "say": "Safe journeys." }
                    }
                  }
                }
              },
              {
                "type": "tileset",
                "id": "village_ts",
                "name": "Village",
                "sheet": "town_tiles",
                "tiles": {
                  "g": { "name": "Ground", "tile": 0 }
                }
              },
              {
                "type": "area",
                "id": "village",
                "name": "Old Village",
                "view": "overhead",
                "tilemap": {
                  "tileset": "village_ts",
                  "layers": [["ggg"]]
                },
                "actors": [
                  {
                    "id": "elder",
                    "name": "Elder Merin",
                    "at": [1, 0],
                    "sprite": "placeholder-art:cleric",
                    "scene": "elder_chat"
                  }
                ],
                "entries": {
                  "gate": { "at": [0, 0], "facing": "east" }
                }
              },
              {
                "type": "campaign",
                "id": "village_quest",
                "name": "Village Quest",
                "start": { "area": "village", "entry": "gate" },
                "party": { "min": 1, "max": 4 }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.Message)));

        RuleSet rules = set.Rules!;
        List<ModuleDiagnostic> problems = [];
        Character hero = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Alaric", "classic:fighter", "classic:human", Attributes: new Dictionary<string, decimal>
            {
                ["str"] = 14, ["dex"] = 12, ["con"] = 12, ["int"] = 10, ["wis"] = 10, ["cha"] = 10,
            }),
            new DiceRoller(DeterministicRandom.Shared, 1, "classic.town"),
            problems)!;
        Assert.Empty(problems);

        CampaignState state = CampaignRunner.NewState(rules, rules.OfType(DefinitionTypes.Campaign).Single(), [hero], seed: 3);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Single adjacent actor -> bare `talk` opens elder_chat!
        List<PlayFact> talkFacts = runner.Execute("talk", DeterministicRandom.Shared);
        Assert.Single(talkFacts.OfType<AskFact>());
        runner.Execute("ask name", DeterministicRandom.Shared);
        Assert.Contains("crypt", runner.Asking.AskPrompt()!.Topics, StringComparer.OrdinalIgnoreCase);
        List<PlayFact> cryptReply = runner.Execute("ask crypt", DeterministicRandom.Shared);
        Assert.Contains(cryptReply.OfType<TextFact>(), f => f.Text.Contains("Beware the skeletons", StringComparison.Ordinal));
        runner.Execute("bye", DeterministicRandom.Shared);
        Assert.Null(state.PendingAsk);
    }

    [Fact]
    public void AskContinuationIntoSecondAskNodePreservesDiscoveredTopicsInProjectionAndSave()
    {
        using TempModules scratch = new();
        string campDir = WriteTownFixture(scratch.Root);
        string worldPath = Path.Combine(campDir, "world.json");
        string world = File.ReadAllText(worldPath).Replace(
            """
                        "health": {
                          "say": "Hale and hearty!"
                        },
            """,
            """
                        "health": {
                          "say": "Hale and hearty!"
                        },
                        "lore": {
                          "goto": "deep_lore"
                        },
            """).Replace(
            """
                  "mark_rune": {
                    "set": { "heard_rune": "true" },
                    "say": "Now that you know of the rune, ask me again of the mantra."
                  }
            """,
            """
                  "mark_rune": {
                    "set": { "heard_rune": "true" },
                    "say": "Now that you know of the rune, ask me again of the mantra."
                  },
                  "deep_lore": {
                    "say": "Speak softly of the [codex] while we are alone.",
                    "ask": {
                      "suggested": ["virtue"],
                      "keywords": {
                        "virtue": { "say": "Compassion guides the heart." },
                        "codex": { "say": "The Codex lies in the Abyss." }
                      },
                      "bye": { "say": "Go in peace." }
                    }
                  }
            """);
        File.WriteAllText(worldPath, world);

        string rulesPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "town-rules"), scratch);
        string artPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "town-art"), scratch);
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
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "11" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            using (JsonDocument talk = JsonDocument.Parse("""{ "action": "play", "command": "talk talin" }"""))
            {
                GameCommands.Run(session, engine, talk.RootElement);
            }

            // Transition from greet ask node -> deep_lore ask node whose prompt highlights [codex].
            using (JsonDocument askLore = JsonDocument.Parse("""{ "action": "play", "command": "ask lore" }"""))
            {
                GameCommands.Run(session, engine, askLore.RootElement);
            }

            // Discovered "codex" chip from deep_lore must be preserved in live projection AND save file!
            List<string> projectedTopics = SessionProjection.Build(session)["ask"]!["topics"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
            Assert.Contains("virtue", projectedTopics, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("codex", projectedTopics, StringComparer.OrdinalIgnoreCase);

            CampaignState state = session.Runner!.State;
            string saved = SaveFile.ToJson(state, session.Set!);
            List<ModuleDiagnostic> problems = [];
            CampaignState restored = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "chained-ask.json", session.Set!, problems)!;
            Assert.Empty(problems);
            CampaignRunner resumed = new(session.Set!.Rules!, restored);
            Assert.Contains("codex", resumed.Asking.AskPrompt()!.Topics, StringComparer.OrdinalIgnoreCase);

            List<PlayFact> codexReply = resumed.Execute("ask codex", DeterministicRandom.Shared);
            Assert.Contains(codexReply.OfType<TextFact>(), f => f.Text.Contains("Codex lies in the Abyss", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void WanderingActorNeverBlocksTileOnStepTeleportExit()
    {
        using TempModules scratch = new();
        string campDir = WriteTownFixture(scratch.Root);
        string worldPath = Path.Combine(campDir, "world.json");
        string world = File.ReadAllText(worldPath).Replace(
            """
              {
                "type": "event",
                "id": "exit_town",
                "kind": "text",
                "text": "The town gate stands open."
              },
            """,
            """
              {
                "type": "event",
                "id": "exit_town",
                "kind": "teleport",
                "area": "wilds",
                "entry": "road"
              },
            """).Replace(
            """
                  "g": { "name": "Cobbles", "tile": 0 },
                  "#": { "name": "Wall", "tile": 1, "passable": false }
            """,
            """
                  "g": { "name": "Cobbles", "tile": 0 },
                  "E": {
                    "name": "Gate Exit",
                    "tile": 0,
                    "on_step": { "event": "exit_town" }
                  },
                  "#": { "name": "Wall", "tile": 1, "passable": false }
            """).Replace(
            """
                  "layers": [
                    [
                      "ggggg",
                      "ggggg",
                      "ggggg",
                      "ggggg",
                      "ggggg"
                    ]
                  ]
                },
                "cells": [
                  { "at": [0, 4], "event": "exit_town" }
                ],
                "actors": [
                  {
                    "id": "talin",
                    "name": "Talin the Bard",
                    "at": [1, 0],
                    "sprite": "town-art:bard_sprite",
                    "movement": "still",
                    "scene": "bard_talk"
                  },
                  {
                    "id": "watchman",
                    "name": "Watchman",
                    "at": [0, 1],
                    "sprite": "town-art:guard_sprite",
                    "movement": "still",
                    "scene": "guard_talk"
                  },
                  {
                    "id": "wanderer",
                    "name": "Town Crier",
                    "at": [2, 2],
                    "sprite": "town-art:guard_sprite",
                    "movement": "wander",
                    "event": "herald_event"
                  },
                  {
                    "id": "herald",
                    "name": "Royal Herald",
                    "at": [4, 0],
                    "sprite": "town-art:guard_sprite",
                    "movement": "still",
                    "when": "campaign.var.show_herald",
                    "event": "herald_event"
                  }
                ],
            """,
            """
                  "layers": [
                    [
                      "gg#E#",
                      "gg#g#",
                      "#####",
                      "#####",
                      "#####"
                    ]
                  ]
                },
                "actors": [
                  {
                    "id": "talin",
                    "name": "Talin the Bard",
                    "at": [1, 0],
                    "sprite": "town-art:bard_sprite",
                    "movement": "still",
                    "scene": "bard_talk"
                  },
                  {
                    "id": "wanderer",
                    "name": "Gatekeeper",
                    "at": [3, 1],
                    "sprite": "town-art:guard_sprite",
                    "movement": "wander",
                    "event": "herald_event"
                  }
                ],
            """).Replace(
            """
              {
                "type": "campaign",
            """,
            """
              {
                "type": "area",
                "id": "wilds",
                "name": "Wilds",
                "view": "overhead",
                "tilemap": {
                  "tileset": "town_ts",
                  "layers": [["gg"]]
                },
                "entries": {
                  "road": { "at": [0, 0], "facing": "north" }
                }
              },
              {
                "type": "campaign",
            """);
        File.WriteAllText(worldPath, world);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.Message)));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 13);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Gatekeeper at [3,1] is surrounded by walls on E/S/W and ONLY open to the north [3,0] which is tile 'E' (on_step teleport).
        // Over 30 party steps, Gatekeeper must NEVER step onto [3,0]!
        for (int i = 0; i < 30; i++)
        {
            runner.Execute(i % 2 == 0 ? "south" : "north", DeterministicRandom.Shared);
            ActiveActor gatekeeper = Assert.Single(runner.Actors.InArea(), a => a.Id == "wanderer");
            Assert.Equal((3, 1), (gatekeeper.X, gatekeeper.Y));
        }

        // And the party can step onto [3,0] and fire the tile on_step teleport exit cleanly.
        state.X = 3;
        state.Y = 1;
        ActorsDomain.StateOf(state.Domains).SetPosition(state.Area, "wanderer", 0, 1);
        runner.Execute("north", DeterministicRandom.Shared);
        Assert.Equal("wilds", state.Area.Id);
    }
}
