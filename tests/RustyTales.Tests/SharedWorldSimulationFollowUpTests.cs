using System.Text;
using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Focused regressions for the #11993 shared-world simulation follow-ups (#12011–#12016).
/// </summary>
public sealed class SharedWorldSimulationFollowUpTests
{
    private static (string RulesDir, string CampDir) WritePendingEmitFixture(TempModules scratch, string? extraNpcJson = null)
    {
        string artDir = Path.Combine(scratch.Root, "sw-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            { "format": 1, "id": "sw-art", "kind": "assets", "version": "1.0.0", "title": "SW Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "sw-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "sw-rules", "kind": "ruleset", "version": "1.0.0", "title": "SW Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "body", "name": "Body", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "explorer", "name": "Explorer", "levels": [ { "xp": 0, "hp": "20" } ] },
              { "type": "character-creation", "id": "std", "name": "Std", "default": true, "attributes": ["body"], "attribute_roll": "10" },
              { "type": "stimulus", "id": "heat", "name": "Heat", "default_track": "hp" },
              {
                "type": "condition",
                "id": "burning",
                "name": "Burning",
                "every_ms": 2000,
                "after_ms": 5000,
                "emit": [
                  { "stimulus": "heat", "amount": 2, "to": "cell" }
                ]
              },
              {
                "type": "condition",
                "id": "warmed",
                "name": "Warmed"
              },
              {
                "type": "material",
                "id": "tinder",
                "name": "Tinder",
                "tag": "wood",
                "catches": [
                  { "on": "heat", "at_least": 1, "becomes": "warmed" }
                ]
              }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "sw-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "sw-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "SW Camp",
              "provenance": "Test fixture",
              "requires": [ { "id": "sw-rules", "version": ">=1.0.0" }, { "id": "sw-art", "version": ">=1.0.0" } ],
              "scripts": { "files": ["scripts/tools.ts"], "state": { "pulses": 0 } }
            }
            """);

        string extraNpc = string.IsNullOrWhiteSpace(extraNpcJson) ? "" : ",\n" + extraNpcJson;
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), $$"""
            [
              {
                "type": "area",
                "id": "room",
                "name": "Test Room",
                "clock": { "mode": "real_time" },
                "map": ["+--+--+", "|     |", "+  +  +", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } },
                "objects": [
                  { "id": "crate", "name": "Crate", "at": [0, 0], "tags": ["wood"] }
                ]
              },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "id": "hero",
                  "name": "Hero",
                  "race": "sw-rules:human",
                  "creation": "sw-rules:std",
                  "levels": [ { "class": "sw-rules:explorer", "gain": 20 } ],
                  "experience": 0,
                  "attributes": { "body": 10 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gp": 0 },
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "npc",
                "id": "singed_guide",
                "character": {
                  "id": "singed_guide",
                  "name": "Singed Guide",
                  "race": "sw-rules:human",
                  "creation": "sw-rules:std",
                  "levels": [ { "class": "sw-rules:explorer", "gain": 20 } ],
                  "experience": 0,
                  "attributes": { "body": 10 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gp": 0 },
                  "equipment": [],
                  "pack": [],
                  "conditions": ["sw-rules:burning"],
                  "condition_expiry_ms": { "sw-rules:burning": 5000 },
                  "condition_next_emit_ms": { "sw-rules:burning": 2000 }
                }
              }{{extraNpc}},
              {
                "type": "event",
                "id": "join_guide",
                "kind": "join",
                "npc": "sw-camp:singed_guide"
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "SW Camp",
                "start": { "area": "room", "entry": "start" },
                "inventory": { "shared": false, "spaces": 12 },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);

        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "tools.ts"), """
            command("ignite", () => {
                op({ op: "apply_systemic_condition", target: `character:${party().members[0]?.id ?? ""}`, condition: "sw-rules:burning" });
            });
            command("join-guide", () => {
                op({ op: "run_event", event: "sw-camp:join_guide" });
            });
            on("stimulus.delivered", (ev, state) => {
                if (ev.target_place === "object:sw-camp:room@crate") {
                    set("pulses", state.pulses + 1);
                }
            });
            project("pulse_diag", (state) => `pulses=${String(state.pulses ?? 0)}`);
            """);

        using StringWriter sw = new();
        if (string.IsNullOrWhiteSpace(extraNpcJson))
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        return (rulesDir, campDir);
    }

    [Fact]
    public void PartySaveWithPendingConditionEmission_LoadsAndMatchesUninterruptedSchedule_AndValidatesNpcAndInvalidRefs()
    {
        using TempModules scratch = new();
        (_, string campDir) = WritePendingEmitFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;

        // 1. Authored NPC with condition_next_emit_ms loads cleanly and preserves both Expiry and NextEmitGameMs on join.
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        Definition burning = rules.Find(DefinitionTypes.Condition, "sw-rules:burning", out _)!;
        CampaignState npcJoinState = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner npcJoinRunner = new(rules, npcJoinState);
        npcJoinRunner.Begin(DeterministicRandom.Shared);
        npcJoinRunner.Execute("join-guide", DeterministicRandom.Shared);
        Character guideChar = npcJoinState.Party.Single(p => p.Name == "Singed Guide");
        ActiveCondition? guideBurning = guideChar.ActiveConditions.Find(burning);
        Assert.NotNull(guideBurning);
        Assert.Equal(ConditionExpiry.GameMs(5000), guideBurning!.Expiry);
        Assert.Equal(2000L, guideBurning.NextEmitGameMs);

        // 2. Apply burning to the first character, advance 1s (before 2s due time), save WITHOUT pending emission first and WITH pending emission.
        CampaignState uninterruptedState = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner uninterrupted = new(rules, uninterruptedState);
        uninterrupted.Begin(DeterministicRandom.Shared);

        // Baseline save without pending emission still loads cleanly.
        string plainSave = SaveFile.ToJson(uninterruptedState, set);
        List<ModuleDiagnostic> plainProblems = [];
        Assert.NotNull(SaveFile.Read(Encoding.UTF8.GetBytes(plainSave), "plain.json", set, plainProblems));
        Assert.Empty(plainProblems);

        // Apply burning (starts at GameMs=0, duration_ms=5000 => expiry=5000, nextEmit=2000) and wait 1000ms.
        uninterrupted.Execute("ignite", DeterministicRandom.Shared);
        uninterrupted.Advance(1000, DeterministicRandom.Shared);
        ActiveCondition? beforeSave = uninterruptedState.Party[0].ActiveConditions.Find(burning);
        Assert.NotNull(beforeSave);
        Assert.Equal(5000L, beforeSave!.Expiry.LongValue);
        Assert.Equal(2000L, beforeSave.NextEmitGameMs);
        Assert.Equal(20m, uninterruptedState.Party[0].Tracks["hp"].Current);

        string saveJson = SaveFile.ToJson(uninterruptedState, set);
        Assert.Contains("\"condition_next_emit_ms\"", saveJson, StringComparison.Ordinal);

        // 3. Reload saved party directly via SaveFile.Read AND via CLI `tales play --load`!
        List<ModuleDiagnostic> loadProblems = [];
        CampaignState? reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "burning_save.json", set, loadProblems);
        Assert.Empty(loadProblems);
        Assert.NotNull(reloadedState);
        ActiveCondition? afterLoad = reloadedState!.Party[0].ActiveConditions.Find(burning);
        Assert.NotNull(afterLoad);
        Assert.Equal(ConditionExpiry.SystemicGameMs(5000), afterLoad!.Expiry);
        Assert.Equal(2000L, afterLoad.NextEmitGameMs);

        string saveFilePath = Path.Combine(scratch.Root, "burning_save.json");
        File.WriteAllText(saveFilePath, saveJson);
        string scriptPath = Path.Combine(scratch.Root, "empty.script");
        File.WriteAllText(scriptPath, "status\n");
        using (StringWriter swCli = new())
        {
            int cliCode = TalesCli.Run([
                "play", "--campaign", campDir, "--modules", scratch.Root,
                "--load", saveFilePath, "--script", scriptPath,
            ], swCli, scratch.Root, TalesDomains.Default);
            Assert.True(cliCode == TalesCli.Ok, swCli.ToString());
        }

        // 4. Compare uninterrupted vs reloaded just before (1900ms) and at the next due time (2000ms):
        //    no pulse fires at 1900ms; exactly one pulse fires at 2000ms on both paths, advancing nextEmit to 4000ms!
        CampaignRunner reloaded = new(rules, reloadedState);
        uninterrupted.Advance(900, DeterministicRandom.Shared);
        reloaded.Advance(900, DeterministicRandom.Shared);
        Assert.Equal(1900L, uninterruptedState.Clock.ElapsedMs);
        Assert.Equal(1900L, reloadedState.Clock.ElapsedMs);
        Assert.Contains("pulses=0", string.Join(" ", uninterrupted.Execute("view sw-camp:pulse_diag", DeterministicRandom.Shared).Select(f => f.Describe())), StringComparison.Ordinal);
        Assert.Contains("pulses=0", string.Join(" ", reloaded.Execute("view sw-camp:pulse_diag", DeterministicRandom.Shared).Select(f => f.Describe())), StringComparison.Ordinal);

        uninterrupted.Advance(100, DeterministicRandom.Shared);
        reloaded.Advance(100, DeterministicRandom.Shared);
        Assert.Equal(2000L, uninterruptedState.Clock.ElapsedMs);
        Assert.Equal(2000L, reloadedState.Clock.ElapsedMs);
        Assert.Contains("pulses=1", string.Join(" ", uninterrupted.Execute("view sw-camp:pulse_diag", DeterministicRandom.Shared).Select(f => f.Describe())), StringComparison.Ordinal);
        Assert.Contains("pulses=1", string.Join(" ", reloaded.Execute("view sw-camp:pulse_diag", DeterministicRandom.Shared).Select(f => f.Describe())), StringComparison.Ordinal);
        Assert.Equal(4000L, uninterruptedState.Party[0].ActiveConditions.Find(burning)!.NextEmitGameMs);
        Assert.Equal(4000L, reloadedState.Party[0].ActiveConditions.Find(burning)!.NextEmitGameMs);

        // 5. Invalid condition_next_emit_ms entries in saved party are caught:
        //    - A valid condition NOT held in `conditions` fails SaveFile.Read with an error diagnostic.
        //    - An unknown condition ID reports a warning on SaveFile.Read (matching existing SaveFile gone semantics)
        //      and fails strict CharacterFile.Read with an error diagnostic.
        string unheldSaveJson = saveJson.Replace("\"sw-rules:burning\": 2000", "\"sw-rules:warmed\": 2000", StringComparison.Ordinal);
        List<ModuleDiagnostic> unheldSaveProblems = [];
        Assert.Null(SaveFile.Read(Encoding.UTF8.GetBytes(unheldSaveJson), "unheld_emit_ref.json", set, unheldSaveProblems));
        Assert.Contains(unheldSaveProblems, d => d.Message.Contains("not in conditions", StringComparison.Ordinal));

        string badSaveJson = saveJson.Replace("\"sw-rules:burning\": 2000", "\"sw-rules:no_such_condition\": 2000", StringComparison.Ordinal);
        List<ModuleDiagnostic> badSaveProblems = [];
        List<ModuleDiagnostic> badSaveWarnings = [];
        Assert.NotNull(SaveFile.Read(Encoding.UTF8.GetBytes(badSaveJson), "bad_emit_ref.json", set, badSaveProblems, badSaveWarnings));
        Assert.Contains(badSaveWarnings, d => d.Message.Contains("no_such_condition", StringComparison.Ordinal));

        // 6. Authored NPC with invalid condition reference in condition_next_emit_ms fails module validation cleanly!
        using TempModules badScratch = new();
        (_, string badCampDir) = WritePendingEmitFixture(badScratch, """
              {
                "type": "npc",
                "id": "bad_npc",
                "character": {
                  "id": "bad_npc",
                  "name": "Bad NPC",
                  "race": "sw-rules:human",
                  "creation": "sw-rules:std",
                  "levels": [ { "class": "sw-rules:explorer", "gain": 20 } ],
                  "experience": 0,
                  "attributes": { "body": 10 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gp": 0 },
                  "equipment": [],
                  "pack": [],
                  "conditions": ["sw-rules:burning"],
                  "condition_next_emit_ms": { "sw-rules:not_real": 2000 }
                }
              }
            """);
        ModuleSet badSet = ModuleLoader.Load(badCampDir, [badScratch.Root], domains: TalesDomains.Default);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Message.Contains("not_real", StringComparison.Ordinal));
    }

    private static (string RulesDir, string CampDir) WriteTimedConditionParityFixture(TempModules scratch)
    {
        string artDir = Path.Combine(scratch.Root, "tc-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            { "format": 1, "id": "tc-art", "kind": "assets", "version": "1.0.0", "title": "TC Art", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllBytes(
            Path.Combine(artDir, "token.png"),
            Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
        File.WriteAllText(Path.Combine(artDir, "assets.json"), """
            [
              { "type": "asset", "id": "token", "media": "sheet", "file": "token.png", "frame_size": [1, 1], "faces": "right", "height": 1.0 }
            ]
            """);

        string rulesDir = Path.Combine(scratch.Root, "tc-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "tc-rules", "kind": "ruleset", "version": "1.0.0", "title": "TC Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "body", "name": "Body", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "explorer", "name": "Explorer", "levels": [ { "xp": 0, "hp": "20" } ] },
              { "type": "character-creation", "id": "std", "name": "Std", "default": true, "attributes": ["body"], "attribute_roll": "10" },
              { "type": "stimulus", "id": "ping", "name": "Ping" },
              { "type": "condition", "id": "charred", "name": "Charred" },
              { "type": "condition", "id": "dazed", "name": "Dazed" },
              {
                "type": "condition",
                "id": "siren",
                "name": "Siren",
                "every_ms": 1000,
                "after_ms": 2000,
                "emit": [
                  { "stimulus": "ping", "amount": 2, "to": "adjacent" }
                ],
                "on_expire": {
                  "becomes": "charred",
                  "text": "The siren fades into char."
                }
              },
              {
                "type": "condition",
                "id": "between_siren",
                "name": "Between Siren",
                "every_ms": 1000,
                "after_ms": 1500,
                "emit": [
                  { "stimulus": "ping", "amount": 2, "to": "adjacent" }
                ],
                "on_expire": {
                  "becomes": "charred"
                }
              },
              {
                "type": "monster",
                "id": "goblin",
                "name": "Goblin",
                "tracks": { "hp": "12" },
                "actions": [],
                "xp": 0
              },
              { "type": "body", "id": "walker", "name": "Walker", "step_ms": 300 }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "tc-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "tc-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "TC Camp",
              "provenance": "Test fixture",
              "requires": [ { "id": "tc-rules", "version": ">=1.0.0" }, { "id": "tc-art", "version": ">=1.0.0" } ],
              "scripts": { "files": ["scripts/sim.ts"], "state": { "pulses_from_crate": 0, "pulses_from_party": 0, "pulses_from_goblin": 0 } }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              {
                "type": "area",
                "id": "arena",
                "name": "Arena",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+  +  +  +",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 1], "facing": "east" } },
                "objects": [
                  { "id": "crate", "name": "Crate", "at": [1, 0], "tags": ["wood"] },
                  { "id": "sensor", "name": "Sensor", "at": [1, 1], "tags": ["stone"] }
                ]
              },
              {
                "type": "tactics",
                "id": "arena_tactics",
                "area": "arena",
                "bodies": [
                  { "id": "party", "body": "tc-rules:walker", "party": true },
                  {
                    "id": "gob",
                    "body": "tc-rules:walker",
                    "name": "Goblin",
                    "at": [2, 1],
                    "facing": "west",
                    "members": [ { "id": "gob", "monster": "tc-rules:goblin", "name": "Goblin" } ]
                  }
                ]
              },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "id": "hero",
                  "name": "Hero",
                  "race": "tc-rules:human",
                  "creation": "tc-rules:std",
                  "levels": [ { "class": "tc-rules:explorer", "gain": 20 } ],
                  "experience": 0,
                  "attributes": { "body": 10 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gp": 0 },
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "TC Camp",
                "start": { "area": "arena", "entry": "start" },
                "inventory": { "shared": false, "spaces": 12 },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);

        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "sim.ts"), """
            command("apply-cond", (words) => {
                op({ op: "apply_systemic_condition", target: words[1]!, condition: words[2]! as Ids["condition"] });
            });
            command("jump-min", () => {
                op({ op: "advance_time", minutes: 1, reason: "test_jump" });
            });
            on("stimulus.delivered", (ev, state) => {
                if (ev.target_place !== "object:tc-camp:arena@sensor") return;
                if (ev.source_place === "object:tc-camp:arena@crate") set("pulses_from_crate", state.pulses_from_crate + 1);
                if (ev.source_place === `character:${party().members[0]?.id ?? ""}`) set("pulses_from_party", state.pulses_from_party + 1);
                if (ev.source_place === "bodymember:tc-camp:arena@gob:gob") set("pulses_from_goblin", state.pulses_from_goblin + 1);
            });
            project("parity", (state) => {
                const cObj = systemic_conditions("object:tc-camp:arena@crate").map(c => c.id).join(",");
                const cParty = systemic_conditions(`character:${party().members[0]?.id ?? ""}`).map(c => c.id).join(",");
                const cGob = systemic_conditions("bodymember:tc-camp:arena@gob:gob").map(c => c.id).join(",");
                return `p=${state.pulses_from_crate},${state.pulses_from_party},${state.pulses_from_goblin}|obj=${cObj}|party=${cParty}|gob=${cGob}`;
            });
            """);

        using StringWriter sw = new();
        Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        return (rulesDir, campDir);
    }

    [Fact]
    public void TimedConditionFinalPulseAndOnExpire_MatchAcrossObjectPartyAndMonster_ForSplitLongJumpReloadAndMidPulseExpiry()
    {
        using TempModules scratch = new();
        (_, string campDir) = WriteTimedConditionParityFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        string ParityOf(CampaignRunner r) =>
            string.Join(" ", r.Execute("view tc-camp:parity", DeterministicRandom.Shared).Select(f => f.Describe()));

        CampaignRunner NewStarted(string conditionId)
        {
            CampaignState st = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
            CampaignRunner r = new(rules, st);
            r.Begin(DeterministicRandom.Shared);
            r.Execute($"apply-cond object:tc-camp:arena@crate {conditionId}", DeterministicRandom.Shared);
            r.Execute($"apply-cond character:{r.State.Party[0].Id} {conditionId}", DeterministicRandom.Shared);
            r.Execute($"apply-cond bodymember:tc-camp:arena@gob:gob {conditionId}", DeterministicRandom.Shared);
            return r;
        }

        // 1. Split waits (1s + 1s): all three holders fire 2 pulses (1s & 2s), end siren once, and become charred!
        {
            CampaignRunner r = NewStarted("tc-rules:siren");
            List<PlayFact> w1 = r.Execute("wait 1s", DeterministicRandom.Shared);
            Assert.Contains("p=1,1,1|obj=tc-rules:siren|party=tc-rules:siren|gob=tc-rules:siren", ParityOf(r), StringComparison.Ordinal);
            Assert.DoesNotContain(w1, f => f is SceneConditionFact { Applied: false });
            Assert.DoesNotContain(w1, f => f is RustyTales.Core.Domains.Tactics.MemberConditionEndedFact);

            List<PlayFact> w2 = r.Execute("wait 1s", DeterministicRandom.Shared);
            Assert.Contains("p=2,2,2|obj=tc-rules:charred|party=tc-rules:charred|gob=tc-rules:charred", ParityOf(r), StringComparison.Ordinal);
            Assert.Single(w2.OfType<SceneConditionFact>(), f => !f.Applied && f.Condition == "Siren");
            Assert.Single(w2.OfType<RustyTales.Core.Domains.Tactics.MemberConditionEndedFact>(), f => f.Condition == "Siren");
        }

        // 2. Single long wait (3s): identical 2 pulses + charred + single end notifications!
        {
            CampaignRunner r = NewStarted("tc-rules:siren");
            List<PlayFact> w = r.Execute("wait 3s", DeterministicRandom.Shared);
            Assert.Contains("p=2,2,2|obj=tc-rules:charred|party=tc-rules:charred|gob=tc-rules:charred", ParityOf(r), StringComparison.Ordinal);
            Assert.Single(w.OfType<SceneConditionFact>(), f => !f.Applied && f.Condition == "Siren");
            Assert.Single(w.OfType<RustyTales.Core.Domains.Tactics.MemberConditionEndedFact>(), f => f.Condition == "Siren");
        }

        // 3. Clock jump (1 minute): identical 2 pulses + charred + single end notifications!
        {
            CampaignRunner r = NewStarted("tc-rules:siren");
            List<PlayFact> jumped = r.Execute("jump-min", DeterministicRandom.Shared);
            Assert.Contains("p=2,2,2|obj=tc-rules:charred|party=tc-rules:charred|gob=tc-rules:charred", ParityOf(r), StringComparison.Ordinal);
            Assert.Single(jumped.OfType<SceneConditionFact>(), f => !f.Applied && f.Condition == "Siren");
            Assert.Single(jumped.OfType<RustyTales.Core.Domains.Tactics.MemberConditionEndedFact>(), f => f.Condition == "Siren");
        }

        // 4. Save + reload between pulses (wait 1s -> save -> reload -> wait 1s): identical 2nd pulse + charred on all three (including monster)!
        {
            CampaignRunner r1 = NewStarted("tc-rules:siren");
            r1.Execute("wait 1s", DeterministicRandom.Shared);
            Assert.Contains("p=1,1,1|obj=tc-rules:siren|party=tc-rules:siren|gob=tc-rules:siren", ParityOf(r1), StringComparison.Ordinal);

            string saved = SaveFile.ToJson(r1.State, set);
            List<ModuleDiagnostic> probs = [];
            CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "mid_siren.json", set, probs);
            Assert.Empty(probs);
            Assert.NotNull(loaded);

            CampaignRunner r2 = new(rules, loaded!);
            List<PlayFact> w2 = r2.Execute("wait 1s", DeterministicRandom.Shared);
            Assert.Contains("p=2,2,2|obj=tc-rules:charred|party=tc-rules:charred|gob=tc-rules:charred", ParityOf(r2), StringComparison.Ordinal);
            Assert.Single(w2.OfType<SceneConditionFact>(), f => !f.Applied && f.Condition == "Siren");
            Assert.Single(w2.OfType<RustyTales.Core.Domains.Tactics.MemberConditionEndedFact>(), f => f.Condition == "Siren");
        }

        // 5. Expiry between pulse times (every 1000ms, expires 1500ms): exactly 1 pulse (at 1000ms), NO extra pulse invented, transitions to charred!
        {
            CampaignRunner r = NewStarted("tc-rules:between_siren");
            List<PlayFact> w = r.Execute("wait 2s", DeterministicRandom.Shared);
            Assert.Contains("p=1,1,1|obj=tc-rules:charred|party=tc-rules:charred|gob=tc-rules:charred", ParityOf(r), StringComparison.Ordinal);
            Assert.Single(w.OfType<SceneConditionFact>(), f => !f.Applied && f.Condition == "Between Siren");
            Assert.Single(w.OfType<RustyTales.Core.Domains.Tactics.MemberConditionEndedFact>(), f => f.Condition == "Between Siren");
        }
    }

    [Fact]
    public void TimedConditionOwnership_PreservesScaledCalendarOrdinaryTimers_ConsistentSystemicBasis_PartyReorder_AndRunOperations()
    {
        // R12015-1..R12015-4:
        // 1. Under time_scale=60, two ordinary non-emitting conditions applied via run_operations stay on simulation time (no premature expiry at 1s).
        // 2. Under time_scale=60 after 1s, apply_condition(siren, duration_ms=2000) sets both expiry (62000) and nextEmit (61000) on game time, surviving reload.
        // 3. Reordering two party members between pulses moves the due work with the character to its new slot (final pulse + single end fact on moved slot).
        // 4. Named `operations` (`run_operations`) applying `siren` to a party member and tactical monster schedules both in ConditionClockIndex without reload.
        using TempModules scratch = new();
        string artDir = Path.Combine(scratch.Root, "tc2-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            { "format": 1, "id": "tc2-art", "kind": "assets", "version": "1.0.0", "title": "TC2 Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "tc2-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "tc2-rules", "kind": "ruleset", "version": "1.0.0", "title": "TC2 Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "body", "name": "Body", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "explorer", "name": "Explorer", "levels": [ { "xp": 0, "hp": "20" } ] },
              { "type": "character-creation", "id": "std", "name": "Std", "default": true, "attributes": ["body"], "attribute_roll": "10" },
              { "type": "combat", "id": "std_combat", "name": "Combat", "initiative_mode": "elective", "round_seconds": 6, "budget": [ { "id": "action", "per_turn": "1" } ], "track": "hp", "defeated": "self.hp <= 0" },
              { "type": "stimulus", "id": "ping", "name": "Ping" },
              { "type": "condition", "id": "dazed", "name": "Dazed" },
              { "type": "condition", "id": "slowed", "name": "Slowed" },
              { "type": "condition", "id": "charred", "name": "Charred" },
              { "type": "condition", "id": "ash_fade", "name": "Ash Fade", "after_ms": 2000 },
              {
                "type": "condition",
                "id": "siren",
                "name": "Siren",
                "every_ms": 1000,
                "after_ms": 2000,
                "emit": [ { "stimulus": "ping", "amount": 2, "to": "adjacent" } ],
                "on_expire": { "becomes": "charred" }
              },
              {
                "type": "condition",
                "id": "siren_fade",
                "name": "Siren Fade",
                "every_ms": 1000,
                "after_ms": 2000,
                "emit": [ { "stimulus": "ping", "amount": 2, "to": "adjacent" } ],
                "on_expire": { "becomes": "ash_fade" }
              },
              {
                "type": "action",
                "id": "self_siren_hit",
                "name": "Self Siren Hit",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [
                  { "op": "apply_condition", "to": "self", "condition": "tc2-rules:siren" }
                ]
              },
              {
                "type": "timed_action",
                "id": "gob_poke",
                "name": "Gob Poke",
                "windup_ms": 100,
                "commit_ms": 50,
                "recovery_ms": 100,
                "target": { "shape": "line", "range": 2 },
                "combat_action": "self_siren_hit"
              },
              {
                "type": "monster",
                "id": "goblin",
                "name": "Goblin",
                "tracks": { "hp": "12" },
                "actions": [],
                "xp": 0
              },
              { "type": "body", "id": "walker", "name": "Walker", "faction": "party", "step_ms": 300 },
              { "type": "body", "id": "gob_walker", "name": "Gob Walker", "faction": "enemy", "step_ms": 300, "actions": ["gob_poke"] }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "tc2-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "tc2-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "TC2 Camp",
              "provenance": "Test fixture",
              "requires": [ { "id": "tc2-rules", "version": ">=1.0.0" }, { "id": "tc2-art", "version": ">=1.0.0" } ],
              "scripts": { "files": ["scripts/ops.ts"], "state": { "pulses_party0": 0, "pulses_party1": 0, "pulses_goblin": 0 } }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              {
                "type": "calendar",
                "id": "scaled",
                "time_scale": 60,
                "months": [ "First" ],
                "weekdays": [ "One" ],
                "start": { "year": 1, "month": 1, "day": 1, "hour": 8, "minute": 0 }
              },
              {
                "type": "operations",
                "id": "apply_dazed",
                "operations": [ { "op": "apply_condition", "condition": "tc2-rules:dazed", "duration_ms": "2000" } ]
              },
              {
                "type": "operations",
                "id": "apply_slowed",
                "operations": [ { "op": "apply_condition", "condition": "tc2-rules:slowed", "duration_ms": "2000" } ]
              },
              {
                "type": "operations",
                "id": "apply_siren_2s",
                "operations": [ { "op": "apply_condition", "condition": "tc2-rules:siren", "duration_ms": "2000" } ]
              },
              {
                "type": "operations",
                "id": "apply_siren_default",
                "operations": [ { "op": "apply_condition", "condition": "tc2-rules:siren" } ]
              },
              {
                "type": "operations",
                "id": "apply_siren_and_jump",
                "operations": [
                  { "op": "apply_condition", "condition": "tc2-rules:siren" },
                  { "op": "advance_time", "minutes": 1, "reason": "same_list_jump" }
                ]
              },
              {
                "type": "area",
                "id": "arena",
                "name": "Arena",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+  +  +  +",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 1], "facing": "east" } },
                "objects": [
                  { "id": "sensor", "name": "Sensor", "at": [1, 1], "tags": ["stone"] },
                  { "id": "crate", "name": "Crate", "at": [0, 0], "tags": ["wood"] }
                ]
              },
              {
                "type": "tactics",
                "id": "arena_tactics",
                "area": "arena",
                "bodies": [
                  { "id": "party", "body": "tc2-rules:walker", "party": true },
                  {
                    "id": "gob",
                    "body": "tc2-rules:gob_walker",
                    "name": "Goblin",
                    "at": [2, 1],
                    "facing": "west",
                    "members": [ { "id": "gob", "monster": "tc2-rules:goblin", "name": "Goblin" } ]
                  }
                ]
              },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "id": "hero",
                  "name": "Hero",
                  "race": "tc2-rules:human",
                  "creation": "tc2-rules:std",
                  "levels": [ { "class": "tc2-rules:explorer", "gain": 20 } ],
                  "experience": 0,
                  "attributes": { "body": 10 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gp": 0 },
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "npc",
                "id": "ally",
                "character": {
                  "id": "ally",
                  "name": "Ally",
                  "race": "tc2-rules:human",
                  "creation": "tc2-rules:std",
                  "levels": [ { "class": "tc2-rules:explorer", "gain": 20 } ],
                  "experience": 0,
                  "attributes": { "body": 10 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gp": 0 },
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "TC2 Camp",
                "start": { "area": "arena", "entry": "start" },
                "inventory": { "shared": false, "spaces": 12 },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero", "ally"]
              }
            ]
            """);

        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "ops.ts"), """
            command("op-on", (words) => {
                op({ op: "run_operations", operations: words[1]! as Ids["operations"], creature: words[2]! });
            });
            command("sys-siren", (words) => {
                op({ op: "apply_systemic_condition", target: words[1]!, condition: "tc2-rules:siren" });
            });
            command("sys-dazed-2s", (words) => {
                op({ op: "apply_systemic_condition", target: words[1]!, condition: "tc2-rules:dazed", duration_ms: 2000 });
            });
            command("sys-siren-fade", (words) => {
                op({ op: "apply_systemic_condition", target: words[1]!, condition: "tc2-rules:siren_fade" });
            });
            command("deactivate-1", () => {
                op({ op: "manage_roster", action: "deactivate", member: "tc2-camp.hero" });
            });
            command("gob-hit", () => {
                op({ op: "start_action", actor: "gob", action: "tc2-rules:gob_poke" });
            });
            on("stimulus.delivered", (ev, state) => {
                if (ev.target_place !== "object:tc2-camp:arena@sensor") return;
                if (ev.source_place === `character:${party().members[0]?.id ?? ""}`) set("pulses_party0", state.pulses_party0 + 1);
                if (ev.source_place === `character:${party().members[1]?.id ?? ""}`) set("pulses_party1", state.pulses_party1 + 1);
                if (ev.source_place === "bodymember:tc2-camp:arena@gob:gob") set("pulses_goblin", state.pulses_goblin + 1);
            });
            project("diag", (state) => {
                const p0 = systemic_conditions(`character:${party().members[0]?.id ?? ""}`).map(c => c.id).join(",");
                const p1 = systemic_conditions(`character:${party().members[1]?.id ?? ""}`).map(c => c.id).join(",");
                const gob = systemic_conditions("bodymember:tc2-camp:arena@gob:gob").map(c => c.id).join(",");
                return `p=${state.pulses_party0},${state.pulses_party1},${state.pulses_goblin}|p0=${p0}|p1=${p1}|gob=${gob}`;
            });
            """);

        using (StringWriter valSw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], valSw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, valSw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        Definition dazed = rules.Find(DefinitionTypes.Condition, "tc2-rules:dazed", out _)!;
        Definition slowed = rules.Find(DefinitionTypes.Condition, "tc2-rules:slowed", out _)!;
        Definition siren = rules.Find(DefinitionTypes.Condition, "tc2-rules:siren", out _)!;
        Definition charred = rules.Find(DefinitionTypes.Condition, "tc2-rules:charred", out _)!;

        string Diag(CampaignRunner r) =>
            string.Join(" ", r.Execute("view tc2-camp:diag", DeterministicRandom.Shared).Select(f => f.Describe()));

        // 1. R12015-1: Two ordinary non-emitting conditions on a scaled calendar stay on simulation time (2000 sim ms, NOT expired at 1s)!
        {
            CampaignRunner r = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
            r.Begin(DeterministicRandom.Shared);
            r.Execute("op-on tc2-camp:apply_dazed tc2-camp.hero", DeterministicRandom.Shared);
            r.Execute("op-on tc2-camp:apply_slowed tc2-camp.hero", DeterministicRandom.Shared);
            Assert.Contains(dazed, r.State.Party[0].Conditions);
            Assert.Contains(slowed, r.State.Party[0].Conditions);

            r.Execute("wait 1s", DeterministicRandom.Shared);
            Assert.Contains(dazed, r.State.Party[0].Conditions);
            Assert.Contains(slowed, r.State.Party[0].Conditions);

            List<PlayFact> at2s = r.Execute("wait 1s", DeterministicRandom.Shared);
            Assert.DoesNotContain(dazed, r.State.Party[0].Conditions);
            Assert.DoesNotContain(slowed, r.State.Party[0].Conditions);
            Assert.Single(at2s.OfType<SceneConditionFact>(), f => !f.Applied && f.Condition == "Dazed");
            Assert.Single(at2s.OfType<SceneConditionFact>(), f => !f.Applied && f.Condition == "Slowed");
        }

        // 2. R12015-2: Under time_scale=60 after 1s, apply_condition(siren, duration_ms=2000) puts BOTH expiry (62000) and nextEmit (61000) on game time!
        {
            CampaignRunner r = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 2));
            r.Begin(DeterministicRandom.Shared);
            r.Execute("wait 1s", DeterministicRandom.Shared); // ElapsedMs = 1000, Time.GameMs = 60000
            r.Execute("op-on tc2-camp:apply_siren_2s tc2-camp.hero", DeterministicRandom.Shared);
            ActiveCondition? ac = r.State.Party[0].ActiveConditions.Find(siren);
            Assert.NotNull(ac);
            Assert.Equal(62000L, ac!.Expiry.LongValue);
            Assert.Equal(61000L, ac.NextEmitGameMs);

            // Reload immediately to rebuild the index, then advance 1s (60000 game ms > 62000): both pulses fire & siren becomes charred!
            List<ModuleDiagnostic> probs = [];
            CampaignState loaded = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(r.State, set)), "scaled_siren.json", set, probs)!;
            Assert.Empty(probs);
            CampaignRunner r2 = new(rules, loaded);
            List<PlayFact> afterWait = r2.Execute("wait 1s", DeterministicRandom.Shared);
            Assert.Contains("p=2,0,0|p0=tc2-rules:charred", Diag(r2), StringComparison.Ordinal);
            Assert.Single(afterWait.OfType<SceneConditionFact>(), f => !f.Applied && f.Condition == "Siren");
        }

        // 3. R12015-3: Reordering two party members between pulses keeps the condition queued on the moved character's new slot!
        {
            using TempModules scratch2 = new();
            (_, string parityCampDir) = WriteTimedConditionParityFixture(scratch2);
            ModuleSet set2 = ModuleLoader.Load(parityCampDir, [scratch2.Root], domains: TalesDomains.Default);
            RuleSet rules2 = set2.Rules!;
            Definition camp2 = rules2.OfType(DefinitionTypes.Campaign).Single();
            Character c1 = CampaignRunner.StartingParty(rules2, camp2)![0];
            Character c2 = CampaignRunner.StartingParty(rules2, camp2)![0];
            // A second person is player-created rather than a duplicate of the unique resident.
            c2.Template = null;
            c2.Id = "";
            c2.Name = "Ally";
            CampaignRunner r = new(rules2, CampaignRunner.NewState(rules2, camp2, [c1, c2], seed: 3));
            r.Begin(DeterministicRandom.Shared);

            r.Execute($"apply-cond character:{r.State.Party[0].Id} tc-rules:siren", DeterministicRandom.Shared);
            r.Execute("wait 1s", DeterministicRandom.Shared); // Pulse #1 at 1000ms from Hero

            // Reorder Hero (slot 1) <-> Ally (slot 2): Hero is now in slot 2 with the same ID!
            r.Execute("reorder 1 2", DeterministicRandom.Shared);
            Assert.Equal("Ally", r.State.Party[0].Name);
            Assert.Equal("Hero", r.State.Party[1].Name);

            List<PlayFact> w2 = r.Execute("wait 1s", DeterministicRandom.Shared); // Pulse #2 + expiry at 2000ms on Hero after the reorder!
            Definition charred2 = rules2.Find(DefinitionTypes.Condition, "tc-rules:charred", out _)!;
            Definition siren2 = rules2.Find(DefinitionTypes.Condition, "tc-rules:siren", out _)!;
            Assert.Empty(r.State.Party[0].Conditions);
            Assert.DoesNotContain(siren2, r.State.Party[1].Conditions);
            Assert.Contains(charred2, r.State.Party[1].Conditions);
            SceneConditionFact ended = Assert.Single(w2.OfType<SceneConditionFact>(), f => !f.Applied && f.Condition == "Siren");
            Assert.Equal("Hero", ended.Who);
            Assert.Equal(2, ended.Member);
        }

        // 4. R12015-4: Named `operations` (`run_operations`) applying `siren` to BOTH a clean party member AND a tactical monster
        //    schedules both in ConditionClockIndex immediately (NO reload needed)!
        {
            CampaignRunner r = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 4));
            r.Begin(DeterministicRandom.Shared);
            r.Execute("op-on tc2-camp:apply_siren_default tc2-camp.hero", DeterministicRandom.Shared);
            r.Execute("op-on tc2-camp:apply_siren_default gob", DeterministicRandom.Shared);

            List<PlayFact> w = r.Execute("wait 1s", DeterministicRandom.Shared); // 60000 game ms > 2000ms -> both pulses & expiry on both!
            Assert.Contains("p=2,0,2|p0=tc2-rules:charred|p1=|gob=tc2-rules:charred", Diag(r), StringComparison.Ordinal);
            Assert.Single(w.OfType<SceneConditionFact>(), f => !f.Applied && f.Condition == "Siren" && f.Who == "Hero");
            Assert.Single(w.OfType<RustyTales.Core.Domains.Tactics.MemberConditionEndedFact>(), f => f.Condition == "Siren" && f.Name == "Goblin");
            Assert.Contains(charred, r.State.Party[0].Conditions);
        }

        // 5. R12015-5: One named `operations` with apply_condition(siren) followed by advance_time(1 min) runs both pulses & transition during the jump!
        {
            CampaignRunner r = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 5));
            r.Begin(DeterministicRandom.Shared);
            List<PlayFact> res = r.Execute("op-on tc2-camp:apply_siren_and_jump tc2-camp.hero", DeterministicRandom.Shared);
            Assert.Contains("p=2,0,0|p0=tc2-rules:charred", Diag(r), StringComparison.Ordinal);
            Assert.DoesNotContain(siren, r.State.Party[0].Conditions);
            Assert.Contains(charred, r.State.Party[0].Conditions);
            Assert.Single(res.OfType<SceneConditionFact>(), f => !f.Applied && f.Condition == "Siren" && f.Who == "Hero");
        }

        // 6. R12015-6: Monster's combat_action applying siren to `self` schedules the monster attacker in ConditionClockIndex immediately!
        {
            CampaignRunner r = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 6));
            r.Begin(DeterministicRandom.Shared);
            List<PlayFact> gobStart = r.Execute("gob-hit", DeterministicRandom.Shared);
            Assert.Empty(gobStart.OfType<RefusedFact>());
            List<PlayFact> w = r.Execute("wait 1s", DeterministicRandom.Shared); // Hit lands at 150ms sim (9000ms game); 1s sim = 60000ms game > 11000ms!
            Assert.Contains("p=0,0,2|p0=|p1=|gob=tc2-rules:charred", Diag(r), StringComparison.Ordinal);
            Assert.Single(w.OfType<RustyTales.Core.Domains.Tactics.MemberConditionEndedFact>(), f => f.Condition == "Siren" && f.Name == "Goblin");
        }

        // 7. R12015-7: Deactivating an earlier party slot (manage_roster deactivate) keeps the shifted member's timer scheduled!
        {
            using TempModules scratchDeact = new();
            (_, string parityCampDir) = WriteTimedConditionParityFixture(scratchDeact);
            // Add a quick deactivate command via script? Even simpler: reuse tc2-camp with 20ms step wait or test via unscaled clock!
            CampaignRunner r = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 7));
            r.Begin(DeterministicRandom.Shared);
            r.Execute($"sys-siren character:{r.State.Party[1].Id}", DeterministicRandom.Shared); // Apply siren to Ally
            r.Execute("deactivate-1", DeterministicRandom.Shared);      // Remove Hero (slot 1); Ally shifts to slot 1!
            Assert.Single(r.State.Party);
            Assert.Equal("Ally", r.State.Party[0].Name);

            List<PlayFact> w = r.Execute("wait 1s", DeterministicRandom.Shared);
            Assert.DoesNotContain(siren, r.State.Party[0].Conditions);
            Assert.Contains(charred, r.State.Party[0].Conditions);
            SceneConditionFact ended = Assert.Single(w.OfType<SceneConditionFact>(), f => !f.Applied && f.Condition == "Siren");
            Assert.Equal("Ally", ended.Who);
            Assert.Equal(1, ended.Member);
        }

        // 8. R12015-8: Plain non-emitting condition applied via apply_systemic_condition(duration_ms: 2000) under time_scale=60
        //    expires on game time (62000) on BOTH crate AND the first character (including after reload), AND on_expire.becomes -> ash_fade(after_ms: 2000) also expires on game time!
        {
            CampaignRunner r = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 8));
            r.Begin(DeterministicRandom.Shared);
            r.Execute("wait 1s", DeterministicRandom.Shared); // Time.GameMs = 60000, Clock.ElapsedMs = 1000
            r.Execute("sys-dazed-2s object:tc2-camp:arena@crate", DeterministicRandom.Shared);
            r.Execute($"sys-dazed-2s character:{r.State.Party[0].Id}", DeterministicRandom.Shared);
            r.Execute($"sys-siren-fade character:{r.State.Party[1].Id}", DeterministicRandom.Shared);

            // Reload immediately to prove clock basis survives persistence!
            List<ModuleDiagnostic> probs = [];
            CampaignState loaded = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(r.State, set)), "sys_basis.json", set, probs)!;
            Assert.Empty(probs);
            CampaignRunner r2 = new(rules, loaded);

            List<PlayFact> after1s = r2.Execute("wait 1s", DeterministicRandom.Shared); // Advances +60000 game ms (to 120000)
            // Plain systemic dazed expired on BOTH crate and the first character (NOT stuck for 61 sim seconds!):
            Assert.DoesNotContain(dazed, r2.State.Party[0].Conditions);
            Assert.Single(after1s.OfType<SceneConditionFact>(), f => !f.Applied && f.Condition == "Dazed" && f.Who == "Hero");
            Assert.Empty(r2.State.Features.ObjectStates["tc2-camp:arena@crate"].ActiveConditions.Entries);
            // Siren Fade expired into Ash Fade (after_ms: 2000) which ALSO expired on game time (at 64000 <= 120000)!
            Assert.Empty(r2.State.Party[1].Conditions);
            Assert.Single(after1s.OfType<SceneConditionFact>(), f => !f.Applied && f.Condition == "Ash Fade" && f.Who == "Ally");
        }
    }

    [Fact]
    public void OffscreenEmissionAndMaterialGuards_EvaluateInOwningArea_IncludingPreviews_WithoutMutatingWorldState()
    {
        using TempModules scratch = new();
        string artDir = Path.Combine(scratch.Root, "ag-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            { "format": 1, "id": "ag-art", "kind": "assets", "version": "1.0.0", "title": "AG Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "ag-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "ag-rules", "kind": "ruleset", "version": "1.0.0", "title": "AG Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "body", "name": "Body", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "explorer", "name": "Explorer", "levels": [ { "xp": 0, "hp": "20" } ] },
              { "type": "character-creation", "id": "std", "name": "Std", "default": true, "attributes": ["body"], "attribute_roll": "10" },
              { "type": "variable", "id": "alarm", "scope": "area", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "global_ok", "value_type": "boolean", "initial": "true" },
              { "type": "stimulus", "id": "sound", "name": "Sound" },
              { "type": "stimulus", "id": "light", "name": "Light" },
              { "type": "condition", "id": "glowing", "name": "Glowing" },
              {
                "type": "condition",
                "id": "alarm_box",
                "name": "Alarm Box",
                "every_ms": 1000,
                "after_ms": 5000,
                "emit": [
                  { "stimulus": "sound", "amount": 2, "to": "adjacent", "when": "area.var.alarm" }
                ]
              },
              {
                "type": "condition",
                "id": "steady_lamp",
                "name": "Steady Lamp",
                "every_ms": 1000,
                "after_ms": 5000,
                "emit": [
                  { "stimulus": "light", "amount": 2, "to": "adjacent" }
                ]
              },
              {
                "type": "material",
                "id": "guarded_sconce",
                "name": "Guarded Sconce",
                "tag": "sconce",
                "catches": [
                  { "on": "light", "at_least": 1, "becomes": "glowing", "when": "area.var.alarm and campaign.var.global_ok" }
                ]
              },
              {
                "type": "interaction",
                "id": "shine_sconce",
                "verb": "shine",
                "label": "Shine",
                "target": { "tags": ["sconce"] },
                "operations": [
                  { "op": "deliver_stimulus", "stimulus": "light", "amount": 2 }
                ]
              }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "ag-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "ag-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "AG Camp",
              "provenance": "Test fixture",
              "requires": [ { "id": "ag-rules", "version": ">=1.0.0" }, { "id": "ag-art", "version": ">=1.0.0" } ],
              "scripts": { "files": ["scripts/guards.ts"], "state": { "sound_hits": "" } }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              {
                "type": "area",
                "id": "floor_a",
                "name": "Floor A",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "objects": [
                  { "id": "crate", "name": "Crate", "at": [0, 0], "tags": ["wood"], "conditions": ["ag-rules:alarm_box"] },
                  { "id": "sconce", "name": "Sconce", "at": [1, 0], "tags": ["sconce"] },
                  { "id": "lamp", "name": "Lamp", "at": [2, 0], "tags": ["brass"], "conditions": ["ag-rules:steady_lamp"] }
                ]
              },
              {
                "type": "area",
                "id": "floor_b",
                "name": "Floor B",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+",
                  "|  |",
                  "+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "area",
                "id": "floor_c",
                "name": "Floor C",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+",
                  "|  |",
                  "+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "event",
                "id": "go_b",
                "kind": "teleport",
                "area": "floor_b",
                "entry": "start"
              },
              {
                "type": "event",
                "id": "alarm_on",
                "kind": "set",
                "variable": "ag-rules:alarm",
                "value": "true"
              },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "id": "hero",
                  "name": "Hero",
                  "race": "ag-rules:human",
                  "creation": "ag-rules:std",
                  "levels": [ { "class": "ag-rules:explorer", "gain": 20 } ],
                  "experience": 0,
                  "attributes": { "body": 10 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gp": 0 },
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "AG Camp",
                "start": { "area": "floor_a", "entry": "start" },
                "inventory": { "shared": false, "spaces": 12 },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);

        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "guards.ts"), """
            command("alarm-on", () => { op({ op: "run_event", event: "ag-camp:alarm_on" }); });
            command("go-b", () => { op({ op: "run_event", event: "ag-camp:go_b" }); });
            on("stimulus.delivered", (ev, state) => {
                if (ev.stimulus === "ag-rules:sound") {
                    set("sound_hits", state.sound_hits ? `${state.sound_hits},${ev.target_place}` : ev.target_place);
                }
            });
            project("diag", (state) => {
                const sconceConds = systemic_conditions("object:ag-camp:floor_a@sconce").map(c => c.id).join(",");
                const preview = explain_interaction("shine", "object:ag-camp:floor_a@sconce");
                const effects = preview.material_outcomes.map(o => o.effects).join(";");
                return `sound=${state.sound_hits}|sconce=${sconceConds}|preview=${effects}`;
            });
            """);

        using (StringWriter valSw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], valSw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, valSw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        string Diag(CampaignRunner r) =>
            string.Join(" ", r.Execute("view ag-camp:diag", DeterministicRandom.Shared).Select(f => f.Describe()));

        // Case 1: Floor A alarm=true, Floor B alarm=false, party on Floor B, save & reload BEFORE pulse!
        {
            CampaignRunner r = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
            r.Begin(DeterministicRandom.Shared);
            r.Execute("alarm-on", DeterministicRandom.Shared); // sets floor_a.alarm = true
            r.Execute("go-b", DeterministicRandom.Shared);     // moves to floor_b (alarm = false)

            // Reload before the 1s pulse:
            string saved = SaveFile.ToJson(r.State, set);
            List<ModuleDiagnostic> probs = [];
            CampaignState loaded = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "case1.json", set, probs)!;
            Assert.Empty(probs);
            CampaignRunner r2 = new(rules, loaded);

            // R12014-1: Preview from Floor B evaluates Floor A's alarm=true (predicting apply:glowing) and leaves persisted state bit-identical before waiting!
            string snapBeforePreview1 = SaveFile.ToJson(r2.State, set);
            string beforeWait = Diag(r2);
            string snapAfterPreview1 = SaveFile.ToJson(r2.State, set);
            Assert.Equal(snapBeforePreview1, snapAfterPreview1);
            Assert.Contains("sound=|sconce=|preview=apply:glowing", beforeWait, StringComparison.Ordinal);

            // At 1s: Floor A crate emits sound to Floor A sconce AND Floor A sconce catches glowing from Floor A lamp!
            r2.Execute("wait 1s", DeterministicRandom.Shared);
            string afterWait = Diag(r2);
            Assert.Contains("object:ag-camp:floor_a@sconce", afterWait, StringComparison.Ordinal);
            Assert.Contains("|sconce=ag-rules:glowing", afterWait, StringComparison.Ordinal);
        }

        // Case 2: Opposite flags — Floor A alarm=false, Floor B alarm=true, party on Floor B, save & reload BEFORE pulse!
        {
            CampaignRunner r = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 2));
            r.Begin(DeterministicRandom.Shared);
            r.Execute("go-b", DeterministicRandom.Shared);     // moves to floor_b (floor_a.alarm remains false)
            r.Execute("alarm-on", DeterministicRandom.Shared); // sets floor_b.alarm = true

            string saved = SaveFile.ToJson(r.State, set);
            List<ModuleDiagnostic> probs = [];
            CampaignState loaded = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "case2.json", set, probs)!;
            Assert.Empty(probs);
            CampaignRunner r2 = new(rules, loaded);

            // R12014-1: Preview from Floor B evaluates Floor A's alarm=false (does NOT predict apply:glowing) and leaves persisted state bit-identical!
            string snapBeforePreview2 = SaveFile.ToJson(r2.State, set);
            string beforeWait = Diag(r2);
            string snapAfterPreview2 = SaveFile.ToJson(r2.State, set);
            Assert.Equal(snapBeforePreview2, snapAfterPreview2);
            Assert.Contains("sound=|sconce=|preview=no_response", beforeWait, StringComparison.Ordinal);
            Assert.DoesNotContain("apply:glowing", beforeWait, StringComparison.Ordinal);

            // At 1s: BOTH Floor A sound emission and Floor A sconce material catch are suppressed!
            r2.Execute("wait 1s", DeterministicRandom.Shared);
            string afterWait = Diag(r2);
            Assert.Contains("sound=|sconce=|", afterWait, StringComparison.Ordinal);
        }

        // Case 3: Offscreen IsTrue lookup does NOT create AreaVariables entries for an area without one,
        // and non-spatial holders keep active-area fallback!
        {
            CampaignRunner r = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 3));
            r.Begin(DeterministicRandom.Shared);
            r.State.AreaVariables.Remove("ag-camp:floor_c");
            Definition floorC = rules.Find(DefinitionTypes.Area, "ag-camp:floor_c", out _)!;
            Definition alarmBox = rules.Find(DefinitionTypes.Condition, "ag-rules:alarm_box", out _)!;
            Assert.False(r.IsTrue(alarmBox, "$.emit[0].when", floorC));
            Assert.False(r.State.AreaVariables.ContainsKey("ag-camp:floor_c"));

            // Non-spatial holder resolves null scope area -> falls back to active area (floor_a):
            Assert.Null(RustyTales.Core.Domains.Systemic.StimulusEngine.ResolveScopeArea(r, null));
            r.Execute("alarm-on", DeterministicRandom.Shared);
            Assert.True(r.IsTrue(alarmBox, "$.emit[0].when", scopeArea: null));
        }
    }

    [Fact]
    public void LethalEnvironmentalStimulus_RoutesThroughTacticalPartyDefeat_ForSteppedAndClockDrivenAreas_WithRecoveryVitalAndMonsterControls()
    {
        using TempModules scratch = new();
        string artDir = Path.Combine(scratch.Root, "pd-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            { "format": 1, "id": "pd-art", "kind": "assets", "version": "1.0.0", "title": "PD Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "pd-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "pd-rules", "kind": "ruleset", "version": "1.0.0", "title": "PD Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "body", "name": "Body", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "explorer", "name": "Explorer", "levels": [ { "xp": 0, "hp": "10" } ] },
              { "type": "character-creation", "id": "std", "name": "Std", "default": true, "attributes": ["body"], "attribute_roll": "10" },
              { "type": "combat", "id": "std_combat", "name": "Combat", "initiative_mode": "elective", "round_seconds": 6, "budget": [ { "id": "action", "per_turn": "1" } ], "track": "hp", "defeated": "self.hp <= 0" },
              { "type": "stimulus", "id": "fire", "name": "Fire", "default_track": "hp" },
              {
                "type": "condition",
                "id": "burning",
                "name": "Burning",
                "every_ms": 1000,
                "after_ms": 5000,
                "emit": [ { "stimulus": "fire", "amount": 2, "to": "adjacent" } ]
              },
              { "type": "condition", "id": "pained", "name": "Pained" },
              {
                "type": "monster",
                "id": "goblin",
                "name": "Goblin",
                "tracks": { "hp": "2" },
                "actions": [],
                "xp": 25
              },
              {
                "type": "monster",
                "id": "tough_goblin",
                "name": "Tough Goblin",
                "tracks": { "hp": "10" },
                "actions": [],
                "xp": 25
              },
              { "type": "body", "id": "party_body", "name": "Party", "faction": "party", "step_ms": 300 },
              {
                "type": "body",
                "id": "gob_body",
                "name": "Goblin",
                "faction": "enemy",
                "step_ms": 300,
                "pain": { "chance": 1.0, "interrupt": false, "condition": "pd-rules:pained", "duration_ms": 3000 }
              },
              {
                "type": "formation",
                "id": "vital_line",
                "name": "Vital Line",
                "positions": [
                  { "at": [0, 0], "label": "leader", "vital": true },
                  { "at": [1, 0], "label": "guard" }
                ]
              }
            ]
            """);

        string BuildCampaign(string campId, string clockMode, bool useVitalFormation, string[] startingParty, bool teleportOnDamaged = false, bool toughGoblin = false, bool continuousCompanions = false)
        {
            string campDir = Path.Combine(scratch.Root, campId);
            Directory.CreateDirectory(campDir);
            File.WriteAllText(Path.Combine(campDir, "module.json"), $$"""
                {
                  "format": 1,
                  "id": "{{campId}}",
                  "kind": "campaign",
                  "version": "1.0.0",
                  "title": "{{campId}}",
                  "provenance": "Test fixture",
                  "requires": [ { "id": "pd-rules", "version": ">=1.0.0" }, { "id": "pd-art", "version": ">=1.0.0" } ],
                  "scripts": { "files": ["scripts/ops.ts"], "state": { "down_count": 0, "defeated_count": 0, "damaged_count": 0, "last_outcome": "", "respawn_on": false } }
                }
                """);
            string campaignFormationJson = useVitalFormation ? """ "formation": "pd-rules:vital_line", """ : "";
            string extraBodyDefJson = teleportOnDamaged
                ? """{ "type": "body", "id": "evasive_party_body", "name": "Evasive Party", "faction": "party", "step_ms": 300, "on_damaged": "to_sanctuary" },"""
                : "";
            string partyBodyJson = teleportOnDamaged
                ? """{ "id": "party", "body": "evasive_party_body", "party": true }"""
                : """{ "id": "party", "body": "pd-rules:party_body", "party": true }""";
            string startingPartyJson = "[" + string.Join(", ", startingParty.Select(s => $"\"{s}\"")) + "]";
            string clockJson = clockMode == "stepped"
                ? """ "clock": { "mode": "stepped" }, """
                : """ "clock": { "mode": "real_time" }, """;
            string continuousJson = continuousCompanions
                ? """ "continuous": { "bounds": { "min": [0, 0, 0], "max": [8, 8, 4] }, "companions": { "enabled": true, "body": "pd-rules:party_body" } }, """
                : "";
            string gobMonsterRef = toughGoblin ? "pd-rules:tough_goblin" : "pd-rules:goblin";
            File.WriteAllText(Path.Combine(campDir, "campaign.json"), $$"""
                [
                  {{extraBodyDefJson}}
                  {
                    "type": "area",
                    "id": "floor_a",
                    "name": "Floor A",
                    {{clockJson}}
                    {{continuousJson}}
                    "map": [
                      "+--+--+--+--+",
                      "|           |",
                      "+  +  +  +  +",
                      "|           |",
                      "+--+--+--+--+"
                    ],
                    "entries": { "start": { "at": [0, 1], "facing": "east" } },
                    "objects": [
                      { "id": "crate", "name": "Crate", "at": [1, 1], "tags": ["wood"] },
                      { "id": "gob_crate", "name": "Gob Crate", "at": [2, 0], "tags": ["wood"] }
                    ]
                  },
                  {
                    "type": "tactics",
                    "id": "floor_a_tactics",
                    "area": "floor_a",
                    "bodies": [
                      {{partyBodyJson}},
                      {
                        "id": "gob",
                        "body": "pd-rules:gob_body",
                        "name": "Goblin",
                        "at": [3, 0],
                        "facing": "west",
                        "members": [ { "id": "gob", "monster": "{{gobMonsterRef}}", "name": "Goblin" } ]
                      }
                    ]
                  },
                  {
                    "type": "area",
                    "id": "sanctuary",
                    "name": "Sanctuary",
                    "clock": { "mode": "stepped" },
                    "map": [
                      "+--+--+",
                      "|     |",
                      "+--+--+"
                    ],
                    "entries": { "start": { "at": [0, 0], "facing": "east" } }
                  },
                  {
                    "type": "event",
                    "id": "to_sanctuary",
                    "kind": "teleport",
                    "area": "sanctuary",
                    "entry": "start"
                  },
                  {
                    "type": "npc",
                    "id": "hero2",
                    "character": {
                      "id": "hero2",
                      "name": "Hero",
                      "race": "pd-rules:human",
                      "creation": "pd-rules:std",
                      "levels": [ { "class": "pd-rules:explorer", "gain": 10 } ],
                      "experience": 0,
                      "attributes": { "body": 10 },
                      "tracks": { "hp": { "current": 2, "max": 10 } },
                      "balances": { "gp": 0 },
                      "equipment": [],
                      "pack": [],
                      "conditions": []
                    }
                  },
                  {
                    "type": "npc",
                    "id": "hero10",
                    "character": {
                      "id": "hero10",
                      "name": "Hero",
                      "race": "pd-rules:human",
                      "creation": "pd-rules:std",
                      "levels": [ { "class": "pd-rules:explorer", "gain": 10 } ],
                      "experience": 0,
                      "attributes": { "body": 10 },
                      "tracks": { "hp": { "current": 10, "max": 10 } },
                      "balances": { "gp": 0 },
                      "equipment": [],
                      "pack": [],
                      "conditions": []
                    }
                  },
                  {
                    "type": "npc",
                    "id": "ally10",
                    "character": {
                      "id": "ally10",
                      "name": "Ally",
                      "race": "pd-rules:human",
                      "creation": "pd-rules:std",
                      "levels": [ { "class": "pd-rules:explorer", "gain": 10 } ],
                      "experience": 0,
                      "attributes": { "body": 10 },
                      "tracks": { "hp": { "current": 10, "max": 10 } },
                      "balances": { "gp": 0 },
                      "equipment": [],
                      "pack": [],
                      "conditions": []
                    }
                  },
                  {
                    "type": "campaign",
                    "id": "main",
                    "name": "{{campId}}",
                    {{campaignFormationJson}}
                    "start": { "area": "floor_a", "entry": "start" },
                    "inventory": { "shared": false, "spaces": 12 },
                    "party": { "min": 1, "max": 2 },
                    "starting_party": {{startingPartyJson}}
                  }
                ]
                """);
            Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
            File.WriteAllText(Path.Combine(campDir, "scripts", "ops.ts"), $$"""
                command("ignite-obj", (words) => {
                    op({ op: "apply_systemic_condition", target: `object:{{campId}}:floor_a@${words[1]!}`, condition: "pd-rules:burning" });
                });
                command("fire", (words) => {
                    op({ op: "deliver_stimulus", stimulus: "pd-rules:fire", target: words[1]!, amount: Number(words[2]!) });
                });
                command("go-sanc", () => {
                    op({ op: "run_event", event: "{{campId}}:to_sanctuary" });
                });
                command("respawn-on", () => {
                    set("respawn_on", true);
                });
                hook("party.defeat", {
                    when: (_q, state) => state.respawn_on,
                    run: () => "{{campId}}:sanctuary/start"
                });
                on("tactics.member_damaged", (_ev, state) => {
                    set("damaged_count", state.damaged_count + 1);
                });
                on("tactics.member_down", (_ev, state) => {
                    set("down_count", state.down_count + 1);
                });
                on("party.defeated", (ev, state) => {
                    set("defeated_count", state.defeated_count + 1);
                    set("last_outcome", ev.outcome);
                });
                project("diag", (state) => `down=${state.down_count}|def=${state.defeated_count}|out=${state.last_outcome}|dmg=${state.damaged_count}`);
                """);

            using StringWriter sw = new();
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
            return campDir;
        }

        string Diag(CampaignRunner r, string campId) =>
            string.Join(" ", r.Execute($"view {campId}:diag", DeterministicRandom.Shared).Select(f => f.Describe()));

        // 1 & 2. Both stepped AND clock-driven (real_time) tactical areas: solo 2 HP explorer burned by adjacent periodic fire
        //        falls ONCE via Tactics, terminal wipe stops ordinary movement before AND after save/reload!
        foreach (string mode in new[] { "stepped", "real_time" })
        {
            string campId = $"pd-solo-{mode.Replace("_", "")}";
            string campDir = BuildCampaign(campId, mode, useVitalFormation: false, ["hero2"]);
            ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

            // 1a. Periodic fire from burning crate:
            {
                CampaignRunner r = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
                r.Begin(DeterministicRandom.Shared);
                r.Execute("ignite-obj crate", DeterministicRandom.Shared);
                List<PlayFact> waitFacts = r.Execute("wait 3s", DeterministicRandom.Shared);

                Assert.Equal(0m, r.State.Party[0].Tracks["hp"].Current);
                Assert.True(r.State.Ended);
                Assert.Single(waitFacts.OfType<RustyTales.Core.Domains.Tactics.MemberDownFact>(), f => f.Name == "Hero");
                Assert.Single(waitFacts.OfType<EndedFact>());
                Assert.Contains("down=1|def=1|out=ended", Diag(r, campId), StringComparison.Ordinal);

                // Ordinary movement is blocked after terminal wipe:
                int xBefore = r.State.X;
                int yBefore = r.State.Y;
                r.Execute("forward", DeterministicRandom.Shared);
                Assert.Equal((xBefore, yBefore), (r.State.X, r.State.Y));

                // Save and reload preserves terminal wipe and continues blocking ordinary movement:
                List<ModuleDiagnostic> probs = [];
                CampaignState loaded = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(r.State, set)), $"{campId}.json", set, probs)!;
                Assert.Empty(probs);
                CampaignRunner r2 = new(rules, loaded);
                Assert.True(r2.State.Ended);
                r2.Execute("forward", DeterministicRandom.Shared);
                Assert.Equal((xBefore, yBefore), (r2.State.X, r2.State.Y));
            }

            // 1b. Direct lethal fire to the first character, plus double-addressing check (body:<area>@party does not double-hit; second fire does not re-trigger defeat):
            {
                CampaignRunner r = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 2));
                r.Begin(DeterministicRandom.Shared);
                // TacticsTargetProvider must not expose a second party target alongside the character target:
                Assert.Null(RustyTales.Core.Domains.Systemic.StimulusEngine.Resolve(r, $"body:{campId}:floor_a@party", allowDice: false));

                List<PlayFact> hit1 = r.Execute($"fire character:{r.State.Party[0].Id} 2", DeterministicRandom.Shared);
                Assert.True(r.State.Ended);
                Assert.Single(hit1.OfType<RustyTales.Core.Domains.Tactics.MemberDownFact>(), f => f.Name == "Hero");
                Assert.Contains("down=1|def=1|out=ended", Diag(r, campId), StringComparison.Ordinal);
            }
        }

        // 3. Surviving party member (2-member party, no vital): Hero falls at 0 HP, Ally stands -> NO wipe, party stays mobile!
        {
            string campId = "pd-duo";
            string campDir = BuildCampaign(campId, "stepped", useVitalFormation: false, ["hero2", "ally10"]);
            ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

            CampaignRunner r = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 3));
            r.Begin(DeterministicRandom.Shared);
            List<PlayFact> hit = r.Execute($"fire character:{r.State.Party[0].Id} 2", DeterministicRandom.Shared);

            Assert.Equal(0m, r.State.Party[0].Tracks["hp"].Current);
            Assert.Equal(10m, r.State.Party[1].Tracks["hp"].Current);
            Assert.False(r.State.Ended);
            Assert.Single(hit.OfType<RustyTales.Core.Domains.Tactics.MemberDownFact>(), f => f.Name == "Hero");
            Assert.Contains("down=1|def=0|out=", Diag(r, campId), StringComparison.Ordinal);

            // Second fire on the already-down character must NOT re-trigger MemberDownFact or defeat:
            List<PlayFact> hitAgain = r.Execute($"fire character:{r.State.Party[0].Id} 2", DeterministicRandom.Shared);
            Assert.Empty(hitAgain.OfType<RustyTales.Core.Domains.Tactics.MemberDownFact>());
            Assert.False(r.State.Ended);

            // Surviving party can still move:
            r.Execute("forward", DeterministicRandom.Shared);
            Assert.Equal((1, 1), (r.State.X, r.State.Y));
        }

        // 4. Vital formation member: Hero in vital slot falls -> triggers party defeat even while Ally stands at 10 HP!
        {
            string campId = "pd-vital";
            string campDir = BuildCampaign(campId, "stepped", useVitalFormation: true, ["hero2", "ally10"]);
            ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

            CampaignRunner r = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 4));
            r.Begin(DeterministicRandom.Shared);
            List<PlayFact> hit = r.Execute($"fire character:{r.State.Party[0].Id} 2", DeterministicRandom.Shared);

            Assert.Equal(0m, r.State.Party[0].Tracks["hp"].Current);
            Assert.Equal(10m, r.State.Party[1].Tracks["hp"].Current);
            Assert.True(r.State.Ended);
            Assert.Single(hit.OfType<RustyTales.Core.Domains.Tactics.MemberDownFact>(), f => f.Name == "Hero");
            Assert.Contains("down=1|def=1|out=ended", Diag(r, campId), StringComparison.Ordinal);
        }

        // 5. Authored respawn hook (`party.defeat` -> sanctuary/start): heals, clears conditions, teleports, keeps game active & mobile!
        {
            string campId = "pd-respawn";
            string campDir = BuildCampaign(campId, "real_time", useVitalFormation: false, ["hero2"]);
            ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

            CampaignRunner r = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 5));
            r.Begin(DeterministicRandom.Shared);
            r.Execute("respawn-on", DeterministicRandom.Shared);
            r.Execute("ignite-obj crate", DeterministicRandom.Shared);
            r.Execute("wait 3s", DeterministicRandom.Shared);

            Assert.False(r.State.Ended);
            Assert.Equal($"{campId}:sanctuary", r.State.Area.QualifiedId);
            Assert.Equal(10m, r.State.Party[0].Tracks["hp"].Current);
            Assert.Contains("down=1|def=1|out=respawned", Diag(r, campId), StringComparison.Ordinal);

            r.Execute("forward", DeterministicRandom.Shared);
            Assert.Equal((1, 0), (r.State.X, r.State.Y));
        }

        // 5b. R12012-1: Vital formation 2-member respawn — adjacent burning crate pulse collects BOTH party members;
        //     first hit downs vital Hero and respawns party to Sanctuary; pulse MUST NOT then hit Ally in Sanctuary!
        {
            string campId = "pd-vital-respawn";
            string campDir = BuildCampaign(campId, "real_time", useVitalFormation: true, ["hero2", "ally10"]);
            ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

            CampaignRunner r = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 51));
            r.Begin(DeterministicRandom.Shared);
            r.Execute("respawn-on", DeterministicRandom.Shared);
            r.Execute("ignite-obj crate", DeterministicRandom.Shared);
            r.Execute("wait 3s", DeterministicRandom.Shared);

            Assert.False(r.State.Ended);
            Assert.Equal($"{campId}:sanctuary", r.State.Area.QualifiedId);
            Assert.Equal(10m, r.State.Party[0].Tracks["hp"].Current);
            Assert.Equal(10m, r.State.Party[1].Tracks["hp"].Current);
            Assert.Contains("down=1|def=1|out=respawned", Diag(r, campId), StringComparison.Ordinal);
        }

        // 5c. R12012-2: Survivor-only `on_damaged` event (teleporting to Sanctuary) runs on nonlethal stimulus,
        //     and does NOT interrupt lethal stimulus `Fall` + `party.defeat`!
        {
            string campId = "pd-ondamaged";
            string campDir = BuildCampaign(campId, "stepped", useVitalFormation: false, ["hero2"], teleportOnDamaged: true);
            ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

            // Nonlethal hit (1 dmg on 2 HP): survives at 1 HP and runs `on_damaged` teleport to Sanctuary!
            {
                CampaignRunner r = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 52));
                r.Begin(DeterministicRandom.Shared);
                List<PlayFact> nonlethal = r.Execute($"fire character:{r.State.Party[0].Id} 1", DeterministicRandom.Shared);
                Assert.Equal(1m, r.State.Party[0].Tracks["hp"].Current);
                Assert.False(r.State.Ended);
                Assert.Empty(nonlethal.OfType<RustyTales.Core.Domains.Tactics.MemberDownFact>());
                Assert.Equal($"{campId}:sanctuary", r.State.Area.QualifiedId);
            }

            // Lethal hit (2 dmg on 2 HP): falls FIRST, runs `MemberDownFact` + `party.defeat` once, does NOT escape via `on_damaged`!
            {
                CampaignRunner r = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 53));
                r.Begin(DeterministicRandom.Shared);
                List<PlayFact> lethal = r.Execute($"fire character:{r.State.Party[0].Id} 2", DeterministicRandom.Shared);
                Assert.Equal(0m, r.State.Party[0].Tracks["hp"].Current);
                Assert.True(r.State.Ended);
                Assert.Equal($"{campId}:floor_a", r.State.Area.QualifiedId);
                Assert.Single(lethal.OfType<RustyTales.Core.Domains.Tactics.MemberDownFact>(), f => f.Name == "Hero");
                Assert.Contains("down=1|def=1|out=ended", Diag(r, campId), StringComparison.Ordinal);
            }
        }

        // 6. Nonlethal party case + monster control + offscreen monster death/rewards stay local!
        {
            string campId = "pd-controls";
            string campDir = BuildCampaign(campId, "stepped", useVitalFormation: false, ["hero10"]);
            ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
            RuleSet rules = set.Rules!;
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

            // 6a. Nonlethal fire on 10 HP explorer + direct lethal fire on goblin control:
            {
                CampaignRunner r = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 6));
                r.Begin(DeterministicRandom.Shared);
                List<PlayFact> nonlethal = r.Execute($"fire character:{r.State.Party[0].Id} 2", DeterministicRandom.Shared);
                Assert.Equal(8m, r.State.Party[0].Tracks["hp"].Current);
                Assert.False(r.State.Ended);
                Assert.Empty(nonlethal.OfType<RustyTales.Core.Domains.Tactics.MemberDownFact>());

                // Monster control: lethal fire kills goblin via Tactics:
                List<PlayFact> gobHit = r.Execute($"fire bodymember:{campId}:floor_a@gob:gob 2", DeterministicRandom.Shared);
                Assert.Single(gobHit.OfType<RustyTales.Core.Domains.Tactics.MemberDownFact>(), f => f.Name == "Goblin");
                Assert.Equal(25, r.State.Party[0].Experience);
                Assert.False(r.State.Ended);
            }

            // 6b. Offscreen monster death stays local to floor_a while party is in sanctuary:
            {
                CampaignRunner r = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 7));
                r.Begin(DeterministicRandom.Shared);
                r.Execute("ignite-obj gob_crate", DeterministicRandom.Shared);
                r.Execute("go-sanc", DeterministicRandom.Shared);
                Assert.Equal($"{campId}:sanctuary", r.State.Area.QualifiedId);

                List<PlayFact> offscreenWait = r.Execute("wait 3s", DeterministicRandom.Shared);
                Assert.Empty(offscreenWait.OfType<RefusedFact>());
                Assert.Single(offscreenWait.OfType<RustyTales.Core.Domains.Tactics.MemberDownFact>(), f => f.Name == "Goblin");
                // Offscreen monster death stays local to floor_a: no XP leaked to the party in sanctuary!
                Assert.Equal(0, r.State.Party[0].Experience);
                Assert.Equal(10m, r.State.Party[0].Tracks["hp"].Current);
                Assert.False(r.State.Ended);
                Assert.Equal($"{campId}:sanctuary", r.State.Area.QualifiedId);
                RustyTales.Core.Domains.Tactics.TacticsState tactics = RustyTales.Core.Domains.Tactics.TacticsDomain.StateOf(r.State.Domains);
                Assert.False(tactics.Areas[$"{campId}:floor_a"].ContainsKey("gob"));
                Assert.Contains("gob", tactics.Defeated[$"{campId}:floor_a"]);
            }

            // 6c. R12012-4: Offscreen nonlethal fire on a surviving monster still raises tactics.member_damaged and applies local pain condition!
            {
                string toughCampId = "pd-offscreen-survive";
                string toughCampDir = BuildCampaign(toughCampId, "stepped", useVitalFormation: false, ["hero10"], toughGoblin: true);
                ModuleSet toughSet = ModuleLoader.Load(toughCampDir, [scratch.Root], domains: TalesDomains.Default);
                RuleSet toughRules = toughSet.Rules!;
                Definition toughCamp = toughRules.OfType(DefinitionTypes.Campaign).Single();

                CampaignRunner r = new(toughRules, CampaignRunner.NewState(toughRules, toughCamp, CampaignRunner.StartingParty(toughRules, toughCamp)!, seed: 61));
                r.Begin(DeterministicRandom.Shared);
                r.Execute("ignite-obj gob_crate", DeterministicRandom.Shared);
                r.Execute("go-sanc", DeterministicRandom.Shared);

                r.Execute("wait 1s", DeterministicRandom.Shared);
                Assert.Contains("down=0|def=0|out=|dmg=1", Diag(r, toughCampId), StringComparison.Ordinal);
                RustyTales.Core.Domains.Tactics.TacticsState tactics = RustyTales.Core.Domains.Tactics.TacticsDomain.StateOf(r.State.Domains);
                RustyTales.Core.Domains.Tactics.BodyMember gob = tactics.Areas[$"{toughCampId}:floor_a"]["gob"].Members["gob"];
                Assert.Equal(8m, gob.State.Tracks["hp"].Current);
                Assert.Contains(gob.State.ActiveConditions.Entries, e => e.Condition.QualifiedId == "pd-rules:pained");
            }

            // 6d. R12012-3: Continuous tactical area with physical companions — pointman (2 HP) falls first and triggers SwapLeader;
            //     the in-range companion (10 HP) at its own neighboring cell STILL receives the pulse ONCE and drops to 8 HP!
            {
                string compCampId = "pd-companion-succ";
                string compCampDir = BuildCampaign(compCampId, "real_time", useVitalFormation: false, ["hero2", "ally10"], continuousCompanions: true);
                ModuleSet compSet = ModuleLoader.Load(compCampDir, [scratch.Root], domains: TalesDomains.Default);
                RuleSet compRules = compSet.Rules!;
                Definition compCamp = compRules.OfType(DefinitionTypes.Campaign).Single();

                using Rusty.Engine.Testing.EngineTestHost host = Rusty.Engine.Testing.EngineTestHost.Create();
                host.Call(engine =>
                {
                    CampaignRunner r = new(compRules, CampaignRunner.NewState(compRules, compCamp, CampaignRunner.StartingParty(compRules, compCamp)!, seed: 62))
                    {
                        SpatialBackend = new RustyTales.Presentation.Spatial.EngineSpatialBackend(engine.Spatial),
                    };
                    r.Begin(DeterministicRandom.Shared);

                    // Put pointman at (0.5, 1.5, 0) [cell 0,1] and companion at (1.5, 0.5, 0) [cell 1,0]:
                    // BOTH are within 1.0u of crate at (1.5, 1.5, 0) [cell 1,1]!
                    RustyTales.Core.Domains.Tactics.TacticsState tactics = RustyTales.Core.Domains.Tactics.TacticsDomain.StateOf(r.State.Domains);
                    tactics.SquadStance = "hold";
                    string compBodyId = RustyTales.Core.Domains.Tactics.TacticsArea.CompanionBodyId(r.State.Party[1].Id);
                    RustyTales.Core.Domains.Tactics.TacticalBody compBody = tactics.Areas[$"{compCampId}:floor_a"][compBodyId];
                    compBody.X = 1;
                    compBody.Y = 0;
                    compBody.SetWorldPose(1.5, 0.5, 0.0, 0.0);

                    r.Execute("ignite-obj crate", DeterministicRandom.Shared);
                    r.Execute("wait 1s", DeterministicRandom.Shared);

                    Assert.False(r.State.Ended);
                    Assert.Equal(0m, r.State.Party[0].Tracks["hp"].Current);
                    Assert.Equal(8m, r.State.Party[1].Tracks["hp"].Current);
                    Assert.Equal(r.State.Party[1].Id, tactics.ActiveLeaderId);
                    Assert.Contains("down=1|def=0|out=|dmg=1", Diag(r, compCampId), StringComparison.Ordinal);
                });
            }
        }
    }

    [Fact]
    public void AreaActorAndNpcMovement_PublishesMovementCommittedWithExactFields_ZeroPartyCosts_AndNoBlockedOrDuplicateEvents()
    {
        using TempModules scratch = new();
        string artDir = Path.Combine(scratch.Root, "nm-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            { "format": 1, "id": "nm-art", "kind": "assets", "version": "1.0.0", "title": "NM Art", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(artDir, "art.json"), """
            [
              { "type": "asset", "id": "npc_fig", "media": "sheet", "file": "npc.png", "frame_size": [1, 1], "faces": "right", "height": 1.0 }
            ]
            """);
        File.WriteAllBytes(Path.Combine(artDir, "npc.png"), Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));

        string rulesDir = Path.Combine(scratch.Root, "nm-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "nm-rules", "kind": "ruleset", "version": "1.0.0", "title": "NM Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "body", "name": "Body", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "explorer", "name": "Explorer", "levels": [ { "xp": 0, "hp": "10" } ] },
              { "type": "character-creation", "id": "std", "name": "Std", "default": true, "attributes": ["body"], "attribute_roll": "10" },
              { "type": "combat", "id": "std_combat", "name": "Combat", "initiative_mode": "elective", "round_seconds": 6, "budget": [ { "id": "action", "per_turn": "1" } ], "track": "hp", "defeated": "self.hp <= 0" },
              { "type": "item", "id": "ration", "name": "Ration", "kind": "consumable", "cost": 1, "currency": "gp", "weight": 1, "tags": ["food"] },
              { "type": "monster", "id": "scout", "name": "Scout", "tracks": { "hp": "10" }, "actions": [], "xp": 5 },
              { "type": "body", "id": "party_body", "name": "Party", "faction": "party", "step_ms": 300 },
              { "type": "body", "id": "npc_body", "name": "NPC Body", "faction": "enemy", "step_ms": 300 },
              {
                "type": "tactical_behavior",
                "id": "patrol_beh",
                "name": "Patrol",
                "think_ms": 50,
                "sight": 10,
                "view": "around",
                "start": "go",
                "states": { "go": { "do": "patrol" } }
              },
              {
                "type": "tactical_behavior",
                "id": "chase_beh",
                "name": "Chase",
                "think_ms": 50,
                "sight": 10,
                "view": "around",
                "start": "go",
                "states": { "go": { "do": "chase" } }
              },
              { "type": "encounter", "id": "stray", "name": "Stray", "monsters": [ { "monster": "scout", "count": "1" } ] }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "nm-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "nm-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "NM Camp",
              "provenance": "Test fixture",
              "requires": [ { "id": "nm-rules", "version": ">=1.0.0" }, { "id": "nm-art", "version": ">=1.0.0" } ],
              "scripts": { "files": ["scripts/ops.ts"], "state": { "log": "", "count": 0, "step_event_runs": 0, "teleport_on_guard": false, "dismiss_guard2_on_guard": false, "halt_on_runner": false } }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "plate_tripped", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "guard2_here", "value_type": "boolean", "initial": "true" },
              { "type": "variable", "id": "visitor_guard_here", "value_type": "boolean", "initial": "false" },
              { "type": "event", "id": "trip_plate", "kind": "set", "variable": "plate_tripped", "value": "true" },
              { "type": "event", "id": "park_guard2", "kind": "move_actor", "actor": "guard2", "at": [4, 0] },
              { "type": "event", "id": "halt_choice", "kind": "prompt", "text": "Halt!", "answers": [ "stay" ] },
              {
                "type": "event",
                "id": "talk_noop",
                "kind": "text",
                "text": "Hello."
              },
              {
                "type": "event",
                "id": "upkeep_tick",
                "kind": "take",
                "item": "nm-rules:ration",
                "count": 1
              },
              {
                "type": "event",
                "id": "to_tactics",
                "kind": "teleport",
                "area": "yard",
                "entry": "start"
              },
              {
                "type": "event",
                "id": "to_cont",
                "kind": "teleport",
                "area": "meadow",
                "entry": "start"
              },
              {
                "type": "area",
                "id": "dock",
                "name": "Dock",
                "map": [
                  "+--+--+--+--+--+--+",
                  "                  |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+  +  +  +  +  +  +",
                  "|                 |",
                  "+--+--+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 4], "facing": "east" }, "west_edge": { "at": [0, 0], "facing": "west" } },
                "exits": { "west": { "area": "plate_room", "entry": "enter" } },
                "step_events": [ { "every": 1, "event": "upkeep_tick" } ],
                "wandering": { "every": 1, "chance": 1, "combat": "nm-rules:std_combat", "encounters": [ { "encounter": "nm-rules:stray", "weight": 1 } ] },
                "actors": [
                  { "id": "ferryman", "name": "Ferryman", "at": [5, 4], "sprite": "nm-art:npc_fig", "movement": "still", "event": "talk_noop" },
                  { "id": "guard", "name": "Guard", "at": [2, 2], "sprite": "nm-art:npc_fig", "movement": "patrol", "waypoints": [ [2, 2], [2, 1], [3, 1] ], "event": "talk_noop" },
                  { "id": "guard2", "name": "Guard Two", "at": [4, 2], "sprite": "nm-art:npc_fig", "movement": "patrol", "waypoints": [ [4, 2], [4, 1], [4, 2] ], "when": "campaign.var.guard2_here", "event": "talk_noop" }
                ]
              },
              {
                "type": "area",
                "id": "plate_room",
                "name": "Plate Room",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": { "enter": { "at": [0, 0], "facing": "east" } },
                "triggers": [
                  { "id": "entry_plate", "at": [0, 0], "weight_triggered": true, "event": "trip_plate" }
                ],
                "actors": [
                  {
                    "id": "guard",
                    "name": "Visiting Guard",
                    "at": [1, 0],
                    "sprite": "nm-art:npc_fig",
                    "movement": "still",
                    "event": "talk_noop",
                    "schedule": [
                      { "when": "campaign.var.visitor_guard_here", "area": "dock", "at": [1, 1], "movement": "still" }
                    ]
                  }
                ]
              },
              {
                "type": "area",
                "id": "yard",
                "name": "Yard",
                "clock": { "mode": "real_time" },
                "map": [
                  "+--+--+--+--+",
                  "|           |",
                  "+  +  +  +  +",
                  "|           |",
                  "+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 1], "facing": "east" } },
                "step_events": [ { "every": 1, "event": "upkeep_tick" } ],
                "wandering": { "every": 1, "chance": 1, "combat": "nm-rules:std_combat", "encounters": [ { "encounter": "nm-rules:stray", "weight": 1 } ] }
              },
              {
                "type": "tactics",
                "id": "yard_tactics",
                "area": "yard",
                "bodies": [
                  { "id": "party", "body": "nm-rules:party_body", "party": true },
                  {
                    "id": "patrol_orc",
                    "body": "nm-rules:npc_body",
                    "name": "Orc",
                    "at": [3, 0],
                    "facing": "west",
                    "route": [ [3, 0], [2, 0] ],
                    "behavior": "nm-rules:patrol_beh",
                    "members": [ { "id": "orc", "monster": "nm-rules:scout", "name": "Orc" } ]
                  }
                ]
              },
              {
                "type": "area",
                "id": "meadow",
                "name": "Meadow",
                "clock": { "mode": "real_time" },
                "continuous": { "bounds": { "min": [0, 0, 0], "max": [10, 10, 4] } },
                "map": [
                  "+--+--+--+--+",
                  "|           |",
                  "+  +  +  +  +",
                  "|           |",
                  "+--+--+--+--+"
                ],
                "entries": { "start": { "at": [1, 1], "facing": "east" } },
                "step_events": [ { "every": 1, "event": "upkeep_tick" } ]
              },
              {
                "type": "tactics",
                "id": "meadow_tactics",
                "area": "meadow",
                "bodies": [
                  { "id": "party", "body": "nm-rules:party_body", "party": true },
                  {
                    "id": "runner",
                    "body": "nm-rules:npc_body",
                    "name": "Runner",
                    "at": [3, 1],
                    "pos": [3.5, 1.5, 0],
                    "facing": "west",
                    "behavior": "nm-rules:chase_beh",
                    "members": [ { "id": "r1", "monster": "nm-rules:scout", "name": "Runner" } ]
                  },
                  {
                    "id": "runner2",
                    "body": "nm-rules:npc_body",
                    "name": "Runner Two",
                    "at": [3, 0],
                    "pos": [3.5, 0.5, 0],
                    "facing": "west",
                    "behavior": "nm-rules:chase_beh",
                    "members": [ { "id": "r2", "monster": "nm-rules:scout", "name": "Runner Two" } ]
                  }
                ]
              },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "id": "hero",
                  "name": "Hero",
                  "race": "nm-rules:human",
                  "creation": "nm-rules:std",
                  "levels": [ { "class": "nm-rules:explorer", "gain": 10 } ],
                  "experience": 0,
                  "attributes": { "body": 10 },
                  "tracks": { "hp": { "current": 10, "max": 10 } },
                  "balances": { "gp": 0 },
                  "equipment": [],
                  "pack": [ "nm-rules:ration", "nm-rules:ration", "nm-rules:ration" ],
                  "conditions": []
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "NM Camp",
                "start": { "area": "dock", "entry": "start" },
                "inventory": { "shared": false, "spaces": 12 },
                "party": { "min": 0, "max": 2 },
                "starting_party": ["hero"],
                "roaming_parties": [
                  {
                    "id": "raiders",
                    "name": "Raiders",
                    "sprite": "nm-art:npc_fig",
                    "faction": "guild",
                    "attitude": 3,
                    "hostile": false,
                    "event": "talk_noop",
                    "route": [ { "area": "dock", "at": [1, 3], "wait": 99 } ]
                  }
                ]
              }
            ]
            """);

        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "ops.ts"), """
            command("row-north", () => {
                op({ op: "move_actor", actor: "ferryman", direction: "north", steps: 1 });
            });
            command("row-north2", () => {
                op({ op: "move_actor", actor: "ferryman", direction: "north", steps: 2 });
            });
            command("row-same", () => {
                op({ op: "move_actor", actor: "ferryman", at: [5, 0] });
            });
            command("row-raider", () => {
                op({ op: "move_actor", actor: "raiders", at: [1, 2] });
            });
            command("tp-on-guard", () => {
                set("teleport_on_guard", true);
            });
            command("dismiss-g2-on-guard", () => {
                set("dismiss_guard2_on_guard", true);
            });
            command("park-g2", () => {
                op({ op: "run_event", event: "nm-camp:park_guard2" });
            });
            command("restore-g2", () => {
                op({ op: "set_variable", variable: "nm-camp:guard2_here", value: true });
            });
            command("halt-on-runner", () => {
                set("halt_on_runner", true);
            });
            command("go-yard", () => {
                op({ op: "run_event", event: "nm-camp:to_tactics" });
            });
            command("go-meadow", () => {
                op({ op: "run_event", event: "nm-camp:to_cont" });
            });
            command("clear-log", () => {
                set("log", "");
                set("count", 0);
            });
            on("movement.committed", (ev, state) => {
                const cells = ev.crossed_cells.map(c => `${c.x},${c.y}`).join(";");
                const liveActor = ev.mover.startsWith("actor:") ? area_actors().find(a => `actor:${a.id}` === ev.mover) : undefined;
                const livePos = liveActor ? `${liveActor.x},${liveActor.y}` : "";
                const line = `${ev.mover}|${ev.cause}|${ev.area}|${ev.from.x},${ev.from.y}->${ev.to.x},${ev.to.y}|live=${livePos}|d=${ev.distance}|s=${ev.steps}|c=${cells}|i=${ev.interrupted}`;
                set("log", state.log ? `${state.log}\n${line}` : line);
                set("count", state.count + 1);
                if (state.dismiss_guard2_on_guard && ev.mover === "actor:guard") {
                    set("dismiss_guard2_on_guard", false);
                    op({ op: "set_variable", variable: "nm-camp:guard2_here", value: false });
                }
                if (state.teleport_on_guard && ev.mover === "actor:guard") {
                    set("teleport_on_guard", false);
                    op({ op: "run_event", event: "nm-camp:to_tactics" });
                }
                if (state.halt_on_runner && ev.mover === "body:runner") {
                    set("halt_on_runner", false);
                    op({ op: "run_event", event: "nm-camp:halt_choice" });
                }
            });
            project("diag", (state) => {
                const ferry = area_actors().find(a => a.id === "ferryman");
                const ferryPos = ferry ? `${ferry.x},${ferry.y}` : "none";
                return `n=${state.count}|ferry=${ferryPos}\n${state.log}`;
            });
            """);

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        string Diag(CampaignRunner r) =>
            string.Join(" ", r.Execute("view nm-camp:diag", DeterministicRandom.Shared).Select(f => f.Describe()));

        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);

        // 1. Direct move_actor (ferryman (5,4) -> (5,3)): exact 1 post-move event immediately (R12016-4: area_actors()
        //    queried INSIDE the handler already observes live=5,3!), zero party steps/upkeep/wandering!
        runner.Execute("row-north", DeterministicRandom.Shared);
        string afterOne = Diag(runner);
        Assert.Contains("n=1|ferry=5,3", afterOne, StringComparison.Ordinal);
        Assert.Contains("actor:ferryman|npc|nm-camp:dock|5,4->5,3|live=5,3|d=1|s=0|c=5,3|i=false", afterOne, StringComparison.Ordinal);
        Assert.Equal(0, runner.State.ElapsedSteps);
        Assert.Equal(3, runner.State.Party[0].Pack.Count);
        Assert.Null(runner.State.PendingCombat);

        // 2. Multi-step directional move_actor (ferryman (5,3) -> (5,1), 2 cells) + blocked move into wall + zero-displacement explicit at + roaming party decline (R12016-3):
        runner.Execute("clear-log", DeterministicRandom.Shared);
        runner.Execute("row-north2", DeterministicRandom.Shared);
        string afterTwo = Diag(runner);
        Assert.Contains("n=1|ferry=5,1", afterTwo, StringComparison.Ordinal);
        Assert.Contains("actor:ferryman|npc|nm-camp:dock|5,3->5,1|live=5,1|d=2|s=0|c=5,2;5,1|i=false", afterTwo, StringComparison.Ordinal);

        // Move one more north to (5,0), then blocked north into wall, zero-displacement explicit at, and roaming party move_actor MUST emit ZERO events:
        runner.Execute("clear-log", DeterministicRandom.Shared);
        runner.Execute("row-north", DeterministicRandom.Shared);
        Assert.Contains("n=1|ferry=5,0", Diag(runner), StringComparison.Ordinal);

        runner.Execute("clear-log", DeterministicRandom.Shared);
        runner.Execute("row-north", DeterministicRandom.Shared); // blocked at top wall!
        runner.Execute("row-same", DeterministicRandom.Shared);  // zero-displacement at [5,0]!
        List<PlayFact> raiderRefused = runner.Execute("row-raider", DeterministicRandom.Shared); // R12016-3: roaming party declined before emitting!
        Assert.Contains("n=0|ferry=5,0", Diag(runner), StringComparison.Ordinal);
        Assert.Contains(raiderRefused, f => f.Describe().Contains("roaming party", StringComparison.OrdinalIgnoreCase));

        // 3. Autonomous patrol move via `tick 1`: guard moves (2,2)->(2,1), guard2 moves (4,2)->(4,1), emits once each, zero party costs!
        runner.Execute("clear-log", DeterministicRandom.Shared);
        runner.Execute("tick 1", DeterministicRandom.Shared);
        string afterPatrol = Diag(runner);
        Assert.Contains("n=2|ferry=5,0", afterPatrol, StringComparison.Ordinal);
        Assert.Contains("actor:guard|npc|nm-camp:dock|2,2->2,1|live=2,1|d=1|s=0|c=2,1|i=false", afterPatrol, StringComparison.Ordinal);
        Assert.Contains("actor:guard2|npc|nm-camp:dock|4,2->4,1|live=4,1|d=1|s=0|c=4,1|i=false", afterPatrol, StringComparison.Ordinal);
        Assert.Equal(0, runner.State.ElapsedSteps);
        Assert.Equal(3, runner.State.Party[0].Pack.Count);
        Assert.Null(runner.State.PendingCombat);

        // 3b. R12016-2: Party sector exit into `plate_room` (no actors) MUST still evaluate destination `entry_plate`!
        {
            CampaignRunner exitRunner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 2));
            exitRunner.Begin(DeterministicRandom.Shared);
            exitRunner.State.X = 0;
            exitRunner.State.Y = 0;
            exitRunner.State.Facing = Facing.West;
            exitRunner.Execute("forward", DeterministicRandom.Shared);
            Assert.Equal("nm-camp:plate_room", exitRunner.State.Area.QualifiedId);
            Assert.True(exitRunner.State.Variables["plate_tripped"].Boolean);
        }

        // 3b-ii. R12016-5 & R12016-6:
        //   - Dismissing `guard2` from `guard`'s patrol listener skips `guard2`'s patrol in the same turn (no move, no stored position write)!
        //   - Running an authored `move_actor` event (`park_guard2`) while `guard2` is absent updates its parked cell `[4, 0]` with ZERO movement.committed events,
        //     and when `guard2` returns (`guard2_here = true`) it appears at `[4, 0]`!
        {
            CampaignRunner dismissRunner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 3));
            dismissRunner.Begin(DeterministicRandom.Shared);
            dismissRunner.Execute("clear-log", DeterministicRandom.Shared);
            dismissRunner.Execute("dismiss-g2-on-guard", DeterministicRandom.Shared);
            dismissRunner.Execute("tick 1", DeterministicRandom.Shared);
            string afterDismiss = Diag(dismissRunner);
            Assert.Contains("n=1|", afterDismiss, StringComparison.Ordinal);
            Assert.Contains("actor:guard|npc|nm-camp:dock|2,2->2,1|live=2,1|", afterDismiss, StringComparison.Ordinal);
            Assert.DoesNotContain("actor:guard2", afterDismiss, StringComparison.Ordinal);
            Assert.False(RustyTales.Core.Domains.ActorsDomain.StateOf(dismissRunner.State.Domains).Positions.TryGetValue("nm-camp:dock", out var dPos) && dPos.ContainsKey("guard2"));

            // R12016-6: Authored move_actor while guard2 is absent updates parking cell silently (0 events):
            dismissRunner.Execute("clear-log", DeterministicRandom.Shared);
            dismissRunner.Execute("park-g2", DeterministicRandom.Shared);
            Assert.Contains("n=0|", Diag(dismissRunner), StringComparison.Ordinal);
            dismissRunner.Execute("restore-g2", DeterministicRandom.Shared);
            RustyTales.Core.Domains.ActiveActor? returnedGuard2 = dismissRunner.Actors.InArea(dismissRunner.State.Area).FirstOrDefault(a => a.Id == "guard2");
            Assert.NotNull(returnedGuard2);
            Assert.Equal((4, 0), (returnedGuard2!.X, returnedGuard2.Y));

            // R12016-8: A scheduled visitor sharing an area-local ID (`guard` from `plate_room` visiting `dock`)
            // MUST NOT throw ArgumentException on an ordinary actor turn!
            dismissRunner.State.Variables["visitor_guard_here"] = RustyTales.Kernel.Expressions.Value.Of(true);
            Assert.Equal(2, dismissRunner.Actors.InArea(dismissRunner.State.Area).Count(a => a.Id == "guard"));
            dismissRunner.Execute("tick 1", DeterministicRandom.Shared);
        }

        // 3b-iii. R12016-9: A party-free campaign (empty party) with an ordinary tactical route MUST still commit
        //         and publish movement on `wait 400ms` (not freeze because `Party.Count == 0`)!
        {
            CampaignRunner emptyPartyRunner = new(rules, CampaignRunner.NewState(rules, campaign, [], seed: 5));
            emptyPartyRunner.Begin(DeterministicRandom.Shared);
            emptyPartyRunner.Execute("go-yard", DeterministicRandom.Shared);
            emptyPartyRunner.Execute("clear-log", DeterministicRandom.Shared);
            emptyPartyRunner.Execute("wait 400ms", DeterministicRandom.Shared);
            string emptyPartyLog = Diag(emptyPartyRunner);
            Assert.Contains("body:patrol_orc|npc|nm-camp:yard|3,0->2,0|live=|d=1|s=0|c=2,0|i=false", emptyPartyLog, StringComparison.Ordinal);
        }

        // 3c. R12016-1: Patrol movement.committed listener teleporting party to `yard` stops remaining `dock` actor (`guard2`) from stepping into `yard`!
        runner.Execute("clear-log", DeterministicRandom.Shared);
        runner.Execute("tp-on-guard", DeterministicRandom.Shared);
        runner.Execute("tick 1", DeterministicRandom.Shared);
        string afterTpPatrol = Diag(runner);
        Assert.Equal("nm-camp:yard", runner.State.Area.QualifiedId);
        Assert.Contains("actor:guard|npc|nm-camp:dock|2,1->3,1|live=3,1|d=1|s=0|c=3,1|i=false", afterTpPatrol, StringComparison.Ordinal);
        Assert.DoesNotContain("actor:guard2", afterTpPatrol, StringComparison.Ordinal);
        Assert.False(RustyTales.Core.Domains.ActorsDomain.StateOf(runner.State.Domains).Positions.TryGetValue("nm-camp:yard", out var yardPos) && yardPos.ContainsKey("guard2"));

        // 4. Existing grid tactical NPC move (`body:patrol_orc` route west (3,0)->(2,0)): preserves zero party costs & exact event fields!
        runner.Execute("clear-log", DeterministicRandom.Shared);
        runner.Execute("wait 400ms", DeterministicRandom.Shared);
        string afterTactics = Diag(runner);
        Assert.Contains("body:patrol_orc|npc|nm-camp:yard|3,0->2,0|live=|d=1|s=0|c=2,0|i=false", afterTactics, StringComparison.Ordinal);
        Assert.Equal(0, runner.State.ElapsedSteps);
        Assert.Equal(3, runner.State.Party[0].Pack.Count);
        Assert.Null(runner.State.PendingCombat);

        // 5. Continuous tactical NPC body move (`body:runner` chasing toward party): publishes movement.committed with continuous distance & zero party costs,
        //    AND (R12016-7) a movement.committed listener opening a blocking prompt halts the remaining continuous body (`runner2`) on that tick!
        using Rusty.Engine.Testing.EngineTestHost host = Rusty.Engine.Testing.EngineTestHost.Create();
        host.Call(engine =>
        {
            runner.SpatialBackend = new RustyTales.Presentation.Spatial.EngineSpatialBackend(engine.Spatial);
            runner.Execute("go-meadow", DeterministicRandom.Shared);
            runner.Execute("clear-log", DeterministicRandom.Shared);
            runner.Execute("halt-on-runner", DeterministicRandom.Shared);
            runner.Execute("wait 500ms", DeterministicRandom.Shared);
            string afterCont = Diag(runner);
            Assert.True(runner.IsAwaitingInput());
            Assert.Contains("body:runner|npc|nm-camp:meadow|", afterCont, StringComparison.Ordinal);
            Assert.DoesNotContain("body:runner2|", afterCont, StringComparison.Ordinal);
            Assert.Contains("|s=0|", afterCont, StringComparison.Ordinal);
            Assert.Equal(0, runner.State.ElapsedSteps);
            Assert.Equal(3, runner.State.Party[0].Pack.Count);
        });
    }
}
