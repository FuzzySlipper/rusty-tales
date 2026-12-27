using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// One surface set's Engine materials at one voxel size: an authored catalog
/// holding a material and a repeating voxel surface for each surface (its
/// texture repeating every <c>size</c> metres), and the material made from
/// each. Ported from Rusty Rifles' dungeon materials.
/// </summary>
internal sealed class VoxelSurfaceMaterials : IDisposable
{
    private const uint CatalogVersion = 1;

    private readonly AuthoredCatalog _catalog;
    private readonly Dictionary<string, Material> _materials;

    private VoxelSurfaceMaterials(AuthoredCatalog catalog, Dictionary<string, Material> materials)
    {
        _catalog = catalog;
        _materials = materials;
    }

    /// <summary>The material for the surface named <paramref name="surface"/>.</summary>
    public Material this[string surface] => _materials[surface];

    /// <summary>
    /// The materials of <paramref name="surfaceSet"/> for voxels
    /// <paramref name="voxelMetres"/> metres across, or null when a texture's
    /// module can't be read. With <paramref name="withTones"/> a surface's <c>tones</c> are drawn.
    /// </summary>
    public static VoxelSurfaceMaterials? Create(
        IEngineContext engine,
        SceneArt art,
        RuleSet rules,
        ModuleSet set,
        Definition surfaceSet,
        double voxelMetres,
        IReadOnlyDictionary<string, float>? triplanarOverrides = null,
        IReadOnlyDictionary<string, float>? bumpOverrides = null,
        bool withTones = false)
    {
        List<Surface> surfaces = [];
        foreach (JsonProperty entry in surfaceSet.Json.GetProperty("surfaces").EnumerateObject())
        {
            Definition texture = rules.Reference(surfaceSet, $"$.surfaces.{entry.Name}.texture");
            VoxelTones? tones = withTones && entry.Value.TryGetProperty("tones", out _) ? VoxelTones.Read(entry.Value, surfaces.Count) : null;
            RenderResource? resource = tones is null ? art.RepeatingTextureFor(set, texture) : art.PixelTextureFor(set, texture);
            string? hash = art.ContentHashOf(set, texture);
            if (resource is null || hash is null)
            {
                return null;
            }

            JsonElement json = entry.Value;
            RenderResource? normalResource = null;
            if (json.TryGetProperty("normal", out _)
                && rules.TryReference(surfaceSet, $"$.surfaces.{entry.Name}.normal") is Definition normalDef)
            {
                normalResource = art.LinearRepeatingTextureFor(set, normalDef);
            }

            float normalScale = json.TryGetProperty("normal_scale", out JsonElement nsEl)
                ? Math.Max(0f, nsEl.GetSingle())
                : json.TryGetProperty("bump_strength", out JsonElement bsEl)
                    ? Math.Max(0f, bsEl.GetSingle())
                    : 1f;
            if (bumpOverrides is not null && bumpOverrides.TryGetValue(entry.Name, out float bumpOverride))
            {
                normalScale = Math.Max(0f, bumpOverride);
            }

            bool isTriplanar = json.TryGetProperty("projection", out JsonElement projEl)
                && string.Equals(projEl.GetString(), "triplanar", StringComparison.OrdinalIgnoreCase);
            float triplanarSharpness = json.TryGetProperty("triplanar_sharpness", out JsonElement tsEl)
                ? Math.Max(1f, tsEl.GetSingle())
                : isTriplanar ? 4f : 0f;
            if (triplanarOverrides is not null && triplanarOverrides.TryGetValue(entry.Name, out float tpOverride) && tpOverride > 0f)
            {
                triplanarSharpness = Math.Max(triplanarSharpness, tpOverride);
            }

            float[] size = json.TryGetProperty("size", out JsonElement sizeJson) ? sizeJson.EnumerateArray().Select(side => side.GetSingle()).ToArray() : [1f, 1f];
            (int width, int height) = rules.ImageSizes[texture];
            SurfaceRelief? relief = SurfaceRelief.Of(surfaceSet.Json, json);
            float alpha = json.TryGetProperty("alpha", out JsonElement alphaEl) ? Math.Clamp(alphaEl.GetSingle(), 0f, 1f) : 1f;
            bool clear = (json.TryGetProperty("clear", out JsonElement clearEl) && clearEl.GetBoolean()) || alpha < 0.999f;
            surfaces.Add(new Surface(
                entry.Name,
                texture,
                resource,
                normalResource,
                normalScale,
                triplanarSharpness,
                hash,
                (uint)width,
                (uint)height,
                Color(json, "color", Vector3.One),
                alpha,
                clear,
                json.TryGetProperty("roughness", out JsonElement roughness) ? roughness.GetSingle() : 0.9f,
                Color(json, "glow", Vector3.Zero),
                (float)(size[0] / voxelMetres),
                (float)(size[1] / voxelMetres),
                tones,
                relief));
        }

        List<Surface> textures = surfaces.DistinctBy(surface => surface.TextureId).ToList();
        AuthoredCatalog catalog = engine.AuthoredContent.AdmitCatalogPayload(new AuthoredCatalogPayloadAdmitRequest(
            textures.Select(surface => new AuthoredCatalogEntryInput(surface.TextureId, CatalogVersion, true, surface.Hash, false, string.Empty, true, $"{surfaceSet.QualifiedId} texture {surface.Texture.QualifiedId}"))
                .Concat(surfaces.Select(surface => new AuthoredCatalogEntryInput(surface.MaterialId, CatalogVersion, false, string.Empty, false, string.Empty, true, $"{surfaceSet.QualifiedId} {surface.Name}")))
                .ToArray(),
            surfaces.Select(surface => new AuthoredCatalogDependencyInput(surface.MaterialId, surface.TextureId, AssetVersionRequirementKind.Exact, CatalogVersion, true, surface.Hash)).ToArray(),
            surfaces.Select(surface => new AuthoredMaterialInput(
                surface.MaterialId, true, true, true, AuthoredStructuralClass.Solid,
                new Color(surface.Tint.X, surface.Tint.Y, surface.Tint.Z, surface.Alpha), true, surface.TextureId,
                AssetVersionRequirementKind.Exact, CatalogVersion, true, surface.Hash, surface.Roughness,
                new Color(1, 1, 1, 1), new Color(surface.Glow.X, surface.Glow.Y, surface.Glow.Z, 1), surface.Glow == Vector3.Zero ? 0 : 1,
                AuthoredUvStrategy.Planar)).ToArray(),
            textures.Select(surface => new AuthoredTextureInput(
                surface.TextureId, surface.Width, surface.Height,
                Media.SamplingOf(surface.Texture) == "linear" ? AuthoredTextureFilter.Linear : AuthoredTextureFilter.Nearest,
                AuthoredTextureWrap.Repeat)).ToArray(),
            Array.Empty<AuthoredVoxelAtlasInput>(),
            Array.Empty<AuthoredAtlasRegionInput>(),
            surfaces.Select(surface => new AuthoredVoxelSurfaceInput(
                surface.MaterialId, CatalogVersion, AuthoredVoxelSurfaceMappingKind.Repeat, surface.TextureId,
                AssetVersionRequirementKind.Exact, CatalogVersion, true, surface.Hash, string.Empty,
                AssetVersionRequirementKind.Any, 0, false, string.Empty, string.Empty,
                surface.RepeatX, surface.RepeatY, 0, 0, surface.Clear ? AuthoredVoxelAlphaModeKind.Blend : AuthoredVoxelAlphaModeKind.Opaque, 0)).ToArray()));

        Dictionary<string, Material> materials = new(StringComparer.Ordinal);
        try
        {
            foreach (Surface surface in surfaces)
            {
                Material material;
                if (surface.Tones is VoxelTones tones)
                {
                    MaterialRequest req = tones.Material(art.VoxelTonesShader, surface.Resource, new Vector2(1 / surface.RepeatX, 1 / surface.RepeatY));
                    if (surface.Clear)
                    {
                        req = req with
                        {
                            Color = new Color(1, 1, 1, surface.Alpha),
                            AlphaMode = MaterialAlphaMode.Blend,
                        };
                    }

                    material = engine.Graphics.CreateMaterial(req);
                }
                else if (surface.Clear)
                {
                    RenderResourceReference normRef = surface.NormalResource is RenderResource nr ? new(nr) : default;
                    material = engine.Graphics.CreateMaterial(new MaterialRequest(
                        new Color(surface.Tint.X, surface.Tint.Y, surface.Tint.Z, surface.Alpha),
                        new RenderResourceReference(surface.Resource),
                        surface.Roughness,
                        new Color(1, 1, 1, 1),
                        surface.Glow,
                        surface.Glow == Vector3.Zero ? 0f : 1f,
                        false,
                        MaterialAlphaMode.Blend,
                        0f,
                        0f,
                        normRef,
                        surface.NormalScale) with
                    {
                        TextureScale = new Vector2(1f / surface.RepeatX, 1f / surface.RepeatY),
                    });
                }
                else
                {
                    RenderResourceReference texRef = new(surface.Resource);
                    RenderResourceReference normRef = surface.NormalResource is RenderResource nr ? new(nr) : default;
                    material = engine.Graphics.CreateAuthoredMaterial(
                        surface.NormalResource is not null || surface.TriplanarSharpness > 0f
                            ? new AuthoredMaterialAppearanceRequest(catalog, surface.MaterialId, texRef, normRef, surface.NormalScale, surface.TriplanarSharpness)
                            : new AuthoredMaterialAppearanceRequest(catalog, surface.MaterialId, texRef));
                }

                materials[surface.Name] = material;
                if (surface.Relief is SurfaceRelief relief)
                {
                    engine.Graphics.SetCubeRelief(new CubeReliefRequest(material, relief.Picture, relief.Border, relief.Wear));
                }
            }
        }
        catch
        {
            foreach (Material material in materials.Values)
            {
                material.Dispose();
            }

            catalog.Dispose();
            throw;
        }

        return new VoxelSurfaceMaterials(catalog, materials);
    }

