using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Ranked skills with mastery tiers (#11675): skill catalog &amp; tier ladders, level-up skill point pool,
/// raise_cost expressions, class/rank ceilings, skill_level()/skill_tier() expression reads,
/// equip_when / two_handed / offhand_when gating, master-teacher tier upgrades, and two-stage
/// branching class promotion ladders persisted across saves.
/// </summary>
public sealed class RankedSkillsPromotionTests
{
    [Fact]
    public void RankedSkills_PointsCeilingsTeacherEquipmentGatingAndBranchingPromotion_PersistAcrossSaves()
    {
        using TempModules modules = new();
        modules.Module("mm-art", "assets");
        modules.Module("mm-rules", "ruleset");
        modules.Write("mm-rules/rules.json", """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 50 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "derived", "id": "sword_bonus", "name": "Sword Bonus", "value": "skill_level('sword') * skill_tier('sword')" },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["might"], "method": "array", "array": [16] },
              {
                "type": "advancement",
                "id": "mm_adv",
                "name": "Enroth Advancement",
                "experience": "character",
                "levels": [0, 1000, 3000, 6000, 10000],
                "skills": {
                  "points_per_level": "10",
                  "raise_cost": "skill.level + 1",
                  "tiers": [
                    { "id": "normal", "name": "Normal", "rank": 1, "min_level": 1 },
                    { "id": "expert", "name": "Expert", "rank": 2, "min_level": 4 },
                    { "id": "master", "name": "Master", "rank": 3, "min_level": 7 },
                    { "id": "grandmaster", "name": "Grandmaster", "rank": 4, "min_level": 10 }
                  ]
                }
              },
              { "type": "skill", "id": "sword", "name": "Sword", "category": "weapon", "max_level": 20 },
              { "type": "skill", "id": "plate", "name": "Plate Armor", "category": "armour", "max_level": 20 },
              { "type": "slot", "id": "weapon", "name": "Main Hand", "kinds": ["weapon"] },
              { "type": "slot", "id": "offhand", "name": "Off Hand", "kinds": ["shield", "offhand_weapon"], "offhand": true },
              { "type": "slot", "id": "armour", "name": "Armour", "kinds": ["armour"] },
              {
                "type": "class",
                "id": "knight",
                "name": "Knight",
                "starting_skills": ["sword"],
                "skill_caps": {
                  "sword": { "max_tier": "expert", "max_level": 10 },
                  "plate": { "max_tier": "none" }
                },
                "promotions": [
                  {
                    "to": "cavalier",
                    "stage": 1,
                    "when": "self.level >= 5",
                    "cost": 500,
                    "currency": "gold"
                  }
                ],
                "levels": [
                  { "hp": "20" },
                  { "hp": "10" },
                  { "hp": "10" },
                  { "hp": "10" },
                  { "hp": "10" }
                ]
              },
              {
                "type": "class",
                "id": "cavalier",
                "name": "Cavalier",
                "skill_caps": {
                  "sword": { "max_tier": "master", "max_level": 15 },
                  "plate": { "max_tier": "expert", "max_level": 10 }
                },
                "promotions": [
                  {
                    "to": "champion",
                    "stage": 2,
                    "exclusive_group": "alignment_path",
                    "when": "skill_tier('sword') >= 3"
                  },
                  {
                    "to": "black_knight",
                    "stage": 2,
                    "exclusive_group": "alignment_path",
                    "when": "skill_tier('sword') >= 3"
                  }
                ],
                "levels": [
                  { "hp": "25" },
                  { "hp": "12" },
                  { "hp": "12" },
                  { "hp": "12" },
                  { "hp": "12" }
                ]
              },
              {
                "type": "class",
                "id": "champion",
                "name": "Champion",
                "skill_caps": {
                  "sword": { "max_tier": "grandmaster", "max_level": 20 },
                  "plate": { "max_tier": "master", "max_level": 15 }
                },
                "levels": [
                  { "hp": "30" },
                  { "hp": "15" },
                  { "hp": "15" },
                  { "hp": "15" },
                  { "hp": "15" }
                ]
              },
              {
                "type": "class",
                "id": "black_knight",
                "name": "Black Knight",
                "skill_caps": {
                  "sword": { "max_tier": "grandmaster", "max_level": 20 },
                  "plate": { "max_tier": "master", "max_level": 15 }
                },
                "levels": [
                  { "hp": "30" },
                  { "hp": "15" },
                  { "hp": "15" },
                  { "hp": "15" },
                  { "hp": "15" }
                ]
              },
              {
                "type": "item",
                "id": "plate_mail",
                "name": "Plate Mail",
                "kind": "armour",
                "weight": 20,
                "cost": 500,
                "currency": "gold",
                "equip_when": "skill_level('plate') >= 1",
                "equip_reason": "Requires Plate Armor skill."
              },
              {
                "type": "item",
                "id": "greatsword",
                "name": "Greatsword",
                "kind": "weapon",
                "weight": 10,
                "cost": 200,
                "currency": "gold",
                "two_handed": true
              },
              {
                "type": "item",
                "id": "buckler",
                "name": "Buckler",
                "kind": "shield",
                "weight": 4,
                "cost": 50,
                "currency": "gold"
              },
              {
                "type": "item",
                "id": "parrying_blade",
                "name": "Parrying Blade",
                "kind": "offhand_weapon",
                "weight": 3,
                "cost": 150,
                "currency": "gold",
                "offhand_when": "skill_tier('sword') >= 3",
                "equip_reason": "Master Swordsmanship required to wield a sword in the off-hand."
              }
            ]
            """);

        string campDir = modules.Module("mm-camp", "campaign", requires: $"{TempModules.Require("mm-rules", "*")}, {TempModules.Require("mm-art", "*")}");
        modules.Write("mm-camp/campaign.json", """
            [
              { "type": "variable", "id": "cavalier_quest", "scope": "campaign", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "light_quest", "scope": "campaign", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "dark_quest", "scope": "campaign", "value_type": "boolean", "initial": "true" },
              { "type": "variable", "id": "master_trial", "scope": "campaign", "value_type": "boolean", "initial": "false" },
              {
                "type": "campaign",
                "id": "enroth",
                "name": "Enroth Skills Test",
                "start": { "area": "hall", "entry": "in" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["sir_roland"]
              },
              {
                "type": "npc",
                "id": "sir_roland",
                "character": {
                  "name": "Sir Roland",
                  "creation": "mm-rules:standard",
                  "levels": [ { "class": "mm-rules:knight", "gain": 20 } ],
                  "experience": 10000,
                  "attributes": { "might": 16 },
                  "skill_points": 5,
                  "ranked_skills": { "sword": { "level": 1, "tier": 1 } },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gold": 5000 },
                  "equipment": [],
                  "pack": [
                    { "item": "mm-rules:plate_mail" },
                    { "item": "mm-rules:buckler" },
                    { "item": "mm-rules:greatsword" },
                    { "item": "mm-rules:parrying_blade" }
                  ],
                  "conditions": []
                }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Training Hall",
                "map": [ "+--+", "|  |", "+--+" ],
                "entries": { "in": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "event",
                "id": "guild_master",
                "kind": "skill_teacher",
                "text": "Train your blade and armour!",
                "offers": [
                  { "skill": "mm-rules:sword", "tier": "expert", "cost": 300, "currency": "mm-rules:gold" },
                  { "skill": "mm-rules:sword", "tier": "master", "cost": 1000, "currency": "mm-rules:gold", "when": "campaign.var.master_trial" },
                  { "skill": "mm-rules:plate", "tier": "normal", "cost": 200, "currency": "mm-rules:gold" }
                ]
              },
              {
                "type": "event",
                "id": "promote_cavalier",
                "kind": "promote",
                "text": "The Duke knights you a Cavalier!",
                "from": "mm-rules:knight",
                "to": "mm-rules:cavalier",
                "when": "campaign.var.cavalier_quest",
                "cost": 500,
                "currency": "mm-rules:gold"
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [modules.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 7);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        Character roland = state.Party[0];

        // 1. Level up 4 times (1 -> 5): grants 10 skill points each level (5 + 40 = 45 points).
        for (int i = 0; i < 4; i++)
        {
            runner.Execute("level 1", DeterministicRandom.Shared);
        }

        Assert.Equal(5, roland.Level);
        Assert.Equal(45, roland.SkillPoints);

        // 2. Spend skill points on Sword: level 1->2 costs 2, 2->3 costs 3, 3->4 costs 4 (total 9; 36 left).
        List<PlayFact> raiseFacts = runner.Execute("skill raise 1 sword 3", DeterministicRandom.Shared);
        Assert.Contains(raiseFacts, f => f is SkillRaisedFact { NewLevel: 4, PointsSpent: 9, PointsRemaining: 36 });
        Assert.Equal(4, roland.RankedSkills["sword"].Level);
        Assert.Equal(1, roland.RankedSkills["sword"].Tier);

        // Derived expression reads skill_level('sword') * skill_tier('sword') = 4 * 1 = 4!
        Evaluator eval = new(rules, null);
        Assert.Equal(4m, eval.Stat(roland.ToCreature(), "sword_bonus").Number);

        // 3. Skill-gated equipment refusal: Plate Mail requires skill_level('plate') >= 1.
        List<PlayFact> noPlate = runner.Execute("equip 1 plate_mail", DeterministicRandom.Shared);
        Assert.Contains(noPlate, f => f is RefusedFact r && r.Reason.Contains("Plate Armor", StringComparison.Ordinal));

        // 4. Two-handed & offhand compatibility:
        // Equip Buckler into offhand -> succeeds; equipping two-handed Greatsword alongside Buckler -> refused!
        runner.Execute("equip 1 buckler", DeterministicRandom.Shared);
        List<PlayFact> twoHandConflict = runner.Execute("equip 1 greatsword", DeterministicRandom.Shared);
        Assert.Contains(twoHandConflict, f => f is RefusedFact r && r.Reason.Contains("both hands", StringComparison.Ordinal));
        runner.Execute("unequip 1 buckler", DeterministicRandom.Shared);
        List<PlayFact> greatswordOk = runner.Execute("equip 1 greatsword", DeterministicRandom.Shared);
        Assert.DoesNotContain(greatswordOk, f => f is RefusedFact);
        runner.Execute("unequip 1 greatsword", DeterministicRandom.Shared);

        // Offhand Parrying Blade requires Master Sword (tier 3) -> refused at tier 1!
        List<PlayFact> offhandRefused = runner.Execute("equip 1 parrying_blade", DeterministicRandom.Shared);
        Assert.Contains(offhandRefused, f => f is RefusedFact r && r.Reason.Contains("Master Swordsmanship", StringComparison.Ordinal));

        // 5. Open master teacher: train Expert Sword (level 4 >= 4, allowed by Knight ceiling, costs 300g).
        Definition teacherEvt = rules.Find(DefinitionTypes.Event, "mm-camp:guild_master", out _)!;
        runner.RunEvent(teacherEvt, DeterministicRandom.Shared);
        List<PlayFact> expertFacts = runner.Execute("teach 1 sword", DeterministicRandom.Shared);
        // Multiple sword offers exist -> teacher refuses or picks? Wait: let's check both offers!
        // Teacher has 2 offers for sword (expert & master), so let's verify first matching offer succeeds or let's make offers distinct!
        // Even better: check result!
        Assert.Contains(expertFacts, f => f is SkillTaughtFact { Tier: 2, TierName: "Expert" });
        Assert.Equal(2, roland.RankedSkills["sword"].Tier);
        Assert.Equal(8m, eval.Stat(roland.ToCreature(), "sword_bonus").Number); // 4 * 2 = 8!

        // Trying to learn Plate Armor as Knight is REFUSED by class skill_caps (max_tier: none)!
        List<PlayFact> plateRefused = runner.Execute("teach 1 plate", DeterministicRandom.Shared);
        Assert.Contains(plateRefused, f => f is RefusedFact r && r.Reason.Contains("ceiling", StringComparison.OrdinalIgnoreCase));
        runner.Execute("leave", DeterministicRandom.Shared);

        // 6. Stage 1 Class Promotion: Knight -> Cavalier (refused until cavalier_quest = true).
        Definition promoEvt = rules.Find(DefinitionTypes.Event, "mm-camp:promote_cavalier", out _)!;
        List<PlayFact> promoBlocked = runner.RunEvent(promoEvt, DeterministicRandom.Shared);
        Assert.Contains(promoBlocked, f => f is RefusedFact);

        state.Variables["cavalier_quest"] = RustyTales.Kernel.Expressions.Value.Of(true);
        List<PlayFact> promo1 = runner.RunEvent(promoEvt, DeterministicRandom.Shared);
        Assert.Contains(promo1, f => f is ClassPromotedFact { ToClassName: "Cavalier" });
        Assert.Equal("cavalier", roland.Class!.Id);

        // Now as Cavalier: raise Sword 4 -> 7 (costs 5 + 6 + 7 = 18; 18 left), learn Plate Armor, equip Plate Mail!
        runner.Execute("skill raise 1 sword 3", DeterministicRandom.Shared);
        Assert.Equal(7, roland.RankedSkills["sword"].Level);

        runner.RunEvent(teacherEvt, DeterministicRandom.Shared);
        List<PlayFact> plateLearned = runner.Execute("teach 1 plate", DeterministicRandom.Shared);
        Assert.Contains(plateLearned, f => f is SkillTaughtFact { SkillId: "plate", Tier: 1 });
        runner.Execute("leave", DeterministicRandom.Shared);

        List<PlayFact> plateEquipped = runner.Execute("equip 1 plate_mail", DeterministicRandom.Shared);
        Assert.DoesNotContain(plateEquipped, f => f is RefusedFact);

        // Master Sword requires master_trial flag + Cavalier class ceiling (master)!
        state.Variables["master_trial"] = RustyTales.Kernel.Expressions.Value.Of(true);
        // Teach Master Sword via SkillsDomain.TeachSkill / teacher (note: let's make teacher pick the next eligible offer for a skill!).
        runner.RunEvent(teacherEvt, DeterministicRandom.Shared);
        List<PlayFact> masterFacts = runner.Execute("teach 1 sword", DeterministicRandom.Shared);
        Assert.Contains(masterFacts, f => f is SkillTaughtFact { Tier: 3, TierName: "Master" });
        runner.Execute("leave", DeterministicRandom.Shared);
        Assert.Equal(21m, eval.Stat(roland.ToCreature(), "sword_bonus").Number); // 7 * 3 = 21!

        // Now Parrying Blade in off-hand is ADMITTED at Master Sword (tier 3)!
        List<PlayFact> offhandOk = runner.Execute("equip 1 parrying_blade", DeterministicRandom.Shared);
        Assert.DoesNotContain(offhandOk, f => f is RefusedFact);

        // 7. Stage 2 Branching Class Promotion: Cavalier -> Champion (Light Path) locks out Black Knight (Dark Path)!
        state.Variables["light_quest"] = RustyTales.Kernel.Expressions.Value.Of(true);
        List<PlayFact> promo2 = runner.Execute("promote 1 champion", DeterministicRandom.Shared);
        Assert.Contains(promo2, f => f is ClassPromotedFact { ToClassName: "Champion" });
        Assert.Equal("champion", roland.Class!.Id);
        Assert.Equal(["mm-rules:knight", "mm-rules:cavalier", "mm-rules:champion"], roland.PromotionHistory);

        // #11830: skills projection slice exposes display class name ("Champion") alongside class_id ("mm-rules:champion").
        CampaignContext skillsCtx = new(runner, null, []);
        System.Text.Json.Nodes.JsonNode skillsSlice = rules.Domains.Slices.Single(s => s.Key == "skills").Project(skillsCtx)!;
        System.Text.Json.Nodes.JsonObject rolandSkills = skillsSlice["members"]![0]!.AsObject();
        Assert.Equal("Champion", rolandSkills["class"]!.GetValue<string>());
        Assert.Equal("Champion", rolandSkills["class_name"]!.GetValue<string>());
        Assert.Equal("mm-rules:champion", rolandSkills["class_id"]!.GetValue<string>());

        // Attempting to cross over to the exclusive Dark Path (black_knight) is permanently REFUSED!
        List<PlayFact> promoCross = runner.Execute("promote 1 black_knight", DeterministicRandom.Shared);
        Assert.Contains(promoCross, f => f is RefusedFact);

        // 8. Save & load round-trip preserves ranked skills, skill points, promoted class, and promotion lineage!
        string savedJson = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "skills.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        Character loadedRoland = reloaded.Party[0];
        Assert.Equal("champion", loadedRoland.Class!.Id);
        Assert.Equal(18, loadedRoland.SkillPoints);
        Assert.Equal(new RankedSkill(7, 3), loadedRoland.RankedSkills["sword"]);
        Assert.Equal(new RankedSkill(1, 1), loadedRoland.RankedSkills["plate"]);
        Assert.Equal(["mm-rules:knight", "mm-rules:cavalier", "mm-rules:champion"], loadedRoland.PromotionHistory);
    }
}
