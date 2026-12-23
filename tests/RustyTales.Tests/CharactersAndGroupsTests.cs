using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Random;
using static RustyTales.Tests.CrewFixture;

namespace RustyTales.Tests;

/// <summary>
/// The character model and the coarse simulation at once (#12125): a fight whose clock a failing group stops, and crews,
/// cargo, companions and bands that groups direct while others act on them, saved at every step.
/// </summary>
public sealed class CharactersAndGroupsTests
{
    private const string Listening = """

        const tell = (state: { heard: string }, now: number, what: string) => { set("heard", `${state.heard}${now} ${what};`); };
        on("item.moved", (moved, state) => { tell(state, moved.now_ms, `${moved.count} ${moved.item.split(":").pop()} ${moved.from ?? "-"} > ${moved.to ?? "-"} ${moved.reason}`); });
        on("character.down", (event, state) => { tell(state, event.now_ms, `${event.character} down`); });
        on("character.died", (event, state) => { tell(state, event.now_ms, `${event.character} died`); });
        on("character.removed", (event, state) => { tell(state, event.now_ms, `${event.character} ${event.reason}`); });
        on("stimulus.delivered", (event, state) => { tell(state, event.now_ms, `${event.stimulus.split(":").pop()} from ${event.source_place} to ${event.target_place}`); });
        command("heard", (words, state) => { say(state.heard); });
        command("whose", () => { say(find_items("far:gate", "serial", "G-7").map((copy) => copy.holder).join(" ")); });
        command("scout", (words) => {
            op({ op: "start_group", simulation: "scouts", group: "trail", state: { seen: [] } });
            send({ simulation: "scouts", group: "trail", at: Number(words[1]), message: { n: 1 } });
        });
        command("at", (words) => { send({ simulation: "directors", group: words[2]!, at: Number(words[1]), message: { kind: "ask", ops: rest(words, 3) } }); });
        """;

    private const string Fight = """
        [
          { "type": "item", "id": "arrow", "name": "Arrow", "kind": "gear", "cost": 1, "currency": "tiny-rules:gold", "weight": 0, "stackable": true, "initial_count": 5 },
          { "type": "condition", "id": "grit", "name": "Grit", "after_ms": 3000, "modifiers": [{ "stat": "aim", "value": "2" }] },
          { "type": "action", "id": "shot", "name": "Shot", "cost": { "action": 1 }, "target": "enemy", "lands_at": "30", "always": [{ "op": "damage", "track": "tiny-rules:hp", "amount": "self.aim" }] },
          { "type": "action", "id": "jab", "name": "Jab", "cost": { "action": 1 }, "target": "enemy", "lands_at": "30", "always": [{ "op": "damage", "track": "tiny-rules:hp", "amount": "target.aim" }] },
          { "type": "action", "id": "poke", "name": "Poke", "cost": { "action": 1 }, "target": "enemy", "lands_at": "31", "always": [{ "op": "damage", "track": "tiny-rules:hp", "amount": "target.aim" }] },
          { "type": "action", "id": "swing", "name": "Swing", "cost": { "action": 1 }, "target": "enemy", "lands_at": "80", "always": [{ "op": "damage", "track": "tiny-rules:hp", "amount": "1d3" }] },
          { "type": "action", "id": "fumble", "name": "Fumble", "cost": { "action": 1 }, "target": "enemy", "lands_at": "30", "always": [{ "op": "damage", "track": "tiny-rules:hp", "amount": "3 / (self.str - 12)" }] },
          { "type": "spell", "id": "loose", "name": "Loose", "lists": {}, "range": "Far", "duration": "Instantaneous", "area": "One foe", "casting_time": "1 action", "item_costs": [{ "item": "arrow" }], "effect": { "action": "shot" }, "description": "An arrow." },
          { "type": "spell", "id": "snap", "name": "Snap", "lists": {}, "range": "Far", "duration": "Instantaneous", "area": "One foe", "casting_time": "1 action", "item_costs": [{ "item": "arrow" }], "effect": { "action": "fumble" }, "description": "A string that breaks." },
          { "type": "combat", "id": "volley", "name": "Volley", "round_seconds": 10, "track": "tiny-rules:hp", "defeated": "self.hp <= 0", "dead": "never", "turns": "simultaneous",
            "budget": [{ "id": "action", "per_turn": 1 }], "actions": [{ "action": "jab" }, { "action": "poke" }, { "action": "swing" }] },
          { "type": "encounter", "id": "robbers", "name": "Robbers", "members": [{ "character": "porter", "count": 3 }] },
          { "type": "event", "id": "ambush", "kind": "combat", "encounter": "robbers", "combat": "volley" }
        ]
        """;