    /// <summary>
    /// Creates a standard 0..1 UV-mapped PBR <see cref="Material"/> for dedicated animated door slab meshes
    /// from the named <paramref name="doorSurface"/> in <paramref name="surfaceSet"/> (#11874).
    /// </summary>
    public static Material? CreateDoorMaterial(
        IEngineContext engine,
        SceneArt art,
        RuleSet rules,
        ModuleSet set,
        Definition surfaceSet,
        string doorSurface)
    {
        if (!surfaceSet.Json.TryGetProperty("surfaces", out JsonElement surfacesEl)
            || !surfacesEl.TryGetProperty(doorSurface, out JsonElement entry))
        {
            return null;
        }

        Definition texture = rules.Reference(surfaceSet, $"$.surfaces.{doorSurface}.texture");
        RenderResource? resource = art.TextureFor(set, texture);
        if (resource is null)
        {
            return null;
        }

        RenderResource? normalResource = null;
        if (entry.TryGetProperty("normal", out _)
            && rules.TryReference(surfaceSet, $"$.surfaces.{doorSurface}.normal") is Definition normalDef)
        {
            normalResource = art.LinearRepeatingTextureFor(set, normalDef);
        }

        Vector3 tint = Color(entry, "color", Vector3.One);
        float alpha = entry.TryGetProperty("alpha", out JsonElement aEl) ? Math.Clamp(aEl.GetSingle(), 0f, 1f) : 1f;
        bool clear = (entry.TryGetProperty("clear", out JsonElement cEl) && cEl.GetBoolean()) || alpha < 0.999f;
        float roughness = entry.TryGetProperty("roughness", out JsonElement rEl) ? rEl.GetSingle() : 0.85f;
        Vector3 glow = Color(entry, "glow", Vector3.Zero);
        float normalScale = entry.TryGetProperty("normal_scale", out JsonElement nsEl)
            ? Math.Max(0f, nsEl.GetSingle())
            : entry.TryGetProperty("bump_strength", out JsonElement bsEl)
                ? Math.Max(0f, bsEl.GetSingle())
                : 1f;

        RenderResourceReference normalMap = normalResource is RenderResource nr ? new RenderResourceReference(nr) : default;
        MaterialRequest request = new(
            new Color(tint.X, tint.Y, tint.Z, alpha),
            new RenderResourceReference(resource),
            roughness,
            new Color(1f, 1f, 1f, 1f),
            glow,
            glow == Vector3.Zero ? 0f : 1f,
            false,
            clear ? MaterialAlphaMode.Blend : MaterialAlphaMode.Opaque,
            0.5f,
            0f,
            normalMap,
            normalScale);

        return engine.Graphics.CreateMaterial(request);
    }

