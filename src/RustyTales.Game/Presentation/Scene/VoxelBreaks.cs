using System.Diagnostics;
using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Domains;
using RustyTales.Sdk;

namespace RustyTales.Presentation.Scene;

/// <summary>Voxels of one kind side by side that a blast broke, and how they leave.</summary>
/// <param name="Slot">What they are of, by material slot.</param>
/// <param name="Middle">In the Engine's frame.</param>
internal sealed record VoxelLump(VoxelAddress[] Voxels, uint Slot, Vector3 Middle, Vector3 Velocity);

/// <summary>
/// What falls in a breakable voxel area. Whatever a cut leaves without a hold on the floor leaves the scene as a voxel
/// body and breaks up where it hits hard. Once it lies still, walking, shots and navigation meet it as they meet a wall:
/// a piece that lies square is voxels of the scene again, and one that leans stays as it lies, with its shape in the
/// scene's collision.
/// </summary>
internal sealed class VoxelBreaks : IDisposable
{
    private const float StepSeconds = 1f / 60f;
    private const float MostSecondsAtOnce = 0.1f;
    private const float Gravity = -14f;

    /// <summary>Kilograms in a cubic metre of water: a lighter piece floats in it.</summary>
    private const float WaterDensity = 1000f;

    /// <summary>How far under its middle, as a share of its thinnest side, a floating piece is looked for water.</summary>
    private const float FloatsAt = 0.3f;

    /// <summary>A piece under this many cells' widths cubed is dust.</summary>
    private const double SmallestPiece = 0.008;

    /// <summary>A piece over this many cells' widths cubed breaks where it lands.</summary>
    private const double BreaksOver = 0.15;
    private const float HardLanding = 2.2f;
    private const int MostBreaks = 2;

    private const float StillSpeed = 0.12f;
    private const float StillTurn = 0.25f;
    private const float StillSeconds = 0.4f;
    private const float LongestFall = 8f;

    private const float PushSpeed = 1.1f;

    /// <summary>How many pieces fly and fall at once, at the most, when a blast adds to them. The rest of what it broke is dust.</summary>
    private const int MostThrown = 32;

    /// <summary>How many of them begin in one update, at the most: each takes a good part of a millisecond, and a front breaks things for several updates.</summary>
    private const int MostThrownAtOnce = 6;

    /// <summary>World units a second a piece is thrown at, at the most.</summary>
    private const float FastestThrown = 18f;

    /// <summary>How far from its middle, in world units, a piece is hit, so that it tumbles.</summary>
    private const float OffMiddle = 0.12f;

    /// <summary>How far, as the sine of the angle, a piece may lie from square and still become voxels.</summary>
    private const float Square = 0.06f;

    /// <summary>Collision parts of leaning pieces count up from here, away from the area's own.</summary>
    private const ulong FirstPart = 0x7000_0000UL;

    /// <summary>Maximum Engine debris cubes spawned by one edit (#12800/#12802).</summary>
    internal const uint MostDebris = 600;

    private readonly IEngineContext _engine;
    private readonly SpatialSession _session;
    private readonly ISpatialSession _collision;
    private readonly VoxelField _field;
    private readonly int _resolution;
    /// <summary>What holds a piece up: each map cell's floor, and the area's outer cells over their whole height.</summary>
    private readonly VoxelBodySceneRegion[] _ground;

    /// <summary>What is at or over the ceiling. It neither falls nor holds anything.</summary>
    private readonly VoxelBodySceneRegion[] _above;

    private readonly DynamicsWorld _world;
    private readonly List<Falling> _falling = [];
    private readonly List<Lying> _lying = [];
    private ulong _nextPart = FirstPart;
    private uint _stepsSinceBind;
    private readonly Random _random = new(12277);
    private VoxelBodyPresentation? _look;
    private bool _collisionMoved = true;
    private float _owed;
    private VoxelPlace? _boundWater;
    private readonly List<DynamicsAction> _pendingActions = [];

    private sealed class Falling(VoxelBody body, DynamicsBody dynamics, int breaks)
    {
        public VoxelBody Body { get; } = body;
        public DynamicsBody Dynamics { get; } = dynamics;
        public int Breaks { get; } = breaks;
        public Vector3 Velocity { get; set; }
        public float Still { get; set; }
        public float Age { get; set; }
    }

    /// <summary>A piece at rest at an angle: a body in no world, with a collision part of its shape.</summary>
    private sealed record Lying(VoxelBody Body, ulong Part, Vector3 Min, Vector3 Max, int Breaks);

    public VoxelBreaks(IEngineContext engine, SpatialSession session, ISpatialSession collision, VoxelField field, AreaVoxels voxels)
    {
        _engine = engine;
        _session = session;
        _collision = collision;
        _field = field;
        _resolution = voxels.Resolution;
        (int[,] floor, int[,] cap) = voxels.BreakableHolds();
        _ground = Regions(floor, height => (field.Bottom, Math.Min(height, field.Top)));
        _above = Regions(cap, height => (height, field.Top));
        _world = engine.Dynamics.CreateWorld(new DynamicsWorldConfig(new Vector3(0, Gravity, 0)));
    }

