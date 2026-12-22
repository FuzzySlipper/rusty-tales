using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using Xunit;

namespace RustyTales.Tests;

public sealed class MinimapMobIconsTests
{

    private static void WriteFixture(string root)
    {
        string rulesDir = Path.Combine(root, "icon-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "icon-rules", "kind": "ruleset", "version": "1.0.0", "title": "Icon Rules", "requires": [], "provenance": "Original test fixture." }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 30, "default": 14 },
              { "type": "slot_layout", "id": "slots2", "name": "2 to a cell", "slots": [ { "id": "s1", "x": 0, "y": 0 }, { "id": "s2", "x": 0, "y": 0 } ] },
              { "type": "slot_layout", "id": "slots3", "name": "3 to a cell", "slots": [ { "id": "s1", "x": 0, "y": 0 }, { "id": "s2", "x": 0, "y": 0 }, { "id": "s3", "x": 0, "y": 0 } ] },
              { "type": "slot_layout", "id": "slots4", "name": "4 to a cell", "slots": [ { "id": "s1", "x": 0, "y": 0 }, { "id": "s2", "x": 0, "y": 0 }, { "id": "s3", "x": 0, "y": 0 }, { "id": "s4", "x": 0, "y": 0 } ] },
              { "type": "slot_layout", "id": "slots6", "name": "6 to a cell", "slots": [ { "id": "s1", "x": 0, "y": 0 }, { "id": "s2", "x": 0, "y": 0 }, { "id": "s3", "x": 0, "y": 0 }, { "id": "s4", "x": 0, "y": 0 }, { "id": "s5", "x": 0, "y": 0 }, { "id": "s6", "x": 0, "y": 0 } ] },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "derived", "id": "defense", "name": "Defense", "value": "10" },
              { "type": "derived", "id": "move_speed", "name": "Speed", "value": "3" },
              { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true },
              { "type": "track", "id": "mp", "name": "Mana", "max": "10" },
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
                "id": "slash",
                "name": "Slash",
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
                "id": "bite",
                "name": "Bite",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "use.range",
                "parameters": ["damage", "range"],
                "always": [{ "op": "damage", "track": "hp", "amount": "use.damage", "damage_type": "physical" }]
              },
              {
                "type": "item",
                "id": "blade",
                "name": "Iron Blade",
                "kind": "weapon",
                "cost": 10,
                "currency": "gold",
                "weight": 2,
                "parameters": { "damage": "5", "range": "1" }
              },
              {
                "type": "class",
                "id": "warrior",
                "name": "Warrior",
                "levels": [
                  { "xp": 0, "hp": "40" },
                  { "xp": 500, "hp": "1d10" }
                ],
                "actions": [{ "action": "slash", "from_item": "weapon" }]
              },
              {
                "type": "character",
                "id": "goblin",
                "name": "Goblin",
                "vitals": { "tracks": { "hp": "8", "mp": "0" } },
                "stats": { "might": 10, "defense": 10, "move_speed": 3 },
                "combat": { "xp": 10, "actions": [{ "action": "bite", "name": "Dirk", "damage": "1", "range": "1" }] }
              },
              {
                "type": "character",
                "id": "orc",
                "name": "Orc",
                "vitals": { "tracks": { "hp": "15", "mp": "0" } },
                "stats": { "might": 14, "defense": 10, "move_speed": 3 },
                "combat": { "xp": 20, "actions": [{ "action": "bite", "name": "Cleaver", "damage": "1", "range": "1" }] }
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
                "dead": "never",
                "presentation": "first_person"
              }
            ]
            """);

        string artDir = Path.Combine(root, "icon-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllBytes(Path.Combine(artDir, "walls.png"), SolidPng(512, 128, 110, 110, 120));
        File.WriteAllBytes(Path.Combine(artDir, "mob.png"), SolidPng(64, 32, 190, 60, 60));
        File.WriteAllBytes(Path.Combine(artDir, "npc.png"), SolidPng(32, 32, 60, 180, 140));
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            { "format": 1, "id": "icon-art", "kind": "assets", "version": "1.0.0", "title": "Icon Art", "requires": [], "provenance": "Original test fixture." }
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
              { "type": "asset", "id": "mob_sprite", "media": "sheet", "file": "mob.png", "frame_size": [32, 32], "faces": "right", "height": 1 },
              { "type": "asset", "id": "npc_sprite", "media": "sheet", "file": "npc.png", "frame_size": [32, 32], "faces": "right", "height": 1 }
            ]
            """);

        string campDir = Path.Combine(root, "icon-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "icon-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Minimap Icons Probe",
              "requires": [
                { "id": "icon-rules", "version": "^1.0.0" },
                { "id": "icon-art", "version": "^1.0.0" }
              ],
              "provenance": "Original test fixture."
            }
            """);

        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              {
                "type": "character",
                "id": "hero",
                "name": "Aric",
                "vitals": { "tracks": { "hp": { "current": 40, "max": 40 }, "mp": { "current": 10, "max": 10 } } },
                "stats": { "might": 16 },
                "progression": {
                  "creation": "icon-rules:standard",
                  "levels": [{ "class": "icon-rules:warrior", "gain": 40 }],
                  "experience": 0
                },
                "belongings": { "balances": { "gold": 50 }, "equipment": ["icon-rules:blade"] }
              },
              {
                "type": "event",
                "id": "guide_talk",
                "kind": "text",
                "text": "Watch the far corridor."
              },
              {
                "type": "campaign",
                "id": "probe",
                "name": "Probe",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Watch Hall",
                "wall_set": "icon-art:walls",
                "fog_of_war": "explored",
                "sight_radius": 2,
                "cell_slots": "icon-rules:slots6",
                "map": [
                  "+--+--+--+--+",
                  "|           |",
                  "+  +  +  +  +",
                  "|           |",
                  "+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "characters": [
                  {
                    "id": "goblin_pack",
                    "name": "Goblin Raiders",
                    "position": { "at": [1, 0] },
                    "look": { "sprite": "icon-art:mob_sprite" },
                    "behavior": { "movement": "still" },
                    "services": { "talk": "guide_talk" }
                  },
                  {
                    "id": "orc_guard",
                    "name": "Orc Guard",
                    "position": { "at": [1, 0] },
                    "look": { "sprite": "icon-art:mob_sprite" },
                    "behavior": { "movement": "still" },
                    "services": { "talk": "guide_talk" }
                  },
                  {
                    "id": "guide",
                    "name": "Scout Mira",
                    "position": { "at": [1, 0] },
                    "look": { "sprite": "icon-art:npc_sprite" },
                    "behavior": { "movement": "still" },
                    "services": { "talk": "guide_talk" }
                  },
                  {
                    "id": "far_lurker",
                    "name": "Shadow Lurker",
                    "position": { "at": [3, 0] },
                    "look": { "sprite": "icon-art:mob_sprite" },
                    "behavior": { "movement": "still" },
                    "services": { "talk": "guide_talk" }
                  }
                ]
              }
            ]
            """);
    }

    [Fact]
    public void InspectCommandHonorsFogVisibilityAndListsAllCoLocatedOccupants()
    {
        using TempModules scratch = new();
        WriteFixture(scratch.Root);
        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "icon-camp"), [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 42UL);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Visible mixed square [1, 0] via coordinates, direction, and bare `inspect` (facing east).
        foreach (string cmd in (string[])["inspect 1 0", "inspect east", "inspect"])
        {
            TextFact fact = Assert.Single(runner.Execute(cmd, DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("[1, 0]", fact.Text, StringComparison.Ordinal);
            Assert.Contains("3 occupants", fact.Text, StringComparison.Ordinal);
            Assert.Contains("Goblin Raiders [icon-camp.hall.goblin_pack] (character)", fact.Text, StringComparison.Ordinal);
            Assert.Contains("Orc Guard [icon-camp.hall.orc_guard] (character)", fact.Text, StringComparison.Ordinal);
            Assert.Contains("Scout Mira [icon-camp.hall.guide] (character)", fact.Text, StringComparison.Ordinal);
        }

        // Own cell, clear visible cell, and out-of-bounds cell.
        TextFact selfCell = Assert.Single(runner.Execute("inspect 0 0", DeterministicRandom.Shared).OfType<TextFact>());
        Assert.Contains("party, facing east", selfCell.Text, StringComparison.Ordinal);
        TextFact clearCell = Assert.Single(runner.Execute("inspect 2 0", DeterministicRandom.Shared).OfType<TextFact>());
        Assert.Contains("visible and clear", clearCell.Text, StringComparison.Ordinal);
        Assert.Single(runner.Execute("inspect 9 9", DeterministicRandom.Shared).OfType<RefusedFact>());

        // Unseen cell [3, 0] (beyond sight_radius 2) must NOT disclose Shadow Lurker.
        TextFact unseen = Assert.Single(runner.Execute("inspect 3 0", DeterministicRandom.Shared).OfType<TextFact>());
        Assert.Contains("shrouded in fog of war", unseen.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Shadow Lurker", unseen.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("far_lurker", unseen.Text, StringComparison.Ordinal);

        // Move south-east-east to [2, 1] so [3, 0] enters sight_radius 2 -> now visible!
        runner.Execute("south", DeterministicRandom.Shared);
        runner.Execute("east", DeterministicRandom.Shared);
        runner.Execute("east", DeterministicRandom.Shared);
        TextFact revealed = Assert.Single(runner.Execute("inspect 3 0", DeterministicRandom.Shared).OfType<TextFact>());
        Assert.Contains("Shadow Lurker [icon-camp.hall.far_lurker]", revealed.Text, StringComparison.Ordinal);

        // Retreat back to [0, 0]: [3, 0] is now explored ('e') but NOT visible ('v') -> must not disclose mob!
        runner.Execute("west", DeterministicRandom.Shared);
        runner.Execute("west", DeterministicRandom.Shared);
        runner.Execute("north", DeterministicRandom.Shared);
        TextFact exploredOnly = Assert.Single(runner.Execute("inspect 3 0", DeterministicRandom.Shared).OfType<TextFact>());
        Assert.Contains("explored, but not currently in sight", exploredOnly.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Shadow Lurker", exploredOnly.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void SessionProjectionEnrichesVisibleActorsAndExcludesFoggedOnes()
    {
        using TempModules scratch = new();
        WriteFixture(scratch.Root);
        string rulesPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "icon-rules"), scratch);
        string artPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "icon-art"), scratch);
        string campPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "icon-camp"), scratch);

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

            JsonObject projection = SessionProjection.Build(session, (_, asset) => $"/assets/{asset.Id}.png");
            JsonArray actors = Assert.IsType<JsonArray>(projection["actors"]);
            Assert.Equal(3, actors.Count);
            Assert.DoesNotContain(actors, a => a!["id"]!.GetValue<string>().EndsWith(".far_lurker", StringComparison.Ordinal));

            JsonObject pack = Assert.IsType<JsonObject>(actors.Single(a => a!["id"]!.GetValue<string>() == "icon-camp.hall.goblin_pack"));
            Assert.Equal("friendly", pack["disposition"]!.GetValue<string>());
            Assert.Equal(1, pack["distance"]!.GetValue<int>());
            Assert.Equal("east", pack["bearing"]!.GetValue<string>());
            JsonObject packPic = Assert.IsType<JsonObject>(pack["iconPicture"]);
            Assert.Equal("/assets/mob_sprite.png", packPic["url"]!.GetValue<string>());
            Assert.Equal(64, packPic["width"]!.GetValue<int>());
            Assert.Equal(32, packPic["height"]!.GetValue<int>());

            JsonObject guide = Assert.IsType<JsonObject>(actors.Single(a => a!["id"]!.GetValue<string>().EndsWith(".guide", StringComparison.Ordinal)));
            Assert.Equal("friendly", guide["disposition"]!.GetValue<string>());
            Assert.True(guide["talkable"]!.GetValue<bool>());
            JsonObject guidePic = Assert.IsType<JsonObject>(guide["iconPicture"]);
            Assert.Equal("/assets/npc_sprite.png", guidePic["url"]!.GetValue<string>());
        });
    }

    [Fact]
    public void InspectWorksDuringPendingNonCombatInteractionsWithoutAlteringState()
    {
        using TempModules scratch = new();
        WriteFixture(scratch.Root);
        string campPath = Path.Combine(scratch.Root, "icon-camp", "campaign.json");
        File.WriteAllText(campPath, """
            [
              {
                "type": "character",
                "id": "hero",
                "name": "Aric",
                "vitals": { "tracks": { "hp": { "current": 40, "max": 40 }, "mp": { "current": 10, "max": 10 } } },
                "stats": { "might": 16 },
                "progression": {
                  "creation": "icon-rules:standard",
                  "levels": [{ "class": "icon-rules:warrior", "gain": 40 }],
                  "experience": 0
                },
                "belongings": { "balances": { "gold": 50 }, "equipment": ["icon-rules:blade"] }
              },
              {
                "type": "event",
                "id": "clerk_menu",
                "kind": "menu",
                "text": "The quartermaster holds up a ledger.",
                "options": [
                  { "label": "Ask for rumors", "next": "clerk_ask" },
                  { "label": "Step back", "next": "done_note" }
                ]
              },
              {
                "type": "event",
                "id": "clerk_ask",
                "kind": "ask",
                "speaker": "Quartermaster",
                "text": "What do you want to know?",
                "topics": [
                  { "keywords": ["hall"], "text": "The far alcove is dark." }
                ]
              },
              {
                "type": "event",
                "id": "done_note",
                "kind": "text",
                "text": "You step away from the ledger."
              },
              {
                "type": "event",
                "id": "sage_talk",
                "kind": "text",
                "text": "The sage nods from across the hall."
              },
              {
                "type": "campaign",
                "id": "probe",
                "name": "Probe",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Watch Hall",
                "wall_set": "icon-art:walls",
                "fog_of_war": "explored",
                "sight_radius": 2,
                "cell_slots": "icon-rules:slots4",
                "map": [
                  "+--+--+--+--+",
                  "|           |",
                  "+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "characters": [
                  {
                    "id": "clerk",
                    "name": "Quartermaster",
                    "position": { "at": [1, 0] },
                    "look": { "sprite": "icon-art:npc_sprite" },
                    "behavior": { "movement": "still" },
                    "services": { "talk": "clerk_menu" }
                  },
                  {
                    "id": "distant_sage",
                    "name": "Distant Sage",
                    "position": { "at": [2, 0] },
                    "look": { "sprite": "icon-art:npc_sprite" },
                    "behavior": { "movement": "still" },
                    "services": { "talk": "sage_talk" }
                  },
                  {
                    "id": "far_lurker",
                    "name": "Shadow Lurker",
                    "position": { "at": [3, 0] },
                    "look": { "sprite": "icon-art:mob_sprite" },
                    "behavior": { "movement": "still" },
                    "services": { "talk": "sage_talk" }
                  }
                ]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "icon-camp"), [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 42UL);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Open a pending menu interaction with the adjacent Quartermaster.
        runner.Execute("talk east", DeterministicRandom.Shared);
        Assert.Equal(2, runner.Choices.Options().Count);

        // Inspecting the visible non-adjacent NPC [2, 0] works during the pending menu without altering it.
        IReadOnlyList<PlayFact> duringMenu = runner.Execute("inspect 2 0", DeterministicRandom.Shared);
        Assert.DoesNotContain(duringMenu, f => f is RefusedFact);
        TextFact sageFact = Assert.Single(duringMenu.OfType<TextFact>());
        Assert.Contains("Distant Sage [icon-camp.hall.distant_sage] (character)", sageFact.Text, StringComparison.Ordinal);
        Assert.Equal(2, runner.Choices.Options().Count);

        // Inspecting unseen [3, 0] during the pending menu still obeys FoW.
        TextFact shroudedDuringMenu = Assert.Single(runner.Execute("inspect 3 0", DeterministicRandom.Shared).OfType<TextFact>());
        Assert.Contains("shrouded in fog of war", shroudedDuringMenu.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Shadow Lurker", shroudedDuringMenu.Text, StringComparison.Ordinal);

        // Transition into a pending `ask` conversation and confirm `inspect` still works without ending it.
        runner.Execute("choose 1", DeterministicRandom.Shared);
        Assert.NotNull(runner.Asking.AskPrompt());
        TextFact duringAsk = Assert.Single(runner.Execute("inspect 2 0", DeterministicRandom.Shared).OfType<TextFact>());
        Assert.Contains("Distant Sage [icon-camp.hall.distant_sage] (character)", duringAsk.Text, StringComparison.Ordinal);
        Assert.NotNull(runner.Asking.AskPrompt());

        // Pending conversation still resolves normally afterwards.
        runner.Execute("bye", DeterministicRandom.Shared);
        Assert.Null(runner.Asking.AskPrompt());
    }
}
