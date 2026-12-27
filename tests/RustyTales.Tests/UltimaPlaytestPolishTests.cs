using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.NativeProduct;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Focused regressions for upstream engine polish surfaced during Ultima U4/U6 blind playtests (#13009):
/// <list type="bullet">
///   <item>In-party <c>talk &lt;companion&gt;</c> fallback when no map actor matches.</item>
///   <item><c>look at &lt;target&gt;</c> stripping leading <c>at </c> in refusals and routing through systemic interactions (matching <c>examine</c> for wall-mounted objects).</item>
///   <item>Combat UX: skipping 0-step no-op automatic <c>Move</c> actions, surfacing exact reagent/MP reasons on <see cref="CombatDecision.UnavailableActions"/>, and hinting <c>end</c> when only movement remains.</item>
///   <item>Pending menu prompt text surfaced on turn-1 <c>tales.play look</c> and projected as <c>menuText</c> without duplicating fresh menu output.</item>
/// </list>
/// </summary>
public sealed class UltimaPlaytestPolishTests
{
    private static ModuleSet LoadValid(string moduleDir, params string[] searchRoots)
    {
        ModuleSet set = ModuleLoader.Load(moduleDir, searchRoots);
        Assert.Empty(set.Diagnostics);
        return set;
    }

    private static string WriteModuleFiles(TempModules scratch, string id, string manifest, params (string Path, string Content)[] files)
    {
        string dir = Path.Combine(scratch.Root, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "module.json"), manifest);
        foreach ((string path, string content) in files)
        {
            string full = Path.Combine(dir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        return dir;
    }

    [Fact]
    public void TalkCommand_FallsBackToInPartyCompanionWithTalkService()
    {
        using TempModules scratch = new();
        WriteModuleFiles(
            scratch,
            "talk-art",
            """{ "format": 1, "id": "talk-art", "kind": "assets", "version": "0.1.0", "title": "Talk Art", "requires": [], "provenance": "Test fixture." }""");
        WriteModuleFiles(
            scratch,
            "talk-rules",
            """{ "format": 1, "id": "talk-rules", "kind": "ruleset", "version": "0.1.0", "title": "Talk Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "hero", "name": "Hero", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] }
            ]
            """));
        string campDir = WriteModuleFiles(
            scratch,
            "talk-camp",
            """{ "format": 1, "id": "talk-camp", "kind": "campaign", "version": "0.1.0", "title": "Talk Camp", "requires": [{ "id": "talk-rules", "version": "^0.1.0" }, { "id": "talk-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              {
                "type": "character",
                "id": "avatar",
                "name": "Avatar",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "talk-rules:std", "levels": [{ "class": "talk-rules:hero", "gain": 20 }], "experience": 0 }
              },
              {
                "type": "character",
                "id": "iolo_npc",
                "name": "Iolo",
                "vitals": { "tracks": { "hp": { "current": 18, "max": 18 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "talk-rules:std", "levels": [{ "class": "talk-rules:hero", "gain": 18 }], "experience": 0 },
                "services": { "talk": "talk_iolo" }
              },
              {
                "type": "character",
                "id": "silent_ally",
                "name": "Silent Ally",
                "vitals": { "tracks": { "hp": { "current": 15, "max": 15 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "talk-rules:std", "levels": [{ "class": "talk-rules:hero", "gain": 15 }], "experience": 0 }
              },
              {
                "type": "event",
                "id": "talk_iolo",
                "kind": "ask",
                "speaker": "Iolo",
                "text": "Iolo tunes his lute and smiles.",
                "topics": [
                  { "keywords": ["name"], "text": "I am Iolo the Bard, ever at thy side." }
                ]
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Talk Test",
                "party": { "min": 1, "max": 4 },
                "start": { "area": "hall", "entry": "start" },
                "starting_party": ["avatar", "iolo_npc", "silent_ally"]
              }
            ]
            """));

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        IReadOnlyList<PlayFact> talkFacts = runner.Execute("talk iolo", DeterministicRandom.Shared);
        AskFact ask = Assert.Single(talkFacts.OfType<AskFact>());
        Assert.Equal("Iolo", ask.Speaker);
        Assert.Contains("tunes his lute", ask.Text);

        IReadOnlyList<PlayFact> topicFacts = runner.Execute("ask name", DeterministicRandom.Shared);
        Assert.Contains(topicFacts.OfType<TextFact>(), f => f.Text.Contains("Iolo the Bard", StringComparison.Ordinal));
        runner.Execute("bye", DeterministicRandom.Shared);

        IReadOnlyList<PlayFact> silentFacts = runner.Execute("talk silent ally", DeterministicRandom.Shared);
        RefusedFact silentRefusal = Assert.Single(silentFacts.OfType<RefusedFact>());
        Assert.Equal("Silent Ally has nothing to say.", silentRefusal.Reason);

        IReadOnlyList<PlayFact> missingFacts = runner.Execute("talk nobody", DeterministicRandom.Shared);
        RefusedFact missingRefusal = Assert.Single(missingFacts.OfType<RefusedFact>());
        Assert.Equal("there is no one named 'nobody' nearby.", missingRefusal.Reason);
    }

    [Fact]
    public void LookAtCommand_StripsAtPrefixAndDispatchesSystemicWallMountedObjects()
    {
        using TempModules scratch = new();
        WriteModuleFiles(
            scratch,
            "look-art",
            """{ "format": 1, "id": "look-art", "kind": "assets", "version": "0.1.0", "title": "Look Art", "requires": [], "provenance": "Test fixture." }""");
        WriteModuleFiles(
            scratch,
            "look-rules",
            """{ "format": 1, "id": "look-rules", "kind": "ruleset", "version": "0.1.0", "title": "Look Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "hero", "name": "Hero", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] },
              {
                "type": "interaction",
                "id": "look_decor",
                "verbs": ["look", "examine"],
                "target": { "kind": "object", "tags": ["decor"], "reach": 1 },
                "text": "Polished steel gleaming on the castle wall."
              }
            ]
            """));
        string campDir = WriteModuleFiles(
            scratch,
            "look-camp",
            """{ "format": 1, "id": "look-camp", "kind": "campaign", "version": "0.1.0", "title": "Look Camp", "requires": [{ "id": "look-rules", "version": "^0.1.0" }, { "id": "look-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              {
                "type": "character",
                "id": "avatar",
                "name": "Avatar",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "look-rules:std", "levels": [{ "class": "look-rules:hero", "gain": 20 }], "experience": 0 }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Castle Hall",
                "map": [
                  "+--+--+",
                  "|  |  |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "objects": [
                  {
                    "id": "wall_sword",
                    "name": "Decorative Sword",
                    "at": [1, 0],
                    "tags": ["decor"]
                  }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Look Test",
                "party": { "min": 1, "max": 1 },
                "start": { "area": "hall", "entry": "start" },
                "starting_party": ["avatar"]
              }
            ]
            """));

        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Mounted behind a solid wall edge: both `examine` and `look at` resolve the systemic rule.
        IReadOnlyList<PlayFact> examineFacts = runner.Execute("examine decorative sword", DeterministicRandom.Shared);
        Assert.Empty(examineFacts.OfType<RefusedFact>());
        Assert.Contains(examineFacts.Select(f => f.Describe()), line => line.Contains("Polished steel", StringComparison.Ordinal));

        IReadOnlyList<PlayFact> lookAtFacts = runner.Execute("look at decorative sword", DeterministicRandom.Shared);
        Assert.Empty(lookAtFacts.OfType<RefusedFact>());
        Assert.Contains(lookAtFacts.Select(f => f.Describe()), line => line.Contains("Polished steel", StringComparison.Ordinal));

        // Unknown target strips leading `at ` from the refusal message.
        IReadOnlyList<PlayFact> unknownFacts = runner.Execute("look at nonexistent shield", DeterministicRandom.Shared);
        RefusedFact unknown = Assert.Single(unknownFacts.OfType<RefusedFact>());
        Assert.Equal("there is nothing matching 'nonexistent shield' to look at here.", unknown.Reason);

        IReadOnlyList<PlayFact> bareAtFacts = runner.Execute("look at", DeterministicRandom.Shared);
        RefusedFact bareAt = Assert.Single(bareAtFacts.OfType<RefusedFact>());
        Assert.Equal("look at what?", bareAt.Reason);
    }

    [Fact]
    public void CombatUx_SkipsNoOpAutomaticMoveExplainsGatedSpellsAndHintsEndTurn()
    {
        using TempModules scratch = new();
        string artDir = WriteModuleFiles(
            scratch,
            "ux-art",
            """{ "format": 1, "id": "ux-art", "kind": "assets", "version": "0.1.0", "title": "UX Art", "requires": [], "provenance": "Test fixture." }""");
        string rulesDir = WriteModuleFiles(
            scratch,
            "ux-rules",
            """{ "format": 1, "id": "ux-rules", "kind": "ruleset", "version": "0.1.0", "title": "UX Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "track", "id": "mp", "name": "MP", "start": "2", "max": "20" },
              { "type": "item", "id": "black_pearl", "name": "Black Pearl", "kind": "trinket", "cost": 1, "currency": "coin", "weight": 0 },
              {
                "type": "action",
                "id": "fireball_act",
                "name": "Fireball",
                "target": "enemy",
                "range": "5",
                "cost": { "action": 1 },
                "always": [{ "op": "damage", "amount": "4" }]
              },
              {
                "type": "action",
                "id": "spark_act",
                "name": "Spark",
                "target": "enemy",
                "range": "5",
                "cost": { "action": 1 },
                "always": [{ "op": "damage", "amount": "6" }]
              },
              {
                "type": "spell",
                "id": "fireball",
                "name": "Fireball",
                "lists": { "mage": 1 },
                "range": "5",
                "duration": "Instantaneous",
                "area": "One foe",
                "casting_time": "1 action",
                "cost": { "mp": "1" },
                "item_costs": [{ "item": "black_pearl", "count": 1 }],
                "effect": { "action": "fireball_act" },
                "description": "A burst of flame."
              },
              {
                "type": "spell",
                "id": "spark",
                "name": "Spark",
                "lists": { "mage": 1 },
                "range": "5",
                "duration": "Instantaneous",
                "area": "One foe",
                "casting_time": "1 action",
                "cost": { "mp": "10" },
                "effect": { "action": "spark_act" },
                "description": "A costly bolt."
              },
              {
                "type": "action",
                "id": "move",
                "name": "Move",
                "target": "enemy",
                "cost": { "move": 1 },
                "always": [{ "op": "move", "distance": "3", "within": "1" }]
              },
              {
                "type": "action",
                "id": "strike",
                "name": "Strike",
                "target": "enemy",
                "range": "1",
                "cost": { "action": 1 },
                "always": [{ "op": "damage", "amount": "2" }]
              },
              {
                "type": "combat",
                "id": "duel",
                "name": "Duel",
                "round_seconds": 6,
                "track": "hp",
                "defeated": "self.hp <= 0",
                "dead": "never",
                "initiative": "10",
                "initiative_by": "side",
                "initiative_order": "highest-first",
                "initiative_each": "round",
                "field": { "width": 2, "height": 1, "metric": "manhattan" },
                "budget": [
                  { "id": "action", "per_turn": "1" },
                  { "id": "move", "per_turn": "1" }
                ],
                "actions": [{ "action": "move" }]
              },
              {
                "type": "character-creation",
                "id": "std",
                "name": "Std",
                "attributes": ["str"],
                "method": "roll",
                "attribute_roll": "10"
              },
              {
                "type": "class",
                "id": "mage",
                "name": "Mage",
                "actions": [{ "action": "strike" }],
                "levels": [{ "xp": 0, "hp": "20" }]
              },
              {
                "type": "character",
                "id": "orc",
                "name": "Orc",
                "vitals": { "tracks": { "hp": 20 } },
                "combat": { "actions": [{ "action": "strike" }] }
              }
            ]
            """));
        string campDir = WriteModuleFiles(
            scratch,
            "ux-camp",
            """{ "format": 1, "id": "ux-camp", "kind": "campaign", "version": "0.1.0", "title": "UX Camp", "requires": [{ "id": "ux-rules", "version": "^0.1.0" }, { "id": "ux-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              {
                "type": "character",
                "id": "hero",
                "name": "Stranger",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 }, "mp": { "current": 2, "max": 20 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "ux-rules:std", "levels": [{ "class": "ux-rules:mage", "gain": 20 }], "experience": 0 },
                "spells": { "known": ["ux-rules:fireball", "ux-rules:spark"] }
              },
              {
                "type": "encounter",
                "id": "orc_pack",
                "name": "Orc Ambush",
                "members": [{ "character": "ux-rules:orc", "count": 1 }]
              },
              {
                "type": "event",
                "id": "orc_ambush",
                "kind": "combat",
                "encounter": "orc_pack",
                "combat": "ux-rules:duel"
              },
              {
                "type": "area",
                "id": "arena",
                "name": "Arena",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Combat UX Test",
                "party": { "min": 1, "max": 1 },
                "intro": "orc_ambush",
                "start": { "area": "arena", "entry": "start" },
                "starting_party": ["hero"]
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
            Assert.Equal(Screen.Combat, session.Screen);

            CombatObservation initial = Assert.IsType<CombatObservation>(session.Combat);
            CombatDecision decision = Assert.IsType<CombatDecision>(initial.PendingDecision);
            Assert.NotNull(decision.UnavailableActions);

            CombatUnavailableAction fireball = Assert.Single(decision.UnavailableActions!, u => u.Name == "Fireball");
            Assert.Contains("Black Pearl", fireball.Reason, StringComparison.OrdinalIgnoreCase);

            CombatUnavailableAction spark = Assert.Single(decision.UnavailableActions!, u => u.Name == "Spark");
            Assert.Contains("MP", spark.Reason, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("10", spark.Reason, StringComparison.Ordinal);

            // Hero spends Strike (attack budget), leaving only Move + CanEndTurn.
            // TalesDebugModule.Play should hint that `end` finishes the turn.
            var afterStrike = debug.Play("strike orc");
            Assert.True(afterStrike.Succeeded, afterStrike.Message);
            Assert.Contains("run `end` to finish the turn", afterStrike.Message, StringComparison.Ordinal);

            // End hero's turn: automatic Orc is already adjacent (distance 1 <= within 1),
            // so Orc strikes and does NOT emit a no-op "Orc uses Move on Stranger." fact.
            var afterEnd = debug.Play("end");
            Assert.True(afterEnd.Succeeded, afterEnd.Message);
            Assert.Contains("Orc uses Strike on Stranger.", afterEnd.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("Orc uses Move on Stranger.", afterEnd.Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void PendingMenuPrompt_SurfacedOnTurnOneLookAndSessionProjection()
    {
        using TempModules scratch = new();
        string artDir = WriteModuleFiles(
            scratch,
            "menu-art",
            """{ "format": 1, "id": "menu-art", "kind": "assets", "version": "0.1.0", "title": "Menu Art", "requires": [], "provenance": "Test fixture." }""");
        string rulesDir = WriteModuleFiles(
            scratch,
            "menu-rules",
            """{ "format": 1, "id": "menu-rules", "kind": "ruleset", "version": "0.1.0", "title": "Menu Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "hero", "name": "Hero", "actions": [], "levels": [{ "xp": 0, "hp": "20" }] }
            ]
            """));
        string campDir = WriteModuleFiles(
            scratch,
            "menu-camp",
            """{ "format": 1, "id": "menu-camp", "kind": "campaign", "version": "0.1.0", "title": "Menu Camp", "requires": [{ "id": "menu-rules", "version": "^0.1.0" }, { "id": "menu-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              {
                "type": "character",
                "id": "avatar",
                "name": "Stranger",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "menu-rules:std", "levels": [{ "class": "menu-rules:hero", "gain": 20 }], "experience": 0 }
              },
              {
                "type": "event",
                "id": "gypsy_q1",
                "kind": "menu",
                "text": "The gypsy draws two cards: dost thou choose Valor or Honesty?",
                "options": [
                  { "label": "Choose Valor", "next": "gypsy_q2" },
                  { "label": "Choose Honesty", "next": "gypsy_q2" }
                ]
              },
              {
                "type": "event",
                "id": "gypsy_q2",
                "kind": "menu",
                "text": "She turns a third card: Compassion or Sacrifice?",
                "options": [
                  { "label": "Choose Compassion" },
                  { "label": "Choose Sacrifice" }
                ]
              },
              {
                "type": "area",
                "id": "tent",
                "name": "Gypsy Tent",
                "map": [
                  "+--+",
                  "|  |",
                  "+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Gypsy Test",
                "party": { "min": 1, "max": 1 },
                "intro": "gypsy_q1",
                "start": { "area": "tent", "entry": "start" },
                "starting_party": ["avatar"]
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

            var started = debug.Start("menu-camp", "42");
            Assert.True(started.Succeeded, started.Message);

            // Session projection exposes both `menu` and `menuText`.
            JsonObject projection = SessionProjection.Build(session);
            Assert.Equal(
                "The gypsy draws two cards: dost thou choose Valor or Honesty?",
                projection["menuText"]?.GetValue<string>());

            // Turn-1 `look` surfaces the pending menu prompt text alongside the numbered choices.
            var lookResult = debug.Play("look");
            Assert.True(lookResult.Succeeded, lookResult.Message);
            Assert.Contains("The gypsy draws two cards: dost thou choose Valor or Honesty?", lookResult.Message, StringComparison.Ordinal);
            Assert.Contains("Menu (choose <n>): 1. Choose Valor | 2. Choose Honesty", lookResult.Message, StringComparison.Ordinal);

            // Choosing an option that opens Q2 emits Q2's prompt text exactly once (not duplicated).
            var chooseResult = debug.Play("choose 1");
            Assert.True(chooseResult.Succeeded, chooseResult.Message);
            string q2Prompt = "She turns a third card: Compassion or Sacrifice?";
            int first = chooseResult.Message.IndexOf(q2Prompt, StringComparison.Ordinal);
            Assert.True(first >= 0, chooseResult.Message);
            Assert.Equal(first, chooseResult.Message.LastIndexOf(q2Prompt, StringComparison.Ordinal));
            Assert.Contains("Menu (choose <n>): 1. Choose Compassion | 2. Choose Sacrifice", chooseResult.Message, StringComparison.Ordinal);

            JsonObject projection2 = SessionProjection.Build(session);
            Assert.Equal(q2Prompt, projection2["menuText"]?.GetValue<string>());
        });
    }
}
