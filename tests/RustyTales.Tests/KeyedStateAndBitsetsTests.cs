using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Focused tests for #12006 (persistent keyed character/faction/area/campaign numeric maps,
/// first-class integer-indexed bitsets, stable character IDs across reorder/area/save-load,
/// documented auto resolution order, expressions, inline ops, TS ops/queries, and schema).
/// </summary>
public sealed class KeyedStateAndBitsetsTests
{
    [Fact]
    public void KeyedMaps_Bitsets_StableCharacterIdentity_Persistence_Expressions_And_AutoResolution()
    {
        using TempModules scratch = new();
        WriteKeyedStateFixture(scratch);
        string rulesDir = Path.Combine(scratch.Root, "ks-rules");
        string campDir = Path.Combine(scratch.Root, "ks-camp");

        foreach (string dir in new[] { rulesDir, campDir })
        {
            using StringWriter sw = new();
            Assert.True(TalesCli.Run(["module", "validate", dir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        // Verify generated tales.d.ts documents keyed maps, bitsets, and stable character id:
        string dts = File.ReadAllText(Path.Combine(campDir, "scripts", "out", "tales.d.ts"));
        Assert.Contains("map_set", dts, StringComparison.Ordinal);
        Assert.Contains("map_entries", dts, StringComparison.Ordinal);
        Assert.Contains("bit_toggle", dts, StringComparison.Ordinal);
        Assert.Contains("bit_list", dts, StringComparison.Ordinal);
        Assert.Contains("readonly id: string;", dts, StringComparison.Ordinal);

        // Verify `tales schema expressions` documents the new functions:
        using (StringWriter exprSchema = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "expressions"], exprSchema, RepoRoot, TalesDomains.Default));
            string txt = exprSchema.ToString();
            Assert.Contains("map_get", txt, StringComparison.Ordinal);
            Assert.Contains("bit_test", txt, StringComparison.Ordinal);
            Assert.Contains("bit_first", txt, StringComparison.Ordinal);
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42));
        runner.Begin(DeterministicRandom.Shared);

        // 1) Two party members have distinct stable IDs even before any reorder!
        Assert.Equal(2, runner.State.Party.Count);
        string id0 = runner.State.Party[0].EffectiveId;
        string id1 = runner.State.Party[1].EffectiveId;
        Assert.False(string.IsNullOrWhiteSpace(id0));
        Assert.False(string.IsNullOrWhiteSpace(id1));
        Assert.NotEqual(id0, id1);

        // 2) Populate character-scoped NPC affinity (signed, integer & string keys), faction attitude matrix,
        //    area-scoped bitset, and campaign-scoped maps/bitsets via TS script ops!
        IReadOnlyList<PlayFact> seedFacts = runner.Execute("seed-state", DeterministicRandom.Shared);
        Assert.DoesNotContain(seedFacts, f => f is RefusedFact);

        // Verify deterministic queries before reorder/transition:
        string probe1 = string.Join("\n", runner.Execute("probe-state", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains($"char0_id={id0}", probe1, StringComparison.Ordinal);
        Assert.Contains("aff_12=15", probe1, StringComparison.Ordinal);
        Assert.Contains("aff_missing=-99", probe1, StringComparison.Ordinal);
        Assert.Contains("fac_att=-35", probe1, StringComparison.Ordinal);
        Assert.Contains("entries=12:15,npc_smith:-4", probe1, StringComparison.Ordinal);
        Assert.Contains("bits_test=true|false", probe1, StringComparison.Ordinal);
        Assert.Contains("bits_stats=count=3|first=2|list=2,7,14", probe1, StringComparison.Ordinal);
        // Auto resolution order: character overrides area overrides campaign:
        Assert.Contains("auto_layer=100", probe1, StringComparison.Ordinal);

        // 3) Reorder party (swap member 1 and member 2) and transition to area `vault`:
        //    Character's keyed affinity map & bitset MUST stay attached to that exact character by stable ID!
        runner.Execute("reorder 2 1", DeterministicRandom.Shared);
        Assert.Equal(id1, runner.State.Party[0].EffectiveId);
        Assert.Equal(id0, runner.State.Party[1].EffectiveId);

        runner.Execute("act go_vault", DeterministicRandom.Shared);
        Assert.Equal("ks-camp:vault", runner.State.Area.QualifiedId);

        // 4) Run inline data event ops (`map_add`, `bit_toggle`, `map_remove`) and evaluate expression guards (`map_get`, `bit_test`, `bit_count`, `bit_first`, `self.id`):
        IReadOnlyList<PlayFact> evtFacts = runner.Execute("act check_ops", DeterministicRandom.Shared);
        string evtText = string.Join("\n", evtFacts.Select(f => f.Describe()));
        Assert.Contains("Expression gate passed!", evtText, StringComparison.Ordinal);

        // 5) Save and reload -> EVERY character map, faction matrix, area bitset, campaign map/bitset, and stable character ID survives!
        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "ks-save.json", set, problems);
        Assert.NotNull(loaded);
        Assert.Empty(problems);

        CampaignRunner reloaded = new(rules, loaded!);
        Assert.Equal(id1, reloaded.State.Party[0].EffectiveId);
        Assert.Equal(id0, reloaded.State.Party[1].EffectiveId);
        // Character 0 (now at party index 1!) kept its exact affinity map + inline map_add (+5 on key 12 -> 20) & map_remove (npc_smith removed)!
        Assert.Equal(20m, KeyedState.GetMapValue(rules, reloaded.State, $"character:{id0}", "npc_affinity", "12"));
        Assert.False(KeyedState.HasMapKey(rules, reloaded.State, $"character:{id0}", "npc_affinity", "npc_smith"));
        // Faction 2D attitude matrix survived with signed negative value:
        Assert.Equal(-35m, KeyedState.GetMapValue(rules, reloaded.State, "faction:umpani", "attitude", "t_rang"));
        // Area bitset for `hall` survived even while party is in `vault`, and inline `bit_toggle` flipped bit 7 off!
        Assert.Equal([2, 14], KeyedState.ListBits(rules, reloaded.State, "area:ks-camp:hall", "level_flags"));
        Assert.Equal(2, KeyedState.FirstSetBit(rules, reloaded.State, "area:ks-camp:hall", "level_flags"));
        Assert.Equal(2, KeyedState.CountBits(rules, reloaded.State, "area:ks-camp:hall", "level_flags"));
        // Empty bitset returns first = -1 and count = 0:
        Assert.Equal(-1, KeyedState.FirstSetBit(rules, reloaded.State, "campaign", "empty_bits"));
        Assert.Equal(0, KeyedState.CountBits(rules, reloaded.State, "campaign", "empty_bits"));
        // Area-level auto resolution in `vault` (where `layer` isn't on member 0 or vault) falls through to campaign value 10!
        Assert.Equal(10m, KeyedState.GetMapValue(rules, reloaded.State, "auto", "layer", "v"));
    }

    private static void WriteKeyedStateFixture(TempModules scratch)
    {
        scratch.Manifest("tiny-art", """
            { "format": 1, "id": "tiny-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        scratch.Manifest("ks-rules", """
            { "format": 1, "id": "ks-rules", "kind": "ruleset", "version": "0.1.0", "title": "KS Rules", "requires": [], "provenance": "Test." }
            """);
        scratch.Write(Path.Combine("ks-rules", "rules.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "class", "id": "scout", "name": "Scout", "levels": [{ "xp": 0, "hp": "15" }] }
            ]
            """);
        scratch.Manifest("ks-camp", """
            {
              "format": 1,
              "id": "ks-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Keyed State Camp",
              "requires": [
                { "id": "ks-rules", "version": "^0.1.0" },
                { "id": "tiny-art", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/ks.ts"] }
            }
            """);
        scratch.Write(Path.Combine("ks-camp", "world.json"), """
            [
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [1, 0], "facing": "east" } }
              },
              {
                "type": "area",
                "id": "vault",
                "name": "Vault",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [1, 0], "facing": "east" } }
              },
              { "type": "event", "id": "to_vault", "kind": "teleport", "area": "vault", "entry": "start" },
              {
                "type": "event",
                "id": "check_ops_ev",
                "kind": "effect",
                "member": 2,
                "operations": [
                  { "op": "map_add", "scope": "character", "map": "npc_affinity", "key": "12", "amount": "5" },
                  { "op": "map_remove", "scope": "character", "map": "npc_affinity", "key": "'npc_smith'" },
                  { "op": "bit_toggle", "scope": "area:ks-camp:hall", "bitset": "level_flags", "index": "7" }
                ],
                "next": "check_gate_ev"
              },
              {
                "type": "event",
                "id": "check_gate_ev",
                "kind": "branch",
                "branches": [
                  {
                    "when": "map_get('faction:umpani', 'attitude', 't_rang') == -35 and map_get('character:ks-camp:ada', 'npc_affinity', 12) == 20 and not bit_test('area:ks-camp:hall', 'level_flags', 7) and bit_count('area:ks-camp:hall', 'level_flags') == 2 and bit_first('area:ks-camp:hall', 'level_flags') == 2",
                    "next": "gate_ok"
                  }
                ],
                "otherwise": "gate_fail"
              },
              { "type": "event", "id": "gate_ok", "kind": "text", "text": "Expression gate passed!" },
              { "type": "event", "id": "gate_fail", "kind": "text", "text": "Expression gate failed." },
              {
                "type": "npc",
                "id": "ada",
                "character": {
                  "name": "Ada",
                  "levels": [{ "class": "ks-rules:scout", "gain": 15 }],
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 15, "max": 15 } }
                }
              },
              {
                "type": "npc",
                "id": "bram",
                "character": {
                  "name": "Bram",
                  "levels": [{ "class": "ks-rules:scout", "gain": 15 }],
                  "attributes": { "str": 11 },
                  "tracks": { "hp": { "current": 15, "max": 15 } }
                }
              },
              {
                "type": "campaign",
                "id": "ks",
                "name": "KS Camp",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "actions": [
                  { "id": "go_vault", "label": "Go Vault", "event": "to_vault" },
                  { "id": "check_ops", "label": "Check Ops", "event": "check_ops_ev" }
                ],
                "starting_party": ["ada", "bram"]
              }
            ]
            """);
        scratch.Write(Path.Combine("ks-camp", "scripts", "ks.ts"), """
            command("seed-state", () => {
              const p = party();
              const first = p[0];
              if (!first) return;
              const c0 = `character:${first.id}`;
              op({ op: "map_set", scope: c0, map: "npc_affinity", key: 12, value: 10 });
              op({ op: "map_add", scope: c0, map: "npc_affinity", key: 12, amount: 5 });
              op({ op: "map_set", scope: c0, map: "npc_affinity", key: "npc_smith", value: -4 });

              op({ op: "map_set", scope: "faction:umpani", map: "attitude", key: "t_rang", value: -35 });

              op({ op: "bit_set", scope: "area", bitset: "level_flags", index: 14, value: true });
              op({ op: "bit_set", scope: "area", bitset: "level_flags", index: 2, value: true });
              op({ op: "bit_set", scope: "area", bitset: "level_flags", index: 7, value: true });
              op({ op: "bit_set", scope: "area", bitset: "level_flags", index: 9, value: true });
              op({ op: "bit_clear", scope: "area", bitset: "level_flags", index: 9 });

              // Resolution order layering: campaign=10, area=50, char0=100
              op({ op: "map_set", scope: "campaign", map: "layer", key: "v", value: 10 });
              op({ op: "map_set", scope: "area", map: "layer", key: "v", value: 50 });
              op({ op: "map_set", scope: c0, map: "layer", key: "v", value: 100 });
            });

            command("probe-state", () => {
              const p = party();
              const first = p[0];
              if (!first) return;
              const c0 = `character:${first.id}`;
              say(`char0_id=${first.id}`);
              say(`aff_12=${map_get(c0, "npc_affinity", "12")}`);
              say(`aff_missing=${map_get(c0, "npc_affinity", "99", -99)}`);
              say(`fac_att=${map_get("faction:umpani", "attitude", "t_rang")}`);
              const ents = map_entries(c0, "npc_affinity").map(e => `${e.key}:${e.value}`).join(",");
              say(`entries=${ents}`);
              say(`bits_test=${bit_test("area", "level_flags", 7)}|${bit_test("area", "level_flags", 9)}`);
              say(`bits_stats=count=${bit_count("area", "level_flags")}|first=${bit_first("area", "level_flags")}|list=${bit_list("area", "level_flags").join(",")}`);
              say(`auto_layer=${map_get("auto", "layer", "v")}`);
            });
            """);
    }

    private static string RepoRoot
    {
        get
        {
            DirectoryInfo? dir = new(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RustyTales.slnx")))
            {
                dir = dir.Parent;
            }

            return dir!.FullName;
        }
    }
}
