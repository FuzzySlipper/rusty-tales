using System.Text.Json;
using System.Text.RegularExpressions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Campaigns;

/// <summary>An active named NPC currently present on an area map.</summary>
public sealed record ActiveActor(
    string Id,
    string Name,
    int X,
    int Y,
    Definition Sprite,
    string Movement,
    Definition Event,
    int Index);

public sealed partial class CampaignRunner
{
    private static readonly Regex BracketTopicPattern = new(@"\[([^\[\]]{1,40})\]", RegexOptions.Compiled);

    /// <summary>Returns all currently active actors in <paramref name="area"/> (or the current area when omitted).</summary>
    public IReadOnlyList<ActiveActor> ActorsInArea(Definition? area = null)
    {
        Definition targetArea = area ?? _state.Area;
        if (!targetArea.Json.TryGetProperty("actors", out JsonElement actorsEl))
        {
            return [];
        }

        List<ActiveActor> list = [];
        int index = 0;
        foreach (JsonElement actor in actorsEl.EnumerateArray())
        {
            string path = $"$.actors[{index}]";
            if (actor.TryGetProperty("when", out _) && !IsTrue(targetArea, $"{path}.when"))
            {
                index++;
                continue;
            }

            string id = actor.GetProperty("id").GetString()!;
            string name = actor.GetProperty("name").GetString()!;
            JsonElement at = actor.GetProperty("at");
            (int x, int y) = _state.ActorPositionOf(targetArea, id, at[0].GetInt32(), at[1].GetInt32());
            Definition sprite = _rules.Reference(targetArea, $"{path}.sprite");
            string movement = actor.TryGetProperty("movement", out JsonElement moveEl)
                ? moveEl.GetString()!
                : "still";
            string eventField = actor.TryGetProperty("event", out _) ? "event" : "scene";
            Definition evt = _rules.Reference(targetArea, $"{path}.{eventField}");
            list.Add(new ActiveActor(id, name, x, y, sprite, movement, evt, index));
            index++;
        }

        return list;
    }

    /// <summary>Returns active actors adjacent to the party in the current area, along with the facing direction toward each.</summary>
    public IReadOnlyList<(ActiveActor Actor, Facing Direction)> AdjacentActors()
    {
        IReadOnlyList<ActiveActor> actors = ActorsInArea();
        if (actors.Count == 0)
        {
            return [];
        }

        AreaMap map = Map(_state.Area);
        List<(ActiveActor Actor, Facing Direction)> nearby = [];
        foreach (Facing dir in Enum.GetValues<Facing>())
        {
            (int nx, int ny) = map.StepFrom(_state.X, _state.Y, dir);
            if (!map.Contains(nx, ny))
            {
                continue;
            }

            foreach (ActiveActor actor in actors)
            {
                if (actor.X == nx && actor.Y == ny)
                {
                    nearby.Add((actor, dir));
                }
            }
        }

        return nearby;
    }

    private ActiveActor? ActorAt(Definition area, int x, int y)
    {
        foreach (ActiveActor actor in ActorsInArea(area))
        {
            if (actor.X == x && actor.Y == y)
            {
                return actor;
            }
        }

        return null;
    }

    /// <summary>Advances wandering actors in the current area deterministically by up to one cardinal step.</summary>
    private void StepWanderingActors(DiceRoller dice)
    {
        IReadOnlyList<ActiveActor> actors = ActorsInArea();
        if (actors.Count == 0)
        {
            return;
        }

        AreaMap map = Map(_state.Area);
        _rules.AreaTilemaps.TryGetValue(_state.Area, out ResolvedTilemap? tilemap);
        HashSet<(int X, int Y)> occupied = actors.Select(a => (a.X, a.Y)).ToHashSet();
        occupied.Add((_state.X, _state.Y));

        foreach (ActiveActor actor in actors)
        {
            if (actor.Movement != "wander")
            {
                continue;
            }

            // Roll 1..5: 5 stays put, 1..4 attempts N/E/S/W.
            int choice = (int)dice.Roll(1, 5);
            if (choice == 5)
            {
                continue;
            }

            Facing dir = (Facing)(choice - 1);
            Edge edge = map.EdgeOf(actor.X, actor.Y, dir);
            if (edge != Edge.Open)
            {
                continue;
            }

            (int nx, int ny) = map.StepFrom(actor.X, actor.Y, dir);
            if (!map.Contains(nx, ny) || occupied.Contains((nx, ny)))
            {
                continue;
            }

            // Never step onto doors, tile on_step triggers/exits, or authored cell events so actors do not block exits or triggers.
            if (tilemap is not null && (tilemap.HasDoorTile(nx, ny) || HasTileStepTrigger(tilemap, nx, ny)))
            {
                continue;
            }

            if (CellOf(_state.Area, nx, ny) is (JsonElement cell, _) && cell.TryGetProperty("event", out _))
            {
                continue;
            }

            occupied.Remove((actor.X, actor.Y));
            occupied.Add((nx, ny));
            _state.SetActorPosition(_state.Area, actor.Id, nx, ny);
        }
    }

