using System.Text.Json;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Generation;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Generation;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;

namespace RustyTales.Tests;

/// <summary>
/// Focused regressions for:
/// <list type="bullet">
///   <item>Continuous 3D <c>talk</c> &amp; <c>ask</c> against <c>area.actors</c> (including <c>d == 0</c>), plus <c>turn &lt;compass&gt;</c> and <c>move &lt;compass&gt; [steps]</c>.</item>
///   <item>#11978: Variable corridor width (<c>width</c>, <c>loop_width</c>, <c>wide_doors</c>) on <c>connect</c> and <c>shortcut</c> generator steps.</item>
///   <item>#11979: Port-snapped modular room kitbashing (<c>mode: "snap"</c>) and coarse-grid RDB dungeon-block assembly (<c>mode: "grid"</c>) via <c>assemble_blocks</c>.</item>
/// </list>
/// </summary>
public sealed class ContinuousActorsAndProcgenBlocksTests
{
    private static string WriteModuleFiles(TempModules scratch, string id, string manifest, params (string Path, string Content)[] files)
    {
        string dir = Path.Combine(scratch.Root, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "module.json"), manifest);
        foreach ((string rel, string content) in files)
        {
            string full = Path.Combine(dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        return dir;
    }

    private static ModuleSet LoadValid(string moduleDir, params string[] searchRoots)
    {
        ModuleSet set = ModuleLoader.Load(moduleDir, searchRoots);
        Assert.Empty(set.Diagnostics);
        return set;
    }

    private static byte[] SolidPng(int w, int h, byte r, byte g, byte b) =>
        RuntimeTileMutationTests.SolidPng(w, h, r, g, b);

    private static string Glyphs(GenCanvas c) =>
        string.Join('\n', Enumerable.Range(0, c.Height).Select(y => new string(Enumerable.Range(0, c.Width).Select(x => c.TerrainAt(x, y).Glyph).ToArray())));

    [Fact]
    public void ContinuousTalkAndAskSupportAreaActorsTurnCompassAndMoveCompass()
    {
        using TempModules scratch = new();
        string artDir = WriteModuleFiles(
            scratch,
            "cont-art",
            """{ "format": 1, "id": "cont-art", "kind": "assets", "version": "0.1.0", "title": "Cont Art", "requires": [], "provenance": "Test fixture." }""",
            ("art.json", """
            [
              { "type": "asset", "id": "npc_img", "media": "sheet", "file": "img/npc.png", "frame_size": [4, 4], "faces": "right", "height": 1.0 }
            ]
            """));
        Directory.CreateDirectory(Path.Combine(artDir, "img"));
        File.WriteAllBytes(Path.Combine(artDir, "img", "npc.png"), SolidPng(4, 4, 210, 190, 170));

        WriteModuleFiles(
            scratch,
            "cont-rules",
            """{ "format": 1, "id": "cont-rules", "kind": "ruleset", "version": "0.1.0", "title": "Cont Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "avatar", "name": "Avatar", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] }
            ]
            """));

        string campDir = WriteModuleFiles(
            scratch,
            "cont-camp",
            """{ "format": 1, "id": "cont-camp", "kind": "campaign", "version": "0.1.0", "title": "Cont Camp", "requires": [{ "id": "cont-rules", "version": "^0.1.0" }, { "id": "cont-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              {
                "type": "npc",
                "id": "stranger",
                "character": {
                  "name": "Stranger",
                  "creation": "cont-rules:std",
                  "levels": [{ "class": "cont-rules:avatar", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "event",
                "id": "mischief_ask",
                "kind": "ask",
                "speaker": "Mischief",
                "text": "Greetings, traveler!",
                "suggested": ["sacrifice", "job"],
                "topics": [
                  { "keywords": ["sacrifice"], "text": "Give freely of thyself." },
                  { "keywords": ["job"], "text": "I tend the courtyard." }
                ]
              },
              {
                "type": "area",
                "id": "courtyard",
                "name": "Courtyard",
                "clock": { "mode": "turn" },
                "continuous": { "bounds": { "min": [0, 0, 0], "max": [12, 12, 4] }, "controls": "fps", "step_stride": 1.0 },
                "actors": [
                  { "id": "mischief", "name": "Mischief", "at": [3, 3], "sprite": "cont-art:npc_img", "movement": "still", "event": "mischief_ask" }
                ],
                "entries": { "start": { "at": [3, 3], "facing": "north", "pos": [3.23, 3.14, 0.0], "yaw": 0 } }
              },
              { "type": "campaign", "id": "main", "name": "Cont Test", "party": { "min": 1, "max": 1 }, "clock": { "step_ms": 50, "mode": "turn" }, "start": { "area": "courtyard", "entry": "start" }, "starting_party": ["stranger"] }
            ]
            """));

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = new(rules, state) { SpatialBackend = new EngineSpatialBackend(engine.Spatial) };
            runner.Begin(DeterministicRandom.Shared);

