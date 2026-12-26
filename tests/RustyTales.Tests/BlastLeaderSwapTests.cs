using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Flows;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;
using Xunit;
using BlastCharge = RustyTales.Core.Domains.Flows.BlastCharge;
using BlastFront = RustyTales.Core.Domains.Flows.BlastFront;

namespace RustyTales.Tests;

/// <summary>Checks that squad leader falls and manual swaps trade blast hit history, pending fronts, pushes and active throws (#12690).</summary>
[Collection("Engine")]
public sealed class BlastLeaderSwapTests
{
    private const int StepMs = 50;
    private const string Bay = "bunker:bay";

    private sealed class DryFlows : IAreaFlows
    {
        public string Area => Bay;
        public bool Pending => false;
        public AirAt Air(WorldPoint at) => default;
        public WaterAt Water(WorldPoint at) => default;
        public FireAt Fire(WorldPoint at) => default;
        public double SeenThrough(WorldPoint from, WorldPoint to) => 1;
        public IReadOnlyList<double?> Shock(WorldPoint from, double reach, IReadOnlyList<WorldPoint> feet) => new double?[feet.Count];
    }

    [Fact]
    public void SquadLeaderFallsToBlastNextTakesOwnFrontOnceAndEachKeepsOwnWind() => Play(
        adaHp: 20,
        (runner, state) =>
        {
            string adaCompId = TacticsArea.CompanionBodyId(runner.State.Party[0].Id);
            string beaCompId = TacticsArea.CompanionBodyId(runner.State.Party[1].Id);

            // Place Ada ("party") and Bea apart in the open bay so east vs south slides are unambiguous.
            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
            (pose.X, pose.Y, pose.Z) = (4.0, 4.0, 0.0);
            TacticalBody beaBody = BodyOf(runner, beaCompId);
            beaBody.SetWorldPose(4.0, 7.0, 0.0, 90.0);

            BlastCharge charge = SetOffShell(runner, state);

            // Ada ("party") gets a lethal 60 kPa front and an east push; Bea gets a 35 kPa front (half = 30 damage) and a south push.
            state.Fronts.Add(new BlastFront(GridWorld.Party, charge, 60, 35));
            state.Fronts.Add(new BlastFront(beaCompId, charge, 35, 25));
            state.Pushes.Add(new BlastPush(GridWorld.Party, charge, 4, 0));
            state.Pushes.Add(new BlastPush(beaCompId, charge, 0, 3.5));

            List<BlastHitFact> hits = [.. Advance(runner, StepMs).OfType<BlastHitFact>()];
            Assert.Equal(2, hits.Count);

            // Ada fell to her front; Bea took over as "party" and took her own front once (100 - 30 = 70).
            Assert.Equal(0m, runner.State.Party[0].Tracks["hp"].Current);
            Assert.Equal(70m, runner.State.Party[1].Tracks["hp"].Current);
            Assert.Equal(runner.State.Party[1].Id, TacticsDomain.ActiveLeader(runner.State)?.Id);
            Assert.Equal(20m, hits[0].Damage);
            Assert.Equal(30m, hits[1].Damage);

            // Echo fronts from the same charge hit neither Ada's fallen body nor Bea (now "party") again.
            state.Fronts.Add(new BlastFront(GridWorld.Party, charge, 60, 35));
            state.Fronts.Add(new BlastFront(adaCompId, charge, 60, 35));
            Assert.Empty(Advance(runner, StepMs).OfType<BlastHitFact>());
            Assert.Equal(70m, runner.State.Party[1].Tracks["hp"].Current);

            // Record positions right after the swap and let their active blast throws slide out:
            // Bea ("party") keeps sliding south (+Y, ~0 X); Ada's body (adaCompId) keeps sliding east (+X, ~0 Y).
            (double beaX0, double beaY0) = (pose.X, pose.Y);
            TacticalBody adaBody = BodyOf(runner, adaCompId);
            (double adaX0, double adaY0) = (adaBody.WorldX!.Value, adaBody.WorldY!.Value);

            Advance(runner, 800);

            Assert.InRange(pose.Y - beaY0, 0.3, 4.0);
            Assert.InRange(Math.Abs(pose.X - beaX0), 0.0, 0.1);
            Assert.InRange(adaBody.WorldX!.Value - adaX0, 0.3, 4.0);
            Assert.InRange(Math.Abs(adaBody.WorldY!.Value - adaY0), 0.0, 0.1);
            Assert.Empty(state.Thrown);
        });

