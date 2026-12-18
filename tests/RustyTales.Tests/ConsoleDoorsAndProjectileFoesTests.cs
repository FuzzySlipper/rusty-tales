using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk.Scripts;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Focused regressions for Den #11913–#11917:
/// - #11913: Key-locked door refusal names required key (never "no key opens it"), caller-facing direction in OpenEdge,
///   unambiguous locked label in WorldInteraction, and continuous aim-cone refusal wording.
/// - #11914: BoardObjects.CanMovePartyWithAttachments allows carried pieces through unlocked doors (while locked doors and slide_object still block).
/// - #11915: Script command(verb, handler, { usage, description, hidden }) surfaced in `help <verb>` and `tales.d.ts`.
/// - #11916: `talk <object>` falls back to `area.object_verb` and `recipes` consults `crafting.recipes` hook.
/// - #11917: Continuous flying projectiles (`units_per_sec`) honor `target.hits: "foes"` and pass through allied squadmates.
/// </summary>
public sealed class ConsoleDoorsAndProjectileFoesTests
{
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
    public void KeyLockedDoorRefusalNamesKeyUsesPlayerSideDirectionAndClearLockedLabelAndAimConeRefusal()
    {
        using TempModules scratch = new();
        WriteModuleFiles(
            scratch,
            "door-art",
            """{ "format": 1, "id": "door-art", "kind": "assets", "version": "0.1.0", "title": "Door Art", "requires": [], "provenance": "Test fixture." }""",
            ("art.json", "[]"));
        WriteModuleFiles(
            scratch,
            "door-rules",
            """{ "format": 1, "id": "door-rules", "kind": "ruleset", "version": "0.1.0", "title": "Door Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "marine", "name": "Marine", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "item", "id": "blue_card", "name": "UAC Blue Security Keycard", "kind": "key", "cost": 0, "currency": "coin", "weight": 0 },
              { "type": "monster", "id": "imp", "name": "Imp", "tracks": { "hp": "20" }, "actions": [], "xp": 10 },
              {
                "type": "timed_action",
                "id": "cone_blast",
                "name": "Cone Blast",
                "windup_ms": "50",
                "commit_ms": "50",
                "effect_ms": "50",
                "recovery_ms": "50",
                "target": { "shape": "cone", "range": 6, "cone_angle": 40, "hits": "foes" },
                "hit": [{ "op": "damage", "track": "hp", "amount": "5" }]
              },
              { "type": "body", "id": "hero", "name": "Hero", "faction": "party", "step_ms": 200, "actions": ["cone_blast"] },
              { "type": "body", "id": "imp_body", "name": "Imp", "faction": "foes", "step_ms": 400 }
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
                "id": "vance",
                "character": {
                  "name": "Vance",
                  "creation": "door-rules:std",
                  "levels": [{ "class": "door-rules:marine", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              { "type": "campaign", "id": "main", "name": "Door Test", "party": { "min": 1, "max": 1 }, "clock": { "step_ms": 50, "mode": "real_time" }, "start": { "area": "hall", "entry": "start" }, "starting_party": ["vance"] },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+",
                  "|     D  |",
                  "+--+--+--+"
                ],
                "doors": [
                  { "id": "blue_door", "at": [1, 0], "facing": "east", "locked": true, "key": "door-rules:blue_card" }
                ],
                "entries": { "start": { "at": [1, 0], "facing": "east", "pos": [1.5, 0.5, 0.0], "yaw": 90 } },
                "continuous": { "bounds": { "min": [0, 0, 0], "max": [3, 1, 3] }, "controls": "fps" }
              },
              {
                "type": "tactics",
                "id": "hall",
                "area": "hall",
                "factions": { "party": { "hostile_to": ["foes"] }, "foes": { "hostile_to": ["party"] } },
                "bodies": [
                  { "id": "party", "body": "door-rules:hero", "party": true },
                  { "id": "imp_1", "body": "door-rules:imp_body", "at": [0, 0], "pos": [0.3, 0.5, 0.0], "members": [{ "monster": "door-rules:imp", "count": 1 }] }
                ]
              }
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

            // 1. Reticle summary on locked map door says Locked (requires UAC Blue Security Keycard) rather than "Open"!
            WorldInteraction.Evaluation eval = WorldInteraction.Evaluate(runner);
            Assert.NotNull(eval.Focused);
            Assert.Equal("blue_door", eval.Focused!.Id);
            Assert.True(eval.Focused.Locked);
            Assert.Contains("Locked", eval.Focused.Label, StringComparison.Ordinal);
            Assert.Contains("UAC Blue Security Keycard", eval.Focused.Label, StringComparison.Ordinal);

            // 2. Trying `open blue_door` from west side facing east says `the door east is locked; requires UAC Blue Security Keycard.`
            //    (NOT `west` from canonical flip, and NEVER `no key, check or event opens it`!)
            List<PlayFact> openFacts = runner.Execute("open blue_door", DeterministicRandom.Shared);
            RefusedFact refused = Assert.Single(openFacts.OfType<RefusedFact>());
            Assert.Contains("the door east is locked", refused.Reason, StringComparison.Ordinal);
            Assert.Contains("requires UAC Blue Security Keycard", refused.Reason, StringComparison.Ordinal);
            Assert.DoesNotContain("no key", refused.Reason, StringComparison.Ordinal);

            // 3. Targeting imp_1 standing behind the player (within range 6, outside 40-deg cone) reports outside aim cone
            //    both with explicit `at imp_1` and with implicit target selection!
            List<PlayFact> coneFacts = runner.Execute("act cone_blast at imp_1", DeterministicRandom.Shared);
            RefusedFact coneRefused = Assert.Single(coneFacts.OfType<RefusedFact>());
            Assert.Contains("outside aim cone", coneRefused.Reason, StringComparison.Ordinal);

            List<PlayFact> implicitConeFacts = runner.Execute("act cone_blast", DeterministicRandom.Shared);
            RefusedFact implicitConeRefused = Assert.Single(implicitConeFacts.OfType<RefusedFact>());
            Assert.Contains("outside aim cone", implicitConeRefused.Reason, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void CarriedBoardObjectTraversesUnlockedDoorWhileLockedDoorAndSlideStillBlock()
    {
        using TempModules scratch = new();
        WriteModuleFiles(
            scratch,
            "board-art",
            """{ "format": 1, "id": "board-art", "kind": "assets", "version": "0.1.0", "title": "Board Art", "requires": [], "provenance": "Test fixture." }""",
            ("art.json", "[]"));
        WriteModuleFiles(
            scratch,
            "board-rules",
            """{ "format": 1, "id": "board-rules", "kind": "ruleset", "version": "0.1.0", "title": "Board Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "puzzler", "name": "Puzzler", "actions": [], "levels": [{ "xp": 0, "hp": "10" }] }
            ]
            """));
        string campDir = WriteModuleFiles(
            scratch,
            "board-camp",
            """
            {
              "format": 1,
              "id": "board-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Board Camp",
              "requires": [{ "id": "board-rules", "version": "^0.1.0" }, { "id": "board-art", "version": "^0.1.0" }],
              "scripts": { "files": ["scripts/carry.ts"] },
              "provenance": "Test fixture."
            }
            """,
            ("campaign.json", """
            [
              {
                "type": "npc",
                "id": "sol",
                "character": {
                  "name": "Sol",
                  "creation": "board-rules:std",
                  "levels": [{ "class": "board-rules:puzzler", "gain": 10 }],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 10, "max": 10 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              { "type": "campaign", "id": "main", "name": "Board Test", "party": { "min": 1, "max": 1 }, "start": { "area": "rooms", "entry": "start" }, "starting_party": ["sol"] },
              {
                "type": "area",
                "id": "rooms",
                "name": "Rooms",
                "board": { "objects_block": true },
                "map": [
                  "+--+--+--+--+",
                  "|     D  D  |",
                  "+--+--+--+--+"
                ],
                "doors": [
                  { "id": "open_gate", "at": [1, 0], "facing": "east", "locked": false },
                  { "id": "sealed_gate", "at": [2, 0], "facing": "east", "locked": true, "open_when": "false" }
                ],
                "objects": [
                  { "id": "crystal", "name": "Crystal", "at": [1, 0], "kind": "gem", "movable": true, "blocking": true }
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              }
            ]
            """),
            ("scripts/carry.ts", """
            command("carry-gem", function () {
              op({ op: "attach_object", id: "crystal" });
            });
            command("fling", function () {
              op({ op: "detach_object", id: "crystal" });
              op({ op: "slide_object", id: "crystal", direction: "east", max_distance: 4 });
            });
            """),
            ("scripts/out/carry.js", """
            command("carry-gem", function () {
              op({ op: "attach_object", id: "crystal" });
            });
            command("fling", function () {
              op({ op: "detach_object", id: "crystal" });
              op({ op: "slide_object", id: "crystal", direction: "east", max_distance: 4 });
            });
            """));

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Attach crystal at (1,0) while party is at (0,0), then step east across unlocked door at (1,0)->(2,0)!
        runner.Execute("carry-gem", DeterministicRandom.Shared);
        List<PlayFact> stepEast = runner.Execute("east", DeterministicRandom.Shared);
        Assert.DoesNotContain(stepEast, f => f is RefusedFact);
        Assert.Equal(1, state.X);
        BoardObject moved = runner.Board.Find(state.Area, "crystal")!;
        Assert.Equal(2, moved.X);
        Assert.Contains(state.EdgeKey(state.Area, new AreaEdge(1, 0, Facing.East).Canonical), state.OpenedDoors);

        // Stepping east again into locked door at (2,0)->(3,0) must STILL refuse!
        List<PlayFact> blocked = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(blocked, f => f is RefusedFact r && r.Reason.Contains("locked door", StringComparison.Ordinal));
        Assert.Equal(1, state.X);

        // Stepping back west and flinging crystal east must still stop at doors (SlideObject stops at door)!
        runner.Execute("west", DeterministicRandom.Shared);
        runner.Execute("fling", DeterministicRandom.Shared);
        // Crystal started at (1,0), open_gate is now opened so it crosses to (2,0), then stops at sealed_gate (door) at (2,0)->(3,0).
        BoardObject flung = runner.Board.Find(state.Area, "crystal")!;
        Assert.Equal(2, flung.X);
    }

    [Fact]
    public void ScriptCommandHelpMetadataTalkObjectFallbackAndRecipesHookWork()
    {
        using TempModules scratch = new();
        WriteModuleFiles(
            scratch,
            "ux2-art",
            """{ "format": 1, "id": "ux2-art", "kind": "assets", "version": "0.1.0", "title": "UX2 Art", "requires": [], "provenance": "Test fixture." }""",
            ("art.json", "[]"));
        WriteModuleFiles(
            scratch,
            "ux2-rules",
            """{ "format": 1, "id": "ux2-rules", "kind": "ruleset", "version": "0.1.0", "title": "UX2 Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "puzzler", "name": "Puzzler", "actions": [], "levels": [{ "xp": 0, "hp": "10" }] }
            ]
            """));
        string campDir = WriteModuleFiles(
            scratch,
            "ux2-camp",
            """
            {
              "format": 1,
              "id": "ux2-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "UX2 Camp",
              "requires": [{ "id": "ux2-rules", "version": "^0.1.0" }, { "id": "ux2-art", "version": "^0.1.0" }],
              "scripts": { "files": ["scripts/main.ts"] },
              "provenance": "Test fixture."
            }
            """,
            ("campaign.json", """
            [
              {
                "type": "npc",
                "id": "lin",
                "character": {
                  "name": "Lin",
                  "creation": "ux2-rules:std",
                  "levels": [{ "class": "ux2-rules:puzzler", "gain": 10 }],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 10, "max": 10 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              { "type": "campaign", "id": "main", "name": "UX2 Test", "party": { "min": 1, "max": 1 }, "start": { "area": "plaza", "entry": "start" }, "starting_party": ["lin"] },
              {
                "type": "area",
                "id": "plaza",
                "name": "Plaza",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "objects": [
                  { "id": "wayfinder_guide", "name": "Wayfinder Guide", "at": [1, 0], "kind": "fixture" }
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              }
            ]
            """),
            ("scripts/main.ts", """
            command("lift", function () { say("Lifted."); }, {
              usage: "lift [north|east|south|west|<name>]",
              description: "Lift adjacent loose board pieces."
            });
            command("plain", function () { say("Plain."); });
            hook("area.object_verb", function (q) {
              if (q.verb === "talk" && q.object === "wayfinder_guide") {
                say("The Wayfinder Guide whispers: Combine three prisms.");
                return true;
              }
              return false;
            });
            hook("crafting.recipes", function () {
              return "Board Recipes: 3x Prism -> Key Stone.";
            });
            """),
            ("scripts/out/main.js", """
            command("lift", function () { say("Lifted."); }, {
              usage: "lift [north|east|south|west|<name>]",
              description: "Lift adjacent loose board pieces."
            });
            command("plain", function () { say("Plain."); });
            hook("area.object_verb", function (q) {
              if (q.verb === "talk" && q.object === "wayfinder_guide") {
                say("The Wayfinder Guide whispers: Combine three prisms.");
                return true;
              }
              return false;
            });
            hook("crafting.recipes", function () {
              return "Board Recipes: 3x Prism -> Key Stone.";
            });
            """));

        ModuleSet set = LoadValid(campDir, scratch.Root);
        string dts = ScriptDeclarations.Generate(TalesDomains.Default, [], set.LoadOrder.Last().Manifest);
        Assert.Contains("usage?: string; description?: string", dts, StringComparison.Ordinal);
        Assert.Contains("\"crafting.recipes\"", dts, StringComparison.Ordinal);

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // #11915: `help lift` prints custom usage + description; `help plain` falls back to boilerplate.
        List<PlayFact> helpLift = runner.Execute("help lift", DeterministicRandom.Shared);
        string liftText = string.Join("\n", helpLift.Select(f => f.Describe()));
        Assert.Contains("Usage: lift [north|east|south|west|<name>]", liftText, StringComparison.Ordinal);
        Assert.Contains("Lift adjacent loose board pieces.", liftText, StringComparison.Ordinal);

        List<PlayFact> helpPlain = runner.Execute("help plain", DeterministicRandom.Shared);
        string plainText = string.Join("\n", helpPlain.Select(f => f.Describe()));
        Assert.Contains("Usage: plain [args...]", plainText, StringComparison.Ordinal);
        Assert.Contains("Module script command registered by 'ux2-camp'.", plainText, StringComparison.Ordinal);

        // #11916 part 1: `talk wayfinder_guide` falls back to `area.object_verb` when no actor matches!
        List<PlayFact> talkFacts = runner.Execute("talk wayfinder_guide", DeterministicRandom.Shared);
        Assert.DoesNotContain(talkFacts, f => f is RefusedFact);
        Assert.Contains(talkFacts, f => f.Describe().Contains("Wayfinder Guide whispers", StringComparison.Ordinal));

        // #11916 part 2: `recipes` calls `crafting.recipes` hook instead of "No recipes are currently available."!
        List<PlayFact> recipeFacts = runner.Execute("recipes", DeterministicRandom.Shared);
        Assert.Contains(recipeFacts, f => f.Describe().Contains("Board Recipes: 3x Prism -> Key Stone.", StringComparison.Ordinal));
    }

    [Fact]
    public void ContinuousFoesProjectilePassesThroughAlliedSquadmateAndStrikesHostileBeyond()
    {
        using TempModules scratch = new();
        WriteModuleFiles(
            scratch,
            "proj-art",
            """{ "format": 1, "id": "proj-art", "kind": "assets", "version": "0.1.0", "title": "Proj Art", "requires": [], "provenance": "Test fixture." }""",
            ("art.json", "[]"));
        WriteModuleFiles(
            scratch,
            "proj-rules",
            """{ "format": 1, "id": "proj-rules", "kind": "ruleset", "version": "0.1.0", "title": "Proj Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "marine", "name": "Marine", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "monster", "id": "ally_npc", "name": "Squadmate", "tracks": { "hp": "20" }, "actions": [], "xp": 0 },
              { "type": "monster", "id": "imp", "name": "Imp", "tracks": { "hp": "20" }, "actions": [], "xp": 10 },
              {
                "type": "timed_action",
                "id": "throw_frag",
                "name": "Throw Frag",
                "windup_ms": "50",
                "commit_ms": "50",
                "effect_ms": "50",
                "recovery_ms": "50",
                "target": { "shape": "line", "range": 10, "units_per_sec": 12.0, "radius": 2.5, "hits": "foes", "aim": "crosshair", "require_target": false },
                "hit": [{ "op": "damage", "track": "hp", "amount": "7" }]
              },
              { "type": "body", "id": "hero", "name": "Hero", "faction": "party", "step_ms": 200, "actions": ["throw_frag"] },
              { "type": "body", "id": "ally_body", "name": "Squadmate", "faction": "party", "step_ms": 200, "radius": 0.45, "height": 1.6 },
              { "type": "body", "id": "imp_body", "name": "Imp", "faction": "foes", "step_ms": 400, "radius": 0.45, "height": 1.6 }
            ]
            """));
        string campDir = WriteModuleFiles(
            scratch,
            "proj-camp",
            """{ "format": 1, "id": "proj-camp", "kind": "campaign", "version": "0.1.0", "title": "Proj Camp", "requires": [{ "id": "proj-rules", "version": "^0.1.0" }, { "id": "proj-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              {
                "type": "npc",
                "id": "vance",
                "character": {
                  "name": "Vance",
                  "creation": "proj-rules:std",
                  "levels": [{ "class": "proj-rules:marine", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              { "type": "campaign", "id": "main", "name": "Proj Test", "party": { "min": 1, "max": 1 }, "clock": { "step_ms": 50, "mode": "real_time" }, "start": { "area": "corridor", "entry": "start" }, "starting_party": ["vance"] },
              {
                "type": "area",
                "id": "corridor",
                "name": "Corridor",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+--+--+--+",
                  "|                 |",
                  "+--+--+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east", "pos": [0.5, 0.5, 0.0], "yaw": 90 } },
                "continuous": { "bounds": { "min": [0, 0, 0], "max": [6, 1, 3] }, "controls": "fps" }
              },
              {
                "type": "tactics",
                "id": "corridor",
                "area": "corridor",
                "factions": { "party": { "hostile_to": ["foes"] }, "foes": { "hostile_to": ["party"] } },
                "bodies": [
                  { "id": "party", "body": "proj-rules:hero", "party": true },
                  { "id": "squad_1", "body": "proj-rules:ally_body", "at": [2, 0], "pos": [2.0, 0.5, 0.0], "members": [{ "monster": "proj-rules:ally_npc", "count": 1 }] },
                  { "id": "imp_1", "body": "proj-rules:imp_body", "at": [3, 0], "pos": [3.5, 0.5, 0.0], "members": [{ "monster": "proj-rules:imp", "count": 1 }] }
                ]
              }
            ]
            """));

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 3);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = new(rules, state) { SpatialBackend = new EngineSpatialBackend(engine.Spatial) };
            runner.Begin(DeterministicRandom.Shared);

            // Throw frag east directly through allied squad_1 (x=2.0) toward hostile imp_1 (x=3.5) with splash radius 2.5 (covers squad_1 too!).
            List<PlayFact> facts = [];
            facts.AddRange(runner.Execute("act throw_frag", DeterministicRandom.Shared));
            facts.AddRange(runner.Execute("wait 600ms", DeterministicRandom.Shared));

            // Imp takes damage; allied squad_1 is NEVER struck directly or by splash!
            Assert.Contains(facts, f => f is BodyHitFact h && h.Struck == "imp_1");
            Assert.DoesNotContain(facts, f => f is BodyHitFact h && h.Struck == "squad_1");

            TacticsState tactics = TacticsDomain.Find(state.Domains)!;
            SortedDictionary<string, TacticalBody> bodies = tactics.Areas.Values.Single();
            TacticalBody ally = bodies["squad_1"];
            TacticalBody foe = bodies["imp_1"];
            Assert.Equal(20m, ally.Members.Values.Single().State.Tracks["hp"].Current);
            Assert.Equal(13m, foe.Members.Values.Single().State.Tracks["hp"].Current);
        });
    }
}
