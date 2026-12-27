using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Campaigns;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// A door as a kit's leaf draws it: two of the kit's voxels thick, with the same relief on both sides. Its columns run
/// from its hinge, its rows from the floor and its layers from the side that looks along -z to the one along +z.
/// </summary>
public sealed class VoxelLeaf
{
    private readonly VoxelBlock?[] _cells;

    /// <param name="own">The door's own surface, which the leaf calls "main".</param>
    /// <param name="scale">How many of the area's voxels one of the kit's is across.</param>
    /// <param name="mainOverride">Optional visual surface override for the slab and <c>main</c> layers (for example when charred), preserving unrelated trim.</param>
    public VoxelLeaf(VoxelPiece piece, VoxelStyle style, string own, int width, int height, int scale, string? mainOverride = null)
    {
        (Width, Height, Scale) = (width, height, scale);
        Half = 1 + piece.Proud;
        _cells = new VoxelBlock?[width * height * Depth];
        Main = new VoxelBlock(mainOverride ?? style.Surface(VoxelKit.Main, own));
        for (int row = 0; row < height; row++)
        {
            for (int column = 0; column < width; column++)
            {
                Set(column, row, -1, Main);
                foreach (VoxelPieceLayer layer in piece.At(column, row, width, height))
                {
                    for (int n = Math.Max(-1, layer.From); n < layer.To; n++)
                    {
                        string? surface = layer.Material is null
                            ? null
                            : mainOverride is not null && string.Equals(layer.Material, VoxelKit.Main, StringComparison.Ordinal)
                                ? mainOverride
                                : style.Surface(layer.Material, own);
                        Set(column, row, n, surface is not null ? new VoxelBlock(surface) : null);
                    }
                }
            }
        }
    }

    /// <summary>What its slab is made of, under the relief.</summary>
    public VoxelBlock Main { get; }

    public int Width { get; }

    public int Height { get; }

    public int Scale { get; }

    /// <summary>Its layers on either side of the middle of the wall.</summary>
    public int Half { get; }

    public int Depth => Half * 2;

    public VoxelBlock? this[int column, int row, int layer] => _cells[Index(column, row, layer)];

    /// <summary>The slots of its cells as a voxel body takes them: columns fastest, then rows, then layers.</summary>
    public uint[] Slots(Func<VoxelBlock, uint> slot) => Array.ConvertAll(_cells, cell => cell is VoxelBlock block ? slot(block) : 0);

    /// <summary>
    /// The area's voxels it fills while <paramref name="door"/> is shut. It keeps a voxel's gap to its frame, so that only
    /// the floor holds it.
    /// </summary>
    public IEnumerable<(int X, int Y, int Z, VoxelBlock Block)> Standing(VoxelDoorSpec door, int resolution)
    {
        (int hx, int hy, int hz) = (Round(door.HingeX), Round(door.HingeY), Round(door.HingeZ));
        for (int layer = 0; layer < Depth * Scale; layer++)
        {
            int through = layer - (Half * Scale);
            for (int row = 0; row < (Height * Scale) - 1; row++)
            {
                for (int column = 1; column < (Width * Scale) - 1; column++)
                {
                    if (this[column / Scale, row / Scale, layer / Scale] is VoxelBlock block)
                    {
                        yield return door.RunsAlongX
                            ? (hx + column, hy + row, hz + through, block)
                            : (hx - 1 - through, hy + row, hz + column, block);
                    }
                }
            }
        }

        int Round(float at) => (int)MathF.Round(at * resolution);
    }

    private void Set(int column, int row, int outward, VoxelBlock? block)
    {
        _cells[Index(column, row, Half + 1 + outward)] = block;
        _cells[Index(column, row, Half - 2 - outward)] = block;
    }

    private int Index(int column, int row, int layer) => column + (Width * (row + (Height * layer)));
}

/// <summary>The doors of an area that a kit draws in voxels, each a body that swings or slides.</summary>
internal sealed class VoxelLeaves(IEngineContext engine, int resolution, Func<VoxelBlock, uint> slot) : IDisposable
{
    private sealed class Hung(VoxelBody body, VoxelLeaf leaf, Transform at)
    {
        public VoxelBody Body { get; } = body;

        public VoxelLeaf Leaf { get; } = leaf;

        /// <summary>Where it is now, and the way it is on.</summary>
        public Transform At { get; set; } = at;

        public Transform From { get; set; }

        public Transform To { get; set; } = at;

        public TweenEasing Easing { get; set; }

        public double Seconds { get; set; }

