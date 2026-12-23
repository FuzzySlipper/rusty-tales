using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Kernel.Trace;

namespace RustyTales.Tests;

/// <summary>
/// Focused tests for #12202: forced RNG sequence / Wichmann-Hill injection (<c>--rng-sequence</c>)
/// and scripted <c>page_wait</c> checkpoints (<c>--pause-on-page-wait</c> + <c>continue</c>),
/// keeping normal production play unchanged.
/// </summary>
public sealed class ForcedRngAndPageWaitTraceTests
{
    [Fact]
    public void ForcedSequenceRandom_ConsumesOneBasedZeroBasedSidesAndFallback()
    {
        ForcedSequenceRandom seq = ForcedSequenceRandom.ParseJson("""
        {
          "mode": "sequence",
          "indexing": "one_based",
          "exhausted": "fallback",
          "rolls": [
            6,
            { "value": 1, "sides": 20 },
            { "raw": 0, "sides": 100 }
          ]
        }
        """);

        DiceRoller dice = new(seq, 42, "test.forced");
        Assert.Equal(6, dice.Roll(1, 6));
        Assert.Equal(1, dice.Roll(1, 20));
        Assert.Equal(1, dice.Roll(1, 100));
        Assert.Equal(3, seq.ConsumedCount);
        Assert.Equal(0, seq.RemainingCount);

        // Exhausted in fallback mode delegates to DeterministicRandom without failing.
        long fallbackRoll = dice.Roll(1, 6);
        Assert.InRange(fallbackRoll, 1, 6);

        // Sides mismatch fails fast.
        ForcedSequenceRandom strictSides = ForcedSequenceRandom.ParseJson("""[{ "value": 3, "sides": 6 }]""");
        DiceRoller strictDice = new(strictSides, 1, "test.strict");
        Assert.Throws<ForcedRandomException>(() => strictDice.Roll(1, 20));

        // Exhausted in error mode fails fast.
        ForcedSequenceRandom strictExhaust = ForcedSequenceRandom.ParseJson("""{ "exhausted": "error", "rolls": [2] }""");
        DiceRoller exhaustDice = new(strictExhaust, 1, "test.exhaust");
        Assert.Equal(2, exhaustDice.Roll(1, 6));
        Assert.Throws<ForcedRandomException>(() => exhaustDice.Roll(1, 6));
    }

    [Fact]
    public void WichmannHillRandom_ProducesTextbookAS183Draws_AndParsesConfigShape()
    {
        WichmannHillRandom wh = new(1234, 5678, 9101);
        // First step: s1=(171*1234)%30269=29400, s2=(172*5678)%30307=6792, s3=(170*9101)%30323=697
        // u = (29400/30269 + 6792/30307 + 697/30323) % 1.0 ≈ 0.21837... -> floor(u * 100) = 21.
        uint first = wh.NextBounded(100);
        Assert.Equal((29400, 6792, 697), wh.CurrentSeeds);
        Assert.Equal(21u, first);

        // Parsing `{ "config": ... }` / `{ "rng": { "mode": "forced", "seeds": [...] } }` matches identically.
        ForcedSequenceRandom parsed = ForcedSequenceRandom.ParseJson("""{ "rng": { "mode": "forced", "seeds": [1234, 5678, 9101] } }""");
        DiceRoller roller = new(parsed, 1, "test.wh");
        Assert.Equal(22, roller.Roll(1, 100)); // 0-based 21 -> 1-based face 22
        Assert.Equal("forced", parsed.Metadata.Mode);
        Assert.Equal([1234, 5678, 9101], parsed.Metadata.Seeds);
    }

