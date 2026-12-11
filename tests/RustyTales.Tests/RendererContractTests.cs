using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Modules;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;

namespace RustyTales.Tests;

/// <summary>Area and figure renderer kinds: what module data names, what validation checks, and the rigged glTF figure.</summary>
public sealed class RendererContractTests
{
    private static readonly string ModulesRoot = Path.Combine(Rules.RepositoryRoot, "modules");
    private static readonly string Sentinel = Path.Combine(ModulesRoot, "wizardry-art", "models", "clockwork_sentinel.glb");

    [Fact]
    public void AnAreaOrFigureIsDrawnByItsNamedKindElseByItsShape()
    {
        static Definition Parse(string json)
        {
            JsonElement root = JsonDocument.Parse(json).RootElement.Clone();
            return new Definition(DefinitionTypes.Find(root.GetProperty("type").GetString()!)!, root.GetProperty("id").GetString()!, "fixture", "fixture.json", root, [], []);
        }

        Assert.Equal("edge_walls", RendererKinds.AreaKindOf(Parse("""{ "type": "area", "id": "a", "name": "A", "map": ["+"] }""")));
        Assert.Equal("tilemap", RendererKinds.AreaKindOf(Parse("""{ "type": "area", "id": "a", "name": "A", "tilemap": { "tileset": "t", "layers": [["."]] } }""")));
        Assert.Equal("voxels", RendererKinds.AreaKindOf(Parse("""{ "type": "area", "id": "a", "name": "A", "renderer": "voxels", "map": ["+"] }""")));
        Assert.Equal("billboard", RendererKinds.FigureKindOf(Parse("""{ "type": "asset", "id": "s", "media": "sheet", "file": "s.png" }""")));
        Assert.Equal("vdtm", RendererKinds.FigureKindOf(Parse("""{ "type": "asset", "id": "s", "media": "sheet", "file": "s.png", "vdtm": "s.vdtm" }""")));
        Assert.Equal("rigged_glb", RendererKinds.FigureKindOf(Parse("""{ "type": "asset", "id": "m", "media": "model", "file": "m.glb", "figure": { "kind": "rigged_glb", "height": 1 } }""")));

        // A kind is registered once; a native domain adds kinds of its own beside the built-in ones.
        RendererRegistry registry = RendererRegistry.BuiltIn();
        Assert.Equal(["edge_walls", "tilemap"], registry.AreaKinds.Order());
        Assert.Equal(["billboard", "rigged_glb", "vdtm"], registry.FigureKinds.Order());
        Assert.Throws<InvalidOperationException>(() => registry.AddFigure("vdtm", services => new VdtmFigureRenderer(services)));
        registry.AddArea("voxels", services => new EdgeWallAreaRenderer(services));
        Assert.Contains("voxels", registry.AreaKinds);
    }

    [Fact]
    public void AModelFigureIsCheckedAgainstTheGlbItNames()
    {
        using TempModules modules = new();
        string art = modules.Module("art", "assets");
        Directory.CreateDirectory(Path.Combine(art, "models"));
        File.Copy(Sentinel, Path.Combine(art, "models", "sentinel.glb"));
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(art, "a.png"));
        File.WriteAllBytes(Path.Combine(art, "models", "fake.glb"), "not a model"u8.ToArray());
        modules.Write("art/sentinel.json", """
            { "type": "asset", "id": "sentinel", "media": "model", "file": "models/sentinel.glb",
              "figure": { "kind": "rigged_glb", "height": 1, "facing": 0,
                "clips": { "idle": { "clip": "idle" }, "attack": { "clip": "attack", "loop": false } },
                "sockets": { "hand_r": { "joint": "hand_r", "offset": [0, -0.03, 0], "rotation": [0, 0, 10], "scale": 1 } } } }
            """);
        Assert.Empty(ModuleLoader.Load(art, []).Diagnostics);

        modules.Write("art/noclip.json", """{ "type": "asset", "id": "noclip", "media": "model", "file": "models/sentinel.glb", "figure": { "kind": "rigged_glb", "height": 1, "clips": { "dance": { "clip": "jig" } } } }""");
        modules.Write("art/nojoint.json", """{ "type": "asset", "id": "nojoint", "media": "model", "file": "models/sentinel.glb", "figure": { "kind": "rigged_glb", "height": 1, "sockets": { "tail": { "joint": "tail_tip" } } } }""");
        modules.Write("art/unknown.json", """{ "type": "asset", "id": "unknown", "media": "model", "file": "models/sentinel.glb", "figure": { "kind": "voxel_statue", "height": 1 } }""");
        modules.Write("art/flatkind.json", """{ "type": "asset", "id": "flatkind", "media": "model", "file": "models/sentinel.glb", "figure": { "kind": "billboard", "height": 1 } }""");
        modules.Write("art/bare.json", """{ "type": "asset", "id": "bare", "media": "model", "file": "models/sentinel.glb" }""");
        modules.Write("art/framed.json", """{ "type": "asset", "id": "framed", "media": "model", "file": "models/sentinel.glb", "frame_size": [1, 1], "figure": { "kind": "rigged_glb", "height": 1 } }""");
        modules.Write("art/fake.json", """{ "type": "asset", "id": "fake", "media": "model", "file": "models/fake.glb", "figure": { "kind": "rigged_glb", "height": 1 } }""");
        modules.Write("art/sheetfigure.json", """{ "type": "asset", "id": "sheetfigure", "media": "sheet", "file": "a.png", "frame_size": [32, 48], "figure": { "kind": "rigged_glb", "height": 1 } }""");

