using System.Text;
using RustyTales.Cli;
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
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Focused tests for #12003 (variable per-cast spell power in field and combat,
/// power-scaled track/pool costs, success/fizzle/backfire, named per-character
/// resource pools, spell learn/forget ops, multi-context casting hooks,
/// save/load persistence, and schema/typings).
/// </summary>
public sealed class VariableSpellPowerAndPoolsTests
{
    [Fact]
    public void VariablePower_ResourcePools_SpellLearning_And_MultiContextHooks_WorkEndToEnd()
    {
        using TempModules scratch = new();
        WriteMagicFixture(scratch);
        string rulesDir = Path.Combine(scratch.Root, "mag-rules");
        string campDir = Path.Combine(scratch.Root, "mag-camp");

        foreach (string dir in new[] { rulesDir, campDir })
        {
            using StringWriter sw = new();
            Assert.True(TalesCli.Run(["module", "validate", dir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        // Verify generated tales.d.ts and tales schema document all new surfaces:
        string dts = File.ReadAllText(Path.Combine(campDir, "scripts", "out", "tales.d.ts"));
        Assert.Contains("\"spell.cast_context\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"spell.combat_cast\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"cast_spell\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"learn_spell\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"forget_spell\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"set_pool\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"restore_pools\"", dts, StringComparison.Ordinal);
        Assert.Contains("pool_get", dts, StringComparison.Ordinal);
        Assert.Contains("pools_of", dts, StringComparison.Ordinal);
        Assert.Contains("readonly pools: Readonly<Record<string, CharacterGauge>>", dts, StringComparison.Ordinal);

        using (StringWriter spellSchema = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "spell"], spellSchema, RepoRoot, TalesDomains.Default));
            string txt = spellSchema.ToString();
            Assert.Contains("pool_costs", txt, StringComparison.Ordinal);
            Assert.Contains("contexts", txt, StringComparison.Ordinal);
            Assert.Contains("backfire_operations", txt, StringComparison.Ordinal);
        }

        using (StringWriter exprSchema = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "expressions"], exprSchema, RepoRoot, TalesDomains.Default));
            string txt = exprSchema.ToString();
            Assert.Contains("pool_current", txt, StringComparison.Ordinal);
            Assert.Contains("pool_max", txt, StringComparison.Ordinal);
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42));
        runner.Begin(DeterministicRandom.Shared);

        Character lyra = runner.State.Party[0];
        // Lyra starts at level 4 -> max power = min(7, 4 + 2) = 6; fire pool = 40/40, stamina = 30/30, hp = 20/40.
        Assert.Equal(40m, lyra.Pools["fire"].Current);
        Assert.Equal(40m, lyra.Pools["fire"].Max);
        Assert.Equal(20m, lyra.Tracks["hp"].Current);

        // 1) Variable-power field cast at power 3: spends 6 fire pool + 3 stamina, heals 3 * 3 = 9 HP (20 -> 29):
        IReadOnlyList<PlayFact> cast3 = runner.Execute("cast 1 flame_mend 1 --power 3", DeterministicRandom.Shared);
        Assert.DoesNotContain(cast3, f => f is RefusedFact);
        Assert.Equal(34m, lyra.Pools["fire"].Current);
        Assert.Equal(27m, lyra.Tracks["stamina"].Current);
        Assert.Equal(29m, lyra.Tracks["hp"].Current);

        // 2) Variable-power fizzle at power 5 (success is "spell.power <= 4"): spends 10 fire + 5 stamina, heals 0:
        IReadOnlyList<PlayFact> cast5 = runner.Execute("cast 1 flame_mend 1 --power 5", DeterministicRandom.Shared);
        Assert.DoesNotContain(cast5, f => f is RefusedFact);
        Assert.Contains(cast5, f => f is TextFact t && t.Text.Contains("fizzles", StringComparison.Ordinal));
        Assert.Equal(24m, lyra.Pools["fire"].Current);
        Assert.Equal(22m, lyra.Tracks["stamina"].Current);
        Assert.Equal(29m, lyra.Tracks["hp"].Current);

        // 3) Variable-power backfire at power 6 (backfire is "spell.power >= 6"): spends 12 fire + 6 stamina, deals 6 HP backfire damage (29 -> 23):
        IReadOnlyList<PlayFact> cast6 = runner.Execute("cast 1 flame_mend 1 --power 6", DeterministicRandom.Shared);
        Assert.DoesNotContain(cast6, f => f is RefusedFact);
        Assert.Contains(cast6, f => f is TextFact t && t.Text.Contains("backfires", StringComparison.Ordinal));
        Assert.Equal(12m, lyra.Pools["fire"].Current);
        Assert.Equal(16m, lyra.Tracks["stamina"].Current);
        Assert.Equal(23m, lyra.Tracks["hp"].Current);

        // 4) Requesting power 7 exceeds max_power (6) -> refused with zero resource deduction:
        IReadOnlyList<PlayFact> cast7 = runner.Execute("cast 1 flame_mend 1 --power 7", DeterministicRandom.Shared);
        Assert.Contains(cast7, f => f is RefusedFact);
        Assert.Equal(12m, lyra.Pools["fire"].Current);

        // 5) Same spell ID (`arcane_eye`) across distinct contexts ("field", "character", "npc", "treasure") via spell.cast_context:
        IReadOnlyList<PlayFact> ctxFacts = runner.Execute("test-contexts", DeterministicRandom.Shared);
        string ctxOut = string.Join("\n", ctxFacts.Select(f => f.Describe()));
        Assert.Contains("ctx=field|p=2", ctxOut, StringComparison.Ordinal);
        Assert.Contains("ctx=character|p=3", ctxOut, StringComparison.Ordinal);
        Assert.Contains("ctx=npc|p=1", ctxOut, StringComparison.Ordinal);
        Assert.Contains("ctx=treasure|p=4", ctxOut, StringComparison.Ordinal);

        // 6) Dynamic magic progression: level up advances fire/water pools + pending school picks, learn_spell teaches new spell, survives save/load!
        runner.Execute("restore-and-grow", DeterministicRandom.Shared);
        Assert.Equal(50m, lyra.Pools["fire"].Max);
        Assert.Equal(50m, lyra.Pools["fire"].Current);
        Assert.Equal(20m, lyra.Pools["water"].Max);
        Assert.Equal(2m, lyra.Maps["pending_picks"]["fire"]);
        Assert.Contains(lyra.Spells, s => s.Id == "flame_bolt");

        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadProblems = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "mag-save.json", set, loadProblems);
        Assert.True(loaded is not null, string.Join(Environment.NewLine, loadProblems));
        CampaignRunner reloaded = new(rules, loaded!);
        Character reloadedLyra = reloaded.State.Party[0];
        Assert.Equal(50m, reloadedLyra.Pools["fire"].Current);
        Assert.Equal(50m, reloadedLyra.Pools["fire"].Max);
        Assert.Equal(20m, reloadedLyra.Pools["water"].Current);
        Assert.Equal(2m, reloadedLyra.Maps["pending_picks"]["fire"]);
        Assert.Contains(reloadedLyra.Spells, s => s.Id == "flame_bolt");

        // 7) Variable-power COMBAT casting: start combat with goblin (hp=30), cast flame_bolt at --power 4 ->
        //    spends 2*4 = 8 fire pool, deals 4 * 5 = 20 damage to goblin (30 -> 10), then persists deducted pool after combat!
        reloaded.Execute("start-fight", DeterministicRandom.Shared);
        CombatObservation? obs = reloaded.Fights.ObserveCombat(DeterministicRandom.Shared);
        Assert.NotNull(obs);
        string actorId = obs!.ActiveActorId!;
        CombatActionChoice boltChoice = obs.PendingDecision!.Actions.Single(a => a.SpellId == "mag-rules:flame_bolt");
        CombatTargetChoice goblinTarget = boltChoice.Targets.Single();

        CampaignCombatCommandResult boltRes = reloaded.Fights.SubmitCombat(
            new CombatCommand.UseAction(actorId, boltChoice.Id, [goblinTarget.Id], null, Power: 4),
            DeterministicRandom.Shared);
        Assert.True(boltRes.Accepted, boltRes.Reason ?? "combat action refused");
        // Goblin took 20 damage (30 -> 10):
        CombatantObservation goblinAfter = boltRes.Observation.Combatants.Single(c => c.Id == goblinTarget.Id);
        Assert.Equal(10m, goblinAfter.Tracks["hp"]);

        // Cast again at --power 2 -> 2 * 5 = 10 damage -> defeats goblin, ends combat, syncs pool (50 - 8 - 4 = 38) back to character!
        CombatObservation? obs2 = reloaded.Fights.ObserveCombat(DeterministicRandom.Shared);
        Assert.NotNull(obs2);
        CombatActionChoice boltChoice2 = obs2!.PendingDecision!.Actions.Single(a => a.SpellId == "mag-rules:flame_bolt");
        CampaignCombatCommandResult boltRes2 = reloaded.Fights.SubmitCombat(
            new CombatCommand.UseAction(obs2.ActiveActorId!, boltChoice2.Id, [goblinTarget.Id], null, Power: 2),
            DeterministicRandom.Shared);
        Assert.True(boltRes2.Accepted, boltRes2.Reason ?? "second combat action refused");
        Assert.Equal(CombatPhase.Ended, boltRes2.Observation.Phase);
        Assert.Equal(38m, reloaded.State.Party[0].Pools["fire"].Current);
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

    private static void WriteMagicFixture(TempModules scratch)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        string rules = Path.Combine(scratch.Root, "mag-rules");
        Directory.CreateDirectory(rules);
        File.WriteAllText(Path.Combine(rules, "module.json"), """
        {
          "format": 1,
          "id": "mag-rules",
          "title": "Magic Rules",
          "kind": "ruleset",
          "version": "1.0.0",
          "requires": [],
          "provenance": "Test."
        }
        """);

        File.WriteAllText(Path.Combine(rules, "rules.json"), """
        [
          { "type": "attribute", "id": "int", "name": "Intelligence", "min": 3, "max": 20, "default": 12 },
          { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true, "min": 0 },
          { "type": "track", "id": "stamina", "name": "Stamina", "max": "30", "min": 0 },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "race", "id": "elf", "name": "Elf" },
          {
            "type": "action",
            "id": "spell_blast",
            "name": "Spell Blast",
            "parameters": ["damage"],
            "cost": { "action": 1 },
            "target": "enemy",
            "always": [
              { "op": "damage", "track": "hp", "to": "target", "amount": "use.damage" }
            ]
          },
          {
            "type": "action",
            "id": "poke",
            "name": "Poke",
            "cost": { "action": 1 },
            "target": "enemy",
            "always": [
              { "op": "damage", "track": "hp", "to": "target", "amount": "1" }
            ]
          },
          {
            "type": "spell",
            "id": "flame_mend",
            "name": "Flame Mend",
            "school": "fire",
            "tier": 1,
            "lists": { "mage": 1 },
            "range": "Touch",
            "duration": "Instant",
            "area": "One ally",
            "casting_time": "1 action",
            "power": {
              "min": 1,
              "max": "min(7, self.level + 2)",
              "default": 1,
              "success": "spell.power <= 4",
              "backfire": "spell.power >= 6",
              "backfire_operations": [
                { "op": "damage", "track": "hp", "amount": "spell.power" }
              ]
            },
            "cost": { "stamina": "spell.power" },
            "pool_costs": { "fire": "2 * spell.power" },
            "field": {
              "target": "ally",
              "operations": [
                { "op": "heal", "track": "hp", "amount": "spell.power * 3" }
              ]
            },
            "description": "Variable-power flame healing with fizzle and backfire thresholds."
          },
          {
            "type": "spell",
            "id": "flame_bolt",
            "name": "Flame Bolt",
            "school": "fire",
            "tier": 1,
            "lists": { "mage": 1 },
            "range": "Medium",
            "duration": "Instant",
            "area": "One foe",
            "casting_time": "1 action",
            "power": {
              "min": 1,
              "max": "min(7, self.level + 2)",
              "default": 1
            },
            "pool_costs": { "fire": "2 * spell.power" },
            "effect": { "action": "spell_blast", "damage": "spell.power * 5" },
            "description": "Variable-power fire bolt."
          },
          {
            "type": "spell",
            "id": "arcane_eye",
            "name": "Arcane Eye",
            "school": "mental",
            "tier": 1,
            "lists": { "mage": 1 },
            "range": "Sight",
            "duration": "Instant",
            "area": "Context-dependent",
            "casting_time": "1 action",
            "contexts": ["field", "character", "npc", "treasure"],
            "power": {
              "min": 1,
              "max": "6",
              "default": 1
            },
            "description": "Same spell ID behaves differently in field, character, npc, and treasure contexts."
          },
          {
            "type": "class",
            "id": "mage",
            "name": "Mage",
            "levels": [
              { "xp": 0, "hp": "10" },
              { "xp": 100, "hp": "10" },
              { "xp": 200, "hp": "10" },
              { "xp": 300, "hp": "10" }
            ],
            "actions": [ { "action": "poke" } ]
          },
          {
            "type": "monster",
            "id": "goblin",
            "name": "Goblin",
            "tracks": { "hp": "30" },
            "actions": [ { "action": "poke" } ],
            "xp": 50
          },
          {
            "type": "combat",
            "id": "standard",
            "name": "Standard",
            "track": "hp",
            "defeated": "self.hp <= 0",
            "initiative": "self.int",
            "initiative_by": "creature",
            "initiative_order": "highest-first",
            "initiative_each": "combat",
            "round_seconds": 6,
            "budget": [ { "id": "action", "per_turn": 1 } ]
          },
          {
            "type": "character-creation",
            "id": "standard",
            "name": "Standard",
            "attributes": ["int"],
            "attribute_roll": "12",
            "starting": { "mage": { "gold": "50" } }
          }
        ]
        """);

        string camp = Path.Combine(scratch.Root, "mag-camp");
        Directory.CreateDirectory(Path.Combine(camp, "scripts"));
        File.WriteAllText(Path.Combine(camp, "module.json"), """
        {
          "format": 1,
          "id": "mag-camp",
          "title": "Magic Campaign",
          "kind": "campaign",
          "version": "1.0.0",
          "provenance": "Test.",
          "requires": [
            { "id": "mag-rules", "version": ">=1.0.0" },
            { "id": "tiny-art", "version": ">=0.1.0" }
          ],
          "scripts": {
            "files": ["scripts/magic.ts"],
            "state": {
              "events": 0
            }
          }
        }
        """);

        File.WriteAllText(Path.Combine(camp, "campaign.json"), """
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "Magic Test",
            "start": { "area": "tower", "entry": "start" },
            "party": { "min": 1, "max": 4 },
            "starting_party": ["lyra"]
          },
          {
            "type": "npc",
            "id": "lyra",
            "control": "manual",
            "character": {
              "id": "lyra",
              "name": "Lyra",
              "race": "mag-rules:elf",
              "creation": "mag-rules:standard",
              "levels": [
                { "class": "mag-rules:mage", "gain": 10 },
                { "class": "mag-rules:mage", "gain": 10 },
                { "class": "mag-rules:mage", "gain": 10 },
                { "class": "mag-rules:mage", "gain": 10 }
              ],
              "experience": 300,
              "attributes": { "int": 16 },
              "tracks": { "hp": { "current": 20, "max": 40 }, "stamina": { "current": 30, "max": 30 } },
              "pools": { "fire": { "current": 40, "max": 40 } },
              "spells": ["mag-rules:flame_mend", "mag-rules:arcane_eye"],
              "balances": { "gold": 50 },
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "encounter",
            "id": "goblin_bout",
            "name": "Goblin Bout",
            "monsters": [ { "monster": "mag-rules:goblin", "count": 1 } ]
          },
          {
            "type": "event",
            "id": "fight_goblin",
            "kind": "combat",
            "encounter": "goblin_bout",
            "combat": "mag-rules:standard"
          },
          {
            "type": "area",
            "id": "tower",
            "name": "Tower",
            "map": ["+--+", "|  |", "+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "north" } }
          }
        ]
        """);

        File.WriteAllText(Path.Combine(camp, "scripts", "magic.ts"), """
        hook("spell.cast_context", (q) => {
          if (q.spell === "mag-rules:arcane_eye") {
            say(`ctx=${q.context}|p=${q.power}|ok=${q.succeeded}`);
            return true;
          }
          return false;
        });

        command("test-contexts", () => {
          op({ op: "cast_spell", member: "mag-camp.lyra", spell: "mag-rules:arcane_eye", power: 2, context: "field" });
          op({ op: "cast_spell", member: "mag-camp.lyra", spell: "mag-rules:arcane_eye", power: 3, context: "character" });
          op({ op: "cast_spell", member: "mag-camp.lyra", spell: "mag-rules:arcane_eye", power: 1, context: "npc" });
          op({ op: "cast_spell", member: "mag-camp.lyra", spell: "mag-rules:arcane_eye", power: 4, context: "treasure" });
        });

        command("restore-and-grow", () => {
          op({ op: "set_pool", member: "mag-camp.lyra", pool: "fire", delta_max: 10 });
          op({ op: "set_pool", member: "mag-camp.lyra", pool: "water", max: 20, current: 20 });
          op({ op: "restore_pools", member: "mag-camp.lyra", pool: "fire" });
          op({ op: "map_set", scope: `character:${party().members[0]!.id}`, map: "pending_picks", key: "fire", value: 2 });
          op({ op: "learn_spell", member: "mag-camp.lyra", spell: "mag-rules:flame_bolt", bypass_checks: true });
          const p = pool_get("mag-camp.lyra", "fire");
          const all = pools_of("lyra");
          say(`fire=${p ? p.current : -1}/${p ? p.max : -1}|count=${all.length}`);
        });

        command("start-fight", () => {
          op({ op: "run_event", event: "mag-camp:fight_goblin" });
        });
        """);
    }

    [Fact]
    public void VariablePower_ReviewRegressions_CoverCombatHooksBackfireQuotesSaveAndValidation()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        string rulesDir = Path.Combine(scratch.Root, "mag2-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        {
          "format": 1,
          "id": "mag2-rules",
          "title": "Magic2 Rules",
          "kind": "ruleset",
          "version": "1.0.0",
          "requires": [],
          "provenance": "Test."
        }
        """);
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), """
        [
          { "type": "attribute", "id": "int", "name": "Intelligence", "min": 3, "max": 20, "default": 12 },
          { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true, "min": 0 },
          { "type": "track", "id": "mp", "name": "Mana", "max": "30", "min": 0 },
          { "type": "currency", "id": "gold", "name": "Gold" },
          {
            "type": "race",
            "id": "elf",
            "name": "Elf",
            "pools": { "earth": "6" },
            "starting_maps": { "school_picks": { "earth": "1" } }
          },
          {
            "type": "class",
            "id": "mage",
            "name": "Mage",
            "pools": { "fire": "self.int" },
            "starting_maps": { "school_picks": { "fire": "2" } },
            "levels": [
              { "xp": 0, "hp": "20" },
              { "xp": 100, "hp": "10" }
            ],
            "actions": [ { "action": "poke" } ]
          },
          {
            "type": "action",
            "id": "poke",
            "name": "Poke",
            "cost": { "action": 1 },
            "target": "enemy",
            "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "1" } ]
          },
          {
            "type": "action",
            "id": "bolt_action",
            "name": "Bolt",
            "parameters": ["damage"],
            "cost": { "action": 1 },
            "target": "enemy",
            "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "use.damage" } ]
          },
          {
            "type": "action",
            "id": "multi_bolt",
            "name": "Multi Bolt",
            "parameters": ["damage"],
            "cost": { "action": 1 },
            "target": "enemy",
            "max_targets": "2",
            "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "use.damage" } ]
          },
          {
            "type": "spell",
            "id": "nested_heal",
            "name": "Nested Heal",
            "school": "fire",
            "tier": 1,
            "lists": { "mage": 1 },
            "range": "Touch",
            "duration": "Instant",
            "area": "One ally",
            "casting_time": "1 action",
            "power": { "min": 1, "max": "5", "default": 1 },
            "pool_costs": { "fire": "spell.power" },
            "field": {
              "target": "ally",
              "operations": [
                {
                  "op": "if",
                  "when": "spell.power >= 3",
                  "then": [ { "op": "heal", "track": "hp", "amount": "spell.power * 4" } ],
                  "else": [ { "op": "heal", "track": "hp", "amount": "spell.power" } ]
                }
              ]
            },
            "description": "Tests nested if branch seeing spell.power."
          },
          {
            "type": "spell",
            "id": "hook_curse",
            "name": "Hook Curse",
            "school": "mental",
            "tier": 1,
            "lists": { "mage": 1 },
            "range": "Sight",
            "duration": "Instant",
            "area": "One foe",
            "casting_time": "1 action",
            "contexts": ["combat"],
            "power": { "min": 1, "max": "4", "default": 2 },
            "description": "Combat-context-only spell handled solely by spell.combat_cast."
          },
          {
            "type": "spell",
            "id": "volatile_blast",
            "name": "Volatile Blast",
            "school": "fire",
            "tier": 1,
            "lists": { "mage": 1 },
            "range": "Medium",
            "duration": "Instant",
            "area": "One foe",
            "casting_time": "1 action",
            "power": {
              "min": 1,
              "max": "5",
              "default": 4,
              "success": "spell.power <= 2",
              "backfire": "spell.power >= 3",
              "backfire_operations": [
                { "op": "damage", "track": "hp", "to": "self", "amount": "spell.power * 2" }
              ]
            },
            "pool_costs": { "fire": "spell.power * 3" },
            "effect": { "action": "bolt_action", "damage": "spell.power * 5" },
            "description": "High default power, affordable at min power, backfires at power >= 3."
          },
          {
            "type": "spell",
            "id": "chain_spark",
            "name": "Chain Spark",
            "school": "fire",
            "tier": 1,
            "lists": { "mage": 1 },
            "range": "Medium",
            "duration": "Instant",
            "area": "Up to 2 foes",
            "casting_time": "1 action",
            "power": { "min": 1, "max": "5", "default": 1 },
            "pool_costs": { "fire": "1d4 + spell.power" },
            "effect": { "action": "multi_bolt", "damage": "spell.power * 3" },
            "description": "Two-step max_targets spell with rolled pool cost."
          },
          {
            "type": "monster",
            "id": "imp",
            "name": "Imp",
            "tracks": { "hp": "40" },
            "actions": [ { "action": "poke" } ],
            "xp": 10
          },
          {
            "type": "combat",
            "id": "standard",
            "name": "Standard",
            "track": "hp",
            "defeated": "self.hp <= 0",
            "initiative": "self.int",
            "initiative_by": "creature",
            "initiative_order": "highest-first",
            "initiative_each": "combat",
            "round_seconds": 6,
            "budget": [ { "id": "action", "per_turn": 1 } ]
          },
          {
            "type": "character-creation",
            "id": "standard",
            "name": "Standard",
            "attributes": ["int"],
            "attribute_roll": "14",
            "starting": { "mage": { "gold": "10" } }
          }
        ]
        """);

        string campDir = Path.Combine(scratch.Root, "mag2-camp");
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "mag2-camp",
          "title": "Magic2 Camp",
          "kind": "campaign",
          "version": "1.0.0",
          "provenance": "Test.",
          "requires": [
            { "id": "mag2-rules", "version": ">=1.0.0" },
            { "id": "tiny-art", "version": ">=0.1.0" }
          ],
          "scripts": {
            "files": ["scripts/hooks.ts"],
            "state": { "rolls": 0 }
          }
        }
        """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "Magic2",
            "start": { "area": "hall", "entry": "start" },
            "party": { "min": 1, "max": 4 },
            "starting_party": ["vera"]
          },
          {
            "type": "npc",
            "id": "vera",
            "control": "manual",
            "character": {
              "id": "vera",
              "name": "Vera",
              "race": "mag2-rules:elf",
              "creation": "mag2-rules:standard",
              "levels": [ { "class": "mag2-rules:mage", "gain": 20 }, { "class": "mag2-rules:mage", "gain": 10 } ],
              "experience": 100,
              "attributes": { "int": 16 },
              "tracks": { "hp": { "current": 15, "max": 30 }, "mp": { "current": 30, "max": 30 } },
              "pools": { "fire": { "current": 10, "max": 20 } },
              "spells": ["mag2-rules:nested_heal", "mag2-rules:hook_curse", "mag2-rules:volatile_blast", "mag2-rules:chain_spark"],
              "balances": { "gold": 10 },
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "encounter",
            "id": "two_imps",
            "name": "Two Imps",
            "monsters": [ { "monster": "mag2-rules:imp", "count": 2 } ]
          },
          {
            "type": "event",
            "id": "fight_imps",
            "kind": "combat",
            "encounter": "two_imps",
            "combat": "mag2-rules:standard"
          },
          {
            "type": "area",
            "id": "hall",
            "name": "Hall",
            "map": ["+--+", "|  |", "+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "north" } }
          }
        ]
        """);
        File.WriteAllText(Path.Combine(campDir, "scripts", "hooks.ts"), """
        hook("spell.combat_cast", {
          when: (q) => q.spell === "mag2-rules:hook_curse",
          run: (q) => {
            const extra = roll(4);
            const dmg = q.power * 3 + extra;
            op({ op: "apply", creature: q.targets[0], do: { op: "damage", track: "mag2-rules:hp", amount: String(dmg) } });
            op({ op: "set_pool", member: "mag2-camp.vera", pool: "fire", current: 20, max: 20 });
            say(`curse_hit=${dmg}|p=${q.power}|r=${extra}`);
            return true as const;
          }
        });

        command("start-imps", () => {
          op({ op: "run_event", event: "mag2-camp:fight_imps" });
        });
        """);

        foreach (string dir in new[] { rulesDir, campDir })
        {
            using StringWriter sw = new();
            Assert.True(TalesCli.Run(["module", "validate", dir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;

        // R12003-2: Character creation initializes pools and starting_maps declared on race & class:
        List<ModuleDiagnostic> createDiag = [];
        Character? created = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Novice", "mag2-rules:mage", "mag2-rules:elf", Creation: "mag2-rules:standard"),
            new DiceRoller(DeterministicRandom.Shared, 7, "create-pools", 0),
            createDiag);
        Assert.True(created is not null, string.Join(Environment.NewLine, createDiag));
        Assert.Equal(6m, created!.Pools["earth"].Current);
        Assert.Equal(6m, created.Pools["earth"].Max);
        Assert.Equal(14m, created.Pools["fire"].Current);
        Assert.Equal(14m, created.Pools["fire"].Max);
        Assert.Equal(1m, created.Maps["school_picks"]["earth"]);
        Assert.Equal(2m, created.Maps["school_picks"]["fire"]);

        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 99));
        runner.Begin(DeterministicRandom.Shared);
        Character vera = runner.State.Party[0];

        // R12003-7: Malformed --power / missing --context / undeclared context refuse cleanly before spending costs:
        IReadOnlyList<PlayFact> badPower = runner.Execute("cast 1 nested_heal 1 --power nope", DeterministicRandom.Shared);
        Assert.Contains(badPower, f => f is RefusedFact);
        IReadOnlyList<PlayFact> missingCtx = runner.Execute("cast 1 nested_heal 1 --context", DeterministicRandom.Shared);
        Assert.Contains(missingCtx, f => f is RefusedFact);
        IReadOnlyList<PlayFact> badCtx = runner.Execute("cast 1 nested_heal 1 --context treasure", DeterministicRandom.Shared);
        Assert.Contains(badCtx, f => f is RefusedFact);
        Assert.Equal(10m, vera.Pools["fire"].Current);

        // R12003-8: Nested `if` branch in field operations sees `spell.power` (3 >= 3 -> heals 3 * 4 = 12, 15 -> 27):
        IReadOnlyList<PlayFact> nestedHeal = runner.Execute("cast 1 nested_heal 1 --power 3", DeterministicRandom.Shared);
        Assert.DoesNotContain(nestedHeal, f => f is RefusedFact);
        Assert.Equal(27m, vera.Tracks["hp"].Current);
        Assert.Equal(7m, vera.Pools["fire"].Current);

        // Start combat against 2 imps. Vera now has fire=7 (volatile_blast default power 4 costs 12 > 7, min power 1 costs 3 <= 7!).
        runner.Execute("start-imps", DeterministicRandom.Shared);
        CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.NotNull(obs.PendingDecision);

        // R12003-5: volatile_blast stays offered despite default power 4 being unaffordable, and exposes PowerMin/Max/Default:
        CombatActionChoice volatileChoice = Assert.Single(obs.PendingDecision!.Actions, a => a.SpellId == "mag2-rules:volatile_blast");
        Assert.Equal(1, volatileChoice.PowerMin);
        Assert.Equal(5, volatileChoice.PowerMax);
        Assert.Equal(4, volatileChoice.PowerDefault);
        string imp1Id = volatileChoice.Targets[0].Id;

        // Requesting unaffordable power 4 refuses without deducting pool:
        CampaignCombatCommandResult tooHigh = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(obs.ActiveActorId!, volatileChoice.Id, [imp1Id], null, Power: 4),
            DeterministicRandom.Shared);
        Assert.False(tooHigh.Accepted);

        // R12003-3: Combat-context-only spell (`hook_curse`, no `effect`) is offered,
        // rolls seeded dice inside `spell.combat_cast`, publishes `say(...)` into combat facts,
        // damages live imp via `op({ op: "apply", ... })`, and refills live fire pool via `set_pool`!
        CombatActionChoice curseChoice = Assert.Single(obs.PendingDecision.Actions, a => a.SpellId == "mag2-rules:hook_curse");
        CampaignCombatCommandResult curseRes = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(obs.ActiveActorId!, curseChoice.Id, [imp1Id], null, Power: 3),
            DeterministicRandom.Shared);
        Assert.True(curseRes.Accepted, curseRes.Reason ?? "hook_curse refused");
        CombatObservation afterCurse = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        string allCurseFacts = string.Join(" | ", afterCurse.Facts.Select(f => $"{f.Kind}:{f.Describe()}"));
        Assert.True(
            afterCurse.Facts.Any(f => f.Describe().Contains("curse_hit=", StringComparison.Ordinal) && f.Describe().Contains("|p=3|", StringComparison.Ordinal)),
            $"Expected curse_hit fact, got: {allCurseFacts}");
        CombatantObservation imp1AfterCurse = afterCurse.Combatants.Single(c => c.Id == imp1Id);
        Assert.True(imp1AfterCurse.Tracks["hp"] < 40m, "hook_curse op(apply) should damage live imp");

        // R12003-4: Next turn, Vera has fire=20 (refilled by `set_pool` inside the combat hook) and casts volatile_blast at power 3 -> backfires!
        // Backfire damages Vera (self) by 3 * 2 = 6 HP and suppresses normal 15 damage on imp1:
        decimal imp1HpBeforeBackfire = imp1AfterCurse.Tracks["hp"]!.Value;
        decimal veraHpBeforeBackfire = afterCurse.Combatants.Single(c => c.Id == afterCurse.ActiveActorId).Tracks["hp"]!.Value;
        CombatActionChoice volatileChoice2 = afterCurse.PendingDecision!.Actions.Single(a => a.SpellId == "mag2-rules:volatile_blast");
        CampaignCombatCommandResult backfireRes = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(afterCurse.ActiveActorId!, volatileChoice2.Id, [imp1Id], null, Power: 3),
            DeterministicRandom.Shared);
        Assert.True(backfireRes.Accepted, backfireRes.Reason ?? "backfire cast refused");
        Assert.Contains(backfireRes.Observation.Facts, f => f.Kind == "spell_outcome" && f.Describe().Contains("backfires", StringComparison.Ordinal));
        // Imp1 did NOT take the 15 normal damage:
        Assert.Equal(imp1HpBeforeBackfire, backfireRes.Observation.Combatants.Single(c => c.Id == imp1Id).Tracks["hp"]);
        // Vera took 6 backfire damage (+ up to 2 imp pokes = at least 6 less than before):
        Assert.True(backfireRes.Observation.Combatants.Single(c => c.Id == afterCurse.ActiveActorId).Tracks["hp"] <= veraHpBeforeBackfire - 6m);

        // R12003-6: Two-step `max_targets` spell (`chain_spark`, with rolled pool cost `1d4 + spell.power`)
        // preserves chosen `--power 4` across SaveFile save/load and target completion!
        // Remaining fire pool after volatile_blast (20 - 9 = 11) easily pays `1d4 + 4` (max 8)!
        CombatObservation beforeChain = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        string beforeChainActions = string.Join(", ", beforeChain.PendingDecision!.Actions.Select(a => $"{a.Name}({a.SpellId})"));
        CombatActionChoice? chainChoice = beforeChain.PendingDecision.Actions.FirstOrDefault(a => a.SpellId == "mag2-rules:chain_spark");
        Assert.True(chainChoice is not null, $"chain_spark missing from actions (phase={beforeChain.Phase}): [{beforeChainActions}]");
        CampaignCombatCommandResult commitTargets = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(beforeChain.ActiveActorId!, chainChoice.Id, [], null, Power: 4),
            DeterministicRandom.Shared);
        Assert.True(commitTargets.Accepted, commitTargets.Reason ?? "commit max_targets refused");
        Assert.Equal(CombatDecisionKind.Targets, commitTargets.Observation.PendingDecision!.Kind);

        // Save and reload mid-target-selection:
        string midSave = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> midProblems = [];
        CampaignState? reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(midSave), "mid-targets.json", set, midProblems);
        Assert.True(reloadedState is not null, string.Join(Environment.NewLine, midProblems));
        CampaignRunner reloadedRunner = new(rules, reloadedState!);
        CombatObservation afterReload = reloadedRunner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Equal(CombatDecisionKind.Targets, afterReload.PendingDecision!.Kind);
        string imp2Id = afterReload.PendingDecision.Actions[0].Targets[1].Id;
        decimal imp2HpBefore = afterReload.Combatants.Single(c => c.Id == imp2Id).Tracks["hp"]!.Value;

        CampaignCombatCommandResult finishTargets = reloadedRunner.Fights.SubmitCombat(
            new CombatCommand.UseAction(afterReload.ActiveActorId!, afterReload.PendingDecision.ActionId!, [imp2Id], null),
            DeterministicRandom.Shared);
        Assert.True(finishTargets.Accepted, finishTargets.Reason ?? "finish max_targets refused");
        // Power 4 * 3 = 12 damage on imp2 (would be 3 if power were lost across save/load!):
        Assert.Equal(imp2HpBefore - 12m, finishTargets.Observation.Combatants.Single(c => c.Id == imp2Id).Tracks["hp"]);
    }

    [Fact]
    public void VariablePower_Round9101Regressions_CoverLivePoolsTwoCombatsQuotesFieldOfferAndScriptRoute()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        string rulesDir = Path.Combine(scratch.Root, "mag3-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        {
          "format": 1,
          "id": "mag3-rules",
          "title": "Magic3 Rules",
          "kind": "ruleset",
          "version": "1.0.0",
          "requires": [],
          "provenance": "Test."
        }
        """);
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), """
        [
          { "type": "attribute", "id": "int", "name": "Intelligence", "min": 3, "max": 20, "default": 12 },
          { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true, "min": 0 },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "race", "id": "elf", "name": "Elf" },
          {
            "type": "class",
            "id": "mage",
            "name": "Mage",
            "levels": [
              { "xp": 0, "hp": "30" },
              { "xp": 100, "hp": "10" }
            ]
          },
          {
            "type": "action",
            "id": "poke_b1",
            "name": "Poke",
            "cost": { "act_a": 1 },
            "target": "enemy",
            "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "1" } ]
          },
          {
            "type": "action",
            "id": "poke_b2",
            "name": "Poke2",
            "cost": { "act_b": 1 },
            "target": "enemy",
            "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "1" } ]
          },
          {
            "type": "action",
            "id": "blast_b1",
            "name": "Blast",
            "parameters": ["damage"],
            "cost": { "act_a": 1 },
            "target": "enemy",
            "always": [ { "op": "damage", "track": "hp", "to": "target", "amount": "use.damage" } ]
          },
          {
            "type": "spell",
            "id": "low_power_field",
            "name": "Low Power Field",
            "school": "fire",
            "tier": 1,
            "lists": { "mage": 1 },
            "range": "Self",
            "duration": "Instant",
            "area": "Self",
            "casting_time": "1 action",
            "power": { "min": 1, "max": "4", "default": 4 },
            "pool_costs": { "fire": "spell.power" },
            "field": {
              "target": "self",
              "operations": [ { "op": "heal", "track": "hp", "amount": "spell.power" } ]
            },
            "description": "Default power 4 unaffordable at 2 fire, power 2 payable."
          },
          {
            "type": "spell",
            "id": "rebate_hex",
            "name": "Rebate Hex",
            "school": "fire",
            "tier": 1,
            "lists": { "mage": 1 },
            "range": "Sight",
            "duration": "Instant",
            "area": "One foe",
            "casting_time": "1 action",
            "contexts": ["combat"],
            "power": {
              "min": 1,
              "max": "4",
              "default": 2,
              "success": "spell.power <= 3",
              "backfire": "spell.power >= 4",
              "backfire_operations": [ { "op": "damage", "track": "hp", "to": "self", "amount": "spell.power" } ]
            },
            "pool_costs": { "fire": "spell.power * 2" },
            "description": "Hook-only combat spell testing active-combat budget, live delta_current pool rebate, and backfire+hook."
          },
          {
            "type": "spell",
            "id": "dice_price_bolt",
            "name": "Dice Price Bolt",
            "school": "fire",
            "tier": 1,
            "lists": { "mage": 1 },
            "range": "Sight",
            "duration": "Instant",
            "area": "One foe",
            "casting_time": "1 action",
            "power": { "min": 1, "max": "4", "default": 1 },
            "pool_costs": { "fire": "5 + 1d4 + spell.power" },
            "effect": { "action": "blast_b1", "damage": "spell.power * 2" },
            "description": "Rolled pool cost > balance tests per-power quote retention."
          },
          {
            "type": "action",
            "id": "blink_move",
            "name": "Blink",
            "cost": { "act_a": 1 },
            "target": "self",
            "always": [ { "op": "move", "distance": "spell.power" } ]
          },
          {
            "type": "spell",
            "id": "blink_spell",
            "name": "Blink",
            "school": "fire",
            "tier": 1,
            "lists": { "mage": 1 },
            "range": "Self",
            "duration": "Instant",
            "area": "Self",
            "casting_time": "1 action",
            "power": { "min": 1, "max": "3", "default": 1 },
            "pool_costs": { "fire": "spell.power" },
            "effect": { "action": "blink_move" },
            "description": "Power-scaled self movement spell."
          },
          {
            "type": "monster",
            "id": "dummy",
            "name": "Dummy",
            "tracks": { "hp": "40" },
            "actions": [ { "action": "poke_b1" }, { "action": "poke_b2" } ],
            "xp": 100
          },
          {
            "type": "combat",
            "id": "combat_a",
            "name": "Combat A",
            "track": "hp",
            "defeated": "self.hp <= 0",
            "initiative": "self.int",
            "initiative_by": "creature",
            "initiative_order": "highest-first",
            "initiative_each": "combat",
            "round_seconds": 6,
            "field": { "width": 6, "height": 6 },
            "budget": [ { "id": "move", "per_turn": 1 }, { "id": "act_a", "per_turn": 1 } ]
          },
          {
            "type": "combat",
            "id": "combat_b",
            "name": "Combat B",
            "track": "hp",
            "defeated": "self.hp <= 0",
            "initiative": "self.int",
            "initiative_by": "creature",
            "initiative_order": "highest-first",
            "initiative_each": "combat",
            "round_seconds": 6,
            "budget": [ { "id": "move", "per_turn": 1 }, { "id": "act_b", "per_turn": 1 } ]
          },
          {
            "type": "character-creation",
            "id": "standard",
            "name": "Standard",
            "attributes": ["int"],
            "attribute_roll": "12",
            "starting": { "mage": { "gold": "10" } }
          }
        ]
        """);

        string campDir = Path.Combine(scratch.Root, "mag3-camp");
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "mag3-camp",
          "title": "Magic3 Camp",
          "kind": "campaign",
          "version": "1.0.0",
          "provenance": "Test.",
          "requires": [
            { "id": "mag3-rules", "version": ">=1.0.0" },
            { "id": "tiny-art", "version": ">=0.1.0" }
          ],
          "scripts": {
            "files": ["scripts/r9101.ts"],
            "state": { "hooks": 0 }
          }
        }
        """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "Magic3",
            "start": { "area": "hall", "entry": "start" },
            "party": { "min": 1, "max": 4 },
            "starting_party": ["ada", "ben"]
          },
          {
            "type": "npc",
            "id": "ada",
            "control": "manual",
            "character": {
              "id": "ada",
              "name": "Ada",
              "race": "mag3-rules:elf",
              "creation": "mag3-rules:standard",
              "levels": [ { "class": "mag3-rules:mage", "gain": 30 } ],
              "experience": 0,
              "attributes": { "int": 18 },
              "tracks": { "hp": { "current": 20, "max": 30 } },
              "pools": { "fire": { "current": 10, "max": 20 } },
              "spells": ["mag3-rules:low_power_field", "mag3-rules:rebate_hex", "mag3-rules:dice_price_bolt", "mag3-rules:blink_spell"],
              "balances": { "gold": 10 },
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "npc",
            "id": "ben",
            "control": "manual",
            "character": {
              "id": "ben",
              "name": "Ben",
              "race": "mag3-rules:elf",
              "creation": "mag3-rules:standard",
              "levels": [ { "class": "mag3-rules:mage", "gain": 30 } ],
              "experience": 0,
              "attributes": { "int": 14 },
              "tracks": { "hp": { "current": 30, "max": 30 } },
              "pools": { "fire": { "current": 10, "max": 20 } },
              "spells": ["mag3-rules:rebate_hex"],
              "balances": { "gold": 10 },
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "encounter",
            "id": "dummy_enc",
            "name": "Dummy",
            "monsters": [ { "monster": "mag3-rules:dummy", "count": 1 } ]
          },
          {
            "type": "event",
            "id": "fight_a",
            "kind": "combat",
            "encounter": "dummy_enc",
            "combat": "mag3-rules:combat_a"
          },
          {
            "type": "event",
            "id": "fight_b",
            "kind": "combat",
            "encounter": "dummy_enc",
            "combat": "mag3-rules:combat_b"
          },
          {
            "type": "area",
            "id": "hall",
            "name": "Hall",
            "map": ["+--+", "|  |", "+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "north" } }
          }
        ]
        """);
        File.WriteAllText(Path.Combine(campDir, "scripts", "r9101.ts"), """
        on("advancement.level_up", (e) => {
          op({ op: "set_pool", member: e.character_id, pool: "fire", delta_max: 5, delta_current: 5 });
          op({ op: "map_add", scope: `character:${e.character_id}`, map: "pending_picks", key: "fire", amount: 2 });
        });

        hook("spell.combat_cast", {
          when: (q) => q.spell === "mag3-rules:rebate_hex",
          run: (q) => {
            if (q.succeeded) {
              // R12003-9: Rebate +1 fire against the live combat pool (10 - 4 + 1 = 7, NOT 11!):
              op({ op: "set_pool", member: q.caster_id, pool: "fire", delta_current: 1 });
              op({ op: "apply", creature: q.targets[0], do: { op: "damage", track: "mag3-rules:hp", amount: "40" } });
              const cur = pool_get(q.caster_id, "fire");
              say(`rebate_after=${cur ? cur.current : -1}`);
            } else {
              say(`hook_saw_backfire=${q.backfired}`);
            }
            return true as const;
          }
        });

        command("start-a", () => { op({ op: "run_event", event: "mag3-camp:fight_a" }); });
        command("start-b", () => { op({ op: "run_event", event: "mag3-camp:fight_b" }); });
        command("cast-ben-combat", () => {
          op({ op: "cast_spell", member: "mag3-camp.ben", spell: "mag3-rules:rebate_hex", power: 2 });
        });
        command("cast-ada-combat", () => {
          op({ op: "cast_spell", member: "mag3-camp.ada", spell: "mag3-rules:rebate_hex", power: 2 });
        });
        command("boost-ada-pool", () => {
          op({ op: "set_pool", member: "mag3-camp.ada", pool: "fire", delta_current: 3 });
        });
        """);

        foreach (string dir in new[] { rulesDir, campDir })
        {
            using StringWriter sw = new();
            Assert.True(TalesCli.Run(["module", "validate", dir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 11));
        runner.Begin(DeterministicRandom.Shared);
        Character ada = runner.State.Party[0];

        // R12003-12: FieldSpellOffer keeps variable-power spell castable when default power (4) > balance (2),
        // because min power (1) and power 2 ARE payable!
        ada.Pools["fire"].Current = 2m;
        FieldSpellOffer lowOffer = Assert.Single(runner.Spells.FieldSpellsOf(ada), o => o.Spell.Id == "low_power_field");
        Assert.True(lowOffer.CanCast, lowOffer.Reason ?? "expected payable lower power to remain castable");
        Assert.Equal(1, lowOffer.PowerMin);
        Assert.Equal(4, lowOffer.PowerMax);
        Assert.Equal(4, lowOffer.PowerDefault);
        IReadOnlyList<PlayFact> fieldCast2 = runner.Execute("cast 1 low_power_field --power 2", DeterministicRandom.Shared);
        Assert.DoesNotContain(fieldCast2, f => f is RefusedFact);
        Assert.Equal(0m, ada.Pools["fire"].Current);

        // R12003-2: Real level-up runs advancement.level_up hook growing pool & pending_picks and survives save/load!
        ada.Pools["fire"].Current = 10m;
        ada.Experience = 100m;
        IReadOnlyList<PlayFact> lvlFacts = runner.Execute("level 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(lvlFacts, f => f is RefusedFact);
        Assert.Equal(2, ada.Level);
        Assert.Equal(25m, ada.Pools["fire"].Max);
        Assert.Equal(15m, ada.Pools["fire"].Current);
        Assert.Equal(2m, ada.Maps["pending_picks"]["fire"]);

        // R12003-10 + R12003-11 + R12003-13 + R12003-9 + R12003-4:
        // Start fight_b (SECOND combat definition with budget [move, act_b]):
        // 1) Hook-only spell `rebate_hex` MUST spend `act_b` (NOT `act_a` from combat_a, NOT `move`!)!
        ada.Pools["fire"].Current = 10m;
        runner.Execute("start-b", DeterministicRandom.Shared);
        CombatObservation obsB = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        CombatActionChoice hexB = Assert.Single(obsB.PendingDecision!.Actions, a => a.SpellId == "mag3-rules:rebate_hex");
        Assert.True(hexB.Cost.ContainsKey("act_b"), $"Expected combat_b budget 'act_b', got: {string.Join(",", hexB.Cost.Keys)}");

        // 2) R12003-13: During Ada's pending turn, custom script command requesting Ben is refused WITHOUT charging Ada!
        IReadOnlyList<PlayFact> wrongMember = runner.Execute("cast-ben-combat", DeterministicRandom.Shared);
        Assert.Contains(wrongMember, f => f.Kind is "script_refused" or "refused");
        Assert.Equal(10m, ada.Pools["fire"].Current);

        // 3) R12003-13 + R12003-9: Custom script command requesting Ada runs cleanly during pending combat!
        // Ada spends 4 fire (10 -> 6), spell.combat_cast rebates +1 via `delta_current: 1` -> live balance 7 (NOT 11!),
        // defeats dummy, ends combat, and persists 7 back to Ada + SaveFile!
        IReadOnlyList<PlayFact> adaScriptCast = runner.Execute("cast-ada-combat", DeterministicRandom.Shared);
        Assert.DoesNotContain(adaScriptCast, f => f.Kind is "script_refused" or "refused");
        Assert.Null(runner.State.PendingCombat);
        Assert.Equal(7m, ada.Pools["fire"].Current);
        string afterCombatSave = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> afterCombatProblems = [];
        CampaignState? afterCombatReloaded = SaveFile.Read(Encoding.UTF8.GetBytes(afterCombatSave), "r9101.json", set, afterCombatProblems);
        Assert.True(afterCombatReloaded is not null, string.Join(Environment.NewLine, afterCombatProblems));
        Assert.Equal(7m, afterCombatReloaded!.Party[0].Pools["fire"].Current);
        Assert.Equal(2m, afterCombatReloaded.Party[0].Maps["pending_picks"]["fire"]);

        // 4) Start fight_a (FIRST combat definition with budget [move, act_a]):
        // Verify R12003-10 (`act_a`), R12003-11 (per-power quote retention on power 3 AND power 2 without rerolling!),
        // and R12003-4 (backfire_operations run even when spell.combat_cast returns true)!
        ada.Pools["fire"].Current = 8m;
        runner.Execute("start-a", DeterministicRandom.Shared);
        CombatObservation obsA = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        CombatActionChoice hexA = Assert.Single(obsA.PendingDecision!.Actions, a => a.SpellId == "mag3-rules:rebate_hex");
        Assert.True(hexA.Cost.ContainsKey("act_a"), $"Expected combat_a budget 'act_a', got: {string.Join(",", hexA.Cost.Keys)}");

        // R12003-14 & R12003-16: Mutating live combat pool via custom script command while combat stays pending
        // persists immediately into PendingCombat.Continuation and survives SaveFile save/reload — EVEN as the
        // very first command on a freshly-loaded CampaignRunner before ObserveCombat has been called!
        runner.Execute("boost-ada-pool", DeterministicRandom.Shared); // 8 + 3 = 11 fire in live combat
        string midPoolSave = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> midPoolProblems = [];
        CampaignState? midPoolReloaded = SaveFile.Read(Encoding.UTF8.GetBytes(midPoolSave), "r9103-pool.json", set, midPoolProblems);
        Assert.True(midPoolReloaded is not null, string.Join(Environment.NewLine, midPoolProblems));
        Assert.Equal(11m, midPoolReloaded!.PendingCombat!.Continuation.Combatants.Single(c => c.Id == obsA.ActiveActorId).Pools!["fire"].Current);

        // R12003-16: Fresh runner after load -> run boost-ada-pool FIRST (no prior ObserveCombat) -> 11 + 3 = 14, survives immediate re-save!
        CampaignRunner freshAfterLoad = new(rules, midPoolReloaded);
        freshAfterLoad.Execute("boost-ada-pool", DeterministicRandom.Shared);
        Assert.Equal(14m, freshAfterLoad.State.PendingCombat!.Continuation.Combatants.Single(c => c.Id == obsA.ActiveActorId).Pools!["fire"].Current);
        string reSaved = SaveFile.ToJson(freshAfterLoad.State, set);
        List<ModuleDiagnostic> reSaveProblems = [];
        CampaignState? reSavedState = SaveFile.Read(Encoding.UTF8.GetBytes(reSaved), "r9105-pool.json", set, reSaveProblems);
        Assert.True(reSavedState is not null, string.Join(Environment.NewLine, reSaveProblems));
        Assert.Equal(14m, reSavedState!.PendingCombat!.Continuation.Combatants.Single(c => c.Id == obsA.ActiveActorId).Pools!["fire"].Current);

        // R12003-15: Power-scaled pure-movement spell (`blink_spell`, distance = spell.power, max 3):
        // 1) FreeMoves exposes 3-cell destinations.
        // 2) Submitting a 3-cell path at power 1 refuses; submitting at power 3 succeeds, moves 3 cells, and spends 3 fire!
        CombatActionChoice blinkChoice = Assert.Single(obsA.PendingDecision.Actions, a => a.SpellId == "mag3-rules:blink_spell");
        Assert.NotNull(blinkChoice.FreeMoves);
        CombatMoveChoice threeCellMove = Assert.Single(blinkChoice.FreeMoves!.Where(m => m.Cost == 3).Take(1));
        CampaignCombatCommandResult blinkTooFarAtP1 = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(obsA.ActiveActorId!, blinkChoice.Id, [], threeCellMove.Path, Power: 1),
            DeterministicRandom.Shared);
        Assert.False(blinkTooFarAtP1.Accepted);
        CampaignCombatCommandResult blinkOkAtP3 = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(obsA.ActiveActorId!, blinkChoice.Id, [], threeCellMove.Path, Power: 3),
            DeterministicRandom.Shared);
        Assert.True(blinkOkAtP3.Accepted, blinkOkAtP3.Reason ?? "blink power 3 refused");
        Assert.Equal(threeCellMove.Destination, blinkOkAtP3.Observation.Combatants.Single(c => c.Id == obsA.ActiveActorId).Position);
        // Pool was 11 -> spent 3 fire -> 8 fire left!
        Assert.Equal(8m, runner.State.PendingCombat!.Continuation.Combatants.Single(c => c.Id == obsA.ActiveActorId).Pools!["fire"].Current);

        // Advance past Ben's turn back to Ada for R12003-11 & R12003-4:
        obsA = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        if (obsA.ActiveActorId != blinkOkAtP3.Observation.Combatants.First(c => c.Name == "Ada").Id)
        {
            runner.Fights.SubmitCombat(new CombatCommand.EndTurn(obsA.ActiveActorId!), DeterministicRandom.Shared);
            obsA = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        }

        // R12003-11: dice_price_bolt costs `5 + 1d4 + spell.power` (with 8 fire, power 3 costs 9..12 > 8, power 2 costs 8..11):
        // Try power 3 (commits quote for 3), then power 2 (commits quote for 2), then retry power 2 -> MUST NOT consume randomness!
        CombatActionChoice diceChoice = Assert.Single(obsA.PendingDecision!.Actions, a => a.SpellId == "mag3-rules:dice_price_bolt");
        string dummyId = diceChoice.Targets.Single().Id;
        runner.Fights.SubmitCombat(new CombatCommand.UseAction(obsA.ActiveActorId!, diceChoice.Id, [dummyId], null, Power: 3), DeterministicRandom.Shared);
        runner.Fights.SubmitCombat(new CombatCommand.UseAction(obsA.ActiveActorId!, diceChoice.Id, [dummyId], null, Power: 2), DeterministicRandom.Shared);
        long keyAfterPower2 = runner.State.PendingCombat!.Continuation.NextRandomKey;
        CampaignCombatCommandResult retryPower2 = runner.Fights.SubmitCombat(new CombatCommand.UseAction(obsA.ActiveActorId!, diceChoice.Id, [dummyId], null, Power: 2), DeterministicRandom.Shared);
        if (!retryPower2.Accepted)
        {
            Assert.Equal(keyAfterPower2, runner.State.PendingCombat!.Continuation.NextRandomKey);
        }

        // R12003-4: Backfire at power 4 (costs 8 fire == 8 available, backfire: true) executes backfire_operations (4 dmg to Ada)
        // EVEN THOUGH spell.combat_cast matches `rebate_hex` and returns true!
        if (runner.State.PendingCombat is not null)
        {
            CombatObservation beforeBf = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
            decimal adaHpBefore = beforeBf.Combatants.Single(c => c.Id == beforeBf.ActiveActorId).Tracks["hp"]!.Value;
            CombatActionChoice bfHex = beforeBf.PendingDecision!.Actions.Single(a => a.SpellId == "mag3-rules:rebate_hex");
            CampaignCombatCommandResult bfRes = runner.Fights.SubmitCombat(
                new CombatCommand.UseAction(beforeBf.ActiveActorId!, bfHex.Id, [bfHex.Targets.Single().Id], null, Power: 4),
                DeterministicRandom.Shared);
            Assert.True(bfRes.Accepted, bfRes.Reason ?? "backfire hex refused");
            Assert.Contains(bfRes.Observation.Facts, f => f.Describe().Contains("hook_saw_backfire=true", StringComparison.Ordinal));
            Assert.True(bfRes.Observation.Combatants.Single(c => c.Id == beforeBf.ActiveActorId).Tracks["hp"] <= adaHpBefore - 4m);
        }
    }
}
