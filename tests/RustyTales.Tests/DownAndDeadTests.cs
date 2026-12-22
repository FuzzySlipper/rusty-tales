using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Down ends with healing; dead ends only with a revive operation, whether the ruleset's dead rule held or a kill
/// operation ran. character.down and character.died are raised once for each fall, in a fight and outside one (#12109).
/// </summary>
public sealed class DownAndDeadTests
{
    [Fact]
    public void OutsideAFightTheDeadStayDownUntilRevived()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, "self.hp <= -10");
        Character ann = runner.State.Party[0];

        Assert.Equal([$"down {ann.Id}"], Told(Run(runner, "wound")));
        Assert.Equal((-2m, false), (ann.Tracks["hp"].Current!.Value, ann.Durable.Dead));
        Assert.Empty(Told(Run(runner, "salve")));
        Assert.Equal(3, ann.Tracks["hp"].Current);

        // Down again, then dead of the next wound: each is told once.
        Assert.Equal([$"down {ann.Id}", $"died {ann.Id}"], Told(Run(runner, "crush")));
        Assert.True(ann.Durable.Dead);
        Assert.Empty(Told(Run(runner, "crush")));

        runner = Reload(set, runner);
        ann = runner.State.Party[0];
        Assert.True(ann.Durable.Dead);
        decimal? before = ann.Tracks["hp"].Current;
        Run(runner, "salve");
        Run(runner, "sleep");
        Assert.Equal(before, ann.Tracks["hp"].Current);

        IReadOnlyList<PlayFact> raised = Run(runner, "raise");
        Assert.Contains(raised, fact => fact is SceneDeathFact { Revived: true });
        Assert.Equal((4m, false), (ann.Tracks["hp"].Current!.Value, ann.Durable.Dead));
        Assert.Equal([$"down {ann.Id}"], Told(Run(runner, "wound")));
    }

    [Fact]
    public void AKillOperationKillsWhateverTheTracksSay()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch, "never");
        Character ann = runner.State.Party[0];
        Run(runner, "crush");
        Assert.False(ann.Durable.Dead);
        Run(runner, "salve");
        Run(runner, "salve");
        Run(runner, "salve");
        Assert.False(DefeatedRule.Holds(runner.Rules, ann));

        Assert.Equal([$"down {ann.Id}", $"died {ann.Id}"], Told(Run(runner, "doom")));
        Assert.True(DefeatedRule.Holds(runner.Rules, ann));
        Assert.True(ann.Tracks["hp"].Current > 0);

        // Dead, it is a value expressions read too.
        Run(runner, "ask");
        Assert.Equal(1, runner.State.Variables["seen"].Number);
    }

    [Fact]
    public void AFailedEventKillsNoOneAndTellsNoOne()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch, "self.hp <= -10");
        Assert.ThrowsAny<Exception>(() => Run(runner, "slip"));
        Assert.False(runner.State.Party[0].Durable.Dead);
        Assert.Equal([$"down {runner.State.Party[0].Id}", $"died {runner.State.Party[0].Id}"], Told(Run(runner, "doom")));
    }

    [Fact]
    public void AFightKillsForGoodAndTellsAtTheEndOfTheTurn()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, "self.hp <= -10");
        string bo = runner.State.Party[1].Id;
        Run(runner, "fight");
        Assert.NotNull(runner.State.PendingCombat);

        // Ann strikes Bo dead; Cy's turn comes after that is told.
        Use(runner, "Smite", bo);
        Assert.Equal([$"down {bo}", $"died {bo}"], ToldInFight(runner));
        Assert.True(runner.State.Party[1].Durable.Dead);

        runner = Reload(set, runner);
        Use(runner, "Mend", bo);
        Assert.Equal(-10, runner.State.Party[1].Tracks["hp"].Current);
        Assert.True(Seen(runner, bo).Defeated);

        Use(runner, "Raise", bo);
        Assert.False(Seen(runner, bo).Defeated);
        Assert.Equal(6, runner.State.Party[1].Tracks["hp"].Current);
        Assert.Equal([$"down {bo}", $"died {bo}"], ToldInFight(runner));
    }

    [Fact]
    public void ACombatHasToSayWhenSomeoneIsDead()
    {
        using TempModules scratch = new();
        string module = scratch.Module("dd-bare", "ruleset");
        scratch.Write("dd-bare/rules.json", """
            [
              { "type": "track", "id": "hp", "name": "Health" },
              {
                "type": "combat", "id": "fight", "name": "Fight", "round_seconds": 6, "track": "hp", "defeated": "self.hp <= 0",
                "initiative": "1", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "budget": [{ "id": "action", "per_turn": 1 }]
              }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(module, [scratch.Root]);
        Assert.Contains(set.Diagnostics, problem => problem.Message.Contains("\"dead\"", StringComparison.Ordinal) && problem.Message.Contains("\"never\"", StringComparison.Ordinal));
    }

    private static IReadOnlyList<PlayFact> Run(CampaignRunner runner, string id) =>
        runner.RunEvent(runner.Rules.Find(DefinitionTypes.Event, $"dd-camp:{id}", out _)!, DeterministicRandom.Shared);

    private static List<string> Told(IEnumerable<PlayFact> facts) => Lines(facts.Select(fact => fact.Describe()));

    private static List<string> ToldInFight(CampaignRunner runner) =>
        Lines(runner.Fights.ObserveCombat(DeterministicRandom.Shared)!.Facts.Select(fact => fact.Describe()));

    private static List<string> Lines(IEnumerable<string> facts) =>
        facts.SelectMany(fact => fact.Split('\n')).Where(line => line.Contains("told:", StringComparison.Ordinal)).Select(line => line[(line.IndexOf("told:", StringComparison.Ordinal) + 5)..]).ToList();

    private static CombatantObservation Seen(CampaignRunner runner, string id) =>
        runner.Fights.ObserveCombat(DeterministicRandom.Shared)!.Combatants.Single(member => member.Id == id);

    private static void Use(CampaignRunner runner, string action, params string[] targets)
    {
        CombatDecision decision = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!.PendingDecision!;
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
        on("character.down", (e) => say(`told:down ${e.character}`));
        on("character.died", (e) => say(`told:died ${e.character}`));
        """;

    private static (ModuleSet Set, CampaignRunner Runner) Start(TempModules scratch, string dead)
    {
        scratch.Module("dd-art", "assets");
        scratch.Module("dd-rules", "ruleset");
        string campaignPath = scratch.Module("dd-camp", "campaign", requires: TempModules.Require("dd-rules", "^0.1.0") + ", " + TempModules.Require("dd-art", "^0.1.0"));
        scratch.Manifest("dd-camp", """
            { "format": 1, "id": "dd-camp", "kind": "campaign", "version": "0.1.0", "title": "Falls",
              "requires": [{ "id": "dd-rules", "version": "^0.1.0" }, { "id": "dd-art", "version": "^0.1.0" }],
              "provenance": "Test.", "scripts": { "files": ["scripts/falls.ts"] } }
            """);
        scratch.Write("dd-camp/scripts/out/falls.js", Script);
        scratch.Write("dd-rules/rules.json", $$"""
            [
              { "type": "attribute", "id": "wit", "name": "Wit", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Health", "min": "-10", "max": "10" },
              { "type": "action", "id": "smite", "name": "Smite", "cost": { "action": 1 }, "target": "ally", "always": [{ "op": "damage", "amount": "40" }] },
              { "type": "action", "id": "mend", "name": "Mend", "cost": { "action": 1 }, "target": "fallen_ally", "always": [{ "op": "heal", "amount": "50" }] },
              { "type": "action", "id": "raise", "name": "Raise", "cost": { "action": 1 }, "target": "fallen_ally", "always": [{ "op": "revive", "amount": "6" }] },
              { "type": "action", "id": "wait", "name": "Wait", "cost": { "action": 1 }, "target": "self", "always": [] },
              { "type": "character", "id": "slug", "name": "Slug", "vitals": { "tracks": { "hp": "50" } }, "stats": { "wit": 1 }, "combat": { "actions": [{ "action": "wait" }] } },
              {
                "type": "combat", "id": "fight", "name": "Fight", "round_seconds": 6, "track": "hp", "defeated": "self.hp <= 0", "dead": "{{dead}}",
                "initiative": "self.wit", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "budget": [{ "id": "action", "per_turn": 1 }]
              }
            ]
            """);
        static string Hero(string id, int wit) => $$"""
            {
              "type": "character", "id": "{{id}}", "name": "{{id}}", "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } }, "stats": { "wit": {{wit}} },
              "combat": { "actions": [{ "action": "dd-rules:smite" }, { "action": "dd-rules:mend" }, { "action": "dd-rules:raise" }] }
            }
            """;
        scratch.Write("dd-camp/camp.json", $$"""
            [
              {{Hero("ann", 18)}}, {{Hero("bo", 16)}}, {{Hero("cy", 14)}},
              {
                "type": "campaign", "id": "camp", "name": "Falls", "start": { "area": "room", "entry": "start" },
                "party": { "min": 1, "max": 3 }, "starting_party": ["ann", "bo", "cy"]
              },
              { "type": "variable", "id": "seen", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "zero", "value_type": "number", "initial": "0" },
              { "type": "encounter", "id": "slug", "name": "Slug", "members": [{ "character": "dd-rules:slug", "count": 1 }] },
              { "type": "event", "id": "fight", "kind": "combat", "encounter": "slug", "combat": "dd-rules:fight" },
              { "type": "event", "id": "wound", "kind": "effect", "member": 1, "operations": [{ "op": "damage", "track": "dd-rules:hp", "amount": "self.hp + 2" }] },
              { "type": "event", "id": "crush", "kind": "effect", "member": 1, "operations": [{ "op": "damage", "track": "dd-rules:hp", "amount": "30" }] },
              { "type": "event", "id": "salve", "kind": "effect", "member": 1, "operations": [{ "op": "heal", "track": "dd-rules:hp", "amount": "5" }] },
              { "type": "event", "id": "doom", "kind": "effect", "member": 1, "operations": [{ "op": "kill" }] },
              { "type": "event", "id": "raise", "kind": "effect", "member": 1, "operations": [{ "op": "revive", "track": "dd-rules:hp", "amount": "4" }] },
              { "type": "event", "id": "ask", "kind": "effect", "member": 1, "operations": [{ "op": "if", "when": "self.dead", "then": [{ "op": "set_variable", "variable": "seen", "value": "1" }] }] },
              { "type": "event", "id": "slip", "kind": "effect", "member": 1, "operations": [{ "op": "kill" }, { "op": "heal", "track": "dd-rules:hp", "amount": "1 / campaign.var.zero" }] },
              { "type": "event", "id": "sleep", "kind": "rest", "tracks": ["dd-rules:hp"], "text": "They sleep." },
              { "type": "area", "id": "room", "name": "Room", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } } }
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
