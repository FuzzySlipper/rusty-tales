using System.Text.Json;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Definitions;

/// <summary>
/// What an asset is (its media) and where it may be used (a slot). An asset
/// declares only its media; a reference names the slot it fills, and the
/// slot decides which media fit. A new media type is added here once and
/// every slot that accepts it takes it.
/// </summary>
public static class Media
{
    /// <summary>A place a definition uses an asset, and what it accepts there.</summary>
    /// <param name="Accepts">The media that fit, with any fields the use needs.</param>
    public sealed record Slot(string Name, string Description, string Accepts);

    /// <summary>The media an asset can be.</summary>
    public static IReadOnlyList<string> Types { get; } = ["image", "sheet", "video", "audio", "font", "model", "mesh", "cube_object"];

    /// <summary>How a visual asset is sampled when it is scaled.</summary>
    /// <remarks>Nearest is the default so existing pixel art keeps its authored look.</remarks>
    public static IReadOnlyList<string> SamplingModes { get; } = ["nearest", "linear"];

    /// <summary>The audio formats the Engine decodes, by the bytes a file starts with.</summary>
    public static IReadOnlyList<string> AudioFormats { get; } = ["Ogg (Vorbis or Opus)", "WAV", "FLAC"];

    /// <summary>The video formats the Engine video service admits.</summary>
    public static IReadOnlyList<string> VideoFormats { get; } = ["WebM (.webm)"];

    /// <summary>The font formats the Engine UI font service admits, by magic header.</summary>
    public static IReadOnlyList<string> FontFormats { get; } = ["TrueType (.ttf)", "OpenType (.otf)", "WOFF (.woff)", "WOFF2 (.woff2)"];

    /// <summary>The fields only a sheet has.</summary>
    public static IReadOnlyList<string> SheetFields { get; } = ["frame_size", "frame_count", "animations", "faces", "anchor", "height", "puppet", "vdtm", "wardrobe", "normal", "lit", "roughness", "normal_scale"];

    /// <summary>Alpha material fields valid on visual image and sheet assets (for example alpha-clipped wall sets and unlit sprite sheets).</summary>
    public static IReadOnlyList<string> VisualMaterialFields { get; } = ["alpha_mode", "alpha_cutoff"];

    /// <summary>Fields valid only on image assets (such as wall sets).</summary>
    public static IReadOnlyList<string> ImageOnlyFields { get; } = ["regions", "wall_style"];

    /// <summary>The regions a wall set draws an area with; the first two are required.</summary>
    public static IReadOnlyList<string> WallRegions { get; } = ["wall", "door", "floor", "ceiling"];

