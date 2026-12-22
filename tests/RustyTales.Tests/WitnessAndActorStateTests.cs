using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

public sealed class WitnessAndActorStateTests
{
    [Fact]
    public void WitnessObservation_RespectsLosSleepAndSchedule_ReactsPerWitness_AndSurvivesSaveLoad()
    {
        using TempModules scratch = new();
        string campDir = WriteWitnessFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, 42);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Layout:
        //   0 1 2 3 4 5 6
        // 0 # # # # # # #
        // 1 # G # P . E #   (G = guard_west at [1,1] blocked by wall at [2,1]; P = party at [3,1]; E = guard_east at [5,1] with clear LOS!)
        // 2 # # # # # # #

        // 1. Two guards: guard_east sees party, guard_west is behind wall at [2,1].
        runner.Execute("act probe_sight", DeterministicRandom.Shared);
        Assert.Equal(1m, runner.State.Variables["witness_count"].Number);
        Assert.True(runner.State.Variables["east_sees"].Boolean);
        Assert.False(runner.State.Variables["west_sees"].Boolean);

        // Theft observed ONLY by guard_east: karma drops, ONLY east reacts, ONLY east memory increments, faction:britain increments!
        IReadOnlyList<PlayFact> observedFacts = runner.Execute("act commit_theft", DeterministicRandom.Shared);
        FaultFact fault = Assert.Single(observedFacts.OfType<FaultFact>());
        Assert.Equal("theft", fault.FaultKind);
        Assert.Equal("faction:britain", fault.Owner);
        Assert.Equal(["wit-camp.square.guard_east"], fault.Witnesses);

        Assert.Equal(45m, runner.State.Variables["karma"].Number);
        Assert.Equal(1m, runner.State.Variables["east_reactions"].Number);
        Assert.Equal(0m, runner.State.Variables["west_reactions"].Number);

        runner.Execute("act probe_memory", DeterministicRandom.Shared);
        Assert.Equal(1m, runner.State.Variables["east_mem"].Number);
        Assert.Equal(0m, runner.State.Variables["west_mem"].Number);
        Assert.Equal(1m, runner.State.Variables["britain_wanted"].Number);
        Assert.Equal(1m, runner.State.Variables["total_faults"].Number);

