using System.Globalization;
using System.Text;

namespace RustyTales.Cli;

/// <summary>
/// <c>tales notes</c>: optional per-session Markdown mini-wiki for companion/sherpa agents.
/// Stored locally as human-readable <c>.md</c> files with frontmatter tags; never injected
/// into the Game or agent prompts automatically.
/// </summary>
internal static class NotesCommand
{
    private const string Usage = """
        Usage:
          tales notes sessions [--dir <root>] [--json]
          tales notes list [--tag <tag>] [--session <id>] [--dir <root>] [--json]
          tales notes get <name> [--session <id>] [--dir <root>] [--json]
          tales notes set <name> (<text...> | @<file> | --stdin) [--tag <t1,t2>]... [--append] [--session <id>] [--dir <root>] [--json]
          tales notes tag <name> (+<tag> | -<tag>)... [--session <id>] [--dir <root>] [--json]
          tales notes delete <name> [--session <id>] [--dir <root>] [--json]
          tales notes search <query> [--tag <tag>] [--session <id>] [--dir <root>] [--json]

        Notes live in <root>/<session>/<slug>.md as plain Markdown with tag frontmatter.
        Defaults: --dir $TALES_NOTES_DIR or .runtime/notebooks; --session $TALES_NOTES_SESSION or "default".
        """;

    internal sealed record NoteEntry(
        string Slug,
        string Name,
        IReadOnlyList<string> Tags,
        string Updated,
        string Body,
        string FilePath);

    public static int Run(IReadOnlyList<string> args, Output output, string workingDirectory)
    {
        if (args.Count == 0 || args[0] is "--help" or "-h" or "help")
        {
            if (args.Count == 0)
            {
                return output.UsageError(Usage.TrimEnd());
            }

            output.Line(Usage.TrimEnd());
            return TalesCli.Ok;
        }

        string sub = args[0];
        IEnumerable<string> rest = args.Skip(1);
        return sub switch
        {
            "sessions" => RunSessions(rest, output, workingDirectory),
            "list" => RunList(rest, output, workingDirectory),
            "get" => RunGet(rest, output, workingDirectory),
            "set" => RunSet(rest, output, workingDirectory),
            "tag" => RunTag(rest, output, workingDirectory),
            "delete" or "rm" => RunDelete(rest, output, workingDirectory),
            "search" => RunSearch(rest, output, workingDirectory),
            _ => output.UsageError($"Unknown notes subcommand '{sub}'.\n{Usage.TrimEnd()}"),
        };
    }

