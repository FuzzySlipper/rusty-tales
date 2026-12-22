using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// Verification for #11989:
/// - Context-filtered runtime <c>help</c> (by active gate, area mode, and defined content),
///   always including visible module <c>command(...)</c> and <c>addCommandForm(...)</c> entries,
///   plus <c>help all</c> and <c>help &lt;verb&gt;</c>.
/// - Context-filtered play console <c>help</c> (<see cref="ConsoleCommands"/>).
/// - Tightened module-scoped <c>tales schema --module &lt;path&gt;</c> surfacing module commands,
///   command forms, command extensions, views, answered hooks, and relevant gameplay commands
///   without unanswered hook noise or unrelated RPG clutter.
/// </summary>
public sealed class ContextHelpAndScopedSchemaTests
{
    private static readonly DomainRegistry BuiltIn = TalesDomains.Default;

    [Fact]
    public void PartyFree_Puzzle_Help_Is_Concise_While_HelpAll_Is_Complete_And_ScopedSchema_Is_Focused()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            {
              "format": 1,
              "id": "tiny-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Tiny Art",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Manifest("puz-rules", """
            {
              "format": 1,
              "id": "puz-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Puzzle Rules",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine("puz-rules", "vars.json"), """
            [
              { "type": "variable", "id": "moves", "value_type": "number", "initial": "0" }
            ]
            """);
        scratch.Manifest("puz-camp", """
            {
              "format": 1,
              "id": "puz-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Puzzle Camp",
              "requires": [
                { "id": "puz-rules", "version": ">=0.1.0" },
                { "id": "tiny-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/main.ts"],
                "state": { "pulses": 0 }
              }
            }
            """);
        scratch.Write(Path.Combine("puz-camp", "world.json"), """
            [
              {
                "type": "area",
                "id": "grid",
                "name": "Grid Room",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "objects": [
                  { "id": "lever", "name": "Lever", "kind": "switch", "at": [1, 0], "blocking": false, "movable": false }
                ]
              },
              {
                "type": "campaign",
                "id": "puz",
                "name": "Puzzle",
                "start": { "area": "grid", "entry": "start" }
              }
            ]
            """);
        scratch.Write(Path.Combine("puz-camp", "scripts", "main.ts"), """
            command("pulse", () => {
              say("pulsed");
            }, {
              usage: "pulse [power]",
              description: "Send a puzzle pulse.",
            });

            command("secret-debug", () => {
              say("hidden");
            }, {
              hidden: true,
              description: "Hidden internal command.",
            });

            addCommandForm("look", {
              syntax: "look board",
              description: "Survey the whole puzzle board.",
              decide: (words) => words.length === 2 && words[1] === "board" ? "take" : "pass",
              run: () => { say("board-surveyed"); },
            });

            extendCommand("look", {
              owner: "grid",
              decide: () => "pass",
              run: () => {},
            });

            project("summary", { reads: ["board"] }, (state, reads) => ({
              pulses: state.pulses,
              objects: reads.board?.objects?.length ?? 0,
            }));
            """);

        string campDir = Path.Combine(scratch.Root, "puz-camp");
        (int valCode, string valOut) = RunCli(scratch, "module", "validate", campDir, "--json");
        Assert.True(valCode == 0, valOut);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.True(set.IsValid);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, [], seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        // 1. Default `help` is concise and context-filtered.
        string help = string.Join("\n", runner.Execute("help", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("forward", help, StringComparison.Ordinal);
        Assert.Contains("look", help, StringComparison.Ordinal);
        Assert.Contains("status", help, StringComparison.Ordinal);
        Assert.Contains("pulse [power] (Send a puzzle pulse.)", help, StringComparison.Ordinal);
        Assert.Contains("look board (Survey the whole puzzle board.)", help, StringComparison.Ordinal);
        Assert.Contains("help all", help, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-debug", help, StringComparison.Ordinal);
        Assert.DoesNotContain("memorise", help, StringComparison.Ordinal);
        Assert.DoesNotContain("cast <member>", help, StringComparison.Ordinal);
        Assert.DoesNotContain("equip <member>", help, StringComparison.Ordinal);
        Assert.DoesNotContain("reclass", help, StringComparison.Ordinal);
        Assert.DoesNotContain("buy <n>", help, StringComparison.Ordinal);
        Assert.DoesNotContain("serve <service>", help, StringComparison.Ordinal);
        Assert.DoesNotContain("train <member>", help, StringComparison.Ordinal);
        Assert.DoesNotContain("deposit <place>", help, StringComparison.Ordinal);
        Assert.DoesNotContain("formation", help, StringComparison.Ordinal);
        Assert.DoesNotContain("ui-drop", help, StringComparison.Ordinal);

        // 2. `help all` lists every registered command plus module commands and forms.
        string helpAll = string.Join("\n", runner.Execute("help all", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("All commands:", helpAll, StringComparison.Ordinal);
        Assert.Contains("memorise", helpAll, StringComparison.Ordinal);
        Assert.Contains("equip <member>", helpAll, StringComparison.Ordinal);
        Assert.Contains("buy <n>", helpAll, StringComparison.Ordinal);
        Assert.Contains("pulse [power]", helpAll, StringComparison.Ordinal);
        Assert.Contains("look board", helpAll, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-debug", helpAll, StringComparison.Ordinal);

        // 3. `help look` still displays both built-in look and the added command form.
        string helpLook = string.Join("\n", runner.Execute("help look", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("look board", helpLook, StringComparison.Ordinal);
        Assert.Contains("Survey the whole puzzle board.", helpLook, StringComparison.Ordinal);

        // 4. Console `help` is also concise and context-filtered.
        string rulesPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "puz-rules"), scratch);
        string artPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "tiny-art"), scratch);
        string campPak = EngineContentTests.Pack(campDir, scratch);
        using (EngineTestHost host = EngineTestHost.Create())
        {
            host.Call(engine =>
            {
                GameSession session = new(new ModuleLibrary(
                    _ =>
                    [
                        ProductContentBundle.OpenContainer(engine.Content, rulesPak),
                        ProductContentBundle.OpenContainer(engine.Content, artPak),
                        ProductContentBundle.OpenContainer(engine.Content, campPak),
                    ],
                    domains: BuiltIn));
                session.Refresh();
                string bundle = Assert.Single(session.Campaigns).Bundle;
                using JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "1" }));
                GameCommands.Run(session, engine, open.RootElement);
                Assert.True(ConsoleCommands.TryTranslate(session, "help", out _, out string? consoleHelp));
                Assert.NotNull(consoleHelp);
                Assert.Contains("pulse [power]", consoleHelp!, StringComparison.Ordinal);
                Assert.Contains("look board", consoleHelp!, StringComparison.Ordinal);
                Assert.DoesNotContain("memorise", consoleHelp!, StringComparison.Ordinal);
                Assert.DoesNotContain("equip <member>", consoleHelp!, StringComparison.Ordinal);
                Assert.DoesNotContain("secret-debug", consoleHelp!, StringComparison.Ordinal);
            });
        }

        // 5. `tales schema --module` text is concise (no unanswered hook noise, no combat presentation) and surfaces commands/forms/extends/views + scoped def types, ops, and script primitives (R11989-2).
        (int schemaTextCode, string schemaText) = RunCli(scratch, "schema", "--module", campDir, "--modules", scratch.Root);
        Assert.True(schemaTextCode == 0, schemaText);
        Assert.DoesNotContain("(unanswered)", schemaText, StringComparison.Ordinal);
        Assert.DoesNotContain("combat presentation:", schemaText, StringComparison.Ordinal);
        Assert.Contains("puz-camp:pulse (Send a puzzle pulse.)", schemaText, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-debug", schemaText, StringComparison.Ordinal);
        Assert.Contains("look board [puz-camp] (Survey the whole puzzle board.)", schemaText, StringComparison.Ordinal);
        Assert.Contains("puz-camp:look", schemaText, StringComparison.Ordinal);
        Assert.Contains("puz-camp:summary (reads: board)", schemaText, StringComparison.Ordinal);
        Assert.Contains("def types", schemaText, StringComparison.Ordinal);
        Assert.Contains("operations", schemaText, StringComparison.Ordinal);
        Assert.Contains("slices", schemaText, StringComparison.Ordinal);

        // 6. `tales schema --module --json` carries structured commands, commandForms, commandExtensions, views, relevantCommands, definitionTypes, operations, and scriptPrimitives.
        (int schemaJsonCode, string schemaJson) = RunCli(scratch, "schema", "--module", campDir, "--modules", scratch.Root, "--json");
        Assert.True(schemaJsonCode == 0, schemaJson);
        using JsonDocument doc = JsonDocument.Parse(schemaJson);
        JsonElement root = doc.RootElement;
        Assert.Single(root.GetProperty("commands").EnumerateArray());
        Assert.Equal("pulse", root.GetProperty("commands")[0].GetProperty("verb").GetString());
        Assert.Single(root.GetProperty("commandForms").EnumerateArray());
        Assert.Equal("look board", root.GetProperty("commandForms")[0].GetProperty("syntax").GetString());
        Assert.Single(root.GetProperty("commandExtensions").EnumerateArray());
        Assert.Equal("look", root.GetProperty("commandExtensions")[0].GetProperty("verb").GetString());
        Assert.Single(root.GetProperty("views").EnumerateArray());
        Assert.Equal("summary", root.GetProperty("views")[0].GetProperty("name").GetString());
        List<string> relevant = root.GetProperty("relevantCommands").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Contains("look", relevant);
        Assert.Contains("forward", relevant);
        Assert.DoesNotContain("memorise", relevant);
        Assert.DoesNotContain("equip", relevant);
        Assert.DoesNotContain("buy", relevant);

        List<string> defTypes = root.GetProperty("definitionTypes").EnumerateArray().Select(e => e.GetProperty("name").GetString()!).ToList();
        Assert.Contains("area", defTypes);
        Assert.Contains("campaign", defTypes);
        Assert.Contains("event", defTypes);
        Assert.DoesNotContain("spell", defTypes);
        Assert.DoesNotContain("class", defTypes);
        Assert.DoesNotContain("combat", defTypes);

        List<string> ops = root.GetProperty("operations").EnumerateArray().Select(e => e.GetProperty("op").GetString()!).ToList();
        Assert.Contains("set_variable", ops);
        Assert.Contains("move_object", ops);
        // Every registered operation is listed: a grid campaign without voxels or place_mesh can still tween a prefab.
        Assert.Empty(TalesDomains.Default.ScriptOperations.Select(operation => operation.Shape.Name).Except(ops));
        Assert.Contains("tween_object", ops);

        JsonElement prims = root.GetProperty("scriptPrimitives");
        List<string> queries = prims.GetProperty("queries").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Contains("area_objects", queries);
        Assert.Contains("board_groups", queries);
        Assert.DoesNotContain("party", queries);
        Assert.DoesNotContain("shop_offers", queries);
        List<string> slices = prims.GetProperty("slices").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Contains("board", slices);
        Assert.DoesNotContain("shop", slices);
        Assert.DoesNotContain("party", slices);
    }

    [Fact]
    public void Classic_Rpg_Help_Filters_By_Active_Gate_And_Keeps_Expected_Rpg_Commands()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            {
              "format": 1,
              "id": "tiny-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Tiny Art",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Manifest("rpg-rules", """
            {
              "format": 1,
              "id": "rpg-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "RPG Rules",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine("rpg-rules", "core.json"), """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "track", "id": "mp", "name": "MP", "min": 0, "max": "10" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "mage", "name": "Mage", "levels": [{ "xp": 0, "hp": "6" }] },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "item", "id": "dagger", "name": "Dagger", "kind": "weapon", "cost": 10, "currency": "gold", "weight": 1 },
              {
                "type": "spell",
                "id": "spark",
                "name": "Spark",
                "lists": { "mage": 1 },
                "range": "self",
                "duration": "instant",
                "area": "1 creature",
                "casting_time": "1 action",
                "description": "A tiny restorative spark.",
                "cost": { "mp": "1" },
                "field": {
                  "target": "self",
                  "operations": [{ "op": "heal", "track": "hp", "amount": "1" }]
                }
              }
            ]
            """);
        scratch.Manifest("rpg-camp", """
            {
              "format": 1,
              "id": "rpg-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "RPG Camp",
              "requires": [
                { "id": "rpg-rules", "version": ">=0.1.0" },
                { "id": "tiny-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/shop.ts"]
              }
            }
            """);
        scratch.Write(Path.Combine("rpg-camp", "world.json"), """
            [
              {
                "type": "npc",
                "id": "ada",
                "character": {
                  "name": "Ada",
                  "creation": "rpg-rules:std",
                  "race": "rpg-rules:human",
                  "levels": [{ "class": "rpg-rules:mage", "gain": 6 }],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 6, "max": 6 }, "mp": { "current": 5, "max": 10 } },
                  "balances": { "gold": 50 },
                  "equipment": [],
                  "spells": ["rpg-rules:spark"],
                  "conditions": []
                }
              },
              {
                "type": "npc",
                "id": "brom",
                "character": {
                  "name": "Brom",
                  "creation": "rpg-rules:std",
                  "race": "rpg-rules:human",
                  "levels": [{ "class": "rpg-rules:mage", "gain": 6 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 6, "max": 6 }, "mp": { "current": 5, "max": 10 } },
                  "balances": { "gold": 50 },
                  "equipment": [],
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "event",
                "id": "market",
                "kind": "shop",
                "text": "Welcome to the market.",
                "items": [{ "item": "rpg-rules:dagger" }]
              },
              {
                "type": "area",
                "id": "town",
                "name": "Town Square",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "cells": [
                  { "at": [1, 0], "event": "market" }
                ]
              },
              {
                "type": "campaign",
                "id": "rpg",
                "name": "Classic RPG",
                "party": { "min": 1, "max": 4 },
                "starting_party": ["ada", "brom"],
                "start": { "area": "town", "entry": "start" }
              }
            ]
            """);
        scratch.Write(Path.Combine("rpg-camp", "scripts", "shop.ts"), """
            addCommandForm("buy", {
              gate: "shop",
              syntax: "buy <item-name>",
              description: "Buy an item by its name.",
              decide: (words) => words.length >= 2 && isNaN(Number(words[1])) ? "take" : "pass",
              run: () => { say("bought-by-name"); },
            });

            addCommandForm("look", {
              gate: "any",
              syntax: "look around",
              description: "Survey surroundings in any context.",
              decide: (words) => words.length === 2 && words[1] === "around" ? "take" : "pass",
              run: () => { say("looked-around"); },
            });
            """);

        string campDir = Path.Combine(scratch.Root, "rpg-camp");
        (int valCode, string valOut) = RunCli(scratch, "module", "validate", campDir, "--json");
        Assert.True(valCode == 0, valOut);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.True(set.IsValid);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        // 1. Exploration help includes classic RPG commands (equip, cast, reorder, forward), interact (for cells), gate:"any" form, and omits closed-gate shop/temple verbs.
        string exploreHelp = string.Join("\n", runner.Execute("help", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("forward", exploreHelp, StringComparison.Ordinal);
        Assert.Contains("interact <direction>", exploreHelp, StringComparison.Ordinal);
        Assert.Contains("equip <member>", exploreHelp, StringComparison.Ordinal);
        Assert.Contains("cast <member>", exploreHelp, StringComparison.Ordinal);
        Assert.Contains("reorder", exploreHelp, StringComparison.Ordinal);
        Assert.Contains("look around (Survey surroundings in any context.)", exploreHelp, StringComparison.Ordinal);
        Assert.DoesNotContain("buy <n>", exploreHelp, StringComparison.Ordinal);
        Assert.DoesNotContain("buy <item-name>", exploreHelp, StringComparison.Ordinal);
        Assert.DoesNotContain("serve <service>", exploreHelp, StringComparison.Ordinal);

        // 2. Step into the shop gate: help filters to shop verbs + shop-gated addCommandForm (and gate:"any" does not leak non-shop verb unless admitted by gate)!
        runner.Execute("east", DeterministicRandom.Shared);
        string shopHelp = string.Join("\n", runner.Execute("help", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("buy <n>", shopHelp, StringComparison.Ordinal);
        Assert.Contains("sell <n>", shopHelp, StringComparison.Ordinal);
        Assert.Contains("leave", shopHelp, StringComparison.Ordinal);
        Assert.Contains("buy <item-name> (Buy an item by its name.)", shopHelp, StringComparison.Ordinal);
        Assert.DoesNotContain("forward", shopHelp, StringComparison.Ordinal);
        Assert.DoesNotContain("cast <member>", shopHelp, StringComparison.Ordinal);

        // 3. `help all` from exploration still reveals shop-gated form with [shop] marker and gate:"any" form.
        runner.Execute("leave", DeterministicRandom.Shared);
        string helpAll = string.Join("\n", runner.Execute("help all", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("buy <item-name> [shop] (Buy an item by its name.)", helpAll, StringComparison.Ordinal);
        Assert.Contains("look around [any] (Survey surroundings in any context.)", helpAll, StringComparison.Ordinal);
    }

    [Fact]
    public void Review_R11989_1_2_3_4_GateAny_TravelService_DirectAsk_And_HostedPassLead()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            {
              "format": 1,
              "id": "tiny-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Tiny Art",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine("tiny-art", "assets.json"), """
            [
              {
                "type": "asset",
                "id": "npc_fig",
                "media": "sheet",
                "file": "npc.png",
                "frame_size": [16, 16],
                "faces": "right",
                "height": 1.0
              }
            ]
            """);
        // Write a tiny valid 16x16 RGBA PNG via Test helper.
        using (var raw = new MemoryStream())
        {
            for (int y = 0; y < 16; y++)
            {
                raw.WriteByte(0);
                for (int x = 0; x < 16; x++)
                {
                    raw.Write([120, 120, 180, 255]);
                }
            }

            using var comp = new MemoryStream();
            using (var zlib = new System.IO.Compression.ZLibStream(comp, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            {
                raw.Position = 0;
                raw.CopyTo(zlib);
            }

            static void Chunk(Stream dst, string type, byte[] data)
            {
                byte[] tb = System.Text.Encoding.ASCII.GetBytes(type);
                dst.Write([(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length]);
                dst.Write(tb);
                dst.Write(data);
                uint crc = 0xFFFFFFFFu;
                foreach (byte b in tb.Concat(data))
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

            using var png = new MemoryStream();
            png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
            Chunk(png, "IHDR", [0, 0, 0, 16, 0, 0, 0, 16, 8, 6, 0, 0, 0]);
            Chunk(png, "IDAT", comp.ToArray());
            Chunk(png, "IEND", []);
            File.WriteAllBytes(Path.Combine(scratch.Root, "tiny-art", "npc.png"), png.ToArray());
        }

        scratch.Manifest("port-rules", """
            {
              "format": 1,
              "id": "port-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Port Rules",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine("port-rules", "core.json"), """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "item", "id": "ticket", "name": "Ticket", "kind": "gear", "cost": 5, "currency": "gold", "weight": 1 }
            ]
            """);
        scratch.Manifest("port-camp", """
            {
              "format": 1,
              "id": "port-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Port Camp",
              "requires": [
                { "id": "port-rules", "version": ">=0.1.0" },
                { "id": "tiny-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/port.ts"]
              }
            }
            """);
        scratch.Write(Path.Combine("port-camp", "world.json"), """
            [
              {
                "type": "event",
                "id": "harbor_ferry",
                "kind": "travel_service",
                "text": "The harbor ferry awaits.",
                "routes": [
                  { "id": "isle", "label": "Mist Isle", "area": "isle", "entry": "dock", "cost": 5, "currency": "port-rules:gold", "days": 1 }
                ]
              },
              {
                "type": "event",
                "id": "healer_talk",
                "kind": "ask",
                "speaker": "Healer",
                "text": "How may I help?",
                "topics": [
                  { "keywords": ["rumors"], "text": "Ships leave at dawn." }
                ]
              },
              {
                "type": "area",
                "id": "dock",
                "name": "Harbor Dock",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "cells": [
                  { "at": [1, 0], "event": "harbor_ferry" }
                ],
                "actors": [
                  { "id": "healer", "name": "Healer", "at": [0, 0], "sprite": "tiny-art:npc_fig", "movement": "still", "event": "healer_talk" }
                ]
              },
              {
                "type": "area",
                "id": "isle",
                "name": "Mist Isle",
                "map": [
                  "+--+",
                  "|  |",
                  "+--+"
                ],
                "entries": { "dock": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "port",
                "name": "Port Campaign",
                "start": { "area": "dock", "entry": "start" }
              }
            ]
            """);
        scratch.Write(Path.Combine("port-camp", "scripts", "port.ts"), """
            addCommandForm("board", {
              gate: "any",
              syntax: "board fast",
              description: "Board the express ferry.",
              decide: (words) => words.length === 2 && words[1] === "fast" ? "take" : "pass",
              run: () => { say("express-boarded"); },
            });

            addCommandForm("look", {
              gate: "any",
              syntax: "look around",
              description: "Survey surroundings.",
              decide: (words) => words.length === 2 && words[1] === "around" ? "take" : "pass",
              run: () => { say("looked-around"); },
            });
            """);

        string campDir = Path.Combine(scratch.Root, "port-camp");
        (int valCode, string valOut) = RunCli(scratch, "module", "validate", campDir, "--json");
        Assert.True(valCode == 0, valOut);

        // R11989-2: travel_service exposes `board` in scoped schema relevantCommands!
        (int schemaCode, string schemaJson) = RunCli(scratch, "schema", "--module", campDir, "--modules", scratch.Root, "--json");
        Assert.True(schemaCode == 0, schemaJson);
        using (JsonDocument doc = JsonDocument.Parse(schemaJson))
        {
            List<string> rel = doc.RootElement.GetProperty("relevantCommands").EnumerateArray().Select(e => e.GetString()!).ToList();
            Assert.Contains("board", rel);
        }

        // R11989-1 & R11989-3: exploration help shows `interact <direction>`, direct `ask <npc> about <topic>` (without bare `ask <topic>`), AND gate:"any" `board fast`.
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, [], seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        string exploreHelp = string.Join("\n", runner.Execute("help", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("interact <direction>", exploreHelp, StringComparison.Ordinal);
        Assert.Contains("ask <npc> about <topic>", exploreHelp, StringComparison.Ordinal);
        Assert.DoesNotContain("ask <topic>", exploreHelp, StringComparison.Ordinal);
        Assert.Contains("board fast (Board the express ferry.)", exploreHelp, StringComparison.Ordinal);

        // Enter travel_service gate: gate admits `board`, so gate:"any" `board fast` MUST appear in gate help, while `look around` does NOT!
        runner.Execute("east", DeterministicRandom.Shared);
        string gateHelp = string.Join("\n", runner.Execute("help", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("board <n|id>", gateHelp, StringComparison.Ordinal);
        Assert.Contains("board fast (Board the express ferry.)", gateHelp, StringComparison.Ordinal);
        Assert.DoesNotContain("look around", gateHelp, StringComparison.Ordinal);
        runner.Execute("leave", DeterministicRandom.Shared);

        // R11989-6: Open PendingAsk modal via `talk healer` -> modal help omits `look around` (only exact 1-word `look` is allowed in modal gates), while `help all` still lists it.
        runner.Execute("west", DeterministicRandom.Shared);
        runner.Execute("talk healer", DeterministicRandom.Shared);
        string askHelp = string.Join("\n", runner.Execute("help", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("ask <topic>", askHelp, StringComparison.Ordinal);
        Assert.DoesNotContain("look around", askHelp, StringComparison.Ordinal);
        string askHelpAll = string.Join("\n", runner.Execute("help all", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("look around [any]", askHelpAll, StringComparison.Ordinal);
        runner.Execute("bye", DeterministicRandom.Shared);

        // R11989-5: Voxel campaign with no place_mesh (`modules/wizardry-delve`) discovers `tween_object` in scoped schema operations.
        string repoModules = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "modules"));
        string wizDelve = Path.Combine(repoModules, "wizardry-delve");
        if (Directory.Exists(wizDelve))
        {
            (int wizCode, string wizJson) = RunCli(scratch, "schema", "--module", wizDelve, "--modules", repoModules, "--json");
            Assert.True(wizCode == 0, wizJson);
            using JsonDocument wizDoc = JsonDocument.Parse(wizJson);
            List<string> wizOps = wizDoc.RootElement.GetProperty("operations").EnumerateArray().Select(e => e.GetProperty("op").GetString()!).ToList();
            Assert.Contains("tween_object", wizOps);
            Assert.DoesNotContain("set_mesh_part", wizOps);
        }

        // R11989-4: Console `help all` and `help pass-lead` expose `pass-lead` cleanly.
        string rulesPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "port-rules"), scratch);
        string artPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "tiny-art"), scratch);
        string campPak = EngineContentTests.Pack(campDir, scratch);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = new(new ModuleLibrary(
                _ =>
                [
                    ProductContentBundle.OpenContainer(engine.Content, rulesPak),
                    ProductContentBundle.OpenContainer(engine.Content, artPak),
                    ProductContentBundle.OpenContainer(engine.Content, campPak),
                ],
                domains: BuiltIn));
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;
            using JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "1" }));
            GameCommands.Run(session, engine, open.RootElement);

            Assert.True(ConsoleCommands.TryTranslate(session, "help all", out _, out string? consoleHelpAll));
            Assert.NotNull(consoleHelpAll);
            Assert.Contains("pass-lead <seat>", consoleHelpAll!, StringComparison.Ordinal);

            Assert.True(ConsoleCommands.TryTranslate(session, "help pass-lead", out _, out string? passLeadHelp));
            Assert.NotNull(passLeadHelp);
            Assert.Contains("Usage: pass-lead", passLeadHelp!, StringComparison.Ordinal);

            // An open travel service holds the party like any other place, and the projection says so (#12083).
            Assert.True(new TalesDebugModule(session, engine, () => { }).Start(session.Campaigns[0].Id, "1").Succeeded);
            JsonObject exploring = SessionProjection.Build(session);
            Assert.False(exploring["busy"]!.GetValue<bool>());
            Assert.Null(exploring["openPlace"]);
            session.Execute(engine, "east");
            JsonObject docked = SessionProjection.Build(session);
            Assert.True(docked["busy"]!.GetValue<bool>());
            Assert.Equal("travel_service", docked["openPlace"]!.GetValue<string>());
            Assert.NotNull(docked["slices"]!["travel_service"]);
        });
    }
}
