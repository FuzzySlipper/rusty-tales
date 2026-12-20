using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

public sealed partial class Asking
{
    private const int ActionTableMaxDepth = 16;
    private const int ActionTableDefaultMaxSteps = 256;
    private const int ActionTableHardMaxSteps = 4096;

    // Shared bounds across re-entrant action_table -> event -> action_table calls (R12008-4).
    private int _actionTableEntryDepth;
    private int _actionTableFrameDepth;
    private int _actionTableRemainingSteps;
    private int _actionTableTotalSteps;
    private bool _actionTableAborted;

    /// <summary>True when <paramref name="ask"/> accepts bare typed player text without an <c>ask</c> prefix.</summary>
    internal bool AcceptsFreeTextInput(Definition ask)
    {
        return (ask.Json.TryGetProperty("scripted", out JsonElement scEl) && scEl.ValueKind == JsonValueKind.True)
            || (ask.Json.TryGetProperty("allow_free_text", out JsonElement ftEl) && ftEl.ValueKind == JsonValueKind.True);
    }

    private bool TryHandleDialogueInputHook(Definition ask, string rawInput, string normalizedInput, DiceRoller dice, List<PlayFact> facts)
    {
        string? speakerId = ResolveSpeakerId(ask);
        DialogueSession session = Ask.Session ??= new DialogueSession
        {
            EventId = ask.QualifiedId,
            SpeakerId = speakerId,
        };
        SpeakerMemory? speakerMem = speakerId is not null ? Ask.Speakers.GetValueOrDefault(speakerId) : null;
        int nextTurn = session.Turn + 1;

        DialogueInputQuery query = new(
            ask.QualifiedId,
            speakerId ?? "",
            !string.IsNullOrWhiteSpace(session.SpeakerOverride)
                ? session.SpeakerOverride!
                : (ask.Json.TryGetProperty("speaker", out JsonElement spkEl) && spkEl.ValueKind == JsonValueKind.String
                    ? spkEl.GetString()!
                    : (Ask.ActiveSpeakerName ?? "")),
            Ask.ActiveSpeakerFaction ?? "",
            Ask.ActiveRoamingPartyId ?? "",
            speakerMem?.Attitude ?? 0,
            rawInput,
            normalizedInput.ToLowerInvariant(),
            nextTurn,
            SerializeDialogueSession(session),
            SerializeSpeakerMemory(speakerMem));

        CampaignContext context = new(runner, dice, facts);
        bool claimed = Rules.Domains.TryAsk(RpgHooks.DialogueInput, context, query, out DialogueInputAnswer? answer);
        if (!claimed)
        {
            return false;
        }

        if (answer is null)
        {
            // A two-phase dialogue.input handler failed (ScriptFailedFact already emitted);
            // abort cleanly without falling through on a mutated dice stream.
            return true;
        }

        if (string.IsNullOrWhiteSpace(answer.ResponseJson))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(answer.ResponseJson!);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                facts.Add(new RefusedFact("dialogue.input returned an invalid JSON payload; expected an object."));
                return true;
            }

            if (root.TryGetProperty("handled", out JsonElement handledEl) && handledEl.ValueKind == JsonValueKind.False)
            {
                return false;
            }

            session.Turn = nextTurn;
            if (speakerId is not null
                && (root.TryGetProperty("attitude_delta", out _) || root.TryGetProperty("persistent", out _)))
            {
                speakerMem = Ask.GetOrCreateSpeaker(speakerId);
            }

            if (speakerMem is not null
                && root.TryGetProperty("attitude_delta", out JsonElement deltaEl)
                && deltaEl.TryGetInt32(out int delta))
            {
                speakerMem.Attitude += delta;
            }

            if (speakerMem is not null
                && root.TryGetProperty("persistent", out JsonElement persistEl)
                && persistEl.ValueKind == JsonValueKind.Object)
            {
                ApplyScalarPatch(persistEl, speakerMem.Data);
            }

            bool promptChanged = false;
            if (root.TryGetProperty("clear_session", out JsonElement clearEl) && clearEl.ValueKind == JsonValueKind.True)
            {
                session.Data.Clear();
                if (session.SpeakerOverride is not null || session.PromptOverride is not null || session.TopicsOverride is not null)
                {
                    promptChanged = true;
                }

                session.SpeakerOverride = null;
                session.PromptOverride = null;
                session.TopicsOverride = null;
            }

            if (root.TryGetProperty("session", out JsonElement sessPatchEl) && sessPatchEl.ValueKind == JsonValueKind.Object)
            {
                ApplyScalarPatch(sessPatchEl, session.Data);
            }

            if (root.TryGetProperty("speaker", out JsonElement spkOvEl))
            {
                session.SpeakerOverride = spkOvEl.ValueKind == JsonValueKind.String ? spkOvEl.GetString() : null;
                promptChanged = true;
            }

            if (root.TryGetProperty("prompt", out JsonElement promptOvEl))
            {
                session.PromptOverride = promptOvEl.ValueKind == JsonValueKind.String ? promptOvEl.GetString() : null;
                promptChanged = true;
            }

            if (root.TryGetProperty("topics", out JsonElement topicsOvEl))
            {
                if (topicsOvEl.ValueKind == JsonValueKind.Array)
                {
                    List<string> topics = [];
                    foreach (JsonElement item in topicsOvEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                        {
                            topics.Add(item.GetString()!.Trim());
                        }
                    }

                    session.TopicsOverride = topics;
                }
                else
                {
                    session.TopicsOverride = null;
                }

                promptChanged = true;
            }

