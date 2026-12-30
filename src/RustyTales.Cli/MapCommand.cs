using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Sdk;

namespace RustyTales.Cli;

/// <summary><c>tales map render</c> and <c>tales map dressing</c>: inspect an area's grid and voxel kit dressing as text or JSON.</summary>
internal static class MapCommand
{
    public const string Usage =
        "Usage: tales map render <area> --module <path> [--player] [--modules <dir>]...\n" +
        "       tales map dressing <area> --module <path> [--modules <dir>]...";

    public static int Run(IReadOnlyList<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        if (args.Count == 0)
        {
            return output.UsageError(Usage);
        }

        return args[0] switch
        {
            "render" => Render(args.Skip(1), output, workingDirectory, domains),
            "dressing" => Dressing(args.Skip(1), output, workingDirectory, domains),
            _ => output.UsageError(Usage),
        };
    }

    private static int Render(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--module", "--modules"], ["--player"]);
        if (error is null && (parsed.Positionals.Count != 1 || parsed.Single("--module") is null))
        {
            error = Usage;
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        ModuleSet set = ModuleSets.Load(
            Path.GetFullPath(parsed.Single("--module")!, workingDirectory),
            parsed.All("--modules").Select(directory => Path.GetFullPath(directory, workingDirectory)).ToList(),
            domains);
        if (set.Rules is null || !set.IsValid)
        {
            return output.ModuleErrors(set);
        }

        Definition? area = set.Rules.Find(DefinitionTypes.Area, parsed.Positionals[0], out string? problem);
        if (area is null)
        {
            return output.UsageError(problem!);
        }

        AreaMap map = AutoTiler.MapOf(set.Rules, area);
        Dictionary<(int X, int Y), string> markers = [];
        List<string> legend = [];
        if (area.Json.TryGetProperty("cells", out JsonElement cells))
        {
            foreach (JsonElement cell in cells.EnumerateArray())
            {
                (int x, int y) = (cell.GetProperty("at")[0].GetInt32(), cell.GetProperty("at")[1].GetInt32());
                List<string> notes = [];
                string mark = "  ";
                if (cell.TryGetProperty("event", out JsonElement evt))
                {
                    bool once = cell.TryGetProperty("once", out JsonElement onceFlag) && onceFlag.GetBoolean();
                    string facing = cell.TryGetProperty("facing", out JsonElement facingFlag) ? facingFlag.GetString()! : "";
                    mark = "!" + (facing.Length > 0 ? Arrow(facing) : once ? '1' : ' ');
                    notes.Add($"event {evt.GetString()}{(once ? ", once" : "")}{(facing.Length > 0 ? $", facing {facing}" : "")}");
                }

                if (cell.TryGetProperty("darkness", out JsonElement darkEl) && darkEl.GetBoolean())
                {
                    if (mark == "  ")
                    {
                        mark = "DK";
                    }

                    notes.Add("darkness");
                }

                if (cell.TryGetProperty("antimagic", out JsonElement antiEl) && antiEl.GetBoolean())
                {
                    if (mark == "  ")
                    {
                        mark = "AM";
                    }

                    notes.Add("antimagic");
                }

                if (cell.TryGetProperty("spinner", out JsonElement spinEl) && spinEl.GetBoolean())
                {
                    if (mark == "  ")
                    {
                        mark = "SP";
                    }

                    notes.Add("spinner");
                }

                if (cell.TryGetProperty("zone", out JsonElement zone))
                {
                    notes.Add($"zone {zone.GetString()}");
                }

                if (cell.TryGetProperty("backdrop", out JsonElement backdrop))
                {
                    notes.Add($"backdrop {backdrop.GetString()}");
                }

                markers[(x, y)] = mark;
                legend.Add($"[{x}, {y}] {string.Join("; ", notes)}");
            }
        }

        foreach (JsonProperty entry in area.Json.GetProperty("entries").EnumerateObject())
        {
            (int x, int y) = (entry.Value.GetProperty("at")[0].GetInt32(), entry.Value.GetProperty("at")[1].GetInt32());
            string facing = entry.Value.GetProperty("facing").GetString()!;
            markers[(x, y)] = $"{Arrow(facing)}{char.ToUpperInvariant(entry.Name[0])}";
            legend.Add($"[{x}, {y}] entry {entry.Name}, facing {facing}");
        }

        string rendered = map.Render(markers, parsed.Has("--player"));
        if (output.Json)
        {
            output.WriteJson(new { ok = true, area = area.QualifiedId, name = area.Name, width = map.Width, height = map.Height, wrap = map.Wrap, rows = rendered.TrimEnd('\n').Split('\n'), legend });
            return TalesCli.Ok;
        }

        output.Line($"{area.Name} ({area.QualifiedId}), {map.Width} x {map.Height}{(map.Wrap ? " (toroidal wrap)" : "")}; x runs east, y south, from 0");
        output.Line(rendered.TrimEnd('\n'));
        output.Line("Legend: '--' '|' wall, 'DD' 'D' door, 'SS' 'S' secret door, '^^' 'vv' '>' '<' one-way; DK dark, AM anti-magic, SP spinner, !1 once-only event, !<arrow> event when facing that way, <arrow><letter> entry.");
        foreach (string line in legend)
        {
            output.Line($"  {line}");
        }

        return TalesCli.Ok;
    }

    private static int Dressing(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--module", "--modules"], []);
        if (error is null && (parsed.Positionals.Count != 1 || parsed.Single("--module") is null))
        {
            error = Usage;
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        ModuleSet set = ModuleSets.Load(
            Path.GetFullPath(parsed.Single("--module")!, workingDirectory),
            parsed.All("--modules").Select(directory => Path.GetFullPath(directory, workingDirectory)).ToList(),
            domains);
        if (set.Rules is null || !set.IsValid)
        {
            return output.ModuleErrors(set);
        }

        Definition? area = set.Rules.Find(DefinitionTypes.Area, parsed.Positionals[0], out string? problem);
        if (area is null)
        {
            return output.UsageError(problem!);
        }

        VoxelDressing? dressing = VoxelDressing.Read(set.Rules, area);
        if (dressing is null)
        {
            return output.UsageError($"Area '{area.QualifiedId}' has no voxel kit dressing.");
        }

        int cellResolution = dressing.Voxels.Resolution;
        List<object> jsonGroups = [];
        List<string> lines = [];
        foreach (IGrouping<VoxelWall?, VoxelLaid> on in dressing.Laid.GroupBy(piece => piece.Wall))
        {
            string header = on.Key is VoxelWall wall
                ? $"{Facings.Name(wall.Side)} wall from [{wall.X}, {wall.Y}], {wall.Length} by {wall.Height} voxels, {wall.Style!.Id}"
                : "floors and ceilings";
            lines.Add(header);
            List<object> pieces = [];
            foreach (IGrouping<string, string> places in on.GroupBy(
                piece => piece.Piece.Id,
                piece => on.Key is null ? $"[{piece.Face.Corner.X / cellResolution}, {piece.Face.Corner.Z / cellResolution}]" : $"{piece.Left}/{piece.Low}"))
            {
                string[] positions = places.ToArray();
                lines.Add($"  {places.Key} at {string.Join(", ", positions)}");
                pieces.Add(new { piece = places.Key, at = positions });
            }

            jsonGroups.Add(new
            {
                surface = header,
                wall = on.Key is VoxelWall w
                    ? new { side = Facings.Name(w.Side), x = w.X, y = w.Y, length = w.Length, height = w.Height, style = w.Style!.Id }
                    : null,
                pieces,
            });
        }

        if (output.Json)
        {
            output.WriteJson(new { ok = true, area = area.QualifiedId, name = area.Name, groups = jsonGroups });
            return TalesCli.Ok;
        }

        foreach (string line in lines)
        {
            output.Line(line);
        }

        return TalesCli.Ok;
    }

    private static char Arrow(string facing) => facing switch
    {
        "north" => '^',
        "east" => '>',
        "south" => 'v',
        _ => '<',
    };
}
