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
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;

namespace RustyTales.Tests;

/// <summary>
/// Verification for #11998 (Carry stateful item copies through world drops, tactical corpses, and recovery):
/// - Dropping a specific worn/equipped copy by exact place in a continuous 3D area preserves item_state,
///   charges, owner, active conditions, and timers while leaving an identical sibling copy untouched.
/// - DroppedPickup and TacticalCorpse persist full ItemCopy (including nested contents and conditions)
///   across save/load, keep ticking through StimulusEngine.RebuildIndex, support legacy string-ID saves,
///   and refuse cleanly on a full pack without losing or resetting the original copy.
/// - Non-combat vault transfer preserves the same copy fidelity and clock continuity across save/reload.
/// </summary>
public sealed class StatefulDropsAndCorpseRecoveryTests
{
    [Fact]
    public void Continuous3D_DropWornCopy_DroppedPickup_TacticalCorpse_SaveReload_FullPackRefusal_AndLegacySaveCompat()
    {
        using TempModules scratch = new();
        WriteFixture(scratch);
        string rulesDir = Path.Combine(scratch.Root, "sd-rules");
        string campDir = Path.Combine(scratch.Root, "sd-camp");
        Validate(scratch.Root, rulesDir, campDir);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 11))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            runner.Begin(DeterministicRandom.Shared);

            // 1. Mutate the WORN pitch_torch (fuel=42, charges=3, owner="hero", lit 20s) while leaving the PACK copy at defaults (fuel=100, charges=5, unlit).
            Character hero = runner.State.Party[0];
            Definition litCond = rules.Find(DefinitionTypes.Condition, "sd-rules:lit", out _)!;
            ItemCopy wornTorch = hero.Equipment.CopyAt(0)
                .With("fuel", Value.Of(42m))
                .WithCharges(3)
                .WithOwner("hero");
            ConditionSet wornConds = new();
            wornConds.Apply(litCond, ConditionExpiry.GameMs(20_000));
            hero.Equipment.SetCopy(0, wornTorch.WithConditions(wornConds));
            runner.State.Domains.Find(SystemicDomain.Section)?.ClockIndex.MarkDirty();

            // Drop the exact worn copy by its canonical place in continuous 3D!
            IReadOnlyList<PlayFact> dropFacts = runner.Execute($"drop worn:{hero.Id}:light:0", DeterministicRandom.Shared);
            Assert.DoesNotContain(dropFacts, f => f is RefusedFact);
            Assert.Empty(hero.Equipment.Copies);
            Assert.Single(runner.State.Features.FloorItems);

            // Second identical definition in pack MUST stay untouched!
            ItemCopy packSibling = hero.Pack.CopyAt(0)!;
            Assert.Equal(100m, packSibling.State["fuel"].Number);
            Assert.Equal(5, packSibling.Charges);
            Assert.Empty(packSibling.Conditions);

            // Find the dropped floor copy's place via world.nearby and save/reload mid-burn!
            FloorItem droppedFloor = runner.State.Features.FloorItems[0];
            string floorPlace = EntityPlace.FloorItem(droppedFloor.Area.QualifiedId, droppedFloor.X, droppedFloor.Y, 0).Key;

            string savedFloorJson = SaveFile.ToJson(runner.State, set);
            List<ModuleDiagnostic> floorProblems = [];
            CampaignState? reloadedFloorState = SaveFile.Read(Encoding.UTF8.GetBytes(savedFloorJson), "floor.json", set, floorProblems);
            Assert.NotNull(reloadedFloorState);
            Assert.Empty(floorProblems);

            CampaignRunner resumedFloor = new(rules, reloadedFloorState!)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };

            // Advance 10s (still lit, ticking on floor!), retrieve by exact place, verify exact state + expiry at 22s!
            resumedFloor.Execute("wait 10s", DeterministicRandom.Shared);
            Assert.Contains(resumedFloor.State.Features.FloorItems[0].Copy.Conditions, c => c.Condition.QualifiedId == "sd-rules:lit");

            IReadOnlyList<PlayFact> takeFloorFacts = resumedFloor.Execute($"take {floorPlace}", DeterministicRandom.Shared);
            Assert.DoesNotContain(takeFloorFacts, f => f is RefusedFact);
            Assert.Empty(resumedFloor.State.Features.FloorItems);

            ItemCopy recoveredTorch = resumedFloor.State.Party[0].Pack.Copies.Single(c => c.State["fuel"].Number == 42m);
            Assert.Equal(3, recoveredTorch.Charges);
            Assert.Equal("hero", recoveredTorch.Owner);
            Assert.Contains(recoveredTorch.Conditions, c => c.Condition.QualifiedId == "sd-rules:lit");

            resumedFloor.Execute("wait 12s", DeterministicRandom.Shared); // total 22s > 20s -> expires!
            ItemCopy expiredTorch = resumedFloor.State.Party[0].Pack.Copies.Single(c => c.State["fuel"].Number == 42m);
            Assert.Empty(expiredTorch.Conditions);

            // 2. DroppedPickup carrying a stateful satchel with nested burning torch + scroll,
            //    full-pack refusal leaving original recoverable, and save/reload clock continuity!
            CampaignRunner pickupRun = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 12))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            pickupRun.Begin(DeterministicRandom.Shared);

            Definition satchelDef = rules.Find(DefinitionTypes.Item, "sd-rules:satchel", out _)!;
            Definition torchDef = rules.Find(DefinitionTypes.Item, "sd-rules:pitch_torch", out _)!;
            Definition scrollDef = rules.Find(DefinitionTypes.Item, "sd-rules:dry_scroll", out _)!;

            ConditionSet nestedLit = new();
            nestedLit.Apply(litCond, ConditionExpiry.GameMs(20_000));
            ItemCopy nestedTorch = ItemCopy.Default(torchDef).With("fuel", Value.Of(17m)).WithCharges(2).WithConditions(nestedLit);
            ItemCopy satchelCopy = ItemCopy.Default(satchelDef)
                .WithOwner("guild")
                .WithContents([nestedTorch, ItemCopy.Default(scrollDef)]);

            WorldInteractionState wiState = WorldInteractionDomain.StateOf(pickupRun.State.Domains);
            wiState.DroppedPickups.Add(new DroppedPickup("drop_satchel", "sd-camp:hall", 3.2, 3.0, 0.0, satchelCopy, owner: "guild"));
            pickupRun.State.Domains.Find(SystemicDomain.Section)?.ClockIndex.MarkDirty();

            // Save right after spawning the burning dropped pickup.
            string savedPickupJson = SaveFile.ToJson(pickupRun.State, set);

            // R11998-4: Separate post-reload branch proving the nested burning condition expires IN PLACE
            // while still in the ground DroppedPickup (proving WorldInteractionTargetProvider.EnumerateAllPlaces
            // feeds StimulusEngine.RebuildIndex without needing pack recovery first).
            List<ModuleDiagnostic> pickupExpiryProblems = [];
            CampaignState? pickupInPlaceState = SaveFile.Read(Encoding.UTF8.GetBytes(savedPickupJson), "pickup-inplace.json", set, pickupExpiryProblems);
            Assert.NotNull(pickupInPlaceState);
            Assert.Empty(pickupExpiryProblems);
            CampaignRunner pickupInPlace = new(rules, pickupInPlaceState!)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            pickupInPlace.Execute("wait 22s", DeterministicRandom.Shared);
            Assert.Empty(WorldInteractionDomain.StateOf(pickupInPlace.State.Domains).DroppedPickups[0].Copy.Contents[0]!.Conditions);

            // R11998-3: Canonical place take enforces exact configured manual reach (4.0u, no +0.5u extension).
            // Place pickup at x=6.6 (4.25u from eye at x=2.0 with radius 0.35 -> 4.0u < 4.25u < 4.5u).
            {
                ContinuousPoseState pPose = ContinuousWorldDomain.StateOf(pickupInPlace.State.Domains);
                (pPose.X, pPose.Y, pPose.Z) = (2.0, 3.0, 0.0);
                WorldInteractionState wiReach = WorldInteractionDomain.StateOf(pickupInPlace.State.Domains);
                wiReach.DroppedPickups.Add(new DroppedPickup("far_scroll", "sd-camp:hall", 6.6, 3.0, 1.5, ItemCopy.Default(scrollDef), collectRadius: 5.0));
                IReadOnlyList<PlayFact> farTake = pickupInPlace.Execute("take pickup:sd-camp:hall@far_scroll", DeterministicRandom.Shared);
                Assert.Contains(farTake, f => f is RefusedFact);
                Assert.Contains(wiReach.DroppedPickups, p => p.Id == "far_scroll");

                // Same exact reach rule for floor items at 4.25u from eye!
                pickupInPlace.State.FloorItems.Add(new FloorItem
                {
                    Area = pickupInPlace.State.Area,
                    X = 6,
                    Y = 3,
                    WorldX = 6.6,
                    WorldY = 3.0,
                    WorldZ = 1.5,
                    Copy = ItemCopy.Default(scrollDef),
                    Count = 1,
                });
                IReadOnlyList<PlayFact> farFloorTake = pickupInPlace.Execute("take floor:sd-camp:hall@6,3:0", DeterministicRandom.Shared);
                Assert.Contains(farFloorTake, f => f is RefusedFact);
                Assert.Single(pickupInPlace.State.FloorItems);
            }

            // R11998-2: Multi-slot 2x1 item occupying A1+B1 in a 2-column, 2-space pack leaves B1's anchor covered;
            // recovery via exact take, manual `use`, and corpse `loot` MUST refuse and keep the source copy intact!
            {
                Definition polearmDef = rules.Find(DefinitionTypes.Item, "sd-rules:polearm", out _)!;
                Pack heroPack = pickupInPlace.State.Party[0].Pack;
                heroPack.Clear();
                heroPack.Put(0, ItemCopy.Default(polearmDef)); // 2x1 covers A1 (0) and B1 (1)!
                IReadOnlyList<PlayFact> overlapTake = pickupInPlace.Execute("take pickup:sd-camp:hall@drop_satchel", DeterministicRandom.Shared);
                Assert.Contains(overlapTake, f => f is RefusedFact);
                Assert.Single(heroPack.Copies);
                Assert.Null(heroPack.CopyAt(1));
                Assert.Contains(WorldInteractionDomain.StateOf(pickupInPlace.State.Domains).DroppedPickups, p => p.Id == "drop_satchel");

                // Free the 2x1 item -> now the source copy is still intact and recovers cleanly!
                heroPack.RemoveAt(0);
                IReadOnlyList<PlayFact> okAfterClear = pickupInPlace.Execute("take pickup:sd-camp:hall@drop_satchel", DeterministicRandom.Shared);
                Assert.DoesNotContain(okAfterClear, f => f is RefusedFact);
                Assert.Contains(heroPack.Copies, c => c.Item.Id == "satchel");
            }

            // Reload from the saved burning pickup snapshot for the recovery proof.
            List<ModuleDiagnostic> pickupProblems = [];
            CampaignState? loadedPickupState = SaveFile.Read(Encoding.UTF8.GetBytes(savedPickupJson), "pickup.json", set, pickupProblems);
            Assert.NotNull(loadedPickupState);
            Assert.Empty(pickupProblems);

            CampaignRunner resumedPickup = new(rules, loadedPickupState!)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };

            // Verify world.nearby exposes pickup place and nested place resolves through shared provider!
            string nearbyPickup = string.Join("\n", resumedPickup.Execute("probe-pickups", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("pickup:sd-camp:hall@drop_satchel", nearbyPickup, StringComparison.Ordinal);
            Assert.Contains("nested=sd-rules:lit", nearbyPickup, StringComparison.Ordinal);

            // Fill pack completely (pack spaces = 2; slot 0 already has sibling torch, fill slot 1 with scroll).
            resumedPickup.State.Party[0].Pack.Add(ItemCopy.Default(scrollDef));
            IReadOnlyList<PlayFact> fullRefusal = resumedPickup.Execute("take pickup:sd-camp:hall@drop_satchel", DeterministicRandom.Shared);
            Assert.Contains(fullRefusal, f => f is RefusedFact);
            Assert.Single(WorldInteractionDomain.StateOf(resumedPickup.State.Domains).DroppedPickups);

            // Advance 10s while still on ground (nested torch still lit), then free slot and recover by exact place!
            resumedPickup.Execute("wait 10s", DeterministicRandom.Shared);
            Assert.Contains(
                WorldInteractionDomain.StateOf(resumedPickup.State.Domains).DroppedPickups[0].Copy.Contents[0]!.Conditions,
                c => c.Condition.QualifiedId == "sd-rules:lit");

            resumedPickup.State.Party[0].Pack.RemoveAt(1);
            IReadOnlyList<PlayFact> takePickup = resumedPickup.Execute("take pickup:sd-camp:hall@drop_satchel", DeterministicRandom.Shared);
            Assert.DoesNotContain(takePickup, f => f is RefusedFact);
            Assert.Empty(WorldInteractionDomain.StateOf(resumedPickup.State.Domains).DroppedPickups);

            ItemCopy recoveredSatchel = resumedPickup.State.Party[0].Pack.Copies.Single(c => c.Item.Id == "satchel");
            Assert.Equal("guild", recoveredSatchel.Owner);
            Assert.Equal(2, recoveredSatchel.Contents.Count);
            Assert.Equal(17m, recoveredSatchel.Contents[0]!.State["fuel"].Number);
            Assert.Equal(2, recoveredSatchel.Contents[0]!.Charges);
            Assert.Contains(recoveredSatchel.Contents[0]!.Conditions, c => c.Condition.QualifiedId == "sd-rules:lit");

            // After 12s more (22s total > 20s), nested torch expires on schedule!
            resumedPickup.Execute("wait 12s", DeterministicRandom.Shared);
            ItemCopy satchelAfterExpiry = resumedPickup.State.Party[0].Pack.Copies.Single(c => c.Item.Id == "satchel");
            Assert.Empty(satchelAfterExpiry.Contents[0]!.Conditions);

            // 3. TacticalCorpse carrying stateful satchel + nested burning torch + second item across save/reload + full-pack refusal!
            CampaignRunner corpseRun = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 13))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            corpseRun.Begin(DeterministicRandom.Shared);

            ConditionSet corpseLit = new();
            corpseLit.Apply(litCond, ConditionExpiry.GameMs(20_000));
            ItemCopy corpseNestedTorch = ItemCopy.Default(torchDef).With("fuel", Value.Of(37m)).WithCharges(4).WithConditions(corpseLit);
            ItemCopy corpseSatchel = ItemCopy.Default(satchelDef).WithOwner("chief").WithContents([corpseNestedTorch]);

            TacticalCorpse corpse = new()
            {
                Id = "corpse_1",
                Area = "sd-camp:hall",
                SourceBodyId = "goblin_chief",
                Name = "Goblin Chief",
                X = 2.6,
                Y = 3.0,
                Z = 0.0,
                ExpiresAtMs = 120_000,
            };
            corpse.Items.Add(corpseSatchel);
            corpse.Items.Add(ItemCopy.Default(scrollDef));
            TacticsDomain.StateOf(corpseRun.State.Domains).Corpses.Add(corpse);
            corpseRun.State.Domains.Find(SystemicDomain.Section)?.ClockIndex.MarkDirty();

            string savedCorpseJson = SaveFile.ToJson(corpseRun.State, set);
            // R11998-4: Separate post-reload branch proving the nested burning condition expires IN PLACE
            // while still inside the TacticalCorpse (proving TacticsTargetProvider.EnumerateAllPlaces
            // feeds StimulusEngine.RebuildIndex without needing pack recovery first).
            List<ModuleDiagnostic> corpseExpiryProblems = [];
            CampaignState? corpseInPlaceState = SaveFile.Read(Encoding.UTF8.GetBytes(savedCorpseJson), "corpse-inplace.json", set, corpseExpiryProblems);
            Assert.NotNull(corpseInPlaceState);
            Assert.Empty(corpseExpiryProblems);
            CampaignRunner corpseInPlace = new(rules, corpseInPlaceState!)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            corpseInPlace.Execute("wait 22s", DeterministicRandom.Shared);
            Assert.Empty(TacticsDomain.StateOf(corpseInPlace.State.Domains).Corpses[0].Items[0].Contents[0]!.Conditions);

            // R11998-2: Multi-slot 2x1 item occupying A1+B1 in a 2-column, 2-space pack refuses corpse loot & exact corpseitem take
            // without overlapping B1 or deleting the corpse items!
            {
                Definition polearmDef = rules.Find(DefinitionTypes.Item, "sd-rules:polearm", out _)!;
                Pack cPack = corpseInPlace.State.Party[0].Pack;
                cPack.Clear();
                cPack.Put(0, ItemCopy.Default(polearmDef));
                Assert.Contains(corpseInPlace.Execute("loot corpse:sd-camp:hall@corpse_1", DeterministicRandom.Shared), f => f is RefusedFact);
                Assert.Contains(corpseInPlace.Execute("take corpseitem:sd-camp:hall@corpse_1:0", DeterministicRandom.Shared), f => f is RefusedFact);
                Assert.Single(cPack.Copies);
                Assert.Null(cPack.CopyAt(1));
                Assert.Equal(2, TacticsDomain.StateOf(corpseInPlace.State.Domains).Corpses[0].Items.Count);
            }

            List<ModuleDiagnostic> corpseProblems = [];
            CampaignState? loadedCorpseState = SaveFile.Read(Encoding.UTF8.GetBytes(savedCorpseJson), "corpse.json", set, corpseProblems);
            Assert.NotNull(loadedCorpseState);
            Assert.Empty(corpseProblems);

            CampaignRunner resumedCorpse = new(rules, loadedCorpseState!)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };

            string corpseProbe = string.Join("\n", resumedCorpse.Execute("probe-corpses", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("corpse:sd-camp:hall@corpse_1", corpseProbe, StringComparison.Ordinal);
            Assert.Contains("corpseitem:sd-camp:hall@corpse_1:0", corpseProbe, StringComparison.Ordinal);
            Assert.Contains("corpse_nested=sd-rules:lit", corpseProbe, StringComparison.Ordinal);

            // Fill pack (slot 0 = torch, slot 1 = scroll) -> looting corpse MUST refuse and keep all items intact!
            resumedCorpse.State.Party[0].Pack.Add(ItemCopy.Default(scrollDef));
            IReadOnlyList<PlayFact> fullLoot = resumedCorpse.Execute("loot corpse:sd-camp:hall@corpse_1", DeterministicRandom.Shared);
            Assert.Contains(fullLoot, f => f is RefusedFact);
            TacticalCorpse stillThere = Assert.Single(TacticsDomain.StateOf(resumedCorpse.State.Domains).Corpses);
            Assert.Equal(2, stillThere.Items.Count);

            // Advance 10s -> still burning inside corpse; free 1 slot and take just corpseitem:0 -> leaves scroll in corpse!
            resumedCorpse.Execute("wait 10s", DeterministicRandom.Shared);
            Assert.Contains(stillThere.Items[0].Contents[0]!.Conditions, c => c.Condition.QualifiedId == "sd-rules:lit");

            resumedCorpse.State.Party[0].Pack.RemoveAt(1);
            IReadOnlyList<PlayFact> takeCorpseItem = resumedCorpse.Execute("take corpseitem:sd-camp:hall@corpse_1:0", DeterministicRandom.Shared);
            Assert.DoesNotContain(takeCorpseItem, f => f is RefusedFact);
            Assert.Single(TacticsDomain.StateOf(resumedCorpse.State.Domains).Corpses);
            Assert.Single(TacticsDomain.StateOf(resumedCorpse.State.Domains).Corpses[0].Items);

            ItemCopy fromCorpseSatchel = resumedCorpse.State.Party[0].Pack.Copies.Single(c => c.Item.Id == "satchel");
            Assert.Equal("chief", fromCorpseSatchel.Owner);
            Assert.Equal(37m, fromCorpseSatchel.Contents[0]!.State["fuel"].Number);
            Assert.Equal(4, fromCorpseSatchel.Contents[0]!.Charges);
            Assert.Contains(fromCorpseSatchel.Contents[0]!.Conditions, c => c.Condition.QualifiedId == "sd-rules:lit");

            // Advance 12s -> nested torch recovered from corpse expires on time!
            resumedCorpse.Execute("wait 12s", DeterministicRandom.Shared);
            Assert.Empty(resumedCorpse.State.Party[0].Pack.Copies.Single(c => c.Item.Id == "satchel").Contents[0]!.Conditions);

            // 4. Legacy string-ID save compatibility for BOTH dropped_pickups[].item AND corpses[].items[]:
            JsonNode legacyRoot = JsonNode.Parse(savedCorpseJson)!;
            JsonObject sections = legacyRoot["sections"]!.AsObject();
            sections["world_interaction"] = new JsonObject
            {
                ["version"] = 1,
                ["state"] = new JsonObject
                {
                    ["dropped_pickups"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["id"] = "legacy_drop",
                            ["area"] = "sd-camp:hall",
                            ["x"] = 2.5,
                            ["y"] = 3.0,
                            ["z"] = 0.0,
                            ["item"] = "sd-rules:dry_scroll",
                            ["name"] = "Dry Scroll",
                            ["radius"] = 1.2,
                        },
                    },
                },
            };
            JsonArray legacyCorpseItems = sections["tactics"]!["state"]!["corpses"]![0]!["items"]!.AsArray();
            legacyCorpseItems.Clear();
            legacyCorpseItems.Add("sd-rules:dry_scroll");

            List<ModuleDiagnostic> legacyProblems = [];
            CampaignState? legacyLoaded = SaveFile.Read(Encoding.UTF8.GetBytes(legacyRoot.ToJsonString()), "legacy.json", set, legacyProblems);
            Assert.NotNull(legacyLoaded);
            Assert.Empty(legacyProblems);
            Assert.Equal("sd-rules:dry_scroll", Assert.Single(WorldInteractionDomain.StateOf(legacyLoaded!.Domains).DroppedPickups).ItemId);
            Assert.Equal("sd-rules:dry_scroll", Assert.Single(TacticsDomain.StateOf(legacyLoaded.Domains).Corpses[0].Items).Item.QualifiedId);
        });
    }

    [Fact]
    public void NonCombatTransfer_VaultDepositSaveReloadAndWithdraw_PreservesStatefulNestedCopyAndClock()
    {
        using TempModules scratch = new();
        WriteFixture(scratch);
        Validate(scratch.Root, Path.Combine(scratch.Root, "sd-rules"), Path.Combine(scratch.Root, "sd-camp"));
        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "sd-camp"), [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 15))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            runner.Begin(DeterministicRandom.Shared);

            Definition satchelDef = rules.Find(DefinitionTypes.Item, "sd-rules:satchel", out _)!;
            Definition torchDef = rules.Find(DefinitionTypes.Item, "sd-rules:pitch_torch", out _)!;
            Definition litCond = rules.Find(DefinitionTypes.Condition, "sd-rules:lit", out _)!;

            ConditionSet lit = new();
            lit.Apply(litCond, ConditionExpiry.GameMs(20_000));
            ItemCopy nestedTorch = ItemCopy.Default(torchDef).With("fuel", Value.Of(15m)).WithCharges(1).WithConditions(lit);
            ItemCopy satchel = ItemCopy.Default(satchelDef).WithOwner("sage").WithContents([nestedTorch]);
            runner.State.Party[0].Pack.Add(satchel);
            runner.State.Domains.Find(SystemicDomain.Section)?.ClockIndex.MarkDirty();

            // Deposit satchel (the second pack slot) into vault (non-combat transfer!), save & reload, wait 10s, withdraw, wait 12s -> expires!
            runner.Execute("open-vault", DeterministicRandom.Shared);
            IReadOnlyList<PlayFact> dep = runner.Execute("deposit 1 2", DeterministicRandom.Shared);
            Assert.DoesNotContain(dep, f => f is RefusedFact);
            runner.Execute("leave", DeterministicRandom.Shared);
            Assert.Contains(VaultDomain.StateOf(runner.State.Domains).Stored.Copies, c => c.Item.Id == "satchel");

            string savedVault = SaveFile.ToJson(runner.State, set);
            List<ModuleDiagnostic> problems = [];
            CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedVault), "vault.json", set, problems);
            Assert.NotNull(loaded);
            Assert.Empty(problems);

            CampaignRunner resumed = new(rules, loaded!)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            resumed.Execute("wait 10s", DeterministicRandom.Shared);
            Assert.Contains(
                VaultDomain.StateOf(resumed.State.Domains).Stored.Copies.Single(c => c.Item.Id == "satchel").Contents[0]!.Conditions,
                c => c.Condition.QualifiedId == "sd-rules:lit");

            resumed.Execute("open-vault", DeterministicRandom.Shared);
            IReadOnlyList<PlayFact> wd = resumed.Execute("withdraw 1 1", DeterministicRandom.Shared);
            Assert.DoesNotContain(wd, f => f is RefusedFact);
            resumed.Execute("leave", DeterministicRandom.Shared);
            ItemCopy withdrawn = resumed.State.Party[0].Pack.Copies.Single(c => c.Item.Id == "satchel");
            Assert.Equal("sage", withdrawn.Owner);
            Assert.Equal(15m, withdrawn.Contents[0]!.State["fuel"].Number);
            Assert.Equal(1, withdrawn.Contents[0]!.Charges);
            Assert.Contains(withdrawn.Contents[0]!.Conditions, c => c.Condition.QualifiedId == "sd-rules:lit");

            resumed.Execute("wait 12s", DeterministicRandom.Shared);
            Assert.Empty(resumed.State.Party[0].Pack.Copies.Single(c => c.Item.Id == "satchel").Contents[0]!.Conditions);
        });
    }

    [Fact]
    public void ExactCorpseRecovery_UsesTacticsSimulationClock_WithScaledCalendar()
    {
        // R11998-1: With a scaled calendar (time_scale: 60), after 2s of simulation time, calendar time is
        // 120,000 ms while simulation time is 2,000 ms. A fresh corpse expiring at simulation 32,000 ms
        // must remain recoverable via `take corpseitem:...` before 32,000 ms and refuse after 32,000 ms.
        using TempModules scratch = new();
        WriteFixture(scratch, timeScale: 60);
        Validate(scratch.Root, Path.Combine(scratch.Root, "sd-rules"), Path.Combine(scratch.Root, "sd-camp"));
        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "sd-camp"), [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 21))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            runner.Begin(DeterministicRandom.Shared);
            runner.Execute("wait 2s", DeterministicRandom.Shared);

            // Confirm calendar GameMs is scaled far ahead (120,000 ms) while tactics simulation time is 2,000 ms!
            TacticsState tactics = TacticsDomain.StateOf(runner.State.Domains);
            long simNow = runner.State.Clock.ElapsedMs;
            Assert.Equal(2_000L, simNow);
            Assert.True(StimulusEngine.CurrentGameMs(runner) >= 120_000L);

            Definition scrollDef = rules.Find(DefinitionTypes.Item, "sd-rules:dry_scroll", out _)!;
            TacticalCorpse fresh = new()
            {
                Id = "scaled_corpse",
                Area = "sd-camp:hall",
                SourceBodyId = "goblin_scout",
                Name = "Goblin Scout",
                X = 2.5,
                Y = 3.0,
                Z = 0.0,
                ExpiresAtMs = simNow + 30_000L, // 32,000 ms simulation time (< 120,000 ms calendar time!)
            };
            fresh.Items.Add(ItemCopy.Default(scrollDef).WithOwner("scout"));
            fresh.Items.Add(ItemCopy.Default(scrollDef).WithOwner("scout_2"));
            tactics.Corpses.Add(fresh);

            // Before 32,000 ms sim time: exact take MUST succeed (not falsely expired by calendar time)!
            IReadOnlyList<PlayFact> okTake = runner.Execute("take corpseitem:sd-camp:hall@scaled_corpse:0", DeterministicRandom.Shared);
            Assert.DoesNotContain(okTake, f => f is RefusedFact);
            Assert.Contains(runner.State.Party[0].Pack.Copies, c => c.Owner == "scout");

            // Advance 35s sim time (simNow = 37,000 ms > 32,000 ms): remaining corpse item MUST be expired/refused!
            runner.Execute("wait 35s", DeterministicRandom.Shared);
            IReadOnlyList<PlayFact> expiredTake = runner.Execute("take corpseitem:sd-camp:hall@scaled_corpse:0", DeterministicRandom.Shared);
            Assert.Contains(expiredTake, f => f is RefusedFact);
        });
    }

    [Fact]
    public void Recovery_FitsIntoPartialLastRow_AfterSetPackCapacity()
    {
        using TempModules scratch = new();
        WriteFixture(scratch);
        Validate(scratch.Root, Path.Combine(scratch.Root, "sd-rules"), Path.Combine(scratch.Root, "sd-camp"));

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "sd-camp"), [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 31))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            runner.Begin(DeterministicRandom.Shared);

            Definition scrollDef = rules.Find(DefinitionTypes.Item, "sd-rules:dry_scroll", out _)!;
            Definition polearmDef = rules.Find(DefinitionTypes.Item, "sd-rules:polearm", out _)!;

            // Fill both spaces (A1 and B1) in the 2-column, 2-space pack, then expand capacity to 3 via set_pack_capacity!
            Pack heroPack = runner.State.Party[0].Pack;
            heroPack.Clear();
            heroPack.Put(0, ItemCopy.Default(scrollDef).WithOwner("slot_a1"));
            heroPack.Put(1, ItemCopy.Default(scrollDef).WithOwner("slot_b1"));
            Assert.Equal(2, runner.Packs.Spaces);

            runner.Execute("expand-pack", DeterministicRandom.Shared);
            Assert.Equal(3, runner.Packs.Spaces);

            // A 2x1 item cannot fit in partial row A2..B2 (cell 3 >= capacity 3) and must stay intact on the ground.
            WorldInteractionState wi = WorldInteractionDomain.StateOf(runner.State.Domains);
            wi.DroppedPickups.Add(new DroppedPickup("wide_drop", "sd-camp:hall", 3.2, 3.0, 0.0, ItemCopy.Default(polearmDef).WithOwner("wide")));
            wi.DroppedPickups.Add(new DroppedPickup("first_drop", "sd-camp:hall", 3.2, 3.0, 0.0, ItemCopy.Default(scrollDef).WithOwner("row2_a2")));
            wi.DroppedPickups.Add(new DroppedPickup("second_drop", "sd-camp:hall", 3.2, 3.0, 0.0, ItemCopy.Default(scrollDef).WithOwner("overflow_kept")));

            IReadOnlyList<PlayFact> wideRefused = runner.Execute("take pickup:sd-camp:hall@wide_drop", DeterministicRandom.Shared);
            Assert.Contains(wideRefused, f => f is RefusedFact);
            Assert.Contains(wi.DroppedPickups, p => p.Id == "wide_drop");

            // First 1x1 copy MUST recover into A2 (cell 2)!
            IReadOnlyList<PlayFact> firstOk = runner.Execute("take pickup:sd-camp:hall@first_drop", DeterministicRandom.Shared);
            Assert.DoesNotContain(firstOk, f => f is RefusedFact);
            Assert.Equal("row2_a2", heroPack.CopyAt(2)?.Owner);
            Assert.DoesNotContain(wi.DroppedPickups, p => p.Id == "first_drop");

            // Second 1x1 copy MUST be refused (cell 3 / B2 is outside capacity 3) and stay intact at its source!
            IReadOnlyList<PlayFact> secondRefused = runner.Execute("take pickup:sd-camp:hall@second_drop", DeterministicRandom.Shared);
            Assert.Contains(secondRefused, f => f is RefusedFact);
            Assert.Null(heroPack.CopyAt(3));
            Assert.Contains(wi.DroppedPickups, p => p.Id == "second_drop");

            // Same partial-row behavior for corpse loot: remove A2, loot a 2-item corpse -> 1st lands in A2, 2nd stays in corpse!
            heroPack.RemoveAt(2);
            TacticsState tactics = TacticsDomain.StateOf(runner.State.Domains);
            TacticalCorpse corpse = new()
            {
                Id = "partial_corpse",
                Area = "sd-camp:hall",
                SourceBodyId = "raider",
                Name = "Raider",
                X = 3.0,
                Y = 3.0,
                Z = 0.0,
                ExpiresAtMs = runner.State.Clock.ElapsedMs + 60_000L,
            };
            corpse.Items.Add(ItemCopy.Default(scrollDef).WithOwner("corpse_a2"));
            corpse.Items.Add(ItemCopy.Default(scrollDef).WithOwner("corpse_left"));
            tactics.Corpses.Add(corpse);

            IReadOnlyList<PlayFact> lootFacts = runner.Execute("loot corpse:sd-camp:hall@partial_corpse", DeterministicRandom.Shared);
            Assert.Equal("corpse_a2", heroPack.CopyAt(2)?.Owner);
            Assert.Null(heroPack.CopyAt(3));
            Assert.Single(tactics.Corpses);
            Assert.Single(tactics.Corpses[0].Items);
            Assert.Equal("corpse_left", tactics.Corpses[0].Items[0].Owner);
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

    private static void WriteFixture(TempModules scratch, int timeScale = 1)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        scratch.Manifest("sd-rules", """
            {
              "format": 1,
              "id": "sd-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Stateful Drop Rules",
              "requires": [],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine("sd-rules", "rules.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "item_state", "id": "fuel", "value_type": "number", "initial": "100" },
              { "type": "slot", "id": "light", "name": "Light Hand", "kinds": ["light"], "count": 1, "exposed": true },
              { "type": "class", "id": "delver", "name": "Delver", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "body", "id": "party_body", "name": "Party", "faction": "party", "step_ms": 500, "radius": 0.35, "height": 1.8 },
              { "type": "stimulus", "id": "fire", "name": "Fire", "default_track": "hp" },
              { "type": "condition", "id": "lit", "name": "Lit", "slot": "combustion", "after_ms": 20000 },
              {
                "type": "item",
                "id": "pitch_torch",
                "name": "Pitch Torch",
                "kind": "light",
                "tags": ["torch_fuel"],
                "charges": 5,
                "use": { "operations": [{ "op": "heal", "to": "self", "track": "hp", "amount": "1" }] },
                "state": { "fuel": "100" },
                "weight": 1,
                "cost": 2,
                "currency": "gold"
              },
              {
                "type": "item",
                "id": "dry_scroll",
                "name": "Dry Scroll",
                "kind": "gear",
                "tags": ["paper"],
                "weight": 1,
                "cost": 1,
                "currency": "gold"
              },
              {
                "type": "item",
                "id": "satchel",
                "name": "Leather Satchel",
                "kind": "gear",
                "container": { "spaces": 4 },
                "weight": 1,
                "cost": 5,
                "currency": "gold"
              },
              {
                "type": "item",
                "id": "polearm",
                "name": "Long Polearm",
                "kind": "weapon",
                "size": [2, 1],
                "weight": 2,
                "cost": 10,
                "currency": "gold"
              }
            ]
            """);

        scratch.Manifest("sd-camp", """
            {
              "format": 1,
              "id": "sd-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Stateful Drop Camp",
              "requires": [
                { "id": "sd-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/probes.ts"] }
            }
            """);
        string calendarDef = timeScale > 1
            ? $$"""
              {
                "type": "calendar",
                "id": "cal",
                "time_scale": {{timeScale}},
                "minutes_per_hour": 60,
                "hours_per_day": 24,
                "days_per_month": 28,
                "start": { "year": 1, "month": 1, "day": 1, "hour": 9, "minute": 0 }
              },
              """
            : "";
        scratch.Write(Path.Combine("sd-camp", "world.json"), $$"""
            [
              {{calendarDef}}
              { "type": "event", "id": "vault_evt", "kind": "vault", "text": "The guild vault stands open." },
              {
                "type": "area",
                "id": "hall",
                "name": "Vaulted Hall",
                "renderer": "place_mesh",
                "clock": { "mode": "real_time" },
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [12, 12, 6] },
                  "reticle": { "reach": 4.0, "scan_radius": 10.0 }
                },
                "place_mesh": {
                  "materials": [{ "id": "stone", "color": "#888888" }],
                  "parts": [
                    { "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [12, 12, 0] }] }
                  ]
                },
                "entries": { "start": { "at": [2, 3], "pos": [2.0, 3.0, 0.0], "facing": "east", "yaw": 90 } }
              },
              {
                "type": "tactics",
                "id": "hall_tactics",
                "area": "hall",
                "bodies": [{ "id": "party", "body": "sd-rules:party_body", "name": "Delver", "party": true }]
              },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Delver",
                  "levels": [{ "class": "sd-rules:delver", "gain": 20 }],
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "equipment": ["sd-rules:pitch_torch"],
                  "pack": ["sd-rules:pitch_torch"]
                }
              },
              {
                "type": "campaign",
                "id": "sd",
                "name": "Stateful Drop Test",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "inventory": { "shared": false, "spaces": 2, "columns": 2 },
                "starting_party": ["hero"]
              }
            ]
            """);
        scratch.Write(Path.Combine("sd-camp", "scripts", "probes.ts"), """
            command("open-vault", () => {
              op({ op: "run_event", event: "sd-camp:vault_evt" });
            });

            command("expand-pack", () => {
              op({ op: "set_pack_capacity", spaces: 3 });
            });

            command("probe-pickups", () => {
              const near = world.nearby([2.0, 3.0, 0.5], 5.0, { kinds: ["pickup"] });
              for (const p of near) say(p.place ?? p.id);
              const nested = systemic_conditions("pickup:sd-camp:hall@drop_satchel/0").map(c => c.id).join(",");
              say("nested=" + nested);
            }, { costs_time: false });

            command("probe-corpses", () => {
              const near = world.nearby([2.0, 3.0, 0.5], 5.0, { kinds: ["corpse"] });
              for (const c of near) say(c.place ?? c.id);
              const t = slice("tactics") as { corpses?: { place?: string; items?: { place: string }[] }[] } | null;
              if (t && t.corpses) {
                for (const c of t.corpses) {
                  if (c.items) {
                    for (const it of c.items) say(it.place);
                  }
                }
              }
              const nested = systemic_conditions("corpseitem:sd-camp:hall@corpse_1:0/0").map(c => c.id).join(",");
              say("corpse_nested=" + nested);
            }, { costs_time: false });
            """);
    }
}
