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
                        "services": { "goto": "service_menu" }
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
                "type": "campaign",
                "id": "main",
                "name": "TD",
                "start": { "area": "square", "entry": "start" },
                "inventory": { "shared": false, "spaces": 12 },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["aria"],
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

                if (input === "summary") {
                    return JSON.stringify({
                        text: `Vex: Still thinking of ${String(sess.data["pronoun_it"] ?? "nothing")} (visited_menu=${String(sess.data["visited_menu"] ?? false)}, fac=${q.speaker_faction}).`,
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

        // Save mid-dialogue and reload into a fresh runner -> session pronoun, turn, speaker identity, and persistent data round-trip!
        string savedMidAsk = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> loadProblems = [];
        CampaignState loadedState = SaveFile.Read(Encoding.UTF8.GetBytes(savedMidAsk), "mid_ask.json", set, loadProblems)!;
        Assert.Empty(loadProblems);
        CampaignRunner reloaded = new(rules, loadedState);

        string diagAfterLoad = string.Join(" ", reloaded.Execute("view td-camp:dlg", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("open:true|spk:vex_broker|fac:brokers|att:2|turn:1|it:relic|known:true", diagAfterLoad, StringComparison.Ordinal);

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
        Assert.Contains(statusReply.OfType<TextFact>(), t => t.Text.Contains("Still thinking of relic (visited_menu=true, fac=brokers)", StringComparison.Ordinal));

        // Leave conversation -> session clears while persistent speaker data remains!
        menuRunner.Execute("bye", DeterministicRandom.Shared);
        Assert.Null(loadedMenuState.PendingAsk);
        string afterBye = string.Join(" ", menuRunner.Execute("view td-camp:dlg", DeterministicRandom.Shared).Select(f => f.Describe()));
        Assert.Contains("dlg=null", afterBye, StringComparison.Ordinal);
        Assert.True(loadedMenuState.Ask.Speakers["vex_broker"].Data["asked_relic"].Boolean);

        // 2. Verify full deterministic `tales play` CLI transcript end-to-end!
        string scriptPath = Path.Combine(scratch.Root, "play.txt");
        File.WriteAllText(scriptPath, "talk vex\nartifact\nabout it\nask services\nchoose 1\nsummary\nbye\n");
        using StringWriter playOut = new();
        int playCode = TalesCli.Run(["play", "--campaign", campDir, "--seed", "42", "--script", scriptPath], playOut, scratch.Root, TalesDomains.Default);
        Assert.True(playCode == TalesCli.Ok, playOut.ToString());
        string transcript = playOut.ToString();
        Assert.Contains("Astral Key! A rare artifact", transcript, StringComparison.Ordinal);
        Assert.Contains("As I said, the Astral Key lies beneath the vault", transcript, StringComparison.Ordinal);
        Assert.Contains("Still thinking of relic (visited_menu=true, fac=brokers)", transcript, StringComparison.Ordinal);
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
                  ]
                }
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

        string trace1 = RunOnce(123, out CampaignState state1);
        string trace2 = RunOnce(123, out _);
        Assert.Equal(trace1, trace2);

        // Verify exact nested call -> dynamic call -> return -> return -> chance gate -> finish ordering!
        Assert.Contains("start@d0>flag>bit>loot>dyn_call>in_dynamic@d2>after_dynamic@d1>", trace1, StringComparison.Ordinal);
        Assert.DoesNotContain("never_runs", trace1, StringComparison.Ordinal);
        Assert.DoesNotContain("should_skip", trace1, StringComparison.Ordinal);
        Assert.Contains("finish:ephemeral:true", trace1, StringComparison.Ordinal);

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
    }
}
