using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;
using RustyTales.Sdk.Simulations;
using static RustyTales.Tests.CrewFixture;

namespace RustyTales.Tests;

/// <summary>
/// Groups that direct people off screen and hand them back (#12121): one group at a time says where someone goes, their
/// wounds, belongings and party stay as they are, and whoever is still directed isn't there when the player comes.
/// </summary>
public sealed class ClaimsTests
{
    /// <summary>
    /// The design's crew: three carry a stamped gate. One dies on the way and one is captured before the last arrives, as the player
    /// does. The gate has one holder and nobody moves or ages twice, with a save anywhere.
    /// </summary>
    [Theory]
    [InlineData("", "")]
    [InlineData("reload", "")]
    [InlineData("", "reload")]
    [InlineData("reload", "reload")]
    public void A_crew_carries_a_gate_and_loses_two_before_the_last_arrives_with_the_player(string before, string after)
    {
        using Play play = new();
        void Maybe(string command)
        {
            if (command != "")
            {
                play.Do(command);
            }
        }

        play.Do("found north far:sluice", "found gang", "gather far:mill", Serial(Osk));
        play.Do($"order north [{Claim(Crew, Off)}]", "wait 1ms");
        Assert.Equal(["0 ok"], play.Log("north"));
        play.Do($"on {Mira} {{ \"op\": \"apply_condition\", \"condition\": \"far:dazed\" }}", "wait 1h");

        play.Do($"on {Tomas} {{ \"op\": \"kill\" }}");
        play.Do("wait 1ms");
        Assert.Equal($"60 died {Tomas}", play.Log("north")[^1]);

        string taken = $$"""{ "op": "transfer_claim", "character": "{{Osk}}", "split": true, "cargo": [] }""";
        string gate = play.Runner.Execute($"gate-of character:{Osk}", DeterministicRandom.Shared).OfType<ScriptSaidFact>().Single().Text;
        Assert.Equal("G-7", gate);
        Maybe(before);

        // Osk is captured, and Mira has the gate from then on.
        string place = play.Runner.State.Characters.AllCharacters.Find(Osk)!.Pack.Copies.Any() ? $"character:{Osk}" : "";
        Assert.NotEqual("", place);
        play.Do($"on {Osk} {{ \"op\": \"transfer_item\", \"item\": \"far:gate\", \"from\": \"character:{Osk}\", \"to\": \"character:{Mira}\" }}");
        play.Do($"order gang [{taken}]", "wait 1ms");
        Assert.Equal(["60 ok"], play.Log("gang"));
        Assert.Equal($"60 taken {Osk}", play.Log("north")[^1]);
        Maybe(before);

        play.Do($"greet north [{HandOver(Crew, At("far:sluice", 2))}]");
        Maybe(before);
        string entered = play.Say("run walk");
        Assert.Contains("entered far:sluice: hero mira tomas", entered, StringComparison.Ordinal);
        Maybe(after);
        play.Do("wait 1ms");

        Assert.Equal("nobody", play.Say($"director {Mira}"));
        Assert.Equal("far:directors gang run", play.Say($"director {Osk}"));
        Assert.Equal("G-7", play.Say($"gate-of character:{Mira}"));
        Assert.Equal("", play.Say($"gate-of character:{Osk}"));
        Assert.Equal(2, play.Who(Mira).Position is null ? play.Who(Mira).Party!.Position!.X : play.Who(Mira).Position!.X);
        Assert.Empty(play.Who(Mira).Conditions);
        Assert.Equal(1500, play.Runner.State.Time.GameMs / Minute);
        Assert.Equal(
            ["0 ok", $"60 died {Tomas}", $"60 taken {Osk}", "1500 player_arrived far:sluice", "1500 ok"],
            play.Log("north"));
    }

    /// <summary>
    /// What another group does to a crew at the moment of its delivery reaches the crew's group before it settles that,
    /// whichever of them sorts first, whether the crew is handed over or passed on, and wherever the moment is saved.
    /// </summary>
    [Theory]
    [InlineData("""{ "op": "apply", "creature": "far.porter.tomas", "do": { "op": "kill" } }""", "died far.porter.tomas")]
    [InlineData("""{ "op": "apply", "creature": "far.porter.tomas", "do": { "op": "damage", "track": "tiny-rules:hp", "amount": "5" } }""", "down far.porter.tomas")]
    [InlineData("""{ "op": "set_temporary", "character": "far.porter.tomas", "lasts_ms": 0 }""", "removed far.porter.tomas")]
    [InlineData("""{ "op": "transfer_claim", "character": "far.porter.tomas", "split": true }""", "taken far.porter.tomas")]
    public void A_loss_at_the_moment_of_a_delivery_is_heard_before_it_is_settled(string loss, string news)
    {
        string passOn = $$"""{ "op": "transfer_claim", "party": "{{Crew}}", "simulation": "directors", "group": "south" }""";
        foreach (string other in new[] { "gang", "west" })
        {
            foreach (string delivery in new[] { HandOver(Crew, At("far:sluice", 2)), passOn })
            {
                foreach (int work in new[] { int.MaxValue, 1 })
                {
                    using Play play = new();
                    play.Do("found north", "found south", $"found {other}", "gather far:mill", $"order north [{Claim(Crew)}]", "wait 1ms");
                    play.Do($"later {other} 60 [{loss}]", $"deliver north 60 [{delivery}]", "reload").WaitHour(work);
                    Assert.Equal(["0 ok", $"60 {news}"], play.Log("north"));
                    Assert.Equal("60 ok", Assert.Single(play.Log(other)));
                    Assert.Equal("far:mill", play.Runner.State.Characters.AllCharacters.FindParty(Crew)!.Position!.Area.QualifiedId);
                    Assert.Equal("far:directors north run", play.Say($"director {Crew}"));
                }
            }
        }
    }

