using System.Globalization;
using System.Text.Json.Nodes;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Combat;

namespace RustyTales.Game;

/// <summary>
/// One discrete turn/prompt waiting for input on a running <see cref="GameSession"/>.
/// Carried in projections and emitted over the opt-in outbound wake hook (#11365).
/// </summary>
internal sealed record PendingTurn(
    ulong TurnId,
    string Instance,
    string Screen,
    string Kind,
    string? Seat,
    string? Actor,
    string? Campaign,
    string Summary,
    string Key)
{
    public JsonObject ToJson() => new()
    {
        ["turnId"] = TurnId,
        ["instance"] = Instance,
        ["screen"] = Screen,
        ["kind"] = Kind,
        ["seat"] = Seat,
        ["actor"] = Actor,
        ["campaign"] = Campaign,
        ["summary"] = Summary,
    };
}

/// <summary>
/// Tracks monotonic turn transitions on a running <see cref="GameSession"/> and,
/// when opted in via <c>tales.wake</c> or <c>TALES_WAKE_URL</c>, fires a
/// non-blocking loopback wake over Engine <see cref="IHttpService"/>.
/// </summary>
/// <remarks>
/// Uses <c>IHttpService.Get</c> with query parameters today because the pinned
/// Engine SDK has no <c>Post</c> method yet; once <c>rusty-engine</c> #11368 lands
/// <c>IHttpService.Post</c>, <see cref="StartTransfer"/> swaps directly to JSON POST.
/// </remarks>
internal sealed class TurnWake : IDisposable
{
    private const string UserAgent = "rusty-tales-wake";

    private ulong _nextTurnId;
    private ulong _lastObservedChatSeq;
    private PendingTurn? _current;
    private PendingTurn? _queued;
    private PendingTurn? _queuedChat;
    private HttpTransfer? _transfer;
    private ulong _inFlightTurnId;
    private string? _inFlightKind;

    public TurnWake()
    {
        Instance = Environment.GetEnvironmentVariable("TALES_INSTANCE") is { Length: > 0 } explicitInstance
            ? explicitInstance.Trim()
            : Environment.GetEnvironmentVariable("RUSTY_DEV_INSTANCE") is { Length: > 0 } devInstance
                ? devInstance.Trim()
                : "rusty-tales";

        if (Environment.GetEnvironmentVariable("TALES_WAKE_URL") is { Length: > 0 } envUrl)
        {
            _ = Configure(envUrl);
        }
    }

    public string Instance { get; set; }

    public string? Url { get; private set; }

    public PendingTurn? Current => _current;

    public PendingTurn? LastChatWake { get; private set; }

    public ulong LastDeliveredTurnId { get; private set; }

    public ulong DeliveryCount { get; private set; }

    public string? LastError { get; private set; }

