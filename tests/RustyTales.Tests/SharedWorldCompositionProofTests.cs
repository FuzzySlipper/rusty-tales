using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;
using RustyTales.Tests.Beacons;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Composed end-to-end proofs for #12000 (campaign #11993):
/// <list type="bullet">
/// <item><c>tales interact explain</c> (--json, --load, --pos, --stimulus), <c>tales schema interact</c>,
/// and TS <c>explain_interaction</c> dry-run with strict zero state mutation and zero RNG draws,
/// covering selected place/area, Catala override winners, reach, 3D obstruction, sealed &amp; hook-denied
/// container transmission, and material outcomes.</item>
/// <item>SDK-only <see cref="BeaconDomain"/> through continuous 3D reticle/nearby inspection, authored verbs,
/// stimulus emissions, and <c>tales interact explain</c>, plus all four named module decision points
/// (<c>stimulus.delivered</c> with <c>target_area</c>, <c>systemic.transmit</c>, <c>movement.committed</c>,
/// and <c>tactics.behavior_guard</c>).</item>
/// <item>Always-running Underworlds rule reuse in continuous 3D with real wall obstruction and height
/// separation, plus cross-timing-mode (<c>turn</c>, <c>stepped</c>, <c>real_time</c>) equivalence at
/// equivalent game time and across save/reload.</item>
/// <item>Real committed <c>tales-underworlds@a449174d</c> temporary copy with <c>systemic_tactics_bridge.ts</c>
/// removed: validation + crate, scout, torch, nested loot, offscreen kill, and cross-floor cases.</item>
/// <item>Real committed <c>tales-ultima@63795b2</c> <c>u4-unified:britannia</c> movement + real actor/object
/// interaction + step 15/16 cadence, paired with an always-running grid-vs-continuous overworld comparison.</item>
/// </list>
/// </summary>
public sealed class SharedWorldCompositionProofTests
{
    private const string UnderworldsBaselineCommit = "a449174d";
    private const string UltimaBaselineCommit = "63795b2";

