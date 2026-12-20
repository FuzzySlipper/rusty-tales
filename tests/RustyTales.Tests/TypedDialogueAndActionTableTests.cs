using System.Text;
using System.Text.Json.Nodes;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

public sealed class TypedDialogueAndActionTableTests
{
    private static readonly byte[] OneByOneRgbaPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [Fact]
    public void TypedDialogue_AliasesPronounsLoopingStateMachine_SceneTransition_SaveLoad_AndPlayTranscript()
    {
        using TempModules scratch = new();
        string artDir = Path.Combine(scratch.Root, "td-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            { "format": 1, "id": "td-art", "kind": "assets", "version": "1.0.0", "title": "TD Art", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllBytes(Path.Combine(artDir, "npc.png"), OneByOneRgbaPng);
        File.WriteAllText(Path.Combine(artDir, "assets.json"), """
            [
              { "type": "asset", "id": "npc_fig", "media": "sheet", "file": "npc.png", "frame_size": [1, 1], "faces": "right", "height": 0.9 }
            ]
            """);

        string rulesDir = Path.Combine(scratch.Root, "td-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "td-rules", "kind": "ruleset", "version": "1.0.0", "title": "TD Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [ { "xp": 0, "hp": "20" } ] },
              { "type": "check", "id": "str_test", "name": "Strength Test", "roll": "1d20 + self.str", "target": "10", "succeeds": "at-least" },
              { "type": "item", "id": "token", "name": "Guild Token", "kind": "treasure", "cost": 10, "currency": "gp", "weight": 1 },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "fighter": { "gp": "50" } } }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "td-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "td-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "TD Camp",
              "provenance": "Test fixture",
              "requires": [ { "id": "td-rules", "version": ">=1.0.0" }, { "id": "td-art", "version": ">=1.0.0" } ],
              "scripts": { "files": ["scripts/talk.ts"], "state": { "turns_seen": 0 } }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              {
                "type": "scene",
                "id": "broker_scene",
                "speaker": "Vex",
                "start": "talk_root",
                "nodes": {
                  "talk_root": {
                    "say": "Vex: Speak thy query, traveler.",
                    "ask": {
                      "scripted": true,
                      "suggested": ["relic", "services"],
                      "keywords": {
                        "services": { "goto": "service_menu" },
                        "riddle": { "goto": "riddle_prompt" },
                        "trial": { "goto": "strength_check" }
                      }
                    }
                  },
                  "service_menu": {
                    "say": "Vex: Choose a service.",
                    "choices": [
                      { "label": "Return to conversation", "goto": "talk_followup" },
                      { "label": "End meeting", "say": "Vex nods farewell." }
                    ]
                  },
                  "riddle_prompt": {
                    "say": "Vex: Whisper the passphrase.",
                    "answer": {
                      "answers": ["astral"],
                      "on_success": "talk_followup",
                      "on_failure": "talk_followup"
                    }
                  },
                  "strength_check": {
                    "say": "Vex: Prove thy might.",
                    "check": {
                      "check": "td-rules:str_test",
                      "member": "choose",
                      "prompt": "Who steps forward to prove their strength?",
                      "on_success": "talk_followup",
                      "on_failure": "talk_followup"
                    }
                  },
                  "talk_followup": {
                    "say": "Vex: Anything else on thy mind?",
                    "ask": {
                      "scripted": true,
                      "suggested": ["summary"]
                    }
                  }
                }
              },
              {
                "type": "event",
                "id": "toll_pay",
                "kind": "pay",
                "member": "choose",
                "currency": "td-rules:gp",
                "amount": "5",
                "prompt": "Who pays the 5 gp broker fee?",
                "text": "Vex asks for a 5 gp broker fee.",
                "on_success": "broker_scene__talk_followup",
                "on_failure": "broker_scene__talk_followup"
              },
              {
                "type": "area",
                "id": "square",
                "name": "Market Square",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "npc",
                "id": "aria",
                "character": {
                  "id": "aria",
                  "name": "Aria",
                  "race": "td-rules:human",
                  "creation": "td-rules:standard",
                  "levels": [ { "class": "td-rules:fighter", "gain": 20 } ],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gp": 50 },
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "npc",
                "id": "bran",
                "character": {
                  "id": "bran",
                  "name": "Bran",
                  "race": "td-rules:human",
                  "creation": "td-rules:standard",
                  "levels": [ { "class": "td-rules:fighter", "gain": 20 } ],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gp": 50 },
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "TD",
                "start": { "area": "square", "entry": "start" },
                "inventory": { "shared": false, "spaces": 12 },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["aria", "bran"],
                "roaming_parties": [
                  {
                    "id": "vex_broker",
                    "name": "Vex",
                    "sprite": "td-art:npc_fig",
                    "faction": "brokers",
                    "attitude": 1,
                    "hostile": false,
                    "event": "broker_scene",
                    "route": [ { "area": "square", "at": [1, 0], "wait": 99 } ]
                  }
                ]
              }
            ]
            """);

        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "talk.ts"), """
            project("dlg", () => {
                const s = dialogue_session();
                if (!s) {
                    return "dlg=null";
                }
                return `dlg=open:${s.open}|spk:${s.speaker_id}|fac:${s.speaker_faction}|att:${s.attitude}|turn:${s.turn}|it:${String(s.data["pronoun_it"] ?? "")}|known:${String(s.persistent["asked_relic"] ?? false)}`;
            });

            hook("dialogue.input", (q, state) => {
                set("turns_seen", Number(state.turns_seen) + 1);
                const sess = JSON.parse(q.session_json) as { data: Record<string, string | number | boolean> };
                const input = q.normalized_input;

                // Resolve aliases ("artifact" -> "relic") and pronouns ("it" / "tell me about it" -> last mentioned subject).
                let canonical = input;
                if (input === "artifact" || input.indexOf("relic") >= 0) {
                    canonical = "relic";
                } else if (input === "it" || input === "about it" || input === "tell me about it") {
                    canonical = String(sess.data["pronoun_it"] ?? "");
                }

                if (canonical === "relic") {
                    const already = String(sess.data["last_topic"] ?? "") === "relic";
                    return JSON.stringify({
                        lines: already
                            ? ["Vex: As I said, the Astral Key lies beneath the vault.", "Vex: Bring a Guild Token to bargain for the map."]
                            : ["Vex: Ah, the Astral Key! A rare artifact indeed.", "Vex: Ask about 'it' again if thou needest reminders."],
                        prompt: "Vex watches closely. Ask another question:",
                        topics: ["it", "services"],
                        attitude_delta: already ? 0 : 1,
                        session: { last_topic: "relic", pronoun_it: "relic", stage: already ? "reminded" : "introduced" },
                        persistent: { asked_relic: true },
                    });
                }

                if (input === "services") {
                    return JSON.stringify({
                        text: "Vex opens his ledger.",
                        session: { visited_menu: true },
                        next: "td-camp:broker_scene__service_menu",
                    });
                }

                if (input === "riddle") {
                    return JSON.stringify({
                        text: "Vex leans in.",
                        next: "td-camp:broker_scene__riddle_prompt",
                    });
                }

                if (input === "trial") {
                    return JSON.stringify({
                        text: "Vex tests the party.",
                        next: "td-camp:broker_scene__strength_check",
                    });
                }

                if (input === "toll") {
                    return JSON.stringify({
                        text: "Vex holds out a palm.",
                        next: "td-camp:toll_pay",
                    });
                }

                if (input === "cleartopics") {
                    return JSON.stringify({
                        text: "Vex hides all hints.",
                        topics: [],
                    });
                }

                if (input === "summary") {
                    return JSON.stringify({
                        text: `Vex: Still thinking of ${String(sess.data["pronoun_it"] ?? "nothing")} (visited_menu=${String(sess.data["visited_menu"] ?? false)}, fac=${q.speaker_faction}, turn=${q.turn}).`,
                    });
                }

                return JSON.stringify({
                    text: `Vex shrugs at '${q.raw_input}'.`,
                });
            });
            """);

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        // Verify generated typings and `tales schema` expose new dialogue & action_table surfaces:
        string dts = File.ReadAllText(Path.Combine(campDir, "scripts", "out", "tales.d.ts"));
        Assert.Contains("\"dialogue.input\"", dts, StringComparison.Ordinal);
        Assert.Contains("\"action_table.opcode\"", dts, StringComparison.Ordinal);
        Assert.Contains("dialogue_session(", dts, StringComparison.Ordinal);
        Assert.Contains("set_dialogue_state", dts, StringComparison.Ordinal);
        Assert.Contains("run_action_table", dts, StringComparison.Ordinal);
        Assert.Contains("\"action_table\":", dts, StringComparison.Ordinal);

        using (StringWriter schemaSw = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "action_table", "--json"], schemaSw, scratch.Root, TalesDomains.Default));
            Assert.Contains("action_table", schemaSw.ToString(), StringComparison.Ordinal);
        }

        // 1. Run headless API flow: bare typed input + alias + pronoun + scene transition (ask -> menu -> ask) + mid-dialogue save/load!
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        runner.Execute("talk vex", DeterministicRandom.Shared);
        Assert.NotNull(state.PendingAsk);

        // Bare typed alias ("artifact") without `ask ` prefix -> multi-line response, updates prompt/topics/session/persistent/attitude!
        List<PlayFact> turn1 = runner.Execute("artifact", DeterministicRandom.Shared);
        Assert.Contains(turn1.OfType<TextFact>(), t => t.Text.Contains("Astral Key! A rare artifact", StringComparison.Ordinal));
        Assert.Contains(turn1.OfType<TextFact>(), t => t.Text.Contains("Ask about 'it'", StringComparison.Ordinal));
        Assert.Equal("Vex watches closely. Ask another question:", runner.Asking.AskPrompt()!.Text);
        Assert.Equal(["it", "services"], runner.Asking.AskPrompt()!.Topics);

        // R12008-6: `topics` command reports the exact effective topic override (not stale static suggestions):
        List<PlayFact> topicsNow = runner.Execute("topics", DeterministicRandom.Shared);
        Assert.Contains(topicsNow.OfType<TextFact>(), t => t.Text == "Topics: it, services.");

        // R12008-1: browser form (`ask <text>`), `tell <text>`, and bare CLI all deliver identical unparsed quotes & spacing:
        List<PlayFact> rawViaAsk = runner.Execute("ask show \"the key\"  now", DeterministicRandom.Shared);
        List<PlayFact> rawViaTell = runner.Execute("tell show \"the key\"  now", DeterministicRandom.Shared);
        List<PlayFact> rawViaBare = runner.Execute("show \"the key\"  now", DeterministicRandom.Shared);
        Assert.Contains(rawViaAsk.OfType<TextFact>(), t => t.Text == "Vex shrugs at 'show \"the key\"  now'.");
        Assert.Contains(rawViaTell.OfType<TextFact>(), t => t.Text == "Vex shrugs at 'show \"the key\"  now'.");
        Assert.Contains(rawViaBare.OfType<TextFact>(), t => t.Text == "Vex shrugs at 'show \"the key\"  now'.");

        // R12008-6: explicitly empty topics override (`topics: []`) is respected by both AskPrompt and `topics`:
        runner.Execute("cleartopics", DeterministicRandom.Shared);
        Assert.Empty(runner.Asking.AskPrompt()!.Topics);
        List<PlayFact> emptyTopics = runner.Execute("topics", DeterministicRandom.Shared);
        Assert.Contains(emptyTopics.OfType<TextFact>(), t => t.Text == "No suggested topics available right now.");

        // Save mid-dialogue and reload into a fresh runner -> session pronoun, turn, speaker identity, and persistent data round-trip!
        string savedMidAsk = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> loadProblems = [];
        CampaignState loadedState = SaveFile.Read(Encoding.UTF8.GetBytes(savedMidAsk), "mid_ask.json", set, loadProblems)!;
        Assert.Empty(loadProblems);
        CampaignRunner reloaded = new(rules, loadedState);

        string diagAfterLoad = string.Join(" ", reloaded.Execute("view td-camp:dlg", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("open:true|spk:vex_broker|fac:brokers|att:2|turn:5|it:relic|known:true", diagAfterLoad, StringComparison.Ordinal);

        // Pronoun input ("about it") on reloaded runner resolves via saved session.data.pronoun_it!
        List<PlayFact> turn2 = reloaded.Execute("about it", DeterministicRandom.Shared);
        Assert.Contains(turn2.OfType<TextFact>(), t => t.Text.Contains("As I said, the Astral Key lies beneath the vault", StringComparison.Ordinal));

        // Transition from ask -> structured menu -> save/load mid-menu -> choose option back into second ask node!
        reloaded.Execute("ask services", DeterministicRandom.Shared);
        Assert.NotNull(loadedState.PendingMenu);
        Assert.Null(loadedState.PendingAsk);

        string savedMidMenu = SaveFile.ToJson(loadedState, set);
        List<ModuleDiagnostic> menuProblems = [];
        CampaignState loadedMenuState = SaveFile.Read(Encoding.UTF8.GetBytes(savedMidMenu), "mid_menu.json", set, menuProblems)!;
        Assert.Empty(menuProblems);
        CampaignRunner menuRunner = new(rules, loadedMenuState);

        menuRunner.Execute("choose 1", DeterministicRandom.Shared);
        Assert.NotNull(loadedMenuState.PendingAsk);

        // Verify session state AND speaker identity survived ask -> menu -> save/load -> ask!
        List<PlayFact> statusReply = menuRunner.Execute("summary", DeterministicRandom.Shared);
        Assert.Contains(statusReply.OfType<TextFact>(), t => t.Text.Contains("Still thinking of relic (visited_menu=true, fac=brokers, turn=8)", StringComparison.Ordinal));

        // R12008-5: ask -> answer prompt -> save/load -> answer -> ask preserves DialogueSession!
        menuRunner.Execute("riddle", DeterministicRandom.Shared);
        Assert.NotNull(loadedMenuState.PendingPrompt);
        Assert.Null(loadedMenuState.PendingAsk);
        string savedMidPrompt = SaveFile.ToJson(loadedMenuState, set);
        List<ModuleDiagnostic> promptProblems = [];
        CampaignState loadedPromptState = SaveFile.Read(Encoding.UTF8.GetBytes(savedMidPrompt), "mid_prompt.json", set, promptProblems)!;
        Assert.Empty(promptProblems);
        CampaignRunner promptRunner = new(rules, loadedPromptState);
        promptRunner.Execute("answer astral", DeterministicRandom.Shared);
        Assert.NotNull(loadedPromptState.PendingAsk);
        List<PlayFact> afterPrompt = promptRunner.Execute("summary", DeterministicRandom.Shared);
        Assert.Contains(afterPrompt.OfType<TextFact>(), t => t.Text.Contains("Still thinking of relic (visited_menu=true, fac=brokers, turn=10)", StringComparison.Ordinal));

        // R12008-5: ask -> member check choice -> save/load -> choose 1 -> ask preserves DialogueSession!
        promptRunner.Execute("trial", DeterministicRandom.Shared);
        Assert.NotNull(loadedPromptState.PendingCheck);
        Assert.Null(loadedPromptState.PendingAsk);
        string savedMidCheck = SaveFile.ToJson(loadedPromptState, set);
        List<ModuleDiagnostic> checkProblems = [];
        CampaignState loadedCheckState = SaveFile.Read(Encoding.UTF8.GetBytes(savedMidCheck), "mid_check.json", set, checkProblems)!;
        Assert.Empty(checkProblems);
        CampaignRunner checkRunner = new(rules, loadedCheckState);
        checkRunner.Execute("choose 1", DeterministicRandom.Shared);
        Assert.NotNull(loadedCheckState.PendingAsk);
        List<PlayFact> afterCheck = checkRunner.Execute("summary", DeterministicRandom.Shared);
        Assert.Contains(afterCheck.OfType<TextFact>(), t => t.Text.Contains("Still thinking of relic (visited_menu=true, fac=brokers, turn=12)", StringComparison.Ordinal));

        // R12008-5: ask -> member pay choice -> save/load -> choose 1 -> ask preserves DialogueSession!
        checkRunner.Execute("toll", DeterministicRandom.Shared);
        Assert.NotNull(loadedCheckState.PendingPay);
        Assert.Null(loadedCheckState.PendingAsk);
        string savedMidPay = SaveFile.ToJson(loadedCheckState, set);
        List<ModuleDiagnostic> payProblems = [];
        CampaignState loadedPayState = SaveFile.Read(Encoding.UTF8.GetBytes(savedMidPay), "mid_pay.json", set, payProblems)!;
        Assert.Empty(payProblems);
        CampaignRunner payRunner = new(rules, loadedPayState);
        payRunner.Execute("choose 1", DeterministicRandom.Shared);
        Assert.NotNull(loadedPayState.PendingAsk);
        List<PlayFact> afterPay = payRunner.Execute("summary", DeterministicRandom.Shared);
        Assert.Contains(afterPay.OfType<TextFact>(), t => t.Text.Contains("Still thinking of relic (visited_menu=true, fac=brokers, turn=14)", StringComparison.Ordinal));

        // Leave conversation -> session clears while persistent speaker data remains!
        payRunner.Execute("bye", DeterministicRandom.Shared);
        Assert.Null(loadedPayState.PendingAsk);
        string afterBye = string.Join(" ", payRunner.Execute("view td-camp:dlg", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("dlg=null", afterBye, StringComparison.Ordinal);
        Assert.True(loadedPayState.Ask.Speakers["vex_broker"].Data["asked_relic"].Boolean);

        // 2. Verify full deterministic `tales play` CLI transcript end-to-end!
        string scriptPath = Path.Combine(scratch.Root, "play.txt");
        File.WriteAllText(scriptPath, "talk vex\nartifact\nabout it\nask services\nchoose 1\nsummary\nbye\n");
        using StringWriter playOut = new();
        int playCode = TalesCli.Run(["play", "--campaign", campDir, "--seed", "42", "--script", scriptPath], playOut, scratch.Root, TalesDomains.Default);
        Assert.True(playCode == TalesCli.Ok, playOut.ToString());
        string transcript = playOut.ToString();
        Assert.Contains("Astral Key! A rare artifact", transcript, StringComparison.Ordinal);
        Assert.Contains("As I said, the Astral Key lies beneath the vault", transcript, StringComparison.Ordinal);
        Assert.Contains("Still thinking of relic (visited_menu=true, fac=brokers, turn=4)", transcript, StringComparison.Ordinal);
    }

    [Fact]
    public void ActionTable_Jumps_NestedCallReturn_RandomGate_AndStateMutations_AreDeterministic()
    {
        using TempModules scratch = new();
        scratch.Manifest("at-art", """
            { "format": 1, "id": "at-art", "kind": "assets", "version": "1.0.0", "title": "AT Art", "requires": [], "provenance": "Test fixture" }
            """);

        string rulesDir = Path.Combine(scratch.Root, "at-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "at-rules", "kind": "ruleset", "version": "1.0.0", "title": "AT Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [ { "xp": 0, "hp": "20" } ] },
              { "type": "item", "id": "medal", "name": "Honor Medal", "kind": "treasure", "cost": 25, "currency": "gp", "weight": 1 },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "fighter": { "gp": "10" } } }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "at-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "at-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "AT Camp",
              "provenance": "Test fixture",
              "requires": [ { "id": "at-rules", "version": ">=1.0.0" }, { "id": "at-art", "version": ">=1.0.0" } ],
              "scripts": { "files": ["scripts/table.ts"], "state": { "trace": "" } }
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "quest_done", "value_type": "boolean", "initial": "false" },
              {
                "type": "action_table",
                "id": "npc_records",
                "name": "NPC Record Table",
                "entries": [
                  { "id": "entry", "opcode": 10, "args": ["start"], "call": { "subtable": "reward_sub" } },
                  { "id": "gate_zero", "opcode": 10, "args": ["never_runs"], "chance": 0, "else_next": "rand_gate" },
                  { "id": "skipped", "opcode": 10, "args": ["should_skip"] },
                  { "id": "rand_gate", "opcode": 10, "args": ["lucky"], "chance": 50, "else_next": "unlucky_branch", "next": "finish" },
                  { "id": "unlucky_branch", "opcode": 10, "args": ["unlucky"], "next": "finish" },
                  { "id": "finish", "opcode": 40, "args": ["done"], "stop": true }
                ],
                "tables": {
                  "reward_sub": [
                    { "opcode": 20, "args": ["quest_done", true] },
                    { "opcode": 21, "args": ["quest_bits", 3, true] },
                    { "opcode": 30, "args": ["at-rules:medal", 40] },
                    { "opcode": 35, "args": ["dynamic_sub"] },
                    { "opcode": 10, "args": ["after_dynamic"], "return": true }
                  ],
                  "dynamic_sub": [
                    { "id": "dyn_start", "opcode": 10, "args": ["in_dynamic"], "return": true }
                  ],
                  "open_menu_sub": [
                    { "id": "open_menu", "opcode": 50, "args": ["at-camp:table_menu"] }
                  ],
                  "reopen_same_ask_sub": [
                    { "id": "reopen", "opcode": 50, "args": ["at-camp:scripted_chat"] },
                    { "id": "after_reopen", "opcode": 10, "args": ["SHOULD_NOT_RUN_AFTER_REOPEN"] }
                  ]
                }
              },
              {
                "type": "event",
                "id": "table_menu",
                "kind": "menu",
                "text": "Oracle Menu",
                "options": [
                  { "label": "Back to oracle", "next": "scripted_chat" },
                  { "label": "Leave" }
                ]
              },
              {
                "type": "event",
                "id": "run_records",
                "kind": "action_table",
                "table": "npc_records",
                "start_label": "entry",
                "state": { "temp_tag": "ephemeral" }
              },
              {
                "type": "event",
                "id": "scripted_chat",
                "kind": "ask",
                "speaker": "Oracle",
                "text": "Speak a command.",
                "scripted": true
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "npc",
                "id": "aria",
                "character": {
                  "id": "aria",
                  "name": "Aria",
                  "race": "at-rules:human",
                  "creation": "at-rules:standard",
                  "levels": [ { "class": "at-rules:fighter", "gain": 20 } ],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gp": 10 },
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "AT",
                "start": { "area": "hall", "entry": "start" },
                "inventory": { "shared": false, "spaces": 12 },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["aria"]
              }
            ]
            """);

        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "table.ts"), """
            command("run-evt", () => { op({ op: "run_event", event: "at-camp:run_records" }); });
            command("open-chat", () => { op({ op: "run_event", event: "at-camp:scripted_chat" }); });
            project("trace", (state) => `trace=${state.trace}`);

            hook("dialogue.input", (q) => {
                if (q.normalized_input === "invoke") {
                    op({ op: "run_action_table", table: "at-camp:npc_records", start_label: "entry", state_json: JSON.stringify({ temp_tag: "from_chat" }) });
                    return JSON.stringify({ text: "Table executed inside conversation." });
                }
                if (q.normalized_input === "invoke-menu") {
                    op({ op: "run_action_table", table: "at-camp:npc_records", subtable: "open_menu_sub", start_label: "open_menu" });
                    return JSON.stringify({ session: { opened_from_table: true } });
                }
                if (q.normalized_input === "invoke-reopen-ask") {
                    op({ op: "run_action_table", table: "at-camp:npc_records", subtable: "reopen_same_ask_sub", start_label: "reopen" });
                    return JSON.stringify({ text: "Reopened same ask." });
                }
                if (q.normalized_input === "check-session") {
                    const sess = JSON.parse(q.session_json) as { data: Record<string, string | number | boolean> };
                    return JSON.stringify({ text: `SESSION:${String(sess.data["opened_from_table"] ?? false)}:turn=${q.turn}` });
                }
                return null;
            });

            hook("action_table.opcode", (q, state) => {
                const args = JSON.parse(q.args_json) as (string | number | boolean)[];
                const rt = JSON.parse(q.state_json) as Record<string, string | number | boolean>;
                const append = (tok: string) => {
                    const prev = String(state.trace);
                    set("trace", prev.length > 0 ? `${prev}>${tok}` : tok);
                };

                if (q.opcode_number === 10) {
                    const msg = String(args[0] ?? "");
                    append(`${msg}@d${q.depth}`);
                    return JSON.stringify({ text: `MSG:${msg}` });
                }

                if (q.opcode_number === 20) {
                    op({ op: "set_variable", variable: "at-camp:quest_done", value: args[1] === true });
                    append("flag");
                    return JSON.stringify({ state: { ran_flag: true } });
                }

                if (q.opcode_number === 21) {
                    op({ op: "bit_set", scope: "campaign", bitset: String(args[0]), index: Number(args[1]), value: args[2] === true });
                    append("bit");
                    return JSON.stringify({});
                }

                if (q.opcode_number === 30) {
                    op({ op: "apply", do: { op: "give_item", item: String(args[0]) as Ids["item"] } });
                    op({ op: "apply", do: { op: "give_currency", currency: "at-rules:gp", amount: String(args[1]) } });
                    append("loot");
                    return JSON.stringify({});
                }

                if (q.opcode_number === 35) {
                    append("dyn_call");
                    return JSON.stringify({
                        call_subtable: String(args[0]),
                        call_label: "dyn_start",
                        state: { redirected: true },
                    });
                }

                if (q.opcode_number === 40) {
                    append(`finish:${String(rt["temp_tag"] ?? "")}:${String(rt["redirected"] ?? false)}`);
                    return JSON.stringify({ text: "Finished table." });
                }

                if (q.opcode_number === 50) {
                    return JSON.stringify({ event: String(args[0] ?? "") });
                }

                return null;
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

        // Run twice with identical seed to prove deterministic ordering & random gate behavior:
        string RunOnce(ulong seed, out CampaignState outState)
        {
            outState = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: seed);
            CampaignRunner r = new(rules, outState);
            r.Begin(DeterministicRandom.Shared);
            List<PlayFact> facts = r.Execute("run-evt", DeterministicRandom.Shared);
            Assert.DoesNotContain(facts, f => f is RefusedFact);
            return string.Join(" ", r.Execute("view at-camp:trace", DeterministicRandom.Shared).Select(f => f.Describe()));
        }

        // R12008-7: prove the 50% `chance` random gate actually draws deterministically and covers BOTH outcomes:
        ulong? luckySeed = null;
        ulong? unluckySeed = null;
        for (ulong s = 1; s <= 100 && (luckySeed is null || unluckySeed is null); s++)
        {
            string probe = RunOnce(s, out _);
            if (luckySeed is null && probe.Contains(">lucky@d0>", StringComparison.Ordinal))
            {
                luckySeed = s;
            }
            else if (unluckySeed is null && probe.Contains(">unlucky@d0>", StringComparison.Ordinal))
            {
                unluckySeed = s;
            }
        }

        Assert.NotNull(luckySeed);
        Assert.NotNull(unluckySeed);

        string luckyTrace1 = RunOnce(luckySeed!.Value, out CampaignState state1);
        string luckyTrace2 = RunOnce(luckySeed.Value, out _);
        Assert.Equal(luckyTrace1, luckyTrace2);
        Assert.Contains("start@d0>flag>bit>loot>dyn_call>in_dynamic@d2>after_dynamic@d1>lucky@d0>finish:ephemeral:true", luckyTrace1, StringComparison.Ordinal);
        Assert.DoesNotContain(">unlucky@d0>", luckyTrace1, StringComparison.Ordinal);
        Assert.DoesNotContain("never_runs", luckyTrace1, StringComparison.Ordinal);
        Assert.DoesNotContain("should_skip", luckyTrace1, StringComparison.Ordinal);

        string unluckyTrace1 = RunOnce(unluckySeed!.Value, out _);
        string unluckyTrace2 = RunOnce(unluckySeed.Value, out _);
        Assert.Equal(unluckyTrace1, unluckyTrace2);
        Assert.Contains("start@d0>flag>bit>loot>dyn_call>in_dynamic@d2>after_dynamic@d1>unlucky@d0>finish:ephemeral:true", unluckyTrace1, StringComparison.Ordinal);
        Assert.DoesNotContain(">lucky@d0>", unluckyTrace1, StringComparison.Ordinal);

        // Verify persisted mutations (flag, KeyedState bitset bit 3, Honor Medal item, +40 gp = 50 gp):
        Assert.True(state1.Variables["quest_done"].Boolean);
        Assert.True(KeyedState.TestBit(rules, state1, "campaign", "quest_bits", 3, null, state1.Area));
        Assert.Contains(state1.Party[0].Pack.Copies, c => c.Item.Id == "medal");
        Assert.Equal(50m, state1.Party[0].Balances["gp"]);

        // Verify runtime-only state keys ("temp_tag", "redirected") did NOT leak into saves:
        string saved = SaveFile.ToJson(state1, set);
        Assert.DoesNotContain("temp_tag", saved, StringComparison.Ordinal);
        Assert.DoesNotContain("redirected", saved, StringComparison.Ordinal);

        // Verify calling `run_action_table` from inside an open `dialogue.input` runs all frames without prematurely halting on PendingAsk!
        CampaignState chatState = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 123);
        CampaignRunner chatRunner = new(rules, chatState);
        chatRunner.Begin(DeterministicRandom.Shared);
        chatRunner.Execute("open-chat", DeterministicRandom.Shared);
        List<PlayFact> chatFacts = chatRunner.Execute("invoke", DeterministicRandom.Shared);
        Assert.Contains(chatFacts.OfType<TextFact>(), t => t.Text.Contains("Table executed inside conversation.", StringComparison.Ordinal));
        string chatTrace = string.Join(" ", chatRunner.Execute("view at-camp:trace", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("finish:from_chat:true", chatTrace, StringComparison.Ordinal);
        Assert.NotNull(chatState.PendingAsk);

        // R12008-2: opcode opening a menu event during typed dialogue detaches PendingAsk cleanly,
        // produces a valid loadable save at the menu, and resumes the dialogue session on return!
        chatRunner.Execute("invoke-menu", DeterministicRandom.Shared);
        Assert.Null(chatState.PendingAsk);
        Assert.NotNull(chatState.PendingMenu);
        string savedAtMenu = SaveFile.ToJson(chatState, set);
        List<ModuleDiagnostic> menuLoadProblems = [];
        CampaignState reloadedAtMenu = SaveFile.Read(Encoding.UTF8.GetBytes(savedAtMenu), "table_menu.json", set, menuLoadProblems)!;
        Assert.Empty(menuLoadProblems);
        Assert.Null(reloadedAtMenu.PendingAsk);
        Assert.NotNull(reloadedAtMenu.PendingMenu);
        CampaignRunner resumedRunner = new(rules, reloadedAtMenu);
        resumedRunner.Execute("choose 1", DeterministicRandom.Shared);
        Assert.NotNull(reloadedAtMenu.PendingAsk);
        List<PlayFact> sessionCheck = resumedRunner.Execute("check-session", DeterministicRandom.Shared);
        Assert.Contains(sessionCheck.OfType<TextFact>(), t => t.Text == "SESSION:true:turn=3");

        // R12008-10: opcode event reopening the EXACT SAME ask Definition pauses the action table
        // instead of treating the reopened wait as restoration and executing later records!
        List<PlayFact> reopenFacts = resumedRunner.Execute("invoke-reopen-ask", DeterministicRandom.Shared);
        Assert.NotNull(reloadedAtMenu.PendingAsk);
        Assert.DoesNotContain(reopenFacts.OfType<TextFact>(), t => t.Text.Contains("SHOULD_NOT_RUN_AFTER_REOPEN", StringComparison.Ordinal));
    }

    [Fact]
    public void ActionTable_Validation_InvalidRuntimeJump_AndEventCycleBounds_AreEnforced()
    {
        using TempModules scratch = new();
        scratch.Manifest("guard-art", """
            { "format": 1, "id": "guard-art", "kind": "assets", "version": "1.0.0", "title": "Guard Art", "requires": [], "provenance": "Test fixture" }
            """);
        string rulesDir = Path.Combine(scratch.Root, "guard-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "guard-rules", "kind": "ruleset", "version": "1.0.0", "title": "Guard Rules", "requires": [], "provenance": "Test fixture" }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "core.json"), """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "economy", "id": "std", "sell_fraction": 0.5 },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "advancement", "id": "adv", "name": "Standard", "experience": "class", "max_level": 10 },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [ { "xp": 0, "hp": "20" } ] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "attribute_roll": "10", "starting": { "fighter": { "gp": "10" } } }
            ]
            """);

        // 1. R12008-3: Module validation catches mistyped `else_next` label and out-of-range integer jump target!
        string badCampDir = Path.Combine(scratch.Root, "bad-at-camp");
        Directory.CreateDirectory(badCampDir);
        File.WriteAllText(Path.Combine(badCampDir, "module.json"), """
            {
              "format": 1,
              "id": "bad-at-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Bad AT",
              "provenance": "Test fixture",
              "requires": [ { "id": "guard-rules", "version": ">=1.0.0" }, { "id": "guard-art", "version": ">=1.0.0" } ]
            }
            """);
        File.WriteAllText(Path.Combine(badCampDir, "campaign.json"), """
            [
              {
                "type": "action_table",
                "id": "broken_targets",
                "entries": [
                  { "id": "gate", "opcode": 10, "chance": 0, "else_next": "typo_label" },
                  { "id": "reward", "opcode": 20, "next": 99 }
                ]
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Bad AT",
                "start": { "area": "hall", "entry": "start" },
                "inventory": { "shared": false, "spaces": 12 },
                "party": { "min": 1, "max": 4 }
              }
            ]
            """);

        ModuleSet badSet = ModuleLoader.Load(badCampDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "action_table.target" && d.Message.Contains("typo_label", StringComparison.Ordinal));
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "action_table.target" && d.Message.Contains("out of range", StringComparison.Ordinal));

        // 2. R12008-3 (runtime invalid jump aborts without fallthrough or $.next) & R12008-4 (opcode->event->table cycle hits shared bound cleanly):
        string goodCampDir = Path.Combine(scratch.Root, "guard-camp");
        Directory.CreateDirectory(goodCampDir);
        File.WriteAllText(Path.Combine(goodCampDir, "module.json"), """
            {
              "format": 1,
              "id": "guard-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Guard Camp",
              "provenance": "Test fixture",
              "requires": [ { "id": "guard-rules", "version": ">=1.0.0" }, { "id": "guard-art", "version": ">=1.0.0" } ],
              "scripts": { "files": ["scripts/guards.ts"], "state": { "rewarded": false, "completed": false } }
            }
            """);
        File.WriteAllText(Path.Combine(goodCampDir, "campaign.json"), """
            [
              {
                "type": "action_table",
                "id": "runtime_guards",
                "tables": {
                  "bad_jump": [
                    { "opcode": 100 },
                    { "opcode": 101 }
                  ],
                  "bad_jump_float": [
                    { "opcode": 102 },
                    { "opcode": 101 }
                  ],
                  "bad_jump_str": [
                    { "opcode": 103 },
                    { "opcode": 101 }
                  ],
                  "outer_budget": [
                    { "opcode": 300 },
                    { "opcode": 301 }
                  ],
                  "inner_budget": [
                    { "opcode": 302 }
                  ],
                  "cycle": [
                    { "opcode": 200 }
                  ]
                }
              },
              { "type": "event", "id": "after_done", "kind": "text", "text": "COMPLETION_EVENT_RAN" },
              { "type": "event", "id": "run_bad_jump", "kind": "action_table", "table": "runtime_guards", "subtable": "bad_jump", "next": "after_done" },
              { "type": "event", "id": "run_bad_jump_float", "kind": "action_table", "table": "runtime_guards", "subtable": "bad_jump_float", "next": "after_done" },
              { "type": "event", "id": "run_bad_jump_str", "kind": "action_table", "table": "runtime_guards", "subtable": "bad_jump_str", "next": "after_done" },
              { "type": "event", "id": "run_inner_budget", "kind": "action_table", "table": "runtime_guards", "subtable": "inner_budget", "max_steps": 1 },
              { "type": "event", "id": "run_outer_budget", "kind": "action_table", "table": "runtime_guards", "subtable": "outer_budget", "max_steps": 8, "next": "after_done" },
              { "type": "event", "id": "run_cycle", "kind": "action_table", "table": "runtime_guards", "subtable": "cycle", "next": "after_done" },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "npc",
                "id": "aria",
                "character": {
                  "id": "aria",
                  "name": "Aria",
                  "race": "guard-rules:human",
                  "creation": "guard-rules:standard",
                  "levels": [ { "class": "guard-rules:fighter", "gain": 20 } ],
                  "experience": 0,
                  "attributes": { "str": 10 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": { "gp": 10 },
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Guard",
                "start": { "area": "hall", "entry": "start" },
                "inventory": { "shared": false, "spaces": 12 },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["aria"]
              }
            ]
            """);

        Directory.CreateDirectory(Path.Combine(goodCampDir, "scripts"));
        File.WriteAllText(Path.Combine(goodCampDir, "scripts", "guards.ts"), """
            command("go-bad-jump", () => { op({ op: "run_event", event: "guard-camp:run_bad_jump" }); });
            command("go-bad-float", () => { op({ op: "run_event", event: "guard-camp:run_bad_jump_float" }); });
            command("go-bad-str", () => { op({ op: "run_event", event: "guard-camp:run_bad_jump_str" }); });
            command("go-nested-budget", () => { op({ op: "run_event", event: "guard-camp:run_outer_budget" }); });
            command("go-cycle", () => { op({ op: "run_event", event: "guard-camp:run_cycle" }); });
            project("flags", (state) => `rewarded=${String(state.rewarded)}`);

            hook("action_table.opcode", (q) => {
                if (q.opcode_number === 100) {
                    return JSON.stringify({ next_index: 99 });
                }
                if (q.opcode_number === 102) {
                    return JSON.stringify({ next_index: 1.5 });
                }
                if (q.opcode_number === 103) {
                    return JSON.stringify({ next_index: "1" });
                }
                if (q.opcode_number === 101) {
                    set("rewarded", true);
                    return JSON.stringify({ text: "REWARD_SHOULD_NOT_RUN" });
                }
                if (q.opcode_number === 200) {
                    return JSON.stringify({ event: "guard-camp:run_cycle" });
                }
                if (q.opcode_number === 300) {
                    return JSON.stringify({ text: "OUTER_1", event: "guard-camp:run_inner_budget" });
                }
                if (q.opcode_number === 301) {
                    return JSON.stringify({ text: "OUTER_2" });
                }
                if (q.opcode_number === 302) {
                    return JSON.stringify({ text: "INNER_1" });
                }
                return null;
            });
            """);

        using (StringWriter sw = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", goodCampDir, "--json"], sw, scratch.Root, TalesDomains.Default) == TalesCli.Ok, sw.ToString());
        }

        ModuleSet goodSet = ModuleLoader.Load(goodCampDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(goodSet.IsValid, string.Join(Environment.NewLine, goodSet.Diagnostics));
        RuleSet rules = goodSet.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        // Out-of-range runtime jump emits RefusedFact, does NOT fall through to opcode 101, and does NOT run $.next!
        CampaignState badJumpState = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner badJumpRunner = new(rules, badJumpState);
        badJumpRunner.Begin(DeterministicRandom.Shared);
        List<PlayFact> badJumpFacts = badJumpRunner.Execute("go-bad-jump", DeterministicRandom.Shared);
        Assert.Contains(badJumpFacts.OfType<RefusedFact>(), r => r.Reason.Contains("out of range", StringComparison.Ordinal));
        Assert.DoesNotContain(badJumpFacts.OfType<TextFact>(), t => t.Text.Contains("REWARD_SHOULD_NOT_RUN", StringComparison.Ordinal));
        Assert.DoesNotContain(badJumpFacts.OfType<TextFact>(), t => t.Text.Contains("COMPLETION_EVENT_RAN", StringComparison.Ordinal));
        string flags = string.Join(" ", badJumpRunner.Execute("view guard-camp:flags", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("rewarded=false", flags, StringComparison.Ordinal);

        // R12008-8: Malformed dynamic jumps (1.5 float and "1" string) diagnose refusal cleanly without throwing or falling through!
        foreach (string cmd in new[] { "go-bad-float", "go-bad-str" })
        {
            CampaignState malState = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
            CampaignRunner malRunner = new(rules, malState);
            malRunner.Begin(DeterministicRandom.Shared);
            List<PlayFact> malFacts = malRunner.Execute(cmd, DeterministicRandom.Shared);
            Assert.Contains(malFacts.OfType<RefusedFact>(), r => r.Reason.Contains("must be an integer", StringComparison.Ordinal));
            Assert.DoesNotContain(malFacts.OfType<TextFact>(), t => t.Text.Contains("REWARD_SHOULD_NOT_RUN", StringComparison.Ordinal));
            Assert.DoesNotContain(malFacts.OfType<TextFact>(), t => t.Text.Contains("COMPLETION_EVENT_RAN", StringComparison.Ordinal));
            string malFlags = string.Join(" ", malRunner.Execute("view guard-camp:flags", DeterministicRandom.Shared).Select(f => f.Describe()));
            Assert.Contains("rewarded=false", malFlags, StringComparison.Ordinal);
        }

        // R12008-9: Nested table with smaller max_steps (1) does NOT permanently crush caller's max_steps (8);
        // caller's second record AND completion event run cleanly!
        CampaignState budgetState = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner budgetRunner = new(rules, budgetState);
        budgetRunner.Begin(DeterministicRandom.Shared);
        List<PlayFact> budgetFacts = budgetRunner.Execute("go-nested-budget", DeterministicRandom.Shared);
        Assert.DoesNotContain(budgetFacts, f => f is RefusedFact);
        List<string> budgetTexts = budgetFacts.OfType<TextFact>().Select(t => t.Text).ToList();
        Assert.Equal(["OUTER_1", "INNER_1", "OUTER_2", "COMPLETION_EVENT_RAN"], budgetTexts);

        // Opcode -> event -> action_table cycle hits shared max depth cleanly without stack overflow and does NOT run $.next!
        CampaignState cycleState = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner cycleRunner = new(rules, cycleState);
        cycleRunner.Begin(DeterministicRandom.Shared);
        List<PlayFact> cycleFacts = cycleRunner.Execute("go-cycle", DeterministicRandom.Shared);
        Assert.Contains(cycleFacts.OfType<RefusedFact>(), r => r.Reason.Contains("max depth", StringComparison.Ordinal));
        Assert.DoesNotContain(cycleFacts.OfType<TextFact>(), t => t.Text.Contains("COMPLETION_EVENT_RAN", StringComparison.Ordinal));
    }
}
