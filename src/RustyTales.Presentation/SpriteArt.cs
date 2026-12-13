using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Kernel.Definitions;

namespace RustyTales.Presentation;

/// <summary>
/// A sheet asset used as a figure, admitted to the Engine: an atlas of its frames sized in
/// world units (a cell is 1), the pivot its anchor stands on, and its
/// animations as playback frames. Figures made from it are billboards turned
/// to the camera around the vertical axis; <see cref="Scale"/> flips one to
/// face the other way, since the art faces only one.
/// </summary>
public sealed class SpriteArt : IDisposable
{
    private readonly IGraphicsService _graphics;
    private readonly Dictionary<string, (SpritePlaybackFrame[] Frames, bool Loop)> _animations = [];
    private readonly Dictionary<string, string> _clips = [];

    private SpriteArt(IGraphicsService graphics, SpriteAtlas atlas, int frameCount, Vector2 pivot, bool facesRight, float height)
    {
        _graphics = graphics;
        Atlas = atlas;
        FrameCount = frameCount;
        Pivot = pivot;
        FacesRight = facesRight;
        Height = height;
    }

    public SpriteAtlas Atlas { get; }

    /// <summary>Total number of atlas frames admitted from the sheet (0 to FrameCount - 1).</summary>
    public int FrameCount { get; }

    /// <summary>The anchor as a fraction of the frame, from its lower left.</summary>
    public Vector2 Pivot { get; }

    public bool FacesRight { get; }

    /// <summary>How tall a frame stands, in cells.</summary>
    public float Height { get; }

    /// <summary>The sheet's live GPU Bone-Local VDTM figure, when it names one; drawn in 3D with GPU skinning and calibrated orbit atlases.</summary>
    public VdtmArt? Vdtm { get; set; }

    public IReadOnlyCollection<string> Animations => _animations.Keys;

    /// <summary>Admits a checked figure sheet's frames from its <paramref name="texture"/>.</summary>
    public static SpriteArt Admit(IGraphicsService graphics, RenderResource texture, IDefinition asset, (int Width, int Height) image)
    {
        JsonElement json = asset.Json;
        int frameWidth = json.GetProperty("frame_size")[0].GetInt32();
        int frameHeight = json.GetProperty("frame_size")[1].GetInt32();
        int columns = image.Width / frameWidth;
        int count = json.TryGetProperty("frame_count", out JsonElement declared) ? declared.GetInt32() : columns * (image.Height / frameHeight);
        float height = (float)json.GetProperty("height").GetDouble();
        Vector2 size = new(height * frameWidth / frameHeight, height);

        SpriteAtlasFrame[] frames = new SpriteAtlasFrame[count];
        for (int index = 0; index < count; index++)
        {
            int x = index % columns * frameWidth;
            int y = index / columns * frameHeight;
            frames[index] = TextureSampling.Frame(asset, (uint)index, x, y, frameWidth, frameHeight, image, size);
        }

        // The anchor pixel's bottom edge stands on the floor, at its centre across.
        Vector2 pivot = json.TryGetProperty("anchor", out JsonElement anchor)
            ? new Vector2((anchor[0].GetInt32() + 0.5f) / frameWidth, 1 - ((anchor[1].GetInt32() + 1f) / frameHeight))
            : new Vector2(0.5f, 0);
        SpriteArt art = new(graphics, graphics.CreateSpriteAtlas(new SpriteAtlasCreateRequest(texture, frames)), count, pivot, json.GetProperty("faces").GetString() == "right", height);
        if (json.TryGetProperty("animations", out JsonElement animations))
        {
            foreach (JsonProperty animation in animations.EnumerateObject())
            {
                double seconds = 1 / animation.Value.GetProperty("fps").GetDouble();
                SpritePlaybackFrame[] played = animation.Value.GetProperty("frames").EnumerateArray()
                    .Select(frame => new SpritePlaybackFrame((uint)frame.GetInt32(), seconds))
                    .ToArray();
                bool loop = !animation.Value.TryGetProperty("loop", out JsonElement repeat) || repeat.GetBoolean();
                art._animations[animation.Name] = (played, loop);
                art._clips[animation.Name] = animation.Value.TryGetProperty("clip", out JsonElement clip) ? clip.GetString()! : animation.Name;
            }
        }

        return art;
    }

    /// <summary>
    /// A new figure showing frame 0, standing on its anchor. Cylindrical
    /// figures turn to the camera around the vertical axis (for the level
    /// camera); spherical ones face it fully, so they stay upright under a
    /// camera looking down (combat).
    /// </summary>
    public Appearance CreateFigure(BillboardMode billboard = BillboardMode.Cylindrical)
    {
        return _graphics.CreateSpriteFromAtlas(new SpriteFromAtlasRequest(
            Atlas, 0, Pivot, Vector2.One, billboard, SpriteSizeMode.World, 0, SpriteDepthPolicy.Default, new Color(1, 1, 1, 1)));
    }

    /// <summary>
    /// Starts <paramref name="animation"/> on a figure, or returns null when
    /// the sprite has no such animation. The product advances it in its
    /// updates (<c>AdvanceSpritePlayback</c>) and disposes it.
    /// </summary>
    public SpritePlayback? Play(Appearance figure, string animation)
    {
        if (!_animations.TryGetValue(animation, out (SpritePlaybackFrame[] Frames, bool Loop) played))
        {
            return null;
        }

        SpritePlayback playback = _graphics.CreateSpritePlayback(new SpritePlaybackCreateRequest(
            figure, Atlas, played.Frames, ReadOnlyMemory<SpritePlaybackMarker>.Empty,
            played.Loop ? SpritePlaybackLoopMode.Loop : SpritePlaybackLoopMode.OneShot, 1));
        _graphics.ControlSpritePlayback(new SpritePlaybackControlRequest(playback, SpritePlaybackControl.Start));
        return playback;
    }

    /// <summary>Looks up a declared animation's frame sequence and loop flag.</summary>
    public bool TryGetAnimation(string animation, out SpritePlaybackFrame[] frames, out bool loop)
    {
        if (_animations.TryGetValue(animation, out (SpritePlaybackFrame[] Frames, bool Loop) entry))
        {
            frames = entry.Frames;
            loop = entry.Loop;
            return true;
        }

        frames = [];
        loop = true;
        return false;
    }

    /// <summary>The puppet clip <paramref name="animation"/> plays: its "clip", or a clip of the same name.</summary>
    public string ClipOf(string animation) => _clips.GetValueOrDefault(animation, animation);

    /// <summary>Whether <paramref name="animation"/> repeats; an animation the sheet doesn't have loops.</summary>
    public bool Loops(string animation) => !_animations.TryGetValue(animation, out (SpritePlaybackFrame[] Frames, bool Loop) played) || played.Loop;

    /// <summary>The transform scale that faces a figure right or left: a negative X scale mirrors it.</summary>
    public Vector3 Scale(bool faceRight) => new(faceRight == FacesRight ? 1 : -1, 1, 1);

    public void Dispose()
    {
        Vdtm?.Dispose();
        Atlas.Dispose();
    }
}
