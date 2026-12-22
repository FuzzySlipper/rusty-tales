using RustyTales.Core.Domains.Tactics;
using System.Numerics;
using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;

namespace RustyTales.Tests;

public sealed class CombatFormationTests
{
    private static string RepoRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    private static void WriteFormationRuleset(TempModules modules)
    {
        modules.Write("rules/module.json", """
            { "format": 1, "id": "rules", "kind": "ruleset", "version": "0.1.0", "title": "Formation Test Rules", "requires": [], "provenance": "Test" }
            """);
        modules.Write("rules/core.json", """
            [
              { "type": "attribute", "id": "power", "name": "Power", "min": 3, "max": 18, "default": 12 },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["power"], "method": "roll", "attribute_roll": "3d6" },
              { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true, "min": "0" },
              { "type": "track", "id": "mp", "name": "Mana", "max": "6", "min": "0" },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "check", "id": "hit", "name": "Hit", "roll": "1d20", "bonus": "20", "target": "10", "succeeds": "at-least" },
              {
                "type": "combat", "id": "battle", "name": "Formation Battle",
                "presentation": "first_person", "board_width": 2,
                "initiative": "10", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "round",
                "round_seconds": 6, "budget": [{ "id": "action", "per_turn": 1 }],
                "track": "hp", "defeated": "self.hp <= 0", "dead": "never"
              },
              {
                "type": "action", "id": "melee", "name": "Melee",
                "cost": { "action": 1 }, "target": "enemy",
                "available": "self.depth == 0", "valid_target": "target.depth == 0",
                "parameters": ["damage"],
                "always": [{ "op": "damage", "amount": "use.damage" }]
              },
              {
                "type": "action", "id": "group_blast", "name": "Group Blast",
                "cost": { "action": 1 }, "target": "enemy_group",
                "parameters": ["damage"],
                "always": [{ "op": "damage", "amount": "use.damage" }]
              },
              {
                "type": "action", "id": "identify_foes", "name": "Identify Foes",
                "cost": { "action": 1 }, "target": "enemy",
                "always": [{ "op": "identify_enemies", "scope": "group" }]
              },
              {
                "type": "action", "id": "identify_all", "name": "Latumapic",
                "cost": { "action": 1 }, "target": "self",
                "always": [{ "op": "identify_enemies", "scope": "all" }]
              },
              {
                "type": "action", "id": "call_help", "name": "Call Help",
                "cost": { "action": 1 }, "target": "self",
                "always": [{ "op": "summon", "character": "imp", "count": "2", "chance": "1", "group": "same" }]
              },
              {
                "type": "action", "id": "wait", "name": "Wait",
                "cost": { "action": 1 }, "target": "self",
                "always": [{ "op": "heal", "amount": "0" }]
              },
              {
                "type": "spell", "id": "fire_group", "name": "Fire Group",
                "lists": { "mage": 1 }, "cost": { "mp": "1" },
                "range": "Group", "duration": "Instant", "area": "1 group", "casting_time": "1 action",
                "description": "Blasts one enemy group.",
                "effect": { "action": "group_blast", "damage": "4" }
              },
              {
                "type": "spell", "id": "reveal_all", "name": "Reveal All",
                "lists": { "mage": 1 }, "cost": { "mp": "1" },
                "range": "All", "duration": "Instant", "area": "All foes", "casting_time": "1 action",
                "description": "Identifies all enemy groups.",
                "effect": { "action": "identify_all" }
              },
              {
                "type": "class", "id": "fighter", "name": "Fighter",
                "levels": [{ "xp": 0, "hp": "10" }],
                "actions": [{ "action": "melee", "damage": "4" }, { "action": "wait" }]
              },
              {
                "type": "class", "id": "mage", "name": "Mage",
                "levels": [{ "xp": 0, "hp": "6" }],
                "actions": [
                  { "action": "melee", "damage": "1" },
                  { "action": "identify_foes" },
                  { "action": "wait" }
                ]
              },
              {
                "type": "character", "id": "imp", "name": "Imp", "unknown_name": "Small Shadow",
                "vitals": { "tracks": { "hp": "6" } },
                "combat": { "actions": [{ "action": "melee", "damage": "12" }], "xp": 20 }
              },
              {
                "type": "character", "id": "goblin", "name": "Goblin", "unknown_name": "Small Humanoid",
                "vitals": { "tracks": { "hp": "10" } },
                "combat": {
                  "actions": [{ "action": "melee", "damage": "1" }],
                  "partner": { "character": "imp", "count": "2", "chance": 1.0, "row": 2 },
                  "xp": 30
                }
              },
              {
                "type": "character", "id": "caller", "name": "Summoner",
                "vitals": { "tracks": { "hp": "12" } },
                "combat": { "actions": [{ "action": "call_help" }], "xp": 50 }
              }
            ]
            """);
    }

