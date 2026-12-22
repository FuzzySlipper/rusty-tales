using System.Text;
using System.Text.Json;
using RustyTales.Core.Authoring;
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
using static RustyTales.Tests.TempModules;

namespace RustyTales.Tests;

public sealed class ExplorationStepTests
{
    [Fact]
    public void StepClockDurationStepsConditionAndItemStepTicksPersistAcrossSaveLoad()
    {
        using TempModules modules = new();
        WriteStepRuleset(modules);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("tale/module.json", """
            { "format": 1, "id": "tale", "kind": "campaign", "version": "0.1.0", "title": "Step Clock Tale",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("tale/campaign.json", """
            { "type": "campaign", "id": "tale", "name": "Step Clock Tale",
              "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 1 } }
            """);
        modules.Write("tale/hall.json", """
            { "type": "area", "id": "hall", "name": "Hall",
              "map": [
                "+--+--+--+--+",
                "|           |",
                "+--+--+--+--+"
              ],
              "entries": { "in": { "at": [0, 0], "facing": "east" } } }
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;

        List<ModuleDiagnostic> problems = [];
        Character hero = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Kael", "rules:mage", null, Attributes: new Dictionary<string, decimal> { ["mind"] = 14 }),
            new DiceRoller(DeterministicRandom.Shared, 1, "test.hero"),
            problems)!;
        Assert.Empty(problems);
        Assert.True(CharacterRules.SetSpells(rules, hero, ["rules:lantern_light"], problems));
        hero.Tracks["hp"].Current = 12;
        hero.Tracks["hp"].Max = 20;

        Definition poisoned = rules.Find(DefinitionTypes.Condition, "rules:poisoned", out _)!;
        Definition lit = rules.Find(DefinitionTypes.Condition, "rules:lit", out _)!;
        Definition regenRing = rules.Find(DefinitionTypes.Item, "rules:regen_ring", out _)!;
        hero.ActiveConditions.Apply(poisoned);
        hero.Equipment.Add(ItemCopy.Default(regenRing));

        CampaignState state = CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "tale", out _)!, [hero], 12);
        hero = state.Party[0];
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Cast lantern_light (duration_steps = 2).
        List<PlayFact> cast = runner.Execute("cast 1 rules:lantern_light", DeterministicRandom.Shared);
        Assert.Single(cast.OfType<SpellCastFact>());
        Assert.Contains(lit, hero.Conditions);
        Assert.True(hero.ActiveConditions.TryGetExpirySteps(lit, out long litSteps));
        Assert.Equal(2, litSteps);

        // Step 1: poisoned (-1 HP) + regen_ring (+2 HP) => 13 HP; lit still active (expires at step 2).
        List<PlayFact> step1 = runner.Execute("forward", DeterministicRandom.Shared);
        Assert.Equal(1, state.ElapsedSteps);
        Assert.Equal(13, hero.Tracks["hp"].Current);
        Assert.Contains(lit, hero.Conditions);

        // Save and reload preserves ElapsedSteps and ConditionExpirySteps.
        string saveJson = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restored = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "steps.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        Assert.Equal(1, restored.ElapsedSteps);
        Assert.True(restored.Party[0].ActiveConditions.TryGetExpirySteps(lit, out long restoredSteps));
        Assert.Equal(2, restoredSteps);

