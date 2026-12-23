using System.Text.Json;
using System.Text.Json.Nodes;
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
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Kernel.Trace;
using RustyTales.Sdk;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// Focused tests for Batch F (Projection, Trace &amp; UI):
/// #12143 (private script state out of live projection &amp; panel validation),
/// #12128 (incremental dirty-tracked SessionProjection reusing unchanged slices on body-motion clock steps),
/// #12024 item 1 (TextFact MessageId/PageWait + generic raw-state catalog &amp; canonical trace emitter/comparer).
/// </summary>
public sealed class BatchFProjectionTraceUiTests
{
    private static void WriteCompiledScript(string moduleDir, string fileName, string jsBody)
    {
        string srcDir = Path.Combine(moduleDir, "scripts");
        string outDir = Path.Combine(srcDir, "out");
        Directory.CreateDirectory(outDir);
        File.WriteAllText(Path.Combine(srcDir, fileName + ".ts"), jsBody);
        File.WriteAllText(Path.Combine(outDir, fileName + ".js"), jsBody);
        File.WriteAllText(Path.Combine(outDir, "compiled.json"), ModuleScripts.FormatCompiledMetadata(TalesVersion.Current));
    }

    private static (string RulesDir, string ArtDir, string CampDir) CreatePrivateStateModules(TempModules scratch, string? extraPanelJson = null, string? extraStateJson = null)
    {
        string artDir = scratch.Manifest("priv-art", """
            { "format": 1, "id": "priv-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        string rulesDir = Path.Combine(scratch.Root, "priv-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        {
          "format": 1,
          "id": "priv-rules",
          "kind": "ruleset",
          "version": "1.0.0",
          "title": "Priv Rules",
          "requires": [],
          "provenance": "Test."
        }
        """);
        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
        [
          { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18 },
          { "type": "track", "id": "hp", "name": "HP", "max": "10" },
          { "type": "currency", "id": "gold", "name": "Gold" },
          {
            "type": "character",
            "id": "hero",
            "name": "Hero",
            "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
            "stats": { "str": "12" }
          }
        ]
        """);

        string campDir = Path.Combine(scratch.Root, "priv-camp");
        Directory.CreateDirectory(campDir);
        string extraStatePart = string.IsNullOrWhiteSpace(extraStateJson) ? "" : extraStateJson + ",";
        File.WriteAllText(Path.Combine(campDir, "module.json"), $$"""
        {
          "format": 1,
          "id": "priv-camp",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Priv Camp",
          "provenance": "Test.",
          "requires": [
            { "id": "priv-rules", "version": ">=1.0.0" },
            { "id": "priv-art", "version": ">=0.1.0" }
          ],
          "scripts": {
            "files": ["scripts/secrets.ts"],
            "state": {
              "public_hint": "Keep looking.",
              {{extraStatePart}}
              "hidden_culprit": { "type": "string", "default": "butler", "private": true },
              "hidden_ledger": { "type": { "list": "string" }, "default": ["origin:dock"], "private": true }
            }
          }
        }
        """);

        WriteCompiledScript(campDir, "secrets", """
            command("reveal-secret", (words, state) => {
              set("hidden_culprit", "duchess");
              set("public_hint", "Clues gathered.");
              say("Updated internal knowledge.");
            });
            command("check-secret", (words, state) => {
              say("culprit=" + state.hidden_culprit + ";notes=" + state.hidden_ledger.length);
            });
            project("public_summary", (state) => ({
              hint: state.public_hint,
              suspect_count: state.hidden_ledger.length,
              has_lead: state.hidden_culprit.length > 0
            }));
            """);

        string panelPart = extraPanelJson is null ? "" : "," + extraPanelJson;
        File.WriteAllText(Path.Combine(campDir, "defs.json"), $$"""
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "Mystery",
            "party": { "min": 1, "max": 4 },
            "starting_party": ["priv-rules:hero"],
            "start": { "area": "hall", "entry": "start" }
          },
          {
            "type": "area",
            "id": "hall",
            "name": "Hall",
            "map": ["+--+--+", "|     |", "+--+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "north" } }
          }{{panelPart}}
        ]
        """);

        return (rulesDir, artDir, campDir);
    }

    [Fact]
    public void PrivateScriptState_ExcludedFromLiveProjectionAndObserve_PreservedInSavesViewsAndSeparateDebugCommand()
    {
        using TempModules scratch = new();
        (string rulesDir, string artDir, string campDir) = CreatePrivateStateModules(scratch);

        List<string> containers = new[] { rulesDir, artDir, campDir }
            .Select(dir => EngineContentTests.Pack(dir, scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = Path.Combine(scratch.Root, "store") });
        host.Call(engine =>
        {
            GameSession session = new(new ModuleLibrary(_ => containers.Select(p => ProductContentBundle.OpenContainer(engine.Content, p)).ToList()));
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("priv-camp", "1").Succeeded);

            // 1. Live projection slices.scripts excludes private fields while keeping public fields.
            JsonObject proj = SessionProjection.Build(session);
            JsonObject scriptsSlice = proj["slices"]!["scripts"]!["priv-camp"]!.AsObject();
            Assert.Equal("Keep looking.", scriptsSlice["public_hint"]?.GetValue<string>());
            Assert.False(scriptsSlice.ContainsKey("hidden_culprit"));
            Assert.False(scriptsSlice.ContainsKey("hidden_ledger"));

            // 2. tales.observe --section all and --section scripts do NOT expose private state.
            var obsScripts = debug.Observe("scripts");
            Assert.True(obsScripts.Succeeded);
            Assert.Contains("public_hint", obsScripts.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("hidden_culprit", obsScripts.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("butler", obsScripts.Message, StringComparison.Ordinal);

            var obsAll = debug.Observe("all");
            Assert.True(obsAll.Succeeded);
            Assert.DoesNotContain("hidden_culprit", obsAll.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("origin:dock", obsAll.Message, StringComparison.Ordinal);

            // 3. project() view can still read private state and publish a chosen summary.
            JsonObject viewNode = proj["slices"]!["views"]!["priv-camp:public_summary"]!.AsObject();
            Assert.Equal("Keep looking.", viewNode["hint"]?.GetValue<string>());
            Assert.Equal(1m, viewNode["suspect_count"]?.GetValue<decimal>());
            Assert.True(viewNode["has_lead"]?.GetValue<bool>());

            // 4. Separate debug inspector reveals private state without polluting tales.observe.
            var privCmd = debug.PrivateState("priv-camp");
            Assert.True(privCmd.Succeeded);
            JsonObject privJson = JsonNode.Parse(privCmd.Message)!.AsObject();
            Assert.Equal("butler", privJson["priv-camp"]!["hidden_culprit"]!.GetValue<string>());
            Assert.False(privJson["priv-camp"]!.AsObject().ContainsKey("public_hint"));

            // 5. Own script mutates private state, saves, reloads, and keeps exact private value.
            var playRes = debug.Play("reveal-secret");
            Assert.True(playRes.Succeeded);
            byte[] savedBytes = System.Text.Encoding.UTF8.GetBytes(SaveFile.ToJson(session.Runner!.State, session.Set!));
            List<ModuleDiagnostic> loadProblems = [];
            CampaignState? reloaded = SaveFile.Read(savedBytes, "save.json", session.Set!, loadProblems);
            Assert.NotNull(reloaded);
            Assert.Empty(loadProblems);

            CampaignRunner reloadedRunner = new(session.Rules!, reloaded!);
            List<PlayFact> checkFacts = reloadedRunner.Execute("check-secret", DeterministicRandom.Shared);
            Assert.Contains(checkFacts, f => f.Describe().Contains("culprit=duchess;notes=1", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void PanelBindingPrivateScriptStateField_FailsModuleValidationWithClearDiagnostic()
    {
        using TempModules scratch = new();
        string badPanel = """
            {
              "type": "panel",
              "id": "leak_panel",
              "title": "Leak",
              "source": "scripts",
              "body": [
                { "kind": "text", "text": "Culprit: {hidden_culprit}" }
              ]
            }
            """;
        (_, _, string campDir) = CreatePrivateStateModules(scratch, badPanel);

        ModuleSet loaded = ModuleSets.Load(campDir, [scratch.Root], TalesDomains.Default);
        Assert.False(loaded.IsValid);
        ModuleDiagnostic diag = Assert.Single(loaded.Diagnostics, d => d.Rule == "panel.private-state");
        Assert.Equal("priv-camp", diag.Module);
        Assert.Contains("defs.json", diag.File ?? "", StringComparison.Ordinal);
        Assert.Contains("hidden_culprit", diag.Message, StringComparison.Ordinal);
        Assert.Contains(".text", diag.JsonPath ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public void PanelBindingPrivateScriptState_CatchesChoiceLabel_GridTone_DynamicTabsId_And_UnshadowedRowFallback_WhileAllowingShadowedRowFields()
    {
        using TempModules scratch = new();
        string mixedPanel = """
            {
              "type": "panel",
              "id": "scoped_panel",
              "title": "Scoped",
              "source": "scripts",
              "body": [
                {
                  "kind": "choice",
                  "name": "target",
                  "options": "targets",
                  "label": "{hidden_culprit}",
                  "text": "{name}"
                },
                {
                  "kind": "grid",
                  "cells": "cells",
                  "row": "row",
                  "col": "col",
                  "label": "{hidden_culprit}",
                  "tone": "$.hidden_culprit"
                },
                {
                  "kind": "tabs",
                  "items": "targets",
                  "id": "$.hidden_culprit",
                  "title": "{name}",
                  "body": [
                    { "kind": "text", "text": "Fallback: {hidden_culprit}" }
                  ]
                },
                {
                  "kind": "list",
                  "items": "cells",
                  "label": "{hidden_culprit}"
                }
              ]
            }
            """;
        string extraState = """
              "targets": {
                "type": { "list": { "record": { "name": "string" } } },
                "default": [{ "name": "Guard" }]
              },
              "cells": {
                "type": { "list": { "record": { "row": "number", "col": "number", "name": "string", "hidden_culprit": "string" } } },
                "default": [{ "row": 0, "col": 0, "name": "Safe", "hidden_culprit": "row-local" }]
              }
            """;
        (_, _, string campDir) = CreatePrivateStateModules(scratch, mixedPanel, extraState);

        ModuleSet loaded = ModuleSets.Load(campDir, [scratch.Root], TalesDomains.Default);
        Assert.False(loaded.IsValid);
        List<ModuleDiagnostic> privDiags = loaded.Diagnostics.Where(d => d.Rule == "panel.private-state").ToList();
        Assert.Equal(4, privDiags.Count);
        Assert.Contains(privDiags, d => d.JsonPath?.EndsWith(".body[0].label", StringComparison.Ordinal) == true); // choice.label is parent-scoped!
        Assert.Contains(privDiags, d => d.JsonPath?.EndsWith(".body[1].tone", StringComparison.Ordinal) == true);  // grid.tone direct path $.hidden_culprit!
        Assert.Contains(privDiags, d => d.JsonPath?.EndsWith(".body[2].id", StringComparison.Ordinal) == true);    // dynamic tabs.id direct path $.hidden_culprit!
        Assert.Contains(privDiags, d => d.JsonPath?.EndsWith(".body[2].body[0].text", StringComparison.Ordinal) == true); // unshadowed row fallback on targets!

        // Valid shadowed row-local fields on cells (grid.label and list.label) must NOT be flagged!
        Assert.DoesNotContain(privDiags, d => d.JsonPath?.EndsWith(".body[1].label", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(privDiags, d => d.JsonPath?.EndsWith(".body[3].label", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void PanelBindingPrivateScriptState_AllowsListPicks_GridAxisLabels_And_LiteralBadgeTones_WhileRejectingExplicitRootPrivatePaths()
    {
        using TempModules scratch = new();
        string extraState = """
              "targets": {
                "type": { "list": { "record": { "name": "string" } } },
                "default": [{ "name": "Guard" }]
              },
              "cells": {
                "type": { "list": { "record": { "r": "number", "c": "number", "name": "string" } } },
                "default": [{ "r": 0, "c": 0, "name": "Safe" }]
              },
              "target": { "type": "string", "default": "secret-target", "private": true },
              "row": { "type": "number", "default": 9, "private": true },
              "col": { "type": "number", "default": 9, "private": true },
              "good": { "type": "string", "default": "secret-good", "private": true }
            """;

        string validPanel = """
            {
              "type": "panel",
              "id": "valid_pick_axis_badge",
              "title": "Valid",
              "source": "scripts",
              "body": [
                {
                  "kind": "list",
                  "items": "targets",
                  "label": "{name}",
                  "pick": "target",
                  "badges": [
                    { "text": "Ready", "tone": "good" }
                  ]
                },
                {
                  "kind": "text",
                  "text": "Picked: {target.name}"
                },
                {
                  "kind": "grid",
                  "cells": "cells",
                  "row": "r",
                  "col": "c",
                  "label": "{name} ({row},{col})",
                  "rows_label": "Rank {row}",
                  "cols_label": "File {col}",
                  "empty": "{row}:{col}",
                  "pick": "slot",
                  "place": {
                    "label": "Check {to.row} ({row},{col})",
                    "command": "check-secret {from.name} {to.row}"
                  }
                }
              ]
            }
            """;
        (_, _, string validCampDir) = CreatePrivateStateModules(scratch, validPanel, extraState);
        ModuleSet validLoaded = ModuleSets.Load(validCampDir, [scratch.Root], TalesDomains.Default);
        Assert.True(validLoaded.IsValid, string.Join(Environment.NewLine, validLoaded.Diagnostics));

        // Explicit root paths to those same private fields (`$.target`, `$.row`, `$.good`) MUST still be rejected!
        using TempModules scratchBad = new();
        string explicitRootPanel = """
            {
              "type": "panel",
              "id": "explicit_root_leak",
              "title": "Leak",
              "source": "scripts",
              "body": [
                {
                  "kind": "list",
                  "items": "targets",
                  "label": "{name}",
                  "pick": "target"
                },
                {
                  "kind": "text",
                  "text": "Leaked: {$.target}"
                },
                {
                  "kind": "grid",
                  "cells": "cells",
                  "row": "r",
                  "col": "c",
                  "label": "{name}",
                  "rows_label": "Rank {$.row}",
                  "tone": "$.good",
                  "pick": "slot",
                  "place": {
                    "label": "Leak {$.target}",
                    "command": "check-secret {from.name} {to.row}"
                  }
                }
              ]
            }
            """;
        (_, _, string badCampDir) = CreatePrivateStateModules(scratchBad, explicitRootPanel, extraState);
        ModuleSet badLoaded = ModuleSets.Load(badCampDir, [scratchBad.Root], TalesDomains.Default);
        Assert.False(badLoaded.IsValid);
        List<ModuleDiagnostic> badDiags = badLoaded.Diagnostics.Where(d => d.Rule == "panel.private-state").ToList();
        Assert.Equal(4, badDiags.Count);
        Assert.Contains(badDiags, d => d.JsonPath?.EndsWith(".body[1].text", StringComparison.Ordinal) == true);
        Assert.Contains(badDiags, d => d.JsonPath?.EndsWith(".body[2].rows_label", StringComparison.Ordinal) == true);
        Assert.Contains(badDiags, d => d.JsonPath?.EndsWith(".body[2].tone", StringComparison.Ordinal) == true);
        Assert.Contains(badDiags, d => d.JsonPath?.EndsWith(".body[2].place.label", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void SessionProjection_BodyMotionClockStepReusesUnchangedSlicesAndPreservesParity()
    {
        using TempModules scratch = new();
        string artDir = scratch.Manifest("inc-art", """
            { "format": 1, "id": "inc-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        string rulesDir = Path.Combine(scratch.Root, "inc-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        { "format": 1, "id": "inc-rules", "kind": "ruleset", "version": "1.0.0", "title": "Inc Rules", "requires": [], "provenance": "Test." }
        """);
        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
        [
          { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18 },
          { "type": "track", "id": "hp", "name": "HP", "max": "10" },
          { "type": "currency", "id": "gold", "name": "Gold" },
          {
            "type": "combat",
            "id": "standard",
            "name": "Standard",
            "track": "hp",
            "defeated": "self.hp <= 0",
            "dead": "never",
            "initiative_mode": "elective",
            "round_seconds": 6,
            "budget": [{ "id": "action", "per_turn": 1 }]
          },
          {
            "type": "character",
            "id": "hero",
            "name": "Hero",
            "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
            "stats": { "str": "14" }
          },
          {
            "type": "character",
            "id": "scout",
            "name": "Scout",
            "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
            "stats": { "str": "10" }
          },
          { "type": "body", "id": "party_unit", "name": "Party", "faction": "party", "step_ms": 200 },
          { "type": "body", "id": "unit", "name": "Scout", "faction": "foes", "step_ms": 200 }
        ]
        """);

