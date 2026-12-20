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

        // 1. exploration.pass fires on blocked move, look, unknown command, AND valid step (+1 min each!),
        //    while turn.after fires ONLY on the valid turn-consuming step!
        long gameMsStart = state.Time.GameMs;
        runner.Execute("north", DeterministicRandom.Shared);   // blocked by north wall -> refused=true, consumed_turn=false
        runner.Execute("look", DeterministicRandom.Shared);    // look -> refused=false, consumed_turn=false
        runner.Execute("xyzzy", DeterministicRandom.Shared);   // unknown -> refused=true, consumed_turn=false
        runner.Execute("east", DeterministicRandom.Shared);    // valid step -> refused=false, consumed_turn=true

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

        // 2. Configurable rest cadence (12 ten-minute ticks = 2 hours, check_every = 6):
        //    - First rest: safe, completes all 12 ticks, advances roaming parties on check ticks 6 and 12!
        runner.Execute("do-rest", DeterministicRandom.Shared);
        Assert.Equal(2m, state.Variables["rest_check_ticks"].Number);
        Assert.Equal("completed", state.Variables["rest_outcome"].Text);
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

        //    - Trade handoff via engage_roaming(mode="trade"):
        IReadOnlyList<PlayFact> tradeFacts = reloaded.Execute("trade-rival", DeterministicRandom.Shared);
        Assert.Contains(tradeFacts.Select(f => f.Describe()), t => t.Contains("Rival Scout offers to trade", StringComparison.Ordinal));

        // 4. Dynamic wandering encounter selection & multi-group + level composition via wandering.select_encounter:
        //    Step east onto [2, 0] (zone="ambush_zone") -> triggers scripted wandering encounter with 2 groups
        //    (2 Wolves at level 5 row 1 + 1 Shaman at level 7 row 2)!
        reloaded.Execute("enable-wandering", DeterministicRandom.Shared);
        reloaded.Execute("east", DeterministicRandom.Shared);
        CombatObservation? fightObs = reloaded.Fights.ObserveCombat(DeterministicRandom.Shared);
        Assert.NotNull(fightObs);
        List<CombatantObservation> enemies = fightObs!.Combatants.Where(c => c.Side == 1).ToList();
        Assert.Equal(3, enemies.Count);
        Assert.Equal(2, enemies.Count(e => e.MonsterId == "wld-rules:wolf" && e.Group == 0 && e.Row == 1));
        Assert.Equal(1, enemies.Count(e => e.MonsterId == "wld-rules:shaman" && e.Group == 1 && e.Row == 2));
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
              {
                "type": "resting",
                "id": "ten_min_camp",
                "unit": "minutes",
                "unit_minutes": 10,
                "check_every": 6,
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
                "xp": 15,
                "tracks": { "hp": "20" },
                "actions": [ { "action": "wait" } ]
              },
              {
                "type": "monster",
                "id": "shaman",
                "name": "Shaman",
                "xp": 25,
                "tracks": { "hp": "25" },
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
                "actions": [ { "action": "wait" } ]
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
                "start": { "area": "road", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["aria", "borin"],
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

            command("trade-rival", () => {
                op({ op: "engage_roaming", party: "rival_1", mode: "trade" });
            });

            on("turn.after", () => {
                const cur = Number(read("vars.turn_count"));
                op({ op: "set_variable", variable: "wld-camp:turn_count", value: cur + 1 });
            });

            on("exploration.pass", (e) => {
                const passes = Number(read("vars.pass_count")) + 1;
                op({ op: "set_variable", variable: "wld-camp:pass_count", value: passes });
                if (e.refused) {
                    op({ op: "set_variable", variable: "wld-camp:refused_passes", value: Number(read("vars.refused_passes")) + 1 });
                }
                if (e.pass <= 4) {
                    op({ op: "advance_time", minutes: 1, reason: "exploration_pass" });
                    if (e.pass % 2 === 0) {
                        const members = party();
                        const idx = ((e.pass / 2) - 1) % members.length;
                        const target = members[idx];
                        if (target) {
                            op({ op: "apply", creature: target.name, do: { op: "damage", track: "wld-rules:hp", amount: "1" } });
                        }
                    }
                }
            });

            hook("rest.tick", (q) => {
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
                    return JSON.stringify({
                        name: "Zone Ambush",
                        combat: "wld-rules:standard",
                        groups: [
                            { monster: "wld-rules:wolf", count: 2, group: 0, row: 1, level: 5 },
                            { monster: "wld-rules:shaman", count: 1, group: 1, row: 2, level: 7 }
                        ]
                    });
                }
                return "none";
            });

            hook("roaming.turn", (q) => {
                if (q.party !== "rival_1") {
                    return false;
                }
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
}
