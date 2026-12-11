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
        keeper.Conditions.Add(warded);
        keeper.Durable.ConditionExpiryMs[warded] = 500;

        runner.Advance(300, DeterministicRandom.Shared);
        Assert.Contains(warded, keeper.Conditions);
        string saved = SaveFile.ToJson(runner.State, set);
        Assert.Contains("\"condition_expiry_ms\"", saved, StringComparison.Ordinal);

        List<ModuleDiagnostic> problems = [];
        CampaignState loaded = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "warded.json", set, problems)!;
        Assert.Empty(problems);
        Assert.Equal(500, loaded.Party[0].Durable.ConditionExpiryMs[warded]);
        CampaignRunner resumed = new(rules, loaded);

        List<PlayFact> early = resumed.Advance(180, DeterministicRandom.Shared);
        Assert.Contains(warded, loaded.Party[0].Conditions);
        Assert.DoesNotContain(early, fact => fact is SceneConditionFact);

        List<PlayFact> reached = resumed.Advance(20, DeterministicRandom.Shared);
        Assert.DoesNotContain(warded, loaded.Party[0].Conditions);
        Assert.Empty(loaded.Party[0].Durable.ConditionExpiryMs);
        SceneConditionFact ended = Assert.Single(reached.OfType<SceneConditionFact>());
        Assert.False(ended.Applied);
        Assert.Equal("Warded", ended.Condition);
    }
}
