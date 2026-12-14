using RustyTales.Core.Rules;
using RustyTales.Core.Campaigns;
using System.Text.Json;
using System.Text.RegularExpressions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Grids;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

/// <summary>The ask event kind: a conversation that waits for <c>ask &lt;topic&gt;</c> or <c>bye</c>, its topics and what each says.</summary>
public sealed class Asking(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    private static readonly Regex BracketTopicPattern = new(@"\[([^\[\]]{1,40})\]", RegexOptions.Compiled);

    /// <summary>Returns the current keyword/topic ask prompt and available starter/discovered chips, or null.</summary>
    public AskFact? AskPrompt()
    {
        if (State.PendingAsk is not Definition ask)
        {
            return null;
        }

        string text = ask.Json.GetProperty("text").GetString()!;
        string? speaker = ask.Json.TryGetProperty("speaker", out JsonElement spk) ? spk.GetString() : null;
        return new AskFact(text, speaker, AvailableAskTopics(ask));
    }

    internal List<string> AvailableAskTopics(Definition ask)
    {
        List<string> topics = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        if (ask.Json.TryGetProperty("suggested", out JsonElement suggested))
        {
            foreach (JsonElement item in suggested.EnumerateArray())
            {
                string kw = item.GetString()!.Trim();
                if (kw.Length > 0 && seen.Add(kw))
                {
                    topics.Add(kw);
                }
            }
        }

        foreach (string discovered in State.DiscoveredAskKeywords)
        {
            if (seen.Add(discovered))
            {
                topics.Add(discovered);
            }
        }

        return topics;
    }

    internal void OpenAsk(Definition ask, List<PlayFact> facts)
    {
        State.PendingAsk = ask;
        State.DiscoveredAskKeywords.Clear();
        string text = ask.Json.GetProperty("text").GetString()!;
        DiscoverKeywordsFromText(ask, text);
        facts.Add(AskPrompt()!);
    }

    internal void AskTopic(string rawKeyword, DiceRoller dice, List<PlayFact> facts)
    {
        if (State.PendingAsk is not Definition ask)
        {
            facts.Add(new RefusedFact("you are not in a conversation right now. Use `talk <name|dir>` first, then `ask <topic>`."));
            return;
        }

        string query = NormalizeKeyword(rawKeyword);
        if (query.Length == 0)
        {
            facts.Add(new RefusedFact("ask what? Use `ask <topic>` or `bye`."));
            return;
        }

        if (string.Equals(query, "bye", StringComparison.OrdinalIgnoreCase))
        {
            LeaveAsk(dice, facts);
            return;
        }

        JsonElement topicsEl = ask.Json.GetProperty("topics");
        JsonElement? matchedTopic = null;
        int matchedIndex = -1;
        for (int i = 0; i < topicsEl.GetArrayLength(); i++)
        {
            JsonElement topic = topicsEl[i];
            if (topic.TryGetProperty("when", out _) && !runner.IsTrue(ask, $"$.topics[{i}].when"))
            {
                continue;
            }

            bool keywordMatch = false;
            foreach (JsonElement kw in topic.GetProperty("keywords").EnumerateArray())
            {
                if (string.Equals(NormalizeKeyword(kw.GetString()!), query, StringComparison.OrdinalIgnoreCase))
                {
                    keywordMatch = true;
                    break;
                }
            }

            if (keywordMatch)
            {
                matchedTopic = topic;
                matchedIndex = i;
                break;
            }
        }

        Definition areaBefore = State.Area;
        int factStart = facts.Count;
        bool exitAfter = false;
        Definition? nextEvent = null;

        if (matchedTopic is JsonElement matched)
        {
            exitAfter = matched.TryGetProperty("exit", out JsonElement exitEl) && exitEl.GetBoolean();
            if (matched.TryGetProperty("text", out JsonElement replyEl))
            {
                string reply = replyEl.GetString()!;
                facts.Add(new TextFact(reply));
                DiscoverKeywordsFromText(ask, reply);
            }

            if (matched.TryGetProperty("unlocks", out JsonElement unlocksEl))
            {
                foreach (JsonElement kw in unlocksEl.EnumerateArray())
                {
                    AddDiscoveredKeyword(kw.GetString()!);
                }
            }

            if (matched.TryGetProperty("next", out _))
            {
                nextEvent = Rules.Reference(ask, $"$.topics[{matchedIndex}].next");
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
                runner.Chain.Run(nextEvent, dice, facts);
            }

            return;
        }

        if (nextEvent is not null)
        {
            State.PendingAsk = null;
            runner.Chain.Run(nextEvent, dice, facts);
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
            }
            else if (State.PendingAsk is null)
            {
                State.DiscoveredAskKeywords.Clear();
            }
        }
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
            runner.Chain.Run(Rules.Reference(ask, "$.bye_next"), dice, facts);
        }
    }
    internal void DiscoverKeywordsFromText(Definition ask, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        // Build lookup of canonical primary keyword for every declared topic keyword/alias.
        Dictionary<string, string> canonical = new(StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement topic in ask.Json.GetProperty("topics").EnumerateArray())
        {
            JsonElement kws = topic.GetProperty("keywords");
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

            AddDiscoveredKeyword(canonical.TryGetValue(raw, out string? primary) ? primary : raw);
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
