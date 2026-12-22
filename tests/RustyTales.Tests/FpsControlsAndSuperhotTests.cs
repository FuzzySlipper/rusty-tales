using System.Text.Json.Nodes;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;

namespace RustyTales.Tests;

public sealed class FpsControlsAndSuperhotTests
{
    [Fact]
    public void SuperhotMode_FreezesWhileIdle_AdvancesDuringActionMoveAndPassTime_AndTogglesCleanly()
    {
        using TempModules scratch = new();
        string campDir = WriteFpsSuperhotFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 55);
            CampaignRunner runner = new(rules, state)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            try
            {
                runner.Begin(DeterministicRandom.Shared);

                // Area clock is mode: "superhot" -> SuperhotMode starts ON, idle -> IsSuperhotActive() == false!
                Assert.True(runner.SuperhotMode);
                Assert.False(runner.IsSuperhotActive());

                // 1. Host frame ticks (Advance) while idle/thinking advance ZERO simulation steps!
                long stepBefore = runner.Step;
                List<PlayFact> idleFacts = runner.Advance(1000, DeterministicRandom.Shared);
                Assert.Equal(stepBefore, runner.Step);
                Assert.Empty(idleFacts);

                // 2. Starting an attack (act fire) activates time for the exact duration of the attack animation, then freezes again!
                runner.Execute("act fire", DeterministicRandom.Shared);
                Assert.True(runner.IsSuperhotActive());
                List<PlayFact> actionFacts = runner.Advance(1000, DeterministicRandom.Shared);
                Assert.True(runner.Step > stepBefore);
                Assert.Contains(actionFacts, f => f is ActionDoneFact);
                // Once action finishes, Superhot freezes automatically!
                Assert.False(runner.IsSuperhotActive());
                long stepAfterAction = runner.Step;
                runner.Advance(1000, DeterministicRandom.Shared);
                Assert.Equal(stepAfterAction, runner.Step);

                // 3. Engaging pass_time control (hold pass_time) advances time while standing still, then releasing freezes it!
                runner.Execute("hold pass_time", DeterministicRandom.Shared);
                Assert.True(runner.IsSuperhotActive());
                runner.Advance(200, DeterministicRandom.Shared);
                Assert.True(runner.Step > stepAfterAction);
                runner.Execute("release pass_time", DeterministicRandom.Shared);
                Assert.False(runner.IsSuperhotActive());
                long stepAfterPass = runner.Step;
                runner.Advance(500, DeterministicRandom.Shared);
                Assert.Equal(stepAfterPass, runner.Step);

                // 4. Explicit `wait 200ms` (agent explicit pass-time command) still advances 200ms!
                runner.Execute("wait 200ms", DeterministicRandom.Shared);
                Assert.True(runner.Step > stepAfterPass);
                Assert.False(runner.IsSuperhotActive());

                // 5. Toggle Superhot OFF -> real-time Advance runs freely even when idle!
                IReadOnlyList<PlayFact> offFacts = runner.Execute("superhot off", DeterministicRandom.Shared);
                Assert.False(runner.SuperhotMode);
                Assert.Contains(offFacts.OfType<TextFact>(), t => t.Text.Contains("disabled"));
                long stepBeforeFree = runner.Step;
                runner.Advance(200, DeterministicRandom.Shared);
                Assert.True(runner.Step > stepBeforeFree);

                // Toggle back ON via `superhot toggle`
                runner.Execute("superhot toggle", DeterministicRandom.Shared);
                Assert.True(runner.SuperhotMode);
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    /// <summary>A timer due on the step that ends the party's action runs on that step, not whenever time next moves (#12117).</summary>
    [Fact]
    public void SuperhotRunsWhatIsDueOnTheStepThatEndsTheActionBeforeItHolds()
    {
        using TempModules scratch = new();
        string campDir = WriteFpsSuperhotFixture(scratch);
        string manifestPath = Path.Combine(campDir, "module.json");
        JsonObject manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        manifest["scripts"] = JsonNode.Parse("""{ "files": ["scripts/late.ts"] }""");
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        scratch.Write("fps-sh/scripts/late.ts", """
            command("arm", (words) => { after(Number(words[1]), "late"); });
            timer("late", () => { say(`late:${read("campaign.now_ms")}`); });
            """);
        using (StringWriter validated = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--modules", scratch.Root], validated, scratch.Root) == TalesCli.Ok, validated.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            (long Armed, long Ended, List<string> Said) Fire(long timerMs)
            {
                CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 55))
                {
                    SpatialBackend = new EngineSpatialBackend(engine.Spatial),
                };
                try
                {
                    runner.Begin(DeterministicRandom.Shared);
                    long armed = runner.State.Clock.PresentMs;
                    runner.Execute($"arm {timerMs}", DeterministicRandom.Shared);
                    runner.Execute("act fire", DeterministicRandom.Shared);
                    List<PlayFact> facts = runner.Advance(1000, DeterministicRandom.Shared);
                    Assert.False(runner.IsSuperhotActive());
                    return (armed, runner.State.Clock.PresentMs, facts.Select(fact => fact.Describe()).Where(line => line.Contains("late:", StringComparison.Ordinal)).ToList());
                }
                finally
                {
                    runner.DisposeSpatial();
                }
            }

            (long armed, long ended, List<string> early) = Fire(60_000);
            Assert.Empty(early);
            Assert.Contains($"late:{ended}", Assert.Single(Fire(ended - armed).Said), StringComparison.Ordinal);
        });
    }

    [Fact]
    public void FpsControls_SprintFovAndHotbar_ResolveAndExecuteDeterministically()
    {
        using TempModules scratch = new();
        string campDir = WriteFpsSuperhotFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        Definition area = rules.Find(DefinitionTypes.Area, "fps-sh:hall", out _)!;

        // 1. Camera FOV and controls resolution: area.continuous.fov=95, controls="fps"
        Assert.Equal("fps", ContinuousAreaConfig.ResolveControls(area, campaign));
        Assert.Equal(95.0, ContinuousAreaConfig.ResolveFov(area, campaign));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            // Compare walk distance vs sprint distance over 400ms!
            CampaignRunner walkRunner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 7))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            double walkDist;
            try
            {
                walkRunner.Begin(DeterministicRandom.Shared);
                double startX = ContinuousWorldDomain.StateOf(walkRunner.State.Domains).X;
                walkRunner.Execute("hold forward", DeterministicRandom.Shared);
                walkRunner.Advance(400, DeterministicRandom.Shared);
                walkRunner.Execute("release forward", DeterministicRandom.Shared);
                walkDist = ContinuousWorldDomain.StateOf(walkRunner.State.Domains).X - startX;
            }
            finally
            {
                walkRunner.DisposeSpatial();
            }

            CampaignRunner sprintRunner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 7))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            double sprintDist;
            try
            {
                sprintRunner.Begin(DeterministicRandom.Shared);
                double startX = ContinuousWorldDomain.StateOf(sprintRunner.State.Domains).X;
                sprintRunner.Execute("hold forward", DeterministicRandom.Shared);
                sprintRunner.Execute("hold sprint", DeterministicRandom.Shared);
                sprintRunner.Advance(400, DeterministicRandom.Shared);
                sprintRunner.Execute("release", DeterministicRandom.Shared);
                sprintDist = ContinuousWorldDomain.StateOf(sprintRunner.State.Domains).X - startX;

                // 2. Hotbar 2 equips shotgun (slot 2 in hotbar_items)!
                Assert.Equal("pistol", sprintRunner.State.Party[0].Equipment[0].Id);
                sprintRunner.Execute("hotbar 2", DeterministicRandom.Shared);
                Assert.Contains(sprintRunner.State.Party[0].Equipment, item => item.Id == "shotgun");
            }
            finally
            {
                sprintRunner.DisposeSpatial();
            }

            Assert.True(sprintDist > walkDist * 1.4, $"Expected sprint ({sprintDist:F2}) > 1.4x walk ({walkDist:F2}).");
        });
    }

    [Fact]
    public void SuperhotDiscreteRealTimeGrid_AdvancesActionQuantumOnGameplayCommandsAndZeroOnInspectionOrIdle()
    {
        // Den #11751: Centralized ClockStatus + deterministic Superhot action quantum for discrete real-time grid areas.
        using TempModules scratch = new();
        scratch.Module("grid-sh-rules", "ruleset");
        scratch.Write("grid-sh-rules/rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "class", "id": "warden_class", "name": "Warden", "levels": [{ "xp": 0, "hp": "10" }] },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "array", "array": [10], "default": true },
              { "type": "item", "id": "flask", "name": "Water Flask", "kind": "gear", "cost": 1, "currency": "gold", "weight": 1 }
            ]
            """);

        scratch.Module("grid-sh-art", "assets");
        string campDir = scratch.Module(
            "grid-sh",
            "campaign",
            requires: $"{TempModules.Require("grid-sh-rules", "*")}, {TempModules.Require("grid-sh-art", "*")}");
        scratch.Write("grid-sh/campaign.json", """
            [
              {
                "type": "npc",
                "id": "warden",
                "character": {
                  "name": "Warden",
                  "creation": "grid-sh-rules:std",
                  "levels": [{ "class": "grid-sh-rules:warden_class", "gain": 10 }],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 10, "max": 10 } },
                  "balances": { "gold": 0 },
                  "equipment": [],
                  "conditions": []
                }
              },
              {
                "type": "campaign",
                "id": "grid_sh",
                "name": "Grid Superhot Test",
                "clock": { "mode": "real_time", "superhot": true, "superhot_action_ms": 500, "step_ms": 100 },
                "start": { "area": "room", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": [ "warden" ]
              },
              {
                "type": "area",
                "id": "room",
                "name": "Test Room",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "objects": [
                  {
                    "id": "lever",
                    "name": "Wall Lever",
                    "at": [1, 0],
                    "verbs": [
                      { "verb": "pull", "text": "You pull the wall lever." }
                    ]
                  }
                ]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 11);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Drop a floor item at [1, 0] to test `take` advancing time.
        Definition flask = rules.Find(DefinitionTypes.Item, "grid-sh-rules:flask", out _)!;
        state.Features.FloorItems.Add(new FloorItem { Area = state.Area, X = 1, Y = 0, Copy = Core.Characters.ItemCopy.Default(flask), Count = 1 });

        // 1. Centralized ClockStatus reflects superhot holding when idle.
        ClockStatus idleStatus = runner.GetClockStatus();
        Assert.True(idleStatus.IsRealTime);
        Assert.True(idleStatus.Superhot);
        Assert.False(idleStatus.Active);
        Assert.True(idleStatus.Holding);
        Assert.False(idleStatus.Advancing);
        Assert.Equal(500, idleStatus.SuperhotActionMs);

        // 2. Host Advance while idle/thinking advances 0 ms.
        runner.Advance(2000, DeterministicRandom.Shared);
        Assert.Equal(0L, state.Clock.ElapsedMs);

        // 3. Pure inspection commands (`look`, `status`, `journal`) advance 0 ms.
        runner.Execute("look", DeterministicRandom.Shared);
        runner.Execute("status", DeterministicRandom.Shared);
        runner.Execute("journal", DeterministicRandom.Shared);
        Assert.Equal(0L, state.Clock.ElapsedMs);

        // 4. Refused command (walking west into wall) advances 0 ms.
        IReadOnlyList<PlayFact> bumped = runner.Execute("west", DeterministicRandom.Shared);
        Assert.Contains(bumped, f => f is RefusedFact);
        Assert.Equal(0L, state.Clock.ElapsedMs);

        // 5. Discrete movement (`east`) advances exactly 500 ms (5 steps of 100 ms).
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal(500L, state.Clock.ElapsedMs);

        // 6. Discrete item pickup (`take flask`) advances another 500 ms -> 1000 ms.
        runner.Execute("take flask", DeterministicRandom.Shared);
        Assert.Equal(1000L, state.Clock.ElapsedMs);

        // 7. Discrete object interaction (`pull lever`) advances another 500 ms -> 1500 ms.
        runner.Execute("pull lever", DeterministicRandom.Shared);
        Assert.Equal(1500L, state.Clock.ElapsedMs);

        // 8. Explicit `wait 300ms` advances 300 ms -> 1800 ms.
        runner.Execute("wait 300ms", DeterministicRandom.Shared);
        Assert.Equal(1800L, state.Clock.ElapsedMs);

        // 9. Toggling superhot OFF releases hold cleanly; externalHold still holds via single authority.
        runner.Execute("superhot off", DeterministicRandom.Shared);
        Assert.False(runner.GetClockStatus().Holding);
        Assert.True(runner.GetClockStatus().Advancing);
        Assert.True(runner.GetClockStatus(externalHold: true).Holding);
        Assert.False(runner.GetClockStatus(externalHold: true).Advancing);

        // 10. `tales schema area` documents `superhot_action_ms`.
        StringWriter schemaOut = new();
        Assert.Equal(0, RustyTales.Cli.TalesCli.Run(["schema", "area"], schemaOut, Rules.RepositoryRoot));
        Assert.Contains("superhot_action_ms", schemaOut.ToString(), StringComparison.Ordinal);
    }

    private static string WriteFpsSuperhotFixture(TempModules scratch)
    {
        scratch.Module("fps-sh-rules", "ruleset");
        scratch.Write("fps-sh-rules/rules.json", """
            [
              { "type": "attribute", "id": "aim", "name": "Aim", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Hit Points", "min": 0, "max": "100", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "slot", "id": "weapon_hand", "name": "Weapon", "kinds": ["weapon"], "count": 1 },
              { "type": "item", "id": "pistol", "name": "Pistol", "kind": "weapon", "cost": 10, "currency": "gold", "weight": 2 },
              { "type": "item", "id": "shotgun", "name": "Shotgun", "kind": "weapon", "cost": 25, "currency": "gold", "weight": 4 },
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
                "type": "combat",
                "id": "fps_combat",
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

        scratch.Module("fps-sh-art", "assets");
        string campDir = scratch.Module("fps-sh", "campaign", requires: """{ "id": "fps-sh-rules", "version": "^0.1.0" }, { "id": "fps-sh-art", "version": "^0.1.0" }""");
        scratch.Write("fps-sh/campaign.json", """
            [
              {
                "type": "npc",
                "id": "marine1",
                "character": {
                  "name": "Marine",
                  "creation": "fps-sh-rules:standard",
                  "levels": [{ "class": "fps-sh-rules:marine", "gain": 100 }],
                  "experience": 0,
                  "attributes": { "aim": 10 },
                  "tracks": { "hp": { "current": 100, "max": 100 } },
                  "balances": { "gold": 0 },
                  "equipment": ["fps-sh-rules:pistol"],
                  "pack": ["fps-sh-rules:shotgun"],
                  "conditions": []
                }
              },
              {
                "type": "timed_action",
                "id": "fire",
                "name": "Fire",
                "windup_ms": "60",
                "effect_ms": "40",
                "recovery_ms": "100",
                "target": { "shape": "line", "aim": "crosshair", "require_target": false, "range": 20, "hits": "any" },
                "hit": [{ "op": "damage", "track": "fps-sh-rules:hp", "amount": "10" }]
              },
              {
                "type": "body",
                "id": "marine_body",
                "name": "Marine",
                "faction": "party",
                "step_ms": 300,
                "radius": 0.4,
                "height": 1.8,
                "actions": ["fire"]
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Superhot Hall",
                "clock": { "mode": "superhot" },
                "map": [
                  "+--+--+--+--+--+--+--+--+--+--+",
                  "|                             |",
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|                             |",
                  "+--+--+--+--+--+--+--+--+--+--+"
                ],
                "continuous": {
                  "controls": "fps",
                  "fov": 95,
                  "sprint_scale": 1.8,
                  "primary_action": "fire",
                  "hotbar_items": ["pistol", "shotgun"],
                  "geometry": { "floor_z": 0.0 }
                },
                "entries": {
                  "start": { "at": [1, 1], "facing": "east", "pos": [1.5, 1.5, 0.0], "yaw": 90, "pitch": 0 }
                }
              },
              {
                "type": "tactics",
                "id": "hall_tactics",
                "area": "hall",
                "bodies": [
                  { "id": "party", "body": "marine_body", "party": true }
                ]
              },
              {
                "type": "campaign",
                "id": "fps_sh_camp",
                "name": "FPS Superhot Test",
                "start": { "area": "hall", "entry": "start" },
                "camera": { "fov": 90, "controls": "fps", "mouse_sensitivity": 0.2 },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["marine1"]
              }
            ]
            """);
        return campDir;
    }
}
