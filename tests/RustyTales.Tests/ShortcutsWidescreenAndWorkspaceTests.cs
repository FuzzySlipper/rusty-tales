using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Bake;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Generation;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Coverage for:
/// - Modules-only <c>tales.json</c> fallback in <see cref="Baking"/> and <see cref="Workspace.WithInferredAuthoring"/>.
/// - #11721: Directional one-way return shortcuts (<c>step: "shortcut"</c>), <c>connect</c> loop edges/door fields,
///   <c>gen.one_way_doors</c>/<c>gen.secret_doors</c>, and directional reachability in <c>separated_by_locked_door</c>.
/// - #11722: <c>skin.layout: "widescreen_bar"</c> preset, <c>panel.dock: "bottom_hotbar"</c>, and static/dynamic
///   action <c>icon</c>/<c>tip</c> tiles in <see cref="SessionProjection"/>.
/// </summary>
public sealed class ShortcutsWidescreenAndWorkspaceTests
{
    [Fact]
    public void ModulesOnlyWorkspace_SkipsNativeBaking_AndInfersLocalAuthoringModules()
    {
        using TempModules scratch = new();
        string wsRoot = Path.Combine(scratch.Root, "classic-ws");
        string modDir = Path.Combine(wsRoot, "modules", "demo-art");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(wsRoot, "tales.json"), """
            {
              "modules": ["modules", "../external-modules"]
            }
            """);
        File.WriteAllText(Path.Combine(modDir, "module.json"), """
            {
              "id": "demo-art",
              "name": "Demo Art",
              "version": "0.1.0",
              "kind": "assets",
              "licence": "CC0-1.0",
              "requires": []
            }
            """);

        // 1. Baking skips modules-only workspaces cleanly instead of failing with bake.no-authoring.
        List<ModuleDiagnostic> bakeProblems = [];
        List<BakedModule> baked = Baking.Find([wsRoot], bakeProblems);
        Assert.Empty(bakeProblems);
        Assert.Empty(baked);

        // 2. WithInferredAuthoring discovers local modules/ subdirs and excludes external ../ paths.
        List<ModuleDiagnostic> wsProblems = [];
        Workspace? ws = Workspace.Find(wsRoot, wsProblems);
        Assert.NotNull(ws);
        Assert.Empty(wsProblems);
        Assert.Null(ws!.Authoring);

