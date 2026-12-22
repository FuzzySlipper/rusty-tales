using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using Xunit;

namespace RustyTales.Tests;

/// <summary>A tactical area's bodies are listed by look and described by inspect, as area actors are in a turn-based area.</summary>
public sealed class TacticsSightTests
{
    private static CampaignRunner Start(string root, string? members)
    {
        RealTimeClockTests.WriteFixture(root, campaignExtra: """ "clock": { "mode": "real_time" } """, archer: true, archerMembers: members);
        ModuleSet set = ModuleLoader.Load(Path.Combine(root, "phased-camp"), [root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 42UL));
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    [Fact]
    public void LookListsTheBodiesInSightAndInspectNamesACellsBodyWithItsMembers()
    {
        using TempModules scratch = new();
        CampaignRunner runner = Start(scratch.Root, members: null);

        LookFact look = Assert.Single(runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.Contains("Bodies: Skeleton Archer [skel_archer] (dead, east, 3) (use act <action> [actor] at <body>)", look.Sides);

        // Begin() opens the tactical area right away, so the archer is already placed and mustered before the first clock tick.
        TextFact initial = Assert.Single(runner.Execute("inspect 3 0", DeterministicRandom.Shared).OfType<TextFact>());
        Assert.Equal("[3, 0] (3 tiles east, 1 occupant): Skeleton Archer [skel_archer] (tactical body, dead; hp 12/12, mp 0/0).", initial.Text);

        runner.Execute("wait 20ms", DeterministicRandom.Shared);
        TextFact cell = Assert.Single(runner.Execute("inspect 3 0", DeterministicRandom.Shared).OfType<TextFact>());
        Assert.Equal("[3, 0] (3 tiles east, 1 occupant): Skeleton Archer [skel_archer] (tactical body, dead; hp 12/12, mp 0/0).", cell.Text);
        Assert.Contains("Bodies: Skeleton Archer [skel_archer] (dead, east, 3) (use act <action> [actor] at <body>)", Assert.Single(runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>()).Sides);
    }

    [Fact]
    public void AGroupShowsHowManyStandAndInspectNamesEachMember()
    {
        using TempModules scratch = new();
        CampaignRunner runner = Start(scratch.Root, members: """[ { "character": "phased-rules:archer", "count": 2 } ]""");
        runner.Execute("wait 20ms", DeterministicRandom.Shared);
        runner.State.Member(Archers(runner), "skel_archer.1").Tracks["hp"].Current = 0;

        LookFact look = Assert.Single(runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.Contains(look.Sides, side => side.StartsWith("Bodies: Skeleton Archer [skel_archer] (dead, east, 3)", StringComparison.Ordinal));

        TextFact cell = Assert.Single(runner.Execute("inspect 3 0", DeterministicRandom.Shared).OfType<TextFact>());
        Assert.Equal("[3, 0] (3 tiles east, 1 occupant): Skeleton Archer [skel_archer] (tactical body, dead; Skeleton Archer 1 hp 0/12, mp 0/0, down; Skeleton Archer 2 hp 12/12, mp 0/0).", cell.Text);
    }

    private static RustyTales.Core.Domains.Tactics.TacticalBody Archers(CampaignRunner runner) =>
        RustyTales.Core.Domains.Tactics.TacticsDomain.StateOf(runner.State.Domains).Areas[runner.State.Area.QualifiedId]["skel_archer"];
}
