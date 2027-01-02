using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Regression tests for:
/// - #13480: CharacterVitals.condition_values &amp; active_conditions for per-condition combat script dispel/removal and side reversion
/// - #13481: Side/foe HP metrics exposed to combat.morale hook and combat.* expressions
/// - #13483: Action shared_parameters and shared per-use roll snapshots across multiple targets and mid-action saves
/// </summary>
public sealed class CombatConditionValuesMoraleHpAndSharedRollsTests
{
    private static string ClassicAndTestArt => TempModules.Require("classic", "^0.1.0") + ", " + TempModules.Require("test-art", "^0.1.0");

    private static IReadOnlyList<string> ModuleSearchPaths =>
    [
        Path.Combine(Rules.RepositoryRoot, "modules"),
        Rules.FixturesRoot,
    ];

    [Fact]
    public void CombatOrderHook_ReadsConditionValues_RemovesIndividually_AndRevertsCharmedSide()
    {
        using TempModules scratch = new();
        string dir = scratch.Module("dispel-test", "campaign", requires: ClassicAndTestArt);
        scratch.Write("dispel-test/module.json", """
            {
              "format": 1, "id": "dispel-test", "kind": "campaign", "version": "0.1.0", "title": "Dispel Test",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "test-art", "version": "^0.1.0" }],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/main.ts"],
                "state": {
                  "seen_charm_level": -1,
                  "seen_shield_level": -1,
                  "seen_plain_has_entry": false,
                  "seen_turns_left": -1,
                  "dispelled_count": 0
                }
              }
            }
            """);

        scratch.Write("dispel-test/all.json", """
            [
              {
                "type": "combat", "id": "skirmish", "extends": "classic:standard", "name": "Skirmish",
                "initiative": "self.dex"
              },
              {
                "type": "condition", "id": "charmed", "name": "Charmed",
                "values": { "level": 1 }
              },
              {
                "type": "condition", "id": "warded", "name": "Warded",
                "values": { "level": 1 }
              },
              {
                "type": "condition", "id": "plain_mark", "name": "Plain Mark"
              },
              {
                "type": "action", "id": "charm_foe", "name": "Charm Foe",
                "cost": { "action": 1 }, "target": "enemy",
                "always": [
                  { "op": "apply_condition", "condition": "charmed", "values": { "level": "2" }, "rounds": "4" },
                  { "op": "apply_condition", "condition": "warded", "values": { "level": "10" }, "rounds": "4" },
                  { "op": "apply_condition", "condition": "plain_mark", "rounds": "3" },
                  { "op": "switch_side", "side": "actor", "rounds": "4" }
                ]
              },
              {
                "type": "action", "id": "dispel_magic", "name": "Dispel Magic",
                "cost": { "action": 1 }, "target": "all_allies",
                "always": []
              },
              {
                "type": "character", "id": "enchanter", "name": "Enchanter", "race": "classic:human",
                "stats": { "str": 8, "dex": 20, "con": 10, "int": 16, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] },
                "combat": { "control": "manual", "actions": [{ "action": "charm_foe", "name": "Charm Foe" }] }
              },
              {
                "type": "character", "id": "cleric", "name": "Cleric", "race": "classic:human",
                "stats": { "str": 10, "dex": 16, "con": 12, "int": 10, "wis": 16, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": {
                  "levels": [
                    { "class": "classic:fighter", "gain": 5 },
                    { "class": "classic:fighter", "gain": 5 },
                    { "class": "classic:fighter", "gain": 5 },
                    { "class": "classic:fighter", "gain": 5 },
                    { "class": "classic:fighter", "gain": 5 }
                  ]
                },
                "combat": { "control": "manual", "actions": [{ "action": "dispel_magic", "name": "Dispel Magic" }] }
              },
              {
                "type": "character", "id": "goblin", "name": "Goblin", "race": "classic:human",
                "stats": { "str": 10, "dex": 6, "con": 10, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 15, "max": 15 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 15 }] }
              },
              {
                "type": "character", "id": "orc", "name": "Orc", "race": "classic:human",
                "stats": { "str": 10, "dex": 5, "con": 10, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 15, "max": 15 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 15 }] }
              },
              {
                "type": "encounter", "id": "duo", "name": "Goblin and Orc",
                "members": [
                  { "character": "goblin", "count": "1" },
                  { "character": "orc", "count": "1" }
                ]
              },
              { "type": "event", "id": "fight", "kind": "combat", "encounter": "duo", "combat": "skirmish" },
              {
                "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign", "id": "run", "name": "Dispel Run",
                "party": { "min": 2, "max": 4 }, "starting_party": ["enchanter", "cleric"],
                "start": { "area": "hall", "entry": "start" }
              }
            ]
            """);

        scratch.Write("dispel-test/scripts/main.ts", """
            hook("combat.order", (q) => {
              if (q.phase !== "commit" || q.action_id !== "dispel-test:dispel_magic") {
                return false;
              }

              const casterLevel = q.actor.progression.level;
              let removed = 0;
              for (const target of q.targets) {
                const condVals = target.vitals.condition_values;
                if ("dispel-test:charmed" in condVals) {
                  set("seen_charm_level", condVals["dispel-test:charmed"]?.level ?? -2);
                }
                if ("dispel-test:warded" in condVals) {
                  set("seen_shield_level", condVals["dispel-test:warded"]?.level ?? -2);
                }
                if ("dispel-test:plain_mark" in condVals) {
                  set("seen_plain_has_entry", true);
                }

                for (const cond of target.vitals.active_conditions) {
                  if (cond.local_id === "charmed" && cond.turns_left !== null) {
                    set("seen_turns_left", cond.turns_left);
                  }
                  const effectLevel = cond.values.level ?? 0;
                  if (effectLevel <= casterLevel) {
                    op({ op: "apply", creature: target.id, do: { op: "remove_condition", condition: cond.id } });
                    removed++;
                    if (cond.local_id === "charmed") {
                      op({ op: "switch_side", target: target.id, side: "original" });
                    }
                  }
                }
              }

              set("dispelled_count", removed);
              return true;
            });
            """);

        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        (int code, string output) = CampaignTests.Run(scratch, "module", "validate", dir, "--modules", repoModules, "--modules", Rules.FixturesRoot);
        Assert.True(code == 0, output);

        ModuleSet set = ModuleLoader.Load(dir, ModuleSearchPaths);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 77);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "dispel-test:fight", out _)!, DeterministicRandom.Shared);

        // Turn 1: Enchanter charms Goblin (applies charmed@level=2, warded@level=10, plain_mark, and switches Goblin to side 0).
        CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        CombatActionChoice charmChoice = obs.PendingDecision!.Actions.Single(a => a.Name == "Charm Foe");
        string goblinId = charmChoice.Targets.First(t => t.Name.Contains("Goblin", StringComparison.Ordinal)).Id;
        CampaignCombatCommandResult charmRes = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(obs.PendingDecision.ActorId, charmChoice.Id, [goblinId]),
            DeterministicRandom.Shared);
        Assert.True(charmRes.Accepted, charmRes.Reason);
        CombatantObservation charmedGoblin = charmRes.Observation.Combatants.Single(c => c.Id == goblinId);
        Assert.Equal(0, charmedGoblin.Side);
        Assert.Equal(1, charmedGoblin.OriginalSide);

        // Turn 2: Cleric (level 5) casts Dispel Magic targeting all_allies (includes charmed Goblin on side 0).
        CombatObservation clericObs = charmRes.Observation;
        CombatActionChoice dispelChoice = clericObs.PendingDecision!.Actions.Single(a => a.Name == "Dispel Magic");
        CampaignCombatCommandResult dispelRes = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(clericObs.PendingDecision.ActorId, dispelChoice.Id, dispelChoice.Targets.Select(t => t.Id).ToList()),
            DeterministicRandom.Shared);
        Assert.True(dispelRes.Accepted, dispelRes.Reason);

        RustyTales.Sdk.Scripts.ModuleScriptState scriptState = runner.State.Domains
            .Get(RustyTales.Sdk.Scripts.ScriptsSection.Instance)
            .Of("dispel-test");
        Assert.Equal(2m, scriptState.Fields["seen_charm_level"].GetDecimal());
        Assert.Equal(10m, scriptState.Fields["seen_shield_level"].GetDecimal());
        Assert.True(scriptState.Fields["seen_plain_has_entry"].GetBoolean());
        Assert.Equal(4m, scriptState.Fields["seen_turns_left"].GetDecimal());
        Assert.Equal(2m, scriptState.Fields["dispelled_count"].GetDecimal()); // charmed (lvl 2) + plain_mark (lvl 0)

        CombatantObservation afterGoblin = dispelRes.Observation.Combatants.Single(c => c.Id == goblinId);
        Assert.Equal(1, afterGoblin.Side); // Reverted from side 0 back to original side 1
        IReadOnlyList<string> afterConditions = afterGoblin.Conditions ?? [];
        Assert.DoesNotContain("dispel-test:charmed", afterConditions);
        Assert.DoesNotContain("dispel-test:plain_mark", afterConditions);
        Assert.Contains("dispel-test:warded", afterConditions); // Level 10 resisted level 5 dispel
    }

    [Fact]
    public void CombatMoraleHook_ReceivesSideAndFoeHpMetrics_AndOverridesOrFallsBack()
    {
        using TempModules scratch = new();
        string dir = scratch.Module("morale-hp-test", "campaign", requires: ClassicAndTestArt);
        scratch.Write("morale-hp-test/module.json", """
            {
              "format": 1, "id": "morale-hp-test", "kind": "campaign", "version": "0.1.0", "title": "Morale HP Test",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "test-art", "version": "^0.1.0" }],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/main.ts"],
                "state": {
                  "last_side_hp": -1,
                  "last_side_max_hp": -1,
                  "last_side_hp_fraction": -1,
                  "last_foe_standing": -1,
                  "last_foe_hp": -1,
                  "last_foe_max_hp": -1,
                  "last_foe_hp_fraction": -1,
                  "hook_calls": 0
                }
              }
            }
            """);

        scratch.Write("morale-hp-test/all.json", """
            [
              { "type": "variable", "id": "morale_threshold", "value_type": "number", "initial": 0.6 },
              {
                "type": "combat", "id": "skirmish", "extends": "classic:standard", "name": "Skirmish",
                "initiative": "self.dex",
                "morale": [
                  {
                    "side": "enemies",
                    "scope": "side",
                    "when": "combat.side_hp <= combat.side_max_hp and combat.foe_hp_fraction > 0 and combat.side_hp_fraction < 0.2",
                    "on_fail": "surrender"
                  }
                ]
              },
              {
                "type": "action", "id": "heavy_wound", "name": "Heavy Wound",
                "cost": { "action": 1 }, "target": "enemy",
                "always": [{ "op": "damage", "amount": "18" }]
              },
              {
                "type": "action", "id": "wait_move", "name": "Wait",
                "cost": { "action": 1 }, "target": "self",
                "always": []
              },
              {
                "type": "character", "id": "hero", "name": "Hero", "race": "classic:human",
                "stats": { "str": 14, "dex": 20, "con": 12, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 30, "max": 30 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 30 }] },
                "combat": {
                  "control": "manual",
                  "actions": [
                    { "action": "heavy_wound", "name": "Heavy Wound" },
                    { "action": "wait_move", "name": "Wait" }
                  ]
                }
              },
              {
                "type": "character", "id": "brute", "name": "Brute", "race": "classic:human",
                "stats": { "str": 10, "dex": 5, "con": 10, "int": 6, "wis": 6, "cha": 6 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] },
                "combat": { "control": "automatic", "actions": [{ "action": "wait_move", "name": "Wait" }] }
              },
              {
                "type": "encounter", "id": "two_brutes", "name": "Two Brutes",
                "members": [{ "character": "brute", "count": "2" }]
              },
              { "type": "event", "id": "fight", "kind": "combat", "encounter": "two_brutes", "combat": "skirmish" },
              {
                "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign", "id": "run", "name": "Morale HP Run",
                "party": { "min": 1, "max": 4 }, "starting_party": ["hero"],
                "start": { "area": "hall", "entry": "start" }
              }
            ]
            """);

        scratch.Write("morale-hp-test/scripts/main.ts", """
            hook("combat.morale", (q, state) => {
              if (q.side !== 1) {
                return null;
              }
              set("hook_calls", state.hook_calls + 1);
              set("last_side_hp", q.side_hp);
              set("last_side_max_hp", q.side_max_hp);
              set("last_side_hp_fraction", q.side_hp_fraction);
              set("last_foe_standing", q.foe_standing);
              set("last_foe_hp", q.foe_hp);
              set("last_foe_max_hp", q.foe_max_hp);
              set("last_foe_hp_fraction", q.foe_hp_fraction);
              const threshold = read("vars.morale_threshold");
              if (typeof threshold === "number" && q.side_hp_fraction < threshold) {
                return "rout";
              }
              return null;
            });
            """);

        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        (int code, string output) = CampaignTests.Run(scratch, "module", "validate", dir, "--modules", repoModules, "--modules", Rules.FixturesRoot);
        Assert.True(code == 0, output);

        ModuleSet set = ModuleLoader.Load(dir, ModuleSearchPaths);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        // Case 1: Round 1 start checks morale with 40/40 HP -> hook returns null (falls back to default hold).
        // Hero wounds one Brute for 18 HP (still standing at 2/20; both Brutes alive, standing=2, side_hp=22/40=0.55 < 0.60).
        // Round 2 start triggers morale hook with side_hp_fraction=0.55 -> hook returns "rout" and ends combat!
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 88);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "morale-hp-test:fight", out _)!, DeterministicRandom.Shared);

        CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Equal(CombatPhase.AwaitingAction, obs.Phase);

        // Round 1: 40/40 HP >= 0.60 threshold -> hook returned null (passed through to default morale rule -> hold; queued sets discarded).
        RustyTales.Sdk.Scripts.ModuleScriptState scriptState = runner.State.Domains
            .Get(RustyTales.Sdk.Scripts.ScriptsSection.Instance)
            .Of("morale-hp-test");
        Assert.False(scriptState.Fields.ContainsKey("last_side_hp"));

        CombatActionChoice wound = obs.PendingDecision!.Actions.Single(a => a.Name == "Heavy Wound");
        CampaignCombatCommandResult turn = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(obs.PendingDecision.ActorId, wound.Id, [wound.Targets[0].Id]),
            DeterministicRandom.Shared);
        Assert.True(turn.Accepted, turn.Reason);

        // Both Brutes are still alive (0 casualties), yet Round 2 morale saw side_hp=22/40 (0.55 < 0.60) and routed!
        Assert.Equal(CombatPhase.Ended, turn.Observation.Phase);
        Assert.Equal(0, turn.Observation.Winner);
        Assert.Equal(22m, scriptState.Fields["last_side_hp"].GetDecimal());
        Assert.Equal(40m, scriptState.Fields["last_side_max_hp"].GetDecimal());
        Assert.Equal(0.55m, scriptState.Fields["last_side_hp_fraction"].GetDecimal());
        Assert.Equal(1m, scriptState.Fields["last_foe_standing"].GetDecimal());
        Assert.Equal(30m, scriptState.Fields["last_foe_hp"].GetDecimal());
        Assert.Equal(30m, scriptState.Fields["last_foe_max_hp"].GetDecimal());
        Assert.Equal(1m, scriptState.Fields["last_foe_hp_fraction"].GetDecimal());
        Assert.Equal(1, turn.Observation.FledSide);
        Assert.Contains(turn.Observation.Facts, f => f is MoraleBrokenFact);

        // Case 2: When morale_threshold is 0 (hook always returns null), default morale rule reading combat.side_hp / combat.foe_hp_fraction
        // triggers on_fail: "surrender" once enemy side_hp_fraction drops below 0.2.
        CampaignState state2 = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 89);
        state2.Variables["morale_threshold"] = RustyTales.Kernel.Expressions.Value.Of(0m);
        CampaignRunner runner2 = new(rules, state2);
        runner2.Begin(DeterministicRandom.Shared);
        runner2.RunEvent(rules.Find(DefinitionTypes.Event, "morale-hp-test:fight", out _)!, DeterministicRandom.Shared);

        CombatObservation obs2 = runner2.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        // Wound Brute 1 to 2/20 (round 1), then wound Brute 2 to 2/20 (round 2) -> side_hp=4/40=0.10 < 0.2 -> default surrender on round 3!
        CombatActionChoice w1 = obs2.PendingDecision!.Actions.Single(a => a.Name == "Heavy Wound");
        CampaignCombatCommandResult t1 = runner2.Fights.SubmitCombat(
            new CombatCommand.UseAction(obs2.PendingDecision.ActorId, w1.Id, [w1.Targets[0].Id]),
            DeterministicRandom.Shared);
        Assert.Equal(CombatPhase.AwaitingAction, t1.Observation.Phase);
        CombatActionChoice w2 = t1.Observation.PendingDecision!.Actions.Single(a => a.Name == "Heavy Wound");
        CampaignCombatCommandResult t2 = runner2.Fights.SubmitCombat(
            new CombatCommand.UseAction(t1.Observation.PendingDecision.ActorId, w2.Id, [w2.Targets[1].Id]),
            DeterministicRandom.Shared);
        Assert.Equal(CombatPhase.Ended, t2.Observation.Phase);
        Assert.Equal(0, t2.Observation.Winner);
        Assert.Equal(1, t2.Observation.SurrenderedSide);
        Assert.Contains(t2.Observation.Facts, f => f is MoraleBrokenFact);
    }

    [Fact]
    public void CombatAction_SharedParametersAndSharedMap_RollOnceAcrossTargets_AndPreserveNonSharedAndMidActionSaves()
    {
        using TempModules scratch = new();
        string dir = scratch.Module("shared-roll-test", "extension", requires: TempModules.Require("classic", "^0.1.0"));
        scratch.Write("shared-roll-test/all.json", """
            [
              {
                "type": "combat", "id": "arena", "extends": "classic:standard", "name": "Arena",
                "initiative": "self.dex"
              },
              {
                "type": "check", "id": "save_check", "name": "Save",
                "roll": "1d2", "bonus": "self.dex", "target": "15", "succeeds": "at-least"
              },
              {
                "type": "action", "id": "shared_blast", "name": "Shared Blast",
                "cost": { "action": 1 },
                "target": "all_enemies",
                "parameters": ["damage"],
                "shared_parameters": ["damage"],
                "always": [
                  {
                    "op": "check", "check": "save_check", "by": "target",
                    "outcomes": {
                      "success": [{ "op": "damage", "amount": "floor(use.damage / 2)" }],
                      "failure": [{ "op": "damage", "amount": "use.damage" }]
                    }
                  }
                ]
              },
              {
                "type": "action", "id": "shared_bead", "name": "Shared Bead",
                "cost": { "action": 1 },
                "target": "all_enemies",
                "parameters": ["dice"],
                "shared_parameters": ["dice"],
                "shared": {
                  "base_damage": "roll(use.dice, 6)"
                },
                "always": [
                  {
                    "op": "if", "when": "target.tag.efreeti",
                    "then": [{ "op": "damage", "amount": "max(1, use.base_damage - use.dice)" }],
                    "else": [{ "op": "damage", "amount": "use.base_damage" }]
                  }
                ]
              },
              {
                "type": "action", "id": "per_target_blast", "name": "Per Target Blast",
                "cost": { "action": 1 },
                "target": "all_enemies",
                "parameters": ["damage"],
                "always": [{ "op": "damage", "amount": "use.damage" }]
              },
              {
                "type": "action", "id": "ward_react", "name": "Ward React",
                "cost": { "reaction": 1 }, "target": "self",
                "always": []
              },
              {
                "type": "reaction", "id": "hit_ward", "name": "Hit Ward",
                "trigger": "hit", "cost": { "reaction": 1 },
                "use": { "action": "ward_react", "name": "Ward React" }
              },
              {
                "type": "character", "id": "mage", "name": "Mage", "race": "classic:human",
                "stats": { "str": 8, "dex": 18, "con": 10, "int": 16, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 40, "max": 40 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 40 }] },
                "combat": {
                  "control": "manual",
                  "actions": [
                    { "action": "shared_blast", "name": "Shared Blast", "damage": "roll(6, 6)" },
                    { "action": "shared_bead", "name": "Shared Bead", "dice": "1d6 + 2" },
                    { "action": "per_target_blast", "name": "Per Target Blast", "damage": "1d1000" }
                  ]
                }
              },
              {
                "type": "character", "id": "foe_fail", "name": "Slow Foe", "race": "classic:human",
                "stats": { "str": 8, "dex": 3, "con": 10, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 200, "max": 200 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 200 }] }
              },
              {
                "type": "character", "id": "foe_pass", "name": "Nimble Foe", "race": "classic:human",
                "stats": { "str": 8, "dex": 16, "con": 10, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 200, "max": 200 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 200 }] }
              },
              {
                "type": "character", "id": "foe_efreeti", "name": "Efreeti", "race": "classic:human",
                "tags": ["efreeti"],
                "stats": { "str": 8, "dex": 5, "con": 10, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 200, "max": 200 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 200 }] }
              },
              {
                "type": "character", "id": "foe_reactor", "name": "Reactive Foe", "race": "classic:human",
                "stats": { "str": 8, "dex": 3, "con": 10, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 200, "max": 200 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 200 }] },
                "combat": { "control": "manual", "reactions": ["hit_ward"] }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(dir, ModuleSearchPaths);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = set.Rules!;
        Definition arena = rules.Find(DefinitionTypes.Combat, "shared-roll-test:arena", out _)!;
        Evaluator eval = new(rules, null);

        Combatant Make(string defId, string name, int side, CombatControlMode mode)
        {
            Combatant c = Combatant.FromDefinition(rules, rules.Find(DefinitionTypes.Character, defId, out _)!, name, eval);
            c.Side = side;
            c.Controller = mode;
            return c;
        }

        DiceRoller MakeDice(ulong seed) => new(DeterministicRandom.Shared, DeterministicRandom.Shared.CreateScoped(seed, "shared-rolls"));

        // 1. shared_parameters: 6d6 rolls ONCE per cast across 4 foes (2 fail -> D, 2 pass -> floor(D/2)).
        HashSet<decimal> seenBaseDamages = [];
        for (ulong seed = 1; seed <= 8; seed++)
        {
            Combatant mage = Make("shared-roll-test:mage", "Mage", 0, CombatControlMode.Manual);
            Combatant fail1 = Make("shared-roll-test:foe_fail", "Fail1", 1, CombatControlMode.Automatic);
            Combatant fail2 = Make("shared-roll-test:foe_fail", "Fail2", 1, CombatControlMode.Automatic);
            Combatant pass1 = Make("shared-roll-test:foe_pass", "Pass1", 1, CombatControlMode.Automatic);
            Combatant pass2 = Make("shared-roll-test:foe_pass", "Pass2", 1, CombatControlMode.Automatic);
            CombatRunner combat = CombatRunner.Create(
                rules,
                arena,
                [new CombatSide("Party", [mage]), new CombatSide("Foes", [fail1, fail2, pass1, pass2])],
                MakeDice(seed));
            CombatObservation obs = combat.Start();
            CombatActionChoice blast = obs.PendingDecision!.Actions.Single(a => a.Name == "Shared Blast");
            CombatCommandResult res = combat.Submit(new CombatCommand.UseAction(mage.Id, blast.Id, blast.Targets.Select(t => t.Id).ToList()));
            Assert.True(res.Accepted, res.Reason);

            decimal dmgFail1 = 200m - fail1.Creature.Track("hit_points").Current!.Value;
            decimal dmgFail2 = 200m - fail2.Creature.Track("hit_points").Current!.Value;
            decimal dmgPass1 = 200m - pass1.Creature.Track("hit_points").Current!.Value;
            decimal dmgPass2 = 200m - pass2.Creature.Track("hit_points").Current!.Value;

            Assert.InRange(dmgFail1, 6m, 36m);
            Assert.Equal(dmgFail1, dmgFail2);
            Assert.Equal(decimal.Floor(dmgFail1 / 2m), dmgPass1);
            Assert.Equal(dmgPass1, dmgPass2);
            seenBaseDamages.Add(dmgFail1);
        }

        Assert.True(seenBaseDamages.Count > 1, "Shared roll should vary across seeds while staying identical across targets in one cast.");

        // 2. shared_parameters ("dice") + chained "shared" ("base_damage": "roll(use.dice, 6)") across normal and efreeti targets.
        for (ulong seed = 10; seed <= 16; seed++)
        {
            Combatant mage = Make("shared-roll-test:mage", "Mage", 0, CombatControlMode.Manual);
            Combatant norm1 = Make("shared-roll-test:foe_fail", "Norm1", 1, CombatControlMode.Automatic);
            Combatant norm2 = Make("shared-roll-test:foe_fail", "Norm2", 1, CombatControlMode.Automatic);
            Combatant efreeti = Make("shared-roll-test:foe_efreeti", "Efreeti", 1, CombatControlMode.Automatic);
            CombatRunner combat = CombatRunner.Create(
                rules,
                arena,
                [new CombatSide("Party", [mage]), new CombatSide("Foes", [norm1, norm2, efreeti])],
                MakeDice(seed));
            CombatObservation obs = combat.Start();
            CombatActionChoice bead = obs.PendingDecision!.Actions.Single(a => a.Name == "Shared Bead");
            CombatCommandResult res = combat.Submit(new CombatCommand.UseAction(mage.Id, bead.Id, bead.Targets.Select(t => t.Id).ToList()));
            Assert.True(res.Accepted, res.Reason);

            decimal dmg1 = 200m - norm1.Creature.Track("hit_points").Current!.Value;
            decimal dmg2 = 200m - norm2.Creature.Track("hit_points").Current!.Value;
            decimal dmgEfreeti = 200m - efreeti.Creature.Track("hit_points").Current!.Value;

            Assert.Equal(dmg1, dmg2);
            decimal reduction = dmg1 - dmgEfreeti;
            Assert.InRange(reduction, 3m, 8m); // 1d6 + 2 dice count
        }

        // 3. Existing action WITHOUT shared_parameters still evaluates use.damage independently per target.
        {
            Combatant mage = Make("shared-roll-test:mage", "Mage", 0, CombatControlMode.Manual);
            Combatant foe1 = Make("shared-roll-test:foe_fail", "Foe1", 1, CombatControlMode.Automatic);
            Combatant foe2 = Make("shared-roll-test:foe_fail", "Foe2", 1, CombatControlMode.Automatic);
            Combatant foe3 = Make("shared-roll-test:foe_fail", "Foe3", 1, CombatControlMode.Automatic);
            CombatRunner combat = CombatRunner.Create(
                rules,
                arena,
                [new CombatSide("Party", [mage]), new CombatSide("Foes", [foe1, foe2, foe3])],
                MakeDice(99));
            CombatObservation obs = combat.Start();
            CombatActionChoice perTarget = obs.PendingDecision!.Actions.Single(a => a.Name == "Per Target Blast");
            CombatCommandResult res = combat.Submit(new CombatCommand.UseAction(mage.Id, perTarget.Id, perTarget.Targets.Select(t => t.Id).ToList()));
            Assert.True(res.Accepted, res.Reason);

            decimal[] dmgs =
            [
                200m - foe1.Creature.Track("hit_points").Current!.Value,
                200m - foe2.Creature.Track("hit_points").Current!.Value,
                200m - foe3.Creature.Track("hit_points").Current!.Value,
            ];
            Assert.True(dmgs.Distinct().Count() > 1, "Non-shared use.damage should continue rolling independently per target.");
        }

        // 4. Mid-action hit reaction + JSON save/reload preserves snapshotted shared roll for remaining targets.
        {
            Combatant mage = Make("shared-roll-test:mage", "Mage", 0, CombatControlMode.Manual);
            Combatant reactor = Make("shared-roll-test:foe_reactor", "Reactor", 1, CombatControlMode.Manual);
            Combatant bystander = Make("shared-roll-test:foe_fail", "Bystander", 1, CombatControlMode.Manual);
            CombatRunner combat = CombatRunner.Create(
                rules,
                arena,
                [new CombatSide("Party", [mage]), new CombatSide("Foes", [reactor, bystander])],
                MakeDice(42));
            CombatObservation obs = combat.Start();
            CombatActionChoice blast = obs.PendingDecision!.Actions.Single(a => a.Name == "Shared Blast");
            CombatCommandResult hitWait = combat.Submit(new CombatCommand.UseAction(mage.Id, blast.Id, blast.Targets.Select(t => t.Id).ToList()));
            Assert.True(hitWait.Accepted, hitWait.Reason);
            Assert.Equal(CombatDecisionKind.Interrupt, hitWait.Observation.PendingDecision?.Kind);

            CombatContinuationState restoredState = CombatContinuationState.FromJson(CombatContinuationState.ToJson(combat.Capture()));
            Combatant restoredMage = Combatant.FromCharacter(rules, mage.Character.Copy());
            Combatant restoredReactor = Combatant.FromCharacter(rules, reactor.Character.Copy());
            Combatant restoredBystander = Combatant.FromCharacter(rules, bystander.Character.Copy());
            CombatRunner restored = CombatRunner.Restore(
                rules,
                arena,
                [new CombatSide("Party", [restoredMage]), new CombatSide("Foes", [restoredReactor, restoredBystander])],
                MakeDice(42),
                restoredState);
            CombatDecision pending = restored.Observe().PendingDecision!;
            Assert.Equal(CombatDecisionKind.Interrupt, pending.Kind);
            CombatCommandResult resumed = restored.Submit(new CombatCommand.Decide(pending.Id));
            Assert.True(resumed.Accepted, resumed.Reason);

            decimal dmgReactor = 200m - restoredReactor.Creature.Track("hit_points").Current!.Value;
            decimal dmgBystander = 200m - restoredBystander.Creature.Track("hit_points").Current!.Value;
            Assert.InRange(dmgReactor, 6m, 36m);
            Assert.Equal(dmgReactor, dmgBystander);
        }

        // 5. Validation diagnostics for invalid shared_parameters / shared usage.
        using TempModules badScratch = new();
        string badDir = badScratch.Module("shared-roll-bad", "extension", requires: TempModules.Require("classic", "^0.1.0"));
        badScratch.Write("shared-roll-bad/all.json", """
            [
              {
                "type": "action", "id": "bad_undeclared", "name": "Bad Undeclared",
                "cost": { "action": 1 }, "target": "all_enemies",
                "parameters": ["damage"],
                "shared_parameters": ["missing_param", "damage", "damage"],
                "shared": {
                  "damage": "1d6",
                  "early": "use.late + 1",
                  "late": "2d6"
                },
                "range": "use.late",
                "always": [{ "op": "damage", "amount": "use.damage" }]
              },
              {
                "type": "action", "id": "ok_shared", "name": "Ok Shared",
                "cost": { "action": 1 }, "target": "all_enemies",
                "parameters": ["damage"],
                "shared_parameters": ["damage"],
                "always": [{ "op": "damage", "amount": "use.damage" }]
              },
              {
                "type": "character", "id": "bad_user", "name": "Bad User", "race": "classic:human",
                "stats": { "str": 8, "dex": 10, "con": 10, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 10 }] },
                "combat": {
                  "actions": [
                    { "action": "ok_shared", "name": "Bad Target Read", "damage": "target.level" }
                  ]
                }
              }
            ]
            """);

        ModuleSet badSet = ModuleLoader.Load(badDir, ModuleSearchPaths);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "action.shared-parameters" && d.JsonPath!.EndsWith(".shared_parameters[0]", StringComparison.Ordinal));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "action.shared-parameters" && d.JsonPath!.EndsWith(".shared_parameters[2]", StringComparison.Ordinal));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "action.shared" && d.JsonPath!.EndsWith(".shared.damage", StringComparison.Ordinal));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "expression.type" && d.JsonPath!.EndsWith(".shared.early", StringComparison.Ordinal));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "expression.type" && d.JsonPath!.EndsWith(".range", StringComparison.Ordinal));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "use.parameter" && d.JsonPath!.EndsWith(".damage", StringComparison.Ordinal));
    }

    [Fact]
    public void ReviewRound2_SharedRolls_PreserveCampaignAreaScope_AndRejectTargetDependentCombatFields()
    {
        // R13483-1: Shared roll in a campaign fight reads campaign.steps, campaign.var.*, area.var.*, area.id, and combat.round,
        // applying the exact same snapshotted roll across two enemies while per-target combat.distance still works in always.
        using TempModules scratch = new();
        string dir = scratch.Module("shared-camp-r2", "campaign", requires: ClassicAndTestArt);
        scratch.Write("shared-camp-r2/all.json", """
            [
              { "type": "variable", "id": "bonus_power", "value_type": "number", "initial": 3 },
              { "type": "variable", "id": "ambient_heat", "scope": "area", "value_type": "number", "initial": 2 },
              {
                "type": "combat", "id": "skirmish", "extends": "classic:standard", "name": "Skirmish",
                "initiative": "self.dex"
              },
              {
                "type": "action", "id": "campaign_blast", "name": "Campaign Blast",
                "cost": { "action": 1 }, "target": "all_enemies",
                "shared": {
                  "base_damage": "campaign.steps + campaign.var.bonus_power + area.var.ambient_heat + (if area.id == 'hall' then 1 else 0) + combat.round + 1d4"
                },
                "always": [
                  { "op": "damage", "amount": "use.base_damage + (if combat.distance >= 0 then 0 else 100)" }
                ]
              },
              {
                "type": "character", "id": "mage", "name": "Mage", "race": "classic:human",
                "stats": { "str": 8, "dex": 18, "con": 10, "int": 16, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 40, "max": 40 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 40 }] },
                "combat": { "control": "manual", "actions": [{ "action": "campaign_blast", "name": "Campaign Blast" }] }
              },
              {
                "type": "character", "id": "foe", "name": "Foe", "race": "classic:human",
                "stats": { "str": 8, "dex": 4, "con": 10, "int": 8, "wis": 8, "cha": 8 },
                "vitals": { "tracks": { "hit_points": { "current": 50, "max": 50 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 50 }] }
              },
              { "type": "encounter", "id": "two_foes", "name": "Two Foes", "members": [{ "character": "foe", "count": "2" }] },
              { "type": "event", "id": "fight", "kind": "combat", "encounter": "two_foes", "combat": "skirmish" },
              {
                "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+--+--+", "|        |", "+--+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign", "id": "run", "name": "Shared Camp R2",
                "party": { "min": 1, "max": 4 }, "starting_party": ["mage"],
                "start": { "area": "hall", "entry": "start" }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(dir, ModuleSearchPaths);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 51);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("forward", DeterministicRandom.Shared);
        runner.Execute("forward", DeterministicRandom.Shared);
        Assert.Equal(2, runner.State.X);

        runner.RunEvent(rules.Find(DefinitionTypes.Event, "shared-camp-r2:fight", out _)!, DeterministicRandom.Shared);
        CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        CombatActionChoice blast = obs.PendingDecision!.Actions.Single(a => a.Name == "Campaign Blast");
        CampaignCombatCommandResult res = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(obs.PendingDecision.ActorId, blast.Id, blast.Targets.Select(t => t.Id).ToList()),
            DeterministicRandom.Shared);
        Assert.True(res.Accepted, res.Reason);

        // Expected base: steps(2) + bonus_power(3) + ambient_heat(2) + area.id=='hall'(1) + round(1) + 1d4(1..4) = 10..13
        List<CombatantObservation> foes = res.Observation.Combatants.Where(c => c.Side == 1).ToList();
        Assert.Equal(2, foes.Count);
        decimal dmg0 = 50m - foes[0].Tracks["hit_points"]!.Value;
        decimal dmg1 = 50m - foes[1].Tracks["hit_points"]!.Value;
        Assert.InRange(dmg0, 10m, 13m);
        Assert.Equal(dmg0, dmg1);

        // R13483-2: Target-dependent combat fields (combat.distance, combat.allies_near, combat.sight) are rejected at load time
        // in both action.shared and use parameters evaluated by shared_parameters / shared.
        using TempModules badScratch = new();
        string badDir = badScratch.Module("shared-combat-bad", "extension", requires: TempModules.Require("classic", "^0.1.0"));
        badScratch.Write("shared-combat-bad/all.json", """
            [
              {
                "type": "action", "id": "bad_shared_combat", "name": "Bad Shared Combat",
                "cost": { "action": 1 }, "target": "all_enemies",
                "shared": {
                  "by_dist": "1d6 + combat.distance",
                  "by_flank": "combat.allies_near",
                  "by_sight": "if combat.sight then 4 else 1"
                },
                "always": [{ "op": "damage", "amount": "use.by_dist + use.by_flank + use.by_sight" }]
              },
              {
                "type": "item", "id": "bad_wand", "name": "Bad Wand", "kind": "blast_wand",
                "cost": 10, "currency": "classic:gold", "weight": 1,
                "parameters": {
                  "damage": "1d6 + combat.distance",
                  "bonus": "if combat.sight then 5 else 2"
                }
              },
              {
                "type": "action", "id": "shared_param_act", "name": "Shared Param Act",
                "cost": { "action": 1 }, "target": "all_enemies",
                "parameters": ["damage", "bonus"],
                "shared_parameters": ["damage", "bonus"],
                "always": [{ "op": "damage", "amount": "use.damage + use.bonus" }]
              },
              {
                "type": "character", "id": "bad_caster", "name": "Bad Caster", "race": "classic:human",
                "stats": { "str": 8, "dex": 10, "con": 10, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 10 }] },
                "combat": {
                  "actions": [
                    { "action": "shared_param_act", "name": "Wand Blast", "from_item": "blast_wand" }
                  ]
                }
              }
            ]
            """);

        ModuleSet badSet = ModuleLoader.Load(badDir, ModuleSearchPaths);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "action.shared" && d.JsonPath!.EndsWith(".shared.by_dist", StringComparison.Ordinal) && d.Message.Contains("combat.distance", StringComparison.Ordinal));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "action.shared" && d.JsonPath!.EndsWith(".shared.by_flank", StringComparison.Ordinal) && d.Message.Contains("combat.allies_near", StringComparison.Ordinal));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "action.shared" && d.JsonPath!.EndsWith(".shared.by_sight", StringComparison.Ordinal) && d.Message.Contains("combat.sight", StringComparison.Ordinal));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "use.parameter" && d.JsonPath!.EndsWith(".parameters.damage", StringComparison.Ordinal) && d.Message.Contains("combat.distance", StringComparison.Ordinal));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "use.parameter" && d.JsonPath!.EndsWith(".parameters.bonus", StringComparison.Ordinal) && d.Message.Contains("combat.sight", StringComparison.Ordinal));

        // R13483-3: An unrelated item of the same kind that lacks a missing action parameter (so Combatant.ReadUse skips it
        // for the shared action) MUST NOT be rejected when its own per-target parameter reads combat.distance.
        using TempModules coexistScratch = new();
        string coexistDir = coexistScratch.Module("shared-wand-coexist", "extension", requires: TempModules.Require("classic", "^0.1.0"));
        coexistScratch.Write("shared-wand-coexist/all.json", """
            [
              {
                "type": "item", "id": "single_target_wand", "name": "Single Target Wand", "kind": "blast_wand",
                "cost": 10, "currency": "classic:gold", "weight": 1,
                "parameters": {
                  "damage": "1d6 + combat.distance"
                }
              },
              {
                "type": "item", "id": "area_wand", "name": "Area Wand", "kind": "blast_wand",
                "cost": 20, "currency": "classic:gold", "weight": 1,
                "parameters": {
                  "damage": "2d6",
                  "bonus": "3"
                }
              },
              {
                "type": "action", "id": "shared_wand_blast", "name": "Shared Wand Blast",
                "cost": { "action": 1 }, "target": "all_enemies",
                "parameters": ["damage", "bonus"],
                "shared_parameters": ["damage", "bonus"],
                "always": [{ "op": "damage", "amount": "use.damage + use.bonus" }]
              },
              {
                "type": "character", "id": "wand_user", "name": "Wand User", "race": "classic:human",
                "stats": { "str": 8, "dex": 10, "con": 10, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 10 }] },
                "combat": {
                  "actions": [
                    { "action": "shared_wand_blast", "name": "Shared Wand Blast", "from_item": "blast_wand" }
                  ]
                }
              }
            ]
            """);

        ModuleSet coexistSet = ModuleLoader.Load(coexistDir, ModuleSearchPaths);
        Assert.True(coexistSet.IsValid, string.Join(Environment.NewLine, coexistSet.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
    }
}
