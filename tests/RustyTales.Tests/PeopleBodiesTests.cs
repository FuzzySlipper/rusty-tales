using System.Text;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>People who stand by themselves in an area that runs on a clock: they walk, are struck, fight back and fall as the same characters (#12111).</summary>
public sealed class PeopleBodiesTests
{
    private const string Oda = "pb-camp.market.oda";

    private const string Fighting = """
        , "behavior": { "body": "person", "tactics": "defend" }
        """;

    /// <summary>Walkthrough 2 of the character model, in two rulesets that share nothing.</summary>
    [Theory]
    [InlineData("classic", "ogre", "hit_points")]
    [InlineData("fate-condensed", "thug", "physical_stress")]
    public void AShopkeeperWhoIsAttackedFightsBackDrinksAPotionAndLaterJoins(string ruleset, string body, string track)
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, ruleset, track, $$"""
            { "id": "oda", "extends": "{{ruleset}}:{{body}}", "name": "Oda", "position": { "at": [3, 0] },
              "vitals": { "tracks": { "{{track}}": { "current": 3, "max": 3 } } }, "belongings": { "pack": ["potion", "hammer"] },
              "services": { "talk": "greet" }{{Fighting}} }
            """, body: body);
        CampaignRunner runner = Start(set);
        Character oda = Who(runner, Oda);
        Character hero = runner.State.Party[0];
        decimal unhurt = hero.Tracks[track].Current!.Value;
        Assert.Equal((3, 0), Place(runner, Oda));
        Assert.Contains("Good day.", Do(runner, "talk oda"), StringComparison.Ordinal);

        // She is no enemy, so only naming her strikes her.
        Assert.Contains("nothing in reach", Do(runner, "act poke"), StringComparison.Ordinal);
        List<PlayFact> facts = [.. runner.Execute("act poke at oda", DeterministicRandom.Shared), .. runner.Execute("wait 200ms", DeterministicRandom.Shared)];
        FaultFact attack = Assert.Single(facts.OfType<FaultFact>());
        Assert.Equal(("attack", hero.Id, Oda), (attack.FaultKind, attack.By, attack.Subject));

        // She drinks the potion she carries, and strikes back.
        Assert.Equal(["hammer"], oda.Pack.Copies.Select(copy => copy.Item.Id));
        Assert.Equal(3m, oda.Tracks[track].Current);
        Assert.Equal(Attitude.Hostile, oda.Attitudes[$"character:{hero.Id}"].Attitude);
        runner = Reload(set, runner);
        (oda, hero) = (Who(runner, Oda), runner.State.Party[0]);
        Do(runner, "wait 2s");
        Assert.True(hero.Tracks[track].Current < unhurt);
        Do(runner, "act poke at oda");
        Do(runner, "wait 200ms");
        Assert.Equal(2m, oda.Tracks[track].Current);

        // She joins as she is, and the market has no second Oda.
        Do(runner, "peace");
        Do(runner, "hire");
        Assert.Equal([hero, oda], runner.State.Party);
        runner = Reload(set, runner);
        Do(runner, "wait 1s");
        oda = runner.State.Party[1];
        Assert.Equal((Oda, 2m), (oda.Id, oda.Tracks[track].Current));
        Assert.Equal(["hammer"], oda.Pack.Copies.Select(copy => copy.Item.Id));
        Assert.Equal(["party"], Bodies(runner).Keys);
        Assert.Null(oda.Position);
        Assert.Equal(2, runner.State.Characters.AllCharacters.All.Count());

        // Sent away, she stands where the party left her, in a body again.
        Do(runner, "part");
        Do(runner, "wait 100ms");
        Assert.Equal(["party", Oda], Bodies(runner).Keys);
        Assert.Equal(2m, Who(runner, Oda).Tracks[track].Current);
    }

    [Fact]
    public void PeopleGoAboutTheirDayInTheirBodies()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, people: """
            { "id": "watch", "name": "Watch", "position": { "at": [5, 0] }, "behavior": { "body": "person", "movement": "patrol", "waypoints": [[7, 0], [4, 0]] } },
            { "id": "cat", "name": "Cat", "position": { "at": [5, 1] }, "behavior": { "body": "person", "movement": "wander", "radius": 1 } },
            { "id": "clerk", "name": "Clerk", "position": { "at": [0, 1] }, "behavior": { "body": "person", "schedule": [{ "when": "campaign.hour >= 12", "at": [3, 1] }] } },
            { "id": "post", "name": "Post", "position": { "at": [7, 1] } }
            """);
        CampaignRunner runner = Start(set);
        HashSet<int> watched = [];
        HashSet<int> wandered = [];
        for (int step = 0; step < 40; step++)
        {
            Do(runner, "wait 250ms");
            watched.Add(Place(runner, "pb-camp.market.watch").X);
            wandered.Add(Place(runner, "pb-camp.market.cat").X);
            foreach (TacticalBody body in Bodies(runner).Values.Where(body => body.IsPerson))
            {
                Assert.Equal((body.X, body.Y), Place(runner, body.Id));
            }
        }

        Assert.Equal([4, 5, 6, 7], watched.Order());
        Assert.True(wandered.Count > 1 && wandered.All(x => x is >= 4 and <= 6), string.Join(' ', wandered));
        Assert.Equal((0, 1), Place(runner, "pb-camp.market.clerk"));

        // Who has no body only stands there.
        Assert.False(Bodies(runner).ContainsKey("pb-camp.market.post"));

        // At noon the clerk sets off, and a save in the middle of a step changes nothing about how the day goes on.
        Do(runner, "noon");
        Do(runner, "wait 650ms");
        CampaignRunner loaded = Reload(set, runner);
        Do(runner, "wait 3s");
        Do(loaded, "wait 3s");
        Assert.Equal((3, 1), Place(runner, "pb-camp.market.clerk"));
        Assert.Equal(SaveFile.ToJson(runner.State, set), SaveFile.ToJson(loaded.State, set));
    }

    [Theory]
    [InlineData("\"movement\": \"patrol\", \"waypoints\": [[3, 0]]", "wait 3s")]
    [InlineData("\"movement\": \"chase\", \"chase_range\": 9", "wait 3s")]
    [InlineData("\"movement\": \"still\"", "step east;wait 1s;step east;wait 1s;step east;wait 1s")]
    public void SomeoneStartsTalkingOnceWhenTheyAndThePartyMeet(string moves, string orders)
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, people: $$"""
            { "id": "herald", "name": "Herald", "position": { "at": [6, 0] }, "services": { "talk": "greet" }, "behavior": { "body": "person", "on_contact": true, {{moves}} } }
            """);
        CampaignRunner runner = Start(set);
        string said = string.Join('\n', orders.Split(';').Select(order => Do(runner, order)));
        Assert.Equal(2, said.Split("Good day.").Length);
        (int x, int y) = Place(runner, "pb-camp.market.herald");
        Assert.Equal(1, Math.Abs(x - runner.State.X) + Math.Abs(y - runner.State.Y));
    }

    [Fact]
    public void WhoeverDiesLiesWhereTheyFellUntilTheirTimeIsUp()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, people: $$"""
            { "id": "oda", "name": "Oda", "position": { "at": [3, 0] }, "vitals": { "tracks": { "hp": { "current": 1 } } }, "belongings": { "pack": ["hammer", "potion"] }{{Fighting}} }
            """);
        CampaignRunner runner = Start(set);
        List<PlayFact> facts = [.. runner.Execute("act poke at oda", DeterministicRandom.Shared), .. runner.Execute("wait 200ms", DeterministicRandom.Shared)];
        Assert.Equal(["attack", "kill"], facts.OfType<FaultFact>().Select(fault => fault.FaultKind));
        Assert.True(Who(runner, Oda).Durable.Dead);
        Assert.Equal((3, 0), Place(runner, Oda));
        runner = Reload(set, runner);
        Assert.False(Bodies(runner).ContainsKey(Oda));
        Assert.Equal("oda corpse", Say(runner, "near 3 0"));

        // Revived, she gets up where she lay, is the same person and goes on.
        Do(runner, "raise");
        Do(runner, "wait 100ms");
        Assert.Equal((3, 0), (Bodies(runner)[Oda].X, Bodies(runner)[Oda].Y));
        Assert.Equal(["hammer", "potion"], Who(runner, Oda).Pack.Copies.Select(copy => copy.Item.Id));

        // Killed again and left, her body is gone and she is on no map. What she had can't come back with a second Oda.
        Do(runner, "slay");
        Do(runner, "wait 100ms");
        Do(runner, "loot oda");
        Assert.Empty(Who(runner, Oda).Pack.Copies);
        Do(runner, "wait 6s");
        Assert.Null(Who(runner, Oda).Position);
        runner = Reload(set, runner);
        Do(runner, "wait 1s");
        Assert.Equal(["party"], Bodies(runner).Keys);
        Assert.Null(Who(runner, Oda).Position);
    }

    [Fact]
    public void WhoeverIsOnlyDownStaysThereAndGetsUpWhenHealed()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, dead: "never", people: $$"""
            { "id": "oda", "name": "Oda", "position": { "at": [3, 0] }, "vitals": { "tracks": { "hp": { "current": 1 } } }, "belongings": { "pack": ["hammer"] }{{Fighting}} }
            """);
        CampaignRunner runner = Start(set);
        Do(runner, "act poke at oda");
        Do(runner, "wait 10s");
        Assert.False(Who(runner, Oda).Durable.Dead);
        Assert.Equal((3, 0), Place(runner, Oda));
        Assert.Equal(["hammer"], Who(runner, Oda).Pack.Copies.Select(copy => copy.Item.Id));
        Assert.False(Bodies(runner).ContainsKey(Oda));

        Do(runner, "mend");
        Do(runner, "wait 100ms");
        Assert.True(Bodies(runner).ContainsKey(Oda));
    }

    /// <summary>Where nobody's body can be searched, whoever is only down lies there without one, and the dead are gone.</summary>
    [Theory]
    [InlineData("self.hp <= 0", true)]
    [InlineData("never", false)]
    public void WhereBodiesDontStayTheFallenHaveNone(string rule, bool dead)
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, dead: rule, corpseMs: 0, people: $$"""
            { "id": "oda", "name": "Oda", "position": { "at": [3, 0] }, "vitals": { "tracks": { "hp": { "current": 1 } } }{{Fighting}} }
            """);
        CampaignRunner runner = Start(set);
        Assert.Contains($"{Oda} fell", Do(runner, "act poke at oda") + Do(runner, "wait 200ms"), StringComparison.Ordinal);
        runner = Reload(set, runner);
        Do(runner, "wait 200ms");
        Assert.Equal(["party"], Bodies(runner).Keys);
        Assert.Equal((dead, dead), (Who(runner, Oda).Durable.Dead, Who(runner, Oda).Position is null));
        Do(runner, "raise");
        Do(runner, "mend");
        Do(runner, "wait 100ms");
        Assert.Equal(!dead, Bodies(runner).ContainsKey(Oda));
    }

    [Fact]
    public void PeopleKeepTheirPlaceWhileThePartyIsAwayAndMoveWhenPlaced()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, people: """
            { "id": "watch", "name": "Watch", "position": { "at": [5, 0] }, "behavior": { "body": "person", "movement": "patrol", "waypoints": [[7, 0], [4, 0]] } },
            { "id": "cat", "name": "Cat", "position": { "at": [6, 1] }, "behavior": { "body": "person" } }
            """);
        CampaignRunner runner = Start(set);
        Do(runner, "wait 700ms");
        (int, int) left = Place(runner, "pb-camp.market.watch");
        Assert.NotEqual((5, 0), left);

        Do(runner, "go-down");
        Assert.Empty(runner.State.Domains is var domains ? TacticsDomain.StateOf(domains).Areas["pb-camp:market"].Values.Where(body => body.IsPerson) : []);
        Do(runner, "wait 5s");
        Assert.Equal(left, Place(runner, "pb-camp.market.watch"));
        runner = Reload(set, runner);
        Do(runner, "go-up");
        Do(runner, "wait 50ms");
        Assert.Equal(left, (Bodies(runner)["pb-camp.market.watch"].X, Bodies(runner)["pb-camp.market.watch"].Y));

        // A script moves the cat. Its body goes along, whoever stands there already, and leaves with it.
        Assert.Equal("cat body cat character", Say(runner, "near 6 1"));
        Say(runner, "carry 3 1");
        Assert.Equal("cat character", Say(runner, "near 3 1"));
        Do(runner, "wait 50ms");
        Assert.Equal((3, 1), (Bodies(runner)["pb-camp.market.cat"].X, Bodies(runner)["pb-camp.market.cat"].Y));
        Assert.Equal("cat body cat character", Say(runner, "near 3 1"));
        Say(runner, "banish");
        Assert.False(Bodies(runner).ContainsKey("pb-camp.market.cat"));
        Assert.Equal("", Say(runner, "near 3 1"));
    }

    [Fact]
    public void TheAreaCanSayWhatBodyItsPeopleHave()
    {
        const string wanderer = """{ "id": "cat", "name": "Cat", "position": { "at": [5, 1] }, "behavior": { "movement": "wander" } }""";
        using TempModules without = new();
        ModuleDiagnostic problem = Assert.Single(Load(without, people: wanderer).Diagnostics);
        Assert.EndsWith(".behavior.movement", problem.JsonPath, StringComparison.Ordinal);
        Assert.Contains("behavior.body", problem.Message, StringComparison.Ordinal);

        using TempModules scratch = new();
        ModuleSet set = Load(scratch, tactics: "\"people\": { \"body\": \"person\", \"behavior\": \"defend\" },", people: wanderer);
        CampaignRunner runner = Start(set);
        Do(runner, "wait 1s");
        TacticalBody body = Bodies(runner)["pb-camp.market.cat"];
        Assert.Equal("day", body.Mind!.State);
        Assert.NotEqual((5, 1), (body.X, body.Y));
    }

    /// <summary>The cat goes after the watch on their rounds, then after the player's party, into other areas too, until told to stay.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SomeoneInABodyWalksAfterWhomTheyFollow(bool continuous)
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, continuous: continuous, people: """
            { "id": "watch", "name": "Watch", "position": { "at": [5, 1] }, "behavior": { "body": "person", "movement": "patrol", "waypoints": [[7, 1], [2, 1]] } },
            { "id": "cat", "name": "Cat", "position": { "at": [0, 1] }, "behavior": { "body": "person" } }
            """);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = Start(set, continuous ? new EngineSpatialBackend(engine.Spatial) : null);
            Do(runner, "follow pb-camp.market.watch");
            HashSet<int> walked = [];
            for (int step = 0; step < 40; step++)
            {
                Do(runner, "wait 250ms");
                (int x, int y) = Place(runner, "pb-camp.market.cat");
                walked.Add(x);
                if (step > 16)
                {
                    (int X, int Y) watch = Place(runner, "pb-camp.market.watch");
                    Assert.True(Math.Abs(watch.X - x) + Math.Abs(watch.Y - y) <= 3, $"step {step}: the cat at {(x, y)}, the watch at {watch}");
                }
            }

            Assert.True(walked.Count >= 4, string.Join(' ', walked));
            Do(runner, "follow pb-camp.hero");
            Do(runner, "go-down");
            Do(runner, "wait 1s");
            Assert.Contains("pb-camp:cellar", Do(runner, "whereis"), StringComparison.Ordinal);
            runner = Reload(set, runner, continuous ? new EngineSpatialBackend(engine.Spatial) : null);
            Do(runner, "go-up");
            Do(runner, "wait 1s");
            Assert.Contains("pb-camp:market", Do(runner, "whereis"), StringComparison.Ordinal);
            Assert.Contains("pb-camp.market.cat", Bodies(runner).Keys);
            Do(runner, "follow");
            Do(runner, "go-down");
            Do(runner, "wait 1s");
            Assert.Contains("pb-camp:market", Do(runner, "whereis"), StringComparison.Ordinal);
        });
    }

    [Fact]
    public void InAContinuousAreaPeopleWalkToo()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, continuous: true, people: """
            { "id": "watch", "name": "Watch", "position": { "at": [4, 6] }, "behavior": { "body": "person", "movement": "patrol", "waypoints": [[12, 6], [4, 6]] } },
            { "id": "herald", "name": "Herald", "position": { "at": [12, 2] }, "services": { "talk": "greet" }, "behavior": { "body": "person", "on_contact": true, "movement": "chase", "chase_range": 30 } }
            """);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = Start(set, new EngineSpatialBackend(engine.Spatial));
            double farthest = 0;
            string said = "";
            for (int step = 0; step < 40; step++)
            {
                said += Do(runner, "wait 250ms");
                CharacterPosition watch = Who(runner, "pb-camp.market.watch").Position!;
                farthest = Math.Max(farthest, watch.Point!.Value.X);
                Assert.Equal(Bodies(runner)["pb-camp.market.watch"].WorldX, watch.Point.Value.X);
            }

            Assert.True(farthest > 11.5, $"{farthest}");
            Assert.Equal(2, said.Split("Good day.").Length);

            CampaignRunner loaded = Reload(set, runner, new EngineSpatialBackend(engine.Spatial));
            Do(runner, "wait 2s");
            Do(loaded, "wait 2s");
            Assert.Equal(SaveFile.ToJson(runner.State, set), SaveFile.ToJson(loaded.State, set));
        });
    }

    private static Character Who(CampaignRunner runner, string id) => runner.State.Characters.AllCharacters.Find(id)!;

    private static (int X, int Y) Place(CampaignRunner runner, string id) => (Who(runner, id).Position!.X, Who(runner, id).Position!.Y);

    private static SortedDictionary<string, TacticalBody> Bodies(CampaignRunner runner) =>
        TacticsDomain.StateOf(runner.State.Domains).Areas[runner.State.Area.QualifiedId];

    private static string Do(CampaignRunner runner, string command) =>
        string.Join('\n', runner.Execute(command, DeterministicRandom.Shared).Select(fact => fact is TextFact said ? said.Text : fact.Describe()));

    private static string Say(CampaignRunner runner, string command) =>
        string.Join('\n', runner.Execute(command, DeterministicRandom.Shared).OfType<ScriptSaidFact>().Select(fact => fact.Text));

    private static CampaignRunner Start(ModuleSet set, ISpatialBackend? spatial = null)
    {
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics));
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 3)) { SpatialBackend = spatial };
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static CampaignRunner Reload(ModuleSet set, CampaignRunner runner, ISpatialBackend? spatial = null)
    {
        List<ModuleDiagnostic> problems = [];
        CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "save.json", set, problems);
        Assert.Empty(problems);
        return new CampaignRunner(set.Rules!, state!) { SpatialBackend = spatial };
    }

    private static ModuleSet Load(
        TempModules scratch,
        string ruleset = "pb-rules",
        string track = "hp",
        string people = "",
        string body = "",
        string dead = "self.hp <= 0",
        string tactics = "",
        bool continuous = false,
        int corpseMs = 5000)
    {
        bool own = ruleset == "pb-rules";
        if (own)
        {
            scratch.Module(ruleset, "ruleset");
            scratch.Write($"{ruleset}/rules.json", $$"""
                [
                  { "type": "attribute", "id": "wit", "name": "Wit", "min": 1, "max": 20, "default": 10 },
                  { "type": "currency", "id": "coin", "name": "Coin" },
                  { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
                  { "type": "track", "id": "hp", "name": "Health", "min": "0", "max": "10" },
                  {
                    "type": "combat", "id": "fight", "name": "Fight", "round_seconds": 3, "track": "hp", "defeated": "self.hp <= 0", "dead": "{{dead}}",
                    "initiative": "self.wit", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                    "budget": [{ "id": "action", "per_turn": 1 }]
                  }
                ]
                """);
        }

        else
        {
            ServicesTests.CopyWithCoin(scratch, ruleset);
        }

        string lead = people.Contains("\"oda\"", StringComparison.Ordinal) ? "market.oda" : "hero";
        string extends = own ? "" : $"\"extends\": \"{ruleset}:{body}\", ";
        scratch.Module("pb-art", "assets");
        string campaignPath = scratch.Module("pb-camp", "campaign", requires: TempModules.Require(ruleset, "^0.1.0") + ", " + TempModules.Require("pb-art", "^0.1.0"));
        scratch.Manifest("pb-camp", $$"""
            { "format": 1, "id": "pb-camp", "kind": "campaign", "version": "0.1.0", "title": "Market",
              "requires": [{ "id": "{{ruleset}}", "version": "^0.1.0" }, { "id": "pb-art", "version": "^0.1.0" }],
              "provenance": "Test.", "scripts": { "files": ["scripts/market.ts"] } }
            """);
        scratch.Write("pb-camp/scripts/out/market.js", $$"""
            const oda = "{{Oda}}", cat = "pb-camp.market.cat";
            on("tactics.member_damaged", (hit) => {
              const potion = hit.member === oda && items_in(`character:${oda}`).find(copy => copy.id === "pb-camp:potion");
              if (!potion) return;
              op({ op: "apply", creature: oda, do: { op: "take_item", place: potion.place } });
              op({ op: "apply", creature: oda, do: { op: "heal", track: "{{ruleset}}:{{track}}", amount: "1" } });
            });
            on("tactics.body_defeated", (fallen) => say(`${fallen.body} fell`));
            command("peace", () => op({ op: "set_attitude", character: oda, toward: "party", attitude: "neutral" }));
            command("hire", () => op({ op: "run_event", event: "pb-camp:hire" }));
            command("part", () => op({ op: "run_event", event: "pb-camp:part" }));
            command("noon", () => op({ op: "advance_time", hours: 12 }));
            command("raise", () => op({ op: "apply", creature: oda, do: { op: "revive" } }));
            command("mend", () => op({ op: "apply", creature: oda, do: { op: "heal", track: "{{ruleset}}:{{track}}", amount: "1" } }));
            command("slay", () => op({ op: "apply", creature: oda, do: { op: "kill" } }));
            command("go-down", () => op({ op: "run_event", event: "pb-camp:down" }));
            command("go-up", () => op({ op: "run_event", event: "pb-camp:up" }));
            command("carry", (words) => op({ op: "set_position", character: cat, position: { area: "pb-camp:market", at: [Number(words[1]), Number(words[2])] } }));
            command("follow", (words) => op({ op: "set_behavior", character: cat, follow: words[1] ?? "" }));
            command("whereis", () => say(character(cat).position.area));
            command("banish", () => op({ op: "set_position", character: cat, position: null }));
            command("near", (words) => {
              const things = world.nearby([Number(words[1]), Number(words[2])], 0.5).filter(thing => thing.kind !== "party");
              say(things.map(thing => `${thing.id.split(".").pop()} ${thing.kind}`).join(" "));
            });
            """);
        string market = continuous
            ? """
              "continuous": { "bounds": { "min": [0, 0, -2], "max": [20, 10, 8] }, "eye_height": 1.5, "geometry": { "floor_z": 0.0 } },
              """
            : """
              "map": ["+--+--+--+--+--+--+--+--+", "|                       |", "+  +  +  +  +  +  +  +  +", "|                       |", "+--+--+--+--+--+--+--+--+"],
              """;
        scratch.Write("pb-camp/camp.json", $$"""
            [
              { "type": "item", "id": "potion", "name": "Potion", "kind": "gear", "cost": 4, "currency": "{{ruleset}}:coin", "weight": 1 },
              { "type": "item", "id": "hammer", "name": "Hammer", "kind": "gear", "cost": 9, "currency": "{{ruleset}}:coin", "weight": 1 },
              { "type": "event", "id": "greet", "kind": "text", "text": "Good day." },
              { "type": "event", "id": "hire", "kind": "join", "character": "{{lead}}" },
              { "type": "event", "id": "part", "kind": "dismiss", "character": "{{lead}}" },
              { "type": "event", "id": "down", "kind": "teleport", "area": "cellar", "entry": "start" },
              { "type": "event", "id": "up", "kind": "teleport", "area": "market", "entry": "start" },
              { "type": "body", "id": "hero_body", "name": "Hero", "faction": "party", "step_ms": 300, "turn_ms": 100, "actions": ["poke"] },
              { "type": "body", "id": "person", "name": "Person", "faction": "folk", "step_ms": 300, "turn_ms": 100, "move_speed": 3, "actions": ["poke"] },
              { "type": "timed_action", "id": "poke", "name": "Poke", "windup_ms": "100", "recovery_ms": "100", "cooldown_ms": "900", "target": { "shape": "line", "range": 1 },
                "hit": [{ "op": "damage", "track": "{{ruleset}}:{{track}}", "amount": "1" }] },
              { "type": "tactical_behavior", "id": "defend", "name": "Defend", "sight": 9, "view": "around", "start": "day", "states": {
                "day": { "do": "patrol", "to": [{ "state": "fight", "when": "behavior.foes_seen > 0" }] },
                "fight": { "do": "chase", "act": "poke", "to": [{ "state": "day", "when": "behavior.foes_seen == 0" }] } } },
              {
                "type": "area", "id": "market", "name": "Market", "clock": { "mode": "real_time" },
                {{market}}
                "characters": [
                  {{people}}
                ],
                "entries": { "start": { "at": [2, {{(continuous ? 2 : 0)}}], "facing": "east" } }
              },
              {
                "type": "area", "id": "cellar", "name": "Cellar", "clock": { "mode": "real_time" },
                "map": ["+--+--+--+--+", "|           |", "+--+--+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "tactics", "id": "market_tactics", "area": "market", "corpse_ttl_ms": {{corpseMs}}, {{tactics}}
                "factions": { "party": { "hostile_to": ["brutes"] }, "folk": {} },
                "bodies": [{ "id": "party", "body": "hero_body", "party": true }]
              },
              { "type": "character", "id": "hero", {{extends}}"name": "Hero"{{(own ? ", \"vitals\": { \"tracks\": { \"hp\": { \"current\": 10 } } }" : "")}} },
              {
                "type": "campaign", "id": "camp", "name": "Market", "clock": { "mode": "real_time", "step_ms": 50 },
                "start": { "area": "market", "entry": "start" }, "party": { "min": 1, "max": 3 }, "inventory": { "shared": false }, "starting_party": ["hero"]
              }
            ]
            """);
        return ModuleLoader.Load(campaignPath, [scratch.Root]);
    }
}