    /// <summary>The fight with everyone's orders given by hand, Hero with five arrows and a grit that ends as the arrow lands.</summary>
    private static Play Ambush()
    {
        Play play = new(Listening, Fight);
        play.Runner.DefaultCombatControl = CombatControlMode.Manual;
        play.Who("far.hero").Spells.Add(play.Rules.Find(DefinitionTypes.Spell, "far:loose", out _)!);
        play.Who("far.hero").Spells.Add(play.Rules.Find(DefinitionTypes.Spell, "far:snap", out _)!);
        play.Do("""on far.hero { "op": "give_item", "item": "far:arrow" }""", """on far.hero { "op": "apply_condition", "condition": "far:grit" }""", "scout 5000", "run ambush");
        foreach (PendingCombatantSource foe in play.Runner.State.PendingCombat!.Participants.Where(fighter => fighter.Side == 1).ToList())
        {
            Assert.True(play.Runner.Fights.SetCombatController(foe.Id, CombatControlMode.Manual, DeterministicRandom.Shared).Accepted);
        }

        return play;
    }

    private static CampaignCombatCommandResult Order(Play play, string actor, string action, string target)
    {
        CombatDecision decision = play.Runner.Fights.ObserveCombat(DeterministicRandom.Shared)!.PendingDecision!;
        CampaignCombatCommandResult result = play.Runner.Fights.SubmitCombat(new CombatCommand.UseAction(actor, action, [target]), DeterministicRandom.Shared);
        Assert.True(result.Accepted, $"{result.Reason} ({string.Join(", ", decision.Actions.Select(choice => choice.Id))})");
        return result;
    }

    private static int Arrows(Play play) => play.Who("far.hero").Pack.Copies.Where(copy => copy.Item.Id == "arrow").Sum(copy => copy.Count);

    /// <summary>
    /// An arrow lands at 3 s and a group fails at 5 s of the same round. What landed stays, once; after the fix the round
    /// ends when it would have, with the same later messages and rolls, whatever order the orders came in and wherever it was saved.
    /// Hero's grit ends at 3 s too, after what lands then: it counts for the arrow and against the jab, and no more for the
    /// poke a tenth of a second later.
    /// </summary>
    [Fact]
    public void A_group_that_fails_partway_through_a_round_undoes_and_repeats_nothing()
    {
        string expected = Round([0, 1, 2, 3], fails: false, save: false);
        Assert.Equal(expected, Round([2, 0, 3, 1], fails: false, save: true));
        Assert.Equal(expected, Round([0, 1, 2, 3], fails: true, save: false));
        Assert.Equal(expected, Round([3, 1, 2, 0], fails: true, save: true));

        static string Round(int[] order, bool fails, bool save)
        {
            using Play play = Ambush();
            string first = TestFighters.At(play.Runner, 2, 1), second = TestFighters.At(play.Runner, 2, 2), third = TestFighters.At(play.Runner, 2, 3);
            (string Actor, string Action, string Target)[] orders = [("far.hero", "far:shot", first), (first, "far:jab", "far.hero"), (second, "far:swing", "far.hero"), (third, "far:poke", "far.hero")];
            void Maybe()
            {
                if (save)
                {
                    play.Do("reload");
                }
            }

            // Time doesn't pass while anyone has yet to choose.
            Assert.Empty(play.Runner.Advance(60_000, DeterministicRandom.Shared));
            Assert.Equal((0, 5), (play.Runner.State.Time.GameMs, Arrows(play)));
            play.Broken = fails;
            foreach (int next in order)
            {
                Order(play, orders[next].Actor, orders[next].Action, orders[next].Target);
                Maybe();
            }

            if (fails)
            {
                Assert.Equal((5_000, 4, 3m, 6m), (play.Runner.State.Time.GameMs, Arrows(play), play.Hp(first), play.Hp("far.hero")));
                Assert.DoesNotContain(play.Who("far.hero").Conditions, condition => condition.Id == "grit");
                Assert.Contains("lost the trail", play.Runner.Execute("simulation", DeterministicRandom.Shared).Single().Describe(), StringComparison.Ordinal);
                Maybe();
                play.Broken = false;
                play.Say("simulation retry");
                Maybe();
            }

            Assert.Equal((10_000, 4, 3m), (play.Runner.State.Time.GameMs, Arrows(play), play.Hp(first)));
            Assert.InRange(play.Hp("far.hero"), 3m, 5m);
            Assert.Equal(2, play.Runner.Fights.ObserveCombat(DeterministicRandom.Shared)!.Round);
            Assert.Equal(3, play.Groups.Find("far:scouts", "trail")!.State.GetProperty("seen").GetArrayLength());
            return $"{play.Say("heard")}\n{play.Hp("far.hero")}\n{play.Groups.Find("far:scouts", "trail")!.State}\n{play.Runner.State.Time.GameMs}";
        }
    }

