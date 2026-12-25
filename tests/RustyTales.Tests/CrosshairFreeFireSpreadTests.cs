using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;

namespace RustyTales.Tests;

public sealed class CrosshairFreeFireSpreadTests
{
    [Fact]
    public void FreeFireIntoWall_SpendsAmmoAndReportsWallImpactWithoutRefusal()
    {
        using TempModules scratch = new();
        string campDir = WriteFpsRangeFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = StartCampaign(set, 19, new EngineSpatialBackend(engine.Spatial));
            try
            {
                // Turn west (270 deg) directly into the solid wall box at x in [-1, 0], with no enemy there.
                runner.Execute("turn 180", DeterministicRandom.Shared);
                IReadOnlyList<PlayFact> startFacts = runner.Execute("act pistol_raw", DeterministicRandom.Shared);
                Assert.DoesNotContain(startFacts, f => f is RefusedFact);

                IReadOnlyList<PlayFact> fireFacts = runner.Execute("wait 200ms", DeterministicRandom.Shared);
                ActionMissedFact missed = Assert.Single(fireFacts.OfType<ActionMissedFact>());
                Assert.Equal("wall", missed.Reason);
                Assert.NotNull(missed.ImpactX);

                // Ammo spent from 20 -> 19!
                MembersFact members = runner.Execute("members", DeterministicRandom.Shared).OfType<MembersFact>().Single();
                decimal ammo = members.Members.Single(m => m.Body == "party").Tracks.Single(t => t.Id == "ammo").Current!.Value;
                Assert.Equal(19m, ammo);
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    [Fact]
    public void CrosshairPitchAndVerticalAssist_HitElevatedTargetOnLedge()
    {
        using TempModules scratch = new();
        string campDir = WriteFpsRangeFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            // 1. Firing level (pitch 0) WITHOUT vertical_assist misses under the target standing on Z=3.0 ledge!
            CampaignRunner levelRunner = StartCampaign(set, 23, new EngineSpatialBackend(engine.Spatial));
            try
            {
                levelRunner.Execute("act pistol_raw", DeterministicRandom.Shared);
                IReadOnlyList<PlayFact> levelFacts = levelRunner.Execute("wait 200ms", DeterministicRandom.Shared);
                Assert.DoesNotContain(levelFacts, f => f is BodyHitFact);
                Assert.Contains(levelFacts.OfType<ActionMissedFact>(), m => m.Reason is "wall" or "range");
            }
            finally
            {
                levelRunner.DisposeSpatial();
            }

            // 2. Pitching up (+18 deg) hits the elevated ledge target directly via 3D crosshair raycast!
            CampaignRunner pitchedRunner = StartCampaign(set, 23, new EngineSpatialBackend(engine.Spatial));
            try
            {
                pitchedRunner.Execute("pitch 18", DeterministicRandom.Shared);
                pitchedRunner.Execute("act pistol_raw", DeterministicRandom.Shared);
                IReadOnlyList<PlayFact> pitchedFacts = pitchedRunner.Execute("wait 200ms", DeterministicRandom.Shared);
                BodyHitFact directHit = Assert.Single(pitchedFacts.OfType<BodyHitFact>());
                Assert.Equal("ledge_imp", directHit.Struck);
            }
            finally
            {
                pitchedRunner.DisposeSpatial();
            }

            // 3. Level shot (pitch 0) WITH vertical_assist_deg: 25 snaps onto the elevated target and hits!
            CampaignRunner assistRunner = StartCampaign(set, 23, new EngineSpatialBackend(engine.Spatial));
            try
            {
                assistRunner.Execute("act pistol_assist", DeterministicRandom.Shared);
                IReadOnlyList<PlayFact> assistFacts = assistRunner.Execute("wait 200ms", DeterministicRandom.Shared);
                BodyHitFact assistedHit = Assert.Single(assistFacts.OfType<BodyHitFact>());
                Assert.Equal("ledge_imp", assistedHit.Struck);
            }
            finally
            {
                assistRunner.DisposeSpatial();
            }
        });
    }

