using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// Verification for #11997 (Continuous 3D targets, heights, extents, and Engine-backed obstruction):
/// - Same Underworlds crate rule works in stepped rooms and continuous 3D without any XY-only script.
/// - Creatures at the same XY on two Z levels separated by a solid floor: flame (line_of_sight) stops at
///   the floor while sound (no barrier) still crosses within 3D radius; neither borrows player Z.
/// - Open shaft with in-range and out-of-range targets at the same XY: in-range receives flame through
///   the open shaft while out-of-range stays unharmed.
/// - Obstructing place_mesh door: targeted at its own surface by world.nearby / reticle, blocks flame
///   while closed, and lets flame pass once opened via CLI/reticle action.
/// - Moving body + controlled elapsed time + pacing change (real_time vs stepped / wait chunking).
/// - Ultima-like switch and NPC interaction on lower vs upper floor alongside Underworlds crate, using
///   shared owner-backed providers and pinned EngineTestHost + EngineSpatialBackend (no second backend).
/// </summary>
public sealed class Continuous3DTargetsAndObstructionTests
{
    [Fact]
    public void Continuous3D_SolidFloor_OpenShaft_DoorObstruction_MovingBody_Pacing_And_UltimaSwitchNpc()
    {
        using TempModules scratch = new();
        WriteMultiLevelFixture(scratch, clockMode: "real_time");
        string rulesDir = Path.Combine(scratch.Root, "c3d-rules");
        string campDir = Path.Combine(scratch.Root, "c3d-camp");
        Validate(scratch.Root, rulesDir, campDir);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 7))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            runner.Begin(DeterministicRandom.Shared);

            // 1. Solid floor (same XY [4.5, 2.0] at Z=0 vs Z=3.5):
            //    world.nearby from lower crate height sees lower_goblin visible=true and upper_goblin visible=false;
            //    door surface (iron_gate) is visible=true at its own face from west of the gate.
            string nearby = string.Join("\n", runner.Execute("probe-nearby", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("lower_goblin:z=0:vis=true", nearby, StringComparison.Ordinal);
            Assert.Contains("upper_goblin:z=3.5:vis=false", nearby, StringComparison.Ordinal);
            Assert.Contains("door:iron_gate:vis=true", nearby, StringComparison.Ordinal);

            // Ignite floor_crate at [3.5, 2.0, 0.0]: burning emits fire (respect: line_of_sight, radius: 4.5)
            // AND sound (no respect barrier, radius: 4.5).
            runner.Execute("light floor_crate", DeterministicRandom.Shared);
            IReadOnlyList<PlayFact> pulse1 = runner.Execute("wait 3s", DeterministicRandom.Shared);

            TacticsState tactics = TacticsDomain.StateOf(runner.State.Domains);
            SortedDictionary<string, TacticalBody> bodies = tactics.Areas["c3d-camp:keep"];

            // lower_goblin (same floor, unobstructed) takes fire damage (10 -> 8) AND hears sound (alerted).
            Assert.Equal(8m, bodies["lower_goblin"].Members["m1"].State.Tracks["hp"].Current);
            Assert.Contains(bodies["lower_goblin"].Members["m1"].State.ActiveConditions.Entries, c => c.Condition.QualifiedId == "c3d-rules:alerted");

            // upper_goblin (same XY, Z=3.5 above solid floor) is BLOCKED from flame (stays 10 HP)
            // while sound (no barrier) STILL reaches it (alerted) — authored propagation difference preserved!
            Assert.Equal(10m, bodies["upper_goblin"].Members["m1"].State.Tracks["hp"].Current);
            Assert.Contains(bodies["upper_goblin"].Members["m1"].State.ActiveConditions.Entries, c => c.Condition.QualifiedId == "c3d-rules:alerted");

            // 2. Open shaft (same XY [15.0, 4.0] at Z=0 crate, Z=2.8 near target, Z=7.8 far target):
            runner.Execute("ignite-shaft", DeterministicRandom.Shared);
            runner.Execute("wait 3s", DeterministicRandom.Shared);
            Assert.Equal(8m, bodies["shaft_near"].Members["m1"].State.Tracks["hp"].Current);
            Assert.Equal(10m, bodies["shaft_far"].Members["m1"].State.Tracks["hp"].Current);

            // 3. Obstructing door (door_crate at [5.2, 8.5, 0] vs behind_door_goblin at [7.2, 8.5, 0], iron_gate at x=6.0..6.4, y=7.5..9.5):
            runner.Execute("ignite-door-crate", DeterministicRandom.Shared);
            runner.Execute("wait 3s", DeterministicRandom.Shared);
            // Closed iron_gate blocks flame completely!
            Assert.Equal(10m, bodies["behind_door_goblin"].Members["m1"].State.Tracks["hp"].Current);

            // Step in front of iron_gate and open it via CLI/reticle action (syncs Engine collision residency!), then wait next pulse:
            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
            (pose.X, pose.Y, pose.Z, pose.Yaw, pose.Pitch) = (4.2, 8.5, 0.0, 90.0, 0.0);
            IReadOnlyList<PlayFact> gateTargets = runner.Execute("targets", DeterministicRandom.Shared);
            Assert.Contains(Assert.Single(gateTargets.OfType<WorldTargetsFact>()).Candidates, c => c.Id == "iron_gate" && c.InSight && c.InReach);
            runner.Execute("open iron_gate", DeterministicRandom.Shared);
            runner.Execute("wait 3s", DeterministicRandom.Shared);
            // Open iron_gate now admits flame!
            Assert.Equal(8m, bodies["behind_door_goblin"].Members["m1"].State.Tracks["hp"].Current);

            // 4. Moving body: mover_goblin starts out of range at [15.0, 10.5, 0.0] (6.5u from shaft_crate -> unharmed),
            //    then moves to [15.0, 5.5, 0.0] (1.5u from shaft_crate) and takes fire damage on the next 3s pulse!
            Assert.Equal(10m, bodies["mover_goblin"].Members["m1"].State.Tracks["hp"].Current);
            bodies["mover_goblin"].SetWorldPose(15.0, 5.5, 0.0, 0.0);
            runner.Execute("wait 3s", DeterministicRandom.Shared);
            Assert.Equal(8m, bodies["mover_goblin"].Members["m1"].State.Tracks["hp"].Current);

            // 5. Ultima-like switch & NPC interactions on lower floor vs blocked upper floor at the SAME XY:
            //    Return player to [2.0, 2.0, 0.0] facing east.
            (pose.X, pose.Y, pose.Z, pose.Yaw, pose.Pitch) = (2.0, 2.0, 0.0, 90.0, 0.0);
            IReadOnlyList<PlayFact> targetsFacts = runner.Execute("targets", DeterministicRandom.Shared);
            WorldTargetsFact tf = Assert.Single(targetsFacts.OfType<WorldTargetsFact>());
            Assert.Contains(tf.Candidates, c => c.Id == "brass_switch" && c.InSight && c.InReach);
            Assert.Contains(tf.Candidates, c => c.Id == "floor_crate" && c.InSight && c.InReach);
            Assert.DoesNotContain(tf.Candidates, c => c.Id == "upper_switch" && c.Acquirable);

            string pullLower = string.Join("\n", runner.Execute("pull brass_switch", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("The brass switch clicks.", pullLower, StringComparison.Ordinal);

            IReadOnlyList<PlayFact> pullUpper = runner.Execute("pull upper_switch", DeterministicRandom.Shared);
            Assert.Contains(pullUpper, f => f is RefusedFact);

            string talkLower = string.Join("\n", runner.Execute("talk town_sage", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("Welcome to the lower hall.", talkLower, StringComparison.Ordinal);

            IReadOnlyList<PlayFact> talkUpper = runner.Execute("talk upper_sage", DeterministicRandom.Shared);
            Assert.Contains(talkUpper, f => f is RefusedFact);
        });
    }

    [Fact]
    public void Continuous3D_PacingChange_RealTimeVsSteppedChunkedElapsedTime_ProducesIdenticalEligibility()
    {
        using TempModules scratchRt = new();
        WriteMultiLevelFixture(scratchRt, clockMode: "real_time");
        Validate(scratchRt.Root, Path.Combine(scratchRt.Root, "c3d-rules"), Path.Combine(scratchRt.Root, "c3d-camp"));
        ModuleSet setRt = ModuleLoader.Load(Path.Combine(scratchRt.Root, "c3d-camp"), [scratchRt.Root], domains: TalesDomains.Default);
        Assert.True(setRt.IsValid, string.Join(Environment.NewLine, setRt.Diagnostics));

        using TempModules scratchSt = new();
        WriteMultiLevelFixture(scratchSt, clockMode: "stepped");
        Validate(scratchSt.Root, Path.Combine(scratchSt.Root, "c3d-rules"), Path.Combine(scratchSt.Root, "c3d-camp"));
        ModuleSet setSt = ModuleLoader.Load(Path.Combine(scratchSt.Root, "c3d-camp"), [scratchSt.Root], domains: TalesDomains.Default);
        Assert.True(setSt.IsValid, string.Join(Environment.NewLine, setSt.Diagnostics));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            RuleSet rulesRt = setRt.Rules!;
            Definition campRt = rulesRt.OfType(DefinitionTypes.Campaign).Single();
            CampaignRunner rt = new(rulesRt, CampaignRunner.NewState(rulesRt, campRt, CampaignRunner.StartingParty(rulesRt, campRt)!, seed: 7))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            rt.Begin(DeterministicRandom.Shared);
            rt.Execute("light floor_crate", DeterministicRandom.Shared);
            rt.Execute("ignite-shaft", DeterministicRandom.Shared);
            rt.Execute("wait 6s", DeterministicRandom.Shared);

            RuleSet rulesSt = setSt.Rules!;
            Definition campSt = rulesSt.OfType(DefinitionTypes.Campaign).Single();
            CampaignRunner st = new(rulesSt, CampaignRunner.NewState(rulesSt, campSt, CampaignRunner.StartingParty(rulesSt, campSt)!, seed: 7))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            st.Begin(DeterministicRandom.Shared);
            st.Execute("light floor_crate", DeterministicRandom.Shared);
            st.Execute("ignite-shaft", DeterministicRandom.Shared);
            // Chunked 1s steps across stepped pacing totaling the exact same 6000 ms elapsed time:
            for (int i = 0; i < 6; i++)
            {
                st.Execute("wait 1s", DeterministicRandom.Shared);
            }

            SortedDictionary<string, TacticalBody> bRt = TacticsDomain.StateOf(rt.State.Domains).Areas["c3d-camp:keep"];
            SortedDictionary<string, TacticalBody> bSt = TacticsDomain.StateOf(st.State.Domains).Areas["c3d-camp:keep"];

            Assert.Equal(6m, bRt["lower_goblin"].Members["m1"].State.Tracks["hp"].Current);
            Assert.Equal(bRt["lower_goblin"].Members["m1"].State.Tracks["hp"].Current, bSt["lower_goblin"].Members["m1"].State.Tracks["hp"].Current);

            Assert.Equal(10m, bRt["upper_goblin"].Members["m1"].State.Tracks["hp"].Current);
            Assert.Equal(bRt["upper_goblin"].Members["m1"].State.Tracks["hp"].Current, bSt["upper_goblin"].Members["m1"].State.Tracks["hp"].Current);

            Assert.Equal(6m, bRt["shaft_near"].Members["m1"].State.Tracks["hp"].Current);
            Assert.Equal(bRt["shaft_near"].Members["m1"].State.Tracks["hp"].Current, bSt["shaft_near"].Members["m1"].State.Tracks["hp"].Current);

            Assert.Equal(10m, bRt["shaft_far"].Members["m1"].State.Tracks["hp"].Current);
            Assert.Equal(bRt["shaft_far"].Members["m1"].State.Tracks["hp"].Current, bSt["shaft_far"].Members["m1"].State.Tracks["hp"].Current);
        });
    }

    private static void Validate(string root, string rulesDir, string campDir)
    {
        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", rulesDir, "--json"], sw, root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }
    }

    private static void WriteMultiLevelFixture(TempModules scratch, string clockMode)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        scratch.Manifest("c3d-rules", """
            {
              "format": 1,
              "id": "c3d-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Continuous 3D Rules",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine("c3d-rules", "rules.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "class", "id": "delver", "name": "Delver", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "stimulus", "id": "fire", "name": "Fire", "default_track": "hp" },
              { "type": "stimulus", "id": "sound", "name": "Sound" },
              {
                "type": "condition",
                "id": "burning",
                "name": "Burning",
                "slot": "combustion",
                "after_ms": 60000,
                "every_ms": 3000,
                "emit": [
                  { "stimulus": "fire", "amount": 2, "to": "adjacent", "radius": 4.5, "respect": "line_of_sight" },
                  { "stimulus": "sound", "amount": 2, "to": "adjacent", "radius": 4.5 }
                ]
              },
              { "type": "condition", "id": "alerted", "name": "Alerted", "after_ms": 60000 },
              {
                "type": "material",
                "id": "flammable",
                "name": "Flammable",
                "tag": "wood",
                "catches": [{ "on": "fire", "at_least": 1, "becomes": "burning" }]
              },
              {
                "type": "material",
                "id": "hearing",
                "name": "Hearing",
                "tag": "ears",
                "catches": [{ "on": "sound", "at_least": 1, "becomes": "alerted" }]
              },
              {
                "type": "body",
                "id": "party_body",
                "name": "Party",
                "faction": "party",
                "step_ms": 500,
                "radius": 0.35,
                "height": 1.8
              },
              {
                "type": "body",
                "id": "foe_body",
                "name": "Goblin Body",
                "faction": "foe",
                "step_ms": 500,
                "radius": 0.35,
                "height": 1.5
              },
              {
                "type": "monster",
                "id": "goblin",
                "name": "Goblin",
                "tags": ["ears"],
                "tracks": { "hp": "10" },
                "xp": 10,
                "actions": []
              },
              {
                "type": "interaction",
                "id": "light_wood",
                "verb": "light",
                "target": { "kind": "object", "tags": ["wood"], "reach": 3, "los": true },
                "operations": [{ "op": "deliver_stimulus", "to": "target", "stimulus": "fire", "amount": 2 }],
                "text": "You ignite {target.name}."
              }
            ]
            """);

        scratch.Manifest("c3d-camp", """
            {
              "format": 1,
              "id": "c3d-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Continuous 3D Campaign",
              "requires": [
                { "id": "c3d-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/probes.ts"] }
            }
            """);
        scratch.Write(Path.Combine("c3d-camp", "world.json"), $$"""
            [
              { "type": "variable", "id": "switch_pulled", "value_type": "boolean", "initial": false },
              { "type": "event", "id": "sage_lower_talk", "kind": "text", "text": "Welcome to the lower hall." },
              { "type": "event", "id": "sage_upper_talk", "kind": "text", "text": "Greetings from the balcony." },
              {
                "type": "area",
                "id": "keep",
                "name": "Two-Tier Keep",
                "renderer": "place_mesh",
                "clock": { "mode": "{{clockMode}}" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [20, 12, 12] },
                  "reticle": { "reach": 4.0, "scan_radius": 12.0 }
                },
                "place_mesh": {
                  "materials": [
                    { "id": "stone", "color": "#777777" },
                    { "id": "iron", "color": "#444455" }
                  ],
                  "parts": [
                    {
                      "id": "structure",
                      "material": "stone",
                      "boxes": [
                        { "min": [0, 0, -0.5], "max": [20, 12, 0] },
                        { "min": [0, 0, 3.0], "max": [10, 12, 3.4] },
                        { "min": [6.0, 0, 0], "max": [6.4, 7.5, 3.0] },
                        { "min": [6.0, 9.5, 0], "max": [6.4, 12.0, 3.0] }
                      ]
                    },
                    {
                      "id": "gate_leaf",
                      "material": "iron",
                      "door": "iron_gate",
                      "boxes": [
                        { "min": [6.0, 7.5, 0], "max": [6.4, 9.5, 3.0] }
                      ]
                    }
                  ],
                  "doors": [
                    { "id": "iron_gate", "starts_open": false, "travel": [0, 0, 3.0], "duration_ms": 100 }
                  ]
                },
                "objects": [
                  { "id": "floor_crate", "name": "Floor Crate", "kind": "prop", "at": [3, 2], "pos": [3.5, 2.0, 0.0], "tags": ["wood"] },
                  { "id": "shaft_crate", "name": "Shaft Crate", "kind": "prop", "at": [15, 4], "pos": [15.0, 4.0, 0.0], "tags": ["wood"] },
                  { "id": "door_crate", "name": "Door Crate", "kind": "prop", "at": [5, 8], "pos": [5.2, 8.5, 0.0], "tags": ["wood"] },
                  {
                    "id": "brass_switch",
                    "name": "Brass Switch",
                    "kind": "lever",
                    "at": [2, 2],
                    "pos": [2.5, 2.0, 0.0],
                    "verbs": [
                      { "verb": "pull", "set": { "switch_pulled": "true" }, "text": "The brass switch clicks." }
                    ]
                  },
                  {
                    "id": "upper_switch",
                    "name": "Upper Switch",
                    "kind": "lever",
                    "at": [2, 2],
                    "pos": [2.5, 2.0, 3.5],
                    "verbs": [
                      { "verb": "pull", "text": "Upper switch pulled." }
                    ]
                  }
                ],
                "interactables": [
                  { "id": "town_sage", "name": "Town Sage", "kind": "npc", "pos": [2.2, 3.2, 0.9], "reach": 3.5, "event": "sage_lower_talk" },
                  { "id": "upper_sage", "name": "Upper Sage", "kind": "npc", "pos": [2.2, 3.2, 4.4], "reach": 3.5, "event": "sage_upper_talk" }
                ],
                "entries": {
                  "start": { "at": [2, 2], "pos": [2.0, 2.0, 0.0], "facing": "east", "yaw": 90 }
                }
              },
              {
                "type": "tactics",
                "id": "keep_tactics",
                "area": "keep",
                "bodies": [
                  { "id": "party", "body": "c3d-rules:party_body", "name": "Delver", "party": true },
                  {
                    "id": "lower_goblin",
                    "body": "c3d-rules:foe_body",
                    "name": "Lower Goblin",
                    "at": [4, 2],
                    "pos": [4.5, 2.0, 0.0],
                    "members": [{ "id": "m1", "monster": "c3d-rules:goblin", "name": "Lower Goblin" }]
                  },
                  {
                    "id": "upper_goblin",
                    "body": "c3d-rules:foe_body",
                    "name": "Upper Goblin",
                    "at": [4, 2],
                    "pos": [4.5, 2.0, 3.5],
                    "members": [{ "id": "m1", "monster": "c3d-rules:goblin", "name": "Upper Goblin" }]
                  },
                  {
                    "id": "shaft_near",
                    "body": "c3d-rules:foe_body",
                    "name": "Shaft Near",
                    "at": [15, 4],
                    "pos": [15.0, 4.0, 2.8],
                    "members": [{ "id": "m1", "monster": "c3d-rules:goblin", "name": "Shaft Near" }]
                  },
                  {
                    "id": "shaft_far",
                    "body": "c3d-rules:foe_body",
                    "name": "Shaft Far",
                    "at": [15, 4],
                    "pos": [15.0, 4.0, 7.8],
                    "members": [{ "id": "m1", "monster": "c3d-rules:goblin", "name": "Shaft Far" }]
                  },
                  {
                    "id": "behind_door_goblin",
                    "body": "c3d-rules:foe_body",
                    "name": "Behind Door Goblin",
                    "at": [7, 8],
                    "pos": [7.2, 8.5, 0.0],
                    "members": [{ "id": "m1", "monster": "c3d-rules:goblin", "name": "Behind Door Goblin" }]
                  },
                  {
                    "id": "mover_goblin",
                    "body": "c3d-rules:foe_body",
                    "name": "Mover Goblin",
                    "at": [15, 10],
                    "pos": [15.0, 10.5, 0.0],
                    "members": [{ "id": "m1", "monster": "c3d-rules:goblin", "name": "Mover Goblin" }]
                  }
                ]
              },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Delver",
                  "levels": [{ "class": "c3d-rules:delver", "gain": 20 }],
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } }
                }
              },
              {
                "type": "campaign",
                "id": "c3d",
                "name": "Continuous 3D Test",
                "start": { "area": "keep", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);

        scratch.Write(Path.Combine("c3d-camp", "scripts", "probes.ts"), """
            command("probe-nearby", () => {
              const bodies = world.nearby([3.5, 2.0, 0.5], 6.0, { kinds: ["body"] });
              for (const b of bodies) {
                say(b.id + ":z=" + b.z + ":vis=" + b.visible);
              }
              const doors = world.nearby([4.2, 8.5, 1.5], 6.0, { kinds: ["door"] });
              for (const d of doors) {
                say("door:" + d.id + ":vis=" + d.visible);
              }
            }, { costs_time: false });

            command("ignite-shaft", () => {
              op({ op: "deliver_stimulus", stimulus: "c3d-rules:fire", target: "object:c3d-camp:keep@shaft_crate", amount: 2 });
            });

            command("ignite-door-crate", () => {
              op({ op: "deliver_stimulus", stimulus: "c3d-rules:fire", target: "object:c3d-camp:keep@door_crate", amount: 2 });
            });
            """);
    }

    private static byte[] TinyPng() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAYAAAAf8/9hAAAAH0lEQVR4nGP8z8Dwn4EIwDiqYVQDfQ2g2oBRDQwMAB0CAwH2m4gYAAAAAElFTkSuQmCC");
}
