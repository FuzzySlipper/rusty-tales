using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Focused tests for #12005 (exploration.pass per-command time distinct from turn.after,
/// configurable rest cadence with minutes/unit_minutes/check_every and rest.tick hook,
/// scriptable wandering.select_encounter with dynamic multi-group composition &amp; level scaling,
/// autonomous roaming.turn graph simulation + persisted state + trade/fight handoff + save/load,
/// and schema/typings).
/// </summary>
public sealed class ExplorationRestAndRoamingTests
{
    [Fact]
    public void ExplorationPass_RestCadence_DynamicWandering_AndAutonomousRoaming_WorkEndToEnd()
    {
        using TempModules scratch = new();
        WriteWorldFixture(scratch);
        string rulesDir = Path.Combine(scratch.Root, "wld-rules");
        string campDir = Path.Combine(scratch.Root, "wld-camp");

        foreach (string dir in new[] { rulesDir, campDir })
        {
            using StringWriter sw = new();
            Assert.True(TalesCli.Run(["module", "validate", dir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        // Verify generated tales.d.ts and tales schema expose all new surfaces:
        string dts = File.ReadAllText(Path.Combine(campDir, "scripts", "out", "tales.d.ts"));
        Assert.Contains("\"exploration.pass\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"rest.tick\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"wandering.select_encounter\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"roaming.turn\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"start_combat\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"advance_roaming\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"update_roaming\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"engage_roaming\"", dts, StringComparison.Ordinal);
        Assert.Contains("roaming_parties(", dts, StringComparison.Ordinal);

        using (StringWriter restSchema = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "resting"], restSchema, RepoRoot, TalesDomains.Default));
            string txt = restSchema.ToString();
            Assert.Contains("minutes", txt, StringComparison.Ordinal);
            Assert.Contains("unit_minutes", txt, StringComparison.Ordinal);
            Assert.Contains("check_every", txt, StringComparison.Ordinal);
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 55);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // 1. exploration.pass fires on blocked move, look, unknown command, valid step,
        //    opening a submenu, and returning from a submenu (NOT on inside-submenu actions),
        //    while turn.after fires ONLY on the valid turn-consuming step! (R12005-3)
        long gameMsStart = state.Time.GameMs;
        runner.Execute("north", DeterministicRandom.Shared);   // blocked by north wall -> pass 1 (refused)
        runner.Execute("look", DeterministicRandom.Shared);    // look -> pass 2
        runner.Execute("xyzzy", DeterministicRandom.Shared);   // unknown -> pass 3 (refused)
        runner.Execute("east", DeterministicRandom.Shared);    // valid step -> pass 4 (consumed_turn=true)

        Assert.Equal(4, state.ElapsedPasses);
        Assert.Equal(1, state.ElapsedTurns);
        Assert.Equal(4m, state.Variables["pass_count"].Number);
        Assert.Equal(1m, state.Variables["turn_count"].Number);
        Assert.Equal(2m, state.Variables["refused_passes"].Number);
        // Each exploration.pass advanced +1 game minute -> +4 minutes = +240_000 ms!
        Assert.Equal(gameMsStart + 4 * 60_000L, state.Time.GameMs);
        // Rotating per-member stamina drain ran on passes 2 (member 0) and 4 (member 1):
        Assert.Equal(49m, state.Party[0].Tracks["hp"].Current);
        Assert.Equal(49m, state.Party[1].Tracks["hp"].Current);
        // With campaign.roaming_on_clock_jump: false, those per-pass minute jumps ran ZERO roaming turns! (R12005-7)
        Assert.Equal(0m, state.Variables["roaming_turns"].Number);

        // Submenu open & return both trigger exploration.pass, while commands inside the shop do NOT:
        runner.Execute("open-shop", DeterministicRandom.Shared); // pass 5 (opened shop)
        Assert.Equal(5, state.ElapsedPasses);
        runner.Execute("status", DeterministicRandom.Shared);    // inside shop -> stays 5
        Assert.Equal(5, state.ElapsedPasses);
        runner.Execute("leave", DeterministicRandom.Shared);     // returns to exploration -> pass 6
        Assert.Equal(6, state.ElapsedPasses);

        // 2. Configurable rest cadence (12 ten-minute ticks = 2 hours, check_every = 6, advance_roaming = false):
        //    - First rest: safe, completes all 12 ticks, advances roaming parties ONLY on check ticks 6 and 12 (2 turns total, NOT 14)! (R12005-7)
        runner.Execute("do-rest", DeterministicRandom.Shared);
        Assert.Equal(2m, state.Variables["rest_check_ticks"].Number);
        Assert.Equal("completed", state.Variables["rest_outcome"].Text);
        Assert.Equal(2m, state.Variables["roaming_turns"].Number);
        Assert.Equal("6,12", state.Variables["roaming_turn_ticks"].Text);
        // Both party members fully healed on completed rest:
        Assert.Equal(50m, state.Party[0].Tracks["hp"].Current);
        Assert.Equal(50m, state.Party[1].Tracks["hp"].Current);

        //    - Second rest: unsafe mode -> rest.tick returns "interrupt" on check tick 6 (1 hour elapsed, tracks NOT restored!):
        state.Party[0].Tracks["hp"].Current = 30m;
        runner.Execute("set-rest-mode interrupt", DeterministicRandom.Shared);
        runner.Execute("do-rest", DeterministicRandom.Shared);
        Assert.Equal("interrupted", state.Variables["rest_outcome"].Text);
        Assert.Equal(30m, state.Party[0].Tracks["hp"].Current);

        //    - Third rest: auto-complete mode -> rest.tick returns "complete" on tick 3 (restores tracks early!):
        runner.Execute("set-rest-mode early", DeterministicRandom.Shared);
        runner.Execute("do-rest", DeterministicRandom.Shared);
        Assert.Equal("completed", state.Variables["rest_outcome"].Text);
        Assert.Equal(50m, state.Party[0].Tracks["hp"].Current);

        // 3. Autonomous roaming party moved along abstract graph during rest check ticks (node_a -> node_b -> node_c),
        //    picked up quest map, updated activity/health/log/data, and survives save/load with ZERO duplication!
        IReadOnlyList<PlayFact> roamReport = runner.Execute("inspect-roaming", DeterministicRandom.Shared);
        string roamLine = string.Join(" | ", roamReport.Select(f => f.Describe()));
        Assert.Contains("count=1", roamLine, StringComparison.Ordinal);
        Assert.Contains("rival_1:loc=node_c:act=seeking:hp=85:items=1:log=", roamLine, StringComparison.Ordinal);

        string savedJson = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> loadProblems = [];
        CampaignState? loadedState = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "world-save.json", set, loadProblems);
        Assert.True(loadedState is not null, string.Join(Environment.NewLine, loadProblems));
        CampaignRunner reloaded = new(rules, loadedState!);
        IReadOnlyList<PlayFact> reloadedReport = reloaded.Execute("inspect-roaming", DeterministicRandom.Shared);
        string reloadedLine = string.Join(" | ", reloadedReport.Select(f => f.Describe()));
        Assert.Contains("count=1", reloadedLine, StringComparison.Ordinal);
        Assert.Contains("rival_1:loc=node_c:act=seeking:hp=85:items=1:log=", reloadedLine, StringComparison.Ordinal);
        Assert.Contains("quest_map=true", reloadedLine, StringComparison.Ordinal);

        //    - Trade handoff AND meeting handoff via engage_roaming (R12005-8):
        IReadOnlyList<PlayFact> tradeFacts = reloaded.Execute("trade-rival", DeterministicRandom.Shared);
        Assert.Contains(tradeFacts.Select(f => f.Describe()), t => t.Contains("Rival Scout offers to trade", StringComparison.Ordinal));
        IReadOnlyList<PlayFact> meetFacts = reloaded.Execute("meet-rival", DeterministicRandom.Shared);
        Assert.Contains(meetFacts.Select(f => f.Describe()), t => t.Contains("Rival Scout greets you on the road", StringComparison.Ordinal));

        // 4. Dynamic wandering encounter selection & multi-group + level-dependent spawn tracks (R12005-2, R12005-3, R12005-5, R12005-9, R12005-10, R12005-11):
        //    Step east onto [2, 0] (zone="ambush_zone") with difficulty=2:
        //    - BOTH exploration.pass AND turn.after MUST fire on the combat-starting step! (R12005-3 & R12005-9)
        //    - Wolves (base level 2, hp="10 * self.level") requested at level = max_level + 4 = 5 MUST spawn with 50 HP! (R12005-2)
        //    - Per-member HP drain (-3 HP on Aria) inside exploration.pass MUST be synced into PendingCombat before save! (R12005-11)
        reloaded.Execute("enable-wandering", DeterministicRandom.Shared);
        long passesBeforeAmbush = reloaded.State.ElapsedPasses;
        long turnsBeforeAmbush = reloaded.State.ElapsedTurns;
        decimal turnVarBeforeAmbush = reloaded.State.Variables["turn_count"].Number;
        reloaded.Execute("east", DeterministicRandom.Shared);
        Assert.Equal(passesBeforeAmbush + 1, reloaded.State.ElapsedPasses); // ambush step (+1 pass)!
        Assert.Equal(turnsBeforeAmbush + 1, reloaded.State.ElapsedTurns);   // ambush step (+1 action turn)! (R12005-9)
        Assert.Equal(turnVarBeforeAmbush + 1m, reloaded.State.Variables["turn_count"].Number);
        Assert.True(reloaded.State.Variables["last_pass_consumed_turn"].Boolean);

        CombatObservation? fightObs = reloaded.Fights.ObserveCombat(DeterministicRandom.Shared);
        Assert.NotNull(fightObs);
        // Live Aria has 47 HP after the -3 ambush-pass drain (R12005-11):
        Assert.Equal(47m, fightObs!.Combatants.Single(c => c.Name == "Aria").Tracks["hp"]);
        List<CombatantObservation> enemies = fightObs.Combatants.Where(c => c.Side == 1).ToList();
        Assert.Equal(3, enemies.Count);
        Assert.Equal(2, enemies.Count(e => e.MonsterId == "wld-rules:wolf" && e.Group == 0 && e.Row == 1 && e.Tracks["hp"] == 50m));
        Assert.Equal(1, enemies.Count(e => e.MonsterId == "wld-rules:shaman" && e.Group == 1 && e.Row == 2 && e.Tracks["hp"] == 35m));

        // Save mid-combat BEFORE any combat command and reload on a FRESH ModuleLoader.Load! (R12005-5, R12005-10, R12005-11)
        string midFightSave = SaveFile.ToJson(reloaded.State, set);
        ModuleSet freshSet = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(freshSet.IsValid, string.Join(Environment.NewLine, freshSet.Diagnostics));
        List<ModuleDiagnostic> fightLoadProblems = [];
        CampaignState? reloadedFightState = SaveFile.Read(Encoding.UTF8.GetBytes(midFightSave), "mid-dynamic-fight.json", freshSet, fightLoadProblems);
        Assert.True(reloadedFightState is not null, string.Join(Environment.NewLine, fightLoadProblems));
        CampaignRunner resumedFightRunner = new(freshSet.Rules!, reloadedFightState!);
        CombatObservation? resumedObs = resumedFightRunner.Fights.ObserveCombat(DeterministicRandom.Shared);
        Assert.NotNull(resumedObs);
        Assert.Equal(3, resumedObs!.Combatants.Count(c => c.Side == 1));
        Assert.Equal(50m, resumedObs.Combatants.First(c => c.MonsterId == "wld-rules:wolf").Tracks["hp"]);
        // Reloaded Aria STILL has 47 HP (ambush exploration.pass mutation did NOT get lost on save)! (R12005-11)
        Assert.Equal(47m, resumedObs.Combatants.Single(c => c.Name == "Aria").Tracks["hp"]);

        // Let Aria and Borin Wait once so the reloaded Wolf attacks using class_max(class.level):
        // It MUST deal 5 damage (scaled level 5), NOT 2 (base monster level 2)! (R12005-10)
        for (int p = 0; p < 2; p++)
        {
            CombatObservation cur = resumedFightRunner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
            CombatActionChoice waitChoice = cur.PendingDecision!.Actions.Single(a => a.Name == "Wait");
            CampaignCombatCommandResult wRes = resumedFightRunner.Fights.SubmitCombat(
                new CombatCommand.UseAction(cur.ActiveActorId!, waitChoice.Id, [cur.ActiveActorId!], null),
                DeterministicRandom.Shared);
            Assert.True(wRes.Accepted, wRes.Reason ?? "wait failed");
        }
        CombatObservation afterWolfAttack = resumedFightRunner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        // 2 level-5 wolves each hit Aria for class_max(class.level) = 5 damage (47 -> 37, NOT 43)! (R12005-10)
        Assert.Contains(afterWolfAttack.Facts.OfType<DamageFact>(), d => d.Amount == 5m);
        Assert.Equal(37m, afterWolfAttack.Combatants.Single(c => c.Name == "Aria").Tracks["hp"]);

        // Win the dynamic ambush fight, then test scripted engage_roaming(mode="fight") + mid-roaming-fight save/load + victory spoils deduplication! (R12005-8)
        WinActiveFight(resumedFightRunner);
        Assert.Null(resumedFightRunner.State.PendingCombat);

        resumedFightRunner.Execute("fight-rival", DeterministicRandom.Shared);
        CombatObservation? rivalObs = resumedFightRunner.Fights.ObserveCombat(DeterministicRandom.Shared);
        Assert.NotNull(rivalObs);

        // Save mid-roaming-fight and reload on another fresh ModuleSet (R12005-5 + R12005-8):
        string rivalFightSave = SaveFile.ToJson(resumedFightRunner.State, freshSet);
        ModuleSet freshSet2 = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        List<ModuleDiagnostic> rivalLoadProblems = [];
        CampaignState? rivalReloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(rivalFightSave), "mid-rival-fight.json", freshSet2, rivalLoadProblems);
        Assert.True(rivalReloadedState is not null, string.Join(Environment.NewLine, rivalLoadProblems));
        CampaignRunner rivalRunner = new(freshSet2.Rules!, rivalReloadedState!);