        string campDir = Path.Combine(scratch.Root, "inc-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "inc-camp",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Inc Camp",
          "provenance": "Test.",
          "requires": [
            { "id": "inc-rules", "version": ">=1.0.0" },
            { "id": "inc-art", "version": ">=0.1.0" }
          ]
        }
        """);
        File.WriteAllText(Path.Combine(campDir, "defs.json"), """
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "Arena",
            "party": { "min": 1, "max": 4 },
            "starting_party": ["inc-rules:hero"],
            "start": { "area": "yard", "entry": "start" }
          },
          {
            "type": "area",
            "id": "yard",
            "name": "Yard",
            "clock": { "mode": "real_time" },
            "map": [
              "+--+--+--+--+--+--+",
              "|                 |",
              "+--+--+--+--+--+--+"
            ],
            "entries": { "start": { "at": [0, 0], "facing": "east" } }
          },
          {
            "type": "tactics",
            "id": "yard_tactics",
            "area": "yard",
            "bodies": [
              { "id": "party", "name": "Party", "body": "inc-rules:party_unit", "party": true },
              { "id": "foe_1", "name": "Scout", "body": "inc-rules:unit", "at": [5, 0], "facing": "west", "members": [{ "character": "inc-rules:scout" }] }
            ]
          }
        ]
        """);

        List<string> containers = new[] { rulesDir, artDir, campDir }
            .Select(dir => EngineContentTests.Pack(dir, scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = Path.Combine(scratch.Root, "store") });
        host.Call(engine =>
        {
            GameSession session = new(new ModuleLibrary(_ => containers.Select(p => ProductContentBundle.OpenContainer(engine.Content, p)).ToList()));
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("inc-camp", "1").Succeeded);

            // Initial build populates all caches.
            JsonObject initial = SessionProjection.Build(session);
            SessionProjectionCache cache = session.ProjectionCache;
            int skinBefore = cache.SkinRebuilds;
            int modulesBefore = cache.ModulesRebuilds;
            int partyBefore = cache.PartyRebuilds;
            int invBefore = cache.InventoryRebuilds;
            int mapBefore = cache.MapRebuilds;
            int worldUiBefore = cache.WorldUiRebuilds;
            int staticSlicesBefore = cache.StaticSlicesRebuilds;
            int tacticsBefore = cache.TacticsRebuilds;

            // Give foe_1 an in-progress motion and advance the real clock so PassClock moves the body with 0 facts (VisualVersion++).
            CampaignState state = session.Runner!.State;
            TacticsState tactics = TacticsDomain.StateOf(state.Domains);
            TacticalBody foe = tactics.Areas[state.Area.QualifiedId]["foe_1"];
            foe.Motion = new BodyMotion("step", 4, 0, Facing.West, foe.Slots.ToList(), state.Clock.PresentMs, state.Clock.PresentMs + 40);

            bool changed = session.AdvanceClock(engine, 4, 1.0 / 60.0);
            Assert.True(changed);
            Assert.Equal(4, foe.X);

            JsonObject afterMove = SessionProjection.Build(session);

            // Unchanged slices MUST be reused without rebuilding!
            Assert.Equal(skinBefore, cache.SkinRebuilds);
            Assert.Equal(modulesBefore, cache.ModulesRebuilds);
            Assert.Equal(partyBefore, cache.PartyRebuilds);
            Assert.Equal(invBefore, cache.InventoryRebuilds);
            Assert.Equal(mapBefore, cache.MapRebuilds);
            Assert.Equal(worldUiBefore, cache.WorldUiRebuilds);
            Assert.Equal(staticSlicesBefore, cache.StaticSlicesRebuilds);

            // Motion-dependent tactics & actors MUST have updated!
            Assert.Equal(tacticsBefore + 1, cache.TacticsRebuilds);
            JsonObject movedFoe = afterMove["actors"]!.AsArray()
                .Select(n => n!.AsObject())
                .Single(a => a["id"]?.GetValue<string>() == "foe_1");
            Assert.Equal(4, movedFoe["x"]!.GetValue<int>());

            // Semantic parity: invalidating the cache and rebuilding from scratch produces identical JSON.
            cache.InvalidateAll();
            JsonObject fresh = SessionProjection.Build(session);
            Assert.Equal(fresh.ToJsonString(), afterMove.ToJsonString());

            // ProjectionOptions.ForUi omits terrainMap and localNav, while tales.observe summary still returns them.
            JsonObject uiProj = SessionProjection.Build(session, options: ProjectionOptions.ForUi);
            Assert.Null(uiProj["terrainMap"]);
            Assert.Null(uiProj["localNav"]);
            var obs = debug.Observe("summary");
            Assert.True(obs.Succeeded);
            JsonObject obsObj = JsonNode.Parse(obs.Message)!.AsObject();
            Assert.NotNull(obsObj["localNav"]);
            Assert.NotNull(obsObj["terrainMap"]);
        });
    }

    [Fact]
    public void SessionProjectionCache_ReviewRegressions_MovementMode_MemoriseReplace_TacticsView_ReadyMs_And_ScalarItemCost()
    {
        using TempModules scratch = new();
        string artDir = scratch.Manifest("reg-art", """
            { "format": 1, "id": "reg-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        string rulesDir = Path.Combine(scratch.Root, "reg-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        { "format": 1, "id": "reg-rules", "kind": "ruleset", "version": "1.0.0", "title": "Reg Rules", "requires": [], "provenance": "Test." }
        """);
        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
        [
          { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18 },
          { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
          { "type": "track", "id": "slots1", "name": "L1 Slots", "max": "1" },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "slot", "id": "hand", "name": "Hand", "kinds": ["weapon"], "count": 1 },
          { "type": "item", "id": "long_sword", "name": "Long Sword", "kind": "weapon", "weight": 4, "cost": 15, "currency": "gold" },
          { "type": "item", "id": "chain_mail", "name": "Chain Mail", "kind": "armour", "weight": 20, "cost": 75, "currency": "gold" },
          {
            "type": "spell",
            "id": "spark",
            "name": "Spark",
            "lists": { "mage": 1 },
            "cost": { "slots1": "1" },
            "range": "touch",
            "duration": "instant",
            "area": "1",
            "casting_time": "1",
            "field": { "target": "self", "text": "Spark." },
            "description": "Spark."
          },
          {
            "type": "spell",
            "id": "chill",
            "name": "Chill",
            "lists": { "mage": 1 },
            "cost": { "slots1": "1" },
            "range": "touch",
            "duration": "instant",
            "area": "1",
            "casting_time": "1",
            "field": { "target": "self", "text": "Chill." },
            "description": "Chill."
          },
          {
            "type": "timed_action",
            "id": "jab",
            "name": "Jab",
            "effect_ms": "10",
            "recovery_ms": "10",
            "actor_cooldown_ms": "80"
          },
          {
            "type": "class",
            "id": "mage",
            "name": "Mage",
            "prepares_spells": true,
            "spell_slots": [[1]],
            "levels": [{ "xp": 0, "hp": "10" }]
          },
          {
            "type": "combat",
            "id": "standard",
            "name": "Standard",
            "track": "hp",
            "defeated": "self.hp <= 0",
            "dead": "never",
            "initiative_mode": "elective",
            "round_seconds": 6,
            "budget": [{ "id": "action", "per_turn": 1 }]
          },
          {
            "type": "character",
            "id": "hero",
            "name": "Hero",
            "vitals": { "tracks": { "hp": { "current": 20, "max": 20 }, "slots1": { "current": 1, "max": 1 } } },
            "stats": { "str": "14" },
            "progression": { "levels": [{ "class": "mage", "gain": 10 }] },
            "spells": { "known": ["spark", "chill"] },
            "belongings": {
              "equipment": ["long_sword"],
              "pack": ["chain_mail"]
            }
          },
          {
            "type": "character",
            "id": "scout",
            "name": "Scout",
            "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
            "stats": { "str": "10" }
          },
          { "type": "body", "id": "party_unit", "name": "Party", "faction": "party", "step_ms": 200, "actions": ["jab"] },
          { "type": "body", "id": "unit", "name": "Scout", "faction": "foes", "step_ms": 200 }
        ]
        """);

        string campDir = Path.Combine(scratch.Root, "reg-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "reg-camp",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Reg Camp",
          "provenance": "Test.",
          "requires": [
            { "id": "reg-rules", "version": ">=1.0.0" },
            { "id": "reg-art", "version": ">=0.1.0" }
          ],
          "scripts": {
            "files": ["scripts/views.ts"]
          }
        }
        """);
        Directory.CreateDirectory(Path.Combine(campDir, "scripts"));
        File.WriteAllText(Path.Combine(campDir, "scripts", "views.ts"), """
            project("foe_tracker", { reads: ["tactics"] }, (_state, slices) => {
              const tac = slices.tactics as { bodies?: Array<{ id: string; x: number }> } | null;
              const foe = tac?.bodies?.find((b) => b.id === "foe_1") ?? null;
              return { foe_x: foe ? foe.x : -1 };
            });
            """);
        File.WriteAllText(Path.Combine(campDir, "defs.json"), """
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "Arena",
            "party": { "min": 1, "max": 4 },
            "starting_party": ["reg-rules:hero"],
            "start": { "area": "yard", "entry": "start" }
          },
          {
            "type": "area",
            "id": "yard",
            "name": "Yard",
            "clock": { "mode": "real_time" },
            "continuous": { "bounds": { "min": [0, 0, -1], "max": [10, 10, 5] }, "eye_height": 1.6, "body_radius": 0.35, "body_height": 1.8, "movement_mode": "free" },
            "map": [
              "+--+--+--+--+--+--+",
              "|                 |",
              "+--+--+--+--+--+--+"
            ],
            "entries": { "start": { "at": [0, 0], "facing": "east", "pos": [0.5, 0.5, 0.0], "yaw": 0.0 } }
          },
          {
            "type": "tactics",
            "id": "yard_tactics",
            "area": "yard",
            "bodies": [
              { "id": "party", "name": "Party", "body": "reg-rules:party_unit", "party": true },
              { "id": "foe_1", "name": "Scout", "body": "reg-rules:unit", "at": [5, 0], "facing": "west", "members": [{ "character": "reg-rules:scout" }] }
            ]
          }
        ]
        """);

        List<string> containers = new[] { rulesDir, artDir, campDir }
            .Select(dir => EngineContentTests.Pack(dir, scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions { PersistenceRoot = Path.Combine(scratch.Root, "store") });
        host.Call(engine =>
        {
            GameSession session = new(new ModuleLibrary(_ => containers.Select(p => ProductContentBundle.OpenContainer(engine.Content, p)).ToList()));
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("reg-camp", "1").Succeeded);

            // R12135-2: Scalar cost + currency projects non-null value and valueNumber for both equipped and pack items!
            JsonObject initial = SessionProjection.Build(session);
            JsonObject equippedSword = initial["party"]![0]!["slots"]![0]!["items"]![0]!.AsObject();
            Assert.Equal(15m, equippedSword["valueNumber"]!.GetValue<decimal>());
            Assert.Equal("15 Gold", equippedSword["value"]!.GetValue<string>());
            JsonObject packMail = (initial["party"]![0]!["pack"] ?? initial["packs"]!["cells"])![0]!.AsObject();
            Assert.Equal(75m, packMail["valueNumber"]!.GetValue<decimal>());
            Assert.Equal("75 Gold", packMail["value"]!.GetValue<string>());

            // R12128-1: Stationary `movement toggle` immediately updates slices.continuous.movement_mode!
            Assert.Equal("free", initial["slices"]!["continuous"]!["movement_mode"]!.GetValue<string>());
            Assert.True(debug.Play("movement toggle").Succeeded);
            JsonObject afterToggle = SessionProjection.Build(session);
            Assert.Equal("step", afterToggle["slices"]!["continuous"]!["movement_mode"]!.GetValue<string>());

            // R12128-2: Replacing memorised spell with another of same cost & count immediately updates party.memorised and preserves prepared!
            Assert.True(debug.Play("memorise 1 spark").Succeeded);
            JsonObject afterMem1 = SessionProjection.Build(session);
            Assert.Equal("reg-rules:spark", afterMem1["party"]![0]!["memorised"]![0]!["id"]!.GetValue<string>());
            Assert.True(debug.Play("memorise 1 chill").Succeeded);
            JsonObject afterMem2 = SessionProjection.Build(session);
            Assert.Equal("reg-rules:chill", afterMem2["party"]![0]!["memorised"]![0]!["id"]!.GetValue<string>());
            session.ProjectionCache.InvalidateAll();
            JsonObject freshMem2 = SessionProjection.Build(session);
            Assert.Equal(freshMem2["party"]!.ToJsonString(), afterMem2["party"]!.ToJsonString());

            // R12128-3: Script view declaring reads: ["tactics"] updates immediately on a motion-only clock step!
            CampaignState state = session.Runner!.State;
            TacticsState tactics = TacticsDomain.StateOf(state.Domains);
            TacticalBody foe = tactics.Areas[state.Area.QualifiedId]["foe_1"];
            Assert.Equal(5m, afterMem2["slices"]!["views"]!["reg-camp:foe_tracker"]!["foe_x"]!.GetValue<decimal>());
            foe.Motion = new BodyMotion("step", 4, 0, Facing.West, foe.Slots.ToList(), state.Clock.PresentMs, state.Clock.PresentMs + 40);
            Assert.True(session.AdvanceClock(engine, 4, 1.0 / 60.0));
            JsonObject afterMove = SessionProjection.Build(session);
            Assert.Equal(4m, afterMove["slices"]!["views"]!["reg-camp:foe_tracker"]!["foe_x"]!.GetValue<decimal>());

            // R12128-4: Using an action with actor_cooldown_ms > action phases and crossing ReadyMs via quiet stationary clock steps!
            Assert.True(debug.Play("act jab all").Succeeded);
            // Advance 2 frames (~33ms) so effect_ms + recovery_ms (20ms) complete while actor_cooldown_ms (80ms) still holds ReadyMs!
            session.AdvanceClock(engine, 2, 1.0 / 60.0);
            JsonObject whileWaiting = SessionProjection.Build(session);
            JsonObject jabWaiting = whileWaiting["slices"]!["tactics"]!["actions"]!.AsArray()
                .Select(n => n!.AsObject())
                .Single(a => a["id"]?.GetValue<string>() == "jab");
            Assert.False(jabWaiting["available"]!.GetValue<bool>());
            Assert.Empty(jabWaiting["ready_actors"]!.AsArray());

            // Advance quiet stationary clock steps past ReadyMs (+100ms) with no move or command!
            session.AdvanceClock(engine, 6, 1.0 / 60.0);
            JsonObject afterCooldown = SessionProjection.Build(session);
            JsonObject jabReady = afterCooldown["slices"]!["tactics"]!["actions"]!.AsArray()
                .Select(n => n!.AsObject())
                .Single(a => a["id"]?.GetValue<string>() == "jab");
            Assert.True(jabReady["available"]!.GetValue<bool>());
            Assert.Contains(jabReady["ready_actors"]!.AsArray(), n => n?.GetValue<string>() == "Hero");
        });
    }

    [Fact]
    public void TextFactMetadata_AndCanonicalTraceEmitter_RoundTripAndDetectExplicitRawStateDiffs()
    {
        // 1. Existing TextFact(string) callers stay 100% compatible.
        TextFact plain = new("Plain narration.");
        Assert.Equal("Plain narration.", plain.Describe());
        Assert.Null(plain.MessageId);
        Assert.False(plain.PageWait);
        Assert.Null(plain.Details);

        TextFact tagged = new("You hear a faint hum.", "msg_0042", PageWait: true);
        Assert.Equal("msg_0042", tagged.MessageId);
        Assert.True(tagged.PageWait);
        Assert.NotNull(tagged.Details);

        // 2. End-to-end seeded `tales play --trace <path.jsonl>` with message_id/page_wait, maps/bitsets, and raw_state catalog view.
        using TempModules scratch = new();
        scratch.Manifest("trace-art", """
            { "format": 1, "id": "trace-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);

        string rulesDir = Path.Combine(scratch.Root, "trace-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
        { "format": 1, "id": "trace-rules", "kind": "ruleset", "version": "1.0.0", "title": "Trace Rules", "requires": [], "provenance": "Test." }
        """);
        File.WriteAllText(Path.Combine(rulesDir, "defs.json"), """
        [
          { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18 },
          { "type": "track", "id": "hp", "name": "HP", "max": "10" },
          {
            "type": "character",
            "id": "hero",
            "name": "Hero",
            "vitals": { "tracks": { "hp": { "current": 12, "max": 12 } } },
            "stats": { "str": "14" }
          }
        ]
        """);

        string campDir = Path.Combine(scratch.Root, "trace-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
        {
          "format": 1,
          "id": "trace-camp",
          "kind": "campaign",
          "version": "1.0.0",
          "title": "Trace Camp",
          "provenance": "Test.",
          "requires": [
            { "id": "trace-rules", "version": ">=1.0.0" },
            { "id": "trace-art", "version": ">=0.1.0" }
          ],
          "scripts": {
            "files": ["scripts/trace_ops.ts"],
            "state": {
              "step_counter": 0
            }
          }
        }
        """);

        WriteCompiledScript(campDir, "trace_ops", """
            command("probe", (words, state) => {
              const lead = party().members[0].id;
              set("step_counter", state.step_counter + 1);
              op({ op: "map_set", scope: "character:" + lead, map: "skills", key: "sword", value: 18 });
              op({ op: "bit_set", scope: "character:" + lead, bitset: "known_spells", index: 7, value: true });
              op({ op: "bit_set", scope: "area", bitset: "level_flags", index: 3, value: true });
              op({ op: "emit_text", text: "The obelisk pulses.", message_id: "w7.msg.0017", page_wait: true });
            });
            project("raw_state", (state) => ({
              counter: state.step_counter,
              tag: "oracle-ready"
            }));
            """);

        File.WriteAllText(Path.Combine(campDir, "defs.json"), """
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "Trace Test",
            "party": { "min": 1, "max": 4 },
            "starting_party": ["trace-rules:hero"],
            "start": { "area": "vault", "entry": "start" }
          },
          {
            "type": "event",
            "id": "intro",
            "kind": "text",
            "text": "Welcome to the vault.",
            "message_id": "w7.msg.0001",
            "page_wait": true
          },
          {
            "type": "area",
            "id": "vault",
            "name": "Vault",
            "map": ["+--+--+", "|     |", "+--+--+"],
            "entries": { "start": { "at": [0, 0], "facing": "north" } },
            "triggers": [{ "at": [0, 0], "event": "intro", "once": true }]
          }
        ]
        """);

        string scriptFile = Path.Combine(scratch.Root, "run.script");
        File.WriteAllText(scriptFile, "probe\n");
        string traceJsonlPath = Path.Combine(scratch.Root, "actual.jsonl");
        string traceJsonPath = Path.Combine(scratch.Root, "actual.json");

        StringWriter out1 = new();
        int exit1 = TalesCli.Run(["play", "--campaign", campDir, "--modules", scratch.Root, "--seed", "42", "--script", scriptFile, "--trace", traceJsonlPath, "--json"], out1, scratch.Root);
        Assert.True(exit1 == TalesCli.Ok, out1.ToString());
        Assert.True(File.Exists(traceJsonlPath));

        // JSON transcript preserves exact message metadata while remaining compatible for plain text facts.
        using (JsonDocument playDoc = JsonDocument.Parse(out1.ToString()))
        {
            string rawPlay = out1.ToString();
            Assert.Contains("w7.msg.0017", rawPlay, StringComparison.Ordinal);
            Assert.Contains("\"page_wait\": true", rawPlay, StringComparison.Ordinal);
        }

        StringWriter out2 = new();
        int exit2 = TalesCli.Run(["play", "--campaign", campDir, "--modules", scratch.Root, "--seed", "42", "--script", scriptFile, "--trace-out", traceJsonPath], out2, scratch.Root);
        Assert.Equal(TalesCli.Ok, exit2);
        Assert.True(File.Exists(traceJsonPath));

        TraceDocument actualJsonl = CanonicalTraceEmitter.ReadJsonLines(File.ReadAllText(traceJsonlPath));
        TraceDocument actualJson = CanonicalTraceEmitter.ReadJson(File.ReadAllText(traceJsonPath));

        // Both formats match identically.
        TraceComparisonResult selfMatch = TraceComparer.Compare(actualJsonl, actualJson);
        Assert.True(selfMatch.Equal);
        Assert.Empty(selfMatch.HeaderDiffs);
        Assert.Empty(selfMatch.StepDiffs);

        // Verify emitted TextFact metadata + raw-state snapshots (character maps/bitsets, area bitsets, module raw_state catalog).
        TraceStepRecord probeStep = actualJsonl.Steps.Single(s => s.Input == "probe");
        TraceFactRecord textRecord = Assert.Single(probeStep.Facts, f => f.Kind == "text" && f.MessageId == "w7.msg.0017");
        Assert.Equal("The obelisk pulses.", textRecord.Text);
        Assert.True(textRecord.PageWait);

        // Verify step raw_state_diff captured the exact character map, bitset, area bitset, and script counter changes.
        Assert.Contains(probeStep.RawStateDiff, d => d.Path.Contains(".maps.skills", StringComparison.Ordinal));
        Assert.Contains(probeStep.RawStateDiff, d => d.Path.Contains(".bitsets.known_spells", StringComparison.Ordinal));
        Assert.Contains(probeStep.RawStateDiff, d => d.Path.Contains("bitsets.area.trace-camp:vault", StringComparison.Ordinal));
        Assert.Contains(probeStep.RawStateDiff, d => d.Path == "catalog.trace-camp.counter");

        // Compare against a mutated oracle trace and verify explicit raw-state & message_id diff detection!
        JsonObject mutatedDoc = JsonNode.Parse(CanonicalTraceEmitter.WriteJson(actualJson))!.AsObject();
        JsonObject mutatedStep = mutatedDoc["steps"]![1]!.AsObject();
        mutatedStep["raw_state"]!["catalog"]!["trace-camp"]!["counter"] = 99;
        mutatedStep["raw_state"]!["bitsets"]!["area"]!["trace-camp:vault"]!["level_flags"] = new JsonArray(3, 9);
        foreach (JsonNode? fn in mutatedStep["facts"]!.AsArray())
        {
            if (fn is JsonObject fo && fo["message_id"]?.GetValue<string>() == "w7.msg.0017")
            {
                fo["page_wait"] = false;
            }
        }

        TraceDocument oracleMismatch = CanonicalTraceEmitter.ReadJson(mutatedDoc.ToJsonString());
        TraceComparisonResult comparison = TraceComparer.Compare(oracleMismatch, actualJsonl);
        Assert.False(comparison.Equal);
        TraceStepDiff stepDiff = Assert.Single(comparison.StepDiffs);
        Assert.Contains(stepDiff.FactDiffs, d => d.Contains("page_wait", StringComparison.Ordinal));
        Assert.Contains(stepDiff.RawStateDiffs, d => d.Path == "catalog.trace-camp.counter");
        Assert.Contains(stepDiff.RawStateDiffs, d => d.Path.Contains("bitsets.area.trace-camp:vault.level_flags", StringComparison.Ordinal));

        // Isolated Rolls mutation (identical total/text, different die faces) must be caught by TraceComparer.Compare!
        TraceDocument rollBase = new(
            TraceDocument.CurrentFormat,
            42,
            "trace-camp:main",
            [
                new TraceStepRecord(
                    0,
                    "attack",
                    [new TraceFactRecord("check", "Attack succeeded (7).", Rolls: ["2d6 = [3, 4] (7)"], Details: new JsonObject { ["check"] = new JsonObject { ["total"] = 7, ["tier"] = "hit" } })],
                    RawStateSnapshot.Empty,
                    []),
            ]);
        TraceDocument rollDiff = new(
            TraceDocument.CurrentFormat,
            42,
            "trace-camp:main",
            [
                new TraceStepRecord(
                    0,
                    "attack",
                    [new TraceFactRecord("check", "Attack succeeded (7).", Rolls: ["2d6 = [2, 5] (7)"], Details: new JsonObject { ["check"] = new JsonObject { ["total"] = 7, ["tier"] = "hit" } })],
                    RawStateSnapshot.Empty,
                    []),
            ]);
        TraceComparisonResult rollCmp = TraceComparer.Compare(rollBase, rollDiff);
        Assert.False(rollCmp.Equal);
        TraceStepDiff rollStepDiff = Assert.Single(rollCmp.StepDiffs);
        Assert.Contains(rollStepDiff.FactDiffs, d => d.Contains("fact[0].rolls[0]", StringComparison.Ordinal) && d.Contains("[3, 4]", StringComparison.Ordinal) && d.Contains("[2, 5]", StringComparison.Ordinal));

        // Isolated Details mutation (identical text/kind/rolls, different structured payload) must also be caught!
        TraceDocument detailDiff = new(
            TraceDocument.CurrentFormat,
            42,
            "trace-camp:main",
            [
                new TraceStepRecord(
                    0,
                    "attack",
                    [new TraceFactRecord("check", "Attack succeeded (7).", Rolls: ["2d6 = [3, 4] (7)"], Details: new JsonObject { ["check"] = new JsonObject { ["total"] = 7, ["tier"] = "crit" } })],
                    RawStateSnapshot.Empty,
                    []),
            ]);
        TraceComparisonResult detailCmp = TraceComparer.Compare(rollBase, detailDiff);
        Assert.False(detailCmp.Equal);
        TraceStepDiff detailStepDiff = Assert.Single(detailCmp.StepDiffs);
        Assert.Contains(detailStepDiff.FactDiffs, d => d.Contains("fact[0].details.check.tier", StringComparison.Ordinal) && d.Contains("\"hit\"", StringComparison.Ordinal) && d.Contains("\"crit\"", StringComparison.Ordinal));
    }
}
