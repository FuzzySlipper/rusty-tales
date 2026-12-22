using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using Xunit;

namespace RustyTales.Tests;

/// <summary>A defeated tactical body pays its members' monsters' xp to the party members standing, then their loot tables, before its on_defeat.</summary>
public sealed class TacticsSpoilsTests
{
    private const string Scouts = """
        ,
        {
          "type": "loot-table",
          "id": "scout_purse",
          "name": "Scout's purse",
          "currency": "gold",
          "amount": "3",
          "entries": [ { "item": "bow", "count": "1", "weight": 1 } ]
        },
        {
          "type": "character",
          "id": "scout",
          "name": "Scout",
          "vitals": { "tracks": { "hp": "1", "mp": "0" } },
          "stats": { "might": 10, "defense": 10, "move_speed": 3 },
          "combat": {
            "xp": 10,
            "loot_table": "scout_purse",
            "actions": [{ "action": "monster_attack", "name": "Knife", "damage": "1", "range": "1" }]
          }
        }
        """;

    [Fact]
    public void ADefeatedBodyPaysEachMembersXpToThoseStandingAndRollsEachOnesLoot()
    {
        using TempModules scratch = new();
        RealTimeClockTests.WriteFixture(
            scratch.Root,
            campaignExtra: """ "clock": { "mode": "real_time" } """,
            archer: true,
            archerMembers: """[ { "character": "phased-rules:scout", "count": 2 } ]""",
            extraRulesJson: Scouts);
        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "phased-camp"), [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 42UL));
        runner.Begin(DeterministicRandom.Shared);

        // Alden is down, so the scouts' 20 xp goes to the three standing: 6 each.
        runner.State.Party[0].Tracks["hp"].Current = 0;
        decimal cora = runner.State.Party[2].Experience;
        List<PlayFact> facts = [];
        facts.AddRange(runner.Execute("act loose Dax", DeterministicRandom.Shared));
        facts.AddRange(runner.Execute("act loose Cora", DeterministicRandom.Shared));
        facts.AddRange(runner.Execute("wait 2s", DeterministicRandom.Shared));

        Assert.Equal(2, facts.OfType<MemberDownFact>().Count(fact => fact.Body == "skel_archer"));
        int defeated = facts.FindIndex(fact => fact is BodyDefeatedFact);
        Assert.True(defeated >= 0);
        ExperienceFact xp = Assert.IsType<ExperienceFact>(facts[defeated + 1]);
        Assert.Equal([("Bryn", 6m), ("Cora", 6m), ("Dax", 6m)], xp.Shares.Select(share => (share.Who, share.Amount)).ToArray());
        Assert.Equal(cora + 6, runner.State.Party[2].Experience);

        // Each scout's purse is rolled: 3 gold and a bow apiece.
        TreasureFact treasure = Assert.IsType<TreasureFact>(facts[defeated + 2]);
        Assert.Equal(6, treasure.Amount);
        Assert.Equal(2, treasure.Items.Count);
    }
}
