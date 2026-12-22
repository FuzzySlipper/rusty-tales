using System.Text;
using System.Text.Json;
using System.Diagnostics;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using Xunit;
using Xunit.Abstractions;

namespace RustyTales.Tests;

/// <summary>
/// Focused tests for #12006 (persistent keyed character/faction/area/campaign numeric maps,
/// first-class integer-indexed bitsets, stable character IDs across reorder/area/save-load,
/// documented auto resolution order, expressions, inline ops, TS ops/queries, and schema).
/// </summary>
public sealed class KeyedStateAndBitsetsTests(ITestOutputHelper output)
{
    [Fact]
    public void SelectorUsesIdsBeforePartyNumbersAndRejectsAmbiguousNames()
    {
        Character first = new() { Id = "tale.guard.1", Name = "Guard", Modules = [], Race = null };
        Character second = new() { Id = "tale.guard.2", Name = "Guard", Modules = [], Race = null };
        List<Character> party = [second, first];

        Assert.False(CharacterSelector.TryPartyMember(party, "Guard", aliases: true, out _, out bool ambiguous));
        Assert.True(ambiguous);
        Assert.True(CampaignRunner.TryResolveMemberToken(party, first.Id, out int selected));
        Assert.Equal(2, selected);
        first.Name = "Captain";
        Assert.True(CampaignRunner.TryResolveMemberToken(party, first.Id, out selected));
        Assert.Equal(2, selected);
    }

    [Fact]
    public void TwoHundredCharacters_SaveOnceAndRoundTrip()
    {
        using TempModules scratch = new();
        WriteKeyedStateFixture(scratch);
        string campDir = Path.Combine(scratch.Root, "ks-camp");
        using (StringWriter validation = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["module", "validate", campDir, "--json"], validation, scratch.Root, TalesDomains.Default));
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        Definition scout = rules.Find(DefinitionTypes.Class, "ks-rules:scout", out _)!;
        IReadOnlyList<ModuleStamp> stamps = [new ModuleStamp("ks-rules", new ModuleVersion(0, 1, 0))];
        List<Character> people = [];
        for (int index = 0; index < 200; index++)
        {
            Character character = new() { Name = $"Porter {index}", Modules = stamps, Race = null };
            character.Levels.Add(new LevelTaken(scout, 15m, []));
            character.Attributes["str"] = 12;
            character.Tracks["hp"] = new TrackValue { Current = 15, Max = 15 };
            people.Add(character);
        }

