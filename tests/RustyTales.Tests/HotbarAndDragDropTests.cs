using System.Text;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Integration tests for #11734 (`fps_bar` layout preset) and #11736
/// (`HotbarDomain` persistence, CLI commands, `hotbar` projection slice,
/// and generalized `ui-drop` Core + TS script hook dispatch).
/// </summary>
public sealed class HotbarAndDragDropTests
{
    private static string WriteHotbarCampaign(TempModules modules, bool withScript = false)
    {
        Rules.WriteSmallRuleset(modules);
        modules.Module("art", "assets");
        modules.Write("rules/creation.json", """
            { "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }
            """);
        modules.Write("rules/stimuli.json", """
            [
              { "type": "stimulus", "id": "fire", "name": "Fire" }
            ]
            """);
        modules.Write("rules/conditions.json", """
            [
              { "type": "condition", "id": "burning", "name": "Burning", "slot": "thermal" }
            ]
            """);
        modules.Write("rules/materials.json", """
            [
              { "type": "material", "id": "wood", "tag": "wood", "catches": [{ "on": "fire", "at_least": 1, "becomes": "burning" }] }
            ]
            """);
        modules.Write("rules/items.json", """
            [
              { "type": "item", "id": "flint", "name": "Flint", "kind": "gear", "cost": 1, "currency": "gold", "weight": 0.2, "tags": ["igniter"] },
              { "type": "item", "id": "tonic", "name": "Healing Tonic", "kind": "consumable", "cost": 5, "currency": "gold", "weight": 0.2,
                "use": { "target": "ally", "operations": [{ "op": "heal", "track": "hit_points", "amount": "4" }] } }
            ]
            """);
        modules.Write("rules/spells.json", """
            [
              {
                "type": "spell",
                "id": "mend",
                "name": "Mend",
                "lists": { "warrior": 1 },
                "range": "Touch",
                "duration": "Instant",
                "area": "One ally",
                "casting_time": "1 action",
                "description": "Restores 3 HP.",
                "field": {
                  "target": "ally",
                  "operations": [{ "op": "heal", "track": "hit_points", "amount": "3" }]
                }
              }
            ]
            """);
        modules.Write("rules/interactions.json", """
            [
              {
                "type": "interaction",
                "id": "light_wood",
                "verbs": ["use", "light"],
                "subject": { "kind": "item", "tags": ["igniter"] },
                "target": { "tags": ["wood"] },
                "operations": [{ "op": "deliver_stimulus", "stimulus": "fire", "amount": 2, "to": "target" }]
              }
            ]
            """);

        string campaign = modules.Module("tale", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        if (withScript)
        {
            string manifestPath = Path.Combine(campaign, "module.json");
            string manifest = File.ReadAllText(manifestPath);
            int lastBrace = manifest.LastIndexOf('}');
            File.WriteAllText(manifestPath, manifest[..lastBrace] + """  , "scripts": { "files": ["scripts/drops.ts"] } }""");
        }

        modules.Write("tale/skin.json", """
            {
              "type": "skin",
              "id": "doom_hud",
              "name": "Retro FPS Bar",
              "layout": { "preset": "fps_bar" }
            }
            """);
        modules.Write("tale/hall.json", """
            {
              "type": "area",
              "id": "hall",
              "name": "Hall",
              "map": ["+--+--+", "|     |", "+--+--+"],
              "entries": { "in": { "at": [0, 0], "facing": "east" } },
              "objects": [
                { "id": "torch_pile", "name": "Torch Pile", "at": [1, 0], "tags": ["wood"] }
              ]
            }
            """);
        modules.Write("tale/campaign.json", """
            {
              "type": "campaign",
              "id": "tale",
              "name": "Hotbar Tale",
              "start": { "area": "hall", "entry": "in" },
              "party": { "min": 1, "max": 4 },
              "starting_party": ["ada", "brom"],
              "starting_hotbar": [
                { "slot": 1, "kind": "spell", "id": "rules:mend", "member": 1 }
              ]
            }
            """);
        modules.Write("tale/party.json", """
            [
              { "type": "npc", "id": "ada", "character": { "name": "Ada", "creation": "rules:c", "levels": [{ "class": "rules:warrior", "gain": 12 }], "experience": 0,
                "attributes": { "str": 10 }, "tracks": { "hit_points": { "current": 8, "max": 12 } }, "balances": {}, "equipment": [], "pack": ["rules:flint", "rules:tonic"], "spells": ["rules:mend"], "conditions": [] } },
              { "type": "npc", "id": "brom", "character": { "name": "Brom", "creation": "rules:c", "levels": [{ "class": "rules:warrior", "gain": 12 }], "experience": 0,
                "attributes": { "str": 10 }, "tracks": { "hit_points": { "current": 6, "max": 12 } }, "balances": {}, "equipment": [], "pack": [], "conditions": [] } }
            ]
            """);
        return campaign;
    }

    [Fact]
    public void HotbarPersistenceCommandsProjectionAndFpsBarSkinValidateAndRoundTrip()
    {
        using TempModules modules = new();
        string campaign = WriteHotbarCampaign(modules);
        ModuleSet set = ModuleLoader.Load(campaign, []);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics));

        RuleSet rules = set.Rules!;
        Definition skin = rules.Find(DefinitionTypes.Skin, "tale:doom_hud", out _)!;
        Assert.Equal("fps_bar", SkinLayout.ResolvePreset(skin));

