using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Persistence;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using Xunit;

namespace RustyTales.Tests;

/// <summary>Focused regressions for #11609: BodyAnchor elevation, TacticalFigures ordering/FX/tweens/1-cell shots, SceneView retirement, cross-seed cache keys, and cursorMode.</summary>
public sealed class PresentationFollowupTests
{
    private static string ModulesRoot => Path.Combine(Rules.RepositoryRoot, "modules");

    [Fact]
    public void BodyAnchor_PreservesGroundElevation_ForBoxAndBillboardFigures()
    {
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            BoxFigure box = new(engine.Graphics, 1001, new Color(1f, 1f, 1f, 1f), new Vector3(0.4f, 0.8f, 0.4f));
            box.Place(new FigurePose(new Vector3(2f, 3.5f, 4f), 0f, true));

            Vector3 chest = box.Anchor(null);
            Vector3 hand = box.Anchor("hand_r");
            Vector3 head = box.Anchor("head");

            Assert.Equal(2f, chest.X, 3);
            Assert.Equal(3.5f + (0.8f * 0.55f), chest.Y, 3);
            Assert.Equal(4.02f, chest.Z, 3);
            Assert.Equal(3.5f + (0.8f * 0.56f), hand.Y, 3);
            Assert.Equal(3.5f + (0.8f * 0.86f), head.Y, 3);

            List<IDisposable> retired = [];
            box.Retire(retired);
            foreach (IDisposable item in retired)
            {
                item.Dispose();
            }
        });
    }

    [Fact]
    public void TacticalFigures_PlacesBeforeFx_PreservesFxOnActionDone_CancelsLungesOnClear_AndOrientsOneCellShots()
    {
        using TempModules scratch = new();
        // Build a minimal tactical fixture with a short-phase cue (windup fx + lunge, 0ms recovery) and an adjacent enemy at [1, 0].
        RealTimeClockTests.WriteFixture(
            scratch.Root,
            campaignExtra: """ "clock": { "mode": "real_time" }, "formation": "phased-rules:rows2" """,
            archer: true);

        string rulesPath = Path.Combine(scratch.Root, "phased-rules", "rules.json");
        JsonArray rulesDefs = JsonNode.Parse(File.ReadAllText(rulesPath))!.AsArray();
        rulesDefs.Add(JsonNode.Parse("""
        {
          "type": "timed_action",
          "id": "quick_jab",
          "name": "Quick Jab",
          "windup_ms": "20",
          "commit_ms": "0",
          "effect_ms": "0",
          "recovery_ms": "0",
          "interruptible": ["windup"]
        }
        """)!);
        JsonObject archerBody = rulesDefs.OfType<JsonObject>().Single(d => (string?)d["type"] == "body" && (string?)d["id"] == "archer");
        archerBody["actions"]!.AsArray().Add("quick_jab");
        File.WriteAllText(rulesPath, rulesDefs.ToJsonString());

        string artPath = Path.Combine(scratch.Root, "phased-art", "assets.json");
        JsonArray artDefs = JsonNode.Parse(File.ReadAllText(artPath))!.AsArray();
        artDefs.Add(JsonNode.Parse("""
        {
          "type": "fx",
          "id": "jab_flash",
          "name": "Jab Flash",
          "duration": 0.4,
          "lights": [ { "color": "#ffcc33", "intensity": 2.0, "range": 3.0 } ]
        }
        """)!);
        File.WriteAllText(artPath, artDefs.ToJsonString());

        string campPath = Path.Combine(scratch.Root, "phased-camp", "campaign.json");
        JsonArray campDefs = JsonNode.Parse(File.ReadAllText(campPath))!.AsArray();
        JsonObject tacticsDef = campDefs.OfType<JsonObject>().Single(d => (string?)d["type"] == "tactics");
        JsonObject archerPlacement = tacticsDef["bodies"]!.AsArray().OfType<JsonObject>().Single(b => (string?)b["id"] == "skel_archer");
        archerPlacement["control"] = "player";
        archerPlacement.Remove("behavior");
        campDefs.Add(JsonNode.Parse("""
        {
          "type": "fx_cue",
          "id": "jab_cue",
          "timed_action": "phased-rules:quick_jab",
          "windup": { "fx": "phased-art:jab_flash", "lunge": 0.25 }
        }
        """)!);
        File.WriteAllText(campPath, campDefs.ToJsonString());

        List<string> packs = new[] { "phased-rules", "phased-art", "phased-camp" }
            .Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;
            Run(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "42" }));

            SceneIds ids = new();
            SceneArt art = new(engine, library);
            SceneServices services = new(engine, ids, art);
            SceneRenderers renderers = GameRenderers.BuiltIn().Open(services);
            using EnvironmentalFx envFx = new(engine, ids);
            using CombatChoreography fx = new(engine, ids, envFx, art.TextureFor);
            using Appearance shotLook = engine.Graphics.CreatePrimitive(new PrimitiveAppearanceRequest(PrimitiveGeometry.Cube, false, new Color(1f, 1f, 0f, 1f)));
            using TacticalFigures tactical = new(engine, ids, renderers, fx, (_, _) => { }, shotLook, shotLook);

            CampaignRunner runner = session.Runner!;
            Definition area = runner.State.Area;
            AreaScene areaScene = GameAreaScene.Create(session.Rules!, session.Set!, runner, area, AreaViewMode.FirstPerson, false, runner.Lighting.EvaluateLighting(area));

            // 1. Place-before-FX on initial spawn with elevated ground Y = 2.5f + ActionPhaseFact in the very first Show().
            List<PlayFact> startNews = runner.Execute("act quick_jab skel_archer", DeterministicRandom.Shared);
            Assert.Contains(startNews, f => f is ActionPhaseFact);

            tactical.Show(areaScene, startNews, (_, _) => 2.5f, new Vector3(0.5f, 3.0f, 0.5f), Vector3.UnitX);
            SceneFacts emitted = new([], []);
            tactical.Emit(emitted);
            engine.Graphics.PublishChanges(new AppearanceChangesRequest(emitted.Appearances.ToArray(), Array.Empty<ulong>(), Array.Empty<MeshJointAttachment>()));
            tactical.StartTweens();

            IFigure archerFig = tactical.FigureOf("skel_archer")!;
            Assert.Equal(3.5f, archerFig.Placement.Translation.X, 2);
            Assert.True(archerFig.Anchor(null).Y > 2.5f, $"Expected elevated anchor > 2.5f, got {archerFig.Anchor(null).Y}");
            Assert.True(tactical.FxShowing.Playing >= 1);
            TweenReadout lunge = Assert.Single(tactical.Started, t => archerFig.Objects.Contains(t.ObjectId));
            Assert.Equal(TweenState.Playing, engine.Tween.Read(lunge.Tween).State);

            // 2. Normal completion (ActionDoneFact) detaches tracking WITHOUT stopping the playing FX or cancelling the lunge tween.
            List<PlayFact> doneNews = runner.Advance(40, DeterministicRandom.Shared);
            Assert.Contains(doneNews, f => f is ActionDoneFact);
            tactical.Show(areaScene, doneNews, (_, _) => 2.5f, new Vector3(0.5f, 3.0f, 0.5f), Vector3.UnitX);
            Assert.True(tactical.FxShowing.Playing >= 1, "ActionDoneFact must not kill playing phase FX.");
            Assert.Equal(TweenState.Playing, engine.Tween.Read(lunge.Tween).State);

            // 3. Clear() cancels any still-playing lunge tweens instead of leaking active TweenHandles.
            List<PlayFact> againNews = runner.Execute("act quick_jab skel_archer", DeterministicRandom.Shared);
            tactical.Show(areaScene, againNews, (_, _) => 2.5f, new Vector3(0.5f, 3.0f, 0.5f), Vector3.UnitX);
            tactical.StartTweens();
            TweenReadout lunge2 = Assert.Single(tactical.Started, t => archerFig.Objects.Contains(t.ObjectId));
            Assert.Equal(TweenState.Playing, engine.Tween.Read(lunge2.Tween).State);
            tactical.Clear();
            Assert.Equal(TweenState.Ended, engine.Tween.Read(lunge2.Tween).State);

            // 4. 1-cell projectile shot from (0,0) to (1,0) has non-zero flight offset and faces east (+X), not degenerate (0,0,0) facing +Z.
            TacticsState tacticsState = TacticsDomain.StateOf(runner.State.Domains);
            tacticsState.Projectiles.Add(new Projectile
            {
                Id = 99,
                Area = area.QualifiedId,
                Body = "party",
                Actor = "Alden",
                Source = "phased-rules:loose",
                FromX = 0,
                FromY = 0,
                Path = [(1, 0)],
                CellMs = 100,
                StartMs = runner.State.Clock.ElapsedMs,
            });

            tactical.Show(areaScene, [], (_, _) => 0f, new Vector3(0.5f, 0.5f, 0.5f), Vector3.UnitX);
            SceneFacts shotScene = new([], []);
            tactical.Emit(shotScene);
            // The shot appearance is at (1.25, 0.5, 0.5) facing east (+PI/2 around Y), with tween starting from (0.75, 0.5, 0.5).
            AppearanceFact shotFact = Assert.Single(shotScene.Appearances, a => a.Appearance == shotLook);
            Assert.Equal(1.25f, shotFact.Transform.Translation.X, 3);
            Assert.Equal(0.5f, shotFact.Transform.Translation.Z, 3);
            Vector3 shotForward = Vector3.Transform(Vector3.UnitZ, shotFact.Transform.Rotation);
            Assert.True(shotForward.X > 0.99f, $"Expected east-facing shot (+X), got {shotForward}");
            engine.Graphics.PublishChanges(new AppearanceChangesRequest(shotScene.Appearances.ToArray(), Array.Empty<ulong>(), Array.Empty<MeshJointAttachment>()));
            tactical.StartTweens();
            TweenReadout shotTween = Assert.Single(tactical.Started, t => t.ObjectId == shotFact.ObjectId);
            Assert.Equal(TweenState.Playing, engine.Tween.Read(shotTween.Tween).State);

            engine.Graphics.PublishChanges(new AppearanceChangesRequest(
                Array.Empty<AppearanceFact>(),
                emitted.Appearances.Select(a => a.ObjectId).Concat(shotScene.Appearances.Select(a => a.ObjectId)).Distinct().ToArray(),
                Array.Empty<MeshJointAttachment>()));
            tactical.Clear();
            tactical.ReleaseRetired();
            renderers.Dispose();
            art.Dispose();
        });
    }

    [Fact]
    public void SceneView_RetiresAreaRendererAndFigures_AcrossFxPreviewCombatAndTitle()
    {
        using TempModules scratch = new();
        List<string> containers = new[] { "classic", "placeholder-art", "sample-crypt" }
            .Select(id => EngineContentTests.Pack(Path.Combine(ModulesRoot, id), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("sample-crypt", "3").Succeeded);

            using SceneView view = new(engine, library);
            view.Show(session);

            // Enter FX preview: must leave area renderer and retire area figures cleanly.
            Definition fx = session.Rules!.OfType(DefinitionTypes.Fx).First();
            view.FxPreview.SetPreview(fx.Json.GetRawText(), "dungeon_cell", 0f, 1f, session.Set);
            view.Show(session);
            Assert.True(view.FxPreview.IsActive);

            // Exit FX preview back to Play: must rebuild area cleanly without ObjectId conflicts.
            view.FxPreview.Clear();
            view.Show(session);

            // Enter Combat and then return to Title: must retire area figures cleanly across transitions.
            Assert.True(debug.Event("guards").Succeeded);
            Assert.Equal(Screen.Combat, session.Screen);
            view.Show(session);

            session.Quit();
            view.Show(session);
        });
    }

    [Fact]
    public void AreaBuildKey_DistinguishesDifferentSeedsAndReloadedAssetModules()
    {
        using TempModules scratch = new();
        RealTimeClockTests.WriteFixture(scratch.Root, campaignExtra: """ "clock": { "mode": "stepped" } """, archer: false);

        ModuleSet set1 = ModuleLoader.Load(Path.Combine(scratch.Root, "phased-camp"), [scratch.Root]);
        Assert.True(set1.IsValid, string.Join('\n', set1.Diagnostics));
        Definition camp1 = set1.Rules!.OfType(DefinitionTypes.Campaign).Single();

        CampaignRunner seedA = new(set1.Rules, CampaignRunner.NewState(set1.Rules, camp1, CampaignRunner.StartingParty(set1.Rules, camp1)!, 11UL));
        CampaignRunner seedB = new(set1.Rules, CampaignRunner.NewState(set1.Rules, camp1, CampaignRunner.StartingParty(set1.Rules, camp1)!, 22UL));

        // Same session + same area across frames keeps identical cache keys.
        Assert.Equal(
            AreaBuildKey.AreaIdentity(set1, seedA, seedA.State.Area),
            AreaBuildKey.AreaIdentity(set1, seedA, seedA.State.Area));
        Assert.Equal(
            AreaBuildKey.Of(set1, seedA, seedA.State.Area),
            AreaBuildKey.Of(set1, seedA, seedA.State.Area));

        // Different campaign seeds must never alias even for the same area QualifiedId.
        Assert.NotEqual(
            AreaBuildKey.AreaIdentity(set1, seedA, seedA.State.Area),
            AreaBuildKey.AreaIdentity(set1, seedB, seedB.State.Area));
        Assert.NotEqual(
            AreaBuildKey.Of(set1, seedA, seedA.State.Area),
            AreaBuildKey.Of(set1, seedB, seedB.State.Area));

        // Reloading the separate art module in a fresh ModuleSet changes the area identity even when campaign files are untouched.
        ModuleSet set2 = ModuleLoader.Load(Path.Combine(scratch.Root, "phased-camp"), [scratch.Root]);
        Definition camp2 = set2.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner seedA2 = new(set2.Rules, CampaignRunner.NewState(set2.Rules, camp2, CampaignRunner.StartingParty(set2.Rules, camp2)!, 11UL));
        Assert.NotEqual(
            AreaBuildKey.AreaIdentity(set1, seedA, seedA.State.Area),
            AreaBuildKey.AreaIdentity(set2, seedA2, seedA2.State.Area));
    }

    [Fact]
    public void SessionProjection_KeepsCursorModeUnlockedOnPartyScreen_AndConfinedDuringPlay()
    {
        using TempModules scratch = new();
        string campCopy = Path.Combine(scratch.Root, "sample-crypt");
        CampaignTests.Copy(Path.Combine(ModulesRoot, "sample-crypt"), campCopy);
        string campFile = Path.Combine(campCopy, "campaign.json");
        JsonNode root = JsonNode.Parse(File.ReadAllText(campFile))!;
        JsonObject campDef = root is JsonArray arr
            ? arr.OfType<JsonObject>().Single(d => (string?)d["type"] == "campaign")
            : root.AsObject();
        campDef["rendering"] = JsonNode.Parse("""{ "cursor": "confined" }""")!;
        File.WriteAllText(campFile, root.ToJsonString());

        List<string> containers = new[]
        {
            Path.Combine(ModulesRoot, "classic"),
            Path.Combine(ModulesRoot, "placeholder-art"),
            campCopy,
        }.Select(path => EngineContentTests.Pack(path, scratch)).ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = new(new ModuleLibrary(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList()));
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;

            // Open lands on Screen.Party (sample-crypt has no fixed starting_party): cursorMode must stay "unlocked".
            Run(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "3" }));
            Assert.Equal(Screen.Party, session.Screen);
            Assert.Equal("unlocked", SessionProjection.Build(session)["cursorMode"]!.GetValue<string>());

            // Start play: cursorMode switches to the campaign's "confined".
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("sample-crypt", "3").Succeeded);
            Assert.Equal(Screen.Play, session.Screen);
            Assert.Equal("confined", SessionProjection.Build(session)["cursorMode"]!.GetValue<string>());
        });
    }

    private static void Run(GameSession session, IEngineContext engine, string payload)
    {
        using JsonDocument doc = JsonDocument.Parse(payload);
        GameCommands.Run(session, engine, doc.RootElement);
    }
}
