using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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

public sealed class RealTimeClockTests
{

    private static CampaignRunner Start(ModuleSet set, ulong seed = 42UL)
    {
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    internal static void WriteFixture(
        string root,
        string? campaignExtra = null,
        string? areaExtra = null,
        bool archer = false,
        string? archerMembers = null,
        string? extraRulesJson = null,
        string? h4Class = null,
        string? h4Equipment = null,
        string? h4Spells = null,
        string? h4Pack = null)
    {
        string rulesDir = Path.Combine(root, "phased-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "phased-rules", "kind": "ruleset", "version": "1.0.0", "title": "Phased Rules", "requires": [], "provenance": "Original test fixture." }
            """);
        string extraRules = string.IsNullOrWhiteSpace(extraRulesJson) ? "" : $",\n{extraRulesJson.Trim().TrimStart(',').TrimEnd(',')}";
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), $$"""
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 30, "default": 14 },
              { "type": "slot_layout", "id": "slots2", "name": "2 to a cell", "slots": [ { "id": "s1", "x": 0, "y": 0 }, { "id": "s2", "x": 0, "y": 0 } ] },
              { "type": "slot_layout", "id": "slots3", "name": "3 to a cell", "slots": [ { "id": "s1", "x": 0, "y": 0 }, { "id": "s2", "x": 0, "y": 0 }, { "id": "s3", "x": 0, "y": 0 } ] },
              { "type": "slot_layout", "id": "slots4", "name": "4 to a cell", "slots": [ { "id": "s1", "x": 0, "y": 0 }, { "id": "s2", "x": 0, "y": 0 }, { "id": "s3", "x": 0, "y": 0 }, { "id": "s4", "x": 0, "y": 0 } ] },
              { "type": "slot_layout", "id": "slots6", "name": "6 to a cell", "slots": [ { "id": "s1", "x": 0, "y": 0 }, { "id": "s2", "x": 0, "y": 0 }, { "id": "s3", "x": 0, "y": 0 }, { "id": "s4", "x": 0, "y": 0 }, { "id": "s5", "x": 0, "y": 0 }, { "id": "s6", "x": 0, "y": 0 } ] },
              { "type": "formation", "id": "rows2", "name": "Two by two", "positions": [ { "at": [-1, 0], "label": "front-left" }, { "at": [1, 0], "label": "front-right" }, { "at": [-1, 1], "label": "back-left" }, { "at": [1, 1], "label": "back-right" } ] },
              { "type": "formation", "id": "pair", "name": "A pair", "positions": [ { "at": [-1, 0], "label": "left" }, { "at": [1, 0], "label": "right" } ] },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "derived", "id": "defense", "name": "Defense", "value": "10" },
              { "type": "derived", "id": "move_speed", "name": "Speed", "value": "3" },
              { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true },
              { "type": "track", "id": "mp", "name": "Mana", "max": "12" },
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
                "type": "advancement",
                "id": "xp_levels",
                "name": "XP",
                "kind": "experience",
                "experience": "class",
                "experience_to": "survivors",
                "training": { "cost": "0", "currency": "gold", "days": "1" }
              },
              {
                "type": "check",
                "id": "sure_hit",
                "name": "Strike",
                "roll": "1d20",
                "bonus": "100",
                "target": "target.defense",
                "succeeds": "at-least"
              },
              {
                "type": "action",
                "id": "weapon_strike",
                "name": "Weapon Strike",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "use.range",
                "parameters": ["damage", "range"],
                "check": "sure_hit",
                "outcomes": {
                  "success": [{ "op": "damage", "track": "hp", "amount": "use.damage", "damage_type": "physical" }]
                }
              },
              {
                "type": "action",
                "id": "monster_attack",
                "name": "Monster Attack",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "use.range",
                "parameters": ["damage", "range"],
                "always": [{ "op": "damage", "track": "hp", "amount": "use.damage", "damage_type": "physical" }]
              },
              {
                "type": "item",
                "id": "sword",
                "name": "Longsword",
                "kind": "weapon",
                "cost": 15,
                "currency": "gold",
                "weight": 3,
                "parameters": { "damage": "6", "range": "1" }
              },
              {
                "type": "item",
                "id": "bow",
                "name": "Short Bow",
                "kind": "weapon",
                "cost": 20,
                "currency": "gold",
                "weight": 2,
                "parameters": { "damage": "5", "range": "4" }
              },
              {
                "type": "class",
                "id": "fighter",
                "name": "Fighter",
                "levels": [
                  { "xp": 0, "hp": "30" },
                  { "xp": 500, "hp": "1d10" }
                ],
                "actions": [{ "action": "weapon_strike", "from_item": "weapon" }]
              },
              {
                "type": "monster",
                "id": "goblin",
                "name": "Goblin",
                "xp": 15,
                "tracks": { "hp": "20", "mp": "0" },
                "stats": { "might": 10, "defense": 10, "move_speed": 3 },
                "actions": [{ "action": "monster_attack", "name": "Dirk", "damage": "3", "range": "1" }]
              },
              {
                "type": "monster",
                "id": "archer",
                "name": "Skeleton Archer",
                "xp": 25,
                "tracks": { "hp": "12", "mp": "0" },
                "stats": { "might": 10, "defense": 10, "move_speed": 3 },
                "actions": [{ "action": "monster_attack", "name": "Bone Bow", "damage": "4", "range": "4" }]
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
                "defeated": "self.hp <= 0",
                "presentation": "first_person"
              },
              { "type": "body", "id": "probe_party", "name": "The probe", "size": 4, "faction": "party", "step_ms": 400, "turn_ms": 200, "actions": ["loose"] },
              { "type": "body", "id": "archer", "name": "Skeleton Archer", "size": 1, "faction": "dead", "step_ms": 600, "turn_ms": 300, "actions": ["bone_bolt"] },
              { "type": "timed_action", "id": "loose", "name": "Loose", "windup_ms": "300", "effect_ms": "50", "recovery_ms": "400", "target": { "shape": "line", "range": 4, "cell_ms": 100 }, "hit": [ { "op": "damage", "amount": "5", "track": "hp" } ] },
              { "type": "timed_action", "id": "bone_bolt", "name": "Bone bolt", "windup_ms": "500", "effect_ms": "50", "recovery_ms": "500", "target": { "shape": "line", "range": 4, "cell_ms": 120 }, "hit": [ { "op": "damage", "amount": "4", "track": "hp" } ] },
              {
                "type": "tactical_behavior",
                "id": "sniper",
                "name": "Sniper",
                "sight": 5,
                "view": "around",
                "start": "wait",
                "states": {
                  "wait": { "do": "alert", "to": [ { "state": "shoot", "when": "behavior.foes_seen > 0" } ] },
                  "shoot": { "do": "hold_range", "act": "bone_bolt", "min": 2, "max": 4 }
                }
              }{{extraRules}}
            ]
            """);

        string artDir = Path.Combine(root, "phased-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllBytes(Path.Combine(artDir, "walls.png"), SolidPng(512, 128, 100, 100, 110));
        File.WriteAllBytes(Path.Combine(artDir, "mob.png"), SolidPng(16, 16, 180, 60, 60));
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            { "format": 1, "id": "phased-art", "kind": "assets", "version": "1.0.0", "title": "Phased Art", "requires": [], "provenance": "Original test fixture." }
            """);
        File.WriteAllText(Path.Combine(artDir, "assets.json"), """
            [
              {
                "type": "asset",
                "id": "walls",
                "media": "image",
                "file": "walls.png",
                "regions": {
                  "wall": [0, 0, 128, 128],
                  "door": [128, 0, 128, 128],
                  "floor": [256, 0, 128, 128],
                  "ceiling": [384, 0, 128, 128]
                }
              },
              { "type": "asset", "id": "mob_sprite", "media": "sheet", "file": "mob.png", "frame_size": [16, 16], "faces": "right", "height": 1 }
            ]
            """);

        string campDir = Path.Combine(root, "phased-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "phased-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Phased Probe",
              "requires": [
                { "id": "phased-rules", "version": "^1.0.0" },
                { "id": "phased-art", "version": "^1.0.0" }
              ],
              "provenance": "Original test fixture."
            }
            """);

        string campProps = string.IsNullOrWhiteSpace(campaignExtra) ? "" : $"\n    {campaignExtra.Trim().TrimEnd(',')},";
        string areaProps = string.IsNullOrWhiteSpace(areaExtra) ? "" : $"\n    {areaExtra.Trim().TrimEnd(',')},";
        string archerBody = archer
            ? """, { "id": "skel_archer", "body": "phased-rules:archer", "at": [3, 0], "facing": "west", "members": """
                + (archerMembers ?? """[ { "monster": "phased-rules:archer" } ]""")
                + """, "behavior": "phased-rules:sniper" }"""
            : "";
        string h4ClassRef = h4Class ?? "phased-rules:fighter";
        string h4Equip = h4Equipment ?? """["phased-rules:bow"]""";
        string h4SpellList = h4Spells ?? "[]";
        string h4PackList = h4Pack ?? "[]";

        File.WriteAllText(Path.Combine(campDir, "campaign.json"), $$"""
            [
              {
                "type": "npc",
                "id": "h1",
                "character": {
                  "name": "Alden",
                  "creation": "phased-rules:standard",
                  "levels": [{ "class": "phased-rules:fighter", "gain": 30 }],
                  "experience": 0,
                  "attributes": { "might": 16 },
                  "tracks": { "hp": { "current": 30, "max": 30 }, "mp": { "current": 12, "max": 12 } },
                  "balances": { "gold": 50 },
                  "equipment": ["phased-rules:sword"],
                  "pack": [],
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "npc",
                "id": "h2",
                "character": {
                  "name": "Bryn",
                  "creation": "phased-rules:standard",
                  "levels": [{ "class": "phased-rules:fighter", "gain": 30 }],
                  "experience": 0,
                  "attributes": { "might": 15 },
                  "tracks": { "hp": { "current": 30, "max": 30 }, "mp": { "current": 12, "max": 12 } },
                  "balances": { "gold": 50 },
                  "equipment": ["phased-rules:sword"],
                  "pack": [],
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "npc",
                "id": "h3",
                "character": {
                  "name": "Cora",
                  "creation": "phased-rules:standard",
                  "levels": [{ "class": "phased-rules:fighter", "gain": 25 }],
                  "experience": 0,
                  "attributes": { "might": 12 },
                  "tracks": { "hp": { "current": 25, "max": 25 }, "mp": { "current": 12, "max": 12 } },
                  "balances": { "gold": 50 },
                  "equipment": ["phased-rules:sword"],
                  "pack": [],
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "npc",
                "id": "h4",
                "character": {
                  "name": "Dax",
                  "creation": "phased-rules:standard",
                  "levels": [{ "class": "{{h4ClassRef}}", "gain": 25 }],
                  "experience": 0,
                  "attributes": { "might": 12 },
                  "tracks": { "hp": { "current": 25, "max": 25 }, "mp": { "current": 12, "max": 12 } },
                  "balances": { "gold": 50 },
                  "equipment": {{h4Equip}},
                  "pack": {{h4PackList}},
                  "spells": {{h4SpellList}},
                  "conditions": []
                }
              },
              {
                "type": "campaign",
                "id": "probe",
                "name": "Probe",{{campProps}}
                "start": { "area": "sewer", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["h1", "h2", "h3", "h4"]
              },
              {
                "type": "area",
                "id": "sewer",
                "name": "Upper Sewer",
                "wall_set": "phased-art:walls",
                "cell_slots": "phased-rules:slots4",{{areaProps}}
                "map": [
                  "+--+--+--+--+--+",
                  "|              |",
                  "+  +  +  +  +  +",
                  "|              |",
                  "+--+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "sewer",
                "area": "sewer",
                "bodies": [ { "id": "party", "body": "phased-rules:probe_party", "party": true }{{archerBody}} ]
              }
            ]
            """);
    }

    [Fact]
    public void SchemaDescribesAndValidatesClockAndFormation()
    {
        using StringWriter areaOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "area"], areaOut, Rules.RepositoryRoot));
        Assert.Contains("clock", areaOut.ToString(), StringComparison.Ordinal);

        using StringWriter campOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "campaign"], campOut, Rules.RepositoryRoot));
        string campText = campOut.ToString();
        Assert.Contains("clock", campText, StringComparison.Ordinal);
        Assert.Contains("formation", campText, StringComparison.Ordinal);

        // The grid beat and its cooldowns are gone; a clock names only its mode (and the campaign its step).
        using TempModules oldTick = new();
        WriteFixture(oldTick.Root, campaignExtra: """ "clock": { "mode": "real_time", "tick_ms": 500 } """);
        ModuleSet oldTickSet = ModuleLoader.Load(Path.Combine(oldTick.Root, "phased-camp"), [oldTick.Root]);
        Assert.Contains(oldTickSet.Diagnostics, d => d.JsonPath?.Contains("tick_ms", StringComparison.Ordinal) == true);

        using TempModules badFront = new();
        WriteFixture(badFront.Root, campaignExtra: """ "formation": "phased-rules:pair" """);
        ModuleSet badFrontSet = ModuleLoader.Load(Path.Combine(badFront.Root, "phased-camp"), [badFront.Root]);
        Assert.Contains(badFrontSet.Diagnostics, d => d.Rule == "formation.party" && d.Message.Contains("places for 2", StringComparison.Ordinal));

        using TempModules overridden = new();
        WriteFixture(
            overridden.Root,
            campaignExtra: """ "clock": { "mode": "turn", "step_ms": 20 }, "formation": "phased-rules:rows2" """,
            areaExtra: """ "clock": { "mode": "real_time" } """);
        ModuleSet set = ModuleLoader.Load(Path.Combine(overridden.Root, "phased-camp"), [overridden.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        CampaignRunner runner = Start(set);
        Assert.True(runner.EvaluateClock().IsRealTime);
        Assert.Equal([0, 0, 1, 1], runner.State.Party.Select(member => runner.FormationRow(member)!.Value).ToArray());
    }

    [Fact]
    public void ARealTimeAreasCreaturesAreItsTacticsBodiesNotAreaActors()
    {
        const string Goblin = """ "actors": [ { "id": "gob", "name": "Goblin", "at": [3, 0], "sprite": "phased-art:mob_sprite", "event": "gob_talk" } ] """;

        // The campaign's clock makes the area real-time, so its actor is refused, where it stands.
        using TempModules realTime = new();
        WriteFixture(realTime.Root, campaignExtra: """ "clock": { "mode": "real_time" } """, areaExtra: Goblin);
        AddGoblinTalk(realTime.Root);
        ModuleSet refused = ModuleLoader.Load(Path.Combine(realTime.Root, "phased-camp"), [realTime.Root]);
        ModuleDiagnostic problem = Assert.Single(refused.Diagnostics, d => d.Rule == "area.real-time-actors");
        Assert.Equal("$[5].actors", problem.JsonPath);
        Assert.Contains("tactics definition", problem.Message, StringComparison.Ordinal);

        // The area's own turn clock keeps area actors, though the campaign runs in real time.
        using TempModules turn = new();
        WriteFixture(turn.Root, campaignExtra: """ "clock": { "mode": "real_time" } """, areaExtra: """ "clock": { "mode": "turn" }, """ + Goblin);
        AddGoblinTalk(turn.Root);
        ModuleSet kept = ModuleLoader.Load(Path.Combine(turn.Root, "phased-camp"), [turn.Root]);
        Assert.DoesNotContain(kept.Diagnostics, d => d.Rule is "area.real-time-actors" or "area.actor" or "definition.reference");

        // An area actor that would fight is refused in any clock, naming the tactics body to use instead.
        using TempModules hostile = new();
        WriteFixture(hostile.Root, areaExtra: """ "actors": [ { "id": "gob", "name": "Goblin", "at": [3, 0], "sprite": "phased-art:mob_sprite", "monster": "phased-rules:goblin" } ] """);
        ModuleSet fights = ModuleLoader.Load(Path.Combine(hostile.Root, "phased-camp"), [hostile.Root]);
        ModuleDiagnostic monster = Assert.Single(fights.Diagnostics, d => d.Rule == "area.actor-hostile");
        Assert.Equal("$[5].actors[0].monster", monster.JsonPath);
        Assert.Contains("body of the area's tactics definition", monster.Message, StringComparison.Ordinal);
        Assert.Contains("\"stepped\"", monster.Message, StringComparison.Ordinal);
    }

    /// <summary>Adds the goblin's talk event to the fixture's campaign.</summary>
    private static void AddGoblinTalk(string root)
    {
        string campaign = Path.Combine(root, "phased-camp", "campaign.json");
        string text = File.ReadAllText(campaign).TrimEnd();
        File.WriteAllText(campaign, text[..^1] + """, { "type": "event", "id": "gob_talk", "kind": "text", "text": "Grr." } ]""");
    }

    [Fact]
    public void AGameSessionsPauseAndOverlaysHoldTheTacticalAreasClock()
    {
        using TempModules scratch = new();
        WriteFixture(
            scratch.Root,
            campaignExtra: """ "clock": { "mode": "real_time" }, "formation": "phased-rules:rows2" """,
            archer: true);

        string rulesPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "phased-rules"), scratch);
        string artPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "phased-art"), scratch);
        string campPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "phased-camp"), scratch);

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

            // Paused, the Engine's frames pass no game time: the archer never sees the party.
            using (JsonDocument pauseCmd = JsonDocument.Parse("""{"action":"pause","paused":true}"""))
            {
                GameCommands.Run(session, engine, pauseCmd.RootElement);
            }

            Assert.True(session.ClockPaused);
            Assert.True(session.HoldsWorld);
            Assert.False(Frames(session, engine, 45));
            Assert.Equal(0, session.Runner!.State.Clock.Step);

            // Resumed, 250 ms of 60 Hz frames run twelve 20 ms steps, and the archer starts its bolt.
            using (JsonDocument resumeCmd = JsonDocument.Parse("""{"action":"pause","paused":false}"""))
            {
                GameCommands.Run(session, engine, resumeCmd.RootElement);
            }

            Assert.False(session.ClockPaused);
            Assert.False(session.HoldsWorld);
            Assert.True(Frames(session, engine, 15));
            Assert.Equal(12, session.Runner.State.Clock.Step);
            Assert.Contains(session.Log, line => line.Contains("Skeleton Archer's Bone bolt", StringComparison.Ordinal));

            // Dax, in the back rank, looses an arrow along the line; the projection shows the clock, ranks and both bodies.
            session.Execute(engine, "act loose Dax");
            JsonObject projection = SessionProjection.Build(session);
            JsonObject clock = Assert.IsType<JsonObject>(projection["clock"]);
            Assert.Equal("real_time", clock["mode"]!.GetValue<string>());
            Assert.Equal(20, clock["stepMs"]!.GetValue<int>());
            Assert.Equal(250, clock["elapsedMs"]!.GetValue<long>());
            Assert.False(clock["paused"]!.GetValue<bool>());
            JsonArray party = Assert.IsType<JsonArray>(projection["party"]);
            Assert.Equal(["front", "front", "back", "back"], party.Select(member => member!["row"]!.GetValue<string>()).ToArray());
            JsonArray bodies = Assert.IsType<JsonArray>(projection["slices"]!["tactics"]!["bodies"]);
            Assert.Contains(bodies, body => body!["id"]!.GetValue<string>() == "skel_archer");

            // An open menu or sheet holds the clock without changing the player's pause.
            long held = session.Runner.State.Clock.Step;
            using (JsonDocument openOverlay = JsonDocument.Parse("""{"action":"overlay","open":true}"""))
            {
                GameCommands.Run(session, engine, openOverlay.RootElement);
            }

            Assert.True(session.OverlayOpen);
            Assert.False(session.ClockPaused);
            Assert.True(session.HoldsWorld);
            Assert.False(Frames(session, engine, 60));
            Assert.Equal(held, session.Runner.State.Clock.Step);

            using (JsonDocument closeOverlay = JsonDocument.Parse("""{"action":"overlay","open":false}"""))
            {
                GameCommands.Run(session, engine, closeOverlay.RootElement);
            }

            Assert.False(session.OverlayOpen);
            Frames(session, engine, 15);
            Assert.True(session.Runner.State.Clock.Step > held);

            // Opening and closing an overlay while paused leaves the clock paused.
            using (JsonDocument pauseAgain = JsonDocument.Parse("""{"action":"pause","paused":true}"""))
            {
                GameCommands.Run(session, engine, pauseAgain.RootElement);
            }

            using (JsonDocument openOverlay2 = JsonDocument.Parse("""{"action":"overlay","open":true}"""))
            {
                GameCommands.Run(session, engine, openOverlay2.RootElement);
            }

            using (JsonDocument closeOverlay2 = JsonDocument.Parse("""{"action":"overlay","open":false}"""))
            {
                GameCommands.Run(session, engine, closeOverlay2.RootElement);
            }

            held = session.Runner.State.Clock.Step;
            Assert.True(session.ClockPaused);
            Assert.False(Frames(session, engine, 60));
            Assert.Equal(held, session.Runner.State.Clock.Step);
        });
    }

    [Fact]
    public void AGameSessionsClockReplaysExactlyFromItsExportedScript()
    {
        using TempModules scratch = new();
        WriteFixture(
            scratch.Root,
            campaignExtra: """ "clock": { "mode": "real_time" }, "formation": "phased-rules:rows2" """,
            archer: true);
        List<string> packs = new[] { "phased-rules", "phased-art", "phased-camp" }
            .Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch))
            .ToList();
        string sessionsDir = Path.Combine(scratch.Root, "sessions");
        string? logPath = null;
        List<string> gameFacts = [];
        long gameStep = 0;
        int gameRemainderMs = 0;
        string gameSave = "";
        List<(string Command, long Step)> commandSteps = [];

        using (EngineTestHost host = EngineTestHost.Create())
        {
            host.Call(engine =>
            {
                GameSession session = new(new ModuleLibrary(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList()));
                session.Recorder.LogDirectory = sessionsDir;
                session.SetVerboseJournal(true);
                session.Refresh();
                string bundle = Assert.Single(session.Campaigns).Bundle;
                using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "42" })))
                {
                    GameCommands.Run(session, engine, open.RootElement);
                }

                Assert.True(session.Recorder.Active);
                logPath = session.Recorder.LogPath;

                // One 30 Hz frame leaves part of a step (33 ms: step 1, 13 ms over); a typed wait then
                // finishes it (step 2, 3 ms over), and a wait typed while paused passes nothing.
                session.AdvanceClock(engine, 1, 1.0 / 30.0);
                Assert.Equal(13, session.Runner!.State.Clock.RemainderMs);
                Input(session, engine, """{"action":"play","command":"wait 10ms"}""");
                Assert.Equal(2, session.Runner.Step);
                Input(session, engine, """{"action":"pause","paused":true}""");
                Input(session, engine, """{"action":"play","command":"wait 1s"}""");
                Input(session, engine, """{"action":"pause","paused":false}""");
                Assert.Equal(2, session.Runner.Step);

                // 30 Hz frames, a shot between steps, a pause the Engine holds, then 60 Hz frames.
                for (int i = 0; i < 17; i++)
                {
                    session.AdvanceClock(engine, 1, 1.0 / 30.0);
                }

                Input(session, engine, """{"action":"play","command":"act loose Dax"}""");
                for (int i = 0; i < 23; i++)
                {
                    session.AdvanceClock(engine, 1, 1.0 / 30.0);
                }

                Input(session, engine, """{"action":"pause","paused":true}""");
                Assert.False(Frames(session, engine, 40));
                Input(session, engine, """{"action":"pause","paused":false}""");
                Frames(session, engine, 61);
                Input(session, engine, """{"action":"play","command":"act loose Dax"}""");
                Frames(session, engine, 47);
                session.Recorder.Flush(session);
                int entriesAfterFlush = session.Recorder.Entries.Count;
                session.Recorder.Flush(session);
                Assert.Equal(entriesAfterFlush, session.Recorder.Entries.Count);

                commandSteps = session.Recorder.Entries
                    .Where(entry => entry.Action != "wait" && entry.Accepted && entry.ScriptLines.Count > 0)
                    .Select(entry => (entry.ScriptLines[0], entry.Step!.Value))
                    .ToList();
                gameStep = session.Runner!.Step;
                gameRemainderMs = session.Runner.State.Clock.RemainderMs;
                Assert.True(gameRemainderMs > 0);
                gameSave = SaveFile.ToJson(session.Runner.State, session.Set!);
                gameFacts = session.Log.Where(line => !line.StartsWith("> ", StringComparison.Ordinal)).ToList();
                Assert.Contains(session.Recorder.Entries, entry => entry.Action == "wait" && entry.Step == 0);
                Assert.All(session.Recorder.Entries.Where(entry => entry.Action == "play"), entry => Assert.NotNull(entry.Step));
            });
        }

        string scriptPath = Path.Combine(scratch.Root, "replay.script");
        using StringWriter exportOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["replay", "export", logPath!, "--out", scriptPath, "--json"], exportOut, scratch.Root));
        using JsonDocument export = JsonDocument.Parse(exportOut.ToString());
        List<string> partyFiles = export.RootElement.GetProperty("partyFiles").EnumerateArray().Select(file => file.GetString()!).ToList();
        string script = File.ReadAllText(scriptPath);
        // Every command is reached at the same instant, including sub-step time before the command.
        List<string> scriptLines = script.ReplaceLineEndings("\n").Split('\n').Where(line => line.Length > 0 && !line.StartsWith('#')).ToList();
        List<(string Command, long Step)> replaySteps = [];
        long replayMs = 0;
        bool paused = false;
        for (int i = 0; i < scriptLines.Count; i++)
        {
            string line = scriptLines[i];
            paused = line == "pause" || (paused && line != "resume");
            if (line.StartsWith("wait ", StringComparison.Ordinal) && !paused)
            {
                int ms = CampaignRunner.ParseDuration(line[5..])!.Value;
                replayMs += ms;
            }
            else
            {
                replaySteps.Add((line, replayMs / 20));
            }
        }

        Assert.Equal((gameStep * 20) + gameRemainderMs, replayMs);

        Assert.Equal(commandSteps, replaySteps);
        Assert.Equal([("pause", 2L), ("wait 1s", 2L), ("resume", 2L)], replaySteps.Take(3));
        Assert.Equal(("act loose Dax", 30L), replaySteps[3]); // 18 frames are 600 ms: 30 steps
        Assert.DoesNotContain("tick", script, StringComparison.Ordinal);

        using StringWriter playOut = new();
        string savePath = Path.Combine(scratch.Root, "replayed.json");
        List<string> playArgs = ["play", "--campaign", "phased-camp", "--modules", ".", "--seed", "42", "--script", scriptPath, "--save", savePath, "--fail-on-refusal"];
        if (partyFiles.Count > 0)
        {
            playArgs.AddRange(["--party", string.Join(',', partyFiles)]);
        }

        int code = TalesCli.Run(playArgs, playOut, scratch.Root);
        Assert.True(code == TalesCli.Ok, playOut.ToString());
        List<string> replayFacts = playOut.ToString().Split('\n')
            .Where(line => line.StartsWith("  ", StringComparison.Ordinal))
            .Select(line => Regex.Replace(line[2..].TrimEnd('\r'), @"  \[[^\]]*\]$", ""))
            .ToList();
        Assert.Equal(gameFacts, replayFacts);
        Assert.Contains(gameFacts, fact => fact.Contains("Skeleton Archer", StringComparison.Ordinal));

        using JsonDocument replayed = JsonDocument.Parse(File.ReadAllText(savePath));
        JsonElement clockState = replayed.RootElement.GetProperty("sections").GetProperty("clock").GetProperty("state");
        Assert.Equal(gameStep * 20, clockState.GetProperty("elapsed_ms").GetInt64());
        Assert.Equal(gameRemainderMs, clockState.GetProperty("remainder_ms").GetInt32());
        Assert.True(
            JsonNode.DeepEquals(JsonNode.Parse(gameSave)!["sections"], JsonNode.Parse(File.ReadAllText(savePath))!["sections"]),
            $"game:\n{gameSave}\nreplayed:\n{File.ReadAllText(savePath)}");
    }

    [Theory]
    [InlineData("")]
    [InlineData("op({ op: \"advance_time\", minutes: 1 });")] // past the end of the frame it runs in
    [InlineData("op({ op: \"advance_time\", minutes: 6 / 60000 });")] // within it
    public void ASubStepTimerAndTheFollowingCommandReplayToTheSameSave(string timerAlso)
    {
        using TempModules scratch = new();
        WriteFixture(scratch.Root, campaignExtra: """ "clock": { "mode": "real_time", "step_ms": 20 } """);
        string campDir = Path.Combine(scratch.Root, "phased-camp");
        string manifestPath = Path.Combine(campDir, "module.json");
        JsonObject manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        manifest["scripts"] = JsonNode.Parse("""{ "files": ["scripts/substep.ts"], "state": { "fired": 0 } }""");
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        scratch.Write("phased-camp/scripts/substep.ts", $$"""
            command("arm-substep", () => { after(7, "probe"); });
            timer("probe", () => { const now = read("campaign.now_ms") as number; set("fired", now); say(`probe:${now}:${roll(100)}`); {{timerAlso}} });
            command("report-substep", (_words, state) => { say(`recorded:${state.fired}`); });
            """);
        string packsDir = Path.Combine(scratch.Root, "packs");
        Directory.CreateDirectory(packsDir);
        List<string> packs = new[] { "phased-rules", "phased-art", "phased-camp" }
            .Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch, Path.Combine(packsDir, id + ".rpak")))
            .ToList();
        string? logPath = null;
        string gameSave = "";
        using (EngineTestHost host = EngineTestHost.Create())
        {
            host.Call(engine =>
            {
                GameSession session = new(new ModuleLibrary(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList()));
                session.Recorder.LogDirectory = Path.Combine(scratch.Root, "sessions");
                session.Refresh();
                string bundle = Assert.Single(session.Campaigns).Bundle;
                Input(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "42" }));
                logPath = session.Recorder.LogPath;
                Input(session, engine, """{"action":"play","command":"arm-substep"}""");
                Assert.True(session.AdvanceClock(engine, 1, 1.0 / 60.0));
                Assert.Contains(session.Log, line => line.Contains("probe:7:", StringComparison.Ordinal));
                if (timerAlso.Length == 0)
                {
                    Assert.Equal(0, session.Runner!.Step);
                    Assert.Equal(16, session.Runner.State.Clock.RemainderMs);
                }
                else
                {
                    // Frames after the jump are replayed from where it ended.
                    long landed = session.Runner!.State.Clock.PresentMs;
                    session.AdvanceClock(engine, 1, 1.0 / 60.0);
                    Assert.Equal(landed + 17, session.Runner.State.Clock.PresentMs);
                }

                Input(session, engine, """{"action":"play","command":"report-substep"}""");
                Assert.Contains(session.Log, line => line.Contains("recorded:7", StringComparison.Ordinal));
                gameSave = SaveFile.ToJson(session.Runner!.State, session.Set!);
                session.Quit();
            });
        }

        string scriptPath = Path.Combine(scratch.Root, "substep-replay.script");
        using StringWriter exportOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["replay", "export", logPath!, "--out", scriptPath, "--json"], exportOut, scratch.Root));
        Assert.Contains("wait 16ms", File.ReadAllText(scriptPath), StringComparison.Ordinal);
        string savePath = Path.Combine(scratch.Root, "substep-replayed.json");
        using StringWriter playOut = new();
        int code = TalesCli.Run(["play", "--campaign", packs[2], "--modules", packsDir, "--seed", "42", "--script", scriptPath, "--save", savePath, "--fail-on-refusal"], playOut, scratch.Root);
        Assert.True(code == TalesCli.Ok, playOut.ToString());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(gameSave)!["sections"], JsonNode.Parse(File.ReadAllText(savePath))!["sections"]));
    }

    [Fact]
    public void RealTimeReplayKeepsSubStepTimeBeforeCommandsAndResumesCleanlyAfterFlush()
    {
        using TempModules scratch = new();
        WriteFixture(
            scratch.Root,
            campaignExtra: """ "clock": { "mode": "real_time" }, "formation": "phased-rules:rows2" """,
            archer: true);
        string packsDir = Path.Combine(scratch.Root, "packs");
        Directory.CreateDirectory(packsDir);
        List<string> packs = new[] { "phased-rules", "phased-art", "phased-camp" }
            .Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch, Path.Combine(packsDir, id + ".rpak")))
            .ToList();
        string? logPath = null;
        string gameSave = "";

        using (EngineTestHost host = EngineTestHost.Create())
        {
            host.Call(engine =>
            {
                GameSession session = new(new ModuleLibrary(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList()));
                session.Recorder.LogDirectory = Path.Combine(scratch.Root, "sessions");
                session.SetVerboseJournal(true);
                session.Refresh();
                string bundle = Assert.Single(session.Campaigns).Bundle;
                Input(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "42" }));
                logPath = session.Recorder.LogPath;

                // One 60 Hz frame advances 16 ms: zero whole steps, only remainder_ms = 16.
                Assert.False(Frames(session, engine, 1));
                Assert.Equal(0, session.Runner!.Step);
                Assert.Equal(16, session.Runner.State.Clock.RemainderMs);
                session.Recorder.Flush(session);

                // A second 60 Hz frame crosses step 1 (16 + 17 = 33 ms -> step 1, remainder 13),
                // then a command and a third 60 Hz frame (17 ms -> 50 ms total: step 2, remainder 10) before quitting.
                Frames(session, engine, 1);
                Assert.Equal(1, session.Runner.Step);
                Assert.Equal(13, session.Runner.State.Clock.RemainderMs);
                Input(session, engine, """{"action":"play","command":"act loose Dax"}""");
                Frames(session, engine, 1);
                Assert.Equal(2, session.Runner.Step);
                Assert.Equal(10, session.Runner.State.Clock.RemainderMs);
                gameSave = SaveFile.ToJson(session.Runner.State, session.Set!);
                session.Quit();
            });
        }

        string scriptPath = Path.Combine(scratch.Root, "replay.script");
        using StringWriter exportOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["replay", "export", logPath!, "--out", scriptPath, "--json"], exportOut, scratch.Root));

        string savePath = Path.Combine(scratch.Root, "replayed.json");
        using StringWriter playOut = new();
        int code = TalesCli.Run(["play", "--campaign", packs[2], "--modules", packsDir, "--seed", "42", "--script", scriptPath, "--save", savePath, "--fail-on-refusal"], playOut, scratch.Root);
        Assert.True(code == TalesCli.Ok, playOut.ToString());
        Assert.True(
            JsonNode.DeepEquals(JsonNode.Parse(gameSave)!["sections"], JsonNode.Parse(File.ReadAllText(savePath))!["sections"]),
            $"game:\n{gameSave}\nreplayed:\n{File.ReadAllText(savePath)}");
    }

    [Fact]
    public void AGameSessionInASteppedAreaReplaysToTheSameSave()
    {
        using TempModules scratch = new();
        WriteFixture(
            scratch.Root,
            campaignExtra: """ "clock": { "mode": "stepped" }, "formation": "phased-rules:rows2" """,
            archer: true);
        string packsDir = Path.Combine(scratch.Root, "packs");
        Directory.CreateDirectory(packsDir);
        List<string> packs = new[] { "phased-rules", "phased-art", "phased-camp" }
            .Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch, Path.Combine(packsDir, id + ".rpak")))
            .ToList();
        string? logPath = null;
        string gameSave = "";

        using (EngineTestHost host = EngineTestHost.Create())
        {
            host.Call(engine =>
            {
                GameSession session = new(new ModuleLibrary(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList()));
                session.Recorder.LogDirectory = Path.Combine(scratch.Root, "sessions");
                session.SetVerboseJournal(true);
                session.Refresh();
                string bundle = Assert.Single(session.Campaigns).Bundle;
                Input(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "42" }));
                logPath = session.Recorder.LogPath;

                // Frames pass no time here; each command runs the clock until the party is free,
                // and a typed wait passes its own time.
                Assert.False(Frames(session, engine, 30));
                Input(session, engine, """{"action":"play","command":"act loose Dax"}""");
                Assert.True(session.Runner!.Step > 0);
                Input(session, engine, """{"action":"play","command":"east"}""");
                Input(session, engine, """{"action":"play","command":"wait 700ms"}""");
                Frames(session, engine, 30);
                Input(session, engine, """{"action":"play","command":"act loose Dax"}""");
                Input(session, engine, """{"action":"play","command":"west"}""");
                session.Recorder.Flush(session);
                gameSave = SaveFile.ToJson(session.Runner.State, session.Set!);
            });
        }

        string scriptPath = Path.Combine(scratch.Root, "replay.script");
        using StringWriter exportOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["replay", "export", logPath!, "--out", scriptPath, "--json"], exportOut, scratch.Root));
        string script = File.ReadAllText(scriptPath);
        // Only the typed wait passes time of its own; the commands' runs are theirs.
        Assert.Equal(
            ["act loose Dax", "east", "wait 700ms", "act loose Dax", "west"],
            script.ReplaceLineEndings("\n").Split('\n').Where(line => line.Length > 0 && !line.StartsWith('#')).ToArray());

        string savePath = Path.Combine(scratch.Root, "replayed.json");
        using StringWriter playOut = new();
        int code = TalesCli.Run(["play", "--campaign", packs[2], "--modules", packsDir, "--seed", "42", "--script", scriptPath, "--save", savePath, "--fail-on-refusal"], playOut, scratch.Root);
        Assert.True(code == TalesCli.Ok, playOut.ToString());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(gameSave), JsonNode.Parse(File.ReadAllText(savePath))), $"game:\n{gameSave}\nreplayed:\n{File.ReadAllText(savePath)}");
    }

    /// <summary>Feeds the session <paramref name="frames"/> Engine updates of one 60 Hz step each.</summary>
    private static bool Frames(GameSession session, IEngineContext engine, int frames)
    {
        bool ran = false;
        for (int i = 0; i < frames; i++)
        {
            ran |= session.AdvanceClock(engine, 1, 1.0 / 60.0);
        }

        return ran;
    }

    private static void Input(GameSession session, IEngineContext engine, string json)
    {
        using JsonDocument input = JsonDocument.Parse(json);
        GameCommands.Run(session, engine, input.RootElement);
    }
}
