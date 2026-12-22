using System.Text;
using System.Text.Json;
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
using RustyTales.Tests.Beacons;

namespace RustyTales.Tests;

/// <summary>
/// Verification for #11995:
/// - Unified SDK <see cref="IWorldTargetProvider"/> lookup across all 10 Core holder kinds,
///   Tactics bodies/members, and SDK-only domains (<see cref="BeaconDomain"/>).
/// - Native stimulus delivery from burning crate to stepped tactical members with ZERO forwarding bridge script.
/// - Offscreen tactical kill stays strictly local to its area (corpse dropped in floor 1; no remote party XP/on_defeat bleed to floor 2).
/// - Multi-member tactical body receives one exposure per living member and emits one body defeat + XP/loot once.
/// - AreaActor that moved off its authored spawn receives adjacent stimulus at its live position.
/// - SDK-only <see cref="BeaconDomain"/> (zero Core references) registers <c>beacon:*</c>, appears in <c>world.nearby</c>,
///   and receives fire emissions to light itself and its linked beacon.
/// </summary>
public sealed class SharedWorldTargetsAndTacticsStimulusTests
{
    [Fact]
    public void SteppedCrateBurnsTacticalScoutNatively_WithNoForwardingScript_AndDirectQueryAgreesWithEmittedPlace()
    {
        using TempModules scratch = new();
        WriteBridgeFreeUnderworldsFixture(scratch, scoutHp: 10);
        string rulesDir = Path.Combine(scratch.Root, "uw-rules");
        string campDir = Path.Combine(scratch.Root, "uw-camp");

        using (StringWriter valRules = new())
        {
            int c = TalesCli.Run(["module", "validate", rulesDir, "--json"], valRules, scratch.Root, TalesDomains.Default);
            Assert.True(c == TalesCli.Ok, valRules.ToString());
        }

        using (StringWriter valCamp = new())
        {
            int c = TalesCli.Run(["module", "validate", campDir, "--json"], valCamp, scratch.Root, TalesDomains.Default);
            Assert.True(c == TalesCli.Ok, valCamp.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        // 1. Same-area native delivery (no bridge script at all!): scout drops 10 -> 8 HP once,
        // and world.nearby agrees on the exact emitted character place.
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
            runner.Begin(DeterministicRandom.Shared);

            string nearOut = string.Join("\n", runner.Execute("probe-nearby", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("near=character:uw-camp.hero,character:uw-camp.floor_a.scout_a", nearOut, StringComparison.Ordinal);

            runner.Execute("light crate", DeterministicRandom.Shared);
            string waitOut = string.Join("\n", runner.Execute("wait 3s", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("hit=character:uw-camp.floor_a.scout_a|uw-camp:floor_a", waitOut, StringComparison.Ordinal);

            string members = string.Join("\n", runner.Execute("members", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("Goblin Scout (uw-camp.floor_a.scout_a) of Goblin Scout: hp 8/10", members, StringComparison.Ordinal);
        }

        // 2. Cross-floor isolation across reload: ignite on floor_a, move to floor_b, wait 3s, save, reload, wait 3s.
        // Floor B scout stays untouched at 10/10 HP; Floor A scout took 2 pulses (10 -> 6 HP) in its own area.
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
            runner.Begin(DeterministicRandom.Shared);
            runner.Execute("light crate", DeterministicRandom.Shared);
            runner.Execute("stairs", DeterministicRandom.Shared);
            Assert.Equal("uw-camp:floor_b", runner.State.Area.QualifiedId);

            runner.Execute("wait 3s", DeterministicRandom.Shared);
            string m1 = string.Join("\n", runner.Execute("members", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("Goblin Scout (uw-camp.floor_b.scout_b) of Floor B Scout: hp 10/10", m1, StringComparison.Ordinal);

            string savedJson = SaveFile.ToJson(runner.State, set);
            List<RustyTales.Kernel.Modules.ModuleDiagnostic> problems = [];
            CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "reload.json", set, problems);
            Assert.NotNull(loaded);
            Assert.Empty(problems);

            CampaignRunner resumed = new(rules, loaded!);
            resumed.Execute("wait 3s", DeterministicRandom.Shared);
            string m2 = string.Join("\n", resumed.Execute("members", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("Goblin Scout (uw-camp.floor_b.scout_b) of Floor B Scout: hp 10/10", m2, StringComparison.Ordinal);

            // Floor A scout took the 2 offscreen pulses in its own area (10 - 2 - 2 = 6 HP).
            TacticsState tactics = TacticsDomain.StateOf(resumed.State.Domains);
            Assert.Equal(6m, resumed.State.Member(tactics.Areas["uw-camp:floor_a"]["scout_a"], "scout_a").Tracks["hp"].Current);
        }
    }

    [Fact]
    public void OffscreenTacticalKill_DropsCorpseLocally_WithoutPayingRemoteXpOrRunningOnDefeatOnFloorB()
    {
        using TempModules scratch = new();
        WriteBridgeFreeUnderworldsFixture(scratch, scoutHp: 4, corpseTtlMs: 60000, includeOnDefeatFlag: true);
        string campDir = Path.Combine(scratch.Root, "uw-camp");
        string rulesDir = Path.Combine(scratch.Root, "uw-rules");

        using (StringWriter valRules = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["module", "validate", rulesDir, "--json"], valRules, scratch.Root, TalesDomains.Default));
        }

        using (StringWriter valCamp = new())
        {
            int c = TalesCli.Run(["module", "validate", campDir, "--json"], valCamp, scratch.Root, TalesDomains.Default);
            Assert.True(c == TalesCli.Ok, valCamp.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        decimal startXp = runner.State.Party[0].Experience;
        runner.Execute("light crate", DeterministicRandom.Shared);
        runner.Execute("stairs", DeterministicRandom.Shared);
        Assert.Equal("uw-camp:floor_b", runner.State.Area.QualifiedId);

        // Two 3s pulses deal 4 fire damage offscreen -> kills scout_a on floor_a.
        IReadOnlyList<PlayFact> facts = runner.Execute("wait 6s", DeterministicRandom.Shared);
        Assert.Contains(facts, f => f is BodyDefeatedFact bdf && bdf.Area == "uw-camp:floor_a" && bdf.Body == "scout_a");

        TacticsState tactics = TacticsDomain.StateOf(runner.State.Domains);
        Assert.False(tactics.Areas["uw-camp:floor_a"].ContainsKey("scout_a"));
        Assert.Contains("scout_a", tactics.Defeated["uw-camp:floor_a"]);
        Assert.Contains(tactics.Corpses, c => c.Area == "uw-camp:floor_a" && c.SourceBodyId == "scout_a");

        // Floor B scout untouched; party on floor_b did NOT get remote XP or floor_a's on_defeat flag!
        Assert.Equal(4m, runner.State.Member(tactics.Areas["uw-camp:floor_b"]["scout_b"], "scout_b").Tracks["hp"].Current);
        Assert.Equal(startXp, runner.State.Party[0].Experience);
        Assert.False(runner.State.Variables.TryGetValue("floor_a_defeat_ran", out var flag) && flag.Boolean);
    }

    [Fact]
    public void MultiMemberTacticalBody_AndMovedAreaActor_ReceiveSingleExposurePerEligibleTargetAndOneBodyDefeat()
    {
        using TempModules scratch = new();
        // Distinct non-Underworlds squad fixture: 2 members with 4 HP each, 15 XP each, and non-empty iron_coin loot!
        WriteBridgeFreeUnderworldsFixture(scratch, scoutHp: 4, multiMemberSquad: true, includeMovedActor: true, squadLootItem: true);
        string campDir = Path.Combine(scratch.Root, "uw-camp");
        string rulesDir = Path.Combine(scratch.Root, "uw-rules");

        using (StringWriter valRules = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["module", "validate", rulesDir, "--json"], valRules, scratch.Root, TalesDomains.Default));
        }

        using (StringWriter valCamp = new())
        {
            int c = TalesCli.Run(["module", "validate", campDir, "--json"], valCamp, scratch.Root, TalesDomains.Default);
            Assert.True(c == TalesCli.Ok, valCamp.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        // R11995-8: authored verb targeting `squad_a` works by BOTH opaque body place AND body ID `squad_a`!
        string byPlace = string.Join("\n", runner.Execute("taunt body:uw-camp:floor_a@squad_a", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("Squad taunted!", byPlace, StringComparison.Ordinal);
        string byId = string.Join("\n", runner.Execute("taunt squad_a", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("Squad taunted!", byId, StringComparison.Ordinal);

        // Pulse 1 (non-lethal, 2 damage vs 4 HP): count exact deliveries by canonical place!
        runner.Execute("ignite crate", DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> pulse1 = runner.Execute("wait 3s", DeterministicRandom.Shared);
        List<StimulusDeliveredFact> p1Deliveries = pulse1.OfType<StimulusDeliveredFact>().ToList();
        Assert.Single(p1Deliveries, d => d.TargetPlace == "character:uw-camp.floor_a.squad_a.bandit_1");
        Assert.Single(p1Deliveries, d => d.TargetPlace == "character:uw-camp.floor_a.squad_a.bandit_2");
        Assert.DoesNotContain(p1Deliveries, d => d.TargetPlace == "body:uw-camp:floor_a@squad_a");
        Assert.Empty(pulse1.OfType<MemberDownFact>());

        // Pulse 2 (lethal, remaining 2 HP -> 0 HP): BOTH named members fall, 1 body defeat, exact XP (30) + non-empty loot!
        IReadOnlyList<PlayFact> pulse2 = runner.Execute("wait 3s", DeterministicRandom.Shared);
        List<StimulusDeliveredFact> p2Deliveries = pulse2.OfType<StimulusDeliveredFact>().ToList();
        Assert.Single(p2Deliveries, d => d.TargetPlace == "character:uw-camp.floor_a.squad_a.bandit_1");
        Assert.Single(p2Deliveries, d => d.TargetPlace == "character:uw-camp.floor_a.squad_a.bandit_2");
        List<MemberDownFact> downs = pulse2.OfType<MemberDownFact>().ToList();
        Assert.Equal(2, downs.Count);
        Assert.Contains(downs, d => d.Member == "uw-camp.floor_a.squad_a.bandit_1");
        Assert.Contains(downs, d => d.Member == "uw-camp.floor_a.squad_a.bandit_2");
        Assert.Single(pulse2.OfType<BodyDefeatedFact>(), b => b.Body == "squad_a");
        Assert.Equal(30m, runner.State.Party[0].Experience);
        int lootCoins = runner.State.Inventory.Copies.Count(i => i.Item.Id == "iron_coin")
            + runner.State.Party[0].Pack.Copies.Count(i => i.Item.Id == "iron_coin");
        Assert.Equal(2, lootCoins);

        // Pulse 3 (after defeat): ZERO surplus deliveries against fallen squad members!
        IReadOnlyList<PlayFact> pulse3 = runner.Execute("wait 3s", DeterministicRandom.Shared);
        Assert.DoesNotContain(pulse3.OfType<StimulusDeliveredFact>(), d => d.TargetPlace.Contains("squad_a", StringComparison.Ordinal));

        // Part 2: Move a turn-based area actor off its authored spawn [1, 1] to [4, 3] beside village_crate -> receives fire at its live position!
        runner.Execute("go-village", DeterministicRandom.Shared);
        runner.Execute("move-hermit", DeterministicRandom.Shared);
        ActiveActor moved = Assert.Single(runner.Actors.InArea(runner.State.Area), a => a.Id == "hermit");
        Assert.Equal((4, 3), (moved.X, moved.Y));

        runner.Execute("ignite village_crate", DeterministicRandom.Shared);
        runner.Execute("wait 1m", DeterministicRandom.Shared);

        string hermitKey = "uw-camp:village@hermit";
        Assert.True(runner.State.Features.ActorConditions.TryGetValue(hermitKey, out var hermitConds));
        Assert.Contains(hermitConds.Entries, e => e.Condition.QualifiedId == "uw-rules:burning");
    }

    [Fact]
    public void SdkOnlyBeaconDomain_RegistersWorldTargetProvider_AppearsInWorldNearby_AndLightsFromCrateEmission()
    {
        DomainRegistry withBeacons = TalesDomains.Build([new BeaconDomain()]);
        using TempModules scratch = new();
        WriteBridgeFreeUnderworldsFixture(scratch, scoutHp: 10, includeBeacons: true);
        string rulesDir = Path.Combine(scratch.Root, "uw-rules");
        string campDir = Path.Combine(scratch.Root, "uw-camp");

        using (StringWriter valRules = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["module", "validate", rulesDir, "--json"], valRules, scratch.Root, withBeacons));
        }

        using (StringWriter valCamp = new())
        {
            int c = TalesCli.Run(["module", "validate", campDir, "--json"], valCamp, scratch.Root, withBeacons);
            Assert.True(c == TalesCli.Ok, valCamp.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: withBeacons);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        // world.nearby discovers the SDK-only beacon target and returns its exact opaque place.
        string nearOut = string.Join("\n", runner.Execute("probe-beacons", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("beacon=hill|beacon:uw-camp:hill", nearOut, StringComparison.Ordinal);

        // Burning crate at [3, 3] emits fire to adjacent [4, 3] -> hits beacon:uw-camp:hill -> lights BOTH hill AND linked tower!
        runner.Execute("ignite crate", DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> facts = runner.Execute("wait 3s", DeterministicRandom.Shared);
        List<BeaconLitFact> litFacts = facts.OfType<BeaconLitFact>().ToList();
        Assert.Equal(2, litFacts.Count);
        Assert.Contains(litFacts, f => f.Beacon == "uw-camp:hill");
        Assert.Contains(litFacts, f => f.Beacon == "uw-camp:tower");

        // R11995-6: Delivery-only SDK target without WriteConditions MUST refuse apply_systemic_condition rather than falsely succeeding.
        string refuseOut = string.Join("\n", runner.Execute("apply-cond-to-beacon", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("does not store systemic conditions", refuseOut, StringComparison.Ordinal);
    }

    [Fact]
    public void TacticalProp_SingleNearbyRow_ReloadEmitsAndExpires_AndScheduledAwayActorAgreesAcrossNearbyAndVerbs()
    {
        using TempModules scratch = new();
        WriteBridgeFreeUnderworldsFixture(scratch, scoutHp: 10, includeMemberlessProp: true, includeScheduledAwayActor: true);
        string rulesDir = Path.Combine(scratch.Root, "uw-rules");
        string campDir = Path.Combine(scratch.Root, "uw-camp");
        ValidateModules(scratch.Root, rulesDir, campDir, TalesDomains.Default);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        // R11995-1: querying kinds: ["body"] returns the memberless prop ONCE (no duplicate from a second Tactics loop).
        string bodyNear = string.Join("\n", runner.Execute("probe-bodies", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("bodies=barrel|body:uw-camp:floor_a@barrel", bodyNear, StringComparison.Ordinal);
        Assert.Equal(1, bodyNear.Split("barrel|", StringSplitOptions.None).Length - 1);

        // R11995-3: apply short burning (every_ms: 3000, after_ms: 6000) to memberless prop `barrel`, save & reload!
        runner.Execute("burn-barrel", DeterministicRandom.Shared);
        string saved = SaveFile.ToJson(runner.State, set);
        List<RustyTales.Kernel.Modules.ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "prop-reload.json", set, problems);
        Assert.NotNull(loaded);
        Assert.Empty(problems);

        CampaignRunner resumed = new(rules, loaded!);
        // +3s: reloaded burning prop emits fire to adjacent wax_seal at [3, 3] (which catches melted, no re-emission)!
        resumed.Execute("wait 3s", DeterministicRandom.Shared);
        Assert.True(resumed.State.Features.ObjectStates.TryGetValue("uw-camp:floor_a@wax_seal", out var waxState));
        Assert.Contains(waxState.ActiveConditions.Entries, c => c.Condition.Id == "melted");
        // +4s more (total 7s > 6s): short_burning on barrel expires cleanly!
        resumed.Execute("wait 4s", DeterministicRandom.Shared);
        Assert.False(resumed.State.Features.ActorConditions.TryGetValue("body:uw-camp:floor_a@barrel", out var barrelConds) && barrelConds.Count > 0);

        // R11995-1: scheduled actor away from its authored area agrees across world.nearby and authored verbs.
        resumed.Execute("go-village", DeterministicRandom.Shared);
        string nearActors = string.Join("\n", resumed.Execute("probe-actors", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("actors=|", nearActors, StringComparison.Ordinal);
        string verbOut = string.Join("\n", resumed.Execute("ignite nomad", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.DoesNotContain("Nomad gains", verbOut, StringComparison.Ordinal);
    }

    [Fact]
    public void PhysicalCompanion_UsesSingleCanonicalPartyTargetAtOwnCell_NotSeparateBodyProp()
    {
        using TempModules scratch = new();
        WriteBridgeFreeUnderworldsFixture(scratch, scoutHp: 10, includePhysicalCompanion: true);
        string rulesDir = Path.Combine(scratch.Root, "uw-rules");
        string campDir = Path.Combine(scratch.Root, "uw-camp");
        ValidateModules(scratch.Root, rulesDir, campDir, TalesDomains.Default);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            runner.Begin(DeterministicRandom.Shared);

            // Place companion at continuous pos (5.5, 3.5, 0) [cell 5,3] while pointman stands at (2.5, 3.5, 0) [cell 2,3].
            TacticsState tactics = TacticsDomain.StateOf(runner.State.Domains);
            tactics.SquadStance = "hold";
            string compId = TacticsArea.CompanionBodyId(runner.State.Party[1].Id);
            TacticalBody compBody = tactics.Areas["uw-camp:floor_a"][compId];
            compBody.X = 5;
            compBody.Y = 3;
            compBody.SetWorldPose(5.5, 3.5, 0.0, 0.0);

            // world.nearby at [5.5, 3.5, 0] returns NO `body` prop for the companion, and returns the companion character at its own position!
            string compProbe = string.Join("\n", runner.Execute("probe-companion-cell", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("comp_bodies=|", compProbe, StringComparison.Ordinal);
            Assert.Contains($"comp_party=character:{runner.State.Party[1].Id}|", compProbe, StringComparison.Ordinal);

            // Crate at [3, 3] (adjacent to leader [2, 3], NOT adjacent to companion [5, 3]) burns ONLY the pointman!
            runner.Execute("ignite crate", DeterministicRandom.Shared);
            runner.Execute("wait 3s", DeterministicRandom.Shared);
            Assert.Equal(18m, runner.State.Party[0].Tracks["hp"].Current);
            Assert.Equal(20m, runner.State.Party[1].Tracks["hp"].Current);

            // Second crate at [4, 3] (adjacent to companion [5, 3], NOT adjacent to leader [2, 3]) burns ONLY the companion!
            // R11995-9: stimulus.delivered MUST report companion's own coordinates (5.5, 3.5, 0), NOT pointman's (2.5, 3.5, 0).
            runner.Execute("ignite far_crate", DeterministicRandom.Shared);
            string compBurnOut = string.Join("\n", runner.Execute("wait 3s", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Equal(16m, runner.State.Party[0].Tracks["hp"].Current); // crate at [3,3] pulsed again
            Assert.Equal(18m, runner.State.Party[1].Tracks["hp"].Current); // far_crate at [4,3] hit companion!
            Assert.Contains($"party_hit=character:{runner.State.Party[1].Id}|5.5,3.5,0", compBurnOut, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void ObjectProvider_IncludesSpawnedObjects_AndExcludesConcealedOrFalseWhenObjects()
    {
        using TempModules scratch = new();
        WriteBridgeFreeUnderworldsFixture(scratch, scoutHp: 10, includeConcealedAndSpawnTest: true);
        string rulesDir = Path.Combine(scratch.Root, "uw-rules");
        string campDir = Path.Combine(scratch.Root, "uw-camp");
        ValidateModules(scratch.Root, rulesDir, campDir, TalesDomains.Default);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        // Before spawn: concealed (hidden:true) and false-when (when:false) authored objects MUST NOT appear in world.nearby.
        string before = string.Join("\n", runner.Execute("probe-objects", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("crate|object:uw-camp:floor_a@crate", before, StringComparison.Ordinal);
        Assert.DoesNotContain("secret_box", before, StringComparison.Ordinal);
        Assert.DoesNotContain("gated_box", before, StringComparison.Ordinal);

        // R11995-11: hidden wooden `secret_box` at [3, 2] (adjacent to `crate` at [3, 3]) is concealed from world.nearby,
        // yet nearby fire from burning `crate` STILL reaches and ignites it before it is revealed!
        runner.Execute("ignite crate", DeterministicRandom.Shared);
        runner.Execute("wait 3s", DeterministicRandom.Shared);
        string secretConds = string.Join("\n", runner.Execute("probe-secret-box", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("secret_conds=uw-rules:burning", secretConds, StringComparison.Ordinal);

        // R11995-10: destroy authored `crate` and spawn a runtime replacement reusing the SAME ID `crate` at [2, 2].
        // The live replacement MUST appear in world.nearby at [2, 2] and accept a stimulus at object:uw-camp:floor_a@crate!
        runner.Execute("replace-crate", DeterministicRandom.Shared);
        string replacedNearby = string.Join("\n", runner.Execute("probe-objects", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("crate|object:uw-camp:floor_a@crate@2,2", replacedNearby, StringComparison.Ordinal);
        runner.Execute("burn-replaced-crate", DeterministicRandom.Shared);
        string replacedConds = string.Join("\n", runner.Execute("probe-crate-conds", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("crate_conds=uw-rules:burning", replacedConds, StringComparison.Ordinal);

        // Spawn runtime object `dyn_keg` with tag `wood` -> appears in world.nearby AND resolves by its returned opaque place!
        runner.Execute("spawn-keg", DeterministicRandom.Shared);
        string after = string.Join("\n", runner.Execute("probe-objects", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("dyn_keg|object:uw-camp:floor_a@dyn_keg", after, StringComparison.Ordinal);

        runner.Execute("burn-dyn-keg", DeterministicRandom.Shared);
        string kegConds = string.Join("\n", runner.Execute("probe-dyn-keg", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("keg_conds=uw-rules:burning", kegConds, StringComparison.Ordinal);
    }

    [Fact]
    public void SdkTargetConditions_RoundTripTimedDurationAndEmissionsAcrossLookupsAndClockTicks()
    {
        TimedSdkBrazierDomain brazierDomain = new();
        DomainRegistry domains = TalesDomains.Build([brazierDomain]);
        using TempModules scratch = new();
        WriteBridgeFreeUnderworldsFixture(scratch, scoutHp: 10, includeMemberlessProp: false, includeWaxOnlyAt33: true);
        string rulesDir = Path.Combine(scratch.Root, "uw-rules");
        string campDir = Path.Combine(scratch.Root, "uw-camp");
        ValidateModules(scratch.Root, rulesDir, campDir, domains);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: domains);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        // Deliver fire to SDK target brazier:uw-camp:floor_a@east (at [4, 3], tags: ["wood_short"]).
        // It catches short_burning (every_ms: 3000, after_ms: 6000), survives lookup, emits to adjacent wax_seal [3, 3] at +3s, and expires at +6s!
        runner.Execute("burn-sdk-brazier", DeterministicRandom.Shared);
        string afterApply = string.Join("\n", runner.Execute("probe-sdk-brazier", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("brazier_conds=uw-rules:short_burning", afterApply, StringComparison.Ordinal);

        runner.Execute("wait 3s", DeterministicRandom.Shared);
        Assert.True(runner.State.Features.ObjectStates.TryGetValue("uw-camp:floor_a@wax_seal", out var waxState));
        Assert.Contains(waxState.ActiveConditions.Entries, c => c.Condition.Id == "melted");

        runner.Execute("wait 4s", DeterministicRandom.Shared);
        string afterExpire = string.Join("\n", runner.Execute("probe-sdk-brazier", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("brazier_conds=|", afterExpire, StringComparison.Ordinal);
    }

    private static void ValidateModules(string root, string rulesDir, string campDir, DomainRegistry domains)
    {
        using (StringWriter valRules = new())
        {
            int c = TalesCli.Run(["module", "validate", rulesDir, "--json"], valRules, root, domains);
            Assert.True(c == TalesCli.Ok, valRules.ToString());
        }

        using (StringWriter valCamp = new())
        {
            int c = TalesCli.Run(["module", "validate", campDir, "--json"], valCamp, root, domains);
            Assert.True(c == TalesCli.Ok, valCamp.ToString());
        }
    }

    /// <summary>SDK-only test domain proving lossless <see cref="WorldTargetCondition"/> duration/emission round-trip.</summary>
    private sealed class TimedSdkBrazierDomain : ITalesDomain
    {
        public string Id => "sdk-brazier";

        public string Description => "SDK test brazier domain.";

        private static readonly StateSection<BrazierState> Section = new BrazierSection();

        public void Register(DomainRegistration domain)
        {
            domain.StateSection(Section);
            domain.TargetProvider(new BrazierProvider());
        }

        private sealed class BrazierState
        {
            public List<WorldTargetCondition> Conditions { get; set; } = [];
        }

        private sealed class BrazierSection : StateSection<BrazierState>
        {
            public override string Id => "sdk_brazier";
            public override int Version => 1;
            public override BrazierState Create() => new();
            public override void Write(Utf8JsonWriter writer, BrazierState state)
            {
                writer.WriteStartObject();
                writer.WriteEndObject();
            }

            public override BrazierState Read(JsonElement json, StateReadContext context) => new();
        }

        private sealed class BrazierProvider : IWorldTargetProvider
        {
            public string Id => "sdk_brazier.targets";
            public IReadOnlyList<string> Prefixes => ["brazier"];

            public WorldTarget? Resolve(DomainContext context, string place)
            {
                if (place != "brazier:uw-camp:floor_a@east")
                {
                    return null;
                }

                BrazierState st = context.State.Get(Section);
                return new WorldTarget
                {
                    Place = place,
                    Name = "East Brazier",
                    Kind = "brazier",
                    LocalId = "east",
                    AreaId = "uw-camp:floor_a",
                    Position = new WorldPoint("uw-camp:floor_a", 4, 3, 0),
                    Tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "wood_short" },
                    ReadConditions = () => st.Conditions,
                    WriteConditions = updated => st.Conditions = [.. updated],
                };
            }

            public IEnumerable<WorldTarget> EnumerateSpatial(DomainContext context, string areaId)
            {
                if (areaId == "uw-camp:floor_a" && Resolve(context, "brazier:uw-camp:floor_a@east") is WorldTarget target)
                {
                    yield return target;
                }
            }

            public IEnumerable<string> EnumerateAllPlaces(DomainContext context)
            {
                if (context.State.Get(Section).Conditions.Count > 0)
                {
                    yield return "brazier:uw-camp:floor_a@east";
                }
            }
        }
    }

    private static void WriteBridgeFreeUnderworldsFixture(
        TempModules scratch,
        int scoutHp,
        int corpseTtlMs = 0,
        bool includeOnDefeatFlag = false,
        bool multiMemberSquad = false,
        bool includeMovedActor = false,
        bool includeBeacons = false,
        bool squadLootItem = false,
        bool includeMemberlessProp = false,
        bool includeScheduledAwayActor = false,
        bool includePhysicalCompanion = false,
        bool includeConcealedAndSpawnTest = false,
        bool includeWaxOnlyAt33 = false)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        scratch.Write(Path.Combine("tiny-art", "assets.json"), """
            [
              {
                "type": "asset",
                "id": "token",
                "media": "sheet",
                "file": "token.png",
                "frame_size": [1, 1],
                "faces": "right",
                "height": 1.0
              }
            ]
            """);
        File.WriteAllBytes(
            Path.Combine(scratch.Root, "tiny-art", "token.png"),
            Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
        scratch.Manifest("uw-rules", """
            {
              "format": 1,
              "id": "uw-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "UW Rules (No Bridge)",
              "requires": [],
              "provenance": "Test."
            }
            """);
        string extraRules = squadLootItem
            ? """
              { "type": "item", "id": "iron_coin", "name": "Iron Coin", "kind": "gear", "cost": 1, "currency": "gold", "weight": 0 },
              { "type": "loot-table", "id": "raider_loot", "name": "Raider Loot", "currency": "gold", "amount": "5", "entries": [{ "item": "iron_coin", "count": "1", "weight": 1 }] },
              """
            : "";
        string monsterLoot = squadLootItem ? """ "loot_table": "raider_loot", """ : "";
        int monsterXp = squadLootItem ? 15 : 10;
        scratch.Write(Path.Combine("uw-rules", "rules.json"), $$"""
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "class", "id": "delver", "name": "Delver", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "stimulus", "id": "fire", "name": "Fire", "default_track": "hp" },
              {
                "type": "condition",
                "id": "burning",
                "name": "Burning",
                "slot": "combustion",
                "after_ms": 120000,
                "every_ms": 3000,
                "emit": [{ "stimulus": "fire", "amount": 2, "to": "adjacent" }]
              },
              {
                "type": "condition",
                "id": "short_burning",
                "name": "Short Burning",
                "slot": "combustion",
                "after_ms": 6000,
                "every_ms": 3000,
                "emit": [{ "stimulus": "fire", "amount": 2, "to": "adjacent" }]
              },
              {
                "type": "condition",
                "id": "melted",
                "name": "Melted",
                "after_ms": 60000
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
                "id": "wax_mat",
                "name": "Wax",
                "tag": "wax",
                "catches": [{ "on": "fire", "at_least": 1, "becomes": "melted" }]
              },
              {
                "type": "material",
                "id": "flammable_short",
                "name": "Short Flammable",
                "tag": "wood_short",
                "catches": [{ "on": "fire", "at_least": 1, "becomes": "short_burning" }]
              },
              {
                "type": "interaction",
                "id": "light_flammable",
                "verbs": ["light", "ignite"],
                "label": "Light",
                "target": { "tags": ["wood"] },
                "operations": [{ "op": "deliver_stimulus", "stimulus": "fire", "amount": 2 }]
              },
              {
                "type": "interaction",
                "id": "taunt_squad",
                "verb": "taunt",
                "label": "Taunt",
                "target": { "id": "squad_a" },
                "operations": [{ "op": "text", "text": "Squad taunted!" }]
              },
              { "type": "body", "id": "walker", "name": "Walker", "step_ms": 500 },
              { "type": "body", "id": "prop_barrel", "name": "Timber Barrel", "step_ms": 500, "tags": ["wood_short"] },
              {{extraRules}}
              {
                "type": "monster",
                "id": "goblin",
                "name": "Goblin Scout",
                "tracks": { "hp": "{{scoutHp}}" },
                "actions": [],
                {{monsterLoot}}
                "xp": {{monsterXp}}
              }
            ]
            """);

        scratch.Manifest("uw-camp", """
            {
              "format": 1,
              "id": "uw-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "UW Camp",
              "requires": [
                { "id": "uw-rules", "version": ">=0.1.0" },
                { "id": "tiny-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/probes.ts"] }
            }
            """);

        string corpseProp = corpseTtlMs > 0 ? $"\"corpse_ttl_ms\": {corpseTtlMs}," : "";
        string onDefeatProp = includeOnDefeatFlag ? "\"on_defeat\": \"mark_defeat\"," : "";
        string companionsProp = includePhysicalCompanion ? """ "companions": { "enabled": true, "body": "uw-rules:walker" }, """ : "";
        string propBodyEntry = includeMemberlessProp
            ? """ , { "id": "barrel", "body": "uw-rules:prop_barrel", "name": "Timber Barrel", "at": [4, 3], "facing": "west" } """
            : "";
        string floorABodies = multiMemberSquad
            ? """
                { "id": "party", "body": "uw-rules:walker", "name": "Party", "party": true },
                { "id": "squad_a", "body": "uw-rules:walker", "name": "Goblin Squad", "at": [4, 3], "facing": "west", "members": [
                  { "id": "bandit_1", "monster": "uw-rules:goblin" },
                  { "id": "bandit_2", "monster": "uw-rules:goblin" }
                ] }
              """
            : includePhysicalCompanion
                ? """
                    { "id": "party", "body": "uw-rules:walker", "name": "Party", "party": true }
                  """
                : includeMemberlessProp
                    ? $$"""
                        { "id": "party", "body": "uw-rules:walker", "name": "Party", "party": true }{{propBodyEntry}}
                      """
                    : $$"""
                        { "id": "party", "body": "uw-rules:walker", "name": "Party", "party": true },
                        { "id": "scout_a", "body": "uw-rules:walker", "name": "Goblin Scout", {{onDefeatProp}} "at": [4, 3], "facing": "west", "members": [{ "id": "scout_a", "monster": "uw-rules:goblin" }] }
                      """;

        string floorAExtraObjects = """ , { "id": "wax_seal", "name": "Wax Seal", "kind": "prop", "at": [3, 3], "tags": ["wax"] } """;
        if (includePhysicalCompanion)
        {
            floorAExtraObjects += """ , { "id": "far_crate", "name": "Far Crate", "kind": "prop", "at": [4, 3], "tags": ["wood"] } """;
        }

        if (includeConcealedAndSpawnTest)
        {
            floorAExtraObjects += """
                , { "id": "secret_box", "name": "Secret Box", "kind": "prop", "at": [3, 2], "hidden": true, "tags": ["wood"] }
                , { "id": "gated_box", "name": "Gated Box", "kind": "prop", "at": [1, 2], "when": "campaign.var.reveal", "tags": ["wood"] }
                """;
        }

        string extraDefs = "";
        if (includeOnDefeatFlag)
        {
            extraDefs += """
              { "type": "variable", "id": "floor_a_defeat_ran", "value_type": "boolean", "initial": false },
              { "type": "event", "id": "mark_defeat", "kind": "set", "variable": "floor_a_defeat_ran", "value": "true" },
            """;
        }

        if (includeConcealedAndSpawnTest)
        {
            extraDefs += """
              { "type": "variable", "id": "reveal", "value_type": "boolean", "initial": false },
            """;
        }

        if (includeMovedActor || includeScheduledAwayActor)
        {
            string villageActors = includeScheduledAwayActor
                ? """
                  { "id": "nomad", "name": "Nomad", "at": [3, 3], "sprite": "tiny-art:token", "movement": "script", "tags": ["wood"], "schedule": [{ "when": "campaign.var.nomad_away", "area": "outpost", "at": [1, 1], "movement": "still" }] }
                  """
                : """
                  { "id": "hermit", "name": "Timber Hermit", "at": [1, 1], "sprite": "tiny-art:token", "movement": "script", "tags": ["wood"] }
                  """;
            if (includeScheduledAwayActor)
            {
                extraDefs += """
                  { "type": "variable", "id": "nomad_away", "value_type": "boolean", "initial": true },
                  {
                    "type": "area",
                    "id": "outpost",
                    "name": "Outpost",
                    "map": ["+--+--+", "|     |", "+  +  +", "|     |", "+--+--+"],
                    "entries": { "start": { "at": [0, 0], "facing": "east" } }
                  },
                """;
            }

            extraDefs += $$"""
              {
                "type": "area",
                "id": "village",
                "name": "Village",
                "map": [
                  "+--+--+--+--+--+--+",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+--+--+--+--+--+--+"
                ],
                "objects": [
                  { "id": "village_crate", "name": "Village Crate", "kind": "prop", "at": [3, 3], "tags": ["wood"] }
                ],
                "actors": [
                  {{villageActors}}
                ],
                "entries": { "start": { "at": [2, 3], "facing": "east" } }
              },
              { "type": "event", "id": "go_village_evt", "kind": "teleport", "area": "village", "entry": "start" },
            """;
            if (includeMovedActor)
            {
                extraDefs += """
                  { "type": "event", "id": "move_hermit_evt", "kind": "move_actor", "actor": "hermit", "at": [4, 3] },
                """;
            }
        }

        if (includeBeacons)
        {
            extraDefs += """
              { "type": "beacon", "id": "tower", "name": "Tower Beacon" },
              { "type": "beacon", "id": "hill", "name": "Hill Beacon", "area": "floor_a", "at": [4, 3], "links": ["tower"] },
            """;
        }

        string extraNpcs = includePhysicalCompanion
            ? """
              {
                "type": "npc",
                "id": "ally",
                "character": {
                  "name": "Companion",
                  "levels": [{ "class": "uw-rules:delver", "gain": 20 }],
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } }
                }
              },
              """
            : "";
        string partySpec = includePhysicalCompanion
            ? """ "party": { "min": 1, "max": 2 }, "starting_party": ["hero", "ally"] """
            : """ "party": { "min": 1, "max": 1 }, "starting_party": ["hero"] """;

        string floorAContinuousProp = includePhysicalCompanion
            ? """ "continuous": { "bounds": { "min": [0, 0, 0], "max": [10, 10, 4] } }, """
            : "";
        string floorAStartEntry = includePhysicalCompanion
            ? """ { "at": [2, 3], "pos": [2.5, 3.5, 0], "facing": "east" } """
            : """ { "at": [2, 3], "facing": "east" } """;
        string floorAClock = includePhysicalCompanion
            ? """ "clock": { "mode": "real_time" }, """
            : """ "clock": { "mode": "stepped" }, """;
        string floorAMapProp = includePhysicalCompanion
            ? ""
            : """
                "map": [
                  "+--+--+--+--+--+--+",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+--+--+--+--+--+--+"
                ],
              """;
        string floorAObjects = includeMemberlessProp || includeWaxOnlyAt33
            ? """ { "id": "wax_seal", "name": "Wax Seal", "kind": "prop", "at": [3, 3], "tags": ["wax"] } """
            : $$""" { "id": "crate", "name": "Dry Crate", "kind": "prop", "at": [3, 3], "tags": ["wood"] }{{floorAExtraObjects}} """;

        scratch.Write(Path.Combine("uw-camp", "world.json"), $$"""
            [
              {{extraDefs}}
              {
                "type": "area",
                "id": "floor_a",
                "name": "Floor A",
                {{floorAClock}}
                {{floorAContinuousProp}}
                {{floorAMapProp}}
                "objects": [
                  {{floorAObjects}}
                ],
                "entries": { "start": {{floorAStartEntry}} }
              },
              {
                "type": "tactics",
                "id": "tac_a",
                "area": "floor_a",
                {{corpseProp}}
                {{companionsProp}}
                "bodies": [
                  {{floorABodies}}
                ]
              },
              {
                "type": "area",
                "id": "floor_b",
                "name": "Floor B",
                "clock": { "mode": "stepped" },
                "map": [
                  "+--+--+--+--+--+--+",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+--+--+--+--+--+--+"
                ],
                "entries": { "start": { "at": [2, 3], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "tac_b",
                "area": "floor_b",
                "bodies": [
                  { "id": "party", "body": "uw-rules:walker", "name": "Party", "party": true },
                  { "id": "scout_b", "body": "uw-rules:walker", "name": "Floor B Scout", "at": [4, 3], "facing": "west", "members": [{ "id": "scout_b", "monster": "uw-rules:goblin" }] }
                ]
              },
              { "type": "event", "id": "stairs_evt", "kind": "teleport", "area": "floor_b", "entry": "start" },
              {{extraNpcs}}
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Delver",
                  "levels": [{ "class": "uw-rules:delver", "gain": 20 }],
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } }
                }
              },
              {
                "type": "campaign",
                "id": "uw",
                "name": "UW Test",
                "start": { "area": "floor_a", "entry": "start" },
                {{partySpec}}
              }
            ]
            """);

        string extraCmds = "";
        if (includeMovedActor || includeScheduledAwayActor)
        {
            extraCmds += """
              command("go-village", () => {
                op({ op: "run_event", event: "uw-camp:go_village_evt" });
              });
              """;
        }

        if (includeMovedActor)
        {
            extraCmds += """
              command("move-hermit", () => {
                op({ op: "run_event", event: "uw-camp:move_hermit_evt" });
              });
              """;
        }

        scratch.Write(Path.Combine("uw-camp", "scripts", "probes.ts"), $$"""
            on("stimulus.delivered", (e) => {
              if (e.target_kind === "character") {
                say("hit=" + e.target_place + "|" + e.target_area);
              }
              if (e.target_kind === "character") {
                const p = e.pos ? (e.pos.x + "," + e.pos.y + "," + e.pos.z) : "null";
                say("party_hit=" + e.target_place + "|" + p);
              }
            });

            command("stairs", () => {
              op({ op: "run_event", event: "uw-camp:stairs_evt" });
            });

            command("probe-nearby", () => {
              const found = world.nearby([3, 3], 1.5, { kinds: ["character"] });
              say("near=" + found.map(x => x.place).join(","));
            }, { costs_time: false });

            command("probe-beacons", () => {
              const found = world.nearby([3, 3], 1.5, { kinds: ["beacon"] });
              say("beacon=" + found.map(x => x.id + "|" + x.place).join(","));
            }, { costs_time: false });

            command("apply-cond-to-beacon", () => {
              op({ op: "apply_systemic_condition", condition: "uw-rules:short_burning", target: "beacon:uw-camp:hill" });
            });

            command("probe-bodies", () => {
              const found = world.nearby([3, 3], 2, { kinds: ["body"] });
              say("bodies=" + found.map(x => x.id + "|" + x.place).join(","));
            }, { costs_time: false });

            command("burn-barrel", () => {
              op({ op: "deliver_stimulus", stimulus: "uw-rules:fire", target: "body:uw-camp:floor_a@barrel", amount: 2 });
            });

            command("probe-actors", () => {
              const found = world.nearby([3, 3], 5, { kinds: ["actor"] });
              say("actors=" + found.map(x => x.id).join(",") + "|");
            }, { costs_time: false });

            command("probe-companion-cell", () => {
              const bodies = world.nearby([5.5, 3.5, 0], 0.5, { kinds: ["body"] });
              const party = world.nearby([5.5, 3.5, 0], 0.5, { kinds: ["character"] });
              say("comp_bodies=" + bodies.map(x => x.place).join(",") + "|comp_party=" + party.map(x => x.place).join(",") + "|");
            }, { costs_time: false });

            command("probe-objects", () => {
              const found = world.nearby([2, 3], 5, { kinds: ["object"] });
              say("objs=" + found.map(x => x.id + "|" + x.place + "@" + x.x + "," + x.y).join(","));
            }, { costs_time: false });

            command("probe-secret-box", () => {
              const c = systemic_conditions("object:uw-camp:floor_a@secret_box").map(x => x.id).join(",");
              say("secret_conds=" + c);
            }, { costs_time: false });

            command("replace-crate", () => {
              op({ op: "destroy_object", id: "crate" });
              op({ op: "spawn_object", id: "crate", kind: "prop", name: "Replacement Crate", at: [2, 2], tags: ["wood"] });
            });

            command("burn-replaced-crate", () => {
              op({ op: "deliver_stimulus", stimulus: "uw-rules:fire", target: "object:uw-camp:floor_a@crate", amount: 2 });
            });

            command("probe-crate-conds", () => {
              const c = systemic_conditions("object:uw-camp:floor_a@crate").map(x => x.id).join(",");
              say("crate_conds=" + c);
            }, { costs_time: false });

            command("spawn-keg", () => {
              op({ op: "spawn_object", id: "dyn_keg", kind: "prop", name: "Dynamic Keg", at: [2, 2], tags: ["wood"] });
            });

            command("burn-dyn-keg", () => {
              op({ op: "deliver_stimulus", stimulus: "uw-rules:fire", target: "object:uw-camp:floor_a@dyn_keg", amount: 2 });
            });

            command("probe-dyn-keg", () => {
              const c = systemic_conditions("object:uw-camp:floor_a@dyn_keg").map(x => x.id).join(",");
              say("keg_conds=" + c);
            }, { costs_time: false });

            command("burn-sdk-brazier", () => {
              op({ op: "deliver_stimulus", stimulus: "uw-rules:fire", target: "brazier:uw-camp:floor_a@east", amount: 2 });
            });

            command("probe-sdk-brazier", () => {
              const c = systemic_conditions("brazier:uw-camp:floor_a@east").map(x => x.id).join(",");
              say("brazier_conds=" + c + "|");
            }, { costs_time: false });

            {{extraCmds}}
            """);
    }
}
