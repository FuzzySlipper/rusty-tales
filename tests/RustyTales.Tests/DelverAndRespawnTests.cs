using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Generation;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Kernel.Scripts;
using RustyTales.Presentation;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>
/// Focused regressions for Den #11808, #11814, #11815, #11816, #11817, and #11818:
/// - #11808: Party defeat respawn during each_step/each_turn upkeep is not overwritten by stale trailing Sync.
/// - #11817: Per-copy item.state in modifiers, parameters, display_name, give_item.state, and targeted set_item_state/enchant_item.
/// - #11816: FPS hold-and-release windup projection (primaryActionHoldWindup, holdingWindup, actionCharge), hold_move_speed_scale, and release preserving held movement.
/// - #11818: Ballistic projectile gravity, charge-scaled units_per_sec expression, drop_item, and on_world_hit callback.
/// - #11815: Runtime spawn_body op (and save round-trip) + enriched TacticsScriptQueries (pos, yaw, light_level, tracks, conditions, light_at).
/// - #11814: Continuous 3D collision over voxels/edge_walls (with dynamic area.doors) + GenEmitter voxels/interactables/lights/continuous-tactics.
/// </summary>
public sealed class DelverAndRespawnTests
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

    private static void WriteMinimalRuleset(TempModules scratch, string id, string extraDefs = "")
    {
        scratch.Write("empty-art/module.json", """
            { "format": 1, "id": "empty-art", "kind": "assets", "version": "1.0.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        scratch.Write($"{id}/module.json", $$"""
            { "format": 1, "id": "{{id}}", "kind": "ruleset", "version": "1.0.0", "title": "{{id}}", "requires": [], "provenance": "Test" }
            """);
        string suffix = string.IsNullOrWhiteSpace(extraDefs) ? "" : ",\n" + extraDefs;
        scratch.Write($"{id}/ruleset.json", $$"""
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 30, "default": 12 },
              { "type": "derived", "id": "ac", "name": "AC", "value": "10" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "slot", "id": "weapon", "name": "Weapon", "kinds": ["weapon"], "count": 1 },
              { "type": "slot", "id": "ring", "name": "Ring", "kinds": ["ring"], "count": 1 },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              { "type": "class", "id": "delver", "name": "Delver", "actions": [{ "action": "strike" }], "levels": [{ "xp": 0, "hp": "10" }] },
              {
                "type": "action",
                "id": "strike",
                "name": "Strike",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [{ "op": "damage", "track": "hp", "amount": "5" }]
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
              },
              { "type": "monster", "id": "goblin", "name": "Goblin", "xp": 10, "stats": { "str": 10 }, "tracks": { "hp": 12 }, "actions": [{ "action": "strike" }] }{{suffix}}
            ]
            """);
    }

    private static (ModuleSet Set, RuleSet Rules, CampaignRunner Runner) StartCampaign(
        TempModules scratch,
        string campaignModuleId,
        string rulesId,
        string heroName,
        ulong seed = 1,
        Action<RuleSet, Character>? configureHero = null,
        ISpatialBackend? spatialBackend = null)
    {
        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, campaignModuleId), [scratch.Root]);
        Assert.True(set.Diagnostics.Count == 0, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));
        RuleSet rules = set.Rules!;
        List<ModuleDiagnostic> problems = [];
        Character hero = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest(heroName, $"{rulesId}:delver", null, Attributes: new Dictionary<string, decimal> { ["str"] = 12 }),
            new DiceRoller(DeterministicRandom.Shared, seed, "test.hero"),
            problems)!;
        Assert.Empty(problems);
        configureHero?.Invoke(rules, hero);
        Definition campaign = rules.Find(DefinitionTypes.Campaign, $"{campaignModuleId}:main", out _)!;
        CampaignState state = CampaignRunner.NewState(rules, campaign, [hero], seed);
        CampaignRunner runner = new(rules, state) { SpatialBackend = spatialBackend };
        runner.Begin(DeterministicRandom.Shared);
        return (set, rules, runner);
    }

    [Fact]
    public void UpkeepDefeatRespawn_DoesNotOverwriteRestoredTrack()
    {
        using TempModules scratch = new();
        WriteMinimalRuleset(scratch, "resp-rules", """
              {
                "type": "condition",
                "id": "rot",
                "name": "Rot",
                "each_step": [{ "op": "damage", "track": "hp", "amount": "5" }]
              },
              {
                "type": "item",
                "id": "cursed_ring",
                "name": "Cursed Ring",
                "kind": "ring",
                "cost": 10,
                "currency": "gold",
                "weight": 0.1,
                "each_step": [{ "op": "damage", "track": "hp", "amount": "5" }]
              }
            """);

        scratch.Write("resp-camp/module.json", """
            {
              "format": 1,
              "id": "resp-camp",
              "title": "Respawn Upkeep Fixture",
              "version": "1.0.0",
              "kind": "campaign",
              "provenance": "Test",
              "requires": [{ "id": "resp-rules", "version": "^1.0.0" }, { "id": "empty-art", "version": "^1.0.0" }],
              "scripts": {
                "files": ["scripts/respawn.ts"],
                "state": { "respawns": 0 }
              }
            }
            """);
        scratch.Write("resp-camp/scripts/respawn.ts", "export {};\n");
        scratch.Write("resp-camp/scripts/out/respawn.js", """
            hook("party.defeat", function (q, state) {
              set("respawns", state.respawns + 1);
              return "resp-camp:sanctuary/start";
            });
            """);
        scratch.Write("resp-camp/campaign.json", """
            [
              {
                "type": "campaign",
                "id": "main",
                "name": "Respawn Test",
                "start": { "area": "crypt", "entry": "start" },
                "party": { "min": 1, "max": 1 }
              },
              {
                "type": "area",
                "id": "crypt",
                "name": "Crypt",
                "view": "first_person",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "area",
                "id": "sanctuary",
                "name": "Sanctuary",
                "view": "first_person",
                "map": [
                  "+--+",
                  "|  |",
                  "+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              }
            ]
            """);

        (_, RuleSet rules, CampaignRunner runner) = StartCampaign(scratch, "resp-camp", "resp-rules", "Alden", 1, (r, hero) =>
        {
            Definition ring = r.Find(DefinitionTypes.Item, "resp-rules:cursed_ring", out _)!;
            hero.Equipment.Add(ItemCopy.Default(ring));
        });

        // Apply durable condition "rot" and drop HP to 5/10 so the very first step's condition each_step triggers defeat.
        Character alden = runner.State.Party[0];
        Definition rot = rules.Find(DefinitionTypes.Condition, "resp-rules:rot", out _)!;
        alden.ActiveConditions.Apply(rot);
        alden.Tracks["hp"].Current = 5;

        // Take one step east: rot's each_step deals 5 -> party.defeat hook respawns at sanctuary with restored max HP (10/10),
        // clears rot, and MUST NOT run cursed_ring's each_step nor overwrite HP back to 0!
        runner.Execute("forward", DeterministicRandom.Shared);

        Assert.False(runner.State.Ended);
        Assert.Equal("resp-camp:sanctuary", runner.State.Area.QualifiedId);
        Assert.Equal(10m, alden.Tracks["hp"].Current);
        Assert.DoesNotContain(rot, alden.Conditions);
    }

    [Fact]
    public void PerCopyItemState_DrivesModifiersParametersDisplayNameGiveItemAndTargetedMutations()
    {
        using TempModules scratch = new();
        WriteMinimalRuleset(scratch, "item-rules", """
              { "type": "item_state", "id": "prefix", "value_type": "text", "initial": "'Plain'" },
              { "type": "item_state", "id": "bonus_dmg", "value_type": "number", "initial": "0" },
              { "type": "item_state", "id": "bonus_ac", "value_type": "number", "initial": "0" },
              { "type": "item_state", "id": "wear", "value_type": "number", "initial": "0" },
              {
                "type": "item",
                "id": "blade",
                "name": "Sword",
                "unknown_name": "Unidentified Sword",
                "kind": "weapon",
                "cost": 25,
                "currency": "gold",
                "weight": 3,
                "state": {
                  "prefix": "'Plain'",
                  "bonus_dmg": "0",
                  "bonus_ac": "0",
                  "wear": "0"
                },
                "display_name": "item.state.prefix + ' ' + item.name",
                "modifiers": [
                  { "stat": "ac", "value": "if item.state.identified then item.state.bonus_ac else 0" }
                ],
                "parameters": {
                  "damage": "4 + item.state.bonus_dmg"
                }
              }
            """);

        scratch.Write("item-camp/module.json", """
            {
              "format": 1,
              "id": "item-camp",
              "title": "Per-Copy Item State Fixture",
              "version": "1.0.0",
              "kind": "campaign",
              "provenance": "Test",
              "requires": [{ "id": "item-rules", "version": "^1.0.0" }, { "id": "empty-art", "version": "^1.0.0" }],
              "scripts": {
                "files": ["scripts/forge.ts"],
                "state": {}
              }
            }
            """);
        scratch.Write("item-camp/scripts/forge.ts", "export {};\n");
        scratch.Write("item-camp/scripts/out/forge.js", """
            command("forge", function () {
              op({
                op: "apply",
                do: {
                  op: "give_item",
                  item: "item-rules:blade",
                  state: { identified: "false", prefix: "'Keen'", bonus_dmg: "3", bonus_ac: "2", wear: "1" }
                }
              });
            });
            command("wear-weapon", function () {
              op({
                op: "apply",
                do: {
                  op: "set_item_state",
                  slot: "weapon",
                  state: "wear",
                  value: "item.state.wear + 1"
                }
              });
            });
            """);
        scratch.Write("item-camp/campaign.json", """
            [
              {
                "type": "campaign",
                "id": "main",
                "name": "Forge Test",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 1 }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "view": "first_person",
                "map": [
                  "+--+",
                  "|  |",
                  "+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              }
            ]
            """);

        (ModuleSet set, RuleSet rules, CampaignRunner runner) = StartCampaign(scratch, "item-camp", "item-rules", "Sera", 2);

        // Forge rolled blade via TS give_item.state (unidentified initially; goes into shared party inventory).
        List<PlayFact> forgeFacts = runner.Execute("forge", DeterministicRandom.Shared);
        Character sera = runner.State.Party[0];
        Assert.True(runner.State.Inventory.Copies.Count() == 1, $"Expected 1 forged item, got {runner.State.Inventory.Copies.Count()}. Facts: {string.Join(" | ", forgeFacts.Select(f => $"{f.Kind}:{f.Describe()}"))}");
        ItemCopy forged = Assert.Single(runner.State.Inventory.Copies);
        Assert.False(forged.Identified);
        Assert.Equal("Unidentified Sword", forged.DisplayName); // unidentified hides custom display_name
        Assert.Equal("Keen", forged.State["prefix"].Text);
        Assert.Equal(3m, forged.State["bonus_dmg"].Number);

        // Equip it from shared pack cell 1: unidentified -> bonus_ac modifier evaluates to 0 (AC stays 10).
        runner.Execute("equip 1 1", DeterministicRandom.Shared);
        ItemCopy equipped = Assert.Single(sera.Equipment.Copies);
        Evaluator evaluator = new(rules, new DiceRoller(DeterministicRandom.Shared, 2, "test.eval"));
        Assert.Equal(10m, evaluator.Stat(sera.ToCreature(), "ac").Number);

        // Identify copy -> DisplayName becomes "Keen Sword" and AC increases by bonus_ac (+2 -> 12)!
        sera.Equipment.SetCopy(0, equipped.With("identified", Value.Of(true)));
        ItemCopy identifiedCopy = sera.Equipment.CopyAt(0);
        Assert.Equal("Keen Sword", identifiedCopy.DisplayName);
        Assert.Equal(12m, evaluator.Stat(sera.ToCreature(), "ac").Number);

        // Verify parameters.damage reads item.state.bonus_dmg (4 + 3 = 7) in combat evaluation.
        Definition bladeDef = rules.Find(DefinitionTypes.Item, "item-rules:blade", out _)!;
        CompiledExpression dmgExpr = rules.Expression(bladeDef, "$.parameters.damage");
        Scope itemScope = new(sera.ToCreature(), null) { Item = identifiedCopy };
        Assert.Equal(7m, evaluator.Evaluate(dmgExpr, itemScope).Number);

        // Mutate equipped weapon wear via TS set_item_state(slot: "weapon")!
        runner.Execute("wear-weapon", DeterministicRandom.Shared);
        Assert.Equal(2m, sera.Equipment.CopyAt(0).State["wear"].Number);

        // Save/load round-trip preserves all per-copy state and display_name!
        string saved = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "forge.save.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        ItemCopy reloadedBlade = Assert.Single(reloaded.Party[0].Equipment.Copies);
        Assert.Equal("Keen Sword", reloadedBlade.DisplayName);
        Assert.Equal(2m, reloadedBlade.State["wear"].Number);
        Assert.Equal(3m, reloadedBlade.State["bonus_dmg"].Number);
    }

    [Fact]
    public void HoldWindup_ProjectsChargeScalesMoveSpeedAndPreservesHeldMovementOnRelease()
    {
        using TempModules scratch = new();
        WriteMinimalRuleset(scratch, "hold-rules", """
              { "type": "body", "id": "hero_body", "name": "Hero", "step_ms": 200, "move_speed": 5.0, "radius": 0.4, "height": 1.8, "actions": ["heavy_slash"] },
              {
                "type": "timed_action",
                "id": "heavy_slash",
                "name": "Heavy Slash",
                "windup_ms": 1000,
                "hold_windup": true,
                "hold_move_speed_scale": "0.4",
                "recovery_ms": 100,
                "effect": [{ "op": "damage", "track": "hp", "amount": "2" }]
              }
            """);

        scratch.Write("hold-camp/module.json", """
            {
              "format": 1,
              "id": "hold-camp",
              "title": "Hold Windup Fixture",
              "version": "1.0.0",
              "kind": "campaign",
              "provenance": "Test",
              "requires": [{ "id": "hold-rules", "version": "^1.0.0" }, { "id": "empty-art", "version": "^1.0.0" }]
            }
            """);
        scratch.Write("hold-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "delver_npc",
                "character": {
                  "name": "Delver",
                  "creation": "hold-rules:std",
                  "levels": [{ "class": "hold-rules:delver", "gain": 10 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 10, "max": 10 } },
                  "balances": {},
                  "equipment": [],
                  "conditions": []
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Hold Windup Test",
                "start": { "area": "arena", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["delver_npc"]
              },
              {
                "type": "area",
                "id": "arena",
                "name": "Arena",
                "view": "first_person",
                "renderer": "continuous",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "controls": "fps",
                  "primary_action": "hold-rules:heavy_slash",
                  "walk_speed": 5.0,
                  "bounds": { "min": [0, 0, -2], "max": [20, 20, 10] },
                  "geometry": { "floor_z": 0 }
                },
                "entries": { "start": { "at": [10, 10], "facing": "north", "pos": [10, 10, 0], "yaw": 0 } }
              },
              {
                "type": "tactics",
                "id": "arena_tactics",
                "area": "arena",
                "bodies": [
                  { "id": "party", "body": "hold-rules:hero_body", "party": true }
                ]
              }
            ]
            """);

        List<string> packs = new[] { "empty-art", "hold-rules", "hold-camp" }
            .Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = new(new ModuleLibrary(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList()));
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;
            using (JsonDocument openDoc = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "42" })))
            {
                GameCommands.Run(session, engine, openDoc.RootElement);
            }

            CampaignRunner runner = session.Runner!;

            // Idle projection reports primaryActionHoldWindup=true, holdingWindup=false, actionCharge=0.
            JsonObject idleProj = SessionProjection.Build(session);
            JsonObject idleCam = idleProj["camera"]!.AsObject();
            Assert.True(idleCam["primaryActionHoldWindup"]!.GetValue<bool>());
            Assert.False(idleCam["holdingWindup"]!.GetValue<bool>());
            Assert.Equal(0.0, idleCam["actionCharge"]!.GetValue<double>(), 3);

            // Baseline walk distance without holding windup (500 ms forward).
            double y0 = ContinuousWorldDomain.ActivePose(runner.State)!.Value.Point.Y;
            runner.Execute("hold forward", DeterministicRandom.Shared);
            runner.Execute("wait 500ms", DeterministicRandom.Shared);
            double normalDist = y0 - ContinuousWorldDomain.ActivePose(runner.State)!.Value.Point.Y;
            Assert.True(normalDist > 1.5, $"Expected >1.5 units walked, got {normalDist:F3}");

            // Start hold_windup action while continuing to hold forward!
            double yHoldStart = ContinuousWorldDomain.ActivePose(runner.State)!.Value.Point.Y;
            runner.Execute("act heavy_slash", DeterministicRandom.Shared);
            Assert.Equal(0.4, TacticsDomain.ActiveHoldMoveSpeedScale(runner), 3);

            runner.Execute("wait 500ms", DeterministicRandom.Shared);
            double heldDist = yHoldStart - ContinuousWorldDomain.ActivePose(runner.State)!.Value.Point.Y;
            Assert.True(heldDist < normalDist * 0.65, $"Expected held movement ({heldDist:F3}) to be slowed by hold_move_speed_scale vs normal ({normalDist:F3})");

            // Projection reports holdingWindup=true and actionCharge ~ 0.5 at 500/1000ms.
            JsonObject midProj = SessionProjection.Build(session);
            JsonObject midCam = midProj["camera"]!.AsObject();
            Assert.True(midCam["holdingWindup"]!.GetValue<bool>());
            Assert.InRange(midCam["actionCharge"]!.GetValue<double>(), 0.45, 0.55);

            // Bare "release" releases the held windup WITHOUT clearing held "forward" movement!
            runner.Execute("release", DeterministicRandom.Shared);
            Assert.Equal(1.0, TacticsDomain.ActiveHoldMoveSpeedScale(runner), 3);
            Assert.False(SessionProjection.Build(session)["camera"]!["holdingWindup"]!.GetValue<bool>());

            // Still moving forward on subsequent ticks because held movement was preserved!
            double yAfterRelease = ContinuousWorldDomain.ActivePose(runner.State)!.Value.Point.Y;
            runner.Execute("wait 200ms", DeterministicRandom.Shared);
            double postReleaseDist = yAfterRelease - ContinuousWorldDomain.ActivePose(runner.State)!.Value.Point.Y;
            Assert.True(postReleaseDist > 0.3, $"Expected held forward input to remain active after bare release, moved {postReleaseDist:F3}");
        });
    }

    [Fact]
    public void BallisticProjectile_ChargeScalesSpeedGravityArcsAndWorldHitDropsItem()
    {
        using TempModules scratch = new();
        WriteMinimalRuleset(scratch, "ball-rules", """
              { "type": "body", "id": "hero_body", "name": "Hero", "step_ms": 200, "move_speed": 5.0, "radius": 0.4, "height": 1.8 },
              { "type": "item", "id": "arrow", "name": "Iron Arrow", "kind": "ammo", "cost": 1, "currency": "gold", "weight": 0.1 }
            """);

        scratch.Write("ball-camp/module.json", """
            {
              "format": 1,
              "id": "ball-camp",
              "title": "Ballistic Fixture",
              "version": "1.0.0",
              "kind": "campaign",
              "provenance": "Test",
              "requires": [{ "id": "ball-rules", "version": "^1.0.0" }, { "id": "empty-art", "version": "^1.0.0" }]
            }
            """);
        scratch.Write("ball-camp/campaign.json", """
            [
              { "type": "variable", "id": "world_hits", "value_type": "number", "initial": 0 },
              {
                "type": "event",
                "id": "arrow_hit_world",
                "kind": "set",
                "variable": "world_hits",
                "value": "campaign.var.world_hits + 1"
              },
              {
                "type": "timed_action",
                "id": "draw_bow",
                "name": "Draw Bow",
                "windup_ms": 1000,
                "hold_windup": true,
                "recovery_ms": 50,
                "target": {
                  "shape": "line",
                  "range": 30,
                  "aim": "crosshair",
                  "require_target": false,
                  "units_per_sec": "6 + 24 * action.charge",
                  "gravity": 9.8,
                  "drop_item": "ball-rules:arrow",
                  "drop_break_chance": 0,
                  "on_world_hit": "arrow_hit_world"
                },
                "effect": [{ "op": "damage", "track": "ball-rules:hp", "amount": "4" }]
              },
              {
                "type": "timed_action",
                "id": "flat_bolt",
                "name": "Flat Bolt",
                "windup_ms": 50,
                "recovery_ms": 50,
                "target": {
                  "shape": "line",
                  "range": 20,
                  "aim": "crosshair",
                  "require_target": false,
                  "units_per_sec": 20,
                  "gravity": 0,
                  "drop_item": "ball-rules:arrow",
                  "drop_break_chance": 0,
                  "on_world_hit": "arrow_hit_world"
                },
                "effect": [{ "op": "damage", "track": "ball-rules:hp", "amount": "4" }]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Ballistics Test",
                "start": { "area": "range", "entry": "start" },
                "party": { "min": 1, "max": 1 }
              },
              {
                "type": "area",
                "id": "range",
                "name": "Archery Range",
                "view": "first_person",
                "renderer": "continuous",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "controls": "fps",
                  "bounds": { "min": [0, 0, -2], "max": [40, 40, 12] },
                  "geometry": {
                    "floor_z": 0,
                    "boxes": [
                      { "min": [0, 0, 0], "max": [40, 1, 8] }
                    ]
                  }
                },
                "entries": { "start": { "at": [20, 35], "facing": "north", "pos": [20, 35, 0], "yaw": 0 } }
              },
              {
                "type": "tactics",
                "id": "range_tactics",
                "area": "range",
                "bodies": [
                  { "id": "party", "body": "ball-camp:archer_body", "party": true }
                ]
              },
              { "type": "body", "id": "archer_body", "name": "Archer", "step_ms": 200, "move_speed": 5.0, "radius": 0.4, "height": 1.8, "actions": ["draw_bow", "flat_bolt"] }
            ]
            """);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            (_, _, CampaignRunner runner) = StartCampaign(scratch, "ball-camp", "ball-rules", "Archer", 7, spatialBackend: new EngineSpatialBackend(engine.Spatial));

            // 1. Low-charge shot (100ms / 1000ms -> charge 0.1 -> ~8.4 u/s) arcs into floor well before the north wall!
            List<PlayFact> f1 = [];
            f1.AddRange(runner.Execute("act draw_bow", DeterministicRandom.Shared));
            f1.AddRange(runner.Execute("wait 100ms", DeterministicRandom.Shared));
            f1.AddRange(runner.Execute("release", DeterministicRandom.Shared));
            f1.AddRange(runner.Execute("wait 1500ms", DeterministicRandom.Shared));

            Assert.Equal(1m, runner.State.Variables["world_hits"].Number);
            FloorItem lowShotDrop = Assert.Single(runner.State.FloorItems);
            Assert.Equal("ball-rules:arrow", lowShotDrop.Copy.Item.QualifiedId);
            int lowChargeImpactY = lowShotDrop.Y;
            Assert.True(lowChargeImpactY > 25, $"Low-charge arrow should arc into floor nearby (start Y=35), landed at Y={lowChargeImpactY}");

            // 2. Full-charge shot (1000ms -> charge 1.0 -> 30 u/s) flies much farther north before hitting floor!
            runner.Execute("act draw_bow", DeterministicRandom.Shared);
            runner.Execute("wait 1000ms", DeterministicRandom.Shared);
            runner.Execute("release", DeterministicRandom.Shared);
            runner.Execute("wait 1500ms", DeterministicRandom.Shared);

            Assert.Equal(2m, runner.State.Variables["world_hits"].Number);
            Assert.Equal(2, runner.State.FloorItems.Count);
            int fullChargeImpactY = runner.State.FloorItems[1].Y;
            Assert.True(fullChargeImpactY < lowChargeImpactY - 5, $"Full-charge arrow (Y={fullChargeImpactY}) should travel far beyond low-charge arrow (Y={lowChargeImpactY})");

            // 3. Zero-gravity shot flies straight and expires at range=20 without dropping into the floor!
            runner.Execute("act flat_bolt", DeterministicRandom.Shared);
            runner.Execute("wait 2500ms", DeterministicRandom.Shared);
            Assert.Equal(2, runner.State.FloorItems.Count);
        });
    }

    [Fact]
    public void SpawnBodyOpAndEnrichedTacticsQueries_WorkAndRoundTripSaves()
    {
        using TempModules scratch = new();
        WriteMinimalRuleset(scratch, "spn-rules", """
              { "type": "body", "id": "hero_body", "name": "Hero", "step_ms": 200, "move_speed": 5.0, "radius": 0.4, "height": 1.8 },
              { "type": "body", "id": "goblin_body", "name": "Goblin", "step_ms": 300, "move_speed": 3.5, "radius": 0.4, "height": 1.4 }
            """);

        scratch.Write("spn-camp/module.json", """
            {
              "format": 1,
              "id": "spn-camp",
              "title": "Spawn Body & Tactics Query Fixture",
              "version": "1.0.0",
              "kind": "campaign",
              "provenance": "Test",
              "requires": [{ "id": "spn-rules", "version": "^1.0.0" }, { "id": "empty-art", "version": "^1.0.0" }],
              "scripts": {
                "files": ["scripts/director.ts"],
                "state": {
                  "spawned_hp": 0,
                  "spawned_x": 0,
                  "lit_level": 0,
                  "dark_level": 0
                }
              }
            }
            """);
        scratch.Write("spn-camp/scripts/director.ts", "export {};\n");
        scratch.Write("spn-camp/scripts/out/director.js", """
            command("ambush", function () {
              op({
                op: "spawn_body",
                body: "spn-rules:goblin_body",
                monster: "spn-rules:goblin",
                pos: [4.5, 4.5, 0],
                yaw: 180,
                id: "ambusher",
                name: "Goblin Ambusher",
                faction: "foe"
              });
            });
            command("probe", function (words, state) {
              var t = tactics();
              if (!t) return;
              for (var i = 0; i < t.bodies.length; i++) {
                if (t.bodies[i].id === "ambusher") {
                  set("spawned_x", t.bodies[i].pos.x);
                  set("spawned_hp", t.bodies[i].members[0].tracks[0].current);
                }
              }
              set("lit_level", light_at(4.5, 4.5));
              set("dark_level", light_at(19.0, 19.0));
            });
            """);
        scratch.Write("spn-camp/campaign.json", """
            [
              {
                "type": "campaign",
                "id": "main",
                "name": "Spawn Test",
                "start": { "area": "cavern", "entry": "start" },
                "party": { "min": 1, "max": 1 }
              },
              {
                "type": "area",
                "id": "cavern",
                "name": "Dark Cavern",
                "view": "first_person",
                "renderer": "continuous",
                "lighting": { "ambient": "0.08" },
                "clock": { "mode": "real_time" },
                "continuous": {
                  "controls": "fps",
                  "bounds": { "min": [0, 0, -2], "max": [24, 24, 10] },
                  "geometry": { "floor_z": 0 }
                },
                "place_mesh": {
                  "lights": [
                    { "id": "brazier", "pos": [4.5, 4.5, 1.2], "color": "#ffaa55", "intensity": 2.5, "range": 6.0 }
                  ]
                },
                "entries": { "start": { "at": [2, 4], "facing": "east", "pos": [2.5, 4.5, 0], "yaw": 90 } }
              },
              {
                "type": "tactics",
                "id": "cavern_tactics",
                "area": "cavern",
                "bodies": [
                  { "id": "party", "body": "spn-rules:hero_body", "party": true }
                ]
              }
            ]
            """);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            (ModuleSet set, _, CampaignRunner runner) = StartCampaign(scratch, "spn-camp", "spn-rules", "Delver", 9, spatialBackend: new EngineSpatialBackend(engine.Spatial));

            // Spawn dynamic body & probe enriched tactics() + light_at().
            runner.Execute("ambush", DeterministicRandom.Shared);
            runner.Execute("probe", DeterministicRandom.Shared);

            SortedDictionary<string, JsonElement> scriptState = runner.State.Domains.Get(ScriptsSection.Instance).Modules["spn-camp"].Fields;
            Assert.Equal(4.5m, scriptState["spawned_x"].GetDecimal());
            Assert.Equal(12m, scriptState["spawned_hp"].GetDecimal());
            Assert.True(scriptState["lit_level"].GetDecimal() > scriptState["dark_level"].GetDecimal() + 0.4m,
                $"Expected lit_level ({scriptState["lit_level"].GetDecimal()}) >> dark_level ({scriptState["dark_level"].GetDecimal()})");

            // Save/load round-trip preserves dynamically spawned body!
            string saved = SaveFile.ToJson(runner.State, set);
            List<ModuleDiagnostic> saveProblems = [];
            CampaignState reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "spawn.save.json", set, saveProblems)!;
            Assert.Empty(saveProblems);
            TacticsState tacticsState = reloaded.Domains.Get(TacticsDomain.Section);
            Assert.True(tacticsState.DynamicBodies.TryGetValue("spn-camp:cavern", out SortedDictionary<string, DynamicBodyRecord>? dynBodies));
            Assert.True(dynBodies!.ContainsKey("ambusher"));

            // Verify generated tales.d.ts includes spawn_body, light_at, and enriched TacticsMember tracks/conditions + pos/yaw.
            DomainRegistry registry = DomainRegistry.Build(TalesDomains.BuiltIn);
            string dts = ScriptDeclarations.Generate(registry, [], set.LoadOrder.Last().Manifest);
            Assert.Contains("\"spawn_body\"", dts, StringComparison.Ordinal);
            Assert.Contains("light_at(", dts, StringComparison.Ordinal);
            Assert.Contains("tracks:", dts, StringComparison.Ordinal);
            Assert.Contains("light_level:", dts, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void VoxelsContinuousCollision_And_VoxelContinuousGenEmitter()
    {
        using TempModules scratch = new();
        WriteMinimalRuleset(scratch, "vox-rules", """
              { "type": "body", "id": "hero_body", "name": "Hero", "step_ms": 200, "move_speed": 5.0, "radius": 0.4, "height": 1.8 },
              { "type": "body", "id": "goblin_body", "name": "Goblin", "step_ms": 300, "move_speed": 3.0, "radius": 0.4, "height": 1.4 }
            """);

        scratch.Write("vox-art/module.json", """
            { "format": 1, "id": "vox-art", "kind": "assets", "version": "1.0.0", "title": "Voxel Art", "requires": [], "provenance": "Test" }
            """);
        File.WriteAllBytes(Path.Combine(scratch.Root, "vox-art/stone.png"), SolidPng(8, 8, 120, 120, 120));
        File.WriteAllBytes(Path.Combine(scratch.Root, "vox-art/water.png"), SolidPng(8, 8, 40, 90, 180));
        scratch.Write("vox-art/assets.json", """
            [
              { "type": "asset", "id": "stone_tex", "media": "image", "file": "stone.png" },
              { "type": "asset", "id": "water_tex", "media": "image", "file": "water.png" },
              {
                "type": "surface_set",
                "id": "crypt_surfaces",
                "surfaces": {
                  "stone": { "texture": "stone_tex" },
                  "water": { "texture": "water_tex" }
                }
              }
            ]
            """);

        scratch.Write("vox-camp/module.json", """
            {
              "format": 1,
              "id": "vox-camp",
              "title": "Voxel Continuous Fixture",
              "version": "1.0.0",
              "kind": "campaign",
              "provenance": "Test",
              "requires": [{ "id": "vox-rules", "version": "^1.0.0" }, { "id": "vox-art", "version": "^1.0.0" }]
            }
            """);
        scratch.Write("vox-camp/campaign.json", """
            [
              {
                "type": "campaign",
                "id": "main",
                "name": "Voxel Continuous Test",
                "start": { "area": "vault", "entry": "start" },
                "party": { "min": 1, "max": 1 }
              },
              {
                "type": "area",
                "id": "vault",
                "name": "Flooded Vault",
                "view": "first_person",
                "renderer": "voxels",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+--+",
                  "|  D        |",
                  "+--+--+--+--+"
                ],
                "voxels": {
                  "surfaces": "vox-art:crypt_surfaces",
                  "walls": "stone",
                  "floors": "stone",
                  "ceilings": "stone",
                  "doors": "stone",
                  "resolution": 8,
                  "ceiling": 12,
                  "profiles": {
                    "w": { "floor": 0, "floors": "water" },
                    "r": { "floor": 2 }
                  },
                  "cells": [
                    ".wr."
                  ]
                },
                "continuous": {
                  "controls": "fps",
                  "walk_speed": 5.0,
                  "body_radius": 0.35,
                  "body_height": 1.2,
                  "eye_height": 1.0,
                  "step_height": 0.5,
                  "surfaces": [
                    { "id": "water", "kind": "fluid", "speed_scale": 0.45 }
                  ]
                },
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "generator",
                "id": "delve_gen",
                "name": "Procedural Delve",
                "size": [10, 10],
                "terrain": {
                  "rock": { "glyph": "#", "solid": true },
                  "floor": { "glyph": "." },
                  "pool": { "glyph": "~" }
                },
                "layers": [
                  { "id": "elev", "step": "noise", "channel": "elev", "noise": { "kind": "value", "scale": 4 } },
                  { "id": "rooms", "step": "rooms", "count": "2", "width": [3, 4], "height": [3, 4], "terrain": "floor", "feature": "room" },
                  { "id": "halls", "step": "connect", "terrain": "floor", "doors": 1 },
                  { "id": "entry", "step": "place", "feature": "entry" },
                  { "id": "torch", "step": "place", "feature": "torch", "count": "2" },
                  { "id": "chest", "step": "place", "feature": "chest", "count": "1" },
                  { "id": "foe", "step": "place", "feature": "foe", "count": "1" }
                ],
                "require": [{ "connected": ["entry", "chest", "foe"] }],
                "attempts": 20,
                "emit": {
                  "view": "first_person",
                  "area": {
                    "renderer": "voxels",
                    "clock": { "mode": "real_time" },
                    "voxels": {
                      "surfaces": "vox-art:crypt_surfaces",
                      "walls": "stone",
                      "floors": "stone",
                      "ceilings": "stone",
                      "doors": "stone",
                      "resolution": 8,
                      "ceiling": 12,
                      "profiles": {
                        "w": { "floor": 0, "floors": "water" }
                      }
                    },
                    "continuous": {
                      "controls": "fps",
                      "walk_speed": 5.0
                    }
                  },
                  "voxels": {
                    "floor_channel": "elev",
                    "floor_scale": 2,
                    "terrain_profiles": { "pool": "w" }
                  },
                  "entries": { "start": "entry" },
                  "interactables": {
                    "chest": { "name": "Loot Chest", "kind": "chest", "height": 0.4, "text": "Empty." }
                  },
                  "lights": {
                    "torch": { "color": "#ffaa44", "intensity": 2.0, "range": 7.0, "height": 0.9 }
                  },
                  "tactics": {
                    "party": { "body": "vox-rules:hero_body" },
                    "bodies": {
                      "foe": { "body": "vox-rules:goblin_body", "members": [{ "monster": "vox-rules:goblin" }] }
                    }
                  }
                }
              }
            ]
            """);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            (_, RuleSet rules, CampaignRunner runner) = StartCampaign(scratch, "vox-camp", "vox-rules", "Delver", 11, spatialBackend: new EngineSpatialBackend(engine.Spatial));

            // Part A: Continuous collision over authored voxels + dynamic area.door!
            // 1. Closed door on east edge of (0,0) blocks walking past X=1.0.
            runner.Execute("hold forward", DeterministicRandom.Shared);
            runner.Execute("wait 600ms", DeterministicRandom.Shared);
            double blockedX = ContinuousWorldDomain.ActivePose(runner.State)!.Value.Point.X;
            Assert.True(blockedX < 1.0, $"Closed voxel area.door must block continuous walk, got X={blockedX:F3}");

            // 2. Open the door -> collision rebuilds and player walks right through into water cell (1,0)!
            runner.Execute("release", DeterministicRandom.Shared);
            List<PlayFact> openFacts = runner.Execute("open", DeterministicRandom.Shared);
            runner.Execute("hold forward", DeterministicRandom.Shared);
            runner.Execute("wait 200ms", DeterministicRandom.Shared);
            double passedX = ContinuousWorldDomain.ActivePose(runner.State)!.Value.Point.X;
            string openDesc = string.Join(" | ", openFacts.Select(f => $"{f.Kind}:{f.Describe()}"));
            string doorsDesc = string.Join(",", runner.State.OpenedDoors);
            Assert.True(passedX > 1.05 && passedX < 2.0, $"Opening area.door must rebuild collision and walk into water cell [1, 2), got X={passedX:F3}, openFacts=[{openDesc}], openedDoors=[{doorsDesc}]");
            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
            Assert.Equal("water", pose.SurfaceId);

            // 3. Ground query reads raised voxel floor height directly (2 / 8 = 0.25), not occluded by indoor ceiling.
            ContinuousWorld contWorld = new(runner, new GridWorld(runner));
            double raisedGround = contWorld.Ground(new WorldPoint("vox-camp:vault", 2.5, 0.5, 0.5));
            Assert.Equal(0.25, raisedGround, 3);

            // Part B: GenEmitter emits valid voxels + continuous interactables + place_mesh.lights + 3D tactics bodies!
            Definition gen = rules.Find(DefinitionTypes.Generator, "vox-camp:delve_gen", out _)!;
            GenResult generated = GeneratorRunner.Run(rules, new GenRequest(gen, Seed: 42), DeterministicRandom.Shared);
            JsonObject emittedArea = GenEmitter.Area(gen, generated.Canvas, "delve_floor_1");
            JsonObject? emittedTactics = GenEmitter.Tactics(gen, generated.Canvas, "delve_floor_1");

            Assert.NotNull(emittedArea["voxels"]?["cells"]);
            Assert.Equal(10, emittedArea["voxels"]!["cells"]!.AsArray().Count);
            Assert.NotNull(emittedArea["interactables"]);
            Assert.Single(emittedArea["interactables"]!.AsArray());
            Assert.Equal(3, emittedArea["interactables"]![0]!["pos"]!.AsArray().Count);
            Assert.NotNull(emittedArea["place_mesh"]?["lights"]);
            Assert.Equal(2, emittedArea["place_mesh"]!["lights"]!.AsArray().Count);
            Assert.NotNull(emittedTactics);
            JsonObject foeBody = emittedTactics!["bodies"]!.AsArray()
                .Select(n => n!.AsObject())
                .Single(b => b["party"] is null);
            Assert.NotNull(foeBody["pos"]);
            Assert.Equal(3, foeBody["pos"]!.AsArray().Count);
            Assert.NotNull(foeBody["yaw"]);

            // Validate emitted area + tactics through ModuleLoader to prove full schema & rule compliance!
            scratch.Write("vox-camp/generated_out.json", $"[{emittedArea.ToJsonString()}, {emittedTactics.ToJsonString()}]");
            ModuleSet validatedSet = ModuleLoader.Load(Path.Combine(scratch.Root, "vox-camp"), [scratch.Root]);
            Assert.True(validatedSet.Diagnostics.Count == 0, string.Join("\n", validatedSet.Diagnostics.Select(d => d.ToString())));
            Assert.NotNull(validatedSet.Rules!.Find(DefinitionTypes.Area, "vox-camp:delve_floor_1", out _));
        });
    }
}