    [Fact]
    public void CliPlay_RngSequenceDrivesScriptRolls_RecordsTraceRngMetadata_AndLeavesNormalPlayUnchanged()
    {
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WriteParityFixture(scratch);
        ValidateAll(scratch, campDir, rulesDir);

        string scriptPath = Path.Combine(scratch.Root, "rolls.txt");
        File.WriteAllText(scriptPath, "roll-three\n");

        string rngPath = Path.Combine(scratch.Root, "forced-rng.json");
        File.WriteAllText(rngPath, """
        {
          "mode": "forced",
          "indexing": "one_based",
          "exhausted": "error",
          "rolls": [
            { "value": 6, "sides": 6 },
            { "value": 19, "sides": 20 },
            { "value": 42, "sides": 100 }
          ]
        }
        """);

        string tracePath = Path.Combine(scratch.Root, "forced.trace.jsonl");
        (int code, string output) = CampaignTests.Run(
            scratch,
            "play",
            "--campaign", campDir,
            "--modules", scratch.Root,
            "--seed", "7",
            "--rng-sequence", rngPath,
            "--script", scriptPath,
            "--trace", tracePath);
        Assert.True(code == 0, output);
        Assert.Contains("rolled: 6, 19, 42", output, StringComparison.Ordinal);

        TraceDocument doc = CanonicalTraceEmitter.ReadJsonLines(File.ReadAllText(tracePath));
        Assert.NotNull(doc.Rng);
        Assert.Equal("forced", doc.Rng!["mode"]?.GetValue<string>());
        Assert.Equal(3, doc.Rng["sequence_length"]?.GetValue<int>());

        // Production default (no --rng-sequence) uses normal deterministic seeded RNG and omits forced rng header.
        string normalTracePath = Path.Combine(scratch.Root, "normal.trace.jsonl");
        (int normalCode, string normalOutput) = CampaignTests.Run(
            scratch,
            "play",
            "--campaign", campDir,
            "--modules", scratch.Root,
            "--seed", "7",
            "--script", scriptPath,
            "--trace", normalTracePath);
        Assert.True(normalCode == 0, normalOutput);
        Assert.DoesNotContain("rolled: 6, 19, 42", normalOutput, StringComparison.Ordinal);

        TraceDocument normalDoc = CanonicalTraceEmitter.ReadJsonLines(File.ReadAllText(normalTracePath));
        Assert.Null(normalDoc.Rng);
    }

    [Fact]
    public void PageWaitCheckpoints_EmitOneStepPerPage_WhileProductionDefaultEmitsFullChain()
    {
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WriteParityFixture(scratch);
        ValidateAll(scratch, campDir, rulesDir);

        // 1. Default play (no --pause-on-page-wait): all three opening messages emit in step 0, and forward moves immediately.
        string normalScript = Path.Combine(scratch.Root, "normal.txt");
        File.WriteAllText(normalScript, "forward\n");
        string normalTracePath = Path.Combine(scratch.Root, "normal-pages.jsonl");
        (int normalCode, string normalOut) = CampaignTests.Run(
            scratch,
            "play",
            "--campaign", campDir,
            "--modules", scratch.Root,
            "--seed", "7",
            "--script", normalScript,
            "--trace", normalTracePath);
        Assert.True(normalCode == 0, normalOut);

        TraceDocument normalDoc = CanonicalTraceEmitter.ReadJsonLines(File.ReadAllText(normalTracePath));
        Assert.Equal(2, normalDoc.Steps.Count); // step 0 (begin with all 3 messages), step 1 (forward)
        Assert.Equal(3, normalDoc.Steps[0].Facts.Count(f => f.Kind == "text"));

        // 2. With --pause-on-page-wait:
        //    - step 0 emits only msg.1 (page_wait: true) and pauses;
        //    - forward while paused is refused;
        //    - continue #1 emits msg.2 (page_wait: false) + msg.3 (page_wait: true) and pauses;
        //    - continue #2 closes the final page_wait;
        //    - forward now moves cleanly.
        string pagedScript = Path.Combine(scratch.Root, "paged.txt");
        File.WriteAllText(pagedScript, "forward\ncontinue\ncontinue\nforward\n");
        string pagedTracePath = Path.Combine(scratch.Root, "paged.jsonl");
        (int pagedCode, string pagedOut) = CampaignTests.Run(
            scratch,
            "play",
            "--campaign", campDir,
            "--modules", scratch.Root,
            "--seed", "7",
            "--pause-on-page-wait",
            "--script", pagedScript,
            "--trace", pagedTracePath);
        Assert.True(pagedCode == 0, pagedOut);

        TraceDocument pagedDoc = CanonicalTraceEmitter.ReadJsonLines(File.ReadAllText(pagedTracePath));
        Assert.Equal(5, pagedDoc.Steps.Count);

        // Step 0 (Begin): only page 1 (msg.1)
        List<TraceFactRecord> step0Texts = pagedDoc.Steps[0].Facts.Where(f => f.Kind == "text").ToList();
        Assert.Single(step0Texts);
        Assert.Equal("w7.msg.1", step0Texts[0].MessageId);
        Assert.True(step0Texts[0].PageWait);

        // Step 1 ("forward" while paused): refused
        Assert.Contains(pagedDoc.Steps[1].Facts, f => f.Kind == "refused" && f.Text.Contains("continue", StringComparison.Ordinal));

        // Step 2 ("continue"): msg.2 (page_wait: false) followed by msg.3 (page_wait: true)
        List<TraceFactRecord> step2Texts = pagedDoc.Steps[2].Facts.Where(f => f.Kind == "text").ToList();
        Assert.Equal(2, step2Texts.Count);
        Assert.Equal("w7.msg.2", step2Texts[0].MessageId);
        Assert.False(step2Texts[0].PageWait);
        Assert.Equal("w7.msg.3", step2Texts[1].MessageId);
        Assert.True(step2Texts[1].PageWait);

        // Step 3 ("continue"): closes final page wait cleanly without refusal
        Assert.DoesNotContain(pagedDoc.Steps[3].Facts, f => f.Kind == "refused");

        // Step 4 ("forward"): party moves from [0,0] to [1,0]
        Assert.Contains(pagedDoc.Steps[4].Facts, f => f.Kind == "moved");
    }

