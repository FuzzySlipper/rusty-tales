using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// A creature's durable combat state keeps a condition's clock-millisecond
/// timer through a save, and the combatants domain's clock step ends the
/// condition when the fixed-step game clock reaches it (#11539).
/// </summary>
public sealed class DurableCombatantStateTests
{
    [Fact]
    public void APartyMembersCastsLeftSurviveTheCharacterFileAndTheSaveAndDefeatIsNotStored()
    {
        using TempModules scratch = new();
        CampaignTests.WriteParty(scratch, Rules.ClassicPath);
        ModuleSet set = ModuleLoader.Load(CampaignTests.SampleCrypt, []);
        List<ModuleDiagnostic> problems = [];
        List<Character> party = new[] { "ada.json", "brom.json" }.Select(file => CharacterFile.Read(Path.Combine(scratch.Root, file), set, problems)!).ToList();
        Assert.Empty(problems);
        Definition spell = set.Rules!.OfType(DefinitionTypes.Spell).First();
        party[0].Durable.CastsLeft[spell] = 2;

        string written = CharacterFile.ToJson(party[0]);
        Assert.Contains("\"casts_left\"", written, StringComparison.Ordinal);
        Assert.DoesNotContain("\"defeated\"", written, StringComparison.Ordinal);
        using (System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(written))
        {
            Character reread = CharacterFile.Read(document.RootElement, "ada.json", "$", set, problems)!;
            Assert.Empty(problems);
            Assert.Equal(2, reread.Durable.CastsLeft[spell]);
        }

        // A party member is out of the fight by the combat's defeated rule, read from its tracks;
        // a character file has no flag for it.
        using (System.Text.Json.JsonDocument flagged = System.Text.Json.JsonDocument.Parse(written.Replace("\"casts_left\"", "\"defeated\": true, \"casts_left\"", StringComparison.Ordinal)))
        {
            List<ModuleDiagnostic> refused = [];
            CharacterFile.Read(flagged.RootElement, "ada.json", "$", set, refused);
            Assert.Contains(refused, problem => problem.JsonPath == "$.defeated" && problem.Message.Contains("is not a character field", StringComparison.Ordinal));
        }

        CampaignState state = CampaignRunner.NewState(set.Rules, set.Rules.OfType(DefinitionTypes.Campaign).Single(), party, 3);
        CampaignState restored = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(state, set)), "game.json", set, problems)!;
        Assert.Empty(problems);
        Assert.Equal(2, restored.Party[0].Durable.CastsLeft[spell]);
    }

    [Fact]
    public void AClockTimedConditionSurvivesASaveAndEndsWhenTheClockReachesIt()
    {
        using TempModules modules = new();
        string campaign = DomainContractTests.WriteBeacons(modules, """
            [
              { "type": "beacon", "id": "hill", "name": "Hill" },
              { "type": "condition", "id": "warded", "name": "Warded", "modifiers": [] }
            ]
            """, """{ "mode": "real_time", "step_ms": 20 }""");
        ModuleSet set = ModuleLoader.Load(campaign, [], domains: DomainContractTests.Domains);
        Assert.True(set.Diagnostics.Count == 0, string.Join("\n", set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition tale = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, tale, CampaignRunner.StartingParty(rules, tale)!, seed: 3));
        runner.Begin(DeterministicRandom.Shared);
        Definition warded = rules.Find(DefinitionTypes.Condition, "tale:warded", out _)!;
        Character keeper = runner.State.Party[0];
        keeper.ActiveConditions.Apply(warded, RustyTales.Core.Conditions.ConditionExpiry.GameMs(500));

        runner.Advance(300, DeterministicRandom.Shared);
        Assert.Contains(warded, keeper.Conditions);
        string saved = SaveFile.ToJson(runner.State, set);
        Assert.Contains("\"condition_expiry_ms\"", saved, StringComparison.Ordinal);

        List<ModuleDiagnostic> problems = [];
        CampaignState loaded = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "warded.json", set, problems)!;
        Assert.Empty(problems);
        Assert.True(loaded.Party[0].ActiveConditions.TryGetExpiryMs(warded, out long loadedMs));
        Assert.Equal(500, loadedMs);
        CampaignRunner resumed = new(rules, loaded);

        List<PlayFact> early = resumed.Advance(180, DeterministicRandom.Shared);
        Assert.Contains(warded, loaded.Party[0].Conditions);
        Assert.DoesNotContain(early, fact => fact is SceneConditionFact);

        List<PlayFact> reached = resumed.Advance(20, DeterministicRandom.Shared);
        Assert.DoesNotContain(warded, loaded.Party[0].Conditions);
        Assert.False(loaded.Party[0].ActiveConditions.TryGetExpiryMs(warded, out _));
        SceneConditionFact ended = Assert.Single(reached.OfType<SceneConditionFact>());
        Assert.False(ended.Applied);
        Assert.Equal("Warded", ended.Condition);
    }

    [Fact]
    public void ConditionSetEnforcesSingleExpiryUnitAndExclusiveSlotReplacement()
    {
        using TempModules modules = new();
        string campaign = DomainContractTests.WriteBeacons(modules, """
            [
              { "type": "beacon", "id": "hill", "name": "Hill" },
              { "type": "condition", "id": "burning", "name": "Burning", "slot": "thermal", "modifiers": [] },
              { "type": "condition", "id": "soaked", "name": "Soaked", "slot": "thermal", "modifiers": [] },
              { "type": "condition", "id": "blessed", "name": "Blessed", "modifiers": [] }
            ]
            """, """{ "mode": "real_time", "step_ms": 20 }""");
        ModuleSet set = ModuleLoader.Load(campaign, [], domains: DomainContractTests.Domains);
        Assert.True(set.Diagnostics.Count == 0, string.Join("\n", set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition burning = rules.Find(DefinitionTypes.Condition, "tale:burning", out _)!;
        Definition soaked = rules.Find(DefinitionTypes.Condition, "tale:soaked", out _)!;
        Definition blessed = rules.Find(DefinitionTypes.Condition, "tale:blessed", out _)!;

        RustyTales.Core.Combat.DurableCombatantState durable = new();
        durable.ActiveConditions.Apply(burning, RustyTales.Core.Conditions.ConditionExpiry.GameMs(500));
        durable.ActiveConditions.Apply(blessed, RustyTales.Core.Conditions.ConditionExpiry.Steps(4));
        Assert.Equal([burning, blessed], durable.Conditions);

        // Applying soaked in the same "thermal" slot replaces burning while leaving unslotted blessed intact.
        List<RustyTales.Core.Conditions.ActiveCondition> evicted = durable.ActiveConditions.Apply(soaked, RustyTales.Core.Conditions.ConditionExpiry.Days(1));
        Assert.Single(evicted);
        Assert.Equal(burning, evicted[0].Condition);
        Assert.Equal([blessed, soaked], durable.Conditions);

        // Rejects saves that specify two different expiry units on the same condition instance.
        using System.Text.Json.JsonDocument badJson = System.Text.Json.JsonDocument.Parse("""
            {
              "tracks": { "tale:hp": { "current": 10, "max": 10 } },
              "conditions": ["tale:blessed"],
              "condition_expiry_steps": { "tale:blessed": 4 },
              "condition_expiry_ms": { "tale:blessed": 500 }
            }
            """);
        List<string> errors = [];
        RustyTales.Core.Combat.DurableCombatantState.Read(badJson.RootElement, "$", rules, (path, msg) => errors.Add($"{path}: {msg}"));
        Assert.Contains(errors, e => e.Contains("at most one expiry unit", StringComparison.Ordinal));
    }
}