    /// <summary>Groups that all give people up at one moment each do so, once, with nothing lost on the way.</summary>
    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(1)]
    public void Deliveries_at_one_moment_all_go_through(int work)
    {
        using Play play = new();
        const string Ann = "far.porter.ann", Bob = "far.porter.bob";
        play.Do("found north", "found south", "found west", "person ann far:mill", "person bob far:mill 2", $"order north [{Claim(Ann)}]", $"order south [{Claim(Bob)}]", "wait 1ms");
        long before = play.Groups.Find("far:directors", "north")!.Wakes;
        play.Do($"deliver north 60 [{HandOver(Ann, At("far:sluice", 1))}]", $"deliver south 60 [{HandOver(Bob, At("far:sluice", 2))}]", "later west 60 []").WaitHour(work);
        Assert.Equal(["0 ok", "60 ok"], play.Log("north"));
        Assert.Equal(["0 ok", "60 ok"], play.Log("south"));
        Assert.Equal(("far:sluice", "far:sluice"), (play.Who(Ann).Position!.Area.QualifiedId, play.Who(Bob).Position!.Area.QualifiedId));

        // The delivery and its reply: a wake that was put off isn't one.
        Assert.Equal(before + 2, play.Groups.Find("far:directors", "north")!.Wakes);
    }

    /// <summary>Of two groups that hand someone over with the same thing at one moment, the first by ID has it, whoever else wakes then.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("abbey")]
    [InlineData("oak")]
    [InlineData("west")]
    public void Who_gets_contested_cargo_does_not_depend_on_who_else_wakes(string bystander)
    {
        foreach (int work in new[] { int.MaxValue, 1 })
        {
            using Play play = new();
            const string Ann = "far.porter.ann", Bob = "far.porter.bob", Cat = "far.porter.cat";
            play.Do("found north", "found south", "person ann far:mill", "person bob far:mill 2", "person cat far:mill 3", Serial(Cat));
            play.Do($"order north [{Claim(Ann)}]", $"order south [{Claim(Bob)}]", "wait 1ms");
            string cargo = $", \"cargo\": [\"{play.Say($"place-of {Cat}")}\"]";
            play.Do($"deliver north 60 [{HandOver(Ann, cargo)}]", $"deliver south 60 [{HandOver(Bob, cargo)}]");
            if (bystander != "")
            {
                play.Do($"found {bystander}", $"later {bystander} 60 []");
            }

            play.WaitHour(work);
            Assert.Equal(("G-7", ""), (play.Say($"gate-of character:{Ann}"), play.Say($"gate-of character:{Bob}")));
            Assert.Equal("60 ok", play.Log("north")[^1]);
            Assert.Contains("no item is at", play.Log("south")[^1], StringComparison.Ordinal);
            Assert.Equal("far:directors south run", play.Say($"director {Bob}"));
        }
    }

    /// <summary>A hand-over inside an action can't wait for the others, so it is refused, and says what to ask for instead.</summary>
    [Fact]
    public void A_group_asks_for_a_hand_over_itself()
    {
        using Play play = new();
        const string Ann = "far.porter.ann";
        play.Do("found north", "person ann far:mill", $"order north [{Claim(Ann)}]", "wait 1ms");
        play.Do($$"""order north [{ "action": "far:release", "args": { "who": "{{Ann}}" } }]""");
        Assert.Contains("needs a group.request of its own", play.Say("wait 1ms"), StringComparison.Ordinal);
        Assert.Equal("far:directors north run", play.Say($"director {Ann}"));
        play.Do($"order north [{HandOver(Ann)}]", "wait 1ms");
        Assert.Equal("nobody", play.Say($"director {Ann}"));
    }

    /// <summary>A group that answers the player's arrival by passing someone on hasn't handed them over: they aren't there, whether the other was asked before, after or not at all.</summary>
    [Theory]
    [InlineData("gang", "")]
    [InlineData("gang", " far:sluice")]
    [InlineData("west", "")]
    [InlineData("west", " far:sluice")]
    public void Someone_passed_on_as_the_player_arrives_is_not_there(string to, string areas)
    {
        using Play play = new();
        const string Ann = "far.porter.ann";
        play.Do("found north", $"found {to}{areas}", "person ann far:sluice", $"order north [{Claim(Ann)}]");
        play.Do($$"""greet north [{ "op": "transfer_claim", "character": "{{Ann}}", "simulation": "directors", "group": "{{to}}" }]""", "wait 1ms");
        Assert.Contains("entered far:sluice: hero", play.Say("run door").Split('\n'));
        Assert.Null(play.Who(Ann).Position);
        play.Do("reload", "wait 1ms");
        Assert.Equal($"far:directors {to} run", play.Say($"director {Ann}"));
        Assert.Contains($"0 given {Ann}", play.Log(to));

        play.Do($"order {to} [{HandOver(Ann, At("far:sluice", 2))}]", "wait 1ms");
        Assert.Equal(("nobody", 2), (play.Say($"director {Ann}"), play.Who(Ann).Position!.X));
    }

    [Fact]
    public void Only_one_group_directs_someone_and_nobody_directed_stands_where_the_player_is()
    {
        using Play play = new();
        play.Do("found north", "found south", "person ann far:mill", "person bob far:camp");
        const string Ann = "far.porter.ann", Bob = "far.porter.bob";
        play.Do($"order north [{Claim(Ann)}, {Claim(Ann)}]", $"order south [{Claim(Ann)}, {Claim(Bob)}, {Claim(Bob, At("far:camp", 2))}]", "wait 1ms");
        Assert.Equal("0 ok", play.Log("north")[0]);
        Assert.Contains("directed by far:directors \"north\" already", play.Log("north")[1], StringComparison.Ordinal);
        Assert.Contains("directed by far:directors \"north\" already", play.Log("south")[0], StringComparison.Ordinal);
        Assert.Contains("still be in the area being played", play.Log("south")[1], StringComparison.Ordinal);
        Assert.Contains("still be in the area being played", play.Log("south")[2], StringComparison.Ordinal);
        Assert.Equal((Ann, ""), (play.Say("people north"), play.Say("people south")));
        Assert.Equal("far:camp", play.Who(Bob).Position!.Area.QualifiedId);

        // Off the map he can be claimed from in front of the player, and only the group's own requests move either.
        play.Do($"order south [{Claim(Bob, Off)}]", "wait 1ms");
        Assert.Null(play.Who(Bob).Position);
        Assert.Contains("only its own requests move them", play.Say($$"""do { "op": "set_position", "character": "{{Bob}}", "position": null }"""), StringComparison.Ordinal);
        play.Do($$"""order south [{ "op": "set_position", "character": "{{Bob}}", "position": { "area": "far:mill", "at": [3, 0] } }, { "op": "set_position", "character": "{{Bob}}", "position": { "area": "far:camp", "at": [3, 0] } }]""", "wait 1ms");
        Assert.Contains("hand_over puts them", play.Log("south")[^1], StringComparison.Ordinal);
        Assert.Equal(("far:mill", 3), (play.Who(Bob).Position!.Area.QualifiedId, play.Who(Bob).Position!.X));
        Assert.Contains("one of the player's own", play.Say($"do {Claim("far.hero", InGroup)}"), StringComparison.Ordinal);
    }

    /// <summary>A death or a removal reaches the director first, though a delivery is due at the same moment.</summary>
    [Fact]
    public void A_death_a_fall_and_a_removal_reach_the_director_at_that_moment()
    {
        using Play play = new();
        play.Do("found north", "person ann far:mill", "person bob far:mill", "person cat far:mill");
        play.Do($"order north [{Claim("far.porter.ann")}, {Claim("far.porter.bob")}, {Claim("far.porter.cat")}]", "wait 1h");
        play.Do("""on far.porter.ann { "op": "damage", "track": "tiny-rules:hp", "amount": "4" }""", "wait 1ms");
        Assert.Equal("60 down far.porter.ann", play.Log("north")[^1]);
        play.Do("""on far.porter.ann { "op": "damage", "track": "tiny-rules:hp", "amount": "4" }""", "reload");
        play.Do($"order north [{HandOver("far.porter.ann", Off)}]", "wait 1ms");
        Assert.Equal(["60 died far.porter.ann", "60 nobody directs Porter."], play.Log("north")[^2..]);
        play.Do("""do { "op": "manage_roster", "action": "delete", "member": "far.porter.cat" }""", "reload", "wait 1ms");
        Assert.Equal("60 removed far.porter.cat", play.Log("north")[^1]);
        Assert.Equal("far.porter.bob", play.Say("people north"));
    }

    [Fact]
    public void A_party_changes_directors_as_one_until_someone_is_split_from_it()
    {
        using Play play = new();
        play.Do("found north", "found south", "gather far:mill", "person ann far:mill");
        play.Do($"order north [{Claim(Mira)}, {Claim(Crew)}]", "wait 1ms");
        Assert.Contains("name the party, or give split", play.Log("north")[0], StringComparison.Ordinal);
        play.Do($$"""order south [{ "op": "transfer_claim", "party": "{{Crew}}", "timers": "hold" }]""", "wait 1ms");
        Assert.Equal(("", Crew, "far:directors south hold"), (play.Say("people north"), play.Say("people south"), play.Say($"director {Mira}")));

        // Split, she is directed by another group; the rest stay with the first.
        play.Do($$"""order north [{ "op": "transfer_claim", "character": "{{Mira}}", "split": true }]""", "wait 1ms", "reload");
        Assert.Equal((Mira, Crew, "far:directors north hold"), (play.Say("people north"), play.Say("people south"), play.Say($"director {Mira}")));

        // Who joins comes under the party's director, and nobody brings one of their own.
        play.Do($$"""do { "op": "join_party", "party": "{{Crew}}", "character": "far.porter.ann" }""");
        Assert.Equal("far:directors south hold", play.Say("director far.porter.ann"));
        Assert.Contains("one group directs everyone", play.Say($$"""do { "op": "join_party", "party": "{{Crew}}", "character": "{{Mira}}" }"""), StringComparison.Ordinal);

        // Apart, each has the claim; together again, the party does.
        play.Do($$"""do { "op": "set_party", "party": "{{Crew}}", "together": false }""");
        Assert.Equal((3, "nobody"), (play.Say("people south").Split(' ').Length, play.Say($"director {Crew}")));
        play.Do($$"""do { "op": "set_party", "party": "{{Crew}}", "together": true }""", "reload");
        Assert.Equal((Crew, "far:directors south hold"), (play.Say("people south"), play.Say($"director {Crew}")));
        play.Do($$"""do { "op": "leave_party", "character": "{{Osk}}" }""");
        Assert.Equal("far:directors south hold", play.Say($"director {Osk}"));
        play.Do("end south");
        Assert.Equal(("nobody", "nobody"), (play.Say($"director {Osk}"), play.Say($"director {Crew}")));
    }

    /// <summary>A party made of people a group directs is directed as one, and nobody gets into the player's sight or party, or a fight, that way.</summary>
    [Fact]
    public void People_a_group_directs_stay_out_of_what_others_do()
    {
        using Play play = new();
        const string Ann = "far.porter.ann", Bob = "far.porter.bob", Cat = "far.porter.cat";
        play.Do("found north", "found south", "person ann far:mill", "person bob far:mill", "person cat far:mill");
        play.Do($"order north [{Claim(Ann)}, {Claim(Bob)}]", $"order south [{Claim(Cat)}]", "wait 1ms");
        string Made(string key, string more, params string[] members) => $$"""do { "op": "create_party", "key": "{{key}}", "name": "Two", "members": [{{string.Join(", ", members.Select(id => $"\"{id}\""))}}]{{more}} }""";
        Assert.Contains("aren't all directed by one group", play.Say(Made("mixed", "", Ann, Cat)), StringComparison.Ordinal);
        Assert.Contains("only its own requests move them", play.Say(Made("seen", ", \"position\": { \"at\": [1, 0] }", Ann, Bob)), StringComparison.Ordinal);
        Assert.Contains("must hand them over first", play.Say($$"""do { "op": "join_party", "party": "{{play.Runner.State.Characters.PlayerParty!.Id}}", "character": "{{Ann}}" }"""), StringComparison.Ordinal);
        Assert.Contains("a group directs them", play.Say($$"""do { "op": "start_combat", "against": ["{{Ann}}"] }"""), StringComparison.Ordinal);
        Assert.Equal((Ann + " " + Bob, Cat), (play.Say("people north"), play.Say("people south")));

        play.Do(Made("apart", ", \"together\": false", Ann, Cat));
        Assert.Contains("aren't all directed by one group", play.Say($$"""do { "op": "set_party", "party": "far.party.apart", "leader": "{{Cat}}", "together": true }"""), StringComparison.Ordinal);
        Assert.Equal(Ann, play.Runner.State.Characters.AllCharacters.FindParty("far.party.apart")!.Leader!.Id);

        play.Do(Made("two", "", Ann, Bob), "reload");
        Assert.Equal("far.party.two", play.Say("people north"));
        Assert.Equal("far:directors north run", play.Say($"director {Bob}"));
    }

    /// <summary>Held, a condition and a lit torch have as long left as when the claim began; otherwise they run on.</summary>
    [Theory]
    [InlineData("run", false, 0, false)]
    [InlineData("hold", true, 60, true)]
    public void Timers_run_or_wait_while_someone_is_directed(string timers, bool stillDazed, long minutesLeft, bool stillLit)
    {
        using Play play = new();
        const string Ann = "far.porter.ann";
        play.Do("found north far:sluice", "person ann far:mill",
            $"on {Ann} {{ \"op\": \"apply_condition\", \"condition\": \"far:dazed\" }}",
            $"on {Ann} {{ \"op\": \"give_item\", \"item\": \"far:torch\" }}",
            $"kindle character:{Ann} 90", "wait 1h");
        string hold = $", \"timers\": \"{timers}\"";
        play.Do($"order north [{Claim(Ann, Off + hold)}]", "wait 1ms", "wait 3h", "reload", "wait 2h", $"greet north [{HandOver(Ann, At("far:sluice", 1))}]", "run door", "wait 1ms");
        Assert.Equal(stillDazed, play.Who(Ann).Conditions.Any(condition => condition.Id == "dazed"));
        Assert.Equal(stillLit, play.Who(Ann).Pack.Copies.Single().Conditions.Any());
        if (stillDazed)
        {
            Definition dazed = play.Who(Ann).Conditions.Single(condition => condition.Id == "dazed");
            Assert.True(play.Who(Ann).ActiveConditions.TryGetExpiryMs(dazed, out long at));
            Assert.Equal(minutesLeft * Minute, at - play.Runner.State.Time.GameMs + 1);
            play.Do("reload", "wait 29m");
            Assert.Single(play.Who(Ann).Pack.Copies.Single().Conditions);
            play.Do("wait 1m");
            Assert.Empty(play.Who(Ann).Pack.Copies.Single().Conditions);
            play.Do("wait 29m");
            Assert.Single(play.Who(Ann).Conditions);
            play.Do("wait 1m");
            Assert.Empty(play.Who(Ann).Conditions);
        }
    }

    /// <summary>However the player comes, who is there is settled before anything can see it, and whoever is still directed is not there.</summary>
    [Theory]
    [InlineData("run walk", 1440)]
    [InlineData("run door", 0)]
    public void A_group_answers_before_the_player_sees_the_place(string way, long minute)
    {
        using Play play = new();
        play.Do("found north far:sluice", "person ann far:sluice", "person bob far:sluice 2");
        play.Do($"order north [{Claim("far.porter.ann")}, {Claim("far.porter.bob")}]", $"greet north [{HandOver("far.porter.ann")}]", "wait 1ms");
        Assert.Contains("entered far:sluice: ann hero", play.Say(way).Split('\n'));
        Assert.Null(play.Who("far.porter.bob").Position);
        play.Do("wait 1ms");
        string[] log = play.Log("north");
        Assert.Contains($"{minute} player_arrived far:sluice far.porter.ann far.porter.bob", log);
        play.Do("run home", "wait 1ms");
        Assert.Equal($"{minute} player_left far:sluice far.porter.ann", play.Log("north")[^1]);
    }

    /// <summary>
    /// Whoever follows someone goes where a group says while it directs them. Handed over in another area than whom they
    /// followed they stay there, and in the same one they go on after them.
    /// </summary>
    [Theory]
    [InlineData("far:sluice", "", "far:sluice")]
    [InlineData("far:sluice", "end", "far:sluice")]
    [InlineData("far:mill", "", "far:camp")]
    [InlineData("far:mill", "place", "far:camp")]
    public void Someone_who_follows_another_goes_where_their_group_says(string left, string how, string then)
    {
        using Play play = new();
        const string Ann = "far.porter.ann", Bob = "far.porter.bob";
        string AreaOf(string who) => play.Say($"area-of {who}");
        string Moved(string area) => $$"""do { "op": "set_position", "character": "{{Bob}}", "position": { "area": "{{area}}", "at": [2, 0] } }""";
        play.Do("found north", "person ann far:mill", "person bob far:mill 2", $$"""do { "op": "set_behavior", "character": "{{Ann}}", "follow": "{{Bob}}" }""");
        play.Do($"order north [{Claim(Ann)}]", "wait 1ms");
        play.Do($$"""order north [{ "op": "set_position", "character": "{{Ann}}", "position": { "area": "{{left}}", "at": [3, 0] } }]""", "reload", "wait 1ms");
        Assert.Equal((left, 3), (AreaOf(Ann), play.Who(Ann).Position!.X));

        play.Do(Moved("far:camp"), "reload");
        Assert.Equal((left, 3), (AreaOf(Ann), play.Who(Ann).Position!.X));
        play.Do(Moved("far:mill"));

        play.Do(how == "end" ? "end north" : $"order north [{HandOver(Ann, how == "place" ? At(left, 1) : "")}]", "wait 1ms", "reload");
        Assert.Equal((left, "nobody"), (AreaOf(Ann), play.Say($"director {Ann}")));
        play.Do(Moved("far:camp"), "reload");
        Assert.Equal(then, AreaOf(Ann));
    }

    /// <summary>Whoever follows the player goes along on a journey, so they aren't left behind for a group to take.</summary>
    [Theory]
    [InlineData("run walk")]
    [InlineData("run door")]
    public void Whoever_follows_the_player_is_not_left_behind(string way)
    {
        using Play play = new();
        play.Do("found north far:camp", "person ann far:camp", "person bob far:camp 2", "person cat far:camp 3");
        play.Do("""do { "op": "set_behavior", "character": "far.porter.ann", "follow": "far.hero" }""", """do { "op": "set_behavior", "character": "far.porter.bob", "follow": "far.porter.ann" }""");
        play.Do(way, "wait 1ms");
        Assert.Contains("0 player_left far:camp far.porter.cat", play.Log("north"));
        Assert.Equal(("far:sluice", "far:sluice", "far:camp"), (play.Say("area-of far.porter.ann"), play.Say("area-of far.porter.bob"), play.Say("area-of far.porter.cat")));
    }

    /// <summary>On a journey the player is in no area, and neither is someone a group keeps off the map; that doesn't bring them together for a fight.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Someone_a_group_directs_is_in_no_fight_on_the_way(bool directed)
    {
        using Play play = new();
        const string Ann = "far.porter.ann";
        play.Do("found north", "person ann", $$"""do { "op": "set_temporary", "character": "{{Ann}}", "bound_to": "far.hero" }""");
        play.Do($$"""later north 600 [{ "op": "run_event", "event": "far:scrap" }]""");
        if (directed)
        {
            play.Do($"order north [{Claim(Ann, Off)}]");
        }

        play.Do("wait 1ms");
        FightFact fight = Assert.Single(play.Runner.RunEvent(play.Rules.Find(DefinitionTypes.Event, "far:walk", out _)!, DeterministicRandom.Shared).OfType<FightFact>());
        Assert.Equal(!directed, fight.Members.Any(member => member.Id == Ann));
    }

    /// <summary>A party taken elsewhere on its way has arrived there, though the journey's time goes on, in one go or spread over several calls.</summary>
    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(1)]
    public void A_party_taken_elsewhere_on_its_way_is_there(int workPerTurn)
    {
        using Play play = new();
        play.Do("found north far:mill far:sluice", "person ann far:mill", $"order north [{Claim("far.porter.ann")}]", $"greet north [{HandOver("far.porter.ann")}]",
            """later north 600 [{ "op": "apply", "do": { "op": "teleport_party", "area": "far:mill", "entry": "start" } }]""", "later north 900 []", "later north 1000 []", "wait 1ms");
        play.Runner.WorkPerTurn = workPerTurn;
        play.Say("run walk");
        while (play.Runner.StillPassing)
        {
            play.Runner.ContinuePassing(DeterministicRandom.Shared);
        }

        Assert.Equal(("far:mill", 24 * Hour), (play.Runner.State.Area.QualifiedId, play.Runner.State.Time.GameMs - 1));
        Assert.Null(play.Groups.SetOutFrom);
        Assert.Equal("far:mill", play.Who("far.porter.ann").Position!.Area.QualifiedId);
        Assert.Equal(["0 ok", "600 player_arrived far:mill far.porter.ann", "600 ok", "600 ok"], play.Log("north"));
    }

    [Fact]
    public void A_group_set_aside_keeps_its_people_away_and_the_player_is_told_why()
    {
        using Play play = new();
        play.Do("found north far:sluice", "person ann far:sluice", $"order north [{Claim("far.porter.ann")}]", "wait 1ms", "order north []");
        play.Broken = true;
        play.Do("wait 1ms", "simulation set_aside");
        Assert.Contains("set aside after it failed", play.Say("run door"), StringComparison.Ordinal);
        Assert.Null(play.Who("far.porter.ann").Position);
        Assert.Equal("far:directors north run", play.Say("director far.porter.ann"));
    }

    /// <summary>Crew and cargo go in one step: when any of it can't be, the gate stays where it was.</summary>
    [Fact]
    public void A_refused_handing_over_leaves_the_crew_and_the_gate_as_they_were()
    {
        using Play play = new();
        play.Do("found north", "found south", "gather far:mill", "person ann far:mill", Serial("far.porter.ann"));
        string cargo = $", \"cargo\": [\"{Place(play, "far.porter.ann")}\"]";
        play.Do($"order south [{Claim("far.porter.ann")}]", "wait 1ms", $"order north [{Claim(Crew, cargo)}]", "wait 1ms");
        Assert.Equal(("G-7", ""), (play.Say($"gate-of party:{Crew}"), play.Say("gate-of character:far.porter.ann")));

        // The place is no more, and then the position and then the group are wrong: nothing moves.
        string back = $", \"cargo\": [\"{Place(play, null)}\"]";
        Assert.Contains("no item is at", play.Say($"do {HandOver(Crew, cargo)}"), StringComparison.Ordinal);
        Assert.Contains("hand_over", play.Say($"do {HandOver(Crew, back + At("far:sluice", 40))}"), StringComparison.Ordinal);
        Assert.Contains("already", play.Say($"do {Claim("far.porter.ann", back + InGroup)}"), StringComparison.Ordinal);
        Assert.Equal("G-7", play.Say($"gate-of party:{Crew}"));
        Assert.Equal(Crew, play.Say("people north"));
    }

    private static string Place(Play play, string? carrier) => carrier is null
        ? EntityPlace.StashItem(Crew, 0).Key
        : EntityPlace.PackItem(carrier, 0).Key;

    /// <summary>A delivery settles once, with one reply, whether the game is saved before it, between it and its reply, or after a retry.</summary>
    [Theory]
    [InlineData("later")]
    [InlineData("reload")]
    [InlineData("retry")]
    public void A_delivery_settles_once(string how)
    {
        using Play play = new();
        play.Do("found north", "gather far:mill", Serial(Osk), $"order north [{Claim(Crew, Off)}]", "wait 1ms");
        play.Do($"later north 60 [{HandOver(Crew, At("far:sluice", 2))}]");
        play.Do("wait 59m");
        if (how == "retry")
        {
            play.Broken = true;
            play.Do("wait 1h");
            Assert.Equal((Hour, "far:mill"), (play.Runner.State.Time.GameMs, play.Who(Osk).Party!.Position?.Area.QualifiedId ?? "far:mill"));
            play.Do("reload");
            play.Broken = false;
            play.Do("simulation retry");
        }

        if (how == "reload")
        {
            play.Do("reload");
        }

        play.Do("wait 1m");
        if (how == "reload")
        {
            play.Do("reload");
        }

        play.Do("wait 1h");
        Assert.Equal(["0 ok", "60 ok"], play.Log("north"));
        Assert.Equal("G-7", play.Say($"gate-of character:{Osk}"));
        Assert.Equal(("far:sluice", 2), (play.Who(Osk).Party!.Position!.Area.QualifiedId, play.Who(Osk).Party!.Position!.X));
    }

    private static readonly string[] Timed = ["by_steps", "by_days", "by_clock", "by_calendar", "smoking", "mending"];

    /// <summary>Every kind of timer a condition has: held, each has as long left as when the claim began.</summary>
    [Theory]
    [InlineData("hold", false)]
    [InlineData("hold", true)]
    [InlineData("run", false)]
    public void Every_kind_of_timer_waits_only_while_it_is_held(string timers, bool reload)
    {
        using Play play = new();
        const string Ann = "far.porter.ann";
        play.Do("found north", "person ann far:mill", "run door", "wait 1h", "east", "west");
        ConditionSet conditions = play.Who(Ann).ActiveConditions;
        CampaignState state = play.Runner.State;
        Definition Named(string id) => play.Rules.Find(DefinitionTypes.Condition, $"far:{id}", out _)!;
        conditions.Apply(Named("by_steps"), ConditionExpiry.Steps(state.ElapsedSteps + 3));
        conditions.Apply(Named("by_days"), ConditionExpiry.Days(1.5m));
        conditions.Apply(Named("by_clock"), ConditionExpiry.GameMs(state.Clock.PresentMs + (24 * Hour)));
        conditions.Apply(Named("by_calendar"), ConditionExpiry.SystemicGameMs(state.Time.GameMs + (24 * Hour)));
        play.Do($"on {Ann} {{ \"op\": \"apply_condition\", \"condition\": \"far:smoking\" }}", $"on {Ann} {{ \"op\": \"apply_condition\", \"condition\": \"far:mending\" }}");
        SystemicIndex(play);

        long[] Left() =>
        [
            .. Timed.Select(id => play.Who(Ann).ActiveConditions.Entries.SingleOrDefault(entry => entry.Condition.Id == id)).Select(entry => entry is null ? -1 : entry.Condition.Id switch
            {
                "by_steps" => entry.Expiry.LongValue - play.Runner.State.ElapsedSteps,
                "by_days" => play.Runner.Calendar.DaysToGameMs(entry.Expiry.DecimalValue) - play.Runner.State.Time.GameMs,
                "by_clock" => entry.Expiry.LongValue - play.Runner.State.Clock.PresentMs,
                "by_calendar" => entry.Expiry.LongValue - play.Runner.State.Time.GameMs,
                "smoking" => entry.NextEmitGameMs!.Value - play.Runner.State.Time.GameMs,
                _ => entry.NextTurnMs!.Value - play.Runner.State.Time.GameMs,
            }),
        ];

        long[] before = Left();
        decimal hp = play.Hp(Ann);
        play.Do($"do {Claim(Ann, $", \"timers\": \"{timers}\"" + InGroup)}", "wait 2h", "east", "west");
        if (reload)
        {
            play.Do("reload");
        }

        play.Do("wait 90m", $"do {HandOver(Ann)}");
        SystemicIndex(play);
        if (timers == "hold")
        {
            Assert.Equal(before, Left());
            Assert.Equal(hp, play.Hp(Ann));
            play.Do("wait 10s");
            Assert.True(play.Hp(Ann) > hp);
        }
        else
        {
            Assert.All(before.Zip(Left()).Take(4), left => Assert.True(left.Second < left.First));
            Assert.Equal(10, play.Hp(Ann));
        }
    }

    /// <summary>What is due is worked out again before time moves; none passes here.</summary>
    private static void SystemicIndex(Play play) => Core.Domains.Systemic.SystemicDomain.RebuildIndex(play.Runner);

    /// <summary>A torch in what a party has in common, and one in a satchel someone carries, wait with the party.</summary>
    [Fact]
    public void What_a_party_carries_waits_with_it()
    {
        using Play play = new();
        play.Do("found north", "gather far:mill",
            $$"""do { "op": "apply", "do": { "op": "give_item", "item": "far:torch", "place": "party:{{Crew}}" } }""");
        Definition Item(string id) => play.Rules.Find(DefinitionTypes.Item, $"far:{id}", out _)!;
        play.Who(Mira).Pack.Add(new ItemCopy(Item("satchel"), contents: [ItemCopy.Default(Item("torch"))]));
        ItemCopy Shared() => play.Runner.State.Characters.AllCharacters.FindParty(Crew)!.Stash.Copies.Single();
        ItemCopy Inside() => play.Who(Mira).Pack.Copies.Single().Contents!.OfType<ItemCopy>().Single();
        play.Do($$"""do { "op": "apply_systemic_condition", "condition": "far:lit", "target": "{{EntityPlace.StashItem(Crew, 0).Key}}", "duration_ms": 1800000 }""",
            $$"""do { "op": "apply_systemic_condition", "condition": "far:lit", "target": "{{EntityPlace.PackItem(Mira, 0, [0]).Key}}", "duration_ms": 1800000 }""");
        Assert.Equal((1, 1), (Shared().Conditions.Count, Inside().Conditions.Count));
        play.Do("wait 10m", $"do {Claim(Crew, ", \"timers\": \"hold\"" + InGroup)}", "wait 5h", "reload", "wait 5h", $"do {HandOver(Crew)}", "wait 19m");
        Assert.Equal((1, 1), (Shared().Conditions.Count, Inside().Conditions.Count));
        play.Do("wait 1m");
        Assert.Equal((0, 0), (Shared().Conditions.Count, Inside().Conditions.Count));
    }

    /// <summary>The character model's wounded porter, with the journey run by a group: the same three come back as they left.</summary>
    [Theory]
    [InlineData("whole")]
    [InlineData("split")]
    [InlineData("death")]
    public void A_group_runs_the_wounded_porters_journey(string how)
    {
        using Play play = new();
        play.Do("found north far:sluice", "gather far:camp", Serial(Mira));
        foreach (string porter in new[] { Mira, Osk, Tomas })
        {
            play.Do($$"""on {{porter}} { "op": "damage", "track": "tiny-rules:hp", "amount": "1" }""");
        }

        play.Do($$"""on {{Mira}} { "op": "apply_condition", "condition": "far:dazed" }""",
            $$"""do { "op": "set_party", "party": "{{Crew}}", "fallen": "left" }""",
            $"order north [{Claim(Crew, Off)}]", "wait 1ms", "reload", "wait 1h");
        CharacterParty Party() => play.Runner.State.Characters.AllCharacters.FindParty(Crew)!;
        play.Do($$"""order north [{ "op": "set_position", "party": "{{Crew}}", "position": { "area": "far:mill", "at": [1, 0] } }]""", "wait 1ms");
        if (how == "split")
        {
            play.Do($"order north [{HandOver(Mira, ", \"split\": true")}]", "wait 1ms");
        }
        else if (how == "death")
        {
            play.Do($$"""on {{Mira}} { "op": "kill" }""", "wait 1ms");
            Assert.Equal($"60 died {Mira}", play.Log("north")[^1]);
        }

        play.Do("wait 2h", "reload", $"greet north [{HandOver(Crew, At("far:sluice", 2))}]");
        string there = play.Say("run door");
        Assert.Contains(how == "whole" ? "entered far:sluice: hero mira osk tomas" : "entered far:sluice: hero osk tomas", there, StringComparison.Ordinal);
        play.Do("reload");
        Assert.Equal(how == "whole" ? 3 : 2, Party().Members.Count);
        Assert.Equal(("nobody", 5m, 5m), (play.Say($"director {Osk}"), play.Hp(Osk), play.Hp(Tomas)));
        Assert.Equal("G-7", play.Say($"gate-of character:{Mira}"));
        Assert.Equal(4 + 1, play.Runner.State.Characters.AllCharacters.All.Count());
        if (how == "death")
        {
            Assert.True(play.Who(Mira).Durable.Dead);
            Assert.Contains("is dead", play.Say($"do {Claim(Mira, Off + InGroup)}"), StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(5m, play.Hp(Mira));
            Assert.Empty(play.Who(Mira).Conditions);
        }

        if (how != "whole")
        {
            Assert.Equal(("far:mill", 1), (play.Who(Mira).Position!.Area.QualifiedId, play.Who(Mira).Position!.X));
        }
    }

    /// <summary>Someone in front of the player leaves the map with the body they stood in, and is back in one the moment they are handed over there.</summary>
    [Fact]
    public void Someone_who_stands_on_a_tactical_map_goes_and_comes_with_their_body()
    {
        using Play play = new();
        const string Ann = "far.porter.ann";
        play.Do("found north", "person ann far:camp 2", "wait 1s");
        Core.Domains.Tactics.TacticsState Bodies() => Core.Domains.Tactics.TacticsDomain.Find(play.Runner.State.Domains)!;
        Assert.NotNull(Bodies().WhereIs(Ann));
        play.Do($"do {Claim(Ann, Off + InGroup)}", "wait 1s");
        Assert.Null(Bodies().WhereIs(Ann));
        play.Do("reload", $"do {HandOver(Ann, At("far:camp", 3))}", "wait 1s");
        Assert.Equal("far:camp", Bodies().WhereIs(Ann)!.Value.Area);
    }

    /// <summary>A schedule moves nobody a group directs, and takes them up again at its next change.</summary>
    [Fact]
    public void A_schedule_waits_while_a_group_directs_someone()
    {
        using Play play = new();
        play.Do("found north", $"do {Claim("far.miller", InGroup)}", "wait 13h");
        Assert.Equal("1", play.Say("where far.miller"));
        play.Do($$"""order north [{ "op": "set_position", "character": "far.miller", "position": { "area": "far:mill", "at": [3, 0] } }, {{HandOver("far.miller")}}]""", "wait 1ms", "reload", "run visit", "wait 1h");
        Assert.Equal("3", play.Say("where far.miller"));
        play.Do("run home", "wait 11h", "run visit");
        Assert.Equal("1", play.Say("where far.miller"));

        // Whom nobody directs keeps to it from the start.
        using Play free = new();
        free.Do("wait 13h", "run visit");
        Assert.Equal("2", free.Say("where far.miller"));
    }

    /// <summary>Claims, held timers, moves and handing over come out the same however time is split, saved and reloaded.</summary>
    [Fact]
    public void Directing_people_is_the_same_however_time_is_split()
    {
        using Play play = new();
        play.Do("found north", "found south", "gather far:mill", "person ann far:sluice", Serial(Mira),
            $"on {Mira} {{ \"op\": \"apply_condition\", \"condition\": \"far:dazed\" }}",
            $"on {Osk} {{ \"op\": \"give_item\", \"item\": \"far:torch\" }}", $"kindle character:{Osk} 600",
            $"later north 60 [{Claim(Crew, Off + ", \"timers\": \"hold\"")}, {Claim("far.porter.ann")}]",
            $"later south 60 [{Claim("far.porter.ann")}]",
            $$"""later south 400 [{ "op": "transfer_claim", "character": "{{Osk}}", "split": true, "timers": "run" }]""",
            $$"""later north 500 [{ "op": "set_position", "party": "{{Crew}}", "position": { "area": "far:mill", "at": [3, 0] } }]""",
            $"later north 700 [{HandOver(Crew, At("far:sluice", 1))}]",
            $"later south 1200 [{HandOver(Osk, At("far:sluice", 3))}]");
        (int code, string text) = play.SimWorld("--days", "2", "--check-splits");
        Assert.True(code == TalesCli.Ok, text);
        Assert.Contains("the same as in one jump", text, StringComparison.Ordinal);
    }
}
