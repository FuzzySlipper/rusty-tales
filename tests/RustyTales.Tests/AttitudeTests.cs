using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>Attitudes go one way, and a character's own come before its party's and faction's (#12109).</summary>
public sealed class AttitudeTests
{
    private const string Room = "at-camp:room";

    [Fact]
    public void OfTwoGuardsInOnePatrolOnlyTheOneWhoOwesTheTravelerNothingAttacks()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        string anna = Member(runner, "patrol", 0);
        string bram = Member(runner, "patrol", 1);
        Assert.Equal("neutral", Say(runner, $"feel {anna} at-camp.hero"));
        Assert.Equal("hostile", Say(runner, $"feel {bram} at-camp.hero"));
        Assert.Equal("friendly", Say(runner, $"feel {anna} {bram}"));

        HashSet<string> struck = Attackers(runner.Execute("wait 4s", DeterministicRandom.Shared));
        Assert.Equal([bram], struck);
        runner = Reload(set, runner);
        Assert.Equal([bram], Attackers(runner.Execute("wait 4s", DeterministicRandom.Shared)));

        // Changed in play, it is as saved, and she joins in.
        runner.Execute($"sway {anna} party none", DeterministicRandom.Shared);
        runner = Reload(set, runner);
        Assert.Equal("hostile", Say(runner, $"feel {anna} at-camp.hero"));
        Assert.Contains(anna, Attackers(runner.Execute("wait 6s", DeterministicRandom.Shared)));
    }

    /// <summary>An action that hits foes goes by how its actor feels, not by whose faction differs, unless it is told whom to strike.</summary>
    [Fact]
    public void AFoesOnlyBlowSparesWhomTheActorIsNotHostileTo()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch, at: "[2, 2]");
        string sheep = Member(runner, "sheep", 0);
        string Act(string words) => string.Join('\n', runner.Execute($"act {words}", DeterministicRandom.Shared).Concat(runner.Execute("wait 1s", DeterministicRandom.Shared)).Select(fact => fact.Describe()));
        decimal Health() => runner.State.Characters.AllCharacters.Find(sheep)!.Tracks["hp"].Current!.Value;

        Assert.Contains("nothing in reach", Act("poke"), StringComparison.Ordinal);
        Assert.Equal(50m, Health());

        // By its faction it is no foe, by what the hero feels it is.
        runner.Execute($"sway at-camp.hero character:{sheep} hostile", DeterministicRandom.Shared);
        Act("poke");
        Assert.Equal(49m, Health());

        // Told to, the hero strikes one that isn't hostile, but not a friend.
        runner.Execute($"sway at-camp.hero character:{sheep} neutral", DeterministicRandom.Shared);
        Act("poke at sheep");
        Assert.Equal(48m, Health());
        runner.Execute($"sway at-camp.hero character:{sheep} friendly", DeterministicRandom.Shared);
        Assert.Contains("Sheep isn't a foe", Act("poke at sheep"), StringComparison.Ordinal);
        Act("shove");
        Assert.Equal(47m, Health());
    }

    [Fact]
    public void AttitudeGoesOneWayAndTheMostParticularOneWins()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        string wolf = Member(runner, "wolf", 0);
        string porter = Member(runner, "porter", 0);
        Assert.Equal("hostile", Say(runner, $"feel {wolf} {porter}"));
        Assert.Equal("neutral", Say(runner, $"feel {porter} {wolf}"));
        Assert.Equal(wolf, Say(runner, $"fear {porter}"));
        Assert.Equal("", Say(runner, $"fear {wolf}"));

        runner.Execute($"sway {porter} faction:beasts friendly", DeterministicRandom.Shared);
        Assert.Equal("friendly", Say(runner, $"feel {porter} {wolf}"));
        runner.Execute($"sway {porter} character:{wolf} hostile", DeterministicRandom.Shared);
        Assert.Equal("hostile", Say(runner, $"feel {porter} {wolf}"));
        Assert.Equal(porter, Say(runner, $"fear {wolf}"));

        // It backs away from what is hostile to it, hostile itself or not.
        runner.Execute($"sway {porter} character:{wolf} neutral", DeterministicRandom.Shared);
        TacticalBody body = Body(runner, "porter");
        int before = Math.Abs(body.X - Body(runner, "wolf").X);
        runner.Execute("wait 2s", DeterministicRandom.Shared);
        Assert.True(Math.Abs(Body(runner, "porter").X - Body(runner, "wolf").X) > before);
    }

    [Fact]
    public void AnAttackMakesTheVictimHostileUnlessItFeelsOtherwise()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch, "\"provocation_radius\": 3,", at: "[2, 2]");
        (string hit, string near) = (Member(runner, "sheep", 0), Member(runner, "ram", 0));
        runner.Execute($"sway {near} party friendly", DeterministicRandom.Shared);
        Assert.Equal("neutral", Say(runner, $"feel {hit} at-camp.hero"));

        List<Kernel.Facts.PlayFact> facts = [.. runner.Execute("act shove hero", DeterministicRandom.Shared), .. runner.Execute("wait 1s", DeterministicRandom.Shared)];
        Assert.True(facts.OfType<BodyHitFact>().Any(blow => blow.Struck == "sheep"), string.Join('\n', facts.Select(fact => fact.Describe())));
        string[] said = [.. facts.OfType<ScriptSaidFact>().Select(fact => fact.Text)];
        Assert.Contains($"provoked {hit} by at-camp.hero", said);
        Assert.DoesNotContain(said, line => line.StartsWith($"provoked {near}", StringComparison.Ordinal));
        Assert.Equal("hostile", Say(runner, $"feel {hit} at-camp.hero"));
        Assert.Equal("friendly", Say(runner, $"feel {near} at-camp.hero"));
        Assert.Equal("neutral", Say(runner, $"feel at-camp.hero {hit}"));
        Assert.True(Body(runner, "sheep").Provoked);
        Assert.Equal("at-camp.hero", Body(runner, "sheep").ProvokedBy);
        Assert.False(Body(runner, "ram").Provoked);
        Assert.Equal("attacked", runner.State.Characters.AllCharacters.Find(hit)!.Attitudes["character:at-camp.hero"].Reason);
    }

    [Fact]
    public void InATurnBasedFightOneChoosingForItselfSparesWhomItIsNotHostileTo()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        runner.DefaultCombatControl = CombatControlMode.Manual;
        runner.RunEvent(runner.Rules.Find(DefinitionTypes.Event, "at-camp:ambush", out _)!, DeterministicRandom.Shared);
        CombatObservation seen = runner.Fights.ObserveCombat(DeterministicRandom.Shared)!;
        string anna = seen.Combatants.Single(member => member.Name == "Anna").Id;
        string bram = seen.Combatants.Single(member => member.Name == "Bram").Id;
        decimal? before = Hero(runner);
        Assert.Equal(bram, Say(runner, "fear at-camp.hero"));

        // Bram strikes for 1 each round and Anna never does, whatever the hero does to her. Then he is charmed.
        Use(runner, "Slap", anna);
        Assert.Equal(before - 1, Hero(runner));
        Use(runner, "Charm", bram);
        decimal? charmed = Hero(runner);
        Assert.Equal("friendly", Say(runner, $"feel {bram} at-camp.hero"));
        Use(runner, "Slap", anna);
        Assert.Equal(charmed, Hero(runner));
    }

    [Fact]
    public void AWrongAttitudeIsReportedWhereItIsWritten()
    {
        using TempModules scratch = new();
        string camp = Write(scratch, "", "\"toward\": \"the party\", \"attitude\": \"neutral\"");
        ModuleSet set = ModuleLoader.Load(camp, [scratch.Root]);
        Assert.Contains(set.Diagnostics, problem => problem.JsonPath == "$[0].faction.attitudes[0].toward" && problem.Message.Contains("faction:<id>", StringComparison.Ordinal));
    }

    private static decimal? Hero(CampaignRunner runner) => runner.State.Party[0].Tracks["hp"].Current;

    private static string Member(CampaignRunner runner, string body, int index) => Body(runner, body).Members.Values.ElementAt(index);

    private static TacticalBody Body(CampaignRunner runner, string body) => TacticsDomain.StateOf(runner.State.Domains).Areas[Room][body];

    private static HashSet<string> Attackers(IEnumerable<Kernel.Facts.PlayFact> facts) =>
        facts.OfType<BodyHitFact>().Where(hit => hit.Struck == "party").Select(hit => hit.ByActor!).ToHashSet();

    private static string[] Said(CampaignRunner runner, string command) =>
        [.. runner.Execute(command, DeterministicRandom.Shared).OfType<ScriptSaidFact>().Select(fact => fact.Text)];

    private static string Say(CampaignRunner runner, string command) => Said(runner, command).Single().TrimEnd('.');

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
        return new CampaignRunner(set.Rules!, state!);
    }

    private const string Script = """
        command("feel", (words) => say(attitude(words[1], words[2])));
        command("fear", (words) => say(threats(words[1]).join(" ")));
        command("sway", (words) => op({ op: "set_attitude", character: words[1], toward: words[2], attitude: words[3], reason: "test" }));
        on("character.provoked", (event) => say(`provoked ${event.character} by ${event.by}`));
        """;

    private static (ModuleSet Set, CampaignRunner Runner) Start(TempModules scratch, string tacticsFields = "", string at = "[0, 0]")
    {
        ModuleSet set = ModuleLoader.Load(Write(scratch, tacticsFields, at: at), [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics));
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 3));
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }

    private static string Write(TempModules scratch, string tacticsFields, string own = "\"toward\": \"party\", \"attitude\": \"neutral\", \"reason\": \"they freed her\"", string at = "[0, 0]")
    {
        scratch.Module("at-art", "assets");
        scratch.Module("at-rules", "ruleset");
        string campaignPath = scratch.Module("at-camp", "campaign", requires: TempModules.Require("at-rules", "^0.1.0") + ", " + TempModules.Require("at-art", "^0.1.0"));
        scratch.Manifest("at-camp", """
            { "format": 1, "id": "at-camp", "kind": "campaign", "version": "0.1.0", "title": "Guards",
              "requires": [{ "id": "at-rules", "version": "^0.1.0" }, { "id": "at-art", "version": "^0.1.0" }],
              "provenance": "Test.", "scripts": { "files": ["scripts/attitudes.ts"] } }
            """);
        scratch.Write("at-camp/scripts/out/attitudes.js", Script);
        scratch.Write("at-rules/rules.json", """
            [
              { "type": "attribute", "id": "wit", "name": "Wit", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Health", "min": "0", "max": "90" },
              { "type": "action", "id": "slap", "name": "Slap", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "amount": "1" }] },
              { "type": "action", "id": "charm", "name": "Charm", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "set_attitude", "toward": "self", "attitude": "friendly" }] },
              {
                "type": "combat", "id": "fight", "name": "Fight", "round_seconds": 3, "track": "hp", "defeated": "self.hp <= 0", "dead": "never",
                "initiative": "self.wit", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "budget": [{ "id": "action", "per_turn": 1 }]
              },
              { "type": "body", "id": "hero_body", "name": "Hero", "faction": "party", "step_ms": 500, "turn_ms": 250, "actions": ["shove", "poke"] },
              { "type": "body", "id": "guard_body", "name": "Patrol", "faction": "watch", "step_ms": 500, "turn_ms": 250, "actions": ["swing"] },
              { "type": "body", "id": "wolf_body", "name": "Wolf", "faction": "beasts", "step_ms": 500, "turn_ms": 250 },
              { "type": "body", "id": "porter_body", "name": "Porter", "faction": "folk", "step_ms": 300, "turn_ms": 100 },
              { "type": "body", "id": "sheep_body", "name": "Sheep", "faction": "flock", "step_ms": 500, "turn_ms": 250 },
              { "type": "timed_action", "id": "swing", "name": "Swing", "windup_ms": "100", "recovery_ms": "400", "target": { "shape": "line", "range": 1 }, "hit": [{ "op": "damage", "track": "hp", "amount": "1" }] },
              { "type": "timed_action", "id": "shove", "name": "Shove", "windup_ms": "100", "recovery_ms": "100", "target": { "shape": "line", "range": 1, "hits": "any" }, "hit": [{ "op": "damage", "track": "hp", "amount": "1" }] },
              { "type": "timed_action", "id": "poke", "name": "Poke", "windup_ms": "100", "recovery_ms": "100", "target": { "shape": "line", "range": 1 }, "hit": [{ "op": "damage", "track": "hp", "amount": "1" }] },
              { "type": "tactical_behavior", "id": "attack", "name": "Attack", "sight": 9, "view": "around", "start": "chase", "states": { "chase": { "do": "chase", "act": "swing" } } },
              { "type": "tactical_behavior", "id": "flee", "name": "Flee", "sight": 9, "view": "around", "start": "stand", "states": {
                "stand": { "do": "alert", "to": [{ "state": "run", "when": "behavior.threats_seen > 0" }] }, "run": { "do": "retreat", "distance": 9 } } }
            ]
            """);
        scratch.Write("at-camp/camp.json", $$"""
            [
              { "type": "character", "id": "anna", "name": "Anna", "vitals": { "tracks": { "hp": "50" } }, "stats": { "wit": 5 },
                "faction": { "attitudes": [{ {{own}} }] }, "combat": { "actions": [{ "action": "at-rules:slap" }] } },
              { "type": "character", "id": "bram", "name": "Bram", "vitals": { "tracks": { "hp": "50" } }, "stats": { "wit": 4 }, "combat": { "actions": [{ "action": "at-rules:slap" }] } },
              { "type": "character", "id": "animal", "name": "Animal", "vitals": { "tracks": { "hp": "50" } }, "stats": { "wit": 1 } },
              { "type": "character", "id": "hero", "name": "Hero", "vitals": { "tracks": { "hp": { "current": 90 } } }, "stats": { "wit": 10 },
                "combat": { "actions": [{ "action": "at-rules:slap" }, { "action": "at-rules:charm" }] } },
              {
                "type": "campaign", "id": "camp", "name": "Guards", "clock": { "mode": "stepped", "step_ms": 500 },
                "start": { "area": "room", "entry": "start" }, "party": { "min": 1, "max": 1 }, "starting_party": ["hero"]
              },
              { "type": "encounter", "id": "guards", "name": "Guards", "members": [{ "character": "anna", "count": 1 }, { "character": "bram", "count": 1 }] },
              { "type": "event", "id": "ambush", "kind": "combat", "encounter": "guards", "combat": "at-rules:fight" },
              {
                "type": "area", "id": "room", "name": "Room", "clock": { "mode": "stepped" },
                "map": [
                  "+--+--+--+--+--+--+--+--+",
                  "|                       |",
                  "+--+--+--+--+--+--+--+--+",
                  "|                       |",
                  "+--+--+--+--+--+--+--+--+",
                  "|                       |",
                  "+--+--+--+--+--+--+--+--+"
                ],
                "entries": { "start": { "at": {{at}}, "facing": "east" } }
              },
              {
                "type": "tactics", "id": "room_tactics", "area": "room", {{tacticsFields}}
                "factions": { "watch": { "hostile_to": ["party"] }, "beasts": { "hostile_to": ["folk"] }, "folk": {}, "flock": {}, "party": { "hostile_to": ["watch"] } },
                "bodies": [
                  { "id": "party", "body": "at-rules:hero_body", "party": true },
                  { "id": "patrol", "body": "at-rules:guard_body", "at": [1, 0], "facing": "west", "behavior": "at-rules:attack", "members": [{ "character": "anna" }, { "character": "bram" }] },
                  { "id": "wolf", "body": "at-rules:wolf_body", "at": [0, 1], "facing": "east", "members": [{ "character": "animal" }] },
                  { "id": "porter", "body": "at-rules:porter_body", "at": [2, 1], "facing": "west", "behavior": "at-rules:flee", "members": [{ "character": "animal" }] },
                  { "id": "sheep", "body": "at-rules:sheep_body", "at": [3, 2], "facing": "west", "members": [{ "character": "animal" }] },
                  { "id": "ram", "body": "at-rules:sheep_body", "at": [5, 2], "facing": "west", "members": [{ "character": "animal" }] }
                ]
              }
            ]
            """);
        return campaignPath;
    }
}
