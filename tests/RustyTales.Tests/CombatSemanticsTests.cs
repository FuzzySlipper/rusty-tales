using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Advanced combat spell semantics (#11686):
/// - switch_side (charm / mind control)
/// - transform (creature polymorph / slime)
/// - time_stop (turn freezing without corrupting turn order)
/// - set_lighting (global combat & exploration lighting / eclipse override)
/// - full save/load persistence for all four
/// </summary>
public sealed class CombatSemanticsTests
{
    [Fact]
    public void SwitchSide_CharmedEnemyAttacksFormerAlly_ThenReverts()
    {
        using TempModules scratch = new();
        string campDir = WriteSemanticsCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition combat = rules.OfType(DefinitionTypes.Combat).Single();
        Definition heroClass = rules.OfType(DefinitionTypes.Class).Single();
        Definition goblinDef = rules.OfType(DefinitionTypes.Monster).Single(m => m.Id == "goblin");

        using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(101, "sem.charm");
        DiceRoller dice = new(DeterministicRandom.Shared, stream);
        Combatant hero = MakeHero(rules, heroClass, "Mage", "p0", hp: 50);
        Combatant goblinA = MakeMonster(rules, goblinDef, "Goblin A", dice, "m0");
        Combatant goblinB = MakeMonster(rules, goblinDef, "Goblin B", dice, "m1");
        hero.Controller = CombatControlMode.Manual;

        CombatRunner runner = CombatRunner.Create(
            rules,
            combat,
            [new CombatSide("Party", [hero]), new CombatSide("Foes", [goblinA, goblinB])],
            dice);
        CombatObservation obs = runner.Start(maxRounds: 10);

        // Round 1: Hero charms Goblin A for 2 turns!
        CombatActionChoice charm = obs.PendingDecision!.Actions.Single(a => a.ActionId == "sem-rules:charm");
        obs = runner.Submit(new CombatCommand.UseAction("p0", charm.Id, ["m0"])).Observation;
        Assert.Equal(0, obs.Combatants.Single(c => c.Id == "m0").Side);
        Assert.Equal(1, obs.Combatants.Single(c => c.Id == "m0").OriginalSide);
        Assert.Contains(obs.Facts, f => f is SideSwitchedFact { Reverted: false, NewSide: 0, Rounds: 2 });

        decimal heroHpBefore = obs.Combatants.Single(c => c.Id == "p0").Tracks["hit_points"]!.Value;
        decimal goblinBHpBefore = obs.Combatants.Single(c => c.Id == "m1").Tracks["hit_points"]!.Value;

        // End Hero's Round 1 turn -> Goblin A (charmed, side 0) attacks Goblin B (side 1, 3 dmg)!
        // Goblin B (side 1) attacks Hero or Goblin A (side 0).
        obs = runner.Submit(new CombatCommand.EndTurn("p0")).Observation;
        Assert.Equal(2, obs.Round);
        Assert.Equal(goblinBHpBefore - 3m, obs.Combatants.Single(c => c.Id == "m1").Tracks["hit_points"]!.Value);
        Assert.Equal(0, obs.Combatants.Single(c => c.Id == "m0").Side); // still 1 turn left!

        // Round 2: Hero passes -> Goblin A takes its 2nd charmed turn (hits Goblin B again!) and then REVERTS to side 1!
        obs = runner.Submit(new CombatCommand.EndTurn("p0")).Observation;
        Assert.Equal(3, obs.Round);
        Assert.Equal(goblinBHpBefore - 6m, obs.Combatants.Single(c => c.Id == "m1").Tracks["hit_points"]!.Value);
        Assert.Equal(1, obs.Combatants.Single(c => c.Id == "m0").Side); // reverted!
        Assert.Contains(obs.Facts, f => f is SideSwitchedFact { Reverted: true, NewSide: 1 });

        // Round 3: Hero passes -> BOTH Goblin A and Goblin B are back on side 1 and attack Hero (not Goblin B)!
        decimal goblinBHpRound3 = obs.Combatants.Single(c => c.Id == "m1").Tracks["hit_points"]!.Value;
        decimal heroHpRound3 = obs.Combatants.Single(c => c.Id == "p0").Tracks["hit_points"]!.Value;
        obs = runner.Submit(new CombatCommand.EndTurn("p0")).Observation;
        Assert.Equal(goblinBHpRound3, obs.Combatants.Single(c => c.Id == "m1").Tracks["hit_points"]!.Value);
        Assert.Equal(heroHpRound3 - 6m, obs.Combatants.Single(c => c.Id == "p0").Tracks["hit_points"]!.Value);
        Assert.True(heroHpBefore >= heroHpRound3);
    }

    [Fact]
    public void Transform_ChangesActionsStatsAndTracks_ThenRevertsOnExpiry()
    {
        using TempModules scratch = new();
        string campDir = WriteSemanticsCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => d.Message)));

        RuleSet rules = set.Rules!;
        Definition combat = rules.OfType(DefinitionTypes.Combat).Single();
        Definition heroClass = rules.OfType(DefinitionTypes.Class).Single();
        Definition ogreDef = rules.OfType(DefinitionTypes.Monster).Single(m => m.Id == "ogre");

        using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(102, "sem.transform");
        DiceRoller dice = new(DeterministicRandom.Shared, stream);
        Combatant hero = MakeHero(rules, heroClass, "Mage", "p0", hp: 80);
        Combatant ogre = MakeMonster(rules, ogreDef, "Ogre", dice, "m0");
        hero.Controller = CombatControlMode.Manual;

        CombatRunner runner = CombatRunner.Create(
            rules,
            combat,
            [new CombatSide("Party", [hero]), new CombatSide("Foes", [ogre])],
            dice);
        CombatObservation obs = runner.Start(maxRounds: 10);

        Assert.Equal(40m, obs.Combatants.Single(c => c.Id == "m0").Tracks["hit_points"]!.Value);

        // Round 1: Hero transforms Ogre into Slime (HP 12, acid ooze 1 dmg) for 2 turns!
        CombatActionChoice slimeSpell = obs.PendingDecision!.Actions.Single(a => a.ActionId == "sem-rules:slime_spell");
        obs = runner.Submit(new CombatCommand.UseAction("p0", slimeSpell.Id, ["m0"])).Observation;

        CombatantObservation transformed = obs.Combatants.Single(c => c.Id == "m0");
        Assert.Equal("sem-rules:slime", transformed.MonsterId);
        Assert.Equal("sem-rules:slime", transformed.TransformedMonsterId);
        Assert.Equal(12m, transformed.Tracks["hit_points"]!.Value);
        Assert.Contains(obs.Facts, f => f is TransformedFact { Reverted: false, FormName: "Slime", Rounds: 2 });

        // Round 1 enemy turn: Slime hits Hero for 1 dmg (not Ogre's 10 dmg!).
        obs = runner.Submit(new CombatCommand.EndTurn("p0")).Observation;
        Assert.Equal(79m, obs.Combatants.Single(c => c.Id == "p0").Tracks["hit_points"]!.Value);
        Assert.Equal("sem-rules:slime", obs.Combatants.Single(c => c.Id == "m0").TransformedMonsterId);

        // Round 2 enemy turn: Slime hits Hero for 1 dmg again, then REVERTS to Ogre!
        obs = runner.Submit(new CombatCommand.EndTurn("p0")).Observation;
        Assert.Equal(78m, obs.Combatants.Single(c => c.Id == "p0").Tracks["hit_points"]!.Value);
        Assert.Null(obs.Combatants.Single(c => c.Id == "m0").TransformedMonsterId);
        Assert.Equal("sem-rules:ogre", obs.Combatants.Single(c => c.Id == "m0").MonsterId);
        Assert.Contains(obs.Facts, f => f is TransformedFact { Reverted: true });

        // Round 3 enemy turn: Reverted Ogre hits Hero for 10 dmg!
        obs = runner.Submit(new CombatCommand.EndTurn("p0")).Observation;
        Assert.Equal(68m, obs.Combatants.Single(c => c.Id == "p0").Tracks["hit_points"]!.Value);
    }

    [Fact]
    public void TimeStop_SkipsOtherTurnsWithoutCorruptingOrder_ThenResumes()
    {
        using TempModules scratch = new();
        string campDir = WriteSemanticsCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => d.Message)));

        RuleSet rules = set.Rules!;
        Definition combat = rules.OfType(DefinitionTypes.Combat).Single();
        Definition heroClass = rules.OfType(DefinitionTypes.Class).Single();
        Definition goblinDef = rules.OfType(DefinitionTypes.Monster).Single(m => m.Id == "goblin");

        using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(103, "sem.timestop");
        DiceRoller dice = new(DeterministicRandom.Shared, stream);
        Combatant hero = MakeHero(rules, heroClass, "Mage", "p0", hp: 50);
        Combatant goblinA = MakeMonster(rules, goblinDef, "Goblin A", dice, "m0");
        Combatant goblinB = MakeMonster(rules, goblinDef, "Goblin B", dice, "m1");
        hero.Controller = CombatControlMode.Manual;

        CombatRunner runner = CombatRunner.Create(
            rules,
            combat,
            [new CombatSide("Party", [hero]), new CombatSide("Foes", [goblinA, goblinB])],
            dice);
        CombatObservation obs = runner.Start(maxRounds: 10);

        // Round 1: Hero casts Time Stop (rounds: 2).
        CombatActionChoice timeStop = obs.PendingDecision!.Actions.Single(a => a.ActionId == "sem-rules:time_stop");
        obs = runner.Submit(new CombatCommand.UseAction("p0", timeStop.Id, ["p0"])).Observation;
        Assert.NotNull(obs.TimeStop);
        Assert.Equal(2, obs.TimeStop!.RemainingRounds);
        Assert.Contains(obs.Facts, f => f is TimeStopFact { Active: true, Rounds: 2 });

        // End Round 1 turn -> both goblins are skipped (time stopped), Hero takes 0 damage, Round 2 starts!
        obs = runner.Submit(new CombatCommand.EndTurn("p0")).Observation;
        Assert.Equal(2, obs.Round);
        Assert.Equal(50m, obs.Combatants.Single(c => c.Id == "p0").Tracks["hit_points"]!.Value);
        Assert.Equal(2, obs.Facts.OfType<TurnSkippedFact>().Count(f => f.Reason == "time stopped"));

        // Round 2: Hero acts freely; ending turn decrements 2 -> 1, goblins skipped again, Round 3 starts!
        obs = runner.Submit(new CombatCommand.EndTurn("p0")).Observation;
        Assert.Equal(3, obs.Round);
        Assert.Equal(50m, obs.Combatants.Single(c => c.Id == "p0").Tracks["hit_points"]!.Value);
        Assert.Equal(1, obs.TimeStop!.RemainingRounds);
        Assert.Equal(4, obs.Facts.OfType<TurnSkippedFact>().Count(f => f.Reason == "time stopped"));

        // Round 3: Hero ends turn -> Time Stop expires (1 -> 0) -> goblins resume acting in Round 3!
        obs = runner.Submit(new CombatCommand.EndTurn("p0")).Observation;
        Assert.Equal(4, obs.Round);
        Assert.Null(obs.TimeStop);
        Assert.Contains(obs.Facts, f => f is TimeStopFact { Active: false });
        Assert.Equal(44m, obs.Combatants.Single(c => c.Id == "p0").Tracks["hit_points"]!.Value); // 50 - 3 - 3
    }

    [Fact]
    public void EclipseLighting_ChangesLightingForDuration_AndRestoresInCombatAndExploration()
    {
        using TempModules scratch = new();
        string campDir = WriteSemanticsCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition campaignDef = rules.OfType(DefinitionTypes.Campaign).Single();
        Definition heroClass = rules.OfType(DefinitionTypes.Class).Single();
        Definition creationDef = rules.OfType(DefinitionTypes.CharacterCreation).Single();
        Character heroChar = MakeHeroCharacter(heroClass, creationDef, "Mage", hp: 50);
        heroChar.Spells.Add(rules.OfType(DefinitionTypes.Spell).Single(s => s.Id == "eclipse"));

        // 1. Exploration field spell Eclipse: darkens area, persists across SaveFile, expires after 2 steps!
        CampaignState state = CampaignRunner.NewState(rules, campaignDef, [heroChar], seed: 77);
        CampaignRunner runner = new(rules, state) { DefaultCombatControl = CombatControlMode.Manual };
        runner.Begin(DeterministicRandom.Shared);

        Assert.False(runner.Grid.IsDarkAtParty());
        Assert.False(runner.Lighting.EvaluateLighting().HasLighting);

        runner.Execute("cast 1 eclipse", DeterministicRandom.Shared);
        Assert.True(runner.Grid.IsDarkAtParty());
        AreaLighting duringEclipse = runner.Lighting.EvaluateLighting();
        Assert.True(duringEclipse.HasLighting);
        Assert.Equal(0.05f, duringEclipse.Ambient, 2);
        Assert.Equal("#1a1030", duringEclipse.Tint);

        // Save/load preserves exploration lighting override!
        string saveJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState? reloaded = SaveFile.Read(new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes(saveJson)), "eclipse.json", set, problems);
        Assert.True(reloaded is not null && problems.Count == 0, string.Join(Environment.NewLine, problems.Select(d => d.Message)));
        CampaignRunner resumed = new(rules, reloaded!) { DefaultCombatControl = CombatControlMode.Manual };
        Assert.True(resumed.Grid.IsDarkAtParty());
        Assert.Equal("#1a1030", resumed.Lighting.EvaluateLighting().Tint);

        // Step 1: still dark (1 step elapsed of 2); Step 2: expires and normal light returns!
        resumed.Execute("east", DeterministicRandom.Shared);
        Assert.True(resumed.Grid.IsDarkAtParty());
        resumed.Execute("west", DeterministicRandom.Shared);
        Assert.False(resumed.Grid.IsDarkAtParty());
        Assert.Null(resumed.State.Features.LightingOverride);

        // 2. Combat Eclipse: active for 2 full rounds, then restores!
        Definition combat = rules.OfType(DefinitionTypes.Combat).Single();
        Definition goblinDef = rules.OfType(DefinitionTypes.Monster).Single(m => m.Id == "goblin");
        using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(104, "sem.eclipse");
        DiceRoller dice = new(DeterministicRandom.Shared, stream);
        Combatant hero = MakeHero(rules, heroClass, "Mage", "p0", hp: 50);
        Combatant foe = MakeMonster(rules, goblinDef, "Goblin", dice, "m0");
        hero.Controller = CombatControlMode.Manual;

        CombatRunner live = CombatRunner.Create(rules, combat, [new CombatSide("Party", [hero]), new CombatSide("Foes", [foe])], dice);
        CombatObservation obs = live.Start(maxRounds: 10);
        Assert.Null(obs.Lighting);

        CombatActionChoice eclipseAct = obs.PendingDecision!.Actions.Single(a => a.ActionId == "sem-rules:eclipse_combat");
        obs = live.Submit(new CombatCommand.UseAction("p0", eclipseAct.Id, ["p0"])).Observation;
        Assert.NotNull(obs.Lighting);
        Assert.Equal("Eclipse", obs.Lighting!.Name);
        Assert.True(obs.Lighting.Darkness);
        Assert.Equal(2, obs.Lighting.RemainingRounds);

        // Round 1 -> Round 2 (still 2), Round 2 -> Round 3 (1), Round 3 -> Round 4 (expired -> null!)
        obs = live.Submit(new CombatCommand.EndTurn("p0")).Observation;
        Assert.Equal(2, obs.Round);
        Assert.Equal(2, obs.Lighting!.RemainingRounds);
        obs = live.Submit(new CombatCommand.EndTurn("p0")).Observation;
        Assert.Equal(3, obs.Round);
        Assert.Equal(1, obs.Lighting!.RemainingRounds);
        obs = live.Submit(new CombatCommand.EndTurn("p0")).Observation;
        Assert.Equal(4, obs.Round);
        Assert.Null(obs.Lighting);
        Assert.Contains(obs.Facts, f => f is CombatLightingFact { Active: false });
    }

    [Fact]
    public void AllFourCombatSemantics_SurviveMidCombatCampaignSaveAndLoad()
    {
        using TempModules scratch = new();
        string campDir = WriteSemanticsCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition campaignDef = rules.OfType(DefinitionTypes.Campaign).Single();
        Definition heroClass = rules.OfType(DefinitionTypes.Class).Single();
        Definition creationDef = rules.OfType(DefinitionTypes.CharacterCreation).Single();
        Character heroChar = MakeHeroCharacter(heroClass, creationDef, "Mage", hp: 80);

        CampaignState state = CampaignRunner.NewState(rules, campaignDef, [heroChar], seed: 88);
        CampaignRunner runner = new(rules, state) { DefaultCombatControl = CombatControlMode.Manual };
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("east", DeterministicRandom.Shared);
        runner.Execute("east", DeterministicRandom.Shared); // triggers ambush at (2,0)
        Assert.NotNull(state.PendingCombat);

        CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        string heroId = obs.Combatants.Single(c => c.Side == 0).Id;
        List<string> foes = obs.Combatants.Where(c => c.Side == 1).Select(c => c.Id).ToList();
        Assert.Equal(2, foes.Count);

        // Hero has 4 actions/turn in this fixture: cast Charm (on foe 0), Slime (on foe 1), Eclipse, and Time Stop!
        CombatActionChoice charm = obs.PendingDecision!.Actions.Single(a => a.ActionId == "sem-rules:charm");
        obs = runner.Fights.SubmitCombat(new CombatCommand.UseAction(heroId, charm.Id, [foes[0]]), DeterministicRandom.Shared).Observation;
        CombatActionChoice slime = obs.PendingDecision!.Actions.Single(a => a.ActionId == "sem-rules:slime_spell");
        obs = runner.Fights.SubmitCombat(new CombatCommand.UseAction(heroId, slime.Id, [foes[1]]), DeterministicRandom.Shared).Observation;
        CombatActionChoice eclipse = obs.PendingDecision!.Actions.Single(a => a.ActionId == "sem-rules:eclipse_combat");
        obs = runner.Fights.SubmitCombat(new CombatCommand.UseAction(heroId, eclipse.Id, [heroId]), DeterministicRandom.Shared).Observation;
        CombatActionChoice timeStop = obs.PendingDecision!.Actions.Single(a => a.ActionId == "sem-rules:time_stop");
        obs = runner.Fights.SubmitCombat(new CombatCommand.UseAction(heroId, timeStop.Id, [heroId]), DeterministicRandom.Shared).Observation;

        // Save mid-combat and reload!
        string saveJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState? reloaded = SaveFile.Read(new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes(saveJson)), "all4.json", set, problems);
        Assert.True(reloaded is not null && problems.Count == 0, string.Join(Environment.NewLine, problems.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        CampaignRunner resumed = new(rules, reloaded!) { DefaultCombatControl = CombatControlMode.Manual };
        CombatObservation restored = resumed.Fights.ObserveCombat(DeterministicRandom.Shared)!;

        // Verify all four states survived save/load intact!
        CombatantObservation charmedFoe = restored.Combatants.Single(c => c.Id == foes[0]);
        Assert.Equal(0, charmedFoe.Side);
        Assert.Equal(1, charmedFoe.OriginalSide);

        CombatantObservation slimedFoe = restored.Combatants.Single(c => c.Id == foes[1]);
        Assert.Equal("sem-rules:slime", slimedFoe.MonsterId);
        Assert.Equal("sem-rules:slime", slimedFoe.TransformedMonsterId);

        Assert.NotNull(restored.TimeStop);
        Assert.Equal(2, restored.TimeStop!.RemainingRounds);

        Assert.NotNull(restored.Lighting);
        Assert.Equal("Eclipse", restored.Lighting!.Name);
        Assert.True(restored.Lighting.Darkness);
    }

    [Fact]
    public void Schema_DocumentsSwitchSideTransformTimeStopAndSetLighting()
    {
        using StringWriter output = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "operations"], output, Rules.RepositoryRoot));
        string text = output.ToString();
        Assert.Contains("switch_side", text, StringComparison.Ordinal);
        Assert.Contains("transform", text, StringComparison.Ordinal);
        Assert.Contains("time_stop", text, StringComparison.Ordinal);
        Assert.Contains("set_lighting", text, StringComparison.Ordinal);
    }

    private static Character MakeHeroCharacter(Definition cls, Definition? creation, string name, decimal hp)
    {
        Character ch = new()
        {
            Name = name,
            Modules = [],
            Race = null,
            Creation = creation ?? cls,
        };
        ch.Levels.Add(new LevelTaken(cls, hp, []));
        ch.Attributes["dex"] = 18;
        return ch;
    }

    private static Combatant MakeHero(RuleSet rules, Definition cls, string name, string id, decimal hp)
    {
        Character ch = MakeHeroCharacter(cls, null, name, hp);
        Combatant c = Combatant.FromCharacter(rules, ch);
        c.Creature.Track("hit_points").Max = hp;
        c.Creature.Track("hit_points").Current = hp;
        return new Combatant(c.Name, c.Creature, c.Uses, id) { Side = 0 };
    }

    private static Combatant MakeMonster(RuleSet rules, Definition monster, string name, DiceRoller dice, string id)
    {
        Combatant c = Combatant.FromMonster(rules, monster, name, new Evaluator(rules, dice));
        return new Combatant(c.Name, c.Creature, c.Uses, id) { Side = 1 };
    }

    private static string WriteSemanticsCampaign(TempModules scratch)
    {
        scratch.Module("sem-rules", "ruleset");
        scratch.Write("sem-rules/stats.json", """
            [
              { "type": "attribute", "id": "dex", "name": "Dexterity", "min": 3, "max": 20, "default": 10 },
              { "type": "track", "id": "hit_points", "name": "Hit Points", "min": 0, "max": "80" },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": [ "dex" ], "method": "roll", "attribute_roll": "10" }
            ]
            """);
        scratch.Write("sem-rules/classes.json", """
            [
              {
                "type": "class",
                "id": "mage",
                "name": "Mage",
                "levels": [ { "xp": 0 } ],
                "actions": [
                  { "action": "charm", "name": "Charm" },
                  { "action": "slime_spell", "name": "Slime" },
                  { "action": "time_stop", "name": "Time Stop" },
                  { "action": "eclipse_combat", "name": "Eclipse" },
                  { "action": "strike", "name": "Strike" }
                ]
              }
            ]
            """);
        scratch.Write("sem-rules/monsters.json", """
            [
              {
                "type": "monster",
                "id": "goblin",
                "name": "Goblin",
                "stats": { "dex": 8 },
                "tracks": { "hit_points": "30" },
                "xp": 10,
                "actions": [ { "action": "goblin_hit", "name": "Scratch" } ]
              },
              {
                "type": "monster",
                "id": "ogre",
                "name": "Ogre",
                "stats": { "dex": 6 },
                "tracks": { "hit_points": "40" },
                "xp": 50,
                "actions": [ { "action": "ogre_club", "name": "Heavy Club" } ]
              },
              {
                "type": "monster",
                "id": "slime",
                "name": "Slime",
                "stats": { "dex": 4 },
                "tracks": { "hit_points": "12" },
                "xp": 5,
                "actions": [ { "action": "acid_ooze", "name": "Acid Ooze" } ]
              }
            ]
            """);
        scratch.Write("sem-rules/actions.json", """
            [
              {
                "type": "action",
                "id": "charm",
                "name": "Charm",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [ { "op": "switch_side", "side": "actor", "rounds": "2" } ]
              },
              {
                "type": "action",
                "id": "slime_spell",
                "name": "Slime",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [ { "op": "transform", "monster": "slime", "rounds": "2", "tracks": "replace" } ]
              },
              {
                "type": "action",
                "id": "time_stop",
                "name": "Time Stop",
                "cost": { "action": 1 },
                "target": "self",
                "always": [ { "op": "time_stop", "rounds": "2", "affects": "others" } ]
              },
              {
                "type": "action",
                "id": "eclipse_combat",
                "name": "Eclipse",
                "cost": { "action": 1 },
                "target": "self",
                "always": [ { "op": "set_lighting", "name": "Eclipse", "ambient": "0.05", "tint": "#1a1030", "darkness": true, "sun": "0", "rounds": "2" } ]
              },
              {
                "type": "action",
                "id": "strike",
                "name": "Strike",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [ { "op": "damage", "amount": "2" } ]
              },
              {
                "type": "action",
                "id": "goblin_hit",
                "name": "Scratch",
                "cost": { "action": 4 },
                "target": "enemy",
                "always": [ { "op": "damage", "amount": "3" } ]
              },
              {
                "type": "action",
                "id": "ogre_club",
                "name": "Heavy Club",
                "cost": { "action": 4 },
                "target": "enemy",
                "always": [ { "op": "damage", "amount": "10" } ]
              },
              {
                "type": "action",
                "id": "acid_ooze",
                "name": "Acid Ooze",
                "cost": { "action": 4 },
                "target": "enemy",
                "always": [ { "op": "damage", "amount": "1" } ]
              }
            ]
            """);
        scratch.Write("sem-rules/spells.json", """
            [
              {
                "type": "spell",
                "id": "eclipse",
                "name": "Eclipse",
                "lists": { "mage": 1 },
                "range": "global",
                "duration": "2 steps",
                "area": "world",
                "casting_time": "1 action",
                "field": {
                  "target": "none",
                  "operations": [
                    { "op": "set_lighting", "name": "Eclipse", "ambient": "0.05", "tint": "#1a1030", "darkness": true, "sun": "0", "duration_steps": "2" }
                  ]
                },
                "description": "Blots out the sun."
              }
            ]
            """);
        scratch.Write("sem-rules/combat.json", """
            [
              {
                "type": "combat",
                "id": "skirmish",
                "name": "Skirmish",
                "initiative": "self.dex",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "round_seconds": 6,
                "budget": [ { "id": "action", "per_turn": 4 } ],
                "track": "hit_points",
                "defeated": "self.hit_points <= 0"
              }
            ]
            """);
        scratch.Write("sem-rules/encounters.json", """
            [
              {
                "type": "encounter",
                "id": "duo",
                "name": "Goblin Duo",
                "monsters": [ { "monster": "goblin", "count": "2" } ]
              }
            ]
            """);

        scratch.Module("sem-art", "assets");
        string campDir = scratch.Module("sem-camp", "campaign", requires: """{ "id": "sem-rules", "version": "^0.1.0" }, { "id": "sem-art", "version": "^0.1.0" }""");
        scratch.Write("sem-camp/campaign.json", """
            [
              {
                "type": "campaign",
                "id": "probe",
                "name": "Semantics Probe",
                "party": { "min": 1, "max": 4 },
                "start": { "area": "room", "entry": "start" }
              }
            ]
            """);
        scratch.Write("sem-camp/areas.json", """
            [
              {
                "type": "area",
                "id": "room",
                "name": "Room",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": {
                  "start": { "at": [0, 0], "facing": "east" }
                },
                "triggers": [ { "at": [2, 0], "event": "ambush" } ]
              }
            ]
            """);
        scratch.Write("sem-camp/events.json", """
            [
              {
                "type": "event",
                "id": "ambush",
                "kind": "combat",
                "combat": "sem-rules:skirmish",
                "encounter": "sem-rules:duo"
              }
            ]
            """);
        return campDir;
    }
}
