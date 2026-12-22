using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk.Scripts;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// End-to-end tests for Den #11646 (<c>step_body</c>, <c>interrupt_action</c>,
/// <c>tactics.body_moved</c>, <c>tactics.action_completed</c>) and Den #11647
/// (<c>formation.positions[].vital</c> and <c>defeat_party</c>).
/// </summary>
public sealed class TacticsScriptManeuverTests
{
    [Fact]
    public void ChargeCommandStepsForwardStopsOnEnemyContactUnlocksAndFiresMelee()
    {
        using TempModules scratch = new();
        string camp = WriteManeuverFixture(
            scratch,
            scriptState: """ "charging": false, "steps_left": 0 """,
            scriptTs: """
            command("charge", (_words, state) => {
                if (state.charging) {
                    return "already charging.";
                }

                set("charging", true);
                set("steps_left", 3);
                op({ op: "interrupt_action", body: "party" });
                op({ op: "step_body", body: "party", direction: "forward", speed_ms: 100, ignore_lock: true });
                say("charge started");
                return undefined;
            });

            command("lock-move", () => {
                set("charging", true);
                return undefined;
            });

            command("unlock-move", () => {
                set("charging", false);
                return undefined;
            });

            hook("tactics.may_move", (q, state) => {
                if (q.party && state.charging) {
                    return "locked while charging";
                }

                return undefined;
            });

            on("tactics.body_moved", (ev, state) => {
                if (!ev.party || !state.charging) {
                    return;
                }

                const remaining = state.steps_left - 1;
                if (ev.blocked || ev.contact_body !== null || remaining <= 0) {
                    set("charging", false);
                    set("steps_left", 0);
                    say(`charge_end at=${ev.to.x},${ev.to.y} blocked=${ev.blocked} contact=${ev.contact_body ?? "none"}`);
                    if (ev.contact_body !== null) {
                        for (const m of party().members) {
                            if (!m.vitals.down) {
                                op({ op: "start_action", actor: m.id, action: "rules:bayonet", at: ev.contact_body });
                                break;
                            }
                        }
                    }

                    return;
                }

                set("steps_left", remaining);
                op({ op: "step_body", body: "party", direction: "forward", speed_ms: 100, ignore_lock: true });
            });

            on("tactics.action_completed", (ev) => {
                const name = party().members.find(member => member.id === ev.actor)?.name ?? ev.actor;
                say(`action_event actor=${name} action=${ev.action} outcome=${ev.outcome} cause=${ev.cause ?? "none"}`);
            });
            """);

        // Verify tsc accepts the new operations and events in tales.d.ts.
        using StringWriter valOut = new();
        int valCode = TalesCli.Run(["module", "validate", camp], valOut, scratch.Root);
        Assert.True(valCode == 0, valOut.ToString());

        string dts = File.ReadAllText(Path.Combine(camp, ModuleScripts.OutDirectory, "tales.d.ts"));
        Assert.Contains("\"tactics.body_moved\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"tactics.action_completed\"", dts, StringComparison.Ordinal);
        Assert.Contains("op: \"step_body\"", dts, StringComparison.Ordinal);
        Assert.Contains("op: \"interrupt_action\"", dts, StringComparison.Ordinal);
        Assert.Contains("op: \"defeat_party\"", dts, StringComparison.Ordinal);

        // Start a slow reload, trigger charge, try manual move (must be refused while charging),
        // advance clock to step [0,0] -> [1,0] -> [2,0] where enemy sits at [3,0] -> contact melee fires,
        // then verify manual movement is unlocked again (back to [1,0]).
        scratch.Write("charge.script", """
            lock-move
            back
            unlock-move
            act rules:reload Ada
            charge
            wait 250ms
            wait 250ms
            back
            wait 250ms
            """);

        using StringWriter playOut = new();
        int playCode = TalesCli.Run(["play", "--campaign", camp, "--seed", "5", "--script", "charge.script", "--json"], playOut, scratch.Root);
        Assert.True(playCode == 0, playOut.ToString());
        string json = playOut.ToString();

        Assert.DoesNotContain("script_failed", json, StringComparison.Ordinal);
        // Reload was interrupted by charge -> action_completed fired with outcome=interrupted, cause=order.
        Assert.Contains("action_event actor=Ada action=rules:reload outcome=interrupted cause=order", json, StringComparison.Ordinal);
        // Manual "back" during charge was blocked by tactics.may_move.
        Assert.Contains("locked while charging", json, StringComparison.Ordinal);
        // Party stepped 2 cells to [2,0] and stopped early on contact with goblins at [3,0].
        Assert.Contains("charge_end at=2,0 blocked=false contact=goblins", json, StringComparison.Ordinal);
        // Contact melee bayonet strike completed cleanly!
        Assert.Contains("action_event actor=Ada action=rules:bayonet outcome=completed cause=none", json, StringComparison.Ordinal);

        // Final step ("back" after charge ended) succeeded and moved party from [2,0] to [1,0].
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement lastStep = doc.RootElement.GetProperty("transcript").EnumerateArray().Last();
        Assert.Contains(lastStep.GetProperty("facts").EnumerateArray(), f =>
            f.GetProperty("kind").GetString() == "body_arrived"
            && f.GetProperty("arrived").GetProperty("at").GetProperty("x").GetInt32() == 1);
    }

