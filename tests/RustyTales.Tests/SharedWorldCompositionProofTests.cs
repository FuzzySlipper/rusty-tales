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
/// and TS <c>explain_interaction</c> dry-run with strict zero state mutation and observable zero RNG draws
/// (<c>DiceOrNull is null</c> across exact place, spatial token, and carried-item lookup), covering selected
/// place/area, Catala override winners, guarded inline object verbs, reach, 3D obstruction, direct vs
/// <c>to: "contents"</c> container transmission (sealed, open, hook-denied), and runtime-matching material
/// previews (occupied slots, immediate <c>transform_to</c>, floored creature damage).</item>
/// <item>SDK-only <see cref="BeaconDomain"/> through continuous 3D reticle/nearby inspection, concealment
/// filtering (hidden from <c>targets</c>/focus while reachable by spatial emission), bare-item hints,
/// binary &amp; unary <c>use</c> (named and focused bare <c>use</c>), stimulus emissions, and
/// <c>tales interact explain</c>, plus all four named module decision points
/// (<c>stimulus.delivered</c> with <c>target_area</c>, <c>systemic.transmit</c>, <c>movement.committed</c>,
/// and <c>tactics.behavior_guard</c>).</item>
/// <item>Always-running Underworlds rule reuse in continuous 3D with real wall obstruction and height
/// separation, plus cross-timing-mode (<c>turn</c>, <c>stepped</c>, <c>real_time</c>) equivalence asserting
/// identical delivery counts, recipients, and exact game timestamps across modes and save/reload.</item>
/// <item>Real committed <c>tales-underworlds@a449174d</c> temporary copy with <c>systemic_tactics_bridge.ts</c>
/// removed: validation + torch, crate, real crate-to-scout emission damage, nested loot drop/recovery,
/// true offscreen lethal burning with local corpse drop while party is on a second floor (<c>lower_vault</c>),
/// and cross-floor tile stimulus isolation (positive hit in <c>lower_vault</c>, untouched <c>mire_ooze</c>
/// at identical coordinates in <c>abyss_anteroom</c>).</item>
/// <item>Real committed <c>tales-ultima@63795b2</c> <c>u4-unified:britannia</c> movement + real object
/// (<c>read u4_royal_proclamation</c> text &amp; explain) + real actor (<c>talk Sheila</c>) + real grid-vs-continuous
/// comparison against committed <c>tales-ultima@63795b2</c> <c>modules/u4-bench</c>, paired with an always-running
/// grid-vs-continuous overworld fixture comparison.</item>
/// </list>
/// </summary>
public sealed class SharedWorldCompositionProofTests
{
    private const string UnderworldsBaselineCommit = "a449174d";
    private const string UltimaBaselineCommit = "63795b2";

    [Fact]
    public void Explain_Cli_And_ScriptQuery_DryRun_ZeroMutation_ZeroDice_Obstruction_Transmission_And_RuntimeParity()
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

        DiceObserverDomain diceObserver = new();
        DomainRegistry withObserver = TalesDomains.Build([diceObserver]);

