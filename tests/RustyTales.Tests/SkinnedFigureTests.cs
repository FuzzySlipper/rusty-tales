using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Game;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;

namespace RustyTales.Tests;

/// <summary>What every skinned figure does the same, whichever way its mesh was made (#12083).</summary>
public sealed class SkinnedFigureTests
{
    [Fact]
    public void AFigureKeepsItsClipHiddenPartsAndHitFlashWhenItsBodyChanges()
    {
        using TempModules scratch = new();
        string art = Path.Combine(Rules.RepositoryRoot, "modules", "wizardry-art");
        string container = EngineContentTests.Pack(art, scratch);
        using EngineTestHost host = EngineTestHost.Create();
        RiggedGlbArt? model = null;
        Dresser? figure = null;
        List<IDisposable> retired = [];

        void Publish(IEngineContext engine)
        {
            SceneFacts scene = new();
            figure!.Emit(true, scene);
            engine.Graphics.PublishChanges(new AppearanceChangesRequest(scene.Appearances.ToArray(), Array.Empty<ulong>(), Array.Empty<MeshJointAttachment>()));
        }

        float HandScale(IEngineContext engine)
        {
            AnimationJointPoseResult pose = engine.Animation.ReadJointPose(figure!.AnimationInstance!);
            Assert.True(pose.Reported);
            return pose.Joints.Span[figure.Socket("hand_r")!.JointIndex].Model.Scale.Length();
        }

        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => [ProductContentBundle.OpenContainer(engine.Content, container)]);
            using ProductContentBundle bundle = ProductContentBundle.OpenContainer(engine.Content, container);
            Definition sentinel = ModuleLoader.Load(art, []).Rules!.OfType(DefinitionTypes.Asset).Single(definition => definition.QualifiedId == "wizardry-art:clockwork_sentinel");
            model = RiggedGlbArt.Load(engine, library, new BundleModuleSource(bundle), sentinel);
            figure = new Dresser(engine.Animation, model!, 1);
            figure.Play("walk");
            figure.SetHiddenParts(["hand_r"]);
            figure.SetHitFlash(true);
            Publish(engine);
        });
        host.Call(engine =>
        {
            Assert.Equal(0f, HandScale(engine), 3);
            figure!.Change(retired);
            Publish(engine);
        });
        host.Call(engine =>
        {
            Assert.Equal(0f, HandScale(engine), 3);
            Assert.Equal(model!.Model.Clips["walk"], figure!.Clip);
            Assert.True(figure.IsHitFlashing);
            figure.SetHiddenParts([]);
            figure.SetHitFlash(false);
            Publish(engine);
        });
        host.Call(engine =>
        {
            Assert.True(HandScale(engine) > 0.5f);
            engine.Graphics.PublishChanges(new AppearanceChangesRequest(Array.Empty<AppearanceFact>(), figure!.Objects.ToArray(), Array.Empty<MeshJointAttachment>()));
            figure.Retire(retired);
            retired.ForEach(handle => handle.Dispose());
            model!.Dispose();
        });
    }

    /// <summary>A figure that changes onto a body of the same rig, as a wardrobe change does.</summary>
    private sealed class Dresser(IAnimationService animation, RiggedGlbArt art, ulong objectId) : SkinnedFigure(animation, art.Model, art.Body, objectId)
    {
        public override string Kind => "dresser";

        public void Change(List<IDisposable> retired) => ChangeBody(Body, retired);
    }
}
