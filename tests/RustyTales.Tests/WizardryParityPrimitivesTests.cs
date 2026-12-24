using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Focused integration tests for Wizardry VII parity primitives:
/// - #12326: Module-side source-record table generation into distinct character definitions, dynamic combat launch
///   options (surprise, defer_loot, on_win/on_flee/on_lose/on_draw, tag) across saves, enriched combat.ended metadata,
///   and headless <c>tales play</c> encounter start/return.
/// - #12331: CharacterFieldSpell power bounds, context-only field spells in FieldSpellsOf, handlerless variable-power
///   field casting with power-scaled pool and stamina deductions, and scriptable combat ops (switch_side, transform,
///   time_stop) invoked from spell.combat_cast.
/// - #12332: Per-area set_atmosphere tint/ambient overrides persisted across saves without colliding with
///   spell-cast set_lighting, script-readable <c>world.lighting()</c>, strongly-typed slice("calendar") reads during
///   clock.periodic, and headless <c>tales play</c> scripted roaming + saved anchor recall matching uninterrupted play.
/// - #12325: End-to-end headless <c>tales play</c> verification of seeded keyword dialogue.input + SpeakerMemory attitude,
///   action_table + action_table.opcode dispatch &amp; unhandled-opcode handling, scoped faction/character maps &amp; bitsets
///   across saves, and dynamic shop.stock / shop.transaction (negotiate discount applied on buy + pilfer item transfer).
/// </summary>
public sealed class WizardryParityPrimitivesTests
{
    private static readonly ITalesRandom Random = DeterministicRandom.Shared;

