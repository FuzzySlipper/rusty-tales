using System.Text;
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

namespace RustyTales.Tests;

/// <summary>
/// Remaining consumer readiness gaps from #11601:
/// - Held-until-released windup timed actions with <c>action.charge</c> / <c>action.held_ms</c>, auto-release, projectile charge preservation, and save/load
/// - Nested containers (<c>item.container</c>, <c>stow</c>/<c>unpack</c>/<c>contents</c>, weight multipliers, cycle checks, recursive <c>CarriedItems</c>, save/load)
/// - Pack mass capacity (<c>campaign.inventory.max_weight</c>) enforced on floor pickup and cross-pack moves
/// - Real-time rest in a real-time tactical area
/// </summary>
public sealed class ConsumerGapsFollowupTests
{
    [Fact]
    public void HeldWindup_HoldsUntilReleased_ScalesDamageByCharge_AndPersistsAcrossSaveLoad()
    {
        using TempModules scratch = new();
        string campDir = WriteFollowupCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        CampaignRunner runner = StartRunner(set);
        TacticsState tactics = TacticsDomain.StateOf(runner.State.Domains);
        TacticalBody foe = tactics.Areas["gap-camp:arena"]["foe"];
        decimal hpBefore = runner.State.Member(foe, "foe").Tracks["hp"].Current!.Value;

        // Start charged swing (hold_windup: true, full_charge_ms: 1000, hit damage: 4 + round(8 * action.charge))
        List<PlayFact> startFacts = runner.Execute("act power_swing at foe", DeterministicRandom.Shared);
        Assert.Single(startFacts.OfType<ActionPhaseFact>(), f => f.Phase == "windup");

        // Advance 500 ms -> MUST stay in windup (never auto-commits)
        runner.Advance(500, DeterministicRandom.Shared);
        Assert.Equal(500, runner.State.Clock.ElapsedMs);
        string heroId = runner.State.Party[0].Id;
        RunningAction? holding = tactics.Areas["gap-camp:arena"]["party"].Actors[heroId].Action;
        Assert.NotNull(holding);
        Assert.True(holding!.Holding);
        Assert.Equal("windup", holding.PhaseName);
        Assert.Equal(hpBefore, runner.State.Member(foe, "foe").Tracks["hp"].Current!.Value);

        // Save and reload while holding windup!
        CampaignRunner resumed = SaveAndReload(runner, set);
        TacticsState resumedTactics = TacticsDomain.StateOf(resumed.State.Domains);
        RunningAction? reloadedHold = resumedTactics.Areas["gap-camp:arena"]["party"].Actors[heroId].Action;
        Assert.NotNull(reloadedHold);
        Assert.True(reloadedHold!.Holding);
        Assert.Equal(1000, reloadedHold.FullChargeMs);

        // Release at 500 ms -> charge = 0.5 -> enters commit -> advances through effect -> deals 4 + round(8 * 0.5) = 8 damage!
        List<PlayFact> relFacts = resumed.Execute("release", DeterministicRandom.Shared);
        ActionReleasedFact released = Assert.Single(relFacts.OfType<ActionReleasedFact>());
        Assert.Equal(500, released.HeldMs);
        Assert.Equal(0.5m, released.Charge);

        // Step through commit (100 ms) + effect (100 ms) + recovery (100 ms)
        resumed.Advance(400, DeterministicRandom.Shared);
        decimal hpAfterHalf = resumed.State.Member(resumedTactics.Areas["gap-camp:arena"]["foe"], "foe").Tracks["hp"].Current!.Value;
        Assert.Equal(hpBefore - 8m, hpAfterHalf);

        // Now hold 1200 ms (> full_charge_ms 1000) -> charge clamps at 1.0 -> deals 4 + 8 = 12 damage!
        resumed.Execute("act power_swing at foe", DeterministicRandom.Shared);
        resumed.Advance(1200, DeterministicRandom.Shared);
        List<PlayFact> fullRel = resumed.Execute("release", DeterministicRandom.Shared);
        ActionReleasedFact fullReleased = Assert.Single(fullRel.OfType<ActionReleasedFact>());
        Assert.Equal(1200, fullReleased.HeldMs);
        Assert.Equal(1m, fullReleased.Charge);
        resumed.Advance(400, DeterministicRandom.Shared);
        decimal hpAfterFull = resumed.State.Member(resumedTactics.Areas["gap-camp:arena"]["foe"], "foe").Tracks["hp"].Current!.Value;
        Assert.Equal(hpAfterHalf - 12m, hpAfterFull);
    }

