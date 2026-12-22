using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// Coverage for:
/// - #11717: <see cref="AutomapDomain"/> evaluates <c>interactables[].when</c> with the active party leader as
///   <c>self</c> (both landmark and detect passes), checks <c>automap_landmark: false</c> first, and returns
///   cleanly when no party leader exists.
/// - #11718: Art-free rulesets via <c>figure.item</c> <c>viewmodel</c> binding, dynamic equipped-weapon
///   <c>primaryAction</c> resolution across hotbar swaps, and <c>superhot</c> in static <c>panel.command</c> verbs.
/// </summary>
public sealed class FpsErgonomicsAndAutomapSelfTests
{
    [Fact]
    public void AutomapDomain_EvaluatesInteractableWhenWithSelf_AndHandlesEmptyParty()
    {
        using TempModules scratch = new();
        string artDir = scratch.Module("auto-art", "assets");
        string rulesDir = scratch.Module("auto-rules", "ruleset");
        string campDir = scratch.Module("auto-camp", "campaign", requires: """{ "id": "auto-rules", "version": "^0.1.0" }, { "id": "auto-art", "version": "^0.1.0" }""");

        scratch.Write("auto-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "aim", "name": "Aim", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "track", "id": "armor", "name": "Armor", "max": "100" },
              { "type": "currency", "id": "credits", "name": "Credits" },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["aim"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "marine", "name": "Marine", "levels": [{ "xp": 0, "hp": "100" }] },
              {
                "type": "action",
                "id": "bash",
                "name": "Bash",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [{ "op": "damage", "track": "hp", "amount": "5" }]
              },
              {
                "type": "combat",
                "id": "fps_combat",
                "name": "Combat",
                "track": "hp",
                "round_seconds": 6,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "initiative": "self.aim",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "defeated": "self.hp <= 0",
                "dead": "never"
              }
            ]
            """);

        scratch.Write("auto-camp/campaign.json", """
            [
              {
                "type": "character",
                "id": "marine1",
                "name": "Doomguy",
                "vitals": {
                  "tracks": {
                    "hp": { "current": 100, "max": 100 },
                    "armor": { "current": 50, "max": 100 }
                  }
                },
                "stats": { "aim": 10 },
                "progression": {
                  "creation": "auto-rules:standard",
                  "levels": [{ "class": "auto-rules:marine", "gain": 100 }],
                  "experience": 0
                },
                "belongings": { "balances": { "credits": 0 } }
              },
              {
                "type": "area",
                "id": "hangar",
                "name": "Hangar",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+--+",
                  "|           |",
                  "+  +  +  +  +",
                  "|           |",
                  "+--+--+--+--+"
                ],
                "continuous": {
                  "controls": "fps",
                  "geometry": { "floor_z": 0.0 }
                },
                "automap": {
                  "cell_size": 1.0,
                  "sight_radius": 6.0,
                  "detect": [
                    { "when": "true", "scope": "landmarks", "radius": 10.0 }
                  ]
                },
                "interactables": [
                  {
                    "id": "armor_pickup",
                    "name": "Green Armor",
                    "kind": "pickup",
                    "pos": [2.0, 1.5, 0.0],
                    "when": "self.armor < 100",
                    "automap_landmark": true,
                    "text": "Picked up armor."
                  },
                  {
                    "id": "medikit_hidden",
                    "name": "Medikit",
                    "kind": "pickup",
                    "pos": [2.5, 1.5, 0.0],
                    "when": "self.hp < 100",
                    "automap_landmark": false,
                    "text": "Healed."
                  }
                ],
                "entries": {
                  "start": { "at": [1, 1], "facing": "east", "pos": [1.5, 1.5, 0.0], "yaw": 90, "pitch": 0 }
                }
              },
              {
                "type": "campaign",
                "id": "hangar_camp",
                "name": "Hangar Camp",
                "start": { "area": "hangar", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["marine1"]
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.Empty(loaded.Diagnostics);

        // 1. Direct AutomapDomain projection evaluates self.armor < 100 without throwing.
        RuleSet rules = loaded.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 7);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        ProjectionSlice automapSlice = rules.Domains.Slices.Single(s => s.Key == "automap");

        JsonObject map1 = automapSlice.Project(new CampaignContext(runner, null, []))!.AsObject();
        List<string> landmarks1 = map1["landmarks"]!.AsArray().Select(n => n!["id"]!.GetValue<string>()).ToList();
        List<string> detected1 = map1["detected"]!.AsArray().Select(n => n!["id"]!.GetValue<string>()).ToList();
        Assert.Contains("armor_pickup", landmarks1);
        Assert.DoesNotContain("medikit_hidden", landmarks1);
        Assert.Contains("armor_pickup", detected1);
        Assert.DoesNotContain("medikit_hidden", detected1);

        // 2. Raising leader armor to 100 hides armor_pickup from both explored landmarks and detected markers.
        runner.State.Party[0].Tracks["armor"] = new TrackValue { Current = 100, Max = 100 };
        JsonObject map2 = automapSlice.Project(new CampaignContext(runner, null, []))!.AsObject();
        Assert.DoesNotContain("armor_pickup", map2["landmarks"]!.AsArray().Select(n => n!["id"]!.GetValue<string>()));
        Assert.DoesNotContain("armor_pickup", map2["detected"]!.AsArray().Select(n => n!["id"]!.GetValue<string>()));

        // 3. Clearing the party does not throw when evaluating self.* interactable guards.
        runner.State.Party.Clear();
        JsonObject map3 = automapSlice.Project(new CampaignContext(runner, null, []))!.AsObject();
        Assert.Empty(map3["landmarks"]!.AsArray());
        Assert.Empty(map3["detected"]!.AsArray());

        // 4. Opening the campaign live in GameSession + SessionProjection succeeds cleanly.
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
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "7" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            Assert.Equal(Screen.Play, session.Screen);
            JsonObject proj = SessionProjection.Build(session);
            JsonArray landmarks = proj["slices"]!["automap"]!["landmarks"]!.AsArray();
            Assert.Contains("armor_pickup", landmarks.Select(n => n!["id"]!.GetValue<string>()));
        });
    }

    [Fact]
    public void FigureItemViewmodel_DynamicPrimaryAction_AndSuperhotPanelVerb()
    {
        using TempModules scratch = new();
        // Art-free ruleset: requires NOTHING from art!
        string rulesDir = scratch.Module("fps-rules", "ruleset");
        string artDir = scratch.Module("fps-art", "assets");
        string campDir = scratch.Module("fps-camp", "campaign", requires: """{ "id": "fps-rules", "version": "^0.1.0" }, { "id": "fps-art", "version": "^0.1.0" }""");

        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(artDir, "pistol.png"), overwrite: true);
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(artDir, "shotgun.png"), overwrite: true);
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(artDir, "flash.png"), overwrite: true);

        scratch.Write("fps-art/assets.json", """
            [
              {
                "type": "asset",
                "id": "pistol_vm",
                "media": "sheet",
                "file": "pistol.png",
                "frame_size": [8, 12],
                "frame_count": 4,
                "faces": "right",
                "height": 1.0,
                "animations": {
                  "idle": { "frames": [0], "fps": 2, "loop": true },
                  "fire": { "frames": [1, 2], "fps": 12, "loop": false }
                }
              },
              {
                "type": "asset",
                "id": "shotgun_vm",
                "media": "sheet",
                "file": "shotgun.png",
                "frame_size": [8, 12],
                "frame_count": 4,
                "faces": "right",
                "height": 1.0,
                "animations": {
                  "idle": { "frames": [0], "fps": 2, "loop": true },
                  "fire": { "frames": [1, 2], "fps": 10, "loop": false }
                }
              },
              {
                "type": "asset",
                "id": "muzzle_flash",
                "media": "image",
                "file": "flash.png"
              }
            ]
            """);

        scratch.Write("fps-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "aim", "name": "Aim", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "currency", "id": "credits", "name": "Credits" },
              { "type": "slot", "id": "weapon", "name": "Weapon", "kinds": ["weapon"], "count": 1 },
              { "type": "item", "id": "fist", "name": "Fist", "kind": "weapon", "tags": ["fist"], "cost": 0, "currency": "credits", "weight": 0 },
              { "type": "item", "id": "pistol", "name": "Pistol", "kind": "weapon", "tags": ["pistol"], "cost": 5, "currency": "credits", "weight": 2 },
              { "type": "item", "id": "shotgun", "name": "Shotgun", "kind": "weapon", "tags": ["shotgun"], "cost": 10, "currency": "credits", "weight": 4 },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["aim"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "marine", "name": "Marine", "levels": [{ "xp": 0, "hp": "100" }] },
              {
                "type": "action",
                "id": "bash",
                "name": "Bash",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [{ "op": "damage", "track": "hp", "amount": "5" }]
              },
              {
                "type": "combat",
                "id": "fps_combat",
                "name": "Combat",
                "track": "hp",
                "round_seconds": 6,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "initiative": "self.aim",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "defeated": "self.hp <= 0",
                "dead": "never"
              }
            ]
            """);

        scratch.Write("fps-camp/campaign.json", """
            [
              {
                "type": "figure",
                "id": "pistol_vm_fig",
                "item": "fps-rules:pistol",
                "viewmodel": {
                  "sheet": "fps-art:pistol_vm",
                  "muzzle_flash": "fps-art:muzzle_flash",
                  "clips": { "effect": "fire" },
                  "scale": 1.1
                }
              },
              {
                "type": "figure",
                "id": "shotgun_vm_fig",
                "item": "fps-rules:shotgun",
                "viewmodel": {
                  "sheet": "fps-art:shotgun_vm",
                  "clips": { "effect": "fire" }
                }
              },
              {
                "type": "panel",
                "id": "fps_controls",
                "title": "FPS Controls",
                "source": "balances",
                "body": [
                  { "kind": "actions", "actions": [{ "label": "Toggle Superhot", "command": "superhot toggle" }] }
                ]
              },
              {
                "type": "character",
                "id": "marine1",
                "name": "Doomguy",
                "vitals": { "tracks": { "hp": { "current": 100, "max": 100 } } },
                "stats": { "aim": 10 },
                "progression": {
                  "creation": "fps-rules:standard",
                  "levels": [{ "class": "fps-rules:marine", "gain": 100 }],
                  "experience": 0
                },
                "belongings": {
                  "balances": { "credits": 0 },
                  "equipment": ["fps-rules:pistol"],
                  "pack": ["fps-rules:fist", "fps-rules:shotgun"]
                }
              },
              {
                "type": "timed_action",
                "id": "punch",
                "name": "Punch",
                "uses": "fist",
                "windup_ms": "50",
                "effect_ms": "80",
                "recovery_ms": "120",
                "target": { "shape": "line", "aim": "crosshair", "require_target": false, "range": 2, "hits": "any" },
                "hit": [{ "op": "damage", "track": "fps-rules:hp", "amount": "5" }]
              },
              {
                "type": "timed_action",
                "id": "fire_pistol",
                "name": "Fire Pistol",
                "uses": "pistol",
                "windup_ms": "50",
                "effect_ms": "80",
                "recovery_ms": "150",
                "target": { "shape": "line", "aim": "crosshair", "require_target": false, "range": 12, "hits": "any" },
                "hit": [{ "op": "damage", "track": "fps-rules:hp", "amount": "10" }]
              },
              {
                "type": "timed_action",
                "id": "fire_shotgun",
                "name": "Fire Shotgun",
                "uses": "shotgun",
                "windup_ms": "60",
                "effect_ms": "100",
                "recovery_ms": "250",
                "target": { "shape": "line", "aim": "crosshair", "require_target": false, "range": 10, "hits": "any" },
                "hit": [{ "op": "damage", "track": "fps-rules:hp", "amount": "25" }]
              },
              {
                "type": "timed_action",
                "id": "reload_shotgun",
                "name": "Reload Shotgun",
                "uses": "shotgun",
                "windup_ms": "100",
                "effect_ms": "100",
                "recovery_ms": "100"
              },
              {
                "type": "body",
                "id": "player_body",
                "name": "Marine",
                "faction": "party",
                "step_ms": 200,
                "radius": 0.4,
                "height": 1.8,
                "actions": ["punch", "fire_pistol", "fire_shotgun", "reload_shotgun"]
              },
              {
                "type": "area",
                "id": "arena",
                "name": "Arena",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+--+",
                  "|           |",
                  "+  +  +  +  +",
                  "|           |",
                  "+--+--+--+--+"
                ],
                "continuous": {
                  "controls": "fps",
                  "fov": 90,
                  "primary_action": "fire_pistol",
                  "hotbar_items": ["fist", "pistol", "shotgun"],
                  "geometry": { "floor_z": 0.0 }
                },
                "entries": {
                  "start": { "at": [1, 1], "facing": "east", "pos": [1.5, 1.5, 0.0], "yaw": 90, "pitch": 0 }
                }
              },
              {
                "type": "tactics",
                "id": "arena_tactics",
                "area": "arena",
                "bodies": [
                  { "id": "party", "body": "player_body", "party": true }
                ]
              },
              {
                "type": "campaign",
                "id": "fps_camp",
                "name": "FPS Camp",
                "start": { "area": "arena", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["marine1"]
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.Empty(loaded.Diagnostics);
        Assert.Contains("superhot", CampaignRunner.HostVerbsFor(loaded.Rules!.Domains));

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
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "7" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            Assert.Equal(Screen.Play, session.Screen);
            string ImageUrl(ModuleSet _, Definition asset) => $"/assets/{asset.Id}.png";

            // Starts with Pistol equipped -> figure.viewmodel binds art, primaryAction resolves to fire_pistol.
            JsonObject pistolProj = SessionProjection.Build(session, ImageUrl, null);
            Assert.Equal("fire_pistol", pistolProj["camera"]!["primaryAction"]!.GetValue<string>());
            JsonObject pistolVm = pistolProj["viewmodel"]!.AsObject();
            Assert.Equal("fps-rules:pistol", pistolVm["itemId"]!.GetValue<string>());
            Assert.NotNull(pistolVm["muzzleFlash"]);
            Assert.Equal(1.1, pistolVm["scale"]!.GetValue<double>(), 3);

            // Hotbar 3 equips Shotgun -> figure.viewmodel swaps to shotgun_vm and primaryAction dynamically switches to fire_shotgun (not static fire_pistol, not reload_shotgun).
            session.Execute(engine, "hotbar 3");
            JsonObject shotgunProj = SessionProjection.Build(session, ImageUrl, null);
            Assert.Equal("fire_shotgun", shotgunProj["camera"]!["primaryAction"]!.GetValue<string>());
            JsonObject shotgunVm = shotgunProj["viewmodel"]!.AsObject();
            Assert.Equal("fps-rules:shotgun", shotgunVm["itemId"]!.GetValue<string>());
            Assert.Null(shotgunVm["muzzleFlash"]);

            // Hotbar 1 equips Fist -> primaryAction dynamically switches to punch, viewmodel is null (no figure bound for fist).
            session.Execute(engine, "hotbar 1");
            JsonObject fistProj = SessionProjection.Build(session, ImageUrl, null);
            Assert.Equal("punch", fistProj["camera"]!["primaryAction"]!.GetValue<string>());
            Assert.Null(fistProj["viewmodel"]);

            // Unequipping weapon falls back to area.continuous.primary_action ("fire_pistol").
            session.Execute(engine, "unequip 1 fist");
            JsonObject bareProj = SessionProjection.Build(session, ImageUrl, null);
            Assert.Equal("fire_pistol", bareProj["camera"]!["primaryAction"]!.GetValue<string>());
        });
    }

    [Fact]
    public void NonItemFigure_RejectsViewmodelField()
    {
        using TempModules scratch = new();
        string artDir = scratch.Module("bad-art", "assets");
        string rulesDir = scratch.Module("bad-rules", "ruleset");
        string campDir = scratch.Module("bad-camp", "campaign", requires: """{ "id": "bad-rules", "version": "^0.1.0" }, { "id": "bad-art", "version": "^0.1.0" }""");

        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(artDir, "pic.png"), overwrite: true);
        scratch.Write("bad-art/assets.json", """
            [
              { "type": "asset", "id": "pic", "media": "image", "file": "pic.png" }
            ]
            """);
        scratch.Write("bad-rules/ruleset.json", """
            [
              { "type": "track", "id": "hp", "name": "HP" }
            ]
            """);
        scratch.Write("bad-camp/campaign.json", """
            [
              {
                "type": "figure",
                "id": "bad_track_vm",
                "track": "bad-rules:hp",
                "icon": "bad-art:pic",
                "viewmodel": { "sheet": "bad-art:pic" }
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "figure.icon-only" && (d.JsonPath?.EndsWith(".viewmodel", StringComparison.Ordinal) ?? false));
    }
}