    /// <summary>Who stands where, as feet and height, so nothing comes to rest inside anyone.</summary>
    public Func<IEnumerable<Vector3>> Standing { get; set; } = () => [];

    /// <summary>What falling changed, by voxel, for the save.</summary>
    public required Dictionary<(int X, int Y, int Z), string?> Falls { get; init; }

    public required Func<uint, string> NameOf { get; init; }

    public required Func<string, uint> SlotOf { get; init; }

    /// <summary>Told where voxels fell away or came to rest, once the area's field has it.</summary>
    public required Action<IEnumerable<VoxelAddress>> Changed { get; init; }

    /// <summary>Told whenever static collision in the shared spatial session changes (lying pieces added, woken, or settled; #12876).</summary>
    public Action? CollisionChanged { get; init; }

    /// <summary>What the slots are of, for what pieces of them weigh.</summary>
    public required VoxelMatters Matters { get; init; }

    /// <summary>The place whose water pieces float in, sink in and drift with, or null.</summary>
    public VoxelPlace? Water { get; set; }

    /// <summary>What falls moves in it, and so what a blast throws.</summary>
    public DynamicsWorld World => _world;

    /// <summary>Total number of <c>BindWorldCollision</c> calls issued by this world (diagnostics &amp; tests, #12877).</summary>
    internal int CollisionBindCount { get; private set; }

    /// <summary>
    /// Binds the loaded level's static voxel collision and runs one empty broadphase step during load so the first
    /// charge/fall only pays incremental diff cost (#12877).
    /// </summary>
    public void WarmCollision()
    {
        if (!_collisionMoved)
        {
            return;
        }

        Timed("load.physics_bind", () =>
        {
            _engine.Dynamics.BindWorldCollision(new DynamicsWorldCollisionBindingRequest(_world, _session));
            return 0;
        });
        CollisionBindCount++;
        _collisionMoved = false;
        _stepsSinceBind = 0;
        if (_falling.Count == 0)
        {
            Timed("load.physics_warm", () => _engine.Dynamics.Step(new DynamicsStepRequest(_world, StepSeconds, 1, ReadOnlyMemory<DynamicsAction>.Empty)));
        }
    }

    private int _nextLying;

    /// <summary>The pieces that are not voxels of the scene now, as a save keeps them.</summary>
    public List<FallenPiece> Kept() =>
    [
        .. _falling.Select(piece => Keep(piece.Body, true, piece.Breaks)),
        .. _lying.Select(piece => Keep(piece.Body, false, piece.Breaks)),
    ];

    private FallenPiece Keep(VoxelBody body, bool falling, int breaks)
    {
        VoxelBodyReadout read = _engine.VoxelBodies.Read(body);
        ReadOnlySpan<VoxelBodyCellValue> cells = _engine.VoxelBodies.ReadCells(body).Span;
        List<string> surfaces = [];
        Dictionary<uint, ushort> numbers = new() { [0] = 0 };
        ushort[] voxels = new ushort[cells.Length];
        for (int i = 0; i < voxels.Length; i++)
        {
            uint slot = cells[i].MaterialSlot;
            if (!numbers.TryGetValue(slot, out ushort number))
            {
                surfaces.Add(NameOf(slot));
                numbers[slot] = number = (ushort)surfaces.Count;
            }

            voxels[i] = number;
        }

        (Vector3 at, Quaternion turned) = (read.Transform.Translation, read.Transform.Rotation);
        return new FallenPiece(
            (int)read.Size.X,
            (int)read.Size.Y,
            (int)read.Size.Z,
            surfaces,
            voxels,
            (at.X, at.Y, at.Z),
            (turned.X, turned.Y, turned.Z, turned.W),
            (read.TextureOrigin.X, read.TextureOrigin.Y, read.TextureOrigin.Z),
            falling,
            breaks);
    }

    /// <summary>Puts saved pieces back where they were.</summary>
    public void Restore(IEnumerable<FallenPiece> pieces)
    {
        foreach (FallenPiece piece in pieces)
        {
            uint[] slots = [0, .. piece.Surfaces.Select(SlotOf)];
            VoxelBody body = _engine.VoxelBodies.Create(new VoxelBodyCreateRequest(
                new VoxelBodyCell((uint)piece.Width, (uint)piece.Height, (uint)piece.Depth),
                1.0 / _resolution,
                Vector3.Zero,
                Array.ConvertAll(piece.Voxels, number => slots[number])) with
            {
                Transform = new Transform(
                    new Vector3(piece.Position.X, piece.Position.Y, piece.Position.Z),
                    new Quaternion(piece.Rotation.X, piece.Rotation.Y, piece.Rotation.Z, piece.Rotation.W),
                    Vector3.One),
                TextureOrigin = new VoxelAddress(piece.Texture.X, piece.Texture.Y, piece.Texture.Z),
            });
            if (_look is not null)
            {
                _engine.VoxelBodies.Show(new VoxelBodyShowRequest(_look, body));
            }

            if (piece.Falling)
            {
                _falling.Add(new Falling(body, _engine.VoxelBodies.Bind(Moving(body, Swept)), piece.Breaks));
            }
            else
            {
                Lie(body, piece.Breaks);
            }
        }
    }

