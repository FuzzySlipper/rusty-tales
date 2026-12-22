using RustyTales.Core.Domains;
using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Regression tests for the blind solo-playthrough polish sweep:
/// overhead <see cref="PlayerTerrainMap"/> + fog filtering, <c>inspect</c> passability
/// reporting on tilemaps, <see cref="GameSession.Open"/> matching installed <c>.rpak</c>
/// campaigns by ID, batch <c>buy &lt;n&gt; &lt;qty&gt;</c>, shorthand <c>mix</c>, and <c>auto all</c>.
/// </summary>
public sealed class SoloPlayPolishTests
{
    [Fact]
    public void OverheadTerrainMapShowsRevealedGlyphsLegendAndInspectReportsImpassableTerrain()
    {
        using TempModules scratch = new();
        List<string> containers = new[] { "classic", "placeholder-art", "ultima-vale" }
            .Select(id => EngineContentTests.Pack(Path.Combine(Rules.RepositoryRoot, "modules", id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("ultima-vale", "7").Succeeded);

            CampaignRunner runner = session.Runner!;
            CampaignState state = runner.State;
            RuleSet rules = session.Set!.Rules!;

            PlayerTerrainMap? terrain = runner.Lighting.RenderPlayerTerrainMap();
            Assert.NotNull(terrain);
            Assert.Equal('@', terrain!.Rows[state.Y][state.X]);
            Assert.Contains("@", terrain.Legend.Keys);
            Assert.Contains(terrain.Legend.Values, label => label.Contains("(blocked)", StringComparison.Ordinal));

            // SessionProjection & tales.observe summary both expose terrainMap cleanly.
            using (JsonDocument obs = JsonDocument.Parse(debug.Observe("summary").Message))
            {
                JsonElement tm = obs.RootElement.GetProperty("terrainMap");
                Assert.Equal(terrain.Width, tm.GetProperty("width").GetInt32());
                Assert.Equal(terrain.Height, tm.GetProperty("height").GetInt32());
                Assert.Equal(terrain.Height, tm.GetProperty("rows").GetArrayLength());
                Assert.True(tm.GetProperty("legend").TryGetProperty("@", out _));
            }

            // `play map` renders the coordinate-ruled terrain map + legend for overhead tilemap areas.
            TextFact mapOut = Assert.Single(runner.Execute("map", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("Legend:", mapOut.Text, StringComparison.Ordinal);

            // Find one visible impassable tile and one visible passable tile to verify `inspect` wording.
            ResolvedTilemap tilemap = rules.AreaTilemaps[state.Area];
            AreaMapVisibility vis = runner.Lighting.EvaluateMapVisibility(state.Area);
            (int X, int Y)? blockedCell = null;
            (int X, int Y)? openCell = null;
            for (int y = 0; y < tilemap.Height; y++)
            {
                for (int x = 0; x < tilemap.Width; x++)
                {
                    if ((x == state.X && y == state.Y) || !vis.IsVisible(x, y))
                    {
                        continue;
                    }

                    if (runner.Actors.At(state.Area, x, y).Count > 0)
                    {
                        continue;
                    }

                    bool passable = tilemap.Layers.All(layer =>
                    {
                        ResolvedTile t = layer.At(x, y);
                        return t.Frame < 0 || tilemap.Tileset.Tiles[t.Glyph].Passable;
                    });
                    if (!passable && blockedCell is null)
                    {
                        blockedCell = (x, y);
                    }
                    else if (passable && openCell is null)
                    {
                        openCell = (x, y);
                    }
                }
            }

            Assert.NotNull(blockedCell);
            TextFact blockedInspect = Assert.Single(runner.Execute($"inspect {blockedCell!.Value.X} {blockedCell.Value.Y}", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("(impassable)", blockedInspect.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("visible and clear", blockedInspect.Text, StringComparison.Ordinal);

            Assert.NotNull(openCell);
            TextFact clearInspect = Assert.Single(runner.Execute($"inspect {openCell!.Value.X} {openCell.Value.Y}", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("visible and clear (", clearInspect.Text, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void GameSessionOpenMatchesInstalledContainerCampaignByShortId()
    {
        using TempModules scratch = new();
        List<string> containers = new[] { "classic", "placeholder-art", "sample-crypt" }
            .Select(id => EngineContentTests.Pack(Path.Combine(Rules.RepositoryRoot, "modules", id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();

            CampaignChoice offered = Assert.Single(session.Campaigns);
            Assert.Equal("sample-crypt", offered.Id);
            Assert.NotEqual(offered.Id, offered.Bundle); // Container bundle is a full .rpak path.

            // Opening by short ID succeeds even though Bundle is an .rpak file path.
            session.Open("sample-crypt", 7);
            Assert.Equal(Screen.Party, session.Screen);
            Assert.NotNull(session.Campaign);
        });
    }

    [Fact]
    public void BatchBuyAndShorthandMixAndAutoAllWorkCleanly()
    {
        using TempModules scratch = new();
        string moduleDir = Path.Combine(scratch.Root, "shop-mix-probe");
        Directory.CreateDirectory(moduleDir);
        File.WriteAllText(Path.Combine(moduleDir, "module.json"), """
            {
              "format": 1,
              "id": "shop-mix-probe",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Shop Mix Probe",
              "provenance": "Test fixture.",
              "requires": [
                { "id": "classic", "version": "^0.1.0" },
                { "id": "placeholder-art", "version": "^0.1.0" }
              ]
            }
            """);
        File.WriteAllText(Path.Combine(moduleDir, "defs.json"), """
            [
              { "type": "item", "id": "ash", "name": "Ash", "kind": "gear", "cost": 2, "currency": "classic:gold", "weight": 0.1 },
              { "type": "item", "id": "glow_vial", "name": "Glow Vial", "kind": "gear", "cost": 5, "currency": "classic:gold", "weight": 0.1 },
              { "type": "item", "id": "quest_rune", "name": "Quest Rune", "kind": "gear", "cost": 0, "currency": "classic:gold", "weight": 0.1 },
              {
                "type": "recipe",
                "id": "mix_light",
                "name": "Mix Light",
                "inputs": [{ "item": "ash", "count": 1 }],
                "outputs": [{ "item": "glow_vial", "count": 1 }]
              },
              {
                "type": "event",
                "id": "open_shop",
                "kind": "shop",
                "text": "Ash merchant.",
                "items": [{ "item": "ash" }]
              },
              {
                "type": "area",
                "id": "room",
                "name": "Market",
                "map": [
                  "+--+--+",
                  "|  |  |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "npc",
                "id": "aria",
                "character": {
                  "name": "Aria",
                  "race": "classic:human",
                  "creation": "classic:standard",
                  "levels": [{ "class": "classic:fighter", "gain": 8 }],
                  "experience": 0,
                  "class_experience": { "classic:fighter": 0 },
                  "attributes": { "str": 14, "dex": 12, "con": 12, "int": 10, "wis": 10, "cha": 10 },
                  "tracks": {
                    "hit_points": { "current": 8, "max": 8 },
                    "spells_1": { "current": 0 },
                    "spells_2": { "current": 0 },
                    "spells_3": { "current": 0 },
                    "spells_4": { "current": 0 },
                    "spells_5": { "current": 0 }
                  },
                  "balances": { "gold": 10 },
                  "equipment": [],
                  "pack": [{ "item": "quest_rune" }],
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Shop Mix Probe",
                "intro": "open_shop",
                "start": { "area": "room", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["aria"],
                "inventory": { "shared": true, "spaces": 16, "columns": 4 }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(
            moduleDir,
            [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.Message)));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        List<RustyTales.Core.Characters.Character> party = CampaignRunner.StartingParty(rules, campaign)!;
        RustyTales.Core.Characters.Character hero = Assert.Single(party);
        CampaignState state = CampaignRunner.NewState(rules, campaign, party, 1UL);
        hero = state.Party[0];
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        while (runner.Choices.Options().Count > 0)
        {
            runner.Execute("choose 1", DeterministicRandom.Shared);
        }

        // Zero-cost quest item is marked unsellable and refused if `sell 1` is attempted.
        RefusedFact unsellable = Assert.Single(runner.Execute("sell 1", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("cannot be sold", unsellable.Reason, StringComparison.OrdinalIgnoreCase);

        // Batch `buy 1 3` buys 3 Ash in one command and emits ShopFact once at the end.
        IReadOnlyList<PlayFact> bought = runner.Execute("buy 1 3", DeterministicRandom.Shared);
        Assert.Equal(3, bought.OfType<TradeFact>().Count());
        Assert.Single(bought.OfType<ShopFact>());
        Assert.Equal(4m, hero.Balances["gold"]);

        runner.Execute("leave", DeterministicRandom.Shared);

        // `view Aria` returns a member sheet summary when no perception view event is active.
        TextFact sheet = Assert.Single(runner.Execute("view Aria", DeterministicRandom.Shared).OfType<TextFact>());
        Assert.Contains("#1 Aria", sheet.Text, StringComparison.Ordinal);
        Assert.Contains("Fighter 1", sheet.Text, StringComparison.Ordinal);

        // `ask` outside a conversation includes an actionable `talk` hint.
        RefusedFact askRefusal = Assert.Single(runner.Execute("ask name", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("talk <name|dir>", askRefusal.Reason, StringComparison.Ordinal);

        // Shorthand `mix light` resolves to `mix_light`.
        IReadOnlyList<PlayFact> mixed1 = runner.Execute("mix light", DeterministicRandom.Shared);
        Assert.Single(mixed1.OfType<CraftFact>(), f => f.Succeeded);

        // Named-member `mix Aria light` resolves Aria + `mix_light`.
        IReadOnlyList<PlayFact> mixed2 = runner.Execute("mix Aria light", DeterministicRandom.Shared);
        Assert.Single(mixed2.OfType<CraftFact>(), f => f.Succeeded);

        // `auto all` / `manual all` in combat console translates to whole-side `combat-mode`,
        // numeric `save 1` / `load 2` normalize to `slot-1` / `slot-2`, and
        // `load <module:id>` is a play command a domain may take.
        using TempModules gameScratch = new();
        List<string> containers = new[] { "classic", "placeholder-art", "sample-crypt" }
            .Select(id => EngineContentTests.Pack(Path.Combine(Rules.RepositoryRoot, "modules", id), gameScratch))
            .ToList();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("sample-crypt", "3").Succeeded);

            Assert.True(ConsoleCommands.TryTranslate(session, "save 1", out var savePayload, out _));
            Assert.Equal("slot-1", (string?)savePayload!["slot"]);
            Assert.True(ConsoleCommands.TryTranslate(session, "load 2", out var loadPayload, out _));
            Assert.Equal("slot-2", (string?)loadPayload!["slot"]);
            Assert.True(ConsoleCommands.TryTranslate(session, "load volley:musket", out var domainPayload, out _));
            Assert.Equal("play", (string?)domainPayload!["action"]);
            Assert.Equal("load volley:musket", (string?)domainPayload["command"]);

            Assert.True(ConsoleCommands.TryTranslate(session, "spells", out var spellsListPayload, out _));
            Assert.Equal("play", (string?)spellsListPayload!["action"]);
            Assert.Equal("spells", (string?)spellsListPayload["command"]);
            Assert.True(ConsoleCommands.TryTranslate(session, "spells 1", out var spellsMemberPayload, out _));
            Assert.Equal("play", (string?)spellsMemberPayload!["action"]);
            Assert.Equal("spells 1", (string?)spellsMemberPayload["command"]);
            Assert.True(ConsoleCommands.TryTranslate(session, "memorise", out var memListPayload, out _));
            Assert.Equal("play", (string?)memListPayload!["action"]);
            Assert.Equal("memorise", (string?)memListPayload["command"]);
            Assert.True(ConsoleCommands.TryTranslate(session, "memorize", out var memUsPayload, out _));
            Assert.Equal("play", (string?)memUsPayload!["action"]);
            Assert.Equal("memorise", (string?)memUsPayload["command"]);

            Assert.True(debug.Event("guards").Succeeded);
            Assert.True(ConsoleCommands.TryTranslate(session, "auto all", out var payload, out _));
            Assert.Equal("combat-mode", (string?)payload!["action"]);
            Assert.Equal("auto", (string?)payload["mode"]);
        });
    }
}
