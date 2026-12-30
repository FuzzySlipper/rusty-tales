using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Modules;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Tests;

/// <summary>Area and figure renderer kinds: what module data names, what validation checks, and the rigged glTF figure.</summary>
public sealed class RendererContractTests
{
    private static readonly string ModulesRoot = Path.Combine(Rules.RepositoryRoot, "modules");
    private static readonly string Sentinel = Path.Combine(Rules.FixturesRoot, "test-rig-art", "models", "clockwork_sentinel.glb");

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
        Assert.Equal("mesh_kit", RendererKinds.AreaKindOf(Parse("""{ "type": "area", "id": "a", "name": "A", "renderer": "mesh_kit", "map": ["+"] }""")));
        Assert.Equal("billboard", RendererKinds.FigureKindOf(Parse("""{ "type": "asset", "id": "s", "media": "sheet", "file": "s.png" }""")));
        Assert.Equal("vdtm", RendererKinds.FigureKindOf(Parse("""{ "type": "asset", "id": "s", "media": "sheet", "file": "s.png", "vdtm": "s.vdtm" }""")));
        Assert.Equal("rigged_glb", RendererKinds.FigureKindOf(Parse("""{ "type": "asset", "id": "m", "media": "model", "file": "m.glb", "figure": { "kind": "rigged_glb", "height": 1 } }""")));
        Assert.Equal("parahuman", RendererKinds.FigureKindOf(Parse("""{ "type": "asset", "id": "p", "media": "model", "file": "p.parahuman.json", "figure": { "kind": "parahuman" } }""")));

