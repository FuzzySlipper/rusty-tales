using System.Text;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using Xunit;

namespace RustyTales.Tests;

public sealed class StructuralMutationAndRosterTests
{
    private static Character ReadCharacter(string json, ModuleSet set)
    {
        List<ModuleDiagnostic> problems = [];
        using JsonDocument doc = JsonDocument.Parse(json);
        Character? read = CharacterFile.Read(doc.RootElement, "char.json", "$", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(read);
        return read!;
    }

    private static CampaignState ReadSave(string json, ModuleSet set)
    {
        List<ModuleDiagnostic> problems = [];
        CampaignState? read = SaveFile.Read(Encoding.UTF8.GetBytes(json), "save.json", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(read);
        return read!;
    }

    private static Character StartingMember(RuleSet rules, Definition campaign, string name)
    {
        CampaignState temp = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 1);
        return temp.Party.Concat(temp.Roster).First(c => c.Name == name);
    }
    private static string WriteFixtureRuleset(TempModules modules)
    {
        modules.Write("art/module.json", """
        {
          "format": 1,
          "id": "art",
          "version": "0.1.0",
          "kind": "assets",
          "title": "Fixture Art",
          "provenance": "Test fixture.",
          "requires": []
        }
        """);
        modules.Write("rules/module.json", """
        {
          "format": 1,
          "id": "rules",
          "version": "0.1.0",
          "kind": "ruleset",
          "title": "Mutation Fixture Rules",
          "provenance": "Test fixture.",
          "requires": []
        }
        """);
        modules.Write("rules/stats.json", """
        [
          { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
          { "type": "attribute", "id": "vit", "name": "Vitality", "min": 3, "max": 18, "default": 10 },
          { "type": "attribute", "id": "iq", "name": "Intelligence", "min": 3, "max": 18, "default": 10 },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
          { "type": "track", "id": "hit_points", "name": "Hit points", "from_levels": true, "min": 0 },
          { "type": "track", "id": "mp", "name": "Magic points", "max": "10", "min": 0 },
          { "type": "derived", "id": "ac", "name": "Armour class", "value": "10", "show_on_sheet": true },
          {
            "type": "advancement",
            "id": "standard",
            "name": "Standard",
            "experience": "class",
            "training": { "cost": "self.level * 10", "currency": "gold", "days": "1" },
            "reclass": {
              "keep_hp": true,
              "keep_spells": true,
              "age_years": "4",
              "cost": "100",
              "currency": "gold"
            }
          },
          {
            "type": "character-creation",
            "id": "standard",
            "name": "Standard",
            "attributes": ["str", "vit", "iq"],
            "attribute_roll": "3d6",
            "default": true
          },
          { "type": "race", "id": "human", "name": "Human" }
        ]
        """);
        modules.Write("rules/combat.json", """
        [
          {
            "type": "condition",
            "id": "dead",
            "name": "Dead",
            "prevents_actions": true,
            "modifiers": []
          },
          {
            "type": "condition",
            "id": "ashes",
            "name": "Ashes",
            "prevents_actions": true,
            "modifiers": []
          },
          {
            "type": "condition",
            "id": "lost",
            "name": "Lost",
            "prevents_actions": true,
            "modifiers": []
          },
          {
            "type": "check",
            "id": "hit",
            "name": "Attack",
            "roll": "1d20",
            "target": "1",
            "succeeds": "at-least"
          },
          {
            "type": "check",
            "id": "resurrect_check",
            "name": "Resurrection",
            "roll": "1d100",
            "target": "self.vit * 5",
            "succeeds": "at-most"
          },
          {
            "type": "action",
            "id": "strike",
            "name": "Strike",
            "cost": { "action": 1 },
            "target": "enemy",
            "parameters": ["damage"],
            "check": "hit",
            "outcomes": {
              "success": [{ "op": "damage", "amount": "use.damage" }]
            }
          },
          {
            "type": "action",
            "id": "drain_touch",
            "name": "Drain touch",
            "cost": { "action": 1 },
            "target": "enemy",
            "always": [
              { "op": "damage", "amount": "1" },
              { "op": "alter_level", "amount": "-1" },
              { "op": "alter_stat", "stat": "vit", "amount": "-2" },
              { "op": "alter_stat", "stat": "age", "amount": "3" },
              { "op": "alter_stat", "stat": "ac", "amount": "-1" }
            ]
          },
          {
            "type": "action",
            "id": "spell_bolt",
            "name": "Spell bolt",
            "cost": { "action": 1 },
            "target": "enemy",
            "parameters": ["damage"],
            "always": [{ "op": "damage", "amount": "use.damage" }]
          },
          {
            "type": "combat",
            "id": "standard",
            "name": "Standard",
            "track": "hit_points",
            "defeated": "self.hit_points <= 0 or self.condition.dead",
            "initiative": "10",
            "initiative_by": "creature",
            "initiative_order": "highest-first",
            "initiative_each": "combat",
            "round_seconds": 6,
            "budget": [{ "id": "action", "per_turn": 1 }],
            "round_limit": 20
          }
        ]
        """);
        modules.Write("rules/classes.json", """
        [
          {
            "type": "item",
            "id": "wand_oak",
            "name": "Oak wand",
            "kind": "wand",
            "cost": 10,
            "currency": "gold",
            "weight": 1
          },
          {
            "type": "item",
            "id": "cursed_wand",
            "name": "Cursed wand",
            "kind": "wand",
            "cost": 10,
            "currency": "gold",
            "weight": 1,
            "cursed": true
          },
          {
            "type": "spell",
            "id": "spark",
            "name": "Spark",
            "lists": { "mage": 1 },
            "range": "Short",
            "duration": "Instant",
            "area": "1 foe",
            "casting_time": "1 action",
            "cost": { "mp": "2" },
            "effect": { "action": "spell_bolt", "damage": "1d6" },
            "description": "A bolt of sparks."
          },
          {
            "type": "spell",
            "id": "kandi",
            "name": "Kandi",
            "lists": { "priest": 1 },
            "range": "Dungeon",
            "duration": "Instant",
            "area": "Dungeon",
            "casting_time": "1 action",
            "cost": { "mp": "2" },
            "field": {
              "target": "none",
              "locate_stranded": true,
              "text": "You sense the echoes of fallen companions."
            },
            "description": "Locates stranded party members."
          },
          {
            "type": "class",
            "id": "fighter",
            "name": "Fighter",
            "requirements": { "str": 12 },
            "equipment": "item.kind != 'wand'",
            "levels": [
              { "xp": 0, "hp": "10" },
              { "xp": 1000, "hp": "10" },
              { "xp": 2500, "hp": "10" }
            ],
            "actions": [{ "action": "strike", "damage": "20" }]
          },
          {
            "type": "class",
            "id": "mage",
            "name": "Mage",
            "requirements": { "iq": 11 },
            "levels": [
              { "xp": 0, "hp": "4" },
              { "xp": 1000, "hp": "4" },
              { "xp": 2500, "hp": "4" }
            ],
            "actions": [{ "action": "strike", "damage": "2" }]
          },
          {
            "type": "class",
            "id": "priest",
            "name": "Priest",
            "levels": [
              { "xp": 0, "hp": "8" },
              { "xp": 1000, "hp": "8" },
              { "xp": 2500, "hp": "8" }
            ],
            "actions": [{ "action": "strike", "damage": "12" }]
          },
          {
            "type": "monster",
            "id": "wight",
            "name": "Wight",
            "xp": 200,
            "tracks": { "hit_points": "30" },
            "actions": [{ "action": "drain_touch" }]
          },
          {
            "type": "monster",
            "id": "dragon",
            "name": "Elder Wyrm",
            "xp": 500,
            "tracks": { "hit_points": "100" },
            "actions": [{ "action": "strike", "damage": "50" }]
          }
        ]
        """);
        return Path.Combine(modules.Root, "rules");
    }

    private static string WriteFixtureCampaign(TempModules modules)
    {
        WriteFixtureRuleset(modules);
        modules.Write("tale/module.json", """
        {
          "format": 1,
          "id": "tale",
          "version": "0.1.0",
          "kind": "campaign",
          "title": "Mutation & Rescue Tale",
          "provenance": "Test fixture.",
          "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }]
        }
        """);
        modules.Write("tale/npcs.json", """
        [
          {
            "type": "npc",
            "id": "hero",
            "character": {
              "name": "Alden",
              "race": "rules:human",
              "creation": "rules:standard",
              "age": 20,
              "levels": [
                { "class": "rules:fighter", "gain": 10 },
                { "class": "rules:fighter", "gain": 10 },
                { "class": "rules:fighter", "gain": 10 }
              ],
              "experience": 2600,
              "attributes": { "str": 15, "vit": 14, "iq": 12 },
              "tracks": { "hit_points": { "current": 30, "max": 30 }, "mp": { "current": 10 } },
              "balances": { "gold": 500 },
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "npc",
            "id": "scholar",
            "character": {
              "name": "Mira",
              "race": "rules:human",
              "creation": "rules:standard",
              "age": 22,
              "levels": [
                { "class": "rules:mage", "gain": 6 },
                { "class": "rules:mage", "gain": 5 },
                { "class": "rules:mage", "gain": 5 }
              ],
              "experience": 2500,
              "attributes": { "str": 13, "vit": 12, "iq": 16 },
              "tracks": { "hit_points": { "current": 16, "max": 16 }, "mp": { "current": 10 } },
              "balances": { "gold": 250 },
              "equipment": ["rules:wand_oak"],
              "spells": ["rules:spark"],
              "conditions": []
            }
          },
          {
            "type": "npc",
            "id": "scout",
            "character": {
              "name": "Pip",
              "race": "rules:human",
              "creation": "rules:standard",
              "levels": [{ "class": "rules:mage", "gain": 4 }],
              "experience": 0,
              "attributes": { "str": 8, "vit": 8, "iq": 12 },
              "tracks": { "hit_points": { "current": 4, "max": 4 }, "mp": { "current": 10 } },
              "balances": { "gold": 50 },
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "npc",
            "id": "rescuer",
            "character": {
              "name": "Bryn",
              "race": "rules:human",
              "creation": "rules:standard",
              "levels": [
                { "class": "rules:priest", "gain": 8 },
                { "class": "rules:priest", "gain": 8 }
              ],
              "experience": 1000,
              "attributes": { "str": 14, "vit": 16, "iq": 12 },
              "tracks": { "hit_points": { "current": 16, "max": 16 }, "mp": { "current": 10 } },
              "balances": { "gold": 200 },
              "equipment": [],
              "spells": ["rules:kandi"],
              "conditions": []
            }
          }
        ]
        """);
        modules.Write("tale/world.json", """
        [
          {
            "type": "encounter",
            "id": "wight_fight",
            "name": "Crypt Wight",
            "monsters": [{ "monster": "rules:wight", "count": "1" }]
          },
          {
            "type": "encounter",
            "id": "dragon_fight",
            "name": "Elder Wyrm",
            "monsters": [{ "monster": "rules:dragon", "count": "1" }]
          },
          {
            "type": "event",
            "id": "tavern",
            "kind": "tavern",
            "text": "Welcome to Gilgamesh's Tavern.",
            "currency": "rules:gold"
          },
          {
            "type": "event",
            "id": "trainer",
            "kind": "training",
            "text": "Training Grounds."
          },
          {
            "type": "event",
            "id": "temple",
            "kind": "temple",
            "text": "Temple of Cant.",
            "services": [
              {
                "label": "Resurrect Dead",
                "cost": "100",
                "currency": "rules:gold",
                "operations": [
                  {
                    "op": "if",
                    "when": "self.condition.dead",
                    "then": [
                      {
                        "op": "check",
                        "check": "rules:resurrect_check",
                        "by": "self",
                        "outcomes": {
                          "success": [
                            { "op": "remove_condition", "condition": "rules:dead" },
                            { "op": "heal", "track": "rules:hit_points", "amount": "1" },
                            { "op": "alter_stat", "stat": "vit", "amount": "-1", "to": "self" }
                          ],
                          "failure": [
                            { "op": "remove_condition", "condition": "rules:dead" },
                            { "op": "apply_condition", "condition": "rules:ashes", "to": "self" },
                            { "op": "alter_stat", "stat": "vit", "amount": "-1", "to": "self" }
                          ]
                        }
                      }
                    ]
                  }
                ]
              },
              {
                "label": "Restore Ashes",
                "cost": "200",
                "currency": "rules:gold",
                "operations": [
                  {
                    "op": "if",
                    "when": "self.condition.ashes",
                    "then": [
                      {
                        "op": "check",
                        "check": "rules:resurrect_check",
                        "by": "self",
                        "outcomes": {
                          "success": [
                            { "op": "remove_condition", "condition": "rules:ashes" },
                            { "op": "heal", "track": "rules:hit_points", "amount": "self.max_hit_points" },
                            { "op": "alter_stat", "stat": "vit", "amount": "-1", "to": "self" }
                          ],
                          "failure": [
                            { "op": "remove_condition", "condition": "rules:ashes" },
                            { "op": "apply_condition", "condition": "rules:lost", "to": "self" },
                            { "op": "alter_stat", "stat": "vit", "amount": "-1", "to": "self" }
                          ]
                        }
                      }
                    ]
                  }
                ]
              }
            ]
          },
          {
            "type": "event",
            "id": "wight_event",
            "kind": "combat",
            "encounter": "wight_fight"
          },
          {
            "type": "event",
            "id": "dragon_event",
            "kind": "combat",
            "encounter": "dragon_fight"
          },
          {
            "type": "area",
            "id": "town",
            "name": "Castle Town",
            "map": [
              "+--+--+",
              "|     |",
              "+--+--+"
            ],
            "cells": [
              { "at": [1, 0], "event": "tavern" }
            ],
            "entries": {
              "square": { "at": [0, 0], "facing": "east" }
            }
          },
          {
            "type": "area",
            "id": "maze",
            "name": "Dungeon Level 1",
            "map": [
              "+--+--+",
              "|     |",
              "+--+--+"
            ],
            "cells": [
              { "at": [1, 0], "event": "dragon_event", "once": true }
            ],
            "entries": {
              "stairs": { "at": [0, 0], "facing": "east" }
            }
          },
          {
            "type": "campaign",
            "id": "tale",
            "name": "Mutation & Rescue Tale",
            "start": { "area": "town", "entry": "square" },
            "party": { "min": 1, "max": 4 },
            "starting_party": ["hero", "scholar"],
            "starting_roster": ["scout", "rescuer"],
            "wipe": {
              "area": "town",
              "entry": "square",
              "event": "tavern",
              "text": "The party falls in the maze. Word reaches the tavern."
            }
          }
        ]
        """);
        return Path.Combine(modules.Root, "tale");
    }

    [Fact]
    public void AlterStatAndAlterLevelWorkInCombatAndPersistAcrossMidCombatSave()
    {
        using TempModules modules = new();
        string campaignDir = WriteFixtureCampaign(modules);
        ModuleSet set = ModuleLoader.Load(campaignDir, [modules.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.Message)));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.Find(DefinitionTypes.Campaign, "tale:tale", out _)!;

        // Put Alden alone at level 3 (30 HP, vit 14, age 20, XP 2600) against the level-draining Wight.
        Character alden = StartingMember(rules, campaign, "Alden");
        CampaignState state = CampaignRunner.NewState(rules, campaign, [alden], 7);
        CampaignRunner runner = new(rules, state) { DefaultCombatControl = CombatControlMode.Manual };
        Definition wightEvent = rules.Find(DefinitionTypes.Event, "tale:wight_event", out _)!;

        // Trigger the fight; Wight acts with higher or lower initiative; run manual rounds until Wight drains Alden at least once,
        // save mid-combat, reload, and finish the fight.
        runner.RunEvent(wightEvent, DeterministicRandom.Shared);
        Assert.NotNull(state.PendingCombat);

        bool savedMidCombat = false;
        CampaignRunner activeRunner = runner;
        CampaignState activeState = state;
        for (int step = 0; step < 12 && activeState.PendingCombat is not null; step++)
        {
            CombatObservation? obs = activeRunner.ObserveCombat(DeterministicRandom.Shared);
            if (obs is null || obs.Phase == CombatPhase.Ended)
            {
                break;
            }

            if (obs.PendingDecision is CombatDecision decision)
            {
                CombatActionChoice strike = decision.Actions.First();
                CombatTargetChoice target = strike.Targets.First();
                activeRunner.SubmitCombat(new CombatCommand.UseAction(decision.ActorId, strike.Id, [target.Id]), DeterministicRandom.Shared);
            }

            if (!savedMidCombat && activeState.PendingCombat is not null && activeState.PendingCombat.Continuation.Combatants.Any(c => c.PendingLevelDelta < 0))
            {
                string saveJson = SaveFile.ToJson(activeState, set);
                activeState = ReadSave(saveJson, set);
                activeRunner = new CampaignRunner(rules, activeState) { DefaultCombatControl = CombatControlMode.Manual };
                savedMidCombat = true;
            }
        }

        Assert.Null(activeState.PendingCombat);
        Character after = activeState.Party[0];
        Assert.True(after.Level < 3, $"Expected level drain below 3, got {after.Level}");
        Assert.Equal(after.Level, after.Levels.Count);
        Assert.True(after.Attributes["vit"] < 14, $"Expected vit drained below 14, got {after.Attributes["vit"]}");
        Assert.True(after.Age > 20, $"Expected age increased above 20, got {after.Age}");
        Assert.True(after.StatBonuses.GetValueOrDefault("ac") < 0, "Expected derived stat AC lowered by alter_stat.");
        Assert.True(after.Tracks["hit_points"].Max < 30, $"Expected max HP lowered below 30, got {after.Tracks["hit_points"].Max}");
        Assert.True(after.Experience <= 1200, $"Expected XP lowered to drained level floor (+200 wight XP), got {after.Experience}");

        // CharacterFile and SaveFile must both round-trip cleanly with zero diagnostics!
        Character reread = ReadCharacter(CharacterFile.ToJson(after), set);
        Assert.Equal(after.Age, reread.Age);
        Assert.Equal(after.Level, reread.Level);
        Assert.Equal(after.Attributes["vit"], reread.Attributes["vit"]);
        Assert.Equal(after.Age, new Evaluator(rules, null).Stat(reread.ToCreature(), "age").Number);
    }