    /// <summary>Takes the leaning pieces' shapes out of a collision session that stays in use.</summary>
    public void LeaveCollision()
    {
        if (_lying.Count > 0)
        {
            _collision.ApplyCollisionResidency(new SpatialCollisionResidency([], [], [], [.. _lying.Select(piece => piece.Part)]));
            CollisionChanged?.Invoke();
        }
    }

    public int FallingCount => _falling.Count;

    public int LyingCount => _lying.Count;

    /// <summary>Cuts what lies loose or is falling. True when a leaning piece gave way.</summary>
    public bool Hit(IReadOnlyList<VoxelCarve> cuts)
    {
        bool woke = false;
        foreach (VoxelCarve cut in cuts)
        {
            Vector3 at = new((float)cut.X, (float)cut.Z, (float)cut.Y);
            Vector3 reach = new((float)cut.Radius + 0.1f);
            foreach (Lying piece in _lying.ToArray())
            {
                if (Overlaps(at - reach, at + reach, piece.Min, piece.Max))
                {
                    Wake(piece);
                    woke = true;
                }
            }

            foreach (Falling piece in _falling.ToArray())
            {
                VoxelBodyEditResult result = Timed("fall.cut", () => _engine.VoxelBodies.Edit(new VoxelBodyEditRequest(piece.Body, VoxelBodyBrush.Sphere(at, (float)cut.Radius)) with
                {
                    RubbleBelow = Dust,
                    Debris = new VoxelDebris(MostDebris),
                    DebrisMatters = Matters.Table.Debris,
                }));
                if (result.Changed)
                {
                    Divide(piece, result, piece.Breaks);
                }
            }
        }

        return woke;
    }

    /// <summary>Lets what lies near a point move, as a blast is about to push it.</summary>
    public void Wake(Vector3 at, float reach)
    {
        foreach (Lying piece in _lying.Where(piece => Vector3.Distance(at, Vector3.Clamp(at, piece.Min, piece.Max)) < reach).ToList())
        {
            Wake(piece);
        }
    }

    /// <summary>Makes what fell what a fire says is left of it. True when something that lay gave way.</summary>
    public bool Burn(ReadOnlyMemory<FireChange> changes)
    {
        HashSet<VoxelBodyReference> thinner = [];
        foreach (FireChange change in changes.Span)
        {
            if (change.Body.Value != 0 && change.Event == FireEvent.Burnt && !change.Solid)
            {
                thinner.Add(change.Body);
            }
        }

        // The scene collides with a lying piece as it lay down, so one that loses a part lies down anew.
        List<Lying> woken = [.. _lying.Where(piece => thinner.Contains(piece.Body))];
        woken.ForEach(Wake);
        ReadOnlyMemory<BlastBreak>.Empty.BreakBodies(
            _engine.VoxelBodies,
            changes,
            result =>
            {
                if (result.Changed && _falling.Find(piece => result.Body == piece.Body) is Falling piece)
                {
                    Divide(piece, result, piece.Breaks);
                }
            },
            Dust,
            debris: new VoxelDebris(MostDebris),
            debrisMatters: Matters.Table.Debris);
        return woken.Count > 0;
    }

    /// <summary>
    /// Throws the largest lumps of what a blast broke out of the scene. The others come back: they are dust, for the scene to
    /// clear.
    /// </summary>
    public List<VoxelLump> Throw(IEnumerable<VoxelLump> lumps)
    {
        int room = Math.Min(MostThrownAtOnce, MostThrown - _falling.Count);
        List<VoxelLump> dust = [];
        foreach (VoxelLump lump in lumps.OrderByDescending(lump => lump.Voxels.Length))
        {
            if (room <= 0 || lump.Voxels.Length < Dust)
            {
                dust.Add(lump);
                continue;
            }

            room--;
            float speed = lump.Velocity.Length();
            Vector3 velocity = speed > FastestThrown ? lump.Velocity * (FastestThrown / speed) : lump.Velocity;
            Falling piece = Loosen(lump.Voxels, swept: true);
            Vector3 off = new Vector3((float)_random.NextDouble() - 0.5f, (float)_random.NextDouble() - 0.5f, (float)_random.NextDouble() - 0.5f) * (2 * OffMiddle);
            _engine.Dynamics.ApplyPointImpulse(new DynamicsPointImpulseRequest(piece.Dynamics, lump.Middle + off, velocity * MassOf(piece.Body, lump.Voxels.Length)));
            piece.Velocity = velocity;
        }

        return dust;
    }

    private uint Dust => (uint)Math.Max(1, SmallestPiece * Math.Pow(_resolution, 3));

    private static bool Overlaps(Vector3 min, Vector3 max, Vector3 otherMin, Vector3 otherMax) =>
        min.X <= otherMax.X && max.X >= otherMin.X && min.Y <= otherMax.Y && max.Y >= otherMin.Y && min.Z <= otherMax.Z && max.Z >= otherMin.Z;

