using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Focused regressions for the W7 blind-playtest UX improvements:
/// 1. Cell/trigger interactions accept verb-noun targeting (<c>read/press/interact/use &lt;label&gt;</c>).
/// 2. Unknown commands return concise usage/suggestions instead of dumping ~200 commands, plus <c>help [command]</c>.
/// 3. <c>map</c> adds coordinate rulers and legend on classic grid maps while keeping raw <see cref="Lighting.RenderPlayerMap"/> intact.
/// 4. <c>look</c> reports adjacent actors without <c>event</c> and classic grid areas expose non-null <c>terrainMap</c> + <c>map</c> in <c>tales.observe</c>.
/// 5. Roaming parties support <c>passable: true</c> (initial + <c>set_roaming_state</c> + save/load) so they can step aside while remaining talkable.
/// </summary>
public sealed class PlaytestUxImprovementsTests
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

    private static (CampaignRunner Runner, RuleSet Rules, ModuleSet Set) BuildFixture(TempModules scratch)
    {
        scratch.Module("ux-rules", "ruleset");
        scratch.Write("ux-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 30, "default": 14 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "14" },
              { "type": "class", "id": "fighter", "name": "Fighter", "actions": [{ "action": "hit" }], "levels": [{ "xp": 0, "hp": "30" }] },
              {
                "type": "action",
                "id": "hit",
                "name": "Hit",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [{ "op": "damage", "track": "hp", "amount": "10" }]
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

        string artDir = scratch.Module("ux-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "guard.png"), SolidPng(32, 32, 160, 140, 90));
        scratch.Write("ux-art/assets.json", """
            [
              { "type": "asset", "id": "guard_fig", "media": "sheet", "file": "guard.png", "frame_size": [32, 32], "faces": "right", "height": 0.9 }
            ]
            """);

        string campDir = scratch.Module("ux-camp", "campaign");
        scratch.Write("ux-camp/module.json", """
            {
              "format": 1,
              "id": "ux-camp",
              "title": "UX Polish Fixture",
              "kind": "campaign",
              "version": "0.1.0",
              "provenance": "Original test fixture.",
              "requires": [
                { "id": "ux-rules", "version": "^0.1.0" },
                { "id": "ux-art", "version": "^0.1.0" }
              ]
            }
            """);
        scratch.Write("ux-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Hero",
                  "creation": "ux-rules:std",
                  "levels": [{ "class": "ux-rules:fighter", "gain": 30 }],
                  "experience": 0,
                  "attributes": { "str": 14 },
                  "tracks": { "hp": { "current": 30, "max": 30 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "event",
                "id": "read_waystone",
                "kind": "text",
                "text": "The waystone hums with forgotten runes."
              },
              {
                "type": "event",
                "id": "step_aside",
                "kind": "set_roaming_state",
                "party": "patrol",
                "passable": true,
                "next": "patrol_aside_text"
              },
              {
                "type": "event",
                "id": "patrol_aside_text",
                "kind": "text",
                "text": "The patrol steps aside to let you pass."
              },
              {
                "type": "event",
                "id": "patrol_talk",
                "kind": "menu",
                "text": "The patrol blocks the narrow hall.",
                "options": [
                  { "label": "Ask them to step aside", "next": "step_aside" },
                  { "label": "Leave", "next": "patrol_bye" }
                ]
              },
              {
                "type": "event",
                "id": "patrol_bye",
                "kind": "text",
                "text": "You step back."
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Stone Hall",
                "map": [
                  "+--+--+--+--+",
                  "|  |        |",
                  "+--+  +  +  +",
                  "|           |",
                  "+  +  +  +  +",
                  "|           |",
                  "+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 1], "facing": "east" } },
                "cells": [
                  {
                    "at": [0, 1],
                    "interact": true,
                    "label": "Ancient Waystone",
                    "event": "read_waystone"
                  }
                ]
              },
              {
                "type": "campaign",
                "id": "ux_fixture",
                "name": "UX Fixture",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"],
                "roaming_parties": [
                  {
                    "id": "patrol",
                    "name": "Umpani Patrol",
                    "sprite": "ux-art:guard_fig",
                    "state": "waiting",
                    "event": "patrol_talk",
                    "route": [
                      { "area": "hall", "at": [1, 1], "wait": 99 }
                    ]
                  },
                  {
                    "id": "silent_sentinel",
                    "name": "Silent Sentinel",
                    "sprite": "ux-art:guard_fig",
                    "state": "waiting",
                    "hostile": true,
                    "route": [
                      { "area": "hall", "at": [0, 2], "wait": 99 }
                    ]
                  }
                ]
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.Empty(loaded.Diagnostics);
        RuleSet rules = loaded.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 7));
        runner.Begin(DeterministicRandom.Shared);
        return (runner, rules, loaded);
    }

    [Fact]
    public void CellAndTriggerInteractionsAcceptVerbNounAndUseByLabel()
    {
        using TempModules scratch = new();
        (CampaignRunner runner, _, _) = BuildFixture(scratch);

        LookFact look = Assert.Single(runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.Contains(look.Sides, s => s.Contains("Ancient Waystone", StringComparison.Ordinal) && s.Contains("use read, press, or interact", StringComparison.Ordinal));

        foreach (string cmd in new[] { "read waystone", "press waystone", "interact ancient waystone", "read the waystone", "use waystone" })
        {
            List<PlayFact> facts = runner.Execute(cmd, DeterministicRandom.Shared);
            TextFact text = Assert.Single(facts.OfType<TextFact>());
            Assert.Contains("waystone hums", text.Text, StringComparison.Ordinal);
        }

        RefusedFact miss = Assert.Single(runner.Execute("read banana", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("Ancient Waystone", miss.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("is not a direction:", miss.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownCommandGivesConciseSuggestionOrUsageAndHelpWorks()
    {
        using TempModules scratch = new();
        (CampaignRunner runner, _, _) = BuildFixture(scratch);

        RefusedFact typo = Assert.Single(runner.Execute("loko", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("is not a command", typo.Reason, StringComparison.Ordinal);
        Assert.Contains("look", typo.Reason, StringComparison.Ordinal);
        Assert.Contains("Type 'help'", typo.Reason, StringComparison.Ordinal);
        Assert.True(typo.Reason.Length < 220, $"Refusal should be concise, got {typo.Reason.Length} chars: {typo.Reason}");

        RefusedFact badArgs = Assert.Single(runner.Execute("tick abc", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("Usage:", badArgs.Reason, StringComparison.Ordinal);
        Assert.Contains("tick [n]", badArgs.Reason, StringComparison.Ordinal);
        Assert.True(badArgs.Reason.Length < 220, $"Usage refusal should be concise, got {badArgs.Reason.Length} chars: {badArgs.Reason}");

        List<PlayFact> helpAll = runner.Execute("help", DeterministicRandom.Shared);
        Assert.Contains(helpAll.OfType<TextFact>(), t => t.Text.StartsWith("Commands:", StringComparison.Ordinal));

        List<PlayFact> helpMap = runner.Execute("help map", DeterministicRandom.Shared);
        Assert.Contains(helpMap.OfType<TextFact>(), t => t.Text.Contains("Usage: map", StringComparison.Ordinal));
    }

    [Fact]
    public void AsciiMapIncludesCoordinateRulerAndLegendWhileRawMapStaysClean()
    {
        using TempModules scratch = new();
        (CampaignRunner runner, _, _) = BuildFixture(scratch);

        TextFact mapFact = Assert.Single(runner.Execute("map", DeterministicRandom.Shared).OfType<TextFact>());
        Assert.Contains(" 0  1  2  3", mapFact.Text, StringComparison.Ordinal);
        Assert.Contains(" 1 |>>", mapFact.Text, StringComparison.Ordinal);
        Assert.Contains("Party: (0, 1) facing east", mapFact.Text, StringComparison.Ordinal);
        Assert.Contains("Legend:", mapFact.Text, StringComparison.Ordinal);

        string rawMap = runner.Lighting.RenderPlayerMap();
        Assert.Contains(">>", rawMap, StringComparison.Ordinal);
        Assert.DoesNotContain("Legend:", rawMap, StringComparison.Ordinal);
    }

    [Fact]
    public void LookReportsAdjacentActorsWithoutEventAndGridObserveExposesTerrainMapAndMap()
    {
        using TempModules scratch = new();
        (CampaignRunner runner, _, _) = BuildFixture(scratch);

        LookFact look = Assert.Single(runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.Contains(look.Sides, s => s.Contains("Silent Sentinel (south, hostile)", StringComparison.Ordinal));
        Assert.Contains(look.Sides, s => s.Contains("Umpani Patrol (east)", StringComparison.Ordinal));

        PlayerTerrainMap? gridTerrain = runner.Lighting.RenderPlayerGridTerrainMap();
        Assert.NotNull(gridTerrain);
        Assert.Equal(4, gridTerrain!.Width);
        Assert.Equal(3, gridTerrain.Height);
        Assert.Equal('@', gridTerrain.Rows[1][0]);
        Assert.Equal('.', gridTerrain.Rows[1][1]); // visible open floor
        Assert.Equal(' ', gridTerrain.Rows[0][0]); // walled-off cell remains unexplored under fog of war
        Assert.NotNull(gridTerrain.EdgeMasks);
        Assert.Equal(' ', gridTerrain.EdgeMasks![0][0]); // unrevealed cell leaks zero edge info
        Assert.Equal("Unexplored fog", gridTerrain.Legend[" "]);
        Assert.Contains("passable edges", gridTerrain.Legend["."], StringComparison.Ordinal);
        int partyEdges = Convert.ToInt32(gridTerrain.EdgeMasks[1][0].ToString(), 16);
        Assert.True((partyEdges & 2) != 0, "east edge from [0,1] should be passable");
        Assert.True((partyEdges & 4) != 0, "south edge from [0,1] should be passable");
        Assert.True((partyEdges & 1) == 0, "north wall edge from [0,1] must be blocked");

        // Unrevealed cells in FoW player map render as '??' (distinct from revealed open floor).
        string fowMap = runner.Lighting.RenderPlayerMap();
        Assert.Contains("??", fowMap, StringComparison.Ordinal);

        // Unprivileged localNav exposes exact 4-way exits, sightlines, and visible landmarks without fog-cheating.
        PlayerLocalNav? localNav = runner.Lighting.EvaluateLocalNav();
        Assert.NotNull(localNav);
        LocalNavExit northExit = Assert.Single(localNav!.Exits, e => e.Direction == "north");
        Assert.False(northExit.Passable);
        Assert.Equal("wall", northExit.Kind);
        Assert.Contains(localNav.Landmarks, l => l.Id == "patrol" && l.Dx == 1 && l.Dy == 0 && l.Distance == 1);
        Assert.Contains("Exits:", localNav.FormatSummary(), StringComparison.Ordinal);

        List<string> containers = new[] { "ux-rules", "ux-art", "ux-camp" }
            .Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("ux-camp", "7").Succeeded);

            using JsonDocument obs = JsonDocument.Parse(debug.Observe("summary").Message);
            JsonElement root = obs.RootElement;
            Assert.Equal(JsonValueKind.Object, root.GetProperty("terrainMap").ValueKind);
            Assert.Equal(4, root.GetProperty("terrainMap").GetProperty("width").GetInt32());
            Assert.Equal(3, root.GetProperty("terrainMap").GetProperty("height").GetInt32());
            Assert.Equal(JsonValueKind.Array, root.GetProperty("terrainMap").GetProperty("edgeMasks").ValueKind);
            Assert.Equal(JsonValueKind.Object, root.GetProperty("localNav").ValueKind);
            Assert.Contains("Exits:", root.GetProperty("localNav").GetProperty("summary").GetString()!, StringComparison.Ordinal);
            Assert.Equal(JsonValueKind.String, root.GetProperty("map").ValueKind);
            Assert.Contains(">>", root.GetProperty("map").GetString()!, StringComparison.Ordinal);
            Assert.Contains("??", root.GetProperty("map").GetString()!, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void RoamingPartyPassableFlagLetsPartyWalkThroughWhileStillTalkableAndPersistsAcrossSaves()
    {
        using TempModules scratch = new();
        (CampaignRunner runner, RuleSet rules, ModuleSet set) = BuildFixture(scratch);

        // Initially blocking: moving east onto [1,1] where Umpani Patrol stands is refused.
        RefusedFact blocked = Assert.Single(runner.Execute("east", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("Umpani Patrol", blocked.Reason, StringComparison.Ordinal);
        Assert.Equal((0, 1), (runner.State.X, runner.State.Y));

        // Talk to the patrol and choose "Ask them to step aside" (runs set_roaming_state passable: true).
        runner.Execute("talk patrol", DeterministicRandom.Shared);
        List<PlayFact> chosen = runner.Execute("choose 1", DeterministicRandom.Shared);
        Assert.Contains(chosen.OfType<TextFact>(), t => t.Text.Contains("steps aside", StringComparison.Ordinal));

        // Now the party can walk directly onto the patrol's cell [1,1]!
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal((1, 1), (runner.State.X, runner.State.Y));

        // While sharing the cell, `look` shows the patrol "(here) (use talk)" and `talk` still reaches them.
        LookFact sharedLook = Assert.Single(runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.Contains(sharedLook.Sides, s => s.Contains("Umpani Patrol (here)", StringComparison.Ordinal) && s.Contains("(use talk)", StringComparison.Ordinal));

        runner.Execute("talk patrol", DeterministicRandom.Shared);
        Assert.NotNull(runner.State.PendingMenu);
        runner.Execute("choose 2", DeterministicRandom.Shared);

        // Save and reload preserves passable: true, allowing walking back onto [1,1] from [2,1].
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal((2, 1), (runner.State.X, runner.State.Y));

        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "ux-save.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        CampaignRunner reloaded = new(rules, reloadedState);

        reloaded.Execute("west", DeterministicRandom.Shared);
        Assert.Equal((1, 1), (reloaded.State.X, reloaded.State.Y));
    }
}
