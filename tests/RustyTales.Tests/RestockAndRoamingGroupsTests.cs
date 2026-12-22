using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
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

namespace RustyTales.Tests;

/// <summary>
/// Shops restock and parties go round their routes as groups of the distant world (#12119): at the same moments
/// however time is split, saved and reloaded.
/// </summary>
public sealed class RestockAndRoamingGroupsTests
{
    private const long Minute = 60_000;
    private const long Hour = 60 * Minute;
    private const long Day = 24 * Hour;

    /// <summary>A cart that moves one stop an hour, seen arriving and leaving only in the hall.</summary>
    private const string Cart = """
        { "type": "party", "id": "cart", "name": "Cart", "members": [{ "character": "carter", "count": 1 }], "sprite": "tiny-art:cart_fig", "talk": "cart_stall", "route": [
          { "area": "hall", "at": [2, 0], "arrive": "cart_arrives", "depart": "cart_leaves" },
          { "area": "yard", "at": [0, 0] },
          { "area": "yard", "at": [1, 0], "wait": 2 } ] }
        """;

    private const string Script = """
        command("sell-out", () => { op({ op: "set_variable", variable: "road:stock", value: 0 }); op({ op: "set_variable", variable: "road:cash", value: 0 }); });
        command("turn-now", (words) => { op({ op: "advance_roaming", ticks: Number(words[1]) }); });
        command("cart-off", () => { op({ op: "set_position", party: "road.cart", position: null }); });
        command("cart-on", () => { op({ op: "set_position", party: "road.cart", position: { area: "road:yard", at: [0, 0] } }); });
        command("send-word", (words) => {
          const given = (word: string | undefined) => word === undefined || word === "-" ? null : Number(word);
          const message = { next_stop: given(words[2]), wait: given(words[3]) };
          if (words[4]) send({ simulation: "actors:roaming", group: `road.${words[1]}`, at: Number(words[4]) * 60000, message });
          else send({ simulation: "actors:roaming", group: `road.${words[1]}`, message });
        });
        command("plan", () => {
          say(JSON.stringify(group_state("actors:roaming", "road.cart")));
        });
        command("stop-cart", () => { op({ op: "stop_group", simulation: "actors:roaming", group: "road.cart" }); });
        command("start-cart", () => { op({ op: "start_group", simulation: "actors:roaming", group: "road.cart", state: { stop: 0, wait: 1, next_stop: 1 } }); });
        command("break", (words) => { op({ op: "set_variable", variable: "road:broken", value: words[1] === "yes" }); });
        command("clerk", (words) => { op({ op: "start_group", simulation: "clerks", group: "clerk", state: {}, next: Number(words[1]) * 60000 }); });
        simulation("clerks", { wake(group) {
            if (read("vars.broken")) throw new Error("the clerk is out");
            return { state: group.state };
        } });
        """;

