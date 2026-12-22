using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>The character model's walkthroughs about groups, and about the player without one (#12112).</summary>
public sealed class PartyWalkthroughTests
{
    private const string Crew = "pw-camp.party.crew";

    public static TheoryData<string, string, string> Rulesets => new()
    {
        { "classic", "ogre", "hit_points" },
        { "fate-condensed", "thug", "physical_stress" },
    };

    /// <summary>Walkthrough 5: a crew of three is hurt once each, leaves the map, and comes back as the same three.</summary>
    [Theory]
    [MemberData(nameof(Rulesets))]
    public void ACrewLeavesTheMapAndComesBackAsItWas(string ruleset, string body, string track)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, ruleset, body, track);
        Do(runner, "gather");
        Do(runner, "load");
        Assert.Equal("pw-camp:sluice 1,1,1", Say(runner, "crew"));
        Assert.Equal("3,3,3", Say(runner, "health"));

        // One pulse finds each of them once, and the party besides them isn't hurt as well.
        Do(runner, "pulse 1");
        Assert.Equal("2,2,2", Say(runner, "health"));
        Do(runner, "daze");
        Do(runner, "unload");
        Do(runner, "off");
        runner = Reload(set, runner);
        Assert.Equal(("null ,,", "2,2,2", "", "pw-camp:gate"), (Say(runner, "crew"), Say(runner, "health"), Say(runner, "holds mira"), Say(runner, "floor 1")));
        Do(runner, "pulse 1");
        Assert.Equal("2,2,2", Say(runner, "health"));

        Assert.Equal("dazed", Say(runner, "state mira"));
        Do(runner, "hours 2");
        Do(runner, "to tollhouse 1");
        runner = Reload(set, runner);
        Assert.Equal(("pw-camp:tollhouse 1,1,1", "2,2,2", "", "pw-camp:gate"), (Say(runner, "crew"), Say(runner, "health"), Say(runner, "state mira"), Say(runner, "floor 1")));
        Assert.Equal("pw-camp.porter.mira pw-camp.porter.osk pw-camp.porter.tomas", Say(runner, "names"));
        Assert.Equal(3, runner.State.Characters.AllCharacters.All.Count(character => character.Template?.Id == "porter"));
    }

    /// <summary>Walkthrough 5 with a split: whoever leaves stays where the party was, and the others go on with what it carries in common.</summary>
    [Theory]
    [MemberData(nameof(Rulesets))]
    public void OneWhoLeavesTheCrewStaysAndTheOthersTravelOnWithTheStash(string ruleset, string body, string track)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, ruleset, body, track);
        Do(runner, "gather");
        Do(runner, "stock");
        Do(runner, "to tollhouse 2");
        Do(runner, "part mira");
        Do(runner, "to sluice 3");
        runner = Reload(set, runner);
        Assert.Equal(("pw-camp:sluice 3,3", "pw-camp:tollhouse 2", "pw-camp:rope 5", ""), (Say(runner, "crew"), Say(runner, "where mira"), Say(runner, "stash"), Say(runner, "holds mira")));

        // The last to leave ends it, and what it held in common is put down there.
        Do(runner, "part osk");
        Do(runner, "part tomas");
        Assert.Equal("gone", Say(runner, "crew"));
        Assert.Equal("pw-camp:rope", Say(runner, "floor 3"));
    }

    /// <summary>Walkthrough 5 with a death: a party that leaves its dead leaves the body and its belongings, and what happens to it later doesn't reach them.</summary>
    [Theory]
    [MemberData(nameof(Rulesets))]
    public void ACrewThatLeavesItsDeadGoesOnWithoutThem(string ruleset, string body, string track)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, ruleset, body, track);
        Do(runner, "gather");
        Do(runner, "load");
        Do(runner, "stock");
        Do(runner, "leave-dead");
        Assert.Contains("mira died", Say(runner, "kill mira"), StringComparison.Ordinal);
        Assert.Equal("pw-camp.porter.osk pw-camp.porter.tomas", Say(runner, "names"));
        Do(runner, "to tollhouse 1");
        runner = Reload(set, runner);
        Assert.Equal(("pw-camp:tollhouse 1,1", "pw-camp:sluice 1", "pw-camp:gate", "pw-camp:rope 5"), (Say(runner, "crew"), Say(runner, "where mira"), Say(runner, "holds mira"), Say(runner, "stash")));

        // What happens to the crew doesn't happen to her.
        Do(runner, "bless");
        Assert.Equal(("", "dazed"), (Say(runner, "state mira"), Say(runner, "state osk")));

        Do(runner, "loot");
        Assert.Equal(("", "pw-camp:gate"), (Say(runner, "holds mira"), Say(runner, "holds hero")));
        Do(runner, "raise mira");
        runner = Reload(set, runner);
        Assert.Equal(("false", "", "pw-camp:gate"), (Say(runner, "dead mira"), Say(runner, "holds mira"), Say(runner, "holds hero")));
    }

    /// <summary>A party that carries its dead keeps them, and lies there whole when nobody stands.</summary>
    [Fact]
    public void ACrewThatCarriesItsDeadTakesThemAlong()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        Do(runner, "gather");
        Do(runner, "kill mira");
        Do(runner, "to tollhouse 1");
        runner = Reload(set, runner);
        Assert.Equal(("pw-camp:tollhouse 1,1,1", "true"), (Say(runner, "crew"), Say(runner, "dead mira")));
    }

    /// <summary>The player's party leaves its dead too, even where that takes it below the size the campaign lets it part to.</summary>
    [Fact]
    public void ThePlayersPartyLeavesItsDeadBelowItsMinimum()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch, player: "\"party\": { \"min\": 2, \"max\": 3 }, \"starting_party\": [\"hero\", \"porter\"]");
        Do(runner, "leave-our-dead");
        Assert.Contains("minimum", Say(runner, "part-from pw-camp.porter"), StringComparison.Ordinal);
        Do(runner, "take-gate-as pw-camp.porter");
        Do(runner, "kill-one pw-camp.porter");
        Assert.Equal(["pw-camp.hero"], runner.State.Party.Select(member => member.Id));
        Assert.Equal(("pw-camp:sluice 0", "pw-camp:gate"), (Say(runner, "where-one pw-camp.porter"), Say(runner, "holds-one pw-camp.porter")));
    }

    /// <summary>A party that can't be made leaves nothing behind: nobody has moved, and its key can still be used.</summary>
    [Fact]
    public void ARefusedPartyIsNeverMade()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        Do(runner, "gather");
        int parties = runner.State.Characters.AllCharacters.Parties.Count();
        Assert.Contains("minimum", Say(runner, "divide pw-camp.porter.mira pw-camp.hero"), StringComparison.Ordinal);
        Assert.Contains("twice", Say(runner, "divide pw-camp.porter.mira pw-camp.porter.mira"), StringComparison.Ordinal);
        Assert.Contains("isn't one of its members", Say(runner, "split-under pw-camp.hero pw-camp.porter.mira"), StringComparison.Ordinal);
        Assert.Equal(parties, runner.State.Characters.AllCharacters.Parties.Count());
        Assert.Equal("pw-camp:sluice 1,1,1", Say(runner, "crew"));
        Do(runner, "divide pw-camp.porter.mira pw-camp.porter.osk");
        Assert.Equal(("pw-camp:sluice 1,1", "pw-camp:sluice 1"), (Say(runner, "splinter"), Say(runner, "crew")));
    }

    /// <summary>Whoever goes straight from a party that travels together to another brings the place they were at.</summary>
    [Fact]
    public void WhoeverChangesPartiesComesFromWhereTheyWere()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        Do(runner, "gather");
        Do(runner, "to tollhouse 2");
        Do(runner, "split-apart pw-camp.porter.mira");
        Do(runner, "join-splinter pw-camp.porter.osk");
        Assert.Equal(("null 2,2", "pw-camp:tollhouse 2"), (Say(runner, "splinter"), Say(runner, "crew")));
        Assert.Equal("pw-camp:tollhouse 2", Say(runner, "where osk"));
    }

    /// <summary>Walkthrough 3: three wolves travel as one body, share what a kill is worth, and one of them joins the player.</summary>
    [Fact]
    public void AWolfPackCrossesAreasSharesAKillAndLosesOneToThePlayer()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        Assert.Equal("pw-camp:tollhouse 0,0,0", Say(runner, "pack"));
        Do(runner, "loose sluice 3");
        List<PlayFact> hunt = runner.Execute("wait 8s", DeterministicRandom.Shared);
        Assert.True(Dead(runner, "pw-camp.sluice.sheep"), string.Join('\n', hunt.Select(fact => fact.Describe())));
        Assert.Equal([10m, 10m, 10m], Pack(runner).Select(wolf => wolf.Experience));
        Assert.Equal(0m, runner.State.Party[0].Experience);

        string wolf = Pack(runner)[1].Id;
        Do(runner, $"tame {wolf}");
        runner = Reload(set, runner);
        Assert.Equal(["pw-camp.hero", wolf], runner.State.Party.Select(member => member.Id));
        Assert.Equal(10m, runner.State.Party[1].Experience);
        Assert.Equal(2, Pack(runner).Length);
        Assert.Equal(3, runner.State.Characters.AllCharacters.All.Count(character => character.Template?.Id == "wolf"));
    }

    /// <summary>Walkthrough 9: of two guards in one patrol, the one who owes the traveler something doesn't attack, whatever becomes of the patrol.</summary>
    [Fact]
    public void AGuardWhoOwesTheTravelerSparesThemThroughFormationRecruitingAndALoad()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        Do(runner, "watch");
        Assert.Equal("neutral hostile", Say(runner, "feelings"));
        Assert.Equal(["pw-camp.bram"], Attackers(runner));

        Do(runner, "line");
        Assert.Equal(["pw-camp.bram"], Attackers(runner));
        Do(runner, "tame pw-camp.anna");
        runner = Reload(set, runner);
        Assert.Equal("neutral hostile", Say(runner, "feelings"));
        Assert.Equal(["pw-camp.bram"], Attackers(runner));

        // Out of the party again, she still remembers.
        Do(runner, "part-from pw-camp.anna");
        runner = Reload(set, runner);
        Assert.Equal("neutral hostile", Say(runner, "feelings"));
    }

    /// <summary>Walkthrough 6: with one character and no party, items, conditions, scripts, fights and saves work the same way.</summary>
    [Fact]
    public void TheOneCharacterThePlayerPlaysNeedsNoParty()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, player: "\"player\": \"hero\"");
        Assert.Null(runner.State.Characters.PlayerParty);
        Assert.Equal("[] pw-camp.hero", Say(runner, "me"));
        Assert.Contains("refused", Say(runner, "tame-anyone"), StringComparison.Ordinal);

        Do(runner, "take-gate");
        Do(runner, "daze-me");
        runner = Reload(set, runner);
        Assert.Null(runner.State.Characters.PlayerParty);
        Assert.Equal(("pw-camp:gate", "dazed"), (Say(runner, "holds hero"), Say(runner, "state hero")));
        Do(runner, "hours 2");
        Assert.Equal("", Say(runner, "state hero"));

        runner = new CampaignRunner(set.Rules!, runner.State) { DefaultCombatControl = CombatControlMode.Manual };
        string brawl = Say(runner, "brawl");
        Assert.True(runner.State.PendingCombat is not null, brawl);
        Assert.Contains(runner.Fights.ObserveCombat(DeterministicRandom.Shared)!.Combatants, fighter => fighter.Id == "pw-camp.hero");
    }

    /// <summary>
    /// What defeat costs is the module's to say: the party wakes two hours later as hungry as it was, and what was to run
    /// out in that time has. All of it is so when the place they wake in is entered (#12094).
    /// </summary>
    [Theory]
    [InlineData("\"party\": { \"min\": 1, \"max\": 3 }, \"starting_party\": [\"hero\"]")]
    [InlineData("\"player\": \"hero\"")]
    public void ADefeatedPartyWakesWithWhatTheHookLeavesIt(string player)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, player: player);
        Do(runner, "starve");
        Do(runner, "ail");
        Do(runner, "terms costly");
        string told = Fall(runner);
        Assert.Contains("woke in pw-camp:tollhouse hp 2 food 4 with curse,long,owing after 2 h", told, StringComparison.Ordinal);
        Assert.Contains("defeated respawned", told, StringComparison.Ordinal);
        Assert.InRange(MsLeft(runner), 3_599_000, 3_600_000);

        runner = Reload(set, runner);
        Assert.Equal(("pw-camp:tollhouse", 2m, 4m), (runner.State.Area.QualifiedId, runner.State.Party[0].Tracks["hp"].Current, runner.State.Party[0].Tracks["food"].Current));
        Assert.InRange(MsLeft(runner), 3_599_000, 3_600_000);
    }

    [Fact]
    public void AHookThatNamesOnlyAPlaceRestoresEverything()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        Do(runner, "starve");
        Do(runner, "ail");
        Do(runner, "terms plain");
        Assert.Contains("woke in pw-camp:tollhouse hp 10 food 10 with  after 0 h", Fall(runner), StringComparison.Ordinal);
    }

    /// <summary>An answer that can't be followed is told, and the defeat stands.</summary>
    [Theory]
    [InlineData("nowhere", "'pw-camp:moon/start' is no area and entry")]
    [InlineData("nothing", "nobody could stand")]
    [InlineData("typo", "vigour")]
    [InlineData("shapeless", "pass_ms")]
    public void AnAnswerThatCannotBeFollowedLetsTheDefeatStand(string terms, string problem)
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch);
        Do(runner, $"terms {terms}");
        string told = Fall(runner);
        Assert.True(told.Contains(problem, StringComparison.Ordinal), told);
        Assert.True(runner.State.Ended);
    }

    private static string Fall(CampaignRunner runner) => Say(runner, "fall") + "\n" + Say(runner, "wait 1s");

    private static long MsLeft(CampaignRunner runner)
    {
        Character hero = runner.State.Party[0];
        Definition condition = hero.Conditions.Single(one => one.Id == "long");
        Assert.True(hero.ActiveConditions.TryGetExpiryMs(condition, out long at));
        return at - runner.State.Time.GameMs;
    }

    private static Character[] Pack(CampaignRunner runner) => [.. runner.State.Characters.AllCharacters.FindParty("pw-camp.pack")!.Members];

    private static bool Dead(CampaignRunner runner, string id) => runner.State.Characters.AllCharacters.Find(id)!.Durable.Dead;

    private static string[] Attackers(CampaignRunner runner) =>
        [.. runner.Execute("wait 2s", DeterministicRandom.Shared).OfType<BodyHitFact>().Where(hit => hit.Struck == "party").Select(hit => hit.ByActor!).Distinct()];

    private static void Do(CampaignRunner runner, string command)
    {
        foreach (PlayFact fact in runner.Execute(command, DeterministicRandom.Shared))
        {
            Assert.False(fact is ScriptRefusedFact or ScriptFailedFact or RefusedFact, $"{command}: {fact.Describe()}");
        }
    }

    private static string Say(CampaignRunner runner, string command) =>
        string.Join('\n', runner.Execute(command, DeterministicRandom.Shared).Select(fact => fact is ScriptSaidFact said ? said.Text : fact.Describe()));

    private static CampaignRunner Reload(ModuleSet set, CampaignRunner runner)
    {
        List<ModuleDiagnostic> problems = [];
        CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "save.json", set, problems);
        Assert.Empty(problems);
        return new CampaignRunner(set.Rules!, state!);
    }

    private static (ModuleSet Set, CampaignRunner Runner) Start(
        TempModules scratch,
        string ruleset = "pw-rules",
        string body = "",
        string track = "hp",
        string player = "\"party\": { \"min\": 1, \"max\": 3 }, \"starting_party\": [\"hero\"]")
    {
        bool own = ruleset == "pw-rules";
        if (own)
        {
            scratch.Module(ruleset, "ruleset");
            scratch.Write($"{ruleset}/rules.json", """
                [
                  { "type": "attribute", "id": "wit", "name": "Wit", "min": 1, "max": 20, "default": 10 },
                  { "type": "currency", "id": "coin", "name": "Coin" },
                  { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
                  { "type": "track", "id": "hp", "name": "Health", "min": "0", "max": "10" },
                  { "type": "track", "id": "food", "name": "Food", "min": "0", "max": "10" },
                  { "type": "class", "id": "beast", "name": "Beast", "levels": [{ "xp": 0 }, { "xp": 50 }] },
                  { "type": "formation", "id": "line", "name": "Line", "positions": [{ "at": [0, 0] }, { "at": [1, 0] }, { "at": [2, 0] }] },
                  { "type": "action", "id": "slap", "name": "Slap", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "amount": "1" }] },
                  {
                    "type": "combat", "id": "fight", "name": "Fight", "round_seconds": 3, "track": "hp", "defeated": "self.hp <= 0", "dead": "self.hp <= 0",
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

        scratch.Write($"{ruleset}/fire.json", $$"""{ "type": "stimulus", "id": "fire", "name": "Fire", "default_track": "{{track}}" }""");
        string extends = own ? "" : $"\"extends\": \"{ruleset}:{body}\", ";
        string health = $"\"vitals\": {{ \"tracks\": {{ \"{track}\": {{ \"current\": 3, \"max\": 3 }} }} }}";
        scratch.Module("pw-art", "assets");
        string campaignPath = scratch.Module("pw-camp", "campaign", requires: TempModules.Require(ruleset, "^0.1.0") + ", " + TempModules.Require("pw-art", "^0.1.0"));
        scratch.Manifest("pw-camp", $$"""
            { "format": 1, "id": "pw-camp", "kind": "campaign", "version": "0.1.0", "title": "Works",
              "requires": [{ "id": "{{ruleset}}", "version": "^0.1.0" }, { "id": "pw-art", "version": "^0.1.0" }],
              "provenance": "Test.", "scripts": { "files": ["scripts/works.ts"], "state": { "terms": "" } } }
            """);
        scratch.Write("pw-camp/scripts/out/works.js", $$"""
            const crew = "{{Crew}}", names = ["mira", "osk", "tomas"];
            const id = (word) => word === "hero" ? "pw-camp.hero" : `pw-camp.porter.${word}`;
            const at = (area, x) => ({ area: `pw-camp:${area}`, at: [Number(x), 0] });
            const last = (qualified) => qualified.split(":").pop();
            const states = (who) => character(who).vitals.conditions.map(last).sort();
            const holding = (place) => items_in(place).map((copy) => copy.id).join(" ");
            const standing = (group) => `${group.position ? group.position.area : null} ${group.members.map((one) => one.position ? one.position.x : null).join(",")}`;
            command("gather", () => {
              for (const name of names) op({ op: "create_character", definition: "pw-camp:porter", key: name });
              op({ op: "create_party", key: "crew", name: "Crew", members: names.map(id), position: at("sluice", 1) });
            });
            command("crew", () => say(party_exists(crew) ? standing(party(crew)) : "gone"));
            command("names", () => say(party(crew).members.map((one) => one.id).sort().join(" ")));
            command("health", () => say(party(crew).members.map((one) => one.vitals.tracks["{{track}}"].current).join(",")));
            command("load", () => op({ op: "apply", creature: id("mira"), do: { op: "give_item", item: "pw-camp:gate" } }));
            command("stock", () => {
              op({ op: "apply", do: { op: "give_item", item: "pw-camp:rope", place: `party:${crew}` } });
              op({ op: "apply", do: { op: "give_currency", currency: "{{ruleset}}:coin", amount: "5", place: `party:${crew}` } });
            });
            command("stash", () => say(`${holding(`party:${crew}`)} ${party(crew).balances.coin}`));
            command("pulse", (words) => {
              for (const near of world.nearby([Number(words[1]), 0], 0.5, { kinds: ["character"] })) op({ op: "deliver_stimulus", stimulus: "{{ruleset}}:fire", amount: 1, target: near.place });
            });
            command("daze", () => op({ op: "apply", creature: id("mira"), do: { op: "apply_condition", condition: "pw-camp:dazed" } }));
            command("daze-me", () => op({ op: "apply", creature: id("hero"), do: { op: "apply_condition", condition: "pw-camp:dazed" } }));
            command("bless", () => { for (const one of party(crew).members) op({ op: "apply", creature: one.id, do: { op: "apply_condition", condition: "pw-camp:dazed" } }); });
            command("unload", () => op({ op: "apply", creature: id("mira"), do: { op: "transfer_item", place: items_in(`character:${id("mira")}`).find((copy) => copy.id === "pw-camp:gate").place, to: "floor:1,0" } }));
            command("take-gate", () => op({ op: "apply", creature: id("hero"), do: { op: "give_item", item: "pw-camp:gate" } }));
            command("off", () => op({ op: "set_position", party: crew, position: null }));
            command("to", (words) => op({ op: "set_position", party: crew, position: at(words[1], words[2]) }));
            command("part", (words) => op({ op: "leave_party", character: id(words[1]) }));
            command("part-from", (words) => op({ op: "leave_party", character: words[1] }));
            command("leave-dead", () => op({ op: "set_party", party: crew, fallen: "left" }));
            const splinter = "pw-camp.party.splinter";
            command("divide", (words) => op({ op: "create_party", key: "splinter", name: "Splinter", members: words.slice(1) }));
            command("split-apart", (words) => op({ op: "create_party", key: "splinter", name: "Splinter", members: words.slice(1), together: false }));
            command("split-under", (words) => op({ op: "create_party", key: "splinter", name: "Splinter", members: words.slice(2), leader: words[1] }));
            command("join-splinter", (words) => op({ op: "join_party", party: splinter, character: words[1] }));
            command("splinter", () => say(standing(party(splinter))));
            command("leave-our-dead", () => op({ op: "set_party", party: party().id, fallen: "left" }));
            command("kill-one", (words) => op({ op: "apply", creature: words[1], do: { op: "kill" } }));
            command("take-gate-as", (words) => op({ op: "apply", creature: words[1], do: { op: "give_item", item: "pw-camp:gate" } }));
            command("where-one", (words) => { const now = character(words[1]).position; say(now ? `${now.area} ${now.x}` : "null"); });
            command("holds-one", (words) => say(holding(`character:${words[1]}`)));
            command("kill", (words) => op({ op: "apply", creature: id(words[1]), do: { op: "kill" } }));
            command("raise", (words) => op({ op: "apply", creature: id(words[1]), do: { op: "revive" } }));
            command("dead", (words) => say(String(character(id(words[1])).vitals.dead)));
            command("hours", (words) => op({ op: "advance_time", hours: Number(words[1]) }));
            command("where", (words) => { const now = character(id(words[1])).position; say(now ? `${now.area} ${now.x}` : "null"); });
            command("holds", (words) => say(holding(`character:${id(words[1])}`)));
            command("floor", (words) => say(holding(`floor:${words[1]},0`)));
            command("state", (words) => say(states(id(words[1])).join(" ")));
            on("character.died", (fallen) => say(`${fallen.character.split(".").pop()} died`));

            command("pack", () => say(standing(party("pw-camp.pack"))));
            command("loose", (words) => op({ op: "set_position", party: "pw-camp.pack", position: at(words[1], words[2]) }));
            command("tame", (words) => op({ op: "join_party", party: party().id, character: words[1] }));
            command("tame-anyone", () => op({ op: "join_party", party: "", character: "pw-camp.anna" }));
            command("me", () => say(`[${party().id}] ${party().members.map((one) => one.id).join(" ")}`));

            command("watch", () => op({ op: "set_position", party: "pw-camp.patrol", position: at("sluice", 1) }));
            command("line", () => op({ op: "set_party", party: "pw-camp.patrol", formation: "pw-rules:line", order: ["pw-camp.bram", "pw-camp.anna"] }));
            command("feelings", () => say(["pw-camp.anna", "pw-camp.bram"].map((guard) => attitude(guard, "pw-camp.hero")).join(" ")));
            command("brawl", () => op({ op: "start_combat", against: ["pw-camp.patrol"] }));

            const apply = (work) => op({ op: "apply", creature: "pw-camp.hero", do: work });
            command("starve", () => apply({ op: "set_track", track: "pw-rules:food", value: "4" }));
            command("ail", () => ["brief", "long", "curse", "wounded"].forEach((one) => apply({ op: "apply_condition", condition: `pw-camp:${one}` })));
            command("terms", (words) => set("terms", words[1]));
            command("fall", () => apply({ op: "damage", track: "pw-rules:hp", amount: "50" }));
            hook("party.defeat", (query, state) => {
              switch (state.terms) {
                case "costly":
                  apply({ op: "apply_condition", condition: "pw-camp:owing" });
                  return { to: "pw-camp:tollhouse/start", tracks: { hp: 2 }, conditions: ["pw-camp:wounded"], pass_ms: 2 * 3600000 };
                case "plain":
                  apply({ op: "apply_condition", condition: "pw-camp:owing" });
                  return "pw-camp:tollhouse/start";
                case "nowhere": return "pw-camp:moon/start";
                case "nothing": return { to: "pw-camp:tollhouse/start", tracks: {} };
                case "typo": return { to: "pw-camp:tollhouse/start", tracks: { vigour: 2 } };
                case "shapeless": return { to: "pw-camp:tollhouse/start", pass_ms: "long" };
                default: return undefined;
              }
            });
            on("area.entered", (entered) => {
              const tracks = character("pw-camp.hero").vitals.tracks;
              if (tracks.food) say(`woke in ${entered.area} hp ${tracks.hp.current} food ${tracks.food.current} with ${states("pw-camp.hero").join(",")} after ${Math.floor(read("campaign.game_ms") / 3600000)} h`);
            });
            on("party.defeated", (fallen) => say(`defeated ${fallen.outcome}`));
            """);
        string others = own
            ? $$"""
              { "type": "condition", "id": "brief", "name": "Brief", "after_ms": 15000 },
              { "type": "condition", "id": "long", "name": "Long", "after_ms": 10800000 },
              { "type": "condition", "id": "curse", "name": "Curse" },
              { "type": "condition", "id": "wounded", "name": "Wounded" },
              { "type": "condition", "id": "owing", "name": "Owing" },
              { "type": "timed_action", "id": "bite", "name": "Bite", "windup_ms": "100", "recovery_ms": "400", "target": { "shape": "line", "range": 1 }, "hit": [{ "op": "damage", "track": "pw-rules:hp", "amount": "1" }] },
              { "type": "tactical_behavior", "id": "hunt", "name": "Hunt", "sight": 9, "view": "around", "start": "chase", "states": { "chase": { "do": "chase", "act": "bite" } } },
              { "type": "body", "id": "hunter", "name": "Hunter", "faction": "folk", "step_ms": 300, "turn_ms": 100, "actions": ["bite"] },
              { "type": "character", "id": "wolf", "name": "Wolf", "vitals": { "tracks": { "hp": { "current": 6 }, "food": { "current": 6 } } }, "progression": { "levels": [{ "class": "pw-rules:beast", "gain": 0 }] }, "stats": { "wit": 6 },
                "faction": { "id": "wild" }, "behavior": { "body": "hunter", "tactics": "hunt" }, "combat": { "actions": [{ "action": "pw-rules:slap" }] } },
              { "type": "party", "id": "pack", "name": "Wolf pack", "members": [{ "character": "wolf", "count": 3 }], "position": { "area": "tollhouse", "at": [0, 0] } },
              { "type": "character", "id": "anna", "name": "Anna", "vitals": { "tracks": { "hp": { "current": 9 }, "food": { "current": 6 } } }, "behavior": { "body": "hunter", "tactics": "hunt" },
                "faction": { "id": "guards", "attitudes": [{ "toward": "party", "attitude": "neutral", "reason": "they freed her" }] }, "combat": { "actions": [{ "action": "pw-rules:slap" }] } },
              { "type": "character", "id": "bram", "name": "Bram", "vitals": { "tracks": { "hp": { "current": 9 }, "food": { "current": 6 } } }, "behavior": { "body": "hunter", "tactics": "hunt" },
                "faction": { "id": "guards" }, "combat": { "actions": [{ "action": "pw-rules:slap" }] } },
              { "type": "party", "id": "patrol", "name": "Patrol", "members": [{ "character": "bram" }, { "character": "anna" }] },
              """
            : "";
        string sheep = own
            ? """{ "id": "sheep", "name": "Sheep", "vitals": { "tracks": { "hp": { "current": 2 }, "food": { "current": 6 } } }, "faction": { "id": "flock" }, "position": { "at": [5, 0] }, "combat": { "xp": 30 } }"""
            : "";
        string hero = own ? ", \"vitals\": { \"tracks\": { \"hp\": { \"current\": 10 }, \"food\": { \"current\": 10 } } }, \"combat\": { \"actions\": [{ \"action\": \"pw-rules:slap\" }] }" : "";
        string porter = own ? health.Replace("\"hp\"", "\"food\": { \"current\": 6 }, \"hp\"", StringComparison.Ordinal) : health;
        scratch.Write("pw-camp/camp.json", $$"""
            [
              { "type": "item", "id": "gate", "name": "Sluice gate", "kind": "gear", "cost": 4, "currency": "{{ruleset}}:coin", "weight": 1 },
              { "type": "item", "id": "rope", "name": "Rope", "kind": "gear", "cost": 4, "currency": "{{ruleset}}:coin", "weight": 1 },
              { "type": "condition", "id": "dazed", "name": "Dazed", "after_ms": 3600000 },
              { "type": "character", "id": "porter", {{extends}}"name": "Porter", {{porter}} },
              { "type": "character", "id": "hero", {{extends}}"name": "Hero"{{hero}} },
              {{others}}
              { "type": "body", "id": "person", "name": "Person", "faction": "folk", "step_ms": 300, "turn_ms": 100 },
              { "type": "body", "id": "hero_body", "name": "Hero", "faction": "party", "step_ms": 300, "turn_ms": 100 },
              {
                "type": "area", "id": "sluice", "name": "Sluice", "clock": { "mode": "real_time" },
                "map": ["+--+--+--+--+--+--+", "|                 |", "+--+--+--+--+--+--+"],
                "characters": [{{sheep}}],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "area", "id": "tollhouse", "name": "Tollhouse", "clock": { "mode": "real_time" },
                "map": ["+--+--+--+", "|        |", "+--+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              { "type": "tactics", "id": "sluice_tactics", "area": "sluice", "people": { "body": "person" },
                "factions": { "wild": { "hostile_to": ["flock"] }, "flock": {}, "guards": { "hostile_to": ["party"] }, "folk": {}, "party": {} },
                "bodies": [{ "id": "party", "body": "hero_body", "party": true }] },
              {
                "type": "campaign", "id": "camp", "name": "Works", "clock": { "mode": "real_time", "step_ms": 50 },
                "start": { "area": "sluice", "entry": "start" }, {{player}}, "inventory": { "shared": false }
              }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(campaignPath, [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics));
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 3));
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }
}
