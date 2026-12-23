using System.Text.Json;
using RustyTales.Core.Campaigns;

namespace RustyTales.Game;

/// <summary>One seat asking a hosted table to run an action.</summary>
/// <param name="Seen">The last host sequence that member had received.</param>
internal readonly record struct TableRequest(PartyTable Table, GameSession Session, uint Member, JsonElement Payload, ulong Seen)
{
    public bool Host => Member == PartyTable.HostMember;

    public bool Leader => Member == Table.Leader;

    public bool Owns(int partyIndex) => partyIndex >= 0 && Table.OwnerOf(partyIndex) == Member;

    public string? Text(string field) =>
        Payload.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public int? Number(string field) =>
        Payload.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number : null;
}

/// <summary>
/// One <c>tales.command.v1</c> action: every action the page, a key, the
/// console or a seat sends is listed here once, and
/// <see cref="GameCommands"/> refuses a name that isn't.
/// </summary>
/// <param name="Name">The payload's <c>action</c>.</param>
/// <param name="Local">Whether it only changes this player's own screen, settings or library, so a guest does it itself and a host's table isn't asked.</param>
/// <param name="Recorded">Whether <see cref="SessionRecorder"/> keeps it.</param>
/// <param name="Refusal">Why a seat at a hosted table may not send it now, in words for that player, or null when it may.</param>
internal sealed record GameAction(string Name, bool Local, bool Recorded, Func<TableRequest, string?> Refusal)
{
    private const string NotYours = "That character isn't yours.";

    public static IReadOnlyList<GameAction> All { get; } =
    [
        // This player's own screen, settings and library.
        Own("overlay"),
        Own("inventory"),
        Own("skip-video"),
        Own("vignette-next"),
        Own("vignette-skip"),
        Own("volume"),
        Own("ui-sound"),
        Own("skin"),
        Own("layout-config"),
        Own("ui-scale"),
        Own("verbose-journal"),
        Own("movement-mode"),
        Own("set-keybind"),
        Own("reset-keybinds"),
        Own("helpers-config"),
        Own("workbench-url"),
        Own("roll-scores"),
        Own("module-option"),
        Own("module-preview"),
        Own("module-install"),
        Own("module-updates"),
        Own("module-remove"),
        Own("module-cancel"),
        Own("stable-save"),
        Own("stable-export-party"),
        Own("stable-remove"),
        Own("stable-set-active"),
        Own("host"),
        Own("join"),
        Own("leave"),
        new("chat", Local: true, Recorded: true, _ => null),

        // The game itself, which a host's table decides on.
        Shared("refresh", Host),
        Shared("open", Host),
        Shared("campaign-new-game", Host),
        Shared("campaign-title", Host),
        Shared("begin", Host),
        Shared("quit", Host),
        Shared("save", Host, recorded: true),
        Shared("load", Host, recorded: true),
        Shared("stable-load-active", Host),
        Shared("debug-goto", Host, recorded: true),
        Shared("debug-event", Host, recorded: true),
        Shared("pass-lead", ask => ask.Leader || ask.Host ? null : "Only the leader can pass the lead.", recorded: true),
        Shared("decide", ask => ask.Leader ? null : "Only the leader can settle the vote early.", recorded: true),
        Shared("roll", MakingCharacters),
        Shared("stable-import", MakingCharacters),
        Shared("stable-import-json", MakingCharacters),
        Shared("drop", Owner),
        Shared("equip", Owner),
        Shared("skills", Owner),
        Shared("spells", Owner),
        Shared("memorise", Owner),
        Shared("reorder", ask => ask.Leader || ask.Host ? null : "Only the leader can reorder the party.", recorded: true),
        Shared("continue", ask => ask.Leader || ask.Host ? null : "The leader moves the party on after a fight.", recorded: true),
        Shared("pause", ask => ask.Leader || ask.Host ? null : "Only the leader can pause the clock.", recorded: true),
        Shared("play", ask => ask.Table.PlayRefusal(ask), recorded: true),
        Shared("combat-continue", ask => ask.Leader || ask.Host ? null : "The leader takes a stopped fight on.", recorded: true),
        Shared("combat-action", Fighter, recorded: true),
        Shared("combat-end-turn", Fighter, recorded: true),
        Shared("combat-take-back", Fighter, recorded: true),
        Shared("combat-ready", ask => ask.Leader || ask.Host ? null : "The leader starts the round before everyone is ready.", recorded: true),
        Shared("combat-control", Fighter, recorded: true),
        Shared("combat-mode", ask => ask.Number("member") is int member && !ask.Owns(member) && !ask.Host ? NotYours : null, recorded: true),
        Shared("combat-decide", Decision, recorded: true),
    ];

    private static readonly Dictionary<string, GameAction> ByName = All.ToDictionary(action => action.Name, StringComparer.Ordinal);

    public static GameAction? Find(string name) => ByName.GetValueOrDefault(name);

    private static GameAction Own(string name) =>
        new(name, Local: true, Recorded: false, ask => ask.Host ? null : $"'{name}' only changes the host's own screen or settings.");

    private static GameAction Shared(string name, Func<TableRequest, string?> refusal, bool recorded = false) =>
        new(name, Local: false, recorded, refusal);

    private static string? Host(TableRequest ask) => ask.Host ? null : "Only the host can do that.";

    private static string? Owner(TableRequest ask) => ask.Host || ask.Owns(ask.Number("member") ?? -1) ? null : NotYours;

    private static string? MakingCharacters(TableRequest ask) =>
        ask.Session.Screen == Screen.Party ? null : "Characters are made before the adventure begins.";

    private static string? Fighter(TableRequest ask) => ask.Table.Stale(ask) ?? ask.Table.FighterRefusal(ask, ask.Text("actor"));

    private static string? Decision(TableRequest ask) =>
        ask.Table.Stale(ask)
        ?? (ask.Session.Combat?.PendingDecision is { } decision && decision.Id == ask.Text("decision")
            ? ask.Table.FighterRefusal(ask, decision.ActorId)
            : "That choice is no longer waiting.");
}
