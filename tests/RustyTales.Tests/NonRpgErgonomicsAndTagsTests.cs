using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// Verification for #11987:
/// 1. Party-free puzzle/board campaign (0 party members, omitted campaign "party", no classes/races/spells/character-creation):
///    validates, runs both mutating and zero-time script commands in <c>tales play</c>, moves, interacts with actors/objects,
///    saves &amp; reloads, and auto-enters play in <see cref="GameSession"/> / <see cref="SessionProjection"/>.
/// 2. Fixed single-avatar campaign (1 <c>starting_party</c> NPC with no <c>character-creation</c>, classes, races, or spells):
///    validates, moves, mutates character tags, saves &amp; reloads, and projects cleanly in <see cref="SessionProjection"/>.
/// 3. General-purpose <c>tags</c> on characters, party members, NPCs, and area actors across both non-RPG and classic RPG shapes:
///    authored tags, <c>set_character_tag</c>, <c>set_actor_state</c> (<c>add_tag</c>/<c>remove_tag</c>),
///    <c>self.tag.&lt;t&gt;</c>, <c>party_count(self.tag.&lt;t&gt;)</c>, <c>actor_has_tag</c>,
///    <c>party()</c>, <c>slice("party")</c>, <c>area_actors()</c>, <c>slice("board").actors</c>,
///    <see cref="Core.Conditions.EntityPlace"/> systemic actor tag matching, and save/reload persistence.
/// </summary>
public sealed class NonRpgErgonomicsAndTagsTests
{
    private static readonly DomainRegistry BuiltIn = TalesDomains.Default;

    private static (int Code, string Output) RunCli(TempModules scratch, params string[] args)
    {
        using StringWriter output = new();
        int code = TalesCli.Run(args, output, scratch.Root, BuiltIn);
        return (code, output.ToString());
    }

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

