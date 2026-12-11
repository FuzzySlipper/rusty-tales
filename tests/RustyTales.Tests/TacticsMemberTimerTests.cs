using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using Xunit;

namespace RustyTales.Tests;

/// <summary>A tactical body's member's condition ends when the game clock reaches its clock-millisecond timer, through a save.</summary>
public sealed class TacticsMemberTimerTests
{
    [Fact]
    public void AMembersMillisecondTimerEndsItsConditionOnTheClockThroughASave()
    {
        using TempModules scratch = new();
        RealTimeClockTests.WriteFixture(
            scratch.Root,
            campaignExtra: """ "clock": { "mode": "real_time" } """,
            archer: true,
            extraRulesJson: """, { "type": "condition", "id": "dazed", "name": "Dazed", "modifiers": [] }""");
        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "phased-camp"), [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 42UL));
        runner.Begin(DeterministicRandom.Shared);
        runner.Execute("wait 20ms", DeterministicRandom.Shared);

        // The archer is dazed until 500 ms of game time.
        Definition dazed = rules.Find(DefinitionTypes.Condition, "phased-rules:dazed", out _)!;
        ActorCombatantMember archer = Member(runner.State);
        archer.State.Conditions.Add(dazed);
        archer.State.ConditionExpiryMs[dazed] = 500;

        List<ModuleDiagnostic> problems = [];
        CampaignState loaded = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "mid.json", set, problems)!;
        Assert.Empty(problems);
        CampaignRunner resumed = new(rules, loaded);
        Assert.Equal(500, Member(loaded).State.ConditionExpiryMs[dazed]);

        Assert.Empty(resumed.Execute("wait 460ms", DeterministicRandom.Shared).OfType<MemberConditionEndedFact>());
        Assert.Contains(dazed, Member(loaded).State.Conditions);

        MemberConditionEndedFact ended = Assert.Single(resumed.Execute("wait 40ms", DeterministicRandom.Shared).OfType<MemberConditionEndedFact>());
        Assert.Equal("Skeleton Archer is no longer Dazed at 500 ms.", ended.Describe());
        Assert.DoesNotContain(dazed, Member(loaded).State.Conditions);
        Assert.Empty(Member(loaded).State.ConditionExpiryMs);
    }

    private static ActorCombatantMember Member(CampaignState state) =>
        TacticsDomain.StateOf(state.Domains).Areas[state.Area.QualifiedId]["skel_archer"].Members["skel_archer"];
}
