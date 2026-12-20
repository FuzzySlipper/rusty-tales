using System.Text;
using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Verification for #11994:
/// - <c>stimulus.delivered</c> carries <c>target_area</c>, <c>target_place</c>, <c>source_place</c>, and <c>pos</c>
///   captured from the actual recipient (even while another area is active or after save/load).
/// - Systemic script operations (<c>deliver_stimulus</c>, <c>apply_systemic_condition</c>,
///   <c>remove_systemic_condition</c>) and queries (<c>systemic_conditions</c>, <c>systemic_verbs</c>)
///   resolve exact opaque <c>EntityPlace</c> handles directly without falling back to name/alias matching.
/// - Stub-free <c>npc.character</c> definitions may omit <c>experience</c>, <c>balances</c>, <c>equipment</c>,
///   and <c>conditions</c> (#11987 leftover).
/// </summary>
public sealed class AreaAwareStimulusAndPlaceTests
{
    [Fact]
    public void StimulusDelivered_CarriesTargetAreaPlaceSourceAndPos_PreventingCrossFloorBridgeLeakAcrossReload()
    {
        using TempModules scratch = new();
        WriteTwoFloorUnderworldsStyleFixture(scratch);
        string campDir = Path.Combine(scratch.Root, "uw-camp");
        string rulesDir = Path.Combine(scratch.Root, "uw-rules");

        using (StringWriter valRules = new())
        {
            int rulesCode = TalesCli.Run(["module", "validate", rulesDir, "--json"], valRules, scratch.Root, TalesDomains.Default);
            Assert.True(rulesCode == TalesCli.Ok, valRules.ToString());
        }

        using (StringWriter valCamp = new())
        {
            int code = TalesCli.Run(["module", "validate", campDir, "--json"], valCamp, scratch.Root, TalesDomains.Default);
            Assert.True(code == TalesCli.Ok, valCamp.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        // 1. Same-area delivery: ignite crate on floor_a, wait 3s -> tile fire matches floor_a, hits scout_a once (10 -> 8 HP).
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
            runner.Begin(DeterministicRandom.Shared);
            runner.Execute("light crate", DeterministicRandom.Shared);
            string waitOut = string.Join("\n", runner.Execute("wait 3s", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("evt=uw-camp:floor_a|tile:uw-camp:floor_a@4,3|object:uw-camp:floor_a@crate|4,3,0|same=true", waitOut, StringComparison.Ordinal);

            // 2 native fire damage (#11995 direct tactics delivery) + 2 from the test's tile-event bridge script = 4 damage (10 -> 6 HP).
            string membersOut = string.Join("\n", runner.Execute("members", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("Goblin Scout (scout_a) of Goblin Scout: hp 6/10", membersOut, StringComparison.Ordinal);
        }

        // 2. Cross-floor + save/reload: ignite crate on floor_a, move to floor_b before first pulse,
        // wait 3s, save, reload, wait another 3s -> target_area stays floor_a so floor_b's scout stays at 10/10 HP!
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
            runner.Begin(DeterministicRandom.Shared);
            runner.Execute("light crate", DeterministicRandom.Shared);
            string stairsOut = string.Join("\n", runner.Execute("stairs", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.True(runner.State.Area.QualifiedId == "uw-camp:floor_b", stairsOut);

            string pulse1 = string.Join("\n", runner.Execute("wait 3s", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("evt=uw-camp:floor_a|tile:uw-camp:floor_a@4,3|object:uw-camp:floor_a@crate|4,3,0|same=false", pulse1, StringComparison.Ordinal);
            string members1 = string.Join("\n", runner.Execute("members", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("Goblin Scout (scout_b) of Floor B Scout: hp 10/10", members1, StringComparison.Ordinal);

            // Save and reload via SaveFile!
            string savedJson = SaveFile.ToJson(runner.State, set);
            List<RustyTales.Kernel.Modules.ModuleDiagnostic> loadProblems = [];
            CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "reload.json", set, loadProblems);
            Assert.NotNull(loaded);
            Assert.Empty(loadProblems);

            CampaignRunner resumed = new(rules, loaded!);
            string pulse2 = string.Join("\n", resumed.Execute("wait 3s", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("evt=uw-camp:floor_a|tile:uw-camp:floor_a@4,3|object:uw-camp:floor_a@crate|4,3,0|same=false", pulse2, StringComparison.Ordinal);
            string members2 = string.Join("\n", resumed.Execute("members", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("Goblin Scout (scout_b) of Floor B Scout: hp 10/10", members2, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SystemicOperationsAndQueries_ResolveExactEntityPlaceWithoutFallbackToDuplicateCopies()
    {
        using TempModules scratch = new();
        WriteTwoFloorUnderworldsStyleFixture(scratch);
        string campDir = Path.Combine(scratch.Root, "uw-camp");
        string rulesDir = Path.Combine(scratch.Root, "uw-rules");

        using (StringWriter valRules = new())
        {
            int rulesCode = TalesCli.Run(["module", "validate", rulesDir, "--json"], valRules, scratch.Root, TalesDomains.Default);
            Assert.True(rulesCode == TalesCli.Ok, valRules.ToString());
        }

        using (StringWriter valCamp = new())
        {
            int code = TalesCli.Run(["module", "validate", campDir, "--json"], valCamp, scratch.Root, TalesDomains.Default);
            Assert.True(code == TalesCli.Ok, valCamp.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        // Equipped torch is worn:0:light:0, identical spare torch is in pack.
        string litOut = string.Join("\n", runner.Execute("ignite-worn-torch", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("Pitch Torch gains uw-rules:lit", litOut, StringComparison.Ordinal);

        string probeOut = string.Join("\n", runner.Execute("probe-torches", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.True(probeOut.Contains("worn_place=worn:0:light:0|worn_conds=uw-rules:lit|pack_conds=|verbs=douse", StringComparison.Ordinal), probeOut);

        // Removing the condition via exact EntityPlace clears only the equipped copy.
        runner.Execute("extinguish-worn-torch", DeterministicRandom.Shared);
        string afterExtOut = string.Join("\n", runner.Execute("probe-torches", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.True(afterExtOut.Contains("worn_place=worn:0:light:0|worn_conds=|pack_conds=|verbs=", StringComparison.Ordinal), afterExtOut);

        // Stale / nonexistent exact EntityPlace MUST refuse and NEVER fall back to mutating another copy.
        string staleOut = string.Join("\n", runner.Execute("ignite-stale-place", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("could not resolve target 'worn:0:light:9'", staleOut, StringComparison.Ordinal);

        // Existing text-token targeting ("crate", "tile:4,3") still works.
        runner.Execute("ignite-by-text-token", DeterministicRandom.Shared);
        string textTokenOut = string.Join("\n", runner.Execute("probe-crate", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.True(textTokenOut.Contains("crate_conds=uw-rules:burning", StringComparison.Ordinal), textTokenOut);
    }

    [Fact]
    public void StubFreeNonRpgNpc_MayOmitExperienceBalancesEquipmentAndConditions()
    {
        using TempModules scratch = new();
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
        // Minimal valid 1x1 RGBA PNG
        File.WriteAllBytes(
            Path.Combine(scratch.Root, "tiny-art", "token.png"),
            Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
        scratch.Manifest("min-rules", """
            { "format": 1, "id": "min-rules", "kind": "ruleset", "version": "0.1.0", "title": "Minimal Rules", "requires": [], "provenance": "Test." }
            """);
        scratch.Write(Path.Combine("min-rules", "rules.json"), """
            [
              { "type": "attribute", "id": "grit", "name": "Grit", "min": 1, "max": 10 },
              { "type": "track", "id": "stamina", "name": "Stamina", "max": "10" }
            ]
            """);
        scratch.Manifest("min-camp", """
            {
              "format": 1,
              "id": "min-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Minimal Non-RPG",
              "requires": [
                { "id": "min-rules", "version": ">=0.1.0" },
                { "id": "tiny-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test."
            }
            """);
        scratch.Write(Path.Combine("min-camp", "world.json"), """
            [
              {
                "type": "area",
                "id": "room",
                "name": "Room",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "npc",
                "id": "warden",
                "character": {
                  "name": "Warden",
                  "attributes": { "grit": 6 },
                  "tracks": { "stamina": { "current": 10, "max": 10 } },
                  "tags": ["responder"]
                }
              },
              {
                "type": "campaign",
                "id": "min",
                "name": "Minimal",
                "start": { "area": "room", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["warden"]
              }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "min-camp");
        using StringWriter valOut = new();
        int code = TalesCli.Run(["module", "validate", campDir, "--json"], valOut, scratch.Root, TalesDomains.Default);
        Assert.True(code == TalesCli.Ok, valOut.ToString());

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        Definition camp = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        var party = CampaignRunner.StartingParty(set.Rules, camp)!;
        Assert.Single(party);
        Assert.Equal("Warden", party[0].Name);
        Assert.Equal(0m, party[0].Experience);
        Assert.Empty(party[0].Balances);
        Assert.Empty(party[0].Equipment);
        Assert.Empty(party[0].Conditions);
        Assert.Contains("responder", party[0].Tags);
    }

    [Fact]
    public void VaultDepositAndWithdraw_MarkSystemicClockDirty_PreservingLiveConditionExpiry()
    {
        using TempModules scratch = new();
        WriteTwoFloorUnderworldsStyleFixture(scratch, includeVaultAndExtras: true);
        string campDir = Path.Combine(scratch.Root, "uw-camp");
        string rulesDir = Path.Combine(scratch.Root, "uw-rules");

        using (StringWriter valRules = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", rulesDir, "--json"], valRules, scratch.Root, TalesDomains.Default) == TalesCli.Ok, valRules.ToString());
        }

        using (StringWriter valCamp = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], valCamp, scratch.Root, TalesDomains.Default) == TalesCli.Ok, valCamp.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        // Case A: ignite pack torch (lit lasts 60s), deposit 1 via numeric Vault command, wait 65s -> expires while in vault!
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
            runner.Begin(DeterministicRandom.Shared);
            runner.Execute("ignite-pack-torch", DeterministicRandom.Shared);
            Assert.Contains("uw-rules:lit", string.Join("\n", runner.Execute("probe-pack-torch", DeterministicRandom.Shared).Select(f => f.Describe())), StringComparison.Ordinal);

            runner.Execute("open-vault", DeterministicRandom.Shared);
            string depOut = string.Join("\n", runner.Execute("deposit 1", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("deposit", depOut, StringComparison.OrdinalIgnoreCase);
            runner.Execute("leave", DeterministicRandom.Shared);

            string vaultBefore = string.Join("\n", runner.Execute("probe-vault-0", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("vault_conds=uw-rules:lit", vaultBefore, StringComparison.Ordinal);

            runner.Execute("wait 65s", DeterministicRandom.Shared);
            string vaultAfter = string.Join("\n", runner.Execute("probe-vault-0", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("vault_conds=|", vaultAfter, StringComparison.Ordinal);
        }

        // Case B: ignite pack torch (60s), deposit 1, wait 30s, withdraw 1 via numeric Vault command, wait 35s -> expires in pack!
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
            runner.Begin(DeterministicRandom.Shared);
            runner.Execute("ignite-pack-torch", DeterministicRandom.Shared);
            runner.Execute("open-vault", DeterministicRandom.Shared);
            runner.Execute("deposit 1", DeterministicRandom.Shared);
            runner.Execute("leave", DeterministicRandom.Shared);
            runner.Execute("wait 30s", DeterministicRandom.Shared);
            Assert.Contains("vault_conds=uw-rules:lit", string.Join("\n", runner.Execute("probe-vault-0", DeterministicRandom.Shared).Select(f => f.Describe())), StringComparison.Ordinal);

            runner.Execute("open-vault", DeterministicRandom.Shared);
            runner.Execute("withdraw 1", DeterministicRandom.Shared);
            runner.Execute("leave", DeterministicRandom.Shared);
            Assert.Contains("pack_conds=uw-rules:lit", string.Join("\n", runner.Execute("probe-pack-torch", DeterministicRandom.Shared).Select(f => f.Describe())), StringComparison.Ordinal);

            runner.Execute("wait 35s", DeterministicRandom.Shared);
            Assert.Contains("pack_conds=|", string.Join("\n", runner.Execute("probe-pack-torch", DeterministicRandom.Shared).Select(f => f.Describe())), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void FloorStack_SplitsOnSystemicConditionAndTransform_PreservingSiblingsAndWorldCoordsAcrossReload()
    {
        using TempModules scratch = new();
        WriteTwoFloorUnderworldsStyleFixture(scratch, includeVaultAndExtras: true);
        string campDir = Path.Combine(scratch.Root, "uw-camp");
        string rulesDir = Path.Combine(scratch.Root, "uw-rules");

        using (StringWriter valRules = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", rulesDir, "--json"], valRules, scratch.Root, TalesDomains.Default) == TalesCli.Ok, valRules.ToString());
        }

        using (StringWriter valCamp = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], valCamp, scratch.Root, TalesDomains.Default) == TalesCli.Ok, valCamp.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        // Place a stacked floor item (Count = 2) with explicit continuous WorldX/Y/Z.
        Definition torchDef = rules.Find(DefinitionTypes.Item, "uw-rules:pitch_torch", out _)!;
        runner.State.Features.FloorItems.Add(new FloorItem
        {
            Area = runner.State.Area,
            X = 2,
            Y = 3,
            WorldX = 2.5,
            WorldY = 0.25,
            WorldZ = 3.75,
            Copy = ItemCopy.Default(torchDef),
            Count = 2,
        });

        // Ignite only index 0 of the floor stack -> splits into (lit, Count=1) and untouched sibling (unlit, Count=1), both keeping WorldX/Y/Z!
        runner.Execute("ignite-floor-0", DeterministicRandom.Shared);
        Assert.Equal(2, runner.State.Features.FloorItems.Count);
        FloorItem litCopy = runner.State.Features.FloorItems[0];
        FloorItem unlitSibling = runner.State.Features.FloorItems[1];
        Assert.Equal(1, litCopy.Count);
        Assert.Equal(1, unlitSibling.Count);
        Assert.Contains(litCopy.Copy.Conditions, c => c.Condition.Id == "lit");
        Assert.Empty(unlitSibling.Copy.Conditions);
        Assert.Equal(2.5, litCopy.WorldX);
        Assert.Equal(0.25, litCopy.WorldY);
        Assert.Equal(3.75, litCopy.WorldZ);
        Assert.Equal(2.5, unlitSibling.WorldX);
        Assert.Equal(0.25, unlitSibling.WorldY);
        Assert.Equal(3.75, unlitSibling.WorldZ);

        // Transform a second stacked pair (Count=2) via fire -> only one transforms into ash_pile, sibling remains pitch_torch!
        runner.State.Features.FloorItems.Add(new FloorItem
        {
            Area = runner.State.Area,
            X = 1,
            Y = 3,
            WorldX = 1.25,
            WorldY = 0.5,
            WorldZ = 3.5,
            Copy = ItemCopy.Default(rules.Find(DefinitionTypes.Item, "uw-rules:dry_tinder", out _)!),
            Count = 2,
        });
        runner.Execute("char-floor-tinder", DeterministicRandom.Shared);
        List<FloorItem> at13 = runner.State.Features.FloorItems.Where(f => f.X == 1 && f.Y == 3).ToList();
        Assert.Equal(2, at13.Count);
        Assert.Equal("ash_pile", at13[0].Copy.Item.Id);
        Assert.Equal(1, at13[0].Count);
        Assert.Equal(1.25, at13[0].WorldX);
        Assert.Equal("dry_tinder", at13[1].Copy.Item.Id);
        Assert.Equal(1, at13[1].Count);
        Assert.Equal(1.25, at13[1].WorldX);

        // Save and reload preserves both split entries and their WorldX/Y/Z.
        string savedJson = SaveFile.ToJson(runner.State, set);
        List<RustyTales.Kernel.Modules.ModuleDiagnostic> loadProblems = [];
        CampaignState? reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "floor-split.json", set, loadProblems);
        Assert.NotNull(reloaded);
        Assert.Empty(loadProblems);
        List<FloorItem> reloaded23 = reloaded!.Features.FloorItems.Where(f => f.X == 2 && f.Y == 3).ToList();
        Assert.Equal(2, reloaded23.Count);
        Assert.Contains(reloaded23[0].Copy.Conditions, c => c.Condition.Id == "lit");
        Assert.Empty(reloaded23[1].Copy.Conditions);
        Assert.Equal(2.5, reloaded23[0].WorldX);
        Assert.Equal(3.75, reloaded23[1].WorldZ);
    }

    [Fact]
    public void ConsumeSubject_ConsumesActorItemVaultAndWornSubjectsViaItemPlaceResolver()
    {
        using TempModules scratch = new();
        WriteTwoFloorUnderworldsStyleFixture(scratch, includeVaultAndExtras: true);
        string campDir = Path.Combine(scratch.Root, "uw-camp");
        string rulesDir = Path.Combine(scratch.Root, "uw-rules");

        using (StringWriter valRules = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", rulesDir, "--json"], valRules, scratch.Root, TalesDomains.Default) == TalesCli.Ok, valRules.ToString());
        }

        using (StringWriter valCamp = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], valCamp, scratch.Root, TalesDomains.Default) == TalesCli.Ok, valCamp.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        // Move to town where merchant actor stands with oil_flask at actoritem:uw-camp:town@merchant:0.
        runner.Execute("go-town", DeterministicRandom.Shared);
        string before = string.Join("\n", runner.Execute("probe-actor-item", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("actor_item_exists=true", before, StringComparison.Ordinal);

        string pourOut = string.Join("\n", runner.Execute("pour actoritem:uw-camp:town@merchant:0 on town_crate", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("burning", pourOut, StringComparison.OrdinalIgnoreCase);

        string after = string.Join("\n", runner.Execute("probe-actor-item", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("actor_item_exists=false", after, StringComparison.Ordinal);
    }

    [Fact]
    public void NestedContainerInVaultAndActorInventory_EmitsToContentsAndToContainer()
    {
        using TempModules scratch = new();
        WriteTwoFloorUnderworldsStyleFixture(scratch, includeVaultAndExtras: true);
        string campDir = Path.Combine(scratch.Root, "uw-camp");
        string rulesDir = Path.Combine(scratch.Root, "uw-rules");

        using (StringWriter valRules = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", rulesDir, "--json"], valRules, scratch.Root, TalesDomains.Default) == TalesCli.Ok, valRules.ToString());
        }

        using (StringWriter valCamp = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], valCamp, scratch.Root, TalesDomains.Default) == TalesCli.Ok, valCamp.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        Definition pouchDef = rules.Find(DefinitionTypes.Item, "uw-rules:cloth_pouch", out _)!;
        Definition torchDef = rules.Find(DefinitionTypes.Item, "uw-rules:pitch_torch", out _)!;
        ItemCopy pouchWithTorch() => ItemCopy.Default(pouchDef).WithContents([ItemCopy.Default(torchDef)]);

        // 1. Place pouch-with-torch in Vault (vault:0, inner torch at vault:0/0)
        VaultState vault = VaultDomain.StateOf(runner.State.Domains);
        vault.Stored.Add(pouchWithTorch());
        runner.State.Domains.Find(RustyTales.Core.Domains.Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();

        // 2. Place pouch-with-torch in Merchant actor's inventory (actoritem:uw-camp:town@merchant:1, inner at .../0)
        // First trigger lazy init of merchant's inventory via probe, then append the pouch-with-torch.
        runner.Execute("probe-actor-item", DeterministicRandom.Shared);
        WorldObjectState merchantState = runner.State.Features.ObjectStates["actor:uw-camp:town@merchant"];
        Assert.NotNull(merchantState.Contents);
        int actorPouchIndex = merchantState.Contents!.Count;
        merchantState.Contents.Add(pouchWithTorch());
        runner.State.Domains.Find(RustyTales.Core.Domains.Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();

        // Apply `smoldering_inside` (emits fire to: "contents" every 2s) on both pouches -> inner torches catch `lit`!
        runner.Execute("smolder-containers", DeterministicRandom.Shared);
        runner.Execute("wait 3s", DeterministicRandom.Shared);

        string contentsOut = string.Join("\n", runner.Execute("probe-nested-containers", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.True(contentsOut.Contains("vault_inner=uw-rules:lit", StringComparison.Ordinal), contentsOut);
        Assert.True(contentsOut.Contains("actor_inner=uw-rules:lit", StringComparison.Ordinal), contentsOut);

        // Now apply `flaring_outward` (emits fire to: "container" every 2s) on both inner torches -> outer pouches catch `burning`!
        runner.Execute("flare-inner-torches", DeterministicRandom.Shared);
        runner.Execute("wait 3s", DeterministicRandom.Shared);

        string outerOut = string.Join("\n", runner.Execute("probe-nested-containers", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.True(outerOut.Contains("vault_outer=uw-rules:smoldering_inside,uw-rules:burning", StringComparison.Ordinal), outerOut);
        Assert.True(outerOut.Contains("actor_outer=uw-rules:smoldering_inside,uw-rules:burning", StringComparison.Ordinal), outerOut);
        Assert.Equal(1, actorPouchIndex);
    }

    [Fact]
    public void ContinuousWorld_FloorDropReportsExactWorldPos_AndFatalPartyHitReportsPreRespawnPose()
    {
        using TempModules scratch = new();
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
        // Minimal valid 1x1 RGBA PNG
        File.WriteAllBytes(
            Path.Combine(scratch.Root, "tiny-art", "token.png"),
            Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
        scratch.Manifest("cont-rules", """
            {
              "format": 1,
              "id": "cont-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Continuous Rules",
              "requires": [],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/hooks.ts"] }
            }
            """);
        scratch.Write(Path.Combine("cont-rules", "rules.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "class", "id": "delver", "name": "Delver", "levels": [{ "xp": 0, "hp": "10" }] },
              { "type": "stimulus", "id": "fire", "name": "Fire", "default_track": "hp" },
              { "type": "condition", "id": "lit", "name": "Lit", "slot": "combustion", "after_ms": 60000 },
              {
                "type": "material",
                "id": "torch_fuel",
                "name": "Torch Fuel",
                "tag": "torch_fuel",
                "catches": [{ "on": "fire", "at_least": 1, "becomes": "lit" }]
              },
              {
                "type": "item",
                "id": "pitch_torch",
                "name": "Pitch Torch",
                "kind": "light",
                "cost": 1,
                "currency": "gold",
                "weight": 1,
                "tags": ["torch_fuel"]
              }
            ]
            """);
        scratch.Write(Path.Combine("cont-rules", "scripts", "hooks.ts"), """
            hook("party.defeat", () => "cont-camp:safe_room/start");

            on("stimulus.delivered", (e) => {
              const p = e.pos ? (e.pos.x + "," + e.pos.y + "," + e.pos.z) : "null";
              say("stim=" + e.target_place + "|area=" + e.target_area + "|pos=" + p);
            });
            """);
        scratch.Manifest("cont-camp", """
            {
              "format": 1,
              "id": "cont-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Continuous Camp",
              "requires": [
                { "id": "cont-rules", "version": ">=0.1.0" },
                { "id": "tiny-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/cmd.ts"] }
            }
            """);
        scratch.Write(Path.Combine("cont-camp", "world.json"), """
            [
              {
                "type": "area",
                "id": "arena",
                "name": "Arena",
                "continuous": { "bounds": { "min": [0, 0, 0], "max": [30, 30, 8] } },
                "entries": { "start": { "at": [3, 4], "pos": [3.25, 4.5, 0.5], "facing": "north" } }
              },
              {
                "type": "area",
                "id": "safe_room",
                "name": "Safe Room",
                "continuous": { "bounds": { "min": [0, 0, 0], "max": [20, 20, 8] } },
                "entries": { "start": { "at": [18, 19], "pos": [18, 19, 0], "facing": "south" } }
              },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Delver",
                  "levels": [{ "class": "cont-rules:delver", "gain": 10 }],
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 2, "max": 10 } }
                }
              },
              {
                "type": "campaign",
                "id": "cont",
                "name": "Cont Test",
                "start": { "area": "arena", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);
        scratch.Write(Path.Combine("cont-camp", "scripts", "cmd.ts"), """
            command("burn-floor", () => {
              op({ op: "deliver_stimulus", stimulus: "cont-rules:fire", target: "floor:cont-camp:arena@12,7:0", amount: 2 });
            });
            command("fatal-party", () => {
              op({ op: "deliver_stimulus", stimulus: "cont-rules:fire", target: "party:0", amount: 10 });
            });
            """);

        string campDir = Path.Combine(scratch.Root, "cont-camp");
        string rulesDir = Path.Combine(scratch.Root, "cont-rules");
        using (StringWriter valRules = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", rulesDir, "--json"], valRules, scratch.Root, TalesDomains.Default) == TalesCli.Ok, valRules.ToString());
        }

        using (StringWriter valCamp = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], valCamp, scratch.Root, TalesDomains.Default) == TalesCli.Ok, valCamp.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        // Drop a floor item at exact continuous coordinates (12.5, 0.25, 7.75).
        runner.State.Features.FloorItems.Add(new FloorItem
        {
            Area = runner.State.Area,
            X = 12,
            Y = 7,
            WorldX = 12.5,
            WorldY = 0.25,
            WorldZ = 7.75,
            Copy = ItemCopy.Default(rules.Find(DefinitionTypes.Item, "cont-rules:pitch_torch", out _)!),
            Count = 1,
        });

        string floorOut = string.Join("\n", runner.Execute("burn-floor", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.True(floorOut.Contains("stim=floor:cont-camp:arena@12,7:0|area=cont-camp:arena|pos=12.5,0.25,7.75", StringComparison.Ordinal), floorOut);

        // Fatal party hit triggers respawn to safe_room (18, 19, 0), yet stimulus.delivered MUST report pre-respawn area & pose (arena @ 3.25, 4.5, 0.5).
        string fatalOut = string.Join("\n", runner.Execute("fatal-party", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Equal("cont-camp:safe_room", runner.State.Area.QualifiedId);
        Assert.True(fatalOut.Contains("stim=party:0|area=cont-camp:arena|pos=3.25,4.5,0.5", StringComparison.Ordinal), fatalOut);
    }

    [Fact]
    public void FloorStackSplit_DuringPulse_DoesNotSkipSubsequentFloorRecipients_AndClockJumpStillDrainsLaterExpiries()
    {
        using TempModules scratch = new();
        WriteTwoFloorUnderworldsStyleFixture(scratch, includeVaultAndExtras: true);
        string campDir = Path.Combine(scratch.Root, "uw-camp");
        string rulesDir = Path.Combine(scratch.Root, "uw-rules");

        using (StringWriter valRules = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", rulesDir, "--json"], valRules, scratch.Root, TalesDomains.Default) == TalesCli.Ok, valRules.ToString());
        }

        using (StringWriter valCamp = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], valCamp, scratch.Root, TalesDomains.Default) == TalesCli.Ok, valCamp.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        // Place a stack of 2 pitch torches (index 0) followed by a separate dry_tinder (index 1) on cell (4,3), adjacent to crate (3,3).
        Definition torchDef = rules.Find(DefinitionTypes.Item, "uw-rules:pitch_torch", out _)!;
        Definition tinderDef = rules.Find(DefinitionTypes.Item, "uw-rules:dry_tinder", out _)!;
        runner.State.Features.FloorItems.Add(new FloorItem
        {
            Area = runner.State.Area,
            X = 4,
            Y = 3,
            Copy = ItemCopy.Default(torchDef),
            Count = 2,
        });
        runner.State.Features.FloorItems.Add(new FloorItem
        {
            Area = runner.State.Area,
            X = 4,
            Y = 3,
            Copy = ItemCopy.Default(tinderDef),
            Count = 1,
        });

        // Also apply an independent timed condition (after_ms: 6000) to the worn torch so it must expire inside the same 10s jump.
        runner.Execute("apply-short-spark", DeterministicRandom.Shared);
        Assert.Contains("uw-rules:short_spark", string.Join("\n", runner.Execute("probe-torches", DeterministicRandom.Shared).Select(f => f.Describe())), StringComparison.Ordinal);

        // Light the crate (pulses fire to adjacent cell (4,3) every 3s) and advance 10s in one jump.
        runner.Execute("light crate", DeterministicRandom.Shared);
        runner.Execute("wait 10s", DeterministicRandom.Shared);

        // R11994-7: the pulse at +3s split index 0 (torch stack) AND still delivered fire to index 1 (dry_tinder -> ash_pile) in the same pulse!
        List<FloorItem> at43 = runner.State.Features.FloorItems.Where(f => f.X == 4 && f.Y == 3).ToList();
        Assert.Equal(3, at43.Count);
        Assert.Equal("pitch_torch", at43[0].Copy.Item.Id);
        Assert.Equal(1, at43[0].Count);
        Assert.Contains(at43[0].Copy.Conditions, c => c.Condition.Id == "lit");
        Assert.Equal("ash_pile", at43[1].Copy.Item.Id);
        Assert.Equal(1, at43[1].Count);
        Assert.Equal("pitch_torch", at43[2].Copy.Item.Id);
        Assert.Equal(1, at43[2].Count);
        Assert.Contains(at43[2].Copy.Conditions, c => c.Condition.Id == "lit"); // caught on a later pulse (+6s/+9s)

        // R11994-6: even though the +3s split invalidated ClockIndex, the same 10s jump rebuilt the index and expired short_spark (+6s)!
        string afterJump = string.Join("\n", runner.Execute("probe-torches", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.DoesNotContain("uw-rules:short_spark", afterJump, StringComparison.Ordinal);

        // Now verify single-pulse behavior directly (wait 3s only): index 0 lit, index 1 charred to ash_pile, index 2 untouched unlit sibling!
        CampaignRunner singlePulse = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        singlePulse.Begin(DeterministicRandom.Shared);
        singlePulse.State.Features.FloorItems.Add(new FloorItem { Area = singlePulse.State.Area, X = 4, Y = 3, Copy = ItemCopy.Default(torchDef), Count = 2 });
        singlePulse.State.Features.FloorItems.Add(new FloorItem { Area = singlePulse.State.Area, X = 4, Y = 3, Copy = ItemCopy.Default(tinderDef), Count = 1 });
        singlePulse.Execute("light crate", DeterministicRandom.Shared);
        singlePulse.Execute("wait 3s", DeterministicRandom.Shared);
        List<FloorItem> afterOne = singlePulse.State.Features.FloorItems.Where(f => f.X == 4 && f.Y == 3).ToList();
        Assert.Equal(3, afterOne.Count);
        Assert.Equal("pitch_torch", afterOne[0].Copy.Item.Id);
        Assert.Contains(afterOne[0].Copy.Conditions, c => c.Condition.Id == "lit");
        Assert.Equal("ash_pile", afterOne[1].Copy.Item.Id);
        Assert.Equal("pitch_torch", afterOne[2].Copy.Item.Id);
        Assert.Empty(afterOne[2].Copy.Conditions);
    }

    private static void WriteTwoFloorUnderworldsStyleFixture(TempModules scratch, bool includeVaultAndExtras = false)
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
        // Minimal valid 1x1 RGBA PNG
        File.WriteAllBytes(
            Path.Combine(scratch.Root, "tiny-art", "token.png"),
            Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
        scratch.Manifest("uw-rules", """
            {
              "format": 1,
              "id": "uw-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "UW Rules",
              "requires": [],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/bridge.ts"] }
            }
            """);
        scratch.Write(Path.Combine("uw-rules", "rules.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "slot", "id": "light", "name": "Light", "kinds": ["light"], "count": 1 },
              { "type": "class", "id": "delver", "name": "Delver", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "stimulus", "id": "fire", "name": "Fire", "default_track": "hp" },
              { "type": "stimulus", "id": "water", "name": "Water" },
              {
                "type": "condition",
                "id": "burning",
                "name": "Burning",
                "slot": "combustion",
                "after_ms": 12000,
                "every_ms": 3000,
                "emit": [{ "stimulus": "fire", "amount": 2, "to": "adjacent" }]
              },
              {
                "type": "condition",
                "id": "lit",
                "name": "Lit",
                "slot": "combustion",
                "after_ms": 60000
              },
              {
                "type": "condition",
                "id": "smoldering_inside",
                "name": "Smoldering Inside",
                "after_ms": 30000,
                "every_ms": 2000,
                "emit": [{ "stimulus": "fire", "amount": 2, "to": "contents" }]
              },
              {
                "type": "condition",
                "id": "flaring_outward",
                "name": "Flaring Outward",
                "after_ms": 30000,
                "every_ms": 2000,
                "emit": [{ "stimulus": "fire", "amount": 2, "to": "container" }]
              },
              {
                "type": "condition",
                "id": "short_spark",
                "name": "Short Spark",
                "after_ms": 6000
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
                "id": "tinder",
                "name": "Tinder",
                "tag": "tinder",
                "catches": [{ "on": "fire", "at_least": 1, "transform_to": "ash_pile" }]
              },
              {
                "type": "material",
                "id": "torch_fuel",
                "name": "Torch Fuel",
                "tag": "torch_fuel",
                "catches": [{ "on": "fire", "at_least": 1, "becomes": "lit" }]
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
                "type": "interaction",
                "id": "pour_oil",
                "verb": "pour",
                "label": "Pour",
                "subject": { "tags": ["oil"] },
                "target": { "tags": ["wood"] },
                "consume_subject": true,
                "operations": [{ "op": "deliver_stimulus", "stimulus": "fire", "amount": 2 }]
              },
              {
                "type": "interaction",
                "id": "douse_lit",
                "verb": "douse",
                "label": "Douse",
                "target": { "condition": "lit" },
                "operations": [{ "op": "deliver_stimulus", "stimulus": "water", "amount": 2 }]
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
                "id": "dry_tinder",
                "name": "Dry Tinder",
                "kind": "gear",
                "cost": 1,
                "currency": "gold",
                "weight": 1,
                "tags": ["tinder"]
              },
              {
                "type": "item",
                "id": "ash_pile",
                "name": "Ash Pile",
                "kind": "gear",
                "cost": 0,
                "currency": "gold",
                "weight": 1
              },
              {
                "type": "item",
                "id": "oil_flask",
                "name": "Oil Flask",
                "kind": "gear",
                "cost": 1,
                "currency": "gold",
                "weight": 1,
                "tags": ["oil"]
              },
              {
                "type": "item",
                "id": "cloth_pouch",
                "name": "Cloth Pouch",
                "kind": "gear",
                "cost": 1,
                "currency": "gold",
                "weight": 1,
                "tags": ["wood"],
                "container": { "spaces": 4 }
              },
              {
                "type": "body",
                "id": "walker",
                "name": "Walker",
                "step_ms": 500
              },
              {
                "type": "monster",
                "id": "goblin",
                "name": "Goblin Scout",
                "tracks": { "hp": "10" },
                "actions": [],
                "xp": 10
              }
            ]
            """);
        scratch.Write(Path.Combine("uw-rules", "scripts", "bridge.ts"), """
            on("stimulus.delivered", (e) => {
              if (e.target_kind !== "tile") return;
              const tac = tactics();
              const same = tac !== null && e.target_area === tac.area;
              const posText = e.pos ? (e.pos.x + "," + e.pos.y + "," + e.pos.z) : "null";
              say("evt=" + e.target_area + "|" + e.target_place + "|" + e.source_place + "|" + posText + "|same=" + same);
              if (!same || !tac || !e.pos) return;
              for (const b of tac.bodies) {
                if (b.party) continue;
                if (b.at.x === e.pos.x && b.at.y === e.pos.y) {
                  op({ op: "apply", creature: b.id, do: { op: "damage", track: "uw-rules:hp", amount: String(e.effective_amount), damage_type: "fire" } });
                }
              }
            });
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
        scratch.Write(Path.Combine("uw-camp", "world.json"), """
            [
              {
                "type": "area",
                "id": "floor_a",
                "name": "Floor A",
                "clock": { "mode": "real_time" },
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
                  { "id": "crate", "name": "Dry Crate", "kind": "prop", "at": [3, 3], "tags": ["wood"] }
                ],
                "entries": { "start": { "at": [2, 3], "facing": "east" } }
              },
              {
                "type": "area",
                "id": "town",
                "name": "Camp Town",
                "map": [
                  "+--+--+--+--+",
                  "|           |",
                  "+  +  +  +  +",
                  "|           |",
                  "+  +  +  +  +",
                  "|           |",
                  "+--+--+--+--+"
                ],
                "objects": [
                  { "id": "town_crate", "name": "Town Crate", "kind": "prop", "at": [3, 2], "tags": ["wood"] }
                ],
                "actors": [
                  { "id": "merchant", "name": "Camp Merchant", "at": [2, 2], "sprite": "tiny-art:token", "movement": "script", "items": ["uw-rules:oil_flask"] }
                ],
                "entries": { "start": { "at": [2, 2], "facing": "east" } }
              },
              {
                "type": "tactics",
                "id": "tac_a",
                "area": "floor_a",
                "bodies": [
                  { "id": "party", "body": "uw-rules:walker", "name": "Party", "party": true },
                  { "id": "scout_a", "body": "uw-rules:walker", "name": "Goblin Scout", "at": [4, 3], "facing": "west", "members": [{ "id": "scout_a", "monster": "uw-rules:goblin" }] }
                ]
              },
              {
                "type": "area",
                "id": "floor_b",
                "name": "Floor B",
                "clock": { "mode": "real_time" },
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
              {
                "type": "event",
                "id": "stairs_evt",
                "kind": "teleport",
                "area": "floor_b",
                "entry": "start"
              },
              {
                "type": "event",
                "id": "go_town_evt",
                "kind": "teleport",
                "area": "town",
                "entry": "start"
              },
              {
                "type": "event",
                "id": "open_vault_evt",
                "kind": "vault",
                "text": "The Vault."
              },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Delver",
                  "levels": [{ "class": "uw-rules:delver", "gain": 20 }],
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "equipment": ["uw-rules:pitch_torch"],
                  "pack": ["uw-rules:pitch_torch"]
                }
              },
              {
                "type": "campaign",
                "id": "uw",
                "name": "UW Test",
                "start": { "area": "floor_a", "entry": "start" },
                "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"]
              }
            ]
            """);
        scratch.Write(Path.Combine("uw-camp", "scripts", "probes.ts"), """
            command("stairs", () => {
              op({ op: "run_event", event: "uw-camp:stairs_evt" });
            });

            command("go-town", () => {
              op({ op: "run_event", event: "uw-camp:go_town_evt" });
            });

            command("open-vault", () => {
              op({ op: "run_event", event: "uw-camp:open_vault_evt" });
            });

            command("ignite-worn-torch", () => {
              const p = slice("party")[0];
              if (!p) return;
              const worn = p.equipment.find(i => i.local_id === "pitch_torch");
              if (!worn) return;
              op({ op: "deliver_stimulus", stimulus: "uw-rules:fire", target: worn.place, amount: 1 });
            });

            command("apply-short-spark", () => {
              const p = slice("party")[0];
              if (!p) return;
              const worn = p.equipment.find(i => i.local_id === "pitch_torch");
              if (!worn) return;
              op({ op: "apply_systemic_condition", condition: "uw-rules:short_spark", target: worn.place });
            });

            command("ignite-pack-torch", () => {
              const pack = slice("pack").items.find(i => i.local_id === "pitch_torch") ?? slice("party")[0]?.pack.find(i => i.local_id === "pitch_torch");
              if (!pack) return;
              op({ op: "deliver_stimulus", stimulus: "uw-rules:fire", target: pack.place, amount: 1 });
            });

            command("probe-pack-torch", () => {
              const pack = slice("pack").items.find(i => i.local_id === "pitch_torch") ?? slice("party")[0]?.pack.find(i => i.local_id === "pitch_torch");
              if (!pack) { say("pack_conds=missing|"); return; }
              const c = systemic_conditions(pack.place).map(x => x.id).join(",");
              say("pack_conds=" + c + "|");
            }, { costs_time: false });

            command("probe-vault-0", () => {
              const c = systemic_conditions("vault:0").map(x => x.id).join(",");
              say("vault_conds=" + c + "|");
            }, { costs_time: false });

            command("ignite-floor-0", () => {
              op({ op: "deliver_stimulus", stimulus: "uw-rules:fire", target: "floor:uw-camp:floor_a@2,3:0", amount: 1 });
            });

            command("char-floor-tinder", () => {
              op({ op: "deliver_stimulus", stimulus: "uw-rules:fire", target: "floor:uw-camp:floor_a@1,3:0", amount: 1 });
            });

            command("probe-actor-item", () => {
              const items = items_in("actor:merchant", "uw-camp:town");
              say("actor_item_exists=" + (items.length > 0) + "|count=" + items.length);
            }, { costs_time: false });

            command("smolder-containers", () => {
              op({ op: "apply_systemic_condition", condition: "uw-rules:smoldering_inside", target: "vault:0" });
              op({ op: "apply_systemic_condition", condition: "uw-rules:smoldering_inside", target: "actoritem:uw-camp:town@merchant:1" });
            });

            command("flare-inner-torches", () => {
              op({ op: "apply_systemic_condition", condition: "uw-rules:flaring_outward", target: "vault:0/0" });
              op({ op: "apply_systemic_condition", condition: "uw-rules:flaring_outward", target: "actoritem:uw-camp:town@merchant:1/0" });
            });

            command("probe-nested-containers", () => {
              const vi = systemic_conditions("vault:0/0").map(x => x.id).join(",");
              const ai = systemic_conditions("actoritem:uw-camp:town@merchant:1/0").map(x => x.id).join(",");
              const vo = systemic_conditions("vault:0").map(x => x.id).join(",");
              const ao = systemic_conditions("actoritem:uw-camp:town@merchant:1").map(x => x.id).join(",");
              say("vault_inner=" + vi + "|actor_inner=" + ai + "|vault_outer=" + vo + "|actor_outer=" + ao);
            }, { costs_time: false });

            command("probe-torches", () => {
              const p = slice("party")[0];
              if (!p) return;
              const worn = p.equipment.find(i => i.local_id === "pitch_torch");
              const pack = slice("pack").items.find(i => i.local_id === "pitch_torch") ?? p.pack.find(i => i.local_id === "pitch_torch");
              if (!worn || !pack) { say("missing worn/pack"); return; }
              const wornConds = systemic_conditions(worn.place).map(c => c.id).join(",");
              const packConds = systemic_conditions(pack.place).map(c => c.id).join(",");
              const verbs = systemic_verbs(worn.place).map(v => v.verb).join(",");
              say("worn_place=" + worn.place + "|worn_conds=" + wornConds + "|pack_conds=" + packConds + "|verbs=" + verbs);
            }, { costs_time: false });

            command("extinguish-worn-torch", () => {
              const p = slice("party")[0];
              if (!p) return;
              const worn = p.equipment.find(i => i.local_id === "pitch_torch");
              if (!worn) return;
              op({ op: "remove_systemic_condition", condition: "uw-rules:lit", target: worn.place });
            });

            command("ignite-stale-place", () => {
              op({ op: "deliver_stimulus", stimulus: "uw-rules:fire", target: "worn:0:light:9", amount: 1 });
            });

            command("ignite-by-text-token", () => {
              op({ op: "deliver_stimulus", stimulus: "uw-rules:fire", target: "crate", amount: 2 });
            });

            command("probe-crate", () => {
              const c = systemic_conditions("crate").map(x => x.id).join(",");
              say("crate_conds=" + c);
            }, { costs_time: false });
            """);
    }
}
