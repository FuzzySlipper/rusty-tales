using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Presentation;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Typed-answer prompts and branches (#11689):
/// - Free-text prompt event kind with case/whitespace normalization and zero hint leak
/// - Success/failure branching, retry path, and cancellation (allowed &amp; disallowed)
/// - Works from area cell event and from an NPC / scene (inline `answer` node and external `event`)
/// - Save/resume of a pending prompt
/// - Validation checks for malformed prompt definitions
/// </summary>
public sealed class TypedPromptTests
{
    [Fact]
    public void AreaCellPrompt_NormalizesCaseAndWhitespace_LeaksNoHints_AndBranchesOnMatch()
    {
        using TempModules scratch = new();
        string campDir = WritePromptCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        CampaignRunner runner = StartRunner(set);

        // Step east onto the riddle door cell (1,0)
        List<PlayFact> stepFacts = runner.Execute("east", DeterministicRandom.Shared);
        PromptFact prompt = Assert.Single(stepFacts.OfType<PromptFact>());
        Assert.Equal("The carved face whispers: Speak the founder's name.", prompt.Text);
        Assert.True(prompt.AllowCancel);
        Assert.DoesNotContain("aldric", prompt.Describe(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("king", prompt.Describe(), StringComparison.OrdinalIgnoreCase);
        Assert.True(runner.IsAwaitingInput());
        Assert.Equal("prompt-camp:riddle_door", runner.State.PendingPrompt?.QualifiedId);

        // Unrelated commands are refused while waiting
        RefusedFact refused = Assert.Single(runner.Execute("west", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("answer", refused.Reason, StringComparison.OrdinalIgnoreCase);

        // Matching answer with mixed case and extra internal whitespace (both unquoted and quoted normalize identically)
        List<PlayFact> answerFacts = runner.Execute("answer   \"  KING   Aldric  \" ", DeterministicRandom.Shared);
        AnsweredFact answered = Assert.Single(answerFacts.OfType<AnsweredFact>());
        Assert.True(answered.Matched);
        Assert.False(answered.Cancelled);
        Assert.Contains(answerFacts.OfType<TextFact>(), t => t.Text.Contains("heavy bolts draw back", StringComparison.Ordinal));
        Assert.Null(runner.State.PendingPrompt);
        Assert.False(runner.IsAwaitingInput());
        Assert.True(runner.State.Variables["door_solved"].Boolean);
    }

    [Fact]
    public void Prompt_WrongAnswer_RetryStaysOpen_AndNonRetryBranchesToFailure()
    {
        using TempModules scratch = new();
        string campDir = WritePromptCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        CampaignRunner runner = StartRunner(set);
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal("prompt-camp:riddle_door", runner.State.PendingPrompt?.QualifiedId);

        // Wrong answer on retry:true prompt runs on_failure (increments attempts) and keeps prompt open!
        List<PlayFact> wrong = runner.Execute("answer Gandalf", DeterministicRandom.Shared);
        AnsweredFact wrongAns = Assert.Single(wrong.OfType<AnsweredFact>());
        Assert.False(wrongAns.Matched);
        Assert.False(wrongAns.Cancelled);
        Assert.Contains(wrong.OfType<TextFact>(), t => t.Text.Contains("stone face remains silent", StringComparison.Ordinal));
        Assert.Equal(1, runner.State.Variables["wrong_guesses"].Number);
        Assert.Equal("prompt-camp:riddle_door", runner.State.PendingPrompt?.QualifiedId);
        Assert.True(runner.IsAwaitingInput());

        // Second attempt with unquoted multi-word answer succeeds
        List<PlayFact> right = runner.Execute("answer   king   ALDRIC", DeterministicRandom.Shared);
        Assert.Single(right.OfType<AnsweredFact>(), a => a.Matched);
        Assert.Null(runner.State.PendingPrompt);
        Assert.True(runner.State.Variables["door_solved"].Boolean);

        // Now test a non-retry prompt (one-shot failure branch) via cell (2,0)
        List<PlayFact> oneShotOpen = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Single(oneShotOpen.OfType<PromptFact>());
        List<PlayFact> oneShotWrong = runner.Execute("answer wrong", DeterministicRandom.Shared);
        Assert.Single(oneShotWrong.OfType<AnsweredFact>(), a => !a.Matched);
        Assert.Null(runner.State.PendingPrompt);
        Assert.Contains(oneShotWrong.OfType<TextFact>(), t => t.Text.Contains("alarm bell rings", StringComparison.Ordinal));
    }

    [Fact]
    public void Prompt_Cancellation_RespectsAllowCancel_AndRunsOnCancel()
    {
        using TempModules scratch = new();
        string campDir = WritePromptCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        CampaignRunner runner = StartRunner(set);
        runner.Execute("east", DeterministicRandom.Shared);

        // Cancel via `cancel`
        List<PlayFact> cancelFacts = runner.Execute("cancel", DeterministicRandom.Shared);
        AnsweredFact cancelled = Assert.Single(cancelFacts.OfType<AnsweredFact>());
        Assert.True(cancelled.Cancelled);
        Assert.False(cancelled.Matched);
        Assert.Null(runner.State.PendingPrompt);
        Assert.Contains(cancelFacts.OfType<TextFact>(), t => t.Text.Contains("step back from the carved face", StringComparison.Ordinal));
        Assert.True(runner.State.Variables["backed_out"].Boolean);

        // Trigger the non-cancellable prompt on (2,0)
        runner.Execute("east", DeterministicRandom.Shared);
        PromptFact? lockedPrompt = runner.Choices.CurrentPrompt();
        Assert.NotNull(lockedPrompt);
        Assert.False(lockedPrompt!.AllowCancel);

        // cancel, leave and bye are all refused when allow_cancel is false
        Assert.Single(runner.Execute("cancel", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Single(runner.Execute("leave", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Single(runner.Execute("bye", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.NotNull(runner.State.PendingPrompt);

        // Answering clears it
        List<PlayFact> solved = runner.Execute("answer open sesame", DeterministicRandom.Shared);
        Assert.Single(solved.OfType<AnsweredFact>(), a => a.Matched);
        Assert.Null(runner.State.PendingPrompt);
    }

    [Fact]
    public void NpcScene_InlineAnswerNode_WorksAndBranchesToLocalNodes()
    {
        using TempModules scratch = new();
        string campDir = WritePromptCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        CampaignRunner runner = StartRunner(set);
        // Talk to the adjacent sphinx NPC at (0,1)
        List<PlayFact> talkFacts = runner.Execute("talk sphinx", DeterministicRandom.Shared);
        PromptFact prompt = Assert.Single(talkFacts.OfType<PromptFact>());
        Assert.Contains("What walks on four legs at dawn", prompt.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("man", prompt.Describe(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("human", prompt.Describe(), StringComparison.OrdinalIgnoreCase);

        // Wrong answer triggers retry with failure_text
        List<PlayFact> wrong = runner.Execute("answer a dog", DeterministicRandom.Shared);
        Assert.Contains(wrong.OfType<TextFact>(), t => t.Text.Contains("Think again, traveler.", StringComparison.Ordinal));
        Assert.NotNull(runner.State.PendingPrompt);

        // Correct answer branches to local `solved` node in the scene
        List<PlayFact> right = runner.Execute("answer  Human ", DeterministicRandom.Shared);
        Assert.Single(right.OfType<AnsweredFact>(), a => a.Matched);
        Assert.Contains(right.OfType<TextFact>(), t => t.Text.Contains("You may pass, wise one.", StringComparison.Ordinal));
        Assert.True(runner.State.Variables["sphinx_solved"].Boolean);
        Assert.Null(runner.State.PendingPrompt);

        // Re-talking uses the scene's branch check since sphinx_solved is true
        List<PlayFact> again = runner.Execute("talk sphinx", DeterministicRandom.Shared);
        Assert.Contains(again.OfType<TextFact>(), t => t.Text.Contains("already answered my riddle", StringComparison.Ordinal));
        Assert.Null(runner.State.PendingPrompt);
    }

    [Fact]
    public void PendingPrompt_PersistsAcrossSaveAndReload()
    {
        using TempModules scratch = new();
        string campDir = WritePromptCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        CampaignRunner runner = StartRunner(set);
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal("prompt-camp:riddle_door", runner.State.PendingPrompt?.QualifiedId);

        string json = SaveFile.ToJson(runner.State, set);
        Assert.Contains("\"prompt\": \"prompt-camp:riddle_door\"", json, StringComparison.Ordinal);

        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes(json)), "save.json", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(loaded);
        Assert.Equal("prompt-camp:riddle_door", loaded!.PendingPrompt?.QualifiedId);

        CampaignRunner resumed = new(set.Rules!, loaded);
        Assert.True(resumed.IsAwaitingInput());

        // Still blocks movement until answered or cancelled
        Assert.Single(resumed.Execute("west", DeterministicRandom.Shared).OfType<RefusedFact>());

        // Answering after reload completes cleanly
        List<PlayFact> facts = resumed.Execute("answer aldric", DeterministicRandom.Shared);
        Assert.Single(facts.OfType<AnsweredFact>(), a => a.Matched);
        Assert.True(resumed.State.Variables["door_solved"].Boolean);
        Assert.Null(resumed.State.PendingPrompt);
    }

    [Fact]
    public void PromptValidation_RejectsEmptyAnswers_AndSchemaDocumentsPromptKind()
    {
        using TempModules scratch = new();
        string campDir = WritePromptCampaign(scratch, invalidEmptyAnswers: true);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.False(set.IsValid);
        Assert.Contains(set.Diagnostics, d => d.Rule == "event.prompt" && d.JsonPath is not null && d.JsonPath.Contains("answers", StringComparison.Ordinal));

        Assert.Equal("prompt", ChoicesDomain.Prompt.Name);
        Assert.Contains(ChoicesDomain.Prompt.Fields, f => f.Name == "answers");
        Assert.Contains(ChoicesDomain.Prompt.Fields, f => f.Name == "on_success");
        Assert.Contains(ChoicesDomain.Prompt.Fields, f => f.Name == "on_failure");
    }

    private static CampaignRunner StartRunner(ModuleSet set)
    {
        RuleSet rules = set.Rules!;
        Definition campaignDef = rules.OfType(DefinitionTypes.Campaign).Single();
        Definition heroClass = rules.OfType(DefinitionTypes.Class).Single();
        Definition creationDef = rules.OfType(DefinitionTypes.CharacterCreation).Single();
        Character hero = new()
        {
            Name = "Alden",
            Modules = [],
            Race = null,
            Creation = creationDef,
        };
        hero.Levels.Add(new LevelTaken(heroClass, 20, []));
        hero.Attributes["str"] = 12;

        CampaignState state = CampaignRunner.NewState(rules, campaignDef, [hero], seed: 42);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static string WritePromptCampaign(TempModules scratch, bool invalidEmptyAnswers = false)
    {
        scratch.Module("prompt-rules", "ruleset");
        scratch.Write("prompt-rules/rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "Hit Points", "min": 0, "max": "20" },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "explorer", "name": "Explorer", "levels": [{ "xp": 0 }] }
            ]
            """);

        string answersJson = invalidEmptyAnswers ? "[]" : """["aldric", "king aldric"]""";

        string artDir = scratch.Module("prompt-art", "assets");
        byte[] rgba = new byte[16 * 16 * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = 160;
            rgba[i + 1] = 140;
            rgba[i + 2] = 100;
            rgba[i + 3] = 255;
        }

        File.WriteAllBytes(Path.Combine(artDir, "sphinx.png"), EnvironmentalFx.EncodeRgbaPng(16, 16, rgba));
        scratch.Write("prompt-art/assets.json", """
            [
              {
                "type": "asset",
                "id": "sphinx_fig",
                "media": "sheet",
                "file": "sphinx.png",
                "frame_size": [16, 16],
                "frame_count": 1,
                "faces": "right",
                "height": 1.0
              }
            ]
            """);

        string campDir = scratch.Module("prompt-camp", "campaign", requires: """{ "id": "prompt-rules", "version": "^0.1.0" }, { "id": "prompt-art", "version": "^0.1.0" }""");
        scratch.Write("prompt-camp/campaign.json", $$"""
            [
              { "type": "variable", "id": "door_solved", "value_type": "boolean", "initial": false },
              { "type": "variable", "id": "wrong_guesses", "value_type": "number", "initial": 0 },
              { "type": "variable", "id": "backed_out", "value_type": "boolean", "initial": false },
              { "type": "variable", "id": "sphinx_solved", "value_type": "boolean", "initial": false },

              {
                "type": "event", "id": "riddle_door", "kind": "prompt",
                "text": "The carved face whispers: Speak the founder's name.",
                "answers": {{answersJson}},
                "retry": true,
                "failure_text": "The stone face remains silent.",
                "on_failure": "count_wrong",
                "on_success": "door_opens",
                "allow_cancel": true,
                "cancel_text": "You step back from the carved face.",
                "on_cancel": "mark_cancel"
              },
              { "type": "event", "id": "count_wrong", "kind": "set", "variable": "wrong_guesses", "value": "campaign.var.wrong_guesses + 1" },
              { "type": "event", "id": "mark_cancel", "kind": "set", "variable": "backed_out", "value": "true" },
              { "type": "event", "id": "door_opens", "kind": "set", "variable": "door_solved", "value": "true", "next": "door_opens_text" },
              { "type": "event", "id": "door_opens_text", "kind": "text", "text": "The heavy bolts draw back." },

              {
                "type": "event", "id": "vault_lock", "kind": "prompt",
                "text": "Speak the seal phrase to silence the ward.",
                "answers": ["open sesame"],
                "retry": false,
                "allow_cancel": false,
                "on_success": "vault_ok",
                "on_failure": "vault_alarm"
              },
              { "type": "event", "id": "vault_ok", "kind": "text", "text": "The ward fades." },
              { "type": "event", "id": "vault_alarm", "kind": "text", "text": "An alarm bell rings through the hall!" },

              {
                "type": "scene", "id": "sphinx_scene", "speaker": "Sphinx", "start": "greet",
                "nodes": {
                  "greet": {
                    "branch": [{ "when": "campaign.var.sphinx_solved", "goto": "already" }],
                    "say": "What walks on four legs at dawn, two at noon, and three at dusk?",
                    "answer": {
                      "answers": ["man", "human", "a human"],
                      "retry": true,
                      "failure_text": "Think again, traveler.",
                      "on_success": "solved",
                      "on_cancel": "farewell"
                    }
                  },
                  "solved": {
                    "set": { "sphinx_solved": "true" },
                    "say": "You may pass, wise one."
                  },
                  "farewell": {
                    "say": "Return when you know the answer."
                  },
                  "already": {
                    "say": "You have already answered my riddle."
                  }
                }
              },

              {
                "type": "area", "id": "hall", "name": "Hall of Riddles",
                "map": [
                  "+--+--+--+--+",
                  "|           |",
                  "+  +--+--+--+",
                  "|           |",
                  "+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "cells": [
                  { "at": [1, 0], "event": "riddle_door" },
                  { "at": [2, 0], "event": "vault_lock" }
                ],
                "characters": [
                  { "id": "sphinx", "name": "Stone Sphinx", "position": { "at": [0, 1] }, "look": { "sprite": "prompt-art:sphinx_fig" }, "services": { "talk": "sphinx_scene" } }
                ]
              },
              {
                "type": "campaign", "id": "main", "name": "Prompt Test",
                "party": { "min": 1, "max": 4 },
                "start": { "area": "hall", "entry": "start" }
              }
            ]
            """);
        return campDir;
    }
}