    [Fact]
    public void HeldWindup_MaxHoldAutoReleases_AndChargedProjectilePreservesChargeMidFlight()
    {
        using TempModules scratch = new();
        string campDir = WriteFollowupCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        CampaignRunner runner = StartRunner(set);
        TacticsState tactics = TacticsDomain.StateOf(runner.State.Domains);
        decimal hpBefore = runner.State.Member(tactics.Areas["gap-camp:arena"]["foe"], "foe").Tracks["hp"].Current!.Value;

        // charged_bow has hold_windup: true, full_charge_ms: 1000, max_hold_ms: 500, cell_ms: 200, hit damage: 2 + round(10 * action.charge)
        runner.Execute("act charged_bow at foe", DeterministicRandom.Shared);

        // Step 500 ms -> max_hold_ms auto-releases with charge = 0.5 and looses projectile (commit_ms = 0, effect starts immediately!)
        List<PlayFact> stepFacts = runner.Advance(500, DeterministicRandom.Shared);
        ActionReleasedFact autoReleased = Assert.Single(stepFacts.OfType<ActionReleasedFact>());
        Assert.Equal(500, autoReleased.HeldMs);
        Assert.Equal(0.5m, autoReleased.Charge);

        // Save mid-flight (projectile takes 200 ms to cross 1 cell), reload, and finish flight
        CampaignRunner resumed = SaveAndReload(runner, set);
        resumed.Advance(300, DeterministicRandom.Shared);
        TacticsState resumedTactics = TacticsDomain.StateOf(resumed.State.Domains);
        decimal hpAfterShot = resumed.State.Member(resumedTactics.Areas["gap-camp:arena"]["foe"], "foe").Tracks["hp"].Current!.Value;
        Assert.Equal(hpBefore - 7m, hpAfterShot); // 2 + round(10 * 0.5) = 7
    }

