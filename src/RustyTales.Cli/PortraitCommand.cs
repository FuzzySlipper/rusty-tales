using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Cli;

/// <summary>
/// <c>tales portrait</c>: crops busts from dressed figure sheets / VDTM atlases
/// into style-consistent square portraits and generates reactive state variants
/// (<c>hurt</c>, <c>critical</c>, <c>dead</c>, <c>guarding</c>, <c>poisoned</c>, <c>speaking</c>).
/// </summary>
internal static class PortraitCommand
{
    public const string Usage = """
        Usage:
          tales portrait crop <source-png> --out <out-png> [--size 96] [--head-ratio 0.46]
                              [--y-offset 0.0] [--frame 0] [--frame-size WxH] [--bg #141018]
                              [--state normal|hurt|critical|dead|poisoned|guarding|speaking] [--nearest] [--json]
          tales portrait states <base-png> --out-dir <dir> [--prefix <name>]
                                [--states hurt,critical,dead,guarding] [--json]
          tales portrait sync <module-dir> --asset <sheet-id> --out <out-png> [--size 96]
                              [--head-ratio 0.46] [--frame 0] [--bg #141018]
                              [--states hurt,critical,dead] [--nearest]
                              [--modules <dir>]... [--extension <id>]... [--json]
        """;

    public static int Run(IEnumerable<string> rawArgs, Output output, string workingDirectory, DomainRegistry domains)
    {
        List<string> args = rawArgs.Where(a => a != "--json").ToList();
        if (args.Count == 0)
        {
            output.Line(Usage);
            return TalesCli.Usage;
        }

        string sub = args[0];
        List<string> rest = args.Skip(1).ToList();
        return sub switch
        {
            "crop" => RunCrop(rest, output, workingDirectory),
            "states" => RunStates(rest, output, workingDirectory),
            "sync" => RunSync(rest, output, workingDirectory, domains),
            _ => Fail(output, $"Unknown portrait subcommand '{sub}'. Use crop, states, or sync."),
        };
    }

