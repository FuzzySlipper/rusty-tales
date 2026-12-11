using System.Text.Json;
using System.Text.RegularExpressions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Grids;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    /// <summary>Returns the current keyword/topic ask prompt and available starter/discovered chips, or null.</summary>
    public AskFact? AskPrompt()
    {
        if (_state.PendingAsk is not Definition ask)
        {
            return null;
        }

        string text = ask.Json.GetProperty("text").GetString()!;
        string? speaker = ask.Json.TryGetProperty("speaker", out JsonElement spk) ? spk.GetString() : null;
        return new AskFact(text, speaker, AvailableAskTopics(ask));
    }

    private List<string> AvailableAskTopics(Definition ask)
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

        foreach (string discovered in _state.DiscoveredAskKeywords)
        {
            if (seen.Add(discovered))
            {
                topics.Add(discovered);
            }
        }

        return topics;
    }

    private void OpenAsk(Definition ask, List<PlayFact> facts)
    {
        _state.PendingAsk = ask;
        _state.DiscoveredAskKeywords.Clear();
        string text = ask.Json.GetProperty("text").GetString()!;
        DiscoverKeywordsFromText(ask, text);
        facts.Add(AskPrompt()!);
    }

    private void AskTopic(string rawKeyword, DiceRoller dice, List<PlayFact> facts)
    {
        if (_state.PendingAsk is not Definition ask)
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
            if (topic.TryGetProperty("when", out _) && !IsTrue(ask, $"$.topics[{i}].when"))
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

        Definition areaBefore = _state.Area;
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
                nextEvent = _rules.Reference(ask, $"$.topics[{matchedIndex}].next");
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
                nextEvent = _rules.Reference(ask, "$.default_next");
            }
        }

        if (exitAfter)
        {
            _state.PendingAsk = null;
            _state.DiscoveredAskKeywords.Clear();
            if (nextEvent is not null)
            {
                RunChain(nextEvent, dice, facts);
            }

            return;
        }

        if (nextEvent is not null)
        {
            _state.PendingAsk = null;
            RunChain(nextEvent, dice, facts);
            if (!_state.Ended && !IsAwaitingInput() && _state.Area == areaBefore)
            {
                for (int i = factStart; i < facts.Count; i++)
                {
                    if (facts[i] is TextFact tf)
                    {
                        DiscoverKeywordsFromText(ask, tf.Text);
                    }
                }

                _state.PendingAsk = ask;
            }
            else if (_state.PendingAsk is null)
            {
                _state.DiscoveredAskKeywords.Clear();
            }
        }
    }

    private void LeaveAsk(DiceRoller dice, List<PlayFact> facts)
    {
        if (_state.PendingAsk is not Definition ask)
        {
            facts.Add(new RefusedFact("you are not in a conversation right now. Use `talk <name|dir>` first, then `ask <topic>`."));
            return;
        }

        _state.PendingAsk = null;
        _state.DiscoveredAskKeywords.Clear();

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
            RunChain(_rules.Reference(ask, "$.bye_next"), dice, facts);
        }
    }
}
