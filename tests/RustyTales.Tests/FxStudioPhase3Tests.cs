using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Debugging;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using Xunit;

namespace RustyTales.Tests;

/// <summary>
/// FX Phase 3 (#11450): <c>source/fx/&lt;id&gt;/</c> workspace contract, <c>tales fx</c> CLI,
/// Engine-backed <see cref="FxPreviewStage"/> + <c>tales.fx.*</c> live-debug commands,
/// and Workbench FX Studio <c>/api/fx/*</c> endpoints.
/// </summary>
public sealed class FxStudioPhase3Tests
{
    private static string RepoRoot => Rules.RepositoryRoot;

    [Fact]
    public void FxWorkspaceCliWorkflowAndZeroGpuRebuild()
    {
        using TempModules temp = new();
        string artDir = Path.Combine(temp.Root, "fx-art");
        temp.Write("fx-art/module.json", """
        {
          "format": 1,
          "id": "fx-art",
          "version": "0.1.0",
          "kind": "assets",
          "title": "FX Studio Test Art",
          "provenance": "Test fixture.",
          "requires": []
        }
        """);
        temp.Write("fx-art/source/style.json", """
        {
          "format": 1,
          "id": "fx-art-style",
          "title": "FX Art Crisp Style",
          "sampling": "nearest",
          "pixelation": { "pixel_art": true, "snap_fx_texels": true },
          "palette": {
            "ramps": {
              "fire": ["#2a0e08", "#e86a24", "#fff4b8"]
            }
          },
          "lighting": {
            "bloom": { "enabled": true, "threshold": 0.9, "intensity": 0.5 }
          }
        }
        """);
        // Keep an unrelated FX in runtime fx.json to prove export preserves sibling definitions in order.
        temp.Write("fx-art/fx.json", """
        [
          {
            "type": "fx",
            "id": "existing_dust",
            "name": "Existing Dust",
            "lights": [ { "color": "#888888", "intensity": 0.5, "range": 2.0 } ]
          }
        ]
        """);

        // 1. tales fx new inherits sampling="nearest" and fire ramp from source/style.json!
        (int code, JsonDocument doc) = RunCliJson("fx", "new", artDir, "hearth_sparks", "--template", "embers", "--target", "fx.json");
        Assert.Equal(0, code);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("fx-art-style", doc.RootElement.GetProperty("styleApplied").GetString());

        FxWorkspaceDetail? detail = FxWorkspace.Load(artDir, "hearth_sparks");
        Assert.NotNull(detail);
        Assert.Equal("nearest", detail!.Fx["particles"]![0]!["sampling"]!.GetValue<string>());
        Assert.Equal("#fff4b8f0", detail.Fx["particles"]![0]!["color_curve"]![0]!["color"]!.GetValue<string>());
        Assert.True(detail.Validation.IsValid);
        Assert.Empty(detail.Validation.Advisories);
        Assert.True(detail.Summary.IsDirty);

        // 2. Add a generation.json draft file and pick a candidate via tales fx drafts --pick
        temp.Write("fx-art/source/fx/hearth_sparks/generation.json", """
        {
          "format": 1,
          "fx_id": "hearth_sparks",
          "kind": "flipbook",
          "selected": null,
          "drafts": [
            { "id": "round1-a", "file": "drafts/a.png", "round": 1, "seed": 101, "verdict": "pending" },
            { "id": "round1-b", "file": "drafts/b.png", "round": 1, "seed": 102, "verdict": "pending" }
          ]
        }
        """);
        (code, doc) = RunCliJson("fx", "drafts", artDir, "hearth_sparks", "--pick", "round1-b", "--note", "Cleaner ember silhouette");
        Assert.Equal(0, code);
        Assert.Equal("round1-b", doc.RootElement.GetProperty("picked").GetString());

        // 3. Add and resolve structured review flags via tales fx flags
        (code, doc) = RunCliJson("fx", "flags", artDir, "hearth_sparks", "--add", "--tag", "too-noisy", "--note", "Drop rate from 14 to 10");
        Assert.Equal(0, code);
        string flagId = doc.RootElement.GetProperty("flag").GetProperty("id").GetString()!;
        Assert.Equal("flag-001", flagId);

        (code, doc) = RunCliJson("fx", "flags", artDir, "--open");
        Assert.Equal(0, code);
        Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());

