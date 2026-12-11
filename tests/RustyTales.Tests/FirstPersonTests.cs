using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Presentation;

namespace RustyTales.Tests;

/// <summary>The first-person view's geometry and its Engine calls.</summary>
public sealed class FirstPersonTests
{
    private static readonly Dictionary<string, UvRect> Frames = new()
    {
        ["wall"] = new UvRect(0, 0, 0.25f, 1),
        ["door"] = new UvRect(0.25f, 0, 0.5f, 1),
    };

    [Fact]
    public void EveryWallFacesIntoItsCellAndOpenEdgesHaveNone()
    {
        // Two cells side by side with a door between them; the outside is wall.
        AreaMap map = AreaMap.Parse(["+--+--+", "|  D  |", "+--+--+"], [])!;

        AreaGeometry geometry = AreaMesh.Build(map, Frames);

        // Per cell: three walls and a door face (8 wall quads), plus floor and ceiling.
        List<(Vector3 Normal, Vector3 Centre, float U)> walls = Quads(geometry).Where(quad => quad.Normal.Y == 0).ToList();
        Assert.Equal(8, walls.Count);
        foreach ((Vector3 normal, Vector3 centre, _) in walls)
        {
            // Stepping along the normal from the face lands inside the map, in the cell it belongs to.
            Vector3 inside = centre + (normal * 0.25f);
            Assert.InRange(inside.X, 0, 2);
            Assert.InRange(inside.Z, 0, 1);
        }

        Assert.Equal(2, walls.Count(quad => quad.U >= 0.25f));
        Assert.Equal([(AreaMesh.TexturedSlot, 0u, 48u), (AreaMesh.PlainSlot, 48u, 24u)], geometry.Groups);
    }

    [Fact]
    public void TrianglesAreWoundTowardTheirNormals()
    {
        AreaMap map = AreaMap.Parse(["+--+", "|  |", "+--+"], [])!;
        AreaGeometry geometry = AreaMesh.Build(map, new Dictionary<string, UvRect>(Frames) { ["floor"] = new(0.5f, 0, 0.75f, 1), ["ceiling"] = new(0.75f, 0, 1, 1) });

        Assert.Equal(AreaMesh.TexturedSlot, Assert.Single(geometry.Groups).Slot);
        AssertWoundTowardNormals(geometry);
    }

    [Fact]
    public void StandaloneEdgeWallHasThicknessAndSolidEndCapsFromEveryAngle()
    {
        // A 2x3 room with one isolated interior vertical wall between (0, 1) and (1, 1).
        AreaMap map = AreaMap.Parse(
        [
            "+--+--+",
            "|     |",
            "+  +  +",
            "|  |  |",
            "+  +  +",
            "|     |",
            "+--+--+",
        ], [])!;

        AreaGeometry geometry = AreaMesh.Build(map, Frames);
        AssertWoundTowardNormals(geometry);

        float h = AreaMesh.WallHalfThickness;
        List<(Vector3 Normal, Vector3 Centre, float U)> interior = Quads(geometry)
            .Where(quad => quad.Normal.Y == 0
                && quad.Centre.X > h + 0.01f && quad.Centre.X < 2 - h - 0.01f
                && quad.Centre.Z > h + 0.01f && quad.Centre.Z < 3 - h - 0.01f)
            .ToList();

        // Main west/east slab faces (2) plus 4 half-posts on north end and 4 half-posts on south end = 10 interior quads.
        Assert.Equal(10, interior.Count);

        // The two main side faces sit 2*h apart on opposite sides of x = 1.
        Assert.Contains(interior, q => q.Normal == -Vector3.UnitX && MathF.Abs(q.Centre.X - (1 - h)) < 1e-4f && MathF.Abs(q.Centre.Z - 1.5f) < 1e-4f);
        Assert.Contains(interior, q => q.Normal == Vector3.UnitX && MathF.Abs(q.Centre.X - (1 + h)) < 1e-4f && MathF.Abs(q.Centre.Z - 1.5f) < 1e-4f);

        // North end-cap (z = 1 - h, normal -Z) spans both halves [1-h, 1] and [1, 1+h].
        List<(Vector3 Normal, Vector3 Centre, float U)> northCap = interior
            .Where(q => q.Normal == -Vector3.UnitZ && MathF.Abs(q.Centre.Z - (1 - h)) < 1e-4f)
            .ToList();
        Assert.Equal(2, northCap.Count);

        // South end-cap (z = 2 + h, normal +Z) spans both halves [1-h, 1] and [1, 1+h].
        List<(Vector3 Normal, Vector3 Centre, float U)> southCap = interior
            .Where(q => q.Normal == Vector3.UnitZ && MathF.Abs(q.Centre.Z - (2 + h)) < 1e-4f)
            .ToList();
        Assert.Equal(2, southCap.Count);
    }

