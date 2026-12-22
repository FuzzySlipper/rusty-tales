using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Damage from a burning object lands when each pulse was due, whether the time passes in
/// clock steps or in one jump (#12087): a stove deals 2 every 3 seconds to a dummy with 10
/// health, which dies at 15 seconds and leaves a corpse for 50 seconds.
/// </summary>
public sealed class ClockJumpDeathTests
{
    [Theory]
    [InlineData(false, "wait 60s")]
    [InlineData(false, "wait 1m")]
    [InlineData(true, "wait 1m")]
    [InlineData(false, "wait 3s", "wait 1m")]
    [InlineData(true, "wait 3s", "wait 1m")]
    public void ADeathDuringAWaitIsTimedWhenItHappened(bool saveBeforeLast, params string[] waits)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        List<PlayFact> facts = [];
        for (int i = 0; i < waits.Length; i++)
        {
            if (saveBeforeLast && i == waits.Length - 1)
            {
                runner = Reload(set, runner);
            }

            facts.AddRange(runner.Execute(waits[i], DeterministicRandom.Shared));
        }

        Assert.Equal(15_000, Assert.Single(facts.OfType<MemberDownFact>()).AtMs);
        Assert.Equal(15_000, Assert.Single(facts.OfType<BodyDefeatedFact>()).AtMs);
        TacticsState tactics = runner.State.Domains.Get(TacticsDomain.Section);
        Assert.Equal(65_000, Assert.Single(tactics.Corpses).ExpiresAtMs);

