using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// End-to-end seeded tests for Den #11730 structured systemic interactions:
/// stimuli, materials with threshold bands and accumulation, cross-holder
/// conditions (creatures, objects, items in containers, tiles) with exclusive
/// slots, condition-owned lighting, cross-area due-time clock emissions &amp;
/// jumps, save/load persistence, Catala-style declared overrides, validation
/// invariants, CLI explain/matrix introspection, and typed TS handlers.
/// </summary>
public sealed class SystemicInteractionTests
{
    private static (ModuleSet Set, CampaignRunner Runner) Start(string campaignDir, ulong seed = 7)
    {
        ModuleSet set = ModuleLoader.Load(campaignDir, []);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed);
        return (set, new CampaignRunner(rules, state));
    }

    private static (int Code, string Output) Tales(TempModules modules, params string[] args)
    {
        using StringWriter output = new();
        int code = TalesCli.Run(args, output, modules.Root);
        return (code, output.ToString());
    }

    /// <summary>Writes the shared Fire/Water/Smoke/Baking ruleset used by Fixtures 1 and 2.</summary>
    private static string WriteChemistryCampaign(TempModules modules, bool withSecondArea = false, bool withScript = false)
    {
        Rules.WriteSmallRuleset(modules);
        modules.Module("art", "assets");
        modules.Write("rules/creation.json", """
            { "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }
            """);

        // 1. Declared stimuli in the ruleset module.
        modules.Write("rules/stimuli.json", """
            [
              { "type": "stimulus", "id": "fire", "name": "Fire", "default_track": "hit_points" },
              { "type": "stimulus", "id": "water", "name": "Water" },
              { "type": "stimulus", "id": "smoke", "name": "Smoke" }
            ]
            """);

        // 2. Systemic conditions across creatures, objects, items, and tiles.
        modules.Write("rules/conditions.json", """
            [
              {
                "type": "condition",
                "id": "soaked",
                "name": "Soaked",
                "slot": "thermal",
                "modifiers": [
                  { "damage_type": "fire", "multiplier": "0.5" }
                ],
                "ends": [
                  { "on": "fire", "at_least": 0.5 }
                ]
              },
              {
                "type": "condition",
                "id": "burning",
                "name": "Burning",
                "slot": "thermal",
                "light_radius": 3,
                "every_seconds": 10,
                "after_seconds": 35,
                "emit": [
                  { "stimulus": "fire", "amount": 2, "to": "adjacent" },
                  { "stimulus": "smoke", "amount": 1, "to": "cell" }
                ],
                "ends": [
                  { "on": "water", "at_least": 1 }
                ],
                "on_expire": {
                  "becomes": "charred"
                }
              },
              {
                "type": "condition",
                "id": "oven_lit",
                "name": "Lit Oven",
                "slot": "thermal",
                "light_radius": 2,
                "every_minutes": 2,
                "emit": [
                  { "stimulus": "fire", "amount": 2, "to": "contents" }
                ],
                "ends": [
                  { "on": "water", "at_least": 1 }
                ]
              },
              {
                "type": "condition",
                "id": "smoky",
                "name": "Smoky",
                "slot": "air",
                "after_seconds": 60
              },
              {
                "type": "condition",
                "id": "charred",
                "name": "Charred",
                "slot": "thermal"
              },
              {
                "type": "condition",
                "id": "baking",
                "name": "Baking",
                "slot": "cooking"
              }
            ]
            """);

        // 3. Materials with threshold bands and accumulation.
        modules.Write("rules/materials.json", """
            [
              {
                "type": "material",
                "id": "wood",
                "name": "Wood",
                "tag": "wood",
                "catches": [
                  { "on": "fire", "at_least": 1, "becomes": "burning" },
                  { "on": "water", "at_least": 1, "becomes": "soaked" }
                ]
              },
              {
                "type": "material",
                "id": "air_space",
                "name": "Open Air Tile",
                "tag": "air_space",
                "catches": [
                  { "on": "smoke", "at_least": 1, "becomes": "smoky" },
                  { "on": "fire", "at_least": 2, "becomes": "burning" }
                ]
              },
              {
                "type": "material",
                "id": "dough_mat",
                "name": "Raw Dough",
                "tag": "dough",
                "catches": [
                  { "on": "fire", "at_least": 1, "accumulate": "baking", "value": "progress", "at": 10, "transform_to": "rules:bread" },
                  { "on": "fire", "at_least": 6, "transform_to": "rules:burnt_dough" }
                ]
              },
              {
                "type": "material",
                "id": "bread_mat",
                "name": "Baked Bread",
                "tag": "baked_bread",
                "catches": [
                  { "on": "fire", "at_least": 1, "accumulate": "baking", "value": "char", "at": 4, "transform_to": "rules:burnt_bread" }
                ]
              }
            ]
            """);

        // 4. Items + a fire spell sharing the declared `fire` stimulus.
        modules.Write("rules/items.json", """
            [
              { "type": "item", "id": "flint", "name": "Flint", "kind": "gear", "cost": 1, "currency": "gold", "weight": 0.1, "tags": ["igniter"] },
              { "type": "item", "id": "waterskin", "name": "Waterskin", "kind": "gear", "cost": 1, "currency": "gold", "weight": 1, "tags": ["water_source"] },
              { "type": "item", "id": "raw_dough", "name": "Raw Dough", "kind": "gear", "cost": 1, "currency": "gold", "weight": 0.5, "tags": ["dough", "bakeable"] },
              { "type": "item", "id": "bread", "name": "Bread", "kind": "gear", "cost": 2, "currency": "gold", "weight": 0.5, "tags": ["baked_bread"] },
              { "type": "item", "id": "burnt_dough", "name": "Burnt Dough", "kind": "gear", "cost": 0, "currency": "gold", "weight": 0.5, "tags": ["ruined"] },
              { "type": "item", "id": "burnt_bread", "name": "Burnt Bread", "kind": "gear", "cost": 0, "currency": "gold", "weight": 0.5, "tags": ["ruined"] }
            ]
            """);

        modules.Write("rules/spells.json", """
            [
              {
                "type": "spell",
                "id": "fire_spark",
                "name": "Fire Spark",
                "lists": { "warrior": 1 },
                "range": "Self",
                "duration": "Instant",
                "area": "Self",
                "casting_time": "1 action",
                "description": "A burst of fire that damages and dries the target.",
                "field": {
                  "target": "self",
                  "operations": [
                    { "op": "damage", "track": "hit_points", "damage_type": "fire", "amount": "4" }
                  ]
                }
              }
            ]
            """);

        // 5. Authored interaction verb rules.
        modules.Write("rules/interactions.json", """
            [
              {
                "type": "interaction",
                "id": "light_wood_with_flint",
                "verbs": ["light", "use"],
                "subject": { "kind": "item", "tags": ["igniter"] },
                "target": { "tags": ["wood"] },
                "text": "{actor.name} strikes {subject.name} against {target.name}.",
                "operations": [
                  { "op": "deliver_stimulus", "stimulus": "fire", "amount": 1, "to": "target" }
                ]
              },
              {
                "type": "interaction",
                "id": "douse_with_water",
                "verbs": ["douse", "pour", "use"],
                "subject": { "kind": "item", "tags": ["water_source"] },
                "target": { "tags": ["wood"] },
                "text": "{actor.name} splashes {subject.name} onto {target.name}.",
                "operations": [
                  { "op": "deliver_stimulus", "stimulus": "water", "amount": 2, "to": "target" }
                ]
              },
              {
                "type": "interaction",
                "id": "put_bakeable_in_oven",
                "verbs": ["put"],
                "subject": { "kind": "item", "tags": ["bakeable"] },
                "target": { "kind": "object", "tags": ["oven"] },
                "text": "{actor.name} slides {subject.name} into {target.name}.",
                "operations": [
                  { "op": "put_in_container" }
                ]
              },
              {
                "type": "interaction",
                "id": "light_oven",
                "verbs": ["light"],
                "target": { "kind": "object", "tags": ["oven"] },
                "text": "The oven hearth roars to life.",
                "operations": [
                  { "op": "apply_condition", "condition": "oven_lit", "to": "target" }
                ]
              },
              {
                "type": "interaction",
                "id": "douse_oven",
                "verbs": ["douse"],
                "target": { "kind": "object", "tags": ["oven"] },
                "text": "Steam hisses as the oven goes dark.",
                "operations": [
                  { "op": "deliver_stimulus", "stimulus": "water", "amount": 2, "to": "target" }
                ]
              }
            ]
            """);

        string campaign = modules.Module("tale", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        if (withScript)
        {
            string manifestPath = Path.Combine(campaign, "module.json");
            string manifest = File.ReadAllText(manifestPath);
            int lastBrace = manifest.LastIndexOf('}');
            File.WriteAllText(manifestPath, manifest[..lastBrace] + """  , "scripts": { "files": ["scripts/sys.ts"] } }""");
        }

        string artDir = Path.Combine(modules.Root, "art");
        File.WriteAllBytes(Path.Combine(artDir, "tiles.png"), SolidPng(32, 16, 120, 120, 100));
        modules.Write("art/assets.json", """
            { "type": "asset", "id": "tile_sheet", "media": "sheet", "file": "tiles.png", "frame_size": [16, 16] }
            """);

        modules.Write("tale/tileset.json", """
            {
              "type": "tileset",
              "id": "barn_tiles",
              "name": "Barn Tiles",
              "sheet": "art:tile_sheet",
              "tiles": {
                ".": { "name": "Floor", "passable": true, "tile": 0, "tags": ["air_space"] },
                "#": { "name": "Wall", "passable": false, "blocks_sight": true, "tile": 1 }
              }
            }
            """);

        modules.Write("tale/barn.json", """
            {
              "type": "area",
              "id": "barn",
              "name": "Old Barn",
              "view": "overhead",
              "clock": { "mode": "real_time" },
              "tilemap": {
                "tileset": "barn_tiles",
                "layers": [[
                  "#####",
                  "#...#",
                  "#...#",
                  "#####"
                ]]
              },
              "lighting": {
                "ambient": "0.1",
                "light_radius": "1",
                "torch_radius": "3"
              },
              "entries": { "in": { "at": [1, 1], "facing": "east" } },
              "objects": [
                { "id": "haystack", "name": "Haystack", "at": [2, 1], "tags": ["wood"], "conditions": ["rules:soaked"] },
                { "id": "beam", "name": "Timber Beam", "at": [3, 1], "tags": ["wood"] },
                { "id": "oven", "name": "Baker Oven", "at": [1, 2], "tags": ["oven"] }
              ]
            }
            """);

        if (withSecondArea)
        {
            modules.Write("tale/courtyard.json", """
                {
                  "type": "area",
                  "id": "courtyard",
                  "name": "Courtyard",
                  "view": "overhead",
                  "tilemap": {
                    "tileset": "barn_tiles",
                    "layers": [[
                      "####",
                      "#..#",
                      "####"
                    ]]
                  },
                  "entries": { "in": { "at": [1, 1], "facing": "south" } }
                }
                """);
        }

        modules.Write("tale/campaign.json", """
            {
              "type": "campaign",
              "id": "tale",
              "name": "Chemistry Tale",
              "start": { "area": "barn", "entry": "in" },
              "party": { "min": 1, "max": 4 },
              "starting_party": ["hero"],
              "clock": { "step_ms": 1000 }
            }
            """);

        modules.Write("tale/hero.json", """
            {
              "type": "npc",
              "id": "hero",
              "character": {
                "name": "Hero",
                "creation": "rules:c",
                "levels": [{ "class": "rules:warrior", "gain": 20 }],
                "experience": 0,
                "attributes": { "str": 10 },
                "tracks": { "hit_points": { "current": 20, "max": 20 } },
                "balances": {},
                "equipment": [],
                "pack": ["rules:flint", "rules:waterskin", "rules:raw_dough"],
                "spells": ["rules:fire_spark"],
                "conditions": ["rules:soaked"]
              }
            }
            """);

        return campaign;
    }

    [Fact]
    public void FireWaterChemistryAcrossCreaturesObjectsAndTiles()
    {
        using TempModules modules = new();
        string campaign = WriteChemistryCampaign(modules);
        (_, CampaignRunner runner) = Start(campaign);
        ITalesRandom random = DeterministicRandom.Shared;

        runner.Begin(random);
        string barnId = runner.State.Area.QualifiedId;
        string hayKey = $"{barnId}@haystack";
        string beamKey = $"{barnId}@beam";
        Definition soaked = runner.Rules.Find(DefinitionTypes.Condition, "rules:soaked", out _)!;
        Definition burning = runner.Rules.Find(DefinitionTypes.Condition, "rules:burning", out _)!;
        Definition charred = runner.Rules.Find(DefinitionTypes.Condition, "rules:charred", out _)!;
        Definition smoky = runner.Rules.Find(DefinitionTypes.Condition, "rules:smoky", out _)!;

        // Initial authored object condition `rules:soaked` was seeded on haystack.
        Assert.True(runner.State.Features.ObjectStates[hayKey].ActiveConditions.Contains(soaked));
        Assert.Equal(1, runner.Lighting.EvaluateLighting().EffectiveRadius);

        // 1. First flint strike delivers 1 fire -> AdjustStimulus preserves 0.5 (does NOT floor to 0!) and dries `soaked`.
        List<PlayFact> strike1 = runner.Execute("use flint on haystack", random);
        StimulusDeliveredFact? stimFact1 = strike1.OfType<StimulusDeliveredFact>().FirstOrDefault();
        Assert.NotNull(stimFact1);
        Assert.Equal(1m, stimFact1!.RawAmount);
        Assert.Equal(0.5m, stimFact1.EffectiveAmount);
        Assert.False(runner.State.Features.ObjectStates[hayKey].ActiveConditions.Contains(soaked));
        Assert.False(runner.State.Features.ObjectStates[hayKey].ActiveConditions.Contains(burning));

        // 2. Second flint strike delivers 1 fire to dry wood -> catches `burning` (exclusive slot "thermal"),
        // syncs WorldObjectState.Lit = true and raises Lighting.EffectiveRadius to 3.
        List<PlayFact> strike2 = runner.Execute("light haystack with flint", random);
        Assert.Contains(strike2.OfType<ConditionTransitionFact>(), f => f.ToCondition == burning.QualifiedId);
        Assert.True(runner.State.Features.ObjectStates[hayKey].ActiveConditions.Contains(burning));
        Assert.Equal(true, runner.State.Features.ObjectStates[hayKey].Lit);
        Assert.Equal(3, runner.Lighting.EvaluateLighting().EffectiveRadius);
        // Zero in-action cascade: adjacent beam is NOT burning yet until the clock ticks!
        Assert.False(runner.State.Features.ObjectStates.TryGetValue(beamKey, out WorldObjectState? beamBefore) && beamBefore.ActiveConditions.Contains(burning));

        // 3. Advance clock 10 seconds -> burning emits fire to adjacent (beam + neighbor tiles) and smoke to cell (2,1).
        runner.Execute("wait 10s", random);
        Assert.True(runner.State.Features.ObjectStates[beamKey].ActiveConditions.Contains(burning));
        string hayTileKey = $"{barnId}@2,1";
        Assert.True(runner.State.Features.TileConditions[hayTileKey].Contains(smoky));

        // Systemic projection slice reports active tile, object, and party conditions.
        JsonObject? systemicSlice = runner.Rules.Domains.Slices.Single(s => s.Key == "systemic").Project(new CampaignContext(runner, null, []))?.AsObject();
        Assert.NotNull(systemicSlice);
        Assert.True(systemicSlice!["tiles"]!.AsArray().Count >= 1);
        Assert.True(systemicSlice["objects"]!.AsArray().Count >= 2);

        // 4. Dousing beam removes burning and clears condition-owned Lit flag.
        runner.Execute("douse beam with waterskin", random);
        Assert.False(runner.State.Features.ObjectStates[beamKey].ActiveConditions.Contains(burning));
        Assert.Equal(false, runner.State.Features.ObjectStates[beamKey].Lit);

        // 5. Advance 30 more seconds -> haystack's burning expires at 35s and transitions via on_expire to charred.
        runner.Execute("wait 30s", random);
        Assert.False(runner.State.Features.ObjectStates[hayKey].ActiveConditions.Contains(burning));
        Assert.True(runner.State.Features.ObjectStates[hayKey].ActiveConditions.Contains(charred));

        // 6. Creature spell unification: Hero stood at (1,1) adjacent to haystack (2,1), so radiant fire ticks
        // already dried Hero AND dealt `default_track: hit_points` damage. Re-applying `soaked` and casting
        // `fire_spark` (4 fire) halves HP damage to 2 (floored) AND routes through DeliverStimulus to dry `soaked`!
        Character hero = runner.State.Party[0];
        Assert.False(hero.ActiveConditions.Contains(soaked));
        decimal hpBefore = hero.Tracks["hit_points"].Current!.Value;
        Assert.True(hpBefore < 20m);
        hero.ActiveConditions.Apply(soaked);
        Assert.True(hero.ActiveConditions.Contains(soaked));
        List<PlayFact> castFacts = runner.Execute("cast Hero fire_spark", random);
        Assert.Contains(castFacts.OfType<SceneDamageFact>(), f => f.Amount == 2m);
        Assert.Equal(hpBefore - 2m, hero.Tracks["hit_points"].Current);
        Assert.False(hero.ActiveConditions.Contains(soaked));
    }

    [Fact]
    public void UltimaBreadBakingWithQuenchCrossAreaClockJumpAndSaveLoad()
    {
        using TempModules modules = new();
        string campaign = WriteChemistryCampaign(modules, withSecondArea: true);
        (ModuleSet set, CampaignRunner runner) = Start(campaign);
        ITalesRandom random = DeterministicRandom.Shared;

        runner.Begin(random);
        string barnId = runner.State.Area.QualifiedId;
        string ovenKey = $"{barnId}@oven";
        Definition baking = runner.Rules.Find(DefinitionTypes.Condition, "rules:baking", out _)!;
        Definition bread = runner.Rules.Find(DefinitionTypes.Item, "rules:bread", out _)!;
        Definition burntBread = runner.Rules.Find(DefinitionTypes.Item, "rules:burnt_bread", out _)!;
        Definition burntDough = runner.Rules.Find(DefinitionTypes.Item, "rules:burnt_dough", out _)!;

        // 1. Put raw_dough into oven container and light the oven.
        List<PlayFact> putFacts = runner.Execute("put raw_dough in oven", random);
        Assert.DoesNotContain(putFacts, f => f is RefusedFact);
        WorldObjectState ovenState = runner.State.Features.ObjectStates[ovenKey];
        Assert.NotNull(ovenState.Contents);
        Assert.Single(ovenState.Contents!);
        Assert.Equal("rules:raw_dough", ovenState.Contents![0].Item.QualifiedId);

        runner.Execute("light oven", random);
        Assert.Equal(true, ovenState.Lit);

        // 2. Advance 6 minutes (3 ticks at 2m, 4m, 6m -> 3 * 2 = 6 / 10 baking progress).
        runner.Execute("wait 6m", random);
        ItemCopy midDough = ovenState.Contents![0];
        Assert.Equal("rules:raw_dough", midDough.Item.QualifiedId);
        ActiveCondition? bakeCond = midDough.Conditions.FirstOrDefault(c => c.Condition == baking);
        Assert.NotNull(bakeCond);
        Assert.Equal(6m, bakeCond!.Values["progress"]);

        // 3. Quench oven and wait 10 minutes -> baking progress MUST stay paused at 6/10!
        runner.Execute("douse oven", random);
        Assert.Equal(false, ovenState.Lit);
        runner.Execute("wait 10m", random);
        Assert.Equal("rules:raw_dough", ovenState.Contents![0].Item.QualifiedId);
        Assert.Equal(6m, ovenState.Contents![0].Conditions.First(c => c.Condition == baking).Values["progress"]);

        // 4. Relight oven, then save and reload mid-bake!
        runner.Execute("light oven", random);
        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadProblems = [];
        CampaignState? reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "bake.save.json", set, loadProblems);
        Assert.NotNull(reloaded);
        Assert.Empty(loadProblems);
        CampaignRunner loadedRunner = new(runner.Rules, reloaded!);
        WorldObjectState loadedOven = loadedRunner.State.Features.ObjectStates[ovenKey];
        Assert.NotNull(loadedOven.Contents);
        Assert.Single(loadedOven.Contents!);
        Assert.Equal(6m, loadedOven.Contents![0].Conditions.First(c => c.Condition == baking).Values["progress"]);

        // 5. Move party to a DIFFERENT area (`courtyard`) and jump clock 4 minutes:
        // cross-area ConditionClockIndex must still fire the barn oven and finish baking dough -> bread!
        loadedRunner.State.Area = loadedRunner.Rules.Find(DefinitionTypes.Area, "tale:courtyard", out _)!;
        loadedRunner.State.X = 1;
        loadedRunner.State.Y = 1;
        loadedRunner.Execute("wait 4m", random);
        Assert.Equal(bread, loadedOven.Contents![0].Item);

        // 6. Wait 4 more minutes while still in courtyard -> bread accumulates 4 char and transforms to burnt_bread!
        loadedRunner.Execute("wait 4m", random);
        Assert.Equal(burntBread, loadedOven.Contents![0].Item);

        // 7. Threshold bands test: blasting fresh raw_dough with fire = 6 hits the higher band (at_least: 6)
        // and immediately transforms it to burnt_dough instead of accumulating baking!
        loadedRunner.State.Inventory.Add(loadedRunner.Rules.Find(DefinitionTypes.Item, "rules:raw_dough", out _)!);
        List<PlayFact> blastFacts = loadedRunner.Execute("deliver fire 6 raw_dough", random);
        Assert.DoesNotContain(blastFacts, f => f is RefusedFact);
        Assert.Contains(loadedRunner.State.Inventory.Copies, c => c.Item == burntDough);
    }

    [Fact]
    public void ValidationEnforcesCatalaOverridesThresholdBandsAndCreatureModifierRoots()
    {
        // A. Undeclared interaction overlap fails with specificity lint hint; declaring overrides passes.
        using (TempModules modules = new())
        {
            string campaign = WriteChemistryCampaign(modules);
            modules.Write("tale/overlap.json", """
                {
                  "type": "interaction",
                  "id": "special_haystack_light",
                  "verbs": ["light"],
                  "subject": { "kind": "item", "tags": ["igniter"] },
                  "target": { "id": "haystack", "tags": ["wood"] },
                  "text": "The dry hay catches in a flash!"
                }
                """);
            ModuleSet invalid = ModuleLoader.Load(campaign, []);
            Assert.False(invalid.IsValid);
            Assert.Contains(invalid.Diagnostics, d => d.Rule == "interaction.overlap" && d.Message.Contains("overrides", StringComparison.Ordinal));

            // Adding declared `overrides` resolves the overlap cleanly.
            modules.Write("tale/overlap.json", """
                {
                  "type": "interaction",
                  "id": "special_haystack_light",
                  "verbs": ["light"],
                  "subject": { "kind": "item", "tags": ["igniter"] },
                  "target": { "id": "haystack", "tags": ["wood"] },
                  "overrides": ["rules:light_wood_with_flint"],
                  "text": "The dry hay catches in a flash!"
                }
                """);
            ModuleSet valid = ModuleLoader.Load(campaign, []);
            Assert.True(valid.IsValid, string.Join("\n", valid.Diagnostics));

            // CLI `tales interact explain` shows winner + overridden candidate.
            (int code, string explainJson) = Tales(modules, "interact", "explain", campaign, "--verb", "light", "--subject", "flint", "--target", "haystack", "--json");
            Assert.Equal(0, code);
            using JsonDocument doc = JsonDocument.Parse(explainJson);
            Assert.Equal("tale:special_haystack_light", doc.RootElement.GetProperty("winner").GetString());
            Assert.Contains(doc.RootElement.GetProperty("candidates").EnumerateArray(),
                c => c.GetProperty("rule_id").GetString() == "rules:light_wood_with_flint" && c.GetProperty("overridden").GetBoolean());

            // CLI `tales interact matrix` reports stimuli x rows with blank cells explicitly visible.
            (int matCode, string matText) = Tales(modules, "interact", "matrix", campaign);
            Assert.Equal(0, matCode);
            Assert.Contains("Interaction Matrix:", matText, StringComparison.Ordinal);
            Assert.Contains("blank cells", matText, StringComparison.Ordinal);
            Assert.Contains("material:rules:wood", matText, StringComparison.Ordinal);
            Assert.Contains(".", matText, StringComparison.Ordinal);
        }

        // B. Override cycle, duplicate threshold, creature-only modifier on material condition, co-occurring material overlap, and campaign stimulus are all rejected.
        using (TempModules modules = new())
        {
            string campaign = WriteChemistryCampaign(modules);
            modules.Write("tale/bad.json", """
                [
                  { "type": "stimulus", "id": "illegal_campaign_stim", "name": "Bad" },
                  {
                    "type": "interaction",
                    "id": "cyc_a",
                    "verbs": ["poke"],
                    "target": { "tags": ["wood"] },
                    "overrides": ["tale:cyc_b"]
                  },
                  {
                    "type": "interaction",
                    "id": "cyc_b",
                    "verbs": ["poke"],
                    "target": { "tags": ["wood"] },
                    "overrides": ["tale:cyc_a"]
                  }
                ]
                """);
            modules.Write("rules/bad_rules.json", """
                [
                  {
                    "type": "condition",
                    "id": "bad_mat_cond",
                    "name": "Bad Material Cond",
                    "slot": "thermal",
                    "modifiers": [{ "stat": "str", "value": "self.str" }],
                    "ends": [
                      { "on": "water", "at_least": 1 },
                      { "on": "water", "at_least": 1 }
                    ]
                  },
                  {
                    "type": "material",
                    "id": "dup_mat",
                    "name": "Dup Mat",
                    "tag": "dup_tag",
                    "catches": [
                      { "on": "fire", "at_least": 2, "becomes": "bad_mat_cond" },
                      { "on": "fire", "at_least": 2, "becomes": "burning" }
                    ]
                  },
                  {
                    "type": "material",
                    "id": "oil_mat",
                    "name": "Oil",
                    "tag": "oily",
                    "catches": [
                      { "on": "fire", "at_least": 1, "becomes": "burning" }
                    ]
                  },
                  {
                    "type": "item",
                    "id": "oily_plank",
                    "name": "Oily Plank",
                    "kind": "gear",
                    "cost": 1,
                    "currency": "gold",
                    "weight": 1,
                    "tags": ["wood", "oily"]
                  }
                ]
                """);

            ModuleSet bad = ModuleLoader.Load(campaign, []);
            Assert.False(bad.IsValid);
            Assert.Contains(bad.Diagnostics, d => d.Rule == "stimulus.module-kind");
            Assert.Contains(bad.Diagnostics, d => d.Rule == "interaction.override-cycle");
            Assert.Contains(bad.Diagnostics, d => d.Rule == "condition.duplicate-threshold");
            Assert.Contains(bad.Diagnostics, d => d.Rule == "condition.non-creature-modifier");
            Assert.Contains(bad.Diagnostics, d => d.Rule == "material.duplicate-threshold");
            Assert.Contains(bad.Diagnostics, d => d.Rule == "material.overlap");
        }
    }

    [Fact]
    public void LoweredInlineVerbsAndTypeScriptInteractionHandlersWorkEndToEnd()
    {
        using TempModules modules = new();
        string campaign = WriteChemistryCampaign(modules, withScript: true);

        // Add an inline verb on an object + a JSON interaction rule backed by a TS handler.
        modules.Write("tale/extra.json", """
            {
              "type": "interaction",
              "id": "inspect_magic_oven",
              "verbs": ["study"],
              "target": { "kind": "object", "tags": ["oven"] },
              "handler": "tale:study_oven"
            }
            """);

        // Pre-compiled JS matching Tales' script contract (same output tsc produces).
        modules.Write("tale/scripts/out/sys.js", """
            "use strict";
            hook("interaction.handle", function (q) {
                if (q.handler === "tale:study_oven") {
                    op({ op: "apply_systemic_condition", condition: "rules:oven_lit", target: q.target });
                    var conds = systemic_conditions(q.target);
                    return "Script lit " + q.target + " (conditions: " + conds.length + ")";
                }
                return null;
            });
            """);

        // Also add an inline verb on haystack in barn.json to verify `inline:<area>:<object>:<verb>` lowering.
        string barnPath = Path.Combine(campaign, "barn.json");
        string barnText = File.ReadAllText(barnPath).Replace(
            """{ "id": "haystack", "name": "Haystack", "at": [2, 1], "tags": ["wood"], "conditions": ["rules:soaked"] }""",
            """{ "id": "haystack", "name": "Haystack", "at": [2, 1], "tags": ["wood"], "conditions": ["rules:soaked"], "verbs": [{ "verb": "sniff", "text": "It smells like damp straw." }] }""",
            StringComparison.Ordinal);
        File.WriteAllText(barnPath, barnText);

        // Verify `tales interact explain` surfaces the lowered inline verb group ID.
        (int code, string explainOut) = Tales(modules, "interact", "explain", campaign, "--verb", "sniff", "--target", "haystack", "--json");
        Assert.Equal(0, code);
        Assert.Contains("inline:tale:barn:haystack:sniff", explainOut, StringComparison.Ordinal);

        // Execute the TS-backed `study oven` verb: first call queues apply_systemic_condition (`oven_lit`)
        // (committed after hook returns, so pre-commit query sees 0), and second call observes the active condition (1)!
        (_, CampaignRunner runner) = Start(campaign);
        ITalesRandom random = DeterministicRandom.Shared;
        runner.Begin(random);

        List<PlayFact> studyFacts1 = runner.Execute("study oven", random);
        Assert.Contains(studyFacts1.OfType<TextFact>(), f => f.Text.Contains("Script lit oven (conditions: 0)", StringComparison.Ordinal));
        string ovenKey = $"{runner.State.Area.QualifiedId}@oven";
        Assert.Equal(true, runner.State.Features.ObjectStates[ovenKey].Lit);

        List<PlayFact> studyFacts2 = runner.Execute("study oven", random);
        Assert.Contains(studyFacts2.OfType<TextFact>(), f => f.Text.Contains("Script lit oven (conditions: 1)", StringComparison.Ordinal));
    }

    private static byte[] SolidPng(int width, int height, byte r, byte g, byte b)
    {
        using MemoryStream raw = new();
        for (int y = 0; y < height; y++)
        {
            raw.WriteByte(0);
            for (int x = 0; x < width; x++)
            {
                raw.Write([r, g, b, 255]);
            }
        }

        using MemoryStream compressed = new();
        using (ZLibStream zlib = new(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            raw.Position = 0;
            raw.CopyTo(zlib);
        }

        using MemoryStream png = new();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        WriteChunk(png, "IHDR", [
            (byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width,
            (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height,
            8, 6, 0, 0, 0,
        ]);
        WriteChunk(png, "IDAT", compressed.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream dst, string type, byte[] data)
    {
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        dst.Write([(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length]);
        dst.Write(typeBytes);
        dst.Write(data);
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in typeBytes.Concat(data))
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        crc ^= 0xFFFFFFFFu;
        dst.Write([(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc]);
    }
}
