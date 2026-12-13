using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Grids;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Persistent combat cell fields and Dispel Field (#11685):
/// - place_field with kind, cells/radius/shape, duration in rounds, owner side, on_enter/on_round_start/on_turn_start/on_turn_end, blocks_movement, blocks_sight
/// - dispel_field clearing matching fields and acting as a clean no-op when none are present
/// - live combat Capture/Restore and full campaign SaveFile round-trip
/// </summary>
public sealed class CombatFieldsTests
{
    [Fact]
    public void PersistentField_PersistsNRounds_TriggersOnEntryAndRoundStart_AndExpires()
    {
        using TempModules scratch = new();
        string campDir = WriteFieldCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition combat = rules.OfType(DefinitionTypes.Combat).Single();
        Definition heroClass = rules.OfType(DefinitionTypes.Class).Single();
        Definition goblinDef = rules.OfType(DefinitionTypes.Monster).Single(m => m.Id == "goblin");

        using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(43, "fields.entry");
        DiceRoller dice = new(DeterministicRandom.Shared, stream);
        Combatant hero = MakeHero(rules, heroClass, "Mage", "p0", hp: 40);
        Combatant foeA = MakeMonster(rules, goblinDef, "Goblin A", dice, "m0");
        Combatant foeB = MakeMonster(rules, goblinDef, "Goblin B", dice, "m1");
        hero.Controller = CombatControlMode.Manual;
        foeA.Controller = CombatControlMode.Manual;
        foeB.Controller = CombatControlMode.Manual;

        CombatRunner runner = CombatRunner.Create(
            rules,
            combat,
            [new CombatSide("Party", [hero]), new CombatSide("Foes", [foeA, foeB])],
            dice);
        CombatObservation obs = runner.Start(maxRounds: 10);

        // Place hero at (1,2), foeA at (3,2), foeB at (5,2) for deterministic step-in test.
        hero.Creature.Position = new Cell(1, 2);
        foeA.Creature.Position = new Cell(3, 2);
        foeB.Creature.Position = new Cell(5, 2);

        // Round 1: Hero casts Fire Field (rounds: 2, radius: 1) centered on foeA (3,2),
        // covering (2..4, 1..3) so foeB stepping from (5,2) -> (4,2) enters it!
        Assert.Equal("p0", obs.ActiveActorId);
        CombatActionChoice fireField = obs.PendingDecision!.Actions.Single(a => a.ActionId == "field-rules:fire_field");
        CombatCommandResult castRes = runner.Submit(new CombatCommand.UseAction("p0", fireField.Id, ["m0"]));
        Assert.True(castRes.Accepted, castRes.Reason);
        obs = castRes.Observation;

        CellFieldObservation placed = Assert.Single(obs.ActiveFields);
        Assert.Equal("fire", placed.Kind);
        Assert.Equal("Fire Field", placed.Name);
        Assert.Equal(2, placed.RemainingRounds);
        Assert.Equal(0, placed.OwnerSide);
        Assert.Contains(new Cell(3, 2), placed.Cells);
        Assert.Contains(new Cell(4, 2), placed.Cells);
        Assert.Contains(obs.Facts, fact => fact is CellFieldPlacedFact pf && pf.FieldKind == "fire");

        // End hero's turn.
        obs = runner.Submit(new CombatCommand.EndTurn("p0")).Observation;

        // foeA stays put at (3,2) and ends turn.
        Assert.Equal("m0", obs.ActiveActorId);
        Assert.Equal(30m, obs.Combatants.Single(c => c.Id == "m0").Tracks["hit_points"]!.Value);
        obs = runner.Submit(new CombatCommand.EndTurn("m0")).Observation;

        // foeB steps from (5,2) into (4,2), triggering on_enter (4 fire damage)!
        Assert.Equal("m1", obs.ActiveActorId);
        Assert.Equal(30m, obs.Combatants.Single(c => c.Id == "m1").Tracks["hit_points"]!.Value);
        CombatActionChoice stepAction = obs.PendingDecision!.Actions.Single(a => a.ActionId == "field-rules:step");
        CombatCommandResult moveRes = runner.Submit(new CombatCommand.UseAction("m1", stepAction.Id, ["p0"]));
        Assert.True(moveRes.Accepted, moveRes.Reason);
        obs = moveRes.Observation;
        Assert.Equal(new Cell(4, 2), obs.Combatants.Single(c => c.Id == "m1").Position);

        Assert.Equal(26m, obs.Combatants.Single(c => c.Id == "m1").Tracks["hit_points"]!.Value);
        Assert.Contains(obs.Facts, fact => fact is CellFieldTriggeredFact tf && tf.Who == "Goblin B" && tf.Trigger == "entered");

        // End foeB's turn -> Round 1 finishes (PlacedRound == 1, so RemainingRounds stays 2), Round 2 begins!
        // Round 2 start triggers on_round_start (3 fire damage) on BOTH foeA (3,2) and foeB (4,2)!
        obs = runner.Submit(new CombatCommand.EndTurn("m1")).Observation;
        Assert.Equal(2, obs.Round);
        Assert.Equal(27m, obs.Combatants.Single(c => c.Id == "m0").Tracks["hit_points"]!.Value); // 30 - 3
        Assert.Equal(23m, obs.Combatants.Single(c => c.Id == "m1").Tracks["hit_points"]!.Value); // 26 - 3
        Assert.Equal(2, Assert.Single(obs.ActiveFields).RemainingRounds);

        // Pass all turns in Round 2 -> End of Round 2 decrements RemainingRounds 2 -> 1 -> Round 3 begins!
        obs = runner.Submit(new CombatCommand.EndTurn("p0")).Observation;
        obs = runner.Submit(new CombatCommand.EndTurn("m0")).Observation;
        obs = runner.Submit(new CombatCommand.EndTurn("m1")).Observation;
        Assert.Equal(3, obs.Round);
        Assert.Equal(24m, obs.Combatants.Single(c => c.Id == "m0").Tracks["hit_points"]!.Value); // 27 - 3
        Assert.Equal(20m, obs.Combatants.Single(c => c.Id == "m1").Tracks["hit_points"]!.Value); // 23 - 3
        Assert.Equal(1, Assert.Single(obs.ActiveFields).RemainingRounds);

        // Pass all turns in Round 3 -> End of Round 3 decrements 1 -> 0 -> field EXPIRES!
        // Round 4 begins with NO active fields and NO further round-start damage!
        obs = runner.Submit(new CombatCommand.EndTurn("p0")).Observation;
        obs = runner.Submit(new CombatCommand.EndTurn("m0")).Observation;
        obs = runner.Submit(new CombatCommand.EndTurn("m1")).Observation;
        Assert.Equal(4, obs.Round);
        Assert.Empty(obs.ActiveFields);
        Assert.Contains(obs.Facts, fact => fact is CellFieldExpiredFact ef && ef.FieldKind == "fire");
        Assert.Equal(24m, obs.Combatants.Single(c => c.Id == "m0").Tracks["hit_points"]!.Value);
        Assert.Equal(20m, obs.Combatants.Single(c => c.Id == "m1").Tracks["hit_points"]!.Value);
    }

    [Fact]
    public void DispelField_RemovesField_AndSecondDispelIsNoOp()
    {
        using TempModules scratch = new();
        string campDir = WriteFieldCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => d.Message)));

        RuleSet rules = set.Rules!;
        Definition combat = rules.OfType(DefinitionTypes.Combat).Single();
        Definition heroClass = rules.OfType(DefinitionTypes.Class).Single();
        Definition goblinDef = rules.OfType(DefinitionTypes.Monster).Single(m => m.Id == "goblin");

        using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(44, "fields.dispel");
        DiceRoller dice = new(DeterministicRandom.Shared, stream);

        Combatant hero = MakeHero(rules, heroClass, "Mage", "p0", hp: 40);
        Combatant foe = MakeMonster(rules, goblinDef, "Goblin", dice, "m0");
        hero.Controller = CombatControlMode.Manual;
        foe.Controller = CombatControlMode.Manual;

        CombatRunner runner = CombatRunner.Create(
            rules,
            combat,
            [new CombatSide("Party", [hero]), new CombatSide("Foes", [foe])],
            dice);
        CombatObservation obs = runner.Start(maxRounds: 10);
        hero.Creature.Position = new Cell(1, 2);
        foe.Creature.Position = new Cell(4, 2);

        // Round 1: Place Fire Field.
        CombatActionChoice fireField = obs.PendingDecision!.Actions.Single(a => a.ActionId == "field-rules:fire_field");
        obs = runner.Submit(new CombatCommand.UseAction("p0", fireField.Id, ["m0"])).Observation;
        Assert.Single(obs.ActiveFields);
        obs = runner.Submit(new CombatCommand.EndTurn("p0")).Observation;
        obs = runner.Submit(new CombatCommand.EndTurn("m0")).Observation;

        // Round 2: Dispel Field removes it cleanly.
        CombatActionChoice dispel = obs.PendingDecision!.Actions.Single(a => a.ActionId == "field-rules:dispel_field");
        CombatCommandResult dispel1 = runner.Submit(new CombatCommand.UseAction("p0", dispel.Id, ["m0"]));
        Assert.True(dispel1.Accepted, dispel1.Reason);
        Assert.Empty(dispel1.Observation.ActiveFields);
        CellFieldDispelledFact firstFact = dispel1.Observation.Facts.OfType<CellFieldDispelledFact>().Last();
        Assert.NotEmpty(firstFact.ClearedCells);
        Assert.Contains("Fire Field", firstFact.FieldNames);

        // Round 3: second dispel is a clean no-op.
        obs = runner.Submit(new CombatCommand.EndTurn("p0")).Observation;
        obs = runner.Submit(new CombatCommand.EndTurn("m0")).Observation;
        CombatActionChoice dispelAgain = obs.PendingDecision!.Actions.Single(a => a.ActionId == "field-rules:dispel_field");
        CombatCommandResult dispel2 = runner.Submit(new CombatCommand.UseAction("p0", dispelAgain.Id, ["m0"]));
        Assert.True(dispel2.Accepted, dispel2.Reason);
        Assert.Empty(dispel2.Observation.ActiveFields);
        CellFieldDispelledFact secondFact = dispel2.Observation.Facts.OfType<CellFieldDispelledFact>().Last();
        Assert.Empty(secondFact.ClearedCells);
        Assert.Contains("none are present", secondFact.Describe(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EnergyWallField_BlocksMovementAndSight_UntilDispelled()
    {
        using TempModules scratch = new();
        string campDir = WriteFieldCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => d.Message)));

        RuleSet rules = set.Rules!;
        Definition combat = rules.OfType(DefinitionTypes.Combat).Single();
        Definition heroClass = rules.OfType(DefinitionTypes.Class).Single();
        Definition goblinDef = rules.OfType(DefinitionTypes.Monster).Single(m => m.Id == "goblin");

        using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(45, "fields.barrier");
        DiceRoller dice = new(DeterministicRandom.Shared, stream);

        Combatant hero = MakeHero(rules, heroClass, "Mage", "p0", hp: 40);
        Combatant foe = MakeMonster(rules, goblinDef, "Goblin", dice, "m0");
        hero.Controller = CombatControlMode.Manual;
        foe.Controller = CombatControlMode.Manual;

        CombatRunner runner = CombatRunner.Create(
            rules,
            combat,
            [new CombatSide("Party", [hero]), new CombatSide("Foes", [foe])],
            dice);
        CombatObservation obs = runner.Start(maxRounds: 10);
        hero.Creature.Position = new Cell(1, 2);
        foe.Creature.Position = new Cell(4, 2);

        // Cast Energy Wall covering x=2 across y=0..4, separating hero (1,2) from foe (4,2).
        CombatActionChoice wallAction = obs.PendingDecision!.Actions.Single(a => a.ActionId == "field-rules:energy_wall");
        CombatCommandResult wallRes = runner.Submit(new CombatCommand.UseAction("p0", wallAction.Id, ["m0"]));
        Assert.True(wallRes.Accepted, wallRes.Reason);
        CellFieldObservation wall = Assert.Single(wallRes.Observation.ActiveFields);
        Assert.True(wall.BlocksMovement);
        Assert.True(wall.BlocksSight);
        Assert.Contains(new Cell(2, 2), wall.Cells);

        obs = runner.Submit(new CombatCommand.EndTurn("p0")).Observation;

        // Goblin at (4,2) cannot see hero at (1,2) through the opaque wall (bolt unavailable),
        // and cannot move onto (2,2).
        Assert.Equal("m0", obs.ActiveActorId);
        Assert.DoesNotContain(obs.PendingDecision!.Actions, action => action.ActionId == "field-rules:bolt" && action.Targets.Any(t => t.Id == "p0"));
        Assert.DoesNotContain(obs.PendingDecision.Moves, move => move.Destination == new Cell(2, 2));

        // End goblin turn -> hero dispels the wall (with all: true).
        obs = runner.Submit(new CombatCommand.EndTurn("m0")).Observation;
        CombatActionChoice dispelAll = obs.PendingDecision!.Actions.Single(a => a.ActionId == "field-rules:dispel_all");
        CombatCommandResult dispelRes = runner.Submit(new CombatCommand.UseAction("p0", dispelAll.Id, ["p0"]));
        Assert.True(dispelRes.Accepted, dispelRes.Reason);
        Assert.Empty(dispelRes.Observation.ActiveFields);

        // Next goblin turn: line of sight and bolt targeting hero are restored!
        obs = runner.Submit(new CombatCommand.EndTurn("p0")).Observation;
        Assert.Contains(obs.PendingDecision!.Actions, action => action.ActionId == "field-rules:bolt" && action.Targets.Any(t => t.Id == "p0"));
    }

    [Fact]
    public void PersistentFields_SurviveCampaignSaveAndLoad()
    {
        using TempModules scratch = new();
        string campDir = WriteFieldCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition campaignDef = rules.OfType(DefinitionTypes.Campaign).Single();
        Definition heroClass = rules.OfType(DefinitionTypes.Class).Single();
        Definition creationDef = rules.OfType(DefinitionTypes.CharacterCreation).Single();
        Character heroChar = MakeHeroCharacter(heroClass, creationDef, "Mage", hp: 40);
        CampaignState state = CampaignRunner.NewState(rules, campaignDef, [heroChar], seed: 55);
        CampaignRunner runner = new(rules, state) { DefaultCombatControl = CombatControlMode.Manual };
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("east", DeterministicRandom.Shared); // enters combat event
        Assert.NotNull(state.PendingCombat);

        CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        string heroId = obs.Combatants.First(c => c.Side == 0).Id;
        string foeId = obs.Combatants.First(c => c.Side == 1).Id;
        Assert.Equal(heroId, obs.ActiveActorId);

        // Cast Fire Field (rounds: 2) on foe.
        CombatActionChoice fireField = obs.PendingDecision!.Actions.Single(a => a.ActionId == "field-rules:fire_field");
        CampaignCombatCommandResult castRes = runner.Fights.SubmitCombat(new CombatCommand.UseAction(heroId, fireField.Id, [foeId]), DeterministicRandom.Shared);
        Assert.True(castRes.Accepted, castRes.Reason);
        Assert.Single(castRes.Observation.ActiveFields);
        Assert.Equal(2, castRes.Observation.ActiveFields[0].RemainingRounds);

        // Save campaign mid-combat and reload from JSON!
        string saveJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(new ReadOnlyMemory<byte>(System.Text.Encoding.UTF8.GetBytes(saveJson)), "memory.json", set, problems);
        Assert.True(loaded is not null && problems.Count == 0, string.Join(Environment.NewLine, problems.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        CampaignRunner resumed = new(rules, loaded!) { DefaultCombatControl = CombatControlMode.Manual };
        Assert.NotNull(resumed.State.PendingCombat);
        CombatObservation restoredObs = resumed.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        CellFieldObservation restoredField = Assert.Single(restoredObs.ActiveFields);
        Assert.Equal("fire", restoredField.Kind);
        Assert.Equal(2, restoredField.RemainingRounds);

        // End hero's turn -> foe steps within the radius-1 fire field (on_enter: 4 dmg) -> Round 2 starts (on_round_start: 3 dmg)!
        decimal foeHpBefore = restoredObs.Combatants.Single(c => c.Id == foeId).Tracks["hit_points"]!.Value;
        CombatObservation round2Obs = resumed.Fights.SubmitCombat(new CombatCommand.EndTurn(heroId), DeterministicRandom.Shared).Observation;
        Assert.Equal(2, round2Obs.Round);
        Assert.Equal(foeHpBefore - 7m, round2Obs.Combatants.Single(c => c.Id == foeId).Tracks["hit_points"]!.Value);
        Assert.Contains(round2Obs.Facts, fact => fact is CellFieldTriggeredFact { Trigger: "entered" });
        Assert.Contains(round2Obs.Facts, fact => fact is CellFieldTriggeredFact { Trigger: "round start" });
    }

    [Fact]
    public void Schema_DocumentsPlaceFieldAndDispelField()
    {
        using StringWriter output = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "operations"], output, Rules.RepositoryRoot));
        string text = output.ToString();
        Assert.Contains("place_field", text, StringComparison.Ordinal);
        Assert.Contains("dispel_field", text, StringComparison.Ordinal);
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
        return new Combatant(c.Name, c.Creature, c.Uses, id) { Side = 0 };
    }

    private static Combatant MakeMonster(RuleSet rules, Definition monster, string name, DiceRoller dice, string id)
    {
        Combatant c = Combatant.FromMonster(rules, monster, name, new Evaluator(rules, dice));
        return new Combatant(c.Name, c.Creature, c.Uses, id) { Side = 1 };
    }

    private static string WriteFieldCampaign(TempModules scratch)
    {
        scratch.Module("field-rules", "ruleset");
        scratch.Write("field-rules/stats.json", """
            [
              { "type": "attribute", "id": "dex", "name": "Dexterity", "min": 3, "max": 20, "default": 10 },
              { "type": "track", "id": "hit_points", "name": "Hit Points", "min": 0, "max": "40" },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": [ "dex" ], "method": "roll", "attribute_roll": "10" }
            ]
            """);
        scratch.Write("field-rules/classes.json", """
            [
              {
                "type": "class",
                "id": "mage",
                "name": "Mage",
                "levels": [ { "xp": 0 } ],
                "actions": [
                  { "action": "fire_field", "name": "Fire Field" },
                  { "action": "energy_wall", "name": "Energy Wall" },
                  { "action": "dispel_field", "name": "Dispel Field" },
                  { "action": "dispel_all", "name": "Dispel All" },
                  { "action": "bolt", "name": "Bolt" },
                  { "action": "step", "name": "Step" }
                ]
              }
            ]
            """);
        scratch.Write("field-rules/monsters.json", """
            [
              {
                "type": "monster",
                "id": "goblin",
                "name": "Goblin",
                "stats": { "dex": 8 },
                "tracks": { "hit_points": "30" },
                "xp": 10,
                "actions": [
                  { "action": "bolt", "name": "Bolt" },
                  { "action": "step", "name": "Step" }
                ]
              }
            ]
            """);
        scratch.Write("field-rules/actions.json", """
            [
              {
                "type": "action",
                "id": "fire_field",
                "name": "Fire Field",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "8",
                "always": [
                  {
                    "op": "place_field",
                    "kind": "fire",
                    "name": "Fire Field",
                    "rounds": "2",
                    "radius": "1",
                    "color": "#ff6622",
                    "on_enter": [ { "op": "damage", "amount": "4", "damage_type": "fire" } ],
                    "on_round_start": [ { "op": "damage", "amount": "3", "damage_type": "fire" } ]
                  }
                ]
              },
              {
                "type": "action",
                "id": "energy_wall",
                "name": "Energy Wall",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "8",
                "always": [
                  {
                    "op": "place_field",
                    "kind": "energy",
                    "name": "Energy Wall",
                    "rounds": "3",
                    "at": "self",
                    "cells": [[1, -2], [1, -1], [1, 0], [1, 1], [1, 2]],
                    "blocks_movement": true,
                    "blocks_sight": true,
                    "color": "#44ccff"
                  }
                ]
              },
              {
                "type": "action",
                "id": "dispel_field",
                "name": "Dispel Field",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "8",
                "always": [
                  { "op": "dispel_field", "radius": "2" }
                ]
              },
              {
                "type": "action",
                "id": "dispel_all",
                "name": "Dispel All",
                "cost": { "action": 1 },
                "target": "self",
                "always": [
                  { "op": "dispel_field", "all": true }
                ]
              },
              {
                "type": "action",
                "id": "bolt",
                "name": "Bolt",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "6",
                "always": [ { "op": "damage", "amount": "2" } ]
              },
              {
                "type": "action",
                "id": "step",
                "name": "Step",
                "cost": { "move": 1 },
                "target": "enemy",
                "always": [ { "op": "move", "distance": "1" } ]
              }
            ]
            """);
        scratch.Write("field-rules/combat.json", """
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
                "budget": [ { "id": "action", "per_turn": 1 }, { "id": "move", "per_turn": 1 } ],
                "track": "hit_points",
                "defeated": "self.hit_points <= 0",
                "field": { "width": 7, "height": 5 }
              }
            ]
            """);
        scratch.Write("field-rules/encounters.json", """
            [
              {
                "type": "encounter",
                "id": "goblin_ambush",
                "name": "Goblin Ambush",
                "monsters": [ { "monster": "goblin", "count": "1" } ]
              }
            ]
            """);

        scratch.Module("field-art", "assets");
        string campDir = scratch.Module("field-camp", "campaign", requires: """{ "id": "field-rules", "version": "^0.1.0" }, { "id": "field-art", "version": "^0.1.0" }""");
        scratch.Write("field-camp/campaign.json", """
            [
              {
                "type": "campaign",
                "id": "probe",
                "name": "Field Probe",
                "party": { "min": 1, "max": 4 },
                "start": { "area": "room", "entry": "start" }
              }
            ]
            """);
        scratch.Write("field-camp/areas.json", """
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
                "triggers": [ { "at": [1, 0], "event": "ambush" } ]
              }
            ]
            """);
        scratch.Write("field-camp/events.json", """
            [
              {
                "type": "event",
                "id": "ambush",
                "kind": "combat",
                "combat": "field-rules:skirmish",
                "encounter": "field-rules:goblin_ambush"
              }
            ]
            """);
        return campDir;
    }
}
