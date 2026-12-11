using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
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

public sealed class SocketAttachmentsTests
{
    private static readonly string RepoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    [Fact]
    public void AttachmentDefinitionValidatesConstraintsAndItemBindings()
    {
        using TempModules scratch = new();
        scratch.Module("att-rules", "ruleset");
        scratch.Write("att-rules/rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20 },
              { "type": "track", "id": "hp", "name": "Hit points", "max": "10", "min": "0" },
              { "type": "item", "id": "sword", "name": "Sword", "kind": "weapon", "cost": 10, "currency": "gp", "weight": 2 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "attachment", "id": "illegal_att", "socket": "hand_r", "mesh": "bad.glb" }
            ]
            """);

        string artPath = scratch.Module("att-art", "assets");
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(artPath, "blade.png"));
        File.WriteAllText(Path.Combine(artPath, "not_a_glb.glb"), "NOT_GLTF");
        scratch.Write("att-art/att.json", """
            [
              { "type": "asset", "id": "blade_img", "media": "image", "file": "blade.png" },
              { "type": "fx", "id": "glow", "lights": [ { "color": "#ffaa44" } ] },
              { "type": "attachment", "id": "good_sword", "socket": "hand_r", "sprite": "blade_img", "height": 0.5, "pivot": [0.5, 0.2], "offset": [0, 0, 0], "rotation": [0, 0, -20], "scale": 1.0, "fx": "glow" },
              { "type": "attachment", "id": "bad_att", "socket": "Bad Socket!", "sprite": "blade_img", "mesh": "not_a_glb.glb", "height": -1, "scale": 0, "pivot": [2, -1], "tint": "red" }
            ]
            """);

        string campPath = scratch.Module("att-camp", "campaign", requires: $"{TempModules.Require("att-rules", "*")}, {TempModules.Require("att-art", "*")}");
        scratch.Write("att-camp/camp.json", """
            [
              { "type": "figure", "id": "bad_both", "item": "att-rules:sword", "attachment": "att-art:good_sword", "attachments": { "hand_r": "att-art:good_sword" } },
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              { "type": "campaign", "id": "main", "name": "Main", "start": { "area": "hall", "entry": "start" }, "party": { "min": 1, "max": 4 } }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(campPath, [scratch.Root]);
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "attachment.module");
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "attachment.socket");
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "attachment.media");
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "attachment.mesh");
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "attachment.height");
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "attachment.scale");
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "attachment.pivot");
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "attachment.tint");
        Assert.Contains(loaded.Diagnostics, d => d.Rule == "figure.attachment");
        Assert.NotNull(DefinitionTypes.Find("attachment"));
    }

    [Fact]
    public void CliAndModuleGraphInspectAndNudgeAttachments()
    {
        string modulesRoot = Path.Combine(RepoRoot, "modules");
        ModuleSet set = ModuleLoader.Load(Path.Combine(modulesRoot, "wizardry-delve"), [modulesRoot]);
        Assert.Empty(set.Diagnostics);

        ModuleGraph graph = ModuleGraphBuilder.Build(set);
        Assert.NotNull(graph.Attachments);
        Assert.Contains(graph.Attachments!, a => a.Id == "wizardry-art:broadsword_att" && a.Socket == "hand_r" && a.UsedBy.Count > 0);
        Assert.Contains(graph.Attachments!, a => a.Id == "wizardry-art:kite_shield_att" && a.Socket == "hand_l");
        Assert.Contains(graph.Attachments!, a => a.Id == "wizardry-art:iron_sword_glb" && a.MediaKind == "mesh");

        // CLI list --json
        StringWriter listOut = new();
        Assert.Equal(0, TalesCli.Run(["attachment", "list", Path.Combine(modulesRoot, "wizardry-delve"), "--json"], listOut, RepoRoot));
        using JsonDocument listDoc = JsonDocument.Parse(listOut.ToString());
        Assert.True(listDoc.RootElement.GetProperty("count").GetInt32() >= 6);

        // Scratch nudge test via CLI
        using TempModules scratch = new();
        string artPath = scratch.Module("nudge-art", "assets");
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(artPath, "sword.png"));
        scratch.Write("nudge-art/att.json", """
            [
              { "type": "asset", "id": "sword_img", "media": "image", "file": "sword.png" },
              { "type": "attachment", "id": "sword_att", "socket": "hand_r", "sprite": "sword_img", "offset": [0, 0, 0], "rotation": [0, 0, 0], "scale": 1.0 }
            ]
            """);

        StringWriter nudgeOut = new();
        Assert.Equal(0, TalesCli.Run(
            ["attachment", "nudge", artPath, "sword_att", "--offset", "0.05,0.1,-0.02", "--rotation", "5,10,-25", "--scale", "1.2", "--json"],
            nudgeOut,
            RepoRoot));
        using JsonDocument nudgeDoc = JsonDocument.Parse(nudgeOut.ToString());
        Assert.True(nudgeDoc.RootElement.GetProperty("ok").GetBoolean());
        JsonElement attEl = nudgeDoc.RootElement.GetProperty("attachment");
        Assert.Equal(0.05, attEl.GetProperty("offset")[0].GetDouble(), 4);
        Assert.Equal(-25.0, attEl.GetProperty("rotation")[2].GetDouble(), 4);
        Assert.Equal(1.2, attEl.GetProperty("scale").GetDouble(), 4);
    }

    [Fact]
    public void PaperdollCombatAndVdtmMountAttachmentsAndEnchantFx()
    {
        string modulesRoot = Path.Combine(RepoRoot, "modules");
        using TempModules scratch = new();
        List<string> containers = new[] { "wizardry-rules", "wizardry-art", "wizardry-delve" }
            .Select(id =>
            {
                string rpak = Path.Combine(scratch.Root, $"{id}.rpak");
                Assert.Null(ContentPacker.Pack(Path.Combine(modulesRoot, id), rpak));
                return rpak;
            })
            .ToList();

        ModuleSet? activeSet = null;
        RuleSet? rules = null;
        using (EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions
        {
            Content = new Dictionary<string, ReadOnlyMemory<byte>>
            {
                ["vdtm.wgsl"] = File.ReadAllBytes(Path.Combine(modulesRoot, "vdtm.wgsl")),
            },
        }))
        {
            host.Call(engine =>
            {
                ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
                GameSession session = new(library);
                session.Refresh();
                using SceneView view = new(engine, library);

                CampaignChoice delve = Assert.Single(session.Campaigns, c => c.Id == "wizardry-delve");
                Run(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = delve.Bundle, seed = "1" }));
                Run(session, engine, """{ "action": "begin" }""");
                Assert.Equal(Screen.Play, session.Screen);
                activeSet = session.Set!;
                rules = activeSet.Rules!;

                // 1. Open Roland's Paperdoll: starts with Gothic Broadsword (no enchant FX).
                session.ShowInventory(0);
                view.Show(session);
                Assert.Empty(engine.Presentation.Read().ParticleDiagnostics.ToArray());
                Assert.Equal(0u, engine.Presentation.Read().ActiveEmitters);

                // 2. Equip Iron Kite Shield (hand_l) and swap Broadsword -> Enchanted Sanctified Mace (hand_r + holy_enchant FX).
                session.Execute(engine, "equip 1 kite_shield");
                session.Execute(engine, "unequip 1 broadsword");
                session.Execute(engine, "equip 1 war_mace");
                FigureDress? dress = CharacterFigure.Dress(rules, session.Runner!.State.Party[0]);
                Assert.NotNull(dress);
                Assert.Contains(dress!.MountedAttachments, a => a.Socket == "hand_r" && a.Attachment.Id == "war_mace_att" && a.FxOverride?.Id == "holy_enchant");
                Assert.Contains(dress.MountedAttachments, a => a.Socket == "hand_l" && a.Attachment.Id == "kite_shield_att");

                view.Show(session);
                PresentationFactsResult paperdollFx = engine.Presentation.Read();
                Assert.Empty(paperdollFx.ParticleDiagnostics.ToArray());
                Assert.True(paperdollFx.ActiveEmitters >= 1u, $"Expected enchanted mace emitter in Paperdoll, got {paperdollFx.ActiveEmitters}.");

                // 3. Enter side_view combat so Roland (with enchanted mace + shield) stands on stage alongside Seraphina (mace) & Malakor (runed staff).
                session.ShowInventory(null);
                session.CombatPresentationOverride = "side_view";
                Definition patrol = rules.OfType(DefinitionTypes.Event).First(e => e.Id == "catacomb_patrol_event" || e.Json.TryGetProperty("encounter", out _));
                Assert.True(session.TriggerEvent(engine, patrol));
                Assert.Equal(Screen.Combat, session.Screen);

                view.Show(session);
                PresentationFactsResult combatFx = engine.Presentation.Read();
                Assert.Empty(combatFx.ParticleDiagnostics.ToArray());
                Assert.True(combatFx.ActiveEmitters >= 2u, $"Expected enchanted party weapon emitters in CombatScene, got {combatFx.ActiveEmitters}.");

                session.Quit();
                view.Show(session);
            });
        }

        // 4. Verify static 3D GLB mesh + blade_flame FX mounts natively onto a VDTM skeleton (bone_guard) via MeshJointAttachment.
        using EngineTestHost vdtmHost = EngineTestHost.Create(new EngineTestHostOptions
        {
            Content = new Dictionary<string, ReadOnlyMemory<byte>>
            {
                ["vdtm.wgsl"] = File.ReadAllBytes(Path.Combine(modulesRoot, "vdtm.wgsl")),
            },
        });
        vdtmHost.Call(vdtmEngine =>
        {
            ModuleLibrary vdtmLibrary = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(vdtmEngine.Content, path)).ToList());
            Definition boneGuardSheet = rules!.OfType(DefinitionTypes.Asset).Single(a => a.Id == "bone_guard");
            Definition glbSwordAtt = rules.OfType(DefinitionTypes.Attachment).Single(a => a.Id == "iron_sword_glb");
            Definition swordItem = rules.OfType(DefinitionTypes.Item).Single(i => i.Id == "broadsword");
            ModuleSource artSource = activeSet!.LoadOrder.Single(m => m.Manifest.Id == "wizardry-art").Manifest.Source;
            VdtmShader vdtmShader = VdtmShader.Load(vdtmEngine.Graphics);
            VdtmArt vdtmArt = VdtmArt.Load(vdtmEngine, vdtmLibrary, artSource, vdtmShader, boneGuardSheet, boneGuardSheet.Json.GetProperty("vdtm").GetString()!)!;
            SceneIds ids = new();
            VdtmFigure vdtmFigure = vdtmArt.CreateFigure(ids.Objects.Take(), ids.Objects.Take(), new Dictionary<string, int>());
            EnvironmentalFx fxTex = new(vdtmEngine, ids);
            AttachmentHost attHost = new(vdtmEngine, vdtmLibrary, fxTex, (_, _) => null);
            SocketAttachments vdtmAtts = new(attHost, ids);
            vdtmAtts.Sync(rules, activeSet, [new EquippedAttachment("hand_r", glbSwordAtt, swordItem)]);
            List<AppearanceFact> vdtmFacts = [];
            List<MeshJointAttachment> vdtmJoints = [];
            vdtmFigure.EmitFacts(vdtmArt.PlacementFor(System.Numerics.Vector3.Zero, 1.0f, 0f), true, vdtmFacts);
            vdtmAtts.EmitFacts(vdtmFigure, null, vdtmArt.PlacementFor(System.Numerics.Vector3.Zero, 1.0f, 0f), true, true, vdtmFacts, vdtmJoints);
            MeshJointAttachment swordJoint = Assert.Single(vdtmJoints, j => j.Joint == "forearm_r");
            Assert.Contains(vdtmFacts, fact => fact.ObjectId == swordJoint.ChildObjectId && fact.HasParentObject && fact.ParentObjectId == vdtmFigure.PrimaryObjectId);
            vdtmEngine.Graphics.PublishChanges(new AppearanceChangesRequest(vdtmFacts.ToArray(), Array.Empty<ulong>(), vdtmJoints.ToArray()));
            Assert.Empty(vdtmEngine.Presentation.Read().ParticleDiagnostics.ToArray());

            // Cleanly detach VDTM test objects before disposing handles.
            vdtmEngine.Graphics.PublishChanges(new AppearanceChangesRequest(Array.Empty<AppearanceFact>(), vdtmFacts.Select(fact => fact.ObjectId).ToArray(), Array.Empty<MeshJointAttachment>()));
            vdtmAtts.Dispose();
            fxTex.Dispose();
            foreach (IDisposable handle in vdtmFigure.RetireAndReleaseInstances())
            {
                handle.Dispose();
            }

            vdtmArt.Dispose();
            vdtmShader.Dispose();
        });
    }

    private static void Run(GameSession session, IEngineContext engine, string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        GameCommands.Run(session, engine, doc.RootElement);
    }
}