        // A kind is registered once; a native domain adds kinds of its own beside the built-in ones.
        RendererRegistry registry = GameRenderers.BuiltIn();
        Assert.Equal(["continuous", "edge_walls", "mesh_kit", "place_mesh", "terrain", "tilemap", "voxels"], registry.AreaKinds.Order());
        Assert.Equal(["billboard", "directional_stills", "parahuman", "rigged_glb", "vdtm"], registry.FigureKinds.Order());
        Assert.Throws<InvalidOperationException>(() => registry.AddFigure("vdtm", services => new VdtmFigureRenderer(services)));
        Assert.Throws<InvalidOperationException>(() => registry.AddArea("voxels", services => new EdgeWallAreaRenderer(services)));
        registry.AddArea("heightfield", services => new EdgeWallAreaRenderer(services));
        Assert.Contains("heightfield", registry.AreaKinds);
    }

    [Fact]
    public void PresentationAssemblyDoesNotReferenceCore()
    {
        string[] referenced = typeof(RendererRegistry).Assembly.GetReferencedAssemblies()
            .Select(name => name.Name!)
            .ToArray();
        Assert.Contains("RustyTales.Kernel", referenced);
        Assert.Contains("RustyTales.Sdk", referenced);
        Assert.DoesNotContain("RustyTales.Core", referenced);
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

        Hall("\"renderer\": \"heightfield\",");
        ModuleDiagnostic unknown = Assert.Single(ModuleLoader.Load(tale, []).Diagnostics);
        Assert.Equal(("area.renderer", "$.renderer"), (unknown.Rule, unknown.JsonPath));
        Assert.Contains("edge_walls, tilemap, voxels, terrain", unknown.Message, StringComparison.Ordinal);

        // The voxels kind, declared by the built-in voxel domain, builds from a voxels block.
        Hall("\"renderer\": \"voxels\",");
        ModuleDiagnostic unbuilt = Assert.Single(ModuleLoader.Load(tale, []).Diagnostics);
        Assert.Equal(("area.voxels", "$.renderer"), (unbuilt.Rule, unbuilt.JsonPath));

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
        List<string> containers = new[] { "wizardry-rules", "test-rig-art", "test-delve" }
            .Select(id =>
            {
                string rpak = Path.Combine(scratch.Root, $"{id}.rpak");
                Assert.Null(ContentPacker.Pack(Rules.TestModulePath(id), rpak));
                return rpak;
            })
            .ToList();

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions
        {
            Content = new Dictionary<string, ReadOnlyMemory<byte>>
            {
                ["vdtm.wgsl"] = File.ReadAllBytes(Path.Combine(Rules.GameContentRoot, "vdtm.wgsl")),
            },
        });
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            CampaignChoice delve = Assert.Single(session.Campaigns, c => c.Id == "test-delve");
            GameCommands.Run(session, engine, JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = delve.Bundle, seed = "1" })).RootElement);
            GameCommands.Run(session, engine, JsonDocument.Parse("""{ "action": "begin" }""").RootElement);
            ModuleSet set = session.Set!;
            RuleSet rules = set.Rules!;
            Definition sentinel = rules.OfType(DefinitionTypes.Asset).Single(asset => asset.QualifiedId == "test-rig-art:clockwork_sentinel");

            SceneIds ids = new();
            using SceneArt art = new(engine, library);
            using SceneRenderers renderers = GameRenderers.BuiltIn().Open(new SceneServices(engine, ids, art));
            IFigure figure = renderers.CreateFigure(GameAreaScene.CreateFigureRequest(rules, set, sentinel, new Dictionary<string, int>(), FigureBillboard.Facing))!;
            RiggedGlbFigure rigged = Assert.IsType<RiggedGlbFigure>(figure);

            // The Engine read the model's skin and clips; the figure plays the authored map's clips.
            RiggedGlbArt model = art.ModelFor<RiggedGlbArt>(set, sentinel, _ => null)!;
            Assert.Equal(["attack", "commit", "die", "effect", "hit", "idle", "recovery", "walk", "windup"], model.Model.Clips.Keys.Order());
            Assert.Equal(17, model.Body.Joints.Count);
            Assert.True(figure.Solid);
            Assert.True(figure.HasAnimation("attack"));
            Assert.False(figure.HasAnimation("cartwheel"));
            figure.Play("idle");
            Assert.Equal(model.Model.Clips["idle"], rigged.Clip);
            figure.Play("attack");
            Assert.Equal(model.Model.Clips["attack"], rigged.Clip);
            figure.Play("cartwheel");
            Assert.Equal(model.Model.Clips["attack"], rigged.Clip);

            // An action phase's clip plays once, stretched over the phase and joined where it already is.
            Assert.Equal(0.5f, model.Model.Lengths[model.Model.Clips["windup"]], 3);
            figure.PlayTimed("windup", 1.0f, 0.25f);
            Assert.Equal(model.Model.Clips["windup"], rigged.Clip);
            figure.PlayTimed("cartwheel", 1.0f, 0f);
            Assert.Equal(model.Model.Clips["windup"], rigged.Clip);

            // It stands its authored height on the ground point, turned by the pose's yaw.
            Transform placed = figure.Place(new FigurePose(new Vector3(2.5f, 0, 3.5f), MathF.PI / 2, FaceRight: true, Scale: 1.35f));
            Assert.Equal(1.35f, placed.Scale.Y * model.Body.ModelHeight, 3);
            Assert.Equal(0f, placed.Translation.Y + (model.Body.Info.BoundsMin.Y * placed.Scale.Y), 3);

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

            // A palette paints the model's zones through the Engine's material factors, and repaints when it changes.
            Assert.Empty(figure.Palette);
            figure.Paint(new Dictionary<string, string> { ["brass"] = "#5f6e44", ["core"] = "#ffaa22", ["steel"] = "#aa2222" });
            Assert.Equal("brass=#5f6e44;core=#ffaa22;steel=#aa2222", FigurePalette.Signature(figure.Palette));
            figure.Paint(new Dictionary<string, string> { ["iron"] = "#454b52", ["steel"] = "#aa2222" });
            Assert.Equal("iron=#454b52;steel=#aa2222", FigurePalette.Signature(figure.Palette));
            IFigure painted = renderers.CreateFigure(GameAreaScene.CreateFigureRequest(rules, set, sentinel, new Dictionary<string, int>(), FigureBillboard.Facing, new Dictionary<string, string> { ["core"] = "#ff0000" }))!;
            Assert.Equal("core=#ff0000", FigurePalette.Signature(painted.Palette));
            List<IDisposable> paintedRetired = [];
            painted.Retire(paintedRetired);
            paintedRetired.ForEach(handle => handle.Dispose());

            // The sword's "steel" material takes the wearer's steel colour as it is drawn.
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
            Assert.False(held.Tick(new PlaybackFrames(engine.Graphics), 1.0 / 60.0, figure));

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

            // Painted in play, the member is repainted where it is drawn.
            Assert.True(CharacterFigure.SetPalette(session.Runner.State.Party[0], new Dictionary<string, string> { ["brass"] = "#5f6e44" }, clear: false, problems));
            view.Show(session);
            session.ShowInventory(null);
            view.Show(session);
            session.Quit();
            view.Show(session);
        });
    }

    [Fact]
    public void ANativeDomainsRendererKindsLoadFromModuleDataAndDrawTheScene()
    {
        // A campaign whose vault names a native area kind and whose shrine prop is a model drawn by a native figure kind.
        using TempModules modules = new();
        string tale = Path.Combine(modules.Root, "strata");
        Directory.CreateDirectory(Path.Combine(tale, "models"));
        File.Copy(Sentinel, Path.Combine(tale, "models", "totem.glb"));
        File.Copy(Path.Combine(Rules.FixturesRoot, "test-delve", "characters.json"), Path.Combine(tale, "characters.json"));
        modules.Write("strata/module.json", """
            { "format": 1, "id": "strata", "kind": "campaign", "version": "0.1.0", "title": "Strata",
              "requires": [ { "id": "wizardry-rules", "version": "^0.1.0" }, { "id": "test-rig-art", "version": "^0.1.0" } ], "provenance": "Test fixture." }
            """);
        modules.Write("strata/campaign.json", """
            [
              { "type": "campaign", "id": "strata", "name": "Strata", "start": { "area": "vault", "entry": "in" }, "party": { "min": 1, "max": 4 }, "starting_party": ["roland"] },
              { "type": "asset", "id": "totem", "media": "model", "file": "models/totem.glb", "figure": { "kind": "test_totem", "height": 1 } },
              { "type": "area", "id": "vault", "name": "Vault", "renderer": "test_strata", "map": ["+--+--+", "|     |", "+--+--+"],
                "cells": [ { "at": [1, 0], "prop": { "sprite": "totem" } } ],
                "entries": { "in": { "at": [0, 0], "facing": "east" } } }
            ]
            """);
        string[] search = Rules.TestSearchPaths;

        // Without the domain, neither kind exists; with it, both load.
        Assert.Equal(
            [("area.renderer", "$[2].renderer"), ("asset.figure", "$[1].figure.kind")],
            ModuleLoader.Load(tale, search).Diagnostics.Select(d => (d.Rule, d.JsonPath!)).Order());
        DomainRegistry domains = TalesDomains.Build([new StrataDomain()]);
        Assert.Empty(ModuleLoader.Load(tale, search, domains: domains).Diagnostics);

        // The host registers a renderer for each declared kind, and the scene refuses renderers that don't match the domains.
        List<string> drawn = [];
        RendererRegistry renderers = GameRenderers.BuiltIn();
        renderers.AddArea("test_strata", services => new StrataAreaRenderer(services, drawn));
        renderers.AddFigure("test_totem", services => new TotemFigureRenderer(services, drawn));
        renderers.CheckAgainst(domains);
        InvalidOperationException undrawn = Assert.Throws<InvalidOperationException>(() => GameRenderers.BuiltIn().CheckAgainst(domains));
        Assert.Contains("area renderer kind 'test_strata', but no renderer", undrawn.Message, StringComparison.Ordinal);
        Assert.Contains("figure renderer kind 'test_totem', but no renderer", undrawn.Message, StringComparison.Ordinal);
        InvalidOperationException undeclared = Assert.Throws<InvalidOperationException>(() => renderers.CheckAgainst(TalesDomains.Default));
        Assert.Contains("'test_strata', which is neither built in nor declared", undeclared.Message, StringComparison.Ordinal);

        List<string> containers = new[] { Path.Combine(ModulesRoot, "wizardry-rules"), Path.Combine(Rules.FixturesRoot, "test-rig-art"), tale }
            .Select(directory =>
            {
                string rpak = Path.Combine(modules.Root, $"{Path.GetFileName(directory)}.rpak");
                Assert.Null(ContentPacker.Pack(directory, rpak));
                return rpak;
            })
            .ToList();
        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions
        {
            Content = new Dictionary<string, ReadOnlyMemory<byte>>
            {
                ["vdtm.wgsl"] = File.ReadAllBytes(Path.Combine(Rules.GameContentRoot, "vdtm.wgsl")),
            },
        });
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList(), domains: domains);
            Assert.Throws<InvalidOperationException>(() => new SceneView(engine, library));

            GameSession session = new(library);
            session.Refresh();
            CampaignChoice strata = Assert.Single(session.Campaigns, c => c.Id == "strata");
            GameCommands.Run(session, engine, JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = strata.Bundle, seed = "1" })).RootElement);
            GameCommands.Run(session, engine, JsonDocument.Parse("""{ "action": "begin" }""").RootElement);
            Assert.Equal("strata:vault", session.Runner!.State.Area.QualifiedId);

            using SceneView view = new(engine, library, renderers);
            view.Show(session);
            Assert.Equal(["area strata:vault", "figure strata:totem"], drawn.Order());
        });
    }

    /// <summary>A native domain declaring one area kind and one figure kind, as a domain baked into Tales would.</summary>
    private sealed class StrataDomain : ITalesDomain
    {
        public string Id => "strata";

        public string Description => "Test renderer kinds.";

        public void Register(DomainRegistration domain)
        {
            domain.RendererKind(new RendererKind("test_strata", RendererSubject.Area, "Edge walls, drawn by a test domain."));
            domain.RendererKind(new RendererKind("test_totem", RendererSubject.Figure, "A box standing in for a model."));
        }
    }

    /// <summary>The test domain's area renderer: edge walls, noting each area it shows.</summary>
    private sealed class StrataAreaRenderer(SceneServices services, List<string> drawn) : IAreaRenderer
    {
        private readonly EdgeWallAreaRenderer _walls = new(services);

        public string Kind => "test_strata";

        public AreaLayout Show(AreaScene scene, SceneFacts facts)
        {
            drawn.Add($"area {scene.Area.QualifiedId}");
            return _walls.Show(scene, facts);
        }

        public bool Tick(PlaybackFrames frames) => _walls.Tick(frames);

        public void Leave() => _walls.Leave();

        public void ReleaseRetired() => _walls.ReleaseRetired();

        public void Dispose() => _walls.Dispose();
    }

    /// <summary>The test domain's figure renderer: a box, noting each asset it draws.</summary>
    private sealed class TotemFigureRenderer(SceneServices services, List<string> drawn) : IFigureRenderer
    {
        public string Kind => "test_totem";

        public IFigure? Create(FigureRequest request)
        {
            drawn.Add($"figure {request.Asset.QualifiedId}");
            return new BoxFigure(services.Engine.Graphics, services.Ids.Objects.Take(), new Color(0.6f, 0.5f, 0.3f, 1), new Vector3(0.4f, 1f, 0.4f));
        }
    }
}
