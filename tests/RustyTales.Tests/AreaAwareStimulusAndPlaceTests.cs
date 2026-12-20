using System.Text;
using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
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

            string membersOut = string.Join("\n", runner.Execute("members", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("Goblin Scout (scout_a) of Goblin Scout: hp 8/10", membersOut, StringComparison.Ordinal);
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

    private static void WriteTwoFloorUnderworldsStyleFixture(TempModules scratch)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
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
                "type": "material",
                "id": "flammable",
                "name": "Flammable",
                "tag": "wood",
                "catches": [{ "on": "fire", "at_least": 1, "becomes": "burning" }]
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

            command("ignite-worn-torch", () => {
              const p = slice("party")[0];
              if (!p) return;
              const worn = p.equipment.find(i => i.local_id === "pitch_torch");
              if (!worn) return;
              op({ op: "deliver_stimulus", stimulus: "uw-rules:fire", target: worn.place, amount: 1 });
            });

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