    private static T Timed<T>(string name, Func<T> work)
    {
        long started = Stopwatch.GetTimestamp();
        T result = work();
        double took = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        VoxelAreaRenderer.Costs[name + "_ms"] = took;
        VoxelAreaRenderer.Costs[name + "_worst_ms"] = Math.Max(VoxelAreaRenderer.Costs.GetValueOrDefault(name + "_worst_ms"), took);
        return result;
    }

    /// <summary>Told that the scene's voxels changed without a cut, so that what falls meets them as they are.</summary>
    public void SceneChanged() => _collisionMoved = true;

    /// <summary>Draws the pieces in <paramref name="look"/>, which knows the slots of all their voxels.</summary>
    public void Show(VoxelBodyPresentation look)
    {
        if (ReferenceEquals(_look, look))
        {
            return;
        }

        _look = look;
        foreach (VoxelBody body in _falling.Select(piece => piece.Body).Concat(_lying.Select(piece => piece.Body)))
        {
            _engine.VoxelBodies.Show(new VoxelBodyShowRequest(look, body));
        }
    }

    /// <summary>The scene was cut: takes out of it whatever the cut left loose. True when something fell.</summary>
    /// <param name="apart">Whether what falls is pushed away from the cut, as a blow does and a fire does not.</param>
    public bool Cut(IReadOnlyList<VoxelAddress> cleared, bool apart = true)
    {
        _collisionMoved = true;
        long started = Stopwatch.GetTimestamp();
        Vector3 middle = Vector3.Zero;
        foreach (VoxelAddress at in cleared)
        {
            middle += new Vector3(at.X, at.Y, at.Z);
        }

        middle = ((middle / Math.Max(1, cleared.Count)) + new Vector3(0.5f)) / _resolution;
        VoxelLooseResult found = _engine.Voxel.FindLoose(new VoxelLooseRequest(_session, cleared.ToArray(), default, _ground, default, _above, default, 0));
        List<VoxelAddress[]> loose = [.. found.Pieces.ToArray().Select(piece => found.VoxelsOf(piece).ToArray())];
        VoxelAreaRenderer.Costs["break.search_ms"] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        VoxelAreaRenderer.Costs["break.search_worst_ms"] = Math.Max(VoxelAreaRenderer.Costs.GetValueOrDefault("break.search_worst_ms"), VoxelAreaRenderer.Costs["break.search_ms"]);
        if (loose.Count == 0)
        {
            return false;
        }

        started = Stopwatch.GetTimestamp();
        double dust = SmallestPiece * _resolution * _resolution * _resolution;
        List<VoxelEdit> gone = [];
        foreach (VoxelAddress[] piece in loose)
        {
            foreach (VoxelAddress at in piece)
            {
                _field[(int)at.X, (int)at.Y, (int)at.Z] = 0;
                Falls[((int)at.X, (int)at.Y, (int)at.Z)] = null;
            }

            if (piece.Length < dust)
            {
                gone.AddRange(piece.Select(at => new VoxelEdit(VoxelEditKind.Clear, at, 0)));
                continue;
            }

            Falling loosened = Loosen(piece, Swept);
            Vector3 away = MiddleOf(piece) - middle;
            away.Y = 0;
            if (apart && away.LengthSquared() > 1e-4f)
            {
                _engine.Dynamics.ApplyPointImpulse(new DynamicsPointImpulseRequest(loosened.Dynamics, middle, Vector3.Normalize(away) * MassOf(loosened.Body, piece.Length) * PushSpeed));
            }
        }

        if (gone.Count > 0)
        {
            VoxelDebrisHit hit = apart ? new VoxelDebrisHit(Vector3.Zero) : VoxelDebrisHit.Drops;
            _engine.Voxel.ApplyEdits(new VoxelEditTransaction(_session, gone.ToArray()) with
            {
                Debris = new VoxelDebris(MostDebris),
                DebrisMatters = Matters.Table.Debris,
                DebrisHits = Enumerable.Repeat(hit, gone.Count).ToArray(),
            });
        }

        Changed(loose.SelectMany(piece => piece));
        VoxelAreaRenderer.Costs["break.pieces"] = VoxelAreaRenderer.Costs.GetValueOrDefault("break.pieces") + loose.Count;
        VoxelAreaRenderer.Costs["break.detach_ms"] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        VoxelAreaRenderer.Costs["break.detach_worst_ms"] = Math.Max(VoxelAreaRenderer.Costs.GetValueOrDefault("break.detach_worst_ms"), VoxelAreaRenderer.Costs["break.detach_ms"]);
        return true;
    }

    /// <summary>Takes voxels out of the scene as a piece that falls.</summary>
    private Falling Loosen(VoxelAddress[] voxels, bool swept)
    {
        VoxelBody body = _engine.VoxelBodies.Take(_engine.VoxelBodies.Detach(new VoxelBodyDetachRequest(_session, voxels)).Body);
        DynamicsBody dynamics = _engine.VoxelBodies.Bind(Moving(body, swept));
        if (_look is not null)
        {
            _engine.VoxelBodies.Show(new VoxelBodyShowRequest(_look, body));
        }

        Falling piece = new(body, dynamics, 0);
        _falling.Add(piece);
        return piece;
    }

