using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Authoring;

/// <summary>
/// A module-level visual style contract stored in <c>source/style.json</c>
/// (excluded from runtime bundles and identity by <c>.rusty-exclude</c>).
/// Shared by environments, puppets, icons, prefabs, FX, and Workbench drift
/// review so every authoring tool draws from one source of truth.
/// </summary>
public sealed record StyleProfile(
    int Format,
    string Id,
    string Title,
    string Sampling,
    string? Description = null,
    StyleTexelDensity? TexelDensity = null,
    StylePixelation? Pixelation = null,
    StylePalette? Palette = null,
    StyleLighting? Lighting = null,
    StyleGeneration? Generation = null,
    IReadOnlyList<StyleReference>? References = null,
    IReadOnlyList<string>? Notes = null);

public sealed record StyleTexelDensity(
    int? WallPx = null,
    int? FigurePx = null,
    int? PortraitPx = null,
    int? IconPx = null,
    int? TilePx = null,
    int? FxPx = null);

public sealed record StylePixelation(
    bool PixelArt = false,
    string? Dither = null,
    string? Outline = null,
    bool SnapFxTexels = false);

public sealed record StylePalette(
    IReadOnlyDictionary<string, string>? Colors = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? Ramps = null);

public sealed record StyleBloom(
    bool Enabled = false,
    double? Threshold = null,
    double? Intensity = null);

public sealed record StyleLighting(
    string? Mood = null,
    string? Temperature = null,
    IReadOnlyList<double>? AmbientRange = null,
    StyleBloom? Bloom = null);

public sealed record StyleLora(string Name, double Strength);

public sealed record StyleGeneration(
    string? PuppetStyle = null,
    string? Unet = null,
    string? Clip = null,
    string? ClipType = null,
    string? Vae = null,
    IReadOnlyList<StyleLora>? Loras = null,
    int? Steps = null,
    double? Cfg = null,
    string? Sampler = null,
    string? Scheduler = null,
    double? Denoise = null,
    int? Size = null,
    string? Prefix = null,
    string? Suffix = null,
    string? Negative = null);

public sealed record StyleReference(
    string Path,
    string Role,
    string? Rights = null,
    string? Note = null);

/// <summary>Result of reading and checking one module's <c>source/style.json</c>.</summary>
public sealed record StyleProfileResult(
    bool Found,
    string FilePath,
    StyleProfile? Profile,
    IReadOnlyList<ModuleDiagnostic> Diagnostics)
{
    public bool IsValid => Found && Profile is not null && Diagnostics.Count == 0;
}

/// <summary>A non-fatal consistency note comparing a module's assets against its <see cref="StyleProfile"/>.</summary>
public sealed record StyleAdvisory(string Rule, string AssetId, string Message, string? File, string? JsonPath);

/// <summary>Reads, checks, and resolves <c>modules/&lt;id&gt;/source/style.json</c>.</summary>
public static partial class StyleProfileReader
{
    public const int CurrentFormat = 1;
    public const string RelativePath = "source/style.json";

    public static IReadOnlyList<string> DitherModes { get; } = ["none", "ordered", "bayer", "error-diffusion"];
    public static IReadOnlyList<string> OutlineModes { get; } = ["none", "black", "colored", "dark-ink", "selective"];
    public static IReadOnlyList<string> Temperatures { get; } = ["warm", "neutral", "cool"];
    public static IReadOnlyList<string> ReferenceRoles { get; } = ["positive", "anti-target"];

    private static readonly HashSet<string> RootFields =
    [
        "format", "id", "title", "description", "sampling",
        "texel_density", "pixelation", "palette", "lighting",
        "generation", "references", "notes",
    ];

    private static readonly HashSet<string> TexelFields =
        ["wall_px", "figure_px", "portrait_px", "icon_px", "tile_px", "fx_px"];

    private static readonly HashSet<string> PixelationFields =
        ["pixel_art", "dither", "outline", "snap_fx_texels"];

