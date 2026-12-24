using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Persistence;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;
using RustyTales.Game.Presentation;
using RustyTales.Inference;
using RustyTales.Presentation.Scene;

namespace RustyTales.Game;

/// <summary>
/// Turns Engine input into <see cref="GameSession"/> commands. Input is the
/// declared <c>tales.command</c> intent, whose <c>tales.command.v1</c>
/// payload the DOM claims (an object with an <c>action</c> and its fields),
/// plus key-mapped digital intents for moving and choosing. Payloads come
/// from the page, so every field is checked here, once.
/// </summary>
/// <summary>What became of one player's action at a hosted table, and what to tell them.</summary>
internal sealed record ActionReply(bool Accepted, string? Message);

internal static class GameCommands
{
    public const string CommandIntent = "tales.command";
    public const string CommandContract = "tales.command.v1";
    public const string DefaultSlot = "slot-1";

    /// <summary>Key-mapped intents and the play command each one runs.</summary>
    public static IReadOnlyDictionary<string, string> KeyCommands { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["party.forward"] = "forward",
        ["party.back"] = "back",
        ["party.left"] = "left",
        ["party.right"] = "right",
        ["party.around"] = "around",
        ["party.look"] = "look",
        ["menu.choose-1"] = "choose 1",
        ["menu.choose-2"] = "choose 2",
        ["menu.choose-3"] = "choose 3",
        ["menu.choose-4"] = "choose 4",
        ["menu.choose-5"] = "choose 5",
        ["menu.choose-6"] = "choose 6",
        ["menu.choose-7"] = "choose 7",
        ["menu.choose-8"] = "choose 8",
        ["menu.choose-9"] = "choose 9",
    };

    /// <summary>The key intent that opens the inventory on the first member, or closes it.</summary>
    public const string InventoryIntent = "party.inventory";

    /// <summary>The key intent that continues past a fight on the combat screen.</summary>
    public const string ContinueIntent = "combat.continue";

    /// <summary>The key intent that skips an active cutscene video.</summary>
    public const string SkipVideoIntent = "video.skip";

    /// <summary>Applies one input event; returns whether the session may have changed.</summary>
    public static bool Apply(GameSession session, IEngineContext engine, in ProductInputEvent input, SceneView? view = null)
    {
        string intent = Encoding.UTF8.GetString(input.Intent.Span);
        if (input.ValueKind == InputValueKind.Digital && intent == SkipVideoIntent)
        {
            if (IsPress(input) && engine.Video.Read().Active)
            {
                session.RequestSkipVideo();
                return true;
            }

            if (IsPress(input) && view?.Vignette is { IsActive: true, IsFinished: false })
            {
                session.RequestVignetteSkip();
                return true;
            }

            return false;
        }

        if (input.ValueKind == InputValueKind.Digital && intent == ContinueIntent)
        {
            if (IsPress(input) && engine.Video.Read().Active)
            {
                session.RequestSkipVideo();
                return true;
            }

            if (IsPress(input) && view?.Vignette is { IsActive: true, IsFinished: false, BeatCount: > 1 } && !session.OverlayOpen)
            {
                session.RequestVignetteNext();
                return true;
            }

            if (IsPress(input) && session.Screen == Screen.Combat && !session.OverlayOpen)
            {
                RunKey(session, engine, new JsonObject { ["action"] = "continue" });
                return true;
            }

            return false;
        }

        if (input.ValueKind == InputValueKind.Digital && intent == InventoryIntent)
        {
            // When the player rebound the inventory key (or bound KeyI to something else), the DOM keybind dispatcher owns it.
            if (IsKeyIntentOverridden(session, intent))
            {
                return false;
            }

            if (IsPress(input) && session.Screen == Screen.Play && !session.OverlayOpen)
            {
                session.ShowInventory(session.InventoryMember is null ? 0 : null);
                return true;
            }

            return false;
        }

        // While the inventory or a modal overlay covers the view, keys don't walk the party around unseen.
        if (input.ValueKind == InputValueKind.Digital && KeyCommands.TryGetValue(intent, out string? command))
        {
            if (IsKeyIntentOverridden(session, intent))
            {
                return false;
            }

            if (IsPress(input) && session.Screen == Screen.Play && session.InventoryMember is null && !session.OverlayOpen)
            {
                if (session.Runner is CampaignRunner runner)
                {
                    WorldCameraSpec camSpec = WorldCameraDomain.ResolveFor(runner);
                    if (camSpec.IsOrthographic || AutoTiler.IsTopDownView(runner.State.Area))
                    {
                        command = WorldCameraConfig.MapDirectionalIntent(intent, camSpec);
                    }
                }

                RunKey(session, engine, new JsonObject { ["action"] = "play", ["command"] = command });
                return true;
            }

            return false;
        }

        if (input.ValueKind != InputValueKind.ProductPayload
            || intent != CommandIntent
            || Encoding.UTF8.GetString(input.PayloadContract.Span) != CommandContract)
        {
            return false;
        }

        try
        {
            using JsonDocument payload = JsonDocument.Parse(input.PayloadData);
            if (payload.RootElement.ValueKind == JsonValueKind.Object
                && payload.RootElement.TryGetProperty("action", out JsonElement actEl)
                && actEl.ValueKind == JsonValueKind.String
                && actEl.GetString() == "pick-viewport")
            {
                return HandlePickViewport(session, engine, payload.RootElement, view);
            }

            Run(session, engine, payload.RootElement, "ui");
        }
        catch (JsonException exception)
        {
            Refuse(session, $"Ignored a {CommandContract} payload that isn't JSON: {exception.Message}");
        }

        return true;
    }

