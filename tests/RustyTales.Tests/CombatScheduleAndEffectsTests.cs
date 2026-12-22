using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Focused tests for #12004 (rule-driven action-slot combat timeline,
/// combat.round_start / combat.schedule / combat.tick / combat.legal_actions /
/// combat.order / combat.effect_tick hooks, PARRY/counterattack scheduling,
/// generic resist_save with full/partial/resist dice scaling, first-class timed
/// group/ward/cloud combat effects, mid-combat save/load, schema &amp; typings).
/// </summary>
public sealed class CombatScheduleAndEffectsTests
{
    [Fact]
    public void ActionSlotTimeline_LegalActions_ParryCounter_ResistSave_AndTimedEffects_WorkEndToEnd()
    {
        using TempModules scratch = new();
        WriteCombatScheduleFixture(scratch);
        string rulesDir = Path.Combine(scratch.Root, "sched-rules");
        string campDir = Path.Combine(scratch.Root, "sched-camp");

        foreach (string dir in new[] { rulesDir, campDir })
        {
            using StringWriter sw = new();
            Assert.True(TalesCli.Run(["module", "validate", dir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        // Verify generated tales.d.ts and tales schema expose all new surfaces:
        string dts = File.ReadAllText(Path.Combine(campDir, "scripts", "out", "tales.d.ts"));
        Assert.Contains("\"combat.round_start\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"combat.schedule\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"combat.tick\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"combat.legal_actions\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"combat.order\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"combat.effect_tick\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"schedule_slot\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"adjust_slot\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"set_combat_order\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"apply_combat_effect\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"remove_combat_effect\"", dts, StringComparison.Ordinal);
        Assert.Contains("combat_clock(", dts, StringComparison.Ordinal);
        Assert.Contains("combat_schedule(", dts, StringComparison.Ordinal);
        Assert.Contains("combat_orders(", dts, StringComparison.Ordinal);
        Assert.Contains("combat_effects(", dts, StringComparison.Ordinal);

        using (StringWriter combatSchema = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "combat"], combatSchema, RepoRoot, TalesDomains.Default));
            string txt = combatSchema.ToString();
            Assert.Contains("action_slots", txt, StringComparison.Ordinal);
            Assert.Contains("ticks_per_round", txt, StringComparison.Ordinal);
            Assert.Contains("max_slots", txt, StringComparison.Ordinal);
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Start action-slot combat:
        // Round 1 schedule set by combat.schedule:
        //   tick 90: vanguard (front row, manual, slot 0)
        //   tick 70: archer (back row, manual, slot 0) -> combat.legal_actions denies melee_strike in back row!
        //   tick 60: goblin (enemy, automatic)
        //   tick 55: non-actor countdown marker (tag="blink_pulse") -> handled in combat.tick
        //   tick 50: poison_cloud timed effect (ticks on enemy group 0!)
        //   tick 40: vanguard (slot 1) -> plus PARRY counter scheduled at tick 30 when vanguard chooses parry!
        runner.Execute("start-fight", DeterministicRandom.Shared);
        CombatObservation? obs1 = runner.Fights.ObserveCombat(DeterministicRandom.Shared);
        Assert.NotNull(obs1);
        Assert.Equal("action_slots", obs1!.Clock!.ScheduleMode);
        Assert.Equal(1, obs1.Round);
        Assert.Equal(90, obs1.Clock.Tick);
        Assert.Equal(0, obs1.Clock.ActiveSlotIndex);

        string vanguardId = obs1.ActiveActorId!;
        CombatActionChoice parryChoice = obs1.PendingDecision!.Actions.Single(a => a.Name == "Parry Stance");
        // Vanguard chooses Parry Stance -> combat.order (phase="commit") sets stance="parrying" and schedules counter at tick 30!
        CampaignCombatCommandResult parryRes = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(vanguardId, parryChoice.Id, [vanguardId], null),
            DeterministicRandom.Shared);
        Assert.True(parryRes.Accepted, parryRes.Reason ?? "parry failed");

        // Next waiting manual actor must be Archer at tick 70!
        CombatObservation obs2 = parryRes.Observation;
        Assert.Equal(70, obs2.Clock!.Tick);
        string archerId = obs2.ActiveActorId!;
        Assert.NotEqual(vanguardId, archerId);
        // combat.legal_actions denied Melee Strike for back-row (row=2) Archer, leaving Cast Cloud & Cast Ward & Wait!
        Assert.DoesNotContain(obs2.PendingDecision!.Actions, a => a.Name == "Melee Strike");
        Assert.Contains(obs2.PendingDecision.Actions, a => a.Name == "Cast Poison Cloud");

        // Archer casts Poison Cloud (applies group timed effect tick_at=50, rounds=2, decay=1) on enemy!
        CombatActionChoice cloudChoice = obs2.PendingDecision.Actions.Single(a => a.Name == "Cast Poison Cloud");
        string goblinId = cloudChoice.Targets.Single().Id;
        CampaignCombatCommandResult cloudRes = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(archerId, cloudChoice.Id, [goblinId], null),
            DeterministicRandom.Shared);
        Assert.True(cloudRes.Accepted, cloudRes.Reason ?? "cloud cast failed");

        // After tick 70, timeline runs:
        //   tick 60 -> goblin acts automatically
        //   tick 55 -> blink_pulse non-actor slot triggers combat.tick
        //   tick 50 -> poison_cloud ticks on goblin (on_tick resist_save + combat.effect_tick)!
        //   tick 40 -> vanguard's 2nd slot (slot_index = 1) pauses for manual input!
        CombatObservation obs3 = cloudRes.Observation;
        Assert.Equal(1, obs3.Round);
        Assert.Equal(40, obs3.Clock!.Tick);
        Assert.Equal(vanguardId, obs3.ActiveActorId);
        Assert.Equal(1, obs3.Clock.ActiveSlotIndex);
        // Verify timeline order recorded in script variable:
        string log = runner.State.Variables["timeline_log"].Text;
        Assert.Contains("r1:t90", log, StringComparison.Ordinal);
        Assert.Contains("r1:t70", log, StringComparison.Ordinal);
        Assert.Contains("r1:t60", log, StringComparison.Ordinal);
        Assert.Contains("r1:t55:blink_pulse", log, StringComparison.Ordinal);
        Assert.Contains("eff:poison_cloud:r1:t50", log, StringComparison.Ordinal);
        Assert.Contains("r1:t40", log, StringComparison.Ordinal);
        Assert.True(log.IndexOf("r1:t90", StringComparison.Ordinal) < log.IndexOf("r1:t70", StringComparison.Ordinal));
        Assert.True(log.IndexOf("r1:t70", StringComparison.Ordinal) < log.IndexOf("r1:t60", StringComparison.Ordinal));
        Assert.True(log.IndexOf("r1:t60", StringComparison.Ordinal) < log.IndexOf("r1:t55:blink_pulse", StringComparison.Ordinal));
        Assert.True(log.IndexOf("r1:t55:blink_pulse", StringComparison.Ordinal) < log.IndexOf("eff:poison_cloud:r1:t50", StringComparison.Ordinal));
        Assert.True(log.IndexOf("eff:poison_cloud:r1:t50", StringComparison.Ordinal) < log.IndexOf("r1:t40", StringComparison.Ordinal));

        // Verify timed effect and PARRY stance survive mid-combat save & reload!
        Assert.Contains(obs3.TimedEffects, e => e.Tag == "poison_cloud" && e.RemainingRounds == 1 && e.Power == 2m);
        Assert.Contains(obs3.CombatantOrders, o => o.ActorId == vanguardId && o.Stance == "parrying");

        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadProblems = [];
        CampaignState? reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "combat-sched-save.json", set, loadProblems);
        Assert.True(reloadedState is not null, string.Join(Environment.NewLine, loadProblems));
        CampaignRunner reloaded = new(rules, reloadedState!);
        CombatObservation? restoredObs = reloaded.Fights.ObserveCombat(DeterministicRandom.Shared);
        Assert.NotNull(restoredObs);
        Assert.Equal(40, restoredObs!.Clock!.Tick);
        Assert.Contains(restoredObs.TimedEffects, e => e.Tag == "poison_cloud" && e.RemainingRounds == 1);
        Assert.Contains(restoredObs.CombatantOrders, o => o.ActorId == vanguardId && o.Stance == "parrying");