    private static string Write(TempModules scratch, string parties = Cart, string script = Script, string clock = "", string campaign = "")
    {
        scratch.Module("tiny-rules", "ruleset");
        scratch.Write(Path.Combine("tiny-rules", "core.json"), """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "item", "id": "nail", "name": "Nail", "kind": "gear", "cost": 1, "currency": "gold", "weight": 0 },
              { "type": "resting", "id": "nap", "unit": "minutes", "unit_minutes": 20, "restore": [] }
            ]
            """);
        scratch.Module("tiny-art", "assets");
        File.WriteAllBytes(Path.Combine(scratch.Root, "tiny-art", "cart.png"), TestFiles.SolidPng(1, 1, 90, 60, 30));
        scratch.Write(Path.Combine("tiny-art", "art.json"), """
            [ { "type": "asset", "id": "cart_fig", "media": "sheet", "file": "cart.png", "frame_size": [1, 1], "faces": "right", "height": 0.9 } ]
            """);
        string directory = scratch.Manifest("road", """
            {
              "format": 1, "id": "road", "kind": "campaign", "version": "0.1.0", "title": "Road",
              "requires": [{ "id": "tiny-rules", "version": "^0.1.0" }, { "id": "tiny-art", "version": "^0.1.0" }], "provenance": "Test.",
              "scripts": { "files": ["scripts/road.ts"], "simulations": { "clerks": { "state": { "record": {} } } } }
            }
            """);
        scratch.Write(Path.Combine("road", "campaign.json"), $$"""
            [
              { "type": "variable", "id": "stock", "scope": "campaign", "value_type": "number", "initial": "5" },
              { "type": "variable", "id": "cash", "scope": "campaign", "value_type": "number", "initial": "40" },
              { "type": "variable", "id": "seen", "scope": "campaign", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "left", "scope": "campaign", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "broken", "scope": "campaign", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "shelf", "scope": "area", "value_type": "number", "initial": "3" },
              { "type": "character", "id": "carter", "vitals": { "tracks": { "hp": "4" } }, "name": "Carter" },
              { "type": "event", "id": "stall", "kind": "shop", "text": "Nails.", "restock_days": 7,
                "items": [{ "item": "tiny-rules:nail", "stock": "stock" }], "buying": { "currency": "tiny-rules:gold", "balance": "cash" } },
              { "type": "event", "id": "shelf_stall", "kind": "shop", "text": "Nails.", "restock_days": 0.5, "items": [{ "item": "tiny-rules:nail", "stock": "shelf" }] },
              { "type": "event", "id": "fixed_stall", "kind": "shop", "text": "Nails.", "items": [{ "item": "tiny-rules:nail" }] },
              { "type": "event", "id": "cart_stall", "kind": "shop", "text": "From the cart.", "items": [{ "item": "tiny-rules:nail" }] },
              { "type": "event", "id": "cart_arrives", "kind": "set", "variable": "seen", "value": "campaign.var.seen + 1" },
              { "type": "event", "id": "cart_leaves", "kind": "set", "variable": "left", "value": "campaign.var.left + 1" },
              { "type": "event", "id": "still_nap", "kind": "rest", "text": "You nap.", "resting": "tiny-rules:nap", "periods": 9, "tracks": [], "advance_roaming": false },
              { "type": "event", "id": "walk", "kind": "travel", "area": "yard", "entry": "start", "days": 1 },
              { "type": "event", "id": "nap", "kind": "rest", "text": "You nap.", "resting": "tiny-rules:nap", "periods": 9, "tracks": [] },
              { "type": "area", "id": "hall", "name": "Hall", {{clock}} "map": ["+--+--+--+", "|        |", "+--+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } } },
              { "type": "area", "id": "yard", "name": "Yard", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } } },
              { "type": "campaign", "id": "quest", "name": "Quest", "start": { "area": "hall", "entry": "start" }, {{campaign}} "party": { "min": 0, "max": 4 } },
              {{parties}}
            ]
            """);
        scratch.Write(Path.Combine("road", "scripts", "road.ts"), script);
        (int code, string text) = Cli(scratch, "module", "validate", directory);
        Assert.True(code == TalesCli.Ok, text);
        return directory;
    }

    private static (int Code, string Output) Cli(TempModules scratch, params string[] args)
    {
        using StringWriter output = new();
        return (TalesCli.Run(args, output, scratch.Root, null), output.ToString());
    }

    private sealed class Play
    {
        private readonly ModuleSet _set;

