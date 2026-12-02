using System.Text;
using System.Text.RegularExpressions;

namespace RustyTales.Core.Authoring.Uaf;

/// <summary>One <c>\(BEGIN) ... \(END)</c> record parsed from a Dungeon Craft (UAF) flat-text database or design file.</summary>
public sealed class UafRecord
{
    private readonly Dictionary<string, List<string>> _fields = new(StringComparer.OrdinalIgnoreCase);

    public required string SourceFile { get; init; }

    public int StartLine { get; init; }

    public IReadOnlyDictionary<string, List<string>> Fields => _fields;

    public void Add(string key, string value)
    {
        if (!_fields.TryGetValue(key, out List<string>? values))
        {
            values = [];
            _fields[key] = values;
        }

        values.Add(value);
    }

    public void AppendToLast(string key, string continuation)
    {
        if (_fields.TryGetValue(key, out List<string>? values) && values.Count > 0)
        {
            values[^1] = values[^1].Length == 0 ? continuation : $"{values[^1]}\n{continuation}";
        }
    }

    public string? First(params string[] keys)
    {
        foreach (string key in keys)
        {
            if (_fields.TryGetValue(key, out List<string>? values) && values.Count > 0 && !string.IsNullOrWhiteSpace(values[0]))
            {
                return values[0].Trim();
            }
        }

        return null;
    }

    public IReadOnlyList<string> All(params string[] keys)
    {
        List<string> results = [];
        foreach (string key in keys)
        {
            if (_fields.TryGetValue(key, out List<string>? values))
            {
                foreach (string value in values)
                {
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        results.Add(value.Trim());
                    }
                }
            }
        }

        return results;
    }

    public bool Bool(string key, bool fallback = false)
    {
        string? raw = First(key);
        if (raw is null)
        {
            return fallback;
        }

        return raw.Equals("yes", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("true", StringComparison.OrdinalIgnoreCase)
            || raw == "1";
    }

    public int Int(string key, int fallback = 0)
    {
        string? raw = First(key);
        if (raw is null)
        {
            return fallback;
        }

        if (int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int exact))
        {
            return exact;
        }

        if (decimal.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out decimal dec))
        {
            return (int)decimal.Truncate(dec);
        }

        return fallback;
    }

    public decimal Decimal(string key, decimal fallback = 0)
    {
        string? raw = First(key);
        return raw is not null
            && decimal.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out decimal dec)
            ? dec
            : fallback;
    }
}

/// <summary>Parsed Dungeon Craft icon/sprite sheet specification (e.g. <c>icon_Orc.png,0,2,48,48</c>).</summary>
public sealed record UafIconSpec(string FileName, int? FrameCount, int? FrameWidth, int? FrameHeight);

/// <summary>
/// Parses Dungeon Craft (UAF) flat-text files delimited by <c>\(BEGIN)</c> and
/// <c>\(END)</c>, with <c>//</c> comments, <c>-</c> continuation lines, and
/// <c>\=</c> escaped equals signs.
/// </summary>
public static partial class UafTextParser
{
    public static List<UafRecord> ParseFile(string path, string? displayPath = null)
    {
        return Parse(File.ReadAllText(path), displayPath ?? Path.GetFileName(path));
    }

    public static List<UafRecord> Parse(string content, string sourceFile)
    {
        List<UafRecord> records = [];
        string normalized = content.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        string[] lines = normalized.Split('\n');

        UafRecord? current = null;
        string? lastKey = null;

        for (int index = 0; index < lines.Length; index++)
        {
            string raw = lines[index];
            string trimmed = raw.Trim();

            if (current is null)
            {
                if (trimmed.Equals("\\(BEGIN)", StringComparison.OrdinalIgnoreCase))
                {
                    current = new UafRecord { SourceFile = sourceFile, StartLine = index + 1 };
                    lastKey = null;
                }

                continue;
            }

            if (trimmed.Equals("\\(END)", StringComparison.OrdinalIgnoreCase))
            {
                string? name = current.First("name");
                if (!string.Equals(name, "template", StringComparison.OrdinalIgnoreCase))
                {
                    records.Add(current);
                }

                current = null;
                lastKey = null;
                continue;
            }

            if (trimmed.Length == 0 || trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            // Dungeon Craft continuation lines start with '-' in column 1 (used heavily for GPDL scripts).
            if (raw.StartsWith('-') && lastKey is not null)
            {
                string continuation = UnescapeValue(raw[1..]);
                current.AppendToLast(lastKey, continuation);
                continue;
            }

            int eq = FindUnescapedEquals(raw);
            if (eq < 0)
            {
                continue;
            }

            string key = raw[..eq].Trim();
            string value = UnescapeValue(raw[(eq + 1)..].Trim());
            if (key.Length == 0)
            {
                continue;
            }

            current.Add(key, value);
            lastKey = key;
        }

        return records;
    }

    private static int FindUnescapedEquals(string line)
    {
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '\\' && i + 1 < line.Length)
            {
                i++;
                continue;
            }

            if (line[i] == '=')
            {
                return i;
            }
        }

