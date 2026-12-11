using System.IO.Compression;
using System.Text;
using RustyTales.Core.Authoring;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using static RustyTales.Tests.TempModules;

namespace RustyTales.Tests;

public sealed class AdventureParserTests
{
    [Fact]
    public void ImmediatePracticeImprovesOnFailureClampsAtMaxAndRetriesOnceVerb()
    {
        using TempModules modules = new();
        string campaign = WriteAdventureFixture(modules);
        ModuleSet set = ModuleLoader.Load(campaign, [modules.Root]);
        Assert.Empty(set.Diagnostics);

        Character thief = CreateHero(set, "Robin", "thief", climbBonus: 0, throwBonus: 0, magicBonus: 0);
        Definition campDef = set.Rules!.Find(DefinitionTypes.Campaign, "vale", out _)!;
        CampaignState state = CampaignRunner.NewState(set.Rules, campDef, [thief], 17);
        CampaignRunner runner = new(set.Rules, state);
        ITalesRandom random = DeterministicRandom.Shared;

        // Look reports reachable objects and their verbs.
        LookFact look = Assert.Single(runner.Execute("look", random).OfType<LookFact>());
        Assert.Contains("Objects:", look.Describe());
        Assert.Contains("Healer's Oak", look.Describe());

        // Starting climbing is 40, check needs 45: first attempt fails, improves climbing by +5 (on_failure: true, immediate: true).
        IReadOnlyList<PlayFact> firstClimb = runner.Execute("climb oak", random);
        SceneCheckFact firstCheck = Assert.Single(firstClimb.OfType<SceneCheckFact>());
        Assert.False(firstCheck.Result.Success);
        SkillImprovedFact firstGain = Assert.Single(firstClimb.OfType<SkillImprovedFact>());
        Assert.Equal("Climbing", firstGain.Skill);
        Assert.Equal(5m, firstGain.Amount);
        Assert.Equal(45m, firstGain.Total);
        Assert.Contains(firstClimb.OfType<TextFact>(), t => t.Text.Contains("slip down the bark", StringComparison.Ordinal));

        // Because once: true on a check-gated verb only fires on success, retrying now succeeds at climbing 45!
        IReadOnlyList<PlayFact> secondClimb = runner.Execute("climb up the oak", random);
        SceneCheckFact secondCheck = Assert.Single(secondClimb.OfType<SceneCheckFact>());
        Assert.True(secondCheck.Result.Success);
        Assert.Contains(secondClimb.OfType<ItemsFact>(), f => f.Given && f.Item.Id == "gold_ring");
        Assert.Equal(50m, new Evaluator(set.Rules, null).Stat(thief.ToCreature(), "climbing").Number);

        // Save and reload preserves both StatBonuses and the fired once verb.
        string saveJson = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restored = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "save.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        Assert.Equal(10m, restored.Party[0].StatBonuses["climbing"]);

        CampaignRunner restoredRunner = new(set.Rules, restored);
        IReadOnlyList<PlayFact> thirdClimb = restoredRunner.Execute("climb oak", random);
        Assert.Contains(thirdClimb.OfType<RefusedFact>(), r => r.Reason.Contains("can't climb", StringComparison.Ordinal));

        // Verify max ceiling (100) clamps gains cleanly without exceeding 100.
        restored.Party[0].StatBonuses["climbing"] = 58m; // base 40 + 58 = 98
        List<ModuleDiagnostic> capProblems = [];
        using ITalesRandomStream stream = random.CreateScoped(99, "cap-test");
        DiceRoller dice = new(random, stream);
        SkillImprovement? capped = CharacterRules.PracticeSkill(set.Rules, restored.Party[0], "climbing", succeeded: true, dice, capProblems);
        Assert.Empty(capProblems);
        Assert.NotNull(capped);
        Assert.True(capped!.Improved);
        Assert.Equal(2m, capped.Amount);
        Assert.Equal(100m, new Evaluator(set.Rules, null).Stat(restored.Party[0].ToCreature(), "climbing").Number);

        // Further practice at 100 yields no gain.
        SkillImprovement? atCap = CharacterRules.PracticeSkill(set.Rules, restored.Party[0], "climbing", succeeded: true, dice, capProblems);
        Assert.NotNull(atCap);
        Assert.False(atCap!.Improved);
        Assert.Equal(0m, atCap.Amount);
    }