    private static readonly HashSet<string> PaletteFields =
        ["colors", "ramps"];

    private static readonly HashSet<string> LightingFields =
        ["mood", "temperature", "ambient_range", "bloom"];

    private static readonly HashSet<string> BloomFields =
        ["enabled", "threshold", "intensity"];

    private static readonly HashSet<string> GenerationFields =
    [
        "puppet_style", "unet", "clip", "clip_type", "vae", "loras",
        "steps", "cfg", "sampler", "scheduler", "denoise", "size",
        "prefix", "suffix", "negative",
    ];

    private static readonly HashSet<string> LoraFields = ["name", "strength"];
    private static readonly HashSet<string> ReferenceFields = ["path", "role", "rights", "note"];

    /// <summary>Returns the canonical path <c>&lt;moduleDir&gt;/source/style.json</c>.</summary>
    public static string PathFor(string moduleDirectory) =>
        Path.Combine(Path.GetFullPath(moduleDirectory), "source", "style.json");

    /// <summary>
    /// Reads and validates <c>source/style.json</c> under <paramref name="moduleDirectory"/>.
    /// Returns <see cref="StyleProfileResult.Found"/> = false with no diagnostics when the file does not exist.
    /// </summary>
    public static StyleProfileResult Load(string moduleDirectory)
    {
        string fullDir = Path.GetFullPath(moduleDirectory);
        string filePath = PathFor(fullDir);
        string moduleName = Path.GetFileName(fullDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (File.Exists(Path.Combine(fullDir, "module.json")) && ManifestReader.Read(fullDir, []) is ModuleManifest manifest)
        {
            moduleName = manifest.Id;
        }

        if (!File.Exists(filePath))
        {
            return new StyleProfileResult(false, filePath, null, []);
        }

        List<ModuleDiagnostic> diagnostics = [];
        void Error(string rule, string jsonPath, string message) =>
            diagnostics.Add(new ModuleDiagnostic(rule, message, moduleName, filePath, jsonPath));

        string text;
        try
        {
            text = File.ReadAllText(filePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Error("style.file", "$", $"Can't read '{RelativePath}': {exception.Message}");
            return new StyleProfileResult(true, filePath, null, diagnostics);
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException exception)
        {
            Error("style.json", "$", $"Invalid JSON in {RelativePath}: {exception.Message}");
            return new StyleProfileResult(true, filePath, null, diagnostics);
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                Error("style.object", "$", "Style profile must be a JSON object.");
                return new StyleProfileResult(true, filePath, null, diagnostics);
            }

            CheckUnknownFields(root, RootFields, "$", Error);

            int format = 0;
            if (!root.TryGetProperty("format", out JsonElement formatEl))
            {
                Error("style.field-required", "$.format", $"Missing required field \"format\": integer {CurrentFormat}.");
            }
            else if (formatEl.ValueKind != JsonValueKind.Number || !formatEl.TryGetInt32(out format) || format != CurrentFormat)
            {
                Error("style.format", "$.format", $"\"format\" must be integer {CurrentFormat}.");
            }

            string id = "";
            if (!root.TryGetProperty("id", out JsonElement idEl))
            {
                Error("style.field-required", "$.id", "Missing required field \"id\": lowercase style identifier (letters, digits, single hyphens).");
            }
            else if (idEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(idEl.GetString()) || !StyleIdPattern().IsMatch(idEl.GetString()!))
            {
                Error("style.id", "$.id", "\"id\" must start with a lowercase letter and use only lowercase letters, digits and single hyphens.");
            }
            else
            {
                id = idEl.GetString()!;
            }

            string title = "";
            if (!root.TryGetProperty("title", out JsonElement titleEl))
            {
                Error("style.field-required", "$.title", "Missing required field \"title\": human-readable style name.");
            }
            else if (titleEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(titleEl.GetString()))
            {
                Error("style.field-type", "$.title", "\"title\" must be a non-empty string.");
            }
            else
            {
                title = titleEl.GetString()!;
            }

            string sampling = Media.SamplingModes[0];
            if (!root.TryGetProperty("sampling", out JsonElement samplingEl))
            {
                Error("style.field-required", "$.sampling", $"Missing required field \"sampling\": one of {string.Join(", ", Media.SamplingModes)}.");
            }
            else if (samplingEl.ValueKind != JsonValueKind.String || !Media.SamplingModes.Contains(samplingEl.GetString()!))
            {
                Error("style.sampling", "$.sampling", $"\"sampling\" must be one of: {string.Join(", ", Media.SamplingModes)}.");
            }
            else
            {
                sampling = samplingEl.GetString()!;
            }

            string? description = OptionalString(root, "description", "$.description", Error);
            StyleTexelDensity? texel = ReadTexelDensity(root, Error);
            StylePixelation? pixelation = ReadPixelation(root, Error);
            StylePalette? palette = ReadPalette(root, Error);
            StyleLighting? lighting = ReadLighting(root, Error);
            StyleGeneration? generation = ReadGeneration(root, Error);
            IReadOnlyList<StyleReference>? references = ReadReferences(root, fullDir, Error);
            IReadOnlyList<string>? notes = ReadNotes(root, Error);

            StyleProfile? profile = diagnostics.Count == 0
                ? new StyleProfile(format, id, title, sampling, description, texel, pixelation, palette, lighting, generation, references, notes)
                : null;
            return new StyleProfileResult(true, filePath, profile, diagnostics);
        }
    }

    /// <summary>Loads <paramref name="moduleDirectory"/>'s style profile when present and valid, else null.</summary>
    public static StyleProfile? TryLoad(string moduleDirectory)
    {
        StyleProfileResult result = Load(moduleDirectory);
        return result.IsValid ? result.Profile : null;
    }

    /// <summary>
    /// Compares visual assets authored in <paramref name="moduleId"/> against its
    /// <paramref name="profile"/> and returns non-fatal drift advisories (such as
    /// assets whose <c>sampling</c> differs from the module style default).
    /// </summary>
    public static List<StyleAdvisory> CheckAssets(StyleProfile profile, ModuleSet set, string moduleId)
    {
        List<StyleAdvisory> advisories = [];
        if (set.Rules is null)
        {
            return advisories;
        }

        foreach (Definition asset in set.Rules.OfType(DefinitionTypes.Asset).Where(def => def.Module == moduleId))
        {
            string media = Media.MediaOf(asset);
            if (media is not ("image" or "sheet"))
            {
                continue;
            }

            string actualSampling = Media.SamplingOf(asset);
            if (!string.Equals(actualSampling, profile.Sampling, StringComparison.Ordinal))
            {
                bool explicitSampling = asset.Json.TryGetProperty("sampling", out _);
                string message = explicitSampling
                    ? $"Asset '{asset.QualifiedId}' declares sampling '{actualSampling}', differing from style '{profile.Id}' default '{profile.Sampling}'."
                    : $"Asset '{asset.QualifiedId}' omits sampling (defaults to 'nearest'), while style '{profile.Id}' expects '{profile.Sampling}'.";
                advisories.Add(new StyleAdvisory("style.sampling-drift", asset.QualifiedId, message, asset.File, "$.sampling"));
            }
        }

        return advisories;
    }

    private static StyleTexelDensity? ReadTexelDensity(JsonElement root, Action<string, string, string> error)
    {
        if (!root.TryGetProperty("texel_density", out JsonElement el))
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.Object)
        {
            error("style.field-type", "$.texel_density", "\"texel_density\" must be an object of positive pixel counts.");
            return null;
        }

        CheckUnknownFields(el, TexelFields, "$.texel_density", error);
        return new StyleTexelDensity(
            PositiveInt(el, "wall_px", "$.texel_density.wall_px", error),
            PositiveInt(el, "figure_px", "$.texel_density.figure_px", error),
            PositiveInt(el, "portrait_px", "$.texel_density.portrait_px", error),
            PositiveInt(el, "icon_px", "$.texel_density.icon_px", error),
            PositiveInt(el, "tile_px", "$.texel_density.tile_px", error),
            PositiveInt(el, "fx_px", "$.texel_density.fx_px", error));
    }

