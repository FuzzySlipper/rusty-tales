using System.Globalization;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Inference;

namespace RustyTales.Game;

/// <summary>
/// Translates typed in-game console commands (from the <c>&gt;_</c> bar or
/// <c>tales.play</c>) into canonical <c>tales.command.v1</c> payloads so
/// keyboard/agent commands pass through the exact same <see cref="GameCommands"/>
/// and <see cref="PartyTable"/> rules as UI buttons.
/// </summary>
internal static class ConsoleCommands
{
    /// <summary>
    /// Parses <paramref name="rawCommand"/> against <paramref name="session"/>.
    /// Returns <c>true</c> with a non-null <paramref name="payload"/> to dispatch,
    /// <c>true</c> with a null <paramref name="payload"/> for a read-only local
    /// notice (<c>help</c>, <c>combat inspect</c>), or <c>false</c> with an
    /// explanatory refusal in <paramref name="localNotice"/>.
    /// </summary>
    public static bool TryTranslate(
        GameSession session,
        string rawCommand,
        out JsonObject? payload,
        out string? localNotice)
    {
        payload = null;
        localNotice = null;

        string trimmed = rawCommand.Trim();
        if (trimmed.StartsWith('/'))
        {
            trimmed = trimmed[1..].TrimStart();
        }

        if (trimmed.Length == 0)
        {
            localNotice = HelpFor(session);
            return true;
        }

        // Chat / say messages carry natural prose (apostrophes, quotes, punctuation), so handle before shell tokenization.
        int firstSpace = trimmed.IndexOf(' ');
        string firstWord = (firstSpace < 0 ? trimmed : trimmed[..firstSpace]).ToLowerInvariant();
        if (firstWord is "chat" or "say")
        {
            return TryChat(trimmed, out payload, out localNotice);
        }

        (List<string>? tokenList, string? tokenError) = CombatScript.Tokenize(trimmed);
        if (tokenError is not null || tokenList is null || tokenList.Count == 0)
        {
            localNotice = tokenError ?? HelpFor(session);
            return false;
        }

        string[] words = tokenList.ToArray();
        string verb = words[0].ToLowerInvariant();

        if (verb is "help" or "?")
        {
            if (words.Length == 2 && words[1].Equals("all", StringComparison.OrdinalIgnoreCase) && session.Screen == Screen.Play && session.Runner is CampaignRunner runnerAll)
            {
                localNotice = HelpAllFor(session, runnerAll);
                return true;
            }

            if (words.Length >= 2 && TryConsoleCommandHelp(words[1].ToLowerInvariant(), out string? consoleTopicHelp))
            {
                localNotice = consoleTopicHelp;
                return true;
            }

            if (words.Length > 1 && session.Screen == Screen.Play)
            {
                payload = new JsonObject
                {
                    ["action"] = "play",
                    ["command"] = $"help {string.Join(" ", words[1..])}",
                };
                return true;
            }

            localNotice = HelpFor(session);
            return true;
        }

        // Session / UI / hosted commands reachable on any active screen.
        switch (verb)
        {
            case "save" when IsSlotCommand(words):
                payload = new JsonObject
                {
                    ["action"] = "save",
                    ["slot"] = NormalizeSaveSlot(words.Length == 2 ? words[1] : GameCommands.DefaultSlot),
                };
                return true;
            case "load" when IsSlotCommand(words):
                payload = new JsonObject
                {
                    ["action"] = "load",
                    ["slot"] = NormalizeSaveSlot(words.Length == 2 ? words[1] : GameCommands.DefaultSlot),
                };
                return true;
            case "inventory" or "inv":
                return TryInventory(session, words, out payload, out localNotice);
            case "spells" when session.Screen != Screen.Play || words.Length >= 3:
                return TrySpells(session, words, memorise: false, out payload, out localNotice);
            case "memorise" or "memorize" when session.Screen != Screen.Play || words.Length >= 3:
                return TrySpells(session, words, memorise: true, out payload, out localNotice);
            case "memorize" when session.Screen == Screen.Play:
                payload = new JsonObject
                {
                    ["action"] = "play",
                    ["command"] = words.Length == 1 ? "memorise" : $"memorise {string.Join(' ', words[1..])}",
                };
                return true;
            case "combatmode" or "combat-mode":
                return TryCombatMode(session, words, out payload, out localNotice);
            case "helpers":
                return TryHelpers(session, words, out payload, out localNotice);
            case "pass-lead":
                return TryPassLead(session, words, out payload, out localNotice);
            case "claim-character":
                return TryClaimCharacter(session, words, out payload, out localNotice);
            case "quit" when words.Length == 1:
                payload = new JsonObject { ["action"] = "quit" };
                return true;
            case "continue" when words.Length == 1 && session.Screen == Screen.Combat:
                payload = new JsonObject { ["action"] = "continue" };
                return true;
            case "skip-video" when words.Length == 1:
                payload = new JsonObject { ["action"] = "skip-video" };
                return true;
            case "skip" when words.Length == 1:
                payload = new JsonObject
                {
                    ["action"] = session.ActiveVignette is { Finished: false } ? "vignette-skip" : "skip-video",
                };
                return true;
            case "next" when words.Length == 1 && session.ActiveVignette is { Finished: false }:
                payload = new JsonObject { ["action"] = "vignette-next" };
                return true;
            case "vignette" when words.Length == 2 && words[1].Equals("next", StringComparison.OrdinalIgnoreCase):
                payload = new JsonObject { ["action"] = "vignette-next" };
                return true;
            case "vignette" when words.Length == 2 && words[1].Equals("skip", StringComparison.OrdinalIgnoreCase):
                payload = new JsonObject { ["action"] = "vignette-skip" };
                return true;
            case "decide" when words.Length == 1 && session.Screen == Screen.Play && session.Table is not null:
                payload = new JsonObject { ["action"] = "decide" };
                return true;
            case "journal" when words.Length >= 2 && words[1].Equals("verbose", StringComparison.OrdinalIgnoreCase):
            {
                bool next = words.Length == 2
                    ? !session.VerboseJournal
                    : words[2].ToLowerInvariant() switch
                    {
                        "on" or "true" or "1" => true,
                        "off" or "false" or "0" => false,
                        "toggle" => !session.VerboseJournal,
                        _ => !session.VerboseJournal,
                    };
                payload = new JsonObject { ["action"] = "verbose-journal", ["verbose"] = next };
                return true;
            }
            case "movement" when words.Length is 1 or 2:
            {
                if (words.Length == 1)
                {
                    localNotice = $"Movement mode: {session.EffectiveMovementMode} (stride {session.EffectiveStepStride:0.##}m, turn {session.EffectiveTurnStepDegrees:0.#}°).";
                    return true;
                }

                string arg = words[1].ToLowerInvariant();
                string? nextMode = arg switch
                {
                    "free" => "free",
                    "step" => "step",
                    "default" => null,
                    "toggle" => string.Equals(session.EffectiveMovementMode, "step", StringComparison.OrdinalIgnoreCase) ? "free" : "step",
                    _ => "?",
                };
                if (nextMode == "?")
                {
                    localNotice = "Usage: movement [free|step|toggle|default]";
                    return false;
                }

                payload = new JsonObject { ["action"] = "movement-mode", ["mode"] = nextMode };
                return true;
            }
            case "option" when words.Length >= 3:
            {
                string optId = words[1];
                string rawVal = string.Join(' ', words.Skip(2));
                JsonNode valNode = rawVal.ToLowerInvariant() switch
                {
                    "true" or "on" => JsonValue.Create(true)!,
                    "false" or "off" => JsonValue.Create(false)!,
                    _ when decimal.TryParse(rawVal, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal d) => JsonValue.Create(d)!,
                    _ => JsonValue.Create(rawVal)!,
                };
                payload = new JsonObject { ["action"] = "module-option", ["id"] = optId, ["value"] = valNode };
                return true;
            }
            case "journal" when words.Length == 1 && session.Screen == Screen.Combat && session.Runner is not null:
                localNotice = string.Join("\n", session.Runner.FormatJournalLines());
                return true;
        }

        if (session.Screen == Screen.Combat)
        {
            return TryCombat(session, trimmed, words, out payload, out localNotice);
        }

        if (CombatScript.IsCombatCommand(trimmed))
        {
            localNotice = "No combat is active right now.";
            return false;
        }

        // Ordinary play commands pass straight to CampaignRunner via GameCommands.
        payload = new JsonObject
        {
            ["action"] = "play",
            ["command"] = trimmed,
        };
        return true;
    }

