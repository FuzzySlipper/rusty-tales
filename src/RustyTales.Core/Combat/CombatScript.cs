using System.Globalization;

namespace RustyTales.Core.Combat;

/// <summary>
/// Parses the small, data-only command language shared by <c>tales play</c>
/// and the in-game console for a suspended live combat. Core's combat types
/// remain the only source of combat rules; this parser only turns IDs and
/// authored paths into those types.
/// </summary>
public static class CombatScript
{
    public const string Usage = "combat inspect | combat control <actor-id> auto|manual | combat action <actor-id> <action-id> [target-id...] [--target <id>]... [--targets <id>,...] [--path <x,y;x,y>] [--power <n>] [--else <action-id> [target-id...]] | combat move <actor-id> <action-id> <target-id> <x,y;x,y> | combat end-turn <actor-id> | combat take-back <actor-id> | combat ready | combat surrender | combat disengage | combat decide <decision-id> [option-id] | combat auto-step | combat continue";

    public static bool IsCombatCommand(string text) => text.Equals("combat", StringComparison.OrdinalIgnoreCase)
        || text.StartsWith("combat ", StringComparison.OrdinalIgnoreCase);

    public static (CombatScriptCommand? Command, string? Error) Parse(string text)
    {
        (List<string>? tokenList, string? tokenError) = Tokenize(text);
        if (tokenError is not null)
        {
            return (null, tokenError);
        }

        string[] words = tokenList!.ToArray();
        if (words.Length == 0 || !string.Equals(words[0], "combat", StringComparison.OrdinalIgnoreCase))
        {
            return (null, null);
        }

        if (words.Length < 2)
        {
            return (null, Usage);
        }

        return words[1].ToLowerInvariant() switch
        {
            "inspect" => Exact(words, 2, new CombatInspectCommand()),
            "auto-step" => Exact(words, 2, new CombatAutoStepCommand()),
            "continue" => Exact(words, 2, new CombatContinueCommand()),
            "control" => ParseControl(words),
            "action" => ParseAction(words),
            "move" => ParseMove(words),
            "end-turn" => words.Length == 3
                ? (new CombatEndTurnCommand(words[2]), null)
                : (null, Usage),
            "take-back" => words.Length == 3
                ? (new CombatTakeBackCommand(words[2]), null)
                : (null, Usage),
            "ready" => Exact(words, 2, new CombatReadyCommand()),
            "surrender" => Exact(words, 2, new CombatSurrenderCommand()),
            "disengage" => Exact(words, 2, new CombatDisengageCommand()),
            "decide" => ParseDecision(words),
            _ => (null, $"Unknown combat script command '{words[1]}'. Use: {Usage}"),
        };
    }

    public static CombatObservation EmptyObservation() => new(
        CombatPhase.NotStarted,
        0,
        null,
        null,
        null,
        null,
        [],
        []);

    /// <summary>Splits a command line into tokens, honouring single/double quotes and backslash escapes.</summary>
    public static (List<string>? Tokens, string? Error) Tokenize(string text)
    {
        List<string> words = [];
        System.Text.StringBuilder word = new();
        char quote = '\0';
        bool escaped = false;
        for (int i = 0; i < text.Length; i++)
        {
            char character = text[i];
            if (escaped)
            {
                word.Append(character);
                escaped = false;
                continue;
            }

            if (character == '\\' && quote != '\'')
            {
                escaped = true;
                continue;
            }

            if (quote != '\0')
            {
                if (character == quote)
                {
                    quote = '\0';
                }
                else
                {
                    word.Append(character);
                }

                continue;
            }

            if (character == '"')
            {
                quote = character;
            }
            else if (character == '\'' && word.Length == 0 && text.IndexOf('\'', i + 1) >= 0)
            {
                quote = character;
            }
            else if (char.IsWhiteSpace(character))
            {
                if (word.Length > 0)
                {
                    words.Add(word.ToString());
                    word.Clear();
                }
            }
            else
            {
                word.Append(character);
            }
        }

        if (escaped)
        {
            word.Append('\\');
        }

        if (quote != '\0')
        {
            return (null, "combat script has an unterminated quote.");
        }

        if (word.Length > 0)
        {
            words.Add(word.ToString());
        }

        return (words, null);
    }