    [Fact]
    public void ScriptedEmitTextPageWaits_DeferFollowingEffectsAndStateChangesAcrossContinue_WhileDefaultRunsUnpaused()
    {
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WriteParityFixture(scratch);
        ValidateAll(scratch, campDir, rulesDir);

        // 1. With --pause-on-page-wait: finish the opening 2 page waits, then run `two-pages` which emits
        //    Page A (page_wait: true), sets stage=1, emits Page B (page_wait: true), sets stage=2.
        string pausedScript = Path.Combine(scratch.Root, "scripted-pages-paused.txt");
        File.WriteAllText(pausedScript, "continue\ncontinue\ntwo-pages\ncontinue\ncontinue\n");
        string pausedTracePath = Path.Combine(scratch.Root, "scripted-pages-paused.jsonl");
        (int pausedCode, string pausedOut) = CampaignTests.Run(
            scratch,
            "play",
            "--campaign", campDir,
            "--modules", scratch.Root,
            "--seed", "7",
            "--pause-on-page-wait",
            "--script", pausedScript,
            "--trace", pausedTracePath);
        Assert.True(pausedCode == 0, pausedOut);

        TraceDocument pausedDoc = CanonicalTraceEmitter.ReadJsonLines(File.ReadAllText(pausedTracePath));
        // Steps: 0=begin(msg1), 1=continue(msg2+msg3), 2=continue(close intro), 3=two-pages(Page A, stage=0), 4=continue(Page B, stage=1), 5=continue(stage=2)
        Assert.Equal(6, pausedDoc.Steps.Count);

        TraceStepRecord pageAStep = pausedDoc.Steps[3];
        List<TraceFactRecord> pageATexts = pageAStep.Facts.Where(f => f.Kind == "text").ToList();
        Assert.Single(pageATexts);
        Assert.Equal("w7.msg.10", pageATexts[0].MessageId);
        Assert.Equal("Script page A", pageATexts[0].Text);
        Assert.Equal(0, StageOf(pageAStep));

        TraceStepRecord pageBStep = pausedDoc.Steps[4];
        List<TraceFactRecord> pageBTexts = pageBStep.Facts.Where(f => f.Kind == "text").ToList();
        Assert.Single(pageBTexts);
        Assert.Equal("w7.msg.11", pageBTexts[0].MessageId);
        Assert.Equal("Script page B", pageBTexts[0].Text);
        Assert.Equal(1, StageOf(pageBStep));

        TraceStepRecord finalStep = pausedDoc.Steps[5];
        Assert.DoesNotContain(finalStep.Facts, f => f.Kind == "text");
        Assert.Equal(2, StageOf(finalStep));

        // 2. Without --pause-on-page-wait: default unpaused play emits both pages and stage=2 in one step.
        string normalScript = Path.Combine(scratch.Root, "scripted-pages-normal.txt");
        File.WriteAllText(normalScript, "two-pages\n");
        string normalTracePath = Path.Combine(scratch.Root, "scripted-pages-normal.jsonl");
        (int normalCode, string normalOut) = CampaignTests.Run(
            scratch,
            "play",
            "--campaign", campDir,
            "--modules", scratch.Root,
            "--seed", "7",
            "--script", normalScript,
            "--trace", normalTracePath);
        Assert.True(normalCode == 0, normalOut);

        TraceDocument normalDoc = CanonicalTraceEmitter.ReadJsonLines(File.ReadAllText(normalTracePath));
        Assert.Equal(2, normalDoc.Steps.Count);
        List<TraceFactRecord> combinedTexts = normalDoc.Steps[1].Facts.Where(f => f.Kind == "text").ToList();
        Assert.Equal(2, combinedTexts.Count);
        Assert.Equal("w7.msg.10", combinedTexts[0].MessageId);
        Assert.Equal("w7.msg.11", combinedTexts[1].MessageId);
        Assert.Equal(2, StageOf(normalDoc.Steps[1]));

        static int StageOf(TraceStepRecord step) =>
            step.RawState.Entries["scripts"]!["parity-camp"]!["stage"]!.GetValue<int>();
    }