    // A save slot name never holds ':' and a module-qualified id always does, so
    // `load volley:musket` passes through to a domain's own `load` command.
    private static bool IsSlotCommand(string[] words)
    {
        return words.Length == 1 || (words.Length == 2 && !words[1].Contains(':'));
    }

    private static string NormalizeSaveSlot(string raw)
    {
        string trimmed = raw.Trim();
        return trimmed.Length > 0 && trimmed.All(char.IsAsciiDigit)
            ? $"slot-{trimmed}"
            : trimmed;
    }

    private static bool TryInventory(GameSession session, string[] words, out JsonObject? payload, out string? error)
    {
        payload = null;
        error = null;
        if (session.Screen != Screen.Play || session.Runner is null)
        {
            error = "Inventory is available on the exploration screen.";
            return false;
        }

        if (words.Length == 1)
        {
            payload = new JsonObject
            {
                ["action"] = "inventory",
                ["member"] = session.InventoryMember is null ? 0 : null,
            };
            return true;
        }

        if (words.Length == 2 && words[1].ToLowerInvariant() is "close" or "off" or "none")
        {
            payload = new JsonObject
            {
                ["action"] = "inventory",
                ["member"] = null,
            };
            return true;
        }

        if (words.Length == 2 && CampaignRunner.TryResolveMemberToken(session.Runner.State.Party, words[1], out int member)
            && member >= 1 && member <= session.Runner.State.Party.Count)
        {
            payload = new JsonObject
            {
                ["action"] = "inventory",
                ["member"] = member - 1,
            };
            return true;
        }

        error = "Usage: inventory [<member>|close] (e.g. `inventory 1`, `inventory party1`, `inventory close`).";
        return false;
    }

    private static bool TrySpells(GameSession session, string[] words, bool memorise, out JsonObject? payload, out string? error)
    {
        payload = null;
        error = null;
        string verb = memorise ? "memorise" : "spells";
        IReadOnlyList<Character> party = (IReadOnlyList<Character>?)session.Runner?.State.Party ?? [];
        if (party.Count == 0 || session.Rules is not RuleSet rules)
        {
            error = $"Open a campaign with a party before using `{verb}`.";
            return false;
        }

        if (words.Length < 3 || !CampaignRunner.TryResolveMemberToken(party, words[1], out int member) || member < 1 || member > party.Count)
        {
            error = $"Usage: {verb} <member> <spell-id...> | +<spell-id> | -<spell-id> | none";
            return false;
        }

        Character character = party[member - 1];
        string[] specs = words[2..];
        bool deltaMode = specs.All(spec => spec.StartsWith('+') || spec.StartsWith('-'));
        List<string> result = deltaMode
            ? (memorise ? [.. character.Memorised.Select(spell => spell.QualifiedId)] : [.. character.Spells.Select(spell => spell.QualifiedId)])
            : [];

        if (!deltaMode && specs.Length == 1 && specs[0].ToLowerInvariant() is "none" or "clear")
        {
            specs = [];
        }

        foreach (string raw in specs)
        {
            bool remove = deltaMode && raw.StartsWith('-');
            string idText = deltaMode ? raw[1..] : raw;
            if (rules.Find(DefinitionTypes.Spell, idText, out string? problem) is not Definition spell)
            {
                error = problem ?? $"There is no spell '{idText}'.";
                return false;
            }

            if (remove)
            {
                int idx = result.IndexOf(spell.QualifiedId);
                if (idx >= 0)
                {
                    result.RemoveAt(idx);
                }
            }
            else if (memorise || !result.Contains(spell.QualifiedId, StringComparer.Ordinal))
            {
                result.Add(spell.QualifiedId);
            }
        }

        payload = new JsonObject
        {
            ["action"] = memorise ? "memorise" : "spells",
            ["member"] = member - 1,
            ["spells"] = new JsonArray(result.Select(id => (JsonNode)id).ToArray()),
        };
        return true;
    }

    private static bool TryChat(string trimmed, out JsonObject? payload, out string? error)
    {
        payload = null;
        error = null;
        int space = trimmed.IndexOf(' ');
        string text = space >= 0 ? trimmed[(space + 1)..].Trim() : "";
        if (text.Length == 0)
        {
            error = "Usage: say <message> (or chat <message>)";
            return false;
        }

        payload = new JsonObject
        {
            ["action"] = "chat",
            ["text"] = text,
        };
        return true;
    }

    private static bool TryCombatMode(GameSession session, string[] words, out JsonObject? payload, out string? error)
    {
        payload = null;
        error = null;
        if (session.Runner is not CampaignRunner runner || runner.State.Party.Count == 0)
        {
            error = "Start a campaign before changing combat mode.";
            return false;
        }

        if (words.Length is < 2 or > 3)
        {
            error = "Usage: combatmode <auto|manual> [member] (e.g. `combatmode auto`, `combatmode manual party1`).";
            return false;
        }

        string modeToken = words[1].ToLowerInvariant();
        if (modeToken is not ("auto" or "automatic" or "manual"))
        {
            error = $"Combat mode must be auto or manual, not '{words[1]}'.";
            return false;
        }

        JsonObject result = new()
        {
            ["action"] = "combat-mode",
            ["mode"] = modeToken == "manual" ? "manual" : "auto",
        };
        if (words.Length == 3)
        {
            if (!CampaignRunner.TryResolveMemberToken(runner.State.Party, words[2], out int member)
                || member < 1
                || member > runner.State.Party.Count)
            {
                error = $"'{words[2]}' is not a party member (use 1..{runner.State.Party.Count}, party1, or character name).";
                return false;
            }

            result["member"] = member - 1;
        }

        payload = result;
        return true;
    }

