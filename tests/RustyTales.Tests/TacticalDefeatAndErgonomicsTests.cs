using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Debugging;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Scene;

namespace RustyTales.Tests;

/// <summary>
/// Focused regressions for Den #11773 (TacticalFigures mid-action defeat animation + optional corpse:false despawn)
/// and Den #11774 (apostrophe command tokenization/matching, equip display-name matching without catalog dump,
/// Superhot zero-cost query gating, continuous 3D actor projection + stepStride, and inline on-map damage warnings).
/// </summary>
public sealed class TacticalDefeatAndErgonomicsTests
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

    private static string WriteDefeatFixture(TempModules scratch)
    {
        scratch.Module("tac-rules", "ruleset");
        scratch.Write("tac-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 30, "default": 16 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "slot", "id": "hand", "name": "Hand", "count": 1, "kinds": ["weapon"] },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "16" },
              { "type": "class", "id": "fighter", "name": "Fighter", "actions": [{ "action": "slash" }], "levels": [{ "xp": 0, "hp": "40" }] },
              {
                "type": "item",
                "id": "iron_longsword",
                "name": "Iron Longsword",
                "kind": "weapon",
                "cost": 15,
                "currency": "gold",
                "weight": 4
              },
              {
                "type": "item",
                "id": "short_dagger",
                "name": "Short Dagger",
                "kind": "weapon",
                "cost": 5,
                "currency": "gold",
                "weight": 1
              },
              {
                "type": "item",
                "id": "catalog_halberd",
                "name": "Catalog Halberd",
                "kind": "weapon",
                "cost": 25,
                "currency": "gold",
                "weight": 8
              },
              {
                "type": "action",
                "id": "slash",
                "name": "Slash",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [{ "op": "damage", "track": "hp", "amount": "50" }]
              },
              {
                "type": "timed_action",
                "id": "quick_strike",
                "name": "Quick Strike",
                "windup_ms": 100,
                "commit_ms": 50,
                "effect_ms": 50,
                "recovery_ms": 100,
                "target": { "shape": "line", "range": 10 },
                "hit": [{ "op": "damage", "track": "hp", "amount": "50" }]
              },
              {
                "type": "timed_action",
                "id": "slow_swing",
                "name": "Slow Swing",
                "windup_ms": 800,
                "commit_ms": 200,
                "effect_ms": 200,
                "recovery_ms": 400,
                "target": { "shape": "line", "range": 10 },
                "hit": [{ "op": "damage", "track": "hp", "amount": "5" }]
              },
              {
                "type": "monster",
                "id": "imp",
                "name": "Imp",
                "tracks": { "hp": "10" },
                "stats": { "str": 10 },
                "actions": [{ "action": "slash" }],
                "xp": 10
              },
              {
                "type": "monster",
                "id": "barrel_hp",
                "name": "Explosive Barrel",
                "tracks": { "hp": "5" },
                "stats": { "str": 1 },
                "actions": [{ "action": "slash" }],
                "xp": 0
              },
              {
                "type": "body",
                "id": "party_body",
                "name": "Party",
                "faction": "party",
                "step_ms": 200,
                "actions": ["quick_strike"]
              },
              {
                "type": "body",
                "id": "imp_body",
                "name": "Imp",
                "faction": "foes",
                "step_ms": 400,
                "actions": ["slow_swing"]
              },
              {
                "type": "body",
                "id": "barrel_body",
                "name": "Barrel",
                "faction": "foes",
                "step_ms": 9999,
                "corpse": false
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

        string artDir = scratch.Module("tac-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "sheet.png"), SolidPng(96, 32, 180, 70, 50));
        scratch.Write("tac-art/assets.json", """
            [
              {
                "type": "asset",
                "id": "imp_sheet",
                "media": "sheet",
                "file": "sheet.png",
                "frame_size": [32, 32],
                "faces": "right",
                "height": 1.4,
                "animations": {
                  "idle": { "frames": [0], "fps": 2, "loop": true },
                  "attack": { "frames": [1], "fps": 5, "loop": false },
                  "death": { "frames": [2], "fps": 5, "loop": false }
                }
              }
            ]
            """);

        string campDir = scratch.Module("tac-camp", "campaign");
        scratch.Write("tac-camp/module.json", """
            {
              "format": 1,
              "id": "tac-camp",
              "title": "Tactical Defeat & Ergonomics Fixture",
              "kind": "campaign",
              "version": "0.1.0",
              "provenance": "Original test fixture.",
              "requires": [
                { "id": "tac-rules", "version": "^0.1.0" },
                { "id": "tac-art", "version": "^0.1.0" }
              ]
            }
            """);
        scratch.Write("tac-camp/campaign.json", """
            [
              { "type": "figure", "id": "bind_imp", "body": "tac-rules:imp_body", "sprite": "tac-art:imp_sheet" },
              { "type": "figure", "id": "bind_barrel", "body": "tac-rules:barrel_body", "sprite": "tac-art:imp_sheet" },
              {
                "type": "npc",
                "id": "roderick",
                "character": {
                  "name": "Roderick",
                  "creation": "tac-rules:std",
                  "levels": [{ "class": "tac-rules:fighter", "gain": 40 }],
                  "experience": 0,
                  "attributes": { "str": 16 },
                  "tracks": { "hp": { "current": 40, "max": 40 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [{ "item": "tac-rules:iron_longsword" }],
                  "conditions": []
                }
              },
              {
                "type": "event",
                "id": "shop_hello",
                "kind": "text",
                "text": "Welcome to The Knight's Blade!"
              },
              {
                "type": "event",
                "id": "baker_hello",
                "kind": "text",
                "text": "The Baker's Wife offers warm bread."
              },
              {
                "type": "area",
                "id": "yard",
                "name": "Courtyard",
                "clock": { "mode": "superhot", "superhot_action_ms": 400 },
                "map": [
                  "+--+--+--+--+--+",
                  "|              |",
                  "+  +  +  +  +  +",
                  "|              |",
                  "+  +  +  +  +  +",
                  "|              |",
                  "+--+--+--+--+--+"
                ],
                "entries": { "start": { "at": [1, 1], "facing": "east" } },
                "continuous": {
                  "eye_height": 1.6,
                  "step_stride": 2.0,
                  "geometry": { "floor_z": 0 }
                },
                "interactables": [
                  {
                    "id": "knights_blade_door",
                    "name": "The Knight's Blade",
                    "kind": "door",
                    "pos": [3.0, 1.5, 1.0],
                    "radius": 1.0,
                    "reach": 5.0,
                    "event": "shop_hello"
                  },
                  {
                    "id": "bakers_wife_npc",
                    "name": "Baker's Wife",
                    "kind": "npc",
                    "pos": [1.5, 3.0, 1.0],
                    "radius": 0.8,
                    "reach": 5.0,
                    "event": "baker_hello"
                  }
                ]
              },
              {
                "type": "tactics",
                "id": "yard_tac",
                "area": "yard",
                "bodies": [
                  { "id": "party", "body": "tac-rules:party_body", "party": true },
                  {
                    "id": "imp1",
                    "body": "tac-rules:imp_body",
                    "control": "player",
                    "pos": [4.5, 1.5, 0.0],
                    "yaw": 270,
                    "members": [{ "id": "imp_m1", "monster": "tac-rules:imp" }]
                  },
                  {
                    "id": "barrel1",
                    "body": "tac-rules:barrel_body",
                    "pos": [1.5, 4.5, 0.0],
                    "yaw": 0,
                    "members": [{ "id": "barrel_m1", "monster": "tac-rules:barrel_hp" }]
                  }
                ]
              },
              {
                "type": "campaign",
                "id": "tac_fixture",
                "name": "Tactical Fixture",
                "start": { "area": "yard", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["roderick"]
              }
            ]
            """);

        return campDir;
    }

    [Fact]
    public void TacticalFigures_DefeatedMidAction_StaysOnDeathClip_AndCorpseFalseDespawnsAfterDeathClip()
    {
        using TempModules scratch = new();
        WriteDefeatFixture(scratch);
        List<string> containers = new[] { "tac-rules", "tac-art", "tac-camp" }
            .Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            using SceneView view = new(engine, library);
            Assert.True(debug.Start("tac-camp", "7").Succeeded);

            // Initial show creates figures for both imp1 (corpse: true) and barrel1 (corpse: false).
            view.Show(session);
            BillboardFigure impFig = Assert.IsType<BillboardFigure>(view.Tactical.FigureOf("imp1"));
            BillboardFigure barrelFig = Assert.IsType<BillboardFigure>(view.Tactical.FigureOf("barrel1"));
            Assert.Equal("idle", impFig.ActiveAnimation);
            Assert.Equal("idle", barrelFig.ActiveAnimation);

            // Start slow_swing on imp1's actor (imp_m1) so imp1 has an active RunningAction (windup_ms: 800).
            session.Execute(engine, "act slow_swing imp_m1");
            view.Show(session);
            Assert.Equal("attack", impFig.ActiveAnimation);

            // Kill imp1 mid-windup in a single defeat batch (which emits ActionInterruptedFact + defeat together!).
            CampaignRunner runner = session.Runner!;
            TacticsState tactics = TacticsDomain.StateOf(runner.State.Domains);
            TacticalBody impBody = tactics.Areas[runner.State.Area.QualifiedId]["imp1"];
            Assert.Contains(impBody.Actors.Values, a => a.Action is not null);

            // Fire quick_strike from Roderick east at imp1 (50 damage kills 10 HP imp1 during its windup!).
            session.Execute(engine, "act quick_strike roderick");
            session.Execute(engine, "wait 250ms");
            view.Show(session);

            // Bug #11773 part 1: imp1 MUST stay on its "death" clip and NOT snap back to "idle"!
            Assert.Contains("imp1", tactics.Defeated[runner.State.Area.QualifiedId]);
            Assert.NotNull(view.Tactical.FigureOf("imp1"));
            Assert.Equal("death", impFig.ActiveAnimation);

            // Even if another news batch arrives later, imp1 remains a corpse in "death".
            session.Execute(engine, "wait 500ms");
            view.Show(session);
            Assert.NotNull(view.Tactical.FigureOf("imp1"));
            Assert.Equal("death", impFig.ActiveAnimation);

            // Bug #11773 part 2: turn 90 deg south toward barrel1 (corpse: false), destroy it -> plays "death" (0.2s) then despawns!
            session.Execute(engine, "turn 90");
            session.Execute(engine, "act quick_strike roderick");
            session.Execute(engine, "wait 250ms");
            view.Show(session);
            Assert.Contains("barrel1", tactics.Defeated[runner.State.Area.QualifiedId]);
            Assert.NotNull(view.Tactical.FigureOf("barrel1"));
            Assert.Equal("death", barrelFig.ActiveAnimation);

            // Advance past the 0.2s death clip duration -> barrel1 retires and disappears cleanly!
            session.Execute(engine, "wait 300ms");
            view.Show(session);
            Assert.Null(view.Tactical.FigureOf("barrel1"));
            Assert.NotNull(view.Tactical.FigureOf("imp1")); // corpse: true still stays!
        });
    }

    [Fact]
    public void ApostropheTokenization_ContinuousMatching_EquipDisplayNames_SuperhotQueries_AndInlineDamageWork()
    {
        // 1. Apostrophe tokenization: embedded & trailing apostrophes do NOT fail with "unterminated quote".
        (List<string>? openTokens, string? openErr) = CombatScript.Tokenize("open the knight's blade");
        Assert.Null(openErr);
        Assert.Equal(["open", "the", "knight's", "blade"], openTokens);

        (List<string>? talkTokens, string? talkErr) = CombatScript.Tokenize("talk baker's wife");
        Assert.Null(talkErr);
        Assert.Equal(["talk", "baker's", "wife"], talkTokens);

        (List<string>? quotedTokens, string? quotedErr) = CombatScript.Tokenize("equip 1 'Iron Longsword'");
        Assert.Null(quotedErr);
        Assert.Equal(["equip", "1", "Iron Longsword"], quotedTokens);

        Assert.Equal(["open", "the", "knight's", "blade"], CampaignRunner.SplitWords("open the knight's blade"));
        Assert.Equal(["talk", "baker's", "wife"], CampaignRunner.SplitWords("talk baker's wife"));
        Assert.Equal(["equip", "1", "Iron Longsword"], CampaignRunner.SplitWords("equip 1 'Iron Longsword'"));

        // Unterminated double quote still errors as expected.
        (_, string? badQuoteErr) = CombatScript.Tokenize("combat \"unterminated");
        Assert.NotNull(badQuoteErr);

        using TempModules scratch = new();
        WriteDefeatFixture(scratch);
        List<string> containers = new[] { "tac-rules", "tac-art", "tac-camp" }
            .Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("tac-camp", "7").Succeeded);

            CampaignRunner runner = session.Runner!;

            // 2. Superhot zero-cost queries & refused commands must NOT advance simulation clock!
            long elapsedBefore = runner.State.Clock.ElapsedMs;
            foreach (string freeCmd in new[] { "look", "members", "behaviors", "targets quick_strike", "sight imp1", "boguscmd" })
            {
                DebugCommandResult res = debug.Play(freeCmd);
                Assert.True(res.Succeeded, $"{freeCmd}: {res.Message}");
                Assert.Equal(elapsedBefore, runner.State.Clock.ElapsedMs);
            }

            // 3. Continuous 3D observe exposes stepStride + non-empty actors for tactical bodies!
            using (JsonDocument obs = JsonDocument.Parse(debug.Observe("summary").Message))
            {
                JsonElement root = obs.RootElement;
                Assert.True(root.GetProperty("position").GetProperty("continuous").GetBoolean());
                Assert.Equal(2.0, root.GetProperty("position").GetProperty("stepStride").GetDouble(), 3);
                JsonElement actors = root.GetProperty("actors");
                Assert.True(actors.GetArrayLength() >= 1);
                Assert.Contains(actors.EnumerateArray(), a =>
                    a.GetProperty("id").GetString() == "imp1"
                    && a.GetProperty("tactical").GetBoolean()
                    && a.GetProperty("hostile").GetBoolean());
            }

            // 4. Apostrophe entity commands work both WITH and WITHOUT apostrophes via tales.play!
            DebugCommandResult openWithApos = debug.Play("open the knight's blade");
            Assert.True(openWithApos.Succeeded);
            Assert.Contains("Welcome to The Knight's Blade!", openWithApos.Message, StringComparison.Ordinal);

            DebugCommandResult openWithoutApos = debug.Play("open knights blade");
            Assert.True(openWithoutApos.Succeeded);
            Assert.Contains("Welcome to The Knight's Blade!", openWithoutApos.Message, StringComparison.Ordinal);

            DebugCommandResult talkWithApos = debug.Play("talk baker's wife");
            Assert.True(talkWithApos.Succeeded);
            Assert.Contains("The Baker's Wife offers warm bread.", talkWithApos.Message, StringComparison.Ordinal);

            DebugCommandResult talkWithoutApos = debug.Play("talk bakers wife");
            Assert.True(talkWithoutApos.Succeeded);
            Assert.Contains("The Baker's Wife offers warm bread.", talkWithoutApos.Message, StringComparison.Ordinal);

            // 5. `equip` resolves carried display names (multi-word and substring) and never dumps full catalog on miss!
            DebugCommandResult equipMiss = debug.Play("equip Roderick Excalibur");
            Assert.True(equipMiss.Succeeded);
            Assert.Contains("There is no item 'Excalibur'", equipMiss.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("catalog_halberd", equipMiss.Message, StringComparison.Ordinal);
            Assert.Contains("iron_longsword", equipMiss.Message, StringComparison.Ordinal);

            DebugCommandResult equipHit = debug.Play("equip Roderick Iron Longsword");
            Assert.True(equipHit.Succeeded);
            Assert.Contains(runner.State.Party[0].Equipment.Copies, c => c.Item.Id == "iron_longsword");

            DebugCommandResult unequipHit = debug.Play("unequip Roderick Longsword");
            Assert.True(unequipHit.Succeeded);
            Assert.Empty(runner.State.Party[0].Equipment.Copies);

            // 6. On-map tactical damage surfaces concise inline `Damage taken:` warning on tales.play output!
            DebugCommandResult swingStart = debug.Play("act slow_swing imp_m1");
            Assert.True(swingStart.Succeeded, swingStart.Message);
            DebugCommandResult hitOut = debug.Play("wait 1200ms");
            Assert.True(hitOut.Succeeded);
            Assert.Contains("Damage taken: Roderick -5 HP (35/40).", hitOut.Message, StringComparison.Ordinal);
            Assert.Contains("Hostiles nearby:", hitOut.Message, StringComparison.Ordinal);
        });
    }
}
