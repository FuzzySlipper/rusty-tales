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

/// <summary>A condition's clock-millisecond timer: authored as an apply_condition's duration_ms, it ends when the game clock reaches it, for a tactical body's member and a party member alike, through a save.</summary>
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
        BodyMember archer = Member(runner.State);
        archer.State.ActiveConditions.Apply(dazed, RustyTales.Core.Conditions.ConditionExpiry.GameMs(500));

        List<ModuleDiagnostic> problems = [];
        CampaignState loaded = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "mid.json", set, problems)!;
        Assert.Empty(problems);
        CampaignRunner resumed = new(rules, loaded);
        Assert.True(Member(loaded).State.ActiveConditions.TryGetExpiryMs(dazed, out long loadedDazeMs));
        Assert.Equal(500, loadedDazeMs);

        Assert.Empty(resumed.Execute("wait 460ms", DeterministicRandom.Shared).OfType<MemberConditionEndedFact>());
        Assert.Contains(dazed, Member(loaded).State.Conditions);

        MemberConditionEndedFact ended = Assert.Single(resumed.Execute("wait 40ms", DeterministicRandom.Shared).OfType<MemberConditionEndedFact>());
        Assert.Equal("Skeleton Archer is no longer Dazed at 500 ms.", ended.Describe());
        Assert.DoesNotContain(dazed, Member(loaded).State.Conditions);
        Assert.False(Member(loaded).State.ActiveConditions.TryGetExpiryMs(dazed, out _));
    }

    [Fact]
    public void AHitsDurationMsDazesTheMemberItStrikesUntilTheClockReachesIt()
    {
        using TempModules scratch = new();
        CampaignRunner runner = DazingFixture(scratch, out RuleSet rules);
        Definition dazed = rules.Find(DefinitionTypes.Condition, "phased-rules:dazed", out _)!;

        // Dax's arrow strikes the archer and dazes it for 600 ms from the hit.
        List<PlayFact> facts = runner.Execute("act loose Dax", DeterministicRandom.Shared);
        facts.AddRange(runner.Execute("wait 800ms", DeterministicRandom.Shared));
        BodyHitFact hit = Assert.Single(facts.OfType<BodyHitFact>(), fact => fact.Struck == "skel_archer");
        Assert.Contains(dazed, Member(runner.State).State.Conditions);
        Assert.True(Member(runner.State).State.ActiveConditions.TryGetExpiryMs(dazed, out long hitDazeMs));
        Assert.Equal(hit.AtMs + 600, hitDazeMs);

        long until = hit.AtMs + 600 - runner.State.Clock.ElapsedMs;
        List<PlayFact> later = runner.Execute($"wait {until}ms", DeterministicRandom.Shared);
        MemberConditionEndedFact ended = Assert.Single(later.OfType<MemberConditionEndedFact>());
        Assert.Equal(hit.AtMs + 600, ended.AtMs);
        Assert.DoesNotContain(dazed, Member(runner.State).State.Conditions);
    }

    [Fact]
    public void ABoltsDurationMsDazesThePartyMemberItStrikesUntilTheClockReachesIt()
    {
        using TempModules scratch = new();
        CampaignRunner runner = DazingFixture(scratch, out RuleSet rules);
        Definition dazed = rules.Find(DefinitionTypes.Condition, "phased-rules:dazed", out _)!;

        // The archer's bolt lands on Alden at 860 ms and dazes him for 400 ms.
        runner.Execute("wait 900ms", DeterministicRandom.Shared);
        RustyTales.Core.Characters.Character alden = runner.State.Party[0];
        Assert.Contains(dazed, alden.Conditions);
        Assert.True(alden.ActiveConditions.TryGetExpiryMs(dazed, out long aldenDazeMs));
        Assert.Equal(1260, aldenDazeMs);

        runner.Execute("wait 340ms", DeterministicRandom.Shared);
        Assert.Contains(dazed, alden.Conditions);
        runner.Execute("wait 40ms", DeterministicRandom.Shared);
        Assert.DoesNotContain(dazed, alden.Conditions);
        Assert.False(alden.ActiveConditions.TryGetExpiryMs(dazed, out _));
    }

    [Fact]
    public void ATurnBasedActionsDurationMsIsRefused()
    {
        using TempModules scratch = new();
        RealTimeClockTests.WriteFixture(
            scratch.Root,
            campaignExtra: """ "clock": { "mode": "real_time" } """,
            archer: true,
            extraRulesJson: """
                , { "type": "condition", "id": "dazed", "name": "Dazed", "modifiers": [] },
                { "type": "action", "id": "daze", "name": "Daze", "target": "enemy", "cost": { "action": 1 }, "always": [ { "op": "apply_condition", "condition": "dazed", "duration_ms": "500" } ] }
                """);
        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "phased-camp"), [scratch.Root]);
        ModuleDiagnostic refused = Assert.Single(set.Diagnostics, diagnostic => diagnostic.Rule == "action.duration-ms");
        Assert.EndsWith(".always[0].duration_ms", refused.JsonPath, StringComparison.Ordinal);
    }

    /// <summary>The clock fixture with the party's arrow dazing for 600 ms and the archer's bolt for 400 ms.</summary>
    private static CampaignRunner DazingFixture(TempModules scratch, out RuleSet rules)
    {
        RealTimeClockTests.WriteFixture(
            scratch.Root,
            campaignExtra: """ "clock": { "mode": "real_time" } """,
            archer: true,
            extraRulesJson: """, { "type": "condition", "id": "dazed", "name": "Dazed", "modifiers": [] }""");
        string rulesFile = Path.Combine(scratch.Root, "phased-rules", "rules.json");
        string text = File.ReadAllText(rulesFile);
        foreach ((string from, string to) in new[]
        {
            ("""{ "op": "damage", "amount": "5", "track": "hp" } ]""", """{ "op": "damage", "amount": "1", "track": "hp" }, { "op": "apply_condition", "condition": "dazed", "duration_ms": "600" } ]"""),
            ("""{ "op": "damage", "amount": "4", "track": "hp" } ]""", """{ "op": "damage", "amount": "1", "track": "hp" }, { "op": "apply_condition", "condition": "dazed", "duration_ms": "400" } ]"""),
        })
        {
            Assert.Contains(from, text, StringComparison.Ordinal);
            text = text.Replace(from, to, StringComparison.Ordinal);
        }

        File.WriteAllText(rulesFile, text);
        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "phased-camp"), [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 42UL));
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static BodyMember Member(CampaignState state) =>
        TacticsDomain.StateOf(state.Domains).Areas[state.Area.QualifiedId]["skel_archer"].Members["skel_archer"];
}
