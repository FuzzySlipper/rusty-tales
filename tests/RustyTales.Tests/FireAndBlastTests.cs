using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Flows;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;
using BlastCharge = RustyTales.Core.Domains.Flows.BlastCharge;
using BlastFront = RustyTales.Core.Domains.Flows.BlastFront;

namespace RustyTales.Tests;

/// <summary>Fire, charges and currents in voxel areas (#12500): a foundry whose data alone burns, bursts and sparks.</summary>
public sealed class FireAndBlastTests
{
    private const string Forge = "foundry:forge";
    private const decimal Whole = 100;

    /// <summary>What a host would answer, set by hand.</summary>
    private sealed class StillFlows : IAreaFlows
    {
        /// <summary>Kilowatts a square metre west of the door.</summary>
        public double Heat { get; set; }

        public string Area => Forge;

        public bool Pending => false;

        public AirAt Air(WorldPoint at) => default;

        public WaterAt Water(WorldPoint at) => default;

        public FireAt Fire(WorldPoint at) => new(Heat > 0, at.X < 4 ? Heat : 0);

        public IReadOnlyList<double?> Shock(WorldPoint from, double reach, IReadOnlyList<WorldPoint> feet) =>
            [.. feet.Select(at => Math.Abs(at.X - from.X) <= reach ? Math.Abs(at.X - from.X) : (double?)null)];

        public double SeenThrough(WorldPoint from, WorldPoint to) => 1;
    }

    private const string Surfaces = """
        { "brick": { "texture": "brick", "density": 1800, "stands": 25 },
          "oak": { "texture": "brick", "density": 600, "stands": 8, "burns": { "like": "timber", "chars": "coal", "seconds": 40 } },
          "coal": { "texture": "brick", "density": 300, "stands": 4, "burns": { "like": "char" } },
          "iron": { "texture": "brick", "density": 7800, "conducts": true } }
        """;

    private const string Flows = """
        { "fire": { "hurts": { "from": 5, "every": 0.5, "operations": [{ "op": "damage", "track": "foundry-rules:hp", "amount": "3", "damage_type": "fire" }] },
                    "sources": [{ "id": "hearth", "pos": [0.5, 0.5, 0.5], "heat": 20, "on": false, "fx": "jet" }] },
          "blasts": { "throws": 3, "hurts": { "from": 10, "full": 60 } } }
        """;

