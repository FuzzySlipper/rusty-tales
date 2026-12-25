using System.Text;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Flows;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;
using Xunit;

namespace RustyTales.Tests;

/// <summary>Breath under water (#12580): a ferry's hold fills, with the crew, a diver and a boy in it.</summary>
public sealed class DrowningTests
{
    private const string Hold = "ferry:hold";
    private const int StepMs = 50;
    private const decimal Whole = 100;

    /// <summary>How long everyone holds their breath, how often it hurts then and how much, as <see cref="Drowns"/> says.</summary>
    private const int AfterMs = 2000, EveryMs = 500;
    private const decimal Hurts = 3;

    private const string Drowns = """
        "drowns": { "after": 2, "every": 0.5, "operations": [{ "op": "damage", "track": "ferry-rules:hp", "amount": "3", "damage_type": "drowning" }] }
        """;

    /// <summary>Over everyone's eyes, and between the boy's and those of the crew.</summary>
    private const double Deep = 2, Low = 1.2;

    /// <summary>The water a host would answer, set by hand: as deep over all of the floor.</summary>
    private sealed class Flood : IAreaFlows
    {
        public double Depth { get; set; }

        public string Area => Hold;

        public bool Pending { get; set; }

        public AirAt Air(WorldPoint at) => default;

        public WaterAt Water(WorldPoint at) => at.Z < Depth ? new WaterAt(Depth - at.Z, 0, 0, 0) : default;

        public double Heat { get; set; }

        public FireAt Fire(WorldPoint at) => new(Heat > 0, Heat);

        public bool Live { get; set; }

        public IReadOnlyList<double?> Shock(WorldPoint from, double reach, IReadOnlyList<WorldPoint> feet) => [.. feet.Select(_ => Live ? 0 : (double?)null)];

        public double SeenThrough(WorldPoint from, WorldPoint to) => 1;
    }

    [Fact]
    public void WhoeverIsUnderForTooLongIsHurtUntilTheirHeadIsOut() => Play((_, runner, flood) =>
    {
        Wait(runner, AfterMs + EveryMs);
        Assert.Equal((Whole, Whole), (Health(runner, "crew"), Health(runner, "mate")));

        flood.Depth = Deep;
        Wait(runner, AfterMs - StepMs);
        Assert.Equal((Whole, Whole), (Health(runner, "crew"), Health(runner, "mate")));
        Wait(runner, StepMs);
        Assert.Equal((Whole - Hurts, Whole - Hurts), (Health(runner, "crew"), Health(runner, "mate")));
        Wait(runner, EveryMs - StepMs);
        Assert.Equal(Whole - Hurts, Health(runner, "crew"));
        Wait(runner, StepMs + EveryMs);
        Assert.Equal((Whole - (3 * Hurts), Whole - (3 * Hurts)), (Health(runner, "crew"), Health(runner, "mate")));

        // One breath, and all of the air is back.
        flood.Depth = Low;
        Wait(runner, StepMs);
        flood.Depth = Deep;
        Wait(runner, AfterMs - StepMs);
        Assert.Equal(Whole - (3 * Hurts), Health(runner, "crew"));
        Wait(runner, StepMs);
        Assert.Equal(Whole - (4 * Hurts), Health(runner, "crew"));
    });

    [Fact]
    public void OneWhoNeedsNoAirLosesNothing() => Play((_, runner, flood) =>
    {
        flood.Depth = Deep;
        Wait(runner, AfterMs + EveryMs);
        Assert.Equal((Whole - (2 * Hurts), Whole), (Health(runner, "mate"), Health(runner, "diver")));
    });

    [Fact]
    public void ASmallOneGoesUnderBeforeATallOne() => Play((_, runner, flood) =>
    {
        flood.Depth = Low;
        Wait(runner, AfterMs);
        Assert.Equal((Whole, Whole, Whole - Hurts), (Health(runner, "crew"), Health(runner, "mate"), Health(runner, "boy")));
    });

    [Fact]
    public void NobodyDrownsWhereTheAreaDoesNotSaySo() => Play(
        (_, runner, flood) =>
        {
            flood.Depth = Deep;
            Wait(runner, AfterMs * 3);
            Assert.Equal((Whole, Whole), (Health(runner, "crew"), Health(runner, "boy")));
            Assert.Contains("air null", Say(runner, "breath party"), StringComparison.Ordinal);
            Assert.True(Drowning.PartyIsUnder(runner));
            Assert.False(StateOf(runner).Changed);
        },
        wading: "\"speed\": 0.5");

