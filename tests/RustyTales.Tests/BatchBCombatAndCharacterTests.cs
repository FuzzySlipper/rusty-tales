using System.Text;
using System.Text.Json;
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
/// Focused tests for Batch B (#12122, #12024 items 2/3/4, #12157 Studio #7/#8):
/// - combat.action_resolved event + set_track in CombatRunner.Apply
/// - inert &amp; retained known spells (validation, import, save/load, show, cast refusal)
/// - interactive advancement.step hook (multi-step CLI/UI, error retry, headless --choice, save/load)
/// - outgoing_damage modifiers with target tags &amp; when_used weapon scoping + provenance facts
/// - cursed gear locks (unequip/move/discard/drop/sell/give), shop.transaction repair/uncurse, and set_all_item_state
/// </summary>
public sealed class BatchBCombatAndCharacterTests
{
    private static string RepoRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    [Fact]
    public void CombatActionResolved_And_SetTrack_CoverHitMissItemSpecialAndPracticeEffects()
    {
        using TempModules scratch = new();
        scratch.Manifest("bb-art", """
            { "format": 1, "id": "bb-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        string rulesDir = Path.Combine(scratch.Root, "bb-combat-rules");
        string campDir = Path.Combine(scratch.Root, "bb-combat-camp");
        Directory.CreateDirectory(rulesDir);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));

        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        {
          "format": 1,
          "id": "bb-combat-rules",
          "kind": "ruleset",
          "version": "1.0.0",
          "title": "Batch B Combat Rules",
          "requires": [],
          "provenance": "Test."
        }
        """);

        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
        [
          { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 30, "default": 10 },
          { "type": "attribute", "id": "ac", "name": "Defense", "min": 1, "max": 100, "default": 10 },
          { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true, "min": 0 },
          { "type": "track", "id": "stamina", "name": "Stamina", "max": "20", "min": 0 },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "race", "id": "human", "name": "Human" },
          { "type": "slot", "id": "hand", "name": "Hand", "kinds": ["weapon"], "count": 1 },
          {
            "type": "character-creation",
            "id": "standard",
            "name": "Standard",
            "method": "array",
            "attributes": ["str", "ac"],
            "array": [10, 10]
          },
          {
            "type": "check",
            "id": "attack",
            "name": "Attack",
            "roll": "1d20",
            "bonus": "self.str",
            "target": "target.ac",
            "succeeds": "at-least"
          },
          {
            "type": "action",
            "id": "strike",
            "name": "Strike",
            "target": "enemy",
            "parameters": ["damage"],
            "cost": { "action": 1 },
            "check": "attack",
            "outcomes": {
              "success": [ { "op": "damage", "amount": "use.damage", "damage_type": "physical" } ]
            }
          },
          {
            "type": "action",
            "id": "feint_miss",
            "name": "Wild Swing",
            "target": "enemy",
            "cost": { "action": 1 },
            "check": "attack",
            "check_bonus": "-100",
            "outcomes": {
              "success": [ { "op": "damage", "amount": "5", "damage_type": "physical" } ]
            }
          },
          {
            "type": "action",
            "id": "wand_zap",
            "name": "Wand Zap",
            "target": "enemy",
            "cost": { "action": 1 },
            "always": [ { "op": "damage", "amount": "4", "damage_type": "fire" } ]
          },
          {
            "type": "item",
            "id": "broadsword",
            "name": "Broadsword",
            "kind": "weapon",
            "weight": 3,
            "cost": 15,
            "currency": "gold",
            "parameters": { "damage": "6" }
          },
          {
            "type": "item",
            "id": "spark_wand",
            "name": "Spark Wand",
            "kind": "wand",
            "weight": 1,
            "cost": 30,
            "currency": "gold",
            "charges": 3,
            "combat_use": { "action": { "action": "wand_zap" } }
          },
          {
            "type": "class",
            "id": "fighter",
            "name": "Fighter",
            "levels": [ { "xp": 0, "hp": "30" } ],
            "actions": [
              { "action": "strike", "from_item": "weapon" },
              { "action": "feint_miss" }
            ]
          },
          {
            "type": "combat",
            "id": "duel",
            "name": "Duel",
            "track": "hp",
            "initiative": "self.str",
            "initiative_by": "creature",
            "initiative_order": "highest-first",
            "initiative_each": "round",
            "round_seconds": 6,
            "defeated": "self.hp <= 0",
            "dead": "never",
            "budget": [ { "id": "action", "per_turn": 1 } ],
            "round_limit": 10
          },
          {
            "type": "character",
            "id": "dummy",
            "name": "Target Dummy",
            "stats": { "str": 1, "ac": 5 },
            "vitals": { "tracks": { "hp": { "max": 50, "current": 50 } } },
            "combat": { "actions": [ { "action": "feint_miss" } ] }
          },
          {
            "type": "encounter",
            "id": "practice_bout",
            "name": "Practice Bout",
            "members": [ { "character": "dummy", "count": "1" } ]
          }
        ]
        """);

        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "bb-combat-camp",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Batch B Combat Campaign",
          "requires": [
            { "id": "bb-combat-rules", "version": ">=1.0.0" },
            { "id": "bb-art", "version": ">=0.1.0" }
          ],
          "scripts": {
            "files": ["scripts/main.ts"],
            "state": {
              "events": { "type": "string", "default": "" },
              "hits": { "type": "number", "default": 0 },
              "misses": { "type": "number", "default": 0 },
              "item_uses": { "type": "number", "default": 0 }
            }
          },
          "provenance": "Test."
        }
        """);

        File.WriteAllText(Path.Combine(campDir, "scripts", "main.ts"), """
        on("combat.action_resolved", (ev, s) => {
          if (ev.side !== 0) return;
          const entry = `${ev.action_id}|item=${ev.item_id}|use=${ev.is_item_use}|ok=${ev.succeeded}|hit=${ev.hit}|out=${ev.outcome}|dmg=${ev.damage_dealt}`;
          set("events", s.events ? `${s.events};${entry}` : entry);
          if (ev.is_item_use) {
            set("item_uses", s.item_uses + 1);
            op({ op: "apply", creature: ev.actor_id, do: { op: "set_track", track: "bb-combat-rules:stamina", value: "12" } });
          } else if (ev.hit) {
            set("hits", s.hits + 1);
            op({ op: "apply", creature: ev.actor_id, do: { op: "set_track", track: "bb-combat-rules:stamina", value: "17" } });
          } else {
            set("misses", s.misses + 1);
            op({ op: "apply", creature: ev.actor_id, do: { op: "set_track", track: "bb-combat-rules:stamina", value: "15" } });
          }
        });

        command("report-practice", (_args, s) => {
          say(`hits=${s.hits} misses=${s.misses} item_uses=${s.item_uses} log=${s.events}`);
        });
        """);

        File.WriteAllText(Path.Combine(campDir, "defs.json"), """
        [
          {
            "type": "area",
            "id": "arena",
            "name": "Arena",
            "map": ["+--+", "|  |", "+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "north" } }
          },
          { "type": "event", "id": "start_bout", "kind": "combat", "encounter": "bb-combat-rules:practice_bout" },
          {
            "type": "character",
            "id": "devon",
            "name": "Devon",
            "race": "bb-combat-rules:human",
            "stats": { "str": 25, "ac": 25 },
            "vitals": { "tracks": { "hp": { "current": 30, "max": 30 }, "stamina": { "current": 20, "max": 20 } } },
            "progression": { "creation": "bb-combat-rules:standard", "levels": [{ "class": "bb-combat-rules:fighter", "gain": 30 }], "experience": 0 },
            "combat": { "control": "manual" },
            "belongings": {
              "equipment": ["bb-combat-rules:broadsword"],
              "pack": ["bb-combat-rules:spark_wand"]
            }
          },
          {
            "type": "campaign",
            "id": "main",
            "name": "Practice",
            "start": { "area": "arena", "entry": "start" },
            "party": { "min": 1, "max": 1 },
            "starting_party": ["devon"]
          }
        ]
        """);

        foreach (string dir in new[] { rulesDir, campDir })
        {
            using StringWriter sw = new();
            Assert.True(TalesCli.Run(["module", "validate", dir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        // Verify generated tales.d.ts includes our new hooks and ops
        string dts = File.ReadAllText(Path.Combine(campDir, "scripts", "out", "tales.d.ts"));
        Assert.Contains("\"combat.action_resolved\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"advancement.step\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"set_all_item_state\"", dts, StringComparison.Ordinal);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 7));
        runner.Begin(DeterministicRandom.Shared);
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "bb-combat-camp:start_bout", out _)!, DeterministicRandom.Shared);

        CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Equal(CombatPhase.AwaitingAction, obs.Phase);
        string heroId = obs.Combatants.First(c => c.Side == 0).Id;
        string dummyId = obs.Combatants.First(c => c.Side == 1).Id;
        string strikeId = obs.PendingDecision!.Actions.First(a => a.ActionId == "bb-combat-rules:strike").Id;
        string missId = obs.PendingDecision!.Actions.First(a => a.ActionId == "bb-combat-rules:feint_miss").Id;
        string wandId = obs.PendingDecision!.Actions.First(a => a.ItemId == "bb-combat-rules:spark_wand").Id;

        // Round 1: Weapon HIT -> default damage (6) resolves AND set_track sets stamina to 17
        CampaignCombatCommandResult r1 = runner.Fights.SubmitCombat(new CombatCommand.UseAction(heroId, strikeId, [dummyId]), DeterministicRandom.Shared);
        Assert.True(r1.Accepted, r1.Reason);
        Assert.Equal(44m, r1.Observation.Combatants.First(c => c.Id == dummyId).Tracks["hp"]);
        Assert.Equal(17m, r1.Observation.Combatants.First(c => c.Id == heroId).Tracks["stamina"]);

        // Round 2: Forced MISS -> dummy HP stays 44 AND set_track sets stamina to 15
        CampaignCombatCommandResult r2 = runner.Fights.SubmitCombat(new CombatCommand.UseAction(heroId, missId, [dummyId]), DeterministicRandom.Shared);
        Assert.True(r2.Accepted, r2.Reason);
        Assert.Equal(44m, r2.Observation.Combatants.First(c => c.Id == dummyId).Tracks["hp"]);
        Assert.Equal(15m, r2.Observation.Combatants.First(c => c.Id == heroId).Tracks["stamina"]);

        // Round 3: Item-special (Spark Wand) -> deals 4 fire damage (44 -> 40) AND set_track sets stamina to 12
        CampaignCombatCommandResult r3 = runner.Fights.SubmitCombat(new CombatCommand.UseAction(heroId, wandId, [dummyId]), DeterministicRandom.Shared);
        Assert.True(r3.Accepted, r3.Reason);
        Assert.Equal(40m, r3.Observation.Combatants.First(c => c.Id == dummyId).Tracks["hp"]);
        Assert.Equal(12m, r3.Observation.Combatants.First(c => c.Id == heroId).Tracks["stamina"]);

        // Verify combat.action_resolved captured exact hit, miss, and item-special metadata in script state
        RustyTales.Sdk.Scripts.ModuleScriptState scriptMod = runner.State.Domains.Get(RustyTales.Sdk.Scripts.ScriptsSection.Instance).Of("bb-combat-camp");
        Assert.Equal(1, scriptMod.Fields["hits"].GetInt32());
        Assert.Equal(1, scriptMod.Fields["misses"].GetInt32());
        Assert.Equal(1, scriptMod.Fields["item_uses"].GetInt32());
        string eventsLog = scriptMod.Fields["events"].GetString()!;
        Assert.Contains("bb-combat-rules:strike|item=bb-combat-rules:broadsword|use=false|ok=true|hit=true|out=success|dmg=6", eventsLog, StringComparison.Ordinal);
        Assert.Contains("bb-combat-rules:feint_miss|item=|use=false|ok=false|hit=false|out=failure|dmg=0", eventsLog, StringComparison.Ordinal);
        Assert.Contains("bb-combat-rules:wand_zap|item=bb-combat-rules:spark_wand|use=true|ok=true|hit=true|out=resolved|dmg=4", eventsLog, StringComparison.Ordinal);
    }

    [Fact]
    public void CombatActionResolved_ReviewRegressions_ZeroMaxTargets_LethalTargetedReaction_AndSaveRestoreMidInterrupt()
    {
        using TempModules scratch = new();
        scratch.Manifest("bb-reg-art", """
            { "format": 1, "id": "bb-reg-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        string rulesDir = Path.Combine(scratch.Root, "bb-reg-rules");
        string campDir = Path.Combine(scratch.Root, "bb-reg-camp");
        Directory.CreateDirectory(rulesDir);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));

        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        {
          "format": 1,
          "id": "bb-reg-rules",
          "kind": "ruleset",
          "version": "1.0.0",
          "title": "Combat Action Resolved Regressions",
          "requires": [],
          "provenance": "Test."
        }
        """);

        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
        [
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20 },
          { "type": "track", "id": "hp", "name": "HP", "max": "10", "min": -20, "from_levels": true },
          { "type": "race", "id": "human", "name": "Human" },
          { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "10" }] },
          {
            "type": "check", "id": "always_hit", "name": "Always Hit",
            "roll": "20", "target": "10", "succeeds": "at-least",
            "tiers": [{ "name": "hit", "when": "check.total >= check.target" }]
          },
          {
            "type": "action", "id": "zero_cap", "name": "Zero Cap",
            "cost": { "action": 1 }, "target": "enemy", "max_targets": "0",
            "always": [{ "op": "damage", "amount": "2" }]
          },
          {
            "type": "action", "id": "sweep", "name": "Sweep",
            "cost": { "action": 1 }, "target": "all_enemies",
            "always": [{ "op": "damage", "amount": "2" }]
          },
          {
            "type": "action", "id": "lunge", "name": "Lunge",
            "cost": { "action": 1 }, "target": "enemy",
            "check": "always_hit",
            "outcomes": { "hit": [{ "op": "damage", "amount": "3" }] }
          },
          {
            "type": "action", "id": "counter_kill", "name": "Counter Kill",
            "cost": { "reaction": 0 }, "target": "enemy",
            "always": [{ "op": "damage", "amount": "99" }]
          },
          {
            "type": "action", "id": "guard_stance", "name": "Guard Stance",
            "cost": { "reaction": 0 }, "target": "self",
            "always": []
          },
          {
            "type": "reaction", "id": "lethal_riposte", "name": "Lethal Riposte",
            "trigger": "targeted", "cost": { "reaction": 1 },
            "use": { "action": "counter_kill" }
          },
          {
            "type": "reaction", "id": "damage_guard", "name": "Damage Guard",
            "trigger": "damaged", "cost": { "reaction": 1 },
            "use": { "action": "guard_stance" }
          },
          {
            "type": "character", "id": "riposte_foe", "name": "Riposte Foe",
            "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
            "stats": { "str": 10 },
            "combat": { "actions": [{ "action": "lunge" }], "reactions": ["lethal_riposte"] }
          },
          {
            "type": "character", "id": "guard_foe", "name": "Guard Foe",
            "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
            "stats": { "str": 10 },
            "combat": { "actions": [{ "action": "lunge" }], "reactions": ["damage_guard"] }
          },
          {
            "type": "combat", "id": "bout", "name": "Bout",
            "track": "hp", "round_seconds": 6,
            "initiative": "self.str", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
            "budget": [{ "id": "action", "per_turn": "1" }, { "id": "reaction", "per_turn": "1" }],
            "defeated": "self.hp <= 0", "dead": "self.hp <= -10"
          }
        ]
        """);

        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "bb-reg-camp",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Combat Regressions",
          "requires": [
            { "id": "bb-reg-rules", "version": ">=1.0.0" },
            { "id": "bb-reg-art", "version": ">=0.1.0" }
          ],
          "scripts": {
            "files": ["scripts/main.ts"],
            "state": {
              "log": { "type": "string", "default": "" }
            }
          },
          "provenance": "Test."
        }
        """);

        File.WriteAllText(Path.Combine(campDir, "scripts", "main.ts"), """
        on("combat.action_resolved", (ev, s) => {
          const entry = `${ev.action_id}|react=${ev.is_reaction}|ok=${ev.succeeded}|hit=${ev.hit}|out=${ev.outcome}|dmg=${ev.damage_dealt}|tgts=${ev.targets.length}`;
          set("log", s.log ? `${s.log}\n${entry}` : entry);
        });
        """);

        File.WriteAllText(Path.Combine(campDir, "defs.json"), """
        [
          {
            "type": "area", "id": "ring", "name": "Ring",
            "map": ["+--+", "|  |", "+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "north" } }
          },
          {
            "type": "character", "id": "hero", "name": "Hero",
            "race": "bb-reg-rules:human", "stats": { "str": 12 },
            "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
            "progression": { "levels": [{ "class": "bb-reg-rules:fighter", "gain": 10 }] },
            "combat": { "control": "manual", "actions": [{ "action": "bb-reg-rules:zero_cap" }, { "action": "bb-reg-rules:sweep" }, { "action": "bb-reg-rules:lunge" }], "reactions": ["bb-reg-rules:damage_guard"] }
          },
          {
            "type": "encounter", "id": "enc_riposte", "name": "Riposte",
            "members": [{ "character": "bb-reg-rules:riposte_foe", "count": "1" }]
          },
          {
            "type": "encounter", "id": "enc_guards", "name": "Guards",
            "members": [{ "character": "bb-reg-rules:guard_foe", "count": "2" }]
          },
          { "type": "event", "id": "start_riposte", "kind": "combat", "combat": "bb-reg-rules:bout", "encounter": "enc_riposte" },
          { "type": "event", "id": "start_guards", "kind": "combat", "combat": "bb-reg-rules:bout", "encounter": "enc_guards" },
          {
            "type": "campaign", "id": "main", "name": "Main",
            "party": { "min": 1, "max": 4 },
            "starting_party": ["hero"],
            "start": { "area": "ring", "entry": "start" }
          }
        ]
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

        // 1) R12122-1 & R12122-2: zero max_targets emits no_target; lethal targeted reaction emits interrupted with succeeded=false.
        CampaignRunner runner1 = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 3));
        runner1.Begin(DeterministicRandom.Shared);
        runner1.RunEvent(rules.Find(DefinitionTypes.Event, "bb-reg-camp:start_riposte", out _)!, DeterministicRandom.Shared);
        CombatObservation obs1 = runner1.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        string hero1 = obs1.Combatants.First(c => c.Side == 0).Id;
        string foe1 = obs1.Combatants.First(c => c.Side == 1).Id;
        string zeroCapId = obs1.PendingDecision!.Actions.First(a => a.ActionId == "bb-reg-rules:zero_cap").Id;
        CampaignCombatCommandResult zRes = runner1.Fights.SubmitCombat(new CombatCommand.UseAction(hero1, zeroCapId, [foe1]), DeterministicRandom.Shared);
        Assert.True(zRes.Accepted, zRes.Reason);
        string log1 = runner1.State.Domains.Get(RustyTales.Sdk.Scripts.ScriptsSection.Instance).Of("bb-reg-camp").Fields["log"].GetString()!;
        Assert.Contains("bb-reg-rules:zero_cap|react=false|ok=false|hit=false|out=no_target|dmg=0|tgts=0", log1, StringComparison.Ordinal);

        // Next round (or fresh fight): Hero lunges at Riposte Foe -> lethal targeted reaction kills hero before check -> interrupted & ok=false!
        CampaignRunner runner2 = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 4));
        runner2.Begin(DeterministicRandom.Shared);
        runner2.RunEvent(rules.Find(DefinitionTypes.Event, "bb-reg-camp:start_riposte", out _)!, DeterministicRandom.Shared);
        CombatObservation obs2 = runner2.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        string hero2 = obs2.Combatants.First(c => c.Side == 0).Id;
        string foe2 = obs2.Combatants.First(c => c.Side == 1).Id;
        string lungeId = obs2.PendingDecision!.Actions.First(a => a.ActionId == "bb-reg-rules:lunge").Id;
        CampaignCombatCommandResult rRes = runner2.Fights.SubmitCombat(new CombatCommand.UseAction(hero2, lungeId, [foe2]), DeterministicRandom.Shared);
        Assert.True(rRes.Accepted, rRes.Reason);
        string log2 = runner2.State.Domains.Get(RustyTales.Sdk.Scripts.ScriptsSection.Instance).Of("bb-reg-camp").Fields["log"].GetString()!;
        Assert.Contains("bb-reg-rules:lunge|react=false|ok=false|hit=false|out=interrupted|dmg=0|tgts=1", log2, StringComparison.Ordinal);

        // 2) R12122-3: Multi-target sweep interrupted for a manual reaction, saved and reloaded mid-interrupt, must emit identical 2-target / 4-damage outcome as uninterrupted!
        string RunSweep(bool saveMidInterrupt)
        {
            CampaignRunner r = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 5));
            r.Begin(DeterministicRandom.Shared);
            r.RunEvent(rules.Find(DefinitionTypes.Event, "bb-reg-camp:start_guards", out _)!, DeterministicRandom.Shared);
            CombatObservation startObs = r.Fights.ObserveCombat(DeterministicRandom.Shared)!;
            string hId = startObs.Combatants.First(c => c.Side == 0).Id;
            List<string> foes = startObs.Combatants.Where(c => c.Side == 1).Select(c => c.Id).ToList();
            // Switch both guards to manual so damaged reaction stops for a prompt mid-sweep!
            Assert.True(r.Fights.SetCombatController(foes[0], CombatControlMode.Manual, DeterministicRandom.Shared).Accepted);
            Assert.True(r.Fights.SetCombatController(foes[1], CombatControlMode.Manual, DeterministicRandom.Shared).Accepted);
            string sweepId = startObs.PendingDecision!.Actions.First(a => a.ActionId == "bb-reg-rules:sweep").Id;
            CampaignCombatCommandResult mid = r.Fights.SubmitCombat(new CombatCommand.UseAction(hId, sweepId, foes), DeterministicRandom.Shared);
            Assert.Equal(CombatDecisionKind.Interrupt, mid.Observation.PendingDecision!.Kind);
            string firstInterruptId = mid.Observation.PendingDecision.Id;

            if (saveMidInterrupt)
            {
                string json = SaveFile.ToJson(r.State, set);
                List<ModuleDiagnostic> problems = [];
                CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(json), "mid-combat.json", set, problems);
                Assert.True(loaded is not null, string.Join(Environment.NewLine, problems));
                r = new CampaignRunner(rules, loaded!);
                r.Fights.ObserveCombat(DeterministicRandom.Shared);
            }

            CampaignCombatCommandResult afterFirst = r.Fights.SubmitCombat(new CombatCommand.Decide(firstInterruptId), DeterministicRandom.Shared);
            Assert.Equal(CombatDecisionKind.Interrupt, afterFirst.Observation.PendingDecision!.Kind);
            CampaignCombatCommandResult done = r.Fights.SubmitCombat(new CombatCommand.Decide(afterFirst.Observation.PendingDecision.Id), DeterministicRandom.Shared);
            Assert.True(done.Accepted, done.Reason);
            return r.State.Domains.Get(RustyTales.Sdk.Scripts.ScriptsSection.Instance).Of("bb-reg-camp").Fields["log"].GetString()!;
        }

        string uninterruptedLog = RunSweep(saveMidInterrupt: false);
        string restoredLog = RunSweep(saveMidInterrupt: true);
        Assert.Contains("bb-reg-rules:sweep|react=false|ok=true|hit=true|out=resolved|dmg=4|tgts=2", uninterruptedLog, StringComparison.Ordinal);
        Assert.Equal(uninterruptedLog, restoredLog);
    }

    [Fact]
    public void InertAndRetainedKnownSpells_RoundTrip_Import_Show_AndRefuseCast()
    {
        using TempModules scratch = new();
        scratch.Manifest("bb-spell-art", """
            { "format": 1, "id": "bb-spell-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        string rulesDir = Path.Combine(scratch.Root, "bb-spell-rules");
        string campDir = Path.Combine(scratch.Root, "bb-spell-camp");
        Directory.CreateDirectory(rulesDir);
        Directory.CreateDirectory(campDir);

        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        {
          "format": 1,
          "id": "bb-spell-rules",
          "kind": "ruleset",
          "version": "1.0.0",
          "title": "Inert Spell Rules",
          "requires": [],
          "provenance": "Test."
        }
        """);

        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
        [
          { "type": "attribute", "id": "int", "name": "Intellect", "min": 3, "max": 20, "default": 12 },
          { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true, "min": 0 },
          { "type": "track", "id": "mp", "name": "Mana", "max": "10", "min": 0 },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "race", "id": "elf", "name": "Elf" },
          {
            "type": "character-creation",
            "id": "standard",
            "name": "Standard",
            "method": "array",
            "attributes": ["int"],
            "array": [12]
          },
          {
            "type": "class",
            "id": "mage",
            "name": "Mage",
            "levels": [ { "xp": 0, "hp": "8" } ]
          },
          {
            "type": "spell",
            "id": "real_heal",
            "name": "Real Heal",
            "lists": { "mage": 1 },
            "range": "touch",
            "duration": "instant",
            "area": "1 creature",
            "casting_time": "1 action",
            "cost": { "mp": "2" },
            "field": { "target": "self", "operations": [ { "op": "heal", "track": "hp", "amount": "4" } ] },
            "description": "A real castable spell."
          },
          {
            "type": "spell",
            "id": "inert_lore_rune",
            "name": "Inert Lore Rune",
            "lists": {},
            "inert": true,
            "range": "none",
            "duration": "none",
            "area": "none",
            "casting_time": "none",
            "description": "Tracked in spell bitmap; not castable."
          },
          {
            "type": "spell",
            "id": "unimplemented_spell",
            "name": "Unimplemented Spell",
            "lists": {},
            "range": "none",
            "duration": "none",
            "area": "none",
            "casting_time": "none",
            "description": "Lacks effect, field, contexts, and class list."
          }
        ]
        """);

        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "bb-spell-camp",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Inert Spell Campaign",
          "requires": [
            { "id": "bb-spell-rules", "version": ">=1.0.0" },
            { "id": "bb-spell-art", "version": ">=0.1.0" }
          ],
          "provenance": "Test."
        }
        """);

        File.WriteAllText(Path.Combine(campDir, "defs.json"), """
        [
          {
            "type": "area",
            "id": "sanctum",
            "name": "Sanctum",
            "map": ["+--+", "|  |", "+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "north" } }
          },
          {
            "type": "character",
            "id": "lyra",
            "name": "Lyra",
            "race": "bb-spell-rules:elf",
            "stats": { "int": 12 },
            "vitals": { "tracks": { "hp": { "current": 8, "max": 8 }, "mp": { "current": 10, "max": 10 } } },
            "progression": { "creation": "bb-spell-rules:standard", "levels": [{ "class": "bb-spell-rules:mage", "gain": 8 }], "experience": 0 },
            "spells": { "known": ["bb-spell-rules:real_heal", "bb-spell-rules:inert_lore_rune"] }
          },
          {
            "type": "campaign",
            "id": "main",
            "name": "Sanctum",
            "start": { "area": "sanctum", "entry": "start" },
            "party": { "min": 1, "max": 1 },
            "starting_party": ["lyra"]
          }
        ]
        """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        // 1) Non-retained CharacterFile with unimplemented_spell MUST STILL FAIL strict validation!
        string strictFailPath = Path.Combine(scratch.Root, "bad.json");
        File.WriteAllText(strictFailPath, """
        {
          "format": 1,
          "modules": [ { "id": "bb-spell-rules", "version": "1.0.0" } ],
          "name": "BadMage",
          "creation": "bb-spell-rules:standard",
          "race": "bb-spell-rules:elf",
          "levels": [ { "class": "bb-spell-rules:mage", "gain": 8 } ],
          "attributes": { "int": 12 },
          "tracks": { "hp": { "current": 8, "max": 8 }, "mp": { "current": 10 } },
          "spells": ["bb-spell-rules:unimplemented_spell"]
        }
        """);
        List<ModuleDiagnostic> strictProblems = [];
        Assert.Null(CharacterFile.Read(strictFailPath, set, strictProblems));
        Assert.NotEmpty(strictProblems);

        // 2) CharacterFile with inert_lore_rune (WITHOUT retained_spells) MUST SUCCEED and round-trip!
        string inertOkPath = Path.Combine(scratch.Root, "rune.json");
        File.WriteAllText(inertOkPath, """
        {
          "format": 1,
          "modules": [ { "id": "bb-spell-rules", "version": "1.0.0" } ],
          "name": "RuneMage",
          "creation": "bb-spell-rules:standard",
          "race": "bb-spell-rules:elf",
          "levels": [ { "class": "bb-spell-rules:mage", "gain": 8 } ],
          "attributes": { "int": 12 },
          "tracks": { "hp": { "current": 8, "max": 8 }, "mp": { "current": 10 } },
          "spells": ["bb-spell-rules:real_heal", "bb-spell-rules:inert_lore_rune"]
        }
        """);
        List<ModuleDiagnostic> inertProblems = [];
        Character? runeMage = CharacterFile.Read(inertOkPath, set, inertProblems);
        Assert.True(runeMage is not null, string.Join(Environment.NewLine, inertProblems));
        Assert.Empty(inertProblems);
        Assert.Contains(runeMage!.Spells, s => s.Id == "inert_lore_rune");

        // 3) CharacterFile with retained_spells: true MUST ALLOW unimplemented_spell without effect/field/contexts/class list!
        string retainedOkPath = Path.Combine(scratch.Root, "w7.json");
        File.WriteAllText(retainedOkPath, """
        {
          "format": 1,
          "modules": [ { "id": "bb-spell-rules", "version": "1.0.0" } ],
          "name": "W7Mage",
          "creation": "bb-spell-rules:standard",
          "race": "bb-spell-rules:elf",
          "levels": [ { "class": "bb-spell-rules:mage", "gain": 8 } ],
          "retained_spells": true,
          "attributes": { "int": 12 },
          "tracks": { "hp": { "current": 8, "max": 8 }, "mp": { "current": 10 } },
          "spells": ["bb-spell-rules:real_heal", "bb-spell-rules:inert_lore_rune", "bb-spell-rules:unimplemented_spell"]
        }
        """);
        List<ModuleDiagnostic> retainedProblems = [];
        Character? w7Mage = CharacterFile.Read(retainedOkPath, set, retainedProblems);
        Assert.True(w7Mage is not null, string.Join(Environment.NewLine, retainedProblems));
        Assert.Empty(retainedProblems);
        Assert.True(w7Mage!.RetainedSpells);
        Assert.Equal(3, w7Mage.Spells.Count);

        // Round-trip CharacterFile.ToJson -> Read -> CharacterImport -> tales character show
        string writtenPath = Path.Combine(scratch.Root, "w7mage.json");
        string serialized = CharacterFile.ToJson(w7Mage);
        File.WriteAllText(writtenPath, serialized);
        List<ModuleDiagnostic> reloadProblems = [];
        Character? reloadedChar = CharacterFile.Read(writtenPath, set, reloadProblems);
        Assert.True(reloadedChar is not null, string.Join(Environment.NewLine, reloadProblems));
        Assert.Empty(reloadProblems);
        Assert.Equal(3, reloadedChar!.Spells.Count);

        CharacterImportResult imported = CharacterImport.ImportFile(writtenPath, set, campaign);
        Assert.True(imported.Character is not null, string.Join(Environment.NewLine, imported.Problems));
        Assert.Equal(3, imported.Character!.Spells.Count);

        using (StringWriter showOut = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["character", "show", writtenPath, "--module", rulesDir], showOut, scratch.Root, TalesDomains.Default));
            string shown = showOut.ToString();
            Assert.Contains("Inert Lore Rune", shown, StringComparison.Ordinal);
            Assert.Contains("Unimplemented Spell", shown, StringComparison.Ordinal);
        }

        // 4) Campaign runtime: save/load preserves inert spells, casting inert spell refuses cleanly, combat omits it
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, [reloadedChar], seed: 11));
        runner.Begin(DeterministicRandom.Shared);

        IReadOnlyList<PlayFact> castInert = runner.Execute("cast 1 inert_lore_rune", DeterministicRandom.Shared);
        Assert.Contains(castInert, f => f is RefusedFact r && r.Reason.Contains("inert", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(runner.Spells.FieldSpellsOf(runner.State.Party[0]), offer => offer.Spell.Id == "inert_lore_rune");

        Combatant combatant = Combatant.FromCharacter(rules, runner.State.Party[0]);
        Assert.DoesNotContain(combatant.Uses, u => u.Spell?.Id == "inert_lore_rune");

        // Campaign save/load round-trip preserves inert + retained spells
        string saveJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState? loadedState = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "save.json", set, saveProblems);
        Assert.True(loadedState is not null, string.Join(Environment.NewLine, saveProblems));
        Assert.Empty(saveProblems);
        Assert.True(loadedState!.Party[0].RetainedSpells);
        Assert.Equal(3, loadedState.Party[0].Spells.Count);
    }

    [Fact]
    public void AdvancementStep_InteractiveMultiStep_Validation_SaveLoad_AndHeadlessChoices()
    {
        using TempModules scratch = new();
        scratch.Manifest("bb-adv-art", """
            { "format": 1, "id": "bb-adv-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        string rulesDir = Path.Combine(scratch.Root, "bb-adv-rules");
        string campDir = Path.Combine(scratch.Root, "bb-adv-camp");
        Directory.CreateDirectory(rulesDir);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));

        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        {
          "format": 1,
          "id": "bb-adv-rules",
          "kind": "ruleset",
          "version": "1.0.0",
          "title": "Advancement Step Rules",
          "requires": [],
          "provenance": "Test."
        }
        """);

        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
        [
          { "type": "attribute", "id": "int", "name": "Intellect", "min": 3, "max": 20, "default": 12 },
          { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true, "min": 0 },
          { "type": "track", "id": "mp", "name": "Mana", "max": "10", "min": 0 },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "race", "id": "human", "name": "Human" },
          {
            "type": "character-creation",
            "id": "standard",
            "name": "Standard",
            "method": "array",
            "attributes": ["int"],
            "array": [12]
          },
          {
            "type": "advancement",
            "id": "standard",
            "name": "Standard Advancement",
            "kind": "experience",
            "experience": "class",
            "defer_level_up": true
          },
          {
            "type": "class",
            "id": "mage",
            "name": "Mage",
            "levels": [
              { "xp": 0, "hp": "6" },
              { "xp": 100, "hp": "4" }
            ]
          },
          {
            "type": "spell",
            "id": "fireball",
            "name": "Fireball",
            "lists": { "mage": 1 },
            "range": "long",
            "duration": "instant",
            "area": "burst",
            "casting_time": "1 action",
            "field": { "target": "self", "text": "Boom." },
            "description": "Fire spell."
          },
          {
            "type": "spell",
            "id": "frost_ray",
            "name": "Frost Ray",
            "lists": { "mage": 1 },
            "range": "medium",
            "duration": "instant",
            "area": "1 target",
            "casting_time": "1 action",
            "field": { "target": "self", "text": "Chill." },
            "description": "Water spell."
          }
        ]
        """);

        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "bb-adv-camp",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Advancement Step Campaign",
          "requires": [
            { "id": "bb-adv-rules", "version": ">=1.0.0" },
            { "id": "bb-adv-art", "version": ">=0.1.0" }
          ],
          "scripts": {
            "files": ["scripts/main.ts"]
          },
          "provenance": "Test."
        }
        """);

        File.WriteAllText(Path.Combine(campDir, "scripts", "main.ts"), """
        hook("advancement.step", {
          when: () => true,
          run: (q) => {
            const choices = q.choices;
            if (q.step === "school" && q.selected === "forbidden") {
              return { error: "Forbidden school is sealed." };
            }
            if (!choices.school) {
              return {
                step: "school",
                prompt: `Choose a spell school for ${q.character.name} (L${q.level}):`,
                options: [
                  { id: "fire", label: "Fire Magic" },
                  { id: "water", label: "Water Magic" },
                  { id: "forbidden", label: "Forbidden Arts" }
                ]
              };
            }
            if (!choices.spell) {
              const opts = choices.school === "fire"
                ? [{ id: "bb-adv-rules:fireball", label: "Fireball" }]
                : [{ id: "bb-adv-rules:frost_ray", label: "Frost Ray" }];
              return {
                step: "spell",
                prompt: `Choose a ${choices.school} spell:`,
                options: opts
              };
            }
            op({ op: "learn_spell", member: q.character.id, spell: choices.spell as "bb-adv-rules:fireball" | "bb-adv-rules:frost_ray" });
            return { done: true, message: `${q.character.name} mastered ${choices.spell}!` };
          }
        });

        command("grant-xp", () => {
          op({ op: "award_xp", amount: 250, source: "quest" });
        });
        """);

        File.WriteAllText(Path.Combine(campDir, "defs.json"), """
        [
          {
            "type": "area",
            "id": "tower",
            "name": "Tower",
            "map": ["+--+", "|  |", "+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "north" } }
          },
          {
            "type": "character",
            "id": "aria",
            "name": "Aria",
            "race": "bb-adv-rules:human",
            "stats": { "int": 12 },
            "vitals": { "tracks": { "hp": { "current": 6, "max": 6 }, "mp": { "current": 10, "max": 10 } } },
            "progression": { "creation": "bb-adv-rules:standard", "levels": [{ "class": "bb-adv-rules:mage", "gain": 6 }], "experience": 0 }
          },
          {
            "type": "character",
            "id": "bram",
            "name": "Bram",
            "race": "bb-adv-rules:human",
            "stats": { "int": 12 },
            "vitals": { "tracks": { "hp": { "current": 6, "max": 6 }, "mp": { "current": 10, "max": 10 } } },
            "progression": { "creation": "bb-adv-rules:standard", "levels": [{ "class": "bb-adv-rules:mage", "gain": 6 }], "experience": 0 }
          },
          {
            "type": "campaign",
            "id": "main",
            "name": "Tower",
            "start": { "area": "tower", "entry": "start" },
            "party": { "min": 2, "max": 2 },
            "starting_party": ["aria", "bram"]
          }
        ]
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

        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 99));
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("grant-xp", DeterministicRandom.Shared);
        Assert.Equal(1, runner.State.Party[0].Level);
        Assert.Equal(1, runner.State.Party[1].Level);

        // 1) Interactive multi-step level-up for member 1 (Aria)
        IReadOnlyList<PlayFact> lvl1 = runner.Execute("level 1", DeterministicRandom.Shared);
        Assert.Equal(2, runner.State.Party[0].Level);
        Assert.True(runner.IsAwaitingInput());
        Assert.Contains(lvl1, f => f is MenuFact m && m.Text.Contains("Choose a spell school", StringComparison.Ordinal));
        Assert.Equal(3, runner.Choices.Options().Count);

        // Unrelated movement command is blocked while advancement choice awaits
        IReadOnlyList<PlayFact> blocked = runner.Execute("north", DeterministicRandom.Shared);
        Assert.Contains(blocked, f => f is RefusedFact);

        // Picking "forbidden" (option 3) triggers script validation error and keeps step open!
        IReadOnlyList<PlayFact> badPick = runner.Execute("choose 3", DeterministicRandom.Shared);
        Assert.Contains(badPick, f => f is RefusedFact r && r.Reason.Contains("Forbidden school is sealed", StringComparison.Ordinal));
        Assert.True(runner.IsAwaitingInput());
        Assert.Equal(3, runner.Choices.Options().Count);

        // Picking "fire" (bare "1") transitions to step 2 ("spell")
        IReadOnlyList<PlayFact> schoolPick = runner.Execute("1", DeterministicRandom.Shared);
        Assert.Contains(schoolPick, f => f is MenuFact m && m.Text.Contains("Choose a fire spell", StringComparison.Ordinal));
        Assert.Single(runner.Choices.Options());
        Assert.Equal("Fireball", runner.Choices.Options()[0].Label);

        // Save & reload mid-advancement step!
        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "mid-adv.json", set, saveProblems);
        Assert.True(loaded is not null, string.Join(Environment.NewLine, saveProblems));
        Assert.Empty(saveProblems);
        CampaignRunner resumed = new(rules, loaded!);
        Assert.True(resumed.IsAwaitingInput());
        Assert.Single(resumed.Choices.Options());
        Assert.Equal("Fireball", resumed.Choices.Options()[0].Label);

        // Finish step 2 after reload -> Aria learns Fireball and prompt clears!
        IReadOnlyList<PlayFact> spellPick = resumed.Execute("choose 1", DeterministicRandom.Shared);
        Assert.False(resumed.IsAwaitingInput());
        Assert.Contains(spellPick, f => f is TextFact t && t.Text.Contains("mastered bb-adv-rules:fireball", StringComparison.Ordinal));
        Assert.Contains(resumed.State.Party[0].Spells, s => s.Id == "fireball");

        // 2) Headless one-shot level-up for member 2 (Bram) with pre-supplied --choice flags!
        // R12024-1: First verify a pre-supplied --choice rejected by hook's { error } preserves Pending and re-emits the menu!
        CampaignRunner retryRunner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 99));
        retryRunner.Begin(DeterministicRandom.Shared);
        retryRunner.Execute("grant-xp", DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> rejectedPreSupplied = retryRunner.Execute("level 2 --choice school=forbidden", DeterministicRandom.Shared);
        Assert.Contains(rejectedPreSupplied, f => f is RefusedFact r && r.Reason.Contains("Forbidden school is sealed.", StringComparison.Ordinal));
        Assert.Contains(rejectedPreSupplied, f => f is MenuFact m && m.Text.Contains("Choose a spell school for Bram", StringComparison.Ordinal));
        Assert.NotNull(PartyDomain.StateOf(retryRunner.State.Domains).PendingAdvancement);
        Assert.True(retryRunner.IsAwaitingInput());
        Assert.Equal(3, retryRunner.Choices.Options().Count);
        IReadOnlyList<PlayFact> retrySchool = retryRunner.Execute("choose 2", DeterministicRandom.Shared);
        Assert.Contains(retrySchool, f => f is MenuFact m && m.Text.Contains("Choose a water spell", StringComparison.Ordinal));
        IReadOnlyList<PlayFact> retrySpell = retryRunner.Execute("choose 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(retrySpell, f => f is RefusedFact);
        Assert.Null(PartyDomain.StateOf(retryRunner.State.Domains).PendingAdvancement);
        Assert.Single(retryRunner.State.Party[1].Spells, s => s.Id == "frost_ray");

        IReadOnlyList<PlayFact> headless = resumed.Execute("level 2 --choice school=water --choice spell=bb-adv-rules:frost_ray", DeterministicRandom.Shared);
        Assert.DoesNotContain(headless, f => f is RefusedFact);
        Assert.False(resumed.IsAwaitingInput());
        Assert.Equal(2, resumed.State.Party[1].Level);
        Assert.Contains(resumed.State.Party[1].Spells, s => s.Id == "frost_ray");
    }

    [Fact]
    public void AdvancementStep_PreSuppliedChoiceErrorPreservesPending_AndTrainerGateAdmitsChooseAndCancel()
    {
        using TempModules scratch = new();
        scratch.Manifest("bb-adv-reg-art", """
            { "format": 1, "id": "bb-adv-reg-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        string rulesDir = Path.Combine(scratch.Root, "bb-adv-reg-rules");
        string campDir = Path.Combine(scratch.Root, "bb-adv-reg-camp");
        Directory.CreateDirectory(rulesDir);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));

        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        {
          "format": 1,
          "id": "bb-adv-reg-rules",
          "kind": "ruleset",
          "version": "1.0.0",
          "title": "Advancement Step Regression Rules",
          "requires": [],
          "provenance": "Test."
        }
        """);

        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
        [
          { "type": "attribute", "id": "int", "name": "Intellect", "min": 3, "max": 20, "default": 12 },
          { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true, "min": 0 },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "race", "id": "human", "name": "Human" },
          {
            "type": "character-creation",
            "id": "standard",
            "name": "Standard",
            "method": "array",
            "attributes": ["int"],
            "array": [12]
          },
          {
            "type": "advancement",
            "id": "standard",
            "name": "Standard Advancement",
            "kind": "experience",
            "experience": "class",
            "defer_level_up": true,
            "training": { "cost": "0", "currency": "bb-adv-reg-rules:gold", "days": "0" }
          },
          {
            "type": "class",
            "id": "mage",
            "name": "Mage",
            "levels": [
              { "xp": 0, "hp": "6" },
              { "xp": 100, "hp": "4" }
            ]
          },
          {
            "type": "spell",
            "id": "fireball",
            "name": "Fireball",
            "lists": { "mage": 1 },
            "range": "long",
            "duration": "instant",
            "area": "burst",
            "casting_time": "1 action",
            "field": { "target": "self", "text": "Boom." },
            "description": "Fire spell."
          },
          {
            "type": "spell",
            "id": "frost_ray",
            "name": "Frost Ray",
            "lists": { "mage": 1 },
            "range": "medium",
            "duration": "instant",
            "area": "1 target",
            "casting_time": "1 action",
            "field": { "target": "self", "text": "Chill." },
            "description": "Water spell."
          }
        ]
        """);

        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "bb-adv-reg-camp",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Advancement Step Regression Campaign",
          "requires": [
            { "id": "bb-adv-reg-rules", "version": ">=1.0.0" },
            { "id": "bb-adv-reg-art", "version": ">=0.1.0" }
          ],
          "scripts": {
            "files": ["scripts/main.ts"]
          },
          "provenance": "Test."
        }
        """);

        File.WriteAllText(Path.Combine(campDir, "scripts", "main.ts"), """
        hook("advancement.step", {
          when: () => true,
          run: (q) => {
            const choices = q.choices;
            if (q.step === "school" && q.selected === "forbidden") {
              return { error: "Forbidden school is sealed." };
            }
            if (!choices.school) {
              return {
                step: "school",
                prompt: `Choose a spell school for ${q.character.name}:`,
                allow_cancel: q.trained,
                options: [
                  { id: "fire", label: "Fire Magic" },
                  { id: "water", label: "Water Magic" },
                  { id: "forbidden", label: "Forbidden Arts" }
                ]
              };
            }
            if (!choices.spell) {
              const opts = choices.school === "fire"
                ? [{ id: "bb-adv-reg-rules:fireball", label: "Fireball" }]
                : [{ id: "bb-adv-reg-rules:frost_ray", label: "Frost Ray" }];
              return {
                step: "spell",
                prompt: `Choose a ${choices.school} spell:`,
                allow_cancel: q.trained,
                options: opts
              };
            }
            op({ op: "learn_spell", member: q.character.id, spell: choices.spell as "bb-adv-reg-rules:fireball" | "bb-adv-reg-rules:frost_ray" });
            return { done: true, message: `${q.character.name} mastered ${choices.spell}!` };
          }
        });

        command("grant-xp", () => {
          op({ op: "award_xp", amount: 500, source: "quest" });
        });
        """);

        File.WriteAllText(Path.Combine(campDir, "defs.json"), """
        [
          {
            "type": "area",
            "id": "tower",
            "name": "Tower",
            "map": ["+--+", "|  |", "+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "north" } }
          },
          { "type": "event", "id": "guild_trainer", "kind": "training", "text": "Welcome to the Guildhall." },
          {
            "type": "character",
            "id": "aria",
            "name": "Aria",
            "race": "bb-adv-reg-rules:human",
            "stats": { "int": 12 },
            "vitals": { "tracks": { "hp": { "current": 6, "max": 6 } } },
            "progression": { "creation": "bb-adv-reg-rules:standard", "levels": [{ "class": "bb-adv-reg-rules:mage", "gain": 6 }], "experience": 0 }
          },
          {
            "type": "character",
            "id": "bram",
            "name": "Bram",
            "race": "bb-adv-reg-rules:human",
            "stats": { "int": 12 },
            "vitals": { "tracks": { "hp": { "current": 6, "max": 6 } } },
            "progression": { "creation": "bb-adv-reg-rules:standard", "levels": [{ "class": "bb-adv-reg-rules:mage", "gain": 6 }], "experience": 0 }
          },
          {
            "type": "character",
            "id": "cora",
            "name": "Cora",
            "race": "bb-adv-reg-rules:human",
            "stats": { "int": 12 },
            "vitals": { "tracks": { "hp": { "current": 6, "max": 6 } } },
            "progression": { "creation": "bb-adv-reg-rules:standard", "levels": [{ "class": "bb-adv-reg-rules:mage", "gain": 6 }], "experience": 0 }
          },
          {
            "type": "campaign",
            "id": "main",
            "name": "Tower",
            "start": { "area": "tower", "entry": "start" },
            "party": { "min": 3, "max": 3 },
            "starting_party": ["aria", "bram", "cora"]
          }
        ]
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

        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 99));
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("grant-xp", DeterministicRandom.Shared);

        // R12024-2: opening a default non-interruptible training gate and running `train` admits `choose`, bare numbers, and `cancel`!
        Definition trainer = rules.Find(DefinitionTypes.Event, "bb-adv-reg-camp:guild_trainer", out _) ?? throw new InvalidOperationException("trainer missing");
        runner.RunEvent(trainer, DeterministicRandom.Shared);
        Assert.True(runner.IsAwaitingInput());

        // R12024-1 inside trainer: `train 1 --choice school=forbidden` refuses with hook error, preserves Pending, and lets player finish via `choose`!
        IReadOnlyList<PlayFact> rejectedPreSupplied = runner.Execute("train 1 --choice school=forbidden", DeterministicRandom.Shared);
        Assert.Contains(rejectedPreSupplied, f => f is RefusedFact r && r.Reason.Contains("Forbidden school is sealed.", StringComparison.Ordinal));
        Assert.Contains(rejectedPreSupplied, f => f is MenuFact m && m.Text.Contains("Choose a spell school for Aria", StringComparison.Ordinal));
        Assert.NotNull(PartyDomain.StateOf(runner.State.Domains).PendingAdvancement);
        Assert.Equal(3, runner.Choices.Options().Count);

        IReadOnlyList<PlayFact> retrySchool = runner.Execute("choose 2", DeterministicRandom.Shared);
        Assert.Contains(retrySchool, f => f is MenuFact m && m.Text.Contains("Choose a water spell", StringComparison.Ordinal));
        IReadOnlyList<PlayFact> retrySpell = runner.Execute("choose 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(retrySpell, f => f is RefusedFact);
        Assert.Null(PartyDomain.StateOf(runner.State.Domains).PendingAdvancement);
        Assert.Single(runner.State.Party[0].Spells, s => s.Id == "frost_ray");

        // Train Bram -> opens advancement.step inside the open training gate
        IReadOnlyList<PlayFact> trainBram = runner.Execute("train 2", DeterministicRandom.Shared);
        Assert.Contains(trainBram, f => f is MenuFact m && m.Text.Contains("Choose a spell school for Bram", StringComparison.Ordinal));
        Assert.NotNull(PartyDomain.StateOf(runner.State.Domains).PendingAdvancement);

        // While advancement choice awaits, `choose 1` and bare `1` MUST NOT be refused by the trainer gate!
        IReadOnlyList<PlayFact> pickInTrainer = runner.Execute("choose 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(pickInTrainer, f => f is RefusedFact);
        Assert.Contains(pickInTrainer, f => f is MenuFact m && m.Text.Contains("Choose a fire spell", StringComparison.Ordinal));

        IReadOnlyList<PlayFact> barePickInTrainer = runner.Execute("1", DeterministicRandom.Shared);
        Assert.DoesNotContain(barePickInTrainer, f => f is RefusedFact);
        Assert.Null(PartyDomain.StateOf(runner.State.Domains).PendingAdvancement);
        Assert.Single(runner.State.Party[1].Spells, s => s.Id == "fireball");

        // Trainer gate is still open -> train Cora and test `cancel` (allowed because q.trained == true)
        IReadOnlyList<PlayFact> trainCora = runner.Execute("train 3", DeterministicRandom.Shared);
        Assert.Contains(trainCora, f => f is MenuFact m && m.Text.Contains("Choose a spell school for Cora", StringComparison.Ordinal));
        Assert.NotNull(PartyDomain.StateOf(runner.State.Domains).PendingAdvancement);

        IReadOnlyList<PlayFact> cancelInTrainer = runner.Execute("cancel", DeterministicRandom.Shared);
        Assert.DoesNotContain(cancelInTrainer, f => f is RefusedFact);
        Assert.Contains(cancelInTrainer, f => f is TextFact t && t.Text.Contains("Advancement choice cancelled.", StringComparison.Ordinal));
        Assert.Null(PartyDomain.StateOf(runner.State.Domains).PendingAdvancement);

        // Normal trainer `leave` works once advancement finishes
        IReadOnlyList<PlayFact> leaveTrainer = runner.Execute("leave", DeterministicRandom.Shared);
        Assert.DoesNotContain(leaveTrainer, f => f is RefusedFact);
        Assert.False(runner.IsAwaitingInput());
    }

    [Fact]
    public void OutgoingWeaponDamageModifiers_RespectTargetTagsWhenUsedAndEmitProvenance()
    {
        using TempModules scratch = new();
        scratch.Manifest("bb-slayer-art", """
            { "format": 1, "id": "bb-slayer-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        string rulesDir = Path.Combine(scratch.Root, "bb-slayer-rules");
        string campDir = Path.Combine(scratch.Root, "bb-slayer-camp");
        Directory.CreateDirectory(rulesDir);
        Directory.CreateDirectory(campDir);

        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        {
          "format": 1,
          "id": "bb-slayer-rules",
          "kind": "ruleset",
          "version": "1.0.0",
          "title": "Slayer Rules",
          "requires": [],
          "provenance": "Test."
        }
        """);

        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
        [
          { "type": "attribute", "id": "atk", "name": "Attack", "min": 1, "max": 50, "default": 20 },
          { "type": "attribute", "id": "ac", "name": "Armor", "min": 1, "max": 50, "default": 5 },
          { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true, "min": 0 },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "race", "id": "human", "name": "Human" },
          { "type": "slot", "id": "weapon", "name": "Weapon", "kinds": ["weapon"], "count": 2 },
          { "type": "slot", "id": "ring", "name": "Ring", "kinds": ["ring"], "count": 1 },
          {
            "type": "character-creation",
            "id": "standard",
            "name": "Standard",
            "method": "array",
            "attributes": ["atk", "ac"],
            "array": [20, 5]
          },
          {
            "type": "check",
            "id": "hit",
            "name": "Hit",
            "roll": "1d20",
            "bonus": "self.atk",
            "target": "target.ac",
            "succeeds": "at-least"
          },
          {
            "type": "action",
            "id": "weapon_strike",
            "name": "Weapon Strike",
            "target": "enemy",
            "parameters": ["damage"],
            "cost": { "action": 1 },
            "check": "hit",
            "outcomes": {
              "success": [ { "op": "damage", "amount": "use.damage", "damage_type": "physical" } ]
            }
          },
          {
            "type": "action",
            "id": "rock_blast",
            "name": "Rock Blast",
            "target": "enemy",
            "cost": { "action": 1 },
            "always": [ { "op": "damage", "amount": "10", "damage_type": "physical" } ]
          },
          {
            "type": "item",
            "id": "dragon_slayer",
            "name": "Dragon Slayer",
            "kind": "weapon",
            "weight": 4,
            "cost": 500,
            "currency": "gold",
            "parameters": { "damage": "10" },
            "modifiers": [
              { "outgoing_damage": "physical", "multiplier": "3", "against": "target.tag.dragon", "when_used": true }
            ]
          },
          {
            "type": "item",
            "id": "iron_bow",
            "name": "Iron Bow",
            "kind": "weapon",
            "weight": 3,
            "cost": 40,
            "currency": "gold",
            "parameters": { "damage": "10" }
          },
          {
            "type": "item",
            "id": "slayer_ring",
            "name": "Ring of Dragonbane",
            "kind": "ring",
            "weight": 0.1,
            "cost": 200,
            "currency": "gold",
            "modifiers": [
              { "outgoing_damage": "physical", "value": "2", "against": "target.tag.dragon" }
            ]
          },
          {
            "type": "class",
            "id": "knight",
            "name": "Knight",
            "levels": [ { "xp": 0, "hp": "50" } ],
            "actions": [
              { "action": "weapon_strike", "from_item": "weapon" },
              { "action": "rock_blast" }
            ]
          },
          {
            "type": "combat",
            "id": "battle",
            "name": "Battle",
            "track": "hp",
            "initiative": "self.atk",
            "initiative_by": "creature",
            "initiative_order": "highest-first",
            "initiative_each": "round",
            "round_seconds": 6,
            "defeated": "self.hp <= 0",
            "dead": "never",
            "budget": [ { "id": "action", "per_turn": 1 } ],
            "round_limit": 10
          },
          {
            "type": "character",
            "id": "red_dragon",
            "name": "Red Dragon",
            "tags": ["dragon"],
            "stats": { "atk": 1, "ac": 1 },
            "vitals": { "tracks": { "hp": { "max": 200, "current": 200 } } },
            "combat": { "actions": [ { "action": "rock_blast" } ] }
          },
          {
            "type": "character",
            "id": "goblin",
            "name": "Goblin",
            "tags": ["goblin"],
            "stats": { "atk": 1, "ac": 1 },
            "vitals": { "tracks": { "hp": { "max": 100, "current": 100 } } },
            "combat": { "actions": [ { "action": "rock_blast" } ] }
          },
          {
            "type": "encounter",
            "id": "dragon_and_goblin",
            "name": "Dragon and Goblin",
            "members": [
              { "character": "red_dragon", "count": "1" },
              { "character": "goblin", "count": "1" }
            ]
          }
        ]
        """);

        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "bb-slayer-camp",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Slayer Campaign",
          "requires": [
            { "id": "bb-slayer-rules", "version": ">=1.0.0" },
            { "id": "bb-slayer-art", "version": ">=0.1.0" }
          ],
          "provenance": "Test."
        }
        """);

        File.WriteAllText(Path.Combine(campDir, "defs.json"), """
        [
          {
            "type": "area",
            "id": "lair",
            "name": "Lair",
            "map": ["+--+", "|  |", "+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "north" } }
          },
          { "type": "event", "id": "fight_dragon", "kind": "combat", "encounter": "bb-slayer-rules:dragon_and_goblin" },
          {
            "type": "character",
            "id": "roland",
            "name": "Sir Roland",
            "race": "bb-slayer-rules:human",
            "stats": { "atk": 30, "ac": 30 },
            "vitals": { "tracks": { "hp": { "current": 200, "max": 200 } } },
            "progression": { "creation": "bb-slayer-rules:standard", "levels": [{ "class": "bb-slayer-rules:knight", "gain": 200 }], "experience": 0 },
            "combat": { "control": "manual" },
            "belongings": {
              "equipment": ["bb-slayer-rules:dragon_slayer", "bb-slayer-rules:iron_bow", "bb-slayer-rules:slayer_ring"]
            }
          },
          {
            "type": "campaign",
            "id": "main",
            "name": "Lair",
            "start": { "area": "lair", "entry": "start" },
            "party": { "min": 1, "max": 1 },
            "starting_party": ["roland"]
          }
        ]
        """);

        // Verify schema mentions outgoing_damage and when_used
        using (StringWriter itemSchema = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "item"], itemSchema, RepoRoot, TalesDomains.Default));
            string schemaTxt = itemSchema.ToString();
            Assert.Contains("outgoing_damage", schemaTxt, StringComparison.Ordinal);
            Assert.Contains("when_used", schemaTxt, StringComparison.Ordinal);
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 13));
        runner.Begin(DeterministicRandom.Shared);
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "bb-slayer-camp:fight_dragon", out _)!, DeterministicRandom.Shared);

        CombatObservation obs = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        string heroId = obs.Combatants.First(c => c.Side == 0).Id;
        string dragonId = obs.Combatants.First(c => c.Name == "Red Dragon").Id;
        string goblinId = obs.Combatants.First(c => c.Name == "Goblin").Id;
        string swordChoice = obs.PendingDecision!.Actions.First(a => a.Name.Contains("Dragon Slayer", StringComparison.Ordinal)).Id;
        string bowChoice = obs.PendingDecision!.Actions.First(a => a.Name.Contains("Iron Bow", StringComparison.Ordinal)).Id;
        string rockChoice = obs.PendingDecision!.Actions.First(a => a.ActionId == "bb-slayer-rules:rock_blast").Id;

        // 1) Dragon Slayer vs Red Dragon: (10 + 2 ring) * 3 sword = 36 damage + DamageModifierFact provenance!
        int before1 = obs.Facts.Count;
        CampaignCombatCommandResult r1 = runner.Fights.SubmitCombat(new CombatCommand.UseAction(heroId, swordChoice, [dragonId]), DeterministicRandom.Shared);
        Assert.True(r1.Accepted, r1.Reason);
        List<CombatFact> round1Facts = r1.Observation.Facts.Skip(before1).ToList();
        Assert.Contains(round1Facts, f => f is DamageModifierFact dm && dm.SourceName == "Dragon Slayer" && dm.Multiplier == 3m && dm.AdjustedAmount == 36m);
        Assert.Equal(164m, r1.Observation.Combatants.First(c => c.Id == dragonId).Tracks["hp"]);

        // 2) Iron Bow vs Red Dragon: Dragon Slayer (when_used: true) does NOT apply; only Ring (+2) applies => 12 damage (164 -> 152)!
        int before2 = r1.Observation.Facts.Count;
        CampaignCombatCommandResult r2 = runner.Fights.SubmitCombat(new CombatCommand.UseAction(heroId, bowChoice, [dragonId]), DeterministicRandom.Shared);
        Assert.True(r2.Accepted, r2.Reason);
        List<CombatFact> round2Facts = r2.Observation.Facts.Skip(before2).ToList();
        Assert.DoesNotContain(round2Facts, f => f is DamageModifierFact dm && dm.SourceName == "Dragon Slayer");
        Assert.Contains(round2Facts, f => f is DamageModifierFact dm && dm.SourceName == "Ring of Dragonbane" && dm.AdjustedAmount == 12m);
        Assert.Equal(152m, r2.Observation.Combatants.First(c => c.Id == dragonId).Tracks["hp"]);

        // 3) Rock Blast (unarmed physical) vs Red Dragon: Dragon Slayer does NOT apply; only Ring (+2) applies => 12 damage (152 -> 140)!
        int before3 = r2.Observation.Facts.Count;
        CampaignCombatCommandResult r3 = runner.Fights.SubmitCombat(new CombatCommand.UseAction(heroId, rockChoice, [dragonId]), DeterministicRandom.Shared);
        Assert.True(r3.Accepted, r3.Reason);
        List<CombatFact> round3Facts = r3.Observation.Facts.Skip(before3).ToList();
        Assert.DoesNotContain(round3Facts, f => f is DamageModifierFact dm && dm.SourceName == "Dragon Slayer");
        Assert.Equal(140m, r3.Observation.Combatants.First(c => c.Id == dragonId).Tracks["hp"]);

        // 4) Dragon Slayer vs Goblin (no dragon tag): neither modifier applies => exact 10 damage (100 -> 90), zero DamageModifierFact!
        int before4 = r3.Observation.Facts.Count;
        CampaignCombatCommandResult r4 = runner.Fights.SubmitCombat(new CombatCommand.UseAction(heroId, swordChoice, [goblinId]), DeterministicRandom.Shared);
        Assert.True(r4.Accepted, r4.Reason);
        List<CombatFact> round4Facts = r4.Observation.Facts.Skip(before4).ToList();
        Assert.DoesNotContain(round4Facts, f => f is DamageModifierFact);
        Assert.Equal(90m, r4.Observation.Combatants.First(c => c.Id == goblinId).Tracks["hp"]);
    }

    [Fact]
    public void CursedGearLocks_ShopRepairUncurseHooks_And_BulkSetAllItemState_PersistAcrossSaveLoad()
    {
        using TempModules scratch = new();
        scratch.Manifest("bb-shop-art", """
            { "format": 1, "id": "bb-shop-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        string rulesDir = Path.Combine(scratch.Root, "bb-shop-rules");
        string campDir = Path.Combine(scratch.Root, "bb-shop-camp");
        Directory.CreateDirectory(rulesDir);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));

        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        {
          "format": 1,
          "id": "bb-shop-rules",
          "kind": "ruleset",
          "version": "1.0.0",
          "title": "Cursed & Repair Rules",
          "requires": [],
          "provenance": "Test."
        }
        """);

        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
        [
          { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
          { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true, "min": 0 },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "economy", "id": "econ", "sell_fraction": 0.5 },
          { "type": "race", "id": "human", "name": "Human" },
          { "type": "slot", "id": "head", "name": "Head", "kinds": ["helm"], "count": 1 },
          { "type": "slot", "id": "hand", "name": "Hand", "kinds": ["weapon"], "count": 1 },
          {
            "type": "character-creation",
            "id": "standard",
            "name": "Standard",
            "method": "array",
            "attributes": ["str"],
            "array": [12]
          },
          { "type": "item_state", "id": "broken", "value_type": "boolean", "initial": "false", "description": "Whether the item is broken." },
          {
            "type": "item",
            "id": "cursed_helm",
            "name": "Cursed Helm",
            "kind": "helm",
            "cursed": true,
            "weight": 2,
            "cost": 100,
            "currency": "gold"
          },
          {
            "type": "item",
            "id": "steel_sword",
            "name": "Steel Sword",
            "kind": "weapon",
            "cursed": false,
            "state": { "broken": "false" },
            "weight": 3,
            "cost": 80,
            "currency": "gold"
          },
          {
            "type": "item",
            "id": "iron_shield",
            "name": "Iron Shield",
            "kind": "shield",
            "state": { "broken": "false" },
            "weight": 4,
            "cost": 60,
            "currency": "gold"
          },
          {
            "type": "item",
            "id": "satchel",
            "name": "Leather Satchel",
            "kind": "container",
            "container": { "spaces": 4 },
            "weight": 1,
            "cost": 15,
            "currency": "gold"
          },
          {
            "type": "class",
            "id": "guard",
            "name": "Guard",
            "levels": [ { "xp": 0, "hp": "20" } ]
          }
        ]
        """);

        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "bb-shop-camp",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Cursed & Repair Campaign",
          "requires": [
            { "id": "bb-shop-rules", "version": ">=1.0.0" },
            { "id": "bb-shop-art", "version": ">=0.1.0" }
          ],
          "scripts": {
            "files": ["scripts/main.ts"],
            "state": {
              "tx_log": { "type": "string", "default": "" }
            }
          },
          "provenance": "Test."
        }
        """);

        File.WriteAllText(Path.Combine(campDir, "scripts", "main.ts"), """
        hook("shop.transaction", {
          when: (q) => q.action === "repair" || q.action === "uncurse",
          run: (q, s) => {
            set("tx_log", s.tx_log ? `${s.tx_log},${q.action}:${q.item}` : `${q.action}:${q.item}`);
            return { total_price: q.total_price };
          }
        });

        command("hex-and-break", () => {
          op({ op: "set_all_item_state", state: "broken", value: true, scope: "all" });
          op({ op: "set_all_item_state", state: "cursed", value: true, scope: "worn", kind: "weapon" });
        });

        command("bulk-restore", () => {
          op({ op: "set_all_item_state", state: "broken", value: false, only_where_equals: true });
          op({ op: "set_all_item_state", state: "cursed", value: false, only_where_equals: true });
        });

        command("tx-log", (_args, s) => {
          say(s.tx_log);
        });
        """);

        File.WriteAllText(Path.Combine(campDir, "defs.json"), """
        [
          {
            "type": "area",
            "id": "market",
            "name": "Market",
            "map": ["+--+", "|  |", "+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "north" } }
          },
          {
            "type": "event",
            "id": "smith",
            "kind": "shop",
            "text": "Welcome to the Smithy.",
            "items": [ { "item": "bb-shop-rules:steel_sword" } ],
            "buying": { "currency": "bb-shop-rules:gold" },
            "uncurse_fraction": 0.5,
            "repair_fraction": 0.25
          },
          {
            "type": "character",
            "id": "kira",
            "name": "Kira",
            "race": "bb-shop-rules:human",
            "stats": { "str": 12 },
            "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
            "progression": { "creation": "bb-shop-rules:standard", "levels": [{ "class": "bb-shop-rules:guard", "gain": 20 }], "experience": 0 },
            "belongings": {
              "balances": { "gold": 500 },
              "equipment": ["bb-shop-rules:cursed_helm", "bb-shop-rules:steel_sword"],
              "pack": ["bb-shop-rules:iron_shield"]
            }
          },
          {
            "type": "campaign",
            "id": "main",
            "name": "Market",
            "start": { "area": "market", "entry": "start" },
            "party": { "min": 1, "max": 1 },
            "starting_party": ["kira"]
          }
        ]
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

        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 5));
        runner.Begin(DeterministicRandom.Shared);

        // Runtime-curse steel_sword and break steel_sword + iron_shield via set_all_item_state
        runner.Execute("hex-and-break", DeterministicRandom.Shared);
        Character kira = runner.State.Party[0];
        Assert.True(kira.Equipment.CopyAt(0).Cursed); // cursed_helm
        Assert.True(kira.Equipment.CopyAt(1).Cursed); // runtime-cursed steel_sword
        Assert.True(kira.Equipment.CopyAt(1).State["broken"].Boolean);
        Assert.True(runner.State.Inventory.CopyAt(0)!.State["broken"].Boolean);

        // Save & reload preserves runtime curse and broken state!
        string saved = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState? reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "cursed.json", set, saveProblems);
        Assert.True(reloadedState is not null, string.Join(Environment.NewLine, saveProblems));
        Assert.Empty(saveProblems);
        runner = new CampaignRunner(rules, reloadedState!);
        kira = runner.State.Party[0];
        Assert.True(kira.Equipment.CopyAt(0).Cursed);
        Assert.True(kira.Equipment.CopyAt(1).Cursed);
        Assert.True(kira.Equipment.CopyAt(1).State["broken"].Boolean);

        // Audit ALL cursed worn locks: unequip, move, discard, drop!
        Assert.Contains(runner.Execute("unequip 1 cursed_helm", DeterministicRandom.Shared), f => f is RefusedFact r && r.Reason.Contains("cursed", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(runner.Execute("unequip 1 steel_sword", DeterministicRandom.Shared), f => f is RefusedFact r && r.Reason.Contains("cursed", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(runner.Execute("move 1/head pack/2", DeterministicRandom.Shared), f => f is RefusedFact r && r.Reason.Contains("cursed", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(runner.Execute("discard 1/head", DeterministicRandom.Shared), f => f is RefusedFact r && r.Reason.Contains("cursed", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, kira.Equipment.Count); // Neither discarded nor unequipped!

        string helmPlace = $"worn:{kira.Id}:head:0";
        Assert.Contains(runner.Execute($"drop {helmPlace}", DeterministicRandom.Shared), f => f is RefusedFact r && r.Reason.Contains("cursed", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, kira.Equipment.Count);

        // Open shop: verify sell & give refuse cursed worn items, while repair & uncurse fire shop.transaction!
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "bb-shop-camp:smith", out _)!, DeterministicRandom.Shared);
        ShopFact snapshot = runner.Shop.Snapshot()!;
        int helmNum = snapshot.Carried.First(c => c.Item.Id == "cursed_helm").Number;
        int swordNum = snapshot.Carried.First(c => c.Item.Id == "steel_sword").Number;

        Assert.Contains(runner.Execute($"sell {helmNum}", DeterministicRandom.Shared), f => f is RefusedFact r && r.Reason.Contains("cursed", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(runner.Execute($"give {helmNum}", DeterministicRandom.Shared), f => f is RefusedFact r && r.Reason.Contains("cursed", StringComparison.OrdinalIgnoreCase));

        // Repair steel_sword (80 * 0.25 = 20 gold) and uncurse cursed_helm (100 * 0.5 = 50 gold) through shop.transaction!
        IReadOnlyList<PlayFact> repairFacts = runner.Execute($"repair {swordNum}", DeterministicRandom.Shared);
        Assert.Contains(repairFacts, f => f is ItemRepairedFact);
        Assert.False(kira.Equipment.CopyAt(1).State["broken"].Boolean);

        IReadOnlyList<PlayFact> uncurseFacts = runner.Execute($"uncurse {helmNum}", DeterministicRandom.Shared);
        Assert.Contains(uncurseFacts, f => f is ItemUncursedFact);
        Assert.False(kira.Equipment.CopyAt(0).Cursed);
        Assert.Equal(430m, kira.Balances["gold"]);

        runner.Execute("leave", DeterministicRandom.Shared);

        // Verify shop.transaction saw both repair and uncurse
        string txLog = string.Join("\n", runner.Execute("tx-log", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("repair:bb-shop-rules:steel_sword", txLog, StringComparison.Ordinal);
        Assert.Contains("uncurse:bb-shop-rules:cursed_helm", txLog, StringComparison.Ordinal);

        // Now uncursed helm CAN be unequipped!
        IReadOnlyList<PlayFact> unequipOk = runner.Execute("unequip 1 cursed_helm", DeterministicRandom.Shared);
        Assert.DoesNotContain(unequipOk, f => f is RefusedFact);
        Assert.Single(kira.Equipment);

        // Bulk restore fixes remaining broken iron_shield and uncurses steel_sword via set_all_item_state
        runner.Execute("bulk-restore", DeterministicRandom.Shared);
        Assert.False(kira.Equipment.CopyAt(0).Cursed);
        Assert.False(runner.State.Inventory.CopyAt(0)!.State["broken"].Boolean);

        // R12157-1: Nested container contents (two broken items inside a satchel in the shared pack, plus a loose broken item)
        // must ALL be updated by set_all_item_state and persist across save/reload!
        Definition satchelDef = rules.Find(DefinitionTypes.Item, "bb-shop-rules:satchel", out _)!;
        Definition shieldDef = rules.Find(DefinitionTypes.Item, "bb-shop-rules:iron_shield", out _)!;
        Definition swordDef = rules.Find(DefinitionTypes.Item, "bb-shop-rules:steel_sword", out _)!;
        ItemCopy bagWithTwoBroken = new(
            satchelDef,
            null,
            [
                ItemCopy.Default(shieldDef).With("broken", RustyTales.Kernel.Expressions.Value.Of(true)),
                ItemCopy.Default(swordDef).With("broken", RustyTales.Kernel.Expressions.Value.Of(true)),
            ]);
        runner.State.Inventory.Put(0, ItemCopy.Default(shieldDef).With("broken", RustyTales.Kernel.Expressions.Value.Of(true)));
        runner.State.Inventory.Add(bagWithTwoBroken);

        runner.Execute("bulk-restore", DeterministicRandom.Shared);
        Assert.False(runner.State.Inventory.CopyAt(0)!.State["broken"].Boolean);
        ItemCopy restoredBag = Assert.Single(runner.State.Inventory.Copies, c => c.Item.Id == "satchel");
        Assert.Equal(2, restoredBag.Contents.OfType<ItemCopy>().Count());
        Assert.All(restoredBag.Contents.OfType<ItemCopy>(), child => Assert.False(child.State["broken"].Boolean));

        // Verify nested repairs survive save & reload!
        string savedAfterBag = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> bagSaveProblems = [];
        CampaignState? reloadedBagState = SaveFile.Read(Encoding.UTF8.GetBytes(savedAfterBag), "bag-repaired.json", set, bagSaveProblems);
        Assert.True(reloadedBagState is not null, string.Join(Environment.NewLine, bagSaveProblems));
        ItemCopy reloadedBag = Assert.Single(reloadedBagState!.Inventory.Copies, c => c.Item.Id == "satchel");
        Assert.Equal(2, reloadedBag.Contents.OfType<ItemCopy>().Count());
        Assert.All(reloadedBag.Contents.OfType<ItemCopy>(), child => Assert.False(child.State["broken"].Boolean));
    }
}