    [Fact]
    public void NestedContainers_StowUnpackContentsWeightMultiplierCycleGuardAndSaveLoad()
    {
        using TempModules scratch = new();
        string campDir = WriteFollowupCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        CampaignRunner runner = StartRunner(set);
        RuleSet rules = set.Rules!;
        Definition packBag = rules.OfType(DefinitionTypes.Item).Single(i => i.Id == "magic_pack"); // wt 1, spaces 3, weight_multiplier 0.5
        Definition pouch = rules.OfType(DefinitionTypes.Item).Single(i => i.Id == "pouch"); // wt 1, spaces 2, max_weight 6
        Definition gem = rules.OfType(DefinitionTypes.Item).Single(i => i.Id == "ruby"); // wt 4
        Definition anvil = rules.OfType(DefinitionTypes.Item).Single(i => i.Id == "anvil"); // wt 10

        runner.State.Inventory.Add(packBag);  // pack/1
        runner.State.Inventory.Add(pouch);    // pack/2
        runner.State.Inventory.Add(gem);      // pack/3
        runner.State.Inventory.Add(anvil);    // pack/4

        // Stow pouch (pack/2) into magic_pack (pack/1)
        List<PlayFact> stow1 = runner.Execute("stow pack/2 pack/1", DeterministicRandom.Shared);
        Assert.Single(stow1.OfType<StowedFact>());

        // Stow ruby (pack/3) into the nested pouch (pack/1:1)
        List<PlayFact> stow2 = runner.Execute("stow pack/3 pack/1:1", DeterministicRandom.Shared);
        Assert.Single(stow2.OfType<StowedFact>());

        // Anvil (wt 10) exceeds pouch's max_weight (6) -> refused!
        RefusedFact tooHeavy = Assert.Single(runner.Execute("stow pack/4 pack/1:1", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("weight", tooHeavy.Reason, StringComparison.OrdinalIgnoreCase);

        // Cycle prevention: cannot stow magic_pack inside its own nested pouch!
        RefusedFact cycle = Assert.Single(runner.Execute("stow pack/1 pack/1:1", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("inside itself", cycle.Reason, StringComparison.OrdinalIgnoreCase);

        // Carried weight of magic_pack = 1 (own) + 0.5 * (1 (pouch) + 4 (ruby)) = 3.5!
        ItemCopy magicCopy = runner.State.Inventory.CopyAt(0)!;
        Assert.Equal(3.5m, magicCopy.TotalWeight);

        // Nested ruby is still visible to CarriedItems!
        Assert.Contains(gem, runner.State.CarriedItems);

        // `contents` lists nested contents and weight
        TextFact contentsText = Assert.Single(runner.Execute("contents pack/1", DeterministicRandom.Shared).OfType<TextFact>());
        Assert.Contains("Belt Pouch", contentsText.Text, StringComparison.Ordinal);
        TextFact innerText = Assert.Single(runner.Execute("contents pack/1:1", DeterministicRandom.Shared).OfType<TextFact>());
        Assert.Contains("Heavy Ruby", innerText.Text, StringComparison.Ordinal);

        // Save and reload preserves full nested hierarchy!
        CampaignRunner reloaded = SaveAndReload(runner, set);
        ItemCopy reloadedPack = reloaded.State.Inventory.CopyAt(0)!;
        Assert.Equal(3.5m, reloadedPack.TotalWeight);
        Assert.Equal("gap-rules:pouch", reloadedPack.Contents[0]?.Item.QualifiedId);
        Assert.Equal("gap-rules:ruby", reloadedPack.Contents[0]?.Contents[0]?.Item.QualifiedId);

        // Unpacking ruby from lightened pack while overloaded by the 10-wt anvil (13.5 + 2 > 12) is refused!
        RefusedFact unpackOver = Assert.Single(reloaded.Execute("unpack pack/1:1 1", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("weight", unpackOver.Reason, StringComparison.OrdinalIgnoreCase);

        // Discard anvil (pack/4), then unpack ruby from nested pouch back to shared pack -> succeeds!
        reloaded.Execute("discard pack/4", DeterministicRandom.Shared);
        List<PlayFact> unpacked = reloaded.Execute("unpack pack/1:1 1", DeterministicRandom.Shared);
        Assert.Single(unpacked.OfType<StowedFact>());
        Assert.Empty(reloaded.State.Inventory.CopyAt(0)!.Contents[0]!.Contents);
        Assert.Contains(reloaded.State.Inventory.Copies, c => c.Item == gem);
    }

    [Fact]
    public void MassCapacity_EnforcesMaxWeightOnFloorPickup_AndRealTimeRestWorks()
    {
        using TempModules scratch = new();
        string campDir = WriteFollowupCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        CampaignRunner runner = StartRunner(set);
        // Campaign inventory max_weight = 12. Floor at [0,0] has ruby (wt 4) and anvil (wt 10).
        // Pick up ruby (wt 4 <= 12) -> succeeds!
        List<PlayFact> takeRuby = runner.Execute("take ruby", DeterministicRandom.Shared);
        Assert.Contains(takeRuby.OfType<TextFact>(), t => t.Text.Contains("picks up Heavy Ruby", StringComparison.Ordinal));

        // Pick up anvil (4 + 10 = 14 > 12) -> refused!
        RefusedFact takeAnvil = Assert.Single(runner.Execute("take anvil", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("weight", takeAnvil.Reason, StringComparison.OrdinalIgnoreCase);

        // Real-time rest verification: wound Hero, run timed rest event in real_time tactical area
        Character hero = runner.State.Party[0];
        hero.Tracks["hp"] = new TrackValue { Current = 10, Max = 30 };
        decimal daysBefore = runner.State.ElapsedDays;
        long msBefore = runner.State.Clock.ElapsedMs;

        Definition restEvt = set.Rules!.OfType(DefinitionTypes.Event).Single(e => e.Id == "camp_rest");
        List<PlayFact> restFacts = runner.RunEvent(restEvt, DeterministicRandom.Shared);
        Assert.Contains(restFacts.OfType<TextFact>(), t => t.Text.Contains("Rest period 2/2", StringComparison.Ordinal));
        Assert.True(runner.State.ElapsedDays > daysBefore);
        Assert.True(runner.State.Clock.ElapsedMs > msBefore);
        Assert.Equal(30m, hero.Tracks["hp"].Current);
    }

    private static CampaignRunner StartRunner(ModuleSet set)
    {
        RuleSet rules = set.Rules!;
        Definition campaignDef = rules.OfType(DefinitionTypes.Campaign).Single();
        Definition heroClass = rules.OfType(DefinitionTypes.Class).Single();
        Definition creationDef = rules.OfType(DefinitionTypes.CharacterCreation).Single();
        Character hero = new()
        {
            Name = "Hero",
            Modules = [],
            Race = null,
            Creation = creationDef,
        };
        hero.Levels.Add(new LevelTaken(heroClass, 30, []));
        hero.Attributes["str"] = 14;

        CampaignState state = CampaignRunner.NewState(rules, campaignDef, [hero], seed: 101);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static CampaignRunner SaveAndReload(CampaignRunner runner, ModuleSet set)
    {
        string saveJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes(saveJson)), "gap.json", set, problems);
        Assert.True(loaded is not null && problems.Count == 0, string.Join(Environment.NewLine, problems.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        return new CampaignRunner(set.Rules!, loaded!);
    }

    private static string WriteFollowupCampaign(TempModules scratch)
    {
        scratch.Module("gap-rules", "ruleset");
        scratch.Write("gap-rules/rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Hit Points", "min": 0, "max": "30" },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0 }] },
              { "type": "combat", "id": "standard", "name": "Standard", "track": "hp", "budget": [{ "id": "action", "per_turn": 1 }], "defeated": "self.hp <= 0", "dead": "never", "initiative": "1d10", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "round", "round_seconds": 6 },
              { "type": "resting", "id": "camp_hours", "unit": "hours", "restore": [{ "track": "hp", "amount": "5" }] },
              {
                "type": "character", "id": "dummy", "name": "Training Dummy",
                "vitals": { "tracks": { "hp": 50 } },
                "stats": { "str": 10 },
                "combat": { "xp": 10 }
              },
              {
                "type": "item", "id": "magic_pack", "name": "Lightened Pack", "kind": "container",
                "cost": 50, "currency": "gold", "weight": 1,
                "container": { "spaces": 3, "weight_multiplier": 0.5 }
              },
              {
                "type": "item", "id": "pouch", "name": "Belt Pouch", "kind": "container",
                "cost": 5, "currency": "gold", "weight": 1,
                "container": { "spaces": 2, "max_weight": 6 }
              },
              {
                "type": "item", "id": "ruby", "name": "Heavy Ruby", "kind": "gem",
                "cost": 100, "currency": "gold", "weight": 4
              },
              {
                "type": "item", "id": "anvil", "name": "Iron Anvil", "kind": "junk",
                "cost": 10, "currency": "gold", "weight": 10
              },
              {
                "type": "timed_action", "id": "power_swing", "name": "Power Swing",
                "hold_windup": true,
                "full_charge_ms": "1000",
                "commit_ms": "100",
                "effect_ms": "100",
                "recovery_ms": "100",
                "target": { "shape": "line", "range": 1 },
                "hit": [ { "op": "damage", "track": "hp", "amount": "4 + floor(8 * action.charge)" } ]
              },
              {
                "type": "timed_action", "id": "charged_bow", "name": "Charged Bow",
                "hold_windup": true,
                "full_charge_ms": "1000",
                "max_hold_ms": "500",
                "commit_ms": "0",
                "effect_ms": "100",
                "recovery_ms": "100",
                "target": { "shape": "line", "range": 3, "cell_ms": 200 },
                "hit": [ { "op": "damage", "track": "hp", "amount": "2 + floor(10 * action.charge)" } ]
              },
              {
                "type": "body", "id": "hero_body", "name": "Hero Body",
                "faction": "party", "size": 1, "step_ms": 200, "turn_ms": 100,
                "actions": ["power_swing", "charged_bow"]
              },
              {
                "type": "body", "id": "dummy_body", "name": "Dummy Body",
                "faction": "foes", "size": 1, "step_ms": 400, "turn_ms": 200
              }
            ]
            """);

        scratch.Module("gap-art", "assets");

        string campDir = scratch.Module("gap-camp", "campaign", requires: """{ "id": "gap-rules", "version": "^0.1.0" }, { "id": "gap-art", "version": "^0.1.0" }""");
        scratch.Write("gap-camp/campaign.json", """
            [
              {
                "type": "event", "id": "camp_rest", "kind": "rest",
                "text": "You make camp in the alcove.",
                "tracks": ["gap-rules:hp"],
                "resting": "gap-rules:camp_hours",
                "periods": 2
              },
              {
                "type": "area", "id": "arena", "name": "Practice Arena",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+--+--+--+"
                ],
                "floor_items": [
                  { "at": [0, 0], "item": "gap-rules:ruby" },
                  { "at": [0, 0], "item": "gap-rules:anvil" }
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "tactics", "id": "arena_tactics", "area": "arena",
                "bodies": [
                  { "id": "party", "body": "gap-rules:hero_body", "party": true },
                  { "id": "foe", "name": "Dummy", "body": "gap-rules:dummy_body", "at": [1, 0], "facing": "west", "members": [{ "id": "foe", "name": "Dummy", "character": "gap-rules:dummy" }] }
                ]
              },
              {
                "type": "campaign", "id": "main", "name": "Gap Probe",
                "party": { "min": 1, "max": 4 },
                "inventory": { "shared": true, "spaces": 12, "columns": 4, "max_weight": "12" },
                "clock": { "mode": "real_time", "step_ms": 100 },
                "start": { "area": "arena", "entry": "start" }
              }
            ]
            """);
        return campDir;
    }
}
