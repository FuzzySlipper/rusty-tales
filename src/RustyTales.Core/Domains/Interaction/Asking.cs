using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

/// <summary>
/// The ask event kind and persistent per-speaker dialogue registry: waits for
/// <c>ask &lt;topic&gt;</c>, <c>topics</c>, or <c>bye</c>, merges reusable
/// <c>topic-table</c> definitions with per-event topics, and tracks per-speaker
/// asked topics, <c>once</c> gates, attitude, and campaign-wide known topics.
/// </summary>
public sealed partial class Asking(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    private AskWait Ask => State.Ask;

    private static readonly Regex BracketTopicPattern = new(@"\[([^\[\]]{1,40})\]", RegexOptions.Compiled);

    private int _speakerInteractionDepth;

    private bool HasSpeakerBoundWait =>
        State.PendingMenu is not null
        || State.PendingPrompt is not null
        || State.PendingCheck is not null
        || State.PendingPay is not null;

    /// <summary>True while an active character/roaming speaker interaction is running or waiting on a speaker-bound prompt/menu/check/pay/ask (R12009-3, R12009-8, R12008-5).</summary>
    internal bool IsInSpeakerInteraction =>
        _speakerInteractionDepth > 0
        || State.PendingAsk is not null
        || (InteractionDomain.Find(State.Domains)?.SpeakerBoundWait == true && HasSpeakerBoundWait);

    internal void RunInSpeakerInteraction(Action body)
    {
        _speakerInteractionDepth++;
        try
        {
            body();
            if (InteractionDomain.Find(State.Domains) is AskWait wait)
            {
                wait.SpeakerBoundWait = HasSpeakerBoundWait;
            }
        }
        finally
        {
            _speakerInteractionDepth--;
        }
    }

    private readonly record struct ResolvedTopic(Definition Owner, string BasePath, JsonElement Json, string PrimaryKeyword);

    /// <summary>Records the active speaker context when talking to someone or a roaming party.</summary>
    internal void SetActiveSpeaker(string id, string name, string? character, string? faction, string? roamingPartyId, Definition area, long step)
    {
        Ask.ActiveCharacterId = character;
        Ask.ActiveSpeakerId = id;
        Ask.ActiveSpeakerName = name;
        Ask.ActiveSpeakerFaction = faction;
        Ask.ActiveRoamingPartyId = roamingPartyId;
        SpeakerMemory mem = Ask.GetOrCreateSpeaker(id);
        mem.Meetings++;
        mem.LastArea = area.QualifiedId;
        mem.LastStep = step;
    }

    internal void InitializeSpeakerAttitudeIfUnset(string speakerId, int initialAttitude)
    {
        if (!Ask.Speakers.ContainsKey(speakerId))
        {
            Ask.GetOrCreateSpeaker(speakerId).Attitude = initialAttitude;
        }
    }

    internal string? ResolveSpeakerId(Definition? ask = null)
    {
        if (ask is not null && ask.Json.TryGetProperty("speaker_id", out JsonElement sidEl) && sidEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(sidEl.GetString()))
        {
            return sidEl.GetString()!.Trim();
        }

        if (!string.IsNullOrWhiteSpace(Ask.ActiveSpeakerId))
        {
            return Ask.ActiveSpeakerId;
        }

        if (ask is not null && ask.Json.TryGetProperty("speaker", out JsonElement spkEl) && spkEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(spkEl.GetString()))
        {
            return spkEl.GetString()!.Trim();
        }

        return ask?.QualifiedId;
    }

    public int SpeakerAttitude(string? speakerId = null)
    {
        string? resolved = !string.IsNullOrWhiteSpace(speakerId) ? speakerId.Trim() : ResolveSpeakerId(State.PendingAsk);
        return resolved is not null && Ask.Speakers.TryGetValue(resolved, out SpeakerMemory? mem) ? mem.Attitude : 0;
    }

    public bool HasAskedTopic(string topic, string? speakerId = null)
    {
        string normalized = NormalizeKeyword(topic);
        if (normalized.Length == 0)
        {
            return false;
        }

        string? resolved = !string.IsNullOrWhiteSpace(speakerId) ? speakerId.Trim() : ResolveSpeakerId(State.PendingAsk);
        return resolved is not null && Ask.Speakers.TryGetValue(resolved, out SpeakerMemory? mem) && mem.AskedTopics.Contains(normalized);
    }

    public bool IsTopicKnown(string topic)
    {
        string normalized = NormalizeKeyword(topic);
        return normalized.Length > 0 && Ask.KnownTopics.Contains(normalized);
    }

    internal void AdjustSpeakerAttitude(string? speakerId, int? delta, int? value)
    {
        string? resolved = !string.IsNullOrWhiteSpace(speakerId) ? speakerId.Trim() : ResolveSpeakerId(State.PendingAsk);
        if (resolved is null)
        {
            return;
        }

        SpeakerMemory mem = Ask.GetOrCreateSpeaker(resolved);
        if (value is int explicitVal)
        {
            mem.Attitude = explicitVal;
        }
        else if (delta is int d)
        {
            mem.Attitude += d;
        }
    }

    internal void UnlockTopic(string topic)
    {
        string trimmed = topic.Trim();
        if (trimmed.Length == 0)
        {
            return;
        }

        Ask.KnownTopics.Add(trimmed);
        if (State.PendingAsk is not null)
        {
            AddDiscoveredKeyword(trimmed);
        }
    }

    /// <summary>Returns the current keyword/topic ask prompt and available starter/discovered chips, or null.</summary>
    public AskFact? AskPrompt()
    {
        if (State.PendingAsk is not Definition ask)
        {
            return null;
        }

        string text = !string.IsNullOrWhiteSpace(Ask.Session?.PromptOverride)
            ? Ask.Session!.PromptOverride!
            : ask.Json.GetProperty("text").GetString()!;
        string? speaker = !string.IsNullOrWhiteSpace(Ask.Session?.SpeakerOverride)
            ? Ask.Session!.SpeakerOverride
            : (ask.Json.TryGetProperty("speaker", out JsonElement spk)
                ? spk.GetString()
                : Ask.ActiveSpeakerName);
        List<string> topics = Ask.Session?.TopicsOverride is not null
            ? [.. Ask.Session.TopicsOverride]
            : AvailableAskTopics(ask);
        return new AskFact(text, speaker, topics);
    }

    private List<ResolvedTopic> AllTopicsOf(Definition ask)
    {
        List<ResolvedTopic> list = [];
        if (ask.Json.TryGetProperty("topics", out JsonElement localTopics) && localTopics.ValueKind == JsonValueKind.Array)
        {
            for (int i = 0; i < localTopics.GetArrayLength(); i++)
            {
                JsonElement topic = localTopics[i];
                JsonElement kws = topic.GetProperty("keywords");
                string primary = kws.GetArrayLength() > 0 ? NormalizeKeyword(kws[0].GetString()!) : "";
                list.Add(new ResolvedTopic(ask, $"$.topics[{i}]", topic, primary));
            }
        }

        if (ask.Json.TryGetProperty("topic_tables", out JsonElement tablesEl) && tablesEl.ValueKind == JsonValueKind.Array)
        {
            for (int ti = 0; ti < tablesEl.GetArrayLength(); ti++)
            {
                Definition table = Rules.Reference(ask, $"$.topic_tables[{ti}]");
                JsonElement tableTopics = table.Json.GetProperty("topics");
                for (int i = 0; i < tableTopics.GetArrayLength(); i++)
                {
                    JsonElement topic = tableTopics[i];
                    JsonElement kws = topic.GetProperty("keywords");
                    string primary = kws.GetArrayLength() > 0 ? NormalizeKeyword(kws[0].GetString()!) : "";
                    list.Add(new ResolvedTopic(table, $"$.topics[{i}]", topic, primary));
                }
            }
        }

        return list;
    }

    private bool IsTopicEligible(ResolvedTopic topic, SpeakerMemory? speakerMemory)
    {
        if (topic.Json.TryGetProperty("once", out JsonElement onceEl)
            && onceEl.ValueKind == JsonValueKind.True
            && speakerMemory is not null
            && topic.PrimaryKeyword.Length > 0
            && speakerMemory.OnceTopics.Contains(topic.PrimaryKeyword))
        {
            return false;
        }

        if (topic.Json.TryGetProperty("when", out _) && !runner.IsTrue(topic.Owner, $"{topic.BasePath}.when"))
        {
            return false;
        }

        if (topic.Json.TryGetProperty("requires", out _) && !runner.IsTrue(topic.Owner, $"{topic.BasePath}.requires"))
        {
            return false;
        }

        return true;
    }

    internal List<string> AvailableAskTopics(Definition ask)
    {
        List<ResolvedTopic> allTopics = AllTopicsOf(ask);
        string? speakerId = ResolveSpeakerId(ask);
        SpeakerMemory? mem = speakerId is not null ? Ask.Speakers.GetValueOrDefault(speakerId) : null;

        // Track which keywords are gated by `once` or `requires` vs eligible so spent `once`
        // topics and unmet `requires` topics disappear from `topics`, while preserving legacy
        // `when`-only chip discovery behavior.
        HashSet<string> gatedKeywords = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> eligibleKeywords = new(StringComparer.OrdinalIgnoreCase);
        foreach (ResolvedTopic topic in allTopics)
        {
            bool hasGate = (topic.Json.TryGetProperty("once", out JsonElement onceEl) && onceEl.ValueKind == JsonValueKind.True)
                || topic.Json.TryGetProperty("requires", out _);
            bool eligible = IsTopicEligible(topic, mem);
            JsonElement kws = topic.Json.GetProperty("keywords");
            for (int k = 0; k < kws.GetArrayLength(); k++)
            {
                string kw = NormalizeKeyword(kws[k].GetString()!);
                if (kw.Length == 0)
                {
                    continue;
                }

                if (hasGate)
                {
                    gatedKeywords.Add(kw);
                }

                if (eligible)
                {
                    eligibleKeywords.Add(kw);
                }
            }
        }

        bool IsAllowedChip(string candidate)
        {
            string norm = NormalizeKeyword(candidate);
            return !gatedKeywords.Contains(norm) || eligibleKeywords.Contains(norm);
        }

        List<string> topics = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        if (ask.Json.TryGetProperty("suggested", out JsonElement suggested))
        {
            foreach (JsonElement item in suggested.EnumerateArray())
            {
                string kw = item.GetString()!.Trim();
                if (kw.Length > 0 && IsAllowedChip(kw) && seen.Add(kw))
                {
                    topics.Add(kw);
                }
            }
        }

        foreach (string discovered in State.DiscoveredAskKeywords)
        {
            if (IsAllowedChip(discovered) && seen.Add(discovered))
            {
                topics.Add(discovered);
            }
        }

        foreach (string known in Ask.KnownTopics.Order(StringComparer.OrdinalIgnoreCase))
        {
            string norm = NormalizeKeyword(known);
            if (eligibleKeywords.Contains(norm) && seen.Add(known))
            {
                topics.Add(known);
            }
        }

        return topics;
    }

    /// <summary>Returns true when <paramref name="rawText"/> directly matches an eligible topic on the active <c>ask</c> node (allowing bare <c>yes</c>/<c>no</c> or topic answers during dialogue).</summary>
    internal bool MatchesActiveTopic(string rawText)
    {
        if (State.PendingAsk is not Definition ask)
        {
            return false;
        }

        string query = NormalizeKeyword(rawText);
        if (query.Length == 0)
        {
            return false;
        }

        string? speakerId = ResolveSpeakerId(ask);
        SpeakerMemory? speakerMem = speakerId is not null ? Ask.Speakers.GetValueOrDefault(speakerId) : null;
        return MatchTopic(AllTopicsOf(ask), speakerMem, query) is not null;
    }

    private string? TryStripActiveSpeakerPrefix(Definition ask, string rawText)
    {
        string trimmed = rawText.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        List<string> candidates = [];
        if (ask.Json.TryGetProperty("speaker", out JsonElement spkEl) && spkEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(spkEl.GetString()))
        {
            candidates.Add(spkEl.GetString()!.Trim());
        }

        if (!string.IsNullOrWhiteSpace(Ask.ActiveSpeakerName))
        {
            candidates.Add(Ask.ActiveSpeakerName!.Trim());
        }

        if (!string.IsNullOrWhiteSpace(Ask.ActiveSpeakerId))
        {
            candidates.Add(Ask.ActiveSpeakerId!.Trim());
        }

        foreach (string speaker in candidates.OrderByDescending(s => s.Length))
        {
            if (trimmed.Length > speaker.Length
                && trimmed.StartsWith(speaker, StringComparison.OrdinalIgnoreCase)
                && char.IsWhiteSpace(trimmed[speaker.Length]))
            {
                string rest = trimmed[speaker.Length..].TrimStart();
                if (rest.StartsWith("about ", StringComparison.OrdinalIgnoreCase))
                {
                    rest = rest[6..].TrimStart();
                }

                if (rest.Length > 0)
                {
                    return rest;
                }
            }
        }

        return null;
    }

    internal void OpenAsk(Definition ask, List<PlayFact> facts)
    {
        bool fromSpeakerInteraction = IsInSpeakerInteraction;
        string? previousSpeaker = ResolveSpeakerId(State.PendingAsk);
        State.PendingAsk = ask;
        State.DiscoveredAskKeywords.Clear();
        if (!fromSpeakerInteraction)
        {
            Ask.ActiveCharacterId = null;
        }

        if (ask.Json.TryGetProperty("speaker_id", out JsonElement sidEl) && sidEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(sidEl.GetString()))
        {
            string sid = sidEl.GetString()!.Trim();
            if (!string.Equals(Ask.ActiveSpeakerId, sid, StringComparison.Ordinal))
            {
                string spkName = ask.Json.TryGetProperty("speaker", out JsonElement spk) && spk.ValueKind == JsonValueKind.String ? spk.GetString()! : sid;
                SetActiveSpeaker(sid, spkName, State.Characters.AllCharacters.Find(sid)?.Id ?? Ask.ActiveCharacterId, faction: null, roamingPartyId: null, State.Area, State.ElapsedSteps);
            }
        }
        else if (!fromSpeakerInteraction && ask.Json.TryGetProperty("speaker", out JsonElement standaloneSpk) && standaloneSpk.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(standaloneSpk.GetString()))
        {
            string spkName = standaloneSpk.GetString()!.Trim();
            if (!string.Equals(Ask.ActiveSpeakerId, spkName, StringComparison.Ordinal))
            {
                SetActiveSpeaker(spkName, spkName, character: null, faction: null, roamingPartyId: null, State.Area, State.ElapsedSteps);
            }
        }

        string? resolvedSpeaker = ResolveSpeakerId(ask);
        bool keepSession = fromSpeakerInteraction
            && Ask.Session is not null
            && (string.IsNullOrEmpty(Ask.Session.SpeakerId)
                || string.Equals(Ask.Session.SpeakerId, resolvedSpeaker, StringComparison.Ordinal)
                || string.Equals(previousSpeaker, resolvedSpeaker, StringComparison.Ordinal));
        if (keepSession)
        {
            Ask.Session!.EventId = ask.QualifiedId;
            Ask.Session.SpeakerId = resolvedSpeaker;
        }
        else
        {
            Ask.Session = new DialogueSession
            {
                EventId = ask.QualifiedId,
                SpeakerId = resolvedSpeaker,
            };
        }

        string text = ask.Json.GetProperty("text").GetString()!;
        DiscoverKeywordsFromText(ask, text);
        facts.Add(AskPrompt()!);
    }

    internal void AskTopic(string rawKeyword, DiceRoller dice, List<PlayFact> facts, string? parsedKeyword = null)
    {
        if (State.PendingAsk is not Definition ask)
        {
            facts.Add(new RefusedFact("you are not in a conversation right now. Use `talk <name|dir>` first, then `ask <topic>`."));
            return;
        }

        string query = NormalizeKeyword(rawKeyword);
        if (query.Length == 0)
        {
            facts.Add(new RefusedFact("ask what? Use `ask <topic>`, `topics`, or `bye`."));
            return;
        }

        if (string.Equals(query, "bye", StringComparison.OrdinalIgnoreCase))
        {
            LeaveAsk(dice, facts);
            return;
        }

        if (TryHandleDialogueInputHook(ask, rawKeyword, query, dice, facts))
        {
            return;
        }

        string legacyRaw = parsedKeyword ?? rawKeyword;
        string legacyQuery = NormalizeKeyword(legacyRaw);
        if (legacyQuery.Length > 0)
        {
            query = legacyQuery;
        }

        string? speakerId = ResolveSpeakerId(ask);
        SpeakerMemory? speakerMem = speakerId is not null ? Ask.GetOrCreateSpeaker(speakerId) : null;
        List<ResolvedTopic> allTopics = AllTopicsOf(ask);
        ResolvedTopic? matchedTopic = MatchTopic(allTopics, speakerMem, query);
        if (matchedTopic is null && TryStripActiveSpeakerPrefix(ask, legacyRaw) is string strippedQuery)
        {
            string strippedNorm = NormalizeKeyword(strippedQuery);
            if (strippedNorm.Length > 0)
            {
                if (string.Equals(strippedNorm, "bye", StringComparison.OrdinalIgnoreCase))
                {
                    LeaveAsk(dice, facts);
                    return;
                }

                ResolvedTopic? strippedMatch = MatchTopic(allTopics, speakerMem, strippedNorm);
                if (strippedMatch is not null)
                {
                    query = strippedNorm;
                    matchedTopic = strippedMatch;
                }
            }
        }

        Definition areaBefore = State.Area;
        int factStart = facts.Count;
        bool exitAfter = false;
        Definition? nextEvent = null;

        if (matchedTopic is ResolvedTopic matched)
        {
            bool firstTime = speakerMem is null
                || matched.PrimaryKeyword.Length == 0
                || !speakerMem.AskedTopics.Contains(matched.PrimaryKeyword);
            if (speakerMem is not null && matched.PrimaryKeyword.Length > 0)
            {
                speakerMem.AskedTopics.Add(matched.PrimaryKeyword);
                if (matched.Json.TryGetProperty("once", out JsonElement onceEl) && onceEl.ValueKind == JsonValueKind.True)
                {
                    speakerMem.OnceTopics.Add(matched.PrimaryKeyword);
                }

                if (matched.Json.TryGetProperty("attitude_delta", out JsonElement deltaEl) && deltaEl.TryGetInt32(out int delta))
                {
                    speakerMem.Attitude += delta;
                }
            }

            exitAfter = matched.Json.TryGetProperty("exit", out JsonElement exitEl) && exitEl.GetBoolean();
            if (matched.Json.TryGetProperty("text", out JsonElement replyEl))
            {
                string reply = replyEl.GetString()!;
                facts.Add(new TextFact(reply));
                DiscoverKeywordsFromText(ask, reply);
            }

            if (matched.Json.TryGetProperty("unlocks", out JsonElement unlocksEl))
            {
                foreach (JsonElement kw in unlocksEl.EnumerateArray())
                {
                    string unlocked = kw.GetString()!.Trim();
                    if (unlocked.Length > 0)
                    {
                        Ask.KnownTopics.Add(unlocked);
                        AddDiscoveredKeyword(unlocked);
                    }
                }
            }

            string tableId = matched.Owner.Type == DefinitionTypes.TopicTable ? matched.Owner.QualifiedId : "";
            runner.RaiseDialogueTopicAsked(
                speakerId ?? "",
                matched.PrimaryKeyword,
                query,
                tableId,
                speakerMem?.Attitude ?? 0,
                firstTime,
                dice,
                facts);

            if (matched.Json.TryGetProperty("next", out _))
            {
                nextEvent = Rules.Reference(matched.Owner, $"{matched.BasePath}.next");
            }
        }
        else
        {
            string fallback = ask.Json.TryGetProperty("default_text", out JsonElement defText)
                ? defText.GetString()!
                : "I know nothing of that.";
            facts.Add(new TextFact(fallback));
            DiscoverKeywordsFromText(ask, fallback);
            if (ask.Json.TryGetProperty("default_next", out _))
            {
                nextEvent = Rules.Reference(ask, "$.default_next");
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

            return;
        }

        if (nextEvent is not null)
        {
            State.PendingAsk = null;
            RunInSpeakerInteraction(() => runner.Chain.Run(nextEvent, dice, facts));
            bool reopens = runner.ReopenAfterActivity(ask);
            if (reopens || (!State.Ended && !runner.IsAwaitingInput() && State.Area == areaBefore))
            {
                for (int i = factStart; i < facts.Count; i++)
                {
                    if (facts[i] is TextFact tf)
                    {
                        DiscoverKeywordsFromText(ask, tf.Text);
                    }
                }

                State.PendingAsk = reopens ? null : ask;
            }
            else if (State.PendingAsk is null)
            {
                State.DiscoveredAskKeywords.Clear();
                if (!Ask.SpeakerBoundWait)
                {
                    Ask.Session = null;
                }
            }
        }
    }

    private ResolvedTopic? MatchTopic(List<ResolvedTopic> allTopics, SpeakerMemory? speakerMem, string query)
    {
        // 1. Exact keyword match (highest precedence).
        foreach (ResolvedTopic topic in allTopics)
        {
            if (!IsTopicEligible(topic, speakerMem))
            {
                continue;
            }

            foreach (JsonElement kw in topic.Json.GetProperty("keywords").EnumerateArray())
            {
                if (string.Equals(NormalizeKeyword(kw.GetString()!), query, StringComparison.OrdinalIgnoreCase))
                {
                    return topic;
                }
            }
        }

        // 2. Full-topic prefix match (U4 strncasecmp(topic, input, strlen(topic)):
        //    input starts with the full keyword, e.g. "name please" -> "name", "job hunting" -> "job",
        //    while "nam" does not match "name"). Longest matching keyword wins.
        ResolvedTopic? bestPrefix = null;
        int bestPrefixLen = 0;
        foreach (ResolvedTopic topic in allTopics)
        {
            if (!IsTopicEligible(topic, speakerMem))
            {
                continue;
            }

            foreach (JsonElement kwEl in topic.Json.GetProperty("keywords").EnumerateArray())
            {
                string kw = NormalizeKeyword(kwEl.GetString()!);
                if (kw.Length > bestPrefixLen && query.StartsWith(kw, StringComparison.OrdinalIgnoreCase))
                {
                    bestPrefix = topic;
                    bestPrefixLen = kw.Length;
                }
            }
        }

        if (bestPrefix is not null)
        {
            return bestPrefix;
        }

        // 3. 4+ character canonical first-word prefix shortcut (e.g. "heal" / "heal me" -> "health",
        //    while 3-char "nam" stays unresolved).
        int space = query.IndexOf(' ');
        string firstWord = space > 0 ? query[..space] : query;
        if (firstWord.Length >= 4)
        {
            foreach (ResolvedTopic topic in allTopics)
            {
                if (!IsTopicEligible(topic, speakerMem))
                {
                    continue;
                }

                foreach (JsonElement kwEl in topic.Json.GetProperty("keywords").EnumerateArray())
                {
                    string kw = NormalizeKeyword(kwEl.GetString()!);
                    if (kw.Length > firstWord.Length && kw.StartsWith(firstWord, StringComparison.OrdinalIgnoreCase))
                    {
                        return topic;
                    }
                }
            }
        }

        return null;
    }

    internal void LeaveAsk(DiceRoller dice, List<PlayFact> facts)
    {
        if (State.PendingAsk is null && State.PendingPrompt is not null)
        {
            runner.Choices.CancelPrompt(dice, facts);
            return;
        }

        if (State.PendingAsk is not Definition ask)
        {
            facts.Add(new RefusedFact("you are not in a conversation right now. Use `talk <name|dir>` first, then `ask <topic>`."));
            return;
        }

        State.PendingAsk = null;
        State.DiscoveredAskKeywords.Clear();
        Ask.Session = null;
        Ask.SpeakerBoundWait = false;

        if (ask.Json.TryGetProperty("bye_text", out JsonElement byeText))
        {
            facts.Add(new TextFact(byeText.GetString()!));
        }
        else
        {
            facts.Add(new TextFact("Farewell."));
        }

        if (ask.Json.TryGetProperty("bye_next", out _))
        {
            RunInSpeakerInteraction(() => runner.Chain.Run(Rules.Reference(ask, "$.bye_next"), dice, facts));
        }
    }

    /// <summary>Opens a conversation or prompt again after an activity begun from it, unless the party is elsewhere or busy.</summary>
    internal void Reopen(Definition talk, Definition area)
    {
        Ask.Reopens = false;
        if (State.Ended || runner.IsAwaitingInput() || State.Area != area)
        {
            State.DiscoveredAskKeywords.Clear();
            Ask.SpeakerBoundWait = false;
            if (State.PendingAsk is null)
            {
                Ask.Session = null;
            }
        }
        else if (talk.Json.GetProperty("kind").GetString() == "ask")
        {
            State.PendingAsk = talk;
        }
        else
        {
            State.PendingPrompt = talk;
        }
    }

    internal void ListTopics(List<PlayFact> facts)
    {
        if (State.PendingAsk is Definition ask)
        {
            List<string> available = Ask.Session?.TopicsOverride is not null
                ? [.. Ask.Session.TopicsOverride]
                : AvailableAskTopics(ask);
            string? speakerId = ResolveSpeakerId(ask);
            SpeakerMemory? mem = speakerId is not null ? Ask.Speakers.GetValueOrDefault(speakerId) : null;
            if (available.Count == 0)
            {
                facts.Add(new TextFact("No suggested topics available right now."));
                return;
            }

            IEnumerable<string> formatted = available.Select(t =>
                mem is not null && mem.AskedTopics.Contains(NormalizeKeyword(t))
                    ? $"{t} (asked)"
                    : t);
            facts.Add(new TextFact($"Topics: {string.Join(", ", formatted)}."));
            return;
        }

        if (Ask.KnownTopics.Count == 0)
        {
            facts.Add(new TextFact("You have no known dialogue topics yet."));
            return;
        }

        facts.Add(new TextFact($"Known topics: {string.Join(", ", Ask.KnownTopics.Order(StringComparer.OrdinalIgnoreCase))}."));
    }

    internal JsonNode ProjectDialogue()
    {
        string? speakerId = ResolveSpeakerId(State.PendingAsk);
        SpeakerMemory? activeMem = speakerId is not null ? Ask.Speakers.GetValueOrDefault(speakerId) : null;
        JsonObject speakersObj = [];
        foreach ((string id, SpeakerMemory mem) in Ask.Speakers.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            speakersObj[id] = new JsonObject
            {
                ["attitude"] = mem.Attitude,
                ["meetings"] = mem.Meetings,
                ["last_area"] = mem.LastArea,
                ["last_step"] = mem.LastStep,
                ["asked_topics"] = new JsonArray(mem.AskedTopics.Order(StringComparer.OrdinalIgnoreCase).Select(t => (JsonNode)t).ToArray()),
                ["once_topics"] = new JsonArray(mem.OnceTopics.Order(StringComparer.OrdinalIgnoreCase).Select(t => (JsonNode)t).ToArray()),
                ["data"] = ScalarMapToJsonObject(mem.Data),
            };
        }

        JsonObject? sessionNode = Ask.Session is DialogueSession sess
            ? new JsonObject
            {
                ["event_id"] = sess.EventId,
                ["turn"] = sess.Turn,
                ["speaker"] = sess.SpeakerOverride,
                ["prompt"] = sess.PromptOverride,
                ["topics"] = sess.TopicsOverride is not null ? new JsonArray(sess.TopicsOverride.Select(t => (JsonNode)t).ToArray()) : null,
                ["data"] = ScalarMapToJsonObject(sess.Data),
            }
            : null;

        return new JsonObject
        {
            ["speaker_id"] = speakerId,
            ["speaker_name"] = Ask.ActiveSpeakerName,
            ["faction"] = Ask.ActiveSpeakerFaction,
            ["roaming_party_id"] = Ask.ActiveRoamingPartyId,
            ["attitude"] = activeMem?.Attitude ?? 0,
            ["known_topics"] = new JsonArray(Ask.KnownTopics.Order(StringComparer.OrdinalIgnoreCase).Select(t => (JsonNode)t).ToArray()),
            ["asked_topics"] = activeMem is not null
                ? new JsonArray(activeMem.AskedTopics.Order(StringComparer.OrdinalIgnoreCase).Select(t => (JsonNode)t).ToArray())
                : new JsonArray(),
            ["session"] = sessionNode,
            ["speakers"] = speakersObj,
        };
    }

    internal void DiscoverKeywordsFromText(Definition ask, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        // Build lookup of canonical primary keyword for every declared topic keyword/alias.
        Dictionary<string, string> canonical = new(StringComparer.OrdinalIgnoreCase);
        foreach (ResolvedTopic resolved in AllTopicsOf(ask))
        {
            JsonElement kws = resolved.Json.GetProperty("keywords");
            if (kws.GetArrayLength() == 0)
            {
                continue;
            }

            string primary = kws[0].GetString()!.Trim();
            foreach (JsonElement kw in kws.EnumerateArray())
            {
                string key = NormalizeKeyword(kw.GetString()!);
                if (key.Length > 0 && !canonical.ContainsKey(key))
                {
                    canonical[key] = primary;
                }
            }
        }

        // 1. Explicit [bracketed] highlights unlock immediately (normalized to primary if matching a topic).
        foreach (Match match in BracketTopicPattern.Matches(text))
        {
            string raw = NormalizeKeyword(match.Groups[1].Value);
            if (raw.Length == 0)
            {
                continue;
            }

            string discovered = canonical.TryGetValue(raw, out string? primary) ? primary : raw;
            Ask.KnownTopics.Add(discovered);
            AddDiscoveredKeyword(discovered);
        }

        // 2. Whole-word mentions of any topic keyword/alias unlock its primary keyword.
        foreach ((string kw, string primary) in canonical)
        {
            if (AreaObjects.ContainsWholePhrase(text, kw))
            {
                AddDiscoveredKeyword(primary);
            }
        }
    }

    internal void AddDiscoveredKeyword(string keyword)
    {
        string trimmed = keyword.Trim();
        if (trimmed.Length == 0)
        {
            return;
        }

        if (!State.DiscoveredAskKeywords.Any(existing => string.Equals(existing, trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            State.DiscoveredAskKeywords.Add(trimmed);
        }
    }

    internal static string NormalizeKeyword(string text)
    {
        return text.Trim().Trim('.', ',', '!', '?', ':', ';', '"', '\'', '[', ']');
    }
}
