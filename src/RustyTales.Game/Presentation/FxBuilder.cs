using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;

namespace RustyTales.Presentation;

/// <summary>Where a renderer takes the Engine IDs of the fx it builds.</summary>
internal sealed record FxIds(Func<ulong> Object, Func<ulong> Emitter, Func<ulong> Light, Func<ulong> Decal);

/// <summary>
/// Builds an <see cref="FxRecipe"/>'s Engine emitters, sprites, lights and decals. The renderer that asked
/// decides where the <see cref="FxInstance"/> stands and how long it lasts.
/// </summary>
internal sealed class FxBuilder(IEngineContext engine, DecalImage decals) : IDisposable
{
    /// <summary>Sprite pivot of an fx that stands on its anchor: a cell's or a prefab's.</summary>
    public static readonly Vector2 Standing = new(0.5f, 0f);

    /// <summary>Sprite pivot of an fx centred on its anchor: a hit, a caster's hand, a weapon.</summary>
    public static readonly Vector2 Centred = new(0.5f, 0.5f);

    private RenderResource? _softDot;
    private RenderResource? _pixelSquare;

    /// <summary>
    /// Builds <paramref name="recipe"/> at <paramref name="anchor"/>. Particle and light layers start shown
    /// when <paramref name="visible"/>; a decal shows from the first <see cref="FxInstance.Place"/>.
    /// A sprite or decal layer whose picture can't be drawn is left out.
    /// </summary>
    public FxInstance Build(
        FxRecipe recipe,
        RuleSet? rules,
        Func<Definition, RenderResource?> textureFor,
        FxIds ids,
        Vector3 anchor,
        bool visible,
        Vector2 spritePivot,
        int spriteOrder)
    {
        FxInstance built = new(anchor, visible);
        foreach (FxParticleLayer layer in recipe.Particles)
        {
            RenderResourceReference sprite = default;
            if (layer.Visual == PresentationParticleVisual.Billboard)
            {
                sprite = layer.Sprite is Definition picture && textureFor(picture) is RenderResource texture
                    ? texture
                    : layer.CrispDot ? PixelSquare() : SoftDot();
            }

            built.Emitters.Add(new FxEmitter(engine, ids.Emitter(), recipe.Id, layer, sprite, anchor, visible));
        }

        foreach (FxSpriteLayer layer in recipe.Sprites)
        {
            if (rules is not null
                && layer.Picture is Definition picture
                && textureFor(picture) is RenderResource texture
                && rules.ImageSizes.TryGetValue(picture, out (int Width, int Height) size))
            {
                built.Sprites.Add(Sprite(layer, picture, texture, size, ids.Object(), spritePivot, spriteOrder, built.Handles));
            }
        }

        foreach (FxLightLayer layer in recipe.Lights)
        {
            built.Lights.Add(new FxLight(engine, ids.Light(), layer, anchor, visible));
        }

        foreach (FxDecalLayer layer in recipe.Decals)
        {
            if (layer.Picture is Definition picture && textureFor(picture) is RenderResource texture)
            {
                built.Decals.Add(new FxDecal(engine, decals, ids.Decal(), layer, texture, picture.QualifiedId));
            }
        }

        return built;
    }

    /// <summary>The built-in soft glow particles draw without a sprite of their own.</summary>
    public RenderResource SoftDot() =>
        _softDot ??= Texture("fx-soft-dot.png", SoftDotPng(16), TextureFilter.Linear);

    public void Dispose()
    {
        _softDot?.Dispose();
        _softDot = null;
        _pixelSquare?.Dispose();
        _pixelSquare = null;
    }

    private RenderResource PixelSquare() =>
        _pixelSquare ??= Texture("fx-pixel-dot.png", PixelSquarePng(4), TextureFilter.Nearest);

    private RenderResource Texture(string name, byte[] png, TextureFilter filter)
    {
        using ContentReference content = engine.Content.AdmitReference(new ContentAdmissionRequest(name, png, Array.Empty<ContentSourceFile>()));
        return engine.Graphics.OpenResourceFromContent(new RenderResourceContentRequest(content, filter, TextureWrap.Clamp)).Handle;
    }

