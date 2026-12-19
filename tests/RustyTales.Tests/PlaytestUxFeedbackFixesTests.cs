using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.NativeProduct;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>
/// Focused regressions for blind playtest CLI/UX feedback from Delver Wave 4 and Rifles Wave 13:
/// <list type="bullet">
///   <item><c>throw &lt;item&gt; at &lt;foe&gt;</c> resolves tactical body/actor direction and gives throw-specific guidance on missing items/targets.</item>
///   <item>Continuous movement strides auto-open unlocked doors and surface exact locked-door reasons instead of generic obstacle refusals.</item>
///   <item>Real-time tactical grid steps into locked doors refuse up front without emitting a misleading <see cref="BodyMotionFact"/>.</item>
///   <item>Player-facing <see cref="GameSession.Log"/> suppresses internal script refusal prefixes unless <see cref="GameSession.VerboseJournal"/> is enabled.</item>
/// </list>
/// </summary>
public sealed class PlaytestUxFeedbackFixesTests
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

    [Fact]
    public void ThrowAtTacticalBodyResolvesDirectionAndRefusalsGiveThrowGuidance()
    {
        using TempModules scratch = new();
        string artDir = WriteModuleFiles(
            scratch,
            "throw-art",
            """{ "format": 1, "id": "throw-art", "kind": "assets", "version": "0.1.0", "title": "Throw Art", "requires": [], "provenance": "Test fixture." }""");
        WriteModuleFiles(
            scratch,
            "throw-rules",
            """{ "format": 1, "id": "throw-rules", "kind": "ruleset", "version": "0.1.0", "title": "Throw Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "delver", "name": "Delver", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "item", "id": "fused_bomb", "name": "Fused Bomb", "kind": "consumable", "cost": 5, "currency": "coin", "weight": 1 },
              { "type": "item", "id": "rock", "name": "Rock", "kind": "trinket", "cost": 0, "currency": "coin", "weight": 1 },
              { "type": "monster", "id": "rat", "name": "Cave Rat", "tracks": { "hp": 6 }, "actions": [], "xp": 10 },
              { "type": "body", "id": "hero", "name": "Delver", "faction": "party", "step_ms": 200, "actions": [] },
              { "type": "body", "id": "rat_body", "name": "Cave Rat", "faction": "foes", "step_ms": 300, "actions": [] }
            ]
            """));

        string campDir = WriteModuleFiles(
            scratch,
            "throw-camp",
            """{ "format": 1, "id": "throw-camp", "kind": "campaign", "version": "0.1.0", "title": "Throw Camp", "requires": [{ "id": "throw-rules", "version": "^0.1.0" }, { "id": "throw-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Delver",
                  "creation": "throw-rules:std",
                  "levels": [{ "class": "throw-rules:delver", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": {},
                  "equipment": [],
                  "pack": ["throw-rules:fused_bomb"],
                  "conditions": []
                }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "tactics",
                "id": "hall",
                "area": "hall",
                "factions": { "party": { "hostile_to": ["foes"] }, "foes": { "hostile_to": ["party"] } },
                "bodies": [
                  { "id": "party", "body": "throw-rules:hero", "party": true },
                  { "id": "rat_2", "body": "throw-rules:rat_body", "at": [2, 0], "facing": "west" }
                ]
              },
              { "type": "campaign", "id": "main", "name": "Throw Test", "party": { "min": 1, "max": 1 }, "clock": { "step_ms": 50, "mode": "real_time" }, "start": { "area": "hall", "entry": "start" }, "starting_party": ["hero"] }
            ]
            """));

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // 1. Unknown target refuses clearly instead of searching pack for "fused_bomb at phantom" or suggesting equip!
        List<PlayFact> badTarget = runner.Execute("throw fused_bomb at phantom", DeterministicRandom.Shared);
        RefusedFact badTargetRefused = Assert.Single(badTarget.OfType<RefusedFact>());
        Assert.Contains("no 'phantom' here", badTargetRefused.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("equip", badTargetRefused.Reason, StringComparison.OrdinalIgnoreCase);

        // 2. Missing item gives throw-specific guidance, not equip guidance!
        List<PlayFact> missingItem = runner.Execute("throw rock east", DeterministicRandom.Shared);
        RefusedFact missingRefused = Assert.Single(missingItem.OfType<RefusedFact>());
        Assert.Contains("Use throw <item>", missingRefused.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("Use equip", missingRefused.Reason, StringComparison.Ordinal);

        // 3. `throw fused_bomb at rat_2` resolves direction east toward `rat_2` and throws cleanly!
        List<PlayFact> hitThrow = runner.Execute("throw fused_bomb at rat_2", DeterministicRandom.Shared);
        Assert.Empty(hitThrow.OfType<RefusedFact>());
        Assert.Contains(hitThrow.OfType<TextFact>(), t => t.Text.Contains("throws Fused Bomb east", StringComparison.Ordinal));
    }

    [Fact]
    public void ContinuousStrideAutoOpensUnlockedDoorAndReportsLockedDoorReason()
    {
        using TempModules scratch = new();
        WriteModuleFiles(
            scratch,
            "door-art",
            """{ "format": 1, "id": "door-art", "kind": "assets", "version": "0.1.0", "title": "Door Art", "requires": [], "provenance": "Test fixture." }""");
        WriteModuleFiles(
            scratch,
            "door-rules",
            """{ "format": 1, "id": "door-rules", "kind": "ruleset", "version": "0.1.0", "title": "Door Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "scout", "name": "Scout", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "item", "id": "iron_key", "name": "Iron Key", "kind": "key", "cost": 0, "currency": "coin", "weight": 0 }
            ]
            """));

        string campDir = WriteModuleFiles(
            scratch,
            "door-camp",
            """{ "format": 1, "id": "door-camp", "kind": "campaign", "version": "0.1.0", "title": "Door Camp", "requires": [{ "id": "door-rules", "version": "^0.1.0" }, { "id": "door-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              {
                "type": "npc",
                "id": "scout",
                "character": {
                  "name": "Scout",
                  "creation": "door-rules:std",
                  "levels": [{ "class": "door-rules:scout", "gain": 20 }],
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
                "type": "area",
                "id": "vault",
                "name": "Vault",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+",
                  "|  D  |",
                  "+DD+--+",
                  "|     |",
                  "+--+--+"
                ],
                "doors": [
                  { "id": "vault_gate", "at": [0, 0], "facing": "south", "locked": true, "key": "door-rules:iron_key" }
                ],
                "continuous": { "bounds": { "min": [0, 0, 0], "max": [2, 2, 3] }, "controls": "fps", "body_radius": 0.28, "step_stride": 1.0 },
                "entries": { "start": { "at": [0, 0], "facing": "south", "pos": [0.5, 0.5, 0.0], "yaw": 180 } }
              },
              { "type": "campaign", "id": "main", "name": "Door Test", "party": { "min": 1, "max": 1 }, "clock": { "step_ms": 50, "mode": "real_time" }, "start": { "area": "vault", "entry": "start" }, "starting_party": ["scout"] }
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

            // 1. Stepping south into locked vault_gate surfaces the exact locked-door refusal (NOT generic "Blocked by terrain or obstacle")!
            List<PlayFact> southFacts = runner.Execute("south", DeterministicRandom.Shared);
            RefusedFact lockedRefused = Assert.Single(southFacts.OfType<RefusedFact>());
            Assert.Contains("locked", lockedRefused.Reason, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Iron Key", lockedRefused.Reason, StringComparison.Ordinal);

            // 2. Stepping east into the unlocked door automatically opens it and walks through into cell [1, 0]!
            List<PlayFact> eastFacts = runner.Execute("east", DeterministicRandom.Shared);
            Assert.Empty(eastFacts.OfType<RefusedFact>());
            Assert.Contains(eastFacts.OfType<DoorFact>(), d => d.Opened);
            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(state.Domains);
            Assert.True(pose.X > 1.0, $"Expected party to pass through unlocked east door, but pose.X was {pose.X:F2}");
        });
    }

    [Fact]
    public void TacticalStepIntoLockedDoorRefusesUpFrontAndGameSessionLogHidesScriptRefusalPlumbing()
    {
        using TempModules scratch = new();
        string artDir = WriteModuleFiles(
            scratch,
            "tac-art",
            """{ "format": 1, "id": "tac-art", "kind": "assets", "version": "0.1.0", "title": "Tac Art", "requires": [], "provenance": "Test fixture." }""");
        string rulesDir = WriteModuleFiles(
            scratch,
            "tac-rules",
            """{ "format": 1, "id": "tac-rules", "kind": "ruleset", "version": "0.1.0", "title": "Tac Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "rifleman", "name": "Rifleman", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "item", "id": "brass_key", "name": "Brass Gate Key", "kind": "key", "cost": 0, "currency": "coin", "weight": 0 },
              { "type": "body", "id": "company", "name": "Rifle Company", "faction": "party", "step_ms": 360, "actions": [] }
            ]
            """));

        string campDir = WriteModuleFiles(
            scratch,
            "tac-camp",
            """
            {
              "format": 1,
              "id": "tac-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Tac Camp",
              "requires": [{ "id": "tac-rules", "version": "^0.1.0" }, { "id": "tac-art", "version": "^0.1.0" }],
              "scripts": { "files": ["scripts/orders.ts"] },
              "provenance": "Test fixture."
            }
            """,
            ("campaign.json", """
            [
              {
                "type": "npc",
                "id": "alden",
                "character": {
                  "name": "Alden",
                  "creation": "tac-rules:std",
                  "levels": [{ "class": "tac-rules:rifleman", "gain": 20 }],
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
                "type": "area",
                "id": "drill",
                "name": "Drill Hall",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+",
                  "|  |",
                  "+DD+",
                  "|  |",
                  "+--+"
                ],
                "doors": [
                  { "id": "south_gate", "at": [0, 0], "facing": "south", "locked": true, "key": "tac-rules:brass_key" }
                ],
                "entries": { "start": { "at": [0, 0], "facing": "south" } }
              },
              {
                "type": "tactics",
                "id": "drill",
                "area": "drill",
                "factions": { "party": { "hostile_to": [] } },
                "bodies": [{ "id": "party", "body": "tac-rules:company", "party": true }]
              },
              { "type": "campaign", "id": "main", "name": "Tac Test", "party": { "min": 1, "max": 1 }, "clock": { "step_ms": 60, "mode": "real_time" }, "start": { "area": "drill", "entry": "start" }, "starting_party": ["alden"] }
            ]
            """),
            ("scripts/orders.ts", """
            command("march-south", function () {
              op({ op: "step_body", body: "party", direction: "south" });
            });
            """),
            ("scripts/out/orders.js", """
            command("march-south", function () {
              op({ op: "step_body", body: "party", direction: "south" });
            });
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
            Assert.True(debug.Start("tac-camp", "1").Succeeded);

            // 1. Stepping south into locked south_gate refuses IMMEDIATELY without emitting BodyMotionFact ("steps from [0, 0] to [0, 1]")!
            List<PlayFact> directStep = session.Runner!.Execute("south", DeterministicRandom.Shared);
            Assert.Empty(directStep.OfType<BodyMotionFact>());
            RefusedFact stepRefused = Assert.Single(directStep.OfType<RefusedFact>());
            Assert.Contains("locked", stepRefused.Reason, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Brass Gate Key", stepRefused.Reason, StringComparison.Ordinal);

            // 2. Via script command (`march-south`), GameSession.Log shows clean player refusal ("Can't: the door south is locked...")
            //    without leaking "tac-camp's op step_body was refused:" when VerboseJournal is off!
            var playRes = debug.Play("march-south");
            Assert.True(playRes.Succeeded);
            Assert.Contains("Can't: the door south is locked", playRes.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("op step_body was refused:", playRes.Message, StringComparison.Ordinal);
        });
    }
}
