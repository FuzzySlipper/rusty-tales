using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Modular mesh-kit ("prefab tilemap") area renderer tests (#11643):
/// schema discovery, validation, pure-C# GLB decoding, edge-wall + 4bit_rotated
/// auto-tile placement, runtime material-grouped mesh combining, and live
/// EngineTestHost rendering with door-opening rebuilds.
/// </summary>
public sealed class MeshKitTests
{
    private static string Image(string name) =>
        Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "images", name);

    [Fact]
    public void SchemaDescribesMeshKitDomainTypeAndAreaRenderer()
    {
        using TempModules scratch = new();
        using StringWriter kitOut = new();
        Assert.Equal(0, TalesCli.Run(["schema", "mesh_kit"], kitOut, scratch.Root));
        string kitSchema = kitOut.ToString();
        Assert.Contains("4bit_rotated", kitSchema, StringComparison.Ordinal);
        Assert.Contains("materials", kitSchema, StringComparison.Ordinal);
        Assert.Contains("pieces", kitSchema, StringComparison.Ordinal);
        Assert.Contains("roles", kitSchema, StringComparison.Ordinal);
        Assert.Contains("tiles", kitSchema, StringComparison.Ordinal);

        using StringWriter renderersOut = new();
        Assert.Equal(0, TalesCli.Run(["schema", "renderers"], renderersOut, scratch.Root));
        Assert.Contains("mesh_kit", renderersOut.ToString(), StringComparison.Ordinal);

        using StringWriter domainsOut = new();
        Assert.Equal(0, TalesCli.Run(["schema", "domains"], domainsOut, scratch.Root));
        Assert.Contains("mesh_kit", domainsOut.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void GlbMeshDecodesNodeTransformsMultiMaterialPrimitivesAndComputesFallbackNormals()
    {
        // Build a 2-primitive GLB (stone + oak) with a translated child node and no explicit NORMAL attribute.
        byte[] glb = BuildMultiPrimitiveGlb(
            nodeTranslation: new Vector3(1f, 2f, 3f),
            includeNormals: false);

        GlbMesh? mesh = GlbMesh.Read(glb, out string? problem);
        Assert.Null(problem);
        Assert.NotNull(mesh);
        Assert.Equal(2, mesh!.Primitives.Count);

        GlbPrimitive stone = mesh.Primitives[0];
        Assert.Equal("stone", stone.Material.Name);
        Assert.Equal(4, stone.Positions.Length);
        Assert.Equal(6, stone.Indices.Length);
        // Node translation [1, 2, 3] baked into vertex 0 (authored at [-0.5, 0, -0.5]).
        Assert.Equal(new Vector3(0.5f, 2f, 2.5f), stone.Positions[0]);
        // Fallback normals computed cleanly (unit length, pointing +Y).
        Assert.True(stone.Normals[0].Y > 0.99f);

        GlbPrimitive oak = mesh.Primitives[1];
        Assert.Equal("oak", oak.Material.Name);
        Assert.Equal(new Vector4(0.6f, 0.4f, 0.2f, 1f), oak.Material.BaseColor);

        // Corrupt GLB fails cleanly.
        Assert.Null(GlbMesh.Read("NOT_A_GLB"u8, out string? badProblem));
        Assert.NotNull(badProblem);
    }

    [Fact]
    public void EdgeWallDungeonPlansSharedEdgesDoorsToArchesPostsCornersSkyAndPits()
    {
        using TempModules scratch = new();
        string camp = WriteEdgeWallKitCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(camp, []);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 11));
        runner.Begin(DeterministicRandom.Shared);
        Definition area = runner.State.Area;
        Definition kit = rules.Reference(area, "$.mesh_kit.kit");

        AreaMap playerMap = runner.Grid.PlayerMap(area);
        AreaMap authoredMap = runner.Grid.Map(area);
        AreaMeshKit meshKit = AreaMeshKit.Read(area, kit, playerMap.Width, playerMap.Height);

        Assert.Equal(3f, meshKit.CellSize);
        Assert.Equal(0.5f, meshKit.EyeHeightInCells);
        Assert.Equal(0.25, runner.Grid.GroundAt(area, 1, 0), 3);

        // Initial state: 2x1 room with closed door between (0,0) and (1,0), 6 outer walls, 6 vertices with posts.
        IReadOnlyList<MeshKitPlacement> closed = meshKit.Plan(playerMap, authoredMap, sky: false, pitCells: null, seed: 11);
        Assert.Equal(2, closed.Count(p => p.PieceId == "floor"));
        Assert.Equal(2, closed.Count(p => p.PieceId == "ceiling"));
        Assert.Equal(1, closed.Count(p => p.PieceId == "door"));
        Assert.Equal(0, closed.Count(p => p.PieceId == "arch"));
        Assert.Equal(6, closed.Count(p => p.PieceId == "wall")); // shared mode: each edge placed once!
        Assert.Equal(6, closed.Count(p => p.PieceId == "post"));

        // Opening the door swaps "door" -> "arch" while leaving walls intact.
        runner.State.OpenedDoors.Add(runner.State.EdgeKey(area, new AreaEdge(0, 0, Facing.East)));
        IReadOnlyList<MeshKitPlacement> opened = meshKit.Plan(runner.Grid.PlayerMap(area), authoredMap, sky: false, pitCells: null, seed: 11);
        Assert.Equal(0, opened.Count(p => p.PieceId == "door"));
        Assert.Equal(1, opened.Count(p => p.PieceId == "arch"));

        // Sky omits ceilings; pit omits floor on (0,0) (or places pit role when configured).
        IReadOnlyList<MeshKitPlacement> openSky = meshKit.Plan(
            runner.Grid.PlayerMap(area),
            authoredMap,
            sky: true,
            pitCells: new HashSet<(int, int)> { (0, 0) },
            seed: 11);
        Assert.Equal(0, openSky.Count(p => p.PieceId == "ceiling"));
        Assert.Equal(1, openSky.Count(p => p.PieceId == "floor"));
    }

    [Fact]
    public void FourBitRotatedAutoTilingResolvesAllSixCanonicalShapesAndRotations()
    {
        using TempModules scratch = new();
        // 5x5 grid with out_of_bounds: "empty" containing:
        // - isolated '#' at (0,0)
        // - cross '#' at (2,2) with 4 end-caps at (2,1) S=180, (3,2) W=270, (2,3) N=0, (1,2) E=90
        // - straight + corners along bottom-right
        string camp = WriteLayerAutoTileCampaign(scratch, new[]
        {
            "# . . . .",
            ". . # . .",
            ". # # # .",
            ". . # . #",
            "# # # . #",
        }.Select(r => r.Replace(" ", "", StringComparison.Ordinal)).ToArray());

        ModuleSet set = ModuleLoader.Load(camp, []);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics));

        RuleSet rules = set.Rules!;
        Definition area = rules.OfType(DefinitionTypes.Area).Single();
        Definition kit = rules.Reference(area, "$.mesh_kit.kit");
        AreaMeshKit meshKit = AreaMeshKit.Read(area, kit, 5, 5);
        IReadOnlyList<MeshKitPlacement> placed = meshKit.Plan(playerMap: null, authoredMap: null, sky: true, pitCells: null, seed: 3);

        MeshKitPlacement At(int x, int y) => placed.Single(p => MathF.Abs(p.Position.X - (x + 0.5f)) < 0.01f && MathF.Abs(p.Position.Z - (y + 0.5f)) < 0.01f);

        // (0,0): isolated (mask 0) -> 0°
        Assert.Equal(("isolated", 0f), (At(0, 0).PieceId, At(0, 0).YawDegrees));
        // (2,2): cross (mask 15) -> 0°
        Assert.Equal(("cross", 0f), (At(2, 2).PieceId, At(2, 2).YawDegrees));
        // (2,1): only South neighbor (mask 4) -> end @ 180°
        Assert.Equal(("end", 180f), (At(2, 1).PieceId, At(2, 1).YawDegrees));
        // (3,2): only West neighbor (mask 8) -> end @ 270°
        Assert.Equal(("end", 270f), (At(3, 2).PieceId, At(3, 2).YawDegrees));
        // (1,2): only East neighbor (mask 2) -> end @ 90°
        Assert.Equal(("end", 90f), (At(1, 2).PieceId, At(1, 2).YawDegrees));
        // (2,3): North+South neighbors (mask 5) -> straight @ 0°
        Assert.Equal(("straight", 0f), (At(2, 3).PieceId, At(2, 3).YawDegrees));
        // (1,4): East+West neighbors (mask 10) -> straight @ 90°
        Assert.Equal(("straight", 90f), (At(1, 4).PieceId, At(1, 4).YawDegrees));
        // (2,4): North+West neighbors (mask 9) -> corner @ 270°
        Assert.Equal(("corner", 270f), (At(2, 4).PieceId, At(2, 4).YawDegrees));
        // (4,4): North neighbor only (mask 1) -> end @ 0°
        Assert.Equal(("end", 0f), (At(4, 4).PieceId, At(4, 4).YawDegrees));
    }

    [Fact]
    public void MeshKitGeometryCombinesManyPiecesIntoOneGroupPerMaterial()
    {
        using TempModules scratch = new();
        string camp = WriteEdgeWallKitCampaign(scratch);
        ModuleSet set = ModuleLoader.Load(camp, []);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics));

        RuleSet rules = set.Rules!;
        Definition area = rules.OfType(DefinitionTypes.Area).Single();
        Definition kitDef = rules.Reference(area, "$.mesh_kit.kit");
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 11));
        runner.Begin(DeterministicRandom.Shared);

        AreaMap playerMap = runner.Grid.PlayerMap(area);
        AreaMap authoredMap = runner.Grid.Map(area);
        AreaMeshKit meshKit = AreaMeshKit.Read(area, kitDef, playerMap.Width, playerMap.Height);
        IReadOnlyList<MeshKitPlacement> placements = meshKit.Plan(playerMap, authoredMap, sky: false, pitCells: null, seed: 11);

        // 17 separate placed pieces (2 floors, 2 ceilings, 6 walls, 1 door, 6 posts) across 2 materials ("stone" and "oak").
        Assert.True(placements.Count >= 17);

        string artDir = Path.Combine(scratch.Root, "art");
        Dictionary<string, GlbMesh> cache = [];
        CombinedAreaMesh combined = MeshKitGeometry.Build(placements, meshKit, path =>
        {
            if (!cache.TryGetValue(path, out GlbMesh? mesh))
            {
                mesh = GlbMesh.Read(File.ReadAllBytes(Path.Combine(artDir, path)), out _)!;
                cache[path] = mesh;
            }

            return mesh;
        });

        // Combined into ONE mesh with exactly 2 drawcall groups: "stone" and "oak"!
        Assert.Equal(2, combined.Groups.Count);
        Assert.Equal(2, combined.Materials.Count);
        Assert.Contains(combined.Materials, m => m.KitMaterialName == "stone");
        Assert.Contains(combined.Materials, m => m.KitMaterialName == "oak");
        Assert.Equal((uint)combined.Indices.Length, (uint)combined.Groups.Sum(g => g.Count));
        // Stone material declares a normal map, so tangents are automatically synthesized for every vertex.
        Assert.NotNull(combined.Tangents);
        Assert.Equal(combined.Positions.Length, combined.Tangents!.Length);
    }

    [Fact]
    public void ValidationRejectsInvalidKitFilesPiecesRolesAndLayerGlyphs()
    {
        using TempModules scratch = new();
        string camp = WriteEdgeWallKitCampaign(scratch);

        // Corrupt the wall GLB header and add an unknown piece role + unknown layer glyph.
        File.WriteAllBytes(Path.Combine(scratch.Root, "art", "meshes", "wall.glb"), "BAD!"u8.ToArray());
        scratch.Write("tale/bad_area.json", """
            {
              "type": "area",
              "id": "bad",
              "name": "Bad",
              "renderer": "mesh_kit",
              "map": ["+--+", "|  |", "+--+"],
              "mesh_kit": {
                "kit": "art:crypt_kit",
                "roles": { "wall": "no_such_piece" },
                "layers": [["?"]],
                "cells": [{ "at": [5, 5], "floor": "missing_floor" }]
              },
              "entries": { "in": { "at": [0, 0], "facing": "north" } }
            }
            """);

        ModuleSet set = ModuleLoader.Load(camp, []);
        Assert.False(set.IsValid);
        Assert.Contains(set.Diagnostics, d => d.Rule == "mesh_kit.mesh" && d.JsonPath == "$.pieces.wall.mesh");
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.mesh_kit" && d.JsonPath == "$.mesh_kit.roles.wall");
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.mesh_kit" && d.JsonPath == "$.mesh_kit.layers[0][0]");
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.mesh_kit" && d.JsonPath == "$.mesh_kit.cells[0].at");
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.mesh_kit" && d.JsonPath == "$.mesh_kit.cells[0].floor");
    }

    [Fact]
    public void MeshKitAreaRendererBuildsCombinedMeshAndRebuildsOnDoorOpenInEngineHost()
    {
        using TempModules scratch = new();
        string camp = WriteEdgeWallKitCampaign(scratch);
        List<string> packs = new[] { "rules", "art", "tale" }
            .Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;
            using (JsonDocument openDoc = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "11" })))
            {
                GameCommands.Run(session, engine, openDoc.RootElement);
            }

            SceneServices services = new(engine, new SceneIds(), new SceneArt(engine, library));
            using MeshKitAreaRenderer renderer = new(services);
            try
            {
                AreaScene scene = GameAreaScene.Create(
                    session.Rules!,
                    session.Set!,
                    session.Runner!,
                    session.Runner!.State.Area,
                    AreaViewMode.FirstPerson,
                    dark: false,
                    session.Runner.Lighting.EvaluateLighting(session.Runner.State.Area));

                SceneFacts firstFacts = new();
                AreaLayout layout = renderer.Show(scene, firstFacts);
                Assert.Equal(2, layout.Width);
                Assert.Equal(1, layout.Height);
                Assert.Equal(0.5f, layout.EyeHeight);
                // Entire area renders as ONE combined AppearanceFact!
                AppearanceFact firstAppearance = Assert.Single(firstFacts.Appearances);

                // Opening the door changes AreaBuildKey and triggers a clean rebuild with a new combined Appearance.
                session.Runner.State.OpenedDoors.Add(session.Runner.State.EdgeKey(session.Runner.State.Area, new AreaEdge(0, 0, Facing.East)));
                SceneFacts rebuiltFacts = new();
                renderer.Show(scene, rebuiltFacts);
                AppearanceFact rebuiltAppearance = Assert.Single(rebuiltFacts.Appearances);
                Assert.NotSame(firstAppearance.Appearance, rebuiltAppearance.Appearance);

                // Retiring after publish disposes the old mesh/appearance/materials cleanly.
                renderer.ReleaseRetired();
                renderer.Leave();
                renderer.ReleaseRetired();
            }
            finally
            {
                services.Art.Dispose();
            }
        });
    }

    private static string WriteEdgeWallKitCampaign(TempModules modules)
    {
        Rules.WriteSmallRuleset(modules);
        modules.Write("rules/creation.json", """
            { "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }
            """);

        string art = modules.Module("art", "assets");
        File.Copy(Image("rgba-32x96.png"), Path.Combine(art, "stone.png"));
        File.Copy(Image("rgba-32x96.png"), Path.Combine(art, "stone_n.png"));
        File.Copy(Image("rgba-32x96.png"), Path.Combine(art, "oak.png"));
        Directory.CreateDirectory(Path.Combine(art, "meshes"));
        byte[] unitQuad = BuildQuadGlb("stone");
        byte[] doorQuad = BuildQuadGlb("oak");
        File.WriteAllBytes(Path.Combine(art, "meshes", "floor.glb"), unitQuad);
        File.WriteAllBytes(Path.Combine(art, "meshes", "ceiling.glb"), unitQuad);
        File.WriteAllBytes(Path.Combine(art, "meshes", "wall.glb"), unitQuad);
        File.WriteAllBytes(Path.Combine(art, "meshes", "door.glb"), doorQuad);
        File.WriteAllBytes(Path.Combine(art, "meshes", "arch.glb"), unitQuad);
        File.WriteAllBytes(Path.Combine(art, "meshes", "post.glb"), unitQuad);

        modules.Write("art/assets.json", """
            [
              { "type": "asset", "id": "stone_tex", "media": "image", "file": "stone.png" },
              { "type": "asset", "id": "stone_nrm", "media": "image", "file": "stone_n.png" },
              { "type": "asset", "id": "oak_tex", "media": "image", "file": "oak.png" }
            ]
            """);
        modules.Write("art/kit.json", """
            {
              "type": "mesh_kit",
              "id": "crypt_kit",
              "name": "Crypt Kit",
              "cell_size": 3,
              "eye_height": 1.5,
              "materials": {
                "stone": { "texture": "stone_tex", "normal": "stone_nrm", "roughness": 0.9 },
                "oak": { "texture": "oak_tex", "roughness": 0.8 }
              },
              "pieces": {
                "floor": { "mesh": "meshes/floor.glb", "material": "stone" },
                "ceiling": { "mesh": "meshes/ceiling.glb", "material": "stone" },
                "wall": { "mesh": "meshes/wall.glb", "material": "stone" },
                "door": { "mesh": "meshes/door.glb", "material": "oak" },
                "arch": { "mesh": "meshes/arch.glb", "material": "stone" },
                "post": { "mesh": "meshes/post.glb", "material": "stone" }
              },
              "roles": {
                "floor": "floor",
                "ceiling": "ceiling",
                "wall": "wall",
                "door": "door",
                "arch": "arch",
                "post": "post"
              }
            }
            """);

        string campaign = modules.Module("tale", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        modules.Write("tale/keeper.json", """
            {
              "type": "character",
              "id": "keeper",
              "name": "Keeper",
              "vitals": { "tracks": { "hit_points": { "current": 8, "max": 8 } } },
              "stats": { "str": 10 },
              "progression": { "creation": "rules:c", "levels": [{ "class": "rules:warrior", "gain": 8 }], "experience": 0 }
            }
            """);
        modules.Write("tale/hall.json", """
            {
              "type": "area",
              "id": "hall",
              "name": "Hall",
              "renderer": "mesh_kit",
              "map": [
                "+--+--+",
                "|  D  |",
                "+--+--+"
              ],
              "mesh_kit": {
                "kit": "art:crypt_kit",
                "cells": [{ "at": [1, 0], "elevation": 0.25 }]
              },
              "entries": { "in": { "at": [0, 0], "facing": "east" } }
            }
            """);
        modules.Write("tale/campaign.json", """
            {
              "type": "campaign",
              "id": "tale",
              "name": "Tale",
              "start": { "area": "hall", "entry": "in" },
              "party": { "min": 1, "max": 4 },
              "starting_party": ["keeper"]
            }
            """);
        return campaign;
    }

    private static string WriteLayerAutoTileCampaign(TempModules modules, string[] rows)
    {
        Rules.WriteSmallRuleset(modules);
        modules.Write("rules/creation.json", """
            { "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }
            """);

        string art = modules.Module("art", "assets");
        Directory.CreateDirectory(Path.Combine(art, "meshes"));
        byte[] quad = BuildQuadGlb("stone");
        foreach (string name in new[] { "floor", "isolated", "end", "straight", "corner", "tee", "cross" })
        {
            File.WriteAllBytes(Path.Combine(art, "meshes", $"{name}.glb"), quad);
        }

        modules.Write("art/kit.json", """
            {
              "type": "mesh_kit",
              "id": "auto_kit",
              "name": "Auto Kit",
              "pieces": {
                "floor": { "mesh": "meshes/floor.glb" },
                "isolated": { "mesh": "meshes/isolated.glb" },
                "end": { "mesh": "meshes/end.glb" },
                "straight": { "mesh": "meshes/straight.glb" },
                "corner": { "mesh": "meshes/corner.glb" },
                "tee": { "mesh": "meshes/tee.glb" },
                "cross": { "mesh": "meshes/cross.glb" }
              },
              "tiles": {
                ".": { "piece": "floor" },
                "#": {
                  "autotile": {
                    "mode": "4bit_rotated",
                    "isolated": "isolated",
                    "end": "end",
                    "straight": "straight",
                    "corner": "corner",
                    "tee": "tee",
                    "cross": "cross",
                    "out_of_bounds": "empty"
                  }
                }
              }
            }
            """);

        string campaign = modules.Module("tale", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        modules.Write("tale/keeper.json", """
            {
              "type": "character",
              "id": "keeper",
              "name": "Keeper",
              "vitals": { "tracks": { "hit_points": { "current": 8, "max": 8 } } },
              "stats": { "str": 10 },
              "progression": { "creation": "rules:c", "levels": [{ "class": "rules:warrior", "gain": 8 }], "experience": 0 }
            }
            """);
        string rowsJson = JsonSerializer.Serialize(rows);
        modules.Write("tale/hall.json", $$"""
            {
              "type": "area",
              "id": "hall",
              "name": "Hall",
              "renderer": "mesh_kit",
              "map": [
                "+--+--+--+--+--+",
                "|              |",
                "+  +  +  +  +  +",
                "|              |",
                "+  +  +  +  +  +",
                "|              |",
                "+  +  +  +  +  +",
                "|              |",
                "+  +  +  +  +  +",
                "|              |",
                "+--+--+--+--+--+"
              ],
              "mesh_kit": {
                "kit": "art:auto_kit",
                "layers": [{{rowsJson}}]
              },
              "entries": { "in": { "at": [0, 0], "facing": "east" } }
            }
            """);
        modules.Write("tale/campaign.json", """
            {
              "type": "campaign",
              "id": "tale",
              "name": "Tale",
              "start": { "area": "hall", "entry": "in" },
              "party": { "min": 1, "max": 4 },
              "starting_party": ["keeper"]
            }
            """);
        return campaign;
    }

    internal static byte[] BuildQuadGlb(string materialName) =>
        BuildMultiPrimitiveGlb(Vector3.Zero, includeNormals: true, singleMaterialName: materialName);

    private static byte[] BuildMultiPrimitiveGlb(Vector3 nodeTranslation, bool includeNormals, string? singleMaterialName = null)
    {
        // Unit quad in XZ plane facing +Y.
        float[] pos = [-0.5f, 0f, -0.5f, 0.5f, 0f, -0.5f, 0.5f, 0f, 0.5f, -0.5f, 0f, 0.5f];
        float[] nrm = [0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f, 0f];
        float[] uv = [0f, 0f, 1f, 0f, 1f, 1f, 0f, 1f];
        ushort[] idx = [0, 2, 1, 0, 3, 2];

        using MemoryStream bin = new();
        int posOff = 0;
        WriteFloats(bin, pos);
        int posLen = (int)bin.Length - posOff;

        int nrmOff = (int)bin.Length;
        WriteFloats(bin, nrm);
        int nrmLen = (int)bin.Length - nrmOff;

        int uvOff = (int)bin.Length;
        WriteFloats(bin, uv);
        int uvLen = (int)bin.Length - uvOff;

        int idxOff = (int)bin.Length;
        Span<byte> idxBuf = stackalloc byte[2];
        foreach (ushort v in idx)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(idxBuf, v);
            bin.Write(idxBuf);
        }

        int idxLen = (int)bin.Length - idxOff;
        while (bin.Length % 4 != 0)
        {
            bin.WriteByte(0);
        }

        byte[] binBytes = bin.ToArray();
        string normAttr = includeNormals ? ", \"NORMAL\": 1" : "";
        string materialsJson = singleMaterialName is not null
            ? $$"""[{ "name": "{{singleMaterialName}}", "pbrMetallicRoughness": { "baseColorFactor": [1, 1, 1, 1], "roughnessFactor": 0.9 } }]"""
            : """
              [
                { "name": "stone", "pbrMetallicRoughness": { "baseColorFactor": [0.8, 0.8, 0.8, 1], "roughnessFactor": 0.9 } },
                { "name": "oak",   "pbrMetallicRoughness": { "baseColorFactor": [0.6, 0.4, 0.2, 1], "roughnessFactor": 0.8 } }
              ]
              """;
        string primsJson = singleMaterialName is not null
            ? $$"""[{ "attributes": { "POSITION": 0{{normAttr}}, "TEXCOORD_0": 2 }, "indices": 3, "material": 0 }]"""
            : $$"""
              [
                { "attributes": { "POSITION": 0{{normAttr}}, "TEXCOORD_0": 2 }, "indices": 3, "material": 0 },
                { "attributes": { "POSITION": 0{{normAttr}}, "TEXCOORD_0": 2 }, "indices": 3, "material": 1 }
              ]
              """;

        string gltfJson = $$"""
            {
              "asset": { "version": "2.0" },
              "scene": 0,
              "scenes": [{ "nodes": [0] }],
              "nodes": [
                { "translation": [{{nodeTranslation.X}}, {{nodeTranslation.Y}}, {{nodeTranslation.Z}}], "children": [1] },
                { "mesh": 0 }
              ],
              "meshes": [{ "primitives": {{primsJson}} }],
              "materials": {{materialsJson}},
              "buffers": [{ "byteLength": {{binBytes.Length}} }],
              "bufferViews": [
                { "buffer": 0, "byteOffset": {{posOff}}, "byteLength": {{posLen}} },
                { "buffer": 0, "byteOffset": {{nrmOff}}, "byteLength": {{nrmLen}} },
                { "buffer": 0, "byteOffset": {{uvOff}},  "byteLength": {{uvLen}} },
                { "buffer": 0, "byteOffset": {{idxOff}}, "byteLength": {{idxLen}} }
              ],
              "accessors": [
                { "bufferView": 0, "componentType": 5126, "count": 4, "type": "VEC3" },
                { "bufferView": 1, "componentType": 5126, "count": 4, "type": "VEC3" },
                { "bufferView": 2, "componentType": 5126, "count": 4, "type": "VEC2" },
                { "bufferView": 3, "componentType": 5123, "count": 6, "type": "SCALAR" }
              ]
            }
            """;

        byte[] jsonBytes = Encoding.UTF8.GetBytes(gltfJson);
        int jsonPad = (4 - (jsonBytes.Length % 4)) % 4;
        int jsonChunkLen = jsonBytes.Length + jsonPad;
        int totalLen = 12 + 8 + jsonChunkLen + 8 + binBytes.Length;

        using MemoryStream glb = new(totalLen);
        Span<byte> hdr = stackalloc byte[4];
        glb.Write("glTF"u8);
        WriteUInt32(glb, 2);
        WriteUInt32(glb, (uint)totalLen);

        WriteUInt32(glb, (uint)jsonChunkLen);
        glb.Write("JSON"u8);
        glb.Write(jsonBytes);
        for (int i = 0; i < jsonPad; i++)
        {
            glb.WriteByte((byte)' ');
        }

        WriteUInt32(glb, (uint)binBytes.Length);
        glb.Write("BIN\0"u8);
        glb.Write(binBytes);
        return glb.ToArray();
    }

    private static void WriteFloats(Stream stream, float[] values)
    {
        Span<byte> buf = stackalloc byte[4];
        foreach (float f in values)
        {
            BinaryPrimitives.WriteSingleLittleEndian(buf, f);
            stream.Write(buf);
        }
    }

    [Fact]
    public void PieceAttachedPointLights_TransformAccuratelyAcrossYawsAndCellSize_AndRespectWhenGuards()
    {
        using TempModules modules = new();
        Rules.WriteSmallRuleset(modules);
        modules.Write("rules/creation.json", """
            { "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }
            """);

        string art = modules.Module("art", "assets");
        Directory.CreateDirectory(Path.Combine(art, "meshes"));
        byte[] quad = BuildQuadGlb("stone");
        File.WriteAllBytes(Path.Combine(art, "meshes", "floor.glb"), quad);
        File.WriteAllBytes(Path.Combine(art, "meshes", "wall_c.glb"), quad);
        File.WriteAllBytes(Path.Combine(art, "meshes", "brazier.glb"), quad);

        string camp = modules.Module("tale", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        modules.Write("tale/vars.json", """
            [
              { "type": "variable", "id": "braziers_lit", "scope": "campaign", "value_type": "boolean", "initial": "false" }
            ]
            """);
        modules.Write("tale/kit.json", """
            {
              "type": "mesh_kit",
              "id": "garrison_kit",
              "name": "Garrison Kit",
              "cell_size": 4,
              "eye_height": 1.6,
              "edge_placement": "per_cell",
              "pieces": {
                "floor": { "mesh": "meshes/floor.glb" },
                "wall_lantern": {
                  "mesh": "meshes/wall_c.glb",
                  "lights": [
                    { "offset": [0, 2.0, 0.8], "color": "#ffaa44", "intensity": 1.8, "range": 3.5, "kind": "spot", "aim": [0, -1, 1], "shadows": true },
                    { "offset": [0, 2.0, -0.8], "color": "#ffaa44", "intensity": 1.8, "range": 3.5 }
                  ]
                },
                "brazier": {
                  "mesh": "meshes/brazier.glb",
                  "light": {
                    "offset": [0.4, 1.2, 0.0],
                    "color": "#ff6622",
                    "intensity": 2.0,
                    "range": 4.0,
                    "when": "campaign.var.braziers_lit"
                  }
                }
              },
              "roles": {
                "floor": "floor",
                "wall": "wall_lantern"
              }
            }
            """);
        // Copy meshes into campaign module since garrison_kit lives in tale (so kit can reference campaign.var.braziers_lit).
        Directory.CreateDirectory(Path.Combine(camp, "meshes"));
        File.WriteAllBytes(Path.Combine(camp, "meshes", "floor.glb"), quad);
        File.WriteAllBytes(Path.Combine(camp, "meshes", "wall_c.glb"), quad);
        File.WriteAllBytes(Path.Combine(camp, "meshes", "brazier.glb"), quad);

        modules.Write("tale/keeper.json", """
            {
              "type": "character",
              "id": "keeper",
              "name": "Keeper",
              "vitals": { "tracks": { "hit_points": { "current": 8, "max": 8 } } },
              "stats": { "str": 10 },
              "progression": { "creation": "rules:c", "levels": [{ "class": "rules:warrior", "gain": 8 }], "experience": 0 }
            }
            """);
        modules.Write("tale/hall.json", """
            {
              "type": "area",
              "id": "hall",
              "name": "Garrison Room",
              "renderer": "mesh_kit",
              "map": [
                "+--+",
                "|  |",
                "+--+"
              ],
              "mesh_kit": {
                "kit": "garrison_kit",
                "cells": [
                  { "at": [0, 0], "overlay": "brazier", "yaw": 90 }
                ]
              },
              "entries": { "in": { "at": [0, 0], "facing": "north" } }
            }
            """);
        modules.Write("tale/campaign.json", """
            {
              "type": "campaign",
              "id": "tale",
              "name": "Tale",
              "start": { "area": "hall", "entry": "in" },
              "party": { "min": 1, "max": 4 },
              "starting_party": ["keeper"]
            }
            """);

        ModuleSet set = ModuleLoader.Load(camp, [modules.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        Definition area = rules.Find(DefinitionTypes.Area, "tale:hall", out _)!;

        // With braziers_lit == false: 4 walls x 2 sconces = 8 wall lights, 0 brazier lights!
        IReadOnlyList<AreaLight> lightsOff = MeshKitDomain.ActiveLights(runner, area);
        Assert.Equal(8, lightsOff.Count);
        Assert.All(lightsOff, l =>
        {
            Assert.Equal("#ffaa44", l.Color);
            Assert.Equal(1.8f, l.Intensity, 3);
            Assert.Equal(3.5f, l.Range, 3);
            Assert.Equal(0.5f, l.Position.Y, 3); // 2.0m / cell_size 4 = 0.5 cells
        });

        // Verify all 4 cardinal wall yaws (0°, 90°, 180°, 270°) emit exact ±0.2 cell offsets normal to each wall:
        // North wall (0.5, 0, 0) yaw 0°   -> z = +0.2 and -0.2
        // East wall  (1.0, 0, 0.5) yaw 90° -> x = 0.8 and 1.2
        // South wall (0.5, 0, 1.0) yaw 180° -> z = 0.8 and 1.2
        // West wall  (0.0, 0, 0.5) yaw 270° -> x = 0.2 and -0.2
        Assert.Contains(lightsOff, l => Vector3.Distance(l.Position, new Vector3(0.5f, 0.5f, 0.2f)) < 1e-3f);
        Assert.Contains(lightsOff, l => Vector3.Distance(l.Position, new Vector3(0.5f, 0.5f, -0.2f)) < 1e-3f);
        Assert.Contains(lightsOff, l => Vector3.Distance(l.Position, new Vector3(0.8f, 0.5f, 0.5f)) < 1e-3f);
        Assert.Contains(lightsOff, l => Vector3.Distance(l.Position, new Vector3(1.2f, 0.5f, 0.5f)) < 1e-3f);
        Assert.Contains(lightsOff, l => Vector3.Distance(l.Position, new Vector3(0.5f, 0.5f, 0.8f)) < 1e-3f);
        Assert.Contains(lightsOff, l => Vector3.Distance(l.Position, new Vector3(0.5f, 0.5f, 1.2f)) < 1e-3f);
        Assert.Contains(lightsOff, l => Vector3.Distance(l.Position, new Vector3(0.2f, 0.5f, 0.5f)) < 1e-3f);
        Assert.Contains(lightsOff, l => Vector3.Distance(l.Position, new Vector3(-0.2f, 0.5f, 0.5f)) < 1e-3f);

        // The sconces inside are spots, each turned with its wall: down and into the room.
        AreaLight[] spots = [.. lightsOff.Where(l => l.Beam.IsSpot)];
        Assert.Equal(4, spots.Length);
        Assert.All(spots, l =>
        {
            Vector3 inward = Vector3.Normalize(new Vector3(0.5f, l.Position.Y, 0.5f) - l.Position);
            Assert.True(Vector3.Distance(l.Aim, inward - Vector3.UnitY) < 1e-3f, $"The spot at {l.Position} shines along {l.Aim}.");
            Assert.True(l.Beam.CastsShadows);
        });

        // Flip braziers_lit = true -> brazier light appears at center (0.5, 0, 0.5) + RotateClockwiseY((0.1, 0.3, 0), 90°) = (0.5, 0.3, 0.6)!
        state.Variables["braziers_lit"] = RustyTales.Kernel.Expressions.Value.Of(true);
        IReadOnlyList<AreaLight> lightsOn = MeshKitDomain.ActiveLights(runner, area);
        Assert.Equal(9, lightsOn.Count);
        AreaLight brazierLight = Assert.Single(lightsOn, l => l.Color == "#ff6622");
        Assert.True(Vector3.Distance(brazierLight.Position, new Vector3(0.5f, 0.3f, 0.6f)) < 1e-3f,
            $"Unexpected brazier light position: {brazierLight.Position}");

        // Each light has its own ID, and one more leaves the others theirs.
        Assert.Equal(9, lightsOn.Select(l => l.Id).Distinct().Count());
        Assert.Equal(lightsOff.Select(l => l.Id), lightsOn.Where(l => l != brazierLight).Select(l => l.Id));
    }

    [Fact]
    public void PieceAttachedPointLights_RejectsInvalidColorIntensityAndRange()
    {
        using TempModules modules = new();
        string art = modules.Module("bad-art", "assets");
        Directory.CreateDirectory(Path.Combine(art, "meshes"));
        File.WriteAllBytes(Path.Combine(art, "meshes", "wall.glb"), BuildQuadGlb("stone"));
        modules.Write("bad-art/kit.json", """
            {
              "type": "mesh_kit",
              "id": "bad_kit",
              "name": "Bad Kit",
              "pieces": {
                "wall": {
                  "mesh": "meshes/wall.glb",
                  "light": { "offset": [0, 1, 0], "color": "orange", "intensity": -1, "range": 0, "aim": [0, -1, 0] }
                }
              }
            }
            """);

        ModuleSet set = ModuleLoader.Load(art, [modules.Root]);
        Assert.False(set.IsValid);
        Assert.Contains(set.Diagnostics, d => d.JsonPath?.EndsWith(".light.color", StringComparison.Ordinal) == true);
        Assert.Contains(set.Diagnostics, d => d.JsonPath?.EndsWith(".light.intensity", StringComparison.Ordinal) == true);
        Assert.Contains(set.Diagnostics, d => d.JsonPath?.EndsWith(".light.range", StringComparison.Ordinal) == true);
        Assert.Contains(set.Diagnostics, d => d.JsonPath?.EndsWith(".light.aim", StringComparison.Ordinal) == true);
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        stream.Write(buf);
    }
}