        public Play(TempModules scratch, string directory)
        {
            _set = ModuleLoader.Load(directory, [scratch.Root], domains: TalesDomains.Default);
            Assert.Empty(_set.Diagnostics);
            RuleSet rules = _set.Rules!;
            Runner = new CampaignRunner(rules, CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "road:quest", out _)!, [], 7));
            Runner.Begin(DeterministicRandom.Shared);
            Watch();
        }

        public CampaignRunner Runner { get; private set; }

        public List<GroupTrace> Wakes { get; } = [];

        public string Save => SaveFile.ToJson(Runner.State, _set);

        public SimulationsState Groups => Runner.State.Domains.Get(SimulationsSection.Instance);

        public CharacterPosition Where(string id) => Runner.State.Characters.AllCharacters.FindParty(id)!.Position!;

        /// <summary>Which stop the cart is at and how many turns it still waits there.</summary>
        public (int Stop, int Wait) Cart => (StopOf("road.cart"), (int)Plan("road.cart").GetProperty("wait").GetDecimal());

        public int StopOf(string id) => (int)Plan(id).GetProperty("stop").GetDecimal();

        public IEnumerable<long> WakesOf(string id) => Wakes.Where(wake => wake.Group == id).Select(wake => wake.NowMs);

        private JsonElement Plan(string id) => Groups.Find("actors:roaming", id)!.State;

        public decimal Var(string id) => Runner.State.Variables[id].Number;

        /// <summary>Commands, with <c>reload</c> for a save and a load and <c>run id</c> for an event.</summary>
        public List<PlayFact> Do(params string[] commands)
        {
            List<PlayFact> all = [];
            foreach (string command in commands)
            {
                if (command == "reload")
                {
                    Reload();
                    continue;
                }

                List<PlayFact> facts = command.StartsWith("run ", StringComparison.Ordinal)
                    ? Runner.RunEvent(_set.Rules!.Find(DefinitionTypes.Event, $"road:{command[4..]}", out _)!, DeterministicRandom.Shared)
                    : Runner.Execute(command, DeterministicRandom.Shared);
                Assert.DoesNotContain(facts, fact => fact is ScriptFailedFact);
                all.AddRange(facts);
            }

            return all;
        }

        private void Reload()
        {
            string save = Save;
            List<ModuleDiagnostic> problems = [];
            CampaignState? state = SaveFile.Read(System.Text.Encoding.UTF8.GetBytes(save), "save", _set, problems, []);
            Assert.Empty(problems);
            Runner = new CampaignRunner(_set.Rules!, state!);
            Assert.Equal(save, Save);
            Watch();
        }

        private void Watch() => Groups.Trace = Wakes.Add;
    }

    public static TheoryData<string> FourDays => new()
    {
        "wait 10d, sell-out, wait 4d",
        "wait 10d, sell-out, wait 1d, wait 1d, wait 1d, wait 1d",
        "wait 5d, wait 5d, sell-out, reload, wait 90h, reload, wait 6h",
        "wait 10d, sell-out, wait 95h, run nap",
    };

    [Theory]
    [MemberData(nameof(FourDays))]
    public void A_stall_sold_out_on_day_10_is_full_again_on_day_14_however_the_wait_is_split(string commands)
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch));
        string[] all = commands.Split(", ");
        play.Do(all[..^1]);
        Assert.Equal((0m, 0m), (play.Var("stock"), play.Var("cash")));
        play.Do(all[^1]);
        Assert.Equal((5m, 40m), (play.Var("stock"), play.Var("cash")));
    }

    [Theory]
    [InlineData("wait 25d")]
    [InlineData("wait 8d, wait 1h, reload, wait 9d, east, west, run nap, wait 8d")]
    public void A_shop_restocks_on_days_7_14_and_21_whatever_the_player_does(string commands)
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch));
        play.Do(commands.Split(", "));
        Assert.Equal([7 * Day, 14 * Day, 21 * Day], play.Wakes.Where(wake => wake.Group == "road:stall").Select(wake => wake.NowMs));
        Assert.Null(play.Groups.Find("shop:restock", "road:fixed_stall"));
    }

    [Fact]
    public void A_shelf_each_area_keeps_for_itself_restocks_in_every_area()
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch));
        CampaignState state = play.Runner.State;
        Definition yard = play.Runner.Rules.Find(DefinitionTypes.Area, "road:yard", out _)!;
        state.ValuesFor(state.Area)["shelf"] = Kernel.Expressions.Value.Of(0m);
        state.ValuesFor(yard)["shelf"] = Kernel.Expressions.Value.Of(0m);
        play.Do("wait 12h");
        Assert.Equal((3m, 3m), (state.ValuesFor(state.Area)["shelf"].Number, state.ValuesFor(yard)["shelf"].Number));
    }

    /// <summary>An hour, five times: the cart is in the yard at 1, moves at 2, waits at 3, is back in the hall at 4 and leaves it at 5.</summary>
    [Theory]
    [InlineData("wait 60m")]
    [InlineData("wait 20m, wait 20m, wait 20m")]
    [InlineData("wait 59m, reload, wait 1m")]
    [InlineData("wait 45m, reload, run nap, wait 0m")]
    [InlineData("steps 60")]
    [InlineData("wait 30m, steps 30")]
    public void A_cart_moves_one_stop_an_hour_however_the_hour_passes(string hour)
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch));
        string[] commands = hour.Split(", ").SelectMany(command => command.StartsWith("steps", StringComparison.Ordinal)
            ? Enumerable.Range(0, int.Parse(command[6..], System.Globalization.CultureInfo.InvariantCulture)).Select(step => step % 2 == 0 ? "east" : "west")
            : [command]).ToArray();
        List<(int, int)> at = [];
        long hours = 0;
        while (hours < 5)
        {
            foreach (string command in commands)
            {
                play.Do(command);
                while (hours < play.Runner.State.Time.GameMs / Hour)
                {
                    hours++;
                    if (hours == play.Runner.State.Time.GameMs / Hour)
                    {
                        Assert.Equal(StopAt(hours), play.Cart);
                    }
                }
            }
        }

        Assert.Equal(Enumerable.Range(1, play.Wakes.Count(wake => wake.Group == "road.cart")).Select(n => n * Hour), play.Wakes.Where(wake => wake.Group == "road.cart").Select(wake => wake.NowMs));
        Assert.Equal((1m, hours >= 5 ? 2m : 1m), (play.Var("seen"), play.Var("left")));
    }

    private static (int Stop, int Wait) StopAt(long hours) => (hours % 4) switch
    {
        0 => (0, 1),
        1 => (1, 1),
        2 => (2, 2),
        _ => (2, 1),
    };

    [Fact]
    public void Roaming_turn_minutes_sets_the_pace_and_no_turns_come_without_auto_advance()
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch, campaign: "\"roaming_turn_minutes\": 1,"));
        play.Do("east");
        Assert.Equal((1, 1), play.Cart);
        play.Do("west", "reload", "wait 1m");
        Assert.Equal((2, 1), play.Cart);

        using TempModules other = new();
        play = new(other, Write(other, campaign: "\"roaming_auto_advance\": false,"));
        play.Do("wait 3d", "east");
        Assert.Equal((0, 1), play.Cart);
        Assert.Empty(play.WakesOf("road.cart"));
        play.Do("turn-now 2");
        Assert.Equal((2, 2), play.Cart);

        // A message still changes the plan, and the script still gives the turns.
        play.Do("send-word cart 1 1", "wait 1h", "reload");
        Assert.Equal((2, 1), play.Cart);
        play.Do("turn-now 1");
        Assert.Equal((1, 1), play.Cart);

        using TempModules wrong = new();
        Assert.Contains("roaming_turn_minutes must be more than 0", Assert.ThrowsAny<Exception>(() => Write(wrong, campaign: "\"roaming_turn_minutes\": 0,")).Message);
    }

    [Fact]
    public void Turns_given_by_a_script_come_on_top_of_the_calendars()
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch));
        play.Do("wait 30m", "turn-now 1");
        Assert.Equal((1, 1), play.Cart);
        play.Do("wait 30m");
        Assert.Equal((2, 2), play.Cart);
    }

    /// <summary>
    /// Nine naps of 20 minutes cover hours 1 to 3. When the clerk breaks at 01:00, the time they still take
    /// passes after the retry, through a reload, and the parties are kept still for all of it.
    /// </summary>
    [Fact]
    public void A_rest_that_keeps_roaming_parties_still_does_so_through_a_failed_wake()
    {
        using TempModules scratch = new();
        Play still = new(scratch, Write(scratch));
        still.Do("run still_nap");
        Assert.Equal((3 * Hour, (0, 1)), (still.Runner.State.Time.GameMs, still.Cart));
        still.Do("wait 1h");
        Assert.Equal((1, 1), still.Cart);

        still = new(scratch, Path.Combine(scratch.Root, "road"));
        still.Do("wait 50m", "clerk 60", "break yes", "run still_nap");
        Assert.True(still.Runner.TimeStopped);
        Assert.Equal(1 * Hour, still.Runner.State.Time.GameMs);
        Assert.Equal((0, 1), still.Cart);
        still.Runner.State.Variables["broken"] = Kernel.Expressions.Value.Of(false);
        still.Do("reload", "simulation retry");
        Assert.Equal((230 * Minute, (0, 1)), (still.Runner.State.Time.GameMs, still.Cart));
        still.Do("wait 10m");
        Assert.Equal((1, 1), still.Cart);

        Play moving = new(scratch, Path.Combine(scratch.Root, "road"));
        moving.Do("run nap");
        Assert.Equal((2, 1), moving.Cart);
    }

    [Fact]
    public void A_party_off_the_map_takes_no_turns_until_it_comes_back()
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch));
        play.Do("wait 90m", "cart-off", "reload");
        Assert.Null(play.Groups.Find("actors:roaming", "road.cart")!.NextMs);
        play.Do("wait 2d", "wait 15m", "cart-on");
        Assert.Equal((1, 1), play.Cart);
        play.Do("wait 15m");
        Assert.Equal((2, 2), play.Cart);
    }

    /// <summary>
    /// The cart is told at 00:30 to go to stop 2 instead of stop 1. It goes there at 01:00, when it would have left
    /// anyway, and the message is no turn, wherever the save falls and however the time is split.
    /// </summary>
    [Theory]
    [InlineData("wait 30m, send-word cart 2, reload, wait 30m")]
    [InlineData("wait 30m, send-word cart 2, wait 10m, reload, wait 20m")]
    [InlineData("send-word cart 2 - 30, reload, wait 1h")]
    [InlineData("send-word cart 2 - 30, wait 20m, reload, wait 20m, wait 20m")]
    [InlineData("send-word cart 2 - 60, wait 30m, reload, wait 30m")]
    public void A_message_changes_where_a_party_goes_next_and_gives_it_no_extra_turn(string commands)
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch));
        string[] all = commands.Split(", ");
        play.Do(all[..^1]);
        Assert.Equal((0, 1), play.Cart);
        Assert.Equal("road:hall", play.Where("road.cart").Area.QualifiedId);
        play.Do(all[^1]);
        Assert.Equal((1 * Hour, (2, 2)), (play.Runner.State.Time.GameMs, play.Cart));
        Assert.Equal(("road:yard", 1), (play.Where("road.cart").Area.QualifiedId, play.Where("road.cart").X));
        Assert.Equal((0m, 1m), (play.Var("seen"), play.Var("left")));

        // Its route goes on from there: two turns at stop 2, then the hall.
        play.Do("wait 1h");
        Assert.Equal((2, 1), play.Cart);
        play.Do("reload", "wait 1h");
        Assert.Equal((0, 1), play.Cart);
        Assert.Equal(1m, play.Var("seen"));
    }

    [Fact]
    public void Messages_and_reads_share_one_plan()
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch));
        string Plan() => Assert.Single(play.Do("plan")).Describe();
        Assert.Equal("""{"stop":0,"wait":1,"next_stop":1}""", Plan());
        play.Do("send-word cart - 3", "wait 1h");
        Assert.Equal("""{"stop":0,"wait":2,"next_stop":1}""", Plan());

        // Told while off the map, it does as told once it is back.
        play.Do("cart-off", "send-word cart 2 1", "wait 5h", "reload", "cart-on");
        Assert.Equal("""{"stop":0,"wait":1,"next_stop":2}""", Plan());
        play.Do("wait 1h");
        Assert.Equal((2, 2), play.Cart);

        // The save has it once, in the party's group.
        Assert.Equal(1, play.Save.Split("next_stop").Length - 1);
        Assert.DoesNotContain("route_index", play.Save, StringComparison.Ordinal);
    }

    [Fact]
    public void A_message_to_a_stop_the_route_has_not_stops_time_and_the_party_can_be_set_aside()
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch));
        List<PlayFact> facts = play.Do("wait 30m", "send-word cart 3", "wait 1h");
        Assert.Contains("a stop of its route, 0 to 2, not 3", Assert.Single(facts.OfType<GroupFailedFact>()).Cause, StringComparison.Ordinal);
        Assert.Equal(30 * Minute, play.Runner.State.Time.GameMs);
        play.Do("reload", "simulation set_aside", "turn-now 1");
        Assert.Equal((90 * Minute, (0, 1)), (play.Runner.State.Time.GameMs, play.Cart));
    }

    [Theory]
    [InlineData("stop-cart")]
    [InlineData("start-cart")]
    public void Only_Tales_starts_and_stops_its_own_groups(string command)
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch));
        List<PlayFact> facts = play.Runner.Execute(command, DeterministicRandom.Shared);
        Assert.Contains("actors:roaming is Tales' own", Assert.Single(facts.OfType<ScriptFailedFact>()).Reason, StringComparison.Ordinal);
        Assert.NotNull(play.Groups.Find("actors:roaming", "road.cart"));
    }

    /// <summary>
    /// At 01:00 the cart opens its stall. The others are due then too. The dray can't open a stall over the
    /// cart's, and the van still moves on, though the event for its leaving waits until the stall closes.
    /// </summary>
    [Theory]
    [InlineData("wait 1h")]
    [InlineData("wait 30m, reload, wait 30m")]
    public void Parties_due_at_one_moment_all_take_their_turn_and_one_stall_opens(string wait)
    {
        using TempModules scratch = new();
        string Like(string id) => Cart.Replace("\"cart\"", $"\"{id}\"", StringComparison.Ordinal);
        Play play = new(scratch, Write(scratch, $"{Cart}, {Like("dray")}, {Like("van")}", Script + """

            hook("roaming.turn", (q) => {
                if (q.party === "road.van") return false;
                op({ op: "engage", who: q.party });
                return true;
            });
            """));
        List<PlayFact> facts = play.Do(wait.Split(", "));
        Assert.Equal(1 * Hour, play.Runner.State.Time.GameMs);
        Assert.Equal((0, 0, 1), (play.StopOf("road.cart"), play.StopOf("road.dray"), play.StopOf("road.van")));
        Assert.Single(facts, fact => fact.Describe().Contains("finds the party busy", StringComparison.Ordinal));
        Assert.Equal("road:cart_stall", ShopDomain.StateOf(play.Runner.State.Domains).Open?.QualifiedId);
        Assert.Equal(0m, play.Var("left"));

        play.Do("reload", "leave");
        Assert.Equal(1m, play.Var("left"));
    }

    /// <summary>What a departure shows the player doesn't hold the party back, so it is seen leaving once.</summary>
    [Fact]
    public void A_departure_that_asks_something_of_the_player_happens_once()
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch, Cart.Replace("cart_leaves", "cart_stall", StringComparison.Ordinal)));
        play.Do("wait 1h");
        Assert.NotNull(ShopDomain.StateOf(play.Runner.State.Domains).Open);
        Assert.Equal((1, 1), play.Cart);
        play.Do("leave", "wait 1h");
        Assert.Null(ShopDomain.StateOf(play.Runner.State.Domains).Open);
        Assert.Equal((2, 2), play.Cart);
    }

    /// <summary>
    /// A band on its way keeps its people, their wounds, its stash and its next stop through a save. Whoever is taken
    /// from it on the way stays behind, and it goes on as before.
    /// </summary>
    [Fact]
    public void A_band_keeps_its_people_wounds_stash_and_plan_across_a_save_and_a_capture()
    {
        using TempModules scratch = new();
        string band = """
            { "type": "party", "id": "band", "name": "Band", "members": [{ "character": "carter", "count": 3 }], "items": ["tiny-rules:nail"], "money": { "tiny-rules:gold": 12 }, "route": [
              { "area": "hall", "at": [2, 0] }, { "area": "yard", "at": [0, 0] }, { "area": "yard", "at": [1, 0], "wait": 2 } ] },
            { "type": "party", "id": "captors", "name": "Captors", "members": [{ "character": "carter", "count": 1 }], "position": { "area": "hall", "at": [1, 0] } }
            """;
        Play play = new(scratch, Write(scratch, band, Script.Replace("road.cart", "road.band", StringComparison.Ordinal) + """

            command("wound", (words) => { op({ op: "apply", creature: party("road.band").members[Number(words[1])]!.id, do: { op: "damage", track: "tiny-rules:hp", amount: words[2]! } }); });
            command("capture", () => { op({ op: "join_party", party: "road.captors", character: party("road.band").members[1]!.id }); });
            """));
        CharacterParty Band() => play.Runner.State.Characters.AllCharacters.FindParty("road.band")!;
        string Told() => string.Join(' ', Band().Members.Select(member => $"{member.Id}:{member.Tracks["hp"].Current}"))
            + $" {Band().Stash.Copies.Count()} {Band().Balances["gold"]} {Band().Position!.Area.Id} {play.StopOf("road.band")}";

        List<string> people = [.. Band().Members.Ids];
        play.Do("wound 0 1", "wound 2 3", "wait 1h");
        string before = Told();
        Assert.Equal($"{people[0]}:3 {people[1]}:4 {people[2]}:1 1 12 yard 1", before);
        play.Do("reload");
        Assert.Equal(before, Told());

        play.Do("send-word band 0", "capture", "reload", "wait 1h");
        Assert.Equal($"{people[0]}:3 {people[2]}:1 1 12 hall 0", Told());
        Assert.Equal("hall", play.Runner.State.Characters.AllCharacters.Find(people[1])!.Party!.Position!.Area.Id);
        Assert.Equal("road.captors", play.Runner.State.Characters.AllCharacters.Find(people[1])!.Party!.Id);
        play.Do("wait 1h");
        Assert.Equal($"{people[0]}:3 {people[2]}:1 1 12 yard 1", Told());
    }

    /// <summary>A party a group directs keeps off its route, and takes it up again when it is handed over (#12121).</summary>
    [Fact]
    public void A_party_on_a_route_waits_while_a_group_directs_it()
    {
        using TempModules scratch = new();
        Play play = new(scratch, Write(scratch, script: Script + """

            command("take-cart", () => { op({ op: "claim", party: "road.cart", simulation: "clerks", group: "clerk" }); });
            command("give-cart", () => { op({ op: "hand_over", party: "road.cart" }); });
            """));
        play.Do("clerk 100000", "wait 1h", "take-cart");
        CharacterPosition at = play.Where("road.cart");
        play.Do("wait 5h", "reload", "wait 5h", "turn-now 2");
        Assert.Equal((at.Area.QualifiedId, at.X), (play.Where("road.cart").Area.QualifiedId, play.Where("road.cart").X));
        Assert.Single(play.WakesOf("road.cart"));
        play.Do("give-cart", "wait 1h");
        Assert.Equal((2, 2), play.Cart);
    }

    /// <summary>On a journey the player's party is on no map, so nobody comes or goes in front of it (#12120).</summary>
    [Fact]
    public void A_party_on_a_journey_sees_no_one_come_or_go()
    {
        using TempModules scratch = new();
        string directory = Write(scratch);
        Play there = new(scratch, directory);
        there.Do("wait 1d");
        Assert.True(there.Var("seen") > 0 && there.Var("left") > 0);

        Play away = new(scratch, directory);
        away.Do("run walk");
        Assert.Equal((Day, "yard"), (away.Runner.State.Time.GameMs, away.Runner.State.Area.Id));
        Assert.Equal((0m, 0m), (away.Var("seen"), away.Var("left")));
        Assert.Equal(there.Cart, away.Cart);
    }

    [Fact]
    public void Thirty_days_of_shops_and_roaming_parties_are_the_same_however_they_are_split()
    {
        using TempModules scratch = new();
        string directory = Write(scratch, clock: "\"clock\": { \"mode\": \"real_time\" },");
        (int code, string text) = Cli(scratch, "sim", "world", directory, "--days", "30", "--check-splits");
        Assert.True(code == TalesCli.Ok, text);
        Assert.Contains("the same as in one jump", text);
    }
}
