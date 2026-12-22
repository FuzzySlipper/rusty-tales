using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>Where a character is: a place of its own, the party's or its body's, or nowhere (#12111).</summary>
public sealed class PositionTests
{
    private const string Porter = "ps-camp.porter";

    [Fact]
    public void AResidentLivesWhereItsDefinitionSaysAndKeepsEverythingWhereverItGoes()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        Assert.Equal("ps-camp:yard 2,0 east", Say(runner, $"where {Porter}"));
        Assert.Equal(Porter, Say(runner, "who yard"));
        runner.Execute($"hurt {Porter}", DeterministicRandom.Shared);

        runner.Execute($"put {Porter} cellar 1 0", DeterministicRandom.Shared);
        runner = Reload(set, runner);
        Assert.Equal("ps-camp:cellar 1,0 null", Say(runner, $"where {Porter}"));
        Assert.Equal(Porter, Say(runner, "who cellar"));

        runner.Execute($"lift {Porter}", DeterministicRandom.Shared);
        runner = Reload(set, runner);
        Assert.Equal("nowhere", Say(runner, $"where {Porter}"));
        Assert.Equal("", Say(runner, "who cellar"));

        runner.Execute($"here {Porter}", DeterministicRandom.Shared);
        Assert.Equal("ps-camp:yard 0,0 east", Say(runner, $"where {Porter}"));
        Character porter = Assert.Single(runner.State.Characters.AllCharacters.All, character => character.Name == "Porter");
        Assert.Equal((7m, "Rope"), (porter.Tracks["hp"].Current!.Value, porter.Pack.Copies.Single().DisplayName));
    }

    [Fact]
    public void OnlyThoseStandingInTheFireAreBurned()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        runner.Execute("make away -", DeterministicRandom.Shared);
        runner.Execute("make near 2", DeterministicRandom.Shared);
        runner.Execute("make below cellar", DeterministicRandom.Shared);
        Assert.Equal("nowhere", Say(runner, "where ps-camp.guest.away"));
        Assert.Equal("ps-camp:yard 2,0 null", Say(runner, "where ps-camp.guest.near"));

        runner.Execute("kindle", DeterministicRandom.Shared);
        runner = Reload(set, runner);
        runner.Execute("wait 3s", DeterministicRandom.Shared);
        Assert.Equal(["ps-camp.guest.near", Porter], Burned(runner));

        // Carried off, the next pulse misses them, and the one who took their place isn't spared.
        runner.Execute($"lift {Porter}", DeterministicRandom.Shared);
        runner.Execute("put ps-camp.guest.away yard 2 0", DeterministicRandom.Shared);
        runner.Execute("wait 3s", DeterministicRandom.Shared);
        Assert.Equal(["ps-camp.guest.away", "ps-camp.guest.near", Porter], Burned(runner));
        Assert.Equal((8m, 8m, 6m), (Health(runner, "ps-camp.guest.away"), Health(runner, Porter), Health(runner, "ps-camp.guest.near")));
    }

    [Fact]
    public void WhoeverIsTakenOutOfABodyHasLeftItForGood()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        string[] pack = [.. Bodies(runner)["pack"].Members.Values];
        runner.Execute($"lift {pack[0]}", DeterministicRandom.Shared);
        Assert.Equal("nowhere", Say(runner, $"where {pack[0]}"));
        Assert.Equal([pack[1]], Bodies(runner)["pack"].Members.Values);
        runner = Reload(set, runner);
        runner.Execute("wait 1s", DeterministicRandom.Shared);
        Assert.Equal([pack[1]], Bodies(runner)["pack"].Members.Values);

        // The last one gone, there is no body, and coming back to the area makes nobody new.
        runner.Execute($"put {pack[1]} cellar 1 0", DeterministicRandom.Shared);
        runner = Reload(set, runner);
        runner.Execute("wait 1s", DeterministicRandom.Shared);
        Assert.DoesNotContain("pack", Bodies(runner).Keys);
        runner.State.ElapsedDays += 3m;
        runner.SyncTactics(DeterministicRandom.Shared);
        Assert.DoesNotContain("pack", Bodies(runner).Keys);
        Assert.Equal(2, runner.State.Characters.AllCharacters.All.Count(character => character.Template?.Id == "wolf"));
        Assert.Equal("ps-camp:cellar 1,0 null", Say(runner, $"where {pack[1]}"));
    }

    [Fact]
    public void AResidentWhoJoinsGoesWhereThePartyGoes()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        runner.Execute($"hurt {Porter}", DeterministicRandom.Shared);
        runner.RunEvent(runner.Rules.Find(DefinitionTypes.Event, "ps-camp:recruit", out _)!, DeterministicRandom.Shared);
        runner = Reload(set, runner);
        Assert.Equal(Porter, runner.State.Party[1].Id);
        Assert.Equal(7, Health(runner, Porter));
        Assert.Equal("ps-camp:yard 0,0 east", Say(runner, $"where {Porter}"));
        Assert.Contains(runner.Execute($"lift {Porter}", DeterministicRandom.Shared), fact => fact is ScriptRefusedFact refused && refused.Describe().Contains("goes where it goes", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhoeverFallsAwayFromHomeLiesWhereTheirDayHadThem(bool inAFight)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, Lives + """ "behavior": { "schedule": [{ "when": "campaign.var.shift == 1", "area": "cellar", "at": [1, 0] }, { "when": "campaign.var.shift == 2", "present": false }] },""");
        Assert.Equal("ps-camp:yard 2,0 east", Say(runner, $"where {Porter}"));
        runner.Execute("shift 1", DeterministicRandom.Shared);
        Assert.Equal("ps-camp:cellar 1,0 null", Say(runner, $"where {Porter}"));

        // Nobody has been in the cellar. They fall there, and stay there with the rope, whatever the time.
        Fell(runner, inAFight);
        Assert.Equal("ps-camp:cellar 1,0 null", Say(runner, $"where {Porter}"));
        runner.Execute("shift 0", DeterministicRandom.Shared);
        runner = Reload(set, runner);
        Assert.Equal("ps-camp:cellar 1,0 null", Say(runner, $"where {Porter}"));
        Assert.Equal((Porter, ""), (Say(runner, "who cellar"), Say(runner, "who yard")));
        Assert.Equal("Rope", runner.State.Characters.AllCharacters.Find(Porter)!.Pack.Copies.Single().DisplayName);

        // Up again, their day goes on.
        runner.Execute($"mend {Porter}", DeterministicRandom.Shared);
        Assert.Equal("ps-camp:yard 2,0 east", Say(runner, $"where {Porter}"));
    }

    [Fact]
    public void WhoeverFallsWhileTheirDayHasThemOffTheMapLiesOnNone()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, Lives + """ "behavior": { "schedule": [{ "when": "campaign.var.shift == 2", "present": false }] },""");
        runner.Execute("shift 2", DeterministicRandom.Shared);
        Fell(runner, inAFight: false);
        runner = Reload(set, runner);
        Assert.Equal(("nowhere", ""), (Say(runner, $"where {Porter}"), Say(runner, "who yard")));
        runner.Execute("shift 0", DeterministicRandom.Shared);
        Assert.Equal("nowhere", Say(runner, $"where {Porter}"));
        runner.Execute($"mend {Porter}", DeterministicRandom.Shared);
        Assert.Equal("ps-camp:yard 2,0 east", Say(runner, $"where {Porter}"));
    }

    private static void Fell(CampaignRunner runner, bool inAFight)
    {
        for (int blow = 0; blow < (inAFight ? 1 : 4); blow++)
        {
            runner.Execute(inAFight ? $"brawl {Porter}" : $"hurt {Porter}", DeterministicRandom.Shared);
        }

        Assert.Equal(0, Health(runner, Porter));
    }

    [Fact]
    public void ASaveMeetsTheResidentsItsModulesHaveAddedAndForgetsNobodyRemoved()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, resident: "");
        Assert.Null(runner.State.Characters.AllCharacters.Find(Porter));
        string saved = SaveFile.ToJson(runner.State, set);
        ModuleSet grown = ModuleLoader.Load(Write(scratch), [scratch.Root]);
        CampaignState state = Read(grown, saved);
        Assert.Equal(2, state.Characters.AllCharacters.Find(Porter)!.Position!.X);

        state.Characters.AllCharacters.Remove(state.Characters.AllCharacters.Find(Porter)!);
        Assert.Null(Read(grown, SaveFile.ToJson(state, grown)).Characters.AllCharacters.Find(Porter));
    }

    [Theory]
    [InlineData("\"at\": [2, 0]", "needs its area")]
    [InlineData("\"area\": \"yard\"", "needs its area")]
    [InlineData("\"area\": \"yard\", \"at\": [9, 0]", "outside ps-camp:yard")]
    [InlineData("\"area\": \"yard\", \"entry\": \"gate\"", "its entries: start")]
    public void APlaceThatIsNotThereIsReportedWhereItIsWritten(string position, string expected)
    {
        using TempModules scratch = new();
        ModuleSet set = ModuleLoader.Load(Write(scratch, $"\"position\": {{ {position} }},"), [scratch.Root]);
        ModuleDiagnostic problem = Assert.Single(set.Diagnostics);
        Assert.Equal(("character.position", "$[0].position"), (problem.Rule, problem.JsonPath));
        Assert.Contains(expected, problem.Message, StringComparison.Ordinal);
    }

    private static decimal Health(CampaignRunner runner, string id) => runner.State.Characters.AllCharacters.Find(id)!.Tracks["hp"].Current!.Value;

    private static string[] Burned(CampaignRunner runner) =>
        [.. runner.State.Characters.AllCharacters.All.Where(character => character.Tracks["hp"].Current < 10 && character.Name != "Hero").Select(character => character.Id)];

    private static SortedDictionary<string, TacticalBody> Bodies(CampaignRunner runner) => TacticsDomain.StateOf(runner.State.Domains).Areas["ps-camp:yard"];

    private static string Say(CampaignRunner runner, string command) =>
        runner.Execute(command, DeterministicRandom.Shared).OfType<ScriptSaidFact>().Single().Text;

    private static CampaignRunner Reload(ModuleSet set, CampaignRunner runner) => new(set.Rules!, Read(set, SaveFile.ToJson(runner.State, set)));

    private static CampaignState Read(ModuleSet set, string saved)
    {
        List<ModuleDiagnostic> problems = [];
        CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "game.json", set, problems, []);
        Assert.True(state is not null && problems.Count == 0, string.Join(Environment.NewLine, problems));
        return state!;
    }

    private const string Script = """
        command("where", (words) => {
          const at = character(words[1]).position;
          say(at ? `${at.area} ${at.x},${at.y} ${at.facing}` : "nowhere");
        });
        command("who", (words) => say(characters({ area: `ps-camp:${words[1]}` }).map((one) => one.id).filter((id) => /porter|dog|wolf/.test(id) && !/pack/.test(id)).join(" ")));
        command("put", (words) => op({ op: "set_position", character: words[1], position: { area: `ps-camp:${words[2]}`, at: [Number(words[3]), Number(words[4])] } }));
        command("lift", (words) => op({ op: "set_position", character: words[1], position: null }));
        command("here", (words) => op({ op: "set_position", character: words[1], position: {} }));
        command("hurt", (words) => op({ op: "apply", creature: words[1], do: { op: "damage", track: "ps-rules:hp", amount: "3" } }));
        command("mend", (words) => op({ op: "apply", creature: words[1], do: { op: "heal", track: "ps-rules:hp", amount: "10" } }));
        command("shift", (words) => op({ op: "set_variable", variable: "ps-camp:shift", value: Number(words[1]) }));
        command("brawl", (words) => op({ op: "start_combat", against: [words[1]] }));
        command("kindle", () => op({ op: "deliver_stimulus", stimulus: "ps-rules:fire", amount: 2, target: "object:ps-camp:yard@crate" }));
        command("make", (words) => {
          const made = { op: "create_character", definition: "ps-camp:guest", key: words[1] };
          op(words[2] === "-" ? made : { ...made, position: words[2] === "cellar" ? { area: "ps-camp:cellar", at: [0, 0] } : { at: [Number(words[2]), 0] } });
        });
        """;

    private static (ModuleSet Set, CampaignRunner Runner) Start(TempModules scratch, string resident = Lives)
    {
        ModuleSet set = ModuleLoader.Load(Write(scratch, resident), [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics));
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 3));
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }

    private const string Lives = "\"position\": { \"area\": \"yard\", \"at\": [2, 0], \"facing\": \"east\" },";

    private static string Write(TempModules scratch, string resident = Lives)
    {
        scratch.Module("ps-art", "assets");
        scratch.Module("ps-rules", "ruleset");
        string campaignPath = scratch.Module("ps-camp", "campaign", requires: TempModules.Require("ps-rules", "^0.1.0") + ", " + TempModules.Require("ps-art", "^0.1.0"));
        scratch.Manifest("ps-camp", """
            { "format": 1, "id": "ps-camp", "kind": "campaign", "version": "0.1.0", "title": "Yard",
              "requires": [{ "id": "ps-rules", "version": "^0.1.0" }, { "id": "ps-art", "version": "^0.1.0" }],
              "provenance": "Test.", "scripts": { "files": ["scripts/yard.ts"] } }
            """);
        scratch.Write("ps-camp/scripts/out/yard.js", Script);
        scratch.Write("ps-rules/rules.json", """
            [
              { "type": "attribute", "id": "wit", "name": "Wit", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Health", "min": "0", "max": "10" },
              { "type": "item", "id": "rope", "name": "Rope", "kind": "gear", "currency": "gold", "cost": 1, "weight": 1 },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "stimulus", "id": "fire", "name": "Fire", "default_track": "hp" },
              { "type": "condition", "id": "burning", "name": "Burning", "slot": "combustion", "after_ms": 60000, "every_ms": 3000, "emit": [{ "stimulus": "fire", "amount": 2, "to": "adjacent" }] },
              { "type": "material", "id": "wood", "name": "Wood", "tag": "wood", "catches": [{ "on": "fire", "at_least": 1, "becomes": "burning" }] },
              {
                "type": "combat", "id": "fight", "name": "Fight", "round_seconds": 3, "track": "hp", "defeated": "self.hp <= 0", "dead": "never",
                "initiative": "self.wit", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "budget": [{ "id": "action", "per_turn": 1 }]
              },
              { "type": "action", "id": "punch", "name": "Punch", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "amount": "10" }] },
              { "type": "body", "id": "walker", "name": "Walker", "faction": "folk", "step_ms": 500, "turn_ms": 250 }
            ]
            """);
        scratch.Write("ps-camp/camp.json", $$"""
            [
              { "type": "character", "id": "porter", "name": "Porter", {{resident}} "vitals": { "tracks": { "hp": "10" } }, "belongings": { "pack": ["ps-rules:rope"] } },
              { "type": "character", "id": "guest", "name": "Guest", "vitals": { "tracks": { "hp": "10" } } },
              { "type": "character", "id": "wolf", "name": "Wolf", "vitals": { "tracks": { "hp": "10" } } },
              { "type": "character", "id": "hero", "name": "Hero", "vitals": { "tracks": { "hp": { "current": 10 } } }, "combat": { "actions": [{ "action": "ps-rules:punch" }] } },
              {
                "type": "campaign", "id": "camp", "name": "Yard", "clock": { "mode": "stepped", "step_ms": 500 },
                "start": { "area": "yard", "entry": "start" }, "party": { "min": 1, "max": 2 }, "starting_party": ["hero"]
              },
              { "type": "variable", "id": "shift", "value_type": "number", "initial": 0 },
              { "type": "event", "id": "recruit", "kind": "join", "character": "porter" },
              {
                "type": "area", "id": "yard", "name": "Yard", "clock": { "mode": "stepped" },
                "map": ["+--+--+--+--+--+--+--+--+", "|                       |", "+--+--+--+--+--+--+--+--+"],
                "objects": [{ "id": "crate", "name": "Crate", "at": [3, 0], "tags": ["wood"] }],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "area", "id": "cellar", "name": "Cellar", "clock": { "mode": "stepped" },
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "tactics", "id": "yard_tactics", "area": "yard", "respawn_days": 2,
                "bodies": [
                  { "id": "party", "body": "ps-rules:walker", "party": true },
                  { "id": "pack", "body": "ps-rules:walker", "at": [7, 0], "facing": "west", "members": [{ "character": "wolf" }, { "character": "wolf" }] }
                ]
              }
            ]
            """);
        return campaignPath;
    }
}
