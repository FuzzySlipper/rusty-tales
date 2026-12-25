using System.Text;
using System.Text.Json.Nodes;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;

namespace RustyTales.Tests;

public sealed class FireteamCompanionTests
{
    [Fact]
    public void FollowParty_FormationSteering_HysteresisOnTurnInPlace_Separation_LeashRegroup_AndSquadStanceGuards()
    {
        using TempModules scratch = new();
        string campDir = WriteFireteamFixture(scratch, withEnemy: false);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = StartCampaign(set, 42, new EngineSpatialBackend(engine.Spatial));
            try
            {
                string areaId = runner.State.Area.QualifiedId;
                TacticsState tState = TacticsDomain.StateOf(runner.State.Domains);

                // Companions spawn automatically for non-pointman party members (indices 1 and 2).
                Assert.True(tState.Areas.TryGetValue(areaId, out SortedDictionary<string, TacticalBody>? bodies));
                Assert.True(bodies!.ContainsKey(Companion(runner, 1)));
                Assert.True(bodies.ContainsKey(Companion(runner, 2)));

                // The party's place is where its leader stands, whoever else has a body of their own (#12111).
                List<PlayFact> RunNamed(string id) => runner.RunEvent(runner.Rules.Find(DefinitionTypes.Event, id, out _)!, DeterministicRandom.Shared);
                FaultFact seen = Assert.Single(RunNamed("ft-camp:racket").OfType<FaultFact>());
                Assert.Equal((6, 6), (seen.X, seen.Y));
                RunNamed("ft-camp:call_cook");
                CharacterPosition cook = runner.State.Characters.AllCharacters.Find("ft-camp.cook")!.Position!;
                Assert.Equal(("hangar", 6, 6), (cook.Area.Id, cook.X, cook.Y));

                // Advance leader east (yaw 90) so formation heading settles along +X and squad trails behind.
                runner.Execute("move forward 1200ms", DeterministicRandom.Shared);
                runner.Execute("wait 1000ms", DeterministicRandom.Shared);

                ContinuousPoseState poseAfterWalk = ContinuousWorldDomain.StateOf(runner.State.Domains);
                TacticalBody c1 = bodies[Companion(runner, 1)];
                TacticalBody c2 = bodies[Companion(runner, 2)];

                // Followers should trail behind leader (X < leader.X) and maintain personal separation from each other & leader.
                Assert.True(c1.WorldX!.Value < poseAfterWalk.X, $"Expected c1 behind leader: c1.X={c1.WorldX:F2}, leader.X={poseAfterWalk.X:F2}");
                Assert.True(c2.WorldX!.Value < poseAfterWalk.X, $"Expected c2 behind leader: c2.X={c2.WorldX:F2}, leader.X={poseAfterWalk.X:F2}");
                double sepBetweenFollowers = Math.Sqrt(Math.Pow(c1.WorldX!.Value - c2.WorldX!.Value, 2) + Math.Pow(c1.WorldY!.Value - c2.WorldY!.Value, 2));
                Assert.True(sepBetweenFollowers >= 0.55, $"Followers stacked too closely: sep={sepBetweenFollowers:F2}u");

                // Hysteresis check: turning 180° in place to look back at the squad MUST NOT spin them behind the new facing!
                (double c1xBeforeTurn, double c1yBeforeTurn) = (c1.WorldX!.Value, c1.WorldY!.Value);
                runner.Execute("turn 180", DeterministicRandom.Shared);
                runner.Execute("wait 600ms", DeterministicRandom.Shared);
                double driftAfterTurnInPlace = Math.Sqrt(Math.Pow(c1.WorldX!.Value - c1xBeforeTurn, 2) + Math.Pow(c1.WorldY!.Value - c1yBeforeTurn, 2));
                Assert.True(driftAfterTurnInPlace < 0.75, $"Squad orbited when player turned around in place (drift={driftAfterTurnInPlace:F2}u)");

                // Squad hold stance keeps followers stationary even when leader walks away!
                List<PlayFact> holdFacts = runner.Execute("squad hold", DeterministicRandom.Shared);
                Assert.Contains(holdFacts, f => f is TextFact tf && tf.Text.Contains("hold", StringComparison.OrdinalIgnoreCase));
                Assert.Equal("hold", tState.SquadStance);
                (double holdX, double holdY) = (c1.WorldX!.Value, c1.WorldY!.Value);
                runner.Execute("turn 180", DeterministicRandom.Shared);
                runner.Execute("move forward 1200ms", DeterministicRandom.Shared);
                runner.Execute("wait 600ms", DeterministicRandom.Shared);
                double holdDrift = Math.Sqrt(Math.Pow(c1.WorldX!.Value - holdX, 2) + Math.Pow(c1.WorldY!.Value - holdY, 2));
                Assert.True(holdDrift < 0.25, $"Companion moved while in squad hold stance (drift={holdDrift:F2}u)");

                // Return to follow stance & teleport leader beyond max_leash (10u) -> deterministic leash regroup near leader!
                runner.Execute("squad follow", DeterministicRandom.Shared);
                Assert.Equal("follow", tState.SquadStance);
                runner.Execute("goto 24 6", DeterministicRandom.Shared);
                runner.Execute("wait 400ms", DeterministicRandom.Shared);
                ContinuousPoseState farPose = ContinuousWorldDomain.StateOf(runner.State.Domains);
                double distAfterRegroup = Math.Sqrt(Math.Pow(c1.WorldX!.Value - farPose.X, 2) + Math.Pow(c1.WorldY!.Value - farPose.Y, 2));
                Assert.True(distAfterRegroup <= 3.5, $"Expected max_leash regroup near leader, got dist={distAfterRegroup:F2}u");
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    [Fact]
    public void Companions_PartyBackedBodies_DamageHealSync_WeaponBackedCombat_DownedRevive_LeadSwap_AndSaveLoad()
    {
        using TempModules scratch = new();
        string campDir = WriteFireteamFixture(scratch, withEnemy: true);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = StartCampaign(set, 77, new EngineSpatialBackend(engine.Spatial));
            try
            {
                string areaId = runner.State.Area.QualifiedId;
                TacticsState tState = TacticsDomain.StateOf(runner.State.Domains);
                SortedDictionary<string, TacticalBody> bodies = tState.Areas[areaId];

                // 1. Companion combat: issue `squad focus imp_1` and step time -> companions fight using their real equipped weapons!
                List<PlayFact> focusFacts = runner.Execute("squad focus imp_1", DeterministicRandom.Shared);
                Assert.Equal("focus", tState.SquadStance);
                Assert.Equal("imp_1", tState.SquadFocusTarget);

                List<PlayFact> combatFacts = runner.Execute("wait 1200ms", DeterministicRandom.Shared);
                Assert.Contains(combatFacts, f => f is ActionPhaseFact apf && apf.Body == Companion(runner, 1) || f is ActionPhaseFact other && other.Body == Companion(runner, 2));
                Assert.Contains(combatFacts, f => f is BodyHitFact bhf && bhf.Struck == "imp_1");

                // 2. Pointman swap (`lead 2`): camera moves to party_member_1's 3D pose, old leader spawns as party_member_0 at old pose!
                ContinuousPoseState poseBefore = ContinuousWorldDomain.StateOf(runner.State.Domains);
                (double oldX, double oldY) = (poseBefore.X, poseBefore.Y);
                TacticalBody comp1Before = bodies[Companion(runner, 1)];
                (double c1X, double c1Y) = (comp1Before.WorldX!.Value, comp1Before.WorldY!.Value);

                List<PlayFact> leadFacts = runner.Execute("lead 2", DeterministicRandom.Shared);
                Assert.DoesNotContain(leadFacts, f => f is RefusedFact);
                Assert.Equal(runner.State.Party[1].Id, tState.ActiveLeaderId);
                Assert.Equal(runner.State.Party[1], TacticsDomain.ActiveLeader(runner.State));
                Assert.False(bodies.ContainsKey(Companion(runner, 1)));
                Assert.True(bodies.ContainsKey(Companion(runner, 0)));

                ContinuousPoseState poseAfter = ContinuousWorldDomain.StateOf(runner.State.Domains);
                Assert.InRange(poseAfter.X, c1X - 0.05, c1X + 0.05);
                Assert.InRange(poseAfter.Y, c1Y - 0.05, c1Y + 0.05);
                Assert.InRange(bodies[Companion(runner, 0)].WorldX!.Value, oldX - 0.05, oldX + 0.05);
                Assert.InRange(bodies[Companion(runner, 0)].WorldY!.Value, oldY - 0.05, oldY + 0.05);

                // 3. Downed companion + [E] revive: down party[0] (now party_member_0); party stays alive and reticle offers Revive!
                Character fallen = runner.State.Party[0];
                fallen.Tracks["hp"].Current = 0m;
                Assert.True(DefeatedRule.Holds(runner.Rules, fallen));
                Assert.False(runner.State.Ended);
                Assert.True(bodies.ContainsKey(Companion(runner, 0)));

                // Look toward party_member_0 and verify WorldInteraction offers "Revive <Name>" and `use` revives them!
                double dx = bodies[Companion(runner, 0)].WorldX!.Value - poseAfter.X;
                double dy = bodies[Companion(runner, 0)].WorldY!.Value - poseAfter.Y;
                poseAfter.Yaw = ContinuousAreaConfig.NormalizeYaw(Math.Atan2(dx, -dy) * (180.0 / Math.PI));
                poseAfter.Pitch = 0;

                WorldInteraction.Evaluation evalDown = WorldInteraction.Evaluate(runner);
                WorldTargetSummary reviveTarget = Assert.Single(evalDown.Candidates, c => c.Id == Companion(runner, 0));
                Assert.Equal("companion", reviveTarget.Kind);
                Assert.Contains("Revive", reviveTarget.Label, StringComparison.OrdinalIgnoreCase);

                List<PlayFact> reviveFacts = runner.Execute($"use {Companion(runner, 0)}", DeterministicRandom.Shared);
                Assert.Contains(reviveFacts, f => f is WorldInteractionFact { Verb: "revive" } revived && revived.TargetId == Companion(runner, 0));
                Assert.False(DefeatedRule.Holds(runner.Rules, fallen));
                Assert.True(fallen.Tracks["hp"].Current > 0m);

                // 4. Save / Load round-trip preserves activeLeaderIndex, squadStance, and companion 3D positions!
                runner.Execute("squad hold", DeterministicRandom.Shared);
                string savedJson = SaveFile.ToJson(runner.State, set);
                List<ModuleDiagnostic> problems = [];
                CampaignState? reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "ft_save.json", set, problems);
                Assert.NotNull(reloaded);
                Assert.Empty(problems);
                TacticsState restored = TacticsDomain.StateOf(reloaded!.Domains);
                Assert.Equal(runner.State.Party[1].Id, restored.ActiveLeaderId);
                Assert.Equal("hold", restored.SquadStance);
                Assert.True(restored.Areas[areaId].ContainsKey(Companion(runner, 0)));
                Assert.True(restored.Areas[areaId].ContainsKey(Companion(runner, 2)));
                Assert.InRange(restored.Areas[areaId][Companion(runner, 0)].WorldX!.Value, oldX - 0.05, oldX + 0.05);
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    [Fact]
    public void TwinLeadershipRequiresAnUnambiguousSelector()
    {
        WithFireteam((runner, moduleSet) =>
        {
            Character original = TacticsDomain.ActiveLeader(runner.State)!;
            Character target = runner.State.Party[2];
            runner.State.Party[1].Name = target.Name = "Twin";
            var ambiguous = runner.Execute("lead Twin", DeterministicRandom.Shared);
            string? afterAmbiguous = TacticsDomain.ActiveLeader(runner.State)?.Id;
            var explicitId = runner.Execute($"lead {target.Id}", DeterministicRandom.Shared);
            string? afterExplicit = TacticsDomain.ActiveLeader(runner.State)?.Id;
            Assert.True(ambiguous.OfType<RefusedFact>().Any() && afterAmbiguous == original.Id
                && afterExplicit == target.Id && !explicitId.OfType<RefusedFact>().Any(),
                $"Started with {original.Id}. lead Twin -> {afterAmbiguous} ({string.Join(" | ", ambiguous.Select(f => f.Describe()))}). lead {target.Id} -> {afterExplicit} ({string.Join(" | ", explicitId.Select(f => f.Describe()))}).");
        });
    }

    [Fact]
    public void ReorderDoesNotElectAnotherPointman()
    {
        WithFireteam((runner, moduleSet) =>
        {
            var leader = runner.State.Party[1];
            Assert.DoesNotContain(runner.Execute("lead 2", DeterministicRandom.Shared), f => f is RefusedFact);
            Assert.Same(leader, TacticsDomain.ActiveLeader(runner.State));
            Assert.DoesNotContain(runner.Execute("reorder 2 3", DeterministicRandom.Shared), f => f is RefusedFact);
            Assert.Equal(leader.Id, TacticsDomain.ActiveLeader(runner.State)?.Id);
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void CompanionFinishesActionDespiteReordering(bool reorder, bool reload)
    {
        WithFireteam((runner, moduleSet) =>
        {
            Character shooter = runner.State.Party[1];
            var random = DeterministicRandom.Shared;
            var started = runner.Execute($"act shotgun_fire {shooter.Id}", random);
            Assert.True(started.OfType<ActionPhaseFact>().Any(f => f.Actor == shooter.Id),
                $"Start failed {string.Join(" | ", started.Select(f => f.Describe()))}");
            var firstStep = runner.Advance(50, random);
            Assert.Contains(firstStep.OfType<ActionPhaseFact>(), f => f.Actor == shooter.Id && f.Phase == "commit" && f.StartMs == 50);
            if (reorder)
            {
                Assert.DoesNotContain(runner.Execute("reorder 2 3", random), f => f is RefusedFact);
            }

            ReadinessFact.Actor Read(CampaignRunner r)
            {
                return Assert.Single(Assert.Single(r.Execute($"ready {shooter.Id}", random).OfType<ReadinessFact>()).Actors);
            }

            var current = Read(runner);
            if (reload)
            {
                var set = moduleSet;
                List<ModuleDiagnostic> issues = [];
                CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "action.json", set, issues);
                Assert.Empty(issues);
                Assert.NotNull(state);
                runner = new CampaignRunner(set.Rules!, state) { SpatialBackend = runner.SpatialBackend };
            }
            var following = Read(runner);
            var after = runner.Advance(150, random);
            var phases = started.Concat(firstStep).Concat(after).OfType<ActionPhaseFact>()
                .Where(f => f.Actor == shooter.Id)
                .Select(f => $"{f.Phase}@{f.StartMs} ({f.Body})");
            Assert.True(current.Action == "ft-rules:shotgun_fire" && following.Action == "ft-rules:shotgun_fire",
                $"Action before reload = {current.Action ?? "none"} on {current.Body}, after = {following.Action ?? "none"} on {following.Body}. {string.Join(" | ", phases)}");
            Assert.True(after.OfType<ActionPhaseFact>().Any(f => f.Actor == shooter.Id && f.Phase == "effect" && f.StartMs == 100),
                $"Started {string.Join(" | ", started.Select(f => f.Describe()))}. Followed by {string.Join(" | ", after.Select(f => f.Describe()))}");
        });
    }

    [Fact]
    public void ReorderDoesNotSwapCompanionLocations()
    {
        WithFireteam((runner, moduleSet) =>
        {
            Character bravo = runner.State.Party[1];
            (double?, double?) Position()
            {
                var target = RustyTales.Core.Domains.Systemic.StimulusEngine.Resolve(runner, "character:" + bravo.Id)!;
                return (target.WorldX, target.WorldY);
            }
            var before = Position();
            Assert.NotNull(before.Item1);
            Assert.DoesNotContain(runner.Execute("reorder 2 3", DeterministicRandom.Shared), f => f is RefusedFact);
            Assert.Equal(before, Position());
        });
    }

    /// <summary>Out of its sight, a foe is where it was last seen: whoever holds stays and watches the place, whoever retreats stops at their distance from it (#12644).</summary>
    [Theory]
    [InlineData("\"do\": \"hold_range\", \"min\": 2, \"max\": 12", 0, true)]
    [InlineData("\"do\": \"hold_range\", \"min\": 2, \"max\": 4", 0, true)]
    [InlineData("\"do\": \"hold_range\", \"min\": 2, \"max\": 12", 40, true)]
    [InlineData("\"do\": \"retreat\", \"distance\": 9", 0, false)]
    public void AFoeOutOfSightIsWhereItWasLastSeen(string does, int hearing, bool stays)
    {
        const double retreats = 9, step = 6.0 * 0.15, still = 0.02;
        WithFireteam(
            (runner, _) =>
            {
                TacticsState tactics = TacticsDomain.StateOf(runner.State.Domains);
                SortedDictionary<string, TacticalBody> bodies = tactics.Areas[runner.State.Area.QualifiedId];
                (TacticalBody bravo, TacticalBody imp) = (bodies[Companion(runner, 1)], bodies["imp_1"]);
                runner.Execute("squad hold", DeterministicRandom.Shared);
                runner.Execute("wait 200ms", DeterministicRandom.Shared);
                Assert.Equal(("hold_post", "imp_1"), (bravo.Mind!.State, bravo.Mind.Target));

                // It is gone behind the end of the deck, farther off than anyone sees.
                (double seenX, double seenY) = (imp.X + 0.5, imp.Y + 0.5);
                imp.SetWorldPose(29.5, 13.5, 0, 270);
                if (hearing > 0)
                {
                    // They hear it where it is now.
                    (seenX, seenY) = (29.5, 13.5);
                }

                (double x, double y) = (bravo.WorldX!.Value, bravo.WorldY!.Value);
                double Off() => Math.Sqrt(Math.Pow(bravo.WorldX!.Value - seenX, 2) + Math.Pow(bravo.WorldY!.Value - seenY, 2));
                runner.Execute("wait 3s", DeterministicRandom.Shared);

                Assert.True(hearing > 0 || runner.State.Clock.ElapsedMs - bravo.Mind.SeenMs > 2500, "They still see it.");
                Assert.Equal(hearing > 0 ? 29 : (int)(seenX - 0.5), bravo.Mind.Seen!.Value.X);
                double went = Math.Sqrt(Math.Pow(bravo.WorldX!.Value - x, 2) + Math.Pow(bravo.WorldY!.Value - y, 2));
                if (stays)
                {
                    Assert.True(went < still, $"They hold, and went {went:F2} u to {bravo.WorldX:F2}, {bravo.WorldY:F2}.");
                    double toIt = ContinuousAreaConfig.NormalizeYaw(Math.Atan2(seenX - x, -(seenY - y)) * (180.0 / Math.PI));
                    Assert.Equal(toIt, bravo.Yaw!.Value, 1.0);
                }
                else
                {
                    Assert.InRange(Off(), retreats, retreats + step);
                }
            },
            rules => rules
                .Replace("\"hold_post\": {\n        \"do\": \"follow_party\"", $"\"hold_post\": {{\n        {does}", StringComparison.Ordinal)
                .Replace("\"think_ms\": 150,", $"\"think_ms\": 150, \"hearing\": {hearing},", StringComparison.Ordinal)
                .Replace("\"do\": \"chase\",\n        \"act\": \"imp_claw\"", "\"do\": \"alert\"", StringComparison.Ordinal));
    }

    /// <summary>Whoever was attacked keeps their range to who did it, wherever that is. Once that one is down they wait for the others, whom they only know of.</summary>
    [Fact]
    public void WhoeverWasAttackedKeepsTheirRangeOnlyToWhoDidIt() => WithFireteam(
        (runner, _) =>
        {
            const double comes = 1, still = 0.02;
            SortedDictionary<string, TacticalBody> bodies = TacticsDomain.StateOf(runner.State.Domains).Areas[runner.State.Area.QualifiedId];
            TacticalBody imp = bodies["imp_1"];
            runner.Execute("squad hold", DeterministicRandom.Shared);
            runner.Execute("wait 300ms", DeterministicRandom.Shared);
            imp.SetWorldPose(29.5, 13.5, 0, 270);
            (imp.Provoked, imp.ProvokedBy) = (true, runner.State.Party[1].Id);
            imp.Mind!.Target = Companion(runner, 1);
            Assert.True(Went() > comes, "It did not come for whoever attacked it.");
            Assert.Equal(Companion(runner, 1), imp.Mind.Target);

            runner.State.Party[1].Tracks["hp"].Current = 0m;
            runner.Execute("wait 300ms", DeterministicRandom.Shared);
            double went = Went();
            Assert.True(went < still, $"It went {went:F2} u for one who did nothing to it.");
            Assert.NotEqual(Companion(runner, 1), imp.Mind.Target);

            double Went()
            {
                (double x, double y) = (imp.WorldX!.Value, imp.WorldY!.Value);
                runner.Execute("wait 1s", DeterministicRandom.Shared);
                return Math.Sqrt(Math.Pow(imp.WorldX!.Value - x, 2) + Math.Pow(imp.WorldY!.Value - y, 2));
            }
        },
        rules => rules
            .Replace("\"sight\": 16,\n        \"view\": \"around\",\n        \"start\": \"chase\"", "\"sight\": 3,\n        \"view\": \"around\",\n        \"start\": \"chase\"", StringComparison.Ordinal)
            .Replace("\"do\": \"chase\",\n        \"act\": \"imp_claw\"", "\"do\": \"hold_range\", \"min\": 2, \"max\": 4", StringComparison.Ordinal));

    /// <summary>Companions running the built-in follow behavior save and reload with zero dropped-mind warnings and identical save JSON (#12674).</summary>
    [Fact]
    public void DefaultFollowCompanionSavesAndLoadsWithoutWarning()
    {
        using TempModules scratch = new();
        string campDir = WriteFireteamFixture(scratch, withEnemy: true);
        string campPath = Path.Combine(campDir, "defs.json");
        string before = File.ReadAllText(campPath);
        string withoutDefault = before.Replace("      \"default_behavior\": \"ft-rules:fireteam_ai\",\n", string.Empty, StringComparison.Ordinal);
        Assert.NotEqual(before, withoutDefault);
        File.WriteAllText(campPath, withoutDefault);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics));

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = StartCampaign(set, 42, new EngineSpatialBackend(engine.Spatial));
            string saved;
            string bravoId;
            string? rememberedTarget;
            (int X, int Y)? rememberedSeen;
            try
            {
                runner.Execute("wait 300ms", DeterministicRandom.Shared);
                bravoId = Companion(runner, 1);
                TacticalBody bravo = TacticsDomain.StateOf(runner.State.Domains).Areas[runner.State.Area.QualifiedId][bravoId];
                Assert.NotNull(bravo.Mind);
                Assert.Equal("follow", bravo.Mind!.State);
                rememberedTarget = bravo.Mind.Target;
                rememberedSeen = bravo.Mind.Seen;
                saved = SaveFile.ToJson(runner.State, set);
            }
            finally
            {
                runner.DisposeSpatial();
            }

            List<ModuleDiagnostic> problems = [], warnings = [];
            CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "save.json", set, problems, warnings);
            Assert.True(loaded is not null && problems.Count == 0, string.Join("\n", problems.Select(p => p.Message)));
            Assert.Empty(warnings);

            TacticalBody loadedBravo = TacticsDomain.StateOf(loaded!.Domains).Areas[loaded.Area.QualifiedId][bravoId];
            Assert.NotNull(loadedBravo.Mind);
            Assert.Equal("follow", loadedBravo.Mind!.State);
            Assert.Equal(rememberedTarget, loadedBravo.Mind.Target);
            Assert.Equal(rememberedSeen, loadedBravo.Mind.Seen);
            Assert.Equal(saved, SaveFile.ToJson(loaded, set));

            // A stale non-follow state on a companion without default_behavior is still dropped with a warning.
            JsonNode mutated = JsonNode.Parse(saved)!;
            JsonObject bravoEntry = Assert.Single(Within(mutated), node => node.ContainsKey(bravoId))[bravoId]!.AsObject();
            bravoEntry["mind"]!["state"] = "stale_state";
            List<ModuleDiagnostic> staleProblems = [], staleWarnings = [];
            CampaignState? staleLoaded = SaveFile.Read(Encoding.UTF8.GetBytes(mutated.ToJsonString()), "stale.json", set, staleProblems, staleWarnings);
            Assert.True(staleLoaded is not null && staleProblems.Count == 0, string.Join("\n", staleProblems.Select(p => p.Message)));
            Assert.Single(staleWarnings);
            Assert.Null(TacticsDomain.StateOf(staleLoaded!.Domains).Areas[staleLoaded.Area.QualifiedId][bravoId].Mind);

            static IEnumerable<JsonObject> Within(JsonNode? node) => node switch
            {
                JsonObject fields => fields.SelectMany(field => Within(field.Value)).Prepend(fields),
                JsonArray items => items.SelectMany(Within),
                _ => [],
            };
        });
    }

