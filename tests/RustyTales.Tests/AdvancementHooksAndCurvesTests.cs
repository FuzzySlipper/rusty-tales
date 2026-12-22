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
/// Focused tests for #12002 (per-level advancement hook/event seam, finite XP table
/// formula continuation, XP distribution hook, out-of-training free class change with
/// hooks, deterministic multi-level advancement passes, save/load, and schema/typings).
/// </summary>
public sealed class AdvancementHooksAndCurvesTests
{
    [Fact]
    public void XpFormula_PerLevelHook_XpDistributionHook_And_FreeClassChange_WorkEndToEnd()
    {
        using TempModules scratch = new();
        WriteAdvancementFixture(scratch);
        string rulesDir = Path.Combine(scratch.Root, "adv-rules");
        string campDir = Path.Combine(scratch.Root, "adv-camp");

        foreach (string dir in new[] { rulesDir, campDir })
        {
            using StringWriter sw = new();
            Assert.True(TalesCli.Run(["module", "validate", dir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        // Verify generated tales.d.ts documents all new advancement hooks, events, and ops:
        string dts = File.ReadAllText(Path.Combine(campDir, "scripts", "out", "tales.d.ts"));
        Assert.Contains("\"progression.xp_distribute\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"advancement.level_up\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"advancement.class_change_check\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"advancement.class_changed\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"advance_levels\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"change_class\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"set_ranked_skill\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"grant_feature\"", dts, StringComparison.Ordinal);

        // Verify `tales schema class` and `tales schema advancement` document the new fields:
        using (StringWriter classSchema = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "class"], classSchema, RepoRoot, TalesDomains.Default));
            string txt = classSchema.ToString();
            Assert.Contains("xp_formula", txt, StringComparison.Ordinal);
            Assert.Contains("hp_formula", txt, StringComparison.Ordinal);
        }

        using (StringWriter advSchema = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "advancement"], advSchema, RepoRoot, TalesDomains.Default));
            string txt = advSchema.ToString();
            Assert.Contains("defer_level_up", txt, StringComparison.Ordinal);
            Assert.Contains("xp_formula", txt, StringComparison.Ordinal);
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42));
        runner.Begin(DeterministicRandom.Shared);

        // 1) Verify xp_formula continuation yields exact thresholds beyond the 3-entry finite table [0, 100, 300]
        //    with xp_formula: "300 + (class.level - 3) * 250":
        Character aria = runner.State.Party[0];
        Character borin = runner.State.Party[1];
        Character cinder = runner.State.Party[2];
        Definition warrior = rules.Find(DefinitionTypes.Class, "adv-rules:warrior", out _)!;
        Assert.Equal(0m, CharacterRules.ClassLevelExperience(rules, aria, warrior, 1));
        Assert.Equal(100m, CharacterRules.ClassLevelExperience(rules, aria, warrior, 2));
        Assert.Equal(300m, CharacterRules.ClassLevelExperience(rules, aria, warrior, 3));
        Assert.Equal(550m, CharacterRules.ClassLevelExperience(rules, aria, warrior, 4));
        Assert.Equal(800m, CharacterRules.ClassLevelExperience(rules, aria, warrior, 5));
        Assert.Equal(1050m, CharacterRules.ClassLevelExperience(rules, aria, warrior, 6));

        // 2) Test progression.xp_distribute hook with 2 survivors + 1 non-survivor (Cinder has 0 hp!):
        //    Our script gives each survivor floor(amount / survivors) + non_survivors * 50 bonus, and 0 to non-survivors.
        //    `give-battle-xp` calls op({ op: "award_xp", amount: 2100, source: "combat" }) ->
        //    survivor share = floor(2100/2) + 1*50 = 1100 each; cinder = 0!
        //    Because defer_level_up is true, XP accumulates without auto-levelling yet.
        IReadOnlyList<PlayFact> xpFacts = runner.Execute("give-battle-xp", DeterministicRandom.Shared);
        Assert.DoesNotContain(xpFacts, f => f is RefusedFact);
        Assert.Equal(1100m, aria.Experience);
        Assert.Equal(1100m, borin.Experience);
        Assert.Equal(0m, cinder.Experience);
        Assert.Equal(1, aria.Level);
        Assert.Equal(1, borin.Level);

        // 3) Run one advancement pass (`level all`) with NO training event:
        //    Both Aria and Borin advance from level 1 -> 6 (5 levels each, past the 3-entry finite table via xp_formula + hp_formula!),
        //    firing `advancement.level_up` once per earned level in deterministic member order (Aria L2..L6, then Borin L2..L6).
        IReadOnlyList<PlayFact> levelFacts = runner.Execute("level all", DeterministicRandom.Shared);
        Assert.DoesNotContain(levelFacts, f => f is RefusedFact);
        Assert.Equal(6, aria.Level);
        Assert.Equal(6, borin.Level);
        Assert.Equal(1, cinder.Level);

        // Verify HP gains used table [10, 8, 8] + hp_formula "6" for levels 4, 5, 6 => 10 + 8 + 8 + 6 + 6 + 6 = 44:
        Assert.Equal(44m, aria.Tracks["hp"].Max);
        // Verify per-level hook applied non-HP state changes: +1 str per level (12 -> 17), sword skill +3 per level (1 -> 16),
        // rank map incremented to 5, and granted iron_will feature at level 4:
        Assert.Equal(17m, aria.Attributes["str"]);
        Assert.Equal(16, aria.RankedSkills["sword"].Level);
        Assert.Equal(5m, aria.Maps["adv"]["rank"]);
        Assert.Contains(aria.Features, f => f.Id == "iron_will");

        // Verify deterministic firing order recorded in script state:
        string logText = string.Join("\n", runner.Execute("show-log", DeterministicRandom.Shared).Select(f => f.Describe()));
        string expectedLevels = string.Join(',', Enumerable.Range(2, 5).Select(level => $"{aria.Id}:{level}")
            .Concat(Enumerable.Range(2, 5).Select(level => $"{borin.Id}:{level}")));
        Assert.Contains($"log={expectedLevels}", logText, StringComparison.Ordinal);

        // 4) Verify save/load preserves a level-6 character above the 3-entry finite class table!
        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadProblems = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "adv-save.json", set, loadProblems);
        Assert.True(loaded is not null, string.Join(Environment.NewLine, loadProblems));
        CampaignRunner reloaded = new(rules, loaded!);
        Assert.Equal(6, reloaded.State.Party[0].Level);
        Assert.Equal(44m, reloaded.State.Party[0].Tracks["hp"].Max);
        Assert.Equal(17m, reloaded.State.Party[0].Attributes["str"]);
        Assert.Equal(16, reloaded.State.Party[0].RankedSkills["sword"].Level);
        Assert.Equal(5m, reloaded.State.Party[0].Maps["adv"]["rank"]);

        // 5) Out-of-training free class change:
        //    First verify advancement.class_change_check can block (when flag block_reclass is set):
        reloaded.Execute("block-reclass", DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> blockedFacts = reloaded.Execute("change_class 1 mage", DeterministicRandom.Shared);
        Assert.Contains(blockedFacts, f => f is RefusedFact r && r.Reason.Contains("Guild seal required", StringComparison.Ordinal));
        Assert.Equal("adv-rules:warrior", reloaded.State.Party[0].Class!.QualifiedId);

        //    Now allow class change (with plate_armor equipped which mage cannot wear!):
        reloaded.Execute("allow-reclass", DeterministicRandom.Shared);
        Assert.Contains(reloaded.State.Party[0].Equipment.Copies, c => c.Item.Id == "plate_armor");
        IReadOnlyList<PlayFact> changeFacts = reloaded.Execute("change_class 1 mage", DeterministicRandom.Shared);
        Assert.DoesNotContain(changeFacts, f => f is RefusedFact);

        Character changedAria = reloaded.State.Party[0];
        Assert.Equal("adv-rules:mage", changedAria.Class!.QualifiedId);
        Assert.Equal(1, changedAria.Level);
        Assert.Equal(0m, changedAria.Experience);
        // Plate armor unequipped into pack because mage cannot wear armor:
        Assert.DoesNotContain(changedAria.Equipment.Copies, c => c.Item.Id == "plate_armor");
        Assert.Contains(reloaded.State.Inventory.Copies, c => c.Item.Id == "plate_armor");
        // advancement.class_changed hook recorded prior_level = 6, capped str at 14, left stale_defense = 1 until next level-up:
        Assert.Equal(6m, changedAria.Maps["adv"]["prior_level"]);
        Assert.Equal(14m, changedAria.Attributes["str"]);
        Assert.Equal(1m, changedAria.Maps["adv"]["stale_defense"]);

        // 6) A later level-up as mage completes the pipeline (clears stale_defense and runs mage level-up logic):
        changedAria.Experience = 200m;
        IReadOnlyList<PlayFact> postChangeLevel = reloaded.Execute("level 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(postChangeLevel, f => f is RefusedFact);
        Assert.Equal(2, changedAria.Level);
        Assert.Equal(0m, changedAria.Maps["adv"]["stale_defense"]);
        Assert.Equal(1m, changedAria.Maps["adv"]["rebuilt_after_reclass"]);
    }

    [Fact]
    public void APromotionAsksTheClassChangeHookRaisesTheEventAndStowsGear()
    {
        using TempModules scratch = new();
        WriteAdvancementFixture(scratch);
        string rulesFile = Path.Combine(scratch.Root, "adv-rules", "rules.json");
        File.WriteAllText(rulesFile, File.ReadAllText(rulesFile).Replace(
            "\"starting_skills\": [\"sword\"],",
            "\"starting_skills\": [\"sword\"], \"promotions\": [{ \"to\": \"mage\", \"stage\": 1, \"cost\": 20, \"currency\": \"gold\" }],",
            StringComparison.Ordinal).Replace("\"id\": \"plate_armor\",", "\"id\": \"plate_armor\", \"cursed\": true,", StringComparison.Ordinal));
        string campDir = Path.Combine(scratch.Root, "adv-camp");
        using StringWriter validated = new();
        Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], validated, scratch.Root, TalesDomains.Default) == TalesCli.Ok, validated.ToString());
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 3));
        runner.Begin(DeterministicRandom.Shared);
        Character aria = runner.State.Party[0];

        // A refusal comes before the fee.
        decimal gold = runner.State.Party.Sum(member => member.Balances["gold"]);
        runner.Execute("block-reclass", DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> refused = runner.Execute("promote 1 mage", DeterministicRandom.Shared);
        Assert.Contains(refused, fact => fact is RefusedFact refusal && refusal.Reason.Contains("Guild seal required", StringComparison.Ordinal));
        Assert.Equal("warrior", aria.Class!.Id);
        Assert.Equal(gold, runner.State.Party.Sum(member => member.Balances["gold"]));

        runner.Execute("allow-reclass", DeterministicRandom.Shared);

        // So does gear that can't come off.
        refused = runner.Execute("promote 1 mage", DeterministicRandom.Shared);
        Assert.True(refused.OfType<RefusedFact>().Any(fact => fact.Reason.Contains("cannot unequip cursed", StringComparison.Ordinal)), string.Join(" | ", refused.Select(fact => fact.Describe())));
        Assert.DoesNotContain(refused, fact => fact.Describe().Contains("changed aria", StringComparison.Ordinal));
        Assert.Equal("warrior", aria.Class!.Id);
        Assert.Equal(gold, runner.State.Party.Sum(member => member.Balances["gold"]));
        aria.Equipment.SetCopy(0, aria.Equipment.CopyAt(0).WithCursed(false));

        IReadOnlyList<PlayFact> promoted = runner.Execute("promote 1 mage", DeterministicRandom.Shared);
        Assert.DoesNotContain(promoted, fact => fact is RefusedFact);
        Assert.Contains(promoted, fact => fact.Describe().Contains($"changed {aria.Id} promotion=true", StringComparison.Ordinal));
        Assert.Contains(promoted, fact => fact is ClassPromotedFact { ToClassName: "Mage", Unequipped: [{ Id: "plate_armor" }] });
        Assert.Equal("mage", aria.Class!.Id);
        Assert.Equal(1m, aria.Maps["adv"]["prior_level"]);
        Assert.Empty(aria.Equipment.Copies);
        Assert.Contains(runner.State.Inventory.Copies, copy => copy.Item.Id == "plate_armor");
        Assert.Equal(gold - 20m, runner.State.Party.Sum(member => member.Balances["gold"]));
    }

    [Fact]
    public void ReviewFixes_Round9095_CoverAllAdvancementEdgeCases()
    {
        using TempModules scratch = new();
        WriteAdvancementFixture(scratch);
        // Add an equip_when item, a learned spell, and a level-3 feat-choice class to test R12002-1..R12002-8:
        string rulesDir = Path.Combine(scratch.Root, "adv-rules");
        string campDir = Path.Combine(scratch.Root, "adv-camp");

        File.WriteAllText(Path.Combine(rulesDir, "extra.json"), """
            [
              {
                "type": "item",
                "id": "heavy_charm",
                "name": "Heavy Charm",
                "kind": "misc",
                "weight": 1,
                "cost": 10,
                "currency": "gold",
                "equip_when": "self.str >= 15"
              },
              {
                "type": "item",
                "id": "cursed_heavy_charm",
                "name": "Cursed Heavy Charm",
                "kind": "misc",
                "weight": 1,
                "cost": 10,
                "currency": "gold",
                "cursed": true,
                "equip_when": "self.str >= 15"
              },
              {
                "type": "spell",
                "id": "spark",
                "name": "Spark",
                "lists": { "mage": 1 },
                "range": "touch",
                "duration": "instant",
                "area": "1 creature",
                "casting_time": "1 action",
                "description": "A tiny spark.",
                "field": { "target": "self", "text": "A spark flares." }
              },
              {
                "type": "feature",
                "id": "quick_step",
                "name": "Quick Step",
                "kind": "choice_feat",
                "requirements": "self.str >= 13"
              },
              {
                "type": "feature",
                "id": "mighty_stance",
                "name": "Mighty Stance",
                "kind": "choice_feat",
                "requirements": "self.str >= 15"
              },
              {
                "type": "class",
                "id": "chosen_knight",
                "name": "Chosen Knight",
                "levels": [
                  { "xp": 0, "hp": "10" },
                  { "xp": 100, "hp": "8" },
                  { "xp": 200, "hp": "8" }
                ]
              },
              {
                "type": "class",
                "id": "picky_adept",
                "name": "Picky Adept",
                "levels": [
                  { "xp": 0, "hp": "6", "grants": [{ "kind": "choice_feat", "count": 1 }] },
                  { "xp": 100, "hp": "6" }
                ]
              },
              {
                "type": "action",
                "id": "bonk",
                "name": "Bonk",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": [{ "op": "damage", "track": "hp", "to": "target", "amount": "50" }]
              },
              {
                "type": "action",
                "id": "idle",
                "name": "Idle",
                "cost": { "act": 1 },
                "target": "self",
                "always": []
              },
              {
                "type": "monster",
                "id": "slime",
                "name": "Slime",
                "xp": 200,
                "tracks": { "hp": "10" },
                "actions": [{ "action": "idle" }]
              },
              {
                "type": "combat",
                "id": "standard",
                "name": "Standard",
                "track": "hp",
                "round_seconds": 6,
                "initiative_by": "creature",
                "initiative": "10",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "budget": [{ "id": "act", "per_turn": 1 }],
                "defeated": "self.hp <= 0",
                "actions": [{ "action": "bonk" }, { "action": "idle" }]
              }
            ]
            """);

        string rulesJsonPath = Path.Combine(rulesDir, "rules.json");
        File.WriteAllText(
            rulesJsonPath,
            File.ReadAllText(rulesJsonPath).Replace(
                "\"defer_level_up\": true,",
                "\"defer_level_up\": true,\n            \"grants\": [{ \"kind\": \"choice_feat\", \"count\": 1, \"when\": \"self.level == 3 and self.str == 13 and self.int == 14\" }],"));

        // Update adv.ts to also exercise learn_spell on level-up (R12002-1), malformed JSON & fractional XP (R12002-7),
        // combat source tracking (R12002-8), and targeted advance_levels with ignore_training (R12002-6):
        File.AppendAllText(Path.Combine(campDir, "scripts", "adv.ts"), """

            command("test-targeted-advance", () => {
              op({ op: "advance_levels", member: "adv-camp.borin", ignore_training: true });
            });

            command("learn-on-level", () => {
              op({ op: "learn_spell", member: "adv-camp.aria", spell: "adv-rules:spark", bypass_checks: true });
            });

            command("award-fractional", () => {
              op({ op: "award_xp", amount: 25, source: "fractional" });
            });

            command("award-malformed", () => {
              op({ op: "award_xp", amount: 100, source: "malformed" });
            });

            command("advance-cinder", () => {
              op({ op: "advance_levels", member: "adv-camp.cinder" });
            });
            """);

        // Replace xp_distribute hook in adv.ts to test fractional shares, malformed JSON fallback, and combat source:
        string tsPath = Path.Combine(campDir, "scripts", "adv.ts");
        string ts = File.ReadAllText(tsPath);
        ts = ts.Replace(
            """hook("progression.xp_distribute", (q) => {""",
            """
            hook("progression.xp_distribute", (q) => {
              if (q.source === "malformed") {
                return "{not valid json";
              }
              if (q.source === "fractional") {
                return JSON.stringify([12.5, 12.5, 0]);
              }
              if (q.source !== "combat") {
                return null;
              }
            """);
        // Also learn spark spell at level 2 of mage in advancement.level_up (R12002-1):
        ts = ts.Replace(
            """const entry = `${e.character_id}:${e.level}`;""",
            """
            const entry = `${e.character_id}:${e.level}:${e.trained ? "T" : "F"}`;
            if (e.class === "adv-rules:mage" && e.level === 2) {
              op({ op: "learn_spell", member: e.character_id, spell: "adv-rules:spark" });
            }
            """);
        File.WriteAllText(tsPath, ts);

        // Add a wandering-encounter arena and teleport event to campaign.json for actual wandering fight completion (R12002-8):
        string campJsonPath = Path.Combine(campDir, "campaign.json");
        string campJson = File.ReadAllText(campJsonPath);
        campJson = campJson.TrimEnd();
        campJson = campJson[..^1] + """
            ,
              {
                "type": "encounter",
                "id": "slime_enc",
                "name": "Slime",
                "monsters": [{ "monster": "adv-rules:slime", "count": 1 }]
              },
              {
                "type": "area",
                "id": "wilds",
                "name": "Wilds",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "wandering": {
                  "combat": "adv-rules:standard",
                  "chance": 1,
                  "encounters": [{ "encounter": "slime_enc", "weight": 1 }]
                }
              },
              {
                "type": "event",
                "id": "go_wilds",
                "kind": "teleport",
                "area": "wilds",
                "entry": "start"
              }
            ]
            """;
        File.WriteAllText(campJsonPath, campJson);
        File.AppendAllText(Path.Combine(campDir, "scripts", "adv.ts"), """

            command("go-wilds", () => {
              op({ op: "run_event", event: "adv-camp:go_wilds" });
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

        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42));
        runner.Begin(DeterministicRandom.Shared);

        // R12002-7a: Fractional shares [12.5, 12.5, 0] are preserved without flooring!
        runner.Execute("award-fractional", DeterministicRandom.Shared);
        Assert.Equal(12.5m, runner.State.Party[0].Experience);
        Assert.Equal(12.5m, runner.State.Party[1].Experience);
        Assert.Equal(0m, runner.State.Party[2].Experience);

        // R12002-7b: Malformed JSON from xp_distribute falls back to default split cleanly without throwing!
        IReadOnlyList<PlayFact> malformedFacts = runner.Execute("award-malformed", DeterministicRandom.Shared);
        Assert.DoesNotContain(malformedFacts, f => f is RefusedFact);
        // 2 survivors (Aria, Borin) split 100 -> +50 each -> 62.5 each!
        Assert.Equal(62.5m, runner.State.Party[0].Experience);
        Assert.Equal(62.5m, runner.State.Party[1].Experience);

        // R12002-6: Targeted advance_levels with ignore_training advances ALL due levels (not just 1) and emits trained=false!
        runner.State.Party[1].Experience = 600m; // levels 2 (100), 3 (300), 4 (550) -> 3 levels!
        IReadOnlyList<PlayFact> targetedFacts = runner.Execute("test-targeted-advance", DeterministicRandom.Shared);
        Assert.DoesNotContain(targetedFacts, f => f is RefusedFact);
        Assert.Equal(4, runner.State.Party[1].Level);
        string logAfterTargeted = string.Join("\n", runner.Execute("show-log", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains($"{runner.State.Party[1].Id}:2:F,{runner.State.Party[1].Id}:3:F,{runner.State.Party[1].Id}:4:F", logAfterTargeted, StringComparison.Ordinal);

        // R12002-2 & R12002-5: Equip heavy_charm (equip_when self.str >= 15) on Aria (str 17 after levelling to 6),
        // teach a spell via learn_spell, change_class -> mage (class_changed caps str to 14):
        // heavy_charm MUST be unequipped into pack and the saved character MUST reload cleanly!
        runner.State.Party[0].Experience = 1100m;
        runner.Execute("level 1", DeterministicRandom.Shared);
        Assert.Equal(6, runner.State.Party[0].Level);
        Assert.Equal(17m, runner.State.Party[0].Attributes["str"]);
        Definition heavyCharm = rules.Find(DefinitionTypes.Item, "adv-rules:heavy_charm", out _)!;
        runner.State.Party[0].Equipment.Add(ItemCopy.Default(heavyCharm));
        runner.Execute("learn-on-level", DeterministicRandom.Shared);
        Assert.Contains(runner.State.Party[0].Spells, s => s.Id == "spark");

        // R12002-5c & R12002-9: Target class picky_adept requires a level-1 feat choice -> refuses cleanly without --feature,
        // and succeeds with `--feature` with a reloadable save!
        IReadOnlyList<PlayFact> pickyRefused = runner.Execute("change_class 1 picky_adept", DeterministicRandom.Shared);
        Assert.Contains(pickyRefused, f => f is RefusedFact);
        Assert.Equal("adv-rules:warrior", runner.State.Party[0].Class!.QualifiedId);

        // R12002-10b: Cursed heavy_charm (equip_when self.str >= 15, cursed: true) stays equipped when class_changed lowers str to 14
        // under default flags (`force_unequip_cursed: false`) AND reloads cleanly!
        Definition cursedHeavyCharm = rules.Find(DefinitionTypes.Item, "adv-rules:cursed_heavy_charm", out _)!;
        runner.State.Party[0].Equipment.Add(ItemCopy.Default(cursedHeavyCharm));

        // Now change to mage -> class_changed lowers Str 17 -> 14 -> non-cursed heavy_charm unequipped into pack,
        // while cursed_heavy_charm remains equipped without force_unequip_cursed!
        IReadOnlyList<PlayFact> changeOk = runner.Execute("change_class 1 mage", DeterministicRandom.Shared);
        Assert.DoesNotContain(changeOk, f => f is RefusedFact);
        Assert.Single(runner.State.Party[0].Equipment.Copies, c => c.Item.Id == "cursed_heavy_charm" && c.Cursed);
        Assert.Single(runner.State.Inventory.Copies, c => c.Item.Id == "heavy_charm");

        // R12002-1: Level up Aria as mage to level 2 -> advancement.level_up grants spark spell via learn_spell, persists on save/load!
        runner.State.Party[0].Spells.Clear();
        runner.State.Party[0].Experience = 200m;
        runner.Execute("level 1", DeterministicRandom.Shared);
        Assert.Contains(runner.State.Party[0].Spells, s => s.Id == "spark");

        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadProblems = [];
        CampaignState? reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "r9095.json", set, loadProblems);
        Assert.True(reloadedState is not null, string.Join(Environment.NewLine, loadProblems));
        Assert.Contains(reloadedState!.Party[0].Spells, s => s.Id == "spark");
        Assert.Single(reloadedState.Party[0].Equipment.Copies, c => c.Item.Id == "cursed_heavy_charm" && c.Cursed);

        // R12002-9 & R12002-15: Borin has str 15 -> chooses mighty_stance (requirements: "self.str >= 15") on picky_adept,
        // class_changed callback lowers str to 14, and SaveFile save/load MUST STILL SUCCEED!
        IReadOnlyList<PlayFact> pickyOk = runner.Execute("change_class 2 picky_adept --feature adv-rules:mighty_stance", DeterministicRandom.Shared);
        Assert.DoesNotContain(pickyOk, f => f is RefusedFact);
        Assert.Equal("adv-rules:picky_adept", runner.State.Party[1].Class!.QualifiedId);
        Assert.Equal(14m, runner.State.Party[1].Attributes["str"]);
        Assert.Contains(runner.State.Party[1].Features, f => f.Id == "mighty_stance");
        string pickySave = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> pickyLoadProblems = [];
        CampaignState? pickyReloaded = SaveFile.Read(Encoding.UTF8.GetBytes(pickySave), "picky.json", set, pickyLoadProblems);
        Assert.True(pickyReloaded is not null, string.Join(Environment.NewLine, pickyLoadProblems));
        Assert.Equal("adv-rules:picky_adept", pickyReloaded!.Party[1].Class!.QualifiedId);
        Assert.Contains(pickyReloaded.Party[1].Features, f => f.Id == "mighty_stance");

        // R12002-11 & R12002-12: Conditional level-3 grant (`when: "self.level == 3 and self.str == 13"`) unlocked by level-2's +1 str hook,
        // then level-3's own +1 str callback raises str to 14 -> immediate save/load MUST succeed!
        Definition chosenKnight = rules.Find(DefinitionTypes.Class, "adv-rules:chosen_knight", out _)!;
        runner.State.Party[2].Levels.Clear();
        runner.State.Party[2].Levels.Add(new LevelTaken(chosenKnight, 10m, []));
        runner.State.Party[2].Attributes["str"] = 12m;
        runner.State.Party[2].Experience = 250m;
        runner.State.Party[2].Maps.Clear();
        IReadOnlyList<PlayFact> directWithChoice = runner.Execute("level 3 --feature adv-rules:quick_step", DeterministicRandom.Shared);
        Assert.DoesNotContain(directWithChoice, f => f is RefusedFact);
        Assert.Equal(3, runner.State.Party[2].Level);
        Assert.Equal(14m, runner.State.Party[2].Attributes["str"]);
        Assert.Contains(runner.State.Party[2].Features, f => f.Id == "quick_step");
        string cinderScope = $"character:{runner.State.Party[2].Id}";
        Assert.Equal(2m, KeyedState.GetMapValue(rules, runner.State, cinderScope, "adv", "rank"));
        string conditionalSave = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> conditionalProblems = [];
        CampaignState? conditionalReloaded = SaveFile.Read(Encoding.UTF8.GetBytes(conditionalSave), "r9102-cond.json", set, conditionalProblems);
        Assert.True(conditionalReloaded is not null, string.Join(Environment.NewLine, conditionalProblems));
        Assert.Contains(conditionalReloaded!.Party[2].Features, f => f.Id == "quick_step");

        // R12002-14 & R12002-3: Targeted `advance_levels` op commits level 2 ONCE (emitting LevelFact + refusal for level 3);
        // retrying with `--feature adv-rules:quick_step` advances ONLY level 3 (zero duplicate level-2 callback)!
        runner.State.Party[2].Levels.Clear();
        runner.State.Party[2].Levels.Add(new LevelTaken(chosenKnight, 10m, []));
        runner.State.Party[2].Attributes["str"] = 12m;
        runner.State.Party[2].Experience = 250m;
        runner.State.Party[2].Maps.Clear();
        decimal rankBefore = KeyedState.GetMapValue(rules, runner.State, cinderScope, "adv", "rank");
        IReadOnlyList<PlayFact> missingChoice = runner.Execute("advance-cinder", DeterministicRandom.Shared);
        Assert.Contains(missingChoice, f => f is LevelFact);
        Assert.Contains(missingChoice, f => f.Kind is "script_refused" or "refused");
        Assert.Equal(2, runner.State.Party[2].Level);
        Assert.Equal(13m, runner.State.Party[2].Attributes["str"]);
        Assert.Equal(rankBefore + 1m, KeyedState.GetMapValue(rules, runner.State, cinderScope, "adv", "rank"));

        IReadOnlyList<PlayFact> withChoice = runner.Execute("level 3 --feature adv-rules:quick_step", DeterministicRandom.Shared);
        Assert.DoesNotContain(withChoice, f => f is RefusedFact);
        Assert.Equal(3, runner.State.Party[2].Level);
        Assert.Equal(14m, runner.State.Party[2].Attributes["str"]);
        Assert.Equal(rankBefore + 2m, KeyedState.GetMapValue(rules, runner.State, cinderScope, "adv", "rank"));

        // R12002-4: Importing a level-6 character into same ruleset with AllowHigherLevel=true preserves all 6 levels!
        // Restore Borin to warrior for the level-6 curve test:
        Definition warriorClass = rules.Find(DefinitionTypes.Class, "adv-rules:warrior", out _)!;
        runner.State.Party[1].Levels.Clear();
        runner.State.Party[1].Levels.Add(new LevelTaken(warriorClass, 10m, []));
        runner.State.Party[1].Experience = 1100m;
        runner.Execute("level 2", DeterministicRandom.Shared);
        Assert.Equal(6, runner.State.Party[1].Level);
        string lv6Json = CharacterFile.ToJson(runner.State.Party[1]);
        using JsonDocument lv6Doc = JsonDocument.Parse(lv6Json);
        CharacterImportResult imported = CharacterImport.Import(
            lv6Doc.RootElement,
            "lv6.json",
            set,
            campaign,
            new CharacterImportPolicy(AllowHigherLevel: true, MaxLevel: 20));
        Assert.True(imported.Character is not null, string.Join(Environment.NewLine, imported.Problems));
        Assert.Equal(6, imported.Character!.Level);

        // R12002-8: Actual wandering encounter fight (triggered by stepping in `wilds`) with Cinder at 0 HP
        // reports source == "combat" to progression.xp_distribute (2 survivors split 200 + 1*50 bonus = +150 each, Cinder +0)!
        runner.State.Party[2].Tracks["hp"].Current = 0m;
        decimal ariaXpBefore = runner.State.Party[0].Experience;
        decimal borinXpBefore = runner.State.Party[1].Experience;
        decimal cinderXpBefore = runner.State.Party[2].Experience;
        runner.Execute("go-wilds", DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> stepFacts = runner.Execute("east", DeterministicRandom.Shared);
        if (runner.Fights.ObserveCombat(DeterministicRandom.Shared) is CombatObservation obs)
        {
            CombatActionChoice bonk = obs.PendingDecision!.Actions.Single(a => a.Name == "Bonk");
            CampaignCombatCommandResult bonkRes = runner.Fights.SubmitCombat(
                new CombatCommand.UseAction(obs.ActiveActorId!, bonk.Id, [bonk.Targets.Single().Id], null),
                DeterministicRandom.Shared);
            Assert.True(bonkRes.Accepted, bonkRes.Reason);
            Assert.Equal(CombatPhase.Ended, bonkRes.Observation.Phase);
        }
        else
        {
            Assert.Contains(stepFacts, f => f is ExperienceFact);
        }

        // Hook saw q.source === "combat" with 2 survivors + 1 non-survivor -> floor(200/2) + 50 = 150 each, 0 to Cinder!
        Assert.Equal(ariaXpBefore + 150m, runner.State.Party[0].Experience);
        Assert.Equal(borinXpBefore + 150m, runner.State.Party[1].Experience);
        Assert.Equal(cinderXpBefore, runner.State.Party[2].Experience);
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

    private static void WriteAdvancementFixture(TempModules scratch)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        string rules = Path.Combine(scratch.Root, "adv-rules");
        Directory.CreateDirectory(rules);
        File.WriteAllText(Path.Combine(rules, "module.json"), """
        {
          "format": 1,
          "id": "adv-rules",
          "title": "Advancement Rules",
          "kind": "ruleset",
          "version": "1.0.0",
          "requires": [],
          "provenance": "Test."
        }
        """);

        File.WriteAllText(Path.Combine(rules, "rules.json"), """
        [
          { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 20, "default": 10 },
          { "type": "attribute", "id": "int", "name": "Intelligence", "min": 3, "max": 20, "default": 10 },
          { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true, "min": 0 },
          { "type": "track", "id": "stamina", "name": "Stamina", "max": "self.str * 2", "min": 0 },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "skill", "id": "sword", "name": "Sword" },
          { "type": "feature", "id": "iron_will", "name": "Iron Will", "kind": "feat" },
          { "type": "race", "id": "human", "name": "Human" },
          {
            "type": "item",
            "id": "plate_armor",
            "name": "Plate Armor",
            "kind": "armour",
            "weight": 20,
            "cost": 100,
            "currency": "gold"
          },
          {
            "type": "class",
            "id": "warrior",
            "name": "Warrior",
            "starting_skills": ["sword"],
            "levels": [
              { "xp": 0, "hp": "10" },
              { "xp": 100, "hp": "8" },
              { "xp": 300, "hp": "8" }
            ],
            "xp_formula": "300 + (class.level - 3) * 250",
            "hp_formula": "6",
            "max_level": 20
          },
          {
            "type": "class",
            "id": "mage",
            "name": "Mage",
            "equipment": "item.kind != 'armour'",
            "levels": [
              { "xp": 0, "hp": "4" },
              { "xp": 150, "hp": "4" }
            ],
            "xp_formula": "150 + (class.level - 2) * 200",
            "hp_formula": "3"
          },
          {
            "type": "advancement",
            "id": "standard",
            "name": "Deferred Class Advancement",
            "experience": "class",
            "defer_level_up": true,
            "reclass": {
              "free": true,
              "keep_hp": true,
              "keep_spells": true
            }
          },
          {
            "type": "character-creation",
            "id": "standard",
            "name": "Standard",
            "attributes": ["str", "int"],
            "attribute_roll": "10",
            "starting": { "warrior": { "gold": "50" }, "mage": { "gold": "50" } }
          }
        ]
        """);

        string camp = Path.Combine(scratch.Root, "adv-camp");
        Directory.CreateDirectory(Path.Combine(camp, "scripts"));
        File.WriteAllText(Path.Combine(camp, "module.json"), """
        {
          "format": 1,
          "id": "adv-camp",
          "title": "Advancement Campaign",
          "kind": "campaign",
          "version": "1.0.0",
          "provenance": "Test.",
          "requires": [
            { "id": "adv-rules", "version": ">=1.0.0" },
            { "id": "tiny-art", "version": ">=0.1.0" }
          ],
          "scripts": {
            "files": ["scripts/adv.ts"],
            "state": {
              "log": "",
              "block_reclass": false
            }
          }
        }
        """);

        File.WriteAllText(Path.Combine(camp, "campaign.json"), """
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "Advancement Test",
            "start": { "area": "hall", "entry": "start" },
            "party": { "min": 1, "max": 6 },
            "starting_party": ["aria", "borin", "cinder"]
          },
          {
            "type": "npc",
            "id": "aria",
            "character": {
              "id": "aria",
              "name": "Aria",
              "race": "adv-rules:human",
              "creation": "adv-rules:standard",
              "levels": [{ "class": "adv-rules:warrior", "gain": 10 }],
              "experience": 0,
              "attributes": { "str": 12, "int": 12 },
              "ranked_skills": { "sword": { "level": 1, "tier": 1 } },
              "tracks": { "hp": { "current": 10, "max": 10 }, "stamina": { "current": 24, "max": 24 } },
              "balances": { "gold": 50 },
              "equipment": ["adv-rules:plate_armor"],
              "conditions": []
            }
          },
          {
            "type": "npc",
            "id": "borin",
            "character": {
              "id": "borin",
              "name": "Borin",
              "race": "adv-rules:human",
              "creation": "adv-rules:standard",
              "levels": [{ "class": "adv-rules:warrior", "gain": 10 }],
              "experience": 0,
              "attributes": { "str": 12, "int": 10 },
              "ranked_skills": { "sword": { "level": 1, "tier": 1 } },
              "tracks": { "hp": { "current": 10, "max": 10 }, "stamina": { "current": 24, "max": 24 } },
              "balances": { "gold": 50 },
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "npc",
            "id": "cinder",
            "character": {
              "id": "cinder",
              "name": "Cinder",
              "race": "adv-rules:human",
              "creation": "adv-rules:standard",
              "levels": [{ "class": "adv-rules:warrior", "gain": 10 }],
              "experience": 0,
              "attributes": { "str": 10, "int": 14 },
              "tracks": { "hp": { "current": 0, "max": 10 }, "stamina": { "current": 20, "max": 20 } },
              "balances": { "gold": 50 },
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "area",
            "id": "hall",
            "name": "Hall",
            "map": ["+--+", "|  |", "+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "north" } }
          },
          {
            "type": "event",
            "id": "grant_xp",
            "kind": "experience",
            "amount": "100"
          }
        ]
        """);

        File.WriteAllText(Path.Combine(camp, "scripts", "adv.ts"), """
        hook("progression.xp_distribute", (q) => {
          if (q.survivor_count <= 0) {
            return JSON.stringify(q.members.map(() => 0));
          }
          const base = Math.floor(q.amount / q.survivor_count);
          const bonus = q.non_survivor_count * 50;
          const out: Record<string, number> = {};
          for (const id of q.survivors) {
            out[id] = base + bonus;
          }
          for (const id of q.non_survivors) {
            out[id] = 0;
          }
          return JSON.stringify(out);
        });

        on("advancement.level_up", (e, s) => {
          const entry = `${e.character_id}:${e.level}`;
          set("log", s.log.length === 0 ? entry : `${s.log},${entry}`);
          op({ op: "apply", creature: e.character_id, do: { op: "alter_stat", stat: "str", amount: "1" } });
          op({ op: "set_ranked_skill", member: e.character_id, skill: "sword", delta: 3 });
          op({ op: "map_add", scope: `character:${e.character_id}`, map: "adv", key: "rank", amount: 1 });
          if (e.level === 4) {
            op({ op: "grant_feature", member: e.character_id, feature: "adv-rules:iron_will" });
          }
          if (map_get(`character:${e.character_id}`, "adv", "stale_defense") === 1) {
            op({ op: "map_set", scope: `character:${e.character_id}`, map: "adv", key: "stale_defense", value: 0 });
            op({ op: "map_set", scope: `character:${e.character_id}`, map: "adv", key: "rebuilt_after_reclass", value: 1 });
          }
        });

        hook("advancement.class_change_check", (_q, s) => {
          if (s.block_reclass) {
            return "Guild seal required before changing class.";
          }
          return null;
        });

        on("advancement.class_changed", (e) => {
          say(`changed ${e.character_id} promotion=${e.promotion}`);
          op({ op: "map_set", scope: `character:${e.character_id}`, map: "adv", key: "prior_level", value: e.previous_level });
          op({ op: "map_set", scope: `character:${e.character_id}`, map: "adv", key: "stale_defense", value: 1 });
          // Cap strength down to 14 on switching to mage:
          op({ op: "apply", creature: e.character_id, do: { op: "set_stat", stat: "str", value: "14" } });
        });

        command("give-battle-xp", () => {
          op({ op: "award_xp", amount: 2100, source: "combat" });
        });

        command("show-log", (_args, s) => {
          say(`log=${s.log}`);
        });

        command("block-reclass", () => {
          set("block_reclass", true);
          say("blocked");
        });

        command("allow-reclass", () => {
          set("block_reclass", false);
          say("allowed");
        });
        """);
    }

    [Fact]
    public void PreLevelHookAndLevelHpHook_PreserveStatBeforeHpRngOrderAndSaveLoad()
    {
        using TempModules scratch = new();
        string rulesDir = Path.Combine(scratch.Root, "prelvl-rules");
        string campEngineHpDir = Path.Combine(scratch.Root, "prelvl-engine-hp");
        string campScriptHpDir = Path.Combine(scratch.Root, "prelvl-script-hp");
        Directory.CreateDirectory(rulesDir);
        Directory.CreateDirectory(Path.Combine(campEngineHpDir, "scripts"));
        Directory.CreateDirectory(Path.Combine(campScriptHpDir, "scripts"));

        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        {
          "format": 1,
          "id": "prelvl-rules",
          "kind": "ruleset",
          "version": "1.0.0",
          "title": "Pre-Level Rules",
          "requires": [],
          "provenance": "Test."
        }
        """);
        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
        [
          { "type": "attribute", "id": "vit", "name": "Vitality", "min": 1, "max": 30, "default": 10 },
          { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true, "min": 0 },
          { "type": "track", "id": "stamina", "name": "Stamina", "min": 0, "max": "self.vit * 2" },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "race", "id": "human", "name": "Human" },
          {
            "type": "character-creation",
            "id": "standard",
            "name": "Standard",
            "method": "array",
            "attributes": ["vit"],
            "array": [10]
          },
          {
            "type": "advancement",
            "id": "standard",
            "name": "Standard",
            "kind": "experience",
            "experience": "class",
            "defer_level_up": true
          },
          {
            "type": "class",
            "id": "fighter",
            "name": "Fighter",
            "levels": [
              { "xp": 0, "hp": "10" },
              { "xp": 100, "hp": "1d8 + (self.vit - 10)" },
              { "xp": 300, "hp": "1d8 + (self.vit - 10)" }
            ]
          },
          {
            "type": "class",
            "id": "warden",
            "name": "Warden",
            "levels": [
              { "xp": 0, "hp": "10" },
              { "xp": 100, "hp": "1d100" },
              { "xp": 300, "hp": "1d100" }
            ]
          }
        ]
        """);

        // Campaign A: `advancement.before_level_up` rolls random VIT gain BEFORE class `1d8 + (self.vit - 10)` runs.
        File.WriteAllText(Path.Combine(campEngineHpDir, "module.json"), """
        {
          "format": 1,
          "id": "prelvl-engine-hp",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Pre-Level Engine HP",
          "provenance": "Test.",
          "requires": [
            { "id": "prelvl-rules", "version": ">=1.0.0" },
            { "id": "tiny-art", "version": ">=0.1.0" }
          ],
          "scripts": {
            "files": ["scripts/prelvl.ts"],
            "state": {
              "trace": ""
            }
          }
        }
        """);
        File.WriteAllText(Path.Combine(campEngineHpDir, "defs.json"), """
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "Pre-Level Engine HP",
            "start": { "area": "hall", "entry": "start" },
            "party": { "min": 1, "max": 6 },
            "starting_party": ["hero"]
          },
          {
            "type": "npc",
            "id": "hero",
            "character": {
              "id": "hero",
              "name": "Hero",
              "race": "prelvl-rules:human",
              "creation": "prelvl-rules:standard",
              "levels": [{ "class": "prelvl-rules:fighter", "gain": 10 }],
              "experience": 150,
              "attributes": { "vit": 10 },
              "tracks": { "hp": { "current": 10, "max": 10 }, "stamina": { "current": 20 } },
              "balances": { "gold": 0 },
              "equipment": [],
              "conditions": []
            }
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
        File.WriteAllText(Path.Combine(campEngineHpDir, "scripts", "prelvl.ts"), """
        on("advancement.before_level_up", (e, s) => {
          const vitGain = roll(4);
          op({ op: "apply", creature: e.character_id, do: { op: "alter_stat", stat: "vit", amount: String(vitGain) } });
          const next = `before:${e.level}->${e.next_level}:vit+${vitGain}`;
          set("trace", s.trace.length === 0 ? next : `${s.trace}|${next}`);
        });

        on("advancement.level_up", (e, s) => {
          const next = `after:${e.level}:hp+${e.hp_gain}`;
          set("trace", s.trace.length === 0 ? next : `${s.trace}|${next}`);
        });

        command("show-trace", (_args, s) => {
          say(s.trace);
        });
        """);

        // Campaign B: `advancement.before_level_up` rolls VIT + `advancement.level_hp` owns the HP roll (skipping class `1d100`).
        File.WriteAllText(Path.Combine(campScriptHpDir, "module.json"), """
        {
          "format": 1,
          "id": "prelvl-script-hp",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Pre-Level Script HP",
          "provenance": "Test.",
          "requires": [
            { "id": "prelvl-rules", "version": ">=1.0.0" },
            { "id": "tiny-art", "version": ">=0.1.0" }
          ],
          "scripts": {
            "files": ["scripts/scripthp.ts"],
            "state": {
              "trace": ""
            }
          }
        }
        """);
        File.WriteAllText(Path.Combine(campScriptHpDir, "defs.json"), """
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "Pre-Level Script HP",
            "start": { "area": "hall", "entry": "start" },
            "party": { "min": 1, "max": 6 },
            "starting_party": ["warden_hero"]
          },
          {
            "type": "npc",
            "id": "warden_hero",
            "character": {
              "id": "warden_hero",
              "name": "Warden",
              "race": "prelvl-rules:human",
              "creation": "prelvl-rules:standard",
              "levels": [{ "class": "prelvl-rules:warden", "gain": 10 }],
              "experience": 150,
              "attributes": { "vit": 10 },
              "tracks": { "hp": { "current": 10, "max": 10 }, "stamina": { "current": 20 } },
              "balances": { "gold": 0 },
              "equipment": [],
              "conditions": []
            }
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
        File.WriteAllText(Path.Combine(campScriptHpDir, "scripts", "scripthp.ts"), """
        on("advancement.before_level_up", (e, s) => {
          const vitGain = roll(4);
          op({ op: "apply", creature: e.character_id, do: { op: "alter_stat", stat: "vit", amount: String(vitGain) } });
          set("trace", `before:${e.level}->${e.next_level}:vit+${vitGain}`);
        });

        hook("advancement.level_hp", {
          when: () => true,
          run: (q, s) => {
            const hpDie = roll(8);
            const vit = Number(expr("self.vit", q.character_id));
            const kept = hpDie + (vit - 10);
            set("trace", `${s.trace}|hp_hook:${q.level}:die=${hpDie}:vit=${vit}:kept=${kept}`);
            return JSON.stringify({ kept });
          }
        });

        on("advancement.level_up", (e, s) => {
          set("trace", `${s.trace}|after:${e.level}:hp+${e.hp_gain}`);
        });

        command("show-trace", (_args, s) => {
          say(s.trace);
        });
        """);

        foreach (string dir in new[] { rulesDir, campEngineHpDir, campScriptHpDir })
        {
            using StringWriter sw = new();
            Assert.True(TalesCli.Run(["module", "validate", dir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        // Verify generated tales.d.ts and `tales schema scripts` document both new seams.
        string dts = File.ReadAllText(Path.Combine(campScriptHpDir, "scripts", "out", "tales.d.ts"));
        Assert.Contains("\"advancement.before_level_up\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"advancement.level_hp\"", dts, StringComparison.Ordinal);

        using (StringWriter schemaSw = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "scripts"], schemaSw, RepoRoot, TalesDomains.Default));
            string schemaTxt = schemaSw.ToString();
            Assert.Contains("advancement.before_level_up", schemaTxt, StringComparison.Ordinal);
            Assert.Contains("advancement.level_hp", schemaTxt, StringComparison.Ordinal);
        }

        // Compute the exact expected RNG sequence (1d4 for VIT FIRST, then 1d8 for HP SECOND) for seed 77:
        const ulong seed = 77;
        using ITalesRandomStream expectedStream = DeterministicRandom.Shared.CreateScoped(seed, "tales.play.1");
        DiceRoller expectedDice = new(DeterministicRandom.Shared, expectedStream);
        long expectedVitGain = expectedDice.Roll(1, 4);
        long expectedHpDie = expectedDice.Roll(1, 8);
        long expectedVit = 10 + expectedVitGain;
        long expectedHpGain = expectedHpDie + (expectedVit - 10);
        long expectedFinalHp = 10 + expectedHpGain;
        long expectedFinalStamina = expectedVit * 2;

        // 1) Verify Mode A: before_level_up rolls 1d4 VIT gain, then engine evaluates class `1d8 + (vit - 10)` using updated VIT!
        ModuleSet engineSet = ModuleLoader.Load(campEngineHpDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(engineSet.IsValid, string.Join(Environment.NewLine, engineSet.Diagnostics));
        RuleSet engineRules = engineSet.Rules!;
        Definition engineCamp = engineRules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner engineRunner = new(engineRules, CampaignRunner.NewState(engineRules, engineCamp, CampaignRunner.StartingParty(engineRules, engineCamp)!, seed: seed));
        engineRunner.Begin(DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> engineLevelFacts = engineRunner.Execute("level 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(engineLevelFacts, f => f is RefusedFact || f.Kind == "script_failed");

        Character heroA = engineRunner.State.Party[0];
        Assert.Equal(2, heroA.Level);
        Assert.Equal(expectedVit, heroA.Attributes["vit"]);
        Assert.Equal(expectedFinalHp, heroA.Tracks["hp"].Max);
        Assert.Equal(expectedFinalHp, heroA.Tracks["hp"].Current);
        Assert.Equal(expectedFinalStamina, heroA.Tracks["stamina"].Current);
        string traceA = string.Join("", engineRunner.Execute("show-trace", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Equal($"before:1->2:vit+{expectedVitGain}|after:2:hp+{expectedHpGain}", traceA);

        // 2) Verify Mode B: before_level_up + advancement.level_hp owns HP roll completely (no 1d100 rolled), exact RNG parity + save/load!
        ModuleSet scriptSet = ModuleLoader.Load(campScriptHpDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(scriptSet.IsValid, string.Join(Environment.NewLine, scriptSet.Diagnostics));
        RuleSet scriptRules = scriptSet.Rules!;
        Definition scriptCamp = scriptRules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner scriptRunner = new(scriptRules, CampaignRunner.NewState(scriptRules, scriptCamp, CampaignRunner.StartingParty(scriptRules, scriptCamp)!, seed: seed));
        scriptRunner.Begin(DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> scriptLevelFacts = scriptRunner.Execute("level 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(scriptLevelFacts, f => f is RefusedFact || f.Kind == "script_failed");

        Character heroB = scriptRunner.State.Party[0];
        Assert.Equal(2, heroB.Level);
        Assert.Equal(expectedVit, heroB.Attributes["vit"]);
        Assert.Equal(expectedFinalHp, heroB.Tracks["hp"].Max);
        Assert.Equal(expectedFinalHp, heroB.Tracks["hp"].Current);
        Assert.Equal(expectedFinalStamina, heroB.Tracks["stamina"].Current);
        string traceB = string.Join("", scriptRunner.Execute("show-trace", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Equal($"before:1->2:vit+{expectedVitGain}|hp_hook:2:die={expectedHpDie}:vit={expectedVit}:kept={expectedHpGain}|after:2:hp+{expectedHpGain}", traceB);

        // Save/load round-trip preserves exact level, VIT, HP, and Stamina.
        string savedJson = SaveFile.ToJson(scriptRunner.State, scriptSet);
        List<ModuleDiagnostic> loadProblems = [];
        CampaignState? reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "prelvl-save.json", scriptSet, loadProblems);
        Assert.NotNull(reloaded);
        Assert.Empty(loadProblems);
        Character reloadedHero = reloaded!.Party[0];
        Assert.Equal(2, reloadedHero.Level);
        Assert.Equal(expectedVit, reloadedHero.Attributes["vit"]);
        Assert.Equal(expectedFinalHp, reloadedHero.Tracks["hp"].Max);
        Assert.Equal(expectedFinalHp, reloadedHero.Tracks["hp"].Current);
        Assert.Equal(expectedFinalStamina, reloadedHero.Tracks["stamina"].Current);
    }

    [Fact]
    public void PreLevelHooks_HandleHealSeparation_RefusedChoices_DynamicHpBonus_And_ExprBounds()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        string rulesDir = Path.Combine(scratch.Root, "edge-rules");
        string campDir = Path.Combine(scratch.Root, "edge-camp");
        Directory.CreateDirectory(rulesDir);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));

        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        {
          "format": 1,
          "id": "edge-rules",
          "kind": "ruleset",
          "version": "1.0.0",
          "title": "Pre-Level Edge Rules",
          "requires": [],
          "provenance": "Test."
        }
        """);
        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
        [
          { "type": "attribute", "id": "vit", "name": "Vitality", "min": 1, "max": 30, "default": 10 },
          { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true, "min": 0 },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "race", "id": "human", "name": "Human" },
          { "type": "feature", "id": "grit", "name": "Grit", "kind": "feat" },
          {
            "type": "character-creation",
            "id": "standard",
            "name": "Standard",
            "method": "array",
            "attributes": ["vit"],
            "array": [10]
          },
          {
            "type": "advancement",
            "id": "standard",
            "name": "Standard",
            "kind": "experience",
            "experience": "class",
            "defer_level_up": true
          },
          {
            "type": "class",
            "id": "knight",
            "name": "Knight",
            "levels": [
              { "xp": 0, "hp": "10", "hp_bonus": "self.vit - 10" },
              { "xp": 100, "hp": "4", "hp_bonus": "self.vit - 10", "grants": [{ "kind": "feat", "count": 1 }] }
            ]
          }
        ]
        """);

        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "edge-camp",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Pre-Level Edge Campaign",
          "provenance": "Test.",
          "requires": [
            { "id": "edge-rules", "version": ">=1.0.0" },
            { "id": "tiny-art", "version": ">=0.1.0" }
          ],
          "scripts": {
            "files": ["scripts/edge.ts"],
            "state": {
              "before_runs": 0,
              "last_hp_gain": 0
            }
          }
        }
        """);
        File.WriteAllText(Path.Combine(campDir, "defs.json"), """
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "Pre-Level Edge Campaign",
            "start": { "area": "hall", "entry": "start" },
            "party": { "min": 1, "max": 4 },
            "starting_party": ["hero"]
          },
          {
            "type": "npc",
            "id": "hero",
            "character": {
              "id": "hero",
              "name": "Hero",
              "race": "edge-rules:human",
              "creation": "edge-rules:standard",
              "levels": [{ "class": "edge-rules:knight", "gain": 10 }],
              "experience": 150,
              "attributes": { "vit": 12 },
              "tracks": { "hp": { "current": 5, "max": 10 } },
              "balances": { "gold": 0 },
              "equipment": [],
              "conditions": []
            }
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
        File.WriteAllText(Path.Combine(campDir, "scripts", "edge.ts"), """
        on("advancement.before_level_up", (e, s) => {
          set("before_runs", s.before_runs + 1);
          // Heal 2 HP without changing max HP (R12021-1):
          op({ op: "apply", creature: e.character_id, do: { op: "heal", track: "edge-rules:hp", amount: "2" } });
        });

        hook("advancement.level_hp", {
          when: () => true,
          run: () => JSON.stringify({ kept: 4 }),
        });

        on("advancement.level_up", (e) => {
          set("last_hp_gain", e.hp_gain);
        });

        command("show-state", (_args, s) => {
          say(`runs=${s.before_runs},hp_gain=${s.last_hp_gain}`);
        });

        command("bad-expr-index", () => {
          say(String(expr("self.level", "edge-camp.nobody")));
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
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 5));
        runner.Begin(DeterministicRandom.Shared);

        // R12021-2: An ID that names no party member produces a normal script_failed diagnostic, not IndexOutOfRangeException:
        IReadOnlyList<PlayFact> badExpr = runner.Execute("bad-expr-index", DeterministicRandom.Shared);
        Assert.Contains(badExpr, f => f.Kind == "script_failed" && f.Describe().Contains("no active party member has the ID", StringComparison.Ordinal));

        // R12021-3: Missing required --feature refuses BEFORE running pre-level hook (before_runs stays 0, HP stays 5):
        IReadOnlyList<PlayFact> refusedLevel = runner.Execute("level 1", DeterministicRandom.Shared);
        Assert.Contains(refusedLevel, f => f is RefusedFact);
        Assert.Equal(1, runner.State.Party[0].Level);
        Assert.Equal(5m, runner.State.Party[0].Tracks["hp"].Current);
        Assert.Equal("runs=0,hp_gain=0", string.Join("", runner.Execute("show-state", DeterministicRandom.Shared).Select(f => f.Describe())));

        // Retry with --feature grit: runs before_level_up ONCE, heals +2 (5 -> 7), adds kept=4 + dynamic hp_bonus=+2 (effective max 12 -> 18, +6 current -> 7 + 6 = 13/18):
        // Note: L1 had stored max=10 + L1 hp_bonus (+2) = 12 effective max; L2 adds kept=4 (stored max 14) + L2 hp_bonus (+2) = 18 effective max (+6 delta!).
        // With R12021-1 fixed, the +2 pre-level heal is NOT subtracted from the +6 max delta: 5 + 2 + 6 = 13 current HP!
        // With R12021-4 fixed, kept=4 + class hp_bonus=2 => hp_gain=6, effective max=18, current=13, and save/load matches!
        IReadOnlyList<PlayFact> okLevel = runner.Execute("level 1 --feature grit", DeterministicRandom.Shared);
        Assert.DoesNotContain(okLevel, f => f is RefusedFact || f.Kind == "script_failed");
        Character hero = runner.State.Party[0];
        Evaluator eval = new(rules, null);
        Assert.Equal(2, hero.Level);
        Assert.Equal(14m, hero.Tracks["hp"].Max);
        Assert.Equal(18m, eval.KnownTrackMax(hero.ToCreature(), rules.Tracks["hp"]));
        Assert.Equal(13m, hero.Tracks["hp"].Current);
        Assert.Equal("runs=1,hp_gain=6", string.Join("", runner.Execute("show-state", DeterministicRandom.Shared).Select(f => f.Describe())));

        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadProblems = [];
        CampaignState? reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "edge-save.json", set, loadProblems);
        Assert.NotNull(reloaded);
        Assert.Empty(loadProblems);
        Character reloadedHero = reloaded!.Party[0];
        Assert.Equal(14m, reloadedHero.Tracks["hp"].Max);
        Assert.Equal(18m, eval.KnownTrackMax(reloadedHero.ToCreature(), rules.Tracks["hp"]));
        Assert.Equal(13m, reloadedHero.Tracks["hp"].Current);
    }

    [Fact]
    public void ChangeClass_UnequipAllNonCursed_MovesAllNonCursedToPack_KeepsCursed_And_LoadsFromSave()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        string rulesDir = Path.Combine(scratch.Root, "uanc-rules");
        string campDir = Path.Combine(scratch.Root, "uanc-camp");
        Directory.CreateDirectory(rulesDir);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));

        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        {
          "format": 1,
          "id": "uanc-rules",
          "kind": "ruleset",
          "version": "1.0.0",
          "title": "Unequip All Non-Cursed Rules",
          "requires": [],
          "provenance": "Test."
        }
        """);
        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
        [
          { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 20, "default": 10 },
          { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true, "min": 0 },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "race", "id": "human", "name": "Human" },
          { "type": "slot", "id": "body", "name": "Body", "kinds": ["armour"], "count": 1 },
          { "type": "slot", "id": "back", "name": "Back", "kinds": ["cloak"], "count": 1 },
          { "type": "slot", "id": "head", "name": "Head", "kinds": ["helm"], "count": 1 },
          { "type": "item", "id": "plate", "name": "Plate Mail", "kind": "armour", "level": 1, "weight": 20, "cost": 50, "currency": "gold" },
          { "type": "item", "id": "cloak", "name": "Travel Cloak", "kind": "cloak", "level": 1, "size": [2, 1], "weight": 2, "cost": 10, "currency": "gold" },
          { "type": "item", "id": "cursed_helm", "name": "Cursed Helm", "kind": "helm", "cursed": true, "weight": 4, "cost": 30, "currency": "gold" },
          {
            "type": "class",
            "id": "warrior",
            "name": "Warrior",
            "levels": [{ "xp": 0, "hp": "10" }, { "xp": 100, "hp": "8" }]
          },
          {
            "type": "class",
            "id": "mage",
            "name": "Mage",
            "equipment": "item.kind == 'cloak'",
            "levels": [{ "xp": 0, "hp": "6" }, { "xp": 100, "hp": "4" }]
          },
          {
            "type": "character-creation",
            "id": "standard",
            "name": "Standard",
            "method": "array",
            "attributes": ["str"],
            "array": [10]
          },
          {
            "type": "advancement",
            "id": "standard",
            "name": "Standard",
            "kind": "experience",
            "experience": "class",
            "reclass": {
              "free": true,
              "keep_hp": true,
              "keep_spells": true
            }
          }
        ]
        """);

        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "uanc-camp",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Unequip All Non-Cursed Campaign",
          "provenance": "Test.",
          "requires": [
            { "id": "uanc-rules", "version": ">=1.0.0" },
            { "id": "tiny-art", "version": ">=0.1.0" }
          ],
          "scripts": {
            "files": ["scripts/uanc.ts"],
            "state": {
              "last_unequipped": ""
            }
          }
        }
        """);
        File.WriteAllText(Path.Combine(campDir, "defs.json"), """
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "UANC Campaign",
            "start": { "area": "hall", "entry": "start" },
            "party": { "min": 1, "max": 4 },
            "starting_party": ["default_hero", "w7_hero"]
          },
          {
            "type": "npc",
            "id": "default_hero",
            "character": {
              "id": "default_hero",
              "name": "DefaultHero",
              "race": "uanc-rules:human",
              "creation": "uanc-rules:standard",
              "levels": [{ "class": "uanc-rules:warrior", "gain": 10 }],
              "experience": 50,
              "attributes": { "str": 12 },
              "tracks": { "hp": { "current": 10, "max": 10 } },
              "balances": { "gold": 0 },
              "equipment": [
                { "item": "uanc-rules:plate", "level": 1 },
                { "item": "uanc-rules:cloak", "level": 3 }
              ],
              "conditions": []
            }
          },
          {
            "type": "npc",
            "id": "w7_hero",
            "character": {
              "id": "w7_hero",
              "name": "W7Hero",
              "race": "uanc-rules:human",
              "creation": "uanc-rules:standard",
              "levels": [{ "class": "uanc-rules:warrior", "gain": 10 }],
              "experience": 50,
              "attributes": { "str": 12 },
              "tracks": { "hp": { "current": 10, "max": 10 } },
              "balances": { "gold": 0 },
              "equipment": [
                { "item": "uanc-rules:plate", "level": 2 },
                { "item": "uanc-rules:cloak", "level": 4 },
                { "item": "uanc-rules:cursed_helm", "cursed": true }
              ],
              "conditions": []
            }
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
        File.WriteAllText(Path.Combine(campDir, "scripts", "uanc.ts"), """
        on("advancement.class_changed", (e) => {
          set("last_unequipped", e.unequipped.join(","));
        });

        command("reclass-default", () => {
          op({ op: "change_class", member: "uanc-camp.default_hero", class: "uanc-rules:mage" });
        });

        command("reclass-w7-default-fail", () => {
          op({ op: "change_class", member: "uanc-camp.w7_hero", class: "uanc-rules:mage" });
        });

        command("reclass-w7-clean", () => {
          op({ op: "change_class", member: "uanc-camp.w7_hero", class: "uanc-rules:mage", unequip_all_non_cursed: true });
        });

        command("show-unequipped", (_args, s) => {
          say(s.last_unequipped);
        });
        """);

        foreach (string dir in new[] { rulesDir, campDir })
        {
            using StringWriter sw = new();
            Assert.True(TalesCli.Run(["module", "validate", dir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        // Verify schema and generated typings document `unequip_all_non_cursed`.
        string dts = File.ReadAllText(Path.Combine(campDir, "scripts", "out", "tales.d.ts"));
        Assert.Contains("unequip_all_non_cursed", dts, StringComparison.Ordinal);

        using (StringWriter advSchema = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "advancement"], advSchema, RepoRoot, TalesDomains.Default));
            Assert.Contains("unequip_all_non_cursed", advSchema.ToString(), StringComparison.Ordinal);
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 9));
        runner.Begin(DeterministicRandom.Shared);

        Character defaultHero = runner.State.Party[0];
        Character w7Hero = runner.State.Party[1];

        // 1) Default behavior without `unequip_all_non_cursed`: forbidden plate is unequipped, allowed cloak stays equipped.
        IReadOnlyList<PlayFact> defFacts = runner.Execute("reclass-default", DeterministicRandom.Shared);
        Assert.DoesNotContain(defFacts, f => f is RefusedFact || f.Kind is "script_failed" or "script_refused");
        Assert.Equal("mage", defaultHero.Class?.Id);
        Assert.Equal(["cloak"], defaultHero.Equipment.Copies.Select(c => c.Item.Id).ToArray());
        Assert.Contains(runner.Packs.PackOf(runner.State, defaultHero).Copies, c => c.Item.Id == "plate");
        Assert.Equal("uanc-rules:plate", string.Join("", runner.Execute("show-unequipped", DeterministicRandom.Shared).Select(f => f.Describe())));

        // 2) Default behavior on w7_hero refuses because cursed_helm is forbidden by mage.
        IReadOnlyList<PlayFact> defFail = runner.Execute("reclass-w7-default-fail", DeterministicRandom.Shared);
        Assert.Contains(defFail, f => f.Kind == "script_refused");
        Assert.Equal("warrior", w7Hero.Class?.Id);

        // 3) With `unequip_all_non_cursed: true`: BOTH plate (forbidden, level 2) and 2x1 cloak (allowed, level 4) move to pack
        //    without overlapping footprints (R12020-1), cursed_helm remains equipped, and BOTH stowed copies survive save/load (R12020-2)!
        IReadOnlyList<PlayFact> cleanFacts = runner.Execute("reclass-w7-clean", DeterministicRandom.Shared);
        Assert.DoesNotContain(cleanFacts, f => f is RefusedFact || f.Kind is "script_failed" or "script_refused");
        Assert.Equal("mage", w7Hero.Class?.Id);
        Assert.Equal(["cursed_helm"], w7Hero.Equipment.Copies.Select(c => c.Item.Id).ToArray());
        Assert.True(w7Hero.Equipment.Copies.Single().Cursed);
        Pack w7Pack = runner.Packs.PackOf(runner.State, w7Hero);
        Assert.Contains(w7Pack.Copies, c => c.Item.Id == "plate" && c.Level == 1);
        Assert.Contains(w7Pack.Copies, c => c.Item.Id == "plate" && c.Level == 2);
        Assert.Contains(w7Pack.Copies, c => c.Item.Id == "cloak" && c.Level == 4);
        AssertNoPackOverlap(w7Pack, runner.Packs.Columns);
        Assert.Equal("uanc-rules:plate,uanc-rules:cloak", string.Join("", runner.Execute("show-unequipped", DeterministicRandom.Shared).Select(f => f.Describe())));

        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadProblems = [];
        CampaignState? reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "uanc-save.json", set, loadProblems);
        Assert.NotNull(reloaded);
        Assert.Empty(loadProblems);
        Character reloadedW7 = reloaded!.Party[1];
        Assert.Equal("mage", reloadedW7.Class?.Id);
        Assert.Equal(["cursed_helm"], reloadedW7.Equipment.Copies.Select(c => c.Item.Id).ToArray());
        Assert.True(reloadedW7.Equipment.Copies.Single().Cursed);
        Pack reloadedPack = runner.Packs.Shared ? reloaded.Inventory : reloadedW7.Pack;
        Assert.Equal(3, reloadedPack.Copies.Count());
        Assert.Contains(reloadedPack.Copies, c => c.Item.Id == "plate" && c.Level == 1);
        Assert.Contains(reloadedPack.Copies, c => c.Item.Id == "plate" && c.Level == 2);
        Assert.Contains(reloadedPack.Copies, c => c.Item.Id == "cloak" && c.Level == 4);
        AssertNoPackOverlap(reloadedPack, runner.Packs.Columns);
    }

    private static void AssertNoPackOverlap(Pack pack, int columns)
    {
        HashSet<int> occupied = [];
        for (int cell = 0; cell < pack.CopyCells.Count; cell++)
        {
            if (pack.CopyAt(cell) is not ItemCopy copy)
            {
                continue;
            }

            (int w, int h) = PackRules.ItemSize(copy.Item);
            int ox = cell % columns;
            int oy = cell / columns;
            Assert.True(ox + w <= columns, $"Item {copy.Item.Id} at cell {cell} overflows pack row width {columns}.");
            for (int dy = 0; dy < h; dy++)
            {
                for (int dx = 0; dx < w; dx++)
                {
                    int covered = ((oy + dy) * columns) + (ox + dx);
                    Assert.True(occupied.Add(covered), $"Pack cell {covered} is overlapped by {copy.Item.Id} anchored at {cell}.");
                }
            }
        }
    }

    [Fact]
    public void PreLevelHooks_PreserveHealWithDynamicStatBonus_RollbackConditionalGrantRefusal_And_AllowPostLevelFeatRequirements()
    {
        using TempModules scratch = new();
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        string rulesDir = Path.Combine(scratch.Root, "r9169-rules");
        string hookCampDir = Path.Combine(scratch.Root, "r9169-hook-camp");
        string plainCampDir = Path.Combine(scratch.Root, "r9169-plain-camp");
        Directory.CreateDirectory(rulesDir);
        Directory.CreateDirectory(Path.Combine(hookCampDir, "scripts"));
        Directory.CreateDirectory(plainCampDir);

        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        {
          "format": 1,
          "id": "r9169-rules",
          "kind": "ruleset",
          "version": "1.0.0",
          "title": "Round 9169 Rules",
          "requires": [],
          "provenance": "Test."
        }
        """);
        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
        [
          { "type": "attribute", "id": "vit", "name": "Vitality", "min": 1, "max": 30, "default": 10 },
          { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true, "min": 0 },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "race", "id": "human", "name": "Human" },
          { "type": "feature", "id": "grit", "name": "Grit", "kind": "feat", "requirements": "self.max_hp >= 14 and self.vit >= 12" },
          { "type": "feature", "id": "robust", "name": "Robust", "kind": "feat", "requirements": "self.max_hp >= 14" },
          {
            "type": "character-creation",
            "id": "standard",
            "name": "Standard",
            "method": "array",
            "attributes": ["vit"],
            "array": [10]
          },
          {
            "type": "advancement",
            "id": "standard",
            "name": "Standard",
            "kind": "experience",
            "experience": "class",
            "defer_level_up": true,
            "grants": [
              { "kind": "feat", "count": 1, "when": "self.level == 2 and self.vit >= 12" }
            ]
          },
          {
            "type": "class",
            "id": "paladin",
            "name": "Paladin",
            "levels": [
              { "xp": 0, "hp": "10", "hp_bonus": "self.vit - 10" },
              { "xp": 100, "hp": "4" }
            ]
          },
          {
            "type": "class",
            "id": "brute",
            "name": "Brute",
            "levels": [
              { "xp": 0, "hp": "10" },
              { "xp": 100, "hp": "4", "grants": [{ "kind": "feat", "count": 1 }] }
            ]
          }
        ]
        """);

        // Campaign 1: pre-level hook raises VIT 10->12 (triggering +2 L1 dynamic hp_bonus AND unlocking the conditional feat),
        // heals +2 on 5/10 HP, and increments both script state and character map.
        File.WriteAllText(Path.Combine(hookCampDir, "module.json"), """
        {
          "format": 1,
          "id": "r9169-hook-camp",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Round 9169 Hook Campaign",
          "provenance": "Test.",
          "requires": [
            { "id": "r9169-rules", "version": ">=1.0.0" },
            { "id": "tiny-art", "version": ">=0.1.0" }
          ],
          "scripts": {
            "files": ["scripts/r9169.ts"],
            "state": { "runs": 0 }
          }
        }
        """);
        File.WriteAllText(Path.Combine(hookCampDir, "defs.json"), """
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "Hook Campaign",
            "start": { "area": "hall", "entry": "start" },
            "party": { "min": 1, "max": 4 },
            "starting_party": ["hero", "refill_hero", "ally"]
          },
          {
            "type": "npc",
            "id": "hero",
            "character": {
              "id": "hero",
              "name": "Hero",
              "race": "r9169-rules:human",
              "creation": "r9169-rules:standard",
              "levels": [{ "class": "r9169-rules:paladin", "gain": 10 }],
              "experience": 150,
              "attributes": { "vit": 10 },
              "tracks": { "hp": { "current": 5, "max": 10 } },
              "balances": { "gold": 0 },
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "npc",
            "id": "refill_hero",
            "character": {
              "id": "refill_hero",
              "name": "RefillHero",
              "race": "r9169-rules:human",
              "creation": "r9169-rules:standard",
              "levels": [{ "class": "r9169-rules:paladin", "gain": 10 }],
              "experience": 150,
              "attributes": { "vit": 10 },
              "tracks": { "hp": { "current": 5, "max": 10 } },
              "balances": { "gold": 0 },
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "npc",
            "id": "ally",
            "character": {
              "id": "ally",
              "name": "Ally",
              "race": "r9169-rules:human",
              "creation": "r9169-rules:standard",
              "levels": [{ "class": "r9169-rules:paladin", "gain": 10 }],
              "experience": 0,
              "attributes": { "vit": 10 },
              "tracks": { "hp": { "current": 4, "max": 10 } },
              "balances": { "gold": 0 },
              "equipment": [],
              "conditions": []
            }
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
        File.WriteAllText(Path.Combine(hookCampDir, "scripts", "r9169.ts"), """
        on("advancement.before_level_up", (e, s) => {
          set("runs", s.runs + 1);
          op({ op: "map_add", scope: `character:${e.character_id}`, map: "adv", key: "counter", amount: 1 });
          op({ op: "apply", creature: e.character_id, do: { op: "alter_stat", stat: "vit", amount: "2" } });
          if (e.character_id === "r9169-hook-camp.refill_hero") {
            op({ op: "apply", creature: e.character_id, do: { op: "heal", track: "r9169-rules:hp", amount: "self.max_hp" } });
          } else {
            op({ op: "apply", creature: e.character_id, do: { op: "heal", track: "r9169-rules:hp", amount: "2" } });
            // Also heal a second active party member to verify party-wide rollback on refusal (R12021-3):
            op({ op: "apply", creature: "r9169-hook-camp.ally", do: { op: "heal", track: "r9169-rules:hp", amount: "3" } });
          }
        });

        command("show-runs", (_args, s) => {
          say(`runs=${s.runs}`);
        });
        """);

        // Campaign 2: NO scripts/hooks registered at all (R12021-5: feat requiring self.max_hp >= 14 on L2 +4 HP).
        File.WriteAllText(Path.Combine(plainCampDir, "module.json"), """
        {
          "format": 1,
          "id": "r9169-plain-camp",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Round 9169 Plain Campaign",
          "provenance": "Test.",
          "requires": [
            { "id": "r9169-rules", "version": ">=1.0.0" },
            { "id": "tiny-art", "version": ">=0.1.0" }
          ]
        }
        """);
        File.WriteAllText(Path.Combine(plainCampDir, "defs.json"), """
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "Plain Campaign",
            "start": { "area": "hall", "entry": "start" },
            "party": { "min": 1, "max": 4 },
            "starting_party": ["brute_hero"]
          },
          {
            "type": "npc",
            "id": "brute_hero",
            "character": {
              "id": "brute_hero",
              "name": "Brute",
              "race": "r9169-rules:human",
              "creation": "r9169-rules:standard",
              "levels": [{ "class": "r9169-rules:brute", "gain": 10 }],
              "experience": 150,
              "attributes": { "vit": 10 },
              "tracks": { "hp": { "current": 10, "max": 10 } },
              "balances": { "gold": 0 },
              "equipment": [],
              "conditions": []
            }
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

        foreach (string dir in new[] { rulesDir, hookCampDir, plainCampDir })
        {
            using StringWriter sw = new();
            Assert.True(TalesCli.Run(["module", "validate", dir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        // 1) Verify R12021-3 & R12021-1 on hookCampDir:
        ModuleSet hookSet = ModuleLoader.Load(hookCampDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(hookSet.IsValid, string.Join(Environment.NewLine, hookSet.Diagnostics));
        RuleSet hookRules = hookSet.Rules!;
        Definition hookCamp = hookRules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner hookRunner = new(hookRules, CampaignRunner.NewState(hookRules, hookCamp, CampaignRunner.StartingParty(hookRules, hookCamp)!, seed: 11));
        hookRunner.Begin(DeterministicRandom.Shared);

        // Missing --feature on conditional grant unlocked by VIT 10->12 MUST refuse and roll back VIT, HP, script state, character map, AND ally's heal (R12021-3)!
        IReadOnlyList<PlayFact> refused = hookRunner.Execute("level 1", DeterministicRandom.Shared);
        Assert.Contains(refused, f => f is RefusedFact);
        Character paladin = hookRunner.State.Party[0];
        Character refillPaladin = hookRunner.State.Party[1];
        Character ally = hookRunner.State.Party[2];
        Assert.Equal(1, paladin.Level);
        Assert.Equal(10m, paladin.Attributes["vit"]);
        Assert.Equal(5m, paladin.Tracks["hp"].Current);
        Assert.Equal(4m, ally.Tracks["hp"].Current);
        Assert.False(paladin.Maps.TryGetValue("adv", out SortedDictionary<string, decimal>? advMap) && advMap.ContainsKey("counter"));
        Assert.Equal("runs=0", string.Join("", hookRunner.Execute("show-runs", DeterministicRandom.Shared).Select(f => f.Describe())));

        // Retry with --feature grit (which requires BOTH self.max_hp >= 14 AND self.vit >= 12!):
        // Runs pre-level hook ONCE, raises VIT 10->12 (+2 L1 dynamic bonus), heals +2 (5->7), grants +4 kept (max 10 -> 16, +6 delta) => 13/16 HP, ally healed 4->7!
        IReadOnlyList<PlayFact> succeeded = hookRunner.Execute("level 1 --feature grit", DeterministicRandom.Shared);
        Assert.DoesNotContain(succeeded, f => f is RefusedFact || f.Kind is "script_failed" or "script_refused");
        Evaluator hookEval = new(hookRules, null);
        Assert.Equal(2, paladin.Level);
        Assert.Equal(12m, paladin.Attributes["vit"]);
        Assert.Equal(16m, hookEval.KnownTrackMax(paladin.ToCreature(), hookRules.Tracks["hp"]));
        Assert.Equal(13m, paladin.Tracks["hp"].Current);
        Assert.Equal(7m, ally.Tracks["hp"].Current);
        Assert.Equal(1m, paladin.Maps["adv"]["counter"]);
        Assert.Equal("runs=1", string.Join("", hookRunner.Execute("show-runs", DeterministicRandom.Shared).Select(f => f.Describe())));
        Assert.Contains(paladin.Features, f => f.Id == "grit");

        // R12021-6: Full pre-level refill (`amount: "self.max_hp"`) on refill_hero (5/10 -> VIT +2 -> max 12 -> refill 12 -> L2 +4 -> max 16)
        // MUST be constrained to 16/16 (not 18/16!), while preserving the small-heal result of 13/16 above!
        IReadOnlyList<PlayFact> refillSucceeded = hookRunner.Execute("level 2 --feature grit", DeterministicRandom.Shared);
        Assert.DoesNotContain(refillSucceeded, f => f is RefusedFact || f.Kind is "script_failed" or "script_refused");
        Assert.Equal(2, refillPaladin.Level);
        Assert.Equal(16m, hookEval.KnownTrackMax(refillPaladin.ToCreature(), hookRules.Tracks["hp"]));
        Assert.Equal(16m, refillPaladin.Tracks["hp"].Current);

        // 2) Verify R12021-5 on plainCampDir (no hooks registered, feat requires self.max_hp >= 14 granted by L2 +4 HP):
        ModuleSet plainSet = ModuleLoader.Load(plainCampDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(plainSet.IsValid, string.Join(Environment.NewLine, plainSet.Diagnostics));
        RuleSet plainRules = plainSet.Rules!;
        Definition plainCamp = plainRules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner plainRunner = new(plainRules, CampaignRunner.NewState(plainRules, plainCamp, CampaignRunner.StartingParty(plainRules, plainCamp)!, seed: 11));
        plainRunner.Begin(DeterministicRandom.Shared);

        IReadOnlyList<PlayFact> plainLevel = plainRunner.Execute("level 1 --feature robust", DeterministicRandom.Shared);
        Assert.DoesNotContain(plainLevel, f => f is RefusedFact);
        Character brute = plainRunner.State.Party[0];
        Assert.Equal(2, brute.Level);
        Assert.Equal(14m, brute.Tracks["hp"].Max);
        Assert.Contains(brute.Features, f => f.Id == "robust");
    }
}
