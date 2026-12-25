using System.Numerics;
using System.Text;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Scene;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// Continuous 3D tactics over Engine <c>ISpatialService</c> (#11672):
/// world-unit ranges, elevation-tolerant cone/ray/sphere targeting, <c>CastSegment</c> LOS,
/// continuous 3D projectiles (<c>units_per_sec</c>), live real-time &lt;-&gt; turn-based pacing
/// toggle (recovery-ordered rounds + free turning + round-end movement phase), ground
/// <c>EvaluateNavigationStep</c> + 3D flying steering, faction hostility matrices &amp; proximity
/// provocation, searchable expiring corpses, deterministic seeded spawning &amp; multi-day respawn,
/// and mid-fight save/resume.
/// </summary>
public sealed class Continuous3DTacticsTests
{
    [Fact]
    public void Continuous3DTactics_RealTimeToTurnBasedToggle_NavigationProvocationProjectilesCorpsesAndSaveResume()
    {
        using TempModules scratch = new();
        string campDir = WriteContinuousTacticsFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42);
            CampaignRunner runner = new(rules, state)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };

            try
            {
                runner.Begin(DeterministicRandom.Shared);
                Definition arena = state.Area;
                Assert.Equal("ct:arena", arena.QualifiedId);

                TacticsState tactics = TacticsDomain.StateOf(state.Domains);
                SortedDictionary<string, TacticalBody> bodies = tactics.Areas[arena.QualifiedId];
                TacticalBody goblin = bodies["goblin"];
                TacticalBody wasp = bodies["wasp"];
                TacticalBody behindPillar = bodies["sniper"];
                TacticalBody guardA = bodies["guard_a"];
                TacticalBody guardB = bodies["guard_b"];

                Assert.True(goblin.HasWorldPose);
                Assert.True(wasp.HasWorldPose);
                Assert.True(wasp.WorldZ > 1.5, "Flying wasp should start airborne at Z=2.0.");

                // 1. World-unit elevation-tolerant cone targeting sees airborne wasp (Z=2.0), while CastSegment LOS blocks sniper behind stone pillar.
                IReadOnlyList<PlayFact> targetFacts = runner.Execute("targets quick_shot Ada", DeterministicRandom.Shared);
                TargetsFact targets = Assert.Single(targetFacts.OfType<TargetsFact>());
                Assert.Contains(targets.Candidates, c => c.Body == "goblin" && c.Seen);
                Assert.Contains(targets.Candidates, c => c.Body == "wasp" && c.Seen);
                Assert.Contains(targets.Candidates, c => c.Body == "sniper" && !c.Seen);
                // Neutral guards are NOT hostile before provocation, so foes-only targeting excludes them.
                Assert.DoesNotContain(targets.Candidates, c => c.Body == "guard_a" || c.Body == "guard_b");

                // 2. Real-time continuous 3D projectile (units_per_sec = 16) flies across world units and strikes goblin.
                double goblinStartX = goblin.WorldX!.Value;
                double waspStartX = wasp.WorldX!.Value;
                IReadOnlyList<PlayFact> shotFacts = runner.Execute("act quick_shot Ada at goblin", DeterministicRandom.Shared);
                Assert.DoesNotContain(shotFacts, f => f is RefusedFact);
                IReadOnlyList<PlayFact> flyFacts = runner.Execute("wait 900ms", DeterministicRandom.Shared);
                Assert.Contains(flyFacts, f => f is ProjectileMotionFact);
                Assert.Contains(flyFacts, f => f is BodyHitFact { Struck: "goblin" });

                // 3. Ground navigation (EvaluateNavigationStep) moved goblin closer, and 3D flying steering moved wasp in the air!
                Assert.True(goblin.WorldX!.Value < goblinStartX - 0.1, $"Expected ground goblin to navigate west toward party; started {goblinStartX:F2}, now {goblin.WorldX:F2}");
                Assert.True(wasp.WorldX!.Value < waspStartX - 0.1, $"Expected flying wasp to steer west toward party; started {waspStartX:F2}, now {wasp.WorldX:F2}");
                Assert.True(wasp.WorldZ!.Value > 0.5, $"Expected flying wasp to stay airborne, got Z={wasp.WorldZ:F2}");

                // 4. Proximity faction provocation: hitting neutral guard_a with any-target pulse provokes nearby guard_b within provocation_radius!
                Assert.False(guardB.Provoked);
                IReadOnlyList<PlayFact> pokeFacts = runner.Execute("act poke Ada at guard_a", DeterministicRandom.Shared);
                Assert.DoesNotContain(pokeFacts, f => f is RefusedFact);
                IReadOnlyList<PlayFact> pokeWait = runner.Execute("wait 300ms", DeterministicRandom.Shared);
                Assert.Contains(pokeWait, f => f is BodyProvokedFact { BodyId: "guard_b" });
                Assert.True(guardA.Provoked);
                Assert.True(guardB.Provoked);

                // 5. Live toggle into turn-based pacing mid-fight over the SAME TacticsState!
                IReadOnlyList<PlayFact> tbFacts = runner.Execute("pacing turn", DeterministicRandom.Shared);
                Assert.True(tactics.Pacing.TurnBased);
                Assert.Equal(1, tactics.Pacing.Round);
                Assert.Equal("action", tactics.Pacing.Phase);
                Assert.NotNull(tactics.Pacing.CurrentActor);
                Assert.Contains(tbFacts, f => f is TacticsPacingFact { TurnBased: true, Round: 1, Phase: "action" });

                // World clock is paused while awaiting player turn order!
                long clockWhileHeld = state.Clock.ElapsedMs;
                runner.Advance(500, DeterministicRandom.Shared);
                Assert.Equal(clockWhileHeld, state.Clock.ElapsedMs);

                // Horizontal movement is refused during action phase, while turning is FREE!
                IReadOnlyList<PlayFact> blockedMove = runner.Execute("move forward 200ms", DeterministicRandom.Shared);
                Assert.Contains(blockedMove, f => f is RefusedFact);

                ContinuousPoseState pose = ContinuousWorldDomain.StateOf(state.Domains);
                double yawBefore = pose.Yaw;
                IReadOnlyList<PlayFact> freeTurn = runner.Execute("turn 10", DeterministicRandom.Shared);
                Assert.DoesNotContain(freeTurn, f => f is RefusedFact);
                Assert.Equal(ContinuousAreaConfig.NormalizeYaw(yawBefore + 10.0), pose.Yaw, 3);
                runner.Execute("turn -10", DeterministicRandom.Shared); // aim back at enemies

                // Fast actor Ada (400ms total action) acts multiple times inside Round 1 (RoundLengthMs >= 1000ms for Brom)!
                int adaTurnsInRound1 = 0;
                bool deferredOnce = false;
                for (int step = 0; step < 20 && tactics.Pacing.Phase == "action" && tactics.Pacing.Round == 1; step++)
                {
                    string? active = tactics.Pacing.CurrentActor;
                    Assert.NotNull(active);
                    if (active!.EndsWith($":{state.Party[0].Id}", StringComparison.Ordinal))
                    {
                        adaTurnsInRound1++;
                        if (!deferredOnce && adaTurnsInRound1 == 2)
                        {
                            deferredOnce = true;
                            IReadOnlyList<PlayFact> deferFacts = runner.Execute("wait-turn", DeterministicRandom.Shared);
                            Assert.DoesNotContain(deferFacts, f => f is RefusedFact);
                            continue;
                        }

                        IReadOnlyList<PlayFact> actRes = runner.Execute("act quick_shot Ada at goblin", DeterministicRandom.Shared);
                        if (actRes.Any(f => f is RefusedFact))
                        {
                            runner.Execute("pass", DeterministicRandom.Shared);
                        }
                    }
                    else
                    {
                        runner.Execute("pass", DeterministicRandom.Shared);
                    }
                }

                Assert.True(adaTurnsInRound1 >= 2, $"Expected fast actor Ada to get >= 2 turns in Round 1, got {adaTurnsInRound1}.");
                Assert.Equal("movement", tactics.Pacing.Phase);
                Assert.True(tactics.Pacing.MovementLeftMs > 0);

                // 6. Save & resume mid-fight in turn-based mode preserves pacing state, 3D poses, provocation, and HP!
                string savedJson = SaveFile.ToJson(state, set);
                Assert.Contains("\"pacing\"", savedJson, StringComparison.Ordinal);
                List<ModuleDiagnostic> loadProblems = [];
                CampaignState? reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "tactics_tb_save.json", set, loadProblems);
                Assert.NotNull(reloaded);
                Assert.Empty(loadProblems);
                TacticsState restoredTactics = TacticsDomain.StateOf(reloaded!.Domains);
                Assert.True(restoredTactics.Pacing.TurnBased);
                Assert.Equal(1, restoredTactics.Pacing.Round);
                Assert.Equal("movement", restoredTactics.Pacing.Phase);
                Assert.Equal(tactics.Pacing.MovementLeftMs, restoredTactics.Pacing.MovementLeftMs);
                Assert.True(restoredTactics.Areas[arena.QualifiedId]["guard_b"].Provoked);
                Assert.NotNull(guardB.ProvokedBy);
                Assert.Equal(guardB.ProvokedBy, restoredTactics.Areas[arena.QualifiedId]["guard_b"].ProvokedBy);

                // 7. Movement-budget phase: turning costs 0ms, moving spends budget, and end-move starts Round 2!
                long budgetBeforeTurn = tactics.Pacing.MovementLeftMs;
                runner.Execute("turn 5", DeterministicRandom.Shared);
                Assert.Equal(budgetBeforeTurn, tactics.Pacing.MovementLeftMs);
                runner.Execute("turn -5", DeterministicRandom.Shared);

                double xBeforeMove = pose.X;
                runner.Execute("move forward 300ms", DeterministicRandom.Shared);
                Assert.True(pose.X > xBeforeMove + 0.1);
                Assert.True(tactics.Pacing.MovementLeftMs < budgetBeforeTurn);

                runner.Execute("end-move", DeterministicRandom.Shared);
                Assert.Equal(2, tactics.Pacing.Round);
                Assert.Equal("action", tactics.Pacing.Phase);

                // 8. Live toggle back to real-time mid-fight!
                IReadOnlyList<PlayFact> rtFacts = runner.Execute("pacing real_time", DeterministicRandom.Shared);
                Assert.False(tactics.Pacing.TurnBased);
                Assert.Equal("none", tactics.Pacing.Phase);
                Assert.Contains(rtFacts, f => f is TacticsPacingFact { TurnBased: false });

                // 9. Defeat goblin -> drops searchable corpse (instead of instant loot), loot within reach, and verify corpse expiry!
                // Finish off goblin with heavy_blast (3D sphere AoE) or direct shots.
                for (int shot = 0; shot < 8 && bodies.ContainsKey("goblin"); shot++)
                {
                    runner.Execute("act heavy_bolt Brom at goblin", DeterministicRandom.Shared);
                    runner.Execute("wait 1100ms", DeterministicRandom.Shared);
                }

                Assert.False(bodies.ContainsKey("goblin"), "Expected goblin to be defeated.");
                FallenBody goblinCorpse = Assert.Single(tactics.Fallen, c => c.Body.Id == "goblin");
                Character slain = Lying.In(state, "goblin");
                Assert.True(FallenBody.Carries(slain));

                // Walk up to the corpse and loot it!
                decimal goldBefore = state.Party.Sum(m => m.Balances.GetValueOrDefault("gold"));
                runner.Execute($"goto {goblinCorpse.Position.X:F2} {goblinCorpse.Position.Y:F2}", DeterministicRandom.Shared);
                IReadOnlyList<PlayFact> lootFacts = runner.Execute($"loot {slain.Id}", DeterministicRandom.Shared);
                Assert.Contains(lootFacts, f => f is CorpseLootedFact { CorpseId: var cid } && cid == slain.Id);
                Assert.False(FallenBody.Carries(slain));
                Assert.Contains(goblinCorpse, tactics.Fallen);
                Assert.True(state.Party.Sum(m => m.Balances.GetValueOrDefault("gold")) > goldBefore);

                // Defeat guard_a and let its corpse expire via clock deadline (corpse_ttl_ms = 5000ms).
                for (int shot = 0; shot < 8 && bodies.ContainsKey("guard_a"); shot++)
                {
                    if (bodies.TryGetValue("guard_a", out TacticalBody? gA) && gA.WorldX is double gx && gA.WorldY is double gy)
                    {
                        pose.Yaw = (Math.Atan2(gx - pose.X, -(gy - pose.Y)) * (180.0 / Math.PI) + 360.0) % 360.0;
                    }

                    runner.Execute("act heavy_bolt Brom at guard_a", DeterministicRandom.Shared);
                    runner.Execute("wait 1100ms", DeterministicRandom.Shared);
                }

                Assert.False(bodies.ContainsKey("guard_a"));
                FallenBody guardCorpse = Assert.Single(tactics.Fallen, c => c.Body.Id == "guard_a");
                string guard = Lying.In(state, "guard_a").Id;
                IReadOnlyList<PlayFact> expireFacts = runner.Execute("wait 6s", DeterministicRandom.Shared);
                Assert.Contains(expireFacts, f => f is CorpseExpiredFact { CorpseId: var cid } && cid == guard);
                Assert.DoesNotContain(guardCorpse, tactics.Fallen);
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    [Fact]
    public void Continuous3D_CardinalStepsSyncPoseAndUnknownTacticalActGivesContextualError()
    {
        using TempModules scratch = new();
        string campDir = WriteContinuousTacticsFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42);
            CampaignRunner runner = new(rules, state) { SpatialBackend = new EngineSpatialBackend(engine.Spatial) };
            try
            {
                runner.Begin(DeterministicRandom.Shared);
                ContinuousPoseState pose = ContinuousWorldDomain.StateOf(state.Domains);
                double startX = pose.X;

                // Cardinal `east` moves the continuous 3D pose AND keeps state.X synced (no grid/pose split-brain!).
                IReadOnlyList<PlayFact> eastFacts = runner.Execute("east", DeterministicRandom.Shared);
                Assert.Contains(eastFacts, f => f is ContinuousMovedFact);
                Assert.True(pose.X > startX + 0.5, $"Expected continuous pose.X to advance east from {startX}, got {pose.X}.");
                Assert.Equal((int)Math.Floor(pose.X), state.X);
                Assert.Equal((int)Math.Floor(pose.Y), state.Y);
                Assert.Equal(Facing.East, state.Facing);

                // Unknown tactical action in `act <unknown> <actor> at <body>` gives contextual action hint, not full command list.
                IReadOnlyList<PlayFact> badAct = runner.Execute("act nonexistent_swing Brom at goblin", DeterministicRandom.Shared);
                RefusedFact refused = Assert.Single(badAct.OfType<RefusedFact>());
                Assert.Contains("has no action 'nonexistent_swing'", refused.Reason, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("is not a command", refused.Reason, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    [Fact]
    public void Continuous3DTactics_DeterministicSeededSpawningAndMultiDayRespawn_WorkCleanly()
    {
        using TempModules scratch = new();
        string campDir = WriteSpawnRespawnFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        // Two runs with identical seed produce identical spawned encounter IDs and 3D coordinates!
        (List<(string Id, double X, double Y)> RunA, List<(string Id, double X, double Y)> RunB) = ([], []);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            for (int run = 0; run < 2; run++)
            {
                CampaignState st = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 777);
                CampaignRunner r = new(rules, st) { SpatialBackend = new EngineSpatialBackend(engine.Spatial) };
                try
                {
                    r.Begin(DeterministicRandom.Shared);
                    var spawned = TacticsDomain.StateOf(st.Domains).Areas[st.Area.QualifiedId].Values
                        .Where(b => b.SpawnerId == "wolves")
                        .OrderBy(b => b.Id, StringComparer.Ordinal)
                        .Select(b => (b.Id, b.WorldX!.Value, b.WorldY!.Value))
                        .ToList();
                    if (run == 0) RunA = spawned; else RunB = spawned;
                }
                finally
                {
                    r.DisposeSpatial();
                }
            }
        });

        Assert.InRange(RunA.Count, 2, 4);
        Assert.Equal(RunA, RunB);

        // Defeat a spawned wolf, verify it stays defeated after 1 day, then respawns after respawn_days (3 days)!
        host.Call(engine =>
        {
            CampaignState st = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 777);
            CampaignRunner r = new(rules, st) { SpatialBackend = new EngineSpatialBackend(engine.Spatial) };
            try
            {
                r.Begin(DeterministicRandom.Shared);
                string areaId = st.Area.QualifiedId;
                TacticsState ts = TacticsDomain.StateOf(st.Domains);
                string[] before = Wolves();
                Assert.All(before, id => Assert.Matches(@"\.\d+$", id));
                string firstWolf = ts.Areas[areaId].Keys.First(k => k.StartsWith("wolves_", StringComparison.Ordinal));
                string gone = Assert.Single(ts.Areas[areaId][firstWolf].Members).Value;
                ts.Areas[areaId].Remove(firstWolf);
                ts.Defeated[areaId] = [firstWolf];

                // Another is led off alive: it is itself somewhere else now, and only the respawn puts a new wolf in its place.
                string led = "rules.wolf.3";
                string ledBody = ts.WhereIs(led)!.Value.Body.Id;
                IReadOnlyList<PlayFact> moved = r.RunEvent(rules.Find(DefinitionTypes.Event, "sp:lead_off", out _)!, DeterministicRandom.Shared);
                Assert.Equal((led, 20, 21), (moved.OfType<CharacterPlacedFact>().Single().Character, st.Characters.AllCharacters.Find(led)!.Position!.X, st.Characters.AllCharacters.Find(led)!.Position!.Y));
                Assert.False(ts.Areas[areaId].ContainsKey(ledBody));

                // Day +1 (< respawn_days 3): stays defeated, generation remains 0.
                st.ElapsedDays = 1m;
                r.SyncTactics(DeterministicRandom.Shared);
                Assert.False(ts.Areas[areaId].ContainsKey(firstWolf));
                Assert.Equal(0, ts.Respawn[areaId].Generation);
                Assert.False(ts.Areas[areaId].ContainsKey(ledBody));

                // Day +4 (>= respawn_days 3): area respawns, generation increments to 1, defeated clears, wolves repopulate!
                st.ElapsedDays = 4m;
                r.SyncTactics(DeterministicRandom.Shared);
                Assert.Equal(1, ts.Respawn[areaId].Generation);
                Assert.False(ts.Defeated.ContainsKey(areaId));
                Assert.True(ts.Areas[areaId].Values.Count(b => b.SpawnerId == "wolves") >= 2);

                // The new wolves are new characters; the ones whose bodies the respawn cleared are gone.
                Assert.Empty(Wolves().Intersect(before));
                Assert.Single(ts.Areas[areaId][ledBody].Members);
                Assert.Equal(new SpatialVec3(20.5, 21.5, 0), st.Characters.AllCharacters.Find(led)!.Position!.Point);
                Assert.All(before.Where(id => id != gone && id != led), id => Assert.Null(st.Characters.AllCharacters.Find(id)));

                string[] Wolves() => ts.Areas[areaId].Values.Where(b => b.SpawnerId == "wolves").SelectMany(b => b.Members.Values).ToArray();
            }
            finally
            {
                r.DisposeSpatial();
            }
        });

        // Schema discoverability for new tactics fields & commands.
        using StringWriter tacticsSchema = new();
        Assert.Equal(0, TalesCli.Run(["schema", "tactics"], tacticsSchema, scratch.Root));
        Assert.Contains("factions", tacticsSchema.ToString(), StringComparison.Ordinal);
        Assert.Contains("respawn_days", tacticsSchema.ToString(), StringComparison.Ordinal);
        Assert.Contains("spawns", tacticsSchema.ToString(), StringComparison.Ordinal);
    }

    /// <summary>A blast that hits foes burns the one it was aimed at and spares a neutral bystander beside it, unless the bystander is named or it hits anyone.</summary>
    [Theory]
    [InlineData("foes", 0, "", 6, 12)]
    [InlineData("any", 0, "", 6, 8)]
    [InlineData("foes", 0, " at guard", 6, 8)]
    [InlineData("foes", 30, "", 6, 12)]
    [InlineData("any", 30, "", 6, 8)]
    public void AFoesOnlyBlastSparesTheBystander(string hits, int speed, string at, int goblinLeft, int guardLeft)
    {
        using TempModules scratch = new();
        string campDir = WriteContinuousTacticsFixture(scratch);
        string flight = speed == 0 ? "" : $", \"units_per_sec\": {speed}";
        scratch.Write("rules/blast.json", $$"""
            {
              "type": "timed_action", "id": "blast", "name": "Blast", "windup_ms": 100, "commit_ms": 0, "effect_ms": 0, "recovery_ms": 100,
              "target": { "shape": "cone", "cone_angle": 60, "range": 20, "radius": 3, "hits": "{{hits}}"{{flight}} },
              "hit": [{ "op": "damage", "track": "hit_points", "amount": "4" }]
            }
            """);
        string bodies = Path.Combine(scratch.Root, "rules", "bodies.json");
        File.WriteAllText(bodies, File.ReadAllText(bodies).Replace("\"poke\"]", "\"poke\", \"blast\"]", StringComparison.Ordinal));
        scratch.Write("ct/tactics.json", """
            {
              "type": "tactics", "id": "arena_tactics", "area": "arena",
              "factions": { "party": { "hostile_to": ["monsters"] }, "monsters": { "hostile_to": ["party"] }, "guards": { "hostile_to": [] } },
              "bodies": [
                { "id": "party", "body": "rules:party_body", "party": true },
                { "id": "goblin", "body": "rules:goblin_body", "pos": [9.0, 8.0, 0.0], "yaw": 270, "members": [{ "character": "rules:goblin" }] },
                { "id": "guard", "body": "rules:guard_body", "pos": [9.0, 10.0, 0.0], "yaw": 270, "members": [{ "character": "rules:guard" }] }
              ]
            }
            """);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
            CampaignState state = CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 42);
            CampaignRunner runner = new(set.Rules, state) { SpatialBackend = new EngineSpatialBackend(engine.Spatial) };
            runner.Begin(DeterministicRandom.Shared);
            runner.Execute($"act blast Ada{at}", DeterministicRandom.Shared);
            runner.Execute("wait 1s", DeterministicRandom.Shared);

            decimal Left(string body) =>
                state.Characters.AllCharacters.Find(TacticsDomain.StateOf(state.Domains).Areas["ct:arena"][body].Members.Values.Single())!.Tracks["hit_points"].Current!.Value;
            Assert.Equal((goblinLeft, guardLeft), ((int)Left("goblin"), (int)Left("guard")));
        });
    }

    /// <summary>A body that thinks seldom covers several waypoints in one step: it follows each turn of the way instead of running past the first and getting stuck there.</summary>
    [Theory]
    [InlineData(500)]
    [InlineData(2000)]
    public void ABodyThatMovesInLongStepsStillFollowsTheWayRoundAWall(int thinkMs)
    {
        using TempModules scratch = new();
        string campDir = WriteContinuousTacticsFixture(scratch, thinkMs, wall: """, { "min": [5.0, 5.0, 0.0], "max": [6.0, 12.0, 4.0] }""");
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42);
            CampaignRunner runner = new(rules, state)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            try
            {
                runner.Begin(DeterministicRandom.Shared);
                TacticsState tactics = TacticsDomain.StateOf(state.Domains);
                TacticalBody goblin = tactics.Areas[state.Area.QualifiedId]["goblin"];
                runner.Execute("wait 1s", DeterministicRandom.Shared);
                List<string> way = [];
                for (int second = 0; second < 6; second++)
                {
                    runner.Execute("wait 1s", DeterministicRandom.Shared);
                    way.Add($"{goblin.WorldX:F2},{goblin.WorldY:F2}");
                }

                const double Reach = 3.0;
                double toParty = Math.Sqrt(Math.Pow(goblin.WorldX!.Value - 2.0, 2) + Math.Pow(goblin.WorldY!.Value - 8.0, 2));
                Assert.True(toParty < Reach, $"The goblin did not get round the wall to the party: {string.Join(" ", way)}");
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    /// <summary>A hit on the party is shown the same way off whichever way it looks, but never behind a wall (#12637).</summary>
    [Fact]
    public void AHitOnThePartyIsShownBeforeItsEyesAndNotBehindAWall()
    {
        using TempModules scratch = new();
        ModuleSet set = ModuleLoader.Load(WriteContinuousTacticsFixture(scratch), [scratch.Root]);
        RuleSet rules = set.Rules!;
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            try
            {
                runner.Begin(DeterministicRandom.Shared);
                const float ahead = 1.2f, offWall = 0.15f, crate = 6f, tolerance = 0.01f;
                Vector3 free = new(4f, 1.5f, 8f), before = new(crate - 0.7f, 1.5f, 3f), east = Vector3.UnitX, north = -Vector3.UnitZ;
                Near(free + (ahead * east), Struck(free, east));
                Near(free + (ahead * north), Struck(free, north));
                Near(before with { X = crate - offWall }, Struck(before, east));
                Near(before + (ahead * north), Struck(before, north));

                Vector3 Struck(Vector3 eye, Vector3 look) => TacticalFigures.StruckAt(runner, runner.State.Area, eye, look);
                static void Near(Vector3 expected, Vector3 actual) => Assert.True(Vector3.Distance(expected, actual) < tolerance, $"{actual}, not {expected}");
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    private static string WriteContinuousTacticsFixture(TempModules scratch, int thinkMs = 200, string wall = "")
    {
        Rules.WriteSmallRuleset(scratch);
        scratch.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }""");
        scratch.Write("rules/gold.json", """{ "type": "currency", "id": "gold", "name": "Gold" }""");
        scratch.Write("rules/dagger.json", """{ "type": "item", "id": "dagger", "name": "Rusty Dagger", "kind": "weapon", "cost": 2, "currency": "gold", "weight": 1 }""");
        scratch.Write("rules/loot.json", """
            {
              "type": "loot-table",
              "id": "goblin_loot",
              "currency": "gold",
              "amount": "12",
              "entries": [{ "item": "dagger", "weight": 1 }]
            }
            """);
        scratch.Write("rules/monsters.json", """
            [
              { "type": "character", "id": "goblin", "name": "Goblin", "vitals": { "tracks": { "hit_points": "10" } }, "stats": { "str": 8 }, "combat": { "xp": 20, "loot_table": "goblin_loot" } },
              { "type": "character", "id": "wasp", "name": "Giant Wasp", "vitals": { "tracks": { "hit_points": "8" } }, "stats": { "str": 6 }, "combat": { "xp": 15 } },
              { "type": "character", "id": "guard", "name": "Town Guard", "vitals": { "tracks": { "hit_points": "12" } }, "stats": { "str": 12 }, "combat": { "xp": 30, "loot_table": "goblin_loot" } }
            ]
            """);

        scratch.Write("rules/actions.json", """
            [
              {
                "type": "timed_action", "id": "quick_shot", "name": "Quick Shot",
                "windup_ms": 100, "commit_ms": 0, "effect_ms": 0, "recovery_ms": 300,
                "target": { "shape": "cone", "range": 14.0, "cone_angle": 60, "elevation_tolerance": 55, "units_per_sec": 16.0, "hits": "foes" },
                "hit": [{ "op": "damage", "track": "hit_points", "amount": "3" }]
              },
              {
                "type": "timed_action", "id": "heavy_bolt", "name": "Heavy Bolt",
                "windup_ms": 200, "commit_ms": 0, "effect_ms": 0, "recovery_ms": 800,
                "target": { "shape": "cone", "range": 16.0, "cone_angle": 60, "elevation_tolerance": 55, "units_per_sec": 20.0, "hits": "any" },
                "hit": [{ "op": "damage", "track": "hit_points", "amount": "6" }]
              },
              {
                "type": "timed_action", "id": "poke", "name": "Provoke Strike",
                "windup_ms": 100, "commit_ms": 0, "effect_ms": 0, "recovery_ms": 200,
                "target": { "shape": "sphere", "range": 12.0, "radius": 12.0, "hits": "any", "sight": false },
                "hit": [{ "op": "damage", "track": "hit_points", "amount": "1" }]
              },
              {
                "type": "timed_action", "id": "claw", "name": "Claw",
                "windup_ms": 200, "commit_ms": 0, "effect_ms": 0, "recovery_ms": 700,
                "target": { "shape": "cone", "range": 2.5, "cone_angle": 60, "hits": "foes" },
                "hit": [{ "op": "damage", "track": "hit_points", "amount": "1" }]
              }
            ]
            """);

        scratch.Write("rules/bodies.json", """
            [
              { "type": "body", "id": "party_body", "name": "Party", "faction": "party", "step_ms": 250, "actions": ["quick_shot", "heavy_bolt", "poke"] },
              { "type": "body", "id": "goblin_body", "name": "Goblin", "faction": "monsters", "step_ms": 500, "move_speed": 3.5, "radius": 0.45, "height": 1.5, "actions": ["claw"] },
              { "type": "body", "id": "wasp_body", "name": "Wasp", "faction": "monsters", "step_ms": 400, "move_speed": 4.0, "flying": true, "radius": 0.4, "height": 1.0, "actions": ["claw"] },
              { "type": "body", "id": "guard_body", "name": "Guard", "faction": "guards", "step_ms": 500, "move_speed": 3.0, "aggro_radius": 6.0, "actions": ["claw"] }
            ]
            """);

        scratch.Write("rules/ai.json", $$"""
            {
              "type": "tactical_behavior",
              "id": "chaser",
              "name": "Chaser",
              "think_ms": {{thinkMs}},
              "sight": 16,
              "hearing": 8,
              "start": "idle",
              "states": {
                "idle": { "do": "alert", "to": [{ "state": "chase", "when": "behavior.foes_seen > 0", "score": "10" }] },
                "chase": { "do": "chase", "act": "claw", "to": [] }
              }
            }
            """);

        scratch.Module("art", "assets");
        string campDir = scratch.Module("ct", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        scratch.Write("ct/heroes.json", """
            [
              { "type": "character", "id": "ada", "name": "Ada",
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "stats": { "str": 14 },
                "progression": { "creation": "rules:c", "levels": [{ "class": "rules:warrior", "gain": 20 }], "experience": 0 },
                "belongings": { "balances": { "gold": 5 } } },
              { "type": "character", "id": "brom", "name": "Brom",
                "vitals": { "tracks": { "hit_points": { "current": 24, "max": 24 } } },
                "stats": { "str": 16 },
                "progression": { "creation": "rules:c", "levels": [{ "class": "rules:warrior", "gain": 24 }], "experience": 0 },
                "belongings": { "balances": { "gold": 0 } } }
            ]
            """);

        scratch.Write("ct/arena.json", $$"""
            {
              "type": "area",
              "id": "arena",
              "name": "3D Arena",
              "clock": { "mode": "real_time" },
              "continuous": {
                "bounds": { "min": [0, 0, -2], "max": [24, 16, 10] },
                "eye_height": 1.5,
                "walk_speed": 5.0,
                "geometry": {
                  "floor_z": 0.0,
                  "boxes": [
                    { "min": [6.0, 2.0, 0.0], "max": [7.5, 4.5, 4.0] }{{wall}}
                  ]
                }
              },
              "entries": {
                "start": { "at": [2, 8], "pos": [2.0, 8.0, 0.0], "facing": "east", "yaw": 90 }
              }
            }
            """);

        scratch.Write("ct/tactics.json", """
            {
              "type": "tactics",
              "id": "arena_tactics",
              "area": "arena",
              "corpse_ttl_ms": 5000,
              "provocation_radius": 6.0,
              "turn_movement_ms": 1500,
              "factions": {
                "party": { "hostile_to": ["monsters"] },
                "monsters": { "hostile_to": ["party"] },
                "guards": { "hostile_to": [], "allies": ["guards"] }
              },
              "bodies": [
                { "id": "party", "body": "rules:party_body", "party": true },
                { "id": "goblin", "body": "rules:goblin_body", "pos": [9.0, 8.0, 0.0], "yaw": 270, "behavior": "rules:chaser", "members": [{ "character": "rules:goblin" }] },
                { "id": "wasp", "body": "rules:wasp_body", "pos": [10.0, 9.5, 2.0], "yaw": 270, "behavior": "rules:chaser", "members": [{ "character": "rules:wasp" }] },
                { "id": "sniper", "body": "rules:goblin_body", "pos": [10.5, 1.0, 0.0], "yaw": 270, "members": [{ "character": "rules:goblin" }] },
                { "id": "guard_a", "body": "rules:guard_body", "pos": [7.0, 12.0, 0.0], "yaw": 270, "behavior": "rules:chaser", "members": [{ "character": "rules:guard" }] },
                { "id": "guard_b", "body": "rules:guard_body", "pos": [10.0, 12.0, 0.0], "yaw": 270, "behavior": "rules:chaser", "members": [{ "character": "rules:guard" }] }
              ]
            }
            """);

        scratch.Write("ct/campaign.json", """
            {
              "type": "campaign",
              "id": "ct",
              "name": "Continuous Tactics Test",
              "clock": { "mode": "real_time", "step_ms": 50 },
              "start": { "area": "arena", "entry": "start" },
              "party": { "min": 1, "max": 4 },
              "starting_party": ["ada", "brom"]
            }
            """);

        return campDir;
    }

    private static string WriteSpawnRespawnFixture(TempModules scratch)
    {
        Rules.WriteSmallRuleset(scratch);
        scratch.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }""");
        scratch.Write("rules/wolf.json", """{ "type": "character", "id": "wolf", "name": "Wolf", "vitals": { "tracks": { "hit_points": "6" } }, "stats": { "str": 8 }, "combat": { "xp": 10 } }""");
        scratch.Write("rules/bodies.json", """
            [
              { "type": "body", "id": "party_body", "name": "Party", "faction": "party", "step_ms": 250 },
              { "type": "body", "id": "wolf_body", "name": "Wolf", "faction": "beasts", "step_ms": 400, "move_speed": 4.0 }
            ]
            """);
        scratch.Module("art", "assets");
        string campDir = scratch.Module("sp", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        scratch.Write("sp/hero.json", """
            { "type": "character", "id": "hero", "name": "Ada",
              "vitals": { "tracks": { "hit_points": { "current": 12, "max": 12 } } },
              "stats": { "str": 12 },
              "progression": { "creation": "rules:c", "levels": [{ "class": "rules:warrior", "gain": 12 }], "experience": 0 } }
            """);
        scratch.Write("sp/wilds.json", """
            {
              "type": "area", "id": "wilds", "name": "Wilds",
              "clock": { "mode": "real_time" },
              "continuous": { "bounds": { "min": [0, 0, -2], "max": [30, 30, 8] }, "eye_height": 1.5, "geometry": { "floor_z": 0.0 } },
              "entries": { "start": { "at": [2, 2], "pos": [2.0, 2.0, 0.0], "facing": "east", "yaw": 90 } }
            }
            """);
        scratch.Write("sp/tactics.json", """
            {
              "type": "tactics",
              "id": "wilds_tactics",
              "area": "wilds",
              "respawn_days": 3,
              "bodies": [
                { "id": "party", "body": "rules:party_body", "party": true }
              ],
              "spawns": [
                {
                  "id": "wolves",
                  "body": "rules:wolf_body",
                  "pos": [15.0, 15.0, 0.0],
                  "radius": 3.0,
                  "min_count": 2,
                  "max_count": 4,
                  "members": [{ "character": "rules:wolf" }]
                }
              ]
            }
            """);
        scratch.Write("sp/events.json", """
            { "type": "event", "id": "lead_off", "kind": "set_position", "character": "rules.wolf.3", "position": { "area": "wilds", "pos": [20.5, 21.5, 0] } }
            """);
        scratch.Write("sp/campaign.json", """
            { "type": "campaign", "id": "sp", "name": "Respawn Test", "clock": { "mode": "real_time", "step_ms": 50 }, "start": { "area": "wilds", "entry": "start" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero"] }
            """);
        return campDir;
    }
}