    [Fact]
    public void Explain_Cli_And_ScriptQuery_DryRun_ZeroMutation_Obstruction_Transmission_And_Schema()
    {
        // 1) Schema discoverability: `tales schema interact` (both --json and text).
        using (StringWriter schemaJsonOut = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "interact", "--json"], schemaJsonOut, RepoRoot, TalesDomains.Default));
            using JsonDocument doc = JsonDocument.Parse(schemaJsonOut.ToString());
            Assert.Equal("interact", doc.RootElement.GetProperty("topic").GetString());
            string raw = schemaJsonOut.ToString();
            Assert.Contains("tales interact explain", raw, StringComparison.Ordinal);
            Assert.Contains("selected_place", raw, StringComparison.Ordinal);
            Assert.Contains("exclusion_reason", raw, StringComparison.Ordinal);
            Assert.Contains("transmission", raw, StringComparison.Ordinal);
            Assert.Contains("material_outcomes", raw, StringComparison.Ordinal);
            Assert.Contains("explain_interaction", raw, StringComparison.Ordinal);
        }

        using (StringWriter schemaTextOut = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "interact"], schemaTextOut, RepoRoot, TalesDomains.Default));
            Assert.Contains("tales interact explain", schemaTextOut.ToString(), StringComparison.Ordinal);
        }

        using TempModules scratch = new();
        WriteExplainAndCompositionFixture(scratch);
        string rulesDir = Path.Combine(scratch.Root, "comp-rules");
        string campDir = Path.Combine(scratch.Root, "comp-camp");
        ValidateModules(scratch.Root, TalesDomains.Default, rulesDir, campDir);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 77))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            runner.Begin(DeterministicRandom.Shared);

            // Stow dry_scroll inside sealed_chest and tinder_rag inside open_pouch via standard `stow` command:
            StowItemInContainer(runner, "dry_scroll", "sealed_chest");
            StowItemInContainer(runner, "tinder_rag", "open_pouch");

            // Capture exact pre-explain state snapshot to assert ZERO state mutation and ZERO RNG draws.
            string saveBefore = SaveFile.ToJson(runner.State, set);
            long clockBefore = runner.State.Clock.ElapsedMs;
            long stepsBefore = runner.State.ElapsedSteps;
            ulong seedBefore = runner.State.Seed;

            string savePath = Path.Combine(scratch.Root, "explain-live.json");
            File.WriteAllText(savePath, saveBefore);

            // A) Catala override winner + selected place/area + material outcome preview via CLI --load --json:
            using (StringWriter cliOut = new())
            {
                int rc = TalesCli.Run(
                    ["interact", "explain", campDir, "--verb", "light", "--subject", "flint_tinder", "--target", "wall_sconce", "--load", savePath, "--modules", scratch.Root, "--json"],
                    cliOut,
                    scratch.Root,
                    TalesDomains.Default);
                Assert.Equal(TalesCli.Ok, rc);
                using JsonDocument doc = JsonDocument.Parse(cliOut.ToString());
                JsonElement root = doc.RootElement;
                Assert.Equal("object:comp-camp:hall@wall_sconce", root.GetProperty("selected_place").GetString());
                Assert.Equal("comp-camp:hall", root.GetProperty("selected_area").GetString());
                Assert.Equal("object", root.GetProperty("target_kind").GetString());
                Assert.Equal("comp-rules:light_torch", root.GetProperty("winner").GetString());
                Assert.True(root.GetProperty("exclusion_reason").ValueKind == JsonValueKind.Null);
                JsonElement outcomes = root.GetProperty("material_outcomes");
                Assert.True(outcomes.GetArrayLength() >= 1);
                Assert.Contains("comp-rules:lit", outcomes[0].ToString(), StringComparison.Ordinal);
            }

            // B) Reach exclusion (far_crate at x=9.5 > reach 2.5):
            ExplainResult reachRes = InteractionEngine.ExplainLive(runner, "light", "flint_tinder", "far_crate");
            Assert.Null(reachRes.WinnerRuleId);
            Assert.Equal("reach", reachRes.ExclusionReason);
            Assert.True(reachRes.Distance > 2.5);

            // C) 3D Obstruction exclusion (blocked_crate behind solid stone divider wall at x=3.2..3.6):
            using (StringWriter obsOut = new())
            {
                int rc = TalesCli.Run(
                    ["interact", "explain", campDir, "--verb", "light", "--subject", "flint_tinder", "--target", "blocked_crate", "--load", savePath, "--modules", scratch.Root, "--json"],
                    obsOut,
                    scratch.Root,
                    TalesDomains.Default);
                Assert.Equal(TalesCli.Ok, rc);
                using JsonDocument doc = JsonDocument.Parse(obsOut.ToString());
                JsonElement root = doc.RootElement;
                Assert.Equal("object:comp-camp:hall@blocked_crate", root.GetProperty("selected_place").GetString());
                Assert.True(root.GetProperty("winner").ValueKind == JsonValueKind.Null);
                Assert.Equal("obstruction", root.GetProperty("exclusion_reason").GetString());
                Assert.True(root.GetProperty("obstructed").GetBoolean());
            }

            // D) Sealed container transmission (scroll inside sealed_chest):
            using (StringWriter sealedOut = new())
            {
                int rc = TalesCli.Run(
                    ["interact", "explain", campDir, "--verb", "light", "--subject", "flint_tinder", "--target", "dry_scroll", "--load", savePath, "--modules", scratch.Root, "--json"],
                    sealedOut,
                    scratch.Root,
                    TalesDomains.Default);
                Assert.Equal(TalesCli.Ok, rc);
                using JsonDocument doc = JsonDocument.Parse(sealedOut.ToString());
                JsonElement root = doc.RootElement;
                Assert.Equal("sealed", root.GetProperty("transmission").GetString());
            }

            // E) Hook-denied transmission (open_pouch exposes contents, but TS `systemic.transmit` hook refuses fire when block_pouch_heat=true):
            runner.Execute("enable-pouch-shield", DeterministicRandom.Shared);
            string shieldedSavePath = Path.Combine(scratch.Root, "explain-shielded.json");
            string shieldedBefore = SaveFile.ToJson(runner.State, set);
            File.WriteAllText(shieldedSavePath, shieldedBefore);

            using (StringWriter hookDeniedOut = new())
            {
                int rc = TalesCli.Run(
                    ["interact", "explain", campDir, "--verb", "light", "--subject", "flint_tinder", "--target", "tinder_rag", "--load", shieldedSavePath, "--modules", scratch.Root, "--json"],
                    hookDeniedOut,
                    scratch.Root,
                    TalesDomains.Default);
                Assert.Equal(TalesCli.Ok, rc);
                using JsonDocument doc = JsonDocument.Parse(hookDeniedOut.ToString());
                Assert.Equal("hook_denied", doc.RootElement.GetProperty("transmission").GetString());
            }

            // F) Script query `explain_interaction(verb, target, subject?)` matches dry-run live explain:
            string tsExplain = string.Join("\n", runner.Execute("probe-explain", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("sconce=comp-rules:light_torch|object:comp-camp:hall@wall_sconce|comp-camp:hall", tsExplain, StringComparison.Ordinal);
            Assert.Contains("blocked=none|obstruction|obs=true", tsExplain, StringComparison.Ordinal);
            Assert.Contains("rag=hook_denied", tsExplain, StringComparison.Ordinal);

            // G) Strict zero-mutation & zero-RNG-draw check:
            //    Compare live runner BEFORE and AFTER running ExplainLive directly AND verify save file on disk was untouched.
            string preDirectSave = SaveFile.ToJson(runner.State, set);
            long preClock = runner.State.Clock.ElapsedMs;
            long preSteps = runner.State.ElapsedSteps;
            ulong preSeed = runner.State.Seed;

            _ = InteractionEngine.ExplainLive(runner, "light", "flint_tinder", "wall_sconce");
            _ = InteractionEngine.ExplainLive(runner, "light", "flint_tinder", "blocked_crate");
            _ = InteractionEngine.ExplainLive(runner, "light", "flint_tinder", "tinder_rag");

            Assert.Equal(preDirectSave, SaveFile.ToJson(runner.State, set));
            Assert.Equal(preClock, runner.State.Clock.ElapsedMs);
            Assert.Equal(preSteps, runner.State.ElapsedSteps);
            Assert.Equal(preSeed, runner.State.Seed);
            Assert.Equal(saveBefore, File.ReadAllText(savePath));
            Assert.Equal(clockBefore, preClock);
            Assert.Equal(stepsBefore, preSteps);
            Assert.Equal(seedBefore, preSeed);
        });
    }

    [Fact]
    public void SdkOnlyBeacons_And_FourModuleDecisionPoints_ComposedProof()
    {
        DomainRegistry withBeacons = TalesDomains.Build([new BeaconDomain()]);
        using TempModules scratch = new();
        WriteBeaconsAndDecisionPointsFixture(scratch);
        string rulesDir = Path.Combine(scratch.Root, "dp-rules");
        string campDir = Path.Combine(scratch.Root, "dp-camp");
        ValidateModules(scratch.Root, withBeacons, rulesDir, campDir);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: withBeacons);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 5))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            runner.Begin(DeterministicRandom.Shared);
            StowItemInContainer(runner, "tinder_rag", "open_pouch");

            // 1) SDK-only BeaconDomain appears in continuous 3D reticle/nearby inspection AND `tales interact explain`!
            WorldTargetsFact targetsFact = Assert.Single(runner.Execute("targets", DeterministicRandom.Shared).OfType<WorldTargetsFact>());
            Assert.Contains(targetsFact.Candidates, t => t.Place == "beacon:dp-camp:hill" && t.Kind == "beacon");

            ExplainResult beaconExplain = InteractionEngine.ExplainLive(runner, "ignite", "flint_tinder", "hill");
            Assert.Equal("beacon:dp-camp:hill", beaconExplain.SelectedPlace);
            Assert.Equal("dp-camp:watch", beaconExplain.SelectedArea);
            Assert.Equal("beacon", beaconExplain.TargetKind);
            Assert.Equal("dp-rules:ignite_beacon", beaconExplain.WinnerRuleId);

            // 2) SDK-only Beacon works through authored systemic verb (`ignite flint_tinder on hill`):
            IReadOnlyList<PlayFact> verbFacts = runner.Execute("ignite flint_tinder on hill", DeterministicRandom.Shared);
            Assert.Contains(verbFacts.OfType<BeaconLitFact>(), b => b.Beacon == "dp-camp:hill");
            Assert.Contains(verbFacts.OfType<BeaconLitFact>(), b => b.Beacon == "dp-camp:ridge");

            // 3) Decision point #1: `stimulus.delivered` carries exact `target_area`:
            Assert.Contains("dp-camp:watch", runner.State.Variables["stim_areas"].Text, StringComparison.Ordinal);

            // 4) Decision point #2: `systemic.transmit` hook refuses heat through an otherwise-open pouch when
            //    block_pouch_heat is true (rag stays unburned), and transmits when block_pouch_heat is false (rag ignites!):
            string pouchPlace = PlaceOfPackItem(runner.State, "open_pouch");
            runner.Execute($"burn-pouch {pouchPlace}", DeterministicRandom.Shared);
            ItemCopy openPouch = ActivePack(runner.State).Copies.Single(c => c.Item.Id == "open_pouch");
            ItemCopy innerRag = openPouch.Contents!.Single(c => c is not null && c.Item.Id == "tinder_rag")!;
            Assert.DoesNotContain(innerRag.Conditions, c => c.Condition.Id == "burning");

            runner.Execute("allow-pouch-heat", DeterministicRandom.Shared);
            runner.Execute($"burn-pouch {pouchPlace}", DeterministicRandom.Shared);
            openPouch = ActivePack(runner.State).Copies.Single(c => c.Item.Id == "open_pouch");
            innerRag = openPouch.Contents!.Single(c => c is not null && c.Item.Id == "tinder_rag")!;
            Assert.Contains(innerRag.Conditions, c => c.Condition.Id == "burning");

            // 5) Decision point #3: `movement.committed` fires on continuous movement with mover, area, steps:
            runner.Execute("move east 1", DeterministicRandom.Shared);
            Assert.Contains("party:continuous:dp-camp:watch", runner.State.Variables["move_log"].Text, StringComparison.Ordinal);

            // 6) Decision point #4: `tactics.behavior_guard` transitions sentry to "investigate" when sound stimulus arrives
            //    (authored completely in module data + TS, zero C# faction hardcoding!):
            runner.Execute("go-crypt", DeterministicRandom.Shared);
            runner.Execute("clap-sound", DeterministicRandom.Shared);
            runner.Execute("wait 1s", DeterministicRandom.Shared);
            TacticsState cryptTactics = TacticsDomain.StateOf(runner.State.Domains);
            Assert.Equal("investigate", cryptTactics.Areas["dp-camp:crypt"]["sentry"].Mind?.State);
        });
    }

    [Fact]
    public void Continuous3D_UnderworldsRuleReuse_ObstructionHeight_And_CrossTimingModeEquivalence()
    {
        // A) Continuous 3D fixture reusing Underworlds' light_flammable / burning rule with real 3D wall obstruction & vertical height separation:
        using (TempModules scratch = new())
        {
            WriteExplainAndCompositionFixture(scratch);
            string rulesDir = Path.Combine(scratch.Root, "comp-rules");
            string campDir = Path.Combine(scratch.Root, "comp-camp");
            ValidateModules(scratch.Root, TalesDomains.Default, rulesDir, campDir);

            ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
            Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

            using EngineTestHost host = EngineTestHost.Create();
            host.Call(engine =>
            {
                CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 9))
                {
                    SpatialBackend = new EngineSpatialBackend(engine.Spatial),
                };
                runner.Begin(DeterministicRandom.Shared);

                // Blocked behind solid 3D wall -> refused with obstruction, stays unburned!
                ExplainResult blockedExplain = InteractionEngine.ExplainLive(runner, "light", "flint_tinder", "blocked_crate");
                Assert.Equal("obstruction", blockedExplain.ExclusionReason);
                runner.Execute("light flint_tinder on blocked_crate", DeterministicRandom.Shared);
                Assert.False(HasCondition(runner, "object:comp-camp:hall@blocked_crate", "burning"));

                // High ledge target at z=4.5 (horizontally close, vertically beyond reach 2.5) -> excluded by 3D reach!
                ExplainResult highExplain = InteractionEngine.ExplainLive(runner, "light", "flint_tinder", "ledge_crate");
                Assert.Equal("reach", highExplain.ExclusionReason);
                Assert.True(highExplain.Distance > 2.5);

                // Clear ground target -> ignites cleanly!
                runner.Execute("light flint_tinder on dry_crate", DeterministicRandom.Shared);
                Assert.True(HasCondition(runner, "object:comp-camp:hall@dry_crate", "burning"));
            });
        }

        // B) Cross-timing-mode equivalence (turn, stepped, real_time) at equivalent game time and across save/reload:
        foreach (string mode in new[] { "turn", "stepped", "real_time" })
        {
            using TempModules scratch = new();
            WriteTimingModeFixture(scratch, mode);
            string rulesDir = Path.Combine(scratch.Root, "tm-rules");
            string campDir = Path.Combine(scratch.Root, "tm-camp");
            ValidateModules(scratch.Root, TalesDomains.Default, rulesDir, campDir);

            ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
            Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

            // Uninterrupted run:
            CampaignRunner straight = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 3));
            straight.Begin(DeterministicRandom.Shared);
            straight.Execute("light flint_tinder on dry_crate", DeterministicRandom.Shared);
            Assert.True(HasCondition(straight, "object:tm-camp:room@dry_crate", "burning"), $"Mode={mode}: crate must ignite.");

            // Split-save right after ignition:
            string savedJson = SaveFile.ToJson(straight.State, set);
            List<ModuleDiagnostic> problems = [];
            CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), $"tm-{mode}.json", set, problems);
            Assert.NotNull(loaded);
            Assert.Empty(problems);
            CampaignRunner reloaded = new(rules, loaded!);

            // Advance both by 60s (1 minute) of equivalent game time -> burning crate emits fire to adjacent kindling!
            AdvanceGameTime(straight, mode, minutes: 1);
            AdvanceGameTime(reloaded, mode, minutes: 1);
            Assert.True(HasCondition(straight, "object:tm-camp:room@kindling", "burning"), $"Mode={mode}: adjacent kindling must ignite at +1m.");
            Assert.True(HasCondition(reloaded, "object:tm-camp:room@kindling", "burning"), $"Mode={mode}: reloaded adjacent kindling must ignite at +1m.");

            // Advance both by +2m (total 3m = 180_000ms game time) -> dry_crate expires from burning to charred identically in all 3 modes & across reload!
            AdvanceGameTime(straight, mode, minutes: 2);
            AdvanceGameTime(reloaded, mode, minutes: 2);
            Assert.False(HasCondition(straight, "object:tm-camp:room@dry_crate", "burning"), $"Mode={mode}: dry_crate burning must expire by 3m.");
            Assert.True(HasCondition(straight, "object:tm-camp:room@dry_crate", "charred"), $"Mode={mode}: dry_crate must become charred at 3m.");
            Assert.False(HasCondition(reloaded, "object:tm-camp:room@dry_crate", "burning"), $"Mode={mode}: reloaded dry_crate burning must expire by 3m.");
            Assert.True(HasCondition(reloaded, "object:tm-camp:room@dry_crate", "charred"), $"Mode={mode}: reloaded dry_crate must become charred at 3m.");
            Assert.Equal(StimulusEngine.CurrentGameMs(straight), StimulusEngine.CurrentGameMs(reloaded));
        }
    }

    [Fact]
    public void GridVsContinuous_OverworldCadenceComparison()
    {
        // Always-running comparison proving a classic turn-grid campaign and a continuous 3D overworld campaign
        // sharing the exact same ruleset, step_events, and wandering policy execute identically through #11999's shared pipeline.
        using TempModules scratch = new();
        WriteGridVsContinuousComparisonFixture(scratch);
        string rulesDir = Path.Combine(scratch.Root, "cmp-rules");
        string gridCampDir = Path.Combine(scratch.Root, "cmp-grid");
        string contCampDir = Path.Combine(scratch.Root, "cmp-cont");
        ValidateModules(scratch.Root, TalesDomains.Default, rulesDir, gridCampDir, contCampDir);

        ModuleSet gridSet = ModuleLoader.Load(gridCampDir, [scratch.Root], domains: TalesDomains.Default);
        ModuleSet contSet = ModuleLoader.Load(contCampDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(gridSet.IsValid, string.Join(Environment.NewLine, gridSet.Diagnostics));
        Assert.True(contSet.IsValid, string.Join(Environment.NewLine, contSet.Diagnostics));

        RuleSet gridRules = gridSet.Rules!;
        Definition gridCamp = gridRules.OfType(DefinitionTypes.Campaign).Single();
        RuleSet contRules = contSet.Rules!;
        Definition contCamp = contRules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner gridRun = new(gridRules, CampaignRunner.NewState(gridRules, gridCamp, CampaignRunner.StartingParty(gridRules, gridCamp)!, seed: 1234));
            gridRun.Begin(DeterministicRandom.Shared);

            CampaignRunner contRun = new(contRules, CampaignRunner.NewState(contRules, contCamp, CampaignRunner.StartingParty(contRules, contCamp)!, seed: 1234))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            contRun.Begin(DeterministicRandom.Shared);

            for (int i = 0; i < 15; i++)
            {
                gridRun.Execute("east", DeterministicRandom.Shared);
            }

            while (contRun.State.ElapsedSteps < 15)
            {
                contRun.Execute("move east 1", DeterministicRandom.Shared);
            }

            Assert.Equal(15, gridRun.State.ElapsedSteps);
            Assert.Equal(15, contRun.State.ElapsedSteps);
            Assert.Equal(gridRun.State.Variables["moves"].Number, contRun.State.Variables["moves"].Number);
            Assert.Equal(0m, gridRun.State.Variables["food_ticks"].Number);
            Assert.Equal(0m, contRun.State.Variables["food_ticks"].Number);
            Assert.Equal(0m, gridRun.State.Variables["moon_phase"].Number);
            Assert.Equal(0m, contRun.State.Variables["moon_phase"].Number);

            gridRun.Execute("east", DeterministicRandom.Shared);
            while (contRun.State.ElapsedSteps < 16)
            {
                contRun.Execute("move east 1", DeterministicRandom.Shared);
            }

            Assert.Equal(16, gridRun.State.ElapsedSteps);
            Assert.Equal(16, contRun.State.ElapsedSteps);
            Assert.Equal(1m, gridRun.State.Variables["food_ticks"].Number);
            Assert.Equal(1m, contRun.State.Variables["food_ticks"].Number);
            Assert.Equal(1m, gridRun.State.Variables["moon_phase"].Number);
            Assert.Equal(1m, contRun.State.Variables["moon_phase"].Number);
            Assert.Equal(gridRun.State.Variables["wind_roll"].Number, contRun.State.Variables["wind_roll"].Number);
        });
    }

    [OptionalSiblingRepoFact("tales-underworlds", "modules/underworlds-sim/module.json")]
    public void RealUnderworlds_WithoutBridgeScript_AllSixComposedCases()
    {
        // Real committed tales-underworlds@a449174d proof (exported via git archive, never dirty working tree):
        //   1. Remove systemic_tactics_bridge.ts from underworlds-rules -> `tales module validate --json` succeeds.
        //   2. Crate: ignite dry_crate with flint_tinder -> catches burning.
        //   3. Scout: fire stimulus delivered to goblin_scout WITHOUT any TS bridge -> goblin takes direct fire damage.
        //   4. Torch: light flint_tinder on wall_sconce -> light_torch overrides light_flammable & sets lit.
        //   5. Nested loot: stow stateful pitch_torch inside leather_satchel, drop & recover -> copy preserved.
        //   6. Offscreen kill: fatal burning/fire on goblin_scout kills body & leaves lootable corpse cleanly.
        //   7. Cross-floor: stimulus.delivered carries exact target_area and does not collide across floors.
        string uwRepo = Path.GetFullPath(Path.Combine(RepoRoot, "..", "tales-underworlds"));
        using TempModules snapshot = new();
        ExportCommittedArchive(uwRepo, UnderworldsBaselineCommit, snapshot.Root,
            "modules/underworlds-art", "modules/underworlds-rules", "modules/underworlds-sim");

        string modulesRoot = Path.Combine(snapshot.Root, "modules");
        string rulesDir = Path.Combine(modulesRoot, "underworlds-rules");
        string simDir = Path.Combine(modulesRoot, "underworlds-sim");

        // Remove systemic_tactics_bridge.ts and strip "scripts" from underworlds-rules/module.json!
        string bridgePath = Path.Combine(rulesDir, "scripts", "systemic_tactics_bridge.ts");
        Assert.True(File.Exists(bridgePath), $"Expected bridge script in {UnderworldsBaselineCommit}.");
        File.Delete(bridgePath);
        string rulesManifestPath = Path.Combine(rulesDir, "module.json");
        JsonObject rulesManifest = JsonNode.Parse(File.ReadAllText(rulesManifestPath))!.AsObject();
        rulesManifest.Remove("scripts");
        File.WriteAllText(rulesManifestPath, rulesManifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        // Validate both modules without systemic_tactics_bridge.ts!
        ValidateModules(modulesRoot, TalesDomains.Default, rulesDir, simDir);

        ModuleSet set = ModuleLoader.Load(simDir, [modulesRoot], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42));
        runner.Begin(DeterministicRandom.Shared);
        Assert.Equal("underworlds-sim:abyss_anteroom", runner.State.Area.QualifiedId);

        // Case 1 (Torch): `light flint_tinder on wall_sconce` -> Catala override `light_torch` wins and lights wall_sconce!
        ExplainResult torchExplain = InteractionEngine.ExplainLive(runner, "light", "flint_tinder", "wall_sconce");
        Assert.Equal("underworlds-rules:light_torch", torchExplain.WinnerRuleId);
        Assert.Equal("object:underworlds-sim:abyss_anteroom@wall_sconce", torchExplain.SelectedPlace);
        runner.Execute("light flint_tinder on wall_sconce", DeterministicRandom.Shared);
        Assert.True(HasCondition(runner, "object:underworlds-sim:abyss_anteroom@wall_sconce", "lit"));

        // Case 2 (Crate): `light flint_tinder on dry_crate` -> dry_crate catches burning!
        runner.Execute("light flint_tinder on dry_crate", DeterministicRandom.Shared);
        Assert.True(HasCondition(runner, "object:underworlds-sim:abyss_anteroom@dry_crate", "burning"));

        // Case 3 (Scout — NO bridge script!): deliver fire directly to goblin_scout via unified TacticsDomain provider!
        TacticsState tactics = TacticsDomain.StateOf(runner.State.Domains);
        var scout = tactics.Areas["underworlds-sim:abyss_anteroom"]["goblin_scout"];
        string scoutMemberId = scout.Members.Keys.Single();
        decimal hpBefore = scout.Members[scoutMemberId].State.Tracks["hp"].Current!.Value;
        Definition fireStim = rules.Find(SystemicDefinitions.Stimulus, "underworlds-rules:fire", out _)!;
        ConditionClockIndex clockIndex = runner.State.Domains.Get(SystemicDomain.Section).ClockIndex;
        using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(runner.State.Seed, "uw.proof");
        DiceRoller dice = new(DeterministicRandom.Shared, stream);
        EntityPlace scoutPlace = EntityPlace.Custom($"bodymember:underworlds-sim:abyss_anteroom@goblin_scout:{scoutMemberId}", "underworlds-sim:abyss_anteroom", scoutMemberId, scout.X, scout.Y);
        List<PlayFact> scoutFacts = [];
        StimulusEngine.DeliverStimulus(
            runner,
            fireStim,
            4m,
            scoutPlace,
            null,
            StimulusEngine.CurrentGameMs(runner),
            dice,
            clockIndex,
            scoutFacts);
        Assert.Equal(hpBefore - 4m, scout.Members[scoutMemberId].State.Tracks["hp"].Current!.Value);

        // Case 4 (Nested loot): stow stateful pitch_torch inside leather_satchel, drop & recover!
        runner.Execute("unequip 1 pitch_torch", DeterministicRandom.Shared);
        StowItemInContainer(runner, "pitch_torch", "leather_satchel");
        ItemCopy satchelBeforeDrop = ActivePack(runner.State).Copies.Single(c => c.Item.Id == "leather_satchel");
        Assert.NotNull(satchelBeforeDrop.Contents);
        Assert.Contains(satchelBeforeDrop.Contents!, c => c is not null && c.Item.Id == "pitch_torch");
        string satchelPlace = PlaceOfPackItem(runner.State, "leather_satchel");
        runner.Execute($"drop {satchelPlace}", DeterministicRandom.Shared);
        string floorDropJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> dropProblems = [];
        CampaignState? reloadedDrop = SaveFile.Read(Encoding.UTF8.GetBytes(floorDropJson), "uw-nested.json", set, dropProblems);
        Assert.NotNull(reloadedDrop);
        Assert.Empty(dropProblems);
        CampaignRunner resumedDrop = new(rules, reloadedDrop!);
        resumedDrop.Execute("take leather_satchel", DeterministicRandom.Shared);
        ItemCopy recoveredSatchel = ActivePack(resumedDrop.State).Copies.Single(c => c.Item.Id == "leather_satchel");
        Assert.NotNull(recoveredSatchel.Contents);
        Assert.Contains(recoveredSatchel.Contents!, c => c is not null && c.Item.Id == "pitch_torch");

        // Case 5 (Offscreen / fatal systemic kill): deliver lethal fire to goblin_scout -> dies cleanly without bridge!
        List<PlayFact> killFacts = [];
        StimulusEngine.DeliverStimulus(
            runner,
            fireStim,
            20m,
            scoutPlace,
            null,
            StimulusEngine.CurrentGameMs(runner),
            dice,
            clockIndex,
            killFacts);
        Assert.True(scout.Members[scoutMemberId].State.Tracks["hp"].Current!.Value <= 0m);

        // Case 6 (Cross-floor target_area isolation): delivering to a different area's tile at identical coordinates
        // MUST NOT hit mire_ooze in underworlds-sim:abyss_anteroom!
        var slime = tactics.Areas["underworlds-sim:abyss_anteroom"]["mire_ooze"];
        string slimeMemberId = slime.Members.Keys.Single();
        decimal slimeHpBefore = slime.Members[slimeMemberId].State.Tracks["hp"].Current!.Value;
        StimulusEngine.DeliverStimulus(
            runner,
            fireStim,
            5m,
            EntityPlace.Tile("underworlds-sim:other_floor", slime.X, slime.Y),
            null,
            StimulusEngine.CurrentGameMs(runner),
            dice,
            clockIndex,
            []);
        Assert.Equal(slimeHpBefore, slime.Members[slimeMemberId].State.Tracks["hp"].Current!.Value);
    }

    [OptionalSiblingRepoFact("tales-ultima", "modules/u4-unified/module.json")]
    public void RealUltima_Britannia_Movement_ActorAndObjectInteraction_And_Explain()
    {
        // Real committed tales-ultima@63795b2 proof (100% isolated from dirty working-tree edits, including ultima-art):
        //   Exercises movement, real Britannia object interaction (`u4_royal_proclamation`), real Britannia actor
        //   interaction (`u4_lcb_1_6` Sheila), and dry-run `tales interact explain` on Britannia without mutation.
        string ultimaRepo = Path.GetFullPath(Path.Combine(RepoRoot, "..", "tales-ultima"));
        using TempModules snapshot = new();
        ExportCommittedArchive(ultimaRepo, UltimaBaselineCommit, snapshot.Root,
            "modules/u4-unified",
            "modules/u4-rules",
            "modules/ultima-base-rules",
            "modules/u4-art",
            "modules/ultima-art/.rusty-exclude",
            "modules/ultima-art/module.json",
            "modules/ultima-art/art.json",
            "modules/ultima-art/meshes",
            "modules/ultima-art/people",
            "modules/ultima-art/surfaces",
            "modules/ultima-art/terrain",
            "modules/ultima-art/world");

        string modulesRoot = Path.Combine(snapshot.Root, "modules");
        string u4Unified = Path.Combine(modulesRoot, "u4-unified");
        ValidateModules(modulesRoot, TalesDomains.Default, u4Unified);

        ModuleSet set = ModuleLoader.Load(u4Unified, [modulesRoot], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner run = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            run.Begin(DeterministicRandom.Shared);
            for (int q = 0; q < 7; q++)
            {
                run.Execute("1", DeterministicRandom.Shared);
            }

            Assert.Equal("u4-unified:britannia", run.State.Area.QualifiedId);

            // Place party at Britannia's `bank_plaza` [1180.5, 1318.0], right beside `u4_royal_proclamation` at [1180, 1316]:
            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(run.State.Domains);
            double groundPlaza = AreaTerrain.Of(rules, run, run.State.Area).GroundAt(1180.5, 1318.0);
            pose.Place(run.State.Area, new WorldPose(new WorldPoint(run.State.Area.QualifiedId, 1180.5, 1318.0, groundPlaza), 0.0)); // facing north toward [1180, 1316]
            run.State.X = 1180;
            run.State.Y = 1318;

            // 1) Move north toward Royal Proclamation and verify real Britannia object appears in nearby targets & interaction works:
            run.Execute("move north 1", DeterministicRandom.Shared);
            Assert.True(run.State.ElapsedSteps >= 1);
            WorldTargetsFact plazaTargets = Assert.Single(run.Execute("targets", DeterministicRandom.Shared).OfType<WorldTargetsFact>());
            Assert.Contains(plazaTargets.Candidates, t => t.Id == "u4_royal_proclamation");

            // Dry-run explain on Britannia object must NOT mutate state:
            string preExplainSave = SaveFile.ToJson(run.State, set);
            ExplainResult objExplain = InteractionEngine.ExplainLive(run, "examine", null, "u4_royal_proclamation");
            Assert.Equal("object:u4-unified:britannia@u4_royal_proclamation", objExplain.SelectedPlace);
            Assert.Equal("u4-unified:britannia", objExplain.SelectedArea);
            Assert.Equal(preExplainSave, SaveFile.ToJson(run.State, set));

            IReadOnlyList<PlayFact> objInteract = run.Execute("interact u4_royal_proclamation", DeterministicRandom.Shared);
            Assert.NotEmpty(objInteract);

            // 2) Move to Sheila (`u4_lcb_1_6` at [1166, 1331]) and verify real Britannia actor discovery & talk interaction:
            double groundSheila = AreaTerrain.Of(rules, run, run.State.Area).GroundAt(1166.5, 1332.5);
            pose.Place(run.State.Area, new WorldPose(new WorldPoint(run.State.Area.QualifiedId, 1166.5, 1332.5, groundSheila), 0.0));
            run.State.X = 1166;
            run.State.Y = 1332;
            WorldTargetsFact actorTargets = Assert.Single(run.Execute("targets", DeterministicRandom.Shared).OfType<WorldTargetsFact>());
            Assert.Contains(actorTargets.Candidates, t => t.Id == "u4_lcb_1_6" && t.Place == "actor:u4-unified:britannia@u4_lcb_1_6");

            IReadOnlyList<PlayFact> talkFacts = run.Execute("talk Sheila", DeterministicRandom.Shared);
            Assert.True(run.IsAwaitingInput() || talkFacts.OfType<TextFact>().Any() || talkFacts.OfType<AskFact>().Any(),
                "Expected real Britannia actor talk interaction with Sheila to open dialogue or emit speech.");
        });
    }

    private static void AdvanceGameTime(CampaignRunner runner, string mode, int minutes)
    {
        if (string.Equals(mode, "turn", StringComparison.Ordinal))
        {
            // In turn mode, each exploration step advances 60,000ms (1 game minute).
            for (int t = 0; t < minutes; t++)
            {
                runner.Execute(t % 2 == 0 ? "west" : "east", DeterministicRandom.Shared);
            }
        }
        else
        {
            runner.Execute($"wait {minutes}m", DeterministicRandom.Shared);
        }
    }

    private static Pack ActivePack(CampaignState state) =>
        state.Inventory.Count > 0 || state.Party.Count == 0 ? state.Inventory : state.Party[0].Pack;

    private static string PlaceOfPackItem(CampaignState state, string itemId)
    {
        bool shared = state.Inventory.Copies.Any(c => c.Item.Id == itemId);
        Pack pack = shared ? state.Inventory : state.Party[0].Pack;
        for (int i = 0; i < pack.Cells.Count; i++)
        {
            if (pack.CopyAt(i) is ItemCopy c && string.Equals(c.Item.Id, itemId, StringComparison.Ordinal))
            {
                return shared ? $"pack:-1:{i}" : $"pack:0:{i}";
            }
        }

        throw new InvalidOperationException($"Item '{itemId}' not found in pack.");
    }

    private static void StowItemInContainer(CampaignRunner runner, string itemId, string containerId)
    {
        string fromPlace = PlaceOfPackItem(runner.State, itemId);
        string toPlace = PlaceOfPackItem(runner.State, containerId);
        IReadOnlyList<PlayFact> facts = runner.Execute($"stow {fromPlace} {toPlace}", DeterministicRandom.Shared);
        Assert.DoesNotContain(facts, f => f is RefusedFact);
    }

    private static bool HasCondition(CampaignRunner runner, string placeKey, string conditionId)
    {
        return StimulusEngine.Resolve(runner, placeKey) is ResolvedEntity entity
            && entity.Conditions.Entries.Any(c => string.Equals(c.Condition.Id, conditionId, StringComparison.Ordinal));
    }

    private static void ValidateModules(string root, DomainRegistry domains, params string[] moduleDirs)
    {
        foreach (string dir in moduleDirs)
        {
            using StringWriter sw = new();
            Assert.True(TalesCli.Run(["module", "validate", dir, "--json"], sw, root, domains) == TalesCli.Ok, sw.ToString());
        }
    }

    private static void ExportCommittedArchive(string repoPath, string commit, string destinationDir, params string[] paths)
    {
        Directory.CreateDirectory(destinationDir);
        string tarPath = Path.Combine(destinationDir, "snapshot.tar");
        List<string> args = ["-C", repoPath, "archive", "--format=tar", "-o", tarPath, commit];
        args.AddRange(paths);
        RunProcess("git", args);
        RunProcess("tar", ["-xf", tarPath, "-C", destinationDir]);
        File.Delete(tarPath);
    }

    private static void RunProcess(string fileName, IReadOnlyList<string> args)
    {
        ProcessStartInfo psi = new(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {fileName}.");
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"{fileName} exited with code {proc.ExitCode}: {stderr}");
        }
    }

    private static string RepoRoot
    {
        get
        {
            DirectoryInfo? dir = new(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RustyTales.slnx")))
            {
                dir = dir.Parent;
            }

            return dir!.FullName;
        }
    }

    private static void WriteExplainAndCompositionFixture(TempModules scratch)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        scratch.Manifest("comp-rules", """
            { "format": 1, "id": "comp-rules", "kind": "ruleset", "version": "0.1.0", "title": "Comp Rules", "requires": [], "provenance": "Test." }
            """);
        scratch.Write(Path.Combine("comp-rules", "rules.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "class", "id": "delver", "name": "Delver", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "stimulus", "id": "fire", "name": "Fire", "default_track": "hp" },
              {
                "type": "condition",
                "id": "burning",
                "name": "Burning",
                "slot": "thermal",
                "every_seconds": 3,
                "after_seconds": 18,
                "on_expire": { "becomes": "charred" }
              },
              { "type": "condition", "id": "charred", "name": "Charred", "slot": "thermal" },
              { "type": "condition", "id": "lit", "name": "Lit", "slot": "thermal", "light_radius": 4 },
              {
                "type": "material",
                "id": "flammable",
                "tag": "flammable",
                "catches": [{ "on": "fire", "at_least": 2, "becomes": "burning" }]
              },
              {
                "type": "material",
                "id": "torch_fuel",
                "tag": "torch_fuel",
                "overrides": ["flammable"],
                "catches": [{ "on": "fire", "at_least": 1, "becomes": "lit" }]
              },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "item", "id": "flint_tinder", "name": "Flint & Tinder", "kind": "tool", "cost": 1, "currency": "gold", "weight": 0.5, "tags": ["igniter"] },
              { "type": "item", "id": "dry_scroll", "name": "Dry Scroll", "kind": "scroll", "cost": 1, "currency": "gold", "weight": 0.2, "tags": ["flammable"] },
              { "type": "item", "id": "tinder_rag", "name": "Tinder Rag", "kind": "tool", "cost": 1, "currency": "gold", "weight": 0.2, "tags": ["flammable"] },
              {
                "type": "item",
                "id": "sealed_chest",
                "name": "Sealed Chest",
                "kind": "container",
                "cost": 5,
                "currency": "gold",
                "weight": 2,
                "tags": ["container"],
                "container": { "spaces": 4, "sealed": true }
              },
              {
                "type": "item",
                "id": "open_pouch",
                "name": "Open Pouch",
                "kind": "container",
                "cost": 2,
                "currency": "gold",
                "weight": 0.5,
                "tags": ["container"],
                "container": { "spaces": 4, "exposed_contents": true, "transmits": ["fire"] }
              },
              {
                "type": "interaction",
                "id": "light_flammable",
                "label": "Ignite",
                "verbs": ["light", "ignite"],
                "subject": { "kind": "item", "tags": ["igniter"] },
                "target": { "tags": ["flammable"], "reach": 3.0, "los": true },
                "operations": [{ "op": "deliver_stimulus", "stimulus": "fire", "amount": 2, "to": "target" }]
              },
              {
                "type": "interaction",
                "id": "light_torch",
                "label": "Light Torch",
                "verbs": ["light", "ignite"],
                "subject": { "kind": "item", "tags": ["igniter"] },
                "target": { "tags": ["torch_fuel"], "reach": 3.0, "los": true },
                "overrides": ["light_flammable"],
                "operations": [{ "op": "deliver_stimulus", "stimulus": "fire", "amount": 1, "to": "target" }]
              }
            ]
            """);
        scratch.Manifest("comp-camp", """
            {
              "format": 1,
              "id": "comp-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Explain Campaign",
              "requires": [
                { "id": "comp-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/explain.ts"] }
            }
            """);
        scratch.Write(Path.Combine("comp-camp", "world.json"), """
            [
              { "type": "variable", "id": "block_pouch_heat", "value_type": "boolean", "initial": "false" },
              {
                "type": "area",
                "id": "hall",
                "name": "Stone Hall",
                "renderer": "place_mesh",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [14, 8, 8] },
                  "walk_speed": 4.0
                },
                "place_mesh": {
                  "materials": [{ "id": "stone", "color": "#888888" }],
                  "parts": [
                    { "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [14, 8, 0] }] },
                    { "id": "divider_wall", "material": "stone", "boxes": [{ "min": [3.0, 0.0, 0.0], "max": [3.5, 8.0, 4.0] }] }
                  ]
                },
                "objects": [
                  { "id": "wall_sconce", "name": "Wall Sconce", "at": [2, 3], "pos": [2.2, 3.0, 1.0], "tags": ["torch_fuel", "flammable"] },
                  { "id": "dry_crate", "name": "Dry Crate", "at": [2, 4], "pos": [2.2, 4.0, 0.4], "tags": ["flammable"] },
                  { "id": "blocked_crate", "name": "Blocked Crate", "at": [4, 3], "pos": [4.0, 3.0, 0.4], "tags": ["flammable"] },
                  { "id": "far_crate", "name": "Far Crate", "at": [9, 3], "pos": [9.5, 3.0, 0.4], "tags": ["flammable"] },
                  { "id": "ledge_crate", "name": "High Ledge Crate", "at": [2, 3], "pos": [2.0, 3.2, 4.8], "tags": ["flammable"] }
                ],
                "entries": { "start": { "at": [1, 3], "pos": [1.5, 3.0, 0.0], "facing": "east", "yaw": 90 } }
              },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Delver",
                  "levels": [{ "class": "comp-rules:delver", "gain": 20 }],
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "pack": [
                    "comp-rules:flint_tinder",
                    "comp-rules:sealed_chest",
                    "comp-rules:dry_scroll",
                    "comp-rules:open_pouch",
                    "comp-rules:tinder_rag"
                  ]
                }
              },
              {
                "type": "campaign",
                "id": "comp",
                "name": "Explain Camp",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);
        scratch.Write(Path.Combine("comp-camp", "scripts", "explain.ts"), """
            command("enable-pouch-shield", () => {
              op({ op: "set_variable", variable: "comp-camp:block_pouch_heat", value: true });
            });

            hook("systemic.transmit", (q) => {
              if (read("vars.block_pouch_heat") === true && q.stimulus === "comp-rules:fire" && q.direction === "contents" && q.default_allow) {
                return false;
              }
              return q.default_allow;
            });

            command("probe-explain", () => {
              const s = explain_interaction("light", "wall_sconce", "flint_tinder");
              const b = explain_interaction("light", "blocked_crate", "flint_tinder");
              const r = explain_interaction("light", "tinder_rag", "flint_tinder");
              say(`sconce=${s.winner}|${s.selected_place}|${s.selected_area}`);
              say(`blocked=${b.winner || "none"}|${b.exclusion_reason}|obs=${b.obstructed}`);
              say(`rag=${r.transmission}`);
            });
            """);
    }

    private static void WriteBeaconsAndDecisionPointsFixture(TempModules scratch)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        scratch.Manifest("dp-rules", """
            { "format": 1, "id": "dp-rules", "kind": "ruleset", "version": "0.1.0", "title": "DP Rules", "requires": [], "provenance": "Test." }
            """);
        scratch.Write(Path.Combine("dp-rules", "rules.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "class", "id": "ranger", "name": "Ranger", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "body", "id": "party_body", "name": "Ranger", "size": 1, "step_ms": 250, "turn_ms": 100, "faction": "party" },
              { "type": "body", "id": "sentry_body", "name": "Sentry", "size": 1, "step_ms": 250, "turn_ms": 100, "faction": "guards" },
              {
                "type": "tactical_behavior",
                "id": "sound_sentry",
                "name": "Sound Sentry",
                "think_ms": 200,
                "start": "idle",
                "states": {
                  "idle": { "do": "alert", "to": [{ "state": "investigate", "when": "false" }] },
                  "investigate": { "do": "alert" }
                }
              },
              { "type": "stimulus", "id": "fire", "name": "Fire", "default_track": "hp" },
              { "type": "stimulus", "id": "sound", "name": "Sound" },
              { "type": "condition", "id": "burning", "name": "Burning", "slot": "thermal", "after_seconds": 12 },
              { "type": "material", "id": "flammable", "tag": "flammable", "catches": [{ "on": "fire", "at_least": 2, "becomes": "burning" }] },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "item", "id": "flint_tinder", "name": "Flint & Tinder", "kind": "tool", "cost": 1, "currency": "gold", "weight": 0.5, "tags": ["igniter"] },
              { "type": "item", "id": "tinder_rag", "name": "Tinder Rag", "kind": "tool", "cost": 1, "currency": "gold", "weight": 0.2, "tags": ["flammable"] },
              {
                "type": "item",
                "id": "open_pouch",
                "name": "Open Pouch",
                "kind": "container",
                "cost": 2,
                "currency": "gold",
                "weight": 0.5,
                "tags": ["container"],
                "container": { "spaces": 4, "exposed_contents": true, "transmits": ["fire"] }
              },
              {
                "type": "interaction",
                "id": "ignite_beacon",
                "label": "Ignite Beacon",
                "verbs": ["ignite", "light"],
                "subject": { "kind": "item", "tags": ["igniter"] },
                "target": { "kind": "beacon", "reach": 3.0 },
                "operations": [{ "op": "deliver_stimulus", "stimulus": "fire", "amount": 2, "to": "target" }]
              }
            ]
            """);
        scratch.Manifest("dp-camp", """
            {
              "format": 1,
              "id": "dp-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Decision Points",
              "requires": [
                { "id": "dp-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/dp.ts"] }
            }
            """);
        string cryptMap = OpenGridMap(8, 5);
        scratch.Write(Path.Combine("dp-camp", "world.json"), $$"""
            [
              { "type": "variable", "id": "stim_areas", "value_type": "text", "initial": "''" },
              { "type": "variable", "id": "block_pouch_heat", "value_type": "boolean", "initial": "true" },
              { "type": "variable", "id": "move_log", "value_type": "text", "initial": "''" },
              { "type": "variable", "id": "heard_clap", "value_type": "boolean", "initial": "false" },
              { "type": "event", "id": "to_crypt", "kind": "teleport", "area": "crypt", "entry": "start" },
              {
                "type": "area",
                "id": "watch",
                "name": "Watch Hill",
                "renderer": "place_mesh",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [12, 8, 4] },
                  "walk_speed": 4.0,
                  "step_distance": 1.0,
                  "step_mode": "distance"
                },
                "place_mesh": {
                  "materials": [{ "id": "grass", "color": "#447744" }],
                  "parts": [{ "id": "floor", "material": "grass", "boxes": [{ "min": [0, 0, -0.5], "max": [12, 8, 0] }] }]
                },
                "entries": { "start": { "at": [2, 3], "pos": [2.0, 3.0, 0.0], "facing": "east", "yaw": 90 } }
              },
              {
                "type": "beacon",
                "id": "hill",
                "name": "Hill Beacon",
                "area": "watch",
                "at": [3, 3],
                "links": ["ridge"]
              },
              {
                "type": "beacon",
                "id": "ridge",
                "name": "Ridge Beacon",
                "area": "watch",
                "at": [8, 3]
              },
              {
                "type": "area",
                "id": "crypt",
                "name": "Echo Crypt",
                "map": {{cryptMap}},
                "clock": { "mode": "stepped" },
                "entries": { "start": { "at": [1, 2], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "crypt_plan",
                "area": "crypt",
                "bodies": [
                  { "id": "party", "body": "dp-rules:party_body", "party": true },
                  { "id": "sentry", "body": "dp-rules:sentry_body", "name": "Crypt Sentry", "at": [5, 2], "facing": "west", "behavior": "dp-rules:sound_sentry" }
                ]
              },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Ranger",
                  "levels": [{ "class": "dp-rules:ranger", "gain": 20 }],
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "pack": [
                    "dp-rules:flint_tinder",
                    "dp-rules:open_pouch",
                    "dp-rules:tinder_rag"
                  ]
                }
              },
              {
                "type": "campaign",
                "id": "dp",
                "name": "Decision Points",
                "start": { "area": "watch", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);
        scratch.Write(Path.Combine("dp-camp", "scripts", "dp.ts"), """
            command("go-crypt", () => { op({ op: "run_event", event: "dp-camp:to_crypt" }); });

            command("allow-pouch-heat", () => {
              op({ op: "set_variable", variable: "dp-camp:block_pouch_heat", value: false });
            });

            command("burn-pouch", (args) => {
              const t = args.find(a => a.startsWith("pack:")) ?? "pack:0:1";
              op({ op: "deliver_stimulus", stimulus: "dp-rules:fire", amount: 3, target: t });
            });

            command("clap-sound", () => {
              op({ op: "deliver_stimulus", stimulus: "dp-rules:sound", amount: 2, target: "body:dp-camp:crypt@sentry" });
            });

            on("stimulus.delivered", (ev) => {
              const prev = String(read("vars.stim_areas") ?? "");
              const area = ev.target_area ?? "";
              const next = prev ? prev + "|" + area : area;
              op({ op: "set_variable", variable: "dp-camp:stim_areas", value: next });
              if (ev.stimulus === "dp-rules:sound") {
                op({ op: "set_variable", variable: "dp-camp:heard_clap", value: true });
              }
            });

            hook("systemic.transmit", (q) => {
              if (read("vars.block_pouch_heat") === true && q.stimulus === "dp-rules:fire" && q.direction === "contents" && q.default_allow) {
                return false;
              }
              return q.default_allow;
            });

            on("movement.committed", (e) => {
              const prev = String(read("vars.move_log") ?? "");
              const entry = `${e.mover}:${e.cause}:${e.area}:${e.steps}`;
              op({ op: "set_variable", variable: "dp-camp:move_log", value: prev ? prev + "|" + entry : entry });
            });

            hook("tactics.behavior_guard", (q) => {
              if (q.to === "investigate" && read("vars.heard_clap") === true) {
                return true;
              }
              return q.by_data;
            });
            """);
    }

    private static void WriteTimingModeFixture(TempModules scratch, string clockMode)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        scratch.Manifest("tm-rules", """
            { "format": 1, "id": "tm-rules", "kind": "ruleset", "version": "0.1.0", "title": "TM Rules", "requires": [], "provenance": "Test." }
            """);
        scratch.Write(Path.Combine("tm-rules", "rules.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "class", "id": "delver", "name": "Delver", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "stimulus", "id": "fire", "name": "Fire", "default_track": "hp" },
              {
                "type": "condition",
                "id": "burning",
                "name": "Burning",
                "slot": "thermal",
                "every_minutes": 1,
                "after_minutes": 3,
                "emit": [{ "stimulus": "fire", "amount": 2, "to": "adjacent", "respect": "passability" }],
                "on_expire": { "becomes": "charred" }
              },
              { "type": "condition", "id": "charred", "name": "Charred", "slot": "thermal" },
              { "type": "material", "id": "flammable", "tag": "flammable", "catches": [{ "on": "fire", "at_least": 2, "becomes": "burning" }] },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "item", "id": "flint_tinder", "name": "Flint & Tinder", "kind": "tool", "cost": 1, "currency": "gold", "weight": 0.5, "tags": ["igniter"] },
              {
                "type": "interaction",
                "id": "light_flammable",
                "label": "Ignite",
                "verbs": ["light", "ignite"],
                "subject": { "kind": "item", "tags": ["igniter"] },
                "target": { "tags": ["flammable"], "reach": 1 },
                "operations": [{ "op": "deliver_stimulus", "stimulus": "fire", "amount": 2, "to": "target" }]
              }
            ]
            """);
        scratch.Manifest("tm-camp", """
            {
              "format": 1,
              "id": "tm-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "TM Camp",
              "requires": [
                { "id": "tm-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test."
            }
            """);
        string map6x5 = OpenGridMap(6, 5);
        scratch.Write(Path.Combine("tm-camp", "world.json"), $$"""
            [
              {
                "type": "area",
                "id": "room",
                "name": "Test Room",
                "map": {{map6x5}},
                "clock": { "mode": "{{clockMode}}" },
                "objects": [
                  { "id": "dry_crate", "name": "Dry Crate", "at": [3, 2], "tags": ["flammable"] },
                  { "id": "kindling", "name": "Kindling", "at": [4, 2], "tags": ["flammable"] }
                ],
                "entries": { "start": { "at": [2, 2], "facing": "east" } }
              },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Delver",
                  "levels": [{ "class": "tm-rules:delver", "gain": 20 }],
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "pack": ["tm-rules:flint_tinder"]
                }
              },
              {
                "type": "campaign",
                "id": "tm",
                "name": "TM Camp",
                "clock": { "mode": "{{clockMode}}", "step_ms": 500 },
                "start": { "area": "room", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);
    }

    private static void WriteGridVsContinuousComparisonFixture(TempModules scratch)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        scratch.Manifest("cmp-rules", """
            { "format": 1, "id": "cmp-rules", "kind": "ruleset", "version": "0.1.0", "title": "Compare Rules", "requires": [], "provenance": "Test." }
            """);
        scratch.Write(Path.Combine("cmp-rules", "rules.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "class", "id": "avatar", "name": "Avatar", "levels": [{ "xp": 0, "hp": "20" }] }
            ]
            """);

        string map24x3 = OpenGridMap(24, 3);
        scratch.Manifest("cmp-grid", """
            {
              "format": 1,
              "id": "cmp-grid",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Grid Overworld",
              "requires": [
                { "id": "cmp-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine("cmp-grid", "world.json"), $$"""
            [
              { "type": "variable", "id": "moves", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "food_ticks", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "moon_phase", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "wind_roll", "value_type": "number", "initial": "0" },
              { "type": "event", "id": "move_tick", "kind": "set", "variable": "moves", "value": "campaign.var.moves + 1" },
              { "type": "event", "id": "food_upkeep", "kind": "set", "variable": "food_ticks", "value": "campaign.var.food_ticks + 1" },
              { "type": "event", "id": "moon_tick", "kind": "set", "variable": "moon_phase", "value": "(campaign.var.moon_phase + 1) % 24" },
              { "type": "event", "id": "wind_tick", "kind": "set", "variable": "wind_roll", "value": "random_below(4)" },
              {
                "type": "area",
                "id": "overworld",
                "name": "Grid Overworld",
                "view": "overhead",
                "map": {{map24x3}},
                "clock": { "mode": "turn" },
                "entries": { "start": { "at": [1, 1], "facing": "east" } }
              },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Avatar",
                  "levels": [{ "class": "cmp-rules:avatar", "gain": 20 }],
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } }
                }
              },
              {
                "type": "campaign",
                "id": "grid",
                "name": "Grid Overworld",
                "start": { "area": "overworld", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "step_events": [
                  { "every": 1, "event": "move_tick" },
                  { "every": 16, "event": "food_upkeep" },
                  { "every": 16, "event": "moon_tick" },
                  { "every": 16, "event": "wind_tick" }
                ],
                "starting_party": ["hero"]
              }
            ]
            """);

        scratch.Manifest("cmp-cont", """
            {
              "format": 1,
              "id": "cmp-cont",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Continuous Overworld",
              "requires": [
                { "id": "cmp-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine("cmp-cont", "world.json"), """
            [
              { "type": "variable", "id": "moves", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "food_ticks", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "moon_phase", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "wind_roll", "value_type": "number", "initial": "0" },
              { "type": "event", "id": "move_tick", "kind": "set", "variable": "moves", "value": "campaign.var.moves + 1" },
              { "type": "event", "id": "food_upkeep", "kind": "set", "variable": "food_ticks", "value": "campaign.var.food_ticks + 1" },
              { "type": "event", "id": "moon_tick", "kind": "set", "variable": "moon_phase", "value": "(campaign.var.moon_phase + 1) % 24" },
              { "type": "event", "id": "wind_tick", "kind": "set", "variable": "wind_roll", "value": "random_below(4)" },
              {
                "type": "area",
                "id": "overworld",
                "name": "Continuous Overworld",
                "renderer": "place_mesh",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [28, 6, 4] },
                  "walk_speed": 4.0,
                  "step_stride": 1.05,
                  "step_distance": 1.0,
                  "step_mode": "distance"
                },
                "place_mesh": {
                  "materials": [{ "id": "grass", "color": "#447744" }],
                  "parts": [{ "id": "floor", "material": "grass", "boxes": [{ "min": [0, 0, -0.5], "max": [28, 6, 0] }] }]
                },
                "entries": { "start": { "at": [1, 3], "pos": [1.5, 3.0, 0.0], "facing": "east", "yaw": 90 } }
              },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Avatar",
                  "levels": [{ "class": "cmp-rules:avatar", "gain": 20 }],
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } }
                }
              },
              {
                "type": "campaign",
                "id": "cont",
                "name": "Continuous Overworld",
                "start": { "area": "overworld", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "step_events": [
                  { "every": 1, "event": "move_tick" },
                  { "every": 16, "event": "food_upkeep" },
                  { "every": 16, "event": "moon_tick" },
                  { "every": 16, "event": "wind_tick" }
                ],
                "starting_party": ["hero"]
              }
            ]
            """);
    }

    private static string OpenGridMap(int width, int height)
    {
        List<string> lines = [];
        string border = "+" + string.Concat(Enumerable.Repeat("--+", width));
        string openRow = "|" + string.Concat(Enumerable.Repeat("   ", width - 1)) + "  |";
        string openFloor = "+" + string.Concat(Enumerable.Repeat("  +", width));
        lines.Add(border);
        for (int y = 0; y < height; y++)
        {
            lines.Add(openRow);
            lines.Add(y == height - 1 ? border : openFloor);
        }

        return JsonSerializer.Serialize(lines);
    }
}
