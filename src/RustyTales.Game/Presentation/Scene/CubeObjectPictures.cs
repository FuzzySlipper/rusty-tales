using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// The materials that draw one cube object asset's pictures: a label, a poster or a dial laid over chosen cubes. They are
/// bound to a side of the variants its model gave those cubes alone, so a cube keeps its part of the picture in every
/// piece the object breaks into, and its other sides look as their surface does.
/// </summary>
internal sealed class CubeObjectPictures : IDisposable
{
    private readonly List<(CubeObjectPictureFit Fit, Material Material)> _laid = [];
    private readonly Dictionary<(int Picture, Vector2 Scale, Vector2 Offset), Material> _materials = [];

    private CubeObjectPictures()
    {
    }

    /// <summary>The materials of <paramref name="asset"/>'s pictures, or null when it has none that can be drawn.</summary>
    public static CubeObjectPictures? Create(IEngineContext engine, SceneArt art, RuleSet rules, ModuleSet set, Definition asset, CubeObjectData model)
    {
        if (model.Pictures.Count == 0)
        {
            return null;
        }

        Color white = new(1, 1, 1, 1);
        CubeObjectPictures pictures = new();
        try
        {
            foreach (CubeObjectPictureFit fit in model.PictureFits())
            {
                if (rules.TryReference(asset, $"$.pictures.{model.Pictures[fit.Picture].Shows}") is not Definition image
                    || art.TextureFor(set, image) is not RenderResource texture)
                {
                    continue;
                }

                (int, Vector2 Scale, Vector2 Offset) laid = (fit.Picture, new Vector2(fit.ScaleX, fit.ScaleY), new Vector2(fit.OffsetX, fit.OffsetY));
                if (!pictures._materials.TryGetValue(laid, out Material? material))
                {
                    pictures._materials[laid] = material = engine.Graphics.CreateMaterial(
                        new MaterialRequest(white, new RenderResourceReference(texture), 0.75f, white, default, 0, false) with
                        {
                            TextureScale = laid.Scale,
                            TextureOffset = laid.Offset,
                        });
                }

                pictures._laid.Add((fit, material));
            }
        }
        catch
        {
            pictures.Dispose();
            throw;
        }

        return pictures._laid.Count == 0 ? null : pictures;
    }

    /// <summary><paramref name="look"/> with the pictures on top, for a model whose surfaces have these material slots.</summary>
    public VoxelBodyPresentationCreateRequest On(VoxelBodyPresentationCreateRequest look, IReadOnlyList<uint> surfaceSlots)
    {
        List<VoxelSceneFaceMaterialBinding> faces = [.. look.FaceMaterials.ToArray()];
        foreach ((CubeObjectPictureFit fit, Material material) in _laid)
        {
            if (surfaceSlots[fit.Surface] is uint slot and not 0)
            {
                faces.Add(new VoxelSceneFaceMaterialBinding(fit.Variant, slot, FaceOf(fit.Side), material));
            }
        }

        return look with { FaceMaterials = faces.ToArray() };
    }

    public void Dispose()
    {
        foreach (Material material in _materials.Values)
        {
            material.Dispose();
        }

        _materials.Clear();
        _laid.Clear();
    }

    internal static SpatialFace FaceOf(CubeObjectSide side) => side switch
    {
        CubeObjectSide.North => SpatialFace.NegZ,
        CubeObjectSide.East => SpatialFace.PosX,
        CubeObjectSide.South => SpatialFace.PosZ,
        CubeObjectSide.West => SpatialFace.NegX,
        CubeObjectSide.Top => SpatialFace.PosY,
        _ => SpatialFace.NegY,
    };
}