        // Vanguard waits on slot 1 (tick 40) -> tick 30 parry_counter slot executes via combat.order (phase="execute")
        // dealing counter damage to goblin, then round 1 ends and round 2 begins at tick 90!
        CombatActionChoice waitChoice = restoredObs.PendingDecision!.Actions.Single(a => a.Name == "Wait");
        CampaignCombatCommandResult afterWait = reloaded.Fights.SubmitCombat(
            new CombatCommand.UseAction(vanguardId, waitChoice.Id, [vanguardId], null),
            DeterministicRandom.Shared);
        Assert.True(afterWait.Accepted, afterWait.Reason ?? "wait failed");
        string logAfter = reloaded.State.Variables["timeline_log"].Text;
        Assert.Contains("counter:t30", logAfter, StringComparison.Ordinal);
        // R12004-15: saving/reloading while waiting on tick 40 must NOT replay tick 40's combat.tick!
        Assert.Equal(1, logAfter.Split('|').Count(entry => entry == "r1:t40"));
        Assert.Equal(2, afterWait.Observation.Round);
        Assert.Equal(90, afterWait.Observation.Clock!.Tick);
    }

    [Fact]
    public void ResistSave_ProducesFullPartialAndResistedOutcomes_AndReadsTimedWardPower()
    {
        using TempModules scratch = new();
        WriteResistSaveFixture(scratch);
        string campDir = Path.Combine(scratch.Root, "res-camp");
        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 77);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        runner.Execute("start-resist-fight", DeterministicRandom.Shared);
        CombatObservation? obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared);
        Assert.NotNull(obs);
        string casterId = obs!.ActiveActorId!;

        // 1. Cast Fire Blast against 3 enemies with different fixed resist thresholds (roll is fixed "50"):
        //    - low_res: resist=20 (50 > 20 -> FULL: 4d6 = 4 dice!)
        //    - mid_res: resist=60, full_threshold=30 (30 < 50 <= 60 -> PARTIAL: 0.5 * 4 = 2d6 = 2 dice!)
        //    - high_res: resist=90, full_threshold=60 (50 <= 60 -> RESIST: 0 damage!)
        CombatActionChoice blast = obs.PendingDecision!.Actions.Single(a => a.Name == "Fire Blast");
        List<string> targetIds = blast.Targets.Select(t => t.Id).ToList();
        CampaignCombatCommandResult res1 = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(casterId, blast.Id, targetIds, null),
            DeterministicRandom.Shared);
        Assert.True(res1.Accepted, res1.Reason ?? "blast failed");

        List<CombatResistSaveFact> saveFacts = res1.Observation.Facts.OfType<CombatResistSaveFact>().ToList();
        Assert.Equal(3, saveFacts.Count);
        CombatResistSaveFact lowFact = saveFacts.Single(f => f.Who == "Low Resist");
        CombatResistSaveFact midFact = saveFacts.Single(f => f.Who == "Mid Resist");
        CombatResistSaveFact highFact = saveFacts.Single(f => f.Who == "High Resist");

        Assert.Equal("full", lowFact.Outcome);
        Assert.True(lowFact.Magnitude >= 4m && lowFact.Magnitude <= 24m);
        // Full rolls 4d6 (1 roll entry with 4 dice or 4 dice total) vs partial rolls 2d6!
        Assert.Equal(4, lowFact.Rolls.Sum(r => r.Faces.Count));

        Assert.Equal("partial", midFact.Outcome);
        Assert.True(midFact.Magnitude >= 2m && midFact.Magnitude <= 12m);
        Assert.Equal(2, midFact.Rolls.Sum(r => r.Faces.Count));

        Assert.Equal("resist", highFact.Outcome);
        Assert.Equal(0m, highFact.Magnitude);
        Assert.Equal(100m, res1.Observation.Combatants.Single(c => c.Name == "High Resist").Tracks["hp"]);

        // 2. Round 2: apply timed ward (tag="fire_ward", power=3) onto Low Resist (whose base resist is 20):
        //    threshold = target.resist + target.combat_effect.fire_ward * 20 = 20 + 60 = 80,
        //    full_threshold = threshold / 2 = 40. Against roll=50, Low Resist now gets PARTIAL instead of FULL!
        CombatObservation? obs2 = runner.Fights.ObserveCombat(DeterministicRandom.Shared);
        CombatActionChoice wardAction = obs2!.PendingDecision!.Actions.Single(a => a.Name == "Grant Fire Ward");
        string lowId = wardAction.Targets.Single(t => t.Name == "Low Resist").Id;
        CampaignCombatCommandResult wardRes = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(casterId, wardAction.Id, [lowId], null),
            DeterministicRandom.Shared);
        Assert.True(wardRes.Accepted, wardRes.Reason ?? "ward failed");
        Assert.Contains(wardRes.Observation.TimedEffects, e => e.Tag == "fire_ward" && e.Power == 3m);

        CombatObservation? obs3 = runner.Fights.ObserveCombat(DeterministicRandom.Shared);
        CombatActionChoice blast2 = obs3!.PendingDecision!.Actions.Single(a => a.Name == "Fire Blast");
        CampaignCombatCommandResult res2 = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(casterId, blast2.Id, blast2.Targets.Select(t => t.Id).ToList(), null),
            DeterministicRandom.Shared);
        Assert.True(res2.Accepted, res2.Reason ?? "blast 2 failed");
        CombatResistSaveFact wardedLowFact = res2.Observation.Facts.OfType<CombatResistSaveFact>().Last(f => f.Who == "Low Resist");
        Assert.Equal("partial", wardedLowFact.Outcome);
        Assert.Equal(80m, wardedLowFact.Threshold);

        // 3. Dispel timed ward via remove_combat_effect -> ward disappears!
        CombatObservation? obs4 = runner.Fights.ObserveCombat(DeterministicRandom.Shared);
        CombatActionChoice dispel = obs4!.PendingDecision!.Actions.Single(a => a.Name == "Dispel Wards");
        CampaignCombatCommandResult dispelRes = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(casterId, dispel.Id, [lowId], null),
            DeterministicRandom.Shared);
        Assert.True(dispelRes.Accepted, dispelRes.Reason ?? "dispel failed");
        Assert.DoesNotContain(dispelRes.Observation.TimedEffects, e => e.Tag == "fire_ward");
    }

    [Fact]
    public void LegalActionsHook_SeesCandidatesJsonAndLiveCombatOrders_AndFiltersPureMoves()
    {
        // Covers R12004-1 (candidates_json + live combat_orders fields) and R12004-3 (filtering pure moves).
        using TempModules scratch = new();
        scratch.Manifest("la-art", """
            { "format": 1, "id": "la-art", "kind": "assets", "version": "1.0.0", "title": "LA Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "la-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "la-rules", "kind": "ruleset", "version": "1.0.0", "title": "LA Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "ranger", "name": "Ranger", "levels": [ { "xp": 0, "hp": "40" } ] },
              {
                "type": "item",
                "id": "charged_bow",
                "name": "Charged Bow",
                "kind": "weapon",
                "cost": 25,
                "currency": "gp",
                "weight": 2,
                "charges": 2,
                "combat_use": { "action": { "action": "long_shot" } }
              },
              {
                "type": "action",
                "id": "long_shot",
                "name": "Long Shot",
                "cost": { "act": 1 },
                "range": 6,
                "target": "enemy",
                "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "5" } ]
              },
              {
                "type": "action",
                "id": "stride",
                "name": "Stride",
                "cost": { "move": 1 },
                "target": "self",
                "always": [ { "op": "move", "distance": "2" } ]
              },
              {
                "type": "action",
                "id": "wait",
                "name": "Wait",
                "cost": { "act": 1 },
                "target": "self",
                "always": []
              },
              {
                "type": "character",
                "id": "dummy",
                "name": "Dummy",
                "vitals": { "tracks": { "hp": "50" } },
                "combat": { "xp": 5, "actions": [ { "action": "wait" } ] }
              },
              {
                "type": "combat",
                "id": "grid_fight",
                "name": "Grid Fight",
                "field": { "width": 5, "height": 3, "metric": "chebyshev" },
                "initiative": "10",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "track": "hp",
                "round_seconds": 6,
                "budget": [
                  { "id": "act", "per_turn": 1 },
                  { "id": "move", "per_turn": 1 }
                ],
                "defeated": "self.hp <= 0",
                "dead": "never",
                "actions": [
                  { "action": "stride" },
                  { "action": "wait" }
                ]
              },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "attributes": ["str"],
                "attribute_roll": "10",
                "starting": { "ranger": { "gp": "10" } }
              }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "la-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "la-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "LA Camp",
              "provenance": "Test fixture",
              "requires": [
                { "id": "la-rules", "version": ">=1.0.0" },
                { "id": "la-art", "version": ">=1.0.0" }
              ],
              "scripts": { "files": ["scripts/legal.ts"], "state": {} }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "probe", "value_type": "text", "initial": "\"\"" },
              {
                "type": "area",
                "id": "yard",
                "name": "Yard",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "encounter",
                "id": "range_test",
                "name": "Range Test",
                "terrain": [
                  ".....",
                  ".....",
                  "....."
                ],
                "members": [ { "character": "la-rules:dummy", "count": 1 } ]
              },
              {
                "type": "event",
                "id": "start_range",
                "kind": "combat",
                "encounter": "range_test",
                "combat": "la-rules:grid_fight",
                "party_start": [0, 1],
                "enemies_start": [4, 1]
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Hero",
                "race": "la-rules:human",
                "vitals": { "tracks": { "hp": { "current": 40, "max": 40 } } },
                "stats": { "str": 12 },
                "progression": {
                  "creation": "la-rules:standard",
                  "levels": [ { "class": "la-rules:ranger", "gain": 40 } ],
                  "experience": 0
                },
                "belongings": { "balances": { "gp": 10 }, "equipment": [ { "item": "la-rules:charged_bow" } ] },
                "combat": { "control": "manual" }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "LA Camp",
                "start": { "area": "yard", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "legal.ts"), """
            command("go", () => {
                op({ op: "run_event", event: "la-camp:start_range" });
            });

            hook("combat.legal_actions", (q) => {
                if (q.side !== 0) {
                    return null;
                }
                const cands = JSON.parse(q.candidates_json) as Array<{
                    id: string;
                    action_id: string;
                    name: string;
                    item_charges: number | null;
                    is_move: boolean;
                    targets: Array<{ id: string; distance: number }>;
                }>;
                const shot = cands.find(c => c.action_id === "la-rules:long_shot");
                const moveCand = cands.find(c => c.is_move);
                const orders = combat_orders();
                const hero = orders.find(o => o.actor === q.actor_id);
                const dist = shot && shot.targets.length > 0 ? shot.targets[0]!.distance : -1;
                const charges = hero ? (hero.item_charges["la-rules:charged_bow"] ?? -1) : -1;
                const hp = hero ? (hero.tracks["hp"] ?? -1) : -1;
                const actBudget = hero ? (hero.budget["act"] ?? -1) : -1;
                const x = hero ? hero.x : -1;
                const allLiveMatch =
                    dist === 4
                    && charges === 2
                    && (shot?.item_charges ?? -1) === 2
                    && hp === 40
                    && actBudget === 1
                    && x === 0
                    && moveCand !== undefined;
                if (!allLiveMatch) {
                    // Fail loudly if any live candidates_json / combat_orders field is wrong by denying Long Shot instead.
                    return JSON.stringify({ deny: ["la-rules:long_shot"] });
                }
                // Deny pure move actions!
                return JSON.stringify({ deny: ["la-rules:stride"] });
            });
            """);

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 11);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("go", DeterministicRandom.Shared);

        CombatObservation? obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared);
        Assert.NotNull(obs);

        // Pure move ("Stride") must be stripped from offered actions AND Long Shot kept (proving all live candidates_json + combat_orders fields matched)!
        Assert.DoesNotContain(obs!.PendingDecision!.Actions, a => a.ActionId == "la-rules:stride");
        Assert.Contains(obs.PendingDecision.Actions, a => a.ActionId == "la-rules:long_shot");
        CampaignCombatCommandResult deniedMove = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(obs.ActiveActorId!, "la-rules:stride", [obs.ActiveActorId!], [new Cell(1, 1)]),
            DeterministicRandom.Shared);
        Assert.False(deniedMove.Accepted);
    }

    [Fact]
    public void ScriptResistSave_AndAutomaticResistSave_RouteThroughShieldAbsorptionAndHitReactions()
    {
        // Covers R12004-2 (script op resist_save) and R12004-6 (shield absorption + hit reactions on resist_save damage).
        using TempModules scratch = new();
        scratch.Manifest("rs-art", """
            { "format": 1, "id": "rs-art", "kind": "assets", "version": "1.0.0", "title": "RS Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "rs-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "rs-rules", "kind": "ruleset", "version": "1.0.0", "title": "RS Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              {
                "type": "track",
                "id": "barrier",
                "name": "Barrier",
                "min": 0,
                "max": "20",
                "start": "10",
                "absorbs": { "track": "hp", "ratio": "1" }
              },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "mage", "name": "Mage", "levels": [ { "xp": 0, "hp": "50" } ] },
              {
                "type": "action",
                "id": "wait",
                "name": "Wait",
                "cost": { "act": 1 },
                "target": "self",
                "always": []
              },
              {
                "type": "action",
                "id": "brace",
                "name": "Brace",
                "cost": {},
                "target": "self",
                "always": [ { "op": "reduce_damage", "amount": "4" } ]
              },
              {
                "type": "reaction",
                "id": "auto_brace",
                "name": "Auto Brace",
                "trigger": "hit",
                "cost": { "react": 1 },
                "use": { "action": "brace" }
              },
              {
                "type": "action",
                "id": "scorch",
                "name": "Scorch",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": [
                  {
                    "op": "resist_save",
                    "effect": "fire",
                    "threshold": "10",
                    "roll": "90",
                    "amount": "12",
                    "damage_type": "fire"
                  }
                ]
              },
              {
                "type": "action",
                "id": "script_blast",
                "name": "Script Blast",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": []
              },
              {
                "type": "character",
                "id": "warded_golem",
                "name": "Warded Golem",
                "vitals": { "tracks": { "hp": "50", "barrier": "10" } },
                "combat": { "xp": 10, "reactions": ["auto_brace"], "actions": [ { "action": "wait" } ] }
              },
              {
                "type": "combat",
                "id": "standard",
                "name": "Standard",
                "initiative": "10",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "track": "hp",
                "round_seconds": 6,
                "budget": [
                  { "id": "act", "per_turn": 1 },
                  { "id": "react", "per_turn": 2 }
                ],
                "defeated": "self.hp <= 0",
                "dead": "never",
                "actions": [
                  { "action": "scorch" },
                  { "action": "script_blast" },
                  { "action": "wait" }
                ]
              },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "attributes": ["str"],
                "attribute_roll": "10",
                "starting": { "mage": { "gp": "10" } }
              }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "rs-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "rs-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "RS Camp",
              "provenance": "Test fixture",
              "requires": [
                { "id": "rs-rules", "version": ">=1.0.0" },
                { "id": "rs-art", "version": ">=1.0.0" }
              ],
              "scripts": { "files": ["scripts/rs.ts"], "state": {} }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              {
                "type": "area",
                "id": "arena",
                "name": "Arena",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "encounter",
                "id": "golem_fight",
                "name": "Golem Fight",
                "members": [ { "character": "rs-rules:warded_golem", "count": 1 } ]
              },
              {
                "type": "event",
                "id": "start_golem",
                "kind": "combat",
                "encounter": "golem_fight",
                "combat": "rs-rules:standard"
              },
              {
                "type": "character",
                "id": "caster",
                "name": "Caster",
                "race": "rs-rules:human",
                "vitals": { "tracks": { "hp": { "current": 50, "max": 50 }, "barrier": { "current": 10, "max": 20 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "rs-rules:standard", "levels": [ { "class": "rs-rules:mage", "gain": 50 } ], "experience": 0 },
                "belongings": { "balances": { "gp": 10 } },
                "combat": { "control": "manual" }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "RS Camp",
                "start": { "area": "arena", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["caster"]
              }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "rs.ts"), """
            command("go", () => {
                op({ op: "run_event", event: "rs-camp:start_golem" });
            });

            hook("combat.order", {
                when: (q) => q.phase === "commit" && q.action_id === "rs-rules:script_blast",
                run: (q) => {
                    const target = q.targets[0];
                    if (target) {
                        op({
                            op: "resist_save",
                            actor: q.actor_id,
                            target,
                            effect: "frost",
                            threshold: 10,
                            roll: 90,
                            amount: 10,
                            damage_type: "cold",
                        });
                    }
                    return true as const;
                },
            });
            """);

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 13);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("go", DeterministicRandom.Shared);

        CombatObservation obs1 = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        string casterId = obs1.ActiveActorId!;
        CombatActionChoice scorch = obs1.PendingDecision!.Actions.Single(a => a.Name == "Scorch");
        string golemId = scorch.Targets.Single().Id;

        // Round 1: Scorch deals 12 fire via automatic resist_save -> Auto Brace reduces by 4 to 8 -> Barrier (10) absorbs all 8 (remaining 2), HP stays 50!
        CampaignCombatCommandResult r1 = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(casterId, scorch.Id, [golemId], null),
            DeterministicRandom.Shared);
        Assert.True(r1.Accepted, r1.Reason ?? "scorch failed");
        Assert.Contains(r1.Observation.Facts, f => f is ReactionFact { Reaction: "Auto Brace" });
        CombatantObservation golemAfter1 = r1.Observation.Combatants.Single(c => c.Id == golemId);
        Assert.Equal(2m, golemAfter1.Tracks["barrier"]);
        Assert.Equal(50m, golemAfter1.Tracks["hp"]);

        // Round 2: Script Blast calls op({ op: "resist_save", amount: 10 }) directly from TS!
        // Auto Brace reduces 10 by 4 -> 6; Barrier absorbs 2 (to 0) and HP takes remaining 4 (50 -> 46)!
        CombatObservation obs2 = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        CombatActionChoice scriptBlast = obs2.PendingDecision!.Actions.Single(a => a.Name == "Script Blast");
        CampaignCombatCommandResult r2 = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(casterId, scriptBlast.Id, [golemId], null),
            DeterministicRandom.Shared);
        Assert.True(r2.Accepted, r2.Reason ?? "script blast failed");
        Assert.Contains(r2.Observation.Facts, f => f is CombatResistSaveFact { Effect: "frost", Outcome: "full", Magnitude: 10m });
        CombatantObservation golemAfter2 = r2.Observation.Combatants.Single(c => c.Id == golemId);
        Assert.Equal(0m, golemAfter2.Tracks["barrier"]);
        Assert.Equal(46m, golemAfter2.Tracks["hp"]);
    }

    [Fact]
    public void TimedEffectPulse_ResumesRemainingTargetsAndDecaysAfterManualReaction()
    {
        // Covers R12004-4: manual hit reaction mid-timed-effect pulse resumes remaining targets, fires combat.effect_tick, and decrements duration.
        using TempModules scratch = new();
        scratch.Manifest("tp-art", """
            { "format": 1, "id": "tp-art", "kind": "assets", "version": "1.0.0", "title": "TP Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "tp-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "tp-rules", "kind": "ruleset", "version": "1.0.0", "title": "TP Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "fighter", "name": "Fighter", "reactions": ["manual_guard"], "levels": [ { "xp": 0, "hp": "50" } ] },
              { "type": "condition", "id": "chilled", "name": "Chilled", "modifiers": [] },
              {
                "type": "action",
                "id": "wait",
                "name": "Wait",
                "cost": { "act": 1 },
                "target": "self",
                "always": []
              },
              {
                "type": "action",
                "id": "ward_block",
                "name": "Ward Block",
                "cost": {},
                "target": "self",
                "always": [ { "op": "reduce_damage", "amount": "3" } ]
              },
              {
                "type": "reaction",
                "id": "manual_guard",
                "name": "Manual Guard",
                "trigger": "hit",
                "cost": { "react": 1 },
                "use": { "action": "ward_block" }
              },
              {
                "type": "action",
                "id": "cast_miasma",
                "name": "Cast Miasma",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": [
                  {
                    "op": "apply_combat_effect",
                    "kind": "cloud",
                    "tag": "miasma",
                    "name": "Miasma",
                    "scope": "side",
                    "power": "3",
                    "rounds": "2",
                    "tick_at": "50",
                    "decay": "1",
                    "on_tick": [
                      { "op": "damage", "track": "hp", "to": "target", "amount": "10" },
                      { "op": "apply_condition", "condition": "chilled", "to": "target" }
                    ]
                  }
                ]
              },
              {
                "type": "character",
                "id": "lich",
                "name": "Lich",
                "vitals": { "tracks": { "hp": "80" } },
                "combat": { "xp": 10, "actions": [ { "action": "cast_miasma" }, { "action": "wait" } ] }
              },
              {
                "type": "combat",
                "id": "timeline",
                "name": "Timeline",
                "board_width": 2,
                "schedule": { "mode": "action_slots", "ticks_per_round": 100, "direction": "descending", "max_slots": 2 },
                "track": "hp",
                "round_seconds": 6,
                "budget": [
                  { "id": "act", "per_turn": 1 },
                  { "id": "react", "per_turn": 1 }
                ],
                "defeated": "self.hp <= 0",
                "dead": "never",
                "actions": [ { "action": "wait" } ]
              },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "attributes": ["str"],
                "attribute_roll": "10",
                "starting": { "fighter": { "gp": "10" } }
              }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "tp-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "tp-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "TP Camp",
              "provenance": "Test fixture",
              "requires": [
                { "id": "tp-rules", "version": ">=1.0.0" },
                { "id": "tp-art", "version": ">=1.0.0" }
              ],
              "scripts": { "files": ["scripts/tp.ts"], "state": {} }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "tick_count", "value_type": "number", "initial": "0" },
              {
                "type": "area",
                "id": "arena",
                "name": "Arena",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "encounter",
                "id": "lich_fight",
                "name": "Lich Fight",
                "members": [ { "character": "tp-rules:lich", "count": 1 } ]
              },
              {
                "type": "event",
                "id": "start_lich",
                "kind": "combat",
                "encounter": "lich_fight",
                "combat": "tp-rules:timeline"
              },
              {
                "type": "character",
                "id": "hero1",
                "name": "Hero One",
                "race": "tp-rules:human",
                "vitals": { "tracks": { "hp": { "current": 50, "max": 50 } } },
                "stats": { "str": 10 },
                "progression": {
                  "creation": "tp-rules:standard",
                  "levels": [ { "class": "tp-rules:fighter", "gain": 50 } ],
                  "experience": 0
                },
                "belongings": { "balances": { "gp": 10 } },
                "combat": { "control": "manual" }
              },
              {
                "type": "character",
                "id": "hero2",
                "name": "Hero Two",
                "race": "tp-rules:human",
                "vitals": { "tracks": { "hp": { "current": 50, "max": 50 } } },
                "stats": { "str": 10 },
                "progression": {
                  "creation": "tp-rules:standard",
                  "levels": [ { "class": "tp-rules:fighter", "gain": 50 } ],
                  "experience": 0
                },
                "belongings": { "balances": { "gp": 10 } },
                "combat": { "control": "manual" }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "TP Camp",
                "start": { "area": "arena", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero1", "hero2"]
              }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "tp.ts"), """
            command("go", () => {
                op({ op: "run_event", event: "tp-camp:start_lich" });
            });

            hook("combat.schedule", () => {
                const orders = combat_orders();
                const lich = orders.find(o => o.name === "Lich");
                const h1 = orders.find(o => o.name === "Hero One");
                if (lich) {
                    op({ op: "schedule_slot", actor: lich.actor, tick: 80, slot: 0 });
                }
                if (h1) {
                    op({ op: "schedule_slot", actor: h1.actor, tick: 20, slot: 0 });
                }
                return "ok";
            });

            on("combat.effect_tick", (e) => {
                if (e.tag === "miasma") {
                    const n = Number(read("vars.tick_count"));
                    op({ op: "set_variable", variable: "tp-camp:tick_count", value: n + 1 });
                }
            });
            """);

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 19);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("go", DeterministicRandom.Shared);

        // Lich acts at tick 80, casts Miasma (tick_at=50); tick 50 pulses on Hero One -> suspends for Manual Guard!
        // Save and reload mid-reaction to verify trailing apply_condition survives save/load too (R12004-10)!
        CombatObservation obs1 = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Equal(CombatPhase.AwaitingInterrupt, obs1.Phase);
        Assert.Equal(CombatDecisionKind.Interrupt, obs1.PendingDecision!.Kind);
        string savedMidPulse = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> pulseLoadProblems = [];
        CampaignState? loadedMidPulse = SaveFile.Read(Encoding.UTF8.GetBytes(savedMidPulse), "mid-pulse.json", set, pulseLoadProblems);
        Assert.True(loadedMidPulse is not null, string.Join(Environment.NewLine, pulseLoadProblems));
        CampaignRunner resumedRunner = new(rules, loadedMidPulse!);
        CombatObservation obs1Reloaded = resumedRunner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        string firstOption = obs1Reloaded.PendingDecision!.Options!.Single().Id;
        CampaignCombatCommandResult r1 = resumedRunner.Fights.SubmitCombat(
            new CombatCommand.Decide(obs1Reloaded.PendingDecision.Id, firstOption),
            DeterministicRandom.Shared);
        Assert.True(r1.Accepted, r1.Reason ?? "interrupt 1 failed");

        // Now pulse MUST resume onto Hero Two and suspend for Hero Two's Manual Guard!
        CombatObservation obs2 = r1.Observation;
        Assert.Equal(CombatPhase.AwaitingInterrupt, obs2.Phase);
        Assert.Equal(CombatDecisionKind.Interrupt, obs2.PendingDecision!.Kind);
        // Decline Hero Two's guard so Hero Two takes full 10 damage!
        CampaignCombatCommandResult r2 = resumedRunner.Fights.SubmitCombat(
            new CombatCommand.Decide(obs2.PendingDecision.Id, null),
            DeterministicRandom.Shared);
        Assert.True(r2.Accepted, r2.Reason ?? "interrupt 2 failed");

        // Now both heroes took damage (Hero One: 50-7=43, Hero Two: 50-10=40) AND BOTH received Chilled (R12004-10),
        // combat.effect_tick fired once, and Miasma decayed from power 3/rounds 2 to power 2/rounds 1!
        CombatObservation obs3 = r2.Observation;
        Assert.Equal(CombatPhase.AwaitingAction, obs3.Phase);
        Assert.Equal(20, obs3.Clock!.Tick);
        Assert.Equal(43m, obs3.Combatants.Single(c => c.Name == "Hero One").Tracks["hp"]);
        Assert.Equal(40m, obs3.Combatants.Single(c => c.Name == "Hero Two").Tracks["hp"]);
        Assert.Contains("tp-rules:chilled", obs3.Combatants.Single(c => c.Name == "Hero One").Conditions!);
        Assert.Contains("tp-rules:chilled", obs3.Combatants.Single(c => c.Name == "Hero Two").Conditions!);
        Assert.Equal(1m, resumedRunner.State.Variables["tick_count"].Number);
        Assert.Contains(obs3.TimedEffects, e => e.Tag == "miasma" && e.RemainingRounds == 1 && e.Power == 2m);
    }

    [Fact]
    public void ScriptedEffectTickPulse_ResumesQueuedResistSavesAndDecrementsDurationAcrossReaction()
    {
        // Covers R12004-11: scripted combat.effect_tick queuing two resist_save ops resumes the second save AND decrements duration after a manual hit reaction.
        using TempModules scratch = new();
        scratch.Manifest("sp-art", """
            { "format": 1, "id": "sp-art", "kind": "assets", "version": "1.0.0", "title": "SP Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "sp-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "sp-rules", "kind": "ruleset", "version": "1.0.0", "title": "SP Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "fighter", "name": "Fighter", "reactions": ["manual_guard"], "levels": [ { "xp": 0, "hp": "50" } ] },
              { "type": "action", "id": "wait", "name": "Wait", "cost": { "act": 1 }, "target": "self", "always": [] },
              { "type": "action", "id": "ward_block", "name": "Ward Block", "cost": {}, "target": "self", "always": [ { "op": "reduce_damage", "amount": "2" } ] },
              { "type": "reaction", "id": "manual_guard", "name": "Manual Guard", "trigger": "hit", "cost": { "react": 1 }, "use": { "action": "ward_block" } },
              {
                "type": "action",
                "id": "cast_fog",
                "name": "Cast Fog",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": [
                  { "op": "apply_combat_effect", "kind": "cloud", "tag": "acid_fog", "name": "Acid Fog", "scope": "side", "power": "2", "rounds": "2", "tick_at": "50" }
                ]
              },
              { "type": "character", "id": "hag", "name": "Hag", "vitals": { "tracks": { "hp": "60" } }, "combat": { "xp": 10, "actions": [ { "action": "cast_fog" }, { "action": "wait" } ] } },
              {
                "type": "combat",
                "id": "timeline",
                "name": "Timeline",
                "schedule": { "mode": "action_slots", "ticks_per_round": 100, "direction": "descending", "max_slots": 2 },
                "track": "hp",
                "round_seconds": 6,
                "budget": [ { "id": "act", "per_turn": 1 }, { "id": "react", "per_turn": 1 } ],
                "defeated": "self.hp <= 0",
                "dead": "never",
                "actions": [ { "action": "wait" } ]
              },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "fighter": { "gp": "10" } } }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "sp-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "sp-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "SP Camp",
              "provenance": "Test fixture",
              "requires": [
                { "id": "sp-rules", "version": ">=1.0.0" },
                { "id": "sp-art", "version": ">=1.0.0" }
              ],
              "scripts": { "files": ["scripts/sp.ts"], "state": {} }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "area", "id": "arena", "name": "Arena", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              { "type": "encounter", "id": "hag_fight", "name": "Hag Fight", "members": [ { "character": "sp-rules:hag", "count": 1 } ] },
              { "type": "event", "id": "start_hag", "kind": "combat", "encounter": "hag_fight", "combat": "sp-rules:timeline" },
              {
                "type": "character", "id": "hero1", "name": "Hero One", "race": "sp-rules:human",
                "vitals": { "tracks": { "hp": { "current": 50, "max": 50 } } },
                "stats": { "str": 10 },
                "progression": {
                  "creation": "sp-rules:standard",
                  "levels": [ { "class": "sp-rules:fighter", "gain": 50 } ],
                  "experience": 0
                },
                "belongings": { "balances": { "gp": 10 } },
                "combat": { "control": "manual" }
              },
              {
                "type": "character", "id": "hero2", "name": "Hero Two", "race": "sp-rules:human",
                "vitals": { "tracks": { "hp": { "current": 50, "max": 50 } } },
                "stats": { "str": 10 },
                "progression": {
                  "creation": "sp-rules:standard",
                  "levels": [ { "class": "sp-rules:fighter", "gain": 50 } ],
                  "experience": 0
                },
                "belongings": { "balances": { "gp": 10 } },
                "combat": { "control": "manual" }
              },
              { "type": "campaign", "id": "main", "name": "SP Camp", "start": { "area": "arena", "entry": "start" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero1", "hero2"] }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "sp.ts"), """
            command("go", () => {
                op({ op: "run_event", event: "sp-camp:start_hag" });
            });

            hook("combat.schedule", () => {
                const orders = combat_orders();
                const hag = orders.find(o => o.name === "Hag");
                const h1 = orders.find(o => o.name === "Hero One");
                if (hag) {
                    op({ op: "schedule_slot", actor: hag.actor, tick: 80, slot: 0 });
                }
                if (h1) {
                    op({ op: "schedule_slot", actor: h1.actor, tick: 20, slot: 0 });
                }
                return "ok";
            });

            on("combat.effect_tick", (e) => {
                if (e.tag === "acid_fog") {
                    for (const tid of e.affected_actors) {
                        op({
                            op: "resist_save",
                            actor: e.owner,
                            target: tid,
                            effect: "acid",
                            threshold: 10,
                            roll: 90,
                            amount: 8,
                            damage_type: "acid",
                        });
                    }
                }
            });
            """);

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 51));
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("go", DeterministicRandom.Shared);

        // First queued resist_save hits Hero One -> suspends on Manual Guard! Save/reload mid-reaction!
        CombatObservation obs1 = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Equal(CombatPhase.AwaitingInterrupt, obs1.Phase);
        string saved = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadErrs = [];
        CampaignState? reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "script-pulse.json", set, loadErrs);
        Assert.True(reloadedState is not null, string.Join(Environment.NewLine, loadErrs));
        CampaignRunner resumed = new(rules, reloadedState!);

        CombatObservation obs1r = resumed.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        CampaignCombatCommandResult r1 = resumed.Fights.SubmitCombat(
            new CombatCommand.Decide(obs1r.PendingDecision!.Id, obs1r.PendingDecision.Options!.Single().Id),
            DeterministicRandom.Shared);
        Assert.True(r1.Accepted, r1.Reason ?? "r1 failed");

        // Second queued resist_save MUST now run on Hero Two and suspend for Hero Two's Manual Guard!
        Assert.Equal(CombatPhase.AwaitingInterrupt, r1.Observation.Phase);
        CampaignCombatCommandResult r2 = resumed.Fights.SubmitCombat(
            new CombatCommand.Decide(r1.Observation.PendingDecision!.Id, null),
            DeterministicRandom.Shared);
        Assert.True(r2.Accepted, r2.Reason ?? "r2 failed");

        // Both heroes took damage (Hero One: 50-6=44, Hero Two: 50-8=42), and Acid Fog decremented from 2 rounds to 1!
        Assert.Equal(CombatPhase.AwaitingAction, r2.Observation.Phase);
        Assert.Equal(44m, r2.Observation.Combatants.Single(c => c.Name == "Hero One").Tracks["hp"]);
        Assert.Equal(42m, r2.Observation.Combatants.Single(c => c.Name == "Hero Two").Tracks["hp"]);
        Assert.Contains(r2.Observation.TimedEffects, e => e.Tag == "acid_fog" && e.RemainingRounds == 1);
    }

    [Fact]
    public void ResistSave_FullNegationDoesNotRollAmountDice()
    {
        // Covers R12004-12: amount: "2d13" with full_threshold: "100" must NOT roll d13 dice on negation.
        using TempModules scratch = new();
        scratch.Manifest("neg-art", """
            { "format": 1, "id": "neg-art", "kind": "assets", "version": "1.0.0", "title": "Neg Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "neg-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "neg-rules", "kind": "ruleset", "version": "1.0.0", "title": "Neg Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "mage", "name": "Mage", "levels": [ { "xp": 0, "hp": "50" } ] },
              { "type": "action", "id": "wait", "name": "Wait", "cost": { "act": 1 }, "target": "self", "always": [] },
              {
                "type": "action",
                "id": "negated_bolt",
                "name": "Negated Bolt",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": [
                  { "op": "resist_save", "effect": "arcane", "threshold": "100", "full_threshold": "100", "amount": "2d13", "damage_type": "arcane" }
                ]
              },
              { "type": "character", "id": "immune", "name": "Immune", "vitals": { "tracks": { "hp": "50" } }, "combat": { "xp": 5, "actions": [ { "action": "wait" } ] } },
              {
                "type": "combat", "id": "standard", "name": "Standard",
                "initiative": "10", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "track": "hp", "round_seconds": 6, "budget": [ { "id": "act", "per_turn": 1 } ], "defeated": "self.hp <= 0", "dead": "never",
                "actions": [ { "action": "negated_bolt" }, { "action": "wait" } ]
              },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "mage": { "gp": "10" } } }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "neg-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            { "format": 1, "id": "neg-camp", "kind": "campaign", "version": "1.0.0", "title": "Neg Camp", "provenance": "Test fixture", "requires": [ { "id": "neg-rules", "version": ">=1.0.0" }, { "id": "neg-art", "version": ">=1.0.0" } ] }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "area", "id": "arena", "name": "Arena", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              { "type": "encounter", "id": "imm_fight", "name": "Imm Fight", "members": [ { "character": "neg-rules:immune", "count": 1 } ] },
              { "type": "event", "id": "start_imm", "kind": "combat", "encounter": "imm_fight", "combat": "neg-rules:standard" },
              { "type": "character", "id": "hero", "name": "Hero", "race": "neg-rules:human", "vitals": { "tracks": { "hp": { "current": 50, "max": 50 } } }, "stats": { "str": 10 }, "progression": { "creation": "neg-rules:standard", "levels": [ { "class": "neg-rules:mage", "gain": 50 } ], "experience": 0 }, "belongings": { "balances": { "gp": 10 } }, "combat": { "control": "manual" } },
              { "type": "campaign", "id": "main", "name": "Neg Camp", "start": { "area": "arena", "entry": "start" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero"] }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 53));
        runner.Begin(DeterministicRandom.Shared);
        runner.RunEvent(rules.OfType(DefinitionTypes.Event).Single(e => e.QualifiedId == "neg-camp:start_imm"), DeterministicRandom.Shared);

        CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        CombatActionChoice bolt = obs.PendingDecision!.Actions.Single(a => a.Name == "Negated Bolt");
        CampaignCombatCommandResult res = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(obs.ActiveActorId!, bolt.Id, [bolt.Targets.Single().Id], null),
            DeterministicRandom.Shared);
        Assert.True(res.Accepted);
        CombatResistSaveFact saveFact = res.Observation.Facts.OfType<CombatResistSaveFact>().Single();
        Assert.Equal("resist", saveFact.Outcome);
        Assert.Equal(0m, saveFact.Magnitude);
        // Only the 1d100 percentile save was rolled — NO 2d13 damage dice!
        Assert.Single(saveFact.Rolls);
        Assert.Equal(100, saveFact.Rolls[0].Sides);
        Assert.DoesNotContain(res.Observation.Facts.SelectMany(f => f.Rolls), r => r.Sides == 13);
    }

    [Fact]
    public void InterruptedScheduledSlot_ClosesWithoutExtraAction_AndHastenNeverRewindsClock()
    {
        // Covers R12004-13 (explicit scheduled slot closes after 1 action across manual interrupt even with 2 budget)
        // and R12004-14 (hastening a pending slot past currentTick clamps to currentTick without rewinding or replaying combat.tick).
        using TempModules scratch = new();
        scratch.Manifest("sl-art", """
            { "format": 1, "id": "sl-art", "kind": "assets", "version": "1.0.0", "title": "SL Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "sl-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "sl-rules", "kind": "ruleset", "version": "1.0.0", "title": "SL Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "fighter", "name": "Fighter", "reactions": ["manual_guard"], "levels": [ { "xp": 0, "hp": "60" } ] },
              { "type": "action", "id": "wait", "name": "Wait", "cost": { "act": 1 }, "target": "self", "always": [] },
              { "type": "action", "id": "poke", "name": "Poke", "cost": { "act": 1 }, "target": "enemy", "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "5" } ] },
              { "type": "action", "id": "ward_block", "name": "Ward Block", "cost": {}, "target": "self", "always": [ { "op": "reduce_damage", "amount": "1" } ] },
              { "type": "reaction", "id": "manual_guard", "name": "Manual Guard", "trigger": "hit", "cost": { "react": 1 }, "use": { "action": "ward_block" } },
              { "type": "character", "id": "goblin", "name": "Goblin", "vitals": { "tracks": { "hp": "50" } }, "combat": { "xp": 5, "actions": [ { "action": "poke" }, { "action": "wait" } ] } },
              {
                "type": "combat", "id": "timeline", "name": "Timeline",
                "schedule": { "mode": "action_slots", "ticks_per_round": 100, "direction": "descending", "max_slots": 4 },
                "track": "hp", "round_seconds": 6,
                "budget": [ { "id": "act", "per_turn": 2 }, { "id": "react", "per_turn": 1 } ],
                "defeated": "self.hp <= 0",
                "dead": "never",
                "actions": [ { "action": "poke" }, { "action": "wait" } ]
              },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "fighter": { "gp": "10" } } }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "sl-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            { "format": 1, "id": "sl-camp", "kind": "campaign", "version": "1.0.0", "title": "SL Camp", "provenance": "Test fixture", "requires": [ { "id": "sl-rules", "version": ">=1.0.0" }, { "id": "sl-art", "version": ">=1.0.0" } ], "scripts": { "files": ["scripts/sl.ts"], "state": {} } }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "ticks", "value_type": "text", "initial": "\"\"" },
              { "type": "area", "id": "arena", "name": "Arena", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              { "type": "encounter", "id": "gob_fight", "name": "Gob Fight", "members": [ { "character": "sl-rules:goblin", "count": 1 } ] },
              { "type": "event", "id": "start_gob", "kind": "combat", "encounter": "gob_fight", "combat": "sl-rules:timeline" },
              { "type": "character", "id": "hero", "name": "Hero", "race": "sl-rules:human", "vitals": { "tracks": { "hp": { "current": 60, "max": 60 } } }, "stats": { "str": 10 }, "progression": { "creation": "sl-rules:standard", "levels": [ { "class": "sl-rules:fighter", "gain": 60 } ], "experience": 0 }, "belongings": { "balances": { "gp": 10 } }, "combat": { "control": "manual" } },
              { "type": "campaign", "id": "main", "name": "SL Camp", "start": { "area": "arena", "entry": "start" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero"] }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "sl.ts"), """
            command("go", () => {
                op({ op: "run_event", event: "sl-camp:start_gob" });
            });

            hook("combat.schedule", () => {
                const orders = combat_orders();
                const gob = orders.find(o => o.name === "Goblin");
                const hero = orders.find(o => o.name === "Hero");
                if (gob && hero) {
                    // Goblin has 2 act budget, but explicit 1-cost Poke at tick 80 must NOT let it take a 2nd action after Hero's hit reaction!
                    op({ op: "schedule_slot", actor: gob.actor, tick: 80, slot: 0, action: "sl-rules:poke", targets: [hero.actor] });
                    // Non-actor marker at tick 60 hastens Hero's pending slot from 40 to 80 -> must clamp to 60 without rewinding clock to 80!
                    op({ op: "schedule_slot", actor: "", tick: 60, tag: "hasten_hero" });
                    op({ op: "schedule_slot", actor: hero.actor, tick: 40, slot: 0, tag: "hero_turn" });
                }
                return "ok";
            });

            on("combat.tick", (e) => {
                const cur = String(read("vars.ticks"));
                op({ op: "set_variable", variable: "sl-camp:ticks", value: cur.length === 0 ? `r${e.round}:t${e.tick}` : `${cur}|r${e.round}:t${e.tick}` });
                if (e.round === 1 && e.tick === 60) {
                    op({ op: "adjust_slot", tag: "hero_turn", tick: 80 });
                }
            });
            """);

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 59));
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("go", DeterministicRandom.Shared);

        // Goblin's explicit Poke at tick 80 suspends on Hero's Manual Guard!
        CombatObservation obs1 = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Equal(CombatPhase.AwaitingInterrupt, obs1.Phase);
        CampaignCombatCommandResult r1 = runner.Fights.SubmitCombat(
            new CombatCommand.Decide(obs1.PendingDecision!.Id, obs1.PendingDecision.Options!.Single().Id),
            DeterministicRandom.Shared);
        Assert.True(r1.Accepted, r1.Reason ?? "interrupt failed");

        // 1. Goblin MUST NOT have taken a 2nd Poke (Hero took ONLY 5 - 1 = 4 damage -> 56 HP, NOT 51)! (R12004-13)
        Assert.Equal(56m, r1.Observation.Combatants.Single(c => c.Name == "Hero").Tracks["hp"]);
        // 2. Hero's hastened slot (40 -> requested 80) clamped to tick 60 -> clock stayed monotonic r1:t80|r1:t60, NEVER rewound to 80! (R12004-14)
        Assert.Equal(CombatPhase.AwaitingAction, r1.Observation.Phase);
        Assert.Equal(60, r1.Observation.Clock!.Tick);
        Assert.Equal("r1:t80|r1:t60", runner.State.Variables["ticks"].Text);
    }

    [Fact]
    public void LegalActionsHook_DeniesDeviceSpellInManualDecisionAndSubmission()
    {
        // Covers R12004-16: denying a device_spell ID in combat.legal_actions strips the wand from manual PendingDecision and refuses submission.
        using TempModules scratch = new();
        scratch.Manifest("ds-art", """
            { "format": 1, "id": "ds-art", "kind": "assets", "version": "1.0.0", "title": "DS Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "ds-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "ds-rules", "kind": "ruleset", "version": "1.0.0", "title": "DS Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "mage", "name": "Mage", "levels": [ { "xp": 0, "hp": "50" } ] },
              { "type": "action", "id": "wait", "name": "Wait", "cost": { "act": 1 }, "target": "self", "always": [] },
              { "type": "action", "id": "spark_act", "name": "Spark", "cost": { "act": 1 }, "target": "enemy", "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "5" } ] },
              {
                "type": "spell", "id": "spark", "name": "Spark",
                "lists": { "mage": 1 }, "range": "short", "duration": "instant", "area": "1 creature", "casting_time": "1 action", "description": "Zap.",
                "effect": { "action": "spark_act" }
              },
              {
                "type": "item", "id": "spark_wand", "name": "Spark Wand", "kind": "tool", "cost": 20, "currency": "gp", "weight": 1, "charges": 3,
                "device_spell": { "spell": "spark", "ignore_known": true, "ignore_costs": true, "contexts": ["combat"] }
              },
              { "type": "character", "id": "rat", "name": "Rat", "vitals": { "tracks": { "hp": "20" } }, "combat": { "xp": 1, "actions": [ { "action": "wait" } ] } },
              {
                "type": "combat", "id": "standard", "name": "Standard",
                "initiative": "10", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "track": "hp", "round_seconds": 6, "budget": [ { "id": "act", "per_turn": 1 } ], "defeated": "self.hp <= 0", "dead": "never",
                "actions": [ { "action": "wait" } ]
              },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "mage": { "gp": "10" } } }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "ds-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            { "format": 1, "id": "ds-camp", "kind": "campaign", "version": "1.0.0", "title": "DS Camp", "provenance": "Test fixture", "requires": [ { "id": "ds-rules", "version": ">=1.0.0" }, { "id": "ds-art", "version": ">=1.0.0" } ], "scripts": { "files": ["scripts/ds.ts"], "state": {} } }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "area", "id": "arena", "name": "Arena", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              { "type": "encounter", "id": "rat_fight", "name": "Rat Fight", "members": [ { "character": "ds-rules:rat", "count": 1 } ] },
              { "type": "event", "id": "start_rat", "kind": "combat", "encounter": "rat_fight", "combat": "ds-rules:standard" },
              { "type": "character", "id": "hero", "name": "Hero", "race": "ds-rules:human", "vitals": { "tracks": { "hp": { "current": 50, "max": 50 } } }, "stats": { "str": 10 }, "progression": { "creation": "ds-rules:standard", "levels": [ { "class": "ds-rules:mage", "gain": 50 } ], "experience": 0 }, "belongings": { "balances": { "gp": 10 }, "equipment": [ { "item": "ds-rules:spark_wand" } ] }, "combat": { "control": "manual" } },
              { "type": "campaign", "id": "main", "name": "DS Camp", "start": { "area": "arena", "entry": "start" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero"] }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "ds.ts"), """
            command("go", () => {
                op({ op: "run_event", event: "ds-camp:start_rat" });
            });

            hook("combat.legal_actions", () => {
                return JSON.stringify({ deny: ["ds-rules:spark"] });
            });
            """);

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 61));
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("go", DeterministicRandom.Shared);

        CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.DoesNotContain(obs.PendingDecision!.Actions, a => a.ItemId == "ds-rules:spark_wand" || a.SpellId == "ds-rules:spark");
        Assert.Contains(obs.PendingDecision.Actions, a => a.ActionId == "ds-rules:wait");
    }

    [Fact]
    public void RoundStartHazard_ResumesSameRoundSchedule_AndEffectTickPreservesExactOpOrder()
    {
        // Covers R12004-17 (combat.round_start resist_save suspending on manual reaction resumes Round 1 schedule)
        // and R12004-18 (combat.effect_tick running resist_save 10 dmg followed by inline 5 heal yields 45 HP, not 40).
        using TempModules scratch = new();
        scratch.Manifest("ord-art", """
            { "format": 1, "id": "ord-art", "kind": "assets", "version": "1.0.0", "title": "Ord Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "ord-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "ord-rules", "kind": "ruleset", "version": "1.0.0", "title": "Ord Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "fighter", "name": "Fighter", "reactions": ["manual_guard"], "levels": [ { "xp": 0, "hp": "50" } ] },
              { "type": "action", "id": "wait", "name": "Wait", "cost": { "act": 1 }, "target": "self", "always": [] },
              { "type": "action", "id": "ward_block", "name": "Ward Block", "cost": {}, "target": "self", "always": [ { "op": "reduce_damage", "amount": "2" } ] },
              { "type": "reaction", "id": "manual_guard", "name": "Manual Guard", "trigger": "hit", "cost": { "react": 1 }, "use": { "action": "ward_block" } },
              {
                "type": "action", "id": "cast_drain_heal", "name": "Cast Drain Heal", "cost": { "act": 1 }, "target": "enemy",
                "always": [
                  { "op": "apply_combat_effect", "kind": "cloud", "tag": "drain_heal", "name": "Drain Heal", "scope": "actor", "power": "1", "rounds": "2", "tick_at": "50" }
                ]
              },
              { "type": "character", "id": "imp", "name": "Imp", "vitals": { "tracks": { "hp": "50" } }, "combat": { "xp": 5, "actions": [ { "action": "wait" } ] } },
              {
                "type": "combat", "id": "timeline", "name": "Timeline",
                "schedule": { "mode": "action_slots", "ticks_per_round": 100, "direction": "descending", "max_slots": 2 },
                "track": "hp", "round_seconds": 6,
                "budget": [ { "id": "act", "per_turn": 1 }, { "id": "react", "per_turn": 1 } ],
                "defeated": "self.hp <= 0",
                "dead": "never",
                "actions": [ { "action": "cast_drain_heal" }, { "action": "wait" } ]
              },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "fighter": { "gp": "10" } } }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "ord-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            { "format": 1, "id": "ord-camp", "kind": "campaign", "version": "1.0.0", "title": "Ord Camp", "provenance": "Test fixture", "requires": [ { "id": "ord-rules", "version": ">=1.0.0" }, { "id": "ord-art", "version": ">=1.0.0" } ], "scripts": { "files": ["scripts/ord.ts"], "state": {} } }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "area", "id": "arena", "name": "Arena", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              { "type": "encounter", "id": "imp_fight", "name": "Imp Fight", "members": [ { "character": "ord-rules:imp", "count": 1 } ] },
              { "type": "event", "id": "start_imp", "kind": "combat", "encounter": "imp_fight", "combat": "ord-rules:timeline" },
              { "type": "character", "id": "hero", "name": "Hero", "race": "ord-rules:human", "vitals": { "tracks": { "hp": { "current": 50, "max": 50 } } }, "stats": { "str": 10 }, "progression": { "creation": "ord-rules:standard", "levels": [ { "class": "ord-rules:fighter", "gain": 50 } ], "experience": 0 }, "belongings": { "balances": { "gp": 10 } }, "combat": { "control": "manual" } },
              { "type": "campaign", "id": "main", "name": "Ord Camp", "start": { "area": "arena", "entry": "start" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero"] }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "ord.ts"), """
            command("go", () => {
                op({ op: "run_event", event: "ord-camp:start_imp" });
            });

            on("combat.round_start", (e) => {
                if (e.round === 1) {
                    const orders = combat_orders();
                    const imp = orders.find(o => o.name === "Imp");
                    const hero = orders.find(o => o.name === "Hero");
                    if (imp && hero) {
                        // Opening hazard from Imp against manual Hero triggers Manual Guard BEFORE Round 1 schedule! (R12004-17)
                        op({ op: "resist_save", actor: imp.actor, target: hero.actor, effect: "opening_burn", threshold: 10, roll: 90, amount: 6, damage_type: "fire" });
                    }
                }
            });

            hook("combat.schedule", () => {
                const orders = combat_orders();
                const hero = orders.find(o => o.name === "Hero");
                if (hero) {
                    op({ op: "schedule_slot", actor: hero.actor, tick: 80, slot: 0 });
                    op({ op: "schedule_slot", actor: hero.actor, tick: 20, slot: 1 });
                }
                return "ok";
            });

            on("combat.effect_tick", (e) => {
                if (e.tag === "drain_heal") {
                    const tid = e.affected_actors[0];
                    if (tid) {
                        // R12004-18: 10 damage resist_save FOLLOWED BY 5-point heal on a 50/50 HP Imp MUST yield 45 HP (NOT 40)!
                        op({ op: "resist_save", actor: e.owner, target: tid, effect: "drain", threshold: 10, roll: 90, amount: 10, damage_type: "fire" });
                        op({ op: "apply", creature: tid, do: { op: "heal", track: "ord-rules:hp", amount: "5" } });
                    }
                }
            });
            """);

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 63));
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("go", DeterministicRandom.Shared);

        // 1. Round 1 combat.round_start hazard suspended on Hero's Manual Guard BEFORE Round 1's schedule!
        CombatObservation obs1 = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Equal(CombatPhase.AwaitingInterrupt, obs1.Phase);
        Assert.Equal(1, obs1.Round);
        CampaignCombatCommandResult r1 = runner.Fights.SubmitCombat(
            new CombatCommand.Decide(obs1.PendingDecision!.Id, obs1.PendingDecision.Options!.Single().Id),
            DeterministicRandom.Shared);
        Assert.True(r1.Accepted, r1.Reason ?? "r1 failed");

        // R12004-17: Answering the reaction MUST resume Round 1's schedule and reach Hero's first slot at tick 80 in Round 1 (NOT Round 2)!
        Assert.Equal(CombatPhase.AwaitingAction, r1.Observation.Phase);
        Assert.Equal(1, r1.Observation.Round);
        Assert.Equal(80, r1.Observation.Clock!.Tick);
        Assert.Equal(46m, r1.Observation.Combatants.Single(c => c.Name == "Hero").Tracks["hp"]); // 50 - (6 - 2) = 46

        // 2. Hero casts Drain Heal (tick_at=50) on Imp (50/50 HP) -> tick 50 runs resist_save(10 dmg) then heal(5) -> Imp MUST be 45 HP at tick 20! (R12004-18)
        CombatActionChoice cast = r1.Observation.PendingDecision!.Actions.Single(a => a.Name == "Cast Drain Heal");
        string impId = cast.Targets.Single().Id;
        CampaignCombatCommandResult r2 = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(r1.Observation.ActiveActorId!, cast.Id, [impId], null),
            DeterministicRandom.Shared);
        Assert.True(r2.Accepted, r2.Reason ?? "cast failed");
        Assert.Equal(20, r2.Observation.Clock!.Tick);
        Assert.Equal(45m, r2.Observation.Combatants.Single(c => c.Id == impId).Tracks["hp"]);
    }

    [Fact]
    public void TimedEffectCreatedAtOrAfterTick_DefersToNextRoundWithoutRewindingClock()
    {
        // Covers R12004-5: creating tick_at >= currentTick in descending mode defers to round 2; tick 40 still runs in round 1.
        using TempModules scratch = new();
        scratch.Manifest("mono-art", """
            { "format": 1, "id": "mono-art", "kind": "assets", "version": "1.0.0", "title": "Mono Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "mono-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "mono-rules", "kind": "ruleset", "version": "1.0.0", "title": "Mono Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "mage", "name": "Mage", "levels": [ { "xp": 0, "hp": "50" } ] },
              { "type": "action", "id": "wait", "name": "Wait", "cost": { "act": 1 }, "target": "self", "always": [] },
              {
                "type": "action",
                "id": "cast_late_clouds",
                "name": "Cast Late Clouds",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": [
                  { "op": "apply_combat_effect", "kind": "cloud", "tag": "same_tick", "name": "Same Tick", "scope": "actor", "power": "1", "rounds": "2", "tick_at": "50" },
                  { "op": "apply_combat_effect", "kind": "cloud", "tag": "past_tick", "name": "Past Tick", "scope": "actor", "power": "1", "rounds": "2", "tick_at": "60" }
                ]
              },
              {
                "type": "character",
                "id": "slime",
                "name": "Slime",
                "vitals": { "tracks": { "hp": "50" } },
                "combat": { "xp": 5, "actions": [ { "action": "wait" } ] }
              },
              {
                "type": "combat",
                "id": "timeline",
                "name": "Timeline",
                "schedule": { "mode": "action_slots", "ticks_per_round": 100, "direction": "descending", "max_slots": 2 },
                "track": "hp",
                "round_seconds": 6,
                "budget": [ { "id": "act", "per_turn": 1 } ],
                "defeated": "self.hp <= 0",
                "dead": "never",
                "actions": [ { "action": "cast_late_clouds" }, { "action": "wait" } ]
              },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "attributes": ["str"],
                "attribute_roll": "10",
                "starting": { "mage": { "gp": "10" } }
              }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "mono-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "mono-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Mono Camp",
              "provenance": "Test fixture",
              "requires": [
                { "id": "mono-rules", "version": ">=1.0.0" },
                { "id": "mono-art", "version": ">=1.0.0" }
              ],
              "scripts": { "files": ["scripts/mono.ts"], "state": {} }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "log", "value_type": "text", "initial": "\"\"" },
              {
                "type": "area",
                "id": "arena",
                "name": "Arena",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "encounter",
                "id": "slime_fight",
                "name": "Slime Fight",
                "members": [ { "character": "mono-rules:slime", "count": 1 } ]
              },
              {
                "type": "event",
                "id": "start_slime",
                "kind": "combat",
                "encounter": "slime_fight",
                "combat": "mono-rules:timeline"
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Hero",
                "race": "mono-rules:human",
                "vitals": { "tracks": { "hp": { "current": 50, "max": 50 } } },
                "stats": { "str": 10 },
                "progression": {
                  "creation": "mono-rules:standard",
                  "levels": [ { "class": "mono-rules:mage", "gain": 50 } ],
                  "experience": 0
                },
                "belongings": { "balances": { "gp": 10 } },
                "combat": { "control": "manual" }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Mono Camp",
                "start": { "area": "arena", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "mono.ts"), """
            function push(s: string): void {
                const cur = String(read("vars.log"));
                op({ op: "set_variable", variable: "mono-camp:log", value: cur.length === 0 ? s : `${cur}|${s}` });
            }

            command("go", () => {
                op({ op: "run_event", event: "mono-camp:start_slime" });
            });

            hook("combat.schedule", () => {
                const orders = combat_orders();
                const hero = orders.find(o => o.name === "Hero");
                const slime = orders.find(o => o.name === "Slime");
                if (hero) {
                    op({ op: "schedule_slot", actor: hero.actor, tick: 50, slot: 0 });
                }
                if (slime) {
                    op({ op: "schedule_slot", actor: slime.actor, tick: 40, slot: 0 });
                }
                return "ok";
            });

            on("combat.tick", (e) => {
                push(`r${e.round}:t${e.tick}`);
            });

            on("combat.effect_tick", (e) => {
                push(`eff:${e.tag}:r${e.round}:t${e.tick}`);
            });
            """);

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 23);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("go", DeterministicRandom.Shared);

        CombatObservation obs1 = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Equal(1, obs1.Round);
        Assert.Equal(50, obs1.Clock!.Tick);
        CombatActionChoice cast = obs1.PendingDecision!.Actions.Single(a => a.Name == "Cast Late Clouds");
        string slimeId = cast.Targets.Single().Id;

        // Cast both tick_at=50 and tick_at=60 clouds at tick 50.
        // Round 1 MUST continue monotonically to tick 40 (Slime), then Round 2 ticks past_tick@60 and same_tick@50!
        CampaignCombatCommandResult r1 = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(obs1.ActiveActorId!, cast.Id, [slimeId], null),
            DeterministicRandom.Shared);
        Assert.True(r1.Accepted, r1.Reason ?? "cast failed");
        Assert.Equal(2, r1.Observation.Round);
        Assert.Equal(50, r1.Observation.Clock!.Tick);

        string log = runner.State.Variables["log"].Text;
        Assert.Equal("r1:t50|r1:t40|eff:past_tick:r2:t60|r2:t60|eff:same_tick:r2:t50|r2:t50", log);
    }

    [Fact]
    public void UnscoredAutoActor_DoesNotRollPreferDiceForLaterActions()
    {
        // Covers R12004-7: without combat.legal_actions hook, Options() stays lazy so unscored auto actors don't roll prefer on later actions.
        using TempModules scratch = new();
        scratch.Manifest("lazy-art", """
            { "format": 1, "id": "lazy-art", "kind": "assets", "version": "1.0.0", "title": "Lazy Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "lazy-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "lazy-rules", "kind": "ruleset", "version": "1.0.0", "title": "Lazy Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [ { "xp": 0, "hp": "50" } ] },
              {
                "type": "action",
                "id": "jab",
                "name": "Jab",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "2" } ]
              },
              {
                "type": "action",
                "id": "heavy_swing",
                "name": "Heavy Swing",
                "cost": { "act": 1 },
                "target": "enemy",
                "prefer": "1d17",
                "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "5" } ]
              },
              {
                "type": "action",
                "id": "wait",
                "name": "Wait",
                "cost": { "act": 1 },
                "target": "self",
                "always": []
              },
              {
                "type": "character",
                "id": "orc",
                "name": "Orc",
                "vitals": { "tracks": { "hp": "50" } },
                "combat": {
                  "xp": 5,
                  "actions": [
                    { "action": "jab" },
                    { "action": "heavy_swing" }
                  ]
                }
              },
              {
                "type": "combat",
                "id": "standard",
                "name": "Standard",
                "initiative": "10",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "track": "hp",
                "round_seconds": 6,
                "budget": [ { "id": "act", "per_turn": 1 } ],
                "defeated": "self.hp <= 0",
                "dead": "never",
                "actions": [ { "action": "wait" } ]
              },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "attributes": ["str"],
                "attribute_roll": "10",
                "starting": { "fighter": { "gp": "10" } }
              }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "lazy-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "lazy-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Lazy Camp",
              "provenance": "Test fixture",
              "requires": [
                { "id": "lazy-rules", "version": ">=1.0.0" },
                { "id": "lazy-art", "version": ">=1.0.0" }
              ]
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              {
                "type": "area",
                "id": "arena",
                "name": "Arena",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "encounter",
                "id": "orc_fight",
                "name": "Orc Fight",
                "members": [ { "character": "lazy-rules:orc", "count": 1 } ]
              },
              {
                "type": "event",
                "id": "start_orc",
                "kind": "combat",
                "encounter": "orc_fight",
                "combat": "lazy-rules:standard"
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Hero",
                "race": "lazy-rules:human",
                "vitals": { "tracks": { "hp": { "current": 50, "max": 50 } } },
                "stats": { "str": 10 },
                "progression": {
                  "creation": "lazy-rules:standard",
                  "levels": [ { "class": "lazy-rules:fighter", "gain": 50 } ],
                  "experience": 0
                },
                "belongings": { "balances": { "gp": 10 } },
                "combat": { "control": "manual" }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Lazy Camp",
                "start": { "area": "arena", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 29);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        runner.RunEvent(rules.OfType(DefinitionTypes.Event).Single(e => e.QualifiedId == "lazy-camp:start_orc"), DeterministicRandom.Shared);

        CombatObservation obs1 = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        CombatActionChoice wait = obs1.PendingDecision!.Actions.Single(a => a.Name == "Wait");
        CampaignCombatCommandResult r1 = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(obs1.ActiveActorId!, wait.Id, [obs1.ActiveActorId!], null),
            DeterministicRandom.Shared);
        Assert.True(r1.Accepted);
        // Orc used Jab (first action); Heavy Swing's 1d17 prefer MUST NOT have been rolled!
        Assert.DoesNotContain(r1.Observation.Facts.SelectMany(f => f.Rolls), roll => roll.Sides == 17);
        Assert.Equal(48m, r1.Observation.Combatants.Single(c => c.Name == "Hero").Tracks["hp"]);
    }

    [Fact]
    public void ScheduledAction_ExpandsEnemyGroup_SkipsStaleTarget_AndPaysBeforeMaxTargets()
    {
        // Covers R12004-8 (enemy_group expansion + explicit stale-target skip) and R12010-11 (Spend + PayUse before max_targets while item.use still controls charge).
        using TempModules scratch = new();
        scratch.Manifest("sa-art", """
            { "format": 1, "id": "sa-art", "kind": "assets", "version": "1.0.0", "title": "SA Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "sa-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "sa-rules", "kind": "ruleset", "version": "1.0.0", "title": "SA Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "track", "id": "mana", "name": "Mana", "min": 0, "max": "10", "start": "2" },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "mage", "name": "Mage", "levels": [ { "xp": 0, "hp": "50" } ] },
              { "type": "action", "id": "wait", "name": "Wait", "cost": { "act": 1 }, "target": "self", "always": [] },
              {
                "type": "action",
                "id": "group_wave",
                "name": "Group Wave",
                "cost": { "act": 1 },
                "target": "enemy_group",
                "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "5" } ]
              },
              {
                "type": "action",
                "id": "mana_bolt_act",
                "name": "Mana Bolt",
                "cost": { "act": 1 },
                "target": "all_enemies",
                "max_targets": "self.mana",
                "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "7" } ]
              },
              {
                "type": "spell",
                "id": "mana_bolt",
                "name": "Mana Bolt",
                "lists": { "mage": 1 },
                "range": "medium",
                "duration": "instant",
                "area": "enemies",
                "casting_time": "1 action",
                "description": "Bolts capped by remaining mana.",
                "cost": { "mana": "1" },
                "effect": { "action": "mana_bolt_act" }
              },
              {
                "type": "item",
                "id": "bolt_wand",
                "name": "Bolt Wand",
                "kind": "tool",
                "cost": 50,
                "currency": "gp",
                "weight": 1,
                "charges": 3,
                "device_spell": { "spell": "mana_bolt", "ignore_known": true, "ignore_costs": false, "contexts": ["combat"] }
              },
              {
                "type": "item",
                "id": "kept_wand",
                "name": "Kept Wand",
                "kind": "tool",
                "cost": 50,
                "currency": "gp",
                "weight": 1,
                "charges": 3,
                "device_spell": { "spell": "mana_bolt", "ignore_known": true, "ignore_costs": false, "contexts": ["combat"] }
              },
              {
                "type": "character",
                "id": "imp",
                "name": "Imp",
                "vitals": { "tracks": { "hp": "40" } },
                "combat": { "xp": 5, "actions": [ { "action": "wait" } ] }
              },
              {
                "type": "combat",
                "id": "timeline",
                "name": "Timeline",
                "board_width": 2,
                "schedule": { "mode": "action_slots", "ticks_per_round": 100, "direction": "descending", "max_slots": 5 },
                "track": "hp",
                "round_seconds": 6,
                "budget": [ { "id": "act", "per_turn": 5 } ],
                "defeated": "self.hp <= 0",
                "dead": "never",
                "actions": [
                  { "action": "group_wave" },
                  { "action": "wait" }
                ]
              },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "attributes": ["str"],
                "attribute_roll": "10",
                "starting": { "mage": { "gp": "10" } }
              }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "sa-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "sa-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "SA Camp",
              "provenance": "Test fixture",
              "requires": [
                { "id": "sa-rules", "version": ">=1.0.0" },
                { "id": "sa-art", "version": ">=1.0.0" }
              ],
              "scripts": { "files": ["scripts/sa.ts"], "state": {} }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "kept_seen_charges", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "live_charges", "value_type": "text", "initial": "\"\"" },
              {
                "type": "area",
                "id": "arena",
                "name": "Arena",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "encounter",
                "id": "two_imps",
                "name": "Two Imps",
                "members": [ { "character": "sa-rules:imp", "count": 2 } ]
              },
              {
                "type": "event",
                "id": "start_imps",
                "kind": "combat",
                "encounter": "two_imps",
                "combat": "sa-rules:timeline"
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Hero",
                "race": "sa-rules:human",
                "vitals": { "tracks": { "hp": { "current": 50, "max": 50 }, "mana": { "current": 3, "max": 10 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "sa-rules:standard", "levels": [ { "class": "sa-rules:mage", "gain": 50 } ], "experience": 0 },
                "belongings": {
                  "balances": { "gp": 10 },
                  "equipment": [ { "item": "sa-rules:bolt_wand" }, { "item": "sa-rules:kept_wand" } ]
                },
                "combat": { "control": "manual" }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "SA Camp",
                "start": { "area": "arena", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "sa.ts"), """
            command("go", () => {
                op({ op: "run_event", event: "sa-camp:start_imps" });
            });

            hook("item.use", {
                when: (q) => q.item === "sa-rules:kept_wand",
                run: (q) => {
                    op({ op: "set_variable", variable: "sa-camp:kept_seen_charges", value: q.charges });
                    return true as const;
                },
            });

            on("combat.tick", (e) => {
                if (e.tick === 20) {
                    const hero = combat_orders().find(o => o.side === 0);
                    if (hero) {
                        const kept = hero.item_charges["sa-rules:kept_wand"] ?? -1;
                        const bolt = hero.item_charges["sa-rules:bolt_wand"] ?? -1;
                        op({ op: "set_variable", variable: "sa-camp:live_charges", value: `kept=${kept};bolt=${bolt}` });
                    }
                }
            });

            hook("combat.schedule", (q) => {
                if (q.round > 1) {
                    const hero = combat_orders().find(o => o.side === 0);
                    if (hero) {
                        op({ op: "schedule_slot", actor: hero.actor, tick: 90, slot: 0 });
                    }
                    return "ok";
                }
                const orders = combat_orders();
                const hero = orders.find(o => o.side === 0);
                const imps = orders.filter(o => o.side === 1);
                if (hero && imps.length === 2) {
                    // Slot 0 @ tick 90: enemy_group action with 1 target -> must expand to BOTH imps!
                    op({ op: "schedule_slot", actor: hero.actor, tick: 90, slot: 0, action: "sa-rules:group_wave", targets: [imps[0]!.actor] });
                    // Slot 1 @ tick 70: stale target ID -> must skip with TurnSkippedFact instead of retargeting!
                    op({ op: "schedule_slot", actor: hero.actor, tick: 70, slot: 1, action: "sa-rules:group_wave", targets: ["stale-ghost-id"] });
                    // Slot 2 @ tick 50: kept_wand intercepted by item.use -> pays 1 mana (3->2) before max_targets, item.use sees full 3 charges and returns true so charge stays 3!
                    op({ op: "schedule_slot", actor: hero.actor, tick: 50, slot: 2, action: "sa-rules:kept_wand", targets: [imps[0]!.actor, imps[1]!.actor] });
                    // Slot 3 @ tick 40: bolt_wand NOT intercepted -> pays 1 mana (2->1) BEFORE max_targets=self.mana, so cap=1 (hits ONLY imp 0 for 7, imp 1 untouched) and spends 1 charge (3->2)!
                    op({ op: "schedule_slot", actor: hero.actor, tick: 40, slot: 3, action: "sa-rules:bolt_wand", targets: [imps[0]!.actor, imps[1]!.actor] });
                    // Slot 4 @ tick 20: manual pause so we can inspect Round 1 results!
                    op({ op: "schedule_slot", actor: hero.actor, tick: 20, slot: 4 });
                }
                return "ok";
            });
            """);

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 31);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("go", DeterministicRandom.Shared);

        CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Equal(20, obs.Clock!.Tick);

        // Both imps took 5 from group_wave (40->35), stale slot skipped explicitly, and mana_bolt paid 1 mana (2->1) BEFORE max_targets so only imp 0 took 7 (35->28)!
        List<CombatantObservation> imps = obs.Combatants.Where(c => c.Side == 1).ToList();
        Assert.Equal(2, imps.Count);
        Assert.Equal(28m, imps[0].Tracks["hp"]);
        Assert.Equal(35m, imps[1].Tracks["hp"]);
        Assert.Contains(obs.Facts, f => f is TurnSkippedFact t && t.Reason.Contains("stale-ghost-id", StringComparison.Ordinal));
        // Mana went 3 -> 2 (kept_wand) -> 1 (bolt_wand); item.use saw full 3 charges on kept_wand and preserved them (3), while bolt_wand spent 1 (3 -> 2)!
        Assert.Equal(1m, obs.Combatants.Single(c => c.Side == 0).Tracks["mana"]);
        Assert.Equal(3m, runner.State.Variables["kept_seen_charges"].Number);
        Assert.Equal("kept=3;bolt=2", runner.State.Variables["live_charges"].Text);
    }

    [Fact]
    public void ActionSlots_RejectsPartialRolledInitiative_AndFallsBackWithoutInitiative()
    {
        // Covers R12004-9: partial rolled-initiative config fails validation; complete omission falls back cleanly when combat.schedule returns null.
        using TempModules scratch = new();
        scratch.Manifest("init-art", """
            { "format": 1, "id": "init-art", "kind": "assets", "version": "1.0.0", "title": "Init Art", "requires": [], "provenance": "Test fixture" }
            """);

        string badRulesDir = Path.Combine(scratch.Root, "bad-init-rules");
        Directory.CreateDirectory(badRulesDir);
        File.WriteAllText(Path.Combine(badRulesDir, "module.json"), """
            { "format": 1, "id": "bad-init-rules", "kind": "ruleset", "version": "1.0.0", "title": "Bad Init Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(badRulesDir, "core.json"), """
            [
              { "type": "track", "id": "hp", "name": "HP", "min": 0, "max": "50" },
              { "type": "action", "id": "wait", "name": "Wait", "cost": { "act": 1 }, "target": "self", "always": [] },
              {
                "type": "combat",
                "id": "partial_init",
                "name": "Partial Init",
                "schedule": { "mode": "action_slots", "ticks_per_round": 100 },
                "initiative": "1d10",
                "track": "hp",
                "round_seconds": 6,
                "budget": [ { "id": "act", "per_turn": 1 } ],
                "defeated": "self.hp <= 0",
                "dead": "never",
                "actions": [ { "action": "wait" } ]
              }
            ]
            """);

        ModuleSet badSet = ModuleLoader.Load(badRulesDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Message.Contains("initiative_by", StringComparison.OrdinalIgnoreCase));

        // Now verify clean fallback when NO rolled-initiative fields AND NO combat.schedule hook are provided:
        string okRulesDir = Path.Combine(scratch.Root, "ok-init-rules");
        Directory.CreateDirectory(okRulesDir);
        File.WriteAllText(Path.Combine(okRulesDir, "module.json"), """
            { "format": 1, "id": "ok-init-rules", "kind": "ruleset", "version": "1.0.0", "title": "OK Init Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(okRulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [ { "xp": 0, "hp": "50" } ] },
              { "type": "action", "id": "wait", "name": "Wait", "cost": { "act": 1 }, "target": "self", "always": [] },
              { "type": "character", "id": "rat", "name": "Rat", "vitals": { "tracks": { "hp": "10" } }, "combat": { "xp": 1, "actions": [ { "action": "wait" } ] } },
              {
                "type": "combat",
                "id": "no_init",
                "name": "No Init",
                "schedule": { "mode": "action_slots", "ticks_per_round": 100 },
                "track": "hp",
                "round_seconds": 6,
                "budget": [ { "id": "act", "per_turn": 1 } ],
                "defeated": "self.hp <= 0",
                "dead": "never",
                "actions": [ { "action": "wait" } ]
              },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "attributes": ["str"],
                "attribute_roll": "10",
                "starting": { "fighter": { "gp": "10" } }
              }
            ]
            """);

        string okCampDir = Path.Combine(scratch.Root, "ok-init-camp");
        Directory.CreateDirectory(okCampDir);
        File.WriteAllText(Path.Combine(okCampDir, "module.json"), """
            {
              "format": 1,
              "id": "ok-init-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "OK Init Camp",
              "provenance": "Test fixture",
              "requires": [
                { "id": "ok-init-rules", "version": ">=1.0.0" },
                { "id": "init-art", "version": ">=1.0.0" }
              ]
            }
            """);
        File.WriteAllText(Path.Combine(okCampDir, "campaign.json"), """
            [
              { "type": "area", "id": "arena", "name": "Arena", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              { "type": "encounter", "id": "rat_fight", "name": "Rat Fight", "members": [ { "character": "ok-init-rules:rat", "count": 1 } ] },
              { "type": "event", "id": "start_rat", "kind": "combat", "encounter": "rat_fight", "combat": "ok-init-rules:no_init" },
              {
                "type": "character",
                "id": "hero",
                "name": "Hero",
                "race": "ok-init-rules:human",
                "vitals": { "tracks": { "hp": { "current": 50, "max": 50 } } },
                "stats": { "str": 10 },
                "progression": {
                  "creation": "ok-init-rules:standard",
                  "levels": [ { "class": "ok-init-rules:fighter", "gain": 50 } ],
                  "experience": 0
                },
                "belongings": { "balances": { "gp": 10 } },
                "combat": { "control": "manual" }
              },
              { "type": "campaign", "id": "main", "name": "OK Init Camp", "start": { "area": "arena", "entry": "start" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero"] }
            ]
            """);

        ModuleSet okSet = ModuleLoader.Load(okCampDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(okSet.IsValid, string.Join(Environment.NewLine, okSet.Diagnostics));
        RuleSet rules = okSet.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 37);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        runner.RunEvent(rules.OfType(DefinitionTypes.Event).Single(e => e.QualifiedId == "ok-init-camp:start_rat"), DeterministicRandom.Shared);

        CombatObservation? obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared);
        Assert.NotNull(obs);
        Assert.Equal(CombatPhase.AwaitingAction, obs!.Phase);
        Assert.Equal("action_slots", obs.Clock!.ScheduleMode);
        Assert.Equal(2, obs.ScheduledSlots.Count);
    }

    private static string RepoRoot
    {
        get
        {
            DirectoryInfo? dir = new(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AGENTS.md")))
            {
                dir = dir.Parent;
            }

            return dir?.FullName ?? Directory.GetCurrentDirectory();
        }
    }

    private static void WriteCombatScheduleFixture(TempModules scratch)
    {
        scratch.Manifest("sched-art", """
            { "format": 1, "id": "sched-art", "kind": "assets", "version": "1.0.0", "title": "Sched Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "sched-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "sched-rules", "kind": "ruleset", "version": "1.0.0", "title": "Sched Rules", "requires": [], "provenance": "Test fixture" }
            """);

        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "attribute", "id": "resist", "name": "Resist", "min": 0, "max": 100, "default": 25 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 20 },
              {
                "type": "class",
                "id": "soldier",
                "name": "Soldier",
                "levels": [ { "xp": 0, "hp": "60" } ]
              },
              {
                "type": "action",
                "id": "wait",
                "name": "Wait",
                "cost": { "act": 1 },
                "target": "self",
                "always": []
              },
              {
                "type": "action",
                "id": "melee_strike",
                "name": "Melee Strike",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "5" } ]
              },
              {
                "type": "action",
                "id": "parry_stance",
                "name": "Parry Stance",
                "cost": { "act": 1 },
                "target": "self",
                "always": []
              },
              {
                "type": "action",
                "id": "cast_cloud",
                "name": "Cast Poison Cloud",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": [
                  {
                    "op": "apply_combat_effect",
                    "kind": "cloud",
                    "tag": "poison_cloud",
                    "name": "Poison Cloud",
                    "scope": "group",
                    "power": "3",
                    "rounds": "2",
                    "tick_at": "50",
                    "decay": "1",
                    "on_tick": [
                      {
                        "op": "resist_save",
                        "effect": "poison",
                        "threshold": "target.resist",
                        "roll": "80",
                        "dice_count": "1",
                        "dice_sides": "4",
                        "damage_type": "poison"
                      }
                    ]
                  }
                ]
              },
              {
                "type": "character",
                "id": "goblin",
                "name": "Goblin",
                "vitals": { "tracks": { "hp": "100" } },
                "stats": { "resist": 20 },
                "combat": { "xp": 10, "actions": [ { "action": "wait" } ] }
              },
              {
                "type": "combat",
                "id": "timeline",
                "name": "Timeline Combat",
                "board_width": 1,
                "schedule": {
                  "mode": "action_slots",
                  "ticks_per_round": 100,
                  "direction": "descending",
                  "max_slots": 4
                },
                "track": "hp",
                "round_seconds": 6,
                "budget": [ { "id": "act", "per_turn": 1 } ],
                "defeated": "self.hp <= 0",
                "dead": "never",
                "actions": [
                  { "action": "melee_strike" },
                  { "action": "parry_stance" },
                  { "action": "cast_cloud" },
                  { "action": "wait" }
                ]
              },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "attributes": ["str", "resist"],
                "attribute_roll": "10",
                "starting": { "soldier": { "gp": "50" } }
              }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "sched-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "sched-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Sched Campaign",
              "provenance": "Test fixture",
              "requires": [
                { "id": "sched-rules", "version": ">=1.0.0" },
                { "id": "sched-art", "version": ">=1.0.0" }
              ],
              "scripts": {
                "files": ["scripts/combat.ts"],
                "state": {}
              }
            }
            """);

        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "timeline_log", "value_type": "text", "initial": "\"\"" },
              {
                "type": "area",
                "id": "arena",
                "name": "Arena",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "encounter",
                "id": "skirmish",
                "name": "Skirmish",
                "members": [ { "character": "sched-rules:goblin", "count": 1 } ]
              },
              {
                "type": "event",
                "id": "start_skirmish",
                "kind": "combat",
                "encounter": "skirmish",
                "combat": "sched-rules:timeline"
              },
              {
                "type": "character",
                "id": "vanguard",
                "name": "Vanguard",
                "race": "sched-rules:human",
                "vitals": { "tracks": { "hp": { "current": 60, "max": 60 } } },
                "stats": { "str": 14, "resist": 30 },
                "progression": {
                  "creation": "sched-rules:standard",
                  "levels": [ { "class": "sched-rules:soldier", "gain": 60 } ],
                  "experience": 0
                },
                "belongings": { "balances": { "gp": 50 } },
                "combat": { "control": "manual" }
              },
              {
                "type": "character",
                "id": "archer",
                "name": "Archer",
                "race": "sched-rules:human",
                "vitals": { "tracks": { "hp": { "current": 60, "max": 60 } } },
                "stats": { "str": 10, "resist": 30 },
                "progression": {
                  "creation": "sched-rules:standard",
                  "levels": [ { "class": "sched-rules:soldier", "gain": 60 } ],
                  "experience": 0
                },
                "belongings": { "balances": { "gp": 50 } },
                "combat": { "control": "manual" }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Sched Campaign",
                "start": { "area": "arena", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["vanguard", "archer"]
              }
            ]
            """);

        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "combat.ts"), """
            function appendLog(entry: string): void {
                const cur = String(read("vars.timeline_log"));
                op({ op: "set_variable", variable: "sched-camp:timeline_log", value: cur.length === 0 ? entry : `${cur}|${entry}` });
            }

            command("start-fight", () => {
                op({ op: "run_event", event: "sched-camp:start_skirmish" });
            });

            on("combat.round_start", (e) => {
                const orders = combat_orders();
                for (const o of orders) {
                    if (o.stance === "parrying" && e.round > 1) {
                        op({ op: "set_combat_order", actor: o.actor, clear: true });
                    }
                }
            });

            hook("combat.schedule", (q) => {
                const orders = combat_orders();
                const vanguard = orders.find(o => o.name === "Vanguard");
                const archer = orders.find(o => o.name === "Archer");
                const goblin = orders.find(o => o.name === "Goblin");
                if (vanguard) {
                    op({ op: "schedule_slot", actor: vanguard.actor, tick: 90, slot: 0, order: "fight" });
                    op({ op: "schedule_slot", actor: vanguard.actor, tick: 40, slot: 1, order: "fight" });
                }
                if (archer) {
                    op({ op: "schedule_slot", actor: archer.actor, tick: 70, slot: 0, order: "spell" });
                }
                if (goblin) {
                    op({ op: "schedule_slot", actor: goblin.actor, tick: 60, slot: 0, order: "fight" });
                }
                op({ op: "schedule_slot", actor: "", tick: 55, tag: "blink_pulse" });
                return "scheduled";
            });

            on("combat.tick", (e) => {
                const tagSuffix = e.tags.length > 0 ? `:${e.tags.join(",")}` : "";
                appendLog(`r${e.round}:t${e.tick}${tagSuffix}`);
            });

            on("combat.effect_tick", (e) => {
                appendLog(`eff:${e.tag}:r${e.round}:t${e.tick}`);
            });

            hook("combat.legal_actions", (q) => {
                if (q.row > 1) {
                    return JSON.stringify({ deny: ["sched-rules:melee_strike"] });
                }
                return null;
            });

            hook("combat.order", {
                when: (q) =>
                    (q.phase === "commit" && q.action_id === "sched-rules:parry_stance")
                    || (q.phase === "execute" && q.tag === "parry_counter"),
                run: (q) => {
                    if (q.phase === "commit" && q.action_id === "sched-rules:parry_stance") {
                        op({ op: "set_combat_order", actor: q.actor_id, order: "parry", stance: "parrying" });
                        op({ op: "schedule_slot", actor: q.actor_id, tick: 30, slot: 2, order: "counter", tag: "parry_counter", priority: 5 });
                        return true as const;
                    }
                    appendLog(`counter:t${q.tick}`);
                    const goblin = combat_orders().find(o => o.side === 1 && !o.defeated);
                    if (goblin) {
                        op({ op: "apply", creature: goblin.actor, do: { op: "damage", track: "sched-rules:hp", amount: "4" } });
                    }
                    return true as const;
                },
            });
            """);
    }

    private static void WriteResistSaveFixture(TempModules scratch)
    {
        scratch.Manifest("res-art", """
            { "format": 1, "id": "res-art", "kind": "assets", "version": "1.0.0", "title": "Res Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "res-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "res-rules", "kind": "ruleset", "version": "1.0.0", "title": "Res Rules", "requires": [], "provenance": "Test fixture" }
            """);

        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "attribute", "id": "resist", "name": "Resist", "min": 0, "max": 100, "default": 20 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 20 },
              {
                "type": "class",
                "id": "mage",
                "name": "Mage",
                "levels": [ { "xp": 0, "hp": "50" } ]
              },
              {
                "type": "action",
                "id": "wait",
                "name": "Wait",
                "cost": { "act": 1 },
                "target": "self",
                "always": []
              },
              {
                "type": "action",
                "id": "fire_blast",
                "name": "Fire Blast",
                "cost": { "act": 1 },
                "target": "all_enemies",
                "always": [
                  {
                    "op": "resist_save",
                    "effect": "fire",
                    "threshold": "target.resist + target.combat_effect.fire_ward * 20",
                    "full_threshold": "(target.resist + target.combat_effect.fire_ward * 20) / 2",
                    "roll": "50",
                    "dice_count": "4",
                    "dice_sides": "6",
                    "partial_scale": "0.5",
                    "damage_type": "fire"
                  }
                ]
              },
              {
                "type": "action",
                "id": "grant_fire_ward",
                "name": "Grant Fire Ward",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": [
                  {
                    "op": "apply_combat_effect",
                    "kind": "ward",
                    "tag": "fire_ward",
                    "name": "Fire Ward",
                    "scope": "actor",
                    "power": "3",
                    "rounds": "3"
                  }
                ]
              },
              {
                "type": "action",
                "id": "dispel_wards",
                "name": "Dispel Wards",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": [
                  {
                    "op": "remove_combat_effect",
                    "kind": "ward",
                    "scope": "actor"
                  }
                ]
              },
              {
                "type": "character",
                "id": "low_res",
                "name": "Low Resist",
                "vitals": { "tracks": { "hp": "100" } },
                "stats": { "resist": 20 },
                "combat": { "xp": 10, "actions": [ { "action": "wait" } ] }
              },
              {
                "type": "character",
                "id": "mid_res",
                "name": "Mid Resist",
                "vitals": { "tracks": { "hp": "100" } },
                "stats": { "resist": 60 },
                "combat": { "xp": 10, "actions": [ { "action": "wait" } ] }
              },
              {
                "type": "character",
                "id": "high_res",
                "name": "High Resist",
                "vitals": { "tracks": { "hp": "100" } },
                "stats": { "resist": 120 },
                "combat": { "xp": 10, "actions": [ { "action": "wait" } ] }
              },
              {
                "type": "combat",
                "id": "standard",
                "name": "Standard",
                "initiative": "10",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "track": "hp",
                "round_seconds": 6,
                "budget": [ { "id": "act", "per_turn": 1 } ],
                "defeated": "self.hp <= 0",
                "dead": "never",
                "actions": [
                  { "action": "fire_blast" },
                  { "action": "grant_fire_ward" },
                  { "action": "dispel_wards" },
                  { "action": "wait" }
                ]
              },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "attributes": ["str", "resist"],
                "attribute_roll": "10",
                "starting": { "mage": { "gp": "50" } }
              }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "res-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "res-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Res Campaign",
              "provenance": "Test fixture",
              "requires": [
                { "id": "res-rules", "version": ">=1.0.0" },
                { "id": "res-art", "version": ">=1.0.0" }
              ],
              "scripts": {
                "files": ["scripts/start.ts"],
                "state": {}
              }
            }
            """);

        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "encounter",
                "id": "trio",
                "name": "Trio",
                "members": [
                  { "character": "res-rules:low_res", "count": 1 },
                  { "character": "res-rules:mid_res", "count": 1 },
                  { "character": "res-rules:high_res", "count": 1 }
                ]
              },
              {
                "type": "event",
                "id": "resist_fight",
                "kind": "combat",
                "encounter": "trio",
                "combat": "res-rules:standard"
              },
              {
                "type": "character",
                "id": "caster",
                "name": "Caster",
                "race": "res-rules:human",
                "vitals": { "tracks": { "hp": { "current": 50, "max": 50 } } },
                "stats": { "str": 10, "resist": 20 },
                "progression": {
                  "creation": "res-rules:standard",
                  "levels": [ { "class": "res-rules:mage", "gain": 50 } ],
                  "experience": 0
                },
                "belongings": { "balances": { "gp": 50 } },
                "combat": { "control": "manual" }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Res Campaign",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["caster"]
              }
            ]
            """);

        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "start.ts"), """
            command("start-resist-fight", () => {
                op({ op: "run_event", event: "res-camp:resist_fight" });
            });
            """);
    }

    [Fact]
    public void DefensiveReactionOrderHook_LethalScriptDrain_AndRefusedDeferredCastSpell_PreserveOrderAndContinue()
    {
        // Covers R12004-19 (auto + manual hit reaction with passing combat.order keeps outer heal behind in-progress resist_save -> 47 HP, not 42),
        // R12004-20 (lethal resist_save killing blow still runs remaining committed ops: caster heal + quest variable),
        // and R12004-21 (refused deferred cast_spell from combat.tick emits refusal fact and continues to next op without rolling back the combat step).
        using TempModules scratch = new();
        scratch.Manifest("r19-art", """
            { "format": 1, "id": "r19-art", "kind": "assets", "version": "1.0.0", "title": "R19 Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "r19-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "r19-rules", "kind": "ruleset", "version": "1.0.0", "title": "R19 Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "track", "id": "mp", "name": "MP", "min": 0, "max": "10", "start": "0" },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "action", "id": "wait", "name": "Wait", "cost": { "act": 1 }, "target": "self", "always": [] },
              { "type": "action", "id": "guard_act", "name": "Guard", "cost": {}, "target": "self", "always": [ { "op": "reduce_damage", "amount": "2" } ] },
              {
                "type": "action", "id": "spark_act", "name": "Spark", "cost": { "act": 1 }, "target": "enemy",
                "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "1" } ]
              },
              {
                "type": "spell", "id": "spark", "name": "Spark",
                "lists": { "mage": 1 }, "range": "medium", "duration": "instant", "area": "one", "casting_time": "1 action", "description": "Costs 5 MP.",
                "cost": { "mp": "5" },
                "effect": { "action": "spark_act" }
              },
              {
                "type": "action", "id": "cast_pulse", "name": "Cast Pulse", "cost": { "act": 1 }, "target": "enemy",
                "always": [ { "op": "apply_combat_effect", "kind": "hazard", "tag": "pulse", "name": "Pulse", "scope": "actor", "power": "1", "rounds": "2", "tick_at": "50" } ]
              },
              {
                "type": "action", "id": "cast_finisher", "name": "Cast Finisher", "cost": { "act": 1 }, "target": "enemy",
                "always": [ { "op": "apply_combat_effect", "kind": "hazard", "tag": "finisher", "name": "Finisher", "scope": "actor", "power": "1", "rounds": "2", "tick_at": "40" } ]
              },
              {
                "type": "reaction", "id": "hit_guard", "name": "Hit Guard",
                "trigger": "hit", "use": { "action": "guard_act" }, "cost": { "react": 1 }
              },
              {
                "type": "class", "id": "mage", "name": "Mage",
                "actions": [ { "action": "cast_pulse" }, { "action": "cast_finisher" } ],
                "reactions": [ "hit_guard" ],
                "levels": [ { "xp": 0, "hp": "50" } ]
              },
              {
                "type": "character", "id": "auto_imp", "name": "Auto Imp",
                "vitals": { "tracks": { "hp": "50" } },
                "combat": { "xp": 5, "actions": [ { "action": "wait" } ], "reactions": [ "hit_guard" ] }
              },
              {
                "type": "combat", "id": "slotted", "name": "Slotted",
                "initiative": "10", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "schedule": { "mode": "action_slots", "ticks_per_round": 100, "direction": "descending" },
                "track": "hp", "round_seconds": 6,
                "budget": [ { "id": "act", "per_turn": 1 }, { "id": "react", "per_turn": 2 } ],
                "defeated": "self.hp <= 0",
                "dead": "never",
                "actions": [ { "action": "wait" } ]
              },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "mage": { "gp": "10" } } }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "r19-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            { "format": 1, "id": "r19-camp", "kind": "campaign", "version": "1.0.0", "title": "R19 Camp", "provenance": "Test fixture", "requires": [ { "id": "r19-rules", "version": ">=1.0.0" }, { "id": "r19-art", "version": ">=1.0.0" } ], "scripts": { "files": ["scripts/r19.ts"], "state": {} } }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "tick_after_refusal", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "killed_flag", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "manual_pulse_done", "value_type": "boolean", "initial": "false" },
              { "type": "encounter", "id": "imp_enc", "name": "Imp Enc", "members": [ { "character": "r19-rules:auto_imp", "count": 1 } ] },
              { "type": "event", "id": "start_imp", "kind": "combat", "encounter": "imp_enc", "combat": "r19-rules:slotted" },
              { "type": "area", "id": "arena", "name": "Arena", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } } },
              {
                "type": "character", "id": "hero", "name": "Hero", "race": "r19-rules:human",
                "vitals": { "tracks": { "hp": { "current": 40, "max": 50 }, "mp": { "current": 0, "max": 10 } } },
                "stats": { "str": 10 },
                "progression": {
                  "creation": "r19-rules:standard",
                  "levels": [ { "class": "r19-rules:mage", "gain": 50 } ],
                  "experience": 0
                },
                "belongings": { "balances": { "gp": 10 } },
                "spells": { "known": ["r19-rules:spark"] },
                "combat": { "control": "manual" }
              },
              { "type": "campaign", "id": "main", "name": "R19 Camp", "start": { "area": "arena", "entry": "start" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero"] }
            ]
            """);

        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "r19.ts"), """
            command("go", () => {
                op({ op: "run_event", event: "r19-camp:start_imp" });
            });

            // Passing combat.order hook — MUST NOT drain outer queued ops during reactions! (R12004-19)
            hook("combat.order", () => false);

            hook("combat.schedule", () => {
                const orders = combat_orders();
                const hero = orders.find(o => o.name === "Hero");
                if (hero) {
                    op({ op: "schedule_slot", actor: hero.actor, tick: 80, slot: 0 });
                    op({ op: "schedule_slot", actor: hero.actor, tick: 60, slot: 1 });
                    op({ op: "schedule_slot", actor: hero.actor, tick: 20, slot: 2 });
                }
                return "ok";
            });

            // R12004-21: Queue cast_spell from combat.tick (will fail via ScriptRefusedException because Hero has 0 MP / no active decision),
            // followed by set_variable("tick_after_refusal", true) which MUST still run without aborting combat!
            on("combat.tick", (e) => {
                if (e.round === 1 && e.tick === 80) {
                    op({ op: "cast_spell", spell: "r19-rules:spark", member: "Hero" });
                    op({ op: "set_variable", variable: "r19-camp:tick_after_refusal", value: true });
                }
                // R12004-19 (manual guard case): pulse on Hero (full 50/50 HP? Wait: test manual guard when Hero is at 40/50 -> wait, set Hero to 50 first on round 1 tick 60? Better: pulse at tick 60 on Hero at 50/50!)
                if (e.round === 1 && e.tick === 60 && read("vars.manual_pulse_done") === false) {
                    const hero = combat_orders().find(o => o.name === "Hero");
                    const imp = combat_orders().find(o => o.name === "Auto Imp");
                    if (hero && imp) {
                        op({ op: "set_variable", variable: "r19-camp:manual_pulse_done", value: true });
                        op({ op: "apply", creature: hero.actor, do: { op: "heal", track: "r19-rules:hp", amount: "10" } }); // bring Hero to 50/50
                        op({ op: "resist_save", actor: imp.actor, target: hero.actor, effect: "manual_pulse", threshold: 10, roll: 90, amount: 10, damage_type: "fire" });
                        op({ op: "apply", creature: hero.actor, do: { op: "heal", track: "r19-rules:hp", amount: "5" } });
                    }
                }
            });

            on("combat.effect_tick", (e) => {
                const tid = e.affected_actors[0];
                if (!tid) return;
                if (e.tag === "pulse") {
                    // R12004-19 (automatic hit reaction): Auto Imp at 50/50 reduces 10 dmg by 2 -> 42, THEN heals +5 -> MUST be 47 HP (NOT 42)!
                    op({ op: "resist_save", actor: e.owner, target: tid, effect: "burn", threshold: 10, roll: 90, amount: 10, damage_type: "fire" });
                    op({ op: "apply", creature: tid, do: { op: "heal", track: "r19-rules:hp", amount: "5" } });
                }
                if (e.tag === "finisher") {
                    // R12004-20: Lethal 100-dmg resist_save kills last enemy, THEN heals Hero (+3 HP: 47 -> 50) AND sets killed_flag = true!
                    op({ op: "resist_save", actor: e.owner, target: tid, effect: "finish", threshold: 10, roll: 90, amount: 100, damage_type: "fire" });
                    op({ op: "apply", creature: e.owner, do: { op: "heal", track: "r19-rules:hp", amount: "3" } });
                    op({ op: "set_variable", variable: "r19-camp:killed_flag", value: true });
                }
            });
            """);

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 73);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("go", DeterministicRandom.Shared);

        // 1. R12004-21: combat.tick at tick 80 queued refused cast_spell + set_variable("tick_after_refusal", true).
        //    Combat MUST reach AwaitingAction at tick 80 (not abort!) AND tick_after_refusal MUST be true!
        CombatObservation obs1 = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Equal(CombatPhase.AwaitingAction, obs1.Phase);
        Assert.Equal(80, obs1.Clock!.Tick);
        Assert.True(state.Variables["tick_after_refusal"].Boolean);

        // 2. Hero casts Pulse (tick_at=50) on Auto Imp (50/50 HP) at tick 80 -> advances to tick 60 where manual_pulse triggers Hero's Manual Hit Guard!
        CombatActionChoice pulseChoice = obs1.PendingDecision!.Actions.Single(a => a.Name == "Cast Pulse");
        string impId = pulseChoice.Targets.Single().Id;
        CampaignCombatCommandResult r1 = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(obs1.ActiveActorId!, pulseChoice.Id, [impId], null),
            DeterministicRandom.Shared);
        Assert.True(r1.Accepted, r1.Reason ?? "r1 failed");
        Assert.Equal(CombatPhase.AwaitingInterrupt, r1.Observation.Phase);

        // Accept Manual Hit Guard on Hero (R12004-19 manual guard case):
        // Hero brought to 50/50, takes 10 - 2 = 8 dmg -> 42, THEN heals +5 -> MUST be 47 HP (NOT 42)!
        CombatDecisionOption acceptGuard = r1.Observation.PendingDecision!.Options!.First(o => !o.Id.EndsWith("/pass", StringComparison.Ordinal));
        CampaignCombatCommandResult r2 = runner.Fights.SubmitCombat(
            new CombatCommand.Decide(r1.Observation.PendingDecision.Id, acceptGuard.Id),
            DeterministicRandom.Shared);
        Assert.True(r2.Accepted, r2.Reason ?? "r2 failed");
        Assert.Equal(CombatPhase.AwaitingAction, r2.Observation.Phase);
        Assert.Equal(60, r2.Observation.Clock!.Tick);
        Assert.Equal(47m, r2.Observation.Combatants.Single(c => c.Name == "Hero").Tracks["hp"]);

        // 3. Hero casts Finisher (tick_at=40) on Auto Imp at tick 60:
        //    - Tick 50: Pulse fires on Auto Imp (automatic Hit Guard + passing combat.order; R12004-19):
        //      Auto Imp 50 - (10 - 2) + 5 = 47 HP (NOT 42)!
        //    - Tick 40: Finisher fires lethal 100 dmg on Auto Imp, THEN heals Hero (+3: 47 -> 50) AND sets killed_flag = true! (R12004-20)
        CombatActionChoice finChoice = r2.Observation.PendingDecision!.Actions.Single(a => a.Name == "Cast Finisher");
        CampaignCombatCommandResult r3 = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(r2.Observation.ActiveActorId!, finChoice.Id, [impId], null),
            DeterministicRandom.Shared);
        Assert.True(r3.Accepted, r3.Reason ?? "r3 failed");
        Assert.Equal(CombatPhase.Ended, r3.Observation.Phase);
        Assert.Null(state.PendingCombat);
        Assert.True(state.Variables["killed_flag"].Boolean);
        Assert.Equal(50m, state.Party[0].Tracks["hp"].Current); // Hero healed 47 -> 50 on the killing blow!
    }
}