        // Step 2: ticks again (14 HP) and expires lit condition!
        CampaignRunner resumed = new(rules, restored);
        List<PlayFact> step2 = resumed.Execute("forward", DeterministicRandom.Shared);
        Assert.Equal(2, restored.ElapsedSteps);
        Assert.Equal(14, restored.Party[0].Tracks["hp"].Current);
        Assert.DoesNotContain(lit, restored.Party[0].Conditions);
        Assert.Contains(step2.OfType<SceneConditionFact>(), f => !f.Applied && f.Condition == "Lit");
    }

    [Fact]
    public void DarknessAntiMagicAndSpinnerHazardsBehaveAsAuthored()
    {
        using TempModules modules = new();
        WriteStepRuleset(modules);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("tale/module.json", """
            { "format": 1, "id": "tale", "kind": "campaign", "version": "0.1.0", "title": "Hazards Tale",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("tale/campaign.json", """
            { "type": "campaign", "id": "tale", "name": "Hazards Tale",
              "start": { "area": "maze", "entry": "in" }, "party": { "min": 1, "max": 1 } }
            """);
        modules.Write("tale/maze.json", """
            [
              { "type": "encounter", "id": "slime_enc", "name": "Slime", "members": [{ "character": "rules:slime", "count": "1" }] },
              { "type": "event", "id": "am_fight", "kind": "combat", "encounter": "slime_enc", "combat": "rules:standard" },
              {
                "type": "area", "id": "maze", "name": "Hazard Maze",
                "map": [
                  "+--+--+--+--+",
                  "|           |",
                  "+--+--+--+--+"
                ],
                "cells": [
                  { "at": [1, 0], "darkness": true },
                  { "at": [2, 0], "antimagic": true },
                  { "at": [3, 0], "spinner": true }
                ],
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
            new CreationRequest("Kael", "rules:mage", null, Attributes: new Dictionary<string, decimal> { ["mind"] = 14 }),
            new DiceRoller(DeterministicRandom.Shared, 1, "test.hero"),
            problems)!;
        Assert.Empty(problems);
        Assert.True(CharacterRules.SetSpells(rules, hero, ["rules:lantern_light", "rules:spark"], problems));

        CampaignState state = CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "tale", out _)!, [hero], 77);
        CampaignRunner runner = new(rules, state) { DefaultCombatControl = CombatControlMode.Manual };
        runner.Begin(DeterministicRandom.Shared);

        // Step east into [1, 0] darkness: pitch dark without light!
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.True(runner.Grid.IsDarkAtParty());
        LookFact darkLook = Assert.Single(runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.True(darkLook.Dark);
        Assert.Contains("pitch dark", darkLook.Describe());

        // Cast lantern_light ("light" + "magic" tags): illuminates darkness immediately!
        runner.Execute("cast 1 rules:lantern_light", DeterministicRandom.Shared);
        Assert.False(runner.Grid.IsDarkAtParty());
        LookFact litLook = Assert.Single(runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.False(litLook.Dark);
        Assert.NotEmpty(litLook.Sides);

        // Step east into [2, 0] anti-magic: dispels lantern_light and blocks casting!
        List<PlayFact> enterAm = runner.Execute("east", DeterministicRandom.Shared);
        Assert.True(runner.Grid.IsAntiMagicAtParty());
        Assert.Contains(enterAm.OfType<SceneConditionFact>(), f => !f.Applied && f.Condition == "Lit");
        Assert.Empty(hero.Conditions);
        RefusedFact blockedCast = Assert.Single(runner.Execute("cast 1 rules:lantern_light", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("anti-magic", blockedCast.Reason);
        Assert.All(runner.Spells.FieldSpellsOf(hero), offer => Assert.False(offer.CanCast));

        // Combat inside anti-magic cell blocks combat spell (spark), while mundane Strike remains legal!
        Definition amFight = rules.Find(DefinitionTypes.Event, "tale:am_fight", out _)!;
        runner.RunEvent(amFight, DeterministicRandom.Shared);
        CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Equal(CombatPhase.AwaitingAction, obs.Phase);
        Assert.DoesNotContain(obs.PendingDecision!.Actions, a => a.SpellId is not null);
        Assert.Contains(obs.PendingDecision.UnavailableActions!, u => u.SpellId == "rules:spark" && u.Reason.Contains("anti-magic"));

        // Clear combat to test spinner at [3, 0].
        state.PendingCombat = null;
        CampaignRunner afterFight = new(rules, state);
        Facing? observedSpin = null;
        for (int attempt = 0; attempt < 10; attempt++)
        {
            state.X = 2;
            state.Y = 0;
            state.Facing = Facing.East;
            List<PlayFact> spun = afterFight.Execute("east", DeterministicRandom.Shared);
            MovedFact moved = Assert.Single(spun.OfType<MovedFact>());
            Assert.Equal(3, moved.X);
            Assert.Equal(moved.Facing, state.Facing);
            if (moved.Facing != Facing.East)
            {
                observedSpin = moved.Facing;
                break;
            }
        }

        Assert.NotNull(observedSpin);
    }

    [Fact]
    public void OneWayEdgesAndToroidalWrapWorkInMovementAreaMeshAndModuleGraph()
    {
        using TempModules modules = new();
        WriteStepRuleset(modules);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("tale/module.json", """
            { "format": 1, "id": "tale", "kind": "campaign", "version": "0.1.0", "title": "Wrap & One-Way Tale",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("tale/campaign.json", """
            { "type": "campaign", "id": "tale", "name": "Wrap & One-Way Tale",
              "start": { "area": "torus", "entry": "in" }, "party": { "min": 1, "max": 1 } }
            """);
        modules.Write("tale/torus.json", """
            {
              "type": "area", "id": "torus", "name": "Torus Floor",
              "wrap": true,
              "map": [
                "+--+  +--+",
                "|  >     |",
                "+--+--+--+",
                "          ",
                "+--+  +--+"
              ],
              "cells": [
                { "at": [2, 0], "darkness": true },
                { "at": [0, 1], "antimagic": true },
                { "at": [2, 1], "spinner": true }
              ],
              "entries": { "in": { "at": [0, 0], "facing": "east" } }
            }
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition torus = rules.Find(DefinitionTypes.Area, "tale:torus", out _)!;

        // Verify AreaMap parsing & AreaMesh one-way rendering (Door from [0,0] East, Wall from [1,0] West).
        AreaMap map = AutoTiler.MapOf(rules, torus);
        Assert.True(map.Wrap);
        Assert.Equal(Edge.OneWayEast, map.EdgeOf(0, 0, Facing.East));
        Assert.Equal(Edge.Door, AreaMap.EffectiveEdge(map.EdgeOf(0, 0, Facing.East), Facing.East));
        Assert.Equal(Edge.Wall, AreaMap.EffectiveEdge(map.EdgeOf(1, 0, Facing.West), Facing.West));

        Dictionary<string, UvRect> frames = new()
        {
            ["wall"] = new UvRect(0f, 0f, 0.5f, 1f),
            ["door"] = new UvRect(0.5f, 0f, 1f, 1f),
        };
        AreaGeometry geometry = AreaMesh.Build(map, frames);
        Assert.Contains(geometry.Uvs, uv => uv.X >= 0.5f); // Door UV emitted for passable side.
        Assert.Contains(geometry.Uvs, uv => uv.X < 0.5f);  // Wall UV emitted for blocked side.

        // Verify ModuleGraph tracks Wrap, cell traits, one-way edge name, and wrapped reachability!
        ModuleGraph graph = ModuleGraphBuilder.Build(set);
        GraphArea graphArea = Assert.Single(graph.Areas);
        Assert.True(graphArea.Wrap);
        Assert.Equal("one_way_east", graphArea.VerticalEdges[0][1]);
        Assert.True(graphArea.Cells.Single(c => c.X == 2 && c.Y == 0).Darkness);
        Assert.True(graphArea.Cells.Single(c => c.X == 0 && c.Y == 1).Antimagic);
        Assert.True(graphArea.Cells.Single(c => c.X == 2 && c.Y == 1).Spinner);
        // [1, 1] is reachable by stepping east through one-way [0,0]->[1,0], then wrapping north [1,0]->[1,1]!
        Assert.Equal("open", graphArea.Cells.Single(c => c.X == 1 && c.Y == 1).Reachability);
        // [0, 1] and [2, 1] are reachable from [1, 1] via horizontal open edges & west/east wrap!
        Assert.Equal("open", graphArea.Cells.Single(c => c.X == 0 && c.Y == 1).Reachability);

        // Verify runtime movement through one-way edge (passable east, blocked west) and toroidal wrap (north & west).
        List<ModuleDiagnostic> problems = [];
        Character hero = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Kael", "rules:mage", null, Attributes: new Dictionary<string, decimal> { ["mind"] = 14 }),
            new DiceRoller(DeterministicRandom.Shared, 1, "test.hero"),
            problems)!;
        CampaignState state = CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "tale", out _)!, [hero], 5);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // East through '>' succeeds: [0,0] -> [1,0].
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal((1, 0), (state.X, state.Y));

        // West back through '>' is refused as a wall!
        Assert.Single(runner.Execute("west", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Equal((1, 0), (state.X, state.Y));

        // North from [1, 0] wraps toroidally to [1, 1]!
        runner.Execute("north", DeterministicRandom.Shared);
        Assert.Equal((1, 1), (state.X, state.Y));

        // West from [1, 1] -> [0, 1], then west again wraps toroidally to [2, 1]!
        runner.Execute("west", DeterministicRandom.Shared);
        Assert.Equal((0, 1), (state.X, state.Y));
        runner.Execute("west", DeterministicRandom.Shared);
        Assert.Equal((2, 1), (state.X, state.Y));
    }

    [Fact]
    public void WanderingEncountersSupportZoneOverridesWeightedPoolsAndClassicRuleset()
    {
        using TempModules modules = new();
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("tale/module.json", """
            { "format": 1, "id": "tale", "kind": "campaign", "version": "0.1.0", "title": "Classic Wandering Tale",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("tale/campaign.json", """
            { "type": "campaign", "id": "tale", "name": "Classic Wandering Tale",
              "start": { "area": "crypt", "entry": "in" }, "party": { "min": 1, "max": 1 } }
            """);
        modules.Write("tale/crypt.json", """
            [
              { "type": "encounter", "id": "rats", "name": "Giant Rats", "members": [{ "character": "classic:giant_rat", "count": "1" }] },
              { "type": "encounter", "id": "skeletons", "name": "Skeletons", "members": [{ "character": "classic:skeleton", "count": "1" }] },
              {
                "type": "area", "id": "crypt", "name": "Crypt",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+--+--+--+"
                ],
                "wandering": {
                  "chance": 0,
                  "combat": "classic:standard",
                  "encounters": [{ "encounter": "rats", "weight": 1 }],
                  "zones": {
                    "lair": {
                      "chance": 1,
                      "every": 2,
                      "encounters": [{ "encounter": "skeletons", "weight": 3 }]
                    }
                  }
                },
                "cells": [
                  { "at": [1, 0], "zone": "lair" },
                  { "at": [2, 0], "zone": "lair" }
                ],
                "entries": { "in": { "at": [0, 0], "facing": "east" } }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root, Path.Combine(RepoRoot, "modules")]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;

        List<ModuleDiagnostic> problems = [];
        Character fighter = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Alden", "classic:fighter", "classic:human", Attributes: new Dictionary<string, decimal>
            {
                ["str"] = 16, ["dex"] = 12, ["con"] = 14, ["int"] = 10, ["wis"] = 10, ["cha"] = 10,
            }),
            new DiceRoller(DeterministicRandom.Shared, 3, "test.fighter"),
            problems)!;
        Assert.Empty(problems);
        fighter.Equipment.Add(ItemCopy.Default(rules.Find(DefinitionTypes.Item, "classic:long_sword", out _)!));

        CampaignState state = CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "tale", out _)!, [fighter], 31);
        CampaignRunner runner = new(rules, state) { DefaultCombatControl = CombatControlMode.Manual };
        runner.Begin(DeterministicRandom.Shared);

        // Step 1 into lair: every == 2, so step 1 does NOT trigger wandering yet!
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal(1, state.ElapsedSteps);
        Assert.Null(state.PendingCombat);

        // Step 2 inside lair: every == 2 and chance == 1 -> triggers wandering Skeletons encounter!
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal(2, state.ElapsedSteps);
        Assert.NotNull(state.PendingCombat);
        Assert.Null(state.PendingCombat!.Event);
        Assert.Equal("tale:skeletons", state.PendingCombat.Encounter.QualifiedId);

        // Save and reload mid-wandering combat (with event: null)!
        string midSave = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restored = SaveFile.Read(Encoding.UTF8.GetBytes(midSave), "wandering.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        Assert.NotNull(restored.PendingCombat);
        Assert.Null(restored.PendingCombat!.Event);

        // Finish the restored wandering fight automatically and verify clean return to exploration.
        CampaignRunner resumed = new(rules, restored);
        CombatObservation obs = resumed.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        CampaignCombatCommandResult finish = resumed.Fights.SetCombatController(obs.PendingDecision!.ActorId, CombatControlMode.Automatic, DeterministicRandom.Shared);
        Assert.True(finish.Accepted);
        Assert.Equal(CombatPhase.Ended, finish.Observation.Phase);
        Assert.Null(restored.PendingCombat);
    }

    [Fact]
    public void StepAndWanderingValidationRejectsInvalidFields()
    {
        using TempModules modules = new();
        WriteStepRuleset(modules);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("bad/module.json", """
            { "format": 1, "id": "bad", "kind": "campaign", "version": "0.1.0", "title": "Bad Step",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("bad/campaign.json", """
            [
              { "type": "campaign", "id": "bad", "name": "Bad", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 1 } },
              { "type": "encounter", "id": "e1", "name": "E1", "members": [{ "character": "rules:slime", "count": "1" }] },
              {
                "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+", "|  |", "+--+"],
                "wandering": { "chance": 1.5, "every": 0, "encounters": [{ "encounter": "e1", "weight": 0 }] },
                "entries": { "in": { "at": [0, 0], "facing": "east" } }
              }
            ]
            """);

        ModuleSet badReader = ModuleLoader.Load(Path.Combine(modules.Root, "bad"), [modules.Root]);
        Assert.Contains(badReader.Diagnostics, d => d.Rule == "area.wandering" && d.JsonPath!.EndsWith(".chance", StringComparison.Ordinal));
        Assert.Contains(badReader.Diagnostics, d => d.Rule == "area.wandering" && d.JsonPath!.EndsWith(".every", StringComparison.Ordinal));
        Assert.Contains(badReader.Diagnostics, d => d.Rule == "area.wandering" && d.JsonPath!.EndsWith(".weight", StringComparison.Ordinal));

        modules.Write("bad/campaign.json", """
            [
              { "type": "campaign", "id": "bad", "name": "Bad", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 1 } },
              { "type": "encounter", "id": "e1", "name": "E1", "members": [{ "character": "rules:slime", "count": "1" }] },
              { "type": "event", "id": "txt", "kind": "text", "text": "Not combat" },
              {
                "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+", "|  |", "+--+"],
                "wandering": { "chance": 0.5, "event": "txt", "encounters": [{ "encounter": "e1" }] },
                "entries": { "in": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "item", "id": "bad_step_item", "name": "Bad", "kind": "ring", "cost": 1, "currency": "rules:gold", "weight": 1,
                "each_step": [{ "op": "damage", "to": "self", "amount": "1" }]
              },
              {
                "type": "spell", "id": "bad_step_spell", "name": "Bad Spell", "lists": {},
                "range": "Self", "duration": "Instant", "area": "Self", "casting_time": "1 action", "description": "Bad",
                "field": { "target": "self", "duration_steps": "5", "operations": [{ "op": "heal", "track": "rules:hp", "amount": "1" }] }
              }
            ]
            """);

        ModuleSet badRules = ModuleLoader.Load(Path.Combine(modules.Root, "bad"), [modules.Root]);
        Assert.Contains(badRules.Diagnostics, d => d.Rule == "area.wandering" && d.JsonPath!.EndsWith(".wandering", StringComparison.Ordinal));
        Assert.Contains(badRules.Diagnostics, d => d.Rule == "area.wandering" && d.JsonPath!.EndsWith(".wandering.event", StringComparison.Ordinal));
        Assert.Contains(badRules.Diagnostics, d => d.Rule == "item.each-step" && d.JsonPath!.EndsWith(".track", StringComparison.Ordinal));
        Assert.Contains(badRules.Diagnostics, d => d.Rule == "spell.field" && d.JsonPath!.EndsWith(".duration_steps", StringComparison.Ordinal));
    }

    [Fact]
    public void TeleportArrivalAppliesAntiMagicAndSpinnerHazardsWithoutAdvancingSteps()
    {
        using TempModules modules = new();
        WriteStepRuleset(modules);
        modules.Write("rules/recall.json", """
            [
              {
                "type": "spell", "id": "recall", "name": "Recall", "lists": { "mage": 1 },
                "range": "Self", "duration": "Instant", "area": "Party", "casting_time": "1 action", "description": "Return to start.",
                "field": { "target": "none", "return_to_start": true }
              }
            ]
            """);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("tp/module.json", """
            { "format": 1, "id": "tp", "kind": "campaign", "version": "0.1.0", "title": "Teleport Hazards", "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("tp/campaign.json", """
            [
              { "type": "campaign", "id": "tp", "name": "TP", "start": { "area": "maze", "entry": "start" }, "party": { "min": 1, "max": 1 } },
              { "type": "event", "id": "to_antimagic", "kind": "teleport", "area": "maze", "entry": "null_zone" },
              { "type": "event", "id": "to_spinner", "kind": "teleport", "area": "maze", "entry": "spin_zone" },
              {
                "type": "area", "id": "maze", "name": "Maze",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+--+--+--+"
                ],
                "cells": [
                  { "at": [0, 0], "antimagic": true },
                  { "at": [1, 0], "darkness": true, "antimagic": true },
                  { "at": [2, 0], "spinner": true }
                ],
                "entries": {
                  "start": { "at": [0, 0], "facing": "east" },
                  "null_zone": { "at": [1, 0], "facing": "east" },
                  "spin_zone": { "at": [2, 0], "facing": "east" }
                }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tp"), [modules.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.Find(DefinitionTypes.Campaign, "tp:tp", out _)!;
        Definition litCond = rules.Find(DefinitionTypes.Condition, "rules:lit", out _)!;
        Definition toAntiMagic = rules.Find(DefinitionTypes.Event, "tp:to_antimagic", out _)!;
        Definition toSpinner = rules.Find(DefinitionTypes.Event, "tp:to_spinner", out _)!;

        List<ModuleDiagnostic> problems = [];
        Character mage = CharacterRules.Create(rules, Character.StampsOf(set), new CreationRequest("Vera", "rules:mage", null), new DiceRoller(DeterministicRandom.Shared, 1, "vera"), problems)!;
        mage.Spells.Add(rules.Find(DefinitionTypes.Spell, "rules:lantern_light", out _)!);
        mage.Spells.Add(rules.Find(DefinitionTypes.Spell, "rules:recall", out _)!);

        // 1. Teleport into an antimagic+darkness cell dispels lit immediately without advancing ElapsedSteps!
        CampaignState state = CampaignRunner.NewState(rules, campaign, [mage], 10);
        // Move to non-antimagic cell (2,0) first so we can cast lantern_light.
        state.X = 2;
        state.Y = 0;
        CampaignRunner runner = new(rules, state);
        runner.Execute("cast 1 lantern_light", DeterministicRandom.Shared);
        Assert.Contains(litCond, state.Party[0].Conditions);
        long stepsBefore = state.ElapsedSteps;

        IReadOnlyList<PlayFact> tpFacts = runner.RunEvent(toAntiMagic, DeterministicRandom.Shared);
        Assert.Equal(stepsBefore, state.ElapsedSteps);
        Assert.DoesNotContain(litCond, state.Party[0].Conditions);
        Assert.Contains(tpFacts, f => f is SceneConditionFact { Applied: false, Condition: "Lit" });

        // 2. Teleport into a spinner cell rotates facing across seeds rather than staying fixed at entry facing East.
        HashSet<Facing> facings = [];
        for (ulong seed = 1; seed <= 20; seed++)
        {
            CampaignState spinState = CampaignRunner.NewState(rules, campaign, [mage], seed);
            CampaignRunner spinRunner = new(rules, spinState);
            spinRunner.RunEvent(toSpinner, DeterministicRandom.Shared);
            facings.Add(spinState.Facing);
        }

        Assert.True(facings.Count > 1, "Expected teleport arrival onto a spinner cell to rotate facing.");

        // 3. return_to_start landing on an antimagic start cell also dispels lit.
        state.X = 2;
        state.Y = 0;
        runner.Execute("cast 1 lantern_light", DeterministicRandom.Shared);
        Assert.Contains(litCond, state.Party[0].Conditions);
        runner.Execute("cast 1 recall", DeterministicRandom.Shared);
        Assert.Equal((0, 0), (state.X, state.Y));
        Assert.DoesNotContain(litCond, state.Party[0].Conditions);
    }

    [Fact]
    public void ZoneWanderingPolicyInheritsAreaCombatWhenMultipleCombatsExist()
    {
        using TempModules modules = new();
        WriteStepRuleset(modules);
        // Add a second combat definition (`rules:skirmish`) so wandering must specify combat explicitly!
        modules.Write("rules/second_combat.json", """
            [
              {
                "type": "combat", "id": "skirmish", "name": "Skirmish", "track": "hp", "defeated": "self.hp <= 0", "dead": "never",
                "initiative": "self.mind", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "round_seconds": 6, "round_limit": 10, "budget": [{ "id": "action", "per_turn": 1 }]
              },
              {
                "type": "character", "id": "bat", "name": "Cave Bat",
                "vitals": { "tracks": { "hp": "4" } },
                "stats": { "mind": 6 },
                "combat": { "xp": 15, "actions": [{ "action": "strike", "damage": "1" }] }
              }
            ]
            """);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("zone/module.json", """
            { "format": 1, "id": "zone", "kind": "campaign", "version": "0.1.0", "title": "Zone Inherit", "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("zone/campaign.json", """
            [
              { "type": "campaign", "id": "zone", "name": "Zone Inherit", "start": { "area": "cave", "entry": "in" }, "party": { "min": 1, "max": 1 } },
              { "type": "encounter", "id": "slimes", "name": "Slime Patrol", "members": [{ "character": "rules:slime", "count": "1" }] },
              { "type": "encounter", "id": "bats", "name": "Bat Lair", "members": [{ "character": "rules:bat", "count": "1" }] },
              {
                "type": "area", "id": "cave", "name": "Cave",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "cells": [
                  { "at": [1, 0], "zone": "lair" }
                ],
                "wandering": {
                  "combat": "rules:skirmish",
                  "chance": 0.0,
                  "every": 1,
                  "encounters": [{ "encounter": "slimes", "weight": 1 }],
                  "zones": {
                    "lair": {
                      "chance": 1.0,
                      "every": 1,
                      "encounters": [{ "encounter": "bats", "weight": 1 }]
                    }
                  }
                },
                "entries": { "in": { "at": [0, 0], "facing": "east" } }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "zone"), [modules.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.Find(DefinitionTypes.Campaign, "zone:zone", out _)!;

        List<ModuleDiagnostic> problems = [];
        Character mage = CharacterRules.Create(rules, Character.StampsOf(set), new CreationRequest("Vera", "rules:mage", null), new DiceRoller(DeterministicRandom.Shared, 1, "vera"), problems)!;
        CampaignState state = CampaignRunner.NewState(rules, campaign, [mage], 5);
        CampaignRunner runner = new(rules, state);

        // Step east into the lair zone -> must trigger Bat Lair using the inherited `rules:skirmish` combat!
        IReadOnlyList<PlayFact> facts = runner.Execute("forward", DeterministicRandom.Shared);
        FightFact fight = Assert.Single(facts.OfType<FightFact>());
        Assert.Equal("Bat Lair", fight.Encounter);
    }

    private static void WriteStepRuleset(TempModules modules)
    {
        modules.Write("rules/module.json", """
            { "format": 1, "id": "rules", "kind": "ruleset", "version": "0.1.0", "title": "Step Rules", "requires": [], "provenance": "Test" }
            """);
        modules.Write("rules/defs.json", """
            [
              { "type": "attribute", "id": "mind", "name": "Mind", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "condition", "id": "poisoned", "name": "Poisoned", "modifiers": [],
                "each_step": [{ "op": "damage", "to": "self", "track": "hp", "amount": "1" }] },
              { "type": "condition", "id": "lit", "name": "Lit", "tags": ["light", "magic"], "modifiers": [] },
              { "type": "item", "id": "regen_ring", "name": "Regen Ring", "kind": "ring", "cost": 50, "currency": "gold", "weight": 0.1,
                "each_step": [{ "op": "heal", "to": "self", "track": "hp", "amount": "2" }] },
              { "type": "action", "id": "strike", "name": "Strike", "cost": { "action": 1 }, "target": "enemy", "parameters": ["damage"],
                "always": [{ "op": "damage", "to": "target", "amount": "use.damage" }] },
              { "type": "spell", "id": "lantern_light", "name": "Lantern Light", "lists": { "mage": 1 },
                "range": "Self", "duration": "2 steps", "area": "Party", "casting_time": "1 action", "description": "Illuminates dark cells.",
                "field": { "target": "party", "duration_steps": "2", "operations": [{ "op": "apply_condition", "condition": "lit" }] } },
              { "type": "spell", "id": "spark", "name": "Spark", "lists": { "mage": 1 },
                "range": "Sight", "duration": "Instant", "area": "1 foe", "casting_time": "1 action", "description": "Deals 6 damage.",
                "effect": { "action": "strike", "damage": "6" } },
              { "type": "class", "id": "mage", "name": "Mage",
                "levels": [{ "xp": 0, "hp": "20" }],
                "actions": [{ "action": "strike", "damage": "2" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["mind"], "attribute_roll": "3d6", "assignment": "in-order" },
              { "type": "character", "id": "slime", "name": "Slime",
                "vitals": { "tracks": { "hp": "10" } },
                "stats": { "mind": 5 },
                "combat": { "xp": 10, "actions": [{ "action": "strike", "damage": "1" }] } },
              { "type": "combat", "id": "standard", "name": "Standard", "track": "hp", "defeated": "self.hp <= 0", "dead": "never",
                "initiative": "self.mind", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "round_seconds": 6, "round_limit": 10, "budget": [{ "id": "action", "per_turn": 1 }] }
            ]
            """);
    }

    private static string RepoRoot
    {
        get
        {
            DirectoryInfo? dir = new(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RustyTales.slnx")))
            {
                dir = dir.Parent;
            }

            return dir!.FullName;
        }
    }
}