            // 1. Standing directly on Mischief (d == 0): `ask mischief about sacrifice` works instead of refusing!
            List<PlayFact> askFacts = runner.Execute("ask mischief about sacrifice", DeterministicRandom.Shared);
            Assert.Empty(askFacts.OfType<RefusedFact>());
            Assert.Contains(askFacts.OfType<TextFact>(), t => t.Text.Contains("Give freely of thyself.", StringComparison.Ordinal));
            runner.Execute("bye", DeterministicRandom.Shared);

            // 2. `talk mischief` AND bare `talk` work for standard `area.actors` in continuous 3D areas!
            List<PlayFact> namedTalk = runner.Execute("talk mischief", DeterministicRandom.Shared);
            Assert.Empty(namedTalk.OfType<RefusedFact>());
            Assert.Contains(namedTalk.OfType<AskFact>(), a => a.Speaker == "Mischief");
            runner.Execute("bye", DeterministicRandom.Shared);

            List<PlayFact> bareTalk = runner.Execute("talk", DeterministicRandom.Shared);
            Assert.Empty(bareTalk.OfType<RefusedFact>());
            Assert.Contains(bareTalk.OfType<AskFact>(), a => a.Speaker == "Mischief");
            runner.Execute("bye", DeterministicRandom.Shared);

            // 3. `turn east` turns IN PLACE without changing X/Y!
            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(state.Domains);
            double xBeforeTurn = pose.X;
            double yBeforeTurn = pose.Y;
            List<PlayFact> turnFacts = runner.Execute("turn east", DeterministicRandom.Shared);
            Assert.Empty(turnFacts.OfType<RefusedFact>());
            Assert.Equal(90.0, pose.Yaw, 2);
            Assert.Equal(xBeforeTurn, pose.X, 3);
            Assert.Equal(yBeforeTurn, pose.Y, 3);