    [Fact]
    public void TempleBranchingResurrectionEscalatesDeadToAshesToLostAndSucceedsWithHighVitality()
    {
        using TempModules modules = new();
        string campaignDir = WriteFixtureCampaign(modules);
        ModuleSet set = ModuleLoader.Load(campaignDir, [modules.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.Message)));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.Find(DefinitionTypes.Campaign, "tale:tale", out _)!;
        Definition temple = rules.Find(DefinitionTypes.Event, "tale:temple", out _)!;
        Definition dead = rules.Find(DefinitionTypes.Condition, "rules:dead", out _)!;
        Definition ashes = rules.Find(DefinitionTypes.Condition, "rules:ashes", out _)!;
        Definition lost = rules.Find(DefinitionTypes.Condition, "rules:lost", out _)!;

        // Low-vitality character (vit 4 -> 20% chance) fails resurrection: Dead -> Ashes -> Lost, losing 1 vit each attempt (clamped at min 3).
        bool escalatedToAshes = false;
        bool escalatedToLost = false;
        for (ulong seed = 1; seed <= 50 && !escalatedToLost; seed++)
        {
            Character c = StartingMember(rules, campaign, "Alden");
            c.Attributes["vit"] = 4;
            c.Tracks["hit_points"].Current = 0;
            c.Conditions.Add(dead);
            CampaignState s = CampaignRunner.NewState(rules, campaign, [c], seed);
            CampaignRunner r = new(rules, s);
            r.RunEvent(temple, DeterministicRandom.Shared);
            List<PlayFact> first = r.Execute("serve 1 1", DeterministicRandom.Shared);
            if (c.Conditions.Contains(ashes) && !c.Conditions.Contains(dead))
            {
                escalatedToAshes = true;
                Assert.Equal(3, c.Attributes["vit"]); // 4 - 1 = 3 (min)
                Assert.Contains(first, f => f is SceneCheckFact);
                Assert.Contains(first, f => f is SceneStatAlteredFact { Stat: "vit", Delta: -1 });
                List<PlayFact> second = r.Execute("serve 2 1", DeterministicRandom.Shared);
                if (c.Conditions.Contains(lost) && !c.Conditions.Contains(ashes))
                {
                    escalatedToLost = true;
                    Assert.Equal(3, c.Attributes["vit"]); // clamped at min 3
                    Assert.Contains(second, f => f is SceneConditionFact { Applied: true, Condition: "Lost" });
                }
            }
        }