        Definition campDef = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campDef, CampaignRunner.StartingParty(rules, campDef)!, seed: 5);
        CampaignRunner runner = new(rules, state);
        ITalesRandom random = DeterministicRandom.Shared;

        runner.Begin(random);

        // starting_hotbar seeded slot 1 -> rules:mend for member 1.
        HotbarState hb = HotbarDomain.StateOf(runner.State.Domains);
        Assert.Equal("rules:mend", hb.SlotsForMember(1)[1].Id);

        // Bind slot 2 -> tonic, swap 1 and 2, select member 2, bind shared slot 1.
        runner.Execute("hotbar bind 2 item rules:tonic 1", random);
        runner.Execute("hotbar swap 1 2 1", random);
        runner.Execute("hotbar select 2", random);
        runner.Execute("hotbar bind shared 1 command status", random);

        Assert.Equal("rules:tonic", hb.SlotsForMember(1)[1].Id);
        Assert.Equal("rules:mend", hb.SlotsForMember(1)[2].Id);
        Assert.Equal(2, hb.ActiveMember);
        Assert.Equal("status", hb.Shared[1].Id);

        // Projection slice exposes active_member, shared, and live member slot counts.
        JsonObject? slice = rules.Domains.Slices.Single(s => s.Key == "hotbar").Project(new CampaignContext(runner, null, []))?.AsObject();
        Assert.NotNull(slice);
        Assert.Equal(2, slice!["active_member"]!.GetValue<int>());
        Assert.Single(slice["shared"]!.AsArray());
        Assert.Equal(2, slice["members"]!.AsArray()[0]!["slots"]!.AsArray().Count);

        // Full save/load round-trip preserves active_member, per-member slots, and shared slots.
        string saved = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadErrors = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "hotbar.save.json", set, loadErrors);
        Assert.NotNull(loaded);
        Assert.Empty(loadErrors);
        HotbarState loadedHb = HotbarDomain.StateOf(loaded!.Domains);
        Assert.Equal(2, loadedHb.ActiveMember);
        Assert.Equal("rules:tonic", loadedHb.SlotsForMember(1)[1].Id);
        Assert.Equal("rules:mend", loadedHb.SlotsForMember(1)[2].Id);
        Assert.Equal("status", loadedHb.Shared[1].Id);

        // Clear slot 2 and verify removal.
        CampaignRunner loadedRunner = new(rules, loaded);
        loadedRunner.Execute("hotbar clear 2 1", random);
        Assert.False(loadedHb.SlotsForMember(1).ContainsKey(2));
    }

    [Fact]
    public void UiDropDispatchesAcrossHotbarPortraitsWorldObjectsGroundAndTypeScriptHooks()
    {
        using TempModules modules = new();
        string campaign = WriteHotbarCampaign(modules, withScript: true);
        modules.Write("tale/scripts/out/drops.js", """
            "use strict";
            hook("ui.drop", function (q) {
                if (q.target_kind === "panel" && q.target_id === "alchemy_pot") {
                    say("Brewed " + q.source_id + " in alchemy_pot!");
                    return "handled";
                }
                return null;
            });
            """);

        ModuleSet set = ModuleLoader.Load(campaign, []);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campDef = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campDef, CampaignRunner.StartingParty(rules, campDef)!, seed: 9);
        CampaignRunner runner = new(rules, state);
        ITalesRandom random = DeterministicRandom.Shared;
        runner.Begin(random);

        // 1. Hotbar drop binds spell to slot 3.
        runner.Execute("ui-drop spell rules:mend hotbar 3 1 -", random);
        Assert.Equal("rules:mend", HotbarDomain.StateOf(runner.State.Domains).SlotsForMember(1)[3].Id);

        // 2. Portrait drop transfers flint from Ada (1) to Brom (2), and casts mend from Ada (1) onto Brom (2)!
        Assert.Empty(runner.State.Party[1].Pack.Copies);
        runner.Execute("ui-drop item rules:flint portrait 2 1 -", random);
        Assert.Single(runner.State.Party[1].Pack.Copies);
        Assert.Equal("rules:flint", runner.State.Party[1].Pack.Copies.First().Item.QualifiedId);

        decimal bromHpBefore = runner.State.Party[1].Tracks["hit_points"].Current!.Value;
        runner.Execute("ui-drop spell rules:mend portrait 2 1 -", random);
        Assert.Equal(bromHpBefore + 3m, runner.State.Party[1].Tracks["hit_points"].Current);

        // 3. World object drop routes directly into #11730 SystemicDomain (`use flint on torch_pile` -> burning)!
        runner.Execute("ui-drop item rules:flint world_object torch_pile 2 -", random);
        Definition burning = rules.Find(DefinitionTypes.Condition, "rules:burning", out _)!;
        string pileKey = $"{runner.State.Area.QualifiedId}@torch_pile";
        Assert.True(runner.State.Features.ObjectStates[pileKey].ActiveConditions.Contains(burning));

        // 4. World ground drop moves tonic onto floor at [1, 0]!
        runner.Execute("ui-drop item rules:tonic world_ground ground 1 - 1 0", random);
        Assert.Contains(runner.State.Features.FloorItems, fi => fi.Copy.Item.QualifiedId == "rules:tonic" && fi.X == 1 && fi.Y == 0);

        // 5. Panel drop invokes TS `hook("ui.drop", ...)` and returns "handled"!
        List<PlayFact> panelFacts = runner.Execute("ui-drop item rules:flint panel alchemy_pot 2 -", random);
        Assert.Contains(panelFacts, f => f.Describe().Contains("Brewed rules:flint in alchemy_pot!", StringComparison.Ordinal));
    }
}
