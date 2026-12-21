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
                op({ op: "apply_systemic_condition", target: "party:0", condition: "sw-rules:burning" });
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

        // 2. Apply burning to party:0, advance 1s (before 2s due time), save WITHOUT pending emission first and WITH pending emission.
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
        Assert.Equal(ConditionExpiry.GameMs(5000), afterLoad!.Expiry);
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
}
