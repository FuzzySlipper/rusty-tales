using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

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

        // Also verify direct script op `call_event` + `return_event` across a menu wait.
        resumed.State.Variables["trace"] = Value.Of("");
        List<PlayFact> scriptStart = resumed.Execute("script-call", Random);
        Assert.NotNull(resumed.State.PendingMenu);
        Assert.Equal(["camp:after_a"], resumed.State.CallStack.Select(e => e.QualifiedId).ToArray());
        List<PlayFact> scriptResume = resumed.Execute("choose 1", Random);
        string scriptText = Describe(scriptResume);
        Assert.Contains("C-done", scriptText, StringComparison.Ordinal);
        Assert.Contains("A-after", scriptText, StringComparison.Ordinal);
        Assert.Empty(resumed.State.CallStack);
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
        List<PlayFact> cleared = resumed.Execute("clear-pic-event", Random);
        Assert.DoesNotContain(cleared, f => f is TextFact);
        Assert.Null(resumed.State.Picture);
        Assert.Contains(cleared, f => f is MediaFact m && m.ClearPicture && m.Describe().Contains("[picture cleared]", StringComparison.Ordinal));

        // Direct script op `set_picture` and inline `apply` op `set_picture` both work cleanly.
        resumed.Execute("script-pic-on", Random);
        Assert.Equal("art:pic_b", resumed.State.Picture?.QualifiedId);
        resumed.Execute("script-pic-off", Random);
        Assert.Null(resumed.State.Picture);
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
        Assert.Contains("ws=art:walls_b|sheet=art:sheet_b|map=camp:alt_hall|ov=true", queryOut, StringComparison.Ordinal);

        // Save/load preserves every override field!
        byte[] saved = Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set));
        List<ModuleDiagnostic> problems = [];
        CampaignState? reloadedState = SaveFile.Read(saved, "pres.json", set, problems);
        Assert.Empty(problems);
        CampaignRunner reloaded = new(rules, reloadedState!);
        Assert.Equal("art:walls_b", AreaPresentation.EffectiveWallSet(rules, reloaded.State, reloaded.State.Area)?.QualifiedId);
        Assert.Equal("art:sheet_b", AreaView2D.ResolveForParty(reloaded)?.Asset.QualifiedId);
        Assert.Equal(3, reloaded.Grid.Map(reloaded.State.Area).Width);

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

    private static string Describe(IEnumerable<PlayFact> facts) =>
        string.Join("\n", facts.Select(f => f.Describe()));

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
              { "type": "asset", "id": "sheet_a", "media": "sheet", "file": "sheet_a.png", "frame_size": [16, 16] },
              { "type": "asset", "id": "sheet_b", "media": "sheet", "file": "sheet_b.png", "frame_size": [16, 16] },
              { "type": "asset", "id": "walls_a", "media": "image", "file": "walls_a.png", "regions": { "wall": [0, 0, 16, 16], "door": [0, 0, 16, 16], "floor": [0, 0, 16, 16], "ceiling": [0, 0, 16, 16] } },
              { "type": "asset", "id": "walls_b", "media": "image", "file": "walls_b.png", "regions": { "wall": [0, 0, 16, 16], "door": [0, 0, 16, 16], "floor": [0, 0, 16, 16], "ceiling": [0, 0, 16, 16] } }
            ]
            """));
        byte[] png = TestFiles.SolidPng(16, 16, 180, 140, 100);
        foreach (string name in new[] { "pic_a.png", "pic_b.png", "sheet_a.png", "sheet_b.png", "walls_a.png", "walls_b.png" })
        {
            File.WriteAllBytes(Path.Combine(dir, name), png);
        }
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
              { "type": "event", "id": "sub_c", "kind": "menu", "text": "C-ask", "options": [{ "label": "Confirm", "next": "c_finish" }] },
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
            command("script-call", () => { op({ op: "call_event", event: "camp:sub_c", next: "camp:after_a" }); });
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
              { "type": "event", "id": "pic_clear", "kind": "picture", "clear": true },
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
              { "type": "campaign", "id": "main", "name": "Pres Camp", "start": { "area": "hall", "entry": "start" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero"] }
            ]
            """),
            ("scripts/pres.ts", """
            command("show-pic-chain", () => { op({ op: "run_event", event: "camp:pic_show" }); });
            command("clear-pic-event", () => { op({ op: "run_event", event: "camp:pic_clear" }); });
            command("script-pic-on", () => { op({ op: "set_picture", picture: "art:pic_b" }); });
            command("script-pic-off", () => { op({ op: "apply", do: { op: "set_picture", clear: true } }); });
            command("swap-presentation", () => {
              op({
                op: "set_area_presentation",
                wall_set: "art:walls_b",
                wall_style: "sprite_quads",
                wall_slots: { "1": "art:walls_b" },
                view_2d_sheet: "art:sheet_b",
                map_area: "camp:alt_hall",
              });
            });
            command("query-presentation", () => {
              const p = world.area_presentation();
              say(`ws=${p.wall_set}|sheet=${p.view_2d_sheet}|map=${p.map_area}|ov=${p.overridden}`);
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