    [Fact]
    public void ManualLeadSwapTradesPendingFrontsPushesAndStruckHistory() => Play(
        adaHp: 100,
        (runner, state) =>
        {
            string adaCompId = TacticsArea.CompanionBodyId(runner.State.Party[0].Id);
            string beaCompId = TacticsArea.CompanionBodyId(runner.State.Party[1].Id);

            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
            (pose.X, pose.Y, pose.Z) = (4.0, 4.0, 0.0);
            TacticalBody beaBody = BodyOf(runner, beaCompId);
            beaBody.SetWorldPose(4.0, 7.0, 0.0, 90.0);

            BlastCharge first = SetOffShell(runner, state);

            // Enqueue fronts and pushes BEFORE swapping lead manually.
            state.Fronts.Add(new BlastFront(GridWorld.Party, first, 60, 35));
            state.Fronts.Add(new BlastFront(beaCompId, first, 35, 25));
            state.Pushes.Add(new BlastPush(GridWorld.Party, first, 4, 0));
            state.Pushes.Add(new BlastPush(beaCompId, first, 0, 3.5));

            runner.Execute("lead 2", DeterministicRandom.Shared);
            Assert.Equal(runner.State.Party[1].Id, TacticsDomain.ActiveLeader(runner.State)?.Id);

            (double beaX0, double beaY0) = (pose.X, pose.Y);
            TacticalBody adaBody = BodyOf(runner, adaCompId);
            (double adaX0, double adaY0) = (adaBody.WorldX!.Value, adaBody.WorldY!.Value);

            Advance(runner, 900);

            // Ada (now companion) took Ada's 60 kPa hit and east wind; Bea (now "party") took Bea's 35 kPa hit and south wind.
            Assert.Equal(40m, runner.State.Party[0].Tracks["hp"].Current);
            Assert.Equal(70m, runner.State.Party[1].Tracks["hp"].Current);
            Assert.InRange(pose.Y - beaY0, 0.3, 4.0);
            Assert.InRange(Math.Abs(pose.X - beaX0), 0.0, 0.1);
            Assert.InRange(adaBody.WorldX!.Value - adaX0, 0.3, 4.0);
            Assert.InRange(Math.Abs(adaBody.WorldY!.Value - adaY0), 0.0, 0.1);

            // Cross-tick Struck trade: a second charge hits Bea ("party"), then player swaps back to Ada ("lead 1"),
            // then the same charge's front reaches Ada (now "party") while an echo on Bea (beaCompId) is ignored.
            BlastCharge second = SetOffShell(runner, state);
            state.Fronts.Add(new BlastFront(GridWorld.Party, second, 35, 25));
            Assert.Single(Advance(runner, StepMs).OfType<BlastHitFact>());
            Assert.Equal(40m, runner.State.Party[1].Tracks["hp"].Current);

            runner.Execute("lead 1", DeterministicRandom.Shared);
            Assert.Equal(runner.State.Party[0].Id, TacticsDomain.ActiveLeader(runner.State)?.Id);

            state.Fronts.Add(new BlastFront(GridWorld.Party, second, 35, 25));
            state.Fronts.Add(new BlastFront(beaCompId, second, 35, 25));
            BlastHitFact secondHit = Assert.Single(Advance(runner, StepMs).OfType<BlastHitFact>());
            Assert.Equal(GridWorld.Party, secondHit.Body);
            Assert.Equal(30m, secondHit.Damage);
            Assert.Equal(10m, runner.State.Party[0].Tracks["hp"].Current);
            Assert.Equal(40m, runner.State.Party[1].Tracks["hp"].Current);
        });