    private static ModuleSet Load(TempModules scratch, string flows = Flows, string surfaces = Surfaces, string charge = """{ "kilograms": 0.5, "smoke": 40, "lights": 1 }""", bool valid = true, bool breakable = true, string floors = "brick", string atmosphere = "{}", string start = "forge")
    {
        scratch.Module("foundry-rules", "ruleset");
        scratch.Write("foundry-rules/rules.json", """
            [
              { "type": "attribute", "id": "aim", "name": "Aim", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Hit Points", "min": 0, "max": "100", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["aim"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "smith", "name": "Smith", "levels": [{ "xp": 0, "hp": "100" }] },
              { "type": "action", "id": "shove", "name": "Shove", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "track": "hp", "amount": "5" }] },
              { "type": "character", "id": "keg", "name": "Keg", "vitals": { "tracks": { "hp": "20" } }, "stats": { "aim": 1 }, "combat": { "actions": [{ "action": "shove" }] } },
              { "type": "character", "id": "guard", "name": "Guard", "vitals": { "tracks": { "hp": "100" } }, "stats": { "aim": 5 }, "combat": { "actions": [{ "action": "shove" }], "xp": 10 } },
              { "type": "combat", "id": "fight", "name": "Combat", "track": "hp", "round_seconds": 6, "budget": [{ "id": "action", "per_turn": 1 }], "initiative": "self.aim",
                "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "defeated": "self.hp <= 0", "dead": "never" }
            ]
            """);
        scratch.Module("foundry-art", "assets");
        string dir = scratch.Module("foundry", "campaign", requires: """{ "id": "foundry-rules", "version": "^0.1.0" }, { "id": "foundry-art", "version": "^0.1.0" }""");
        File.WriteAllBytes(Path.Combine(dir, "brick.png"), TestFiles.SolidPng(4, 4, 120, 70, 60));
        scratch.Write("foundry/all.json", $$"""
            [
              { "type": "asset", "id": "brick", "media": "image", "file": "brick.png" },
              { "type": "fx", "id": "jet", "name": "Jet", "particles": [{ "sprite": "brick" }] },
              { "type": "surface_set", "id": "set", "surfaces": {{surfaces}} },
              { "type": "character", "id": "ada", "name": "Ada", "vitals": { "tracks": { "hp": { "current": 100, "max": 100 } } }, "stats": { "aim": 10 },
                "progression": { "creation": "foundry-rules:standard", "levels": [{ "class": "foundry-rules:smith", "gain": 100 }], "experience": 0 }, "belongings": { "balances": { "gold": 0 } } },
              { "type": "event", "id": "keg_bursts", "kind": "blast", "radius": 3, "damage": "40", "charge": {{charge}} },
              { "type": "event", "id": "shell_bursts", "kind": "blast", "radius": 3, "damage": "40", "origin": [1.5, 0.5, 0.5], "charge": {{charge}} },
              { "type": "event", "id": "dice_bursts", "kind": "blast", "radius": 3, "damage": "6d6", "origin": [1.5, 0.5, 0.5], "charge": {{charge}} },
              { "type": "event", "id": "vault_bursts", "kind": "blast", "radius": 3, "damage": "12", "origin": [7.5, 0.5, 0.5], "charge": {{charge}} },
              { "type": "event", "id": "bench_bursts", "kind": "blast", "radius": 3, "damage": "16", "origin": [5.5, 0.5, 0.5], "charge": {{charge}} },
              { "type": "event", "id": "cable_falls", "kind": "shock", "pos": [1.5, 0.5, 0.1], "reach": 2, "operations": [{ "op": "damage", "track": "foundry-rules:hp", "amount": "7" }], "text": "The cable falls." },
              { "type": "event", "id": "lamp_falls", "kind": "set_flows", "fire": [{ "id": "hearth" }, { "id": "lamp", "pos": [2.5, 0.5, 0.2], "heat": 9, "seconds": 30 }],
                "flares": [{ "pos": [2.5, 0.5, 0.3], "size": [1, 1, 1] }], "douses": [{ "pos": [6.5, 0.5, 0.5], "size": [1, 1, 1], "litres": 20 }] },
              { "type": "body", "id": "smith_body", "name": "Smith", "faction": "party", "step_ms": 300, "radius": 0.3, "height": 1.7 },
              { "type": "body", "id": "guard_body", "name": "Guard", "faction": "guards", "step_ms": 300, "radius": 0.3, "height": 1.7 },
              { "type": "body", "id": "keg_body", "name": "Keg", "faction": "props", "step_ms": 1000, "radius": 0.3, "height": 1 },
              {
                "type": "area", "id": "forge", "name": "Forge", "renderer": "voxels", "clock": { "mode": "real_time" },
                "continuous": { "body_radius": 0.25, "body_height": 1.7, "eye_height": 1.5, "walk_speed": 4, "strafe_speed": 4 },
                "voxels": { "surfaces": "set", "walls": "brick", "floors": "{{floors}}", "doors": "oak", "resolution": 8, "ceiling": 24, "door_height": 16, "cell_size": 1, "eye_height": 1.5, "breakable": {{(breakable ? "true" : "false")}} },
                "flows": {{flows}},
                "atmosphere": {{atmosphere}},
                "map": ["+--+--+--+--+--+--+--+--+", "|           D        D  |", "+--+--+--+--+--+--+--+--+"],
                "doors": [{ "id": "gate", "at": [3, 0], "facing": "east", "locked": true, "blasts": true, "open_when": "false" }, { "id": "vault", "at": [6, 0], "facing": "east", "locked": true, "open_when": "false" }],
                "entries": { "start": { "at": [0, 0], "pos": [0.5, 0.5, 0], "facing": "east", "yaw": 90 } }
              },
              { "type": "event", "id": "into_the_forge", "kind": "teleport", "area": "forge", "entry": "start" },
              {
                "type": "area", "id": "yard", "name": "Yard", "renderer": "place_mesh", "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [8, 4, 4] }, "walk_speed": 4,
                  "surfaces": [{ "id": "gate", "kind": "hazard", "min": [2, 0, -1], "max": [4, 4, 2], "on_enter": "into_the_forge" }]
                },
                "place_mesh": { "materials": [{ "id": "stone", "color": "#888888" }], "parts": [{ "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [8, 4, 0] }] }] },
                "entries": { "start": { "at": [1, 1], "pos": [1.5, 1.5, 0], "facing": "east", "yaw": 90 } }
              },
              { "type": "tactics", "id": "forge_people", "area": "forge", "bodies": [
                { "id": "smith", "body": "smith_body", "party": true },
                { "id": "guard", "body": "guard_body", "pos": [2.5, 0.5, 0], "members": [{ "id": "m1", "character": "foundry-rules:guard", "name": "Guard" }] },
                { "id": "keg", "body": "keg_body", "pos": [5.5, 0.5, 0], "on_defeat": "keg_bursts", "members": [{ "id": "m1", "character": "foundry-rules:keg", "name": "Keg" }] } ] },
              { "type": "campaign", "id": "run", "name": "Run", "clock": { "step_ms": 50 }, "party": { "min": 1, "max": 1 }, "starting_party": ["ada"], "start": { "area": "{{start}}", "entry": "start" } }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(dir, [scratch.Root]);
        Assert.True(set.IsValid == valid, string.Join("\n", set.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));
        return set;
    }

    private static CampaignRunner Start(ModuleSet set, IEngineContext engine, IAreaFlows? flows, bool host = true, ulong seed = 1)
    {
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: seed))
        {
            SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            HostFillsVoxels = host,
        };
        runner.Begin(DeterministicRandom.Shared);
        runner.Flows = flows;
        return runner;
    }

    /// <summary>Plays in a foundry with a host whose answers are set by hand.</summary>
    private static void Play(Action<ModuleSet, CampaignRunner, StillFlows, AreaFlowState> play, ulong seed = 1)
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            StillFlows flows = new();
            CampaignRunner runner = Start(set, engine, flows, seed: seed);
            play(set, runner, flows, FlowsDomain.StateOf(runner.State.Domains).For(runner.State.Area));
            runner.DisposeSpatial();
        });
    }

    private static IReadOnlyList<PlayFact> Run(CampaignRunner runner, string evt) =>
        runner.RunEvent(runner.Rules.Find(DefinitionTypes.Event, $"foundry:{evt}", out _)!, DeterministicRandom.Shared);

    private static IReadOnlyList<PlayFact> Wait(CampaignRunner runner, int ms) => runner.Advance(ms, DeterministicRandom.Shared);

    private static decimal Health(CampaignRunner runner, string body) =>
        runner.Execute("members", DeterministicRandom.Shared).OfType<MembersFact>().Single().Members.Single(member => member.Body == body).Tracks.Single(track => track.Id == "hp").Current!.Value;

    [Fact]
    public void FireHurtsWhoeverStandsInItsHeat() => Play((_, runner, flows, _) =>
    {
        flows.Heat = 4;
        Wait(runner, 1000);
        Assert.Equal(Whole, Health(runner, "smith"));
        flows.Heat = 12;
        Wait(runner, 1000);
        Assert.Equal((Whole - 6, Whole - 6), (Health(runner, "smith"), Health(runner, "guard")));
        Assert.Equal(20, Health(runner, "keg"));
    });

    [Fact]
    public void AFrontHurtsByItsPressureAndTheWindBehindItThrows() => Play((_, runner, _, state) =>
    {
        BlastFact went = Assert.Single(Run(runner, "shell_bursts").OfType<BlastFact>());
        Assert.Equal((0.5, 1.5), (went.Kilograms, went.X));
        BlastCharge charge = Assert.Single(state.Charges);
        Assert.Equal((0.5, 40, 1), (charge.Kilograms, charge.Smoke, charge.Lights));
        Assert.Equal(Whole, Health(runner, "guard"));

        // Halfway from what hurts to what does it all; under it; and only wind.
        state.Fronts.Add(new BlastFront("guard", charge, 35, 15));
        state.Fronts.Add(new BlastFront("smith", charge, 9, 5));
        state.Pushes.Add(new BlastPush("guard", charge, 3, 0));
        ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
        (double partyX, double guardX) = (pose.X, At(runner, "guard"));
        BlastHitFact hit = Assert.Single(Wait(runner, 1000).OfType<BlastHitFact>());
        Assert.Equal(("guard", "foundry:shell_bursts", 20m), (hit.Body, hit.Event, hit.Damage));
        Assert.Equal((Whole - 20, Whole), (Health(runner, "guard"), Health(runner, "smith")));
        Assert.InRange(At(runner, "guard") - guardX, 0.4, 0.9);
        Assert.Equal(partyX, pose.X, 3);

        state.Fronts.Add(new BlastFront("party", charge, 5, 30));
        state.Pushes.Add(new BlastPush("party", charge, 2.5, 0));
        BlastHitFact thrown = Assert.Single(Wait(runner, 1000).OfType<BlastHitFact>());
        Assert.Equal(("party", 0m), (thrown.Body, thrown.Damage));
        Assert.InRange(pose.X - partyX, 0.3, 0.7);
        Assert.Empty(state.Thrown);

        static double At(CampaignRunner runner, string who) => runner.World.Occupants(Forge).Single(one => one.Id == who).Pose.Point.X;
    });

    [Fact]
    public void AWindIsFeltOnceAndAFrontThatHurtsAfterItStillDoes() => Play((_, runner, _, state) =>
    {
        Run(runner, "shell_bursts");
        BlastCharge charge = Assert.Single(state.Charges);
        Assert.Equal(0, Hit(5, 30));
        Assert.Equal(20, Hit(35, 15));
        Assert.Null(Hit(60, 40));
        Assert.Null(Hit(5, 30));

        decimal? Hit(double pressure, double wind)
        {
            state.Fronts.Add(new BlastFront("guard", charge, pressure, wind));
            return Wait(runner, 50).OfType<BlastHitFact>().SingleOrDefault()?.Damage;
        }
    });

    [Fact]
    public void AGrowingFrontIsToldTwiceAndPaysOnlyTheRest() => Play((_, runner, _, state) =>
    {
        (IBlastService blasts, HallAir air) = HallAir.Create(8, 3, 1, Vault);
        BlastArrivals arrivals = new(blasts, null!, throws: 1);
        Run(runner, "shell_bursts");
        BlastCharge charge = Assert.Single(state.Charges);
        state.Charges.Clear();
        ulong id = arrivals.Add(charge);
        // Starts at 25 kPa (share = (25 - 10) / (60 - 10) = 0.3 -> 12 damage on 40 whole), then grows past 0.01 s to 50 kPa (share = 0.8 -> 32 total).
        air.Burst(charge.At.InEngine(), id, peak: 25_000, wind: 15, growsAfter: 0.025f, growsTo: 50_000);

        List<BlastHitFact> hits = [];
        const float step = 1f / 60;
        for (; air.Now < 0.25f; air.Now += step)
        {
            arrivals.Step(step);
            arrivals.Feel(state, "guard", new Vector3(2.5f, Chest, 0.5f));
            state.Pushes.Clear();
            hits.AddRange(Wait(runner, 50).OfType<BlastHitFact>());
        }

        // First telling deals 12, second telling pays only the remaining 20 (total 32 = exact damage of 50 kPa).
        Assert.Equal([12m, 20m], hits.Select(hit => hit.Damage));
        Assert.Equal(Whole - 32m, Health(runner, "guard"));

        // Further growth when already at or above full share, or a later echo (Before == 0), pays nothing more.
        state.Fronts.Add(new BlastFront("guard", charge, Pressure: 80, Wind: 25, Before: 50));
        Assert.Equal(8m, Assert.Single(Wait(runner, 50).OfType<BlastHitFact>()).Damage);
        Assert.Equal(Whole - 40m, Health(runner, "guard"));

        state.Fronts.Add(new BlastFront("guard", charge, Pressure: 120, Wind: 30, Before: 80));
        Assert.Empty(Wait(runner, 50).OfType<BlastHitFact>());
        state.Fronts.Add(new BlastFront("guard", charge, Pressure: 90, Wind: 30));
        Assert.Empty(Wait(runner, 50).OfType<BlastHitFact>());
        Assert.Equal(Whole - 40m, Health(runner, "guard"));
    });

    [Fact]
    public void AGrowingDiceFrontMatchesSingleFinalPeakHitWithSameSeed()
    {
        for (ulong seed = 1; seed <= 10; seed++)
        {
            (decimal splitTotal, decimal splitHp, decimal splitNext) = RunSeed(seed, split: true);
            (decimal singleTotal, decimal singleHp, decimal singleNext) = RunSeed(seed, split: false);
            Assert.Equal(singleTotal, splitTotal);
            Assert.Equal(singleHp, splitHp);
            Assert.Equal(singleNext, splitNext);
        }

        (decimal Total, decimal GuardHp, decimal NextRollDamage) RunSeed(ulong seed, bool split)
        {
            decimal total = 0, hp = 0, nextDamage = 0;
            Play((_, runner, _, state) =>
            {
                Run(runner, "dice_bursts");
                BlastCharge charge = Assert.Single(state.Charges);
                state.Charges.Clear();

                if (split)
                {
                    // First telling at 25 kPa (share 0.3) in step 1, then grows to 50 kPa (share 0.8) in step 2.
                    state.Fronts.Add(new BlastFront("guard", charge, Pressure: 25, Wind: 15));
                    BlastHitFact first = Assert.Single(Wait(runner, 50).OfType<BlastHitFact>());

                    // Queue a second dice blast on smith in the same step 2 to prove the growing front consumes zero extra dice.
                    Run(runner, "dice_bursts");
                    BlastCharge secondCharge = Assert.Single(state.Charges);
                    state.Charges.Clear();
                    state.Fronts.Add(new BlastFront("guard", charge, Pressure: 50, Wind: 20, Before: 25));
                    state.Fronts.Add(new BlastFront("smith", secondCharge, Pressure: 60, Wind: 20));
                    List<BlastHitFact> step2 = [.. Wait(runner, 50).OfType<BlastHitFact>()];
                    BlastHitFact second = Assert.Single(step2, hit => hit.Body == "guard");
                    nextDamage = Assert.Single(step2, hit => hit.Body == "smith").Damage;
                    total = first.Damage + second.Damage;
                }
                else
                {
                    state.Fronts.Add(new BlastFront("guard", charge, Pressure: 50, Wind: 20));
                    BlastHitFact single = Assert.Single(Wait(runner, 50).OfType<BlastHitFact>());
                    total = single.Damage;

                    Run(runner, "dice_bursts");
                    BlastCharge secondCharge = Assert.Single(state.Charges);
                    state.Charges.Clear();
                    state.Fronts.Add(new BlastFront("smith", secondCharge, Pressure: 60, Wind: 20));
                    nextDamage = Assert.Single(Wait(runner, 50).OfType<BlastHitFact>()).Damage;
                }

                hp = Health(runner, "guard");
            }, seed: seed);
            return (total, hp, nextDamage);
        }
    }

    private const float Chest = 1.2f;

    /// <summary>
    /// Lets charges go off in the forge's air, one after another, and gives what the host tells of whoever stands in it. The
    /// air is behind the game, as the Engine's may be.
    /// </summary>
    private static List<string> Blow(CampaignRunner runner, AreaFlowState state, Func<Vector3, bool> stands, (string Who, float X)[] people, params (string Event, float After, float Peak, float Wind)[] charges)
    {
        (IBlastService blasts, HallAir air) = HallAir.Create(8, 3, 1, stands);
        BlastArrivals arrivals = new(blasts, null!, throws: 1);
        List<string> hits = [];
        Queue<(float At, Action Burst)> late = [];
        const float step = 1f / 60, behind = 12 * step, longEnough = 1.5f;
        for (; air.Now < longEnough; air.Now += step)
        {
            arrivals.Step(step);
            foreach ((string evt, _, float peak, float wind) in charges.Where(charge => charge.After <= air.Now && charge.After > air.Now - step))
            {
                Run(runner, evt);
                BlastCharge charge = Assert.Single(state.Charges);
                state.Charges.Clear();
                ulong id = arrivals.Add(charge);
                late.Enqueue((air.Now + behind, () => air.Burst(charge.At.InEngine(), id, peak, wind)));
            }

            while (late.TryPeek(out var next) && next.At <= air.Now + (step / 2))
            {
                late.Dequeue().Burst();
            }

            foreach ((string who, float x) in people)
            {
                arrivals.Feel(state, who, new Vector3(x, Chest, 0.5f));
            }

            Assert.All(state.Pushes, push => Assert.Contains(push.Charge.Event.QualifiedId, charges.Select(charge => $"foundry:{charge.Event}")));
            hits.AddRange(state.Pushes.Select(push => $"{push.Occupant} pushed {(push.X > 0 ? "east" : "west")} by {push.Charge.Event.Id}"));
            state.Pushes.Clear();
            hits.AddRange(Wait(runner, 50).OfType<BlastHitFact>().Select(hit => $"{hit.Body} {hit.Event.Split(':')[1]} {hit.Damage:0}"));
        }

        return hits;
    }

    /// <summary>The vault's door stands from floor to ceiling.</summary>
    private static bool Vault(Vector3 at) => at.X is > 6 and < 6.125f;

    [Theory]
    [InlineData(0f)]
    [InlineData(0.1f)]
    public void AFrontIsOfTheChargeItCameFromAndNotOfOneBehindAWall(float after) => Play((_, runner, _, state) =>
    {
        Assert.Equal(
            ["guard pushed east by shell_bursts", "guard shell_bursts 20", "party pushed west by vault_bursts", "party vault_bursts 6"],
            Blow(runner, state, Vault, [("guard", 2.5f), ("party", 6.5f)], ("vault_bursts", 0, 35_000, 15), ("shell_bursts", after, 35_000, 15)).Order());
    });

    [Theory]
    [InlineData("shell_bursts", "bench_bursts", 0.4f)]
    [InlineData("bench_bursts", "shell_bursts", 0.4f)]
    [InlineData("shell_bursts", "bench_bursts", 0.02f)]
    public void ChargesOneAfterAnotherEachHurt(string first, string second, float after) => Play((_, runner, _, state) =>
    {
        List<string> hits = Blow(runner, state, Vault, [("guard", 2.5f)], (first, 0, 35_000, 15), ("vault_bursts", after / 2, 35_000, 15), (second, after, 35_000, 15));
        Assert.Equal([first, second], hits.Where(hit => !hit.Contains("pushed", StringComparison.Ordinal)).Select(hit => hit.Split(' ')[1]));
        Assert.Equal([$"guard pushed {Way(first)} by {first}", $"guard pushed {Way(second)} by {second}"], hits.Where(hit => hit.Contains("pushed", StringComparison.Ordinal)));

        static string Way(string evt) => evt == "shell_bursts" ? "east" : "west";
    });

    [Fact]
    public void AWindThatDoesNotHurtIsToldAsAHit() => Play((_, runner, _, state) =>
    {
        Assert.Equal(["guard pushed east by shell_bursts", "guard shell_bursts 0"], Blow(runner, state, Vault, [("guard", 2.5f)], ("shell_bursts", 0, 5_000, 30)).Order());
        Assert.Equal(["guard pushed east by shell_bursts"], Blow(runner, state, Vault, [("guard", 2.5f)], ("shell_bursts", 0, 5_000, 10)));
    });

    [Fact]
    public void WhereFuelFallsIsOfTheCampaignsDice()
    {
        List<ulong> first = [], again = [];
        foreach (List<ulong> seeds in (List<ulong>[])[first, again])
        {
            Play((_, runner, _, state) =>
            {
                Run(runner, "shell_bursts");
                Run(runner, "lamp_falls");
                Run(runner, "shell_bursts");
                Run(runner, "lamp_falls");
                seeds.AddRange([.. state.Charges.Select(charge => charge.Seed), .. state.Flares.Select(flare => flare.Seed)]);
                Assert.Equal(Rows(VoxelFire.Pool(state.Flares[0], HallAir.Voxel)), Rows(VoxelFire.Pool(state.Flares[0], HallAir.Voxel)));
                Assert.NotEqual(Rows(VoxelFire.Pool(state.Flares[0], HallAir.Voxel)), Rows(VoxelFire.Pool(state.Flares[1], HallAir.Voxel)));
            });
        }

        Assert.Equal(4, first.Distinct().Count());
        Assert.Equal(first, again);
        Assert.Equal(Thrown(first[0]), Thrown(again[0]));
        Assert.NotEqual(Thrown(first[0]), Thrown(first[1]));

        static FireCover[] Rows(params VoxelFire.FuelPatch[] patches) => [.. patches.SelectMany(patch => patch.Rows)];
        static FireCover[] Thrown(ulong seed) => Rows(VoxelFire.Splash(Vector3.Zero, 3, HallAir.Voxel, seed));
    }

    [Fact]
    public void WhatAFrontKillsGoesOffWhereItStood() => Play((_, runner, _, state) =>
    {
        Run(runner, "shell_bursts");
        BlastCharge first = Assert.Single(state.Charges);
        state.Charges.Clear();
        state.Fronts.Add(new BlastFront("keg", first, 80, 40));
        Wait(runner, 100);
        BlastCharge second = Assert.Single(state.Charges);
        Assert.Equal(("foundry:keg_bursts", "keg", 5.5), (second.Event.QualifiedId, second.By, second.At.X));
    });

    [Theory]
    [InlineData(false, Flows)]
    [InlineData(true, """{ "fire": {} }""")]
    public void WhereNoChargeCanRunTheRadiusSaysWhomItHurts(bool hosted, string flows)
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, flows);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = Start(set, engine, hosted ? new StillFlows() : null, hosted);
            BlastFact blast = Assert.Single(Run(runner, "shell_bursts").OfType<BlastFact>());
            Assert.Null(blast.Kilograms);
            Assert.Contains("guard", blast.HitBodies);
            Assert.InRange(Health(runner, "guard"), 1, Whole - 1);
            Assert.Empty(FlowsDomain.StateOf(runner.State.Domains).For(runner.State.Area).Charges);
            runner.DisposeSpatial();
        });
    }

    [Fact]
    public void ACurrentRunsThroughWhoeverItComesTo() => Play((_, runner, _, _) =>
    {
        IReadOnlyList<PlayFact> facts = Run(runner, "cable_falls");
        Assert.Equal(["guard", "party"], facts.OfType<ShockHitFact>().Select(hit => hit.Body).Order());
        Assert.Equal((Whole - 7, Whole - 7, 20m), (Health(runner, "smith"), Health(runner, "guard"), Health(runner, "keg")));
    });

    [Fact]
    public void WhatBurnsIsKeptAndDamagedPartsOfItAreLeftOut() => Play((set, runner, _, state) =>
    {
        Definition area = runner.State.Area;
        FlowState flows = FlowsDomain.StateOf(runner.State.Domains);
        Run(runner, "lamp_falls");
        long now = runner.State.Clock.ElapsedMs;
        Assert.Equal([("hearth", 20.0), ("lamp", 9.0)], flows.FireIn(area).Where(source => source.RunsAt(now)).Select(source => (source.Id, source.Heat)));
        FireBurst flare = Assert.Single(state.Flares);
        Assert.Equal((FireBurst.DefaultHeat, FireBurst.DefaultSeconds), (flare.Heat, flare.Seconds));
        Assert.Equal(20, Assert.Single(state.Douses).Litres);
        VoxelBox[] burning = [new(3, 0, 4, 2, 1, 3), new(40, 8, 1, 1, 1, 1)];
        flows.Keep = () => state.Burning = burning;

        string saved = SaveFile.ToJson(runner.State, set);
        FlowState again = Read(saved, []);
        Assert.Equal(flows.FireIn(area), again.FireIn(area));
        Assert.Equal(burning, again.For(area).Burning);

        JsonNode damaged = JsonNode.Parse(saved)!;
        JsonObject here = Assert.Single(Within(damaged), node => node.ContainsKey("burning"));
        here["burning"]!.AsArray()[0] = new JsonArray(1, 2, 3);
        here["burning"]!.AsArray().Add(new JsonArray(1, 2, 3, 4, 0, 4));
        here["fire"]!.AsArray().Single(source => (string?)source!["id"] == "lamp")!["heat"] = "hot";
        List<ModuleDiagnostic> warnings = [];
        again = Read(damaged.ToJsonString(), warnings);
        Assert.Equal(3, warnings.Count);
        Assert.Equal([burning[1]], again.For(area).Burning);
        Assert.Equal(["hearth"], again.FireIn(area).Select(source => source.Id));

        FlowState Read(string json, List<ModuleDiagnostic> warnings)
        {
            List<ModuleDiagnostic> problems = [];
            CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(json), "save.json", set, problems, warnings);
            Assert.True(loaded is not null && problems.Count == 0, string.Join("\n", problems.Select(problem => problem.Message)));
            return FlowsDomain.StateOf(loaded.Domains);
        }

        static IEnumerable<JsonObject> Within(JsonNode? node) => node switch
        {
            JsonObject fields => fields.SelectMany(field => Within(field.Value)).Prepend(fields),
            JsonArray items => items.SelectMany(Within),
            _ => [],
        };
    });

    [Fact]
    public void ALockedDoorStandsUnlessItSaysThatBlastsBreakIt() => Play((_, runner, _, _) =>
    {
        Definition area = runner.State.Area;
        AreaEdge gate = new(3, 0, Facing.East), vault = new(6, 0, Facing.East);
        Assert.Equal((false, true, false), (runner.Doors.Breaks(area, gate, byBlast: false), runner.Doors.Breaks(area, gate, byBlast: true), runner.Doors.Breaks(area, vault, byBlast: true)));
        Assert.False(runner.Doors.Break(area, vault, byBlast: true));
        Assert.True(runner.Doors.Break(area, gate, byBlast: true));
        Assert.False(runner.Doors.Breaks(area, gate, byBlast: true));
    });

    [Theory]
    [InlineData("""{ "fire": { "hurts": { "from": 0, "operations": [] } } }""", null, null, "flows.fire.hurts.from")]
    [InlineData("""{ "fire": { "sources": [{ "id": "a", "pos": [0, 0, 0] }, { "id": "a", "pos": [1, 0, 0] }] } }""", null, null, "flows.fire.sources[1].id")]
    [InlineData("""{ "blasts": { "hurts": { "from": 50, "full": 20 } } }""", null, null, "flows.blasts.hurts")]
    [InlineData("""{ "blasts": { "volume": -1 } }""", null, null, "flows.blasts.volume")]
    [InlineData(null, """{ "brick": { "texture": "brick", "stands": 0 }, "oak": { "texture": "brick" } }""", null, "surfaces.brick.stands")]
    [InlineData(null, """{ "brick": { "texture": "brick" }, "oak": { "texture": "brick", "burns": { "like": "timber", "chars": "ash" } } }""", null, "surfaces.oak.burns.chars")]
    [InlineData(null, """{ "brick": { "texture": "brick" }, "oak": { "texture": "brick", "burns": { "like": "steam" } } }""", null, "surfaces.oak.burns.like")]
    [InlineData(null, null, """{ "kilograms": 0 }""", "charge.kilograms")]
    public void AModuleIsToldWhatIsWrong(string? flows, string? surfaces, string? charge, string path)
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, flows ?? Flows, surfaces ?? Surfaces, charge ?? """{ "kilograms": 0.5 }""", valid: false);
        Assert.All(set.Diagnostics, problem => Assert.EndsWith(path, problem.JsonPath, StringComparison.Ordinal));
    }

    [Fact]
    public void AFloorBurnsAsItsOwnSurfaceAndNeverGoes() => Play((_, runner, _, _) =>
    {
        const string wood = "oak", stone = "brick";
        Dictionary<VoxelBlock, uint> slots = [];
        uint wall = Slot(new VoxelBlock(wood)), floor = Slot(new VoxelBlock(stone, Top: wood)), ceiling = Slot(new VoxelBlock(wood, Bottom: stone));
        VoxelMatters matters = new((Definition)((IDefinitionLookup)runner.Rules).Find("surface_set", "foundry:set")!, slots, Slot, breakable: true, burns: true);

        Assert.Equal((8000f, 600f), (matters[wall].Breaks.Pressure, matters[wall].Breaks.Density));
        Assert.Equal((default, default), (matters[floor].Breaks, matters[ceiling].Breaks));
        Assert.Equal(default, matters[ceiling].Burns);
        FireMatter burns = matters[floor].Burns;
        Assert.Equal(new VoxelBlock("coal", Top: "coal"), slots.Single(entry => entry.Value == burns.CharSlot).Key);
        Assert.Equal((FireRemains.Same, FireRemains.Nothing), (burns.Remains, matters[wall].Burns.Remains));

        // The slots of char are in the table with the rest, and what conducts weighs what its surface says.
        uint girder = Slot(new VoxelBlock("iron"));
        Assert.Equal((300f, 7800f), (matters.DensityOf(matters[wall].Burns.CharSlot), matters.DensityOf(girder)));
        Assert.Equal([girder], matters.Table.Conducting);
        Assert.Equal(slots.Count, (int)matters.Count);

        uint Slot(VoxelBlock block) => slots.TryGetValue(block, out uint slot) ? slot : slots[block] = (uint)slots.Count + 1;
    });

    private sealed record Shown(IEngineContext Engine, ModuleSet Set, SceneArt Art, CampaignRunner Runner, VoxelAreaRenderer Renderer)
    {
        public void Again()
        {
            Definition area = Runner.State.Area;
            Renderer.Show(GameAreaScene.Create(Set.Rules!, Set, Runner, area, AreaViewMode.FirstPerson, dark: false, Runner.Lighting.EvaluateLighting(area)), new SceneFacts([], []));
        }
    }

    /// <summary>Shows the forge as the game does, over the Engine's own services, for which no time goes by.</summary>
    private static void Show(Action<Shown> play, Action<CampaignRunner>? before = null, bool breakable = true, string floors = "brick", string atmosphere = "{}")
    {
        using TempModules scratch = new();
        Load(scratch, breakable: breakable, floors: floors, atmosphere: atmosphere);
        string[] ids = ["foundry-rules", "foundry-art", "foundry"];
        List<string> containers = [.. ids.Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch))];
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            ModuleSet packed = library.Load(library.NewestBundleOf("foundry")!, []);
            Assert.True(packed.IsValid, string.Join("\n", packed.Diagnostics.Select(d => d.Message)));
            CampaignRunner runner = Start(packed, engine, null);
            using SceneArt art = new(engine, library);
            using VoxelAreaRenderer renderer = new(new SceneServices(engine, new SceneIds(), art));
            before?.Invoke(runner);
            Shown shown = new(engine, packed, art, runner, renderer);
            shown.Again();
            play(shown);
        });
    }

    [Fact]
    public void ACharredFloorStaysCharredThroughALoad()
    {
        const string charred = "coal|coal|";
        (int X, int Y, int Z) saved = (20, -1, 4), later = (21, -1, 4), sound = (22, -1, 4);
        Dictionary<(int X, int Y, int Z), string?> edits = new() { [saved] = charred };
        Show(shown =>
        {
            (_, _, _, CampaignRunner runner, VoxelAreaRenderer renderer) = shown;
            uint coal = Of(saved);
            Assert.DoesNotContain(coal, (uint[])[0, Of(later), Of(sound)]);
            edits[later] = charred;
            runner.State.Features.WrittenIn(Forge).Add(later);
            runner.State.Features.VoxelEditRevision++;
            shown.Again();
            Assert.Equal((1, coal), (renderer.IncrementalVoxelEditCount, Of(later)));
            renderer.Leave();
            shown.Again();
            Assert.Equal((coal, coal), (Of(saved), Of(later)));
            Assert.NotEqual(coal, Of(sound));

            // These rooms are the renderer's own: they stay when the world opens those of another area, or this one's again.
            runner.DisposeSpatial();
            Run(runner, "lamp_falls");
            renderer.Step(0.05f);
            Assert.Empty(FlowsDomain.StateOf(runner.State.Domains).For(runner.State.Area).Flares);

            uint Of((int X, int Y, int Z) at) => renderer.MaterialAt(at.X, at.Y, at.Z);
        }, before: runner => runner.State.Features.VoxelEdits[Forge] = edits, breakable: false, floors: "oak");
    }

    /// <summary>The middle room is full of smoke. A load brings it back as thick and as warm, and less of it to who was away.</summary>
    [Fact]
    public void SmokeInTheAirIsThereAgainAfterALoad()
    {
        const int settles = 60, second = 1000;
        const double grams = 6, kilojoules = 90, close = 0.01;
        WorldPoint west = new(Forge, 4.5, 0.5, 1), east = new(Forge, 6.2, 0.5, 1), nextDoor = new(Forge, 1.5, 0.5, 1);
        FlowBox room = new(5.5, 0.5, 1.5, 2.6, 0.8, 2.6);
        using TempModules scratch = new();
        Load(scratch, flows: $$"""{ "smoke": { "settles": {{settles}} } }""");
        string[] ids = ["foundry-rules", "foundry-art", "foundry"];
        List<string> containers = [.. ids.Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch))];
        using EngineTestHost host = EngineTestHost.Create();
        (ModuleSet set, ModuleLibrary library) = host.Call(engine =>
        {
            ModuleLibrary packed = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            return (packed.Load(packed.NewestBundleOf("foundry")!, []), packed);
        });

        (CampaignRunner runner, VoxelAreaRenderer renderer, SceneArt art) = Enter(null);
        host.Call(_ =>
        {
            Here(runner.State).Puffs.Add(new SmokeBurst(room, grams, kilojoules));
            renderer.Step(0);
        });
        (AirAt air, double seen) before = Smoky();
        Assert.InRange(before.seen, 0, 0.2);
        Assert.InRange(before.air.Warmth, 5, 30);
        string save = host.Call(_ => Save());
        Leave();

        // Saved again before the rooms were read, it has lost nothing.
        (runner, renderer, art) = Enter(Read(save));
        Assert.Equal(Here(Read(save)).Air, Here(Read(host.Call(_ => Save()))).Air);
        (AirAt air, double seen) after = Smoky();
        Near(before.air.Smoke, after.air.Smoke);
        Near(before.air.Warmth, after.air.Warmth);
        Assert.Equal(before.seen, after.seen, close);
        Leave();

        (runner, renderer, art) = Enter(Away(settles));
        Near(before.air.Smoke / 2, Smoky().Air.Smoke);
        Leave();

        (runner, renderer, art) = Enter(Away(20 * settles));
        Assert.Null(Here(Read(host.Call(_ => Save()))).Air);
        Leave();

        static void Near(double expected, double actual) => Assert.Equal(expected, actual, expected * close);

        CampaignState Away(int seconds)
        {
            CampaignState state = Read(save);
            Here(state).AirAtMs -= seconds * second;
            return state;
        }

        (CampaignRunner Runner, VoxelAreaRenderer Renderer, SceneArt Art) Enter(CampaignState? state) => host.Call(engine =>
        {
            CampaignRunner playing = state is null ? Start(set, engine, null) : new CampaignRunner(set.Rules!, state) { SpatialBackend = new EngineSpatialBackend(engine.Spatial), HostFillsVoxels = true };
            SceneArt pictures = new(engine, library);
            VoxelAreaRenderer shown = new(new SceneServices(engine, new SceneIds(), pictures));
            new Shown(engine, set, pictures, playing, shown).Again();
            return (playing, shown, pictures);
        });

        void Leave() => host.Call(_ =>
        {
            renderer.Dispose();
            art.Dispose();
            runner.DisposeSpatial();
        });

        // The Engine reads the rooms, and lets into them what is to come, on a thread of its own.
        (AirAt Air, double Seen) Smoky()
        {
            for (int i = 0; i < Tries; i++)
            {
                (AirAt air, double seen, AirAt beyond) = host.Call(_ => (runner.Flows!.Air(west), runner.Flows.SeenThrough(west, east), runner.Flows.Air(nextDoor)));
                Assert.Equal(0, beyond.Smoke);
                if (air.Smoke > 0)
                {
                    return (air, seen);
                }

                Thread.Sleep(Pause);
            }

            throw new TimeoutException("No smoke came into the room.");
        }

        string Save() => SaveFile.ToJson(runner.State, set);

        CampaignState Read(string json)
        {
            List<ModuleDiagnostic> problems = [];
            CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(json), "save.json", set, problems);
            Assert.Empty(problems);
            return loaded!;
        }
    }

    /// <summary>
    /// Nobody sees a room without the smoke that is in it, and nothing happens in it before (#12657): a new game, a load and an
    /// area walked into are covered until it is there, and their clocks stand from the first moment.
    /// </summary>
    [Fact]
    public void AnAreaIsCoveredUntilItsSmokeIsThere()
    {
        const double frame = 1.0 / 60;
        const uint longUpdate = 36, longMs = 600;
        WorldPoint inside = new(Forge, 4.5, 0.5, 1);
        using TempModules scratch = new();
        Load(scratch, flows: """{ "smoke": { "settles": 600 } }""", start: "yard");
        scratch.Write("foundry-rules/calendar.json", """[{ "type": "calendar", "id": "days", "time_scale": 1, "periodic_tick_minutes": 0.001 }]""");
        List<string> containers = [.. new[] { "foundry-rules", "foundry-art", "foundry" }.Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch))];
        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = Path.Combine(scratch.Root, "saves") });
        ulong step = 0;
        (GameSession session, SceneView view) = host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession playing = new(library);
            playing.Refresh();
            return (playing, new SceneView(engine, library));
        });

        // The yard has no smoke, so its clock runs at once, until halfway through a long update the party is in the forge.
        Update(1, engine =>
        {
            session.Open(Assert.Single(session.Campaigns).Bundle, 1, null, true);
            session.Begin(engine);
        });
        for (int i = 0; i < Tries && Update(1); i++)
        {
            Thread.Sleep(Pause);
        }

        Assert.Equal("yard", session.Runner!.State.Area.Id);
        long before = Clock();
        Update(longUpdate, engine => session.Execute(engine, "hold forward"));
        Assert.Equal("forge", session.Runner.State.Area.Id);
        Assert.InRange(Clock() - before, 1, longMs - 1);
        Covered(Clock());
        Assert.Equal(0, Smoke());

        Update(longUpdate, _ => Here(session.Runner.State).Puffs.Add(new SmokeBurst(new FlowBox(5.5, 0.5, 1.5, 2.6, 0.8, 2.6), 6, 0)));
        for (int i = 0; i < Tries && Smoke() == 0; i++)
        {
            Thread.Sleep(Pause);
        }

        double smoke = Smoke();
        Assert.True(smoke > 0);
        host.Call(engine => session.Save(engine, "thick"));
        long saved = Clock();
        Update(longUpdate);
        Assert.Equal(saved + longMs, Clock());

        // The update that brings the load has time of its own, which passes for nobody.
        Update(longUpdate, engine => session.Load(engine, "thick"));
        Covered(saved);
        Assert.Equal(smoke, Smoke(), smoke / 10);

        // A wait saved halfway goes on by itself after the load, but not before the smoke is there either.
        session.Runner!.WorkPerTurn = 1;
        host.Call(engine =>
        {
            session.Execute(engine, $"wait {longMs}ms");
            Assert.True(session.Runner.StillPassing);
            session.Save(engine, "waiting");
        });
        long halfway = Clock();
        Update(longUpdate, engine => session.Load(engine, "waiting"));
        Covered(halfway);
        Update(1);
        Assert.InRange(Clock() - halfway, 1, longMs);

        // It isn't waited for for ever, and it is said so once.
        view.LongestForFlows = TimeSpan.Zero;
        Assert.False(Update(longUpdate, engine => session.Load(engine, "thick")));
        Assert.Equal(saved, Clock());
        Update(longUpdate);
        Assert.Equal(saved + longMs, Clock());
        Assert.Single(session.Log, line => line.Contains("without its smoke and water", StringComparison.Ordinal));
        host.Call(_ => view.Dispose());

        // One update of the product: its time comes after what the player did, and it is shown at the end. Whether the area is covered then.
        bool Update(uint steps, Action<IEngineContext>? input = null) => host.Call(engine =>
        {
            view.Advance(step += steps, steps, frame, steps * frame);
            session.ScenePreparing = view.PollResourcePreparation();
            input?.Invoke(engine);
            session.Update(engine, steps, frame, changed: input is not null);
            Assert.True(session.Screen == Screen.Play, string.Join('\n', session.Notes.Concat(session.Log)));
            view.Show(session);
            session.ScenePreparing = view.IsPreparingScene;
            view.Tick();
            return view.IsPreparingScene;
        });

        // Update after update, as the host's come, until the cover is gone.
        void Covered(long since)
        {
            Assert.True(view.IsPreparingScene);
            for (int i = 0; i < Tries; i++)
            {
                Assert.Equal(since, Clock());
                Assert.True(session.HoldsWorld);
                if (!Update(1))
                {
                    Assert.False(host.Call(_ => session.Runner!.Flows!.Pending), "It was shown before its rooms were read.");
                    return;
                }

                Thread.Sleep(Pause);
            }

            throw new TimeoutException("The cover stayed.");
        }

        long Clock() => session.Runner!.State.Clock.PresentMs;

        double Smoke() => host.Call(_ => session.Runner!.Flows!.Air(inside).Smoke);
    }

    /// <summary>How often, and how many milliseconds apart, it is looked for what the Engine does on a thread of its own.</summary>
    private const int Tries = 1000;
    private const int Pause = 10;

    private static AreaFlowState Here(CampaignState state) => FlowsDomain.StateOf(state.Domains).For(state.Area);

    [Fact]
    public void RainIsTheAreasUntilAScriptSaysOtherwise()
    {
        Show(shown =>
        {
            (_, _, _, CampaignRunner runner, VoxelAreaRenderer renderer) = shown;
            const float step = 0.05f;
            Assert.Equal(12, AreaAtmosphereResolver.RainIn(runner.State.Area, runner.State));
            renderer.Step(step);
            runner.State.Features.AtmosphereOverrides[Forge] = new AtmosphereOverride { Precipitation = System.Text.Json.JsonDocument.Parse("""{ "drops": 0 }""").RootElement };
            Assert.Equal(0, AreaAtmosphereResolver.RainIn(runner.State.Area, runner.State));
            renderer.Step(step);
            runner.DisposeSpatial();
        }, atmosphere: """{ "precipitation": { "drops": 400, "shape": "streak", "rain": 12 } }""");

        using TempModules scratch = new();
        Assert.Contains(Load(scratch, atmosphere: """{ "precipitation": { "drops": 400, "rain": -1 } }""", valid: false).Diagnostics, one => one.JsonPath!.EndsWith(".atmosphere.precipitation.rain", StringComparison.Ordinal));
    }

    [Fact]
    public void TheEngineTakesWhatIsLitAndSetOff() => Show(
        shown =>
        {
            (IEngineContext engine, ModuleSet set, SceneArt art, CampaignRunner runner, VoxelAreaRenderer renderer) = shown;
            Definition area = runner.State.Area;
            FlowState state = FlowsDomain.StateOf(runner.State.Domains);
            AreaFlowState here = state.For(area);
            IAreaFlows flows = Assert.IsAssignableFrom<IAreaFlows>(runner.Flows);

            Run(runner, "lamp_falls");
            Run(runner, "shell_bursts");
            Run(runner, "cable_falls");
            const float step = 0.05f, longEnough = 0.4f;
            for (float at = 0; at < longEnough; at += step)
            {
                renderer.Step(step);
            }

            Assert.Empty(here.Flares);
            Assert.Empty(here.Douses);
            Assert.Empty(here.Charges);
            Assert.InRange(flows.Fire(new WorldPoint(Forge, 7.5, 0.5, 1)).Heat, 0, 1);
            uint emitters = engine.Presentation.Read().ActiveEmitters;
            using EnvironmentalFx fx = new(engine, new SceneIds());
            fx.Show(runner.Rules, set, runner, area, Forge, art.TextureFor, false, runner.Lighting.EvaluateLighting(area), []);
            Assert.Equal(emitters + 1, engine.Presentation.Read().ActiveEmitters);
            Assert.Equal([null], flows.Shock(new WorldPoint(Forge, 7.5, 0.5, 1), 1, [new WorldPoint(Forge, 0.5, 0.5, 0)]));

            // A load and a way to another area close the rooms first, and the renderer leaves them after.
            runner.DisposeSpatial();
            Assert.Null(state.Keep);
            renderer.Step(step);
            renderer.Leave();
            Assert.Null(runner.Flows);
        },
        before: runner => FlowsDomain.StateOf(runner.State.Domains).For(runner.State.Area).Burning = [new VoxelBox(0, 0, 0, 2, 1, 2)]);
}