        return -1;
    }

    private static string UnescapeValue(string raw)
    {
        return raw.Replace("\\=", "=", StringComparison.Ordinal);
    }

    /// <summary>Strips Dungeon Craft's editor-only <c>|qualifier</c> suffix for player-facing display names.</summary>
    public static string DisplayName(string raw)
    {
        int bar = raw.IndexOf('|');
        string clean = bar >= 0 ? raw[..bar].Trim() : raw.Trim();
        return clean.Length > 0 ? clean : raw.Trim();
    }

    /// <summary>Produces a valid Tales definition ID (<c>[a-z][a-z0-9_]*</c>).</summary>
    public static string ToDefinitionId(string raw, string fallbackPrefix = "entry")
    {
        StringBuilder sb = new();
        bool lastUnderscore = false;
        foreach (char ch in raw.Trim().ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                sb.Append(ch);
                lastUnderscore = false;
            }
            else if (ch == '+')
            {
                if (sb.Length > 0 && !lastUnderscore)
                {
                    sb.Append('_');
                }

                sb.Append("plus_");
                lastUnderscore = true;
            }
            else if (ch == '-' && sb.Length > 0 && char.IsDigit(raw.Trim().LastOrDefault()))
            {
                if (!lastUnderscore)
                {
                    sb.Append('_');
                }

                sb.Append("minus_");
                lastUnderscore = true;
            }
            else if (!lastUnderscore && sb.Length > 0)
            {
                sb.Append('_');
                lastUnderscore = true;
            }
        }

        string id = sb.ToString().Trim('_');
        if (id.Length == 0)
        {
            id = fallbackPrefix;
        }
        else if (!char.IsAsciiLetter(id[0]))
        {
            id = $"{fallbackPrefix}_{id}";
        }

        return id;
    }

    /// <summary>Produces a valid Tales module ID (lowercase letters, digits, single hyphens, starting with a letter).</summary>
    public static string ToModuleId(string raw, string fallback = "uaf-import")
    {
        StringBuilder sb = new();
        bool lastDash = false;
        foreach (char ch in raw.Trim().ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                sb.Append(ch);
                lastDash = false;
            }
            else if (!lastDash && sb.Length > 0)
            {
                sb.Append('-');
                lastDash = true;
            }
        }

        string id = sb.ToString().Trim('-');
        if (id.Length == 0)
        {
            return fallback;
        }

        if (!char.IsAsciiLetter(id[0]))
        {
            id = $"uaf-{id}";
        }

        return id;
    }

    /// <summary>Normalizes Dungeon Craft dice text (for example <c>"1D6 + 0"</c>) to a clean Tales dice expression.</summary>
    public static string NormalizeDice(string? raw, string fallback = "1d4")
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        string cleaned = raw.Trim().Replace("D", "d", StringComparison.Ordinal);
        Match match = DiceRegex().Match(cleaned);
        if (!match.Success)
        {
            return int.TryParse(cleaned, out int flat) && flat > 0 ? flat.ToString() : fallback;
        }

        int count = int.Parse(match.Groups[1].Value);
        int sides = int.Parse(match.Groups[2].Value);
        int bonus = match.Groups[3].Success ? int.Parse(match.Groups[3].Value.Replace(" ", "", StringComparison.Ordinal)) : 0;
        if (count <= 0 || sides <= 0)
        {
            return Math.Max(1, bonus).ToString();
        }

        return bonus switch
        {
            0 => $"{count}d{sides}",
            > 0 => $"{count}d{sides} + {bonus}",
            < 0 => $"max(1, {count}d{sides} - {-bonus})",
        };
    }

    /// <summary>Extracts the filename portion of a Dungeon Craft art/sound field (for example <c>"icon_Orc.png,0,2,48,48..."</c>).</summary>
    public static string? ExtractFileName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string first = raw.Split(',')[0].Trim();
        if (first.Length == 0 || first.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return first.Replace('\\', '/');
    }

    /// <summary>
    /// Parses a Dungeon Craft <c>icon file</c> metadata tuple:
    /// <c>filename,delay,frameCount,frameWidth,frameHeight,...</c>.
    /// </summary>
    public static UafIconSpec? ParseIconSpec(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string[] parts = raw.Split(',', StringSplitOptions.TrimEntries);
        string? fileName = ExtractFileName(parts[0]);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        int? frameCount = parts.Length >= 3 && int.TryParse(parts[2], out int fc) && fc > 0 ? fc : null;
        int? frameWidth = parts.Length >= 4 && int.TryParse(parts[3], out int fw) && fw > 0 ? fw : null;
        int? frameHeight = parts.Length >= 5 && int.TryParse(parts[4], out int fh) && fh > 0 ? fh : null;
        return new UafIconSpec(fileName, frameCount, frameWidth, frameHeight);
    }

    [GeneratedRegex(@"^\s*(\d+)\s*d\s*(\d+)\s*([+-]\s*\d+)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex DiceRegex();
}
