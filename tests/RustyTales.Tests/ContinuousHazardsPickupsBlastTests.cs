using System.Text;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;

namespace RustyTales.Tests;

public sealed class ContinuousHazardsPickupsBlastTests
{
    [Fact]
    public void PeriodicSurfaceOnStay_TicksAtInterval_PersistsAcrossSaveLoad_AndStopsOnStepOff()
    {
        using TempModules scratch = new();
        string campDir = WriteHazardFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = StartCampaign(set, 11, new EngineSpatialBackend(engine.Spatial));
            try
            {
                // Party starts at [2.5, 2.5, 0] on safe floor. Move east onto nukage volume [4..8, 0..6, -1..1].
                runner.Execute("move forward 700ms", DeterministicRandom.Shared);
                ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
                Assert.Equal("nukage", pose.SurfaceId);

                // Stand on nukage for 1000ms -> crosses 915ms once (-10 HP -> 90 HP).
                runner.Execute("wait 1000ms", DeterministicRandom.Shared);
                decimal hpAfterOne = runner.State.Party[0].Tracks["hp"].Current!.Value;
                Assert.Equal(90m, hpAfterOne);

                // Verify partial elapsed ms accumulated on nukage (< 915ms) and save & reload!
                long partialMs = pose.SurfaceStayElapsedMs["nukage"];
                Assert.InRange(partialMs, 1, 914);

                string saveJson = SaveFile.ToJson(runner.State, set);
                List<ModuleDiagnostic> problems = [];
                CampaignState restoredState = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "nukage.json", set, problems)!;
                Assert.Empty(problems);

                CampaignRunner restored = new(set.Rules!, restoredState)
                {
                    SpatialBackend = new EngineSpatialBackend(engine.Spatial),
                };
                try
                {
                    // Persisted partialMs survives reload; waiting just enough to cross 915ms triggers the second tick (90 -> 80 HP)!
                    Assert.Equal(partialMs, ContinuousWorldDomain.StateOf(restored.State.Domains).SurfaceStayElapsedMs["nukage"]);
                    long neededMs = (915 - partialMs) + 40;
                    restored.Execute($"wait {neededMs}ms", DeterministicRandom.Shared);
                    Assert.Equal(80m, restored.State.Party[0].Tracks["hp"].Current!.Value);

                    // Step back west off nukage onto safe floor: waiting 2000ms deals 0 further damage!
                    restored.Execute("move back 900ms", DeterministicRandom.Shared);
                    Assert.NotEqual("nukage", ContinuousWorldDomain.StateOf(restored.State.Domains).SurfaceId);
                    decimal hpOff = restored.State.Party[0].Tracks["hp"].Current!.Value;
                    restored.Execute("wait 2000ms", DeterministicRandom.Shared);
                    Assert.Equal(hpOff, restored.State.Party[0].Tracks["hp"].Current!.Value);
                }
                finally
                {
                    restored.DisposeSpatial();
                }
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    [Fact]
    public void ConditionalAutoCollectMedikit_SkipsAtFullHp_CollectsAndHealsWhenInjured()
    {
        using TempModules scratch = new();
        string campDir = WriteHazardFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = StartCampaign(set, 13, new EngineSpatialBackend(engine.Spatial));
            try
            {
                // Medikit sits at [2.5, 5.0, 0.0] with when: "self.hp < 100".
                // 1. Walk south over medikit at 100 HP -> untouched!
                runner.Execute("turn 90", DeterministicRandom.Shared); // face south
                IReadOnlyList<PlayFact> fullFacts = runner.Execute("move forward 700ms", DeterministicRandom.Shared);
                Assert.DoesNotContain(fullFacts.OfType<WorldInteractionFact>(), f => f.TargetId == "medikit");
                Assert.False(WorldInteractionDomain.StateOf(runner.State.Domains).IsOpened("haz-camp:bay", "medikit"));

                // 2. Lower HP to 75 and step slightly -> medikit auto-collects and heals to 100 HP!
                runner.State.Party[0].Tracks["hp"].Current = 75m;
                IReadOnlyList<PlayFact> injuredFacts = runner.Execute("wait 40ms", DeterministicRandom.Shared);
                Assert.Contains(injuredFacts.OfType<WorldInteractionFact>(), f => f.TargetId == "medikit");
                Assert.Equal(100m, runner.State.Party[0].Tracks["hp"].Current!.Value);
                Assert.True(WorldInteractionDomain.StateOf(runner.State.Domains).IsOpened("haz-camp:bay", "medikit"));
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    [Fact]
    public void BlastAoE_AppliesLinearFalloff_RespectsWallLos_AndChainDetonatesAdjacentBarrels()
    {
        using TempModules scratch = new();
        string campDir = WriteHazardFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = StartCampaign(set, 29, new EngineSpatialBackend(engine.Spatial));
            try
            {
                // Shoot barrel_1 (at [2.5, 0.5, 0] north of party? Wait: party starts at [2.5, 2.5] facing east;
                // barrel_1 is at [6.0, 2.5, 0], barrel_2 is at [7.5, 2.5, 0], exposed_imp at [9.0, 2.5, 0],
                // shielded_imp at [6.0, 6.0, 0] behind solid wall box [4.0..8.0, 4.0..4.8, 0..4]).
                runner.Execute("act shoot_barrel", DeterministicRandom.Shared);
                IReadOnlyList<PlayFact> facts = runner.Execute("wait 200ms", DeterministicRandom.Shared);

                // Both barrel_1 AND barrel_2 detonated via FIFO chain queue (exactly 2 BlastFacts, no loop)!
                List<BlastFact> blasts = facts.OfType<BlastFact>().ToList();
                Assert.Equal(2, blasts.Count);

                MembersFact members = runner.Execute("members", DeterministicRandom.Shared).OfType<MembersFact>().Single();
                Assert.Contains("barrel_1", members.Defeated);
                Assert.Contains("barrel_2", members.Defeated);

                // Exposed imp at [9.0, 2.5] took linear-falloff damage from barrel_2 (dist 1.5 / radius 4.0 -> floor(100 * 0.625) = 62 -> 100 - 62 = 38 HP)
                // and barrel_1 (dist 3.0 / radius 4.0 -> floor(100 * 0.25) = 25 -> 38 - 25 = 13 HP)!
                decimal exposedHp = members.Members.Single(m => m.Body == "exposed_imp").Tracks.Single(t => t.Id == "hp").Current!.Value;
                Assert.True(exposedHp < 100m, $"Expected exposed_imp damaged by blasts, got {exposedHp}");

                // Shielded imp behind the solid wall took ZERO damage due to 3D CastSegment LOS occlusion!
                decimal shieldedHp = members.Members.Single(m => m.Body == "shielded_imp").Tracks.Single(t => t.Id == "hp").Current!.Value;
                Assert.Equal(100m, shieldedHp);

                // Party at [2.5, 2.5] (dist 3.5 from barrel_1, radius 4.0) took partial falloff damage (hits_self: true): floor(100 * 0.125) = 12 -> 88 HP!
                decimal partyHp = members.Members.Single(m => m.Body == "party").Tracks.Single(t => t.Id == "hp").Current!.Value;
                Assert.True(partyHp < 100m && partyHp > 50m, $"Expected party to take linear-falloff splash damage, got {partyHp}");
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    private static CampaignRunner StartCampaign(ModuleSet set, ulong seed, ISpatialBackend backend)
    {
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed);
        CampaignRunner runner = new(rules, state)
        {
            SpatialBackend = backend,
        };
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static string WriteHazardFixture(TempModules scratch)
    {
        scratch.Module("haz-rules", "ruleset");
        scratch.Write("haz-rules/rules.json", """
            [
              { "type": "attribute", "id": "aim", "name": "Aim", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Hit Points", "min": 0, "max": "100", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["aim"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "marine", "name": "Marine", "levels": [{ "xp": 0, "hp": "100" }] },
              {
                "type": "action",
                "id": "claw",
                "name": "Claw",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [{ "op": "damage", "track": "hp", "amount": "5" }]
              },
              {
                "type": "monster",
                "id": "barrel_mon",
                "name": "Explosive Barrel",
                "stats": { "aim": 1 },
                "tracks": { "hp": "20" },
                "actions": [{ "action": "claw" }],
                "xp": 0
              },
              {
                "type": "monster",
                "id": "imp_mon",
                "name": "Imp",
                "stats": { "aim": 5 },
                "tracks": { "hp": "100" },
                "actions": [{ "action": "claw" }],
                "xp": 10
              },
              {
                "type": "combat",
                "id": "haz_combat",
                "name": "Combat",
                "track": "hp",
                "round_seconds": 6,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "initiative": "self.aim",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "defeated": "self.hp <= 0"
              }
            ]
            """);

        scratch.Module("haz-art", "assets");
        string campDir = scratch.Module("haz-camp", "campaign", requires: """{ "id": "haz-rules", "version": "^0.1.0" }, { "id": "haz-art", "version": "^0.1.0" }""");
        scratch.Write("haz-camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "marine1",
                "character": {
                  "name": "Marine",
                  "creation": "haz-rules:standard",
                  "levels": [{ "class": "haz-rules:marine", "gain": 100 }],
                  "experience": 0,
                  "attributes": { "aim": 10 },
                  "tracks": { "hp": { "current": 100, "max": 100 } },
                  "balances": { "gold": 0 },
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "event",
                "id": "nukage_burn",
                "kind": "effect",
                "member": 1,
                "operations": [{ "op": "damage", "track": "haz-rules:hp", "amount": "10", "damage_type": "acid" }]
              },
              {
                "type": "event",
                "id": "barrel_boom",
                "kind": "blast",
                "radius": 4.0,
                "damage": "100",
                "damage_type": "explosive",
                "falloff": "linear",
                "sight": true,
                "hits_self": true
              },
              {
                "type": "timed_action",
                "id": "shoot_barrel",
                "name": "Shoot",
                "windup_ms": "40",
                "effect_ms": "20",
                "recovery_ms": "60",
                "target": { "shape": "line", "aim": "crosshair", "require_target": false, "vertical_assist_deg": 15, "range": 20, "hits": "any" },
                "hit": [{ "op": "damage", "track": "haz-rules:hp", "amount": "25" }]
              },
              {
                "type": "body",
                "id": "marine_body",
                "name": "Marine",
                "faction": "party",
                "step_ms": 300,
                "radius": 0.4,
                "height": 1.8,
                "actions": ["shoot_barrel"]
              },
              {
                "type": "body",
                "id": "barrel_body",
                "name": "Barrel",
                "faction": "props",
                "step_ms": 1000,
                "radius": 0.45,
                "height": 1.2
              },
              {
                "type": "body",
                "id": "imp_body",
                "name": "Imp",
                "faction": "demons",
                "step_ms": 400,
                "radius": 0.5,
                "height": 1.8
              },
              {
                "type": "area",
                "id": "bay",
                "name": "Toxic Bay",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+--+--+--+--+--+--+--+",
                  "|                             |",
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|                             |",
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|                             |",
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|                             |",
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|                             |",
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|                             |",
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|                             |",
                  "+--+--+--+--+--+--+--+--+--+--+"
                ],
                "continuous": {
                  "surfaces": [
                    {
                      "id": "nukage",
                      "kind": "hazard",
                      "on_stay": "nukage_burn",
                      "stay_interval_ms": 915,
                      "min": [4.0, 0.0, -1.0],
                      "max": [8.0, 6.0, 1.0]
                    }
                  ],
                  "geometry": {
                    "floor_z": 0.0,
                    "boxes": [
                      { "min": [4.0, 4.0, 0.0], "max": [8.0, 4.8, 4.0] }
                    ]
                  }
                },
                "interactables": [
                  {
                    "id": "medikit",
                    "name": "Medikit",
                    "kind": "pickup",
                    "pos": [2.5, 5.0, 0.0],
                    "auto_collect": true,
                    "collect_radius": 1.5,
                    "when": "self.hp < 100",
                    "operations": [{ "op": "heal", "track": "haz-rules:hp", "amount": "25" }]
                  }
                ],
                "entries": {
                  "start": { "at": [2, 2], "facing": "east", "pos": [2.5, 2.5, 0.0], "yaw": 90, "pitch": 0 }
                }
              },
              {
                "type": "tactics",
                "id": "bay_tactics",
                "area": "bay",
                "bodies": [
                  { "id": "party", "body": "marine_body", "party": true },
                  {
                    "id": "barrel_1",
                    "body": "barrel_body",
                    "pos": [6.0, 2.5, 0.0],
                    "on_defeat": "barrel_boom",
                    "members": [{ "id": "m1", "monster": "haz-rules:barrel_mon", "name": "Barrel 1" }]
                  },
                  {
                    "id": "barrel_2",
                    "body": "barrel_body",
                    "pos": [7.5, 2.5, 0.0],
                    "on_defeat": "barrel_boom",
                    "members": [{ "id": "m1", "monster": "haz-rules:barrel_mon", "name": "Barrel 2" }]
                  },
                  {
                    "id": "exposed_imp",
                    "body": "imp_body",
                    "pos": [9.0, 2.5, 0.0],
                    "members": [{ "id": "m1", "monster": "haz-rules:imp_mon", "name": "Exposed Imp" }]
                  },
                  {
                    "id": "shielded_imp",
                    "body": "imp_body",
                    "pos": [6.0, 6.0, 0.0],
                    "members": [{ "id": "m1", "monster": "haz-rules:imp_mon", "name": "Shielded Imp" }]
                  }
                ]
              },
              {
                "type": "campaign",
                "id": "haz_camp",
                "name": "Hazard Test",
                "start": { "area": "bay", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["marine1"]
              }
            ]
            """);
        return campDir;
    }
}