    [Fact]
    public void ScriptedPageWaits_PreserveOrderAcrossExportedAction_AndMultipleEventSubscribers()
    {
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WriteParityFixture(scratch);
        ValidateAll(scratch, campDir, rulesDir);

        // 1. Exported action inside a paused script (R12202-3):
        //    Command emits A, calls parity-rules:bc (emits B then C), then emits D.
        //    Continues must produce exact unpaused execution order: A, B, C, D.
        string actionScript = Path.Combine(scratch.Root, "action-order.txt");
        File.WriteAllText(actionScript, "continue\ncontinue\naction-pages\ncontinue\ncontinue\ncontinue\ncontinue\n");
        string actionTracePath = Path.Combine(scratch.Root, "action-order.jsonl");
        (int actionCode, string actionOut) = CampaignTests.Run(
            scratch,
            "play",
            "--campaign", campDir,
            "--modules", scratch.Root,
            "--seed", "7",
            "--pause-on-page-wait",
            "--script", actionScript,
            "--trace", actionTracePath);
        Assert.True(actionCode == 0, actionOut);

        TraceDocument actionDoc = CanonicalTraceEmitter.ReadJsonLines(File.ReadAllText(actionTracePath));
        // Steps 3..6 are A, B, C, D; step 7 closes the final page wait.
        Assert.Equal("Page A", Assert.Single(actionDoc.Steps[3].Facts, f => f.Kind == "text").Text);
        Assert.Equal("Page B", Assert.Single(actionDoc.Steps[4].Facts, f => f.Kind == "text").Text);
        Assert.Equal("Page C", Assert.Single(actionDoc.Steps[5].Facts, f => f.Kind == "text").Text);
        Assert.Equal("Page D", Assert.Single(actionDoc.Steps[6].Facts, f => f.Kind == "text").Text);
        Assert.DoesNotContain(actionDoc.Steps[7].Facts, f => f.Kind == "text");

        // 2. Multiple subscribers to one exported event (R12202-2):
        //    Both parity-rules and parity-camp subscribe to parity-rules:multi with a page_wait emit_text.
        //    First subscriber emits Sub 1 on the command step; second subscriber emits Sub 2 only on continue.
        string subScript = Path.Combine(scratch.Root, "multi-sub.txt");
        File.WriteAllText(subScript, "continue\ncontinue\nmulti-sub\ncontinue\ncontinue\n");
        string subTracePath = Path.Combine(scratch.Root, "multi-sub.jsonl");
        (int subCode, string subOut) = CampaignTests.Run(
            scratch,
            "play",
            "--campaign", campDir,
            "--modules", scratch.Root,
            "--seed", "7",
            "--pause-on-page-wait",
            "--script", subScript,
            "--trace", subTracePath);
        Assert.True(subCode == 0, subOut);

        TraceDocument subDoc = CanonicalTraceEmitter.ReadJsonLines(File.ReadAllText(subTracePath));
        Assert.Equal("Sub 1", Assert.Single(subDoc.Steps[3].Facts, f => f.Kind == "text").Text);
        Assert.Equal("Sub 2", Assert.Single(subDoc.Steps[4].Facts, f => f.Kind == "text").Text);
        Assert.DoesNotContain(subDoc.Steps[5].Facts, f => f.Kind == "text");
    }

    private static void ValidateAll(TempModules scratch, string campDir, string rulesDir)
    {
        (int rulesCode, string rulesOut) = CampaignTests.Run(scratch, "module", "validate", rulesDir, "--modules", scratch.Root);
        Assert.True(rulesCode == 0, rulesOut);
        (int campCode, string campOut) = CampaignTests.Run(scratch, "module", "validate", campDir, "--modules", scratch.Root);
        Assert.True(campCode == 0, campOut);
    }

