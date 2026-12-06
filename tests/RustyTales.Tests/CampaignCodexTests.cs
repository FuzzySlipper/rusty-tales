using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Expressions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;

namespace RustyTales.Tests;

public sealed class CampaignCodexTests
{
    private static string WriteLoreRules(string root)
    {
        string dir = Path.Combine(root, "lore-rules");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "module.json"), """
            {
              "format": 1,
              "id": "lore-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Lore Fixture Rules",
              "requires": [],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(dir, "rules.json"), """
            [
              { "type": "attribute", "id": "wit", "name": "Wit", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "vitality", "name": "Vitality", "from_levels": true },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "class", "id": "scribe", "name": "Scribe", "levels": [{ "xp": 0, "hp": "16" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["wit"], "attribute_roll": "3d6", "assignment": "in-order" }
            ]
            """);
        return dir;
    }

    private static string WriteLoreArt(string root)
    {
        string dir = Path.Combine(root, "lore-art");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "module.json"), """
            {
              "format": 1,
              "id": "lore-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Lore Fixture Art",
              "requires": [],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(dir, "assets.json"), "[]");
        return dir;
    }

    private static string WriteLoreCampaign(string root)
    {
        string dir = Path.Combine(root, "lore-camp");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "module.json"), """
            {
              "format": 1,
              "id": "lore-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Codex Fixture",
              "requires": [{ "id": "lore-rules", "version": "^0.1.0" }, { "id": "lore-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(dir, "campaign.json"), """
            [
              { "type": "variable", "id": "found_deceit_word", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "found_despise_word", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "heard_shadow_name", "value_type": "boolean", "initial": "false" },
              {
                "type": "npc",
                "id": "investigator",
                "character": {
                  "name": "Lyra",
                  "creation": "lore-rules:standard",
                  "levels": [{ "class": "lore-rules:scribe", "gain": 16 }],
                  "experience": 0,
                  "attributes": { "wit": 14 },
                  "tracks": { "vitality": { "current": 16, "max": 16 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "event",
                "id": "scholar_ask",
                "kind": "ask",
                "speaker": "Archivist",
                "text": "Ask of [deceit] or [shadow].",
                "suggested": ["deceit", "shadow"],
                "topics": [
                  {
                    "keywords": ["deceit"],
                    "text": "The Word of Power for Deceit is FALLAX.",
                    "next": "mark_deceit"
                  },
                  {
                    "keywords": ["shadow"],
                    "text": "The Shadowlord of Falsehood answers to FAULINEI.",
                    "next": "mark_shadow"
                  }
                ]
              },
              { "type": "event", "id": "mark_deceit", "kind": "set", "variable": "found_deceit_word", "value": "true" },
              { "type": "event", "id": "mark_shadow", "kind": "set", "variable": "heard_shadow_name", "value": "true" },
              {
                "type": "area",
                "id": "archive",
                "name": "Lycaeum Archive",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "cells": [
                  { "at": [1, 0], "event": "scholar_ask" }
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "lore_run",
                "name": "Archive Mystery",
                "start": { "area": "archive", "entry": "start" },
                "party": { "min": 1, "max": 2 },
                "starting_party": ["investigator"],
                "codex": [
                  {
                    "id": "word_deceit",
                    "category": "Words of Power",
                    "title": "Dungeon Deceit",
                    "text": "FALLAX — unseals the gate of Deceit.",
                    "when": "campaign.var.found_deceit_word"
                  },
                  {
                    "category": "Words of Power",
                    "title": "Dungeon Despise",
                    "text": "VILIS — unseals the gate of Despise.",
                    "when": "campaign.var.found_despise_word"
                  },
                  {
                    "id": "shadow_falsehood",
                    "category": "Shadowlords",
                    "title": "Falsehood",
                    "text": "True name: FAULINEI.",
                    "when": "campaign.var.heard_shadow_name"
                  }
                ]
              }
            ]
            """);
        return dir;
    }

    [Fact]
    public void CampaignCodex_EvaluatesGuards_SupportsCliCommandDuringDialogue_AndProjectsToUi()
    {
        using TempModules scratch = new();
        string rulesDir = WriteLoreRules(scratch.Root);
        string artDir = WriteLoreArt(scratch.Root);
        string campDir = WriteLoreCampaign(scratch.Root);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => d.ToString())));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // 1. Before any clues unlock: EvaluateCodex is empty and `codex` reports none yet.
        Assert.Empty(runner.EvaluateCodex());
        IReadOnlyList<PlayFact> emptyFacts = runner.Execute("codex", DeterministicRandom.Shared);
        Assert.Contains(emptyFacts.OfType<TextFact>(), t => t.Text.Contains("no discovered entries"));

        // 2. Step east into Archivist ask event, ask "deceit", and run `codex` WHILE STILL IN DIALOGUE!
        runner.Execute("forward", DeterministicRandom.Shared);
        Assert.NotNull(runner.State.PendingAsk);
        runner.Execute("ask deceit", DeterministicRandom.Shared);
        Assert.Single(runner.EvaluateCodex(), e => e.Id == "word_deceit" && e.Category == "Words of Power");

        IReadOnlyList<PlayFact> midAskCodex = runner.Execute("codex", DeterministicRandom.Shared);
        Assert.DoesNotContain(midAskCodex, f => f is RefusedFact);
        Assert.Contains(midAskCodex.OfType<TextFact>(), t => t.Text.Contains("[Words of Power] Dungeon Deceit: FALLAX"));

        // 3. Unlock second category ("Shadowlords") and test exact, multi-word, substring, and missing filters!
        runner.Execute("ask shadow", DeterministicRandom.Shared);
        runner.Execute("bye", DeterministicRandom.Shared);
        runner.State.Variables["found_despise_word"] = Value.Of(true);

        IReadOnlyList<CodexEntry> all = runner.EvaluateCodex();
        Assert.Equal(3, all.Count);
        Assert.Equal("codex_2", all[1].Id); // default id when omitted

        IReadOnlyList<PlayFact> wordsMulti = runner.Execute("codex Words of Power", DeterministicRandom.Shared);
        Assert.Equal(2, wordsMulti.OfType<TextFact>().Count());
        Assert.Contains(wordsMulti.OfType<TextFact>(), t => t.Text.Contains("FALLAX"));
        Assert.Contains(wordsMulti.OfType<TextFact>(), t => t.Text.Contains("VILIS"));

        IReadOnlyList<PlayFact> wordsSub = runner.Execute("codex shadow", DeterministicRandom.Shared);
        TextFact shadowLine = Assert.Single(wordsSub.OfType<TextFact>());
        Assert.Contains("[Shadowlords] Falsehood: True name: FAULINEI.", shadowLine.Text);

        IReadOnlyList<PlayFact> missingCat = runner.Execute("codex mantras", DeterministicRandom.Shared);
        TextFact missingLine = Assert.Single(missingCat.OfType<TextFact>());
        Assert.Contains("No codex entries match 'mantras'", missingLine.Text);
        Assert.Contains("Words of Power", missingLine.Text);
        Assert.Contains("Shadowlords", missingLine.Text);

        // 4. Verify SessionProjection exposes `codex` array cleanly!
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
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "42" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            Assert.Empty(SessionProjection.Build(session)["codex"]!.AsArray());
            session.Runner!.State.Variables["found_deceit_word"] = Value.Of(true);
            session.Runner.State.Variables["heard_shadow_name"] = Value.Of(true);
            JsonArray projected = SessionProjection.Build(session)["codex"]!.AsArray();
            Assert.Equal(2, projected.Count);
            Assert.Equal("word_deceit", projected[0]!["id"]!.GetValue<string>());
            Assert.Equal("Words of Power", projected[0]!["category"]!.GetValue<string>());
            Assert.Equal("Dungeon Deceit", projected[0]!["title"]!.GetValue<string>());
            Assert.Contains("FALLAX", projected[0]!["text"]!.GetValue<string>());
            Assert.Equal("shadow_falsehood", projected[1]!["id"]!.GetValue<string>());
        });
    }

    [Fact]
    public void CampaignCodex_WorksInClassicRuleset_ValidatesErrors_AndAppearsInSchema()
    {
        using TempModules scratch = new();
        WriteLoreArt(scratch.Root);

        // 1. Prove campaign.codex on modules/classic (second ruleset shape!)
        string classicDir = Path.Combine(scratch.Root, "classic-codex");
        Directory.CreateDirectory(classicDir);
        File.WriteAllText(Path.Combine(classicDir, "module.json"), """
            {
              "format": 1,
              "id": "classic-codex",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Classic Codex Fixture",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "lore-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(classicDir, "campaign.json"), """
            [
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
                  "pack": [],
                  "conditions": []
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
                "id": "classic_codex_run",
                "name": "Classic Codex Run",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["delver"],
                "codex": [
                  { "id": "orders", "category": "Quests", "title": "Royal Charter", "text": "Explore the ruined keep." }
                ]
              }
            ]
            """);

        ModuleSet classicSet = ModuleLoader.Load(classicDir, [scratch.Root, Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(classicSet.IsValid, string.Join(Environment.NewLine, classicSet.Diagnostics.Select(d => d.ToString())));
        RuleSet classicRules = classicSet.Rules!;
        Definition classicCamp = classicRules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner classicRunner = new(classicRules, CampaignRunner.NewState(classicRules, classicCamp, CampaignRunner.StartingParty(classicRules, classicCamp)!, seed: 5));
        classicRunner.Begin(DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> classicCodex = classicRunner.Execute("codex quests", DeterministicRandom.Shared);
        Assert.Contains(classicCodex.OfType<TextFact>(), t => t.Text.Contains("[Quests] Royal Charter: Explore the ruined keep."));

        // 2. Load-time validation rejects blank category/title/text and blank/duplicate id
        WriteLoreRules(scratch.Root);
        string badDir = Path.Combine(scratch.Root, "bad-codex");
        Directory.CreateDirectory(badDir);
        File.WriteAllText(Path.Combine(badDir, "module.json"), """
            {
              "format": 1,
              "id": "bad-codex",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Bad Codex",
              "requires": [{ "id": "lore-rules", "version": "^0.1.0" }, { "id": "lore-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(badDir, "campaign.json"), """
            [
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
                "party": { "min": 1, "max": 1 },
                "codex": [
                  { "id": " ", "category": "", "title": " ", "text": "" },
                  { "id": "dup", "category": "Clues", "title": "First", "text": "One." },
                  { "id": "DUP", "category": "Clues", "title": "Second", "text": "Two." }
                ]
              }
            ]
            """);

        ModuleSet bad = ModuleLoader.Load(badDir, [scratch.Root]);
        Assert.False(bad.IsValid);
        Assert.Contains(bad.Diagnostics, d => d.Rule == "campaign.codex" && d.JsonPath!.EndsWith(".codex[0].id"));
        Assert.Contains(bad.Diagnostics, d => d.Rule == "campaign.codex" && d.JsonPath!.EndsWith(".codex[0].category"));
        Assert.Contains(bad.Diagnostics, d => d.Rule == "campaign.codex" && d.JsonPath!.EndsWith(".codex[0].title"));
        Assert.Contains(bad.Diagnostics, d => d.Rule == "campaign.codex" && d.JsonPath!.EndsWith(".codex[0].text"));
        Assert.Contains(bad.Diagnostics, d => d.Rule == "campaign.codex" && d.JsonPath!.EndsWith(".codex[2].id"));

        // 3. tales schema campaign --json documents codex
        StringWriter schemaOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "campaign", "--json"], schemaOut, scratch.Root));
        Assert.Contains("\"codex\"", schemaOut.ToString());
    }

    [Fact]
    public void NonLeaderSeat_CanQueryCodexThroughPartyTable_WhileMovementRemainsLeaderOnly()
    {
        using TempModules scratch = new();
        string rulesDir = WriteLoreRules(scratch.Root);
        string artDir = WriteLoreArt(scratch.Root);
        string campDir = WriteLoreCampaign(scratch.Root);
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
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "42" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            PartyTable table = new();
            session.Table = table;
            table.Join(PartyTable.HostMember, "host-key", "Hana");
            const uint guestSeat = 2;
            table.Join(guestSeat, "guest-key", "Bram");

            // Unlock entries across two categories.
            session.Runner!.State.Variables["found_deceit_word"] = Value.Of(true);
            session.Runner.State.Variables["heard_shadow_name"] = Value.Of(true);

            // Non-leader still cannot move the party.
            using (JsonDocument moveDoc = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "play", command = "forward" })))
            {
                ActionReply refused = GameCommands.RunFor(session, engine, guestSeat, moveDoc.RootElement, ulong.MaxValue);
                Assert.False(refused.Accepted);
                Assert.Equal("Only the leader moves the party and deals for it.", refused.Message);
            }

            // Non-leader CAN query all Codex entries through GameCommands.RunFor.
            int logBeforeAll = session.Log.Count;
            using (JsonDocument allDoc = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "play", command = "codex" })))
            {
                ActionReply reply = GameCommands.RunFor(session, engine, guestSeat, allDoc.RootElement, ulong.MaxValue);
                Assert.True(reply.Accepted, reply.Message);
            }

            List<string> allLines = session.Log.Skip(logBeforeAll).ToList();
            Assert.Contains(allLines, line => line.Contains("[Words of Power] Dungeon Deceit: FALLAX"));
            Assert.Contains(allLines, line => line.Contains("[Shadowlords] Falsehood: True name: FAULINEI."));

            // Non-leader CAN query a specific multi-word Codex category through GameCommands.RunFor.
            int logBeforeCat = session.Log.Count;
            using (JsonDocument catDoc = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "play", command = "codex Words of Power" })))
            {
                ActionReply reply = GameCommands.RunFor(session, engine, guestSeat, catDoc.RootElement, ulong.MaxValue);
                Assert.True(reply.Accepted, reply.Message);
            }

            List<string> catLines = session.Log.Skip(logBeforeCat).ToList();
            Assert.Contains(catLines, line => line.Contains("[Words of Power] Dungeon Deceit: FALLAX"));
            Assert.DoesNotContain(catLines, line => line.Contains("FAULINEI"));
        });
    }
}