    /// <summary>
    /// Whether <paramref name="input"/> only steers the body the player walks: a page sends a turn and a pitch every
    /// frame the mouse moves. The scene follows it at once, and the UI has nothing new to say about it.
    /// </summary>
    public static bool IsSteering(in ProductInputEvent input)
    {
        if (input.ValueKind != InputValueKind.ProductPayload || !input.Intent.Span.SequenceEqual(CommandIntentUtf8))
        {
            return false;
        }

        try
        {
            using JsonDocument payload = JsonDocument.Parse(input.PayloadData);
            return payload.RootElement is { ValueKind: JsonValueKind.Object } root
                && root.TryGetProperty("action", out JsonElement action) && action.ValueEquals("play")
                && root.TryGetProperty("command", out JsonElement command) && command.ValueKind == JsonValueKind.String
                && command.GetString()!.Split(' ', 2)[0] is "turn" or "pitch";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static readonly byte[] CommandIntentUtf8 = Encoding.UTF8.GetBytes(CommandIntent);

    private static bool HandlePickViewport(GameSession session, IEngineContext engine, JsonElement payload, SceneView? view)
    {
        if (view is null || session.Screen != Screen.Play || session.Runner is null)
        {
            return false;
        }

        if (!payload.TryGetProperty("u", out JsonElement uEl) || uEl.ValueKind != JsonValueKind.Number
            || !payload.TryGetProperty("v", out JsonElement vEl) || vEl.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        float u = (float)Math.Clamp(uEl.GetDouble(), 0.0, 1.0);
        float v = (float)Math.Clamp(vEl.GetDouble(), 0.0, 1.0);
        WorldPickResult pick = view.PickViewport(u, v);
        if (!pick.Hit || !pick.InBounds)
        {
            return false;
        }

        JsonObject translated = new() { ["action"] = "play", ["command"] = $"click {pick.CellX} {pick.CellY}" };
        using JsonDocument doc = JsonDocument.Parse(translated.ToJsonString());
        Run(session, engine, doc.RootElement, "ui");
        return true;
    }

    private static void RunKey(GameSession session, IEngineContext engine, JsonObject payload)
    {
        using JsonDocument document = JsonDocument.Parse(payload.ToJsonString());
        Run(session, engine, document.RootElement, "key");
    }

    /// <summary>
    /// A key press, or a UI claim of the intent as active. A physical mapping
    /// fires on its pressed edge; a direct claim carries its value in X.
    /// </summary>
    public static bool IsPress(in ProductInputEvent input)
    {
        return input.Provenance == InputProvenance.DirectUi ? input.X > 0 : input.Edge == InputEdge.Pressed;
    }

    private static GameAction Listed(string action) =>
        GameAction.Find(action)
        ?? throw new PayloadException($"'{action}' is not an action; actions are console, pick-viewport, {string.Join(", ", GameAction.All.Select(listed => listed.Name))}");

    /// <summary>Runs one <c>tales.command.v1</c> payload: <c>{ "action": ..., fields }</c>.</summary>
    public static void Run(GameSession session, IEngineContext engine, JsonElement payload, string source = "ui")
    {
        try
        {
            if (payload.ValueKind != JsonValueKind.Object)
            {
                throw new PayloadException("the payload must be an object with an \"action\"");
            }

            string action = Text(payload, "action");
            if (action == "console")
            {
                string raw = Text(payload, "command").Trim();
                if (!ConsoleCommands.TryTranslate(session, raw, out JsonObject? translated, out string? localNotice))
                {
                    string refusal = localNotice ?? $"Could not run '{raw}'.";
                    Refuse(session, refusal);
                    RecordIfActive(session, session.LocalMember, source == "ui" ? "console" : source, "console", payload, [], false, refusal);
                    return;
                }

                if (translated is null)
                {
                    Note(session, localNotice);
                    RecordIfActive(session, session.LocalMember, source == "ui" ? "console" : source, "console", payload, [], true, null);
                    return;
                }

                using JsonDocument translatedDoc = JsonDocument.Parse(translated.ToJsonString());
                Run(session, engine, translatedDoc.RootElement, source == "ui" ? "console" : source);
                if (string.Equals((string?)translated["action"], "inventory", StringComparison.Ordinal))
                {
                    Note(session, ConsoleCommands.DescribeInventory(session, session.InventoryMember));
                }

                return;
            }

            GameAction listed = Listed(action);
            if (session.Guest && !listed.Local)
            {
                // A guest's game choices are the host's to apply.
                session.Outbox.Add(payload.Clone());
                return;
            }

            if (session.Table is PartyTable table && !listed.Local)
            {
                // The host plays at its own table by the same rules as its guests.
                Apply(session, engine, table, PartyTable.HostMember, payload, ulong.MaxValue, source);
                return;
            }

            Screen screenBefore = session.Screen;
            session.ClearLastRefusal();
            IReadOnlyList<string>? overrideLines = Dispatch(session, engine, payload, action);
            if (listed.Recorded)
            {
                string? refusal = session.LastRefusal;
                IReadOnlyList<string> scriptLines = SessionRecorder.ScriptLinesFor(screenBefore, action, payload, overrideLines);
                RecordIfActive(session, session.LocalMember, source, action, payload, scriptLines, refusal is null, refusal);
            }
        }
        catch (PayloadException exception)
        {
            Refuse(session, $"Ignored a {CommandContract} payload: {exception.Message}.");
        }
    }

    /// <summary>
    /// Runs one player's action at a hosted table: refused with a reason
    /// when their seat may not send it now, else applied through the
    /// ordinary commands, keeping which seat made which character. What the
    /// action noted goes back to that player, not into the host's notes.
    /// </summary>
    /// <param name="seen">The last host sequence that player had received.</param>
    public static ActionReply RunFor(GameSession session, IEngineContext engine, uint member, JsonElement payload, ulong seen, string source = "seat")
    {
        try
        {
            if (payload.ValueKind != JsonValueKind.Object || session.Table is not PartyTable table)
            {
                throw new PayloadException("the payload must be an object with an \"action\"");
            }

            string action = Text(payload, "action");
            if (action == "console")
            {
                string raw = Text(payload, "command").Trim();
                if (!ConsoleCommands.TryTranslate(session, raw, out JsonObject? translated, out string? localNotice))
                {
                    string refusal = localNotice ?? $"Could not run '{raw}'.";
                    RecordIfActive(session, member, source, "console", payload, [], false, refusal);
                    return new ActionReply(false, refusal);
                }

                if (translated is null)
                {
                    RecordIfActive(session, member, source, "console", payload, [], true, null);
                    return new ActionReply(true, localNotice);
                }

                using JsonDocument translatedDoc = JsonDocument.Parse(translated.ToJsonString());
                if (string.Equals((string?)translated["action"], "inventory", StringComparison.Ordinal))
                {
                    // This seat reads the pack; opening it would cover the host's own screen.
                    return new ActionReply(true, ConsoleCommands.DescribeInventory(session, (int?)translated["member"]));
                }

                return Apply(session, engine, table, member, translatedDoc.RootElement, seen, source);
            }

            return Apply(session, engine, table, member, payload, seen, source);
        }
        catch (PayloadException exception)
        {
            return new ActionReply(false, $"Ignored a {CommandContract} payload: {exception.Message}.");
        }
    }

    private static ActionReply Apply(GameSession session, IEngineContext engine, PartyTable table, uint member, JsonElement payload, ulong seen, string source)
    {
        List<string> hostNotes = [.. session.Notes];
        session.Notes.Clear();
        session.ClearLastRefusal();
        Screen screenBefore = session.Screen;
        string action = Text(payload, "action");
        if (Listed(action).Recorded)
        {
            session.Recorder.Flush(session);
        }

        string? refusal = Decide(session, engine, table, member, payload, seen, out IReadOnlyList<string>? scriptLinesOverride);
        List<string> noted = [.. session.Notes];
        if (refusal is not null)
        {
            noted = [refusal];
        }

        string? recordedRefusal = refusal ?? session.LastRefusal;
        if (Listed(action).Recorded)
        {
            IReadOnlyList<string> scriptLines = refusal is not null
                ? []
                : SessionRecorder.ScriptLinesFor(screenBefore, action, payload, scriptLinesOverride);
            RecordIfActive(session, member, source, action, payload, scriptLines, recordedRefusal is null, recordedRefusal);
        }

        session.Notes.Clear();
        if (member == PartyTable.HostMember)
        {
            session.Notes.AddRange(noted);
        }
        else
        {
            // A guest's notes are theirs; the host's own stay as they were.
            session.Notes.AddRange(hostNotes);
        }

        return new ActionReply(refusal is null, noted.Count == 0 ? null : string.Join(" ", noted));
    }

    private static string? Decide(
        GameSession session,
        IEngineContext engine,
        PartyTable table,
        uint member,
        JsonElement payload,
        ulong seen,
        out IReadOnlyList<string>? scriptLinesOverride)
    {
        scriptLinesOverride = null;
        string action = Text(payload, "action");
        if (Listed(action).Refusal(new TableRequest(table, session, member, payload, seen)) is string refusal)
        {
            return refusal;
        }

        if (action == "pass-lead")
        {
            return table.PassLead((uint)Integer(payload, "to"));
        }

        if (action == "chat")
        {
            string text = Text(payload, "text").Trim();
            if (text.Length == 0)
            {
                return "Write a message to send.";
            }

            string speaker = table.SeatOf(member)?.Name ?? $"player {member}";
            if (session.Hosting.Active && member == PartyTable.HostMember)
            {
                return session.Hosting.Chat(engine, text);
            }

            session.AppendTableChat(member, speaker, text);
            return null;
        }

        if (action == "combat-mode")
        {
            string? modeRefusal = ApplyCombatMode(session, engine, table, member, payload, out List<string> emittedControlLines);
            scriptLinesOverride = emittedControlLines;
            return modeRefusal;
        }

        // At an event menu or member-selected check a choice is a vote; the party's choice runs once it is settled.
        bool calling = action == "decide";
        bool awaitingChoice = session.Runner?.State.PendingMenu is not null
            || session.Runner?.State.PendingCheck is not null
            || session.Runner?.State.PendingPay is not null;
        if (calling || (action == "play" && awaitingChoice && Choice(Text(payload, "command")) is int))
        {
            scriptLinesOverride = [];
            if (!calling && table.Vote(session, member, Choice(Text(payload, "command"))!.Value) is string refused)
            {
                return refused;
            }

            if (table.Settled(session, calling) is not int choice)
            {
                return calling ? (table.Votes.Count == 0 ? "No one has voted yet." : "The vote is tied: vote to break it, then decide.") : null;
            }

            session.Log.Add(table.Tally(choice));
            table.VoteClosed();
            using JsonDocument chosen = JsonDocument.Parse(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{{\"action\":\"play\",\"command\":\"choose {choice}\"}}"));
            Dispatch(session, engine, chosen.RootElement, "play");
            scriptLinesOverride = [$"choose {choice}"];
            return null;
        }

        int partyBefore = session.Party.Count;
        scriptLinesOverride = Dispatch(session, engine, payload, action);
        if ((action is "roll" or "stable-import" or "stable-import-json") && session.Party.Count > partyBefore)
        {
            table.Claim(member, session.Party.Count - 1);
        }
        else if (action == "drop" && session.Party.Count < partyBefore)
        {
            table.Dropped(Integer(payload, "member"));
        }
        else if (action == "reorder")
        {
            table.Swapped(Integer(payload, "from"), Integer(payload, "to"));
        }

        return null;
    }

    private static void RecordIfActive(
        GameSession session,
        uint member,
        string source,
        string action,
        JsonElement payload,
        IReadOnlyList<string> scriptLines,
        bool accepted,
        string? refusal)
    {
        if (!session.Recorder.Active)
        {
            return;
        }

        JsonObject payloadObject = JsonNode.Parse(payload.GetRawText())?.AsObject() ?? new JsonObject();
        session.Recorder.Record(session, SeatLabel(session, member), source, action, payloadObject, scriptLines, accepted, refusal);
    }

    private static string SeatLabel(GameSession session, uint member)
    {
        if (session.Table?.SeatOf(member) is Seat seat)
        {
            return seat.Name;
        }

        return member == PartyTable.HostMember ? "host" : $"member-{member}";
    }

    private static void Note(GameSession session, string? refusal)
    {
        session.Notes.Clear();
        if (refusal is not null)
        {
            session.Notes.Add(refusal);
        }
    }

    private static string? Optional(JsonElement payload, string name) =>
        payload.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The option of a <c>choose N</c> command, or null for any other command.</summary>
    private static int? Choice(string command)
    {
        string[] words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words is ["choose", string number] && int.TryParse(number, out int option) ? option : null;
    }

    private static IReadOnlyList<string>? Dispatch(GameSession session, IEngineContext engine, JsonElement payload, string action)
    {
        {
            switch (action)
            {
                case "refresh":
                    session.Refresh();
                    break;
                case "open":
                    // A new campaign gets one seed; everything after replays from it.
                    ulong seed = payload.TryGetProperty("seed", out _) ? Seed(payload) : (ulong)DateTime.UtcNow.Ticks;
                    IReadOnlyList<string>? extensions = payload.TryGetProperty("extensions", out _) ? Texts(payload, "extensions") : null;
                    bool skipTitle = payload.TryGetProperty("skipTitle", out JsonElement skipTitleEl) && skipTitleEl.ValueKind == JsonValueKind.True;
                    session.Open(Text(payload, "campaign"), seed, extensions, skipTitle);
                    // Campaigns with a fixed starting_party or party-free (max: 0) skip party creation in single-player play (unless presenting a module title_screen).
                    if (session.Screen == Screen.Party && (session.HasFixedStartingParty || session.IsPartyFree) && session.Table is null)
                    {
                        session.Begin(engine);
                    }
                    break;
                case "campaign-new-game":
                {
                    Dictionary<string, JsonNode?>? ngOpts = null;
                    if (payload.TryGetProperty("options", out JsonElement optsEl) && optsEl.ValueKind == JsonValueKind.Object)
                    {
                        ngOpts = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                        foreach (JsonProperty prop in optsEl.EnumerateObject())
                        {
                            ngOpts[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
                        }
                    }

                    string? partyChoice = Optional(payload, "partyMode");
                    ulong? customSeed = payload.TryGetProperty("seed", out JsonElement seedEl)
                        && seedEl.ValueKind is JsonValueKind.Number or JsonValueKind.String
                        && !(seedEl.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(seedEl.GetString()))
                        ? Seed(payload)
                        : null;
                    session.StartNewGame(engine, ngOpts, partyChoice, customSeed);
                    break;
                }
                case "campaign-title":
                    session.ReturnToCampaignTitle();
                    break;
                case "roll-scores":
                    session.RollDraftScores(Optional(payload, "creation"));
                    break;
                case "roll":
                    string? portrait = payload.TryGetProperty("portrait", out _) ? Text(payload, "portrait") : null;
                    IReadOnlyList<string>? features = payload.TryGetProperty("features", out _) ? Texts(payload, "features") : null;
                    IReadOnlyList<string>? boosts = payload.TryGetProperty("boosts", out _) ? Texts(payload, "boosts") : null;
                    string? lifepath = payload.TryGetProperty("lifepath", out _) ? Text(payload, "lifepath") : null;
                    IReadOnlyList<string>? careers = payload.TryGetProperty("careers", out _) ? Texts(payload, "careers") : null;
                    IReadOnlyList<string>? skillTables = payload.TryGetProperty("skillTables", out _) ? Texts(payload, "skillTables") : null;
                    IReadOnlyList<string>? benefits = payload.TryGetProperty("benefits", out _) ? Texts(payload, "benefits") : null;
                    IReadOnlyList<SkillAllocation>? skillPoints = payload.TryGetProperty("skills", out _) ? Skills(payload) : null;
                    IReadOnlyDictionary<string, decimal>? attributes = payload.TryGetProperty("attributes", out _) ? Attributes(payload) : null;
                    IReadOnlyList<string>? priority = payload.TryGetProperty("priority", out _) ? Texts(payload, "priority") : null;
                    string? creation = payload.TryGetProperty("creation", out _) ? Text(payload, "creation") : null;
                    string? race = payload.TryGetProperty("race", out _) ? Text(payload, "race") : null;
                    string? characterClass = payload.TryGetProperty("class", out _) ? Text(payload, "class") : null;
                    int terms = payload.TryGetProperty("terms", out _) ? Integer(payload, "terms") : 0;
                    Dictionary<string, string>? traits = null;
                    if (payload.TryGetProperty("traits", out JsonElement traitsEl) && traitsEl.ValueKind == JsonValueKind.Object)
                    {
                        traits = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (JsonProperty tp in traitsEl.EnumerateObject())
                        {
                            if (tp.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(tp.Value.GetString()))
                            {
                                traits[tp.Name] = tp.Value.GetString()!.Trim();
                            }
                        }
                    }

                    session.Roll(engine, Text(payload, "name").Trim(), race, characterClass, portrait, features, boosts, skillPoints, creation, lifepath, careers, skillTables, benefits, terms, attributes, priority, traits);
                    break;
                case "drop":
                    session.Drop(Integer(payload, "member"));
                    break;
                case "reorder":
                    session.Reorder(engine, Integer(payload, "from"), Integer(payload, "to"));
                    break;
                case "stable-import":
                    session.ImportFromStable(Text(payload, "id"));
                    break;
                case "stable-load-active":
                    session.LoadActiveRoster();
                    break;
                case "stable-set-active":
                    session.SetStableActive(engine, Text(payload, "id"), payload.TryGetProperty("active", out JsonElement activeEl) && activeEl.ValueKind == JsonValueKind.True);
                    break;
                case "stable-import-json":
                    session.ImportCharacterJson(engine, Text(payload, "json"));
                    break;
                case "stable-save":
                    session.SaveMemberToStable(engine, Integer(payload, "member"));
                    break;
                case "stable-export-party":
                    session.ExportPartyToStable(engine);
                    break;
                case "stable-remove":
                    session.RemoveFromStable(engine, Text(payload, "id"));
                    break;
                case "skills":
                    session.SpendSkillPoints(engine, Integer(payload, "member"), Skills(payload));
                    break;
                case "equip":
                    session.Equip(Integer(payload, "member"), Text(payload, "item"));
                    break;
                case "spells":
                    session.SetSpells(Integer(payload, "member"), Texts(payload, "spells"));
                    break;
                case "memorise":
                    session.SetMemorised(engine, Integer(payload, "member"), Texts(payload, "spells"));
                    break;
                case "begin":
                    session.Begin(engine);
                    break;
                case "play":
                    return session.Execute(engine, Text(payload, "command"));
                case "pause":
                    if (payload.TryGetProperty("paused", out JsonElement pausedEl) && pausedEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        session.SetClockPaused(pausedEl.GetBoolean());
                    }
                    else
                    {
                        session.ToggleClockPaused();
                    }

                    // Replays pause too, so a wait typed while paused passes nothing there either.
                    return session.Runner is null ? [] : [session.ClockPaused ? "pause" : "resume"];
                case "overlay":
                    session.SetOverlayOpen(payload.TryGetProperty("open", out JsonElement openEl) && openEl.ValueKind == JsonValueKind.True);
                    break;
                case "inventory":
                    session.ShowInventory(payload.TryGetProperty("member", out JsonElement shown) && shown.ValueKind == JsonValueKind.Number ? shown.GetInt32() : null);
                    break;
                case "save":
                    session.Save(engine, Slot(payload));
                    break;
                case "load":
                    session.Load(engine, Slot(payload));
                    break;
                case "continue":
                    session.Continue();
                    break;
                case "skip-video":
                    session.RequestSkipVideo();
                    break;
                case "vignette-next":
                    session.RequestVignetteNext();
                    break;
                case "vignette-skip":
                    session.RequestVignetteSkip();
                    break;
                case "combat-control":
                    session.SetCombatController(engine, Text(payload, "actor"), CombatMode(payload));
                    break;
                case "combat-mode":
                {
                    session.Notes.Clear();
                    string? refusal = ApplyCombatMode(session, engine, null, PartyTable.HostMember, payload, out List<string> emittedControlLines);
                    if (refusal is not null)
                    {
                        Refuse(session, refusal);
                    }

                    return emittedControlLines;
                }
                case "combat-action":
                    session.CombatAction(engine, CombatUse(payload, Text(payload, "actor")));
                    break;
                case "combat-take-back":
                    session.CombatTakeBack(engine, Text(payload, "actor"));
                    break;
                case "combat-ready":
                    session.CombatReady(engine);
                    break;
                case "combat-continue":
                    session.CombatContinue();
                    break;
                case "combat-end-turn":
                    session.CombatEndTurn(engine, Text(payload, "actor"));
                    break;
                case "combat-decide":
                    string? option = payload.TryGetProperty("option", out JsonElement optionValue) && optionValue.ValueKind != JsonValueKind.Null
                        ? Text(payload, "option") : null;
                    session.CombatDecide(engine, Text(payload, "decision"), option);
                    break;
                case "quit":
                    session.Quit();
                    session.Refresh();
                    break;
                case "workbench-url":
                {
                    string nextUrl = Text(payload, "url").Trim().TrimEnd('/');
                    if (Uri.TryCreate(nextUrl, UriKind.Absolute, out Uri? parsed) && parsed.Scheme is "http" or "https")
                    {
                        session.WorkbenchUrl = nextUrl;
                    }
                    else
                    {
                        Refuse(session, $"'{nextUrl}' is not an http:// or https:// Workbench URL.");
                    }

                    break;
                }
                case "debug-goto":
                {
                    if (session.Rules is not RuleSet rules || session.Runner is null)
                    {
                        Refuse(session, "Start a campaign before jumping to an area.");
                        break;
                    }

                    string areaRef = Text(payload, "area");
                    if (rules.Find(Core.Definitions.DefinitionTypes.Area, areaRef, out string? problem) is not Core.Definitions.Definition areaDef)
                    {
                        Refuse(session, problem!);
                        break;
                    }

                    int x = Integer(payload, "x");
                    int y = Integer(payload, "y");
                    Facing facing = session.Runner.State.Facing;
                    if (payload.TryGetProperty("facing", out JsonElement facingEl)
                        && facingEl.ValueKind == JsonValueKind.String
                        && facingEl.GetString() is string fText
                        && fText.Length > 0
                        && !Facings.TryParse(fText.ToLowerInvariant(), out facing))
                    {
                        Refuse(session, $"'{fText}' is not a valid facing (north, east, south, west).");
                        break;
                    }

                    session.Teleport(areaDef, x, y, facing);
                    break;
                }
                case "debug-event":
                {
                    if (session.Rules is not RuleSet rules || session.Runner is null)
                    {
                        Refuse(session, "Start a campaign before triggering an event.");
                        break;
                    }

                    string evtRef = Text(payload, "event");
                    if (rules.Find(Core.Definitions.DefinitionTypes.Event, evtRef, out string? problem) is not Core.Definitions.Definition evtDef)
                    {
                        Refuse(session, problem!);
                        break;
                    }

                    session.TriggerEvent(engine, evtDef);
                    break;
                }
                case "volume":
                    session.SetVolume(Text(payload, "bus"), Volume(payload));
                    SaveSettings(session, engine);
                    break;
                case "ui-sound":
                    session.QueueUiSound(Text(payload, "cue"));
                    break;
                case "skin":
                    session.PickSkin(payload.TryGetProperty("skin", out JsonElement skin) && skin.ValueKind != JsonValueKind.Null ? Text(payload, "skin") : null);
                    SaveSettings(session, engine);
                    break;
                case "layout-config":
                    session.SetLayout(LayoutConfig(payload));
                    SaveSettings(session, engine);
                    break;
                case "ui-scale":
                    session.SetUiScale(Number(payload, "scale"));
                    SaveSettings(session, engine);
                    break;
                case "verbose-journal":
                    session.SetVerboseJournal(payload.TryGetProperty("verbose", out JsonElement verboseEl) && verboseEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? verboseEl.GetBoolean()
                        : (bool?)null);
                    SaveSettings(session, engine);
                    break;
                case "helpers-config":
                {
                    HelpersConfig next = session.Helpers.Config;
                    if (payload.TryGetProperty("mode", out JsonElement modeProp) && modeProp.ValueKind == JsonValueKind.String)
                    {
                        string rawMode = modeProp.GetString()!;
                        if (!HelpersConfig.TryParseMode(rawMode, out HelpersMode parsedMode))
                        {
                            Refuse(session, $"Unknown helpers mode '{rawMode}'. Expected disabled, remote, or bundled.");
                            break;
                        }

                        next.Mode = HelpersConfig.FormatMode(parsedMode);
                    }

                    if (payload.TryGetProperty("sir", out JsonElement sirProp) && sirProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        next.Sir.Enabled = sirProp.GetBoolean();
                    }

                    if (payload.TryGetProperty("osiris", out JsonElement osirisProp) && osirisProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        next.Osiris.Enabled = osirisProp.GetBoolean();
                    }

                    if (payload.TryGetProperty("porter", out JsonElement porterProp) && porterProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        next.Porter.Enabled = porterProp.GetBoolean();
                    }

                    if (payload.TryGetProperty("remoteUrl", out JsonElement urlProp) && urlProp.ValueKind == JsonValueKind.String)
                    {
                        next.Remote.BaseUrl = urlProp.GetString()!;
                    }

                    if (payload.TryGetProperty("autoThreshold", out JsonElement autoProp) && autoProp.ValueKind == JsonValueKind.Number)
                    {
                        next.Sir.AutoExecuteThreshold = autoProp.GetDouble();
                    }

                    if (payload.TryGetProperty("confirmThreshold", out JsonElement confProp) && confProp.ValueKind == JsonValueKind.Number)
                    {
                        next.Sir.ConfirmThreshold = confProp.GetDouble();
                    }

                    bool persist = !payload.TryGetProperty("persist", out JsonElement persistProp) || persistProp.ValueKind != JsonValueKind.False;
                    session.ConfigureHelpers(next, persist);
                    break;
                }
                case "movement-mode":
                    session.SetMovementMode(payload.TryGetProperty("mode", out JsonElement modeEl) && modeEl.ValueKind == JsonValueKind.String
                        ? modeEl.GetString()
                        : null);
                    SaveSettings(session, engine);
                    break;
                case "module-option":
                    if (payload.TryGetProperty("value", out JsonElement optVal))
                    {
                        if (session.SetModuleOption(Text(payload, "id"), optVal))
                        {
                            SaveSettings(session, engine);
                        }
                    }
                    else
                    {
                        throw new PayloadException("\"value\" is required for module-option");
                    }

                    break;
                case "set-keybind":
                    if (session.SetKeybind(
                        Text(payload, "id"),
                        payload.TryGetProperty("code", out JsonElement keyCodeEl) && keyCodeEl.ValueKind == JsonValueKind.String
                            ? keyCodeEl.GetString()
                            : null))
                    {
                        SaveSettings(session, engine);
                    }

                    break;
                case "reset-keybinds":
                    session.ResetKeybinds(
                        payload.TryGetProperty("id", out JsonElement resetIdEl) && resetIdEl.ValueKind == JsonValueKind.String
                            ? resetIdEl.GetString()
                            : null);
                    SaveSettings(session, engine);
                    break;
                case "module-preview":
                    session.Installer.PreviewFrom(Text(payload, "source"));
                    break;
                case "module-install":
                    session.Installer.Install(
                        Text(payload, "source"),
                        payload.TryGetProperty("id", out _) ? Text(payload, "id") : null,
                        payload.TryGetProperty("version", out _) ? Text(payload, "version") : null);
                    break;
                case "module-updates":
                    session.Installer.CheckUpdates();
                    break;
                case "module-remove":
                    session.Installer.Remove(engine, Text(payload, "id"), Text(payload, "version"));
                    break;
                case "module-cancel":
                    session.Installer.Cancel(engine);
                    break;
                case "host":
                    Note(session, session.Hosting.Host(engine, Text(payload, "name"), Optional(payload, "relay") ?? "n0", Optional(payload, "relayToken") ?? ""));
                    break;
                case "join":
                    Note(session, session.Hosting.Join(engine, Text(payload, "name"), Text(payload, "invitation")));
                    break;
                case "leave":
                    session.Hosting.Leave(engine);
                    break;
                case "chat":
                    if (session.Hosting.Active)
                    {
                        Note(session, session.Hosting.Chat(engine, Text(payload, "text")));
                    }
                    else if (session.Table is PartyTable chatTable)
                    {
                        string text = Text(payload, "text").Trim();
                        if (text.Length > 0)
                        {
                            string speaker = chatTable.SeatOf(PartyTable.HostMember)?.Name ?? "Host";
                            session.AppendTableChat(PartyTable.HostMember, speaker, text);
                        }
                    }
                    else
                    {
                        Note(session, session.Hosting.Chat(engine, Text(payload, "text")));
                    }

                    break;
                default:
                    // Listed, but only a hosted table answers it (pass-lead, decide).
                    throw new PayloadException($"'{action}' needs a hosted table");
            }

            return null;
        }
    }

    private static string? ApplyCombatMode(
        GameSession session,
        IEngineContext engine,
        PartyTable? table,
        uint member,
        JsonElement payload,
        out List<string> emittedControlLines)
    {
        emittedControlLines = [];
        if (session.Runner is not CampaignRunner runner || runner.State.Party.Count == 0)
        {
            return "Start a campaign before changing combat mode.";
        }

        CombatControlMode mode = CombatMode(payload);
        string label = mode == CombatControlMode.Automatic ? "automatic" : "manual";
        string modeToken = mode == CombatControlMode.Automatic ? "auto" : "manual";
        if (payload.TryGetProperty("member", out JsonElement memberEl) && memberEl.ValueKind == JsonValueKind.Number)
        {
            int index = memberEl.GetInt32();
            if (index < 0 || index >= runner.State.Party.Count)
            {
                return $"Party member {index + 1} is out of range (1..{runner.State.Party.Count}).";
            }

            session.SetMemberCombatMode(engine, index, mode, out string? liveActorId);
            if (liveActorId is not null && session.LastRefusal is null)
            {
                emittedControlLines.Add($"combat control {SessionRecorder.QuoteToken(liveActorId)} {modeToken}");
            }

            session.Notes.Add($"{runner.State.Party[index].Name} combat control set to {label}.");
            return null;
        }

        List<int> indices = [];
        for (int index = 0; index < runner.State.Party.Count; index++)
        {
            if (table is null || table.OwnerOf(index) == member)
            {
                indices.Add(index);
            }
        }

        if (indices.Count == 0)
        {
            return "You don't own any party members right now.";
        }

        foreach (int index in indices)
        {
            session.SetMemberCombatMode(engine, index, mode, out string? liveActorId);
            if (liveActorId is not null && session.LastRefusal is null)
            {
                emittedControlLines.Add($"combat control {SessionRecorder.QuoteToken(liveActorId)} {modeToken}");
            }
        }

        string names = string.Join(", ", indices.Select(index => runner.State.Party[index].Name));
        session.Notes.Add($"Combat control set to {label} for {names}.");
        return null;
    }

    private static float Volume(JsonElement payload)
    {
        return payload.TryGetProperty("volume", out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.GetDouble() is >= 0 and <= 1
            ? (float)value.GetDouble()
            : throw new PayloadException("\"volume\" must be a number from 0 to 1");
    }

    private static CombatControlMode CombatMode(JsonElement payload)
    {
        return Text(payload, "mode").ToLowerInvariant() switch
        {
            "auto" or "automatic" => CombatControlMode.Automatic,
            "manual" => CombatControlMode.Manual,
            string mode => throw new PayloadException($"\"mode\" must be auto or manual, not '{mode}'"),
        };
    }

    /// <summary>An action's payload; <c>"otherwise"</c> holds its fallback, with a choice, targets, path and power of its own.</summary>
    private static CombatCommand.UseAction CombatUse(JsonElement payload, string actorId)
    {
        int? power = payload.TryGetProperty("power", out JsonElement powerEl) && powerEl.ValueKind == JsonValueKind.Number && powerEl.TryGetInt32(out int parsedPower)
            ? parsedPower
            : null;
        CombatCommand.UseAction? otherwise = payload.TryGetProperty("otherwise", out JsonElement fallback) && fallback.ValueKind == JsonValueKind.Object
            ? CombatUse(fallback, actorId)
            : null;
        return new CombatCommand.UseAction(actorId, CombatActionId(payload), CombatTargets(payload), CombatPath(payload), power, otherwise);
    }

    private static string CombatActionId(JsonElement payload)
    {
        if (payload.TryGetProperty("choice", out JsonElement choice) && choice.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(choice.GetString()))
        {
            return choice.GetString()!;
        }

        throw new PayloadException("\"choice\" must be non-empty text");
    }

    private static IReadOnlyList<string> CombatTargets(JsonElement payload)
    {
        if (!payload.TryGetProperty("targets", out JsonElement targets) || targets.ValueKind == JsonValueKind.Null)
        {
            return [];
        }

        return targets.ValueKind == JsonValueKind.Array
            && targets.EnumerateArray().All(target => target.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(target.GetString()))
            ? targets.EnumerateArray().Select(target => target.GetString()!).ToList()
            : throw new PayloadException("\"targets\" must be an array of non-empty actor IDs");
    }

    private static IReadOnlyList<Cell>? CombatPath(JsonElement payload)
    {
        if (!payload.TryGetProperty("path", out JsonElement path) || path.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (path.ValueKind != JsonValueKind.Array)
        {
            throw new PayloadException("\"path\" must be an array of {x,y} combat cells");
        }

        List<Cell> cells = [];
        foreach (JsonElement entry in path.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("x", out JsonElement x)
                || !entry.TryGetProperty("y", out JsonElement y)
                || !x.TryGetInt32(out int cellX)
                || !y.TryGetInt32(out int cellY))
            {
                throw new PayloadException("Each \"path\" entry must have whole-number x and y fields");
            }

            cells.Add(new Cell(cellX, cellY));
        }

        return cells;
    }

    /// <summary>The player's layout: <c>"layout": { part: number, ... }</c>, or null to go back to the skin's.</summary>
    private static Dictionary<string, double>? LayoutConfig(JsonElement payload)
    {
        if (!payload.TryGetProperty("layout", out JsonElement layout) || layout.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (layout.ValueKind != JsonValueKind.Object || layout.EnumerateObject().Any(part => part.Value.ValueKind != JsonValueKind.Number))
        {
            throw new PayloadException("\"layout\" must be null or an object of numbers by layout part");
        }

        return layout.EnumerateObject().ToDictionary(part => part.Name, part => part.Value.GetDouble());
    }

    /// <summary>
    /// Keeps the player's settings for the next run; a failure is a note, and
    /// the change still holds for this one. A host without a persistence root
    /// (a tool or test host) has nowhere to keep them, which is no failure.
    /// </summary>
    private static void SaveSettings(GameSession session, IEngineContext engine)
    {
        try
        {
            PlayerSettings.Save(engine, session);
        }
        catch (EngineCallException)
        {
        }
        catch (PersistenceStorageException exception)
        {
            session.Notes.Add($"Can't keep the settings for next time: {exception.Message}");
        }
    }

    private static double Number(JsonElement payload, string field)
    {
        return payload.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : throw new PayloadException($"\"{field}\" must be a number");
    }

    private static string Slot(JsonElement payload)
    {
        string slot = payload.TryGetProperty("slot", out _) ? Text(payload, "slot") : DefaultSlot;
        return SaveSlots.IsValidName(slot)
            ? slot
            : throw new PayloadException($"'{slot}' isn't a save slot name. Use {SaveSlots.NameDescription}");
    }

    private static string Text(JsonElement payload, string field)
    {
        string? text = payload.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return string.IsNullOrWhiteSpace(text)
            ? throw new PayloadException($"\"{field}\" must be non-empty text")
            : text;
    }

    private static List<string> Texts(JsonElement payload, string field)
    {
        JsonElement value = payload.GetProperty(field);
        return value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(entry => entry.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(entry.GetString()))
            ? value.EnumerateArray().Select(entry => entry.GetString()!).ToList()
            : throw new PayloadException($"\"{field}\" must be an array of non-empty text");
    }

    private static Dictionary<string, decimal> Attributes(JsonElement payload)
    {
        if (!payload.TryGetProperty("attributes", out JsonElement value) || value.ValueKind != JsonValueKind.Object)
        {
            throw new PayloadException("\"attributes\" must be an object of numeric attribute scores");
        }

        Dictionary<string, decimal> scores = new(StringComparer.Ordinal);
        foreach (JsonProperty entry in value.EnumerateObject())
        {
            if (string.IsNullOrWhiteSpace(entry.Name))
            {
                throw new PayloadException("Each \"attributes\" entry must have a non-empty attribute ID");
            }

            if (entry.Value.ValueKind != JsonValueKind.Number || !entry.Value.TryGetDecimal(out decimal score))
            {
                throw new PayloadException("Each \"attributes\" entry must have a numeric score");
            }

            if (!scores.TryAdd(entry.Name, score))
            {
                throw new PayloadException($"\"attributes\" contains the attribute ID '{entry.Name}' more than once");
            }
        }

        return scores;
    }

    private static List<SkillAllocation> Skills(JsonElement payload)
    {
        if (!payload.TryGetProperty("skills", out JsonElement value))
        {
            throw new PayloadException("\"skills\" must be an array of objects with skill, profession and personal numbers");
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new PayloadException("\"skills\" must be an array of objects with skill, profession and personal numbers");
        }

        List<SkillAllocation> allocations = [];
        foreach (JsonElement entry in value.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("skill", out JsonElement skill)
                || skill.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(skill.GetString()))
            {
                throw new PayloadException("Each \"skills\" entry must have a non-empty text \"skill\".");
            }

            decimal profession = Amount(entry, "profession");
            decimal personal = Amount(entry, "personal");
            if (profession < 0 || personal < 0)
            {
                throw new PayloadException("Skill point allocations must be nonnegative numbers.");
            }

            allocations.Add(new SkillAllocation(skill.GetString()!, profession, personal));
        }

        return allocations;
    }

    private static decimal Amount(JsonElement value, string field)
    {
        if (!value.TryGetProperty(field, out JsonElement amount))
        {
            return 0;
        }

        return amount.ValueKind == JsonValueKind.Number && amount.TryGetDecimal(out decimal number)
            ? number
            : throw new PayloadException($"Skill \"{field}\" allocations must be numbers.");
    }

    private static int Integer(JsonElement payload, string field)
    {
        return payload.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number)
            ? number
            : throw new PayloadException($"\"{field}\" must be a whole number");
    }

    /// <summary>A seed is decimal text, since JSON numbers lose precision past 2^53.</summary>
    private static ulong Seed(JsonElement payload)
    {
        return ulong.TryParse(Text(payload, "seed"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out ulong seed)
            ? seed
            : throw new PayloadException($"\"seed\" must be a whole number from 0 to {ulong.MaxValue}, written as text");
    }

    /// <summary>
    /// Whether the page answers this key intent instead: the player rebound its
    /// control, or bound another to one of its default keys. The page tests the
    /// same thing (<c>pageOwnsControl</c> in <c>controlsRegistry.js</c>), so
    /// exactly one of the two acts on a press.
    /// </summary>
    private static bool IsKeyIntentOverridden(GameSession session, string intent)
    {
        (string Control, string[] DefaultCodes)? mapped = intent switch
        {
            "party.forward" => ("move_forward", ["KeyW", "ArrowUp"]),
            "party.back" => ("move_back", ["KeyS", "ArrowDown"]),
            "party.left" => ("strafe_left", ["KeyA", "ArrowLeft"]),
            "party.right" => ("strafe_right", ["KeyD", "ArrowRight"]),
            "party.around" => ("turn_around", ["KeyX"]),
            "party.look" => ("look", ["KeyL"]),
            InventoryIntent => ("inventory", ["KeyI"]),
            _ => null,
        };
        return mapped is (string control, string[] codes)
            && (session.Keybinds.ContainsKey(control)
                || session.Keybinds.Values.Any(bound => codes.Contains(bound, StringComparer.OrdinalIgnoreCase)));
    }

    private static void Refuse(GameSession session, string note)
    {
        session.Notes.Clear();
        session.Notes.Add(note);
        session.NoteRefusal(note);
    }

    private sealed class PayloadException(string message) : Exception(message);
}