    /// <summary>
    /// Whether falling pieces are swept along their path within a step (<c>tales.voxel-sweep</c>). Off: a piece falls less
    /// than its own thickness in a step, and sweeping makes every step of a piece resting on a rough cut several times dearer.
    /// </summary>
    public static bool Swept { get; set; }

    private VoxelBodyBindRequest Moving(VoxelBody body, bool swept)
    {
        VoxelBodyBindRequest request = new(body, _world, VoxelDomain.DefaultDensity);
        return request with { Properties = request.Properties with { ContinuousCollision = swept }, Weights = Matters.Table.Weights };
    }

    private float MassOf(VoxelBody body, int voxels) => Weigh(body) * voxels / (_resolution * _resolution * (float)_resolution);

    /// <summary>Kilograms in a cubic metre of a piece, over all its voxels.</summary>
    private float Weigh(VoxelBody body)
    {
        double weight = 0;
        int solid = 0;
        foreach (VoxelBodyCellValue cell in _engine.VoxelBodies.ReadCells(body).Span)
        {
            if (cell.MaterialSlot != 0)
            {
                weight += Matters.DensityOf(cell.MaterialSlot);
                solid++;
            }
        }

        return (float)(weight / Math.Max(1, solid));
    }

    /// <summary>Whether water bears a piece up where it is.</summary>
    private bool Floats(VoxelBody body)
    {
        if (Water is null)
        {
            return false;
        }

        VoxelBodyReadout read = _engine.VoxelBodies.Read(body);
        Vector3 size = new Vector3(read.Size.X, read.Size.Y, read.Size.Z) * (float)read.CellSize;
        Vector3 low = Vector3.Transform(size / 2, read.Transform.Rotation) + read.Transform.Translation;
        low.Y -= MathF.Min(size.X, MathF.Min(size.Y, size.Z)) * FloatsAt;
        return _engine.PlaceWater.Sample(Water, low).Wet && Weigh(body) < WaterDensity;
    }

    /// <summary>Lifts a leaning piece that water has reached and can bear. Looks at one piece a call.</summary>
    private void Lift()
    {
        if (Water is null || _lying.Count == 0)
        {
            return;
        }

        _nextLying = (_nextLying + 1) % _lying.Count;
        if (Floats(_lying[_nextLying].Body))
        {
            Wake(_lying[_nextLying]);
        }
    }

    /// <summary>The slowest physics calls so far, each with what it had to do.</summary>
    public static List<(double Milliseconds, string What)> SlowSolves { get; } = [];

    private void NoteSolve(double milliseconds, uint steps)
    {
        const int Kept = 12;
        lock (VoxelAreaRenderer.CostsLock)
        {
            if (SlowSolves.Count == Kept && milliseconds <= SlowSolves[^1].Milliseconds)
            {
                return;
            }

            string bodies = string.Join(" ", _falling.Select(piece =>
                $"{_engine.VoxelBodies.Read(piece.Body).State.SolidCount}@{piece.Velocity.Length():F2}/{piece.Age:F2}s"));
            SlowSolves.Add((milliseconds, $"steps={steps} since_bind={_stepsSinceBind} cells@speed/age: {bodies}"));
            SlowSolves.Sort((a, b) => b.Milliseconds.CompareTo(a.Milliseconds));
            if (SlowSolves.Count > Kept)
            {
                SlowSolves.RemoveAt(Kept);
            }
        }
    }

    /// <summary>Wakes and applies a directional impulse to overlapping falling and resting rubble within <paramref name="radius"/> of <paramref name="engineAt"/>.</summary>
    public int Push(Vector3 engineAt, float radius, Vector3 engineImpulse)
    {
        if (radius <= 0 || engineImpulse.LengthSquared() < 1e-8f)
        {
            return 0;
        }

        Wake(engineAt, radius);
        if (_falling.Count == 0)
        {
            return 0;
        }

        int pushed = 0;
        foreach (Falling piece in _falling)
        {
            VoxelBodyReadout read = _engine.VoxelBodies.Read(piece.Body);
            if (!read.State.Present)
            {
                continue;
            }

            DynamicsReadout dyn = _engine.Dynamics.Read(new DynamicsReadRequest(piece.Dynamics));
            Vector3 size = new Vector3(read.Size.X, read.Size.Y, read.Size.Z) * (float)read.CellSize;
            Vector3 center = dyn.Transform.Translation + Vector3.Transform(size * 0.5f, dyn.Transform.Rotation);
            float bodyRadius = size.Length() * 0.5f;
            float dist = Vector3.Distance(engineAt, center);
            if (dist > radius + bodyRadius)
            {
                continue;
            }

            float falloff = radius > 1e-4f ? Math.Clamp(1f - (Math.Max(0f, dist - bodyRadius) / radius), 0.25f, 1f) : 1f;
            Vector3 scaled = engineImpulse * falloff;
            Vector3 lever = engineAt - center;
            float leverLen = lever.Length();
            if (leverLen > bodyRadius && leverLen > 1e-4f)
            {
                lever *= bodyRadius / leverLen;
            }

            Vector3 torque = Vector3.Cross(lever, scaled) * 0.35f;
            _pendingActions.Add(new DynamicsAction(piece.Dynamics, Vector3.Zero, Vector3.Zero, scaled, torque, Wake: true));
            pushed++;
        }

        return pushed;
    }