    private FxSprite Sprite(
        FxSpriteLayer layer,
        Definition picture,
        RenderResource texture,
        (int Width, int Height) size,
        ulong objectId,
        Vector2 pivot,
        int order,
        List<IDisposable> handles)
    {
        int width = size.Width;
        int height = size.Height;
        int count = 1;
        if (Media.MediaOf(picture) == "sheet")
        {
            width = picture.Json.GetProperty("frame_size")[0].GetInt32();
            height = picture.Json.GetProperty("frame_size")[1].GetInt32();
            count = picture.Json.TryGetProperty("frame_count", out JsonElement declared)
                ? declared.GetInt32()
                : (size.Width / width) * (size.Height / height);
        }

        Vector2 worldSize = new(layer.Height * width / height, layer.Height);
        int columns = Math.Max(1, size.Width / width);
        SpriteAtlasFrame[] frames = new SpriteAtlasFrame[count];
        for (int index = 0; index < count; index++)
        {
            frames[index] = TextureSampling.Frame(picture, (uint)index, index % columns * width, index / columns * height, width, height, size, worldSize);
        }

        SpriteAtlas atlas = engine.Graphics.CreateSpriteAtlas(new SpriteAtlasCreateRequest(texture, frames));
        handles.Add(atlas);
        SpriteMaterialDescriptor material = new(
            SpriteLightingMode.Unlit,
            default,
            default,
            0f,
            0f,
            SpriteAlphaMode.Blend,
            0f,
            SpriteShadowPolicy.None,
            layer.Blend,
            layer.Softness,
            default,
            layer.EmissionColor,
            layer.EmissionIntensity,
            default,
            layer.WindBend,
            layer.WindWholeTexels);
        Appearance appearance = engine.Graphics.CreateSpriteFromAtlas(new SpriteFromAtlasRequest(
            atlas,
            0,
            pivot,
            Vector2.One,
            layer.Billboard,
            SpriteSizeMode.World,
            order,
            SpriteDepthPolicy.Default,
            layer.Tint,
            material));
        handles.Add(appearance);

        FxSpriteAnimation? animation = Animation(layer.Animation, picture, appearance, atlas);
        if (animation is not null)
        {
            handles.Add(animation.Playback);
        }

        return new FxSprite(objectId, appearance, animation, layer.Offset);
    }

    /// <summary>Starts the sheet's <paramref name="animation"/>, or its first one; null for a still picture.</summary>
    private FxSpriteAnimation? Animation(string? animation, Definition picture, Appearance appearance, SpriteAtlas atlas)
    {
        if (!picture.Json.TryGetProperty("animations", out JsonElement animations))
        {
            return null;
        }

        if (animation is null || !animations.TryGetProperty(animation, out JsonElement chosen))
        {
            chosen = animations.EnumerateObject().Select(entry => entry.Value).FirstOrDefault();
        }

        if (chosen.ValueKind != JsonValueKind.Object || chosen.GetProperty("frames").GetArrayLength() == 0)
        {
            return null;
        }

        RustyTales.Sdk.Presentation.SheetAnimationClip clip = RustyTales.Sdk.Presentation.SheetAnimationTiming.Parse(chosen);
        double fps = clip.EffectiveFps;
        SpritePlaybackFrame[] played = new SpritePlaybackFrame[clip.Frames.Length];
        for (int i = 0; i < clip.Frames.Length; i++)
        {
            played[i] = new SpritePlaybackFrame((uint)clip.Frames[i], clip.FrameDelaysMs[i] / 1000.0);
        }

        bool loop = clip.Loop;
        SpritePlayback playback = engine.Graphics.CreateSpritePlayback(new SpritePlaybackCreateRequest(
            appearance,
            atlas,
            played,
            ReadOnlyMemory<SpritePlaybackMarker>.Empty,
            loop ? SpritePlaybackLoopMode.Loop : SpritePlaybackLoopMode.OneShot,
            1));
        engine.Graphics.ControlSpritePlayback(new SpritePlaybackControlRequest(playback, SpritePlaybackControl.Start));
        return new FxSpriteAnimation(engine.Graphics, playback, played.Length, fps, loop);
    }

    private static byte[] SoftDotPng(int size)
    {
        byte[] pixels = new byte[size * size * 4];
        float center = (size - 1) * 0.5f;
        float radius = size * 0.5f;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = (x - center) / radius;
                float dy = (y - center) / radius;
                float dist = MathF.Sqrt((dx * dx) + (dy * dy));
                float alpha = Math.Clamp(1f - dist, 0f, 1f);
                alpha *= alpha;
                int idx = ((y * size) + x) * 4;
                pixels[idx] = 255;
                pixels[idx + 1] = 255;
                pixels[idx + 2] = 255;
                pixels[idx + 3] = (byte)Math.Clamp((int)MathF.Round(alpha * 255f), 0, 255);
            }
        }

        return EnvironmentalFx.EncodeRgbaPng(size, size, pixels);
    }

    private static byte[] PixelSquarePng(int size)
    {
        byte[] pixels = new byte[size * size * 4];
        Array.Fill(pixels, (byte)255);
        return EnvironmentalFx.EncodeRgbaPng(size, size, pixels);
    }
}