        CampaignState state = CampaignRunner.NewState(rules, campaign, people.Take(2), 7, people.Skip(2));
        _ = SaveFile.ToJson(state, set); // Warm the serializer before measuring.
        Stopwatch timer = Stopwatch.StartNew();
        string saved = SaveFile.ToJson(state, set);
        timer.Stop();
        output.WriteLine($"200 characters: {Encoding.UTF8.GetByteCount(saved)} bytes, save {timer.Elapsed.TotalMilliseconds:F3} ms (warm, one run).");

        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "two-hundred.json", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(loaded);
        Assert.Equal(200, loaded.Characters.AllCharacters.All.Count());
        Assert.Equal(2, loaded.Party.Count);
        Assert.Equal(198, loaded.Roster.Count);
    }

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
        Assert.Null(KeyedState.FindCharacter(runner.State, ""));
        Assert.Null(KeyedState.FindCharacter(runner.State, runner.State.Party[0].Name));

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
        runner.State.SelectedMember = 1;
        runner.Execute("reorder 2 1", DeterministicRandom.Shared);
        Assert.Equal(id1, runner.State.Party[0].EffectiveId);
        Assert.Equal(id0, runner.State.Party[1].EffectiveId);
        Assert.Equal(2, runner.State.SelectedMember);

        runner.Execute("act go_vault", DeterministicRandom.Shared);
        Assert.Equal("ks-camp:vault", runner.State.Area.QualifiedId);

        // 4) Run inline data event ops (`map_add`, `bit_toggle`, `map_remove`) and evaluate expression guards (`map_get`, `bit_test`, `bit_count`, `bit_first`, `self.id`):
        IReadOnlyList<PlayFact> evtFacts = runner.Execute("act check_ops", DeterministicRandom.Shared);
        string evtText = string.Join("\n", evtFacts.Select(f => f.Describe()));
        Assert.Contains("Expression gate passed!", evtText, StringComparison.Ordinal);

        // 5) Save and reload -> EVERY character map, faction matrix, area bitset, campaign map/bitset, and stable character ID survives!
        string savedJson = SaveFile.ToJson(runner.State, set);
        using (JsonDocument document = JsonDocument.Parse(savedJson))
        {
            JsonElement savedParty = document.RootElement.GetProperty("sections").GetProperty("party").GetProperty("state");
            Assert.Equal(2, savedParty.GetProperty("characters").GetArrayLength());
            Assert.Equal(id1, savedParty.GetProperty("members")[0].GetString());
            Assert.Equal(id0, savedParty.GetProperty("members")[1].GetString());
            Assert.Equal(id0, savedParty.GetProperty("selected").GetString());
        }
        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "ks-save.json", set, problems);
        Assert.NotNull(loaded);
        Assert.Empty(problems);

        CampaignRunner reloaded = new(rules, loaded!);
        Assert.Equal(id1, reloaded.State.Party[0].EffectiveId);
        Assert.Equal(id0, reloaded.State.Party[1].EffectiveId);
        Assert.Same(reloaded.State.Party[1], reloaded.State.Characters.AllCharacters.Find(id0));
        Assert.Equal(2, reloaded.State.SelectedMember);
        // Character 0 (now at party index 1!) kept its exact affinity map + inline map_add (+5 on key 12.0 -> 20) & map_remove (npc_smith removed)!
        Assert.Equal(20m, KeyedState.GetMapValue(rules, reloaded.State, $"character:{id0}", "npc_affinity", "12"));
        Assert.False(KeyedState.HasMapKey(rules, reloaded.State, $"character:{id0}", "npc_affinity", "npc_smith"));
        // Faction 2D attitude matrix survived with signed negative value:
        Assert.Equal(-35m, KeyedState.GetMapValue(rules, reloaded.State, "faction:umpani", "attitude", "t_rang"));
        // Area bitset for `hall` survived even while party is in `vault`, and inline `bit_toggle` flipped bit 7 off!
        Assert.Equal([2, 14], KeyedState.ListBits(rules, reloaded.State, "area:ks-camp:hall", "level_flags"));
        Assert.Equal(2, KeyedState.FirstSetBit(rules, reloaded.State, "area:ks-camp:hall", "level_flags"));
        Assert.Equal(2, KeyedState.CountBits(rules, reloaded.State, "area:ks-camp:hall", "level_flags"));
        // Campaign bitset (world_flags bit 5) persisted across save/load and is readable by script & expression (R12006-6)!
        Assert.True(KeyedState.TestBit(rules, reloaded.State, "campaign", "world_flags", 5));
        string worldFlagProbe = string.Join("\n", reloaded.Execute("probe-world-flag", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("world_flag_5=true", worldFlagProbe, StringComparison.Ordinal);
        // Empty bitset returns first = -1 and count = 0:
        Assert.Equal(-1, KeyedState.FirstSetBit(rules, reloaded.State, "campaign", "empty_bits"));
        Assert.Equal(0, KeyedState.CountBits(rules, reloaded.State, "campaign", "empty_bits"));
        // Area-level auto resolution in `vault` (where `layer` isn't on member 0 or vault) falls through to campaign value 10!
        Assert.Equal(10m, KeyedState.GetMapValue(rules, reloaded.State, "auto", "layer", "v"));

        // 6) Area-scoped expression reads the area passed in Scope (hall) rather than the party's current area (vault) (R12006-3):
        Definition hallArea = rules.Find(DefinitionTypes.Area, "ks-camp:hall", out _)!;
        Definition vaultArea = rules.Find(DefinitionTypes.Area, "ks-camp:vault", out _)!;
        Assert.True(reloaded.IsTrue(hallArea, "$.triggers[0].when"));
        Assert.True(reloaded.IsTrue(hallArea, "$.triggers[1].when"));
        Assert.False(reloaded.IsTrue(vaultArea, "$.triggers[0].when"));
        Assert.False(reloaded.IsTrue(vaultArea, "$.triggers[1].when"));

        // 7) Ally-targeted field spell reads and writes the same character context (caster self) for scope="character" (R12006-2):
        //    Party order is [Bram (1), Ada (2)]. Give Bram affinity 10, Ada affinity 2; Bram casts ally spell on Ada -> Bram becomes 11, Ada stays 2!
        KeyedState.SetMapValue(rules, reloaded.State, $"character:{id1}", "affinity", "npc", 10m);
        KeyedState.SetMapValue(rules, reloaded.State, $"character:{id0}", "affinity", "npc", 2m);
        IReadOnlyList<PlayFact> spellFacts = reloaded.Execute("cast 1 affinity_pulse 2", DeterministicRandom.Shared);
        Assert.DoesNotContain(spellFacts, f => f is RefusedFact);
        Assert.Equal(11m, KeyedState.GetMapValue(rules, reloaded.State, $"character:{id1}", "affinity", "npc"));
        Assert.Equal(2m, KeyedState.GetMapValue(rules, reloaded.State, $"character:{id0}", "affinity", "npc"));

        // 8) Combat action containing keyed inline op (`bit_set` on campaign world_flags bit 7) executes cleanly in turn-based combat (R12006-4):
        Assert.False(KeyedState.TestBit(rules, reloaded.State, "campaign", "world_flags", 7));
        reloaded.Execute("act fight_dummy", DeterministicRandom.Shared);
        CombatObservation? obs = reloaded.Fights.ObserveCombat(DeterministicRandom.Shared);
        Assert.NotNull(obs);
        CombatActionChoice markChoice = obs!.PendingDecision!.Actions.Single(a => a.Name == "Mark Flag");
        CampaignCombatCommandResult markRes = reloaded.Fights.SubmitCombat(
            new CombatCommand.UseAction(obs.ActiveActorId!, markChoice.Id, [markChoice.Targets.Single().Id], null),
            DeterministicRandom.Shared);
        Assert.True(markRes.Accepted, markRes.Reason ?? "combat keyed op refused");
        Assert.True(KeyedState.TestBit(rules, reloaded.State, "campaign", "world_flags", 7));
    }

    [Fact]
    public void SavedCharactersWithMissingIds_AreRefusedRatherThanReassigned()
    {
        using TempModules scratch = new();
        WriteKeyedStateFixture(scratch);
        string campDir = Path.Combine(scratch.Root, "ks-camp");
        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        // A character file is reusable input, but a saved campaign must retain its issued IDs.
        Definition scout = rules.Find(DefinitionTypes.Class, "ks-rules:scout", out _)!;
        IReadOnlyList<ModuleStamp> stamps = [new ModuleStamp("ks-rules", new ModuleVersion(0, 1, 0))];
        Character alex1 = new() { Name = "Alex", Id = "", Modules = stamps, Race = null };
        alex1.Levels.Add(new LevelTaken(scout, 15m, []));
        alex1.Attributes["str"] = 12;
        alex1.Tracks["hp"] = new TrackValue { Current = 15, Max = 15 };
        Character alex2 = new() { Name = "Alex", Id = "", Modules = stamps, Race = null };
        alex2.Levels.Add(new LevelTaken(scout, 15m, []));
        alex2.Attributes["str"] = 14;
        alex2.Tracks["hp"] = new TrackValue { Current = 15, Max = 15 };

        CampaignState state = CampaignRunner.NewState(rules, campaign, [alex1, alex2], seed: 7);
        alex1 = state.Party[0];
        alex2 = state.Party[1];
        Assert.NotEqual(alex1.Id, alex2.Id);
        state.Party[0].Id = "";
        string json = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState? resumed = SaveFile.Read(Encoding.UTF8.GetBytes(json), "missing-id.json", set, problems);
        Assert.Null(resumed);
        Assert.Contains(problems, problem => problem.Message.Contains("distinct ID", StringComparison.Ordinal));
    }

    [Fact]
    public void RecruitedNpcWithDuplicateEmbeddedId_And_MonsterAutoScopeCombatOp_ResolveCorrectly()
    {
        using TempModules scratch = new();
        WriteKeyedStateFixture(scratch);
        string rulesDir = Path.Combine(scratch.Root, "ks-rules");
        string campDir = Path.Combine(scratch.Root, "ks-camp");

        // Add a monster action that targets a non-leader party member with map_add scope="auto" (R12006-8):
        File.WriteAllText(Path.Combine(rulesDir, "monster_auto.json"), """
            [
              {
                "type": "action",
                "id": "alarm_bite",
                "name": "Alarm Bite",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": [
                  { "op": "damage", "track": "hp", "to": "target", "amount": "1" },
                  { "op": "map_add", "scope": "auto", "map": "encounters", "key": "'alarm'", "amount": "1" }
                ]
              },
              {
                "type": "monster",
                "id": "alarm_hound",
                "name": "Alarm Hound",
                "xp": 5,
                "tracks": { "hp": "100" },
                "actions": [{ "action": "alarm_bite" }]
              }
            ]
            """);

        // Add a second NPC definition (`ada_clone`) whose embedded character carries the SAME persisted id "ks-camp:ada",
        // plus a join event and an alarm_hound encounter:
        string worldPath = Path.Combine(campDir, "world.json");
        string world = File.ReadAllText(worldPath).TrimEnd();
        world = world[..^1] + """
            ,
              {
                "type": "npc",
                "id": "ada_clone",
                "character": {
                  "id": "ks-camp:ada",
                  "name": "Ada Twin",
                  "levels": [{ "class": "ks-rules:scout", "gain": 15 }],
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 15, "max": 15 } }
                }
              },
              { "type": "event", "id": "join_clone", "kind": "join", "npc": "ada_clone" },
              {
                "type": "encounter",
                "id": "hound_enc",
                "name": "Hound",
                "monsters": [{ "monster": "ks-rules:alarm_hound", "count": 1 }]
              },
              {
                "type": "event",
                "id": "fight_hound",
                "kind": "combat",
                "encounter": "hound_enc",
                "combat": "ks-rules:standard"
              }
            ]
            """;
        File.WriteAllText(worldPath, world);

        File.AppendAllText(Path.Combine(campDir, "scripts", "ks.ts"), """

            command("recruit-clone", () => {
              op({ op: "run_event", event: "ks-camp:join_clone" });
            });

            command("fight-hound", () => {
              op({ op: "run_event", event: "ks-camp:fight_hound" });
            });
            """);

        foreach (string dir in new[] { rulesDir, campDir })
        {
            using StringWriter sw = new();
            Assert.True(TalesCli.Run(["module", "validate", dir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42));
        runner.Begin(DeterministicRandom.Shared);

        // R12006-7: Recruiting `ada_clone` (whose embedded character has id "ks-camp:ada") MUST immediately assign a distinct ID!
        string origAdaId = runner.State.Party[0].EffectiveId;
        IReadOnlyList<PlayFact> joinFacts = runner.Execute("recruit-clone", DeterministicRandom.Shared);
        Assert.DoesNotContain(joinFacts, f => f is RefusedFact);
        Assert.Equal(3, runner.State.Party.Count);
        string cloneId = runner.State.Party[2].EffectiveId;
        Assert.NotEqual(origAdaId, cloneId);

        // Write affinity to cloneId, reorder clone to slot 1, resave & reload -> affinity stays on clone, orig Ada untouched!
        KeyedState.SetMapValue(rules, runner.State, $"character:{cloneId}", "affinity", "guide", 77m);
        runner.Execute("reorder 3 1 2", DeterministicRandom.Shared);
        Assert.Equal(cloneId, runner.State.Party[0].EffectiveId);
        Assert.Equal(origAdaId, runner.State.Party[1].EffectiveId);
        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> probs = [];
        CampaignState? reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "clone.json", set, probs);
        Assert.True(reloadedState is not null, string.Join(Environment.NewLine, probs));
        Assert.Equal(77m, KeyedState.GetMapValue(rules, reloadedState!, $"character:{cloneId}", "affinity", "guide"));
        Assert.Equal(0m, KeyedState.GetMapValue(rules, reloadedState, $"character:{origAdaId}", "affinity", "guide"));

        // Removing a written resident must not let the same definition create a new
        // person under its old ID, even after the campaign is reloaded.
        List<ModuleDiagnostic> removedProblems = [];
        CampaignState removed = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "before-removal.json", set, removedProblems)!;
        Assert.Empty(removedProblems);
        Character removedClone = removed.Party.Single(character => character.Id == cloneId);
        removed.Party.Remove(removedClone);
        Assert.True(removed.Characters.AllCharacters.Remove(removedClone));
        string afterRemoval = SaveFile.ToJson(removed, set);
        CampaignState removedReloaded = SaveFile.Read(Encoding.UTF8.GetBytes(afterRemoval), "after-removal.json", set, removedProblems)!;
        Assert.Empty(removedProblems);
        CampaignRunner withoutClone = new(rules, removedReloaded);
        Assert.Contains(withoutClone.Execute("recruit-clone", DeterministicRandom.Shared), fact => fact is RefusedFact);
        Assert.DoesNotContain(removedReloaded.Party, character => character.Id == cloneId);

        // R12006-8: Seed `encounters` map on leader (`cloneId` at Party[0]) ONLY; put non-leader (`bram` at Party[2]) at lowest HP
        // so Alarm Hound targets the non-leader -> `map_add` with `scope: "auto"` MUST resolve against leader (not target `who`)!
        CampaignRunner reloaded = new(rules, reloadedState);
        KeyedState.SetMapValue(rules, reloaded.State, $"character:{cloneId}", "encounters", "alarm", 10m);
        reloaded.State.Party[2].Tracks["hp"].Current = 3m;
        reloaded.Execute("fight-hound", DeterministicRandom.Shared);
        // Pass each party member's turn until Alarm Hound acts on non-leader Bram:
        for (int turn = 0; turn < 5; turn++)
        {
            CombatObservation? obs = reloaded.Fights.ObserveCombat(DeterministicRandom.Shared);
            if (obs?.PendingDecision is null)
            {
                break;
            }

            CombatActionChoice wait = obs.PendingDecision.Actions.Single(a => a.Name == "Wait");
            reloaded.Fights.SubmitCombat(new CombatCommand.UseAction(obs.ActiveActorId!, wait.Id, [obs.ActiveActorId!], null), DeterministicRandom.Shared);
            if (KeyedState.GetMapValue(rules, reloaded.State, $"character:{cloneId}", "encounters", "alarm") > 10m)
            {
                break;
            }
        }

        // Leader's `encounters.alarm` was incremented from 10 -> 11 (and campaign-level was NOT created)!
        Assert.Equal(11m, KeyedState.GetMapValue(rules, reloaded.State, $"character:{cloneId}", "encounters", "alarm"));
        Assert.False(KeyedState.HasMapKey(rules, reloaded.State, "campaign", "encounters", "alarm"));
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
              { "type": "class", "id": "scout", "name": "Scout", "levels": [{ "xp": 0, "hp": "15" }], "actions": [{ "action": "mark_flag" }] },
              {
                "type": "action",
                "id": "mark_flag",
                "name": "Mark Flag",
                "cost": { "act": 1 },
                "target": "enemy",
                "always": [
                  { "op": "damage", "track": "hp", "to": "target", "amount": "20" },
                  { "op": "bit_set", "scope": "campaign", "bitset": "world_flags", "index": "7" }
                ]
              },
              {
                "type": "action",
                "id": "wait",
                "name": "Wait",
                "cost": { "act": 1 },
                "target": "self",
                "always": []
              },
              {
                "type": "spell",
                "id": "affinity_pulse",
                "name": "Affinity Pulse",
                "lists": { "scout": 1 },
                "range": "touch",
                "duration": "instant",
                "area": "1 ally",
                "casting_time": "1 action",
                "description": "Increments the caster's npc affinity.",
                "field": {
                  "target": "ally",
                  "operations": [
                    { "op": "map_set", "scope": "character", "map": "affinity", "key": "'npc'", "value": "map_get('character', 'affinity', 'npc') + 1" }
                  ]
                }
              },
              {
                "type": "monster",
                "id": "dummy",
                "name": "Dummy",
                "xp": 10,
                "tracks": { "hp": "100" },
                "actions": [{ "action": "wait" }]
              },
              {
                "type": "combat",
                "id": "standard",
                "name": "Standard",
                "track": "hp",
                "round_seconds": 6,
                "initiative_by": "creature",
                "initiative": "10",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "budget": [{ "id": "act", "per_turn": 1 }],
                "defeated": "self.hp <= 0",
                "actions": [{ "action": "wait" }]
              }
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
                "entries": { "start": { "at": [1, 0], "facing": "east" } },
                "triggers": [
                  { "weight_triggered": true, "at": [0, 0], "when": "bit_test('area', 'level_flags', 2)", "text": "Click." },
                  { "weight_triggered": true, "at": [2, 0], "when": "bit_test('auto', 'level_flags', 2)", "text": "Click." }
                ]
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
                "entries": { "start": { "at": [1, 0], "facing": "east" } },
                "triggers": [
                  { "weight_triggered": true, "at": [0, 0], "when": "bit_test('area', 'level_flags', 2)", "text": "Click." },
                  { "weight_triggered": true, "at": [2, 0], "when": "bit_test('auto', 'level_flags', 2)", "text": "Click." }
                ]
              },
              { "type": "event", "id": "to_vault", "kind": "teleport", "area": "vault", "entry": "start" },
              {
                "type": "event",
                "id": "check_ops_ev",
                "kind": "effect",
                "member": 2,
                "operations": [
                  { "op": "map_add", "scope": "character", "map": "npc_affinity", "key": "12.0", "amount": "5" },
                  { "op": "map_remove", "scope": "character", "map": "npc_affinity", "key": "'npc_smith'" },
                  { "op": "bit_toggle", "scope": "area:ks-camp:hall", "bitset": "level_flags", "index": "7" }
                ],
                "next": "check_gate_ev"
              },
              {
                "type": "encounter",
                "id": "dummy_enc",
                "name": "Dummy",
                "monsters": [{ "monster": "ks-rules:dummy", "count": 1 }]
              },
              {
                "type": "event",
                "id": "fight_dummy_ev",
                "kind": "combat",
                "encounter": "dummy_enc",
                "combat": "ks-rules:standard"
              },
              {
                "type": "event",
                "id": "check_gate_ev",
                "kind": "branch",
                "branches": [
                  {
                    "when": "map_get('faction:umpani', 'attitude', 't_rang') == -35 and map_get('character:ks-camp.ada', 'npc_affinity', 12) == 20 and not bit_test('area:ks-camp:hall', 'level_flags', 7) and bit_count('area:ks-camp:hall', 'level_flags') == 2 and bit_first('area:ks-camp:hall', 'level_flags') == 2",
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
                "control": "manual",
                "character": {
                  "name": "Bram",
                  "levels": [{ "class": "ks-rules:scout", "gain": 15 }],
                  "attributes": { "str": 11 },
                  "tracks": { "hp": { "current": 15, "max": 15 } },
                  "spells": ["ks-rules:affinity_pulse"]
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
                  { "id": "check_ops", "label": "Check Ops", "event": "check_ops_ev" },
                  { "id": "fight_dummy", "label": "Fight Dummy", "event": "fight_dummy_ev" }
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
              op({ op: "bit_set", scope: "campaign", bitset: "world_flags", index: 5, value: true });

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
              // Read integer key 12 directly through typed script map_get (R12006-1):
              say(`aff_12=${map_get(c0, "npc_affinity", 12)}`);
              say(`aff_missing=${map_get(c0, "npc_affinity", 99, -99)}`);
              say(`fac_att=${map_get("faction:umpani", "attitude", "t_rang")}`);
              const ents = map_entries(c0, "npc_affinity").map(e => `${e.key}:${e.value}`).join(",");
              say(`entries=${ents}`);
              say(`bits_test=${bit_test("area", "level_flags", 7)}|${bit_test("area", "level_flags", 9)}`);
              say(`bits_stats=count=${bit_count("area", "level_flags")}|first=${bit_first("area", "level_flags")}|list=${bit_list("area", "level_flags").join(",")}`);
              say(`auto_layer=${map_get("auto", "layer", "v")}`);
            });

            command("probe-world-flag", () => {
              say(`world_flag_5=${bit_test("campaign", "world_flags", 5)}`);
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