    /// <summary>Moves what is falling (and any external bodies sharing <see cref="World"/>). True when a piece came to rest and is voxels of the scene again.</summary>
    public bool Step(float seconds, bool hasExternalBodies = false, IReadOnlyList<DynamicsAction>? extraActions = null)
    {
        if (extraActions is { Count: > 0 })
        {
            _pendingActions.AddRange(extraActions);
        }

        Lift();
        if (_falling.Count == 0 && !hasExternalBodies && _pendingActions.Count == 0)
        {
            _owed = 0;
            return false;
        }

        _owed += Math.Min(seconds, MostSecondsAtOnce);
        uint steps = (uint)(_owed / StepSeconds);
        if (steps == 0)
        {
            return false;
        }

        long started = Stopwatch.GetTimestamp();
        _owed -= steps * StepSeconds;
        if (_collisionMoved)
        {
            Timed("fall.bind", () =>
            {
                _engine.Dynamics.BindWorldCollision(new DynamicsWorldCollisionBindingRequest(_world, _session));
                return 0;
            });
            CollisionBindCount++;
            _collisionMoved = false;
            _stepsSinceBind = 0;
        }

        if (!ReferenceEquals(Water, _boundWater))
        {
            _boundWater = Water;
            _engine.Dynamics.SetWater(Water is not null
                ? new DynamicsWaterRequest(_world, Water)
                : new DynamicsWaterRequest(_world, ReadOnlyMemory<DynamicsWaterPlane>.Empty));
        }

        ReadOnlyMemory<DynamicsAction> actions = _pendingActions.Count > 0 ? _pendingActions.ToArray() : ReadOnlyMemory<DynamicsAction>.Empty;
        _pendingActions.Clear();
        Timed("fall.solve", () => _engine.Dynamics.Step(new DynamicsStepRequest(_world, StepSeconds, steps, actions)));
        NoteSolve(VoxelAreaRenderer.Costs["fall.solve_ms"], steps);
        _stepsSinceBind += steps;
        if (_falling.Count == 0)
        {
            return false;
        }
        float passed = steps * StepSeconds;
        bool settled = false;
        foreach (Falling piece in _falling.ToArray())
        {
            DynamicsReadout now = _engine.Dynamics.Read(new DynamicsReadRequest(piece.Dynamics));
            Vector3 blow = now.LinearVelocity - piece.Velocity - new Vector3(0, Gravity * passed, 0);
            piece.Velocity = now.LinearVelocity;
            piece.Age += passed;
            bool still = now.Sleeping || (now.LinearVelocity.Length() < StillSpeed && now.AngularVelocity.Length() < StillTurn);
            piece.Still = still ? piece.Still + passed : 0;
            if (blow.Length() > HardLanding && piece.Breaks < MostBreaks && Timed("fall.break", () => BreakUp(piece)))
            {
                continue;
            }

            if ((now.Sleeping || piece.Still > StillSeconds || piece.Age > LongestFall) && !Floats(piece.Body))
            {
                Timed("fall.settle", () =>
                {
                    Settle(piece, now.Transform);
                    return 0;
                });
                settled = true;
            }
        }

        VoxelAreaRenderer.Costs["fall.step_ms"] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        VoxelAreaRenderer.Costs["fall.step_worst_ms"] = Math.Max(VoxelAreaRenderer.Costs.GetValueOrDefault("fall.step_worst_ms"), VoxelAreaRenderer.Costs["fall.step_ms"]);
        return settled;
    }

    public void Dispose()
    {
        foreach (Falling piece in _falling)
        {
            piece.Dynamics.Dispose();
            piece.Body.Dispose();
        }

        _falling.Clear();
        foreach (Lying piece in _lying)
        {
            piece.Body.Dispose();
        }

        _lying.Clear();
        _world.Dispose();
    }

    /// <summary>Cracks a large piece across where it struck, one rough plane a blow.</summary>
    private bool BreakUp(Falling piece)
    {
        VoxelBodyReadout read = _engine.VoxelBodies.Read(piece.Body);
        double volume = read.State.SolidCount / Math.Pow(_resolution, 3);
        if (!read.State.Present || volume < BreaksOver)
        {
            return false;
        }

        Vector3 size = new Vector3(read.Size.X, read.Size.Y, read.Size.Z) * (float)read.CellSize;
        float half = (float)read.CellSize * 0.75f;
        int longest = size.X >= size.Y && size.X >= size.Z ? 0 : size.Y >= size.Z ? 1 : 2;
        List<VoxelBodyBrush> cracks = [];
        int count = volume > BreaksOver * 6 ? 2 : 1;
        for (int i = 0; i < count; i++)
        {
            float along = (i + 0.5f + (((float)_random.NextDouble() - 0.5f) * 0.6f)) / count;
            Vector3 at = size * 0.5f;
            at[longest] = size[longest] * along;
            Vector3 across = longest == 0 ? Vector3.UnitX : longest == 1 ? Vector3.UnitY : Vector3.UnitZ;
            Vector3 lean = new(((float)_random.NextDouble() - 0.5f) * 0.9f, ((float)_random.NextDouble() - 0.5f) * 0.9f, ((float)_random.NextDouble() - 0.5f) * 0.9f);
            cracks.Add(VoxelBodyBrush.Box(at, new Vector3(size.Length(), half, size.Length()), Between(Vector3.UnitY, Vector3.Normalize(across + lean))).InBody());
        }

        VoxelBodyEditResult result = _engine.VoxelBodies.Edit(new VoxelBodyEditRequest(piece.Body, cracks.ToArray()) with
        {
            RubbleBelow = Dust,
            Debris = new VoxelDebris(MostDebris),
            DebrisMatters = Matters.Table.Debris,
            DebrisHits = Enumerable.Repeat(VoxelDebrisHit.Drops, cracks.Count).ToArray(),
        });
        Divide(piece, result, piece.Breaks + 1);
        return true;
    }