    /// <summary>A script reads the air that is left to whom, by the names it is told of who went under and came up.</summary>
    [Fact]
    public void AScriptReadsTheAirThatIsLeftAndIsToldOfWhoGoesUnder() => Play((_, runner, flood) =>
    {
        Assert.Contains("air 2 ", Say(runner, "breath party"), StringComparison.Ordinal);
        Assert.Contains("air null", Say(runner, "breath nobody"), StringComparison.Ordinal);

        flood.Depth = Low;
        string told = Wait(runner, StepMs);
        Assert.Contains("ferry:hold boy under", told, StringComparison.Ordinal);
        Assert.Equal(1, Times(told, " under"));
        Wait(runner, 500 - StepMs);
        Assert.Contains("air 1.5 ", Say(runner, "breath boy"), StringComparison.Ordinal);
        Assert.Contains("air 2 ", Say(runner, "breath party"), StringComparison.Ordinal);

        flood.Depth = Deep;
        told = Wait(runner, StepMs);
        foreach (string who in (string[])["party", TacticsArea.CompanionBodyId(runner.State.Party[1].Id), "mate", "diver"])
        {
            Assert.Contains($"ferry:hold {who} under", told, StringComparison.Ordinal);
        }

        Assert.Equal(4, Times(told, " under"));
        Assert.Equal(0, Times(Wait(runner, AfterMs), " under"));
        Assert.Contains("air 0 ", Say(runner, "breath party"), StringComparison.Ordinal);

        flood.Depth = 0;
        told = Wait(runner, StepMs);
        Assert.Contains("ferry:hold party up after 2.05", told, StringComparison.Ordinal);
        Assert.Contains("ferry:hold boy up after 2.55", told, StringComparison.Ordinal);
        Assert.Equal(5, Times(told, " up after"));
        Assert.Contains("air 2 ", Say(runner, "breath party"), StringComparison.Ordinal);
        Assert.Empty(StateOf(runner).Under);
    });

    /// <summary>A save made under water goes on with the breath everyone had, also while the host still reads the rooms and has no water in them yet.</summary>
    [Fact]
    public void ASaveUnderWaterGoesOnWithTheSameBreath()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = Start(set, engine, new Flood { Depth = Deep });
            Wait(runner, AfterMs - (2 * StepMs));
            string save = SaveFile.ToJson(runner.State, set);
            runner.DisposeSpatial();

