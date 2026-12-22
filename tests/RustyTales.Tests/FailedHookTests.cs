using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>
/// A two-phase hook that takes a question and then fails has already acted or rolled,
/// so the rule it stood in for must not run after it (#12065).
/// </summary>
public sealed class FailedHookTests
{
    [Fact]
    public void AskingAHookPointThatMayAct_WithoutHandlingFailure_IsRefused()
    {
        using TempModules scratch = new();
        CampaignRunner runner = Start(scratch, "");
        CampaignContext context = new(runner, new DiceRoller(DeterministicRandom.Shared, DeterministicRandom.Shared.CreateScoped(1, "test")), []);

        InvalidOperationException refused = Assert.Throws<InvalidOperationException>(() =>
            context.Ask(RpgHooks.RecipesList, new RecipesListQuery("camp:arena")));

        Assert.Contains("crafting.recipes", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FailedItemUse_LeavesTheItemUnused()
    {
        using TempModules scratch = new();
        CampaignRunner runner = Start(scratch, """hook("item.use", { when: () => true, run: () => { roll(6); throw new Error("boom"); } });""");

        IReadOnlyList<PlayFact> facts = runner.Execute("use 1 rules:tonic", DeterministicRandom.Shared);

        AssertFailed(facts, "item.use");
        Character hero = runner.State.Party[0];
        Assert.Equal(20m, hero.Tracks["hp"].Current);
        Assert.Contains(runner.Execute("status", DeterministicRandom.Shared), fact => fact.Describe().Contains("Tonic", StringComparison.Ordinal));
    }

    [Fact]
    public void FailedCombatOrder_UsesUpTheTurn_WithoutTheBuiltInAction()
    {
        using TempModules scratch = new();
        CampaignRunner runner = Start(scratch, """hook("combat.order", { when: (q) => q.phase === "execute" && q.side === 0, run: () => { roll(6); throw new Error("boom"); } });""");

        IReadOnlyList<CombatFact> facts = Assert.Single(runner.Execute("fight", DeterministicRandom.Shared).OfType<FightFact>()).Facts;

        Assert.Contains(facts.OfType<CombatHookFact>(), fact => fact.HookKind == "script_failed" && fact.Text.Contains("combat.order", StringComparison.Ordinal));
        Assert.DoesNotContain(facts.OfType<ActionFact>(), action => action.Who == "Hero");
        Assert.Contains(facts.OfType<ActionFact>(), action => action.Who == "Imp");
    }

    [Fact]
    public void FailedCombatSchedule_GivesEveryoneASlot_WithNoInitiativeRolled()
    {
        using TempModules scratch = new();
        CampaignRunner runner = Start(scratch, """hook("combat.schedule", { when: () => true, run: () => { roll(6); throw new Error("boom"); } });""");

        IReadOnlyList<CombatFact> facts = Assert.Single(runner.Execute("fight", DeterministicRandom.Shared).OfType<FightFact>()).Facts;

        Assert.Contains(facts.OfType<CombatHookFact>(), fact => fact.HookKind == "script_failed" && fact.Text.Contains("combat.schedule", StringComparison.Ordinal));
        Assert.DoesNotContain(facts.SelectMany(fact => fact.Rolls), roll => roll.Sides == 20);
        Assert.Contains(facts.OfType<ActionFact>(), action => action.Who == "Hero");
        Assert.Contains(facts.OfType<ActionFact>(), action => action.Who == "Imp");
    }

    [Fact]
    public void FailedLevelHitPoints_LeavesTheLevelUntaken_AndSaysWhy()
    {
        using TempModules scratch = new();
        CampaignRunner runner = Start(scratch, """hook("advancement.level_hp", { when: () => true, run: () => { roll(6); throw new Error("boom"); } });""");

        IReadOnlyList<PlayFact> facts = runner.Execute("level 1", DeterministicRandom.Shared);

        AssertFailed(facts, "advancement.level_hp");
        Assert.Contains(facts.OfType<RefusedFact>(), refused => refused.Reason.Contains("hit points", StringComparison.Ordinal));
        Character hero = runner.State.Party[0];
        Assert.Equal(1, hero.Level);
        Assert.Equal(50m, hero.Tracks["hp"].Max);
    }

    private static void AssertFailed(IEnumerable<PlayFact> facts, string hook) =>
        Assert.Contains(hook, Assert.Single(facts.OfType<ScriptFailedFact>()).Describe(), StringComparison.Ordinal);

    private const string EmptyArena = """{ "type": "area", "id": "arena", "name": "Arena", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } }""";

    /// <param name="arena">The area <c>arena</c>, and any other definitions the campaign module needs.</param>
    /// <param name="campaignFields">More fields for the campaign definition, each after a comma.</param>
    /// <param name="rulesDefinitions">More definitions for the ruleset, each after a comma.</param>
    internal static CampaignRunner Start(TempModules scratch, string script, string arena = EmptyArena, string campaignFields = "", string rulesDefinitions = "")
    {
        string art = scratch.Module("art", "assets");
        File.WriteAllBytes(Path.Combine(art, "figure.png"), Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="));
        scratch.Write("art/assets.json", """[{ "type": "asset", "id": "figure", "media": "sheet", "file": "figure.png", "frame_size": [1, 1], "faces": "right", "height": 1 }]""");
        scratch.Module("rules", "ruleset");
        scratch.Write("rules/rules.json", $$"""
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Hit Points", "min": 0, "max": "50", "from_levels": true },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "advancement", "id": "standard", "name": "Advancement", "kind": "experience", "experience": "class" },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [ { "xp": 0, "hp": "50" }, { "xp": 100, "hp": "1d10" } ] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "item", "id": "tonic", "name": "Tonic", "kind": "potion", "cost": 5, "currency": "gp", "weight": 1, "use": { "operations": [ { "op": "heal", "track": "hp", "amount": "1d6" } ] } },
              { "type": "action", "id": "hit", "name": "Hit", "cost": { "act": 1 }, "target": "enemy", "always": [ { "op": "damage", "amount": "10" } ] },
              { "type": "character", "id": "imp", "name": "Imp", "vitals": { "tracks": { "hp": "20" } }, "combat": { "xp": 5, "actions": [ { "action": "hit" } ] } },
              {
                "type": "combat", "id": "standard_fight", "name": "Standard",
                "initiative": "1d20", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "round",
                "schedule": { "mode": "action_slots", "ticks_per_round": 10 },
                "track": "hp", "round_seconds": 6, "budget": [ { "id": "act", "per_turn": 1 } ], "defeated": "self.hp <= 0", "dead": "never",
                "actions": [ { "action": "hit" } ]
              }
              {{rulesDefinitions}}
            ]
            """);
        string directory = Path.Combine(scratch.Root, "camp");
        Directory.CreateDirectory(Path.Combine(directory, "scripts"));
        File.WriteAllText(Path.Combine(directory, "module.json"), """
            { "format": 1, "id": "camp", "kind": "campaign", "version": "0.1.0", "title": "Camp", "provenance": "Test fixture", "requires": [ { "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" } ], "scripts": { "files": ["scripts/camp.ts"], "state": {} } }
            """);
        File.WriteAllText(Path.Combine(directory, "campaign.json"), $$"""
            [
              {{arena}},
              { "type": "encounter", "id": "one_imp", "name": "One Imp", "members": [ { "character": "rules:imp", "count": 1 } ] },
              { "type": "event", "id": "start_fight", "kind": "combat", "encounter": "one_imp", "combat": "rules:standard_fight" },
              {
                "type": "character", "id": "hero", "name": "Hero",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 50 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "rules:standard", "levels": [ { "class": "rules:fighter", "gain": 50 } ], "experience": 150 },
                "belongings": { "balances": { "gp": 10 }, "pack": ["rules:tonic"] },
                "combat": { "control": "automatic" }
              },
              { "type": "campaign", "id": "main", "name": "Camp", "start": { "area": "arena", "entry": "start" }, "party": { "min": 1, "max": 1 }, "starting_party": ["hero"]{{campaignFields}} }
            ]
            """);
        File.WriteAllText(Path.Combine(directory, "scripts", "camp.ts"), $$"""
            command("fight", () => { op({ op: "run_event", event: "camp:start_fight" }); });
            {{script}}
            """);
        using StringWriter output = new();
        Assert.True(TalesCli.Run(["module", "validate", directory, "--json"], output, scratch.Root, TalesDomains.Default) == TalesCli.Ok, output.ToString());
        ModuleSet set = ModuleLoader.Load(directory, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 7));
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }
}