    /// <summary>Goes on with what a cut left of a falling piece.</summary>
    private void Divide(Falling piece, VoxelBodyEditResult result, int breaks)
    {
        _falling.Remove(piece);
        if (result.After.Present)
        {
            _falling.Add(new Falling(piece.Body, piece.Dynamics, breaks) { Velocity = piece.Velocity });
        }
        else
        {
            piece.Dynamics.Dispose();
            piece.Body.Dispose();
        }

        foreach (VoxelBodyPiece part in result.Pieces.Span)
        {
            VoxelBody body = _engine.VoxelBodies.Take(part.Body);
            DynamicsBody dynamics = _engine.VoxelBodies.TakeDynamicsBody(part.Body);
            _falling.Add(new Falling(body, dynamics, breaks) { Velocity = piece.Velocity });
        }
    }

    /// <summary>Puts a leaning piece back among the falling, where it lies.</summary>
    private void Wake(Lying piece)
    {
        _lying.Remove(piece);
        _collision.ApplyCollisionResidency(new SpatialCollisionResidency([], [], [], [piece.Part]));
        _collisionMoved = true;
        CollisionChanged?.Invoke();
        DynamicsBody dynamics = _engine.VoxelBodies.Bind(Moving(piece.Body, Swept));
        _falling.Add(new Falling(piece.Body, dynamics, piece.Breaks));
    }

    /// <summary>Leaves a piece as it lies and puts its shape into the scene's collision, box by box.</summary>
    private void Lie(VoxelBody body, int breaks)
    {
        VoxelBodyReadout read = _engine.VoxelBodies.Read(body);
        (int sx, int sy, int sz) = ((int)read.Size.X, (int)read.Size.Y, (int)read.Size.Z);
        ReadOnlySpan<VoxelBodyCellValue> cells = _engine.VoxelBodies.ReadCells(body).Span;
        bool[] left = new bool[cells.Length];
        for (int i = 0; i < left.Length; i++)
        {
            left[i] = cells[i].MaterialSlot != 0;
        }

        List<SpatialVec3> vertices = [];
        List<SpatialTriangle> triangles = [];
        Vector3 min = new(float.MaxValue);
        Vector3 max = new(float.MinValue);
        int At(int x, int y, int z) => x + (sx * (y + (sy * z)));
        for (int z = 0; z < sz; z++)
        {
            for (int y = 0; y < sy; y++)
            {
                for (int x = 0; x < sx; x++)
                {
                    if (!left[At(x, y, z)])
                    {
                        continue;
                    }

                    int x1 = x + 1;
                    while (x1 < sx && left[At(x1, y, z)])
                    {
                        x1++;
                    }

                    int y1 = y + 1;
                    while (y1 < sy && Row(x, x1, y1, z))
                    {
                        y1++;
                    }

                    int z1 = z + 1;
                    while (z1 < sz && Enumerable.Range(y, y1 - y).All(row => Row(x, x1, row, z1)))
                    {
                        z1++;
                    }

                    for (int cz = z; cz < z1; cz++)
                    {
                        for (int cy = y; cy < y1; cy++)
                        {
                            left.AsSpan(At(x, cy, cz), x1 - x).Clear();
                        }
                    }

                    Box(new Vector3(x, y, z), new Vector3(x1, y1, z1));
                }
            }
        }

        bool Row(int from, int to, int y, int z) => !left.AsSpan(At(from, y, z), to - from).Contains(false);

        void Box(Vector3 low, Vector3 high)
        {
            uint first = (uint)vertices.Count;
            for (int corner = 0; corner < 8; corner++)
            {
                Vector3 local = new Vector3((corner & 1) == 0 ? low.X : high.X, (corner & 2) == 0 ? low.Y : high.Y, (corner & 4) == 0 ? low.Z : high.Z) * (float)read.CellSize;
                Vector3 at = Vector3.Transform(local, read.Transform.Rotation) + read.Transform.Translation;
                min = Vector3.Min(min, at);
                max = Vector3.Max(max, at);
                vertices.Add(new SpatialVec3(at.X, at.Y, at.Z));
            }

            foreach ((uint a, uint b, uint c, uint d) in Sides)
            {
                triangles.Add(new SpatialTriangle(first + a, first + b, first + c));
                triangles.Add(new SpatialTriangle(first + a, first + c, first + d));
            }
        }

        ulong part = _nextPart++;
        _collision.ApplyCollisionResidency(new SpatialCollisionResidency(
            vertices,
            triangles,
            [new SpatialCollisionPart(0, (uint)vertices.Count, 0, (uint)triangles.Count, null, part)],
            []));
        VoxelAreaRenderer.Costs["lying.triangles"] = triangles.Count;
        _lying.Add(new Lying(body, part, min, max, breaks));
        _collisionMoved = true;
        CollisionChanged?.Invoke();
    }