    /// <summary>
    /// An order that fails as it would land leaves no wound and costs no arrow, and time stops at that moment. Its cause
    /// mended, it lands then, and the round goes on.
    /// </summary>
    [Fact]
    public void An_order_that_fails_as_it_lands_leaves_neither_wound_nor_cost()
    {
        using Play play = Ambush();
        string first = TestFighters.At(play.Runner, 2, 1), second = TestFighters.At(play.Runner, 2, 2);
        Order(play, first, "far:jab", "far.hero");
        Order(play, second, "far:swing", "far.hero");
        Order(play, TestFighters.At(play.Runner, 2, 3), "far:swing", "far.hero");
        Assert.Throws<RuleFailure>(() => Order(play, "far.hero", "far:fumble", first));
        Assert.Equal((3_000, 5, 6m, 10m), (play.Runner.State.Time.GameMs, Arrows(play), play.Hp(first), play.Hp("far.hero")));
        play.Do("reload");
        Assert.Equal((3_000, 5, 6m, 10m), (play.Runner.State.Time.GameMs, Arrows(play), play.Hp(first), play.Hp("far.hero")));

        play.Who("far.hero").Attributes["str"] = 13;
        CampaignCombatCommandResult resumed = play.Runner.Fights.ResumeCombat(DeterministicRandom.Shared);
        Assert.True(resumed.Accepted, resumed.Reason);
        Assert.Equal((10_000, 4, 3m), (play.Runner.State.Time.GameMs, Arrows(play), play.Hp(first)));
        Assert.EndsWith("3000 1 arrow character:far.hero > - consumed;", play.Say("heard"), StringComparison.Ordinal);
    }

    private const string Travel = """
        [
          { "type": "condition", "id": "burning", "name": "Burning", "after_ms": 5400000, "every_minutes": 60, "emit": [{ "stimulus": "tiny-rules:smoke", "amount": 1, "to": "cell" }] },
          { "type": "party", "id": "band", "name": "Band", "members": [{ "character": "porter", "count": 3 }], "route": [
            { "area": "mill", "at": [1, 0] }, { "area": "sluice", "at": [1, 0] }, { "area": "mill", "at": [3, 0] } ] }
        ]
        """;

    private static readonly string[] Losses =
    [
        "[]",
        $$"""[{ "op": "apply", "creature": "{{Mira}}", "do": { "op": "kill" } }]""",
        $$"""[{ "op": "transfer_claim", "character": "{{Mira}}", "split": true }]""",
        $$"""[{ "op": "leave_party", "character": "{{Mira}}" }]""",
    ];

