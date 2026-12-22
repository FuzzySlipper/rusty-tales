using System.Text.Json.Nodes;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// End-to-end verification of the auto-bridged TypeScript script surface:
/// - Bridge #1: <c>op({ op: "command", line })</c> auto-bridged to all registered <c>ICommand</c>s with recursion guard.
/// - Bridge #2: <c>op({ op: "apply", creature?, do?, operations? })</c> auto-projected from <c>OperationTypes.CampaignSafe</c> (including <c>give_item</c>, <c>take_item</c>, <c>give_currency</c>, <c>take_currency</c>, <c>set_variable</c>).
/// - Bridge #3: <c>expr(expression, member?)</c> auto-exposing all registered expression functions and campaign/character roots.
/// - Bridge #4: <c>slice(key)</c> auto-bridged from <c>DomainRegistry.Slices</c> (including new <c>party</c>, <c>pack</c>, <c>balances</c> slices).
/// - Bridge #5: <c>op({ op: "event", event })</c> auto-projected from registered &amp; built-in <c>event</c> kinds (launching inline <c>combat</c>, etc.).
/// - Cross-repo ergonomics: <c>tactics.may_move</c> <c>from_script</c> flag and <c>scene.check.spell</c> <c>item_costs</c> reagent enforcement.
/// </summary>
public sealed class AutoScriptSurfaceTests
{
    [Fact]
    public void AutoBridgedScriptSurface_CompilesWithTscAndExecutesSlicesExprApplyCommandAndInlineEvent()
    {
        using TempModules scratch = new();
        string artDir = scratch.Module("auto-art", "assets");
        string rulesDir = scratch.Module("auto-rules", "ruleset");
        scratch.Write("auto-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 99, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "track", "id": "mp", "name": "MP", "max": "20", "start": "20" },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "item", "id": "pure_might", "name": "Pure Might", "kind": "consumable", "cost": 50, "currency": "gold", "weight": 1 },
              { "type": "item", "id": "garlic", "name": "Garlic", "kind": "reagent", "cost": 2, "currency": "gold", "weight": 0.1 },
              { "type": "item", "id": "rations", "name": "Rations", "kind": "consumable", "cost": 5, "currency": "gold", "weight": 1 },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["might"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "mage", "name": "Mage", "levels": [{ "xp": 0, "hp": "30" }] },
              { "type": "check", "id": "always_pass", "name": "Auto", "roll": "1d20", "target": "1", "succeeds": "at-least" },
              {
                "type": "spell",
                "id": "create_food",
                "name": "Create Food",
                "lists": { "mage": 1 },
                "range": "self",
                "duration": "instant",
                "area": "self",
                "casting_time": "1 action",
                "description": "Conjures rations.",
                "cost": { "mp": "2" },
                "item_costs": [{ "item": "garlic", "count": 1 }],
                "field": {
                  "target": "self",
                  "operations": [
                    { "op": "give_item", "item": "rations", "count": "2" }
                  ],
                  "text": "Fresh rations materialize."
                }
              },
              {
                "type": "action",
                "id": "strike",
                "name": "Strike",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [{ "op": "damage", "track": "hp", "amount": "5" }]
              },
              {
                "type": "monster",
                "id": "slime",
                "name": "Slime",
                "tracks": { "hp": "10" },
                "stats": { "might": 8 },
                "actions": [{ "action": "strike" }],
                "xp": 10
              },
              {
                "type": "combat",
                "id": "std_combat",
                "name": "Combat",
                "track": "hp",
                "round_seconds": 6,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "initiative": "self.might",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "defeated": "self.hp <= 0"
              }
            ]
            """);

        string campDir = scratch.Module("auto-camp", "campaign");
        scratch.Write("auto-camp/module.json", """
            {
              "format": 1,
              "id": "auto-camp",
              "title": "Auto Script Surface Fixture",
              "kind": "campaign",
              "version": "0.1.0",
              "provenance": "Original test fixture.",
              "requires": [
                { "id": "auto-rules", "version": "^0.1.0" },
                { "id": "auto-art", "version": "^0.1.0" }
              ],
              "scripts": {
                "files": ["scripts/auto_bridge.ts"],
                "state": {
                  "last_gold": 0,
                  "last_might": 0,
                  "had_potion": false,
                  "seen_from_script": false
                }
              }
            }
            """);

        scratch.Write("auto-camp/campaign.json", """
            [
              { "type": "variable", "id": "wind_dir", "value_type": "text", "initial": "'calm'" },
              {
                "type": "npc",
                "id": "ada",
                "character": {
                  "name": "Ada",
                  "creation": "auto-rules:std",
                  "levels": [{ "class": "auto-rules:mage", "gain": 30 }],
                  "experience": 0,
                  "attributes": { "might": 10 },
                  "tracks": { "hp": { "current": 30, "max": 30 }, "mp": { "current": 20, "max": 20 } },
                  "balances": { "gold": 50 },
                  "equipment": [],
                  "pack": ["auto-rules:pure_might", "auto-rules:garlic", "auto-rules:garlic"],
                  "spells": ["auto-rules:create_food"],
                  "conditions": []
                }
              },
              {
                "type": "encounter",
                "id": "arena_bout",
                "name": "Arena Slime",
                "monsters": [{ "monster": "auto-rules:slime", "count": 1 }]
              },
              {
                "type": "event",
                "id": "reagent_ritual",
                "kind": "check",
                "member": 1,
                "spell": "auto-rules:create_food",
                "check": "auto-rules:always_pass",
                "on_success": "ritual_ok",
                "on_failure": "ritual_fail"
              },
              { "type": "event", "id": "ritual_ok", "kind": "text", "text": "Ritual succeeded." },
              { "type": "event", "id": "ritual_fail", "kind": "text", "text": "Ritual failed." },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "camp",
                "name": "Auto Surface Camp",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["ada"]
              }
            ]
            """);

        scratch.Write("auto-camp/scripts/auto_bridge.ts", """
            // Exercise every auto-bridged TS API with strict tsc typechecking!
            command("probe", () => {
              const bals = slice("balances") as { totals: Record<string, number> };
              const hasPotion = expr("carried(item.id == 'pure_might') > 0") === true;
              const might = Number(expr("self.might", "auto-camp.ada"));
              set("last_gold", bals.totals.gold ?? 0);
              set("last_might", might);
              set("had_potion", hasPotion);
              say(`gold=${bals.totals.gold} might=${might} potion=${hasPotion}`);
            });