    [Fact]
    public void APartyFormationGivesThePartyItsRowsInAFightWithRows()
    {
        using TempModules modules = new();
        WriteFormationRuleset(modules);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("tale/module.json", """
            { "format": 1, "id": "tale", "kind": "campaign", "version": "0.1.0", "title": "Rank Tale",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("tale/campaign.json", """
            [
              { "type": "campaign", "id": "tale", "name": "Rank Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 3 }, "formation": "column" },
              {
                "type": "formation", "id": "column", "name": "Column",
                "positions": [ { "at": [0, -1], "label": "point" }, { "at": [0, 0], "label": "middle" }, { "at": [0, 1], "label": "tail" } ]
              },
              { "type": "encounter", "id": "imps", "name": "Imps", "members": [{ "character": "rules:imp", "count": "2", "identified": true }] },
              { "type": "event", "id": "fight", "kind": "combat", "encounter": "imps", "combat": "rules:battle" },
              {
                "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "cells": [{ "at": [1, 0], "event": "fight", "once": true }],
                "entries": { "in": { "at": [0, 0], "facing": "east" } }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        List<ModuleDiagnostic> problems = [];
        Dictionary<string, decimal> attrs = new() { ["power"] = 12 };
        List<Character> party = new[] { "Front1", "Mage1", "Mage2" }
            .Select((name, index) => CharacterRules.Create(rules, Character.StampsOf(set), new CreationRequest(name, name.StartsWith("Front", StringComparison.Ordinal) ? "rules:fighter" : "rules:mage", null, Attributes: attrs), new DiceRoller(DeterministicRandom.Shared, (ulong)index + 1, name), problems)!)
            .ToList();
        Assert.Empty(problems);
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "tale", out _)!, party, 7)) { DefaultCombatControl = CombatControlMode.Manual };
        runner.Begin(DeterministicRandom.Shared);

        // Outside a tactical area the column re-forms at once: Mage2 takes the point, Front1 the tail.
        runner.Execute("formation place mage2 point", DeterministicRandom.Shared);
        Assert.Contains(runner.Execute("formation execute", DeterministicRandom.Shared).OfType<FormationChangeFact>(), change => change.Status == "done");

        // The fight is on boards (board_width 2): the party stands on its formation's, rows from its lines, not its order; the imps are laid out from their count.
        runner.Execute("east", DeterministicRandom.Shared);
        CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Equal(1, obs.Combatants.Single(c => c.Name == "Mage2").Row);
        Assert.Equal(2, obs.Combatants.Single(c => c.Name == "Mage1").Row);
        Assert.Equal(3, obs.Combatants.Single(c => c.Name == "Front1").Row);
        Assert.All(obs.Combatants.Where(c => c.Side == 1), imp => Assert.Equal(1, imp.Row));
    }

    [Fact]
    public void ATurnBasedFightOnBoardsCastsEachBlowFromWhereItsStrikerStands()
    {
        // The original board fixture: each side three wide and facing the other, the slinger behind
        // Raider 1, Dov behind Ada. Blows aimed at the slinger land on whoever stands on their line.
        using TempModules scratch = new();
        string boards = Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "boards");
        string rules = Path.Combine(boards, "board-rules");
        foreach ((string name, string klass, string seed) in new[] { ("Ada", "fighter", "1"), ("Brom", "fighter", "2"), ("Cleo", "fighter", "3"), ("Dov", "scholar", "4") })
        {
            CampaignTests.Run(scratch, "character", "new", "--module", rules, "--class", klass, "--name", name, "--attributes", "power=12", "--seed", seed, "--out", $"{name.ToLowerInvariant()}.json");
        }

        Golden.Verify("combat-boards.txt", CliTranscript.Run(scratch.Root,
            ["play", "--campaign", Path.Combine(boards, "board-camp"), "--modules", boards, "--party", "ada.json,brom.json,cleo.json,dov.json", "--seed", "1", "--combat-control", "manual", "--script", CampaignTests.Script("combat-boards.script")]));
    }

    [Fact]
    public void AFightSavedOnBoardsResumesWithItsPlacesAndDepths()
    {
        using TempModules scratch = new();
        string boards = Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "boards");
        foreach ((string name, string klass, string seed) in new[] { ("Ada", "fighter", "1"), ("Brom", "fighter", "2"), ("Cleo", "fighter", "3"), ("Dov", "scholar", "4") })
        {
            CampaignTests.Run(scratch, "character", "new", "--module", Path.Combine(boards, "board-rules"), "--class", klass, "--name", name, "--attributes", "power=12", "--seed", seed, "--out", $"{name.ToLowerInvariant()}.json");
        }

        File.WriteAllLines(Path.Combine(scratch.Root, "first.script"), ["east", "combat action ada.2 ada.2/use/1/board-rules:brace ada.2", "combat action brom.3 brom.3/use/1/board-rules:brace brom.3", "combat action cleo.4 cleo.4/use/0/board-rules:strike board-rules.raider.6", "combat inspect"]);
        File.WriteAllLines(Path.Combine(scratch.Root, "then.script"), ["combat inspect"]);
        string[] play = ["play", "--campaign", Path.Combine(boards, "board-camp"), "--modules", boards, "--combat-control", "manual"];
        (int code, string before) = CampaignTests.Run(scratch, [.. play, "--seed", "1", "--party", "ada.json,brom.json,cleo.json,dov.json", "--script", "first.script", "--save", "fight.json"]);
        Assert.True(code == 0, before);
        (code, string after) = CampaignTests.Run(scratch, [.. play, "--load", "fight.json", "--script", "then.script"]);
        Assert.True(code == 0, after);

