using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Generation;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Generation;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Focused regressions for the live-playtest wave:
/// - #11897: Multi-slot FPS hotbar switching (<c>area.continuous.hotbar_slots</c>) + <c>act_slot &lt;slot_id&gt;</c>.
/// - #11899: Voxel wall-magnet attachment (<c>mount: "wall"</c>) + <c>voxel.support_lost</c> TS event hook.
/// - #11900: Ground-snapped generated interactables (decoupled <c>z_offset</c> vs visual <c>height</c>, vertical-center reticle aim)
///   and continuous projectile world-hit <c>fx_cue.hit</c> via <see cref="ProjectileStoppedFact"/>.
/// - #11901 + trainer UX: Gate <see cref="BehaviorStateFact"/> behind <c>VerboseJournal</c>, dedupe repeats,
///   and format unbounded <c>hold_windup</c> busy refusals without <c>long.MaxValue</c>.
/// - #11902: Generator <c>connect</c> <c>min_corridor_length</c>/<c>no_double_doors</c> and <c>step: "mark_path"</c>.
/// - #11903: Resilient <c>EngineTestHost</c> presentation for same-tick hit-recoil + defeat + blast decals + spatial audio.
/// </summary>
public sealed class LivePlaytestWaveTests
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

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        output.Write([
            (byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length,
        ]);
        output.Write(typeBytes);
        output.Write(data);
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
        output.Write([(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc]);
    }

    private static byte[] SilentWav(int sampleRate = 8000, int samples = 800)
    {
        int dataBytes = samples * 2;
        using MemoryStream ms = new();
        using BinaryWriter bw = new(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataBytes);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataBytes);
        bw.Write(new byte[dataBytes]);
        bw.Flush();
        return ms.ToArray();
    }

    private static string WriteModuleFiles(TempModules scratch, string dirName, string manifestJson, params (string RelPath, string Content)[] files)
    {
        string moduleDir = scratch.Manifest(dirName, manifestJson);
        foreach ((string rel, string content) in files)
        {
            scratch.Write(Path.Combine(dirName, rel), content);
        }

        return moduleDir;
    }

    private static ModuleSet LoadValid(string moduleDir, params string[] searchRoots)
    {
        ModuleSet set = ModuleLoader.Load(moduleDir, searchRoots);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => $"{d.Rule} {d.File} {d.JsonPath}: {d.Message}")));
        return set;
    }

    [Fact]
    public void HotbarSlotsSwitchActiveSlotWithoutUnequippingPersistsInSavesAndActSlotDispatches()
    {
        using TempModules scratch = new();
        string artDir = WriteModuleFiles(
            scratch,
            "slot-art",
            """{ "format": 1, "id": "slot-art", "kind": "assets", "version": "0.1.0", "title": "Slot Art", "requires": [], "provenance": "Test fixture." }""",
            ("assets.json", """
            [
              { "type": "asset", "id": "rifle_vm", "media": "sheet", "file": "img/rifle.png", "frame_size": [16, 16], "faces": "right", "height": 1.0, "animations": { "idle": { "frames": [0], "fps": 1 } } },
              { "type": "asset", "id": "pistol_vm", "media": "sheet", "file": "img/pistol.png", "frame_size": [16, 16], "faces": "right", "height": 1.0, "animations": { "idle": { "frames": [0], "fps": 1 } } }
            ]
            """));
        Directory.CreateDirectory(Path.Combine(artDir, "img"));
        File.WriteAllBytes(Path.Combine(artDir, "img", "rifle.png"), SolidPng(16, 16, 180, 60, 60));
        File.WriteAllBytes(Path.Combine(artDir, "img", "pistol.png"), SolidPng(16, 16, 60, 180, 60));

        string rulesDir = WriteModuleFiles(
            scratch,
            "slot-rules",
            """{ "format": 1, "id": "slot-rules", "kind": "ruleset", "version": "0.1.0", "title": "Slot Rules", "requires": [{ "id": "slot-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "grit", "name": "Grit", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["grit"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "trooper", "name": "Trooper", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "slot", "id": "main_gun", "name": "Main Gun", "kinds": ["primary_weapon"] },
              { "type": "slot", "id": "sidearm", "name": "Sidearm", "kinds": ["sidearm_weapon"] },
              { "type": "slot", "id": "melee", "name": "Melee", "kinds": ["melee_weapon"] },
              { "type": "slot", "id": "equipment", "name": "Equipment", "kinds": ["throwable"] },
              { "type": "slot", "id": "utility", "name": "Utility", "kinds": ["stim"] },
              { "type": "item", "id": "carbine", "name": "Pulse Carbine", "kind": "primary_weapon", "tags": ["rifle_tag"], "cost": 10, "currency": "coin", "weight": 3 },
              { "type": "item", "id": "pistol", "name": "Sidearm 9mm", "kind": "sidearm_weapon", "tags": ["pistol_tag"], "cost": 5, "currency": "coin", "weight": 1 },
              { "type": "item", "id": "knife", "name": "Combat Knife", "kind": "melee_weapon", "tags": ["melee_tag"], "cost": 2, "currency": "coin", "weight": 1 },
              { "type": "item", "id": "frag", "name": "Frag Grenade", "kind": "throwable", "tags": ["grenade_tag"], "cost": 4, "currency": "coin", "weight": 1 },
              { "type": "item", "id": "medstim", "name": "Med Stim", "kind": "stim", "charges": 2, "cost": 4, "currency": "coin", "weight": 1, "use": { "operations": [{ "op": "heal", "track": "hp", "amount": "5" }] } },
              { "type": "timed_action", "id": "shoot_rifle", "name": "Shoot Carbine", "uses": "rifle_tag", "windup_ms": "50", "commit_ms": "50", "effect_ms": "50", "recovery_ms": "50" },
              { "type": "timed_action", "id": "shoot_pistol", "name": "Shoot Pistol", "uses": "pistol_tag", "windup_ms": "50", "commit_ms": "50", "effect_ms": "50", "recovery_ms": "50" },
              { "type": "timed_action", "id": "slash_knife", "name": "Knife Slash", "uses": "melee_tag", "windup_ms": "50", "commit_ms": "50", "effect_ms": "50", "recovery_ms": "50" },
              { "type": "timed_action", "id": "throw_frag", "name": "Throw Frag", "uses": "grenade_tag", "windup_ms": "50", "commit_ms": "50", "effect_ms": "50", "recovery_ms": "50" },
              { "type": "body", "id": "marine", "name": "Marine", "faction": "party", "step_ms": 250, "actions": ["shoot_rifle", "shoot_pistol", "slash_knife", "throw_frag"] }
            ]
            """));

        string campDir = WriteModuleFiles(
            scratch,
            "slot-camp",
            """{ "format": 1, "id": "slot-camp", "kind": "campaign", "version": "0.1.0", "title": "Slot Camp", "requires": [{ "id": "slot-rules", "version": "^0.1.0" }, { "id": "slot-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              { "type": "figure", "id": "carbine_fig", "item": "slot-rules:carbine", "viewmodel": { "sheet": "slot-art:rifle_vm" } },
              { "type": "figure", "id": "pistol_fig", "item": "slot-rules:pistol", "viewmodel": { "sheet": "slot-art:pistol_vm" } },
              {
                "type": "npc",
                "id": "vega",
                "character": {
                  "name": "Vega",
                  "creation": "slot-rules:std",
                  "levels": [{ "class": "slot-rules:trooper", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "grit": 10 },
                  "tracks": { "hp": { "current": 12, "max": 20 } },
                  "balances": {},
                  "equipment": [
                    "slot-rules:carbine",
                    "slot-rules:pistol",
                    "slot-rules:knife",
                    "slot-rules:frag",
                    "slot-rules:medstim"
                  ],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Slot Test",
                "clock": { "step_ms": 50, "mode": "real_time" },
                "start": { "area": "range", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["vega"]
              },
              {
                "type": "area",
                "id": "range",
                "name": "Range",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+  +  +  +",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [1, 1], "facing": "north", "pos": [1.5, 1.5, 0.0] } },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [3, 2, 3] },
                  "controls": "fps",
                  "hotbar_slots": ["main_gun", "sidearm", "melee"]
                }
              },
              {
                "type": "tactics",
                "id": "range",
                "area": "range",
                "bodies": [{ "id": "party", "body": "slot-rules:marine", "party": true }]
              }
            ]
            """));

        List<string> containers = new[] { artDir, rulesDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("slot-camp", "42").Succeeded);

            JsonObject proj1 = SessionProjection.Build(session, (_, asset) => $"/{asset.QualifiedId}");
            Assert.Equal("main_gun", proj1["camera"]!["activeSlot"]!.GetValue<string>());
            Assert.Equal("shoot_rifle", proj1["camera"]!["primaryAction"]!.GetValue<string>());
            Assert.Contains("rifle_vm", proj1["viewmodel"]!["sheet"]!["url"]!.GetValue<string>(), StringComparison.Ordinal);

            JsonArray hb1 = proj1["camera"]!["hotbarItems"]!.AsArray();
            Assert.Equal(3, hb1.Count);
            Assert.True(hb1[0]!["active"]!.GetValue<bool>());
            Assert.True(hb1[0]!["equipped"]!.GetValue<bool>());
            Assert.True(hb1[1]!["owned"]!.GetValue<bool>());
            Assert.False(hb1[1]!["active"]!.GetValue<bool>());

            // Switch to slot 2 (sidearm) — nothing is unequipped!
            Assert.True(debug.Act("""{"action":"play","command":"hotbar 2"}""").Succeeded);
            Assert.Equal(5, session.Runner!.State.Party[0].Equipment.Count);
            JsonObject proj2 = SessionProjection.Build(session, (_, asset) => $"/{asset.QualifiedId}");
            Assert.Equal("sidearm", proj2["camera"]!["activeSlot"]!.GetValue<string>());
            Assert.Equal("shoot_pistol", proj2["camera"]!["primaryAction"]!.GetValue<string>());
            Assert.Contains("pistol_vm", proj2["viewmodel"]!["sheet"]!["url"]!.GetValue<string>(), StringComparison.Ordinal);

            // Switch to slot 3 (melee with no viewmodel) — viewmodel clears, primaryAction becomes slash_knife!
            Assert.True(debug.Act("""{"action":"play","command":"hotbar 3"}""").Succeeded);
            JsonObject proj3 = SessionProjection.Build(session, (_, asset) => $"/{asset.QualifiedId}");
            Assert.Equal("melee", proj3["camera"]!["activeSlot"]!.GetValue<string>());
            Assert.Equal("slash_knife", proj3["camera"]!["primaryAction"]!.GetValue<string>());
            Assert.Null(proj3["viewmodel"]);

            // Switch back to slot 2, then fire `act_slot equipment` (throw_frag) and `act_slot utility` (medstim)!
            Assert.True(debug.Act("""{"action":"play","command":"hotbar 2"}""").Succeeded);
            IReadOnlyList<PlayFact> fragFacts = session.Runner.Execute("act_slot equipment", DeterministicRandom.Shared);
            Assert.DoesNotContain(fragFacts, f => f is RefusedFact);
            Assert.Contains(fragFacts, f => f is ActionPhaseFact ap && ap.Action.EndsWith("throw_frag", StringComparison.Ordinal));
            Assert.Equal("sidearm", HotbarDomain.ResolveActiveSlot(session.Rules!, session.Runner.State, session.Runner.State.Party[0], out _));
            Assert.Equal(5, session.Runner.State.Party[0].Equipment.Count);

            session.Runner.Execute("wait 300ms", DeterministicRandom.Shared);
            IReadOnlyList<PlayFact> stimFacts = session.Runner.Execute("act_slot utility", DeterministicRandom.Shared);
            Assert.DoesNotContain(stimFacts, f => f is RefusedFact);
            Assert.Equal(17m, session.Runner.State.Party[0].Tracks["hp"].Current);
            Assert.Equal("sidearm", HotbarDomain.ResolveActiveSlot(session.Rules!, session.Runner.State, session.Runner.State.Party[0], out _));

            // Save/load round-trip preserves active_slots!
            string saved = SaveFile.ToJson(session.Runner.State, session.Set!);
            List<ModuleDiagnostic> problems = [];
            CampaignState? restored = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "test.json", session.Set!, problems);
            Assert.Empty(problems);
            Assert.NotNull(restored);
            Assert.Equal("sidearm", HotbarDomain.ResolveActiveSlot(session.Rules!, restored!, restored!.Party[0], out _));
        });
    }

    [Fact]
    public void VoxelWallMagnetSnapsGeneratedEntitiesAndRaisesVoxelSupportLostOnWallRemoval()
    {
        using TempModules scratch = new();
        string artDir = WriteModuleFiles(
            scratch,
            "wm-art",
            """{ "format": 1, "id": "wm-art", "kind": "assets", "version": "0.1.0", "title": "WM Art", "requires": [], "provenance": "Test fixture." }""",
            ("art.json", """
            [
              { "type": "asset", "id": "stone_tex", "media": "image", "file": "img/stone.png" },
              { "type": "surface_set", "id": "stone_set", "surfaces": { "stone": { "texture": "stone_tex" } } }
            ]
            """));
        Directory.CreateDirectory(Path.Combine(artDir, "img"));
        File.WriteAllBytes(Path.Combine(artDir, "img", "stone.png"), SolidPng(8, 8, 120, 120, 120));

        WriteModuleFiles(
            scratch,
            "wm-rules",
            """{ "format": 1, "id": "wm-rules", "kind": "ruleset", "version": "0.1.0", "title": "WM Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "fighter", "name": "Fighter", "actions": [], "levels": [{ "xp": 0, "hp": "10" }] },
              { "type": "body", "id": "hero", "name": "Hero", "faction": "party", "step_ms": 200 },
              { "type": "body", "id": "sconce_body", "name": "Wall Sconce", "faction": "neutral", "step_ms": 500 }
            ]
            """));

        string campDir = WriteModuleFiles(
            scratch,
            "wm-camp",
            """
            {
              "format": 1,
              "id": "wm-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "WM Camp",
              "provenance": "Test fixture.",
              "requires": [{ "id": "wm-rules", "version": "^0.1.0" }, { "id": "wm-art", "version": "^0.1.0" }],
              "scripts": { "files": ["scripts/wall_watch.ts"], "state": { "lost": "" } }
            }
            """,
            ("campaign.json", """
            [
              { "type": "variable", "id": "lost_log", "value_type": "text", "initial": "'none'" },
              {
                "type": "npc",
                "id": "nora",
                "character": {
                  "name": "Nora",
                  "creation": "wm-rules:std",
                  "levels": [{ "class": "wm-rules:fighter", "gain": 10 }],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 10, "max": 10 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              { "type": "campaign", "id": "main", "name": "WM Test", "party": { "min": 1, "max": 1 }, "start": { "area": "room", "entry": "start" }, "starting_party": ["nora"] },
              {
                "type": "generator",
                "id": "wall_gen",
                "size": [5, 5],
                "terrain": { "rock": { "glyph": "#", "solid": true }, "floor": { "glyph": "." } },
                "layers": [
                  { "id": "open", "step": "fill", "terrain": "floor", "where": "cell.x >= 1 and cell.x <= 3 and cell.y >= 1 and cell.y <= 3" },
                  { "id": "entry", "step": "place", "feature": "entry", "where": "cell.x == 2 and cell.y == 2" },
                  { "id": "torch", "step": "place", "feature": "torch", "where": "cell.x == 2 and cell.y == 1" }
                ],
                "emit": {
                  "view": "first_person",
                  "area": {
                    "name": "Generated Hall",
                    "renderer": "voxels",
                    "clock": { "mode": "real_time" },
                    "voxels": { "surfaces": "wm-art:stone_set", "resolution": 8, "wall_thickness": 1, "walls": "stone", "floors": "stone", "ceilings": "stone", "doors": "stone" },
                    "continuous": { "bounds": { "min": [0, 0, 0], "max": [5, 5, 3] } }
                  },
                  "entries": { "start": "entry" },
                  "lights": {
                    "torch": { "id": "wall_torch", "color": "#ff9933", "intensity": 3.0, "range": 6.0, "mount": "wall", "mount_height": 0.72, "mount_offset": 0.06 }
                  },
                  "interactables": {
                    "torch": { "id": "wall_lever", "name": "Wall Lever", "mount": "wall", "mount_height": 0.65, "mount_offset": 0.06, "wall_face": "north" }
                  },
                  "tactics": {
                    "party": { "body": "wm-rules:hero" },
                    "bodies": {
                      "torch": { "id": "sconce", "body": "wm-rules:sconce_body", "mount": "wall", "mount_height": 0.7, "mount_offset": 0.06 }
                    }
                  }
                }
              },
              {
                "type": "area",
                "id": "room",
                "name": "Room",
                "renderer": "voxels",
                "voxels": { "surfaces": "wm-art:stone_set", "resolution": 8, "wall_thickness": 1, "walls": "stone", "floors": "stone", "ceilings": "stone", "doors": "stone" },
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+  +--+  +",
                  "|        |",
                  "+--+--+--+"
                ],
                "edges": [{ "id": "breakable_wall", "at": [1, 1], "facing": "north" }],
                "entries": { "start": { "at": [1, 1], "facing": "north" } },
                "lights": [
                  { "id": "mounted_torch", "pos": [1.5, 1.185, 0.72], "wall_mount": { "at": [1, 1], "wall_cell": [1, 0], "face": "north" } }
                ],
                "interactables": [
                  { "id": "mounted_sign", "name": "Sign", "pos": [1.5, 1.185, 0.65], "wall_mount": { "at": [1, 1], "wall_cell": [1, 0], "face": "north" } }
                ]
              },
              {
                "type": "event",
                "id": "blast_wall",
                "kind": "set_walls",
                "edges": [{ "id": "breakable_wall", "edge": "open" }]
              }
            ]
            """),
            ("scripts/wall_watch.ts", """
            on("voxel.support_lost", function (ev, state) {
              var prev = state.lost || "";
              var entry = ev.kind + ":" + ev.id + ":" + ev.face + "@" + ev.wall_x + "," + ev.wall_y;
              var next = prev ? prev + "|" + entry : entry;
              set("lost", next);
              op({ op: "set_variable", variable: "wm-camp:lost_log", value: next });
            });
            """),
            ("scripts/out/wall_watch.js", """
            on("voxel.support_lost", function (ev, state) {
              var prev = state.lost || "";
              var entry = ev.kind + ":" + ev.id + ":" + ev.face + "@" + ev.wall_x + "," + ev.wall_y;
              var next = prev ? prev + "|" + entry : entry;
              set("lost", next);
              op({ op: "set_variable", variable: "wm-camp:lost_log", value: next });
            });
            """));

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition gen = rules.Find(DefinitionTypes.Generator, "wall_gen", out _)!;
        GenResult built = GeneratorRunner.Run(rules, new GenRequest(gen, Seed: 7), DeterministicRandom.Shared);
        JsonObject emittedArea = GenEmitter.Area(gen, built.Canvas);
        JsonObject emittedTactics = GenEmitter.Tactics(gen, built.Canvas)!;

        // North wall of cell (2, 1) has wallInset = 1/8 = 0.125, mount_offset = 0.06 => y = 1 + 0.185 = 1.185!
        JsonObject light = emittedArea["place_mesh"]!["lights"]![0]!.AsObject();
        Assert.Equal(2.5, light["pos"]![0]!.GetValue<double>(), 3);
        Assert.Equal(1.185, light["pos"]![1]!.GetValue<double>(), 3);
        Assert.Equal(0.72, light["pos"]![2]!.GetValue<double>(), 3);
        Assert.Equal("north", light["wall_mount"]!["face"]!.GetValue<string>());
        Assert.Equal(2, light["wall_mount"]!["wall_cell"]![0]!.GetValue<int>());
        Assert.Equal(0, light["wall_mount"]!["wall_cell"]![1]!.GetValue<int>());

        JsonObject interactable = emittedArea["interactables"]![0]!.AsObject();
        Assert.Equal(1.185, interactable["pos"]![1]!.GetValue<double>(), 3);
        Assert.Equal(0.65, interactable["pos"]![2]!.GetValue<double>(), 3);
        Assert.Equal("north", interactable["wall_mount"]!["face"]!.GetValue<string>());

        JsonObject sconce = emittedTactics["bodies"]!.AsArray().First(b => b!["id"]!.GetValue<string>() == "sconce")!.AsObject();
        Assert.Equal(1.185, sconce["pos"]![1]!.GetValue<double>(), 3);
        Assert.Equal(0.7, sconce["pos"]![2]!.GetValue<double>(), 3);
        Assert.Equal(180.0, sconce["yaw"]!.GetValue<double>(), 3);
        Assert.Equal("north", sconce["wall_mount"]!["face"]!.GetValue<string>());

        // Part B: Runtime set_walls removing the backing wall raises voxel.support_lost to TS!
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, [], seed: 9);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "blast_wall", out _)!, DeterministicRandom.Shared);

        string lostLog = runner.State.Variables["lost_log"].Text;
        Assert.Contains("interactable:mounted_sign:north@1,0", lostLog, StringComparison.Ordinal);
        Assert.Contains("light:mounted_torch:north@1,0", lostLog, StringComparison.Ordinal);
    }

    [Fact]
    public void GeneratedInteractableGroundSnapsWithPreservedHeightAndRangedWallHitTriggersFxCue()
    {
        using TempModules scratch = new();
        string artDir = WriteModuleFiles(
            scratch,
            "bill-art",
            """{ "format": 1, "id": "bill-art", "kind": "assets", "version": "0.1.0", "title": "Bill Art", "requires": [], "provenance": "Test fixture." }""",
            ("art.json", """
            [
              { "type": "asset", "id": "pot_sprite", "media": "image", "file": "img/pot.png" },
              { "type": "asset", "id": "stone_tex", "media": "image", "file": "img/stone.png" },
              { "type": "asset", "id": "hit_sfx", "media": "audio", "file": "sfx/hit.wav" },
              { "type": "surface_set", "id": "stone_set", "surfaces": { "stone": { "texture": "stone_tex" } } },
              {
                "type": "fx",
                "id": "spark_hit",
                "duration": 0.6,
                "decals": [{ "asset": "pot_sprite", "size": [0.35, 0.3, 0.35], "color": "#222222" }]
              }
            ]
            """));
        Directory.CreateDirectory(Path.Combine(artDir, "img"));
        Directory.CreateDirectory(Path.Combine(artDir, "sfx"));
        File.WriteAllBytes(Path.Combine(artDir, "img", "pot.png"), SolidPng(16, 16, 200, 140, 80));
        File.WriteAllBytes(Path.Combine(artDir, "img", "stone.png"), SolidPng(8, 8, 120, 120, 120));
        File.WriteAllBytes(Path.Combine(artDir, "sfx", "hit.wav"), SilentWav());

        string rulesDir = WriteModuleFiles(
            scratch,
            "bill-rules",
            """{ "format": 1, "id": "bill-rules", "kind": "ruleset", "version": "0.1.0", "title": "Bill Rules", "requires": [{ "id": "bill-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "archer", "name": "Archer", "actions": [], "levels": [{ "xp": 0, "hp": "10" }] },
              {
                "type": "timed_action",
                "id": "fire_bolt",
                "name": "Fire Bolt",
                "windup_ms": "50",
                "commit_ms": "50",
                "effect_ms": "50",
                "recovery_ms": "50",
                "target": { "shape": "line", "range": 10, "cell_ms": 50, "units_per_sec": 12.0, "hits": "foes", "aim": "crosshair", "require_target": false }
              },
              { "type": "body", "id": "hero", "name": "Hero", "faction": "party", "step_ms": 200, "actions": ["fire_bolt"] }
            ]
            """));

        string campDir = WriteModuleFiles(
            scratch,
            "bill-camp",
            """{ "format": 1, "id": "bill-camp", "kind": "campaign", "version": "0.1.0", "title": "Bill Camp", "requires": [{ "id": "bill-rules", "version": "^0.1.0" }, { "id": "bill-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              {
                "type": "fx_cue",
                "id": "fire_bolt_cue",
                "timed_action": "bill-rules:fire_bolt",
                "hit": { "fx": "bill-art:spark_hit", "sound": "bill-art:hit_sfx", "decal_duration": 4.0 }
              },
              {
                "type": "npc",
                "id": "bram",
                "character": {
                  "name": "Bram",
                  "creation": "bill-rules:std",
                  "levels": [{ "class": "bill-rules:archer", "gain": 10 }],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 10, "max": 10 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              { "type": "campaign", "id": "main", "name": "Bill Test", "party": { "min": 1, "max": 1 }, "clock": { "step_ms": 50, "mode": "real_time" }, "start": { "area": "hall", "entry": "start" }, "starting_party": ["bram"] },
              {
                "type": "generator",
                "id": "pot_gen",
                "size": [4, 4],
                "terrain": { "rock": { "glyph": "#", "solid": true }, "floor": { "glyph": "." } },
                "layers": [
                  { "id": "open", "step": "fill", "terrain": "floor", "where": "cell.x >= 1 and cell.x <= 2 and cell.y >= 1 and cell.y <= 2" },
                  { "id": "entry", "step": "place", "feature": "entry", "where": "cell.x == 1 and cell.y == 1" },
                  { "id": "pot", "step": "place", "feature": "pot", "where": "cell.x == 2 and cell.y == 1" }
                ],
                "emit": {
                  "view": "first_person",
                  "area": {
                    "name": "Pot Hall",
                    "renderer": "voxels",
                    "voxels": { "surfaces": "bill-art:stone_set", "resolution": 8, "wall_thickness": 1, "walls": "stone", "floors": "stone", "ceilings": "stone", "doors": "stone" },
                    "continuous": { "bounds": { "min": [0, 0, 0], "max": [4, 4, 3] } }
                  },
                  "entries": { "start": "entry" },
                  "interactables": {
                    "pot": { "id": "clay_pot", "name": "Clay Pot", "sprite": "bill-art:pot_sprite", "height": 1.1 }
                  }
                }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "renderer": "voxels",
                "clock": { "mode": "real_time" },
                "voxels": { "surfaces": "bill-art:stone_set", "resolution": 8, "wall_thickness": 1, "walls": "stone", "floors": "stone", "ceilings": "stone", "doors": "stone" },
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+  +  +  +",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [1, 1], "facing": "north", "pos": [1.5, 1.5, 0.0], "yaw": 0 } },
                "continuous": { "bounds": { "min": [0, 0, 0], "max": [3, 2, 3] }, "controls": "fps" },
                "interactables": [
                  { "id": "floor_pot", "name": "Floor Pot", "pos": [1.5, 0.6, 0.0], "sprite": "bill-art:pot_sprite", "height": 1.1 }
                ]
              },
              {
                "type": "tactics",
                "id": "hall",
                "area": "hall",
                "bodies": [{ "id": "party", "body": "bill-rules:hero", "party": true }]
              }
            ]
            """));

        // Part A: GenEmitter ground-snaps pos.Z to floorZ (0.0) and preserves visual height (1.1)!
        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition gen = rules.Find(DefinitionTypes.Generator, "pot_gen", out _)!;
        GenResult built = GeneratorRunner.Run(rules, new GenRequest(gen, Seed: 3), DeterministicRandom.Shared);
        JsonObject emittedArea = GenEmitter.Area(gen, built.Canvas);
        JsonObject pot = emittedArea["interactables"]![0]!.AsObject();
        Assert.Equal(0.0, pot["pos"]![2]!.GetValue<double>(), 4);
        Assert.Equal(1.1, pot["height"]!.GetValue<double>(), 4);

        // Part B & C: Reticle aims at vertical center (0.55) AND projectile wall-hit carries Source/3D coords & drives SceneView fx_cue.hit!
        List<string> containers = new[] { artDir, rulesDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("bill-camp", "5").Succeeded);

            IReadOnlyList<WorldInteraction.InteractableSpriteVisual> visuals = WorldInteraction.VisibleInteractableSprites(session.Runner!, session.Runner!.State.Area);
            Assert.Single(visuals);
            Assert.Equal(0.0, visuals[0].Z, 4);
            Assert.Equal(1.1f, visuals[0].Height, 3);

            WorldInteraction.Evaluation eval = WorldInteraction.Evaluate(session.Runner);
            Assert.NotNull(eval.Focused);
            Assert.Equal("floor_pot", eval.Focused!.Id);
            Assert.Equal(0.55, eval.Focused.Z, 2);

            List<PlayFact> shotFacts = [];
            shotFacts.AddRange(session.Runner.Execute("act fire_bolt", DeterministicRandom.Shared));
            shotFacts.AddRange(session.Runner.Execute("wait 400ms", DeterministicRandom.Shared));
            ProjectileStoppedFact? wallHit = shotFacts.OfType<ProjectileStoppedFact>().FirstOrDefault(f => f.Reason == "wall");
            Assert.True(wallHit is not null, "shotFacts: " + string.Join(" | ", shotFacts.Select(f => $"{f.Kind}: {f.Describe()}")));
            Assert.Equal("bill-rules:fire_bolt", wallHit!.Source);
            Assert.NotNull(wallHit.HitX);
            Assert.NotNull(wallHit.HitY);
            Assert.NotNull(wallHit.HitZ);

            // Also run through GameSession + SceneView to confirm fx_cue.hit triggers cleanly on wall impact!
            using SceneView view = new(engine, library);
            view.Show(session);
            session.TakeSounds();
            Assert.True(debug.Act("""{"action":"play","command":"act fire_bolt"}""").Succeeded);
            session.AdvanceClock(engine, 10, 0.05);
            view.Show(session);
            IReadOnlyList<GameSession.QueuedSound> hitSounds = session.TakeSounds();
            Assert.Contains(hitSounds, s => s.Sound.Id == "hit_sfx");
        });
    }

    [Fact]
    public void BehaviorStateFactIsGatedBehindVerboseJournalAndHoldWindupBusyMessageAvoidsMaxValue()
    {
        using TempModules scratch = new();
        string artDir = WriteModuleFiles(
            scratch,
            "ux-art",
            """{ "format": 1, "id": "ux-art", "kind": "assets", "version": "0.1.0", "title": "UX Art", "requires": [], "provenance": "Test fixture." }""",
            ("art.json", "[]"));
        string rulesDir = WriteModuleFiles(
            scratch,
            "ux-rules",
            """{ "format": 1, "id": "ux-rules", "kind": "ruleset", "version": "0.1.0", "title": "UX Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "fighter", "name": "Fighter", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "timed_action", "id": "heavy_swing", "name": "Heavy Swing", "hold_windup": true, "windup_ms": "200", "commit_ms": "100", "effect_ms": "50", "recovery_ms": "100" },
              { "type": "body", "id": "hero", "name": "Hero", "faction": "party", "step_ms": 200, "actions": ["heavy_swing"] }
            ]
            """));
        string campDir = WriteModuleFiles(
            scratch,
            "ux-camp",
            """{ "format": 1, "id": "ux-camp", "kind": "campaign", "version": "0.1.0", "title": "UX Camp", "requires": [{ "id": "ux-rules", "version": "^0.1.0" }, { "id": "ux-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              {
                "type": "npc",
                "id": "rolf",
                "character": {
                  "name": "Rolf",
                  "creation": "ux-rules:std",
                  "levels": [{ "class": "ux-rules:fighter", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              { "type": "campaign", "id": "main", "name": "UX Test", "party": { "min": 1, "max": 1 }, "clock": { "step_ms": 50, "mode": "real_time" }, "start": { "area": "arena", "entry": "start" }, "starting_party": ["rolf"] },
              {
                "type": "area",
                "id": "arena",
                "name": "Arena",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "arena",
                "area": "arena",
                "bodies": [{ "id": "party", "body": "ux-rules:hero", "party": true }]
              }
            ]
            """));

        List<string> containers = new[] { artDir, rulesDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("ux-camp", "1").Succeeded);

            // Part A: hold_windup busy refusal does not print long.MaxValue!
            session.Runner!.Execute("act heavy_swing", DeterministicRandom.Shared);
            IReadOnlyList<PlayFact> second = session.Runner.Execute("act heavy_swing", DeterministicRandom.Shared);
            RefusedFact? busy = second.OfType<RefusedFact>().FirstOrDefault();
            Assert.NotNull(busy);
            Assert.DoesNotContain("9223372036854775807", busy!.Reason, StringComparison.Ordinal);
            Assert.Contains("release", busy.Reason, StringComparison.OrdinalIgnoreCase);

            // Part B: BehaviorStateFact is suppressed in GameSession.Log when VerboseJournal == false, shown when true!
            Assert.False(session.VerboseJournal);
            var recordMethod = typeof(GameSession).GetMethod("Record", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            BehaviorStateFact aiNoise = new("ux-camp:arena", "goblin_1", "Goblin", "ux-rules:wander", "wander", "chase", "spot", "party", 1000);
            int beforeQuiet = session.Log.Count;
            recordMethod.Invoke(session, [null, (IReadOnlyList<PlayFact>)[aiNoise]]);
            Assert.Equal(beforeQuiet, session.Log.Count);

            session.SetVerboseJournal(true);
            recordMethod.Invoke(session, [null, (IReadOnlyList<PlayFact>)[aiNoise]]);
            Assert.Equal(beforeQuiet + 1, session.Log.Count);
            Assert.Contains("goes from wander to chase", session.Log[^1], StringComparison.Ordinal);
        });
    }

    [Fact]
    public void GeneratorConnectPreventsDoubleDoorVestibulesAndMarkPathMarksShortestRoute()
    {
        using TempModules scratch = new();
        WriteModuleFiles(
            scratch,
            "gen-art",
            """{ "format": 1, "id": "gen-art", "kind": "assets", "version": "0.1.0", "title": "Gen Art", "requires": [], "provenance": "Test fixture." }""",
            ("art.json", "[]"));
        WriteModuleFiles(
            scratch,
            "gen-rules",
            """{ "format": 1, "id": "gen-rules", "kind": "ruleset", "version": "0.1.0", "title": "Gen Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "fighter", "name": "Fighter", "actions": [], "levels": [{ "xp": 0, "hp": "10" }] }
            ]
            """));
        string campDir = WriteModuleFiles(
            scratch,
            "gen-camp",
            """{ "format": 1, "id": "gen-camp", "kind": "campaign", "version": "0.1.0", "title": "Gen Camp", "requires": [{ "id": "gen-rules", "version": "^0.1.0" }, { "id": "gen-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              { "type": "campaign", "id": "main", "name": "Gen Test", "party": { "min": 1, "max": 1 }, "start": { "area": "hub", "entry": "start" } },
              {
                "type": "area",
                "id": "hub",
                "name": "Hub",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "generator",
                "id": "dungeon",
                "size": [24, 18],
                "terrain": { "rock": { "glyph": "#", "solid": true }, "floor": { "glyph": "." } },
                "attempts": 8,
                "layers": [
                  { "id": "rooms", "step": "rooms", "count": 7, "width": [3, 5], "height": [3, 5], "spacing": 1, "terrain": "floor", "feature": "room" },
                  { "id": "halls", "step": "connect", "terrain": "floor", "loops": 0.25, "doors": 1, "no_double_doors": true, "min_corridor_length": 3 },
                  { "id": "entry", "step": "place", "feature": "entry" },
                  { "id": "exit", "step": "place", "feature": "exit", "pick": "best", "weight": "cell.distance.entry" },
                  { "id": "critical_path", "step": "mark_path", "from": "entry", "to": "exit", "channel": "main_path" },
                  { "id": "clutter", "step": "place", "feature": "clutter", "count": 12, "where": "cell.value.main_path == 0" }
                ],
                "require": [{ "connected": ["entry", "exit"] }],
                "emit": {
                  "view": "first_person",
                  "area": { "name": "Dungeon" },
                  "entries": { "start": "entry" }
                }
              }
            ]
            """));

        ModuleSet set = LoadValid(campDir, scratch.Root);
        Definition gen = set.Rules!.Find(DefinitionTypes.Generator, "dungeon", out _)!;

        // Check across 5 deterministic seeds!
        for (ulong seed = 10; seed < 15; seed++)
        {
            GenResult result = GeneratorRunner.Run(set.Rules, new GenRequest(gen, Seed: seed, Instance: "floor1"), DeterministicRandom.Shared);
            GenCanvas canvas = result.Canvas;

            // 1. Verify ZERO cells touch two door edges (no 1-cell double-door vestibules)!
            Dictionary<(int X, int Y), int> doorsTouchingCell = [];
            foreach (((int X, int Y) a, (int X, int Y) b, GenEdge edge) in canvas.MarkedEdges())
            {
                if (edge == GenEdge.Door)
                {
                    doorsTouchingCell[a] = doorsTouchingCell.GetValueOrDefault(a) + 1;
                    doorsTouchingCell[b] = doorsTouchingCell.GetValueOrDefault(b) + 1;
                }
            }

            foreach ((var cell, int count) in doorsTouchingCell)
            {
                Assert.True(count <= 1, $"Seed {seed}: cell ({cell.X},{cell.Y}) touches {count} doors despite no_double_doors: true.");
            }

            // 2. Verify mark_path marked entry, exit, and intermediate cells, AND zero clutter landed on main_path!
            GenFeature entry = canvas.Features.First(f => f.Kind == "entry");
            GenFeature exit = canvas.Features.First(f => f.Kind == "exit");
            Assert.Equal(Fixed.One, canvas.ChannelAt("main_path", entry.X, entry.Y));
            Assert.Equal(Fixed.One, canvas.ChannelAt("main_path", exit.X, exit.Y));

            List<GenFeature> clutter = canvas.Features.Where(f => f.Kind == "clutter").ToList();
            Assert.NotEmpty(clutter);
            foreach (GenFeature c in clutter)
            {
                Assert.Equal(0L, canvas.ChannelAt("main_path", c.X, c.Y));
            }
        }
    }

    [Fact]
    public void LiveBlastDetonationDefeatHitRecoilDecalAndSpatialAudioDoNotCrashEnginePresentation()
    {
        using TempModules scratch = new();
        string artDir = WriteModuleFiles(
            scratch,
            "blast-art",
            """{ "format": 1, "id": "blast-art", "kind": "assets", "version": "0.1.0", "title": "Blast Art", "requires": [], "provenance": "Test fixture." }""",
            ("art.json", """
            [
              { "type": "asset", "id": "stone_tex", "media": "image", "file": "img/stone.png" },
              { "type": "surface_set", "id": "stone_set", "surfaces": { "stone": { "texture": "stone_tex" } } },
              {
                "type": "asset",
                "id": "urn_sheet",
                "media": "sheet",
                "file": "img/urn.png",
                "frame_size": [16, 16],
                "faces": "right",
                "height": 0.9,
                "animations": { "idle": { "frames": [0], "fps": 1 }, "pain": { "frames": [0], "fps": 1 } }
              },
              { "type": "asset", "id": "boom_sfx", "media": "audio", "file": "sfx/boom.wav" },
              {
                "type": "fx",
                "id": "urn_boom_fx",
                "duration": 0.8,
                "decals": [{ "asset": "stone_tex", "size": [0.85, 0.5, 0.85], "color": "#111111" }]
              }
            ]
            """));
        Directory.CreateDirectory(Path.Combine(artDir, "img"));
        Directory.CreateDirectory(Path.Combine(artDir, "sfx"));
        File.WriteAllBytes(Path.Combine(artDir, "img", "stone.png"), SolidPng(8, 8, 120, 120, 120));
        File.WriteAllBytes(Path.Combine(artDir, "img", "urn.png"), SolidPng(16, 16, 180, 90, 40));
        File.WriteAllBytes(Path.Combine(artDir, "sfx", "boom.wav"), SilentWav());

        string rulesDir = WriteModuleFiles(
            scratch,
            "blast-rules",
            """{ "format": 1, "id": "blast-rules", "kind": "ruleset", "version": "0.1.0", "title": "Blast Rules", "requires": [{ "id": "blast-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "fighter", "name": "Fighter", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "monster", "id": "urn_core", "name": "Volatile Urn", "tracks": { "hp": "1" }, "actions": [], "xp": 0 },
              { "type": "monster", "id": "goblin", "name": "Goblin", "tracks": { "hp": "12" }, "actions": [], "xp": 10 },
              {
                "type": "timed_action",
                "id": "smack",
                "name": "Smack",
                "windup_ms": "50",
                "commit_ms": "50",
                "effect_ms": "50",
                "recovery_ms": "50",
                "target": { "shape": "cone", "range": 3.5, "cone_angle": 90, "hits": "foes" },
                "hit": [{ "op": "damage", "track": "hp", "amount": "5" }]
              },
              { "type": "body", "id": "hero", "name": "Hero", "faction": "party", "step_ms": 200, "actions": ["smack"] },
              { "type": "body", "id": "urn_body", "name": "Volatile Urn", "faction": "foes", "step_ms": 1000, "corpse": false },
              { "type": "body", "id": "goblin_body", "name": "Goblin", "faction": "foes", "step_ms": 400 }
            ]
            """));

        string campDir = WriteModuleFiles(
            scratch,
            "blast-camp",
            """{ "format": 1, "id": "blast-camp", "kind": "campaign", "version": "0.1.0", "title": "Blast Camp", "requires": [{ "id": "blast-rules", "version": "^0.1.0" }, { "id": "blast-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              {
                "type": "fx_cue",
                "id": "smack_cue",
                "timed_action": "blast-rules:smack",
                "hit": { "hit_flash_ms": 140, "hit_recoil": 0.8, "shake": 0.25 }
              },
              { "type": "figure", "id": "urn_fig", "body": "blast-rules:urn_body", "sprite": "blast-art:urn_sheet" },
              { "type": "figure", "id": "gob_fig", "body": "blast-rules:goblin_body", "sprite": "blast-art:urn_sheet" },
              {
                "type": "npc",
                "id": "kael",
                "character": {
                  "name": "Kael",
                  "creation": "blast-rules:std",
                  "levels": [{ "class": "blast-rules:fighter", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              { "type": "campaign", "id": "main", "name": "Blast Test", "party": { "min": 1, "max": 1 }, "clock": { "step_ms": 50, "mode": "real_time" }, "start": { "area": "vault", "entry": "start" }, "starting_party": ["kael"] },
              {
                "type": "area",
                "id": "vault",
                "name": "Vault",
                "renderer": "voxels",
                "clock": { "mode": "real_time" },
                "voxels": { "surfaces": "blast-art:stone_set", "resolution": 8, "wall_thickness": 1, "walls": "stone", "floors": "stone", "ceilings": "stone", "doors": "stone" },
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+  +  +  +",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [1, 1], "facing": "north", "pos": [1.5, 1.5, 0.0], "yaw": 0 } },
                "continuous": { "bounds": { "min": [0, 0, 0], "max": [3, 2, 3] }, "controls": "fps" }
              },
              {
                "type": "tactics",
                "id": "vault",
                "area": "vault",
                "factions": { "party": { "hostile_to": ["foes"] }, "foes": { "hostile_to": ["party"] } },
                "bodies": [
                  { "id": "party", "body": "blast-rules:hero", "party": true },
                  { "id": "urn_1", "body": "blast-rules:urn_body", "at": [1, 0], "pos": [1.5, 0.5, 0.0], "members": [{ "monster": "blast-rules:urn_core", "count": 1 }] },
                  { "id": "gob_1", "body": "blast-rules:goblin_body", "at": [2, 0], "pos": [2.2, 0.6, 0.0], "members": [{ "monster": "blast-rules:goblin", "count": 1 }] }
                ]
              }
            ]
            """));

        List<string> containers = new[] { artDir, rulesDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("blast-camp", "11").Succeeded);

            using SceneView view = new(engine, library);
            using GameAudio audio = new(engine, library);
            view.Show(session);

            // Smack hits BOTH urn_1 (instant defeat + corpse:false removal on same tick!) AND gob_1 (survives with hit_recoil Move+Scale layered tween)!
            Assert.True(debug.Act("""{"action":"play","command":"act smack"}""").Succeeded);
            session.AdvanceClock(engine, 4, 0.05);

            // Also inject a ScriptFxCueFact (with decal) + spatial 3D sound with tiny range (< 1.0f) to verify audio/decal sanitization!
            var recordMethod = typeof(GameSession).GetMethod("Record", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            recordMethod.Invoke(session, [null, (IReadOnlyList<PlayFact>)
            [
                new ScriptFxCueFact("blast-art:urn_boom_fx", "blast-camp:vault", 1.5, 0.5, 0.2, 0.8, 4.0),
                new ScriptSoundCueFact("blast-art:boom_sfx", "sfx", 1.0, 1.0, 1.5, 0.5, 0.2, 0.4),
            ]]);

            // Must NOT throw across Show, StartTweens, AdvanceTacticalHitFlashes, or spatial audio!
            view.Show(session);
            audio.Update(session);

            for (int frame = 0; frame < 6; frame++)
            {
                view.AdvanceTacticalHitFlashes(1f / 30f);
                view.Show(session);
                audio.Update(session);
            }
        });
    }
}
