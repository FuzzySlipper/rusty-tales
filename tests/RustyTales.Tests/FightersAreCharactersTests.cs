using System.Text;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// A separate-screen fight acts on the campaign's own characters, its enemies among them (#12108, #12109): nothing is copied back when it ends,
/// a save holds each of them once, and only what fails before it stands is undone.
/// </summary>
public sealed class FightersAreCharactersTests
{
    /// <summary>Both fail after wounding, draining and weakening their target; the bomb was already thrown by then.</summary>
    [Theory]
    [InlineData("Wreck", "own")]
    [InlineData("Bomb", "own")]
    [InlineData("Bomb", "shared")]
    public void AnActionThatFailsBeforeItsResultLeavesEveryoneAsTheyWere(string action, string packs)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, packs);
        StartFight(runner, "fight");
        Use(runner, "Drain", TestFighters.At(runner, 1, 3));
        Decision(runner);
        string before = SaveFile.ToJson(runner.State, set);
        List<Character> party = [.. runner.State.Party];

        Assert.Throws<RuleFailure>(() => Use(runner, action, TestFighters.At(runner, 1, 3)));
        Assert.Equal(before, SaveFile.ToJson(runner.State, set));
        Assert.Equal(party, runner.State.Party);

        // What was committed before it, the drain, still stands, and the fight goes on.
        Assert.Equal((1, 10m), (party[2].Level, party[2].Tracks["hp"].Max));
        Use(runner, "Arrow", TestFighters.At(runner, 2, 1));
        Assert.Equal(1, Arrows(runner));
    }

    [Fact]
    public void ASaveHoldsAFightersStateOnceWithTheCharacter()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        StartFight(runner, "fight");
        Use(runner, "Drain", TestFighters.At(runner, 1, 3));
        Use(runner, "Arrow", TestFighters.At(runner, 2, 1));
        Decision(runner);

        JsonNode combat = JsonNode.Parse(SaveFile.ToJson(runner.State, set))!["sections"]!["combat"]!["state"]!["pending"]!;
        JsonArray fighters = combat["continuation"]!["Combatants"]!.AsArray();
        Assert.All(fighters, fighter => Assert.Null(fighter!["Creature"]));
        string[] ids = [.. combat["participants"]!.AsArray().Select(source => source!["id"]!.GetValue<string>())];
        Assert.Equal(runner.State.Party.Select(member => member.Id), ids.Take(3));
        Assert.Equal(ids.Skip(3), combat["created"]!.AsArray().Select(id => id!.GetValue<string>()));
        Assert.All(ids, id => Assert.NotNull(runner.State.Characters.AllCharacters.Find(id)));

        CampaignRunner reloaded = Reload(set, runner);
        Assert.Equal(1, Arrows(reloaded));
        Assert.Equal((1, 12m, 10m), (reloaded.State.Party[2].Level, reloaded.State.Party[2].Attributes["wit"], reloaded.State.Party[2].Tracks["hp"].Max));
        Assert.Equal(Picture(runner), Picture(reloaded));
    }

    [Fact]
    public void AScriptReadsAFightersCurrentHealthByItsId()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        StartFight(runner, "fight");
        Use(runner, "Slap", TestFighters.At(runner, 1, 3));
        List<RustyTales.Kernel.Facts.PlayFact> facts = runner.Execute($"health {runner.State.Party[2].Id}", DeterministicRandom.Shared);
        Assert.DoesNotContain(facts, fact => fact.Kind is "script_refused" or "refused");
        Assert.Equal(Value.Of(16), runner.State.Variables["seen"]);
    }

    /// <summary>The arrow is loosed, then something due as the turn plays out fails. Trying again repeats neither the arrow nor its wound.</summary>
    [Theory]
    [InlineData(false, "own")]
    [InlineData(true, "own")]
    [InlineData(false, "shared")]
    [InlineData(true, "shared")]
    public void AnArrowLoosedBeforeAFailureIsSpentOnceAndWoundsOnce(bool save, string packs)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, packs);
        StartFight(runner, "fight");
        Use(runner, "Slap", TestFighters.At(runner, 1, 3));
        runner.Execute("arm broken 100", DeterministicRandom.Shared);
        Assert.Throws<RuleFailure>(() => Use(runner, "Arrow", TestFighters.At(runner, 2, 1)));
        if (save)
        {
            runner = Reload(set, runner);
        }

        Assert.True(runner.Fights.WaitsForClock);
        Assert.Equal((1, 7m), (Arrows(runner), Health(runner, TestFighters.At(runner, 2, 1))));

        runner.State.Variables["divisor"] = Value.Of(1);
        Assert.True(runner.Fights.ResumeCombat(DeterministicRandom.Shared).Accepted);
        Assert.Equal(TestFighters.At(runner, 1, 3), Decision(runner).ActorId);
        Assert.Equal((1, 7m), (Arrows(runner), Health(runner, TestFighters.At(runner, 2, 1))));
    }

    /// <summary>A timer empties the archer's quiver while the turn before theirs plays out.</summary>
    [Fact]
    public void WhatATimerTakesFromAFighterIsGoneFromTheirNextTurn()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        StartFight(runner, "fight");
        runner.Execute("arm disarm 100", DeterministicRandom.Shared);
        Use(runner, "Slap", TestFighters.At(runner, 1, 3));
        CombatDecision decision = Decision(runner);
        Assert.Equal(TestFighters.At(runner, 1, 2), decision.ActorId);
        Assert.Equal(0, Arrows(runner));
        Assert.DoesNotContain(decision.Actions, action => action.Name == "Arrow");
    }

    /// <summary>What a timer changes for good while a fighter wears a shape is still changed when the shape is gone.</summary>
    [Theory]
    [InlineData("drained", 1, 50, 10)]
    [InlineData("withered", 2, 55, 15)]
    [InlineData("shrunk", 2, 12, 12)]
    [InlineData("grown", 2, 60, 20)]
    public void AChangeForGoodReachesTheFormUnderAShape(string timer, int level, int shape, int maximum)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        StartFight(runner, "fight");
        string cy = TestFighters.At(runner, 1, 3);
        if (timer == "grown")
        {
            Use(runner, "Drain", cy);
            runner.State.Party[2].Experience = 100;
        }

        runner.Execute($"arm {timer} 100", DeterministicRandom.Shared);
        Use(runner, "Shape", cy);
        Decision(runner);
        runner = Reload(set, runner);
        Assert.Equal((decimal?)shape, runner.State.Party[2].Tracks["hp"].Max);
        Use(runner, "Win", TestFighters.At(runner, 2, 1), TestFighters.At(runner, 2, 2));
        Assert.Null(runner.State.PendingCombat);
        Character member = runner.State.Party[2];
        Assert.Equal((level, (decimal?)maximum), (member.Level, member.Tracks["hp"].Max));
        Assert.True(member.Tracks["hp"].Current <= maximum);
    }

    [Theory]
    [InlineData(false, "own")]
    [InlineData(true, "own")]
    [InlineData(true, "shared")]
    public void AStolenItemLeavesItsOwnerAtOnceAndTheThiefHoldsIt(bool save, string packs)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, packs);
        StartFight(runner, "robbery");
        Use(runner, "Slap", TestFighters.At(runner, 1, 3));
        Use(runner, "Slap", TestFighters.At(runner, 1, 3));
        Use(runner, "Slap", TestFighters.At(runner, 1, 3));
        // It reaches for each of the three heroes, and a shared pack is within every one's reach.
        int left = packs == "shared" ? 0 : 1;
        Assert.Equal(left, Arrows(runner));
        if (save)
        {
            runner = Reload(set, runner);
        }

        Decision(runner);
        Character thief = runner.State.Characters.AllCharacters.Find(TestFighters.At(runner, 2, 1))!;
        Assert.Equal(2 - left, thief.Pack.Copies.Count(copy => copy.Item.QualifiedId == "fc-rules:arrow"));
        Assert.Equal(left, Arrows(runner));
    }

    /// <summary>Two members of one name are told apart in the fight, and each keeps their own wounds.</summary>
    [Fact]
    public void NamesakesEachKeepTheirOwnWounds()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        runner.State.Party[2].Name = runner.State.Party[1].Name;
        StartFight(runner, "fight");
        Use(runner, "Slap", TestFighters.At(runner, 1, 3));
        Decision(runner);
        Assert.Equal(["ann", "bo", "bo (2)"], runner.Fights.ObserveCombat(DeterministicRandom.Shared)!.Combatants.Where(member => member.Side == 0).Select(member => member.Name));
        Assert.Equal([20m, 20m, 16m], runner.State.Party.Select(member => member.Tracks["hp"].Current!.Value));
        Assert.Equal("bo", runner.State.Party[2].Name);
    }

    /// <summary>A shape hides its holder's scores, not their losses: a drain lasts once the shape has gone, as does the wound.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADrainInAnotherShapeLastsInOnesOwn(bool save)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        StartFight(runner, "fight");
        Use(runner, "Shape", TestFighters.At(runner, 1, 3));
        Assert.Equal((60m, 60m), (Health(runner, TestFighters.At(runner, 1, 3)), runner.State.Party[2].Tracks["hp"].Max));
        Use(runner, "Drain", TestFighters.At(runner, 1, 3));
        if (save)
        {
            runner = Reload(set, runner);
        }

        Decision(runner);
        Assert.Equal(50, Health(runner, TestFighters.At(runner, 1, 3)));
        Assert.Equal((1, 12m), (runner.State.Party[2].Level, runner.State.Party[2].Attributes["wit"]));

        Use(runner, "Win", TestFighters.At(runner, 2, 1), TestFighters.At(runner, 2, 2));
        Assert.Null(runner.State.PendingCombat);
        Character cy = runner.State.Party[2];
        Assert.Equal((1, 12m, 10m, 10m), (cy.Level, cy.Attributes["wit"], cy.Tracks["hp"].Max, cy.Tracks["hp"].Current));
    }

    /// <summary>An enemy, and whoever it or anyone else calls, is a character of the campaign until the fight is over (#12109).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EnemiesAndSummonsAreCharactersWhileTheFightLasts(bool save)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        string[] party = [.. runner.State.Party.Select(member => member.Id)];
        StartFight(runner, "fight");
        Use(runner, "Call", party[0]);
        if (save)
        {
            runner = Reload(set, runner);
        }

        Decision(runner);
        string[] others = [.. runner.State.PendingCombat!.Created];
        Assert.Equal(["fc-rules.rat.2", "fc-rules.rat.3", "fc-rules.magpie.4"], others);
        Assert.Equal(party.Concat(others).Order(), runner.State.PendingCombat.Participants.Select(fighter => fighter.Id).Order());
        Assert.All(others, id => Assert.NotNull(runner.State.Characters.AllCharacters.Find(id)));

        Use(runner, "Arrow", others[0]);
        runner.Execute($"health {others[0]}", DeterministicRandom.Shared);
        Assert.Equal(Value.Of(7), runner.State.Variables["seen"]);

        // One of the party called the magpie, so it isn't among the enemies this fells.
        Use(runner, "Win", others[0], others[1]);
        Assert.Null(runner.State.PendingCombat);
        Assert.Equal(party, runner.State.Characters.AllCharacters.All.Select(character => character.Id));
        Assert.Equal(party, Reload(set, runner).State.Party.Select(member => member.Id));

        // The next fight's enemies are other people.
        StartFight(runner, "fight");
        Assert.Equal("fc-rules.rat.5", TestFighters.At(runner, 2, 1));
    }

    [Fact]
    public void WhatAnEnemyRollsAtTheStartFollowsFromItsId()
    {
        // The two fights have dice of their own, and the same numbers are given out in each.
        decimal?[][] rolled = [.. new[] { "imps", "same_imps" }.Select(id =>
        {
            using TempModules scratch = new();
            (_, CampaignRunner runner) = Start(scratch);
            runner.DefaultCombatControl = CombatControlMode.Manual;
            runner.RunEvent(runner.Rules.Find(DefinitionTypes.Event, $"fc-camp:{id}", out _)!, DeterministicRandom.Shared);
            return runner.State.Characters.AllCharacters.All.Where(character => character.Name.StartsWith("Imp", StringComparison.Ordinal))
                .Select(imp => imp.Tracks["hp"].Current).ToArray();
        })];
        Assert.Equal(2, rolled[0].Distinct().Count());
        Assert.Equal(rolled[0], rolled[1]);
    }

    [Fact]
    public void ASummonsWhoseActionFailsWasNeverThere()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        StartFight(runner, "fight");
        string before = SaveFile.ToJson(runner.State, set);
        Assert.Throws<RuleFailure>(() => Use(runner, "Botch", runner.State.Party[0].Id));
        Assert.Equal(before, SaveFile.ToJson(runner.State, set));
        Use(runner, "Call", runner.State.Party[0].Id);
        Assert.Contains(runner.State.PendingCombat!.Participants, fighter => fighter.Id == "fc-rules.magpie.4");
    }

    /// <summary>The campaign's clock ends an enemy's timed condition, and names it as the party knows it.</summary>
    [Fact]
    public void AnEnemysTimedConditionEndsUnderTheNameThePartyKnows()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        StartFight(runner, "stranger");
        string stranger = TestFighters.At(runner, 2, 1);
        runner.Execute($"daze {stranger}", DeterministicRandom.Shared);
        Assert.Single(runner.State.Characters.AllCharacters.Find(stranger)!.ActiveConditions.Entries);

        CombatDecision decision = Decision(runner);
        CampaignCombatCommandResult result = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(decision.ActorId, decision.Actions.First(choice => choice.Name == "Slap").Id, [runner.State.Party[2].Id]), DeterministicRandom.Shared);
        Assert.True(result.Accepted, result.Reason);
        Assert.Empty(runner.State.Characters.AllCharacters.Find(stranger)!.ActiveConditions.Entries);
        Assert.Contains(result.Observation.Facts, fact => fact.Describe() == "Something is no longer Dazed.");
        Assert.DoesNotContain(result.Observation.Facts, fact => fact.Describe().Contains("Rat", StringComparison.Ordinal));
    }

    [Fact]
    public void AnEnemyFelledInAnotherShapePaysAsItself()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        StartFight(runner, "robbery");
        Use(runner, "Hex Shape", TestFighters.At(runner, 2, 1));
        decimal before = runner.State.Party.Sum(member => member.Experience);
        Use(runner, "Win", TestFighters.At(runner, 2, 1));
        Assert.Null(runner.State.PendingCombat);
        Assert.Equal(30, runner.State.Party.Sum(member => member.Experience) - before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnEnemysDrainInAnotherShapeCountsOnce(bool save)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        StartFight(runner, "fight");
        Use(runner, "Hex Shape", TestFighters.At(runner, 2, 1));
        Use(runner, "Sap", TestFighters.At(runner, 2, 1));
        if (save)
        {
            runner = Reload(set, runner);
        }

        Decision(runner);
        Character rat = runner.State.Characters.AllCharacters.Find(TestFighters.At(runner, 2, 1))!;
        CombatantState fighter = runner.State.PendingCombat!.Continuation.Combatants.Single(fighter => fighter.Id == rat.Id);
        Assert.Equal(2, rat.ActsAs!.Level);
        Assert.Equal(57, rat.Tracks["hp"].Max);
        Assert.Equal(20m / 3, fighter.Transform!.OriginalTrackMaximums["hp"]!.Value, 0);
    }

    /// <summary>On the map a list of operations that fails is taken back whole, up to where time moved in it.</summary>
    [Theory]
    [InlineData("stumble", 20, 0)]
    [InlineData("collapse", 17, 60_000)]
    public void OperationsThatFailOnTheMapAreTakenBackUpToWhereTimeMoved(string id, int health, long now)
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        Definition happening = runner.Rules.Find(DefinitionTypes.Event, $"fc-camp:{id}", out _)!;
        Assert.Throws<RuleFailure>(() => runner.RunEvent(happening, DeterministicRandom.Shared));
        Assert.Equal((health, now), (runner.State.Party[0].Tracks["hp"].Current!.Value, runner.State.Time.GameMs));
    }

    [Fact]
    public void AnActionThatFailsOnTheMapWoundsNoOne()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        Character ann = runner.State.Party[0];
        Character bo = runner.State.Party[1];
        Definition action = runner.Rules.Find(DefinitionTypes.Action, "fc-rules:dud", out _)!;
        CampaignContext context = new(runner, new DiceRoller(DeterministicRandom.Shared, 3, "map"), []);
        Assert.Throws<RuleFailure>(() => context.RunCombatAction(action, ann, null, bo));
        Assert.Equal(20, bo.Tracks["hp"].Current);
    }

    /// <summary>What a failed action did to the sheet goes back with the wounds: score, level, experience and items.</summary>
    [Theory]
    [InlineData("own")]
    [InlineData("shared")]
    public void AFailedActionOnTheMapTakesBackLossesOfEveryKind(string packs)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, packs);
        Character cy = runner.State.Party[2];
        string before = SaveFile.ToJson(runner.State, set);
        Definition action = runner.Rules.Find(DefinitionTypes.Action, "fc-rules:ruin", out _)!;
        CampaignContext context = new(runner, new DiceRoller(DeterministicRandom.Shared, 3, "map"), []);
        Assert.Throws<RuleFailure>(() => context.RunCombatAction(action, runner.State.Party[0], null, cy));
        Assert.Equal(before, SaveFile.ToJson(runner.State, set));

        Definition waste = runner.Rules.Find(DefinitionTypes.Event, "fc-camp:waste", out _)!;
        runner.State.Party[1].Balances["gold"] = 5;
        string held = Party(runner);
        Assert.Throws<RuleFailure>(() => runner.RunEvent(waste, DeterministicRandom.Shared));
        Assert.Equal(held, Party(runner));
        Assert.Equal(2, Arrows(runner));

        string Party(CampaignRunner campaign) => JsonNode.Parse(SaveFile.ToJson(campaign.State, set))!["sections"]!["party"]!.ToJsonString();
    }

    private static int Arrows(CampaignRunner runner) =>
        runner.State.Party.SelectMany(member => member.Pack.Copies).Concat(runner.State.Inventory.Copies).Count(copy => copy.Item.Id == "arrow");

    private static decimal? Health(CampaignRunner runner, string id) =>
        runner.Fights.ObserveCombat(DeterministicRandom.Shared)!.Combatants.Single(member => member.Id == id).Tracks["hp"];

    private static string Picture(CampaignRunner runner)
    {
        CombatObservation seen = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        return string.Join('\n', seen.Combatants.Select(member => $"{member.Id} {member.Name} {string.Join(',', member.Tracks)} {string.Join(',', member.Conditions ?? [])}"))
            + '\n' + string.Join('\n', seen.PendingDecision!.Actions.Select(action => $"{action.Id} {action.Name} {string.Join(',', action.Targets.Select(target => target.Id))}"));
    }

    private static CombatDecision Decision(CampaignRunner runner) => runner.Fights.ObserveCombat(DeterministicRandom.Shared)!.PendingDecision!;

    private static void StartFight(CampaignRunner runner, string id)
    {
        runner.RunEvent(runner.Rules.Find(DefinitionTypes.Event, $"fc-camp:{id}", out _)!, DeterministicRandom.Shared);
        Assert.NotNull(runner.State.PendingCombat);
    }

    private static void Use(CampaignRunner runner, string action, params string[] targets)
    {
        CombatDecision decision = Decision(runner);
        CampaignCombatCommandResult result = runner.Fights.SubmitCombat(
            new CombatCommand.UseAction(decision.ActorId, decision.Actions.First(choice => choice.Name == action).Id, targets),
            DeterministicRandom.Shared);
        Assert.True(result.Accepted, result.Reason);
    }

    private static CampaignRunner Reload(ModuleSet set, CampaignRunner runner)
    {
        List<ModuleDiagnostic> problems = [];
        CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "game.json", set, problems);
        Assert.True(state is not null && problems.Count == 0, string.Join(Environment.NewLine, problems));
        return new CampaignRunner(set.Rules!, state!) { DefaultCombatControl = runner.DefaultCombatControl };
    }

    private const string Script = """
        command("arm", (words) => { after(Number(words[2]), words[1]); });
        timer("broken", () => op({ op: "run_event", event: "fc-camp:broken" }));
        for (const event of ["drained", "withered", "shrunk"]) {
            timer(event, () => op({ op: "run_event", event: `fc-camp:${event}` }));
        }
        timer("grown", () => op({ op: "advance_levels", member: party().members[2].id, ignore_training: true }));
        timer("disarm", () => op({ op: "run_event", event: "fc-camp:disarm" }));
        command("daze", (words) => { op({ op: "apply_systemic_condition", target: "character:" + words[1], condition: "fc-rules:dazed", duration_ms: 200 }); });
        command("health", (words) => { op({ op: "set_variable", variable: "fc-camp:seen", value: character(words[1]).vitals.tracks["hp"].current }); });
        """;

    private static (ModuleSet Set, CampaignRunner Runner) Start(TempModules scratch, string packs = "own")
    {
        scratch.Module("fc-art", "assets");
        scratch.Module("fc-rules", "ruleset");
        string campaignPath = scratch.Module("fc-camp", "campaign", requires: TempModules.Require("fc-rules", "^0.1.0") + ", " + TempModules.Require("fc-art", "^0.1.0"));
        scratch.Manifest("fc-camp", """
            { "format": 1, "id": "fc-camp", "kind": "campaign", "version": "0.1.0", "title": "Fighters",
              "requires": [{ "id": "fc-rules", "version": "^0.1.0" }, { "id": "fc-art", "version": "^0.1.0" }],
              "provenance": "Test.", "scripts": { "files": ["scripts/fighters.ts"] } }
            """);
        scratch.Write("fc-camp/scripts/out/fighters.js", Script);
        scratch.Write("fc-rules/rules.json", """
            [
              { "type": "attribute", "id": "wit", "name": "Wit", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Health", "min": "0", "from_levels": true },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "currency", "id": "gold", "name": "Gold" },
              {
                "type": "class", "id": "hero", "name": "Hero", "levels": [{ "xp": 0, "hp": "10" }, { "xp": 100, "hp": "10" }],
                "actions": [{ "action": "slap" }, { "action": "drain" }, { "action": "wreck" }, { "action": "shape" }, { "action": "hex_shape" }, { "action": "sap" }, { "action": "win" }, { "action": "call" }, { "action": "botch" }]
              },
              { "type": "character-creation", "id": "start", "name": "Start", "default": true, "attributes": ["wit"], "attribute_roll": "10" },
              { "type": "condition", "id": "dazed", "name": "Dazed", "modifiers": [] },
              { "type": "item", "id": "arrow", "name": "Arrow", "kind": "tool", "cost": 1, "currency": "gold", "weight": 1, "combat_use": { "action": { "action": "shoot" } } },
              { "type": "item", "id": "bomb", "name": "Bomb", "kind": "tool", "cost": 1, "currency": "gold", "weight": 1, "combat_use": { "action": { "action": "dud" } } },
              { "type": "action", "id": "slap", "name": "Slap", "cost": { "action": 1 }, "target": "ally", "always": [{ "op": "damage", "track": "hp", "amount": "4" }] },
              { "type": "action", "id": "shoot", "name": "Shoot", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "track": "hp", "amount": "3" }] },
              { "type": "action", "id": "win", "name": "Win", "cost": { "action": 1 }, "target": "all_enemies", "always": [{ "op": "damage", "track": "hp", "amount": "500" }] },
              { "type": "action", "id": "drain", "name": "Drain", "cost": { "action": 1 }, "target": "ally",
                "always": [{ "op": "alter_stat", "stat": "wit", "amount": "-2" }, { "op": "alter_level", "amount": "-1" }] },
              { "type": "action", "id": "sap", "name": "Sap", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "alter_level", "amount": "-1" }] },
              { "type": "action", "id": "shape", "name": "Shape", "cost": { "action": 1 }, "target": "ally", "always": [{ "op": "transform", "character": "ogre", "rounds": "5", "tracks": "replace" }] },
              { "type": "action", "id": "hex_shape", "name": "Hex Shape", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "transform", "character": "ogre", "rounds": "5", "tracks": "replace" }] },
              { "type": "action", "id": "wreck", "name": "Wreck", "cost": { "action": 1 }, "target": "ally",
                "always": [
                  { "op": "damage", "track": "hp", "amount": "3" }, { "op": "alter_stat", "stat": "wit", "amount": "-2" }, { "op": "apply_condition", "condition": "dazed", "rounds": "3" },
                  { "op": "transform", "character": "ogre", "rounds": "5", "tracks": "replace" }, { "op": "damage", "track": "hp", "amount": "1 / (self.wit - self.wit)" }
                ] },
              { "type": "action", "id": "ruin", "name": "Ruin", "cost": { "action": 1 }, "target": "ally",
                "always": [{ "op": "alter_stat", "stat": "wit", "amount": "-2" }, { "op": "alter_level", "amount": "-1" }, { "op": "damage", "track": "hp", "amount": "1 / (self.wit - self.wit)" }] },
              { "type": "action", "id": "dud", "name": "Dud", "cost": { "action": 1 }, "target": "ally",
                "always": [{ "op": "damage", "track": "hp", "amount": "3" }, { "op": "damage", "track": "hp", "amount": "1 / (self.wit - self.wit)" }] },
              { "type": "action", "id": "call", "name": "Call", "cost": { "action": 1 }, "target": "self", "always": [{ "op": "summon", "character": "magpie", "count": "1", "chance": "1" }] },
              { "type": "action", "id": "botch", "name": "Botch", "cost": { "action": 1 }, "target": "self",
                "always": [{ "op": "summon", "character": "magpie", "count": "1", "chance": "1" }, { "op": "damage", "track": "hp", "amount": "1 / (self.wit - self.wit)" }] },
              { "type": "action", "id": "squeak", "name": "Squeak", "cost": { "action": 1 }, "target": "self", "always": [] },
              { "type": "action", "id": "pinch", "name": "Pinch", "cost": { "action": 1 }, "target": "all_enemies", "always": [{ "op": "transfer_item", "item": "arrow" }] },
              { "type": "character", "id": "rat", "name": "Rat", "unknown_name": "Something", "vitals": { "tracks": { "hp": "10" } }, "stats": { "wit": 5 }, "combat": { "acts_as": { "class": "hero", "level": 3 }, "actions": [{ "action": "squeak" }] } },
              { "type": "character", "id": "magpie", "name": "Magpie", "vitals": { "tracks": { "hp": "10" } }, "stats": { "wit": 5 }, "combat": { "xp": 30, "actions": [{ "action": "pinch" }] } },
              { "type": "character", "id": "ogre", "name": "Ogre", "vitals": { "tracks": { "hp": "60" } }, "stats": { "wit": 3 }, "combat": { "actions": [{ "action": "slap" }, { "action": "win" }] } },
              {
                "type": "combat", "id": "fight", "name": "Fight", "round_seconds": 6, "track": "hp", "defeated": "self.hp <= 0", "dead": "never",
                "initiative": "self.wit", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "budget": [{ "id": "action", "per_turn": 1 }]
              }
            ]
            """);
        static string Hero(string id, int wit, string pack) => $$"""
            {
              "type": "character", "id": "{{id}}",
              "name": "{{id}}", "race": "fc-rules:human",
              "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
              "stats": { "wit": {{wit}} },
              "progression": {
                "creation": "fc-rules:start",
                "levels": [{ "class": "fc-rules:hero", "gain": 10 }, { "class": "fc-rules:hero", "gain": 10 }],
                "experience": 100
              },
              "belongings": { "balances": { "gold": 0 }, "pack": [{{pack}}] }
            }
            """;
        scratch.Write("fc-camp/camp.json", $$"""
            [
              {{Hero("ann", 18, "")}}, {{Hero("bo", 16, "\"fc-rules:arrow\", \"fc-rules:arrow\", \"fc-rules:bomb\"")}}, {{Hero("cy", 14, "")}},
              {
                "type": "campaign", "id": "camp", "name": "Fighters", "clock": { "mode": "stepped", "step_ms": 100 }, "inventory": { "shared": {{(packs == "shared" ? "true" : "false")}} },
                "start": { "area": "room", "entry": "start" }, "party": { "min": 1, "max": 3 }, "starting_party": ["ann", "bo", "cy"]
              },
              { "type": "variable", "id": "divisor", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "seen", "value_type": "number", "initial": "0" },
              { "type": "encounter", "id": "rats", "name": "Rats", "members": [{ "character": "fc-rules:rat", "count": 2 }] },
              { "type": "character", "id": "imp", "name": "Imp", "vitals": { "tracks": { "hp": "20d100" } }, "stats": { "wit": 1 } },
              { "type": "encounter", "id": "imps", "name": "Imps", "members": [{ "character": "imp", "count": 2 }] },
              { "type": "event", "id": "imps", "kind": "combat", "encounter": "imps", "combat": "fc-rules:fight" },
              { "type": "event", "id": "same_imps", "kind": "combat", "encounter": "imps", "combat": "fc-rules:fight" },
              { "type": "encounter", "id": "thief", "name": "Thief", "members": [{ "character": "fc-rules:magpie", "count": 1 }] },
              { "type": "encounter", "id": "stranger", "name": "Stranger", "members": [{ "character": "fc-rules:rat", "count": 1, "identified": false }] },
              { "type": "event", "id": "stranger", "kind": "combat", "encounter": "stranger", "combat": "fc-rules:fight" },
              { "type": "event", "id": "fight", "kind": "combat", "encounter": "rats", "combat": "fc-rules:fight" },
              { "type": "event", "id": "robbery", "kind": "combat", "encounter": "thief", "combat": "fc-rules:fight" },
              { "type": "event", "id": "broken", "kind": "effect", "member": 1, "operations": [{ "op": "damage", "track": "fc-rules:hp", "amount": "1 / campaign.var.divisor" }] },
              { "type": "event", "id": "stumble", "kind": "effect", "member": 1, "operations": [
                { "op": "damage", "track": "fc-rules:hp", "amount": "3" }, { "op": "damage", "track": "fc-rules:hp", "amount": "1 / campaign.var.divisor" }] },
              { "type": "event", "id": "waste", "kind": "effect", "member": 3, "operations": [
                { "op": "alter_stat", "stat": "wit", "amount": "-2" }, { "op": "alter_level", "amount": "-1" }, { "op": "take_item", "item": "fc-rules:arrow" },
                { "op": "take_currency", "currency": "fc-rules:gold", "amount": "3" }, { "op": "damage", "track": "fc-rules:hp", "amount": "1 / campaign.var.divisor" }] },
              { "type": "event", "id": "collapse", "kind": "effect", "member": 1, "operations": [
                { "op": "damage", "track": "fc-rules:hp", "amount": "3" }, { "op": "advance_time", "minutes": "1" },
                { "op": "damage", "track": "fc-rules:hp", "amount": "2" }, { "op": "damage", "track": "fc-rules:hp", "amount": "1 / campaign.var.divisor" }] },
              { "type": "event", "id": "drained", "kind": "effect", "member": 3, "operations": [{ "op": "alter_level", "amount": "-1" }] },
              { "type": "event", "id": "withered", "kind": "effect", "member": 3, "operations": [{ "op": "alter_stat", "stat": "max_hp", "amount": "-5" }] },
              { "type": "event", "id": "shrunk", "kind": "effect", "member": 3, "operations": [{ "op": "set_stat", "stat": "max_hp", "value": "12" }] },
              { "type": "event", "id": "disarm", "kind": "effect", "member": 2, "operations": [{ "op": "take_item", "item": "fc-rules:arrow" }, { "op": "take_item", "item": "fc-rules:arrow" }] },
              {
                "type": "area", "id": "room", "name": "Room", "clock": { "mode": "stepped" },
                "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } }
              }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(campaignPath, [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics));
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 3)) { DefaultCombatControl = CombatControlMode.Manual };
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }
}