    private static bool TryPassLead(GameSession session, string[] words, out JsonObject? payload, out string? error)
    {
        payload = null;
        error = null;
        if (session.Table is not PartyTable table)
        {
            error = "pass-lead is only used in a hosted multiplayer game.";
            return false;
        }

        if (words.Length != 2)
        {
            error = "Usage: pass-lead <seat-number|player-name>";
            return false;
        }

        Seat? target = uint.TryParse(words[1], NumberStyles.None, CultureInfo.InvariantCulture, out uint seatNumber)
            ? table.SeatOf(seatNumber)
            : table.Seats.FirstOrDefault(seat => string.Equals(seat.Name, words[1], StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            string seats = string.Join(", ", table.Seats.Where(seat => seat.Connected).Select(seat => $"{seat.Member}={seat.Name}"));
            error = $"No seated player matches '{words[1]}'. Connected seats: {seats}";
            return false;
        }

        payload = new JsonObject
        {
            ["action"] = "pass-lead",
            ["to"] = target.Member,
        };
        return true;
    }

    private static bool TryClaimCharacter(GameSession session, string[] words, out JsonObject? payload, out string? error)
    {
        payload = null;
        error = null;
        if (session.Table is not PartyTable table)
        {
            error = "claim-character is only used in a hosted multiplayer game.";
            return false;
        }

        if (session.Runner is not CampaignRunner runner || runner.State.Party.Count == 0)
        {
            error = "There are no party members to claim.";
            return false;
        }

        string? seatToken = words.Length switch
        {
            2 => null,
            3 => words[2],
            4 when words[2].Equals("to", StringComparison.OrdinalIgnoreCase) => words[3],
            _ => "?",
        };
        if (seatToken == "?")
        {
            error = "Usage: claim-character <member> [to <seat-number|player-name>]";
            return false;
        }

        if (!CampaignRunner.TryResolveMemberToken(runner.State.Party, words[1], out int oneBased)
            || oneBased < 1
            || oneBased > runner.State.Party.Count)
        {
            error = $"'{words[1]}' is not a party member (use 1..{runner.State.Party.Count}, party1, or character name).";
            return false;
        }

        JsonObject result = new()
        {
            ["action"] = "claim-character",
            ["member"] = oneBased - 1,
        };
        if (seatToken is not null)
        {
            Seat? target = uint.TryParse(seatToken, NumberStyles.None, CultureInfo.InvariantCulture, out uint seatNumber)
                ? table.SeatOf(seatNumber)
                : table.Seats.FirstOrDefault(seat => string.Equals(seat.Name, seatToken, StringComparison.OrdinalIgnoreCase));
            if (target is null)
            {
                string seats = string.Join(", ", table.Seats.Where(seat => seat.Connected).Select(seat => $"{seat.Member}={seat.Name}"));
                error = $"No seated player matches '{seatToken}'. Connected seats: {seats}";
                return false;
            }

            result["to"] = target.Member;
        }

        payload = result;
        return true;
    }

    private static bool TryCombat(GameSession session, string trimmed, string[] words, out JsonObject? payload, out string? notice)
    {
        payload = null;
        notice = null;
        CombatObservation? combat = session.Combat;
        if (combat is null)
        {
            notice = "No combat is active right now.";
            return false;
        }

        string verb = words[0].ToLowerInvariant();
        if (verb is "inspect" or "look" or "status" && words.Length == 1)
        {
            notice = DescribeCombat(combat);
            return true;
        }

        if (combat.Phase == CombatPhase.Ended)
        {
            notice = "The fight has ended. Type `continue` (or press Enter) to return to exploration.";
            return false;
        }

        CombatDecision? decision = combat.PendingDecision;

        // Canonical `combat ...` grammar shared with `tales play`.
        if (verb == "combat")
        {
            return TryCombatScript(session, combat, decision, trimmed, words, out payload, out notice);
        }

        // Ergonomic short combat commands for interactive console play.
        switch (verb)
        {
            case "end" or "pass" or "wait" or "end-turn":
                string? endActor = words.Length >= 2 && !(words.Length == 2 && string.Equals(words[1], "turn", StringComparison.OrdinalIgnoreCase))
                    ? ResolveCombatActor(session, combat, string.Join(' ', words[1..]), out notice)
                    : decision?.ActorId ?? combat.ActiveActorId;
                if (endActor is null)
                {
                    notice ??= "No active fighter is waiting to end their turn.";
                    return false;
                }

                payload = new JsonObject
                {
                    ["action"] = "combat-end-turn",
                    ["actor"] = endActor,
                };
                return true;

            case "auto" or "manual":
                if (words.Length == 2 && string.Equals(words[1], "all", StringComparison.OrdinalIgnoreCase))
                {
                    payload = new JsonObject
                    {
                        ["action"] = "combat-mode",
                        ["mode"] = verb == "manual" ? "manual" : "auto",
                    };
                    return true;
                }

                string? ctrlActor = words.Length >= 2
                    ? ResolveCombatActor(session, combat, string.Join(' ', words[1..]), out notice)
                    : decision?.ActorId ?? combat.ActiveActorId;
                if (ctrlActor is null)
                {
                    notice ??= "Name which party fighter to switch control for.";
                    return false;
                }

                payload = new JsonObject
                {
                    ["action"] = "combat-control",
                    ["actor"] = ctrlActor,
                    ["mode"] = verb,
                };
                return true;

            case "decline":
                if (decision is null || decision.Options is null)
                {
                    notice = "There is no optional combat decision waiting to decline.";
                    return false;
                }

                payload = new JsonObject
                {
                    ["action"] = "combat-decide",
                    ["decision"] = decision.Id,
                    ["option"] = null,
                };
                return true;

            case "decide":
                return TryShortDecide(decision, words, out payload, out notice);

            case "move":
                return TryShortMove(decision, words, out payload, out notice);

            case "act" or "attack" or "strike" or "shoot" or "use" or "cast":
                return TryShortOrder(session, combat, decision, verb, words, out payload, out notice);

            case "take-back":
                string? takeBackActor = words.Length >= 2
                    ? ResolveCombatActor(session, combat, string.Join(' ', words[1..]), out notice)
                    : decision?.ActorId;
                if (takeBackActor is null)
                {
                    notice ??= "Name whose orders to take back.";
                    return false;
                }

                payload = new JsonObject { ["action"] = "combat-take-back", ["actor"] = takeBackActor };
                return true;

            case "ready":
                payload = new JsonObject { ["action"] = "combat-ready" };
                return true;

            default:
                notice = $"In combat, type `inspect`, `attack [target]`, `act <action> [target]`, `move <x,y>`, `end`, `auto`/`manual`, `decide <option|decline>`, `continue`, or full `combat ...` commands. In simultaneous turns, also `take-back [actor]`, `ready` and `act <action> [target] --else <action> [target]`. Type `help` for details.";
                return false;
        }
    }

    private static bool TryCombatScript(
        GameSession session,
        CombatObservation combat,
        CombatDecision? decision,
        string trimmed,
        string[] words,
        out JsonObject? payload,
        out string? notice)
    {
        payload = null;
        notice = null;

        // Allow `combat end-turn` without actor and `combat decide <option>` without decision ID as console convenience.
        if (words.Length == 2 && string.Equals(words[1], "end-turn", StringComparison.OrdinalIgnoreCase))
        {
            if (decision?.ActorId is null && combat.ActiveActorId is null)
            {
                notice = "No active fighter is waiting to end their turn.";
                return false;
            }

            payload = new JsonObject
            {
                ["action"] = "combat-end-turn",
                ["actor"] = decision?.ActorId ?? combat.ActiveActorId,
            };
            return true;
        }

        if (words.Length == 3 && string.Equals(words[1], "decide", StringComparison.OrdinalIgnoreCase) && decision is not null && decision.Options is not null)
        {
            if (!string.Equals(words[2], decision.Id, StringComparison.Ordinal))
            {
                return TryShortDecide(decision, ["decide", words[2]], out payload, out notice);
            }
        }

        (CombatScriptCommand? parsed, string? parseError) = CombatScript.Parse(trimmed);
        if (parseError is not null || parsed is null)
        {
            notice = parseError ?? CombatScript.Usage;
            return false;
        }

        switch (parsed)
        {
            case CombatInspectCommand:
                notice = DescribeCombat(combat);
                return true;
            case CombatAutoStepCommand:
                notice = "In live play, use `auto [actor]` or `combat control <actor> auto` to let AI take over.";
                return false;
            case CombatContinueCommand:
                payload = new JsonObject { ["action"] = "combat-continue" };
                return true;
            case CombatControlCommand control:
            {
                string? actor = ResolveCombatActor(session, combat, control.ActorId, out notice);
                if (actor is null)
                {
                    return false;
                }

                payload = new JsonObject
                {
                    ["action"] = "combat-control",
                    ["actor"] = actor,
                    ["mode"] = control.Mode == CombatControlMode.Automatic ? "auto" : "manual",
                };
                return true;
            }
            case CombatEndTurnCommand endTurn:
            {
                string? actor = ResolveCombatActor(session, combat, endTurn.ActorId, out notice);
                if (actor is null)
                {
                    return false;
                }

                payload = new JsonObject
                {
                    ["action"] = "combat-end-turn",
                    ["actor"] = actor,
                };
                return true;
            }
            case CombatDecisionCommand decide:
            {
                string? option = decide.OptionId;
                if (option is not null && decision?.Options is not null)
                {
                    option = ResolveDecisionOption(decision.Options, option) ?? option;
                }

                payload = new JsonObject
                {
                    ["action"] = "combat-decide",
                    ["decision"] = decide.DecisionId,
                    ["option"] = option,
                };
                return true;
            }
            case CombatTakeBackCommand takeBack:
            {
                string? actor = ResolveCombatActor(session, combat, takeBack.ActorId, out notice);
                payload = actor is null ? null : new JsonObject { ["action"] = "combat-take-back", ["actor"] = actor };
                return payload is not null;
            }
            case CombatReadyCommand:
                payload = new JsonObject { ["action"] = "combat-ready" };
                return true;
            case CombatSurrenderCommand:
                payload = new JsonObject { ["action"] = "combat-surrender" };
                return true;
            case CombatDisengageCommand:
                payload = new JsonObject { ["action"] = "combat-disengage" };
                return true;
            case CombatUseActionCommand useAction:
                payload = ActionPayload(session, combat, decision, useAction, out notice);
                return payload is not null;
            case CombatMoveCommand move:
            {
                string? actor = ResolveCombatActor(session, combat, move.ActorId, out notice);
                if (actor is null)
                {
                    return false;
                }

                CombatActionChoice? matchedChoice = null;
                if (decision is not null && string.Equals(decision.ActorId, actor, StringComparison.Ordinal))
                {
                    matchedChoice = ResolveActionChoice(decision.Actions, move.ActionId, out string? ambiguityNotice);
                    if (ambiguityNotice is not null)
                    {
                        notice = ambiguityNotice;
                        return false;
                    }
                }
                string choiceId = matchedChoice?.Id ?? move.ActionId;
                List<string> targets = ResolveTargets(session, combat, matchedChoice?.Targets, [move.TargetId], out notice);
                if (notice is not null)
                {
                    return false;
                }

                payload = BuildCombatActionPayload(actor, choiceId, targets, move.Path);
                return true;
            }
            default:
                notice = CombatScript.Usage;
                return false;
        }
    }

    /// <summary>An action's payload with its names resolved, its fallback's too, or null and why there is none.</summary>
    private static JsonObject? ActionPayload(GameSession session, CombatObservation combat, CombatDecision? decision, CombatUseActionCommand useAction, out string? notice)
    {
        if (ResolveCombatActor(session, combat, useAction.ActorId, out notice) is not string actor)
        {
            return null;
        }

        CombatActionChoice? matchedChoice = null;
        if (decision is not null && string.Equals(decision.ActorId, actor, StringComparison.Ordinal))
        {
            matchedChoice = ResolveActionChoice(decision.Actions, useAction.ActionId, out notice);
            if (notice is not null)
            {
                return null;
            }
        }

        List<string> targets = ResolveTargets(session, combat, matchedChoice?.Targets, useAction.TargetIds, out notice);
        if (notice is not null)
        {
            return null;
        }

        Cell? targetCell = useAction.TargetCell;
        if (targetCell is null && !string.IsNullOrWhiteSpace(useAction.Direction)
            && CombatGeometry.TryParseDirection(useAction.Direction, out int dx, out int dy)
            && combat.Combatants.FirstOrDefault(m => string.Equals(m.Id, actor, StringComparison.Ordinal))?.Position is Cell pos)
        {
            targetCell = new Cell(pos.X + dx, pos.Y + dy);
        }

        JsonObject payload = BuildCombatActionPayload(actor, matchedChoice?.Id ?? useAction.ActionId, targets, useAction.Path, useAction.Power, targetCell);
        if (useAction.Otherwise is CombatUseActionCommand otherwise)
        {
            if (ActionPayload(session, combat, decision, otherwise, out notice) is not JsonObject fallback)
            {
                return null;
            }

            payload["otherwise"] = fallback;
        }

        return payload;
    }

    private static bool TryShortDecide(CombatDecision? decision, string[] words, out JsonObject? payload, out string? notice)
    {
        payload = null;
        notice = null;
        if (decision is null || decision.Options is null)
        {
            notice = "No optional combat decision is waiting.";
            return false;
        }

        if (words.Length != 2)
        {
            string options = string.Join(", ", decision.Options.Select(option => $"{option.Name} ({option.Id})"));
            notice = $"Usage: decide <option|decline>. Options: {options}";
            return false;
        }

        if (words[1].Equals("decline", StringComparison.OrdinalIgnoreCase) || words[1].Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            payload = new JsonObject
            {
                ["action"] = "combat-decide",
                ["decision"] = decision.Id,
                ["option"] = null,
            };
            return true;
        }

        string? resolved = ResolveDecisionOption(decision.Options, words[1]);
        if (resolved is null)
        {
            string options = string.Join(", ", decision.Options.Select(option => $"{option.Name} ({option.Id})"));
            notice = $"'{words[1]}' is not a waiting decision option. Options: {options}, or decline.";
            return false;
        }

        payload = new JsonObject
        {
            ["action"] = "combat-decide",
            ["decision"] = decision.Id,
            ["option"] = resolved,
        };
        return true;
    }

    internal static bool TryShortMove(CombatDecision? decision, string[] words, out JsonObject? payload, out string? notice)
    {
        payload = null;
        notice = null;
        if (decision is null)
        {
            notice = "No fighter is waiting for a move.";
            return false;
        }

        List<CombatActionChoice> allMoveActions = decision.Actions
            .Where(action => action.IsMoveAction && action.FreeMoves is { Count: > 0 })
            .ToList();
        if (allMoveActions.Count == 0)
        {
            notice = "No tactical free-move action is available right now.";
            return false;
        }

        int x;
        int y;
        if (words.Length == 2)
        {
            string[] pair = words[1].Split(',', StringSplitOptions.TrimEntries);
            if (pair.Length != 2
                || !int.TryParse(pair[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out x)
                || !int.TryParse(pair[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out y))
            {
                notice = "Usage: move <x,y> (or move <x> <y>).";
                return false;
            }
        }
        else if (words.Length == 3
            && int.TryParse(words[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out x)
            && int.TryParse(words[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out y))
        {
        }
        else
        {
            notice = "Usage: move <x,y> (or move <x> <y>).";
            return false;
        }

        // Only use ordinary walking movement for `move <x,y>` — never silently spend MP or item charges
        // on spell/item teleports (such as Blink) even after the walk budget is spent.
        List<CombatActionChoice> walkActions = allMoveActions
            .Where(action => action.SpellId is null && action.ItemId is null)
            .ToList();

        foreach (CombatActionChoice moveAction in walkActions)
        {
            CombatMoveChoice? step = moveAction.FreeMoves!.FirstOrDefault(move => move.Destination.X == x && move.Destination.Y == y);
            if (step is not null)
            {
                payload = BuildCombatActionPayload(decision.ActorId, moveAction.Id, [], step.Path);
                return true;
            }
        }

        CombatActionChoice? specialMatch = allMoveActions.FirstOrDefault(action =>
            (action.SpellId is not null || action.ItemId is not null)
            && action.FreeMoves!.Any(move => move.Destination.X == x && move.Destination.Y == y));
        List<CombatMoveChoice> reachable = walkActions.SelectMany(action => action.FreeMoves!).ToList();
        string sample = string.Join(", ", reachable.Take(12).Select(move => $"{move.Destination.X},{move.Destination.Y}"));
        string teleportHint = specialMatch is not null
            ? $" (reachable via {specialMatch.Name}: use `act {ShortActionId(specialMatch)}` or `combat action` to spend it)"
            : "";
        notice = reachable.Count == 0
            ? $"Cell ({x},{y}) is not reachable by walking (no walk movement remaining this turn){teleportHint}."
            : $"Cell ({x},{y}) is not reachable by walking{teleportHint}. Reachable: {sample}{(reachable.Count > 12 ? ", …" : "")}.";
        return false;
    }

    /// <summary>A short action, with after <c>--else</c> the one to fall back on in simultaneous turns.</summary>
    private static bool TryShortOrder(
        GameSession session,
        CombatObservation combat,
        CombatDecision? decision,
        string verb,
        string[] words,
        out JsonObject? payload,
        out string? notice)
    {
        int split = Array.IndexOf(words, "--else");
        if (split < 0)
        {
            return TryShortAction(session, combat, decision, verb, words, out payload, out notice);
        }

        if (!TryShortAction(session, combat, decision, verb, words[..split], out payload, out notice)
            || !TryShortAction(session, combat, decision, "act", ["act", .. words[(split + 1)..]], out JsonObject? fallback, out notice))
        {
            payload = null;
            return false;
        }

        payload!["otherwise"] = fallback;
        return true;
    }

    private static bool TryShortAction(
        GameSession session,
        CombatObservation combat,
        CombatDecision? decision,
        string verb,
        string[] words,
        out JsonObject? payload,
        out string? notice)
    {
        payload = null;
        notice = null;
        if (decision is null || decision.Actions.Count == 0)
        {
            notice = "No combat action is available right now.";
            return false;
        }

        CombatActionChoice? choice;
        string[] targetArgs;
        if (verb is "attack" or "strike" or "shoot")
        {
            int actorSide = combat.Combatants.FirstOrDefault(c => c.Id == decision.ActorId)?.Side ?? 0;
            List<CombatActionChoice> offensive = decision.Actions
                .Where(action => !action.IsMoveAction && IsOffensiveAction(action, actorSide))
                .ToList();
            List<CombatActionChoice> weaponAttacks = offensive
                .Where(action => action.SpellId is null && action.ItemCharges is null)
                .ToList();
            List<CombatActionChoice> candidates = weaponAttacks.Count > 0 ? weaponAttacks : offensive;

            if (verb == "shoot")
            {
                List<CombatActionChoice> ranged = candidates
                    .Where(action => (action.Range is decimal r && r > 1)
                        || action.ActionId.Contains("ranged", StringComparison.OrdinalIgnoreCase)
                        || action.Name.Contains("bow", StringComparison.OrdinalIgnoreCase)
                        || action.Name.Contains("shoot", StringComparison.OrdinalIgnoreCase)
                        || action.Name.Contains("loose", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (ranged.Count > 0)
                {
                    candidates = ranged;
                }
            }
            else if (verb == "strike")
            {
                List<CombatActionChoice> melee = candidates
                    .Where(action => (action.Range is null or <= 1)
                        || action.ActionId.Contains("melee", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (melee.Count > 0)
                {
                    candidates = melee;
                }
            }

            List<CombatActionChoice> distinctWeapons = PreferItemBacked(DistinctActionChoices(candidates));
            if (distinctWeapons.Count == 0)
            {
                notice = "No legal attack action is in range right now. Move closer or type `inspect` to see legal actions.";
                return false;
            }

            if (distinctWeapons.Count > 1)
            {
                string options = string.Join(", ", distinctWeapons.Select(action => $"{action.Name} ({action.Id})"));
                notice = $"Multiple attack actions are available: {options}. Specify the weapon/action name or exact choice ID with `act <action> <target>`.";
                return false;
            }

            choice = distinctWeapons[0];
            targetArgs = words[1..];
        }
        else
        {
            if (words.Length < 2)
            {
                string list = string.Join(", ", DistinctActionChoices(decision.Actions).Select(action => $"{action.Name} ({ShortActionId(action)})"));
                notice = $"Usage: {verb} <action> [target...]. Available: {list}.";
                return false;
            }

            int actionIndex = 1;
            int consumedWords = 1;
            choice = ResolveActionPhrase(decision.Actions, words, actionIndex, out consumedWords, out string? ambiguityNotice);
            if (ambiguityNotice is not null)
            {
                notice = ambiguityNotice;
                return false;
            }

            if (choice is null && words.Length >= 3)
            {
                string? namedActor = ResolveCombatActor(session, combat, words[1], out _);
                if (namedActor is not null)
                {
                    if (!string.Equals(namedActor, decision.ActorId, StringComparison.Ordinal))
                    {
                        string activeName = combat.Combatants.FirstOrDefault(c => c.Id == decision.ActorId)?.Name ?? decision.ActorId;
                        string otherName = combat.Combatants.FirstOrDefault(c => c.Id == namedActor)?.Name ?? namedActor;
                        notice = combat.Plan is null
                            ? $"It is {activeName}'s turn, not {otherName}'s."
                            : $"{activeName} is asked for orders first. For {otherName}, use `combat action {namedActor} <action-id> [target-id...]`.";
                        return false;
                    }

                    actionIndex = 2;
                    choice = ResolveActionPhrase(decision.Actions, words, actionIndex, out consumedWords, out ambiguityNotice);
                    if (ambiguityNotice is not null)
                    {
                        notice = ambiguityNotice;
                        return false;
                    }
                }
            }

            if (choice is null)
            {
                string list = string.Join(", ", DistinctActionChoices(decision.Actions).Select(action => $"{action.Name} ({ShortActionId(action)})"));
                notice = $"'{words[actionIndex]}' is not a legal action now. Available: {list}.";
                return false;
            }

            targetArgs = words[(actionIndex + consumedWords)..];
        }

        int? power = null;
        if (targetArgs.Length > 0)
        {
            List<string> remainingTargetArgs = [];
            for (int argIndex = 0; argIndex < targetArgs.Length; argIndex++)
            {
                if (targetArgs[argIndex].Equals("--power", StringComparison.OrdinalIgnoreCase))
                {
                    if (argIndex + 1 >= targetArgs.Length || !int.TryParse(targetArgs[argIndex + 1], out int parsedPower))
                    {
                        notice = "Option '--power' requires an integer power level.";
                        return false;
                    }

                    power = parsedPower;
                    argIndex++;
                    continue;
                }

                remainingTargetArgs.Add(targetArgs[argIndex]);
            }

            targetArgs = [.. remainingTargetArgs];
        }

        // Allow `act <move-action> <x,y>` or `act <move-action> <x> <y>` (including Blink/step actions).
        if (choice.IsMoveAction && choice.FreeMoves is { Count: > 0 } && targetArgs.Length is 1 or 2
            && TryParseCellArgs(targetArgs, out int destX, out int destY))
        {
            CombatMoveChoice? step = choice.FreeMoves.FirstOrDefault(move => move.Destination.X == destX && move.Destination.Y == destY);
            if (step is not null)
            {
                payload = BuildCombatActionPayload(decision.ActorId, choice.Id, [], step.Path, power);
                return true;
            }

            string sample = string.Join(", ", choice.FreeMoves.Take(12).Select(move => $"{move.Destination.X},{move.Destination.Y}"));
            notice = $"Cell ({destX},{destY}) is not reachable with {choice.Name}. Reachable: {sample}{(choice.FreeMoves.Count > 12 ? ", …" : "")}.";
            return false;
        }

        List<string> targets;
        if (targetArgs.Length == 0)
        {
            if (choice.Targets.Count == 0)
            {
                targets = [];
            }
            else if (choice.TargetMode == "all" || choice.TargetMode == "group")
            {
                targets = choice.Targets.Select(target => target.Id).ToList();
            }
            else if (choice.Targets.Count == 1)
            {
                targets = [choice.Targets[0].Id];
            }
            else
            {
                string choices = string.Join(", ", choice.Targets.Select(target => $"{target.Name} ({target.Id})"));
                notice = $"Choose a target for {choice.Name}: {choices}.";
                return false;
            }
        }
        else
        {
            string joined = string.Join(' ', targetArgs);
            if (targetArgs.Length > 1 && TryResolveSingleTarget(combat, choice.Targets, joined, out string? singleTarget))
            {
                targets = [singleTarget!];
            }
            else
            {
                targets = ResolveTargets(session, combat, choice.Targets, targetArgs, out notice);
                if (notice is not null)
                {
                    return false;
                }
            }
        }

        // If this action requires a move path to reach the chosen target, pick the shortest legal path.
        IReadOnlyList<Cell>? path = null;
        if (targets.Count == 1 && choice.Moves.Count > 0)
        {
            CombatMoveChoice? move = choice.Moves
                .Where(option => option.TargetIds is null || option.TargetIds.Contains(targets[0], StringComparer.Ordinal))
                .OrderBy(option => option.Cost)
                .FirstOrDefault();
            path = move?.Path;
        }

        payload = BuildCombatActionPayload(decision.ActorId, choice.Id, targets, path, power);
        return true;
    }

    private static JsonObject BuildCombatActionPayload(
        string actorId,
        string choiceId,
        IReadOnlyList<string> targets,
        IReadOnlyList<Cell>? path,
        int? power = null,
        Cell? targetCell = null)
    {
        JsonObject payload = new()
        {
            ["action"] = "combat-action",
            ["actor"] = actorId,
            ["choice"] = choiceId,
            ["targets"] = new JsonArray(targets.Select(id => (JsonNode)id).ToArray()),
        };
        if (path is not null)
        {
            payload["path"] = new JsonArray(path.Select(cell => (JsonNode)new JsonObject
            {
                ["x"] = cell.X,
                ["y"] = cell.Y,
            }).ToArray());
        }

        if (power is int chosenPower)
        {
            payload["power"] = chosenPower;
        }

        if (targetCell is Cell cell)
        {
            payload["cell"] = new JsonObject { ["x"] = cell.X, ["y"] = cell.Y };
        }

        return payload;
    }

    private static string? ResolveCombatActor(GameSession session, CombatObservation combat, string token, out string? error)
    {
        error = null;
        if (combat.Combatants.FirstOrDefault(member => string.Equals(member.Id, token, StringComparison.OrdinalIgnoreCase)) is CombatantObservation exact)
        {
            return exact.Id;
        }

        if (session.Runner is not null
            && session.CombatMetadata is PendingCombatState pending
            && CampaignRunner.TryResolveMemberToken(session.Runner.State.Party, token, out int memberNumber)
            && memberNumber >= 1 && memberNumber <= session.Runner.State.Party.Count)
        {
            string characterId = session.Runner.State.Party[memberNumber - 1].Id;
            if (pending.Participants.FirstOrDefault(source => source.Id == characterId) is PendingCombatantSource participant)
            {
                return participant.Id;
            }
        }

        List<CombatantObservation> byName = combat.Combatants
            .Where(member => string.Equals(member.Name, token, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (byName.Count == 1)
        {
            return byName[0].Id;
        }

        string known = string.Join(", ", combat.Combatants.Select(member => $"{member.Name} ({member.Id})"));
        error = byName.Count > 1
            ? $"Multiple fighters are named '{token}'; use an ID: {known}."
            : $"No fighter matches '{token}'. Fighters: {known}.";
        return null;
    }

    private static bool IsOffensiveAction(CombatActionChoice action, int actorSide)
    {
        if (action.TargetKind is "enemy" or "all_enemies" or "enemy_group")
        {
            return true;
        }

        if (action.TargetKind is "self" or "ally" or "all_allies" or "ally_group")
        {
            return false;
        }

        return action.Targets.Any(target => target.Side != actorSide);
    }

    private static List<CombatActionChoice> DistinctActionChoices(IEnumerable<CombatActionChoice> actions)
    {
        return actions
            .GroupBy(choice => (choice.Name, choice.ActionId, choice.ItemId, choice.SpellId))
            .Select(group => group.First())
            .ToList();
    }

    private static List<CombatActionChoice> PreferItemBacked(List<CombatActionChoice> choices)
    {
        if (choices.Count <= 1)
        {
            return choices;
        }

        List<CombatActionChoice> itemBacked = choices
            .Where(choice => choice.IsEquipmentUse || choice.ItemId is not null)
            .ToList();
        return itemBacked.Count > 0 ? itemBacked : choices;
    }

    private static CombatActionChoice? ResolveActionPhrase(
        IReadOnlyList<CombatActionChoice> actions,
        string[] words,
        int startIndex,
        out int consumedWords,
        out string? ambiguityNotice)
    {
        consumedWords = 1;
        ambiguityNotice = null;
        int maxEnd = words.Length;

        // Try longest multi-word action name first (e.g. `act Scroll of Hold Person Shadow Crossbowman 1`).
        string? firstAmbiguity = null;
        for (int end = maxEnd; end > startIndex; end--)
        {
            string phrase = string.Join(' ', words[startIndex..end]);
            CombatActionChoice? match = ResolveActionChoice(actions, phrase, out string? phraseAmbiguity);
            if (match is not null)
            {
                consumedWords = end - startIndex;
                return match;
            }

            if (phraseAmbiguity is not null && firstAmbiguity is null)
            {
                firstAmbiguity = phraseAmbiguity;
            }
        }

        ambiguityNotice = firstAmbiguity;
        return null;
    }

    private static CombatActionChoice? ResolveActionChoice(
        IReadOnlyList<CombatActionChoice> actions,
        string token,
        out string? ambiguityNotice)
    {
        ambiguityNotice = null;

        CombatActionChoice? exactById = actions.FirstOrDefault(choice => string.Equals(choice.Id, token, StringComparison.OrdinalIgnoreCase));
        if (exactById is not null)
        {
            return exactById;
        }

        Func<CombatActionChoice, bool>[] exactMatchers =
        [
            choice => string.Equals(choice.Name, token, StringComparison.OrdinalIgnoreCase),
            choice => string.Equals(choice.ActionId, token, StringComparison.OrdinalIgnoreCase),
            choice => string.Equals(ShortActionId(choice), token, StringComparison.OrdinalIgnoreCase),
            choice => choice.SpellId is not null && (string.Equals(choice.SpellId, token, StringComparison.OrdinalIgnoreCase) || string.Equals(LocalId(choice.SpellId), token, StringComparison.OrdinalIgnoreCase)),
            choice => choice.ItemId is not null && (string.Equals(choice.ItemId, token, StringComparison.OrdinalIgnoreCase) || string.Equals(LocalId(choice.ItemId), token, StringComparison.OrdinalIgnoreCase)),
        ];

        foreach (Func<CombatActionChoice, bool> matcher in exactMatchers)
        {
            List<CombatActionChoice> distinct = PreferItemBacked(DistinctActionChoices(actions.Where(matcher)));
            if (distinct.Count == 1)
            {
                return distinct[0];
            }

            if (distinct.Count > 1)
            {
                string options = string.Join(", ", distinct.Select(choice => $"{choice.Name} ({choice.Id})"));
                ambiguityNotice = $"'{token}' matches multiple actions: {options}. Specify the full action/weapon name or exact choice ID.";
                return null;
            }
        }

        // Fall back to a unique case-insensitive substring match against display name or short ID (e.g. `act sunblade` or `act fireball`).
        List<CombatActionChoice> partial = DistinctActionChoices(actions.Where(choice =>
            choice.Name.Contains(token, StringComparison.OrdinalIgnoreCase)
            || ShortActionId(choice).Contains(token, StringComparison.OrdinalIgnoreCase)
            || (choice.ItemId is not null && LocalId(choice.ItemId).Contains(token, StringComparison.OrdinalIgnoreCase))));
        if (partial.Count == 1)
        {
            return partial[0];
        }

        if (partial.Count > 1)
        {
            string options = string.Join(", ", partial.Select(choice => $"{choice.Name} ({choice.Id})"));
            ambiguityNotice = $"'{token}' matches multiple actions: {options}. Specify a more specific name or exact choice ID.";
        }

        return null;
    }

    private static string? ResolveDecisionOption(IReadOnlyList<CombatDecisionOption> options, string token)
    {
        if (int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out int oneBased)
            && oneBased >= 1 && oneBased <= options.Count)
        {
            return options[oneBased - 1].Id;
        }

        return options.FirstOrDefault(option => string.Equals(option.Id, token, StringComparison.OrdinalIgnoreCase))?.Id
            ?? options.FirstOrDefault(option => string.Equals(option.Name, token, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private static List<string> ResolveTargets(
        GameSession session,
        CombatObservation combat,
        IReadOnlyList<CombatTargetChoice>? legalTargets,
        IReadOnlyList<string> rawTargets,
        out string? error)
    {
        error = null;
        List<string> resolved = [];
        foreach (string raw in rawTargets)
        {
            if (legalTargets is not null)
            {
                if (legalTargets.FirstOrDefault(target => string.Equals(target.Id, raw, StringComparison.OrdinalIgnoreCase)) is CombatTargetChoice exact)
                {
                    resolved.Add(exact.Id);
                    continue;
                }

                List<CombatTargetChoice> byName = legalTargets
                    .Where(target => string.Equals(target.Name, raw, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (byName.Count == 1)
                {
                    resolved.Add(byName[0].Id);
                    continue;
                }

                if (byName.Count > 1)
                {
                    string ids = string.Join(", ", byName.Select(target => $"{target.Name} ({target.Id})"));
                    error = $"Multiple legal targets are named '{raw}'; specify an ID: {ids}.";
                    return [];
                }
            }

            string? actor = ResolveCombatActor(session, combat, raw, out string? actorError);
            if (actor is null)
            {
                error = actorError;
                return [];
            }

            resolved.Add(actor);
        }

        return resolved;
    }

    private static string DescribeCombat(CombatObservation combat)
    {
        if (combat.Phase == CombatPhase.Ended)
        {
            return $"Combat ended (round {combat.Round}). Type `continue` to return to exploration.";
        }

        CombatDecision? decision = combat.PendingDecision;
        if (decision is null)
        {
            return $"Combat round {combat.Round}: waiting.";
        }

        CombatantObservation? actor = combat.Combatants.FirstOrDefault(member => member.Id == decision.ActorId);
        string who = actor is null ? decision.ActorId : $"{actor.Name} ({actor.Id})";
        if (decision.Options is { Count: > 0 })
        {
            string opts = string.Join(", ", decision.Options.Select((opt, idx) => $"{idx + 1}:{opt.Name}"));
            return $"Round {combat.Round} · {who} decision [{decision.Id}]: {opts} (use `decide <n|name|decline>`).";
        }

        List<string> parts = [];
        foreach (CombatActionChoice action in decision.Actions)
        {
            if (action.IsMoveAction && action.FreeMoves is { Count: > 0 })
            {
                parts.Add($"move ({action.FreeMoves.Count} cells, e.g. move {action.FreeMoves[0].Destination.X},{action.FreeMoves[0].Destination.Y})");
            }
            else
            {
                string targets = action.Targets.Count == 0
                    ? ""
                    : $" -> {string.Join("/", action.Targets.Select(target => $"{target.Name}[{target.Id}]"))}";
                parts.Add($"{ShortActionId(action)}{targets}");
            }
        }

        string endHint = decision.CanEndTurn ? " | end" : "";
        string line = $"Round {combat.Round} · {who}: {string.Join("; ", parts)}{endHint}";
        if (combat.Plan is not { Orders.Count: > 0 } plan)
        {
            return line;
        }

        string NameOf(string id) => combat.Combatants.FirstOrDefault(member => member.Id == id)?.Name ?? id;
        return $"{line} | take-back | ready\nOrders: {string.Join("; ", plan.Orders.Select(order => $"{NameOf(order.ActorId)}: {order.Describe(NameOf)}"))}";
    }

    private static string ShortActionId(CombatActionChoice action) => LocalId(action.ActionId);

    private static string LocalId(string qualifiedId)
    {
        int colon = qualifiedId.IndexOf(':');
        return colon >= 0 && colon < qualifiedId.Length - 1 ? qualifiedId[(colon + 1)..] : qualifiedId;
    }

    private static bool TryResolveSingleTarget(
        CombatObservation combat,
        IReadOnlyList<CombatTargetChoice>? legalTargets,
        string candidate,
        out string? resolvedId)
    {
        resolvedId = null;
        if (legalTargets is not null)
        {
            List<CombatTargetChoice> byName = legalTargets
                .Where(target => string.Equals(target.Name, candidate, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (byName.Count == 1)
            {
                resolvedId = byName[0].Id;
                return true;
            }
        }

        List<CombatantObservation> allByName = combat.Combatants
            .Where(member => string.Equals(member.Name, candidate, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (allByName.Count == 1)
        {
            resolvedId = allByName[0].Id;
            return true;
        }

        return false;
    }

    /// <summary>Concise text readout of one party member's worn gear and pack cells (<c>A1</c>, <c>C5</c>, …) for console callers.</summary>
    public static string DescribeInventory(GameSession session, int? memberIndex)
    {
        if (session.Runner is not CampaignRunner runner)
        {
            return "Inventory is available on the exploration screen.";
        }

        if (memberIndex is not int index)
        {
            return "Closed inventory.";
        }

        if (index < 0 || index >= runner.State.Party.Count)
        {
            return "No such party member.";
        }

        Character character = runner.State.Party[index];
        List<string> worn = [];
        for (int i = 0; i < character.Equipment.Count; i++)
        {
            worn.Add(character.Equipment.CopyAt(i).DisplayName);
        }

        PackRules packs = runner.Packs;
        Pack pack = packs.PackOf(runner.State, character);
        List<string> packEntries = [];
        for (int cell = 0; cell < pack.Cells.Count; cell++)
        {
            if (pack.CopyAt(cell) is ItemCopy copy)
            {
                packEntries.Add($"{packs.FormatCell(cell)}:{copy.DisplayName}");
            }
        }

        string wornText = worn.Count == 0 ? "none" : string.Join(", ", worn);
        string packName = packs.Shared ? "Party pack" : $"{character.Name}'s pack";
        string packText = packEntries.Count == 0
            ? $"empty (0/{packs.Spaces})"
            : $"({packEntries.Count}/{packs.Spaces}): {string.Join(", ", packEntries)}";
        return $"{character.Name} — Worn: {wornText} | {packName} {packText}";
    }

    private static bool TryParseCellArgs(string[] args, out int x, out int y)
    {
        x = 0;
        y = 0;
        if (args.Length == 1)
        {
            string[] pair = args[0].Split(',', StringSplitOptions.TrimEntries);
            return pair.Length == 2
                && int.TryParse(pair[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out x)
                && int.TryParse(pair[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out y);
        }

        return args.Length == 2
            && int.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out x)
            && int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out y);
    }

    private static bool TryHelpers(
        GameSession session,
        string[] words,
        out JsonObject? payload,
        out string? localNotice)
    {
        payload = null;
        localNotice = null;
        HelpersConfig cfg = session.Helpers.Config;

        if (words.Length == 1 || words[1].Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            string mode = HelpersConfig.FormatMode(session.Helpers.Mode);
            string endpoint = session.Helpers.ActiveBaseUrl is string url ? $" @ {url}" : "";
            string sidecar = session.Helpers.Mode == HelpersMode.Bundled
                ? (session.Helpers.IsSidecarRunning ? " (running)" : " (idle)")
                : "";
            string pending = session.PendingSirSuggestion is string s
                ? $" · pending confirm: '{s}'"
                : "";
            localNotice = $"Helpers: {mode}{sidecar}{endpoint} · sir={(cfg.Sir.Enabled ? "on" : "off")} osiris={(cfg.Osiris.Enabled ? "on" : "off")} porter={(cfg.Porter.Enabled ? "on" : "off")}{pending}";
            return true;
        }

        string sub = words[1].ToLowerInvariant();
        if (sub is "disable" or "off")
        {
            payload = new JsonObject
            {
                ["action"] = "helpers-config",
                ["mode"] = "disabled",
            };
            return true;
        }

        if (sub is "enable" or "on")
        {
            string mode = words.Length >= 3 ? words[2].ToLowerInvariant() : "bundled";
            if (!HelpersConfig.TryParseMode(mode, out HelpersMode parsed) || parsed == HelpersMode.Disabled)
            {
                localNotice = "Usage: helpers enable [bundled|remote] [url]";
                return false;
            }

            JsonObject obj = new()
            {
                ["action"] = "helpers-config",
                ["mode"] = HelpersConfig.FormatMode(parsed),
                ["sir"] = true,
            };
            if (parsed == HelpersMode.Remote && words.Length >= 4)
            {
                obj["remoteUrl"] = words[3];
            }

            payload = obj;
            return true;
        }

        if (sub is "sir" or "osiris" or "porter" && words.Length >= 3)
        {
            bool? flag = words[2].ToLowerInvariant() switch
            {
                "on" or "true" or "enable" or "1" => true,
                "off" or "false" or "disable" or "0" => false,
                _ => null,
            };
            if (flag is null)
            {
                localNotice = $"Usage: helpers {sub} <on|off>";
                return false;
            }

            payload = new JsonObject
            {
                ["action"] = "helpers-config",
                [sub] = flag.Value,
            };
            return true;
        }

        localNotice = "Usage: helpers [status | enable [bundled|remote] [url] | disable | sir|osiris|porter <on|off>]";
        return false;
    }

    private static string HelpFor(GameSession session)
    {
        if (session.Screen == Screen.Play && session.Runner is CampaignRunner runner)
        {
            List<string> parts = [.. runner.ContextualCommandList()];
            RuleSet rules = runner.Rules;
            bool hasParty = runner.State.Party.Count > 0 || Core.Domains.PartyDomain.SizeOf(runner.State.Campaign).Max > 0;
            bool hasItems = rules.OfType(DefinitionTypes.Item).Any() || runner.State.Inventory.Copies.Any();
            bool hasSpells = hasParty && rules.OfType(DefinitionTypes.Spell).Any();
            bool hasCombats = rules.OfType(DefinitionTypes.Combat).Any();
            if (hasParty && hasItems)
            {
                parts.Add("inv [member|close]");
            }

            if (hasParty && hasCombats)
            {
                parts.Add("combatmode <auto|manual> [member]");
            }

            if (hasSpells)
            {
                parts.Add("spells/memorise");
            }

            if (session.Table is not null)
            {
                parts.Add("claim-character <member> [to <seat>]");
                parts.Add("pass-lead <seat>");
            }

            parts.Add("save [slot]");
            parts.Add("load [slot]");
            parts.Add("say <msg>");

            List<string> lines = [$"Play console: {string.Join(", ", parts)}."];
            IReadOnlyList<string> scriptSummaries = CampaignRunner.FormatScriptCommands(rules.Scripts);
            if (scriptSummaries.Count > 0)
            {
                lines.Add($"Module commands: {string.Join("; ", scriptSummaries)}.");
            }

            IReadOnlyList<Sdk.Scripts.ScriptCommandFormInfo> activeForms = runner.ActiveCommandForms(all: false);
            if (activeForms.Count > 0)
            {
                lines.Add($"Module command forms: {string.Join("; ", activeForms.Select(f => $"{f.Syntax} ({f.Description})"))}.");
            }

            lines.Add("Type 'help <command>' for details or 'help all' for every command.");
            return string.Join("\n", lines);
        }

        if (session.Screen == Screen.Play)
        {
            return "Play console: status, look, save [slot], load [slot], say <msg>. (Type 'help <command>' for details or 'help all' for every command.)";
        }

        return session.Screen switch
        {
            Screen.Combat => "Combat console: inspect, journal, attack [target name or actor-id e.g. 'attack Skeleton 2' / 'attack tale.goblin.4'], act <action> [target], move <x,y>, end [actor], auto [actor], manual [actor], combatmode <auto|manual> [member], decide <option|decline>, take-back [actor] and ready (orders of simultaneous turns, where act takes --else <action> [target]), continue (when fight ends), save [slot], load [slot], say <msg>, or full `combat ...` commands.",
            _ => "Console: save [slot], load [slot], spells/memorise, quit.",
        };
    }

    private static string HelpAllFor(GameSession session, CampaignRunner runner)
    {
        List<string> lines = [$"All commands: {CampaignRunner.CommandListFor(runner.Rules.Domains)}."];
        lines.Add("Console commands: inv [member|close], combatmode <auto|manual> [member], spells/memorise, claim-character <member> [to <seat>], pass-lead <seat>, helpers [status|enable|disable], save [slot], load [slot], say <msg>, quit.");
        IReadOnlyList<string> scriptSummaries = CampaignRunner.FormatScriptCommands(runner.Rules.Scripts);
        if (scriptSummaries.Count > 0)
        {
            lines.Add($"Module commands: {string.Join("; ", scriptSummaries)}.");
        }

        IReadOnlyList<Sdk.Scripts.ScriptCommandFormInfo> allForms = runner.ActiveCommandForms(all: true);
        if (allForms.Count > 0)
        {
            lines.Add($"Module command forms: {string.Join("; ", allForms.Select(f => f.Gate is null ? $"{f.Syntax} ({f.Description})" : $"{f.Syntax} [{f.Gate}] ({f.Description})"))}.");
        }

        lines.Add("Type 'help <command>' for usage and details on a specific command.");
        return string.Join("\n", lines);
    }

    private static bool TryConsoleCommandHelp(string verb, out string? text)
    {
        text = verb switch
        {
            "claim-character" => "Usage: claim-character <member> [to <seat-number|player-name>]\nClaims a party member for your seat in a hosted multiplayer game, or (for the host) assigns one to another connected seat.",
            "pass-lead" => "Usage: pass-lead <seat-number|player-name>\nPasses the party lead to another connected player seat in a hosted multiplayer game.",
            "save" => "Usage: save [slot]\nSaves the current campaign into a named save slot (default slot when omitted).",
            "load" => "Usage: load [slot]\nLoads a campaign from a named save slot (default slot when omitted).",
            "inv" or "inventory" => "Usage: inv [member|close]\nOpens or closes the inventory panel for a party member.",
            "combatmode" or "combat-mode" => "Usage: combatmode <auto|manual> [member]\nSwitches combat control between manual and automatic for the party or one member.",
            "helpers" => "Usage: helpers [status | enable [bundled|remote] [url] | disable | sir|osiris|porter <on|off>]\nInspects or configures opt-in local inference helpers.",
            "say" => "Usage: say <message>\nPosts a chat message to the game log (and hosted table players).",
            "quit" => "Usage: quit\nReturns from the current play session.",
            _ => null,
        };
        return text is not null;
    }
}