    [Fact]
    public void OuterCornerAndOpenDoorwayHaveFlushThickenedJambs()
    {
        // A 3x2 map with an interior L-corner at vertex (1, 1) and an open doorway gap between (1, 1) and (2, 1).
        AreaMap map = AreaMap.Parse(
        [
            "+--+--+--+",
            "|        |",
            "+  +--+  +",
            "|  |     |",
            "+--+--+--+",
        ], [])!;

        AreaGeometry geometry = AreaMesh.Build(map, Frames);
        AssertWoundTowardNormals(geometry);

        float h = AreaMesh.WallHalfThickness;
        List<(Vector3 Normal, Vector3 Centre, float U)> walls = Quads(geometry).Where(quad => quad.Normal.Y == 0).ToList();

        // Outer corner at (1, 1) seen from cell (0, 0) emits both a north-facing and west-facing quarter-post face.
        Assert.Contains(walls, q => q.Normal == -Vector3.UnitZ && MathF.Abs(q.Centre.Z - (1 - h)) < 1e-4f && MathF.Abs(q.Centre.X - (1 - (h / 2))) < 1e-4f);
        Assert.Contains(walls, q => q.Normal == -Vector3.UnitX && MathF.Abs(q.Centre.X - (1 - h)) < 1e-4f && MathF.Abs(q.Centre.Z - (1 - (h / 2))) < 1e-4f);

        // Doorway jamb at (2, 1) has an east-facing end-cap spanning z in [1 - h, 1 + h] across cells (2, 0) and (2, 1).
        List<(Vector3 Normal, Vector3 Centre, float U)> jamb = walls
            .Where(q => q.Normal == Vector3.UnitX && MathF.Abs(q.Centre.X - (2 + h)) < 1e-4f && q.Centre.Z > 1 - h && q.Centre.Z < 1 + h)
            .ToList();
        Assert.Equal(2, jamb.Count);
    }

    private static void AssertWoundTowardNormals(AreaGeometry geometry)
    {
        for (int i = 0; i < geometry.Indices.Length; i += 3)
        {
            Vector3 a = geometry.Positions[geometry.Indices[i]];
            Vector3 b = geometry.Positions[geometry.Indices[i + 1]];
            Vector3 c = geometry.Positions[geometry.Indices[i + 2]];
            Assert.True(Vector3.Dot(Vector3.Cross(b - a, c - a), geometry.Normals[geometry.Indices[i]]) > 0, $"triangle {i / 3}");
        }
    }

    [Fact]
    public void TheViewBuildsThroughTheEngine()
    {
        using TempModules scratch = new();
        List<string> containers = new[] { "classic", "placeholder-art", "sample-crypt" }
            .Select(id => EngineContentTests.Pack(Path.Combine(Rules.RepositoryRoot, "modules", id), scratch))
            .ToList();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            GameCommands.Run(session, engine, JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = session.Campaigns[0].Bundle, seed = "3" })).RootElement);
            for (int attempt = 0; attempt < 50 && session.Party.Count == 0; attempt++)
            {
                session.Roll(engine, "Ada", "classic:human", "classic:fighter");
            }

            session.Begin(engine);
            using SceneView view = new(engine, library);

            // The start cell, then the cell with a backdrop, then the second area.
            view.Show(session);
            session.Execute(engine, "forward");
            session.Execute(engine, "forward");
            view.Show(session);
            session.Quit();
            view.Show(session);
        });
    }

    /// <summary>Each quad's normal, centre and smallest U.</summary>
    private static IEnumerable<(Vector3 Normal, Vector3 Centre, float U)> Quads(AreaGeometry geometry)
    {
        for (int start = 0; start < geometry.Positions.Length; start += 4)
        {
            Vector3 centre = (geometry.Positions[start] + geometry.Positions[start + 1] + geometry.Positions[start + 2] + geometry.Positions[start + 3]) / 4;
            yield return (geometry.Normals[start], centre, geometry.Uvs.Skip(start).Take(4).Min(uv => uv.X));
        }
    }

    [Fact]
    public void TheCombatCameraFramesTheFieldToTheViewsShape()
    {
        CameraPose narrow = CombatScene.PoseFor(15, 9, 1.0);
        CameraPose wide = CombatScene.PoseFor(15, 9, 2.4);
        double narrowHeight = CombatScene.OrthographicHeightFor(15, 9, 1.0);
        double wideHeight = CombatScene.OrthographicHeightFor(15, 9, 2.4);

        // Straight on, centred, looking steeply down in orthographic 3/4 view; a wide view needs a smaller vertical span than a square one.
        Assert.Equal(7.5f, wide.Position.X, 3);
        Assert.Equal(-CombatScene.TacticalPitch, wide.PitchDegrees, 3);
        Assert.True(wideHeight < narrowHeight);

        // The room fills the orthographic frame cleanly: every floor corner is inside it, and the limiting axis reaches the fill margin.
        foreach ((CameraPose pose, double orthoHeight, double aspect) in new[] { (narrow, narrowHeight, 1.0), (wide, wideHeight, 2.4) })
        {
            double reach = OrthographicReach(pose, orthoHeight, 15, 9, aspect);
            Assert.InRange(reach, 0.85, 0.96);
        }
    }

    [Fact]
    public void FallbackCombatFloorGrowsForACampaignSizedParty()
    {
        // Sides of twelve allies and three foes.
        List<int> sides = [.. Enumerable.Repeat(0, 12), .. Enumerable.Repeat(1, 3)];

        Assert.Equal((10, 6), CombatScene.FallbackSize(sides));
        Assert.Equal((CombatScene.Width, CombatScene.Depth), CombatScene.FallbackSize([0, 1]));
    }

    /// <summary>How far toward the orthographic frame's edge the room's furthest corner appears, from 0 at the centre to 1 at the edge.</summary>
    private static double OrthographicReach(CameraPose pose, double orthoHeight, int width, int depth, double aspect)
    {
        double pitch = CombatScene.TacticalPitch * Math.PI / 180;
        Vector3 up = new(0, (float)Math.Cos(pitch), (float)-Math.Sin(pitch));
        double halfH = orthoHeight / 2.0;
        double halfW = halfH * aspect;
        double reach = 0;
        foreach (float x in new[] { -0.35f, width + 0.35f })
        {
            foreach ((float y, float z) in new[] { (0f, (float)depth), (1f, -0.35f) })
            {
                Vector3 seen = new Vector3(x, y, z) - pose.Position;
                reach = Math.Max(reach, Math.Max(Math.Abs(seen.X) / halfW, Math.Abs(Vector3.Dot(seen, up)) / halfH));
            }
        }

        return reach;
    }
}