    /// <summary>
    /// Mira, wounded, carries the stamped gate for a crew. At the moment of its delivery she may die, be captured or be sent
    /// off, another group wants the crew too, and the player comes to that place. However time and saves fall, the gate has
    /// one holder all along, each of its moves is told of once, and the crew that is there is the crew that was delivered.
    /// </summary>
    [Theory]
    [InlineData("run walk", true, 0, "hero mira osk tomas", "party:far.party.crew", 1)]
    [InlineData("run walk", true, 1, "hero mira osk tomas", "party:far.party.crew", 1)]
    [InlineData("run walk", true, 2, "hero osk tomas", "party:far.party.crew", 1)]
    [InlineData("run walk", true, 3, "hero osk tomas", "party:far.party.crew", 1)]
    [InlineData("run walk", false, 0, "hero mira osk tomas", "character:far.porter.mira", 0)]
    [InlineData("run walk", false, 1, "hero osk tomas", "character:far.porter.mira", 0)]
    [InlineData("run door", true, 0, "hero mira osk tomas", "party:far.party.crew", 1)]
    [InlineData("run door", true, 1, "hero mira osk tomas", "party:far.party.crew", 1)]
    [InlineData("run door", true, 2, "hero mira osk tomas", "party:far.party.crew", 1)]
    public void A_crew_and_its_cargo_are_delivered_once(string way, bool together, int loss, string there, string holder, int moves)
    {
        string? told = null;
        foreach (string save in new[] { "", "before", "after", "both" })
        {
            foreach (int work in new[] { int.MaxValue, 1 })
            {
                string now = Deliver(way, together, Losses[loss], save, work);
                told ??= now;
                Assert.Equal(told, now);
            }
        }

        Assert.StartsWith($"entered far:sluice: {there}\n", told, StringComparison.Ordinal);
        Assert.Contains($"\n{holder}\n", told, StringComparison.Ordinal);
        Assert.Equal(1 + moves, told!.Split("1 gate ").Length - 1);
    }

    private static string Deliver(string way, bool together, string loss, string save, int work)
    {
        using Play play = new(Listening, Travel);
        play.Do("found north far:sluice", "found gang", "found west", "gather far:mill", Serial(Mira), $$"""on {{Mira}} { "op": "damage", "track": "tiny-rules:hp", "amount": "1" }""");
        if (!together)
        {
            play.Do($$"""do { "op": "set_party", "party": "{{Crew}}", "together": false }""");
        }

        string[] units = together ? [Crew] : [Mira, Osk, Tomas];
        play.Do($"order north [{string.Join(", ", units.Select(unit => Claim(unit, Off)))}]", "wait 1ms");
        long arrival = way == "run walk" ? (24 * Hour) + 1 : 1;
        string gate = play.Say($"place-of {Mira}");
        string cargo = $", \"cargo\": [\"{gate}\"]";
        play.Do($"at {arrival} gang {loss}", $"at {arrival} west [{Claim(units[0], cargo)}]");
        play.Do($"greet north [{HandOver(units[0], At("far:sluice", 40) + cargo)}, {string.Join(", ", units.Select((unit, index) => HandOver(unit, At("far:sluice", 1 + index) + (index == 0 && together ? cargo : ""))))}]");
        if (save is "before" or "both")
        {
            play.Do("reload");
        }

        play.Runner.WorkPerTurn = work;
        List<string> said = [play.Say(way)];
        while (play.Runner.StillPassing)
        {
            if (save == "both")
            {
                play.Do("reload");
                play.Runner.WorkPerTurn = work;
            }

            said.AddRange(play.Runner.ContinuePassing(DeterministicRandom.Shared).OfType<RustyTales.Sdk.Scripts.ScriptSaidFact>().Select(fact => fact.Text));
        }

        string entered = Assert.Single(said.SelectMany(line => line.Split('\n')), line => line.StartsWith("entered", StringComparison.Ordinal));

        if (save is "after" or "both")
        {
            play.Do("reload");
        }

        play.Runner.WorkPerTurn = null;
        play.Do("wait 1ms", "reload", "wait 1ms");
        Assert.Single(play.Say("whose").Split(' '));
        Assert.Equal(5m, play.Hp(Mira));
        IEnumerable<string> where = new[] { Mira, Osk, Tomas }.Select(who => $"{who.Split('.')[^1]} {play.Say($"area-of {who}")} {play.Say($"director {who}")}");
        return string.Join('\n', [entered, .. where, play.Say("whose"), play.Say("heard"), .. play.Log("north"), "--", .. play.Log("gang"), "--", .. play.Log("west")]);
    }

    /// <summary>However the same time passes: in one go, by the hour, or a piece of work at a time with a save between.</summary>
    private static readonly string[] Ways = ["jump", "steps", "pieces"];

    private static void Pass(Play play, int hours, string how)
    {
        for (int hour = 0; hour < (how == "steps" ? hours : 1); hour++)
        {
            play.Runner.WorkPerTurn = how == "pieces" ? 1 : null;
            play.Do(how == "steps" ? "wait 1h" : $"wait {hours}h");
            while (play.Runner.StillPassing)
            {
                play.Do("reload");
                play.Runner.WorkPerTurn = 1;
                play.Runner.ContinuePassing(DeterministicRandom.Shared);
            }

            play.Runner.WorkPerTurn = null;
        }
    }