    /// <summary>A box's sides by its corners (bit 0 east, bit 1 up, bit 2 south), wound to face outwards.</summary>
    private static readonly (uint A, uint B, uint C, uint D)[] Sides =
    [
        (0, 4, 6, 2), (1, 3, 7, 5), (0, 1, 5, 4), (2, 6, 7, 3), (0, 2, 3, 1), (4, 5, 7, 6),
    ];

    /// <summary>Whether each of the body's axes lies along one of the scene's.</summary>
    private static bool LiesSquare(Quaternion rotation)
    {
        foreach (Vector3 axis in new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ })
        {
            Vector3 along = Vector3.Abs(Vector3.Transform(axis, rotation));
            float most = MathF.Max(along.X, MathF.Max(along.Y, along.Z));
            if (most * most < 1 - (Square * Square))
            {
                return false;
            }
        }

        return true;
    }

    private void Settle(Falling piece, Transform lies)
    {
        _falling.Remove(piece);
        VoxelBodyBrush[] around = Standing().Select(feet => VoxelBodyBrush.Box(feet + new Vector3(0, 1f, 0), new Vector3(0.42f, 1f, 0.42f), Quaternion.Identity)).ToArray();
        if (around.Length > 0)
        {
            _engine.VoxelBodies.Edit(new VoxelBodyEditRequest(piece.Body, around) with { Split = false });
        }

        if (_engine.VoxelBodies.Read(piece.Body).State.Present && !LiesSquare(lies.Rotation))
        {
            piece.Dynamics.Dispose();
            Lie(piece.Body, piece.Breaks);
            return;
        }

        if (_engine.VoxelBodies.Read(piece.Body).State.Present)
        {
            VoxelBodySettleResult back = _engine.VoxelBodies.Settle(new VoxelBodySettleRequest(piece.Body, _session, DropBlocked: true));
            foreach (VoxelBodySceneCell cell in back.Placed.Span)
            {
                (int x, int y, int z) = ((int)cell.Address.X, (int)cell.Address.Y, (int)cell.Address.Z);
                _field[x, y, z] = cell.Value.MaterialSlot;
                Falls[(x, y, z)] = NameOf(cell.Value.MaterialSlot);
            }

            Changed(back.Placed.ToArray().Select(cell => cell.Address));
        }

        piece.Dynamics.Dispose();
        piece.Body.Dispose();
        _collisionMoved = true;
        CollisionChanged?.Invoke();
    }

    private Vector3 MiddleOf(VoxelAddress[] piece)
    {
        Vector3 sum = Vector3.Zero;
        foreach (VoxelAddress at in piece)
        {
            sum += new Vector3(at.X, at.Y, at.Z);
        }

        return ((sum / piece.Length) + new Vector3(0.5f)) / _resolution;
    }

    private static Quaternion Between(Vector3 from, Vector3 to)
    {
        Vector3 axis = Vector3.Cross(from, to);
        float dot = Vector3.Dot(from, to);
        return dot < -0.9999f ? Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI) : Quaternion.Normalize(new Quaternion(axis, 1 + dot));
    }

    /// <summary>
    /// The voxels each map cell's height stands for, neighbouring cells of one height as one box: the search for what a
    /// cut left loose looks at every box in each chunk it comes to.
    /// </summary>
    private VoxelBodySceneRegion[] Regions(int[,] heights, Func<int, (int From, int To)> reach)
    {
        (int width, int depth) = (heights.GetLength(0), heights.GetLength(1));
        bool[,] taken = new bool[width, depth];
        List<VoxelBodySceneRegion> regions = [];
        for (int z = 0; z < depth; z++)
        {
            for (int x = 0; x < width; x++)
            {
                int height = heights[x, z];
                (int from, int to) = reach(height);
                if (taken[x, z] || from >= to)
                {
                    continue;
                }

                int x1 = x + 1;
                while (x1 < width && Free(x1, z))
                {
                    x1++;
                }

                int z1 = z + 1;
                while (z1 < depth && Enumerable.Range(x, x1 - x).All(at => Free(at, z1)))
                {
                    z1++;
                }

                for (int tz = z; tz < z1; tz++)
                {
                    for (int tx = x; tx < x1; tx++)
                    {
                        taken[tx, tz] = true;
                    }
                }

                regions.Add(new VoxelBodySceneRegion(
                    new VoxelAddress(x * _resolution, from, z * _resolution),
                    new VoxelAddress(x1 * _resolution, to, z1 * _resolution)));

                bool Free(int cx, int cz) => !taken[cx, cz] && heights[cx, cz] == height;
            }
        }

        return [.. regions];
    }
}