        WinActiveFight(rivalRunner);
        // Roaming party must now be defeated, its carried quest_map awarded ONCE, and re-fighting refused!
        IReadOnlyList<PlayFact> afterWinReport = rivalRunner.Execute("inspect-roaming", DeterministicRandom.Shared);
        string afterWinLine = string.Join(" | ", afterWinReport.Select(f => f.Describe()));
        Assert.Contains("rival_1:loc=node_c:act=seeking:hp=85:items=0:", afterWinLine, StringComparison.Ordinal);
        Assert.Equal(1, CountCarriedItem(rivalRunner.State, "wld-rules:quest_map"));
        IReadOnlyList<PlayFact> secondFight = rivalRunner.Execute("fight-rival", DeterministicRandom.Shared);
        Assert.Contains(secondFight, f => f is RefusedFact r && r.Reason.Contains("defeated", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, CountCarriedItem(rivalRunner.State, "wld-rules:quest_map"));
    }

    [Fact]
    public void RestTickOpeningModalShop_StopsTimedRestImmediatelyWithoutRecoveryOrNext()
    {
        // Covers R12005-1: rest.tick -> advance_roaming -> roaming.turn -> engage_roaming opens a modal shop;
        // timed rest must stop immediately at that tick with exact elapsed time, NO recovery, NO next chain, and shop open!
        using TempModules scratch = new();
        WriteRestModalInterruptFixture(scratch);
        string campDir = Path.Combine(scratch.Root, "rm-camp");
        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 61);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        state.Party[0].Tracks["hp"].Current = 20m;
        long startMs = state.Time.GameMs;