    [Fact]
    public void DynamicCombatOptions_GeneratedMonstersFromTable_SurpriseDeferLootOutcomesAndCliPlay_WorkEndToEnd()
    {
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WriteDynamicCombatFixture(scratch);
        ModuleSet set = LoadCompiled(scratch, campDir, rulesDir);
        RuleSet rules = set.Rules!;

        // 0. Source-record table generated 3 distinct monster character definitions (none hand-written in rules.json)!
        Definition wolfDef = rules.Find(DefinitionTypes.Character, "rules:timber_wolf", out _)!;
        Definition ravenDef = rules.Find(DefinitionTypes.Character, "rules:raven", out _)!;
        Definition bugDef = rules.Find(DefinitionTypes.Character, "rules:bitterbug", out _)!;
        Assert.Equal("Timber Wolf", wolfDef.Name);
        Assert.Equal("Raven", ravenDef.Name);
        Assert.Equal("Bitterbug", bugDef.Name);
        Assert.Equal(12, wolfDef.Json.GetProperty("vitals").GetProperty("tracks").GetProperty("hp").GetInt32());
        Assert.Equal(6, ravenDef.Json.GetProperty("vitals").GetProperty("tracks").GetProperty("hp").GetInt32());
        Assert.Equal(8, bugDef.Json.GetProperty("vitals").GetProperty("tracks").GetProperty("hp").GetInt32());

        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42))
        {
            DefaultCombatControl = CombatControlMode.Manual,
        };
        runner.Begin(Random);

        // 1. Launch dynamic combat via script `start_combat` against generated `rules:timber_wolf` with surprise, defer_loot, on_win, and tag.
        List<PlayFact> startFacts = runner.Execute("ambush", Random);
        Assert.DoesNotContain(startFacts, f => f is RefusedFact);
        Assert.NotNull(runner.State.PendingCombat);
        Assert.NotNull(runner.State.PendingCombat!.Options);
        Assert.Equal("enemies", runner.State.PendingCombat.Options!.Surprise);
        Assert.Equal(2, runner.State.PendingCombat.Options.SurpriseRounds);
        Assert.True(runner.State.PendingCombat.Options.DeferLoot);
        Assert.Equal("camp:victory_banner", runner.State.PendingCombat.Options.OnWin);
        Assert.Equal("camp:flee_banner", runner.State.PendingCombat.Options.OnFlee);
        Assert.Equal("forest_ambush", runner.State.PendingCombat.Options.Tag);

        // Save mid-combat and reload: DynamicCombatOptions survive intact!
        byte[] saved = Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set));
        List<ModuleDiagnostic> problems = [];
        CampaignState? reloadedState = SaveFile.Read(saved, "dynamic_combat.json", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(reloadedState);
        Assert.NotNull(reloadedState!.PendingCombat?.Options);
        Assert.Equal("enemies", reloadedState.PendingCombat!.Options!.Surprise);
        Assert.Equal(2, reloadedState.PendingCombat.Options.SurpriseRounds);
        Assert.True(reloadedState.PendingCombat.Options.DeferLoot);
        Assert.Equal("camp:victory_banner", reloadedState.PendingCombat.Options.OnWin);
        Assert.Equal("forest_ambush", reloadedState.PendingCombat.Options.Tag);

        CampaignRunner resumed = new(rules, reloadedState)
        {
            DefaultCombatControl = CombatControlMode.Manual,
        };
        CombatObservation? obs = resumed.Fights.ObserveCombat(Random);
        Assert.NotNull(obs);
        CombatantObservation enemy = Assert.Single(obs!.Combatants, c => c.Side == 1);
        Assert.Equal("Timber Wolf", enemy.Name);
        Assert.Equal(12m, enemy.Tracks["hp"]);
        string enemyIdBeforeEnd = enemy.Id;

        // Strike the generated monster to finish the fight via typed combat command.
        CombatActionChoice strikeChoice = Assert.Single(obs.PendingDecision!.Actions, a => a.Name == "Strike");
        CampaignCombatCommandResult strikeRes = resumed.Fights.SubmitCombat(
            new CombatCommand.UseAction(obs.ActiveActorId!, strikeChoice.Id, [enemy.Id], null),
            Random);
        Assert.True(strikeRes.Accepted, strikeRes.Reason ?? "strike refused");
        Assert.Null(resumed.State.PendingCombat);

        // on_win event ran and generated monster's row loot_table (`wolf_loot`) was deferred!
        string finishText = Describe(strikeRes.Facts);
        Assert.Contains("Victory banner raised!", finishText, StringComparison.Ordinal);
        Assert.Contains(resumed.State.PendingLootTables, t => t.Id == "wolf_loot");

        // combat.ended received all enriched metadata fields!
        Assert.Equal(Value.Of("Forest Ambush"), resumed.State.Variables["last_enc_name"]);
        Assert.Equal(Value.Of("forest_ambush"), resumed.State.Variables["last_tag"]);
        Assert.Equal(Value.Of("win"), resumed.State.Variables["last_outcome"]);
        Assert.Equal(Value.Of(enemyIdBeforeEnd), resumed.State.Variables["last_enemy_id"]);
        Assert.Equal(Value.Of(enemyIdBeforeEnd), resumed.State.Variables["last_defeated_id"]);
        Assert.Equal(Value.Of(-1m), resumed.State.Variables["last_fled_side"]);

        // 2. Verify wandering.select_encounter resolves a DIFFERENT generated monster (`rules:raven`, HP 6, Peck action) + flee outcome.
        List<PlayFact> moveFacts = resumed.Execute("east", Random);
        Assert.DoesNotContain(moveFacts, f => f is RefusedFact);
        Assert.NotNull(resumed.State.PendingCombat);
        Assert.Equal("wandering_patrol", resumed.State.PendingCombat!.Options?.Tag);
        Assert.Equal("camp:flee_banner", resumed.State.PendingCombat.Options?.OnFlee);

        CombatObservation fleeObs = resumed.Fights.ObserveCombat(Random)!;
        CombatantObservation ravenEnemy = Assert.Single(fleeObs.Combatants, c => c.Side == 1);
        Assert.Equal("Raven", ravenEnemy.Name);
        Assert.Equal(6m, ravenEnemy.Tracks["hp"]);

        CombatActionChoice fleeChoice = Assert.Single(fleeObs.PendingDecision!.Actions, a => a.Name == "Flee");
        CampaignCombatCommandResult fleeRes = resumed.Fights.SubmitCombat(
            new CombatCommand.UseAction(fleeObs.ActiveActorId!, fleeChoice.Id, [fleeObs.ActiveActorId!], null),
            Random);
        Assert.True(fleeRes.Accepted, fleeRes.Reason ?? "flee refused");
        Assert.Null(resumed.State.PendingCombat);
        Assert.Contains("Escaped safely!", Describe(fleeRes.Facts), StringComparison.Ordinal);
        Assert.Equal(Value.Of("wandering_patrol"), resumed.State.Variables["last_tag"]);
        Assert.Equal(Value.Of("flee"), resumed.State.Variables["last_outcome"]);
        Assert.Equal(Value.Of(0m), resumed.State.Variables["last_fled_side"]);

        // 3. Headless `tales play` launches an encounter against the 3rd generated monster (`rules:bitterbug`), resolves deterministically, and returns to the world!
        string cliScript = Path.Combine(scratch.Root, "bug_ambush.script");
        string cliSave = Path.Combine(scratch.Root, "bug_ambush_save.json");
        File.WriteAllText(cliScript, "bug-ambush\n");
        using StringWriter cliOut = new();
        int cliCode = TalesCli.Run(
            ["play", "--campaign", campDir, "--modules", scratch.Root, "--seed", "42", "--script", cliScript, "--save", cliSave, "--fail-on-refusal"],
            cliOut,
            scratch.Root,
            TalesDomains.Default);
        Assert.True(cliCode == TalesCli.Ok, cliOut.ToString());
        Assert.Contains("Victory banner raised!", cliOut.ToString(), StringComparison.Ordinal);

        List<ModuleDiagnostic> cliProblems = [];
        CampaignState? cliState = SaveFile.Read(File.ReadAllBytes(cliSave), "bug_ambush_save.json", set, cliProblems);
        Assert.Empty(cliProblems);
        Assert.NotNull(cliState);
        Assert.Null(cliState!.PendingCombat);
        Assert.Equal("woods", cliState.Area.Id);
        Assert.Equal((0, 0), (cliState.X, cliState.Y));
        Assert.Equal(Value.Of("bug_ambush"), cliState.Variables["last_tag"]);
        Assert.Equal(Value.Of("win"), cliState.Variables["last_outcome"]);
        Assert.Contains(cliState.PendingLootTables, t => t.Id == "carapace_loot");
    }

    [Fact]
    public void SpellPowerBoundsOnFieldHandle_HandlerlessFieldCastCosts_AndScriptableCombatOps_WorkEndToEnd()
    {
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WriteSpellsAndCombatOpsFixture(scratch);
        ModuleSet set = LoadCompiled(scratch, campDir, rulesDir);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 9))
        {
            DefaultCombatControl = CombatControlMode.Manual,
        };
        runner.Begin(Random);

        // 1. Context-only field spell (contexts: ["field"], NO "field" JSON block, NO script handler) appears in FieldSpellsOf with target "none" and power bounds!
        Character caster = runner.State.Party[0];
        FieldSpellOffer contextOffer = Assert.Single(runner.Spells.FieldSpellsOf(caster), o => o.Spell.Id == "detect_aura");
        Assert.Equal("none", contextOffer.Target);
        Assert.True(contextOffer.CanCast);
        Assert.Equal(1, contextOffer.PowerMin);
        Assert.Equal(6, contextOffer.PowerMax);
        Assert.Equal(2, contextOffer.PowerDefault);

        // Script reading character(id).spells.field observes power_min, power_max, power_default!
        runner.Execute("inspect-spells", Random);
        Assert.Equal(Value.Of("detect_aura:none:1:6:2"), runner.State.Variables["spell_info"]);

        // 2. Headless cast of handlerless context-only field spell at power 3: accepted and deducts BOTH power-scaled pool (`fire`: 24 -> 18) and track (`stamina`: 20 -> 17)!
        Assert.Equal(24m, caster.Pools["fire"].Current);
        Assert.Equal(20m, caster.Tracks["stamina"].Current);
        List<PlayFact> fieldCast = runner.Execute("cast 1 detect_aura --power 3", Random);
        Assert.DoesNotContain(fieldCast, f => f is RefusedFact);
        Assert.Contains(fieldCast, f => f is SpellCastFact cast && cast.Spell.Id == "detect_aura");
        Assert.Equal(18m, caster.Pools["fire"].Current);
        Assert.Equal(17m, caster.Tracks["stamina"].Current);

        // 3. Combat spell handled by spell.combat_cast invokes switch_side, transform, and time_stop!
        runner.Execute("duel", Random);
        Assert.NotNull(runner.State.PendingCombat);
        CombatObservation? obs = runner.Fights.ObserveCombat(Random);
        Assert.NotNull(obs);
        List<CombatantObservation> enemies = obs!.Combatants.Where(c => c.Side == 1).ToList();
        Assert.Equal(2, enemies.Count);

        // Cast the TS-driven spell on enemy 1 -> spell.combat_cast triggers switch_side (enemy 1), transform (enemy 2 -> slime), and time_stop (1 round)!
        CombatActionChoice spellChoice = Assert.Single(obs.PendingDecision!.Actions, a => a.SpellId == "rules:chaos_weave");
        CampaignCombatCommandResult castRes = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(obs.ActiveActorId!, spellChoice.Id, [enemies[0].Id], null),
            Random);
        Assert.True(castRes.Accepted, castRes.Reason ?? "cast chaos_weave refused");
        CombatObservation? afterCast = runner.Fights.ObserveCombat(Random);
        Assert.NotNull(afterCast);

        // Enemy 1 switched to side 0 (party side)!
        CombatantObservation charmed = Assert.Single(afterCast!.Combatants, c => c.Id == enemies[0].Id);
        Assert.Equal(0, charmed.Side);

        // Enemy 2 transformed into Slime!
        CombatantObservation transformed = Assert.Single(afterCast.Combatants, c => c.Id == enemies[1].Id);
        Assert.Equal("Slime", transformed.Name);

        // Combat facts recorded for all three combat ops!
        Assert.Contains(afterCast.Facts, f => f is SideSwitchedFact { Reverted: false });
        Assert.Contains(afterCast.Facts, f => f is TransformedFact { Reverted: false, FormName: "Slime" });
        Assert.Contains(afterCast.Facts, f => f is TimeStopFact { Active: true, Affects: "enemies" });
    }

    [Fact]
    public void SetAtmosphereTintAndAmbient_DoNotCollideWithSetLighting_ScriptReadableAcrossSaves_AndCalendarSliceIsTyped()
    {
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WriteAtmosphereAndCalendarFixture(scratch);
        ModuleSet set = LoadCompiled(scratch, campDir, rulesDir);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 5));
        runner.Begin(Random);

        // Baseline: authored area lighting has ambient 0.9 and no tint (verified by both C# and TS world.lighting()).
        AreaLighting baseline = runner.Lighting.EvaluateLighting();
        Assert.Equal(0.9f, baseline.Ambient, 3);
        Assert.Null(baseline.Tint);
        runner.Execute("read-light", Random);
        Assert.Equal(Value.Of("tint=none ambient=0.9 atmo_tint=none atmo_ambient=none"), runner.State.Variables["light_snapshot"]);

        // Advance time to trigger clock.periodic -> TS handler reads typed slice("calendar") and calls set_atmosphere(tint, ambient)!
        runner.Execute("pass-hour", Random);
        Assert.Equal(Value.Of("ok"), runner.State.Variables["cal_checked"]);

        AreaLighting dusk = runner.Lighting.EvaluateLighting();
        Assert.True(dusk.HasLighting);
        Assert.Equal("#2a3058", dusk.Tint);
        Assert.Equal(0.45f, dusk.Ambient, 3);
        runner.Execute("read-light", Random);
        Assert.Equal(Value.Of("tint=#2a3058 ambient=0.45 atmo_tint=#2a3058 atmo_ambient=0.45"), runner.State.Variables["light_snapshot"]);

        // Spell-cast set_lighting overrides effective lighting while active without destroying set_atmosphere underneath!
        runner.Execute("cast-darkness", Random);
        AreaLighting darkSpell = runner.Lighting.EvaluateLighting();
        Assert.Equal("#050510", darkSpell.Tint);
        Assert.Equal(0.05f, darkSpell.Ambient, 3);
        runner.Execute("read-light", Random);
        Assert.Equal(Value.Of("tint=#050510 ambient=0.05 atmo_tint=#2a3058 atmo_ambient=0.45"), runner.State.Variables["light_snapshot"]);

        // Clearing set_lighting restores set_atmosphere's tint & ambient underneath!
        runner.Execute("clear-darkness", Random);
        AreaLighting afterSpell = runner.Lighting.EvaluateLighting();
        Assert.Equal("#2a3058", afterSpell.Tint);
        Assert.Equal(0.45f, afterSpell.Ambient, 3);

        // Save and reload -> set_atmosphere tint & ambient survive AND TS script reads them via world.lighting()!
        byte[] saved = Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set));
        List<ModuleDiagnostic> problems = [];
        CampaignState? reloadedState = SaveFile.Read(saved, "atmo.json", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(reloadedState);
        CampaignRunner reloaded = new(rules, reloadedState!);
        AreaLighting afterReload = reloaded.Lighting.EvaluateLighting();
        Assert.Equal("#2a3058", afterReload.Tint);
        Assert.Equal(0.45f, afterReload.Ambient, 3);
        reloaded.Execute("read-light", Random);
        Assert.Equal(Value.Of("tint=#2a3058 ambient=0.45 atmo_tint=#2a3058 atmo_ambient=0.45"), reloaded.State.Variables["light_snapshot"]);

        // Clearing just tint/ambient via set_atmosphere({ clear: ["tint", "ambient"] }) reverts to authored lighting!
        reloaded.Execute("clear-atmo-light", Random);
        AreaLighting restored = reloaded.Lighting.EvaluateLighting();
        Assert.Equal(0.9f, restored.Ambient, 3);
        Assert.Null(restored.Tint);
        reloaded.Execute("read-light", Random);
        Assert.Equal(Value.Of("tint=none ambient=0.9 atmo_tint=none atmo_ambient=none"), reloaded.State.Variables["light_snapshot"]);
    }

    [Fact]
    public void ScriptedRoamingAndSavedAnchorRecall_MatchUninterruptedPlayAcrossCliSaveLoad()
    {
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WriteRoamingAndAnchorFixture(scratch);
        ModuleSet set = LoadCompiled(scratch, campDir, rulesDir);

        string fullScript = Path.Combine(scratch.Root, "roam_full.script");
        string part1Script = Path.Combine(scratch.Root, "roam_part1.script");
        string part2Script = Path.Combine(scratch.Root, "roam_part2.script");
        string fullSave = Path.Combine(scratch.Root, "roam_full_save.json");
        string midSave = Path.Combine(scratch.Root, "roam_mid_save.json");
        string splitSave = Path.Combine(scratch.Root, "roam_split_save.json");

        string part1Commands = string.Join("\n", ["east", "east", "mark-anchor", "enter-vault", "wait 2h"]) + "\n";
        string part2Commands = string.Join("\n", ["east", "wait 1h", "recall-anchor", "wait 1h", "report"]) + "\n";
        File.WriteAllText(fullScript, part1Commands + part2Commands);
        File.WriteAllText(part1Script, part1Commands);
        File.WriteAllText(part2Script, part2Commands);

        // 1. Uninterrupted seeded `tales play` run:
        using StringWriter fullOut = new();
        int fullCode = TalesCli.Run(
            ["play", "--campaign", campDir, "--modules", scratch.Root, "--seed", "77", "--script", fullScript, "--save", fullSave, "--fail-on-refusal"],
            fullOut,
            scratch.Root,
            TalesDomains.Default);
        Assert.True(fullCode == TalesCli.Ok, fullOut.ToString());

        // 2. Split run across `--save` and `--load`:
        using StringWriter p1Out = new();
        int p1Code = TalesCli.Run(
            ["play", "--campaign", campDir, "--modules", scratch.Root, "--seed", "77", "--script", part1Script, "--save", midSave, "--fail-on-refusal"],
            p1Out,
            scratch.Root,
            TalesDomains.Default);
        Assert.True(p1Code == TalesCli.Ok, p1Out.ToString());

        using StringWriter p2Out = new();
        int p2Code = TalesCli.Run(
            ["play", "--campaign", campDir, "--modules", scratch.Root, "--load", midSave, "--script", part2Script, "--save", splitSave, "--fail-on-refusal"],
            p2Out,
            scratch.Root,
            TalesDomains.Default);
        Assert.True(p2Code == TalesCli.Ok, p2Out.ToString());

        string fullReport = fullOut.ToString().Split('\n').Single(l => l.Contains("ROAM_REPORT ", StringComparison.Ordinal)).Trim();
        string splitReport = p2Out.ToString().Split('\n').Single(l => l.Contains("ROAM_REPORT ", StringComparison.Ordinal)).Trim();
        Assert.Equal(fullReport, splitReport);
        Assert.Contains("party=camp:hall@2,0:east", splitReport, StringComparison.Ordinal);
        Assert.True(splitReport.Contains("roaming_turns=4", StringComparison.Ordinal), $"Unexpected report: {splitReport}");

        // Compare saved states directly: party position, roaming party position, and turn/time state match identically!
        List<ModuleDiagnostic> pFull = [];
        List<ModuleDiagnostic> pSplit = [];
        CampaignState fullState = SaveFile.Read(File.ReadAllBytes(fullSave), "full.json", set, pFull)!;
        CampaignState splitState = SaveFile.Read(File.ReadAllBytes(splitSave), "split.json", set, pSplit)!;
        Assert.Empty(pFull);
        Assert.Empty(pSplit);

        Assert.Equal((fullState.Area.QualifiedId, fullState.X, fullState.Y, fullState.Facing), (splitState.Area.QualifiedId, splitState.X, splitState.Y, splitState.Facing));
        Assert.Equal(("camp:hall", 2, 0, Facing.East), (splitState.Area.QualifiedId, splitState.X, splitState.Y, splitState.Facing));
        Assert.Equal(fullState.Time.GameMs, splitState.Time.GameMs);

        CharacterPosition fullScout = fullState.Characters.AllCharacters.FindParty("camp.scout")!.Position!;
        CharacterPosition splitScout = splitState.Characters.AllCharacters.FindParty("camp.scout")!.Position!;
        Assert.Equal((fullScout.Area.QualifiedId, fullScout.X, fullScout.Y), (splitScout.Area.QualifiedId, splitScout.X, splitScout.Y));
        Assert.Equal(Value.Of(4m), splitState.Variables["roaming_turns"]);
        Assert.Equal(fullState.Variables["roaming_trace"], splitState.Variables["roaming_trace"]);
    }

    [Fact]
    public void NpcDialogueActionTableScopedMapsAndDynamicShop_WorkTogetherViaSeededCliPlay()
    {
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WriteNpcAndShopParityFixture(scratch);
        ModuleSet set = LoadCompiled(scratch, campDir, rulesDir);

        // 1. Prove the seeded roll drives observable branches across different seeds via `tales play`!
        string probeScript = Path.Combine(scratch.Root, "seed_probe.script");
        File.WriteAllText(probeScript, "talk-broker\nask rumor\nask status\nleave\n");
        string? highSeed = null;
        string? lowSeed = null;
        string lastProbe = "";
        for (int candidate = 1; candidate <= 40 && (highSeed is null || lowSeed is null); candidate++)
        {
            using StringWriter probeOut = new();
            int probeCode = TalesCli.Run(
                ["play", "--campaign", campDir, "--modules", scratch.Root, "--seed", candidate.ToString(), "--script", probeScript, "--fail-on-refusal"],
                probeOut,
                scratch.Root,
                TalesDomains.Default);
            Assert.True(probeCode == TalesCli.Ok, probeOut.ToString());
            string text = probeOut.ToString();
            lastProbe = text;
            if (text.Contains("branch=high", StringComparison.Ordinal))
            {
                highSeed ??= candidate.ToString();
            }
            else if (text.Contains("branch=low", StringComparison.Ordinal))
            {
                lowSeed ??= candidate.ToString();
            }
        }

        Assert.True(highSeed is not null && lowSeed is not null, $"highSeed={highSeed} lowSeed={lowSeed} lastProbe:\n{lastProbe}");
        Assert.NotEqual(highSeed, lowSeed);

        // 2. Full end-to-end `tales play` flow across save/load using the high-roll seed (+5 attitude):
        string part1Script = Path.Combine(scratch.Root, "npc_part1.script");
        string part2Script = Path.Combine(scratch.Root, "npc_part2.script");
        string midSave = Path.Combine(scratch.Root, "npc_mid.json");
        string finalSave = Path.Combine(scratch.Root, "npc_final.json");

        File.WriteAllText(part1Script, "talk-broker\nask rumor\nask status\n");
        File.WriteAllText(part2Script, "leave\nrun-table\nopen-market\nnegotiate 1\nbuy 1\npilfer 1\nleave\n");

        using StringWriter out1 = new();
        int code1 = TalesCli.Run(
            ["play", "--campaign", campDir, "--modules", scratch.Root, "--seed", highSeed!, "--script", part1Script, "--save", midSave, "--fail-on-refusal"],
            out1,
            scratch.Root,
            TalesDomains.Default);
        Assert.True(code1 == TalesCli.Ok, out1.ToString());
        Assert.Contains("The Umbrian guild remembers thy courtesy (branch=high, delta=5).", out1.ToString(), StringComparison.Ordinal);
        Assert.Contains("Broker attitude is now 5.", out1.ToString(), StringComparison.Ordinal);

        using StringWriter out2 = new();
        int code2 = TalesCli.Run(
            ["play", "--campaign", campDir, "--modules", scratch.Root, "--load", midSave, "--script", part2Script, "--save", finalSave, "--fail-on-refusal"],
            out2,
            scratch.Root,
            TalesDomains.Default);
        Assert.True(code2 == TalesCli.Ok, out2.ToString());
        string transcript2 = out2.ToString();
        Assert.Contains("Custom opcode ran (rep=15, bit=true, attitude=5)", transcript2, StringComparison.Ordinal);
        Assert.Contains("Unsupported opcode: unsupported_op", transcript2, StringComparison.Ordinal);
        Assert.Contains("Fine wares for guild friends.", transcript2, StringComparison.Ordinal);
        Assert.Contains("Discount granted!", transcript2, StringComparison.Ordinal);
        Assert.Contains("Pilfered smoothly!", transcript2, StringComparison.Ordinal);

        // 3. Verify saved state: persisted +5 speaker attitude, discounted purchase (100 - 16 = 84 gp, NOT 80 gp), and 2 Silver Charms (1 bought + 1 pilfered)!
        List<ModuleDiagnostic> problems = [];
        CampaignState? finalState = SaveFile.Read(File.ReadAllBytes(finalSave), "npc_final.json", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(finalState);
        Assert.True(finalState!.Ask.Speakers.TryGetValue("umbrian_broker", out SpeakerMemory? brokerMem)
            || finalState.Ask.Speakers.TryGetValue("camp.umbrian_broker", out brokerMem),
            $"Expected broker speaker memory in [{string.Join(", ", finalState.Ask.Speakers.Keys)}]");
        Assert.Equal(5, brokerMem!.Attitude);
        Assert.Equal("high", brokerMem.Data["roll_branch"].Text);

        Character hero = finalState.Party[0];
        Assert.Equal(84m, hero.Balances["gp"]);
        int charmCount = finalState.Inventory.Copies.Count(c => c.Item.QualifiedId == "rules:charm");
        Assert.Equal(2, charmCount);
    }

    // -------------------------------------------------------------------------
    // Fixtures
    // -------------------------------------------------------------------------

    private static void WriteArtModule(TempModules scratch)
    {
        string dir = WriteModule(
            scratch,
            "art",
            """
            { "format": 1, "id": "art", "kind": "assets", "version": "1.0.0", "title": "Art", "requires": [], "provenance": "Test." }
            """,
            ("assets.json", """
            [
              { "type": "asset", "id": "pic", "media": "image", "file": "pic.png" },
              { "type": "asset", "id": "scout_fig", "media": "sheet", "file": "scout.png", "frame_size": [1, 1], "faces": "right", "height": 0.9 }
            ]
            """));
        File.WriteAllBytes(Path.Combine(dir, "pic.png"), TestFiles.SolidPng(8, 8, 120, 120, 120));
        File.WriteAllBytes(Path.Combine(dir, "scout.png"), TestFiles.SolidPng(1, 1, 90, 140, 200));
    }

    private static (string CampDir, string RulesDir) WriteDynamicCombatFixture(TempModules scratch)
    {
        WriteArtModule(scratch);
        string rulesDir = WriteModule(
            scratch,
            "rules",
            """
            { "format": 1, "id": "rules", "title": "Rules", "version": "1.0.0", "kind": "ruleset", "requires": [], "provenance": "Test." }
            """,
            (".rusty-exclude", "source/**\n"),
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "30" }] },
              { "type": "item", "id": "pelt", "name": "Wolf Pelt", "kind": "treasure", "cost": 15, "currency": "gp", "weight": 1 },
              { "type": "item", "id": "feather", "name": "Black Feather", "kind": "treasure", "cost": 5, "currency": "gp", "weight": 1 },
              { "type": "item", "id": "carapace", "name": "Bitterbug Shell", "kind": "treasure", "cost": 10, "currency": "gp", "weight": 1 },
              { "type": "loot-table", "id": "wolf_loot", "name": "Wolf Loot", "entries": [{ "item": "pelt", "weight": 1 }] },
              { "type": "loot-table", "id": "feather_loot", "name": "Feather Loot", "entries": [{ "item": "feather", "weight": 1 }] },
              { "type": "loot-table", "id": "carapace_loot", "name": "Carapace Loot", "entries": [{ "item": "carapace", "weight": 1 }] },
              { "type": "action", "id": "strike", "name": "Strike", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "track": "hp", "to": "target", "amount": "50" }] },
              { "type": "action", "id": "peck", "name": "Peck", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "track": "hp", "to": "target", "amount": "2" }] },
              { "type": "action", "id": "bite", "name": "Bite", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "track": "hp", "to": "target", "amount": "3" }] },
              { "type": "action", "id": "flee", "name": "Flee", "cost": { "action": 1 }, "target": "self", "always": [{ "op": "flee" }] },
              { "type": "combat", "id": "std", "name": "Combat", "track": "hp", "initiative": "self.str", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "defeated": "self.hp <= 0", "dead": "never", "round_seconds": 6, "round_limit": 10, "budget": [{ "id": "action", "per_turn": 1 }] }
            ]
            """),
            ("source/monsters_table.json", """
            [
              { "id": "timber_wolf", "name": "Timber Wolf", "str": 8, "hp": 12, "action": "strike", "xp": 25, "loot_table": "wolf_loot" },
              { "id": "raven", "name": "Raven", "str": 6, "hp": 6, "action": "peck", "xp": 15, "loot_table": "feather_loot" },
              { "id": "bitterbug", "name": "Bitterbug", "str": 7, "hp": 8, "action": "bite", "xp": 20, "loot_table": "carapace_loot" }
            ]
            """));

        // Module-side generator turns source record rows into standard Tales character JSON loaded by ModuleLoader.
        GenerateMonsterCharactersFromSourceTable(
            Path.Combine(rulesDir, "source", "monsters_table.json"),
            Path.Combine(rulesDir, "monsters.generated.json"));

        string campDir = WriteModule(
            scratch,
            "camp",
            """
            {
              "format": 1, "id": "camp", "title": "Camp", "version": "1.0.0", "kind": "campaign",
              "requires": [{ "id": "rules", "version": "^1.0.0" }, { "id": "art", "version": "^1.0.0" }],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/combat.ts"] }
            }
            """,
            ("camp.json", """
            [
              { "type": "variable", "id": "last_enc_name", "value_type": "text", "initial": "''" },
              { "type": "variable", "id": "last_tag", "value_type": "text", "initial": "''" },
              { "type": "variable", "id": "last_outcome", "value_type": "text", "initial": "''" },
              { "type": "variable", "id": "last_enemy_id", "value_type": "text", "initial": "''" },
              { "type": "variable", "id": "last_defeated_id", "value_type": "text", "initial": "''" },
              { "type": "variable", "id": "last_fled_side", "value_type": "number", "initial": -99 },
              { "type": "character", "id": "hero", "name": "Hero", "race": "rules:human", "stats": { "str": "14" }, "vitals": { "tracks": { "hp": { "current": 30, "max": 30 } } }, "progression": { "levels": [{ "class": "rules:fighter", "gain": 30 }] }, "combat": { "actions": [{ "action": "rules:strike" }, { "action": "rules:flee" }] } },
              { "type": "event", "id": "victory_banner", "kind": "text", "text": "Victory banner raised!" },
              { "type": "event", "id": "flee_banner", "kind": "text", "text": "Escaped safely!" },
              {
                "type": "area", "id": "woods", "name": "Woods",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "wandering": { "chance": 1, "every": 1, "scripted": true, "combat": "rules:std" }
              },
              { "type": "campaign", "id": "main", "name": "Main", "start": { "area": "woods", "entry": "start" }, "party": { "min": 1, "max": 1 }, "starting_party": ["hero"] }
            ]
            """),
            ("scripts/combat.ts", """
            command("ambush", () => {
              op({
                op: "start_combat",
                name: "Forest Ambush",
                surprise: "enemies",
                surprise_rounds: 2,
                defer_loot: true,
                on_win: "camp:victory_banner",
                on_flee: "camp:flee_banner",
                tag: "forest_ambush",
                groups: [{ character: "rules:timber_wolf", count: 1 }]
              });
            });

            command("bug-ambush", () => {
              op({
                op: "start_combat",
                name: "Bitterbug Nest",
                defer_loot: true,
                on_win: "camp:victory_banner",
                tag: "bug_ambush",
                groups: [{ character: "rules:bitterbug", count: 1 }]
              });
            });

            hook("wandering.select_encounter", () => ({
              name: "Road Patrol",
              surprise: "enemies",
              on_flee: "camp:flee_banner",
              tag: "wandering_patrol",
              groups: [{ character: "rules:raven", count: 1 }]
            }));

            on("combat.ended", (e) => {
              op({ op: "set_variable", variable: "camp:last_enc_name", value: e.encounter_name });
              op({ op: "set_variable", variable: "camp:last_tag", value: e.tag ?? "" });
              op({ op: "set_variable", variable: "camp:last_outcome", value: e.outcome });
              op({ op: "set_variable", variable: "camp:last_enemy_id", value: e.enemy_ids[0] ?? "" });
              op({ op: "set_variable", variable: "camp:last_defeated_id", value: e.defeated_enemy_ids[0] ?? "" });
              op({ op: "set_variable", variable: "camp:last_fled_side", value: e.fled_side === null ? -1 : e.fled_side });
            });
            """));

        return (campDir, rulesDir);
    }

    private static void GenerateMonsterCharactersFromSourceTable(string tablePath, string outPath)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(tablePath));
        JsonArray definitions = [];
        foreach (JsonElement row in doc.RootElement.EnumerateArray())
        {
            definitions.Add(new JsonObject
            {
                ["type"] = "character",
                ["id"] = row.GetProperty("id").GetString()!,
                ["name"] = row.GetProperty("name").GetString()!,
                ["stats"] = new JsonObject
                {
                    ["str"] = row.GetProperty("str").GetInt32(),
                },
                ["vitals"] = new JsonObject
                {
                    ["tracks"] = new JsonObject
                    {
                        ["hp"] = row.GetProperty("hp").GetInt32(),
                    },
                },
                ["combat"] = new JsonObject
                {
                    ["actions"] = new JsonArray
                    {
                        new JsonObject { ["action"] = row.GetProperty("action").GetString()! },
                    },
                    ["xp"] = row.GetProperty("xp").GetInt32(),
                    ["loot_table"] = row.GetProperty("loot_table").GetString()!,
                },
            });
        }

        File.WriteAllText(outPath, definitions.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static (string CampDir, string RulesDir) WriteSpellsAndCombatOpsFixture(TempModules scratch)
    {
        WriteArtModule(scratch);
        string rulesDir = WriteModule(
            scratch,
            "rules",
            """
            { "format": 1, "id": "rules", "title": "Rules", "version": "1.0.0", "kind": "ruleset", "requires": [], "provenance": "Test." }
            """,
            ("rules.json", """
            [
              { "type": "attribute", "id": "int", "name": "Intelligence", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "track", "id": "mp", "name": "MP", "min": 0, "max": "20" },
              { "type": "track", "id": "stamina", "name": "Stamina", "min": 0, "max": "20" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "mage", "name": "Mage", "prepares_spells": false, "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "action", "id": "bonk", "name": "Bonk", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "track": "hp", "to": "target", "amount": "1" }] },
              { "type": "action", "id": "weave_act", "name": "Weave", "cost": { "action": 1 }, "target": "enemy", "always": [] },
              {
                "type": "spell", "id": "detect_aura", "name": "Detect Aura", "school": "divination", "tier": 1,
                "lists": { "mage": 1 },
                "range": "Self", "duration": "Instant", "area": "Caster", "casting_time": "1 action",
                "contexts": ["field"],
                "power": { "min": 1, "max": "6", "default": 2 },
                "cost": { "stamina": "spell.power" },
                "pool_costs": { "fire": "spell.power * 2" },
                "description": "Context-only field spell with power-scaled pool and stamina costs and no handler."
              },
              {
                "type": "spell", "id": "chaos_weave", "name": "Chaos Weave", "school": "arcane", "tier": 1,
                "lists": { "mage": 1 },
                "range": "Medium", "duration": "Instant", "area": "One foe", "casting_time": "1 action",
                "contexts": ["combat"],
                "cost": { "mp": "1" },
                "effect": { "action": "weave_act" },
                "description": "Script-handled combat spell."
              },
              { "type": "combat", "id": "std", "name": "Combat", "track": "hp", "initiative": "self.int", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "defeated": "self.hp <= 0", "dead": "never", "round_seconds": 6, "round_limit": 10, "budget": [{ "id": "action", "per_turn": 1 }] },
              { "type": "character", "id": "goblin", "name": "Goblin", "stats": { "int": 4 }, "vitals": { "tracks": { "hp": 15 } }, "combat": { "actions": [{ "action": "bonk" }] } },
              { "type": "character", "id": "slime", "name": "Slime", "stats": { "int": 2 }, "vitals": { "tracks": { "hp": 8 } }, "combat": { "actions": [{ "action": "bonk" }] } }
            ]
            """));

        string campDir = WriteModule(
            scratch,
            "camp",
            """
            {
              "format": 1, "id": "camp", "title": "Camp", "version": "1.0.0", "kind": "campaign",
              "requires": [{ "id": "rules", "version": "^1.0.0" }, { "id": "art", "version": "^1.0.0" }],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/spells.ts"] }
            }
            """,
            ("camp.json", """
            [
              { "type": "variable", "id": "spell_info", "value_type": "text", "initial": "''" },
              {
                "type": "character", "id": "sage", "name": "Sage", "race": "rules:human", "stats": { "int": "18" },
                "vitals": {
                  "tracks": { "hp": { "current": 20, "max": 20 }, "mp": { "current": 20, "max": 20 }, "stamina": { "current": 20, "max": 20 } },
                  "pools": { "fire": { "current": 24, "max": 24 } }
                },
                "progression": { "levels": [{ "class": "rules:mage", "gain": 20 }] },
                "spells": { "known": ["rules:detect_aura", "rules:chaos_weave"] },
                "combat": { "actions": [{ "action": "rules:bonk" }] }
              },
              { "type": "area", "id": "arena", "name": "Arena", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              { "type": "campaign", "id": "main", "name": "Main", "start": { "area": "arena", "entry": "start" }, "party": { "min": 1, "max": 1 }, "starting_party": ["sage"] }
            ]
            """),
            ("scripts/spells.ts", """
            command("inspect-spells", () => {
              const leader = party().leader!;
              const field = leader.spells.field.find(s => s.id === "rules:detect_aura")!;
              op({
                op: "set_variable",
                variable: "camp:spell_info",
                value: `detect_aura:${field.target}:${field.power_min}:${field.power_max}:${field.power_default}`
              });
            });

            command("duel", () => {
              op({
                op: "start_combat",
                name: "Goblin Pair",
                surprise: "enemies",
                groups: [{ character: "rules:goblin", count: 2 }]
              });
            });

            hook("spell.combat_cast", (q) => {
              if (q.spell !== "rules:chaos_weave") return null;
              const enemies = characters().filter(c => c.definition === "rules:goblin");
              const first = enemies[0];
              const second = enemies[1];
              if (first) {
                op({ op: "switch_side", target: first.id, actor: q.caster.id, side: "actor", rounds: 2 });
              }
              if (second) {
                op({ op: "transform", target: second.id, actor: q.caster.id, character: "rules:slime", rounds: 2, tracks: "replace" });
              }
              op({ op: "time_stop", actor: q.caster.id, rounds: 1, affects: "enemies" });
              return true;
            });
            """));

        return (campDir, rulesDir);
    }

    private static (string CampDir, string RulesDir) WriteAtmosphereAndCalendarFixture(TempModules scratch)
    {
        WriteArtModule(scratch);
        string rulesDir = WriteModule(
            scratch,
            "rules",
            """
            { "format": 1, "id": "rules", "title": "Rules", "version": "1.0.0", "kind": "ruleset", "requires": [], "provenance": "Test." }
            """,
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "scout", "name": "Scout", "levels": [{ "xp": 0, "hp": "15" }] },
              {
                "type": "calendar", "id": "world_cal",
                "minutes_per_hour": 60, "hours_per_day": 24, "days_per_month": 30,
                "months": ["Firstmoon", "Secondmoon"],
                "periodic_tick_minutes": 60,
                "start": { "year": 400, "month": 1, "day": 1, "hour": 18, "minute": 0 }
              }
            ]
            """));

        string campDir = WriteModule(
            scratch,
            "camp",
            """
            {
              "format": 1, "id": "camp", "title": "Camp", "version": "1.0.0", "kind": "campaign",
              "requires": [{ "id": "rules", "version": "^1.0.0" }, { "id": "art", "version": "^1.0.0" }],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/sky.ts"] }
            }
            """,
            ("camp.json", """
            [
              { "type": "variable", "id": "cal_checked", "value_type": "text", "initial": "''" },
              { "type": "variable", "id": "light_snapshot", "value_type": "text", "initial": "''" },
              { "type": "character", "id": "hero", "name": "Hero", "race": "rules:human", "stats": { "str": "10" }, "vitals": { "tracks": { "hp": { "current": 15, "max": 15 } } }, "progression": { "levels": [{ "class": "rules:scout", "gain": 15 }] } },
              {
                "type": "area", "id": "grove", "name": "Grove",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } },
                "lighting": { "ambient": "0.9" }
              },
              { "type": "campaign", "id": "main", "name": "Main", "start": { "area": "grove", "entry": "start" }, "party": { "min": 1, "max": 1 }, "starting_party": ["hero"] }
            ]
            """),
            ("scripts/sky.ts", """
            command("pass-hour", () => {
              op({ op: "advance_time", hours: 1, reason: "wait" });
            });

            command("cast-darkness", () => {
              op({ op: "apply", operations: [{ op: "set_lighting", name: "Darkness", ambient: "0.05", tint: "#050510", darkness: true }] });
            });

            command("clear-darkness", () => {
              op({ op: "apply", operations: [{ op: "set_lighting", clear: true }] });
            });

            command("clear-atmo-light", () => {
              op({ op: "set_atmosphere", clear: ["tint", "ambient"] });
            });

            command("read-light", () => {
              const l = world.lighting();
              const snap = `tint=${l.tint ?? "none"} ambient=${l.ambient} atmo_tint=${l.atmosphere_tint ?? "none"} atmo_ambient=${l.atmosphere_ambient ?? "none"}`;
              op({ op: "set_variable", variable: "camp:light_snapshot", value: snap });
            });

            on("clock.periodic", () => {
              const cal = slice("calendar");
              if (cal.has_calendar && cal.year === 400 && cal.hour === 19 && typeof cal.formatted === "string") {
                op({ op: "set_variable", variable: "camp:cal_checked", value: "ok" });
                op({ op: "set_atmosphere", tint: "#2a3058", ambient: 0.45 });
              }
            });
            """));

        return (campDir, rulesDir);
    }

    private static (string CampDir, string RulesDir) WriteRoamingAndAnchorFixture(TempModules scratch)
    {
        WriteArtModule(scratch);
        string rulesDir = WriteModule(
            scratch,
            "rules",
            """
            { "format": 1, "id": "rules", "title": "Rules", "version": "1.0.0", "kind": "ruleset", "requires": [], "provenance": "Test." }
            """,
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "scout", "name": "Scout", "levels": [{ "xp": 0, "hp": "15" }] },
              {
                "type": "calendar", "id": "world_cal",
                "minutes_per_hour": 60, "hours_per_day": 24, "days_per_month": 30,
                "months": ["Firstmoon", "Secondmoon"],
                "periodic_tick_minutes": 60,
                "start": { "year": 400, "month": 1, "day": 1, "hour": 8, "minute": 0 }
              }
            ]
            """));

        string campDir = WriteModule(
            scratch,
            "camp",
            """
            {
              "format": 1, "id": "camp", "title": "Camp", "version": "1.0.0", "kind": "campaign",
              "requires": [{ "id": "rules", "version": "^1.0.0" }, { "id": "art", "version": "^1.0.0" }],
              "provenance": "Test.",
              "scripts": {
                "files": ["scripts/roam_anchor.ts"],
                "state": { "anchor_area": "", "anchor_x": 0, "anchor_y": 0, "anchor_facing": "north", "scout_idx": 0 }
              }
            }
            """,
            ("camp.json", """
            [
              { "type": "variable", "id": "roaming_turns", "value_type": "number", "initial": 0 },
              { "type": "variable", "id": "roaming_trace", "value_type": "text", "initial": "''" },
              { "type": "character", "id": "hero", "name": "Hero", "race": "rules:human", "stats": { "str": "10" }, "vitals": { "tracks": { "hp": { "current": 15, "max": 15 } } }, "progression": { "levels": [{ "class": "rules:scout", "gain": 15 }] } },
              { "type": "character", "id": "courier", "name": "Courier", "vitals": { "tracks": { "hp": "10" } } },
              {
                "type": "party", "id": "scout", "name": "Courier Patrol",
                "members": [{ "character": "courier", "count": 1 }],
                "sprite": "art:scout_fig",
                "route": [
                  { "area": "hall", "at": [3, 0] },
                  { "area": "vault", "at": [0, 0] },
                  { "area": "vault", "at": [2, 0] }
                ]
              },
              {
                "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+--+--+--+", "|           |", "+--+--+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "area", "id": "vault", "name": "Vault",
                "map": ["+--+--+--+", "|        |", "+--+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              { "type": "campaign", "id": "main", "name": "Main", "start": { "area": "hall", "entry": "start" }, "party": { "min": 1, "max": 1 }, "starting_party": ["hero"] }
            ]
            """),
            ("scripts/roam_anchor.ts", """
            const stops: Array<{ area: "camp:hall" | "camp:vault"; at: [number, number] }> = [
              { area: "camp:hall", at: [3, 0] },
              { area: "camp:vault", at: [0, 0] },
              { area: "camp:vault", at: [2, 0] },
              { area: "camp:hall", at: [1, 0] }
            ];

            command("mark-anchor", () => {
              const board = slice("board");
              set("anchor_area", board.area);
              set("anchor_x", board.party.x);
              set("anchor_y", board.party.y);
              set("anchor_facing", board.party.facing);
              say(`Anchor set at ${board.area}@${board.party.x},${board.party.y}:${board.party.facing}`);
            });

            command("enter-vault", () => {
              op({ op: "apply", do: { op: "teleport_party", area: "camp:vault", at: [0, 0], facing: "east" } });
            });

            command("recall-anchor", (_, state) => {
              op({
                op: "apply",
                do: {
                  op: "teleport_party",
                  area: state.anchor_area,
                  at: [state.anchor_x, state.anchor_y],
                  facing: state.anchor_facing as "north" | "east" | "south" | "west"
                }
              });
            });

            hook("roaming.turn", {
              when: (q) => q.party === "camp.scout",
              run: (_q, state) => {
                const step = roll(2);
                const nextIdx = (state.scout_idx + step) % stops.length;
                set("scout_idx", nextIdx);
                const dest = stops[nextIdx]!;
                op({ op: "set_position", party: "camp.scout", position: { area: dest.area, at: dest.at } });
                const turns = Number(read("vars.roaming_turns")) + 1;
                const trace = `${String(read("vars.roaming_trace"))}${turns}:${dest.area}@${dest.at[0]},${dest.at[1]};`;
                op({ op: "set_variable", variable: "camp:roaming_turns", value: turns });
                op({ op: "set_variable", variable: "camp:roaming_trace", value: trace });
                return true as const;
              }
            });

            command("report", () => {
              const board = slice("board");
              const cal = slice("calendar");
              const scout = party("camp.scout").position!;
              const turns = read("vars.roaming_turns");
              const trace = read("vars.roaming_trace");
              say(`ROAM_REPORT party=${board.area}@${board.party.x},${board.party.y}:${board.party.facing} scout=${scout.area}@${scout.x},${scout.y} hour=${cal.hour} roaming_turns=${turns} trace=${trace}`);
            });
            """));

        return (campDir, rulesDir);
    }

    private static (string CampDir, string RulesDir) WriteNpcAndShopParityFixture(TempModules scratch)
    {
        WriteArtModule(scratch);
        string rulesDir = WriteModule(
            scratch,
            "rules",
            """
            { "format": 1, "id": "rules", "title": "Rules", "version": "1.0.0", "kind": "ruleset", "requires": [], "provenance": "Test." }
            """,
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "rogue", "name": "Rogue", "levels": [{ "xp": 0, "hp": "16" }] },
              { "type": "item", "id": "charm", "name": "Silver Charm", "kind": "treasure", "cost": 20, "currency": "gp", "weight": 1 }
            ]
            """));

        string campDir = WriteModule(
            scratch,
            "camp",
            """
            {
              "format": 1, "id": "camp", "title": "Camp", "version": "1.0.0", "kind": "campaign",
              "requires": [{ "id": "rules", "version": "^1.0.0" }, { "id": "art", "version": "^1.0.0" }],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/npc_shop.ts"] }
            }
            """,
            ("camp.json", """
            [
              { "type": "character", "id": "hero", "name": "Hero", "race": "rules:human", "stats": { "str": "12" }, "vitals": { "tracks": { "hp": { "current": 16, "max": 16 } } }, "progression": { "levels": [{ "class": "rules:rogue", "gain": 16 }] }, "belongings": { "balances": { "gp": 100 } } },
              { "type": "event", "id": "broker_talk", "kind": "ask", "speaker": "Umbrian Broker", "speaker_id": "umbrian_broker", "text": "Speak your word.", "scripted": true },
              {
                "type": "action_table", "id": "broker_ops", "name": "Broker Ops",
                "entries": [
                  { "opcode": "guild_report" },
                  { "opcode": "unsupported_op" }
                ]
              },
              { "type": "event", "id": "broker_table", "kind": "action_table", "table": "broker_ops" },
              {
                "type": "event", "id": "broker_shop", "kind": "shop",
                "text": "Broker's Stock",
                "items": [{ "item": "rules:charm" }]
              },
              { "type": "area", "id": "plaza", "name": "Plaza", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              { "type": "campaign", "id": "main", "name": "Main", "start": { "area": "plaza", "entry": "start" }, "party": { "min": 1, "max": 1 }, "starting_party": ["hero"] }
            ]
            """),
            ("scripts/npc_shop.ts", """
            command("talk-broker", () => { op({ op: "run_event", event: "camp:broker_talk" }); });
            command("run-table", () => { op({ op: "run_event", event: "camp:broker_table" }); });
            command("open-market", () => { op({ op: "run_event", event: "camp:broker_shop" }); });

            hook("dialogue.input", {
              when: (q) => q.normalized_input === "status" || q.normalized_input === "rumor",
              run: (q) => {
                if (q.normalized_input === "status") {
                  return {
                    handled: true,
                    lines: [`Broker attitude is now ${q.attitude}.`]
                  };
                }
                const leaderId = party().leader!.id;
                const insight = roll(20);
                const high = insight >= 11;
                const delta = high ? 5 : 2;
                const branch = high ? "high" : "low";
                op({ op: "map_set", scope: "faction:umbrian", map: "rep", key: "courtesy", value: 15 });
                op({ op: "bit_set", scope: `character:${leaderId}`, bitset: "met_guild", index: 3, value: true });
                return {
                  handled: true,
                  attitude_delta: delta,
                  lines: [`The Umbrian guild remembers thy courtesy (branch=${branch}, delta=${delta}).`],
                  persistent: { heard_rumor: true, insight_roll: insight, roll_branch: branch }
                };
              }
            });

            hook("action_table.opcode", (q) => {
              if (q.opcode === "guild_report") {
                const leaderId = party().leader!.id;
                const rep = map_get("faction:umbrian", "rep", "courtesy");
                const bit = bit_test(`character:${leaderId}`, "met_guild", 3);
                const dlg = slice("dialogue");
                const mem = dlg.speakers["umbrian_broker"] ?? dlg.speakers["camp.umbrian_broker"];
                const att = mem ? mem.attitude : -1;
                return { handled: true, lines: [`Custom opcode ran (rep=${rep}, bit=${bit}, attitude=${att})`] };
              }
              return { handled: true, lines: [`Unsupported opcode: ${q.opcode}`], stop: true };
            });

            hook("shop.stock", (q) => {
              if (q.shop !== "camp:broker_shop") return null;
              return {
                greeting: "Fine wares for guild friends.",
                stock: [{ item: "rules:charm", count: 1, remaining: 2 }]
              };
            });

            hook("shop.transaction", (q) => {
              if (q.shop !== "camp:broker_shop") return null;
              if (q.action === "negotiate") {
                return { handled: true, allow: true, markup: 0.8, message: "Discount granted!" };
              }
              if (q.action === "pilfer") {
                return { allow: true, succeeded: true, message: "Pilfered smoothly!" };
              }
              return null;
            });
            """));

        return (campDir, rulesDir);
    }

    private static string WriteModule(TempModules scratch, string id, string manifestJson, params (string RelPath, string Content)[] files)
    {
        string dir = Path.Combine(scratch.Root, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "module.json"), manifestJson);
        foreach ((string relPath, string content) in files)
        {
            string full = Path.Combine(dir, relPath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        return dir;
    }

    private static ModuleSet LoadCompiled(TempModules scratch, string entryDir, params string[] extraDirs)
    {
        foreach (string dir in extraDirs.Append(entryDir))
        {
            (int code, string output) = CampaignTests.Run(scratch, "module", "validate", dir, "--modules", scratch.Root);
            Assert.True(code == 0, output);
        }

        ModuleSet set = ModuleLoader.Load(entryDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        return set;
    }

    private static string Describe(IEnumerable<PlayFact> facts) =>
        string.Join("\n", facts.Select(f => f.Describe()).Where(s => !string.IsNullOrWhiteSpace(s)));
}