            command("drink-pure", () => {
              if (expr("carried(item.id == 'pure_might') > 0") !== true) {
                return "No Pure Might potion in pack.";
              }
              op({
                op: "apply",
                creature: "auto-camp.ada",
                operations: [
                  { op: "take_item", item: "auto-rules:pure_might", count: "1" },
                  { op: "alter_stat", stat: "might", amount: "5" },
                  { op: "set_variable", variable: "auto-camp:wind_dir", value: "'north'" }
                ]
              });
              return;
            });

            command("bounty", () => {
              op({ op: "apply", do: { op: "give_currency", currency: "auto-rules:gold", amount: "200" } });
            });

            command("pay-fine", () => {
              op({ op: "apply", do: { op: "take_currency", currency: "auto-rules:gold", amount: "100" } });
            });

            command("conjure", () => {
              op({ op: "command", line: "cast 1 auto-rules:create_food" });
            });

            command("arena", () => {
              op({
                op: "event",
                event: {
                  kind: "combat",
                  combat: "auto-rules:std_combat",
                  encounter: "auto-camp:arena_bout"
                }
              });
            });

            command("self-loop", () => {
              op({ op: "command", line: "self-loop" });
            });

            hook("tactics.may_move", (query) => {
              if (query.from_script) {
                return null;
              }
              return undefined;
            });
            """);

        // Validate & compile TS via `tales module validate` (generates scripts/out/tales.d.ts and runs tsc!).
        using StringWriter validateOut = new();
        int exit = TalesCli.Run(["module", "validate", campDir], validateOut, scratch.Root);
        Assert.True(exit == TalesCli.Ok, $"tales module validate failed:\n{validateOut}");

        // Verify generated tales.d.ts auto-surfaced all 5 bridges + from_script.
        string dts = File.ReadAllText(Path.Combine(campDir, "scripts", "out", "tales.d.ts"));
        Assert.Contains("type InlineOp =", dts, StringComparison.Ordinal);
        Assert.Contains("\"give_currency\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"take_item\"", dts, StringComparison.Ordinal);
        Assert.Contains("type InlineEvent =", dts, StringComparison.Ordinal);
        Assert.Contains("\"combat\"", dts, StringComparison.Ordinal);
        Assert.Contains("type SliceKey =", dts, StringComparison.Ordinal);
        Assert.Contains("\"balances\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"pack\"", dts, StringComparison.Ordinal);
        Assert.Contains("declare function slice(key: SliceKey): unknown;", dts, StringComparison.Ordinal);
        Assert.Contains("declare function expr(expression: string, member?: string): number | boolean | string;", dts, StringComparison.Ordinal);
        Assert.Contains("readonly from_script: boolean;", dts, StringComparison.Ordinal);

        // Run the compiled campaign deterministically!
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // 1. slice("balances") + expr(...) read live state accurately.
        List<PlayFact> probeFacts = runner.Execute("probe", DeterministicRandom.Shared);
        Assert.Contains(probeFacts, f => f.Describe().Contains("gold=50 might=10 potion=true", StringComparison.Ordinal));

        // 2. Inline apply consumes Pure Might potion, raises might to 15, sets variable wind_dir = "north".
        runner.Execute("drink-pure", DeterministicRandom.Shared);
        Assert.Equal(15m, runner.State.Party[0].Attributes["might"]);
        Assert.Equal("north", runner.State.Variables["wind_dir"].Text);
        Assert.DoesNotContain(runner.State.Party[0].Pack.Copies, c => c.Item.Id == "pure_might");

        // Drinking a second time is refused because expr("carried(...)") sees the item is gone!
        List<PlayFact> secondDrink = runner.Execute("drink-pure", DeterministicRandom.Shared);
        Assert.Contains(secondDrink, f => f is RefusedFact r && r.Reason.Contains("No Pure Might", StringComparison.Ordinal));

        // 3. Inline give_currency / take_currency actually update real party gold.
        runner.Execute("bounty", DeterministicRandom.Shared);
        Assert.Equal(250m, runner.State.Party[0].Balances["gold"]);
        runner.Execute("pay-fine", DeterministicRandom.Shared);
        Assert.Equal(150m, runner.State.Party[0].Balances["gold"]);

        // 4. Bridge #1: op({ op: "command", line: "cast 1 auto-rules:create_food" }) casts real spell, spends 1 garlic, gives 2 rations!
        int garlicBefore = runner.State.CarriedCopies.Count(c => c.Item.Id == "garlic");
        Assert.Equal(2, garlicBefore);
        runner.Execute("conjure", DeterministicRandom.Shared);
        Assert.Equal(1, runner.State.CarriedCopies.Count(c => c.Item.Id == "garlic"));
        Assert.Equal(2, runner.State.CarriedCopies.Count(c => c.Item.Id == "rations"));

        // 5. Ergonomics: scene.check.spell now enforces & consumes spell.item_costs (last garlic)!
        Definition ritual = rules.Find(DefinitionTypes.Event, "auto-camp:reagent_ritual", out _)!;
        List<PlayFact> ritual1 = runner.RunEvent(ritual, DeterministicRandom.Shared);
        Assert.Contains(ritual1, f => f.Describe().Contains("Ritual succeeded.", StringComparison.Ordinal));
        Assert.Equal(0, runner.State.CarriedCopies.Count(c => c.Item.Id == "garlic"));

        // Running ritual again with 0 garlic fails cleanly on missing reagents!
        List<PlayFact> ritual2 = runner.RunEvent(ritual, DeterministicRandom.Shared);
        Assert.Contains(ritual2, f => f.Describe().Contains("lacks required casting items", StringComparison.Ordinal));
        Assert.Contains(ritual2, f => f.Describe().Contains("Ritual failed.", StringComparison.Ordinal));

        // 6. Recursion guard prevents infinite script command loop.
        List<PlayFact> loopFacts = runner.Execute("self-loop", DeterministicRandom.Shared);
        Assert.Contains(loopFacts, f => f is RefusedFact r && r.Reason.Contains("depth limit", StringComparison.Ordinal));

        // 7. Bridge #5: Inline combat event launches a real combat encounter!
        List<PlayFact> arenaFacts = runner.Execute("arena", DeterministicRandom.Shared);
        Assert.True(
            runner.State.PendingCombat is not null || arenaFacts.Any(f => f.Kind == "combat"),
            "Expected inline combat event to launch or resolve combat; facts: " + string.Join(" | ", arenaFacts.Select(f => $"{f.Kind}: {f.Describe()}")));
    }
}