    private static bool HasTileStepTrigger(ResolvedTilemap tilemap, int x, int y)
    {
        if (!tilemap.Tileset.HasStepEffects)
        {
            return false;
        }

        for (int i = 0; i < tilemap.Layers.Count; i++)
        {
            ResolvedTile tile = tilemap.Layers[i].At(x, y);
            if (tile.Frame >= 0
                && tilemap.Tileset.Tiles.TryGetValue(tile.Glyph, out TileGlyph? glyph)
                && glyph.OnStepPath is not null)
            {
                return true;
            }
        }

        return false;
    }

    private void Talk(string? target, DiceRoller dice, List<PlayFact> facts)
    {
        IReadOnlyList<(ActiveActor Actor, Facing Direction)> adjacent = AdjacentActors();

        if (string.IsNullOrWhiteSpace(target))
        {
            if (adjacent.Count == 0)
            {
                facts.Add(new RefusedFact("there is no one adjacent to talk to."));
                return;
            }

            if (adjacent.Count == 1)
            {
                BeginTalk(adjacent[0].Actor, adjacent[0].Direction, dice, facts);
                return;
            }

            foreach ((ActiveActor actor, Facing dir) in adjacent)
            {
                if (dir == _state.Facing)
                {
                    BeginTalk(actor, dir, dice, facts);
                    return;
                }
            }

            string options = string.Join(", ", adjacent.Select(entry => $"{entry.Actor.Name} ({Facings.Name(entry.Direction)})"));
            facts.Add(new RefusedFact($"several people are nearby: {options}. Use `talk <direction>` or `talk <name>`."));
            return;
        }

        string trimmed = target.Trim();
        if (Facings.TryParse(trimmed.ToLowerInvariant(), out Facing requestedDir))
        {
            foreach ((ActiveActor actor, Facing dir) in adjacent)
            {
                if (dir == requestedDir)
                {
                    BeginTalk(actor, dir, dice, facts);
                    return;
                }
            }

            facts.Add(new RefusedFact($"there is no one {Facings.Name(requestedDir)} to talk to."));
            return;
        }

        foreach ((ActiveActor actor, Facing dir) in adjacent)
        {
            if (string.Equals(actor.Id, trimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(actor.Name, trimmed, StringComparison.OrdinalIgnoreCase)
                || actor.Name.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                BeginTalk(actor, dir, dice, facts);
                return;
            }
        }

        foreach (ActiveActor actor in ActorsInArea())
        {
            if (string.Equals(actor.Id, trimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(actor.Name, trimmed, StringComparison.OrdinalIgnoreCase)
                || actor.Name.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                facts.Add(new RefusedFact($"{actor.Name} is too far away; move adjacent to talk."));
                return;
            }
        }

        facts.Add(new RefusedFact($"there is no one named '{trimmed}' nearby."));
    }

    private void BeginTalk(ActiveActor actor, Facing direction, DiceRoller dice, List<PlayFact> facts)
    {
        _state.Facing = direction;
        RunChain(actor.Event, dice, facts);
    }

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
            facts.Add(new RefusedFact("you are not in a conversation right now."));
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
            facts.Add(new RefusedFact("you are not in a conversation right now."));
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

    private void DiscoverKeywordsFromText(Definition ask, string text)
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
            if (ContainsWholePhrase(text, kw))
            {
                AddDiscoveredKeyword(primary);
            }
        }
    }

    private void AddDiscoveredKeyword(string keyword)
    {
        string trimmed = keyword.Trim();
        if (trimmed.Length == 0)
        {
            return;
        }

        if (!_state.DiscoveredAskKeywords.Any(existing => string.Equals(existing, trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            _state.DiscoveredAskKeywords.Add(trimmed);
        }
    }

    private static string NormalizeKeyword(string text)
    {
        return text.Trim().Trim('.', ',', '!', '?', ':', ';', '"', '\'', '[', ']');
    }

    private static bool ContainsWholePhrase(string text, string phrase)
    {
        int start = 0;
        while ((start = text.IndexOf(phrase, start, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool leftOk = start == 0 || !char.IsLetterOrDigit(text[start - 1]);
            int end = start + phrase.Length;
            bool rightOk = end >= text.Length || !char.IsLetterOrDigit(text[end]);
            if (leftOk && rightOk)
            {
                return true;
            }

            start = end;
        }

        return false;
    }
}