        static string[] Boards(string transcript) => transcript.Split('\n').Where(line => line.Contains("board side", StringComparison.Ordinal)).TakeLast(2).ToArray();
        Assert.Contains("Raider 1 (board-rules.raider.6) at 0,0 row 1 depth 0 down", Boards(before)[1], StringComparison.Ordinal);
        Assert.Contains("Slinger (board-rules.slinger.9) at 0,1 row 2 depth 0", Boards(before)[1], StringComparison.Ordinal);
        Assert.Equal(Boards(before), Boards(after));
    }

    [Fact]
    public void EachPortionOfACastBlowIsCastAgainstTheBoardAsItStandsThen()
    {
        // Strike in two portions, both aimed at the slinger from Ada's far file: the first lands
        // on Raider 2, as the whole action does; the second is cast again past the fallen Raider 2
        // and lands on Raider 1, the next on the line. Every blow starts in Resolve, so a target
        // left after an interrupt is cast the same way.
        using TempModules scratch = new();
        CampaignTests.Copy(Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "boards"), scratch.Root);
        string rules = Path.Combine(scratch.Root, "board-rules", "rules.json");
        File.WriteAllText(rules, File.ReadAllText(rules).Replace("\"cast\": true,", "\"cast\": true, \"portions\": \"2\",", StringComparison.Ordinal));
        foreach ((string name, string klass, string seed) in new[] { ("Ada", "fighter", "1"), ("Brom", "fighter", "2"), ("Cleo", "fighter", "3"), ("Dov", "scholar", "4") })
        {
            CampaignTests.Run(scratch, "character", "new", "--module", Path.Combine(scratch.Root, "board-rules"), "--class", klass, "--name", name, "--attributes", "power=12", "--seed", seed, "--out", $"{name.ToLowerInvariant()}.json");
        }

        File.WriteAllLines(Path.Combine(scratch.Root, "in.script"), ["east", "combat action ada.2 ada.2/use/0/board-rules:strike board-rules.slinger.9 board-rules.slinger.9"]);
        (int code, string output) = CampaignTests.Run(scratch, "play", "--campaign", Path.Combine(scratch.Root, "board-camp"), "--modules", scratch.Root, "--party", "ada.json,brom.json,cleo.json,dov.json", "--seed", "1", "--combat-control", "manual", "--script", "in.script");
        Assert.True(code == 0, output);
        int first = output.IndexOf("Strike 1 of 2 goes to Slinger.", StringComparison.Ordinal);
        int second = output.IndexOf("Strike 2 of 2 goes to Slinger.", StringComparison.Ordinal);
        Assert.True(first >= 0 && second > first, output);
        Assert.Contains("Ada's Strike, aimed at Slinger, lands on Raider 2, who stands in the way.", output[first..second], StringComparison.Ordinal);
        Assert.Contains("Ada's Strike, aimed at Slinger, lands on Raider 1, who stands in the way.", output[second..], StringComparison.Ordinal);
        Assert.DoesNotContain("Slinger loses", output, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEncounterThatSpawnsNobodyOnBoardsEndsAsAnEmptyFightDoes()
    {
        // Both groups come to zero: the raiders' side has no board to lay out.
        using TempModules scratch = new();
        CampaignTests.Copy(Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "boards"), scratch.Root);
        string camp = Path.Combine(scratch.Root, "board-camp", "campaign.json");
        File.WriteAllText(camp, File.ReadAllText(camp).Replace("\"count\": \"3\"", "\"count\": \"0\"", StringComparison.Ordinal).Replace("\"count\": \"1\"", "\"count\": \"0\"", StringComparison.Ordinal));
        CampaignTests.Run(scratch, "character", "new", "--module", Path.Combine(scratch.Root, "board-rules"), "--class", "fighter", "--name", "Ada", "--attributes", "power=12", "--seed", "1", "--out", "ada.json");
        File.WriteAllLines(Path.Combine(scratch.Root, "in.script"), ["east", "look"]);

        (int code, string output) = CampaignTests.Run(scratch, "play", "--campaign", Path.Combine(scratch.Root, "board-camp"), "--modules", scratch.Root, "--party", "ada.json", "--seed", "1", "--combat-control", "manual", "--script", "in.script");
        Assert.True(code == 0, output);
        Assert.DoesNotContain("Exception", output, StringComparison.Ordinal);
    }

    [Fact]
    public void FrontBackFormationRowsPartyReorderAndCollapse()
    {
        using TempModules modules = new();
        WriteFormationRuleset(modules);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("tale/module.json", """
            { "format": 1, "id": "tale", "kind": "campaign", "version": "0.1.0", "title": "Row Tale",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("tale/campaign.json", """
            [
              { "type": "campaign", "id": "tale", "name": "Row Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 6 } },
              {
                "type": "encounter", "id": "imps", "name": "Imps",
                "members": [{ "character": "rules:imp", "count": "1", "identified": true }]
              },
              { "type": "event", "id": "fight", "kind": "combat", "encounter": "imps", "combat": "rules:battle" },
              {
                "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "cells": [{ "at": [1, 0], "event": "fight", "once": true }],
                "entries": { "in": { "at": [0, 0], "facing": "east" } }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;

        List<ModuleDiagnostic> problems = [];
        Dictionary<string, decimal> attrs = new() { ["power"] = 12 };
        Character f1 = CharacterRules.Create(rules, Character.StampsOf(set), new CreationRequest("Front1", "rules:fighter", null, Attributes: attrs), new DiceRoller(DeterministicRandom.Shared, 1, "f1"), problems)!;
        Character f2 = CharacterRules.Create(rules, Character.StampsOf(set), new CreationRequest("Front2", "rules:fighter", null, Attributes: attrs), new DiceRoller(DeterministicRandom.Shared, 2, "f2"), problems)!;
        Character m1 = CharacterRules.Create(rules, Character.StampsOf(set), new CreationRequest("Mage1", "rules:mage", null, Attributes: attrs), new DiceRoller(DeterministicRandom.Shared, 3, "m1"), problems)!;
        Character m2 = CharacterRules.Create(rules, Character.StampsOf(set), new CreationRequest("Mage2", "rules:mage", null, Attributes: attrs), new DiceRoller(DeterministicRandom.Shared, 4, "m2"), problems)!;
        Assert.Empty(problems);

        CampaignState state = CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "tale", out _)!, [f1, f2, m1, m2], 7);
        CampaignRunner runner = new(rules, state) { DefaultCombatControl = CombatControlMode.Manual };
        runner.Begin(DeterministicRandom.Shared);

        // Swap positions 1 and 3, then apply a full permutation and verify save/reload preserves order.
        IReadOnlyList<PlayFact> swapFacts = runner.Execute("reorder 1 3", DeterministicRandom.Shared);
        PartyOrderFact swapOrder = Assert.Single(swapFacts.OfType<PartyOrderFact>());
        Assert.Equal(["Mage1", "Front2", "Front1", "Mage2"], swapOrder.Order);

        IReadOnlyList<PlayFact> permFacts = runner.Execute("reorder 3 2 1 4", DeterministicRandom.Shared);
        PartyOrderFact permOrder = Assert.Single(permFacts.OfType<PartyOrderFact>());
        Assert.Equal(["Front1", "Front2", "Mage1", "Mage2"], permOrder.Order);

        string savedJson = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState loaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "order.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        Assert.Equal(["Front1", "Front2", "Mage1", "Mage2"], loaded.Party.Select(c => c.Name).ToList());

        // Enter combat: without a formation the party stands in lines of two in its order: Front1 & Front2 on row 1, Mage1 & Mage2 on row 2, each behind a fighter.
        CampaignRunner combatRunner = new(rules, loaded) { DefaultCombatControl = CombatControlMode.Manual };
        combatRunner.Execute("east", DeterministicRandom.Shared);
        CombatObservation obs = combatRunner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Equal(1, obs.Combatants.Single(c => c.Name == "Front1").Row);
        Assert.Equal(1, obs.Combatants.Single(c => c.Name == "Front2").Row);
        Assert.Equal(2, obs.Combatants.Single(c => c.Name == "Mage1").Row);
        Assert.Equal(2, obs.Combatants.Single(c => c.Name == "Mage2").Row);

        // Front1 and Front2 wait; Mage1 (depth 1: Front1 stands ahead) cannot offer Melee (available: self.depth == 0).
        CombatDecision d1 = obs.PendingDecision!;
        CombatActionChoice wait1 = d1.Actions.Single(a => a.Name == "Wait");
        obs = combatRunner.Fights.SubmitCombat(new CombatCommand.UseAction(d1.ActorId, wait1.Id, [d1.ActorId]), DeterministicRandom.Shared).Observation;
        CombatDecision d2 = obs.PendingDecision!;
        CombatActionChoice wait2 = d2.Actions.Single(a => a.Name == "Wait");
        obs = combatRunner.Fights.SubmitCombat(new CombatCommand.UseAction(d2.ActorId, wait2.Id, [d2.ActorId]), DeterministicRandom.Shared).Observation;

        CombatDecision d3 = obs.PendingDecision!;
        Assert.Equal(obs.Combatants.Single(c => c.Name == "Mage1").Id, d3.ActorId);
        Assert.DoesNotContain(d3.Actions, a => a.Name == "Melee");
        Assert.Contains(d3.UnavailableActions!, u => u.Name == "Melee");

        // Let everyone wait until the Imp (12 dmg melee) fells BOTH Front1 and Front2: nobody
        // moves up, but with nobody standing ahead of them the mages' depth drops to 0.
        for (int i = 0; i < 12 && obs.Phase == CombatPhase.AwaitingAction; i++)
        {
            CombatDecision d = obs.PendingDecision!;
            CombatActionChoice wait = d.Actions.Single(a => a.Name == "Wait");
            obs = combatRunner.Fights.SubmitCombat(new CombatCommand.UseAction(d.ActorId, wait.Id, [d.ActorId]), DeterministicRandom.Shared).Observation;
            if (obs.Combatants.Single(c => c.Name == "Front1").Defeated
                && obs.Combatants.Single(c => c.Name == "Front2").Defeated)
            {
                break;
            }
        }

        Assert.True(obs.Combatants.Single(c => c.Name == "Front1").Defeated);
        Assert.True(obs.Combatants.Single(c => c.Name == "Front2").Defeated);
        Assert.Equal(2, obs.Combatants.Single(c => c.Name == "Mage1").Row);
        Assert.Equal(2, obs.Combatants.Single(c => c.Name == "Mage2").Row);
        Assert.Equal(0, obs.Combatants.Single(c => c.Name == "Mage1").Depth);
        Assert.Equal(0, obs.Combatants.Single(c => c.Name == "Mage2").Depth);
    }

    [Fact]
    public void MultiGroupEncountersPartnerChainsAndEnemyGroupTargeting()
    {
        using TempModules modules = new();
        WriteFormationRuleset(modules);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("tale/module.json", """
            { "format": 1, "id": "tale", "kind": "campaign", "version": "0.1.0", "title": "Group Tale",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("tale/campaign.json", """
            [
              { "type": "campaign", "id": "tale", "name": "Group Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 6 } },
              {
                "type": "encounter", "id": "pack", "name": "Goblin Pack",
                "members": [{ "character": "rules:goblin", "count": "2", "identified": true }]
              },
              { "type": "event", "id": "fight", "kind": "combat", "encounter": "pack", "combat": "rules:battle" },
              {
                "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "cells": [{ "at": [1, 0], "event": "fight", "once": true }],
                "entries": { "in": { "at": [0, 0], "facing": "east" } }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition encounter = rules.Find(DefinitionTypes.Encounter, "tale:pack", out _)!;
        Definition battle = rules.Find(DefinitionTypes.Combat, "rules:battle", out _)!;

        // Goblin spawns Group 0 (2 Goblins) AND chains partner Imp into Group 1 (2 Imps, row 2)!
        List<Combatant> enemies = Encounters.Spawn(rules, encounter, new DiceRoller(DeterministicRandom.Shared, 11, "spawn"));
        Assert.Equal(4, enemies.Count);
        Assert.Equal(2, enemies.Count(e => e.Group == 0 && e.Creature.Template!.Id == "goblin"));
        Assert.Equal(2, enemies.Count(e => e.Group == 1 && e.Creature.Template!.Id == "imp"));

        List<ModuleDiagnostic> problems = [];
        Character mage = CharacterRules.Create(rules, Character.StampsOf(set), new CreationRequest("Lyra", "rules:mage", null, Attributes: new Dictionary<string, decimal> { ["power"] = 12 }), new DiceRoller(DeterministicRandom.Shared, 5, "lyra"), problems)!;
        Assert.Empty(problems);
        mage.Spells.Add(rules.Find(DefinitionTypes.Spell, "rules:fire_group", out _)!);

        Combatant hero = Combatant.FromCharacter(rules, mage);
        hero.Controller = CombatControlMode.Manual;
        CombatRunner runner = CombatRunner.Create(rules, battle, [new CombatSide("Party", [hero]), new CombatSide("Foes", enemies)], new DiceRoller(DeterministicRandom.Shared, 13, "fight"), encounter);
        CombatObservation obs = runner.Start(10);

        // Verify first_person WorldSpots places front group (row 1) closer to camera (higher Z) than back partner group (row 2).
        Dictionary<string, Vector3> spots = CombatScene.WorldSpotsFor("first_person", obs, null);
        CombatantObservation g0 = obs.Combatants.First(c => c.Side == 1 && c.Group == 0);
        CombatantObservation g1 = obs.Combatants.First(c => c.Side == 1 && c.Group == 1);
        Assert.Equal(1, g0.Row);
        Assert.Equal(2, g1.Row);
        Assert.True(spots[g0.Id].Z > spots[g1.Id].Z);

        // Verify enemy_group action has targetMode "group".
        CombatDecision decision = obs.PendingDecision!;
        CombatActionChoice fireGroup = decision.Actions.Single(a => a.Name == "Fire Group");
        Assert.Equal("group", fireGroup.TargetMode);

        // Mixing targets from Group 0 and Group 1 is refused.
        CombatCommandResult mixed = runner.Submit(new CombatCommand.UseAction(decision.ActorId, fireGroup.Id, [g0.Id, g1.Id]));
        Assert.False(mixed.Accepted);

        // Clicking ONE member of Group 0 hits BOTH members of Group 0 and leaves Group 1 untouched!
        CombatCommandResult cast = runner.Submit(new CombatCommand.UseAction(decision.ActorId, fireGroup.Id, [g0.Id]));
        Assert.True(cast.Accepted);
        Assert.All(cast.Observation.Combatants.Where(c => c.Side == 1 && c.Group == 0), c => Assert.Equal(6m, c.Tracks["hp"]));
        Assert.All(cast.Observation.Combatants.Where(c => c.Side == 1 && c.Group == 1), c => Assert.Equal(6m, c.Tracks["hp"]));
    }

    [Fact]
    public void MidCombatSummoningPersistsAcrossSaveAndWorksOnClassicTacticalGrid()
    {
        using TempModules modules = new();
        modules.Write("tale/module.json", """
            { "format": 1, "id": "tale", "kind": "campaign", "version": "0.1.0", "title": "Summon Tale",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "placeholder-art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("tale/campaign.json", """
            [
              { "type": "campaign", "id": "tale", "name": "Summon Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 6 } },
              {
                "type": "action", "id": "call_skeletons", "name": "Raise Reinforcements",
                "cost": { "action": 1 }, "target": "self",
                "available": "combat.round == 1",
                "score": "50",
                "always": [{ "op": "summon", "character": "classic:skeleton", "count": "2", "chance": "1", "group": "same" }]
              },
              {
                "type": "character", "id": "necromancer", "extends": "classic:skeleton", "name": "Necromancer",
                "vitals": { "tracks": { "hit_points": "8" } },
                "combat": {
                  "actions": [
                    { "action": "call_skeletons" },
                    { "action": "classic:melee_attack", "name": "staff", "damage": "1d4" }
                  ],
                  "xp": 40
                }
              },
              {
                "type": "encounter", "id": "necro_fight", "name": "Necromancer",
                "members": [{ "character": "necromancer", "count": "1" }]
              },
              { "type": "event", "id": "fight", "kind": "combat", "encounter": "necro_fight", "combat": "classic:standard" },
              {
                "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "cells": [{ "at": [1, 0], "event": "fight", "once": true }],
                "entries": { "in": { "at": [0, 0], "facing": "east" } }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root, Path.Combine(RepoRoot, "modules")]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;

        List<ModuleDiagnostic> problems = [];
        Character hero = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Alden", "classic:fighter", "classic:human", Attributes: new Dictionary<string, decimal>
            {
                ["str"] = 18, ["dex"] = 14, ["con"] = 16, ["int"] = 10, ["wis"] = 10, ["cha"] = 10,
            }),
            new DiceRoller(DeterministicRandom.Shared, 21, "alden"),
            problems)!;
        hero.Equipment.Add(ItemCopy.Default(rules.Find(DefinitionTypes.Item, "classic:long_sword", out _)!));

        CampaignState state = CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "tale", out _)!, [hero], 99);
        CampaignRunner runner = new(rules, state) { DefaultCombatControl = CombatControlMode.Manual };
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("east", DeterministicRandom.Shared);

        // Advance until Necromancer takes its Round 1 summon turn (hero ends turn if hero acts first).
        CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        for (int i = 0; i < 4 && obs.Phase == CombatPhase.AwaitingAction && !obs.Combatants.Any(c => c.Summoned); i++)
        {
            obs = runner.Fights.SubmitCombat(new CombatCommand.EndTurn(obs.PendingDecision!.ActorId), DeterministicRandom.Shared).Observation;
        }

        List<CombatantObservation> summoned = obs.Combatants.Where(c => c.Summoned).ToList();
        Assert.Equal(2, summoned.Count);
        Assert.All(summoned, s => Assert.NotNull(s.Position));
        // Multi-creature tactical summon must place every reinforcement on a distinct, unoccupied cell!
        List<Cell> allStandingCells = obs.Combatants
            .Where(c => !c.Defeated && c.Position is not null)
            .Select(c => c.Position!.Value)
            .ToList();
        Assert.Equal(allStandingCells.Count, allStandingCells.Distinct().Count());
        Assert.NotEqual(summoned[0].Position, summoned[1].Position);
        Assert.Contains(obs.Facts, f => f.Kind == "summon");

        // Save mid-combat WITH summoned reinforcements, reload, and verify distinct positions persist before finishing cleanly!
        string midSave = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restored = SaveFile.Read(Encoding.UTF8.GetBytes(midSave), "summon-mid.json", set, saveProblems)!;
        Assert.Empty(saveProblems);

        CampaignRunner resumed = new(rules, restored);
        CombatObservation restoredObs = resumed.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        List<CombatantObservation> restoredSummoned = restoredObs.Combatants.Where(c => c.Summoned).ToList();
        Assert.Equal(2, restoredSummoned.Count);
        Assert.All(restoredSummoned, s => Assert.NotNull(s.Position));
        Assert.NotEqual(restoredSummoned[0].Position, restoredSummoned[1].Position);
        List<Cell> restoredCells = restoredObs.Combatants
            .Where(c => !c.Defeated && c.Position is not null)
            .Select(c => c.Position!.Value)
            .ToList();
        Assert.Equal(restoredCells.Count, restoredCells.Distinct().Count());

        CampaignCombatCommandResult finish = resumed.Fights.SetCombatController(restoredObs.PendingDecision!.ActorId, CombatControlMode.Automatic, DeterministicRandom.Shared);
        Assert.True(finish.Accepted);
        Assert.Equal(CombatPhase.Ended, finish.Observation.Phase);
        Assert.Null(restored.PendingCombat);
    }

    [Fact]
    public void TacticalSummonStopsAtAvailableFreeCellsWithoutOverlappingAndPersistsAcrossReload()
    {
        using TempModules modules = new();
        WriteFormationRuleset(modules);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("rules/tight_grid.json", """
            [
              {
                "type": "combat", "id": "tight_grid", "name": "Tight Grid",
                "track": "hp", "defeated": "self.hp <= 0", "dead": "never",
                "initiative": "self.power", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "round_seconds": 6, "round_limit": 10,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "field": { "width": 3, "height": 1 }
              },
              {
                "type": "action", "id": "call_two", "name": "Call Two",
                "cost": { "action": 1 }, "target": "self",
                "available": "combat.round == 1", "score": "100",
                "always": [{ "op": "summon", "character": "goblin", "count": "2", "chance": "1", "group": "same" }]
              },
              {
                "type": "action", "id": "call_one", "name": "Call One",
                "cost": { "action": 1 }, "target": "self",
                "available": "combat.round == 2", "score": "100",
                "always": [{ "op": "summon", "character": "goblin", "count": "1", "chance": "1", "group": "same" }]
              },
              {
                "type": "character", "id": "tight_caller", "name": "Caller",
                "vitals": { "tracks": { "hp": "20" } },
                "stats": { "power": 20 },
                "combat": {
                  "actions": [
                    { "action": "call_two" },
                    { "action": "call_one" },
                    { "action": "melee", "damage": "1" }
                  ],
                  "xp": 30
                }
              }
            ]
            """);
        modules.Write("tale/module.json", """
            { "format": 1, "id": "tale", "kind": "campaign", "version": "0.1.0", "title": "Tight Summon Tale",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("tale/campaign.json", """
            [
              { "type": "campaign", "id": "tale", "name": "Tight Summon Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 6 } },
              { "type": "encounter", "id": "caller_pack", "name": "Caller", "members": [{ "character": "rules:tight_caller", "count": "1" }] },
              {
                "type": "event", "id": "fight", "kind": "combat", "encounter": "caller_pack", "combat": "rules:tight_grid",
                "party_start": [0, 0], "enemies_start": [2, 0]
              },
              {
                "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "cells": [{ "at": [1, 0], "event": "fight", "once": true }],
                "entries": { "in": { "at": [0, 0], "facing": "east" } }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;

        List<ModuleDiagnostic> problems = [];
        Character hero = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Alden", "rules:fighter", null, Attributes: new Dictionary<string, decimal> { ["power"] = 10 }),
            new DiceRoller(DeterministicRandom.Shared, 1, "alden"),
            problems)!;
        Assert.Empty(problems);
        hero.Tracks["hp"].Current = 50;
        hero.Tracks["hp"].Max = 50;

        CampaignState state = CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "tale", out _)!, [hero], 17);
        CampaignRunner runner = new(rules, state) { DefaultCombatControl = CombatControlMode.Manual };
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("east", DeterministicRandom.Shared);

        // Round 1: Caller acts first (power 20 > 10) and tries count=2 on a 3x1 grid with only 1 free cell ([1,0]).
        CombatObservation obs1 = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Equal(CombatPhase.AwaitingAction, obs1.Phase);
        List<CombatantObservation> r1Summoned = obs1.Combatants.Where(c => c.Summoned).ToList();
        Assert.Single(r1Summoned);
        Assert.Equal(new Cell(1, 0), r1Summoned[0].Position);
        SummonFact r1Fact = Assert.Single(obs1.Facts.OfType<SummonFact>());
        Assert.Equal(1, r1Fact.Count);
        List<Cell> r1Cells = obs1.Combatants.Where(c => !c.Defeated && c.Position is not null).Select(c => c.Position!.Value).ToList();
        Assert.Equal(3, r1Cells.Count);
        Assert.Equal(3, r1Cells.Distinct().Count());

        // End hero's Round 1 turn -> Round 2 Caller tries count=1 on the now completely full 3-cell grid!
        CombatObservation obs2 = runner.Fights.SubmitCombat(new CombatCommand.EndTurn(obs1.PendingDecision!.ActorId), DeterministicRandom.Shared).Observation;
        Assert.Equal(CombatPhase.AwaitingAction, obs2.Phase);
        List<CombatantObservation> r2Summoned = obs2.Combatants.Where(c => c.Summoned).ToList();
        Assert.Single(r2Summoned);
        List<SummonFact> summonFacts = obs2.Facts.OfType<SummonFact>().ToList();
        Assert.Equal(2, summonFacts.Count);
        Assert.Equal(0, summonFacts[1].Count);
        List<Cell> r2Cells = obs2.Combatants.Where(c => !c.Defeated && c.Position is not null).Select(c => c.Position!.Value).ToList();
        Assert.Equal(3, r2Cells.Count);
        Assert.Equal(3, r2Cells.Distinct().Count());

        // Save mid-combat and reload: still exactly 3 combatants on 3 distinct cells, zero overlaps!
        string midSave = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restored = SaveFile.Read(Encoding.UTF8.GetBytes(midSave), "tight-summon.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        CampaignRunner resumed = new(rules, restored);
        CombatObservation restoredObs = resumed.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Single(restoredObs.Combatants, c => c.Summoned);
        List<Cell> restoredCells = restoredObs.Combatants.Where(c => !c.Defeated && c.Position is not null).Select(c => c.Position!.Value).ToList();
        Assert.Equal(3, restoredCells.Count);
        Assert.Equal(3, restoredCells.Distinct().Count());
    }

    [Fact]
    public void UnknownEnemiesStayMaskedUntilIdentifyEnemiesRevealsThem()
    {
        using TempModules modules = new();
        WriteFormationRuleset(modules);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("tale/module.json", """
            { "format": 1, "id": "tale", "kind": "campaign", "version": "0.1.0", "title": "Unknown Tale",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("rules/shaman.json", """
            [
              {
                "type": "condition", "id": "warded", "name": "Warded",
                "modifiers": []
              },
              {
                "type": "action", "id": "self_ward", "name": "Dark Ward",
                "cost": { "action": 1 }, "target": "self",
                "always": [{ "op": "apply_condition", "condition": "warded", "rounds": "1", "to": "self" }]
              },
              {
                "type": "spell", "id": "cast_ward", "name": "Shadow Ward",
                "lists": { "mage": 1 }, "cost": { "mp": "1" },
                "range": "Self", "duration": "1 round", "area": "Self", "casting_time": "1 action",
                "description": "Applies a 1-round ward.",
                "effect": { "action": "self_ward" }
              },
              {
                "type": "character", "id": "shaman", "name": "Goblin Shaman", "unknown_name": "Hooded Figure",
                "vitals": { "tracks": { "hp": "12", "mp": "1" } },
                "combat": { "spells": [{ "spell": "cast_ward" }], "actions": [{ "action": "melee", "damage": "1" }], "xp": 40 }
              }
            ]
            """);
        modules.Write("tale/campaign.json", """
            [
              { "type": "campaign", "id": "tale", "name": "Unknown Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 6 } },
              {
                "type": "encounter", "id": "ambush", "name": "Unseen Ambush",
                "members": [
                  { "character": "rules:goblin", "count": "1" },
                  { "character": "rules:shaman", "count": "1" }
                ]
              },
              { "type": "event", "id": "fight", "kind": "combat", "encounter": "ambush", "combat": "rules:battle" },
              {
                "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "cells": [{ "at": [1, 0], "event": "fight", "once": true }],
                "entries": { "in": { "at": [0, 0], "facing": "east" } }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;

        List<ModuleDiagnostic> problems = [];
        Character mage = CharacterRules.Create(rules, Character.StampsOf(set), new CreationRequest("Orion", "rules:mage", null, Attributes: new Dictionary<string, decimal> { ["power"] = 12 }), new DiceRoller(DeterministicRandom.Shared, 7, "orion"), problems)!;
        Assert.Empty(problems);
        mage.Tracks["hp"].Current = 50;
        mage.Tracks["hp"].Max = 50;
        mage.Spells.Add(rules.Find(DefinitionTypes.Spell, "rules:reveal_all", out _)!);

        CampaignState state = CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "tale", out _)!, [mage], 15);
        CampaignRunner runner = new(rules, state) { DefaultCombatControl = CombatControlMode.Manual };
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("east", DeterministicRandom.Shared);

        CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        List<CombatantObservation> foes = obs.Combatants.Where(c => c.Side == 1).ToList();
        Assert.Equal(4, foes.Count);
        Assert.All(foes, f => Assert.False(f.Identified));
        Assert.Contains(foes, f => f.Name.StartsWith("Small Humanoid", StringComparison.Ordinal));
        Assert.Contains(foes, f => f.Name.StartsWith("Small Shadow", StringComparison.Ordinal));
        Assert.Contains(foes, f => f.Name.StartsWith("Hooded Figure", StringComparison.Ordinal));

        // Pass two full rounds BEFORE identifying so the unidentified Goblin Shaman casts its mp-cost spell (SpentFact)
        // and its 1-round Warded condition expires (ConditionFact). True names MUST NOT leak in ANY transcript fact!
        for (int round = 0; round < 2 && obs.PendingDecision is CombatDecision waitDec; round++)
        {
            CombatActionChoice wait = waitDec.Actions.Single(a => a.Name == "Wait");
            obs = runner.Fights.SubmitCombat(new CombatCommand.UseAction(waitDec.ActorId, wait.Id, [waitDec.ActorId]), DeterministicRandom.Shared).Observation;
        }

        Assert.Contains(obs.Facts.OfType<SpentFact>(), f => f.Who.StartsWith("Hooded Figure", StringComparison.Ordinal));
        Assert.Contains(obs.Facts.OfType<ConditionFact>(), f => f.Who.StartsWith("Hooded Figure", StringComparison.Ordinal) && !f.Applied && f.Condition == "Warded");
        Assert.DoesNotContain(obs.Facts, f => f.Describe().Contains("Goblin", StringComparison.Ordinal));
        Assert.DoesNotContain(obs.Facts, f => f.Describe().Contains("Shaman", StringComparison.Ordinal));
        Assert.DoesNotContain(obs.Facts, f => f.Describe().Contains("Imp", StringComparison.Ordinal));

        // Cast Reveal All (identify_enemies scope: all) and verify all enemy groups reveal their true names.
        CombatDecision decision = obs.PendingDecision!;
        CombatActionChoice reveal = decision.Actions.Single(a => a.Name == "Reveal All");
        CombatCommandResult revealed = runner.Fights.SubmitCombat(new CombatCommand.UseAction(decision.ActorId, reveal.Id, [decision.ActorId]), DeterministicRandom.Shared).ToCombatResult();
        Assert.True(revealed.Accepted);
        Assert.All(revealed.Observation.Combatants.Where(c => c.Side == 1), f => Assert.True(f.Identified));
        Assert.Contains(revealed.Observation.Combatants, c => c.Name.StartsWith("Goblin", StringComparison.Ordinal));
        Assert.Contains(revealed.Observation.Combatants, c => c.Name.StartsWith("Goblin Shaman", StringComparison.Ordinal));
        Assert.Contains(revealed.Observation.Combatants, c => c.Name.StartsWith("Imp", StringComparison.Ordinal));
        Assert.Contains(revealed.Observation.Facts, f => f.Kind == "identify_enemies");

        // Save/reload preserves identified state.
        string saveJson = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState loaded = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "id-save.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        CampaignRunner resumed = new(rules, loaded);
        Assert.All(resumed.Fights.ObserveCombat(DeterministicRandom.Shared)!.Combatants.Where(c => c.Side == 1), f => Assert.True(f.Identified));
    }

    [Fact]
    public void JrpgSideViewFormationRowsAndValidationRejectBadDefinitions()
    {
        using TempModules modules = new();
        // Second ruleset shape: jrpg-rules side_view on boards of width 2.
        modules.Write("jrpg-ext/module.json", """
            { "format": 1, "id": "jrpg-ext", "kind": "campaign", "version": "0.1.0", "title": "JRPG Rows",
              "requires": [{ "id": "jrpg-rules", "version": "^0.1.0" }, { "id": "placeholder-art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("jrpg-ext/campaign.json", """
            [
              { "type": "campaign", "id": "jrpg_ext", "name": "JRPG Rows", "start": { "area": "road", "entry": "in" }, "party": { "min": 1, "max": 4 } },
              { "type": "combat", "id": "row_battle", "extends": "jrpg-rules:side_battle", "name": "Row Side Battle", "board_width": 2 },
              {
                "type": "encounter", "id": "slimes", "name": "Slimes",
                "members": [{ "character": "jrpg-rules:crystal_slime", "count": "2" }]
              },
              { "type": "event", "id": "fight", "kind": "combat", "encounter": "slimes", "combat": "row_battle" },
              {
                "type": "area", "id": "road", "name": "Road",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "cells": [{ "at": [1, 0], "event": "fight", "once": true }],
                "entries": { "in": { "at": [0, 0], "facing": "east" } }
              }
            ]
            """);

        ModuleSet jrpgSet = ModuleLoader.Load(Path.Combine(modules.Root, "jrpg-ext"), [modules.Root, Path.Combine(RepoRoot, "modules")]);
        Assert.Empty(jrpgSet.Diagnostics);
        RuleSet jrpgRules = jrpgSet.Rules!;

        List<ModuleDiagnostic> problems = [];
        Character p1 = CharacterRules.Create(jrpgRules, Character.StampsOf(jrpgSet), new CreationRequest("Kira", "jrpg-rules:blade", null), new DiceRoller(DeterministicRandom.Shared, 1, "p1"), problems)!;
        Character p2 = CharacterRules.Create(jrpgRules, Character.StampsOf(jrpgSet), new CreationRequest("Taro", "jrpg-rules:blade", null), new DiceRoller(DeterministicRandom.Shared, 2, "p2"), problems)!;
        Character p3 = CharacterRules.Create(jrpgRules, Character.StampsOf(jrpgSet), new CreationRequest("Sora", "jrpg-rules:black_mage", null), new DiceRoller(DeterministicRandom.Shared, 3, "p3"), problems)!;
        Assert.Empty(problems);
        p1.Equipment.Add(ItemCopy.Default(jrpgRules.Find(DefinitionTypes.Item, "jrpg-rules:crystal_blade", out _)!));
        p2.Equipment.Add(ItemCopy.Default(jrpgRules.Find(DefinitionTypes.Item, "jrpg-rules:crystal_blade", out _)!));
        p3.Spells.Add(jrpgRules.Find(DefinitionTypes.Spell, "jrpg-rules:flare", out _)!);
        CampaignState state = CampaignRunner.NewState(jrpgRules, jrpgRules.Find(DefinitionTypes.Campaign, "jrpg-ext:jrpg_ext", out _)!, [p1, p2, p3], 17);
        CampaignRunner runner = new(jrpgRules, state) { DefaultCombatControl = CombatControlMode.Manual };
        runner.Begin(DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> moveFacts = runner.Execute("east", DeterministicRandom.Shared);
        Assert.NotNull(state.PendingCombat);

        CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        CombatantObservation frontHero = obs.Combatants.Single(c => c.Name == "Kira");
        CombatantObservation backHero = obs.Combatants.Single(c => c.Name == "Sora");
        Assert.Equal(1, frontHero.Row);
        Assert.Equal(2, backHero.Row);

        // In side_view, party stands on the right (+X), so back row (row 2) stands further right than front row (row 1).
        Dictionary<string, Vector3> spots = CombatScene.WorldSpotsFor("side_view", obs, null);
        Assert.True(spots[backHero.Id].X > spots[frontHero.Id].X);

        // Validation diagnostics for invalid board_width, partner chance, encounter row/group, summon row.
        WriteFormationRuleset(modules);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("bad/module.json", """
            { "format": 1, "id": "bad", "kind": "campaign", "version": "0.1.0", "title": "Bad Formation",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("bad/campaign.json", """
            [
              { "type": "campaign", "id": "bad", "name": "Bad", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 1 } },
              {
                "type": "combat", "id": "bad_combat", "name": "Bad", "board_width": 0,
                "initiative": "1", "initiative_by": "side", "initiative_order": "highest-first", "initiative_each": "round",
                "round_seconds": 6, "budget": [{ "id": "action", "per_turn": 1 }], "track": "rules:hp", "defeated": "self.hp <= 0", "dead": "never"
              },
              {
                "type": "character", "id": "bad_partner", "name": "Bad Partner",
                "vitals": { "tracks": { "hp": "4" } },
                "combat": {
                  "actions": [{ "action": "rules:wait" }],
                  "partner": { "character": "rules:imp", "count": "1", "chance": 1.5, "row": 0 },
                  "xp": 1
                }
              },
              {
                "type": "encounter", "id": "bad_enc", "name": "Bad Enc",
                "members": [{ "character": "rules:imp", "count": "1", "group": -1, "chance": 1.5, "row": 0 }]
              },
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } }
            ]
            """);

        ModuleSet badSet = ModuleLoader.Load(Path.Combine(modules.Root, "bad"), [modules.Root]);
        Assert.Contains(badSet.Diagnostics, d => d.JsonPath?.EndsWith(".board_width", StringComparison.Ordinal) == true);
        Assert.Contains(badSet.Diagnostics, d => d.JsonPath?.EndsWith(".partner.chance", StringComparison.Ordinal) == true);
        Assert.Contains(badSet.Diagnostics, d => d.JsonPath?.EndsWith(".partner.row", StringComparison.Ordinal) == true);
        Assert.Contains(badSet.Diagnostics, d => d.JsonPath?.EndsWith(".members[0].group", StringComparison.Ordinal) == true);
        Assert.Contains(badSet.Diagnostics, d => d.JsonPath?.EndsWith(".members[0].chance", StringComparison.Ordinal) == true);
        Assert.Contains(badSet.Diagnostics, d => d.JsonPath?.EndsWith(".members[0].row", StringComparison.Ordinal) == true);

        modules.Write("bad-summon/module.json", """
            { "format": 1, "id": "bad-summon", "kind": "campaign", "version": "0.1.0", "title": "Bad Summon",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("bad-summon/campaign.json", """
            [
              { "type": "campaign", "id": "bad_summon_camp", "name": "Bad", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 1 } },
              {
                "type": "action", "id": "bad_summon", "name": "Bad Summon", "cost": { "action": 1 }, "target": "self",
                "always": [{ "op": "summon", "character": "rules:imp", "row": 0 }]
              },
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } }
            ]
            """);
        ModuleSet badSummon = ModuleLoader.Load(Path.Combine(modules.Root, "bad-summon"), [modules.Root]);
        Assert.Contains(badSummon.Diagnostics, d => d.JsonPath?.EndsWith(".always[0].row", StringComparison.Ordinal) == true);

        // A cast blow aims at one enemy: anything else is refused where it is written.
        modules.Write("bad-cast/module.json", """
            { "format": 1, "id": "bad-cast", "kind": "campaign", "version": "0.1.0", "title": "Bad Cast",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("bad-cast/campaign.json", """
            [
              { "type": "campaign", "id": "bad_cast_camp", "name": "Bad", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 1 } },
              {
                "type": "action", "id": "bad_cast", "name": "Bad Cast", "cost": { "action": 1 }, "target": "all_enemies", "cast": true,
                "always": [{ "op": "damage", "amount": "1" }]
              },
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } }
            ]
            """);
        ModuleSet badCast = ModuleLoader.Load(Path.Combine(modules.Root, "bad-cast"), [modules.Root]);
        Assert.Contains(badCast.Diagnostics, d => d.Rule == "action.cast" && d.JsonPath == "$[1].cast");
    }
}

file static class CombatTestExtensions
{
    public static CombatCommandResult ToCombatResult(this CampaignCombatCommandResult result) =>
        new(result.Accepted, result.Reason, result.Observation);
}