            if (root.TryGetProperty("text", out JsonElement textEl) && textEl.ValueKind == JsonValueKind.String)
            {
                string line = textEl.GetString()!;
                facts.Add(new TextFact(line));
                DiscoverKeywordsFromText(ask, line);
            }

            if (root.TryGetProperty("lines", out JsonElement linesEl) && linesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in linesEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        string line = item.GetString()!;
                        facts.Add(new TextFact(line));
                        DiscoverKeywordsFromText(ask, line);
                    }
                }
            }

            if (root.TryGetProperty("unlocks", out JsonElement unlocksEl) && unlocksEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement kw in unlocksEl.EnumerateArray())
                {
                    if (kw.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(kw.GetString()))
                    {
                        string unlocked = kw.GetString()!.Trim();
                        Ask.KnownTopics.Add(unlocked);
                        AddDiscoveredKeyword(unlocked);
                    }
                }
            }

            bool exitAfter = root.TryGetProperty("exit", out JsonElement exitEl) && exitEl.ValueKind == JsonValueKind.True;
            Definition? nextEvent = null;
            if (root.TryGetProperty("next", out JsonElement nextEl) && nextEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nextEl.GetString()))
            {
                nextEvent = ResolveEventDefinition(ask.Module, nextEl.GetString()!);
                if (nextEvent is null)
                {
                    facts.Add(new RefusedFact($"dialogue.input referenced unknown event '{nextEl.GetString()}'."));
                }
            }

            if (exitAfter)
            {
                State.PendingAsk = null;
                State.DiscoveredAskKeywords.Clear();
                if (nextEvent is not null)
                {
                    RunInSpeakerInteraction(() => runner.Chain.Run(nextEvent, dice, facts));
                }

                if (State.PendingAsk is null && !Ask.SpeakerBoundWait)
                {
                    Ask.Session = null;
                }

                return true;
            }

            if (nextEvent is not null && !State.Ended && !HasNonAskWaitOrGate() && ReferenceEquals(State.PendingAsk, ask))
            {
                Definition areaBefore = State.Area;
                int factStart = facts.Count;
                State.PendingAsk = null;
                RunInSpeakerInteraction(() => runner.Chain.Run(nextEvent, dice, facts));
                if (!State.Ended && !runner.IsAwaitingInput() && State.Area == areaBefore)
                {
                    for (int i = factStart; i < facts.Count; i++)
                    {
                        if (facts[i] is TextFact tf)
                        {
                            DiscoverKeywordsFromText(ask, tf.Text);
                        }
                    }

                    State.PendingAsk = ask;
                    if (promptChanged)
                    {
                        facts.Add(AskPrompt()!);
                    }
                }
                else if (State.PendingAsk is null)
                {
                    State.DiscoveredAskKeywords.Clear();
                    if (!Ask.SpeakerBoundWait)
                    {
                        Ask.Session = null;
                    }
                }

                return true;
            }

            if (promptChanged && State.PendingAsk is not null)
            {
                facts.Add(AskPrompt()!);
            }

            return true;
        }
        catch (JsonException ex)
        {
            facts.Add(new RefusedFact($"dialogue.input returned invalid JSON: {ex.Message}"));
            return true;
        }
    }

    /// <summary>Read-only view for the <c>dialogue_session()</c> script query.</summary>
    internal ScriptArg DialogueSessionView()
    {
        if (State.PendingAsk is null && Ask.Session is null)
        {
            return ScriptArg.Null;
        }

        Definition? ask = State.PendingAsk;
        DialogueSession? sess = Ask.Session;
        string? speakerId = ResolveSpeakerId(ask) ?? sess?.SpeakerId;
        SpeakerMemory? mem = speakerId is not null ? Ask.Speakers.GetValueOrDefault(speakerId) : null;
        string prompt = !string.IsNullOrWhiteSpace(sess?.PromptOverride)
            ? sess!.PromptOverride!
            : (ask is not null ? ask.Json.GetProperty("text").GetString()! : "");
        string speakerName = !string.IsNullOrWhiteSpace(sess?.SpeakerOverride)
            ? sess!.SpeakerOverride!
            : (ask is not null && ask.Json.TryGetProperty("speaker", out JsonElement spk) && spk.ValueKind == JsonValueKind.String
                ? spk.GetString()!
                : (Ask.ActiveSpeakerName ?? ""));
        List<string> topics = sess?.TopicsOverride is not null
            ? [.. sess.TopicsOverride]
            : (ask is not null ? AvailableAskTopics(ask) : []);

        return ScriptArg.Record(
            ("open", ScriptArg.Of(ask is not null)),
            ("event_id", ScriptArg.Of(ask?.QualifiedId ?? sess?.EventId ?? "")),
            ("speaker_id", ScriptArg.Of(speakerId ?? "")),
            ("speaker_name", ScriptArg.Of(speakerName)),
            ("speaker_faction", ScriptArg.Of(Ask.ActiveSpeakerFaction ?? "")),
            ("roaming_party_id", ScriptArg.Of(Ask.ActiveRoamingPartyId ?? "")),
            ("attitude", ScriptArg.Of(mem?.Attitude ?? 0)),
            ("turn", ScriptArg.Of(sess?.Turn ?? 0)),
            ("prompt", ScriptArg.Of(prompt)),
            ("topics", ScriptArg.List(topics)),
            ("data", ScriptArg.Map(sess?.Data ?? new Dictionary<string, Value>(StringComparer.Ordinal))),
            ("persistent", ScriptArg.Map(mem?.Data ?? new Dictionary<string, Value>(StringComparer.Ordinal))));
    }

    /// <summary>Applies the <c>set_dialogue_state</c> script operation to active conversation session and/or persistent speaker memory.</summary>
    internal void ApplyDialogueStateOp(
        string? speakerId,
        string? sessionJson,
        string? persistentJson,
        string? prompt,
        string? speaker,
        IReadOnlyList<string>? topics,
        bool clearSession,
        bool close,
        List<PlayFact> facts)
    {
        string? resolvedSpeaker = !string.IsNullOrWhiteSpace(speakerId)
            ? speakerId!.Trim()
            : (ResolveSpeakerId(State.PendingAsk) ?? Ask.Session?.SpeakerId);

        if (!string.IsNullOrWhiteSpace(persistentJson))
        {
            if (string.IsNullOrWhiteSpace(resolvedSpeaker))
            {
                facts.Add(new RefusedFact("set_dialogue_state: persistent data requires an active speaker or explicit speaker_id."));
                return;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(persistentJson!);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    facts.Add(new RefusedFact("set_dialogue_state: persistent must be a JSON object."));
                    return;
                }

                SpeakerMemory mem = Ask.GetOrCreateSpeaker(resolvedSpeaker!);
                ApplyScalarPatch(doc.RootElement, mem.Data);
            }
            catch (JsonException ex)
            {
                facts.Add(new RefusedFact($"set_dialogue_state: persistent is not valid JSON: {ex.Message}"));
                return;
            }
        }

        if (clearSession)
        {
            if (Ask.Session is DialogueSession existing)
            {
                existing.Data.Clear();
                existing.SpeakerOverride = null;
                existing.PromptOverride = null;
                existing.TopicsOverride = null;
            }
        }

        bool touchesSession = !string.IsNullOrWhiteSpace(sessionJson)
            || prompt is not null
            || speaker is not null
            || topics is not null;
        if (touchesSession)
        {
            DialogueSession session = Ask.Session ??= new DialogueSession
            {
                EventId = State.PendingAsk?.QualifiedId,
                SpeakerId = resolvedSpeaker,
            };

            if (!string.IsNullOrWhiteSpace(sessionJson))
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(sessionJson!);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    {
                        facts.Add(new RefusedFact("set_dialogue_state: session must be a JSON object."));
                        return;
                    }

                    ApplyScalarPatch(doc.RootElement, session.Data);
                }
                catch (JsonException ex)
                {
                    facts.Add(new RefusedFact($"set_dialogue_state: session is not valid JSON: {ex.Message}"));
                    return;
                }
            }

            if (prompt is not null)
            {
                session.PromptOverride = prompt.Length > 0 ? prompt : null;
            }

            if (speaker is not null)
            {
                session.SpeakerOverride = speaker.Length > 0 ? speaker : null;
            }

            if (topics is not null)
            {
                session.TopicsOverride = topics.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList();
            }
        }

        if (close)
        {
            State.PendingAsk = null;
            State.DiscoveredAskKeywords.Clear();
            Ask.Session = null;
            Ask.SpeakerBoundWait = false;
        }
    }

    // -------------------------------------------------------------------------
    // Data-driven action_table execution engine
    // -------------------------------------------------------------------------

    private sealed class ActionFrame
    {
        public required Definition Table { get; init; }

        public required string Subtable { get; init; }

        public required JsonElement Entries { get; init; }

        public required string EntriesBasePath { get; init; }

        public required Dictionary<string, int> Labels { get; init; }

        public int NextIndex { get; set; }
    }

    internal IDefinition? RunActionTableEvent(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        Definition table = Rules.Reference(evt, "$.table");
        string? subtable = evt.Json.TryGetProperty("subtable", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.String
            ? stEl.GetString()
            : null;
        int startIndex = evt.Json.TryGetProperty("start_index", out JsonElement siEl) && siEl.TryGetInt32(out int si)
            ? si
            : 0;
        string? startLabel = evt.Json.TryGetProperty("start_label", out JsonElement slEl) && slEl.ValueKind == JsonValueKind.String
            ? slEl.GetString()
            : null;
        string? speakerId = evt.Json.TryGetProperty("speaker_id", out JsonElement spEl) && spEl.ValueKind == JsonValueKind.String
            ? spEl.GetString()
            : null;
        int maxSteps = evt.Json.TryGetProperty("max_steps", out JsonElement msEl) && msEl.TryGetInt32(out int ms)
            ? ms
            : ActionTableDefaultMaxSteps;

        Dictionary<string, Value> initialState = new(StringComparer.Ordinal);
        if (evt.Json.TryGetProperty("state", out JsonElement stateEl) && stateEl.ValueKind == JsonValueKind.Object)
        {
            ApplyScalarPatch(stateEl, initialState);
        }

        bool completedCleanly = RunActionTableCore(table, subtable, startIndex, startLabel, speakerId, initialState, maxSteps, dice, facts);

        if (completedCleanly && !State.Ended && !runner.IsAwaitingInput() && evt.Json.TryGetProperty("next", out _))
        {
            return Rules.Reference(evt, "$.next");
        }

        return null;
    }

    internal void RunActionTableFromScript(
        string tableId,
        string? subtable,
        int startIndex,
        string? startLabel,
        string? speakerId,
        string? stateJson,
        int? maxSteps,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        Definition? table = Rules.Find(InteractionDomain.ActionTable, tableId, out string? error);
        if (table is null)
        {
            facts.Add(new RefusedFact(error ?? $"Unknown action_table '{tableId}'."));
            return;
        }

        Dictionary<string, Value> initialState = new(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(stateJson))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(stateJson!);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    facts.Add(new RefusedFact("run_action_table: state_json must be a JSON object."));
                    return;
                }

                ApplyScalarPatch(doc.RootElement, initialState);
            }
            catch (JsonException ex)
            {
                facts.Add(new RefusedFact($"run_action_table: state_json is not valid JSON: {ex.Message}"));
                return;
            }
        }

        RunActionTableCore(
            table,
            subtable,
            startIndex,
            startLabel,
            speakerId,
            initialState,
            maxSteps ?? ActionTableDefaultMaxSteps,
            dice,
            facts);
    }

    private bool RunActionTableCore(
        Definition initialTable,
        string? initialSubtable,
        int initialStartIndex,
        string? initialStartLabel,
        string? speakerId,
        Dictionary<string, Value> runtimeState,
        int requestedMaxSteps,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        if (!TryBuildFrame(initialTable, initialSubtable, initialStartIndex, initialStartLabel, out ActionFrame? firstFrame, out string? frameError))
        {
            facts.Add(new RefusedFact(frameError!));
            _actionTableAborted = true;
            return false;
        }

        int maxSteps = Math.Clamp(requestedMaxSteps, 1, ActionTableHardMaxSteps);
        if (_actionTableFrameDepth >= ActionTableMaxDepth)
        {
            facts.Add(new RefusedFact($"action_table call stack exceeded max depth ({ActionTableMaxDepth})."));
            _actionTableAborted = true;
            return false;
        }

        string effectiveSpeaker = !string.IsNullOrWhiteSpace(speakerId)
            ? speakerId!.Trim()
            : (ResolveSpeakerId(State.PendingAsk) ?? Ask.ActiveSpeakerId ?? "");
        bool speakerBound = IsInSpeakerInteraction;
        Definition? initialPendingAsk = State.PendingAsk;
        Definition areaBefore = State.Area;

        bool outerEntry = _actionTableEntryDepth == 0;
        if (outerEntry)
        {
            _actionTableRemainingSteps = maxSteps;
            _actionTableTotalSteps = 0;
            _actionTableAborted = false;
        }

        // Scope each invocation's own max_steps locally while still charging every step to the enclosing shared budget (R12008-9).
        int localRemainingSteps = maxSteps;
        List<ActionFrame> stack = [firstFrame!];
        _actionTableEntryDepth++;
        _actionTableFrameDepth++;
        int localPushedFrames = 1;

        try
        {
        while (stack.Count > 0)
        {
            ActionFrame frame = stack[^1];
            if (frame.NextIndex < 0 || frame.NextIndex >= frame.Entries.GetArrayLength())
            {
                stack.RemoveAt(stack.Count - 1);
                _actionTableFrameDepth--;
                localPushedFrames--;
                continue;
            }

            if (localRemainingSteps <= 0 || _actionTableRemainingSteps <= 0)
            {
                facts.Add(new RefusedFact($"action_table '{frame.Table.QualifiedId}' exceeded step limit ({maxSteps})."));
                _actionTableAborted = true;
                return false;
            }

            int currentIndex = frame.NextIndex;
            frame.NextIndex = currentIndex + 1;
            localRemainingSteps--;
            _actionTableRemainingSteps--;
            _actionTableTotalSteps++;

            JsonElement entry = frame.Entries[currentIndex];
            string entryPath = $"{frame.EntriesBasePath}[{currentIndex}]";

            // 1. Optional `when` campaign expression guard:
            if (entry.TryGetProperty("when", out _))
            {
                bool holds = runner.Evaluate(frame.Table, $"{entryPath}.when", null).Boolean;
                if (!holds)
                {
                    if (!ApplyStaticJump(frame, entry, "else_next", facts))
                    {
                        _actionTableAborted = true;
                        return false;
                    }

                    continue;
                }
            }

            // 2. Optional deterministic `chance` (0..100%) random gate:
            if (entry.TryGetProperty("chance", out JsonElement chanceEl) && chanceEl.TryGetDecimal(out decimal chance))
            {
                bool passed = chance >= 100m
                    || (chance > 0m && dice.Roll(1, 100) <= chance);
                if (!passed)
                {
                    if (!ApplyStaticJump(frame, entry, "else_next", facts))
                    {
                        _actionTableAborted = true;
                        return false;
                    }

                    continue;
                }
            }

            string label = entry.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String
                ? idEl.GetString()!
                : "";
            (string opcodeText, int opcodeNum) = ReadOpcode(entry.GetProperty("opcode"));
            string argsJson = entry.TryGetProperty("args", out JsonElement argsEl) && argsEl.ValueKind == JsonValueKind.Array
                ? argsEl.GetRawText()
                : "[]";

            ActionTableOpcodeQuery query = new(
                frame.Table.QualifiedId,
                frame.Subtable,
                currentIndex,
                label,
                opcodeText,
                opcodeNum,
                argsJson,
                _actionTableFrameDepth - 1,
                _actionTableTotalSteps,
                effectiveSpeaker,
                ScalarMapToJsonObject(runtimeState).ToJsonString());

            CampaignContext context = new(runner, dice, facts);
            bool claimed = Rules.Domains.TryAsk(RpgHooks.ActionTableOpcode, context, query, out ActionTableOpcodeAnswer? answer);
            if (_actionTableAborted)
            {
                return false;
            }

            if (claimed && answer is null)
            {
                // Two-phase opcode hook failed (ScriptFailedFact already emitted); abort cleanly.
                _actionTableAborted = true;
                return false;
            }

            // If the opcode hook itself ran an operation (e.g. run_event) that opened a new wait while
            // PendingAsk was active, hand off cleanly so PendingAsk and another wait are never co-active (R12008-2).
            if (HasNonAskWaitOrGate())
            {
                if (initialPendingAsk is not null && ReferenceEquals(State.PendingAsk, initialPendingAsk))
                {
                    State.PendingAsk = null;
                    State.DiscoveredAskKeywords.Clear();
                    if (speakerBound)
                    {
                        Ask.SpeakerBoundWait = HasSpeakerBoundWait;
                    }

                    if (!Ask.SpeakerBoundWait)
                    {
                        Ask.Session = null;
                    }
                }

                return true;
            }

            bool hookDirectedFlow = false;
            bool hookStop = false;
            bool hookReturn = false;
            Definition? pendingEvent = null;

            if (claimed && !string.IsNullOrWhiteSpace(answer?.ResponseJson))
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(answer!.ResponseJson!);
                    JsonElement root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        facts.Add(new RefusedFact("action_table.opcode returned an invalid JSON payload; expected an object."));
                        _actionTableAborted = true;
                        return false;
                    }

                    if (root.TryGetProperty("state", out JsonElement statePatch) && statePatch.ValueKind == JsonValueKind.Object)
                    {
                        ApplyScalarPatch(statePatch, runtimeState);
                    }

                    if (root.TryGetProperty("text", out JsonElement textEl) && textEl.ValueKind == JsonValueKind.String)
                    {
                        facts.Add(new TextFact(textEl.GetString()!));
                    }

                    if (root.TryGetProperty("lines", out JsonElement linesEl) && linesEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in linesEl.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String)
                            {
                                facts.Add(new TextFact(item.GetString()!));
                            }
                        }
                    }

                    if (root.TryGetProperty("event", out JsonElement evtEl) && evtEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(evtEl.GetString()))
                    {
                        pendingEvent = ResolveEventDefinition(frame.Table.Module, evtEl.GetString()!);
                        if (pendingEvent is null)
                        {
                            facts.Add(new RefusedFact($"action_table.opcode referenced unknown event '{evtEl.GetString()}'."));
                            _actionTableAborted = true;
                            return false;
                        }
                    }

                    if (root.TryGetProperty("next_index", out JsonElement niEl) && niEl.ValueKind != JsonValueKind.Null)
                    {
                        if (niEl.ValueKind != JsonValueKind.Number || !niEl.TryGetInt32(out int nextIdx))
                        {
                            facts.Add(new RefusedFact($"action_table '{frame.Table.QualifiedId}' next_index must be an integer, got '{niEl.GetRawText()}'."));
                            _actionTableAborted = true;
                            return false;
                        }

                        if (nextIdx < 0 || nextIdx >= frame.Entries.GetArrayLength())
                        {
                            facts.Add(new RefusedFact($"action_table '{frame.Table.QualifiedId}' next_index {nextIdx} is out of range (0..{Math.Max(0, frame.Entries.GetArrayLength() - 1)})."));
                            _actionTableAborted = true;
                            return false;
                        }

                        frame.NextIndex = nextIdx;
                        hookDirectedFlow = true;
                    }
                    else if (root.TryGetProperty("next_label", out JsonElement nlEl) && nlEl.ValueKind != JsonValueKind.Null)
                    {
                        if (nlEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(nlEl.GetString()))
                        {
                            facts.Add(new RefusedFact($"action_table '{frame.Table.QualifiedId}' next_label must be a non-empty string, got '{nlEl.GetRawText()}'."));
                            _actionTableAborted = true;
                            return false;
                        }

                        if (!frame.Labels.TryGetValue(nlEl.GetString()!.Trim(), out int targetIdx))
                        {
                            facts.Add(new RefusedFact($"action_table '{frame.Table.QualifiedId}' has no label '{nlEl.GetString()}'."));
                            _actionTableAborted = true;
                            return false;
                        }

                        frame.NextIndex = targetIdx;
                        hookDirectedFlow = true;
                    }

                    hookStop = root.TryGetProperty("stop", out JsonElement stopEl) && stopEl.ValueKind == JsonValueKind.True;
                    hookReturn = root.TryGetProperty("return", out JsonElement retEl) && retEl.ValueKind == JsonValueKind.True;

                    bool hasHookCall = (root.TryGetProperty("call_table", out JsonElement ctCheck) && ctCheck.ValueKind != JsonValueKind.Null)
                        || (root.TryGetProperty("call_subtable", out JsonElement cstCheck) && cstCheck.ValueKind != JsonValueKind.Null)
                        || (root.TryGetProperty("call_index", out JsonElement ciCheck) && ciCheck.ValueKind != JsonValueKind.Null)
                        || (root.TryGetProperty("call_label", out JsonElement clCheck) && clCheck.ValueKind != JsonValueKind.Null);

                    if (!hookStop && !hookReturn && hasHookCall)
                    {
                        if (_actionTableFrameDepth >= ActionTableMaxDepth)
                        {
                            facts.Add(new RefusedFact($"action_table call stack exceeded max depth ({ActionTableMaxDepth})."));
                            _actionTableAborted = true;
                            return false;
                        }

                        Definition targetTable = frame.Table;
                        bool hasExplicitCallTable = root.TryGetProperty("call_table", out JsonElement ctEl) && ctEl.ValueKind != JsonValueKind.Null;
                        if (hasExplicitCallTable)
                        {
                            if (ctEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(ctEl.GetString()))
                            {
                                facts.Add(new RefusedFact($"action_table.opcode call_table must be a non-empty string, got '{ctEl.GetRawText()}'."));
                                _actionTableAborted = true;
                                return false;
                            }

                            Definition? resolved = ResolveActionTableDefinition(frame.Table.Module, ctEl.GetString()!);
                            if (resolved is null)
                            {
                                facts.Add(new RefusedFact($"action_table.opcode referenced unknown action_table '{ctEl.GetString()}'."));
                                _actionTableAborted = true;
                                return false;
                            }

                            targetTable = resolved;
                        }

                        string? targetSubtable = targetTable == frame.Table && !hasExplicitCallTable ? frame.Subtable : null;
                        if (root.TryGetProperty("call_subtable", out JsonElement cstEl) && cstEl.ValueKind != JsonValueKind.Null)
                        {
                            if (cstEl.ValueKind != JsonValueKind.String)
                            {
                                facts.Add(new RefusedFact($"action_table.opcode call_subtable must be a string, got '{cstEl.GetRawText()}'."));
                                _actionTableAborted = true;
                                return false;
                            }

                            targetSubtable = cstEl.GetString();
                        }

                        int targetIndex = 0;
                        if (root.TryGetProperty("call_index", out JsonElement ciEl) && ciEl.ValueKind != JsonValueKind.Null)
                        {
                            if (ciEl.ValueKind != JsonValueKind.Number || !ciEl.TryGetInt32(out targetIndex))
                            {
                                facts.Add(new RefusedFact($"action_table.opcode call_index must be an integer, got '{ciEl.GetRawText()}'."));
                                _actionTableAborted = true;
                                return false;
                            }
                        }

                        string? targetLabel = null;
                        if (root.TryGetProperty("call_label", out JsonElement clEl) && clEl.ValueKind != JsonValueKind.Null)
                        {
                            if (clEl.ValueKind != JsonValueKind.String)
                            {
                                facts.Add(new RefusedFact($"action_table.opcode call_label must be a string, got '{clEl.GetRawText()}'."));
                                _actionTableAborted = true;
                                return false;
                            }

                            targetLabel = clEl.GetString();
                        }

                        if (!TryBuildFrame(targetTable, targetSubtable, targetIndex, targetLabel, out ActionFrame? callee, out string? callErr))
                        {
                            facts.Add(new RefusedFact(callErr!));
                            _actionTableAborted = true;
                            return false;
                        }

                        stack.Add(callee!);
                        _actionTableFrameDepth++;
                        localPushedFrames++;
                        hookDirectedFlow = true;
                    }
                }
                catch (JsonException ex)
                {
                    facts.Add(new RefusedFact($"action_table.opcode returned invalid JSON: {ex.Message}"));
                    _actionTableAborted = true;
                    return false;
                }
            }

            bool eventOpenedWait = false;
            if (pendingEvent is not null)
            {
                bool detachedAsk = initialPendingAsk is not null && ReferenceEquals(State.PendingAsk, initialPendingAsk);
                if (detachedAsk)
                {
                    State.PendingAsk = null;
                }

                if (speakerBound)
                {
                    RunInSpeakerInteraction(() => runner.Chain.Run(pendingEvent, dice, facts));
                }
                else
                {
                    runner.Chain.Run(pendingEvent, dice, facts);
                }

                if (_actionTableAborted)
                {
                    if (detachedAsk && State.PendingAsk is null && !State.Ended && !runner.IsAwaitingInput() && State.Area == areaBefore)
                    {
                        State.PendingAsk = initialPendingAsk;
                    }

                    return false;
                }

                // Distinguish a wait genuinely opened by pendingEvent (even if it reopens the SAME ask Definition!)
                // from restoring the detached prior ask when pendingEvent finished without waiting (R12008-10).
                if (State.Ended || runner.IsAwaitingInput() || State.Area != areaBefore)
                {
                    eventOpenedWait = true;
                    if (detachedAsk && State.PendingAsk is null)
                    {
                        State.DiscoveredAskKeywords.Clear();
                        if (!Ask.SpeakerBoundWait)
                        {
                            Ask.Session = null;
                        }
                    }
                }
                else if (detachedAsk)
                {
                    State.PendingAsk = initialPendingAsk;
                }
            }

            bool openedNewWait = eventOpenedWait
                || HasNonAskWaitOrGate()
                || !ReferenceEquals(State.PendingAsk, initialPendingAsk);
            if (State.Ended || openedNewWait)
            {
                return true;
            }

            if (hookStop)
            {
                return true;
            }

            if (hookReturn)
            {
                stack.RemoveAt(stack.Count - 1);
                _actionTableFrameDepth--;
                localPushedFrames--;
                continue;
            }

            if (!hookDirectedFlow)
            {
                if (entry.TryGetProperty("stop", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.True)
                {
                    return true;
                }

                if (entry.TryGetProperty("return", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.True)
                {
                    stack.RemoveAt(stack.Count - 1);
                    _actionTableFrameDepth--;
                    localPushedFrames--;
                    continue;
                }

                if (entry.TryGetProperty("next", out _))
                {
                    if (!ApplyStaticJump(frame, entry, "next", facts))
                    {
                        _actionTableAborted = true;
                        return false;
                    }
                }

                if (entry.TryGetProperty("call", out JsonElement callEl) && callEl.ValueKind == JsonValueKind.Object)
                {
                    if (_actionTableFrameDepth >= ActionTableMaxDepth)
                    {
                        facts.Add(new RefusedFact($"action_table call stack exceeded max depth ({ActionTableMaxDepth})."));
                        _actionTableAborted = true;
                        return false;
                    }

                    Definition targetTable = Rules.References.TryGetValue((frame.Table, $"{entryPath}.call.table"), out Definition? refTable)
                        ? refTable
                        : frame.Table;
                    string? targetSubtable = callEl.TryGetProperty("subtable", out JsonElement cstEl) && cstEl.ValueKind == JsonValueKind.String
                        ? cstEl.GetString()
                        : (targetTable == frame.Table && !callEl.TryGetProperty("table", out _) ? frame.Subtable : null);
                    int targetIndex = callEl.TryGetProperty("index", out JsonElement ciEl) && ciEl.TryGetInt32(out int ci) ? ci : 0;
                    string? targetLabel = callEl.TryGetProperty("label", out JsonElement clEl) && clEl.ValueKind == JsonValueKind.String
                        ? clEl.GetString()
                        : null;

                    if (!TryBuildFrame(targetTable, targetSubtable, targetIndex, targetLabel, out ActionFrame? callee, out string? callErr))
                    {
                        facts.Add(new RefusedFact(callErr!));
                        _actionTableAborted = true;
                        return false;
                    }

                    stack.Add(callee!);
                    _actionTableFrameDepth++;
                    localPushedFrames++;
                }
            }
        }

        return true;
        }
        finally
        {
            _actionTableFrameDepth -= localPushedFrames;
            _actionTableEntryDepth--;
            if (_actionTableEntryDepth == 0)
            {
                _actionTableRemainingSteps = 0;
                _actionTableTotalSteps = 0;
                _actionTableAborted = false;
            }
        }
    }

    private bool HasNonAskWaitOrGate()
    {
        return State.PendingCombat is not null
            || State.PendingMenu is not null
            || State.PendingPrompt is not null
            || State.PendingCheck is not null
            || State.PendingPay is not null
            || runner.OpenGate() is not null;
    }

    private static bool TryBuildFrame(
        Definition table,
        string? subtable,
        int startIndex,
        string? startLabel,
        out ActionFrame? frame,
        out string? error)
    {
        frame = null;
        error = null;
        JsonElement entries;
        string basePath;
        string normalizedSub = string.IsNullOrWhiteSpace(subtable) ? "" : subtable!.Trim();

        if (normalizedSub.Length > 0)
        {
            if (!table.Json.TryGetProperty("tables", out JsonElement tablesEl)
                || tablesEl.ValueKind != JsonValueKind.Object
                || !tablesEl.TryGetProperty(normalizedSub, out entries)
                || entries.ValueKind != JsonValueKind.Array)
            {
                error = $"action_table '{table.QualifiedId}' has no subtable '{normalizedSub}'.";
                return false;
            }

            basePath = $"$.tables.{normalizedSub}";
        }
        else
        {
            if (!table.Json.TryGetProperty("entries", out entries) || entries.ValueKind != JsonValueKind.Array)
            {
                error = $"action_table '{table.QualifiedId}' has no root 'entries' array.";
                return false;
            }

            basePath = "$.entries";
        }

        Dictionary<string, int> labels = new(StringComparer.Ordinal);
        int count = entries.GetArrayLength();
        for (int i = 0; i < count; i++)
        {
            JsonElement item = entries[i];
            if (item.TryGetProperty("id", out JsonElement idEl)
                && idEl.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(idEl.GetString()))
            {
                labels.TryAdd(idEl.GetString()!.Trim(), i);
            }
        }

        int resolvedStart = startIndex;
        if (!string.IsNullOrWhiteSpace(startLabel))
        {
            if (!labels.TryGetValue(startLabel!.Trim(), out resolvedStart))
            {
                error = $"action_table '{table.QualifiedId}'{(normalizedSub.Length > 0 ? $"/{normalizedSub}" : "")} has no label '{startLabel}'.";
                return false;
            }
        }
        else if ((count > 0 && (resolvedStart < 0 || resolvedStart >= count)) || (count == 0 && resolvedStart != 0))
        {
            error = $"action_table '{table.QualifiedId}'{(normalizedSub.Length > 0 ? $"/{normalizedSub}" : "")} start index {resolvedStart} is out of range (0..{Math.Max(0, count - 1)}).";
            return false;
        }

        frame = new ActionFrame
        {
            Table = table,
            Subtable = normalizedSub,
            Entries = entries,
            EntriesBasePath = basePath,
            Labels = labels,
            NextIndex = resolvedStart,
        };
        return true;
    }

    private static bool ApplyStaticJump(ActionFrame frame, JsonElement entry, string fieldName, List<PlayFact> facts)
    {
        if (!entry.TryGetProperty(fieldName, out JsonElement targetEl))
        {
            return true;
        }

        if (targetEl.ValueKind == JsonValueKind.Number && targetEl.TryGetInt32(out int idx))
        {
            if (idx < 0 || idx >= frame.Entries.GetArrayLength())
            {
                facts.Add(new RefusedFact($"action_table '{frame.Table.QualifiedId}' target index {idx} for '{fieldName}' is out of range (0..{Math.Max(0, frame.Entries.GetArrayLength() - 1)})."));
                return false;
            }

            frame.NextIndex = idx;
            return true;
        }

        if (targetEl.ValueKind == JsonValueKind.String)
        {
            string lbl = targetEl.GetString()?.Trim() ?? "";
            if (lbl.Length == 0 || !frame.Labels.TryGetValue(lbl, out int targetIdx))
            {
                facts.Add(new RefusedFact($"action_table '{frame.Table.QualifiedId}' has no label '{lbl}' for '{fieldName}'."));
                return false;
            }

            frame.NextIndex = targetIdx;
            return true;
        }

        facts.Add(new RefusedFact($"action_table '{frame.Table.QualifiedId}' has invalid target for '{fieldName}'."));
        return false;
    }

    private static (string Text, int Number) ReadOpcode(JsonElement opcodeEl)
    {
        if (opcodeEl.ValueKind == JsonValueKind.Number && opcodeEl.TryGetInt32(out int num))
        {
            return (num.ToString(CultureInfo.InvariantCulture), num);
        }

        if (opcodeEl.ValueKind == JsonValueKind.String)
        {
            string text = opcodeEl.GetString() ?? "";
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                return (text, parsed);
            }

            return (text, -1);
        }

        return (opcodeEl.GetRawText(), -1);
    }

    private Definition? ResolveEventDefinition(string defaultModule, string rawId)
    {
        string id = rawId.Contains(':') ? rawId.Trim() : $"{defaultModule}:{rawId.Trim()}";
        return Rules.Find(DefinitionTypes.Event, id, out _);
    }

    private Definition? ResolveActionTableDefinition(string defaultModule, string rawId)
    {
        string id = rawId.Contains(':') ? rawId.Trim() : $"{defaultModule}:{rawId.Trim()}";
        return Rules.Find(InteractionDomain.ActionTable, id, out _);
    }

    private static string SerializeDialogueSession(DialogueSession session)
    {
        JsonObject obj = new()
        {
            ["turn"] = session.Turn,
            ["speaker"] = session.SpeakerOverride,
            ["prompt"] = session.PromptOverride,
            ["topics"] = session.TopicsOverride is not null ? new JsonArray(session.TopicsOverride.Select(t => (JsonNode)t).ToArray()) : null,
            ["data"] = ScalarMapToJsonObject(session.Data),
        };
        return obj.ToJsonString();
    }

    private static string SerializeSpeakerMemory(SpeakerMemory? mem)
    {
        if (mem is null)
        {
            return "{}";
        }

        JsonObject obj = new()
        {
            ["attitude"] = mem.Attitude,
            ["meetings"] = mem.Meetings,
            ["asked_topics"] = new JsonArray(mem.AskedTopics.Order(StringComparer.OrdinalIgnoreCase).Select(t => (JsonNode)t).ToArray()),
            ["once_topics"] = new JsonArray(mem.OnceTopics.Order(StringComparer.OrdinalIgnoreCase).Select(t => (JsonNode)t).ToArray()),
            ["data"] = ScalarMapToJsonObject(mem.Data),
        };
        return obj.ToJsonString();
    }

    internal static JsonObject ScalarMapToJsonObject(IReadOnlyDictionary<string, Value>? map)
    {
        JsonObject obj = [];
        if (map is null)
        {
            return obj;
        }

        foreach ((string k, Value v) in map.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            obj[k] = v.Type switch
            {
                ExprType.Boolean => v.Boolean,
                ExprType.Number => v.Number,
                _ => v.Text,
            };
        }

        return obj;
    }

    private static Dictionary<string, object?> ScalarMapToPlainObject(IReadOnlyDictionary<string, Value>? map)
    {
        Dictionary<string, object?> dict = new(StringComparer.Ordinal);
        if (map is null)
        {
            return dict;
        }

        foreach ((string k, Value v) in map.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            dict[k] = v.Type switch
            {
                ExprType.Boolean => v.Boolean,
                ExprType.Number => (double)v.Number,
                _ => v.Text,
            };
        }

        return dict;
    }

    private static void ApplyScalarPatch(JsonElement obj, Dictionary<string, Value> target)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            switch (prop.Value.ValueKind)
            {
                case JsonValueKind.Null:
                    target.Remove(prop.Name);
                    break;
                case JsonValueKind.True:
                case JsonValueKind.False:
                    target[prop.Name] = Value.Of(prop.Value.GetBoolean());
                    break;
                case JsonValueKind.Number when prop.Value.TryGetDecimal(out decimal num):
                    target[prop.Name] = Value.Of(num);
                    break;
                case JsonValueKind.String:
                    target[prop.Name] = Value.Of(prop.Value.GetString() ?? "");
                    break;
            }
        }
    }
}