            // 4. `move east 2` moves east 2 strides instead of falling through to inventory `move`!
            List<PlayFact> moveFacts = runner.Execute("move east 2", DeterministicRandom.Shared);
            Assert.Empty(moveFacts.OfType<RefusedFact>());
            Assert.True(pose.X > xBeforeTurn + 1.5, $"Expected `move east 2` to advance X by ~2m, got {pose.X - xBeforeTurn:F2}m");
        });
    }

    [Fact]
    public void ConnectAndShortcutSupportVariableCorridorWidthDeterministically()
    {
        using TempModules scratch = new();
        WriteModuleFiles(
            scratch,
            "wcorr-art",
            """{ "format": 1, "id": "wcorr-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test fixture." }""");
        WriteModuleFiles(
            scratch,
            "wcorr-rules",
            """{ "format": 1, "id": "wcorr-rules", "kind": "ruleset", "version": "0.1.0", "title": "Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "marine", "name": "Marine", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] }
            ]
            """));

        string campDir = WriteModuleFiles(
            scratch,
            "wcorr-camp",
            """{ "format": 1, "id": "wcorr-camp", "kind": "extension", "version": "0.1.0", "title": "Wide Corr", "requires": [{ "id": "wcorr-rules", "version": "^0.1.0" }, { "id": "wcorr-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              {
                "type": "generator",
                "id": "wide_halls",
                "size": [28, 22],
                "terrain": {
                  "rock": { "glyph": "#", "solid": true },
                  "floor": { "glyph": "." }
                },
                "attempts": 5,
                "layers": [
                  { "id": "rooms", "step": "rooms", "count": "4", "width": [4, 5], "height": [4, 5], "terrain": "floor", "spacing": 3, "feature": "room" },
                  { "id": "avenues", "step": "connect", "terrain": "floor", "width": 3, "loop_width": 1, "loops": 0.4, "doors": 0.5, "wide_doors": "open" },
                  { "id": "entry", "step": "place", "feature": "entry" },
                  { "id": "exit", "step": "place", "feature": "exit", "pick": "best", "weight": "cell.distance.entry" },
                  { "id": "flank", "step": "shortcut", "from": "exit", "to": "entry", "terrain": "floor", "edge": "one_way", "width": 2, "count": 1 }
                ],
                "require": [{ "connected": ["entry", "exit"] }],
                "emit": {
                  "view": "first_person",
                  "entries": { "start": "entry" }
                }
              }
            ]
            """));

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition gen = rules.OfType(DefinitionTypes.Generator).Single();

        GenResult runA = GeneratorRunner.Run(rules, new GenRequest(gen, 42, "w1"), DeterministicRandom.Shared);
        GenResult runB = GeneratorRunner.Run(rules, new GenRequest(gen, 42, "w1"), DeterministicRandom.Shared);
        Assert.Equal(Glyphs(runA.Canvas), Glyphs(runB.Canvas));

        // Outer canvas border stays completely solid (never carved by corridor widening).
        GenCanvas c = runA.Canvas;
        for (int x = 0; x < c.Width; x++)
        {
            Assert.True(c.TerrainAt(x, 0).Solid);
            Assert.True(c.TerrainAt(x, c.Height - 1).Solid);
        }

        for (int y = 0; y < c.Height; y++)
        {
            Assert.True(c.TerrainAt(0, y).Solid);
            Assert.True(c.TerrainAt(c.Width - 1, y).Solid);
        }

        // Verify corridor cells (region == 0, passable) form widened 2x2+ stretches (width 3 avenues!).
        int wideCorridorBlocks = 0;
        for (int y = 1; y < c.Height - 2; y++)
        {
            for (int x = 1; x < c.Width - 2; x++)
            {
                if (c.Passable(x, y) && c.RegionAt(x, y) == 0
                    && c.Passable(x + 1, y) && c.RegionAt(x + 1, y) == 0
                    && c.Passable(x, y + 1) && c.RegionAt(x, y + 1) == 0
                    && c.Passable(x + 1, y + 1) && c.RegionAt(x + 1, y + 1) == 0)
                {
                    wideCorridorBlocks++;
                }
            }
        }

        Assert.True(wideCorridorBlocks >= 2, $"Expected widened 3-cell corridor spans to create 2x2 corridor blocks, found {wideCorridorBlocks}.");
    }

    [Fact]
    public void AssembleBlocksSnapModeKitbashesVariableSizeRoomsWithDepthRolesLockedDoorsAndCaps()
    {
        using TempModules scratch = new();
        WriteModuleFiles(
            scratch,
            "snap-art",
            """{ "format": 1, "id": "snap-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test fixture." }""");
        WriteModuleFiles(
            scratch,
            "snap-rules",
            """{ "format": 1, "id": "snap-rules", "kind": "ruleset", "version": "0.1.0", "title": "Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "bot", "name": "Bot", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "item", "id": "keycard", "name": "Red Keycard", "kind": "key", "cost": 0, "currency": "coin", "weight": 0 }
            ]
            """));

        string campDir = WriteModuleFiles(
            scratch,
            "snap-camp",
            """{ "format": 1, "id": "snap-camp", "kind": "extension", "version": "0.1.0", "title": "Snap Camp", "requires": [{ "id": "snap-rules", "version": "^0.1.0" }, { "id": "snap-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              {
                "type": "fragment",
                "id": "airlock_start",
                "role": "start",
                "safe_zone": true,
                "tags": ["airlock"],
                "rows": [
                  "##...##",
                  "#.....#",
                  "#..S..#",
                  "#.....#",
                  "##...##"
                ],
                "legend": { "#": "wall", ".": "floor", "S": "floor" },
                "features": { "S": "entry" },
                "ports": [
                  { "edge": "north", "offset": 2, "width": 3, "kind": "avenue" },
                  { "edge": "south", "offset": 2, "width": 3, "kind": "avenue" }
                ]
              },
              {
                "type": "fragment",
                "id": "hub_cross",
                "role": "interior",
                "rows": [
                  "##...##",
                  "#.....#",
                  ".......",
                  ".......",
                  ".......",
                  "#.....#",
                  "##...##"
                ],
                "legend": { "#": "wall", ".": "floor" },
                "channels": { "ceiling": { ".": 8 } },
                "ports": [
                  { "edge": "north", "offset": 2, "width": 3, "kind": "avenue" },
                  { "edge": "south", "offset": 2, "width": 3, "kind": "avenue" },
                  { "edge": "east", "offset": 2, "width": 3, "kind": "avenue" },
                  { "edge": "west", "offset": 2, "width": 3, "kind": "avenue" }
                ]
              },
              {
                "type": "fragment",
                "id": "reactor_exit",
                "role": "exit",
                "tags": ["reactor"],
                "rows": [
                  "#####",
                  "#...#",
                  "#.E.#",
                  "#...#",
                  "#...#"
                ],
                "legend": { "#": "wall", ".": "floor", "E": "floor" },
                "features": { "E": "exit" },
                "ports": [
                  { "edge": "south", "offset": 1, "width": 3, "kind": "avenue" }
                ]
              },
              {
                "type": "fragment",
                "id": "alcove_cap",
                "role": "cap",
                "rows": [
                  "#####",
                  "#...#",
                  "#...#"
                ],
                "legend": { "#": "wall", ".": "floor" },
                "ports": [
                  { "edge": "south", "offset": 1, "width": 3, "kind": "avenue", "door": "open" }
                ]
              },
              {
                "type": "generator",
                "id": "mars_bunker",
                "size": [40, 40],
                "terrain": {
                  "wall": { "glyph": "#", "solid": true },
                  "floor": { "glyph": "." }
                },
                "attempts": 15,
                "layers": [
                  {
                    "id": "kitbash",
                    "step": "assemble_blocks",
                    "mode": "snap",
                    "count": "5",
                    "rotate": true,
                    "connect_loops": true,
                    "doors": 0.5,
                    "locked_doors": "1",
                    "locked_door_fields": { "locked": true, "key": "snap-rules:keycard" },
                    "block_feature": "room",
                    "fragments": [
                      { "fragment": "airlock_start", "role": "start" },
                      { "fragment": "hub_cross", "weight": 3, "max": 4 },
                      { "fragment": "reactor_exit", "role": "exit", "min": 1, "max": 1, "min_depth": 2 },
                      { "fragment": "alcove_cap", "role": "cap", "weight": 1 }
                    ]
                  },
                  {
                    "id": "key_drop",
                    "step": "place",
                    "feature": "key_item",
                    "count": "1",
                    "where": "cell.value.safe_zone == 0 and cell.value.block_depth >= 1"
                  }
                ],
                "require": [
                  { "separated_by_locked_door": ["entry", "exit"], "message": "exit must sit behind locked progression door" }
                ],
                "emit": {
                  "view": "first_person",
                  "entries": { "start": "entry" }
                }
              }
            ]
            """));

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition gen = rules.OfType(DefinitionTypes.Generator).Single();

        GenResult runA = GeneratorRunner.Run(rules, new GenRequest(gen, 7, "s1"), DeterministicRandom.Shared);
        GenResult runB = GeneratorRunner.Run(rules, new GenRequest(gen, 7, "s1"), DeterministicRandom.Shared);
        Assert.Equal(Glyphs(runA.Canvas), Glyphs(runB.Canvas));

        GenCanvas c = runA.Canvas;
        Assert.Equal(1, c.CountFeatures("entry"));
        Assert.Equal(1, c.CountFeatures("exit"));
        Assert.Equal(1, c.CountFeatures("key_item"));

        // Entry cell carries safe_zone == 1 and tag_airlock == 1; key_item placed outside safe_zone at depth >= 1!
        GenFeature entry = c.Features.First(f => f.Kind == "entry");
        Assert.Equal(Fixed.One, c.ChannelAt("safe_zone", entry.X, entry.Y));
        Assert.Equal(Fixed.One, c.ChannelAt("tag_airlock", entry.X, entry.Y));

        GenFeature key = c.Features.First(f => f.Kind == "key_item");
        Assert.Equal(0, c.ChannelAt("safe_zone", key.X, key.Y));
        Assert.True(c.ChannelAt("block_depth", key.X, key.Y) >= Fixed.One);
    }

    [Fact]
    public void AssembleBlocksGridModeTilesUniformDungeonBlocksWithBorderSealingAndChannels()
    {
        using TempModules scratch = new();
        WriteModuleFiles(
            scratch,
            "rdb-art",
            """{ "format": 1, "id": "rdb-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test fixture." }""");
        WriteModuleFiles(
            scratch,
            "rdb-rules",
            """{ "format": 1, "id": "rdb-rules", "kind": "ruleset", "version": "0.1.0", "title": "Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "knight", "name": "Knight", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] }
            ]
            """));

        string campDir = WriteModuleFiles(
            scratch,
            "rdb-camp",
            """{ "format": 1, "id": "rdb-camp", "kind": "extension", "version": "0.1.0", "title": "RDB Camp", "requires": [{ "id": "rdb-rules", "version": "^0.1.0" }, { "id": "rdb-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              {
                "type": "fragment",
                "id": "blk_start",
                "role": "start",
                "safe_zone": true,
                "rows": [
                  "##.##",
                  "#...#",
                  "..S..",
                  "#...#",
                  "##.##"
                ],
                "legend": { "#": "stone", ".": "floor", "S": "floor" },
                "features": { "S": "entry" },
                "ports": [
                  { "edge": "north", "offset": 2, "width": 1, "kind": "portal" },
                  { "edge": "south", "offset": 2, "width": 1, "kind": "portal" },
                  { "edge": "east", "offset": 2, "width": 1, "kind": "portal" },
                  { "edge": "west", "offset": 2, "width": 1, "kind": "portal" }
                ]
              },
              {
                "type": "fragment",
                "id": "blk_wet_crypt",
                "role": "hazard",
                "ambient_zone": "flooded",
                "rows": [
                  "##.##",
                  "#~.~#",
                  "..T..",
                  "#~.~#",
                  "##.##"
                ],
                "legend": { "#": "stone", ".": "floor", "~": "floor", "T": "floor" },
                "features": { "T": "treasure" },
                "channels": { "water_level": { "~": 2, ".": 0 } },
                "ports": [
                  { "edge": "north", "offset": 2, "width": 1, "kind": "portal" },
                  { "edge": "south", "offset": 2, "width": 1, "kind": "portal" },
                  { "edge": "east", "offset": 2, "width": 1, "kind": "portal" },
                  { "edge": "west", "offset": 2, "width": 1, "kind": "portal" }
                ]
              },
              {
                "type": "fragment",
                "id": "blk_border_cap",
                "role": "border",
                "rows": [
                  "#####",
                  "#...#",
                  "#...#",
                  "#...#",
                  "##.##"
                ],
                "legend": { "#": "stone", ".": "floor" },
                "ports": [
                  { "edge": "south", "offset": 2, "width": 1, "kind": "portal", "door": "open" }
                ]
              },
              {
                "type": "generator",
                "id": "rdb_crypt",
                "size": [26, 26],
                "terrain": {
                  "stone": { "glyph": "#", "solid": true },
                  "floor": { "glyph": "." }
                },
                "attempts": 5,
                "layers": [
                  {
                    "id": "blocks",
                    "step": "assemble_blocks",
                    "mode": "grid",
                    "cols": "2",
                    "rows": "2",
                    "block_size": [5, 5],
                    "rotate": true,
                    "doors": 0.5,
                    "fragments": [
                      { "fragment": "blk_start", "role": "start" },
                      { "fragment": "blk_wet_crypt", "role": "hazard", "min": 2, "weight": 2 },
                      { "fragment": "blk_border_cap", "role": "border", "weight": 1 }
                    ]
                  }
                ],
                "require": [{ "connected": ["entry", "treasure"] }],
                "emit": {
                  "view": "first_person",
                  "entries": { "start": "entry" }
                }
              }
            ]
            """));

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition gen = rules.OfType(DefinitionTypes.Generator).Single();

        GenResult run = GeneratorRunner.Run(rules, new GenRequest(gen, 11, "g1"), DeterministicRandom.Shared);
        GenCanvas c = run.Canvas;
        Assert.Equal(1, c.CountFeatures("entry"));
        Assert.True(c.CountFeatures("treasure") >= 2);

        // Verify flooded water_level channel and ambient_flooded channel were stamped onto hazard blocks!
        bool hasWaterLevel = false;
        bool hasAmbient = false;
        for (int y = 0; y < c.Height; y++)
        {
            for (int x = 0; x < c.Width; x++)
            {
                if (c.ChannelAt("water_level", x, y) == Fixed.From(2)) hasWaterLevel = true;
                if (c.ChannelAt("ambient_flooded", x, y) == Fixed.One) hasAmbient = true;
            }
        }

        Assert.True(hasWaterLevel, "Expected block-local water_level channel to be stamped on hazard blocks.");
        Assert.True(hasAmbient, "Expected ambient_flooded channel to be stamped on hazard blocks.");
    }
}
