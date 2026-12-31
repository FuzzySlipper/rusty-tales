using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Debugging;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;

namespace RustyTales.Tests;

/// <summary>
/// End-to-end verification for #13345 (continuous 3D <c>inspect</c> by object/interactable ID,
/// alias, and continuous float coordinates) and #13346 (surfacing active 3D <c>area.interactables</c>
/// in <c>tales.observe --section objects</c> and <c>summary</c> alongside <c>area.objects</c>).
/// </summary>
public sealed class ContinuousInspectAndObserveObjectsTests
{
    [Fact]
    public void Continuous3D_Inspect_AcceptsInteractableIdsAliasesAreaObjectsAndFloatCoordinates()
    {
        using TempModules scratch = new();
        WriteContinuousLabFixture(scratch);
        string campDir = Path.Combine(scratch.Root, "lab-camp");

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial, engine.Crowd),
            };
            runner.Begin(DeterministicRandom.Shared);

            // Seed runtime object state on an interactable (valve state) and an area.object.
            string valveKey = WorldInteractionState.Key("lab-camp:burn_lab", "lab_valve_switch");
            WorldObjectState valveState = new();
            valveState.Values["valve"] = "open";
            valveState.Lit = false;
            runner.State.Features.ObjectStates[valveKey] = valveState;

            string panKey = WorldInteractionState.Key("lab-camp:burn_lab", "grease_pan");
            WorldObjectState panState = new();
            panState.Values["temp"] = "high";
            panState.Lit = true;
            runner.State.Features.ObjectStates[panKey] = panState;

            long clockBefore = runner.State.Clock.PresentMs;
            long turnsBefore = runner.State.ElapsedTurns;

            // 1. Inspect by 3D interactable ID: reports description, tags, material, systemic conditions, state, distance & LOS.
            TextFact panInspect = Assert.Single(runner.Execute("inspect grease_pan", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("Grease Pan [grease_pan]", panInspect.Text, StringComparison.Ordinal);
            Assert.Contains("Sizzling cast-iron pan brimming with hot cooking oil.", panInspect.Text, StringComparison.Ordinal);
            Assert.Contains("tags:", panInspect.Text, StringComparison.Ordinal);
            Assert.Contains("flammable", panInspect.Text, StringComparison.Ordinal);
            Assert.Contains("material: iron", panInspect.Text, StringComparison.Ordinal);
            Assert.Contains("Burning [burning]", panInspect.Text, StringComparison.Ordinal);
            Assert.Contains("lit=true", panInspect.Text, StringComparison.Ordinal);
            Assert.Contains("temp=high", panInspect.Text, StringComparison.Ordinal);
            Assert.Contains("in sight", panInspect.Text, StringComparison.Ordinal);

            // 2. Inspect by authored interactable alias (`skillet`) and by ID of a `prompt: false` interactable (`lab_valve_switch`).
            TextFact aliasInspect = Assert.Single(runner.Execute("inspect skillet", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("Grease Pan [grease_pan]", aliasInspect.Text, StringComparison.Ordinal);

            TextFact valveInspect = Assert.Single(runner.Execute("inspect lab_valve_switch", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("Lab Valve Switch [lab_valve_switch]", valveInspect.Text, StringComparison.Ordinal);
            Assert.Contains("Main fuel shutoff valve mounted beside the hood.", valveInspect.Text, StringComparison.Ordinal);
            Assert.Contains("valve=open", valveInspect.Text, StringComparison.Ordinal);
            Assert.Contains("in sight", valveInspect.Text, StringComparison.Ordinal);

            // 3. Inspect an active area.objects entry by ID and alias in the continuous 3D area.
            TextFact objInspect = Assert.Single(runner.Execute("inspect hose_reel", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("Hose Reel [hose_reel]", objInspect.Text, StringComparison.Ordinal);
            Assert.Contains("Red wall-mounted water hose reel.", objInspect.Text, StringComparison.Ordinal);
            Assert.Contains("water_source", objInspect.Text, StringComparison.Ordinal);
            Assert.Contains("in sight", objInspect.Text, StringComparison.Ordinal);

            TextFact objAliasInspect = Assert.Single(runner.Execute("inspect nozzle", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("Hose Reel [hose_reel]", objAliasInspect.Text, StringComparison.Ordinal);

            // 4. Inspect an occluded interactable behind the dividing solid wall: reports distance + blocked from view, never leaks secret details.
            TextFact occludedInspect = Assert.Single(runner.Execute("inspect backroom_breaker", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("Backroom Breaker [backroom_breaker]", occludedInspect.Text, StringComparison.Ordinal);
            Assert.Contains("blocked from view", occludedInspect.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("High-voltage breaker hidden behind the concrete partition", occludedInspect.Text, StringComparison.Ordinal);

            // 5. Undiscovered perception secret is NOT revealed by inspect.
            RefusedFact secretInspect = Assert.Single(runner.Execute("inspect hidden_latch", DeterministicRandom.Shared).OfType<RefusedFact>());
            Assert.Contains("Nothing named 'hidden_latch' found", secretInspect.Reason, StringComparison.Ordinal);

            // 6. Inspect continuous 2D float coordinates (`inspect 7.5 3.5`) resolves the elevated grease pan at [7.5, 3.5, 0.9] cleanly.
            TextFact float2d = Assert.Single(runner.Execute("inspect 7.5 3.5", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("[7.50, 3.50,", float2d.Text, StringComparison.Ordinal);
            Assert.Contains("Grease Pan [grease_pan]", float2d.Text, StringComparison.Ordinal);
            Assert.Contains("in sight", float2d.Text, StringComparison.Ordinal);

            // 7. Inspect 3D float coordinates (`inspect 7.5 3.5 0.9`) and comma form (`inspect 7.5,3.5`).
            TextFact float3d = Assert.Single(runner.Execute("inspect 7.5 3.5 0.9", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("[7.50, 3.50, 0.90]", float3d.Text, StringComparison.Ordinal);
            Assert.Contains("Grease Pan [grease_pan]", float3d.Text, StringComparison.Ordinal);

            TextFact commaCoords = Assert.Single(runner.Execute("inspect 7.5,3.5", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("Grease Pan [grease_pan]", commaCoords.Text, StringComparison.Ordinal);

            // 8. Inspect continuous float point on:
            //    (a) a bounded override surface (`oil_slick` hazard zone over the `stone` floor),
            //    (b) a geometry-only floor surface (`stone` with no entry in `surfaces`),
            //    (c) an unbounded surface rule (`acid_grate` hazard) keyed solely by collision geometry box surface ID (R13345-2).
            TextFact surfaceInspect = Assert.Single(runner.Execute("inspect 5.5 6.5", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("surface: oil_slick (hazard)", surfaceInspect.Text, StringComparison.Ordinal);

            TextFact floorGeomInspect = Assert.Single(runner.Execute("inspect 3.0 5.0", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("surface: stone", floorGeomInspect.Text, StringComparison.Ordinal);

            TextFact boxGeomRuleInspect = Assert.Single(runner.Execute("inspect 8.5 7.5", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("surface: acid_grate (hazard)", boxGeomRuleInspect.Text, StringComparison.Ordinal);

            // 8b. Inspect a locked area.objects cabinet by ID and alias before and after systemic `set_lock` unlock/relock,
            //     verifying live override and authored initial lock state without affecting separate interactable unlock handling (R13345-1).
            TextFact cabinetLocked = Assert.Single(runner.Execute("inspect supply_cabinet", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("Supply Cabinet [supply_cabinet]", cabinetLocked.Text, StringComparison.Ordinal);
            Assert.Contains("state: locked", cabinetLocked.Text, StringComparison.Ordinal);

            TextFact aliasLocked = Assert.Single(runner.Execute("inspect locker", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("state: locked", aliasLocked.Text, StringComparison.Ordinal);

            // Inspecting never consumes turns or clock time.
            Assert.Equal(clockBefore, runner.State.Clock.PresentMs);
            Assert.Equal(turnsBefore, runner.State.ElapsedTurns);

            // Unlock via systemic `set_lock` interaction and re-inspect by ID and alias.
            IReadOnlyList<PlayFact> unlockFacts = runner.Execute("unlatch supply_cabinet", DeterministicRandom.Shared);
            Assert.DoesNotContain(unlockFacts, f => f is RefusedFact);
            long clockAfterUnlatch = runner.State.Clock.PresentMs;
            long turnsAfterUnlatch = runner.State.ElapsedTurns;

            TextFact cabinetUnlocked = Assert.Single(runner.Execute("inspect supply_cabinet", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("state: unlocked", cabinetUnlocked.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("state: locked", cabinetUnlocked.Text, StringComparison.Ordinal);

            TextFact aliasUnlocked = Assert.Single(runner.Execute("inspect locker", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("state: unlocked", aliasUnlocked.Text, StringComparison.Ordinal);

            // Separate interactable lock handling remains independent via WorldInteractionState.Unlocked.
            TextFact lockedChestBefore = Assert.Single(runner.Execute("inspect chem_chest", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("state: locked", lockedChestBefore.Text, StringComparison.Ordinal);
            WorldInteractionDomain.StateOf(runner.State.Domains).Unlocked.Add(WorldInteractionState.Key("lab-camp:burn_lab", "chem_chest"));
            TextFact lockedChestAfter = Assert.Single(runner.Execute("inspect chem_chest", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.DoesNotContain("state: locked", lockedChestAfter.Text, StringComparison.Ordinal);

            // 9. Inspect float point behind the solid wall reports blocked from view without leaking the backroom breaker.
            TextFact blockedPoint = Assert.Single(runner.Execute("inspect 14.5 3.5", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("blocked from view", blockedPoint.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("Backroom Breaker", blockedPoint.Text, StringComparison.Ordinal);

            // 10. Out-of-bounds float coordinates produce a clean RefusedFact.
            RefusedFact oob = Assert.Single(runner.Execute("inspect 99.5 99.5", DeterministicRandom.Shared).OfType<RefusedFact>());
            Assert.Contains("outside", oob.Reason, StringComparison.Ordinal);

            // 11. `inspect here`, directional `inspect east`, bare `inspect`, and unknown ID refusal.
            TextFact hereInspect = Assert.Single(runner.Execute("inspect here", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("party", hereInspect.Text, StringComparison.Ordinal);

            TextFact eastInspect = Assert.Single(runner.Execute("inspect east", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("in sight", eastInspect.Text, StringComparison.Ordinal);

            TextFact bareInspect = Assert.Single(runner.Execute("inspect", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.False(string.IsNullOrWhiteSpace(bareInspect.Text));

            RefusedFact unknownInspect = Assert.Single(runner.Execute("inspect nonexistent_gizmo", DeterministicRandom.Shared).OfType<RefusedFact>());
            Assert.Contains("Usage: inspect", unknownInspect.Reason, StringComparison.Ordinal);

            Assert.Equal(clockAfterUnlatch, runner.State.Clock.PresentMs);
            Assert.Equal(turnsAfterUnlatch, runner.State.ElapsedTurns);
        });
    }

    [Fact]
    public void TalesObserve_ObjectsSection_SurfacesActive3DInteractablesAndTracksLiveUpdates()
    {
        using TempModules scratch = new();
        WriteContinuousLabFixture(scratch);
        string rulesDir = Path.Combine(scratch.Root, "lab-rules");
        string artDir = Path.Combine(scratch.Root, "lab-art");
        string campDir = Path.Combine(scratch.Root, "lab-camp");
        List<string> containers = new[] { rulesDir, artDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("lab-camp", "42").Succeeded);

            // 1. `tales.observe objects` returns both active 3D interactables (source: "interactable") and area.objects (source: "object").
            DebugCommandResult obsRes = debug.Observe("objects");
            Assert.True(obsRes.Succeeded, obsRes.Message);
            JsonObject obs = JsonNode.Parse(obsRes.Message)!.AsObject();
            JsonArray objects = obs["objects"]!.AsArray();

            JsonObject pan = Assert.Single(objects.Select(n => n!.AsObject()), o => o["id"]!.GetValue<string>() == "grease_pan");
            Assert.Equal("interactable", pan["source"]!.GetValue<string>());
            Assert.Equal("Grease Pan", pan["name"]!.GetValue<string>());
            Assert.Equal("fixture", pan["kind"]!.GetValue<string>());
            Assert.Equal("Smother Grease Pan", pan["label"]!.GetValue<string>());
            Assert.Equal("interactable:lab-camp:burn_lab@grease_pan", pan["place"]!.GetValue<string>());
            JsonArray panPos = pan["pos"]!.AsArray();
            Assert.Equal(3, panPos.Count);
            Assert.Equal(7.5, panPos[0]!.GetValue<double>(), 2);
            Assert.Equal(3.5, panPos[1]!.GetValue<double>(), 2);
            Assert.Equal(0.9, panPos[2]!.GetValue<double>(), 2);
            Assert.True(pan["in_sight"]!.GetValue<bool>());
            Assert.Equal(3.5, pan["reach"]!.GetValue<double>(), 2);
            Assert.False(pan["in_reach"]!.GetValue<bool>()); // party starts at [2.5, 3.5, 0], pan is ~5u away
            double initialPanDist = pan["distance"]!.GetValue<double>();
            Assert.True(initialPanDist > 4.0);
            Assert.Contains("flammable", pan["tags"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.Contains("iron", pan["tags"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.Equal("iron", pan["material"]!.GetValue<string>());
            JsonArray panConds = pan["conditions"]!.AsArray();
            Assert.Contains(panConds.Select(n => n!.AsObject()), c => c["id"]!.GetValue<string>() == "lab-rules:burning");

            // `prompt: false` fixture and uncollected `auto_collect: true` pickup are both surfaced.
            JsonObject valve = Assert.Single(objects.Select(n => n!.AsObject()), o => o["id"]!.GetValue<string>() == "lab_valve_switch");
            Assert.Equal("interactable", valve["source"]!.GetValue<string>());
            Assert.False(valve["prompt"]!.GetValue<bool>());
            Assert.True(valve["in_sight"]!.GetValue<bool>());

            JsonObject canister = Assert.Single(objects.Select(n => n!.AsObject()), o => o["id"]!.GetValue<string>() == "foam_canister");
            Assert.Equal("interactable", canister["source"]!.GetValue<string>());
            Assert.True(canister["auto_collect"]!.GetValue<bool>());

            // Occluded backroom breaker is reported with in_sight: false and adjacent: false.
            JsonObject breaker = Assert.Single(objects.Select(n => n!.AsObject()), o => o["id"]!.GetValue<string>() == "backroom_breaker");
            Assert.Equal("interactable", breaker["source"]!.GetValue<string>());
            Assert.False(breaker["in_sight"]!.GetValue<bool>());
            Assert.False(breaker["adjacent"]!.GetValue<bool>());

            // Active area.objects entry is surfaced alongside interactables with source: "object" and 3D pos/in_sight.
            JsonObject reel = Assert.Single(objects.Select(n => n!.AsObject()), o => o["id"]!.GetValue<string>() == "hose_reel");
            Assert.Equal("object", reel["source"]!.GetValue<string>());
            Assert.True(reel["in_sight"]!.GetValue<bool>());
            Assert.Equal(3, reel["pos"]!.AsArray().Count);

            // Undiscovered perception secret and `when: false` gated interactable are excluded.
            Assert.DoesNotContain(objects.Select(n => n!.AsObject()), o => o["id"]!.GetValue<string>() == "hidden_latch");
            Assert.DoesNotContain(objects.Select(n => n!.AsObject()), o => o["id"]!.GetValue<string>() == "emergency_beacon");

            // `tales.observe summary` also includes the 3D interactables under `objects`.
            DebugCommandResult summaryRes = debug.Observe("summary");
            Assert.True(summaryRes.Succeeded, summaryRes.Message);
            JsonArray summaryObjects = JsonNode.Parse(summaryRes.Message)!["objects"]!.AsArray();
            Assert.Contains(summaryObjects.Select(n => n!.AsObject()), o => o["id"]!.GetValue<string>() == "grease_pan" && o["source"]!.GetValue<string>() == "interactable");

            // 2. Live pose cache invalidation: move closer to grease_pan -> distance drops and in_reach flips true.
            Assert.True(debug.Play("goto 6.0 3.5").Succeeded);
            JsonArray afterMoveObjects = JsonNode.Parse(debug.Observe("objects").Message)!["objects"]!.AsArray();
            JsonObject panMoved = Assert.Single(afterMoveObjects.Select(n => n!.AsObject()), o => o["id"]!.GetValue<string>() == "grease_pan");
            Assert.True(panMoved["distance"]!.GetValue<double>() < initialPanDist - 2.0);
            Assert.True(panMoved["in_reach"]!.GetValue<bool>());
            Assert.True(panMoved["adjacent"]!.GetValue<bool>());

            // 3. Live state & condition invalidation: mutate interactable state + extinguish condition + flip `when` guard.
            CampaignRunner runner = session.Runner!;
            string valveKey = WorldInteractionState.Key("lab-camp:burn_lab", "lab_valve_switch");
            WorldObjectState vs = new();
            vs.Values["valve"] = "closed";
            runner.State.Features.ObjectStates[valveKey] = vs;

            WorldInteractionState wi = WorldInteractionDomain.StateOf(runner.State.Domains);
            wi.Conditions.Remove(WorldInteractionState.Key("lab-camp:burn_lab", "grease_pan"));

            runner.State.Variables["alarm_on"] = RustyTales.Kernel.Expressions.Value.Of(true);

            JsonArray afterMutateObjects = JsonNode.Parse(debug.Observe("objects").Message)!["objects"]!.AsArray();
            JsonObject updatedPan = Assert.Single(afterMutateObjects.Select(n => n!.AsObject()), o => o["id"]!.GetValue<string>() == "grease_pan");
            Assert.Empty(updatedPan["conditions"]!.AsArray());
            JsonObject updatedValve = Assert.Single(afterMutateObjects.Select(n => n!.AsObject()), o => o["id"]!.GetValue<string>() == "lab_valve_switch");
            Assert.Equal("closed", updatedValve["state"]!["valve"]!.GetValue<string>());
            Assert.Contains(afterMutateObjects.Select(n => n!.AsObject()), o => o["id"]!.GetValue<string>() == "emergency_beacon");
        });
    }

    [Fact]
    public void ClassicGridArea_InspectAndObserveObjects_PreserveGridSemanticsAndSupportObjectIds()
    {
        using TempModules scratch = new();
        WriteClassicGridFixture(scratch);
        string rulesDir = Path.Combine(scratch.Root, "grid-rules");
        string artDir = Path.Combine(scratch.Root, "grid-art");
        string campDir = Path.Combine(scratch.Root, "grid-camp");
        List<string> containers = new[] { rulesDir, artDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("grid-camp", "7").Succeeded);

            // Grid inspect works for coordinates, directions, and visible area.objects IDs/aliases,
            // while an unrecognized non-object token still reports Usage: inspect.
            TextFact cellInspect = Assert.Single(session.Runner!.Execute("inspect 1 0", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("[1, 0]", cellInspect.Text, StringComparison.Ordinal);

            TextFact brazierInspect = Assert.Single(session.Runner!.Execute("inspect iron_brazier", DeterministicRandom.Shared).OfType<TextFact>());
            Assert.Contains("Iron Brazier [iron_brazier]", brazierInspect.Text, StringComparison.Ordinal);
            Assert.Contains("glowing coals", brazierInspect.Text, StringComparison.Ordinal);

            RefusedFact badInspect = Assert.Single(session.Runner!.Execute("inspect sideways", DeterministicRandom.Shared).OfType<RefusedFact>());
            Assert.Contains("Usage: inspect", badInspect.Reason, StringComparison.Ordinal);

            // Observe objects preserves grid fields and stamps source: "object".
            JsonArray objs = JsonNode.Parse(debug.Observe("objects").Message)!["objects"]!.AsArray();
            JsonObject brazier = Assert.Single(objs.Select(n => n!.AsObject()), o => o["id"]!.GetValue<string>() == "iron_brazier");
            Assert.Equal("object", brazier["source"]!.GetValue<string>());
            Assert.Equal(1, brazier["x"]!.GetValue<int>());
            Assert.Equal(0, brazier["y"]!.GetValue<int>());
            Assert.True(brazier["adjacent"]!.GetValue<bool>());
        });
    }

    private static void WriteContinuousLabFixture(TempModules scratch)
    {
        scratch.Manifest("lab-art", """
            {
              "format": 1,
              "id": "lab-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Lab Art",
              "requires": [],
              "provenance": "Test fixture."
            }
            """);
        scratch.Manifest("lab-rules", """
            {
              "format": 1,
              "id": "lab-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Lab Rules",
              "requires": [],
              "provenance": "Test fixture."
            }
            """);
        scratch.Write(Path.Combine("lab-rules", "rules.json"), """
            [
              { "type": "attribute", "id": "vigour", "name": "Vigour", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Health", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "cr", "name": "Credits" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "responder", "name": "Responder", "levels": [ { "xp": 0, "hp": "20" } ] },
              {
                "type": "character",
                "id": "chief",
                "name": "Chief",
                "race": "human",
                "stats": { "vigour": 10 },
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "progression": { "levels": [ { "class": "responder", "gain": 20 } ] }
              },
              {
                "type": "action",
                "id": "spray",
                "name": "Spray",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": [ { "op": "damage", "track": "hp", "amount": "2" } ]
              },
              {
                "type": "combat",
                "id": "rules",
                "name": "Incident",
                "round_seconds": 6,
                "budget": [ { "id": "act", "per_turn": 1 } ],
                "track": "hp",
                "initiative": "1d6",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "defeated": "self.hp <= 0",
                "dead": "self.hp <= 0",
                "actions": [ { "action": "spray" } ]
              },
              { "type": "variable", "id": "alarm_on", "value_type": "boolean", "initial": "false" },
              { "type": "condition", "id": "burning", "name": "Burning", "slot": "fire", "tags": ["fire", "hot"] },
              { "type": "condition", "id": "pressurized", "name": "Pressurized", "slot": "pressure" },
              {
                "type": "interaction",
                "id": "unlatch_cabinet",
                "verb": "unlatch",
                "target": { "tags": ["cabinet"], "reach": 4.0 },
                "text": "You release the cabinet latch.",
                "operations": [
                  { "op": "set_lock", "to": "target", "locked": false }
                ]
              }
            ]
            """);

        scratch.Manifest("lab-camp", """
            {
              "format": 1,
              "id": "lab-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Burn Lab Test",
              "requires": [
                { "id": "lab-rules", "version": ">=0.1.0" },
                { "id": "lab-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test fixture."
            }
            """);
        scratch.Write(Path.Combine("lab-camp", "camp.json"), """
            [
              {
                "type": "campaign",
                "id": "main",
                "name": "Burn Lab",
                "start": { "area": "burn_lab", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["lab-rules:chief"]
              },
              {
                "type": "area",
                "id": "burn_lab",
                "name": "Burn Lab",
                "fog_of_war": "none",
                "continuous": {
                  "bounds": { "min": [0, 0, -1], "max": [20, 10, 6] },
                  "reticle": { "reach": 3.5, "cone_angle": 45, "elevation_tolerance": 50, "scan_radius": 12 },
                  "geometry": {
                    "floor_z": 0,
                    "floor_surface": "stone",
                    "boxes": [
                      { "min": [11.0, 0.0, 0.0], "max": [12.0, 10.0, 4.0] },
                      { "min": [7.5, 6.5, 0.0], "max": [9.5, 8.5, 0.25], "surface": "acid_grate" }
                    ]
                  },
                  "surfaces": [
                    {
                      "id": "oil_slick",
                      "kind": "hazard",
                      "speed_scale": 0.7,
                      "min": [4.5, 5.5, -0.5],
                      "max": [6.5, 7.5, 1.0]
                    },
                    {
                      "id": "acid_grate",
                      "kind": "hazard",
                      "speed_scale": 0.6
                    }
                  ]
                },
                "entries": {
                  "start": { "at": [2, 3], "facing": "east", "pos": [2.5, 3.5, 0.0], "yaw": 90 }
                },
                "objects": [
                  {
                    "id": "hose_reel",
                    "name": "Hose Reel",
                    "aliases": ["nozzle", "reel"],
                    "at": [4, 2],
                    "tags": ["water_source", "equipment"],
                    "description": "Red wall-mounted water hose reel.",
                    "verbs": [
                      { "verb": "pull", "label": "Unreel Hose", "text": "You pull a length of hose free." }
                    ]
                  },
                  {
                    "id": "supply_cabinet",
                    "name": "Supply Cabinet",
                    "aliases": ["locker"],
                    "at": [3, 3],
                    "locked": true,
                    "tags": ["cabinet", "metal"],
                    "description": "Steel foam-supply cabinet."
                  }
                ],
                "interactables": [
                  {
                    "id": "chem_chest",
                    "name": "Hazmat Chest",
                    "kind": "chest",
                    "pos": [4.5, 3.5, 0.5],
                    "locked": true,
                    "description": "Padlocked hazmat gear chest.",
                    "tags": ["metal"]
                  },
                  {
                    "id": "grease_pan",
                    "name": "Grease Pan",
                    "aliases": ["skillet", "pan"],
                    "kind": "fixture",
                    "pos": [7.5, 3.5, 0.9],
                    "radius": 0.45,
                    "label": "Smother Grease Pan",
                    "description": "Sizzling cast-iron pan brimming with hot cooking oil.",
                    "material": "iron",
                    "tags": ["flammable", "grease"],
                    "conditions": ["lab-rules:burning"]
                  },
                  {
                    "id": "lab_valve_switch",
                    "name": "Lab Valve Switch",
                    "kind": "lever",
                    "pos": [6.5, 1.5, 1.2],
                    "radius": 0.35,
                    "prompt": false,
                    "label": "Shut Gas Valve",
                    "description": "Main fuel shutoff valve mounted beside the hood.",
                    "tags": ["valve", "gas"],
                    "conditions": ["lab-rules:pressurized"]
                  },
                  {
                    "id": "foam_canister",
                    "name": "Foam Canister",
                    "kind": "pickup",
                    "pos": [4.0, 4.5, 0.3],
                    "auto_collect": true,
                    "collect_radius": 1.0,
                    "description": "Class-K foam extinguisher canister.",
                    "tags": ["foam"]
                  },
                  {
                    "id": "backroom_breaker",
                    "name": "Backroom Breaker",
                    "kind": "fixture",
                    "pos": [14.5, 3.5, 1.2],
                    "description": "High-voltage breaker hidden behind the concrete partition.",
                    "tags": ["electrical"]
                  },
                  {
                    "id": "hidden_latch",
                    "name": "Hidden Latch",
                    "kind": "secret",
                    "pos": [3.5, 3.5, 1.0],
                    "description": "Concealed maintenance hatch latch.",
                    "perception": { "min_stat": "vigour", "threshold": 99, "search_range": 4.0 }
                  },
                  {
                    "id": "emergency_beacon",
                    "name": "Emergency Beacon",
                    "kind": "fixture",
                    "pos": [5.0, 3.5, 1.5],
                    "when": "campaign.var.alarm_on",
                    "description": "Flashing evacuation strobe.",
                    "tags": ["alarm"]
                  }
                ]
              }
            ]
            """);
    }

    private static void WriteClassicGridFixture(TempModules scratch)
    {
        scratch.Manifest("grid-art", """
            {
              "format": 1,
              "id": "grid-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Grid Art",
              "requires": [],
              "provenance": "Test fixture."
            }
            """);
        scratch.Manifest("grid-rules", """
            {
              "format": 1,
              "id": "grid-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Grid Rules",
              "requires": [],
              "provenance": "Test fixture."
            }
            """);
        scratch.Write(Path.Combine("grid-rules", "rules.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "delver_cls", "name": "Delver", "levels": [ { "xp": 0, "hp": "10" } ] },
              {
                "type": "character",
                "id": "delver",
                "name": "Delver",
                "race": "human",
                "stats": { "str": 12 },
                "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
                "progression": { "levels": [ { "class": "delver_cls", "gain": 10 } ] }
              },
              {
                "type": "action",
                "id": "strike",
                "name": "Strike",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": [ { "op": "damage", "track": "hp", "amount": "2" } ]
              },
              {
                "type": "combat",
                "id": "rules",
                "name": "Fight",
                "round_seconds": 6,
                "budget": [ { "id": "act", "per_turn": 1 } ],
                "track": "hp",
                "initiative": "1d6",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "defeated": "self.hp <= 0",
                "dead": "self.hp <= 0",
                "actions": [ { "action": "strike" } ]
              }
            ]
            """);

        scratch.Manifest("grid-camp", """
            {
              "format": 1,
              "id": "grid-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Crypt Grid Test",
              "requires": [
                { "id": "grid-rules", "version": ">=0.1.0" },
                { "id": "grid-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test fixture."
            }
            """);
        scratch.Write(Path.Combine("grid-camp", "camp.json"), """
            [
              {
                "type": "campaign",
                "id": "main",
                "name": "Crypt Grid",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["grid-rules:delver"]
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Stone Hall",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": {
                  "start": { "at": [0, 0], "facing": "east" }
                },
                "objects": [
                  {
                    "id": "iron_brazier",
                    "name": "Iron Brazier",
                    "at": [1, 0],
                    "tags": ["fire_source"],
                    "description": "A heavy iron tripod filled with glowing coals.",
                    "verbs": [
                      { "verb": "look", "label": "Inspect Brazier", "text": "Glowing coals crackle inside." }
                    ]
                  }
                ]
              }
            ]
            """);
    }
}
