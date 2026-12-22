using RustyTales.Core.Campaigns;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

public sealed class TacticsCombatPipelineTests
{
    [Fact]
    public void TacticsCombatAction_ArmorAbsorption_AndPainStagger_WorkDeterministicallyForPartyAndMonster()
    {
        using TempModules scratch = new();
        string campDir = WritePipelineFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        // Run twice with the same seed to prove 100% deterministic seeded rolls.
        (decimal hp1, decimal armor1, decimal impHp1, bool interrupted1, bool pained1) = RunScenario(set, seed: 77);
        (decimal hp2, decimal armor2, decimal impHp2, bool interrupted2, bool pained2) = RunScenario(set, seed: 77);

        Assert.Equal(hp1, hp2);
        Assert.Equal(armor1, armor2);
        Assert.Equal(impHp1, impHp2);
        Assert.Equal(interrupted1, interrupted2);
        Assert.Equal(pained1, pained2);

        // Imp started at 40 HP; marine's rifle combat_action hits with 10 + str_bonus(2) = 12 bullet damage (modified +2 by weapon -> 14 or flat 12).
        Assert.True(impHp1 < 40m, $"Expected imp HP < 40 after combat_action hit, got {impHp1}");
        // Imp was mid-windup and had pain.chance = 1.0 -> interrupted with cause="pain" and given "pained" condition!
        Assert.True(interrupted1, "Expected pain stagger to interrupt imp windup.");
        Assert.True(pained1, "Expected pain stagger to apply pained condition.");

        // Imp's counter-attack dealt 10 plasma damage against marine with 50% armor absorption (50 armor, 100 hp):
        // floor(10 * 0.5) = 5 absorbed by armor (50 -> 45), remainder 5 hits hp (100 -> 95)!
        Assert.Equal(45m, armor1);
        Assert.Equal(95m, hp1);
    }