        IReadOnlyList<ModuleDiagnostic> diagnostics = ModuleLoader.Load(art, []).Diagnostics;
        Assert.Equal(
            [
                ("asset.figure", "flatkind.json", "$.figure.kind"),
                ("asset.figure", "noclip.json", "$.figure.clips.dance.clip"),
                ("asset.figure", "nojoint.json", "$.figure.sockets.tail.joint"),
                ("asset.figure", "sheetfigure.json", "$.figure"),
                ("asset.figure", "unknown.json", "$.figure.kind"),
                ("asset.model", "bare.json", "$"),
                ("asset.model", "fake.json", "$.file"),
                ("asset.model", "framed.json", "$.frame_size"),
            ],
            diagnostics.Select(diagnostic => (diagnostic.Rule, Path.GetFileName(diagnostic.File!), diagnostic.JsonPath!)).Order());
        Assert.Contains("its animations are 'idle', 'walk', 'attack', 'hit', 'die'", diagnostics.Single(d => d.JsonPath == "$.figure.clips.dance.clip").Message, StringComparison.Ordinal);
        Assert.Contains("'hand_r'", diagnostics.Single(d => d.JsonPath == "$.figure.sockets.tail.joint").Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AModelFillsOnlyFigureSlotsAndAnAreaNamesAKindItHasTheShapeFor()
    {
        using TempModules modules = new();
        modules.Module("rules", "ruleset");
        string art = modules.Module("art", "assets");
        Directory.CreateDirectory(Path.Combine(art, "models"));
        File.Copy(Sentinel, Path.Combine(art, "models", "sentinel.glb"));
        modules.Write("art/sentinel.json", """{ "type": "asset", "id": "sentinel", "media": "model", "file": "models/sentinel.glb", "figure": { "kind": "rigged_glb", "height": 1 } }""");
        string tale = modules.Module("tale", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 1 } }""");
        void Hall(string renderer) => modules.Write("tale/hall.json", $$"""
            { "type": "area", "id": "hall", "name": "Hall", {{renderer}} "map": ["+--+--+", "|     |", "+--+--+"],
              "cells": [ { "at": [0, 0], "prop": { "sprite": "art:sentinel" } } ],
              "entries": { "in": { "at": [0, 0], "facing": "north" } } }
            """);

        // A model stands in the world as a figure (here a cell's prop) with any area renderer it fits.
        Hall("");
        Assert.Empty(ModuleLoader.Load(tale, []).Diagnostics);
        Hall("\"renderer\": \"edge_walls\",");
        Assert.Empty(ModuleLoader.Load(tale, []).Diagnostics);

        Hall("\"renderer\": \"voxels\",");
        ModuleDiagnostic unknown = Assert.Single(ModuleLoader.Load(tale, []).Diagnostics);
        Assert.Equal(("area.renderer", "$.renderer"), (unknown.Rule, unknown.JsonPath));
        Assert.Contains("edge_walls, tilemap", unknown.Message, StringComparison.Ordinal);

        Hall("\"renderer\": \"tilemap\",");
        ModuleDiagnostic shape = Assert.Single(ModuleLoader.Load(tale, []).Diagnostics);
        Assert.Equal(("area.renderer", "$.renderer"), (shape.Rule, shape.JsonPath));

        // It is never a picture.
        Hall("");
        modules.Write("tale/shown.json", """{ "type": "event", "id": "shown", "kind": "text", "text": "!", "picture": "art:sentinel" }""");
        ModuleDiagnostic picture = Assert.Single(ModuleLoader.Load(tale, []).Diagnostics);
        Assert.Equal(("reference.media", "$.picture"), (picture.Rule, picture.JsonPath));
        Assert.Equal("art:sentinel is a 3D model, which only a figure slot draws; a picture needs an image or sheet.", picture.Message);
    }

    [Fact]
    public void ARiggedGlbFigureHoldsAnAttachmentOnItsSocketAndPlaysItsClips()
    {
        using TempModules scratch = new();
        List<string> containers = new[] { "wizardry-rules", "wizardry-art", "wizardry-delve" }
            .Select(id =>
            {
                string rpak = Path.Combine(scratch.Root, $"{id}.rpak");
                Assert.Null(ContentPacker.Pack(Path.Combine(ModulesRoot, id), rpak));
                return rpak;
            })
            .ToList();

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions
        {
            Content = new Dictionary<string, ReadOnlyMemory<byte>>
            {
                ["vdtm.wgsl"] = File.ReadAllBytes(Path.Combine(ModulesRoot, "vdtm.wgsl")),
            },
        });
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            CampaignChoice delve = Assert.Single(session.Campaigns, c => c.Id == "wizardry-delve");
            GameCommands.Run(session, engine, JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = delve.Bundle, seed = "1" })).RootElement);
            GameCommands.Run(session, engine, JsonDocument.Parse("""{ "action": "begin" }""").RootElement);
            ModuleSet set = session.Set!;
            RuleSet rules = set.Rules!;
            Definition sentinel = rules.OfType(DefinitionTypes.Asset).Single(asset => asset.QualifiedId == "wizardry-art:clockwork_sentinel");

            SceneIds ids = new();
            using SceneArt art = new(engine, library);
            using SceneRenderers renderers = RendererRegistry.BuiltIn().Open(new SceneServices(engine, ids, art));
            IFigure figure = renderers.CreateFigure(new FigureRequest(rules, set, sentinel, new Dictionary<string, int>(), FigureBillboard.Facing))!;
            RiggedGlbFigure rigged = Assert.IsType<RiggedGlbFigure>(figure);

            // The Engine read the model's skin and clips; the figure plays the authored map's clips.
            RiggedGlbArt model = art.ModelFor<RiggedGlbArt>(set, sentinel, _ => null)!;
            Assert.Equal(["attack", "die", "hit", "idle", "walk"], model.Clips.Keys.Order());
            Assert.Equal(17, model.Joints.Count);
            Assert.True(figure.Solid);
            Assert.True(figure.HasAnimation("attack"));
            Assert.False(figure.HasAnimation("cartwheel"));
            figure.Play("idle");
            Assert.Equal(model.Clips["idle"], rigged.Clip);
            figure.Play("attack");
            Assert.Equal(model.Clips["attack"], rigged.Clip);
            figure.Play("cartwheel");
            Assert.Equal(model.Clips["attack"], rigged.Clip);

            // It stands its authored height on the ground point, turned by the pose's yaw.
            Transform placed = figure.Place(new FigurePose(new Vector3(2.5f, 0, 3.5f), MathF.PI / 2, FaceRight: true, Scale: 1.35f));
            Assert.Equal(1.35f, placed.Scale.Y * model.ModelHeight, 3);
            Assert.Equal(0f, placed.Translation.Y + (model.Info.BoundsMin.Y * placed.Scale.Y), 3);

            // A weapon rides the hand_r socket's joint, offset by the socket's grip.
            FigureSocket socket = figure.Socket("hand_r")!;
            Assert.Equal("hand_r", socket.Joint);
            Assert.Equal(-0.03f, socket.Grip.Translation.Y, 3);
            Assert.Null(figure.Socket("tail"));
            Definition sword = rules.OfType(DefinitionTypes.Attachment).Single(a => a.Id == "iron_sword_glb");
            Definition broadsword = rules.OfType(DefinitionTypes.Item).Single(i => i.Id == "broadsword");
            EnvironmentalFx fx = new(engine, ids);
            AttachmentHost attachmentHost = new(engine, library, fx, art.TextureFor);
            SocketAttachments held = new(attachmentHost, ids);
            held.Sync(rules, set, [new EquippedAttachment("hand_r", sword, broadsword)]);

            SceneFacts scene = new();
            figure.Emit(true, scene);
            held.EmitFacts(figure, faceRight: true, visible: true, scene);
            MeshJointAttachment joint = Assert.Single(scene.JointAttachments);
            Assert.Equal("hand_r", joint.Joint);
            AppearanceFact blade = Assert.Single(scene.Appearances, fact => fact.ObjectId == joint.ChildObjectId);
            Assert.True(blade.HasParentObject);
            Assert.Equal(socket.ParentObjectId, blade.ParentObjectId);
            engine.Graphics.PublishChanges(new AppearanceChangesRequest(scene.Appearances.ToArray(), Array.Empty<ulong>(), scene.JointAttachments.ToArray()));
            Assert.Empty(engine.Presentation.Read().ParticleDiagnostics.ToArray());
            Assert.False(held.Tick(new PlaybackFrames(engine.Graphics), figure));

            engine.Graphics.PublishChanges(new AppearanceChangesRequest(Array.Empty<AppearanceFact>(), scene.Appearances.Select(fact => fact.ObjectId).ToArray(), Array.Empty<MeshJointAttachment>()));
            held.Dispose();
            fx.Dispose();
            List<IDisposable> retired = [];
            figure.Retire(retired);
            foreach (IDisposable handle in retired)
            {
                handle.Dispose();
            }

            // A party member wearing the model is drawn by it in the scene, through the same contract.
            List<ModuleDiagnostic> problems = [];
            Assert.True(CharacterFigure.SetLook(rules, session.Runner!.State.Party[0], sentinel.QualifiedId, new Dictionary<string, string>(), problems));
            using SceneView view = new(engine, library);
            session.ShowInventory(0);
            view.Show(session);
            session.ShowInventory(null);
            view.Show(session);
            session.Quit();
            view.Show(session);
        });
    }
}