        Workspace? inferred = ws.WithInferredAuthoring();
        Assert.NotNull(inferred);
        Assert.NotNull(inferred!.Authoring);
        string single = Assert.Single(inferred.Authoring!.ModuleDirectories);
        Assert.Equal(Path.GetFullPath(modDir), Path.GetFullPath(single));
    }

    [Fact]
    public void GeneratorShortcut_OneWayReturnLatch_PreservesSeparatedByLockedDoor_AndBlocksReverseInPlay()
    {
        using TempModules scratch = new();
        string artDir = scratch.Module("ow-art", "assets");
        string rulesDir = scratch.Module("ow-rules", "ruleset");
        string campDir = scratch.Module("ow-camp", "campaign", requires: """{ "id": "ow-rules", "version": "^0.1.0" }, { "id": "ow-art", "version": "^0.1.0" }""");

        scratch.Write("ow-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "item", "id": "brass_key", "name": "Brass Key", "kind": "key", "cost": 0, "currency": "gold", "weight": 0 },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "scout", "name": "Scout", "levels": [{ "xp": 0, "hp": "20" }] },
              {
                "type": "action",
                "id": "strike",
                "name": "Strike",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [{ "op": "damage", "track": "hp", "amount": "4" }]
              },
              {
                "type": "combat",
                "id": "skirmish",
                "name": "Skirmish",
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

        scratch.Write("ow-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Rifleman",
                  "creation": "ow-rules:standard",
                  "levels": [{ "class": "ow-rules:scout", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gold": 0 },
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "generator",
                "id": "vault_floor",
                "name": "Vault Floor",
                "size": [15, 11],
                "terrain": {
                  "rock": { "glyph": "#", "solid": true },
                  "floor": { "glyph": ".", "solid": false }
                },
                "layers": [
                  { "id": "base", "step": "fill", "terrain": "rock" },
                  { "id": "rooms", "step": "rooms", "count": "4", "width": [3, 4], "height": [3, 4], "terrain": "floor", "spacing": 1, "feature": "room" },
                  {
                    "id": "halls",
                    "step": "connect",
                    "terrain": "floor",
                    "doors": 1,
                    "door_fields": { "locked": true, "key": "ow-rules:brass_key" }
                  },
                  { "id": "entry_pt", "step": "place", "feature": "entry", "count": 1, "where": "cell.is.floor and cell.region > 0" },
                  { "id": "exit_pt", "step": "place", "feature": "exit", "count": 1, "pick": "best", "weight": "cell.distance.entry", "where": "cell.is.floor and cell.region > 0" },
                  {
                    "id": "return_latch",
                    "step": "shortcut",
                    "from": "exit",
                    "to": "entry",
                    "terrain": "floor",
                    "edge": "one_way"
                  }
                ],
                "require": [
                  { "separated_by_locked_door": ["entry", "exit"] },
                  { "holds": "gen.one_way_doors >= 1" }
                ],
                "emit": {
                  "view": "first_person",
                  "id": "vault_floor_area",
                  "entries": { "start": "entry" }
                }
              },
              {
                "type": "area",
                "id": "vault_floor_area",
                "name": "Vault Floor",
                "generate": { "generator": "vault_floor", "seed": 42 }
              },
              {
                "type": "campaign",
                "id": "ow_camp",
                "name": "One-Way Camp",
                "start": { "area": "vault_floor_area", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(loaded.IsValid, string.Join(Environment.NewLine, loaded.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = loaded.Rules!;
        Definition area = rules.Find(DefinitionTypes.Area, "vault_floor_area", out _)!;
        AreaMap map = AreaMap.Parse(area.Json.GetProperty("map").EnumerateArray().Select(r => r.GetString()!).ToList(), [])!;

        // Find the emitted directional one-way edge in the generated AreaMap!
        (int X, int Y, Facing Dir)? foundOneWay = null;
        for (int y = 0; y < map.Height && foundOneWay is null; y++)
        {
            for (int x = 0; x < map.Width && foundOneWay is null; x++)
            {
                foreach (Facing facing in new[] { Facing.North, Facing.East, Facing.South, Facing.West })
                {
                    Edge edge = map.EdgeOf(x, y, facing);
                    if (AreaMap.IsOneWay(edge) && AreaMap.EffectiveEdge(edge, facing) == Edge.Door)
                    {
                        foundOneWay = (x, y, facing);
                        break;
                    }
                }
            }
        }

        Assert.NotNull(foundOneWay);
        (int fromX, int fromY, Facing passDir) = foundOneWay!.Value;
        (int dx, int dy) = Facings.Step(passDir);
        int toX = fromX + dx;
        int toY = fromY + dy;

        // Play test: stepping from `from` -> `to` through the one-way latch SUCCEEDS; stepping back `to` -> `from` is REFUSED!
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Place party on the passable (`from`) side facing the one-way latch -> forward succeeds.
        state.X = fromX;
        state.Y = fromY;
        state.Facing = passDir;
        IReadOnlyList<PlayFact> forwardFacts = runner.Execute("forward", DeterministicRandom.Shared);
        Assert.DoesNotContain(forwardFacts, f => f is RefusedFact);
        Assert.Equal(toX, state.X);
        Assert.Equal(toY, state.Y);

        // Turn around on the `to` side and try to step back -> blocked by the one-way latch!
        state.Facing = Facings.Opposite(passDir);
        IReadOnlyList<PlayFact> reverseFacts = runner.Execute("forward", DeterministicRandom.Shared);
        Assert.Contains(reverseFacts, f => f is RefusedFact);
        Assert.Equal(toX, state.X);
        Assert.Equal(toY, state.Y);
    }

    [Fact]
    public void GeneratorConnect_LoopDoorFieldsAndSecretLoops_ValidateAndEmit()
    {
        using TempModules scratch = new();
        string artDir = scratch.Module("lp-art", "assets");
        string rulesDir = scratch.Module("lp-rules", "ruleset");
        string campDir = scratch.Module("lp-camp", "campaign", requires: """{ "id": "lp-rules", "version": "^0.1.0" }, { "id": "lp-art", "version": "^0.1.0" }""");

        scratch.Write("lp-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "max": "10" },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "item", "id": "brass_key", "name": "Brass Key", "kind": "key", "cost": 0, "currency": "gold", "weight": 0 }
            ]
            """);

        scratch.Write("lp-camp/campaign.json", """
            [
              {
                "type": "generator",
                "id": "bad_loop",
                "name": "Bad Loop",
                "size": [10, 10],
                "terrain": {
                  "rock": { "glyph": "#", "solid": true },
                  "floor": { "glyph": ".", "solid": false }
                },
                "layers": [
                  { "id": "base", "step": "fill", "terrain": "rock" },
                  { "id": "rooms", "step": "rooms", "count": "3", "width": [3, 3], "height": [3, 3], "terrain": "floor" },
                  {
                    "id": "halls",
                    "step": "connect",
                    "terrain": "floor",
                    "doors": 1,
                    "loops": 1,
                    "loop_edge": "secret",
                    "loop_door_fields": { "locked": false }
                  }
                ],
                "emit": { "view": "first_person" }
              }
            ]
            """);

        ModuleSet bad = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.Contains(bad.Diagnostics, d => d.Rule == "generator.layer" && (d.JsonPath?.EndsWith(".loop_door_fields", StringComparison.Ordinal) ?? false));

        // Valid secret-loop generator emits SS/S edges and counts them in gen.secret_doors without bogus area.doors[] entries.
        scratch.Write("lp-camp/campaign.json", """
            [
              {
                "type": "generator",
                "id": "secret_loops",
                "name": "Secret Loops",
                "size": [15, 11],
                "attempts": 10,
                "terrain": {
                  "rock": { "glyph": "#", "solid": true },
                  "floor": { "glyph": ".", "solid": false }
                },
                "layers": [
                  { "id": "base", "step": "fill", "terrain": "rock" },
                  { "id": "rooms", "step": "rooms", "count": "5", "width": [3, 4], "height": [3, 4], "terrain": "floor", "spacing": 1 },
                  {
                    "id": "halls",
                    "step": "connect",
                    "terrain": "floor",
                    "doors": 1,
                    "door_fields": { "locked": true, "key": "lp-rules:brass_key" },
                    "loops": 1,
                    "loop_doors": 1,
                    "loop_edge": "secret"
                  },
                  { "id": "entry_pt", "step": "place", "feature": "entry", "count": 1 }
                ],
                "require": [
                  { "holds": "gen.secret_doors >= 1" },
                  { "holds": "gen.locked_doors >= 1" }
                ],
                "emit": {
                  "view": "first_person",
                  "id": "secret_loops_area",
                  "entries": { "start": "entry" }
                }
              },
              {
                "type": "area",
                "id": "secret_loops_area",
                "name": "Secret Loops Area",
                "generate": { "generator": "secret_loops", "seed": 11 }
              },
              {
                "type": "campaign",
                "id": "lp_camp",
                "name": "Loop Camp",
                "party": { "min": 1, "max": 1 },
                "start": { "area": "secret_loops_area", "entry": "start" }
              }
            ]
            """);

        ModuleSet good = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(good.IsValid, string.Join(Environment.NewLine, good.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        Definition area = good.Rules!.Find(DefinitionTypes.Area, "secret_loops_area", out _)!;
        string mapText = string.Join("\n", area.Json.GetProperty("map").EnumerateArray().Select(r => r.GetString()!));
        Assert.True(mapText.Contains("SS", StringComparison.Ordinal) || mapText.Contains('S', StringComparison.Ordinal));
    }

    [Fact]
    public void WidescreenBarPreset_BottomHotbarDock_AndPanelActionIcons()
    {
        using TempModules scratch = new();
        string artDir = scratch.Module("ws-art", "assets");
        string rulesDir = scratch.Module("ws-rules", "ruleset");
        string campDir = scratch.Module("ws-camp", "campaign", requires: """{ "id": "ws-rules", "version": "^0.1.0" }, { "id": "ws-art", "version": "^0.1.0" }""");

        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(artDir, "fire_icon.png"), overwrite: true);
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(artDir, "heal_icon.png"), overwrite: true);

        scratch.Write("ws-art/assets.json", """
            [
              { "type": "asset", "id": "fire_icon", "media": "image", "file": "fire_icon.png" },
              { "type": "asset", "id": "heal_icon", "media": "image", "file": "heal_icon.png" },
              {
                "type": "skin",
                "id": "mmx_str",
                "name": "MMX Widescreen String",
                "layout": "widescreen_bar"
              },
              {
                "type": "skin",
                "id": "mmx_obj",
                "name": "MMX Widescreen Object",
                "layout": { "preset": "widescreen_bar", "text_scale": 1.05 }
              }
            ]
            """);

        scratch.Write("ws-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "int", "name": "Intellect", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["int"], "method": "roll", "attribute_roll": "12" },
              { "type": "class", "id": "mage", "name": "Mage", "levels": [{ "xp": 0, "hp": "30" }] },
              {
                "type": "action",
                "id": "zap",
                "name": "Zap",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [{ "op": "damage", "track": "hp", "amount": "5" }]
              },
              {
                "type": "combat",
                "id": "fight",
                "name": "Fight",
                "track": "hp",
                "round_seconds": 6,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "initiative": "self.int",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "defeated": "self.hp <= 0"
              }
            ]
            """);

        // Enable scripts on ws-camp to test dynamic `{icon}` resolution via panelIcons.
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "ws-camp",
              "title": "Widescreen Camp",
              "version": "0.1.0",
              "kind": "campaign",
              "provenance": "Original test fixture.",
              "requires": [
                { "id": "ws-rules", "version": "^0.1.0" },
                { "id": "ws-art", "version": "^0.1.0" }
              ],
              "scripts": {
                "files": ["scripts/hotbar.ts"],
                "state": {
                  "slot2_label": "Heal",
                  "slot2_icon": "ws-art:heal_icon",
                  "slot2_key": "2"
                }
              }
            }
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        Directory.CreateDirectory(Path.Combine(campDir, "scripts", "out"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "hotbar.ts"), "// hotbar state fixture\n");
        File.WriteAllText(Path.Combine(campDir, "scripts", "out", "hotbar.js"), "// hotbar state fixture\n");

        scratch.Write("ws-camp/campaign.json", """
            [
              {
                "type": "panel",
                "id": "spell_hotbar",
                "title": "Hotbar",
                "source": "scripts",
                "placement": "hud",
                "dock": "bottom_hotbar",
                "body": [
                  {
                    "kind": "actions",
                    "actions": [
                      {
                        "label": "Fire",
                        "command": "status",
                        "icon": "ws-art:fire_icon",
                        "tip": "Inspect status",
                        "key": "1"
                      },
                      {
                        "label": "{slot2_label}",
                        "command": "status",
                        "icon": "{slot2_icon}",
                        "key": "{slot2_key}"
                      }
                    ]
                  }
                ]
              },
              {
                "type": "npc",
                "id": "mage1",
                "character": {
                  "name": "Sorcerer",
                  "creation": "ws-rules:standard",
                  "levels": [{ "class": "ws-rules:mage", "gain": 30 }],
                  "experience": 0,
                  "attributes": { "int": 12 },
                  "tracks": { "hp": { "current": 30, "max": 30 } },
                  "balances": { "gold": 0 },
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "area",
                "id": "keep",
                "name": "Keep",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "ws_camp",
                "name": "Widescreen Camp",
                "start": { "area": "keep", "entry": "start" },
                "skin": "ws-art:mmx_str",
                "party": { "min": 1, "max": 1 },
                "starting_party": ["mage1"]
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(loaded.IsValid, string.Join(Environment.NewLine, loaded.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        Assert.Equal("widescreen_bar", SkinLayout.ResolvePreset(loaded.Rules!.Find(DefinitionTypes.Skin, "ws-art:mmx_str", out _)));
        Assert.Equal("widescreen_bar", SkinLayout.ResolvePreset(loaded.Rules!.Find(DefinitionTypes.Skin, "ws-art:mmx_obj", out _)));

        string artPak = EngineContentTests.Pack(artDir, scratch);
        string rulesPak = EngineContentTests.Pack(rulesDir, scratch);
        string campPak = EngineContentTests.Pack(campDir, scratch);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = new(new ModuleLibrary(_ =>
            [
                ProductContentBundle.OpenContainer(engine.Content, artPak),
                ProductContentBundle.OpenContainer(engine.Content, rulesPak),
                ProductContentBundle.OpenContainer(engine.Content, campPak),
            ]));
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "1" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            Assert.Equal(Screen.Play, session.Screen);
            string ImageUrl(ModuleSet _, Definition asset) => $"/assets/{asset.Id}.png";
            JsonObject proj = SessionProjection.Build(session, ImageUrl, null);

            Assert.Equal("widescreen_bar", proj["skin"]!["layoutPreset"]!.GetValue<string>());
            JsonObject hotbarPanel = proj["slices"]!["panels"]!.AsArray().Single(p => p!["id"]!.GetValue<string>() == "ws-camp:spell_hotbar")!.AsObject();
            Assert.Equal("bottom_hotbar", hotbarPanel["dock"]!.GetValue<string>());
            JsonObject staticAction = hotbarPanel["body"]![0]!["actions"]![0]!.AsObject();
            Assert.Equal("/assets/fire_icon.png", staticAction["iconPicture"]!["url"]!.GetValue<string>());
            Assert.Equal("Inspect status", staticAction["tip"]!.GetValue<string>());

            // Dynamic script asset IDs are resolved in panelIcons for `{icon}` tile bindings!
            Assert.Equal("/assets/heal_icon.png", proj["panelIcons"]!["ws-art:heal_icon"]!["url"]!.GetValue<string>());
        });

        // Invalid static icon produces a panel.icon diagnostic.
        scratch.Write("ws-camp/bad_panel.json", """
            [
              {
                "type": "panel",
                "id": "bad_hotbar",
                "title": "Bad",
                "source": "party",
                "placement": "hud",
                "dock": "bottom_hotbar",
                "body": [
                  {
                    "kind": "actions",
                    "actions": [
                      { "label": "Oops", "command": "status", "icon": "ws-art:nonexistent" }
                    ]
                  }
                ]
              }
            ]
            """);
        ModuleSet badLoaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.Contains(badLoaded.Diagnostics, d => d.Rule == "panel.icon");
    }
}
