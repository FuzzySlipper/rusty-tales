using System.Text;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Persistence;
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
            Assert.Equal(8m, runner.State.Member(bodies["lower_goblin"], "m1").Tracks["hp"].Current);
            Assert.Contains(runner.State.Member(bodies["lower_goblin"], "m1").ActiveConditions.Entries, c => c.Condition.QualifiedId == "c3d-rules:alerted");

            // upper_goblin (same XY, Z=3.5 above solid floor) is BLOCKED from flame (stays 10 HP)
            // while sound (no barrier) STILL reaches it (alerted) — authored propagation difference preserved!
            Assert.Equal(10m, runner.State.Member(bodies["upper_goblin"], "m1").Tracks["hp"].Current);
            Assert.Contains(runner.State.Member(bodies["upper_goblin"], "m1").ActiveConditions.Entries, c => c.Condition.QualifiedId == "c3d-rules:alerted");

            // 2. Open shaft (same XY [15.0, 4.0] at Z=0 crate, Z=2.8 near target, Z=7.8 far target):
            runner.Execute("ignite-shaft", DeterministicRandom.Shared);
            runner.Execute("wait 3s", DeterministicRandom.Shared);
            Assert.Equal(8m, runner.State.Member(bodies["shaft_near"], "m1").Tracks["hp"].Current);
            Assert.Equal(10m, runner.State.Member(bodies["shaft_far"], "m1").Tracks["hp"].Current);

            // 3. Obstructing door (door_crate at [5.2, 8.5, 0] vs behind_door_goblin at [7.2, 8.5, 0], iron_gate at x=6.0..6.4, y=7.5..9.5):
            runner.Execute("ignite-door-crate", DeterministicRandom.Shared);
            runner.Execute("wait 3s", DeterministicRandom.Shared);
            // Closed iron_gate blocks flame completely!
            Assert.Equal(10m, runner.State.Member(bodies["behind_door_goblin"], "m1").Tracks["hp"].Current);

            // Step in front of iron_gate and open it via CLI/reticle action (syncs Engine collision residency!), then wait next pulse:
            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
            (pose.X, pose.Y, pose.Z, pose.Yaw, pose.Pitch) = (4.2, 8.5, 0.0, 90.0, 0.0);
            IReadOnlyList<PlayFact> gateTargets = runner.Execute("targets", DeterministicRandom.Shared);
            Assert.Contains(Assert.Single(gateTargets.OfType<WorldTargetsFact>()).Candidates, c => c.Id == "iron_gate" && c.InSight && c.InReach);
            runner.Execute("open iron_gate", DeterministicRandom.Shared);
            runner.Execute("wait 3s", DeterministicRandom.Shared);
            // Open iron_gate now admits flame!
            Assert.Equal(8m, runner.State.Member(bodies["behind_door_goblin"], "m1").Tracks["hp"].Current);

            // 4. Moving body: mover_goblin starts out of range at [15.0, 10.5, 0.0] (6.5u from shaft_crate -> unharmed),
            //    then moves to [15.0, 5.5, 0.0] (1.5u from shaft_crate) and takes fire damage on the next 3s pulse!
            Assert.Equal(10m, runner.State.Member(bodies["mover_goblin"], "m1").Tracks["hp"].Current);
            bodies["mover_goblin"].SetWorldPose(15.0, 5.5, 0.0, 0.0);
            runner.Execute("wait 3s", DeterministicRandom.Shared);
            Assert.Equal(8m, runner.State.Member(bodies["mover_goblin"], "m1").Tracks["hp"].Current);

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

            Assert.Equal(6m, rt.State.Member(bRt["lower_goblin"], "m1").Tracks["hp"].Current);
            Assert.Equal(rt.State.Member(bRt["lower_goblin"], "m1").Tracks["hp"].Current, st.State.Member(bSt["lower_goblin"], "m1").Tracks["hp"].Current);

            Assert.Equal(10m, rt.State.Member(bRt["upper_goblin"], "m1").Tracks["hp"].Current);
            Assert.Equal(rt.State.Member(bRt["upper_goblin"], "m1").Tracks["hp"].Current, st.State.Member(bSt["upper_goblin"], "m1").Tracks["hp"].Current);

            Assert.Equal(6m, rt.State.Member(bRt["shaft_near"], "m1").Tracks["hp"].Current);
            Assert.Equal(rt.State.Member(bRt["shaft_near"], "m1").Tracks["hp"].Current, st.State.Member(bSt["shaft_near"], "m1").Tracks["hp"].Current);

            Assert.Equal(10m, rt.State.Member(bRt["shaft_far"], "m1").Tracks["hp"].Current);
            Assert.Equal(rt.State.Member(bRt["shaft_far"], "m1").Tracks["hp"].Current, st.State.Member(bSt["shaft_far"], "m1").Tracks["hp"].Current);
        });
    }

    [Fact]
    public void Continuous3D_CanonicalPlaceActions_BoundsDistance_FiniteInitialCondition_ActorItemHeight_AreaActorTalk_And_PoseAlignment()
    {
        using TempModules scratch = new();
        WriteMultiLevelFixture(scratch, clockMode: "turn", includeReviewCases: true);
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
            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);

            // R11997-1 (part A): nearby returns canonical place door:c3d-camp:keep@iron_gate,
            // and focus + open accept that exact canonical place key!
            string doorProbe = string.Join("\n", runner.Execute("probe-nearby", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("doorplace:door:c3d-camp:keep@iron_gate", doorProbe, StringComparison.Ordinal);
            (pose.X, pose.Y, pose.Z, pose.Yaw, pose.Pitch) = (5.4, 8.5, 0.0, 90.0, 0.0);
            IReadOnlyList<PlayFact> focusGate = runner.Execute("focus door:c3d-camp:keep@iron_gate", DeterministicRandom.Shared);
            Assert.DoesNotContain(focusGate, f => f is RefusedFact);
            IReadOnlyList<PlayFact> openGate = runner.Execute("open door:c3d-camp:keep@iron_gate", DeterministicRandom.Shared);
            Assert.DoesNotContain(openGate, f => f is RefusedFact);
            Assert.True(PlaceMeshDomain.StateOf(runner.State.Domains).Area("c3d-camp:keep").Doors.TryGetValue("iron_gate", out PlaceDoorState? gateState) && gateState.TargetOpen);

            // R11997-1 (part B) & R11997-6: 3-unit-tall pillar based at [16, 2, 0] (radius 0.45, height 3.0)
            // in open space with eye at [16, 2, 3.5] (pose z=2.0, eye_height=1.5) -> bounds distance is 0.5u,
            // admitted by BOTH reticle (reach 1.0) AND world.nearby (radius 1.0)!
            (pose.X, pose.Y, pose.Z, pose.Yaw, pose.Pitch) = (16.0, 2.0, 2.0, 0.0, -45.0);
            WorldInteraction.Evaluation pillarEval = WorldInteraction.Evaluate(runner);
            WorldTargetSummary pillarSummary = Assert.Single(pillarEval.Candidates, c => c.Id == "tall_pillar");
            Assert.Equal("object:c3d-camp:keep@tall_pillar", pillarSummary.Place);
            Assert.InRange(pillarSummary.Distance, 0.49, 0.51);
            Assert.True(pillarSummary.InReach);
            Assert.True(pillarSummary.InSight);
            Assert.True(pillarSummary.Acquirable);
            string pillarNearby = string.Join("\n", runner.Execute("probe-pillar-nearby", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("pillar:tall_pillar:0.5", pillarNearby, StringComparison.Ordinal);

            // R11997-4: Standard area.actors NPC above the solid floor at [8.0, 2.0, 3.5] cannot be talked to
            // via named `talk`, bare `talk`, or directional `talk` from below [8.0, 2.0, 0.0]; same-floor actor works.
            (pose.X, pose.Y, pose.Z, pose.Yaw, pose.Pitch) = (8.0, 2.0, 0.0, 0.0, 0.0);
            Assert.Contains(runner.Execute("talk balcony_herald", DeterministicRandom.Shared), f => f is RefusedFact);
            Assert.Contains(runner.Execute("talk", DeterministicRandom.Shared), f => f is RefusedFact);
            Assert.Contains(runner.Execute("talk north", DeterministicRandom.Shared), f => f is RefusedFact);
            Assert.Contains(runner.Execute("talk east", DeterministicRandom.Shared), f => f is RefusedFact);

            (pose.X, pose.Y, pose.Z, pose.Yaw, pose.Pitch) = (8.0, 5.5, 0.0, 180.0, 0.0);
            string talkSameFloor = string.Join("\n", runner.Execute("talk", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("Hall herald greets you.", talkSameFloor, StringComparison.Ordinal);
            string talkSouth = string.Join("\n", runner.Execute("talk south", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("Hall herald greets you.", talkSouth, StringComparison.Ordinal);
            string talkCanonical = string.Join("\n", runner.Execute("talk character:c3d-camp.keep.hall_herald", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("Hall herald greets you.", talkCanonical, StringComparison.Ordinal);

            // R11997-5: Sprite-backed area.objects and area.actors on the same `at` cell with different `pos.z`
            // resolve to their distinct owning 3D poses (used by both targeting and Game SceneView placement).
            Definition keep = runner.State.Area;
            System.Text.Json.JsonElement objectsEl = keep.Json.GetProperty("objects");
            System.Text.Json.JsonElement lowerObjJson = objectsEl.EnumerateArray().First(o => o.GetProperty("id").GetString() == "brass_switch");
            System.Text.Json.JsonElement upperObjJson = objectsEl.EnumerateArray().First(o => o.GetProperty("id").GetString() == "upper_switch");
            (_, _, double lowZ, _, _) = runner.AreaObjects.ResolveContinuousPose(keep, "brass_switch", lowerObjJson);
            (_, _, double highZ, _, _) = runner.AreaObjects.ResolveContinuousPose(keep, "upper_switch", upperObjJson);
            Assert.Equal(0.0, lowZ, 3);
            Assert.Equal(3.5, highZ, 3);
            ActiveActor balconyActor = runner.Actors.InArea(keep).Single(a => a.ShortName == "balcony_herald");
            ActiveActor hallActor = runner.Actors.InArea(keep).Single(a => a.ShortName == "hall_herald");
            Assert.Equal(3.5, runner.Actors.PoseOf(keep, balconyActor).Z, 3);
            Assert.Equal(0.0, runner.Actors.PoseOf(keep, hallActor).Z, 3);

            // R11997-3: Emitting condition on an upper-floor area.actors NPC's carried item emits at the NPC's Z (3.5),
            // hitting upper_herald_crate on the upper floor while NOT hitting lower_herald_crate below the solid floor!
            runner.Execute("ignite-herald-item", DeterministicRandom.Shared);
            runner.Execute("wait 0.1m", DeterministicRandom.Shared);
            Assert.True(runner.State.Features.ObjectStates.TryGetValue("c3d-camp:keep@upper_herald_crate", out WorldObjectState? upperCrateState)
                && upperCrateState.ActiveConditions.Entries.Any(e => e.Condition.QualifiedId == "c3d-rules:burning"));
            bool lowerCaught = runner.State.Features.ObjectStates.TryGetValue("c3d-camp:keep@lower_herald_crate", out WorldObjectState? lowerCrateState)
                && lowerCrateState.ActiveConditions.Entries.Any(e => e.Condition.QualifiedId == "c3d-rules:burning");
            Assert.False(lowerCaught);

            // R11997-2: Authored initial finite condition on a 3D interactable expires once and never restarts
            // on subsequent clock steps or after save/reload.
            WorldInteractionState wiState = WorldInteractionDomain.StateOf(runner.State.Domains);
            string brazierKey = WorldInteractionState.Key("c3d-camp:keep", "finite_brazier");
            Assert.Contains(brazierKey, wiState.InitializedConditions);
            Assert.False(wiState.Conditions.TryGetValue(brazierKey, out ConditionSet? bConds) && bConds.Entries.Any(e => e.Condition.QualifiedId == "c3d-rules:short_burn"));
            runner.Execute("wait 0.1m", DeterministicRandom.Shared);
            Assert.False(wiState.Conditions.TryGetValue(brazierKey, out bConds) && bConds.Entries.Any(e => e.Condition.QualifiedId == "c3d-rules:short_burn"));

            // Save and reload with empty condition set: must stay extinguished across save/reload!
            string savedJson = SaveFile.ToJson(runner.State, set);
            List<ModuleDiagnostic> loadProblems = [];
            CampaignState? reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "brazier-reload.json", set, loadProblems);
            Assert.Empty(loadProblems);
            Assert.NotNull(reloadedState);
            CampaignRunner reloaded = new(rules, reloadedState!)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            reloaded.Execute("wait 0.1m", DeterministicRandom.Shared);
            WorldInteractionState reloadedWi = WorldInteractionDomain.StateOf(reloaded.State.Domains);
            Assert.Contains(brazierKey, reloadedWi.InitializedConditions);
            Assert.False(reloadedWi.Conditions.TryGetValue(brazierKey, out ConditionSet? rbConds) && rbConds.Entries.Any(e => e.Condition.QualifiedId == "c3d-rules:short_burn"));

            // R11997-8: Guarded interactable starting inactive (when = false) is NOT marked initialized while inactive;
            // once its guard flips true, it seeds its initial condition once, expires, and does not re-seed.
            string guardedKey = WorldInteractionState.Key("c3d-camp:keep", "guarded_brazier");
            Assert.DoesNotContain(guardedKey, reloadedWi.InitializedConditions);
            Assert.False(reloadedWi.Conditions.TryGetValue(guardedKey, out _));
            reloaded.State.Variables["brazier_ready"] = RustyTales.Kernel.Expressions.Value.Of(true);
            SystemicDomain.InitializeCurrentArea(reloaded);
            Assert.Contains(guardedKey, reloadedWi.InitializedConditions);
            Assert.True(reloadedWi.Conditions.TryGetValue(guardedKey, out ConditionSet? gConds) && gConds.Entries.Any(e => e.Condition.QualifiedId == "c3d-rules:short_burn"));
            reloaded.Execute("wait 0.1m", DeterministicRandom.Shared);
            Assert.False(reloadedWi.Conditions.TryGetValue(guardedKey, out gConds) && gConds.Entries.Any(e => e.Condition.QualifiedId == "c3d-rules:short_burn"));
            reloaded.Execute("wait 0.1m", DeterministicRandom.Shared);
            Assert.False(reloadedWi.Conditions.TryGetValue(guardedKey, out gConds) && gConds.Entries.Any(e => e.Condition.QualifiedId == "c3d-rules:short_burn"));
        });
    }

    [Fact]
    public void Continuous3D_MapDoor_DirectionalAndBareOpen_Enforces3DHeightAndReach()
    {
        using TempModules scratch = new();
        scratch.Manifest("md-rules", """
            { "format": 1, "id": "md-rules", "kind": "ruleset", "version": "0.1.0", "title": "MapDoor Rules", "requires": [], "provenance": "Test." }
            """);
        scratch.Write(Path.Combine("md-rules", "rules.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "class", "id": "delver", "name": "Delver", "levels": [{ "xp": 0, "hp": "10" }] }
            ]
            """);
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        scratch.Manifest("md-camp", """
            {
              "format": 1,
              "id": "md-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "MapDoor Camp",
              "requires": [
                { "id": "md-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine("md-camp", "world.json"), """
            [
              {
                "type": "area",
                "id": "hall",
                "name": "Map Door Hall",
                "clock": { "mode": "turn" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [3, 2, 10] },
                  "reticle": { "reach": 2.0, "scan_radius": 8.0 }
                },
                "map": [
                  "+--+--+",
                  "|  D  |",
                  "+--+--+"
                ],
                "entries": {
                  "start": { "at": [0, 0], "pos": [0.5, 0.5, 0.0], "facing": "east", "yaw": 90 }
                }
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Delver",
                "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
                "stats": { "str": 10 },
                "progression": { "levels": [{ "class": "md-rules:delver", "gain": 10 }] }
              },
              {
                "type": "campaign",
                "id": "md",
                "name": "MapDoor Test",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);
        Validate(scratch.Root, Path.Combine(scratch.Root, "md-rules"), Path.Combine(scratch.Root, "md-camp"));
        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "md-camp"), [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 3))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            runner.Begin(DeterministicRandom.Shared);
            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);

            // Flying high above [0, 0] at Z=5.0: door at Z=0..1.8 is out of reach (reach 2.0).
            // Both directional `open east` and bare `open` / `use` must refuse and keep the door closed!
            (pose.X, pose.Y, pose.Z, pose.Yaw, pose.Pitch) = (0.5, 0.5, 5.0, 90.0, 0.0);
            Assert.Contains(runner.Execute("open east", DeterministicRandom.Shared), f => f is RefusedFact);
            Assert.Empty(runner.State.OpenedDoors);
            runner.Execute("open", DeterministicRandom.Shared);
            Assert.Empty(runner.State.OpenedDoors);
            runner.Execute("use", DeterministicRandom.Shared);
            Assert.Empty(runner.State.OpenedDoors);

            // Descending to Z=0.0 in reach: `open east` opens the map door cleanly!
            (pose.X, pose.Y, pose.Z, pose.Yaw, pose.Pitch) = (0.5, 0.5, 0.0, 90.0, 0.0);
            IReadOnlyList<PlayFact> opened = runner.Execute("open east", DeterministicRandom.Shared);
            Assert.DoesNotContain(opened, f => f is RefusedFact);
            Assert.NotEmpty(runner.State.OpenedDoors);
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

    private static void WriteMultiLevelFixture(TempModules scratch, string clockMode, bool includeReviewCases = false)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        File.WriteAllBytes(Path.Combine(scratch.Root, "tiny-art", "dot.png"), TinyPng());
        scratch.Write(Path.Combine("tiny-art", "assets.json"), """
            [
              { "type": "asset", "id": "sprite", "media": "sheet", "file": "dot.png", "frame_size": [16, 16], "faces": "right", "height": 1.6 }
            ]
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
              { "type": "condition", "id": "short_burn", "name": "Short Burn", "after_ms": 1000 },
              {
                "type": "item",
                "id": "ember_charm",
                "name": "Ember Charm",
                "kind": "misc",
                "weight": 1,
                "cost": 1,
                "currency": "gold",
                "tags": ["wood"]
              },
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
                "type": "character",
                "id": "goblin",
                "name": "Goblin",
                "tags": ["ears"],
                "vitals": { "tracks": { "hp": "10" } },
                "combat": { "xp": 10 }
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
        string extraObjects = includeReviewCases
            ? """
                  ,
                  { "id": "tall_pillar", "name": "Tall Pillar", "kind": "prop", "at": [16, 2], "pos": [16.0, 2.0, 0.0], "radius": 0.45, "height": 3.0, "tags": ["wood"] },
                  { "id": "upper_herald_crate", "name": "Upper Herald Crate", "kind": "prop", "at": [8, 3], "pos": [8.0, 2.8, 3.5], "tags": ["wood"] },
                  { "id": "lower_herald_crate", "name": "Lower Herald Crate", "kind": "prop", "at": [8, 3], "pos": [8.0, 2.8, 0.0], "tags": ["wood"] }
              """
            : "";
        string extraInteractables = includeReviewCases
            ? """
                  ,
                  { "id": "finite_brazier", "name": "Finite Brazier", "kind": "fixture", "pos": [16.0, 6.0, 0.5], "conditions": ["c3d-rules:short_burn"] },
                  { "id": "guarded_brazier", "name": "Guarded Brazier", "kind": "fixture", "pos": [16.0, 7.0, 0.5], "when": "campaign.var.brazier_ready", "conditions": ["c3d-rules:short_burn"] }
              """
            : "";
        string extraActors = includeReviewCases
            ? """
                "characters": [
                  {
                    "id": "balcony_herald",
                    "name": "Balcony Herald",
                    "position": { "at": [8, 2], "pos": [8.0, 2.0, 3.5] },
                    "look": { "sprite": "tiny-art:sprite" },
                    "services": { "talk": "balcony_herald_talk" },
                    "belongings": { "pack": ["c3d-rules:ember_charm"] }
                  },
                  {
                    "id": "hall_herald",
                    "name": "Hall Herald",
                    "position": { "at": [8, 6], "pos": [8.0, 6.5, 0.0] },
                    "look": { "sprite": "tiny-art:sprite" },
                    "services": { "talk": "hall_herald_talk" }
                  }
                ],
              """
            : "";
        string tacticsBlock = clockMode == "turn"
            ? ""
            : """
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
                    "members": [{ "id": "m1", "character": "c3d-rules:goblin", "name": "Lower Goblin" }]
                  },
                  {
                    "id": "upper_goblin",
                    "body": "c3d-rules:foe_body",
                    "name": "Upper Goblin",
                    "at": [4, 2],
                    "pos": [4.5, 2.0, 3.5],
                    "members": [{ "id": "m1", "character": "c3d-rules:goblin", "name": "Upper Goblin" }]
                  },
                  {
                    "id": "shaft_near",
                    "body": "c3d-rules:foe_body",
                    "name": "Shaft Near",
                    "at": [15, 4],
                    "pos": [15.0, 4.0, 2.8],
                    "members": [{ "id": "m1", "character": "c3d-rules:goblin", "name": "Shaft Near" }]
                  },
                  {
                    "id": "shaft_far",
                    "body": "c3d-rules:foe_body",
                    "name": "Shaft Far",
                    "at": [15, 4],
                    "pos": [15.0, 4.0, 7.8],
                    "members": [{ "id": "m1", "character": "c3d-rules:goblin", "name": "Shaft Far" }]
                  },
                  {
                    "id": "behind_door_goblin",
                    "body": "c3d-rules:foe_body",
                    "name": "Behind Door Goblin",
                    "at": [7, 8],
                    "pos": [7.2, 8.5, 0.0],
                    "members": [{ "id": "m1", "character": "c3d-rules:goblin", "name": "Behind Door Goblin" }]
                  },
                  {
                    "id": "mover_goblin",
                    "body": "c3d-rules:foe_body",
                    "name": "Mover Goblin",
                    "at": [15, 10],
                    "pos": [15.0, 10.5, 0.0],
                    "members": [{ "id": "m1", "character": "c3d-rules:goblin", "name": "Mover Goblin" }]
                  }
                ]
              },
              """;
        string reticleReach = includeReviewCases ? "1.0" : "4.0";

        scratch.Write(Path.Combine("c3d-camp", "world.json"), $$"""
            [
              { "type": "variable", "id": "switch_pulled", "value_type": "boolean", "initial": false },
              { "type": "variable", "id": "brazier_ready", "value_type": "boolean", "initial": false },
              { "type": "event", "id": "sage_lower_talk", "kind": "text", "text": "Welcome to the lower hall." },
              { "type": "event", "id": "sage_upper_talk", "kind": "text", "text": "Greetings from the balcony." },
              { "type": "event", "id": "balcony_herald_talk", "kind": "text", "text": "Balcony herald speaks." },
              { "type": "event", "id": "hall_herald_talk", "kind": "text", "text": "Hall herald greets you." },
              {
                "type": "area",
                "id": "keep",
                "name": "Two-Tier Keep",
                "renderer": "place_mesh",
                "clock": { "mode": "{{clockMode}}" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [20, 12, 12] },
                  "reticle": { "reach": {{reticleReach}}, "scan_radius": 12.0 }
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
                  }{{extraObjects}}
                ],
                {{extraActors}}
                "interactables": [
                  { "id": "town_sage", "name": "Town Sage", "kind": "character", "pos": [2.2, 3.2, 0.9], "reach": 3.5, "event": "sage_lower_talk" },
                  { "id": "upper_sage", "name": "Upper Sage", "kind": "character", "pos": [2.2, 3.2, 4.4], "reach": 3.5, "event": "sage_upper_talk" }{{extraInteractables}}
                ],
                "entries": {
                  "start": { "at": [2, 2], "pos": [2.0, 2.0, 0.0], "facing": "east", "yaw": 90 }
                }
              },
              {{tacticsBlock}}
              {
                "type": "character",
                "id": "hero",
                "name": "Delver",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 12 },
                "progression": { "levels": [{ "class": "c3d-rules:delver", "gain": 20 }] }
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
                say("doorplace:" + d.place);
              }
            }, { costs_time: false });

            command("probe-pillar-nearby", () => {
              const found = world.nearby([16.0, 2.0, 3.5], 1.0, { kinds: ["object"] });
              for (const p of found) {
                say("pillar:" + p.id + ":" + p.distance);
              }
            }, { costs_time: false });

            command("ignite-herald-item", () => {
              op({ op: "deliver_stimulus", stimulus: "c3d-rules:fire", target: "pack:c3d-camp.keep.balcony_herald:0", amount: 2 });
            });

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