    [Fact]
    public void ManualLeadSwapPreservesHitsSelfImmunityForOriginatingPerson() => Play(
        adaHp: 100,
        (runner, state) =>
        {
            string adaCompId = TacticsArea.CompanionBodyId(runner.State.Party[0].Id);
            string beaCompId = TacticsArea.CompanionBodyId(runner.State.Party[1].Id);

            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
            (pose.X, pose.Y, pose.Z) = (4.0, 4.0, 0.0);
            TacticalBody beaBody = BodyOf(runner, beaCompId);
            beaBody.SetWorldPose(4.0, 7.0, 0.0, 90.0);

            // Ada ("party", body ID "squad") triggers a hits_self=false blast with no explicit origin;
            // the host drains state.Charges before lead 2 runs.
            BlastCharge selfSafe = SetOffEvent(runner, state, "bunker:self_safe");
            Assert.Equal("squad", selfSafe.By);

            // Swap lead to Bea WHILE the host holds the charge and BEFORE fronts/pushes arrive.
            runner.Execute("lead 2", DeterministicRandom.Shared);
            Assert.Equal(runner.State.Party[1].Id, TacticsDomain.ActiveLeader(runner.State)?.Id);

            // Now fronts and pushes arrive for Ada (adaCompId) and Bea ("party").
            state.Fronts.Add(new BlastFront(adaCompId, selfSafe, 60, 35));
            state.Fronts.Add(new BlastFront(GridWorld.Party, selfSafe, 35, 25));
            state.Pushes.Add(new BlastPush(adaCompId, selfSafe, 4, 0));
            state.Pushes.Add(new BlastPush(GridWorld.Party, selfSafe, 0, 3.5));

            (double beaX0, double beaY0) = (pose.X, pose.Y);
            TacticalBody adaBody = BodyOf(runner, adaCompId);
            (double adaX0, double adaY0) = (adaBody.WorldX!.Value, adaBody.WorldY!.Value);

            List<BlastHitFact> hits = [.. Advance(runner, 900).OfType<BlastHitFact>()];

            // Ada stays spared (100 HP, stationary); Bea takes her own 30 damage and slides south.
            BlastHitFact hit = Assert.Single(hits);
            Assert.Equal(GridWorld.Party, hit.Body);
            Assert.Equal(30m, hit.Damage);
            Assert.Equal(100m, runner.State.Party[0].Tracks["hp"].Current);
            Assert.Equal(70m, runner.State.Party[1].Tracks["hp"].Current);
            Assert.Equal(adaX0, adaBody.WorldX!.Value, 3);
            Assert.Equal(adaY0, adaBody.WorldY!.Value, 3);
            Assert.InRange(pose.Y - beaY0, 0.3, 4.0);
            Assert.InRange(Math.Abs(pose.X - beaX0), 0.0, 0.1);

            // Also test queuing fronts/pushes BEFORE lead 1 swaps back (Bea sets off a self_safe blast, then lead 1 swaps to Ada).
            BlastCharge beaSafe = SetOffEvent(runner, state, "bunker:self_safe");
            state.Fronts.Add(new BlastFront(GridWorld.Party, beaSafe, 60, 35));
            state.Fronts.Add(new BlastFront(adaCompId, beaSafe, 35, 25));
            state.Pushes.Add(new BlastPush(GridWorld.Party, beaSafe, 0, 3.5));
            state.Pushes.Add(new BlastPush(adaCompId, beaSafe, 4, 0));

            runner.Execute("lead 1", DeterministicRandom.Shared);
            Assert.Equal(runner.State.Party[0].Id, TacticsDomain.ActiveLeader(runner.State)?.Id);

            (double adaX1, double adaY1) = (pose.X, pose.Y);
            TacticalBody beaAfter = BodyOf(runner, beaCompId);
            (double beaX1, double beaY1) = (beaAfter.WorldX!.Value, beaAfter.WorldY!.Value);

            List<BlastHitFact> hits2 = [.. Advance(runner, 900).OfType<BlastHitFact>()];

            // Bea stays spared (70 HP, stationary); Ada (now "party") takes 30 damage and slides east.
            BlastHitFact hit2 = Assert.Single(hits2);
            Assert.Equal(GridWorld.Party, hit2.Body);
            Assert.Equal(30m, hit2.Damage);
            Assert.Equal(70m, runner.State.Party[0].Tracks["hp"].Current);
            Assert.Equal(70m, runner.State.Party[1].Tracks["hp"].Current);
            Assert.Equal(beaX1, beaAfter.WorldX!.Value, 3);
            Assert.Equal(beaY1, beaAfter.WorldY!.Value, 3);
            Assert.InRange(pose.X - adaX1, 0.3, 4.0);
            Assert.InRange(Math.Abs(pose.Y - adaY1), 0.0, 0.1);
        });