    /// <summary>A journey cut short where the crew waits: it is delivered there, once, and not again when the journey's time is up.</summary>
    [Fact]
    public void A_crew_is_delivered_where_a_journey_is_cut_short()
    {
        string? told = null;
        foreach (int work in new[] { int.MaxValue, 1 })
        {
            using Play play = new(Listening, Travel);
            play.Do("found north far:mill far:sluice", "gather far:mill", Serial(Mira), $"order north [{Claim(Crew, Off)}]", "wait 1ms");
            play.Do($"greet north [{HandOver(Crew, At("far:mill", 2) + $", \"cargo\": [\"{play.Say($"place-of {Mira}")}\"]")}]",
                """later north 600 [{ "op": "apply", "do": { "op": "teleport_party", "area": "far:mill", "entry": "start" } }]""", "later north 900 []");
            play.Runner.WorkPerTurn = work;
            play.Say("run walk");
            while (play.Runner.StillPassing)
            {
                play.Do("reload");
                play.Runner.WorkPerTurn = work;
                play.Runner.ContinuePassing(DeterministicRandom.Shared);
            }

            Assert.Equal(("far:mill", (24 * Hour) + 1), (play.Runner.State.Area.QualifiedId, play.Runner.State.Time.GameMs));
            Assert.Equal(("far:mill", "nobody", $"party:{Crew}"), (play.Say($"area-of {Mira}"), play.Say($"director {Mira}"), play.Say("whose")));
            Assert.Equal($"0 1 gate - > character:{Mira} made;{10 * Hour} 1 gate character:{Mira} > party:{Crew} given;", play.Say("heard"));
            string now = play.Say("heard") + string.Join('\n', play.Log("north"));
            told ??= now;
            Assert.Equal(told, now);
        }
    }

    /// <summary>
    /// A companion with two hours to stay goes when they are over though a group holds their timers. A torch in a held
    /// porter's satchel waits, and burns on from the moment the satchel is given away: another change of hands, and the
    /// porter's own release, don't start it again.
    /// </summary>
    [Fact]
    public void A_held_companion_leaves_on_time_and_a_held_torch_burns_on_once_given_away()
    {
        const string Ann = "far.porter.ann", Bob = "far.porter.bob";
        string? told = null;
        foreach (string how in Ways)
        {
            using Play play = new(Listening, Travel);
            play.Do("found north", "person ann far:mill", "person bob far:mill 2", $$"""do { "op": "set_temporary", "character": "{{Ann}}", "lasts_ms": 7200000 }""");
            Definition Item(string id) => play.Rules.Find(DefinitionTypes.Item, $"far:{id}", out _)!;
            play.Who(Bob).Pack.Add(new ItemCopy(Item("satchel"), contents: [ItemCopy.Default(Item("torch"))]));
            play.Do($$"""do { "op": "apply_systemic_condition", "condition": "far:burning", "target": "{{EntityPlace.PackItem(Bob, 0, [0]).Key}}", "duration_ms": 5400000 }""", "wait 30m");
            ItemCopy Torch() => play.Runner.State.Characters.AllCharacters.All.SelectMany(who => who.Pack.Copies).Concat(play.Runner.State.FloorItems.Select(item => item.Copy))
                .SelectMany(copy => copy.AllCopiesRecursive()).Single(copy => copy.Item.Id == "torch");
            (long Pulse, long End) Left()
            {
                ActiveCondition burning = Torch().Conditions.Single();
                return (burning.NextEmitGameMs!.Value - play.Runner.State.Time.GameMs, burning.Expiry.LongValue - play.Runner.State.Time.GameMs);
            }

            (long Pulse, long End) before = Left();
            play.Do($"order north [{Claim(Ann, ", \"timers\": \"hold\"")}, {Claim(Bob, ", \"timers\": \"hold\"")}]", "wait 1ms");
            Pass(play, 5, how);
            Assert.Null(play.Runner.State.Characters.AllCharacters.Find(Ann));
            Assert.Contains($"{2 * Hour} {Ann} expired;", play.Say("heard"), StringComparison.Ordinal);
            Assert.Contains($"120 removed {Ann}", play.Log("north"));

            play.Do($$"""on {{Bob}} { "op": "transfer_item", "place": "{{EntityPlace.PackItem(Bob, 0).Key}}", "to": "character:far.hero" }""");
            if (how == "pieces")
            {
                play.Load();
                Assert.Equal(before, Left());
            }

            play.Do("wait 10m", "drop satchel", "reload", "wait 10m", $"order north [{HandOver(Bob)}]");
            Assert.Equal((before.Pulse - (20 * Minute), before.End - (20 * Minute)), Left());
            play.Do("wait 39m");
            Assert.Single(Torch().Conditions);
            play.Do("wait 1m");
            Assert.Empty(Torch().Conditions);
            string now = play.Say("heard") + string.Join('\n', play.Log("north"));

            // Its next pulse was half an hour off when the claim began, so it comes half an hour after the satchel was given
            // away, once for each thing in the cell, and there was none before.
            long pulse = (30 * Minute) + (5 * Hour) + (30 * Minute) + 1;
            string from = $"{pulse} smoke from floor:far:camp@0,0:0/0 to ";
            Assert.Equal(
                [from + "tile:far:camp@0,0", from + "floor:far:camp@0,0:0", from + "character:far.hero"],
                play.Say("heard").Split(';').Where(line => line.Contains(" smoke ", StringComparison.Ordinal)));
            told ??= now;
            Assert.Equal(told, now);
        }
    }

    /// <summary>
    /// A wounded band on its route is taken off the map by a group, comes back as the player does, and goes on: the same
    /// people with the same wounds, the next stop of its route, one arrival at each.
    /// </summary>
    [Fact]
    public void A_band_taken_off_its_route_comes_back_as_it_was_and_goes_on()
    {
        string? told = null;
        foreach (string how in Ways)
        {
            using Play play = new(Listening, Travel);
            CharacterParty Band() => play.Runner.State.Characters.AllCharacters.FindParty("far.band")!;
            string Now() => string.Join(' ', Band().Members.Select(one => $"{one.Id}:{one.Tracks["hp"].Current}"))
                + $" {Band().Position?.Area.Id} {play.Groups.Find("actors:roaming", "far.band")!.State}";
            List<string> seen = [];
            string first = Band().Members.Ids.First();
            play.Do("found north far:sluice", $$"""on {{first}} { "op": "damage", "track": "tiny-rules:hp", "amount": "2" }""", $$"""on {{first}} { "op": "give_item", "item": "far:gate", "state": { "serial": "\"G-7\"" } }""");
            Pass(play, 1, how);
            seen.Add(Now());
            play.Do("""order north [{ "op": "claim", "party": "far.band", "position": null }]""", "wait 1ms");
            string away = Now();
            Pass(play, 5, how);
            Assert.Equal(away, Now());

            play.Do("""greet north [{ "op": "hand_over", "party": "far.band", "position": { "area": "far:sluice", "at": [2, 0] } }]""");
            seen.Add(play.Say("run door"));
            seen.Add(Now());
            for (int hour = 0; hour < 3; hour++)
            {
                Pass(play, 1, how);
                seen.Add(Now());
            }

            Assert.Equal($"character:{first}", play.Say("whose"));
            seen.Add(play.Say("heard"));
            seen.AddRange(play.Log("north"));
            string now = string.Join('\n', seen);
            told ??= now;
            Assert.Equal(told, now);
        }

        Assert.Equal(
            """
            far.porter.2:4 far.porter.3:6 far.porter.4:6 sluice {"stop":1,"wait":1,"next_stop":2}
            entered far:sluice: 2 3 4 hero
            far.porter.2:4 far.porter.3:6 far.porter.4:6 sluice {"stop":1,"wait":1,"next_stop":2}
            far.porter.2:4 far.porter.3:6 far.porter.4:6 mill {"stop":2,"wait":1,"next_stop":0}
            far.porter.2:4 far.porter.3:6 far.porter.4:6 mill {"stop":0,"wait":1,"next_stop":1}
            far.porter.2:4 far.porter.3:6 far.porter.4:6 sluice {"stop":1,"wait":1,"next_stop":2}
            0 1 gate - > character:far.porter.2 made;
            60 ok
            360 player_arrived far:sluice
            360 ok
            """,
            told);
    }
}