    /// <summary>Sets or clears the loopback wake URL. Returns an error string if rejected, else null.</summary>
    public string? Configure(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)
            || string.Equals(rawUrl.Trim(), "off", StringComparison.OrdinalIgnoreCase)
            || string.Equals(rawUrl.Trim(), "none", StringComparison.OrdinalIgnoreCase))
        {
            Url = null;
            _queued = null;
            _queuedChat = null;
            CancelInFlight();
            LastError = null;
            return null;
        }

        string trimmed = rawUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)
            || uri.Scheme is not ("http" or "https")
            || !uri.IsLoopback)
        {
            return $"'{rawUrl}' is not a loopback http:// or https:// URL (use http://127.0.0.1:<port>/wake or 'off').";
        }

        Url = trimmed;
        LastError = null;
        return null;
    }

    /// <summary>Recomputes the waiting turn from <paramref name="session"/> and queues wakes for turn changes or new table chat.</summary>
    public PendingTurn Observe(GameSession session)
    {
        if (session.TableChat.Count > 0)
        {
            TableChatMessage latest = session.TableChat[^1];
            if (latest.Sequence > _lastObservedChatSeq)
            {
                _lastObservedChatSeq = latest.Sequence;
                _nextTurnId++;
                PendingTurn chatWake = new(
                    _nextTurnId,
                    Instance,
                    session.Screen.ToString().ToLowerInvariant(),
                    "chat",
                    "table",
                    latest.From,
                    session.Campaign?.QualifiedId,
                    $"{latest.From}: {latest.Text}",
                    $"chat:{latest.Sequence}");
                LastChatWake = chatWake;
                if (Url is not null)
                {
                    _queuedChat = chatWake;
                }
            }
        }

        PendingTurn next = BuildTurn(session);
        if (_current is not null && string.Equals(_current.Key, next.Key, StringComparison.Ordinal))
        {
            return _current;
        }

        _nextTurnId++;
        _current = next with { TurnId = _nextTurnId };
        if (Url is not null)
        {
            _queued = _current;
        }

        return _current;
    }

    /// <summary>Polls any in-flight Engine HTTP wake and dispatches the newest queued chat or turn wake without blocking gameplay.</summary>
    public void Tick(IEngineContext engine)
    {
        if (_transfer is not null)
        {
            HttpTransferReadout readout = engine.Http.Read(_transfer);
            if (readout.State != HttpTransferState.Running)
            {
                if (readout.State == HttpTransferState.Completed && readout.Status is >= 200 and < 300)
                {
                    LastDeliveredTurnId = _inFlightTurnId;
                    DeliveryCount++;
                    LastError = null;
                }
                else
                {
                    string diag = engine.Http.ReadDiagnosticText(_transfer);
                    LastError = readout.State == HttpTransferState.Completed
                        ? $"wake endpoint answered HTTP {readout.Status}"
                        : string.IsNullOrWhiteSpace(diag)
                            ? $"wake failed ({readout.Failure})"
                            : diag;
                }

                _transfer.Dispose();
                _transfer = null;
                _inFlightTurnId = 0;
                _inFlightKind = null;
            }
            else if (_queued is not null && _inFlightKind != "chat")
            {
                // A newer turn superseded an in-flight non-chat wake: cancel stale transfer and send the latest.
                CancelInFlight();
            }
            else
            {
                return;
            }
        }

        if (Url is null)
        {
            return;
        }

        PendingTurn? toSend = null;
        if (_queuedChat is not null)
        {
            toSend = _queuedChat;
            _queuedChat = null;
        }
        else if (_queued is not null)
        {
            toSend = _queued;
            _queued = null;
        }

        if (toSend is not null)
        {
            StartTransfer(engine, Url, toSend);
        }
    }

    public JsonObject StatusJson() => new()
    {
        ["enabled"] = Url is not null,
        ["url"] = Url,
        ["instance"] = Instance,
        ["current"] = _current?.ToJson(),
        ["lastDeliveredTurnId"] = LastDeliveredTurnId,
        ["deliveryCount"] = DeliveryCount,
        ["lastError"] = LastError,
    };

    public void Dispose()
    {
        CancelInFlight();
        _queued = null;
        _queuedChat = null;
    }

    /// <summary>Builds the loopback wake URL with query metadata (temporary until rusty-engine #11368 adds IHttpService.Post).</summary>
    internal static string BuildWakeUrl(string baseUrl, PendingTurn turn)
    {
        List<string> pairs =
        [
            $"turnId={turn.TurnId.ToString(CultureInfo.InvariantCulture)}",
            $"instance={Uri.EscapeDataString(turn.Instance)}",
            $"screen={Uri.EscapeDataString(turn.Screen)}",
            $"kind={Uri.EscapeDataString(turn.Kind)}",
        ];
        if (!string.IsNullOrEmpty(turn.Seat))
        {
            pairs.Add($"seat={Uri.EscapeDataString(turn.Seat)}");
        }

        if (!string.IsNullOrEmpty(turn.Actor))
        {
            pairs.Add($"actor={Uri.EscapeDataString(turn.Actor)}");
        }

        if (!string.IsNullOrEmpty(turn.Campaign))
        {
            pairs.Add($"campaign={Uri.EscapeDataString(turn.Campaign)}");
        }

        if (!string.IsNullOrEmpty(turn.Summary))
        {
            string clipped = turn.Summary.Length > 200 ? turn.Summary[..200] : turn.Summary;
            pairs.Add($"summary={Uri.EscapeDataString(clipped)}");
        }

        char sep = baseUrl.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        return $"{baseUrl}{sep}{string.Join('&', pairs)}";
    }

    private void StartTransfer(IEngineContext engine, string baseUrl, PendingTurn turn)
    {
        try
        {
            string requestUrl = BuildWakeUrl(baseUrl, turn);
            _transfer = engine.Http.Get(new HttpGetRequest(requestUrl, UserAgent, "application/json", "", ""));
            _inFlightTurnId = turn.TurnId;
            _inFlightKind = turn.Kind;
        }
        catch (EngineCallException exception)
        {
            LastError = exception.Message;
            _transfer = null;
            _inFlightTurnId = 0;
            _inFlightKind = null;
        }
    }

    private void CancelInFlight()
    {
        if (_transfer is null)
        {
            return;
        }

        try
        {
            _transfer.Dispose();
        }
        catch
        {
        }

        _transfer = null;
        _inFlightTurnId = 0;
        _inFlightKind = null;
    }

    private PendingTurn BuildTurn(GameSession session)
    {
        string screen = session.Screen.ToString().ToLowerInvariant();
        string? campaign = session.Campaign?.QualifiedId;
        PartyTable? table = session.Table;

        switch (session.Screen)
        {
            case Screen.Title:
                return new PendingTurn(0, Instance, screen, "title", null, null, null, "Title screen", "title");

            case Screen.Party:
                return new PendingTurn(
                    0,
                    Instance,
                    screen,
                    "party",
                    table?.SeatOf(PartyTable.HostMember)?.Name,
                    null,
                    campaign,
                    $"Making party ({session.Party.Count}) for {session.Campaign?.Name ?? campaign}",
                    $"party:{campaign}:{session.Party.Count}");

            case Screen.Combat when session.Combat is CombatObservation combat:
            {
                if (combat.Phase == CombatPhase.Ended)
                {
                    return new PendingTurn(
                        0,
                        Instance,
                        screen,
                        "combat-ended",
                        table?.SeatOf(table.Leader)?.Name,
                        null,
                        campaign,
                        $"Combat ended after round {combat.Round} (continue)",
                        $"combat-ended:{combat.Round}:{combat.Facts.Count}");
                }

                CombatDecision? decision = combat.PendingDecision;
                string kind = decision?.Options is { Count: > 0 } ? "combat-decision" : "combat-action";
                string? actor = decision?.ActorId ?? combat.ActiveActorId;
                string? seat = SeatForCombatActor(session, actor);
                string actorName = combat.Combatants.FirstOrDefault(member => member.Id == actor)?.Name ?? actor ?? "fighter";
                string summary = decision?.Options is { Count: > 0 }
                    ? $"Round {combat.Round}: {actorName} decision ({decision.Options.Count} options)"
                    : $"Round {combat.Round}: {actorName}'s turn";
                string key = $"{kind}:{decision?.Id ?? "none"}:{actor}:{seat}:{combat.Round}:{combat.Facts.Count}";
                return new PendingTurn(0, Instance, screen, kind, seat, actor, campaign, summary, key);
            }

            case Screen.Play when session.Runner is CampaignRunner runner:
            {
                CampaignState state = runner.State;
                string? seat = table?.SeatOf(table.Leader)?.Name;
                if (state.Ended)
                {
                    return new PendingTurn(
                        0,
                        Instance,
                        screen,
                        "ended",
                        seat,
                        null,
                        campaign,
                        "The adventure has ended.",
                        $"ended:{state.Commands}");
                }

                string kind;
                string summary;
                IReadOnlyList<(int Number, string Label)> menu = runner.MenuOptions();
                if (menu.Count > 0)
                {
                    kind = "menu";
                    seat = table is not null ? "voters" : null;
                    summary = $"Menu ({menu.Count} choices): {string.Join(" | ", menu.Take(4).Select(opt => $"{opt.Number}. {opt.Label}"))}";
                }
                else if (runner.AskPrompt() is AskFact ask)
                {
                    kind = "ask";
                    string speaker = string.IsNullOrWhiteSpace(ask.Speaker) ? "NPC" : ask.Speaker;
                    summary = $"Talking to {speaker} (topics: {string.Join(", ", ask.Topics.Take(5))})";
                }
                else if (state.PendingShop is not null)
                {
                    kind = "shop";
                    summary = $"Shop at {state.Area.Name}";
                }
                else if (state.PendingTemple is not null)
                {
                    kind = "temple";
                    summary = $"Temple at {state.Area.Name}";
                }
                else if (state.PendingTraining is not null)
                {
                    kind = "training";
                    summary = $"Training at {state.Area.Name}";
                }
                else if (state.PendingTavern is not null)
                {
                    kind = "tavern";
                    summary = $"Tavern at {state.Area.Name}";
                }
                else if (state.PendingVault is not null)
                {
                    kind = "vault";
                    summary = $"Vault at {state.Area.Name}";
                }
                else
                {
                    kind = "play";
                    summary = $"{state.Area.Name} [{state.X}, {state.Y}] facing {Facings.Name(state.Facing)}";
                }

                int votes = table?.Votes.Count ?? 0;
                string key = $"{kind}:{seat}:{state.Area.QualifiedId}:{state.X},{state.Y}:{state.Facing}:{state.Commands}:{votes}";
                return new PendingTurn(0, Instance, screen, kind, seat, null, campaign, summary, key);
            }

            default:
                return new PendingTurn(0, Instance, screen, screen, null, null, campaign, screen, screen);
        }
    }

    private static string? SeatForCombatActor(GameSession session, string? actorId)
    {
        if (session.Table is not PartyTable table || actorId is null)
        {
            return null;
        }

        if (session.CombatMetadata?.Participants.FirstOrDefault(p => p.Id == actorId)?.PartyIndex is int partyIndex)
        {
            uint owner = table.OwnerOf(partyIndex);
            return table.SeatOf(owner)?.Name;
        }

        return table.SeatOf(table.Leader)?.Name;
    }
}