    [Fact]
    public void FighterMageAndThiefSolveSameObjectPuzzleDifferentlyAndPracticeSkills()
    {
        using TempModules modules = new();
        string campaign = WriteAdventureFixture(modules);
        ModuleSet set = ModuleLoader.Load(campaign, [modules.Root]);
        Assert.Empty(set.Diagnostics);
        Definition campDef = set.Rules!.Find(DefinitionTypes.Campaign, "vale", out _)!;
        ITalesRandom random = DeterministicRandom.Shared;

        // 1. Fighter solves via `throw rock at nest` (consumes rock, practices throwing, gets ring).
        Character fighter = CreateHero(set, "Garrett", "fighter", climbBonus: 0, throwBonus: 20, magicBonus: 0);
        CampaignState fighterState = CampaignRunner.NewState(set.Rules, campDef, [fighter], 23);
        fighterState.Inventory.Add(set.Rules.Find(DefinitionTypes.Item, "rock", out _)!);
        CampaignRunner fighterRunner = new(set.Rules, fighterState);

        IReadOnlyList<PlayFact> throwFacts = fighterRunner.Execute("throw rock at nest", random);
        Assert.Contains(throwFacts.OfType<ItemsFact>(), f => !f.Given && f.Item.Id == "rock");
        Assert.Contains(throwFacts.OfType<ItemsFact>(), f => f.Given && f.Item.Id == "gold_ring");
        Assert.Contains(throwFacts.OfType<SkillImprovedFact>(), f => f.Skill == "Throwing");

        // 2. Magic User solves via `cast fetch at oak` (pays mana, practices spell.skill = magic, gets ring).
        Character mage = CreateHero(set, "Lyra", "mage", climbBonus: 0, throwBonus: 0, magicBonus: 15);
        CampaignState mageState = CampaignRunner.NewState(set.Rules, campDef, [mage], 29);
        CampaignRunner mageRunner = new(set.Rules, mageState);

        IReadOnlyList<PlayFact> castFacts = mageRunner.Execute("cast fetch at oak", random);
        Assert.Contains(castFacts.OfType<SpellCastFact>(), f => f.Spell.Id == "fetch" && f.TargetName == "Healer's Oak");
        Assert.Contains(castFacts.OfType<SkillImprovedFact>(), f => f.Skill == "Magic");
        Assert.Contains(castFacts.OfType<ItemsFact>(), f => f.Given && f.Item.Id == "gold_ring");
        Assert.Equal(5m, mage.Tracks["mana"].Current); // started at 10, Fetch costs 5

        // 3. Give the ring to the healer desk via `give gold_ring to healer_counter` and `use key on strongbox`.
        IReadOnlyList<PlayFact> giveFacts = mageRunner.Execute("give gold_ring to counter", random);
        Assert.Contains(giveFacts.OfType<ItemsFact>(), f => !f.Given && f.Item.Id == "gold_ring");
        Assert.Contains(giveFacts.OfType<ItemsFact>(), f => f.Given && f.Item.Id == "brass_key");

        IReadOnlyList<PlayFact> useFacts = mageRunner.Execute("use brass_key on strongbox", random);
        Assert.Contains(useFacts.OfType<VariableFact>(), f => f.Variable == "box_open");
        Assert.Contains(useFacts.OfType<TextFact>(), f => f.Text.Contains("brass lock clicks open", StringComparison.Ordinal));
    }

