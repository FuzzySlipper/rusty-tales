using System.Text.Json;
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

    private static (int Code, string Output) RunCli(TempModules scratch, params string[] args)
    {
        using StringWriter output = new();
        int code = TalesCli.Run(args, output, scratch.Root, BuiltIn);
        return (code, output.ToString());
    }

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

        // 5. `tales schema --module` text is concise (no unanswered hook noise, no combat presentation) and surfaces commands/forms/extends/views.
        (int schemaTextCode, string schemaText) = RunCli(scratch, "schema", "--module", campDir, "--modules", scratch.Root);
        Assert.True(schemaTextCode == 0, schemaText);
        Assert.DoesNotContain("(unanswered)", schemaText, StringComparison.Ordinal);
        Assert.DoesNotContain("combat presentation:", schemaText, StringComparison.Ordinal);
        Assert.Contains("puz-camp:pulse (Send a puzzle pulse.)", schemaText, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-debug", schemaText, StringComparison.Ordinal);
        Assert.Contains("look board [puz-camp] (Survey the whole puzzle board.)", schemaText, StringComparison.Ordinal);
        Assert.Contains("puz-camp:look", schemaText, StringComparison.Ordinal);
        Assert.Contains("puz-camp:summary (reads: board)", schemaText, StringComparison.Ordinal);

        // 6. `tales schema --module --json` carries structured commands, commandForms, commandExtensions, views, and relevantCommands.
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

        // 1. Exploration help includes classic RPG commands (equip, cast, reorder, forward) and omits closed-gate shop/temple verbs.
        string exploreHelp = string.Join("\n", runner.Execute("help", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("forward", exploreHelp, StringComparison.Ordinal);
        Assert.Contains("equip <member>", exploreHelp, StringComparison.Ordinal);
        Assert.Contains("cast <member>", exploreHelp, StringComparison.Ordinal);
        Assert.Contains("reorder", exploreHelp, StringComparison.Ordinal);
        Assert.DoesNotContain("buy <n>", exploreHelp, StringComparison.Ordinal);
        Assert.DoesNotContain("buy <item-name>", exploreHelp, StringComparison.Ordinal);
        Assert.DoesNotContain("serve <service>", exploreHelp, StringComparison.Ordinal);

        // 2. Step into the shop gate: help filters to shop verbs + shop-gated addCommandForm!
        runner.Execute("east", DeterministicRandom.Shared);
        string shopHelp = string.Join("\n", runner.Execute("help", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("buy <n>", shopHelp, StringComparison.Ordinal);
        Assert.Contains("sell <n>", shopHelp, StringComparison.Ordinal);
        Assert.Contains("leave", shopHelp, StringComparison.Ordinal);
        Assert.Contains("buy <item-name> (Buy an item by its name.)", shopHelp, StringComparison.Ordinal);
        Assert.DoesNotContain("forward", shopHelp, StringComparison.Ordinal);
        Assert.DoesNotContain("cast <member>", shopHelp, StringComparison.Ordinal);

        // 3. `help all` from exploration still reveals shop-gated form with [shop] marker.
        runner.Execute("leave", DeterministicRandom.Shared);
        string helpAll = string.Join("\n", runner.Execute("help all", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("buy <item-name> [shop] (Buy an item by its name.)", helpAll, StringComparison.Ordinal);
    }
}