    public static IReadOnlyList<Slot> Slots { get; } =
    [
        new("picture", "A picture shown whole: an event's cutscene or illustration, a cell's backdrop, a character's portrait, an icon in a list.",
            "any visual media: an image, a sheet (which plays its first animation, or shows its first frame), a video (played through Engine video on events, with its optional fallback still where video can't play), or a vignette (layered motion plate with parallax pan/zoom/fade, ambient fx, and optional fallback still)"),
        new("figure", "Something standing in the 3D view or in combat: a character's or class's figure, a cell's prop, a terrain feature.",
            "a sheet with faces and height, so it can stand on the floor and be flipped to face either way (drawn as a billboard, or as its VDTM puppet); or a model with a \"figure\" block, drawn by its figure kind (rigged_glb: a skinned glTF turned by yaw)"),
        new("wall_set", "The textures the first-person view builds an area from.",
            "an image with wall and door regions (and optionally floor and ceiling)"),
        new("tileset", "A grid of equal-sized tiles used by a tileset definition to draw 2D overhead areas and tiled combat arenas.",
            "a sheet with frame_size"),
        new("surface", "A texture repeated across a voxel area's walls, floors or ceilings, or a terrain's grounds (a surface set's surfaces).",
            "an image that tiles, drawn whole (no regions, no frames)"),
        new("map", "An image read as data rather than drawn: a terrain's height map or ground map.",
            "an image, read whole"),
        new("plant", "A picture growing upright on a terrain: a tree, a bush, a tuft of grass (a terrain's vegetation).",
            "an image with transparency, drawn whole, standing on its bottom edge"),
        new("border", "A border or button face cut into nine by a skin's slice.", "an image, drawn whole (no frames, no animation)"),
        new("sound", "A sound played once or looped in a cue/emitter: an event's sound effect, combat cue, UI cue, or ambient emitter.", "audio asset or sound_bank"),
        new("music", "Music that loops until something else changes it: an event's music.", "audio"),
        new("font", "A custom UI typeface loaded by a skin (body_font, heading_font, mono_font).", "TrueType (.ttf), OpenType (.otf), WOFF (.woff), or WOFF2 (.woff2) font"),
        new("mesh", "A static 3D binary glTF (.glb) prop or item mesh placed in the world (for example item.world_mesh or figure.world_mesh).", "a static mesh asset (media: \"mesh\") or model asset (.glb)"),
        new("cube_object", "A small-cube 3D voxel object (.cubeobject, packed by rusty asset cube-objects from a Voxel Lab model) placed as breakable furniture, an explosive barrel, or a pickup.", "a cube object asset (media: \"cube_object\")"),
        new("cube_picture", "A picture laid over chosen cubes of a cube object: a label, a poster, a dial (a cube_object asset's pictures).", "an image, drawn whole (no frames, no animation)"),
    ];

    public static Slot? FindSlot(string name) => Slots.FirstOrDefault(slot => slot.Name == name);

    public static string MediaOf(Definition asset) =>
        asset.Type == DefinitionTypes.Vignette
            ? "vignette"
            : asset.Json.GetProperty("media").GetString()!;

    /// <summary>Returns <see langword="true"/> when <paramref name="asset"/> is a vector SVG image (<c>media: "image"</c> with a <c>.svg</c> file).</summary>
    public static bool IsSvg(Definition asset) =>
        asset.Type == DefinitionTypes.Asset
        && MediaOf(asset) == "image"
        && asset.Json.TryGetProperty("file", out JsonElement file)
        && file.ValueKind == JsonValueKind.String
        && SvgImage.IsSvgPath(file.GetString());

    /// <summary>The authored sampling mode, defaulting to linear for SVG images and nearest for raster assets.</summary>
    public static string SamplingOf(Definition asset)
    {
        if (asset.Json.TryGetProperty("sampling", out JsonElement sampling))
        {
            return sampling.GetString()!;
        }

        return IsSvg(asset) ? "linear" : SamplingModes[0];
    }

