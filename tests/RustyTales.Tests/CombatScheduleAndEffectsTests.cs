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
                "type": "monster",
                "id": "goblin",
                "name": "Goblin",
                "xp": 10,
                "tracks": { "hp": "100" },
                "stats": { "resist": 20 },
                "actions": [ { "action": "wait" } ]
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
                "monsters": [ { "monster": "sched-rules:goblin", "count": 1 } ]
              },
              {
                "type": "event",
                "id": "start_skirmish",
                "kind": "combat",
                "encounter": "skirmish",
                "combat": "sched-rules:timeline"
              },
              {
                "type": "npc",
                "id": "vanguard",
                "control": "manual",
                "character": {
                  "id": "vanguard",
                  "name": "Vanguard",
                  "race": "sched-rules:human",
                  "creation": "sched-rules:standard",
                  "levels": [ { "class": "sched-rules:soldier", "gain": 60 } ],
                  "experience": 0,
                  "attributes": { "str": 14, "resist": 30 },
                  "tracks": { "hp": { "current": 60, "max": 60 } },
                  "balances": { "gp": 50 },
                  "equipment": [],
                  "conditions": []
                }
              },
              {
                "type": "npc",
                "id": "archer",
                "control": "manual",
                "character": {
                  "id": "archer",
                  "name": "Archer",
                  "race": "sched-rules:human",
                  "creation": "sched-rules:standard",
                  "levels": [ { "class": "sched-rules:soldier", "gain": 60 } ],
                  "experience": 0,
                  "attributes": { "str": 10, "resist": 30 },
                  "tracks": { "hp": { "current": 60, "max": 60 } },
                  "balances": { "gp": 50 },
                  "equipment": [],
                  "conditions": []
                }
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
                "type": "monster",
                "id": "low_res",
                "name": "Low Resist",
                "xp": 10,
                "tracks": { "hp": "100" },
                "stats": { "resist": 20 },
                "actions": [ { "action": "wait" } ]
              },
              {
                "type": "monster",
                "id": "mid_res",
                "name": "Mid Resist",
                "xp": 10,
                "tracks": { "hp": "100" },
                "stats": { "resist": 60 },
                "actions": [ { "action": "wait" } ]
              },
              {
                "type": "monster",
                "id": "high_res",
                "name": "High Resist",
                "xp": 10,
                "tracks": { "hp": "100" },
                "stats": { "resist": 120 },
                "actions": [ { "action": "wait" } ]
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
                "monsters": [
                  { "monster": "res-rules:low_res", "count": 1 },
                  { "monster": "res-rules:mid_res", "count": 1 },
                  { "monster": "res-rules:high_res", "count": 1 }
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
                "type": "npc",
                "id": "caster",
                "control": "manual",
                "character": {
                  "id": "caster",
                  "name": "Caster",
                  "race": "res-rules:human",
                  "creation": "res-rules:standard",
                  "levels": [ { "class": "res-rules:mage", "gain": 50 } ],
                  "experience": 0,
                  "attributes": { "str": 10, "resist": 20 },
                  "tracks": { "hp": { "current": 50, "max": 50 } },
                  "balances": { "gp": 50 },
                  "equipment": [],
                  "conditions": []
                }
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
}