    public void Dispose()
    {
        foreach (Material material in _materials.Values)
        {
            material.Dispose();
        }

        _materials.Clear();
        _catalog.Dispose();
    }

    private static Vector3 Color(JsonElement json, string field, Vector3 fallback)
    {
        if (!json.TryGetProperty(field, out JsonElement color) || !AreaMaterials.TryParseHexColor(color.GetString(), out Vector3 rgb))
        {
            return fallback;
        }

        return rgb;
    }

    /// <summary>A catalog ID: its kind ("texture" or "material"), then a name of lowercase letters, digits and hyphens.</summary>
    private static string CatalogId(string kind, params string[] parts) =>
        kind + "/" + string.Join('-', parts.Select(part => new string(part.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray())));

    private sealed record Surface(
        string Name,
        Definition Texture,
        RenderResource Resource,
        RenderResource? NormalResource,
        float NormalScale,
        float TriplanarSharpness,
        string Hash,
        uint Width,
        uint Height,
        Vector3 Tint,
        float Alpha,
        bool Clear,
        float Roughness,
        Vector3 Glow,
        float RepeatX,
        float RepeatY,
        VoxelTones? Tones,
        SurfaceRelief? Relief)
    {
        public string TextureId => CatalogId("texture", Texture.Module, Texture.Id);

        public string MaterialId => CatalogId("material", Name);
    }
}
