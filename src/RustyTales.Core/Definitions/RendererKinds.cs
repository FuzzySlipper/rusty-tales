using System.Text.Json;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Core.Definitions;

/// <summary>
/// The renderer kinds module data can name, and which kind draws a given
/// area or figure asset. An area or asset may name its kind; without one, its
/// shape says: an area with a tilemap is drawn as a tilemap, else from its
/// edge-wall map; a sheet as a billboard, or as its VDTM puppet when it names
/// one.
/// </summary>
public static class RendererKinds
{
    public const string EdgeWalls = "edge_walls";
    public const string Tilemap = "tilemap";
    public const string Billboard = "billboard";
    public const string Vdtm = "vdtm";
    public const string RiggedGlb = "rigged_glb";
    public const string DirectionalStills = "directional_stills";

    /// <summary>The kinds Tales draws itself. A domain declares more with <see cref="DomainRegistration.RendererKind"/>.</summary>
    public static IReadOnlyList<RendererKind> BuiltIn { get; } =
    [
        new(EdgeWalls, RendererSubject.Area,
            "The first-person dungeon built from the area's edge-wall \"map\": walls and doors on cell edges textured from its \"wall_set\", with floor and ceiling (no ceiling under a \"sky\"). The default for an area without a tilemap."),
        new(Tilemap, RendererSubject.Area,
            "The area's \"tilemap\" layers drawn as tiles on the ground: flat from above in an \"overhead\" view (tinted by authored lighting, unlit cells masked), with blocks_sight tiles raised as walls in a first-person view. The default for an area with a tilemap."),
        new(Billboard, RendererSubject.Figure,
            "A sheet standing as a flat picture turned to the camera, flipped to face left or right, playing its \"animations\" frame by frame. The default for a sheet."),
        new(Vdtm, RendererSubject.Figure,
            "A sheet's \"vdtm\" puppet drawn live on the GPU: a skinned mesh with calibrated orbit atlases, turned by yaw, playing puppet clips and wearing wardrobe variants. The default for a sheet with \"vdtm\"."),
        new(DirectionalStills, RendererSubject.Figure,
            "A sheet of still views of a figure seen from evenly spaced sides (\"figure.views\": 1, 2, 4, 8 or 16), standing upright and turned to the camera, "
            + "showing the view that matches the side the camera sees it from as it turns by yaw or the camera walks around it. Frame p * views + v is pose p from view v; when \"animations\" are declared, their \"frames\" list pose indices p (otherwise pose 0 shows)."),
        new(RiggedGlb, RendererSubject.Figure,
            "A \"model\" asset's skinned glTF mesh (.glb) with its own materials, turned by yaw and sized to \"figure.height\", playing the glTF animations its \"figure.clips\" map names, with \"figure.sockets\" joints that equipment and props are held on."),
    ];

    /// <summary>The built-in kinds, then those the registered domains declare.</summary>
    public static IReadOnlyList<RendererKind> All(DomainRegistry domains) => [.. BuiltIn, .. domains.RendererKinds];

    /// <summary>The kind named <paramref name="name"/> for <paramref name="subject"/>, built in or declared by a domain, or null.</summary>
    public static RendererKind? Find(RendererSubject subject, string name, DomainRegistry domains) =>
        All(domains).FirstOrDefault(kind => kind.Subject == subject && kind.Name == name);

    /// <summary>The kind that draws <paramref name="area"/>: its "renderer", else tilemap for a tilemap area, else continuous for a mapless continuous area, else edge walls.</summary>
    public static string AreaKindOf(Definition area)
    {
        if (area.Json.TryGetProperty("renderer", out JsonElement renderer))
        {
            return renderer.GetString()!;
        }

        if (area.Json.TryGetProperty("tilemap", out _))
        {
            return Tilemap;
        }

        if (area.Json.TryGetProperty("place_mesh", out _) && !area.Json.TryGetProperty("terrain", out _))
        {
            return RustyTales.Core.Domains.PlaceMeshDomain.Kind;
        }

        if (!area.Json.TryGetProperty("map", out _) && area.Json.TryGetProperty("continuous", out _))
        {
            return RustyTales.Core.Domains.ContinuousWorldDomain.Kind;
        }

        return EdgeWalls;
    }

    /// <summary>The kind that draws the figure asset: its "figure.kind", else VDTM for a sheet naming one, else billboard.</summary>
    public static string FigureKindOf(Definition asset)
    {
        if (asset.Json.TryGetProperty("figure", out JsonElement figure) && figure.TryGetProperty("kind", out JsonElement kind))
        {
            return kind.GetString()!;
        }

        return asset.Json.TryGetProperty("vdtm", out _) ? Vdtm : Billboard;
    }
}