    [Fact]
    public void MultiPelletShotgunSpread_DeterministicallyHitsMultipleTargetsAndAccumulatesDamage()
    {
        using TempModules scratch = new();
        string campDir = WriteFpsRangeFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            (int hits1, decimal leftHp1, decimal rightHp1) = FireShotgun(set, 41, new EngineSpatialBackend(engine.Spatial));
            (int hits2, decimal leftHp2, decimal rightHp2) = FireShotgun(set, 41, new EngineSpatialBackend(engine.Spatial));

            Assert.Equal(hits1, hits2);
            Assert.Equal(leftHp1, leftHp2);
            Assert.Equal(rightHp1, rightHp2);

            // 7 pellets across 14 deg spread hit multiple targets and deal > 1 pellet worth of damage!
            Assert.True(hits1 >= 3, $"Expected at least 3 pellet hits out of 7, got {hits1}.");
            Assert.True(leftHp1 < 50m && rightHp1 < 50m, $"Expected both close targets hit by spread; left={leftHp1}, right={rightHp1}.");
        });
    }

    [Theory]
    [InlineData("pistol_foes", "Marine", 0, "north_drum")]
    [InlineData("bolt_foes", "Marine", -20, "north_drum")]
    // Over the drum the crosshair rests on nobody. The assist brings the shot down on the foe behind it, and it goes past the drum.
    [InlineData("pistol_foes", "Marine", 12, "north_imp")]
    // Only the party has a crosshair: what a squadmate shoots goes past the drum in its way.
    [InlineData("pistol_foes", "Squadmate", 0, "north_imp")]
    public void AShotAtFoes_StrikesWhomThePartysCrosshairRestsOn_AndGoesPastFriendsAndBystanders(string gun, string shooter, int pitch, string struck)
    {
        using TempModules scratch = new();
        string campDir = WriteFpsRangeFixture(scratch, mateIsYours: true);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = StartCampaign(set, 29, new EngineSpatialBackend(engine.Spatial));
            try
            {
                // North of the party stand a squadmate, a drum that is nobody's foe, and an imp, one behind the other.
                runner.Execute("turn -90", DeterministicRandom.Shared);
                runner.Execute($"pitch {pitch}", DeterministicRandom.Shared);
                Assert.DoesNotContain(runner.Execute($"act {gun} {shooter}", DeterministicRandom.Shared), f => f is RefusedFact);
                IReadOnlyList<PlayFact> facts = runner.Execute("wait 400ms", DeterministicRandom.Shared);
                Assert.Equal(struck, Assert.Single(facts.OfType<BodyHitFact>()).Struck);
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    private static (int HitCount, decimal LeftHp, decimal RightHp) FireShotgun(ModuleSet set, ulong seed, ISpatialBackend backend)
    {
        CampaignRunner runner = StartCampaign(set, seed, backend);
        try
        {
            // Turn south (180 deg) toward two close enemies at [1.85, 7.0] and [3.15, 7.0]
            runner.Execute("turn 90", DeterministicRandom.Shared);
            runner.Execute("act shotgun", DeterministicRandom.Shared);
            IReadOnlyList<PlayFact> facts = runner.Execute("wait 200ms", DeterministicRandom.Shared);

            int hits = facts.OfType<BodyHitFact>().Count();
            MembersFact members = runner.Execute("members", DeterministicRandom.Shared).OfType<MembersFact>().Single();
            decimal leftHp = members.Members.Single(m => m.Body == "south_left").Tracks.Single(t => t.Id == "hp").Current!.Value;
            decimal rightHp = members.Members.Single(m => m.Body == "south_right").Tracks.Single(t => t.Id == "hp").Current!.Value;
            return (hits, leftHp, rightHp);
        }
        finally
        {
            runner.DisposeSpatial();
        }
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

    private static string WriteFpsRangeFixture(TempModules scratch, bool mateIsYours = false)
    {
        scratch.Module("fps-rules", "ruleset");
        scratch.Write("fps-rules/rules.json", """
            [
              { "type": "attribute", "id": "aim", "name": "Aim", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Hit Points", "min": 0, "max": "100", "from_levels": true },
              { "type": "track", "id": "ammo", "name": "Ammo", "min": 0, "max": "50", "start": "20" },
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
                "type": "character",
                "id": "target_dummy",
                "name": "Target Dummy",
                "vitals": { "tracks": { "hp": "50", "ammo": "0" } },
                "stats": { "aim": 5 },
                "combat": { "actions": [{ "action": "claw" }], "xp": 10 }
              },
              {
                "type": "combat",
                "id": "fps_combat",
                "name": "FPS Combat",
                "track": "hp",
                "round_seconds": 6,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "initiative": "self.aim",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "defeated": "self.hp <= 0",
                "dead": "never"
              }
            ]
            """);

        scratch.Module("fps-art", "assets");
        string campDir = scratch.Module("fps-camp", "campaign", requires: """{ "id": "fps-rules", "version": "^0.1.0" }, { "id": "fps-art", "version": "^0.1.0" }""");
        scratch.Write("fps-camp/campaign.json", """
            [
              {
                "type": "character",
                "id": "marine1",
                "name": "Marine",
                "vitals": { "tracks": { "hp": { "current": 100, "max": 100 }, "ammo": { "current": 20, "max": 50 } } },
                "stats": { "aim": 10 },
                "progression": {
                  "creation": "fps-rules:standard",
                  "levels": [{ "class": "fps-rules:marine", "gain": 100 }],
                  "experience": 0
                },
                "belongings": { "balances": { "gold": 0 } }
              },
              {
                "type": "timed_action",
                "id": "pistol_raw",
                "name": "Pistol",
                "windup_ms": "40",
                "effect_ms": "20",
                "recovery_ms": "60",
                "noise": "12",
                "commit": [{ "op": "damage", "track": "fps-rules:ammo", "amount": "1" }],
                "target": { "shape": "line", "aim": "crosshair", "require_target": false, "range": 30, "hits": "any" },
                "hit": [{ "op": "damage", "track": "fps-rules:hp", "amount": "10" }]
              },
              {
                "type": "timed_action",
                "id": "pistol_assist",
                "name": "Pistol Assist",
                "windup_ms": "40",
                "effect_ms": "20",
                "recovery_ms": "60",
                "target": { "shape": "line", "aim": "crosshair", "require_target": false, "vertical_assist_deg": 25, "range": 30, "hits": "any" },
                "hit": [{ "op": "damage", "track": "fps-rules:hp", "amount": "10" }]
              },
              {
                "type": "timed_action",
                "id": "shotgun",
                "name": "Shotgun",
                "windup_ms": "40",
                "effect_ms": "20",
                "recovery_ms": "100",
                "target": { "shape": "line", "aim": "crosshair", "require_target": false, "range": 30, "pellets": 7, "spread_deg": 14, "hits": "any" },
                "hit": [{ "op": "damage", "track": "fps-rules:hp", "amount": "5" }]
              },
              {
                "type": "timed_action",
                "id": "pistol_foes",
                "name": "Pistol at Foes",
                "windup_ms": "40",
                "effect_ms": "20",
                "recovery_ms": "60",
                "target": { "shape": "line", "aim": "crosshair", "require_target": false, "vertical_assist_deg": 35, "range": 30, "hits": "foes" },
                "hit": [{ "op": "damage", "track": "fps-rules:hp", "amount": "10" }]
              },
              {
                "type": "timed_action",
                "id": "bolt_foes",
                "name": "Bolt at Foes",
                "windup_ms": "40",
                "effect_ms": "20",
                "recovery_ms": "60",
                "target": { "shape": "line", "aim": "crosshair", "require_target": false, "range": 30, "units_per_sec": 12, "hits": "foes" },
                "hit": [{ "op": "damage", "track": "fps-rules:hp", "amount": "10" }]
              },
              {
                "type": "body",
                "id": "marine_body",
                "name": "Marine",
                "faction": "party",
                "step_ms": 300,
                "radius": 0.4,
                "height": 1.8,
                "actions": ["pistol_raw", "pistol_assist", "shotgun", "pistol_foes", "bolt_foes"]
              },
              {
                "type": "body",
                "id": "drum_body",
                "name": "Drum",
                "faction": "neutral",
                "step_ms": 1000,
                "radius": 0.3,
                "height": 1.5,
                "blocks": ["shots"]
              },
              {
                "type": "body",
                "id": "dummy_body",
                "name": "Dummy",
                "faction": "demons",
                "step_ms": 400,
                "radius": 0.55,
                "height": 1.8
              },
              {
                "type": "area",
                "id": "range",
                "name": "Firing Range",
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
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|                             |",
                  "+--+--+--+--+--+--+--+--+--+--+"
                ],
                "continuous": {
                  "geometry": {
                    "floor_z": 0.0,
                    "boxes": [
                      { "min": [-1.0, -2.0, 0.0], "max": [0.0, 12.0, 6.0] },
                      { "min": [8.5, 1.0, 0.0], "max": [11.5, 4.0, 3.0] }
                    ]
                  }
                },
                "entries": {
                  "start": { "at": [2, 2], "facing": "east", "pos": [2.5, 2.5, 0.0], "yaw": 90, "pitch": 0 }
                }
              },
              {
                "type": "tactics",
                "id": "range_tactics",
                "area": "range",
                "bodies": [
                  { "id": "party", "body": "marine_body", "party": true },
                  {
                    "id": "ledge_imp",
                    "body": "dummy_body",
                    "pos": [10.0, 2.5, 3.0],
                    "yaw": 270,
                    "members": [{ "id": "m1", "character": "fps-rules:target_dummy", "name": "Ledge Imp" }]
                  },
                  {
                    "id": "south_left",
                    "body": "dummy_body",
                    "pos": [1.85, 7.0, 0.0],
                    "yaw": 0,
                    "members": [{ "id": "m1", "character": "fps-rules:target_dummy", "name": "Left Dummy" }]
                  },
                  {
                    "id": "south_right",
                    "body": "dummy_body",
                    "pos": [3.15, 7.0, 0.0],
                    "yaw": 0,
                    "members": [{ "id": "m1", "character": "fps-rules:target_dummy", "name": "Right Dummy" }]
                  },
                  {
                    "id": "north_mate",
                    "body": "marine_body",
                    "control": "MATE_CONTROL",
                    "pos": [2.5, 1.9, 0.0],
                    "yaw": 0,
                    "members": [{ "id": "m1", "character": "fps-rules:target_dummy", "name": "Squadmate" }]
                  },
                  {
                    "id": "north_drum",
                    "body": "drum_body",
                    "pos": [2.5, 1.2, 0.0],
                    "yaw": 0,
                    "members": [{ "id": "m1", "character": "fps-rules:target_dummy", "name": "Drum" }]
                  },
                  {
                    "id": "north_imp",
                    "body": "dummy_body",
                    "pos": [2.5, 0.5, 0.0],
                    "yaw": 180,
                    "members": [{ "id": "m1", "character": "fps-rules:target_dummy", "name": "Imp behind the Drum" }]
                  }
                ]
              },
              {
                "type": "campaign",
                "id": "fps_range",
                "name": "FPS Range",
                "start": { "area": "range", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["marine1"]
              }
            ]
            """.Replace("MATE_CONTROL", mateIsYours ? "player" : "none", StringComparison.Ordinal));
        return campDir;
    }
}