    [Fact]
    public void GrowingDiceFrontRetainsOriginalRollAcrossLeaderSwap()
    {
        for (ulong seed = 1; seed <= 5; seed++)
        {
            (decimal splitTotal, decimal splitAdaHp) = RunWithSwap(seed, splitAndSwap: true);
            (decimal singleTotal, decimal singleAdaHp) = RunWithSwap(seed, splitAndSwap: false);
            Assert.Equal(singleTotal, splitTotal);
            Assert.Equal(singleAdaHp, splitAdaHp);
        }

        (decimal Total, decimal AdaHp) RunWithSwap(ulong seed, bool splitAndSwap)
        {
            decimal total = 0, adaHp = 0;
            Play(adaHp: 100, (runner, state) =>
            {
                BlastCharge charge = SetOffEvent(runner, state, "bunker:dice_shell");
                string adaCompId = $"party_member_{runner.State.Party[0].Id}";

                if (splitAndSwap)
                {
                    state.Fronts.Add(new BlastFront(GridWorld.Party, charge, Pressure: 25, Wind: 15));
                    BlastHitFact first = Assert.Single(Advance(runner, 50).OfType<BlastHitFact>());
                    runner.Execute("lead 2", DeterministicRandom.Shared);
                    state.Fronts.Add(new BlastFront(adaCompId, charge, Pressure: 50, Wind: 20, Before: 25));
                    BlastHitFact second = Assert.Single(Advance(runner, 50).OfType<BlastHitFact>());
                    total = first.Damage + second.Damage;
                }
                else
                {
                    state.Fronts.Add(new BlastFront(GridWorld.Party, charge, Pressure: 50, Wind: 20));
                    BlastHitFact single = Assert.Single(Advance(runner, 50).OfType<BlastHitFact>());
                    total = single.Damage;
                }

                adaHp = runner.State.Party[0].Tracks["hp"].Current!.Value;
            }, seed: seed);
            return (total, adaHp);
        }
    }

    private static BlastCharge SetOffShell(CampaignRunner runner, AreaFlowState state) =>
        SetOffEvent(runner, state, "bunker:shell");

    private static BlastCharge SetOffEvent(CampaignRunner runner, AreaFlowState state, string eventId)
    {
        RuleSet rules = runner.Rules;
        Definition shell = rules.Find(DefinitionTypes.Event, eventId, out _)!;
        runner.RunEvent(shell, DeterministicRandom.Shared);
        BlastCharge charge = state.Charges[^1];
        // Mimic VoxelBlasts.Step draining state.Charges once detonated on the Engine.
        state.Charges.Clear();
        return charge;
    }

    private static TacticalBody BodyOf(CampaignRunner runner, string id) =>
        TacticsDomain.StateOf(runner.State.Domains).Areas[Bay][id];

    private static List<PlayFact> Advance(CampaignRunner runner, int ms)
    {
        List<PlayFact> facts = [];
        for (int passed = 0; passed < ms; passed += StepMs)
        {
            facts.AddRange(runner.Advance(StepMs, DeterministicRandom.Shared));
        }

        return facts;
    }