    [Fact]
    public void VitalFormationPositionFallImmediatelyTriggersPartyDefeat()
    {
        using TempModules scratch = new();
        string camp = WriteManeuverFixture(
            scratch,
            scriptState: """ "defeat_hook_seen": false, "defeated_outcome": "" """,
            scriptTs: """
            hook("party.defeat", () => {
                return undefined;
            });

            on("party.defeated", (ev) => {
                set("defeated_outcome", ev.outcome);
                say(`party_defeated outcome=${ev.outcome}`);
            });

            command("strike-commander", () => {
                op({ op: "run_operations", operations: "rules:mortal_blow", creature: "tale.ada" });
                return undefined;
            });
            """,
            vitalCommander: true);

        using StringWriter valOut = new();
        Assert.True(TalesCli.Run(["module", "validate", camp], valOut, scratch.Root) == 0, valOut.ToString());

        // Ada is in the vital commander slot; Brom is alive at full HP in the rear slot.
        // Downing Ada must immediately trigger party defeat and stop further script execution.
        scratch.Write("vital.script", """
            strike-commander
            forward
            """);
        using StringWriter playOut = new();
        int playCode = TalesCli.Run(["play", "--campaign", camp, "--seed", "9", "--script", "vital.script", "--json"], playOut, scratch.Root);
        Assert.True(playCode == 0, playOut.ToString());
        string json = playOut.ToString();

        Assert.Contains("party_defeated outcome=ended", json, StringComparison.Ordinal);
        using JsonDocument doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("ended").GetBoolean());
        JsonElement forwardStep = doc.RootElement.GetProperty("transcript").EnumerateArray().Last();
        Assert.Equal("forward", forwardStep.GetProperty("command").GetString());
        Assert.Contains(forwardStep.GetProperty("facts").EnumerateArray(), f =>
            f.GetProperty("kind").GetString() == "refused"
            && f.GetProperty("text").GetString()!.Contains("adventure has ended", StringComparison.Ordinal));
    }

    [Fact]
    public void DefeatPartyScriptOperationTriggersStandardPartyDefeatPipeline()
    {
        using TempModules scratch = new();
        string camp = WriteManeuverFixture(
            scratch,
            scriptState: """ "ended_by_hook": false """,
            scriptTs: """
            command("surrender", () => {
                op({ op: "defeat_party", reason: "The standard fell." });
                return undefined;
            });

            on("party.defeated", (ev) => {
                say(`surrendered outcome=${ev.outcome}`);
            });
            """,
            vitalCommander: false);

        using StringWriter valOut = new();
        Assert.True(TalesCli.Run(["module", "validate", camp], valOut, scratch.Root) == 0, valOut.ToString());

        scratch.Write("surrender.script", """
            surrender
            forward
            """);
        using StringWriter playOut = new();
        int playCode = TalesCli.Run(["play", "--campaign", camp, "--seed", "9", "--script", "surrender.script", "--json"], playOut, scratch.Root);
        Assert.True(playCode == 0, playOut.ToString());
        string json = playOut.ToString();

        Assert.Contains("The standard fell.", json, StringComparison.Ordinal);
        Assert.Contains("surrendered outcome=ended", json, StringComparison.Ordinal);
        using JsonDocument doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("ended").GetBoolean());
        JsonElement forwardStep = doc.RootElement.GetProperty("transcript").EnumerateArray().Last();
        Assert.Equal("forward", forwardStep.GetProperty("command").GetString());
        Assert.Contains(forwardStep.GetProperty("facts").EnumerateArray(), f =>
            f.GetProperty("kind").GetString() == "refused"
            && f.GetProperty("text").GetString()!.Contains("adventure has ended", StringComparison.Ordinal));
    }

    private static string WriteManeuverFixture(TempModules modules, string scriptState, string scriptTs, bool vitalCommander = false)
    {
        modules.Module("rules", "ruleset");
        string vitalField = vitalCommander ? ", \"vital\": true" : "";
        modules.Write("rules/defs.json", $$"""
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "class", "id": "soldier", "name": "Soldier", "levels": [{ "xp": 0, "hp": "10" }] },
              { "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" },
              { "type": "combat", "id": "skirmish", "name": "Skirmish", "round_seconds": 6, "track": "hp", "budget": [{ "id": "action", "per_turn": 1 }], "initiative": "1d6", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "defeated": "self.hp <= 0" },
              { "type": "monster", "id": "goblin", "name": "Goblin", "tracks": { "hp": "20" }, "actions": [], "xp": 10 },
              { "type": "operations", "id": "mortal_blow", "operations": [{ "op": "damage", "track": "hp", "amount": "50" }] },
              {
                "type": "timed_action",
                "id": "reload",
                "name": "Reload",
                "windup_ms": "500",
                "recovery_ms": "100",
                "interruptible": ["windup"]
              },
              {
                "type": "timed_action",
                "id": "bayonet",
                "name": "Bayonet",
                "windup_ms": "40",
                "commit_ms": "20",
                "effect_ms": "20",
                "recovery_ms": "40",
                "target": { "shape": "line", "range": 1 },
                "hit": [{ "op": "damage", "track": "hp", "amount": "5" }]
              },
              {
                "type": "body",
                "id": "company_body",
                "name": "Company",
                "faction": "party",
                "step_ms": 200,
                "turn_ms": 100,
                "actions": ["reload", "bayonet"]
              },
              {
                "type": "body",
                "id": "goblin_body",
                "name": "Goblins",
                "faction": "enemy",
                "step_ms": 300,
                "turn_ms": 150,
                "actions": []
              },
              {
                "type": "formation",
                "id": "line",
                "name": "Line",
                "positions": [
                  { "at": [0, 0], "label": "commander", "roles": ["commander"], "fixed": true{{vitalField}} },
                  { "at": [0, 1], "label": "rank", "roles": ["rank"] }
                ],
                "strikeable": "self.hp > 0"
              }
            ]
            """);

        modules.Module("art", "assets");
        string campaign = modules.Manifest("tale", $$"""
            {
              "format": 1,
              "id": "tale",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Maneuver Tale",
              "requires": [{{TempModules.Require("rules", "*")}}, {{TempModules.Require("art", "*")}}],
              "provenance": "Test fixture.",
              "scripts": { "files": ["scripts/maneuver.ts"], "state": { {{scriptState}} } }
            }
            """);
        modules.Write("tale/scripts/maneuver.ts", scriptTs);
        modules.Write("tale/defs.json", """
            [
              {
                "type": "npc",
                "id": "ada",
                "character": {
                  "name": "Ada",
                  "creation": "rules:c",
                  "levels": [{ "class": "rules:soldier", "gain": 10 }],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 10, "max": 10 } },
                  "balances": {},
                  "equipment": [],
                  "conditions": []
                }
              },
              {
                "type": "npc",
                "id": "brom",
                "character": {
                  "name": "Brom",
                  "creation": "rules:c",
                  "levels": [{ "class": "rules:soldier", "gain": 10 }],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 10, "max": 10 } },
                  "balances": {},
                  "equipment": [],
                  "conditions": []
                }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+--+--+",
                  "|              |",
                  "+--+--+--+--+--+"
                ],
                "entries": { "in": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "hall_tactics",
                "area": "hall",
                "bodies": [
                  { "id": "party", "body": "rules:company_body", "party": true },
                  {
                    "id": "goblins",
                    "body": "rules:goblin_body",
                    "at": [3, 0],
                    "facing": "west",
                    "members": [{ "id": "g1", "monster": "rules:goblin", "name": "Goblin" }]
                  }
                ]
              },
              {
                "type": "campaign",
                "id": "tale",
                "name": "Maneuver Tale",
                "start": { "area": "hall", "entry": "in" },
                "party": { "min": 1, "max": 2 },
                "starting_party": ["ada", "brom"],
                "formation": "rules:line"
              }
            ]
            """);
        return campaign;
    }
}