    private static void WriteMinimalArt(TempModules scratch, string artId = "tiny-art")
    {
        string artDir = Path.Combine(scratch.Root, artId);
        if (Directory.Exists(artDir))
        {
            return;
        }

        scratch.Manifest(artId, $$"""
            {
              "format": 1,
              "id": "{{artId}}",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Tiny Art",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine(artId, "assets.json"), """
            [
              {
                "type": "asset",
                "id": "token",
                "media": "sheet",
                "file": "token.png",
                "frame_size": [16, 16],
                "faces": "right",
                "height": 1.0
              }
            ]
            """);
        File.WriteAllBytes(Path.Combine(artDir, "token.png"), SolidPng(16, 16, 200, 180, 90));
    }

    [Fact]
    public void Proof1_PartyFree_Puzzle_Module_Validates_Runs_Scripts_Saves_And_Projects()
    {
        using TempModules scratch = new();
        WriteMinimalArt(scratch);

        scratch.Manifest("puzzle-rules", """
            {
              "format": 1,
              "id": "puzzle-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Puzzle Rules",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine("puzzle-rules", "core.json"), """
            [
              { "type": "variable", "id": "pulses", "value_type": "number", "initial": "0" }
            ]
            """);

        scratch.Manifest("puzzle-camp", """
            {
              "format": 1,
              "id": "puzzle-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Puzzle Campaign",
              "requires": [
                { "id": "puzzle-rules", "version": ">=0.1.0" },
                { "id": "tiny-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/main.ts"],
                "state": { "peeks": 0 }
              }
            }
            """);

        scratch.Write(Path.Combine("puzzle-camp", "world.json"), """
            [
              {
                "type": "area",
                "id": "board",
                "name": "Puzzle Board",
                "map": [
                  "+--+--+--+--+",
                  "|           |",
                  "+  +  +  +  +",
                  "|           |",
                  "+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "objects": [
                  { "id": "crate", "name": "Crate", "kind": "block", "at": [1, 0], "blocking": true, "movable": true, "tags": ["heavy"] }
                ],
                "actors": [
                  { "id": "beacon", "name": "Beacon", "at": [3, 0], "sprite": "tiny-art:token", "movement": "script", "tags": ["dormant"] }
                ]
              },
              {
                "type": "interaction",
                "id": "rotate_crate",
                "verb": "rotate",
                "label": "Rotate Crate",
                "target": { "kind": "object", "tags": ["heavy"], "reach": 1 },
                "text": "The heavy crate rotates a quarter turn."
              },
              {
                "type": "campaign",
                "id": "puzzle",
                "name": "Zero-Party Puzzle",
                "start": { "area": "board", "entry": "start" }
              }
            ]
            """);

        scratch.Write(Path.Combine("puzzle-camp", "scripts", "main.ts"), """
            command("pulse", () => {
              const next = Number(read("vars.pulses") ?? 0) + 1;
              op({
                op: "apply",
                do: { op: "set_variable", variable: "puzzle-rules:pulses", value: String(next) }
              });
              // Direct public TS set_actor_state op (R11987-5) must forward add_tag/remove_tag.
              op({
                op: "set_actor_state",
                actor: "beacon",
                state: "lit",
                add_tag: "awake",
                remove_tag: "dormant"
              });
              say("pulsed:" + next);
            }, {
              description: "Increment pulses and wake the beacon actor.",
            });

            command("peek", () => {
              const hasAwake = !!expr("actor_has_tag('beacon', 'awake')");
              const hasDormant = !!expr("actor_has_tag('beacon', 'dormant')");
              const partyCount = party().length;
              const b = area_actors().find(a => a.id === "beacon");
              const sb = slice("board").actors.find(a => a.id === "beacon");
              say("peek:party=" + partyCount + ":awake=" + hasAwake + ":dormant=" + hasDormant + ":tags=" + (b ? b.tags.join(",") : "none") + "|" + (sb ? sb.tags.join(",") : "none"));
            }, {
              description: "Zero-time status inspection.",
              costs_time: false,
            });
            """);

        (int valCode, string valOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "puzzle-camp"), "--json");
        Assert.True(valCode == 0, $"validate failed:\n{valOut}");

        string savePath = Path.Combine(scratch.Root, "puzzle-save.json");
        scratch.Write("puzzle-run1.txt", "look\nrotate crate\npeek\npulse\npeek\nsouth\n");
        string script1 = Path.Combine(scratch.Root, "puzzle-run1.txt");
        (int playCode, string playOut) = RunCli(
            scratch,
            "play",
            "--campaign", "puzzle-camp",
            "--modules", scratch.Root,
            "--seed", "42",
            "--script", script1,
            "--save", savePath);
        Assert.True(playCode == 0, $"tales play failed:\n{playOut}");
        Assert.True(playOut.Contains("rotate crate", StringComparison.OrdinalIgnoreCase), playOut);
        Assert.True(playOut.Contains("The heavy crate rotates a quarter turn."), playOut);
        Assert.True(playOut.Contains("peek:party=0:awake=false:dormant=true:tags=dormant|dormant"), playOut);
        Assert.True(playOut.Contains("pulsed:1"), playOut);
        Assert.True(playOut.Contains("peek:party=0:awake=true:dormant=false:tags=awake|awake"), playOut);
        Assert.True(File.Exists(savePath), "Expected puzzle save file to be written.");

        scratch.Write("puzzle-run2.txt", "peek\n");
        string script2 = Path.Combine(scratch.Root, "puzzle-run2.txt");
        (int loadCode, string loadOut) = RunCli(
            scratch,
            "play",
            "--campaign", "puzzle-camp",
            "--modules", scratch.Root,
            "--load", savePath,
            "--script", script2);
        Assert.True(loadCode == 0, $"tales play --load failed:\n{loadOut}");
        Assert.True(loadOut.Contains("peek:party=0:awake=true:dormant=false:tags=awake|awake"), loadOut);

        string rulesPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "puzzle-rules"), scratch);
        string artPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "tiny-art"), scratch);
        string campPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "puzzle-camp"), scratch);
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
            using JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "42" }));
            GameCommands.Run(session, engine, open.RootElement);

            JsonObject proj = SessionProjection.Build(session);
            Assert.Equal("play", proj["screen"]!.GetValue<string>());
            Assert.Empty(proj["party"]!.AsArray());
            JsonObject beaconActor = proj["actors"]!.AsArray()
                .Select(n => n!.AsObject())
                .Single(a => a["id"]!.GetValue<string>() == "beacon");
            Assert.Equal(["dormant"], beaconActor["tags"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());

            // R11987-2: Subjectless systemic object verb (`rotate crate`) is projected in Game even with 0 party members.
            JsonObject crateObj = proj["objects"]!.AsArray()
                .Select(n => n!.AsObject())
                .Single(o => o["id"]!.GetValue<string>() == "crate");
            Assert.Contains(crateObj["verbs"]!.AsArray().Select(n => n!.AsObject()), v =>
                v["verb"]!.GetValue<string>() == "rotate"
                && v["command"]!.GetValue<string>() == "rotate crate"
                && v["available"]!.GetValue<bool>());

            // R11987-4: `tales.start` quickstart succeeds on a 0..0 campaign without rolling characters.
            // R11987-8: calling `tales.start` for an offered campaign that fails to load while already in Play fails with diagnostics instead of echoing success on the prior session.
            scratch.Manifest("other-rules", """
                {
                  "format": 1,
                  "id": "other-rules",
                  "kind": "ruleset",
                  "version": "0.1.0",
                  "title": "Other Rules",
                  "requires": [],
                  "provenance": "Test."
                }
                """);
            scratch.Write(Path.Combine("other-rules", "vars.json"), """
                [
                  { "type": "variable", "id": "flag", "value_type": "boolean", "initial": "false" }
                ]
                """);
            scratch.Manifest("broken-camp", """
                {
                  "format": 1,
                  "id": "broken-camp",
                  "kind": "campaign",
                  "version": "0.1.0",
                  "title": "Broken Campaign",
                  "requires": [
                    { "id": "other-rules", "version": ">=0.1.0" },
                    { "id": "tiny-art", "version": ">=0.1.0" }
                  ],
                  "provenance": "Test."
                }
                """);
            scratch.Write(Path.Combine("broken-camp", "world.json"), """
                [
                  { "type": "area", "id": "room", "name": "Room", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
                  { "type": "campaign", "id": "broken", "name": "Broken", "start": { "area": "room", "entry": "start" } }
                ]
                """);
            string brokenPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "broken-camp"), scratch);

            // Omit other-rules from the library so broken-camp is listed by manifest but fails to load on Open.
            GameSession quickSession = new(new ModuleLibrary(
                _ =>
                [
                    ProductContentBundle.OpenContainer(engine.Content, rulesPak),
                    ProductContentBundle.OpenContainer(engine.Content, artPak),
                    ProductContentBundle.OpenContainer(engine.Content, campPak),
                    ProductContentBundle.OpenContainer(engine.Content, brokenPak),
                ],
                domains: BuiltIn));
            TalesDebugModule debug = new(quickSession, engine, () => { });
            var quickResult = debug.Start("puzzle-camp", "42");
            Assert.True(quickResult.Succeeded, quickResult.Message);
            Assert.Equal(Screen.Play, quickSession.Screen);
            Assert.Empty(quickSession.Party);

            var brokenResult = debug.Start("broken-camp", "99");
            Assert.False(brokenResult.Succeeded, $"Expected broken campaign quickstart to fail, got: {brokenResult.Message}");
            Assert.Contains("other-rules", brokenResult.Message, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void Proof2_SingleAvatar_Without_CharacterCreation_Classes_Or_Spells_Validates_Runs_Saves_And_Projects()
    {
        using TempModules scratch = new();
        WriteMinimalArt(scratch);

        scratch.Manifest("solo-rules", """
            {
              "format": 1,
              "id": "solo-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Solo Rules",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine("solo-rules", "core.json"), """
            [
              { "type": "track", "id": "suit_integrity", "name": "Suit Integrity", "min": 0, "max": "100" }
            ]
            """);

        scratch.Manifest("solo-camp", """
            {
              "format": 1,
              "id": "solo-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Solo Campaign",
              "requires": [
                { "id": "solo-rules", "version": ">=0.1.0" },
                { "id": "tiny-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/main.ts"]
              }
            }
            """);

        scratch.Write(Path.Combine("solo-camp", "world.json"), """
            [
              {
                "type": "npc",
                "id": "pilot",
                "tags": ["eva_suit"],
                "character": {
                  "name": "Pilot Vega",
                  "levels": [],
                  "experience": 0,
                  "attributes": {},
                  "tracks": { "suit_integrity": { "current": 100, "max": 100 } },
                  "balances": {},
                  "equipment": [],
                  "conditions": [],
                  "tags": ["crew"]
                }
              },
              {
                "type": "area",
                "id": "airlock",
                "name": "Airlock",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "actors": [
                  { "id": "drone", "name": "Maintenance Drone", "at": [2, 0], "sprite": "tiny-art:token", "movement": "script", "tags": ["maintenance"] }
                ]
              },
              {
                "type": "event",
                "id": "drone_synced",
                "kind": "effect",
                "operations": [
                  { "op": "set_actor_state", "actor": "drone", "add_tag": "synced", "remove_tag": "maintenance" }
                ]
              },
              {
                "type": "interaction",
                "id": "sync_drone",
                "verb": "sync",
                "target": { "kind": "actor", "tags": ["maintenance"], "reach": 1 },
                "operations": [
                  { "op": "event", "event": "drone_synced" }
                ],
                "text": "The maintenance drone chimes and syncs to your suit."
              },
              {
                "type": "campaign",
                "id": "solo",
                "name": "Solo EVA",
                "party": { "min": 1, "max": 1 },
                "starting_party": ["pilot"],
                "start": { "area": "airlock", "entry": "start" }
              }
            ]
            """);

        scratch.Write(Path.Combine("solo-camp", "scripts", "main.ts"), """
            command("badge", () => {
              op({
                op: "apply",
                do: { op: "set_character_tag", add_tag: "keyholder", remove_tag: "crew" }
              });
              say("badge-updated");
            }, {
              description: "Swap crew tag for keyholder tag.",
            });

            command("status-tags", () => {
              const p = party()[0]!;
              const sp = slice("party")[0]!;
              const hasEva = !!expr("self.tag.eva_suit");
              const hasKey = !!expr("self.tag.keyholder");
              const hasCrew = !!expr("self.tag.crew");
              const keyCount = Number(expr("party_count(self.tag.keyholder)"));
              const droneSynced = !!expr("actor_has_tag('drone', 'synced')");
              const droneMaint = !!expr("actor_has_tag('drone', 'maintenance')");
              const drone = area_actors().find(a => a.id === "drone")!;
              const x = Number(read("campaign.x") ?? -1);
              say("tags:" + p.tags.join(",") + "|" + sp.tags.join(",") + "|eva=" + hasEva + "|key=" + hasKey + "|crew=" + hasCrew + "|count=" + keyCount + "|x=" + x + "|drone=" + drone.tags.join(",") + "|synced=" + droneSynced + "|maint=" + droneMaint);
            }, {
              description: "Inspect avatar and actor tags.",
              costs_time: false,
            });
            """);

        (int valCode, string valOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "solo-camp"), "--json");
        Assert.True(valCode == 0, $"validate failed:\n{valOut}");

        string savePath = Path.Combine(scratch.Root, "solo-save.json");
        scratch.Write("solo-run1.txt", "status-tags\neast\nsync drone\nbadge\nstatus-tags\n");
        string script1 = Path.Combine(scratch.Root, "solo-run1.txt");
        (int playCode, string playOut) = RunCli(
            scratch,
            "play",
            "--campaign", "solo-camp",
            "--modules", scratch.Root,
            "--seed", "7",
            "--script", script1,
            "--save", savePath);
        Assert.True(playCode == 0, $"tales play failed:\n{playOut}");
        Assert.True(playOut.Contains("tags:crew,eva_suit|crew,eva_suit|eva=true|key=false|crew=true|count=0|x=0|drone=maintenance|synced=false|maint=true"), playOut);
        Assert.True(playOut.Contains("The party moves to [1, 0], facing east."), playOut);
        Assert.True(playOut.Contains("The maintenance drone chimes and syncs to your suit."), playOut);
        Assert.True(playOut.Contains("tags:eva_suit,keyholder|eva_suit,keyholder|eva=true|key=true|crew=false|count=1|x=1|drone=synced|synced=true|maint=false"), playOut);

        scratch.Write("solo-run2.txt", "status-tags\n");
        string script2 = Path.Combine(scratch.Root, "solo-run2.txt");
        (int loadCode, string loadOut) = RunCli(
            scratch,
            "play",
            "--campaign", "solo-camp",
            "--modules", scratch.Root,
            "--load", savePath,
            "--script", script2);
        Assert.True(loadCode == 0, $"tales play --load failed:\n{loadOut}");
        Assert.True(loadOut.Contains("tags:eva_suit,keyholder|eva_suit,keyholder|eva=true|key=true|crew=false|count=1|x=1|drone=synced|synced=true|maint=false"), loadOut);

        string rulesPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "solo-rules"), scratch);
        string artPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "tiny-art"), scratch);
        string campPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "solo-camp"), scratch);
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
            using JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "7" }));
            GameCommands.Run(session, engine, open.RootElement);
            using JsonDocument start = JsonDocument.Parse("""{ "action": "start" }""");
            GameCommands.Run(session, engine, start.RootElement);

            JsonObject proj = SessionProjection.Build(session);
            Assert.Equal("play", proj["screen"]!.GetValue<string>());
            JsonObject pilot = Assert.Single(proj["party"]!.AsArray())!.AsObject();
            Assert.Equal("Pilot Vega", pilot["name"]!.GetValue<string>());
            Assert.Equal(["crew", "eva_suit"], pilot["tags"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        });
    }

    [Fact]
    public void Proof3_ClassicRpg_Character_And_Actor_Tags_Expression_Systemic_And_Persistence()
    {
        using TempModules scratch = new();
        WriteMinimalArt(scratch);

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
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "race", "id": "human", "name": "Human", "tags": ["mortal"] },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "10" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "condition", "id": "spotted", "name": "Spotted" }
            ]
            """);

        scratch.Manifest("rpg-camp", """
            {
              "format": 1,
              "id": "rpg-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "RPG Campaign",
              "requires": [
                { "id": "rpg-rules", "version": ">=0.1.0" },
                { "id": "tiny-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/main.ts"]
              }
            }
            """);

        scratch.Write(Path.Combine("rpg-camp", "world.json"), """
            [
              {
                "type": "npc",
                "id": "aria",
                "tags": ["vanguard"],
                "character": {
                  "name": "Aria",
                  "creation": "rpg-rules:standard",
                  "race": "rpg-rules:human",
                  "levels": [{ "class": "rpg-rules:fighter", "gain": 10 }],
                  "experience": 0,
                  "attributes": { "str": 14 },
                  "tracks": { "hp": { "current": 10, "max": 10 } },
                  "balances": {},
                  "equipment": [],
                  "conditions": []
                }
              },
              {
                "type": "npc",
                "id": "bram",
                "character": {
                  "name": "Bram",
                  "creation": "rpg-rules:standard",
                  "race": "rpg-rules:human",
                  "levels": [{ "class": "rpg-rules:fighter", "gain": 10 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 10, "max": 10 } },
                  "balances": {},
                  "equipment": [],
                  "conditions": [],
                  "tags": ["scout_ally"]
                }
              },
              {
                "type": "area",
                "id": "outpost",
                "name": "Outpost",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "actors": [
                  { "id": "scout", "name": "Outpost Scout", "at": [1, 0], "sprite": "tiny-art:token", "movement": "script", "tags": ["watchful"] }
                ]
              },
              {
                "type": "event",
                "id": "signal_ack",
                "kind": "effect",
                "operations": [
                  { "op": "set_actor_state", "actor": "scout", "add_tag": "signaled" }
                ]
              },
              {
                "type": "interaction",
                "id": "signal_watchful",
                "verb": "signal",
                "target": { "kind": "actor", "tags": ["watchful"] },
                "operations": [
                  { "op": "event", "event": "signal_ack" }
                ],
                "text": "The watchful scout acknowledges your signal."
              },
              {
                "type": "campaign",
                "id": "frontier",
                "name": "Frontier",
                "party": { "min": 1, "max": 4 },
                "starting_party": ["aria", "bram"],
                "start": { "area": "outpost", "entry": "start" }
              }
            ]
            """);

        scratch.Write(Path.Combine("rpg-camp", "scripts", "main.ts"), """
            command("tag-test", () => {
              op({ op: "apply", creature: "Bram", do: { op: "set_character_tag", add_tag: "marked" } });
              say("tagged-bram");
            }, {
              description: "Add marked tag to Bram.",
            });

            command("check-tags", () => {
              const markedCount = Number(expr("party_count(self.tag.marked)"));
              const mortalCount = Number(expr("party_count(self.tag.mortal)"));
              const scoutSignaled = !!expr("actor_has_tag('scout', 'signaled')");
              const scoutTags = area_actors().find(a => a.id === "scout")!.tags.join(",");
              const members = party().map(m => m.name + "=" + m.tags.join(",")).join(";");
              say("rpg:" + markedCount + ":" + mortalCount + ":" + scoutSignaled + ":" + scoutTags + ":" + members);
            }, {
              description: "Check character and actor tags.",
              costs_time: false,
            });
            """);

        (int valCode, string valOut) = RunCli(scratch, "module", "validate", Path.Combine(scratch.Root, "rpg-camp"), "--json");
        Assert.True(valCode == 0, $"validate failed:\n{valOut}");

        string savePath = Path.Combine(scratch.Root, "rpg-save.json");
        scratch.Write("rpg-run1.txt", "signal scout\ntag-test\ncheck-tags\n");
        string script1 = Path.Combine(scratch.Root, "rpg-run1.txt");
        (int playCode, string playOut) = RunCli(
            scratch,
            "play",
            "--campaign", "rpg-camp",
            "--modules", scratch.Root,
            "--seed", "99",
            "--script", script1,
            "--save", savePath);
        Assert.True(playCode == 0, $"tales play failed:\n{playOut}");
        Assert.True(playOut.Contains("rpg:1:2:true:signaled,watchful:Aria=vanguard;Bram=marked,scout_ally"), playOut);

        scratch.Write("rpg-run2.txt", "check-tags\n");
        string script2 = Path.Combine(scratch.Root, "rpg-run2.txt");
        (int loadCode, string loadOut) = RunCli(
            scratch,
            "play",
            "--campaign", "rpg-camp",
            "--modules", scratch.Root,
            "--load", savePath,
            "--script", script2);
        Assert.True(loadCode == 0, $"tales play --load failed:\n{loadOut}");
        Assert.True(loadOut.Contains("rpg:1:2:true:signaled,watchful:Aria=vanguard;Bram=marked,scout_ally"), loadOut);
    }

    [Fact]
    public void Review_R11987_1_VisitingActor_ResolvedByEntityPlace_And_SystemicInteraction()
    {
        using TempModules scratch = new();
        WriteMinimalArt(scratch);

        scratch.Manifest("vis-rules", """
            {
              "format": 1,
              "id": "vis-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Visitor Rules",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine("vis-rules", "core.json"), """
            [
              { "type": "variable", "id": "hailed", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "visiting", "value_type": "boolean", "initial": "true" }
            ]
            """);

        scratch.Manifest("vis-camp", """
            {
              "format": 1,
              "id": "vis-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Visitor Camp",
              "requires": [
                { "id": "vis-rules", "version": ">=0.1.0" },
                { "id": "tiny-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/main.ts"]
              }
            }
            """);
        scratch.Write(Path.Combine("vis-camp", "scripts", "main.ts"), """
            command("deliver-in-b", () => {
              op({ op: "set_actor_state", area: "vis-camp:area_b", actor: "courier", add_tag: "delivered", remove_tag: "messenger" });
              say("delivered-in-b");
            });

            command("send-home", () => {
              op({ op: "apply", do: { op: "set_variable", variable: "vis-rules:visiting", value: "false" } });
              say("sent-home");
            });

            command("send-back-to-b", () => {
              op({ op: "apply", do: { op: "set_variable", variable: "vis-rules:visiting", value: "true" } });
              say("sent-back-to-b");
            });

            command("probe-unrelated", () => {
              const inC = !!expr("actor_has_tag('courier', 'delivered', 'vis-camp:area_c')");
              const inB = !!expr("actor_has_tag('courier', 'delivered', 'vis-camp:area_b')");
              const inA = !!expr("actor_has_tag('courier', 'delivered', 'vis-camp:area_a')");
              say("probe:a=" + inA + ":b=" + inB + ":c=" + inC);
            }, { costs_time: false });
            """);
        scratch.Write(Path.Combine("vis-camp", "world.json"), """
            [
              {
                "type": "area",
                "id": "area_a",
                "name": "Home Hall",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "actors": [
                  {
                    "id": "courier",
                    "name": "Herald",
                    "at": [0, 0],
                    "sprite": "tiny-art:token",
                    "movement": "script",
                    "tags": ["messenger"],
                    "schedule": [
                      { "when": "campaign.var.visiting", "area": "area_b", "at": [1, 0], "movement": "still" }
                    ]
                  }
                ]
              },
              {
                "type": "area",
                "id": "area_b",
                "name": "Visiting Courtyard",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "area",
                "id": "area_c",
                "name": "Unrelated Dungeon",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "interaction",
                "id": "hail_messenger",
                "verb": "hail",
                "target": { "kind": "actor", "tags": ["messenger"], "reach": 1 },
                "operations": [
                  { "op": "set_var", "key": "vis-rules:hailed", "value": "1" }
                ],
                "text": "The visiting herald salutes you."
              },
              {
                "type": "campaign",
                "id": "vis",
                "name": "Visiting Actor Proof",
                "start": { "area": "area_b", "entry": "start" }
              }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "vis-camp");
        (int valCode, string valOut) = RunCli(scratch, "module", "validate", campDir, "--json");
        Assert.True(valCode == 0, valOut);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        Definition areaA = rules.Find(DefinitionTypes.Area, "vis-camp:area_a", out _)!;
        Definition areaB = rules.Find(DefinitionTypes.Area, "vis-camp:area_b", out _)!;
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, [], seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        ResolvedEntity? resolved = StimulusEngine.Resolve(runner, EntityPlace.AreaActor("vis-camp:area_b", "courier"));
        Assert.NotNull(resolved);
        Assert.Equal("Herald", resolved!.Name);
        Assert.Equal(1, resolved.X);
        Assert.Equal(0, resolved.Y);
        Assert.Contains("messenger", resolved.Tags);

        IReadOnlyList<PlayFact> hailById = runner.Execute("hail courier", DeterministicRandom.Shared);
        Assert.Contains(hailById, f => f.Describe().Contains("The visiting herald salutes you.", StringComparison.Ordinal));

        IReadOnlyList<PlayFact> hailByName = runner.Execute("hail Herald", DeterministicRandom.Shared);
        Assert.Contains(hailByName, f => f.Describe().Contains("The visiting herald salutes you.", StringComparison.Ordinal));

        // R11987-7: Mutate tag during visit in B, return courier home to A, save & reload, and revisit B -> single canonical tag set survives everywhere.
        runner.Execute("deliver-in-b", DeterministicRandom.Shared);
        ActiveActor deliveredInB = Assert.Single(runner.Actors.InArea(areaB));
        Assert.Equal(["delivered"], deliveredInB.Tags);

        runner.Execute("send-home", DeterministicRandom.Shared);
        ActiveActor atHome = Assert.Single(runner.Actors.InArea(areaA));
        Assert.Equal("courier", atHome.Id);
        Assert.Equal(["delivered"], atHome.Tags);
        ResolvedEntity? resolvedHome = StimulusEngine.Resolve(runner, EntityPlace.AreaActor("vis-camp:area_a", "courier"));
        Assert.NotNull(resolvedHome);
        Assert.Contains("delivered", resolvedHome!.Tags);
        Assert.DoesNotContain("messenger", resolvedHome.Tags);

        string savedJson = SaveFile.ToJson(runner.State, set);
        List<RustyTales.Kernel.Modules.ModuleDiagnostic> loadProblems = [];
        CampaignState? reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "vis.json", set, loadProblems);
        Assert.Empty(loadProblems);
        Assert.NotNull(reloaded);
        CampaignRunner reloadedRunner = new(rules, reloaded!);
        ActiveActor atHomeReloaded = Assert.Single(reloadedRunner.Actors.InArea(areaA));
        Assert.Equal(["delivered"], atHomeReloaded.Tags);

        reloadedRunner.Execute("send-back-to-b", DeterministicRandom.Shared);
        ActiveActor backInB = Assert.Single(reloadedRunner.Actors.InArea(areaB));
        Assert.Equal(["delivered"], backInB.Tags);
        ResolvedEntity? resolvedBackInB = StimulusEngine.Resolve(reloadedRunner, EntityPlace.AreaActor("vis-camp:area_b", "courier"));
        Assert.NotNull(resolvedBackInB);
        Assert.Contains("delivered", resolvedBackInB!.Tags);
        Assert.DoesNotContain("messenger", resolvedBackInB.Tags);

        // R11987-9: Unrelated area_c (where courier is neither declared nor scheduled) MUST return false for actor_has_tag.
        string probeText = string.Join("\n", reloadedRunner.Execute("probe-unrelated", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("probe:a=true:b=true:c=false", probeText, StringComparison.Ordinal);
    }

    [Fact]
    public void Review_R11987_3_PartyFree_ContinuousArea_Search_Pick_Disarm_DoNotCrash()
    {
        using TempModules scratch = new();
        WriteMinimalArt(scratch);

        scratch.Manifest("cont-rules", """
            {
              "format": 1,
              "id": "cont-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Continuous Rules",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine("cont-rules", "core.json"), """
            [
              { "type": "check", "id": "always_pass", "name": "Skill Check", "roll": "1d20", "target": "1", "succeeds": "at-least" }
            ]
            """);

        scratch.Manifest("cont-camp", """
            {
              "format": 1,
              "id": "cont-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Continuous Camp",
              "requires": [
                { "id": "cont-rules", "version": ">=0.1.0" },
                { "id": "tiny-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine("cont-camp", "world.json"), """
            [
              {
                "type": "area",
                "id": "chamber",
                "name": "Zero-Party Chamber",
                "continuous": {
                  "bounds": { "min": [0, 0, -1], "max": [10, 10, 4] }
                },
                "entries": {
                  "start": { "at": [2, 2], "facing": "north", "pos": [2.0, 2.0, 0.0], "yaw": 0.0 }
                },
                "interactables": [
                  {
                    "id": "hidden_panel",
                    "name": "Hidden Panel",
                    "kind": "secret",
                    "pos": [2.0, 1.0, 0.5],
                    "radius": 0.5,
                    "perception": {
                      "check": "cont-rules:always_pass",
                      "discover_text": "You spot a hidden panel."
                    }
                  },
                  {
                    "id": "locked_box",
                    "name": "Locked Box",
                    "kind": "chest",
                    "pos": [2.5, 2.0, 0.5],
                    "radius": 0.5,
                    "locked": true,
                    "lock_check": "cont-rules:always_pass",
                    "trap": {
                      "disarm_check": "cont-rules:always_pass",
                      "text": "A spring snaps!"
                    }
                  }
                ]
              },
              {
                "type": "campaign",
                "id": "cont",
                "name": "Zero-Party Continuous",
                "start": { "area": "chamber", "entry": "start" }
              }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "cont-camp");
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, [], seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        IReadOnlyList<PlayFact> searchFacts = runner.Execute("search", DeterministicRandom.Shared);
        Assert.Contains(searchFacts, f => f is TextFact);

        IReadOnlyList<PlayFact> pickFacts = runner.Execute("pick locked_box", DeterministicRandom.Shared);
        Assert.Contains(pickFacts, f => f is RefusedFact r && r.Reason.Contains("needs a party member", StringComparison.OrdinalIgnoreCase));

        IReadOnlyList<PlayFact> disarmFacts = runner.Execute("disarm locked_box", DeterministicRandom.Shared);
        Assert.Contains(disarmFacts, f => f is RefusedFact r && r.Reason.Contains("needs a party member", StringComparison.OrdinalIgnoreCase));
    }
}