    private static (CombatScriptCommand? Command, string? Error) Exact(string[] words, int count, CombatScriptCommand command)
    {
        return words.Length == count ? (command, null) : (null, Usage);
    }

    private static (CombatScriptCommand? Command, string? Error) ParseControl(string[] words)
    {
        if (words.Length != 4)
        {
            return (null, Usage);
        }

        if (!TryMode(words[3], out CombatControlMode mode))
        {
            return (null, $"combat control mode must be auto or manual, but was '{words[3]}'.");
        }

        return (new CombatControlCommand(words[2], mode), null);
    }

    private static (CombatScriptCommand? Command, string? Error) ParseAction(string[] words) =>
        words.Length < 4 ? (null, Usage) : ParseUse(words, 3);

    /// <summary>One action and its options from <paramref name="start"/> on; what follows <c>--else</c> is its fallback.</summary>
    private static (CombatUseActionCommand? Command, string? Error) ParseUse(string[] words, int start)
    {
        List<string> targets = [];
        IReadOnlyList<Cell>? path = null;
        int? power = null;
        Cell? targetCell = null;
        string? direction = null;
        CombatUseActionCommand? otherwise = null;
        for (int index = start + 1; index < words.Length; index++)
        {
            string word = words[index];
            if (word.Equals("--target", StringComparison.Ordinal))
            {
                if (++index >= words.Length || words[index].Length == 0)
                {
                    return (null, "combat action --target needs an actor ID.");
                }

                targets.Add(words[index]);
            }
            else if (word.Equals("--targets", StringComparison.Ordinal))
            {
                if (++index >= words.Length)
                {
                    return (null, "combat action --targets needs a comma-separated ID list.");
                }

                targets.AddRange(words[index].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
                if (targets.Count == 0)
                {
                    return (null, "combat action --targets needs at least one actor ID.");
                }
            }
            else if (word.Equals("--cell", StringComparison.Ordinal))
            {
                if (++index >= words.Length || !TryCell(words[index], out Cell parsedCell))
                {
                    return (null, "combat action --cell must be x,y with whole-number coordinates.");
                }

                targetCell = parsedCell;
            }
            else if (word.Equals("--dir", StringComparison.Ordinal))
            {
                if (++index >= words.Length || !CombatGeometry.TryParseDirection(words[index], out _, out _))
                {
                    return (null, "combat action --dir must be n, s, e, w, ne, nw, se, or sw.");
                }

                direction = words[index].Trim().ToLowerInvariant();
            }
            else if (word.Equals("--path", StringComparison.Ordinal))
            {
                if (++index >= words.Length)
                {
                    return (null, "combat action --path must be x,y;x,y.");
                }

                if (!TryPath(words[index], out path, out string? pathError))
                {
                    return (null, pathError ?? "combat action --path must be x,y;x,y.");
                }
            }
            else if (word.Equals("--power", StringComparison.Ordinal))
            {
                if (++index >= words.Length || !int.TryParse(words[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPower) || parsedPower < 1)
                {
                    return (null, "combat action --power needs a positive integer power level.");
                }

                power = parsedPower;
            }
            else if (word.Equals("--else", StringComparison.Ordinal))
            {
                if (index + 1 >= words.Length || words[index + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    return (null, "combat action --else needs an action ID, then that action's own targets and options.");
                }

                (otherwise, string? fallbackError) = ParseUse(words, index + 1);
                if (otherwise is null)
                {
                    return (null, fallbackError);
                }

                break;
            }
            else if (word.StartsWith("--", StringComparison.Ordinal))
            {
                return (null, $"Unknown combat action option '{word}'. Use: {Usage}");
            }
            else
            {
                targets.Add(word);
            }
        }

        return (new CombatUseActionCommand(words[2], words[start], targets, path, power, otherwise, targetCell, direction), null);
    }

    private static bool TryCell(string text, out Cell cell)
    {
        string[] coordinates = text.Split(',', StringSplitOptions.TrimEntries);
        if (coordinates.Length is 2 or 3
            && int.TryParse(coordinates[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int x)
            && int.TryParse(coordinates[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int y))
        {
            int floor = 0;
            if (coordinates.Length == 3 && !int.TryParse(coordinates[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out floor))
            {
                cell = default;
                return false;
            }

            cell = new Cell(x, y, floor);
            return true;
        }

        cell = default;
        return false;
    }

    private static (CombatScriptCommand? Command, string? Error) ParseMove(string[] words)
    {
        if (words.Length < 6)
        {
            return (null, Usage);
        }

        string pathText = words[5];
        if (pathText.Equals("--path", StringComparison.Ordinal))
        {
            if (words.Length != 7)
            {
                return (null, "combat move --path needs x,y;x,y.");
            }

            pathText = words[6];
        }
        else if (words.Length != 6)
        {
            return (null, Usage);
        }

        if (!TryPath(pathText, out IReadOnlyList<Cell>? path, out string? pathError))
        {
            return (null, pathError ?? "combat move path must be x,y;x,y.");
        }

        return (new CombatMoveCommand(words[2], words[3], words[4], path!), null);
    }

    private static (CombatScriptCommand? Command, string? Error) ParseDecision(string[] words)
    {
        if (words.Length is < 3 or > 4)
        {
            return (null, Usage);
        }

        string? option = words.Length == 4 && !words[3].Equals("none", StringComparison.OrdinalIgnoreCase)
            && !words[3].Equals("decline", StringComparison.OrdinalIgnoreCase)
            ? words[3]
            : null;
        return (new CombatDecisionCommand(words[2], option), null);
    }

    private static bool TryMode(string value, out CombatControlMode mode)
    {
        mode = value.ToLowerInvariant() switch
        {
            "auto" or "automatic" => CombatControlMode.Automatic,
            "manual" => CombatControlMode.Manual,
            _ => (CombatControlMode)(-1),
        };
        return mode is CombatControlMode.Automatic or CombatControlMode.Manual;
    }

    private static bool TryPath(string text, out IReadOnlyList<Cell>? path, out string? error)
    {
        List<Cell> cells = [];
        foreach (string point in text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            string[] coordinates = point.Split(',', StringSplitOptions.TrimEntries);
            if (coordinates.Length is not (2 or 3)
                || !int.TryParse(coordinates[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int x)
                || !int.TryParse(coordinates[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int y))
            {
                path = null;
                error = $"combat path point '{point}' must be x,y (or x,y,floor) with whole-number coordinates.";
                return false;
            }

            int floor = 0;
            if (coordinates.Length == 3 && !int.TryParse(coordinates[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out floor))
            {
                path = null;
                error = $"combat path point '{point}' must be x,y (or x,y,floor) with whole-number coordinates.";
                return false;
            }

            cells.Add(new Cell(x, y, floor));
        }

        if (cells.Count == 0)
        {
            path = null;
            error = "combat path needs at least one x,y point.";
            return false;
        }

        path = cells;
        error = null;
        return true;
    }
}

public abstract record CombatScriptCommand;
public sealed record CombatInspectCommand : CombatScriptCommand;
public sealed record CombatAutoStepCommand : CombatScriptCommand;
public sealed record CombatContinueCommand : CombatScriptCommand;
public sealed record CombatControlCommand(string ActorId, CombatControlMode Mode) : CombatScriptCommand;
public sealed record CombatUseActionCommand(string ActorId, string ActionId, IReadOnlyList<string> TargetIds, IReadOnlyList<Cell>? Path, int? Power = null, CombatUseActionCommand? Otherwise = null, Cell? TargetCell = null, string? Direction = null) : CombatScriptCommand
{
    public CombatCommand.UseAction ToAction(Cell? resolvedCell = null) => new(ActorId, ActionId, TargetIds, Path, Power, Otherwise?.ToAction(), resolvedCell ?? TargetCell);
}


public sealed record CombatMoveCommand(string ActorId, string ActionId, string TargetId, IReadOnlyList<Cell> Path) : CombatScriptCommand;
public sealed record CombatEndTurnCommand(string ActorId) : CombatScriptCommand;
public sealed record CombatTakeBackCommand(string ActorId) : CombatScriptCommand;
public sealed record CombatReadyCommand : CombatScriptCommand;
public sealed record CombatSurrenderCommand : CombatScriptCommand;
public sealed record CombatDisengageCommand : CombatScriptCommand;
public sealed record CombatDecisionCommand(string DecisionId, string? OptionId) : CombatScriptCommand;
