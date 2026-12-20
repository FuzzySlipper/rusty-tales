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
        Assert.Contains("pools: Record<string, { current: number; max: number }>", dts, StringComparison.Ordinal);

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
          op({ op: "cast_spell", member: "lyra", spell: "mag-rules:arcane_eye", power: 2, context: "field" });
          op({ op: "cast_spell", member: "lyra", spell: "mag-rules:arcane_eye", power: 3, context: "character" });
          op({ op: "cast_spell", member: "lyra", spell: "mag-rules:arcane_eye", power: 1, context: "npc" });
          op({ op: "cast_spell", member: "lyra", spell: "mag-rules:arcane_eye", power: 4, context: "treasure" });
        });

        command("restore-and-grow", () => {
          op({ op: "set_pool", member: "lyra", pool: "fire", delta_max: 10 });
          op({ op: "set_pool", member: "lyra", pool: "water", max: 20, current: 20 });
          op({ op: "restore_pools", member: "lyra", pool: "fire" });
          op({ op: "map_set", scope: "character:lyra", map: "pending_picks", key: "fire", value: 2 });
          op({ op: "learn_spell", member: "lyra", spell: "mag-rules:flame_bolt", bypass_checks: true });
          const p = pool_get("lyra", "fire");
          const all = pools_of("lyra");
          say(`fire=${p ? p.current : -1}/${p ? p.max : -1}|count=${all.length}`);
        });

        command("start-fight", () => {
          op({ op: "run_event", event: "mag-camp:fight_goblin" });
        });
        """);
    }
}