        public double Passed { get; set; }

        public bool Visible { get; set; } = true;
    }

    /// <summary>A leaf is this much of its place, so that its faces never lie in those of the wall it goes into.</summary>
    private const float Play = 0.995f;

    private readonly Dictionary<string, Hung> _hung = new(StringComparer.Ordinal);
    private VoxelBodyPresentation? _look;

    public int Count => _hung.Count;

    /// <summary>Draws the doors in <paramref name="look"/>, which knows the slots of all their voxels.</summary>
    public void Show(VoxelBodyPresentation look)
    {
        _look = look;
        foreach (Hung door in _hung.Values)
        {
            engine.VoxelBodies.Show(new VoxelBodyShowRequest(look, door.Body) with { Visible = door.Visible });
        }
    }

    /// <summary>Hangs a door where its hinge is, or leaves the one that hangs there when it is the same leaf.</summary>
    public void Hang(string key, VoxelLeaf leaf, Transform at)
    {
        if (_hung.TryGetValue(key, out Hung? hung))
        {
            if (ReferenceEquals(hung.Leaf, leaf))
            {
                return;
            }

            at = hung.At;
            hung.Body.Dispose();
        }

        float size = Play * leaf.Scale / resolution;
        VoxelBody body = engine.VoxelBodies.Create(new VoxelBodyCreateRequest(
            new VoxelBodyCell((uint)leaf.Width, (uint)leaf.Height, (uint)leaf.Depth),
            size,
            Vector3.Zero,
            leaf.Slots(slot)) with
        {
            Transform = CornerOf(leaf, at),
            TextureOrigin = new VoxelAddress((int)(at.Translation.X / size), (int)(at.Translation.Y / size), (int)(at.Translation.Z / size)),
        });
        _hung[key] = new Hung(body, leaf, at);
        if (_look is not null)
        {
            engine.VoxelBodies.Show(new VoxelBodyShowRequest(_look, body));
        }
    }

    /// <summary>Sends a door to a new place, at once when it takes no time.</summary>
    public void Move(string key, Transform to, double seconds, string? easing)
    {
        Hung door = _hung[key];
        if (door.To == to)
        {
            return;
        }

        (door.From, door.To, door.Seconds, door.Passed, door.Easing) = (door.At, to, seconds, 0, SceneTweens.ParseEasing(easing));
        if (seconds <= 0)
        {
            Put(door, to);
        }
    }

    public void SetVisible(string key, bool visible)
    {
        Hung door = _hung[key];
        if (door.Visible != visible)
        {
            door.Visible = visible;
            if (_look is not null)
            {
                engine.VoxelBodies.Show(new VoxelBodyShowRequest(_look, door.Body) with { Visible = visible });
            }
        }
    }

    public void Step(float seconds)
    {
        foreach (Hung door in _hung.Values)
        {
            if (door.At == door.To)
            {
                continue;
            }

            door.Passed += seconds;
            float done = engine.Tween.Evaluate(door.Easing, (float)Math.Clamp(door.Passed / door.Seconds, 0, 1));
            Put(door, door.Passed >= door.Seconds
                ? door.To
                : new Transform(
                    Vector3.Lerp(door.From.Translation, door.To.Translation, done),
                    Quaternion.Slerp(door.From.Rotation, door.To.Rotation, done),
                    door.To.Scale));
        }
    }

    /// <summary>Takes away the doors that are no longer there.</summary>
    public void Keep(IReadOnlySet<string> keys)
    {
        foreach (string gone in _hung.Keys.Where(key => !keys.Contains(key)).ToList())
        {
            _hung[gone].Body.Dispose();
            _hung.Remove(gone);
        }
    }

    public void Dispose()
    {
        foreach (Hung door in _hung.Values)
        {
            door.Body.Dispose();
        }

        _hung.Clear();
    }

    private void Put(Hung door, Transform at)
    {
        door.At = at;
        engine.VoxelBodies.SetPose(new VoxelBodyPoseRequest(door.Body, CornerOf(door.Leaf, at)));
    }

    /// <summary>A body's place is its corner; a door's is the foot of its hinge, in the middle of the wall.</summary>
    private Transform CornerOf(VoxelLeaf leaf, Transform hinge)
    {
        float cell = (float)leaf.Scale / resolution;
        Vector3 corner = new(leaf.Width * cell * (1 - Play) / 2, 0, -leaf.Half * cell * Play);
        return new Transform(hinge.Translation + Vector3.Transform(corner, hinge.Rotation), hinge.Rotation, Vector3.One);
    }
}