        using TempModules scratch = new();
        WriteExplainAndCompositionFixture(scratch);
        string rulesDir = Path.Combine(scratch.Root, "comp-rules");
        string campDir = Path.Combine(scratch.Root, "comp-camp");
        ValidateModules(scratch.Root, withObserver, rulesDir, campDir);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: withObserver);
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

            // Capture exact pre-explain state snapshot to assert ZERO state mutation.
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

            // B) Reach exclusion (far_crate at x=9.5 > reach 3.0):
            ExplainResult reachRes = InteractionEngine.ExplainLive(runner, "light", "flint_tinder", "far_crate");
            Assert.Null(reachRes.WinnerRuleId);
            Assert.Equal("reach", reachRes.ExclusionReason);
            Assert.True(reachRes.Distance > 3.0);

            // C) 3D Obstruction exclusion (blocked_crate behind solid stone divider wall at x=3.0..3.5):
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

            // D) Inline guarded object verb (R12000-6): sealed_plaque requires `campaign.var.can_read == true`.
            //    When false, explain MUST NOT report it as a winner (`when_guard`); once true, it wins!
            ExplainResult plaqueBlocked = InteractionEngine.ExplainLive(runner, "read", null, "sealed_plaque");
            Assert.Null(plaqueBlocked.WinnerRuleId);
            Assert.Equal("when_guard", plaqueBlocked.ExclusionReason);

            // E) Container transmission semantics (R12000-5):
            //    1. Direct `to: "target"` on nested `dry_scroll` inside `sealed_chest`:
            //       Explain reports `transmission: "direct"`, wins `light_flammable`, previews `burning` (NOT falsely "sealed"!).
            ExplainResult directScrollExplain = InteractionEngine.ExplainLive(runner, "light", "flint_tinder", "dry_scroll");
            Assert.Equal("comp-rules:light_flammable", directScrollExplain.WinnerRuleId);
            Assert.Equal("direct", directScrollExplain.Transmission);
            Assert.Null(directScrollExplain.ExclusionReason);
            Assert.NotNull(directScrollExplain.MaterialOutcomes);
            Assert.Contains(directScrollExplain.MaterialOutcomes!, o => o.AppliedConditions.Contains("comp-rules:burning"));

            //    2. Ambient/explicit `--stimulus fire` on nested `dry_scroll` inside `sealed_chest`:
            //       Enclosing sealed chest blocks external stimulus -> `transmission: "sealed"`, `exclusion_reason: "sealed"`.
            using (StringWriter ambientSealedOut = new())
            {
                int rc = TalesCli.Run(
                    ["interact", "explain", campDir, "--verb", "inspect", "--target", "dry_scroll", "--stimulus", "fire", "--load", savePath, "--modules", scratch.Root, "--json"],
                    ambientSealedOut,
                    scratch.Root,
                    TalesDomains.Default);
                Assert.Equal(TalesCli.Ok, rc);
                using JsonDocument doc = JsonDocument.Parse(ambientSealedOut.ToString());
                Assert.Equal("sealed", doc.RootElement.GetProperty("transmission").GetString());
                Assert.Equal("sealed", doc.RootElement.GetProperty("exclusion_reason").GetString());
                Assert.Equal(0, doc.RootElement.GetProperty("material_outcomes").GetArrayLength());
            }

            //    3. `to: "contents"` interaction (`heat flint_tinder on sealed_chest`):
            //       Sealed chest blocks contents delivery -> `transmission: "sealed"`, `exclusion_reason: "sealed"`, empty outcomes!
            ExplainResult heatSealedExplain = InteractionEngine.ExplainLive(runner, "heat", "flint_tinder", "sealed_chest");
            Assert.Equal("comp-rules:heat_contents", heatSealedExplain.WinnerRuleId);
            Assert.Equal("sealed", heatSealedExplain.Transmission);
            Assert.Equal("sealed", heatSealedExplain.ExclusionReason);
            Assert.Empty(heatSealedExplain.MaterialOutcomes!);

            //    4. `to: "contents"` interaction (`heat flint_tinder on open_pouch`) when hook ALLOWS:
            //       Open pouch transmits fire to child `tinder_rag` -> `transmission: "transmitted"`, previews child catching `burning`!
            ExplainResult heatOpenAllowExplain = InteractionEngine.ExplainLive(runner, "heat", "flint_tinder", "open_pouch");
            Assert.Equal("comp-rules:heat_contents", heatOpenAllowExplain.WinnerRuleId);
            Assert.Equal("transmitted", heatOpenAllowExplain.Transmission);
            Assert.Null(heatOpenAllowExplain.ExclusionReason);
            Assert.NotNull(heatOpenAllowExplain.MaterialOutcomes);
            Assert.Contains(heatOpenAllowExplain.MaterialOutcomes!, o => o.AppliedConditions.Contains("comp-rules:burning"));

            // F) Observable zero-RNG-draw check (R12000-10) + strict zero-mutation check across exact place,
            //    spatial token, and carried-item/contents lookups BEFORE any mutations happen:
            diceObserver.Reset();
            string preDirectSave = SaveFile.ToJson(runner.State, set);
            long preClock = runner.State.Clock.ElapsedMs;
            long preSteps = runner.State.ElapsedSteps;
            ulong preSeed = runner.State.Seed;

            ExplainResult exactObs = InteractionEngine.ExplainLive(runner, "light", "flint_tinder", "observer:comp-camp:hall@sensor");
            ExplainResult tokenObs = InteractionEngine.ExplainLive(runner, "light", "flint_tinder", "sensor");
            _ = InteractionEngine.ExplainLive(runner, "light", "flint_tinder", "wall_sconce");
            _ = InteractionEngine.ExplainLive(runner, "light", "flint_tinder", "blocked_crate");
            _ = InteractionEngine.ExplainLive(runner, "heat", "flint_tinder", "open_pouch");
            _ = InteractionEngine.ExplainLive(runner, "light", "flint_tinder", "dry_scroll");

            Assert.Equal("observer:comp-camp:hall@sensor", exactObs.SelectedPlace);
            Assert.Equal("observer:comp-camp:hall@sensor", tokenObs.SelectedPlace);
            Assert.True(diceObserver.ResolveCalls > 0, "Expected DiceObserverDomain.Resolve to be exercised by ExplainLive.");
            Assert.True(diceObserver.EnumerateCalls > 0, "Expected DiceObserverDomain.EnumerateSpatial to be exercised by ExplainLive.");
            Assert.False(diceObserver.SawNonNullDice, "Dry-run ExplainLive must never supply a non-null DiceRoller to IWorldTargetProvider.");

            Assert.Equal(preDirectSave, SaveFile.ToJson(runner.State, set));
            Assert.Equal(preClock, runner.State.Clock.ElapsedMs);
            Assert.Equal(preSteps, runner.State.ElapsedSteps);
            Assert.Equal(preSeed, runner.State.Seed);
            Assert.Equal(saveBefore, File.ReadAllText(savePath));
            Assert.Equal(clockBefore, preClock);
            Assert.Equal(stepsBefore, preSteps);
            Assert.Equal(seedBefore, preSeed);

            // G) Now flip `block_pouch_heat = true` and `can_read = true`, and verify BOTH hook_denied (`R12000-5`)
            //    and guarded inline verb unlock (`R12000-6`) in CLI, TS `explain_interaction`, AND runtime execution!
            runner.Execute("enable-pouch-shield", DeterministicRandom.Shared);
            runner.Execute("allow-plaque", DeterministicRandom.Shared);
            string shieldedSavePath = Path.Combine(scratch.Root, "explain-shielded.json");
            File.WriteAllText(shieldedSavePath, SaveFile.ToJson(runner.State, set));

            ExplainResult plaqueOpen = InteractionEngine.ExplainLive(runner, "read", null, "sealed_plaque");
            Assert.NotNull(plaqueOpen.WinnerRuleId);
            Assert.Null(plaqueOpen.ExclusionReason);

            using (StringWriter hookDeniedOut = new())
            {
                int rc = TalesCli.Run(
                    ["interact", "explain", campDir, "--verb", "heat", "--subject", "flint_tinder", "--target", "open_pouch", "--load", shieldedSavePath, "--modules", scratch.Root, "--json"],
                    hookDeniedOut,
                    scratch.Root,
                    TalesDomains.Default);
                Assert.Equal(TalesCli.Ok, rc);
                using JsonDocument doc = JsonDocument.Parse(hookDeniedOut.ToString());
                Assert.Equal("hook_denied", doc.RootElement.GetProperty("transmission").GetString());
                Assert.Equal("hook_denied", doc.RootElement.GetProperty("exclusion_reason").GetString());
                Assert.Equal(0, doc.RootElement.GetProperty("material_outcomes").GetArrayLength());
            }

            // Script query `explain_interaction(verb, target, subject?)` matches dry-run live explain:
            string tsExplain = string.Join("\n", runner.Execute("probe-explain", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("sconce=comp-rules:light_torch|object:comp-camp:hall@wall_sconce|comp-camp:hall", tsExplain, StringComparison.Ordinal);
            Assert.Contains("blocked=none|obstruction|obs=true", tsExplain, StringComparison.Ordinal);
            Assert.Contains("pouch=hook_denied", tsExplain, StringComparison.Ordinal);
            Assert.Contains("scroll=direct", tsExplain, StringComparison.Ordinal);

            // Runtime execution parity for transmission cases (R12000-5):
            //  - `heat flint_tinder on sealed_chest` leaves dry_scroll unburned.
            runner.Execute("heat flint_tinder on sealed_chest", DeterministicRandom.Shared);
            Assert.DoesNotContain(NestedItemInContainer(runner.State, "sealed_chest", "dry_scroll").Conditions, c => c.Condition.Id == "burning");

            //  - `heat flint_tinder on open_pouch` while shielded leaves tinder_rag unburned.
            runner.Execute("heat flint_tinder on open_pouch", DeterministicRandom.Shared);
            Assert.DoesNotContain(NestedItemInContainer(runner.State, "open_pouch", "tinder_rag").Conditions, c => c.Condition.Id == "burning");

            //  - `light flint_tinder on dry_scroll` (direct `to: "target"`) ACTUALLY burns dry_scroll!
            runner.Execute("light flint_tinder on dry_scroll", DeterministicRandom.Shared);
            Assert.Contains(NestedItemInContainer(runner.State, "sealed_chest", "dry_scroll").Conditions, c => c.Condition.Id == "burning");

            //  - Unshield open_pouch -> `heat flint_tinder on open_pouch` ACTUALLY burns tinder_rag!
            runner.Execute("disable-pouch-shield", DeterministicRandom.Shared);
            runner.Execute("heat flint_tinder on open_pouch", DeterministicRandom.Shared);
            Assert.Contains(NestedItemInContainer(runner.State, "open_pouch", "tinder_rag").Conditions, c => c.Condition.Id == "burning");

            // H) PreviewDelivery vs runtime execution parity (R12000-7):
            //    1. Occupied exclusive thermal slot (`charred` crate): Preview MUST report `no_response` (NO `apply:burning`), matching runtime!
            runner.Execute("light flint_tinder on dry_crate", DeterministicRandom.Shared);
            Assert.True(HasCondition(runner, "object:comp-camp:hall@dry_crate", "burning"));
            runner.Execute("wait 20s", DeterministicRandom.Shared);
            Assert.True(HasCondition(runner, "object:comp-camp:hall@dry_crate", "charred"));
            ExplainResult charredExplain = InteractionEngine.ExplainLive(runner, "light", "flint_tinder", "dry_crate");
            Assert.Single(charredExplain.MaterialOutcomes!);
            Assert.Empty(charredExplain.MaterialOutcomes![0].AppliedConditions);
            Assert.Contains("no_response", charredExplain.MaterialOutcomes![0].Effects);
            runner.Execute("light flint_tinder on dry_crate", DeterministicRandom.Shared);
            Assert.False(HasCondition(runner, "object:comp-camp:hall@dry_crate", "burning"));
            Assert.True(HasCondition(runner, "object:comp-camp:hall@dry_crate", "charred"));

            //    2. Immediate `transform_to` catch (`wax_seal` -> `melted_wax`): Preview MUST predict `transform:melted_wax`, matching runtime!
            ExplainResult waxExplain = InteractionEngine.ExplainLive(runner, "light", "flint_tinder", "wax_seal");
            Assert.Single(waxExplain.MaterialOutcomes!);
            Assert.Equal("melted_wax", waxExplain.MaterialOutcomes![0].TransformTo);
            Assert.Contains("transform:melted_wax", waxExplain.MaterialOutcomes![0].Effects);
            runner.Execute("light flint_tinder on wax_seal", DeterministicRandom.Shared);
            Assert.Contains(ActivePack(runner.State).Copies, c => c.Item.Id == "melted_wax");
            Assert.DoesNotContain(ActivePack(runner.State).Copies, c => c.Item.Id == "wax_seal");

            //    3. Floored creature track damage (`1.5` -> `damage:hp(1)`, `0.5` -> no damage): Preview matches runtime HP loss!
            Definition fireStim = rules.Find(SystemicDefinitions.Stimulus, "comp-rules:fire", out _)!;
            EntityPlace heroPlace = EntityPlace.PartyMember(runner.State.Party[0].Id);
            ExplainResult fracLowExplain = InteractionEngine.ExplainLive(runner, "inspect", null, heroPlace.Key, stimulusOverride: "fire", amountOverride: 0.5m);
            StimulusEngine.ExplainMaterialOutcome fracLow = Assert.Single(fracLowExplain.MaterialOutcomes!);
            Assert.DoesNotContain(fracLow.Effects, e => e.StartsWith("damage:", StringComparison.Ordinal));
            Assert.Contains("no_response", fracLow.Effects);

            ExplainResult fracMidExplain = InteractionEngine.ExplainLive(runner, "inspect", null, heroPlace.Key, stimulusOverride: "fire", amountOverride: 1.5m);
            StimulusEngine.ExplainMaterialOutcome fracMid = Assert.Single(fracMidExplain.MaterialOutcomes!);
            Assert.Contains("damage:hp(1)", fracMid.Effects);

            decimal hpStart = runner.State.Party[0].Tracks["hp"].Current!.Value;
            ConditionClockIndex clockIndex = runner.State.Domains.Get(SystemicDomain.Section).ClockIndex;
            using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(runner.State.Seed, "parity.frac");
            DiceRoller dice = new(DeterministicRandom.Shared, stream);
            StimulusEngine.DeliverStimulus(runner, fireStim, 0.5m, heroPlace, null, StimulusEngine.CurrentGameMs(runner), dice, clockIndex, []);
            Assert.Equal(hpStart, runner.State.Party[0].Tracks["hp"].Current!.Value);
            StimulusEngine.DeliverStimulus(runner, fireStim, 1.5m, heroPlace, null, StimulusEngine.CurrentGameMs(runner), dice, clockIndex, []);
            Assert.Equal(hpStart - 1m, runner.State.Party[0].Tracks["hp"].Current!.Value);
        });
    }

    [Fact]
    public void ExplainLive_DryRun_InlineSpatial_ColdAreaState_NestedBags_ProviderCorpseHook_And_NonTransformableTile()
    {
        using TempModules scratch = new();
        WriteExplainEdgeCasesFixture(scratch);
        string rulesDir = Path.Combine(scratch.Root, "edge-rules");
        string campDir = Path.Combine(scratch.Root, "edge-camp");
        ValidateModules(scratch.Root, TalesDomains.Default, rulesDir, campDir);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 91))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            runner.Begin(DeterministicRandom.Shared);

            // 1) R12000-11: Inline object verbs enforce AreaObjects reach & obstruction in continuous 3D!
            //    - Reachable sign (`near_sign`): explain wins & runtime `read near_sign` succeeds.
            ExplainResult nearSignExplain = InteractionEngine.ExplainLive(runner, "read", null, "near_sign");
            Assert.NotNull(nearSignExplain.WinnerRuleId);
            Assert.Null(nearSignExplain.ExclusionReason);
            IReadOnlyList<PlayFact> nearRead = runner.Execute("read near_sign", DeterministicRandom.Shared);
            Assert.DoesNotContain(nearRead, f => f is RefusedFact);
            Assert.Contains("Welcome to the chamber", string.Join("\n", nearRead.Select(f => f.Describe())), StringComparison.Ordinal);

            //    - Wall-blocked sign (`blocked_sign` behind stone divider wall): explain refuses with `obstruction` & runtime refuses!
            ExplainResult blockedSignExplain = InteractionEngine.ExplainLive(runner, "read", null, "blocked_sign");
            Assert.Null(blockedSignExplain.WinnerRuleId);
            Assert.Equal("obstruction", blockedSignExplain.ExclusionReason);
            Assert.True(blockedSignExplain.Obstructed);
            IReadOnlyList<PlayFact> blockedRead = runner.Execute("read blocked_sign", DeterministicRandom.Shared);
            Assert.Contains(blockedRead, f => f is RefusedFact);

            //    - Distant sign (`far_sign` beyond reticle reach): explain refuses with `reach` & runtime refuses!
            ExplainResult farSignExplain = InteractionEngine.ExplainLive(runner, "read", null, "far_sign");
            Assert.Null(farSignExplain.WinnerRuleId);
            Assert.Equal("reach", farSignExplain.ExclusionReason);
            IReadOnlyList<PlayFact> farRead = runner.Execute("read far_sign", DeterministicRandom.Shared);
            Assert.Contains(farRead, f => f is RefusedFact);

            // 2) R12000-12: Querying a cold object in an unvisited area via TS `explain_interaction` and `ExplainLive`
            //    MUST NOT create saved ObjectStates or suppress authored initial conditions when later entering!
            string preColdSave = SaveFile.ToJson(runner.State, set);
            Assert.False(runner.State.Features.ObjectStates.ContainsKey("edge-camp:cold_vault@cold_brazier"));

            IReadOnlyList<PlayFact> probeColdFacts = runner.Execute("probe-cold", DeterministicRandom.Shared);
            Assert.Contains("cold=object:edge-camp:cold_vault@cold_brazier|edge-camp:cold_vault", string.Join("\n", probeColdFacts.Select(f => f.Describe())), StringComparison.Ordinal);
            Assert.False(runner.State.Features.ObjectStates.ContainsKey("edge-camp:cold_vault@cold_brazier"));
            string postProbeSave = SaveFile.ToJson(runner.State, set);
            // The only change from executing the `probe-cold` command itself is the command counter (+1); zero world/object state created!
            Assert.Equal(
                preColdSave.Replace($"\"commands\": {runner.State.Commands - 1}", $"\"commands\": {runner.State.Commands}", StringComparison.Ordinal),
                postProbeSave);

            ExplainResult coldExplain = InteractionEngine.ExplainLive(runner, "light", "flint_tinder", "object:edge-camp:cold_vault@cold_brazier");
            Assert.Equal("object:edge-camp:cold_vault@cold_brazier", coldExplain.SelectedPlace);
            Assert.False(runner.State.Features.ObjectStates.ContainsKey("edge-camp:cold_vault@cold_brazier"));
            Assert.Equal(postProbeSave, SaveFile.ToJson(runner.State, set));

            // 2b) R12000-15: Querying an untouched NPC's inventory (`actoritem:` exact place via TS `explain_interaction`,
            //     and a `to: "contents"` rule against the NPC actor) MUST NOT create persistent ObjectStates!
            string preMerchantSave = SaveFile.ToJson(runner.State, set);
            Assert.False(runner.State.Features.ObjectStates.ContainsKey("actor:edge-camp:cold_vault@merchant"));
            IReadOnlyList<PlayFact> probeMerchantFacts = runner.Execute("probe-merchant", DeterministicRandom.Shared);
            Assert.Contains("merchant_item=actoritem:edge-camp:cold_vault@merchant:0|edge-camp:cold_vault", string.Join("\n", probeMerchantFacts.Select(f => f.Describe())), StringComparison.Ordinal);
            Assert.False(runner.State.Features.ObjectStates.ContainsKey("actor:edge-camp:cold_vault@merchant"));
            string postMerchantProbeSave = SaveFile.ToJson(runner.State, set);
            Assert.Equal(
                preMerchantSave.Replace($"\"commands\": {runner.State.Commands - 1}", $"\"commands\": {runner.State.Commands}", StringComparison.Ordinal),
                postMerchantProbeSave);

            ExplainResult merchantContentsExplain = InteractionEngine.ExplainLive(runner, "scorch", "flint_tinder", "actor:edge-camp:cold_vault@merchant");
            Assert.Equal("edge-rules:scorch_actor_contents", merchantContentsExplain.WinnerRuleId);
            Assert.Equal("transmitted", merchantContentsExplain.Transmission);
            Assert.Contains(merchantContentsExplain.MaterialOutcomes!, o => o.AppliedConditions.Contains("edge-rules:burning"));
            Assert.False(runner.State.Features.ObjectStates.ContainsKey("actor:edge-camp:cold_vault@merchant"));
            Assert.Equal(postMerchantProbeSave, SaveFile.ToJson(runner.State, set));

            // 3) R12000-13 & R12000-5: Two-level nested ordinary open bag (outer_bag -> inner_bag without `exposed_contents` -> dry_scroll):
            //    `to: "contents"` explain MUST allow both hops cleanly with ZERO contradictory external-exposure denials, matching execution!
            StowItemInContainer(runner, "dry_scroll", "inner_bag");
            StowItemInContainer(runner, "inner_bag", "outer_bag");
            ExplainResult nestedBagExplain = InteractionEngine.ExplainLive(runner, "heat", "flint_tinder", "outer_bag");
            Assert.Equal("edge-rules:heat_contents", nestedBagExplain.WinnerRuleId);
            Assert.Equal("transmitted", nestedBagExplain.Transmission);
            Assert.Null(nestedBagExplain.ExclusionReason);
            Assert.NotNull(nestedBagExplain.MaterialOutcomes);
            Assert.Contains(nestedBagExplain.MaterialOutcomes!, o => o.AppliedConditions.Contains("edge-rules:burning"));
            Assert.DoesNotContain(nestedBagExplain.MaterialOutcomes!.SelectMany(o => o.Transmissions), t => !t.Allowed);

            runner.Execute("heat flint_tinder on outer_bag", DeterministicRandom.Shared);
            ItemCopy outerBag = ActivePack(runner.State).Copies.Single(c => c.Item.Id == "outer_bag");
            ItemCopy innerBag = outerBag.Contents!.Single(c => c is not null && c.Item.Id == "inner_bag")!;
            ItemCopy nestedScroll = innerBag.Contents!.Single(c => c is not null && c.Item.Id == "dry_scroll")!;
            Assert.Contains(nestedScroll.Conditions, c => c.Condition.Id == "burning");

            // 4) R12000-13 & R12000-5: Provider-owned parent without container JSON (`corpse:` with loot) + `systemic.transmit` hook veto:
            Definition scrollDef = rules.Find(DefinitionTypes.Item, "edge-rules:dry_scroll", out _)!;
            TacticsState tState = TacticsDomain.StateOf(runner.State.Domains);
            tState.Corpses.Add(new TacticalCorpse
            {
                Id = "corpse_1",
                Area = "edge-camp:hall",
                SourceBodyId = "fallen_scout",
                Name = "Fallen Scout",
                X = 2.0,
                Y = 3.0,
                Z = 0.0,
                ExpiresAtMs = 999999,
                Items = { ItemCopy.Default(scrollDef) },
            });
            string corpsePlace = "corpse:edge-camp:hall@corpse_1";

            // Hook vetoes fire crossing corpse contents -> explain reports `hook_denied` + empty outcomes, matching execution!
            runner.Execute("enable-corpse-veto", DeterministicRandom.Shared);
            ExplainResult corpseVetoExplain = InteractionEngine.ExplainLive(runner, "scorch", "flint_tinder", corpsePlace);
            Assert.Equal("edge-rules:scorch_corpse_contents", corpseVetoExplain.WinnerRuleId);
            Assert.Equal("hook_denied", corpseVetoExplain.Transmission);
            Assert.Equal("hook_denied", corpseVetoExplain.ExclusionReason);
            Assert.Empty(corpseVetoExplain.MaterialOutcomes!);

            runner.Execute($"scorch flint_tinder on {corpsePlace}", DeterministicRandom.Shared);
            Assert.DoesNotContain(tState.Corpses.Single(c => c.Id == "corpse_1").Items[0].Conditions, c => c.Condition.Id == "burning");

            // Hook allows fire crossing corpse contents -> explain reports `transmitted` + child burning, matching execution!
            runner.Execute("disable-corpse-veto", DeterministicRandom.Shared);
            ExplainResult corpseAllowExplain = InteractionEngine.ExplainLive(runner, "scorch", "flint_tinder", corpsePlace);
            Assert.Equal("edge-rules:scorch_corpse_contents", corpseAllowExplain.WinnerRuleId);
            Assert.Equal("transmitted", corpseAllowExplain.Transmission);
            Assert.Null(corpseAllowExplain.ExclusionReason);
            Assert.Contains(corpseAllowExplain.MaterialOutcomes!, o => o.AppliedConditions.Contains("edge-rules:burning"));

            runner.Execute($"scorch flint_tinder on {corpsePlace}", DeterministicRandom.Shared);
            Assert.Contains(tState.Corpses.Single(c => c.Id == "corpse_1").Items[0].Conditions, c => c.Condition.Id == "burning");

            // 5) Now enter `cold_vault` normally -> verify R12000-12 authored starting `lit` condition initialized cleanly
            //    AND verify R12000-14 non-transformable tile (`meltable` + `flammable`) skips immediate `transform_to` and reports `apply:burning`!
            runner.Execute("act enter_vault", DeterministicRandom.Shared);
            Assert.Equal("edge-camp:cold_vault", runner.State.Area.QualifiedId);
            Assert.True(HasCondition(runner, "object:edge-camp:cold_vault@cold_brazier", "lit"),
                "Entering cold_vault must apply cold_brazier's authored starting `lit` condition (not suppressed by earlier explain).");

            // Also verify R12000-11 on a grid area (`cold_vault`): distant/wall-blocked inline sign is refused by explain & runtime!
            ExplainResult gridFarSign = InteractionEngine.ExplainLive(runner, "read", null, "vault_far_sign");
            Assert.Null(gridFarSign.WinnerRuleId);
            Assert.Equal("reach", gridFarSign.ExclusionReason);

            // R12000-14: Tile at [1, 1] in `cold_vault` carries both `meltable` (immediate `transform_to: melted_wax`) and `flammable` (`becomes: burning`).
            // Tiles have no TransformInto callback -> preview MUST NOT report `transform:melted_wax`, MUST continue to `apply:burning`, matching runtime!
            string tilePlace = "tile:edge-camp:cold_vault@1,1";
            string preTileSave = SaveFile.ToJson(runner.State, set);
            ExplainResult tileExplain = InteractionEngine.ExplainLive(runner, "inspect", null, tilePlace, stimulusOverride: "fire", amountOverride: 2m);
            // Dry-run on cold tile must also NOT mutate TileConditions!
            Assert.Equal(preTileSave, SaveFile.ToJson(runner.State, set));
            StimulusEngine.ExplainMaterialOutcome tileOutcome = Assert.Single(tileExplain.MaterialOutcomes!);
            Assert.Null(tileOutcome.TransformTo);
            Assert.DoesNotContain(tileOutcome.Effects, e => e.StartsWith("transform:", StringComparison.Ordinal));
            Assert.Contains("apply:burning", tileOutcome.Effects);
            Assert.Contains("edge-rules:burning", tileOutcome.AppliedConditions);

            // Runtime execution on the same tile matches preview: catches `burning` and does not transform.
            Definition fireStim = rules.Find(SystemicDefinitions.Stimulus, "edge-rules:fire", out _)!;
            ConditionClockIndex clockIndex = runner.State.Domains.Get(SystemicDomain.Section).ClockIndex;
            using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(runner.State.Seed, "tile.parity");
            DiceRoller dice = new(DeterministicRandom.Shared, stream);
            StimulusEngine.DeliverStimulus(runner, fireStim, 2m, EntityPlace.Tile("edge-camp:cold_vault", 1, 1), null, StimulusEngine.CurrentGameMs(runner), dice, clockIndex, []);
            Assert.True(HasCondition(runner, tilePlace, "burning"));
        });
    }

    [Fact]
    public void SdkOnlyBeacons_Concealment_BareHints_UnaryUse_And_FourModuleDecisionPoints_ComposedProof()
    {
        ConcealedSdkTargetDomain concealedDomain = new();
        DomainRegistry withBeacons = TalesDomains.Build([new BeaconDomain(), concealedDomain]);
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

            // 1) SDK-only BeaconDomain appears in continuous 3D reticle/nearby inspection AND `tales interact explain`,
            //    while concealed SDK target (`concealed:dp-camp:watch@hidden_sigil`) stays hidden from `targets` and focus (R12000-3)!
            WorldTargetsFact targetsFact = Assert.Single(runner.Execute("targets", DeterministicRandom.Shared).OfType<WorldTargetsFact>());
            Assert.Contains(targetsFact.Candidates, t => t.Place == "beacon:dp-camp:hill" && t.Kind == "beacon");
            Assert.DoesNotContain(targetsFact.Candidates, t => t.Place == ConcealedSdkTargetDomain.HiddenPlace);
            Assert.NotEqual("hidden_sigil", targetsFact.FocusedId);
            Assert.NotEqual(ConcealedSdkTargetDomain.HiddenPlace, targetsFact.Candidates.FirstOrDefault(c => c.Focused)?.Place);

            // Concealed SDK target STILL receives spatial fire emission (`to: "adjacent"` from nearby Beacon `hill`)!
            runner.Execute("flare hill", DeterministicRandom.Shared);
            Assert.True(concealedDomain.FireDeliveries > 0, "Concealed SDK target must still receive spatial stimulus emissions.");

            // 2) Bare-item command hint (`ignite flint_tinder`) discovers in-reach SDK Beacon `hill` via EnumerateSpatialTargets (R12000-2)!
            IReadOnlyList<PlayFact> bareHintFacts = runner.Execute("ignite flint_tinder", DeterministicRandom.Shared);
            RefusedFact bareHint = Assert.Single(bareHintFacts.OfType<RefusedFact>());
            Assert.Contains("in reach:", bareHint.Reason, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("hill", bareHint.Reason, StringComparison.OrdinalIgnoreCase);

            ExplainResult beaconExplain = InteractionEngine.ExplainLive(runner, "ignite", "flint_tinder", "hill");
            Assert.Equal("beacon:dp-camp:hill", beaconExplain.SelectedPlace);
            Assert.Equal("dp-camp:watch", beaconExplain.SelectedArea);
            Assert.Equal("beacon", beaconExplain.TargetKind);
            Assert.Equal("dp-rules:ignite_beacon", beaconExplain.WinnerRuleId);

            // 3) SDK-only Beacon works through binary authored systemic verb (`ignite flint_tinder on hill`):
            IReadOnlyList<PlayFact> verbFacts = runner.Execute("ignite flint_tinder on hill", DeterministicRandom.Shared);
            Assert.Contains(verbFacts.OfType<BeaconLitFact>(), b => b.Beacon == "dp-camp:hill");
            Assert.Contains(verbFacts.OfType<BeaconLitFact>(), b => b.Beacon == "dp-camp:ridge");

            // 4) Unary `use` on SDK Beacon dispatches authored `use_beacon` rule for BOTH named `use cairn`
            //    AND focused bare `use` (instead of falling through to generic "activated") (R12000-4)!
            IReadOnlyList<PlayFact> namedUseFacts = runner.Execute("use cairn", DeterministicRandom.Shared);
            Assert.Contains(namedUseFacts.OfType<InteractionRuleFact>(), f => f.RuleId == "dp-rules:use_beacon");
            Assert.Contains(namedUseFacts.OfType<BeaconLitFact>(), b => b.Beacon == "dp-camp:cairn");

            // Position directly facing `brazier` [3, 5, 0] with downward pitch toward the beacon so the reticle focuses `beacon:dp-camp:brazier`, then issue bare `use`:
            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
            pose.Place(runner.State.Area, new WorldPose(new WorldPoint("dp-camp:watch", 1.8, 5.0, 0.0), 90.0, -45.0));
            WorldTargetsFact brazierTargets = Assert.Single(runner.Execute("targets", DeterministicRandom.Shared).OfType<WorldTargetsFact>());
            Assert.Equal("beacon:dp-camp:brazier", brazierTargets.Candidates.FirstOrDefault(c => c.Focused)?.Place);
            IReadOnlyList<PlayFact> bareUseFacts = runner.Execute("use", DeterministicRandom.Shared);
            Assert.Contains(bareUseFacts.OfType<InteractionRuleFact>(), f => f.RuleId == "dp-rules:use_beacon");
            Assert.Contains(bareUseFacts.OfType<BeaconLitFact>(), b => b.Beacon == "dp-camp:brazier");

            // 5) Decision point #1: `stimulus.delivered` carries exact `target_area`:
            Assert.Contains("dp-camp:watch", runner.State.Variables["stim_areas"].Text, StringComparison.Ordinal);

            // 6) Decision point #2: `systemic.transmit` hook refuses heat through an otherwise-open pouch when
            //    block_pouch_heat is true (rag stays unburned), and transmits when block_pouch_heat is false (rag ignites!):
            string pouchPlace = PlaceOfPackItem(runner.State, "open_pouch");
            runner.Execute($"burn-pouch {pouchPlace}", DeterministicRandom.Shared);
            Assert.DoesNotContain(NestedItemInContainer(runner.State, "open_pouch", "tinder_rag").Conditions, c => c.Condition.Id == "burning");

            runner.Execute("allow-pouch-heat", DeterministicRandom.Shared);
            runner.Execute($"burn-pouch {pouchPlace}", DeterministicRandom.Shared);
            Assert.Contains(NestedItemInContainer(runner.State, "open_pouch", "tinder_rag").Conditions, c => c.Condition.Id == "burning");

            // 7) Decision point #3: `movement.committed` fires on continuous movement with mover, area, steps:
            runner.Execute("move east 1", DeterministicRandom.Shared);
            Assert.Contains("party:continuous:dp-camp:watch", runner.State.Variables["move_log"].Text, StringComparison.Ordinal);

            // 8) Decision point #4: `tactics.behavior_guard` transitions sentry to "investigate" when sound stimulus arrives:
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

                // High ledge target at z=4.8 (horizontally close, vertically beyond reach 3.0) -> excluded by 3D reach!
                ExplainResult highExplain = InteractionEngine.ExplainLive(runner, "light", "flint_tinder", "ledge_crate");
                Assert.Equal("reach", highExplain.ExclusionReason);
                Assert.True(highExplain.Distance > 3.0);

                // Clear ground target -> ignites cleanly!
                runner.Execute("light flint_tinder on dry_crate", DeterministicRandom.Shared);
                Assert.True(HasCondition(runner, "object:comp-camp:hall@dry_crate", "burning"));
            });
        }

        // B) Cross-timing-mode equivalence (turn, stepped, real_time) at equivalent game time and across save/reload (R12000-9):
        //    Record every `stimulus.delivered` (stimulus, target, game_ms) via TS listener and assert EXACT
        //    delivery count, recipients, and game timestamps match identically across all 3 modes AND reloaded runs!
        Dictionary<string, string> logsByMode = new(StringComparer.Ordinal);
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

            // Advance both by 60s (1 minute) of equivalent game time -> burning crate emits fire to adjacent kindling at exact 60,000ms!
            AdvanceGameTime(straight, mode, minutes: 1);
            AdvanceGameTime(reloaded, mode, minutes: 1);
            Assert.True(HasCondition(straight, "object:tm-camp:room@kindling", "burning"), $"Mode={mode}: adjacent kindling must ignite at +1m.");
            Assert.True(HasCondition(reloaded, "object:tm-camp:room@kindling", "burning"), $"Mode={mode}: reloaded adjacent kindling must ignite at +1m.");
            string straight1m = straight.State.Variables["delivery_log"].Text;
            string reloaded1m = reloaded.State.Variables["delivery_log"].Text;
            Assert.Equal(straight1m, reloaded1m);
            // Exactly ONE emission delivery to kindling at exact game_ms=60000:
            string[] entries1m = straight1m.Split('|', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(1, entries1m.Count(e => e == "tm-rules:fire@object:tm-camp:room@kindling@60000"));

            // Advance both by +2m (total 3m = 180_000ms game time) -> dry_crate expires from burning to charred identically in all 3 modes & across reload!
            AdvanceGameTime(straight, mode, minutes: 2);
            AdvanceGameTime(reloaded, mode, minutes: 2);
            Assert.False(HasCondition(straight, "object:tm-camp:room@dry_crate", "burning"), $"Mode={mode}: dry_crate burning must expire by 3m.");
            Assert.True(HasCondition(straight, "object:tm-camp:room@dry_crate", "charred"), $"Mode={mode}: dry_crate must become charred at 3m.");
            Assert.False(HasCondition(reloaded, "object:tm-camp:room@dry_crate", "burning"), $"Mode={mode}: reloaded dry_crate burning must expire by 3m.");
            Assert.True(HasCondition(reloaded, "object:tm-camp:room@dry_crate", "charred"), $"Mode={mode}: reloaded dry_crate must become charred at 3m.");
            Assert.Equal(StimulusEngine.CurrentGameMs(straight), StimulusEngine.CurrentGameMs(reloaded));

            string straight3m = straight.State.Variables["delivery_log"].Text;
            string reloaded3m = reloaded.State.Variables["delivery_log"].Text;
            Assert.Equal(straight3m, reloaded3m);
            logsByMode[mode] = straight3m;
        }

        // Exact delivery count, recipients, and game_ms timestamps MUST be identical across turn, stepped, and real_time!
        Assert.Equal(logsByMode["turn"], logsByMode["stepped"]);
        Assert.Equal(logsByMode["turn"], logsByMode["real_time"]);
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
        //   2. Torch: light flint_tinder on wall_sconce -> light_torch overrides light_flammable & sets lit.
        //   3. Crate + real emission -> Scout (NO bridge script, NO direct member-place bypass!):
        //      Place goblin_scout at [4, 3] adjacent to dry_crate [3, 3] and add a real second floor (`lower_vault`)
        //      with `vault_goblin` at [6, 4] (same coordinates as abyss_anteroom's `mire_ooze`) in the temporary copy
        //      of `underworlds-sim/sandbox.json` + a `descend` teleport action in `campaign.json`.
        //      Ignite dry_crate -> teleport party to `lower_vault` (offscreen!) -> at +3s dry_crate's REAL burning
        //      adjacent emission deals 2 fire damage to goblin_scout in abyss_anteroom.
        //   4. Nested loot: stow stateful pitch_torch inside leather_satchel, drop & recover across save/reload.
        //   5. Offscreen lethal burning kill + local corpse drop: advance time in `lower_vault` until dry_crate's
        //      real emissions kill goblin_scout OFFSCREEN in `abyss_anteroom` -> goblin_scout is defeated in
        //      abyss_anteroom and drops a local `TacticalCorpse` in `underworlds-sim:abyss_anteroom` while party
        //      remains in `underworlds-sim:lower_vault`!
        //   6. Cross-floor isolation: deliver tile fire at `(6, 4)` in `underworlds-sim:lower_vault` -> hits
        //      `vault_goblin` in `lower_vault` (positive recipient) while `mire_ooze` at `(6, 4)` in
        //      `underworlds-sim:abyss_anteroom` stays untouched (negative recipient)!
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

        // Layer test-only multi-floor fixture extension onto the temp copy of `underworlds-sim` (real `underworlds-rules` untouched):
        //  - Enable corpse_ttl_ms on anteroom_tactics and position goblin_scout adjacent to dry_crate at [4, 3].
        //  - Add a second floor area `lower_vault` with `vault_goblin` at [6, 4] (same cell as mire_ooze in abyss_anteroom)
        //    plus a `to_lower_vault` teleport event and `descend` campaign action.
        string sandboxPath = Path.Combine(simDir, "sandbox.json");
        JsonArray sandboxDefs = JsonNode.Parse(File.ReadAllText(sandboxPath))!.AsArray();
        JsonObject anteroomTactics = sandboxDefs.Select(n => n!.AsObject()).Single(o => o["id"]?.GetValue<string>() == "anteroom_tactics");
        anteroomTactics["corpse_ttl_ms"] = 60000;
        JsonObject scoutDef = anteroomTactics["bodies"]!.AsArray().Select(n => n!.AsObject()).Single(b => b["id"]?.GetValue<string>() == "goblin_scout");
        scoutDef["at"] = new JsonArray(4, 3);
        scoutDef.Remove("behavior"); // Keep stationary beside dry_crate so crate emission deterministically hits it.

        JsonNode lowerVaultArea = JsonNode.Parse(sandboxDefs[0]!.ToJsonString())!;
        lowerVaultArea["id"] = "lower_vault";
        lowerVaultArea["name"] = "Lower Vault";
        lowerVaultArea.AsObject().Remove("objects");
        sandboxDefs.Add(lowerVaultArea);
        sandboxDefs.Add(JsonNode.Parse("""
            {
              "type": "tactics",
              "id": "vault_tactics",
              "area": "lower_vault",
              "factions": {
                "party": { "hostile_to": ["goblins"] },
                "goblins": { "hostile_to": ["party"] }
              },
              "bodies": [
                { "id": "party", "body": "underworlds-rules:explorer_body", "party": true },
                {
                  "id": "vault_goblin",
                  "body": "underworlds-rules:goblin_body",
                  "name": "Vault Goblin",
                  "at": [6, 4],
                  "facing": "north",
                  "members": [{ "character": "underworlds-rules:tunnel_goblin" }]
                }
              ]
            }
            """)!);
        sandboxDefs.Add(JsonNode.Parse("""
            { "type": "event", "id": "to_lower_vault", "kind": "teleport", "area": "lower_vault", "entry": "start" }
            """)!);
        File.WriteAllText(sandboxPath, sandboxDefs.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        string campPath = Path.Combine(simDir, "campaign.json");
        JsonArray campDefs = JsonNode.Parse(File.ReadAllText(campPath))!.AsArray();
        JsonObject uwCamp = campDefs.Select(n => n!.AsObject()).Single(o => o["type"]?.GetValue<string>() == "campaign");
        JsonArray actions = uwCamp["actions"]?.AsArray() ?? [];
        actions.Add(JsonNode.Parse("""{ "id": "descend", "label": "Descend to Lower Vault", "event": "to_lower_vault" }""")!);
        uwCamp["actions"] = actions;
        File.WriteAllText(campPath, campDefs.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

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

        // Case 2 (Nested loot): stow stateful pitch_torch inside leather_satchel, drop & recover across save/reload!
        runner.Execute("unequip 1 pitch_torch", DeterministicRandom.Shared);
        StowItemInContainer(runner, "pitch_torch", "leather_satchel");
        Assert.Equal("pitch_torch", NestedItemInContainer(runner.State, "leather_satchel", "pitch_torch").Item.Id);
        string satchelPlace = PlaceOfPackItem(runner.State, "leather_satchel");
        runner.Execute($"drop {satchelPlace}", DeterministicRandom.Shared);
        string floorDropJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> dropProblems = [];
        CampaignState? reloadedDrop = SaveFile.Read(Encoding.UTF8.GetBytes(floorDropJson), "uw-nested.json", set, dropProblems);
        Assert.NotNull(reloadedDrop);
        Assert.Empty(dropProblems);
        CampaignRunner resumedDrop = new(rules, reloadedDrop!);
        resumedDrop.Execute("take leather_satchel", DeterministicRandom.Shared);
        Assert.Equal("pitch_torch", NestedItemInContainer(resumedDrop.State, "leather_satchel", "pitch_torch").Item.Id);

        // Case 3 (Crate -> Scout via REAL burning emission, NO bridge script, NO direct member-place bypass!):
        TacticsState tactics = TacticsDomain.StateOf(runner.State.Domains);
        var scout = tactics.Areas["underworlds-sim:abyss_anteroom"]["goblin_scout"];
        string scoutMemberId = scout.Members.Keys.Single();
        decimal scoutHpStart = runner.State.Member(scout, scoutMemberId).Tracks["hp"].Current!.Value;
        Assert.Equal(10m, scoutHpStart);

        runner.Execute("light flint_tinder on dry_crate", DeterministicRandom.Shared);
        Assert.True(HasCondition(runner, "object:underworlds-sim:abyss_anteroom@dry_crate", "burning"));

        // Move party OFFSCREEN to second floor (`lower_vault`) immediately after igniting dry_crate!
        runner.Execute("act descend", DeterministicRandom.Shared);
        Assert.Equal("underworlds-sim:lower_vault", runner.State.Area.QualifiedId);

        // Advance 3s while in `lower_vault` -> dry_crate's REAL `burning` emission in offscreen `abyss_anteroom`
        // pulses fire (amount=2, to=adjacent) and damages goblin_scout at [4, 3] by 2 HP (10 -> 8)!
        runner.Execute("wait 3s", DeterministicRandom.Shared);
        Assert.Equal(scoutHpStart - 2m, runner.State.Member(scout, scoutMemberId).Tracks["hp"].Current!.Value);

        // Case 4 (Offscreen lethal kill & local corpse drop):
        // Advance +12s more (total 15s = 5 pulses * 2 fire = 10 HP) while party stays in `lower_vault`!
        // goblin_scout dies OFFSCREEN in `abyss_anteroom` and drops a local corpse in `underworlds-sim:abyss_anteroom`!
        runner.Execute("wait 12s", DeterministicRandom.Shared);
        Assert.Equal("underworlds-sim:lower_vault", runner.State.Area.QualifiedId);
        Assert.True(tactics.Defeated.TryGetValue("underworlds-sim:abyss_anteroom", out SortedSet<string>? defeated)
            && defeated.Contains("goblin_scout"),
            "Expected goblin_scout to be defeated offscreen by dry_crate's real burning emissions.");
        Assert.Contains(tactics.Corpses, c => c.Area == "underworlds-sim:abyss_anteroom" && c.SourceBodyId == "goblin_scout");

        // Case 5 (Cross-floor isolation with REAL second floor):
        // Emit fire to `cell` at [6, 4] in `underworlds-sim:lower_vault` via `ResolveEmissionTargets` ->
        //   - Positive recipient: `vault_goblin` at [6, 4] in `underworlds-sim:lower_vault` TAKES 5 fire damage!
        //   - Negative recipient: `mire_ooze` at [6, 4] in `underworlds-sim:abyss_anteroom` stays completely UNTOUCHED!
        var vaultGoblin = tactics.Areas["underworlds-sim:lower_vault"]["vault_goblin"];
        string vaultGoblinMemberId = vaultGoblin.Members.Keys.Single();
        decimal vaultHpBefore = runner.State.Member(vaultGoblin, vaultGoblinMemberId).Tracks["hp"].Current!.Value;

        var slime = tactics.Areas["underworlds-sim:abyss_anteroom"]["mire_ooze"];
        string slimeMemberId = slime.Members.Keys.Single();
        decimal slimeHpBefore = runner.State.Member(slime, slimeMemberId).Tracks["hp"].Current!.Value;
        Assert.Equal(6, slime.X);
        Assert.Equal(4, slime.Y);

        Definition fireStim = rules.Find(SystemicDefinitions.Stimulus, "underworlds-rules:fire", out _)!;
        ConditionClockIndex clockIndex = runner.State.Domains.Get(SystemicDomain.Section).ClockIndex;
        using ITalesRandomStream stream = DeterministicRandom.Shared.CreateScoped(runner.State.Seed, "uw.crossfloor");
        DiceRoller dice = new(DeterministicRandom.Shared, stream);
        long nowMs = StimulusEngine.CurrentGameMs(runner);
        ResolvedEntity vaultTileSource = StimulusEngine.Resolve(runner, EntityPlace.Tile("underworlds-sim:lower_vault", 6, 4))!;
        List<EntityPlace> cellRecipients = StimulusEngine.ResolveEmissionTargets(
            runner,
            vaultTileSource,
            "cell",
            respect: null,
            stimulus: fireStim,
            amount: 5m,
            nowMs: nowMs,
            dice: dice);
        Assert.NotEmpty(cellRecipients);
        Assert.All(cellRecipients, p =>
        {
            Assert.Contains("underworlds-sim:lower_vault", p.Key, StringComparison.Ordinal);
            Assert.Equal("underworlds-sim:lower_vault", StimulusEngine.Resolve(runner, p)!.AreaId);
        });
        foreach (EntityPlace rec in cellRecipients)
        {
            StimulusEngine.DeliverStimulus(runner, fireStim, 5m, rec, vaultTileSource.Place, nowMs, dice, clockIndex, []);
        }

        Assert.Equal(vaultHpBefore - 5m, runner.State.Member(vaultGoblin, vaultGoblinMemberId).Tracks["hp"].Current!.Value);
        Assert.Equal(slimeHpBefore, runner.State.Member(slime, slimeMemberId).Tracks["hp"].Current!.Value);
    }

    [OptionalSiblingRepoFact("tales-ultima", "modules/u4-unified/module.json")]
    public void RealUltima_Britannia_Movement_ActorAndObjectInteraction_Explain_And_GridComparison()
    {
        // Real committed tales-ultima@63795b2 proof (100% isolated from dirty working-tree edits, including ultima-art):
        //   1. Continuous 3D `u4-unified:britannia`: movement, real object verb (`read u4_royal_proclamation` returning
        //      authored proclamation text with zero refusal + dry-run explain), and real actor talk (`talk Sheila`).
        //   2. Real existing grid campaign vs continuous comparison on committed tales-ultima@63795b2:
        //      `modules/u4-bench` (grid tilemap overhead campaign) vs `modules/u4-unified` (continuous 3D overworld),
        //      both sharing `u4-rules` + `ultima-base-rules` and identical `step_events` (16-step food/moon/wind cadence).
        string ultimaRepo = Path.GetFullPath(Path.Combine(RepoRoot, "..", "tales-ultima"));
        using TempModules snapshot = new();
        ExportCommittedArchive(ultimaRepo, UltimaBaselineCommit, snapshot.Root,
            "modules/u4-unified",
            "modules/u4-bench",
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
        string u4Bench = Path.Combine(modulesRoot, "u4-bench");
        ValidateModules(modulesRoot, TalesDomains.Default, u4Unified, u4Bench);

        ModuleSet unifiedSet = ModuleLoader.Load(u4Unified, [modulesRoot], domains: TalesDomains.Default);
        Assert.True(unifiedSet.IsValid, string.Join(Environment.NewLine, unifiedSet.Diagnostics));
        RuleSet unifiedRules = unifiedSet.Rules!;
        Definition unifiedCampaign = unifiedRules.OfType(DefinitionTypes.Campaign).Single();

        ModuleSet benchSet = ModuleLoader.Load(u4Bench, [modulesRoot], domains: TalesDomains.Default);
        Assert.True(benchSet.IsValid, string.Join(Environment.NewLine, benchSet.Diagnostics));
        RuleSet benchRules = benchSet.Rules!;
        Definition benchCampaign = benchRules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner run = new(unifiedRules, CampaignRunner.NewState(unifiedRules, unifiedCampaign, CampaignRunner.StartingParty(unifiedRules, unifiedCampaign)!, seed: 42))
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
            double groundPlaza = AreaTerrain.Of(unifiedRules, run, run.State.Area).GroundAt(1180.5, 1318.0);
            pose.Place(run.State.Area, new WorldPose(new WorldPoint(run.State.Area.QualifiedId, 1180.5, 1318.0, groundPlaza), 0.0));
            run.State.X = 1180;
            run.State.Y = 1318;

            // 1) Move north toward Royal Proclamation and verify real Britannia object discovery, dry-run explain,
            //    and authored `read` verb (alias of `look`) returning the proclamation text with zero refusal (R12000-1)!
            run.Execute("move north 1", DeterministicRandom.Shared);
            Assert.True(run.State.ElapsedSteps >= 1);
            WorldTargetsFact plazaTargets = Assert.Single(run.Execute("targets", DeterministicRandom.Shared).OfType<WorldTargetsFact>());
            Assert.Contains(plazaTargets.Candidates, t => t.Id == "u4_royal_proclamation");

            string preExplainSave = SaveFile.ToJson(run.State, unifiedSet);
            ExplainResult objExplain = InteractionEngine.ExplainLive(run, "read", null, "u4_royal_proclamation");
            Assert.Equal("object:u4-unified:britannia@u4_royal_proclamation", objExplain.SelectedPlace);
            Assert.Equal("u4-unified:britannia", objExplain.SelectedArea);
            Assert.NotNull(objExplain.WinnerRuleId);
            Assert.Equal(preExplainSave, SaveFile.ToJson(run.State, unifiedSet));

            IReadOnlyList<PlayFact> readFacts = run.Execute("read u4_royal_proclamation", DeterministicRandom.Shared);
            Assert.DoesNotContain(readFacts, f => f is RefusedFact);
            string readText = string.Join("\n", readFacts.Select(f => f.Describe()));
            Assert.Contains("Lord British awaits thee in Castle Britannia's Throne Room", readText, StringComparison.Ordinal);

            // 2) Move to Sheila (`u4_lcb_1_6` at [1166, 1331]) and verify real Britannia actor discovery & talk interaction:
            double groundSheila = AreaTerrain.Of(unifiedRules, run, run.State.Area).GroundAt(1166.5, 1332.5);
            pose.Place(run.State.Area, new WorldPose(new WorldPoint(run.State.Area.QualifiedId, 1166.5, 1332.5, groundSheila), 0.0));
            run.State.X = 1166;
            run.State.Y = 1332;
            WorldTargetsFact actorTargets = Assert.Single(run.Execute("targets", DeterministicRandom.Shared).OfType<WorldTargetsFact>());
            Assert.Contains(actorTargets.Candidates, t => t.Id == "u4_lcb_1_6" && t.Place == "actor:u4-unified:britannia@u4_lcb_1_6");

            IReadOnlyList<PlayFact> talkFacts = run.Execute("talk Sheila", DeterministicRandom.Shared);
            Assert.DoesNotContain(talkFacts, f => f is RefusedFact);
            Assert.True(run.IsAwaitingInput() || talkFacts.OfType<TextFact>().Any() || talkFacts.OfType<AskFact>().Any(),
                "Expected real Britannia actor talk interaction with Sheila to open dialogue or emit speech.");

            // 3) Real existing grid campaign (`u4-bench` @ 63795b2) vs continuous overworld (`u4-unified` @ 63795b2) cadence comparison (R12000-1):
            CampaignRunner gridRun = new(benchRules, CampaignRunner.NewState(benchRules, benchCampaign, CampaignRunner.StartingParty(benchRules, benchCampaign)!, seed: 42));
            gridRun.Begin(DeterministicRandom.Shared);
            for (int q = 0; q < 7; q++)
            {
                gridRun.Execute("1", DeterministicRandom.Shared);
            }

            CampaignRunner contRun = new(unifiedRules, CampaignRunner.NewState(unifiedRules, unifiedCampaign, CampaignRunner.StartingParty(unifiedRules, unifiedCampaign)!, seed: 42))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            contRun.Begin(DeterministicRandom.Shared);
            for (int q = 0; q < 7; q++)
            {
                contRun.Execute("1", DeterministicRandom.Shared);
            }

            // Place continuous party on open flat Britannia ground (`bank_plaza` road) and step both campaigns through
            // exact step 15 (before 16-step upkeep/moon cadence) and step 16 (first 16-step tick)!
            ContinuousPoseState contPose = ContinuousWorldDomain.StateOf(contRun.State.Domains);
            double gStart = AreaTerrain.Of(unifiedRules, contRun, contRun.State.Area).GroundAt(1180.5, 1318.0);
            contPose.Place(contRun.State.Area, new WorldPose(new WorldPoint(contRun.State.Area.QualifiedId, 1180.5, 1318.0, gStart), 0.0));

            int gridFood0 = CountItemInPack(gridRun.State, "food");
            int contFood0 = CountItemInPack(contRun.State, "food");
            decimal gridMoon0 = gridRun.State.Variables["moon_phase"].Number;
            decimal contMoon0 = contRun.State.Variables["moon_phase"].Number;

            // Walk back-and-forth on passable road tiles in grid `u4-bench:britain` and continuous `u4-unified:britannia`:
            for (int step = 0; step < 15; step++)
            {
                gridRun.Execute(step % 2 == 0 ? "south" : "north", DeterministicRandom.Shared);
            }

            int contToggle = 0;
            while (contRun.State.ElapsedSteps < 15)
            {
                contRun.Execute((contToggle++ % 2 == 0) ? "move south 0.25" : "move north 0.25", DeterministicRandom.Shared);
            }

            Assert.Equal(15, gridRun.State.ElapsedSteps);
            Assert.Equal(15, contRun.State.ElapsedSteps);
            Assert.Equal(gridRun.State.Variables["moves"].Number, contRun.State.Variables["moves"].Number);
            Assert.Equal(gridFood0, CountItemInPack(gridRun.State, "food"));
            Assert.Equal(contFood0, CountItemInPack(contRun.State, "food"));
            Assert.Equal(gridMoon0, gridRun.State.Variables["moon_phase"].Number);
            Assert.Equal(contMoon0, contRun.State.Variables["moon_phase"].Number);

            // Step 16 triggers the shared 16-step `food_upkeep` and `moon_tick` cadence in BOTH existing grid `u4-bench` and continuous `u4-unified`!
            gridRun.Execute("north", DeterministicRandom.Shared);
            while (contRun.State.ElapsedSteps < 16)
            {
                contRun.Execute((contToggle++ % 2 == 0) ? "move south 0.25" : "move north 0.25", DeterministicRandom.Shared);
            }

            Assert.Equal(16, gridRun.State.ElapsedSteps);
            Assert.Equal(16, contRun.State.ElapsedSteps);
            Assert.Equal(gridRun.State.Variables["moves"].Number, contRun.State.Variables["moves"].Number);
            Assert.True(CountItemInPack(gridRun.State, "food") < gridFood0, "Expected u4-bench grid step 16 to trigger food_upkeep.");
            Assert.True(CountItemInPack(contRun.State, "food") < contFood0, "Expected u4-unified continuous step 16 to trigger food_upkeep.");
            Assert.Equal(CountItemInPack(gridRun.State, "food"), CountItemInPack(contRun.State, "food"));
            Assert.Equal(gridRun.State.Variables["moon_phase"].Number, contRun.State.Variables["moon_phase"].Number);
            Assert.NotEqual(gridMoon0, gridRun.State.Variables["moon_phase"].Number);
        });
    }

    private static void AdvanceGameTime(CampaignRunner runner, string mode, int minutes)
    {
        if (string.Equals(mode, "turn", StringComparison.Ordinal))
        {
            // In turn mode, each exploration step advances 60,000ms (1 game minute); oscillate north/south on column 1 (non-adjacent to dry_crate at [3, 2]).
            for (int t = 0; t < minutes; t++)
            {
                runner.Execute(t % 2 == 0 ? "north" : "south", DeterministicRandom.Shared);
            }
        }
        else
        {
            runner.Execute($"wait {minutes}m", DeterministicRandom.Shared);
        }
    }

    private static Pack ActivePack(CampaignState state) =>
        state.Inventory.Count > 0 || state.Party.Count == 0 ? state.Inventory : state.Party[0].Pack;

    private static int CountItemInPack(CampaignState state, string itemId) =>
        ActivePack(state).Copies.Count(c => string.Equals(c.Item.Id, itemId, StringComparison.Ordinal))
        + state.Party.Sum(m => m.Pack.Copies.Count(c => string.Equals(c.Item.Id, itemId, StringComparison.Ordinal)));

    private static ItemCopy NestedItemInContainer(CampaignState state, string containerId, string nestedItemId)
    {
        ItemCopy container = ActivePack(state).Copies.Single(c => c.Item.Id == containerId);
        Assert.NotNull(container.Contents);
        return container.Contents!.Single(c => c is not null && c.Item.Id == nestedItemId)!;
    }

    private static string PlaceOfPackItem(CampaignState state, string itemId)
    {
        bool shared = state.Inventory.Copies.Any(c => c.Item.Id == itemId);
        Pack pack = shared ? state.Inventory : state.Party[0].Pack;
        for (int i = 0; i < pack.Cells.Count; i++)
        {
            if (pack.CopyAt(i) is ItemCopy c && string.Equals(c.Item.Id, itemId, StringComparison.Ordinal))
            {
                return shared ? $"stash:{state.Characters.Id}:{i}" : $"pack:{state.Party[0].Id}:{i}";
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

    /// <summary>Observable SDK-only target provider verifying dry-run explain never supplies a non-null <see cref="DiceRoller"/> (R12000-10).</summary>
    private sealed class DiceObserverDomain : ITalesDomain
    {
        public string Id => "dice_observer";

        public string Description => "Test domain observing DomainContext.DiceOrNull on target lookups.";

        public int ResolveCalls { get; private set; }

        public int EnumerateCalls { get; private set; }

        public bool SawNonNullDice { get; private set; }

        public void Reset()
        {
            ResolveCalls = 0;
            EnumerateCalls = 0;
            SawNonNullDice = false;
        }

        public void Register(DomainRegistration domain) => domain.TargetProvider(new ObserverProvider(this));

        private sealed class ObserverProvider(DiceObserverDomain owner) : IWorldTargetProvider
        {
            public string Id => "dice_observer.targets";

            public IReadOnlyList<string> Prefixes => ["observer"];

            public WorldTarget? Resolve(DomainContext context, string place)
            {
                owner.ResolveCalls++;
                if (context.DiceOrNull is not null)
                {
                    owner.SawNonNullDice = true;
                }

                return string.Equals(place, "observer:comp-camp:hall@sensor", StringComparison.Ordinal)
                    ? BuildTarget()
                    : null;
            }

            public IEnumerable<WorldTarget> EnumerateSpatial(DomainContext context, string areaId)
            {
                owner.EnumerateCalls++;
                if (context.DiceOrNull is not null)
                {
                    owner.SawNonNullDice = true;
                }

                if (string.Equals(areaId, "comp-camp:hall", StringComparison.Ordinal))
                {
                    yield return BuildTarget();
                }
            }

            private static WorldTarget BuildTarget() => new()
            {
                Place = "observer:comp-camp:hall@sensor",
                Name = "Observer Sensor",
                Kind = "sensor",
                LocalId = "sensor",
                AreaId = "comp-camp:hall",
                Position = new WorldPoint("comp-camp:hall", 2.0, 3.0, 0.5),
                Tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "flammable" },
            };
        }
    }

    /// <summary>SDK-only concealed spatial target provider verifying concealed targets stay hidden from <c>targets</c>/focus while still receiving spatial emissions (R12000-3).</summary>
    private sealed class ConcealedSdkTargetDomain : ITalesDomain
    {
        public const string HiddenPlace = "concealed:dp-camp:watch@hidden_sigil";

        public string Id => "concealed_sdk";

        public string Description => "Test domain exposing a concealed SDK spatial target.";

        public int FireDeliveries { get; private set; }

        public void Register(DomainRegistration domain) => domain.TargetProvider(new ConcealedProvider(this));

        private sealed class ConcealedProvider(ConcealedSdkTargetDomain owner) : IWorldTargetProvider
        {
            public string Id => "concealed_sdk.targets";

            public IReadOnlyList<string> Prefixes => ["concealed"];

            public WorldTarget? Resolve(DomainContext context, string place) =>
                string.Equals(place, HiddenPlace, StringComparison.Ordinal) ? BuildTarget() : null;

            public IEnumerable<WorldTarget> EnumerateSpatial(DomainContext context, string areaId)
            {
                if (string.Equals(areaId, "dp-camp:watch", StringComparison.Ordinal))
                {
                    yield return BuildTarget();
                }
            }

            private WorldTarget BuildTarget() => new()
            {
                Place = HiddenPlace,
                Name = "Hidden Sigil",
                Kind = "sigil",
                LocalId = "hidden_sigil",
                AreaId = "dp-camp:watch",
                Position = new WorldPoint("dp-camp:watch", 2.8, 3.0, 0.5),
                Concealed = true,
                Tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "flammable" },
                OnStimulusDelivered = delivery =>
                {
                    if (delivery.EffectiveAmount > 0m && delivery.StimulusId.EndsWith(":fire", StringComparison.OrdinalIgnoreCase))
                    {
                        owner.FireDeliveries++;
                    }
                },
            };
        }
    }

    private static void WriteExplainEdgeCasesFixture(TempModules scratch)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        File.WriteAllBytes(Path.Combine(scratch.Root, "tiny-art", "tiles.png"), SolidPng(32, 32, 90, 110, 120));
        scratch.Write(Path.Combine("tiny-art", "art.json"), """
            [
              { "type": "asset", "id": "sheet", "media": "sheet", "file": "tiles.png", "frame_size": [32, 32] },
              { "type": "asset", "id": "npc_sprite", "media": "sheet", "file": "tiles.png", "frame_size": [32, 32], "faces": "right", "height": 1 }
            ]
            """);
        scratch.Manifest("edge-rules", """
            { "format": 1, "id": "edge-rules", "kind": "ruleset", "version": "0.1.0", "title": "Edge Rules", "requires": [], "provenance": "Test." }
            """);
        scratch.Write(Path.Combine("edge-rules", "rules.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "class", "id": "delver", "name": "Delver", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "stimulus", "id": "fire", "name": "Fire", "default_track": "hp" },
              { "type": "condition", "id": "burning", "name": "Burning", "slot": "thermal", "after_seconds": 18 },
              { "type": "condition", "id": "lit", "name": "Lit", "slot": "thermal", "light_radius": 4 },
              {
                "type": "material",
                "id": "meltable",
                "tag": "meltable",
                "catches": [{ "on": "fire", "at_least": 1, "transform_to": "melted_wax" }]
              },
              {
                "type": "material",
                "id": "flammable",
                "tag": "flammable",
                "catches": [{ "on": "fire", "at_least": 2, "becomes": "burning" }]
              },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "item", "id": "flint_tinder", "name": "Flint & Tinder", "kind": "tool", "cost": 1, "currency": "gold", "weight": 0.5, "tags": ["igniter"] },
              { "type": "item", "id": "dry_scroll", "name": "Dry Scroll", "kind": "scroll", "cost": 1, "currency": "gold", "weight": 0.2, "tags": ["flammable"] },
              { "type": "item", "id": "melted_wax", "name": "Melted Wax", "kind": "tool", "cost": 0, "currency": "gold", "weight": 0.1 },
              {
                "type": "item",
                "id": "outer_bag",
                "name": "Outer Bag",
                "kind": "container",
                "cost": 2,
                "currency": "gold",
                "weight": 0.5,
                "tags": ["container"],
                "container": { "spaces": 4 }
              },
              {
                "type": "item",
                "id": "inner_bag",
                "name": "Inner Bag",
                "kind": "container",
                "cost": 2,
                "currency": "gold",
                "weight": 0.3,
                "tags": ["container"],
                "container": { "spaces": 4 }
              },
              {
                "type": "interaction",
                "id": "light_flammable",
                "label": "Ignite",
                "verbs": ["light"],
                "subject": { "kind": "item", "tags": ["igniter"] },
                "target": { "tags": ["flammable"], "reach": 3.0 },
                "operations": [{ "op": "deliver_stimulus", "stimulus": "fire", "amount": 2, "to": "target" }]
              },
              {
                "type": "interaction",
                "id": "heat_contents",
                "label": "Heat Contents",
                "verbs": ["heat"],
                "subject": { "kind": "item", "tags": ["igniter"] },
                "target": { "kind": "item", "tags": ["container"] },
                "operations": [{ "op": "deliver_stimulus", "stimulus": "fire", "amount": 3, "to": "contents" }]
              },
              {
                "type": "interaction",
                "id": "scorch_corpse_contents",
                "label": "Scorch Corpse Loot",
                "verbs": ["scorch"],
                "subject": { "kind": "item", "tags": ["igniter"] },
                "target": { "kind": "corpse" },
                "operations": [{ "op": "deliver_stimulus", "stimulus": "fire", "amount": 3, "to": "contents" }]
              },
              {
                "type": "interaction",
                "id": "scorch_actor_contents",
                "label": "Scorch Actor Gear",
                "verbs": ["scorch"],
                "subject": { "kind": "item", "tags": ["igniter"] },
                "target": { "kind": "actor" },
                "operations": [{ "op": "deliver_stimulus", "stimulus": "fire", "amount": 3, "to": "contents" }]
              }
            ]
            """);
        scratch.Manifest("edge-camp", """
            {
              "format": 1,
              "id": "edge-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Explain Edge Cases",
              "requires": [
                { "id": "edge-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/edge.ts"] }
            }
            """);
        string vaultMap = OpenGridMap(6, 4);
        scratch.Write(Path.Combine("edge-camp", "world.json"), $$"""
            [
              { "type": "variable", "id": "veto_corpse_heat", "value_type": "boolean", "initial": "false" },
              {
                "type": "tileset",
                "id": "wax_tiles",
                "name": "Wax Tiles",
                "sheet": "tiny-art:sheet",
                "tiles": {
                  ".": { "name": "Waxed Timber Floor", "tile": 0, "passable": true, "tags": ["meltable", "flammable"] }
                }
              },
              { "type": "event", "id": "to_cold_vault", "kind": "teleport", "area": "cold_vault", "entry": "start" },
              { "type": "event", "id": "merchant_greet", "kind": "text", "text": "The merchant nods." },
              {
                "type": "area",
                "id": "hall",
                "name": "Entry Hall",
                "renderer": "place_mesh",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [14, 8, 6] },
                  "walk_speed": 4.0
                },
                "place_mesh": {
                  "materials": [{ "id": "stone", "color": "#888888" }],
                  "parts": [
                    { "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [14, 8, 0] }] },
                    { "id": "divider", "material": "stone", "boxes": [{ "min": [3.0, 0.0, 0.0], "max": [3.5, 8.0, 4.0] }] }
                  ]
                },
                "objects": [
                  {
                    "id": "near_sign",
                    "name": "Near Sign",
                    "at": [2, 3],
                    "pos": [2.2, 3.0, 1.0],
                    "verbs": [{ "verb": "read", "text": "Welcome to the chamber." }]
                  },
                  {
                    "id": "blocked_sign",
                    "name": "Blocked Sign",
                    "at": [4, 3],
                    "pos": [4.0, 3.0, 1.0],
                    "verbs": [{ "verb": "read", "text": "Behind the wall." }]
                  },
                  {
                    "id": "far_sign",
                    "name": "Far Sign",
                    "at": [9, 3],
                    "pos": [9.5, 3.0, 1.0],
                    "verbs": [{ "verb": "read", "text": "Too far away." }]
                  }
                ],
                "entries": { "start": { "at": [1, 3], "pos": [1.5, 3.0, 0.0], "facing": "east", "yaw": 90 } }
              },
              {
                "type": "area",
                "id": "cold_vault",
                "name": "Cold Vault",
                "map": {{vaultMap}},
                "tilemap": {
                  "tileset": "wax_tiles",
                  "layers": [[
                    "......",
                    "......",
                    "......",
                    "......"
                  ]]
                },
                "clock": { "mode": "turn" },
                "actors": [
                  {
                    "id": "merchant",
                    "name": "Camp Merchant",
                    "sprite": "tiny-art:npc_sprite",
                    "at": [3, 1],
                    "event": "merchant_greet",
                    "items": ["edge-rules:dry_scroll"]
                  }
                ],
                "objects": [
                  {
                    "id": "cold_brazier",
                    "name": "Cold Brazier",
                    "at": [2, 1],
                    "tags": ["flammable"],
                    "conditions": ["edge-rules:lit"],
                    "items": ["edge-rules:dry_scroll"]
                  },
                  {
                    "id": "vault_far_sign",
                    "name": "Vault Far Sign",
                    "at": [5, 1],
                    "verbs": [{ "verb": "read", "text": "Far away in the vault." }]
                  }
                ],
                "entries": { "start": { "at": [1, 1], "facing": "east" } }
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Delver",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 12 },
                "progression": { "levels": [{ "class": "edge-rules:delver", "gain": 20 }] },
                "belongings": {
                  "pack": [
                    "edge-rules:flint_tinder",
                    "edge-rules:outer_bag",
                    "edge-rules:inner_bag",
                    "edge-rules:dry_scroll"
                  ]
                }
              },
              {
                "type": "campaign",
                "id": "edge",
                "name": "Edge Camp",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "actions": [{ "id": "enter_vault", "label": "Enter Vault", "event": "to_cold_vault" }],
                "starting_party": ["hero"]
              }
            ]
            """);
        scratch.Write(Path.Combine("edge-camp", "scripts", "edge.ts"), """
            command("enable-corpse-veto", () => {
              op({ op: "set_variable", variable: "edge-camp:veto_corpse_heat", value: true });
            });

            command("disable-corpse-veto", () => {
              op({ op: "set_variable", variable: "edge-camp:veto_corpse_heat", value: false });
            });

            command("probe-cold", () => {
              const r = explain_interaction("light", "object:edge-camp:cold_vault@cold_brazier", "flint_tinder");
              say(`cold=${r.selected_place}|${r.selected_area}`);
            });

            command("probe-merchant", () => {
              const r = explain_interaction("light", "actoritem:edge-camp:cold_vault@merchant:0", "flint_tinder");
              say(`merchant_item=${r.selected_place}|${r.selected_area}`);
            });

            hook("systemic.transmit", (q) => {
              if (read("vars.veto_corpse_heat") === true && q.direction === "contents" && q.boundary_kind === "corpse") {
                return false;
              }
              return q.default_allow;
            });
            """);
    }

    private static void WriteExplainAndCompositionFixture(TempModules scratch)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        File.WriteAllBytes(Path.Combine(scratch.Root, "tiny-art", "tiles.png"), SolidPng(32, 32, 90, 110, 120));
        scratch.Write(Path.Combine("tiny-art", "art.json"), """
            [
              { "type": "asset", "id": "sheet", "media": "sheet", "file": "tiles.png", "frame_size": [32, 32] },
              { "type": "asset", "id": "npc_sprite", "media": "sheet", "file": "tiles.png", "frame_size": [32, 32], "faces": "right", "height": 1 }
            ]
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
              {
                "type": "material",
                "id": "meltable",
                "tag": "meltable",
                "catches": [{ "on": "fire", "at_least": 1, "transform_to": "melted_wax" }]
              },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "item", "id": "flint_tinder", "name": "Flint & Tinder", "kind": "tool", "cost": 1, "currency": "gold", "weight": 0.5, "tags": ["igniter"] },
              { "type": "item", "id": "dry_scroll", "name": "Dry Scroll", "kind": "scroll", "cost": 1, "currency": "gold", "weight": 0.2, "tags": ["flammable"] },
              { "type": "item", "id": "tinder_rag", "name": "Tinder Rag", "kind": "tool", "cost": 1, "currency": "gold", "weight": 0.2, "tags": ["flammable"] },
              { "type": "item", "id": "wax_seal", "name": "Wax Seal", "kind": "tool", "cost": 1, "currency": "gold", "weight": 0.1, "tags": ["meltable"] },
              { "type": "item", "id": "melted_wax", "name": "Melted Wax", "kind": "tool", "cost": 0, "currency": "gold", "weight": 0.1 },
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
              },
              {
                "type": "interaction",
                "id": "melt_wax",
                "label": "Melt",
                "verbs": ["light", "ignite"],
                "subject": { "kind": "item", "tags": ["igniter"] },
                "target": { "kind": "item", "tags": ["meltable"] },
                "operations": [{ "op": "deliver_stimulus", "stimulus": "fire", "amount": 1, "to": "target" }]
              },
              {
                "type": "interaction",
                "id": "heat_contents",
                "label": "Heat Contents",
                "verbs": ["heat"],
                "subject": { "kind": "item", "tags": ["igniter"] },
                "target": { "kind": "item", "tags": ["container"] },
                "operations": [{ "op": "deliver_stimulus", "stimulus": "fire", "amount": 3, "to": "contents" }]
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
              { "type": "variable", "id": "can_read", "value_type": "boolean", "initial": "false" },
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
                  { "id": "ledge_crate", "name": "High Ledge Crate", "at": [2, 3], "pos": [2.0, 3.2, 4.8], "tags": ["flammable"] },
                  {
                    "id": "sealed_plaque",
                    "name": "Sealed Plaque",
                    "at": [2, 2],
                    "pos": [2.0, 2.2, 1.0],
                    "tags": ["sign"],
                    "verbs": [
                      {
                        "verb": "read",
                        "when": "campaign.var.can_read",
                        "text": "The inscription reads: Beware the abyss."
                      }
                    ]
                  }
                ],
                "entries": { "start": { "at": [1, 3], "pos": [1.5, 3.0, 0.0], "facing": "east", "yaw": 90 } }
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Delver",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 12 },
                "progression": { "levels": [{ "class": "comp-rules:delver", "gain": 20 }] },
                "belongings": {
                  "pack": [
                    "comp-rules:flint_tinder",
                    "comp-rules:sealed_chest",
                    "comp-rules:dry_scroll",
                    "comp-rules:open_pouch",
                    "comp-rules:tinder_rag",
                    "comp-rules:wax_seal"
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

            command("disable-pouch-shield", () => {
              op({ op: "set_variable", variable: "comp-camp:block_pouch_heat", value: false });
            });

            command("allow-plaque", () => {
              op({ op: "set_variable", variable: "comp-camp:can_read", value: true });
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
              const p = explain_interaction("heat", "open_pouch", "flint_tinder");
              const d = explain_interaction("light", "dry_scroll", "flint_tinder");
              say(`sconce=${s.winner}|${s.selected_place}|${s.selected_area}`);
              say(`blocked=${b.winner || "none"}|${b.exclusion_reason}|obs=${b.obstructed}`);
              say(`pouch=${p.transmission}`);
              say(`scroll=${d.transmission}`);
            });
            """);
    }

    private static void WriteBeaconsAndDecisionPointsFixture(TempModules scratch)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        File.WriteAllBytes(Path.Combine(scratch.Root, "tiny-art", "tiles.png"), SolidPng(32, 32, 90, 110, 120));
        scratch.Write(Path.Combine("tiny-art", "art.json"), """
            [
              { "type": "asset", "id": "sheet", "media": "sheet", "file": "tiles.png", "frame_size": [32, 32] },
              { "type": "asset", "id": "npc_sprite", "media": "sheet", "file": "tiles.png", "frame_size": [32, 32], "faces": "right", "height": 1 }
            ]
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
              },
              {
                "type": "interaction",
                "id": "use_beacon",
                "label": "Kindle Beacon",
                "verbs": ["use"],
                "target": { "kind": "beacon", "reach": 3.0 },
                "operations": [{ "op": "deliver_stimulus", "stimulus": "fire", "amount": 2, "to": "target" }]
              },
              {
                "type": "interaction",
                "id": "flare_beacon",
                "label": "Flare Around Beacon",
                "verbs": ["flare"],
                "target": { "kind": "beacon", "reach": 3.0 },
                "operations": [{ "op": "deliver_stimulus", "stimulus": "fire", "amount": 2, "to": "adjacent" }]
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
                "type": "beacon",
                "id": "cairn",
                "name": "Cairn Beacon",
                "area": "watch",
                "at": [2, 2]
              },
              {
                "type": "beacon",
                "id": "brazier",
                "name": "Brazier Beacon",
                "area": "watch",
                "at": [3, 5]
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
                "type": "character",
                "id": "hero",
                "name": "Ranger",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 12 },
                "progression": { "levels": [{ "class": "dp-rules:ranger", "gain": 20 }] },
                "belongings": {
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
              const t = args.find(a => a.startsWith("pack:") || a.startsWith("stash:")) ?? `pack:${party().members[0]!.id}:1`;
              op({ op: "deliver_stimulus", stimulus: "dp-rules:fire", amount: 3, target: t });
            });

            command("emit-fire-near-sigil", () => {
              op({ op: "deliver_stimulus", stimulus: "dp-rules:fire", amount: 2, target: "tile:dp-camp:watch@2,3" });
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
        File.WriteAllBytes(Path.Combine(scratch.Root, "tiny-art", "tiles.png"), SolidPng(32, 32, 90, 110, 120));
        scratch.Write(Path.Combine("tiny-art", "art.json"), """
            [
              { "type": "asset", "id": "sheet", "media": "sheet", "file": "tiles.png", "frame_size": [32, 32] },
              { "type": "asset", "id": "npc_sprite", "media": "sheet", "file": "tiles.png", "frame_size": [32, 32], "faces": "right", "height": 1 }
            ]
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
                "target": { "tags": ["flammable"], "reach": 2 },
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
              "provenance": "Test.",
              "scripts": { "files": ["scripts/log.ts"] }
            }
            """);
        string map6x5 = OpenGridMap(6, 5);
        scratch.Write(Path.Combine("tm-camp", "world.json"), $$"""
            [
              { "type": "variable", "id": "delivery_log", "value_type": "text", "initial": "''" },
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
                "entries": { "start": { "at": [1, 2], "facing": "east" } }
              },
              {
                "type": "character",
                "id": "hero",
                "name": "Delver",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 10 },
                "progression": { "levels": [{ "class": "tm-rules:delver", "gain": 20 }] },
                "belongings": { "pack": ["tm-rules:flint_tinder"] }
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
        scratch.Write(Path.Combine("tm-camp", "scripts", "log.ts"), """
            on("stimulus.delivered", (ev) => {
              const prev = String(read("vars.delivery_log") ?? "");
              const entry = `${ev.stimulus}@${ev.target_place}@${ev.now_ms}`;
              op({ op: "set_variable", variable: "tm-camp:delivery_log", value: prev ? prev + "|" + entry : entry });
            });
            """);
    }

    private static void WriteGridVsContinuousComparisonFixture(TempModules scratch)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        File.WriteAllBytes(Path.Combine(scratch.Root, "tiny-art", "tiles.png"), SolidPng(32, 32, 90, 110, 120));
        scratch.Write(Path.Combine("tiny-art", "art.json"), """
            [
              { "type": "asset", "id": "sheet", "media": "sheet", "file": "tiles.png", "frame_size": [32, 32] },
              { "type": "asset", "id": "npc_sprite", "media": "sheet", "file": "tiles.png", "frame_size": [32, 32], "faces": "right", "height": 1 }
            ]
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
                "type": "character",
                "id": "hero",
                "name": "Avatar",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 12 },
                "progression": { "levels": [{ "class": "cmp-rules:avatar", "gain": 20 }] }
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
                "type": "character",
                "id": "hero",
                "name": "Avatar",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 12 },
                "progression": { "levels": [{ "class": "cmp-rules:avatar", "gain": 20 }] }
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
