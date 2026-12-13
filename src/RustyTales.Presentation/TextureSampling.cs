using System.Numerics;
using Rusty.Engine;
using RustyTales.Kernel.Definitions;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation;

/// <summary>A region of a texture as UV coordinates: left, top, right, bottom (V runs down the image).</summary>
public readonly record struct UvRect(float U0, float V0, float U1, float V1);

/// <summary>
/// Translates an asset's authored sampling policy into the existing Engine
/// texture request and cropped UVs. Linear filtering needs a half-pixel inset
/// whenever a frame is cut from a larger image, otherwise its filter footprint
/// can include the adjacent frame.
/// </summary>
public static class TextureSampling
{
    public static TextureFilter Filter(IDefinition asset)
    {
        return AssetMedia.SamplingOf(asset) == "linear" ? TextureFilter.Linear : TextureFilter.Nearest;
    }

    public static SpriteAtlasFrame Frame(
        IDefinition asset,
        uint frameId,
        int x,
        int y,
        int width,
        int height,
        (int Width, int Height) image,
        Vector2 size)
    {
        (Vector2 min, Vector2 max) = Coordinates(asset, x, y, width, height, image);
        return new SpriteAtlasFrame(frameId, min, max, true, size);
    }

    public static UvRect Region(IDefinition asset, int x, int y, int width, int height, (int Width, int Height) image)
    {
        (Vector2 min, Vector2 max) = Coordinates(asset, x, y, width, height, image);
        return new UvRect(min.X, min.Y, max.X, max.Y);
    }

    private static (Vector2 Min, Vector2 Max) Coordinates(
        IDefinition asset,
        int x,
        int y,
        int width,
        int height,
        (int Width, int Height) image)
    {
        // A full image has no neighboring texels to bleed into it. For a
        // cropped frame or named region, keep the linear filter footprint
        // within the region by moving each edge half a source pixel inward.
        bool linear = AssetMedia.SamplingOf(asset) == "linear";
        bool croppedX = x > 0 || width < image.Width;
        bool croppedY = y > 0 || height < image.Height;
        float insetX = croppedX && linear && width > 1 ? 0.5f : 0;
        float insetY = croppedY && linear && height > 1 ? 0.5f : 0;
        return (
            new Vector2((x + insetX) / image.Width, (y + insetY) / image.Height),
            new Vector2((x + width - insetX) / image.Width, (y + height - insetY) / image.Height));
    }
}
