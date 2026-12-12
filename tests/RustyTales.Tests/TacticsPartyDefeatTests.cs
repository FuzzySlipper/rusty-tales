using RustyTales.Core.Campaigns;
using RustyTales.Core.Combat;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using Xunit;

namespace RustyTales.Tests;

/// <summary>A tactical hit marks a party member down by the combat's defeated rule, and a party all down is defeated as any fight's is.</summary>
public sealed class TacticsPartyDefeatTests
{
    internal static CampaignRunner Start(string root, string? campaignExtra, Sdk.DomainRegistry? domains = null, string mode = "real_time")
    {
        string clock = $$""" "clock": { "mode": "{{mode}}" } """;
        RealTimeClockTests.WriteFixture(root, campaignExtra: campaignExtra is null ? clock : clock.TrimEnd() + ", " + campaignExtra, archer: true);
        ModuleSet set = domains is null
            ? ModuleLoader.Load(Path.Combine(root, "phased-camp"), [root])
            : ModuleLoader.Load(Path.Combine(root, "phased-camp"), [root], domains: domains);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 42UL);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Each of the archer's bolts (4 damage) leaves the member it strikes at 0 hit points.
        foreach (Character member in runner.State.Party)
        {
            member.Tracks["hp"].Current = 4;
        }

        return runner;
    }

    [Fact]
    public void EachHitDownsTheMemberItStrikesAndTheNextBoltPassesThem()
    {
        using TempModules scratch = new();
        CampaignRunner runner = Start(scratch.Root, campaignExtra: null);

        List<PlayFact> facts = [.. runner.Execute("wait 1s", DeterministicRandom.Shared)];
        // The bolt lands at 860 ms on the first member standing; the next, 1200 ms later, on the next.
        MemberDownFact first = Assert.Single(facts.OfType<MemberDownFact>());
        Assert.Equal(860, first.AtMs);
        Assert.Equal("Alden", first.Name);
        Assert.True(DefeatedRule.Holds(runner.Rules, runner.State.Party[0]));
        Assert.False(DefeatedRule.Holds(runner.Rules, runner.State.Party[1]));
        Assert.False(runner.State.Ended);

        facts.AddRange(runner.Execute("wait 1200ms", DeterministicRandom.Shared));
        Assert.Equal(["Alden", "Bryn"], facts.OfType<MemberDownFact>().Select(fact => fact.Name).ToArray());
    }

    [Fact]
    public void AMemberDownInTheAreaStandsAgainWhenHealedOutsideIt()
    {
        using TempModules scratch = new();
        CampaignRunner runner = Start(scratch.Root, campaignExtra: null);
        List<PlayFact> facts = [.. runner.Execute("wait 1s", DeterministicRandom.Shared)];
        Assert.Equal("Alden", Assert.Single(facts.OfType<MemberDownFact>()).Name);

        // A potion or a rest outside the tactical world raises Alden's hit points; nothing else
        // marks him down, so he is back in the fight, and the next bolt strikes him again.
        Character alden = runner.State.Party[0];
        alden.Tracks["hp"].Current = 4;
        Assert.False(DefeatedRule.Holds(runner.Rules, alden));
        List<PlayFact> after = runner.Execute("wait 1200ms", DeterministicRandom.Shared);
        Assert.Equal("Alden", Assert.Single(after.OfType<MemberDownFact>()).Name);
    }

    [Theory]
    [InlineData("real_time")]
    [InlineData("stepped")]
    public void APartyAllDownEndsTheGameWithoutAWipePolicy(string mode)
    {
        using TempModules scratch = new();
        CampaignRunner runner = Start(scratch.Root, campaignExtra: null, mode: mode);

        List<PlayFact> facts = [.. runner.Execute("wait 20s", DeterministicRandom.Shared)];
        Assert.Equal(["Alden", "Bryn", "Cora", "Dax"], facts.OfType<MemberDownFact>().Select(fact => fact.Name).ToArray());
        Assert.True(runner.State.Ended);
        Assert.Equal("The party has fallen.", Assert.Single(facts.OfType<EndedFact>()).Text);

        // Nothing in the area acts once the game is over.
        Assert.Empty(facts.SkipWhile(fact => fact is not EndedFact).Skip(1));
    }

    [Theory]
    [InlineData("real_time")]
    [InlineData("stepped")]
    public void APartyAllDownIsStrandedByTheCampaignsWipePolicy(string mode)
    {
        using TempModules scratch = new();
        CampaignRunner runner = Start(scratch.Root, campaignExtra: """ "wipe": { "area": "sewer", "entry": "start", "text": "The sewer keeps them." } """, mode: mode);

        List<PlayFact> facts = [.. runner.Execute("wait 20s", DeterministicRandom.Shared)];
        Assert.Equal(4, facts.OfType<MemberDownFact>().Count());
        StrandedFact stranded = Assert.Single(facts.OfType<StrandedFact>());
        Assert.Equal(["Alden", "Bryn", "Cora", "Dax"], stranded.Names.ToArray());
        Assert.Contains(facts, fact => fact is TextFact { Text: "The sewer keeps them." });
        Assert.False(runner.State.Ended);
        Assert.Empty(runner.State.Party);
        Assert.Equal(4, runner.State.Stranded.Count);
    }
}
