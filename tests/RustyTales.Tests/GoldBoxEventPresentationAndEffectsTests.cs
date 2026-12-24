using System.Text;
using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk.Presentation;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>
/// Focused tests for:
/// - #12266: Resumable campaign event subroutine call/return stack across waits and saves.
/// - #12267: Presentation picture set/clear independent of text and waits.
/// - #12268: Runtime area map/wall-set/view-sheet presentation swap persisted across saves.
/// - #12270: Per-character currency deduction and deterministic random item loss.
/// </summary>
public sealed class GoldBoxEventPresentationAndEffectsTests
{
    private static readonly ITalesRandom Random = DeterministicRandom.Shared;

    [Fact]
    public void EventCallReturnStack_PreservesLifoAcrossMenuWaits_ScriptOps_AndSaveLoad()
    {
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WriteSubroutineFixture(scratch);
        ModuleSet set = LoadCompiled(scratch, campDir, rulesDir);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 7));
        runner.Begin(Random);

        // Start outer -> calls sub_b (push after_a) -> calls sub_c (push after_b) -> opens menu wait!
        List<PlayFact> startFacts = runner.Execute("run-outer", Random);
        string startText = Describe(startFacts);
        Assert.Contains("A-start", startText, StringComparison.Ordinal);
        Assert.Contains("B-start", startText, StringComparison.Ordinal);
        Assert.Contains("C-ask", startText, StringComparison.Ordinal);
        Assert.DoesNotContain("B-after", startText, StringComparison.Ordinal);
        Assert.DoesNotContain("A-after", startText, StringComparison.Ordinal);
        Assert.NotNull(runner.State.PendingMenu);
        Assert.Equal(["camp:after_a", "camp:after_b"], runner.State.CallStack.Select(e => e.QualifiedId).ToArray());

        // Save and reload across the menu wait -> CallStack survives intact!
        byte[] saved = Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set));
        List<ModuleDiagnostic> problems = [];
        CampaignState? reloadedState = SaveFile.Read(saved, "sub.json", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(reloadedState);
        Assert.Equal(["camp:after_a", "camp:after_b"], reloadedState!.CallStack.Select(e => e.QualifiedId).ToArray());

        CampaignRunner resumed = new(rules, reloadedState);
        // Choose menu option 1 (sets trace variable and returns) -> unwinds C -> after_b -> after_a in strict LIFO order!
        List<PlayFact> afterChoice = resumed.Execute("choose 1", Random);
        string resumedText = Describe(afterChoice);
        int idxC = resumedText.IndexOf("C-done", StringComparison.Ordinal);
        int idxB = resumedText.IndexOf("B-after", StringComparison.Ordinal);
        int idxA = resumedText.IndexOf("A-after", StringComparison.Ordinal);
        Assert.True(idxC >= 0 && idxB > idxC && idxA > idxB, $"Expected LIFO order C-done -> B-after -> A-after, got:\n{resumedText}");
        Assert.Empty(resumed.State.CallStack);
        Assert.Equal(Value.Of("C>B>A"), resumed.State.Variables["trace"]);

        // Also verify two successive script `call_event`s across a wait + mid-wait save/load:
        // the second call's continuation must stay queued with its callee instead of pushing onto CallStack early (R12266-1)!
        resumed.State.Variables["trace"] = Value.Of("");
        List<PlayFact> scriptStart = resumed.Execute("script-call-pair", Random);
        Assert.NotNull(resumed.State.PendingMenu);
        Assert.Equal(["camp:after_a"], resumed.State.CallStack.Select(e => e.QualifiedId).ToArray());
        Assert.Single(resumed.State.PendingEvents);
        Assert.Equal("camp:sub_c", resumed.State.PendingEvents[0].Event.QualifiedId);
        Assert.Equal("camp:after_b", resumed.State.PendingEvents[0].ReturnNext?.QualifiedId);

        // Save and reload across the first menu wait: CallStack and queued call pairing both survive!
        byte[] pairSaved = Encoding.UTF8.GetBytes(SaveFile.ToJson(resumed.State, set));
        List<ModuleDiagnostic> pairProblems = [];
        CampaignState? pairReloaded = SaveFile.Read(pairSaved, "sub_pair.json", set, pairProblems);
        Assert.Empty(pairProblems);
        Assert.NotNull(pairReloaded);
        Assert.Equal(["camp:after_a"], pairReloaded!.CallStack.Select(e => e.QualifiedId).ToArray());
        Assert.Single(pairReloaded.PendingEvents);
        Assert.Equal("camp:sub_c", pairReloaded.PendingEvents[0].Event.QualifiedId);
        Assert.Equal("camp:after_b", pairReloaded.PendingEvents[0].ReturnNext?.QualifiedId);

        CampaignRunner pairRunner = new(rules, pairReloaded);
        // First answer unwinds ONLY call 1 (prints A-after, NOT B-after), then activates call 2 (opens menu 2 with after_b on CallStack).
        List<PlayFact> firstAnswer = pairRunner.Execute("choose 1", Random);
        string firstText = Describe(firstAnswer);
        Assert.Contains("C-done", firstText, StringComparison.Ordinal);
        Assert.Contains("A-after", firstText, StringComparison.Ordinal);
        Assert.DoesNotContain("B-after", firstText, StringComparison.Ordinal);
        Assert.NotNull(pairRunner.State.PendingMenu);
        Assert.Equal(["camp:after_b"], pairRunner.State.CallStack.Select(e => e.QualifiedId).ToArray());
        Assert.Empty(pairRunner.State.PendingEvents);

        // Second answer unwinds call 2 (prints B-after, NOT A-after) and empties both CallStack and PendingEvents.
        List<PlayFact> secondAnswer = pairRunner.Execute("choose 1", Random);
        string secondText = Describe(secondAnswer);
        Assert.Contains("C-done", secondText, StringComparison.Ordinal);
        Assert.Contains("B-after", secondText, StringComparison.Ordinal);
        Assert.DoesNotContain("A-after", secondText, StringComparison.Ordinal);
        Assert.Null(pairRunner.State.PendingMenu);
        Assert.Empty(pairRunner.State.CallStack);
        Assert.Empty(pairRunner.State.PendingEvents);

        // R12266-2: Ending the first menu via option 2 ("Leave", NO next event) must still unwind call 1 (A-after)
        // BEFORE activating queued call 2 (sub_c + after_b), even across a mid-wait save/load!
        pairRunner.State.Variables["trace"] = Value.Of("");
        pairRunner.Execute("script-call-pair", Random);
        byte[] leaveSaved = Encoding.UTF8.GetBytes(SaveFile.ToJson(pairRunner.State, set));
        List<ModuleDiagnostic> leaveProblems = [];
        CampaignState? leaveReloaded = SaveFile.Read(leaveSaved, "sub_leave.json", set, leaveProblems);
        Assert.Empty(leaveProblems);
        CampaignRunner leaveRunner = new(rules, leaveReloaded!);

        List<PlayFact> leaveAnswer = leaveRunner.Execute("choose 2", Random);
        string leaveText = Describe(leaveAnswer);
        Assert.Contains("A-after", leaveText, StringComparison.Ordinal);
        Assert.DoesNotContain("B-after", leaveText, StringComparison.Ordinal);
        Assert.NotNull(leaveRunner.State.PendingMenu);
        Assert.Equal(["camp:after_b"], leaveRunner.State.CallStack.Select(e => e.QualifiedId).ToArray());
        Assert.Empty(leaveRunner.State.PendingEvents);

        List<PlayFact> afterLeaveSecond = leaveRunner.Execute("choose 1", Random);
        string afterLeaveText = Describe(afterLeaveSecond);
        Assert.Contains("C-done", afterLeaveText, StringComparison.Ordinal);
        Assert.Contains("B-after", afterLeaveText, StringComparison.Ordinal);
        Assert.DoesNotContain("A-after", afterLeaveText, StringComparison.Ordinal);
        Assert.Null(leaveRunner.State.PendingMenu);
        Assert.Empty(leaveRunner.State.CallStack);
        Assert.Empty(leaveRunner.State.PendingEvents);
    }

    [Fact]
    public void PictureEventAndOp_SetAndClearIndependentOfText_PersistInSaves_AndValidateConflicts()
    {
        // Validation rejects picture events/ops with neither or both picture & clear.
        using TempModules badScratch = new();
        WriteArtModule(badScratch);
        string badRules = WriteBasicRuleset(badScratch);
        string badCamp = WriteModule(
            badScratch,
            "badcamp",
            """
            {
              "format": 1, "id": "badcamp", "title": "Bad Pic", "version": "1.0.0", "kind": "campaign",
              "requires": [{ "id": "rules", "version": "^1.0.0" }, { "id": "art", "version": "^1.0.0" }],
              "provenance": "Test."
            }
            """,
            ("camp.json", """
            [
              { "type": "character", "id": "hero", "name": "Hero", "race": "rules:human", "stats": { "might": "10" }, "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } }, "progression": { "levels": [{ "class": "rules:vanguard", "gain": 10 }] } },
              { "type": "event", "id": "empty_pic", "kind": "picture" },
              { "type": "event", "id": "both_pic", "kind": "picture", "picture": "art:pic_a", "clear": true },
              { "type": "event", "id": "bad_op", "kind": "effect", "operations": [{ "op": "set_picture" }] },
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              { "type": "campaign", "id": "main", "name": "Bad", "start": { "area": "hall", "entry": "start" }, "party": { "min": 1, "max": 1 }, "starting_party": ["hero"] }
            ]
            """));
        ModuleSet badSet = ModuleLoader.Load(badCamp, [badScratch.Root]);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "event.picture");
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "operation.set-picture");

        // Valid flow: picture event sets pic before set->branch with ZERO text/waits, persists across save, and clear restores area view!
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WritePictureAndPresentationFixture(scratch);
        ModuleSet set = LoadCompiled(scratch, campDir, rulesDir);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(Random);
        Assert.Null(runner.State.Picture);

        List<PlayFact> shown = runner.Execute("show-pic-chain", Random);
        Assert.DoesNotContain(shown, f => f is TextFact);
        Assert.Null(runner.State.PendingMenu);
        Assert.Null(runner.State.PendingPrompt);
        Assert.Null(runner.State.PendingCombat);
        Assert.Equal("art:pic_a", runner.State.Picture?.QualifiedId);
        Assert.Equal(Value.Of(1m), runner.State.Variables["flag"]);
        Assert.Contains(shown, f => f is MediaFact m && m.Picture?.QualifiedId == "art:pic_a" && !m.ClearPicture);

        // Save/load preserves shown picture cleanly.
        byte[] saved = Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set));
        List<ModuleDiagnostic> problems = [];
        CampaignState? reloaded = SaveFile.Read(saved, "pic.json", set, problems);
        Assert.Empty(problems);
        Assert.Equal("art:pic_a", reloaded!.Picture?.QualifiedId);

        CampaignRunner resumed = new(rules, reloaded);
        // R12267-3: Route resumed clear through a branch on the saved flag -> pic_clear with zero text/wait, then verify movement succeeds!
        List<PlayFact> cleared = resumed.Execute("clear-pic-branch", Random);
        Assert.DoesNotContain(cleared, f => f is TextFact);
        Assert.Null(resumed.State.PendingMenu);
        Assert.Null(resumed.State.PendingPrompt);
        Assert.Null(resumed.State.PendingCombat);
        Assert.Null(resumed.State.Picture);
        Assert.Contains(cleared, f => f is MediaFact m && m.ClearPicture && m.Describe().Contains("[picture cleared]", StringComparison.Ordinal));
        List<PlayFact> moved = resumed.Execute("east", Random);
        Assert.DoesNotContain(moved, f => f is RefusedFact);
        Assert.Equal((1, 0), (resumed.State.X, resumed.State.Y));

        // Direct script op `set_picture` and inline `apply` op `set_picture` both work cleanly.
        resumed.Execute("script-pic-on", Random);
        Assert.Equal("art:pic_b", resumed.State.Picture?.QualifiedId);

        // R12267-2: Invalid inline set_picture and inline picture event shapes emit script diagnostics and leave State.Picture unchanged!
        List<PlayFact> badInlineEmpty = resumed.Execute("bad-inline-empty", Random);
        Assert.Contains(badInlineEmpty, f => f is ScriptFailedFact);
        Assert.Equal("art:pic_b", resumed.State.Picture?.QualifiedId);

        List<PlayFact> badInlineBoth = resumed.Execute("bad-inline-both", Random);
        Assert.Contains(badInlineBoth, f => f is ScriptFailedFact);
        Assert.Equal("art:pic_b", resumed.State.Picture?.QualifiedId);

        List<PlayFact> badInlineEventBoth = resumed.Execute("bad-inline-event-both", Random);
        Assert.Contains(badInlineEventBoth, f => f is ScriptFailedFact);
        Assert.Equal("art:pic_b", resumed.State.Picture?.QualifiedId);

        resumed.Execute("script-pic-off", Random);
        Assert.Null(resumed.State.Picture);
    }

    [Fact]
    public void PictureClear_CancelsQueuedVideoAndStopsActiveVideo_WhileSubsequentVideoPlays()
    {
        // R12267-1: Video picture -> branch -> picture clear must cancel queued video, clear must stop active video,
        // and a subsequent video picture must still play cleanly.
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WritePictureAndPresentationFixture(scratch);
        string artDir = Path.Combine(scratch.Root, "art");
        _ = LoadCompiled(scratch, campDir, rulesDir);

        string packedDir = Path.Combine(scratch.Root, "packed");
        Directory.CreateDirectory(packedDir);
        List<string> containers = [];
        foreach (string dir in new[] { rulesDir, artDir, campDir })
        {
            string rpak = Path.Combine(packedDir, $"{Path.GetFileName(dir)}.rpak");
            Assert.Null(ContentPacker.Pack(dir, rpak));
            containers.Add(rpak);
        }

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            using GameVideo video = new(engine, library);

            string campaignBundle = Assert.Single(session.Campaigns).Bundle;
            RunGameCommand(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = campaignBundle, seed = "1" }));
            RunGameCommand(session, engine, """{ "action": "begin" }""");
            Assert.Equal(Screen.Play, session.Screen);

            // 1. Chain video picture -> set flag -> branch -> picture clear in ONE command: queued video is cancelled!
            RunGameCommand(session, engine, """{ "action": "play", "command": "video-then-clear" }""");
            Assert.Null(session.Runner!.State.Picture);
            video.Update(session);
            Assert.False(video.Active);
            Assert.False(engine.Video.Read().Active);

            // 2. Subsequent video picture plays cleanly!
            RunGameCommand(session, engine, """{ "action": "play", "command": "video-only" }""");
            Assert.Equal("art:vid_a", session.Runner.State.Picture?.QualifiedId);
            Assert.True(video.Update(session));
            Assert.True(video.Active);
            Assert.True(engine.Video.Read().Active);

            // 3. Clearing the picture while the video is actively playing stops it immediately!
            RunGameCommand(session, engine, """{ "action": "play", "command": "clear-pic-branch" }""");
            Assert.Null(session.Runner.State.Picture);
            Assert.True(video.Update(session));
            Assert.False(video.Active);
            Assert.False(engine.Video.Read().Active);

            // 4. Another subsequent video set still plays after the stop!
            RunGameCommand(session, engine, """{ "action": "play", "command": "video-only" }""");
            Assert.True(video.Update(session));
            Assert.True(video.Active);
            Assert.True(engine.Video.Read().Active);
        });
    }

    [Fact]
    public void AreaPresentationSwap_OverridesWallSetView2DSheetAndMap_PersistsAcrossSaves_AndResetsCleanly()
    {
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WritePictureAndPresentationFixture(scratch);
        ModuleSet set = LoadCompiled(scratch, campDir, rulesDir);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(Random);

        Definition hall = runner.State.Area;
        Assert.Equal("camp:hall", hall.QualifiedId);
        Assert.Equal((0, 0), (runner.State.X, runner.State.Y));
        Assert.Equal("art:walls_a", AreaPresentation.EffectiveWallSet(rules, runner.State, hall)?.QualifiedId);
        Assert.Equal("art:sheet_a", AreaView2D.ResolveForParty(runner)?.Asset.QualifiedId);
        Assert.Equal(2, runner.Grid.Map(hall).Width);

        // Swap wall_set, wall_style, wall_slots, view_2d_sheet, and map_area from script without moving the party!
        ulong revBefore = runner.State.Features.PresentationRevision;
        List<PlayFact> swapped = runner.Execute("swap-presentation", Random);
        Assert.DoesNotContain(swapped, f => f is RefusedFact);
        Assert.Equal("camp:hall", runner.State.Area.QualifiedId);
        Assert.Equal((0, 0), (runner.State.X, runner.State.Y));
        Assert.True(runner.State.Features.PresentationRevision > revBefore);
        Assert.Equal("art:walls_b", AreaPresentation.EffectiveWallSet(rules, runner.State, hall)?.QualifiedId);
        Assert.Equal("sprite_quads", AreaPresentation.EffectiveWallStyleName(runner.State, hall));
        Assert.Equal("art:sheet_b", AreaView2D.ResolveForParty(runner)?.Asset.QualifiedId);
        Assert.Equal(3, runner.Grid.Map(hall).Width); // swapped map_area (alt_hall) is 3 cells wide!

        List<PlayFact> queried = runner.Execute("query-presentation", Random);
        string queryOut = Describe(queried);
        Assert.Contains("ws=art:walls_b|sheet=art:sheet_b|map=camp:alt_hall|ov=true|slot=wall_alt", queryOut, StringComparison.Ordinal);

        // R12268-2: Move east twice onto the added 3rd column [2, 0] of swapped alt_hall, then save and reload cleanly!
        Assert.DoesNotContain(runner.Execute("east", Random), f => f is RefusedFact);
        Assert.DoesNotContain(runner.Execute("east", Random), f => f is RefusedFact);
        Assert.Equal((2, 0), (runner.State.X, runner.State.Y));

        // Save/load preserves every override field AND reloads cleanly at [2, 0] on the swapped 3-wide map!
        byte[] saved = Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set));
        List<ModuleDiagnostic> problems = [];
        CampaignState? reloadedState = SaveFile.Read(saved, "pres.json", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(reloadedState);
        Assert.Equal((2, 0), (reloadedState!.X, reloadedState.Y));
        CampaignRunner reloaded = new(rules, reloadedState);
        Assert.Equal("art:walls_b", AreaPresentation.EffectiveWallSet(rules, reloaded.State, reloaded.State.Area)?.QualifiedId);
        Assert.Equal("art:sheet_b", AreaView2D.ResolveForParty(reloaded)?.Asset.QualifiedId);
        Assert.Equal(3, reloaded.Grid.Map(reloaded.State.Area).Width);

        // R12268-4: Resetting or clearing map_area while standing on the added column [2, 0] must be refused,
        // retaining alt_hall without moving the party so the resulting save still reloads cleanly!
        List<PlayFact> refusedReset = reloaded.Execute("reset-presentation", Random);
        Assert.Contains(refusedReset, f => f is ScriptFailedFact);
        Assert.Equal((2, 0), (reloaded.State.X, reloaded.State.Y));
        Assert.Equal(3, reloaded.Grid.Map(reloaded.State.Area).Width);
        Assert.Equal("camp:alt_hall", AreaPresentation.OverrideOf(reloaded.State, reloaded.State.Area)?.MapAreaId);

        List<PlayFact> refusedClearMap = reloaded.Execute("clear-wall-set", Random);
        Assert.Contains(refusedClearMap, f => f is ScriptFailedFact);
        Assert.Equal((2, 0), (reloaded.State.X, reloaded.State.Y));
        Assert.Equal("camp:alt_hall", AreaPresentation.OverrideOf(reloaded.State, reloaded.State.Area)?.MapAreaId);

        byte[] afterRefusedResetSave = Encoding.UTF8.GetBytes(SaveFile.ToJson(reloaded.State, set));
        List<ModuleDiagnostic> afterRefusedProblems = [];
        CampaignState? afterRefusedReloaded = SaveFile.Read(afterRefusedResetSave, "pres_after_refused.json", set, afterRefusedProblems);
        Assert.Empty(afterRefusedProblems);
        Assert.Equal((2, 0), (afterRefusedReloaded!.X, afterRefusedReloaded.Y));

        // Step back into [0, 0] before clearing map_area/resetting.
        reloaded.Execute("west", Random);
        reloaded.Execute("west", Random);

        // Clear only wall_set -> wall_set reverts to authored walls_a while view_2d_sheet stays sheet_b.
        reloaded.Execute("clear-wall-set", Random);
        Assert.Equal("art:walls_a", AreaPresentation.EffectiveWallSet(rules, reloaded.State, reloaded.State.Area)?.QualifiedId);
        Assert.Equal("art:sheet_b", AreaView2D.ResolveForParty(reloaded)?.Asset.QualifiedId);

        // Reset restores everything back to authored defaults.
        reloaded.Execute("reset-presentation", Random);
        Assert.Equal("art:walls_a", AreaPresentation.EffectiveWallSet(rules, reloaded.State, reloaded.State.Area)?.QualifiedId);
        Assert.Equal("art:sheet_a", AreaView2D.ResolveForParty(reloaded)?.Asset.QualifiedId);
        Assert.Equal(2, reloaded.Grid.Map(reloaded.State.Area).Width);
        Assert.Null(AreaPresentation.OverrideOf(reloaded.State, reloaded.State.Area));
    }

    [Fact]
    public void WallSlotsOnlyOverride_AndTilemapToTilemapSwap_UpdateRenderedOutputAcrossReloadAndReset()
    {
        // R12268-1 & R12268-3: Verify slot-only wall_slots region remapping in EdgeWallAreaRenderer
        // AND tilemap-to-tilemap map_area swapping in TilemapAreaRenderer + RenderPlayerTerrainMap!
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WritePictureAndPresentationFixture(scratch);
        string artDir = Path.Combine(scratch.Root, "art");
        ModuleSet set = LoadCompiled(scratch, campDir, rulesDir);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(Random);

        string packedDir = Path.Combine(scratch.Root, "packed_slots");
        Directory.CreateDirectory(packedDir);
        List<string> containers = [];
        foreach (string dir in new[] { rulesDir, artDir, campDir })
        {
            string rpak = Path.Combine(packedDir, $"{Path.GetFileName(dir)}.rpak");
            Assert.Null(ContentPacker.Pack(dir, rpak));
            containers.Add(rpak);
        }

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            string campaignBundle = Assert.Single(session.Campaigns).Bundle;
            RunGameCommand(session, engine, JsonSerializer.Serialize(new { action = "open", campaign = campaignBundle, seed = "1" }));
            RunGameCommand(session, engine, """{ "action": "begin" }""");
            ModuleSet hostSet = session.Set!;
            RuleSet hostRules = hostSet.Rules!;
            CampaignRunner hostRunner = session.Runner!;
            SceneServices services = new(engine, new SceneIds(), new SceneArt(engine, library));
            using EdgeWallAreaRenderer edgeRenderer = new(services);
            using TilemapAreaRenderer tilemapRenderer = new(services);

            // 1. Baseline EdgeWallAreaRenderer: wall_set is art:walls_a with wall=(0,0,8,8), wall_alt=(8,0,8,8).
            SceneFacts facts = new([], []);
            AreaLighting lighting = hostRunner.Lighting.EvaluateLighting();
            edgeRenderer.Show(GameAreaScene.Create(hostRules, hostSet, hostRunner, hostRunner.State.Area, AreaViewMode.FirstPerson, false, lighting), facts);
            UvRect baseWall = edgeRenderer.LastWallFrames!["wall"];
            UvRect altWall = edgeRenderer.LastWallFrames!["wall_alt"];
            Assert.NotEqual(baseWall, altWall);

            // Slot-only swap (wall_set UNCHANGED, only wall_slots: { "wall": "wall_alt" }):
            hostRunner.Execute("slot-only-swap", Random);
            Assert.Equal("art:walls_a", AreaPresentation.EffectiveWallSet(hostRules, hostRunner.State, hostRunner.State.Area)?.QualifiedId);
            string slotQuery = Describe(hostRunner.Execute("query-presentation", Random));
            Assert.Contains("slot=wall_alt", slotQuery, StringComparison.Ordinal);
            edgeRenderer.Show(GameAreaScene.Create(hostRules, hostSet, hostRunner, hostRunner.State.Area, AreaViewMode.FirstPerson, false, lighting), facts);
            Assert.Equal(altWall, edgeRenderer.LastWallFrames!["wall"]);

            // Reload preserves slot-only wall_slots rendering, and reset restores baseWall!
            byte[] slotSaved = Encoding.UTF8.GetBytes(SaveFile.ToJson(hostRunner.State, hostSet));
            List<ModuleDiagnostic> slotProblems = [];
            CampaignState? slotReloadedState = SaveFile.Read(slotSaved, "slot.json", hostSet, slotProblems);
            Assert.Empty(slotProblems);
            CampaignRunner slotReloaded = new(hostRules, slotReloadedState!);
            edgeRenderer.Show(GameAreaScene.Create(hostRules, hostSet, slotReloaded, slotReloaded.State.Area, AreaViewMode.FirstPerson, false, slotReloaded.Lighting.EvaluateLighting()), facts);
            Assert.Equal(altWall, edgeRenderer.LastWallFrames!["wall"]);

            slotReloaded.Execute("reset-presentation", Random);
            edgeRenderer.Show(GameAreaScene.Create(hostRules, hostSet, slotReloaded, slotReloaded.State.Area, AreaViewMode.FirstPerson, false, slotReloaded.Lighting.EvaluateLighting()), facts);
            Assert.Equal(baseWall, edgeRenderer.LastWallFrames!["wall"]);

            // 2. R12268-3: Tilemap-to-tilemap map_area swap updates TilemapAreaRenderer layout & rendered tilemap while State.Area stays tile_a!
            slotReloaded.Execute("go-tile-a", Random);
            Assert.Equal("camp:tile_a", slotReloaded.State.Area.QualifiedId);
            AreaLayout beforeLayout = tilemapRenderer.Show(GameAreaScene.Create(hostRules, hostSet, slotReloaded, slotReloaded.State.Area, AreaViewMode.Overhead, false, slotReloaded.Lighting.EvaluateLighting()), facts);
            Assert.Equal(2, beforeLayout.Width);
            Assert.Equal('.', tilemapRenderer.LastRenderedTilemap!.Layers[0].At(0, 0).Glyph);
            Assert.Equal("@.", slotReloaded.Lighting.RenderPlayerTerrainMap()!.Rows[0]);

            slotReloaded.Execute("swap-tile-b", Random);
            Assert.Equal("camp:tile_a", slotReloaded.State.Area.QualifiedId); // party stays in tile_a!
            AreaLayout swappedLayout = tilemapRenderer.Show(GameAreaScene.Create(hostRules, hostSet, slotReloaded, slotReloaded.State.Area, AreaViewMode.Overhead, false, slotReloaded.Lighting.EvaluateLighting()), facts);
            Assert.Equal(3, swappedLayout.Width);
            Assert.Equal('~', tilemapRenderer.LastRenderedTilemap!.Layers[0].At(0, 0).Glyph);
            Assert.Equal("@~~", slotReloaded.Lighting.RenderPlayerTerrainMap()!.Rows[0]);

            slotReloaded.Execute("reset-presentation", Random);
            AreaLayout resetLayout = tilemapRenderer.Show(GameAreaScene.Create(hostRules, hostSet, slotReloaded, slotReloaded.State.Area, AreaViewMode.Overhead, false, slotReloaded.Lighting.EvaluateLighting()), facts);
            Assert.Equal(2, resetLayout.Width);
            Assert.Equal('.', tilemapRenderer.LastRenderedTilemap!.Layers[0].At(0, 0).Glyph);
        });
    }

    [Fact]
    public void PerCharacterCurrencyDeduction_AndRandomItemLoss_AreIsolatedDeterministicAndSaved()
    {
        using TempModules scratch = new();
        (string campDir, string rulesDir) = WriteRobberyFixture(scratch);
        ModuleSet set = LoadCompiled(scratch, campDir, rulesDir);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();

        // Run twice with the same seed (42) to verify 100% seed determinism.
        CampaignRunner run1 = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42));
        run1.Begin(Random);
        List<PlayFact> rob1 = run1.Execute("run-rob", Random);
        Assert.DoesNotContain(rob1, f => f is RefusedFact);

        Character alice1 = run1.State.Party[0];
        Character bob1 = run1.State.Party[1];

        // Per-character currency deduction with convert=false & clamp=true:
        // Alice started with 100 cp, 10 gp -> loses 50 cp (keeps 50 cp and all 10 gp untouched!).
        // Bob started with 30 cp, 0 gp -> loses 15 cp (keeps 15 cp, never draws from Alice!).
        Assert.Equal(50m, alice1.Balances["cp"]);
        Assert.Equal(10m, alice1.Balances["gp"]);
        Assert.Equal(15m, bob1.Balances["cp"]);
        Assert.Equal(0m, bob1.Balances.GetValueOrDefault("gp"));

        // Random item loss: soulbound keepsake NEVER removed; feather (weight 0 -> chance 100) ALWAYS removed; boulder (weight 20 -> chance 0) NEVER removed;
        // trinkets (chance 50) removed deterministically!
        Assert.Contains(alice1.Pack.Copies, c => c.Item.Id == "keepsake");
        Assert.DoesNotContain(alice1.Pack.Copies, c => c.Item.Id == "feather");
        Assert.Contains(alice1.Pack.Copies, c => c.Item.Id == "boulder");
        Assert.DoesNotContain(bob1.Pack.Copies, c => c.Item.Id == "feather");

        CampaignRunner run2 = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42));
        run2.Begin(Random);
        run2.Execute("run-rob", Random);
        Assert.Equal(
            alice1.Pack.Copies.Select(c => c.Item.Id).ToArray(),
            run2.State.Party[0].Pack.Copies.Select(c => c.Item.Id).ToArray());
        Assert.Equal(
            bob1.Pack.Copies.Select(c => c.Item.Id).ToArray(),
            run2.State.Party[1].Pack.Copies.Select(c => c.Item.Id).ToArray());

        // Save/load preserves post-robbery balances and packs.
        byte[] saved = Encoding.UTF8.GetBytes(SaveFile.ToJson(run1.State, set));
        List<ModuleDiagnostic> problems = [];
        CampaignState? reloaded = SaveFile.Read(saved, "rob.json", set, problems);
        Assert.Empty(problems);
        Assert.Equal(50m, reloaded!.Party[0].Balances["cp"]);
        Assert.Equal(15m, reloaded.Party[1].Balances["cp"]);
        Assert.Equal(alice1.Pack.Copies.Count(), reloaded.Party[0].Pack.Copies.Count());

        // Existing pooled party take_currency (no member/to/place) still draws across the whole party!
        CampaignRunner pooled = new(rules, reloaded);
        List<PlayFact> paid = pooled.Execute("pay-pool", Random);
        Assert.DoesNotContain(paid, f => f is RefusedFact);
        Assert.Equal(0m, pooled.State.Party[0].Balances["cp"] + pooled.State.Party[1].Balances["cp"]); // 50 + 15 = 65 cp paid in full from pool!
    }

    [Fact]
    public void RemoveRandomItems_EquipmentReplace_PreservesRunningWeaponAction_AndCancelsWhenWeaponRemoved()
    {
        // R12270-1: Removing another equipped item (shifting the bound weapon's slot) must NOT cancel a running
        // timed_action bound to the kept weapon, while removing the weapon itself MUST cancel it!
        using TempModules scratch = new();
        WriteArtModule(scratch);
        string rulesDir = WriteModule(
            scratch,
            "rules",
            """
            { "format": 1, "id": "rules", "title": "Tactics Equip Rules", "version": "1.0.0", "kind": "ruleset", "requires": [], "provenance": "Test." }
            """,
            ("rules.json", """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "vanguard", "name": "Vanguard", "levels": [{ "xp": 0, "hp": "20" }] },
              { "type": "item", "id": "cloak", "name": "Cloak", "kind": "armor", "cost": 10, "currency": "gp", "weight": 1 },
              { "type": "item", "id": "blade", "name": "Blade", "kind": "weapon", "cost": 20, "currency": "gp", "weight": 2, "tags": ["blade_tag"] },
              {
                "type": "timed_action", "id": "slash", "name": "Slash", "uses": "blade_tag",
                "windup_ms": "200", "commit_ms": "100", "effect_ms": "50", "recovery_ms": "100",
                "target": { "shape": "line", "range": 1 },
                "hit": [{ "op": "damage", "track": "rules:hp", "amount": "5" }]
              },
              { "type": "body", "id": "hero_body", "name": "Hero Body", "faction": "party", "step_ms": 200, "actions": ["slash"] },
              { "type": "body", "id": "foe_body", "name": "Foe Body", "faction": "foes", "step_ms": 200 }
            ]
            """));
        string campDir = WriteModule(
            scratch,
            "camp",
            """
            {
              "format": 1, "id": "camp", "title": "Equip Windup Camp", "version": "1.0.0", "kind": "campaign",
              "requires": [{ "id": "rules", "version": "^1.0.0" }, { "id": "art", "version": "^1.0.0" }],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/strip.ts"] }
            }
            """,
            ("camp.json", """
            [
              {
                "type": "character", "id": "alice", "name": "Alice", "race": "rules:human",
                "stats": { "might": "12" },
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "rules:vanguard", "gain": 20 }] },
                "belongings": { "equipment": ["rules:cloak", "rules:blade"] }
              },
              {
                "type": "character", "id": "dummy", "name": "Dummy", "race": "rules:human",
                "stats": { "might": "8" },
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "rules:vanguard", "gain": 20 }] }
              },
              {
                "type": "event", "id": "strip_non_blade", "kind": "effect", "member": 1,
                "operations": [
                  { "op": "remove_random_items", "scope": "equipment", "chance": "100", "keep_items": ["rules:blade"] }
                ]
              },
              {
                "type": "event", "id": "strip_all_equip", "kind": "effect", "member": 1,
                "operations": [
                  { "op": "remove_random_items", "scope": "equipment", "chance": "100" }
                ]
              },
              {
                "type": "area", "id": "arena", "name": "Arena",
                "clock": { "mode": "real_time" },
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "tactics", "id": "arena_tactics", "area": "arena",
                "factions": { "party": { "hostile_to": ["foes"] }, "foes": { "hostile_to": ["party"] } },
                "bodies": [
                  { "id": "party", "body": "rules:hero_body", "party": true },
                  { "id": "foe", "body": "rules:foe_body", "at": [1, 0], "facing": "west", "members": [{ "character": "dummy" }] }
                ]
              },
              { "type": "campaign", "id": "main", "name": "Equip Windup", "clock": { "step_ms": 50, "mode": "real_time" }, "start": { "area": "arena", "entry": "start" }, "party": { "min": 1, "max": 1 }, "starting_party": ["alice"] }
            ]
            """),
            ("scripts/strip.ts", """
            command("strip-cloak", () => { op({ op: "run_event", event: "camp:strip_non_blade" }); });
            command("strip-blade", () => { op({ op: "run_event", event: "camp:strip_all_equip" }); });
            """));

        ModuleSet set = LoadCompiled(scratch, campDir, rulesDir);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 3));
        runner.Begin(Random);

        // Start slash (uses rules:blade, currently at equipment slot 1 after rules:cloak at slot 0).
        List<PlayFact> startSlash = runner.Execute("act slash", Random);
        Assert.DoesNotContain(startSlash, f => f is RefusedFact);
        Assert.Equal(2, runner.State.Party[0].Equipment.Count);

        // Advance partway through windup (100ms < 200ms windup_ms), then remove rules:cloak while keeping rules:blade!
        runner.Advance(100, Random);
        List<PlayFact> stripCloak = runner.Execute("strip-cloak", Random);
        Assert.DoesNotContain(stripCloak, f => f is RefusedFact);
        Assert.Single(runner.State.Party[0].Equipment.Copies);
        Assert.Equal("rules:blade", runner.State.Party[0].Equipment.CopyAt(0).Item.QualifiedId);

        // Advance past commit + effect + recovery: the kept weapon's action MUST complete and strike the dummy!
        List<PlayFact> afterKeep = runner.Advance(400, Random);
        Assert.Contains(afterKeep, f => f is BodyHitFact);

        // Now start a second slash and strip the blade itself during windup: the running action MUST cancel cleanly!
        List<PlayFact> startSecond = runner.Execute("act slash", Random);
        Assert.DoesNotContain(startSecond, f => f is RefusedFact);
        runner.Advance(100, Random);
        runner.Execute("strip-blade", Random);
        Assert.Empty(runner.State.Party[0].Equipment.Copies);
        List<PlayFact> afterStripBlade = runner.Advance(400, Random);
        Assert.DoesNotContain(afterStripBlade, f => f is BodyHitFact);
    }

    private static string Describe(IEnumerable<PlayFact> facts) =>
        string.Join("\n", facts.Select(f => f.Describe()));

    private static void RunGameCommand(GameSession session, IEngineContext engine, string payload)
    {
        using JsonDocument doc = JsonDocument.Parse(payload);
        GameCommands.Run(session, engine, doc.RootElement);
    }

    private static ModuleSet LoadCompiled(TempModules scratch, string entryDir, params string[] extraDirs)
    {
        foreach (string dir in extraDirs.Append(entryDir))
        {
            (int code, string output) = CampaignTests.Run(scratch, "module", "validate", dir, "--modules", scratch.Root);
            Assert.True(code == 0, output);
        }

        ModuleSet set = ModuleLoader.Load(entryDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        return set;
    }

    private static string WriteModule(TempModules scratch, string id, string manifestJson, params (string FileName, string Content)[] files)
    {
        string dir = Path.Combine(scratch.Root, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "module.json"), manifestJson);
        foreach ((string name, string content) in files)
        {
            string target = Path.Combine(dir, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, content);
        }

        return dir;
    }

    private static void WriteArtModule(TempModules scratch)
    {
        string dir = WriteModule(
            scratch,
            "art",
            """
            {
              "format": 1, "id": "art", "kind": "assets", "version": "1.0.0", "title": "Test Art",
              "requires": [], "provenance": "Test."
            }
            """,
            ("assets.json", """
            [
              { "type": "asset", "id": "pic_a", "media": "image", "file": "pic_a.png" },
              { "type": "asset", "id": "pic_b", "media": "image", "file": "pic_b.png" },
              { "type": "asset", "id": "vid_a", "media": "video", "file": "vid_a.webm", "fallback": "pic_a" },
              { "type": "asset", "id": "sheet_a", "media": "sheet", "file": "sheet_a.png", "frame_size": [16, 16] },
              { "type": "asset", "id": "sheet_b", "media": "sheet", "file": "sheet_b.png", "frame_size": [16, 16] },
              { "type": "asset", "id": "walls_a", "media": "image", "file": "walls_a.png", "regions": { "wall": [0, 0, 8, 8], "wall_alt": [8, 0, 8, 8], "door": [0, 8, 8, 8], "floor": [8, 8, 8, 8], "ceiling": [8, 8, 8, 8] } },
              { "type": "asset", "id": "walls_b", "media": "image", "file": "walls_b.png", "regions": { "wall": [0, 0, 8, 8], "wall_alt": [8, 0, 8, 8], "door": [0, 8, 8, 8], "floor": [8, 8, 8, 8], "ceiling": [8, 8, 8, 8] } }
            ]
            """));
        byte[] png = TestFiles.SolidPng(16, 16, 180, 140, 100);
        foreach (string name in new[] { "pic_a.png", "pic_b.png", "sheet_a.png", "sheet_b.png", "walls_a.png", "walls_b.png" })
        {
            File.WriteAllBytes(Path.Combine(dir, name), png);
        }

        string sampleWebm = Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "videos", "sample.webm");
        File.Copy(sampleWebm, Path.Combine(dir, "vid_a.webm"));
    }

    private static string WriteBasicRuleset(TempModules scratch) => WriteModule(
        scratch,
        "rules",
        """
        {
          "format": 1, "id": "rules", "title": "Basic Rules", "version": "1.0.0", "kind": "ruleset",
          "requires": [], "provenance": "Test."
        }
        """,
        ("rules.json", """
        [
          { "type": "attribute", "id": "might", "name": "Might", "min": 3, "max": 18 },
          { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "start": "self.max_hp", "min": 0 },
          { "type": "currency", "id": "cp", "name": "Copper" },
          { "type": "currency", "id": "gp", "name": "Gold" },
          { "type": "economy", "id": "econ", "sell_fraction": 0.5, "exchange": { "cp": 1, "gp": 100 } },
          { "type": "race", "id": "human", "name": "Human" },
          { "type": "class", "id": "vanguard", "name": "Vanguard", "levels": [{ "xp": 0, "hp": "10" }] },
          { "type": "character-creation", "id": "std", "name": "Standard", "method": "roll", "attributes": ["might"], "attribute_roll": "3d6" },
          { "type": "item", "id": "keepsake", "name": "Keepsake", "kind": "treasure", "cost": 1, "currency": "cp", "weight": 0, "tags": ["soulbound"] },
          { "type": "item", "id": "feather", "name": "Feather", "kind": "treasure", "cost": 1, "currency": "cp", "weight": 0 },
          { "type": "item", "id": "trinket", "name": "Trinket", "kind": "treasure", "cost": 5, "currency": "cp", "weight": 3 },
          { "type": "item", "id": "boulder", "name": "Boulder", "kind": "treasure", "cost": 1, "currency": "cp", "weight": 20 }
        ]
        """));

    private static (string CampDir, string RulesDir) WriteSubroutineFixture(TempModules scratch)
    {
        WriteArtModule(scratch);
        string rulesDir = WriteBasicRuleset(scratch);
        string campDir = WriteModule(
            scratch,
            "camp",
            """
            {
              "format": 1, "id": "camp", "title": "Subroutine Camp", "version": "1.0.0", "kind": "campaign",
              "requires": [{ "id": "rules", "version": "^1.0.0" }, { "id": "art", "version": "^1.0.0" }],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/sub.ts"] }
            }
            """,
            ("camp.json", """
            [
              { "type": "variable", "id": "trace", "value_type": "text", "initial": "''" },
              { "type": "character", "id": "hero", "name": "Hero", "race": "rules:human", "stats": { "might": "12" }, "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } }, "progression": { "levels": [{ "class": "rules:vanguard", "gain": 10 }] } },
              { "type": "event", "id": "outer", "kind": "text", "text": "A-start", "next": "call_b" },
              { "type": "event", "id": "call_b", "kind": "call", "event": "sub_b", "next": "after_a" },
              { "type": "event", "id": "sub_b", "kind": "text", "text": "B-start", "next": "call_c" },
              { "type": "event", "id": "call_c", "kind": "call", "event": "sub_c", "next": "after_b" },
              { "type": "event", "id": "sub_c", "kind": "menu", "text": "C-ask", "options": [{ "label": "Confirm", "next": "c_finish" }, { "label": "Leave" }] },
              { "type": "event", "id": "c_finish", "kind": "set", "variable": "trace", "value": "'C'", "next": "c_say" },
              { "type": "event", "id": "c_say", "kind": "text", "text": "C-done", "next": "c_ret" },
              { "type": "event", "id": "c_ret", "kind": "return" },
              { "type": "event", "id": "after_b", "kind": "set", "variable": "trace", "value": "campaign.var.trace + '>B'", "next": "after_b_say" },
              { "type": "event", "id": "after_b_say", "kind": "text", "text": "B-after", "next": "b_ret" },
              { "type": "event", "id": "b_ret", "kind": "return" },
              { "type": "event", "id": "after_a", "kind": "set", "variable": "trace", "value": "campaign.var.trace + '>A'", "next": "after_a_say" },
              { "type": "event", "id": "after_a_say", "kind": "text", "text": "A-after" },
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              { "type": "campaign", "id": "main", "name": "Sub Camp", "start": { "area": "hall", "entry": "start" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero"] }
            ]
            """),
            ("scripts/sub.ts", """
            command("run-outer", () => { op({ op: "run_event", event: "camp:outer" }); });
            command("script-call-pair", () => {
              op({ op: "call_event", event: "camp:sub_c", next: "camp:after_a" });
              op({ op: "call_event", event: "camp:sub_c", next: "camp:after_b" });
            });
            """));
        return (campDir, rulesDir);
    }

    private static (string CampDir, string RulesDir) WritePictureAndPresentationFixture(TempModules scratch)
    {
        WriteArtModule(scratch);
        string rulesDir = WriteBasicRuleset(scratch);
        string campDir = WriteModule(
            scratch,
            "camp",
            """
            {
              "format": 1, "id": "camp", "title": "Pres Camp", "version": "1.0.0", "kind": "campaign",
              "requires": [{ "id": "rules", "version": "^1.0.0" }, { "id": "art", "version": "^1.0.0" }],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/pres.ts"] }
            }
            """,
            ("camp.json", """
            [
              { "type": "variable", "id": "flag", "value_type": "number", "initial": 0 },
              { "type": "character", "id": "hero", "name": "Hero", "race": "rules:human", "stats": { "might": "12" }, "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } }, "progression": { "levels": [{ "class": "rules:vanguard", "gain": 10 }] } },
              { "type": "event", "id": "pic_show", "kind": "picture", "picture": "art:pic_a", "next": "set_flag" },
              { "type": "event", "id": "set_flag", "kind": "set", "variable": "flag", "value": "1" },
              { "type": "event", "id": "pic_clear_branch", "kind": "branch", "branches": [{ "when": "campaign.var.flag == 1", "next": "pic_clear" }] },
              { "type": "event", "id": "pic_clear", "kind": "picture", "clear": true },
              { "type": "event", "id": "vid_show_clear", "kind": "picture", "picture": "art:vid_a", "next": "set_flag_then_branch" },
              { "type": "event", "id": "set_flag_then_branch", "kind": "set", "variable": "flag", "value": "1", "next": "pic_clear_branch" },
              { "type": "event", "id": "vid_show", "kind": "picture", "picture": "art:vid_a" },
              {
                "type": "area", "id": "hall", "name": "Hall",
                "wall_set": "art:walls_a",
                "view_2d": { "sheet": "art:sheet_a", "fallback_frame": 0 },
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "area", "id": "alt_hall", "name": "Alt Hall",
                "wall_set": "art:walls_b",
                "map": ["+--+--+--+", "|        |", "+--+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "tileset", "id": "tiles_basic", "name": "Basic Tiles", "sheet": "art:sheet_a",
                "tiles": {
                  ".": { "name": "Floor", "tile": 0, "passable": true },
                  "~": { "name": "Water", "tile": 0, "passable": true }
                }
              },
              {
                "type": "area", "id": "tile_a", "name": "Tile A",
                "view": "overhead",
                "tilemap": { "tileset": "tiles_basic", "layers": [["..", ".."]] },
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "area", "id": "tile_b", "name": "Tile B",
                "view": "overhead",
                "tilemap": { "tileset": "tiles_basic", "layers": [["~~~", "~~~"]] },
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              { "type": "event", "id": "tp_tile_a", "kind": "teleport", "area": "tile_a", "entry": "start" },
              { "type": "campaign", "id": "main", "name": "Pres Camp", "start": { "area": "hall", "entry": "start" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero"] }
            ]
            """),
            ("scripts/pres.ts", """
            command("show-pic-chain", () => { op({ op: "run_event", event: "camp:pic_show" }); });
            command("clear-pic-branch", () => { op({ op: "run_event", event: "camp:pic_clear_branch" }); });
            command("video-then-clear", () => { op({ op: "run_event", event: "camp:vid_show_clear" }); });
            command("video-only", () => { op({ op: "run_event", event: "camp:vid_show" }); });
            command("script-pic-on", () => { op({ op: "set_picture", picture: "art:pic_b" }); });
            command("script-pic-off", () => { op({ op: "apply", do: { op: "set_picture", clear: true } }); });
            command("bad-inline-empty", () => { op({ op: "apply", do: { op: "set_picture" } } as any); });
            command("bad-inline-both", () => { op({ op: "apply", do: { op: "set_picture", picture: "art:pic_a", clear: true } } as any); });
            command("bad-inline-event-both", () => { op({ op: "event", event: { kind: "picture", picture: "art:pic_a", clear: true } } as any); });
            command("swap-presentation", () => {
              op({
                op: "set_area_presentation",
                wall_set: "art:walls_b",
                wall_style: "sprite_quads",
                wall_slots: { "wall": "wall_alt" },
                view_2d_sheet: "art:sheet_b",
                map_area: "camp:alt_hall",
              });
            });
            command("slot-only-swap", () => {
              op({ op: "set_area_presentation", wall_slots: { "wall": "wall_alt" } });
            });
            command("go-tile-a", () => { op({ op: "run_event", event: "camp:tp_tile_a" }); });
            command("swap-tile-b", () => { op({ op: "set_area_presentation", map_area: "camp:tile_b" }); });
            command("query-presentation", () => {
              const p = world.area_presentation();
              say(`ws=${p.wall_set}|sheet=${p.view_2d_sheet}|map=${p.map_area}|ov=${p.overridden}|slot=${p.wall_slots["wall"] ?? ""}`);
            });
            command("clear-wall-set", () => { op({ op: "set_area_presentation", clear: ["wall_set", "map_area"] }); });
            command("reset-presentation", () => { op({ op: "set_area_presentation", reset: true }); });
            """));
        return (campDir, rulesDir);
    }

    private static (string CampDir, string RulesDir) WriteRobberyFixture(TempModules scratch)
    {
        WriteArtModule(scratch);
        string rulesDir = WriteBasicRuleset(scratch);
        string campDir = WriteModule(
            scratch,
            "camp",
            """
            {
              "format": 1, "id": "camp", "title": "Rob Camp", "version": "1.0.0", "kind": "campaign",
              "requires": [{ "id": "rules", "version": "^1.0.0" }, { "id": "art", "version": "^1.0.0" }],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/rob.ts"] }
            }
            """,
            ("camp.json", """
            [
              {
                "type": "character", "id": "alice", "name": "Alice", "race": "rules:human",
                "stats": { "might": "12" },
                "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
                "progression": { "levels": [{ "class": "rules:vanguard", "gain": 10 }] },
                "belongings": {
                  "balances": { "cp": 100, "gp": 10 },
                  "pack": ["rules:keepsake", "rules:feather", "rules:trinket", "rules:trinket", "rules:trinket", "rules:boulder"]
                }
              },
              {
                "type": "character", "id": "bob", "name": "Bob", "race": "rules:human",
                "stats": { "might": "12" },
                "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
                "progression": { "levels": [{ "class": "rules:vanguard", "gain": 10 }] },
                "belongings": {
                  "balances": { "cp": 30 },
                  "pack": ["rules:feather", "rules:trinket", "rules:trinket"]
                }
              },
              {
                "type": "event", "id": "rob_party", "kind": "effect",
                "operations": [
                  { "op": "take_currency", "currency": "rules:cp", "amount": "floor(balance('cp') * 0.5)", "to": "self", "convert": false, "clamp": true },
                  { "op": "remove_random_items", "to": "self", "chance": "max(0, 100 - item.weight * 10)", "keep_tags": ["soulbound"] }
                ]
              },
              {
                "type": "event", "id": "pool_fee", "kind": "effect", "member": 1,
                "operations": [
                  { "op": "take_currency", "currency": "rules:cp", "amount": "65" }
                ]
              },
              { "type": "area", "id": "hall", "name": "Hall", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
              { "type": "campaign", "id": "main", "name": "Rob Camp", "start": { "area": "hall", "entry": "start" }, "party": { "min": 1, "max": 4 }, "inventory": { "shared": false }, "starting_party": ["alice", "bob"] }
            ]
            """),
            ("scripts/rob.ts", """
            command("run-rob", () => { op({ op: "run_event", event: "camp:rob_party" }); });
            command("pay-pool", () => { op({ op: "run_event", event: "camp:pool_fee" }); });
            """));
        return (campDir, rulesDir);
    }
}