        (code, doc) = RunCliJson("fx", "flags", artDir, "hearth_sparks", "--resolve", flagId, "--resolution", "Lowered emission rate");
        Assert.Equal(0, code);
        Assert.Equal("resolved", doc.RootElement.GetProperty("flag").GetProperty("status").GetString());

        // 4. Deterministic zero-GPU rebuild exports into fx.json while preserving existing_dust
        (code, doc) = RunCliJson("fx", "rebuild", artDir);
        Assert.Equal(0, code);
        Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());

        JsonArray runtimeFx = JsonNode.Parse(File.ReadAllText(Path.Combine(artDir, "fx.json")))!.AsArray();
        Assert.Equal(2, runtimeFx.Count);
        Assert.Equal("existing_dust", runtimeFx[0]!["id"]!.GetValue<string>());
        Assert.Equal("hearth_sparks", runtimeFx[1]!["id"]!.GetValue<string>());

        // Module validates cleanly after export!
        ModuleSet loaded = ModuleLoader.Load(artDir, [temp.Root]);
        Assert.Empty(loaded.Diagnostics);

        // After export, workspace is no longer dirty
        FxWorkspaceDetail? afterExport = FxWorkspace.Load(artDir, "hearth_sparks");
        Assert.NotNull(afterExport);
        Assert.True(afterExport!.Summary.HasExport);
        Assert.False(afterExport.Summary.IsDirty);

        // 5. Validation flags broken colors and style sampling drift
        JsonObject broken = afterExport.Fx.DeepClone().AsObject();
        broken["particles"]![0]!["sampling"] = "linear";
        broken["particles"]![0]!["color_curve"]![0]!["color"] = "not-a-hex";
        FxWorkspace.SaveFx(artDir, "hearth_sparks", broken.ToJsonString());

        (code, doc) = RunCliJson("fx", "validate", artDir, "hearth_sparks");
        Assert.Equal(TalesCli.Invalid, code);
        JsonElement firstRes = doc.RootElement.GetProperty("results")[0];
        Assert.False(firstRes.GetProperty("ok").GetBoolean());
        Assert.True(firstRes.GetProperty("diagnostics").GetArrayLength() >= 1);
        Assert.Contains(firstRes.GetProperty("advisories").EnumerateArray(), a => a.GetProperty("rule").GetString() == "style.fx.sampling");
    }

    [OptionalSiblingRepoFact("tales-shorts", "modules/wizardry-art/module.json")]
    public void WizardryArtSeededFxWorkspacesValidateCleanly()
    {
        string wizardryArt = Path.Combine(Rules.TalesShortsModulesRoot, "wizardry-art");
        IReadOnlyList<FxWorkspaceSummary> workspaces = FxWorkspace.Discover(wizardryArt);
        Assert.Contains(workspaces, w => w.Id == "catacomb_embers" && w.TargetFile == "fx.json");
        Assert.Contains(workspaces, w => w.Id == "oracle_aura" && w.TargetFile == "fx.json");
        Assert.Contains(workspaces, w => w.Id == "firebolt_impact" && w.TargetFile == "combat_fx.json" && w.DraftCount == 2);

        IReadOnlyList<FxValidationResult> validation = FxWorkspace.Validate(wizardryArt);
        Assert.All(validation, v => Assert.True(v.IsValid, string.Join("; ", v.Diagnostics.Select(d => d.Message))));
    }

    [Fact]
    public void EngineFxPreviewStageAndLiveDebugCommandsDriveRealPrimitives()
    {
        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions());
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => []);

            GameSession session = new(library);
            session.Refresh();
            using SceneView view = new(engine, library);
            TalesDebugModule debug = new(session, engine, () => view.Show(session), view);

            string sampleFx = """
            {
              "type": "fx",
              "id": "catacomb_embers",
              "name": "Catacomb Torch Embers",
              "duration": 0.45,
              "particles": [
                {
                  "mode": "burst",
                  "burst": 20,
                  "max_particles": 32,
                  "blend": "additive",
                  "sampling": "linear",
                  "lifetime": [0.25, 0.55],
                  "velocity_min": [-0.6, 0.2, -0.6],
                  "velocity_max": [0.6, 1.1, 0.6],
                  "softness": 0.12,
                  "size_curve": [ { "age": 0, "value": 0.10 }, { "age": 1, "value": 0.01 } ],
                  "color_curve": [ { "age": 0, "color": "#fff0b8ff" }, { "age": 1, "color": "#ff440000" } ]
                }
              ],
              "lights": [
                { "color": "#ff9e42", "intensity": 2.0, "range": 4.2, "flicker_speed": 5.0, "flicker_amount": 0.2 }
              ]
            }
            """;

            string b64 = "b64:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(sampleFx));
            DebugCommandResult previewRes = debug.FxPreview(b64, "side_view", "0.75", "0.85");
            Assert.True(previewRes.Succeeded, previewRes.Message);
            Assert.True(view.FxPreview.IsActive);
            Assert.Equal("catacomb_embers", view.FxPreview.FxId);
            Assert.Equal("side_view", view.FxPreview.StageMode);
            Assert.Equal(1, view.FxPreview.ActiveEmitterCount);
            Assert.Equal(1, view.FxPreview.ActiveLightCount);
            Assert.Equal(0.75f, view.FxPreview.BloomIntensity, 2);

            // Switch stages, timescale (0.25x slow-mo + pause), step, and trigger burst replay.
            Assert.True(debug.FxStage("tactical").Succeeded);
            Assert.Equal("tactical", view.FxPreview.StageMode);

            Assert.True(debug.FxTimeScale("0.25").Succeeded);
            Assert.Equal(0.25f, view.FxPreview.TimeScale, 2);

            int beforeTrigger = view.FxPreview.TriggerCount;
            Assert.True(debug.FxTrigger().Succeeded);
            Assert.Equal(beforeTrigger + 1, view.FxPreview.TriggerCount);

            Assert.True(debug.FxTimeScale("0").Succeeded);
            Assert.True(debug.FxStep("3").Succeeded);

            // Tick and confirm zero particle diagnostics from Engine presentation.
            for (int f = 0; f < 10; f++)
            {
                view.Advance((ulong)f, 1, 1.0 / 60.0, 1.0 / 60.0);
                view.Tick();
            }

            Assert.Empty(engine.Presentation.Read().ParticleDiagnostics.ToArray());

            // Readout JSON matches expected schema
            DebugCommandResult statusRes = debug.FxStatus();
            Assert.True(statusRes.Succeeded);
            using JsonDocument statusDoc = JsonDocument.Parse(statusRes.Message);
            Assert.True(statusDoc.RootElement.GetProperty("active").GetBoolean());
            Assert.Equal("tactical", statusDoc.RootElement.GetProperty("stage").GetString());

            // Clear preview stage cleanly
            Assert.True(debug.FxClear().Succeeded);
            Assert.False(view.FxPreview.IsActive);
            Assert.Equal(0, view.FxPreview.ActiveEmitterCount);
            Assert.Equal(0, view.FxPreview.ActiveLightCount);
        });
    }

    [Fact]
    public async Task WorkbenchFxStudioApiRoundTrip()
    {
        using TempModules temp = new();
        string artDir = Path.Combine(temp.Root, "studio-art");
        temp.Write("studio-art/module.json", """
        {
          "format": 1,
          "id": "studio-art",
          "version": "0.1.0",
          "kind": "assets",
          "title": "Studio FX Art",
          "provenance": "Test fixture.",
          "requires": []
        }
        """);

        // Copy a real valid PNG draft file for /api/fx/file testing
        byte[] tinyPng = File.ReadAllBytes(Path.Combine(Rules.FixturesRoot, "test-rig-art", "fx", "scorch_mark.png"));

        using WorkbenchServer server = new(
            artDir,
            [temp.Root],
            [],
            TalesDomains.Default,
            host: "127.0.0.1",
            port: 0);
        server.Start();

        using HttpClient http = new() { BaseAddress = new Uri(server.Url) };

        // 1. Create a new FX workspace via POST /api/fx/new
        HttpResponseMessage newResp = await http.PostAsJsonAsync("api/fx/new", new
        {
            module = "studio-art",
            id = "arcane_spark",
            template = "aura",
            targetFile = "fx.json",
        });
        Assert.True(newResp.IsSuccessStatusCode, await newResp.Content.ReadAsStringAsync());

        // 2. List workspaces via GET /api/fx/list
        JsonObject listDoc = (await http.GetFromJsonAsync<JsonObject>("api/fx/list"))!;
        Assert.True(listDoc["ok"]!.GetValue<bool>());
        Assert.Single(listDoc["workspaces"]!.AsArray());
        Assert.Equal("arcane_spark", listDoc["workspaces"]![0]!["id"]!.GetValue<string>());

        // 3. Save a live tweak via POST /api/fx/save
        JsonObject showDoc = (await http.GetFromJsonAsync<JsonObject>("api/fx/show?module=studio-art&id=arcane_spark"))!;
        JsonObject fxObj = showDoc["detail"]!["fx"]!.AsObject().DeepClone().AsObject();
        fxObj["particles"]![0]!["rate"] = 42;
        HttpResponseMessage saveResp = await http.PostAsJsonAsync("api/fx/save", new
        {
            module = "studio-art",
            id = "arcane_spark",
            fx = fxObj,
            pushPreview = false,
        });
        Assert.True(saveResp.IsSuccessStatusCode, await saveResp.Content.ReadAsStringAsync());
        JsonObject savedJson = (await saveResp.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(42, savedJson["detail"]!["fx"]!["particles"]![0]!["rate"]!.GetValue<int>());

        // 4. Pin and resolve a review flag via POST /api/fx/flags
        HttpResponseMessage flagResp = await http.PostAsJsonAsync("api/fx/flags", new
        {
            module = "studio-art",
            id = "arcane_spark",
            action = "add",
            tag = "color-off",
            note = "Shift core toward teal",
        });
        Assert.True(flagResp.IsSuccessStatusCode, await flagResp.Content.ReadAsStringAsync());
        JsonObject flagJson = (await flagResp.Content.ReadFromJsonAsync<JsonObject>())!;
        string flagId = flagJson["flag"]!["id"]!.GetValue<string>();

        HttpResponseMessage resolveResp = await http.PostAsJsonAsync("api/fx/flags", new
        {
            module = "studio-art",
            id = "arcane_spark",
            action = "resolve",
            flagId,
            resolution = "Tinted ramp to teal",
        });
        Assert.True(resolveResp.IsSuccessStatusCode);

        // 5. Draft picker + file serving via GET /api/fx/file and POST /api/fx/draft-pick
        string draftsDir = Path.Combine(artDir, "source", "fx", "arcane_spark", "drafts");
        Directory.CreateDirectory(draftsDir);
        File.WriteAllBytes(Path.Combine(draftsDir, "v1.png"), tinyPng);
        File.WriteAllText(Path.Combine(artDir, "source", "fx", "arcane_spark", "generation.json"), """
        {
          "format": 1,
          "fx_id": "arcane_spark",
          "kind": "sprite",
          "selected": null,
          "drafts": [ { "id": "v1", "file": "drafts/v1.png", "verdict": "pending" } ]
        }
        """);

        HttpResponseMessage fileResp = await http.GetAsync("api/fx/file?module=studio-art&id=arcane_spark&file=drafts/v1.png");
        Assert.True(fileResp.IsSuccessStatusCode);
        Assert.Equal("image/png", fileResp.Content.Headers.ContentType?.MediaType);

        HttpResponseMessage pickResp = await http.PostAsJsonAsync("api/fx/draft-pick", new
        {
            module = "studio-art",
            id = "arcane_spark",
            draftId = "v1",
        });
        Assert.True(pickResp.IsSuccessStatusCode);

        // 6. Export to runtime module via POST /api/fx/export
        HttpResponseMessage exportResp = await http.PostAsJsonAsync("api/fx/export", new
        {
            module = "studio-art",
            id = "arcane_spark",
        });
        Assert.True(exportResp.IsSuccessStatusCode, await exportResp.Content.ReadAsStringAsync());
        Assert.True(File.Exists(Path.Combine(artDir, "fx.json")));
        string exportedRuntime = File.ReadAllText(Path.Combine(artDir, "fx.json"));
        Assert.Contains("\"arcane_spark\"", exportedRuntime, StringComparison.Ordinal);
        Assert.Contains("42", exportedRuntime, StringComparison.Ordinal);
    }

    private static (int ExitCode, JsonDocument Json) RunCliJson(params string[] args)
    {
        using StringWriter sw = new();
        int code = TalesCli.Run([.. args, "--json"], sw, RepoRoot);
        JsonDocument doc = JsonDocument.Parse(sw.ToString());
        return (code, doc);
    }
}
