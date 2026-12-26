using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Regression tests for #12774: single-cast continuous LOS, per-step party sight caching across
/// repeated <c>tactics()</c> queries, <c>pos</c> on <c>tactics.member_damaged</c>/<c>member_down</c>,
/// deferred collision navigation rebuilds, and zero-DeepClone <see cref="SessionProjection.BuildUiValue"/>.
/// </summary>
public sealed class PerformanceSpikeTests
{
    private sealed class CountingSpatialBackend(ISpatialBackend inner) : ISpatialBackend
    {
        public int CastSegmentCalls { get; private set; }
        public int BuildNavigationCalls { get; private set; }
        public int DeferredNavigationCalls { get; private set; }
        public ISpatialSession? LastSession { get; private set; }

        public void ResetCounts()
        {
            CastSegmentCalls = 0;
            BuildNavigationCalls = 0;
            DeferredNavigationCalls = 0;
        }

        public ISpatialSession OpenSession(SpatialSessionOptions options)
        {
            CountingSession session = new(inner.OpenSession(options), this);
            LastSession = session;
            return session;
        }

        private sealed class CountingSession(ISpatialSession inner, CountingSpatialBackend owner) : ISpatialSession
        {
            public void ReplaceCollision(SpatialCollisionMesh mesh) => inner.ReplaceCollision(mesh);

            public void ApplyCollisionResidency(SpatialCollisionResidency update) => inner.ApplyCollisionResidency(update);

            public SpatialStepResult ProposeCharacterStep(
                SpatialVec3 bodyCenter,
                SpatialContinuation continuation,
                SpatialStepCommand command,
                SpatialSessionOptions options) =>
                inner.ProposeCharacterStep(bodyCenter, continuation, command, options);

            public SpatialSegmentHit CastSegment(SpatialVec3 from, SpatialVec3 to)
            {
                owner.CastSegmentCalls++;
                return inner.CastSegment(from, to);
            }

            public IReadOnlyList<SpatialPartContact> SweepCapsule(SpatialVec3 from, SpatialVec3 to, double radius, double height) =>
                inner.SweepCapsule(from, to, radius, height);

            public bool BuildNavigation(SpatialNavConfig config, SpatialSessionOptions bodyOptions)
            {
                owner.BuildNavigationCalls++;
                if (config.Deferred)
                {
                    owner.DeferredNavigationCalls++;
                }

                return inner.BuildNavigation(config, bodyOptions);
            }

            public bool IsNavigationPending => inner.IsNavigationPending;

            public bool HasInstalledNavigation => inner.HasInstalledNavigation;

            public SpatialNavStep EvaluateNavigationStep(SpatialVec3 fromGround, SpatialVec3 toGround, double steeringStep = 1.0, uint steeringBudget = 256) =>
                inner.EvaluateNavigationStep(fromGround, toGround, steeringStep, steeringBudget);

            public void Dispose() => inner.Dispose();
        }
    }