    [Fact]
    public void AreaBlow_IsOneOnHitForEachBodyAndOneAttackFaultForSomeoneWhoStandsByThemselves()
    {
        using TempModules scratch = new();
        string campDir = WritePipelineFixture(scratch);
        Edit(scratch, "tac-camp/campaign.json",
            ("\"target\": { \"shape\": \"line\", \"range\": 5 },\n    \"combat_action\": \"tac-rules:rifle_shot\"", "\"target\": { \"shape\": \"area\", \"range\": 5, \"sight\": false },\n    \"on_hit\": \"cry\",\n    \"combat_action\": \"tac-rules:rifle_shot\""),
            ("\"entries\": { \"start\"", "\"characters\": [{ \"id\": \"gate_imp\", \"extends\": \"tac-rules:imp\", \"name\": \"Gate Imp\", \"position\": { \"at\": [3, 0] }, \"behavior\": { \"body\": \"imp_body\" } }],\n    \"entries\": { \"start\""),
            ("\"members\": [{ \"id\": \"m1\", \"character\": \"tac-rules:imp\", \"name\": \"Imp\" }]", "\"members\": [{ \"id\": \"m1\", \"character\": \"tac-rules:imp\", \"name\": \"Imp\" }, { \"id\": \"m2\", \"character\": \"tac-rules:imp\", \"name\": \"Second Imp\" }]"),
            ("\"type\": \"campaign\",", "\"type\": \"event\", \"id\": \"cry\", \"kind\": \"text\", \"text\": \"A howl goes up.\" },\n  { \"type\": \"campaign\","));
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 77));
        runner.Begin(DeterministicRandom.Shared);

        List<PlayFact> facts = [.. runner.Execute("act shoot", DeterministicRandom.Shared), .. runner.Execute("wait 200ms", DeterministicRandom.Shared)];

        Assert.Equal(["Imp", "Second Imp", "Gate Imp"], facts.OfType<BodyHitFact>().Select(hit => hit.Member ?? hit.Name));
        Assert.Equal("tac-camp.arena.gate_imp", Assert.Single(facts.OfType<RustyTales.Core.Domains.FaultFact>(), fault => fault.FaultKind == "attack").Subject);
        Assert.Equal(2, facts.Count(fact => fact.Describe().Contains("A howl goes up.", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("\"swings\": \"2\",", "swings")]
    [InlineData("\"portions\": \"2\",", "portions")]
    [InlineData("\"check_target_bonus\": \"1\",", "check_target_bonus")]
    [InlineData("\"location_outcomes\": { \"head\": [{ \"op\": \"damage\", \"track\": \"hp\", \"amount\": \"1\" }] },", "location_outcomes")]
    [InlineData("\"always\": [{ \"op\": \"flee\" }],", "always[0] is a flee operation")]
    [InlineData("\"always\": [{ \"op\": \"apply_condition\", \"condition\": \"burst\" }],", "always[0].condition is tac-rules:burst")]
    public void CombatActionStruckOnTheMap_WithWhatOnlyATurnFightRuns_IsRefused(string field, string named)
    {
        using TempModules scratch = new();
        string campDir = WritePipelineFixture(scratch);
        Edit(scratch, "tac-rules/rules.json",
            ("\"parameters\": [\"dmg\"],", $"\"parameters\": [\"dmg\"], {field}"),
            ("\"id\": \"pained\",", "\"id\": \"burst\", \"name\": \"Burst\", \"on_apply\": [{ \"op\": \"damage\", \"track\": \"hp\", \"amount\": \"1\" }] },\n  { \"type\": \"condition\", \"id\": \"pained\","));

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);

        ModuleDiagnostic refused = Assert.Single(set.Diagnostics, diagnostic => diagnostic.Rule == "timed_action.combat_action");
        Assert.Contains(named, refused.Message, StringComparison.Ordinal);
        Assert.Contains("tac-rules:rifle_shot", refused.Message, StringComparison.Ordinal);
        Assert.EndsWith("combat_action", refused.JsonPath, StringComparison.Ordinal);
    }

    /// <summary>The world goes on as a separate-screen fight's turns play out, but nobody on the map can attack the party in it (#12105).</summary>
    [Fact]
    public void AMapCreatureWaitsUntilThePartysSeparateFightIsOver()
    {
        using TempModules scratch = new();
        string campDir = WritePipelineFixture(scratch);
        Edit(scratch, "tac-rules/rules.json",
            ("\"levels\": [{ \"xp\": 0, \"hp\": \"100\" }]", "\"levels\": [{ \"xp\": 0, \"hp\": \"100\" }], \"actions\": [{ \"action\": \"imp_claw\" }]"),
            ("\"id\": \"imp\",", "\"id\": \"post\", \"name\": \"Post\", \"stats\": { \"aim\": 1 }, \"vitals\": { \"tracks\": { \"hp\": \"1\", \"armor\": \"0\" } } },\n  { \"type\": \"character\", \"id\": \"imp\","));
        scratch.Write("tac-camp/fight.json", """
            [
              { "type": "encounter", "id": "posts", "name": "Posts", "members": [{ "character": "tac-rules:post", "count": 1 }] },
              { "type": "event", "id": "spar", "kind": "combat", "encounter": "posts", "combat": "tac-rules:standard_combat" }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 7)) { DefaultCombatControl = CombatControlMode.Manual };
        runner.Begin(DeterministicRandom.Shared);

        // The imp is winding up its strike when the party is taken to its fight.
        runner.Execute("wait 200ms", DeterministicRandom.Shared);
        decimal? Hurt() => runner.State.Party[0].Tracks["hp"].Current + runner.State.Party[0].Tracks["armor"].Current;
        Assert.Equal(150, Hurt());
        runner.RunEvent(rules.Find(DefinitionTypes.Event, "tac-camp:spar", out _)!, DeterministicRandom.Shared);
        long before = runner.State.Time.GameMs;
        for (int round = 0; round < 3; round++)
        {
            string actor = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!.PendingDecision!.ActorId;
            Assert.True(runner.Fights.SubmitCombat(new CombatCommand.EndTurn(actor), DeterministicRandom.Shared).Accepted);
        }

        Assert.Equal(before + 18_000, runner.State.Time.GameMs);
        Assert.Equal(150, Hurt());

        CombatDecision last = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!.PendingDecision!;
        Assert.True(runner.Fights.SubmitCombat(new CombatCommand.UseAction(last.ActorId, last.Actions[0].Id, [TestFighters.At(runner, 2, 1)]), DeterministicRandom.Shared).Accepted);
        Assert.Null(runner.State.PendingCombat);
        runner.Execute("wait 4s", DeterministicRandom.Shared);
        Assert.True(Hurt() < 150, "The imp should go back to attacking the party.");
    }

    private static void Edit(TempModules scratch, string file, params (string Old, string New)[] edits)
    {
        string path = Path.Combine(scratch.Root, file);
        string text = File.ReadAllText(path);
        foreach ((string old, string replacement) in edits)
        {
            Assert.Contains(old, text, StringComparison.Ordinal);
            text = text.Replace(old, replacement, StringComparison.Ordinal);
        }

        File.WriteAllText(path, text);
    }

    private static (decimal MarineHp, decimal MarineArmor, decimal ImpHp, bool ImpInterrupted, bool ImpPained) RunScenario(ModuleSet set, ulong seed)
    {
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // 1. Wait 100ms so imp enters its 600ms windup (from behavior), then marine fires combat_action!
        runner.Execute("act shoot", DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> facts = runner.Execute("wait 200ms", DeterministicRandom.Shared);

        // Verify check + damage facts from full combat_action pipeline!
        Assert.Contains(facts, f => f is SceneCheckFact);
        Assert.Contains(facts, f => f is SceneDamageFact);

        // Let imp wind up again or inspect pain interrupt & condition
        bool interrupted = facts.OfType<ActionInterruptedFact>().Any(i => i.Body == "imp1" && i.Cause == "pain");
        MembersFact membersAfterShot = runner.Execute("members", DeterministicRandom.Shared).OfType<MembersFact>().Single();
        MembersFact.Entry impEntry = membersAfterShot.Members.Single(e => e.Body == "imp1");
        decimal impHp = impEntry.Tracks.Single(t => t.Id == "hp").Current!.Value;
        bool impPained = impEntry.Conditions.Contains("Pained");

        // 2. Wait for imp's next attack (after pain expires at +300ms) so monster-on-party combat_action hits marine's armor+hp!
        runner.Execute("wait 1200ms", DeterministicRandom.Shared);
        MembersFact afterCounter = runner.Execute("members", DeterministicRandom.Shared).OfType<MembersFact>().Single();
        MembersFact.Entry marineEntry = afterCounter.Members.Single(e => e.Body == "party");
        decimal marineHp = marineEntry.Tracks.Single(t => t.Id == "hp").Current!.Value;
        decimal marineArmor = marineEntry.Tracks.Single(t => t.Id == "armor").Current!.Value;

        return (marineHp, marineArmor, impHp, interrupted, impPained);
    }

    private static string WritePipelineFixture(TempModules scratch)
    {
        scratch.Module("tac-rules", "ruleset");
        scratch.Write("tac-rules/rules.json", """
            [
              { "type": "attribute", "id": "aim", "name": "Aim", "min": 1, "max": 20, "default": 10 },
              { "type": "derived", "id": "armor_ratio", "name": "Armor Ratio", "value": "0" },
              { "type": "track", "id": "hp", "name": "Hit Points", "min": 0, "max": "100", "from_levels": true },
              {
                "type": "track",
                "id": "armor",
                "name": "Armor",
                "min": 0,
                "max": "200",
                "start": "50",
                "absorbs": { "track": "hp", "ratio": "self.armor_ratio" }
              },
              { "type": "currency", "id": "gold", "name": "Gold" },
              {
                "type": "condition",
                "id": "heavy_vest",
                "name": "Heavy Vest",
                "modifiers": [{ "stat": "armor_ratio", "value": "0.5" }]
              },
              {
                "type": "condition",
                "id": "pained",
                "name": "Pained",
                "modifiers": []
              },
              {
                "type": "check",
                "id": "auto_hit",
                "name": "Auto Hit",
                "roll": "1d1 + self.aim",
                "target": "5",
                "succeeds": "at-least",
                "tiers": [
                  { "name": "hit", "when": "check.total >= check.target" },
                  { "name": "miss", "when": "check.total < check.target" }
                ]
              },
              {
                "type": "action",
                "id": "rifle_shot",
                "name": "Rifle Shot",
                "cost": { "action": 1 },
                "target": "enemy",
                "parameters": ["dmg"],
                "check": "auto_hit",
                "outcomes": {
                  "hit": [{ "op": "damage", "track": "hp", "amount": "use.dmg + self.aim", "damage_type": "bullet" }]
                }
              },
              {
                "type": "action",
                "id": "imp_claw",
                "name": "Imp Claw",
                "cost": { "action": 1 },
                "target": "enemy",
                "check": "auto_hit",
                "outcomes": {
                  "hit": [{ "op": "damage", "track": "hp", "amount": "10", "damage_type": "plasma" }]
                }
              },
              {
                "type": "item",
                "id": "rifle",
                "name": "Combat Rifle",
                "kind": "weapon",
                "cost": 50,
                "currency": "gold",
                "weight": 4,
                "tags": ["rifle"],
                "parameters": { "dmg": "5" }
              },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["aim"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "marine", "name": "Marine", "levels": [{ "xp": 0, "hp": "100" }] },
              {
                "type": "character",
                "id": "imp",
                "name": "Imp",
                "vitals": { "tracks": { "hp": "40", "armor": "0" } },
                "stats": { "aim": 10 },
                "combat": { "actions": [{ "action": "imp_claw" }], "xp": 15 }
              },
              {
                "type": "combat",
                "id": "standard_combat",
                "name": "Standard",
                "track": "hp",
                "round_seconds": 6,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "initiative": "self.aim",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "defeated": "self.hp <= 0",
                "dead": "never"
              }
            ]
            """);

        scratch.Module("tac-art", "assets");
        string campDir = scratch.Module("tac-camp", "campaign", requires: """{ "id": "tac-rules", "version": "^0.1.0" }, { "id": "tac-art", "version": "^0.1.0" }""");
        scratch.Write("tac-camp/campaign.json", """
            [
              {
                "type": "character",
                "id": "marine1",
                "name": "Doomguy",
                "vitals": {
                  "tracks": { "hp": { "current": 100, "max": 100 }, "armor": { "current": 50, "max": 200 } },
                  "conditions": ["tac-rules:heavy_vest"]
                },
                "stats": { "aim": 10 },
                "progression": {
                  "creation": "tac-rules:standard",
                  "levels": [{ "class": "tac-rules:marine", "gain": 100 }],
                  "experience": 0
                },
                "belongings": { "balances": { "gold": 0 }, "equipment": ["tac-rules:rifle"] }
              },
              {
                "type": "timed_action",
                "id": "shoot",
                "name": "Shoot",
                "uses": "rifle",
                "windup_ms": "120",
                "effect_ms": "40",
                "recovery_ms": "100",
                "target": { "shape": "line", "range": 5 },
                "combat_action": "tac-rules:rifle_shot"
              },
              {
                "type": "timed_action",
                "id": "imp_strike",
                "name": "Imp Strike",
                "windup_ms": "600",
                "effect_ms": "40",
                "recovery_ms": "200",
                "cooldown_ms": "2000",
                "interruptible": ["windup"],
                "target": { "shape": "line", "range": 5 },
                "combat_action": "tac-rules:imp_claw"
              },
              {
                "type": "tactical_behavior",
                "id": "imp_ai",
                "name": "Imp AI",
                "start": "fight",
                "states": {
                  "fight": {
                    "do": "chase",
                    "act": "imp_strike"
                  }
                }
              },
              {
                "type": "body",
                "id": "party_body",
                "name": "Marine",
                "faction": "party",
                "step_ms": 300,
                "actions": ["shoot"]
              },
              {
                "type": "body",
                "id": "imp_body",
                "name": "Imp",
                "faction": "demons",
                "step_ms": 400,
                "actions": ["imp_strike"],
                "pain": {
                  "chance": 1.0,
                  "interrupt": true,
                  "condition": "tac-rules:pained",
                  "duration_ms": 300
                }
              },
              {
                "type": "area",
                "id": "arena",
                "name": "E1M1 Bay",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+--+",
                  "|           |",
                  "+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "arena_tactics",
                "area": "arena",
                "bodies": [
                  { "id": "party", "body": "party_body", "party": true },
                  {
                    "id": "imp1",
                    "body": "imp_body",
                    "at": [2, 0],
                    "facing": "west",
                    "behavior": "imp_ai",
                    "members": [{ "id": "m1", "character": "tac-rules:imp", "name": "Imp" }]
                  }
                ]
              },
              {
                "type": "campaign",
                "id": "doom_pipe",
                "name": "Doom Pipeline Test",
                "start": { "area": "arena", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["marine1"]
              }
            ]
            """);
        return campDir;
    }
}
