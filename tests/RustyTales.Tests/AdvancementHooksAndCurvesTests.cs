using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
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
        Assert.Contains("log=aria:2,aria:3,aria:4,aria:5,aria:6,borin:2,borin:3,borin:4,borin:5,borin:6", logText, StringComparison.Ordinal);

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
}
