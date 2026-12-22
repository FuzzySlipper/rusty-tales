using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// A party member's conditions keep their values and timers through an encounter fight,
/// whether or not the game is saved during it (#12063, #12086).
/// </summary>
public sealed class FightConditionTimingTests
{
    [Fact]
    public void ASaveDuringAFightKeepsEveryTimerValueAndNextEmission()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner straight) = Start(scratch);
        ConditionSet held = straight.State.Party[0].ActiveConditions;
        held.Apply(Condition(set, "by_steps"), ConditionExpiry.Steps(50));
        held.Apply(Condition(set, "by_days"), ConditionExpiry.Days(2.5m));
        held.Apply(Condition(set, "by_clock"), ConditionExpiry.GameMs(90_000));
        held.Apply(Condition(set, "by_game_time"), ConditionExpiry.SystemicGameMs(120_000), nextEmitGameMs: 30_000);
        held.Apply(Condition(set, "lasting"), values: new Dictionary<string, decimal> { ["amount"] = 7 });
        StartFight(set, straight);

        CampaignRunner reloaded = Reload(set, straight);
        Win(straight);
        Win(reloaded);

        ConditionSet after = straight.State.Party[0].ActiveConditions;
        Assert.Equal(ConditionExpiry.Steps(50), after.Find(Condition(set, "by_steps"))!.Expiry);
        Assert.Equal(ConditionExpiry.Days(2.5m), after.Find(Condition(set, "by_days"))!.Expiry);
        Assert.Equal(ConditionExpiry.GameMs(90_000), after.Find(Condition(set, "by_clock"))!.Expiry);
        Assert.Equal(ConditionExpiry.SystemicGameMs(120_000), after.Find(Condition(set, "by_game_time"))!.Expiry);
        Assert.Equal(30_000, after.Find(Condition(set, "by_game_time"))!.NextEmitGameMs);
        Assert.Equal(7, after.Find(Condition(set, "lasting"))!.Values["amount"]);
        Assert.Equal(after.Entries, reloaded.State.Party[0].ActiveConditions.Entries);
    }

    [Fact]
    public void RoundsLeftWhenAFightEndsRunOutOnTheGameClock()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        StartFight(set, runner);
        Win(runner);

        // The winning blow gives its user 20 rounds of haste. At 6 seconds a round that is
        // two minutes, and a step in a turn-based area takes one.
        Definition haste = Condition(set, "haste");
        ActiveCondition left = runner.State.Party[0].ActiveConditions.Find(haste)!;
        Assert.Equal(3, left.Values["amount"]);
        Assert.Equal(ConditionExpiry.SystemicGameMs(120_000), left.Expiry);

        runner = Reload(set, runner);
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.NotNull(runner.State.Party[0].ActiveConditions.Find(haste));
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Null(runner.State.Party[0].ActiveConditions.Find(haste));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStepAfterARestStillTakesAMinute(bool saveBetween)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        runner.Execute("wait 8h", DeterministicRandom.Shared);
        long rested = runner.State.Time.GameMs;
        Assert.Equal(8 * 3_600_000L, rested);
        Definition timed = Condition(set, "by_game_time");
        runner.State.Party[0].ActiveConditions.Apply(timed, ConditionExpiry.SystemicGameMs(rested + 120_000));
        if (saveBetween)
        {
            runner = Reload(set, runner);
        }
        else
        {
            SystemicDomain.RebuildIndex(runner);
        }

        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal(rested + 60_000, runner.State.Time.GameMs);
        Assert.NotNull(runner.State.Party[0].ActiveConditions.Find(timed));
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal(rested + 120_000, runner.State.Time.GameMs);
        Assert.Null(runner.State.Party[0].ActiveConditions.Find(timed));
    }

    [Theory]
    [InlineData("")]
    [InlineData("""{ "type": "calendar", "id": "slow", "time_scale": 0.5 },""")]
    [InlineData("""{ "type": "calendar", "id": "fast", "time_scale": 60 },""")]
    public void ASystemicTimerSetAfterARestRunsOutOnGameTime(string calendar)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, calendar);
        runner.Execute("wait 8h", DeterministicRandom.Shared);
        runner.RunEvent(set.Rules!.Find(DefinitionTypes.Event, "timing-camp:chill", out _)!, DeterministicRandom.Shared);
        Definition chilled = Condition(set, "chilled");
        Assert.Equal(ConditionExpiry.SystemicGameMs((8 * 3_600_000L) + 120_000), runner.State.Party[0].ActiveConditions.Find(chilled)!.Expiry);

        runner.Execute("east", DeterministicRandom.Shared);
        Assert.NotNull(runner.State.Party[0].ActiveConditions.Find(chilled));
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Null(runner.State.Party[0].ActiveConditions.Find(chilled));
    }

    /// <summary>A capped cast that spends the last of what its cap reads takes no targets, and ends there whoever chose it.</summary>
    [Theory]
    [InlineData("manual")]
    [InlineData("automatic")]
    public void ACastWithNoTargetsLeftDoesNotGoOff(string control)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, control: control, caster: true);
        List<string> told;
        if (control == "manual")
        {
            StartFight(set, runner);
            CombatDecision decision = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!.PendingDecision!;
            CombatActionChoice surge = decision.Actions.Single(action => action.Name == "Surge");
            CampaignCombatCommandResult cast = runner.Fights.SubmitCombat(new CombatCommand.UseAction(decision.ActorId, surge.Id, [TestFighters.At(runner, 2, 1)]), DeterministicRandom.Shared);
            Assert.True(cast.Accepted, cast.Reason);
            told = cast.Observation.Facts.Select(fact => fact.Describe()).ToList();
            Win(runner);
        }
        else
        {
            told = runner.RunEvent(set.Rules!.Find(DefinitionTypes.Event, "timing-camp:fight", out _)!, DeterministicRandom.Shared).Select(fact => fact.Describe()).ToList();
            Assert.Null(runner.State.PendingCombat);
        }

        Assert.DoesNotContain(told, line => line.Contains("Surge", StringComparison.OrdinalIgnoreCase));
        Character ada = runner.State.Party[0];
        Assert.Equal((0m, 10m), (ada.Tracks["mana"].Current, ada.Tracks["hp"].Current));
    }

    private static Definition Condition(ModuleSet set, string id) => set.Rules!.Find(DefinitionTypes.Condition, $"timing:{id}", out _)!;

    private static void StartFight(ModuleSet set, CampaignRunner runner)
    {
        runner.DefaultCombatControl = CombatControlMode.Manual;
        runner.RunEvent(set.Rules!.Find(DefinitionTypes.Event, "timing-camp:fight", out _)!, DeterministicRandom.Shared);
        Assert.NotNull(runner.State.PendingCombat);
    }

    private static CampaignRunner Reload(ModuleSet set, CampaignRunner runner)
    {
        List<ModuleDiagnostic> problems = [];
        CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "game.json", set, problems);
        Assert.True(state is not null && problems.Count == 0, string.Join(Environment.NewLine, problems));
        return new CampaignRunner(set.Rules!, state!) { DefaultCombatControl = CombatControlMode.Manual };
    }

    private static void Win(CampaignRunner runner)
    {
        CombatDecision decision = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!.PendingDecision!;
        CampaignCombatCommandResult result = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(decision.ActorId, decision.Actions[0].Id, [TestFighters.At(runner, 2, 1)]),
            DeterministicRandom.Shared);
        Assert.True(result.Accepted, result.Reason);
        Assert.Null(runner.State.PendingCombat);
    }

    private static (ModuleSet Set, CampaignRunner Runner) Start(TempModules scratch, string calendar = "", string control = "manual", bool caster = false)
    {
        scratch.Module("timing-art", "assets");
        scratch.Manifest("timing", """
            { "format": 1, "id": "timing", "kind": "ruleset", "version": "1.0.0", "title": "Timing", "requires": [], "provenance": "Test." }
            """);
        File.WriteAllText(Path.Combine(scratch.Root, "timing", "rules.json"), """
            [
              /*calendar*/
              { "type": "track", "id": "mana", "name": "Mana", "max": "1", "min": 0 },
              {
                "type": "action", "id": "surge", "name": "Surge", "cost": { "action": 1 }, "target": "all_enemies", "max_targets": "self.mana",
                "always": [{ "op": "damage", "track": "hp", "to": "target", "amount": "1" }]
              },
              {
                "type": "spell", "id": "surge", "name": "Surge", "lists": { "fighter": 1 }, "range": "Far", "duration": "Instant", "area": "Enemies", "casting_time": "1 action", "description": "Goes wrong.",
                "power": { "min": 1, "max": "1", "default": 1, "success": "false", "backfire": "true", "backfire_operations": [{ "op": "damage", "track": "hp", "amount": "3" }] },
                "cost": { "mana": "1" }, "effect": { "action": "surge" }
              },
              { "type": "attribute", "id": "wit", "name": "Wit", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Hit points", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "condition", "id": "by_steps", "name": "By steps", "modifiers": [] },
              { "type": "condition", "id": "by_days", "name": "By days", "modifiers": [] },
              { "type": "condition", "id": "by_clock", "name": "By clock", "modifiers": [] },
              { "type": "condition", "id": "by_game_time", "name": "By game time", "modifiers": [] },
              { "type": "condition", "id": "chilled", "name": "Chilled", "after_minutes": 2, "modifiers": [] },
              { "type": "condition", "id": "lasting", "name": "Lasting", "values": { "amount": 1 }, "modifiers": [] },
              { "type": "condition", "id": "haste", "name": "Haste", "values": { "amount": 1 }, "modifiers": [] },
              {
                "type": "action", "id": "strike", "name": "Strike", "cost": { "action": 1 }, "target": "enemy",
                "always": [
                  { "op": "apply_condition", "condition": "haste", "rounds": "20", "values": { "amount": "3" }, "to": "self" },
                  { "op": "damage", "track": "hp", "to": "target", "amount": "5" }
                ]
              },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "10" }], "actions": [{ "action": "strike" }] },
              { "type": "character", "id": "rat", "name": "Rat", "vitals": { "tracks": { "hp": "1" } }, "stats": { "wit": 1 }, "combat": { "actions": [{ "action": "strike" }], "xp": 1 } },
              {
                "type": "combat", "id": "standard", "name": "Standard", "track": "hp", "defeated": "self.hp <= 0", "dead": "never",
                "initiative": "self.wit", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "round_seconds": 6, "budget": [{ "id": "action", "per_turn": 1 }]
              },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["wit"], "attribute_roll": "10", "starting": { "fighter": { "gold": "0" } } }
            ]
            """.Replace("/*calendar*/", calendar, StringComparison.Ordinal)
            .Replace("\"cost\": { \"action\": 1 }, \"target\": \"enemy\",", "\"cost\": { \"action\": 1 }, \"target\": \"enemy\"," + (caster ? "\"available\": \"self.mana == 0\"," : ""), StringComparison.Ordinal)
            .Replace("\"combat\": { \"actions\": [{ \"action\": \"strike\" }]", "\"combat\": { \"actions\": [" + (caster ? "" : "{ \"action\": \"strike\" }") + "]", StringComparison.Ordinal));
        scratch.Manifest("timing-camp", """
            { "format": 1, "id": "timing-camp", "kind": "campaign", "version": "1.0.0", "title": "Timing", "requires": [{ "id": "timing", "version": ">=1.0.0" }, { "id": "timing-art", "version": ">=0.1.0" }], "provenance": "Test." }
            """);
        File.WriteAllText(Path.Combine(scratch.Root, "timing-camp", "campaign.json"), """
            [
              { "type": "campaign", "id": "main", "name": "Main", "start": { "area": "hall", "entry": "start" }, "party": { "min": 1, "max": 1 }, "starting_party": ["ada"] },
              {
                "type": "character", "id": "ada", "name": "Ada", "race": "timing:human",
                "vitals": { "tracks": { "hp": { "current": 10, "max": 10 }, "mana": { "current": 1 } } },
                "stats": { "wit": 12 },
                "progression": { "creation": "timing:standard", "levels": [{ "class": "timing:fighter", "gain": 10 }], "experience": 0 },
                "belongings": { "balances": { "gold": 0 } },
                "spells": { "known": [/*spells*/] },
                "combat": { "control": "/*control*/" }
              },
              { "type": "encounter", "id": "rat", "name": "Rat", "members": [{ "character": "timing:rat", "count": 1 }] },
              { "type": "event", "id": "chill", "kind": "effect", "member": 1, "operations": [{ "op": "apply_condition", "condition": "timing:chilled" }] },
              { "type": "event", "id": "fight", "kind": "combat", "encounter": "rat", "combat": "timing:standard" },
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+--+--+", "|           |", "+--+--+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } } }
            ]
            """.Replace("/*control*/", control, StringComparison.Ordinal).Replace("/*spells*/", caster ? "\"timing:surge\"" : "", StringComparison.Ordinal));
        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "timing-camp"), [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }
}