        // 2. Save and reload: per-actor memory, per-faction wanted state, and fault log survive cleanly!
        string saveJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState restoredState = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "witness.json", set, problems)!;
        Assert.Empty(problems);

        CampaignRunner restored = new(rules, restoredState);
        restored.Execute("act probe_memory", DeterministicRandom.Shared);
        Assert.Equal(1m, restored.State.Variables["east_mem"].Number);
        Assert.Equal(0m, restored.State.Variables["west_mem"].Number);
        Assert.Equal(1m, restored.State.Variables["britain_wanted"].Number);
        Assert.Equal(1m, restored.State.Variables["total_faults"].Number);

        // 3. Guard_east goes to sleep (awareness_radius: 0): theft goes unseen -> no karma drop, no reaction, on_unseen fires!
        restored.State.Variables["east_mode"] = Value.Of("asleep");
        restored.Execute("act probe_sight", DeterministicRandom.Shared);
        Assert.Equal(0m, restored.State.Variables["witness_count"].Number);
        Assert.False(restored.State.Variables["east_sees"].Boolean);

        IReadOnlyList<PlayFact> asleepFacts = restored.Execute("act commit_theft", DeterministicRandom.Shared);
        FaultFact unseenFault = Assert.Single(asleepFacts.OfType<FaultFact>());
        Assert.Empty(unseenFault.Witnesses);
        Assert.Equal(45m, restored.State.Variables["karma"].Number);
        Assert.Equal(1m, restored.State.Variables["east_reactions"].Number);
        Assert.Equal(1m, restored.State.Variables["unseen_thefts"].Number);

        // 4. Guard_east goes off-map (present: false): theft also goes unseen!
        restored.State.Variables["east_mode"] = Value.Of("absent");
        restored.Execute("act commit_theft", DeterministicRandom.Shared);
        Assert.Equal(45m, restored.State.Variables["karma"].Number);
        Assert.Equal(2m, restored.State.Variables["unseen_thefts"].Number);

        // 5. Explicit set_actor_state updates per-town faction state and survives save/load!
        restored.Execute("act pardon_britain", DeterministicRandom.Shared);
        restored.Execute("act probe_memory", DeterministicRandom.Shared);
        Assert.Equal(0m, restored.State.Variables["britain_wanted"].Number);
    }

    private static string WriteWitnessFixture(TempModules scratch)
    {
        scratch.Module("wit-rules", "ruleset");
        scratch.Write("wit-rules/rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "Hit Points", "min": 0, "max": "20" },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "scout", "name": "Scout", "levels": [{ "xp": 0 }] }
            ]
            """);

        scratch.Module("wit-art", "assets");
        scratch.Write("wit-art/assets.json", """
            [
              { "type": "asset", "id": "tile_sheet", "media": "sheet", "file": "tiles.png", "frame_size": [16, 16] },
              { "type": "asset", "id": "guard_sheet", "media": "sheet", "file": "guard.png", "frame_size": [16, 16], "faces": "right", "height": 1.0 }
            ]
            """);
        File.WriteAllBytes(Path.Combine(scratch.Root, "wit-art", "tiles.png"), SolidPng(32, 16, 80, 120, 80));
        File.WriteAllBytes(Path.Combine(scratch.Root, "wit-art", "guard.png"), SolidPng(16, 16, 200, 60, 60));

        string campDir = scratch.Module("wit-camp", "campaign", requires: """{ "id": "wit-rules", "version": "^0.1.0" }, { "id": "wit-art", "version": "^0.1.0" }""");
        scratch.Write("wit-camp/campaign.json", """
            [
              { "type": "variable", "id": "karma", "value_type": "number", "initial": "50" },
              { "type": "variable", "id": "east_mode", "value_type": "text", "initial": "'awake'" },
              { "type": "variable", "id": "east_reactions", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "west_reactions", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "unseen_thefts", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "witness_count", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "east_sees", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "west_sees", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "east_mem", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "west_mem", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "britain_wanted", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "total_faults", "value_type": "number", "initial": "0" },
              {
                "type": "character",
                "id": "avatar",
                "name": "Avatar",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "wit-rules:standard", "levels": [{ "class": "wit-rules:scout", "gain": 20 }], "experience": 0 },
                "belongings": { "balances": { "gold": 10 } }
              },
              {
                "type": "tileset",
                "id": "town_tiles",
                "name": "Town Tiles",
                "sheet": "wit-art:tile_sheet",
                "tiles": {
                  ".": { "name": "Floor", "passable": true, "tile": 0 },
                  "#": { "name": "Wall", "passable": false, "blocks_sight": true, "tile": 1 }
                }
              },
              { "type": "event", "id": "guard_talk", "kind": "text", "text": "Move along." },
              { "type": "event", "id": "east_react", "kind": "set", "variable": "east_reactions", "value": "campaign.var.east_reactions + 1" },
              { "type": "event", "id": "west_react", "kind": "set", "variable": "west_reactions", "value": "campaign.var.west_reactions + 1" },
              { "type": "event", "id": "lose_karma", "kind": "set", "variable": "karma", "value": "campaign.var.karma - 5" },
              { "type": "event", "id": "got_away", "kind": "set", "variable": "unseen_thefts", "value": "campaign.var.unseen_thefts + 1" },
              {
                "type": "event",
                "id": "commit_theft",
                "kind": "observe",
                "fault": "theft",
                "owner": "faction:britain",
                "radius": 8,
                "los": true,
                "witness_state": "seen",
                "on_observed": "lose_karma",
                "on_unseen": "got_away"
              },
              {
                "type": "event",
                "id": "pardon_britain",
                "kind": "set_memory",
                "who": "faction:britain",
                "key": "seen",
                "value": "0"
              },
              { "type": "event", "id": "probe_sight", "kind": "set", "variable": "witness_count", "value": "witnesses(8, true)", "next": "probe_sight_2" },
              { "type": "event", "id": "probe_sight_2", "kind": "set", "variable": "east_sees", "value": "in_sight('wit-camp.square.guard_east')", "next": "probe_sight_3" },
              { "type": "event", "id": "probe_sight_3", "kind": "set", "variable": "west_sees", "value": "in_sight('wit-camp.square.guard_west')" },
              { "type": "event", "id": "probe_memory", "kind": "set", "variable": "east_mem", "value": "memory('wit-camp.square.guard_east', 'seen')", "next": "probe_mem_2" },
              { "type": "event", "id": "probe_mem_2", "kind": "set", "variable": "west_mem", "value": "memory('wit-camp.square.guard_west', 'seen')", "next": "probe_mem_3" },
              { "type": "event", "id": "probe_mem_3", "kind": "set", "variable": "britain_wanted", "value": "memory('faction:britain', 'seen')", "next": "probe_mem_4" },
              { "type": "event", "id": "probe_mem_4", "kind": "set", "variable": "total_faults", "value": "fault_count('theft')" },
              {
                "type": "area",
                "id": "square",
                "name": "Market Square",
                "view": "overhead",
                "tilemap": {
                  "tileset": "town_tiles",
                  "layers": [
                    [
                      "#######",
                      "#.#...#",
                      "#######"
                    ]
                  ]
                },
                "characters": [
                  {
                    "id": "guard_west",
                    "name": "West Guard",
                    "position": { "at": [1, 1] },
                    "look": { "sprite": "wit-art:guard_sheet" },
                    "services": { "talk": "guard_talk" },
                    "behavior": { "on_witness": "west_react" }
                  },
                  {
                    "id": "guard_east",
                    "name": "East Guard",
                    "position": { "at": [5, 1] },
                    "look": { "sprite": "wit-art:guard_sheet" },
                    "services": { "talk": "guard_talk" },
                    "behavior": {
                      "on_witness": "east_react",
                      "schedule": [
                        { "when": "campaign.var.east_mode == 'awake'", "at": [5, 1], "awareness_radius": 8 },
                        { "when": "campaign.var.east_mode == 'asleep'", "at": [5, 1], "awareness_radius": 0 },
                        { "when": "campaign.var.east_mode == 'absent'", "present": false }
                      ]
                    }
                  }
                ],
                "entries": { "start": { "at": [3, 1], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "wit_camp",
                "name": "Witness Test",
                "start": { "area": "square", "entry": "start" },
                "party": { "min": 1, "max": 2 },
                "starting_party": ["avatar"],
                "actions": [
                  { "id": "commit_theft", "label": "Steal", "event": "commit_theft" },
                  { "id": "pardon_britain", "label": "Pardon", "event": "pardon_britain" },
                  { "id": "probe_sight", "label": "Probe Sight", "event": "probe_sight" },
                  { "id": "probe_memory", "label": "Probe Memory", "event": "probe_memory" }
                ]
              }
            ]
            """);
        return campDir;
    }
}
