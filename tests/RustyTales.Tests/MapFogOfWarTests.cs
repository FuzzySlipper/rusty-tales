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
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using Xunit;

namespace RustyTales.Tests;

public sealed class MapFogOfWarTests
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
            zlib.Write(raw.ToArray());
        }

        using MemoryStream png = new();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        WriteChunk(png, "IHDR",
        [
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

    private static CampaignRunner Start(ModuleSet set, ulong seed = 42UL)
    {
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static void WriteFogFixture(string root)
    {
        string rulesDir = Path.Combine(root, "fow-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "fow-rules", "kind": "ruleset", "version": "1.0.0", "title": "FoW Rules", "requires": [], "provenance": "Original test fixture." }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 30, "default": 12 },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true },
              { "type": "track", "id": "mp", "name": "Mana", "max": "10" },
              { "type": "condition", "id": "torch_light", "name": "Torch Light", "tags": ["light", "magic"], "modifiers": [] },
              {
                "type": "spell",
                "id": "light",
                "name": "Light",
                "lists": { "scout": 1 },
                "range": "Party",
                "duration": "20 steps",
                "area": "Party",
                "casting_time": "Field",
                "cost": { "mp": "2" },
                "field": {
                  "target": "party",
                  "duration_steps": 20,
                  "operations": [{ "op": "apply_condition", "condition": "torch_light" }],
                  "text": "A lantern globe flares brightly."
                },
                "description": "Lights the corridor."
              },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "default": true,
                "attributes": ["might"],
                "attribute_roll": "3d6",
                "assignment": "in-order"
              },
              {
                "type": "class",
                "id": "scout",
                "name": "Scout",
                "levels": [{ "xp": 0, "hp": "24" }]
              },
              {
                "type": "item",
                "id": "iron_key",
                "name": "Iron Key",
                "kind": "misc",
                "cost": 1,
                "currency": "gold",
                "weight": 1
              }
            ]
            """);

        string artDir = Path.Combine(root, "fow-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            { "format": 1, "id": "fow-art", "kind": "assets", "version": "1.0.0", "title": "FoW Art", "requires": [], "provenance": "Original test fixture." }
            """);
        File.WriteAllBytes(Path.Combine(artDir, "tiles.png"), SolidPng(48, 16, 80, 140, 80));
        File.WriteAllText(Path.Combine(artDir, "assets.json"), """
            [
              { "type": "asset", "id": "tiles", "media": "sheet", "file": "tiles.png", "frame_size": [16, 16] }
            ]
            """);

        string campDir = Path.Combine(root, "fow-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "fow-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "FoW Trial",
              "provenance": "Original test fixture.",
              "requires": [
                { "id": "fow-rules", "version": "^1.0.0" },
                { "id": "fow-art", "version": "^1.0.0" }
              ]
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Ari",
                  "creation": "fow-rules:standard",
                  "levels": [{ "class": "fow-rules:scout", "gain": 24 }],
                  "experience": 0,
                  "attributes": { "might": 12 },
                  "tracks": { "hp": { "current": 24, "max": 24 }, "mp": { "current": 10, "max": 10 } },
                  "balances": { "gold": 50 },
                  "equipment": [],
                  "pack": ["fow-rules:iron_key"],
                  "spells": ["fow-rules:light"],
                  "conditions": []
                }
              },
              {
                "type": "tileset",
                "id": "outdoor_tiles",
                "name": "Outdoor Tiles",
                "sheet": "fow-art:tiles",
                "tiles": {
                  ".": { "name": "Grass", "passable": true, "tile": 0 },
                  "#": { "name": "Cliff", "passable": false, "blocks_sight": true, "tile": 1 }
                }
              },
              {
                "type": "event",
                "id": "to_town",
                "kind": "teleport",
                "area": "open_town",
                "entry": "start"
              },
              {
                "type": "event",
                "id": "to_plains",
                "kind": "teleport",
                "area": "tile_plains",
                "entry": "start"
              },
              {
                "type": "area",
                "id": "torch_crypt",
                "name": "Torch Crypt",
                "view": "first_person",
                "lighting": {
                  "ambient": "0.2",
                  "light_radius": "1",
                  "torch_radius": "4"
                },
                "map": [
                  "+--+--+--+--+--+--+",
                  "|        D        |",
                  "+--+--+  +--+--+--+",
                  "|     |           |",
                  "+--+--+--+--+--+--+"
                ],
                "doors": [
                  { "id": "crypt_door", "at": [2, 0], "facing": "east", "key": "fow-rules:iron_key" }
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "area",
                "id": "open_town",
                "name": "Open Town",
                "view": "first_person",
                "fog_of_war": "none",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+  +  +  +",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "area",
                "id": "tile_plains",
                "name": "Tile Plains",
                "view": "first_person",
                "sight_radius": 3,
                "tilemap": {
                  "tileset": "outdoor_tiles",
                  "layers": [
                    [
                      ".....",
                      "..#..",
                      "..#..",
                      "....."
                    ]
                  ]
                },
                "entries": { "start": { "at": [0, 1], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "FoW Trial",
                "start": { "area": "torch_crypt", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"],
                "actions": [
                  { "id": "visit_town", "label": "Visit Town", "event": "to_town" },
                  { "id": "visit_plains", "label": "Visit Plains", "event": "to_plains" }
                ]
              }
            ]
            """);
    }

    [Fact]
    public void FogOfWarTracksUnseenExploredVisibleAcrossTorchDoorsMovementAndSaveLoad()
    {
        using TempModules scratch = new();
        WriteFogFixture(scratch.Root);
        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "fow-camp"), [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));

        CampaignRunner runner = Start(set);

        // 1. At start (0,0) with light_radius=1: (0,0) and (1,0) are visible & explored; (2,0) and cells behind closed door are unseen.
        AreaMapVisibility initial = runner.Lighting.EvaluateMapVisibility();
        Assert.True(initial.Enabled);
        Assert.True(initial.IsVisible(0, 0));
        Assert.True(initial.IsVisible(1, 0));
        Assert.False(initial.IsVisible(2, 0));
        Assert.False(initial.IsExplored(2, 0));
        Assert.False(initial.IsExplored(3, 0));
        // Unseen door/rooms are NOT leaked in the FoW-filtered player map.
        string initialMap = runner.Lighting.RenderPlayerMap(initial);
        Assert.DoesNotContain("D", initialMap, StringComparison.Ordinal);

        // 2. Casting Light expands torch_radius to 4: (2,0) becomes visible, while (3,0) beyond closed door remains unseen!
        runner.Execute("cast 1 light", DeterministicRandom.Shared);
        AreaMapVisibility lit = runner.Lighting.EvaluateMapVisibility();
        Assert.True(lit.IsVisible(2, 0));
        Assert.True(lit.IsExplored(2, 0));
        Assert.False(lit.IsVisible(3, 0));
        Assert.False(lit.IsExplored(3, 0));
        Assert.Contains("D", runner.Lighting.RenderPlayerMap(lit), StringComparison.Ordinal);

        // 3. Walk to (2,0) and unlock/open the east door: immediately reveals (3,0), (4,0), (5,0) beyond the doorway!
        runner.Execute("east", DeterministicRandom.Shared);
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.False(runner.Lighting.EvaluateMapVisibility().IsExplored(4, 0));
        runner.Execute("open east", DeterministicRandom.Shared);
        AreaMapVisibility opened = runner.Lighting.EvaluateMapVisibility();
        Assert.True(opened.IsVisible(3, 0));
        Assert.True(opened.IsVisible(5, 0));
        Assert.True(opened.IsExplored(5, 0));

        // 4. Walk far east to (5,0): (0,0) leaves current radius 4 -> transitions from 'v' (visible) to 'e' (explored)!
        runner.Execute("east", DeterministicRandom.Shared);
        runner.Execute("east", DeterministicRandom.Shared);
        runner.Execute("east", DeterministicRandom.Shared);
        AreaMapVisibility farEast = runner.Lighting.EvaluateMapVisibility();
        Assert.True(farEast.IsVisible(5, 0));
        Assert.False(farEast.IsVisible(0, 0));
        Assert.True(farEast.IsExplored(0, 0));

        // `map` CLI command renders the FoW-filtered ASCII map.
        IReadOnlyList<PlayFact> mapFacts = runner.Execute("map", DeterministicRandom.Shared);
        Assert.Contains(mapFacts, f => f is TextFact t && t.Text.Contains(">>", StringComparison.Ordinal));

        // 5. Save & load round-trip preserves ExploredCells verbatim (including across areas).
        runner.Execute("act visit_plains", DeterministicRandom.Shared);
        AreaMapVisibility plainsVis = runner.Lighting.EvaluateMapVisibility();
        Assert.True(plainsVis.IsVisible(0, 1));
        Assert.True(plainsVis.IsVisible(2, 1)); // facing cliff face is visible
        Assert.False(plainsVis.IsVisible(3, 1)); // behind cliff is blocked by blocks_sight!

        string savedJson = SaveFile.ToJson(runner.State, set);
        Assert.Contains("\"explored_cells\"", savedJson, StringComparison.Ordinal);

        List<ModuleDiagnostic> saveProblems = [];
        CampaignState? loadedState = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "fow-save.json", set, saveProblems);
        Assert.Empty(saveProblems);
        Assert.NotNull(loadedState);
        CampaignRunner resumed = new(set.Rules!, loadedState!);
        Definition cryptArea = set.Rules!.Find(DefinitionTypes.Area, "fow-camp:torch_crypt", out _)!;
        Assert.Contains((0, 0), resumed.State.ExploredCellsIn(cryptArea));
        Assert.Contains((5, 0), resumed.State.ExploredCellsIn(cryptArea));
        Assert.True(resumed.Lighting.EvaluateMapVisibility().IsExplored(0, 1));
        Assert.False(resumed.Lighting.EvaluateMapVisibility().IsExplored(3, 1));

        // 6. Area with fog_of_war: "none" disables FoW and reveals the entire map immediately.
        resumed.Execute("act visit_town", DeterministicRandom.Shared);
        AreaMapVisibility townVis = resumed.Lighting.EvaluateMapVisibility();
        Assert.False(townVis.Enabled);
        Assert.True(townVis.IsVisible(2, 1));
        Assert.True(townVis.IsExplored(2, 1));

        // 7. Live SessionProjection exposes FoW-filtered `map` and 3-state `mapFog` ('u'/'e'/'v').
        string rulesPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "fow-rules"), scratch);
        string artPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "fow-art"), scratch);
        string campPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "fow-camp"), scratch);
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

            session.Runner!.Execute("cast 1 light", DeterministicRandom.Shared);
            session.Runner.Execute("east", DeterministicRandom.Shared);
            session.Runner.Execute("east", DeterministicRandom.Shared);
            session.Runner.Execute("open east", DeterministicRandom.Shared);
            session.Runner.Execute("east", DeterministicRandom.Shared);
            session.Runner.Execute("east", DeterministicRandom.Shared);
            session.Runner.Execute("east", DeterministicRandom.Shared);

            JsonObject projection = SessionProjection.Build(session);
            JsonObject mapFog = projection["mapFog"]!.AsObject();
            Assert.True(mapFog["enabled"]!.GetValue<bool>());
            Assert.Equal(6, mapFog["width"]!.GetValue<int>());
            Assert.Equal(2, mapFog["height"]!.GetValue<int>());
            string row0 = mapFog["rows"]!.AsArray()[0]!.GetValue<string>();
            Assert.Equal('e', row0[0]); // (0,0) remembered explored
            Assert.Equal('v', row0[5]); // (5,0) currently visible
            string row1 = mapFog["rows"]!.AsArray()[1]!.GetValue<string>();
            Assert.Equal('u', row1[0]); // (0,1) walled-off unseen room

            session.Runner.Execute("act visit_town", DeterministicRandom.Shared);
            JsonObject townProj = SessionProjection.Build(session);
            Assert.False(townProj["mapFog"]!["enabled"]!.GetValue<bool>());
        });
    }

    [Fact]
    public void FogOfWarSchemaAndValidationCoverAreaAndCampaignFields()
    {
        using TempModules scratch = new();
        WriteFogFixture(scratch.Root);

        using StringWriter areaSchema = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "area"], areaSchema, scratch.Root));
        Assert.Contains("fog_of_war", areaSchema.ToString(), StringComparison.Ordinal);
        Assert.Contains("sight_radius", areaSchema.ToString(), StringComparison.Ordinal);

        using StringWriter campSchema = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "campaign"], campSchema, scratch.Root));
        Assert.Contains("fog_of_war", campSchema.ToString(), StringComparison.Ordinal);
        Assert.Contains("sight_radius", campSchema.ToString(), StringComparison.Ordinal);

        string campFile = Path.Combine(scratch.Root, "fow-camp", "campaign.json");
        string original = File.ReadAllText(campFile);

        File.WriteAllText(campFile, original.Replace("\"sight_radius\": 3,", "\"sight_radius\": 0,"));
        ModuleSet badAreaRadius = ModuleLoader.Load(Path.Combine(scratch.Root, "fow-camp"), [scratch.Root]);
        Assert.False(badAreaRadius.IsValid);
        Assert.Contains(badAreaRadius.Diagnostics, d => d.Rule == "area.sight_radius");

        File.WriteAllText(campFile, original.Replace("\"starting_party\": [\"hero\"],", "\"starting_party\": [\"hero\"], \"sight_radius\": 0,"));
        ModuleSet badCampRadius = ModuleLoader.Load(Path.Combine(scratch.Root, "fow-camp"), [scratch.Root]);
        Assert.False(badCampRadius.IsValid);
        Assert.Contains(badCampRadius.Diagnostics, d => d.Rule == "campaign.sight_radius");
    }

    [Fact]
    public void LookAndLocateSpellOmitHostilesOutsideCurrentFogVisibilityAndRevealWhenInSight()
    {
        using TempModules scratch = new();

        string rulesDir = Path.Combine(scratch.Root, "fog-look-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "fog-look-rules", "kind": "ruleset", "version": "1.0.0", "title": "Fog Look Rules", "requires": [], "provenance": "Original test fixture." }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 30, "default": 12 },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "derived", "id": "defense", "name": "Defense", "value": "10" },
              { "type": "derived", "id": "move_speed", "name": "Move", "value": "3" },
              { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true },
              { "type": "track", "id": "mp", "name": "Mana", "max": "10" },
              {
                "type": "spell",
                "id": "peer",
                "name": "Peer",
                "lists": { "scout": 1 },
                "range": "Area",
                "duration": "Instantaneous",
                "area": "Party",
                "casting_time": "Field",
                "cost": { "mp": "1" },
                "field": {
                  "target": "none",
                  "locate": true,
                  "text": "You survey the hall."
                },
                "description": "Locates the party and visible surroundings."
              },
              {
                "type": "action",
                "id": "claw",
                "name": "Claw",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "1",
                "always": [{ "op": "damage", "track": "hp", "amount": "1", "damage_type": "physical" }]
              },
              {
                "type": "monster",
                "id": "goblin",
                "name": "Hall Goblin",
                "xp": 15,
                "tracks": { "hp": "10" },
                "stats": { "might": 10, "defense": 10, "move_speed": 3 },
                "actions": [{ "action": "claw" }]
              },
              {
                "type": "combat",
                "id": "skirmish",
                "name": "Skirmish",
                "initiative": "1d10",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "round_seconds": 6,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "track": "hp",
                "defeated": "self.hp <= 0"
              },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "default": true,
                "attributes": ["might"],
                "attribute_roll": "3d6",
                "assignment": "in-order"
              },
              {
                "type": "class",
                "id": "scout",
                "name": "Scout",
                "levels": [{ "xp": 0, "hp": "24" }]
              }
            ]
            """);

        string artDir = Path.Combine(scratch.Root, "fog-look-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            { "format": 1, "id": "fog-look-art", "kind": "assets", "version": "1.0.0", "title": "Fog Look Art", "requires": [], "provenance": "Original test fixture." }
            """);
        File.WriteAllBytes(Path.Combine(artDir, "goblin.png"), SolidPng(16, 16, 40, 160, 40));
        File.WriteAllText(Path.Combine(artDir, "assets.json"), """
            [
              { "type": "asset", "id": "goblin_sprite", "media": "sheet", "file": "goblin.png", "frame_size": [16, 16], "faces": "left", "height": 0.9 }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "fog-look-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "fog-look-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Fog Look Trial",
              "provenance": "Original test fixture.",
              "requires": [
                { "id": "fog-look-rules", "version": "^1.0.0" },
                { "id": "fog-look-art", "version": "^1.0.0" }
              ]
            }
            """);
        // Open corridor with fog_of_war: "explored", sight_radius: 1, NO lighting object, and a hostile 2 cells away at [2, 0].
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Ari",
                  "creation": "fog-look-rules:standard",
                  "levels": [{ "class": "fog-look-rules:scout", "gain": 24 }],
                  "experience": 0,
                  "attributes": { "might": 12 },
                  "tracks": { "hp": { "current": 24, "max": 24 }, "mp": { "current": 10, "max": 10 } },
                  "balances": { "gold": 50 },
                  "equipment": [],
                  "pack": [],
                  "spells": ["fog-look-rules:peer"],
                  "conditions": []
                }
              },
              {
                "type": "area",
                "id": "mist_hall",
                "name": "Mist Hall",
                "view": "first_person",
                "fog_of_war": "explored",
                "sight_radius": 1,
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+--+--+--+"
                ],
                "actors": [
                  {
                    "id": "hall_goblin",
                    "name": "Hall Goblin",
                    "sprite": "fog-look-art:goblin_sprite",
                    "at": [2, 0],
                    "movement": "still",
                    "monster": "fog-look-rules:goblin",
                    "aggro_range": 4
                  }
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Fog Look Trial",
                "start": { "area": "mist_hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        CampaignRunner runner = Start(set);

        // 1. At [0, 0] with sight_radius: 1, [2, 0] is unseen -> neither `look` nor `cast 1 peer` (locate:true) discloses Hall Goblin!
        Assert.False(runner.Lighting.EvaluateMapVisibility().IsVisible(2, 0));
        Assert.Empty(runner.VisibleHostiles());

        LookFact hiddenLook = Assert.Single(runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.DoesNotContain(hiddenLook.Sides, s => s.Contains("Hall Goblin", StringComparison.Ordinal));

        LookFact hiddenLocate = Assert.Single(runner.Execute("cast 1 peer", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.DoesNotContain(hiddenLocate.Sides, s => s.Contains("Hall Goblin", StringComparison.Ordinal));

        // 2. Step east to [1, 0]: [2, 0] is now within sight_radius 1 -> both `look` and `cast 1 peer` disclose Hall Goblin!
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.True(runner.Lighting.EvaluateMapVisibility().IsVisible(2, 0));
        Assert.Single(runner.VisibleHostiles());

        LookFact visibleLook = Assert.Single(runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.Contains(visibleLook.Sides, s => s.Contains("Hall Goblin", StringComparison.Ordinal));

        LookFact visibleLocate = Assert.Single(runner.Execute("cast 1 peer", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.Contains(visibleLocate.Sides, s => s.Contains("Hall Goblin", StringComparison.Ordinal));

        // 3. Step back west to [0, 0]: [2, 0] is now explored ('e') but NOT currently visible ('v') -> hostile omitted again!
        runner.Execute("west", DeterministicRandom.Shared);
        AreaMapVisibility backVis = runner.Lighting.EvaluateMapVisibility();
        Assert.True(backVis.IsExplored(2, 0));
        Assert.False(backVis.IsVisible(2, 0));
        Assert.Empty(runner.VisibleHostiles());

        LookFact exploredLook = Assert.Single(runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.DoesNotContain(exploredLook.Sides, s => s.Contains("Hall Goblin", StringComparison.Ordinal));
    }
}