    [Fact]
    public void OneShotAskNpcAboutAndLookAtAndRefusalsWorkCleanly()
    {
        using TempModules modules = new();
        string campaign = WriteAdventureFixture(modules);
        ModuleSet set = ModuleLoader.Load(campaign, [modules.Root]);
        Assert.Empty(set.Diagnostics);
        Definition campDef = set.Rules!.Find(DefinitionTypes.Campaign, "vale", out _)!;
        Character hero = CreateHero(set, "Robin", "thief", climbBonus: 0, throwBonus: 0, magicBonus: 0);
        CampaignState state = CampaignRunner.NewState(set.Rules, campDef, [hero], 31);
        CampaignRunner runner = new(set.Rules, state);
        ITalesRandom random = DeterministicRandom.Shared;

        // `look at oak` uses the object's description.
        IReadOnlyList<PlayFact> lookObj = runner.Execute("look at oak", random);
        Assert.Contains(lookObj.OfType<TextFact>(), t => t.Text.Contains("glinting nest", StringComparison.Ordinal));

        // `ask healer about ring` answers directly without trapping the player in a modal ask prompt.
        IReadOnlyList<PlayFact> askFacts = runner.Execute("ask healer about ring", random);
        Assert.Contains(askFacts.OfType<TextFact>(), t => t.Text.Contains("A magpie stole my wedding ring", StringComparison.Ordinal));
        Assert.Null(state.PendingAsk);

        // Player can immediately walk east without needing `bye`.
        IReadOnlyList<PlayFact> moved = runner.Execute("east", random);
        Assert.Contains(moved, f => f is MovedFact { X: 1, Y: 0 });

        // Trying to climb the oak now that it is 2 cells away refuses with distance guidance?
        // Move one more east to [2, 0] so oak at [0, 0] is out of reach (distance 2).
        runner.Execute("east", random);
        IReadOnlyList<PlayFact> tooFar = runner.Execute("climb oak", random);
        Assert.Contains(tooFar.OfType<RefusedFact>(), r => r.Reason.Contains("too far away", StringComparison.Ordinal));

        // ModuleGraph recognizes object-triggered events as reachable with zero orphan issues.
        ModuleGraph graph = ModuleGraphBuilder.Build(set);
        Assert.DoesNotContain(graph.Issues, i => i.Code.Contains("orphan", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CombatChecksPracticeImmediateSkillsAndEmitCombatSkillImprovedFact()
    {
        using TempModules modules = new();
        string campaign = WriteAdventureFixture(modules);
        ModuleSet set = ModuleLoader.Load(campaign, [modules.Root]);
        Assert.Empty(set.Diagnostics);

        Character fighter = CreateHero(set, "Garrett", "fighter", climbBonus: 0, throwBonus: 0, magicBonus: 0);
        Definition combatDef = set.Rules!.Find(DefinitionTypes.Combat, "skirmish", out _)!;
        Definition goblin = set.Rules.Find(DefinitionTypes.Monster, "goblin", out _)!;
        ITalesRandom random = DeterministicRandom.Shared;
        using ITalesRandomStream stream = random.CreateScoped(41, "combat-skill-practice");
        DiceRoller dice = new(random, stream);
        Combatant heroCombatant = Combatant.FromCharacter(set.Rules, fighter);
        Combatant foeCombatant = Combatant.FromMonster(set.Rules, goblin, "Goblin", new Evaluator(set.Rules, dice));
        CombatResult result = CombatRunner.Run(
            set.Rules,
            combatDef,
            [new CombatSide("Party", [heroCombatant]), new CombatSide("Foes", [foeCombatant])],
            dice,
            maxRounds: 10);

        Assert.Contains(result.Facts, f => f is CombatSkillImprovedFact { Skill: "Weapon Use" });
        Assert.True(fighter.StatBonuses.GetValueOrDefault("weapon_use") > 0);
    }

    [Fact]
    public void ValidationRejectsMalformedAreaObjectsAndUnknownSpellSkill()
    {
        using TempModules modules = new();
        string campaign = WriteAdventureFixture(modules);
        modules.Write("rules/bad_spell.json", """
            {
              "type": "spell", "id": "bad_spell", "name": "Bad Spell",
              "lists": { "mage": 1 }, "range": "Near", "duration": "Instant", "area": "One", "casting_time": "1 action",
              "skill": "nonexistent_stat",
              "description": "Broken spell skill reference."
            }
            """);
        modules.Write("vale/glade.json", """
            {
              "type": "area", "id": "glade", "name": "Glade",
              "map": ["+--+--+", "|     |", "+--+--+"],
              "entries": { "in": { "at": [0, 0], "facing": "east" } },
              "objects": [
                {
                  "id": "dup", "name": "One", "at": [9, 9],
                  "verbs": [{ "verb": "use", "consume_item": true, "on_success": { "text": "No check!" } }]
                },
                { "id": "dup", "name": "Two", "at": [0, 0] }
              ]
            }
            """);
        ModuleSet set = ModuleLoader.Load(campaign, [modules.Root]);
        Assert.Contains(set.Diagnostics, d => d.Rule == "spell.skill");
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.object" && d.Message.Contains("outside area", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.object" && d.Message.Contains("Duplicate object id", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.object" && d.Message.Contains("consume_item requires requires_item", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.object" && d.Message.Contains("on_success requires check", StringComparison.Ordinal));
    }

    [Fact]
    public void SpellAndItemRuleChecksItemBeforeSpendingManaOrSkillPractice()
    {
        using TempModules modules = new();
        string campaign = WriteAdventureFixture(modules);
        modules.Write("vale/glade.json", """
            {
              "type": "area", "id": "glade", "name": "Healer's Glade",
              "map": ["+--+--+", "|     |", "+--+--+"],
              "entries": { "in": { "at": [0, 0], "facing": "east" } },
              "objects": [
                {
                  "id": "warded_shrine", "name": "Warded Shrine", "at": [0, 0],
                  "aliases": ["shrine"],
                  "verbs": [
                    {
                      "verb": "cast", "once": true,
                      "requires_spell": "rules:fetch",
                      "requires_item": "rules:brass_key",
                      "consume_item": true,
                      "missing_item_text": "You must hold the Brass Key to focus the spell.",
                      "give": "rules:gold_ring"
                    }
                  ]
                }
              ]
            }
            """);
        ModuleSet set = ModuleLoader.Load(campaign, [modules.Root]);
        Assert.Empty(set.Diagnostics);

        Character mage = CreateHero(set, "Lyra", "mage", climbBonus: 0, throwBonus: 0, magicBonus: 0);
        Definition campDef = set.Rules!.Find(DefinitionTypes.Campaign, "vale", out _)!;
        CampaignState state = CampaignRunner.NewState(set.Rules, campDef, [mage], 51);
        CampaignRunner runner = new(set.Rules, state);
        ITalesRandom random = DeterministicRandom.Shared;

        // Without brass_key: must refuse BEFORE spending mana or improving Magic.
        IReadOnlyList<PlayFact> refused = runner.Execute("cast fetch at shrine", random);
        Assert.Contains(refused.OfType<RefusedFact>(), r => r.Reason.Contains("Brass Key", StringComparison.Ordinal));
        Assert.DoesNotContain(refused, f => f is SpellCastFact or SkillImprovedFact);
        Assert.Equal(10m, mage.Tracks["mana"].Current);
        Assert.Equal(0m, mage.StatBonuses.GetValueOrDefault("magic"));

        // With brass_key but insufficient mana: must refuse BEFORE consuming brass_key.
        state.Inventory.Add(set.Rules.Find(DefinitionTypes.Item, "brass_key", out _)!);
        mage.Tracks["mana"].Current = 2m;
        IReadOnlyList<PlayFact> lowMana = runner.Execute("cast fetch at shrine", random);
        Assert.Contains(lowMana.OfType<RefusedFact>(), r => r.Reason.Contains("lacks enough", StringComparison.Ordinal));
        Assert.Contains(state.CarriedItems, item => item.Id == "brass_key");

        // With both brass_key and full mana: succeeds atomically.
        mage.Tracks["mana"].Current = 10m;
        IReadOnlyList<PlayFact> ok = runner.Execute("cast fetch at shrine", random);
        Assert.Contains(ok.OfType<SpellCastFact>(), f => f.Spell.Id == "fetch");
        Assert.Contains(ok.OfType<ItemsFact>(), f => !f.Given && f.Item.Id == "brass_key");
        Assert.Contains(ok.OfType<ItemsFact>(), f => f.Given && f.Item.Id == "gold_ring");
        Assert.Equal(5m, mage.Tracks["mana"].Current);
    }

    [Fact]
    public void AuthoredLookVerbIsBlockedDuringPendingMenuAndPendingCombat()
    {
        using TempModules modules = new();
        string campaign = WriteAdventureFixture(modules);
        modules.Write("vale/events.json", """
            [
              {
                "type": "event", "id": "choose_path", "kind": "menu",
                "text": "Pick a door.",
                "options": [
                  { "label": "Stay", "next": "stay_text" }
                ]
              },
              { "type": "event", "id": "stay_text", "kind": "text", "text": "You stay." },
              {
                "type": "encounter", "id": "goblin_ambush", "name": "Goblin Ambush",
                "monsters": [{ "monster": "rules:goblin", "count": "1" }]
              },
              {
                "type": "event", "id": "start_fight", "kind": "combat",
                "combat": "rules:skirmish", "encounter": "goblin_ambush"
              }
            ]
            """);
        modules.Write("vale/glade.json", """
            {
              "type": "area", "id": "glade", "name": "Healer's Glade",
              "map": ["+--+--+", "|     |", "+--+--+"],
              "entries": { "in": { "at": [0, 0], "facing": "east" } },
              "cells": [{ "at": [1, 0], "event": "start_fight" }],
              "objects": [
                {
                  "id": "magic_mirror", "name": "Magic Mirror", "at": [0, 0],
                  "aliases": ["mirror"],
                  "verbs": [
                    {
                      "verb": "look", "aliases": ["view"], "once": true,
                      "text": "A ring drops from the frame!",
                      "give": "rules:gold_ring"
                    }
                  ]
                }
              ]
            }
            """);
        ModuleSet set = ModuleLoader.Load(campaign, [modules.Root]);
        Assert.Empty(set.Diagnostics);

        Character hero = CreateHero(set, "Robin", "thief", climbBonus: 0, throwBonus: 0, magicBonus: 0);
        Definition campDef = set.Rules!.Find(DefinitionTypes.Campaign, "vale", out _)!;
        CampaignState state = CampaignRunner.NewState(set.Rules, campDef, [hero], 53);
        CampaignRunner runner = new(set.Rules, state) { DefaultCombatControl = CombatControlMode.Manual };
        ITalesRandom random = DeterministicRandom.Shared;

        // 1. During PendingMenu: plain `look` works, `look at mirror` and alias `view mirror` are refused and grant nothing.
        state.PendingMenu = set.Rules.Find(DefinitionTypes.Event, "choose_path", out _)!;
        Assert.Single(runner.Execute("look", random).OfType<LookFact>());
        IReadOnlyList<PlayFact> menuLook = runner.Execute("look at mirror", random);
        Assert.Contains(menuLook.OfType<RefusedFact>(), r => r.Reason.Contains("choose an option first", StringComparison.Ordinal));
        IReadOnlyList<PlayFact> menuViewAlias = runner.Execute("view mirror", random);
        Assert.Contains(menuViewAlias.OfType<RefusedFact>(), _ => true);
        Assert.DoesNotContain(state.CarriedItems, item => item.Id == "gold_ring");

        // 2. During PendingCombat: plain `look` works, `look at mirror` and alias `view mirror` are refused and grant nothing.
        state.PendingMenu = null;
        runner.Execute("east", random);
        Assert.NotNull(state.PendingCombat);

        Assert.Single(runner.Execute("look", random).OfType<LookFact>());
        IReadOnlyList<PlayFact> combatLook = runner.Execute("look at mirror", random);
        Assert.Contains(combatLook.OfType<RefusedFact>(), r => r.Reason.Contains("combat is waiting", StringComparison.Ordinal));
        IReadOnlyList<PlayFact> combatViewAlias = runner.Execute("view mirror", random);
        Assert.Contains(combatViewAlias.OfType<RefusedFact>(), _ => true);
        Assert.DoesNotContain(state.CarriedItems, item => item.Id == "gold_ring");

        // 3. Once back in free exploration at [0, 0], the unconsumed `view mirror` alias executes normally.
        state.PendingCombat = null;
        state.X = 0;
        state.Y = 0;
        IReadOnlyList<PlayFact> freeView = runner.Execute("view mirror", random);
        Assert.Contains(freeView.OfType<ItemsFact>(), f => f.Given && f.Item.Id == "gold_ring");
    }

    [Fact]
    public void VisibleObjectsTalkPrepositionGiveDuringAskAndPostEndJournalWorkCleanly()
    {
        using TempModules modules = new();
        string campaign = WriteAdventureFixture(modules);
        string gladePath = Path.Combine(modules.Root, "vale", "glade.json");
        File.WriteAllText(gladePath, File.ReadAllText(gladePath).Replace("\"name\": \"Healer\"", "\"name\": \"Healer Maren\"", StringComparison.Ordinal));
        ModuleSet set = ModuleLoader.Load(campaign, [modules.Root]);
        Assert.Empty(set.Diagnostics);

        Definition campDef = set.Rules!.Find(DefinitionTypes.Campaign, "vale", out _)!;
        Character hero = CreateHero(set, "Robin", "thief", climbBonus: 0, throwBonus: 0, magicBonus: 0);
        CampaignState state = CampaignRunner.NewState(set.Rules, campDef, [hero], 43);
        CampaignRunner runner = new(set.Rules, state);
        ITalesRandom random = DeterministicRandom.Shared;

        // 1. VisibleObjects lists reachable objects with verbs and distant objects with InReach=false and empty verbs.
        state.X = 2;
        state.Y = 0;
        IReadOnlyList<ActiveAreaObject> distantView = runner.AreaObjects.VisibleObjects();
        ActiveAreaObject oakDistant = Assert.Single(distantView, o => o.Id == "healer_oak");
        Assert.False(oakDistant.InReach);
        Assert.Empty(oakDistant.Verbs);
        Assert.Empty(runner.AreaObjects.ObjectsInReach());

        // Distant built-in verb (`read` / `pick` / `force`) reports "too far away" instead of "is not a direction".
        IReadOnlyList<PlayFact> distantPick = runner.Execute("pick strongbox", random);
        Assert.Contains(distantPick.OfType<RefusedFact>(), r => r.Reason.Contains("too far away", StringComparison.Ordinal));

        // 2. Move adjacent to Healer Maren at [0, 1] (`talk to maren` and `talk maren` both work via whole-word + preposition strip).
        state.X = 0;
        state.Y = 0;
        IReadOnlyList<PlayFact> talkFacts = runner.Execute("talk to maren", random);
        Assert.DoesNotContain(talkFacts, f => f is RefusedFact);
        Assert.NotNull(state.PendingAsk);

        // 3. `give <item> to <obj>` auto-closes an active PendingAsk conversation and executes cleanly.
        Definition goldRing = set.Rules.Find(DefinitionTypes.Item, "gold_ring", out _)!;
        state.Inventory.Add(goldRing);
        IReadOnlyList<PlayFact> giveDuringTalk = runner.Execute("give gold_ring to healer", random);
        Assert.Null(state.PendingAsk);
        Assert.DoesNotContain(giveDuringTalk, f => f is RefusedFact);
        Assert.True(state.Variables["ring_returned"].Boolean);

        // 4. After ring_returned is true, giving another item emits natural "can't give '<item>' to <object>" refusal text.
        IReadOnlyList<PlayFact> extraGive = runner.Execute("give rock to healer", random);
        Assert.Contains(extraGive.OfType<RefusedFact>(), r =>
            r.Reason.Contains("can't give 'rock' to Healer's Counter", StringComparison.Ordinal));

        // 5. After campaign ends, read-only `journal` and `codex` still work while `forward` and `status` refuse.
        state.Ended = true;
        IReadOnlyList<PlayFact> endedJournal = runner.Execute("journal", random);
        Assert.DoesNotContain(endedJournal, f => f is RefusedFact);
        Assert.Contains(endedJournal.OfType<TextFact>(), t => t.Text.Contains("[ENDED]", StringComparison.Ordinal));

        IReadOnlyList<PlayFact> endedCodex = runner.Execute("codex", random);
        Assert.DoesNotContain(endedCodex, f => f is RefusedFact);

        IReadOnlyList<PlayFact> endedMove = runner.Execute("forward", random);
        Assert.Contains(endedMove.OfType<RefusedFact>(), r => r.Reason.Contains("the adventure has ended", StringComparison.Ordinal));

        IReadOnlyList<PlayFact> endedStatus = runner.Execute("status", random);
        Assert.Contains(endedStatus.OfType<RefusedFact>(), r => r.Reason.Contains("the adventure has ended", StringComparison.Ordinal));
    }

    [Fact]
    public void VerbAwareObjectDisambiguationPrefersObjectThatAcceptsGiveAndItem()
    {
        using TempModules modules = new();
        string campaign = WriteAdventureFixture(modules);
        // Add a second object at [0, 0] with exact id "healer" that only supports `look`, while `healer_counter` accepts `give gold_ring`.
        string areasPath = Path.Combine(modules.Root, "vale", "glade.json");
        string areasJson = File.ReadAllText(areasPath);
        areasJson = areasJson.Replace(
            "\"id\": \"healer_counter\"",
            """
            "id": "healer", "name": "Healer's Basket", "at": [0, 0],
                  "description": "A decorative basket of herbs."
                },
                {
                  "id": "healer_counter"
            """,
            StringComparison.Ordinal);
        File.WriteAllText(areasPath, areasJson);

        ModuleSet set = ModuleLoader.Load(campaign, [modules.Root]);
        Assert.Empty(set.Diagnostics);

        Definition campDef = set.Rules!.Find(DefinitionTypes.Campaign, "vale", out _)!;
        Character hero = CreateHero(set, "Robin", "thief", climbBonus: 0, throwBonus: 0, magicBonus: 0);
        CampaignState state = CampaignRunner.NewState(set.Rules, campDef, [hero], 51);
        CampaignRunner runner = new(set.Rules, state);
        ITalesRandom random = DeterministicRandom.Shared;

        Definition goldRing = set.Rules.Find(DefinitionTypes.Item, "gold_ring", out _)!;
        state.Inventory.Add(goldRing);

        // `look at healer` still picks the exact-id object ("Healer's Basket").
        IReadOnlyList<PlayFact> lookFacts = runner.Execute("look at healer", random);
        Assert.Contains(lookFacts.OfType<TextFact>(), t => t.Text.Contains("decorative basket", StringComparison.Ordinal));

        // `give gold_ring to healer` prefers `healer_counter` because it actually accepts `give gold_ring`.
        IReadOnlyList<PlayFact> giveFacts = runner.Execute("give gold_ring to healer", random);
        Assert.DoesNotContain(giveFacts, f => f is RefusedFact);
        Assert.True(state.Variables["ring_returned"].Boolean);
    }

    private static string WriteAdventureFixture(TempModules modules)
    {
        modules.Module("rules", "ruleset");
        modules.Write("rules/stats.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 100 },
              { "type": "attribute", "id": "agi", "name": "Agility", "min": 1, "max": 100 },
              { "type": "attribute", "id": "intel", "name": "Intelligence", "min": 1, "max": 100 },
              { "type": "derived", "id": "climbing", "name": "Climbing", "value": "self.agi * 4" },
              { "type": "derived", "id": "throwing", "name": "Throwing", "value": "self.str * 4" },
              { "type": "derived", "id": "magic", "name": "Magic", "value": "self.intel * 4" },
              { "type": "derived", "id": "weapon_use", "name": "Weapon Use", "value": "self.str * 5" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": "0" },
              { "type": "track", "id": "mana", "name": "Mana", "max": "10", "min": "0" }
            ]
            """);
        modules.Write("rules/advancement.json", """
            {
              "type": "advancement", "id": "practice", "name": "Practice", "kind": "improvement",
              "improvement": {
                "immediate": true,
                "on_failure": true,
                "checks": [
                  { "skill": "climbing", "when": "true", "amount": "5", "max": "100" },
                  { "skill": "throwing", "when": "true", "amount": "5", "max": "100" },
                  { "skill": "magic", "when": "true", "amount": "5", "max": "100" },
                  { "skill": "weapon_use", "when": "true", "amount": "5", "max": "100" }
                ]
              }
            }
            """);
        modules.Write("rules/creation.json", """
            { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str", "agi", "intel"], "attribute_roll": "10", "default": true }
            """);
        modules.Write("rules/checks.json", """
            [
              { "type": "check", "id": "climb_oak", "name": "Climb Oak", "roll": "self.climbing", "skill": "climbing", "target": "45", "succeeds": "at-least" },
              { "type": "check", "id": "throw_nest", "name": "Throw at Nest", "roll": "self.throwing", "skill": "throwing", "target": "50", "succeeds": "at-least" },
              { "type": "check", "id": "swing", "name": "Weapon Swing", "roll": "self.weapon_use", "skill": "weapon_use", "target": "40", "succeeds": "at-least" }
            ]
            """);
        modules.Write("rules/combat.json", """
            [
              {
                "type": "action", "id": "sword_strike", "name": "Strike",
                "cost": { "action": 1 }, "target": "enemy",
                "check": "swing",
                "outcomes": { "success": [{ "op": "damage", "track": "hp", "amount": "15" }] }
              },
              {
                "type": "combat", "id": "skirmish", "name": "Skirmish",
                "round_seconds": 6,
                "initiative": "self.agi", "initiative_order": "highest-first",
                "initiative_by": "creature", "initiative_each": "combat",
                "budget": [{ "id": "action", "per_turn": 1 }],
                "track": "hp", "defeated": "self.hp <= 0"
              },
              {
                "type": "monster", "id": "goblin", "name": "Goblin",
                "xp": 10,
                "stats": { "str": 6, "agi": 6, "intel": 6 },
                "tracks": { "hp": 12 },
                "actions": [{ "action": "sword_strike" }]
              }
            ]
            """);
        modules.Write("rules/classes.json", """
            [
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "30" }], "actions": [{ "action": "sword_strike" }] },
              { "type": "class", "id": "thief", "name": "Thief", "levels": [{ "xp": 0, "hp": "24" }], "actions": [{ "action": "sword_strike" }] },
              { "type": "class", "id": "mage", "name": "Magic User", "levels": [{ "xp": 0, "hp": "20" }], "actions": [{ "action": "sword_strike" }] }
            ]
            """);
        modules.Write("rules/spells.json", """
            [
              {
                "type": "spell", "id": "fetch", "name": "Fetch",
                "lists": { "mage": 1 }, "range": "30 ft", "duration": "Instant", "area": "One small object", "casting_time": "1 action",
                "cost": { "mana": "5" },
                "skill": "magic",
                "field": { "target": "none", "text": "A shimmering lasso of force flickers from your fingertips." },
                "description": "Pulls a distant small object into your hand."
              }
            ]
            """);
        modules.Write("rules/items.json", """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "item", "id": "rock", "name": "Smooth Rock", "kind": "gear", "cost": 0, "currency": "gold", "weight": 1 },
              { "type": "item", "id": "gold_ring", "name": "Healer's Ring", "kind": "gear", "cost": 10, "currency": "gold", "weight": 0 },
              { "type": "item", "id": "brass_key", "name": "Brass Key", "kind": "gear", "cost": 1, "currency": "gold", "weight": 0 }
            ]
            """);

        modules.Module("art", "assets");
        modules.Write("art/healer_sprite.json", """
            { "type": "asset", "id": "healer_sprite", "media": "sheet", "file": "healer.png", "frame_size": [8, 8], "frame_count": 1, "faces": "right", "height": 0.75, "animations": { "idle": { "frames": [0], "fps": 1 } } }
            """);
        byte[] png = SolidPng(8, 8, 90, 140, 110);
        File.WriteAllBytes(Path.Combine(modules.Root, "art", "healer.png"), png);

        string campaign = modules.Module("vale", "campaign", requires: $"{Require("rules", "*")}, {Require("art", "*")}");
        modules.Write("vale/vars.json", """
            [
              { "type": "variable", "id": "ring_returned", "value_type": "boolean", "initial": false },
              { "type": "variable", "id": "box_open", "value_type": "boolean", "initial": false }
            ]
            """);
        modules.Write("vale/events.json", """
            [
              {
                "type": "event", "id": "healer_talk", "kind": "ask",
                "speaker": "Healer",
                "text": "Welcome to the glade, hero.",
                "suggested": ["ring"],
                "topics": [
                  { "keywords": ["ring", "nest"], "text": "A magpie stole my wedding ring and hid it in the oak's nest." }
                ],
                "default_text": "I mostly tend herbs here."
              },
              {
                "type": "event", "id": "ring_thanks", "kind": "text",
                "text": "Bless you! Here is the brass key to my supply strongbox."
              }
            ]
            """);
        modules.Write("vale/glade.json", """
            {
              "type": "area", "id": "glade", "name": "Healer's Glade",
              "map": ["+--+--+--+", "|        |", "+  +  +  +", "|        |", "+--+--+--+"],
              "entries": { "in": { "at": [0, 0], "facing": "east" } },
              "actors": [
                { "id": "healer", "name": "Healer", "at": [0, 1], "sprite": "art:healer_sprite", "event": "healer_talk" }
              ],
              "objects": [
                {
                  "id": "healer_oak", "name": "Healer's Oak", "at": [0, 0],
                  "aliases": ["oak", "tree", "nest"],
                  "description": "A gnarled oak with a glinting nest high in its branches.",
                  "verbs": [
                    {
                      "verb": "climb", "aliases": ["scale"], "once": true,
                      "check": "rules:climb_oak",
                      "on_success": { "text": "You scale the oak and pluck the ring from the nest!", "give": "rules:gold_ring" },
                      "on_failure": { "text": "You slip down the bark, scraping your knees — good practice, though." }
                    },
                    {
                      "verb": "throw", "once": true,
                      "requires_item": "rules:rock", "consume_item": true,
                      "missing_item_text": "You need a rock to knock the nest down.",
                      "check": "rules:throw_nest",
                      "on_success": { "text": "Your rock clips the nest and the ring tumbles into your palm!", "give": "rules:gold_ring" },
                      "on_failure": { "text": "Your stone sails wide of the nest." }
                    },
                    {
                      "verb": "cast", "once": true,
                      "requires_spell": "rules:fetch",
                      "text": "Your Fetch lasso loops around the gleaming ring and tugs it straight into your hand!",
                      "give": "rules:gold_ring"
                    }
                  ]
                },
                {
                  "id": "healer_counter", "name": "Healer's Counter", "at": [0, 0],
                  "aliases": ["counter", "healer"],
                  "verbs": [
                    {
                      "verb": "give", "once": true,
                      "requires_item": "rules:gold_ring", "consume_item": true,
                      "set": { "ring_returned": "true" },
                      "give": "rules:brass_key",
                      "event": "ring_thanks"
                    }
                  ]
                },
                {
                  "id": "strongbox", "name": "Supply Strongbox", "at": [0, 0],
                  "aliases": ["box", "chest"],
                  "verbs": [
                    {
                      "verb": "use", "once": true,
                      "requires_item": "rules:brass_key",
                      "text": "The brass lock clicks open, revealing healing draughts.",
                      "set": { "box_open": "true" }
                    }
                  ]
                }
              ]
            }
            """);
        modules.Write("vale/campaign.json", """
            { "type": "campaign", "id": "vale", "name": "Hero's Glade", "start": { "area": "glade", "entry": "in" }, "party": { "min": 1, "max": 1 } }
            """);
        return campaign;
    }

    private static Character CreateHero(ModuleSet set, string name, string classId, decimal climbBonus, decimal throwBonus, decimal magicBonus)
    {
        ITalesRandom random = DeterministicRandom.Shared;
        using ITalesRandomStream stream = random.CreateScoped(11, $"hero-{name}");
        List<ModuleDiagnostic> problems = [];
        Character hero = CharacterRules.Create(set.Rules!, Character.StampsOf(set), new CreationRequest(
            name, classId, null,
            Attributes: new Dictionary<string, decimal> { ["str"] = 10, ["agi"] = 10, ["intel"] = 10 }),
            new DiceRoller(random, stream), problems)!;
        Assert.Empty(problems);
        if (climbBonus != 0)
        {
            hero.StatBonuses["climbing"] = climbBonus;
        }

        if (throwBonus != 0)
        {
            hero.StatBonuses["throwing"] = throwBonus;
        }

        if (magicBonus != 0)
        {
            hero.StatBonuses["magic"] = magicBonus;
        }

        if (classId == "mage")
        {
            hero.Spells.Add(set.Rules!.Find(DefinitionTypes.Spell, "fetch", out _)!);
        }

        return hero;
    }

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

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        output.Write([(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length]);
        output.Write(typeBytes);
        output.Write(data);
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
        output.Write([(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc]);
    }
}
