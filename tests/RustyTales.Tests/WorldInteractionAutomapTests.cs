using System.Text;
using System.Text.Json.Nodes;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// 3D world-space reticle interaction and generic continuous-world automap (#11673):
/// elevation-tolerant cone + <c>CastSegment</c> LOS + reach over fixtures, 3D doors,
/// locked/trapped containers, perception-gated secrets, and world NPCs; CLI equivalents
/// (<c>targets</c>, <c>focus</c>, <c>use</c>, <c>open</c>, <c>pick</c>, <c>disarm</c>,
/// <c>talk</c>, <c>search</c>, <c>map</c>/<c>automap</c>); and per-place explored-cell
/// bitset automap with landmarks, live detection markers, and save/load persistence.
/// </summary>
public sealed class WorldInteractionAutomapTests
{
    [Fact]
    public void Continuous3D_ReticleInteraction_DoorsChestsTrapsSecretsNpcs_AndSaveResume()
    {
        using TempModules scratch = new();
        string campDir = WriteReticleAutomapFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 99);
            CampaignRunner runner = new(rules, state)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };

            try
            {
                runner.Begin(DeterministicRandom.Shared);
                Definition hall = state.Area;
                Assert.Equal("wi:hall", hall.QualifiedId);

                // 1. Initial reticle targets from [2, 6, 0] facing east (yaw 90):
                // - well is at [4.2, 6.0, 0.8] -> within reach (3.5) and in cone!
                // - upper_chest is elevated at [8.0, 6.0, 2.3] -> out of reach from [2, 6]!
                // - hidden_lever is perception-gated -> NOT shown before discovery!
                // - occluded_shrine at [10.0, 2.0, 1.0] is behind solid wall box [6..7, 1..4, 0..4]!
                IReadOnlyList<PlayFact> t1 = runner.Execute("targets", DeterministicRandom.Shared);
                WorldTargetsFact targets1 = Assert.Single(t1.OfType<WorldTargetsFact>());
                Assert.Equal("well", targets1.FocusedId);
                Assert.Contains(targets1.Candidates, c => c.Id == "well" && c.InReach && c.InSight && c.Focused);
                Assert.Contains(targets1.Candidates, c => c.Id == "upper_chest" && !c.InReach);
                Assert.DoesNotContain(targets1.Candidates, c => c.Id == "hidden_lever");

                // Out-of-reach refusal for elevated chest when standing far back!
                IReadOnlyList<PlayFact> farOpen = runner.Execute("open upper_chest", DeterministicRandom.Shared);
                Assert.Contains(farOpen, f => f is RefusedFact r && r.Reason.Contains("out of reach", StringComparison.OrdinalIgnoreCase));

                // Out-of-sight refusal for shrine behind stone wall!
                IReadOnlyList<PlayFact> blockedUse = runner.Execute("use occluded_shrine", DeterministicRandom.Shared);
                Assert.Contains(blockedUse, f => f is RefusedFact r && r.Reason.Contains("blocked", StringComparison.OrdinalIgnoreCase));

                // 2. Use focused fixture (well) with bare `use` (no ID) -> sets campaign variable & emits interaction fact!
                IReadOnlyList<PlayFact> wellFacts = runner.Execute("use", DeterministicRandom.Shared);
                Assert.Contains(wellFacts, f => f is WorldInteractionFact { TargetId: "well", Verb: "use" });
                Assert.True(state.Variables["drank_well"].Boolean);

                // 3. Talk to 3D world NPC (`sage` at [3.5, 4.8, 0.0]): within reach!
                IReadOnlyList<PlayFact> talkFacts = runner.Execute("talk sage", DeterministicRandom.Shared);
                Assert.Contains(talkFacts, f => f is WorldInteractionFact { TargetId: "sage", Verb: "talk" });
                Assert.Contains(talkFacts, f => f is TextFact t && t.Text.Contains("Check the upper ledge", StringComparison.Ordinal));

                // 4. Walk near elevated chest [6.2, 6.0] (chest is at [8.0, 6.0, 2.3], elevated above eye height 1.5!):
                // Elevation-tolerant forward cone acquires elevated chest even with level pitch!
                runner.Execute("goto 6.2 6.0", DeterministicRandom.Shared);
                IReadOnlyList<PlayFact> t2 = runner.Execute("targets", DeterministicRandom.Shared);
                WorldTargetsFact targets2 = Assert.Single(t2.OfType<WorldTargetsFact>());
                Assert.Contains(targets2.Candidates, c => c.Id == "upper_chest" && c.InReach && c.InSight && c.Acquirable && c.Locked && c.Trapped);

                // Locked refusal on `open upper_chest`, then `pick upper_chest` unlocks it!
                IReadOnlyList<PlayFact> lockedOpen = runner.Execute("open upper_chest", DeterministicRandom.Shared);
                Assert.Contains(lockedOpen, f => f is RefusedFact r && r.Reason.Contains("locked", StringComparison.OrdinalIgnoreCase));

                IReadOnlyList<PlayFact> pickFacts = runner.Execute("pick upper_chest", DeterministicRandom.Shared);
                Assert.Contains(pickFacts, f => f is WorldInteractionFact { TargetId: "upper_chest", Verb: "pick" });

                // Disarm the trap on upper_chest, then open it for gold + dagger!
                IReadOnlyList<PlayFact> disarmFacts = runner.Execute("disarm upper_chest", DeterministicRandom.Shared);
                Assert.Contains(disarmFacts, f => f is WorldTrapFact { TargetId: "upper_chest", Disarmed: true });

                decimal goldBefore = state.Party.Sum(m => m.Balances.GetValueOrDefault("gold"));
                IReadOnlyList<PlayFact> openChest = runner.Execute("open upper_chest", DeterministicRandom.Shared);
                Assert.Contains(openChest, f => f is WorldInteractionFact { TargetId: "upper_chest", Verb: "open" });
                Assert.True(state.Party.Sum(m => m.Balances.GetValueOrDefault("gold")) > goldBefore);
                Assert.Contains(state.CarriedItems, i => i.Id == "dagger");

                // 5. Armed trap test on `trapped_box` at [6.5, 8.0, 0.5]: opening without disarming springs trap!
                decimal hpBeforeTrap = state.Party[0].Tracks["hit_points"].Current!.Value;
                IReadOnlyList<PlayFact> springFacts = runner.Execute("open trapped_box", DeterministicRandom.Shared);
                Assert.Contains(springFacts, f => f is WorldTrapFact { TargetId: "trapped_box", Disarmed: false });
                Assert.True(state.Party[0].Tracks["hit_points"].Current!.Value < hpBeforeTrap, "Opening armed trapped chest should deal trap damage.");

                // 6. Perception-gated secret discovery via `search`: reveals `hidden_lever` at [8.5, 6.8, 1.2],
                // which then becomes acquirable and toggles the `place_mesh` sliding door `vault_gate`!
                IReadOnlyList<PlayFact> searchFacts = runner.Execute("search", DeterministicRandom.Shared);
                Assert.Contains(searchFacts, f => f is WorldSecretFoundFact { TargetId: "hidden_lever" });
                Assert.True(WorldInteractionDomain.StateOf(state.Domains).IsSecretDiscovered(hall.QualifiedId, "hidden_lever"));

                IReadOnlyList<PlayFact> useSecret = runner.Execute("use hidden_lever", DeterministicRandom.Shared);
                Assert.Contains(useSecret, f => f is WorldInteractionFact { TargetId: "hidden_lever" });
                Assert.Contains(useSecret, f => f is PlaceSwitchFact { SwitchId: "secret_bridge", Visible: true });

                // 7. 3D place_mesh sliding door (`vault_gate`) locked by `brass_key`: `use brass_key on vault_gate` unlocks and opens!
                runner.Execute("goto 10.5 6.0", DeterministicRandom.Shared);
                IReadOnlyList<PlayFact> doorLocked = runner.Execute("open vault_gate", DeterministicRandom.Shared);
                // Hero already starts with brass_key, so `open vault_gate` unlocks with key and opens the sliding place_mesh door!
                Assert.Contains(doorLocked, f => f is PlaceDoorFact { DoorId: "vault_gate", TargetOpen: true });

                // 8. Verify projection slices (`world_interaction` and `automap`)!
                DomainContext projCtx = new CampaignContext(runner, null, []);
                JsonNode? wiSlice = rules.Domains.Slices.Single(s => s.Key == "world_interaction").Project(projCtx);
                Assert.NotNull(wiSlice);
                Assert.NotNull(wiSlice!["candidates"]);

                // 9. Automap: explored cells grew as party walked east, wall-occluded north corner stayed unexplored,
                // landmarks appear on explored cells, and enabling live detection reveals undiscovered/distant markers
                // WITHOUT adding explored cells!
                AutomapState automapState = AutomapDomain.StateOf(state.Domains);
                AreaAutomapBits bits = automapState.Areas[hall.QualifiedId];
                int exploredBeforeDetect = bits.ExploredCount();
                Assert.True(exploredBeforeDetect > 15, $"Expected explored cells along walked path, got {exploredBeforeDetect}.");
                Assert.True(bits.IsExplored(2, 6));
                Assert.True(bits.IsExplored(10, 6));
                Assert.False(bits.IsExplored(15, 1), "Far unexplored corner should remain unexplored.");

                // Enable live detection (`detect_on = true`) -> reveals `far_chest` and `far_secret` without marking their cells explored!
                state.Variables["detect_on"] = RustyTales.Kernel.Expressions.Value.Of(true);
                IReadOnlyList<PlayFact> mapFacts = runner.Execute("map", DeterministicRandom.Shared);
                AutomapFact mapFact = Assert.Single(mapFacts.OfType<AutomapFact>());
                Assert.Equal(exploredBeforeDetect, mapFact.ExploredCount);
                Assert.Contains(mapFact.Landmarks, l => l.Id == "well");
                Assert.Contains(mapFact.Detected, d => d.Id == "far_chest" && d.Scope == "treasure");
                Assert.Contains(mapFact.Detected, d => d.Id == "far_secret" && d.Scope == "secrets");
                Assert.False(bits.IsExplored(15, 1), "Live detection must NOT mark cells explored.");

                JsonNode? amSlice = rules.Domains.Slices.Single(s => s.Key == "automap").Project(projCtx);
                Assert.NotNull(amSlice);
                Assert.Equal(exploredBeforeDetect, amSlice!["explored_count"]!.GetValue<int>());
                Assert.NotNull(amSlice["party"]!["yaw"]);
                Assert.True(amSlice["detected"]!.AsArray().Count >= 2);

                // 10. Save & reload preserves BOTH automap explored bitset AND world_interaction progress!
                string savedJson = SaveFile.ToJson(state, set);
                Assert.Contains("\"automap\"", savedJson, StringComparison.Ordinal);
                Assert.Contains("\"world_interaction\"", savedJson, StringComparison.Ordinal);

                List<ModuleDiagnostic> problems = [];
                CampaignState? reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "wi_automap_save.json", set, problems);
                Assert.NotNull(reloaded);
                Assert.Empty(problems);

                AreaAutomapBits restoredBits = AutomapDomain.StateOf(reloaded!.Domains).Areas[hall.QualifiedId];
                Assert.Equal(bits.ExploredCount(), restoredBits.ExploredCount());
                Assert.Equal(bits.ToBase64(), restoredBits.ToBase64());
                Assert.True(restoredBits.IsExplored(2, 6));
                Assert.True(restoredBits.IsExplored(10, 6));
                Assert.False(restoredBits.IsExplored(15, 1));

                WorldInteractionState restoredWi = WorldInteractionDomain.StateOf(reloaded.Domains);
                Assert.True(restoredWi.IsOpened(hall.QualifiedId, "upper_chest"));
                Assert.True(restoredWi.IsUnlocked(hall.QualifiedId, "upper_chest"));
                Assert.True(restoredWi.IsUnlocked(hall.QualifiedId, "vault_gate"));
                Assert.True(restoredWi.IsTrapDisarmed(hall.QualifiedId, "upper_chest"));
                Assert.True(restoredWi.IsSecretDiscovered(hall.QualifiedId, "hidden_lever"));
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });

        // Schema discoverability for area.interactables, area.automap, and continuous.reticle!
        using StringWriter areaSchema = new();
        Assert.Equal(0, TalesCli.Run(["schema", "area"], areaSchema, scratch.Root));
        string schemaText = areaSchema.ToString();
        Assert.Contains("interactables", schemaText, StringComparison.Ordinal);
        Assert.Contains("automap", schemaText, StringComparison.Ordinal);
        Assert.Contains("reticle", schemaText, StringComparison.Ordinal);
    }

    private static string WriteReticleAutomapFixture(TempModules scratch)
    {
        Rules.WriteSmallRuleset(scratch);
        scratch.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }""");
        scratch.Write("rules/gold.json", """{ "type": "currency", "id": "gold", "name": "Gold" }""");
        scratch.Write("rules/items.json", """
            [
              { "type": "item", "id": "dagger", "name": "Silver Dagger", "kind": "weapon", "cost": 10, "currency": "gold", "weight": 1 },
              { "type": "item", "id": "brass_key", "name": "Brass Key", "kind": "gear", "cost": 1, "currency": "gold", "weight": 0 }
            ]
            """);
        scratch.Write("rules/loot.json", """
            {
              "type": "loot-table",
              "id": "chest_loot",
              "currency": "gold",
              "amount": "25",
              "entries": [{ "item": "dagger", "weight": 1 }]
            }
            """);
        scratch.Write("rules/checks.json", """
            [
              { "type": "check", "id": "always_pass", "name": "Skill Check", "roll": "20", "target": "10", "succeeds": "at-least" },
              { "type": "check", "id": "perception_check", "name": "Perception", "roll": "self.str + 10", "target": "15", "succeeds": "at-least" }
            ]
            """);

        scratch.Module("art", "assets");
        string campDir = scratch.Module("wi", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        scratch.Write("wi/vars.json", """
            [
              { "type": "variable", "id": "drank_well", "value_type": "boolean", "initial": false },
              { "type": "variable", "id": "detect_on", "value_type": "boolean", "initial": false }
            ]
            """);
        scratch.Write("wi/events.json", """
            [
              { "type": "event", "id": "sage_talk", "kind": "text", "text": "The sage nods: Check the upper ledge and search near the east wall." }
            ]
            """);
        scratch.Write("wi/hero.json", """
            { "type": "character", "id": "ada", "name": "Ada",
              "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
              "stats": { "str": 14 },
              "progression": { "creation": "rules:c", "levels": [{ "class": "rules:warrior", "gain": 20 }], "experience": 0 },
              "belongings": { "balances": { "gold": 5 }, "equipment": ["rules:brass_key"] } }
            """);

        scratch.Write("wi/hall.json", """
            {
              "type": "area",
              "id": "hall",
              "name": "3D Vault Hall",
              "renderer": "place_mesh",
              "clock": { "mode": "real_time" },
              "continuous": {
                "bounds": { "min": [0, 0, -1], "max": [18, 12, 8] },
                "eye_height": 1.5,
                "walk_speed": 6.0,
                "reticle": { "reach": 3.5, "cone_angle": 45, "elevation_tolerance": 55, "scan_radius": 14.0 },
                "geometry": {
                  "floor_z": 0.0,
                  "boxes": [
                    { "min": [6.0, 1.0, 0.0], "max": [7.5, 4.5, 4.0] }
                  ]
                }
              },
              "place_mesh": {
                "materials": [
                  { "id": "stone", "color": "#777777" },
                  { "id": "iron", "color": "#556677" }
                ],
                "parts": [
                  { "id": "floor", "material": "stone", "boxes": [{ "min": [0, 0, -0.5], "max": [18, 12, 0] }] },
                  { "id": "wall_block", "material": "stone", "boxes": [{ "min": [6.0, 1.0, 0.0], "max": [7.5, 4.5, 4.0] }] },
                  { "id": "gate_slab", "material": "iron", "door": "vault_gate", "boxes": [{ "min": [12.0, 5.2, 0.0], "max": [12.4, 6.8, 3.0] }] },
                  { "id": "bridge_slab", "material": "stone", "switch": "secret_bridge", "starts_hidden": true, "starts_ethereal": true, "boxes": [{ "min": [13.0, 5.0, 0.0], "max": [15.0, 7.0, 0.2] }] }
                ],
                "doors": [
                  { "id": "vault_gate", "travel": [0, 0, 3.0], "duration_ms": 400 }
                ],
                "switches": [
                  { "id": "secret_bridge", "starts_hidden": true, "starts_ethereal": true }
                ]
              },
              "interactables": [
                {
                  "id": "well",
                  "name": "Crystal Well",
                  "kind": "well",
                  "pos": [4.2, 6.0, 0.8],
                  "radius": 0.6,
                  "set": { "drank_well": "true" },
                  "text": "Cool water refreshes you."
                },
                {
                  "id": "sage",
                  "name": "Elder Sage",
                  "kind": "character",
                  "pos": [3.5, 4.8, 0.0],
                  "radius": 0.5,
                  "event": "sage_talk"
                },
                {
                  "id": "upper_chest",
                  "name": "Upper Ledge Chest",
                  "kind": "chest",
                  "pos": [8.0, 6.0, 2.3],
                  "radius": 0.6,
                  "locked": true,
                  "lock_check": "rules:always_pass",
                  "trap": {
                    "disarm_check": "rules:always_pass",
                    "text": "A poison needle snaps!",
                    "operations": [{ "op": "damage", "track": "rules:hit_points", "amount": "4" }]
                  },
                  "loot_table": "rules:chest_loot"
                },
                {
                  "id": "trapped_box",
                  "name": "Trapped Strongbox",
                  "kind": "chest",
                  "pos": [6.5, 8.0, 0.5],
                  "radius": 0.6,
                  "trap": {
                    "disarm_check": "rules:always_pass",
                    "text": "A dart fires from the clasp!",
                    "operations": [{ "op": "damage", "track": "rules:hit_points", "amount": "3" }]
                  },
                  "currency": "rules:gold",
                  "amount": "5"
                },
                {
                  "id": "occluded_shrine",
                  "name": "Hidden Alcove Shrine",
                  "kind": "shrine",
                  "pos": [10.0, 2.0, 1.0],
                  "radius": 0.5,
                  "text": "An ancient blessing washes over you."
                },
                {
                  "id": "hidden_lever",
                  "name": "Concealed Wall Lever",
                  "kind": "lever",
                  "pos": [8.2, 6.8, 1.2],
                  "radius": 0.5,
                  "switch": "secret_bridge",
                  "perception": {
                    "check": "rules:perception_check",
                    "discover_text": "You spot a concealed lever flush with the stone."
                  }
                },
                {
                  "id": "vault_gate",
                  "name": "Vault Gate",
                  "kind": "door",
                  "pos": [12.2, 6.0, 1.5],
                  "radius": 0.8,
                  "door": "vault_gate",
                  "locked": true,
                  "key": "rules:brass_key"
                },
                {
                  "id": "far_chest",
                  "name": "Far Corner Chest",
                  "kind": "chest",
                  "pos": [16.5, 1.5, 0.5],
                  "radius": 0.5,
                  "currency": "rules:gold",
                  "amount": "50"
                },
                {
                  "id": "far_secret",
                  "name": "Distant Secret Cache",
                  "kind": "secret",
                  "pos": [16.5, 10.5, 1.0],
                  "radius": 0.5,
                  "perception": {
                    "min_stat": "str",
                    "threshold": 12
                  }
                }
              ],
              "automap": {
                "cell_size": 1.0,
                "origin": [0.0, 0.0],
                "sight_radius": 4.5,
                "los": true,
                "rows": [
                  "##################",
                  "#.....##.........#",
                  "#.....##.........#",
                  "#.....##.........#",
                  "#.....##.........#",
                  "#...........+....#",
                  "#...........+....#",
                  "#................#",
                  "#................#",
                  "#................#",
                  "#................#",
                  "##################"
                ],
                "detect": [
                  { "when": "campaign.var.detect_on", "scope": "treasure", "label": "Detect Treasure" },
                  { "when": "campaign.var.detect_on", "scope": "secrets", "label": "Detect Secrets" }
                ]
              },
              "entries": {
                "start": { "at": [2, 6], "pos": [2.0, 6.0, 0.0], "facing": "east", "yaw": 90 }
              }
            }
            """);

        scratch.Write("wi/campaign.json", """
            {
              "type": "campaign",
              "id": "wi",
              "name": "World Interaction & Automap Test",
              "clock": { "mode": "real_time", "step_ms": 50 },
              "start": { "area": "hall", "entry": "start" },
              "party": { "min": 1, "max": 4 },
              "starting_party": ["ada"]
            }
            """);

        return campDir;
    }
}