    /// <summary>Why <paramref name="asset"/> can't fill <paramref name="slot"/>, or null when it can.</summary>
    public static string? Problem(string slot, Definition asset)
    {
        JsonElement json = asset.Json;
        string media = MediaOf(asset);
        if (slot == "font")
        {
            return media == "font"
                ? null
                : $"{asset.QualifiedId} is a {media}, but a font slot needs a font asset (.ttf, .otf, .woff, or .woff2).";
        }

        if (media == "font")
        {
            return $"{asset.QualifiedId} is a font, but a {slot} expects visual or audio media.";
        }

        if (slot == "cube_object")
        {
            return media == "cube_object"
                ? null
                : $"{asset.QualifiedId} is {WithArticle(media)}, but a cube_object slot needs a cube object asset (media: \"cube_object\", a packed .cubeobject file).";
        }

        if (media == "cube_object")
        {
            return $"{asset.QualifiedId} is a cube object, which only a cube_object slot draws; {(slot == "wall_set" ? "a wall set" : $"a {slot}")} needs {(slot is "sound" or "music" ? "audio" : "an image, sheet, or figure")}.";
        }

        if (slot == "mesh")
        {
            return media is "mesh" or "model"
                ? null
                : $"{asset.QualifiedId} is {WithArticle(media)}, but a mesh slot needs a static .glb mesh (media: \"mesh\") or model asset.";
        }

        if (media == "mesh")
        {
            return $"{asset.QualifiedId} is a static 3D mesh, which only a mesh slot draws; {(slot == "wall_set" ? "a wall set" : $"a {slot}")} needs {(slot is "sound" or "music" ? "audio" : "an image, sheet, or figure")}.";
        }

        if (media == "model")
        {
            if (slot != "figure")
            {
                return $"{asset.QualifiedId} is a 3D model, which only a figure slot draws; {(slot == "wall_set" ? "a wall set" : $"a {slot}")} needs {(slot is "sound" or "music" ? "audio" : "an image or sheet")}.";
            }

            return json.TryGetProperty("figure", out _)
                ? null
                : $"{asset.QualifiedId} is a model used as a figure, so it needs a \"figure\" block: its kind, how tall it stands and the clips it plays.";
        }

        if (slot is "sound" or "music")
        {
            if (media == "audio")
            {
                return null;
            }

            return media == "video"
                ? $"{asset.QualifiedId} is a video, but a {slot} is audio."
                : $"{asset.QualifiedId} is a picture ({media}), but a {slot} is audio.";
        }

        if (media == "audio")
        {
            return $"{asset.QualifiedId} is audio, but {(slot == "wall_set" ? "a wall set" : $"a {slot}")} is something seen.";
        }

        if (IsSvg(asset) && slot is not ("picture" or "border"))
        {
            return $"{asset.QualifiedId} is an SVG image, which is only supported on DOM-rendered skin UI slots; {(slot == "wall_set" ? "a wall set" : $"a {slot}")} needs an 8-bit RGBA PNG.";
        }

        switch (slot)
        {
            case "picture":
                return null;
            case "surface":
                return media == "image" ? null : $"{asset.QualifiedId} is {WithArticle(media)}, but a surface is an image repeated across a face.";
            case "map":
                return media == "image" ? null : $"{asset.QualifiedId} is {WithArticle(media)}, but a terrain's height or ground map is an image.";
            case "plant":
                return media == "image" ? null : $"{asset.QualifiedId} is {WithArticle(media)}, but a terrain's vegetation is an image standing upright.";
            case "cube_picture":
                return media == "image" ? null : $"{asset.QualifiedId} is {WithArticle(media)}, but a cube object's picture is an image drawn whole over its cubes.";
            case "border":
                return media == "image" ? null : $"{asset.QualifiedId} is a {media}, but a border is an image cut into nine.";
            case "figure":
                if (media != "sheet")
                {
                    return $"{asset.QualifiedId} is {WithArticle(media)}, but a figure is a sheet that stands in the world. Make it a sheet (one frame is fine) with frame_size, faces and height.";
                }

                string[] missing = new[] { "faces", "height" }.Where(field => !json.TryGetProperty(field, out _)).ToArray();
                return missing.Length == 0
                    ? null
                    : $"{asset.QualifiedId} is used as a figure, so it needs {string.Join(" and ", missing.Select(field => $"\"{field}\""))}: which way the art faces and how tall it stands in cells.";
            case "tileset":
                return media == "sheet"
                    ? null
                    : $"{asset.QualifiedId} is {WithArticle(media)}, but a tileset needs a sheet with frame_size.";
            case "wall_set":
                if (media != "image")
                {
                    return $"{asset.QualifiedId} is a {media}, but a wall set is an image with wall and door regions.";
                }

                string[] regions = WallRegions.Take(2)
                    .Where(region => !json.TryGetProperty("regions", out JsonElement named) || !named.TryGetProperty(region, out _))
                    .ToArray();
                return regions.Length == 0
                    ? null
                    : $"{asset.QualifiedId} is used as a wall set, so it needs {string.Join(" and ", regions.Select(region => $"\"{region}\""))} in its \"regions\" (pixel rectangles in the image).";
            default:
                throw new ArgumentOutOfRangeException(nameof(slot), slot, "Not a media slot.");
        }
    }

    private static string WithArticle(string media) => media == "image" ? "an image" : $"a {media}";
}