    private static (string RulesDir, string ArtDir, string CampDir) WriteContinuousTacticsFixture(
        TempModules scratch,
        int enemyCount = 10,
        bool enemyChases = false,
        string? extraScript = null)
    {
        string rulesDir = Rules.WriteSmallRuleset(scratch);
        scratch.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }""");
        scratch.Write("rules/tactics_defs.json", """
            [
              { "type": "body", "id": "hero_body", "name": "Hero", "faction": "party", "step_ms": 250, "move_speed": 4.0, "radius": 0.35, "height": 1.6 },
              { "type": "body", "id": "foe_body", "name": "Drone", "faction": "enemy", "step_ms": 400, "move_speed": 2.5, "radius": 0.35, "height": 1.6 },
              {
                "type": "tactical_behavior",
                "id": "chaser",
                "name": "Chaser",
                "think_ms": 50,
                "sight": 12,
                "view": "around",
                "start": "chase",
                "states": { "chase": { "do": "chase" } }
              },
              { "type": "character", "id": "hero", "name": "Hero", "stats": { "str": 10 }, "vitals": { "tracks": { "hit_points": { "current": 100, "max": 100 } } } },
              { "type": "character", "id": "foe", "name": "Drone", "stats": { "str": 10 }, "vitals": { "tracks": { "hit_points": { "current": 30, "max": 30 } } } }
            ]
            """);

        string artDir = scratch.Module("perf-art", "assets");

        List<string> bodies = ["""{ "id": "party", "body": "rules:hero_body", "party": true }"""];
        string behaviorPart = enemyChases ? """, "behavior": "rules:chaser" """ : "";
        for (int i = 0; i < enemyCount; i++)
        {
            double x = (i % 2 == 0) ? 7.5 : (enemyChases ? 4.0 : 2.5);
            double y = (enemyChases && i % 2 == 1) ? 4.0 : (1.5 + ((i / 2) * 1.2));
            bodies.Add($$"""{ "id": "foe_{{i}}", "body": "rules:foe_body", "pos": [{{x:F1}}, {{y:F1}}, 0]{{behaviorPart}}, "members": [{ "character": "rules:foe" }] }""");
        }

        string campDir = scratch.Module(
            "perf-camp",
            "campaign",
            requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("perf-art", "*")}");
        if (extraScript is not null)
        {
            scratch.Write("perf-camp/module.json", """
                {
                  "format": 1,
                  "id": "perf-camp",
                  "version": "1.0.0",
                  "kind": "campaign",
                  "title": "Perf Camp",
                  "provenance": "Test.",
                  "requires": [
                    { "id": "rules", "version": "*" },
                    { "id": "perf-art", "version": "*" }
                  ],
                  "scripts": {
                    "files": ["scripts/perf.ts"],
                    "state": {
                      "damaged_calls": 0,
                      "last_dmg_x": -1,
                      "last_down_x": -1,
                      "tactics_calls": 0
                    }
                  }
                }
                """);
            scratch.Write("perf-camp/scripts/out/perf.js", extraScript);
        }

        scratch.Write("perf-camp/campaign.json", $$"""
            [
              {
                "type": "event",
                "id": "chip_foe",
                "kind": "blast",
                "origin": [2.5, 1.5, 0.8],
                "radius": 0.6,
                "damage": "3",
                "falloff": "none",
                "sight": false
              },
              {
                "type": "event",
                "id": "kill_foe",
                "kind": "blast",
                "origin": [2.5, 1.5, 0.8],
                "radius": 0.6,
                "damage": "30",
                "falloff": "none",
                "sight": false
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "view": "first_person",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [10, 10, 3] },
                  "eye_height": 1.45,
                  "body_radius": 0.35,
                  "walk_speed": 4.0
                },
                "lights": [
                  { "id": "l1", "pos": [2.5, 2.5, 2.5], "color": "#ffffff", "intensity": 2.0, "range": 8.0 },
                  { "id": "l2", "pos": [7.5, 2.5, 2.5], "color": "#ffddaa", "intensity": 2.0, "range": 8.0 },
                  { "id": "l3", "pos": [2.5, 7.5, 2.5], "color": "#aaddff", "intensity": 2.0, "range": 8.0 }
                ],
                "map": [
                  "+--+--+--+--+--+--+--+--+--+--+",
                  "|              |              |",
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|              |              |",
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|              |              |",
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|              |              |",
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|              |              |",
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|              |              |",
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|              |              |",
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|              |              |",
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|              |              |",
                  "+  +  +  +  +  +  +  +  +  +  +",
                  "|                             |",
                  "+--+--+--+--+--+--+--+--+--+--+"
                ],
                "entries": { "start": { "at": [1, 1], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "hall_tactics",
                "area": "hall",
                "bodies": [{{string.Join(", ", bodies)}}]
              },
              {
                "type": "campaign",
                "id": "perf_camp",
                "name": "Perf Camp",
                "party": { "min": 1, "max": 4 },
                "start": { "area": "hall", "entry": "start" },
                "starting_party": ["rules:hero"]
              }
            ]
            """);

        return (rulesDir, artDir, campDir);
    }

    [Fact]
    public void SingleCastSightAndPerStepPartySightCacheAvoidRedundantRaycasts()
    {
        using TempModules scratch = new();
        (_, _, string campDir) = WriteContinuousTacticsFixture(
            scratch,
            enemyCount: 10,
            extraScript: """
                command("probe-tactics", function (_words, state) {
                  for (var i = 0; i < 8; i++) {
                    var t = tactics();
                    if (!t || t.bodies.length < 11) return "missing bodies";
                  }
                  set("tactics_calls", state.tactics_calls + 8);
                  return undefined;
                }, { costs_time: false });
                """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CountingSpatialBackend counter = new(new EngineSpatialBackend(engine.Spatial));
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1))
            {
                SpatialBackend = counter,
            };
            runner.Begin(DeterministicRandom.Shared);

            // 1. A wall-blocked continuous sight check performs exactly ONE CastSegment (not two).
            counter.ResetCounts();
            IReadOnlyList<PlayFact> sightFacts = runner.Execute("sight party foe_0", DeterministicRandom.Shared);
            SightFact sight = Assert.IsType<SightFact>(Assert.Single(sightFacts, f => f is SightFact));
            Assert.False(sight.Seen);
            Assert.Equal("wall", sight.BlockedBy);
            Assert.Equal(1, counter.CastSegmentCalls);

            // 2. Calling tactics() 8 times in the same simulation step only raycasts each of the 10 foes ONCE.
            counter.ResetCounts();
            runner.Execute("probe-tactics", DeterministicRandom.Shared);
            Assert.Equal(10, counter.CastSegmentCalls);

            runner.DisposeSpatial();
        });
    }

    [Fact]
    public void MemberDamagedAndMemberDownEventsIncludeWorldPosition()
    {
        using TempModules scratch = new();
        (_, _, string campDir) = WriteContinuousTacticsFixture(
            scratch,
            enemyCount: 2,
            extraScript: """
                on("tactics.member_damaged", function (ev, state) {
                  set("damaged_calls", state.damaged_calls + 1);
                  set("last_dmg_x", ev.pos ? ev.pos.x : -99);
                });
                on("tactics.member_down", function (ev, _state) {
                  set("last_down_x", ev.pos ? ev.pos.x : -99);
                });
                command("hurt-foe", function () { op({ op: "run_event", event: "perf-camp:chip_foe" }); });
                command("kill-foe", function () { op({ op: "run_event", event: "perf-camp:kill_foe" }); });
                """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            runner.Begin(DeterministicRandom.Shared);

            IReadOnlyList<PlayFact> hurtFacts = runner.Execute("hurt-foe", DeterministicRandom.Shared);
            Assert.DoesNotContain(hurtFacts, f => f is RefusedFact);
            IReadOnlyList<PlayFact> killFacts = runner.Execute("kill-foe", DeterministicRandom.Shared);
            Assert.DoesNotContain(killFacts, f => f is RefusedFact);

            var scriptState = runner.State.Domains.Find(RustyTales.Sdk.Scripts.ScriptsSection.Instance)!.Modules["perf-camp"].Fields;
            Assert.Equal(1, scriptState["damaged_calls"].GetInt32());
            Assert.Equal(2.5, scriptState["last_dmg_x"].GetDouble(), 3);
            Assert.Equal(2.5, scriptState["last_down_x"].GetDouble(), 3);
            runner.DisposeSpatial();
        });
    }

    [Fact]
    public void BuildUiValueMatchesToUiValueOfBuildAndAvoidsDeepCloneAllocations()
    {
        using TempModules scratch = new();
        (string rulesDir, string artDir, string campDir) = WriteContinuousTacticsFixture(scratch, enemyCount: 10);

        List<string> containers =
        [
            EngineContentTests.Pack(rulesDir, scratch),
            EngineContentTests.Pack(artDir, scratch),
            EngineContentTests.Pack(campDir, scratch),
        ];

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            Assert.True(new TalesDebugModule(session, engine, () => { }).Start("perf-camp", "1").Succeeded);

            // Warm caches with one Build and one BuildUiValue.
            _ = SessionProjection.Build(session, options: ProjectionOptions.ForUi);
            _ = SessionProjection.BuildUiValue(session, options: ProjectionOptions.ForUi);

            JsonObject expectedJson = SessionProjection.Build(session, options: ProjectionOptions.ForUi);
            UiValue expectedUi = SessionProjection.ToUiValue(expectedJson);
            UiValue directUi = SessionProjection.BuildUiValue(session, options: ProjectionOptions.ForUi);

            Assert.Equal(expectedUi.Root, directUi.Root);
            Assert.Equal(expectedUi.Nodes.Length, directUi.Nodes.Length);
            Assert.Equal(expectedUi.Edges.Length, directUi.Edges.Length);
            Assert.Equal(expectedUi.Utf8.Span.ToArray(), directUi.Utf8.Span.ToArray());

            // Measure cached publish allocations: direct BuildUiValue avoids all cached DeepClone() work.
            long beforeLegacy = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10; i++)
            {
                _ = SessionProjection.ToUiValue(SessionProjection.Build(session, options: ProjectionOptions.ForUi));
            }

            long legacyBytes = GC.GetAllocatedBytesForCurrentThread() - beforeLegacy;

            long beforeDirect = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10; i++)
            {
                _ = SessionProjection.BuildUiValue(session, options: ProjectionOptions.ForUi);
            }

            long directBytes = GC.GetAllocatedBytesForCurrentThread() - beforeDirect;

            Assert.True(
                directBytes < legacyBytes,
                $"Expected BuildUiValue ({directBytes / 10} B/call) to allocate less than Build+ToUiValue ({legacyBytes / 10} B/call).");
        });
    }

    [Fact]
    public void DeferredNavigationDoesNotBlockUpdateAndInstallsAcrossHostCalls()
    {
        using TempModules scratch = new();
        (_, _, string campDir) = WriteContinuousTacticsFixture(scratch, enemyCount: 2, enemyChases: true);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));

        using EngineTestHost host = EngineTestHost.Create();
        CountingSpatialBackend? counter = null;
        CampaignRunner? runner = null;

        // First Engine call: enemy chases party, triggering a deferred navigation build.
        host.Call(engine =>
        {
            counter = new CountingSpatialBackend(new EngineSpatialBackend(engine.Spatial));
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            runner = new CampaignRunner(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1))
            {
                SpatialBackend = counter,
                DeferNavigation = true,
            };
            runner.Begin(DeterministicRandom.Shared);

            runner.Advance(100, DeterministicRandom.Shared);
            Assert.Equal(1, counter.BuildNavigationCalls);
            Assert.Equal(1, counter.DeferredNavigationCalls);

            // A voxel break while the deferred worker is still pending does not drop and restart it.
            if (counter.LastSession?.IsNavigationPending == true)
            {
                runner.VoxelsChanged();
                runner.Advance(50, DeterministicRandom.Shared);
                Assert.Equal(1, counter.BuildNavigationCalls);
            }
        });

        // Poll across subsequent Engine calls until the worker installs the deferred grid.
        bool installed = false;
        System.Diagnostics.Stopwatch waitWatch = System.Diagnostics.Stopwatch.StartNew();
        while (!installed && waitWatch.Elapsed < TimeSpan.FromSeconds(10))
        {
            Thread.Sleep(25);
            host.Call(_ =>
            {
                installed = counter!.LastSession?.HasInstalledNavigation == true;
            });
        }

        Assert.True(installed, "Expected deferred collision navigation grid to install on a subsequent Engine call.");

        // Synchronous Route() still works immediately on the installed grid.
        host.Call(engine =>
        {
            _ = engine;
            (_, string outcome, _) = runner!.Route(1.5, 1.5, 3.5, 3.5, budget: 256);
            Assert.Equal("arrived", outcome);
            runner.DisposeSpatial();
        });
    }

    [Fact]
    public void RouteSucceedsImmediatelyAfterFirstDeferredNavigationInstallsWithoutVoxelChange()
    {
        // Regression test for R12774-2: first deferred build sets _navBuilt=true, _navAvailable=false;
        // once the worker installs with NO VoxelsChanged() in between, Route() (wait: true) must
        // refresh availability from HasInstalledNavigation instead of returning stale "no navigation".
        using TempModules scratch = new();
        (_, _, string campDir) = WriteContinuousTacticsFixture(scratch, enemyCount: 2, enemyChases: true);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));

        using EngineTestHost host = EngineTestHost.Create();
        CountingSpatialBackend? counter = null;
        CampaignRunner? runner = null;

        host.Call(engine =>
        {
            counter = new CountingSpatialBackend(new EngineSpatialBackend(engine.Spatial));
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            runner = new CampaignRunner(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1))
            {
                SpatialBackend = counter,
                DeferNavigation = true,
            };
            runner.Begin(DeterministicRandom.Shared);

            // Trigger the first deferred build with NO VoxelsChanged() call afterward.
            runner.Advance(100, DeterministicRandom.Shared);
            Assert.Equal(1, counter.BuildNavigationCalls);
            Assert.Equal(1, counter.DeferredNavigationCalls);
        });

        bool installed = false;
        System.Diagnostics.Stopwatch waitWatch = System.Diagnostics.Stopwatch.StartNew();
        while (!installed && waitWatch.Elapsed < TimeSpan.FromSeconds(10))
        {
            Thread.Sleep(25);
            host.Call(_ =>
            {
                installed = counter!.LastSession?.HasInstalledNavigation == true;
            });
        }

        Assert.True(installed, "Expected first deferred collision navigation grid to install.");

        host.Call(engine =>
        {
            _ = engine;
            (_, string outcome, _) = runner!.Route(1.5, 1.5, 3.5, 3.5, budget: 256);
            Assert.Equal("arrived", outcome);
            Assert.Equal(1, counter!.BuildNavigationCalls);
            runner.DisposeSpatial();
        });
    }

    [Fact]
    public void PureTopLevelScriptsReuseFrozenEngineWhileImpureScriptsStayIsolated()
    {
        using TempModules scratch = new();
        (_, _, string pureCampDir) = WriteContinuousTacticsFixture(
            scratch,
            enemyCount: 1,
            extraScript: """
                const TABLE = [{ id: "a", weight: 2 }, { id: "b", weight: 3 }];
                function sumWeights() {
                  var total = 0;
                  for (var i = 0; i < TABLE.length; i++) total += TABLE[i].weight;
                  return total;
                }
                command("ping", function (_words, state) {
                  set("tactics_calls", state.tactics_calls + sumWeights());
                });
                """);

        ModuleSet pureSet = ModuleLoader.Load(pureCampDir, [scratch.Root]);
        Assert.True(pureSet.IsValid, string.Join("\n", pureSet.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));
        RuleSet pureRules = pureSet.Rules!;
        Assert.True(pureRules.Scripts.Modules.Single(m => m.Id == "perf-camp").Program.IsPureTopLevel);

        Definition pureCampaign = pureRules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner pureRunner = new(pureRules, CampaignRunner.NewState(pureRules, pureCampaign, CampaignRunner.StartingParty(pureRules, pureCampaign)!, seed: 1));
        pureRunner.Begin(DeterministicRandom.Shared);

        for (int i = 0; i < 4; i++)
        {
            IReadOnlyList<PlayFact> facts = pureRunner.Execute("ping", DeterministicRandom.Shared);
            Assert.DoesNotContain(facts, f => f is RefusedFact);
        }

        Assert.Equal(1, pureRules.Scripts.PooledRuntimeCreates);
        Assert.True(pureRules.Scripts.PooledRuntimeReuses >= 3);
        var pureState = pureRunner.State.Domains.Find(RustyTales.Sdk.Scripts.ScriptsSection.Instance)!.Modules["perf-camp"].Fields;
        Assert.Equal(20, pureState["tactics_calls"].GetInt32());

        using TempModules impureScratch = new();
        (_, _, string impureCampDir) = WriteContinuousTacticsFixture(
            impureScratch,
            enemyCount: 1,
            extraScript: """
                let leaked = 0;
                command("ping", function (_words, state) {
                  leaked += 1;
                  set("tactics_calls", state.tactics_calls + leaked);
                });
                """);

        ModuleSet impureSet = ModuleLoader.Load(impureCampDir, [impureScratch.Root]);
        Assert.True(impureSet.IsValid, string.Join("\n", impureSet.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));
        RuleSet impureRules = impureSet.Rules!;
        Assert.False(impureRules.Scripts.Modules.Single(m => m.Id == "perf-camp").Program.IsPureTopLevel);

        Definition impureCampaign = impureRules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner impureRunner = new(impureRules, CampaignRunner.NewState(impureRules, impureCampaign, CampaignRunner.StartingParty(impureRules, impureCampaign)!, seed: 1));
        impureRunner.Begin(DeterministicRandom.Shared);

        impureRunner.Execute("ping", DeterministicRandom.Shared);
        impureRunner.Execute("ping", DeterministicRandom.Shared);
        Assert.Equal(0, impureRules.Scripts.PooledRuntimeCreates);
        var impureState = impureRunner.State.Domains.Find(RustyTales.Sdk.Scripts.ScriptsSection.Instance)!.Modules["perf-camp"].Fields;
        Assert.Equal(2, impureState["tactics_calls"].GetInt32());

        // Regression test for R12774-3: factory-created closures passed to registration calls
        // can capture mutable locals and must NOT reuse a pooled runtime.
        using TempModules factoryScratch = new();
        (_, _, string factoryCampDir) = WriteContinuousTacticsFixture(
            factoryScratch,
            enemyCount: 1,
            extraScript: """
                function makePing() {
                  let leaked = 0;
                  return function (_words, state) {
                    leaked += 1;
                    set("tactics_calls", state.tactics_calls + leaked);
                  };
                }
                command("ping", makePing());
                """);

        ModuleSet factorySet = ModuleLoader.Load(factoryCampDir, [factoryScratch.Root]);
        Assert.True(factorySet.IsValid, string.Join("\n", factorySet.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));
        RuleSet factoryRules = factorySet.Rules!;
        Assert.False(factoryRules.Scripts.Modules.Single(m => m.Id == "perf-camp").Program.IsPureTopLevel);

        Definition factoryCampaign = factoryRules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner factoryRunner = new(factoryRules, CampaignRunner.NewState(factoryRules, factoryCampaign, CampaignRunner.StartingParty(factoryRules, factoryCampaign)!, seed: 1));
        factoryRunner.Begin(DeterministicRandom.Shared);

        factoryRunner.Execute("ping", DeterministicRandom.Shared);
        factoryRunner.Execute("ping", DeterministicRandom.Shared);
        Assert.Equal(0, factoryRules.Scripts.PooledRuntimeCreates);
        var factoryState = factoryRunner.State.Domains.Find(RustyTales.Sdk.Scripts.ScriptsSection.Instance)!.Modules["perf-camp"].Fields;
        Assert.Equal(2, factoryState["tactics_calls"].GetInt32());
    }

    [Fact]
    public void MapProjectionCacheSurvivesPartyDamageAndLogAppends()
    {
        using TempModules scratch = new();
        (string rulesDir, string artDir, string campDir) = WriteContinuousTacticsFixture(scratch, enemyCount: 2);
        scratch.Write("rules/torch.json", """
            { "type": "item", "id": "pitch_torch", "name": "Pitch Torch", "kind": "gear", "cost": 1, "currency": "gold", "weight": 1, "tags": ["light"] }
            """);
        scratch.Write("rules/lantern_aura.json", """
            { "type": "condition", "id": "lantern_aura", "name": "Lantern Aura", "modifiers": [], "tags": ["light"] }
            """);
        scratch.Write("perf-camp/campaign.json", File.ReadAllText(Path.Combine(campDir, "campaign.json")).Replace(
            "\"view\": \"first_person\",",
            "\"view\": \"first_person\", \"lighting\": { \"ambient\": 0.1, \"light_radius\": 2, \"torch_radius\": 5, \"los\": true },"));

        List<string> containers =
        [
            EngineContentTests.Pack(rulesDir, scratch),
            EngineContentTests.Pack(artDir, scratch),
            EngineContentTests.Pack(campDir, scratch),
        ];

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            Assert.True(new TalesDebugModule(session, engine, () => { }).Start("perf-camp", "1").Succeeded);

            JsonObject initial = SessionProjection.Build(session, options: ProjectionOptions.Full);
            Assert.False(initial["lighting"]!["hasTorch"]!.GetValue<bool>());
            Assert.Equal(2, initial["lighting"]!["radius"]!.GetValue<int>());
            int mapRebuildsBefore = session.ProjectionCache.MapRebuilds;
            int worldUiRebuildsBefore = session.ProjectionCache.WorldUiRebuilds;

            // Append log entries and advance the clock without changing party/map state: neither Map nor WorldUi rebuilds.
            session.Log.Add("A blast echoes down the corridor.");
            session.AdvanceClock(engine, 3, 1.0 / 60.0);
            _ = SessionProjection.Build(session, options: ProjectionOptions.Full);
            Assert.Equal(mapRebuildsBefore, session.ProjectionCache.MapRebuilds);
            Assert.Equal(worldUiRebuildsBefore, session.ProjectionCache.WorldUiRebuilds);

            // Party HP changes alone: MapAndLighting still reuses mapEpoch.
            session.Runner!.State.Party[0].Tracks["hit_points"].Current -= 5;
            _ = SessionProjection.Build(session, options: ProjectionOptions.Full);
            Assert.Equal(mapRebuildsBefore, session.ProjectionCache.MapRebuilds);

            // Regression test for R12774-4: equipping a torch in place without moving or advancing the date
            // must immediately invalidate map/lighting caches and update hasTorch and radius.
            Definition torch = session.Rules!.Find(DefinitionTypes.Item, "rules:pitch_torch", out _)!;
            RustyTales.Core.Characters.ItemCopy torchCopy = new(torch);
            session.Runner.State.Party[0].Equipment.Add(torchCopy);
            JsonObject withTorch = SessionProjection.Build(session, options: ProjectionOptions.Full);
            Assert.True(withTorch["lighting"]!["hasTorch"]!.GetValue<bool>());
            Assert.Equal(5, withTorch["lighting"]!["radius"]!.GetValue<int>());
            Assert.Equal(mapRebuildsBefore + 1, session.ProjectionCache.MapRebuilds);

            // Removing torch and adding a light condition in place also invalidates lighting immediately.
            session.Runner.State.Party[0].Equipment.Remove(torch);
            JsonObject withoutTorch = SessionProjection.Build(session, options: ProjectionOptions.Full);
            Assert.False(withoutTorch["lighting"]!["hasTorch"]!.GetValue<bool>());
            Assert.Equal(2, withoutTorch["lighting"]!["radius"]!.GetValue<int>());

            Definition aura = session.Rules.Find(DefinitionTypes.Condition, "rules:lantern_aura", out _)!;
            session.Runner.State.Party[0].ActiveConditions.Apply(aura);
            JsonObject withAura = SessionProjection.Build(session, options: ProjectionOptions.Full);
            Assert.True(withAura["lighting"]!["hasTorch"]!.GetValue<bool>());
            Assert.Equal(5, withAura["lighting"]!["radius"]!.GetValue<int>());
        });
    }
}