    private static StylePixelation? ReadPixelation(JsonElement root, Action<string, string, string> error)
    {
        if (!root.TryGetProperty("pixelation", out JsonElement el))
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.Object)
        {
            error("style.field-type", "$.pixelation", "\"pixelation\" must be an object.");
            return null;
        }

        CheckUnknownFields(el, PixelationFields, "$.pixelation", error);
        bool pixelArt = OptionalBool(el, "pixel_art", "$.pixelation.pixel_art", error) ?? false;
        string? dither = OptionalEnum(el, "dither", "$.pixelation.dither", DitherModes, error);
        string? outline = OptionalEnum(el, "outline", "$.pixelation.outline", OutlineModes, error);
        bool snapFx = OptionalBool(el, "snap_fx_texels", "$.pixelation.snap_fx_texels", error) ?? false;
        return new StylePixelation(pixelArt, dither, outline, snapFx);
    }

    private static StylePalette? ReadPalette(JsonElement root, Action<string, string, string> error)
    {
        if (!root.TryGetProperty("palette", out JsonElement el))
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.Object)
        {
            error("style.field-type", "$.palette", "\"palette\" must be an object with \"colors\" and/or \"ramps\".");
            return null;
        }

        CheckUnknownFields(el, PaletteFields, "$.palette", error);

        Dictionary<string, string>? colors = null;
        if (el.TryGetProperty("colors", out JsonElement colorsEl))
        {
            if (colorsEl.ValueKind != JsonValueKind.Object)
            {
                error("style.field-type", "$.palette.colors", "\"colors\" must be an object mapping color names to hex values (#rgb, #rrggbb, or #rrggbbaa).");
            }
            else
            {
                colors = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (JsonProperty entry in colorsEl.EnumerateObject())
                {
                    if (entry.Value.ValueKind != JsonValueKind.String || !HexColorPattern().IsMatch(entry.Value.GetString()!))
                    {
                        error("style.color", $"$.palette.colors.{entry.Name}", $"Color '{entry.Name}' must be a hex color (#rgb, #rrggbb, or #rrggbbaa).");
                    }
                    else
                    {
                        colors[entry.Name] = entry.Value.GetString()!;
                    }
                }
            }
        }

        Dictionary<string, IReadOnlyList<string>>? ramps = null;
        if (el.TryGetProperty("ramps", out JsonElement rampsEl))
        {
            if (rampsEl.ValueKind != JsonValueKind.Object)
            {
                error("style.field-type", "$.palette.ramps", "\"ramps\" must be an object mapping ramp names to arrays of hex colors.");
            }
            else
            {
                ramps = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
                foreach (JsonProperty entry in rampsEl.EnumerateObject())
                {
                    string rampPath = $"$.palette.ramps.{entry.Name}";
                    if (entry.Value.ValueKind != JsonValueKind.Array || entry.Value.GetArrayLength() < 2)
                    {
                        error("style.ramp", rampPath, $"Color ramp '{entry.Name}' must be an array of at least 2 hex colors.");
                        continue;
                    }

                    List<string> stops = [];
                    int index = 0;
                    foreach (JsonElement stop in entry.Value.EnumerateArray())
                    {
                        if (stop.ValueKind != JsonValueKind.String || !HexColorPattern().IsMatch(stop.GetString()!))
                        {
                            error("style.color", $"{rampPath}[{index}]", "Color ramp stop must be a hex color (#rgb, #rrggbb, or #rrggbbaa).");
                        }
                        else
                        {
                            stops.Add(stop.GetString()!);
                        }

                        index++;
                    }

                    ramps[entry.Name] = stops;
                }
            }
        }

        return new StylePalette(colors, ramps);
    }

    private static StyleLighting? ReadLighting(JsonElement root, Action<string, string, string> error)
    {
        if (!root.TryGetProperty("lighting", out JsonElement el))
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.Object)
        {
            error("style.field-type", "$.lighting", "\"lighting\" must be an object.");
            return null;
        }

        CheckUnknownFields(el, LightingFields, "$.lighting", error);
        string? mood = OptionalString(el, "mood", "$.lighting.mood", error);
        string? temperature = OptionalEnum(el, "temperature", "$.lighting.temperature", Temperatures, error);

        double[]? ambientRange = null;
        if (el.TryGetProperty("ambient_range", out JsonElement rangeEl))
        {
            if (rangeEl.ValueKind != JsonValueKind.Array || rangeEl.GetArrayLength() != 2
                || rangeEl[0].ValueKind != JsonValueKind.Number || rangeEl[1].ValueKind != JsonValueKind.Number)
            {
                error("style.range", "$.lighting.ambient_range", "\"ambient_range\" must be [min, max] numbers between 0 and 1.");
            }
            else
            {
                double min = rangeEl[0].GetDouble();
                double max = rangeEl[1].GetDouble();
                if (min < 0 || max > 1 || min > max)
                {
                    error("style.range", "$.lighting.ambient_range", $"\"ambient_range\" [{min.ToString(CultureInfo.InvariantCulture)}, {max.ToString(CultureInfo.InvariantCulture)}] must satisfy 0 <= min <= max <= 1.");
                }
                else
                {
                    ambientRange = [min, max];
                }
            }
        }

        StyleBloom? bloom = null;
        if (el.TryGetProperty("bloom", out JsonElement bloomEl))
        {
            if (bloomEl.ValueKind != JsonValueKind.Object)
            {
                error("style.field-type", "$.lighting.bloom", "\"bloom\" must be an object.");
            }
            else
            {
                CheckUnknownFields(bloomEl, BloomFields, "$.lighting.bloom", error);
                bool enabled = OptionalBool(bloomEl, "enabled", "$.lighting.bloom.enabled", error) ?? false;
                double? threshold = NonNegativeDouble(bloomEl, "threshold", "$.lighting.bloom.threshold", error);
                double? intensity = NonNegativeDouble(bloomEl, "intensity", "$.lighting.bloom.intensity", error);
                bloom = new StyleBloom(enabled, threshold, intensity);
            }
        }

        return new StyleLighting(mood, temperature, ambientRange, bloom);
    }

    private static StyleGeneration? ReadGeneration(JsonElement root, Action<string, string, string> error)
    {
        if (!root.TryGetProperty("generation", out JsonElement el))
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.Object)
        {
            error("style.field-type", "$.generation", "\"generation\" must be an object.");
            return null;
        }

        CheckUnknownFields(el, GenerationFields, "$.generation", error);

        List<StyleLora>? loras = null;
        if (el.TryGetProperty("loras", out JsonElement lorasEl))
        {
            if (lorasEl.ValueKind != JsonValueKind.Array)
            {
                error("style.field-type", "$.generation.loras", "\"loras\" must be an array of { \"name\", \"strength\" } objects.");
            }
            else
            {
                loras = [];
                int index = 0;
                foreach (JsonElement item in lorasEl.EnumerateArray())
                {
                    string path = $"$.generation.loras[{index}]";
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        error("style.field-type", path, "Each LoRA entry must be an object with \"name\" and \"strength\".");
                    }
                    else
                    {
                        CheckUnknownFields(item, LoraFields, path, error);
                        string? name = null;
                        if (!item.TryGetProperty("name", out JsonElement nameEl) || nameEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(nameEl.GetString()))
                        {
                            error("style.field-required", $"{path}.name", "LoRA entry requires a non-empty \"name\".");
                        }
                        else
                        {
                            name = nameEl.GetString()!;
                        }

                        double strength = 0;
                        if (!item.TryGetProperty("strength", out JsonElement strengthEl) || strengthEl.ValueKind != JsonValueKind.Number)
                        {
                            error("style.field-required", $"{path}.strength", "LoRA entry requires a numeric \"strength\".");
                        }
                        else
                        {
                            strength = strengthEl.GetDouble();
                        }

                        if (name is not null)
                        {
                            loras.Add(new StyleLora(name, strength));
                        }
                    }

                    index++;
                }
            }
        }

        double? denoise = NonNegativeDouble(el, "denoise", "$.generation.denoise", error);
        if (denoise is > 1.0)
        {
            error("style.range", "$.generation.denoise", "\"denoise\" must be between 0 and 1.");
        }

        int? size = PositiveInt(el, "size", "$.generation.size", error);
        if (size is < 16)
        {
            error("style.range", "$.generation.size", "\"size\" must be at least 16 pixels.");
        }

        return new StyleGeneration(
            OptionalString(el, "puppet_style", "$.generation.puppet_style", error),
            OptionalString(el, "unet", "$.generation.unet", error),
            OptionalString(el, "clip", "$.generation.clip", error),
            OptionalString(el, "clip_type", "$.generation.clip_type", error),
            OptionalString(el, "vae", "$.generation.vae", error),
            loras,
            PositiveInt(el, "steps", "$.generation.steps", error),
            NonNegativeDouble(el, "cfg", "$.generation.cfg", error),
            OptionalString(el, "sampler", "$.generation.sampler", error),
            OptionalString(el, "scheduler", "$.generation.scheduler", error),
            denoise,
            size,
            OptionalString(el, "prefix", "$.generation.prefix", error),
            OptionalString(el, "suffix", "$.generation.suffix", error),
            OptionalString(el, "negative", "$.generation.negative", error));
    }

    private static IReadOnlyList<StyleReference>? ReadReferences(JsonElement root, string moduleDir, Action<string, string, string> error)
    {
        if (!root.TryGetProperty("references", out JsonElement el))
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.Array)
        {
            error("style.field-type", "$.references", "\"references\" must be an array of reference objects.");
            return null;
        }

        List<StyleReference> references = [];
        int index = 0;
        foreach (JsonElement item in el.EnumerateArray())
        {
            string path = $"$.references[{index}]";
            if (item.ValueKind != JsonValueKind.Object)
            {
                error("style.field-type", path, "Each reference entry must be an object with \"path\" and \"role\".");
                index++;
                continue;
            }

            CheckUnknownFields(item, ReferenceFields, path, error);
            string? refPath = null;
            if (!item.TryGetProperty("path", out JsonElement pathEl) || pathEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(pathEl.GetString()))
            {
                error("style.field-required", $"{path}.path", "Reference entry requires a non-empty \"path\" (module-relative file or URL).");
            }
            else
            {
                refPath = pathEl.GetString()!;
                bool isUrl = refPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    || refPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
                if (!isUrl)
                {
                    if (refPath.Contains('\\', StringComparison.Ordinal) || refPath.Split('/').Any(part => part is "" or "." or ".."))
                    {
                        error("style.reference", $"{path}.path", $"Reference path '{refPath}' must be a clean module-relative path with forward slashes or an http(s) URL.");
                    }
                    else
                    {
                        string fullRef = Path.Combine(moduleDir, refPath.Replace('/', Path.DirectorySeparatorChar));
                        if (!File.Exists(fullRef))
                        {
                            error("style.reference", $"{path}.path", $"Reference file '{refPath}' does not exist in module directory '{moduleDir}'.");
                        }
                    }
                }
            }

            string? role = null;
            if (!item.TryGetProperty("role", out JsonElement roleEl))
            {
                error("style.field-required", $"{path}.role", $"Reference entry requires \"role\": one of {string.Join(", ", ReferenceRoles)}.");
            }
            else if (roleEl.ValueKind != JsonValueKind.String || !ReferenceRoles.Contains(roleEl.GetString()!))
            {
                error("style.field-value", $"{path}.role", $"\"role\" must be one of: {string.Join(", ", ReferenceRoles)}.");
            }
            else
            {
                role = roleEl.GetString()!;
            }

            string? rights = OptionalString(item, "rights", $"{path}.rights", error);
            string? note = OptionalString(item, "note", $"{path}.note", error);
            if (refPath is not null && role is not null)
            {
                references.Add(new StyleReference(refPath, role, rights, note));
            }

            index++;
        }

        return references;
    }

    private static IReadOnlyList<string>? ReadNotes(JsonElement root, Action<string, string, string> error)
    {
        if (!root.TryGetProperty("notes", out JsonElement el))
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.Array)
        {
            error("style.field-type", "$.notes", "\"notes\" must be an array of strings.");
            return null;
        }

        List<string> notes = [];
        int index = 0;
        foreach (JsonElement item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                error("style.field-type", $"$.notes[{index}]", "Each note must be a non-empty string.");
            }
            else
            {
                notes.Add(item.GetString()!);
            }

            index++;
        }

        return notes;
    }

    private static void CheckUnknownFields(JsonElement obj, HashSet<string> allowed, string prefix, Action<string, string, string> error)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (!allowed.Contains(prop.Name))
            {
                error("style.unknown-field", $"{prefix}.{prop.Name}", $"'{prop.Name}' is not a known field here. Allowed fields: {string.Join(", ", allowed.OrderBy(k => k, StringComparer.Ordinal))}.");
            }
        }
    }

    private static string? OptionalString(JsonElement obj, string name, string path, Action<string, string, string> error)
    {
        if (!obj.TryGetProperty(name, out JsonElement el))
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(el.GetString()))
        {
            error("style.field-type", path, $"\"{name}\" must be a non-empty string.");
            return null;
        }

        return el.GetString()!;
    }

    private static string? OptionalEnum(JsonElement obj, string name, string path, IReadOnlyList<string> values, Action<string, string, string> error)
    {
        if (!obj.TryGetProperty(name, out JsonElement el))
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.String || !values.Contains(el.GetString()!))
        {
            error("style.field-value", path, $"\"{name}\" must be one of: {string.Join(", ", values)}.");
            return null;
        }

        return el.GetString()!;
    }

    private static bool? OptionalBool(JsonElement obj, string name, string path, Action<string, string, string> error)
    {
        if (!obj.TryGetProperty(name, out JsonElement el))
        {
            return null;
        }

        if (el.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            error("style.field-type", path, $"\"{name}\" must be true or false.");
            return null;
        }

        return el.GetBoolean();
    }

    private static int? PositiveInt(JsonElement obj, string name, string path, Action<string, string, string> error)
    {
        if (!obj.TryGetProperty(name, out JsonElement el))
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out int value) || value <= 0)
        {
            error("style.range", path, $"\"{name}\" must be a positive whole number.");
            return null;
        }

        return value;
    }

    private static double? NonNegativeDouble(JsonElement obj, string name, string path, Action<string, string, string> error)
    {
        if (!obj.TryGetProperty(name, out JsonElement el))
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.Number || el.GetDouble() < 0)
        {
            error("style.range", path, $"\"{name}\" must be a non-negative number.");
            return null;
        }

        return el.GetDouble();
    }

    [GeneratedRegex("^[a-z][a-z0-9]*(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex StyleIdPattern();

    [GeneratedRegex("^#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$", RegexOptions.CultureInvariant)]
    private static partial Regex HexColorPattern();
}
