using RustyTales.Core.Domains;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;

namespace RustyTales.Tests;

public sealed class LightingLosAndDynamicTilesTests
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

    private static string WriteLanternRules(string root)
    {
        string dir = Path.Combine(root, "lantern-rules");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "module.json"), """
            {
              "format": 1,
              "id": "lantern-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Lantern Fixture Rules",
              "requires": [],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(dir, "rules.json"), """
            [
              { "type": "attribute", "id": "grit", "name": "Grit", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "vitality", "name": "Vitality", "from_levels": true },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "class", "id": "ranger", "name": "Ranger", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["grit"], "attribute_roll": "3d6", "assignment": "in-order" },
              { "type": "condition", "id": "lantern_glow", "name": "Lantern Glow", "modifiers": [], "tags": ["light"] },
              { "type": "item", "id": "pitch_torch", "name": "Pitch Torch", "kind": "gear", "cost": 1, "currency": "coin", "weight": 1, "tags": ["light"] }
            ]
            """);
        return dir;
    }

    private static string WriteLanternArt(string root)
    {
        string dir = Path.Combine(root, "lantern-art");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "module.json"), """
            {
              "format": 1,
              "id": "lantern-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Lantern Fixture Art",
              "requires": [],
              "provenance": "Original test fixture."
            }
            """);
        // 4 frames wide (64x16): 0=floor, 1=wall, 2=river/bridge-up, 3=bridge-down
        File.WriteAllBytes(Path.Combine(dir, "tiles.png"), SolidPng(64, 16, 80, 120, 90));
        File.WriteAllBytes(Path.Combine(dir, "npc.png"), SolidPng(16, 16, 200, 160, 80));
        File.WriteAllText(Path.Combine(dir, "assets.json"), """
            [
              { "type": "asset", "id": "tile_sheet", "media": "sheet", "file": "tiles.png", "frame_size": [16, 16] },
              { "type": "asset", "id": "npc_sheet", "media": "sheet", "file": "npc.png", "frame_size": [16, 16], "faces": "right", "height": 1 }
            ]
            """);
        return dir;
    }

    private static ModuleSet LoadValid(string campaignDir, params string[] roots)
    {
        ModuleSet set = ModuleLoader.Load(campaignDir, roots);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => d.ToString())));
        return set;
    }

    private static CampaignRunner Start(ModuleSet set, ulong seed = 42)
    {
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    [Fact]
    public void AreaLighting_EvaluatesAmbientTintTorchRadius_AndOverheadLosOccludesActorsAndProps()
    {
        using TempModules scratch = new();
        WriteLanternRules(scratch.Root);
        WriteLanternArt(scratch.Root);
        string campDir = Path.Combine(scratch.Root, "nightwatch-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "nightwatch-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Nightwatch Fixture",
              "requires": [{ "id": "lantern-rules", "version": "^0.1.0" }, { "id": "lantern-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "time_of_day", "value_type": "text", "initial": "'day'" },
              {
                "type": "npc",
                "id": "ranger",
                "character": {
                  "name": "Aric",
                  "creation": "lantern-rules:standard",
                  "levels": [{ "class": "lantern-rules:ranger", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "grit": 12 },
                  "tracks": { "vitality": { "current": 20, "max": 20 } },
                  "balances": {},
                  "equipment": [],
                  "pack": ["lantern-rules:pitch_torch"],
                  "conditions": []
                }
              },
              {
                "type": "tileset",
                "id": "keep_tiles",
                "name": "Keep Tiles",
                "sheet": "lantern-art:tile_sheet",
                "tiles": {
                  ".": { "name": "Cobble", "passable": true, "tile": 0 },
                  "#": { "name": "Wall", "passable": false, "blocks_sight": true, "tile": 1 },
                  "~": { "name": "Moat", "passable": false, "blocks_sight": false, "tile": 2 }
                }
              },
              { "type": "event", "id": "talk_visible", "kind": "text", "text": "Hail, traveler!" },
              { "type": "event", "id": "talk_hidden", "kind": "text", "text": "You found me behind the wall." },
              {
                "type": "area",
                "id": "courtyard",
                "name": "Keep Courtyard",
                "view": "overhead",
                "tilemap": {
                  "tileset": "keep_tiles",
                  "layers": [
                    [
                      "#########",
                      "#..#....#",
                      "#..~....#",
                      "#.......#",
                      "#########"
                    ]
                  ]
                },
                "lighting": {
                  "ambient": "if campaign.var.time_of_day == 'night' then 0.2 else if campaign.var.time_of_day == 'dusk' then 0.55 else 1.0",
                  "tint": [
                    { "when": "campaign.var.time_of_day == 'night'", "color": "#4466aa" },
                    { "when": "campaign.var.time_of_day == 'dusk'", "color": "#ffaa55" }
                  ],
                  "light_radius": "if campaign.var.time_of_day == 'night' then 2 else 0",
                  "torch_radius": "if campaign.var.time_of_day == 'night' then 5 else 0",
                  "los": true
                },
                "actors": [
                  {
                    "id": "behind_wall",
                    "name": "Hidden Guard",
                    "at": [4, 1],
                    "sprite": "lantern-art:npc_sheet",
                    "event": "talk_hidden"
                  },
                  {
                    "id": "across_moat",
                    "name": "Moat Sentry",
                    "at": [4, 2],
                    "sprite": "lantern-art:npc_sheet",
                    "event": "talk_visible"
                  },
                  {
                    "id": "far_scout",
                    "name": "Far Scout",
                    "at": [7, 2],
                    "sprite": "lantern-art:npc_sheet",
                    "event": "talk_visible"
                  }
                ],
                "entries": { "start": { "at": [2, 1], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "nightwatch",
                "name": "Nightwatch",
                "start": { "area": "courtyard", "entry": "start" },
                "party": { "min": 1, "max": 2 },
                "starting_party": ["ranger"]
              }
            ]
            """);

        ModuleSet set = LoadValid(campDir, scratch.Root);
        CampaignRunner runner = Start(set);

        // 1. Daytime: ambient 1.0, no tint, full radius (0), LOS active.
        //    Party at [2,1]; wall at [3,1] (blocks_sight: true) itself is visible,
        //    but Hidden Guard at [4,1] directly behind [3,1] is OCCLUDED!
        AreaLighting day = runner.Lighting.EvaluateLighting();
        Assert.True(day.HasLighting);
        Assert.Equal(1.0f, day.Ambient, 3);
        Assert.Null(day.Tint);
        Assert.Equal(0, day.EffectiveRadius);
        Assert.True(day.LineOfSight);
        Assert.NotNull(day.VisibleCells);
        Assert.True(runner.Lighting.IsCellVisible(3, 1, day));  // wall face itself is visible
        Assert.False(runner.Lighting.IsCellVisible(4, 1, day)); // cell directly behind wall is occluded!

        // Move south to [2,2]: moat at [3,2] has passable: false, blocks_sight: false ->
        // Moat Sentry at [4,2] AND Far Scout at [7,2] ARE visible across the moat!
        runner.Execute("south", DeterministicRandom.Shared);
        AreaLighting dayMoat = runner.Lighting.EvaluateLighting();
        Assert.True(runner.Lighting.IsCellVisible(4, 2, dayMoat));
        Assert.True(runner.Lighting.IsCellVisible(7, 2, dayMoat));

        // 2. Dusk: amber tint #ffaa55, ambient 0.55.
        runner.State.Variables["time_of_day"] = Value.Of("dusk");
        AreaLighting dusk = runner.Lighting.EvaluateLighting();
        Assert.Equal(0.55f, dusk.Ambient, 3);
        Assert.Equal("#ffaa55", dusk.Tint);

        // 3. Night without torch: moonlight #4466aa, ambient 0.2, radius 2.
        //    Party at [2,2]: Moat Sentry at [4,2] (dist 2) is visible, Far Scout at [7,2] (dist 5) is OUT OF RADIUS!
        runner.State.Variables["time_of_day"] = Value.Of("night");
        AreaLighting nightDark = runner.Lighting.EvaluateLighting();
        Assert.Equal(0.2f, nightDark.Ambient, 3);
        Assert.Equal("#4466aa", nightDark.Tint);
        Assert.Equal(2, nightDark.EffectiveRadius);
        Assert.False(nightDark.HasTorch);
        Assert.True(runner.Lighting.IsCellVisible(4, 2, nightDark));
        Assert.False(runner.Lighting.IsCellVisible(7, 2, nightDark));

        // Verify ShadowMask geometry covers occluded/out-of-radius cells and skips visible ones.
        AreaGeometry mask = AreaMesh.ShadowMask(9, 5, 0.03f, nightDark.VisibleCells!);
        Assert.Equal((9 * 5 - nightDark.VisibleCells!.Count) * 6, mask.Indices.Length);

        // 4. Equip "light"-tagged Pitch Torch -> radius jumps to torch_radius (5)!
        //    Now Far Scout at [7,2] (dx=5, dy=0 -> 25 <= 25) becomes VISIBLE!
        runner.Execute("equip 1 pitch_torch", DeterministicRandom.Shared);
        AreaLighting nightTorch = runner.Lighting.EvaluateLighting();
        Assert.True(nightTorch.HasTorch);
        Assert.Equal(5, nightTorch.EffectiveRadius);
        Assert.True(runner.Lighting.IsCellVisible(7, 2, nightTorch));

        // 5. Verify SessionProjection projects lighting and filters out occluded actors!
        string rulesPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "lantern-rules"), scratch);
        string artPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "lantern-art"), scratch);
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

            session.Runner!.State.Variables["time_of_day"] = Value.Of("night");
            JsonObject projected = SessionProjection.Build(session);
            JsonObject lightNode = projected["lighting"]!.AsObject();
            Assert.True(lightNode["hasLighting"]!.GetValue<bool>());
            Assert.Equal("#4466aa", lightNode["tint"]!.GetValue<string>());
            Assert.Equal(2, lightNode["radius"]!.GetValue<int>());
            Assert.True(lightNode["los"]!.GetValue<bool>());
            JsonArray actorsNode = projected["actors"]!.AsArray();
            Assert.DoesNotContain(actorsNode, node => node!["id"]!.GetValue<string>() == "behind_wall");
            Assert.DoesNotContain(actorsNode, node => node!["id"]!.GetValue<string>() == "far_scout");
        });
    }

    [Fact]
    public void DynamicTileWhen_AndReversibleCloseToggleCells_UpdatePassabilitySightMeshAndSaveFile()
    {
        using TempModules scratch = new();
        WriteLanternRules(scratch.Root);
        WriteLanternArt(scratch.Root);
        string campDir = Path.Combine(scratch.Root, "drawbridge-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "drawbridge-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Drawbridge & Portcullis Fixture",
              "requires": [{ "id": "lantern-rules", "version": "^0.1.0" }, { "id": "lantern-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "bridge_down", "value_type": "boolean", "initial": "false" },
              {
                "type": "npc",
                "id": "ranger",
                "character": {
                  "name": "Aric",
                  "creation": "lantern-rules:standard",
                  "levels": [{ "class": "lantern-rules:ranger", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "grit": 12 },
                  "tracks": { "vitality": { "current": 20, "max": 20 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "tileset",
                "id": "gate_tiles",
                "name": "Gate Tiles",
                "sheet": "lantern-art:tile_sheet",
                "tiles": {
                  ".": { "name": "Floor", "passable": true, "tile": 0 },
                  "#": { "name": "Portcullis", "passable": false, "blocks_sight": true, "tile": 1 },
                  "B": {
                    "name": "Drawbridge",
                    "passable": false,
                    "passable_when": "campaign.var.bridge_down",
                    "tile": 2,
                    "tile_when": [
                      { "when": "campaign.var.bridge_down", "tile": 3 }
                    ]
                  }
                }
              },
              {
                "type": "area",
                "id": "gatehouse",
                "name": "Gatehouse",
                "view": "overhead",
                "tilemap": {
                  "tileset": "gate_tiles",
                  "layers": [
                    [
                      "#######",
                      "#..#..#",
                      "#..B..#",
                      "#.....#",
                      "#######"
                    ]
                  ]
                },
                "lighting": { "los": true },
                "triggers": [
                  { "id": "toggle_gate", "at": [2, 1], "once": false, "toggle_cells": [[3, 1]], "text": "The portcullis grinds!" },
                  { "id": "seal_arch", "at": [2, 3], "once": false, "close_cells": [[4, 3]], "text": "An iron grate slams shut!" },
                  { "id": "unseal_arch", "at": [1, 3], "once": false, "open_cells": [[4, 3]], "text": "The iron grate rises!" }
                ],
                "entries": { "start": { "at": [1, 1], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "drawbridge",
                "name": "Drawbridge",
                "start": { "area": "gatehouse", "entry": "start" },
                "party": { "min": 1, "max": 2 },
                "starting_party": ["ranger"]
              }
            ]
            """);

        ModuleSet set = LoadValid(campDir, scratch.Root);
        CampaignRunner runner = Start(set);
        RuleSet rules = set.Rules!;
        Definition area = runner.State.Area;
        ResolvedTilemap tilemap = rules.AreaTilemaps[area];

        // 1. tile_when: initially bridge_down == false -> no override (frame 2).
        Assert.Null(runner.Lighting.ResolveDynamicTileFrames(area));
        AreaGeometry beforeGeo = AreaMesh.Tilemap(tilemap, tilemap.Tileset.Sheet, rules.ImageSizes[tilemap.Tileset.Sheet]);

        runner.State.Variables["bridge_down"] = Value.Of(true);
        IReadOnlyDictionary<char, int>? overrides = runner.Lighting.ResolveDynamicTileFrames(area);
        Assert.NotNull(overrides);
        Assert.Equal(3, overrides!['B']);
        AreaGeometry afterGeo = AreaMesh.Tilemap(tilemap, tilemap.Tileset.Sheet, rules.ImageSizes[tilemap.Tileset.Sheet], frameOverrides: overrides);
        Assert.NotEqual(beforeGeo.Uvs, afterGeo.Uvs);

        // 2. toggle_cells on statically-impassable portcullis [3,1]:
        //    Initially [3,1] blocks sight to [5,1] and blocks movement.
        Assert.False(runner.Lighting.IsCellVisible(5, 1));
        IReadOnlyList<PlayFact> step1 = runner.Execute("east", DeterministicRandom.Shared); // onto trigger [2,1] -> opens [3,1]
        Assert.Contains(step1.OfType<TextFact>(), t => t.Text.Contains("portcullis grinds"));
        Assert.True(runner.Lighting.IsCellVisible(5, 1)); // opening [3,1] clears LOS to [5,1]!

        // Step east through open portcullis [3,1] -> succeeds!
        IReadOnlyList<PlayFact> through = runner.Execute("east", DeterministicRandom.Shared);
        Assert.DoesNotContain(through, f => f is RefusedFact);
        Assert.Equal((3, 1), (runner.State.X, runner.State.Y));

        // Step west back onto [2,1] -> toggles [3,1] CLOSED again!
        runner.Execute("west", DeterministicRandom.Shared);
        Assert.False(runner.Lighting.IsCellVisible(5, 1)); // re-closed portcullis blocks LOS again!
        IReadOnlyList<PlayFact> blocked = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(blocked, f => f is RefusedFact);

        // 3. close_cells on statically-passable floor [4,3], SaveFile persistence, and open_cells re-opening!
        runner.Execute("south", DeterministicRandom.Shared); // [2,2]
        runner.Execute("south", DeterministicRandom.Shared); // [2,3] -> close_cells [4,3]
        Assert.Contains(runner.State.CellKey(area, 4, 3), runner.State.ClosedCells);

        string saved = SaveFile.ToJson(runner.State, set);
        Assert.Contains("\"closed_cells\"", saved);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restoredState = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "gates.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        Assert.Contains(runner.State.CellKey(area, 4, 3), restoredState.ClosedCells);

        CampaignRunner restored = new(rules, restoredState);
        restored.Execute("east", DeterministicRandom.Shared); // [3,3]
        IReadOnlyList<PlayFact> closedBlocked = restored.Execute("east", DeterministicRandom.Shared); // blocked by closed [4,3]!
        Assert.Contains(closedBlocked, f => f is RefusedFact);

        // Walk back to [1,3] to trigger open_cells on [4,3], then pass through [4,3]!
        restored.Execute("west", DeterministicRandom.Shared); // [2,3]
        restored.Execute("west", DeterministicRandom.Shared); // [1,3] -> open_cells [4,3]
        Assert.DoesNotContain(restored.State.CellKey(area, 4, 3), restored.State.ClosedCells);
        restored.Execute("south", DeterministicRandom.Shared); // wall (stays [1,3])
        restored.Execute("north", DeterministicRandom.Shared); // [1,2]
        restored.Execute("east", DeterministicRandom.Shared);  // [2,2]
        restored.Execute("east", DeterministicRandom.Shared);  // [3,2] (bridge_down == true!)
        restored.Execute("east", DeterministicRandom.Shared);  // [4,2]
        IReadOnlyList<PlayFact> intoUnsealed = restored.Execute("south", DeterministicRandom.Shared); // [4,3] now open!
        Assert.DoesNotContain(intoUnsealed, f => f is RefusedFact);
        Assert.Equal((4, 3), (restored.State.X, restored.State.Y));
    }

    [Fact]
    public void CloseAndToggleCells_OnConditionalPassableWhenGate_PreserveExplicitStateAcrossConditionChangesAndSave()
    {
        using TempModules scratch = new();
        WriteLanternRules(scratch.Root);
        WriteLanternArt(scratch.Root);
        string campDir = Path.Combine(scratch.Root, "cond-gate-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "cond-gate-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Conditional Gate Fixture",
              "requires": [{ "id": "lantern-rules", "version": "^0.1.0" }, { "id": "lantern-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "bridge_down", "value_type": "boolean", "initial": "false" },
              {
                "type": "npc",
                "id": "ranger",
                "character": {
                  "name": "Aric",
                  "creation": "lantern-rules:standard",
                  "levels": [{ "class": "lantern-rules:ranger", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "grit": 12 },
                  "tracks": { "vitality": { "current": 20, "max": 20 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "tileset",
                "id": "cond_tiles",
                "name": "Cond Tiles",
                "sheet": "lantern-art:tile_sheet",
                "tiles": {
                  ".": { "name": "Floor", "passable": true, "tile": 0 },
                  "#": { "name": "Wall", "passable": false, "blocks_sight": true, "tile": 1 },
                  "B": {
                    "name": "Drawbridge",
                    "passable": false,
                    "passable_when": "campaign.var.bridge_down",
                    "tile": 2,
                    "tile_when": [
                      { "when": "campaign.var.bridge_down", "tile": 3 }
                    ]
                  }
                }
              },
              {
                "type": "area",
                "id": "bridge_hall",
                "name": "Bridge Hall",
                "view": "overhead",
                "tilemap": {
                  "tileset": "cond_tiles",
                  "layers": [
                    [
                      "#######",
                      "#.....#",
                      "#..B..#",
                      "#.....#",
                      "#######"
                    ]
                  ]
                },
                "triggers": [
                  {
                    "id": "lock_and_raise_flag",
                    "at": [2, 2],
                    "once": false,
                    "close_cells": [[3, 2]],
                    "set": { "bridge_down": "true" }
                  },
                  {
                    "id": "toggle_bridge_cell",
                    "at": [2, 1],
                    "once": false,
                    "toggle_cells": [[3, 2]]
                  }
                ],
                "entries": { "start": { "at": [1, 2], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "cond_gate",
                "name": "Cond Gate",
                "start": { "area": "bridge_hall", "entry": "start" },
                "party": { "min": 1, "max": 2 },
                "starting_party": ["ranger"]
              }
            ]
            """);

        ModuleSet set = LoadValid(campDir, scratch.Root);
        CampaignRunner runner = Start(set);
        Definition area = runner.State.Area;
        string gateKey = runner.State.CellKey(area, 3, 2);

        // 1. While bridge_down == false, step onto [2,2]: close_cells [[3,2]] AND set bridge_down = true on the same trigger.
        //    Explicit close override must be recorded in ClosedCells and keep [3,2] impassable even though bridge_down is now true!
        runner.Execute("east", DeterministicRandom.Shared); // onto [2,2]
        Assert.True(runner.State.Variables["bridge_down"].Boolean);
        Assert.Contains(gateKey, runner.State.ClosedCells);
        IReadOnlyList<PlayFact> stillClosed = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(stillClosed, f => f is RefusedFact);
        Assert.Equal((2, 2), (runner.State.X, runner.State.Y));

        // Verify closed override survives SaveFile save/restore while bridge_down == true!
        string closedSave = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> closedProblems = [];
        CampaignRunner restoredClosed = new(set.Rules!, SaveFile.Read(Encoding.UTF8.GetBytes(closedSave), "closed.json", set, closedProblems)!);
        Assert.Empty(closedProblems);
        Assert.Contains(restoredClosed.Execute("east", DeterministicRandom.Shared), f => f is RefusedFact);

        // 2. While bridge_down == true and [3,2] is explicitly closed, step north onto [2,1] to toggle [3,2] OPEN.
        //    Because [3,2] is conditional, toggling it open must record OpenedCells so flipping bridge_down back to false
        //    keeps [3,2] explicitly OPEN (and survives SaveFile save/restore)!
        restoredClosed.Execute("north", DeterministicRandom.Shared); // [2,1] -> toggle_cells [[3,2]] opens it!
        Assert.DoesNotContain(gateKey, restoredClosed.State.ClosedCells);
        Assert.Contains(gateKey, restoredClosed.State.OpenedCells);

        restoredClosed.State.Variables["bridge_down"] = Value.Of(false);
        string openedSave = SaveFile.ToJson(restoredClosed.State, set);
        List<ModuleDiagnostic> openedProblems = [];
        CampaignRunner restoredOpened = new(set.Rules!, SaveFile.Read(Encoding.UTF8.GetBytes(openedSave), "opened.json", set, openedProblems)!);
        Assert.Empty(openedProblems);
        Assert.Contains(gateKey, restoredOpened.State.OpenedCells);

        // Step east to [3,1] then south onto [3,2] while bridge_down == false -> succeeds because OpenedCells was preserved!
        restoredOpened.Execute("east", DeterministicRandom.Shared); // [3,1]
        IReadOnlyList<PlayFact> enterOpened = restoredOpened.Execute("south", DeterministicRandom.Shared); // [3,2]
        Assert.DoesNotContain(enterOpened, f => f is RefusedFact);
        Assert.Equal((3, 2), (restoredOpened.State.X, restoredOpened.State.Y));
    }

    [Fact]
    public void ToroidalWrapLighting_AndClassicRulesetLighting_WorkCleanly()
    {
        using TempModules scratch = new();
        WriteLanternArt(scratch.Root);
        string campDir = Path.Combine(scratch.Root, "classic-lighting");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "classic-lighting",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Classic Lighting Fixture",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "lantern-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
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
                "type": "tileset",
                "id": "world_tiles",
                "name": "World Tiles",
                "sheet": "lantern-art:tile_sheet",
                "tiles": {
                  ".": { "name": "Plains", "passable": true, "tile": 0 },
                  "#": { "name": "Peak", "passable": false, "blocks_sight": true, "tile": 1 }
                }
              },
              {
                "type": "area",
                "id": "globe",
                "name": "Wrapping Globe",
                "view": "overhead",
                "wrap": true,
                "tilemap": {
                  "tileset": "world_tiles",
                  "layers": [
                    [
                      "......",
                      "......",
                      "......",
                      "......"
                    ]
                  ]
                },
                "lighting": {
                  "ambient": "0.3",
                  "tint": [{ "color": "#5577bb" }],
                  "light_radius": "1",
                  "los": true
                },
                "entries": { "start": { "at": [0, 1], "facing": "west" } }
              },
              {
                "type": "campaign",
                "id": "classic_globe",
                "name": "Classic Globe",
                "start": { "area": "globe", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["delver"]
              }
            ]
            """);

        ModuleSet set = LoadValid(campDir, scratch.Root, Path.Combine(Rules.RepositoryRoot, "modules"));
        CampaignRunner runner = Start(set);
        AreaLighting lighting = runner.Lighting.EvaluateLighting();
        Assert.Equal(0.3f, lighting.Ambient, 3);
        Assert.Equal("#5577bb", lighting.Tint);
        Assert.Equal(1, lighting.EffectiveRadius);
        // Party at [0,1] on 6-wide wrapping map sees [5,1] across the western seam!
        Assert.True(runner.Lighting.IsCellVisible(5, 1, lighting));
        Assert.False(runner.Lighting.IsCellVisible(3, 1, lighting));
    }

    [Fact]
    public void LightingAndDynamicTileValidation_AndSchemaOutput()
    {
        using TempModules scratch = new();
        WriteLanternRules(scratch.Root);
        WriteLanternArt(scratch.Root);
        string badDir = Path.Combine(scratch.Root, "bad-lighting");
        Directory.CreateDirectory(badDir);
        File.WriteAllText(Path.Combine(badDir, "module.json"), """
            {
              "format": 1,
              "id": "bad-lighting",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Bad Lighting Fixture",
              "requires": [{ "id": "lantern-rules", "version": "^0.1.0" }, { "id": "lantern-art", "version": "^0.1.0" }],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(badDir, "campaign.json"), """
            [
              {
                "type": "tileset",
                "id": "bad_tiles",
                "name": "Bad Tiles",
                "sheet": "lantern-art:tile_sheet",
                "tiles": {
                  ".": {
                    "name": "Floor",
                    "tile": 0,
                    "tile_when": [{ "when": "true", "tile": 99 }]
                  }
                }
              },
              {
                "type": "area",
                "id": "bad_area",
                "name": "Bad Area",
                "view": "overhead",
                "tilemap": {
                  "tileset": "bad_tiles",
                  "layers": [["..", ".."]]
                },
                "lighting": {
                  "tint": [{ "color": "not-a-color" }]
                },
                "triggers": [
                  { "at": [0, 0], "close_cells": [[9, 9]], "toggle_cells": [[8, 8]] }
                ],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "bad_camp",
                "name": "Bad",
                "start": { "area": "bad_area", "entry": "start" },
                "party": { "min": 1, "max": 1 }
              }
            ]
            """);

        ModuleSet bad = ModuleLoader.Load(badDir, [scratch.Root]);
        Assert.False(bad.IsValid);
        Assert.Contains(bad.Diagnostics, d => d.Rule == "area.cell" && d.JsonPath!.EndsWith(".close_cells[0]"));
        Assert.Contains(bad.Diagnostics, d => d.Rule == "area.cell" && d.JsonPath!.EndsWith(".toggle_cells[0]"));

        // Fix trigger bounds so pass-2 RuleSetBuilder checks tileset.frame & area.lighting!
        File.WriteAllText(Path.Combine(badDir, "campaign.json"), File.ReadAllText(Path.Combine(badDir, "campaign.json"))
            .Replace("[[9, 9]]", "[[1, 1]]")
            .Replace("[[8, 8]]", "[[1, 0]]"));
        ModuleSet badPass2 = ModuleLoader.Load(badDir, [scratch.Root]);
        Assert.False(badPass2.IsValid);
        Assert.Contains(badPass2.Diagnostics, d => d.Rule == "tileset.frame" && d.JsonPath!.EndsWith(".tile_when[0].tile"));

        // With the frame fixed, the world features' checks (run once the rest holds) report the lighting.
        File.WriteAllText(Path.Combine(badDir, "campaign.json"), File.ReadAllText(Path.Combine(badDir, "campaign.json"))
            .Replace("\"tile\": 99", "\"tile\": 1"));
        ModuleSet badPass3 = ModuleLoader.Load(badDir, [scratch.Root]);
        Assert.False(badPass3.IsValid);
        Assert.Contains(badPass3.Diagnostics, d => d.Rule == "area.lighting" && d.JsonPath!.EndsWith(".lighting.tint[0].color"));

        // Verify tales schema documents lighting, tile_when, close_cells, toggle_cells
        StringWriter areaSchema = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "area", "--json"], areaSchema, scratch.Root));
        string areaJson = areaSchema.ToString();
        Assert.Contains("\"lighting\"", areaJson);
        Assert.Contains("\"torch_radius\"", areaJson);
        Assert.Contains("\"close_cells\"", areaJson);
        Assert.Contains("\"toggle_cells\"", areaJson);

        StringWriter tilesetSchema = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "tileset", "--json"], tilesetSchema, scratch.Root));
        Assert.Contains("tile_when", tilesetSchema.ToString());
    }
}