    private static int RunSessions(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--dir"], []);
        if (error is null && parsed.Positionals.Count != 0)
        {
            error = "Usage: tales notes sessions [--dir <root>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string root = ResolveRoot(parsed.Single("--dir"), workingDirectory);
        List<(string Session, int Count, string Path)> sessions = [];
        if (Directory.Exists(root))
        {
            foreach (string dir in Directory.GetDirectories(root).OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                string id = Path.GetFileName(dir);
                int count = Directory.GetFiles(dir, "*.md").Length;
                sessions.Add((id, count, dir));
            }
        }

        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = true,
                root,
                sessions = sessions.Select(item => new { session = item.Session, notes = item.Count, path = item.Path }),
            });
            return TalesCli.Ok;
        }

        if (sessions.Count == 0)
        {
            output.Line($"No note sessions yet under {root}.");
            return TalesCli.Ok;
        }

        foreach ((string id, int count, _) in sessions)
        {
            output.Line($"{id}  ({count} note{(count == 1 ? "" : "s")})");
        }

        return TalesCli.Ok;
    }

    private static int RunList(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--tag", "--session", "--dir"], []);
        if (error is null && parsed.Positionals.Count != 0)
        {
            error = "Usage: tales notes list [--tag <tag>] [--session <id>] [--dir <root>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        if (!TryResolveSessionDir(parsed, workingDirectory, out string sessionId, out string sessionDir, out string? sessionError))
        {
            return output.UsageError(sessionError!);
        }

        List<string> filterTags = ParseTags(parsed.All("--tag"));
        List<NoteEntry> notes = LoadAll(sessionDir)
            .Where(note => filterTags.All(tag => note.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)))
            .OrderByDescending(note => note.Updated, StringComparer.Ordinal)
            .ThenBy(note => note.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = true,
                session = sessionId,
                notes = notes.Select(note => new
                {
                    name = note.Name,
                    slug = note.Slug,
                    tags = note.Tags,
                    updated = note.Updated,
                    preview = FirstLinePreview(note.Body),
                }),
            });
            return TalesCli.Ok;
        }

        if (notes.Count == 0)
        {
            output.Line(filterTags.Count > 0
                ? $"No notes in session '{sessionId}' matching tag(s): {string.Join(", ", filterTags)}."
                : $"No notes in session '{sessionId}' yet.");
            return TalesCli.Ok;
        }

        foreach (NoteEntry note in notes)
        {
            string tagText = note.Tags.Count == 0 ? "" : $" [{string.Join(", ", note.Tags)}]";
            string preview = FirstLinePreview(note.Body);
            output.Line($"{note.Name}{tagText}" + (preview.Length > 0 ? $" — {preview}" : ""));
        }

        return TalesCli.Ok;
    }

    private static int RunGet(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--session", "--dir"], []);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = "Usage: tales notes get <name> [--session <id>] [--dir <root>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        if (!TryResolveSessionDir(parsed, workingDirectory, out string sessionId, out string sessionDir, out string? sessionError))
        {
            return output.UsageError(sessionError!);
        }

        string rawName = parsed.Positionals[0].Trim();
        if (!TrySlug(rawName, out string slug, out string? slugError))
        {
            return output.UsageError(slugError!);
        }

        string path = Path.Combine(sessionDir, $"{slug}.md");
        if (!File.Exists(path))
        {
            return Fail(output, "not-found", $"No note named '{rawName}' in session '{sessionId}'.");
        }

        NoteEntry note = ReadNote(path, slug);
        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = true,
                session = sessionId,
                note = new
                {
                    name = note.Name,
                    slug = note.Slug,
                    tags = note.Tags,
                    updated = note.Updated,
                    body = note.Body,
                },
            });
            return TalesCli.Ok;
        }

        output.Line($"# {note.Name}");
        if (note.Tags.Count > 0)
        {
            output.Line($"tags: {string.Join(", ", note.Tags)}");
        }

        output.Line($"updated: {note.Updated}");
        output.Line("");
        output.Line(note.Body);
        return TalesCli.Ok;
    }

    private static int RunSet(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--tag", "--session", "--dir"], ["--append", "--stdin"]);
        bool useStdin = parsed.Has("--stdin");
        if (error is null && ((useStdin && parsed.Positionals.Count != 1) || (!useStdin && parsed.Positionals.Count < 2)))
        {
            error = "Usage: tales notes set <name> (<text...> | @<file> | --stdin) [--tag <t1,t2>]... [--append] [--session <id>] [--dir <root>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        if (!TryResolveSessionDir(parsed, workingDirectory, out string sessionId, out string sessionDir, out string? sessionError))
        {
            return output.UsageError(sessionError!);
        }

        string rawName = parsed.Positionals[0].Trim();
        if (!TrySlug(rawName, out string slug, out string? slugError))
        {
            return output.UsageError(slugError!);
        }

        string bodyInput;
        if (useStdin)
        {
            bodyInput = Console.In.ReadToEnd().TrimEnd('\r', '\n');
        }
        else if (parsed.Positionals.Count == 2 && parsed.Positionals[1].StartsWith('@'))
        {
            string filePath = Path.GetFullPath(parsed.Positionals[1][1..], workingDirectory);
            if (!File.Exists(filePath))
            {
                return output.UsageError($"Note body file not found: {filePath}");
            }

            bodyInput = File.ReadAllText(filePath).TrimEnd('\r', '\n');
        }
        else
        {
            bodyInput = string.Join(' ', parsed.Positionals.Skip(1));
        }

        List<string> requestedTags = ParseTags(parsed.All("--tag"));
        bool append = parsed.Has("--append");
        string path = Path.Combine(sessionDir, $"{slug}.md");

        string finalName = rawName;
        string finalBody = bodyInput;
        List<string> finalTags = requestedTags;
        bool existed = File.Exists(path);
        if (existed)
        {
            NoteEntry existing = ReadNote(path, slug);
            if (append)
            {
                finalName = existing.Name;
                finalBody = string.IsNullOrWhiteSpace(existing.Body)
                    ? bodyInput
                    : $"{existing.Body}\n{bodyInput}";
                finalTags = existing.Tags
                    .Concat(requestedTags)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(tag => tag, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            else if (requestedTags.Count == 0)
            {
                finalTags = [.. existing.Tags];
            }
        }

        string updated = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        Directory.CreateDirectory(sessionDir);
        WriteNote(path, finalName, finalTags, updated, finalBody);

        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = true,
                session = sessionId,
                created = !existed,
                appended = existed && append,
                note = new
                {
                    name = finalName,
                    slug,
                    tags = finalTags,
                    updated,
                    body = finalBody,
                },
            });
            return TalesCli.Ok;
        }

        string verb = !existed ? "Created" : append ? "Appended to" : "Updated";
        string tagText = finalTags.Count == 0 ? "" : $" [{string.Join(", ", finalTags)}]";
        output.Line($"{verb} note '{finalName}'{tagText} in session '{sessionId}'.");
        return TalesCli.Ok;
    }

    private static int RunTag(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--session", "--dir"], []);
        if (error is null && parsed.Positionals.Count < 2)
        {
            error = "Usage: tales notes tag <name> (+<tag> | -<tag>)... [--session <id>] [--dir <root>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        if (!TryResolveSessionDir(parsed, workingDirectory, out string sessionId, out string sessionDir, out string? sessionError))
        {
            return output.UsageError(sessionError!);
        }

        string rawName = parsed.Positionals[0].Trim();
        if (!TrySlug(rawName, out string slug, out string? slugError))
        {
            return output.UsageError(slugError!);
        }

        string path = Path.Combine(sessionDir, $"{slug}.md");
        if (!File.Exists(path))
        {
            return Fail(output, "not-found", $"No note named '{rawName}' in session '{sessionId}'.");
        }

        NoteEntry existing = ReadNote(path, slug);
        List<string> tags = [.. existing.Tags];
        foreach (string op in parsed.Positionals.Skip(1))
        {
            string token = op.Trim();
            if (token.Length < 2 || token[0] is not ('+' or '-'))
            {
                return output.UsageError($"Tag change '{op}' must start with '+' or '-' (e.g. +goal -done).");
            }

            string tag = token[1..].Trim().ToLowerInvariant();
            if (tag.Length == 0)
            {
                return output.UsageError($"Tag change '{op}' has an empty tag name.");
            }

            if (token[0] == '+')
            {
                if (!tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                {
                    tags.Add(tag);
                }
            }
            else
            {
                tags.RemoveAll(existingTag => string.Equals(existingTag, tag, StringComparison.OrdinalIgnoreCase));
            }
        }

        tags = tags.OrderBy(tag => tag, StringComparer.OrdinalIgnoreCase).ToList();
        string updated = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        WriteNote(path, existing.Name, tags, updated, existing.Body);

        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = true,
                session = sessionId,
                note = new { name = existing.Name, slug, tags, updated },
            });
            return TalesCli.Ok;
        }

        output.Line($"Updated tags for '{existing.Name}': {(tags.Count == 0 ? "(none)" : string.Join(", ", tags))}");
        return TalesCli.Ok;
    }

    private static int RunDelete(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--session", "--dir"], []);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = "Usage: tales notes delete <name> [--session <id>] [--dir <root>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        if (!TryResolveSessionDir(parsed, workingDirectory, out string sessionId, out string sessionDir, out string? sessionError))
        {
            return output.UsageError(sessionError!);
        }

        string rawName = parsed.Positionals[0].Trim();
        if (!TrySlug(rawName, out string slug, out string? slugError))
        {
            return output.UsageError(slugError!);
        }

        string path = Path.Combine(sessionDir, $"{slug}.md");
        if (!File.Exists(path))
        {
            return Fail(output, "not-found", $"No note named '{rawName}' in session '{sessionId}'.");
        }

        File.Delete(path);
        if (output.Json)
        {
            output.WriteJson(new { ok = true, session = sessionId, deleted = rawName, slug });
            return TalesCli.Ok;
        }

        output.Line($"Deleted note '{rawName}' from session '{sessionId}'.");
        return TalesCli.Ok;
    }

    private static int RunSearch(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--tag", "--session", "--dir"], []);
        if (error is null && parsed.Positionals.Count == 0)
        {
            error = "Usage: tales notes search <query> [--tag <tag>] [--session <id>] [--dir <root>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        if (!TryResolveSessionDir(parsed, workingDirectory, out string sessionId, out string sessionDir, out string? sessionError))
        {
            return output.UsageError(sessionError!);
        }

        string query = string.Join(' ', parsed.Positionals).Trim();
        List<string> filterTags = ParseTags(parsed.All("--tag"));
        List<(NoteEntry Note, List<string> Snippets)> hits = [];
        foreach (NoteEntry note in LoadAll(sessionDir))
        {
            if (!filterTags.All(tag => note.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)))
            {
                continue;
            }

            bool titleMatch = note.Name.Contains(query, StringComparison.OrdinalIgnoreCase);
            bool tagMatch = note.Tags.Any(tag => tag.Contains(query, StringComparison.OrdinalIgnoreCase));
            List<string> matchedLines = note.Body
                .Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.Length > 0 && line.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Take(4)
                .ToList();
            if (titleMatch || tagMatch || matchedLines.Count > 0)
            {
                hits.Add((note, matchedLines));
            }
        }

        hits = hits
            .OrderByDescending(hit => hit.Note.Updated, StringComparer.Ordinal)
            .ThenBy(hit => hit.Note.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = true,
                session = sessionId,
                query,
                matches = hits.Select(hit => new
                {
                    name = hit.Note.Name,
                    slug = hit.Note.Slug,
                    tags = hit.Note.Tags,
                    updated = hit.Note.Updated,
                    snippets = hit.Snippets,
                }),
            });
            return TalesCli.Ok;
        }

        if (hits.Count == 0)
        {
            output.Line($"No notes matching '{query}' in session '{sessionId}'.");
            return TalesCli.Ok;
        }

        foreach ((NoteEntry note, List<string> snippets) in hits)
        {
            string tagText = note.Tags.Count == 0 ? "" : $" [{string.Join(", ", note.Tags)}]";
            output.Line($"{note.Name}{tagText}");
            foreach (string snippet in snippets)
            {
                output.Line($"  {snippet}");
            }
        }

        return TalesCli.Ok;
    }

    private static string ResolveRoot(string? explicitDir, string workingDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitDir))
        {
            return Path.GetFullPath(explicitDir.Trim(), workingDirectory);
        }

        if (Environment.GetEnvironmentVariable("TALES_NOTES_DIR") is { Length: > 0 } envDir)
        {
            return Path.GetFullPath(envDir.Trim(), workingDirectory);
        }

        return Path.GetFullPath(Path.Combine(".runtime", "notebooks"), workingDirectory);
    }

    private static bool TryResolveSessionDir(
        Arguments parsed,
        string workingDirectory,
        out string sessionId,
        out string sessionDir,
        out string? error)
    {
        string rawSession = parsed.Single("--session")?.Trim()
            ?? Environment.GetEnvironmentVariable("TALES_NOTES_SESSION")?.Trim()
            ?? "default";
        if (rawSession.Length is 0 or > 48
            || !rawSession.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.'))
        {
            sessionId = "";
            sessionDir = "";
            error = $"Session ID '{rawSession}' must use 1–48 letters, digits, '-', '_' or '.'.";
            return false;
        }

        if (rawSession is "." or ".." || rawSession.Contains("..", StringComparison.Ordinal))
        {
            sessionId = "";
            sessionDir = "";
            error = $"Session ID '{rawSession}' is not allowed.";
            return false;
        }

        sessionId = rawSession;
        sessionDir = Path.Combine(ResolveRoot(parsed.Single("--dir"), workingDirectory), sessionId);
        error = null;
        return true;
    }

    internal static bool TrySlug(string rawName, out string slug, out string? error)
    {
        StringBuilder builder = new();
        bool lastDash = false;
        foreach (char ch in rawName.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                builder.Append(ch);
                lastDash = false;
            }
            else if (ch is '-' or '_' or ' ' or ':' or '.')
            {
                if (builder.Length > 0 && !lastDash)
                {
                    builder.Append('-');
                    lastDash = true;
                }
            }
        }

        slug = builder.ToString().Trim('-');
        if (slug.Length == 0 || slug.Length > 80)
        {
            error = $"Note name '{rawName}' must include at least one letter or digit (max 80 characters).";
            return false;
        }

        error = null;
        return true;
    }

    private static List<string> ParseTags(IEnumerable<string> rawTagArgs)
    {
        List<string> tags = [];
        foreach (string arg in rawTagArgs)
        {
            foreach (string token in arg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string normalized = token.ToLowerInvariant();
                if (normalized.Length > 0 && !tags.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                {
                    tags.Add(normalized);
                }
            }
        }

        return tags.OrderBy(tag => tag, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<NoteEntry> LoadAll(string sessionDir)
    {
        if (!Directory.Exists(sessionDir))
        {
            return [];
        }

        List<NoteEntry> notes = [];
        foreach (string file in Directory.GetFiles(sessionDir, "*.md"))
        {
            string slug = Path.GetFileNameWithoutExtension(file);
            notes.Add(ReadNote(file, slug));
        }

        return notes;
    }

    private static NoteEntry ReadNote(string path, string slug)
    {
        string raw = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
        string name = slug;
        List<string> tags = [];
        string updated = File.GetLastWriteTimeUtc(path).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        string body = raw;

        if (raw.StartsWith("---\n", StringComparison.Ordinal))
        {
            int end = raw.IndexOf("\n---\n", 4, StringComparison.Ordinal);
            if (end >= 4)
            {
                string header = raw[4..end];
                body = raw[(end + 5)..].TrimEnd('\n');
                foreach (string line in header.Split('\n'))
                {
                    int colon = line.IndexOf(':');
                    if (colon <= 0)
                    {
                        continue;
                    }

                    string key = line[..colon].Trim().ToLowerInvariant();
                    string value = line[(colon + 1)..].Trim();
                    switch (key)
                    {
                        case "name" when value.Length > 0:
                            name = value;
                            break;
                        case "tags" when value.Length > 0:
                            tags = ParseTags([value]);
                            break;
                        case "updated" when value.Length > 0:
                            updated = value;
                            break;
                    }
                }
            }
        }

        return new NoteEntry(slug, name, tags, updated, body, path);
    }

    private static void WriteNote(string path, string name, IReadOnlyList<string> tags, string updated, string body)
    {
        StringBuilder sb = new();
        sb.AppendLine("---");
        sb.Append("name: ").AppendLine(name.Replace('\n', ' ').Replace('\r', ' '));
        sb.Append("tags: ").AppendLine(string.Join(", ", tags));
        sb.Append("updated: ").AppendLine(updated);
        sb.AppendLine("---");
        sb.AppendLine(body);
        File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
    }

    private static string FirstLinePreview(string body)
    {
        string first = body.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? "";
        return first.Length > 80 ? first[..77] + "..." : first;
    }

    private static int Fail(Output output, string rule, string message)
    {
        if (output.Json)
        {
            output.WriteJson(new { ok = false, diagnostics = new[] { new { rule, message } } });
        }
        else
        {
            output.Line($"error[{rule}] {message}");
        }

        return TalesCli.Invalid;
    }
}