    private static int RunCrop(List<string> args, Output output, string workingDirectory)
    {
        if (args.Count == 0 || args[0].StartsWith("--", StringComparison.Ordinal))
        {
            return Fail(output, "Usage: tales portrait crop <source-png> --out <out-png> [--size 96] [--head-ratio 0.46] [--y-offset 0.0] [--frame 0] [--frame-size WxH] [--bg #141018] [--state normal|hurt|critical|dead|poisoned|guarding|speaking] [--nearest]");
        }

        string sourcePath = ResolvePath(args[0], workingDirectory);
        string? outPath = null;
        int size = 96;
        double headRatio = 0.46;
        double yOffset = 0.0;
        int frameIndex = 0;
        (int W, int H)? frameSize = null;
        (byte R, byte G, byte B) bg = (20, 16, 24);
        string state = "normal";
        bool nearest = false;

        for (int i = 1; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--out" when i + 1 < args.Count:
                    outPath = ResolvePath(args[++i], workingDirectory);
                    break;
                case "--size" when i + 1 < args.Count && int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int sz) && sz > 0:
                    size = sz;
                    break;
                case "--head-ratio" when i + 1 < args.Count && double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out double hr) && hr > 0.05 && hr <= 1.0:
                    headRatio = hr;
                    break;
                case "--y-offset" when i + 1 < args.Count && double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out double yo):
                    yOffset = yo;
                    break;
                case "--frame" when i + 1 < args.Count && int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int fi) && fi >= 0:
                    frameIndex = fi;
                    break;
                case "--frame-size" when i + 1 < args.Count:
                    if (!TryParseFrameSize(args[++i], out (int W, int H) parsed))
                    {
                        return Fail(output, "Invalid --frame-size (expected WxH, e.g. 128x160).");
                    }

                    frameSize = parsed;
                    break;
                case "--bg" when i + 1 < args.Count:
                    if (!TryParseHexRgb(args[++i], out bg))
                    {
                        return Fail(output, "Invalid --bg hex color (expected #rrggbb).");
                    }

                    break;
                case "--state" when i + 1 < args.Count:
                    state = args[++i].Trim().ToLowerInvariant();
                    break;
                case "--nearest":
                    nearest = true;
                    break;
                default:
                    return Fail(output, $"Unknown or incomplete option '{args[i]}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(outPath))
        {
            return Fail(output, "Missing required --out <out-png>.");
        }

        if (!File.Exists(sourcePath))
        {
            return Fail(output, $"Source PNG not found: {sourcePath}");
        }

        PngRgba source = PngRgba.Load(sourcePath);
        PngRgba frame = ExtractFrame(source, frameSize, frameIndex);
        PngRgba portrait = CropHeadBust(frame, size, headRatio, yOffset, bg, nearest);
        if (!string.Equals(state, "normal", StringComparison.OrdinalIgnoreCase))
        {
            ApplyStateGrade(portrait, state);
        }

        portrait.Save(outPath);

        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = true,
                source = sourcePath,
                output = outPath,
                width = portrait.Width,
                height = portrait.Height,
                state,
            });
        }
        else
        {
            output.Line($"Wrote {portrait.Width}x{portrait.Height} portrait ({state}) to {outPath}");
        }

        return TalesCli.Ok;
    }

    private static int RunStates(List<string> args, Output output, string workingDirectory)
    {
        if (args.Count == 0 || args[0].StartsWith("--", StringComparison.Ordinal))
        {
            return Fail(output, "Usage: tales portrait states <base-png> --out-dir <dir> [--prefix <name>] [--states hurt,critical,dead,guarding]");
        }

        string basePath = ResolvePath(args[0], workingDirectory);
        string? outDir = null;
        string? prefix = null;
        List<string> states = ["hurt", "critical", "dead", "guarding"];

        for (int i = 1; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--out-dir" when i + 1 < args.Count:
                    outDir = ResolvePath(args[++i], workingDirectory);
                    break;
                case "--prefix" when i + 1 < args.Count:
                    prefix = args[++i];
                    break;
                case "--states" when i + 1 < args.Count:
                    states = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(s => s.ToLowerInvariant())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    break;
                default:
                    return Fail(output, $"Unknown or incomplete option '{args[i]}'.");
            }
        }

        if (!File.Exists(basePath))
        {
            return Fail(output, $"Base portrait PNG not found: {basePath}");
        }

        outDir ??= Path.GetDirectoryName(basePath) ?? workingDirectory;
        prefix ??= Path.GetFileNameWithoutExtension(basePath);

        PngRgba source = PngRgba.Load(basePath);
        Dictionary<string, string> written = [];
        foreach (string state in states)
        {
            PngRgba copy = new(source.Width, source.Height, (byte[])source.Pixels.Clone());
            ApplyStateGrade(copy, state);
            string file = Path.Combine(outDir, $"{prefix}_{state}.png");
            copy.Save(file);
            written[state] = file;
        }

        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = true,
                source = basePath,
                width = source.Width,
                height = source.Height,
                variants = written,
            });
        }
        else
        {
            foreach ((string st, string file) in written)
            {
                output.Line($"  {st}: {file}");
            }
        }

        return TalesCli.Ok;
    }

    private static int RunSync(List<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        if (args.Count == 0 || args[0].StartsWith("--", StringComparison.Ordinal))
        {
            return Fail(output, "Usage: tales portrait sync <module-dir> --asset <sheet-id> --out <out-png> [--size 96] [--head-ratio 0.46] [--frame 0] [--bg #141018] [--states hurt,critical,dead] [--nearest] [--modules <dir>]... [--extension <id>]...");
        }

        string modulePath = ResolvePath(args[0], workingDirectory);
        string? assetId = null;
        string? outPath = null;
        int size = 96;
        double headRatio = 0.46;
        int frameIndex = 0;
        (byte R, byte G, byte B) bg = (20, 16, 24);
        List<string> states = [];
        bool nearest = false;
        List<string> searchDirs = [];
        List<string> extensions = [];

        for (int i = 1; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--asset" when i + 1 < args.Count:
                    assetId = args[++i];
                    break;
                case "--out" when i + 1 < args.Count:
                    outPath = ResolvePath(args[++i], workingDirectory);
                    break;
                case "--size" when i + 1 < args.Count && int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int sz) && sz > 0:
                    size = sz;
                    break;
                case "--head-ratio" when i + 1 < args.Count && double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out double hr) && hr > 0.05 && hr <= 1.0:
                    headRatio = hr;
                    break;
                case "--frame" when i + 1 < args.Count && int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int fi) && fi >= 0:
                    frameIndex = fi;
                    break;
                case "--bg" when i + 1 < args.Count:
                    if (!TryParseHexRgb(args[++i], out bg))
                    {
                        return Fail(output, "Invalid --bg hex color (expected #rrggbb).");
                    }

                    break;
                case "--states" when i + 1 < args.Count:
                    states = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(s => s.ToLowerInvariant())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    break;
                case "--modules" when i + 1 < args.Count:
                    searchDirs.Add(ResolvePath(args[++i], workingDirectory));
                    break;
                case "--extension" when i + 1 < args.Count:
                    extensions.AddRange(ModuleSets.Extensions(args[++i]));
                    break;
                case "--nearest":
                    nearest = true;
                    break;
                default:
                    return Fail(output, $"Unknown or incomplete option '{args[i]}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(assetId) || string.IsNullOrWhiteSpace(outPath))
        {
            return Fail(output, "Missing required --asset <sheet-id> and/or --out <out-png>.");
        }

        (Definition? asset, string sourcePath, PngRgba? frame, string? problem) = ModuleSets.With(
            modulePath, ModuleSets.WithSiblings(modulePath, searchDirs), domains, extensions, set => ReadFrame(set, modulePath, assetId, frameIndex));
        if (asset is null || frame is null)
        {
            return Fail(output, problem!);
        }

        PngRgba portrait = CropHeadBust(frame, size, headRatio, 0.0, bg, nearest);
        portrait.Save(outPath);

        Dictionary<string, string> variants = [];
        string dir = Path.GetDirectoryName(outPath) ?? workingDirectory;
        string prefix = Path.GetFileNameWithoutExtension(outPath);
        foreach (string st in states)
        {
            PngRgba copy = new(portrait.Width, portrait.Height, (byte[])portrait.Pixels.Clone());
            ApplyStateGrade(copy, st);
            string variantPath = Path.Combine(dir, $"{prefix}_{st}.png");
            copy.Save(variantPath);
            variants[st] = variantPath;
        }

        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = true,
                asset = asset.QualifiedId,
                source = sourcePath,
                output = outPath,
                width = portrait.Width,
                height = portrait.Height,
                variants,
            });
        }
        else
        {
            output.Line($"Synced {portrait.Width}x{portrait.Height} portrait from {asset.QualifiedId} -> {outPath}");
            foreach ((string st, string vp) in variants)
            {
                output.Line($"  {st}: {vp}");
            }
        }

        return TalesCli.Ok;
    }

    /// <summary>One frame of a sheet asset, read through the module that owns it, loose or packed; or what is wrong.</summary>
    private static (Definition? Asset, string Path, PngRgba? Frame, string? Problem) ReadFrame(ModuleSet set, string modulePath, string assetId, int frameIndex)
    {
        if (set.Rules is null)
        {
            return (null, "", null, $"Could not load module at '{modulePath}': {string.Join("; ", set.Diagnostics.Select(d => d.Message))}");
        }

        Definition? asset = set.Rules.Find(DefinitionTypes.Asset, assetId, out string? problem);
        if (asset is null)
        {
            return (null, "", null, problem ?? $"Asset '{assetId}' not found.");
        }

        ModuleSource source = set.LoadOrder.First(module => module.Manifest.Id == asset.Module).Manifest.Source;
        string file = asset.Json.GetProperty("file").GetString()!;
        string path = source.PathOf(file);
        (int W, int H)? frameSize = null;
        if (asset.Json.TryGetProperty("frame_size", out JsonElement size) && size.ValueKind == JsonValueKind.Array && size.GetArrayLength() == 2)
        {
            frameSize = (size[0].GetInt32(), size[1].GetInt32());
        }

        try
        {
            return (asset, path, ExtractFrame(PngRgba.Decode(source.Read(file)), frameSize, frameIndex), null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return (asset, path, null, $"Could not read the PNG of {asset.QualifiedId} at '{path}': {exception.Message}");
        }
    }

    internal static PngRgba ExtractFrame(PngRgba source, (int W, int H)? frameSize, int frameIndex)
    {
        if (frameSize is not (int fw, int fh) || fw <= 0 || fh <= 0 || fw > source.Width || fh > source.Height)
        {
            return source;
        }

        int cols = Math.Max(1, source.Width / fw);
        int rows = Math.Max(1, source.Height / fh);
        int clamped = Math.Clamp(frameIndex, 0, (cols * rows) - 1);
        int sx0 = (clamped % cols) * fw;
        int sy0 = (clamped / cols) * fh;

        PngRgba frame = new(fw, fh);
        for (int y = 0; y < fh; y++)
        {
            Buffer.BlockCopy(source.Pixels, (((sy0 + y) * source.Width) + sx0) * 4, frame.Pixels, y * fw * 4, fw * 4);
        }

        return frame;
    }

    internal static PngRgba CropHeadBust(PngRgba frame, int size, double headRatio, double yOffset, (byte R, byte G, byte B) bg, bool nearest)
    {
        // Compute tight alpha bounding box of the figure.
        int minX = frame.Width;
        int maxX = -1;
        int minY = frame.Height;
        int maxY = -1;
        for (int y = 0; y < frame.Height; y++)
        {
            for (int x = 0; x < frame.Width; x++)
            {
                byte a = frame.Pixels[(((y * frame.Width) + x) * 4) + 3];
                if (a > 12)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (maxX < minX || maxY < minY)
        {
            minX = 0;
            maxX = frame.Width - 1;
            minY = 0;
            maxY = frame.Height - 1;
        }

        int figH = Math.Max(1, maxY - minY + 1);
        int cropSize = Math.Max(8, (int)Math.Round(figH * headRatio));
        int centerX = (minX + maxX) / 2;
        int cropTop = minY - Math.Max(2, (int)Math.Round(cropSize * 0.08)) + (int)Math.Round(figH * yOffset);
        int cropLeft = centerX - (cropSize / 2);

        PngRgba square = new(cropSize, cropSize);
        for (int y = 0; y < cropSize; y++)
        {
            int sy = cropTop + y;
            for (int x = 0; x < cropSize; x++)
            {
                int sx = cropLeft + x;
                if (sx >= 0 && sx < frame.Width && sy >= 0 && sy < frame.Height)
                {
                    int si = ((sy * frame.Width) + sx) * 4;
                    int di = ((y * cropSize) + x) * 4;
                    square.Pixels[di] = frame.Pixels[si];
                    square.Pixels[di + 1] = frame.Pixels[si + 1];
                    square.Pixels[di + 2] = frame.Pixels[si + 2];
                    square.Pixels[di + 3] = frame.Pixels[si + 3];
                }
            }
        }

        PngRgba fg = square.Resize(size, size, nearest);
        PngRgba result = new(size, size);

        // Subtle arched portrait studio backdrop + alpha composite of the cropped bust.
        for (int y = 0; y < size; y++)
        {
            double ny = ((y + 0.5) / size) * 2.0 - 1.0;
            for (int x = 0; x < size; x++)
            {
                double nx = ((x + 0.5) / size) * 2.0 - 1.0;
                double dist = Math.Sqrt((nx * nx) + (ny * ny * 0.85));
                double glow = Math.Clamp(1.0 - (dist * 0.65), 0.25, 1.15);
                byte br = (byte)Math.Clamp(Math.Round(bg.R * glow), 0, 255);
                byte bgc = (byte)Math.Clamp(Math.Round(bg.G * glow), 0, 255);
                byte bb = (byte)Math.Clamp(Math.Round(bg.B * glow), 0, 255);

                int idx = ((y * size) + x) * 4;
                double a = fg.Pixels[idx + 3] / 255.0;
                result.Pixels[idx] = (byte)Math.Clamp(Math.Round((fg.Pixels[idx] * a) + (br * (1.0 - a))), 0, 255);
                result.Pixels[idx + 1] = (byte)Math.Clamp(Math.Round((fg.Pixels[idx + 1] * a) + (bgc * (1.0 - a))), 0, 255);
                result.Pixels[idx + 2] = (byte)Math.Clamp(Math.Round((fg.Pixels[idx + 2] * a) + (bb * (1.0 - a))), 0, 255);
                result.Pixels[idx + 3] = 255;
            }
        }

        return result;
    }

    /// <summary>
    /// Applies a deterministic, style-preserving state color grade and edge
    /// framing cue directly onto an RGBA portrait so reactive states read at a
    /// glance on small portrait cards.
    /// </summary>
    internal static void ApplyStateGrade(PngRgba img, string state)
    {
        int w = img.Width;
        int h = img.Height;
        string key = state.Trim().ToLowerInvariant();
        for (int y = 0; y < h; y++)
        {
            double ny = ((y + 0.5) / h) * 2.0 - 1.0;
            for (int x = 0; x < w; x++)
            {
                double nx = ((x + 0.5) / w) * 2.0 - 1.0;
                double edge = Math.Clamp(Math.Max(Math.Abs(nx), Math.Abs(ny)), 0.0, 1.0);
                double radial = Math.Clamp(Math.Sqrt((nx * nx) + (ny * ny)), 0.0, 1.414) / 1.414;
                int idx = ((y * w) + x) * 4;
                double r = img.Pixels[idx];
                double g = img.Pixels[idx + 1];
                double b = img.Pixels[idx + 2];
                double lum = (0.299 * r) + (0.587 * g) + (0.114 * b);

                double rim = Math.Pow(edge, 5.0);
                switch (key)
                {
                    case "hurt":
                    {
                        // Warm battle-bruised crimson vignette + smooth painterly crimson rim.
                        double vig = Math.Pow(radial, 1.9) * 0.65;
                        r = (r * (1.0 - vig * 0.22)) + (190.0 * vig * 0.68) + (95.0 * rim);
                        g = (g * (1.0 - vig * 0.52)) * (1.0 - rim * 0.55);
                        b = (b * (1.0 - vig * 0.56)) * (1.0 - rim * 0.58);
                        break;
                    }
                    case "critical":
                    {
                        // Heavy blood-red peril vignette, darkened contrast, vivid crimson inner edge glow.
                        double vig = Math.Pow(radial, 1.4) * 0.88;
                        r = (r * 0.86) + (232.0 * vig * 0.72) + (145.0 * rim);
                        g = (g * 0.58) * (1.0 - vig * 0.78) * (1.0 - rim * 0.75);
                        b = (b * 0.56) * (1.0 - vig * 0.80) * (1.0 - rim * 0.78);
                        break;
                    }
                    case "dead":
                    {
                        // Cold desaturated stone/ash pallor with deep shadow vignette.
                        double shade = Math.Clamp(1.0 - (radial * 0.55) - (rim * 0.35), 0.22, 0.90);
                        double grey = lum * 0.78 * shade;
                        r = grey * 0.88;
                        g = grey * 0.94;
                        b = Math.Min(255, grey * 1.10 + 12);
                        break;
                    }
                    case "poisoned":
                    {
                        // Sickly venom-emerald haze and smooth toxic green rim glow.
                        double vig = Math.Pow(radial, 1.6) * 0.72;
                        r = (r * (1.0 - vig * 0.55)) * (1.0 - rim * 0.55);
                        g = (g * 0.92) + (180.0 * vig * 0.62) + (115.0 * rim);
                        b = (b * (1.0 - vig * 0.45)) * (1.0 - rim * 0.45);
                        break;
                    }
                    case "guarding":
                    case "parrying":
                    case "warded":
                    {
                        // Cool steel-azure defensive aura + smooth silver-blue rim sheen.
                        double vig = Math.Pow(radial, 1.85) * 0.68;
                        r = r * (1.0 - vig * 0.22) + (60.0 * vig * 0.38) + (55.0 * rim);
                        g = g * (1.0 - vig * 0.08) + (145.0 * vig * 0.55) + (118.0 * rim);
                        b = (b * 0.96) + (235.0 * vig * 0.68) + (175.0 * rim);
                        break;
                    }
                    case "speaking":
                    case "acting":
                    {
                        // Warm golden torchlight rim highlight.
                        double vig = Math.Pow(radial, 2.2) * 0.52;
                        r = (r * 1.04) + (180.0 * vig * 0.42) + (135.0 * rim);
                        g = (g * 1.02) + (130.0 * vig * 0.34) + (98.0 * rim);
                        b = b * (1.0 - vig * 0.20) + (25.0 * rim);
                        break;
                    }
                }

                img.Pixels[idx] = (byte)Math.Clamp(Math.Round(r), 0, 255);
                img.Pixels[idx + 1] = (byte)Math.Clamp(Math.Round(g), 0, 255);
                img.Pixels[idx + 2] = (byte)Math.Clamp(Math.Round(b), 0, 255);
            }
        }
    }

    private static bool TryParseFrameSize(string text, out (int W, int H) size)
    {
        size = default;
        string[] parts = text.Split(['x', 'X', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2
            || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int w)
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h)
            || w <= 0 || h <= 0)
        {
            return false;
        }

        size = (w, h);
        return true;
    }

    private static bool TryParseHexRgb(string text, out (byte R, byte G, byte B) rgb)
    {
        rgb = (20, 16, 24);
        string hex = text.Trim().TrimStart('#');
        if (hex.Length != 6
            || !byte.TryParse(hex[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r)
            || !byte.TryParse(hex[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g)
            || !byte.TryParse(hex[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            return false;
        }

        rgb = (r, g, b);
        return true;
    }

    private static string ResolvePath(string path, string workingDirectory) =>
        Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(workingDirectory, path));

    private static int Fail(Output output, string message) => output.UsageError(message);
}