    private static void Play(int adaHp, Action<CampaignRunner, AreaFlowState> play, ulong seed = 1)
    {
        using TempModules scratch = new();
        scratch.Module("bunker-rules", "ruleset");
        scratch.Write("bunker-rules/rules.json", """
            [
              { "type": "attribute", "id": "aim", "name": "Aim", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Hit Points", "min": 0, "max": "100", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["aim"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "trooper", "name": "Trooper", "levels": [{ "xp": 0, "hp": "100" }] },
              { "type": "combat", "id": "fight", "name": "Combat", "track": "hp", "round_seconds": 6, "budget": [{ "id": "action", "per_turn": 1 }], "initiative": "self.aim",
                "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "defeated": "self.hp <= 0", "dead": "never" }
            ]
            """);
        scratch.Module("bunker-art", "assets");
        string dir = scratch.Module("bunker", "campaign", requires: """{ "id": "bunker-rules", "version": "^0.1.0" }, { "id": "bunker-art", "version": "^0.1.0" }""");
        File.WriteAllBytes(Path.Combine(dir, "slab.png"), TestFiles.SolidPng(4, 4, 110, 110, 110));
        string Crew(string id, string name, int hp) => $$"""
            { "type": "character", "id": "{{id}}", "name": "{{name}}", "vitals": { "tracks": { "hp": { "current": {{hp}}, "max": 100 } } }, "stats": { "aim": 10 },
              "progression": { "creation": "bunker-rules:standard", "levels": [{ "class": "bunker-rules:trooper", "gain": 100 }], "experience": 0 }, "belongings": { "balances": { "gold": 0 } } }
            """;
        scratch.Write("bunker/all.json", $$"""
            [
              { "type": "asset", "id": "slab", "media": "image", "file": "slab.png" },
              { "type": "surface_set", "id": "set", "surfaces": { "slab": { "texture": "slab" } } },
              {{Crew("ada", "Ada", adaHp)}},
              {{Crew("bea", "Bea", 100)}},
              { "type": "body", "id": "trooper", "name": "Trooper", "faction": "party", "step_ms": 300, "radius": 0.3, "height": 1.6 },
              {
                "type": "area", "id": "bay", "name": "Bay", "renderer": "voxels", "clock": { "mode": "real_time" },
                "continuous": { "body_radius": 0.25, "body_height": 1.7, "eye_height": 1.5, "walk_speed": 4, "strafe_speed": 4 },
                "voxels": { "surfaces": "set", "walls": "slab", "floors": "slab", "resolution": 8, "ceiling": 24, "cell_size": 1, "eye_height": 1.5 },
                "flows": { "blasts": { "hurts": { "from": 10, "full": 60 } } },
                "map": [
                  "+--+--+--+--+--+--+--+--+--+--+--+--+",
                  "|                                   |",
                  "+  +  +  +  +  +  +  +  +  +  +  +  +",
                  "|                                   |",
                  "+  +  +  +  +  +  +  +  +  +  +  +  +",
                  "|                                   |",
                  "+  +  +  +  +  +  +  +  +  +  +  +  +",
                  "|                                   |",
                  "+  +  +  +  +  +  +  +  +  +  +  +  +",
                  "|                                   |",
                  "+  +  +  +  +  +  +  +  +  +  +  +  +",
                  "|                                   |",
                  "+  +  +  +  +  +  +  +  +  +  +  +  +",
                  "|                                   |",
                  "+  +  +  +  +  +  +  +  +  +  +  +  +",
                  "|                                   |",
                  "+  +  +  +  +  +  +  +  +  +  +  +  +",
                  "|                                   |",
                  "+  +  +  +  +  +  +  +  +  +  +  +  +",
                  "|                                   |",
                  "+  +  +  +  +  +  +  +  +  +  +  +  +",
                  "|                                   |",
                  "+--+--+--+--+--+--+--+--+--+--+--+--+"
                ],
                "entries": { "start": { "at": [4, 4], "pos": [4.0, 4.0, 0], "facing": "east", "yaw": 90 } }
              },
              { "type": "event", "id": "shell", "kind": "blast", "origin": [2.0, 4.0, 1.0], "radius": 6, "damage": "60", "charge": { "kilograms": 0.5 } },
              { "type": "event", "id": "dice_shell", "kind": "blast", "origin": [2.0, 4.0, 1.0], "radius": 6, "damage": "6d6", "charge": { "kilograms": 0.5 } },
              { "type": "event", "id": "self_safe", "kind": "blast", "hits_self": false, "radius": 6, "damage": "60", "charge": { "kilograms": 0.5 } },
              { "type": "tactical_behavior", "id": "stays", "name": "Stays", "think_ms": 200, "sight": 1, "start": "stay", "states": { "stay": { "do": "patrol" } } },
              { "type": "tactics", "id": "bay_tactics", "area": "bay", "companions": { "enabled": true, "body": "trooper", "default_behavior": "stays", "slots": [[0, 3]] }, "bodies": [
                { "id": "squad", "body": "trooper", "party": true }
              ] },
              { "type": "campaign", "id": "run", "name": "Run", "clock": { "step_ms": 50 }, "party": { "min": 1, "max": 2 }, "starting_party": ["ada", "bea"], "start": { "area": "bay", "entry": "start" } }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(dir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: seed))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
                HostFillsVoxels = true,
            };
            runner.Begin(DeterministicRandom.Shared);
            runner.Flows = new DryFlows();
            try
            {
                play(runner, FlowsDomain.StateOf(runner.State.Domains).For(runner.State.Area));
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }
}
