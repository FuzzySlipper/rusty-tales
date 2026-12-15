using System.Text;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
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

    [Fact]
    public void Hotbar_active_member_replace_on_drop_item_toggle_and_spell_skin_metadata()
    {
        using TempModules modules = new();
        string campaign = WriteHotbarCampaign(modules);

        // Add a second spell with school + tier, an equippable blade, and a skin with HUD chrome + spell_schools.
        modules.Write("rules/extra_spell.json", """
            {
              "type": "spell",
              "id": "firebolt",
              "name": "Firebolt",
              "school": "fire",
              "tier": 1,
              "lists": { "warrior": 1 },
              "range": "60 ft",
              "duration": "Instant",
              "area": "1 creature",
              "casting_time": "1 action",
              "cost": { "hit_points": "2" },
              "field": { "target": "self", "text": "Sparks crackle harmlessly." },
              "description": "Launches a bolt of flame."
            }
            """);
        modules.Write("rules/blade.json", """
            { "type": "item", "id": "blade", "name": "Iron Blade", "kind": "weapon", "cost": 5, "currency": "gold", "weight": 2 }
            """);
        modules.Write("tale/hud_skin.json", """
            {
              "type": "skin",
              "id": "mmx_hud",
              "name": "MMX Cutout",
              "minimap_shape": "circle",
              "hud_backdrop_opacity": 0.85,
              "layout": { "preset": "widescreen_bar" },
              "spell_schools": [
                { "id": "fire", "name": "Fire Magic", "color": "#e06040" },
                { "id": "body", "name": "Body Magic", "color": "#60c070" }
              ]
            }
            """);

        ModuleSet set = ModuleLoader.Load(campaign, []);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campDef = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campDef, CampaignRunner.StartingParty(rules, campDef)!, seed: 11);
        Definition bladeDef = rules.Find(DefinitionTypes.Item, "rules:blade", out _)!;
        Definition fireboltDef = rules.Find(DefinitionTypes.Spell, "rules:firebolt", out _)!;
        CampaignRunner runner = new(rules, state);
        runner.Packs.PackOf(state, state.Party[1]).Add(ItemCopy.Default(bladeDef));
        state.Party[1].Spells.Add(fireboltDef);
        ITalesRandom random = DeterministicRandom.Shared;
        runner.Begin(random);

        // Switch active hotbar to Member 2 (Brom).
        runner.Execute("hotbar select 2", random);
        HotbarState hb = HotbarDomain.StateOf(runner.State.Domains);
        Assert.Equal(2, hb.ActiveMember);

        // Dragging an item from Member 1's pack onto slot 1 (without member prefix) binds to ACTIVE member (2), not SourceMember (1)!
        runner.Execute("ui-drop item rules:tonic hotbar 1 1 -", random);
        Assert.Equal("rules:tonic", hb.SlotsForMember(2)[1].Id);
        Assert.False(hb.SlotsForMember(1).ContainsKey(1) && hb.SlotsForMember(1)[1].Id == "rules:tonic");

        // Dropping onto an ALREADY OCCUPIED slot 1 replaces it on Member 2's hotbar!
        runner.Execute("ui-drop item rules:blade hotbar 2:1 1 -", random);
        Assert.Equal("rules:blade", hb.SlotsForMember(2)[1].Id);

        // Dropping spell onto slot 2 and dragging hotbar:1 -> hotbar 2 swaps them!
        runner.Execute("ui-drop spell rules:firebolt hotbar 2:2 2 -", random);
        Assert.Equal("rules:firebolt", hb.SlotsForMember(2)[2].Id);
        runner.Execute("ui-drop item rules:blade hotbar 2:2 2 hotbar:1", random);
        Assert.Equal("rules:firebolt", hb.SlotsForMember(2)[1].Id);
        Assert.Equal("rules:blade", hb.SlotsForMember(2)[2].Id);

        // Verify hotbar projection reports real SP cost (2) for rules:firebolt!
        JsonObject? slice = rules.Domains.Slices.Single(s => s.Key == "hotbar").Project(new CampaignContext(runner, null, []))?.AsObject();
        Assert.NotNull(slice);
        JsonObject member2Slice = slice!["members"]!.AsArray().Select(n => n!.AsObject()).First(m => m["member"]!.GetValue<int>() == 2);
        JsonObject slot1Slice = member2Slice["slots"]!.AsArray().Select(n => n!.AsObject()).First(s => s["slot"]!.GetValue<int>() == 1);
        Assert.Equal(2.0, slot1Slice["cost"]!.GetValue<double>());

        // Verify `hotbar use 2 2` equips Iron Blade, and calling it again unequips (toggles) it!
        Assert.Empty(state.Party[1].Equipment.Copies);
        runner.Execute("hotbar use 2 2", random);
        Assert.Contains(state.Party[1].Equipment.Copies, c => c.Item == bladeDef);
        runner.Execute("hotbar use 2 2", random);
        Assert.DoesNotContain(state.Party[1].Equipment.Copies, c => c.Item == bladeDef);

        // Verify consumable `hotbar use` drinks tonic for Member 1!
        runner.Execute("hotbar select 1", random);
        runner.Execute("hotbar bind 4 item rules:tonic 1", random);
        decimal adaHpBefore = state.Party[0].Tracks["hit_points"].Current!.Value;
        runner.Execute("hotbar use 4 1", random);
        Assert.True(state.Party[0].Tracks["hit_points"].Current!.Value > adaHpBefore);

        // Verify skin validation rejects invalid hud_backdrop_opacity > 1.
        modules.Write("tale/bad_skin.json", """
            { "type": "skin", "id": "bad_hud", "name": "Bad", "hud_backdrop_opacity": 1.5 }
            """);
        ModuleSet bad = ModuleLoader.Load(campaign, []);
        Assert.False(bad.IsValid);
        Assert.Contains(bad.Diagnostics, d => d.Rule == "skin.hud-backdrop-opacity");
    }

    [Fact]
    public void SkinRightStackAndSculptedHudChromeSlotsValidateAndDocumentInSchema()
    {
        // Den #11752 + #11753: layout.right_stack, minimap_bezel, sculpted flanks, portrait frames, hotbar sockets, and drawer/school backgrounds.
        using TempModules modules = new();
        modules.Module("rules", "ruleset");
        modules.Write("rules/core.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20 },
              { "type": "track", "id": "hp", "name": "HP", "max": "10" },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "array", "array": [10], "default": true }
            ]
            """);

        string artDir = modules.Module("art", "assets");
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(artDir, "ornament.png"));
        modules.Write("art/assets.json", """
            [
              { "type": "asset", "id": "ornament", "media": "image", "file": "ornament.png" },
              { "type": "asset", "id": "socket", "media": "image", "file": "ornament.png" }
            ]
            """);
        modules.Write("art/skin.json", """
            {
              "type": "skin",
              "id": "sculpted",
              "name": "Sculpted Stone",
              "minimap_shape": "circle",
              "minimap_bezel": "ornament",
              "hud_chrome": { "picture": "socket", "slice": 4 },
              "hud_flank_left": "ornament",
              "hud_flank_right": "ornament",
              "hud_center_cap": "ornament",
              "hud_divider": "ornament",
              "portrait_frame": "ornament",
              "portrait_active_frame": "ornament",
              "hotbar_slot": { "picture": "socket", "slice": 4 },
              "hotbar_slot_active": { "picture": "socket", "slice": 4 },
              "spellbook_background": "ornament",
              "inventory_background": "ornament",
              "journal_background": "ornament",
              "spell_schools": [
                { "id": "fire", "name": "Fire", "color": "#e06040", "icon": "ornament", "page": "ornament" }
              ],
              "layout": { "preset": "widescreen_bar", "right_stack": "status_bottom" }
            }
            """);

        string campDir = modules.Module("tale", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        modules.Write("tale/campaign.json", """
            [
              { "type": "campaign", "id": "tale", "name": "Skin Test", "skin": "art:sculpted", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 1 } },
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "in": { "at": [0, 0], "facing": "east" } } }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [modules.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        Definition skinDef = set.Rules!.Find(DefinitionTypes.Skin, "art:sculpted", out _)!;
        Assert.Equal("widescreen_bar", SkinLayout.ResolvePreset(skinDef));
        Assert.Equal("status_bottom", SkinLayout.ResolveRightStack(skinDef));

        // Schema documents right_stack and new chrome slots.
        StringWriter schemaOut = new();
        Assert.Equal(0, RustyTales.Cli.TalesCli.Run(["schema", "skin"], schemaOut, Rules.RepositoryRoot));
        string schemaText = schemaOut.ToString();
        Assert.Contains("right_stack", schemaText, StringComparison.Ordinal);
        Assert.Contains("hud_flank_left", schemaText, StringComparison.Ordinal);
        Assert.Contains("hud_flank_right", schemaText, StringComparison.Ordinal);
        Assert.Contains("minimap_bezel", schemaText, StringComparison.Ordinal);
        Assert.Contains("portrait_frame", schemaText, StringComparison.Ordinal);
        Assert.Contains("hotbar_slot", schemaText, StringComparison.Ordinal);
        Assert.Contains("spellbook_background", schemaText, StringComparison.Ordinal);

        // Invalid hotbar_slot slice is rejected.
        modules.Write("art/bad_slice.json", """
            { "type": "skin", "id": "bad_slice", "name": "Bad Slice", "hotbar_slot": { "picture": "socket", "slice": 99 } }
            """);
        ModuleSet badSlice = ModuleLoader.Load(campDir, [modules.Root]);
        Assert.False(badSlice.IsValid);
        Assert.Contains(badSlice.Diagnostics, d => d.Rule == "skin.slice");
    }
}
