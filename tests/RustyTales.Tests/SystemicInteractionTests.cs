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
        List<PlayFact> blastFacts = SystemicDomain.DeliverStimulusDebug(loadedRunner, "fire", 6m, "raw_dough", random);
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

    [Fact]
    public void RealTimeStepDoesNotInjectSixtySecondsIntoSystemicClock()
    {
        // Den #11737: moving in a real_time area must NOT inject 60s of game time per step.
        using TempModules modules = new();
        string campaign = WriteChemistryCampaign(modules);

        (_, CampaignRunner runner) = Start(campaign);
        ITalesRandom random = DeterministicRandom.Shared;
        runner.Begin(random);
        Definition burning = runner.Rules.Find(DefinitionTypes.Condition, "rules:burning", out _)!;

        // Ignite tile 1,1 (burning emits every 10s, expires at 35s).
        SystemicDomain.DeliverStimulusDebug(runner, "fire", 2m, "tile:1,1", random);
        Assert.Equal(0L, runner.State.Time.GameMs);

        // Step east in real_time mode: GameMs must NOT jump by 60_000 ms and burning must NOT expire/spread.
        List<PlayFact> step1 = runner.Execute("east", random);
        Assert.DoesNotContain(step1.OfType<RefusedFact>(), _ => true);
        Assert.Equal(0L, runner.State.Time.GameMs);
        Assert.DoesNotContain(step1.OfType<StimulusDeliveredFact>(), _ => true);
        Assert.True(runner.State.Features.TileConditions[$"{runner.State.Area.QualifiedId}@1,1"].Contains(burning));

        // Advancing real-time clock by 11s DOES fire the 10s periodic emission cleanly.
        List<PlayFact> tickFacts = runner.Execute("wait 11s", random);
        Assert.Contains(tickFacts.OfType<StimulusDeliveredFact>(), f => f.Stimulus == "rules:fire");
    }

    [Fact]
    public void InteractionSetVarEventRemoveObjectAndTransformedObjectReResolution()
    {
        // Den #11738: declared set_var, event, remove_object ops + re-resolving transformed AreaObject name/tags.
        using TempModules modules = new();
        string campaign = WriteChemistryCampaign(modules);

        modules.Write("rules/ash_item.json", """
            [
              { "type": "item", "id": "ash_pile", "name": "Cold Ash", "kind": "gear", "cost": 0, "currency": "gold", "weight": 0.1, "tags": ["inert"] }
            ]
            """);
        modules.Write("tale/dogfood_ops.json", """
            [
              { "type": "variable", "id": "alarm_rung", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "alarm_count", "value_type": "number", "initial": "0" },
              { "type": "event", "id": "on_douse_alert", "kind": "text", "text": "The brass bell chimes across the courtyard!" },
              {
                "type": "interaction",
                "id": "smother_wood",
                "verbs": ["smother"],
                "target": { "kind": "object", "tags": ["wood"] },
                "operations": [
                  { "op": "set_var", "key": "alarm_rung", "value": true },
                  { "op": "set_var", "key": "alarm_count", "value": 3 },
                  { "op": "event", "event": "on_douse_alert" },
                  { "op": "transform_item", "to": "target", "item": "rules:ash_pile" }
                ]
              },
              {
                "type": "interaction",
                "id": "sweep_ash",
                "verbs": ["sweep"],
                "target": { "kind": "object", "tags": ["inert"] },
                "operations": [
                  { "op": "remove_object", "to": "target" }
                ]
              }
            ]
            """);

        (_, CampaignRunner runner) = Start(campaign);
        ITalesRandom random = DeterministicRandom.Shared;
        runner.Begin(random);
        Definition burning = runner.Rules.Find(DefinitionTypes.Condition, "rules:burning", out _)!;

        // Execute smother on haystack: sets both vars, fires event, transforms object to rules:ash_pile (inert).
        List<PlayFact> smotherFacts = runner.Execute("smother haystack", random);
        Assert.Contains(smotherFacts.OfType<TextFact>(), f => f.Text.Contains("brass bell chimes", StringComparison.Ordinal));
        Assert.True(runner.State.Variables["alarm_rung"].Boolean);
        Assert.Equal(3m, runner.State.Variables["alarm_count"].Number);

        // Transformed object now resolves as "Cold Ash" with tag "inert" (no longer "wood"), so fire does NOT ignite it!
        EntityPlace haystackPlace = EntityPlace.AreaObject(runner.State.Area.QualifiedId, "haystack");
        ResolvedEntity? resolved = StimulusEngine.Resolve(runner, haystackPlace);
        Assert.NotNull(resolved);
        Assert.Equal("Cold Ash", resolved!.Name);
        Assert.Contains("inert", resolved.Tags);
        Assert.DoesNotContain("wood", resolved.Tags);

        SystemicDomain.DeliverStimulusDebug(runner, "fire", 5m, "haystack", random);
        Assert.False(runner.State.Features.ObjectStates[$"{runner.State.Area.QualifiedId}@haystack"].ActiveConditions.Contains(burning));

        // Now sweep matches tag "inert" and remove_object removes haystack completely.
        List<PlayFact> sweepFacts = runner.Execute("sweep haystack", random);
        Assert.Contains(sweepFacts.OfType<ConditionTransitionFact>(), f => f.Reason.StartsWith("removed:", StringComparison.Ordinal));
        Assert.True(runner.State.Features.ObjectStates[$"{runner.State.Area.QualifiedId}@haystack"].Removed);
        Assert.Null(StimulusEngine.Resolve(runner, haystackPlace));
    }

    [Fact]
    public void AdjacentEmissionsRespectPassabilityAndWhenGuards()
    {
        // Den #11739: adjacent emit respects walls/closed doors via `respect: "passability"` and evaluates `when` guards.
        using TempModules modules = new();
        string campaign = WriteChemistryCampaign(modules);

        modules.Write("tale/door_vars.json", """
            [
              { "type": "variable", "id": "door_open", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "draft_on", "value_type": "boolean", "initial": "false" }
            ]
            """);

        // Replace tileset with a closed-door glyph (`D`) controlled by `var.door_open`.
        string artDir = Path.Combine(modules.Root, "art");
        File.WriteAllBytes(Path.Combine(artDir, "tiles.png"), SolidPng(48, 16, 120, 120, 120));
        modules.Write("tale/tileset.json", """
            {
              "type": "tileset",
              "id": "barn_tiles",
              "name": "Barn Tiles",
              "sheet": "art:tile_sheet",
              "tiles": {
                "#": { "name": "Wall", "tile": 0, "passable": false, "blocks_sight": true },
                ".": { "name": "Floor", "tile": 1, "passable": true, "tags": ["air_space"] },
                "D": { "name": "Door", "tile": 2, "passable_when": "campaign.var.door_open", "blocks_sight": true, "tags": ["air_space"] }
              }
            }
            """);

        // 5x3 two-room layout separated by wall + door `D` at [2,1].
        modules.Write("tale/barn.json", """
            {
              "type": "area",
              "id": "barn",
              "name": "Divided House",
              "view": "overhead",
              "clock": { "mode": "real_time" },
              "tilemap": {
                "tileset": "barn_tiles",
                "layers": [[
                  "#####",
                  "#.D.#",
                  "#####"
                ]]
              },
              "entries": { "in": { "at": [1, 1], "facing": "east" } }
            }
            """);

        // Condition whose adjacent emit respects passability AND checks `when: "campaign.var.draft_on"`.
        modules.Write("tale/guarded_fire.json", """
            [
              {
                "type": "condition",
                "id": "guarded_burn",
                "name": "Guarded Burn",
                "slot": "thermal",
                "every_seconds": 10,
                "emit": [
                  { "stimulus": "rules:fire", "amount": 2, "to": "adjacent", "respect": "passability", "when": "campaign.var.draft_on" }
                ]
              }
            ]
            """);

        (_, CampaignRunner runner) = Start(campaign);
        ITalesRandom random = DeterministicRandom.Shared;
        runner.Begin(random);
        Definition burning = runner.Rules.Find(DefinitionTypes.Condition, "rules:burning", out _)!;

        // Apply guarded_burn to [1,1] (west of closed door [2,1]).
        Definition gBurn = runner.Rules.Find(DefinitionTypes.Condition, "tale:guarded_burn", out _)!;
        SystemicRuntimeState runtime = SystemicDomain.StateOf(runner.State.Domains);
        StimulusEngine.ApplyCondition(runner, EntityPlace.Tile(runner.State.Area.QualifiedId, 1, 1), gBurn, 0, null, null, runtime.ClockIndex, []);

        // 1. With draft_on = false and door_open = false: 11s passes -> emit skipped by `when`.
        runner.Execute("wait 11s", random);
        Assert.False(runner.State.Features.TileConditions.ContainsKey($"{runner.State.Area.QualifiedId}@2,1"));

        // 2. Turn draft_on = true, keep door_open = false: 10s passes -> blocked by closed door (`respect: "passability"`).
        runner.State.Variables["draft_on"] = RustyTales.Kernel.Expressions.Value.Of(true);
        runner.Execute("wait 10s", random);
        Assert.False(runner.State.Features.TileConditions.ContainsKey($"{runner.State.Area.QualifiedId}@2,1"));

        // 3. Open the door (`door_open = true`): next 10s tick spreads fire onto [2,1]!
        runner.State.Variables["door_open"] = RustyTales.Kernel.Expressions.Value.Of(true);
        runner.Execute("wait 10s", random);
        Assert.True(runner.State.Features.TileConditions.TryGetValue($"{runner.State.Area.QualifiedId}@2,1", out ConditionSet? doorConds)
            && doorConds.Contains(burning));
    }

    [Fact]
    public void NonCombatStimulusTriggersPartyDefeatAtZeroHp()
    {
        // Den #11740: fatal non-combat stimulus ticks reduce HP to 0 and end the campaign cleanly.
        using TempModules modules = new();
        string campaign = WriteChemistryCampaign(modules);

        (_, CampaignRunner runner) = Start(campaign);
        ITalesRandom random = DeterministicRandom.Shared;
        runner.Begin(random);
        Assert.False(runner.State.Ended);

        // Deliver fatal fire stimulus directly to the solo hero outside combat.
        List<PlayFact> facts = SystemicDomain.DeliverStimulusDebug(runner, "fire", 50m, "self", random);
        Assert.True(runner.State.Ended);
        Assert.Contains(facts.OfType<EndedFact>(), _ => true);
    }

    [Fact]
    public void InteractionSpatialReachFacingAndLosGuardsRefuseCleanly()
    {
        // Den #11741: reach, facing, and los guards on target matcher.
        using TempModules modules = new();
        string campaign = WriteChemistryCampaign(modules);

        modules.Write("tale/spatial_rules.json", """
            [
              {
                "type": "interaction",
                "id": "touch_wood",
                "verbs": ["touch"],
                "target": { "kind": "object", "tags": ["wood"], "reach": 1, "facing": true, "los": true },
                "text": "You press your palm against {target.name}."
              }
            ]
            """);

        // Place party at [1,1] facing North; put far crate at [3,1] (dist 2) and adjacent crate at [2,1] (east, dist 1).
        modules.Write("tale/barn.json", """
            {
              "type": "area",
              "id": "barn",
              "name": "Spatial Barn",
              "view": "overhead",
              "tilemap": {
                "tileset": "barn_tiles",
                "layers": [[
                  "#####",
                  "#...#",
                  "#####"
                ]]
              },
              "entries": { "in": { "at": [1, 1], "facing": "north" } },
              "objects": [
                { "id": "near_crate", "name": "Near Crate", "at": [2, 1], "tags": ["wood"] },
                { "id": "far_crate", "name": "Far Crate", "at": [3, 1], "tags": ["wood"] }
              ]
            }
            """);

        (_, CampaignRunner runner) = Start(campaign);
        ITalesRandom random = DeterministicRandom.Shared;
        runner.Begin(random);

        // 1. Far crate is distance 2 > reach 1 -> clear RefusedFact.
        List<PlayFact> farFacts = runner.Execute("touch far_crate", random);
        Assert.Contains(farFacts.OfType<RefusedFact>(), f => f.Reason.Contains("too far away", StringComparison.OrdinalIgnoreCase));

        // 2. Near crate is adjacent east, but party faces North -> clear facing RefusedFact.
        List<PlayFact> unfacedFacts = runner.Execute("touch near_crate", random);
        Assert.Contains(unfacedFacts.OfType<RefusedFact>(), f => f.Reason.Contains("Turn to face east", StringComparison.OrdinalIgnoreCase));

        // 3. Turn right (East) and touch near_crate -> succeeds!
        runner.Execute("right", random);
        List<PlayFact> okFacts = runner.Execute("touch near_crate", random);
        Assert.Contains(okFacts.OfType<InteractionRuleFact>(), f => f.RuleId == "tale:touch_wood");

        // 4. Explain reports reach/facing/los guards cleanly.
        (int code, string explainOut) = Tales(modules, "interact", "explain", campaign, "--verb", "touch", "--target", "near_crate", "--json");
        Assert.Equal(0, code);
        using JsonDocument explainDoc = JsonDocument.Parse(explainOut);
        string reason = explainDoc.RootElement.GetProperty("candidates")[0].GetProperty("reason").GetString()!;
        Assert.Contains("reach<=1", reason, StringComparison.Ordinal);
        Assert.Contains("facing", reason, StringComparison.Ordinal);
        Assert.Contains("los", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void InteractExplainMatchesLoweredInlineVerbsByLocalIdAndDisplayName()
    {
        // Den #11742: `tales interact explain` matches lowered inline verbs by local object ID and display name.
        using TempModules modules = new();
        string campaign = WriteChemistryCampaign(modules);

        string barnPath = Path.Combine(campaign, "barn.json");
        string barnText = File.ReadAllText(barnPath).Replace(
            """{ "id": "haystack", "name": "Haystack", "at": [2, 1], "tags": ["wood"], "conditions": ["rules:soaked"] }""",
            """{ "id": "door_left_south", "name": "South Door", "at": [2, 1], "tags": ["wood"], "verbs": [{ "verb": "open", "text": "The south door swings wide." }] }""",
            StringComparison.Ordinal);
        File.WriteAllText(barnPath, barnText);

        (int code1, string out1) = Tales(modules, "interact", "explain", campaign, "--verb", "open", "--target", "door_left_south", "--json");
        Assert.Equal(0, code1);
        using JsonDocument doc1 = JsonDocument.Parse(out1);
        Assert.Equal("inline:tale:barn:door_left_south:open", doc1.RootElement.GetProperty("winner").GetString());

        (int code2, string out2) = Tales(modules, "interact", "explain", campaign, "--verb", "open", "--target", "South Door", "--json");
        Assert.Equal(0, code2);
        using JsonDocument doc2 = JsonDocument.Parse(out2);
        Assert.Equal("inline:tale:barn:door_left_south:open", doc2.RootElement.GetProperty("winner").GetString());
    }

    [Fact]
    public void SchemaScriptsDocumentsCommandAndSlicesAndDtsEmitsNamedSliceTypes()
    {
        // Den #11743: `tales schema scripts` documents command() + all slices, and `tales.d.ts` emits named SystemicSlice / HotbarSlice.
        using TempModules modules = new();
        string campaign = WriteChemistryCampaign(modules);

        (int textCode, string textOut) = Tales(modules, "schema", "scripts");
        Assert.Equal(0, textCode);
        Assert.Contains("command(verb, (words, state)", textOut, StringComparison.Ordinal);
        Assert.Contains("slice(\"systemic\") => SystemicSlice", textOut, StringComparison.Ordinal);
        Assert.Contains("slice(\"hotbar\") => HotbarSlice", textOut, StringComparison.Ordinal);

        (int jsonCode, string jsonOut) = Tales(modules, "schema", "scripts", "--json");
        Assert.Equal(0, jsonCode);
        using JsonDocument doc = JsonDocument.Parse(jsonOut);
        JsonElement slices = doc.RootElement.GetProperty("slices");
        Assert.Contains(slices.EnumerateArray(), s => s.GetProperty("key").GetString() == "systemic"
            && s.GetProperty("typeName").GetString() == "SystemicSlice");

        ModuleSet set = ModuleLoader.Load(campaign, []);
        Assert.True(set.IsValid);
        string dts = RustyTales.Sdk.Scripts.ScriptDeclarations.Generate(
            set.Rules!.Domains,
            set.Rules.Definitions.Select(d => (d.Type.Name, d.QualifiedId)),
            set.Root!);
        Assert.Contains("type SystemicSlice =", dts, StringComparison.Ordinal);
        Assert.Contains("declare function slice(key: \"systemic\"): SystemicSlice;", dts, StringComparison.Ordinal);
        Assert.Contains("type HotbarSlice =", dts, StringComparison.Ordinal);
        Assert.Contains("declare function slice(key: \"hotbar\"): HotbarSlice;", dts, StringComparison.Ordinal);
    }

    [Fact]
    public void InteractionSpendChargeAndItemStatePersistAcrossSaveLoad()
    {
        // Den #11744: spend_charge (with pre-check refusal and empty_transform_to) + set_item_state in JSON interactions.
        using TempModules modules = new();
        string campaign = WriteChemistryCampaign(modules);

        modules.Write("rules/wand.json", """
            [
              { "type": "item_state", "id": "attuned", "value_type": "boolean", "initial": "false" },
              {
                "type": "item",
                "id": "water_wand",
                "name": "Water Wand",
                "kind": "gear",
                "cost": 5,
                "currency": "gold",
                "weight": 0.5,
                "charges": 2,
                "state": { "attuned": "false" },
                "tags": ["water_wand"]
              },
              {
                "type": "item",
                "id": "empty_wand",
                "name": "Empty Wand",
                "kind": "gear",
                "cost": 1,
                "currency": "gold",
                "weight": 0.5,
                "charges": 1,
                "tags": ["dry_stick"]
              },
              {
                "type": "item",
                "id": "spent_wand",
                "name": "Spent Wand",
                "kind": "gear",
                "cost": 1,
                "currency": "gold",
                "weight": 0.5,
                "tags": ["dry_stick"]
              },
              {
                "type": "interaction",
                "id": "zap_water_wand",
                "verbs": ["zap"],
                "subject": { "kind": "item", "tags": ["water_wand"] },
                "target": { "tags": ["wood"] },
                "text": "A jet of water leaps from {subject.name} onto {target.name}.",
                "operations": [
                  { "op": "spend_charge", "to": "subject", "amount": 1, "empty_transform_to": "rules:spent_wand" },
                  { "op": "set_item_state", "to": "subject", "key": "attuned", "value": true },
                  { "op": "deliver_stimulus", "to": "target", "stimulus": "water", "amount": 2 }
                ]
              },
              {
                "type": "interaction",
                "id": "zap_empty_wand",
                "verbs": ["zap"],
                "subject": { "kind": "item", "id": "empty_wand" },
                "target": { "tags": ["wood"] },
                "overrides": ["rules:zap_water_wand"],
                "text": "Should not appear when charges are 0.",
                "operations": [
                  { "op": "deliver_stimulus", "to": "target", "stimulus": "water", "amount": 2 },
                  { "op": "spend_charge", "to": "subject", "amount": 1 }
                ]
              }
            ]
            """);

        (ModuleSet set, CampaignRunner runner) = Start(campaign);
        ITalesRandom random = DeterministicRandom.Shared;
        runner.Begin(random);

        Definition wandDef = set.Rules!.Find(DefinitionTypes.Item, "rules:water_wand", out _)!;
        Definition emptyWandDef = set.Rules.Find(DefinitionTypes.Item, "rules:empty_wand", out _)!;
        runner.State.Inventory.Add(wandDef);
        runner.State.Inventory.Add(ItemCopy.Default(emptyWandDef).WithCharges(0));

        // 1. Empty wand refuses BEFORE running earlier deliver_stimulus op (zero side effects!).
        List<PlayFact> emptyFacts = runner.Execute("zap empty_wand on haystack", random);
        Assert.Contains(emptyFacts.OfType<RefusedFact>(), f => f.Reason.Contains("no charges left", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(emptyFacts.OfType<StimulusDeliveredFact>(), _ => true);
        Assert.DoesNotContain(emptyFacts.OfType<InteractionRuleFact>(), _ => true);

        // 2. First zap on water_wand spends 2 -> 1 and sets attuned = true.
        List<PlayFact> zap1 = runner.Execute("zap water_wand on haystack", random);
        Assert.Contains(zap1.OfType<InteractionRuleFact>(), f => f.RuleId == "rules:zap_water_wand");
        ItemCopy? copy1 = runner.State.Inventory.Copies.FirstOrDefault(c => c.Item == wandDef);
        Assert.NotNull(copy1);
        Assert.Equal(1, copy1!.Charges);
        Assert.True(copy1.State["attuned"].Boolean);

        // 3. Round-trip save/load preserves charges=1 and attuned=true.
        string saved = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadProblems = [];
        CampaignState? reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "wand.save.json", set, loadProblems);
        Assert.NotNull(reloadedState);
        Assert.Empty(loadProblems);
        CampaignRunner reloaded = new(set.Rules, reloadedState!);
        ItemCopy? reloadedWand = reloaded.State.Inventory.Copies.FirstOrDefault(c => c.Item == wandDef);
        Assert.NotNull(reloadedWand);
        Assert.Equal(1, reloadedWand!.Charges);
        Assert.True(reloadedWand.State["attuned"].Boolean);

        // 4. Second zap spends 1 -> 0 and transforms water_wand into spent_wand!
        List<PlayFact> zap2 = reloaded.Execute("zap water_wand on haystack", random);
        Assert.Contains(zap2.OfType<InteractionRuleFact>(), f => f.RuleId == "rules:zap_water_wand");
        Assert.DoesNotContain(reloaded.State.Inventory.Copies, c => c.Item == wandDef);
        Assert.Contains(reloaded.State.Inventory.Copies, c => c.Item.QualifiedId == "rules:spent_wand");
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

    [Fact]
    public void SystemicConditionsFloorItemsVerbsRefusalsAndEndedTextSurfaceInTerrainMapLookAndObserve()
    {
        // Den #11750: terrainMap condition & floor-item overlays, look conditions/floor-items/verbs,
        // helpful refusals (`open` vs `vent`, bare `use <item>`), and `endedText` round-trip.
        using TempModules modules = new();
        string campaign = WriteChemistryCampaign(modules);

        // Add a wall-mounted window with unary `vent` interaction and an explicit `map_glyph` on `burning`.
        modules.Write("rules/vent.json", """
            {
              "type": "interaction",
              "id": "vent_window",
              "label": "Vent window",
              "verbs": ["vent"],
              "target": { "kind": "object", "tags": ["window"], "reach": 1 },
              "text": "Fresh air rushes through {target.name}."
            }
            """);

        string barnPath = Path.Combine(campaign, "barn.json");
        string barnText = File.ReadAllText(barnPath).Replace(
            """{ "id": "haystack", "name": "Haystack", "at": [2, 1], "tags": ["wood"], "conditions": ["rules:soaked"] }""",
            """
            { "id": "haystack", "name": "Haystack", "at": [2, 1], "tags": ["wood"], "conditions": ["rules:burning"] },
            { "id": "window_north", "name": "North Window", "at": [1, 0], "tags": ["window"] }
            """,
            StringComparison.Ordinal);
        File.WriteAllText(barnPath, barnText);

        (ModuleSet set, CampaignRunner runner) = Start(campaign);
        runner.State.X = 1;
        runner.State.Y = 1;
        SystemicDomain.InitializeCurrentArea(runner);

        // Drop a visible floor item at [3, 1] (not on the party's cell) and add a burning tile condition at [2, 2].
        Definition flask = set.Rules!.Find(DefinitionTypes.Item, "rules:waterskin", out _)!;
        runner.State.Features.FloorItems.Add(new FloorItem { Area = runner.State.Area, X = 3, Y = 1, Copy = ItemCopy.Default(flask), Count = 1 });
        Definition burning = set.Rules.Find(DefinitionTypes.Condition, "rules:burning", out _)!;
        SystemicRuntimeState runtime = SystemicDomain.StateOf(runner.State.Domains);
        StimulusEngine.ApplyCondition(runner, EntityPlace.Tile(runner.State.Area.QualifiedId, 2, 2), burning, 0, null, null, runtime.ClockIndex, [], "test");

        // 1. PlayerTerrainMap overlays visible condition glyphs AND floor items with legend entries.
        PlayerTerrainMap terrain = runner.Lighting.RenderPlayerTerrainMap()!;
        Assert.NotNull(terrain);
        Assert.Contains(terrain.Legend, kv => kv.Value.Contains("Condition: Burning", StringComparison.Ordinal));
        Assert.Contains(terrain.Legend, kv => kv.Value.Contains("Floor item:", StringComparison.Ordinal) && kv.Value.Contains("Waterskin", StringComparison.Ordinal));
        Assert.Equal('B', terrain.Rows[1][2]); // burning Haystack at [2,1]
        Assert.Equal('B', terrain.Rows[2][2]); // burning tile at [2,2]
        Assert.Equal('i', terrain.Rows[1][3]); // Waterskin at [3,1]

        // 2. VisibleObjects surfaces merged systemic verbs (including wall-mounted North Window at [1,0]).
        IReadOnlyList<ActiveAreaObject> visible = runner.AreaObjects.VisibleObjects();
        ActiveAreaObject haystack = Assert.Single(visible, o => o.Id == "haystack");
        Assert.True(haystack.InReach);
        Assert.Contains(haystack.Verbs, v => v.Verb == "douse" || v.Verb == "pour" || v.Verb == "use");
        ActiveAreaObject window = Assert.Single(visible, o => o.Id == "window_north");
        Assert.True(window.InReach);
        Assert.Contains(window.Verbs, v => v.Verb == "vent" && v.Command == "vent window_north" && v.Available);

        // 3. `look` surfaces object conditions, systemic verbs, visible floor items, and visible tile conditions.
        LookFact look = Assert.Single(runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.Contains(look.Sides, line => line.Contains("Haystack [Burning]", StringComparison.Ordinal));
        Assert.Contains(look.Sides, line => line.Contains("North Window (vent)", StringComparison.Ordinal));
        Assert.Contains(look.Sides, line => line.Contains("Items in sight:", StringComparison.Ordinal) && line.Contains("Waterskin at [3,1]", StringComparison.Ordinal));
        Assert.Contains(look.Sides, line => line.Contains("Conditions in sight:", StringComparison.Ordinal) && line.Contains("Burning at [2,2]", StringComparison.Ordinal));

        // 4. Refusals: `open window_north` at distance 1 says "you can't open ... Try: vent window_north." (not "too far away").
        IReadOnlyList<PlayFact> openWindow = runner.Execute("open window_north", DeterministicRandom.Shared);
        RefusedFact openRefused = Assert.Single(openWindow.OfType<RefusedFact>());
        Assert.DoesNotContain("too far away", openRefused.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("vent window_north", openRefused.Reason, StringComparison.Ordinal);

        // 5. Bare `use waterskin` gives an actionable target hint instead of "'use waterskin' is not a command."
        runner.State.Inventory.Add(flask);
        IReadOnlyList<PlayFact> bareUse = runner.Execute("use waterskin", DeterministicRandom.Shared);
        RefusedFact useRefused = Assert.Single(bareUse.OfType<RefusedFact>());
        Assert.DoesNotContain("is not a command", useRefused.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("waterskin on <target>", useRefused.Reason, StringComparison.Ordinal);

        // 6. EndedText persists through SaveFile round-trip.
        runner.State.Ended = true;
        runner.State.EndedText = "The fire is out; the house is saved!";
        string saved = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadDiags = [];
        CampaignState? reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "test.save", set, loadDiags);
        Assert.Empty(loadDiags);
        Assert.NotNull(reloaded);
        Assert.True(reloaded!.Ended);
        Assert.Equal("The fire is out; the house is saved!", reloaded.EndedText);
    }

    [Fact]
    public void DeliverIsNotOnPlayerCommandSurfaceAndAuthoredVerbMismatchesEmitActionableRefusals()
    {
        using TempModules modules = new();
        string campaign = WriteChemistryCampaign(modules);

        modules.Write("rules/sink_items.json", """
            [
              { "type": "item", "id": "water_flask", "name": "Water Flask", "kind": "gear", "cost": 1, "currency": "gold", "weight": 1, "tags": ["water_source"] },
              { "type": "item", "id": "water_bucket_empty", "name": "Empty Water Bucket", "kind": "gear", "cost": 1, "currency": "gold", "weight": 1, "tags": ["empty_bucket"] },
              { "type": "item", "id": "water_bucket_full", "name": "Full Water Bucket", "kind": "gear", "cost": 1, "currency": "gold", "weight": 2, "tags": ["water_source"] }
            ]
            """);
        modules.Write("tale/sink_rules.json", """
            [
              {
                "type": "interaction",
                "id": "fill_bucket",
                "verbs": ["fill"],
                "subject": { "kind": "item", "id": "rules:water_bucket_empty" },
                "target": { "kind": "object", "tags": ["wood"] },
                "operations": [
                  { "op": "transform_item", "to": "subject", "item": "rules:water_bucket_full" }
                ],
                "text": "You fill the bucket."
              },
              {
                "type": "interaction",
                "id": "quench_burning_wood",
                "verbs": ["quench"],
                "subject": { "kind": "item", "tags": ["water_source"] },
                "target": { "kind": "object", "tags": ["wood"], "condition": "rules:burning" },
                "operations": [
                  { "op": "deliver_stimulus", "stimulus": "rules:water", "amount": 4, "to": "target" }
                ],
                "text": "Steam hisses."
              }
            ]
            """);

        (_, CampaignRunner runner) = Start(campaign);
        ITalesRandom random = DeterministicRandom.Shared;
        runner.Begin(random);
        Definition burning = runner.Rules.Find(DefinitionTypes.Condition, "rules:burning", out _)!;
        Definition flask = runner.Rules.Find(DefinitionTypes.Item, "rules:water_flask", out _)!;
        runner.State.Inventory.Add(flask);

        // 1. Player cannot execute `deliver` and the `Commands:` refusal list must not advertise `deliver` (Aquaman exploit fix).
        List<PlayFact> deliverAttempt = runner.Execute("deliver fire 5 haystack", random);
        RefusedFact deliverRefused = Assert.Single(deliverAttempt.OfType<RefusedFact>());
        Assert.Contains("is not a command", deliverRefused.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(", deliver", deliverRefused.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("deliver,", deliverRefused.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.False(runner.State.Features.ObjectStates.TryGetValue($"{runner.State.Area.QualifiedId}@haystack", out WorldObjectState? hs)
            && hs.ActiveConditions.Contains(burning));

        // 2. Authored binary verb with wrong carried item (`fill water_flask on haystack`) gives an actionable refusal, NOT "is not a command"!
        List<PlayFact> wrongItem = runner.Execute("fill water_flask on haystack", random);
        RefusedFact wrongItemRefused = Assert.Single(wrongItem.OfType<RefusedFact>());
        Assert.DoesNotContain("is not a command", wrongItemRefused.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Water Flask", wrongItemRefused.Reason, StringComparison.Ordinal);
        Assert.Contains("Haystack", wrongItemRefused.Reason, StringComparison.Ordinal);
        Assert.Contains("Empty Water Bucket", wrongItemRefused.Reason, StringComparison.Ordinal);

        // 3. Authored binary verb with missing item (`fill ghost_bucket on haystack`) explains item is not carried.
        List<PlayFact> missingItem = runner.Execute("fill ghost_bucket on haystack", random);
        RefusedFact missingRefused = Assert.Single(missingItem.OfType<RefusedFact>());
        Assert.DoesNotContain("is not a command", missingRefused.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ghost_bucket", missingRefused.Reason, StringComparison.Ordinal);
        Assert.Contains("Empty Water Bucket", missingRefused.Reason, StringComparison.Ordinal);

        // 4. Authored binary verb whose target lacks a required condition (`quench water_flask on haystack` while not burning) explains why.
        List<PlayFact> unlitTarget = runner.Execute("quench water_flask on haystack", random);
        RefusedFact unlitRefused = Assert.Single(unlitTarget.OfType<RefusedFact>());
        Assert.DoesNotContain("is not a command", unlitRefused.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Burning", unlitRefused.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ContinuousWorldUseOpenLightFallthroughAndNearestMatchTieBreaking_11980()
    {
        using TempModules modules = new();
        Rules.WriteSmallRuleset(modules);
        modules.Module("art", "assets");
        modules.Write("rules/creation.json", """
            { "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }
            """);
        modules.Write("rules/systemic.json", """
            [
              { "type": "stimulus", "id": "fire", "name": "Fire" },
              { "type": "condition", "id": "lit", "name": "Lit", "slot": "thermal" },
              { "type": "condition", "id": "door_open", "name": "Open", "slot": "aperture" },
              { "type": "item", "id": "flint", "name": "Flint", "kind": "gear", "cost": 1, "currency": "gold", "weight": 0.1, "tags": ["igniter"] },
              { "type": "item", "id": "pitcher", "name": "Pitcher", "kind": "gear", "cost": 1, "currency": "gold", "weight": 1, "tags": ["water_pitcher"] },
              { "type": "item", "id": "flour", "name": "Flour", "kind": "gear", "cost": 1, "currency": "gold", "weight": 1, "tags": ["dry_flour"] },
              { "type": "item", "id": "dough", "name": "Dough", "kind": "gear", "cost": 1, "currency": "gold", "weight": 1, "tags": ["dough"] },
              { "type": "item", "id": "iron_key", "name": "Iron Key", "kind": "gear", "cost": 1, "currency": "gold", "weight": 0.1 },
              {
                "type": "interaction",
                "id": "mix_pitcher_and_flour",
                "verbs": ["use", "mix"],
                "subject": { "kind": "item", "tags": ["water_pitcher"] },
                "target": { "kind": "item", "tags": ["dry_flour"] },
                "text": "You knead the water and flour into dough.",
                "operations": [
                  { "op": "transform_item", "item": "rules:dough", "to": "target" }
                ]
              },
              {
                "type": "interaction",
                "id": "spark_oven",
                "verbs": ["use", "spark"],
                "subject": { "kind": "item", "tags": ["igniter"] },
                "target": { "kind": "object", "tags": ["oven"], "reach": 2 },
                "text": "Sparks kindle the oven.",
                "operations": [
                  { "op": "apply_condition", "condition": "lit", "to": "target" }
                ]
              },
              {
                "type": "interaction",
                "id": "light_brazier",
                "verbs": ["light", "kindle"],
                "target": { "kind": "object", "tags": ["brazier"], "reach": 2 },
                "text": "The brazier flares to life.",
                "operations": [
                  { "op": "apply_condition", "condition": "lit", "to": "target" }
                ]
              },
              {
                "type": "interaction",
                "id": "open_town_door",
                "verbs": ["open"],
                "target": { "kind": "object", "tags": ["town_door"], "reach": 2 },
                "text": "The wooden door swings open.",
                "operations": [
                  { "op": "apply_condition", "condition": "door_open", "to": "target" }
                ]
              }
            ]
            """);

        string campaignDir = modules.Module("camp", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        modules.Write("camp/campaign.json", """
            [
              {
                "type": "npc",
                "id": "avatar",
                "character": {
                  "name": "Avatar",
                  "creation": "rules:c",
                  "levels": [{ "class": "rules:warrior", "gain": 12 }],
                  "experience": 0,
                  "attributes": { "str": 14 },
                  "tracks": { "hit_points": { "current": 12, "max": 12 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [
                    { "item": "rules:flint" },
                    { "item": "rules:pitcher" },
                    { "item": "rules:flour" },
                    { "item": "rules:iron_key" }
                  ],
                  "conditions": []
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Continuous Systemic Parity",
                "party": { "min": 1, "max": 1 },
                "start": { "area": "britain", "entry": "start" },
                "starting_party": ["avatar"]
              },
              {
                "type": "area",
                "id": "britain",
                "name": "Britain",
                "renderer": "place_mesh",
                "map": [
                  "+--+--+--+--+--+--+--+--+--+--+--+--+--+",
                  "|                                      |",
                  "+  +  +  +  +  +  +  +  +  +  +  +  +  +",
                  "|                                      |",
                  "+  +  +  +  +  +  +  +  +  +  +  +  +  +",
                  "|                                      |",
                  "+  +  +  +  +  +  +  +  +  +  +  +  +  +",
                  "|                                      |",
                  "+  +  +  +  +  +  +  +  +  +  +  +  +  +",
                  "|                                      |",
                  "+  +  +  +  +  +  +  +  +  +  +  +  +  +",
                  "|                                      |",
                  "+  +  +  +  +  +  +  +  +  +  +  +  +  +",
                  "|                                      |",
                  "+  +  +  +  +  +  +  +  +  +  +  +  +  +",
                  "|                                      |",
                  "+  +  +  +  +  +  +  +  +  +  +  +  +  +",
                  "|                                      |",
                  "+  +  +  +  +  +  +  +  +  +  +  +  +  +",
                  "|                                      |",
                  "+  +  +  +  +  +  +  +  +  +  +  +  +  +",
                  "|                                      |",
                  "+  +  +  +  +  +  +  +  +  +  +  +  +  +",
                  "|                                      |",
                  "+  +  +  +  +  +  +  +  +  +  +  +  +  +",
                  "|                                      |",
                  "+--+--+--+--+--+--+--+--+--+--+--+--+--+"
                ],
                "continuous": {
                  "bounds": { "min": [0, 0, 0], "max": [13, 13, 6] },
                  "controls": "fps"
                },
                "place_mesh": {
                  "materials": [{ "id": "stone", "color": "#888888" }],
                  "parts": [
                    { "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [13, 13, 0] }] }
                  ],
                  "lights": [
                    { "id": "lantern_1", "pos": [2.0, 2.0, 2.0], "color": "#ffddaa", "intensity": 2.0, "range": 8.0 }
                  ]
                },
                "interactables": [
                  {
                    "id": "iron_chest",
                    "name": "Iron Chest",
                    "kind": "chest",
                    "pos": [1.5, 2.3, 0.5],
                    "reach": 2.5,
                    "sight": false,
                    "locked": true,
                    "key": "rules:iron_key",
                    "text": "The iron chest clicks open."
                  }
                ],
                "floor_items": [
                  { "at": [11, 11], "item": "rules:flour", "count": 1 }
                ],
                "objects": [
                  { "id": "yew_brazier", "name": "Yew Brazier", "aliases": ["brazier"], "at": [11, 11], "tags": ["brazier"] },
                  { "id": "britain_brazier", "name": "Britain Brazier", "aliases": ["brazier"], "at": [2, 1], "tags": ["brazier"] },
                  { "id": "britain_oven", "name": "Britain Oven", "aliases": ["oven"], "at": [1, 2], "tags": ["oven"] },
                  { "id": "britain_door", "name": "Britain Door", "aliases": ["door"], "at": [1, 0], "tags": ["town_door"] }
                ],
                "entries": {
                  "start": { "at": [1, 1], "facing": "south", "pos": [1.5, 1.5, 0.0], "yaw": 180 }
                }
              }
            ]
            """);

        (_, CampaignRunner runner) = Start(campaignDir);
        ITalesRandom random = DeterministicRandom.Shared;
        runner.Begin(random);
        Assert.True(ContinuousWorldDomain.IsActive(runner.State));
        string areaId = runner.State.Area.QualifiedId;
        Definition litCond = runner.Rules.Find(DefinitionTypes.Condition, "rules:lit", out _)!;
        Definition openCond = runner.Rules.Find(DefinitionTypes.Condition, "rules:door_open", out _)!;

        // 1. Carried item-on-item `use pitcher on flour` must succeed via Systemic.InteractionEngine
        //    (must NOT match the distant floor_item "flour" at [11, 11] or fail with "no 3D target").
        List<PlayFact> doughFacts = runner.Execute("use pitcher on flour", random);
        Assert.DoesNotContain(doughFacts, f => f is RefusedFact);
        Assert.Contains(doughFacts.OfType<InteractionRuleFact>(), f => f.Text?.Contains("dough", StringComparison.OrdinalIgnoreCase) == true);
        Assert.Contains(
            runner.State.Inventory.CopyCells.Concat(runner.State.Party[0].Pack.CopyCells),
            c => c?.Item.Id == "dough");

        // 2. `use flint on britain oven` falls through WorldUseCommand to Systemic.InteractionEngine on area.objects.
        List<PlayFact> ovenFacts = runner.Execute("use flint on britain oven", random);
        Assert.DoesNotContain(ovenFacts, f => f is RefusedFact);
        Assert.True(runner.State.Features.ObjectStates[$"{areaId}@britain_oven"].ActiveConditions.Contains(litCond));

        // 3. `open britain door` falls through WorldOpenCommand to Systemic.InteractionEngine on area.objects.
        List<PlayFact> doorFacts = runner.Execute("open britain door", random);
        Assert.DoesNotContain(doorFacts, f => f is RefusedFact);
        Assert.True(runner.State.Features.ObjectStates[$"{areaId}@britain_door"].ActiveConditions.Contains(openCond));

        // 4. Bare `light brazier` falls through PlaceLightCommand (no place_mesh light named "brazier")
        //    AND nearest-match tie-breaking resolves "brazier" to `britain_brazier` ([2,1]), NOT `yew_brazier` ([11,11])!
        List<PlayFact> brazierFacts = runner.Execute("light brazier", random);
        Assert.DoesNotContain(brazierFacts, f => f is RefusedFact);
        Assert.True(runner.State.Features.ObjectStates[$"{areaId}@britain_brazier"].ActiveConditions.Contains(litCond));
        Assert.False(runner.State.Features.ObjectStates.TryGetValue($"{areaId}@yew_brazier", out WorldObjectState? yewState)
            && yewState.ActiveConditions.Contains(litCond));

        // 5. Real place_mesh light command `light lantern_1 off` still routes to PlaceMeshDomain!
        List<PlayFact> placeLightFacts = runner.Execute("light lantern_1 off", random);
        Assert.DoesNotContain(placeLightFacts, f => f is RefusedFact);
        Assert.Contains(placeLightFacts.OfType<PlaceLightFact>(), lf => lf.LightId == "lantern_1" && !lf.Enabled);

        // 6. Real locked 3D interactable `use iron_key on iron_chest` still routes to WorldInteraction!
        List<PlayFact> chestFacts = runner.Execute("use iron_key on iron_chest", random);
        Assert.DoesNotContain(chestFacts, f => f is RefusedFact);
        Assert.Contains(chestFacts.OfType<TextFact>(), t => t.Text.Contains("clicks open", StringComparison.OrdinalIgnoreCase));
    }
}
