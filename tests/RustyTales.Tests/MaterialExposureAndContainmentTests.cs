using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Verification for #11996:
/// - Equipped items' own <c>tags</c> do NOT leak onto the wearer's material tags (<c>CollectCreatureTags</c>),
///   while explicit <c>wearer_tags</c> grant material/tag bindings only while equipped (reverted on unequip, preserved on reload).
/// - <see cref="Evaluator.AdjustStimulus"/> threads each live <see cref="ItemCopy"/> so <c>item.state.*</c>
///   modifiers evaluate on stimuli identically to direct damage.
/// - Opt-in worn equipment exposure (<c>item.exposed</c> / <c>slot.exposed</c>) delivers the incoming
///   <c>rawAmount</c> independently (even when the wearer is immune) without touching unexposed pack controls.
/// - Containment transmission obeys <c>sealed</c>, <c>transmits</c>, <c>blocks_stimuli</c>, <c>exposed_contents</c>,
///   nested container recursion, and the read-only <c>systemic.transmit</c> decision hook.
/// - One condition timer owner on the game clock matches uninterrupted vs. save/resume across transfers.
/// </summary>
public sealed class MaterialExposureAndContainmentTests
{
    [Fact]
    public void UnderworldsPitchTorch_DoesNotTagWearerAsTorchFuel_WhileExposedTorchLightsIndependentlyAndPackedControlStaysUnlit()
    {
        using TempModules scratch = new();
        WriteExposureFixture(scratch);
        string rulesDir = Path.Combine(scratch.Root, "exp-rules");
        string campDir = Path.Combine(scratch.Root, "exp-camp");

        Validate(scratch.Root, rulesDir, campDir);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        // Case 1: Wearer has NO fire immunity, holds exposed pitch_torch in light slot, and carries spare pitch_torch in pack.
        // Burning crate at [3, 3] pulses fire (amount 2) to adjacent [2, 3] (whose tile has soaked_tile halving tile fire 2 -> 1).
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
            runner.Begin(DeterministicRandom.Shared);
            runner.Execute("soak-tile", DeterministicRandom.Shared);

            runner.Execute("light crate", DeterministicRandom.Shared);
            string pulseOut = string.Join("\n", runner.Execute("wait 3s", DeterministicRandom.Shared).Select(f => f.Describe()));
            // Tile adjusted 2 -> 1, yet wearer still started from incoming 2 (20 -> 18 HP) and did NOT catch `lit`!
            Assert.Contains("tile_evt=2->1", pulseOut, StringComparison.Ordinal);

            // Wearer takes 2 HP fire damage (tile's 0.5 multiplier did NOT reduce the wearer's incoming 2) and does NOT catch `lit`!
            Character hero = runner.State.Party[0];
            Assert.Equal(18m, hero.Tracks["hp"].Current);
            Assert.DoesNotContain(hero.ActiveConditions.Entries, c => c.Condition.Id == "lit");

            // Exposed worn torch caught `lit`; spare packed torch stayed completely unlit.
            string probe = string.Join("\n", runner.Execute("probe-torches", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.True(probe.Contains("worn=exp-rules:lit|pack=|", StringComparison.Ordinal), probe);
        }

        // Case 2: Wearer equips fire_ward_ring (fire multiplier 0 -> immune, effective=0 on wearer),
        // yet exposed worn pitch_torch STILL receives the incoming rawAmount=2 independently and catches `lit`!
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
            runner.Begin(DeterministicRandom.Shared);
            runner.Execute("equip 1 fire_ward_ring", DeterministicRandom.Shared);

            runner.Execute("light crate", DeterministicRandom.Shared);
            runner.Execute("wait 3s", DeterministicRandom.Shared);

            Character hero = runner.State.Party[0];
            Assert.Equal(20m, hero.Tracks["hp"].Current);
            Assert.DoesNotContain(hero.ActiveConditions.Entries, c => c.Condition.Id == "lit");

            string probe = string.Join("\n", runner.Execute("probe-torches", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.True(probe.Contains("worn=exp-rules:lit|pack=|", StringComparison.Ordinal), probe);
        }
    }

    [Fact]
    public void HousefireDampCloak_WearerTagsAndItemStateModifier_WorkWhileEquipped_RevertOnUnequip_AndPersistAcrossReload()
    {
        using TempModules scratch = new();
        WriteExposureFixture(scratch);
        string rulesDir = Path.Combine(scratch.Root, "exp-rules");
        string campDir = Path.Combine(scratch.Root, "exp-camp");

        Validate(scratch.Root, rulesDir, campDir);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        // Damp cloak starts equipped with wearer_tags: ["smoke_filter"] and item.state.moisture = 2 (modifier: value "-item.state.moisture" on smoke).
        // Delivering smoke amount 4 -> effective = 4 - 2 = 2 AND smoke_filter material grants `masked`!
        string eqOut = string.Join("\n", runner.Execute("smoke-party", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("smoke_evt=4->2", eqOut, StringComparison.Ordinal);
        Assert.Contains(runner.State.Party[0].ActiveConditions.Entries, c => c.Condition.Id == "masked");
        Assert.Equal(18m, runner.State.Party[0].Tracks["hp"].Current);

        // Save and reload while damp_cloak is equipped -> wearer_tags and item.state.moisture modifier persist identically.
        string savedJson = SaveFile.ToJson(runner.State, set);
        List<RustyTales.Kernel.Modules.ModuleDiagnostic> loadProblems = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "cloak-reload.json", set, loadProblems);
        Assert.NotNull(loaded);
        Assert.Empty(loadProblems);

        CampaignRunner resumed = new(rules, loaded!);
        resumed.Execute("clear-masked", DeterministicRandom.Shared);
        string reloadOut = string.Join("\n", resumed.Execute("smoke-party", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("smoke_evt=4->2", reloadOut, StringComparison.Ordinal);
        Assert.Contains(resumed.State.Party[0].ActiveConditions.Entries, c => c.Condition.Id == "masked");

        // Unequip damp_cloak -> wearer loses `smoke_filter` wearer_tag and `moisture` modifier immediately!
        resumed.Execute("clear-masked", DeterministicRandom.Shared);
        string unequipOut = string.Join("\n", resumed.Execute("unequip 1 damp_cloak", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.DoesNotContain("refused", unequipOut, StringComparison.OrdinalIgnoreCase);

        string bareOut = string.Join("\n", resumed.Execute("smoke-party", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("smoke_evt=4->4", bareOut, StringComparison.Ordinal);
        Assert.DoesNotContain(resumed.State.Party[0].ActiveConditions.Entries, c => c.Condition.Id == "masked");
    }

    [Fact]
    public void NestedContainers_OpenVsSealedTransmitsBlocks_AndReadOnlySystemicTransmitHook()
    {
        using TempModules scratch = new();
        WriteExposureFixture(scratch, includeTransmitHook: false);
        string rulesDir = Path.Combine(scratch.Root, "exp-rules");
        string campDir = Path.Combine(scratch.Root, "exp-camp");

        Validate(scratch.Root, rulesDir, campDir);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        // Data-only transmission rules: open vs sealed vs sealed+transmits vs blocks_stimuli.
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
            runner.Begin(DeterministicRandom.Shared);
            SeedFourNestedPouchesInChest(runner, rules);

            runner.Execute("heat-chest", DeterministicRandom.Shared);
            runner.Execute("wait 3s", DeterministicRandom.Shared);

            string probe = string.Join("\n", runner.Execute("probe-chest-scrolls", DeterministicRandom.Shared).Select(f => f.Describe()));
            // Index 0: open_pouch -> burning; Index 1: sealed_pouch -> sheltered;
            // Index 2: vented_case (sealed + transmits:[fire]) -> burning; Index 3: warded_pouch (blocks_stimuli:[fire]) -> sheltered.
            Assert.True(probe.Contains("s0=exp-rules:burning|s1=|s2=exp-rules:burning|s3=|", StringComparison.Ordinal), probe);
        }

        // Now with read-only systemic.transmit hook overriding open_pouch -> false and sealed_pouch -> true while returning null for others!
        using TempModules scratchHook = new();
        WriteExposureFixture(scratchHook, includeTransmitHook: true);
        string rulesHookDir = Path.Combine(scratchHook.Root, "exp-rules");
        string campHookDir = Path.Combine(scratchHook.Root, "exp-camp");
        Validate(scratchHook.Root, rulesHookDir, campHookDir);
        ModuleSet setHook = ModuleLoader.Load(campHookDir, [scratchHook.Root], domains: TalesDomains.Default);
        Assert.True(setHook.IsValid, string.Join(Environment.NewLine, setHook.Diagnostics));
        RuleSet rulesHook = setHook.Rules!;
        Definition campHook = rulesHook.OfType(DefinitionTypes.Campaign).Single();

        {
            CampaignRunner runner = new(rulesHook, CampaignRunner.NewState(rulesHook, campHook, CampaignRunner.StartingParty(rulesHook, campHook)!, seed: 1));
            runner.Begin(DeterministicRandom.Shared);
            SeedFourNestedPouchesInChest(runner, rulesHook);

            runner.Execute("heat-chest", DeterministicRandom.Shared);
            runner.Execute("wait 3s", DeterministicRandom.Shared);

            string probe = string.Join("\n", runner.Execute("probe-chest-scrolls", DeterministicRandom.Shared).Select(f => f.Describe()));
            // Hook flipped open_pouch (s0) -> blocked, sealed_pouch (s1) -> allowed, passed (null) on vented_case (s2=burning) and warded_pouch (s3=empty)!
            Assert.True(probe.Contains("s0=|s1=exp-rules:burning|s2=exp-rules:burning|s3=|", StringComparison.Ordinal), probe);
        }
    }

    [Fact]
    public void ClockContinuity_ExposedTorchBurnAndTransferAcrossSaveResume_MatchesUninterruptedRun()
    {
        using TempModules scratch = new();
        WriteExposureFixture(scratch);
        string rulesDir = Path.Combine(scratch.Root, "exp-rules");
        string campDir = Path.Combine(scratch.Root, "exp-camp");
        Validate(scratch.Root, rulesDir, campDir);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        // Run A: uninterrupted — light crate -> wait 3s (worn torch catches `lit`, 20s duration) -> wait 10s -> unequip torch to pack -> wait 15s (total 28s).
        CampaignRunner uninterrupted = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        uninterrupted.Begin(DeterministicRandom.Shared);
        uninterrupted.Execute("light crate", DeterministicRandom.Shared);
        uninterrupted.Execute("wait 3s", DeterministicRandom.Shared);
        uninterrupted.Execute("wait 10s", DeterministicRandom.Shared);
        uninterrupted.Execute("unequip 1 pitch_torch", DeterministicRandom.Shared);
        string midUnint = string.Join("\n", uninterrupted.Execute("probe-all-pack-torches", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("lit_count=1", midUnint, StringComparison.Ordinal);
        uninterrupted.Execute("wait 15s", DeterministicRandom.Shared);
        string endUnint = string.Join("\n", uninterrupted.Execute("probe-all-pack-torches", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("lit_count=0", endUnint, StringComparison.Ordinal);

        // Run B: save right after unequipping to pack, reload, then wait the exact same remaining 15s.
        CampaignRunner split = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        split.Begin(DeterministicRandom.Shared);
        split.Execute("light crate", DeterministicRandom.Shared);
        split.Execute("wait 3s", DeterministicRandom.Shared);
        split.Execute("wait 10s", DeterministicRandom.Shared);
        split.Execute("unequip 1 pitch_torch", DeterministicRandom.Shared);

        string savedJson = SaveFile.ToJson(split.State, set);
        List<RustyTales.Kernel.Modules.ModuleDiagnostic> problems = [];
        CampaignState? reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "continuity.json", set, problems);
        Assert.NotNull(reloadedState);
        Assert.Empty(problems);

        CampaignRunner resumed = new(rules, reloadedState!);
        string midResumed = string.Join("\n", resumed.Execute("probe-all-pack-torches", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Equal(midUnint, midResumed);

        resumed.Execute("wait 15s", DeterministicRandom.Shared);
        string endResumed = string.Join("\n", resumed.Execute("probe-all-pack-torches", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Equal(endUnint, endResumed);
        Assert.Equal(uninterrupted.State.Time.GameMs, resumed.State.Time.GameMs);
    }

    [Fact]
    public void ReviewRegressions_TouchingPulse_NestedSeal_NonStimulusContents_DynamicState_ModuleIdentity_DropTake_AndActualSlot()
    {
        // R11996-1, R11996-2, R11996-3, R11996-4, R11996-5, R11996-6, R11996-7
        using TempModules scratch = new();
        WriteExposureFixture(scratch);

        // Add an extension module declaring its OWN `ext-rules:fire` stimulus (R11996-2)
        // plus two same-kind slots (`slot_a`, `slot_b`) to test actual slot placement (R11996-7),
        // touching emitter + exposed_contents chest (R11996-1), chest unseal + non-stimulus contents op (R11996-4/5),
        // and dynamic object state persistence (R11996-6).
        scratch.Manifest("ext-rules", """
            {
              "format": 1,
              "id": "ext-rules",
              "kind": "extension",
              "version": "0.1.0",
              "title": "Extension Rules",
              "requires": [{ "id": "exp-rules", "version": "^0.1.0" }],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine("ext-rules", "ext.json"), """
            [
              { "type": "stimulus", "id": "fire", "name": "Arcane Fire", "default_track": "exp-rules:hp" },
              { "type": "condition", "id": "marked", "name": "Marked", "after_ms": 5000 },
              {
                "type": "condition",
                "id": "touch_ember",
                "name": "Touching Ember",
                "after_ms": 60000,
                "every_ms": 3000,
                "emit": [{ "stimulus": "exp-rules:fire", "amount": 2, "to": "touching" }]
              },
              {
                "type": "condition",
                "id": "ext_heat_contents",
                "name": "Ext Heat Contents",
                "after_ms": 60000,
                "every_ms": 3000,
                "emit": [{ "stimulus": "ext-rules:fire", "amount": 2, "to": "contents" }]
              },
              {
                "type": "material",
                "id": "ext_paper",
                "name": "Arcane Paper",
                "tag": "paper",
                "catches": [{ "on": "ext-rules:fire", "at_least": 1, "becomes": "ext-rules:marked" }]
              },
              { "type": "slot", "id": "left_hand", "name": "Left Hand", "kinds": ["wand"], "count": 1, "exposed": true },
              { "type": "slot", "id": "belt_pouch", "name": "Belt Pouch", "kinds": ["wand"], "count": 1 },
              { "type": "item", "id": "tinder_wand", "name": "Tinder Wand", "kind": "wand", "tags": ["torch_fuel"], "weight": 1, "cost": 1, "currency": "exp-rules:gold" },
              {
                "type": "interaction",
                "id": "unseal_chest",
                "verb": "unseal",
                "target": { "kind": "object" },
                "operations": [{ "op": "set_state", "to": "target", "key": "sealed", "value": false }]
              },
              {
                "type": "interaction",
                "id": "mark_direct_contents",
                "verb": "stamp",
                "target": { "kind": "object" },
                "operations": [{ "op": "apply_condition", "to": "contents", "condition": "ext-rules:marked" }]
              },
              {
                "type": "interaction",
                "id": "arm_prop",
                "verb": "arm",
                "target": { "kind": "object", "tags": ["wood"] },
                "operations": [{ "op": "set_state", "to": "target", "key": "mode", "value": "armed" }]
              },
              {
                "type": "interaction",
                "id": "trigger_armed_prop",
                "verb": "trigger",
                "target": { "kind": "object", "tags": ["wood"], "state": { "mode": "armed" } },
                "text": "Armed prop triggered!"
              }
            ]
            """);

        scratch.Manifest("ext-camp", """
            {
              "format": 1,
              "id": "ext-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Regression Campaign",
              "requires": [
                { "id": "exp-rules", "version": "^0.1.0" },
                { "id": "ext-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/checks.ts"] }
            }
            """);
        scratch.Write(Path.Combine("ext-camp", "world.json"), """
            [
              {
                "type": "area",
                "id": "room",
                "name": "Regression Room",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+--+--+",
                  "|              |",
                  "+  +  +  +  +  +",
                  "|              |",
                  "+  +  +  +  +  +",
                  "|              |",
                  "+  +  +  +  +  +",
                  "|              |",
                  "+--+--+--+--+--+"
                ],
                "objects": [
                  { "id": "brazier", "name": "Brazier", "kind": "prop", "at": [1, 1], "tags": ["stone"] },
                  { "id": "open_chest", "name": "Open Chest", "kind": "container", "at": [1, 1], "container": { "spaces": 6, "exposed_contents": true } },
                  { "id": "sealed_chest", "name": "Sealed Chest", "kind": "container", "at": [3, 1], "container": { "spaces": 6, "sealed": true } },
                  { "id": "crate", "name": "Dry Crate", "kind": "prop", "at": [3, 3], "tags": ["wood"] }
                ],
                "entries": { "start": { "at": [2, 3], "facing": "east" } }
              },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Delver",
                  "levels": [{ "class": "exp-rules:delver", "gain": 20 }],
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "equipment": ["exp-rules:pitch_torch", "ext-rules:tinder_wand", "ext-rules:tinder_wand"],
                  "pack": []
                }
              },
              {
                "type": "campaign",
                "id": "ext",
                "name": "Regression Test",
                "start": { "area": "room", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);
        scratch.Write(Path.Combine("ext-camp", "scripts", "checks.ts"), """
            command("light-brazier", () => {
              op({ op: "apply_systemic_condition", condition: "ext-rules:touch_ember", target: "object:ext-camp:room@brazier" });
            });
            command("light-sealed-chest-scroll", () => {
              op({ op: "apply_systemic_condition", condition: "ext-rules:touch_ember", target: "objitem:ext-camp:room@sealed_chest:0" });
            });
            command("light-open-chest-scroll", () => {
              op({ op: "apply_systemic_condition", condition: "ext-rules:touch_ember", target: "objitem:ext-camp:room@open_chest:0" });
            });
            command("heat-sealed-chest", () => {
              op({ op: "apply_systemic_condition", condition: "exp-rules:heating_contents", target: "object:ext-camp:room@sealed_chest" });
            });
            command("ext-heat-open-chest", () => {
              op({ op: "apply_systemic_condition", condition: "ext-rules:ext_heat_contents", target: "object:ext-camp:room@open_chest" });
            });
            command("spawn-keg", () => {
              op({ op: "spawn_object", id: "dyn_keg", kind: "keg", name: "Dynamic Keg", at: [2, 2], tags: ["wood"] });
            });
            command("mark-keg", () => {
              op({ op: "apply_systemic_condition", condition: "ext-rules:marked", target: "object:ext-camp:room@dyn_keg" });
            });
            command("burn-party", () => {
              op({ op: "deliver_stimulus", stimulus: "exp-rules:fire", target: `character:${party().members[0]!.id}`, amount: 2 });
            });
            command("probe-wands", () => {
              const p = party().members[0];
              if (!p) return;
              const wands = p.belongings.equipment.filter(i => i.local_id === "tinder_wand");
              const res = wands.map(w => w.slot + ":" + systemic_conditions(w.place).map(c => c.id).join(",")).join("|");
              say("wands=" + res);
            }, { costs_time: false });
            """);

        string rulesDir = Path.Combine(scratch.Root, "exp-rules");
        string extDir = Path.Combine(scratch.Root, "ext-rules");
        string campDir = Path.Combine(scratch.Root, "ext-camp");
        Validate(scratch.Root, rulesDir, extDir);
        using (StringWriter valCamp = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], valCamp, scratch.Root, TalesDomains.Default) == TalesCli.Ok, valCamp.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        // 1) R11996-1: touching pulse reaches open exposed_contents chest AND its scroll once.
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
            runner.Begin(DeterministicRandom.Shared);
            Definition scroll = rules.Find(DefinitionTypes.Item, "exp-rules:dry_scroll", out _)!;
            runner.State.Features.ObjectStates["ext-camp:room@open_chest"] = new WorldObjectState { Contents = [ItemCopy.Default(scroll)] };
            runner.Execute("light-brazier", DeterministicRandom.Shared);
            IReadOnlyList<PlayFact> waitFacts = runner.Execute("wait 3s", DeterministicRandom.Shared);
            int scrollHits = waitFacts.OfType<StimulusDeliveredFact>().Count(f => f.TargetPlace == "objitem:ext-camp:room@open_chest:0");
            Assert.Equal(1, scrollHits);
            Assert.Contains(
                runner.State.Features.ObjectStates["ext-camp:room@open_chest"].Contents![0].Conditions,
                c => c.Condition.QualifiedId == "exp-rules:burning");
        }

        // 1b) R11996-8: touching pulse from inside sealed_chest MUST NOT escape via the cell route to the chest or tile!
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
            runner.Begin(DeterministicRandom.Shared);
            Definition scroll = rules.Find(DefinitionTypes.Item, "exp-rules:dry_scroll", out _)!;
            runner.State.Features.ObjectStates["ext-camp:room@sealed_chest"] = new WorldObjectState { Contents = [ItemCopy.Default(scroll)] };
            runner.Execute("light-sealed-chest-scroll", DeterministicRandom.Shared);
            IReadOnlyList<PlayFact> waitFacts = runner.Execute("wait 3s", DeterministicRandom.Shared);
            Assert.DoesNotContain(waitFacts.OfType<StimulusDeliveredFact>(), f => f.TargetPlace == "object:ext-camp:room@sealed_chest");
            Assert.DoesNotContain(waitFacts.OfType<StimulusDeliveredFact>(), f => f.TargetPlace == "tile:ext-camp:room@3,1");
        }

        // 2) R11996-2: vented_case (transmits: ["fire"] in exp-rules) must NOT transmit ext-rules:fire.
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
            runner.Begin(DeterministicRandom.Shared);
            Definition scroll = rules.Find(DefinitionTypes.Item, "exp-rules:dry_scroll", out _)!;
            Definition ventedCase = rules.Find(DefinitionTypes.Item, "exp-rules:vented_case", out _)!;
            runner.State.Features.ObjectStates["ext-camp:room@open_chest"] = new WorldObjectState
            {
                Contents = [ItemCopy.Default(ventedCase).WithContents([ItemCopy.Default(scroll)])],
            };
            runner.Execute("ext-heat-open-chest", DeterministicRandom.Shared);
            runner.Execute("wait 3s", DeterministicRandom.Shared);
            ItemCopy nestedScroll = runner.State.Features.ObjectStates["ext-camp:room@open_chest"].Contents![0].Contents[0]!;
            Assert.Empty(nestedScroll.Conditions);
        }

        // 3) R11996-4 & R11996-5: opening outer chest does NOT unseal nested sealed_pouch;
        //    and non-stimulus `stamp` (`apply_condition` to `contents`) only affects direct child, not nested scroll.
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
            runner.Begin(DeterministicRandom.Shared);
            Definition scroll = rules.Find(DefinitionTypes.Item, "exp-rules:dry_scroll", out _)!;
            Definition sealedPouch = rules.Find(DefinitionTypes.Item, "exp-rules:sealed_pouch", out _)!;
            runner.State.Features.ObjectStates["ext-camp:room@sealed_chest"] = new WorldObjectState
            {
                Contents = [ItemCopy.Default(sealedPouch).WithContents([ItemCopy.Default(scroll)])],
            };
            runner.Execute("unseal sealed_chest", DeterministicRandom.Shared);
            runner.Execute("stamp sealed_chest", DeterministicRandom.Shared);
            ItemCopy pouchAfterStamp = runner.State.Features.ObjectStates["ext-camp:room@sealed_chest"].Contents![0];
            Assert.Contains(pouchAfterStamp.Conditions, c => c.Condition.QualifiedId == "ext-rules:marked");
            Assert.Empty(pouchAfterStamp.Contents[0]!.Conditions);

            runner.Execute("heat-sealed-chest", DeterministicRandom.Shared);
            runner.Execute("wait 3s", DeterministicRandom.Shared);
            ItemCopy scrollAfterHeat = runner.State.Features.ObjectStates["ext-camp:room@sealed_chest"].Contents![0].Contents[0]!;
            Assert.DoesNotContain(scrollAfterHeat.Conditions, c => c.Condition.QualifiedId == "exp-rules:burning");
        }

        // 4) R11996-6: runtime-spawned object persists set_state across subsequent interactions AND condition expiry.
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
            runner.Begin(DeterministicRandom.Shared);
            runner.Execute("spawn-keg", DeterministicRandom.Shared);
            runner.Execute("arm dyn_keg", DeterministicRandom.Shared);
            string trig1 = string.Join("\n", runner.Execute("trigger dyn_keg", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("Armed prop triggered!", trig1, StringComparison.Ordinal);
            runner.Execute("mark-keg", DeterministicRandom.Shared);
            runner.Execute("wait 6s", DeterministicRandom.Shared); // expires `marked` (5s)
            string trig2 = string.Join("\n", runner.Execute("trigger dyn_keg", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("Armed prop triggered!", trig2, StringComparison.Ordinal);
        }

        // 5) R11996-7: actual EquipmentSlots placement governs exposure (only copy in exposed left_hand catches fire, not belt_pouch).
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
            runner.Begin(DeterministicRandom.Shared);
            runner.Execute("burn-party", DeterministicRandom.Shared);
            string probe = string.Join("\n", runner.Execute("probe-wands", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("wands=left_hand:exp-rules:lit|belt_pouch:", probe, StringComparison.Ordinal);
            Assert.DoesNotContain("belt_pouch:exp-rules:lit", probe, StringComparison.Ordinal);
        }

        // 6) R11996-3: dropping a lit torch onto the floor and taking it back both keep its expiry ticking identically across uninterrupted and save/reload runs.
        {
            CampaignRunner unint = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
            unint.Begin(DeterministicRandom.Shared);
            unint.Execute("burn-party", DeterministicRandom.Shared); // lights worn pitch_torch (20s duration)
            unint.Execute("unequip 1 pitch_torch", DeterministicRandom.Shared);
            unint.Execute("wait 5s", DeterministicRandom.Shared); // builds index with pack key
            unint.Execute("drop pitch_torch", DeterministicRandom.Shared); // moves lit torch to floor!
            Assert.Single(unint.State.Features.FloorItems);
            Assert.Contains(unint.State.Features.FloorItems[0].Copy.Conditions, c => c.Condition.QualifiedId == "exp-rules:lit");

            string savedAfterDrop = SaveFile.ToJson(unint.State, set);
            List<RustyTales.Kernel.Modules.ModuleDiagnostic> dropProblems = [];
            CampaignState? loadedAfterDrop = SaveFile.Read(Encoding.UTF8.GetBytes(savedAfterDrop), "drop.json", set, dropProblems);
            Assert.NotNull(loadedAfterDrop);
            Assert.Empty(dropProblems);
            CampaignRunner resumedDrop = new(rules, loadedAfterDrop!);

            unint.Execute("wait 16s", DeterministicRandom.Shared); // total 21s > 20s -> must expire on floor!
            resumedDrop.Execute("wait 16s", DeterministicRandom.Shared);
            Assert.Empty(unint.State.Features.FloorItems[0].Copy.Conditions);
            Assert.Empty(resumedDrop.State.Features.FloorItems[0].Copy.Conditions);

            // Reverse direction: take a lit torch from the floor into pack and verify expiry without save/reload!
            CampaignRunner takeRun = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
            takeRun.Begin(DeterministicRandom.Shared);
            takeRun.Execute("burn-party", DeterministicRandom.Shared);
            takeRun.Execute("unequip 1 pitch_torch", DeterministicRandom.Shared);
            takeRun.Execute("drop pitch_torch", DeterministicRandom.Shared);
            takeRun.Execute("wait 5s", DeterministicRandom.Shared); // builds index with floor key
            takeRun.Execute("take pitch_torch", DeterministicRandom.Shared); // moves lit torch back to pack!
            takeRun.Execute("wait 16s", DeterministicRandom.Shared); // total 21s > 20s -> must expire in pack!
            Assert.All(takeRun.State.Inventory.CopyCells.Concat(takeRun.State.Party[0].Pack.CopyCells).Where(c => c is not null), c => Assert.Empty(c!.Conditions));

            // R11996-9: grid UI drag-and-drop (`ui-drop ... world_ground`) MUST also invalidate the clock index!
            CampaignRunner uiDropRun = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
            uiDropRun.Begin(DeterministicRandom.Shared);
            uiDropRun.Execute("burn-party", DeterministicRandom.Shared);
            uiDropRun.Execute("unequip 1 pitch_torch", DeterministicRandom.Shared);
            uiDropRun.Execute("wait 5s", DeterministicRandom.Shared); // builds index at pack key
            uiDropRun.Execute("ui-drop item exp-rules:pitch_torch world_ground ground 1 - 2 3", DeterministicRandom.Shared);
            Assert.Single(uiDropRun.State.Features.FloorItems);
            Assert.Contains(uiDropRun.State.Features.FloorItems[0].Copy.Conditions, c => c.Condition.QualifiedId == "exp-rules:lit");

            string savedUiDrop = SaveFile.ToJson(uiDropRun.State, set);
            List<RustyTales.Kernel.Modules.ModuleDiagnostic> uiDropProblems = [];
            CampaignState? loadedUiDrop = SaveFile.Read(Encoding.UTF8.GetBytes(savedUiDrop), "ui-drop.json", set, uiDropProblems);
            Assert.NotNull(loadedUiDrop);
            Assert.Empty(uiDropProblems);
            CampaignRunner resumedUiDrop = new(rules, loadedUiDrop!);

            uiDropRun.Execute("wait 16s", DeterministicRandom.Shared);
            resumedUiDrop.Execute("wait 16s", DeterministicRandom.Shared);
            Assert.Empty(uiDropRun.State.Features.FloorItems[0].Copy.Conditions);
            Assert.Empty(resumedUiDrop.State.Features.FloorItems[0].Copy.Conditions);
        }

        // 7) R11996-7 reversed slot order: when slot_1 (left_hand) is covered and slot_2 (belt_pouch) is exposed, ONLY belt_pouch catches fire!
        using TempModules scratchRev = new();
        WriteExposureFixture(scratchRev);
        scratchRev.Manifest("rev-rules", """
            {
              "format": 1,
              "id": "rev-rules",
              "kind": "extension",
              "version": "0.1.0",
              "title": "Reversed Slot Rules",
              "requires": [{ "id": "exp-rules", "version": "^0.1.0" }],
              "provenance": "Test."
            }
            """);
        scratchRev.Write(Path.Combine("rev-rules", "rev.json"), """
            [
              { "type": "slot", "id": "covered_hand", "name": "Covered Hand", "kinds": ["wand"], "count": 1 },
              { "type": "slot", "id": "exposed_belt", "name": "Exposed Belt", "kinds": ["wand"], "count": 1, "exposed": true },
              { "type": "item", "id": "tinder_wand", "name": "Tinder Wand", "kind": "wand", "tags": ["torch_fuel"], "weight": 1, "cost": 1, "currency": "exp-rules:gold" }
            ]
            """);
        scratchRev.Manifest("rev-camp", """
            {
              "format": 1,
              "id": "rev-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Reversed Slot Camp",
              "requires": [
                { "id": "exp-rules", "version": "^0.1.0" },
                { "id": "rev-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/rev.ts"] }
            }
            """);
        scratchRev.Write(Path.Combine("rev-camp", "world.json"), """
            [
              {
                "type": "area",
                "id": "room",
                "name": "Room",
                "clock": { "mode": "real_time" },
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Delver",
                  "levels": [{ "class": "exp-rules:delver", "gain": 20 }],
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "equipment": ["rev-rules:tinder_wand", "rev-rules:tinder_wand"],
                  "pack": []
                }
              },
              {
                "type": "campaign",
                "id": "rev",
                "name": "Reversed",
                "start": { "area": "room", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);
        scratchRev.Write(Path.Combine("rev-camp", "scripts", "rev.ts"), """
            command("burn-party", () => {
              op({ op: "deliver_stimulus", stimulus: "exp-rules:fire", target: `character:${party().members[0]!.id}`, amount: 2 });
            });
            command("probe-wands", () => {
              const p = party().members[0];
              if (!p) return;
              const wands = p.belongings.equipment.filter(i => i.local_id === "tinder_wand");
              const res = wands.map(w => w.slot + ":" + systemic_conditions(w.place).map(c => c.id).join(",")).join("|");
              say("wands=" + res);
            }, { costs_time: false });
            """);
        Validate(scratchRev.Root, Path.Combine(scratchRev.Root, "exp-rules"), Path.Combine(scratchRev.Root, "rev-rules"));
        using (StringWriter valRev = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", Path.Combine(scratchRev.Root, "rev-camp"), "--json"], valRev, scratchRev.Root, TalesDomains.Default) == TalesCli.Ok, valRev.ToString());
        }

        ModuleSet revSet = ModuleLoader.Load(Path.Combine(scratchRev.Root, "rev-camp"), [scratchRev.Root], domains: TalesDomains.Default);
        Assert.True(revSet.IsValid, string.Join(Environment.NewLine, revSet.Diagnostics));
        CampaignRunner revRunner = new(revSet.Rules!, CampaignRunner.NewState(revSet.Rules!, revSet.Rules!.OfType(DefinitionTypes.Campaign).Single(), CampaignRunner.StartingParty(revSet.Rules!, revSet.Rules!.OfType(DefinitionTypes.Campaign).Single())!, seed: 1));
        revRunner.Begin(DeterministicRandom.Shared);
        revRunner.Execute("burn-party", DeterministicRandom.Shared);
        string revProbe = string.Join("\n", revRunner.Execute("probe-wands", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("wands=covered_hand:|exposed_belt:exp-rules:lit", revProbe, StringComparison.Ordinal);
    }

    private static void SeedFourNestedPouchesInChest(CampaignRunner runner, RuleSet rules)
    {
        Definition scroll = rules.Find(DefinitionTypes.Item, "exp-rules:dry_scroll", out _)!;
        Definition openPouch = rules.Find(DefinitionTypes.Item, "exp-rules:open_pouch", out _)!;
        Definition sealedPouch = rules.Find(DefinitionTypes.Item, "exp-rules:sealed_pouch", out _)!;
        Definition ventedCase = rules.Find(DefinitionTypes.Item, "exp-rules:vented_case", out _)!;
        Definition wardedPouch = rules.Find(DefinitionTypes.Item, "exp-rules:warded_pouch", out _)!;

        string chestKey = "exp-camp:room@chest";
        WorldObjectState chestState = runner.State.Features.ObjectStates.TryGetValue(chestKey, out WorldObjectState? existing)
            ? existing
            : runner.State.Features.ObjectStates[chestKey] = new WorldObjectState();
        chestState.Contents =
        [
            ItemCopy.Default(openPouch).WithContents([ItemCopy.Default(scroll)]),
            ItemCopy.Default(sealedPouch).WithContents([ItemCopy.Default(scroll)]),
            ItemCopy.Default(ventedCase).WithContents([ItemCopy.Default(scroll)]),
            ItemCopy.Default(wardedPouch).WithContents([ItemCopy.Default(scroll)]),
        ];
        runner.State.Domains.Find(RustyTales.Core.Domains.Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();
    }

    private static void Validate(string root, string rulesDir, string campDir)
    {
        using (StringWriter valRules = new())
        {
            int rc = TalesCli.Run(["module", "validate", rulesDir, "--json"], valRules, root, TalesDomains.Default);
            Assert.True(rc == TalesCli.Ok, valRules.ToString());
        }

        using (StringWriter valCamp = new())
        {
            int cc = TalesCli.Run(["module", "validate", campDir, "--json"], valCamp, root, TalesDomains.Default);
            Assert.True(cc == TalesCli.Ok, valCamp.ToString());
        }
    }

    private static void WriteExposureFixture(TempModules scratch, bool includeTransmitHook = false)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        string rulesScriptsProp = includeTransmitHook ? """, "scripts": { "files": ["scripts/transmit.ts"] }""" : "";
        scratch.Manifest("exp-rules", $$"""
            {
              "format": 1,
              "id": "exp-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Exposure Rules",
              "requires": [],
              "provenance": "Test."{{rulesScriptsProp}}
            }
            """);

        scratch.Write(Path.Combine("exp-rules", "rules.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "item_state", "id": "moisture", "value_type": "number", "initial": "0" },
              { "type": "slot", "id": "light", "name": "Light Hand", "kinds": ["light"], "count": 1, "exposed": true },
              { "type": "slot", "id": "cloak", "name": "Cloak", "kinds": ["cloak"], "count": 1 },
              { "type": "slot", "id": "ring", "name": "Ring", "kinds": ["ring"], "count": 1 },
              { "type": "class", "id": "delver", "name": "Delver", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "stimulus", "id": "fire", "name": "Fire", "default_track": "hp" },
              { "type": "stimulus", "id": "smoke", "name": "Smoke", "default_track": "hp" },
              {
                "type": "condition",
                "id": "burning",
                "name": "Burning",
                "slot": "combustion",
                "after_ms": 60000,
                "every_ms": 3000,
                "emit": [{ "stimulus": "fire", "amount": 2, "to": "adjacent" }]
              },
              {
                "type": "condition",
                "id": "heating_contents",
                "name": "Heating Contents",
                "after_ms": 60000,
                "every_ms": 3000,
                "emit": [{ "stimulus": "fire", "amount": 2, "to": "contents" }]
              },
              {
                "type": "condition",
                "id": "lit",
                "name": "Lit",
                "slot": "combustion",
                "after_ms": 20000
              },
              {
                "type": "condition",
                "id": "masked",
                "name": "Masked",
                "after_ms": 60000
              },
              {
                "type": "condition",
                "id": "soaked_tile",
                "name": "Soaked Tile",
                "after_ms": 60000,
                "modifiers": [{ "damage_type": "fire", "multiplier": "0.5" }]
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
                "id": "paper_mat",
                "name": "Paper",
                "tag": "paper",
                "catches": [{ "on": "fire", "at_least": 1, "becomes": "burning" }]
              },
              {
                "type": "material",
                "id": "torch_fuel_mat",
                "name": "Torch Fuel",
                "tag": "torch_fuel",
                "catches": [{ "on": "fire", "at_least": 1, "becomes": "lit" }]
              },
              {
                "type": "material",
                "id": "damp_floor_mat",
                "name": "Damp Floor",
                "tag": "damp_floor",
                "modifiers": [{ "damage_type": "fire", "multiplier": "0.5" }],
                "catches": []
              },
              {
                "type": "material",
                "id": "smoke_filter_mat",
                "name": "Smoke Filter",
                "tag": "smoke_filter",
                "catches": [{ "on": "smoke", "at_least": 1, "becomes": "masked" }]
              },
              {
                "type": "interaction",
                "id": "light_flammable",
                "verb": "light",
                "label": "Light",
                "target": { "tags": ["wood"] },
                "operations": [{ "op": "deliver_stimulus", "stimulus": "fire", "amount": 2 }]
              },
              {
                "type": "item",
                "id": "pitch_torch",
                "name": "Pitch Torch",
                "kind": "light",
                "cost": 2,
                "currency": "gold",
                "weight": 1,
                "tags": ["torch_fuel"]
              },
              {
                "type": "item",
                "id": "fire_ward_ring",
                "name": "Fire Ward Ring",
                "kind": "ring",
                "cost": 10,
                "currency": "gold",
                "weight": 0,
                "modifiers": [{ "damage_type": "fire", "multiplier": "0" }]
              },
              {
                "type": "item",
                "id": "damp_cloak",
                "name": "Damp Cloak",
                "kind": "cloak",
                "cost": 5,
                "currency": "gold",
                "weight": 2,
                "wearer_tags": ["smoke_filter"],
                "state": { "moisture": "2" },
                "modifiers": [{ "damage_type": "smoke", "value": "-item.state.moisture" }]
              },
              {
                "type": "item",
                "id": "dry_scroll",
                "name": "Dry Scroll",
                "kind": "gear",
                "cost": 1,
                "currency": "gold",
                "weight": 0,
                "tags": ["paper"]
              },
              {
                "type": "item",
                "id": "open_pouch",
                "name": "Open Pouch",
                "kind": "gear",
                "cost": 1,
                "currency": "gold",
                "weight": 1,
                "container": { "spaces": 2 }
              },
              {
                "type": "item",
                "id": "sealed_pouch",
                "name": "Sealed Pouch",
                "kind": "gear",
                "cost": 2,
                "currency": "gold",
                "weight": 1,
                "container": { "spaces": 2, "sealed": true }
              },
              {
                "type": "item",
                "id": "vented_case",
                "name": "Vented Case",
                "kind": "gear",
                "cost": 2,
                "currency": "gold",
                "weight": 1,
                "container": { "spaces": 2, "sealed": true, "transmits": ["fire"] }
              },
              {
                "type": "item",
                "id": "warded_pouch",
                "name": "Warded Pouch",
                "kind": "gear",
                "cost": 2,
                "currency": "gold",
                "weight": 1,
                "container": { "spaces": 2, "blocks_stimuli": ["fire"] }
              }
            ]
            """);

        if (includeTransmitHook)
        {
            scratch.Write(Path.Combine("exp-rules", "scripts", "transmit.ts"), """
                hook("systemic.transmit", (q) => {
                  if (q.direction !== "contents") return null;
                  if (q.boundary_place === "objitem:exp-camp:room@chest:0") return false;
                  if (q.boundary_place === "objitem:exp-camp:room@chest:1") return true;
                  return null;
                });
                """);
        }

        scratch.Manifest("exp-camp", """
            {
              "format": 1,
              "id": "exp-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Exposure Camp",
              "requires": [
                { "id": "exp-rules", "version": ">=0.1.0" },
                { "id": "tiny-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/probes.ts"] }
            }
            """);

        scratch.Write(Path.Combine("exp-camp", "world.json"), """
            [
              {
                "type": "area",
                "id": "room",
                "name": "Test Room",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+--+--+",
                  "|              |",
                  "+  +  +  +  +  +",
                  "|              |",
                  "+  +  +  +  +  +",
                  "|              |",
                  "+  +  +  +  +  +",
                  "|              |",
                  "+--+--+--+--+--+"
                ],
                "objects": [
                  { "id": "crate", "name": "Dry Crate", "kind": "prop", "at": [3, 3], "tags": ["wood"] },
                  { "id": "chest", "name": "Iron Chest", "kind": "container", "at": [1, 3], "container": { "spaces": 6 } }
                ],
                "entries": { "start": { "at": [2, 3], "facing": "east" } }
              },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Delver",
                  "levels": [{ "class": "exp-rules:delver", "gain": 20 }],
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "equipment": ["exp-rules:pitch_torch", "exp-rules:damp_cloak"],
                  "pack": ["exp-rules:pitch_torch", "exp-rules:fire_ward_ring"]
                }
              },
              {
                "type": "campaign",
                "id": "exp",
                "name": "Exposure Test",
                "start": { "area": "room", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);

        scratch.Write(Path.Combine("exp-camp", "scripts", "probes.ts"), """
            on("stimulus.delivered", (e) => {
              if (e.stimulus === "exp-rules:smoke" && e.target_place === `character:${party().members[0]!.id}`) {
                say("smoke_evt=" + e.raw_amount + "->" + e.effective_amount);
              }
              if (e.stimulus === "exp-rules:fire" && e.target_place === "tile:exp-camp:room@2,3") {
                say("tile_evt=" + e.raw_amount + "->" + e.effective_amount);
              }
            });

            command("soak-tile", () => {
              op({ op: "apply_systemic_condition", condition: "exp-rules:soaked_tile", target: "tile:exp-camp:room@2,3" });
            });

            command("smoke-party", () => {
              op({ op: "deliver_stimulus", stimulus: "exp-rules:smoke", target: `character:${party().members[0]!.id}`, amount: 4 });
            });

            command("clear-masked", () => {
              op({ op: "remove_systemic_condition", condition: "exp-rules:masked", target: `character:${party().members[0]!.id}` });
            });

            command("heat-chest", () => {
              op({ op: "apply_systemic_condition", condition: "exp-rules:heating_contents", target: "object:exp-camp:room@chest" });
            });

            command("probe-torches", () => {
              const p = party().members[0];
              if (!p) return;
              const worn = p.belongings.equipment.find(i => i.local_id === "pitch_torch");
              const pack = slice("pack").items.find(i => i.local_id === "pitch_torch") ?? p.belongings.pack.find(i => i.local_id === "pitch_torch");
              const wc = worn ? systemic_conditions(worn.place).map(c => c.id).join(",") : "missing";
              const pc = pack ? systemic_conditions(pack.place).map(c => c.id).join(",") : "missing";
              say("worn=" + wc + "|pack=" + pc + "|");
            }, { costs_time: false });

            command("probe-all-pack-torches", () => {
              const p = party().members[0];
              const packItems = (slice("pack").items.length > 0 ? slice("pack").items : (p ? p.belongings.pack : [])).filter(i => i.local_id === "pitch_torch");
              let litCount = 0;
              for (const item of packItems) {
                if (systemic_conditions(item.place).some(c => c.id === "exp-rules:lit")) litCount++;
              }
              say("torches=" + packItems.length + "|lit_count=" + litCount);
            }, { costs_time: false });

            command("probe-chest-scrolls", () => {
              const s0 = systemic_conditions("objitem:exp-camp:room@chest:0/0").map(c => c.id).join(",");
              const s1 = systemic_conditions("objitem:exp-camp:room@chest:1/0").map(c => c.id).join(",");
              const s2 = systemic_conditions("objitem:exp-camp:room@chest:2/0").map(c => c.id).join(",");
              const s3 = systemic_conditions("objitem:exp-camp:room@chest:3/0").map(c => c.id).join(",");
              say("s0=" + s0 + "|s1=" + s1 + "|s2=" + s2 + "|s3=" + s3 + "|");
            }, { costs_time: false });
            """);
    }
}