    private static void WithFireteam(Action<CampaignRunner, ModuleSet> run, Func<string, string>? rewrite = null)
    {
        using TempModules scratch = new();
        string dir = WriteFireteamFixture(scratch, withEnemy: true);
        if (rewrite is not null)
        {
            string path = Path.Combine(scratch.Root, "ft-rules", "defs.json");
            string rules = File.ReadAllText(path), changed = rewrite(rules);
            Assert.NotEqual(rules, changed);
            File.WriteAllText(path, changed);
        }

        ModuleSet set = ModuleLoader.Load(dir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics));
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = StartCampaign(set, 42, new EngineSpatialBackend(engine.Spatial));
            try
            {
                run(runner, set);
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }


    private static string Companion(CampaignRunner runner, int partyIndex) => TacticsArea.CompanionBodyId(runner.State.Party[partyIndex].Id);

    private static CampaignRunner StartCampaign(ModuleSet set, ulong seed, ISpatialBackend? spatial = null)
    {
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        List<Character> party = CampaignRunner.StartingParty(rules, campaign)!;
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, party, seed))
        {
            SpatialBackend = spatial,
        };
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static string WriteFireteamFixture(TempModules scratch, bool withEnemy)
    {
        WriteModule(scratch, "ft-rules", "ruleset",
            """
            [
              { "type": "attribute", "id": "aim", "name": "Aim", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "armor", "name": "Armor", "min": 0, "max": "100" },
              { "type": "track", "id": "hp", "name": "HP", "min": 0, "max": "100", "from_levels": true },
              { "type": "currency", "id": "credits", "name": "Credits" },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["aim"], "method": "roll", "attribute_roll": "12" },
              { "type": "class", "id": "trooper", "name": "Trooper", "levels": [{ "xp": 0, "hp": "100" }] },
              { "type": "combat", "id": "ft_combat", "name": "Fireteam Combat", "round_seconds": 6, "budget": [{ "id": "act", "per_turn": 1 }], "track": "hp", "initiative": "1d20", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "defeated": "self.hp <= 0", "dead": "never" },
              { "type": "item", "id": "pistol", "name": "Sidearm", "kind": "weapon", "tags": ["pistol"], "cost": 10, "currency": "credits", "weight": 1 },
              { "type": "item", "id": "shotgun", "name": "Combat Shotgun", "kind": "weapon", "tags": ["shotgun"], "cost": 25, "currency": "credits", "weight": 2 },
              { "type": "item", "id": "plasma", "name": "Plasma Rifle", "kind": "weapon", "tags": ["plasma"], "cost": 50, "currency": "credits", "weight": 3 },
              {
                "type": "timed_action",
                "id": "pistol_fire",
                "name": "Pistol Shot",
                "uses": "pistol",
                "windup_ms": "50",
                "commit_ms": "50",
                "effect_ms": "50",
                "recovery_ms": "150",
                "target": { "shape": "line", "range": 14, "sight": true },
                "hit": [{ "op": "damage", "track": "hp", "amount": "12" }]
              },
              {
                "type": "timed_action",
                "id": "shotgun_fire",
                "name": "Shotgun Blast",
                "uses": "shotgun",
                "windup_ms": "50",
                "commit_ms": "50",
                "effect_ms": "50",
                "recovery_ms": "200",
                "target": { "shape": "line", "range": 12, "sight": true },
                "hit": [{ "op": "damage", "track": "hp", "amount": "24" }]
              },
              {
                "type": "timed_action",
                "id": "plasma_fire",
                "name": "Plasma Bolt",
                "uses": "plasma",
                "windup_ms": "50",
                "commit_ms": "50",
                "effect_ms": "50",
                "recovery_ms": "200",
                "target": { "shape": "line", "range": 16, "sight": true },
                "hit": [{ "op": "damage", "track": "hp", "amount": "20" }]
              },
              {
                "type": "timed_action",
                "id": "imp_claw",
                "name": "Claw",
                "windup_ms": "150",
                "commit_ms": "50",
                "effect_ms": "50",
                "recovery_ms": "300",
                "target": { "shape": "line", "range": 10, "sight": true },
                "hit": [{ "op": "damage", "track": "hp", "amount": "15" }]
              },
              {
                "type": "character",
                "id": "imp",
                "name": "Imp",
                "vitals": { "tracks": { "hp": "60" } },
                "combat": { "xp": 50 }
              },
              {
                "type": "body",
                "id": "marine_body",
                "name": "Trooper",
                "faction": "party",
                "step_ms": 220,
                "move_speed": 6.0,
                "radius": 0.4,
                "height": 1.8,
                "actions": ["pistol_fire", "shotgun_fire", "plasma_fire"]
              },
              {
                "type": "body",
                "id": "imp_body",
                "name": "Imp",
                "faction": "demons",
                "step_ms": 300,
                "move_speed": 3.5,
                "radius": 0.45,
                "height": 1.8,
                "actions": ["imp_claw"]
              },
              {
                "type": "tactical_behavior",
                "id": "fireteam_ai",
                "name": "Fireteam AI",
                "think_ms": 150,
                "sight": 16,
                "view": "around",
                "start": "follow",
                "states": {
                  "follow": {
                    "do": "follow_party",
                    "follow_min": 0.5,
                    "catchup_dist": 3.0,
                    "max_leash": 10.0,
                    "separation": 0.85,
                    "to": [
                      { "state": "hold_post", "when": "behavior.squad_stance == 'hold'" }
                    ]
                  },
                  "hold_post": {
                    "do": "follow_party",
                    "to": [
                      { "state": "follow", "when": "behavior.squad_stance != 'hold' and behavior.dist_to_leader >= 0" }
                    ]
                  }
                }
              },
              {
                "type": "tactical_behavior",
                "id": "imp_ai",
                "name": "Imp AI",
                "think_ms": 250,
                "sight": 16,
                "view": "around",
                "start": "chase",
                "states": {
                  "chase": {
                    "do": "chase",
                    "act": "imp_claw"
                  }
                }
              }
            ]
            """);

        scratch.Module("ft-art", "assets");

        string enemyBodyJson = withEnemy
            ? """
                  ,
                  {
                    "id": "imp_1",
                    "body": "ft-rules:imp_body",
                    "pos": [12.0, 6.0, 0.0],
                    "yaw": 270,
                    "behavior": "ft-rules:imp_ai",
                    "members": [{ "character": "ft-rules:imp", "count": 1 }]
                  }
            """
            : "";

        string campDir = WriteModule(scratch, "ft-camp", "campaign",
            $$"""
            [
              {
                "type": "character",
                "id": "alpha",
                "name": "Alpha",
                "vitals": { "tracks": { "hp": { "current": 100, "max": 100 }, "armor": { "current": 50, "max": 100 } } },
                "stats": { "aim": 14 },
                "progression": {
                  "creation": "ft-rules:standard",
                  "levels": [{ "class": "ft-rules:trooper", "gain": 100 }],
                  "experience": 0
                },
                "belongings": { "balances": { "credits": 0 }, "equipment": ["ft-rules:pistol"] }
              },
              {
                "type": "character",
                "id": "bravo",
                "name": "Bravo",
                "vitals": { "tracks": { "hp": { "current": 100, "max": 100 }, "armor": { "current": 50, "max": 100 } } },
                "stats": { "aim": 14 },
                "progression": {
                  "creation": "ft-rules:standard",
                  "levels": [{ "class": "ft-rules:trooper", "gain": 100 }],
                  "experience": 0
                },
                "belongings": { "balances": { "credits": 0 }, "equipment": ["ft-rules:shotgun"] }
              },
              {
                "type": "character",
                "id": "charlie",
                "name": "Charlie",
                "vitals": { "tracks": { "hp": { "current": 100, "max": 100 }, "armor": { "current": 50, "max": 100 } } },
                "stats": { "aim": 14 },
                "progression": {
                  "creation": "ft-rules:standard",
                  "levels": [{ "class": "ft-rules:trooper", "gain": 100 }],
                  "experience": 0
                },
                "belongings": { "balances": { "credits": 0 }, "equipment": ["ft-rules:plasma"] }
              },
              { "type": "character", "id": "cook", "name": "Cook", "position": { "area": "hangar", "pos": [20.0, 3.0, 0.0] } },
              { "type": "event", "id": "racket", "kind": "observe", "fault": "custom" },
              { "type": "event", "id": "call_cook", "kind": "set_position", "character": "ft-camp.cook", "position": {} },
              {
                "type": "area",
                "id": "hangar",
                "name": "Hangar Deck",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, -1], "max": [30, 14, 6] },
                  "walk_speed": 6.0,
                  "eye_height": 1.4,
                  "controls": "fps",
                  "geometry": { "floor_z": 0.0 },
                  "reticle": { "reach": 4.0, "cone_angle": 45, "elevation_tolerance": 55, "scan_radius": 14 }
                },
                "entries": {
                  "start": { "at": [6, 6], "facing": "east", "pos": [6.0, 6.0, 0.0], "yaw": 90, "pitch": 0 }
                }
              },
              {
                "type": "tactics",
                "id": "hangar_tactics",
                "area": "hangar",
                "companions": {
                  "enabled": true,
                  "default_behavior": "ft-rules:fireteam_ai",
                  "body": "ft-rules:marine_body",
                  "slots": [[-1.1, 1.5], [1.1, 1.5], [0.0, 2.5]]
                },
                "factions": {
                  "party": { "hostile_to": ["demons"] },
                  "demons": { "hostile_to": ["party"] }
                },
                "bodies": [
                  { "id": "party", "body": "ft-rules:marine_body", "party": true }{{enemyBodyJson}}
                ]
              },
              {
                "type": "campaign",
                "id": "ft_camp",
                "name": "Fireteam Test",
                "start": { "area": "hangar", "entry": "start" },
                "clock": { "step_ms": 50, "mode": "real_time" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["alpha", "bravo", "charlie"]
              }
            ]
            """,
            requires: ["ft-rules", "ft-art"]);

        return campDir;
    }

    private static string WriteModule(TempModules scratch, string id, string kind, string definitionsJson, string[]? requires = null)
    {
        string reqJson = requires is { Length: > 0 }
            ? string.Join(", ", requires.Select(r => TempModules.Require(r, "*")))
            : "";
        string dir = scratch.Module(id, kind, requires: reqJson);
        scratch.Write($"{id}/defs.json", definitionsJson);
        return dir;
    }
}