            List<ModuleDiagnostic> problems = [];
            CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(save), "save.json", set, problems);
            Assert.True(loaded is not null && problems.Count == 0, string.Join("\n", problems.Select(problem => problem.Message)));
            Assert.Equal(save, SaveFile.ToJson(loaded, set));

            Flood flood = new() { Pending = true };
            CampaignRunner again = new(set.Rules!, loaded) { SpatialBackend = new EngineSpatialBackend(engine.Spatial), HostFillsVoxels = true, Flows = flood };
            Assert.Equal(0, Times(Wait(again, 10 * StepMs), " up after"));
            (flood.Pending, flood.Depth) = (false, Deep);
            Assert.Equal(0, Times(Wait(again, StepMs), " under"));
            Assert.Equal((Whole, Whole), (Health(again, "crew"), Health(again, "mate")));
            Wait(again, StepMs);
            Assert.Equal((Whole - Hurts, Whole - Hurts), (Health(again, "crew"), Health(again, "mate")));
            again.DisposeSpatial();
        });
    }

    [Theory]
    [InlineData("""7""", "under")]
    [InlineData("""{ "party": "long" }""", "under['party']")]
    [InlineData("""{ "party": -5 }""", "under['party']")]
    [InlineData("""{ "party": 0.5 }""", "under['party']")]
    public void WhoeversBreathIsDamagedInASaveHasAllOfIt(string under, string path)
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = Start(set, engine, new Flood { Depth = Deep });
            Wait(runner, StepMs);
            string save = SaveFile.ToJson(runner.State, set);
            runner.DisposeSpatial();
            JsonNode json = JsonNode.Parse(save)!;
            JsonObject features = Assert.Single(Within(json), node => node.ContainsKey("flows"));
            features["flows"]![Hold]!["under"] = JsonNode.Parse(under);

            List<ModuleDiagnostic> problems = [], warnings = [];
            CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(json.ToJsonString()), "save.json", set, problems, warnings);
            Assert.True(loaded is not null && problems.Count == 0, string.Join("\n", problems.Select(problem => problem.Message)));
            Assert.EndsWith(path, Assert.Single(warnings).JsonPath, StringComparison.Ordinal);
            Assert.Empty(FlowsDomain.StateOf(loaded.Domains).Areas[Hold].Under);
        });

        static IEnumerable<JsonObject> Within(JsonNode? node) => node switch
        {
            JsonObject fields => fields.SelectMany(field => Within(field.Value)).Prepend(fields),
            JsonArray items => items.SelectMany(Within),
            _ => [],
        };
    }

    /// <summary>When the player goes on as another of the squad, each of the two keeps the breath they have.</summary>
    [Fact]
    public void WhoeverThePlayerGoesOnAsKeepsTheirOwnBreath() => Play((_, runner, flood) =>
    {
        // The companion's body is lower than the player's eyes, so they went under half a second before.
        string bea = TacticsArea.CompanionBodyId(runner.State.Party[1].Id), ada = TacticsArea.CompanionBodyId(runner.State.Party[0].Id);
        const double between = 1.45;
        flood.Depth = between;
        Wait(runner, 500);
        flood.Depth = Deep;
        Wait(runner, 500);
        Assert.Equal((500, 1000), (StateOf(runner).Under["party"], StateOf(runner).Under[bea]));

        Assert.Contains("Switched pointman to Bea", Say(runner, "lead 2"), StringComparison.Ordinal);
        Assert.Equal((1000, 500), (StateOf(runner).Under["party"], StateOf(runner).Under[ada]));
        Assert.DoesNotContain(bea, StateOf(runner).Under.Keys);
        string told = Wait(runner, StepMs);
        Assert.Equal((0, 0), (Times(told, " under"), Times(told, " up after")));
        Assert.Equal((1050, 550), (StateOf(runner).Under["party"], StateOf(runner).Under[ada]));
    });

    /// <summary>When the one the player is drowns, the player goes on as the next, who has their own breath and is hurt in the same step, once (R12580-3).</summary>
    [Fact]
    public void ALeaderWhoDrownsLeavesTheNextTheirOwnBreath() => Play(
        (_, runner, flood) =>
        {
            flood.Depth = Deep;
            Wait(runner, AfterMs - StepMs);
            Assert.Equal(Whole, Bea(runner));
            Wait(runner, StepMs);
            BeaLeads(runner);
            Assert.Equal((Whole - Heavy, AfterMs), (Bea(runner), StateOf(runner).Under["party"]));
            Wait(runner, StepMs);
            Assert.Equal((Whole - Heavy, AfterMs + StepMs), (Bea(runner), StateOf(runner).Under["party"]));
            Assert.Equal(["party"], StateOf(runner).Under.Keys.Where(who => who is "party" || who.StartsWith(TacticsArea.CompanionBodyPrefix, StringComparison.Ordinal)));
            Wait(runner, EveryMs - (2 * StepMs));
            Assert.Equal(Whole - Heavy, Bea(runner));
        },
        wading: Drowns.Replace("\"amount\": \"3\"", $"\"amount\": \"{Heavy}\"", StringComparison.Ordinal),
        adasHealth: AdaIsWeak);

    /// <summary>The same for a fire and for a current in the water: whoever goes on as the party is hurt as often as everyone else.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALeaderWhoFallsLeavesTheNextTheirOwnHurt(bool burns) => Play(
        (set, runner, flood) =>
        {
            if (burns)
            {
                flood.Heat = 10;
                Wait(runner, 1000);
            }
            else
            {
                flood.Live = true;
                runner.RunEvent(set.Rules!.Find(DefinitionTypes.Event, "ferry:cable", out _)!, DeterministicRandom.Shared);
            }

            BeaLeads(runner);
            Assert.Equal((Whole - Heavy, Whole - Heavy), (Bea(runner), Health(runner, "mate")));
        },
        adasHealth: AdaIsWeak);

    /// <summary>A hit that <see cref="AdaIsWeak"/> doesn't live through, and the others do once.</summary>
    private const int Heavy = 60, AdaIsWeak = 50;

    private static decimal Bea(CampaignRunner runner) => runner.State.Party[1].Tracks["hp"].Current!.Value;

    private static void BeaLeads(CampaignRunner runner)
    {
        Assert.False(runner.State.Ended);
        Assert.Equal(runner.State.Party[1].Id, TacticsDomain.StateOf(runner.State.Domains).ActiveLeaderId);
    }

    [Theory]
    [InlineData("""{ "after": 0, "operations": [] }""", "flows.wading.drowns.after")]
    [InlineData("""{ "every": -1, "operations": [] }""", "flows.wading.drowns.every")]
    [InlineData("""{ "after": 20 }""", "flows.wading.drowns")]
    public void AnAreaIsToldWhatIsWrongWithHowOneDrowns(string drowns, string path)
    {
        using TempModules scratch = new();
        Assert.EndsWith(path, Assert.Single(Load(scratch, $"\"drowns\": {drowns}", valid: false).Diagnostics).JsonPath, StringComparison.Ordinal);
    }

    private static void Play(Action<ModuleSet, CampaignRunner, Flood> play, string wading = Drowns, int adasHealth = 100)
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, wading, adasHealth: adasHealth);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            Flood flood = new();
            CampaignRunner runner = Start(set, engine, flood);
            play(set, runner, flood);
            runner.DisposeSpatial();
        });
    }

    private static CampaignRunner Start(ModuleSet set, IEngineContext engine, IAreaFlows flows)
    {
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1))
        {
            SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            HostFillsVoxels = true,
        };
        runner.Begin(DeterministicRandom.Shared);
        runner.Flows = flows;
        return runner;
    }

    private static AreaFlowState StateOf(CampaignRunner runner) => FlowsDomain.StateOf(runner.State.Domains).For(runner.State.Area);

    private static string Wait(CampaignRunner runner, int ms)
    {
        StringBuilder told = new();
        for (int passed = 0; passed < ms; passed += StepMs)
        {
            told.AppendJoin('\n', runner.Advance(StepMs, DeterministicRandom.Shared).Select(fact => fact.Describe())).AppendLine();
        }

        return told.ToString();
    }

    private static string Say(CampaignRunner runner, string command) =>
        string.Join("\n", runner.Execute(command, DeterministicRandom.Shared).Select(fact => fact.Describe()));

    private static int Times(string text, string part) => text.Split(part).Length - 1;

    private static decimal Health(CampaignRunner runner, string body) =>
        runner.Execute("members", DeterministicRandom.Shared).OfType<MembersFact>().Single().Members.First(member => member.Body == body).Tracks.Single(track => track.Id == "hp").Current!.Value;

    private static ModuleSet Load(TempModules scratch, string wading = Drowns, bool valid = true, int adasHealth = 100)
    {
        scratch.Module("ferry-rules", "ruleset");
        scratch.Write("ferry-rules/rules.json", """
            [
              { "type": "attribute", "id": "aim", "name": "Aim", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Hit Points", "min": 0, "max": "100", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["aim"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "sailor", "name": "Sailor", "levels": [{ "xp": 0, "hp": "100" }] },
              { "type": "action", "id": "shove", "name": "Shove", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "track": "hp", "amount": "5" }] },
              { "type": "character", "id": "deckhand", "name": "Deckhand", "vitals": { "tracks": { "hp": "100" } }, "stats": { "aim": 5 }, "combat": { "actions": [{ "action": "shove" }] } },
              { "type": "character", "id": "suited", "name": "Diver", "vitals": { "tracks": { "hp": "100" } }, "stats": { "aim": 5 }, "combat": { "actions": [{ "action": "shove" }] }, "modifiers": [{ "damage_type": "drowning", "multiplier": "0" }] },
              { "type": "combat", "id": "fight", "name": "Combat", "track": "hp", "round_seconds": 6, "budget": [{ "id": "action", "per_turn": 1 }], "initiative": "self.aim",
                "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "defeated": "self.hp <= 0", "dead": "never" }
            ]
            """);
        scratch.Module("ferry-art", "assets");
        string dir = scratch.Module("ferry", "campaign", requires: """{ "id": "ferry-rules", "version": "^0.1.0" }, { "id": "ferry-art", "version": "^0.1.0" }""");
        File.WriteAllBytes(Path.Combine(dir, "plank.png"), TestFiles.SolidPng(4, 4, 120, 70, 60));
        scratch.Write("ferry/module.json", """
            { "format": 1, "id": "ferry", "kind": "campaign", "version": "0.1.0", "title": "Ferry", "requires": [{ "id": "ferry-rules", "version": "^0.1.0" }, { "id": "ferry-art", "version": "^0.1.0" }], "provenance": "Test fixture.", "scripts": { "files": ["scripts/hold.ts"] } }
            """);
        const string script = """
            command("breath", (words) => { say(`air ${world.breath(words[1]!)} for ${words[1]}`); });
            on("flows.went_under", (e) => { say(`${e.area} ${e.who} under`); });
            on("flows.came_up", (e) => { say(`${e.area} ${e.who} up after ${e.seconds}`); });
            """;
        scratch.Write("ferry/scripts/hold.ts", script);
        scratch.Write("ferry/scripts/out/hold.js", script.Replace("]!)", "])", StringComparison.Ordinal));
        string Crew(string id, string name, int health) => $$"""
            { "type": "character", "id": "{{id}}", "name": "{{name}}", "vitals": { "tracks": { "hp": { "current": {{health}}, "max": 100 } } }, "stats": { "aim": 10 },
              "progression": { "creation": "ferry-rules:standard", "levels": [{ "class": "ferry-rules:sailor", "gain": 100 }], "experience": 0 }, "belongings": { "balances": { "gold": 0 } } }
            """;
        scratch.Write("ferry/all.json", $$"""
            [
              { "type": "asset", "id": "plank", "media": "image", "file": "plank.png" },
              { "type": "surface_set", "id": "set", "surfaces": { "plank": { "texture": "plank", "density": 600 } } },
              {{Crew("ada", "Ada", adasHealth)}},
              {{Crew("bea", "Bea", 100)}},
              { "type": "body", "id": "sailor", "name": "Sailor", "faction": "party", "step_ms": 300, "radius": 0.3, "height": 1.6 },
              { "type": "body", "id": "tall", "name": "Tall", "faction": "crew", "step_ms": 300, "radius": 0.3, "height": 1.8 },
              { "type": "body", "id": "small", "name": "Small", "faction": "crew", "step_ms": 300, "radius": 0.3, "height": 1.2 },
              {
                "type": "area", "id": "hold", "name": "Hold", "renderer": "voxels", "clock": { "mode": "real_time" },
                "continuous": { "body_radius": 0.25, "body_height": 1.7, "eye_height": 1.5, "walk_speed": 4, "strafe_speed": 4 },
                "voxels": { "surfaces": "set", "walls": "plank", "floors": "plank", "resolution": 8, "ceiling": 24, "cell_size": 1, "eye_height": 1.5 },
                "flows": { "water": {}, "wading": { {{wading}} }, "fire": { "hurts": { "from": 5, "every": 1, "operations": [{ "op": "damage", "track": "ferry-rules:hp", "amount": "{{Heavy}}", "damage_type": "fire" }] } } },
                "map": ["+--+--+--+--+--+--+--+--+", "|                       |", "+--+--+--+--+--+--+--+--+"],
                "entries": { "start": { "at": [1, 0], "pos": [1.5, 0.5, 0], "facing": "east", "yaw": 90 } }
              },
              { "type": "event", "id": "cable", "kind": "shock", "pos": [1.5, 0.5, 0.1], "reach": 9, "operations": [{ "op": "damage", "track": "ferry-rules:hp", "amount": "{{Heavy}}", "damage_type": "electric" }] },
              { "type": "tactical_behavior", "id": "stays", "name": "Stays", "think_ms": 200, "sight": 1, "start": "stay", "states": { "stay": { "do": "patrol" } } },
              { "type": "tactics", "id": "hold_people", "area": "hold", "companions": { "enabled": true, "body": "sailor", "default_behavior": "stays", "slots": [[0, 1]] }, "bodies": [
                { "id": "crew", "body": "sailor", "party": true },
                { "id": "mate", "body": "tall", "pos": [3.5, 0.5, 0], "members": [{ "id": "m1", "character": "ferry-rules:deckhand", "name": "Mate" }] },
                { "id": "diver", "body": "tall", "pos": [5.5, 0.5, 0], "members": [{ "id": "m1", "character": "ferry-rules:suited", "name": "Diver" }] },
                { "id": "boy", "body": "small", "pos": [7.5, 0.5, 0], "members": [{ "id": "m1", "character": "ferry-rules:deckhand", "name": "Boy" }] } ] },
              { "type": "campaign", "id": "run", "name": "Run", "clock": { "step_ms": 50 }, "party": { "min": 1, "max": 2 }, "starting_party": ["ada", "bea"], "start": { "area": "hold", "entry": "start" } }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(dir, [scratch.Root]);
        Assert.True(set.IsValid == valid, string.Join("\n", set.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));
        return set;
    }
}
