using System.Text;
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
/// - #12326: Dynamic combat launch options (surprise, defer_loot, on_win/on_flee/on_lose/on_draw, tag) across saves
///   and enriched combat.ended metadata (encounter_name, tag, enemy_ids, defeated_enemy_ids, fled_side).
/// - #12331: CharacterFieldSpell power bounds, context-only field spells in FieldSpellsOf, and scriptable
///   combat ops (switch_side, transform, time_stop) invoked from spell.combat_cast.
/// - #12332: Per-area set_atmosphere tint/ambient overrides persisted across saves without colliding with
///   spell-cast set_lighting, plus strongly-typed slice("calendar") reads during clock.periodic.
/// - #12325: End-to-end verification of keyword dialogue.input + SpeakerMemory, action_table + action_table.opcode
///   dispatch &amp; unhandled-opcode handling, scoped faction/character maps &amp; attitudes across saves, and dynamic
///   shop.stock / shop.transaction (negotiate + pilfer).
/// </summary>
public sealed class WizardryParityPrimitivesTests
{
    private static readonly ITalesRandom Random = DeterministicRandom.Shared;

    [Fact]
    public void DynamicCombatOptions_SurpriseDeferLootOutcomesAndEnrichedCombatEnded_SurviveMidCombatSaveLoad()
    {
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WriteDynamicCombatFixture(scratch);
        ModuleSet set = LoadCompiled(scratch, campDir, rulesDir);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42))
        {
            DefaultCombatControl = CombatControlMode.Manual,
        };
        runner.Begin(Random);

        // 1. Launch dynamic combat via script `start_combat` with surprise, defer_loot, on_win, and tag.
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
        string enemyIdBeforeEnd = enemy.Id;

        // Strike the enemy to finish the fight via typed combat command.
        CombatActionChoice strikeChoice = Assert.Single(obs.PendingDecision!.Actions, a => a.Name == "Strike");
        CampaignCombatCommandResult strikeRes = resumed.Fights.SubmitCombat(
            new CombatCommand.UseAction(obs.ActiveActorId!, strikeChoice.Id, [enemy.Id], null),
            Random);
        Assert.True(strikeRes.Accepted, strikeRes.Reason ?? "strike refused");
        Assert.Null(resumed.State.PendingCombat);

        // on_win event ran!
        string finishText = Describe(strikeRes.Facts);
        Assert.Contains("Victory banner raised!", finishText, StringComparison.Ordinal);

        // defer_loot deferred the enemy's loot_table into State.PendingLootTables instead of immediate award!
        Assert.NotEmpty(resumed.State.PendingLootTables);

        // combat.ended received all enriched metadata fields!
        Assert.Equal(Value.Of("Forest Ambush"), resumed.State.Variables["last_enc_name"]);
        Assert.Equal(Value.Of("forest_ambush"), resumed.State.Variables["last_tag"]);
        Assert.Equal(Value.Of("win"), resumed.State.Variables["last_outcome"]);
        Assert.Equal(Value.Of(enemyIdBeforeEnd), resumed.State.Variables["last_enemy_id"]);
        Assert.Equal(Value.Of(enemyIdBeforeEnd), resumed.State.Variables["last_defeated_id"]);
        Assert.Equal(Value.Of(-1m), resumed.State.Variables["last_fled_side"]);

        // 2. Also verify wandering.select_encounter returning dynamic options + flee outcome (fled_side == 0, on_flee).
        List<PlayFact> moveFacts = resumed.Execute("east", Random);
        Assert.DoesNotContain(moveFacts, f => f is RefusedFact);
        Assert.NotNull(resumed.State.PendingCombat);
        Assert.Equal("wandering_patrol", resumed.State.PendingCombat!.Options?.Tag);
        Assert.Equal("camp:flee_banner", resumed.State.PendingCombat.Options?.OnFlee);

        CombatObservation fleeObs = resumed.Fights.ObserveCombat(Random)!;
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
    }

    [Fact]
    public void SpellPowerBoundsOnFieldHandle_ContextOnlyFieldSpell_AndScriptableCombatOps_WorkEndToEnd()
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

        // 1. Context-only field spell (contexts: ["field"], NO "field" JSON block) appears in FieldSpellsOf with target "none" and power bounds!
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

        // 2. Combat spell handled by spell.combat_cast invokes switch_side, transform, and time_stop!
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
    public void SetAtmosphereTintAndAmbient_DoNotCollideWithSetLighting_PersistAcrossSaves_AndCalendarSliceIsTyped()
    {
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WriteAtmosphereAndCalendarFixture(scratch);
        ModuleSet set = LoadCompiled(scratch, campDir, rulesDir);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 5));
        runner.Begin(Random);

        // Baseline: authored area lighting has ambient 0.9 and no tint.
        AreaLighting baseline = runner.Lighting.EvaluateLighting();
        Assert.Equal(0.9f, baseline.Ambient, 3);
        Assert.Null(baseline.Tint);

        // Advance time to trigger clock.periodic -> TS handler reads typed slice("calendar") and calls set_atmosphere(tint, ambient)!
        runner.Execute("pass-hour", Random);
        Assert.Equal(Value.Of("ok"), runner.State.Variables["cal_checked"]);

        AreaLighting dusk = runner.Lighting.EvaluateLighting();
        Assert.True(dusk.HasLighting);
        Assert.Equal("#2a3058", dusk.Tint);
        Assert.Equal(0.45f, dusk.Ambient, 3);

        // Spell-cast set_lighting overrides lighting while active without destroying set_atmosphere underneath!
        runner.Execute("cast-darkness", Random);
        AreaLighting darkSpell = runner.Lighting.EvaluateLighting();
        Assert.Equal("#050510", darkSpell.Tint);
        Assert.Equal(0.05f, darkSpell.Ambient, 3);

        // Clearing set_lighting restores set_atmosphere's tint & ambient underneath!
        runner.Execute("clear-darkness", Random);
        AreaLighting afterSpell = runner.Lighting.EvaluateLighting();
        Assert.Equal("#2a3058", afterSpell.Tint);
        Assert.Equal(0.45f, afterSpell.Ambient, 3);

        // Save and reload -> set_atmosphere tint & ambient survive!
        byte[] saved = Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set));
        List<ModuleDiagnostic> problems = [];
        CampaignState? reloadedState = SaveFile.Read(saved, "atmo.json", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(reloadedState);
        CampaignRunner reloaded = new(rules, reloadedState!);
        AreaLighting afterReload = reloaded.Lighting.EvaluateLighting();
        Assert.Equal("#2a3058", afterReload.Tint);
        Assert.Equal(0.45f, afterReload.Ambient, 3);

        // Clearing just tint/ambient via set_atmosphere({ clear: ["tint", "ambient"] }) reverts to authored lighting!
        reloaded.Execute("clear-atmo-light", Random);
        AreaLighting restored = reloaded.Lighting.EvaluateLighting();
        Assert.Equal(0.9f, restored.Ambient, 3);
        Assert.Null(restored.Tint);
    }

    [Fact]
    public void NpcDialogueActionTableScopedMapsAndDynamicShop_WorkTogetherEndToEnd()
    {
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WriteNpcAndShopParityFixture(scratch);
        ModuleSet set = LoadCompiled(scratch, campDir, rulesDir);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 11));
        runner.Begin(Random);

        // 1. Keyword dialogue via dialogue.input updates SpeakerMemory, faction:<id> map, and character:<id> bitset!
        runner.Execute("talk-broker", Random);
        List<PlayFact> reply = runner.Execute("ask rumor", Random);
        Assert.Contains("The Umbrian guild remembers thy courtesy.", Describe(reply), StringComparison.Ordinal);

        // Persist across save/load: faction map, character bitset, and speaker attitude all survive!
        byte[] saved = Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set));
        List<ModuleDiagnostic> problems = [];
        CampaignState? reloadedState = SaveFile.Read(saved, "npc_shop.json", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(reloadedState);
        CampaignRunner reloaded = new(rules, reloadedState!);

        // Leave dialogue, run action_table -> custom opcode runs with saved faction/character state and unhandled opcode reports cleanly!
        reloaded.Execute("leave", Random);
        List<PlayFact> tableFacts = reloaded.Execute("run-table", Random);
        string tableText = Describe(tableFacts);
        Assert.Contains("Custom opcode ran (rep=15, bit=true)", tableText, StringComparison.Ordinal);
        Assert.Contains("unsupported_op", tableText, StringComparison.Ordinal);

        // 2. Dynamic shop via shop.stock & shop.transaction (negotiate + pilfer)!
        List<PlayFact> openShop = reloaded.Execute("open-market", Random);
        Assert.Contains("Fine wares for guild friends.", Describe(openShop), StringComparison.Ordinal);

        List<PlayFact> negotiate = reloaded.Execute("negotiate 1", Random);
        Assert.Contains("Discount granted", Describe(negotiate), StringComparison.Ordinal);

        List<PlayFact> pilfer = reloaded.Execute("pilfer 1", Random);
        Assert.Contains("Pilfered smoothly", Describe(pilfer), StringComparison.Ordinal);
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
              { "type": "asset", "id": "pic", "media": "image", "file": "pic.png" }
            ]
            """));
        File.WriteAllBytes(Path.Combine(dir, "pic.png"), TestFiles.SolidPng(8, 8, 120, 120, 120));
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
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "30" }] },
              { "type": "item", "id": "pelt", "name": "Wolf Pelt", "kind": "treasure", "cost": 15, "currency": "gp", "weight": 1 },
              { "type": "loot-table", "id": "wolf_loot", "name": "Wolf Loot", "entries": [{ "item": "pelt", "weight": 1 }] },
              { "type": "action", "id": "strike", "name": "Strike", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "track": "hp", "to": "target", "amount": "50" }] },
              { "type": "action", "id": "flee", "name": "Flee", "cost": { "action": 1 }, "target": "self", "always": [{ "op": "flee" }] },
              { "type": "combat", "id": "std", "name": "Combat", "track": "hp", "initiative": "10", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "defeated": "self.hp <= 0", "dead": "never", "round_seconds": 6, "round_limit": 10, "budget": [{ "id": "action", "per_turn": 1 }] },
              { "type": "character", "id": "wolf", "name": "Timber Wolf", "stats": { "str": 8 }, "vitals": { "tracks": { "hp": 10 } }, "combat": { "actions": [{ "action": "strike" }], "xp": 25, "loot_table": "wolf_loot" } }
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
                groups: [{ character: "rules:wolf", count: 1 }]
              });
            });

            hook("wandering.select_encounter", () => ({
              name: "Road Patrol",
              surprise: "enemies",
              on_flee: "camp:flee_banner",
              tag: "wandering_patrol",
              groups: [{ character: "rules:wolf", count: 1 }]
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
                "cost": { "mp": "spell.power" },
                "description": "Context-only field spell with variable power."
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
              { "type": "character", "id": "sage", "name": "Sage", "race": "rules:human", "stats": { "int": "18" }, "vitals": { "tracks": { "hp": { "current": 20, "max": 20 }, "mp": { "current": 20, "max": 20 } } }, "progression": { "levels": [{ "class": "rules:mage", "gain": 20 }] }, "spells": { "known": ["rules:detect_aura", "rules:chaos_weave"] }, "combat": { "actions": [{ "action": "rules:bonk" }] } },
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

            hook("dialogue.input", (q) => {
              if (q.normalized_input !== "rumor") return null;
              const leaderId = party().leader!.id;
              op({ op: "map_set", scope: "faction:umbrian", map: "rep", key: "courtesy", value: 15 });
              op({ op: "bit_set", scope: `character:${leaderId}`, bitset: "met_guild", index: 3, value: true });
              return {
                handled: true,
                attitude_delta: 5,
                lines: ["The Umbrian guild remembers thy courtesy."],
                persistent: { heard_rumor: true }
              };
            });

            hook("action_table.opcode", (q) => {
              if (q.opcode === "guild_report") {
                const leaderId = party().leader!.id;
                const rep = map_get("faction:umbrian", "rep", "courtesy");
                const bit = bit_test(`character:${leaderId}`, "met_guild", 3);
                return { handled: true, lines: [`Custom opcode ran (rep=${rep}, bit=${bit})`] };
              }
              return { handled: true, lines: [`Unsupported opcode: ${q.opcode}`], stop: true };
            });

            hook("shop.stock", (q) => {
              if (q.shop !== "camp:broker_shop") return null;
              return {
                greeting: "Fine wares for guild friends.",
                stock: [{ item: "rules:charm", count: 1, remaining: 2, price: 20 }]
              };
            });

            hook("shop.transaction", (q) => {
              if (q.shop !== "camp:broker_shop") return null;
              if (q.action === "negotiate") {
                return { handled: true, allow: true, markup: 0.8, message: "Discount granted!" };
              }
              if (q.action === "pilfer") {
                return { handled: true, allow: true, succeeded: true, message: "Pilfered smoothly!" };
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