        Assert.True(escalatedToAshes, "Expected failed Dead resurrection to escalate to Ashes.");
        Assert.True(escalatedToLost, "Expected failed Ashes resurrection to escalate to Lost.");

        // High-vitality character (vit 18 -> 90% chance) succeeds: Dead removed, HP restored to 1, vit drops 18 -> 17.
        bool revived = false;
        for (ulong seed = 1; seed <= 20 && !revived; seed++)
        {
            Character lucky = StartingMember(rules, campaign, "Alden");
            lucky.Attributes["vit"] = 18;
            lucky.Tracks["hit_points"].Current = 0;
            lucky.Conditions.Add(dead);
            CampaignState s = CampaignRunner.NewState(rules, campaign, [lucky], seed);
            CampaignRunner r = new(rules, s);
            r.RunEvent(temple, DeterministicRandom.Shared);
            r.Execute("serve 1 1", DeterministicRandom.Shared);
            if (!lucky.Conditions.Contains(dead) && !lucky.Conditions.Contains(ashes))
            {
                revived = true;
                Assert.Equal(1, lucky.Tracks["hit_points"].Current);
                Assert.Equal(17, lucky.Attributes["vit"]);
            }
        }

        Assert.True(revived, "Expected high-vitality resurrection to succeed and reduce vitality by 1.");
    }

    [Fact]
    public void ReclassAtTrainingResetsToLevelOneRetainsHpAndSpellsStowsForbiddenGearAndAges()
    {
        using TempModules modules = new();
        string campaignDir = WriteFixtureCampaign(modules);
        ModuleSet set = ModuleLoader.Load(campaignDir, [modules.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.Message)));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.Find(DefinitionTypes.Campaign, "tale:tale", out _)!;
        Definition trainer = rules.Find(DefinitionTypes.Event, "tale:trainer", out _)!;

        // Mira: Level 3 Mage, 16 HP, str 13 (qualifies for Fighter str>=12), wearing wand_oak (forbidden for Fighter), knows Spark, age 22, 250 gold.
        Character mira = StartingMember(rules, campaign, "Mira");
        // Pip: Level 1 Mage, str 8 (does NOT qualify for Fighter).
        Character pip = StartingMember(rules, campaign, "Pip");

        CampaignState state = CampaignRunner.NewState(rules, campaign, [mira, pip], 42);
        CampaignRunner runner = new(rules, state);
        runner.RunEvent(trainer, DeterministicRandom.Shared);

        // Pip fails str requirement.
        List<PlayFact> refused = runner.Execute("reclass 2 fighter", DeterministicRandom.Shared);
        Assert.Contains(refused, f => f is RefusedFact r && r.Reason.Contains("str 12", StringComparison.OrdinalIgnoreCase));

        // Cursed forbidden item also blocks reclass cleanly.
        Definition cursedWand = rules.Find(DefinitionTypes.Item, "rules:cursed_wand", out _)!;
        mira.Equipment.Add(new ItemCopy(cursedWand, Identified: true, Cursed: true));
        List<PlayFact> cursedRefused = runner.Execute("reclass 1 fighter", DeterministicRandom.Shared);
        Assert.Contains(cursedRefused, f => f is RefusedFact r && r.Reason.Contains("cursed", StringComparison.OrdinalIgnoreCase));
        mira.Equipment.RemoveAt(mira.Equipment.Count - 1);

        // Now Mira reclasses from Mage 3 -> Fighter 1!
        List<PlayFact> facts = runner.Execute("reclass 1 fighter", DeterministicRandom.Shared);
        ReclassFact reclassFact = Assert.Single(facts.OfType<ReclassFact>());
        Assert.Equal("mage", reclassFact.PreviousClass.Id);
        Assert.Equal("fighter", reclassFact.NewClass.Id);
        Assert.Equal(3, reclassFact.PreviousLevel);
        Assert.Equal(4, reclassFact.AgeAdded);
        Assert.Equal(26, reclassFact.NewAge);
        Assert.Single(reclassFact.Unequipped);
        Assert.Equal("wand_oak", reclassFact.Unequipped[0].Id);

        Assert.Equal("fighter", mira.Class!.Id);
        Assert.Equal(1, mira.Level);
        Assert.Equal(0, mira.Experience);
        Assert.Equal(16, mira.Tracks["hit_points"].Max); // retained HP
        Assert.Contains(mira.Spells, s => s.Id == "spark"); // retained spells
        Assert.Equal(26, mira.Age); // 22 + 4
        Assert.Empty(mira.Equipment); // forbidden wand unequipped into pack
        Assert.Contains(state.Inventory, item => item.Id == "wand_oak");
        Assert.Equal(200, state.Party.Sum(m => m.Balances["gold"])); // 300 - 100 cost

        // Both CharacterFile and SaveFile must round-trip cleanly with retained former-class spell & age!
        Character reloadedChar = ReadCharacter(CharacterFile.ToJson(mira), set);
        Assert.Equal("fighter", reloadedChar.Class!.Id);
        Assert.Contains(reloadedChar.Spells, s => s.Id == "spark");
        Assert.Equal(26, reloadedChar.Age);

        ReadSave(SaveFile.ToJson(state, set), set);
    }

    [Fact]
    public void TavernManagesRosterPoolAndDivvyAndSavesCleanly()
    {
        using TempModules modules = new();
        string campaignDir = WriteFixtureCampaign(modules);
        ModuleSet set = ModuleLoader.Load(campaignDir, [modules.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.Message)));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.Find(DefinitionTypes.Campaign, "tale:tale", out _)!;

        List<Character> party = CampaignRunner.StartingParty(rules, campaign)!;
        CampaignState state = CampaignRunner.NewState(rules, campaign, party, 10);
        Assert.Equal(2, state.Party.Count);
        Assert.Equal(2, state.Roster.Count); // scout + rescuer from starting_roster

        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        // Step east into [1, 0] which triggers Gilgamesh's Tavern.
        List<PlayFact> entered = runner.Execute("forward", DeterministicRandom.Shared);
        Assert.Contains(entered, f => f is TavernFact);
        Assert.NotNull(state.PendingTavern);

        // Pool all gold onto member 2 (500 + 250 = 750).
        List<PlayFact> pooled = runner.Execute("pool 2", DeterministicRandom.Shared);
        Assert.Contains(pooled, f => f is CurrencyTransferFact { Action: "pool", Total: 750, Recipient: "Mira" });
        Assert.Equal(0, state.Party[0].Balances["gold"]);
        Assert.Equal(750, state.Party[1].Balances["gold"]);

        // Add Pip (50g) -> total 800g across 3 members -> divvy gives 268, 266, 266 (remainder 2 to member 1).
        runner.Execute("add 1", DeterministicRandom.Shared);
        Assert.Equal(3, state.Party.Count);
        Assert.Single(state.Roster);
        List<PlayFact> divvied = runner.Execute("divvy", DeterministicRandom.Shared);
        Assert.Contains(divvied, f => f is CurrencyTransferFact { Action: "divvy", Total: 800 });
        Assert.Equal(268, state.Party[0].Balances["gold"]);
        Assert.Equal(266, state.Party[1].Balances["gold"]);
        Assert.Equal(266, state.Party[2].Balances["gold"]);

        // Swap member 3 (Pip) with roster 1 (Bryn).
        List<PlayFact> swapped = runner.Execute("swap 3 1", DeterministicRandom.Shared);
        Assert.Contains(swapped, f => f is RosterFact { Action: "swapped" });
        Assert.Equal("Bryn", state.Party[2].Name);
        Assert.Equal("Pip", state.Roster[0].Name);

        // Remove all members -> party empty -> leave must refuse, but SaveFile must still round-trip!
        runner.Execute("remove 3", DeterministicRandom.Shared);
        runner.Execute("remove 2", DeterministicRandom.Shared);
        runner.Execute("remove 1", DeterministicRandom.Shared);
        Assert.Empty(state.Party);
        Assert.Equal(4, state.Roster.Count);
        Assert.Contains(runner.Execute("leave", DeterministicRandom.Shared), f => f is RefusedFact);

        CampaignState loaded = ReadSave(SaveFile.ToJson(state, set), set);
        Assert.Empty(loaded.Party);
        Assert.Equal(4, loaded.Roster.Count);
        Assert.Equal("tale:tavern", loaded.PendingTavern!.QualifiedId);

        // Re-add one member and leave cleanly.
        CampaignRunner resumed = new(rules, loaded);
        resumed.Execute("add 1", DeterministicRandom.Shared);
        List<PlayFact> left = resumed.Execute("leave", DeterministicRandom.Shared);
        Assert.Contains(left, f => f is TextFact { Text: "The party leaves the tavern." });
        Assert.Null(loaded.PendingTavern);
    }

    [Fact]
    public void NonFatalWipeStrandsPartyAndRescuePartyLocatesWithKandiAndRecovers()
    {
        using TempModules modules = new();
        string campaignDir = WriteFixtureCampaign(modules);
        ModuleSet set = ModuleLoader.Load(campaignDir, [modules.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.Message)));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.Find(DefinitionTypes.Campaign, "tale:tale", out _)!;

        // Send weak Pip alone into Dungeon Level 1 against the Elder Wyrm!
        Character pip = StartingMember(rules, campaign, "Pip");
        CampaignState state = CampaignRunner.NewState(rules, campaign, [pip], 99);
        // Remove Pip from Roster since Pip is in Party.
        state.Roster.RemoveAll(c => c.Name == "Pip");
        state.Area = rules.Find(DefinitionTypes.Area, "tale:maze", out _)!;
        state.X = 0;
        state.Y = 0;
        state.Facing = Facing.East;

        CampaignRunner runner = new(rules, state);
        // Step east into [1, 0]: dragon_event wipes Pip!
        List<PlayFact> wipeFacts = runner.Execute("forward", DeterministicRandom.Shared);

        // Must NOT end the campaign! Pip is stranded at maze [1, 0], party cleared, control returned to town square & Tavern opened!
        Assert.False(state.Ended);
        Assert.Empty(state.Party);
        StrandedCharacter stranded = Assert.Single(state.Stranded);
        Assert.Equal("Pip", stranded.Character.Name);
        Assert.Equal("tale:maze", stranded.Area.QualifiedId);
        Assert.Equal(1, stranded.X);
        Assert.Equal(0, stranded.Y);
        Assert.Equal("tale:town", state.Area.QualifiedId);
        Assert.Equal("tale:tavern", state.PendingTavern?.QualifiedId);
        Assert.Contains(wipeFacts, f => f is StrandedFact { Area: "Dungeon Level 1", X: 1, Y: 0 });
        Assert.Contains(wipeFacts, f => f is TavernFact);

        // Save and reload right after the wipe!
        CampaignState reloaded = ReadSave(SaveFile.ToJson(state, set), set);
        Assert.Empty(reloaded.Party);
        Assert.Single(reloaded.Stranded);

        // Assemble rescue party (Bryn the Priest, who knows Kandi) at the Tavern and leave!
        CampaignRunner rescueRunner = new(rules, reloaded);
        rescueRunner.Execute("add 1", DeterministicRandom.Shared);
        Assert.Equal("Bryn", Assert.Single(reloaded.Party).Name);
        rescueRunner.Execute("leave", DeterministicRandom.Shared);

        // Cast Kandi (locate_stranded: true) to locate Pip!
        List<PlayFact> kandiFacts = rescueRunner.Execute("cast 1 kandi", DeterministicRandom.Shared);
        StrandedFact located = Assert.Single(kandiFacts.OfType<StrandedFact>());
        Assert.Equal("Dungeon Level 1", located.Area);
        Assert.Equal(1, located.X);
        Assert.Equal(0, located.Y);
        Assert.Contains("Pip", located.Names);

        // Move rescue party to Dungeon Level 1 [0, 0], then step east to [1, 0] (dragon_event was once: true).
        reloaded.Area = rules.Find(DefinitionTypes.Area, "tale:maze", out _)!;
        reloaded.X = 0;
        reloaded.Y = 0;
        reloaded.Facing = Facing.East;
        List<PlayFact> arrivedAtCorpse = rescueRunner.Execute("forward", DeterministicRandom.Shared);
        Assert.Contains(arrivedAtCorpse, f => f is StrandedFact { X: 1, Y: 0 });

        LookFact look = Assert.Single(rescueRunner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.Contains(look.Sides, s => s.Contains("Pip", StringComparison.Ordinal) && s.Contains("recover", StringComparison.Ordinal));

        // Recover Pip into the rescue party!
        List<PlayFact> recoverFacts = rescueRunner.Execute("recover", DeterministicRandom.Shared);
        RecoveredFact recovered = Assert.Single(recoverFacts.OfType<RecoveredFact>());
        Assert.Equal("Pip", recovered.Who);
        Assert.Empty(reloaded.Stranded);
        Assert.Equal(2, reloaded.Party.Count);
        Assert.Equal("Pip", reloaded.Party[1].Name);
        Assert.Equal(0, reloaded.Party[1].Tracks["hit_points"].Current); // fallen HP preserved for temple revival
    }

    [Fact]
    public void ClassicRulesetSupportsTavernAndAlterStatAndValidationRejectsBadDefinitions()
    {
        // Prove a second ruleset shape (modules/classic) supports tavern, starting_roster, alter_stat and wipe!
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string modulesRoot = Path.Combine(repoRoot, "modules");
        using TempModules temp = new();
        temp.Write("classic-tavern/module.json", """
        {
          "format": 1,
          "id": "classic-tavern",
          "version": "0.1.0",
          "kind": "campaign",
          "title": "Classic Tavern Proof",
          "provenance": "Test fixture.",
          "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "placeholder-art", "version": "^0.1.0" }]
        }
        """);
        temp.Write("classic-tavern/content.json", """
        [
          {
            "type": "npc",
            "id": "guard",
            "character": {
              "name": "Garrick",
              "race": "classic:human",
              "creation": "classic:standard",
              "levels": [{ "class": "classic:fighter", "gain": 8 }],
              "experience": 0,
              "attributes": { "str": 15, "dex": 12, "con": 14, "int": 10, "wis": 10, "cha": 10 },
              "tracks": { "hit_points": { "current": 8, "max": 8 }, "spells_1": { "current": 0 }, "spells_2": { "current": 0 }, "spells_3": { "current": 0 }, "spells_4": { "current": 0 }, "spells_5": { "current": 0 } },
              "balances": { "gold": 50 },
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "npc",
            "id": "reserve",
            "character": {
              "name": "Lyra",
              "race": "classic:human",
              "creation": "classic:standard",
              "levels": [{ "class": "classic:fighter", "gain": 8 }],
              "experience": 0,
              "attributes": { "str": 14, "dex": 13, "con": 13, "int": 10, "wis": 10, "cha": 10 },
              "tracks": { "hit_points": { "current": 8, "max": 8 }, "spells_1": { "current": 0 }, "spells_2": { "current": 0 }, "spells_3": { "current": 0 }, "spells_4": { "current": 0 }, "spells_5": { "current": 0 } },
              "balances": { "gold": 30 },
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "event",
            "id": "fountain",
            "kind": "effect",
            "member": 1,
            "operations": [
              { "op": "alter_stat", "stat": "con", "amount": "1", "to": "self" },
              { "op": "alter_stat", "stat": "age", "amount": "2", "to": "self" }
            ],
            "next": "inn"
          },
          {
            "type": "event",
            "id": "inn",
            "kind": "tavern",
            "text": "The Prancing Ox."
          },
          {
            "type": "area",
            "id": "village",
            "name": "Village",
            "map": ["+--+", "|  |", "+--+"],
            "entries": { "gate": { "at": [0, 0], "facing": "north" } }
          },
          {
            "type": "campaign",
            "id": "classic_tavern",
            "name": "Classic Tavern Proof",
            "start": { "area": "village", "entry": "gate" },
            "party": { "min": 1, "max": 4 },
            "starting_party": ["guard"],
            "starting_roster": ["reserve"],
            "intro": "fountain",
            "wipe": { "area": "village", "entry": "gate", "event": "inn" }
          }
        ]
        """);

        ModuleSet classicSet = ModuleLoader.Load(Path.Combine(temp.Root, "classic-tavern"), [temp.Root, modulesRoot]);
        Assert.True(classicSet.IsValid, string.Join("\n", classicSet.Diagnostics.Select(d => d.Message)));
        RuleSet classicRules = classicSet.Rules!;
        Definition classicCampaign = classicRules.Find(DefinitionTypes.Campaign, "classic-tavern:classic_tavern", out _)!;
        CampaignState classicState = CampaignRunner.NewState(classicRules, classicCampaign, CampaignRunner.StartingParty(classicRules, classicCampaign)!, 1);
        CampaignRunner classicRunner = new(classicRules, classicState);
        classicRunner.Begin(DeterministicRandom.Shared);
        Assert.Equal(15, classicState.Party[0].Attributes["con"]);
        Assert.Equal(2, classicState.Party[0].Age);
        Assert.NotNull(classicState.PendingTavern);
        classicRunner.Execute("add 1", DeterministicRandom.Shared);
        classicRunner.Execute("divvy", DeterministicRandom.Shared);
        Assert.Equal(40, classicState.Party[0].Balances["gold"]);
        Assert.Equal(40, classicState.Party[1].Balances["gold"]);

        // Validation rejects invalid alter_stat stat, invalid wipe entry, duplicate starting_roster NPC, and reclass cost without currency.
        using TempModules bad = new();
        WriteFixtureRuleset(bad);
        bad.Write("rules/bad_adv.json", """
        {
          "type": "advancement",
          "id": "standard",
          "name": "Bad",
          "experience": "class",
          "reclass": { "cost": "50" }
        }
        """);
        bad.Write("bad/module.json", """
        { "format": 1, "id": "bad", "version": "0.1.0", "kind": "campaign", "title": "Bad", "provenance": "Test fixture.", "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }] }
        """);
        bad.Write("bad/world.json", """
        [
          {
            "type": "npc",
            "id": "a",
            "character": {
              "name": "A", "race": "rules:human", "creation": "rules:standard",
              "levels": [{ "class": "rules:fighter", "gain": 10 }],
              "experience": 0, "attributes": { "str": 14, "vit": 12, "iq": 10 },
              "tracks": { "hit_points": { "current": 10, "max": 10 }, "mp": { "current": 10 } },
              "balances": { "gold": 0 }, "equipment": [], "conditions": []
            }
          },
          {
            "type": "event",
            "id": "bad_op",
            "kind": "effect",
            "operations": [{ "op": "alter_stat", "stat": "not_a_stat", "amount": "1" }]
          },
          {
            "type": "area",
            "id": "hall",
            "name": "Hall",
            "map": ["+--+", "|  |", "+--+"],
            "entries": { "in": { "at": [0, 0], "facing": "north" } }
          },
          {
            "type": "campaign",
            "id": "bad",
            "name": "Bad",
            "start": { "area": "hall", "entry": "in" },
            "party": { "min": 1, "max": 4 },
            "starting_party": ["a"],
            "starting_roster": ["a"],
            "wipe": { "area": "hall", "entry": "missing_entry" }
          }
        ]
        """);
        ModuleSet badSet = ModuleLoader.Load(Path.Combine(bad.Root, "bad"), [bad.Root]);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "advancement.reclass");
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "operation.alter-stat");
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "campaign.starting-roster");
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "area.entry" && d.JsonPath!.EndsWith(".wipe.entry", StringComparison.Ordinal));
    }
}