        IReadOnlyList<PlayFact> facts = runner.Execute("camp", DeterministicRandom.Shared);
        // Tick 2 opened the shop -> only 2 x 10 = 20 minutes elapsed (1_200_000 ms), NOT 120 minutes!
        Assert.Equal(startMs + 20 * 60_000L, state.Time.GameMs);
        Assert.Equal(2m, state.Variables["ticks_seen"].Number);
        Assert.Equal("interrupted", state.Variables["rest_outcome"].Text);
        // Tick 1 was uninterrupted (+5 gradual recovery -> 25 HP), while tick 2's recovery, full track restoration (to 50), and next event did NOT run:
        Assert.Equal(25m, state.Party[0].Tracks["hp"].Current);
        Assert.False(state.Variables["next_ran"].Boolean);
        // The shop opened by roaming.turn remains the sole active waiting interaction!
        Assert.True(runner.IsAwaitingInput());
        Assert.NotNull(ShopDomain.StateOf(state.Domains).Open);
        Assert.Contains(facts, f => f is ShopFact);
    }

    [Fact]
    public void MinuteBasedRest_UsesCustomCalendarMinutesPerDay()
    {
        // Covers R12005-4: 20-hour calendar with 60-minute hours -> 10-minute tick advances exact 10 minutes (600_000 ms), NOT 8m 20s!
        using TempModules scratch = new();
        WriteCustomCalendarRestFixture(scratch);
        string campDir = Path.Combine(scratch.Root, "cal-camp");
        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 67);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        long startMs = state.Time.GameMs;

        runner.Execute("camp", DeterministicRandom.Shared);
        // 3 periods x 10 minutes = exact 30 minutes = 1_800_000 ms = 30 / 1200 = 0.025 days on a 20h calendar,
        // and BOTH rest.tick AND rest.completed report elapsed_hours = 0.5 (NOT 0.6)! (R12005-4 & R12005-12)
        Assert.Equal(startMs + 30 * 60_000L, state.Time.GameMs);
        Assert.Equal(0.025m, state.ElapsedDays);
        Assert.Equal(0.5m, state.Variables["last_elapsed_hours"].Number);
        Assert.Equal(0.5m, state.Variables["completed_elapsed_hours"].Number);
    }

    [Fact]
    public void ScriptedWandering_RespectsNoneSuppression_AndFallsBackToAuthoredTableOnNull()
    {
        // Covers R12005-6: scripted=true + authored table -> "none" suppresses, null/undefined falls back to authored encounter!
        using TempModules scratch = new();
        WriteScriptedFallbackWanderingFixture(scratch);
        string campDir = Path.Combine(scratch.Root, "fb-camp");
        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 71);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Mode "suppress": hook returns "none" -> authored encounter MUST NOT trigger!
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Null(state.PendingCombat);

        // Mode "pass": hook returns null -> MUST fall back to authored encounters table and start combat!
        runner.Execute("set-pass", DeterministicRandom.Shared);
        runner.Execute("west", DeterministicRandom.Shared);
        CombatObservation? obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared);
        Assert.NotNull(obs);
        Assert.Contains(obs!.Combatants, c => c.Side == 1 && c.MonsterId == "fb-rules:bandit");
    }

    private static int CountCarriedItem(CampaignState state, string qualifiedId) =>
        state.Inventory.Count(d => d.QualifiedId == qualifiedId)
        + state.Party.Sum(m => m.Pack.Count(d => d.QualifiedId == qualifiedId)
            + m.Equipment.Copies.Count(c => c.Item.QualifiedId == qualifiedId));

    private static void WinActiveFight(CampaignRunner runner)
    {
        int guard = 0;
        while (runner.State.PendingCombat is not null && guard++ < 50)
        {
            CombatObservation? obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared);
            if (obs is null || obs.Phase == CombatPhase.Ended)
            {
                break;
            }

            CombatActionChoice smite = obs.PendingDecision!.Actions.First(a => a.Name == "Smite");
            string targetId = smite.Targets.First().Id;
            CampaignCombatCommandResult res = runner.Fights.SubmitCombat(
                new CombatCommand.UseAction(obs.ActiveActorId!, smite.Id, [targetId], null),
                DeterministicRandom.Shared);
            Assert.True(res.Accepted, res.Reason ?? "smite failed");
        }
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

    private static void WriteWorldFixture(TempModules scratch)
    {
        scratch.Manifest("wld-art", """
            { "format": 1, "id": "wld-art", "kind": "assets", "version": "1.0.0", "title": "World Art", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllBytes(Path.Combine(scratch.Root, "wld-art", "rival.png"), Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
        File.WriteAllText(Path.Combine(scratch.Root, "wld-art", "assets.json"), """
            [
              { "type": "asset", "id": "rival_fig", "media": "sheet", "file": "rival.png", "frame_size": [1, 1], "faces": "right", "height": 0.9 }
            ]
            """);

        string rulesDir = Path.Combine(scratch.Root, "wld-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "wld-rules", "kind": "ruleset", "version": "1.0.0", "title": "World Rules", "requires": [], "provenance": "Test fixture" }
            """);

        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              {
                "type": "calendar",
                "id": "cal",
                "time_scale": 60,
                "minutes_per_hour": 60,
                "hours_per_day": 24,
                "days_per_month": 28,
                "start": { "year": 1, "month": 1, "day": 1, "hour": 8, "minute": 0 }
              },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 20 },
              {
                "type": "class",
                "id": "scout",
                "name": "Scout",
                "levels": [ { "xp": 0, "hp": "50" } ]
              },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              {
                "type": "resting",
                "id": "ten_min_camp",
                "unit": "minutes",
                "unit_minutes": 10,
                "check_every": 6,
                "advance_roaming": false,
                "restore": []
              },
              {
                "type": "item",
                "id": "quest_map",
                "name": "Ancient Map",
                "kind": "misc",
                "weight": 0.1,
                "cost": 100,
                "currency": "gp"
              },
              {
                "type": "action",
                "id": "smite",
                "name": "Smite",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "100" } ]
              },
              {
                "type": "action",
                "id": "claw",
                "name": "Claw",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "class_max(class.level)" } ]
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
                "type": "monster",
                "id": "wolf",
                "name": "Wolf",
                "class": "scout",
                "level": 2,
                "xp": 15,
                "tracks": { "hp": "10 * self.level" },
                "actions": [ { "action": "claw" }, { "action": "wait" } ]
              },
              {
                "type": "monster",
                "id": "shaman",
                "name": "Shaman",
                "class": "scout",
                "level": 1,
                "xp": 25,
                "tracks": { "hp": "5 * self.level" },
                "actions": [ { "action": "wait" } ]
              },
              {
                "type": "combat",
                "id": "standard",
                "name": "Standard",
                "board_width": 4,
                "initiative": "10",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "track": "hp",
                "round_seconds": 6,
                "budget": [ { "id": "act", "per_turn": 1 } ],
                "defeated": "self.hp <= 0",
                "actions": [ { "action": "smite" }, { "action": "wait" } ]
              },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "attributes": ["str"],
                "attribute_roll": "10",
                "starting": { "scout": { "gp": "50" } }
              }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "wld-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "wld-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "World Campaign",
              "provenance": "Test fixture",
              "requires": [
                { "id": "wld-rules", "version": ">=1.0.0" },
                { "id": "wld-art", "version": ">=1.0.0" }
              ],
              "scripts": {
                "files": ["scripts/world.ts"],
                "state": {}
              }
            }
            """);

        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "pass_count", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "turn_count", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "refused_passes", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "rest_check_ticks", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "rest_mode", "value_type": "text", "initial": "\"normal\"" },
              { "type": "variable", "id": "rest_outcome", "value_type": "text", "initial": "\"\"" },
              { "type": "variable", "id": "wandering_on", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "difficulty", "value_type": "number", "initial": "2" },
              { "type": "variable", "id": "roaming_turns", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "roaming_turn_ticks", "value_type": "text", "initial": "\"\"" },
              { "type": "variable", "id": "last_rest_period", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "last_pass_consumed_turn", "value_type": "boolean", "initial": "false" },
              {
                "type": "area",
                "id": "road",
                "name": "Road",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "cells": [
                  { "at": [2, 0], "zone": "ambush_zone" }
                ],
                "wandering": {
                  "every": 1,
                  "scripted": true,
                  "combat": "wld-rules:standard"
                }
              },
              {
                "type": "area",
                "id": "hills",
                "name": "Hills",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "event",
                "id": "camp_rest",
                "kind": "rest",
                "text": "The party makes camp.",
                "tracks": ["wld-rules:hp"],
                "resting": "wld-rules:ten_min_camp",
                "periods": 12
              },
              {
                "type": "event",
                "id": "rival_trade",
                "kind": "text",
                "text": "Rival Scout offers to trade maps and supplies."
              },
              {
                "type": "event",
                "id": "rival_meeting",
                "kind": "text",
                "text": "Rival Scout greets you on the road."
              },
              {
                "type": "event",
                "id": "road_shop",
                "kind": "shop",
                "text": "Roadside Peddler.",
                "items": [ { "item": "wld-rules:quest_map" } ]
              },
              {
                "type": "npc",
                "id": "aria",
                "control": "manual",
                "character": {
                  "id": "aria",
                  "name": "Aria",
                  "race": "wld-rules:human",
                  "creation": "wld-rules:standard",
                  "levels": [ { "class": "wld-rules:scout", "gain": 50 } ],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 50, "max": 50 } },
                  "balances": { "gp": 50 },
                  "equipment": [],
                  "conditions": []
                }
              },
              {
                "type": "npc",
                "id": "borin",
                "control": "manual",
                "character": {
                  "id": "borin",
                  "name": "Borin",
                  "race": "wld-rules:human",
                  "creation": "wld-rules:standard",
                  "levels": [ { "class": "wld-rules:scout", "gain": 50 } ],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 50, "max": 50 } },
                  "balances": { "gp": 50 },
                  "equipment": [],
                  "conditions": []
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "World Campaign",
                "clock": { "minutes_per_step": 0 },
                "start": { "area": "road", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["aria", "borin"],
                "roaming_auto_advance": false,
                "roaming_parties": [
                  {
                    "id": "rival_1",
                    "name": "Rival Scout",
                    "sprite": "wld-art:rival_fig",
                    "location": "node_a",
                    "activity": "patrol",
                    "health": 100,
                    "members": ["wld-rules:wolf"],
                    "event": "rival_trade",
                    "route": [
                      { "area": "hills", "at": [0, 0], "wait": 2 }
                    ]
                  }
                ]
              }
            ]
            """);

        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "world.ts"), """
            command("do-rest", () => {
                op({ op: "run_event", event: "wld-camp:camp_rest" });
            });

            command("set-rest-mode", (words) => {
                op({ op: "set_variable", variable: "wld-camp:rest_mode", value: words[1] ?? "normal" });
            });

            command("enable-wandering", () => {
                op({ op: "set_variable", variable: "wld-camp:wandering_on", value: true });
            });

            command("inspect-roaming", () => {
                const list = roaming_parties();
                say(`count=${list.length}`);
                for (const p of list) {
                    say(`${p.id}:loc=${p.location}:act=${p.activity}:hp=${p.health}:items=${p.items.length}:log=${p.log.join(",")}:quest_map=${String(p.data["has_map"] ?? false)}`);
                }
            });

            command("open-shop", () => {
                op({ op: "run_event", event: "wld-camp:road_shop" });
            });

            command("trade-rival", () => {
                op({ op: "engage_roaming", party: "rival_1", mode: "trade" });
            });

            command("meet-rival", () => {
                op({ op: "engage_roaming", party: "rival_1", mode: "meet", event: "wld-camp:rival_meeting" });
            });

            command("fight-rival", () => {
                op({ op: "engage_roaming", party: "rival_1", mode: "fight" });
            });

            on("turn.after", () => {
                const cur = Number(read("vars.turn_count"));
                op({ op: "set_variable", variable: "wld-camp:turn_count", value: cur + 1 });
            });

            on("exploration.pass", (e) => {
                const passes = Number(read("vars.pass_count")) + 1;
                op({ op: "set_variable", variable: "wld-camp:pass_count", value: passes });
                op({ op: "set_variable", variable: "wld-camp:last_pass_consumed_turn", value: e.consumed_turn });
                if (e.refused) {
                    op({ op: "set_variable", variable: "wld-camp:refused_passes", value: Number(read("vars.refused_passes")) + 1 });
                }
                if (e.pass <= 4) {
                    op({ op: "advance_time", minutes: 1, reason: "exploration_pass" });
                    if (e.pass % 2 === 0) {
                        const members = party().members;
                        const idx = ((e.pass / 2) - 1) % members.length;
                        const target = members[idx];
                        if (target) {
                            op({ op: "apply", creature: target.id, do: { op: "damage", track: "wld-rules:hp", amount: "1" } });
                        }
                    }
                }
                if (e.verb === "east" && read("vars.wandering_on") === true) {
                    op({ op: "apply", creature: "wld-camp.aria", do: { op: "damage", track: "wld-rules:hp", amount: "3" } });
                }
            });

            hook("rest.tick", (q) => {
                op({ op: "set_variable", variable: "wld-camp:last_rest_period", value: q.period });
                const mode = String(read("vars.rest_mode"));
                if (mode === "early" && q.period === 3) {
                    return "complete";
                }
                if (q.is_check_tick) {
                    op({ op: "set_variable", variable: "wld-camp:rest_check_ticks", value: Number(read("vars.rest_check_ticks")) + 1 });
                    if (mode === "interrupt") {
                        return "interrupt";
                    }
                    op({ op: "advance_roaming", ticks: 1 });
                }
                return "continue";
            });

            on("rest.completed", (e) => {
                op({ op: "set_variable", variable: "wld-camp:rest_outcome", value: e.interrupted ? "interrupted" : "completed" });
            });

            hook("wandering.select_encounter", (q) => {
                if (read("vars.wandering_on") !== true) {
                    return "none";
                }
                if (q.zone === "ambush_zone") {
                    const diff = Number(read("vars.difficulty"));
                    const wolfLevel = q.party_max_level + 4;
                    const groups: Array<{ monster: string; count: number; group: number; row: number; level: number }> = [
                        { monster: "wld-rules:wolf", count: Math.max(1, diff), group: 0, row: 1, level: wolfLevel }
                    ];
                    if (diff >= 2) {
                        groups.push({ monster: "wld-rules:shaman", count: 1, group: 1, row: 2, level: q.party_max_level + 6 });
                    }
                    return JSON.stringify({
                        name: "Zone Ambush",
                        combat: "wld-rules:standard",
                        groups
                    });
                }
                return "none";
            });

            hook("roaming.turn", (q) => {
                if (q.party !== "rival_1") {
                    return false;
                }
                const turns = Number(read("vars.roaming_turns")) + 1;
                op({ op: "set_variable", variable: "wld-camp:roaming_turns", value: turns });
                const prevTicks = String(read("vars.roaming_turn_ticks"));
                const period = Number(read("vars.last_rest_period"));
                op({ op: "set_variable", variable: "wld-camp:roaming_turn_ticks", value: prevTicks.length === 0 ? String(period) : `${prevTicks},${period}` });
                const nextNode = q.location === "node_a" ? "node_b" : "node_c";
                const pickedMap = nextNode === "node_c" && q.data["has_map"] !== true;
                op({
                    op: "update_roaming",
                    party: q.party,
                    location: nextNode,
                    target_location: "node_c",
                    activity: "seeking",
                    health: 85,
                    add_item: pickedMap ? "wld-rules:quest_map" : undefined,
                    data: pickedMap ? { has_map: true } : { visited: nextNode },
                    append_log: `moved_to_${nextNode}`,
                    max_log: 5
                });
                return true;
            });
            """);
    }

    private static void WriteRestModalInterruptFixture(TempModules scratch)
    {
        scratch.Manifest("rm-art", """
            { "format": 1, "id": "rm-art", "kind": "assets", "version": "1.0.0", "title": "RM Art", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllBytes(Path.Combine(scratch.Root, "rm-art", "npc.png"), Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
        File.WriteAllText(Path.Combine(scratch.Root, "rm-art", "assets.json"), """
            [
              { "type": "asset", "id": "npc_fig", "media": "sheet", "file": "npc.png", "frame_size": [1, 1], "faces": "right", "height": 0.9 }
            ]
            """);

        string rulesDir = Path.Combine(scratch.Root, "rm-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "rm-rules", "kind": "ruleset", "version": "1.0.0", "title": "RM Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "calendar", "id": "cal", "time_scale": 60, "minutes_per_hour": 60, "hours_per_day": 24, "days_per_month": 28, "start": { "year": 1, "month": 1, "day": 1, "hour": 8, "minute": 0 } },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "scout", "name": "Scout", "levels": [ { "xp": 0, "hp": "50" } ] },
              { "type": "item", "id": "ration", "name": "Ration", "kind": "misc", "weight": 1, "cost": 5, "currency": "gp" },
              { "type": "resting", "id": "ten_min", "unit": "minutes", "unit_minutes": 10, "advance_roaming": false, "restore": [ { "track": "hp", "amount": "5" } ] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "scout": { "gp": "50" } } }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "rm-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "rm-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "RM Camp",
              "provenance": "Test fixture",
              "requires": [
                { "id": "rm-rules", "version": ">=1.0.0" },
                { "id": "rm-art", "version": ">=1.0.0" }
              ],
              "scripts": { "files": ["scripts/rm.ts"], "state": {} }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "ticks_seen", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "rest_outcome", "value_type": "text", "initial": "\"\"" },
              { "type": "variable", "id": "next_ran", "value_type": "boolean", "initial": "false" },
              { "type": "area", "id": "camp_area", "name": "Camp", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              { "type": "event", "id": "merchant_shop", "kind": "shop", "text": "Traveling Trader greets you.", "items": [ { "item": "rm-rules:ration" } ] },
              { "type": "event", "id": "after_rest", "kind": "set", "variable": "next_ran", "value": "true" },
              { "type": "event", "id": "sleep", "kind": "rest", "text": "You make camp.", "tracks": ["rm-rules:hp"], "resting": "rm-rules:ten_min", "periods": 12, "next": "after_rest" },
              {
                "type": "npc",
                "id": "hero",
                "control": "manual",
                "character": {
                  "id": "hero",
                  "name": "Hero",
                  "race": "rm-rules:human",
                  "creation": "rm-rules:standard",
                  "levels": [ { "class": "rm-rules:scout", "gain": 50 } ],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 50, "max": 50 } },
                  "balances": { "gp": 50 },
                  "equipment": [],
                  "conditions": []
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "RM Camp",
                "start": { "area": "camp_area", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"],
                "roaming_auto_advance": false,
                "roaming_parties": [
                  {
                    "id": "trader_1",
                    "name": "Traveling Trader",
                    "sprite": "rm-art:npc_fig",
                    "event": "merchant_shop",
                    "route": [ { "area": "camp_area", "at": [0, 0] } ]
                  }
                ]
              }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "rm.ts"), """
            command("camp", () => {
                op({ op: "run_event", event: "rm-camp:sleep" });
            });

            hook("rest.tick", (q) => {
                op({ op: "set_variable", variable: "rm-camp:ticks_seen", value: q.period });
                if (q.period === 2) {
                    op({ op: "advance_roaming", ticks: 1 });
                }
                return "continue";
            });

            hook("roaming.turn", (q) => {
                op({ op: "engage_roaming", party: q.party, mode: "trade" });
                return true;
            });

            on("rest.completed", (e) => {
                op({ op: "set_variable", variable: "rm-camp:rest_outcome", value: e.interrupted ? "interrupted" : "completed" });
            });
            """);
    }

    private static void WriteCustomCalendarRestFixture(TempModules scratch)
    {
        scratch.Manifest("cal-art", """
            { "format": 1, "id": "cal-art", "kind": "assets", "version": "1.0.0", "title": "Cal Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "cal-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "cal-rules", "kind": "ruleset", "version": "1.0.0", "title": "Cal Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "calendar", "id": "twenty_hr", "time_scale": 60, "minutes_per_hour": 60, "hours_per_day": 20, "days_per_month": 20, "start": { "year": 1, "month": 1, "day": 1, "hour": 6, "minute": 0 } },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "scout", "name": "Scout", "levels": [ { "xp": 0, "hp": "50" } ] },
              { "type": "resting", "id": "ten_min", "unit": "minutes", "unit_minutes": 10, "restore": [] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "scout": { "gp": "50" } } }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "cal-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "cal-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Cal Camp",
              "provenance": "Test fixture",
              "requires": [
                { "id": "cal-rules", "version": ">=1.0.0" },
                { "id": "cal-art", "version": ">=1.0.0" }
              ],
              "scripts": { "files": ["scripts/cal.ts"], "state": {} }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "last_elapsed_hours", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "completed_elapsed_hours", "value_type": "number", "initial": "0" },
              { "type": "area", "id": "camp_area", "name": "Camp", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              { "type": "event", "id": "sleep", "kind": "rest", "text": "You rest.", "tracks": ["cal-rules:hp"], "resting": "cal-rules:ten_min", "periods": 3 },
              {
                "type": "npc",
                "id": "hero",
                "control": "manual",
                "character": {
                  "id": "hero",
                  "name": "Hero",
                  "race": "cal-rules:human",
                  "creation": "cal-rules:standard",
                  "levels": [ { "class": "cal-rules:scout", "gain": 50 } ],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 50, "max": 50 } },
                  "balances": { "gp": 50 },
                  "equipment": [],
                  "conditions": []
                }
              },
              { "type": "campaign", "id": "main", "name": "Cal Camp", "start": { "area": "camp_area", "entry": "start" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero"] }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "cal.ts"), """
            command("camp", () => {
                op({ op: "run_event", event: "cal-camp:sleep" });
            });

            hook("rest.tick", (q) => {
                op({ op: "set_variable", variable: "cal-camp:last_elapsed_hours", value: q.elapsed_hours });
                return "continue";
            });

            on("rest.completed", (e) => {
                op({ op: "set_variable", variable: "cal-camp:completed_elapsed_hours", value: e.hours });
            });
            """);
    }

    private static void WriteScriptedFallbackWanderingFixture(TempModules scratch)
    {
        scratch.Manifest("fb-art", """
            { "format": 1, "id": "fb-art", "kind": "assets", "version": "1.0.0", "title": "FB Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "fb-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "fb-rules", "kind": "ruleset", "version": "1.0.0", "title": "FB Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "scout", "name": "Scout", "levels": [ { "xp": 0, "hp": "50" } ] },
              { "type": "action", "id": "wait", "name": "Wait", "cost": { "act": 1 }, "target": "self", "always": [] },
              { "type": "monster", "id": "bandit", "name": "Bandit", "xp": 10, "tracks": { "hp": "20" }, "actions": [ { "action": "wait" } ] },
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
                "actions": [ { "action": "wait" } ]
              },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "scout": { "gp": "50" } } }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "fb-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "fb-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "FB Camp",
              "provenance": "Test fixture",
              "requires": [
                { "id": "fb-rules", "version": ">=1.0.0" },
                { "id": "fb-art", "version": ">=1.0.0" }
              ],
              "scripts": { "files": ["scripts/fb.ts"], "state": {} }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "pass_through", "value_type": "boolean", "initial": "false" },
              { "type": "encounter", "id": "bandit_pack", "name": "Bandit Pack", "monsters": [ { "monster": "fb-rules:bandit", "count": 1 } ] },
              {
                "type": "area",
                "id": "road",
                "name": "Road",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "wandering": {
                  "every": 1,
                  "chance": 1,
                  "scripted": true,
                  "combat": "fb-rules:standard",
                  "encounters": [ { "encounter": "bandit_pack", "weight": 1 } ]
                }
              },
              {
                "type": "npc",
                "id": "hero",
                "control": "manual",
                "character": {
                  "id": "hero",
                  "name": "Hero",
                  "race": "fb-rules:human",
                  "creation": "fb-rules:standard",
                  "levels": [ { "class": "fb-rules:scout", "gain": 50 } ],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 50, "max": 50 } },
                  "balances": { "gp": 50 },
                  "equipment": [],
                  "conditions": []
                }
              },
              { "type": "campaign", "id": "main", "name": "FB Camp", "start": { "area": "road", "entry": "start" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero"] }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "fb.ts"), """
            command("set-pass", () => {
                op({ op: "set_variable", variable: "fb-camp:pass_through", value: true });
            });

            hook("wandering.select_encounter", () => {
                if (read("vars.pass_through") === true) {
                    return null;
                }
                return "none";
            });
            """);
    }

    [Fact]
    public void AmbushStep_AppliesPerActionConditionAndEquippedItemUpkeepOnce_ThroughLiveCombatSaveAndCompletion()
    {
        // Covers R12005-13: stepping into a live ambush with an existing each_action_turn condition
        // (Chilled: -1 HP) and equipped each_turn item (Charger Ring: +2 Energy) applies upkeep ONCE
        // to the state the fight uses, survives immediate save/load, and persists after fight completion.
        using TempModules scratch = new();
        scratch.Manifest("up-art", """
            { "format": 1, "id": "up-art", "kind": "assets", "version": "1.0.0", "title": "UP Art", "requires": [], "provenance": "Test fixture" }
            """);
        string rulesDir = Path.Combine(scratch.Root, "up-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "up-rules", "kind": "ruleset", "version": "1.0.0", "title": "UP Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "track", "id": "energy", "name": "Energy", "min": 0, "max": "100", "start": "10" },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "slot", "id": "ring", "name": "Ring", "kinds": ["ring"] },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "scout", "name": "Scout", "levels": [ { "xp": 0, "hp": "50" } ] },
              {
                "type": "condition",
                "id": "chilled",
                "name": "Chilled",
                "modifiers": [],
                "each_action_turn": [
                  { "op": "damage", "track": "hp", "amount": "1" }
                ]
              },
              {
                "type": "item",
                "id": "charger_ring",
                "name": "Charger Ring",
                "kind": "ring",
                "cost": 10,
                "currency": "gp",
                "weight": 0,
                "modifiers": [],
                "each_turn": [
                  { "op": "heal", "track": "energy", "amount": "2" }
                ]
              },
              { "type": "action", "id": "wait", "name": "Wait", "cost": { "act": 1 }, "target": "self", "always": [] },
              { "type": "action", "id": "strike", "name": "Smite", "cost": { "act": 1 }, "target": "enemy", "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "50" } ] },
              { "type": "monster", "id": "slime", "name": "Slime", "xp": 5, "tracks": { "hp": "10" }, "actions": [ { "action": "wait" } ] },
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
                "actions": [ { "action": "strike" }, { "action": "wait" } ]
              },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "scout": { "gp": "10" } } }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "up-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            { "format": 1, "id": "up-camp", "kind": "campaign", "version": "1.0.0", "title": "UP Camp", "provenance": "Test fixture", "requires": [ { "id": "up-rules", "version": ">=1.0.0" }, { "id": "up-art", "version": ">=1.0.0" } ] }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "encounter", "id": "slime_ambush", "name": "Slime Ambush", "monsters": [ { "monster": "up-rules:slime", "count": 1 } ] },
              {
                "type": "area",
                "id": "road",
                "name": "Road",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "wandering": {
                  "every": 1,
                  "chance": 1,
                  "combat": "up-rules:standard",
                  "encounters": [ { "encounter": "slime_ambush", "weight": 1 } ]
                }
              },
              {
                "type": "npc",
                "id": "hero",
                "control": "manual",
                "character": {
                  "id": "hero",
                  "name": "Hero",
                  "race": "up-rules:human",
                  "creation": "up-rules:standard",
                  "levels": [ { "class": "up-rules:scout", "gain": 50 } ],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 50, "max": 50 }, "energy": { "current": 10, "max": 100 } },
                  "balances": { "gp": 10 },
                  "equipment": ["up-rules:charger_ring"],
                  "conditions": ["up-rules:chilled"]
                }
              },
              { "type": "campaign", "id": "main", "name": "UP Camp", "start": { "area": "road", "entry": "start" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero"] }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 91);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Step east into guaranteed live ambush:
        // Chilled (-1 HP: 50 -> 49) and Charger Ring (+2 Energy: 10 -> 12) MUST apply ONCE to the fight state!
        List<PlayFact> stepFacts = runner.Execute("east", DeterministicRandom.Shared);
        Assert.NotNull(state.PendingCombat);
        Assert.Single(stepFacts.OfType<SceneDamageFact>());
        Assert.Single(stepFacts.OfType<SceneHealFact>());

        CombatObservation liveObs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        CombatantObservation liveHero = liveObs.Combatants.Single(c => c.Side == 0);
        Assert.Equal(49m, liveHero.Tracks["hp"]);
        Assert.Equal(12m, liveHero.Tracks["energy"]);

        // Immediate save & reload on a fresh ModuleSet preserves the exact post-upkeep fight tracks:
        string saveJson = SaveFile.ToJson(state, set);
        ModuleSet freshSet = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        List<ModuleDiagnostic> loadProblems = [];
        CampaignState? reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "upkeep-ambush.save.json", freshSet, loadProblems);
        Assert.NotNull(reloadedState);
        Assert.Empty(loadProblems);
        CampaignRunner reloaded = new(freshSet.Rules!, reloadedState!);
        CombatObservation reloadedObs = reloaded.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        CombatantObservation reloadedHero = reloadedObs.Combatants.Single(c => c.Side == 0);
        Assert.Equal(49m, reloadedHero.Tracks["hp"]);
        Assert.Equal(12m, reloadedHero.Tracks["energy"]);

        // Win the fight and verify post-fight sync keeps the upkeep changes (NOT reverted to 50/10):
        WinActiveFight(reloaded);
        Assert.Null(reloaded.State.PendingCombat);
        Assert.Equal(49m, reloaded.State.Party[0].Tracks["hp"].Current);
        Assert.Equal(12m, reloaded.State.Party[0].Tracks["energy"].Current);
    }

    [Fact]
    public void FightStartedInTurnAfterOrRefusedExplorationPass_DoesNotDoubleOrOverchargeUpkeep()
    {
        // Covers R12005-14:
        // 1) A fight started inside turn.after (after regular upkeep already settled) MUST NOT apply upkeep a second time (49 HP / 12 Energy, NOT 48 / 14).
        // 2) A fight started inside exploration.pass after a blocked/refused move MUST NOT charge upkeep at all (50 HP / 10 Energy, NOT 49 / 12).
        using TempModules scratch = new();
        scratch.Manifest("up2-art", """
            { "format": 1, "id": "up2-art", "kind": "assets", "version": "1.0.0", "title": "UP2 Art", "requires": [], "provenance": "Test fixture" }
            """);
        string rulesDir = Path.Combine(scratch.Root, "up2-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "up2-rules", "kind": "ruleset", "version": "1.0.0", "title": "UP2 Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "track", "id": "energy", "name": "Energy", "min": 0, "max": "100", "start": "10" },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "slot", "id": "ring", "name": "Ring", "kinds": ["ring"] },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "scout", "name": "Scout", "levels": [ { "xp": 0, "hp": "50" } ] },
              {
                "type": "condition", "id": "chilled", "name": "Chilled", "modifiers": [],
                "each_action_turn": [ { "op": "damage", "track": "hp", "amount": "1" } ]
              },
              {
                "type": "item", "id": "charger_ring", "name": "Charger Ring", "kind": "ring",
                "cost": 10, "currency": "gp", "weight": 0, "modifiers": [],
                "each_turn": [ { "op": "heal", "track": "energy", "amount": "2" } ]
              },
              { "type": "action", "id": "wait", "name": "Wait", "cost": { "act": 1 }, "target": "self", "always": [] },
              { "type": "action", "id": "smite", "name": "Smite", "cost": { "act": 1 }, "target": "enemy", "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "50" } ] },
              { "type": "monster", "id": "slime", "name": "Slime", "xp": 5, "tracks": { "hp": "10" }, "actions": [ { "action": "wait" } ] },
              {
                "type": "combat", "id": "standard", "name": "Standard",
                "initiative": "10", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "track": "hp", "round_seconds": 6, "budget": [ { "id": "act", "per_turn": 1 } ], "defeated": "self.hp <= 0",
                "actions": [ { "action": "smite" }, { "action": "wait" } ]
              },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "scout": { "gp": "10" } } }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "up2-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            { "format": 1, "id": "up2-camp", "kind": "campaign", "version": "1.0.0", "title": "UP2 Camp", "provenance": "Test fixture", "requires": [ { "id": "up2-rules", "version": ">=1.0.0" }, { "id": "up2-art", "version": ">=1.0.0" } ], "scripts": { "files": ["scripts/up2.ts"], "state": {} } }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "mode", "value_type": "text", "initial": "\"turn_after\"" },
              { "type": "encounter", "id": "slime_ambush", "name": "Slime Ambush", "monsters": [ { "monster": "up2-rules:slime", "count": 1 } ] },
              { "type": "event", "id": "fight_slime", "kind": "combat", "encounter": "slime_ambush", "combat": "up2-rules:standard" },
              {
                "type": "area", "id": "road", "name": "Road",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "npc", "id": "hero", "control": "manual",
                "character": {
                  "id": "hero", "name": "Hero", "race": "up2-rules:human", "creation": "up2-rules:standard",
                  "levels": [ { "class": "up2-rules:scout", "gain": 50 } ],
                  "experience": 0, "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 50, "max": 50 }, "energy": { "current": 10, "max": 100 } },
                  "balances": { "gp": 10 }, "equipment": ["up2-rules:charger_ring"], "conditions": ["up2-rules:chilled"]
                }
              },
              { "type": "campaign", "id": "main", "name": "UP2 Camp", "start": { "area": "road", "entry": "start" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero"] }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "up2.ts"), """
            on("turn.after", () => {
                if (read("vars.mode") === "turn_after") {
                    op({ op: "run_event", event: "up2-camp:fight_slime" });
                }
            });

            on("exploration.pass", (e) => {
                if (read("vars.mode") === "refused_pass" && e.refused) {
                    op({ op: "run_event", event: "up2-camp:fight_slime" });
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

        // Case 1: Fight triggered by turn.after after a normal step -> upkeep applied ONCE (49 HP / 12 Energy, NOT 48 / 14)!
        CampaignState state1 = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 95);
        CampaignRunner runner1 = new(rules, state1);
        runner1.Begin(DeterministicRandom.Shared);
        List<PlayFact> facts1 = runner1.Execute("east", DeterministicRandom.Shared);
        Assert.NotNull(state1.PendingCombat);
        Assert.Single(facts1.OfType<SceneDamageFact>());
        Assert.Single(facts1.OfType<SceneHealFact>());
        CombatantObservation hero1 = runner1.Fights.ObserveCombat(DeterministicRandom.Shared)!.Combatants.Single(c => c.Side == 0);
        Assert.Equal(49m, hero1.Tracks["hp"]);
        Assert.Equal(12m, hero1.Tracks["energy"]);
        WinActiveFight(runner1);
        Assert.Equal(49m, state1.Party[0].Tracks["hp"].Current);
        Assert.Equal(12m, state1.Party[0].Tracks["energy"].Current);

        // Case 2: Fight triggered by exploration.pass on a blocked/refused move -> ZERO upkeep charged (50 HP / 10 Energy)!
        CampaignState state2 = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 96);
        state2.Variables["mode"] = RustyTales.Kernel.Expressions.Value.Of("refused_pass");
        CampaignRunner runner2 = new(rules, state2);
        runner2.Begin(DeterministicRandom.Shared);
        List<PlayFact> facts2 = runner2.Execute("north", DeterministicRandom.Shared); // blocked by wall!
        Assert.Contains(facts2, f => f is RefusedFact);
        Assert.NotNull(state2.PendingCombat);
        Assert.Empty(facts2.OfType<SceneDamageFact>());
        Assert.Empty(facts2.OfType<SceneHealFact>());
        CombatantObservation hero2 = runner2.Fights.ObserveCombat(DeterministicRandom.Shared)!.Combatants.Single(c => c.Side == 0);
        Assert.Equal(50m, hero2.Tracks["hp"]);
        Assert.Equal(10m, hero2.Tracks["energy"]);
    }
}
