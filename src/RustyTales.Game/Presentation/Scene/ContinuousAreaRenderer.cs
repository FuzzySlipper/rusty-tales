using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Domains;
using RustyTales.Sdk;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Draws a continuous 3D area's inline <c>continuous.geometry</c> (floor plane, solid boxes,
/// and sloped ramps) so continuous 3D fixtures and prototypes render cleanly in <c>rusty dev</c>.
/// </summary>
public sealed class ContinuousAreaRenderer : IAreaRenderer
{
    private static readonly Transform Placed = new(Vector3.Zero, Quaternion.Identity, Vector3.One);

    private readonly IEngineContext _engine;
    private readonly ulong _meshObject;
    private readonly Material _plain;
    private readonly List<IDisposable> _retired = [];
    private string? _key;
    private MeshResource? _mesh;
    private Appearance? _appearance;

    public ContinuousAreaRenderer(SceneServices services)
    {
        _engine = services.Engine;
        _meshObject = services.Ids.Objects.Take();
        _plain = AreaMaterials.Plain(_engine.Graphics);
    }

    public string Kind => ContinuousWorldDomain.Kind;

    public AreaLayout Show(AreaScene scene, SceneFacts facts)
    {
        GameAreaContext ctx = scene.Game();
        ContinuousAreaConfig config = ContinuousAreaConfig.Read(ctx.Area);
        string key = AreaBuildKey.AreaIdentity(ctx.Set, ctx.Runner, ctx.Area);
        if (key != _key)
        {
            Leave();
            _key = key;
            SpatialCollisionMesh collision = config.BuildCollisionMesh(ctx.Area, ctx.Rules, ctx.Runner);
            if (collision.Vertices.Count > 0 && collision.Triangles.Count > 0)
            {
                AreaGeometry geo = BuildPreviewGeometry(collision);
                _mesh = AreaMaterials.Mesh(_engine.Graphics, geo, _ => _plain);
                _appearance = _engine.Graphics.CreateMeshAppearance(_mesh);
            }
        }

        if (_appearance is not null)
        {
            facts.Appearances.Add(new AppearanceFact(_meshObject, false, 0, Placed, _appearance, true, RenderLayer.Scene));
        }

        int width = Math.Max(1, (int)Math.Ceiling(config.BoundsMax.X - config.BoundsMin.X));
        int height = Math.Max(1, (int)Math.Ceiling(config.BoundsMax.Y - config.BoundsMin.Y));
        return new AreaLayout(1f, (float)config.EyeHeight, width, height, null, SmoothGround: true);
    }

    public bool Tick(PlaybackFrames frames) => false;

    public void Leave()
    {
        if (_appearance is not null)
        {
            _retired.Add(_appearance);
            _retired.Add(_mesh!);
        }

        _appearance = null;
        _mesh = null;
        _key = null;
    }

    public void ReleaseRetired() => AreaMaterials.Release(_retired);

    public void Dispose()
    {
        Leave();
        ReleaseRetired();
        _plain.Dispose();
    }

    private static AreaGeometry BuildPreviewGeometry(SpatialCollisionMesh mesh)
    {
        List<Vector3> positions = new(mesh.Triangles.Count * 3);
        List<Vector3> normals = new(mesh.Triangles.Count * 3);
        List<Vector2> uvs = new(mesh.Triangles.Count * 3);
        List<uint> indices = new(mesh.Triangles.Count * 3);

        for (int i = 0; i < mesh.Triangles.Count; i++)
        {
            SpatialTriangle t = mesh.Triangles[i];
            SpatialVec3 va = mesh.Vertices[(int)t.A];
            SpatialVec3 vb = mesh.Vertices[(int)t.B];
            SpatialVec3 vc = mesh.Vertices[(int)t.C];
            Vector3 a = new((float)va.X, (float)va.Y, (float)va.Z);
            Vector3 b = new((float)vb.X, (float)vb.Y, (float)vb.Z);
            Vector3 c = new((float)vc.X, (float)vc.Y, (float)vc.Z);
            Vector3 cross = Vector3.Cross(b - a, c - a);
            Vector3 normal = cross.LengthSquared() > 1e-8f ? Vector3.Normalize(cross) : Vector3.UnitY;

            uint start = (uint)positions.Count;
            positions.Add(a);
            positions.Add(b);
            positions.Add(c);
            normals.Add(normal);
            normals.Add(normal);
            normals.Add(normal);
            uvs.Add(Vector2.Zero);
            uvs.Add(Vector2.UnitX);
            uvs.Add(Vector2.UnitY);
            indices.Add(start);
            indices.Add(start + 1);
            indices.Add(start + 2);
        }

        return new AreaGeometry(
            positions.ToArray(),
            normals.ToArray(),
            uvs.ToArray(),
            indices.ToArray(),
            [(AreaMesh.PlainSlot, 0u, (uint)indices.Count)]);
    }
}