    private static (string CampDir, string RulesDir) WriteParityFixture(TempModules scratch)
    {
        string artDir = Path.Combine(scratch.Root, "parity-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
        {
          "format": 1,
          "id": "parity-art",
          "kind": "assets",
          "version": "0.1.0",
          "title": "Parity Art",
          "requires": [],
          "provenance": "Test fixture."
        }
        """);

        string rulesDir = Path.Combine(scratch.Root, "parity-rules");
        Directory.CreateDirectory(Path.Combine(rulesDir, "scripts"));
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        {
          "format": 1,
          "id": "parity-rules",
          "kind": "ruleset",
          "version": "0.1.0",
          "title": "Parity Rules",
          "requires": [],
          "provenance": "Test fixture.",
          "scripts": {
            "files": ["scripts/rules.ts"],
            "exports": {
              "actions": {
                "bc": { "description": "Emits page B then page C.", "params": {} },
                "broadcast": { "description": "Emits parity-rules:multi.", "params": {} }
              },
              "events": {
                "multi": { "description": "Broadcast event for multi-subscriber page wait test.", "payload": { "record": {} } }
              }
            }
          }
        }
        """);
        File.WriteAllText(Path.Combine(rulesDir, "scripts", "rules.ts"), """
        exportAction("bc", () => {
          op({ op: "emit_text", text: "Page B", page_wait: true });
          op({ op: "emit_text", text: "Page C", page_wait: true });
          return undefined;
        });
        exportAction("broadcast", () => {
          emitEvent("multi", {});
          return undefined;
        });
        on("parity-rules:multi", () => {
          op({ op: "emit_text", text: "Sub 1", page_wait: true });
        });
        """);
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), """
        [
          { "type": "track", "id": "hp", "name": "Health", "min": "0", "max": "20" },
          {
            "type": "combat",
            "id": "fight",
            "name": "Fight",
            "round_seconds": 3,
            "track": "hp",
            "defeated": "self.hp <= 0",
            "dead": "never",
            "initiative": "1d10",
            "initiative_by": "creature",
            "initiative_order": "highest-first",
            "initiative_each": "combat",
            "budget": [{ "id": "action", "per_turn": 1 }]
          }
        ]
        """);

        string campDir = Path.Combine(scratch.Root, "parity-camp");
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "parity-camp",
          "kind": "campaign",
          "version": "0.1.0",
          "title": "Parity Camp",
          "requires": [{ "id": "parity-rules", "version": "^0.1.0" }, { "id": "parity-art", "version": "^0.1.0" }],
          "provenance": "Test fixture.",
          "scripts": {
            "files": ["scripts/parity.ts"],
            "state": { "stage": 0 }
          }
        }
        """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
        [
          { "type": "campaign", "id": "campaign", "name": "Parity", "start": { "area": "road", "entry": "start" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero"], "intro": "intro_1" },
          { "type": "character", "id": "hero", "name": "Hero", "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } } },
          { "type": "area", "id": "road", "name": "Forest Road", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } } },
          { "type": "event", "id": "intro_1", "kind": "text", "message_id": "w7.msg.1", "page_wait": true, "text": "Page one.", "next": "intro_2" },
          { "type": "event", "id": "intro_2", "kind": "text", "message_id": "w7.msg.2", "page_wait": false, "text": "Page two part A.", "next": "intro_3" },
          { "type": "event", "id": "intro_3", "kind": "text", "message_id": "w7.msg.3", "page_wait": true, "text": "Page two part B." }
        ]
        """);
        File.WriteAllText(Path.Combine(campDir, "scripts", "parity.ts"), """
        command("roll-three", () => {
          const a = roll(6);
          const b = roll(20);
          const c = roll(100);
          say(`rolled: ${a}, ${b}, ${c}`);
        });
        command("two-pages", () => {
          op({ op: "emit_text", text: "Script page A", message_id: "w7.msg.10", page_wait: true });
          set("stage", 1);
          op({ op: "emit_text", text: "Script page B", message_id: "w7.msg.11", page_wait: true });
          set("stage", 2);
        });
        command("action-pages", () => {
          op({ op: "emit_text", text: "Page A", page_wait: true });
          action("parity-rules:bc", {});
          op({ op: "emit_text", text: "Page D", page_wait: true });
        });
        command("multi-sub", () => {
          action("parity-rules:broadcast", {});
        });
        on("parity-rules:multi", () => {
          op({ op: "emit_text", text: "Sub 2", page_wait: true });
        });
        """);
        return (campDir, rulesDir);
    }
}