        runner.Execute("wait 6s", DeterministicRandom.Shared);
        Assert.Empty(tactics.Corpses);
    }

    /// <summary>With a calendar at half speed, 30 game seconds take 60 seconds of clock time, so the fifth pulse is due at 30 seconds.</summary>
    [Theory]
    [InlineData(false, "wait 60s")]
    [InlineData(false, "wait 0.5m")]
    [InlineData(true, "wait 0.5m")]
    [InlineData(false, "wait 6s", "wait 0.5m")]
    [InlineData(true, "wait 6s", "wait 0.5m")]
    public void ASlowCalendarTimesTheDeathTheSameInStepsAndInAJump(bool saveBeforeLast, params string[] waits)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, calendar: """{ "type": "calendar", "id": "slow", "time_scale": 0.5 },""");
        List<PlayFact> facts = [];
        for (int i = 0; i < waits.Length; i++)
        {
            if (saveBeforeLast && i == waits.Length - 1)
            {
                runner = Reload(set, runner);
            }

            facts.AddRange(runner.Execute(waits[i], DeterministicRandom.Shared));
        }

        Assert.Equal(30_000, Assert.Single(facts.OfType<MemberDownFact>()).AtMs);
        Assert.Equal(30_000, Assert.Single(facts.OfType<BodyDefeatedFact>()).AtMs);
        Assert.Equal(80_000, Assert.Single(runner.State.Domains.Get(TacticsDomain.Section).Corpses).ExpiresAtMs);
    }

    /// <summary>A pulse due inside a step is timed there, but what happens after it, at the end of the step, is not.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DamageAfterAnOffStepPulseIsTimedAtThePresent(bool reload)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, every: "\"every_ms\": 3100");
        runner.Execute("wait 3500ms", DeterministicRandom.Shared);
        if (reload)
        {
            runner = Reload(set, runner);
        }

        (string area, SortedDictionary<string, TacticalBody> bodies) = Assert.Single(runner.State.Domains.Get(TacticsDomain.Section).Areas);
        string dummy = $"bodymember:{area}@dummy:{Assert.Single(bodies["dummy"].Members).Key}";
        List<PlayFact> facts = SystemicDomain.DeliverStimulusDebug(runner, "heat", 50m, dummy, DeterministicRandom.Shared);

        Assert.Equal(3_500, Assert.Single(facts.OfType<MemberDownFact>()).AtMs);
        Assert.Equal(3_500, Assert.Single(facts.OfType<BodyDefeatedFact>()).AtMs);
        Assert.Equal(53_500, Assert.Single(runner.State.Domains.Get(TacticsDomain.Section).Corpses).ExpiresAtMs);
    }

    private static CampaignRunner Reload(ModuleSet set, CampaignRunner runner)
    {
        List<ModuleDiagnostic> problems = [];
        CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "game.json", set, problems);
        Assert.True(state is not null && problems.Count == 0, string.Join(Environment.NewLine, problems));
        return new CampaignRunner(set.Rules!, state!);
    }

    private static (ModuleSet Set, CampaignRunner Runner) Start(TempModules scratch, string calendar = "", string every = "\"every_seconds\": 3")
    {
        scratch.Module("jr-art", "assets");
        scratch.Module("jr-rules", "ruleset");
        scratch.Module("jr-camp", "campaign", requires: TempModules.Require("jr-rules", "^0.1.0") + ", " + TempModules.Require("jr-art", "^0.1.0"));
        scratch.Write("jr-rules/rules.json", """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Health", "min": "0", "from_levels": true },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "hero", "name": "Hero", "levels": [{ "xp": 0, "hp": "20" }], "actions": [] },
              { "type": "character-creation", "id": "start", "name": "Start", "default": true, "attributes": ["might"], "attribute_roll": "10" },
              { "type": "stimulus", "id": "heat", "name": "Heat", "default_track": "hp" },
              { "type": "condition", "id": "hot", "name": "Hot", EVERY, "emit": [{ "stimulus": "heat", "amount": 2, "to": "adjacent" }] },
              { "type": "action", "id": "poke", "name": "Poke", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "track": "hp", "amount": "1" }] },
              {
                "type": "combat", "id": "fight", "name": "Fight", "round_seconds": 3, "track": "hp", "defeated": "self.hp <= 0",
                "initiative": "1d10", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "budget": [{ "id": "action", "per_turn": 1 }]
              },
              { "type": "monster", "id": "dummy", "name": "Dummy", "xp": 0, "stats": { "might": 10 }, "tracks": { "hp": "10" }, "actions": [{ "action": "poke", "name": "Poke" }] },
              { "type": "body", "id": "hero_body", "name": "Hero", "faction": "party", "step_ms": 500, "turn_ms": 250, "actions": [] },
              { "type": "body", "id": "dummy_body", "name": "Dummy", "faction": "dummies", "step_ms": 500, "turn_ms": 250, "actions": [] }
            ]
            """.Replace("EVERY", every, StringComparison.Ordinal));
        scratch.Write("jr-camp/camp.json", """
            [
              CALENDAR
              {
                "type": "npc", "id": "hero",
                "character": {
                  "name": "Hero", "creation": "jr-rules:start", "race": "jr-rules:human", "levels": [{ "class": "jr-rules:hero", "gain": 20 }],
                  "experience": 0, "attributes": { "might": 10 }, "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": {}, "equipment": [], "pack": [], "spells": [], "conditions": []
                }
              },
              {
                "type": "campaign", "id": "camp", "name": "Jump", "clock": { "mode": "stepped", "step_ms": 500 },
                "start": { "area": "room", "entry": "start" }, "party": { "min": 1, "max": 1 }, "starting_party": ["hero"]
              },
              {
                "type": "area", "id": "room", "name": "Room", "clock": { "mode": "stepped" },
                "map": [
                  "+--+--+--+--+--+",
                  "|              |",
                  "+  +  +  +  +  +",
                  "|              |",
                  "+  +  +  +  +  +",
                  "|              |",
                  "+--+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "objects": [{ "id": "stove", "name": "Stove", "at": [2, 2], "tags": ["stove"], "conditions": ["jr-rules:hot"] }]
              },
              {
                "type": "tactics", "id": "room_tactics", "area": "room", "corpse_ttl_ms": 50000, "factions": { "party": {}, "dummies": {} },
                "bodies": [
                  { "id": "party", "body": "jr-rules:hero_body", "party": true },
                  { "id": "dummy", "body": "jr-rules:dummy_body", "name": "Dummy", "at": [3, 2], "facing": "south", "members": [{ "monster": "jr-rules:dummy" }] }
                ]
              }
            ]
            """.Replace("CALENDAR", calendar, StringComparison.Ordinal));
        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "jr-camp"), [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }
}
